// [rr-lit2d] Lit2D GPU plumbing over Gfx.Ctx (runs on WebGPU and on the --gl fallback): textures, render targets,
// programs.
using Silk.NET.OpenGL;

namespace BdvEngine.Lit2D;

/// <summary>A GLSL 410 program of Lit2D (translated to WGSL on WebGPU by the engine).</summary>
internal sealed class Lit2DProgram : Shader
{
    public Lit2DProgram(string name, string vertex, string fragment) : base("lit2d." + name)
    {
        Load(vertex, fragment);
    }

    /// <summary>Binds a texture to a unit and points the sampler uniform at it (skipped if the program lacks
    /// it).</summary>
    public void Tex(string uniform, int unit, uint texture, TextureTarget target = TextureTarget.Texture2D)
    {
        var loc = UniformIfPresent(uniform);
        if (!IsPresent(loc))
            return;
        var gl = Gfx.Ctx;
        gl.ActiveTexture(TextureUnit.Texture0 + unit);
        gl.BindTexture(target, texture);
        SetUniform(loc, unit);
    }

    public void Set(string uniform, float value)
    {
        var loc = UniformIfPresent(uniform);
        if (IsPresent(loc))
            SetUniform(loc, value);
    }

    public void Set(string uniform, int value)
    {
        var loc = UniformIfPresent(uniform);
        if (IsPresent(loc))
            SetUniform(loc, value);
    }

    public void Set(string uniform, System.Numerics.Vector2 value)
    {
        var loc = UniformIfPresent(uniform);
        if (IsPresent(loc))
            SetUniform(loc, value);
    }

    public void Set(string uniform, System.Numerics.Vector3 value)
    {
        var loc = UniformIfPresent(uniform);
        if (IsPresent(loc))
            SetUniform(loc, value);
    }

    public void Set(string uniform, System.Numerics.Vector4 value)
    {
        var loc = UniformIfPresent(uniform);
        if (IsPresent(loc))
            SetUniform(loc, value);
    }
}

/// <summary>Texel storage of a <see cref="Lit2DTarget"/> attachment.</summary>
internal enum Lit2DFormat
{
    R8,
    R16f,
    Rgba8,
    Rgba16f,
    Rgba32f,
}

/// <summary>An offscreen target: one colour texture (+ an optional depth buffer).</summary>
internal sealed class Lit2DTarget : IDisposable
{
    public readonly int Width;
    public readonly int Height;
    public readonly uint Fbo;
    public readonly uint Color;
    private readonly uint _depth;
    public readonly long Bytes;

    public unsafe Lit2DTarget(int width, int height, Lit2DFormat format, bool nearest = false, bool depth = false)
    {
        var gl = Gfx.Ctx;
        Width = width;
        Height = height;
        (InternalFormat ifmt, PixelFormat pfmt, PixelType type, int bpp) = format switch
        {
            Lit2DFormat.R8 => (InternalFormat.R8, PixelFormat.Red, PixelType.UnsignedByte, 1),
            Lit2DFormat.R16f => (InternalFormat.R16f, PixelFormat.Red, PixelType.HalfFloat, 2),
            Lit2DFormat.Rgba8 => (InternalFormat.Rgba8, PixelFormat.Rgba, PixelType.UnsignedByte, 4),
            Lit2DFormat.Rgba16f => (InternalFormat.Rgba16f, PixelFormat.Rgba, PixelType.HalfFloat, 8),
            _ => (InternalFormat.Rgba32f, PixelFormat.Rgba, PixelType.Float, 16),
        };
        Color = gl.GenTexture();
        gl.BindTexture(TextureTarget.Texture2D, Color);
        gl.TexImage2D(TextureTarget.Texture2D, 0, ifmt, (uint)width, (uint)height, 0, pfmt, type, null);
        Lit2DGl.Sampling(TextureTarget.Texture2D, nearest, repeat: false);
        Fbo = gl.GenFramebuffer();
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, Fbo);
        gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
            TextureTarget.Texture2D, Color, 0);
        Bytes = (long)width * height * bpp;
        if (depth)
        {
            _depth = gl.GenRenderbuffer();
            gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, _depth);
            gl.RenderbufferStorage(RenderbufferTarget.Renderbuffer, InternalFormat.DepthComponent24, (uint)width,
                (uint)height);
            gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment,
                RenderbufferTarget.Renderbuffer, _depth);
            Bytes += (long)width * height * 4;
        }
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, Gfx.DefaultFramebuffer);
    }

    /// <summary>Binds this target for drawing over its whole area.</summary>
    public void Bind()
    {
        var gl = Gfx.Ctx;
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, Fbo);
        gl.Viewport(0, 0, (uint)Width, (uint)Height);
    }

    public void Dispose()
    {
        if (!Gfx.HasGpu)
            return;
        var gl = Gfx.Ctx;
        gl.DeleteFramebuffer(Fbo);
        gl.DeleteTexture(Color);
        if (_depth != 0)
            gl.DeleteRenderbuffer(_depth);
    }
}

internal static class Lit2DGl
{
    public static void Sampling(TextureTarget target, bool nearest, bool repeat)
    {
        var gl = Gfx.Ctx;
        int filter = nearest ? (int)TextureMinFilter.Nearest : (int)TextureMinFilter.Linear;
        int wrap = repeat ? (int)TextureWrapMode.Repeat : (int)TextureWrapMode.ClampToEdge;
        gl.TexParameter(target, TextureParameterName.TextureMinFilter, filter);
        gl.TexParameter(target, TextureParameterName.TextureMagFilter, filter);
        gl.TexParameter(target, TextureParameterName.TextureWrapS, wrap);
        gl.TexParameter(target, TextureParameterName.TextureWrapT, wrap);
    }

    /// <summary>A 2D texture from tightly packed texels (byte or float data).</summary>
    public static unsafe uint CreateTexture<T>(int width, int height, InternalFormat ifmt, PixelFormat pfmt,
        PixelType type, T[] data, bool nearest, bool repeat) where T : unmanaged
    {
        var gl = Gfx.Ctx;
        uint tex = gl.GenTexture();
        gl.BindTexture(TextureTarget.Texture2D, tex);
        gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        fixed (T* p = data)
            gl.TexImage2D(TextureTarget.Texture2D, 0, ifmt, (uint)width, (uint)height, 0, pfmt, type, p);
        gl.PixelStore(PixelStoreParameter.UnpackAlignment, 4);
        Sampling(TextureTarget.Texture2D, nearest, repeat);
        return tex;
    }

    /// <summary>Updates a whole 2D texture's texels. [rr-lit2d] Streamed: the frame's passes sample these maps, and
    /// Apple's GL makes a client-memory upload into a texture in use wait for the GPU (MALLEUS measured 18–30 ms);
    /// <see cref="GfxContext.TexSubImage2DStreamed"/> copies through a pixel-unpack buffer (WebGPU: a queue write).
    /// RYE &amp; RUIN re-sends the occluder map whenever a roof comes off or goes back on.</summary>
    public static unsafe void Update<T>(uint tex, int width, int height, PixelFormat pfmt, PixelType type, T[] data)
        where T : unmanaged
    {
        var gl = Gfx.Ctx;
        gl.BindTexture(TextureTarget.Texture2D, tex);
        gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        fixed (T* p = data)
            gl.TexSubImage2DStreamed(TextureTarget.Texture2D, 0, 0, 0, (uint)width, (uint)height, pfmt, type, p,
                (long)data.Length * sizeof(T));
        gl.PixelStore(PixelStoreParameter.UnpackAlignment, 4);
    }
}
