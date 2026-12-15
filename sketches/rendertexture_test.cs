#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// RenderTexture + FullscreenPass picture test (tools/check_rendertexture.cs runs it on WebGPU and OpenGL).
//
//   dotnet run sketches/rendertexture_test.cs -- --shot /tmp/rt.png --size 640x360 --frames 30 --nostats [--gl]
//
// Per frame (update = Process time): a 64x32 pattern texture -> pass "gain" (x4, into an Rgba16f target: values > 1
// survive) -> pass "quarter" (x0.25, into an Rgba8 target, nearest) = the pattern again; a ping-pong feedback pair
// (next = prev * 0.5 + 1 -> converges to 2.0, half float); a 3-level downsample chain (box filter, 64x32 -> 8x4).
// HUD pass: the round-tripped pattern drawn to the window 4x (nearest) at (16, 16), an additive and a premultiplied
// alpha pass over parts of it, and a sprite drawn before the pass (must be covered: HUD order) and one after (on top).
// The sketch prints the read-back values; the gate checks them and the screenshot's pixels.
using BdvEngine;
using System;
using System.Linq;
using System.Numerics;

const int PW = 64, PH = 32;
Texture? pattern = null;
RenderTexture? gainRt = null, roundRt = null, fbA = null, fbB = null;
RenderTexture[] chain = new RenderTexture[3];
FullscreenPass? gain = null, quarter = null, feedback = null, box = null, show = null, addPass = null, alphaPass = null;
FullscreenPass? many = null;
RenderTexture? manyRt = null, benchA = null, benchB = null;
FullscreenPass? benchPass = null;
int frame = 0;
bool reported = false;
var cli = Environment.GetCommandLineArgs();
int bench = Array.IndexOf(cli, "--bench") is int bi && bi >= 0 ? int.Parse(cli[bi + 1]) : 0;   // N extra 1366x768 passes a frame
bool useChain = cli.Contains("--chain");
double benchCpu = 0; int benchN = 0;
GpuTimer? benchGpu = null;

Sketch.Run(setup: w =>
{
    w.Environment.Sky = new Vector3(0.05f, 0.05f, 0.08f);
    // the pattern: top row green, left half red, right half a blue/white checker, bottom-right pixel yellow
    var px = new byte[PW * PH * 4];
    for (int y = 0; y < PH; y++)
        for (int x = 0; x < PW; x++)
        {
            int i = (y * PW + x) * 4;
            (byte r, byte g, byte b) = y == 0 ? ((byte)0, (byte)200, (byte)0)
                : x < PW / 2 ? ((byte)180, (byte)20, (byte)20)
                : ((x + y) & 1) == 0 ? ((byte)40, (byte)60, (byte)220) : ((byte)240, (byte)240, (byte)240);
            if (x == PW - 1 && y == PH - 1) (r, g, b) = ((byte)250, (byte)220, (byte)0);
            px[i] = r; px[i + 1] = g; px[i + 2] = b; px[i + 3] = 255;
        }
    pattern = Texture.Create("rt_pattern", PW, PH, px, new TextureOptions { Srgb = false, Smooth = false, Mipmaps = false, Anisotropy = 1, Wrap = TextureWrap.Clamp });

    gainRt = new RenderTexture("rt_gain", PW, PH, RenderTextureFormat.Rgba16f, smooth: false);
    roundRt = new RenderTexture("rt_round", PW, PH, RenderTextureFormat.Rgba8, smooth: false);
    fbA = new RenderTexture("rt_fbA", 16, 16);
    fbB = new RenderTexture("rt_fbB", 16, 16);
    for (int i = 0; i < 3; i++) chain[i] = new RenderTexture($"rt_chain{i}", PW >> (i + 1), PH >> (i + 1));

    const string Head = "uniform sampler2D tSrc; in vec2 v_uv; out vec4 fragColor;\n";
    gain = new FullscreenPass("rt_gain", Head + "uniform float uK; void main() { fragColor = texture(tSrc, v_uv) * uK; }");
    quarter = new FullscreenPass("rt_quarter", Head + "uniform float uK; void main() { fragColor = texture(tSrc, v_uv) * uK; }");
    feedback = new FullscreenPass("rt_feedback", Head + "void main() { fragColor = texture(tSrc, v_uv) * 0.5 + vec4(1.0); }");
    box = new FullscreenPass("rt_box", Head + "uniform vec2 uTexel; void main() { vec2 t = uTexel * 0.5;\n" +
        "  fragColor = 0.25 * (texture(tSrc, v_uv + vec2(-t.x, -t.y)) + texture(tSrc, v_uv + vec2(t.x, -t.y)) + texture(tSrc, v_uv + vec2(-t.x, t.y)) + texture(tSrc, v_uv + vec2(t.x, t.y))); }");
    // to the window: flip v so the pattern's row 0 (its top) lands at the top of the rect (window y is up in GL)
    show = new FullscreenPass("rt_show", Head + "uniform vec2 u_resolution; uniform vec2 u_offset;\n" +
        "void main() { vec2 p = (gl_FragCoord.xy - u_offset) / u_resolution; fragColor = vec4(texture(tSrc, vec2(p.x, 1.0 - p.y)).rgb, 1.0); }");
    addPass = new FullscreenPass("rt_add", "out vec4 fragColor; void main() { fragColor = vec4(0.0, 0.0, 0.25, 0.0); }") { Blend = PassBlend.Add };
    alphaPass = new FullscreenPass("rt_alpha", "out vec4 fragColor; void main() { fragColor = vec4(0.5, 0.5, 0.5, 0.5); }") { Blend = PassBlend.Alpha };
    // 24 uniforms (the pass grows its table past 16): the sum is 1 + 2 + ... + 24 = 300 -> 300/1000 in red
    var decl = string.Join("", Enumerable.Range(1, 24).Select(i => $"uniform float uK{i};"));
    var sum = string.Join(" + ", Enumerable.Range(1, 24).Select(i => $"uK{i}"));
    many = new FullscreenPass("rt_many", decl + "out vec4 fragColor; void main() { fragColor = vec4((" + sum + ") / 1000.0, 0.0, 0.0, 1.0); }");
    manyRt = new RenderTexture("rt_manyRt", 4, 4);
    if (bench > 0)
    {
        benchA = new RenderTexture("rt_benchA", 1366, 768);
        benchB = new RenderTexture("rt_benchB", 1366, 768);
        benchPass = new FullscreenPass("rt_bench", "uniform sampler2D tSrc; uniform sampler2D tPrev; uniform vec3 uDecay; in vec2 v_uv; out vec4 fragColor;\n" +
            "void main() { fragColor = vec4(max(texture(tSrc, v_uv).rgb, texture(tPrev, v_uv).rgb * uDecay), 1.0); }");
        benchGpu = new GpuTimer(120);
    }
},
update: (w, dt) =>
{
    frame++;
    gain!.SetTexture("tSrc", pattern).Set("uK", 4f).Draw(gainRt!);
    quarter!.SetTexture("tSrc", gainRt).Set("uK", 0.25f).Draw(roundRt!);
    feedback!.SetTexture("tSrc", (frame & 1) == 1 ? fbA : fbB).Draw((frame & 1) == 1 ? fbB! : fbA!);
    var src = pattern!;
    FullscreenPass.BeginChain();   // the chain path: state saved once, textures / vertex array bound once
    for (int i = 0; i < 3; i++)
    {
        box!.SetTexture("tSrc", src).Set("uTexel", 1f / src.Width, 1f / src.Height).Draw(chain[i]);
        src = chain[i].Texture;
    }
    FullscreenPass.EndChain();
    for (int i = 1; i <= 24; i++) many!.Set("uK" + i, i);
    many!.Draw(manyRt!);
    if (bench > 0)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        benchGpu!.Begin();
        if (useChain) FullscreenPass.BeginChain();
        for (int i = 0; i < bench; i++)
        {
            var (bsrc, bdst) = (i & 1) == 0 ? (benchA!, benchB!) : (benchB!, benchA!);
            benchPass!.SetTexture("tSrc", pattern).SetTexture("tPrev", bsrc).Set("uDecay", 0.9f, 0.8f, 0.7f).Draw(bdst);
        }
        if (useChain) FullscreenPass.EndChain();
        benchGpu.End();
        if (frame > 30) { benchCpu += sw.Elapsed.TotalMilliseconds; benchN++; }
        if (frame % 200 == 0 && benchN > 0)
            Console.WriteLine($"RT bench {bench} passes{(useChain ? " (chain)" : "")}: CPU {1000 * benchCpu / benchN / bench:F1} us/pass, GPU {benchGpu.Ms:F3} ms/frame = {1000 * benchGpu.Ms / bench:F1} us/pass (busy {1000 * benchGpu.BusyMs / bench:F1} us/pass, min {1000 * benchGpu.MinMs / bench:F1})");
    }
    if (frame == 20 && !reported)
    {
        reported = true;
        var g = gainRt!.ReadPixels();
        var r = roundRt!.ReadPixels();
        var f = ((frame & 1) == 1 ? fbB! : fbA!).ReadPixels();
        var c = chain[2].ReadPixels();
        // texel (x=0, row 0) of the gain target = the pattern's top-left x4 (green 200/255*4)
        Console.WriteLine($"RT gain00 {g[0]:F3} {g[1]:F3} {g[2]:F3}");
        Console.WriteLine($"RT gainRed {g[(5 * PW + 3) * 4]:F3}");
        int rtMax = 0;
        for (int y = 0; y < PH; y++) for (int x = 0; x < PW; x++)
        {
            int i = (y * PW + x) * 4;
            byte want = (byte)(y == 0 ? 0 : x < PW / 2 ? 180 : ((x + y) & 1) == 0 ? 40 : 240);
            if (x == PW - 1 && y == PH - 1) want = 250;
            rtMax = Math.Max(rtMax, Math.Abs((int)MathF.Round(r[i] * 255f) - want));
        }
        Console.WriteLine($"RT roundtrip maxdiff {rtMax}");
        Console.WriteLine($"RT feedback {f[0]:F3} {f[f.Length - 4]:F3}");
        Console.WriteLine($"RT chain {chain[2].Width}x{chain[2].Height} {c[0]:F3} {c[(4 * 0 + 6) * 4 + 2]:F3}");
        Console.WriteLine($"RT texture {gainRt.Texture.Width}x{gainRt.Texture.Height} {gainRt.Texture.Type}");
        Console.WriteLine($"RT many {manyRt!.ReadPixels()[0]:F3}");
        Console.WriteLine("RENDERTEXTURE report");
    }
},
hud: w =>
{
    // a sprite queued before the pass: the pass must cover it (HUD order)
    Draw.Rect(16, 16, 40, 40, new Color(255, 0, 255));
    show!.SetTexture("tSrc", roundRt).DrawToScreen(16, 16, PW * 4, PH * 4);
    addPass!.DrawToScreen(16 + PW * 2, 16, PW * 2, PH * 4);
    alphaPass!.DrawToScreen(16, 16 + PH * 2, PW * 4, PH * 2);
    show.SetTexture("tSrc", chain[2]).DrawToScreen(320, 16, 8 * 8, 4 * 8);
    // a sprite after the pass: drawn on top
    Draw.Rect(300, 200, 30, 30, new Color(0, 255, 255));
});
