#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Font-atlas gate: pre-rendered glyph atlases as first-class fonts.
//
//   dotnet run tools/check_fonts.cs          (from the repo root; opens a window briefly for part 2)
//
// Part 1 (in-process, headless): loading the Nova Roma multi-size JSON, AngelCode BMFont (text, XML,
// JSON) and msdf-atlas-gen JSON; baking atlases from an installed TTF and reading them back; kerning
// and line metrics; size selection; pixel fonts from bitmaps; fallbacks; CSS font-family / weight /
// style resolution; rich-text <font=…>. Part 2 renders sketches/font_atlas_demo.cs and checks the
// pixels: atlas text draws, kerning is applied, pixel fonts stay crisp (no in-between colours).
using BdvEngine;
using BdvEngine.Gui;
using GateKit;
using System.Globalization;
using System.Text;

Gate.TimeoutSeconds = 600;   // sketches compile + render; generous on a loaded machine

var inv = CultureInfo.InvariantCulture;
string nr = Path.Combine(Gate.Root, "src/Examples/NovaRoma/assets/ui_fonts");
string tmp = Path.Combine(Path.GetTempPath(), "bdv_check_fonts");
Directory.CreateDirectory(tmp);
Console.WriteLine("Font gate — part 1: loaders, metrics, kerning, sizes, pixel fonts, CSS");

// ═══ the Nova Roma multi-size coverage JSON ═══════════════════════════════════
bool haveNr = File.Exists(Path.Combine(nr, "b6.json"));
AtlasFontFace? b6 = null;
if (haveNr)
{
    b6 = Fonts.LoadAtlas("Cormorant", Path.Combine(nr, "b6.json"));
    Fonts.LoadAtlas("Cormorant", Path.Combine(nr, "b7.json"));
    Fonts.LoadAtlas("Cormorant", Path.Combine(nr, "b7i.json"));
    Gate.Check("multi-size JSON loads", b6.Sizes.Count == 19 && b6.KerningPairs > 500 && b6.Encoding == GlyphEncoding.Coverage,
               $"{b6.Sizes.Count} sizes ({b6.Sizes[0].EmPx}–{b6.Sizes[^1].EmPx} px), {b6.KerningPairs} kerning pairs, weight {b6.Weight}");
    Gate.Check("em metrics from the export", MathF.Abs(b6.AscentEm - 0.92f) < 1e-3f && MathF.Abs(b6.DescentEm - 0.29f) < 1e-3f
                                            && MathF.Abs(b6.AdvanceEm('A') - 0.71109375f) < 1e-5f,
               $"ascent {b6.AscentEm} descent {b6.DescentEm} adv(A) {b6.AdvanceEm('A')}");
    var ts = new TextStyle { Font = b6, Size = 40 };
    float av = TextLayout.Measure("AV", ts).W, a = TextLayout.Measure("A", ts).W, v = TextLayout.Measure("V", ts).W;
    float expect = b6.KerningEm('A', 'V') * 40;
    Gate.Check("kerning applied in layout", expect < -1 && MathF.Abs((av - a - v) - expect) < 0.01f, $"AV − A − V = {av - a - v:0.00} px, table says {expect:0.00}");
    Gate.Check("size selection: smallest ≥ device px", b6.SizeFor(15)!.EmPx == 16 && b6.SizeFor(16.2f)!.EmPx == 16 && b6.SizeFor(17)!.EmPx == 18
                                                       && b6.SizeFor(80)!.EmPx == 54 && b6.SizeFor(3)!.EmPx == 7,
               $"15→{b6.SizeFor(15)!.EmPx} 16.2→{b6.SizeFor(16.2f)!.EmPx} 17→{b6.SizeFor(17)!.EmPx} 80→{b6.SizeFor(80)!.EmPx}");
    Gate.Check("text measures the same at every DPI", MathF.Abs(TextLayout.Measure("Ave, Caesar", new TextStyle { Font = b6, Size = 17 }).W
                                                              - b6Width("Ave, Caesar", 17)) < 0.01f, "layout uses the em advances, not the bitmap size");
    var styled = new Root();
    styled.Styles.AddCss(".x { font-family: Cormorant; font-weight: 700; font-style: italic; }");
    var bx = styled.Add(new Box("x").Class("x"));
    styled.Update(new UiInput(-1, -1), 1 / 60f, 800, 600);
    var picked = bx.Computed.ToTextStyle().Font;
    Gate.Check("CSS font-family / weight / style pick the atlas cut", picked is AtlasFontFace pf && pf.Weight == 700 && pf.Italic,
               $"picked {picked}");
}
else Gate.Info("Nova Roma atlases not found — skipping the multi-size checks");

float b6Width(string s, float size)
{
    float w = 0; int prev = -1;
    foreach (char c in s) { if (prev >= 0) w += b6!.KerningEm(prev, c) * size; w += b6!.AdvanceEm(c) * size; prev = c; }
    return w;
}

// ═══ baking from a TTF + BMFont / msdf-atlas-gen round trips ═══════════════════
var ttf = Fonts.Get("Georgia");
var baked = FontAtlasBaker.Bake("baked", ttf, new[] { 16f, 32f }, register: false);
var fnt = FontAtlasBaker.Save(baked, tmp, "font_gate");
var bm = Fonts.LoadAtlas("bm-text", fnt[1]);
var tsT = new TextStyle { Font = ttf, Size = 32 };
var tsB = new TextStyle { Font = bm, Size = 32 };
float wT = TextLayout.Measure("Hamburgefonstiv", tsT).W, wB = TextLayout.Measure("Hamburgefonstiv", tsB).W;
Gate.Check("bake TTF → BMFont text → load", bm.Sizes.Count == 1 && bm.Sizes[0].EmPx == 32 && bm.Sizes[0].GlyphCount > 150 && MathF.Abs(wT - wB) < wT * 0.02f,
           $"{bm.Sizes[0].GlyphCount} glyphs; width {wB:0.0} vs TTF {wT:0.0} (integer advances)");
Gate.Check("line metrics survive", MathF.Abs(bm.AscentEm - ttf.Ascent / FontFace.BaseSize) < 0.04f && MathF.Abs(bm.DescentEm + ttf.Descent / FontFace.BaseSize) < 0.04f,
           $"ascent {bm.AscentEm:0.000} vs {ttf.Ascent / FontFace.BaseSize:0.000}");
// the same data as BMFont XML and JSON
string fntText = File.ReadAllText(fnt[1]);
File.WriteAllText(Path.Combine(tmp, "font_gate_32.xml"), BmXml(fntText));
File.WriteAllText(Path.Combine(tmp, "font_gate_32.bm.json"), BmJson(fntText));
var bmx = Fonts.LoadAtlas("bm-xml", Path.Combine(tmp, "font_gate_32.png"), Path.Combine(tmp, "font_gate_32.xml"));
var bmj = Fonts.LoadAtlas("bm-json", Path.Combine(tmp, "font_gate_32.png"), Path.Combine(tmp, "font_gate_32.bm.json"));
Gate.Check("BMFont XML and JSON read the same", bmx.Sizes[0].GlyphCount == bm.Sizes[0].GlyphCount && bmj.Sizes[0].GlyphCount == bm.Sizes[0].GlyphCount
                                                && bmx.AdvanceEm('W') == bm.AdvanceEm('W') && bmj.AdvanceEm('W') == bm.AdvanceEm('W')
                                                && bmx.Sizes[0].TryGetGlyph('g', out var gx) && bm.Sizes[0].TryGetGlyph('g', out var gt) && gx == gt,
           $"{bmx.Sizes[0].GlyphCount}/{bmj.Sizes[0].GlyphCount} glyphs, adv(W) {bmx.AdvanceEm('W'):0.0000}");
// adding a second size to the same name
Fonts.LoadAtlas("bm-text", fnt[0]);
Gate.Check("loading another size merges", bm.Sizes.Count == 2 && bm.SizeFor(14)!.EmPx == 16 && bm.SizeFor(30)!.EmPx == 32, $"{bm.Sizes.Count} sizes");
// SDF → msdf-atlas-gen JSON → load
var sdf = FontAtlasBaker.Bake("sdf", ttf, new[] { 48f }, encoding: GlyphEncoding.Sdf, sdfPadding: 6, register: false);
var mj = FontAtlasBaker.Save(sdf, tmp, "font_gate_sdf", AtlasFileFormat.MsdfAtlasGenJson);
var ms = Fonts.LoadAtlas("msdf-json", mj[0]);
Gate.Check("msdf-atlas-gen JSON (sdf) round trip", ms.Encoding == GlyphEncoding.Sdf && MathF.Abs(ms.Sizes[0].DistanceRange - 255f * 6 / 128f) < 0.01f
                                                  && MathF.Abs(ms.AdvanceEm('M') - sdf.AdvanceEm('M')) < 1e-4f
                                                  && ms.Sizes[0].TryGetGlyph('Q', out var qa) && sdf.Sizes[0].TryGetGlyph('Q', out var qb) && qa.X == qb.X && qa.Y == qb.Y && qa.W == qb.W,
           $"range {ms.Sizes[0].DistanceRange:0.00} px, adv(M) {ms.AdvanceEm('M'):0.0000}, glyph rects identical");
Gate.Check("distance units scale with size", MathF.Abs(ms.DistanceUnitsPerPixel(24) - 48f / (24 * ms.Sizes[0].DistanceRange)) < 1e-5f
                                             && ms.DistanceUnitsPerPixel(48) < ms.DistanceUnitsPerPixel(24), "outline/glow px → field units");
// a genuine msdf-atlas-gen file (hand-written: yOrigin bottom, msdf, kerning, plane bounds in em)
File.WriteAllText(Path.Combine(tmp, "font_gate_msdf.json"), """
{"atlas":{"type":"msdf","distanceRange":4,"size":32,"width":64,"height":64,"yOrigin":"bottom"},
 "metrics":{"emSize":1,"lineHeight":1.2,"ascender":0.9,"descender":-0.25},
 "glyphs":[{"unicode":32,"advance":0.25},
           {"unicode":65,"advance":0.6,"planeBounds":{"left":-0.05,"bottom":-0.1,"right":0.65,"top":0.8},"atlasBounds":{"left":0.5,"bottom":0.5,"right":22.5,"top":29.5}},
           {"unicode":86,"advance":0.6,"planeBounds":{"left":-0.05,"bottom":-0.1,"right":0.65,"top":0.8},"atlasBounds":{"left":30.5,"bottom":0.5,"right":52.5,"top":29.5}}],
 "kerning":[{"unicode1":65,"unicode2":86,"advance":-0.08}]}
""");
var mg = FontAtlasLoader.Load("hand-msdf", Path.Combine(tmp, "font_gate_msdf.json"), Path.Combine(tmp, "font_gate_32.png"));
var ga = mg.GetGlyph('A')!;
float vTop = (64 - 29.5f) / 64f;
Gate.Check("msdf-atlas-gen JSON (msdf, y up)", mg.Encoding == GlyphEncoding.Msdf && MathF.Abs(mg.KerningEm('A', 'V') + 0.08f) < 1e-6f
                                              && MathF.Abs(ga.YOff + 0.8f * FontFace.BaseSize) < 1e-3f && MathF.Abs(ga.AtlasUv.V0 - vTop) < 1e-6f
                                              && MathF.Abs(mg.NormalLineHeight - 1.2f) < 1e-4f,
           $"kern {mg.KerningEm('A', 'V')}, top {ga.YOff / FontFace.BaseSize:0.00} em, v0 {ga.AtlasUv.V0:0.000}, line {mg.NormalLineHeight:0.00}");

// ═══ converting the Nova Roma export to standard BMFont ════════════════════════
if (haveNr && b6 != null)
{
    var conv = FontAtlasBaker.Save(b6, tmp, "font_b6");
    var back = new List<AtlasFontFace>();
    foreach (var f in conv) back.Add(FontAtlasLoader.Load("b6-bm", f));
    var b16 = back.First(f => f.Sizes[0].EmPx == 16);
    Gate.Check("multi-size JSON → 19 BMFont files", conv.Count == 19 && b16.KerningPairs > 0 && b16.Sizes[0].TryGetGlyph('A', out var ra) && b6.Sizes.First(s => s.EmPx == 16).TryGetGlyph('A', out var rb) && ra.X == rb.X,
               $"{conv.Count} .fnt files, 16px: {b16.Sizes[0].GlyphCount} glyphs, {b16.KerningPairs} kerning pairs");
}

// ═══ pixel fonts from bitmaps, fallbacks, rich text ═════════════════════════════
var px = FontAtlasBaker.FromBitmaps("gate-px", 5, new Dictionary<string, string[]>
{
    ["1"] = new[] { ".#.", "##.", ".#.", ".#.", "###" }, ["0"] = new[] { "###", "#.#", "#.#", "#.#", "###" },
    ["A"] = new[] { ".#.", "#.#", "###", "#.#", "#.#" }, ["."] = new[] { "#" },
}, spacing: 1, spaceAdvance: 2);
var pts = new TextStyle { Font = px, Size = 15 };
float w10 = TextLayout.Measure("10", pts).W, wA = TextLayout.Measure("a", pts).W, wQ = TextLayout.Measure("?", pts).W, wDot = TextLayout.Measure(".", pts).W;
Gate.Check("pixel font metrics (×3)", w10 == 24 && wA == 12 && wQ == 9 && wDot == 6 && px.IsPixelFont,
           $"'10' {w10}, 'a'→'A' {wA}, unknown {wQ}, '.' {wDot} (advance = width + 1, scaled ×3)");
var noFb = px.GetGlyph('€')!;
Gate.Check("pixel font: unknown chars are blank (no system fallback)", noFb.Face == px && noFb.Empty, $"'€' → {(noFb.Empty ? "blank" : "drawn")} glyph of {noFb.Face.Name}");
if (haveNr && b6 != null)
{
    var g = b6.GetGlyph('♔');
    Gate.Check("atlas face falls back to system fonts", g != null && g.Face != b6, $"'♔' from {g?.Face.Name}");
    var rich = new TextStyle { Font = b6, Size = 20, Rich = true };
    var lay = new TextLayout();
    lay.Set("Ave <font=gate-px>10</font> Caesar", rich);
    Gate.Check("rich text <font=…> mixes atlas faces", lay.Width > 0 && TextLayout.Measure("Ave <font=gate-px>10</font>", rich).W > TextLayout.Measure("Ave ", new TextStyle { Font = b6, Size = 20 }).W,
               $"width {lay.Width:0.0}");
    // [malleus-settlements] <i>…</i> picks the family's italic cut (Cormorant b7i): its advances differ from the upright
    float wUp = TextLayout.Measure("Ave Caesar morituri", rich).W, wIt = TextLayout.Measure("<i>Ave Caesar morituri</i>", rich).W,
          wMix = TextLayout.Measure("Ave <i>Caesar</i> morituri", rich).W, wNo = TextLayout.Measure("Ave <i>", rich).W;
    Gate.Check("rich text <i>…</i> uses the italic cut", MathF.Abs(wIt - wUp) > 1f && MathF.Abs(wMix - wUp) > 0.2f && MathF.Abs(wMix - wUp) < MathF.Abs(wIt - wUp)
                                                       && MathF.Abs(wNo - TextLayout.Measure("Ave ", rich).W) < 0.01f,
               $"upright {wUp:0.0} · italic {wIt:0.0} · one word italic {wMix:0.0} px");
}

// ═══ CSS generic families + font stacks ([malleus-dread]) ════════════════════
{
    var errSave = Console.Error; var err = new StringWriter(); Console.SetError(err);
    var gen = new Dictionary<string, FontFace>();
    foreach (var g in new[] { "monospace", "serif", "sans-serif", "system-ui" }) gen[g] = Fonts.Get(g);
    var root = new Root();
    root.Styles.AddCss(".st { font-family: \"No Such Font\", Georgia, serif; } .mono { font-family: ui-monospace, Menlo, monospace; } .gm { font-family: monospace; }");
    var bSt = root.Add(new Box("x").Class("st")); var bMono = root.Add(new Box("x").Class("mono")); var bGm = root.Add(new Box("x").Class("gm"));
    root.Update(new UiInput(-1, -1), 1 / 60f, 800, 600);
    Console.SetError(errSave);
    string warns = err.ToString();
    bool noWarn = !warns.Contains("[fonts] no font named");
    Gate.Check("CSS generic families resolve without a warning", noWarn && gen.Values.All(f => f != null),
               string.Join(" · ", gen.Select(kv => $"{kv.Key} → {kv.Value.Family}")) + (noWarn ? "" : $" | {warns.Trim()}"));
    var mono = gen["monospace"]; var ts = new TextStyle { Font = mono, Size = 20 };
    float wi = TextLayout.Measure("iiiiiiii", ts).W, ww = TextLayout.Measure("WWWWWWWW", ts).W;
    Gate.Check("monospace is fixed-width", wi > 0 && MathF.Abs(wi - ww) < 0.5f, $"{mono.Family}: 8×i {wi:0.0} px, 8×W {ww:0.0} px");
    var sys = gen["system-ui"]; var tsy = new TextStyle { Font = sys, Size = 20 };
    float si = TextLayout.Measure("iiiiiiii", tsy).W, sw = TextLayout.Measure("WWWWWWWW", tsy).W;
    var helv = Fonts.FindFamily("Helvetica");
    Gate.Check("system-ui and sans-serif are proportional faces of that name", si > 0 && sw > si * 1.5f && !sys.Family.Contains("Mono", StringComparison.OrdinalIgnoreCase)
                                                                             && (helv == null || gen["sans-serif"].Family == helv.Family),
               $"system-ui {sys.Family}: 8×i {si:0.0} / 8×W {sw:0.0} px · sans-serif {gen["sans-serif"].Family} · FindFamily(Helvetica) {helv?.Family ?? "absent"}");
    Gate.Check("serif and sans-serif are different faces", gen["serif"] != gen["sans-serif"] && gen["serif"] != Fonts.Default,
               $"serif {gen["serif"].Family} · sans-serif {gen["sans-serif"].Family} · default {Fonts.Default.Family}");
    var fSt = bSt.Computed.ToTextStyle().Font; var georgia = Fonts.FindFamily("Georgia");
    Gate.Check("a CSS stack picks its first installed family", georgia == null ? fSt == gen["serif"] : fSt?.Family == georgia.Family,
               $"\"No Such Font\", Georgia, serif → {fSt?.Family} (Georgia {(georgia != null ? "installed" : "absent → serif")})");
    var fMono = bMono.Computed.ToTextStyle().Font; var fGm = bGm.Computed.ToTextStyle().Font;
    float wi2 = fMono != null ? TextLayout.Measure("iiii", new TextStyle { Font = fMono, Size = 20 }).W : 0, ww2 = fMono != null ? TextLayout.Measure("WWWW", new TextStyle { Font = fMono, Size = 20 }).W : -1;
    Gate.Check("CSS monospace stacks render fixed-width", fGm == mono && MathF.Abs(wi2 - ww2) < 0.5f,
               $"ui-monospace, Menlo, monospace → {fMono?.Family} · monospace → {fGm?.Family}");
}

// ═══ part 2: pixels ═══════════════════════════════════════════════════════════
Gate.Blank();
Console.WriteLine("Font gate — part 2: rendered pixels (sketches/font_atlas_demo.cs)");
string png = Path.Combine(Path.GetTempPath(), "font_gate_demo.png");
var o = Gate.RunSketch("sketches/font_atlas_demo.cs", "--shot", png, "--size", "1280x720", "--nostats", "--frames", "20");
var img = GateImage.Load(png);
float k = img.Width / 1280f;
Gate.Info(string.Join(" | ", o.Split('\n').Where(l => l.StartsWith("FONTGATE") && !l.Contains(" box ")).Select(l => l[9..].Trim())));
if (haveNr)
{
    float kernPx = Gate.Float(o, @"av_kern_px=([-\d.]+)");
    Gate.Check("demo: AV kerning measured", kernPx < -1.5f, $"{kernPx:0.00} px at 30 px");
    int ink = 0;
    for (int y = (int)(80 * k); y < (int)(330 * k); y++)
        for (int x = (int)(30 * k); x < (int)(400 * k); x++) { var c = img[x, y]; if (c.R > 180 && c.G > 170 && c.B > 140) ink++; }
    Gate.Check("demo: atlas text draws", ink > 4000, $"{ink} bright px in the Nova Roma column");
}
// crispness: the pixel-font line has only background / ink colours; atlas web text has smooth edges
var px2 = Gate.Text(o, @"FONTGATE box px3 rect=([\d,]+)")!.Split(',').Select(int.Parse).ToArray();
int fg = 0, bgc = 0, mid = 0;
for (int y = (int)(px2[1] * k); y < (int)((px2[1] + px2[3]) * k); y++)
    for (int x = (int)(px2[0] * k); x < (int)((px2[0] + 340) * k); x++)
    {
        var c = img[x, y];
        bool isBg = c.R < 40 && c.G < 40 && c.B < 40;
        bool isFg = c.R > 240 && c.G > 195 && c.B < 80;
        if (isBg) bgc++; else if (isFg) fg++; else mid++;
    }
Gate.Check("demo: pixel font is crisp", fg > 1500 && mid < fg / 50, $"{fg} ink / {bgc} background / {mid} in-between px");
Gate.Check("demo: baked + converted files load", Gate.Int(o, @"files=(\d+)") >= 5 && Gate.Int(o, @"bm_sizes=(\d+)") == 3 && Gate.Has(o, "sdf_enc=Sdf"),
           $"{Gate.Int(o, @"files=(\d+)")} files written and read back");

return Gate.Report("FONTS PASS — atlas loaders, metrics, kerning, sizes, pixel fonts, baking, CSS (generic families, stacks)", "FONTS FAIL");

// ── BMFont text → XML / JSON (the same data, for the reader tests) ──
static string BmXml(string fnt)
{
    var sb = new StringBuilder("<?xml version=\"1.0\"?>\n<font>\n");
    var chars = new StringBuilder(); var kerns = new StringBuilder(); var pages = new StringBuilder();
    foreach (var raw in fnt.Split('\n'))
    {
        var line = raw.Trim(); if (line.Length == 0) continue;
        int sp = line.IndexOf(' '); string tag = line[..sp]; string rest = line[(sp + 1)..];
        string attrs = string.Join(' ', Kv(rest).Select(kv => $"{kv.Key}=\"{kv.Value}\""));
        switch (tag)
        {
            case "info": case "common": sb.Append($"  <{tag} {attrs}/>\n"); break;
            case "page": pages.Append($"    <page {attrs}/>\n"); break;
            case "char": chars.Append($"    <char {attrs}/>\n"); break;
            case "kerning": kerns.Append($"    <kerning {attrs}/>\n"); break;
        }
    }
    sb.Append("  <pages>\n").Append(pages).Append("  </pages>\n  <chars>\n").Append(chars).Append("  </chars>\n  <kernings>\n").Append(kerns).Append("  </kernings>\n</font>\n");
    return sb.ToString();
}
static string BmJson(string fnt)
{
    var info = new Dictionary<string, string>(); var common = new Dictionary<string, string>();
    var pages = new List<string>(); var chars = new List<string>(); var kerns = new List<string>();
    string Obj(Dictionary<string, string> d) => "{" + string.Join(",", d.Select(kv => $"\"{kv.Key}\":" + (double.TryParse(kv.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out _) ? kv.Value : $"\"{kv.Value}\""))) + "}";
    foreach (var raw in fnt.Split('\n'))
    {
        var line = raw.Trim(); if (line.Length == 0) continue;
        int sp = line.IndexOf(' '); string tag = line[..sp]; var kv = Kv(line[(sp + 1)..]);
        switch (tag)
        {
            case "info": info = kv; break;
            case "common": common = kv; break;
            case "page": pages.Add($"\"{kv["file"]}\""); break;
            case "char": chars.Add(Obj(kv)); break;
            case "kerning": kerns.Add(Obj(kv)); break;
        }
    }
    info.Remove("padding"); info.Remove("spacing");
    return $"{{\"pages\":[{string.Join(",", pages)}],\"info\":{Obj(info)},\"common\":{Obj(common)},\"chars\":[{string.Join(",", chars)}],\"kernings\":[{string.Join(",", kerns)}]}}";
}
static Dictionary<string, string> Kv(string s)
{
    var d = new Dictionary<string, string>();
    int i = 0;
    while (i < s.Length)
    {
        while (i < s.Length && s[i] == ' ') i++;
        int eq = s.IndexOf('=', i); if (eq < 0) break;
        string key = s[i..eq]; i = eq + 1; string val;
        if (i < s.Length && s[i] == '"') { int end = s.IndexOf('"', i + 1); val = s[(i + 1)..end]; i = end + 1; }
        else { int end = s.IndexOf(' ', i); if (end < 0) end = s.Length; val = s[i..end]; i = end; }
        d[key] = val;
    }
    return d;
}
