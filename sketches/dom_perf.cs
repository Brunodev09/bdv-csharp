#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// BdvEngine.Dom per-frame cost with a game-UI-sized document: ~1.6k elements (400 item slots with icon, count, rarity
// border, hover rule, a CSS-var bar; a scrolling list; text), 20 counters and a bar width changing every frame, a class
// toggled every 10 frames.
//
//   dotnet run -c Release sketches/dom_perf.cs -- --exit-after 300 --size 1600x900 --offscreen --dpr 1 --nostats
using System.Diagnostics;
using BdvEngine;
using BdvEngine.Dom;
using static BdvEngine.Dom.DOM;

var counts = new List<HTMLElement>();
var bars = new List<HTMLElement>();
var slots = new List<HTMLElement>();
int frame = 0;
bool winFrame = false;
double sumTick = 0, sumFlush = 0, sumPaint = 0, sumStyle = 0, sumLayout = 0, maxTotal = 0;
int n = 0;
var sw = new Stopwatch();
var totals = new List<double>();

Sketch.Run(
    setup: w =>
    {
        DOM.paintCanvasBackground = true;
        var st = document.createElement("style");
        st.textContent = """
            :root{--bg:#222126;--ln:#4a4650;--tx:#e6dcc8}
            body{margin:0;background:#3a3530;font:13px Georgia,serif;color:var(--tx)}
            .grid{position:absolute;left:10px;top:10px;display:grid;grid-template-columns:repeat(20,52px);gap:4px}
            .slot{position:relative;width:52px;height:52px;background:var(--bg);border:1px solid var(--ln);box-shadow:inset 0 0 0 1px #1a191d}
            .slot:hover{border-color:#c88a58}
            .slot.r1{border-color:#3e7a4a}.slot.r2{border-color:#3e5e9a}.slot.sel{box-shadow:0 0 0 1px #e6b07a}
            .slot > i{position:absolute;left:8px;top:8px;width:34px;height:34px;background:linear-gradient(135deg,#6a5446,#c88a58);border-radius:4px}
            .slot > b{position:absolute;right:3px;bottom:1px;font:600 12px Georgia;color:#fff;text-shadow:0 1px 0 #000}
            .slot > .bar{position:absolute;left:3px;right:3px;bottom:-1px;height:3px;background:#151418}
            .slot > .bar > u{position:absolute;left:0;top:0;bottom:0;width:calc(var(--f,1)*100%);background:#5ac84a}
            .list{position:absolute;right:10px;top:10px;width:360px;height:600px;overflow:auto;background:rgba(20,19,24,.9);border:1px solid #9a6440}
            .row{display:flex;justify-content:space-between;padding:4px 10px;border-bottom:1px solid #2e2c33}
            .row:nth-child(2n){background:rgba(255,255,255,.03)}
            .win{position:absolute;left:400px;top:120px;width:520px;height:600px;background:linear-gradient(180deg,#2b2a30,#252429);border:1px solid #9a6440;box-shadow:0 0 0 1px #121115,0 8px 28px rgba(0,0,0,.55);padding:12px;display:flex;flex-direction:column;gap:4px;overflow:auto}
            .wrow{display:flex;align-items:center;gap:8px;height:28px;padding:0 8px;background:#2f2e34;border:1px solid #3d3a42}
            .wrow .ic{width:20px;height:20px;background:#6a5446;border-radius:3px}
            .wrow .nm{flex:1;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}
            .wrow .ct{width:40px;text-align:right;font-variant-numeric:tabular-nums}
            .fade{opacity:.5}.glow{filter:drop-shadow(0 0 4px #e8b830)}
            """;
        document.head.appendChild(st);
        var grid = document.createElement("div"); grid.className = "grid";
        for (int i = 0; i < 400; i++)
        {
            var s = document.createElement("div"); s.className = "slot" + (i % 7 == 0 ? " r1" : i % 11 == 0 ? " r2" : "");
            var ic = document.createElement("i");
            var c = document.createElement("b"); c.textContent = (i * 7 % 99 + 1).ToString();
            var bar = document.createElement("div"); bar.className = "bar";
            var fill = document.createElement("u"); bar.appendChild(fill);
            s.append(ic, c, bar);
            grid.appendChild(s);
            counts.Add(c); bars.Add(bar); slots.Add(s);
        }
        document.body.appendChild(grid);
        var list = document.createElement("div"); list.className = "list";
        for (int i = 0; i < 120; i++)
        {
            var row = document.createElement("div"); row.className = "row";
            var a = document.createElement("span"); a.textContent = "Item number " + i;
            var b = document.createElement("span"); b.textContent = (i * 13 % 500).ToString();
            row.append(a, b);
            list.appendChild(row);
        }
        document.body.appendChild(list);
        Console.WriteLine($"elements: {document.querySelectorAll("*").Count}");
    },
    update: (w, dt) =>
    {
        frame++;
        for (int k = 0; k < 20; k++) counts[(frame * 20 + k) % counts.Count].textContent = ((frame + k) % 99).ToString();
        for (int k = 0; k < 20; k++) bars[(frame * 7 + k) % bars.Count].style.setProperty("--f", ((frame + k) % 100 / 100.0).ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (frame % 10 == 0) slots[frame / 10 % slots.Count].classList.toggle("sel");
        // group effects toggling (offscreen layers in the incremental path)
        if (frame % 7 == 0) slots[(frame * 13) % slots.Count].classList.toggle("fade");
        if (frame % 11 == 0) slots[(frame * 17) % slots.Count].classList.toggle("glow");
        // a window opening: 60 rows × 5 elements created in one frame
        if (frame == 150)
        {
            var win = document.createElement("div"); win.className = "win";
            for (int r = 0; r < 60; r++)
            {
                var row = document.createElement("div"); row.className = "wrow";
                var ic = document.createElement("i"); ic.className = "ic";
                var nm = document.createElement("span"); nm.className = "nm"; nm.textContent = "Recruit candidate number " + r + " — Lowell the Brave";
                var ct = document.createElement("span"); ct.className = "ct"; ct.textContent = (r * 37 % 999).ToString();
                row.append(ic, nm, ct);
                win.appendChild(row);
            }
            document.body.appendChild(win);
            winFrame = true;
        }
        else if (winFrame)
        {
            winFrame = false;
            Console.WriteLine($"window open (300 new elements): style {DOM.lastStyleMs:0.###} ms, layout {DOM.lastLayoutMs:0.###} ms, paint {DOM.lastPaintMs:0.###} ms");
        }
        if (frame == 30) BdvEngine.Dom.DOM.ProfReset();
        if (frame > 30)
        {
            n++;
            sumTick += DOM.lastFrameMs; sumStyle += DOM.lastStyleMs; sumLayout += DOM.lastLayoutMs; sumPaint += DOM.lastPaintMs;
            maxTotal = Math.Max(maxTotal, DOM.lastFrameMs + DOM.lastStyleMs + DOM.lastLayoutMs + DOM.lastPaintMs);
            totals.Add(DOM.lastFrameMs + DOM.lastStyleMs + DOM.lastLayoutMs + DOM.lastPaintMs);
        }
        if (frame == 290)
            Console.WriteLine($"avg over {n} frames: tick {sumTick / n:0.###} ms, style {sumStyle / n:0.###} ms, layout {sumLayout / n:0.###} ms, paint {sumPaint / n:0.###} ms → total {(sumTick + sumStyle + sumLayout + sumPaint) / n:0.###} ms (worst {maxTotal:0.###} ms)");
        if (frame == 290)
        {
            totals.Sort();
            Console.WriteLine($"per-frame DOM total: min {totals[0]:0.###} ms, p10 {totals[totals.Count / 10]:0.###}, median {totals[totals.Count / 2]:0.###}, p90 {totals[totals.Count * 9 / 10]:0.###}");
            Console.Write(BdvEngine.Dom.DOM.ProfReport(260));
        }
    },
    hud: w => document.render(),
    title: "dom perf", width: 1600, height: 900);
