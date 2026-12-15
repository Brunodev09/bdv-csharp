#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
#:property JsonSerializerIsReflectionEnabledByDefault=true
// Web platform APIs of BdvEngine.Dom that TS games call (tsnet), against Chrome.
//
//   dotnet run tools/check_webapi.cs        (headless, ~10 s)
//
// The reference is tools/baselines/webapi/chrome.json, recorded by `node tools/baselines/webapi/chrome_ref.mjs` from
// scenarios.js / waapi.js in a real Chrome page. Every scenario below is the same JS written line for line in C# (the way
// tsnet compiles it: JsPromise async functions, the engine's event loop), and its log must equal Chrome's line for line.
//   1. IndexedDB: Netherreign / Nova Roma save code, event + microtask order, errors / abort / rollback, key generators and
//      key paths, key order, cursors, indexes, version changes (versionchange / blocked / aborted upgrade / delete),
//      structured clone (Date, Map, Set, typed arrays, shared refs, cycles, -0 / NaN …), persistence (reopen from disk).
//   2. URL (parse + resolve + setters + live searchParams), URLSearchParams, atob / btoa, TextEncoder / TextDecoder,
//      structuredClone.
//   3. Web Animations (Element.animate): computed values sampled at fixed currentTime against Chrome's getComputedStyle,
//      play state / events / finished / fill / composite order, the Darker Below HUD keyframe sets.
//   4. Engine-only: ResizeObserver, pointer lock, location.search from the command line, IndexedDB files on disk, cost.
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using BdvEngine.Dom;
using BdvEngine.Js;
using BdvEngine.Three;
using GateKit;
using Event = BdvEngine.Three.Event;
using JsObject = BdvEngine.Js.JsObject;
using JsPromise = BdvEngine.Js.JsPromise;
using Path = System.IO.Path;
using Uint8ClampedArray = BdvEngine.Three.Uint8ClampedArray;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Gate.TimeoutSeconds = 300;
var refPath = Path.Combine(Gate.Root, "tools/baselines/webapi/chrome.json");
var chrome = JsonSerializer.Deserialize<Dictionary<string, List<string>>>(File.ReadAllText(refPath))!;
string idbDir = Path.Combine(Path.GetTempPath(), "bdv_webapi_idb_" + Environment.ProcessId);
if (Directory.Exists(idbDir)) Directory.Delete(idbDir, true);
IDBFactory.directory = idbDir;
DOM.OverrideViewport = (800, 600);
DOM.OverrideDpr = 1;

void Compare(string key, List<string> got)
{
    if (!chrome.TryGetValue(key, out var want)) { Gate.Check(key, false, "no Chrome reference (run chrome_ref.mjs)"); return; }
    int n = Math.Max(want.Count, got.Count), bad = 0;
    var detail = new List<string>();
    for (int i = 0; i < n; i++)
    {
        string? w = i < want.Count ? want[i] : null, g = i < got.Count ? got[i] : null;
        if (w == g) continue;
        bad++;
        if (detail.Count < 6) detail.Add($"\n      line {i}: chrome {(w == null ? "<none>" : "'" + w + "'")}\n              engine {(g == null ? "<none>" : "'" + g + "'")}");
    }
    Gate.Check($"{key} ({want.Count} lines)", bad == 0, bad == 0 ? "identical to Chrome" : $"{bad} lines differ" + string.Concat(detail));
}

/// <summary>Run an async scenario to completion on the event loop (tasks, microtasks, virtual-time timers).</summary>
List<string> RunAsync(Func<List<string>, JsPromise<object?>> scenario)
{
    var L = new List<string>();
    JsPromise<object?> p;
    try { p = scenario(L); }
    catch (Exception e) { L.Add("THREW " + Name(e) + ": " + Msg(e)); return L; }
    for (int i = 0; i < 1000 && p.IsPending; i++) { JsEventLoop.Run(); DOM.Tick(1 / 60.0); }
    if (p.IsPending) L.Add("PENDING (never settled)");
    else p.then<object?>((Action<object?>)(_ => { }), (Action<object?>)(r => L.Add("THREW " + Name(r) + ": " + Msg(r))));
    JsEventLoop.Run();
    return L;
}
static string Name(object? e) => e switch { JsError je => je.name, Exception ex => ex.GetType().Name, _ => Js.ToStr(e) };
static string Msg(object? e) => e switch { JsError je => je.message, Exception ex => ex.Message, _ => "" };

// ═════════════════════════════════════════════════════════════════════════════════════════════════
Gate.Info("1. IndexedDB vs Chrome (scenarios.js)");
var idb = DOM.indexedDB;
var sw = Stopwatch.StartNew();
Compare("idb.basic", RunAsync(W.Basic));
Compare("idb.order", RunAsync(W.Order));
Compare("idb.errors", RunAsync(W.Errors));
Compare("idb.keys", RunAsync(W.Keys));
Compare("idb.cursors", RunAsync(W.Cursors));
Compare("idb.indexes", RunAsync(W.Indexes));
Compare("idb.versions", RunAsync(W.Versions));
Compare("idb.clone", RunAsync(W.Clone));
Compare("idb.persist", RunAsync(W.Persist));
Gate.Info($"  (IndexedDB scenarios {sw.ElapsedMilliseconds} ms)");
{
    // on disk: one folder per database, meta.json + record files; nothing left behind by deleted records
    var dirs = Directory.GetDirectories(idbDir).Select(Path.GetFileName).ToList();
    var persistDir = Directory.GetDirectories(idbDir).FirstOrDefault(d => Path.GetFileName(d)!.StartsWith("t-persist-"));
    int files = persistDir == null ? 0 : Directory.GetFiles(persistDir, "r*.json").Length;
    Gate.Check("databases on disk (meta.json + a file per record)", persistDir != null && File.Exists(Path.Combine(persistDir, "meta.json")) && files == 3,
               $"{dirs.Count} folders in {idbDir}; t-persist has {files} record files (expect 3)");
    var curDir = Directory.GetDirectories(idbDir).FirstOrDefault(d => Path.GetFileName(d)!.StartsWith("t-cur-"));
    int curFiles = curDir == null ? -1 : Directory.GetFiles(curDir, "r*.json").Length;
    Gate.Check("deleted / overwritten records leave no files", curFiles == 0, $"t-cur (cleared) has {curFiles} record files");
}
{
    // a typed C# object (what tsnet generates: fields + IJsObject) and an anonymous object round-trip as plain objects
    var L = RunAsync(async L =>
    {
        var db = await W.Open("t-csharp", 1, (d, t, e) => d.createObjectStore("s"));
        var tx = db.transaction("s", "readwrite");
        tx.objectStore("s").put(new W.SaveMeta { slot = "auto", day = 12, archetype = "lich", time = 3.5, tags = JsArray<string>.Of("a", "b") }, "m");
        tx.objectStore("s").put(new { x = 1, y = "two", inner = new { z = true } }, "anon");
        await W.Done(tx);
        var m = await W.Req(db.transaction("s").objectStore("s").get("m"));
        L.Add(W.Desc(m) + " " + (m is JsObject ? "plain" : m?.GetType().Name));
        L.Add(W.Desc(await W.Req(db.transaction("s").objectStore("s").get("anon"))));
        db.close();
        return null;
    });
    Gate.Check("C# objects clone as plain objects", L.Count == 2 && L[0] == "{slot:\"auto\",day:12,archetype:\"lich\",time:3.5,tags:[\"a\",\"b\"]} plain" && L[1] == "{x:1,y:\"two\",inner:{z:true}}", string.Join(" | ", L));
}
{
    // cost: a Netherreign-sized save (64k-cell tiles ×11 + 2k entities) written and read back
    var tiles = new JsObject();
    for (int k = 0; k < 11; k++) { var a = new JsArray<object?>(65536); for (int i = 0; i < 65536; i++) a.push((double)(i * 7 % 13)); tiles.set("t" + k, a); }
    var chars = new JsArray<object?>();
    for (int i = 0; i < 2000; i++) chars.push(JsObject.Of("id", (double)i, "name", "imp " + i, "hp", 10.5, "pos", JsArray<object?>.Of((double)i, 2.0), "inv", JsArray<object?>.Of("a", "b")));
    var save = JsObject.Of("version", 1.0, "tiles", tiles, "chars", chars);
    long wMs = 0, rMs = 0; string got = "";
    var L = RunAsync(async L =>
    {
        var db = await W.Open("t-big", 1, (d, t, e) => d.createObjectStore("saves"));
        var t0 = Stopwatch.StartNew();
        var tx = db.transaction("saves", "readwrite");
        tx.objectStore("saves").put(save, "slot1");
        await W.Done(tx);
        wMs = t0.ElapsedMilliseconds; t0.Restart();
        IDBFactory.resetForTests();
        var db2 = await W.Open("t-big", null, null);
        var v = (JsObject)(await W.Req(db2.transaction("saves").objectStore("saves").get("slot1")))!;
        rMs = t0.ElapsedMilliseconds;
        got = $"{((IJsArray)((JsObject)v["tiles"]!)["t10"]!).Count} cells, {((IJsArray)v["chars"]!).Count} chars, chars[1999].name={((JsObject)((JsArray<object?>)v["chars"]!)[1999]!)["name"]}";
        db.close(); db2.close();
        return null;
    });
    Gate.Check("Netherreign-sized save round trip", got == "65536 cells, 2000 chars, chars[1999].name=imp 1999" && wMs < 3000 && rMs < 3000, $"{got}; write+commit {wMs} ms, reopen+read {rMs} ms {string.Join(" ", L)}");
}
Gate.Blank();

// ═════════════════════════════════════════════════════════════════════════════════════════════════
Gate.Info("2. URL / URLSearchParams / base64 / encoding vs Chrome");
{ var L = new List<string>(); try { W.UrlCases(L); } catch (Exception e) { L.Add("THREW " + e); } Compare("urlCases", L); }
{ var L = new List<string>(); try { W.SearchParamsCases(L); } catch (Exception e) { L.Add("THREW " + e); } Compare("searchParamsCases", L); }
{ var L = new List<string>(); try { W.EncodingCases(L); } catch (Exception e) { L.Add("THREW " + e); } Compare("encodingCases", L); }
{
    var q = Location.FromCommandLine(new[] { "--view", "smoke", "--seed", "42", "--noui", "--mods=a,b", "--size", "1600x900" });
    var p = new URLSearchParams(q);
    Gate.Check("location.search from the command line", q == "?view=smoke&seed=42&noui=1&mods=a%2Cb&size=1600x900" && p.get("seed") == "42" && p.get("noui") == "1" && p.get("mods") == "a,b",
               $"{q}");
    var q2 = Location.FromCommandLine(new[] { "--query", "?rand=7&noui=1", "--seed", "1" });
    Gate.Check("--query gives the query string verbatim", q2 == "?rand=7&noui=1", q2);
    var loc = new Location { search = "?a=1" };
    Gate.Check("location.href / search setters", loc.href == "http://localhost/?a=1" && new URLSearchParams(loc.search).get("a") == "1", loc.href);
}
Gate.Blank();

// ═════════════════════════════════════════════════════════════════════════════════════════════════
W.AfterPart2(chrome, Compare);

// ═════════════════════════════════════════════════════════════════════════════════════════════════
Gate.Info("4. ResizeObserver, pointer lock, DOM bits (engine-only)");
void Tick(int n = 1) { for (int i = 0; i < n; i++) DOM.Tick(1 / 60.0); }
{
    DOM.document.body.innerHTML = "<div id=\"ro\" style=\"position:absolute;width:100px;height:40px;padding:5px;border:2px solid red\"></div>";
    var el = (HTMLElement)DOM.document.getElementById("ro")!;
    var log = new List<string>();
    var ro = new ResizeObserver((entries, obs) =>
    {
        foreach (var e in entries) log.Add($"{((Element)e.target).id} {e.contentRect.width}x{e.contentRect.height}@{e.contentRect.x},{e.contentRect.y} bb {e.borderBoxSize[0].inlineSize}x{e.borderBoxSize[0].blockSize}");
    });
    ro.observe(el);
    var ro2 = new ResizeObserver(() => log.Add("border-box"));
    ro2.observe(el, new { box = "border-box" });
    Tick(2);
    el.style.width = "150px"; Tick();
    el.style.padding = "8px"; Tick();   // content box unchanged → only the border-box observer fires
    ro.unobserve(el); el.style.height = "50px"; Tick();
    ro2.disconnect(); el.style.height = "60px"; Tick();
    Gate.Check("ResizeObserver: initial + size changes, content vs border box, unobserve / disconnect",
        string.Join(" | ", log) == "ro 100x40@5,5 bb 114x54 | border-box | ro 150x40@5,5 bb 164x54 | border-box | border-box | border-box",
        string.Join(" | ", log));
}
{
    DOM.document.body.innerHTML = "<div id=\"pl\" style=\"position:absolute;left:0;top:0;width:200px;height:200px\"></div><div id=\"other\" style=\"position:absolute;left:300px;top:0;width:50px;height:50px\"></div>";
    var el = (HTMLElement)DOM.document.getElementById("pl")!;
    var log = new List<string>();
    DOM.document.addEventListener("pointerlockchange", () => log.Add("change " + (DOM.document.pointerLockElement == el ? "locked" : "unlocked")));
    el.addEventListener("mousemove", (MouseEvent e) => log.Add($"move {e.movementX},{e.movementY} client {e.clientX},{e.clientY}"));
    el.addEventListener("mousedown", (MouseEvent e) => log.Add("down " + e.button));
    DOM.window.addEventListener("keydown", (KeyboardEvent e) => log.Add("key " + e.key));
    SimulatedInput.mouseMove(20, 30); Tick();
    var t = el.requestPointerLock();
    Tick();
    bool locked = BdvEngine.InputManager.CursorLocked && DOM.document.pointerLockElement == el && t.IsCompletedSuccessfully;
    SimulatedInput.mouseMove(25, 30); SimulatedInput.mouseMove(25, 22); SimulatedInput.mouseMove(400, 10); Tick();
    SimulatedInput.mouseDown(2); SimulatedInput.mouseUp(2); Tick();
    SimulatedInput.press(BdvEngine.Key.Escape); Tick(2);
    bool released = !BdvEngine.InputManager.CursorLocked && DOM.document.pointerLockElement == null;
    SimulatedInput.press(BdvEngine.Key.A); Tick();
    Gate.Check("pointer lock: requestPointerLock / movementX,Y at the lock element / Escape releases",
        locked && released && string.Join(" | ", log) == "move 20,30 client 20,30 | change locked | move 5,0 client 20,30 | move 0,-8 client 20,30 | move 375,-12 client 20,30 | down 2 | change unlocked | key a",
        $"locked {locked}, released {released}: " + string.Join(" | ", log));
    var detached = DOM.document.createElement("div");
    bool rejected = detached.requestPointerLock().IsFaulted;
    Gate.Check("pointer lock: detached element rejects (WrongDocumentError)", rejected && DOM.document.pointerLockElement == null, $"faulted {rejected}");
}
{
    var tpl = (HTMLTemplateElement)DOM.document.createElement("template");
    tpl.innerHTML = "<div class=\"a\"><b>x</b></div><span>y</span>";
    var first = tpl.content.firstElementChild;
    Gate.Check("<template>: innerHTML parses into .content", tpl.childNodes.Count == 0 && first?.className == "a" && tpl.content.childNodes.Count == 2 && tpl.innerHTML == "<div class=\"a\"><b>x</b></div><span>y</span>",
        $"children {tpl.childNodes.Count}, content {tpl.content.childNodes.Count}, first .{first?.className}");
    var holder = DOM.document.createElement("div");
    holder.innerHTML = "<template id=\"t\"><p>hidden</p></template><i>shown</i>";
    var t2 = (HTMLTemplateElement)holder.querySelector("template")!;
    Gate.Check("<template> in markup keeps its content inert", t2.content.firstElementChild?.textContent == "hidden" && holder.textContent == "shown", $"'{holder.textContent}'");
    var img = new HTMLImageElement(32, 16);
    var img2 = new HTMLImageElement();
    Gate.Check("new Image(w, h)", img.tagName == "IMG" && img.getAttribute("width") == "32" && img.getAttribute("height") == "16" && img2.tagName == "IMG", $"{img.outerHTML}");
    var circle = DOM.document.createElementNS(Element.SVG_NS, "circle");
    var g = DOM.document.createElementNS(Element.SVG_NS, "g");
    var svgDoc = DOM.document.createElement("div");
    svgDoc.innerHTML = "<svg><rect width=\"10\" height=\"4\"/><path d=\"M0 0 L3 4\"/></svg>";
    var rect = svgDoc.querySelector("rect"); var path = svgDoc.querySelector("path");
    Gate.Check("SVG element types (SVGCircleElement, SVGGElement, SVGRectElement, SVGPathElement) + getTotalLength",
        circle is SVGCircleElement && g is SVGGElement && rect is SVGRectElement r && path is SVGPathElement pe && Math.Abs(r.getTotalLength() - 28) < 1e-3 && Math.Abs(pe.getTotalLength() - 5) < 1e-3,
        $"{circle.GetType().Name} {g.GetType().Name} {rect?.GetType().Name} {path?.GetType().Name}");
    var log = new List<string>();
    var btn = DOM.document.createElement("button"); DOM.document.body.appendChild(btn);
    Action<BdvEngine.Three.Event> h = _ => log.Add("capture");
    btn.addEventListener("click", h, new AddEventListenerOptions { capture = true });
    btn.removeEventListener("click", h, new EventListenerOptions { capture = true });
    btn.dispatchEvent(new MouseEvent("click"));
    Gate.Check("EventListenerOptions { capture } removes a capture listener", log.Count == 0, string.Join(",", log));
    var cv = (HTMLCanvasElement)DOM.document.createElement("canvas");
    var ctx = cv.getContext("2d", new CanvasRenderingContext2DSettings { willReadFrequently = true });
    ctx.fillStyle = "#ff0000"; ctx.fillRect(0, 0, 4, 4);
    var px = ctx.getImageData(1, 1, 1, 1).data;
    Gate.Check("getContext('2d', { willReadFrequently }) + getImageData", px[0] == 255 && px[1] == 0, $"{px[0]},{px[1]},{px[2]},{px[3]}");
    DOM.document.body.innerHTML = "<div id=\"cs\" style=\"stroke-dashoffset: 40; stroke-dasharray: 100; stroke-linecap: round\"></div>";
    var csd = DOM.document.getElementById("cs")!;
    var st = ((HTMLElement)csd).style;
    st.strokeDashoffset = "12";
    Gate.Check("style.strokeDashoffset / strokeDasharray / strokeLinecap", st.strokeDashoffset == "12" && st.strokeDasharray == "100" && st.strokeLinecap == "round", $"'{st.strokeDashoffset}' '{st.strokeDasharray}' '{st.strokeLinecap}'");
}
{
    // the event loop: tasks run in order before timers, each followed by a microtask checkpoint
    var log = new List<string>();
    JsTimers.setTimeout(() => log.Add("timeout"), 0);
    JsEventLoop.QueueTask(() => { log.Add("task1"); JsEventLoop.QueueMicrotask(() => log.Add("micro1")); JsEventLoop.QueueTask(() => log.Add("task3")); });
    JsEventLoop.QueueTask(() => log.Add("task2"));
    JsEventLoop.QueueMicrotask(() => log.Add("micro0"));
    JsEventLoop.Run();
    Gate.Check("JsEventLoop tasks: FIFO, microtask checkpoint after each, before timers", string.Join(",", log) == "micro0,task1,micro1,task2,task3,timeout", string.Join(",", log));
}
Gate.Blank();

return Gate.Report("WEBAPI PASS", "WEBAPI FAIL");

static partial class W
{
    // ── JS helpers, as tsnet compiles them ─────────────────────────────────────────────────────

    public static string Desc(object? v) => Desc(v, new HashSet<object>(ReferenceEqualityComparer.Instance));
    static string Desc(object? v, HashSet<object> seen)
    {
        switch (v)
        {
            case null: return "undefined";
            case JsNull: return "null";
            case double d: return d == 0 && double.IsNegative(d) ? "-0" : JsNumber.ToString(d);
            case int i: return i.ToString(CultureInfo.InvariantCulture);
            case string s: return JsJson.stringify(s)!;
            case bool b: return b ? "true" : "false";
            case Delegate: return "function";
        }
        if (!seen.Add(v)) return "<cycle>";
        try
        {
            switch (v)
            {
                case JsDate dt: return "Date(" + JsNumber.ToString(dt.getTime()) + ")";
                case byte[] ab: return "ArrayBuffer(" + string.Join(",", ab) + ")";
                case TypedArray ta: return ta.GetType().Name + "(" + string.Join(",", Enumerable.Range(0, ta.length).Select(i => JsNumber.ToString(ta[i]))) + ")";
                case JsRegExp re: return "/" + re.source + "/" + re.flags;
                case JsError er: return er.name + "(" + er.message + ")";
                case IJsArray a: return "[" + string.Join(",", Enumerable.Range(0, a.Count).Select(i => Desc(a.GetBoxed(i), seen))) + "]";
                case JsMap<object, object?> m: return "Map{" + string.Join(",", m.Select(kv => Desc(kv.Key, seen) + "=>" + Desc(kv.Value, seen))) + "}";
                case JsSet<object> st: return "Set{" + string.Join(",", st.Select(x => Desc(x, seen))) + "}";
                case IJsObject o:
                {
                    var keys = new List<string>(); JsKeys.Own(o, keys);
                    return "{" + string.Join(",", keys.Select(k => { o.__tryGet(k, out var x); return k + ":" + Desc(x, seen); })) + "}";
                }
            }
            return v.ToString() ?? "";
        }
        finally { seen.Remove(v); }
    }

    public static JsPromise<object?> Req(IDBRequest r) => new((res, rej) => { r.onsuccess = () => res(r.result); r.onerror = () => rej(r.error); });
    public static JsPromise<object?> DelDb(string name) => new((res, _) => { var r = DOM.indexedDB.deleteDatabase(name); r.onsuccess = () => res(null); r.onerror = () => res(null); });
    public static JsPromise<IDBDatabase> Open(string name, double? version, Action<IDBDatabase, IDBTransaction, IDBVersionChangeEvent>? upgrade) => new((res, rej) =>
    {
        var r = DOM.indexedDB.open(name, version);
        r.onupgradeneeded = (IDBVersionChangeEvent e) => upgrade?.Invoke(r.result, r.transaction!, e);
        r.onsuccess = () => res(r.result);
        r.onerror = () => rej(r.error);
    });
    public static JsPromise<string> Done(IDBTransaction tx) => new((res, _) => { tx.addEventListener("complete", () => res("complete")); tx.addEventListener("abort", () => res("abort")); });
    static JsArray<object?> A(params object?[] items) => new(items);
    static double N(object? o) => Js.ToNumber(o);

    public sealed class SaveMeta : IJsObject
    {
        public string slot = ""; public double day; public string archetype = ""; public double time; public JsArray<string>? tags;
        string? IJsObject.__className => "SaveMeta";
        void IJsObject.__keys(List<string> into) { into.Add("slot"); into.Add("day"); into.Add("archetype"); into.Add("time"); if (tags != null) into.Add("tags"); }
        bool IJsObject.__tryGet(string key, out object? value)
        {
            value = key switch { "slot" => slot, "day" => day, "archetype" => archetype, "time" => time, "tags" => tags, _ => null };
            return key is "slot" or "day" or "archetype" or "time" or "tags";
        }
        bool IJsObject.__trySet(string key, object? value) => false;
    }

    // ── IndexedDB scenarios (scenarios.js, line for line) ──────────────────────────────────────

    public static async JsPromise<object?> Basic(List<string> L)
    {
        await DelDb("t-basic");
        var db = await new JsPromise<IDBDatabase?>(res =>
        {
            var r = DOM.indexedDB.open("t-basic", 1);
            r.onupgradeneeded = (IDBVersionChangeEvent e) => { L.Add($"upgradeneeded {e.oldVersion}->{e.newVersion} mode={r.transaction!.mode}"); r.result.createObjectStore("saves"); };
            r.onsuccess = () => { L.Add("open success v" + r.result.version + " stores=" + string.Join(",", r.result.objectStoreNames)); res(r.result); };
            r.onerror = () => res(null);
        });
        await new JsPromise<object?>((res, rej) =>
        {
            var tx = db!.transaction("saves", "readwrite");
            tx.objectStore("saves").put(JsObject.Of("version", 1.0, "name", "slot", "tiles", JsObject.Of("t", A(1.0, 2.0, 3.0)), "nested", JsObject.Of("a", JsObject.Of("b", "c")),
                "flag", true, "nul", JsNull.Value, "neg", -0.0, "big", 1e21, "frac", 0.1), "slot1");
            tx.oncomplete = () => { L.Add("put complete"); res(null); };
            tx.onerror = () => rej(tx.error);
        });
        var v = await new JsPromise<object?>(res => { var tx = db!.transaction("saves", "readonly"); var rq = tx.objectStore("saves").get("slot1"); rq.onsuccess = () => res(rq.result ?? JsNull.Value); rq.onerror = () => res(JsNull.Value); });
        L.Add("get " + Desc(v));
        var miss = await new JsPromise<object?>(res => { var tx = db!.transaction("saves"); var rq = tx.objectStore("saves").get("nope"); rq.onsuccess = () => res(rq.result); });
        L.Add("missing " + Desc(miss));
        await new JsPromise<object?>(res => { var tx = db!.transaction("saves", "readwrite"); tx.objectStore("saves").put(JsJson.stringify(JsObject.Of("a", A(1.0, 2.0))), "slot0"); tx.oncomplete = () => res(null); tx.onerror = () => res(null); });
        await new JsPromise<object?>(res => { var tx = db!.transaction("saves", "readwrite"); tx.objectStore("saves").delete("slot1"); tx.oncomplete = () => { L.Add("deleted"); res(null); }; tx.onerror = () => res(null); });
        L.Add("keys " + Desc(await Req(db!.transaction("saves").objectStore("saves").getAllKeys())));
        L.Add("count " + Js.ToStr(await Req(db.transaction("saves").objectStore("saves").count())));
        L.Add("slot0 " + Desc(await Req(db.transaction("saves").objectStore("saves").get("slot0"))));
        db.close();
        return null;
    }

    public static async JsPromise<object?> Order(List<string> L)
    {
        await DelDb("t-order");
        var db = await Open("t-order", 1, (d, t, e) => d.createObjectStore("s"));
        var tx = db.transaction("s", "readwrite");
        var st = tx.objectStore("s");
        var r1 = st.put("a", 1.0); var r2 = st.put("b", 2.0);
        r1.onsuccess = () =>
        {
            L.Add("r1 success " + Js.ToStr(r1.result));
            JsPromise.Resolve<object?>(null).then<object?>((Action<object?>)(_ => { L.Add("r1 micro"); var r3 = st.put("c", 3.0); r3.onsuccess = () => L.Add("r3 success"); }));
        };
        r2.onsuccess = () => L.Add("r2 success");
        tx.oncomplete = () => L.Add("complete");
        JsPromise.Resolve<object?>(null).then<object?>((Action<object?>)(_ => L.Add("sync micro")));
        L.Add("sync end");
        await Done(tx);
        L.Add("after complete");
        var tx2 = db.transaction("s");
        var all = tx2.objectStore("s").getAll();
        all.onsuccess = () => L.Add("getAll " + Desc(all.result));
        await Done(tx2);
        var tx3 = db.transaction("s");
        var g = tx3.objectStore("s").get(1.0);
        L.Add("readyState " + g.readyState);
        try { _ = g.result; L.Add("result readable"); } catch (JsError e) { L.Add("result throws " + e.name); }
        await Req(g);
        L.Add("readyState " + g.readyState + " " + Js.ToStr(g.result));
        var tx4 = db.transaction("s", "readwrite");
        await JsPromise.Resolve<object?>(null);
        try { tx4.objectStore("s").put("x", 9.0); L.Add("put in microtask ok"); } catch (JsError e) { L.Add("put in microtask " + e.name); }
        await Done(tx4);
        try { tx4.objectStore("s"); L.Add("objectStore after finish ok"); } catch (JsError e) { L.Add("objectStore after finish " + e.name); }
        IDBTransaction ta = db.transaction("s", "readwrite"), tb = db.transaction("s", "readonly");
        ta.objectStore("s").put("A", 1.0).onsuccess = () => L.Add("ta put");
        tb.objectStore("s").get(1.0).onsuccess = (Event e) => L.Add("tb get " + Js.ToStr(((IDBRequest)e.target!).result));
        ta.oncomplete = () => L.Add("ta complete");
        tb.oncomplete = () => L.Add("tb complete");
        await Done(tb);
        var tc = db.transaction("s", "readwrite");
        tc.objectStore("s").put("C", 7.0).onsuccess = () => L.Add("tc put");
        tc.commit();
        try { tc.objectStore("s").put("D", 8.0); L.Add("put after commit ok"); } catch (JsError e) { L.Add("put after commit " + e.name); }
        L.Add("tc " + await Done(tc));
        db.close();
        return null;
    }

    public static async JsPromise<object?> Errors(List<string> L)
    {
        await DelDb("t-err");
        var db = await Open("t-err", 1, (d, t, e) => d.createObjectStore("s"));
        await new JsPromise<object?>(res =>
        {
            var tx = db.transaction("s", "readwrite"); var s = tx.objectStore("s");
            s.put("v1", "a");
            s.add("v2", "b").onsuccess = () => L.Add("add b ok");
            var bad = s.add("v3", "a");
            var after = s.put("v4", "c");
            after.onerror = () => L.Add("after error " + after.error!.name);
            bad.onerror = (DomEvent e) => L.Add($"req error {bad.error!.name} phase={e.eventPhase} bubbles={Js.ToStr(e.bubbles)} cancelable={Js.ToStr(e.cancelable)}");
            tx.onerror = (DomEvent e) => L.Add($"tx error fromBad={Js.ToStr(e.target == bad)} tx.error={Js.ToStrNull(tx.error)}");
            db.onerror = (DomEvent e) => L.Add("db error " + ((IDBRequest)e.target!).error!.name);
            tx.onabort = () => { L.Add("abort " + tx.error!.name); res(null); };
            tx.oncomplete = () => { L.Add("complete?!"); res(null); };
        });
        db.onerror = null;
        L.Add("after abort count " + Js.ToStr(await Req(db.transaction("s").objectStore("s").count())));
        await new JsPromise<object?>(res =>
        {
            var tx = db.transaction("s", "readwrite"); var s = tx.objectStore("s");
            s.put("v1", "a");
            var bad = s.add("x", "a");
            bad.onerror = (DomEvent e) => { e.preventDefault(); L.Add("prevented " + bad.error!.name); };
            s.put("v5", "e");
            tx.oncomplete = () => { L.Add("complete"); res(null); };
            tx.onabort = () => { L.Add("abort"); res(null); };
        });
        L.Add("keys " + Desc(await Req(db.transaction("s").objectStore("s").getAllKeys())));
        await new JsPromise<object?>(res =>
        {
            var tx = db.transaction("s", "readwrite");
            var p = tx.objectStore("s").put("zzz", "z");
            p.onerror = () => L.Add("pending put " + p.error!.name);
            tx.abort();
            tx.onabort = () => { L.Add("aborted explicitly error=" + Js.ToStrNull(tx.error)); res(null); };
        });
        L.Add("has z " + Desc(await Req(db.transaction("s").objectStore("s").get("z"))));
        await new JsPromise<object?>(res =>
        {
            var tx = db.transaction("s", "readwrite");
            tx.objectStore("s").put("t", "t").onsuccess = (Action)(() => throw new JsError("boom"));
            tx.onabort = () => { L.Add("handler threw → abort " + tx.error!.name); res(null); };
            tx.oncomplete = () => { L.Add("complete?!"); res(null); };
        });
        void Sync(string label, Action f) { try { f(); L.Add(label + " ok"); } catch (JsError e) { L.Add(label + " " + e.name); } }
        Sync("no key", () => db.transaction("s", "readwrite").objectStore("s").put("x"));
        Sync("unknown store", () => db.transaction("nope"));
        Sync("readonly put", () => db.transaction("s").objectStore("s").put("x", 1.0));
        Sync("function value", () => db.transaction("s", "readwrite").objectStore("s").put((Func<double>)(() => 1), 1.0));
        Sync("NaN key", () => db.transaction("s", "readwrite").objectStore("s").put("x", double.NaN));
        Sync("object key", () => db.transaction("s", "readwrite").objectStore("s").put("x", new JsObject()));
        Sync("bad mode", () => db.transaction("s", "readwritex"));
        Sync("createObjectStore outside upgrade", () => db.createObjectStore("q"));
        Sync("cmp NaN", () => DOM.indexedDB.cmp(double.NaN, 1.0));
        Sync("open version 0", () => DOM.indexedDB.open("t-err", 0));
        db.close();
        Sync("transaction on closed", () => db.transaction("s"));
        return null;
    }

    public static async JsPromise<object?> Keys(List<string> L)
    {
        await DelDb("t-auto");
        var db = await Open("t-auto", 1, (d, t, e) =>
        {
            d.createObjectStore("a", new { keyPath = "id", autoIncrement = true });
            d.createObjectStore("b", new { autoIncrement = true });
            d.createObjectStore("c", new { keyPath = "p.q" });
            d.createObjectStore("d", new { keyPath = new[] { "x", "y" } });
            d.createObjectStore("e");
        });
        var tx = db.transaction(new[] { "a", "b", "c", "d", "e" }, "readwrite");
        IDBObjectStore a = tx.objectStore("a"), b = tx.objectStore("b"), c = tx.objectStore("c"), d = tx.objectStore("d"), e = tx.objectStore("e");
        L.Add($"a keyPath={Desc(a.keyPath ?? JsNull.Value)} auto={Js.ToStr(a.autoIncrement)} d keyPath={Desc(d.keyPath)} b keyPath={Desc(b.keyPath ?? JsNull.Value)}");
        var results = new List<string>();
        void R(string label, IDBRequest rq) => rq.onsuccess = () => results.Add(label + "=" + Desc(rq.result));
        R("a1", a.add(JsObject.Of("name", "x"))); R("a2", a.add(JsObject.Of("id", 10.0, "name", "y"))); R("a3", a.add(JsObject.Of("name", "z"))); R("a4", a.put(JsObject.Of("id", 2.5))); R("a5", a.add(JsObject.Of("name", "w")));
        R("b1", b.add("one")); R("b2", b.add("two", 5.0)); R("b3", b.add("three")); R("b4", b.add("neg", -3.0)); R("b5", b.add("four")); R("b6", b.add("str", "k")); R("b7", b.add("five"));
        R("c1", c.put(JsObject.Of("p", JsObject.Of("q", "k1"), "v", 1.0)));
        R("d1", d.put(JsObject.Of("x", 1.0, "y", "a")));
        try { c.put(JsObject.Of("v", 2.0)); } catch (JsError err) { L.Add("c no key " + err.name); }
        var ks = new object[] { 3.0, "a", new JsDate(5), A(1.0), 1.0, "B", double.NegativeInfinity, A(1.0, "a"), "aa", new Uint8Array(new byte[] { 1, 2 }), A(), "", double.PositiveInfinity, new JsDate(-1), new Uint8Array(new byte[] { 1 }), A(A(2.0)), 0.5 };
        for (int i = 0; i < ks.Length; i++) e.put((double)i, ks[i]);
        await Done(tx);
        L.Add(string.Join(" ", results));
        L.Add("a " + Desc(await Req(db.transaction("a").objectStore("a").getAll())));
        L.Add("b keys " + Desc(await Req(db.transaction("b").objectStore("b").getAllKeys())));
        L.Add("c " + Desc(await Req(db.transaction("c").objectStore("c").getAll())));
        L.Add("d keys " + Desc(await Req(db.transaction("d").objectStore("d").getAllKeys())));
        L.Add("e keys " + Desc(await Req(db.transaction("e").objectStore("e").getAllKeys())));
        L.Add("e values " + Desc(await Req(db.transaction("e").objectStore("e").getAll())));
        var f = DOM.indexedDB;
        L.Add("cmp " + string.Join(",", new[] { f.cmp(1.0, 2.0), f.cmp("a", "a"), f.cmp(A(1.0), A(1.0, 0.0)), f.cmp("a", 1.0), f.cmp(new JsDate(0), "z"), f.cmp(A(), "z") }.Select(x => JsNumber.ToString(x))));
        var kr = IDBKeyRange.bound(1.0, 5.0, true, false);
        L.Add($"range lower={Js.ToStr(kr.lower)} upper={Js.ToStr(kr.upper)} lo={Js.ToStr(kr.lowerOpen)} uo={Js.ToStr(kr.upperOpen)} inc1={Js.ToStr(kr.includes(1.0))} inc5={Js.ToStr(kr.includes(5.0))} inc3={Js.ToStr(kr.includes(3.0))}");
        try { IDBKeyRange.bound(5.0, 1.0); } catch (JsError err) { L.Add("bad range " + err.name); }
        db.close();
        return null;
    }

    public static async JsPromise<object?> Cursors(List<string> L)
    {
        await DelDb("t-cur");
        var db = await Open("t-cur", 1, (d, t, e) => d.createObjectStore("n"));
        {
            var tx = db.transaction("n", "readwrite"); var s = tx.objectStore("n");
            foreach (var k in new[] { 3, 1, 6, 2, 5, 4 }) s.put("v" + k, (double)k);
            await Done(tx);
        }
        JsPromise<object?> Walk(string label, IDBObjectStore store, object? query = null, string dir = "next", Action<IDBCursorWithValue, List<string>>? step = null) => new(res =>
        {
            var outp = new List<string>();
            var rq = store.openCursor(query, dir);
            rq.onsuccess = () =>
            {
                var cur = rq.result;
                if (cur == null) { L.Add(label + " " + string.Join(" ", outp)); res(null); return; }
                outp.Add(Js.ToStr(cur.key) + ":" + Js.ToStr(cur.value));
                if (step != null) step(cur, outp); else cur.@continue();
            };
        });
        IDBObjectStore Ro() => db.transaction("n").objectStore("n");
        await Walk("all", Ro());
        await Walk("prev", Ro(), null, "prev");
        await Walk("bound(2,5,open)", Ro(), IDBKeyRange.bound(2.0, 5.0, true, false));
        await Walk("continue(5)", Ro(), null, "next", (cur, outp) => { if (N(cur.key) == 1) cur.@continue(5.0); else cur.@continue(); });
        await Walk("advance(2)", Ro(), null, "next", (cur, _) => cur.advance(2));
        await Walk("only(4)", Ro(), 4.0);
        {
            var tx = db.transaction("n", "readwrite");
            await Walk("update/delete", tx.objectStore("n"), null, "next", (cur, _) => { if (N(cur.key) == 2) cur.delete(); else if (N(cur.key) % 2 == 1) cur.update(Js.ToStr(cur.value) + "!"); cur.@continue(); });
            await Done(tx);
        }
        await Walk("after", Ro());
        await new JsPromise<object?>(res =>
        {
            var outp = new List<string>(); var rq = Ro().openKeyCursor(IDBKeyRange.upperBound(4.0), "prev");
            rq.onsuccess = () => { var c = rq.result; if (c == null) { L.Add("keyCursor " + string.Join(",", outp) + " value? false"); res(null); return; } outp.Add(Js.ToStr(c.key) + "/" + Js.ToStr(c.primaryKey)); c.@continue(); };
        });
        L.Add("getAll lowerBound(4) " + Desc(await Req(Ro().getAll(IDBKeyRange.lowerBound(4.0)))));
        L.Add("getAll(null,2) " + Desc(await Req(Ro().getAll(null, 2))));
        L.Add("getAllKeys upperBound(3,open) " + Desc(await Req(Ro().getAllKeys(IDBKeyRange.upperBound(3.0, true)))));
        L.Add("count only(3) " + Js.ToStr(await Req(Ro().count(IDBKeyRange.only(3.0)))));
        L.Add("getKey bound " + Js.ToStr(await Req(Ro().getKey(IDBKeyRange.bound(3.5, 9.0)))));
        {
            var tx = db.transaction("n", "readwrite");
            tx.objectStore("n").delete(IDBKeyRange.bound(1.0, 3.0));
            await Done(tx);
        }
        L.Add("after range delete " + Desc(await Req(Ro().getAllKeys())));
        {
            var tx = db.transaction("n", "readwrite");
            tx.objectStore("n").clear();
            await Done(tx);
        }
        L.Add("after clear " + Js.ToStr(await Req(Ro().count())));
        db.close();
        return null;
    }

    public static async JsPromise<object?> Indexes(List<string> L)
    {
        await DelDb("t-idx");
        var db = await Open("t-idx", 1, (d, t, e) =>
        {
            var s = d.createObjectStore("people", new { keyPath = "id" });
            s.createIndex("byAge", "age");
            s.createIndex("byTag", "tags", new { multiEntry = true });
            s.createIndex("byEmail", "email", new { unique = true });
            L.Add("indexNames " + string.Join(",", s.indexNames));
        });
        {
            var tx = db.transaction("people", "readwrite"); var s = tx.objectStore("people");
            s.put(JsObject.Of("id", 1.0, "age", 30.0, "tags", A("a", "b"), "email", "x"));
            s.put(JsObject.Of("id", 2.0, "age", 25.0, "tags", A("b"), "email", "y"));
            s.put(JsObject.Of("id", 3.0, "age", 30.0, "tags", A(), "email", "z"));
            s.put(JsObject.Of("id", 4.0, "tags", A("c", "c"), "email", "w"));
            await Done(tx);
        }
        IDBIndex Ix(string n) => db.transaction("people").objectStore("people").index(n);
        var g30 = (JsArray<object?>)(await Req(Ix("byAge").getAll(30.0)))!;
        L.Add("byAge getAll(30) " + Desc(new JsArray<object?>(g30.Select(p => ((JsObject)p!)["id"]))));
        L.Add("byAge getAllKeys " + Desc(await Req(Ix("byAge").getAllKeys())));
        L.Add("byAge count " + Js.ToStr(await Req(Ix("byAge").count())));
        L.Add("byAge get(25) " + Desc(((JsObject)(await Req(Ix("byAge").get(25.0)))!)["id"]));
        L.Add("byAge getKey(30) " + Js.ToStr(await Req(Ix("byAge").getKey(30.0))));
        L.Add("byTag getAllKeys(b) " + Desc(await Req(Ix("byTag").getAllKeys("b"))));
        L.Add("byTag count " + Js.ToStr(await Req(Ix("byTag").count())));
        await new JsPromise<object?>(res =>
        {
            var outp = new List<string>(); var rq = Ix("byAge").openCursor(null, "nextunique");
            rq.onsuccess = () => { var c = rq.result; if (c == null) { L.Add("nextunique " + string.Join(" ", outp)); res(null); return; } outp.Add(Js.ToStr(c.key) + "/" + Js.ToStr(c.primaryKey) + "/" + Js.ToStr(((JsObject)c.value!)["email"])); c.@continue(); };
        });
        await new JsPromise<object?>(res =>
        {
            var outp = new List<string>(); var rq = Ix("byAge").openCursor(null, "prev");
            rq.onsuccess = () => { var c = rq.result; if (c == null) { L.Add("prev " + string.Join(" ", outp)); res(null); return; } outp.Add(Js.ToStr(c.key) + "/" + Js.ToStr(c.primaryKey)); c.@continue(); };
        });
        await new JsPromise<object?>(res =>
        {
            var tx = db.transaction("people", "readwrite");
            var r = tx.objectStore("people").add(JsObject.Of("id", 5.0, "email", "x"));
            r.onerror = (DomEvent e) => { L.Add("unique " + r.error!.name); e.preventDefault(); };
            tx.oncomplete = () => res(null);
        });
        L.Add("count after " + Js.ToStr(await Req(db.transaction("people").objectStore("people").count())));
        var ixo = Ix("byTag");
        L.Add($"index props name={ixo.name} keyPath={Desc(ixo.keyPath)} multiEntry={Js.ToStr(ixo.multiEntry)} unique={Js.ToStr(ixo.unique)}");
        db.close();
        return null;
    }

    public static async JsPromise<object?> Versions(List<string> L)
    {
        await DelDb("t-vc");
        var db1 = await Open("t-vc", 1, (d, t, e) => d.createObjectStore("s"));
        db1.onversionchange = (IDBVersionChangeEvent e) => { L.Add($"db1 versionchange {e.oldVersion}->{Js.ToStr(e.newVersion)}"); db1.close(); };
        var db2 = await Open("t-vc", 2, (d, tx, e) => { L.Add($"upgrade {e.oldVersion}->{Js.ToStr(e.newVersion)} stores={string.Join(",", d.objectStoreNames)}"); d.createObjectStore("t"); d.deleteObjectStore("s"); });
        L.Add("v" + db2.version + " stores " + string.Join(",", db2.objectStoreNames));
        try { await Open("t-vc", 1, null); L.Add("older ok?!"); } catch (JsError e) { L.Add("older " + e.name); }
        await new JsPromise<object?>(res =>
        {
            var r = DOM.indexedDB.open("t-vc", 3);
            r.onblocked = (IDBVersionChangeEvent e) => { L.Add($"blocked {e.oldVersion}->{Js.ToStr(e.newVersion)}"); db2.close(); };
            r.onupgradeneeded = (IDBVersionChangeEvent e) => L.Add($"upgrade {e.oldVersion}->{Js.ToStr(e.newVersion)}");
            r.onsuccess = () => { L.Add("v3 open"); r.result.close(); res(null); };
            r.onerror = () => { L.Add("v3 error " + r.error!.name); res(null); };
        });
        await new JsPromise<object?>(res =>
        {
            var r = DOM.indexedDB.open("t-vc", 4);
            r.onupgradeneeded = () => { r.result.createObjectStore("u"); r.transaction!.abort(); };
            r.onsuccess = () => { L.Add("v4 success?!"); res(null); };
            r.onerror = () => { L.Add("v4 " + r.error!.name); res(null); };
        });
        var db3 = await Open("t-vc", null, null);
        L.Add("after abort v" + db3.version + " stores " + string.Join(",", db3.objectStoreNames));
        db3.close();
        var del = await new JsPromise<string>(res => { var r = DOM.indexedDB.deleteDatabase("t-vc"); r.onsuccess = (IDBVersionChangeEvent e) => res($"deleted {e.oldVersion}->{Js.ToStrNull(e.newVersion)} result={Js.ToStr(r.result)}"); });
        L.Add(del);
        var db4 = await Open("t-vc", null, (d, tx, e) => L.Add($"fresh upgrade {e.oldVersion}->{Js.ToStr(e.newVersion)}"));
        L.Add("fresh v" + db4.version + " stores=" + db4.objectStoreNames.length);
        db4.close();
        return null;
    }

    public static async JsPromise<object?> Clone(List<string> L)
    {
        await DelDb("t-clone");
        var db = await Open("t-clone", 1, (d, t, e) => d.createObjectStore("v"));
        var shared = JsObject.Of("s", 1.0);
        var cyc = JsObject.Of("name", "c"); cyc.set("self", cyc);
        var err = new JsError("boom") { name = "TypeError" };
        var m = new JsMap<object, object?>(); m.set(1.0, "a"); m.set("k", JsObject.Of("x", 1.0));
        var set = new JsSet<object>(); set.add(1.0); set.add("two"); set.add(3.0);
        var weird = new JsObject(); weird.set("weird key", 1.0); weird.set("2", "two"); weird.set("1", "one"); weird.set("z", 0.0);
        var vals = new object?[] { new JsDate(86400000), m, set, new Float32Array(new float[] { 1.5f, 2.25f }), new Uint8Array(new byte[] { 1, 2, 255 }),
            new Int16Array(new short[] { -1, 300 }), JsObject.Of("a", shared, "b", shared), cyc, A(double.NaN, -0.0, double.PositiveInfinity, double.NegativeInfinity, JsNull.Value), JsObject.Of("u", null, "n", JsNull.Value), "str", 12.5, true,
            new Float64Array(new[] { Math.PI }), new JsRegExp("ab+c", "gi"), err, A(A(1.0, A(2.0, A(3.0)))), weird, "", 0.0, false, JsNull.Value, new byte[] { 7, 8 } };
        {
            var tx = db.transaction("v", "readwrite"); var s = tx.objectStore("v");
            for (int i = 0; i < vals.Length; i++) s.put(vals[i], (double)i);
            var live = JsObject.Of("n", 1.0); s.put(live, "live"); live.set("n", 2.0);
            await Done(tx);
        }
        var got = (JsArray<object?>)(await Req(db.transaction("v").objectStore("v").getAll()))!;
        for (int i = 0; i < got.Count; i++) L.Add(i + " " + Desc(got[i]));
        var sh = (JsObject)(await Req(db.transaction("v").objectStore("v").get(6.0)))!;
        L.Add("shared identity " + Js.ToStr(ReferenceEquals(sh["a"], sh["b"])));
        var c = (JsObject)(await Req(db.transaction("v").objectStore("v").get(7.0)))!;
        L.Add("cycle identity " + Js.ToStr(ReferenceEquals(c["self"], c)));
        L.Add("live " + Desc(await Req(db.transaction("v").objectStore("v").get("live"))));
        object? g1 = await Req(db.transaction("v").objectStore("v").get(6.0)), g2 = await Req(db.transaction("v").objectStore("v").get(6.0));
        L.Add("fresh objects " + Js.ToStr(!ReferenceEquals(g1, g2)));
        db.close();
        return null;
    }

    public static async JsPromise<object?> Persist(List<string> L)
    {
        await DelDb("t-persist");
        var db = await Open("t-persist", 1, (d, t, e) => d.createObjectStore("s", new { autoIncrement = true }));
        {
            var tx = db.transaction("s", "readwrite");
            tx.objectStore("s").add(JsObject.Of("big", new string('x', 1000)));
            tx.objectStore("s").add(JsObject.Of("n", A(1.0, 2.0, 3.0)));
            await Done(tx);
        }
        db.close();
        IDBFactory.resetForTests();   // forget the in-memory state: the reopen reads the files back
        var db2 = await Open("t-persist", null, null);
        var vals = (JsArray<object?>)(await Req(db2.transaction("s").objectStore("s").getAll()))!;
        L.Add("reopened v" + db2.version + " " + Desc(new JsArray<object?>(vals.Select(v => ((JsObject)v!).TryGetValue("n", out var n) ? n : (double)((string)((JsObject)v!)["big"]!).Length))));
        {
            var tx = db2.transaction("s", "readwrite");
            L.Add("next key " + Js.ToStr(await Req(tx.objectStore("s").add("after"))));
            await Done(tx);
        }
        var dbs = await DOM.indexedDB.databases();
        L.Add("databases " + string.Join(",", dbs.Where(d => d.name == "t-persist").Select(d => d.name + "@" + d.version)));
        db2.close();
        return null;
    }

    // ── URL / URLSearchParams / encoding (scenarios.js) ────────────────────────────────────────

    static readonly (string u, string? b)[] Urls =
    {
        ("https://user:pw@Example.COM:443/a/./b/../c?x=1 2#frag ment", null), ("http://example.com:8080/%7Efoo/", null), ("HTTP://example.com/a\\b", null),
        ("../x?y#z", "http://h/a/b/c"), ("//other/p", "https://h/a"), ("?q=1", "http://h/a/b?old#f"), ("#f2", "http://h/a?q"), ("", "http://h/a?q#f"),
        ("http://192.168.0.1:80/", null), ("http://0x7f.1/", null), ("http://[::1]:8080/x", null), ("http://[2001:db8:0:0:1:0:0:1]/", null), ("file:///Users/me/a%20b.txt", null),
        ("./sfxWorker.ts", "file:///src/audio/bank.ts"), ("mailto:someone@example.com", null), ("data:text/plain,hello world", null), ("not a url", null), ("http://", null),
        ("http://exa mple.com/", null), ("https://h/p?a=%zz&b=é", null), ("ws://h:80/", null), ("http://h:99999/", null), ("blob:https://h/uuid", null), ("http://h/a/%2e%2E/b", null),
        ("http://h/?q='x'", null), ("custom://Host/Path?Q#F", null), ("http://h/π?π#π", null),
    };

    public static void UrlCases(List<string> L)
    {
        foreach (var (u, b) in Urls)
        {
            try
            {
                var x = b == null ? new URL(u) : new URL(u, b);
                L.Add($"{u} | {b ?? ""} → {x.href} | {x.protocol} {x.username} {x.password} {x.host} {x.hostname} {x.port} {x.pathname} {x.search} {x.hash} {x.origin}");
            }
            catch (JsError e) { L.Add($"{u} | {b ?? ""} → {e.name}"); }
        }
        var url = new URL("https://h/p?a=1&b=2");
        url.searchParams.append("c", "x y");
        url.searchParams.set("a", "9");
        L.Add("live " + url.href + " " + url.search);
        url.search = "?z=1&z=2";
        L.Add("search set " + url.searchParams.getAll("z").join(",") + " " + url.href);
        url.hash = "h h"; url.pathname = "/new path/x"; url.port = "8443"; url.hostname = "Other.com";
        L.Add("setters " + url.href);
        url.protocol = "http"; L.Add("protocol " + url.href);
        url.href = "http://a.b/c"; L.Add("href set " + url.href + " " + url.searchParams.toString());
        L.Add("canParse " + Js.ToStr(URL.canParse("x:y")) + " " + Js.ToStr(URL.canParse("nope")) + " " + Js.ToStr(URL.canParse("/p", "http://h")) + " parse " + Js.ToStrNull(URL.parse("nope")));
        L.Add("toString " + new URL("http://h/a").toString() + " json " + "{\"u\":\"" + new URL("http://h/a").toJSON() + "\"}");
    }

    public static void SearchParamsCases(List<string> L)
    {
        var p = new URLSearchParams("?a=1&b=2&a=3&c=%20x+y&d=&e&=f&g=%E2%82%AC&h=a=b");
        L.Add("get " + string.Join(",", new[] { p.get("a"), p.get("b"), p.get("c"), p.get("d"), p.get("e"), p.get(""), p.get("g"), p.get("h"), p.get("zz") }.Select(s => s == null ? "null" : Desc(s))));
        L.Add("getAll " + Desc(p.getAll("a")) + " has " + Js.ToStr(p.has("a")) + Js.ToStr(p.has("zz")) + Js.ToStr(p.has("a", "3")) + Js.ToStr(p.has("a", "4")) + " size " + Js.ToStr(p.size));
        p.append("n", "v w&x"); p.set("a", "one"); p.delete("b"); p.delete("h", "nope");
        L.Add("mutated " + p.toString());
        p.sort(); L.Add("sorted " + p.toString());
        L.Add("entries " + string.Join("|", p.Select(kv => kv[0] + "=" + kv[1])));
        L.Add("keys " + string.Join(",", p.keys()) + " values " + string.Join(",", p.values()));
        var fe = new List<string>(); p.forEach((v, k) => fe.Add(k + ":" + v)); L.Add("forEach " + string.Join(",", fe));
        L.Add("from record " + new URLSearchParams(JsObject.Of("x", "1", "y", "two words")).toString());
        L.Add("from pairs " + new URLSearchParams((object)new JsArray<object?>(new object?[] { JsArray<object?>.Of("a", "1"), JsArray<object?>.Of("a", "2"), JsArray<object?>.Of("ü", "€") })).toString());
        L.Add("from params " + new URLSearchParams(new URLSearchParams("q=1")).toString());
        L.Add("special chars " + new URLSearchParams(JsObject.Of("s", "*-._~!'()@#$%^&+=/?:;,[]{}|\\\"<> \u00e9\ud83d\ude00")).toString());
        L.Add("empty " + JsJson.stringify(new URLSearchParams("").toString()) + " " + Js.ToStr(new URLSearchParams("?").size) + " " + new URLSearchParams("&&a&&").toString());
    }

    public static void EncodingCases(List<string> L)
    {
        var b = new[] { "", "f", "fo", "foo", "foob", "fooba", "foobar", "\u00ff\u00fe\u0000", "héllo" };
        L.Add("btoa " + string.Join(",", b.Select(DOM.btoa)));
        try { DOM.btoa("€"); } catch (JsError e) { L.Add("btoa € " + e.name); }
        var a = new[] { "", "Zg==", "Zg", "Zm8=", "Zm9v", " Zm 9v\n", "Zm9vYg", "Zg===", "Z", "!!!!", "YQ", "YR", "aGk=aGk=" };
        foreach (var s in a) { try { L.Add($"atob {JsJson.stringify(s)} → {JsJson.stringify(DOM.atob(s))}"); } catch (JsError e) { L.Add($"atob {JsJson.stringify(s)} → {e.name}"); } }
        var enc = new TextEncoder();
        L.Add("encode " + string.Join(",", enc.encode("aé€😀\ud800").array));
        var dec = new TextDecoder();
        L.Add("decode " + JsJson.stringify(dec.decode(new Uint8Array(new byte[] { 0xef, 0xbb, 0xbf, 0x61, 0xc3, 0xa9, 0xff }))));
        var st = new TextDecoder();
        L.Add("stream " + JsJson.stringify(st.decode(new Uint8Array(new byte[] { 0xe2, 0x82 }), new { stream = true }) + "|" + st.decode(new Uint8Array(new byte[] { 0xac, 0x21 }))));
        try { new TextDecoder("utf-8", new { fatal = true }).decode(new Uint8Array(new byte[] { 0xff })); } catch (JsError e) { L.Add("fatal " + e.name); }
        L.Add("utf-16le " + JsJson.stringify(new TextDecoder("utf-16le").decode(new Uint8Array(new byte[] { 0x68, 0, 0x69, 0 }))) + " latin1 " + JsJson.stringify(new TextDecoder("latin1").decode(new Uint8Array(new byte[] { 0xe9, 0x80 }))));
        var into = new Uint8Array(5); var r = enc.encodeInto("a€😀", into);
        L.Add($"encodeInto read={Js.ToStr(r.read)} written={Js.ToStr(r.written)} {string.Join(",", into.array)}");
        var mm = new JsMap<object, object?>(); mm.set(1.0, A(2.0));
        L.Add("structuredClone " + Desc(DOM.window.structuredClone(JsObject.Of("d", new JsDate(3), "m", mm, "t", new Uint16Array(new ushort[] { 9 })))));
    }

    static partial void Part3(Dictionary<string, List<string>> chrome, Action<string, List<string>> compare);
    public static void AfterPart2(Dictionary<string, List<string>> chrome, Action<string, List<string>> compare) => Part3(chrome, compare);
}

// ═════════════════════════════════════════════════════════════════════════════════════════════════
// 3. Web Animations (waapi.js)
static partial class W
{
    static readonly string[] WaProps = { "opacity", "transform", "color", "filter", "boxShadow", "backgroundColor", "width", "left" };
    static string Tr(double sx, double sy, double dx, double dy, double sc) => $"translate3d({(sx + dx).ToString("0.0", CultureInfo.InvariantCulture)}px,{(sy + dy).ToString("0.0", CultureInfo.InvariantCulture)}px,0) translate(-50%,-50%) scale({JsNumber.ToString(sc)})";
    static JsObject K(params object?[] kv) => JsObject.Of(kv);
    static JsArray<object?> KF(params object?[] frames) => new(frames);

    static (string name, object kf, object opt, double[] times)[] WaCases() => new (string, object, object, double[])[]
    {
        ("hit flash", KF(K("opacity", 0.85), K("opacity", 0.0)), new { duration = 380, easing = "ease-out" }, new double[] { 0, 50, 190, 300, 379, 380, 400 }),
        ("heal sweep", KF(K("opacity", 0.0, "transform", "translateX(-60%)"), K("opacity", 1.0, "offset", 0.3), K("opacity", 0.0, "transform", "translateX(60%)")), new { duration = 750, easing = "ease-out" }, new double[] { 0, 100, 225, 400, 700 }),
        ("damage number", KF(
            K("transform", Tr(300, 200, 0, 0, 0.4), "opacity", 0.0),
            K("transform", Tr(300, 200, 3, -9, 1.3), "opacity", 1.0, "offset", 0.1),
            K("transform", Tr(300, 200, 9, -25, 1), "opacity", 1.0, "offset", 0.45),
            K("transform", Tr(300, 200, 20, -50, 0.92), "opacity", 0.0)),
            new KeyframeAnimationOptions { duration = 950.0, easing = "cubic-bezier(.15,.7,.3,1)", fill = "forwards" }, new double[] { 0, 40, 95, 300, 600, 949, 950, 2000 }),
        ("crosshair pop", new object[] { new { transform = "scale(1.25)" }, new { transform = "scale(1)" } }, new { duration = 220, easing = "ease-out" }, new double[] { 0, 60, 110, 219 }),
        ("hit marker", KF(K("transform", "scale(2.295)", "opacity", 0.0), K("transform", "scale(1.35)", "opacity", 1.0, "offset", 0.18), K("transform", "scale(1.35)", "opacity", 1.0, "offset", 0.55), K("transform", "scale(1.458)", "opacity", 0.0)),
            new { duration = 420, easing = "ease-out", fill = "forwards" }, new double[] { 0, 30, 100, 300, 419, 420, 1000 }),
        ("cooldown glow", KF(K("boxShadow", "0 0 0 1px rgba(236,202,127,.9), 0 0 18px rgba(236,202,127,.7)"), K("boxShadow", "0 0 0 1px rgba(236,202,127,0), 0 0 0 rgba(236,202,127,0)")), new { duration = 600, easing = "ease-out" }, new double[] { 0, 150, 300, 599 }),
        ("count bump", KF(K("transform", "scale(1.5)", "color", "#fff"), K("transform", "scale(1)")), new { duration = 250 }, new double[] { 0, 62.5, 125, 249 }),
        ("spent", KF(K("filter", "brightness(2)"), K("filter", "brightness(1)")), new { duration = 300 }, new double[] { 0, 75, 150, 299 }),
        ("ammo", KF(K("transform", "translateY(-20%)", "opacity", 0.4), K("transform", "none", "opacity", 1.0)), new { duration = 200 }, new double[] { 0, 50, 100, 199 }),
        ("damage direction", KF(K("transform", "rotate(1.234rad) scale(0.94)", "opacity", 0.0), K("transform", "rotate(1.234rad) scale(1)", "opacity", 1.0, "offset", 0.08),
            K("transform", "rotate(1.234rad) scale(1)", "opacity", 0.85, "offset", 0.4), K("transform", "rotate(1.234rad) scale(1.03)", "opacity", 0.0)),
            new { duration = 1500, easing = "ease-out", fill = "forwards" }, new double[] { 0, 60, 120, 600, 1200, 1500 }),
        ("boss bar", KF(K("opacity", 0.0, "transform", "scaleX(.8)"), K("opacity", 1.0, "transform", "scaleX(1)")), new { duration = 700, easing = "cubic-bezier(.2,.8,.2,1)" }, new double[] { 0, 100, 350, 699 }),
        ("banner title", KF(K("transform", "scale(1.12)", "filter", "blur(6px)"), K("transform", "scale(1)", "filter", "blur(0px)", "offset", 0.2), K("transform", "scale(.97)", "filter", "blur(0px)")),
            new { duration = 5000, easing = "cubic-bezier(.2,.8,.2,1)", fill = "forwards" }, new double[] { 0, 200, 1000, 3000, 5000 }),
        ("banner fade", KF(K("opacity", 0.0), K("opacity", 1.0, "offset", 0.14), K("opacity", 1.0, "offset", 0.78), K("opacity", 0.0)), new { duration = 5000, easing = "linear", fill = "forwards" }, new double[] { 0, 350, 700, 2000, 4500, 5000 }),
        ("feed line", KF(K("opacity", 0.0, "transform", "translateX(14px)"), K("opacity", 1.0, "transform", "none")), new { duration = 260, easing = "cubic-bezier(.2,.8,.2,1)" }, new double[] { 0, 26, 130, 259 }),
        ("fade out forwards", KF(K("opacity", 1.0), K("opacity", 0.0)), new { duration = 600, fill = "forwards" }, new double[] { 0, 300, 600, 900 }),
        ("prompt", KF(K("opacity", 0.0, "transform", "translate(-50%, 6px)"), K("opacity", 1.0, "transform", "translate(-50%, 0)")), new { duration = 160, easing = "ease-out" }, new double[] { 0, 40, 80, 159 }),
        ("timing", KF(K("opacity", 0.0), K("opacity", 1.0)), new { duration = 200, iterations = 2.5, direction = "alternate", delay = 100, endDelay = 50, fill = "both", easing = "steps(4, end)", iterationStart = 0.25 },
            new double[] { 0, 99, 100, 150, 250, 349, 350, 500, 599, 600, 700 }),
        ("reverse + backwards", KF(K("opacity", 0.2), K("opacity", 0.8)), new { duration = 100, direction = "reverse", delay = 50, fill = "backwards" }, new double[] { 0, 49, 50, 75, 149, 150 }),
        ("alternate-reverse inf", KF(K("left", "0px"), K("left", "100px")), new { duration = 100, iterations = double.PositiveInfinity, direction = "alternate-reverse" }, new double[] { 0, 25, 100, 125, 250, 1000 }),
        ("number duration", KF(K("width", "10px"), K("width", "50%")), 400.0, new double[] { 0, 100, 200, 399 }),
        ("colors", KF(K("backgroundColor", "red", "color", "rgba(0,0,255,.5)"), K("backgroundColor", "#00ff0080", "color", "black")), new { duration = 100, easing = "linear" }, new double[] { 0, 30, 50, 99 }),
        ("keyframe easing", KF(K("left", "0px", "easing", "ease-in"), K("left", "100px", "easing", "steps(2)"), K("left", "200px")), new { duration = 200 }, new double[] { 0, 25, 50, 100, 125, 175 }),
        ("property-indexed", K("opacity", KF(0.0, 1.0, 0.5), "transform", KF("scale(0)", "scale(2)")), new { duration = 100 }, new double[] { 0, 25, 50, 75, 99 }),
        ("single keyframe", KF(K("opacity", 0.0)), new { duration = 100 }, new double[] { 0, 50, 99 }),
        ("zero duration", KF(K("opacity", 0.0), K("opacity", 1.0)), new { duration = 0, fill = "forwards" }, new double[] { 0, 10 }),
        ("negative delay", KF(K("opacity", 0.0), K("opacity", 1.0)), new { duration = 100, delay = -50 }, new double[] { 0, 25, 49, 50 }),
    };

    static List<string> WaSamples()
    {
        var L = new List<string>();
        DOM.document.body.innerHTML = "<div id=\"wa\" style=\"position:absolute;left:20px;top:20px;width:100px;height:50px;opacity:.5;color:rgb(10,20,30);background-color:rgb(1,2,3)\">x</div>";
        var el = DOM.document.getElementById("wa")!;
        foreach (var (name, kf, opt, times) in WaCases())
        {
            var a = el.animate(kf, opt);
            a.pause();
            var outp = new List<string>();
            foreach (var t in times)
            {
                a.currentTime = t;
                var cs = DOM.getComputedStyle(el);
                outp.Add($"{JsNumber.ToString(t)}: {string.Join(" | ", WaProps.Select(p => cs[p]))}");
            }
            L.Add(name + " → " + string.Join(" ; ", outp));
            a.cancel();
        }
        return L;
    }

    static List<string> WaApi()
    {
        var L = new List<string>();
        DOM.document.body.innerHTML = "<div id=\"w2\" style=\"position:absolute;width:10px;height:10px;opacity:.5\"></div>";
        var el = DOM.document.getElementById("w2")!;
        var a1 = el.animate(KF(K("opacity", 0.1), K("opacity", 0.2)), new { duration = 1000, fill = "forwards" });
        var a2 = el.animate(KF(K("opacity", 0.7), K("opacity", 0.8)), new { duration = 1000 });
        a1.pause(); a2.pause(); a1.currentTime = 500; a2.currentTime = 500;
        L.Add("stack " + DOM.getComputedStyle(el).opacity + " anims " + el.getAnimations().length);
        a2.cancel();
        L.Add("after cancel " + DOM.getComputedStyle(el).opacity + " anims " + el.getAnimations().length + " a2 " + a2.playState + " " + Js.ToStrNull(a2.currentTime));
        a1.finish();
        L.Add("finished fill " + DOM.getComputedStyle(el).opacity + " " + a1.playState + " " + Js.ToStr(a1.currentTime) + " anims " + el.getAnimations().length);
        var t = a1.effect!.getTiming();
        L.Add($"timing delay={Js.ToStr(t.delay)} endDelay={Js.ToStr(t.endDelay)} fill={t.fill} iterationStart={Js.ToStr(t.iterationStart)} iterations={Js.ToStr(t.iterations)} duration={Js.ToStr(t.duration)} direction={t.direction} easing={t.easing}");
        var ct = a1.effect.getComputedTiming();
        L.Add($"computed activeDuration={Js.ToStr(ct.activeDuration)} endTime={Js.ToStr(ct.endTime)} localTime={Js.ToStr(ct.localTime)} progress={Js.ToStr(ct.progress)} currentIteration={Js.ToStr(ct.currentIteration)} fill={ct.fill}");
        a1.cancel();
        var a3 = el.animate(KF(K("opacity", 0.0), K("opacity", 1.0, "offset", 0.25, "easing", "ease-in"), K("opacity", 0.5), K("opacity", 0.2)), new { duration = 400, delay = 10, iterations = 3, easing = "ease" });
        L.Add("keyframes " + JsJson.stringify(((KeyframeEffect)a3.effect!).getKeyframes()));
        a3.effect.updateTiming(new { duration = 100, iterations = 2 });
        var ct3 = a3.effect.getComputedTiming();
        L.Add($"updated activeDuration={Js.ToStr(ct3.activeDuration)} endTime={Js.ToStr(ct3.endTime)} id={JsJson.stringify(a3.id)} rate={Js.ToStr(a3.playbackRate)} target={Js.ToStr(((KeyframeEffect)a3.effect).target == el)}");
        a3.cancel();
        try { el.animate(KF(K("opacity", 0.0, "offset", 0.6), K("opacity", 1.0, "offset", 0.2)), 100); L.Add("unsorted ok?!"); } catch (JsError e) { L.Add("unsorted offsets " + e.name); }
        try { el.animate(KF(K("opacity", 0.0)), new { duration = -1 }); L.Add("negative duration ok?!"); } catch (JsError e) { L.Add("negative duration " + e.name); }
        try { el.animate(KF(K("opacity", 0.0)), new { easing = "bogus" }); L.Add("bad easing ok?!"); } catch (JsError e) { L.Add("bad easing " + e.name); }
        var a4 = el.animate(null, 100); L.Add("null keyframes " + ((KeyframeEffect)a4.effect!).getKeyframes().length + " " + a4.playState); a4.cancel();
        return L;
    }

    static JsPromise<object?> Frame() => new((res, _) => DOM.requestAnimationFrame(t => res(null)));

    static async JsPromise<object?> WaStates(List<string> L)
    {
        DOM.document.body.innerHTML = "<div id=\"w3\" style=\"position:absolute;width:10px;height:10px\"></div>";
        var el = DOM.document.getElementById("w3")!;
        var a = el.animate(KF(K("opacity", 0.0), K("opacity", 1.0)), 100000);
        a.onfinish = (AnimationPlaybackEvent e) => L.Add($"finish event currentTime={Js.ToStrNull(e.currentTime)} state={a.playState} type={e.type}");
        a.oncancel = (AnimationPlaybackEvent e) => L.Add($"cancel event currentTime={Js.ToStrNull(e.currentTime)} state={a.playState}");
        a.finished.then<object?>((Action<Animation>)(x => L.Add("finished resolved same=" + Js.ToStr(ReferenceEquals(x, a)))), (Action<object?>)(e => L.Add("finished rejected " + ((JsError)e!).name)));
        L.Add($"new {a.playState} pending={Js.ToStr(a.pending)} startTime={(a.startTime == null ? "null" : "set")}");
        await Frame(); await Frame();
        L.Add($"after frames {a.playState} pending={Js.ToStr(a.pending)} startTime={(a.startTime == null ? "null" : "set")}");
        a.pause();
        L.Add($"paused {a.playState} pending={Js.ToStr(a.pending)}");
        a.currentTime = 500;
        L.Add("seek " + Js.ToStr(a.currentTime));
        a.play();
        L.Add($"play {a.playState}");
        a.finish();
        L.Add($"finish() {a.playState} currentTime={Js.ToStr(a.currentTime)}");
        await JsPromise.Resolve<object?>(null); await JsPromise.Resolve<object?>(null);
        L.Add("after microtasks");
        await Frame(); await Frame();
        L.Add("after frames 2");
        var oldFinished = a.finished;
        a.cancel();
        L.Add($"cancel() {a.playState} currentTime={Js.ToStrNull(a.currentTime)} startTime={Js.ToStrNull(a.startTime)} newPromise={Js.ToStr(!ReferenceEquals(a.finished, oldFinished))}");
        await Frame(); await Frame();
        a.play();
        L.Add($"replay {a.playState} currentTime={Js.ToStr(a.currentTime)}");
        a.reverse();
        L.Add($"reverse rate={Js.ToStr(a.playbackRate)} {a.playState}");
        a.cancel();
        await Frame();
        var b = el.animate(KF(K("opacity", 1.0), K("opacity", 0.0)), new { duration = 30, fill = "forwards" });
        b.onfinish = () => { L.Add("b finished, fill holds " + DOM.getComputedStyle(el).opacity + " anims " + el.getAnimations().length); b.cancel(); L.Add("b cancelled " + DOM.getComputedStyle(el).opacity + " anims " + el.getAnimations().length); };
        try { await b.finished; } catch (JsError) { }
        await Frame(); await Frame();
        L.Add("b " + b.playState);
        var c = el.animate(KF(K("opacity", 1.0), K("opacity", 0.0)), 20);
        await c.finished;
        L.Add("c " + c.playState + " anims " + el.getAnimations().length + " doc " + DOM.document.getAnimations().length);
        var r1 = el.animate(KF(K("opacity", 0.3), K("opacity", 0.3)), new { duration = 10, fill = "forwards" });
        var r2 = el.animate(KF(K("opacity", 0.6), K("opacity", 0.6)), new { duration = 10, fill = "forwards" });
        r1.onremove = () => L.Add("r1 removed");
        await r2.finished;
        await Frame(); await Frame();
        L.Add($"replace r1={r1.replaceState} r2={r2.replaceState} opacity={DOM.getComputedStyle(el).opacity} anims={el.getAnimations().length}");
        r2.cancel();
        return null;
    }

    /// <summary>Numbers within 1e-3 relative (2e-3 absolute; integers ≥ 2 within 1, e.g. colour channels), text exact.</summary>
    static bool Close(string a, string b)
    {
        var rx = new System.Text.RegularExpressions.Regex(@"-?\d+(\.\d+)?(e[-+]?\d+)?");
        if (rx.Replace(a, "#") != rx.Replace(b, "#")) return false;
        var na = rx.Matches(a).Select(m => double.Parse(m.Value, CultureInfo.InvariantCulture)).ToList();
        var nb = rx.Matches(b).Select(m => double.Parse(m.Value, CultureInfo.InvariantCulture)).ToList();
        for (int i = 0; i < na.Count; i++)
        {
            double x = na[i], y = nb[i];
            double tol = Math.Abs(x) >= 2 && x == Math.Floor(x) && y == Math.Floor(y) ? 1 : Math.Max(2e-3, 1e-3 * Math.Abs(x));
            if (Math.Abs(x - y) > tol) return false;
        }
        return true;
    }

    static partial void Part3(Dictionary<string, List<string>> chrome, Action<string, List<string>> compare)
    {
        Gate.Info("3. Web Animations (Element.animate) vs Chrome (waapi.js)");
        var got = WaSamples();
        var want = chrome["waapi.samples"];
        int bad = 0; var detail = new List<string>();
        for (int i = 0; i < Math.Max(got.Count, want.Count); i++)
        {
            string g = i < got.Count ? got[i] : "<none>", w = i < want.Count ? want[i] : "<none>";
            var gs = g.Split(" ; "); var ws = w.Split(" ; ");
            for (int k = 0; k < Math.Max(gs.Length, ws.Length); k++)
            {
                string gk = k < gs.Length ? gs[k] : "<none>", wk = k < ws.Length ? ws[k] : "<none>";
                if (Close(wk, gk)) continue;
                bad++;
                if (detail.Count < 8) detail.Add($"\n      {g.Split(" → ")[0]}: chrome '{wk}'\n          engine '{gk}'");
            }
        }
        Gate.Check($"computed values at {want.Sum(l => l.Split(" ; ").Length)} sample times, {want.Count} keyframe sets (Darker Below HUD + timing model)", bad == 0,
                   bad == 0 ? "match Chrome (±1e-3)" : $"{bad} samples differ" + string.Concat(detail));
        compare("waapi.api", WaApi());
        var states = new List<string>();
        {
            JsPromise<object?> p = WaStates(states);
            for (int i = 0; i < 2000 && p.IsPending; i++) { JsEventLoop.Run(); DOM.Tick(1 / 60.0); }
            if (p.IsPending) states.Add("PENDING (never settled)");
            else p.then<object?>((Action<object?>)(_ => { }), (Action<object?>)(r => states.Add("THREW " + (r is JsError je ? je.name + ": " + je.message : Js.ToStr(r)))));
            JsEventLoop.Run();
        }
        compare("waapi.states", states);
        Gate.Blank();
    }
}
