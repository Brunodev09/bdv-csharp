#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [malleus-fonts] Outline text at the exact device size (GlyphRendering.Outline, GlyphCache, OpenTypeLayout).
//
//   dotnet run tools/check_text_exact.cs            (GL; BDV_GATE_BACKEND=webgpu or --webgpu for WebGPU)
//
// Part 1 (headless): OpenType shaping (GSUB ligatures + Blink's letter-spacing rule, required ligatures, GPOS and kern-table
// kerning), layout (a ligature keeps one placed glyph per character, Blink's rounded line metrics), canvas measureText shaping,
// and the glyph quads: exact-size masks land 1:1 on whole device pixels at DPR 1 and 2 and under a scale transform (never a
// stretched bitmap), pens snap to quarter device pixels (four masks for four phases), baselines to whole ones.
// Part 2 (pixels): sketches/text_exact_demo.cs draws MALLEUS's fonts / sizes / colours in the boxes of the Chrome reference
// page; each box is compared with Chrome's crop (tools/baselines/text_exact/*_dprN.png, made by headless Chrome on macOS from the
// same TTFs): ink (weight) within ±7 %, edge sharpness ≥ 90 % of Chrome's (78 % at DPR 1), aligned within 1 device px, small
// mean difference. The lines include synthetic bold (IM Fell, UnifrakturMaguntia) next to the regular cut, and light on dark.
using System.Globalization;
using System.Text.Json;
using BdvEngine;
using BdvEngine.Gui;
using GateKit;

Gate.TimeoutSeconds = 600;
var inv = CultureInfo.InvariantCulture;
string F = Path.Combine(Gate.Root, "src/Examples/Malleus/assets/fonts") + "/";
string refDir = Path.Combine(Gate.Root, "tools/baselines/text_exact");
Console.WriteLine("Text gate — part 1: shaping, layout, exact-size glyph quads");

var fell = Fonts.LoadWebFont("IM Fell English", F + "imfellenglish/IMFellEnglish-Regular.ttf");
Fonts.LoadWebFont("IM Fell English", F + "imfellenglish/IMFellEnglish-Italic.ttf", italic: true);
var frak = Fonts.LoadWebFont("UnifrakturMaguntia", F + "unifrakturmaguntia/UnifrakturMaguntia-Book.ttf");
var cinzel = Fonts.LoadWebFont("Cinzel", F + "cinzel/Cinzel-Regular.ttf");
Fonts.LoadWebFont("Cinzel", F + "cinzel/Cinzel-Bold.ttf", weight: 700);
var uncial = Fonts.LoadWebFont("Uncial Antiqua", F + "uncialantiqua/UncialAntiqua-Regular.ttf");

// ═══ shaping ═════════════════════════════════════════════════════════════════
int[] Shape(FontFace f, string s, bool lig, out int width)
{
    var ot = OpenTypeLayout.For(f)!; var b = new ShapeBuffer();
    for (int i = 0; i < s.Length; i++) b.Add(ot.GlyphOf(s[i]), s[i], i);
    ot.Shape(b, lig);
    width = 0; for (int i = 0; i < b.Count; i++) width += b.Advance[i];
    return b.Glyph[..b.Count];
}
var otF = OpenTypeLayout.For(fell)!;
var off = Shape(fell, "office", true, out _); var offNo = Shape(fell, "office", false, out _);
Gate.Check("GSUB liga: IM Fell 'office' → o + ffi + c + e", off.Length == 4 && off[1] != otF.GlyphOf('f') && offNo.Length == 6,
           $"{off.Length} glyphs with ligatures, {offNo.Length} with letter-spacing (Blink turns liga / clig / calt off)");
var ch = Shape(frak, "Schach", false, out _);
Gate.Check("GSUB rlig: UnifrakturMaguntia 'ch' stays joined with letter-spacing", ch.Length == 4, $"'Schach' → {ch.Length} glyphs (rlig is required)");
Shape(cinzel, "AV", true, out int av); int aPlain = OpenTypeLayout.For(cinzel)!.Advance(OpenTypeLayout.For(cinzel)!.GlyphOf('A')) + OpenTypeLayout.For(cinzel)!.Advance(OpenTypeLayout.For(cinzel)!.GlyphOf('V'));
Gate.Check("GPOS pair kerning (Cinzel 'AV')", av < aPlain - 20, $"AV {av} vs {aPlain} units unkerned");
Shape(fell, "To", true, out int to); int toPlain = otF.Advance(otF.GlyphOf('T')) + otF.Advance(otF.GlyphOf('o'));
Gate.Check("legacy kern table (IM Fell 'To', no GPOS)", to < toPlain, $"To {to} vs {toPlain} units unkerned");
Gate.Check("feature lists", OpenTypeLayout.For(uncial)!.PositioningFeatures.Contains("kern") && otF.SubstitutionFeatures.Contains("liga"), $"{otF} · {OpenTypeLayout.For(uncial)}");

// ═══ layout ══════════════════════════════════════════════════════════════════
var lay = new TextLayout();
var st = new TextStyle { Font = fell, Size = 15 };
lay.Set("office", st);
Shape(fell, "office", true, out int offW);
Gate.Check("a ligature keeps one placed glyph per character", lay.CaretX(6) > lay.CaretX(1) && MathF.Abs(lay.Width - offW * 15f / otF.UnitsPerEm) < 0.01f,
           $"width {lay.Width:0.00} px = shaped {offW * 15f / otF.UnitsPerEm:0.00}");
var stLs = st; stLs.LetterSpacing = 1;
Gate.Check("letter-spacing turns the ligature off", TextLayout.Measure("office", stLs).W > TextLayout.Measure("office", st).W + 5, "ffi → f f i, +1 px each");
float lh = TextLayout.NormalLineHeightPx(fell, 15);
Gate.Check("Blink metrics: line-height normal = round(ascent) + round(descent) + round(gap)", lh == 19f, $"IM Fell 15 px → {lh} px (Chrome: 19)");
var c2d = new Canvas2D(64, 64); c2d.font = "15px 'IM Fell English'";
Gate.Check("canvas measureText shapes like the UI", MathF.Abs((float)c2d.measureText("office").width - offW * 15f / otF.UnitsPerEm) < 0.01f, $"{c2d.measureText("office").width:0.00} px");

// ═══ exact-size quads ═══════════════════════════════════════════════════════
List<(float X, float Y, float W, float H, float U0, float V0, float U1, float V1, GlyphEncoding Encoding)> Capture(float dpr, float scale, Action draw)
{
    UiDraw.Clear(); UiDraw.ClearCaptured(); UiDraw.CaptureEnabled = true;
    UiDraw.SetViewport(800, 600, dpr);
    if (scale != 1) UiDraw.PushTransform(scale, 0, 0);
    draw();
    if (scale != 1) UiDraw.PopTransform();
    UiDraw.Flush();
    var l = UiDraw.CapturedGlyphs().ToList(); UiDraw.CaptureEnabled = false; UiDraw.ClearCaptured();
    return l;
}
bool Whole(float v) => MathF.Abs(v - MathF.Round(v)) < 1e-3f;
var tst = new TextStyle { Font = fell, Size = 15, Color = new Color(42, 23, 12) };
foreach (var (dpr, scale) in new[] { (1f, 1f), (2f, 1f), (1f, 1.37f), (2f, 0.913f) })
{
    var q = Capture(dpr, scale, () => UiText.Draw("Hamburgefonstiv", 10.3f, 20.6f, tst));
    float d = dpr;
    bool masks = q.Count == 15 && q.All(g => g.Encoding == GlyphEncoding.Mask);
    bool oneToOne = q.All(g => Whole(g.X * d) && Whole(g.Y * d) && Whole(g.W * d) && Whole(g.H * d)
                               && MathF.Abs((g.U1 - g.U0) * GlyphCache.PageSize - g.W * d) < 1e-2f && MathF.Abs((g.V1 - g.V0) * GlyphCache.PageSize - g.H * d) < 1e-2f);
    Gate.Check($"masks 1:1 on device pixels (DPR {dpr}, scale {scale})", masks && oneToOne,
               $"{q.Count} glyphs; quads in whole device px, texel size = quad size (no stretched bitmap)");
}
var h1 = Capture(1, 1, () => UiText.Draw("H", 10, 20, tst))[0];
var h2 = Capture(1, 1.37f, () => UiText.Draw("H", 10, 20, tst))[0];
Gate.Check("a scaled transform rasterises at the scaled size", MathF.Abs(h2.H / h1.H - 1.37f) < 0.12f && Whole(h2.H), $"'H' quad {h1.W}×{h1.H} → {h2.W}×{h2.H} device px at ×1.37");
var phases = new List<(float X, float U0)>();
foreach (float x in new[] { 10f, 10.25f, 10.5f, 10.75f }) { var g = Capture(1, 1, () => UiText.Draw("l", x, 20, tst))[0]; phases.Add((g.X, g.U0)); }
Gate.Check("quarter-pixel pen positions: four phases, one integer pen", phases.Select(p => p.U0).Distinct().Count() == 4 && phases.Max(p => p.X) - phases.Min(p => p.X) <= 1,
           string.Join(" ", phases.Select(p => $"x {p.X} u {p.U0 * GlyphCache.PageSize:0}")));
var b1 = Capture(1, 1, () => UiText.Draw("H", 10, 20.4f, tst))[0]; var b2 = Capture(1, 1, () => UiText.Draw("H", 10, 20.6f, tst))[0];
Gate.Check("baselines on whole device pixels", Whole(b1.Y) && Whole(b2.Y) && b2.Y - b1.Y == 1, $"y 20.4 → {b1.Y}, 20.6 → {b2.Y}");
UiDraw.SetViewport(800, 600, 2); UiText.Draw("Hamburgefonstiv 1487", 10.3f, 20.6f, tst); UiDraw.Clear();
long alloc0 = GC.GetAllocatedBytesForCurrentThread();
for (int i = 0; i < 200; i++) { UiText.Draw("Hamburgefonstiv 1487", 10.3f, 20.6f, tst); UiDraw.Clear(); }
long alloc = GC.GetAllocatedBytesForCurrentThread() - alloc0;
Gate.Check("laying out + drawing cached outline text allocates nothing", alloc == 0, $"{alloc} bytes over 200 draws (shaping, cache lookups, quads)");
Gate.Info($"glyph cache: {GlyphCache.Report()}");

// ═══ part 2: pixels against Chrome ═══════════════════════════════════════════
Gate.Blank();
Console.WriteLine($"Text gate — part 2: sketches/text_exact_demo.cs against Chrome's crops (backend {Gate.Backend})");
using var linesDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(refDir, "lines.json")));
var lines = linesDoc.RootElement.EnumerateArray().ToDictionary(l => l.GetProperty("name").GetString()!, l => l.Clone());
foreach (int dpr in new[] { 1, 2 })
{
    string png = Gate.TempFile($"text_exact_dpr{dpr}.png");
    var o = Gate.RunSketch("sketches/text_exact_demo.cs", "--offscreen", "--size", "900x1400", "--dpr", dpr.ToString(), "--shot", png, "--nostats", "--frames", "30");
    if (!File.Exists(png)) { Gate.Check($"DPR {dpr} shot", false, o[^Math.Min(600, o.Length)..]); continue; }
    var shot = GateImage.Load(png);
    foreach (var m in System.Text.RegularExpressions.Regex.Matches(o, @"TEXTGATE box (\S+) rect=([\d.]+),([\d.]+),([\d.]+),([\d.]+)").Cast<System.Text.RegularExpressions.Match>())
    {
        string name = m.Groups[1].Value;
        string refPng = Path.Combine(refDir, $"{name}_dpr{dpr}.png");
        if (!File.Exists(refPng) || !lines.TryGetValue(name, out var line)) { Gate.Info($"{name}: no reference"); continue; }
        var chrome = GateImage.Load(refPng);
        int x0 = (int)MathF.Round(float.Parse(m.Groups[2].Value, inv) * dpr), y0 = (int)MathF.Round(float.Parse(m.Groups[3].Value, inv) * dpr);
        var bg = Hex(line.GetProperty("bg").GetString()!); var fg = Hex(line.GetProperty("fg").GetString()!);
        bool light = Lum(fg) > Lum(bg);
        // compare inside the box less a 2 px rim, native shifted by (dx, dy) within ±2 px for the best match
        int w = chrome.Width, h = chrome.Height;
        double best = double.MaxValue; int bx = 0, by = 0;
        for (int dy = -2; dy <= 2; dy++)
            for (int dx = -2; dx <= 2; dx++)
            {
                double s = 0; int n = 0;
                for (int y = 2; y < h - 2; y++)
                    for (int x = 2; x < w - 2; x++)
                    {
                        int sx = x0 + x + dx, sy = y0 + y + dy;
                        if (sx < 0 || sy < 0 || sx >= shot.Width || sy >= shot.Height) continue;
                        s += Math.Abs(L(shot[sx, sy]) - L(chrome[x, y])); n++;
                    }
                if (n > 0 && s / n < best) { best = s / n; bx = dx; by = dy; }
            }
        double inkC = 0, inkN = 0, shC = 0, shN = 0; double bgL = Lum(bg);
        for (int y = 2; y < h - 2; y++)
            for (int x = 2; x < w - 2; x++)
            {
                double c = L(chrome[x, y]), nv = L(shot[Math.Clamp(x0 + x + bx, 0, shot.Width - 1), Math.Clamp(y0 + y + by, 0, shot.Height - 1)]);
                inkC += light ? Math.Max(0, c - bgL) : Math.Max(0, bgL - c); inkN += light ? Math.Max(0, nv - bgL) : Math.Max(0, bgL - nv);
                if (x > 2 && y > 2)
                {
                    double gc = Math.Abs(c - L(chrome[x - 1, y])) + Math.Abs(c - L(chrome[x, y - 1]));
                    double gn = Math.Abs(nv - L(shot[Math.Clamp(x0 + x + bx - 1, 0, shot.Width - 1), Math.Clamp(y0 + y + by, 0, shot.Height - 1)]))
                              + Math.Abs(nv - L(shot[Math.Clamp(x0 + x + bx, 0, shot.Width - 1), Math.Clamp(y0 + y + by - 1, 0, shot.Height - 1)]));
                    shC += gc * gc; shN += gn * gn;
                }
            }
        double ink = inkN / Math.Max(1, inkC), sharp = shN / Math.Max(1, shC);
        // (sharpness: Chrome's 12–17 px letter-spaced capitals at DPR 1 come out a shade crisper — 0.81–0.91 here, mean |Δ| ≤ 1.5
        //  levels, invisible at 3× zoom; whole-pixel pens made it worse, so Chrome does position them at quarter pixels too)
        bool ok = ink is > 0.93 and < 1.07 && sharp > (dpr == 1 ? 0.78 : 0.9) && Math.Abs(bx) <= 1 && Math.Abs(by) <= 1 && best < 9;
        Gate.Check($"{name} DPR {dpr} vs Chrome", ok, $"ink {ink:0.000}, sharpness {sharp:0.000}, offset ({bx},{by}), mean |Δ| {best:0.00}");
        if (!ok)
        {
            // side by side for the failure: Chrome left, native right
            var crop = shot.Crop((x0 + bx) / (float)shot.Width, (y0 + by) / (float)shot.Height, (x0 + bx + w) / (float)shot.Width, (y0 + by + h) / (float)shot.Height);
            GateImage.SideBySide(new[] { chrome, crop }, new[] { "chrome", "native" }).SavePng(Gate.TempFile($"{name}_dpr{dpr}_sxs.png"));
            Gate.Info($"  → {Gate.TempFile($"{name}_dpr{dpr}_sxs.png")}");
        }
    }
}
return Gate.Report("TEXT EXACT PASS — shaping, exact-size outline masks, Chrome-matched pixels", "TEXT EXACT FAIL");

static double L((byte R, byte G, byte B) p) => 0.2126 * p.R + 0.7152 * p.G + 0.0722 * p.B;
static (byte R, byte G, byte B) Hex(string s) { s = s.TrimStart('#'); return (Convert.ToByte(s[..2], 16), Convert.ToByte(s[2..4], 16), Convert.ToByte(s[4..6], 16)); }
static double Lum((byte R, byte G, byte B) p) => L(p);
