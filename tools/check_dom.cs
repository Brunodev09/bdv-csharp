#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
#:property JsonSerializerIsReflectionEnabledByDefault=true
// HTML DOM gate (BdvEngine.Dom).
//
//   dotnet run tools/check_dom.cs            (from the repo root; ~2-3 minutes, renders offscreen)
//
// Part 1 — in-process, headless (no window, no GL): the web API surface on exact values — tree ops, selectors, classList /
//   dataset / attributes, style / cssText / custom properties, the cascade + var() + calc() through getComputedStyle,
//   events (capture → target → bubble, stopPropagation, once, preventDefault, CustomEvent), timers / rAF on the DOM clock,
//   localStorage, innerHTML round trip, canvas.toDataURL → img, synthesized input (hover, click, focus, typing, range,
//   checkbox, wheel scrolling, keyboard focus traversal) and the "UI wants pointer / keyboard" flags.
// Part 2 — parity with Chrome (baselines in tools/baselines/dom, made by probe.mjs / ts_delvehold.mjs in that folder):
//   getBoundingClientRect of every id'd element of the test pages, then the pixels of each page and of the Delvehold UI
//   chunk (sketches/dom_delvehold.cs: HUD top-left + Menu window, + confirm dialog) — the real TS code in Chrome vs the
//   line-by-line C# port.
using System.Globalization;
using System.Text.RegularExpressions;
using BdvEngine;
using BdvEngine.Dom;
using GateKit;
using static BdvEngine.Dom.DOM;
using Event = BdvEngine.Three.Event;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Gate.TimeoutSeconds = 600;
Console.WriteLine("DOM gate — part 1: headless web API");

DOM.OverrideViewport = (800, 600);
DOM.OverrideDpr = 1;
void Tick(int frames = 1) { for (int i = 0; i < frames; i++) DOM.Tick(1 / 60.0); }

// ── tree, selectors, attributes ──
var root = document.createElement("div"); root.id = "root";
document.body.appendChild(root);
root.innerHTML = "<ul class=\"list\"><li class=\"a\">one</li><li class=\"b on\" data-k=\"7\">two</li><li class=\"a\">three &amp; four</li></ul><p id=\"p\">x <b>y</b></p>";
var lis = root.querySelectorAll("li");
Gate.Check("innerHTML parse + querySelectorAll", lis.Count == 3 && root.querySelector("li.b.on")?.textContent == "two" && lis[2].textContent == "three & four",
           $"{lis.Count} li, .b.on='{root.querySelector("li.b.on")?.textContent}', third='{lis[2].textContent}'");
Gate.Check("innerHTML serialise", root.querySelector("#p")!.innerHTML == "x <b>y</b>" && lis[2].outerHTML == "<li class=\"a\">three &amp; four</li>",
           $"'{root.querySelector("#p")!.innerHTML}' / '{lis[2].outerHTML}'");
var li2 = (HTMLElement)lis[1];
Gate.Check("closest / matches / nth-child", li2.closest("ul") == root.firstChild && li2.matches("ul > li:nth-child(2)") && !li2.matches(":first-child")
                                            && root.querySelectorAll("li:not(.b)").Count == 2, "closest(ul), :nth-child(2), :not(.b)");
li2.classList.toggle("on"); li2.classList.add("x", "y"); li2.classList.remove("x");
Gate.Check("classList", li2.className == "b y" && li2.classList.contains("y") && !li2.classList.toggle("y") && li2.classList.toggle("z", true),
           $"className '{li2.className}'");
Gate.Check("dataset / attributes", (string)li2.dataset.k == "7" && li2.getAttribute("data-k") == "7" && li2.toggleAttribute("hidden") && li2.hasAttribute("hidden"),
           $"dataset.k={li2.dataset.k}");
li2.removeAttribute("hidden");
var frag = document.createDocumentFragment();
frag.append("text", document.createElement("span"));
root.querySelector("#p")!.replaceChildren(frag);
Gate.Check("fragment / replaceChildren / append", root.querySelector("#p")!.childNodes.Count == 2 && root.querySelector("#p > span") != null, "text + span moved in");

// ── style, cssText, custom properties, cascade ──
var sheet = document.createElement("style");
sheet.textContent = """
    .card { color: red }
    :root { --pad: 6px; --c: #c88a58 }
    .card { --w: 120px; width: calc(var(--w) + 2 * var(--pad)); padding: var(--pad); background-color: var(--missing, rgb(10, 20, 30)); border: 2px solid var(--c); box-sizing: border-box }
    .card.big { --w: 200px }
    .card .t { font: 600 18px/1.5 Georgia, serif; margin: 4px auto }
    #win .card { color: green !important }
    #root .card { color: blue }
    """;
document.head.appendChild(sheet);
var card = document.createElement("div"); card.className = "card";
var t = document.createElement("div"); t.className = "t"; t.textContent = "Title";
card.appendChild(t); root.appendChild(card);
var cs = getComputedStyle(card);
Gate.Check("var() + calc() + fallback", cs.width == "132px" && cs.paddingLeft == "6px" && cs.backgroundColor == "rgb(10, 20, 30)" && cs.borderTopColor == "rgb(200, 138, 88)",
           $"width {cs.width}, padding {cs.paddingLeft}, background {cs.backgroundColor}, border {cs.borderTopColor}");
card.classList.add("big");
Gate.Check("restyle on class change", getComputedStyle(card).width == "212px", $"width {getComputedStyle(card).width}");
root.id = "win";
Gate.Check("!important beats specificity", getComputedStyle(card).color == "rgb(0, 128, 0)", getComputedStyle(card).color);
root.id = "root";
Gate.Check("specificity beats order", getComputedStyle(card).color == "rgb(0, 0, 255)", getComputedStyle(card).color);
card.style.cssText = "width: 50px; --pad: 10px";
Gate.Check("inline style + cssText", getComputedStyle(card).width == "50px" && getComputedStyle(card).paddingTop == "10px" && card.style.width == "50px"
                                     && card.style.getPropertyValue("--pad").Trim() == "10px", $"cssText '{card.style.cssText}'");
card.style.setProperty("--w", "80px"); card.style.removeProperty("width");
Gate.Check("setProperty('--w') / removeProperty", getComputedStyle(card).width == "100px", $"width {getComputedStyle(card).width}");
var tcs = getComputedStyle(t);
Gate.Check("font shorthand / line-height", tcs.fontWeight == "600" && tcs.fontSize == "18px" && tcs.lineHeight == "27px", $"{tcs.fontWeight} {tcs.fontSize}/{tcs.lineHeight}");

// ── layout through the geometry API ──
var r = card.getBoundingClientRect();
Gate.Check("layout: box-sizing / offset*", r.width == 100 && card.offsetWidth == 100 && card.clientWidth == 96 && t.offsetHeight == 27,
           $"rect {r.width}x{r.height}, offset {card.offsetWidth}, client {card.clientWidth}, title h {t.offsetHeight}");

// ── events ──
var order = new List<string>();
var inner = document.createElement("button"); inner.textContent = "go"; card.appendChild(inner);
document.addEventListener("click", e => order.Add("doc-capture"), true);
card.addEventListener("click", e => order.Add("card-capture"), true);
inner.addEventListener("click", e => order.Add("target"));
card.addEventListener("click", e => { order.Add("card-bubble"); e.stopPropagation(); });
document.addEventListener("click", e => order.Add("doc-bubble"));
int onceCount = 0;
inner.addEventListener("click", () => onceCount++, new { once = true });
inner.click(); inner.click();
Gate.Check("capture → target → bubble, stopPropagation", string.Join(",", order.Take(4)) == "doc-capture,card-capture,target,card-bubble" && !order.Contains("doc-bubble"),
           string.Join(",", order.Take(5)));
Gate.Check("{ once: true }", onceCount == 1, $"{onceCount} call(s)");
object? detail = null;
card.addEventListener("ping", (Event e) => { detail = ((CustomEvent)e).detail; e.preventDefault(); });
bool notCancelled = card.dispatchEvent(new CustomEvent("ping", new { detail = 42, cancelable = true }));
Gate.Check("CustomEvent detail + preventDefault", Equals(detail, 42) && !notCancelled, $"detail {detail}, dispatch returned {notCancelled}");

// ── timers on the DOM clock ──
var tl = new List<string>();
setTimeout(() => tl.Add("t50"), 50);
setTimeout(() => tl.Add("t0"));
int iv = 0; int ivId = 0; ivId = setInterval(() => { if (++iv == 3) clearInterval(ivId); }, 20);
requestAnimationFrame(ts => tl.Add("raf"));
int cancelled = setTimeout(() => tl.Add("never"), 10); clearTimeout(cancelled);
Tick(8);
Gate.Check("setTimeout / setInterval / rAF / clearTimeout", tl.Contains("t0") && tl.Contains("t50") && tl.Contains("raf") && !tl.Contains("never") && iv == 3 && tl.IndexOf("t0") < tl.IndexOf("t50"),
           $"{string.Join(",", tl)}; interval ran {iv}×");

// ── localStorage ──
localStorage.setItem("dom-gate", "v1");
Gate.Check("localStorage", localStorage.getItem("dom-gate") == "v1" && localStorage.getItem("missing") == null, $"getItem → {localStorage.getItem("dom-gate")}");
localStorage.removeItem("dom-gate");

// ── canvas ↔ img ──
var cv = new Canvas2D(8, 4); cv.fillStyle = "#ff0000"; cv.fillRect(0, 0, 8, 4);
var url = cv.toDataURL();
var img = (HTMLImageElement)document.createElement("img"); img.src = url;
bool loaded = false; img.addEventListener("load", () => loaded = true);
cv.fillStyle = "#00ff00"; cv.fillRect(0, 0, 8, 4);
var back = new Canvas2D(8, 4); back.drawImage(img, 0, 0);
var px = back.getImageData(1, 1, 1, 1).data;
Tick();
Gate.Check("toDataURL snapshot → img → drawImage", img.naturalWidth == 8 && img.naturalHeight == 4 && loaded && px[0] == 255 && px[1] == 0 && url == cv.toDataURL() == false,
           $"natural {img.naturalWidth}x{img.naturalHeight}, load {loaded}, drawn pixel {px[0]},{px[1]},{px[2]}");
{
    // an icon cache: one canvas redrawn per icon, each toDataURL string kept and shown later (Darker Below / Nova Roma item
    // icons) — an older snapshot stays resolvable while its URL string lives, also across garbage collections
    var ic = new Canvas2D(4, 4);
    var urls = new List<string>();
    for (int i = 0; i < 40; i++) { ic.fillStyle = $"rgb({i * 6}, 10, 20)"; ic.fillRect(0, 0, 4, 4); urls.Add(ic.toDataURL()); }
    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
    var first = (HTMLImageElement)document.createElement("img"); first.src = urls[0];
    var mid = (HTMLImageElement)document.createElement("img"); mid.src = urls[20];
    var probe = new Canvas2D(4, 4); probe.drawImage(mid, 0, 0);
    var mp = probe.getImageData(1, 1, 1, 1).data;
    Gate.Check("toDataURL: older snapshots of a redrawn canvas live while their URL strings do", first.naturalWidth == 4 && mid.naturalWidth == 4 && mp[0] == 120,
               $"first {first.naturalWidth}x{first.naturalHeight}, #20 {mid.naturalWidth}x{mid.naturalHeight} red {mp[0]}");
    GC.KeepAlive(urls);
}

// ── synthesized input: hover, click, focus, typing, range, checkbox, wheel, Tab ──
root.innerHTML = "";
sheet.textContent += """
    .ui { position: absolute; left: 0; top: 0; width: 400px; height: 300px; pointer-events: none }
    .ui > * { pointer-events: auto }
    #btn { position: absolute; left: 20px; top: 20px; width: 100px; height: 30px }
    #btn:hover { background: rgb(1, 2, 3) }
    #txt { position: absolute; left: 20px; top: 70px; width: 160px; font: 14px Georgia }
    #rng { position: absolute; left: 20px; top: 110px; width: 200px }
    #chk { position: absolute; left: 20px; top: 140px }
    #scr { position: absolute; left: 240px; top: 20px; width: 120px; height: 100px; overflow: auto }
    #scr > div { height: 40px }
    """;
root.innerHTML = "<div class=\"ui\"><button id=\"btn\">OK</button><input id=\"txt\"><input id=\"rng\" type=\"range\" min=\"0\" max=\"10\" step=\"1\" value=\"2\"><input id=\"chk\" type=\"checkbox\">" +
                 "<div id=\"scr\"><div>1</div><div>2</div><div>3</div><div>4</div><div>5</div></div></div>";
var btn = document.getElementById("btn")!; var txt = (HTMLInputElement)document.getElementById("txt")!;
var rng = (HTMLInputElement)document.getElementById("rng")!; var chk = (HTMLInputElement)document.getElementById("chk")!;
var scr = document.getElementById("scr")!;
var seen = new List<string>();
foreach (var ty in new[] { "pointerdown", "mousedown", "pointerup", "mouseup", "click", "mouseenter" }) btn.addEventListener(ty, (Event e) => seen.Add(e.type));
string inputs = "";
txt.addEventListener("input", () => inputs += "i");
SimulatedInput.mouseMove(600, 500); Tick(2);
Gate.Check("pointer over nothing", !DOM.wantsPointer && document.elementFromPoint(600, 500) is HTMLHtmlElement, $"wantsPointer {DOM.wantsPointer}, hit <{document.elementFromPoint(600, 500)?.localName}>");
SimulatedInput.mouseMove(50, 30); Tick(2);
Gate.Check(":hover + wantsPointer", btn.matches(":hover") && getComputedStyle(btn).backgroundColor == "rgb(1, 2, 3)" && DOM.wantsPointer, $"bg {getComputedStyle(btn).backgroundColor}");
SimulatedInput.click(btn); Tick();
Gate.Check("click sequence", string.Join(",", seen) == "mouseenter,pointerdown,mousedown,pointerup,mouseup,click" && document.activeElement == btn, string.Join(",", seen));
SimulatedInput.click(txt); Tick();
SimulatedInput.type("Héllo"); SimulatedInput.press(Key.Backspace); SimulatedInput.press(Key.Left); SimulatedInput.type("X"); Tick();
Gate.Check("focus + typing + editing keys", txt.value == "HélXl" && inputs.Length == 7 && DOM.wantsKeyboard && txt.selectionStart == 4,
           $"value '{txt.value}', {inputs.Length} input events, caret {txt.selectionStart}, wantsKeyboard {DOM.wantsKeyboard}");
var rr = rng.getBoundingClientRect();
SimulatedInput.click(rr.x + rr.width * 0.8, rr.y + rr.height / 2); Tick();
SimulatedInput.press(Key.Right); Tick();
Gate.Check("range: click + arrow", rng.value == "9", $"value {rng.value}");
string chkEv = ""; chk.addEventListener("change", () => chkEv += "c");
SimulatedInput.click(chk); Tick();
Gate.Check("checkbox click → checked + change", chk.@checked && chkEv == "c", $"checked {chk.@checked}, change ×{chkEv.Length}");
var sr = scr.getBoundingClientRect();
SimulatedInput.mouseMove(sr.x + 20, sr.y + 20); SimulatedInput.wheel(0.5); Tick();
Gate.Check("wheel scrolls the scroller", scr.scrollTop == 50 && scr.scrollHeight == 200, $"scrollTop {scr.scrollTop}, scrollHeight {scr.scrollHeight}");
SimulatedInput.click(btn); Tick(); SimulatedInput.press(Key.Tab); Tick();
Gate.Check("Tab moves focus", document.activeElement == txt, $"active <{document.activeElement?.localName} id={document.activeElement?.id}>");

// ── geometry of hidden subtrees, SVG content, drag sources ──
root.innerHTML = "<div id=\"hw\"><div id=\"hc\" style=\"width:70px;height:20px\"></div></div>" +
                 "<svg id=\"sv\" style=\"position:absolute;left:20px;top:30px\" width=\"220\" height=\"340\" viewBox=\"0 0 110 170\"><g transform=\"translate(5 5)\">" +
                 "<path id=\"sp\" d=\"M10 20 V60 H80 V100\" stroke=\"#000\" stroke-width=\"2\" fill=\"none\"/><circle id=\"sc\" cx=\"50\" cy=\"50\" r=\"10\"/></g></svg>" +
                 "<div id=\"dg\" draggable=\"true\" style=\"position:absolute;left:300px;top:300px;width:80px;height:40px\"><img id=\"di\" draggable=\"false\" style=\"width:20px;height:20px\"></div>";
var hc = (HTMLElement)document.getElementById("hc")!;
double before = hc.getBoundingClientRect().width;
((HTMLElement)document.getElementById("hw")!).style.display = "none";
var hr = hc.getBoundingClientRect();
Gate.Check("ancestor display:none → no geometry", before == 70 && hr.width == 0 && hr.height == 0 && hc.offsetWidth == 0 && hc.getClientRects().Count == 0,
    $"before {before}, after {hr.width}×{hr.height}, offsetWidth {hc.offsetWidth}");
var spr = document.getElementById("sp")!.getBoundingClientRect(); var scr2 = document.getElementById("sc")!.getBoundingClientRect();
var bb = ((SVGElement)document.getElementById("sp")!).getBBox();
Gate.Check("SVG getBoundingClientRect / getBBox", spr.x == 50 && spr.y == 80 && spr.width == 140 && spr.height == 160 && scr2.x == 110 && scr2.width == 40 && bb.x == 10 && bb.width == 70,
    $"path {spr.x},{spr.y} {spr.width}×{spr.height}, circle {scr2.x} w {scr2.width}, bbox {bb.x},{bb.y} {bb.width}×{bb.height} (Chrome: 50,80 140×160 · 110 w 40 · 10,20 70×80)");
string dragFrom = "";
document.getElementById("dg")!.addEventListener("dragstart", (Event e) => dragFrom = ((Element)e.target!).id);
var dir = document.getElementById("di")!.getBoundingClientRect();
SimulatedInput.mouseMove(dir.x + 5, dir.y + 5); Tick(); SimulatedInput.mouseDown(); Tick();
for (int k = 1; k <= 6; k++) { SimulatedInput.mouseMove(dir.x + 5 + 4 * k, dir.y + 5); Tick(); }
SimulatedInput.mouseUp(); Tick();
Gate.Check("drag starts at the draggable ancestor of a draggable=false child", dragFrom == "dg", $"dragstart target '{dragFrom}'");

DOM.OverrideViewport = null; DOM.OverrideDpr = null;

// ═════════════════════════════════════════════════════════════════════════════ part 2
Gate.Blank();
Console.WriteLine("part 2: parity with Chrome (rects + pixels)");
string tmp = Path.Combine(Path.GetTempPath(), "bdv_dom_gate");
Directory.CreateDirectory(tmp);
string B(string f) => Path.Combine(Gate.Root, "tools/baselines/dom", f);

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

// gaps: nested fixed, anonymous flex items, flex shrink / auto min, select sizes, SVG geometry · glyphs: Chrome's macOS font
// fallback (+ line height of fallback fonts) · paint2: Delvehold's paint effects under a fractional UI scale (clip-path
// shields, disabled buttons, pixelated images, rotated partial borders) · select: themed <select> sizes and chevron
foreach (var (page, size, meanMax) in new[] { ("layout1", "700x560", 0.9), ("svgbg", "400x420", 0.5), ("effects", "620x330", 0.3), ("sysui", "640x200", 1.0),
             ("gaps", "1000x700", 0.3), ("glyphs", "800x200", 1.0), ("paint2", "500x300", 0.3), ("select", "400x260", 0.6),
             // webcss (baseline: probe_scrollbars.mjs, scrollbars visible): SVG stroke-* / pathLength / transform-box through
             // CSS, border-image (SVG / 9-slice PNG fill + round + repeat / gradient), rounded images, background-clip: text,
             // ::-webkit-scrollbar gutters + pieces
             ("webcss", "720x460", 0.8),
             // gradstops: hard colour stops (two stops at one position — stripes, ticks, Nova Roma's segmented health bar with
             // calc + var() positions in 10 % tiles), linear / repeating / radial / conic (a stop range collapsed to one point
             // painted the later colour everywhere)
             ("gradstops", "600x190", 0.1),
             // gridspan: an item spanning a flexible track (`auto 1fr auto`, a full-width bottom row) sizes only the fr track —
             // definite, minmax, max-content and overflowing grids (Darker Below's paper doll had 154 px slot columns, not 65)
             ("gridspan", "620x660", 0.1) })
{
    string png = Path.Combine(tmp, page + ".png");
    var run = Gate.RunSketch("sketches/dom_page.cs", "--page", $"sketches/assets/dom/pages/{page}.html", "--shot", png, "--size", size, "--offscreen", "--dpr", "1", "--nostats", "--rects");
    var mine = Regex.Matches(run, @"RECT (\S+) ([-\d.]+) ([-\d.]+) ([-\d.]+) ([-\d.]+)").ToDictionary(m => m.Groups[1].Value, m => Enumerable.Range(2, 4).Select(i => double.Parse(m.Groups[i].Value)).ToArray());
    double worst = 0; int n = 0, missing = 0; string worstId = "";
    foreach (var line in File.ReadAllLines(B(page + ".rects")))
    {
        var p = line.Split(' ');
        if (!mine.TryGetValue(p[1], out var v)) { missing++; continue; }
        n++;
        for (int i = 0; i < 4; i++) { double d = Math.Abs(v[i] - double.Parse(p[2 + i])); if (d > worst) { worst = d; worstId = p[1]; } }
    }
    Gate.Check($"{page}: getBoundingClientRect", missing == 0 && n > 0 && worst <= (page is "sysui" or "glyphs" ? 0.25 : 0.1), $"{n} elements, worst |Δ| {worst:0.###} px ({worstId})");
    var (mean, over) = Diff(GateImage.Load(png), GateImage.Load(B(page + ".png")));
    Gate.Check($"{page}: pixels vs Chrome", mean <= meanMax, $"mean |Δ| {mean:0.###} (≤ {meanMax}), {over} px > 24");
}

foreach (var (scene, meanMax) in new[] { ("menu", 0.9), ("confirm", 1.2) })
{
    string png = Path.Combine(tmp, "delvehold_" + scene + ".png");
    var run = Gate.RunSketch("sketches/dom_delvehold.cs", "--shot", png, "--size", "1600x900", "--offscreen", "--dpr", "1", "--nostats", "--check", "--scene", scene);
    int els = Gate.Int(run, @"elements: C# (\d+)"), chromeEls = Gate.Int(run, @"Chrome (\d+)"), off = Gate.Int(run, @"(\d+) elements off by");
    Gate.Check($"Delvehold {scene}: rects of every element", els == chromeEls && off == 0, $"{els}/{chromeEls} elements, {off} off by > 0.5 px");
    var (mean, over) = Diff(GateImage.Load(png), GateImage.Load(B($"delvehold_{scene}.png")));
    Gate.Check($"Delvehold {scene}: pixels vs Chrome", mean <= meanMax, $"mean |Δ| {mean:0.###} (≤ {meanMax}), {over} px > 24");
}
{
    var run = Gate.RunSketch("sketches/dom_delvehold.cs", "--shot", Path.Combine(tmp, "interact.png"), "--frames", "14", "--size", "1600x900", "--offscreen", "--dpr", "1", "--nostats", "--interact");
    Gate.Check("Delvehold menu: hover / click / keys", Gate.Has(run, ":hover=True background-color=rgb(52, 50, 58)") && Gate.Has(run, "menu open: False") && Gate.Has(run, "keydown Escape Escape")
                                                     && Gate.Has(run, "doc-capture click dh-btn") && !Gate.Has(run, "doc-bubble click"),
               Gate.Text(run, @"click Resume → (.*)") ?? "no click line");
}

// ═════════════════════════════════════════════════════════════════════════════ part 3
Gate.Blank();
Console.WriteLine("part 3: incremental updates (retained display list) and per-frame cost");
string RunRelease(string sketch, params string[] args)
{
    var psi = new System.Diagnostics.ProcessStartInfo("dotnet") { WorkingDirectory = Gate.Root, RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (var a in new[] { "run", "-c", "Release", sketch, "--" }.Concat(args)) psi.ArgumentList.Add(a);
    using var p = System.Diagnostics.Process.Start(psi)!;
    var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
    p.WaitForExit(600_000);
    return o.Result + e.Result;
}
// [perf-dom] dom_damage: every kind of incremental change (CSS animations, layers, backdrop / blend / clip, a canvas, a caret,
// a z-order swap, an inline SVG re-rastered in part) under the retained root raster + damage rects, at two moments, dpr 2
foreach (var (sketch, extra, name, frames, dpr) in new[] { ("sketches/dom_perf.cs", Array.Empty<string>(), "2.4k elements, 40 changes / frame", "120", "1"),
                                              ("sketches/dom_delvehold.cs", new[] { "--live" }, "Delvehold HUD, live clock", "120", "1"),
                                              ("sketches/dom_damage.cs", Array.Empty<string>(), "damage rects: every kind of change, frame 97", "97", "2"),
                                              ("sketches/dom_damage.cs", Array.Empty<string>(), "damage rects: every kind of change, frame 211", "211", "2"),
                                              ("sketches/dom_damage.cs", Array.Empty<string>(), "damage rects: overlays still again (no cut), frame 300", "300", "2"),
                                              // [lx-damage] modal dims appearing / changing after the first paint
                                              ("sketches/dom_late_dim.cs", Array.Empty<string>(), "late dim: window backdrop added, frame 30", "30", "2"),
                                              ("sketches/dom_late_dim.cs", Array.Empty<string>(), "late dim: full-screen backdrop over the page, frame 43", "43", "2"),
                                              ("sketches/dom_late_dim.cs", Array.Empty<string>(), "late dim: transparent layer restyled to rgba(.5), frame 70", "70", "2"),
                                              ("sketches/dom_late_dim.cs", Array.Empty<string>(), "late dim: 3000 px spread shadow, frame 110", "110", "2"),
                                              ("sketches/dom_late_dim.cs", Array.Empty<string>(), "late dim: backdrop-filter dim + one fading in, frame 150", "150", "2"),
                                              // [scroll] composited scrolling: a page scrolled by script every frame (sticky header / panel,
                                              // animating badges, layers, a nested scroller, styled scrollbars), content changed mid-scroll
                                              ("sketches/dom_scroll.cs", Array.Empty<string>(), "scroll: mid-scroll, sticky stuck, frame 37", "37", "2"),
                                              ("sketches/dom_scroll.cs", Array.Empty<string>(), "scroll: content changed + row added mid-scroll, frame 75", "75", "2"),
                                              ("sketches/dom_scroll.cs", Array.Empty<string>(), "scroll: window resized / moved, scrollTo, frame 145", "145", "2"),
                                              ("sketches/dom_thumb.cs", Array.Empty<string>(), "scroll: the bar of a list that jumped once, opaque page", "40", "1") })
{
    string inc = Path.Combine(tmp, "inc.png"), full = Path.Combine(tmp, "full.png");
    var common = new[] { "--frames", frames, "--fixed-dt", "0.016667", "--size", "1600x900", "--offscreen", "--dpr", dpr, "--nostats" }.Concat(extra).ToArray();
    string incOut = RunRelease(sketch, new[] { "--shot", inc }.Concat(common).ToArray());
    Environment.SetEnvironmentVariable("BDV_DOM_FULLPAINT", "1");
    string fullOut = RunRelease(sketch, new[] { "--shot", full }.Concat(common).ToArray());
    Environment.SetEnvironmentVariable("BDV_DOM_FULLPAINT", null);
    var (mean, over) = Diff(GateImage.Load(inc), GateImage.Load(full), 0);
    string kept = "";
    if (mean != 0 || over != 0)
    {
        // rare and load-dependent (seen twice in full check_backends runs on WebGPU, never alone): keep the evidence
        string keepDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library/Caches/BdvEngine/gate-failures",
                                  $"check_dom-{Gate.Backend}-{DateTime.Now:yyyyMMdd-HHmmss}-{Path.GetFileNameWithoutExtension(sketch)}");
        Directory.CreateDirectory(keepDir);
        File.Copy(inc, Path.Combine(keepDir, "incremental.png"), true);
        File.Copy(full, Path.Combine(keepDir, "fullpaint.png"), true);
        File.WriteAllText(Path.Combine(keepDir, "incremental.log"), incOut);
        File.WriteAllText(Path.Combine(keepDir, "fullpaint.log"), fullOut);
        kept = $"; kept in {keepDir}";
    }
    Gate.Check($"incremental = full repaint ({name})", mean == 0 && over == 0, $"mean |Δ| {mean:0.####}, {over} px differ after 120 frames of changes{kept}");
    if (sketch.EndsWith("dom_scroll.cs"))
    {
        // [scroll] the composited path against painting in place (BDV_DOM_NOSCROLLCOMP=1): the same geometry, clips and
        // order; tiles are RGBA8 rasters composited over the page, so translucent pixels may round differently (≤ 2 levels)
        string nc = Path.Combine(tmp, "nocomp.png");
        Environment.SetEnvironmentVariable("BDV_DOM_NOSCROLLCOMP", "1");
        RunRelease(sketch, new[] { "--shot", nc }.Concat(common).ToArray());
        Environment.SetEnvironmentVariable("BDV_DOM_NOSCROLLCOMP", null);
        var (m2, o2) = Diff(GateImage.Load(inc), GateImage.Load(nc), 2);
        Gate.Check($"composited scroll = painted in place ({name[8..]})", o2 == 0 && m2 < 0.05, $"mean |Δ| {m2:0.####} (< 0.05), {o2} px differ by > 2 levels");
    }
}
{
    // On the fanless Air the median of the same build ranges from ~1.4 ms (cool) to ~2.8 ms (throttled late in a long
    // suite), so the gate checks what a regression would move but heat barely does: the fast frames (p10 < 1 ms) plus a
    // coarse median (< 3 ms), best of up to 3 runs. A broken incremental repaint costs far more than either bound.
    float med = float.MaxValue, p10 = float.MaxValue; int els = 0, tries = 0;
    while (tries < 3 && !(p10 < 1.0f && med < 3.0f))
    {
        tries++;
        var run = RunRelease("sketches/dom_perf.cs", "--shot", Path.Combine(tmp, "perf.png"), "--frames", "295", "--size", "1600x900", "--offscreen", "--dpr", "1", "--nostats");
        float m = Gate.Float(run, @"median ([\d.]+)"), q = Gate.Float(run, @"p10 ([\d.]+)");
        if (q < p10 || (q == p10 && m < med)) { med = m; p10 = q; els = Gate.Int(run, @"elements: (\d+)"); }
    }
    Gate.Check("per-frame cost (Release)", p10 < 1.0f && med < 3.0f, $"{els} elements, 40 text / var changes a frame: p10 {p10:0.###} ms (< 1), median {med:0.###} ms (< 3) for style + layout + paint + GPU submit; best of {tries}");
    var hud = RunRelease("sketches/dom_delvehold.cs", "--shot", Path.Combine(tmp, "hud.png"), "--frames", "305", "--size", "1600x900", "--offscreen", "--dpr", "1", "--nostats", "--live");
    float hmed = Gate.Float(hud, @"median ([\d.]+)");
    Gate.Check("Delvehold live HUD cost (Release)", hmed < 1.0, $"median {hmed:0.###} ms a frame");
}

return Gate.Report("DOM PASS — web API, events, input, layout + paint parity with Chrome", "DOM FAIL");
