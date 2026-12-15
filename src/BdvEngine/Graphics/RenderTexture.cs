using System.Numerics;
using Silk.NET.OpenGL;

namespace BdvEngine;

// Script-usable offscreen rendering: render textures + full-screen shader passes (three.js WebGLRenderTarget +
// ShaderPass / FullScreenQuad, without three). Built for multi-pass 2D effects driven from game code — feedback buffers
// (ping-pong), blur / bloom chains, a CRT — drawing into textures (map them on a material, sample them in the next pass)
// or straight to the window from the HUD pass. Everything goes through Gfx.Ctx, so it runs on WebGPU and on OpenGL.
//
//   var a = new RenderTexture("glow", 683, 384);                     // Rgba16f, linear filtering, clamped
//   var blur = new FullscreenPass("blur", @"
//       uniform sampler2D tSrc; uniform vec2 uDir; in vec2 v_uv; out vec4 fragColor;
//       void main() { vec2 t = uDir / u_resolution; fragColor = (texture(tSrc, v_uv - t) + texture(tSrc, v_uv) + texture(tSrc, v_uv + t)) / 3.0; }");
//   blur.SetTexture("tSrc", source).Set("uDir", 1, 0).Draw(a);       // Process: render now, into a
//   final.SetTexture("tSrc", a).DrawToScreen();                      // OnHud: draw over the window
//
// Orientation: like every engine texture, row 0 of a render texture is v = 0 (GL convention, both backends). A pass that
// samples `tSrc` at `v_uv` keeps the source's orientation, so canvas / image textures (row 0 = top) stay upright through
// any chain of passes.

/// <summary>Texel storage of a <see cref="RenderTexture"/>.</summary>
public enum RenderTextureFormat
{
    /// <summary>8 bits per channel, linear (values clamp to 0..1).</summary>
    Rgba8,
    /// <summary>Half float per channel: values above 1 survive (HDR, glow, feedback buffers). The default.</summary>
    Rgba16f,
    /// <summary>32-bit float per channel (filterable where the device supports it).</summary>
    Rgba32f,
}

/// <summary>How a <see cref="FullscreenPass"/> combines with what the target already holds.</summary>
public enum PassBlend
{
    /// <summary>Replace (opaque). The default.</summary>
    None,
    /// <summary>Premultiplied alpha over: <c>src + dst × (1 − src.a)</c>.</summary>
    Alpha,
    /// <summary>Additive: <c>src + dst</c>.</summary>
    Add,
}

/// <summary>
/// An offscreen colour target with an engine <see cref="BdvEngine.Texture"/> over it: draw into it with
/// <see cref="FullscreenPass.Draw(RenderTexture)"/> (or <see cref="Clear"/>), then sample <see cref="Texture"/> in another pass,
/// map it on a material, or show it in a <c>Gui.Image</c>. The Texture object stays the same across <see cref="Resize"/>.
/// No depth buffer (2D passes). Clamped to the edge; linear or nearest filtering (<see cref="Smooth"/>); starts cleared to 0.
/// </summary>
public sealed class RenderTexture : IDisposable
{
    public string Name
    {
        get;
    }
    /// <summary>The colour attachment as an engine texture (linear data — not sRGB).</summary>
    public Texture Texture
    {
        get;
    }
    public int Width
    {
        get; private set;
    }
    public int Height
    {
        get; private set;
    }
    public RenderTextureFormat Format
    {
        get;
    }
    private uint _fbo;
    private bool _smooth, _repeat;

    public RenderTexture(string name, int width, int height, RenderTextureFormat format = RenderTextureFormat.Rgba16f, bool smooth = true)
    {
        if (!Gfx.HasGpu)
            throw new InvalidOperationException($"RenderTexture '{name}': no GPU context yet (create it in Ready/Process, not at load)");
        Name = name;
        Format = format;
        _smooth = smooth;
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        Texture = Texture.CreateBlank(name, width, height);
        _fbo = Gfx.Ctx.GenFramebuffer();
        Allocate(width, height);
    }

    /// <summary>Linear (true, default) or nearest (false) sampling of <see cref="Texture"/>.</summary>
    public bool Smooth
    {
        get => _smooth; set
        {
            if (_smooth == value)
                return;
            _smooth = value;
            ApplySampling();
        }
    }

    /// <summary>Repeat instead of clamping to the edge when sampled outside 0..1.</summary>
    public bool Repeat
    {
        get => _repeat; set
        {
            if (_repeat == value)
                return;
            _repeat = value;
            ApplySampling();
        }
    }

    /// <summary>The framebuffer object (for engine code that renders into it with its own draws; call
    /// <see cref="MarkChanged"/> after them).</summary>
    public uint Fbo => _fbo;

    /// <summary>[dom-gpu] Bumped whenever the texels change through this API: <see cref="FullscreenPass.Draw(RenderTexture)"/>
    /// into it, <see cref="Clear"/>, <see cref="Resize"/>. A DOM GPU canvas showing it (<c>HTMLCanvasElement.getGpuContext</c>)
    /// repaints layers that hold it only when it changes.</summary>
    public long ContentVersion
    {
        get; private set;
    }
    /// <summary>[dom-gpu] The texels were changed by other means (draws into <see cref="Fbo"/> through <c>Gfx.Ctx</c>).</summary>
    public void MarkChanged() => ContentVersion++;

    /// <summary>Reallocate for a new size (contents become 0). The <see cref="Texture"/> object is kept.</summary>
    public void Resize(int width, int height)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        if (width == Width && height == Height)
            return;
        Allocate(width, height);
    }

    private unsafe void Allocate(int w, int h)
    {
        var gl = Gfx.Ctx;
        Width = w;
        Height = h;
        var (ifmt, ptype, ttype) = Format switch
        {
            RenderTextureFormat.Rgba8 => (InternalFormat.Rgba8, PixelType.UnsignedByte, TexelType.UnsignedByte),
            RenderTextureFormat.Rgba32f => (InternalFormat.Rgba32f, PixelType.Float, TexelType.Float),
            _ => (InternalFormat.Rgba16f, PixelType.HalfFloat, TexelType.HalfFloat),
        };
        gl.GetInteger(GetPName.DrawFramebufferBinding, out int prevFbo);
        FullscreenPass.ForgetBindings();
        Texture.Bind();
        gl.TexImage2D(TextureTarget.Texture2D, 0, ifmt, (uint)w, (uint)h, 0, PixelFormat.Rgba, ptype, (void*)0);
        Texture.SetStorage(w, h, ttype);
        ApplySampling();
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo);
        gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, Texture.GlHandle, 0);
        var status = gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)prevFbo);
        if (status != GLEnum.FramebufferComplete)
            throw new InvalidOperationException($"RenderTexture '{Name}': framebuffer incomplete ({status}) at {w}x{h} {Format}");
        Clear(0, 0, 0, 0);
    }

    private void ApplySampling()
    {
        var gl = Gfx.Ctx;
        FullscreenPass.ForgetBindings();
        Texture.Bind();
        int f = _smooth ? (int)TextureMinFilter.Linear : (int)TextureMinFilter.Nearest;
        int wrap = _repeat ? (int)TextureWrapMode.Repeat : (int)TextureWrapMode.ClampToEdge;
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, f);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, f);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, wrap);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, wrap);
    }

    /// <summary>Fill the whole texture with a colour, now.</summary>
    public void Clear(float r, float g, float b, float a)
    {
        var gl = Gfx.Ctx;
        var saved = PassState.Save(gl);
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo);
        gl.Viewport(0, 0, (uint)Width, (uint)Height);
        if (saved.Scissor)
            gl.Disable(EnableCap.ScissorTest);
        gl.ClearColor(r, g, b, a);
        gl.Clear((uint)ClearBufferMask.ColorBufferBit);
        saved.Restore(gl);
        ContentVersion++;   // [dom-gpu]
    }

    /// <summary>Copy the rectangle (<paramref name="x0"/>, <paramref name="y0"/>)–(<paramref name="x1"/>, <paramref name="y1"/>)
    /// of the framebuffer being drawn right now (its pixels, y up) into this whole target, scaled to fit (linear filtering
    /// when <paramref name="smooth"/>): a thumbnail of the frame so far, recorded at this point of the frame. Read it with
    /// <see cref="ReadPixelsAsync"/>. Both framebuffer bindings are left on the one being drawn.</summary>
    public void CopyFromCurrent(int x0, int y0, int x1, int y1, bool smooth = true)
    {
        var gl = Gfx.Ctx;
        gl.GetInteger(GetPName.DrawFramebufferBinding, out int src);
        gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, (uint)src);
        gl.BindFramebuffer(FramebufferTarget.DrawFramebuffer, _fbo);
        gl.BlitFramebuffer(x0, y0, x1, y1, 0, 0, Width, Height, ClearBufferMask.ColorBufferBit,
                           smooth ? BlitFramebufferFilter.Linear : BlitFramebufferFilter.Nearest);
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)src);
        ContentVersion++;
    }

    /// <summary>Read the texels back (blocking; for tests and debugging): RGBA floats, row 0 = v 0.</summary>
    public unsafe float[] ReadPixels()
    {
        var gl = Gfx.Ctx;
        var saved = PassState.Save(gl);
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo);
        var data = new float[Width * Height * 4];
        fixed (float* p = data)
            gl.ReadPixels(0, 0, (uint)Width, (uint)Height, PixelFormat.Rgba, PixelType.Float, p);
        saved.Restore(gl);
        return data;
    }

    /// <summary>[malleus-perf2] Start reading the texels back without waiting (no GPU stall): <c>Poll()</c> the request on later
    /// frames, then read its <c>Data</c> (row 0 = v 0; RGBA8 targets give bytes, Rgba16f half floats, Rgba32f floats). Pass the
    /// previous request as <paramref name="reuse"/> to read again without allocating.</summary>
    public GpuReadbackRequest ReadPixelsAsync(GpuReadbackRequest? reuse = null)
    {
        var req = reuse ?? new GpuReadbackRequest();
        var gl = Gfx.Ctx;
        var saved = PassState.Save(gl);
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo);
        var (ptype, bpp) = Format switch
        {
            RenderTextureFormat.Rgba8 => (PixelType.UnsignedByte, 4),
            RenderTextureFormat.Rgba32f => (PixelType.Float, 16),
            _ => (PixelType.HalfFloat, 8)
        };
        req.Start(_fbo, Texture.GlHandle, 0, Width, Height, bpp, PixelFormat.Rgba, ptype);
        saved.Restore(gl);
        return req;
    }

    /// <summary>Save as a PNG (blocking; for tests and debugging). Values are clamped; <paramref name="srgbEncode"/> encodes
    /// linear values for display. Row 0 (v = 0) is the PNG's top row, like the textures made from images and canvases.</summary>
    public void SavePng(string path, bool srgbEncode = true)
    {
        var f = ReadPixels();
        var rgba = new byte[Width * Height * 4];
        for (int i = 0; i < f.Length; i++)
        {
            float v = Math.Clamp(f[i], 0f, 1f);
            if (srgbEncode && (i & 3) != 3)
                v = v <= 0.0031308f ? v * 12.92f : 1.055f * MathF.Pow(v, 1f / 2.4f) - 0.055f;
            rgba[i] = (byte)MathF.Round(v * 255f);
        }
        PngWriter.SavePng(path, Width, Height, rgba);
    }

    public void Dispose()
    {
        if (_fbo != 0 && Gfx.HasGpu)
        {
            Gfx.Ctx.DeleteFramebuffer(_fbo);
            _fbo = 0;
        }
        Texture.Dispose();
    }
}

/// <summary>
/// A full-screen shader pass (three.js <c>ShaderPass</c> / <c>FullScreenQuad</c> with a <c>ShaderMaterial</c>): GLSL 410
/// fragment source over one screen-covering triangle, with uniforms and textures kept on the pass.
/// <list type="bullet">
/// <item>The fragment gets <c>in vec2 v_uv</c> (0..1 across the drawn area, (0,0) at v = 0 / the bottom of the window) and
/// declares <c>out vec4 fragColor</c>. Built-in uniforms (declare the ones you use): <c>vec2 u_resolution</c> = the drawn
/// area in pixels, <c>vec2 u_offset</c> = its origin in the target (so <c>gl_FragCoord.xy - u_offset</c> is the pixel inside
/// the area, y up).</item>
/// <item><see cref="Set(string, float)"/> & co. keep a value until changed (only changed values are uploaded; a uniform the
/// shader doesn't declare is ignored); <see cref="SetTexture(string, Texture)"/> binds a texture to a sampler (units are
/// assigned in call order) — it is sampled with the texture's own filtering / wrap.</item>
/// <item><see cref="Draw(RenderTexture)"/> renders into a render texture, now (from Process, OnHud, anywhere); an opaque
/// pass replaces the whole target (it starts from a clear: no read of the old contents, cheap on tile GPUs).
/// <see cref="DrawToScreen()"/> renders into the frame being drawn — call it from the HUD pass (<c>OnHud</c>): it draws
/// after whatever the HUD queued before it and before what follows. Output values go to the window as they are
/// (the window is not sRGB: encode linear colour yourself).</item>
/// <item>The previous framebuffer, viewport, scissor / depth / cull / blend state are restored after each draw — or once,
/// for a run of passes between <see cref="BeginChain"/> and <see cref="EndChain"/> (cheaper: a bloom chain, a pipeline;
/// inside a chain the passes also skip re-binding textures and the vertex array, so only passes and RenderTexture calls
/// belong between the two).</item>
/// </list>
/// </summary>
public sealed class FullscreenPass : IDisposable
{
    private struct Uniform
    {
        public string Name;
        public int Kind;          // 1..4 = float components, 0 = int
        public Vector4 V;
        public int I;
        public Shader.Location Loc;
        public bool Resolved, Dirty;
    }

    private struct Sampler
    {
        public string Name;
        public Texture? Tex;
        public uint Gl;   // [pipeline] a frame-graph texture (SetTexture(name, ctx, tex))
        public Shader.Location Loc;
        public bool Resolved;
    }

    private readonly FullscreenShader _shader;
    private Uniform[] _u = new Uniform[16];
    private int _uCount;
    private Sampler[] _s = new Sampler[4];
    private int _sCount;
    private Shader.Location _locRes, _locOff;
    private Vector2 _lastRes = new(-1), _lastOff = new(-1);
    private bool _builtinsResolved;
    private uint _vao;

    public string Name
    {
        get;
    }
    /// <summary>The compiled program (a <see cref="FullscreenShader"/>).</summary>
    public FullscreenShader Shader => _shader;
    /// <summary>How the pass combines with the target (default <see cref="PassBlend.None"/>: replace).</summary>
    public PassBlend Blend { get; set; } = PassBlend.None;

    /// <param name="fragment">GLSL 410 fragment source (the <c>#version</c> line is added when missing).</param>
    /// <param name="vertex">Optional vertex stage replacing <see cref="FullscreenShader.VertexSource"/>.</param>
    public FullscreenPass(string name, string fragment, string? vertex = null)
    {
        if (!Gfx.HasGpu)
            throw new InvalidOperationException($"FullscreenPass '{name}': no GPU context yet (create it in Ready/Process, not at load)");
        Name = name;
        _shader = new FullscreenShader(name, fragment, vertex);
    }

    // ── uniforms ──
    private int Slot(string name)
    {
        for (int i = 0; i < _uCount; i++)
        if (ReferenceEquals(_u[i].Name, name) || _u[i].Name == name)
            return i;
        if (_uCount == _u.Length)
            Array.Resize(ref _u, _u.Length * 2);
        _u[_uCount].Name = name;
        _u[_uCount].Kind = -1;
        return _uCount++;
    }

    private FullscreenPass Put(string name, int kind, Vector4 v)
    {
        int i = Slot(name);   // (may grow _u: index first, then take the element)
        ref var u = ref _u[i];
        if (u.Kind != kind || u.V != v)
        {
            u.Kind = kind;
            u.V = v;
            u.Dirty = true;
        }
        return this;
    }

    public FullscreenPass Set(string name, float x) => Put(name, 1, new Vector4(x, 0, 0, 0));
    public FullscreenPass Set(string name, float x, float y) => Put(name, 2, new Vector4(x, y, 0, 0));
    public FullscreenPass Set(string name, float x, float y, float z) => Put(name, 3, new Vector4(x, y, z, 0));
    public FullscreenPass Set(string name, float x, float y, float z, float w) => Put(name, 4, new Vector4(x, y, z, w));
    public FullscreenPass Set(string name, Vector2 v) => Put(name, 2, new Vector4(v, 0, 0));
    public FullscreenPass Set(string name, Vector3 v) => Put(name, 3, new Vector4(v, 0));
    public FullscreenPass Set(string name, Vector4 v) => Put(name, 4, v);
    /// <summary>An <c>int</c> / <c>bool</c> uniform.</summary>
    public FullscreenPass SetInt(string name, int v)
    {
        int i = Slot(name);
        ref var u = ref _u[i];
        if (u.Kind != 0 || u.I != v)
        {
            u.Kind = 0;
            u.I = v;
            u.Dirty = true;
        }
        return this;
    }

    /// <summary>Bind <paramref name="texture"/> to the sampler uniform <paramref name="name"/> (null unbinds).</summary>
    public FullscreenPass SetTexture(string name, Texture? texture)
    {
        for (int i = 0; i < _sCount; i++)
            if (ReferenceEquals(_s[i].Name, name) || _s[i].Name == name)
            {
                _s[i].Tex = texture;
                _s[i].Gl = 0;
                return this;
            }
        if (_sCount == _s.Length)
            Array.Resize(ref _s, _s.Length * 2);
        _s[_sCount].Name = name;
        _s[_sCount].Tex = texture;
        _sCount++;
        return this;
    }

    /// <summary>[pipeline] Bind a frame-graph texture to a sampler (inside a pass's <c>Execute</c>; valid for that frame).</summary>
    public FullscreenPass SetTexture(string name, RgContext ctx, RgTexture texture)
    {
        uint gl = ctx.Gl(texture);
        for (int i = 0; i < _sCount; i++)
            if (ReferenceEquals(_s[i].Name, name) || _s[i].Name == name)
            {
                _s[i].Tex = null;
                _s[i].Gl = gl;
                return this;
            }
        if (_sCount == _s.Length)
            Array.Resize(ref _s, _s.Length * 2);
        _s[_sCount].Name = name;
        _s[_sCount].Tex = null;
        _s[_sCount].Gl = gl;
        _sCount++;
        return this;
    }

    /// <summary>Bind a render texture's <see cref="RenderTexture.Texture"/> to a sampler.</summary>
    public FullscreenPass SetTexture(string name, RenderTexture? target) => SetTexture(name, target?.Texture);

    // ── chains ──
    private static int _chainDepth;
    private static PassState _chainSaved;
    private static bool _chainBlend;
    // inside a chain nobody else draws: skip re-binding what the previous pass left bound
    private static uint _chainVao;
    private static readonly Texture?[] _chainTex = new Texture?[16];
    private static int _chainActiveUnit;

    /// <summary>Start a run of passes: the GL state is saved once here and restored by <see cref="EndChain"/>, instead of
    /// around every draw. Nests (only the outermost pair saves / restores).</summary>
    public static void BeginChain()
    {
        if (_chainDepth++ > 0)
            return;
        var gl = Gfx.Ctx;
        _chainSaved = PassState.Save(gl);
        _chainSaved.DisableForPasses(gl);
        _chainBlend = false;
        _chainVao = 0;
        Array.Clear(_chainTex);
        _chainActiveUnit = -1;
    }

    /// <summary>Forget the texture bindings a chain remembers (something else bound textures meanwhile).</summary>
    internal static void ForgetBindings()
    {
        Array.Clear(_chainTex);
    }

    /// <summary>End the run started by <see cref="BeginChain"/>: restore the saved framebuffer, viewport and state.</summary>
    public static void EndChain()
    {
        if (_chainDepth == 0 || --_chainDepth > 0)
            return;
        var gl = Gfx.Ctx;
        if (_chainBlend)
            gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        if (_chainVao != 0)
            gl.BindVertexArray(0);
        if (_chainActiveUnit > 0)
            gl.ActiveTexture(TextureUnit.Texture0);
        _chainVao = 0;
        Array.Clear(_chainTex);
        _chainSaved.Restore(gl);
    }

    // ── drawing ──

    /// <summary>Render the pass over the whole of <paramref name="target"/>, now.</summary>
    public void Draw(RenderTexture target)
    {
        DrawInto(target.Fbo, target.Width, target.Height);
        target.MarkChanged();
    }

    /// <summary>[pipeline] Render the pass over a whole framebuffer of <paramref name="width"/> × <paramref name="height"/>
    /// (a <see cref="RenderTarget"/>'s layer or slice), now.</summary>
    internal void DrawInto(uint fbo, int width, int height)
    {
        var gl = Gfx.Ctx;
        bool chained = _chainDepth > 0;
        PassState saved = default;
        // [perf-gpu] BDV_GPU_PASSES=1: every full-screen pass is its own row ("pass: <name> <w>x<h>") in the bench's gpuPasses
        int prevLab = -1;
        if (Rhi.RhiGl.PassLabels && Gfx.Rhi is { } lrhi)
        {
            prevLab = lrhi.PassLabelId;
            lrhi.SetPassLabel(PassLabel(width, height));
        }
        if (!chained)
        {
            saved = PassState.Save(gl);
            saved.DisableForPasses(gl);
        }
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, fbo);
        gl.Viewport(0, 0, (uint)width, (uint)height);
        if (Blend == PassBlend.None)
        {
            // the pass replaces every texel: start from a clear (a load-op clear on WebGPU / tile GPUs, not a read)
            gl.ClearColor(0, 0, 0, 0);
            gl.Clear((uint)ClearBufferMask.ColorBufferBit);
        }
        Render(gl, 0, 0, width, height);
        if (!chained)
        {
            if (Blend != PassBlend.None)
                gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
            saved.Restore(gl);
        }
        if (prevLab >= 0)
            Gfx.Rhi!.PassLabelId = prevLab;
    }

    private string? _labStr; private int _labW, _labH;
    private string PassLabel(int w, int h)
    {
        if (_labStr == null || _labW != w || _labH != h)
        {
            _labStr = $"pass: {Name} {w}x{h}";
            _labW = w;
            _labH = h;
        }
        return _labStr;
    }

    /// <summary>Render the pass over the whole frame being drawn (the window, or the target the engine draws the frame
    /// into). Call it from the HUD pass (<c>OnHud</c>).</summary>
    public void DrawToScreen()
    {
        var gl = Gfx.Ctx;
        FlushHud();
        var saved = PassState.Save(gl);
        if (saved.Vw <= 0 || saved.Vh <= 0)
            return;   // minimised window: nothing to draw into
        saved.DisableForPasses(gl);
        Render(gl, saved.Vx, saved.Vy, saved.Vw, saved.Vh);   // (the viewport is already the frame's)
        if (Blend != PassBlend.None)
            gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        saved.Restore(gl);
    }

    /// <summary>Render the pass into a rectangle of the frame being drawn, in HUD units (window pixels, top-left origin —
    /// the coordinates of <c>OnHud</c> drawing and <c>InputManager.GetMousePosition()</c>). Call it from <c>OnHud</c>.</summary>
    public void DrawToScreen(float x, float y, float w, float h)
    {
        var gl = Gfx.Ctx;
        FlushHud();
        var saved = PassState.Save(gl);
        float s = Gfx.WindowWidth > 0 ? saved.Vw / (float)Gfx.WindowWidth : 1f;
        float sy = Gfx.WindowHeight > 0 ? saved.Vh / (float)Gfx.WindowHeight : 1f;
        int px0 = (int)MathF.Round(x * s), px1 = (int)MathF.Round((x + w) * s);
        int py0 = (int)MathF.Round(y * sy), py1 = (int)MathF.Round((y + h) * sy);
        int rw = px1 - px0, rh = py1 - py0;
        if (rw > 0 && rh > 0)
        {
            saved.DisableForPasses(gl);
            gl.Viewport(saved.Vx + px0, saved.Vy + saved.Vh - py1, (uint)rw, (uint)rh);
            Render(gl, saved.Vx + px0, saved.Vy + saved.Vh - py1, rw, rh);
            if (Blend != PassBlend.None)
                gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        }
        saved.Restore(gl);
    }

    /// <summary>Draw what the HUD queued so far (sprites, styled UI, Draw shapes) so this pass lands on top of it, in order.</summary>
    private void FlushHud()
    {
        SpriteBatcher.Flush();
        Gui.UiDraw.Flush();
        BdvEngine.Draw.Flush(_shader);
    }

    /// <summary>The draw itself, into the bound framebuffer and viewport (x, y, w, h = that viewport, for the built-ins);
    /// depth / cull / scissor are off and blend is off unless this pass blends.</summary>
    private void Render(GfxContext gl, int x, int y, int w, int h)
    {
        var sh = _shader;
        bool chained = _chainDepth > 0;
        sh.Use();
        if (!_builtinsResolved)
        {
            _locRes = sh.UniformIfPresent("u_resolution");
            _locOff = sh.UniformIfPresent("u_offset");
            _builtinsResolved = true;
        }
        var res = new Vector2(w, h);
        var off = new Vector2(x, y);
        if (res != _lastRes && BdvEngine.Shader.IsPresent(_locRes))
            sh.SetUniform(_locRes, res);
        if (off != _lastOff && BdvEngine.Shader.IsPresent(_locOff))
            sh.SetUniform(_locOff, off);
        _lastRes = res;
        _lastOff = off;
        for (int i = 0; i < _uCount; i++)
        {
            ref var u = ref _u[i];
            if (!u.Resolved)
            {
                u.Loc = sh.UniformIfPresent(u.Name);
                u.Resolved = true;
                u.Dirty = true;
            }
            if (!u.Dirty)
                continue;
            u.Dirty = false;
            if (!BdvEngine.Shader.IsPresent(u.Loc))
                continue;
            switch (u.Kind)
            {
                case 0:
                    sh.SetUniform(u.Loc, u.I);
                    break;
                case 1:
                    sh.SetUniform(u.Loc, u.V.X);
                    break;
                case 2:
                    sh.SetUniform(u.Loc, new Vector2(u.V.X, u.V.Y));
                    break;
                case 3:
                    sh.SetUniform(u.Loc, new Vector3(u.V.X, u.V.Y, u.V.Z));
                    break;
                case 4:
                    sh.SetUniform(u.Loc, u.V);
                    break;
            }
        }
        for (int i = 0; i < _sCount; i++)
        {
            ref var s = ref _s[i];
            if (!s.Resolved)
            {
                s.Loc = sh.UniformIfPresent(s.Name);
                s.Resolved = true;
                if (BdvEngine.Shader.IsPresent(s.Loc))
                    sh.SetUniform(s.Loc, i);   // program state: the unit never changes
            }
            if (chained && i < _chainTex.Length)
            {
                if (s.Tex != null && ReferenceEquals(_chainTex[i], s.Tex))
                    continue;
                _chainTex[i] = s.Tex;
                _chainActiveUnit = i;
            }
            if (s.Tex != null)
                s.Tex.Activate(i);
            else
            {
                gl.ActiveTexture(TextureUnit.Texture0 + i);
                gl.BindTexture(TextureTarget.Texture2D, s.Gl);
            }   // (0 = unbound)
        }
        if (!chained && _sCount > 1)
            gl.ActiveTexture(TextureUnit.Texture0);

        switch (Blend)
        {
            case PassBlend.None:
                if (_chainDepth > 0 && _chainBlend)
                {
                    gl.Disable(EnableCap.Blend);
                    _chainBlend = false;
                }
                break;
            case PassBlend.Alpha:
                gl.Enable(EnableCap.Blend);
                gl.BlendFuncSeparate(BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha, BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha);
                if (_chainDepth > 0)
                    _chainBlend = true;
                break;
            case PassBlend.Add:
                gl.Enable(EnableCap.Blend);
                gl.BlendFunc(BlendingFactor.One, BlendingFactor.One);
                if (_chainDepth > 0)
                    _chainBlend = true;
                break;
        }
        if (_vao == 0)
            _vao = gl.GenVertexArray();
        if (!chained || _chainVao != _vao)
        {
            gl.BindVertexArray(_vao);
            if (chained)
                _chainVao = _vao;
        }
        gl.DrawArrays(PrimitiveType.Triangles, 0, 3);
        GLStats.IncDrawCalls(3);
        if (!chained)
            gl.BindVertexArray(0);
    }

    public void Dispose()
    {
        _shader.Dispose();
        if (_vao != 0 && Gfx.HasGpu)
        {
            Gfx.Ctx.DeleteVertexArray(_vao);
            _vao = 0;
        }
    }
}

/// <summary>The bits of GL state a pass changes, saved and restored around it.</summary>
internal readonly struct PassState
{
    public readonly int Fbo, Vx, Vy, Vw, Vh;
    public readonly bool Depth, Cull, Scissor, Blend;

    private PassState(int fbo, int vx, int vy, int vw, int vh, bool depth, bool cull, bool scissor, bool blend)
    {
        Fbo = fbo;
        Vx = vx;
        Vy = vy;
        Vw = vw;
        Vh = vh;
        Depth = depth;
        Cull = cull;
        Scissor = scissor;
        Blend = blend;
    }

    public static PassState Save(GfxContext gl)
    {
        gl.GetInteger(GetPName.DrawFramebufferBinding, out int fbo);
        Span<int> vp = stackalloc int[4];
        gl.GetInteger(GetPName.Viewport, vp);
        return new PassState(fbo, vp[0], vp[1], vp[2], vp[3],
            gl.IsEnabled(EnableCap.DepthTest), gl.IsEnabled(EnableCap.CullFace), gl.IsEnabled(EnableCap.ScissorTest), gl.IsEnabled(EnableCap.Blend));
    }

    /// <summary>Full-screen passes never depth-test, cull or scissor, and blend only when asked.</summary>
    public void DisableForPasses(GfxContext gl)
    {
        if (Depth)
            gl.Disable(EnableCap.DepthTest);
        if (Cull)
            gl.Disable(EnableCap.CullFace);
        if (Scissor)
            gl.Disable(EnableCap.ScissorTest);
        if (Blend)
            gl.Disable(EnableCap.Blend);
    }

    public void Restore(GfxContext gl)
    {
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)Fbo);
        gl.Viewport(Vx, Vy, (uint)Vw, (uint)Vh);
        if (Depth)
            gl.Enable(EnableCap.DepthTest);
        if (Cull)
            gl.Enable(EnableCap.CullFace);
        if (Scissor)
            gl.Enable(EnableCap.ScissorTest);
        if (Blend)
            gl.Enable(EnableCap.Blend);
        else
            gl.Disable(EnableCap.Blend);
    }
}

/// <summary>
/// The GPU time of a stretch of rendering: <see cref="Begin"/> / <see cref="End"/> around it, every frame (GL timer queries
/// on OpenGL, render-pass timestamps on WebGPU). Results are read a few frames later and never block; <see cref="Ms"/> is
/// the mean of the last <see cref="Window"/> samples. Timers can't nest or overlap (one GL time-elapsed query at a time).
/// </summary>
public sealed class GpuTimer : IDisposable
{
    private readonly uint[] _q = new uint[6];
    private readonly bool[] _pending = new bool[6];
    private int _next;
    private bool _open;
    private readonly double[] _hist, _busy;
    private int _histN, _histCount;

    /// <param name="window">How many samples <see cref="Ms"/> averages.</param>
    public GpuTimer(int window = 60)
    {
        _hist = new double[Math.Max(1, window)];
        _busy = new double[_hist.Length];
    }

    /// <summary>The newest sample's busy time (ms): on WebGPU the sum of the timed render passes' own durations, without the
    /// idle gaps between them that <see cref="LastMs"/> (first pass start to last pass end) includes; = LastMs on OpenGL.</summary>
    public double LastBusyMs
    {
        get; private set;
    }
    /// <summary>Mean busy time of the last <see cref="Window"/> samples (ms), see <see cref="LastBusyMs"/>.</summary>
    public double BusyMs
    {
        get
        {
            if (_histCount == 0)
                return 0;
            double s = 0;
            for (int i = 0; i < _histCount; i++)
                s += _busy[i];
            return s / _histCount;
        }
    }

    /// <summary>Samples averaged by <see cref="Ms"/>.</summary>
    public int Window => _hist.Length;
    /// <summary>The newest resolved sample (ms), 0 before the first.</summary>
    public double LastMs
    {
        get; private set;
    }
    /// <summary>Mean of the last <see cref="Window"/> resolved samples (ms), 0 before the first.</summary>
    public double Ms
    {
        get
        {
            if (_histCount == 0)
                return 0;
            double s = 0;
            for (int i = 0; i < _histCount; i++)
                s += _hist[i];
            return s / _histCount;
        }
    }
    /// <summary>The smallest of the last <see cref="Window"/> samples (ms): the cost with the least interference from other
    /// GPU work and clock ramps.</summary>
    public double MinMs
    {
        get
        {
            double m = double.MaxValue;
            for (int i = 0; i < _histCount; i++)
            if (_hist[i] > 0)
                m = Math.Min(m, _hist[i]);
            return m == double.MaxValue ? 0 : m;
        }
    }
    /// <summary>Resolved samples so far.</summary>
    public int Samples
    {
        get; private set;
    }
    /// <summary>[malleus-perf] The newest sample's GPU timestamps (ns, WebGPU; 0 on GL): first pass start, last pass end.</summary>
    public ulong LastBeginNs
    {
        get; private set;
    }
    public ulong LastEndNs
    {
        get; private set;
    }
    /// <summary>[malleus-perf] Frames not timed because the oldest query's result had not arrived (no waiting for the GPU).</summary>
    public int Skipped
    {
        get; private set;
    }

    /// <summary>[webgpu] Measure every frame's whole GPU time (<see cref="FrameMs"/>); on by default while the stats box shows.
    /// No effect on OpenGL.</summary>
    public static bool FrameTiming
    {
        get => Gfx.Rhi?.FrameTiming ?? false;
        set
        {
            if (Gfx.Rhi != null)
                Gfx.Rhi.FrameTiming = value;
        }
    }
    /// <summary>[webgpu] The last measured frame's GPU time in ms (its first render pass to its last), while
    /// <see cref="FrameTiming"/> is on; 0 on OpenGL.</summary>
    public static double FrameMs => Gfx.Rhi?.GpuFrameMs ?? 0;

    public void Begin()
    {
        if (_open || !Gfx.HasGpu)
            return;
        var gl = Gfx.Ctx;
        int slot = _next;
        _next = (_next + 1) % _q.Length;
        if (_q[slot] == 0)
            _q[slot] = gl.GenQuery();
        else if (_pending[slot])
        {
            // the oldest slot: issued _q.Length frames ago, normally finished. [malleus-perf] Never wait for it: on a GPU
            // shared with other processes (or a frame queue running behind) GL_QUERY_RESULT blocked the main thread inside
            // render until the GPU caught up (MALLEUS's per-frame sky timer: render CPU 12.4 ms against 5.0 ms of thread
            // CPU). A result not available yet skips this frame's timing instead; the slot stays pending.
            gl.GetQueryObject(_q[slot], QueryObjectParameterName.ResultAvailable, out int avail);
            if (avail == 0)
            {
                _next = slot;
                Skipped++;
                return;
            }
            gl.GetQueryObject(_q[slot], QueryObjectParameterName.Result, out ulong ns);
            LastMs = ns / 1e6;
            // [webgpu] the passes' own durations (no gaps); GL's time-elapsed query has no gaps to remove
            LastBusyMs = Gfx.Rhi is { } rhi ? rhi.GetQueryBusyNs(_q[slot]) / 1e6 : LastMs;
            // [malleus-perf] the raw range (WebGPU): pipeline stats attribute overlapping passes end to end
            if (Gfx.Rhi is { } rhi2 && rhi2.GetQueryRangeNs(_q[slot], out var b0, out var e0))
            {
                LastBeginNs = b0;
                LastEndNs = e0;
            }
            else
            {
                LastBeginNs = LastEndNs = 0;
            }
            _hist[_histN] = LastMs;
            _busy[_histN] = LastBusyMs;
            _histN = (_histN + 1) % _hist.Length;
            _histCount = Math.Min(_histCount + 1, _hist.Length);
            Samples++;
        }
        gl.BeginQuery(QueryTarget.TimeElapsed, _q[slot]);
        _pending[slot] = true;
        _open = true;
    }

    public void End()
    {
        if (!_open)
            return;
        Gfx.Ctx.EndQuery(QueryTarget.TimeElapsed);
        _open = false;
    }

    public void Dispose()
    {
        if (!Gfx.HasGpu)
            return;
        var gl = Gfx.Ctx;
        if (_open)
            End();
        foreach (var q in _q)
        if (q != 0)
            gl.DeleteQuery(q);
    }
}
