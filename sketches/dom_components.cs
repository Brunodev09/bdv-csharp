#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
#:property JsonSerializerIsReflectionEnabledByDefault=true
// BdvEngine.Dom.Components worked examples — three real MOTHLIGHT TS files ported to C# components, side by side with the
// TS (same order, same text, same CSS), rendered with the game's CSS and compared with Chrome running the TS on Preact:
//   src/kernel/ui.tsx                  → Ui        (Btn, Bar, Tabs, Field, Copyable, Money, Countdown, Spinner, Empty, Table)
//   src/content/sites-c/lastseen.tsx   → LastSeen  (the whole site: flyers, tabs, board, Missing / Found / NotFound pages)
//   src/content/tumbler/               → Tumbler   (Tumbler + Relay apps: useGame store, refs, effects, controlled inputs)
//
//   dotnet run sketches/dom_components.cs -- --scene lastseen --shot out.png --size 1200x2400 --offscreen --dpr 1 --nostats [--dom out.txt]
//   scenes: ui · lastseen · lastseen3 (sanity 30: notes, m0th's flyer) · found · tumbler      (+ --perf: timing of re-renders)
//
// Inputs: sketches/assets/dom_components/<scene>.json, written by mothlight/scripts/port/dom-ui/examples.mjs from the TS
// page: the CSS exactly as the game loads it, the procedural portraits (data URLs) and the onion domains. The kernel calls the
// TS components make (useGame, sfx, siteUrl, fmtBtc …) are small stand-ins marked EXAMPLE STUB — the kernel agent ports the
// real ones; the component code is the port being demonstrated.
using System.Globalization;
using System.Text;
using System.Text.Json;
using BdvEngine;
using BdvEngine.Dom;
using BdvEngine.Dom.Components;
using JsNum = BdvEngine.Three.JsNum;
using static BdvEngine.Dom.DOM;
using static BdvEngine.Dom.Components.Html;
using static BdvEngine.Dom.Components.Hooks;
using static K;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var cli = Environment.GetCommandLineArgs();
string? Arg(string k) => cli.SkipWhile(a => a != k).Skip(1).FirstOrDefault();
string scene = Arg("--scene") ?? "lastseen";
string repo = Directory.GetCurrentDirectory();
var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(repo, $"sketches/assets/dom_components/{scene}.json"))).RootElement;
// TS registration order matters (PORT.md): lastseen.tsx builds MISSING at import time, when only the sites imported before
// it are registered — siteUrl('viewingroom') then gives "http://viewingroom/" (viewingroom.tsx is imported after it)
var allDomains = json.GetProperty("sites").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!);
foreach (var id in new[] { "strawberry", "listeningcandle", "openlamp", "lampblack" }) Domains[id] = allDomains[id];
LastSeen.Register();
foreach (var (id, d) in allDomains) Domains[id] = d;
foreach (var a in json.GetProperty("art").EnumerateArray()) ArtUrls.Enqueue(a.GetString()!);
int frame = 0;
HTMLElement? stage = null;

Sketch.Run(
    setup: w =>
    {
        DOM.paintCanvasBackground = true;
        // the game's @fontsource files: /node_modules/@fontsource/<family>/files/x.woff2 → the copies in the C# project
        DOM.urlResolver = u => u.StartsWith("/node_modules/@fontsource/")
            ? Path.Combine(repo, "src/Examples/Mothlight/assets/fonts", u["/node_modules/@fontsource/".Length..])
            : Path.Combine(repo, u.TrimStart('/'));
        foreach (var css in json.GetProperty("css").EnumerateArray())
        {
            var st = document.createElement("style");
            st.textContent = css.GetString();
            document.head.appendChild(st);
        }
        // the stage the TS harness builds (scripts/port/dom-ui/examples.tsx)
        var root = document.createElement("div"); root.id = "root"; document.body.appendChild(root);
        var screen = document.createElement("div"); screen.id = "ml-screen";
        screen.style.cssText = scene is "lastseen" or "lastseen3" ? "left: 0; top: 0; width: 1200px; height: 2400px; overflow: auto"
                             : scene == "found" ? "left: 0; top: 0; width: 1200px; height: 2400px; overflow: auto"
                             : "left: 0; top: 0; width: 1600px; height: 900px";
        root.appendChild(screen);
        stage = document.createElement("div"); stage.id = "stage"; stage.style.cssText = "position: absolute; inset: 0";
        screen.appendChild(stage);
        Html.DevTools.Track = true;
        if (scene is "lastseen3" or "found") S.Mind.Sanity = 30;
        if (scene == "tumbler") Tumbler.Setup();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Render(C(Scenes.Scene, scene), stage);
        Console.WriteLine($"first render {sw.Elapsed.TotalMilliseconds:0.00} ms, {stage.querySelectorAll("*").Count} elements");
    },
    update: (w, dt) =>
    {
        frame++;
        if (frame == 3) DOM.settleAnimations();
        if (frame == 6 && Arg("--dom") is string domOut)
        {
            File.WriteAllText(domOut, string.Join("\n", Canon.Of(stage!)));
            var chrome = json.GetProperty("dom").EnumerateArray().Select(e => e.GetString()!).ToList();
            var mine = Canon.Of(stage!);
            int diff = 0, first = -1;
            for (int i = 0; i < Math.Max(mine.Count, chrome.Count); i++)
                if (i >= mine.Count || i >= chrome.Count || mine[i] != chrome[i]) { diff++; if (first < 0) first = i; }
            Console.WriteLine($"DOM lines: C# {mine.Count}, Chrome {chrome.Count}, {diff} differ");
            if (first >= 0) Console.WriteLine($"first difference at line {first + 1}:\n  C#:     {(first < mine.Count ? mine[first] : "<end>")}\n  Chrome: {(first < chrome.Count ? chrome[first] : "<end>")}");
        }
    },
    hud: w => document.render(),
    title: "dom components", width: 1600, height: 900);

// ═════════════════════════════════════════════════════════════════════════════ scenes (the TS harness's Scene)

static class Scenes
{
    public static VNode? Scene(string scene)
    {
        if (scene == "ui") return C(UiDemo.Demo);
        if (scene == "tumbler") return Frag(
            Div(new() { Class = "app-tumbler", Style = new() { Position = "absolute", Left = 20, Top = 20, Width = 900, Height = 560 } },
                Div(new() { Class = "ml-win-body", Style = new() { Position = "absolute", Inset = 0 } }, C(Tumbler.TumblerView))),
            Div(new() { Class = "app-relay", Style = new() { Position = "absolute", Left = 940, Top = 20, Width = 560, Height = 580 } },
                Div(new() { Class = "ml-win-body", Style = new() { Position = "absolute", Inset = 0 } }, C(Relay.RelayView))));
        Func<PageProps, VNode?> page = scene == "found" ? LastSeen.Found : LastSeen.Missing;
        return Div(new() { Class = "ml-page site-lastseen", ["data-site"] = "lastseen" }, C(page, new PageProps()));
    }
}

/// <summary>The canonical DOM the gate compares with Chrome's (examples.tsx canon()): tags, sorted attributes, the style each
/// element was given (Preact's setStyle form), live input values, text.</summary>
static class Canon
{
    public static List<string> Of(Element stage)
    {
        var o = new List<string>();
        foreach (var c in stage.childNodes) Walk(c, o, 0);
        return o;
    }
    static void Walk(Node n, List<string> o, int d)
    {
        string pad = new(' ', d);
        if (n is Text t) { o.Add(pad + Q(t.data)); return; }
        if (n is not Element e) return;
        var attrs = e.attributes.Where(a => a.name != "style").Select(a => $"{a.name}={Q(a.value)}").OrderBy(s => s, StringComparer.Ordinal).ToList();
        if (e is HTMLInputElement or HTMLSelectElement or HTMLTextAreaElement)
            attrs.Add($".value={Q(e switch { HTMLInputElement i => i.value, HTMLSelectElement s => s.value, HTMLTextAreaElement x => x.value, _ => "" })}");
        if (e is HTMLInputElement { type: "checkbox" } cb) attrs.Add($".checked={(cb.@checked ? "true" : "false")}");
        var st = Html.DevTools.StyleOf(e);
        o.Add($"{pad}<{e.localName}{(attrs.Count > 0 ? " " + string.Join(" ", attrs) : "")}{(st.Count > 0 ? " {" + string.Join("; ", st) + "}" : "")}>");
        foreach (var c in e.childNodes) Walk(c, o, d + 1);
    }
    /// <summary>JS JSON.stringify of a string (only quotes, backslashes and control characters escaped).</summary>
    static string Q(string s)
    {
        var sb = new StringBuilder("\"");
        foreach (var ch in s)
            sb.Append(ch switch { '"' => "\\\"", '\\' => "\\\\", '\n' => "\\n", '\r' => "\\r", '\t' => "\\t", '\b' => "\\b", '\f' => "\\f",
                                  < ' ' => $"\\u{(int)ch:x4}", _ => ch.ToString() });
        return sb.Append('"').ToString();
    }
}

// ═════════════════════════════════════════════════════════════════════════════ kernel stand-ins (EXAMPLE STUB)

sealed class Mind { public double Sanity = 100; }
sealed class RunState { public double T; public Mind Mind = new(); public Dictionary<string, int> Inv = new(); }
sealed class PageProps { }

/// <summary>EXAMPLE STUB of the MOTHLIGHT kernel calls these components make (the kernel agent ports the real ones).</summary>
static class K
{
    public static RunState S = new();
    public static readonly Store Game = new();
    /// <summary>TS useGame(hz): re-render on the game's state bump, at most hz times a second.</summary>
    public static RunState UseGame(double hz = 10) { UseStore(Game, hz); return S; }
    public static void Sfx(string id) { }
    public static void OpenUrl(string url) { }
    public static void CopyText(string text) { }
    public static readonly Dictionary<string, string> Domains = new();
    public static string SiteUrl(string siteId, string path = "/") => $"http://{(Domains.TryGetValue(siteId, out var d) ? d : siteId)}{(path.StartsWith('/') ? path : "/" + path)}";
    public const string COIN = "BTC";
    public static string FmtBtc(double x, bool unit = true)
    {
        double a = Math.Abs(x);
        string s = a >= 10 ? JsNum.toFixed(x, 3) : a >= 1 ? JsNum.toFixed(x, 4) : JsNum.toFixed(x, 5);
        return unit ? $"{s} {COIN}" : s;
    }
    public static string FmtObl(double x) => FmtBtc(x);
    public const double USD_PER_BTC = 43000;
    public static string FmtUsd(double btc) => "$" + Locale(JsRound(btc * USD_PER_BTC));
    /// <summary>n.toLocaleString('en-US') (integers and up to 3 decimals).</summary>
    public static string Locale(double n) => n.ToString("#,##0.###", CultureInfo.InvariantCulture);
    public static double JsRound(double x) => Math.Floor(x + 0.5);
    static string Pad(double n) => ((int)n).ToString(CultureInfo.InvariantCulture).PadLeft(2, '0');
    public static string Mmss(double sec) { sec = Math.Max(0, Math.Ceiling(sec)); return $"{Pad(Math.Floor(sec / 60))}:{Pad(sec % 60)}"; }
    public static int Count(string id) => S.Inv.TryGetValue(id, out var n) ? n : 0;
    public static double ModMul(string key) => 1;
    public static bool Spend(double amount, string note) => false;
    public static void Notify(string app, string title, string text, string kind, int ttl) { }

    /// <summary>TS &lt;Art id opts /&gt;: an &lt;img&gt; of a procedural image — here the data URLs Chrome generated, in order.</summary>
    public static readonly Queue<string> ArtUrls = new();
    static readonly Dictionary<string, string> _art = new();
    public sealed class ArtProps { public string? Id; public int Seed; public string? Style; public string? Class; public string? Alt; public object? W, H; public bool? Draggable; }
    public static VNode Art(ArtProps p)
    {
        string key = p.Id + "|" + p.Seed + "|" + p.Style;
        if (!_art.TryGetValue(key, out var url)) _art[key] = url = ArtUrls.Count > 0 ? ArtUrls.Dequeue() : "";
        return Img(new() { Src = url, Class = p.Class, Alt = p.Alt ?? "", Width = p.W, Height = p.H, Draggable = p.Draggable ?? false });
    }

    public sealed class HiddenProps : IChildren { public string Id = ""; public int? Exp; public object? Children { get; set; } }
    /// <summary>TS &lt;Hidden id exp&gt;: text only visible when highlighted.</summary>
    public static VNode Hidden(HiddenProps p) => Span(new() { Class = "ml-hidden", ["data-hid"] = p.Id, ["data-exp"] = p.Exp ?? 1 }, p.Children);

    public sealed record SlotItem(string Text, string Author, string? Date);
    public sealed class SlotProps { public string Id = ""; public Func<SlotItem, int, VNode?> Render = null!; }
    /// <summary>TS &lt;Slot id render&gt;: items other agents placed (none in this example: an empty slot renders nothing).</summary>
    public static VNode? Slot(SlotProps p) => null;
}

// ═════════════════════════════════════════════════════════════════════════════ src/kernel/ui.tsx

/** Small shared widgets for apps (the os agent restyles them through CSS variables / .ml-ui-* classes).
 *  Websites should NOT use these — each site has its own look. */
static class Ui
{
    public sealed class BtnProps : IChildren { public Action? OnClick; public bool Disabled; public string? Kind; public object? Children { get; set; } public string? Title; public string? Class; public bool Small; }
    public static VNode Btn(BtnProps p) =>
        Button(new() { Class = $"ml-ui-btn {(p.Kind != null ? "ml-ui-btn-" + p.Kind : "")} {(p.Small ? "ml-ui-btn-sm" : "")} {p.Class ?? ""}", Disabled = p.Disabled, Title = p.Title,
                       OnClick = _ => { if (p.Disabled) return; Sfx("ui.click"); p.OnClick?.Invoke(); } },
            p.Children);

    /** progress / meter bar, v in 0..1 */
    public sealed class BarProps { public double V; public string? Color; public string? Label; public string? Class; public double? H; }
    public static VNode Bar(BarProps p) =>
        Div(new() { Class = "ml-ui-bar " + (p.Class ?? ""), Style = new() { Height = p.H } },
            I(new() { Style = new() { Width = Pct(Math.Max(0, Math.Min(1, p.V)) * 100), Background = p.Color } }),
            !string.IsNullOrEmpty(p.Label) ? Span(p.Label) : null);

    public sealed record Tab<T>(T Id, object? Label, object? Badge = null);
    public sealed class TabsProps<T> { public List<Tab<T>> Tabs = []; public T On = default!; public Action<T> Set = _ => { }; public string? Class; }
    public static VNode Tabs<T>(TabsProps<T> p) =>
        Div(new() { Class = "ml-ui-tabs " + (p.Class ?? "") },
            p.Tabs.Select(t => Div(new() { Key = t.Id, Class = "ml-ui-tab" + (Equals(t.Id, p.On) ? " on" : ""), OnClick = _ => { Sfx("ui.tab"); p.Set(t.Id); } },
                t.Label, Truthy(t.Badge) ? Span(new() { Class = "ml-badge" }, t.Badge) : null)));

    public sealed class FieldProps { public string? Label; public string Value = ""; public Action<string> Set = _ => { }; public string? Placeholder; public bool Mono; public Action? OnEnter; public string? Class; public string? Type; public object? Width; }
    public static VNode Field(FieldProps p) =>
        Label(new() { Class = "ml-ui-field " + (p.Class ?? ""), Style = new() { Width = p.Width } },
            !string.IsNullOrEmpty(p.Label) ? Span(p.Label) : null,
            Input(new() { Class = p.Mono ? "mono" : "", Type = p.Type ?? "text", Value = p.Value, Placeholder = p.Placeholder, Spellcheck = false,
                          OnInput = e => p.Set(e.Target<HTMLInputElement>().value), OnKeyDown = e => { if (e.key == "Enter") p.OnEnter?.Invoke(); } }));

    /** text that copies itself on click (wallets, phones, handles) */
    public sealed class CopyableProps : IChildren { public string Text = ""; public object? Children { get; set; } public string? Class; }
    public static VNode Copyable(CopyableProps p)
    {
        var (hit, setHit) = UseState(false);
        return Span(new() { Class = "ml-ui-copy " + (p.Class ?? "") + (hit ? " hit" : ""), Title = "Click to copy",
                            OnClick = _ => { CopyText(p.Text); setHit(true); setTimeout(() => setHit(false), 600); } },
            p.Children ?? p.Text);
    }

    public sealed class MoneyProps { public double V; public string? Class; }
    public static VNode Money(MoneyProps p) => Span(new() { Class = "ml-ui-money " + (p.Class ?? "") }, FmtObl(p.V));
    public sealed class CountdownProps { public double Sec; public string? Class; }
    public static VNode Countdown(CountdownProps p) => Span(new() { Class = "ml-ui-count " + (p.Class ?? "") }, Mmss(p.Sec));
    public static VNode Spinner() => Span(new() { Class = "ml-ui-spin" });
    public sealed class EmptyProps : IChildren { public object? Children { get; set; } }
    public static VNode Empty(EmptyProps p) => Div(new() { Class = "ml-ui-empty" }, p.Children);

    public sealed class TableProps { public object?[] Head = []; public object?[][] Rows = []; public string? Class; public Action<int>? OnRow; }
    public static VNode Table(TableProps p) =>
        Html.Table(new() { Class = "ml-ui-table " + (p.Class ?? "") },
            Thead(Tr(p.Head.Select((h, i) => Th(new() { Key = i }, h)))),
            Tbody(p.Rows.Select((r, i) => Tr(new() { Key = i, OnClick = p.OnRow != null ? _ => p.OnRow(i) : null, Class = p.OnRow != null ? "click" : "" },
                r.Select((c, j) => Td(new() { Key = j }, c))))));
}

/// <summary>The ui.tsx widgets in use (port of examples.tsx's UiDemo).</summary>
static class UiDemo
{
    public static VNode Demo()
    {
        var (tab, setTab) = UseState("inbox");
        var (name, setName) = UseState("m0th");
        return Div(new() { Class = "ui-demo", Style = new() { Padding = 16, Display = "flex", FlexDirection = "column", Gap = 12, Width = 560, Background = "var(--ml-win-bg)" } },
            C(Ui.Tabs, new Ui.TabsProps<string> { Tabs = [new("inbox", "Inbox", 3), new("sent", "Sent"), new("drafts", "Drafts", null)], On = tab, Set = setTab }),
            Div(new() { Style = new() { Display = "flex", Gap = 8 } },
                C(Ui.Btn, new Ui.BtnProps { OnClick = () => setName("clicked") }, "Default"),
                C(Ui.Btn, new Ui.BtnProps { Kind = "primary" }, "Primary"),
                C(Ui.Btn, new Ui.BtnProps { Kind = "danger", Small = true }, "Danger"),
                C(Ui.Btn, new Ui.BtnProps { Kind = "ok", Disabled = true, Title = "not yet" }, "Disabled"),
                C(Ui.Btn, new Ui.BtnProps { Kind = "ghost", Class = "extra" }, "Ghost")),
            C(Ui.Bar, new Ui.BarProps { V = 0.35, Label = "35%" }),
            C(Ui.Bar, new Ui.BarProps { V = 1.4, Color = "#e5484d", H = 6, Class = "hot" }),
            C(Ui.Field, new Ui.FieldProps { Label = "Handle", Value = name, Set = setName, Placeholder = "your handle", Mono = true }),
            C(Ui.Field, new Ui.FieldProps { Value = "", Set = _ => { }, Placeholder = "search…", Width = 240 }),
            Div("Wallet: ", C(Ui.Money, new Ui.MoneyProps { V = 0.012345 }), " · left ", C(Ui.Countdown, new Ui.CountdownProps { Sec = 125.2 }), " · ",
                C(Ui.Copyable, new Ui.CopyableProps { Text = "bc1qxy2kgdygjrsqtzq2n0yrf2493p83kkfjhx0wlh" }), " ", C(Ui.Spinner)),
            C(Ui.Empty, new Ui.EmptyProps(), "Nothing here yet."),
            C(Ui.Table, new Ui.TableProps { Head = ["Name", "Value", B("Note")], Rows = [["alpha", 1, "first"], ["beta", 2.5, null], ["gamma", 0.1 + 0.2, I("sum")]], OnRow = _ => { } }));
    }
}

// ═════════════════════════════════════════════════════════════════════════════ src/content/sites-c/common.tsx (the bits lastseen uses)

static class SitesCCommon
{
    public static readonly Dictionary<string, int> Visits = new();
    /** 0 calm (sanity ≥ 70) · 1 uneasy (< 70) · 2 slipping (< 50) · 3 gone (< 35) */
    public static int Madness() { var s = S.Mind.Sanity; return s < 35 ? 3 : s < 50 ? 2 : s < 70 ? 1 : 0; }
    /** madness level, re-rendered at most once a second */
    public static int UseMad() { UseGame(1); return Madness(); }

    /** The classic broken-image box: icon + alt text in a thin inset frame. */
    public sealed class BrokenImgProps { public string Alt = ""; public double? W, H; public string? Cls; }
    public static VNode BrokenImg(BrokenImgProps p) =>
        Span(new() { Class = "cx-broken " + (p.Cls ?? ""), Style = new() { Width = p.W, Height = p.H }, Title = p.Alt },
            Svg(new() { ViewBox = "0 0 16 16", Width = "16", Height = "16", ["aria-hidden"] = "true" },
                SvgPath(new() { D = "M2 1.5h8l3.5 3.5v4l-2 1.2-2-1.4-2 1.6-2-1.3-2 1.4-1.5-.8z", Fill = "#fff", Stroke = "#8a8a8a" }),
                SvgPath(new() { D = "M2 11.6l1.5.9 2-1.4 2 1.3 2-1.6 2 1.4 2-1.2v3.5h-11.5z", Fill = "#fff", Stroke = "#8a8a8a" }),
                SvgPath(new() { D = "M10 1.5v3.5h3.5", Fill = "none", Stroke = "#8a8a8a" }),
                SvgCircle(new() { Cx = "5", Cy = "5", R = "1.2", Fill = "#d33" }), SvgPath(new() { D = "M7 7.5l1.5-2 1.6 2.2z", Fill = "#3a3" }), SvgPath(new() { D = "M3.5 8.3l1.6-1.6 1.4 1.6z", Fill = "#36c" })),
            Span(p.Alt));
}

// ═════════════════════════════════════════════════════════════════════════════ src/content/sites-c/lastseen.tsx

/** LAST SEEN — a volunteer missing-persons board: photocopied flyers pinned to cork, tear-off phone tabs.
 *  Every name on it was read on LAMPBLACK the night before. Listed in the Hollow Index (Other). 2 counted pages. */
static class LastSeen
{
    static LastSeen() { }   // (an explicit static constructor: the data below is built exactly when Register() runs, like the TS import)
    public static void Register() { _ = MISSING.Length; }

    sealed class Look { public bool? Glasses; public string? Beard, Hair; public double? Skin; }
    sealed class Flyer
    {
        public string Id = "", Name = ""; public string? Nick; public object Age = 0; public string Sex = ""; public int Seed;
        public string Last = "", Where = ""; public object? Desc; public string Phone = "", Who = "";
        public double Rot; public string Pin = ""; public int[] Torn = [];
        /** portrait hints so the photo matches the description */
        public Look? Look; public Func<int, object?>? Note; public Func<int, string>? Style;
    }
    static readonly Flyer[] MISSING =
    [
        new() { Id = "june", Name = "June Halloran", Nick = "\"Junie\"", Age = 27, Sex = "f", Seed = 61207, Last = "Wed Dec 6, approx. 3:10 AM", Where = "Spin & Suds laundromat, Route 9",
            Desc = Frag("5'4\", brown hair, pink hooded sweatshirt. Always carries a sketchbook. Her car is still in the lot with the dome light on. ", A(new() { Href = SiteUrl("strawberry", "/") }, "Her blog"), "."),
            Phone = "555-0143", Who = "Kerri", Rot = -2.2, Pin = "red", Torn = [1, 4, 5], Look = new() { Hair = "long" },
            Note = m => m >= 1 ? Frag("SEEN 12/07 3:07 — under the lot light.", Br(), "didn't move.") : null, Style = m => m >= 1 ? "cctv" : "photo" },
        new() { Id = "marisol", Name = "Marisol Vey", Age = 58, Sex = "f", Seed = 50112, Last = "Sat Dec 2", Where = "her home, Harlan Falls",
            Desc = Frag("Grey hair in a long braid, silver rings on every finger. Every candle in the house was lit when her neighbour went in. None of them had burned down."),
            Phone = "555-0177", Who = "Dee (neighbor)", Rot = 1.6, Pin = "blue", Torn = [0, 2], Look = new() { Hair = "long" } },
        new() { Id = "abel", Name = "Abel Novak", Age = 38, Sex = "m", Seed = 77310, Last = "Mon Nov 27", Where = "home office, Carroway",
            Desc = Frag("IT contractor. Glasses, beard. His laptop was found open and logged in, a text file on the screen. Something was still being typed into it."),
            Phone = "555-0122", Who = "Lena", Rot = -0.8, Pin = "yellow", Torn = [3], Look = new() { Glasses = true, Beard = "short" } },
        new() { Id = "renata", Name = "Renata Solis", Age = 31, Sex = "f", Seed = 31877, Last = "Sat Nov 18, 3:07 AM", Where = "County General staff lot",
            Desc = Frag("Night-shift nurse. Scrubs, navy cardigan. Badged out at 3:07 AM. Never reached her car. If you're a coworker, please call."),
            Phone = "555-0109", Who = "Marco", Rot = 2.4, Pin = "green", Torn = [0, 1, 2, 6] },
        new() { Id = "kestrel", Name = "Kestrel Amundsen", Age = 29, Sex = "f", Seed = 90041, Last = "Thu Nov 9", Where = "her apartment (streaming)",
            Desc = Frag("Streamer, bleached hair, headphones. Her final stream kept running for nine hours after she left the frame. ", A(new() { Href = SiteUrl("viewingroom", "/") }, "It has not ended.")),
            Phone = "555-0190", Who = "Jo", Rot = -1.4, Pin = "white", Torn = [2, 3, 4] },
        new() { Id = "wade", Name = "Wade Pittman", Age = 52, Sex = "m", Seed = 12550, Last = "Tue Oct 31", Where = "grain co-op, night security",
            Desc = Frag("Heavy-set, grey moustache, reflective jacket. Left a note at his post: ", I("\"gone to see who is under the light.\"")),
            Phone = "555-0156", Who = "Barb", Rot = 1.1, Pin = "red", Torn = [5, 6], Look = new() { Beard = "mustache" } },
        new() { Id = "dale", Name = "Dale Okafor", Age = 41, Sex = "m", Seed = 44019, Last = "Fri Oct 20", Where = "his home, Ohio",
            Desc = Frag("Radio hobbyist. His receiver was found running, tuned to 5.307 MHz. ", A(new() { Href = SiteUrl("lampblack", "/") }, "His logs"), " are still being updated. Not by his family."),
            Phone = "555-0131", Who = "Ada", Rot = -2.6, Pin = "blue", Torn = [0, 4], Look = new() { Skin = 0.85 } },
        new() { Id = "teo", Name = "Teodor Brask", Nick = "\"Teo\"", Age = 34, Sex = "m", Seed = 66802, Last = "Sat Sep 9", Where = "rest stop, mile 112",
            Desc = Frag("Long-haul driver, tall, tattoo of a compass on left wrist. Truck found idling, headlights on, cab locked from the inside."),
            Phone = "555-0168", Who = "Mira", Rot = 0.7, Pin = "yellow", Torn = [1, 2, 3, 7] },
        new() { Id = "ines", Name = "Ines Carvalho", Age = 45, Sex = "f", Seed = 20888, Last = "Aug 2022", Where = "Harlan Falls",
            Desc = Frag("In March 2023 she phoned her sister: ", I("\"I'm with ", A(new() { Href = SiteUrl("openlamp", "/") }, "the Lamp"), " now. I'm happy. Stop looking.\""), " Her sister is still looking."),
            Phone = "555-0115", Who = "Bia", Rot = -1.9, Pin = "green", Torn = [] },
    ];
    static readonly Flyer[] FOUND =
    [
        new() { Id = "celia", Name = "Celia Hart", Age = 24, Sex = "f", Seed = 81144, Last = "missing Aug 30 · found Sep 14", Where = "walking the median of I-80 at 3:07 AM",
            Desc = Frag("Unharmed. Would only say: ", I("\"the lamp was on.\"")), Phone = "", Who = "", Rot = -1.6, Pin = "red", Torn = [] },
        new() { Id = "moses", Name = "Moses Tran", Age = 61, Sex = "m", Seed = 30915, Last = "missing Sep 22 · found Oct 3", Where = "in his own car, in his own driveway",
            Desc = Frag("Doesn't remember the eleven days. Says he was ", I("\"waiting to be called in.\"")), Phone = "", Who = "", Rot = 2, Pin = "white", Torn = [] },
        new() { Id = "priya", Name = "Priya Dhillon", Age = 36, Sex = "f", Seed = 57720, Last = "missing Oct 12 · found Nov 2", Where = "came home on her own",
            Desc = Frag("Her family says she's fine. Her family has asked us to take this down. We will not be taking this down."), Phone = "", Who = "", Rot = -0.6, Pin = "blue", Torn = [], Look = new() { Skin = 0.5 } },
        new() { Id = "tomas", Name = "Tomas Feld", Age = 44, Sex = "m", Seed = 14473, Last = "missing Jul 2023 · found Nov 20", Where = "at the Open Lamp's retreat",
            Desc = Frag("Says he is staying. He is an adult; police say there is nothing they can do. He sends his love. It is not his handwriting."), Phone = "", Who = "", Rot = 1.4, Pin = "yellow", Torn = [] },
    ];

    sealed class TabsProps { public Flyer F = null!; }
    static VNode Tabs(TabsProps p) =>
        Div(new() { Class = "ls-tabs" }, Enumerable.Range(0, 8).Select(i => p.F.Torn.Contains(i) ? Span(new() { Key = i, Class = "torn" }) : Span(new() { Key = i }, p.F.Who, " ", p.F.Phone)));

    sealed class FlyerProps { public Flyer F = null!; public int Mad; public bool Found; }
    static VNode FlyerView(FlyerProps p)
    {
        var (f, mad) = (p.F, p.Mad);
        return Div(new() { Class = "ls-flyer" + (p.Found ? " found" : ""), Style = new() { Transform = $"rotate({Num(f.Rot)}deg)" } },
            I(new() { Class = "ls-pin " + f.Pin }),
            Div(new() { Class = "ls-h" }, p.Found ? "FOUND" : "MISSING"),
            Div(new() { Class = "ls-photo" }, Art(new ArtProps { Id = "portrait", Seed = f.Seed, Style = f.Style != null ? f.Style(mad) : "photo" })),
            Div(new() { Class = "ls-name" }, f.Name, " ", f.Nick != null ? Span(f.Nick) : null),
            Div(new() { Class = "ls-meta" }, "Age ", f.Age, " · ", B(p.Found ? "" : "Last seen: "), f.Last, Br(), f.Where),
            P(new() { Class = "ls-desc" }, f.Desc),
            !p.Found ? Div(new() { Class = "ls-call" }, "IF YOU HAVE ANY INFORMATION CALL ", B(f.Phone)) : null,
            p.Found ? Div(new() { Class = "ls-stamp" }, "FOUND") : null,
            f.Note != null && f.Note(mad) != null ? Div(new() { Class = "ls-marker" }, f.Note(mad)) : null,
            !p.Found ? C(Tabs, new TabsProps { F = f }) : null);
    }

    sealed class MadProps { public int Mad; }
    static VNode M0thFlyer(MadProps p) =>
        Div(new() { Class = "ls-flyer ls-m0th", Style = new() { Transform = "rotate(1.2deg)" } },
            I(new() { Class = "ls-pin black" }),
            Div(new() { Class = "ls-h" }, "MISSING?"),
            Div(new() { Class = "ls-photo" }, C(SitesCCommon.BrokenImg, new SitesCCommon.BrokenImgProps { Alt = "no photo on file", W = 150, H = 180 })),
            Div(new() { Class = "ls-name" }, "m0th"),
            Div(new() { Class = "ls-meta" }, "Age unknown · ", B("Last seen: "), "Thu Dec 7, 01:00", Br(), "somewhere off the interstate, at a laptop"),
            P(new() { Class = "ls-desc" }, "Has not slept in three nights. ", p.Mad >= 3 ? "Is reading this right now." : "Was reading something."),
            Div(new() { Class = "ls-call" }, "IF YOU SEE THIS PERSON, TELL THEM TO ", B("KEEP ONE LAMP ON")),
            Div(new() { Class = "ls-tabs" }, Enumerable.Range(0, 8).Select(i => Span(new() { Key = i, Class = "torn" }))));

    sealed class BoardProps : IChildren { public string Path = ""; public object? Children { get; set; } }
    static VNode Board(BoardProps p)
    {
        int n = 2214 + (SitesCCommon.Visits.TryGetValue("lastseen", out var v) ? v : 0) * 3;
        return Div(new() { Class = "ls-root" },
            Div(new() { Class = "ls-frame" },
                Div(new() { Class = "ls-banner" },
                    I(new() { Class = "ls-pin red" }), I(new() { Class = "ls-pin red r" }),
                    H1("LAST SEEN"),
                    P("a volunteer board for the ones the papers forgot · Route 9 corridor & elsewhere · updated nightly")),
                Div(new() { Class = "ls-nav" },
                    A(new() { Href = "/", Class = p.Path == "/" ? "on" : "" }, "MISSING (", MISSING.Length, ")"),
                    A(new() { Href = "/found", Class = p.Path == "/found" ? "on" : "" }, "FOUND (", FOUND.Length, ")"),
                    Span(new() { Class = "ls-nav-n" }, Locale(n), " people have looked at this board")),
                p.Children));
    }

    /* ───────────────────────── pages ───────────────────────── */
    static VNode? TipRow(SlotItem it, int i) => Li(new() { Key = "s" + i }, P(it.Text), Span("— ", it.Author, it.Date != null ? ", " + it.Date : ""));

    public static VNode Missing(PageProps _p)
    {
        var mad = SitesCCommon.UseMad();
        return C(Board, new BoardProps { Path = "/" },
            Div(new() { Class = "ls-grid" },
                MISSING.Select(f => C(FlyerView, new FlyerProps { F = f, Mad = mad }).WithKey(f.Id)),
                mad >= 2 ? C(M0thFlyer, new MadProps { Mad = mad }) : null),
            Div(new() { Class = "ls-cards" },
                Div(new() { Class = "ls-card tips" },
                    H2("LATEST TIPS"),
                    Ul(
                        Li(P("Saw a woman matching June's description walking north on Route 9 around 3:30 AM Dec 6. She was walking toward the lot light, not away from it."), Span("— trucker_ron, Dec 6")),
                        Slot(new SlotProps { Id = "lastseen.board.1", Render = TipRow }),
                        Li(P("The names on this board are all on ", A(new() { Href = SiteUrl("openlamp", "/vigil.html") }, "the Open Lamp's \"vigil\" list"), ". ALL of them. Someone call the police about those people."), Span("— kerri-anne, Dec 6")),
                        Li(P("Kestrel's last stream is reposted on ", A(new() { Href = SiteUrl("viewingroom", "/") }, "that viewing room blog"), ". Don't watch it alone. Don't watch it at 3."), Span("— anon, Nov 30")),
                        Slot(new SlotProps { Id = "lastseen.board.2", Render = TipRow }),
                        Li(P("Dale's logs are still going up on ", A(new() { Href = SiteUrl("lampblack", "/") }, "his server"), ". He's not the one writing them."), Span("— Ada O., Nov 2")))),
                Div(new() { Class = "ls-card about" },
                    H2("WHY THIS BOARD"),
                    P("The police board only lists people the police are looking for. These are the ones nobody is looking for hard enough: night workers, drivers, people who live alone, people who were \"going through something.\""),
                    P("If you put someone up, keep their tabs stocked. If you take a tab, call."),
                    P(new() { Class = "ls-hid" }, C(Hidden, new HiddenProps { Id = "lastseen-guestbook", Exp = 2 }, "three of them signed the same guestbook before they went.")),
                    P(new() { Class = "ls-small" }, "This board is run by volunteers. We are not police. Do not go looking under any lights."))));
    }

    public static VNode Found(PageProps _p)
    {
        var mad = SitesCCommon.UseMad();
        return C(Board, new BoardProps { Path = "/found" },
            Div(new() { Class = "ls-card intro" },
                P("We list them here because being found isn't the end. Read what they said."),
                mad >= 3 ? P(new() { Class = "ls-wrong" }, "They all said one more thing, m0th. They said it was your turn.") : null),
            Div(new() { Class = "ls-grid four" },
                FOUND.Select(f => C(FlyerView, new FlyerProps { F = f, Mad = mad, Found = true }).WithKey(f.Id))),
            Div(new() { Class = "ls-cards" },
                Div(new() { Class = "ls-card tips" },
                    H2("SIGHTINGS OF THE FOUND"),
                    Ul(
                        Li(P("Celia stands at her kitchen window every night from 3 to 4. Just stands. Her mom asked us not to post this. Sorry, Mrs. Hart."), Span("— a neighbor")),
                        Slot(new SlotProps { Id = "lastseen.found.1", Render = TipRow }),
                        Li(P("Moses waves at the streetlight on his corner when he walks the dog. Waves, like he's being waved at."), Span("— D.T."))),
                    P(new() { Class = "ls-hid" }, C(Hidden, new HiddenProps { Id = "lastseen-found", Exp = 1 }, "they all came back with their lamps still on.")))));
    }

    public static VNode NotFound(PageProps _p) =>
        C(Board, new BoardProps { Path = "" }, Div(new() { Class = "ls-card intro" }, P("That page isn't on the board. Maybe it was taken down. ", A(new() { Href = "/" }, "Back to the board"), ".")));
}

// ═════════════════════════════════════════════════════════════════════════════ src/content/tumbler/data.ts

sealed record Service(string Id, string Name, string Tag, string Kind, double HitBase, double[] Val, double Heat, string Blurb);
sealed record ComboTier(string Item, string Name, string Short, int Size, double Quality, double Price, string? Bias, string Desc);
sealed record Pool(string Id, string Name, string Short, double Ban, double Speed, int Cap, int PackSize, double PackPrice, string Blurb);

static class TumblerData
{
    public static readonly Service[] SERVICES =
    [
        new("streamhaus", "StreamHaus", ".tv", "Streaming", 0.0273, [2, 9], 0.5, "Movie & series streaming. Fat combolists, cheap accounts, low heat."),
        new("toneocean", "ToneOcean", ".fm", "Music", 0.044, [1, 4], 0.4, "Music streaming. The easiest hits you will ever farm."),
        new("ghostvpn", "GhostVPN", ".net", "VPN", 0.05, [1, 3], 0.3, "Discount VPN resellers reuse passwords everywhere."),
        new("grubrunner", "GrubRunner", ".app", "Food delivery", 0.026, [2, 8], 0.6, "Food delivery credit and saved cards. Moderate value."),
        new("playvault", "PlayVault", ".gg", "Gaming", 0.0067, [12, 48], 1.1, "Game libraries & skins. Rarer hits, real money, watched hard."),
        new("fastcart", "FastCart", ".shop", "Retail", 0.00335, [35, 120], 1.5, "Retail accounts with stored cards. High value, high heat."),
        new("coinvault", "CoinVault", ".io", "Exchange", 0.00034, [280, 1600], 2.6, "Crypto exchange logins. A single hit can carry a run. Screaming loud."),
    ];
    public static Service ServiceById(string id) => SERVICES.FirstOrDefault(s => s.Id == id) ?? SERVICES[0];
    public static readonly ComboTier[] COMBOS =
    [
        new("combo_stale", "Stale Dump — Mixed 8k", "Stale 8k", 8000, 0.22, 0.0062, null, "Recycled breach dump. Mostly dead, but cheap volume to warm up the rig."),
        new("combo_mega", "Mega Dump — Mixed 30k", "Mega 30k", 30000, 0.16, 0.021, null, "Enormous low-quality list. A grind, but the odd hit adds up overnight."),
        new("combo_fresh", "Fresh Combo — Mixed 4k", "Fresh 4k", 4000, 0.55, 0.0048, null, "Freshly cracked and de-duped. The reliable workhorse list."),
        new("combo_private", "Private List — Verified 1.5k", "Private 1.5k", 1500, 0.80, 0.0045, null, "Hand-checked, de-duped, under 72h old. High hit rate, premium price."),
        new("combo_gaming", "Targeted — Gaming 800", "Gaming 800", 800, 0.88, 0.0030, "playvault", "Scraped from a gaming forum breach. Biased hard toward PlayVault."),
        new("combo_finance", "Targeted — Finance 500", "Finance 500", 500, 0.74, 0.0027, "coinvault", "Leaked from a fintech newsletter. Exchange & retail heavy. Very loud."),
    ];
    public static readonly Pool[] POOLS =
    [
        new("datacenter", "Datacenter", "DC", 0.021, 1.25, 4000, 1000, 0.0018, "Cheap, fast, and flagged on sight. Burns down quick on watched targets."),
        new("residential", "Residential", "RES", 0.006, 1.0, 2500, 500, 0.0060, "Real home IPs. Slower, pricey, but they survive. Botnet nodes land here."),
        new("mobile", "Mobile (4G/5G)", "MOB", 0.0022, 0.85, 800, 200, 0.0082, "Carrier-grade NAT. Almost unbannable, slow and expensive. For CoinVault runs."),
    ];
}

// ═════════════════════════════════════════════════════════════════════════════ src/content/tumbler/engine.ts (the state + read side)

sealed class ActiveCombo { public string Item = "", Name = "", Short = ""; public int Total, Done; public double Quality; public string? Bias; }
sealed class Stash { public double Usd; public int Count; }
sealed record LogLine(string K, string T);
sealed class TumblerSlice
{
    public bool Running; public string Target = "streamhaus"; public ActiveCombo? Combo; public int Threads = 60; public bool Autosell;
    public int Hits, Invalid, Banned, Retries;
    public List<LogLine> Log = [];
    public Dictionary<string, Stash> Stash = new();
    public Dictionary<string, int> Pools = new() { ["datacenter"] = 1000, ["residential"] = 0, ["mobile"] = 0 };
    public Dictionary<string, double> Flagged = new() { ["datacenter"] = 0, ["residential"] = 0, ["mobile"] = 0 };
    public string Route = "datacenter"; public double RotateReady; public double Acc, HeatAcc; public int LifetimeHits, BotnetProxies;
}

static class TumblerEngine
{
    static readonly TumblerSlice _t = new();
    public static TumblerSlice Tum() => _t;
    static int _logSeq;
    public static int LogVersion() => _logSeq;
    public static int ProxiesLeft() { var T = Tum(); return T.Pools["datacenter"] + T.Pools["residential"] + T.Pools["mobile"]; }
    public static double RotateCooldown() => Math.Max(0, Tum().RotateReady - S.T);
    public static double StashUsd() { var T = Tum(); double s = 0; foreach (var k in T.Stash.Keys) s += T.Stash[k].Usd; return s; }
    public static int StashCount() { var T = Tum(); int s = 0; foreach (var k in T.Stash.Keys) s += T.Stash[k].Count; return s; }
    // the write side (runs, sales, rotation) belongs to the game port; the example only renders a fixed state
    public static void StartRun() { }
    public static void StopRun(string why) { }
    public static bool LoadCombo(string item) => false;
    public static double SellStash() => 0;
    public static void AddProxies(string pool, int n, string source, bool quiet = false) { }
    public static bool Rotate() => false;
}

// ═════════════════════════════════════════════════════════════════════════════ src/content/tumbler/tumbler.tsx

/** Tumbler — the account checker window: pick a target & threads, load a combolist, run it, watch the terminal. */
static class Tumbler
{
    public static void Setup()
    {
        // the fixed state examples.tsx sets up (setupTumbler)
        var T = TumblerEngine.Tum();
        S.Inv["combo_fresh"] = 2; S.Inv["combo_private"] = 1; S.Inv["combo_gaming"] = 1;
        S.T = 100;
        T.Running = false; T.Target = "playvault"; T.Threads = 200; T.Autosell = true;
        T.Combo = new ActiveCombo { Item = "combo_fresh", Name = "Fresh Combo — Mixed 4k", Short = "Fresh 4k", Total = 4000, Done = 1234, Quality = 0.55 };
        T.Hits = 7; T.Invalid = 1180; T.Banned = 41; T.Retries = 6;
        T.Log = [
            new("sys", "loaded Fresh Combo — Mixed 4k — 4,000 lines"),
            new("invalid", "[INVALID] jdoe12@mailnest.test:pass123"),
            new("invalid", "[INVALID] bluefox@coldmail.example:qwerty1"),
            new("hit", "[HIT] nina88@zippo.fake:hunter2 | PlayVault | $31.00"),
            new("banned", "[BANNED] proxy 10.4.22.9 (DC) — retrying"),
            new("retry", "[RETRY] kenji7@nullbox.test:dragon7"),
            new("invalid", "[INVALID] kenji7@nullbox.test:dragon7"),
            new("hit", "[HIT] velma@webpost.invalid:letmein | PlayVault | $18.40"),
            new("sys", "checker stopped by operator"),
        ];
        T.Stash = new() { ["playvault"] = new() { Usd = 49.4, Count = 2 }, ["streamhaus"] = new() { Usd = 6.5, Count = 1 } };
        T.Pools = new() { ["datacenter"] = 640, ["residential"] = 900, ["mobile"] = 120 };
        T.Flagged = new() { ["datacenter"] = 0.42, ["residential"] = 0.1, ["mobile"] = 0 };
        T.Route = "residential"; T.RotateReady = 112.5; T.BotnetProxies = 650;
    }

    static VNode Terminal()
    {
        UseGame(10);
        var T = TumblerEngine.Tum();
        var @ref = UseRef<HTMLDivElement>();
        var ver = TumblerEngine.LogVersion();
        // keep pinned to the bottom as lines stream in
        UseEffect(() => { var el = @ref.Current; if (el != null) el.scrollTop = el.scrollHeight; }, [ver, T.Log.Count]);
        return Div(new() { Class = "tb-term", Ref = @ref },
            T.Log.Count == 0 ? Div(new() { Class = "tb-idle" }, ">", " idle. load a combolist, pick a target, press RUN.", Span(new() { Class = "tb-cursor" })) : null,
            T.Log.Select((l, i) => Div(new() { Key = i, Class = "tb-line " + l.K }, l.K == "hit" ? C(HitLine, l.T) : l.T)),
            T.Running ? Div(new() { Class = "tb-line sys tb-cursor" }) : null);
    }

    static VNode HitLine(string t)
    {
        // [HIT] user@dom:pw | Service | $x — bold the service+value
        int bar = t.IndexOf(" | ", StringComparison.Ordinal);
        if (bar < 0) return Frag(t);
        return Frag(B(t[..5]), t[5..bar], B(t[bar..]));
    }

    public static VNode TumblerView()
    {
        var S_ = UseGame(8); _ = S_;
        var T = TumblerEngine.Tum();
        var svc = TumblerData.ServiceById(T.Target);
        var left = TumblerEngine.ProxiesLeft();
        var owned = TumblerData.COMBOS.Where(c => Count(c.Item) > 0).ToList();
        var banked = TumblerEngine.StashCount();

        void Run() { if (T.Running) TumblerEngine.StopRun("checker stopped by operator"); else TumblerEngine.StartRun(); }

        return Div(new() { Class = "tb" },
            Div(new() { Class = "tb-head" },
                Div(new() { Class = "tb-head-l" },
                    Div(new() { Class = "tb-brand" }, B("TUMBLER"), " ", Small("credential validation suite · v3.9")),
                    Div(new() { Class = "tb-controls" },
                        Div(new() { Class = "tb-ctl" },
                            Label("Target service"),
                            Select(new() { Class = "tb-sel", Value = T.Target, Disabled = T.Running,
                                           OnChange = e => { T.Target = e.Target<HTMLSelectElement>().value; Sfx("ui.tab"); } },
                                TumblerData.SERVICES.Select(s => Option(new() { Key = s.Id, Value = s.Id }, s.Name, s.Tag, " — ", s.Kind)))),
                        Div(new() { Class = "tb-ctl" },
                            Label("Threads", ModMul("tumbler.speed") > 1 ? $" · rig ×{JsNum.toFixed(ModMul("tumbler.speed"), 2)}" : ""),
                            Div(new() { Class = "tb-threads" },
                                Input(new() { Type = "range", Min = 10, Max = 400, Step = 10, Value = T.Threads, Disabled = T.Running,
                                              OnInput = e => { T.Threads = int.Parse(e.Target<HTMLInputElement>().value); } }),
                                B(T.Threads))),
                        Div(new() { Class = "tb-ctl" },
                            Label(" "),
                            Button(new() { Class = "tb-btn " + (T.Running ? "stop" : "go"), OnClick = _ => Run(),
                                           Disabled = !T.Running && (T.Combo == null || T.Combo.Done >= (T.Combo?.Total ?? 0) || left <= 0) },
                                T.Running ? "■ Stop" : "▶ Run"))))),

            Div(new() { Class = "tb-combo" },
                Span(new() { Class = "lbl" }, "Combolist"),
                T.Combo != null
                    ? Span(new() { Class = "cur" }, T.Combo.Name, " — ", Locale(T.Combo.Done), "/", Locale(T.Combo.Total), " checked")
                    : Span(new() { Class = "cur", Style = new() { Color = "#4e8870" } }, "none loaded"),
                !T.Running && owned.Count > 0
                    ? Select(new() { Value = "", OnChange = e => { var v = e.Target<HTMLSelectElement>().value; if (v != "") { TumblerEngine.LoadCombo(v); Sfx("ui.upgrade"); } } },
                        Option(new() { Value = "" }, T.Combo != null ? "swap list…" : "load list…"),
                        owned.Select(c => Option(new() { Key = c.Item, Value = c.Item }, c.Short, " ×", Count(c.Item), " (q", JsRound(c.Quality * 100), "%)")))
                    : null,
                owned.Count == 0 ? A(new() { Class = "shop", OnClick = _ => OpenUrl(SiteUrl("comboshop", "/")) }, "buy combolists on comboshop →") : null),

            C(Terminal),

            Div(new() { Class = "tb-status" },
                Span(new() { Class = "pill" }, T.Combo != null ? $"{Locale(T.Combo.Done)}/{Locale(T.Combo.Total)}" : "0/0", " checked"),
                Span(new() { Class = "pill " + (left <= 0 ? "bad" : left < 150 ? "warn" : "") }, Locale(left), " proxies"),
                Span(new() { Class = "pill" }, T.Hits, " hits"),
                Span(new() { Class = "pill", Style = new() { Color = "#3c6b56" } }, Locale(T.Invalid), " dead"),
                Span(new() { Class = "pill", Style = new() { Color = "#ff8a8f" } }, T.Banned, " banned"),
                Span(new() { Class = "grow" }),
                Label(new() { Class = "tb-auto", Title = "Instantly sell each hit at 85% (no toasts)" },
                    Input(new() { Type = "checkbox", Checked = T.Autosell, OnChange = e => { T.Autosell = e.Target<HTMLInputElement>().@checked; } }), " autosell"),
                Button(new() { Class = "tb-btn sell tb-bankbtn", Disabled = banked <= 0, Title = "Sell all banked accounts in one lot (full price + volume bonus)",
                               OnClick = _ => { var b = TumblerEngine.SellStash(); if (b > 0) Sfx("tumbler.sell"); } },
                    "Sell ", banked, " ", banked == 1 ? "hit" : "hits", " · $", JsNum.toFixed(TumblerEngine.StashUsd(), 2))));
    }
}

// ═════════════════════════════════════════════════════════════════════════════ src/content/tumbler/relay.tsx

/** Relay — the proxy manager: pools (datacenter / residential / mobile), health bars, buy packs, route & rotate.
 *  Residential pool also receives nodes donated by the Hive botnet (event 'proxies.add'). */
static class Relay
{
    static string PoolColor(double frac)
    {
        if (frac > 0.5) return "#37d08a";
        if (frac > 0.2) return "#e0a93b";
        return "#c4474d";
    }

    public static VNode RelayView()
    {
        UseGame(8);
        var T = TumblerEngine.Tum();
        var left = TumblerEngine.ProxiesLeft();
        var cd = TumblerEngine.RotateCooldown();

        void Buy(Pool p)
        {
            if (!Spend(p.PackPrice, $"{p.Name} proxy pack ×{p.PackSize}")) return;
            TumblerEngine.AddProxies(p.Id, p.PackSize, "shop", true);
            Sfx("relay.buy");
            Notify("relay", "Proxies acquired", $"+{p.PackSize} {p.Name}", "good", 2800);
        }

        return Div(new() { Class = "rl" },
            Div(new() { Class = "rl-head" },
                B("RELAY"), " ", Small("proxy routing & rotation"),
                Span(new() { Class = "rl-total" }, "pool total  ", B(Locale(left)))),

            Div(new() { Class = "rl-body" },
                TumblerData.POOLS.Select(p =>
                {
                    var n = T.Pools[p.Id];
                    var frac = Math.Min(1, (double)n / p.Cap);
                    var flagged = T.Flagged[p.Id];
                    var routed = T.Route == p.Id;
                    var effBan = p.Ban * (1 + flagged * 1.4);
                    return Div(new() { Key = p.Id, Class = "rl-pool" + (routed ? " routed" : "") },
                        Div(new() { Class = "rl-pool-top" },
                            Span(new() { Class = "rl-pool-name" }, p.Name, " ", Small(p.Short)),
                            routed ? Span(new() { Class = "rl-tag route" }, "routed") : null,
                            Span(new() { Class = "rl-pool-count" }, B(Locale(n)), Small("of ~", Locale(p.Cap)))),
                        Div(new() { Class = "rl-bar" }, I(new() { Style = new() { Width = Pct(frac * 100), Background = PoolColor(frac) } })),
                        Div(new() { Class = "rl-pool-stats" },
                            Span("ban rate ", B(new() { Style = new() { Color = effBan > p.Ban * 1.3 ? "#e0a93b" : null } }, JsNum.toFixed(effBan * 100, 2), "%"), "/chk"),
                            Span("speed ", B("×", JsNum.toFixed(p.Speed, 2))),
                            Span("flagged ", B(new() { Style = new() { Color = flagged > 0.3 ? "#c4474d" : null } }, JsRound(flagged * 100), "%"))),
                        Div(new() { Class = "rl-pool-blurb" }, p.Blurb),
                        Div(new() { Class = "rl-pool-actions" },
                            Button(new() { Class = "rl-buy", OnClick = _ => Buy(p), Title = FmtUsd(p.PackPrice) },
                                "Buy ×", p.PackSize, " · ", FmtBtc(p.PackPrice)),
                            Button(new() { Class = "rl-route" + (routed ? " on" : ""), OnClick = _ => { T.Route = p.Id; Sfx("ui.tab"); } },
                                routed ? "✓ routing here" : "route checker here")));
                })),

            Div(new() { Class = "rl-foot" },
                Button(new() { Class = "rl-rotate", Disabled = cd > 0, OnClick = _ => { if (TumblerEngine.Rotate()) Sfx("relay.rotate"); } },
                    cd > 0 ? $"Rotate ({Math.Ceiling(cd)}s)" : "⟳ Rotate all pools"),
                Span("clears flagged circuits"),
                Span(new() { Class = "rl-botnet" }, "Hive nodes donated: ", Locale(T.BotnetProxies))));
    }
}
