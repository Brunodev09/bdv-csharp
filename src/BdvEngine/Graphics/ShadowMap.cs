using System.Numerics;
using Silk.NET.OpenGL;

namespace BdvEngine;

/// <summary>How the sun's shadow map is filtered and biased.</summary>
public enum ShadowFilter
{
    /// <summary>The engine's original filter: a 3×3 grid of nearest-texel taps spaced
    /// <see cref="ShadowSettings.SoftnessTexels"/> apart, with a slope-scaled <see cref="ShadowSettings.Bias"/>
    /// (larger at grazing light). The default; every existing scene keeps it.</summary>
    Legacy,
    /// <summary>three.js r186 <c>PCFShadowMap</c>, exactly: 5 Vogel-disk taps of radius
    /// <see cref="ShadowSettings.SoftnessTexels"/> (three <c>shadow.radius</c>) rotated per pixel by
    /// interleaved-gradient noise, each a 2×2 bilinear depth comparison; a CONSTANT depth
    /// <see cref="ShadowSettings.Bias"/> with three's sign (<c>shadow.bias</c>: negative = toward the light).
    /// Use with <see cref="ShadowSettings.NormalBias"/>, <see cref="ShadowSettings.Near"/>/<see cref="ShadowSettings.Far"/>
    /// and <see cref="ShadowSettings.LightDistance"/> to port a three.js sun 1:1.</summary>
    Three,
    /// <summary>[shadows] Contact-hardening soft shadows (PCSS-class): a blocker search measures how far each receiver is
    /// from its occluder, and the filter widens with that distance and the light's size — sharp where an object touches the
    /// ground, soft far from it. Sun: <see cref="ShadowSettings.LightAngle"/>; point / spot lights:
    /// <see cref="LightComponent.SourceRadius"/>. Applies to cascaded sun shadows (<see cref="ShadowSettings.Cascades"/> &gt; 0)
    /// and point-light shadows; the single box map treats it as <see cref="Three"/>.</summary>
    Pcss,
}

/// <summary>Per-world shadow settings, on <see cref="WorldEnvironment"/>. Tuning these is the
/// normal way to fix shadow problems, so they're plain public fields the inspector picks up.</summary>
public sealed class ShadowSettings
{
    /// <summary>Cast shadows from the sun. Off costs nothing — no depth pass, no extra samplers.</summary>
    public bool Enabled = true;

    /// <summary>Shadow map edge length. 2048 is a good default; 4096 buys sharper edges over a
    /// large <see cref="Distance"/> at 4x the memory.</summary>
    public int Resolution = 2048;

    /// <summary>Half-extent, in world units, of the area around the camera's focus that receives
    /// shadows. This is the resolution/coverage dial: 40 over a 2048 map is ~2.5cm per texel;
    /// stretching it to 400 for a whole island makes each texel 20cm and edges get chunky.</summary>
    public float Distance = 45f;

    /// <summary>Depth offset, in light-space units, applied when comparing — the fix for shadow
    /// acne (a surface shadowing itself in stripes). Too much instead causes peter-panning, where
    /// a shadow detaches from the object's feet.</summary>
    public float Bias = 0.0016f;

    /// <summary>Softening radius in shadow-map texels (PCF taps span this). 1 = a 3x3 kernel.</summary>
    public float SoftnessTexels = 1.2f;

    /// <summary>How much direct sun a fully shadowed fragment loses: 1 = all of it (three.js parity),
    /// 0 = no shadow at all. Ambient still applies underneath, so 1 does not mean black.</summary>
    public float Strength = 0.75f;

    /// <summary>World-space offset of the shadow lookup along the surface's (vertex) normal — three.js
    /// <c>shadow.normalBias</c>, same units and meaning. The robust acne fix for sloped and curved surfaces
    /// (hat brims, roofs, spheres): unlike a depth bias it scales with the slope by construction.
    /// 0 (default) = off. Works with either <see cref="Filter"/>.</summary>
    public float NormalBias;

    /// <summary>Filtering / bias model (<see cref="ShadowFilter.Legacy"/> by default; <see cref="ShadowFilter.Three"/>
    /// = three.js r186 PCFShadowMap).</summary>
    public ShadowFilter Filter = ShadowFilter.Legacy;

    /// <summary>Shadow camera near / far planes, measured from the light along the sun direction (three.js
    /// <c>shadow.camera.near / far</c>). Null = the engine's box (0.05 .. 4 × <see cref="Distance"/>). Set both
    /// when porting a three.js <c>shadow.bias</c>: the bias is in units of (far − near).</summary>
    public float? Near, Far;

    /// <summary>Distance from the shadow focus back to the light (three.js: <c>light.position − light.target</c>
    /// length). Null = 2 × <see cref="Distance"/>.</summary>
    public float? LightDistance;

    /// <summary>Centre of the shadowed box (three.js <c>light.target.position</c>). Null (default) = the camera's
    /// target, which keeps shadows around whatever the camera looks at.</summary>
    public Vector3? Focus;

    /// <summary>Snap the box to whole shadow texels (default true): keeps edges from crawling while the camera-centred
    /// box follows the camera. False = the box sits exactly on <see cref="Focus"/>, as three.js places its shadow camera
    /// (use with a fixed <see cref="Focus"/> for 1:1 texel parity).</summary>
    public bool SnapToTexels = true;

    /// <summary>Vertical half-extent of the box when it differs from <see cref="Distance"/> (three.js non-square
    /// <c>shadow.camera</c>: top/bottom ≠ left/right). Null = square.</summary>
    public float? DistanceY;

    // ── [shadows] cascaded sun shadows (docs/native/shadows.md) ──────────────────────────────────────────────────────────

    /// <summary>Cascaded shadow maps for the sun: 0 (default) = the single box above (<see cref="Distance"/> around the
    /// camera target, for orbit / top-down cameras); 1–4 = the view frustum, from the camera's near plane to
    /// <see cref="MaxDistance"/>, split into this many cascades — first-person and open-world views. Each cascade is one
    /// layer of a depth texture array of <see cref="Resolution"/>², fitted with a rotation-invariant bounding sphere snapped
    /// to its texel grid (edges never crawl when the camera turns or moves), its casters culled against its own box (on
    /// WebGPU by the GPU scene's compute cull).</summary>
    public int Cascades;
    /// <summary>Cascaded mode: how far from the camera shadows reach (world units, along the view direction).</summary>
    public float MaxDistance = 60f;
    /// <summary>Cascaded mode: split scheme between uniform (0) and logarithmic (1) cascade distances — the practical split
    /// scheme. Higher puts more resolution near the camera.</summary>
    public float SplitLambda = 0.75f;
    /// <summary>Cascaded mode: fraction of each cascade (toward its edge) that cross-fades into the next one, so the change
    /// of resolution never shows as a line.</summary>
    public float CascadeBlend = 0.12f;
    /// <summary>[wyrdmark-perf-render] Cascaded mode, <see cref="ShadowFilter.Three"/>: PCF taps per receiver — 8 (default: the
    /// engine's Vogel disk) or 5 = three.js r186 <c>PCFShadowMap</c> exactly (5 Vogel taps rotated by interleaved-gradient noise,
    /// each a 2×2 bilinear compare): what a port of a three.js CSM scene draws, and ~⅓ cheaper per receiver. With
    /// <see cref="CascadeBlend"/> 0 it is three's CSM addon (<c>fade = false</c>). Other values act as 8.</summary>
    public int CascadeTaps = 8;
    /// <summary>[wyrdmark-perf-render] Cascaded mode: the cascades re-render only while the sun is brighter than this (the largest
    /// channel of <see cref="WorldEnvironment.Sun"/>'s colour × intensity); below it they keep their last maps and matrices — the
    /// programs, their shadow sampling and the frame variant stay as they are (no recompile when a light dims). three.js:
    /// <c>shadow.autoUpdate = lightIntensity &gt; 0.02</c> (WYRDMARK's renderer: night, interiors, dungeons). 0 = always (default).</summary>
    public float RefreshMinSun;
    /// <summary>Cascaded mode: fraction of <see cref="MaxDistance"/> over which shadows fade out at the far end.</summary>
    public float FadeOut = 0.1f;
    /// <summary>Cascaded mode: receiver depth offset toward the sun, in shadow-map texels of the cascade it is read from
    /// (so every cascade gets the same relative bias).</summary>
    public float DepthBiasTexels = 1f;
    /// <summary>Cascaded mode: lookup offset along the surface normal, in texels of the cascade (normal-offset shadows;
    /// scales with each cascade's texel size).</summary>
    public float NormalBiasTexels = 0.75f;
    /// <summary>Cascaded mode: how far beyond a cascade's box toward the sun casters still count (world units): a tall
    /// cliff or tree outside the view still throws its shadow in. 0 = <see cref="MaxDistance"/>.</summary>
    public float CasterReach;
    /// <summary>Cascaded mode: cascades after the first re-render every N frames (staggered, round-robin), unless the
    /// camera moved them off what they cover — far cascades change slowly, so 2–4 saves most of their cost. 1 = every
    /// cascade every frame.</summary>
    public int FarCascadeInterval = 1;
    /// <summary><see cref="ShadowFilter.Pcss"/> (cascaded mode): the sun's angular diameter in degrees (the real sun: 0.53).
    /// Larger = softer shadows far from their casters.</summary>
    public float LightAngle = 0.53f;
    /// <summary><see cref="ShadowFilter.Pcss"/>: widest penumbra in texels of the cascade (caps the filter's cost).</summary>
    public float MaxSoftnessTexels = 24f;

    /// <summary>[malleus-perf2] Cascaded mode (WebGPU): casters unchanged for 30 frames that draw with the plain depth program
    /// are rendered once per cascade matrix into a cache; a cascade rendered again with the same matrix copies them in and
    /// draws only the others — the same map, texel for texel (MeshRenderer.ShadowCache.cs). Off by default: in MALLEUS most
    /// casters sway (dynamic) and the layer copy cost what the static draws saved (docs/native/perf.md §9); a game whose
    /// casters are mostly still turns it on. <c>BDV_SHADOW_STATIC_CACHE=0|1</c> overrides it.</summary>
    public bool StaticCasterCache;

    /// <summary>[shadows] Point-light shadows (<see cref="LightComponent.CastShadows"/> on point lights).</summary>
    public PointShadowSettings Point = new();
}

/// <summary>[shadows] Point-light shadow settings (<see cref="ShadowSettings.Point"/>). Shadowed point lights render into one
/// depth cube-map array: six faces per light, each culled against its own frustum, sampled seamlessly across faces.</summary>
public sealed class PointShadowSettings
{
    /// <summary>Shadowed point lights per frame (the most relevant ones in light-selection order; the others light
    /// unshadowed). Each costs up to six depth passes and 6 × <see cref="Resolution"/>² × 4 bytes. At most
    /// <see cref="PointShadowMaps.MaxLights"/>.</summary>
    public int MaxLights = 4;
    /// <summary>Cube face edge in texels, shared by every shadowed point light (the cube array has one size).</summary>
    public int Resolution = 512;
    /// <summary>Filter: <see cref="ShadowFilter.Three"/> = PCF (Vogel taps of bilinear compares, radius
    /// <see cref="LightComponent.ShadowRadius"/> texels), <see cref="ShadowFilter.Pcss"/> = contact-hardening soft shadows
    /// from <see cref="LightComponent.SourceRadius"/>.</summary>
    public ShadowFilter Filter = ShadowFilter.Three;
    /// <summary>Receiver depth offset toward the light, in texels of the cube face at the receiver's distance.</summary>
    public float DepthBiasTexels = 1f;
    /// <summary>Lookup offset along the surface normal, in texels at the receiver's distance.</summary>
    public float NormalBiasTexels = 0.75f;
    /// <summary>Widest PCSS penumbra in texels.</summary>
    public float MaxSoftnessTexels = 16f;
}

/// <summary>
/// A single directional (sun) shadow map: one depth-only render target, plus the light-space
/// matrix the main pass uses to look up whether a fragment is occluded.
///
/// <para><b>Scope.</b> The sun only. Point-light shadows need cube maps (or six passes) and a much
/// bigger budget; a sun shadow is the one that makes a scene read as grounded, which is the whole
/// reason to start here.</para>
///
/// <para><b>Coverage.</b> An orthographic box centred on the camera's focus, sized by
/// <see cref="ShadowSettings.Distance"/>. The centre is snapped to the shadow map's texel grid —
/// without that, moving the camera makes shadow edges crawl and shimmer, which reads as a bug even
/// though every individual frame is correct.</para>
/// </summary>
public sealed class ShadowMap : IDisposable
{
    /// <summary>Texture unit the shadow map binds to in the lit/PBR shaders. 0 is the diffuse map,
    /// 1 is reserved for normal maps.</summary>
    public const int ShadowTextureUnit = 2;

    public uint DepthTexture
    {
        get; private set;
    }
    public int Resolution
    {
        get; private set;
    }

    /// <summary>World → light clip space, for the main pass's lookup.</summary>
    public Matrix4x4 LightViewProj { get; private set; } = Matrix4x4.Identity;

    /// <summary>World-space depth of the light box (far − near) of the last pass: one unit of shadow depth.</summary>
    public float DepthRange { get; private set; } = 1f;

    private readonly GfxContext _gl = Gfx.Ctx;
    private uint _fbo;

    public ShadowMap(int resolution)
    {
        Resolution = resolution;
        _fbo = _gl.GenFramebuffer();
        DepthTexture = _gl.GenTexture();
        Allocate(resolution);
    }

    private unsafe void Allocate(int size)
    {
        Resolution = size;
        // [three] keep the caller's framebuffer bound (created mid-render: a post-fx HDR target or a three.js render
        // target is bound — rebinding the default one sent that first frame's scene to the screen)
        _gl.GetInteger(GLEnum.DrawFramebufferBinding, out int prevFbo);
        _gl.BindTexture(TextureTarget.Texture2D, DepthTexture);
        _gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.DepthComponent24,
                       (uint)size, (uint)size, 0, PixelFormat.DepthComponent, PixelType.Float, null);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);

        // Clamp to a border of depth 1.0 ("nothing occludes here"), so geometry outside the shadow
        // box is lit rather than picking up the edge texel and smearing a shadow across the world.
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToBorder);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToBorder);
        Span<float> border = stackalloc float[] { 1f, 1f, 1f, 1f };
        fixed (float* b = border)
            _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureBorderColor, b);

        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo);
        _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment,
                                 TextureTarget.Texture2D, DepthTexture, 0);
        // Depth-only: with no colour attachment the draw/read buffers must be explicitly None or
        // the FBO is incomplete.
        _gl.DrawBuffer(DrawBufferMode.None);
        _gl.ReadBuffer(ReadBufferMode.None);

        var status = _gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        if (status != GLEnum.FramebufferComplete)
            Console.Error.WriteLine($"[shadow] framebuffer incomplete: {status}");

        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)prevFbo);
        _gl.BindTexture(TextureTarget.Texture2D, 0);
    }

    public void Resize(int size)
    {
        if (size == Resolution || size <= 0)
            return;
        Allocate(size);
    }

    /// <summary>Fit the light frustum around <paramref name="focus"/> and make this the draw target.
    /// Leaves the viewport at the shadow map's size; the caller restores it.</summary>
    private int _restoreFbo;
    private int _restoreX, _restoreY, _restoreW, _restoreH;
    private bool _restoreScissor;

    public void BeginPass(Vector3 focus, Vector3 sunDirection, float distance)
        => BeginPass(focus, sunDirection, distance, null, null, null);

    /// <summary><see cref="BeginPass(Vector3, Vector3, float)"/> with an explicit light box depth (three.js
    /// <c>shadow.camera.near/far</c> and the light's distance from its target); nulls keep the engine's box.</summary>
    public void BeginPass(Vector3 focus, Vector3 sunDirection, float distance, float? near, float? far, float? lightDistance)
        => BeginPass(focus, sunDirection, distance, near, far, lightDistance, true);

    /// <summary><see cref="BeginPass(Vector3, Vector3, float, float?, float?, float?)"/>; <paramref name="snap"/> = false
    /// keeps the box exactly on <paramref name="focus"/> (<see cref="ShadowSettings.SnapToTexels"/>).</summary>
    public void BeginPass(Vector3 focus, Vector3 sunDirection, float distance, float? near, float? far, float? lightDistance, bool snap)
        => BeginPass(focus, sunDirection, distance, near, far, lightDistance, snap, null);

    /// <summary>As above with a separate vertical half-extent (<see cref="ShadowSettings.DistanceY"/>).</summary>
    public void BeginPass(Vector3 focus, Vector3 sunDirection, float distance, float? near, float? far, float? lightDistance, bool snap, float? distanceY)
        => BeginPass(focus, sunDirection, distance, near, far, lightDistance, snap, distanceY, glDepth: false);

    /// <summary>As above; <paramref name="glDepth"/>: a GL-style light projection (clip z −1..1, window depth 0..1 linear
    /// over near..far) — three.js's shadow camera, so <c>shadow.bias</c> keeps its units (<see cref="ShadowFilter.Three"/>).</summary>
    public void BeginPass(Vector3 focus, Vector3 sunDirection, float distance, float? near, float? far, float? lightDistance, bool snap, float? distanceY, bool glDepth)
    {
        LightViewProj = PassLightViewProj(focus, sunDirection, distance, Resolution, near, far, lightDistance, snap, distanceY, glDepth);
        DepthRange = (far ?? MathF.Max(distance, 1f) * 4f) - (near ?? 0.05f);
        BeginTarget();
    }

    /// <summary>A pass with an explicit light view-projection (spot-light shadows: <see cref="SpotLightViewProj"/>),
    /// <paramref name="depthRange"/> = far − near of that projection. Same target handling as the sun's pass.</summary>
    public void BeginPass(in Matrix4x4 lightViewProj, float depthRange)
    {
        LightViewProj = lightViewProj;
        DepthRange = depthRange;
        BeginTarget();
    }

    /// <summary>Spot-light shadow camera (three.js <c>SpotLightShadow</c>): a perspective frustum at
    /// <paramref name="position"/> looking along <paramref name="direction"/>, field of view = the cone's full angle
    /// (+ a small margin, capped below 180°), square, from <paramref name="near"/> to <paramref name="far"/>. GL-style
    /// depth (window depth 0..1 over the whole near..far range, like the <see cref="ShadowFilter.Three"/> sun), so
    /// <see cref="LightComponent.ShadowBias"/> has three's units.</summary>
    public static Matrix4x4 SpotLightViewProj(Vector3 position, Vector3 direction, float coneDegrees, float near, float far)
    {
        var dir = direction.LengthSquared() < 1e-8f ? new Vector3(0, -1, 0) : Vector3.Normalize(direction);
        var up = MathF.Abs(Vector3.Dot(dir, Vector3.UnitY)) > 0.99f ? Vector3.UnitZ : Vector3.UnitY;
        var view = Matrix4x4.CreateLookAt(position, position + dir, up);
        float fov = Math.Clamp(coneDegrees + 2f, 1f, 170f) * MathF.PI / 180f;
        near = MathF.Max(near, 1e-4f);
        far = MathF.Max(far, near * 2f);
        var proj = Matrix4x4.CreatePerspectiveFieldOfView(fov, 1f, near, far);
        return view * proj * new Matrix4x4(1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 2, 0, 0, 0, -1, 1);
    }

    private void BeginTarget()
    {
        // Remember the target we're interrupting so EndPass can put it back. Reading it from GL
        // rather than taking it as a parameter keeps every existing caller working unchanged.
        _gl.GetInteger(GLEnum.FramebufferBinding, out _restoreFbo);
        _restoreX = 0;
        _restoreY = 0;
        _restoreW = Gfx.FramebufferWidth;
        _restoreH = Gfx.FramebufferHeight;
        if (_restoreFbo != 0)
        {
            // An off-screen target is rarely the window's size (the HDR buffer matches it, but a
            // future half-res path would not), so take the viewport as it stands.
            Span<int> vp = stackalloc int[4];
            _gl.GetInteger(GLEnum.Viewport, vp);
            _restoreX = vp[0];
            _restoreY = vp[1];   // [three] a viewport inside the target (renderer.setViewport)
            _restoreW = vp[2];
            _restoreH = vp[3];
        }
        // [three] the shadow map is never scissored by the camera pass's scissor rectangle
        _restoreScissor = _gl.IsEnabled(EnableCap.ScissorTest);
        if (_restoreScissor)
            _gl.Disable(EnableCap.ScissorTest);

        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo);
        _gl.Viewport(0, 0, (uint)Resolution, (uint)Resolution);
        _gl.DepthMask(true);   // [shadows] before the clear: a depth clear honours the write mask
        _gl.Clear(ClearBufferMask.DepthBufferBit);
        _gl.Enable(EnableCap.DepthTest);
        if (_gl.IsRhi)
        {
            // [webgpu] no border colour: keep the outermost texel ring at the clear depth ("lit"), so a clamp-to-edge lookup
            // outside the light box reads lit as GL's CLAMP_TO_BORDER(1.0) does
            _gl.GetInteger(GLEnum.ScissorBox, _rhiScissor);
            _gl.Enable(EnableCap.ScissorTest);
            _gl.Scissor(1, 1, (uint)Math.Max(1, Resolution - 2), (uint)Math.Max(1, Resolution - 2));
        }

        // Front-face culling during the depth pass pushes acne to surfaces the camera can't see.
        // It's the cheapest half of the acne fix; the depth bias is the other half.
        _gl.Enable(EnableCap.CullFace);
        _gl.CullFace(TriangleFace.Front);
    }

    /// <summary>[wave 3 perf] The light view-projection <see cref="BeginPass(Vector3, Vector3, float, float?, float?, float?, bool, float?, bool)"/>
    /// sets, computed without a pass (the GPU scene culls shadow casters against it before the pass begins).</summary>
    internal static Matrix4x4 PassLightViewProj(Vector3 focus, Vector3 sunDirection, float distance, int resolution, float? near, float? far,
                                                float? lightDistance, bool snap, float? distanceY, bool glDepth)
    {
        var m = ComputeLightViewProj(focus, sunDirection, distance, resolution, near, far, lightDistance, snap, distanceY);
        // [three] System.Numerics' ortho maps depth to 0..1 (half of GL's window range): remap z to −1..1 like three
        if (glDepth)
            m *= new Matrix4x4(1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 2, 0, 0, 0, -1, 1);
        return m;
    }

    /// <summary>Restore the default framebuffer and its viewport.
    ///
    /// <para>The viewport is restored from <see cref="Gfx"/>'s FRAMEBUFFER size, not the window
    /// size. On a retina display those differ by the DPI scale, and restoring the window size
    /// renders the whole frame into one corner of the buffer.</para></summary>
    private readonly int[] _rhiScissor = new int[4];

    public void EndPass()
    {
        if (_gl.IsRhi)
        {
            _gl.Scissor(_rhiScissor[0], _rhiScissor[1], (uint)Math.Max(0, _rhiScissor[2]), (uint)Math.Max(0, _rhiScissor[3]));
            _gl.Disable(EnableCap.ScissorTest);
        }
        _gl.CullFace(TriangleFace.Back);
        // Restore whatever was bound before, not framebuffer 0. The scene pass may itself be
        // rendering into an off-screen target (the HDR buffer the post-process stack owns), and
        // hardcoding 0 here sent every frame after the shadow pass to the window instead.
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)_restoreFbo);
        _gl.Viewport(_restoreX, _restoreY, (uint)_restoreW, (uint)_restoreH);
        if (_restoreScissor)
            _gl.Enable(EnableCap.ScissorTest);
    }

    /// <summary>Bind the depth texture for sampling in the main pass. Leaves unit 0 active so the
    /// per-material diffuse binds land where the shaders expect them.</summary>
    public void BindForReading()
    {
        _gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture2);
        _gl.BindTexture(TextureTarget.Texture2D, DepthTexture);
        _gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0);
    }

    /// <summary>Texture units of the spot-light shadow maps in the lit/PBR shaders. [integration] Both slots are layers of one
    /// array on <see cref="SpotShadowMaps.TextureUnit"/> (= <c>SpotShadowUnit0</c>); unit 13 now holds the sun cascades.</summary>
    public const int SpotShadowUnit0 = SpotShadowMaps.TextureUnit, SpotShadowUnit1 = CascadedShadowMap.TextureUnit;

    /// <summary>Bind the depth texture on <paramref name="unit"/> (spot-light shadow slots); leaves unit 0 active.</summary>
    public void BindForReading(int unit)
    {
        _gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0 + unit);
        _gl.BindTexture(TextureTarget.Texture2D, DepthTexture);
        _gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0);
    }

    /// <summary>
    /// Orthographic light frustum centred on <paramref name="focus"/>, looking along the sun.
    ///
    /// <para>The centre is quantised to whole shadow-map texels. Without that snap, sub-texel
    /// camera motion reshuffles which texel each surface lands in and the shadow edges visibly
    /// crawl — the classic "shimmering shadows" artefact.</para>
    /// </summary>
    public static Matrix4x4 ComputeLightViewProj(Vector3 focus, Vector3 sunDirection, float distance, int resolution)
        => ComputeLightViewProj(focus, sunDirection, distance, resolution, null, null, null);

    /// <summary>Light view-projection with an optional explicit depth box: <paramref name="near"/>/<paramref name="far"/>
    /// measured from the light, which sits <paramref name="lightDistance"/> back from the (snapped) focus.
    /// Nulls reproduce <see cref="ComputeLightViewProj(Vector3, Vector3, float, int)"/> exactly.</summary>
    public static Matrix4x4 ComputeLightViewProj(Vector3 focus, Vector3 sunDirection, float distance, int resolution,
                                                 float? near, float? far, float? lightDistance)
        => ComputeLightViewProj(focus, sunDirection, distance, resolution, near, far, lightDistance, true);

    /// <summary>As above; <paramref name="snap"/> = false skips the texel snapping (three.js places the box exactly).</summary>
    public static Matrix4x4 ComputeLightViewProj(Vector3 focus, Vector3 sunDirection, float distance, int resolution,
                                                 float? near, float? far, float? lightDistance, bool snap)
        => ComputeLightViewProj(focus, sunDirection, distance, resolution, near, far, lightDistance, snap, null);

    /// <summary>As above; <paramref name="distanceY"/> = vertical half-extent (null = <paramref name="distance"/>).</summary>
    public static Matrix4x4 ComputeLightViewProj(Vector3 focus, Vector3 sunDirection, float distance, int resolution,
                                                 float? near, float? far, float? lightDistance, bool snap, float? distanceY)
    {
        var dir = sunDirection.LengthSquared() < 1e-8f ? new Vector3(0, -1, 0) : Vector3.Normalize(sunDirection);
        // A straight-down sun is parallel to the default up vector, which makes LookAt degenerate.
        var up = MathF.Abs(Vector3.Dot(dir, Vector3.UnitY)) > 0.99f ? Vector3.UnitZ : Vector3.UnitY;

        float extent = MathF.Max(distance, 1f);
        float texelsPerUnit = resolution / (extent * 2f);

        // Snap along the light's own basis, which is the space the texel grid lives in.
        var right = Vector3.Normalize(Vector3.Cross(up, dir));
        var trueUp = Vector3.Cross(dir, right);
        float sx = MathF.Floor(Vector3.Dot(focus, right) * texelsPerUnit) / texelsPerUnit;
        float sy = MathF.Floor(Vector3.Dot(focus, trueUp) * texelsPerUnit) / texelsPerUnit;
        float sz = Vector3.Dot(focus, dir);
        var snapped = snap ? right * sx + trueUp * sy + dir * sz : focus;

        var eye = snapped - dir * (lightDistance ?? extent * 2f);
        var view = Matrix4x4.CreateLookAt(eye, snapped, up);
        float extentY = distanceY is float dy ? MathF.Max(dy, 1e-3f) : extent;
        var proj = Matrix4x4.CreateOrthographic(extent * 2f, extentY * 2f, near ?? 0.05f, far ?? extent * 4f);
        return view * proj;
    }

    public void Dispose()
    {
        if (_fbo != 0)
            _gl.DeleteFramebuffer(_fbo);
        if (DepthTexture != 0)
            _gl.DeleteTexture(DepthTexture);
        _fbo = 0;
        DepthTexture = 0;
    }
}
