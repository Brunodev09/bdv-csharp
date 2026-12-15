#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
#:property JsonSerializerIsReflectionEnabledByDefault=true
// The C# half of the dom-filter gate (tools/check_dom_filter.cs): renders a whole static page — <head> (<link rel=stylesheet>,
// <style>) + <body> — with BdvEngine.Dom, like the Chrome half (tools/baselines/dom_filter/probe_filter.mjs).
//
//   dotnet run sketches/dom_filter.cs -- --page sketches/assets/dom/filter/prims.html --shot out.png --size 900x600 --offscreen --dpr 1 --nostats
//
// --anim desk|crt|both|none  drives MOTHLIGHT's fx filters every frame like fx/engine.ts + fx/svg.ts drive(): warp scale + tile
//                       scroll, tear scale + a new tear map, chromatic split (and the CRT on #ml-screen), then prints the
//                       per-frame CPU cost (style + layout + paint + submit) and the attribute-update cost.
// --set "sel|attr|value;…"  sets attributes before the first frame (fixed parameter values).
// --css "rules"  appends a style sheet (cost experiments).
// --fx crt|desk|both    MOTHLIGHT's fx at the gate's fixed parameters (on the desktop snapshot ml_plain.html).
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using BdvEngine;
using BdvEngine.Dom;
using static BdvEngine.Dom.DOM;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var cli = Environment.GetCommandLineArgs();
string? Arg(string k) => cli.SkipWhile(a => a != k).Skip(1).FirstOrDefault();
string pagePath = Arg("--page") ?? "sketches/assets/dom/filter/prims.html";
string html = File.ReadAllText(ContentPath.Resolve(pagePath));
string? anim = Arg("--anim");
int frame = 0;
var sw = new Stopwatch();
var renderMs = new List<double>();
var frameMs = new List<double>();
var frameSw = Stopwatch.StartNew();
var attrMs = new List<double>();
FxDriver? driver = null;
long alloc0 = 0, falloc0 = 0; int gen0 = 0, chains0 = 0, passes0 = 0, programs0 = 0;

Sketch.Run(
    setup: w =>
    {
        DOM.paintCanvasBackground = true;
        var head = Regex.Match(html, @"<head[^>]*>(.*?)</head>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        if (head.Success) document.head.innerHTML = Regex.Replace(head.Groups[1].Value, @"<script.*?</script>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        var body = Regex.Match(html, @"<body([^>]*)>(.*)</body>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        document.body.innerHTML = Regex.Replace(body.Success ? body.Groups[2].Value : html, @"<script.*?</script>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        if (body.Success && Regex.Match(body.Groups[1].Value, "class=\"([^\"]*)\"") is { Success: true } bc) document.body.className = bc.Groups[1].Value;
        var htmlTag = Regex.Match(html, @"<html([^>]*)>", RegexOptions.IgnoreCase);
        if (htmlTag.Success && Regex.Match(htmlTag.Groups[1].Value, "class=\"([^\"]*)\"") is { Success: true } hc) document.documentElement!.className = hc.Groups[1].Value;
        if (Arg("--css") is string css)
        {
            // extra CSS (cost experiments: hide / force a part of the page)
            var st = document.createElement("style");
            st.textContent = css;
            document.head.appendChild(st);
        }
        if (Arg("--set") is string set)
            foreach (var part in set.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var f = part.Split('|');
                foreach (var e in document.querySelectorAll(f[0])) e.setAttribute(f[1], f[2]);
            }
        if (Arg("--fx") is string fxv) FxDriver.Fixed(fxv, File.ReadAllText(ContentPath.Resolve("sketches/assets/dom/filter/ml_tear5.txt")).Trim());
        if (anim != null) driver = new FxDriver(anim);
    },
    update: (w, dt) =>
    {
        frame++;
        if (driver != null && frame > 3)
        {
            if (frame == 60) { alloc0 = GC.GetAllocatedBytesForCurrentThread(); gen0 = GC.CollectionCount(0); chains0 = BdvEngine.Dom.Paint.DomFilterStats.ChainsRun; passes0 = BdvEngine.Dom.Paint.DomFilterStats.PassesRun; programs0 = BdvEngine.Dom.Paint.DomFilterStats.Programs; falloc0 = BdvEngine.Dom.Paint.DomFilterStats.AllocatedBytes; }
            sw.Restart();
            driver.Frame(frame);
            attrMs.Add(sw.Elapsed.TotalMilliseconds);
        }
        if (frame == 3 && cli.Contains("--rects"))
            foreach (var e in document.querySelectorAll("[id]"))
            {
                if (e is SVGElement) continue;
                var r = e.getBoundingClientRect();
                Console.WriteLine($"RECT {e.id} {r.x:0.###} {r.y:0.###} {r.width:0.###} {r.height:0.###}");
            }
    },
    hud: w =>
    {
        // the frame interval (offscreen frames are not paced: GPU-bound frames show the GPU's throughput, like Chrome's per drawn frame)
        if (frame > 60) frameMs.Add(frameSw.Elapsed.TotalMilliseconds);
        frameSw.Restart();
        sw.Restart();
        document.render();
        if (frame > 10) renderMs.Add(sw.Elapsed.TotalMilliseconds);
        if (driver != null && frame == driver.ReportAt)
        {
            static double Med(List<double> l) { var a = l.OrderBy(x => x).ToArray(); return a.Length == 0 ? 0 : a[a.Length / 2]; }
            static double P95(List<double> l) { var a = l.OrderBy(x => x).ToArray(); return a.Length == 0 ? 0 : a[(int)(a.Length * 0.95)]; }
            int n = frame - 60;
            Console.WriteLine($"FXPERF frames {renderMs.Count} frame median {Med(frameMs):0.000} ms; render median {Med(renderMs):0.000} ms p95 {P95(renderMs):0.000} ms; attributes median {Med(attrMs):0.000} ms; " +
                              $"per frame: chains {(BdvEngine.Dom.Paint.DomFilterStats.ChainsRun - chains0) / (double)n:0.00} passes {(BdvEngine.Dom.Paint.DomFilterStats.PassesRun - passes0) / (double)n:0.00} " +
                              $"alloc {(GC.GetAllocatedBytesForCurrentThread() - alloc0) / (double)n:0} B (filter executor {(BdvEngine.Dom.Paint.DomFilterStats.AllocatedBytes - falloc0) / (double)n:0} B); gen0 GCs {GC.CollectionCount(0) - gen0}; new programs {BdvEngine.Dom.Paint.DomFilterStats.Programs - programs0}");
            if (Environment.GetEnvironmentVariable("BDV_DOM_PROF") == "1") Console.Write(BdvEngine.Dom.DOM.ProfReport(frame));
        }
    },
    title: "dom filter", width: 960, height: 600);

/// <summary>MOTHLIGHT's fx/svg.ts drive() + fx/engine.ts parameters, per frame (a glitch + warp + continuous split).</summary>
sealed class FxDriver
{
    public readonly int ReportAt;
    readonly string _mode;
    readonly List<string> _tears = new();
    long _allocStart;
    public FxDriver(string mode)
    {
        _mode = mode;
        ReportAt = int.TryParse(Environment.GetEnvironmentVariable("FX_FRAMES"), out var n) ? n : 300;
        // the 16 tear maps of fx/svg.ts makeTearMap (canvas snapshots: the same data an <img src=canvas.toDataURL()> shows)
        for (int i = 0; i < 16; i++) _tears.Add(TearMap(i + 1));
        if (mode is "crt" or "both") document.getElementById("ml-root")?.classList.add("crt");
        if (mode is "desk" or "both" && document.querySelector("#ml-screen .ml-os-desk") is HTMLElement desk) desk.style.filter = "url(#mlfx-desk)";
        // "crt" / "none": a 1-px element inside the screen changes colour every frame (the screen's content changes: the CRT re-runs)
        if (mode is "crt" or "none" && document.getElementById("ml-screen") is { } scr)
        {
            _ping = (HTMLElement)document.createElement("div");
            _ping.style.cssText = "position:absolute;left:0;top:0;width:1px;height:1px;z-index:5";
            scr.appendChild(_ping);
        }
    }
    HTMLElement? _ping;

    /// <summary>MOTHLIGHT's fx at the gate's fixed parameters (tools/baselines/dom_filter/fx_actions.mjs does the same in Chrome).</summary>
    public static void Fixed(string fx, string tear)
    {
        if (fx is "crt" or "both") document.getElementById("ml-root")!.classList.add("crt");
        if (fx is "desk" or "both")
        {
            var k = document.getElementById("mlfx-desk")!.children.Cast<Element>().ToList();
            k[0].setAttribute("x", "-374.60"); k[0].setAttribute("y", "-452.80");
            k[2].setAttribute("scale", "22.00");
            k[3].setAttribute("href", tear);
            k[4].setAttribute("scale", "60.00");
            k[6].setAttribute("dx", "3.00"); k[6].setAttribute("dy", "0.00");
            k[9].setAttribute("dx", "-3.00"); k[9].setAttribute("dy", "0.00");
            ((HTMLElement)document.querySelector("#ml-screen .ml-os-desk")!).style.filter = "url(#mlfx-desk)";
        }
    }

    static Func<double> Mulberry(int a) => () =>
    {
        a |= 0; a = a + 0x6D2B79F5 | 0;
        int t = (int)(((uint)(a ^ (int)((uint)a >> 15))) * (uint)(1 | a));
        t = t + (int)(((uint)(t ^ (int)((uint)t >> 7))) * (uint)(61 | t)) ^ t;
        return (uint)(t ^ (int)((uint)t >> 14)) / 4294967296.0;
    };

    static string TearMap(int seed, int rows = 240)
    {
        var c = new Canvas2D(2, rows);
        var img = c.createImageData(2, rows);
        var rnd = Mulberry(seed * 7919 + 13);
        var off = new float[rows];
        int bands = 2 + (int)Math.Floor(rnd() * 5);
        for (int b = 0; b < bands; b++)
        {
            int y0 = (int)Math.Floor(rnd() * rows), h = 1 + (int)Math.Floor(rnd() * rnd() * 34);
            double o = (rnd() < 0.5 ? -1 : 1) * (0.25 + rnd() * 0.75);
            for (int y = y0; y < Math.Min(rows, y0 + h); y++) off[y] = (float)(o * (0.85 + rnd() * 0.15));
        }
        for (int y = 0; y < rows; y++) for (int x = 0; x < 2; x++)
        {
            int j = (y * 2 + x) * 4;
            img.data.Bytes[j] = (byte)Math.Round(127.5 + off[y] * 126); img.data.Bytes[j + 1] = 128; img.data.Bytes[j + 2] = 128; img.data.Bytes[j + 3] = 255;
        }
        c.putImageData(img, 0, 0);
        return BdvEngine.Dom.Paint.ImageRegistry.Snapshot(c);
    }

    /// <summary>toFixed(2) like the TS setAttr cache (strings for the values a frame produces).</summary>
    static string F2(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);

    readonly Dictionary<(Element, string), string> _last = new();
    void Set(Element? e, string k, string v)
    {
        if (e == null) return;
        if (_last.TryGetValue((e, k), out var o) && o == v) return;
        _last[(e, k)] = v;
        e.setAttribute(k, v);
    }

    Element? _wImg, _wDisp, _tImg, _tDisp, _offR, _offB;
    public void Frame(int frame)
    {
        if (_wImg == null && document.getElementById("mlfx-desk") is { } f)
        {
            var kids = f.children.Cast<Element>().ToList();
            _wImg = kids[0]; _wDisp = kids[2]; _tImg = kids[3]; _tDisp = kids[4]; _offR = kids[6]; _offB = kids[9];
            _allocStart = GC.GetAllocatedBytesForCurrentThread();
        }
        if (_ping != null) { _ping.style.background = (frame & 1) == 0 ? "#010101" : "#020202"; return; }
        double t = frame / 60.0;
        const int TILE = 512;
        double warp = 22 + 6 * Math.Sin(t * 5), wx = t * 44, wy = t * 27, split = 3 + 2 * Math.Sin(t * 1.3), splitY = 0.5 * Math.Sin(t * 0.9);
        double tear = 60 * (0.75 + 0.25 * Math.Sin(t * 3));
        int tearIdx = (int)(t * 22);
        Set(_wDisp, "scale", F2(warp));
        double ox = ((wx % TILE) + TILE) % TILE, oy = ((wy % TILE) + TILE) % TILE;
        Set(_wImg, "x", F2(ox - TILE)); Set(_wImg, "y", F2(oy - TILE));
        Set(_tDisp, "scale", F2(tear));
        Set(_tImg, "href", _tears[tearIdx % _tears.Count]);
        Set(_offR, "dx", F2(split)); Set(_offR, "dy", F2(splitY));
        Set(_offB, "dx", F2(-split)); Set(_offB, "dy", F2(-splitY));
    }
}
