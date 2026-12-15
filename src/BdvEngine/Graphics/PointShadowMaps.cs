using System.Numerics;
using Silk.NET.OpenGL;

namespace BdvEngine;

/// <summary>
/// [shadows] Point-light shadows: ONE depth cube-map array (Depth32F, six layers per light, no colour attachment) for every
/// shadowed point light of a frame, sampled in the lit shaders through a single <c>samplerCubeArray</c>. Cube sampling
/// picks the face and the neighbouring texels in hardware, across face edges too (seamless on WebGPU / Metal, and on GL
/// with <c>GL_TEXTURE_CUBE_MAP_SEAMLESS</c>), so the filter has no seams. Each face is a 90° perspective depth pass culled
/// against its own frustum (after a sphere test against the light's range).
/// </summary>
public sealed class PointShadowMaps : IDisposable
{
    /// <summary>Hard cap of shadowed point lights per frame (<see cref="PointShadowSettings.MaxLights"/> is clamped to it).</summary>
    public const int MaxLights = 8;
    /// <summary>Texture unit of the cube array in the lit / PBR / hooked shaders. [integration] 31, the top unit (17 is the
    /// physical model's metalness map); material custom textures stop at 30.</summary>
    public const int TextureUnit = 31;

    public uint DepthTexture
    {
        get; private set;
    }
    public int Resolution
    {
        get; private set;
    }
    public int Lights
    {
        get; private set;
    }

    private readonly GfxContext _gl = Gfx.Ctx;
    private uint[] _fbo = Array.Empty<uint>();
    private readonly ShadowPassTarget _target = new();
    private static bool _seamless;

    /// <summary>The six faces' look directions and up vectors (the cube-map face convention: face f's image has its s axis
    /// along the camera's right and t along its up, so texel (s, t) of a face is what that face's camera saw there).</summary>
    private static readonly Vector3[] Dirs = { Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ };
    private static readonly Vector3[] Ups = { -Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ, -Vector3.UnitY, -Vector3.UnitY };

    /// <summary>(Re)allocate for <paramref name="lights"/> cubes of <paramref name="resolution"/>² faces; a no-op when
    /// unchanged. Grows in steps (1, 2, 4, 8 lights) so a light count that wobbles does not reallocate every frame.</summary>
    public unsafe void Ensure(int resolution, int lights)
    {
        resolution = Math.Clamp(resolution, 16, 4096);
        lights = Math.Clamp(lights, 1, MaxLights);
        int cap = lights <= 1 ? 1 : lights <= 2 ? 2 : lights <= 4 ? 4 : MaxLights;
        if (DepthTexture != 0 && resolution == Resolution && cap <= Lights)
            return;
        cap = Math.Max(cap, resolution == Resolution ? Lights : 0);
        if (!_seamless && !_gl.IsRhi)
        {
            _gl.Enable(EnableCap.TextureCubeMapSeamless);
            _seamless = true;
        }   // GL: filter across faces
        _gl.GetInteger(GLEnum.DrawFramebufferBinding, out int prevFbo);
        if (DepthTexture != 0)
            _gl.DeleteTexture(DepthTexture);
        DepthTexture = _gl.GenTexture();
        _gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0);
        _gl.BindTexture(TextureTarget.TextureCubeMapArray, DepthTexture);
        _gl.TexImage3D(TextureTarget.TextureCubeMapArray, 0, InternalFormat.DepthComponent32f, (uint)resolution, (uint)resolution, (uint)(6 * cap), 0,
                       PixelFormat.DepthComponent, PixelType.Float, null);
        _gl.TexParameter(TextureTarget.TextureCubeMapArray, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
        _gl.TexParameter(TextureTarget.TextureCubeMapArray, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
        _gl.TexParameter(TextureTarget.TextureCubeMapArray, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        _gl.TexParameter(TextureTarget.TextureCubeMapArray, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        _gl.TexParameter(TextureTarget.TextureCubeMapArray, TextureParameterName.TextureWrapR, (int)TextureWrapMode.ClampToEdge);
        _gl.TexParameter(TextureTarget.TextureCubeMapArray, TextureParameterName.TextureCompareMode, (int)GLEnum.None);
        _gl.BindTexture(TextureTarget.TextureCubeMapArray, 0);
        foreach (var f in _fbo)
        if (f != 0)
            _gl.DeleteFramebuffer(f);
        _fbo = new uint[6 * cap];
        for (int l = 0; l < _fbo.Length; l++)
        {
            _fbo[l] = _gl.GenFramebuffer();
            _gl.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo[l]);
            _gl.FramebufferTextureLayer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment, DepthTexture, 0, l);
            _gl.DrawBuffer(DrawBufferMode.None);
            _gl.ReadBuffer(ReadBufferMode.None);
            var status = _gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
            if (status != GLEnum.FramebufferComplete)
                Console.Error.WriteLine($"[shadow] point-shadow face {l} incomplete: {status}");
        }
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)prevFbo);
        Resolution = resolution;
        Lights = cap;
        Generation++;   // [wyrdmark-perf-render] every cube's content is gone
    }
    /// <summary>[wyrdmark-perf-render] Counts reallocations (a kept cube is valid only within one generation).</summary>
    public int Generation
    {
        get; private set;
    }

    /// <summary>Light-space view-projection of face <paramref name="face"/> (0..5 = +X −X +Y −Y +Z −Z) of a light at
    /// <paramref name="pos"/>: 90° square perspective from <paramref name="near"/> to <paramref name="far"/>, GL clip depth
    /// (window depth = far·(z − near) / (z·(far − near)) for view depth z).</summary>
    public static Matrix4x4 FaceViewProj(Vector3 pos, int face, float near, float far)
    {
        var view = Matrix4x4.CreateLookAt(pos, pos + Dirs[face], Ups[face]);
        var proj = Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 2f, 1f, near, far);
        return view * proj * CascadedShadowMap.GlDepth;
    }

    /// <summary>Make face <paramref name="face"/> of light slot <paramref name="slot"/> the depth target.</summary>
    public void BeginPass(int slot, int face) => _target.Begin(_gl, _fbo[slot * 6 + face], Resolution);
    public void EndPass() => _target.End(_gl);

    /// <summary>Bind the cube array for sampling on <see cref="TextureUnit"/>; leaves unit 0 active.</summary>
    public void BindForReading()
    {
        _gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0 + TextureUnit);
        _gl.BindTexture(TextureTarget.TextureCubeMapArray, DepthTexture);
        _gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0);
    }

    /// <summary>Bytes of GPU memory the cube array holds.</summary>
    public long Bytes => DepthTexture == 0 ? 0 : (long)Resolution * Resolution * 4 * 6 * Lights;

    public void Dispose()
    {
        foreach (var f in _fbo)
        if (f != 0)
            _gl.DeleteFramebuffer(f);
        _fbo = Array.Empty<uint>();
        if (DepthTexture != 0)
            _gl.DeleteTexture(DepthTexture);
        DepthTexture = 0;
    }
}

/// <summary>[shadows] One shadowed point light of a frame (<see cref="FrameParams.PointShadows"/>): its index in the light
/// array, its cube slot and parameters.</summary>
public struct PointShadow
{
    public int LightIndex, Slot;
    public Vector3 Position;
    public float Near, Far, Radius, Strength, SourceRadius;
}

/// <summary>[shadows] The cascaded sun shadow of a frame (<see cref="FrameParams.Cascades"/>).</summary>
public sealed class CascadeFrame
{
    public int Count;
    public readonly Matrix4x4[] ViewProj = new Matrix4x4[CascadedShadowMap.MaxCascades];
    public readonly Vector4[] Info = new Vector4[CascadedShadowMap.MaxCascades];
    /// <summary>x = depth bias (texels), y = normal bias (texels), z = blend fraction, w = PCF radius (texels).</summary>
    public Vector4 Params;
    /// <summary>x = fade start (view depth), y = max distance, z = PCSS 2·tan(angle / 2) (0 = PCF), w = max softness (texels).</summary>
    public Vector4 Fade;
    public Vector3 ViewDir;
    public float Resolution;

    /// <summary>Copy another frame's cascades (a pipeline view pass shares the world pass's).</summary>
    public void CopyFrom(CascadeFrame o)
    {
        Count = o.Count;
        Array.Copy(o.ViewProj, ViewProj, ViewProj.Length);
        Array.Copy(o.Info, Info, Info.Length);
        Params = o.Params;
        Fade = o.Fade;
        ViewDir = o.ViewDir;
        Resolution = o.Resolution;
    }
}
