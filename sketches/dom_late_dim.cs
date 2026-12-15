#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [lx-damage] Modal dims that appear after the first paint: a full-window rgba(…, .5) backdrop with a dialog (new element
// inside a window), a full-screen one at the root (new element, above the page, under a moving film grain), an existing
// full-screen element restyled from transparent to translucent and then changed, and a 3000 px spread box-shadow "dim".
// Drawn incrementally (damage rects, retained root raster, the overlay cut) they must equal a full repaint
// (tools/check_dom.cs; `--frames` picks the moment: 30 … 165): also a backdrop-filter dim and one fading in from opacity 0.
//
//   dotnet run -c Release sketches/dom_late_dim.cs -- --shot a.png --frames 50 --fixed-dt 0.016667 --size 1600x900 --offscreen --dpr 2 --nostats
using BdvEngine;
using BdvEngine.Dom;
using static BdvEngine.Dom.DOM;

int frame = 0;
HTMLElement? win = null, tint = null, grain = null, counter = null, root = null;

Sketch.Run(
    setup: w =>
    {
        DOM.paintCanvasBackground = true;
        var st = document.createElement("style");
        st.textContent = """
            body{margin:0;font:14px Georgia,serif;color:#e6dcc8;background:#202a36}
            .win{position:absolute;left:120px;top:80px;width:900px;height:600px;overflow:hidden;border-radius:8px;background:#f4f1ea;color:#222;box-shadow:0 10px 30px rgba(0,0,0,.5)}
            .win p{margin:10px 16px}
            .dim{position:absolute;inset:0;background:rgba(0,0,0,.5);display:flex;align-items:center;justify-content:center}
            .dlg{width:360px;padding:18px;background:#fff;color:#111;border-radius:6px;box-shadow:0 8px 24px rgba(0,0,0,.4)}
            .rootdim{position:fixed;inset:0;z-index:500;background:rgba(40,0,0,.5);display:flex;align-items:center;justify-content:center}
            .tint{position:fixed;inset:0;z-index:400;background:transparent;pointer-events:none}
            .grain{position:fixed;inset:0;z-index:1000;pointer-events:none;opacity:.06;background:repeating-linear-gradient(45deg,#fff 0 1px,transparent 1px 4px)}
            .spread{position:absolute;left:1200px;top:300px;width:200px;height:120px;border-radius:10px;background:#fff;color:#111;box-shadow:0 0 0 3000px rgba(0,0,0,.5);z-index:600}
            .bdim{position:absolute;inset:0;background:rgba(0,0,0,.5);backdrop-filter:blur(3px);display:flex;align-items:center;justify-content:center}
            .fdim{position:fixed;inset:0;z-index:700;background:rgba(0,0,30,.5);animation:fade .2s ease-out;display:flex;align-items:center;justify-content:center}
            @keyframes fade{from{opacity:0}}
            .pulse{animation:pulse 1s ease-in-out infinite}
            @keyframes pulse{50%{opacity:.4}}
            """;
        document.head.appendChild(st);
        document.body.innerHTML = """
            <div class="win" id="win"><p><b>Veil</b> — a page</p><p class="pulse">loading…</p><p>count <span id="counter">0</span></p>
              <p style="height:300px;background:linear-gradient(#ddd,#bbb)"></p></div>
            <div style="position:absolute;left:1100px;top:80px;width:400px;height:200px;background:#2b2a30;padding:10px">another window</div>
            <div class="tint" id="tint"></div>
            <div class="grain" id="grain"></div>
            """;
        win = (HTMLElement)document.getElementById("win")!;
        tint = (HTMLElement)document.getElementById("tint")!;
        grain = (HTMLElement)document.getElementById("grain")!;
        counter = (HTMLElement)document.getElementById("counter")!;
        root = document.body;
    },
    update: (w, dt) =>
    {
        frame++;
        if (frame % 5 == 0) counter!.textContent = frame.ToString();
        if (frame % 4 == 0) grain!.style.backgroundPosition = (frame * 7 % 23) + "px " + (frame * 3 % 17) + "px";
        if (frame == 20)
        {
            var d = document.createElement("div"); d.className = "dim";
            d.innerHTML = "<div class=\"dlg\"><b>New Identity</b><p>Close all tabs and start a new session?</p></div>";
            win!.appendChild(d);
        }
        if (frame == 40)
        {
            var d = document.createElement("div"); d.className = "rootdim";
            d.innerHTML = "<div class=\"dlg\"><b>Log out</b><p>Are you sure?</p></div>";
            root!.appendChild(d);
        }
        if (frame == 45) root!.removeChild(root.lastElementChild!);
        if (frame == 60) tint!.style.background = "rgba(0,0,40,.5)";
        if (frame == 80) tint!.style.background = "rgba(0,40,0,.3)";
        if (frame == 85) tint!.style.background = "transparent";
        if (frame == 120)
        {   // a backdrop-filter dim inside the window (Tor Browser's frosted modal)
            var d = document.createElement("div"); d.className = "bdim";
            d.innerHTML = "<div class=\"dlg\"><b>Frosted</b><p>backdrop-filter dim</p></div>";
            win!.appendChild(d);
        }
        if (frame == 140)
        {   // a full-screen dim fading in (an opacity animation from 0)
            var d = document.createElement("div"); d.className = "fdim";
            d.innerHTML = "<div class=\"dlg\"><b>Fading</b><p>opacity animation from 0</p></div>";
            root!.appendChild(d);
        }
        if (frame == 100)
        {
            var d = document.createElement("div"); d.className = "spread"; d.textContent = "spread dim";
            root!.appendChild(d);
        }
    },
    hud: w => document.render(),
    title: "late dim", width: 1600, height: 900);
