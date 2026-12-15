using System.Numerics;
using BdvEngine.Rhi;
using BdvEngine.Rhi.WebGpu;
using BdvEngine.Rhi.WebGpu.Native;
using Silk.NET.OpenGL;

namespace BdvEngine;

/// <summary>Shape of a <see cref="RenderTarget"/>'s colour texture.</summary>
public enum RenderTargetKind
{
    /// <summary><c>sampler2D</c>.</summary>
    Texture2D,
    /// <summary><c>sampler2DArray</c>: render into one layer at a time (shadow-like atlases, impostor angles, probes).</summary>
    Array2D,
    /// <summary><c>sampler3D</c>: render into one slice at a time (volumes from scenes / passes).</summary>
    Volume3D,
}

/// <summary>
/// An offscreen target for scenes and full-screen passes — a camera's view into a texture (minimaps, portraits, probes,
/// impostors), a pass's output, a stack of layers or slices.
/// <code>
/// var rt = new RenderTarget("portrait", 256, 256, msaa: 4);
/// rt.Render(w.Scene, portraitCam, w.Environment);                 // now: its own scene walk, the world's lights, MSAA resolved
/// material.Set("u_portrait", rt.Texture);
/// var atlas = new RenderTarget("angles", 128, 128, layers: 8, kind: RenderTargetKind.Array2D);
/// for (int i = 0; i &lt; 8; i++) atlas.Render(scene, cams[i], env, layer: i);
/// var req = rt.ReadPixelsAsync(); …  if (req.Poll()) Use(req.Data);   // no stall: arrives a frame or two later
/// </code>
/// Colour is linear (no tonemap — a target's rule), row 0 = v 0. 2D targets with <c>depth</c> keep a sampleable depth
/// texture (window depth of the camera). Rendering a 3D slice on WebGPU goes through a 2D image copied into the slice
/// (WebGPU has no 2D views of 3D textures); GL renders into the slice directly.
/// </summary>
public sealed class RenderTarget : IDisposable
{
    public string Name
    {
        get;
    }
    public int Width
    {
        get;
    }
    public int Height
    {
        get;
    }
    public int Layers
    {
        get;
    }
    public RenderTargetKind Kind
    {
        get;
    }
    public RenderTextureFormat Format
    {
        get;
    }
    public int Samples
    {
        get;
    }
    /// <summary>The colour texture (2D / 2D array / 3D).</summary>
    public Texture Texture
    {
        get;
    }
    /// <summary>The resolved depth of 2D targets created with depth (null otherwise).</summary>
    public Texture? Depth
    {
        get;
    }
    /// <summary>The clear colour of <see cref="Render"/> (null = the environment's sky, alpha 1).</summary>
    public Vector4? ClearColor;

    private uint _fbo, _msFbo, _msColor, _msDepth, _depthRb, _sliceFbo, _sliceColor;
    private static MeshRenderer? _renderer;

    public RenderTarget(string name, int width, int height, int layers = 1, RenderTargetKind kind = RenderTargetKind.Texture2D,
                        RenderTextureFormat format = RenderTextureFormat.Rgba16f, bool depth = true, int msaa = 0)
    {
        if (!Gfx.HasGpu)
            throw new InvalidOperationException($"RenderTarget '{name}': no GPU context yet");
        Name = name;
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);
        Kind = kind;
        Format = format;
        Layers = kind == RenderTargetKind.Texture2D ? 1 : Math.Max(1, layers);
        Samples = FramePipeline.EffectiveSamples(msaa);
        var gl = Gfx.Ctx;
        var (ifmt, pfmt, ptype) = Formats(format);
        var (tf, tt) = format switch
        {
            RenderTextureFormat.Rgba8 => (TextureFormat.RGBA, TexelType.UnsignedByte),
            RenderTextureFormat.Rgba32f => (TextureFormat.RGBA, TexelType.Float),
            _ => (TextureFormat.RGBA, TexelType.HalfFloat)
        };
        var opts = new TextureOptions { Srgb = false, Smooth = true, Mipmaps = false, Anisotropy = 1, Wrap = TextureWrap.Clamp, WrapT = TextureWrap.Clamp, WrapR = TextureWrap.Clamp };
        unsafe
        {
            switch (kind)
            {
                case RenderTargetKind.Volume3D:
                    Texture = Texture.Create3D(name, Width, Height, Layers, tf, tt, null, opts, register: false);
                    break;
                case RenderTargetKind.Array2D:
                    Texture = Texture.CreateArray(name, Width, Height, Layers, opts, register: false);
                    Texture.Bind();
                    gl.TexImage3D(TextureTarget.Texture2DArray, 0, ifmt, (uint)Width, (uint)Height, (uint)Layers, 0, pfmt, ptype, null);
                    break;
                default:
                    Texture = Texture.CreateBlank(name, Width, Height);
                    Texture.Bind();
                    gl.TexImage2D(TextureTarget.Texture2D, 0, ifmt, (uint)Width, (uint)Height, 0, pfmt, ptype, null);
                    Texture.SetStorage(Width, Height, tt);
                    Texture.ApplySampling(opts);
                    break;
            }
            _fbo = gl.GenFramebuffer();
            if (depth)
            {
                if (kind == RenderTargetKind.Texture2D)
                {
                    Depth = Texture.CreateBlank(name + ".depth", Width, Height);
                    Depth.Bind();
                    gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.DepthComponent32f, (uint)Width, (uint)Height, 0, PixelFormat.DepthComponent, PixelType.Float, null);
                    Depth.SetStorage(Width, Height, TexelType.Float);
                    gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
                    gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
                    gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
                    gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
                    gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureCompareMode, (int)GLEnum.None);
                }
                else
                {
                    _depthRb = gl.GenRenderbuffer();
                    gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, _depthRb);
                    gl.RenderbufferStorage(RenderbufferTarget.Renderbuffer, InternalFormat.DepthComponent32f, (uint)Width, (uint)Height);
                }
            }
            if (Samples > 1)
            {
                _msFbo = gl.GenFramebuffer();
                _msColor = gl.GenRenderbuffer();
                gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, _msColor);
                gl.RenderbufferStorageMultisample(RenderbufferTarget.Renderbuffer, (uint)Samples, ifmt, (uint)Width, (uint)Height);
                _msDepth = gl.GenRenderbuffer();
                gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, _msDepth);
                gl.RenderbufferStorageMultisample(RenderbufferTarget.Renderbuffer, (uint)Samples, InternalFormat.DepthComponent32f, (uint)Width, (uint)Height);
                gl.BindFramebuffer(FramebufferTarget.Framebuffer, _msFbo);
                gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, RenderbufferTarget.Renderbuffer, _msColor);
                gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment, RenderbufferTarget.Renderbuffer, _msDepth);
            }
            if (kind == RenderTargetKind.Volume3D && Gfx.IsRhi)
            {
                // [webgpu] slices are drawn into this 2D image, then copied into the volume
                _sliceColor = gl.GenTexture();
                gl.BindTexture(TextureTarget.Texture2D, _sliceColor);
                gl.TexImage2D(TextureTarget.Texture2D, 0, ifmt, (uint)Width, (uint)Height, 0, pfmt, ptype, null);
                _sliceFbo = gl.GenFramebuffer();
                gl.BindFramebuffer(FramebufferTarget.Framebuffer, _sliceFbo);
                gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, _sliceColor, 0);
                if (_depthRb != 0)
                    gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment, RenderbufferTarget.Renderbuffer, _depthRb);
            }
            gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, 0);
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, Gfx.DefaultFramebuffer);
        }
        FullscreenPass.ForgetBindings();
    }

    internal static (InternalFormat, PixelFormat, PixelType) Formats(RenderTextureFormat f) => f switch
    {
        RenderTextureFormat.Rgba8 => (InternalFormat.Rgba8, PixelFormat.Rgba, PixelType.UnsignedByte),
        RenderTextureFormat.Rgba32f => (InternalFormat.Rgba32f, PixelFormat.Rgba, PixelType.Float),
        _ => (InternalFormat.Rgba16f, PixelFormat.Rgba, PixelType.HalfFloat),
    };

    /// <summary>Point the resolve framebuffer at <paramref name="layer"/> (the texture itself, or the WebGPU slice image).</summary>
    private uint ResolveFbo(int layer)
    {
        var gl = Gfx.Ctx;
        if (_sliceFbo != 0)
            return _sliceFbo;
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo);
        if (Kind == RenderTargetKind.Texture2D)
            gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, Texture.GlHandle, 0);
        else
            gl.FramebufferTextureLayer(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, Texture.GlHandle, 0, layer);
        if (Depth != null)
            gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment, TextureTarget.Texture2D, Depth.GlHandle, 0);
        else if (_depthRb != 0)
            gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment, RenderbufferTarget.Renderbuffer, _depthRb);
        return _fbo;
    }

    /// <summary>Render <paramref name="scene"/> through <paramref name="camera"/> into <paramref name="layer"/>, now (its own
    /// scene walk and lights; objects on <paramref name="layerMask"/>, default the camera's <see cref="Camera.LayerMask"/>).</summary>
    public void Render(Scene scene, Camera camera, WorldEnvironment env, int layer = 0, uint? layerMask = null)
    {
        Gfx.Rhi?.BeginSync();   // [malleus-perf] a bake: every draw happens (never deferred by RhiGl.AsyncPipelines)
        try
        {
            RenderCore(scene, camera, env, layer, layerMask);
        }
        finally { Gfx.Rhi?.EndSync(); }
    }

    private void RenderCore(Scene scene, Camera camera, WorldEnvironment env, int layer, uint? layerMask)
    {
        var gl = Gfx.Ctx;
        layer = Math.Clamp(layer, 0, Layers - 1);
        var saved = PassState.Save(gl);
        uint target = ResolveFbo(layer);
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, Samples > 1 ? _msFbo : target);
        gl.Viewport(0, 0, (uint)Width, (uint)Height);
        gl.Disable(EnableCap.ScissorTest);
        var cc = ClearColor ?? new Vector4(env.Sky, 1f);
        gl.ClearColor(cc.X, cc.Y, cc.Z, cc.W);
        gl.ClearDepth(1.0);
        gl.DepthMask(true);
        gl.Clear((uint)(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit));
        gl.Enable(EnableCap.DepthTest);
        gl.DepthFunc(DepthFunction.Lequal);
        gl.Enable(EnableCap.CullFace);
        gl.CullFace(TriangleFace.Back);
        gl.Enable(EnableCap.Blend);
        gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        var r = _renderer ??= new MeshRenderer();
        r.ForceHdr = true;
        r.NoGpuScene = true;
        r.LayerMaskOverride = layerMask;
        r.RenderRoot(scene.Root, null, camera, env, Width, Height);
        if (Samples > 1)
        {
            gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, _msFbo);
            gl.BindFramebuffer(FramebufferTarget.DrawFramebuffer, target);
            var mask = ClearBufferMask.ColorBufferBit | (Depth != null ? ClearBufferMask.DepthBufferBit : 0);
            gl.BlitFramebuffer(0, 0, Width, Height, 0, 0, Width, Height, mask, BlitFramebufferFilter.Nearest);
        }
        CopySlice(layer);
        saved.Restore(gl);
        FullscreenPass.ForgetBindings();
    }

    /// <summary>Run a full-screen pass over <paramref name="layer"/>, now.</summary>
    public void Draw(FullscreenPass pass, int layer = 0)
    {
        Gfx.Rhi?.BeginSync();   // [malleus-perf] (see Render)
        try
        {
            DrawCore(pass, layer);
        }
        finally { Gfx.Rhi?.EndSync(); }
    }

    private void DrawCore(FullscreenPass pass, int layer)
    {
        var gl = Gfx.Ctx;
        layer = Math.Clamp(layer, 0, Layers - 1);
        var saved = PassState.Save(gl);
        uint target = ResolveFbo(layer);
        pass.DrawInto(target, Width, Height);
        CopySlice(layer);
        saved.Restore(gl);
    }

    private void CopySlice(int layer)
    {
        if (_sliceFbo == 0)
            return;
        var gl = Gfx.Ctx;
        gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, _sliceFbo);
        Texture.Bind();
        gl.CopyTexSubImage3D(TextureTarget.Texture3D, 0, 0, 0, layer, 0, 0, (uint)Width, (uint)Height);
    }

    /// <summary>Read <paramref name="layer"/> back now (blocking: tests and tools). RGBA floats, row 0 = v 0.</summary>
    public unsafe float[] ReadPixels(int layer = 0)
    {
        var gl = Gfx.Ctx;
        var saved = PassState.Save(gl);
        uint fbo = ReadFbo(layer);
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, fbo);
        var data = new float[Width * Height * 4];
        fixed (float* p = data)
            gl.ReadPixels(0, 0, (uint)Width, (uint)Height, PixelFormat.Rgba, PixelType.Float, p);
        saved.Restore(gl);
        return data;
    }

    private uint _readFbo;
    private uint ReadFbo(int layer)
    {
        var gl = Gfx.Ctx;
        if (_readFbo == 0)
            _readFbo = gl.GenFramebuffer();
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, _readFbo);
        if (Kind == RenderTargetKind.Texture2D)
            gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, Texture.GlHandle, 0);
        else if (Kind == RenderTargetKind.Volume3D && Gfx.IsRhi)
        {
            // (WebGPU: no attachment view of a 3D slice) read through the slice image after copying the slice into it
            var rhi = Gfx.Rhi!;
            var tex = rhi.TextureOf(Texture.GlHandle);
            var img = rhi.TextureOf(_sliceColor);
            if (tex != null && img != null)
                rhi.ComputeEncoder().CopyTextureToTexture(tex, img, Width, Height, 0, 0, layer, 0);
            gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, _sliceColor, 0);
        }
        else
            gl.FramebufferTextureLayer(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, Texture.GlHandle, 0, layer);
        return _readFbo;
    }

    /// <summary>Start reading <paramref name="layer"/> back without waiting: <c>Poll()</c> the request on later frames.
    /// Pass a previous request as <paramref name="reuse"/> to read every frame without allocating.</summary>
    public GpuReadbackRequest ReadPixelsAsync(int layer = 0, GpuReadbackRequest? reuse = null)
    {
        var req = reuse ?? new GpuReadbackRequest();
        var gl = Gfx.Ctx;
        var saved = PassState.Save(gl);
        uint fbo = ReadFbo(layer);
        var (_, pfmt, ptype) = Formats(Format);
        int bpp = Format switch
        {
            RenderTextureFormat.Rgba8 => 4,
            RenderTextureFormat.Rgba32f => 16,
            _ => 8
        };
        uint src = Kind == RenderTargetKind.Volume3D && Gfx.IsRhi ? _sliceColor : Texture.GlHandle;
        req.Start(fbo, src, Kind == RenderTargetKind.Array2D ? layer : 0, Width, Height, bpp, pfmt, ptype);
        saved.Restore(gl);
        return req;
    }

    public void Dispose()
    {
        var gl = Gfx.Ctx;
        foreach (var f in new[] { _fbo, _msFbo, _sliceFbo, _readFbo })
        if (f != 0)
            gl.DeleteFramebuffer(f);
        foreach (var rb in new[] { _msColor, _msDepth, _depthRb })
        if (rb != 0)
            gl.DeleteRenderbuffer(rb);
        if (_sliceColor != 0)
            gl.DeleteTexture(_sliceColor);
        Texture.Dispose();
        Depth?.Dispose();
    }
}

/// <summary>
/// A non-blocking GPU → CPU read (<see cref="RenderTarget.ReadPixelsAsync"/>): <see cref="Poll"/> each frame until it
/// returns true, then read <see cref="Data"/> (tightly packed rows, row 0 = v 0; RGBA8 bytes, or half / float texels as
/// bytes). WebGPU: a copy into a mapped staging buffer; OpenGL: a pixel-pack buffer and a fence. Reusable.
/// </summary>
public sealed class GpuReadbackRequest : IDisposable
{
    private byte[] _data = Array.Empty<byte>();
    private int _len;
    public bool Done
    {
        get; private set;
    }
    public bool Pending
    {
        get; private set;
    }
    public int Width
    {
        get; private set;
    }
    public int Height
    {
        get; private set;
    }
    /// <summary>The texels once <see cref="Done"/>.</summary>
    public ReadOnlySpan<byte> Data => _data.AsSpan(0, _len);
    /// <summary>Frames between the request and its arrival (diagnostics).</summary>
    public int Frames
    {
        get; private set;
    }

    // WebGPU
    private GpuReadback? _rb;
    private long _submitAt;
    private bool _mapping;
    private int _row, _padded;
    // GL
    private uint _pbo;
    private nint _fence;

    internal unsafe void Start(uint fbo, uint texture, int layer, int w, int h, int bpp, PixelFormat pfmt, PixelType ptype)
    {
        if (Pending)
            throw new InvalidOperationException("GpuReadbackRequest: a read is already in flight");
        Done = false;
        Pending = true;
        Width = w;
        Height = h;
        Frames = 0;
        _row = w * bpp;
        _len = _row * h;
        if (_data.Length < _len)
            _data = new byte[_len];
        if (Gfx.Rhi is { } rhi)
        {
            var tex = rhi.TextureOf(texture);
            _padded = (_row + 255) & ~255;
            ulong need = (ulong)(_padded * h);
            if (_rb == null || _rb.Capacity < need)
            {
                _rb?.Dispose();
                _rb = rhi.Device.CreateReadback(need, "readback.async");
            }
            if (tex == null || _rb == null)
            {
                Pending = false;
                return;
            }
            var enc = (WgpuCommandEncoder)rhi.ComputeEncoder();
            var src = new WGPUTexelCopyTextureInfo { Texture = ((WgpuTexture)tex).Handle, MipLevel = 0, Origin = new WGPUOrigin3D { Z = (uint)layer }, Aspect = WGPUTextureAspect.All };
            var dst = new WGPUTexelCopyBufferInfo { Buffer = ((WgpuBuffer)_rb.Staging).Handle, Layout = new WGPUTexelCopyBufferLayout { Offset = 0, BytesPerRow = (uint)_padded, RowsPerImage = (uint)h } };
            var ext = new WGPUExtent3D { Width = (uint)w, Height = (uint)h, DepthOrArrayLayers = 1 };
            Wgpu.CommandEncoderCopyTextureToBuffer(enc.Handle, &src, &dst, &ext);
            rhi.MarkTextureUsed(texture);
            _submitAt = rhi.SubmitCount;
            _mapping = false;
            return;
        }
        var gl = Gfx.Gl;
        if (_pbo == 0)
            _pbo = gl.GenBuffer();
        gl.BindBuffer(BufferTargetARB.PixelPackBuffer, _pbo);
        gl.BufferData(BufferTargetARB.PixelPackBuffer, (nuint)_len, null, BufferUsageARB.StreamRead);
        gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, fbo);
        gl.ReadPixels(0, 0, (uint)w, (uint)h, pfmt, ptype, null);
        gl.BindBuffer(BufferTargetARB.PixelPackBuffer, 0);
        if (_fence != 0)
            gl.DeleteSync(_fence);
        _fence = gl.FenceSync(SyncCondition.SyncGpuCommandsComplete, SyncBehaviorFlags.None);
        gl.Flush();
    }

    /// <summary>True once the data has arrived (never waits).</summary>
    public unsafe bool Poll()
    {
        if (Done)
            return true;
        if (!Pending)
            return false;
        Frames++;
        if (Gfx.Rhi is { } rhi)
        {
            if (_rb == null)
                return false;
            if (!_mapping)
            {
                if (rhi.SubmitCount <= _submitAt)
                    return false;   // the copy's encoder isn't submitted yet
                rhi.FinishPending();                              // (an asynchronous submit: wait for the hand-off only)
                _rb.BeginMap((ulong)(_padded * Height));
                _mapping = true;
            }
            if (!_rb.Poll())
                return false;
            var src = _rb.Data;
            for (int y = 0; y < Height; y++)
                src.Slice(y * _padded, _row).CopyTo(_data.AsSpan(y * _row, _row));
            Done = true;
            Pending = false;
            return true;
        }
        var gl = Gfx.Gl;
        var st = gl.ClientWaitSync(_fence, (SyncObjectMask)0, 0);
        if (st is not (GLEnum.AlreadySignaled or GLEnum.ConditionSatisfied))
            return false;
        gl.BindBuffer(BufferTargetARB.PixelPackBuffer, _pbo);
        var p = gl.MapBufferRange(BufferTargetARB.PixelPackBuffer, 0, (nuint)_len, MapBufferAccessMask.ReadBit);
        new ReadOnlySpan<byte>(p, _len).CopyTo(_data);
        gl.UnmapBuffer(BufferTargetARB.PixelPackBuffer);
        gl.BindBuffer(BufferTargetARB.PixelPackBuffer, 0);
        gl.DeleteSync(_fence);
        _fence = 0;
        Done = true;
        Pending = false;
        return true;
    }

    public void Dispose()
    {
        _rb?.Dispose();
        _rb = null;
        if (!Gfx.IsRhi && Gfx.HasGpu)
        {
            if (_pbo != 0)
                Gfx.Gl.DeleteBuffer(_pbo);
            if (_fence != 0)
                Gfx.Gl.DeleteSync(_fence);
        }
        _pbo = 0;
        _fence = 0;
    }
}
