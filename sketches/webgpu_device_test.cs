#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
#:property AllowUnsafeBlocks=true
// Phase B wave 3 device completeness (docs/WEBGPU.md §12; tools/check_webgpu.cs "device", tools/check_backends.cs
// "webgpu_device"): one deterministic picture drawn through Gfx.Ctx with GL features the engine's own passes don't use, on GL
// and on WebGPU:
//   panel 1  the stencil test: a disc written into the stencil only (colour mask off, REPLACE 1), two overlapping bars
//            incremented (INCR), then full-panel quads tested EQUAL 1 / EQUAL 2 / NOTEQUAL 0 / EQUAL 0; stencil cleared to 0
//            by glClear; a second frame-buffer pass that LOADS the stencil (EQUAL 1 again, after a target switch)
//   panel 2  4x MSAA: a thin rotated triangle fan + lines into a multisampled renderbuffer, resolved by glBlitFramebuffer, shown
//            at 3x (nearest) so the coverage gradients are visible
//   panel 3  wireframe: a triangle grid drawn with glPolygonMode(GL_LINE) over a filled copy
//   panel 4  base instance (WebGPU: firstInstance; GL 4.1 re-points the instance attributes): 4 of 8 instanced squares
//   GPU timer query (GL_TIME_ELAPSED) around the panels: prints "[device] timer_ns=N available=1" once a result is in.
//   dotnet run sketches/webgpu_device_test.cs -- [--webgpu] --shot x.png --size 960x540 --offscreen --nostats --frames 8 --fixed-dt 0.016667
using System.Numerics;
using BdvEngine;
using Silk.NET.OpenGL;

DeviceDemo? demo = null;
int frame = 0;
Sketch.Run(title: "webgpu device test", setup: w =>
{
    w.Camera.Orthographic();
    w.Environment.Sky = new Vector3(0.08f, 0.09f, 0.11f);
    w.Environment.Shadows.Enabled = false;
}, hud: w =>
{
    demo ??= new DeviceDemo();
    demo.Frame(++frame);
});

sealed class DemoShader : BdvEngine.Shader
{
    public DemoShader() : base("device_demo") { Load(Vs, Fs); }
    private const string Vs = @"#version 410 core
layout(location = 0) in vec2 a_pos;
layout(location = 1) in vec4 a_inst;
layout(location = 2) in vec4 a_icol;
uniform mat4 u_proj;
uniform vec4 u_color;
uniform float u_useInst;
out vec4 v_col;
void main()
{
    vec2 p = u_useInst > 0.5 ? a_inst.xy + a_pos * a_inst.zw : a_pos;
    gl_Position = u_proj * vec4(p, 0.0, 1.0);
    v_col = u_useInst > 0.5 ? a_icol : u_color;
}";
    private const string Fs = @"#version 410 core
in vec4 v_col;
out vec4 fragColor;
void main() { fragColor = v_col; }";
}

sealed unsafe class DeviceDemo
{
    private readonly GfxContext gl = Gfx.Ctx;
    private readonly DemoShader sh = new();
    private readonly uint vao, vbo, instVao, instVbo, quadVbo;
    private readonly uint stFbo, stTex, stDepth, msFbo, msColor, msDepth, rsFbo, rsTex, query;
    private const int P = 220;   // panel size (px)
    private bool queryPending, printed;

    public DeviceDemo()
    {
        vao = gl.GenVertexArray(); vbo = gl.GenBuffer();
        gl.BindVertexArray(vao);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, vbo);
        gl.BufferData(BufferTargetARB.ArrayBuffer, 64 * 1024, null, BufferUsageARB.DynamicDraw);
        gl.EnableVertexAttribArray(0);
        gl.VertexAttribPointer(0, 2, VertexAttribPointerType.Float, false, 8, null);

        // instanced squares: a unit quad + 8 instances (offset/scale, colour)
        instVao = gl.GenVertexArray(); quadVbo = gl.GenBuffer(); instVbo = gl.GenBuffer();
        gl.BindVertexArray(instVao);
        float[] quad = { 0, 0, 1, 0, 1, 1, 0, 0, 1, 1, 0, 1 };
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, quadVbo);
        fixed (float* q = quad) gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(quad.Length * 4), q, BufferUsageARB.StaticDraw);
        gl.EnableVertexAttribArray(0);
        gl.VertexAttribPointer(0, 2, VertexAttribPointerType.Float, false, 8, null);
        var inst = new float[8 * 8];
        for (int i = 0; i < 8; i++)
        {
            inst[i * 8 + 0] = 20 + (i % 4) * 50; inst[i * 8 + 1] = 20 + (i / 4) * 90; inst[i * 8 + 2] = 40; inst[i * 8 + 3] = 40 + i * 5;
            inst[i * 8 + 4] = (i & 1) * 0.8f + 0.2f; inst[i * 8 + 5] = (i >> 1 & 1) * 0.8f + 0.2f; inst[i * 8 + 6] = (i >> 2 & 1) * 0.8f + 0.2f; inst[i * 8 + 7] = 1;
        }
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, instVbo);
        fixed (float* p = inst) gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(inst.Length * 4), p, BufferUsageARB.StaticDraw);
        gl.EnableVertexAttribArray(1); gl.EnableVertexAttribArray(2);
        gl.VertexAttribDivisor(1, 1); gl.VertexAttribDivisor(2, 1);
        PointInstances(0);

        // panel 1 target: colour texture + depth-stencil renderbuffer
        (stFbo, stTex) = ColorTarget(P, P);
        stDepth = gl.GenRenderbuffer();
        gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, stDepth);
        gl.RenderbufferStorage(RenderbufferTarget.Renderbuffer, InternalFormat.Depth24Stencil8, P, P);
        gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthStencilAttachment, RenderbufferTarget.Renderbuffer, stDepth);

        // panel 2: 4x MSAA colour + depth renderbuffers, resolved into a texture target
        msFbo = gl.GenFramebuffer();
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, msFbo);
        msColor = gl.GenRenderbuffer();
        gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, msColor);
        gl.RenderbufferStorageMultisample(RenderbufferTarget.Renderbuffer, 4, InternalFormat.Rgba8, 72, 72);
        gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, RenderbufferTarget.Renderbuffer, msColor);
        msDepth = gl.GenRenderbuffer();
        gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, msDepth);
        gl.RenderbufferStorageMultisample(RenderbufferTarget.Renderbuffer, 4, InternalFormat.Depth24Stencil8, 72, 72);
        gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthStencilAttachment, RenderbufferTarget.Renderbuffer, msDepth);
        (rsFbo, rsTex) = ColorTarget(72, 72);

        query = gl.GenQuery();
        gl.BindVertexArray(0);
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, Gfx.DefaultFramebuffer);
    }

    private (uint fbo, uint tex) ColorTarget(int w, int h)
    {
        uint tex = gl.GenTexture();
        gl.BindTexture(TextureTarget.Texture2D, tex);
        gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba8, (uint)w, (uint)h, 0, PixelFormat.Rgba, PixelType.UnsignedByte, null);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
        gl.BindTexture(TextureTarget.Texture2D, 0);
        uint fbo = gl.GenFramebuffer();
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, fbo);
        gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, tex, 0);
        return (fbo, tex);
    }

    private void PointInstances(int first)
    {
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, instVbo);
        gl.VertexAttribPointer(1, 4, VertexAttribPointerType.Float, false, 32, (void*)(first * 32));
        gl.VertexAttribPointer(2, 4, VertexAttribPointerType.Float, false, 32, (void*)(first * 32 + 16));
    }

    private void Proj(float w, float h) { sh.Use(); sh.SetUniform("u_proj", Matrix4x4.CreateOrthographicOffCenter(0, w, 0, h, -1, 1)); }

    private void Tris(ReadOnlySpan<Vector2> pts, Vector4 color, PrimitiveType mode = PrimitiveType.Triangles)
    {
        sh.SetUniform("u_color", color);
        sh.SetUniform("u_useInst", 0f);
        gl.BindVertexArray(vao);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, vbo);
        fixed (Vector2* p = pts) gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(pts.Length * 8), p, BufferUsageARB.DynamicDraw);
        gl.DrawArrays(mode, 0, (uint)pts.Length);
    }

    private static Vector2[] Rect(float x0, float y0, float x1, float y1) => new[] { new Vector2(x0, y0), new(x1, y0), new(x1, y1), new(x0, y0), new(x1, y1), new(x0, y1) };

    private static Vector2[] Disc(float cx, float cy, float r, int n)
    {
        var v = new Vector2[n * 3];
        for (int i = 0; i < n; i++)
        {
            float a0 = i * MathF.Tau / n, a1 = (i + 1) * MathF.Tau / n;
            v[i * 3] = new(cx, cy); v[i * 3 + 1] = new(cx + r * MathF.Cos(a0), cy + r * MathF.Sin(a0)); v[i * 3 + 2] = new(cx + r * MathF.Cos(a1), cy + r * MathF.Sin(a1));
        }
        return v;
    }

    public void Frame(int frame)
    {
        int fbW = Gfx.FramebufferWidth, fbH = Gfx.FramebufferHeight;
        float k = fbW / (float)Math.Max(1, Gfx.WindowWidth);
        bool timing = !queryPending;
        if (timing) gl.BeginQuery(QueryTarget.TimeElapsed, query);
        gl.Disable(EnableCap.Blend);
        gl.Disable(EnableCap.CullFace);
        gl.Disable(EnableCap.DepthTest);
        gl.Disable(EnableCap.ScissorTest);

        // ── panel 1: stencil ──
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, stFbo);
        gl.Viewport(0, 0, P, P);
        gl.ClearColor(0.12f, 0.12f, 0.16f, 1);
        gl.ClearStencil(0);
        gl.StencilMask(0xFF);
        gl.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit | ClearBufferMask.StencilBufferBit);
        Proj(P, P);
        gl.Enable(EnableCap.StencilTest);
        gl.ColorMask(false, false, false, false);
        gl.StencilFunc(StencilFunction.Always, 1, 0xFF);
        gl.StencilOp(StencilOp.Keep, StencilOp.Keep, StencilOp.Replace);
        Tris(Disc(110, 110, 70, 48), Vector4.One);
        gl.StencilOp(StencilOp.Keep, StencilOp.Keep, StencilOp.Incr);
        Tris(Rect(20, 95, 200, 125), Vector4.One);
        Tris(Rect(95, 20, 125, 200), Vector4.One);
        gl.ColorMask(true, true, true, true);
        gl.StencilOp(StencilOp.Keep, StencilOp.Keep, StencilOp.Keep);
        gl.StencilFunc(StencilFunction.Equal, 1, 0xFF); Tris(Rect(0, 0, P, P), new Vector4(0.9f, 0.3f, 0.25f, 1));
        gl.StencilFunc(StencilFunction.Equal, 2, 0xFF); Tris(Rect(0, 0, P, P), new Vector4(0.3f, 0.85f, 0.35f, 1));
        gl.StencilFunc(StencilFunction.Equal, 3, 0xFF); Tris(Rect(0, 0, P, P), new Vector4(1f, 0.95f, 0.4f, 1));
        gl.StencilFunc(StencilFunction.Equal, 0, 0xFF); Tris(Rect(0, 0, P / 2f, P / 2f), new Vector4(0.25f, 0.4f, 0.9f, 1));
        // a target switch in between: the next pass on the panel must LOAD the stencil written above
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, rsFbo);
        gl.Viewport(0, 0, 72, 72);
        gl.Disable(EnableCap.StencilTest);
        gl.ClearColor(0, 0, 0, 1);
        gl.Clear(ClearBufferMask.ColorBufferBit);
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, stFbo);
        gl.Viewport(0, 0, P, P);
        gl.Enable(EnableCap.StencilTest);
        Proj(P, P);
        gl.StencilFunc(StencilFunction.Equal, 1, 0xFF); Tris(Rect(P / 2f, 0, P, P / 3f), new Vector4(0.95f, 0.55f, 0.1f, 1));
        gl.StencilFunc(StencilFunction.Notequal, 0, 0x02); Tris(Rect(0, P * 0.8f, P, P), new Vector4(0.7f, 0.3f, 0.9f, 1));   // read mask: bit 1 only
        gl.Disable(EnableCap.StencilTest);

        // ── panel 2: 4x MSAA, resolved by a blit ──
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, msFbo);
        gl.Viewport(0, 0, 72, 72);
        gl.ClearColor(0.05f, 0.05f, 0.07f, 1);
        gl.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
        Proj(72, 72);
        var fan = new List<Vector2>();
        for (int i = 0; i < 7; i++)
        {
            float a = 0.13f + i * 0.21f;
            fan.Add(new(6, 6)); fan.Add(new(6 + 64 * MathF.Cos(a), 6 + 64 * MathF.Sin(a))); fan.Add(new(6 + 64 * MathF.Cos(a + 0.07f), 6 + 64 * MathF.Sin(a + 0.07f)));
        }
        Tris(fan.ToArray(), new Vector4(1f, 0.85f, 0.5f, 1));
        Tris(new Vector2[] { new(4, 60), new(68, 40), new(10, 20), new(70, 66) }, new Vector4(0.4f, 0.9f, 1f, 1), PrimitiveType.Lines);
        gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, msFbo);
        gl.BindFramebuffer(FramebufferTarget.DrawFramebuffer, rsFbo);
        gl.BlitFramebuffer(0, 0, 72, 72, 0, 0, 72, 72, ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Nearest);

        // ── back to the screen: panels 3 and 4 directly, 1 and 2 by blits ──
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, Gfx.DefaultFramebuffer);
        gl.Viewport(0, 0, (uint)fbW, (uint)fbH);
        int x1 = (int)(20 * k), y0 = (int)(40 * k), s = (int)(P * k);
        gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, stFbo);
        gl.BindFramebuffer(FramebufferTarget.DrawFramebuffer, Gfx.DefaultFramebuffer);
        gl.BlitFramebuffer(0, 0, P, P, x1, y0, x1 + s, y0 + s, ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Nearest);
        int x2 = (int)(260 * k), s2 = (int)(216 * k);
        gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, rsFbo);
        gl.BlitFramebuffer(0, 0, 72, 72, x2, y0, x2 + s2, y0 + s2, ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Nearest);
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, Gfx.DefaultFramebuffer);

        // panel 3: wireframe over a filled grid (screen pixels, y up)
        gl.Viewport(0, 0, (uint)fbW, (uint)fbH);
        Proj(fbW, fbH);
        var grid = new List<Vector2>();
        float gx = 500.31f * k, gy = 40.37f * k, cell = 36 * k;   // off the pixel grid: an edge exactly between two rows lands on the other row on WebGPU (the image is drawn upside down, docs/WEBGPU.md §11)
        for (int j = 0; j < 6; j++) for (int i = 0; i < 6; i++)
        {
            float ax = gx + i * cell, ay = gy + j * cell + MathF.Sin(i * 0.9f) * 6 * k;
            grid.Add(new(ax, ay)); grid.Add(new(ax + cell, ay)); grid.Add(new(ax + cell, ay + cell));
            grid.Add(new(ax, ay)); grid.Add(new(ax + cell, ay + cell)); grid.Add(new(ax, ay + cell));
        }
        Tris(grid.ToArray(), new Vector4(0.15f, 0.25f, 0.35f, 1));
        gl.PolygonMode(TriangleFace.FrontAndBack, PolygonMode.Line);
        Tris(grid.ToArray(), new Vector4(0.9f, 0.9f, 0.95f, 1));
        gl.PolygonMode(TriangleFace.FrontAndBack, PolygonMode.Fill);

        // panel 4: instances 3..6 of 8 (base instance where the context has it; GL 4.1 re-points the instance attributes)
        sh.Use();
        sh.SetUniform("u_proj", Matrix4x4.CreateTranslation(740, 60, 0) * Matrix4x4.CreateScale(k, k, 1) * Matrix4x4.CreateOrthographicOffCenter(0, fbW, 0, fbH, -1, 1));
        sh.SetUniform("u_useInst", 1f);
        gl.BindVertexArray(instVao);
        if (gl.SupportsBaseInstance) { PointInstances(0); gl.DrawArraysInstancedBaseInstance(PrimitiveType.Triangles, 0, 6, 4, 3); }
        else { PointInstances(3); gl.DrawArraysInstanced(PrimitiveType.Triangles, 0, 6, 4); PointInstances(0); }
        gl.BindVertexArray(0);

        if (timing) { gl.EndQuery(QueryTarget.TimeElapsed); queryPending = true; }
        else
        {
            gl.GetQueryObject(query, QueryObjectParameterName.ResultAvailable, out int avail);
            if (avail != 0)
            {
                gl.GetQueryObject(query, QueryObjectParameterName.Result, out ulong ns);
                if (!printed) { Console.WriteLine($"[device] timer_ns={ns} available=1 frame={frame}"); printed = true; }
                queryPending = false;
            }
        }
        gl.Enable(EnableCap.Blend);
        gl.Enable(EnableCap.CullFace);
    }
}
