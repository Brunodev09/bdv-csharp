#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Canvas2D demo — HTML-canvas painting on the CPU, shown on 3D boards through CanvasTexture.
//
//   dotnet run sketches/canvas2d_demo.cs -- --shot shots/canvas2d_demo.png --size 1600x900
//   tools/bdv-shot sketches/canvas2d_demo.cs out.png --frames 5 --size 1600x900 --start
//
// Left board: a static poster (gradients, pattern, dashes, shadows, text, clip). Right board: repainted every frame
// (a dial with a moving hand) and re-uploaded in place with canvas.Update(). Prints "PAINT <ms>" for the poster
// (the first paint in a process includes JIT warm-up; repaints of the dial take ~20–40 ms).
using BdvEngine;
using CanvasTexture = BdvEngine.Three.CanvasTexture;   // only this type: BdvEngine.Three also has Texture/Vector3/Path…
using System;
using System.Diagnostics;
using System.Numerics;

Canvas2D dial = null!;
Texture dialTex = null!;
double t = 0;

Sketch.Run(
    setup: w =>
    {
        w.Camera.Perspective(fovDegrees: 40);
        w.Camera.Position = new Vector3(0, 0.2f, 7.5f);
        w.Camera.Target = Vector3.Zero;
        w.Environment.Sky = new Vector3(0.12f, 0.13f, 0.16f);

        var sw = Stopwatch.StartNew();
        var poster = Poster(512);
        Console.WriteLine($"PAINT {sw.Elapsed.TotalMilliseconds:F1} ms");
        var posterTex = new CanvasTexture(poster, "canvas_demo_poster") { colorSpace = CanvasTexture.SRGBColorSpace }.ToTexture();
        Board(w, posterTex, "canvas_demo_poster_mat", new Vector3(-1.8f, 0, 0), 0.25f);

        dial = new Canvas2D(512, 512);
        PaintDial(dial, 0);
        dialTex = dial.ToTexture("canvas_demo_dial");
        Board(w, dialTex, "canvas_demo_dial_mat", new Vector3(1.8f, 0, 0), -0.25f);
    },
    update: (w, dt) =>
    {
        t += dt;
        PaintDial(dial, t);
        dial.Update();   // re-uploads into the same Texture object the material already holds
    },
    title: "canvas2d_demo", width: 1600, height: 900);

static void Board(World w, Texture tex, string name, Vector3 pos, float yaw)
{
    var mat = Materials.New(name, Color.White).AsUnlit().WithMaps(map: tex);
    w.Add(Primitives.Plane(3.2f).Mesh, mat).At(pos).RotateEuler(MathF.PI / 2, yaw, 0);
}

static Canvas2D Poster(int s)
{
    var canvas = new Canvas2D(s, s);
    var ctx = canvas.getContext("2d");
    var bg = ctx.createLinearGradient(0, 0, 0, s);
    bg.addColorStop(0, "#1d2b53"); bg.addColorStop(0.6, "#7e2553"); bg.addColorStop(1, "#ff8c42");
    ctx.fillStyle = bg; ctx.fillRect(0, 0, s, s);

    var sun = ctx.createRadialGradient(256, 300, 10, 256, 300, 150);
    sun.addColorStop(0, "rgba(255,236,160,1)"); sun.addColorStop(0.5, "rgba(255,180,90,0.6)"); sun.addColorStop(1, "rgba(255,120,60,0)");
    ctx.fillStyle = sun; ctx.beginPath(); ctx.arc(256, 300, 150, 0, Math.PI * 2); ctx.fill();

    // a checker tile used as a repeating pattern, clipped to a rounded rect
    var tile = new Canvas2D(16, 16);
    tile.fillStyle = "#2b2b3a"; tile.fillRect(0, 0, 16, 16);
    tile.fillStyle = "#3d3d55"; tile.fillRect(0, 0, 8, 8); tile.fillRect(8, 8, 8, 8);
    ctx.save();
    ctx.beginPath(); ctx.roundRect(40, 360, 432, 120, 18); ctx.clip();
    ctx.fillStyle = ctx.createPattern(tile, "repeat")!; ctx.fillRect(0, 0, s, s);
    ctx.restore();

    // hills with a soft shadow
    ctx.save();
    ctx.shadowColor = "rgba(0,0,0,0.5)"; ctx.shadowBlur = 12; ctx.shadowOffsetY = 4;
    ctx.fillStyle = "#264d2b";
    ctx.beginPath(); ctx.moveTo(0, 360);
    ctx.bezierCurveTo(120, 280, 200, 330, 300, 320); ctx.quadraticCurveTo(420, 300, 512, 350);
    ctx.lineTo(512, 370); ctx.lineTo(0, 370); ctx.closePath(); ctx.fill();
    ctx.restore();

    // dashed orbit and stars
    ctx.setLineDash(10, 6); ctx.lineWidth = 2; ctx.strokeStyle = "rgba(255,255,255,0.55)";
    ctx.beginPath(); ctx.ellipse(256, 300, 200, 70, -0.15, 0, Math.PI * 2); ctx.stroke();
    ctx.setLineDash();
    uint seed = 7;
    for (int i = 0; i < 60; i++)
    {
        seed = seed * 1664525 + 1013904223; double x = seed / 4294967296.0 * s;
        seed = seed * 1664525 + 1013904223; double y = seed / 4294967296.0 * 220;
        ctx.fillStyle = $"rgba(255,255,255,{0.3 + (i % 5) * 0.14})";
        ctx.beginPath(); ctx.arc(x, y, 0.8 + (i % 3) * 0.5, 0, Math.PI * 2); ctx.fill();
    }

    ctx.font = "bold 44px Georgia"; ctx.textAlign = "center"; ctx.textBaseline = "middle";
    ctx.lineWidth = 6; ctx.lineJoin = "round"; ctx.strokeStyle = "#1d2b53"; ctx.strokeText("Canvas2D", 256, 420);
    ctx.fillStyle = "#ffe9a8"; ctx.fillText("Canvas2D", 256, 420);
    ctx.font = "16px Helvetica"; ctx.fillStyle = "#c9c9e0";
    ctx.fillText("Chrome-faithful CPU canvas", 256, 458);
    return canvas;
}

static void PaintDial(Canvas2D ctx, double t)
{
    ctx.resetTransform();
    ctx.fillStyle = "#f4f1e8"; ctx.fillRect(0, 0, 512, 512);
    ctx.translate(256, 256);
    var ring = ctx.createConicGradient(-Math.PI / 2, 0, 0);
    ring.addColorStop(0, "#e74c3c"); ring.addColorStop(0.33, "#f1c40f"); ring.addColorStop(0.66, "#2ecc71"); ring.addColorStop(1, "#e74c3c");
    ctx.lineWidth = 26; ctx.strokeStyle = ring;
    ctx.beginPath(); ctx.arc(0, 0, 190, 0, Math.PI * 2); ctx.stroke();
    ctx.strokeStyle = "#333"; ctx.lineCap = "round";
    for (int i = 0; i < 60; i++)
    {
        ctx.save(); ctx.rotate(i * Math.PI / 30);
        ctx.lineWidth = i % 5 == 0 ? 5 : 2;
        ctx.beginPath(); ctx.moveTo(0, -160); ctx.lineTo(0, i % 5 == 0 ? -136 : -148); ctx.stroke();
        ctx.restore();
    }
    ctx.save(); ctx.rotate(t * 1.2);
    ctx.shadowColor = "rgba(0,0,0,0.35)"; ctx.shadowBlur = 6; ctx.shadowOffsetX = 3; ctx.shadowOffsetY = 3;
    ctx.fillStyle = "#c0392b"; ctx.beginPath(); ctx.moveTo(-8, 20); ctx.lineTo(0, -150); ctx.lineTo(8, 20); ctx.closePath(); ctx.fill();
    ctx.restore();
    ctx.fillStyle = "#222"; ctx.beginPath(); ctx.arc(0, 0, 12, 0, Math.PI * 2); ctx.fill();
    ctx.font = "bold 28px Helvetica"; ctx.textAlign = "center"; ctx.textBaseline = "alphabetic";
    ctx.fillText($"{t:F2} s", 0, 80);
    ctx.resetTransform();
}
