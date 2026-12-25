#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// The thumb of a styled scroll bar has to follow the content on a page with an opaque background, where only what changed is
// drawn again. The list jumps once and nothing else happens; drawn incrementally it must equal a full repaint
// (tools/check_dom.cs). The window stays small: with more than half of the page changed everything is drawn anyway.
//
//   dotnet run -c Release sketches/dom_thumb.cs -- --shot a.png --frames 40 --size 1600x900 --offscreen --dpr 1 --nostats
using BdvEngine;
using BdvEngine.Dom;
using static BdvEngine.Dom.DOM;

int frame = 0;
Sketch.Run(
    setup: w =>
    {
        var style = document.createElement("style");
        style.textContent = """
            body { margin: 0; background: #4fa8d8; }
            #window { position: fixed; left: 450px; top: 320px; width: 300px; height: 260px; background: rgba(12, 24, 48, .8); }
            #list { height: 100%; overflow-y: scroll; color: #fff; font: 14px Georgia, serif; }
            #list div { height: 40px; }
            #list::-webkit-scrollbar { width: 10px; }
            #list::-webkit-scrollbar-track { background: #222; }
            #list::-webkit-scrollbar-thumb { background: #0f0; }
            """;
        document.head.appendChild(style);
        document.body.innerHTML = "<div id=\"window\"><div id=\"list\">"
            + string.Concat(Enumerable.Range(1, 60).Select(row => $"<div>row {row}</div>")) + "</div></div>";
    },
    update: (w, dt) =>
    {
        if (++frame == 16)
            document.getElementById("list")!.scrollTop = 1200;
    },
    hud: w => document.render(),
    title: "thumb", width: 1600, height: 900);
