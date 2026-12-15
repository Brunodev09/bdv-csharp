using System.Numerics;
using Silk.NET.OpenGL;

namespace BdvEngine;

/// <summary>
/// [pipeline] The scene colour and depth the frame pipeline keeps for materials: refraction, heat haze, soft particles,
/// transmission, depth fades (three.js's transmission render target / a composer's resolved read buffer, as a first-class
/// engine resource).
/// <para>Two engine <see cref="Texture"/>s with a stable identity (their storage follows the frame size): give them to a
/// material once — <c>mat.Set("u_sceneColor", SceneTextures.Color).Set("u_sceneDepth", SceneTextures.Depth)</c> — and
/// sample them at <c>gl_FragCoord.xy * u_sceneInfo.xy</c>. What they hold depends on when a material reads them:</para>
/// <list type="bullet">
/// <item>in the world pass's <b>transparent</b> lane: the opaque world only (<see cref="RenderPipelineSettings.OpaqueGrab"/>),
/// like three's transmission pass — glass and water refract what is behind them, never themselves;</item>
/// <item>in a <see cref="CameraPass"/> with <see cref="CameraPass.ReadsScene"/> (an FX layer): the whole world pass,
/// transparent surfaces included — soft particles fade against it, a shockwave bends it;</item>
/// <item>in post effects: the world pass's depth (<c>bdvDepth(uv)</c>).</item>
/// </list>
/// <para>Every MeshShader program gets <c>uniform vec4 u_sceneInfo</c> (1/width, 1/height, 1 when the textures hold this
/// frame's scene else 0, 0) and <c>uniform vec4 u_sceneDepthProj</c> (the projection terms that turn a depth-texture value
/// into view distance); <see cref="Glsl"/> declares them with helpers. Colour is linear HDR (the scene before post);
/// depth is window depth 0..1 of the world camera.</para>
/// </summary>
public static class SceneTextures
{
    private static Texture? _color, _depth, _overlay, _far;
    private static int _w, _h;

    /// <summary>The grabbed scene colour (linear HDR, Rgba16f). 1×1 black until a pipeline frame grabs.</summary>
    public static Texture Color
    {
        get
        {
            Ensure();
            return _color!;
        }
    }
    /// <summary>The grabbed scene depth (window depth 0..1; 1 = far). 1×1 far until a pipeline frame grabs.</summary>
    public static Texture Depth
    {
        get
        {
            Ensure();
            return _depth!;
        }
    }

    /// <summary>[overlay] The depth of the camera passes that clear depth and draw over the world (a first-person viewmodel:
    /// <see cref="CameraPass.ClearDepth"/>), grabbed once after them: window depth of their own cameras, 1 where none drew.
    /// The grabbed <see cref="Depth"/> is the world's (taken before them), so a depth effect in post (AO, fog by depth) would
    /// print the world behind a held item onto it: post effects test <c>bdvOverlay(uv)</c> (1 where an overlay drew) and leave
    /// those pixels alone. Only grabbed in frames whose post chain calls <c>bdvOverlay</c>.</summary>
    public static Texture OverlayDepth
    {
        get
        {
            Ensure();
            return _overlay!;
        }
    }
    internal static uint OverlayDepthName => OverlayDepth.GlHandle;
    /// <summary>[overlay] A/B (tests, <c>BDV_AB=overlay</c>): false = no overlay grab, <c>bdvOverlay</c> reads 0 everywhere (the
    /// look before the overlay depth existed: the world's AO printed on a held item).</summary>
    public static bool OverlayMask { get; set; } = true;
    /// <summary>[overlay] A 1×1 depth texture at the far plane (what <c>bdvOverlay</c> reads in a frame with no overlay grab).</summary>
    internal static uint FarDepthName
    {
        get
        {
            Ensure();
            return _far!.GlHandle;
        }
    }

    /// <summary>(1/w, 1/h, valid, log2 w): <c>gl_FragCoord.xy * Info.xy</c> is the grab's uv; valid = 1 while it holds this
    /// frame. [integration] The engine's one scene-colour convention: transmissive materials read the same four values.</summary>
    public static Vector4 Info { get; internal set; } = new(1, 1, 0, 0);

    /// <summary>[integration] The textures exist (a pipeline frame or a material asked for them).</summary>
    internal static bool Exists => _color != null;

    /// <summary>Mip levels of a full chain for <paramref name="w"/>×<paramref name="h"/>.</summary>
    internal static int FullMips(int w, int h)
    {
        int n = 1;
        while ((w > 1 || h > 1) && n < 16)
        {
            w = Math.Max(1, w >> 1);
            h = Math.Max(1, h >> 1);
            n++;
        }
        return n;
    }

    /// <summary>[integration] The opaque grab (<see cref="RenderPipelineSettings.OpaqueGrab"/>) as the scene-colour source of
    /// transmissive materials: the pipeline's capture feeds them too — one capture per frame, its mips built only when a
    /// refracting material samples blurred levels.</summary>
    internal static readonly OpaqueSource Opaque = new();

    internal sealed class OpaqueSource : ISceneColorSource
    {
        private bool _mipFilter;
        public Texture? Texture => _color;
        public int MipLevels { get; private set; } = 1;
        public int Width => _w;
        public int Height => _h;

        /// <summary>After the grab: the mip chain when <paramref name="mips"/>, else level 0 only (the sampling every other
        /// reader of <see cref="Color"/> has always had).</summary>
        internal void Finish(GfxContext gl, bool mips)
        {
            if (_color == null)
                return;
            if (!mips)
            {
                MipLevels = 1;
                if (!_mipFilter)
                    return;
                _color.Bind();
                gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
                gl.BindTexture(TextureTarget.Texture2D, 0);
                _mipFilter = false;
                return;
            }
            _color.Bind();
            gl.GenerateMipmap(TextureTarget.Texture2D);
            if (!_mipFilter)
            {
                gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.LinearMipmapLinear);
                _mipFilter = true;
            }
            gl.BindTexture(TextureTarget.Texture2D, 0);
            FullscreenPass.ForgetBindings();
            MipLevels = FullMips(_w, _h);
        }

        /// <summary>New storage (resize): level 0 only until the next <see cref="Finish"/> with mips.</summary>
        internal void Reset()
        {
            _mipFilter = false;
            MipLevels = 1;
        }
    }
    /// <summary>Projection terms (M33, M43, M34, M44) of the camera the depth was rendered with: view distance =
    /// <c>(p.y − n·p.w) / (n·p.z − p.x)</c> negated, n = 2·depth − 1 (any projection: perspective, orthographic, off-centre).</summary>
    public static Vector4 DepthProj { get; internal set; } = new(-1, -1, -1, 0);

    /// <summary>GLSL declarations + helpers for shaders that sample the grab (paste into a <c>Materials.Shader</c> fragment or a
    /// surface hook's <c>Uniforms</c>): <c>bdvSceneUv()</c>, <c>bdvSceneColor(uv)</c>, <c>bdvSceneDepth(uv)</c>,
    /// <c>bdvViewDistance(depth)</c> (view-space distance of a depth value) and <c>bdvSoftFade(fragDistance, softness)</c>.</summary>
    public const string Glsl = @"
uniform sampler2D u_sceneColor;
uniform sampler2D u_sceneDepth;
uniform vec4 u_sceneInfo;
uniform vec4 u_sceneDepthProj;
vec2 bdvSceneUv() { return gl_FragCoord.xy * u_sceneInfo.xy; }
vec3 bdvSceneColor(vec2 uv) { return textureLod(u_sceneColor, uv, 0.0).rgb; }   // level 0 (the grab may carry a mip chain for refraction)
float bdvSceneDepth(vec2 uv) { return textureLod(u_sceneDepth, uv, 0.0).r; }   // [wyrdmark-ocean] explicit level: no implicit derivatives (marches, branches)
float bdvViewDistance(float depth) {
    float n = depth * 2.0 - 1.0;
    return -(u_sceneDepthProj.y - n * u_sceneDepthProj.w) / (n * u_sceneDepthProj.z - u_sceneDepthProj.x);
}
// 0 where the fragment touches the scene behind it, 1 once it is `softness` in front of it (soft particles)
float bdvSoftFade(float fragDistance, float softness) {
    if (u_sceneInfo.z < 0.5) return 1.0;
    float scene = bdvViewDistance(bdvSceneDepth(bdvSceneUv()));
    return clamp((scene - fragDistance) / max(softness, 1e-4), 0.0, 1.0);
}
";

    private static unsafe void Ensure()
    {
        if (_color != null)
            return;
        if (!Gfx.HasGpu)
            throw new InvalidOperationException("SceneTextures: no GPU context yet");
        _color = Texture.CreateBlank("__scene_color", 1, 1);
        _depth = Texture.CreateBlank("__scene_depth", 1, 1);
        _overlay = Texture.CreateBlank("__scene_overlay", 1, 1);   // [overlay]
        _far = Texture.CreateBlank("__scene_far", 1, 1);
        _w = _h = 0;
        Allocate(1, 1);
        DepthStorage(Gfx.Ctx, _far, 1, 1);
        // a far, black first image
        var gl = Gfx.Ctx;
        gl.GetInteger(GetPName.DrawFramebufferBinding, out int prev);
        uint fbo = gl.GenFramebuffer();
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, fbo);
        gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, _color.GlHandle, 0);
        gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment, TextureTarget.Texture2D, _depth.GlHandle, 0);
        gl.Viewport(0, 0, 1, 1);
        gl.ClearColor(0, 0, 0, 1);
        gl.ClearDepth(1.0);
        gl.DepthMask(true);
        gl.Clear((uint)(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit));
        foreach (var t in new[] { _overlay, _far })   // [overlay] both far too
        {
            gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment, TextureTarget.Texture2D, t.GlHandle, 0);
            gl.Clear((uint)ClearBufferMask.DepthBufferBit);
        }
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)prev);
        gl.DeleteFramebuffer(fbo);
    }

    /// <summary>[overlay] Depth32f storage for a grab-style depth texture (nearest, no compare).</summary>
    private static unsafe void DepthStorage(GfxContext gl, Texture t, int w, int h)
    {
        t.Bind();
        gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.DepthComponent32f, (uint)w, (uint)h, 0, PixelFormat.DepthComponent, PixelType.Float, (void*)0);
        t.SetStorage(w, h, TexelType.UnsignedByte);
        SetSampling(gl, linear: false);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureCompareMode, (int)GLEnum.None);
        gl.BindTexture(TextureTarget.Texture2D, 0);
    }

    /// <summary>Size the grab textures (the pipeline calls it with the scene target's size).</summary>
    internal static unsafe void Allocate(int w, int h)
    {
        Ensure();
        if (w == _w && h == _h)
            return;
        _w = w;
        _h = h;
        var gl = Gfx.Ctx;
        FullscreenPass.ForgetBindings();
        _color!.Bind();
        gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba16f, (uint)w, (uint)h, 0, PixelFormat.Rgba, PixelType.HalfFloat, (void*)0);
        _color.SetStorage(w, h, TexelType.HalfFloat);
        SetSampling(gl, linear: true);
        Opaque.Reset();   // [integration] the new storage has no mips
        _depth!.Bind();
        gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.DepthComponent32f, (uint)w, (uint)h, 0, PixelFormat.DepthComponent, PixelType.Float, (void*)0);   // = the scene targets (blits need equal formats)
        _depth.SetStorage(w, h, TexelType.UnsignedByte);
        SetSampling(gl, linear: false);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureCompareMode, (int)GLEnum.None);
        gl.BindTexture(TextureTarget.Texture2D, 0);
        DepthStorage(gl, _overlay!, w, h);   // [overlay] the same size as the depth grab (blits need equal sizes)
    }

    private static void SetSampling(GfxContext gl, bool linear)
    {
        int f = linear ? (int)TextureMinFilter.Linear : (int)TextureMinFilter.Nearest;
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, f);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, f);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
    }

    internal static uint ColorName => Color.GlHandle;
    internal static uint DepthName => Depth.GlHandle;
    internal static int Width => _w;
    /// <summary>GPU bytes of the grab textures (colour Rgba16f + depth 32F).</summary>
    public static long Bytes => _color == null ? 0 : (long)_w * _h * 12;
    internal static int Height => _h;

    internal static Vector4 ProjTerms(in Matrix4x4 p) => new(p.M33, p.M43, p.M34, p.M44);
}
