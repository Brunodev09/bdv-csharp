#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Canvas ↔ img interop in BdvEngine.Dom (what Delvehold's gfx.ts does with every icon / portrait):
//   1. canvas.toDataURL() → img.src: the img shows the canvas AT THAT MOMENT (snapshot), crisp with image-rendering: pixelated
//   2. a canvas element in the DOM shows live repaints
//   3. ctx.drawImage(img) draws the img's pixels into another canvas
//   4. a broken src fires 'error', a good one 'load'
//
//   dotnet run sketches/dom_canvas_img.cs -- --shot out.png --size 640x360 --offscreen --dpr 1 --nostats
using BdvEngine;
using BdvEngine.Dom;
using static BdvEngine.Dom.DOM;

Canvas2D? live = null;
int frame = 0;

Sketch.Run(
    setup: w =>
    {
        DOM.paintCanvasBackground = true;
        var st = document.createElement("style");
        st.textContent = """
            body{margin:0;background:#2a292e;color:#e6dcc8;font:14px Georgia}
            .row{display:flex;gap:16px;padding:16px;align-items:flex-end}
            img.px,canvas.px{image-rendering:pixelated}
            .cap{font-size:12px;text-align:center;margin-top:4px}
            """;
        document.head.appendChild(st);
        // a 16×16 "icon" painted with the canvas API
        var icon = new Canvas2D(16, 16);
        icon.fillStyle = "#c88a58"; icon.fillRect(2, 2, 12, 12);
        icon.fillStyle = "#2a1a12"; icon.fillRect(5, 5, 6, 6);
        icon.fillStyle = "#f0c898"; icon.fillRect(7, 7, 2, 2);
        string url = icon.toDataURL();
        // repaint after the snapshot: the img keeps the old pixels
        icon.fillStyle = "#3fb8a8"; icon.fillRect(0, 0, 16, 16);

        HTMLElement Fig(Node content, string cap)
        {
            var f = document.createElement("div");
            var c = document.createElement("div"); c.className = "cap"; c.textContent = cap;
            f.append(content, c);
            return f;
        }
        var row = document.createElement("div"); row.className = "row";
        var img1 = (HTMLImageElement)document.createElement("img"); img1.className = "px"; img1.src = url; img1.style.width = img1.style.height = "64px";
        var img2 = (HTMLImageElement)document.createElement("img"); img2.src = url; img2.style.width = img2.style.height = "64px";
        live = new Canvas2D(32, 32);
        var liveEl = HTMLCanvasElement.For(live); liveEl.className = "px"; liveEl.style.width = liveEl.style.height = "64px";
        var copy = new Canvas2D(32, 32);
        var img3 = (HTMLImageElement)document.createElement("img"); img3.src = url;
        string loadLog = "";
        img3.addEventListener("load", () => { copy.drawImage(img3, 0, 0, 32, 32); loadLog += "load "; });
        var bad = (HTMLImageElement)document.createElement("img"); bad.src = "data:image/png;base64,AAAA";
        bad.addEventListener("error", () => { loadLog += "error"; Console.WriteLine("events: " + loadLog); });
        var copyEl = HTMLCanvasElement.For(copy); copyEl.className = "px"; copyEl.style.width = copyEl.style.height = "64px";
        row.append(Fig(img1, "snapshot, pixelated"), Fig(img2, "snapshot, smooth"), Fig(liveEl, "live canvas"), Fig(copyEl, "drawImage(img)"), bad);
        document.body.appendChild(row);
    },
    update: (w, dt) =>
    {
        frame++;
        // the live canvas animates
        live!.fillStyle = "#1c1b20"; live.fillRect(0, 0, 32, 32);
        live.fillStyle = "#e8b830"; live.fillRect(frame % 24, 12, 8, 8);
    },
    hud: w => document.render(),
    title: "dom canvas/img", width: 640, height: 360);
