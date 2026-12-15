using System.Numerics;
using Silk.NET.OpenGL;

namespace BdvEngine.Editor;

/// <summary>Raw textures for ImGui (thumbnails need no engine <see cref="Texture"/> bookkeeping): GL texture names, or RhiGl's on
/// WebGPU (through <see cref="Gfx.Ctx"/>; ImGui image IDs are those names on both backends).</summary>
internal static class GlTex
{
    /// <summary>The mip chain of an RGBA image (level 0 first), built on the CPU — off the main thread by the caller.</summary>
    public static List<(byte[] Px, int W, int H)> Chain(byte[] rgba, int w, int h)
    {
        var list = new List<(byte[], int, int)> { (rgba, w, h) };
        while (w > 1 || h > 1)
        {
            (rgba, w, h) = Half(rgba, w, h);
            list.Add((rgba, w, h));
        }
        return list;
    }

    /// <summary>Upload an image with its mip chain (glGenerateMipmap can stall the frame on macOS GL).</summary>
    public static unsafe uint Create(List<(byte[] Px, int W, int H)> chain)
    {
        var gl = Gfx.Ctx;
        uint t = gl.GenTexture();
        gl.BindTexture(TextureTarget.Texture2D, t);
        gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        for (int level = 0; level < chain.Count; level++)
        {
            var (px, w, h) = chain[level];
            fixed (byte* p = px)
                gl.TexImage2D(TextureTarget.Texture2D, level, InternalFormat.Rgba8, (uint)w, (uint)h, 0, PixelFormat.Rgba, PixelType.UnsignedByte, p);
        }
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMaxLevel, chain.Count - 1);
        Params(gl);
        gl.BindTexture(TextureTarget.Texture2D, 0);
        return t;
    }

    public static uint Create(byte[] rgba, int w, int h) => Create(Chain(rgba, w, h));

    /// <summary>2×2 box filter (alpha-weighted), odd sizes clamp.</summary>
    private static (byte[], int, int) Half(byte[] s, int w, int h)
    {
        int nw = Math.Max(1, w / 2), nh = Math.Max(1, h / 2);
        var d = new byte[nw * nh * 4];
        for (int y = 0; y < nh; y++)
            for (int x = 0; x < nw; x++)
            {
                int r = 0, g = 0, b = 0, a = 0;
                for (int k = 0; k < 4; k++)
                {
                    int sx = Math.Min(w - 1, x * 2 + (k & 1)), sy = Math.Min(h - 1, y * 2 + (k >> 1));
                    int o = (sy * w + sx) * 4, al = s[o + 3];
                    r += s[o] * al;
                    g += s[o + 1] * al;
                    b += s[o + 2] * al;
                    a += al;
                }
                int q = (y * nw + x) * 4;
                if (a > 0)
                {
                    d[q] = (byte)(r / a);
                    d[q + 1] = (byte)(g / a);
                    d[q + 2] = (byte)(b / a);
                }
                d[q + 3] = (byte)(a / 4);
            }
        return (d, nw, nh);
    }

    public static unsafe uint CreateEmpty(int w, int h)
    {
        var gl = Gfx.Ctx;
        uint t = gl.GenTexture();
        gl.BindTexture(TextureTarget.Texture2D, t);
        gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba8, (uint)w, (uint)h, 0, PixelFormat.Rgba, PixelType.UnsignedByte, null);
        Params(gl, mips: false);
        gl.BindTexture(TextureTarget.Texture2D, 0);
        return t;
    }

    /// <summary>Build mip levels once the GPU has finished drawing into the texture (doing it right after the draw
    /// stalls the frame ~15 ms on macOS GL).</summary>
    public static void AddMips(uint t)
    {
        var gl = Gfx.Ctx;
        gl.BindTexture(TextureTarget.Texture2D, t);
        gl.GenerateMipmap(TextureTarget.Texture2D);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.LinearMipmapLinear);
        gl.BindTexture(TextureTarget.Texture2D, 0);
    }

    private static void Params(GfxContext gl, bool mips = true)
    {
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)(mips ? TextureMinFilter.LinearMipmapLinear : TextureMinFilter.Linear));
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
    }

    public static void Delete(uint t)
    {
        if (t != 0)
            Gfx.Ctx.DeleteTexture(t);
    }
}

/// <summary>
/// Renders model / material thumbnails without stalling the frame: the same framing and studio light rig as
/// <see cref="Snapshot.Icon"/> and its three.js-style display output (Neutral tonemap + sRGB in the shader), drawn at 2×
/// into a reused target, box-filtered into the thumbnail's own texture with a linear blit (shown at once), and read
/// back through a pixel-pack buffer + fence a frame or two later for the disk cache — no <c>glReadPixels</c> sync.
/// </summary>
internal sealed class ThumbRenderer : IDisposable
{
    private readonly int _size;
    private MeshRenderer? _r;
    private Framebuffer? _big;
    private uint _dstFbo;
    private readonly List<(uint Pbo, IntPtr Fence, Action<byte[]> Done, int Frames, uint Tex)> _pending = new();
    /// <summary>Textures still to get mip levels once their render finished (and they are still alive).</summary>
    public Func<uint, bool>? TextureAlive;
    private int _ids = -1_900_000_000;

    public ThumbRenderer(int size)
    {
        _size = size;
    }

    public int Pending => _pending.Count;
    private const int RhiBatchFrames = 12, RhiBatchSize = 16;
    /// <summary>Phase timings of the last render (ms): stage, draw, blit + readback issue.</summary>
    public double StageMs, DrawMs, BlitMs, BlitOnlyMs, ReadMs, MipMs;

    /// <summary>Render <paramref name="subject"/> into a new texture (returned at once); <paramref name="done"/> gets the
    /// straight-alpha RGBA (top row first) when the GPU has finished.</summary>
    public unsafe uint Render(SimObject subject, Vector3 viewDir, float fill, Action<byte[]> done)
    {
        var gl = Gfx.Ctx;   // [wave 3 editor] GL: the same calls; WebGPU: RhiGl
        int ss = 2, W = _size * ss;
        _r ??= new MeshRenderer();
        _big ??= new Framebuffer(W, W, InternalFormat.Rgba8, withDepth: true);
        if (_dstFbo == 0)
            _dstFbo = gl.GenFramebuffer();

        gl.GetInteger((GetPName)0x8CA6, out int prevDraw);   // GL_DRAW_FRAMEBUFFER_BINDING
        gl.GetInteger((GetPName)0x8CAA, out int prevRead);   // GL_READ_FRAMEBUFFER_BINDING
        Span<int> vp = stackalloc int[4];
        gl.GetInteger(GetPName.Viewport, vp);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var (scene, cam, env) = Stage(subject, viewDir, fill, _size, _size);
        uint tex = GlTex.CreateEmpty(_size, _size);
        StageMs = clock.Elapsed.TotalMilliseconds;
        try
        {
            // ── render at 2× (straight from Snapshot's Display path) ──
            _big.Bind();
            gl.Viewport(0, 0, (uint)W, (uint)W);
            gl.ClearColor(0, 0, 0, 0);
            gl.DepthMask(true);
            gl.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
            gl.Enable(EnableCap.DepthTest);
            gl.DepthFunc(DepthFunction.Lequal);
            gl.Enable(EnableCap.Blend);
            gl.BlendFuncSeparate(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha, BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha);
            env.PostFx.Enabled = false;
            _r.ForceThreeAlpha = true;
            _r.OutTransform = true;
            _r.OutTonemap = TonemapMode.Neutral;
            _r.OutExposure = 1f;
            _r.OutSrgb = true;
            scene.RebakeMatrices();
            try
            {
                _r.Render(scene, cam, env, W, W);
            }
            finally { _r.OutTransform = false; _r.ForceThreeAlpha = false; }
            DrawMs = clock.Elapsed.TotalMilliseconds - StageMs;

            // ── 2× → 1× box filter into the thumbnail's texture ──
            gl.BindFramebuffer(FramebufferTarget.DrawFramebuffer, _dstFbo);
            gl.FramebufferTexture2D(FramebufferTarget.DrawFramebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, tex, 0);
            gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, _big.Fbo);
            gl.BlitFramebuffer(0, 0, W, W, 0, 0, _size, _size, ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Linear);
            BlitOnlyMs = clock.Elapsed.TotalMilliseconds - StageMs - DrawMs;

            // ── async readback for the disk cache ──
            if (gl.Gl is { } raw)
            {
                raw.BindFramebuffer(FramebufferTarget.ReadFramebuffer, _dstFbo);
                uint pbo = raw.GenBuffer();
                raw.BindBuffer(BufferTargetARB.PixelPackBuffer, pbo);
                raw.BufferData(BufferTargetARB.PixelPackBuffer, (nuint)(_size * _size * 4), null, BufferUsageARB.StreamRead);
                raw.PixelStore(PixelStoreParameter.PackAlignment, 4);
                raw.ReadPixels(0, 0, (uint)_size, (uint)_size, PixelFormat.Rgba, PixelType.UnsignedByte, null);
                raw.BindBuffer(BufferTargetARB.PixelPackBuffer, 0);
                var fence = raw.FenceSync(SyncCondition.SyncGpuCommandsComplete, SyncBehaviorFlags.None);
                _pending.Add((pbo, fence, done, 0, tex));
            }
            else
                _pending.Add((0, IntPtr.Zero, done, 0, tex));   // [wave 3] WebGPU: read the texture back once its frame is done (Poll)
            ReadMs = clock.Elapsed.TotalMilliseconds - StageMs - DrawMs - BlitOnlyMs;

            BlitMs = clock.Elapsed.TotalMilliseconds - StageMs - DrawMs;
            MipMs = BlitMs - BlitOnlyMs - ReadMs;
        }
        finally
        {
            gl.BindFramebuffer(FramebufferTarget.DrawFramebuffer, (uint)prevDraw);
            gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, (uint)prevRead);
            gl.Viewport(vp[0], vp[1], (uint)vp[2], (uint)vp[3]);
            gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
            gl.Enable(EnableCap.Blend);
            gl.Enable(EnableCap.CullFace);
            gl.Enable(EnableCap.DepthTest);
            scene.RemoveObject(subject);
        }
        return tex;
    }

    /// <summary>Collect finished readbacks (main thread, every frame; never waits).</summary>
    public unsafe void Poll()
    {
        if (_pending.Count == 0)
            return;
        if (Gfx.IsRhi)
        {
            PollRhi();
            return;
        }
        var gl = Gfx.Gl;
        for (int i = 0; i < _pending.Count; i++)
        {
            var (pbo, fence, done, frames, tex) = _pending[i];
            var st = gl.ClientWaitSync(fence, (SyncObjectMask)0, 0);
            if (st is not (GLEnum.AlreadySignaled or GLEnum.ConditionSatisfied) && frames < 30)
            {
                _pending[i] = (pbo, fence, done, frames + 1, tex);
                continue;
            }
            if (TextureAlive?.Invoke(tex) == true)
                GlTex.AddMips(tex);
            var px = new byte[_size * _size * 4];
            gl.BindBuffer(BufferTargetARB.PixelPackBuffer, pbo);
            var ptr = gl.MapBufferRange(BufferTargetARB.PixelPackBuffer, 0, (nuint)px.Length, MapBufferAccessMask.ReadBit);
            if (ptr != null)
            {
                new ReadOnlySpan<byte>(ptr, px.Length).CopyTo(px);
                gl.UnmapBuffer(BufferTargetARB.PixelPackBuffer);
            }
            gl.BindBuffer(BufferTargetARB.PixelPackBuffer, 0);
            gl.DeleteBuffer(pbo);
            gl.DeleteSync(fence);
            _pending.RemoveAt(i--);
            if (ptr != null)
                _ = Task.Run(() => done(Finish(px, _size)));
        }
    }

    /// <summary>[wave 3] WebGPU: no pixel-pack buffers / fences through the context, and a readback waits for the GPU to
    /// finish everything submitted before it (frames in flight included). So finished thumbnails are read back in batches —
    /// once the oldest has waited <see cref="RhiBatchFrames"/> frames or <see cref="RhiBatchSize"/> are pending: one CPU/GPU
    /// sync per batch instead of one per thumbnail (glGetTexImage of level 0); then they get their mip levels. A thumbnail
    /// deleted meanwhile is dropped.</summary>
    private unsafe void PollRhi()
    {
        var gl = Gfx.Ctx;
        int oldest = 0;
        for (int i = 0; i < _pending.Count; i++)
        {
            var (pbo, fence, done, frames, tex) = _pending[i];
            _pending[i] = (pbo, fence, done, frames + 1, tex);
            oldest = Math.Max(oldest, frames + 1);
        }
        if (oldest < RhiBatchFrames && _pending.Count < RhiBatchSize)
            return;
        for (int i = 0; i < _pending.Count; i++)
        {
            var (pbo, fence, done, frames, tex) = _pending[i];
            if (frames < 2)
                continue;   // rendered this or the previous frame: next batch
            _pending.RemoveAt(i--);
            if (TextureAlive?.Invoke(tex) != true)
                continue;
            var px = new byte[_size * _size * 4];
            gl.BindTexture(TextureTarget.Texture2D, tex);
            gl.PixelStore(PixelStoreParameter.PackAlignment, 4);
            fixed (byte* p = px)
                gl.GetTexImage(TextureTarget.Texture2D, 0, PixelFormat.Rgba, PixelType.UnsignedByte, p);
            gl.BindTexture(TextureTarget.Texture2D, 0);
            GlTex.AddMips(tex);
            _ = Task.Run(() => done(Finish(px, _size)));
        }
    }

    /// <summary>Bottom-up premultiplied → top-down straight alpha.</summary>
    private static byte[] Finish(byte[] px, int n)
    {
        var o = new byte[px.Length];
        int stride = n * 4;
        for (int y = 0; y < n; y++)
        {
            int src = (n - 1 - y) * stride, dst = y * stride;
            for (int x = 0; x < stride; x += 4)
            {
                int a = px[src + x + 3];
                if (a == 0)
                    continue;
                if (a == 255)
                {
                    o[dst + x] = px[src + x];
                    o[dst + x + 1] = px[src + x + 1];
                    o[dst + x + 2] = px[src + x + 2];
                }
                else
                {
                    o[dst + x] = (byte)Math.Min(255, px[src + x] * 255 / a);
                    o[dst + x + 1] = (byte)Math.Min(255, px[src + x + 1] * 255 / a);
                    o[dst + x + 2] = (byte)Math.Min(255, px[src + x + 2] * 255 / a);
                }
                o[dst + x + 3] = (byte)a;
            }
        }
        return o;
    }

    /// <summary>A private scene with the subject framed by its bounds under a warm key / cool rim / fill rig.</summary>
    private (Scene, Camera, WorldEnvironment) Stage(SimObject subject, Vector3 viewDir, float fill, int width, int height)
    {
        var scene = new Scene();
        subject.Parent?.RemoveChild(subject);
        scene.AddObject(subject);
        scene.RebakeMatrices();
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        void Walk(SimObject o)
        {
            foreach (var c in o.Components)
            {
                Mesh? m = c switch
                {
                    MeshComponent mc => mc.Mesh,
                    SkinnedMeshComponent sk => sk.Mesh,
                    _ => null
                };
                if (m == null)
                    continue;
                var b = Frustum.TransformBounds(new Bounds(m.BoundsMin, m.BoundsMax), o.WorldMatrix);
                min = Vector3.Min(min, b.Min);
                max = Vector3.Max(max, b.Max);
            }
            foreach (var ch in o.Children)
                Walk(ch);
        }
        Walk(subject);
        if (min.X > max.X)
        {
            min = -Vector3.One * 0.5f;
            max = Vector3.One * 0.5f;
        }
        var center = (min + max) * 0.5f;
        float radius = MathF.Max((max - min).Length() * 0.5f, 1e-3f);
        const float fov = 18f;
        var dir = Vector3.Normalize(viewDir);
        var cam = new Camera();
        cam.Perspective(fov);
        float aspect = width / (float)height;
        float tanY = MathF.Tan(fov * 0.5f * MathF.PI / 180f), tanX = tanY * aspect;
        var upHint = MathF.Abs(dir.Y) > 0.95f ? Vector3.UnitZ : Vector3.UnitY;
        var right = Vector3.Normalize(Vector3.Cross(upHint, dir));
        var up = Vector3.Cross(dir, right);
        float minR = float.MaxValue, maxR = float.MinValue, minU = float.MaxValue, maxU = float.MinValue, maxD = float.MinValue;
        for (int i = 0; i < 8; i++)
        {
            var c = new Vector3((i & 1) != 0 ? max.X : min.X, (i & 2) != 0 ? max.Y : min.Y, (i & 4) != 0 ? max.Z : min.Z) - center;
            float r = Vector3.Dot(c, right), u = Vector3.Dot(c, up), d = Vector3.Dot(c, dir);
            minR = MathF.Min(minR, r);
            maxR = MathF.Max(maxR, r);
            minU = MathF.Min(minU, u);
            maxU = MathF.Max(maxU, u);
            maxD = MathF.Max(maxD, d);
        }
        var aim = center + right * (minR + maxR) * 0.5f + up * (minU + maxU) * 0.5f;
        float ex = (maxR - minR) * 0.5f, ey = (maxU - minU) * 0.5f;
        float f = MathF.Max(fill, 0.1f);
        float dist = MathF.Max(ex / (tanX * f), ey / (tanY * f)) + maxD;
        cam.Position = aim + dir * dist;
        cam.Target = aim;
        cam.Up = up;
        cam.Near = MathF.Max(0.005f, dist - radius * 2.5f);
        cam.Far = dist + radius * 4f;
        var env = new WorldEnvironment
        {
            Ambient = new Vector3(0.35f, 0.36f, 0.42f),
            AmbientGround = new Vector3(0.12f, 0.1f, 0.08f),
            Sky = Vector3.Zero,
            Sun = new DirectionalLight(Vector3.Normalize(new Vector3(0.5f, -0.8f, -0.6f)), new Vector3(2.4f, 2.2f, 1.95f)),
        };
        env.Shadows.Enabled = false;
        env.Reflections.Intensity = 0.8f;
        env.Reflections.Sky = new Vector3(0.9f, 0.88f, 0.85f);
        env.Reflections.Ground = new Vector3(0.12f, 0.1f, 0.09f);
        var rim = new SimObject(_ids--, "__rim");
        rim.AddComponent(new LightComponent { Type = LightType.Directional, Direction = Vector3.Normalize(new Vector3(-0.6f, -0.3f, 0.8f)), Color = new Vector3(0.75f, 0.85f, 1.1f), Intensity = 1.4f });
        scene.AddObject(rim);
        var fillL = new SimObject(_ids--, "__fill");
        fillL.AddComponent(new LightComponent { Type = LightType.Directional, Direction = Vector3.Normalize(new Vector3(0.7f, 0.1f, -0.5f)), Color = new Vector3(1f, 0.75f, 0.55f), Intensity = 0.5f });
        scene.AddObject(fillL);
        return (scene, cam, env);
    }

    public void Dispose()
    {
        var gl = Gfx.Ctx;
        if (gl.Gl is { } raw)
        foreach (var (pbo, fence, _, _, _) in _pending)
        {
            raw.DeleteBuffer(pbo);
            raw.DeleteSync(fence);
        }
        _pending.Clear();
        _big?.Dispose();
        if (_dstFbo != 0)
            gl.DeleteFramebuffer(_dstFbo);
        _r?.Dispose();
    }
}
