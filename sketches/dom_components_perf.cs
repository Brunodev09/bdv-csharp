#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// BdvEngine.Dom.Components performance — the same trees and steps as mothlight/scripts/port/dom-ui/perf.js (Preact in
// Chrome): median ms per update for Render() alone (diff + DOM updates) and with a forced style + layout (offsetHeight),
// plus the bytes allocated per update. Headless (no window).
//   dotnet run -c Release sketches/dom_components_perf.cs [-- --json out.json]
using System.Diagnostics;
using System.Globalization;
using BdvEngine.Dom;
using BdvEngine.Dom.Components;
using static BdvEngine.Dom.DOM;
using static BdvEngine.Dom.Components.Html;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
DOM.OverrideViewport = (1600, 900);
DOM.OverrideDpr = 1;
var root = document.createElement("div"); root.id = "root"; document.body.appendChild(root);
document.body.style.cssText = "margin:0";
var css = document.createElement("style");
css.textContent = ".list,.rows{margin:0;padding:0;list-style:none;font:12px Arial} .row.hot{color:red} .win{font:13px Arial;width:600px} .sec{margin:4px 0} .it{display:flex;gap:6px} .ic{display:inline-block;height:6px;background:#888}";
document.head.appendChild(css);

// deterministic data: mulberry32 (perf.js)
uint a = 7;
double Rnd() { a += 0x6D2B79F5; uint t = a; t = (t ^ (t >> 15)) * (t | 1); t ^= t + (t ^ (t >> 7)) * (t | 61); return (t ^ (t >> 14)) / 4294967296.0; }
int[] Shuffled(int n) { var r = Enumerable.Range(0, n).ToArray(); for (int i = n - 1; i > 0; i--) { int j = (int)Math.Floor(Rnd() * (i + 1)); (r[i], r[j]) = (r[j], r[i]); } return r; }

var results = new List<(string name, double render, double layout, long bytes, int els, int gcs)>();
void Bench(string name, Action setup, Action<int> step, int n = 30, int warm = 15, int k = 10)
{
    Render(null, root); setup();
    int it = 0;
    for (int i = 0; i < warm; i++) { step(it++); _ = root.offsetHeight; }
    var js = new List<double>(); var all = new List<double>(); long bytes = 0; int bn = 0;
    int gc0 = GC.CollectionCount(0) + GC.CollectionCount(1) * 1000 + GC.CollectionCount(2) * 1000000;
    for (int s = 0; s < n; s++)
    {
        _ = root.offsetHeight;
        long b0 = GC.GetAllocatedBytesForCurrentThread();
        long t0 = Stopwatch.GetTimestamp();
        for (int j = 0; j < k; j++) step(it++);
        js.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds / k);
        bytes += GC.GetAllocatedBytesForCurrentThread() - b0; bn += k;
        _ = root.offsetHeight;
        t0 = Stopwatch.GetTimestamp();
        for (int j = 0; j < k; j++) { step(it++); _ = root.offsetHeight; }
        all.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds / k);
    }
    double Med(List<double> l) { l.Sort(); return l[l.Count / 2]; }
    int gc1 = GC.CollectionCount(0) + GC.CollectionCount(1) * 1000 + GC.CollectionCount(2) * 1000000;
    results.Add((name, Med(js), Med(all), bytes / bn, root.querySelectorAll("*").Count, gc1 - gc0));
}

// pass 0 warms the JIT (tiered compilation); passes 1–3 are measured and each case reports its best pass — the same
// methodology as perf.mjs on the Chrome side (best of 3 runs of medians)
var passes = new List<List<(string name, double render, double layout, long bytes, int els, int gcs)>>();
for (int pass = 0; pass < 4; pass++) {
results.Clear();
Bench("list2k: mount", () => { }, i => { Render(null, root); Render(C(P.List2k, new P.ListP(0, -1)), root); }, 15, 3, 3);
Bench("list2k: mount, imperative DOM", () => { }, i =>
{
    Render(null, root);
    while (root.lastChild != null) root.removeChild(root.lastChild);
    var ul = document.createElement("ul"); ul.className = "list";
    for (int r = 0; r < 2000; r++)
    {
        var li = document.createElement("li"); li.className = "row";
        li.append("Row ", r.ToString(CultureInfo.InvariantCulture), ": ", (r * 3).ToString(CultureInfo.InvariantCulture));
        ul.appendChild(li);
    }
    root.appendChild(ul);
}, 15, 3, 3);
Bench("list2k: every row changes", () => Render(C(P.List2k, new P.ListP(0, -1)), root), i => Render(C(P.List2k, new P.ListP(i + 1, -1)), root), 20, 10, 5);
Bench("list2k: one row changes", () => Render(C(P.List2k, new P.ListP(0, -1)), root), i => Render(C(P.List2k, new P.ListP(0, i % 2000)), root), 20, 10, 5);
var orders = Enumerable.Range(0, 80).Select(_ => Shuffled(100)).ToArray();
var fwd = Enumerable.Range(0, 100).ToArray(); var rev = fwd.Reverse().ToArray();
Bench("reorder100: reverse", () => Render(C(P.Rows, fwd), root), i => Render(C(P.Rows, i % 2 != 0 ? fwd : rev), root));
Bench("reorder100: shuffle", () => Render(C(P.Rows, fwd), root), i => Render(C(P.Rows, orders[i % orders.Length]), root));
Bench("window500: 10 Hz tick", () => Render(C(P.Win, 0), root), i => Render(C(P.Win, i + 1), root));
// the reconciler alone: two identical prebuilt trees (new VNode objects each time, nothing to change in the DOM)
var trees = new[] { P.WinTree(1), P.WinTree(1) };
Bench("window500: reconcile only", () => Render(trees[0], root), i => Render(trees[i & 1], root));
if (pass > 0) passes.Add(results.ToList());
}
results.Clear();
for (int c = 0; c < passes[0].Count; c++)
{
    var all = passes.Select(p => p[c]).ToList();
    var best = all.OrderBy(x => x.render).First();
    results.Add((best.name, best.render, all.Min(x => x.layout), best.bytes, best.els, all.Sum(x => x.gcs)));
}

foreach (var r in results)
    Console.WriteLine($"PERF {r.name,-30} render {r.render:0.000} ms   + style/layout {r.layout:0.000} ms   alloc {r.bytes / 1024.0:0.0} KB/update   ({r.els} elements, GCs {r.gcs % 1000}/{r.gcs / 1000 % 1000}/{r.gcs / 1000000})");
if (Environment.GetCommandLineArgs().SkipWhile(x => x != "--json").Skip(1).FirstOrDefault() is string jo)
    File.WriteAllText(jo, System.Text.Json.JsonSerializer.Serialize(results.Select(r => new { r.name, r.render, renderLayout = r.layout, r.bytes, elements = r.els })));

static class P
{
    public sealed record ListP(int V, int Hot);
    // A: a 2000-row keyed list (li text)
    public static VNode List2k(ListP p) =>
        Ul(new() { Class = "list" }, Enumerable.Range(0, 2000).Select(i => Li(new() { Key = i, Class = i == p.Hot ? "row hot" : "row" }, "Row ", i, ": ", i == p.Hot || p.V != 0 ? i * 3 + p.V : i * 3)));

    // B: 100 keyed component rows, reordered
    public sealed record RowP(int Id, string Label);
    static VNode Row(RowP p) => Li(new() { Class = "r" }, Span(new() { Class = "id" }, p.Id), B(p.Label), I(new() { Class = "x" }));
    public static VNode Rows(int[] order) => Ul(new() { Class = "rows" }, order.Select(id => C(Row, new RowP(id, "item " + id)).WithKey(id)));

    // C: a ~500-element window, 10 sections × 10 rows of components; only a clock changes
    public sealed record ItemP(int S, int I);
    static VNode Item(ItemP p) => Li(new() { Class = "it" + (p.I % 3 == 0 ? " alt" : "") },
        Span(new() { Class = "nm" }, "Item ", p.S, ".", p.I), B(new() { Class = "vl" }, (p.S * 10 + p.I) * 7), I(new() { Class = "ic", Style = new() { Width = 8 + p.I, Opacity = 0.5 } }));
    static VNode Section(int s) => El("section", new() { Class = "sec" }, H3("Section ", s), Ul(Enumerable.Range(0, 10).Select(i => C(Item, new ItemP(s, i)).WithKey(i))));
    /// <summary>The whole window as plain VNodes (components expanded), for timing the diff alone.</summary>
    public static VNode WinTree(int tick) => Div(new() { Class = "win" },
        Header(new() { Class = "bar" }, B("Window"), Span(new() { Class = "clock" }, "tick ", tick)),
        Enumerable.Range(0, 10).Select(s => El("section", new() { Key = s, Class = "sec" }, H3("Section ", s), Ul(Enumerable.Range(0, 10).Select(i => Item(new ItemP(s, i)).WithKey(i)).ToArray()))).ToArray());
    public static VNode Win(int tick) => Div(new() { Class = "win" },
        Header(new() { Class = "bar" }, B("Window"), Span(new() { Class = "clock" }, "tick ", tick)),
        Enumerable.Range(0, 10).Select(s => C(Section, s).WithKey(s)));
}
