#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
#:property JsonSerializerIsReflectionEnabledByDefault=true
// HTML DOM layout gate — the layout features MOTHLIGHT needs, against Chrome (BdvEngine.Dom.Layout).
//
//   dotnet run tools/check_dom_layout.cs            (from the repo root; ~3 minutes, renders offscreen)
//
// Part 1 — headless (no window): incremental layout of the new features through the web API — a table relays out like a
//   fresh one after a cell changes, floats move the lines, sticky boxes follow scrollTop, @container rules follow the
//   container's width, counters renumber after an insert, -webkit-line-clamp heights, columns, vertical writing modes.
// Part 2 — parity with Chrome (baselines in tools/baselines/dom/layout, made by probe_layout.mjs in that folder):
//   getBoundingClientRect of every id'd element of each test page (≤ 0.05 px: LayoutUnit precision of text widths) and
//   the pixels (mean |Δ|) — tables (auto / fixed / spans / collapsed borders), floats, sticky, line-clamp, overflow-wrap,
//   container queries, lists + counters, multi-column, box-decoration-break, writing modes, form-control baselines.
// Part 3 — real MOTHLIGHT pages (static snapshots made by mothlight/scripts/port/engine-dom-layout-snap.mjs): the rects of
//   the site page (.ml-page subtree) vs Chrome; most of the remaining differences are text widths of fonts the snapshots
//   cannot carry (@font-face rules are stripped on both sides, the engine aliases 'Inter' to Helvetica Neue).
using System.Globalization;
using System.Text.RegularExpressions;
using BdvEngine;
using BdvEngine.Dom;
using GateKit;
using static BdvEngine.Dom.DOM;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Gate.TimeoutSeconds = 900;
Console.WriteLine("DOM layout gate — part 1: headless incremental layout");
DOM.OverrideViewport = (800, 600);
DOM.OverrideDpr = 1;
void Tick(int frames = 1) { for (int i = 0; i < frames; i++) DOM.Tick(1 / 60.0); }
var css = document.createElement("style");
css.textContent = """
    body { margin: 0; font: 14px Arial }
    table.t { border-collapse: collapse } table.t td { border: 1px solid #000; padding: 2px 4px }
    .fl { float: left; width: 40px; height: 30px }
    .sc { height: 100px; overflow: auto } .st { position: sticky; top: 0 } .it { height: 40px }
    .cq { container-type: inline-size } @container (max-width: 300px) { .cqc { color: rgb(255, 0, 0) } }
    .cnt { counter-reset: n } .cnt span { counter-increment: n; display: inline-block } .cnt span::before { content: counter(n) ". " }
    .lc { display: -webkit-box; -webkit-box-orient: vertical; -webkit-line-clamp: 2; overflow: hidden; width: 100px; line-height: 20px }
    .mc { columns: 2; column-gap: 20px; width: 220px } .mc div { height: 20px }
    .vr { writing-mode: vertical-rl; font: 10px Arial; height: 80px; display: inline-block }
    """;
document.head.appendChild(css);
var root = document.createElement("div"); document.body.appendChild(root);
string R(Element e) { var r = e.getBoundingClientRect(); return $"{r.x:0.###},{r.y:0.###} {r.width:0.###}×{r.height:0.###}"; }

// tables: change a cell's text → the same geometry as a table built fresh with that text
root.innerHTML = "<table class=t id=ta><tr><td id=ta1>a</td><td id=ta2>bb</td></tr><tr><td>ccc</td><td>d</td></tr></table>" +
                 "<table class=t id=tb><tr><td id=tb1>a much longer text</td><td id=tb2>bb</td></tr><tr><td>ccc</td><td>d</td></tr></table>";
Tick();
string before = R(document.getElementById("ta2")!);
document.getElementById("ta1")!.textContent = "a much longer text";
Tick();
var ta2 = document.getElementById("ta2")!.getBoundingClientRect(); var tb2 = document.getElementById("tb2")!.getBoundingClientRect();
Gate.Check("table: incremental relayout = fresh table", ta2.x == tb2.x && ta2.width == tb2.width && ta2.height == tb2.height,
           $"cell 2 {before} → {R(document.getElementById("ta2")!)} (fresh table: {R(document.getElementById("tb2")!)})");
Gate.Check("table: computed display / border-collapse", getComputedStyle(document.getElementById("ta1")!).display == "table-cell"
           && getComputedStyle(document.getElementById("ta")!).display == "table" && getComputedStyle(document.getElementById("ta")!).borderCollapse == "collapse",
           $"{getComputedStyle(document.getElementById("ta1")!).display} / {getComputedStyle(document.getElementById("ta")!).display}");

// floats: lines start after the float; widening it moves them
root.innerHTML = "<div style='width:200px'><div class=fl id=f1></div><span id=fs>text beside</span></div>";
Tick();
float x0 = (float)document.getElementById("fs")!.getBoundingClientRect().x;
((HTMLElement)document.getElementById("f1")!).style.width = "70px";
Tick();
float x1 = (float)document.getElementById("fs")!.getBoundingClientRect().x;
Gate.Check("floats: lines avoid the float, follow its width", x0 == 40 && x1 == 70, $"text x {x0} → {x1} (40 → 70)");

// sticky: follows scrollTop
root.innerHTML = "<div class=sc id=sc><div class=it></div><div class=st id=st>head</div><div class=it></div><div class=it></div><div class=it></div><div class=it></div></div>";
Tick();
float s0 = (float)document.getElementById("st")!.getBoundingClientRect().y;
document.getElementById("sc")!.scrollTop = 90;
Tick();
float s1 = (float)document.getElementById("st")!.getBoundingClientRect().y;
Gate.Check("sticky: sticks at the scroller's top", s0 == 40 && s1 == 0, $"y {s0} → {s1} after scrollTop 90 (40 → 0)");

// container queries
root.innerHTML = "<div class=cq id=cq style='width:400px'><span class=cqc id=cqc>x</span></div>";
Tick();
string c0 = getComputedStyle(document.getElementById("cqc")!).color;
((HTMLElement)document.getElementById("cq")!).style.width = "250px";
Tick();
string c1 = getComputedStyle(document.getElementById("cqc")!).color;
Gate.Check("@container: rules follow the container's width", c0 == "rgb(0, 0, 0)" && c1 == "rgb(255, 0, 0)", $"{c0} → {c1}");

// [dom-layout] out-of-flow relayout roots: a child hidden under #r (marks stop at #r, a relayout root) in the same frame as
// #w changes width (an outer root whose layout reaches #r before ProcessRoots does) — #r must build its new boxes first
// (MOTHLIGHT: a step label hidden by @container in a Veil window kept its width, the bar overflowed)
root.innerHTML = "<div id=ow style='position:absolute;left:0;top:0;width:500px'><div>hello</div><div id=ov style='position:absolute;left:0;top:30px;right:0'>" +
                 "<div><div id=or style='position:absolute;left:0;top:0;right:0'><div id=obar style='display:flex'>" +
                 "<span id=oit style='flex:none;display:flex;gap:7px;padding:0 10px'><i style='flex:none;width:18px;height:18px'></i><span class=olbl>Ownership &amp; control</span></span>" +
                 "</div></div></div></div></div>";
var hideCss = document.createElement("style"); hideCss.textContent = "#obar.narrow .olbl { display: none }"; document.head.appendChild(hideCss);
Tick();
double ow0 = ((HTMLElement)document.getElementById("oit")!).offsetWidth;
document.getElementById("obar")!.classList.add("narrow");
((HTMLElement)document.getElementById("ow")!).style.width = "480px";
Tick();
double ow1 = ((HTMLElement)document.getElementById("oit")!).offsetWidth;
Gate.Check("out-of-flow root reached by an outer layout builds its boxes first", ow0 > 60 && ow1 == 38, $"item width {ow0} → {ow1} (→ 38: the hidden label gives up its width)");
hideCss.remove();

// counters renumber after an insert
root.innerHTML = "<div class=cnt id=cnt><span id=n1>a</span> <span id=n2>b</span></div>";
Tick();
float w0 = (float)document.getElementById("n2")!.getBoundingClientRect().width;
for (int i = 0; i < 9; i++) { var sp = document.createElement("span"); sp.textContent = "z"; document.getElementById("cnt")!.insertBefore(sp, document.getElementById("n1")); }
Tick();
float w1 = (float)document.getElementById("n2")!.getBoundingClientRect().width;
Gate.Check("counters: renumber after an insert (\"2. b\" → \"11. b\")", w1 > w0 + 5, $"width {w0:0.##} → {w1:0.##}");

// line clamp, columns, vertical writing mode
root.innerHTML = "<div class=lc id=lc>one two three four five six seven eight nine ten eleven twelve</div>" +
                 "<div class=mc id=mc><div id=m1>a</div><div>b</div><div id=m3>c</div><div>d</div></div><span class=vr id=vr>vertical text</span>";
Tick();
var lcr = document.getElementById("lc")!.getBoundingClientRect();
var m3 = document.getElementById("m3")!.getBoundingClientRect();
var vr = document.getElementById("vr")!.getBoundingClientRect();
Gate.Check("-webkit-line-clamp: 2 lines", lcr.height == 40, $"height {lcr.height} (40)");
Gate.Check("columns: 2 balanced columns", m3.x == 120 && document.getElementById("mc")!.getBoundingClientRect().height == 40, $"third item at x {m3.x} (120), height {document.getElementById("mc")!.getBoundingClientRect().height} (40)");
Gate.Check("writing-mode: vertical-rl box", vr.width < 15 && vr.height == 80, $"{vr.width}×{vr.height}");
root.remove();
DOM.OverrideViewport = null; DOM.OverrideDpr = null;

// ═════════════════════════════════════════════════════════════════════════════ part 2
Gate.Blank();
Console.WriteLine("part 2: test pages vs Chrome (rects + pixels)");
string dir = Path.Combine(Gate.Root, "tools/baselines/dom/layout");
string tmp = Path.Combine(Path.GetTempPath(), "bdv_dom_layout_gate");
Directory.CreateDirectory(tmp);
Environment.SetEnvironmentVariable("BDV_FONT_MAP", "0");   // (the memory-mapped font path crashes on some fallback fonts)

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

(int n, int missing, double worst, string worstId, int within) Compare(string run, string rectsFile, double tol)
{
    var mine = Regex.Matches(run, @"RECT (\S+) ([-\d.]+) ([-\d.]+) ([-\d.]+) ([-\d.]+)").GroupBy(m => m.Groups[1].Value).ToDictionary(g => g.Key, g => Enumerable.Range(2, 4).Select(i => double.Parse(g.First().Groups[i].Value)).ToArray());
    double worst = 0; int n = 0, missing = 0, ok = 0; string worstId = "";
    foreach (var line in File.ReadAllLines(rectsFile))
    {
        var p = line.Split(' ');
        if (p.Length < 6) continue;
        if (!mine.TryGetValue(p[1], out var v)) { missing++; continue; }
        n++;
        double d = 0;
        for (int i = 0; i < 4; i++) d = Math.Max(d, Math.Abs(v[i] - double.Parse(p[2 + i])));
        if (d <= tol) ok++;
        if (d > worst) { worst = d; worstId = p[1]; }
    }
    return (n, missing, worst, worstId, ok);
}

// page → pixel threshold (mean |Δ| per channel; text antialiasing and dashed / double border painting differ a little)
foreach (var (page, meanMax) in new[] {
             ("tables0", 1.6), ("tables1", 1.4), ("tables2", 0.8), ("tables3", 0.9), ("tablebase", 0.8), ("floats1", 3.0), ("floats2", 0.6),
             ("sticky1", 0.4), ("lineclamp", 3.2), ("overflowwrap", 0.9), ("container", 1.0), ("lists", 1.2), ("multicol", 1.0),
             ("boxdeco", 2.6), ("writingmode", 1.8), ("absflex", 0.6), ("flexmisc", 1.0) })
{
    string html = Path.Combine(dir, page + ".html");
    if (!File.Exists(html)) { Gate.Check($"{page}: baseline page", false, "missing"); continue; }
    string size = Regex.Match(File.ReadAllText(html), @"<!--\s*size\s+(\d+x\d+)").Groups[1].Value;
    if (size.Length == 0) size = "800x600";
    string png = Path.Combine(tmp, page + ".png");
    var run = Gate.RunSketch("sketches/dom_page.cs", "--page", html, "--shot", png, "--size", size, "--offscreen", "--dpr", "1", "--nostats", "--rects");
    var (n, missing, worst, worstId, _) = Compare(run, Path.Combine(dir, page + ".rects"), 0.05);
    Gate.Check($"{page}: getBoundingClientRect", missing == 0 && n > 0 && worst <= 0.05, $"{n} elements, worst |Δ| {worst:0.###} px ({worstId}){(missing > 0 ? $", {missing} missing" : "")}");
    var (mean, over) = Diff(GateImage.Load(png), GateImage.Load(Path.Combine(dir, page + ".png")));
    Gate.Check($"{page}: pixels vs Chrome", mean <= meanMax, $"mean |Δ| {mean:0.###} (≤ {meanMax}), {over} px > 24");
}

// ═════════════════════════════════════════════════════════════════════════════ part 3
Gate.Blank();
Console.WriteLine("part 3: real MOTHLIGHT pages (static snapshots, site content) vs Chrome");
foreach (var file in Directory.GetFiles(Path.Combine(dir, "pages"), "*.html").OrderBy(f => f))
{
    string page = Path.GetFileNameWithoutExtension(file);
    string rects = Path.ChangeExtension(file, ".rects");
    if (!File.Exists(rects)) continue;
    var run = Gate.RunSketch("sketches/dom_page.cs", "--page", file, "--shot", Path.Combine(tmp, "p_" + page + ".png"), "--size", "1600x900", "--offscreen", "--dpr", "1", "--nostats", "--rects", "--within", ".ml-page");
    var (n, missing, worst, worstId, within) = Compare(run, rects, 0.5);
    double pct = n == 0 ? 0 : 100.0 * within / n;
    double need = PageThreshold(page);
    Gate.Check($"MOTHLIGHT {page}: site rects within 0.5 px", n > 0 && missing == 0 && pct >= need, $"{within}/{n} ({pct:0.#} %, ≥ {need} %), worst {worst:0.#} px ({worstId})");
}

return Gate.Report("DOM LAYOUT PASS — tables, floats, sticky, @container, line-clamp, columns, lists + counters, writing modes = Chrome", "DOM LAYOUT FAIL");

// the measured share of each page minus a small margin where a font difference (not layout) moves the rest — see
// docs/native/dom-coverage.md: macOS fallback faces (laundromat ① → Chrome Hiragino Sans, engine Songti SC: line boxes 2px
// taller; beacon ⚠; vanta ▾ + SVG <text> bbox heights) and colour emoji the engine does not have (connectd 👍 ❤️ 🖼)
static double PageThreshold(string page) => page switch { "laundromat" => 66, "beacon" => 86, "connectd" => 87, "vanta" => 87, _ => 90 };
