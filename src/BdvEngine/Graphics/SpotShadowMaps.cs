using System.Numerics;
using Silk.NET.OpenGL;

namespace BdvEngine;

/// <summary>
/// [integration] The shadowed spot lights' depth maps as ONE depth texture array (a layer per slot, no colour attachment),
/// sampled through a single <c>sampler2DArray</c> (unit <see cref="TextureUnit"/>): two spot shadows cost one sampler slot
/// instead of two. Each slot keeps its light's own <see cref="LightComponent.ShadowResolution"/>: it renders into the
/// <c>res × res</c> corner of its layer (the array is as large as the largest slot) and the shader addresses texels of that
/// corner (<c>u_shadowSpotRes</c>), so the depth values, texel grid and filter are exactly those of a map of that size —
/// the pictures are the ones the separate maps gave. The format is the separate maps' (24-bit depth on GL; WebGPU
/// stores 24-bit depth as Depth32Float either way), the WebGPU border ring the same (<see cref="ShadowMap"/>).
/// </summary>
public sealed class SpotShadowMaps : IDisposable
{
    /// <summary>Texture unit of the array in the lit / PBR / hooked shaders (the second spot unit is free for the cascades).</summary>
    public const int TextureUnit = 12;

    public uint DepthTexture
    {
        get; private set;
    }
    /// <summary>Texels per side of the array's layers (the largest slot's resolution).</summary>
    public int Resolution
    {
        get; private set;
    }
    public int Layers
    {
        get; private set;
    }

    private readonly GfxContext _gl = Gfx.Ctx;
    private readonly uint[] _fbo = new uint[LightComponent.MaxSpotShadows];
    private int _restoreFbo, _rx, _ry, _rw, _rh;
    private bool _restoreScissor;
    private readonly int[] _vp = new int[4], _rhiScissor = new int[4];

    /// <summary>(Re)allocate for <paramref name="slots"/> slots of up to <paramref name="resolution"/>²; a no-op when it
    /// already fits. Grows only (a spot whose resolution drops keeps rendering into its corner; one shadowed spot = one
    /// layer, the memory of the single map it replaces).</summary>
    public unsafe void Ensure(int resolution, int slots)
    {
        resolution = Math.Clamp(resolution, 64, 8192);
        int layers = Math.Clamp(slots, 1, LightComponent.MaxSpotShadows);
        if (DepthTexture != 0 && resolution <= Resolution && layers <= Layers)
            return;
        resolution = Math.Max(resolution, Resolution);
        layers = Math.Max(layers, Layers);
        _gl.GetInteger(GLEnum.DrawFramebufferBinding, out int prevFbo);
        if (DepthTexture != 0)
            _gl.DeleteTexture(DepthTexture);
        DepthTexture = _gl.GenTexture();
        _gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0);
        _gl.BindTexture(TextureTarget.Texture2DArray, DepthTexture);
        _gl.TexImage3D(TextureTarget.Texture2DArray, 0, InternalFormat.DepthComponent24, (uint)resolution, (uint)resolution, (uint)layers, 0,
                       PixelFormat.DepthComponent, PixelType.Float, null);
        _gl.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
        _gl.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
        _gl.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        _gl.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        _gl.TexParameter(TextureTarget.Texture2DArray, TextureParameterName.TextureCompareMode, (int)GLEnum.None);
        _gl.BindTexture(TextureTarget.Texture2DArray, 0);
        for (int i = 0; i < layers; i++)
        {
            if (_fbo[i] == 0)
                _fbo[i] = _gl.GenFramebuffer();   // (re)attached: the texture is new
            _gl.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo[i]);
            _gl.FramebufferTextureLayer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment, DepthTexture, 0, i);
            _gl.DrawBuffer(DrawBufferMode.None);
            _gl.ReadBuffer(ReadBufferMode.None);
            var status = _gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
            if (status != GLEnum.FramebufferComplete)
                Console.Error.WriteLine($"[shadow] spot layer {i} framebuffer incomplete: {status}");
        }
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)prevFbo);
        Resolution = resolution;
        Layers = layers;
    }

    /// <summary>Make slot <paramref name="slot"/>'s <paramref name="res"/>² corner the depth target (cleared, front faces
    /// culled) — what <see cref="ShadowMap"/>'s pass does for a map of that size; <see cref="EndPass"/> restores.</summary>
    public void BeginPass(int slot, int res)
    {
        _gl.GetInteger(GLEnum.FramebufferBinding, out _restoreFbo);
        _rx = 0;
        _ry = 0;
        _rw = Gfx.FramebufferWidth;
        _rh = Gfx.FramebufferHeight;
        if (_restoreFbo != 0)
        {
            _gl.GetInteger(GLEnum.Viewport, _vp.AsSpan());
            _rx = _vp[0];
            _ry = _vp[1];
            _rw = _vp[2];
            _rh = _vp[3];
        }
        _restoreScissor = _gl.IsEnabled(EnableCap.ScissorTest);
        if (_restoreScissor)
            _gl.Disable(EnableCap.ScissorTest);
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo[slot]);
        _gl.Viewport(0, 0, (uint)res, (uint)res);
        _gl.DepthMask(true);
        _gl.Clear(ClearBufferMask.DepthBufferBit);
        _gl.Enable(EnableCap.DepthTest);
        if (_gl.IsRhi)
        {
            // [webgpu] no border colour: the corner's outermost texel ring stays at the clear depth ("lit"), as ShadowMap's
            _gl.GetInteger(GLEnum.ScissorBox, _rhiScissor);
            _gl.Enable(EnableCap.ScissorTest);
            _gl.Scissor(1, 1, (uint)Math.Max(1, res - 2), (uint)Math.Max(1, res - 2));
        }
        _gl.Enable(EnableCap.CullFace);
        _gl.CullFace(TriangleFace.Front);
    }

    public void EndPass()
    {
        if (_gl.IsRhi)
        {
            _gl.Scissor(_rhiScissor[0], _rhiScissor[1], (uint)Math.Max(0, _rhiScissor[2]), (uint)Math.Max(0, _rhiScissor[3]));
            _gl.Disable(EnableCap.ScissorTest);
        }
        _gl.CullFace(TriangleFace.Back);
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)_restoreFbo);
        _gl.Viewport(_rx, _ry, (uint)_rw, (uint)_rh);
        if (_restoreScissor)
            _gl.Enable(EnableCap.ScissorTest);
    }

    /// <summary>Bind the array for sampling on <see cref="TextureUnit"/>; leaves unit 0 active.</summary>
    public void BindForReading()
    {
        _gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0 + TextureUnit);
        _gl.BindTexture(TextureTarget.Texture2DArray, DepthTexture);
        _gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0);
    }

    /// <summary>Bytes of GPU memory the array holds (24-bit depth stored in 4 bytes).</summary>
    public long Bytes => DepthTexture == 0 ? 0 : (long)Resolution * Resolution * 4 * Layers;

    public void Dispose()
    {
        for (int i = 0; i < _fbo.Length; i++)
        if (_fbo[i] != 0)
        {
            _gl.DeleteFramebuffer(_fbo[i]);
            _fbo[i] = 0;
        }
        if (DepthTexture != 0)
            _gl.DeleteTexture(DepthTexture);
        DepthTexture = 0;
        Resolution = 0;
    }
}
