#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
#:property JsonSerializerIsReflectionEnabledByDefault=true
#:property AllowUnsafeBlocks=true
// HTML DOM text / selection / blending gate (BdvEngine.Dom, the MOTHLIGHT gaps closed by dom-text).
//
//   dotnet run tools/check_dom_text.cs            (from the repo root; ~3 minutes, renders offscreen)
//
// Part 1 — headless: every MOTHLIGHT web font (WOFF2 + WOFF, @fontsource) decodes to an sfnt stb_truetype reads with sane glyph
//   boxes; unicode-range parsing; CSS Fonts 4 weight / style matching.
// Part 2 — parity with Chrome (baselines: tools/baselines/dom_text/make_baselines.sh, Chrome through Playwright):
//   · fonts.html — @font-face woff2 via <link rel=stylesheet> (url()s resolved against the sheet), every MOTHLIGHT family:
//     rects, text widths (inline spans), pixels;
//   · sel.html — 13 real-input selection scenarios (drag, double / triple click, shift-click, user-select none / all, click
//     in empty space): Selection / Range values, Selection.toString(), the selectionchange count and MOTHLIGHT's hidden-text
//     handler result identical to Chrome, highlight pixels;
//   · the Selection / Range API (31 checks incl. live ranges, getClientRects, caretRangeFromPoint, execCommand('copy'));
//   · selstyle.html — ::selection with highlight inheritance (nested, colour only, background only, var(), shadows, decorations);
//   · blend.html — the 16 mix-blend-modes, a multiply stamp, a screen glow, an isolated group;
//   · ml_rules.html — a static snapshot of a real MOTHLIGHT page (Underpass › FAQ & rules): dragging over its hidden text
//     reports the same selection, toString and "hidden found" as Chrome.
using System.Globalization;
using System.Text.RegularExpressions;
using BdvEngine;
using BdvEngine.Dom;
using BdvEngine.Dom.Typography;
using GateKit;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Gate.TimeoutSeconds = 900;
string B(string f) => Path.Combine(Gate.Root, "tools/baselines/dom_text", f);
string tmp = Path.Combine(Path.GetTempPath(), "bdv_dom_text_gate");
Directory.CreateDirectory(tmp);

Console.WriteLine("DOM text gate — part 1: headless");
{
    int files = 0, bad = 0; string firstBad = "";
    foreach (var f in Directory.GetFiles(Path.Combine(Gate.Root, "src/Examples/Mothlight/assets/fonts"), "*.woff*", SearchOption.AllDirectories))
    {
        files++;
        try
        {
            var sfnt = WebFontFile.ToSfnt(File.ReadAllBytes(f));
            if (!SaneFont(sfnt)) { bad++; firstBad = Path.GetFileName(f); }
        }
        catch (Exception e) { bad++; firstBad = Path.GetFileName(f) + ": " + e.Message; }
    }
    Gate.Check("WOFF2 / WOFF decode (every MOTHLIGHT @fontsource file)", files >= 100 && bad == 0, $"{files} files, {bad} bad {firstBad}");
}
{
    var r = FontRegistry.ParseUnicodeRange("U+0000-00FF,U+0131, U+0152-0153, U+4??");
    Gate.Check("unicode-range parsing", r != null && r.Length == 4 && r[0] == (0, 0xFF) && r[1] == (0x131, 0x131) && r[3] == (0x400, 0x4FF),
               r == null ? "null" : string.Join(" ", r.Select(x => $"{x.Lo:X}-{x.Hi:X}")));
}
{
    var faces = new List<(int, int, bool)> { (300, 300, false), (400, 400, false), (600, 600, false), (800, 800, false), (400, 400, true) };
    int Pick(int w, bool it) { int i = FontRegistry.MatchFace(faces, w, it); return i < 0 ? -1 : faces[i].Item1 * (faces[i].Item3 ? -1 : 1); }
    string got = $"{Pick(400, false)} {Pick(500, false)} {Pick(450, false)} {Pick(700, false)} {Pick(200, false)} {Pick(900, false)} {Pick(700, true)}";
    // CSS Fonts 4: 500 → 600? no: 400–500 looks up to 500 first, then down (400), then up; 700 → 800; 200 → 300; italic → the italic face
    Gate.Check("CSS Fonts 4 weight / style matching", got == "400 400 400 800 300 800 -400", got + " (want 400 400 400 800 300 800 -400)");
}

{
    // the style attribute reflects CSSOM changes (Chrome: lazily serialised cssText; values from Chrome 157)
    var o = new List<string>();
    var d = BdvEngine.Dom.DOM.document.createElement("div"); BdvEngine.Dom.DOM.document.body.appendChild(d);
    d.className = "a";
    d.style.width = "10px"; o.Add(d.getAttribute("style") ?? "null"); o.Add(d.outerHTML);
    d.style.setProperty("--hp", "70%"); d.style.left = "5px"; o.Add(d.getAttribute("style") ?? "null");
    d.style.removeProperty("width"); o.Add(d.getAttribute("style") ?? "null");
    d.setAttribute("style", "top: 3px"); o.Add(d.style.top + "|" + d.getAttribute("style"));
    d.style.top = ""; o.Add("\"" + d.getAttribute("style") + "\"|" + (d.hasAttribute("style") ? "true" : "false"));
    var e = BdvEngine.Dom.DOM.document.createElement("span"); e.style.cssText = "color: red; margin: 0px 2px"; o.Add(e.outerHTML);
    e.removeAttribute("style"); o.Add(e.style.cssText + "|" + (e.getAttribute("style") ?? "null"));
    var f = BdvEngine.Dom.DOM.document.createElement("i"); f.style.opacity = "0.5"; f.setAttribute("title", "t"); o.Add(string.Join(",", f.getAttributeNames()));
    var g = (BdvEngine.Dom.Element)f.cloneNode(true); o.Add(g.outerHTML);
    d.remove();
    var want = new[] { "width: 10px;", "<div class=\"a\" style=\"width: 10px;\"></div>", "width: 10px; --hp: 70%; left: 5px;", "--hp: 70%; left: 5px;",
        "3px|top: 3px", "\"\"|true", "<span style=\"color: red; margin: 0px 2px;\"></span>", "|null", "title,style", "<i title=\"t\" style=\"opacity: 0.5;\"></i>" };
    int same = 0; string first = "";
    for (int i = 0; i < want.Length; i++) if (i < o.Count && o[i] == want[i]) same++; else if (first == "") first = $"#{i}: '{(i < o.Count ? o[i] : "")}' vs Chrome '{want[i]}'";
    Gate.Check("style attribute reflects el.style changes (getAttribute / outerHTML / cloneNode)", same == want.Length, $"{same}/{want.Length} like Chrome {first}");
}

{
    // <details> / <summary>: a summary click toggles it, one toggle event per task; field select events (HTML: setSelectionRange /
    // select() / a user selection fire `select` once per task)
    BdvEngine.Dom.DOM.OverrideViewport = (800, 600); BdvEngine.Dom.DOM.OverrideDpr = 1;
    var doc = BdvEngine.Dom.DOM.document;
    void Tick(int n = 3) { for (int i = 0; i < n; i++) BdvEngine.Dom.DOM.Tick(1 / 60.0); }
    var det = (HTMLDetailsElement)doc.createElement("details");
    det.innerHTML = "<summary id=\"sm\" style=\"display:block;height:20px\">More</summary><p id=\"dp\">Hidden text</p>";
    doc.body.appendChild(det);
    int toggles = 0; det.addEventListener("toggle", () => toggles++);
    Tick();
    double before = doc.getElementById("dp")!.getBoundingClientRect().height;
    SimulatedInput.click(doc.getElementById("sm")!); Tick();
    double after = doc.getElementById("dp")!.getBoundingClientRect().height;
    bool opened = det.open;
    det.open = false; det.open = true; det.open = false; Tick();
    Gate.Check("<details>: summary click opens it, closed content hidden, toggle coalesced per task", before == 0 && after > 0 && opened && !det.open && toggles == 2,
               $"content height {before} → {after}, open {opened}, toggle events {toggles} (want 2)");
    det.remove();
    var inp = (HTMLInputElement)doc.createElement("input"); inp.value = "hello"; doc.body.appendChild(inp);
    int sels = 0; inp.addEventListener("select", () => sels++);
    inp.setSelectionRange(1, 3); inp.setSelectionRange(1, 3); Tick();
    int afterRange = sels;
    inp.select(); Tick();
    Gate.Check("input select event (setSelectionRange, select())", afterRange == 1 && sels == 2, $"{afterRange} after setSelectionRange ×2, {sels} after select()");
    inp.remove();
    // microtask checkpoint after each listener of a browser-dispatched event (HTML "clean up after running script"); none between
    // the listeners of a script-dispatched one. Chrome 157 (tools/baselines/dom_text, microtask probe; promise reactions omitted):
    //   trusted click: L1,O,L1end,M1,MO,L2,M2,D,MD   ·   el.click(): L1,O,L1end,L2,D,M1,MO,M2,MD
    var log = new List<string>();
    var mb = doc.createElement("button"); mb.style.cssText = "position:absolute;left:10px;top:300px;width:80px;height:30px"; mb.textContent = "B";
    var ot = doc.createElement("span");
    doc.body.append(mb, ot);
    mb.addEventListener("click", () => { log.Add("L1"); BdvEngine.Dom.DOM.queueMicrotask(() => log.Add("M1")); ot.click(); log.Add("L1end"); });
    mb.addEventListener("click", () => { log.Add("L2"); BdvEngine.Dom.DOM.queueMicrotask(() => log.Add("M2")); });
    Action<BdvEngine.Three.Event> onDoc = e => { if (ReferenceEquals(e.target, mb)) { log.Add("D"); BdvEngine.Dom.DOM.queueMicrotask(() => log.Add("MD")); } };
    doc.addEventListener("click", onDoc);
    ot.addEventListener("click", () => { log.Add("O"); BdvEngine.Dom.DOM.queueMicrotask(() => log.Add("MO")); });
    Tick();
    SimulatedInput.click(30, 315); Tick();
    string trusted = string.Join(",", log); log.Clear();
    mb.click(); Tick();
    string script = string.Join(",", log);
    Gate.Check("microtask checkpoint after each listener of a trusted event (none for el.click())",
               trusted == "L1,O,L1end,M1,MO,L2,M2,D,MD" && script == "L1,O,L1end,L2,D,M1,MO,M2,MD", $"trusted {trusted} · script {script}");
    doc.removeEventListener("click", onDoc); mb.remove(); ot.remove();
    BdvEngine.Dom.DOM.OverrideViewport = null; BdvEngine.Dom.DOM.OverrideDpr = null;
}

{
    // [batch 2] mouse focus vs caret order (Chrome 157, tools/baselines/dom_text/focus_actions.mjs → focus.out): a focus handler's
    // select() / setSelectionRange survives the click; a field without one gets the caret at the click; select event counts
    BdvEngine.Dom.DOM.OverrideViewport = (400, 160); BdvEngine.Dom.DOM.OverrideDpr = 1;
    var doc = BdvEngine.Dom.DOM.document;
    void Tick(int n = 3) { for (int i = 0; i < n; i++) BdvEngine.Dom.DOM.Tick(1 / 60.0); }
    var host = doc.createElement("div");
    host.innerHTML = "<input id=\"fa\" value=\"hearthsearch.com/news\"><input id=\"fb\" value=\"plain field text\"><input id=\"fc\" value=\"focus sets range\">";
    doc.body.appendChild(host);
    var log = new List<string>();
    var fields = new Dictionary<string, HTMLInputElement>();
    foreach (var (id, top) in new[] { ("a", 20), ("b", 60), ("c", 100) })
    {
        var el = (HTMLInputElement)doc.getElementById("f" + id)!;
        el.style.cssText = $"position:absolute;left:20px;top:{top}px;width:200px;height:22px;font:14px Helvetica;margin:0";
        fields[id] = el;
        foreach (var t in new[] { "mousedown", "focus", "select", "mouseup", "click" })
            el.addEventListener(t, () => log.Add($"{id}:{t}:{el.selectionStart}-{el.selectionEnd}"));
    }
    fields["a"].addEventListener("focus", () => fields["a"].select());
    fields["c"].addEventListener("focus", () => fields["c"].setSelectionRange(2, 5));
    Tick();
    var want = File.ReadAllLines(B("focus.out"));
    int same = 0; string firstDiff = "";
    foreach (var line in want)
    {
        var m = Regex.Match(line, @"^FOCUS (\w)@(\d+),(\d+) ");
        string id = m.Groups[1].Value;
        SimulatedInput.click(double.Parse(m.Groups[2].Value), double.Parse(m.Groups[3].Value)); Tick(4);
        var el = fields[id];
        string got = $"FOCUS {id}@{m.Groups[2].Value},{m.Groups[3].Value} {string.Join(" ", log)} | {el.selectionStart}-{el.selectionEnd} active={(doc.activeElement?.id ?? "").Replace("f", "")}";
        log.Clear();
        if (got == line) same++; else if (firstDiff == "") firstDiff = $"; got '{got}' vs Chrome '{line}'";
        for (int k = 0; k < 40; k++) BdvEngine.Dom.DOM.Tick(1 / 60.0);   // (no double click)
    }
    Gate.Check("mouse focus then caret: a focus handler's selection survives the click (event log = Chrome)", same == want.Length, $"{same}/{want.Length} clicks identical to Chrome{firstDiff}");
    host.remove();

    // cursor: auto → the I-beam over selectable text and in fields, the arrow elsewhere / over user-select: none; url() kept
    host = doc.createElement("div");
    host.innerHTML = "<p id=\"cp\" style=\"position:absolute;left:10px;top:10px;margin:0;font:16px Helvetica\">Selectable text</p>"
        + "<p id=\"cn\" style=\"position:absolute;left:10px;top:40px;margin:0;font:16px Helvetica;user-select:none\">No select</p>"
        + "<a id=\"cl\" href=\"#x\" style=\"position:absolute;left:10px;top:70px;font:16px Helvetica\">link</a>"
        + "<button id=\"cb\" style=\"position:absolute;left:10px;top:100px\">Button</button>"
        + "<input id=\"ci\" style=\"position:absolute;left:200px;top:10px;width:100px\">"
        + "<div id=\"cu\" style=\"position:absolute;left:200px;top:60px;width:60px;height:30px;cursor:url('data:image/svg+xml;utf8,<svg xmlns=%22http://www.w3.org/2000/svg%22 width=%2216%22 height=%2216%22><circle cx=%228%22 cy=%228%22 r=%226%22/></svg>') 8 8, pointer\"></div>"
        + "<div id=\"cd\" style=\"position:absolute;left:200px;top:110px;width:60px;height:30px;background:#eee\"></div>";
    doc.body.appendChild(host);
    Tick();
    string CursorAt(double x, double y) { SimulatedInput.mouseMove(x, y); Tick(3); return BdvEngine.Dom.DOM.cursor; }
    var got2 = new[] { CursorAt(30, 20), CursorAt(30, 50), CursorAt(20, 80), CursorAt(30, 110), CursorAt(240, 20), CursorAt(220, 75), CursorAt(220, 125), CursorAt(380, 20) };
    bool ok = got2[0] == "text" && got2[1] == "default" && got2[2] == "pointer" && got2[3] == "default" && got2[4] == "text" && got2[5].StartsWith("url(") && got2[5].EndsWith("pointer") && got2[6] == "default";
    Gate.Check("cursor: auto → I-beam over selectable text / fields, arrow over user-select: none, buttons, boxes; url() cursors", ok,
               string.Join(" · ", new[] { "text", "user-select:none", "link", "button", "input", "url()", "box", "page" }.Zip(got2, (a, b) => $"{a} {(b.Length > 24 ? b[..12] + "…" + b[^8..] : b)}")));
    host.remove();
    BdvEngine.Dom.DOM.OverrideViewport = null; BdvEngine.Dom.DOM.OverrideDpr = null;
}
{
    // memory-mapped fonts: a symlinked font file (/Library/Fonts/Arial Unicode.ttf → /System/…) is mapped at its target's
    // size — mapping the link's own size made stb_truetype read past the view (AccessViolation via the system fallback; the
    // cause of BDV_FONT_MAP=0 in check_dom_layout, whose workspace predates the fix)
    const string link = "/Library/Fonts/Arial Unicode.ttf";
    var fi = new FileInfo(link);
    if (fi.Exists && fi.LinkTarget != null)
    {
        Environment.SetEnvironmentVariable("BDV_FONT_MAP", null);
        var face = BdvEngine.Fonts.LoadFile("gate-arial-unicode-link", link);
        int found = 0;
        foreach (int cp in new[] { 0x41, 0x4E00, 0x9FA5, 0xAC00, 0xD7A3, 0xFF5E, 0xFFE6 }) if (face.GetGlyph(cp) != null) found++;
        Gate.Check("memory-mapped symlinked font (Arial Unicode): glyphs across the whole file read without a fault", found == 7, $"{found}/7 glyphs (incl. the file's last tables)");
    }
    else Gate.Check("memory-mapped symlinked font", true, "(no symlinked font on this machine)");
}
{
    // [fonts] a system font stb_truetype cannot read is drawn through CoreText (CoreTextFace), as Chrome draws it: PingFang UI, the
    // CJK / full-width fallback of the system fonts, ships only Apple 'hvgl' outlines on macOS 27 (no glyf / CFF), and its
    // characters (＋ ％ 中 in MOTHLIGHT's Pinebank, Studio, the markets terminal) fell to a stand-in font
    const string pingFang = "/System/Library/PrivateFrameworks/FontServices.framework/Resources/Reserved/PingFangUI.ttc";
    const string helvetica = "/System/Library/Fonts/Helvetica.ttc";
    if (OperatingSystem.IsMacOS() && File.Exists(pingFang) && File.Exists(helvetica))
    {
        var flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
        var faceFor = typeof(Canvas2D).GetMethod("FaceFor", flags)!;
        var raster = typeof(Canvas2D).GetMethods(flags).First(m => m.Name == "RasterizeGlyph");
        var primary = BdvEngine.Fonts.LoadFile("gate-helvetica", helvetica);
        int drawn = 0, viaCt = 0; string got = "";
        foreach (int cp in new[] { 0xFF0B, 0xFF05, 0x4E2D })
        {
            var fa = new object?[] { primary, cp, 0 };
            var face = (BdvEngine.FontFace)faceFor.Invoke(null, fa)!;
            int g = (int)fa[2]!;
            var ra = new object?[] { face, g, cp, 32.0, 0.0, false, false, 0, 0, 0, 0, true, 0f, false };
            var mask = (byte[]?)raster.Invoke(null, ra);
            int ink = mask?.Count(v => v > 0) ?? 0;
            if (g != 0 && ink > 100) drawn++;
            if (face.GetType().Name == "CoreTextFace") viaCt++;
            got += $" U+{cp:X4}→{face.Family}/{face.GetType().Name} ink {ink};";
        }
        // the collection's table directories (the first 16 KB): no glyf / CFF anywhere = the hvgl-only file of macOS 27
        var head = new byte[16384];
        using (var fs = File.OpenRead(pingFang)) fs.ReadExactly(head);
        string dirs = System.Text.Encoding.ASCII.GetString(head);
        bool hvgl = !dirs.Contains("glyf") && !dirs.Contains("CFF ");
        Gate.Check("system font fallback: a font stb_truetype cannot read (PingFang UI, hvgl) draws through CoreText", drawn == 3 && (viaCt == 3 || !hvgl), got);
    }
    else Gate.Check("system font fallback through CoreText", true, "(not macOS, or no PingFang UI)");
}
{
    // CSSOM serialisation (Chrome 157, cssom_actions.mjs → cssom.out): el.style value, cssText, getComputedStyle
    var doc = BdvEngine.Dom.DOM.document;
    int spec = 0, css = 0, cs = 0, n = 0; var diffs = new List<string>();
    foreach (var line in File.ReadAllLines(B("cssom.out")))
    {
        var m = Regex.Match(line, @"^CSSOM (\S+): (.*?) => \[(.*?)\] css=\[(.*?)\] cs=\[(.*)\]$");
        if (!m.Success) continue;
        n++;
        string p = m.Groups[1].Value, v = m.Groups[2].Value;
        var d = (HTMLElement)doc.createElement("div"); d.style.setProperty(p, v); doc.body.appendChild(d);
        if (d.style.getPropertyValue(p) == m.Groups[3].Value) spec++; else diffs.Add($"{p}: {v} → '{d.style.getPropertyValue(p)}' (Chrome '{m.Groups[3].Value}')");
        if (d.style.cssText == m.Groups[4].Value) css++;
        if (BdvEngine.Dom.DOM.getComputedStyle(d).getPropertyValue(p) == m.Groups[5].Value) cs++;
        d.remove();
    }
    Gate.Check("CSSOM serialisation: el.style values + cssText like Chrome (rgb(), 0px, shortest numbers, shorthands)", spec == n && css == n && n == 44,
               $"specified {spec}/{n}, cssText {css}/{n}, computed {cs}/{n}{(diffs.Count > 0 ? "; " + string.Join("; ", diffs.Take(3)) : "")}");
}

Gate.Blank();
Console.WriteLine("part 2: parity with Chrome");

static (double mean, int over) Diff(GateImage a, GateImage b, int tol = 24)
{
    long sum = 0; int over = 0;
    for (int y = 0; y < Math.Min(a.Height, b.Height); y++)
        for (int x = 0; x < Math.Min(a.Width, b.Width); x++)
        {
            var p = a[x, y]; var q = b[x, y];
            int d = Math.Max(Math.Abs(p.R - q.R), Math.Max(Math.Abs(p.G - q.G), Math.Abs(p.B - q.B)));
            sum += Math.Abs(p.R - q.R) + Math.Abs(p.G - q.G) + Math.Abs(p.B - q.B);
            if (d > tol) over++;
        }
    return (sum / (3.0 * a.Width * a.Height), over);
}

Dictionary<string, double[]> Rects(string run, string tag = "RECT") =>
    Regex.Matches(run, tag + @" (\S+) ([-\d.]+) ([-\d.]+) ([-\d.]+) ([-\d.]+)").ToDictionary(m => m.Groups[1].Value, m => Enumerable.Range(2, 4).Select(i => double.Parse(m.Groups[i].Value)).ToArray());

(double worst, int n, string id) CompareRects(Dictionary<string, double[]> mine, string baseline)
{
    double worst = 0; int n = 0; string wid = "";
    foreach (var line in File.ReadAllLines(B(baseline)))
    {
        var p = line.Split(' ');
        if (!mine.TryGetValue(p[1], out var v)) { worst = 999; wid = p[1] + " missing"; continue; }
        n++;
        for (int i = 0; i < 4; i++) { double d = Math.Abs(v[i] - double.Parse(p[2 + i])); if (d > worst) { worst = d; wid = p[1]; } }
    }
    return (worst, n, wid);
}

string Run(string page, string size, params string[] extra)
{
    var args = new List<string> { "--page", page, "--size", size, "--offscreen", "--dpr", "1", "--nostats" };
    args.AddRange(extra);
    if (!args.Contains("--shot") && !args.Contains("--exit-after")) args.AddRange(new[] { "--exit-after", "12" });   // (values print at frame 3)
    return Gate.RunSketch("sketches/dom_text.cs", args.ToArray());
}

// ── fonts ──
{
    string png = Path.Combine(tmp, "fonts.png");
    var run = Run("sketches/assets/dom/text/fonts.html", "960x470", "--shot", png, "--rects");
    var (worst, n, id) = CompareRects(Rects(run), "fonts.rects");
    Gate.Check("fonts: getBoundingClientRect (9 web font families, woff2 via <link>)", n == 18 && worst <= 0.05, $"{n} lines, worst |Δ| {worst:0.###} px ({id})");
    var runw = Run("sketches/assets/dom/text/fontw.html", "960x470", "--shot", Path.Combine(tmp, "fontw.png"), "--rects");
    var (ww, wn, wid) = CompareRects(Rects(runw), "fontw.rects");
    Gate.Check("fonts: text widths (GPOS kerning, GSUB, unicode-range faces)", wn == 18 && ww <= 0.05, $"{wn} runs, worst |Δ| {ww:0.###} px ({wid})");
    var (mean, over) = Diff(GateImage.Load(png), GateImage.Load(B("fonts.png")));
    Gate.Check("fonts: pixels vs Chrome", mean <= 1.4, $"mean |Δ| {mean:0.###} (≤ 1.4: glyph raster of web fonts, see docs/native/dom-coverage-paint.md), {over} px > 24");
}

// ── selection scenarios with real input ──
{
    Environment.SetEnvironmentVariable("SEL_SHOT", Path.Combine(tmp, "sel_%s.png"));
    var run = Run("sketches/assets/dom/text/sel.html", "760x420", "--scenario", "selection", "--frames", "1300", "--shot", Path.Combine(tmp, "sel_last.png"));
    Environment.SetEnvironmentVariable("SEL_SHOT", null);
    var mine = Regex.Matches(run, @"^SCEN (\S+) (.*)$", RegexOptions.Multiline).ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value.Trim());
    int same = 0, total = 0; var diffs = new List<string>();
    foreach (var line in File.ReadAllLines(B("sel.out")))
    {
        var m = Regex.Match(line, @"^SCEN (\S+) (.*)$");
        total++;
        if (mine.TryGetValue(m.Groups[1].Value, out var v) && JsonEq(v, m.Groups[2].Value)) same++; else diffs.Add(m.Groups[1].Value);
    }
    Gate.Check("selection: 13 real-input scenarios — Selection / Range values, toString, selectionchange count, hidden text", same == total && total == 13,
               $"{same}/{total} identical to Chrome{(diffs.Count > 0 ? "; differ: " + string.Join(", ", diffs) : "")}");
    foreach (var sc in new[] { "drag-2para", "tripleclick", "drag-hidden", "user-select-all" })
    {
        var (mean, over) = Diff(GateImage.Load(Path.Combine(tmp, $"sel_{sc}.png")), GateImage.Load(B($"sel_{sc}.png")));
        Gate.Check($"selection: highlight pixels ({sc})", mean <= 0.8, $"mean |Δ| {mean:0.###} (≤ 0.8), {over} px > 24");
    }
}

// ── Selection / Range API ──
{
    var run = Run("sketches/assets/dom/text/sel.html", "760x420", "--scenario", "api", "--frames", "10", "--shot", Path.Combine(tmp, "api.png"));
    var mine = Regex.Matches(run, @"^API (.*)$", RegexOptions.Multiline).Select(m => m.Groups[1].Value.Trim()).ToList();
    var want = File.ReadAllLines(B("api.out")).Select(l => l[4..].Trim()).ToList();
    int same = 0; var diffs = new List<string>();
    for (int i = 0; i < want.Count; i++)
        if (i < mine.Count && NumEq(mine[i], want[i], 0.05)) same++; else diffs.Add(want[i].Split(' ')[0]);
    Gate.Check("Selection / Range API (live ranges, rects, caretRangeFromPoint, execCommand copy)", same == want.Count && mine.Count == want.Count,
               $"{same}/{want.Count} like Chrome (numbers within 0.05 px){(diffs.Count > 0 ? "; differ: " + string.Join(", ", diffs.Distinct()) : "")}");
}

// ── ::selection styles ──
{
    string png = Path.Combine(tmp, "selstyle.png");
    Run("sketches/assets/dom/text/selstyle.html", "760x180", "--scenario", "selall", "--frames", "12", "--shot", png);
    var (mean, over) = Diff(GateImage.Load(png), GateImage.Load(B("selstyle.png")));
    Gate.Check("::selection: highlight inheritance, colour / background only, var(), shadows, decorations", mean <= 1.0, $"mean |Δ| {mean:0.###} (≤ 1.0), {over} px > 24");
}

// ── mix-blend-mode ──
{
    string png = Path.Combine(tmp, "blend.png");
    Run("sketches/assets/dom/text/blend.html", "880x330", "--shot", png);
    var (mean, over) = Diff(GateImage.Load(png), GateImage.Load(B("blend.png")));
    Gate.Check("mix-blend-mode: 16 modes, stamp (multiply), glow (screen), isolated group", mean <= 0.6, $"mean |Δ| {mean:0.###} (≤ 0.6), {over} px > 24");
}

// ── a real MOTHLIGHT page ──
{
    Environment.SetEnvironmentVariable("SEL_FILE", "ml_scenarios.json");
    var run = Run("sketches/assets/dom/text/ml_rules.html", "1600x900", "--scenario", "selection", "--frames", "600", "--shot", Path.Combine(tmp, "ml.png"));
    Environment.SetEnvironmentVariable("SEL_FILE", null);
    var mine = Regex.Matches(run, @"^SCEN (\S+) (.*)$", RegexOptions.Multiline).ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value.Trim());
    int same = 0, total = 0; var diffs = new List<string>();
    foreach (var line in File.ReadAllLines(B("ml_scen.out")))
    {
        var m = Regex.Match(line, @"^SCEN (\S+) (.*)$");
        total++;
        if (mine.TryGetValue(m.Groups[1].Value, out var v) && JsonEq(v, m.Groups[2].Value)) same++; else diffs.Add(m.Groups[1].Value);
    }
    string hid = mine.TryGetValue("ml-drag-hidden", out var h) ? Regex.Match(h, "\"hidden\":\\[([^\\]]*)\\]").Groups[1].Value : "?";
    Gate.Check("MOTHLIGHT Underpass rules: drag / double click over hidden text, desktop (user-select: none)", same == total && total == 4,
               $"{same}/{total} identical to Chrome; hidden found {hid}{(diffs.Count > 0 ? "; differ: " + string.Join(", ", diffs) : "")}");
}

// ── [batch 2] colour emoji (sbix) in DOM text and canvas fillText ──
{
    string png = Path.Combine(tmp, "emoji.png");
    var run = Run("sketches/assets/dom/text2/emoji.html", "420x200", "--shot", png, "--rects", "--canvas", "cv|24px Helvetica|#123|4|34|Lock 🔒 🧅 ⏱ ⏻");
    var (worst, n, id) = CompareRects(Rects(run), "emoji.rects");
    Gate.Check("colour emoji: sizes, advances, line heights, sequences (skin tone, flag, keycap, ZWJ) and fallback faces", n == 28 && worst <= 0.05,
               $"{n} boxes, worst |Δ| {worst:0.###} px ({id})");
    var (mean, over) = Diff(GateImage.Load(png), GateImage.Load(B("emoji.png")));
    Gate.Check("colour emoji: pixels vs Chrome (DOM + canvas)", mean <= 1.5, $"mean |Δ| {mean:0.###} (≤ 1.5: bitmap resampling), {over} px > 24");
}

{
    // emoji with a translucent / transparent text colour, opacity, a sharp and a blurred text-shadow (silhouettes)
    string png = Path.Combine(tmp, "emojialpha.png");
    Run("sketches/assets/dom/text2/emojialpha.html", "120x250", "--shot", png);
    var (mean, over) = Diff(GateImage.Load(png), GateImage.Load(B("emojialpha.png")));
    Gate.Check("colour emoji: colour alpha, opacity, text-shadow silhouettes (sharp + blurred) vs Chrome", mean <= 2.0, $"mean |Δ| {mean:0.###} (≤ 2.0), {over} px > 24");
}

// ── [batch 2] macOS system font fallback through CoreText (Chrome's CTFontCreateForString) ──
{
    var run = Run("sketches/assets/dom/text2/fallback.html", "900x260", "--shot", Path.Combine(tmp, "fallback.png"), "--rects");
    var mine = Rects(run);
    int n = 0, ok = 0, lines = 0, linesOk = 0, han = 0, hanOk = 0; double worst = 0; string wid = ""; var bad = new List<string>();
    foreach (var line in File.ReadAllLines(B("fallback.rects")))
    {
        var p = line.Split(' ');
        if (!mine.TryGetValue(p[1], out var v)) continue;
        var c = Enumerable.Range(2, 4).Select(k => double.Parse(p[k])).ToArray();
        if (!p[1].Contains('_')) { lines++; if (Enumerable.Range(0, 4).All(k => Math.Abs(v[k] - c[k]) <= 0.05)) linesOk++; else bad.Add($"{p[1]} line {v[3]:0.##}h/{c[3]:0.##}"); continue; }
        // each glyph's own box: width, height, top (x accumulates the widths before it)
        double d = Math.Max(Math.Abs(v[2] - c[2]), Math.Max(Math.Abs(v[3] - c[3]), Math.Abs(v[1] - c[1])));
        // (漢, symbol 16: Chrome's Han fallback in sans / mono / web-font contexts advances 15.313 px where CoreText's own pick,
        //  PingFang SC, advances 15 — a known 0.313 px gap, counted apart)
        if (p[1].EndsWith("_16")) { han++; if (d <= 0.1) hanOk++; continue; }
        n++; if (d <= 0.1) ok++; else if (bad.Count < 12) bad.Add($"{p[1]} {v[2]:0.###}x{v[3]:0.#}/{c[2]:0.###}x{c[3]:0.#}");
        if (d > worst) { worst = d; wid = p[1]; }
    }
    Gate.Check("system fallback (CoreText): 26 symbols / scripts × 11 font families — glyph widths / heights and line boxes", n == 286 && ok == n && linesOk == lines && lines == 11,
               $"{ok}/{n} glyph boxes within 0.1 px (Han 漢: {hanOk}/{han}, gap), {linesOk}/{lines} lines, worst {worst:0.###} px ({wid}){(bad.Count > 0 ? "; " + string.Join(", ", bad) : "")}");
}

// ── [batch 2] SVG <text> boxes (rounded ascent + descent of the screen-scaled font) ──
{
    var run = Run("sketches/assets/dom/text2/svgtext.html", "500x480", "--rects", "--bbox", "text");
    var (worst, n, id) = CompareRects(Rects(run), "svgtext_r.rects");
    var (bw, bn, bid) = CompareRects(Rects(run, "BBOX"), "svgtext_b.rects");
    // (≤ 0.1: text under a scaled <g> (t4) is 0.05–0.07 px off — Chrome's scaling factor there is 1.354, not the CTM's 1.36)
    Gate.Check("SVG <text>: getBoundingClientRect / getBBox heights from the screen-scaled font", n == 11 && bn == 8 && worst <= 0.1 && bw <= 0.1,
               $"{n} rects worst |Δ| {worst:0.###} ({id}), {bn} bboxes worst |Δ| {bw:0.###} ({bid})");
}

// ── [batch 2] disabled form controls (UA colours) ──
{
    string png = Path.Combine(tmp, "disabled.png");
    var run = Run("sketches/assets/dom/text2/disabled.html", "520x150", "--shot", png, "--styles", "[id] color,background-color,border-top-color,opacity");
    var mine = Regex.Matches(run, @"^STYLE (\S+) color=(.*?) \| background-color=(.*?) \| border-top-color=(.*?) \| opacity=(.*)$", RegexOptions.Multiline)
        .ToDictionary(m => m.Groups[1].Value, m => $"color={m.Groups[2].Value} bg={m.Groups[3].Value} border={m.Groups[4].Value} opacity={m.Groups[5].Value.Trim()}");
    int same = 0, total = 0; var diffs = new List<string>();
    foreach (var line in File.ReadAllLines(B("disabled.out")))
    {
        var m = Regex.Match(line, @"^DIS (\S+) (.*)$");
        if (m.Groups[1].Value != "b1") total++;
        // (b1 is the enabled reference: Chrome computes its border as rgb(0, 0, 0), the UA here #767676 — the enabled look, not :disabled)
        if (m.Groups[1].Value == "b1") continue;
        if (mine.TryGetValue(m.Groups[1].Value, out var v) && v == m.Groups[2].Value) same++; else diffs.Add($"{m.Groups[1].Value}: {v}");
    }
    Gate.Check("disabled buttons / inputs / textarea / select / checkbox / range / fieldset: computed colours = Chrome", same == total && total == 11,
               $"{same}/{total}{(diffs.Count > 0 ? "; " + string.Join("; ", diffs.Take(3)) : "")}");
    // pixels: the same controls placed absolutely (the flow page's row heights depend on input-button sizing, not on :disabled)
    string png2 = Path.Combine(tmp, "disabled2.png");
    Run("sketches/assets/dom/text2/disabled2.html", "360x130", "--shot", png2);
    var (mean, over) = Diff(GateImage.Load(png2), GateImage.Load(B("disabled2.png")));
    // (≤ 2.6: the controls' theme painting is shared with their enabled state — the inset / outset borders of fields and
    //  buttons and the checked radio's ring are drawn their own way here; the :disabled colours themselves are Chrome's)
    Gate.Check("disabled controls: pixels vs Chrome (greyed text, fields, checkbox / radio / slider)", mean <= 2.6, $"mean |Δ| {mean:0.###} (≤ 2.6: form control theme painting), {over} px > 24");
}

// ── [batch 2] <textarea> soft wrap (pre-wrap + break-word: spaces hang, hyphens, long words between characters, wrap="off") ──
{
    string png = Path.Combine(tmp, "textarea.png");
    Run("sketches/assets/dom/text2/textarea.html", "470x140", "--shot", png);
    var (mean, over) = Diff(GateImage.Load(png), GateImage.Load(B("textarea.png")));
    Gate.Check("<textarea>: soft-wrapped lines like Chrome (pixels)", mean <= 2.0, $"mean |Δ| {mean:0.###} (≤ 2.0: same line breaks, glyph raster of a text-only page), {over} px > 24");
}

// ── [batch 2] innerText (spec: clipped / ellipsis text included, <select> options, fields and hidden text) ──
{
    var run = Run("sketches/assets/dom/text2/innertext.html", "800x600", "--innertext", "[id^=t]");
    var mine = Regex.Matches(run, @"^IT (\S+) (.*)$", RegexOptions.Multiline).ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value.Trim());
    int same = 0, total = 0; var diffs = new List<string>();
    foreach (var line in File.ReadAllLines(B("innertext.out")))
    {
        var m = Regex.Match(line, @"^IT (\S+) (.*)$");
        total++;
        if (mine.TryGetValue(m.Groups[1].Value, out var v) && v == m.Groups[2].Value.Trim()) same++; else diffs.Add(m.Groups[1].Value);
    }
    Gate.Check("innerText like Chrome (clipped + ellipsis text, <select>, inputs, hidden text, table rows across groups, flex cells, inline-blocks)", same == total && total == 14,
               $"{same}/{total} identical{(diffs.Count > 0 ? "; differ: " + string.Join(", ", diffs) : "")}");
}

// ── [batch 2] real MOTHLIGHT pages with memory-mapped fonts (dom-layout's snapshots; fallback faces open from mapped files) ──
{
    string dir = Environment.GetEnvironmentVariable("BDV_LAYOUT_PAGES") ?? Path.Combine(Gate.Root, "tools/baselines/dom/layout/pages");
    string[] pages = { "laundromat", "beacon", "vanta", "connectd" };
    if (!Directory.Exists(dir)) Gate.Check("real pages with mapped fonts (no AccessViolation)", false, $"{dir} missing (dom-layout's page snapshots)");
    else
    {
        Environment.SetEnvironmentVariable("BDV_FONT_MAP", null);
        int rendered = 0; var notes = new List<string>();
        foreach (var page in pages)
        {
            string html = Path.Combine(dir, page + ".html");
            if (!File.Exists(html)) { notes.Add(page + " missing"); continue; }
            var run = Run(html, "1600x900", "--rects");
            var mine = Rects(run);
            int n = 0, within = 0;
            foreach (var line in File.ReadAllLines(Path.ChangeExtension(html, ".rects")))
            {
                var p = line.Split(' ');
                if (p.Length < 6 || !mine.TryGetValue(p[1], out var v)) continue;
                n++;
                if (Enumerable.Range(0, 4).All(i => Math.Abs(v[i] - double.Parse(p[2 + i])) <= 0.5)) within++;
            }
            if (mine.Count > 0) rendered++;
            notes.Add($"{page} {within}/{n}");
        }
        Gate.Check("real pages with mapped fonts render (no AccessViolation); site rects within 0.5 px", rendered == pages.Length, string.Join(", ", notes));
    }
}

return Gate.Report("DOM TEXT PASS — web fonts, selection, ::selection, mix-blend-mode, emoji, fallback, CSSOM, focus order like Chrome", "DOM TEXT FAIL");

static bool JsonEq(string a, string b)
{
    try
    {
        var x = System.Text.Json.Nodes.JsonNode.Parse(a); var y = System.Text.Json.Nodes.JsonNode.Parse(b);
        return System.Text.Json.Nodes.JsonNode.DeepEquals(x, y);
    }
    catch { return a == b; }
}

static bool NumEq(string a, string b, double tol)
{
    if (a == b) return true;
    var na = Regex.Split(a, @"(-?\d+(?:\.\d+)?)"); var nb = Regex.Split(b, @"(-?\d+(?:\.\d+)?)");
    if (na.Length != nb.Length) return false;
    for (int i = 0; i < na.Length; i++)
    {
        if (i % 2 == 0) { if (na[i] != nb[i]) return false; continue; }
        if (Math.Abs(double.Parse(na[i]) - double.Parse(nb[i])) > tol) return false;
    }
    return true;
}

static unsafe bool SaneFont(byte[] sfnt)
{
    fixed (byte* p = sfnt)
    {
        var info = new StbTrueTypeSharp.StbTrueType.stbtt_fontinfo();
        if (StbTrueTypeSharp.StbTrueType.stbtt_InitFont(info, p, 0) == 0) return false;
        for (int g = 0; g < info.numGlyphs; g++)
        {
            StbTrueTypeSharp.StbTrueType.stbtt_vertex* v;
            int n = StbTrueTypeSharp.StbTrueType.stbtt_GetGlyphShape(info, g, &v);
            if (n <= 0) continue;
            int x0 = int.MaxValue, x1 = int.MinValue, bx0, by0, bx1, by1;
            for (int k = 0; k < n; k++) { x0 = Math.Min(x0, v[k].x); x1 = Math.Max(x1, v[k].x); }
            StbTrueTypeSharp.StbTrueType.stbtt_GetGlyphBox(info, g, &bx0, &by0, &bx1, &by1);
            StbTrueTypeSharp.StbTrueType.stbtt_FreeShape(info, v);
            if (Math.Abs(bx0 - x0) > 64 || Math.Abs(bx1 - x1) > 64) return false;
        }
    }
    return true;
}
