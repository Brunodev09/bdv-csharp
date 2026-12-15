using Silk.NET.OpenGL;
using ETexture = BdvEngine.Texture;

namespace BdvEngine.Three.Renderers;

/// <summary>
/// GPU side of a <see cref="WebGLRenderTarget"/> (three's WebGLTextures.setupRenderTarget): one FBO, a colour texture of
/// the target's type (UnsignedByte → RGBA8 / SRGB8_ALPHA8, HalfFloat → RGBA16F, Float → RGBA32F; Red/RG formats too), and
/// a depth attachment — a sampleable depth texture when <c>rt.depthTexture</c> is set (UnsignedInt → DEPTH_COMPONENT24,
/// Float → DEPTH_COMPONENT32F, UnsignedShort → DEPTH_COMPONENT16, DepthStencil → DEPTH24_STENCIL8), else a renderbuffer
/// when <c>depthBuffer</c>. The textures are engine <see cref="ETexture"/>s over these GL objects, so materials and
/// ShaderMaterial uniforms sample them like any texture. (Re)allocated lazily on first use / after setSize.
/// [mrt] A target with <c>count</c> &gt; 1 has one colour texture per <c>rt.textures[i]</c> (each with that texture's own
/// type / format / colour space, as three), attached to COLOR_ATTACHMENT0 + i, all of them draw buffers (glDrawBuffers;
/// on WebGPU N colour targets in each pass and pipeline): a fragment output <c>layout(location = i) out</c> writes
/// attachment i, clears clear all of them, blending applies to each. Multisampled MRT: one multisampled renderbuffer per
/// attachment, resolved attachment by attachment.
/// </summary>
internal sealed class RenderTargetGpu
{
    private static GfxContext Gl => Gfx.Ctx;
    private static int _seq;

    public uint Fbo;
    /// <summary>Colour attachment 0 (= <see cref="Colors"/>[0]).</summary>
    public ETexture? Color;
    /// <summary>[mrt] One colour texture per attachment.</summary>
    public ETexture?[] Colors = Array.Empty<ETexture?>();
    public ETexture? Depth;
    public uint DepthRbo;
    /// <summary>[msaa] <c>samples</c> &gt; 0: draws go to <see cref="MsaaFbo"/> (multisampled colour + depth renderbuffers),
    /// resolved into <see cref="Fbo"/>'s textures after each render (three's updateMultisampleRenderTarget).</summary>
    public uint MsaaFbo, MsaaColorRbo, MsaaDepthRbo;
    /// <summary>[mrt][msaa] The multisampled colour renderbuffers of attachments 1.. and, per attachment ≥ 1, a pair of
    /// single-attachment framebuffers (multisampled source, texture destination) the resolve blits through.</summary>
    private uint[] _msaaExtraRbo = Array.Empty<uint>(), _resolveSrcFbo = Array.Empty<uint>(), _resolveDstFbo = Array.Empty<uint>();
    public int Samples;
    private bool _msaaDepthResolve, _msaaStencilResolve;
    /// <summary>The framebuffer draws and clears go to: the multisampled one of an MSAA target, else <see cref="Fbo"/>.</summary>
    public uint DrawFbo => MsaaFbo != 0 ? MsaaFbo : Fbo;
    public int Width, Height;
    /// <summary>Some colour attachment is sRGB-encoded (GL_FRAMEBUFFER_SRGB on while rendering).</summary>
    public bool Srgb;
    /// <summary>Formats of colour attachment 0.</summary>
    public InternalFormat ColorFormat;
    public PixelFormat ColorPixelFormat;
    public PixelType ColorPixelType;
    /// <summary>[mrt] Per-attachment formats.</summary>
    public InternalFormat[] ColorFormats = Array.Empty<InternalFormat>();
    public PixelFormat[] ColorPixelFormats = Array.Empty<PixelFormat>();
    private int _specKey = int.MinValue, _depthSampKey = int.MinValue;
    private int[] _colorSampKeys = Array.Empty<int>();

    /// <summary>Colour attachments of <paramref name="rt"/> (three: <c>rt.textures.length</c>).</summary>
    public static int Count(WebGLRenderTarget rt) => Math.Clamp(rt.textures.Count, 1, 8);

    private static int SpecKey(WebGLRenderTarget rt)
    {
        var d = rt.depthTexture;
        int colors = 0;
        int n = Count(rt);
        for (int i = 0; i < n; i++)
        {
            var t = rt.textures[i];
            colors = HashCode.Combine(colors, t.type, t.format, t.colorSpace);
        }
        return HashCode.Combine(rt.width, rt.height, colors, n, rt.depthBuffer, rt.stencilBuffer,
                                HashCode.Combine(d != null, d?.type ?? 0, d?.format ?? 0, rt.samples));
    }

    /// <summary>Allocate / reallocate when the size or format changed. Returns false for a 0-sized target.</summary>
    public bool Ensure(WebGLRenderTarget rt)
    {
        if (rt.width <= 0 || rt.height <= 0)
            return false;
        int key = SpecKey(rt);
        if (key != _specKey || Fbo == 0)
        {
            Allocate(rt);
            _specKey = key;
            Array.Fill(_colorSampKeys, int.MinValue);
            _depthSampKey = int.MinValue;
        }
        return true;
    }

    /// <summary>three's getInternalFormat(format, type, colorSpace) for a colour texture.</summary>
    private static (InternalFormat, PixelFormat, PixelType, bool srgb) Formats(Texture t)
    {
        bool srgb = t.type == THREE.UnsignedByteType && t.colorSpace == THREE.SRGBColorSpace && t.format == THREE.RGBAFormat;
        var (ifmt, pfmt, ptype) = (t.format, t.type) switch
        {
            (THREE.RedFormat, THREE.HalfFloatType) => (InternalFormat.R16f, PixelFormat.Red, PixelType.HalfFloat),
            (THREE.RedFormat, THREE.FloatType) => (InternalFormat.R32f, PixelFormat.Red, PixelType.Float),
            (THREE.RedFormat, _) => (InternalFormat.R8, PixelFormat.Red, PixelType.UnsignedByte),
            (THREE.RGFormat, THREE.HalfFloatType) => (InternalFormat.RG16f, PixelFormat.RG, PixelType.HalfFloat),
            (THREE.RGFormat, THREE.FloatType) => (InternalFormat.RG32f, PixelFormat.RG, PixelType.Float),
            (THREE.RGFormat, _) => (InternalFormat.RG8, PixelFormat.RG, PixelType.UnsignedByte),
            (_, THREE.HalfFloatType) => (InternalFormat.Rgba16f, PixelFormat.Rgba, PixelType.HalfFloat),
            (_, THREE.FloatType) => (InternalFormat.Rgba32f, PixelFormat.Rgba, PixelType.Float),
            _ => (srgb ? InternalFormat.Srgb8Alpha8 : InternalFormat.Rgba8, PixelFormat.Rgba, PixelType.UnsignedByte),
        };
        return (ifmt, pfmt, ptype, srgb);
    }

    private unsafe void Allocate(WebGLRenderTarget rt)
    {
        Release();
        var gl = Gl;
        Width = rt.width;
        Height = rt.height;
        var t = rt.texture;
        int count = Count(rt);
        Colors = new ETexture?[count];
        ColorFormats = new InternalFormat[count];
        ColorPixelFormats = new PixelFormat[count];
        _colorSampKeys = new int[count];
        Array.Fill(_colorSampKeys, int.MinValue);
        Srgb = false;

        Fbo = gl.GenFramebuffer();
        int n = _seq++;
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, Fbo);
        for (int i = 0; i < count; i++)
        {
            var (ifmt, pfmt, ptype, srgb) = Formats(rt.textures[i]);
            Srgb |= srgb;
            ColorFormats[i] = ifmt;
            ColorPixelFormats[i] = pfmt;
            if (i == 0)
            {
                ColorFormat = ifmt;
                ColorPixelFormat = pfmt;
                ColorPixelType = ptype;
            }
            var c = ETexture.CreateBlank(i == 0 ? "three_rt_color_" + n : $"three_rt_color_{n}_{i}", Width, Height);
            c.Bind();
            gl.TexImage2D(TextureTarget.Texture2D, 0, ifmt, (uint)Width, (uint)Height, 0, pfmt, ptype, (void*)0);
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, Fbo);
            gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0 + i, TextureTarget.Texture2D, c.GlHandle, 0);
            Colors[i] = c;
        }
        Color = Colors[0];
        if (count > 1)
            gl.DrawBuffers(count);   // [mrt] three's state.drawBuffers: every attachment is drawn

        var dt = rt.depthTexture;
        InternalFormat depthTexFormat = 0;
        if (dt != null)
        {
            bool stencil = dt.format == THREE.DepthStencilFormat || dt.type == THREE.UnsignedInt248Type;
            // [webgpu] a depth24plus-stencil8 texture cannot be sampled as plain values there (GTAOPass's DepthStencil depth
            // texture): it becomes a 32-bit float depth texture without stencil (the three renderer draws no stencil)
            bool floatForStencil = stencil && Gfx.IsRhi;
            if (floatForStencil)
                stencil = false;
            var (ifmt, pfmt, ptype) = stencil ? (InternalFormat.Depth24Stencil8, PixelFormat.DepthStencil, PixelType.UnsignedInt248)
                : dt.type == THREE.FloatType || floatForStencil ? (InternalFormat.DepthComponent32f, PixelFormat.DepthComponent, PixelType.Float)
                : dt.type == THREE.UnsignedShortType ? (InternalFormat.DepthComponent16, PixelFormat.DepthComponent, PixelType.UnsignedShort)
                : (InternalFormat.DepthComponent24, PixelFormat.DepthComponent, PixelType.UnsignedInt);
            depthTexFormat = ifmt;
            Depth = ETexture.CreateBlank("three_rt_depth_" + n, Width, Height);
            Depth.Bind();
            gl.TexImage2D(TextureTarget.Texture2D, 0, ifmt, (uint)Width, (uint)Height, 0, pfmt, ptype, (void*)0);
            // sampled as plain values (.x = window depth), not as a shadow comparison
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureCompareMode, (int)GLEnum.None);
            gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, stencil ? FramebufferAttachment.DepthStencilAttachment : FramebufferAttachment.DepthAttachment,
                                    TextureTarget.Texture2D, Depth.GlHandle, 0);
        }
        else if (rt.depthBuffer)
        {
            DepthRbo = gl.GenRenderbuffer();
            gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, DepthRbo);
            gl.RenderbufferStorage(RenderbufferTarget.Renderbuffer, rt.stencilBuffer ? InternalFormat.Depth24Stencil8 : InternalFormat.DepthComponent24, (uint)Width, (uint)Height);
            gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, rt.stencilBuffer ? FramebufferAttachment.DepthStencilAttachment : FramebufferAttachment.DepthAttachment,
                                       RenderbufferTarget.Renderbuffer, DepthRbo);
            gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, 0);
        }
        var status = gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, Gfx.DefaultFramebuffer);
        if (rt is WebGL3DRenderTarget r3)
        {
            // the volume the slices are copied into (the 2D attachment above is what each render draws)
            var t3 = rt.textures[0];
            var fmt = t3.format switch
            {
                THREE.RedFormat => TextureFormat.R,
                THREE.RGFormat => TextureFormat.RG,
                _ => TextureFormat.RGBA
            };
            var type = t3.type switch
            {
                THREE.HalfFloatType => TexelType.HalfFloat,
                THREE.FloatType => TexelType.Float,
                _ => TexelType.UnsignedByte
            };
            Color3D = ETexture.Create3D("three_rt3d_" + n, Width, Height, Math.Max(1, r3.depth), fmt, type, null, TextureBridge.OptionsFor(t3), register: false);
            _color3DSampKey = int.MinValue;
        }
        if (status != GLEnum.FramebufferComplete)
            System.Console.Error.WriteLine($"THREE.WebGLRenderTarget: framebuffer incomplete ({status}) for {Width}x{Height} type {t.type} format {t.format} count {count}");
        if (rt.samples > 0)
            AllocateMultisampled(rt, depthTexFormat);
    }

    /// <summary>[msaa] three's multisampled render target: colour (+ depth / stencil) renderbuffers with min(samples, 4)
    /// samples (WebGL 2 on Metal offers 4), resolved by a framebuffer blit (colour, and depth into a depth texture).</summary>
    private void AllocateMultisampled(WebGLRenderTarget rt, InternalFormat depthTexFormat)
    {
        var dt = rt.depthTexture;
        // [webgpu] without depth blits a multisampled target with a depth texture would draw each render twice — multisampled
        // (the colour, resolved) and single-sampled into the target's own framebuffer (the depth texture). RhiGl resolves
        // depth (RhiGl.DepthBlit.cs), so this is only a fallback (BDV_DUAL_DEPTH=1)
        DualDepth = dt != null && Gfx.IsRhi && (Gfx.Rhi?.SupportsDepthBlit != true || Environment.GetEnvironmentVariable("BDV_DUAL_DEPTH") == "1");
        var gl = Gl;
        Samples = Math.Min(rt.samples, 4);
        MsaaFbo = gl.GenFramebuffer();
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, MsaaFbo);
        MsaaColorRbo = gl.GenRenderbuffer();
        gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, MsaaColorRbo);
        gl.RenderbufferStorageMultisample(RenderbufferTarget.Renderbuffer, (uint)Samples, ColorFormat, (uint)Width, (uint)Height);
        gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, RenderbufferTarget.Renderbuffer, MsaaColorRbo);
        int count = Colors.Length;
        if (count > 1)
        {
            // [mrt] one multisampled renderbuffer per further attachment, all of them draw buffers
            _msaaExtraRbo = new uint[count];
            _resolveSrcFbo = new uint[count];
            _resolveDstFbo = new uint[count];
            for (int i = 1; i < count; i++)
            {
                uint rb = _msaaExtraRbo[i] = gl.GenRenderbuffer();
                gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, rb);
                gl.RenderbufferStorageMultisample(RenderbufferTarget.Renderbuffer, (uint)Samples, ColorFormats[i], (uint)Width, (uint)Height);
                gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0 + i, RenderbufferTarget.Renderbuffer, rb);
            }
            gl.DrawBuffers(count);
        }
        if (dt != null || rt.depthBuffer)
        {
            // the depth texture's own format (a blit resolves depth only between identical formats)
            var dfmt = dt != null && !DualDepth ? depthTexFormat : rt.stencilBuffer ? InternalFormat.Depth24Stencil8 : InternalFormat.DepthComponent24;
            bool stencil = dfmt == InternalFormat.Depth24Stencil8;
            MsaaDepthRbo = gl.GenRenderbuffer();
            gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, MsaaDepthRbo);
            gl.RenderbufferStorageMultisample(RenderbufferTarget.Renderbuffer, (uint)Samples, dfmt, (uint)Width, (uint)Height);
            gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, stencil ? FramebufferAttachment.DepthStencilAttachment : FramebufferAttachment.DepthAttachment,
                                       RenderbufferTarget.Renderbuffer, MsaaDepthRbo);
            _msaaDepthResolve = dt != null && rt.resolveDepthBuffer && !DualDepth;
            _msaaStencilResolve = _msaaDepthResolve && stencil && rt.resolveStencilBuffer;
        }
        gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, 0);
        var status = gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        // [mrt] the resolve pairs: attachment i's renderbuffer → its texture, each as attachment 0 of its own framebuffer
        for (int i = 1; i < count && status == GLEnum.FramebufferComplete; i++)
        {
            _resolveSrcFbo[i] = gl.GenFramebuffer();
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, _resolveSrcFbo[i]);
            gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, RenderbufferTarget.Renderbuffer, _msaaExtraRbo[i]);
            _resolveDstFbo[i] = gl.GenFramebuffer();
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, _resolveDstFbo[i]);
            gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, Colors[i]!.GlHandle, 0);
        }
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, Gfx.DefaultFramebuffer);
        if (status != GLEnum.FramebufferComplete)
        {
            System.Console.Error.WriteLine($"THREE.WebGLRenderTarget: multisampled framebuffer incomplete ({status}) for {Width}x{Height}: rendering single-sampled");
            ReleaseMultisampled();
        }
    }
    /// <summary>[webgpu] see <see cref="AllocateMultisampled"/>: the renderer also draws into <see cref="Fbo"/> (and clears it).</summary>
    public bool DualDepth;

    /// <summary>[msaa] three's updateMultisampleRenderTarget: blit the multisampled colour (+ depth into the depth texture)
    /// into the target's textures. Leaves the draw framebuffer bound to <see cref="DrawFbo"/>.</summary>
    public void Resolve()
    {
        if (MsaaFbo == 0)
            return;
        var gl = Gl;
        gl.GetInteger(GLEnum.ReadFramebufferBinding, out int prevRead);
        gl.Disable(EnableCap.ScissorTest);
        gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, MsaaFbo);
        gl.BindFramebuffer(FramebufferTarget.DrawFramebuffer, Fbo);
        // [mrt] a blit writes every draw buffer of the destination: attachment 0 only here, the others through their pairs
        if (Colors.Length > 1)
            gl.DrawBuffers(1);
        gl.BlitFramebuffer(0, 0, Width, Height, 0, 0, Width, Height, ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Nearest);
        if (_msaaDepthResolve)
            gl.BlitFramebuffer(0, 0, Width, Height, 0, 0, Width, Height,
                               ClearBufferMask.DepthBufferBit | (_msaaStencilResolve ? ClearBufferMask.StencilBufferBit : 0), BlitFramebufferFilter.Nearest);
        if (Colors.Length > 1)
        {
            gl.DrawBuffers(Colors.Length);
            for (int i = 1; i < Colors.Length; i++)
            {
                if (_resolveSrcFbo[i] == 0)
                    continue;
                gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, _resolveSrcFbo[i]);
                gl.BindFramebuffer(FramebufferTarget.DrawFramebuffer, _resolveDstFbo[i]);
                gl.BlitFramebuffer(0, 0, Width, Height, 0, 0, Width, Height, ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Nearest);
            }
        }
        gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, (uint)prevRead);
        gl.BindFramebuffer(FramebufferTarget.DrawFramebuffer, MsaaFbo);
    }

    private void ReleaseMultisampled()
    {
        var gl = Gl;
        if (MsaaFbo != 0)
        {
            gl.DeleteFramebuffer(MsaaFbo);
            MsaaFbo = 0;
        }
        if (MsaaColorRbo != 0)
        {
            gl.DeleteRenderbuffer(MsaaColorRbo);
            MsaaColorRbo = 0;
        }
        if (MsaaDepthRbo != 0)
        {
            gl.DeleteRenderbuffer(MsaaDepthRbo);
            MsaaDepthRbo = 0;
        }
        foreach (var rb in _msaaExtraRbo)
        if (rb != 0)
            gl.DeleteRenderbuffer(rb);
        foreach (var f in _resolveSrcFbo)
        if (f != 0)
            gl.DeleteFramebuffer(f);
        foreach (var f in _resolveDstFbo)
        if (f != 0)
            gl.DeleteFramebuffer(f);
        _msaaExtraRbo = _resolveSrcFbo = _resolveDstFbo = Array.Empty<uint>();
        Samples = 0;
        _msaaDepthResolve = _msaaStencilResolve = DualDepth = false;
    }

    /// <summary>The colour texture with the three texture's current sampler state applied ([mrt] the attachment
    /// <paramref name="index"/>).</summary>
    public ETexture? ColorTexture(Texture t, int index = 0)
    {
        if (index < 0 || index >= Colors.Length)
            index = 0;
        var c = Colors.Length > 0 ? Colors[index] : null;
        if (c == null)
            return null;
        int samp = HashCode.Combine(t.wrapS, t.wrapT, t.magFilter, t.minFilter, t.anisotropy, t.generateMipmaps);
        if (samp != _colorSampKeys[index])
        {
            c.ApplySampling(Sampling(t));
            _colorSampKeys[index] = samp;
        }
        return c;
    }

    /// <summary>[3d] A WebGL3DRenderTarget's volume (its slices are copied in by <see cref="CopyToLayer"/>).</summary>
    public ETexture? Color3D;
    private int _color3DSampKey = int.MinValue;
    /// <summary>[3d] The volume with the three texture's sampler state applied.</summary>
    public ETexture? VolumeTexture(Data3DTexture t)
    {
        if (Color3D == null)
            return null;
        int samp = HashCode.Combine(t.wrapS, t.wrapT, t.wrapR, t.magFilter, t.minFilter);
        if (samp != _color3DSampKey)
        {
            var o = TextureBridge.OptionsFor(t);
            o.Mipmaps = false;
            o.Anisotropy = 1;
            o.WrapR = t.wrapR switch
            {
                THREE.RepeatWrapping => TextureWrap.Repeat,
                THREE.MirroredRepeatWrapping => TextureWrap.Mirror,
                _ => TextureWrap.Clamp
            };
            Color3D.ApplySampling(o);
            _color3DSampKey = samp;
        }
        return Color3D;
    }
    /// <summary>[3d] After a render / clear into the target: its 2D colour (the slice just drawn) into slice
    /// <paramref name="layer"/> of the volume.</summary>
    public void CopyToLayer(int layer)
    {
        if (Color3D == null || Fbo == 0)
            return;
        var gl = Gl;
        gl.GetInteger(GLEnum.ReadFramebufferBinding, out int prevRead);
        gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, Fbo);
        Color3D.CopyFromReadFramebuffer(layer);
        gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, (uint)prevRead);
    }

    public ETexture? DepthTexture(Texture t)
    {
        if (Depth == null)
            return null;
        int samp = HashCode.Combine(t.wrapS, t.wrapT, t.magFilter, t.minFilter);
        if (samp != _depthSampKey)
        {
            Depth.ApplySampling(Sampling(t, depth: true));
            _depthSampKey = samp;
        }
        return Depth;
    }

    private static TextureOptions Sampling(Texture t, bool depth = false)
    {
        var o = TextureBridge.OptionsFor(t);
        o.Srgb = false;
        // mipmaps are (re)built after each render into the target, not by ApplySampling
        o.Mipmaps = false;
        if (depth)
            o.Anisotropy = 1;
        bool mip = !depth && t.generateMipmaps && t.minFilter is not (THREE.NearestFilter or THREE.LinearFilter);
        if (mip)
            o.MinFilter = null;   // ApplySampling would drop a mip filter without Mipmaps; set below
        return o;
    }

    /// <summary>After rendering into the target: three's updateRenderTargetMipmap ([mrt] every attachment).</summary>
    public void AfterRender(WebGLRenderTarget rt)
    {
        for (int i = 0; i < Colors.Length && i < rt.textures.Count; i++)
        {
            var t = rt.textures[i];
            var c = Colors[i];
            if (c == null || !t.generateMipmaps || t.minFilter is THREE.NearestFilter or THREE.LinearFilter)
                continue;
            c.Bind();
            Gl.GenerateMipmap(TextureTarget.Texture2D);
            int min = t.minFilter switch
            {
                THREE.NearestMipmapNearestFilter => (int)TextureMinFilter.NearestMipmapNearest,
                THREE.NearestMipmapLinearFilter => (int)TextureMinFilter.NearestMipmapLinear,
                THREE.LinearMipmapNearestFilter => (int)TextureMinFilter.LinearMipmapNearest,
                _ => (int)TextureMinFilter.LinearMipmapLinear,
            };
            Gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, min);
        }
    }

    public void Release()
    {
        var gl = Gl;
        if (Fbo != 0)
        {
            gl.DeleteFramebuffer(Fbo);
            Fbo = 0;
        }
        foreach (var c in Colors)
            c?.Dispose();
        Colors = Array.Empty<ETexture?>();
        Color = null;
        Depth?.Dispose();
        Depth = null;
        Color3D?.Dispose();
        Color3D = null;
        if (DepthRbo != 0)
        {
            gl.DeleteRenderbuffer(DepthRbo);
            DepthRbo = 0;
        }
        ReleaseMultisampled();
        _specKey = int.MinValue;
    }
}

/// <summary>Render target ↔ GPU objects (one <see cref="RenderTargetGpu"/> per <see cref="WebGLRenderTarget"/>).</summary>
internal static class RenderTargetBridge
{
    private static readonly Dictionary<WebGLRenderTarget, RenderTargetGpu> _map = new(ReferenceEqualityComparer.Instance);

    public static RenderTargetGpu? Get(WebGLRenderTarget rt)
    {
        if (!_map.TryGetValue(rt, out var g))
            _map[rt] = g = new RenderTargetGpu();
        return g.Ensure(rt) ? g : null;
    }

    /// <summary>The engine texture behind a target's colour texture (allocated on first use, like three's
    /// initRenderTarget on first bind).</summary>
    public static ETexture? ColorTexture(RenderTargetTexture t)
    {
        var g = Get(t.renderTarget);
        return g?.ColorTexture(t, t.attachment);   // [mrt] its attachment
    }

    /// <summary>[3d] A WebGL3DRenderTarget's volume texture.</summary>
    public static ETexture? VolumeTexture(Data3DTexture t)
    {
        if (t._renderTarget == null)
            return null;
        return Get(t._renderTarget)?.VolumeTexture(t);
    }

    public static ETexture? DepthTexture(DepthTexture t)
    {
        if (t._renderTarget == null)
            return null;
        var g = Get(t._renderTarget);
        return g?.DepthTexture(t);
    }

    public static void Resize(WebGLRenderTarget rt)
    { /* reallocated lazily (the spec key includes the size) */
    }

    public static void Dispose(WebGLRenderTarget rt)
    {
        if (_map.Remove(rt, out var g))
            g.Release();
    }
}
