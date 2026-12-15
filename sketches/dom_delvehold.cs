#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
#:property JsonSerializerIsReflectionEnabledByDefault=true
// BdvEngine.Dom phase-1 proof: a real chunk of Delvehold's DOM UI ported LINE BY LINE from src/ui (dom.ts helpers, gfx.ts
// ornaments, hud.ts TopLeft, win.ts Win, misc.ts MenuWin, index.ts confirm() + applyScale) over the same mock data
// (ui/mock.ts hud()) as the Chrome reference (scratchpad dom/ts_delvehold.mjs, which runs the TS code itself).
//
//   dotnet run sketches/dom_delvehold.cs -- --shot out.png --size 1600x900 --nostats [-- --scene confirm]
//   dotnet run sketches/dom_delvehold.cs -- --exit-after 20 --size 1600x900 --check   (rect diff vs Chrome)
//
// Inputs (sketches/assets/dom/delvehold_<scene>.json, written by the Chrome harness): the HudView, the icon PNG data URLs
// (Delvehold's canvas icons as Chrome drew them), the CSS strings (BASE/HUD/COMMON/MISC_CSS, verbatim) and Chrome's
// getBoundingClientRect of every element for the --check diff.
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using BdvEngine;
using BdvEngine.Dom;
using static BdvEngine.Dom.DOM;
using static Port;
using Event = BdvEngine.Three.Event;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var cli = Environment.GetCommandLineArgs();
string scene = cli.SkipWhile(a => a != "--scene").Skip(1).FirstOrDefault() ?? "menu";
bool check = cli.Contains("--check");
bool interact = cli.Contains("--interact");
var json = JsonDocument.Parse(File.ReadAllText(ContentPath.Resolve($"sketches/assets/dom/delvehold_{scene}.json"))).RootElement;
var hv = json.GetProperty("hv").Deserialize<HudView>()!;
foreach (var p in json.GetProperty("icons").EnumerateObject()) IconUrls[p.Name] = p.Value.GetString()!;
var css = json.GetProperty("css");
string FONTS = json.GetProperty("fontsCss").GetString()!;
int frame = 0;
Element? rootElRef = null;
MenuWin? menuRef = null;
TopLeft? tlRef = null;
bool live = cli.Contains("--live");
var frameMs = new List<double>();
var log = new List<string>();

Sketch.Run(
    setup: w =>
    {
        DOM.paintCanvasBackground = true;
        var page = document.createElement("style");
        page.textContent = "html,body{margin:0;height:100%;background:#5c5040}";
        document.head.appendChild(page);

        // ── index.ts injectCSS() ──
        var st = document.createElement("style"); st.id = "dh-ui-css";
        st.textContent = FONTS + ornamentVars() + "\n" + string.Join("\n", new[] { "BASE_CSS", "HUD_CSS", "COMMON_CSS", "MISC_CSS" }.Select(k => css.GetProperty(k).GetString()));
        document.head.appendChild(st);

        var ctx = new UICtx { hud = hv };
        // ── index.ts createUI(): layers ──
        var rootEl = d("dh-root"); var worldEl = d("dh-world"); var ui = d("dh-ui");
        rootEl.append(worldEl, ui); document.body.appendChild(rootEl);
        rootElRef = rootEl;
        var hudL = d(null); hudL.style.cssText = "position:absolute;inset:0;pointer-events:none";
        var winL = d(null); winL.style.cssText = "position:absolute;inset:0;pointer-events:none";
        var topL = d(null); topL.style.cssText = "position:absolute;inset:0;pointer-events:none";
        ui.append(hudL, winL, topL);
        foreach (var l in new[] { hudL, winL, topL }) l.classList.add("pe-none");
        var tl = new TopLeft(ctx);
        tl.update(hv);
        tlRef = tl;
        hudL.append(tl.el, tl.list);
        foreach (var e in new[] { tl.el, tl.list }) e.style.pointerEvents = "auto";
        if (scene is "menu" or "confirm") { var menu = new MenuWin(ctx); winL.appendChild(menu.el); menu.open(); menuRef = menu; }
        // event probes (the check): capture / bubble at the document, keys at the window
        document.addEventListener("click", e => log.Add("doc-capture click " + ((Element)e.target!).className), true);
        document.addEventListener("click", e => log.Add("doc-bubble click " + ((Element)e.target!).className));
        window.addEventListener("keydown", (KeyboardEvent e) => log.Add($"keydown {e.key} {e.code}"));
        if (scene == "confirm")
        {
            // index.ts confirm()
            string text = "Quit to the title screen? Unsaved progress will be lost.", okLabel = "Quit";
            HTMLElement? wrap = null;
            var bg = d("dh-modal-bg"); bg.style.pointerEvents = "auto"; bg.style.background = "rgba(8,7,10,.62)";
            Action done = () => { wrap!.remove(); };
            var box = d("dh-win dh-panel dh-confirm", d("cf-body", text), d("cf-btns", btn("Cancel", "", _ => done()), btn(okLabel, "red", _ => { done(); })));
            box.style.pointerEvents = "auto";
            wrap = d(null, bg, box); wrap.style.cssText = "position:absolute;inset:0;pointer-events:none";
            topL.appendChild(wrap);
        }
        // ── index.ts applyScale() ──
        double userScale = 1;
        void applyScale()
        {
            double s = Math.Max(0.5, Math.Min(1.6, Math.Min(innerWidth / 1920, innerHeight / 1080) * userScale));
            double scale = Math.Round(s * 1000) / 1000;
            ui.style.width = JsNum(innerWidth / scale) + "px";
            ui.style.height = JsNum(innerHeight / scale) + "px";
            ui.style.transform = "scale(" + JsNum(scale) + ")";
        }
        applyScale();
        window.addEventListener("resize", applyScale);
    },
    update: (w, dt) =>
    {
        ++frame;
        if (live && tlRef != null)
        {
            // the HUD refresh the game does every frame: clock, gold, members (diffed setters → mostly nothing changes)
            hv.time = (hv.time + dt * 60) % 1440;
            if (frame % 30 == 0) hv.gold += 7;
            tlRef.update(hv);
            if (frame == 20) DOM.ProfReset();
            if (frame > 20) frameMs.Add(DOM.lastFrameMs + DOM.lastStyleMs + DOM.lastLayoutMs + DOM.lastPaintMs);
            if (frame == 300)
            {
                frameMs.Sort();
                Console.Write(DOM.ProfReport(280));
                Console.WriteLine($"live HUD: DOM per frame min {frameMs[0]:0.###} ms, median {frameMs[frameMs.Count / 2]:0.###} ms, p90 {frameMs[frameMs.Count * 9 / 10]:0.###} ms over {frameMs.Count} frames");
            }
        }
        if (interact && menuRef != null)
        {
            var resume = (Element)menuRef.body.firstChild!;
            if (frame == 6) SimulatedInput.mouseMove(resume.getBoundingClientRect().x + 20, resume.getBoundingClientRect().y + 10);
            if (frame == 8)
            {
                Console.WriteLine($"hover: :hover={resume.matches(":hover")} background-color={getComputedStyle(resume).backgroundColor} (Chrome rgb(52, 50, 58)) wantsPointer={DOM.wantsPointer}");
                SimulatedInput.click(resume);
                SimulatedInput.press(Key.Escape);
            }
            if (frame == 10)
            {
                Console.WriteLine($"click Resume → menu open: {menuRef.isOpen} (expect False), wrap display '{menuRef.el.style.display}'");
                foreach (var l in log) Console.WriteLine("  event: " + l);
            }
        }
        if (frame != 5 || !check || rootElRef == null) return;
        // getBoundingClientRect of every element, in document order, vs Chrome's
        var chrome = json.GetProperty("rects").EnumerateArray().ToList();
        var mine = rootElRef.querySelectorAll("*").ToList();
        Console.WriteLine($"elements: C# {mine.Count}, Chrome {chrome.Count}");
        double worst = 0; int bad = 0;
        for (int i = 0; i < Math.Min(mine.Count, chrome.Count); i++)
        {
            var r = mine[i].getBoundingClientRect();
            var c = chrome[i];
            double dx = Math.Abs(r.x - c.GetProperty("x").GetDouble()), dy = Math.Abs(r.y - c.GetProperty("y").GetDouble());
            double dw = Math.Abs(r.width - c.GetProperty("w").GetDouble()), dh = Math.Abs(r.height - c.GetProperty("h").GetDouble());
            double m = Math.Max(Math.Max(dx, dy), Math.Max(dw, dh));
            worst = Math.Max(worst, m);
            if (m > 0.5)
            {
                bad++;
                if (bad <= 40) Console.WriteLine($"  #{i} <{mine[i].localName} class='{mine[i].className}'> C# ({r.x:0.##},{r.y:0.##} {r.width:0.##}x{r.height:0.##})  Chrome ({c.GetProperty("x").GetDouble():0.##},{c.GetProperty("y").GetDouble():0.##} {c.GetProperty("w").GetDouble():0.##}x{c.GetProperty("h").GetDouble():0.##})");
            }
        }
        Console.WriteLine($"rects: worst |Δ| {worst:0.###} px, {bad} elements off by > 0.5 px");
        if (cli.Contains("--dump")) Console.WriteLine(DOM.debugLayout((Element)rootElRef.querySelector(".dh-menu")!));
        Console.WriteLine($"dom ms: frame {DOM.lastFrameMs:0.###} style {DOM.lastStyleMs:0.###} layout {DOM.lastLayoutMs:0.###} paint {DOM.lastPaintMs:0.###}");
    },
    hud: w => document.render(),
    title: "Delvehold UI on BdvEngine.Dom", width: 1600, height: 900);

// ═════════════════════════════════════════════════════════════════════════════ the port

/// <summary>ui/types.ts HudView (the fields the chunk reads).</summary>
public sealed class HudView
{
    public int day { get; set; }
    public double time { get; set; }
    public bool isNight { get; set; }
    public int speed { get; set; }
    public bool paused { get; set; }
    public double gold { get; set; }
    public double renown { get; set; }
    public double renownMax { get; set; }
    public double members { get; set; }
    public double membersMax { get; set; }
    public string viewing { get; set; } = "";
    public int? floor { get; set; }
    public string? regionId { get; set; }
    public List<RegionEffect> regionEffects { get; set; } = new();
    public List<ResourceCounter> resources { get; set; } = new();
    public Expedition? expedition { get; set; }
}
public sealed class RegionEffect { public string id { get; set; } = ""; public string name { get; set; } = ""; public string icon { get; set; } = ""; public string desc { get; set; } = ""; public bool good { get; set; } }
public sealed class ResourceCounter { public string id { get; set; } = ""; public double count { get; set; } }
public sealed class Expedition { public double depletion { get; set; } public double depletionMax { get; set; } public double supplies { get; set; } }

/// <summary>ui/ctx.ts UICtx (the parts the chunk touches; actions are no-ops in this sketch).</summary>
public sealed class UICtx
{
    public HudView? hud;
    public readonly Tooltip tip = new();
    public void open(string name, object? arg = null) { }
    public void close(string name) { }
    public void toggle(string name, object? arg = null) { }
    public void confirm(string text, Action onOk, string okLabel = "Confirm") { }
    public void dirty() { }
}
public sealed class Tooltip { public void attach(Element el, Func<object?> content) { } }

public static class Port
{
    // ── ui/dom.ts ────────────────────────────────────────────────────────────
    public static HTMLElement h(string tag, string? cls = null, params object?[] children)
    {
        var e = document.createElement(tag);
        if (!string.IsNullOrEmpty(cls)) e.className = cls;
        foreach (var c in children)
        {
            if (c is null || c is false) continue;
            e.appendChild(c is string or int or double ? document.createTextNode(c is double dd ? JsNum(dd) : c.ToString()!) : c);
        }
        return e;
    }
    public static HTMLElement d(string? cls = null, params object?[] children) => h("div", cls, children);
    public static HTMLElement tx(string tag, string? cls, object text)
    {
        var e = document.createElement(tag);
        if (!string.IsNullOrEmpty(cls)) e.className = cls;
        e.textContent = text is double dd ? JsNum(dd) : text.ToString();
        return e;
    }
    public static void clear(Element e) { while (e.firstChild != null) e.removeChild(e.firstChild); }
    public static HTMLButtonElement btn(object label, string cls, Action<Event> onClick)
    {
        var b = (HTMLButtonElement)h("button", "dh-btn " + cls);
        b.type = "button";
        if (label is string s) b.textContent = s; else b.appendChild(label);
        b.addEventListener("click", e => { e.stopPropagation(); if (!b.disabled && !b.classList.contains("off")) onClick(e); });
        return b;
    }
    public static double num(double? v, double def = 0) => v is double x && double.IsFinite(x) ? x : def;
    public static string str(object? v, string def = "") => v is string s ? s : v is null ? def : v.ToString()!;
    public static List<T> arr<T>(List<T>? v) => v ?? new List<T>();

    // expando state (TS `(el as any).__t`)
    private static readonly ConditionalWeakTable<Element, Dictionary<string, object?>> _x = new();
    private static Dictionary<string, object?> X(Element e) => _x.GetOrCreateValue(e);
    public static void setText(Element el, object s)
    {
        var v = s is double dd ? JsNum(dd) : s.ToString()!;
        if (!Equals(X(el).GetValueOrDefault("__t"), v)) { X(el)["__t"] = v; el.textContent = v; }
    }
    public static void toggleClass(Element el, string cls, bool on)
    {
        var k = "__c_" + cls;
        if (!Equals(X(el).GetValueOrDefault(k), on)) { X(el)[k] = on; el.classList.toggle(cls, on); }
    }
    public static void show(HTMLElement el, bool on)
    {
        if (!Equals(X(el).GetValueOrDefault("__vis"), on)) { X(el)["__vis"] = on; el.style.display = on ? "" : "none"; }
    }
    public static void setSrc(HTMLImageElement img, string src)
    {
        if (!Equals(X(img).GetValueOrDefault("__src"), src)) { X(img)["__src"] = src; img.src = src; }
    }
    public static string fmtInt(double n) => Math.Round(num(n), MidpointRounding.AwayFromZero).ToString("N0", CultureInfo.GetCultureInfo("en-US"));
    public static string clock(double min)
    {
        var m = (((long)Math.Floor(num(min)) % 1440) + 1440) % 1440;
        return $"{m / 60:00}:{m % 60:00}";
    }
    public static string sig(object? v) { try { return JsonSerializer.Serialize(v); } catch { return Random.Shared.NextDouble().ToString(); } }
    public static T safe<T>(Func<T> fn, T fallback) { try { return fn(); } catch (Exception e) { Console.Error.WriteLine("[ui] " + e.Message); return fallback; } }
    public static void safe(Action fn) { try { fn(); } catch (Exception e) { Console.Error.WriteLine("[ui] " + e.Message); } }
    /// <summary>JS String(number).</summary>
    public static string JsNum(double v) => BdvEngine.Three.JsMath.NumberToString(v);

    // ── ui/gfx.ts (icons: the PNGs Chrome rendered, by kind/id) ──────────────────
    public static readonly Dictionary<string, string> IconUrls = new();
    public const string BLANK = "data:image/gif;base64,R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7";
    public static string iconURL(string kind, string id) => string.IsNullOrEmpty(id) ? BLANK : IconUrls.TryGetValue(kind + "/" + id, out var u) ? u : BLANK;
    public static HTMLImageElement icon(string kind, string id, string cls = "")
    {
        var img = (HTMLImageElement)h("img", "px " + cls);
        img.alt = "";
        img.draggable = false;
        img.src = iconURL(kind, id);
        return img;
    }

    const string BR = "#c88a58", BR2 = "#e6b07a", DK = "#2a1a12";
    static string svgURL(string s) => $"url(\"data:image/svg+xml,{Uri.EscapeDataString(s)}\")";

    public static string crestSVG()
    {
        var half = """

    <path d="M150 34 C160 20 176 12 192 16 C204 19 206 32 196 34 C188 36 186 26 194 25"/>
    <path d="M192 16 C214 4 244 6 258 20 C266 28 276 33 298 34"/>
    <path d="M166 34 C172 28 180 27 184 33"/>
    <path d="M206 28 C214 22 226 22 232 30"/>
    <path d="M232 30 C236 34 244 34 246 28"/>
""";
        string body(string stroke, double w) => $"<g fill=\"none\" stroke=\"{stroke}\" stroke-width=\"{JsNum(w)}\" stroke-linecap=\"round\" stroke-linejoin=\"round\">{half}<g transform=\"translate(300 0) scale(-1 1)\">{half}</g></g>";
        return svgURL($"""
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 300 46" width="300" height="46">
    {body(DK, 6)}{body(BR, 3)}{body("#f0c898", 1)}
    <path d="M150 2 L159 14 L150 27 L141 14 Z" fill="{BR}" stroke="{DK}" stroke-width="2"/>
    <path d="M150 7 L154 14 L150 21 L146 14 Z" fill="#7a4428"/>
    <circle cx="150" cy="34" r="5" fill="{BR}" stroke="{DK}" stroke-width="2"/>
    <circle cx="150" cy="34" r="2" fill="#f0c898"/>
  </svg>
""");
    }
    public static string smallCrestSVG()
    {
        var half = """<path d="M60 9 C66 3 74 3 78 8 C80 11 76 13 74 10"/><path d="M78 8 C88 2 104 4 118 9"/>""";
        string g(string stroke, double w) => $"<g fill=\"none\" stroke=\"{stroke}\" stroke-width=\"{JsNum(w)}\" stroke-linecap=\"round\">{half}<g transform=\"translate(120 0) scale(-1 1)\">{half}</g></g>";
        return svgURL($"""
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 120 18" width="120" height="18">{g(DK, 4)}{g(BR, 2)}
    <path d="M60 2 L65 9 L60 16 L55 9 Z" fill="{BR}" stroke="{DK}" stroke-width="1.5"/></svg>
""");
    }
    public static string cornerSVG()
    {
        var p = """<path d="M3 28 V10 C3 5 5 3 10 3 H28"/><path d="M9 22 V14 C9 11 11 9 14 9 H22"/><path d="M14 16 C14 14 15 14 16 14"/>""";
        return svgURL($"""
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 30 30" width="30" height="30">
    <g fill="none" stroke="{DK}" stroke-width="4" stroke-linecap="round">{p}</g>
    <g fill="none" stroke="{BR}" stroke-width="2" stroke-linecap="round">{p}</g>
    <rect x="1" y="1" width="6" height="6" transform="rotate(45 4 4)" fill="{BR2}" stroke="{DK}" stroke-width="1"/>
  </svg>
""");
    }
    public static string closeSVG() => svgURL("""
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 16 16" width="16" height="16" shape-rendering="crispEdges">
    <path d="M3 3 L13 13 M13 3 L3 13" stroke="#5a0a0a" stroke-width="4"/>
    <path d="M3 3 L13 13 M13 3 L3 13" stroke="#ff3a30" stroke-width="2.2"/></svg>
""");
    public static string infoSVG() => svgURL("""
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 20 20" width="20" height="20">
    <circle cx="10" cy="10" r="8" fill="none" stroke="#b8ad9a" stroke-width="1.4"/>
    <rect x="9.2" y="8.5" width="1.6" height="6" fill="#d8cdb8"/><rect x="9.2" y="5.2" width="1.6" height="1.8" fill="#d8cdb8"/></svg>
""");
    public static string checkSVG(string color = "#f0ead8") => svgURL($"""
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 16 16" width="16" height="16">
    <path d="M2.5 8.5 L6.5 12.5 L13.5 3.5" fill="none" stroke="#1a1418" stroke-width="3.6" stroke-linecap="square"/>
    <path d="M2.5 8.5 L6.5 12.5 L13.5 3.5" fill="none" stroke="{color}" stroke-width="2" stroke-linecap="square"/></svg>
""");
    public static string triSVG(string dir, string color = "#b8ad9a")
    {
        var p = dir == "down" ? "M2 4 H10 L6 9 Z" : "M4 2 V10 L9 6 Z";
        return svgURL($"""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 12 12" width="12" height="12"><path d="{p}" fill="{color}"/></svg>""");
    }
    public static string lockSVG(string color = "#c8bca8") => svgURL($"""
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 16 16" width="16" height="16" shape-rendering="crispEdges">
    <path d="M5 7 V5 C5 3 6 2 8 2 C10 2 11 3 11 5 V7" fill="none" stroke="{color}" stroke-width="1.6"/>
    <rect x="3.5" y="7" width="9" height="7" fill="{color}"/><rect x="7.3" y="9" width="1.4" height="3" fill="#2a2830"/></svg>
""");
    public static string personSVG(string color = "#3e3c44") => svgURL($"""
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 32 32" width="32" height="32">
    <circle cx="16" cy="11" r="5.5" fill="{color}"/><path d="M7 28 C7 19 11 17 16 17 C21 17 25 19 25 28 Z" fill="{color}"/></svg>
""");
    public static string hexSVG(string fill, string stroke, bool glow = false) => svgURL($"""
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 70" width="64" height="70">
    <path d="M32 3 L60 18 V52 L32 67 L4 52 V18 Z" fill="{fill}" stroke="#141216" stroke-width="5" stroke-linejoin="round"/>
    <path d="M32 3 L60 18 V52 L32 67 L4 52 V18 Z" fill="none" stroke="{stroke}" stroke-width="2.5" stroke-linejoin="round"/>
    <path d="M32 9 L55 21.5 V48.5 L32 61 L9 48.5 V21.5 Z" fill="none" stroke="{(glow ? "#f0c090" : "#6a4a34")}" stroke-width="1" opacity="0.8"/></svg>
""");
    public static string badgeSVG() => svgURL("""
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 44 26" width="44" height="26" preserveAspectRatio="none">
    <path d="M8 1 H36 L43 13 L36 25 H8 L1 13 Z" fill="#26242b" stroke="#a87048" stroke-width="1.5"/></svg>
""");
    public static string levelBadgeSVG() => svgURL("""
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 18" width="24" height="18" preserveAspectRatio="none">
    <path d="M6 1 H23 V17 H1 V6 Z" fill="#232127" stroke="#b8ad9a" stroke-width="1.2"/></svg>
""");
    public static string diamondSVG(string fill, string stroke) => svgURL($"""
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 48 48" width="48" height="48">
    <path d="M24 2 L46 24 L24 46 L2 24 Z" fill="{fill}" stroke="#141216" stroke-width="4"/>
    <path d="M24 2 L46 24 L24 46 L2 24 Z" fill="none" stroke="{stroke}" stroke-width="2"/>
    <path d="M24 7 L41 24 L24 41 L7 24 Z" fill="none" stroke="rgba(255,255,255,.18)" stroke-width="1"/></svg>
""");
    public static string bloodSVG() => svgURL("""
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64" width="64" height="64" preserveAspectRatio="none">
    <path d="M0 10 C14 6 22 18 34 12 C46 6 52 16 64 8 V40 C52 46 44 36 30 44 C18 50 10 40 0 46 Z" fill="#8a1a1a" opacity="0.92"/>
    <path d="M4 18 L60 30 M8 34 L56 20 M0 26 C20 22 40 32 64 24" stroke="#b02424" stroke-width="3" opacity="0.8"/>
    <path d="M12 44 L14 58 M40 40 L41 52 M52 38 L54 47" stroke="#7a1414" stroke-width="2.4"/></svg>
""");
    public static string markerSVG(string kind)
    {
        var inner = kind == "check" ? """<path d="M10 17 L15 22 L24 11" fill="none" stroke="#f4efe4" stroke-width="3"/>"""
            : kind == "lock" ? """<path d="M13 15 V12 C13 9 14.5 8 17 8 C19.5 8 21 9 21 12 V15" fill="none" stroke="#e8e0d0" stroke-width="2"/><rect x="11" y="15" width="12" height="9" fill="#e8e0d0"/>"""
            : kind == "boss" ? """<path d="M9 22 L11 11 L15 16 L17 9 L19 16 L23 11 L25 22 Z" fill="#e85848" stroke="#2a1010" stroke-width="1"/>"""
            : """<circle cx="17" cy="16" r="4" fill="#f4efe4"/>""";
        return svgURL($"""
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 34 34" width="34" height="34">
    <circle cx="17" cy="16" r="13" fill="rgba(30,28,34,.75)" stroke="#d8d0c0" stroke-width="2"/>{inner}
    <path d="M14 28 L17 33 L20 28" fill="#d8d0c0"/></svg>
""");
    }
    static string ornCSS = "";
    public static string ornamentVars()
    {
        if (ornCSS.Length > 0) return ornCSS;
        ornCSS = $$"""
:root{
    --orn-crest:{{crestSVG()}};
    --orn-crest-s:{{smallCrestSVG()}};
    --orn-corner:{{cornerSVG()}};
    --orn-close:{{closeSVG()}};
    --orn-info:{{infoSVG()}};
    --orn-check:{{checkSVG()}};
    --orn-check-g:{{checkSVG("#7ad870")}};
    --orn-tri-d:{{triSVG("down")}};
    --orn-tri-r:{{triSVG("right", "#c89870")}};
    --orn-lock:{{lockSVG()}};
    --orn-person:{{personSVG()}};
    --orn-hex:{{hexSVG("#2a2830", "#a87048")}};
    --orn-hex-hover:{{hexSVG("#36333b", "#d8a070", true)}};
    --orn-hex-on:{{hexSVG("#4a3a30", "#f0b880", true)}};
    --orn-badge:{{badgeSVG()}};
    --orn-lvl:{{levelBadgeSVG()}};
    --orn-blood:{{bloodSVG()}};
    --orn-dia-common:{{diamondSVG("#4a4852", "#a8a4b0")}};
    --orn-dia-uncommon:{{diamondSVG("#2e5a3a", "#6ad078")}};
    --orn-dia-rare:{{diamondSVG("#26406a", "#6aa0f0")}};
    --orn-dia-epic:{{diamondSVG("#4a2a6a", "#c080f0")}};
    --orn-dia-legendary:{{diamondSVG("#6a4a1a", "#f0c050")}};
    --orn-mk-check:{{markerSVG("check")}};
    --orn-mk-lock:{{markerSVG("lock")}};
    --orn-mk-open:{{markerSVG("open")}};
    --orn-mk-boss:{{markerSVG("boss")}};
  }
""";
        return ornCSS;
    }

    // ── ui/tooltip.ts (content builders: unused until a tooltip opens) ───────────
    public static object? tipText(string title, string? sub = null, string? desc = null) => null;
}

// ── ui/hud.ts TopLeft ────────────────────────────────────────────────────────────
public sealed class TopLeft
{
    public readonly HTMLElement el;
    private readonly HTMLElement renown, gold, mem;
    private readonly HTMLElement day, sun, time, dbar;
    private readonly HTMLImageElement sunImg;
    private readonly List<HTMLButtonElement> spd = new();
    private readonly HTMLElement floorbar, floorTx, effs; private string effSig = "";
    public readonly HTMLElement list; private string listSig = "";
    private readonly UICtx ctx;

    public TopLeft(UICtx ctx)
    {
        this.ctx = ctx;
        var crest = icon("ui", "btn_guild", "crest");
        ctx.tip.attach(crest, () => tipText("Guild Expedition", "Settlement overview", "Renown, gold and members of your expedition."));
        this.renown = tx("span", "rv", "0 / 0");
        this.gold = tx("span", "rv", "0");
        this.mem = tx("span", "rv", "0/0");
        HTMLElement cell(HTMLElement img, HTMLElement v, int w, Func<string> tip)
        {
            var c = d(null, img, v); c.style.cssText = $"display:flex;align-items:center;gap:3px;width:{w}px";
            ctx.tip.attach(c, () => tipText(tip()));
            return c;
        }
        var goldCell = cell(icon("ui", "gold"), this.gold, 104, () => "Gold"); this.gold.style.cssText = "width:62px;text-align:right";
        var resbar = d("dh-resbar", crest,
            cell(icon("ui", "renown"), this.renown, 126, () => "Renown — earned by expeditions; unlocks recruitment ranks."),
            goldCell,
            cell(icon("ui", "members"), this.mem, 92, () => "Members / housing capacity"));
        this.mem.style.cssText = "width:52px;text-align:right";

        this.day = d("day", "Day - 0");
        this.sunImg = icon("ui", "day");
        this.sun = d("sun", this.sunImg);
        ctx.tip.attach(this.sun, () => tipText(ctx.hud?.isNight == true ? "Night" : "Day", null, ctx.hud?.isNight == true ? "Vision is reduced at night. Members sleep." : "Day time: 06:00 – 20:00."));
        this.time = tx("span", null, "00:00");
        this.dbar = d("dbar", h("i"));
        var clk = d("clk", icon("ui", "clock"), this.time, this.dbar);
        var spd = d("spd");
        (int s, string ic, string tip)[] defs = { (-1, "pause", "Pause (Space)"), (1, "play", "Normal speed (1)"), (2, "fast", "Fast (2)"), (3, "faster", "Fastest (3)") };
        foreach (var (s, ic, tip) in defs)
        {
            var b = (HTMLButtonElement)h("button", "dh-spd", icon("ui", ic));
            b.addEventListener("click", e => { e.stopPropagation(); ctx.dirty(); });
            ctx.tip.attach(b, () => tipText(tip));
            spd.appendChild(b); this.spd.Add(b);
        }
        var timebar = d("dh-timebar", this.day, this.sun, clk, spd);

        this.floorTx = d("fl", "1F");
        this.effs = d(null); this.effs.style.cssText = "display:flex;gap:6px";
        this.floorbar = d("dh-floorbar", this.floorTx, this.effs);
        ctx.tip.attach(this.floorTx, () =>
        {
            var hv = ctx.hud; if (hv == null) return null;
            var ex = hv.expedition;
            return tipText($"Floor {hv.floor?.ToString() ?? "?"}", str(hv.regionId), ex != null ? $"Depletion {ex.depletion}/{ex.depletionMax} · Supplies {ex.supplies}" : null);
        });

        this.list = d("dh-reslist");
        this.el = d("dh-tl", resbar, timebar, this.floorbar);
    }

    public void update(HudView hv)
    {
        setText(this.renown, $"{fmtInt(num(hv.renown))} / {fmtInt(num(hv.renownMax))}");
        setText(this.gold, fmtInt(num(hv.gold)));
        setText(this.mem, $"{JsNum(num(hv.members))}/{JsNum(num(hv.membersMax))}");
        setText(this.day, $"Day - {num(hv.day)}");
        setSrc(this.sunImg, iconURL("ui", hv.isNight ? "night" : "day"));
        toggleClass(this.sun, "night", hv.isNight);
        setText(this.time, clock(num(hv.time)));
        this.dbar.style.setProperty("--f", JsNum(num(hv.time) / 1440));
        var cur = hv.paused ? 0 : hv.speed;
        for (int i = 0; i < this.spd.Count; i++) toggleClass(this.spd[i], "on", i == 0 ? hv.paused || hv.speed == 0 : !hv.paused && cur == i);
        // floor & effects
        var inDun = hv.viewing == "dungeon" && hv.floor != null;
        show(this.floorbar, inDun || arr(hv.regionEffects).Count > 0);
        show(this.floorTx, inDun);
        setText(this.floorTx, $"{num(hv.floor)}F");
        var es = sig(hv.regionEffects);
        if (es != this.effSig)
        {
            this.effSig = es; clear(this.effs);
            foreach (var e in arr(hv.regionEffects))
            {
                var im = icon("ui", e.icon);
                this.ctx.tip.attach(im, () => null);
                this.effs.appendChild(im);
            }
        }
        // pinned resources
        var rs = sig(hv.resources);
        if (rs != this.listSig)
        {
            this.listSig = rs;
            var col = this.list.classList.contains("col");
            clear(this.list);
            var tog = d("tog");
            tog.addEventListener("click", e => { e.stopPropagation(); this.list.classList.toggle("col"); });
            this.ctx.tip.attach(tog, () => tipText(this.list.classList.contains("col") ? "Show resources" : "Hide resources"));
            this.list.appendChild(tog);
            foreach (var r in arr(hv.resources))
            {
                var row = d("rr", icon("item", r.id), tx("span", "rn", fmtInt(num(r.count))));
                if (hv.viewing == "dungeon") row.prepend(d("tri"));
                this.ctx.tip.attach(row, () => null);
                row.addEventListener("click", e => { e.stopPropagation(); this.ctx.toggle("storage"); });
                this.list.appendChild(row);
            }
            this.list.classList.toggle("col", col);
        }
        this.list.style.top = (inDun || arr(hv.regionEffects).Count > 0 ? 166 : 166) + "px";
    }
}

// ── ui/win.ts Win ────────────────────────────────────────────────────────────────
public sealed class WinOpts
{
    public int w; public object h = "auto";
    public bool ornate; public string? info; public string? layer; public bool modal;
    public Dictionary<string, string>? pos; public bool noHead; public int titleSize;
}

public abstract class Win
{
    public readonly HTMLElement el, box, head, body, extra, titleEl;
    public bool isOpen;
    public object? arg;
    private string lastSig = "";
    protected readonly UICtx ctx;
    public readonly string name;
    public readonly WinOpts opts;

    protected Win(UICtx ctx, string name, string title, WinOpts opts)
    {
        this.ctx = ctx; this.name = name; this.opts = opts;
        this.el = d("dh-winwrap");
        this.el.style.cssText = "position:absolute;inset:0;pointer-events:none;display:none";
        if (opts.modal) { var bg = d("dh-modal-bg"); bg.style.pointerEvents = "auto"; this.el.appendChild(bg); }
        this.box = d("dh-win dh-panel dh-orn" + (opts.ornate ? " ornate" : ""));
        this.box.style.pointerEvents = "auto";
        this.box.style.width = opts.w + "px";
        if (opts.h is not "auto") this.box.style.height = opts.h + "px";
        if (opts.pos != null)
        {
            this.box.style.transform = "none";
            this.box.style.left = opts.pos.GetValueOrDefault("left") ?? "auto"; this.box.style.top = opts.pos.GetValueOrDefault("top") ?? "auto";
            this.box.style.right = opts.pos.GetValueOrDefault("right") ?? "auto"; this.box.style.bottom = opts.pos.GetValueOrDefault("bottom") ?? "auto";
        }
        if (opts.ornate)
        {
            this.box.append(d("dh-crest"), d("dh-crest-b"));
            foreach (var c in new[] { "tl", "tr", "bl", "br" }) this.box.appendChild(h("i", "c " + c));
        }
        this.titleEl = d("dh-h1", title);
        if (opts.titleSize > 0) this.titleEl.style.fontSize = opts.titleSize + "px";
        this.extra = d("w-extra");
        var info = h("button", "dh-i");
        ctx.tip.attach(info, () => opts.info ?? title);
        var x = h("button", "dh-x");
        x.addEventListener("click", e => { e.stopPropagation(); this.close(); });
        this.head = d("w-head", info, this.titleEl, this.extra, x);
        this.body = d("w-body");
        if (!opts.noHead) this.box.append(this.head, d("w-rule"));
        this.box.appendChild(this.body);
        this.el.appendChild(this.box);
        // stop world clicks
        this.box.addEventListener("pointerdown", e => e.stopPropagation());
        this.box.addEventListener("contextmenu", e => e.preventDefault());
    }

    public void setTitle(string t) => this.titleEl.textContent = t;

    public void open(object? arg = null)
    {
        this.arg = arg;
        this.isOpen = true;
        this.el.style.display = "";
        this.lastSig = "";
        safe(() => this.onOpen());
        this.rerender(true);
    }

    public void close()
    {
        if (!this.isOpen) return;
        this.isOpen = false;
        this.el.style.display = "none";
        safe(() => this.onClose());
    }

    public void rerender(bool force = false)
    {
        var s = safe(() => sig(this.data()), "");
        if (!force && s == this.lastSig) return;
        this.lastSig = s;
        safe(() => this.render());
    }

    public void tick() => this.rerender(false);
    public virtual void frame(double dt) { }
    protected virtual void onOpen() { }
    protected virtual void onClose() { }
    protected abstract object? data();
    protected abstract void render();
}

// ── ui/windows/misc.ts MenuWin ───────────────────────────────────────────────────
public sealed class MenuWin : Win
{
    public MenuWin(UICtx ctx) : base(ctx, "menu", "Menu", new WinOpts { w = 440, h = "auto", ornate = true, modal = true, info = "Game menu (Esc)." })
    {
        this.box.classList.add("dh-menu");
    }
    protected override object? data() => 1;
    protected override void render()
    {
        clear(this.body);
        this.body.append(
            btn("Resume", "", _ => this.close()),
            btn("Save Game", "", _ => { this.close(); this.ctx.open("saveload", "save"); }),
            btn("Load Game", "", _ => { this.close(); this.ctx.open("saveload", "load"); }),
            btn("Settings", "", _ => { this.close(); this.ctx.open("settings"); }),
            btn("Quit to Title", "red", _ => this.ctx.confirm("Quit to the title screen? Unsaved progress will be lost.", () => { this.close(); }, "Quit"))
        );
    }
}
