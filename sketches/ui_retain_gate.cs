#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [wyrdmark-perf-ui] Retained UI layers, pixel + invalidation test (tools/check_ui_retain.cs runs it on WebGPU and OpenGL).
//
//   dotnet run sketches/ui_retain_gate.cs -- --shot /tmp/retain.png --size 960x540 --frames 60 --nostats [--census]
//
// A styled UI with every kind of offscreen layer the Gui makes (drop-shadow chains, blur, colour matrix, mask-image with px stops,
// the rounded overflow clip, a rotation, a translate + scale, mix-blend-mode, a cached filtered leaf image, layers nested inside
// layers — plain and masked) is changed one thing per step. Every step renders the same tree twice into two targets: once with
// UiCompositor.Retain off (every layer drawn, the old path) and once with it on (layers reused from their cache when their recording
// is unchanged), reads both back and compares them texel by texel. It prints one RETAINGATE line per step: what changed, how many
// layers the retained render drew / reused / composited in the batch, and the comparison.
using BdvEngine;
using BdvEngine.Gui;
using Silk.NET.OpenGL;
using Texture = BdvEngine.Texture;
using System.Globalization;

var ui = new Root();
Box a = null!, aText = null!, b = null!, bMask = null!, bCanvas = null!, c = null!, d = null!, dIn = null!, dText = null!, f = null!, h = null!, hImg = null!, i2 = null!;
float[]? lastB = null;
Canvas2D cv = null!; Texture canvasTex = null!, pat = null!, upd = null!;
RenderTexture? rtA = null, rtB = null;
int frame = 0, step = 0;
const int Warm = 8;
var I = CultureInfo.InvariantCulture;

// each step: a name and the change it makes (applied in update, before the UI's update)
var steps = new (string Name, Action Do)[]
{
    ("first", () => { }),
    ("steady", () => { }),
    ("text", () => aText.Text = "Alpha changed"),
    ("steady2", () => { }),
    ("canvas", () => { cv.fillStyle = "#30c060"; cv.fillRect(8, 4, 20, 20); canvasTex = cv.ToTexture("retain.cv", srgb: false, wrap: TextureWrap.Clamp, mipmaps: false); bCanvas.Style.Image = canvasTex; }),
    ("round-child", () => dText.Text = "Delta!"),
    ("move", () => f.Style.AddCss("transform: translate(14px, 9px) scale(1.1)")),
    ("tex-update", () => { upd.Update(Pattern(32, 32, 1)); }),
    ("nested-colour", () => i2.Style.AddCss("color: #80ff80")),
    ("opacity", () => c.Style.Opacity = 0.6f),
    ("steady3", () => { }),
};

Sketch.Run(
    title: "ui retain gate", width: 960, height: 540,
    setup: w =>
    {
        w.Environment.Sky = new System.Numerics.Vector3(0.10f, 0.12f, 0.16f);
        ui.Styles.Standard = true; ui.Styles.CssBorders = true; ui.Styles.CssRoundClip = true;
        ui.Styles.AddCss(UiMarkup.UserAgentCss);
        ui.Styles.AddCss(@"
            .card { position:absolute; width:180px; height:84px; padding:10px; color:#f0e0c0; font-size:16px;
                    background:linear-gradient(180deg,#3a2a1a,#1a120a); border:2px solid #a08050; border-radius:8px; }
            .ds  { filter: drop-shadow(0 4px 6px rgba(0,0,0,.8)); }
            .ds2 { filter: drop-shadow(0 0 3px rgba(240,200,120,.95)) drop-shadow(0 0 8px rgba(240,180,90,.55)); }
            .blur { filter: blur(1.5px); }
            .bright { filter: brightness(1.3) saturate(1.4); }
            .mask { mask-image: linear-gradient(90deg, transparent 6px, #000 30px, #000 calc(100% - 30px), transparent calc(100% - 6px)); }
            .round { position:absolute; overflow:hidden; border-radius:50%; width:110px; height:110px; background:#222; }
            .rot { transform: rotate(12deg); filter: drop-shadow(2px 4px 4px rgba(0,0,0,.7)); }
            .move { transform: translate(6px, 3px) scale(1.1); filter: drop-shadow(0 2px 3px #000); }
            .screen { mix-blend-mode: screen; background:#406080; }
            .img { position:absolute; width:48px; height:48px; filter: drop-shadow(0 2px 2px rgba(0,0,0,.6)); }
            .in { position:absolute; left:20px; top:30px; width:140px; height:40px; background:#604020; border-radius:6px; }");
        pat = Texture.Create("retain.pat", 32, 32, Pattern(32, 32, 0), new TextureOptions { Srgb = false, Mipmaps = false, Wrap = TextureWrap.Clamp });
        upd = Texture.Create("retain.upd", 32, 32, Pattern(32, 32, 2), new TextureOptions { Srgb = false, Mipmaps = false, Wrap = TextureWrap.Clamp });
        cv = new Canvas2D(64, 32); cv.fillStyle = "#c03030"; cv.fillRect(0, 0, 64, 32); cv.fillStyle = "#f0f0f0"; cv.fillRect(30, 6, 26, 20);
        canvasTex = cv.ToTexture("retain.cv", srgb: false, wrap: TextureWrap.Clamp, mipmaps: false);

        Box Card(string cls, float x, float y, string? text = null) { var bx = ui.Add(new Box { Classes = "card " + cls, Text = text }); bx.Style.AddCss($"left:{x}px; top:{y}px"); return bx; }
        // a drop shadow over text + a cached filtered leaf image inside (FilteredImage inside a recording)
        a = Card("ds", 20, 20); aText = a.Add(new Box { Text = "Alpha" });
        var img = a.Add(new Box { Classes = "img" }); img.Style.AddCss("left:120px; top:20px"); img.Style.Image = pat; img.Style.ImageFit = ImageFit.Stretch;
        // a double glow around a MASKED child that shows a canvas (a nested composite with a mask, recorded in the parent)
        b = Card("ds2", 240, 20, "Beta");
        bMask = b.Add(new Box { Classes = "in mask" });
        bCanvas = bMask.Add(new Box()); bCanvas.Style.AddCss("position:absolute; left:0; top:0; width:140px; height:40px"); bCanvas.Style.Image = canvasTex; bCanvas.Style.ImageFit = ImageFit.Stretch;
        // a colour matrix only (composited through the shader with the matrix)
        c = Card("bright", 460, 20, "Gamma");
        // the rounded overflow clip (a masked layer of the children)
        d = ui.Add(new Box { Classes = "round" }); d.Style.AddCss("left:690px; top:10px");
        dIn = d.Add(new Box()); dIn.Style.AddCss("position:absolute; left:-10px; top:20px; width:140px; height:60px; background:linear-gradient(90deg,#c02020,#20c020)");
        dText = d.Add(new Box { Text = "Delta" }); dText.Style.AddCss("position:absolute; left:28px; top:44px; color:#fff; font-size:15px");
        // rotation (affine, through the shader), translate + scale (affine kept axis-aligned: in the batch)
        Card("rot", 40, 170, "Epsilon");
        f = Card("move", 260, 170, "Zeta");
        // blend mode
        Card("screen", 480, 170, "Eta");
        // blur over an image updated in place (Texture.Update must change the content version)
        h = Card("blur", 700, 170, "Theta");
        hImg = h.Add(new Box()); hImg.Style.AddCss("position:absolute; left:110px; top:20px; width:48px; height:48px"); hImg.Style.Image = upd; hImg.Style.ImageFit = ImageFit.Stretch;
        // a drop shadow inside a drop shadow (a nested plain layer: in the parent's batch)
        var outer = Card("ds", 40, 320, "Iota"); i2 = outer.Add(new Box { Classes = "in ds", Text = "inner" });
    },
    update: (w, dt) =>
    {
        frame++;
        if (frame > Warm && step < steps.Length && (frame - Warm) % 2 == 1) steps[step].Do();
        ui.Update(w, (float)dt);
    },
    hud: w =>
    {
        if (step >= steps.Length) return;
        bool warm = frame <= Warm;
        if (!warm && (frame - Warm) % 2 != 1) return;
        var gl = Gfx.Ctx;
        int fw = Gfx.FramebufferWidth, fh = Gfx.FramebufferHeight, ww = Gfx.WindowWidth, wh = Gfx.WindowHeight;
        rtA ??= new RenderTexture("retain.A", fw, fh, RenderTextureFormat.Rgba8, smooth: false);
        rtB ??= new RenderTexture("retain.B", fw, fh, RenderTextureFormat.Rgba8, smooth: false);
        UiDraw.Flush();
        gl.GetInteger(GetPName.DrawFramebufferBinding, out int prev);
        var vp = new int[4]; gl.GetInteger(GetPName.Viewport, vp);
        (int Layers, int Drawn, int Hits, int InBatch, int Passes, int Comps) Draw(RenderTexture rt, bool retain)
        {
            UiCompositor.Retain = retain;
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, rt.Fbo);
            gl.Viewport(0, 0, (uint)fw, (uint)fh);
            gl.ClearColor(0.10f, 0.12f, 0.16f, 1); gl.Clear((uint)ClearBufferMask.ColorBufferBit);
            ui.Render(ww, wh);
            UiDraw.Flush();
            var r = (UiCompositor.LayersThisFrame, UiCompositor.LayersRendered, UiCompositor.CacheHits, UiCompositor.LayersInBatch, UiCompositor.PassesThisFrame, UiCompositor.CompositesThisFrame);
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)prev);
            gl.Viewport(vp[0], vp[1], (uint)vp[2], (uint)vp[3]);
            return r;
        }
        if (warm) { Draw(rtA, false); Draw(rtB, true); return; }   // (fonts, atlases and caches settle before the steps)
        var im = Draw(rtA, false);
        var re = Draw(rtB, true);
        UiCompositor.Retain = true;
        var pa = rtA.ReadPixels(); var pb = rtB.ReadPixels();
        int diff = 0; float maxd = 0;
        for (int k = 0; k < pa.Length; k++) { float dd = MathF.Abs(pa[k] - pb[k]); if (dd > 0) { diff++; if (dd > maxd) maxd = dd; } }
        int changed = 0; if (lastB != null) for (int k = 0; k < pb.Length; k++) if (pb[k] != lastB[k]) changed++;
        lastB = pb;
        Console.WriteLine($"RETAINGATE step={step} name={steps[step].Name} layers={re.Layers} drawn={re.Drawn} hits={re.Hits} inbatch={re.InBatch} passes={re.Passes} composites={re.Comps} immediateDrawn={im.Drawn} immediatePasses={im.Passes} changed={changed} diff={diff} maxd={(maxd * 255).ToString("0.###", I)}");
        if (Environment.GetCommandLineArgs().Contains("--census")) Console.WriteLine(UiCompositor.CensusText());
        step++;
        if (step == steps.Length) Console.WriteLine("RETAINGATE done");
    });

static byte[] Pattern(int w, int h, int k)
{
    var px = new byte[w * h * 4];
    for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            int i = (y * w + x) * 4;
            bool on = ((x / 4 + y / 4 + k) & 1) == 0;
            px[i] = (byte)(on ? 230 : 40 + 60 * k); px[i + 1] = (byte)(on ? 180 : 80); px[i + 2] = (byte)(on ? 40 : 200 - 40 * k);
            px[i + 3] = (byte)(x < 2 || y < 2 ? 0 : 255);
        }
    return px;
}
