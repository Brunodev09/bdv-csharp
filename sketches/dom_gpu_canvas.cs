#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// GPU canvas test (tools/check_dom_gpu_canvas.cs runs it on WebGPU and OpenGL): canvas.getGpuContext() — a <canvas> whose
// drawing buffer is an engine RenderTexture, painted by the DOM with no CPU copy.
//
//   dotnet run sketches/dom_gpu_canvas.cs -- --mode pixels --shot out.png --size 1280x720 --offscreen --dpr 1 --nostats
//   dotnet run sketches/dom_gpu_canvas.cs -- --mode perf --size 1600x900 --offscreen --dpr 1 --nostats
//
// --mode pixels: two identical scenes side by side. Left (x < 640): 16 cases with GPU canvases drawn by FullscreenPasses;
// right: the same page with 2D canvases holding the same pixels (read back once with gpu.snapshot()). Same CSS, so every
// cell must match the other side pixel for pixel: paint order, z-index, opacity, transforms, blend modes, filters,
// border-radius, object-fit, a cached opacity group whose canvas changes after its first paint, a drawing-buffer resize,
// float / opaque / straight-alpha / top-down textures, a canvas made by a component (ref + layout effect).
// Prints "GPUCANVAS cell <name> x y w h" for the gate, and the orientation probes.
// --mode perf: 6 animated 960x540 GPU canvases (CSS 1600x900, stacked with opacity) for 120 frames: readbacks per frame
// (must be 0), CPU of content + DOM per frame, GPU of content + DOM per frame (one GpuTimer from the first content pass to the
// end of the DOM pass); then the same through the interim path (ReadPixels into a 2D canvas + the DOM's upload).
using BdvEngine;
using BdvEngine.Dom;
using BdvEngine.Dom.Components;
using System.Diagnostics;
using static BdvEngine.Dom.DOM;
using static BdvEngine.Dom.Components.Html;
using static BdvEngine.Dom.Components.Hooks;

var cli = Environment.GetCommandLineArgs();
string mode = Array.IndexOf(cli, "--mode") is int mi && mi >= 0 ? cli[mi + 1] : "pixels";
int frame = 0;

// the content: premultiplied colour waves, a translucent left edge, an additive ring (rgb > a, kept in 8 bits), and a red
// marker in the picture's top-left corner (v_uv.y is up: row 0 of the drawing buffer is the bottom, like WebGL)
const string PatternFrag = """
    uniform float uT; uniform float uGain; in vec2 v_uv; out vec4 fragColor;
    void main() {
        vec2 p = v_uv;
        float a = clamp(0.25 + 0.75 * p.x, 0.0, 1.0) * (0.55 + 0.45 * p.y);
        vec3 c = 0.5 + 0.5 * cos(6.2831 * (vec3(p.x, p.y * 1.3, p.x * 0.7 + p.y) + vec3(0.0, 0.33, 0.67) + uT));
        float ring = smoothstep(0.035, 0.0, abs(length((p - 0.5) * vec2(1.5, 1.0)) - 0.3));
        vec4 o = vec4(c * a, a) + vec4(0.55, 0.28, 0.08, 0.0) * ring;
        if (p.x < 0.18 && p.y > 0.78) o = vec4(0.9, 0.05, 0.05, 1.0);
        fragColor = o * vec4(vec3(uGain), 1.0);
    }
    """;
// straight-alpha content (premultipliedAlpha: false): the same colours, not multiplied by alpha
const string StraightFrag = """
    uniform float uT; in vec2 v_uv; out vec4 fragColor;
    void main() {
        vec2 p = v_uv;
        float a = clamp(0.25 + 0.75 * p.x, 0.0, 1.0) * (0.55 + 0.45 * p.y);
        vec3 c = 0.5 + 0.5 * cos(6.2831 * (vec3(p.x, p.y * 1.3, p.x * 0.7 + p.y) + vec3(0.0, 0.33, 0.67) + uT));
        fragColor = vec4(c, a);
    }
    """;

FullscreenPass? pattern = null, straight = null;
var gpus = new List<(string Name, GpuCanvasContext Ctx, Action<GpuCanvasContext> Draw)>();
var refs = new Dictionary<string, HTMLCanvasElement>();
var compRef = new Ref<HTMLCanvasElement>();
GpuCanvasContext? compCtx = null;
RenderTexture? hdr = null;
Texture? topDown = null;
byte[]? topDownPx = null;
const int TW = 40, TH = 30;

void Pattern(GpuCanvasContext g, float t, float gain = 1) => pattern!.Set("uT", t).Set("uGain", gain).Draw(g.target);

// ── perf mode state ──
var perfCtx = new List<GpuCanvasContext>();
var perf2d = new List<(HTMLCanvasElement El, RenderTexture Rt)>();
var frameMs = new List<double>();
var domGpu = new GpuTimer(60);
long rb0 = 0;
string perfPhase = "gpu";
var perfSw = new Stopwatch();
var results = new List<string>();

Sketch.Run(setup: w =>
{
    DOM.paintCanvasBackground = true;
    pattern = new FullscreenPass("gc_pattern", PatternFrag);
    straight = new FullscreenPass("gc_straight", StraightFrag);
    if (mode == "perf") { SetupPerf(); return; }

    var st = document.createElement("style");
    st.textContent = """
        html, body { margin: 0; background: #1b1d22; }
        .scene { position: absolute; top: 0; width: 640px; height: 720px; overflow: hidden; font: 11px Georgia; color: #e8e2d4;
                 background: repeating-linear-gradient(45deg, #3c414c 0 9px, #2b2f37 9px 18px); }
        #L { left: 0; } #R { left: 640px; }
        .cell { position: absolute; width: 150px; height: 165px; }
        .cell > b { position: absolute; left: 4px; bottom: 2px; font-weight: normal; }
        canvas { display: block; position: absolute; left: 15px; top: 15px; }
        .scaled { width: 120px; height: 80px; }
        .pix { width: 120px; height: 90px; image-rendering: pixelated; }
        .under { position: absolute; left: 5px; top: 30px; width: 90px; height: 70px; background: #c03030; z-index: 1; }
        .zc { z-index: 2; }
        .over { position: absolute; left: 70px; top: 55px; width: 75px; height: 60px; background: rgba(40, 140, 255, .55); z-index: 3; }
        .op { opacity: .5; }
        .group { position: absolute; left: 0; top: 0; width: 150px; height: 140px; opacity: .6; }
        .group > i { position: absolute; left: 30px; top: 100px; font-style: normal; font-size: 14px; color: #fff; }
        .tr { transform: rotate(8deg) scale(.9); }
        .bl { mix-blend-mode: screen; }
        .bg-w { position: absolute; left: 10px; top: 10px; width: 130px; height: 100px; background: linear-gradient(90deg, #602060, #206060); }
        .fl { filter: blur(1.5px) drop-shadow(4px 4px 3px rgba(0, 0, 0, .8)); border-radius: 14px; }
        .fit { width: 130px; height: 60px; object-fit: contain; object-position: 30% 50%; background: #445; }
        .rnd { border-radius: 20px 6px; }
        .big { width: 120px; height: 90px; }
        """;
    document.head.appendChild(st);
    foreach (var side in new[] { "L", "R" })
    {
        var sc = document.createElement("div"); sc.id = side; sc.className = "scene";
        document.body.appendChild(sc);
    }

    // the cells: (name, column, row, build: side → the canvas element placed in the cell)
    int ci = 0;
    HTMLElement Cell(string side, string name)
    {
        int idx = side == "L" ? ci : ci;
        var c = document.createElement("div"); c.className = "cell";
        c.style.left = (idx % 4) * 160 + 5 + "px"; c.style.top = (idx / 4) * 178 + 4 + "px";
        var lab = document.createElement("b"); lab.textContent = name; c.appendChild(lab);
        document.getElementById(side)!.appendChild(c);
        if (side == "L") Console.WriteLine($"GPUCANVAS cell {name} {(idx % 4) * 160 + 5} {(idx / 4) * 178 + 4} 150 165");
        return c;
    }
    HTMLCanvasElement NewCanvas(HTMLElement cell, int cw, int ch, string cls = "")
    {
        var el = (HTMLCanvasElement)document.createElement("canvas");
        el.width = cw; el.height = ch;
        if (cls != "") el.className = cls;
        cell.appendChild(el);
        return el;
    }
    // a case: the left side gets a GPU canvas drawn by `draw`, the right side a 2D canvas (filled from the snapshot later)
    void Case(string name, int cw, int ch, string cls, Action<GpuCanvasContext> draw, GpuCanvasOptions? o = null, Action<HTMLElement, HTMLCanvasElement>? decorate = null)
    {
        var cl = Cell("L", name); var cr = Cell("R", name);
        var gl = NewCanvas(cl, cw, ch, cls); var g2 = NewCanvas(cr, cw, ch, cls);
        decorate?.Invoke(cl, gl); decorate?.Invoke(cr, g2);
        gpus.Add((name, gl.getGpuContext(o), draw));
        refs[name] = g2;
        ci++;
    }
    Case("exact 1:1", 120, 80, "", g => Pattern(g, 0.1f));
    Case("scaled x2", 60, 40, "scaled", g => Pattern(g, 0.2f));
    Case("pixelated", 30, 22, "pix", g => Pattern(g, 0.3f));
    Case("z-order", 100, 70, "zc", g => Pattern(g, 0.4f), decorate: (cell, el) =>
    {
        var u = document.createElement("div"); u.className = "under"; cell.insertBefore(u, el);
        var ov = document.createElement("div"); ov.className = "over"; cell.appendChild(ov);
    });
    Case("opacity .5", 120, 80, "op", g => Pattern(g, 0.5f));
    Case("cached group", 120, 80, "", g => Pattern(g, 0.6f), decorate: (cell, el) =>
    {
        var grp = document.createElement("div"); grp.className = "group";
        cell.insertBefore(grp, el); grp.appendChild(el);
        var t = document.createElement("i"); t.textContent = "group .6"; grp.appendChild(t);
    });
    Case("transform", 120, 80, "tr", g => Pattern(g, 0.7f));
    Case("blend screen", 120, 80, "bl", g => Pattern(g, 0.8f), decorate: (cell, el) => { var bgw = document.createElement("div"); bgw.className = "bg-w"; cell.insertBefore(bgw, el); });
    Case("filter+radius", 120, 80, "fl", g => Pattern(g, 0.9f));
    Case("object-fit", 120, 80, "fit", g => Pattern(g, 1.0f));
    Case("float→rgba8", 120, 80, "rnd", g =>
    {
        // an Rgba16f render texture with values up to 1.6 shown through an Rgba8 canvas: clamped + rounded like an RGBA8 buffer
        hdr ??= new RenderTexture("gc_hdr", 120, 80, RenderTextureFormat.Rgba16f);
        pattern!.Set("uT", 1.1f).Set("uGain", 1.6f).Draw(hdr);
        g.setTexture(hdr);
    });
    Case("alpha:false", 120, 80, "", g => Pattern(g, 1.2f), new GpuCanvasOptions { alpha = false });
    Case("straight", 120, 80, "", g => straight!.Set("uT", 1.3f).Draw(g.target), new GpuCanvasOptions { premultipliedAlpha = false });
    Case("top-down tex", TW, TH, "big", g =>
    {
        // an image-made texture (row 0 = the top), premultiplied, red marker top-left
        topDownPx = new byte[TW * TH * 4];
        for (int y = 0; y < TH; y++)
            for (int x = 0; x < TW; x++)
            {
                int i = (y * TW + x) * 4;
                byte a = (byte)(120 + x * 3);
                topDownPx[i] = (byte)(x * 6 * a / 255); topDownPx[i + 1] = (byte)(y * 8 * a / 255); topDownPx[i + 2] = (byte)(200 * a / 255); topDownPx[i + 3] = a;
                if (x < 8 && y < 6) { topDownPx[i] = 230; topDownPx[i + 1] = 10; topDownPx[i + 2] = 10; topDownPx[i + 3] = 255; }
            }
        topDown ??= Texture.Create("gc_topdown", TW, TH, topDownPx, new TextureOptions { Srgb = false, Smooth = true, Mipmaps = false, Anisotropy = 1, Wrap = TextureWrap.Clamp });
        g.setTexture(topDown, TextureRows.TopDown);
    });
    // a component's canvas: Canvas(new() { Ref = r, Width, Height }) + getGpuContext in a layout effect
    {
        var cl = Cell("L", "component ref"); var cr = Cell("R", "component ref");
        var mount = document.createElement("div"); cl.appendChild(mount);
        static VNode View(Ref<HTMLCanvasElement> r) => Canvas(new() { Ref = r, Width = 120, Height = 80, Class = "rnd" });
        Render(C(() =>
        {
            UseLayoutEffect(() => { compCtx = compRef.Current!.getGpuContext(); }, []);
            return View(compRef);
        }), mount);
        Flush();
        gpus.Add(("component ref", compCtx!, g => Pattern(g, 1.5f)));
        refs["component ref"] = NewCanvas(cr, 120, 80, "rnd");
        ci++;
    }
    Case("resize 40→120", 40, 30, "", g => Pattern(g, 1.6f));
},
update: (w, dt) =>
{
    frame++;
    if (mode == "perf") { perfSw.Restart(); domGpu.Begin(); UpdatePerf(); return; }
    if (frame == 3)
        foreach (var (_, g, draw) in gpus) draw(g);   // first content (painted at least once before the change below)
    if (frame == 8)
    {
        // after the first paints: new content in the cached group (its layer must refresh), a drawing-buffer resize
        var grp = gpus.First(c => c.Name == "cached group"); Pattern(grp.Ctx, 0.65f, 0.9f);
        var rs = gpus.First(c => c.Name == "resize 40→120");
        rs.Ctx.canvas.setAttribute("width", "120"); rs.Ctx.canvas.height = 80;
        refs["resize 40→120"].width = 120; refs["resize 40→120"].height = 80;
        Pattern(rs.Ctx, 1.65f);
    }
    if (frame == 12)
    {
        long rb = GfxContext.Readbacks;
        foreach (var (name, g, _) in gpus)
        {
            var snap = g.snapshot();
            var r = refs[name];
            if (r.width != snap.width || r.height != snap.height) { r.width = snap.width; r.height = snap.height; }
            var c2 = r.getContext("2d");
            snap.PremultipliedPixels.CopyTo(c2.PremultipliedPixels, 0);
            c2.Invalidate();
            // drawImage(gpuCanvas) into a 2D canvas: the same pixels (the reverse direction)
            if (name == "exact 1:1")
            {
                var thumb = new Canvas2D(120, 80);
                thumb.drawImage(g.canvas, 0, 0);
                int diff = 0;
                for (int i = 0; i < thumb.PremultipliedPixels.Length; i++) diff = Math.Max(diff, Math.Abs(thumb.PremultipliedPixels[i] - snap.PremultipliedPixels[i]));
                Console.WriteLine($"GPUCANVAS drawImage(gpuCanvas) maxdiff {diff}");
                Console.WriteLine($"GPUCANVAS toDataURL {(g.canvas.toDataURL().Length > 0 ? "ok" : "empty")}");
            }
        }
        Console.WriteLine($"GPUCANVAS snapshot readbacks {GfxContext.Readbacks - rb}");
        // orientation probes (absolute, not relative to the reference): the red marker is the picture's top-left
        var s0 = gpus[0].Ctx.snapshot().PremultipliedPixels;
        Console.WriteLine($"GPUCANVAS probe top-left {s0[0]},{s0[1]},{s0[2]},{s0[3]} bottom-left {s0[(79 * 120) * 4]},{s0[(79 * 120) * 4 + 1]},{s0[(79 * 120) * 4 + 2]}");
        Console.WriteLine($"GPUCANVAS isWebGLSurface {gpus[0].Ctx.canvas.isWebGLSurface} gpuContext {(gpus[0].Ctx.canvas.gpuContext == gpus[0].Ctx ? "same" : "other")} size {gpus[1].Ctx.drawingBufferWidth}x{gpus[1].Ctx.drawingBufferHeight}");
    }
    if (frame == 16) rb0 = GfxContext.Readbacks;
    if (frame == 24)
    {
        Console.WriteLine($"GPUCANVAS readbacks frames 16-24 {GfxContext.Readbacks - rb0}");
        Console.WriteLine("GPUCANVAS report");
    }
},
hud: w => { if (mode != "perf") document.render(); else HudPerf(); });

// ── perf ─────────────────────────────────────────────────────────────────────────────────────────────────────────────

void SetupPerf()
{
    var st = document.createElement("style");
    st.textContent = """
        html, body { margin: 0; background: #101114; }
        canvas { position: absolute; left: 0; top: 0; width: 1600px; height: 900px; }
        .o { opacity: .35; }
        .hud { position: absolute; left: 20px; top: 20px; font: 16px Georgia; color: #ddd; z-index: 9; }
        """;
    document.head.appendChild(st);
    for (int i = 0; i < 6; i++)
    {
        var el = (HTMLCanvasElement)document.createElement("canvas");
        el.width = 960; el.height = 540;
        if (i > 0) el.className = "o";
        document.body.appendChild(el);
        perfCtx.Add(el.getGpuContext());
    }
    var hud = document.createElement("div"); hud.className = "hud"; hud.textContent = "GPU canvas perf"; document.body.appendChild(hud);
}

void UpdatePerf()
{
    float t = frame * 0.01f;
    if (perfPhase == "gpu")
    {
        for (int i = 0; i < perfCtx.Count; i++) Pattern(perfCtx[i], t + i * 0.1f);
    }
    else
    {
        // the interim path (what MOTHLIGHT's gfx port does without this API): render, read back into the 2D canvas, the DOM
        // uploads it
        foreach (var (el, rt) in perf2d)
        {
            pattern!.Set("uT", t).Set("uGain", 1f).Draw(rt);
            var f = rt.ReadPixels();
            var c = el.getContext("2d");
            var dst = c.PremultipliedPixels;
            int row = rt.Width * 4, h = rt.Height;
            for (int y = 0; y < h; y++)
            {
                int si = (h - 1 - y) * row, di = y * row;
                for (int k = 0; k < row; k++) { float v = f[si + k]; dst[di + k] = v <= 0 ? (byte)0 : v >= 1 ? (byte)255 : (byte)(v * 255f + 0.5f); }
            }
            c.Invalidate();
        }
    }
}

void HudPerf()
{
    document.render();
    domGpu.End();   // (begun in update: the content passes + any readback + the DOM pass = the frame's GPU work for the canvases)
    if (frame > 20) frameMs.Add(perfSw.Elapsed.TotalMilliseconds);   // content render (+ readback) + the DOM's paint / upload / submit
    if (frame == 20) rb0 = GfxContext.Readbacks;
    if (frame == 140)
    {
        var o = frameMs.OrderBy(x => x).ToList();
        long rb = GfxContext.Readbacks - rb0;
        results.Add($"GPUCANVAS perf {perfPhase}: CPU of content + DOM per frame (median) {o[o.Count / 2]:F2} ms, content + DOM GPU {domGpu.MinMs:F3} ms (min) {domGpu.Ms:F3} (mean), readbacks/frame {rb / 120.0:F2}");
        Console.WriteLine(results[^1]);
        if (perfPhase == "gpu")
        {
            // switch to the interim path: the same 6 canvases as 2D canvases fed by readbacks
            foreach (var g in perfCtx) { g.canvas.remove(); g.Dispose(); }
            for (int i = 0; i < 6; i++)
            {
                var el = (HTMLCanvasElement)document.createElement("canvas");
                el.width = 960; el.height = 540;
                if (i > 0) el.className = "o";
                document.body.appendChild(el);
                perf2d.Add((el, new RenderTexture("gc_perf" + i, 960, 540, RenderTextureFormat.Rgba8)));
            }
            perfPhase = "readback";
            frame = 0; frameMs.Clear(); perfSw.Reset();
        }
        else
        {
            Console.WriteLine("GPUCANVAS perf done");
            Environment.Exit(0);
        }
    }
}
