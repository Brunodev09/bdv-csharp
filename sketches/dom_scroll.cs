#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [scroll] Composited scrolling (Painter.Nodes.cs, DomGpu.Tiles.cs): a browser-like window — a fixed address bar and tab
// strip over a scroller (position: absolute; inset; overflow: auto, styled scrollbars) holding a long page with a sticky
// header, a sticky side panel, animating badges (opacity / transform / colour), drop-shadow and opacity layers, a rounded
// overflow clip, an absolutely positioned ribbon, a nested scroller and a backdrop-filter bar. The script scrolls the page
// and the nested scroller every frame (scrollTop, scrollBy, scrollTo), changes content mid-scroll, adds a row, resizes the
// window. Drawn incrementally (translation nodes, tiles, damage rects) it must equal a full repaint (tools/check_dom.cs;
// `--frames` picks the moment).
//
//   dotnet run -c Release sketches/dom_scroll.cs -- --shot a.png --frames 60 --fixed-dt 0.016667 --size 1600x900 --offscreen --dpr 2 --nostats
using BdvEngine;
using BdvEngine.Dom;
using static BdvEngine.Dom.DOM;

int frame = 0, dir = 1, ndir = 1;
HTMLElement? vp = null, nested = null, note = null, list = null, win = null;

Sketch.Run(
    setup: w =>
    {
        DOM.paintCanvasBackground = true;
        var st = document.createElement("style");
        st.textContent = """
            body{margin:0;font:14px Georgia,serif;color:#e6dcc8;background:#1d2430}
            .win{position:absolute;left:60px;top:40px;width:1300px;height:780px;overflow:hidden;border-radius:10px;background:#f4f1ea;color:#222;box-shadow:0 10px 30px rgba(0,0,0,.5)}
            .tabs{position:absolute;left:0;right:0;top:0;height:34px;background:#2c2f3a;display:flex;gap:4px;padding:4px 8px;box-sizing:border-box}
            .tab{background:#454a5a;color:#ddd;border-radius:6px 6px 0 0;padding:4px 14px;font-size:12px}
            .bar{position:absolute;left:0;right:0;top:34px;height:36px;background:#e2ddd2;border-bottom:1px solid #b9b2a4;padding:8px 12px;box-sizing:border-box;font:13px monospace}
            .vp{position:absolute;left:0;right:0;top:70px;bottom:0;overflow:auto}
            .vp::-webkit-scrollbar{width:10px;height:10px}
            .vp::-webkit-scrollbar-track{background:#ddd6c8}
            .vp::-webkit-scrollbar-thumb{background:#8a8170;border-radius:5px}
            .top{position:sticky;top:0;z-index:30;background:#3b2f4a;color:#f0e6ff;padding:10px 16px;font-weight:bold;box-shadow:0 2px 6px rgba(0,0,0,.3)}
            .page{display:flex;gap:16px;padding:16px}
            .side{position:sticky;top:50px;align-self:flex-start;width:200px;background:#e9e2d4;border-radius:8px;padding:10px}
            .main{flex:1;display:grid;grid-template-columns:repeat(3,1fr);gap:14px;position:relative}
            .card{position:relative;height:150px;border-radius:10px;background:linear-gradient(135deg,#fff,#e8dcc4);padding:12px;box-shadow:0 3px 8px rgba(0,0,0,.25)}
            .card.glow{filter:drop-shadow(0 0 6px rgba(200,120,0,.8))}
            .card.dim{opacity:.6}
            .card.round{overflow:hidden}
            .card.round .stripe{position:absolute;left:-20px;right:-20px;top:60px;height:40px;background:repeating-linear-gradient(90deg,#c33 0 20px,#fc3 20px 40px);transform:rotate(-8deg)}
            .badge{position:absolute;right:10px;top:10px;padding:2px 8px;border-radius:9px;background:#c22;color:#fff;font-size:11px}
            .pulse{animation:pulse 1.2s ease-in-out infinite}
            @keyframes pulse{50%{opacity:.35}}
            .spin{animation:spin 2s linear infinite;display:inline-block}
            @keyframes spin{to{transform:rotate(360deg)}}
            .hue{animation:hue 1.5s linear infinite}
            @keyframes hue{50%{background:#26c}}
            .ribbon{position:absolute;left:-6px;top:200px;background:#1a7;color:#fff;padding:4px 10px;z-index:5}
            .nested{height:220px;overflow:auto;background:#fffaf0;border:1px solid #c9bfa8;border-radius:6px;grid-column:span 2}
            .nested::-webkit-scrollbar{width:8px}
            .nested::-webkit-scrollbar-thumb{background:#a99;border-radius:4px}
            .nested .row{padding:8px 12px;border-bottom:1px solid #eee4d2}
            .frost{position:sticky;bottom:0;padding:10px 16px;background:rgba(255,255,255,.4);backdrop-filter:blur(4px);color:#222}
            """;
        document.head.appendChild(st);
        var cards = new System.Text.StringBuilder();
        for (int i = 0; i < 36; i++)
        {
            string cls = (i % 7) switch { 1 => "card glow", 3 => "card dim", 5 => "card round", _ => "card" };
            string badge = (i % 4) switch { 0 => "<span class=\"badge pulse\">HOT</span>", 2 => "<span class=\"badge hue\">NEW</span>", _ => "" };
            string extra = i % 5 == 4 ? "<span class=\"spin\">✦</span>" : "";
            string stripe = i % 7 == 5 ? "<div class=\"stripe\"></div>" : "";
            cards.Append($"<div class=\"{cls}\" id=\"c{i}\"><b>Game {i + 1}</b>{badge}<p>Moth table {i * 7 % 13} {extra}</p>{stripe}</div>");
            if (i == 7)
            {
                cards.Append("<div class=\"nested\" id=\"nested\">");
                for (int r = 0; r < 30; r++) cards.Append($"<div class=\"row\">Wager {r + 1}: {(r * 37 % 500) + 10} BTC on the moon wheel</div>");
                cards.Append("</div>");
            }
        }
        document.body.innerHTML = $"""
            <div class="win" id="win">
              <div class="tabs"><span class="tab">Glimmer</span><span class="tab">Pinebank</span></div>
              <div class="bar">veil://glimmer.moth/lobby</div>
              <div class="vp" id="vp">
                <div class="top">Glimmer Casino — lobby</div>
                <div class="page">
                  <div class="side"><b>Filters</b><p>Slots</p><p>Tables</p><p id="note">Live</p></div>
                  <div class="main" id="list"><div class="ribbon">New this week</div>{cards}</div>
                </div>
                <div class="frost">frosted footer</div>
              </div>
            </div>
            <div style="position:absolute;left:1380px;top:40px;width:200px;height:300px;background:#2b2a30;padding:10px">another window</div>
            """;
        vp = (HTMLElement)document.getElementById("vp")!;
        nested = (HTMLElement)document.getElementById("nested")!;
        note = (HTMLElement)document.getElementById("note")!;
        list = (HTMLElement)document.getElementById("list")!;
        win = (HTMLElement)document.getElementById("win")!;
    },
    update: (w, dt) =>
    {
        frame++;
        // the page: 13 px a frame, bouncing; now and then scrollBy / scrollTo
        double y = vp!.scrollTop + 13 * dir;
        if (y > 1500) dir = -1; else if (y < 0) dir = 1;
        if (frame % 23 == 0) vp.scrollBy(0, 40);
        else if (frame == 140) vp.scrollTo(0, 300);
        else vp.scrollTop = y;
        // the nested scroller: 7 px a frame, bouncing
        double ny = nested!.scrollTop + 7 * ndir;
        if (ny > 600) ndir = -1; else if (ny < 0) ndir = 1;
        nested.scrollTop = ny;
        if (frame % 9 == 0) note!.textContent = "Live " + frame;
        if (frame == 50) ((HTMLElement)document.getElementById("c4")!).querySelector("p")!.textContent = "changed mid-scroll";
        if (frame == 70)
        {
            var d = document.createElement("div"); d.className = "card glow"; d.innerHTML = "<b>Added</b><p>a new row</p>";
            list!.insertBefore(d, list.children[3]);
        }
        if (frame == 90) win!.style.height = "720px";
        if (frame == 110) win!.style.left = "80px";
    },
    hud: w => document.render(),
    title: "scroll", width: 1600, height: 900);
