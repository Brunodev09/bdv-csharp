#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
#:property JsonSerializerIsReflectionEnabledByDefault=true
// BdvEngine.Dom.Components gate — Preact for C#, checked against real Preact in Chrome.
//
//   dotnet run tools/check_dom_components.cs            (from the repo root)
//
// Part 1 — semantics (headless, in-process): eleven scenarios (lifecycle order, batching and bail-outs, keyed / unkeyed
//   children with node identity, context through memo / shouldComponentUpdate, error boundaries, events between listeners,
//   controlled inputs, refs + portals, reducer / memo / callback / external store, fragments, class lifecycle) ported line
//   by line from mothlight/scripts/port/dom-ui/semantics.js; every render / effect / cleanup / lifecycle line must equal the
//   log real Preact 10.29 produced in Chrome (tools/baselines/dom_components/semantics.json, made by semantics.mjs).
// Part 2 — the worked examples (sketches/dom_components.cs: kernel/ui.tsx, sites-c/lastseen.tsx, tumbler/): the DOM they
//   produce equals Preact's (tag / attribute / style / text tree) and the pixels match Chrome's shot of the TS components.
// Part 3 — performance vs Preact in Chrome on the same trees (tools/baselines/dom_components/perf.json).
using System.Globalization;
using System.Text;
using System.Text.Json;
using BdvEngine.Dom;
using BdvEngine.Dom.Components;
using GateKit;
using static BdvEngine.Dom.DOM;
using static BdvEngine.Dom.Components.Html;
using static BdvEngine.Dom.Components.Hooks;
using static Sem;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Gate.TimeoutSeconds = 900;
Console.WriteLine("DOM components gate — part 1: semantics vs Preact (Chrome)");

DOM.OverrideViewport = (800, 600);
DOM.OverrideDpr = 1;
var css = document.createElement("style");
css.textContent = "body{margin:0;font:14px Arial} input,select{width:200px;display:block} button{display:block}";
document.head.appendChild(css);
var rootEl = document.createElement("div"); rootEl.id = "root"; document.body.appendChild(rootEl);
var hostEl = document.createElement("div"); hostEl.id = "portal-host"; document.body.appendChild(hostEl);
Sem.Root = rootEl;

var baseline = JsonDocument.Parse(File.ReadAllText(Path.Combine(Gate.Root, "tools/baselines/dom_components/semantics.json"))).RootElement;
var scenarios = Scenarios.All();
int sameLines = 0, totalLines = 0;
foreach (var (name, sc) in scenarios)
{
    var mine = Run(sc);
    var chrome = baseline.GetProperty(name).EnumerateArray().Select(e => e.GetString()!).ToList();
    totalLines += chrome.Count;
    int first = -1;
    for (int i = 0; i < Math.Max(mine.Count, chrome.Count); i++)
        if (i >= mine.Count || i >= chrome.Count || mine[i] != chrome[i]) { first = i; break; }
    sameLines += first < 0 ? chrome.Count : first;
    string detail = first < 0 ? $"{chrome.Count} log lines identical"
        : $"line {first + 1}: C# '{(first < mine.Count ? mine[first] : "<end>")}' vs Chrome '{(first < chrome.Count ? chrome[first] : "<end>")}'" +
          $" (context: …{string.Join(" | ", chrome.Skip(Math.Max(0, first - 3)).Take(3))})";
    Gate.Check($"semantics: {name}", first < 0, detail);
    if (first >= 0 && Environment.GetEnvironmentVariable("SEM_DUMP") == "1")
        for (int i = 0; i < Math.Max(mine.Count, chrome.Count); i++)
            Console.WriteLine($"    {(i < mine.Count && i < chrome.Count && mine[i] == chrome[i] ? "  " : "!!")} {(i < mine.Count ? mine[i] : "<end>"),-50} {(i < chrome.Count ? chrome[i] : "<end>")}");
}
Gate.Info($"{sameLines}/{totalLines} log lines equal to Preact's");

{
    // UseStore = the game's useGame(hz): bumps within a frame → one re-render; a bump inside 1/hz is delayed, not lost
    var store = new Store();
    int renders = 0;
    VNode Watcher() { var v = UseStore(store, 10); renders++; return Span(v); }
    Render(C(Watcher), rootEl); Settle();
    int r0 = renders;
    for (int i = 0; i < 5; i++) store.Bump();
    Settle();
    int r1 = renders;
    store.Bump(); Settle();
    int r2 = renders;
    Gate.Check("UseStore (useGame): 5 bumps in a frame → 1 re-render; a throttled bump lands", r1 - r0 == 1 && r2 - r1 == 1 && rootEl.textContent == "6",
               $"re-renders {r1 - r0} then {r2 - r1}, shows '{rootEl.textContent}' (version {store.Version})");
    Render(null, rootEl);
}
{
    // hook misuse → a clear error naming the component, caught by the boundary above it
    string? caught = null;
    bool flip = false;
    VNode Flaky() { if (flip) UseEffect(() => { }); var (x, _) = UseState(1); if (!flip) UseEffect(() => { }); return B(x); }
    VNode Guard() { var (err, _) = UseErrorBoundary((e, _) => caught = e.Message); return err != null ? I("caught") : C(Flaky); }
    Render(C(Guard), rootEl); Settle();
    flip = true;
    Render(C(Guard), rootEl); Settle();
    Gate.Check("hook order misuse → HookOrderException to the boundary", caught != null && caught.Contains("Flaky") && caught.Contains("hook #1") && rootEl.textContent == "caught",
               caught ?? "no error");
    Render(null, rootEl);
    Flush();
}

static List<string> Run(Scenario sc)
{
    Log.Clear();
    Log.Add("== mount");
    sc.Mount();
    Settle();
    sc.After?.Invoke();
    foreach (var s in sc.Steps)
    {
        Log.Add("== " + s.Name);
        s.Run?.Invoke();
        if (s.Click != null) SimulatedInput.click(Q(s.Click));
        if (s.Type != null) SimulatedInput.type(s.Type);
        Settle();
        s.After?.Invoke();
    }
    return Log.ToList();
}

// ═════════════════════════════════════════════════════════════════════════════ part 2
Gate.Blank();
Console.WriteLine("part 2: worked examples (kernel/ui.tsx, sites-c/lastseen.tsx, tumbler/) — DOM and pixels vs Chrome");
string tmp = Path.Combine(Path.GetTempPath(), "bdv_dom_components_gate");
Directory.CreateDirectory(tmp);
string A(string f) => Path.Combine(Gate.Root, "sketches/assets/dom_components", f);

static double MeanDiff(GateImage a, GateImage b, int x0, int y0, int x1, int y1)
{
    long sum = 0; long n = 0;
    for (int y = y0; y < Math.Min(y1, Math.Min(a.Height, b.Height)); y++)
        for (int x = x0; x < Math.Min(x1, Math.Min(a.Width, b.Width)); x++)
        {
            var p = a[x, y]; var q = b[x, y];
            sum += Math.Abs(p.R - q.R) + Math.Abs(p.G - q.G) + Math.Abs(p.B - q.B); n++;
        }
    return sum / (3.0 * Math.Max(1, n));
}

// (scene, size, pixel checks: name, crop, max mean |Δ|) against Chrome running the TS with the game's web fonts (the engine
// loads the same @fontsource woff2 files). Measured 2026-12-01 on main: Tumbler + Relay 0.99, /found 1.37, banner + nav
// 1.61, ui.tsx widgets 0.66 — the rest is anti-aliasing of rotated text and the FOUND stamp's blend over the photos.
var examples = new (string scene, string size, (string what, int[] crop, double max)[] px)[]
{
    ("tumbler", "1600x900", new[] { ("Tumbler + Relay windows", new[] { 20, 20, 1500, 600 }, 1.2) }),
    ("found", "1200x1800", new[] { ("LAST SEEN /found page", new[] { 0, 0, 1200, 1800 }, 1.7) }),
    ("lastseen", "1200x2400", new[] { ("LAST SEEN / banner + nav", new[] { 130, 0, 1070, 210 }, 2.0) }),
    ("lastseen3", "1200x2400", new[] { ("LAST SEEN / (sanity 30) banner + nav", new[] { 130, 0, 1070, 210 }, 2.0) }),
    ("ui", "1600x900", new[] { ("ui.tsx widgets above the table", new[] { 0, 0, 560, 360 }, 1.0) }),
};
// engine layout gaps still open (reported, not gated): LAST SEEN's tear-off tabs need writing-mode: vertical-rl (the flyer
// grid widens), ui.tsx's Table needs table layout (dom-layout)
var pending = new (string scene, string what, int[] crop)[]
{
    ("lastseen", "whole page (tabs: writing-mode: vertical-rl)", new[] { 0, 0, 1200, 2400 }),
    ("lastseen3", "whole page (tabs: writing-mode: vertical-rl)", new[] { 0, 0, 1200, 2400 }),
    ("ui", "ui.tsx Table (table layout)", new[] { 0, 360, 560, 500 }),
};
foreach (var (scene, size, px) in examples)
{
    string png = Path.Combine(tmp, scene + ".png"), dom = Path.Combine(tmp, scene + ".dom.txt");
    var run = Gate.RunSketch("sketches/dom_components.cs", "--scene", scene, "--shot", png, "--size", size, "--offscreen", "--dpr", "1", "--nostats", "--frames", "12", "--dom", dom);
    int lines = Gate.Int(run, @"DOM lines: C# (\d+)"), chromeLines = Gate.Int(run, @"Chrome (\d+), \d+ differ"), differ = Gate.Int(run, @"(\d+) differ");
    Gate.Check($"{scene}: DOM = Preact's", lines > 0 && lines == chromeLines && differ == 0,
               $"{lines}/{chromeLines} canonical lines (tags, attributes, style props, values, text), {differ} differ" + (differ > 0 ? " — " + Gate.Text(run, @"first difference at line (.*)") : ""));
    if (!File.Exists(png)) { Gate.Check($"{scene}: shot", false, "no screenshot"); continue; }
    var mine = GateImage.Load(png);
    var chromePng = GateImage.Load(A(scene + ".png"));
    foreach (var (what, c, max) in px)
    {
        double mean = MeanDiff(mine, chromePng, c[0], c[1], c[2], c[3]);
        Gate.Check($"{scene}: pixels vs Chrome — {what}", mean <= max, $"mean |Δ| {mean:0.###} (≤ {max}) vs {scene}.png (Chrome, the game's web fonts)");
    }
    foreach (var (ps, what, c) in pending)
        if (ps == scene) Gate.Info($"{scene}: {what} vs Chrome: mean |Δ| {MeanDiff(mine, chromePng, c[0], c[1], c[2], c[3]):0.###} — waits on dom-layout");
}

// ═════════════════════════════════════════════════════════════════════════════ part 3
Gate.Blank();
Console.WriteLine("part 3: performance vs Preact 10.29 in Chrome (same trees; Release; median ms per update, best of 3 runs on both sides)");
{
    var chrome = JsonDocument.Parse(File.ReadAllText(Path.Combine(Gate.Root, "tools/baselines/dom_components/perf.json"))).RootElement
        .EnumerateArray().ToDictionary(e => e.GetProperty("name").GetString()!, e => (render: e.GetProperty("render").GetDouble(), layout: e.GetProperty("renderLayout").GetDouble()));
    var psi = new System.Diagnostics.ProcessStartInfo("dotnet") { WorkingDirectory = Gate.Root, RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (var a in new[] { "run", "-c", "Release", "sketches/dom_components_perf.cs" }) psi.ArgumentList.Add(a);
    string outp;
    using (var p = System.Diagnostics.Process.Start(psi)!)
    {
        var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
        p.WaitForExit(900_000);
        outp = o.Result + e.Result;
    }
    var rx = new System.Text.RegularExpressions.Regex(@"PERF (.+?)\s+render ([\d.]+) ms\s+\+ style/layout ([\d.]+) ms\s+alloc ([\d.]+) KB/update");
    var mineP = rx.Matches(outp).ToDictionary(m => m.Groups[1].Value.Trim(), m => (render: double.Parse(m.Groups[2].Value), layout: double.Parse(m.Groups[3].Value), kb: double.Parse(m.Groups[4].Value)));
    foreach (var (name, (cr, cl)) in chrome)
    {
        if (!mineP.TryGetValue(name, out var m)) { Gate.Check($"perf: {name}", false, "no C# number"); continue; }
        bool mount = name.Contains("mount");
        string detail = $"C# {m.render:0.000} ms ({m.layout:0.000} with style + layout) vs Preact {cr:0.000} ms ({cl:0.000}); {m.kb:0.#} KB allocated per update";
        if (!mount) Gate.Check($"perf: {name}", m.layout <= Math.Max(cl * 1.5, 0.25), detail + " (the VNodes the render returns)");
        else
        {
            // a create / destroy loop of 2,000-row trees (GC included, best of 3 runs like the Chrome side); the style + layout
            // of 2,000 fresh elements is the engine's, reported only
            string imp = mineP.TryGetValue("list2k: mount, imperative DOM", out var im) ? $"; hand-written DOM code {im.render:0.000} ms" : "";
            Gate.Check($"perf: {name}", m.render <= cr * 1.1, $"C# {m.render:0.000} ms vs Preact {cr:0.000} ms (render, GC included){imp}; {m.kb:0.#} KB allocated per mount");
            Gate.Info($"perf: {name} + style/layout: C# {m.layout:0.000} ms vs Chrome {cl:0.000} ms (the engine's style + layout of 2,000 new elements)");
        }
    }
    if (mineP.TryGetValue("window500: reconcile only", out var ro))
        Gate.Check("perf: no-op re-render allocates nothing in the reconciler", ro.kb < 1, $"{ro.kb:0.##} KB per re-render of 434 elements (two identical prebuilt trees), {ro.render:0.000} ms");
}

return Gate.Report("DOM COMPONENTS PASS — Preact semantics, examples, perf", "DOM COMPONENTS FAIL");

// ═════════════════════════════════════════════════════════════════════════════ scenario plumbing

record Step(string Name, Action? Run = null, string? Click = null, string? Type = null, Action? After = null);
record Scenario(Action Mount, Step[] Steps, Action? After = null);

static class Sem
{
    public static readonly List<string> Log = new();
    public static Element Root = null!;
    public static void L(string s) => Log.Add(s);
    public static void Settle() { for (int i = 0; i < 10; i++) DOM.Tick(1 / 60.0); }
    public static Element Q(string sel) => document.querySelector(sel) ?? throw new InvalidOperationException("no " + sel);
    /// <summary>JS String(v) for template literals.</summary>
    public static string J(object? v) => v switch { null => "null", bool b => b ? "true" : "false", double d => Num(d), _ => Convert.ToString(v, CultureInfo.InvariantCulture)! };
    private static readonly Dictionary<Node, int> _serials = new(ReferenceEqualityComparer.Instance);
    public static int Sid(Node n) { if (!_serials.TryGetValue(n, out var s)) _serials[n] = s = _serials.Count + 1; return s; }
    public static string Sig(Element el) => string.Join(" ", el.childNodes.Select(c => c is Text t ? $"\"{t.data}\"#{Sid(c)}" : $"{(((Element)c).getAttribute("data-k") ?? ((Element)c).localName)}#{Sid(c)}"));
    public static void Mount(Func<VNode?> app) => Render(C(app), Root);
    public static void Unmount() => Render(null, Root);
}

sealed class ChildrenP : IChildren { public object? Children { get; set; } }

// ═════════════════════════════════════════════════════════════════════════════ 1 lifecycle
sealed record LeafP(string Name, int N);
sealed record KlassP(int N);
sealed record KState(int K);

sealed class Klass : Component<KlassP, KState>
{
    public Klass() { State = new KState(0); L("ctor Klass"); }
    public override void ComponentDidMount() => L($"didMount Klass {Props.N}");
    public override bool ShouldComponentUpdate(KlassP np, KState ns) { L($"scu Klass {Props.N}->{np.N} {State.K}->{ns.K}"); return np.N != 3; }
    public override void ComponentDidUpdate(KlassP pp, KState ps, object? snap) => L($"didUpdate Klass {pp.N}->{Props.N} {ps.K}->{State.K}");
    public override void ComponentWillUnmount() => L("willUnmount Klass");
    public override VNode? Render() { L($"render Klass {Props.N} {State.K}"); return B(Props.N, ":", State.K); }
}

static class S1
{
    public static Action<int> SetN = null!;
    public static readonly Ref<Klass> KRef = new();
    public static VNode Leaf(LeafP p)
    {
        var (name, n) = (p.Name, p.N);
        L($"render {name} {n}");
        UseLayoutEffect(() => { L($"layout {name} {n}"); return () => L($"layout-cleanup {name} {n}"); }, [n]);
        UseEffect(() => { L($"effect {name} {n}"); return () => L($"cleanup {name} {n}"); }, [n]);
        UseEffect(() => { L($"mount {name}"); return () => L($"unmount {name}"); }, []);
        return I(name, n);
    }
    public static VNode App()
    {
        var (n, setN) = UseState(0); SetN = setN;
        L($"render App {n}");
        UseLayoutEffect(() => { L($"layout App {n}"); return () => L($"layout-cleanup App {n}"); }, [n]);
        UseEffect(() => { L($"effect App {n}"); return () => L($"cleanup App {n}"); });
        return Div(C(Leaf, new LeafP("A", n)), n < 4 ? C(Leaf, new LeafP("B", n)) : null, C<Klass>(new KlassP(n)).WithRef(KRef));
    }
}

// ═════════════════════════════════════════════════════════════════════════════ 2 keyed
sealed record RowP(string Id);
static class S2
{
    public static readonly Dictionary<string, Action<int>> RowSet = new();
    public static Action<string[]> SetList = null!;
    public static VNode Row(RowP p)
    {
        var (c, setC) = UseState(0); RowSet[p.Id] = setC;
        L($"render Row {p.Id} {c}");
        UseEffect(() => { L($"mount Row {p.Id}"); return () => L($"unmount Row {p.Id}"); }, []);
        return Li(new() { ["data-k"] = p.Id }, p.Id, ":", c);
    }
    public static VNode App()
    {
        var (list, setList) = UseState(new[] { "a", "b", "c", "d", "e" }); SetList = setList;
        return Div(Ul(list.Select(id => C(Row, new RowP(id)).WithKey(id))), Ol(list.Select(id => Li(new() { Key = id, ["data-k"] = id }, id))));
    }
    public static void Sig2() => L($"ul: {Sig(Q("#root ul"))} | ol: {Sig(Q("#root ol"))}");
}

// ═════════════════════════════════════════════════════════════════════════════ 3 unkeyed
sealed record StP(string Name);
static class S3
{
    public static Action<int> SetT = null!;
    public static VNode Stateful(StP p)
    {
        var (v, _) = UseState(() => { L($"init {p.Name}"); return p.Name; });
        UseEffect(() => () => L($"unmount {p.Name}"), []);
        return Span(new() { ["data-k"] = p.Name }, v);
    }
    public static VNode App()
    {
        var (t, setT) = UseState(0); SetT = setT;
        return Div(
            t % 2 != 0 ? Em(new() { ["data-k"] = "em" }, "odd") : null,
            C(Stateful, new StP("S1")),
            t >= 2 ? B(new() { ["data-k"] = "b" }, "B") : I(new() { ["data-k"] = "i" }, "I"),
            t == 1 ? C(Stateful, new StP("S2")) : "text" + t,
            new[] { 1, 2 }.Select(i => U(new() { ["data-k"] = "u" + i }, i + t)),
            t == 3 ? Frag(El("s", new() { ["data-k"] = "s" }, "S"), "frag") : C(Stateful, new StP("S3")));
    }
}

// ═════════════════════════════════════════════════════════════════════════════ 4 context
sealed record TagP(string Tag);
sealed record PureP(string Label);
sealed class Blocker4 : Component<object?, object?>
{
    public override bool ShouldComponentUpdate(object? np, object? ns) { L("scu Blocker"); return false; }
    public override VNode? Render() { L("render Blocker"); return C(S4.Consumer4, new TagP("inBlocker")); }
}
static class S4
{
    public static readonly Context<string> Ctx4 = CreateContext("def");
    public static Action<string> SetV = null!;
    public static Action<int> SetO = null!;
    public static VNode Consumer4(TagP p) { var v = UseContext(Ctx4); L($"render Consumer {p.Tag} {v}"); return Span(v); }
    static VNode Pure4Fn(PureP p) { L($"render Pure {p.Label}"); return C(Consumer4, new TagP("inPure")); }
    static readonly Func<PureP, VNode?> Pure4 = Memo<PureP>(Pure4Fn);
    public static VNode App()
    {
        var (v, setV) = UseState("v1"); var (o, setO) = UseState(0); SetV = setV; SetO = setO;
        L($"render App4 {v} {o}");
        return Div(
            Ctx4.Provider(v, C(Pure4, new PureP("x")), C<Blocker4>(), Ctx4.Consumer(val => { L($"render ConsumerFn {val}"); return B(val); })),
            C(Consumer4, new TagP("outside")));
    }
}

// ═════════════════════════════════════════════════════════════════════════════ 5 errors
sealed record WhenP(string When);
sealed class Boundary5 : Component<ChildrenP, string?>
{
    public override string? GetDerivedStateFromError(Exception e) { L($"gDSFE {e.Message}"); return e.Message; }
    public override void ComponentDidCatch(Exception e, ErrorInfo info) => L($"didCatch {e.Message}");
    public override VNode? Render() { L($"render Boundary {J(State)}"); return State != null ? P("caught: ", State) : Frag(Props.Children); }
}
static class S5
{
    public static Action<string> SetW = null!;
    public static readonly Ref<Boundary5> BRef = new();
    public static Action FnReset = null!;
    public static VNode Bomb(WhenP p)
    {
        L($"render Bomb {p.When}");
        if (p.When == "render") throw new Exception("render boom");
        UseLayoutEffect(() => { if (p.When == "layout") throw new Exception("layout boom"); }, [p.When]);
        UseEffect(() => { if (p.When == "effect") throw new Exception("effect boom"); }, [p.When]);
        return I("bomb ", p.When);
    }
    public static VNode FnBoundary5(ChildrenP p)
    {
        var (err, reset) = UseErrorBoundary((e, _) => L($"fnBoundary {e.Message}")); FnReset = reset;
        L($"render FnBoundary {(err != null ? err.Message : "ok")}");
        return err != null ? P("fn caught") : Frag(p.Children);
    }
    public static VNode App()
    {
        var (w, setW) = UseState("none"); SetW = setW;
        return Div(
            C<Boundary5>(new ChildrenP(), C(Bomb, new WhenP(w))).WithRef(BRef),
            C(FnBoundary5, new ChildrenP(), C(Bomb, new WhenP(w == "effect" ? "effect" : "calm"))));
    }
    public static void Text() => L(Root.textContent ?? "");
}

// ═════════════════════════════════════════════════════════════════════════════ 6 events
static class S6
{
    public static VNode App()
    {
        var (n, setN) = UseState(0); var (armed, setArmed) = UseState(false);
        L($"render App6 {n} {J(armed)}");
        return Div(new() { Id = "outer6", OnClick = _ => L($"outer sees {n}") },
            Button(new() { Id = "btn6", OnClick = _ => { L($"button click {n}"); setN(n + 1); } }, "inc ", n),
            Span(new() { Id = "sp6", OnMouseDown = _ => L($"mousedown {n}"), OnMouseUp = _ => L($"mouseup {n}") }, "x"),
            P(new() { Id = "p6", OnClick = armed ? _ => L("armed parent click") : null },
                Button(new() { Id = "arm6", OnClick = _ => { L($"arm click {J(armed)}"); setArmed(true); } }, "arm")));
    }
}

// ═════════════════════════════════════════════════════════════════════════════ 7 inputs
static class S7
{
    public static Action<string> SetV = null!, SetSel = null!;
    public static VNode App()
    {
        var (v, setV) = UseState("ab"); var (on, setOn) = UseState(false); var (sel, setSel) = UseState("2");
        SetV = setV; SetSel = setSel;
        L($"render App7 {v} {J(on)} {sel}");
        return Div(
            Input(new() { Id = "up7", Value = v, OnInput = e => setV(e.Target<HTMLInputElement>().value.ToUpperInvariant()) }),
            Input(new() { Id = "fixed7", Value = "fixed", OnInput = e => L($"fixed input {e.Target<HTMLInputElement>().value}") }),
            Input(new() { Id = "chk7", Type = "checkbox", Checked = on, OnChange = e => { var c = e.Target<HTMLInputElement>().@checked; L($"chk change {J(c)}"); setOn(c); } }),
            Select(new() { Id = "sel7", Value = sel, OnChange = e => setSel(e.Target<HTMLSelectElement>().value) },
                new[] { "1", "2", "3" }.Select(o => Option(new() { Key = o, Value = o }, "opt" + o))));
    }
    public static void Vals() => L($"values up={((HTMLInputElement)Q("#up7")).value} fixed={((HTMLInputElement)Q("#fixed7")).value} chk={J(((HTMLInputElement)Q("#chk7")).@checked)} sel={((HTMLSelectElement)Q("#sel7")).value}");
    public static void CaretEnd(string s) { var el = (HTMLInputElement)Q(s); el.focus(); el.setSelectionRange(el.value.Length, el.value.Length); }
}

// ═════════════════════════════════════════════════════════════════════════════ 8 refs + portal
sealed record NP(int N);
static class S8
{
    public static Action<bool> SetShow = null!;
    public static Action<int> SetN = null!;
    public static VNode InPortal8(NP p)
    {
        var v = UseContext(S4.Ctx4);
        L($"render InPortal {p.N} {v}");
        UseLayoutEffect(() => { L($"layout InPortal {p.N}"); return () => L($"layout-cleanup InPortal {p.N}"); }, [p.N]);
        UseEffect(() => () => L("unmount InPortal"), []);
        return Em("portal ", p.N, " ", v);
    }
    public static VNode App()
    {
        var (show, setShow) = UseState(true); var (n, setN) = UseState(0); SetShow = setShow; SetN = setN;
        var r = UseRef<HTMLElement>();
        L($"render App8 {J(show)} {n}");
        UseLayoutEffect(() => L($"layout ref {(r.Current != null ? r.Current.id : "null")}"));
        return S4.Ctx4.Provider("pv" + n, Div(
            show ? P(new() { Id = "ref8", Ref = r }, "ref target") : null,
            show ? Portal(Q("#portal-host"), C(InPortal8, new NP(n))) : null));
    }
    public static void Host() => L($"host: {Q("#portal-host").innerHTML}");
}

// ═════════════════════════════════════════════════════════════════════════════ 9 hooks
static class S9
{
    public static Action<string> Dispatch = null!;
    public static Action<int> SetK = null!;
    static Func<int>? _prevCb;
    public static int StoreV;
    static readonly HashSet<Action> _subs = new();
    public static void StoreSet(int v) { StoreV = v; foreach (var f in _subs.ToArray()) f(); }
    static readonly Func<Action, Action> Sub9 = f => { _subs.Add(f); return () => _subs.Remove(f); };
    static readonly Func<int> Get9 = () => StoreV;
    public static VNode App()
    {
        var (s, dispatch) = UseReducer<int, string>((st, a) => a == "inc" ? st + 1 : a == "same" ? st : st - 1, 10); Dispatch = dispatch;
        var (k, setK) = UseState(0); SetK = setK;
        var (r, setR) = UseState(0);
        if (r < 2) setR(r + 1);
        var m = UseMemo(() => { L($"memo compute {k >> 1}"); return k >> 1; }, [k >> 1]);
        var cb = UseCallback<Func<int>>(() => k, [k > 2]);
        var sv = UseSyncExternalStore(Sub9, Get9);
        L($"render App9 s={s} k={k} r={r} memo={m} cbSame={J(ReferenceEquals(cb, _prevCb))} store={sv}"); _prevCb = cb;
        return B(s, "/", k, "/", sv);
    }
}

// ═════════════════════════════════════════════════════════════════════════════ 10 fragments
sealed record ModeP(int Mode);
static class S10
{
    public static Action<int> SetM = null!;
    public static VNode? Multi10(ModeP p)
    {
        L($"render Multi {p.Mode}");
        if (p.Mode == 0) return Frag(I(new() { ["data-k"] = "i1" }, "1"), I(new() { ["data-k"] = "i2" }, "2"));
        if (p.Mode == 1) return B(new() { ["data-k"] = "b" }, "single");
        if (p.Mode == 2) return null;
        return Frag(U(new() { Key = "x", ["data-k"] = "ux" }, "x"), "mid", U(new() { Key = "y", ["data-k"] = "uy" }, "y"));
    }
    public static VNode App()
    {
        var (m, setM) = UseState(0); SetM = setM;
        return Div("pre", C(Multi10, new ModeP(m)), C(Multi10, new ModeP((m + 1) % 4)), "post");
    }
}

// ═════════════════════════════════════════════════════════════════════════════ 11 classes
sealed record LifeP(int V);
sealed record LifeS(int D, int S);
sealed class Life11 : Component<LifeP, LifeS>
{
    public Life11() { State = new LifeS(0, 0); }
    public override LifeS? GetDerivedStateFromProps(LifeP p, LifeS s) { L($"gDSFP {p.V} {s.D}"); return p.V > 1 ? s with { D = p.V * 10 } : null; }
    public override object? GetSnapshotBeforeUpdate(LifeP pp, LifeS ps) { L($"snapshot {pp.V}->{Props.V}"); return "snap" + pp.V; }
    public override void ComponentDidUpdate(LifeP pp, LifeS ps, object? snap) => L($"didUpdate {pp.V}->{Props.V} snap={snap} s={State.S} d={State.D}");
    public override void ComponentDidMount() => L("didMount Life");
    public override void ComponentWillUnmount() => L("willUnmount Life");
    public override VNode? Render() { L($"render Life v={Props.V} d={State.D} s={State.S}"); return Div(C(S1.Leaf, new LeafP("L", Props.V))); }
}
static class S11
{
    public static Action<int> SetV = null!;
    public static readonly Ref<Life11> LRef = new();
    public static VNode App() { var (v, setV) = UseState(1); SetV = setV; return C<Life11>(new LifeP(v)).WithRef(LRef); }
}

// ═════════════════════════════════════════════════════════════════════════════ the scenario table (same as semantics.js)
static class Scenarios
{
    public static List<(string, Scenario)> All() => new()
    {
        ("lifecycle", new Scenario(() => Mount(S1.App), new Step[]
        {
            new("set 1", () => S1.SetN(1)),
            new("set 2, 2, same", () => { S1.SetN(2); S1.SetN(2); S1.SetN.Update(x => x); }),
            new("set 3 (Klass scu false)", () => S1.SetN(3)),
            new("Klass setState", () => S1.KRef.Current!.SetState(new KState(1), () => L("setState cb"))),
            new("set 4 (B unmounts)", () => S1.SetN(4)),
            new("set 4 again", () => S1.SetN(4)),
            new("set 5 then 4", () => { S1.SetN(5); S1.SetN(4); }),
            new("two renders before paint", () => { S1.SetN(10); queueMicrotask(() => S1.SetN(11)); }),
            new("forceUpdate", () => S1.KRef.Current!.ForceUpdate(() => L("forceUpdate cb"))),
            new("unmount", Unmount),
        })),
        ("keyed", new Scenario(() => Mount(S2.App), new Step[]
        {
            new("bump b", () => S2.RowSet["b"](1), After: S2.Sig2),
            new("reverse", () => S2.SetList(new[] { "e", "d", "c", "b", "a" }), After: S2.Sig2),
            new("insert/remove", () => S2.SetList(new[] { "x", "e", "c", "a", "y" }), After: S2.Sig2),
            new("first to last", () => S2.SetList(new[] { "e", "c", "a", "y", "x" }), After: S2.Sig2),
            new("swap ends", () => S2.SetList(new[] { "x", "c", "a", "y", "e" }), After: S2.Sig2),
            new("shuffle", () => S2.SetList(new[] { "a", "x", "y", "c", "e" }), After: S2.Sig2),
            new("shrink", () => S2.SetList(new[] { "y", "a" }), After: S2.Sig2),
            new("clear", () => S2.SetList(Array.Empty<string>()), After: S2.Sig2),
            new("refill", () => S2.SetList(new[] { "p", "q", "a" }), After: S2.Sig2),
            new("unmount", Unmount),
        }, S2.Sig2)),
        ("unkeyed", new Scenario(() => Mount(S3.App), new[] { 1, 2, 3, 0, 1 }.Select(t => new Step("t=" + t, () => S3.SetT(t), After: () => L(Sig(Q("#root div")))))
            .Append(new Step("unmount", Unmount)).ToArray(), () => L(Sig(Q("#root div"))))),
        ("context", new Scenario(() => Mount(S4.App), new Step[]
        {
            new("other state", () => S4.SetO(1)),
            new("value v2", () => S4.SetV("v2")),
            new("value v2 again", () => S4.SetV("v2")),
            new("value v3 + other", () => { S4.SetV("v3"); S4.SetO(2); }),
            new("unmount", Unmount),
        })),
        ("errors", new Scenario(() => Mount(S5.App), new Step[]
        {
            new("render error", () => S5.SetW("render"), After: S5.Text),
            new("reset", () => { S5.BRef.Current!.SetState((string?)null); S5.SetW("none"); }, After: S5.Text),
            new("layout error", () => S5.SetW("layout"), After: S5.Text),
            new("reset 2", () => { S5.BRef.Current!.SetState((string?)null); S5.SetW("none"); }, After: S5.Text),
            new("effect error", () => S5.SetW("effect"), After: S5.Text),
            new("reset 3", () => { S5.BRef.Current!.SetState((string?)null); S5.FnReset(); S5.SetW("none"); }, After: S5.Text),
            new("unmount", Unmount),
        }, S5.Text)),
        ("events", new Scenario(() => Mount(S6.App), new Step[]
        {
            new("click button", Click: "#btn6"),
            new("click button again", Click: "#btn6"),
            new("click span", Click: "#sp6"),
            new("arm", Click: "#arm6"),
            new("arm again", Click: "#arm6"),
            new("unmount", Unmount),
        })),
        ("inputs", new Scenario(() => Mount(S7.App), new Step[]
        {
            new("type cd", () => S7.CaretEnd("#up7"), Type: "cd", After: S7.Vals),
            new("type into fixed", () => S7.CaretEnd("#fixed7"), Type: "x", After: S7.Vals),
            new("click checkbox", Click: "#chk7", After: S7.Vals),
            new("set state", () => { S7.SetV("zz"); S7.SetSel("3"); }, After: S7.Vals),
            new("click checkbox again", Click: "#chk7", After: S7.Vals),
            new("unmount", Unmount),
        }, S7.Vals)),
        ("refs", new Scenario(() => Mount(S8.App), new Step[]
        {
            new("n 1", () => S8.SetN(1), After: S8.Host),
            new("hide", () => S8.SetShow(false), After: S8.Host),
            new("show", () => S8.SetShow(true), After: S8.Host),
            new("unmount", Unmount, After: S8.Host),
        }, S8.Host)),
        ("hooks", new Scenario(() => Mount(S9.App), new Step[]
        {
            new("inc", () => S9.Dispatch("inc")),
            new("same", () => S9.Dispatch("same")),
            new("k +3 functional", () => { S9.SetK.Update(x => x + 1); S9.SetK.Update(x => x + 1); S9.SetK.Update(x => x + 1); }),
            new("store 5", () => S9.StoreSet(5)),
            new("store 5 again", () => S9.StoreSet(5)),
            new("unmount", Unmount),
        })),
        ("fragments", new Scenario(() => Mount(S10.App), new[] { 1, 2, 3, 0, 2 }.Select(m => new Step("m=" + m, () => S10.SetM(m), After: () => L(Sig(Q("#root div")))))
            .Append(new Step("unmount", Unmount)).ToArray(), () => L(Sig(Q("#root div"))))),
        ("classes", new Scenario(() => Mount(S11.App), new Step[]
        {
            new("v 2", () => S11.SetV(2)),
            new("setState s", () => S11.LRef.Current!.SetState((s, _) => s with { S = 1 }, () => L("setState cb"))),
            new("forceUpdate", () => S11.LRef.Current!.ForceUpdate(() => L("forceUpdate cb"))),
            new("v 1", () => S11.SetV(1)),
            new("unmount", Unmount),
        })),
    };
}
