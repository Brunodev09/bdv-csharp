using System;
using Silk.NET.OpenGL;

namespace BdvEngine;

/// <summary>
/// Minimal off-screen render target — one FBO + one colour attachment
/// texture at a given (Width, Height). Post-effects bind one of these
/// as the current draw target, render into it, then feed the texture
/// into a subsequent pass.
///
/// The colour attachment is <c>RGBA8</c> and the sampler is
/// <c>Linear/ClampToEdge</c> — right for the additive bloom pipeline
/// (bilinear smoothing on the up-sample, no wraparound seams). For
/// HDR later, swap the internal format to <c>RGBA16F</c> without any
/// caller change.
///
/// Not a full G-buffer / MRT abstraction — just enough for the bloom
/// path (one target, one texture). Add a depth attachment / MRT
/// support when the first case that needs it lands.
/// </summary>
public sealed class Framebuffer : IDisposable
{
    public uint Fbo
    {
        get; private set;
    }
    public uint ColorTex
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

    /// <summary>Depth renderbuffer, or 0. Needed by any pass that renders 3D GEOMETRY into this
    /// target rather than compositing full-screen quads into it — without it every triangle passes
    /// the depth test and the scene draws in submission order.</summary>
    public uint DepthRbo
    {
        get; private set;
    }

    /// <summary>Depth TEXTURE (sampleable), or 0. Created instead of <see cref="DepthRbo"/> when the
    /// framebuffer is made with <c>depthTexture: true</c> — post passes that read scene depth
    /// (pixel-art outlines, SSAO, fog) need it.</summary>
    public uint DepthTex
    {
        get; private set;
    }
    private readonly bool _depthTexture;

    private readonly InternalFormat _colorFormat;
    private readonly bool _withDepth;

    /// <param name="colorFormat">Colour-attachment internal format.
    /// Defaults to <see cref="InternalFormat.Rgba8"/>; use
    /// <see cref="InternalFormat.Rgba16f"/> for HDR later.</param>
    /// <param name="withDepth">Attach a depth buffer. Required for 3D scene passes; pointless for
    /// the full-screen blur/composite steps, which never depth-test.</param>
    public Framebuffer(int width, int height,
                       InternalFormat colorFormat = InternalFormat.Rgba8,
                       bool withDepth = false, bool depthTexture = false)
    {
        _colorFormat = colorFormat;
        _withDepth = withDepth || depthTexture;
        _depthTexture = depthTexture;
        Width = width;
        Height = height;
        var gl = Gfx.Ctx;

        Fbo = gl.GenFramebuffer();
        ColorTex = gl.GenTexture();
        if (depthTexture)
            DepthTex = gl.GenTexture();
        else if (withDepth)
            DepthRbo = gl.GenRenderbuffer();
        Allocate(gl, width, height);
    }

    private bool _nearest;
    /// <summary>Sample the colour attachment with NEAREST instead of LINEAR filtering (pixel-art targets: a
    /// half-resolution pass then picks one art pixel instead of averaging four, like a three.js target with
    /// <c>NearestFilter</c>).</summary>
    public void SetColorFilter(bool nearest)
    {
        if (_nearest == nearest)
            return;
        _nearest = nearest;
        ApplyFilter(Gfx.Ctx);
    }

    private void ApplyFilter(GfxContext gl)
    {
        gl.BindTexture(TextureTarget.Texture2D, ColorTex);
        var f = _nearest ? (int)TextureMinFilter.Nearest : (int)TextureMinFilter.Linear;
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, f);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, f);
    }

    /// <summary>Reallocate the colour attachment for a new size.
    /// Cheap enough to call on every viewport resize; the GPU
    /// discards old storage.</summary>
    public void Resize(int width, int height)
    {
        if (width == Width && height == Height)
            return;
        Width = width;
        Height = height;
        Allocate(Gfx.Ctx, width, height);
    }

    private unsafe void Allocate(GfxContext gl, int w, int h)
    {
        PixelFormat pxFmt = _colorFormat == InternalFormat.Rgba16f ? PixelFormat.Rgba : PixelFormat.Rgba;
        PixelType pxTy = _colorFormat == InternalFormat.Rgba16f ? PixelType.HalfFloat : PixelType.UnsignedByte;

        gl.BindTexture(TextureTarget.Texture2D, ColorTex);
        gl.TexImage2D(TextureTarget.Texture2D, 0, _colorFormat,
            (uint)w, (uint)h, 0, pxFmt, pxTy, (void*)0);
        var filt = _nearest ? (int)TextureMinFilter.Nearest : (int)TextureMinFilter.Linear;
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, filt);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, filt);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);

        gl.BindFramebuffer(FramebufferTarget.Framebuffer, Fbo);
        gl.FramebufferTexture2D(FramebufferTarget.Framebuffer,
            FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, ColorTex, 0);

        if (_depthTexture)
        {
            gl.BindTexture(TextureTarget.Texture2D, DepthTex);
            gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.DepthComponent24, (uint)w, (uint)h, 0,
                PixelFormat.DepthComponent, PixelType.UnsignedInt, (void*)0);
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, Fbo);
            gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment, TextureTarget.Texture2D, DepthTex, 0);
        }
        else if (_withDepth)
        {
            gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, DepthRbo);
            gl.RenderbufferStorage(RenderbufferTarget.Renderbuffer, InternalFormat.DepthComponent24,
                                   (uint)w, (uint)h);
            gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer,
                FramebufferAttachment.DepthAttachment, RenderbufferTarget.Renderbuffer, DepthRbo);
            gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, 0);
        }

        // Sanity check — surface the error at construction time
        // instead of during a mysterious black frame later.
        var status = gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        if (status != GLEnum.FramebufferComplete)
            throw new InvalidOperationException($"Framebuffer incomplete: {status}");

        gl.BindFramebuffer(FramebufferTarget.Framebuffer, Gfx.DefaultFramebuffer);
    }

    /// <summary>Bind this framebuffer + set the viewport to its
    /// size. Callers usually pair with <see cref="Unbind"/> or a
    /// direct <c>BindFramebuffer(0)</c>.</summary>
    public void Bind()
    {
        var gl = Gfx.Ctx;
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, Fbo);
        gl.Viewport(0, 0, (uint)Width, (uint)Height);
    }

    /// <summary>Restore the default framebuffer (<see cref="Gfx.DefaultFramebuffer"/>: the screen, or the
    /// offscreen capture target) + a viewport of the caller's choice (usually the actual window size).</summary>
    public static void Unbind(int viewportW, int viewportH)
    {
        var gl = Gfx.Ctx;
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, Gfx.DefaultFramebuffer);
        gl.Viewport(0, 0, (uint)viewportW, (uint)viewportH);
    }

    /// <summary>Clear the colour attachment to the given RGBA.</summary>
    public void Clear(float r, float g, float b, float a)
    {
        var gl = Gfx.Ctx;
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, Fbo);
        gl.Viewport(0, 0, (uint)Width, (uint)Height);
        gl.ClearColor(r, g, b, a);
        gl.Clear((uint)ClearBufferMask.ColorBufferBit);
    }

    public void Dispose()
    {
        var gl = Gfx.Ctx;
        if (Fbo != 0)
        {
            gl.DeleteFramebuffer(Fbo);
            Fbo = 0;
        }
        if (ColorTex != 0)
        {
            gl.DeleteTexture(ColorTex);
            ColorTex = 0;
        }
        if (DepthRbo != 0)
        {
            gl.DeleteRenderbuffer(DepthRbo);
            DepthRbo = 0;
        }
        if (DepthTex != 0)
        {
            gl.DeleteTexture(DepthTex);
            DepthTex = 0;
        }
    }
}
