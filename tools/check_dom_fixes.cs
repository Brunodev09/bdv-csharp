#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
#:property JsonSerializerIsReflectionEnabledByDefault=true
// HTML DOM fixes gate — the engine gaps MOTHLIGHT's port hit (dom-fixes), each against Chrome.
//
//   dotnet run tools/check_dom_fixes.cs            (from the repo root; renders offscreen)
//
// Part 1 — forms (headless, real input through SimulatedInput): tools/baselines/dom_fixes/forms.html + forms_scenarios.json
//   replayed like tools/baselines/dom_fixes/probe_forms.mjs does in Chrome with Playwright's mouse / keyboard: every event
//   (pointer / mouse / key / keypress / focus / beforeinput / input / change / submit / reset / formdata / invalid) with its
//   target, submitter, value and flags must equal Chrome's log (forms.out) line by line — submit buttons, implicit
//   submission (one field, default button, disabled default button, checkbox / select Enter), requestSubmit / submit(),
//   reset buttons + form.reset(), form="" association, form.elements / RadioNodeList, FormData + formdata, fieldset
//   disabled, required → invalid, novalidate, cancelled click / keydown / keypress / beforeinput / reset.
// Part 2 — DOM details: document / element getAnimations() with CSS animations and transitions (CSSAnimation / CSSTransition
//   driving the CSS engine), ::marker of the first list laid out in an out-of-flow root after boot, the components'
//   attribute order (Preact's JSX order), the DOM clock under --fixed-dt (sketches/dom_fixes_clock.cs), a stretched flex
//   scroller keeping its scroll offset when its content changes.
// Part 3 — layout + paint vs Chrome (rects of every id'd element and pixels; baselines made by
//   tools/baselines/dom/layout/probe_layout.mjs): layout1 (grid / flex stretch of form controls, <img width height> hints,
//   compressible % images in fr columns, % padding on an inline-block, overflowing centred lines, text-align: justify,
//   per-font size / cols widths), paint1 (double / groove / ridge / inset / outset, rounded dashed borders, input
//   text-align and vertical placement, textarea wrapping), markers (lists under transforms / opacity / grid), clips (nested
//   overflow clips: a scroller flush with a rounded screen keeps its corners — scrolled, composited, plain, rounded
//   scrollers, lists cut by a scroller; counted in pixels off by > 24 as the corners are a few hundred of them),
//   fixedscroll ([scroll] out-of-flow boxes vs the scrollers between them and their containing block: fixed on the viewport
//   below a scrolled scroller, transforms between / above, an absolute box outside an unpositioned scroller, a transformed
//   scroller, a fixed overlay in a contain: paint view (the Veil), contain: layout, will-change: transform — rects, pixels
//   and elementFromPoint at 12 points vs Chrome, <page>.hits), blendscroll ([scroll] multiply stamps in a composited
//   scroller scrolled after the first frame: the isolation groups measure the copied cards where the scroll put them —
//   NSD's reading-room blank band), fieldclip (a text field in a rounded scroller drawn as the same field outside it).
//   Part 2 also: a text field's scroll offset after blur ([scroll], Coinvale).
//   FIXES_PART=1,2,3 runs a subset; FIXES_DUMP=1 prints the full event logs of failing form scenarios.
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BdvEngine;
using BdvEngine.Dom;
using GateKit;
using Key = BdvEngine.Key;
using InputEvent = BdvEngine.Dom.InputEvent;
using static BdvEngine.Dom.DOM;
using Event = BdvEngine.Three.Event;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Gate.TimeoutSeconds = 900;
string B(string f) => Path.Combine(Gate.Root, "tools/baselines/dom_fixes", f);
string tmp = Path.Combine(Path.GetTempPath(), "bdv_dom_fixes_gate");
Directory.CreateDirectory(tmp);
bool only(string part) => Environment.GetEnvironmentVariable("FIXES_PART") is not { Length: > 0 } p || p.Split(',').Contains(part);

// ═════════════════════════════════════════════════════════════════════════════ part 1
if (only("1"))
{
    Console.WriteLine("DOM fixes gate — part 1: forms vs Chrome (event logs)");
    DOM.OverrideViewport = (800, 900);
    DOM.OverrideDpr = 1;
    var html = File.ReadAllText(B("forms.html"));
    foreach (Match m in Regex.Matches(html, @"<style[^>]*>(.*?)</style>", RegexOptions.Singleline))
    {
        var st = document.createElement("style"); st.textContent = m.Groups[1].Value; document.head.appendChild(st);
    }
    document.body.innerHTML = Regex.Match(html, @"<body[^>]*>(.*)</body>", RegexOptions.Singleline).Groups[1].Value;
    var log = FormsLog.Install();
    var chrome = Sections(File.ReadAllLines(B("forms.out")));
    var scenarios = JsonDocument.Parse(File.ReadAllText(B("forms_scenarios.json"))).RootElement;
    int same = 0, total = 0, ok = 0, n = 0;
    foreach (var sc in scenarios.EnumerateArray())
    {
        string name = sc[0].GetString()!;
        foreach (var step in sc[1].EnumerateArray()) FormsLog.Step(step.EnumerateArray().Select(x => x.GetString()!).ToArray());
        var mine = new List<string>(log);
        log.Clear();
        (document.activeElement as HTMLElement)?.blur();
        DOM.Tick(1 / 60.0);
        log.Clear();
        var want = chrome.TryGetValue(name, out var w) ? w : new List<string> { "<no Chrome baseline>" };
        total += want.Count; n++;
        int first = -1;
        for (int i = 0; i < Math.Max(mine.Count, want.Count); i++)
            if (i >= mine.Count || i >= want.Count || mine[i] != want[i]) { first = i; break; }
        same += first < 0 ? want.Count : first;
        if (first < 0) ok++;
        Gate.Check($"forms: {name}", first < 0, first < 0 ? $"{want.Count} events identical"
            : $"line {first + 1}: engine '{(first < mine.Count ? mine[first] : "<end>")}' vs Chrome '{(first < want.Count ? want[first] : "<end>")}'");
        if (first >= 0 && Environment.GetEnvironmentVariable("FIXES_DUMP") == "1")
            for (int i = 0; i < Math.Max(mine.Count, want.Count); i++)
                Console.WriteLine($"    {(i < mine.Count && i < want.Count && mine[i] == want[i] ? "  " : "!!")} {(i < mine.Count ? mine[i] : "<end>"),-60} {(i < want.Count ? want[i] : "<end>")}");
    }
    Gate.Info($"forms: {ok}/{n} scenarios, {same}/{total} event lines equal to Chrome's");
    document.body.innerHTML = "";
    DOM.OverrideViewport = null; DOM.OverrideDpr = null;
}

// ═════════════════════════════════════════════════════════════════════════════ part 2
if (only("2"))
{
    Gate.Blank();
    Console.WriteLine("part 2: DOM details (headless; expected values measured in Chrome)");
    DOM.OverrideViewport = (800, 600);
    DOM.OverrideDpr = 1;
    void Tick(int frames = 1) { for (int i = 0; i < frames; i++) DOM.Tick(1 / 60.0); }
    var css = document.createElement("style");
    css.textContent = """
        body { margin: 0; font: 14px Arial }
        @keyframes fade { from { opacity: 0 } to { opacity: 1 } } @keyframes spin { to { transform: rotate(360deg) } }
        #an { animation: fade 1000ms linear 200ms both, spin 2s linear infinite; }
        #tr { transition: opacity 1s linear, width 500ms linear 100ms; opacity: 1; width: 10px }
        #sh { animation: fade 300ms linear; }
        .win { position: absolute; left: 10px; top: 10px; width: 300px; height: 200px; overflow: auto }
        """;
    document.head.appendChild(css);

    // document.getAnimations(): CSS transitions, then CSS animations (CSSTransition / CSSAnimation), driving the CSS engine
    document.body.innerHTML = "<div id=an>a</div><div id=tr>b</div><div id=sh>c</div>";
    Tick(3);
    var tr = (HTMLElement)document.getElementById("tr")!;
    _ = tr.getBoundingClientRect();   // the before-change style exists (Chrome: the page was rendered)
    tr.style.opacity = "0"; tr.style.width = "110px"; _ = getComputedStyle(tr).opacity;
    Tick();
    string D(Animation a) => $"{a.GetType().Name} {(a is CSSAnimation ca ? ca.animationName : ((CSSTransition)a).transitionProperty)} {a.playState} target=#{((KeyframeEffect)a.effect!).target!.id} dur={J(a.effect!.getTiming().duration)} delay={J(a.effect.getTiming().delay)} iter={J(a.effect.getTiming().iterations)} fill={a.effect.getTiming().fill}";
    static string J(object? v) => v switch { double d when double.IsPositiveInfinity(d) => "Infinity", double d => d.ToString("R", CultureInfo.InvariantCulture), null => "undefined", _ => v.ToString()! };
    var list = document.getAnimations().Select(D).ToList();
    var want = new[]
    {
        "CSSTransition opacity running target=#tr dur=1000 delay=0 iter=1 fill=backwards",
        "CSSTransition width running target=#tr dur=500 delay=100 iter=1 fill=backwards",
        "CSSAnimation fade running target=#an dur=1000 delay=200 iter=1 fill=both",
        "CSSAnimation spin running target=#an dur=2000 delay=0 iter=Infinity fill=none",
        "CSSAnimation fade running target=#sh dur=300 delay=0 iter=1 fill=none",
    };
    Gate.Check("getAnimations(): CSS transitions + animations in Chrome's order", list.SequenceEqual(want), string.Join(" | ", list));
    var an = document.getElementById("an")!;
    var fade = (CSSAnimation)an.getAnimations()[0];
    fade.pause(); fade.currentTime = 700;
    string op1 = getComputedStyle(an).opacity, ps1 = fade.playState;
    fade.currentTime = 100;
    string op2 = getComputedStyle(an).opacity;
    Gate.Check("CSSAnimation pause + currentTime drive the style", op1 == "0.5" && ps1 == "paused" && op2 == "0" && fade.currentTime == 100,
               $"@700 opacity {op1} {ps1}, @100 (in the delay, fill both) {op2} (Chrome 0.5 paused, 0)");
    var trs = tr.getAnimations();
    if (trs.length < 2) { Gate.Check("CSSTransition objects", false, $"{trs.length} transitions on #tr (2)"); return Gate.Report("", "DOM FIXES FAIL"); }
    trs[0].pause(); trs[0].currentTime = 250;
    trs[1].pause(); trs[1].currentTime = 350;
    string top = getComputedStyle(tr).opacity, tw = getComputedStyle(tr).width;
    trs[0].cancel();
    string top2 = getComputedStyle(tr).opacity, tps = trs[0].playState; int left = (int)tr.getAnimations().length;
    Gate.Check("CSSTransition pause / currentTime / cancel", top == "0.75" && tw == "60px" && top2 == "0" && tps == "idle" && left == 1,
               $"opacity @250 {top}, width @350 {tw}, after cancel {top2} {tps}, {left} left (Chrome 0.75, 60px, 0 idle, 1)");
    fade.finish();
    string fps = fade.playState, fop = getComputedStyle(an).opacity;
    string spinFinish = "";
    var spin = (CSSAnimation)an.getAnimations()[1];
    try { spin.finish(); } catch (DOMException e) { spinFinish = e.name; }
    bool same = ReferenceEquals(document.getAnimations().FirstOrDefault(a => a is CSSAnimation { animationName: "spin" }), spin);
    Tick(30);
    int shortLeft = (int)document.getElementById("sh")!.getAnimations().length;
    Gate.Check("CSSAnimation finish / identity / finished ones leave the list", fps == "finished" && fop == "1" && spinFinish == "InvalidStateError" && same && shortLeft == 0,
               $"finish → {fps} opacity {fop}; infinite finish → {spinFinish}; same object {same}; a finished 300 ms animation listed {shortLeft}× (Chrome finished 1, InvalidStateError, true, 0)");

    // ::marker for the first list of the document, laid out inside an out-of-flow root (a Veil window) after boot
    document.body.innerHTML = "<div class=win id=win><div>loading…</div></div><p>outside</p>";
    Tick(3);
    document.getElementById("win")!.innerHTML = "<div><ol><li>one</li><li>two</li></ol></div>";
    Tick(2);
    int markers = DOM.debugLayout(document.getElementById("win")!).Split('\n').Count(l => l.Contains("::marker"));
    Gate.Check("::marker of a list first laid out in an out-of-flow root after boot", markers == 2, $"{markers} markers (2)");

    // a stretched flex item that scrolls keeps its offset when something inside it changes (the item's measuring pass laid it
    // out at its whole content height and clamped the offset to 0: Facade's Murmur editor jumped to the top on every edit);
    // content that shrinks still clamps it
    document.body.innerHTML = "<div style='display:flex;height:200px'><div id=sc style='flex:1;overflow-y:auto'>"
        + string.Concat(Enumerable.Range(0, 20).Select(i => $"<div id=r{i} style='height:50px'>row {i}</div>")) + "</div></div>";
    Tick(2);
    var sc = document.getElementById("sc")!;
    sc.scrollTop = 300;
    Tick(2);
    document.getElementById("r19")!.appendChild(document.createElement("span")).textContent = " (edited)";
    Tick(2);
    double kept = sc.scrollTop;
    for (int i = 4; i < 20; i++) document.getElementById($"r{i}")!.remove();
    Tick(2);
    double shrunk = sc.scrollTop;
    Gate.Check("a stretched flex scroller keeps its scroll offset when its content changes", kept == 300 && shrunk == 0,
               $"after an edit {kept} (300), after the content shrank to fit {shrunk} (0)");

    // [scroll] a text field scrolled to show its caret shows the start of its value again once it loses focus (Chrome, a
    // 100 px field: scrollLeft 164 at the end, 0 after blur; MOTHLIGHT's Coinvale log-in kept the offset: first letter cut)
    document.body.innerHTML = "<input id=tf style='width: 100px; font: 16px Arial'><input id=tf2>";
    Tick(2);
    var tf = (HTMLInputElement)document.getElementById("tf")!;
    tf.focus(); tf.value = "robin.longer.address@example.com"; tf.setSelectionRange(99, 99);
    _ = tf.getBoundingClientRect(); Tick(2);   // (laid out, as a rendered frame would: the input pass keeps the caret in view)
    double tfFocused = tf.scrollLeft;
    ((HTMLInputElement)document.getElementById("tf2")!).focus(); Tick(2);
    double tfBlurred = tf.scrollLeft;
    Gate.Check("a text field scrolled to its caret shows its start after blur", tfFocused > 100 && tfBlurred == 0,
               $"scrollLeft at the caret {tfFocused:0.#} (Chrome 164), after blur {tfBlurred} (0)");

    // [sites-money] title="…" tooltips (DOM.titleTooltips): shown after the pointer rests, the nearest titled ancestor's text,
    // title="" hides an outer title, gone on leave and on a press (not back until another titled element), off by default
    document.body.innerHTML = "<div id=tt1 title='Outer title' style='position:absolute;left:10px;top:10px;width:200px;height:40px'>"
        + "<span id=tt2 style='display:inline-block;width:60px;height:20px'>in</span>"
        + "<span id=tt3 title='' style='display:inline-block;width:60px;height:20px'>none</span></div>"
        + "<div id=tt4 title='Line one\nline two' style='position:absolute;left:10px;top:100px;width:200px;height:40px'>b</div>";
    Tick(2);
    void MoveTo(double x, double y) { SimulatedInput.mouseMove(x, y); Tick(1); }
    void Rest(double ms) { for (double t = 0; t < ms; t += 1000 / 60.0) DOM.Tick(1 / 60.0); }
    MoveTo(20, 15); Rest(900);
    bool offByDefault = DOM.titleTooltipShown == null;
    DOM.titleTooltips = true;
    MoveTo(21, 16); Rest(300);
    bool notYet = DOM.titleTooltipShown == null;
    Rest(600);
    string? shownOuter = DOM.titleTooltipShown;
    var tipEl = document.querySelector(".bdv-title-tip");
    bool tipBelow = tipEl != null && tipEl.getBoundingClientRect().top >= 16 + 10;
    MoveTo(85, 15); Rest(900);                       // over title="" → no tooltip
    string? shownEmpty = DOM.titleTooltipShown;
    MoveTo(20, 110); Rest(900);
    string? shownTwo = DOM.titleTooltipShown;
    SimulatedInput.mouseDown(0); Tick(1); SimulatedInput.mouseUp(0); Rest(900);
    string? afterPress = DOM.titleTooltipShown;
    MoveTo(300, 300); Rest(900);
    string? outside = DOM.titleTooltipShown;
    DOM.titleTooltips = false;
    Gate.Check("title tooltips: rest → text of the nearest titled element, title=\"\" hides, leave / press close, off by default",
        offByDefault && notYet && shownOuter == "Outer title" && tipBelow && shownEmpty == null && shownTwo == "Line one\nline two" && afterPress == null && outside == null,
        $"default {(offByDefault ? "off" : "ON")}, at 300 ms {(notYet ? "none" : "SHOWN")}, outer '{shownOuter}', below {tipBelow}, empty '{shownEmpty}', two '{shownTwo}', after press '{afterPress}', outside '{outside}'");
    document.body.innerHTML = "";

    // the component layer sets attributes in JSX order (Preact): <a href class title>
    var host = document.createElement("div"); document.body.appendChild(host);
    BdvEngine.Dom.Components.Html.Render(BdvEngine.Dom.Components.Html.Div(
        BdvEngine.Dom.Components.Html.A(new() { Href = "/x", Class = "c", Title = "t" }, "a"),
        BdvEngine.Dom.Components.Html.Span(new() { Style = "color: red", Id = "s", Class = "k" }, "b"),
        BdvEngine.Dom.Components.Html.Span(new() { Class = "k2", ["data-x"] = 1 }, "c"),
        BdvEngine.Dom.Components.Html.Span(new() { Style = new() { Color = "red" }, Id = "s2", Class = "k" }, "d"),
        BdvEngine.Dom.Components.Html.I(new() { Class = "z", Style = "top: 1px" }, "e")), host);
    BdvEngine.Dom.Components.Html.Flush();
    string outer = host.innerHTML;
    // real Preact 10 in Chrome (mothlight/node_modules/preact): props in JSX order; a style set through the CSSOM becomes an
    // attribute lazily (Blink: on first read), so it comes after the attributes set meanwhile
    const string wantHtml = "<div><a href=\"/x\" class=\"c\" title=\"t\">a</a><span id=\"s\" class=\"k\" style=\"color: red;\">b</span><span class=\"k2\" data-x=\"1\">c</span><span id=\"s2\" class=\"k\" style=\"color: red;\">d</span><i class=\"z\" style=\"top: 1px;\">e</i></div>";
    Gate.Check("components: attributes in JSX order (Preact)", outer == wantHtml, outer);
    BdvEngine.Dom.Components.Html.Render(null, host);
    document.body.innerHTML = "";
    DOM.OverrideViewport = null; DOM.OverrideDpr = null;

    // the DOM clock under --fixed-dt 0.016: exactly 16 ms a frame (the engine handed the DOM a float dt: 16.0000008)
    var run = Gate.RunSketch("sketches/dom_fixes_clock.cs", "--fixed-dt", "0.016", "--exit-after", "12", "--offscreen", "--nostats");
    var steps = Regex.Matches(run, @"CLOCK (\S+)").Select(m => double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToList();
    Gate.Check("DOM clock under --fixed-dt 0.016: rAF timestamps 16 ms apart exactly", steps.Count >= 5 && steps.All(s => s == 16),
               $"{steps.Count} steps: {string.Join(" ", steps.Take(6).Select(s => s.ToString("R", CultureInfo.InvariantCulture)))}");
}

// ═════════════════════════════════════════════════════════════════════════════ part 3
if (only("3"))
{
    Gate.Blank();
    Console.WriteLine("part 3: layout + paint pages vs Chrome (rects + pixels)");
    Environment.SetEnvironmentVariable("BDV_FONT_MAP", "0");
    foreach (var (page, meanMax, overMax) in new[] { ("layout1", 1.3, -1), ("paint1", 1.5, -1), ("markers", 0.5, -1), ("clips", 0.15, 40), ("fixedscroll", 0.15, 40), ("blendscroll", 0.15, 40) })
    {
        string html = B(page + ".html");
        string size = Regex.Match(File.ReadAllText(html), @"<!--\s*size\s+(\d+x\d+)").Groups[1].Value;
        if (size.Length == 0) size = "800x600";
        string png = Path.Combine(tmp, page + ".png");
        var run = Gate.RunSketch("sketches/dom_page.cs", "--page", html, "--shot", png, "--size", size, "--offscreen", "--dpr", "1", "--nostats", "--rects");
        var mine = Regex.Matches(run, @"RECT (\S+) ([-\d.]+) ([-\d.]+) ([-\d.]+) ([-\d.]+)").GroupBy(m => m.Groups[1].Value)
            .ToDictionary(g => g.Key, g => Enumerable.Range(2, 4).Select(i => double.Parse(g.First().Groups[i].Value)).ToArray());
        int n = 0, missing = 0, within = 0; double worst = 0; string worstId = "";
        foreach (var line in File.ReadAllLines(B(page + ".rects")))
        {
            var p = line.Split(' ');
            if (p.Length < 6) continue;
            if (!mine.TryGetValue(p[1], out var v)) { missing++; continue; }
            n++;
            double d = 0;
            for (int i = 0; i < 4; i++) d = Math.Max(d, Math.Abs(v[i] - double.Parse(p[2 + i], CultureInfo.InvariantCulture)));
            if (d <= 0.05) within++;
            if (d > worst) { worst = d; worstId = p[1]; }
        }
        Gate.Check($"{page}: getBoundingClientRect", n > 0 && missing == 0 && worst <= 0.05, $"{within}/{n} elements within 0.05 px, worst {worst:0.###} px ({worstId}){(missing > 0 ? $", {missing} missing" : "")}");
        // [scroll] <page>.hits: document.elementFromPoint at the page's points (probe_layout.mjs) — the element hit must be Chrome's
        if (File.Exists(B(page + ".hits")))
        {
            var mineHits = Regex.Matches(run, @"HIT (\S+) (\S+) (\S+)").ToDictionary(m => m.Groups[1].Value + "," + m.Groups[2].Value, m => m.Groups[3].Value);
            var bad = new List<string>(); int nh = 0;
            foreach (var line in File.ReadAllLines(B(page + ".hits")))
            {
                var p = line.Split(' ');
                if (p.Length < 4) continue;
                nh++;
                string got = mineHits.TryGetValue(p[1] + "," + p[2], out var g) ? g : "<none>";
                if (got != p[3]) bad.Add($"({p[1]},{p[2]}) {got} vs Chrome {p[3]}");
            }
            Gate.Check($"{page}: elementFromPoint", nh > 0 && bad.Count == 0, bad.Count == 0 ? $"{nh}/{nh} points hit Chrome's element" : string.Join("; ", bad));
        }
        var (mean, over) = Diff(GateImage.Load(png), GateImage.Load(B(page + ".png")));
        Gate.Check($"{page}: pixels vs Chrome", mean <= meanMax && (overMax < 0 || over <= overMax), $"mean |Δ| {mean:0.###} (≤ {meanMax}), {over} px > 24{(overMax >= 0 ? $" (≤ {overMax})" : "")}");
    }
    {
        // [scroll] fieldclip: a text field in a rounded scroller draws as the same field outside it (the scroller's corner
        // radii were put on the field's content box and cut its first letter: Coinvale's log-in e-mail)
        string fpng = Path.Combine(tmp, "fieldclip.png");
        Gate.RunSketch("sketches/dom_page.cs", "--page", B("fieldclip.html"), "--shot", fpng, "--size", "420x120", "--offscreen", "--dpr", "1", "--nostats");
        var fi = GateImage.Load(fpng);
        int worstF = 0, offF = 0;
        for (int y = 40; y < 80; y++)
            for (int x = 14; x < 190; x++)
            {
                var p = fi[x, y]; var q = fi[x + 200, y];
                int d = Math.Max(Math.Abs(p.R - q.R), Math.Max(Math.Abs(p.G - q.G), Math.Abs(p.B - q.B)));
                worstF = Math.Max(worstF, d); if (d > 24) offF++;
            }
        Gate.Check("fieldclip: a text field in a rounded scroller = the same field outside it", offF == 0, $"{offF} px differ by > 24 (worst {worstF})");
    }
}

return Gate.Report("DOM FIXES PASS — forms, layout follow-ups, paint, DOM details = Chrome", "DOM FIXES FAIL");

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

static Dictionary<string, List<string>> Sections(string[] lines)
{
    var d = new Dictionary<string, List<string>>();
    List<string>? cur = null;
    foreach (var l in lines)
    {
        if (l.StartsWith("== ")) { cur = d[l[3..]] = new(); continue; }
        cur?.Add(l);
    }
    return d;
}

/// <summary>The C# twin of tools/baselines/dom_fixes/forms_logger.js: the same listeners, the same lines, the same API steps.</summary>
static class FormsLog
{
    static readonly List<string> Log = new();
    static readonly Dictionary<string, bool> Prevent = new();
    static bool _allowSubmit;
    static void L(string s) => Log.Add(s);
    static string Id(object? n) => n switch { null => "null", Window => "window", Document => "document", Element e when e.id.Length > 0 => "#" + e.id, Node x => x.nodeName.ToLowerInvariant(), _ => "?" };
    static readonly string[] Types = { "pointerdown", "mousedown", "pointerup", "mouseup", "click", "keydown", "keypress", "keyup", "focus", "blur", "beforeinput", "input", "change", "submit", "reset", "formdata", "invalid" };

    /// <summary>JSON.stringify of a string (JS escapes: only " \ and control characters).</summary>
    internal static string J(string? s)
    {
        if (s == null) return "null";
        var b = new StringBuilder("\"");
        foreach (char c in s)
            b.Append(c switch { '"' => "\\\"", '\\' => "\\\\", '\n' => "\\n", '\r' => "\\r", '\t' => "\\t", '\b' => "\\b", '\f' => "\\f", < ' ' => $"\\u{(int)c:x4}", _ => c.ToString() });
        return b.Append('"').ToString();
    }
    static string Fd(FormData f) => "[" + string.Join(",", f.Select(kv => J(kv.Key + "=" + (kv.Value as string ?? "[file]")))) + "]";
    static string ValueOf(object? t) => t switch { HTMLInputElement i => i.value, HTMLTextAreaElement a => a.value, HTMLSelectElement s => s.value, HTMLButtonElement b => b.value, _ => null! };

    public static List<string> Install()
    {
        foreach (var t in Types)
            document.addEventListener(t, (Event ev) =>
            {
                var e = (DomEvent)ev;
                string x = "";
                if (t == "submit") x = " submitter=" + Id(((SubmitEvent)e).submitter) + " " + e.GetType().Name;
                if (t == "click") x = " detail=" + ((UIEvent)e).detail + " " + e.GetType().Name;
                if (t.StartsWith("key")) x = " key=" + J(((KeyboardEvent)e).key) + (t == "keypress" ? " charCode=" + ((KeyboardEvent)e).charCode : "");
                if (t == "beforeinput") x = " " + ((InputEvent)e).inputType + " data=" + J(((InputEvent)e).data);
                if (t is "input" or "change") x = " value=" + J(ValueOf(e.target)) + (e.target is HTMLInputElement { type: "checkbox" or "radio" } c ? " checked=" + (c.@checked ? "true" : "false") : "");
                if (t == "formdata") x = " " + Fd(((FormDataEvent)e).formData) + " " + e.GetType().Name;
                L(t + " " + Id(e.target) + x + (e.isTrusted ? "" : " untrusted") + (e.bubbles ? "" : " nobubble") + (e.cancelable ? "" : " nocancel"));
                if (Prevent.TryGetValue(t, out var p) && p) { Prevent[t] = false; e.preventDefault(); L("  (prevented " + t + ")"); }
            }, true);
        document.addEventListener("submit", (Event ev) =>
        {
            if (_allowSubmit) { _allowSubmit = false; L("  (submit default not prevented)"); return; }
            ((DomEvent)ev).preventDefault();
        });
        return Log;
    }

    static Element Q(string s) => document.querySelector(s)!;
    static string St(HTMLFormElement f) => string.Join(" ", f.elements.Where(e => e.getAttribute("name") is { Length: > 0 }).Select(e =>
        e.getAttribute("name") + "=" + (e is HTMLInputElement { type: "checkbox" or "radio" } c ? (c.@checked ? "true" : "false") : J(ValueOf(e)))));

    static void Tick(int n = 2) { for (int i = 0; i < n; i++) DOM.Tick(1 / 60.0); }

    static Key KeyOf(char c) => c switch
    {
        >= 'a' and <= 'z' => Key.A + (c - 'a'),
        >= 'A' and <= 'Z' => Key.A + (c - 'A'),
        >= '0' and <= '9' => Key.Number0 + (c - '0'),
        ' ' => Key.Space,
        _ => Key.Unknown,
    };

    public static void Step(string[] st)
    {
        string op = st[0], a = st.Length > 1 ? st[1] : "", b = st.Length > 2 ? st[2] : "";
        switch (op)
        {
            case "click": SimulatedInput.click(Q(a)); Tick(); break;
            case "press":
            {
                var k = a == " " ? Key.Space : a == "Enter" ? Key.Enter : KeyOf(a[0]);
                SimulatedInput.keyDown(k);
                if (a.Length == 1) SimulatedInput.type(a);
                SimulatedInput.keyUp(k);
                Tick();
                break;
            }
            case "type":
                foreach (var c in a) { SimulatedInput.keyDown(KeyOf(c)); SimulatedInput.type(c.ToString()); SimulatedInput.keyUp(KeyOf(c)); Tick(1); }
                Tick();
                break;
            case "focus": ((HTMLElement)Q(a)).focus(); Tick(1); break;
            case "state": L("state " + a + " " + St((HTMLFormElement)Q(a))); break;
            case "api": Api(a, b, st.Length > 3 ? st[3] : ""); Tick(); break;
            default: throw new Exception("unknown step " + op);
        }
    }

    static void Api(string op, string a, string b)
    {
        try
        {
            switch (op)
            {
                case "selectValue": ((HTMLSelectElement)Q(a)).value = b; break;
                case "reset": ((HTMLFormElement)Q(a)).reset(); break;
                case "submit": ((HTMLFormElement)Q(a)).submit(); L("submit() returned"); break;
                case "requestSubmit":
                    if (b.Length > 0) ((HTMLFormElement)Q(a)).requestSubmit((HTMLElement)Q(b)); else ((HTMLFormElement)Q(a)).requestSubmit();
                    L("requestSubmit(" + b + ") returned");
                    break;
                case "disabled": L("disabled " + a + " " + (Q(a).matches(":disabled") ? "true" : "false") + " willValidate=" + (WillValidate(Q(a)) ? "true" : "false")); break;
                case "preventNext": Prevent[a] = true; break;
                case "allowNextSubmitDefault": _allowSubmit = true; break;
                case "formOf": L("form of " + a + " = " + Id(FormOf(Q(a)))); break;
                case "elements":
                {
                    var f = (HTMLFormElement)Q(a); var els = f.elements;
                    L("elements " + a + " length=" + els.length + " form.length=" + f.length + " " + els.GetType().Name + " [" + string.Join(" ", els.Select(Id)) + "]");
                    foreach (var nm in new[] { "k", "q", "dis", "j1", "outside", "ob", "fs", "missing" })
                    {
                        var it = els.namedItem(nm);
                        L("  namedItem(" + nm + ") = " + (it is RadioNodeList r ? "RadioNodeList[" + string.Join(" ", r.Select(Id)) + "] value=" + J(r.value) : it == null ? "null" : Id(it)));
                    }
                    L("  item(0)=" + Id(els.item(0)) + " [1]=" + Id(els[1]) + " item(99)=" + Id(els.item(99)));
                    break;
                }
                case "formdata":
                {
                    var d = new FormData((HTMLFormElement)Q(a));
                    L("FormData " + a + " " + Fd(d) + " get(k)=" + J(d.get("k") as string) + " getAll(k)=[" + string.Join(",", d.getAll("k").Select(v => J(v as string))) + "] has(dis)=" + (d.has("dis") ? "true" : "false"));
                    break;
                }
            }
        }
        catch (BdvEngine.Js.JsError e) { L(op + " threw " + e.name + ": " + e.message); }
    }

    static HTMLFormElement? FormOf(Element e) => e switch
    {
        HTMLInputElement i => i.form, HTMLButtonElement b => b.form, HTMLSelectElement s => s.form, HTMLTextAreaElement t => t.form,
        HTMLFieldSetElement f => f.form, HTMLOutputElement o => o.form, _ => null,
    };
    static bool WillValidate(Element e) => e switch
    {
        HTMLInputElement i => i.willValidate, HTMLButtonElement b => b.willValidate, HTMLSelectElement s => s.willValidate, HTMLTextAreaElement t => t.willValidate,
        HTMLFieldSetElement f => f.willValidate, HTMLOutputElement o => o.willValidate, _ => false,
    };
}
