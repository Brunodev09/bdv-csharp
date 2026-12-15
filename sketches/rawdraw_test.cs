#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Raw-draw picture test (tools/check_rawdraw.cs runs it on WebGPU and OpenGL): VertexBuffer, IndexBuffer, VertexLayout
// and RenderState drawn from a MeshShader's SetObject, the way the game VFX batches draw.
//
//   dotnet run sketches/rawdraw_test.cs -- --shot /tmp/raw.png --size 640x360 --frames 40 --nostats [--gl]
//
// Every quad is placed in clip space (no camera), so its pixels are known:
//   top row     4 instanced quads (16-bit static indices; per-instance rect + colour; the instance buffer is filled
//               by two partial uploads) — red, green, blue, white
//   middle row  one layout drawn 3 times inside one Bind() with a uniform shift — grey; the right one gets an
//               additive premultiplied quad (RenderState.BlendFunc One/OneMinusSrcAlpha, alpha 0) on top: blue-ish
//   bottom row  yellow: 32-bit indices (IndexBuffer.Dynamic32 + Upload); magenta and cyan: two layouts sharing one
//               index buffer; orange: a 16-bit dynamic index buffer created degenerate, then rewritten
// The sketch also creates and disposes a buffer set every frame for 10 frames (half of them from a worker thread),
// counts the bytes the draw code allocates over 20 frames (must be 0), and at frame 30 copies the finished frame
// into a 64x36 Rgba8 RenderTexture from the HUD pass (RenderTexture.CopyFromCurrent, as MALLEUS's save thumbnails do)
// and reads it back asynchronously. It prints "RAWDRAW ..." lines.
using BdvEngine;
using System;
using System.Numerics;
using System.Threading.Tasks;

int frame = 0;
bool reported = false;
long allocBytes = 0;
int allocFrames = 0;
RawProbe probe = null!;   // made in setup: a shader needs the GPU context
RenderTexture? thumb = null;
var thumbReq = new GpuReadbackRequest();
bool thumbAsked = false, thumbDone = false;

Sketch.Run(setup: w =>
{
    w.Environment.Sky = new Vector3(0.05f, 0.05f, 0.08f);
    Materials3D.EnsureWhiteTexture();
    probe = new RawProbe();
    var mat = new Material("rawdraw_probe", Materials3D.WhiteTexture, Color.White, probe)
    {
        Blend = BlendMode.Alpha, DoubleSided = true, CastShadows = false,
    };
    // the renderer draws this degenerate triangle after SetObject: its huge bounds keep it from being culled
    var dummy = new Mesh(new float[] { -5000, -5000, -5000, 0, 1, 0, 0, 0, 5000, 5000, 5000, 0, 1, 0, 0, 0 },
                         new ushort[] { 0, 0, 0 });
    w.Add(dummy, mat);
}, update: (w, dt) =>
{
    frame++;
    if (frame >= 3 && frame <= 12)
    {
        // create + dispose a set of buffers; every other one is released from a worker thread (deferred delete)
        var vb = VertexBuffer.Dynamic(64);
        var ib = IndexBuffer.Static(new ushort[] { 0, 1, 2 });
        var lay = new VertexLayout().Attribute(vb, 0, 3, 3, 0).Indices(ib);
        if ((frame & 1) == 0)
            Task.Run(() => { lay.Dispose(); ib.Dispose(); vb.Dispose(); }).Wait();
        else { lay.Dispose(); ib.Dispose(); vb.Dispose(); }
    }
    if (frame == 15)
        Console.WriteLine($"RAWDRAW deferred {Gfx.Ctx.DeferredDeletes}");
    if (thumbAsked && !thumbDone && thumbReq.Poll())
    {
        thumbDone = true;
        var d = thumbReq.Data.ToArray();
        // row 0 of the target = the bottom of the frame
        string At(float x, float y)
        {
            int tx = (int)((x + 1) / 2 * 63), ty = (int)((y + 1) / 2 * 35), i = (ty * 64 + tx) * 4;
            return $"{d[i]},{d[i + 1]},{d[i + 2]}";
        }
        Console.WriteLine($"RAWDRAW thumb red {At(-0.75f, 0.5f)} blue {At(0.25f, 0.5f)} yellow {At(-0.75f, -0.5f)} "
                          + $"cyan {At(0.25f, -0.5f)} gap {At(0f, 0.5f)}");
    }
    if (frame >= 20 && frame < 40)
    {
        allocBytes += probe.LastAlloc;
        allocFrames++;
    }
    if (frame >= 40 && thumbDone && !reported)
    {
        reported = true;
        Console.WriteLine($"RAWDRAW alloc {allocBytes} bytes over {allocFrames} frames");
        Console.WriteLine($"RAWDRAW draws {probe.Draws}");
        Console.WriteLine("RAWDRAW report");
    }
}, hud: w =>
{
    if (frame != 30 || thumbAsked)
        return;
    thumb ??= new RenderTexture("rawdraw_thumb", 64, 36, RenderTextureFormat.Rgba8);
    thumb.CopyFromCurrent(0, 0, Gfx.FramebufferWidth, Gfx.FramebufferHeight);
    thumb.ReadPixelsAsync(thumbReq);
    thumbAsked = true;
});

sealed class RawProbe : MeshShader
{
    private VertexLayout? _inst, _grey, _add, _yellow, _magenta, _cyan, _orange;
    private VertexBuffer? _quad, _instData, _greyV, _addV, _yellowV, _magentaV, _cyanV, _orangeV;
    private IndexBuffer? _quadIdx, _idx32, _shared, _dyn;
    public long LastAlloc;
    public int Draws;

    public RawProbe() : base("rawdraw_probe")
        => Load(@"#version 410 core
layout(location = 0) in vec3 a_pos;
layout(location = 3) in vec4 a_rect;
layout(location = 4) in vec4 a_color;
uniform vec2 u_shift;
out vec4 v_color;
void main() { gl_Position = vec4(a_rect.xy + u_shift + a_pos.xy * a_rect.zw, 0.0, 1.0); v_color = a_color; }",
                @"#version 410 core
in vec4 v_color;
out vec4 fragColor;
void main() { fragColor = v_color; }");

    public override void SetFrame(in FrameParams f) { }

    // one quad as 4 vertices of [corner xyz, rect xywh, rgba] (11 floats)
    private static float[] Quad(float cx, float cy, float r, float g, float b, float a)
    {
        var v = new float[44];
        float[] corners = { -0.5f, -0.5f, 0.5f, -0.5f, 0.5f, 0.5f, -0.5f, 0.5f };
        for (int i = 0; i < 4; i++)
        {
            float[] one = { corners[i * 2], corners[i * 2 + 1], 0, cx, cy, 0.3f, 0.3f, r, g, b, a };
            Array.Copy(one, 0, v, i * 11, 11);
        }
        return v;
    }

    private static VertexLayout Layout(VertexBuffer v, IndexBuffer i) => new VertexLayout()
        .Attribute(v, 0, 3, 11, 0).Attribute(v, 3, 4, 11, 3).Attribute(v, 4, 4, 11, 7).Indices(i);

    private void Build()
    {
        _quad = VertexBuffer.Static(new float[] { -0.5f, -0.5f, 0, 0.5f, -0.5f, 0, 0.5f, 0.5f, 0, -0.5f, 0.5f, 0 });
        _quadIdx = IndexBuffer.Static(new ushort[] { 0, 1, 2, 0, 2, 3 });
        _instData = VertexBuffer.Dynamic(4 * 8);
        var inst = new float[]
        {
            -0.75f, 0.5f, 0.3f, 0.3f, 1, 0, 0, 1,
            -0.25f, 0.5f, 0.3f, 0.3f, 0, 1, 0, 1,
            0.25f, 0.5f, 0.3f, 0.3f, 0, 0, 1, 1,
            0.75f, 0.5f, 0.3f, 0.3f, 1, 1, 1, 1,
        };
        _instData.Upload(inst, 0, 16);       // instances 0-1
        _instData.Upload(inst, 16, 16);      // instances 2-3 (same offset in the buffer)
        _inst = new VertexLayout()
            .Attribute(_quad, 0, 3, 3, 0)
            .PerInstance(_instData, 3, 4, 8, 0)
            .PerInstance(_instData, 4, 4, 8, 4)
            .Indices(_quadIdx);

        _greyV = VertexBuffer.Static(Quad(-0.5f, 0, 0.5f, 0.5f, 0.5f, 1));
        _grey = Layout(_greyV, _quadIdx);
        _addV = VertexBuffer.Static(Quad(0.5f, 0, 0, 0, 0.6f, 0));
        _add = Layout(_addV, _quadIdx);

        _yellowV = VertexBuffer.Static(Quad(-0.75f, -0.5f, 1, 1, 0, 1));
        _idx32 = IndexBuffer.Dynamic32(6);
        _idx32.Upload(new uint[] { 0, 1, 2, 0, 2, 3 });
        _yellow = Layout(_yellowV, _idx32);

        _shared = IndexBuffer.Static(new ushort[] { 0, 1, 2, 0, 2, 3 });
        _magentaV = VertexBuffer.Static(Quad(-0.25f, -0.5f, 1, 0, 1, 1));
        _magenta = Layout(_magentaV, _shared);
        _cyanV = VertexBuffer.Static(Quad(0.25f, -0.5f, 0, 1, 1, 1));
        _cyan = Layout(_cyanV, _shared);

        _orangeV = VertexBuffer.Dynamic(44);
        _orangeV.Upload(Quad(0.75f, -0.5f, 1, 0.5f, 0, 1));
        _dyn = IndexBuffer.Dynamic(new ushort[] { 0, 0, 0, 0, 0, 0 });
        _dyn.Upload(new ushort[] { 0, 1, 2, 0, 2, 3 });
        _orange = Layout(_orangeV, _dyn);
    }

    public override void SetObject(in Matrix4x4 model, in Matrix4x4 normalMatrix, Material material)
    {
        if (_inst == null)
            Build();
        long before = GC.GetAllocatedBytesForCurrentThread();
        RenderState.BlendFunc(BlendFactor.SrcAlpha, BlendFactor.OneMinusSrcAlpha);
        SetUniform("u_shift", Vector2.Zero);
        _inst!.DrawInstanced(6, 4);
        using (var g = _grey!.Bind())
        {
            for (int i = 0; i < 3; i++)
            {
                SetUniform("u_shift", new Vector2(i * 0.5f, 0));
                g.Draw(6);
            }
        }
        SetUniform("u_shift", Vector2.Zero);
        RenderState.BlendFunc(BlendFactor.One, BlendFactor.OneMinusSrcAlpha, BlendFactor.One, BlendFactor.OneMinusSrcAlpha);
        _add!.Draw(6);
        RenderState.BlendFunc(BlendFactor.SrcAlpha, BlendFactor.OneMinusSrcAlpha);
        RenderState.PolygonOffset(-2, -4);
        _yellow!.Draw(6);
        RenderState.NoPolygonOffset();
        _magenta!.Draw(6);
        _cyan!.Draw(6);
        _orange!.Draw(6);
        LastAlloc = GC.GetAllocatedBytesForCurrentThread() - before;
        Draws += 9;
    }
}
