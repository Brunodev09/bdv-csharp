using System.Numerics;

namespace BdvEngine;

/// <summary>One light as the shader sees it. <see cref="Vec"/> is a unit "toward light" direction
/// for directional lights, or a world position for point lights. <see cref="Color"/> already has
/// intensity folded in.</summary>
public struct GpuLight
{
    public int Type;        // 0 = directional, 1 = point, 2 = spot
    public Vector3 Vec;     // directional: toward-light unit vector; point/spot: world position
    public Vector3 Color;   // colour × intensity
    public float Range;     // point/spot: falloff radius
    public float Decay;     // 0 = smooth window (legacy), 2 = physical inverse square
    public Vector3 Dir;     // spot: travel direction
    public Vector2 Cone;    // spot: cos(outer), cos(inner)
}

/// <summary>Per-frame render state shared by every 3D draw this frame — camera, ambient, and the
/// list of lights the scene contributed (Phase 6). Lights beyond <see cref="LightCount"/> in the
/// array are stale and must be ignored.</summary>
public readonly struct FrameParams
{
    public readonly Matrix4x4 Proj;
    public readonly Matrix4x4 View;
    public readonly Vector3 ViewPos;
    public readonly Vector3 Ambient;
    public readonly GpuLight[] Lights;
    public readonly int LightCount;

    /// <summary>Sun shadow state. Only light 0 (the environment sun) is shadowed — see
    /// <see cref="ShadowMap"/> for why point lights aren't.</summary>
    public readonly bool ShadowsOn;
    public readonly Matrix4x4 LightViewProj;
    public readonly float ShadowBias, ShadowTexel, ShadowSoftness, ShadowStrength;

    /// <summary>Sky + fog. Fog samples the sky gradient in the view direction, so distant geometry
    /// dissolves into the actual horizon rather than into a flat colour.</summary>
    public readonly SkySettings? Sky;
    public readonly FogSettings? Fog;
    public readonly Vector3 SunToward, SunTint;

    /// <summary>Hemisphere ambient: when set, ambient blends from this (normals facing down) to
    /// <see cref="Ambient"/> (normals facing up).</summary>
    public readonly Vector3? AmbientGround;
    public readonly AmbientCube? AmbientCube;
    /// <summary>Fake environment reflection (sky/ground gradient reflected by glossy and metal
    /// surfaces). Intensity 0 = off.</summary>
    public readonly Vector3 EnvSky, EnvGround;
    public readonly float EnvSpecular, EnvDielectric;
    /// <summary>True when rendering into the HDR post-process target: shaders output linear
    /// radiance and leave tonemapping/gamma to the post stack.</summary>
    public readonly bool HdrOut;
    /// <summary>Cel-shading bands for direct light (0 = off) and their edge softness.</summary>
    public readonly int ToonBands;
    public readonly float ToonSoft;

    // ── render-parity additions (all default to the original behaviour) ──
    /// <summary>World-space shadow lookup offset along the vertex normal (three <c>shadow.normalBias</c>).</summary>
    public float ShadowNormalBias
    {
        get; init;
    }
    /// <summary>Shadow filter: 0 = legacy 3x3, 1 = three.js r186 PCFShadowMap (<see cref="ShadowFilter"/>).</summary>
    public int ShadowFilter
    {
        get; init;
    }
    /// <summary>In-shader display output (three.js rendering to a canvas): when set, shaders tonemap
    /// (<see cref="OutTonemap"/> × <see cref="OutExposure"/>) and encode (exact sRGB or <see cref="OutGamma"/>)
    /// per fragment; <see cref="HdrOut"/> must be true so the colour is linear on entry.</summary>
    public bool OutTransform
    {
        get; init;
    }
    public TonemapMode OutTonemap
    {
        get; init;
    }
    public float OutExposure
    {
        get; init;
    }
    public bool OutSrgb
    {
        get; init;
    }
    public float OutGamma
    {
        get; init;
    }
    /// <summary>three.js alpha output: opaque and cutout surfaces write alpha 1.</summary>
    public bool ThreeAlpha
    {
        get; init;
    }
    /// <summary>Shadowed spot lights this frame (<see cref="LightComponent.CastShadows"/>): their light indices, shadow
    /// view-projections and parameters (null / count 0 = none; the shaders' spot branch then costs one uniform test).</summary>
    public SpotShadow[]? SpotShadows
    {
        get; init;
    }
    public int SpotShadowCount
    {
        get; init;
    }
    /// <summary>[shadows] Cascaded sun shadow of this frame (<see cref="ShadowSettings.Cascades"/> &gt; 0), else null.</summary>
    public CascadeFrame? Cascades
    {
        get; init;
    }
    /// <summary>[shadows] Shadowed point lights this frame (null / count 0 = none).</summary>
    public PointShadow[]? PointShadows
    {
        get; init;
    }
    public int PointShadowCount
    {
        get; init;
    }
    /// <summary>[shadows] x = depth bias (texels), y = normal bias (texels), z = 1 for PCSS, w = max softness (texels).</summary>
    public System.Numerics.Vector4 PointShadowParams
    {
        get; init;
    }
    public float PointShadowResolution
    {
        get; init;
    }

    // ── [materials] physical model, image-based light, fog modes ──
    /// <summary>The scene's image-based light (null = none bound this frame).</summary>
    public ImageBasedLighting? Ibl
    {
        get; init;
    }
    /// <summary>Hemisphere-ambient "up" axis for the physical models (zero = +Y).</summary>
    public Vector3 HemisphereUp
    {
        get; init;
    }
    /// <summary>Opaque-scene colour refracted by transmissive materials.</summary>
    public ISceneColorSource? SceneColor
    {
        get; init;
    }
    /// <summary><see cref="FogSettings.Mode"/>, its linear range and the camera forward axis (view-depth fog).</summary>
    public int FogMode
    {
        get; init;
    }
    public float FogNear
    {
        get; init;
    }
    public float FogFar
    {
        get; init;
    }
    public Vector3 FogForward
    {
        get; init;
    }

    public FrameParams(Matrix4x4 proj, Matrix4x4 view, Vector3 viewPos, Vector3 ambient,
                       GpuLight[] lights, int lightCount,
                       bool shadowsOn = false, Matrix4x4 lightViewProj = default,
                       float shadowBias = 0f, float shadowTexel = 0f,
                       float shadowSoftness = 1f, float shadowStrength = 0.75f,
                       SkySettings? sky = null, FogSettings? fog = null,
                       Vector3 sunToward = default, Vector3 sunTint = default,
                       Vector3? ambientGround = null, Vector3 envSky = default, Vector3 envGround = default,
                       float envSpecular = 0f, bool hdrOut = false, int toonBands = 0, float toonSoft = 0.04f, float envDielectric = 1f, AmbientCube? ambientCube = null)
    {
        ToonBands = toonBands;
        ToonSoft = toonSoft;
        Proj = proj;
        View = view;
        ViewPos = viewPos;
        Ambient = ambient;
        Lights = lights;
        LightCount = lightCount;
        ShadowsOn = shadowsOn;
        LightViewProj = lightViewProj;
        ShadowBias = shadowBias;
        ShadowTexel = shadowTexel;
        ShadowSoftness = shadowSoftness;
        ShadowStrength = shadowStrength;
        Sky = sky;
        Fog = fog;
        SunToward = sunToward;
        SunTint = sunTint;
        AmbientGround = ambientGround;
        EnvSky = envSky;
        EnvGround = envGround;
        EnvSpecular = envSpecular;
        EnvDielectric = envDielectric;
        AmbientCube = ambientCube;
        HdrOut = hdrOut;
    }
}

/// <summary>One shadowed spot light of a frame: <see cref="LightIndex"/> into <see cref="FrameParams.Lights"/>, the shadow
/// camera's view-projection (<see cref="ShadowMap.SpotLightViewProj"/>) and (bias, normal bias, radius in texels, strength).</summary>
public struct SpotShadow
{
    public int LightIndex;
    public Matrix4x4 ViewProj;
    public Vector4 Params;
    /// <summary>[integration] Texels per side of this slot's map (its corner of <see cref="SpotShadowMaps"/>).</summary>
    public float Resolution;
}

/// <summary>
/// A shader that renders lit/unlit/PBR meshes. The unified renderer picks one per material
/// (<see cref="Material.Shading"/>), binds it once per frame via <see cref="SetFrame"/>, then
/// calls <see cref="SetObject"/> per draw. Subclass to add new shader families.
/// </summary>
public abstract class MeshShader : Shader
{
    /// <summary>Max lights a single draw considers (the shaders' <c>MAX_LIGHTS</c>). Light 0 is the
    /// sun; when a scene has more point/spot lights than fit, the renderer keeps the ones that
    /// matter most to the camera (nearest relative to their range).</summary>
    public const int MaxLights = 32;

    private static readonly string[] _nType = Names("u_lightType"), _nVec = Names("u_lightVec"),
        _nColor = Names("u_lightColor"), _nRange = Names("u_lightRange"), _nDecay = Names("u_lightDecay"),
        _nDir = Names("u_lightDir"), _nCone = Names("u_lightCone");
    private static string[] Names(string b)
    {
        var a = new string[MaxLights];
        for (int i = 0; i < MaxLights; i++)
            a[i] = $"{b}[{i}]";
        return a;
    }

    protected MeshShader(string name) : base(name) => LenientUniforms = true;

    /// <summary>Bind the frame-wide uniforms this shader consumes (a shader only sets what it uses).</summary>
    public abstract void SetFrame(in FrameParams f);

    /// <summary>Bind per-object + per-material uniforms and any textures, then the caller draws.</summary>
    public abstract void SetObject(in Matrix4x4 model, in Matrix4x4 normalMatrix, Material material);

    /// <summary>This shader's twin for instanced batches (model / normal matrices per instance), or null
    /// when it has none — a material using it then draws one call per object. Override in a custom
    /// shader family to make its materials instance; <see cref="GlslMeshShader"/> provides one.</summary>
    public virtual InstancedMeshShader? InstancedVariant => null;

    /// <summary>This shader's twin for skinned meshes (joint palette per draw), or null — a
    /// <see cref="SkinnedMeshComponent"/> using it then falls back to the built-in skinned shader of the
    /// material's <see cref="Material.Shading"/>. <see cref="GlslMeshShader"/> provides one.</summary>
    public virtual SkinnedMeshShader? SkinnedVariant => null;

    /// <summary>Shadow-pass twin running this shader's own vertex stage (null = the built-in depth pass).</summary>
    internal virtual ShadowVariantShader? ShadowVariant(SurfaceVariant variant) => null;

    /// <summary>[batching] This program's merged-batch variant (<see cref="WorldEnvironment.AutoBatch"/>), or null when the
    /// program can't draw batches (engine-native shaders, programs reading gl_VertexID / per-object uniforms in the
    /// fragment stage, …). For an instanced program it draws InstancedMeshComponent instances.</summary>
    internal virtual BatchedMeshShader? BatchedVariant => null;

    /// <summary>Shared helper for lit families: bind the sun shadow map and its parameters.</summary>
    protected void SetShadow(in FrameParams f)
    {
        SetShadowExtras(this, f);   // [shadows]
        SetUniform("u_shadowOn", f.ShadowsOn ? 1 : 0);
        if (!f.ShadowsOn)
            return;
        SetUniform("u_lightViewProj", f.LightViewProj);
        SetUniform("u_shadowMap", ShadowMap.ShadowTextureUnit);
        SetUniform("u_shadowBias", f.ShadowBias);
        SetUniform("u_shadowTexel", f.ShadowTexel);
        SetUniform("u_shadowSoft", f.ShadowSoftness);
        SetUniform("u_shadowStrength", f.ShadowStrength);
        SetUniform("u_shadowNormalBias", f.ShadowNormalBias);
        SetUniform("u_shadowFilter", f.ShadowFilter);
    }

    // ── [shadows] cascaded sun + point-light shadow uniforms (SurfaceGlsl.ShadowsGlsl) ──
    private static readonly string[] _nCsmVP = Names4("u_shadowCsmVP"), _nCsmInfo = Names4("u_shadowCsmInfo"),
        _nPtA = Names8("u_shadowPointA"), _nPtB = Names8("u_shadowPointB"), _nPtC = Names8("u_shadowPointC");
    private static string[] Names4(string b) => new[] { $"{b}[0]", $"{b}[1]", $"{b}[2]", $"{b}[3]" };
    private static string[] Names8(string b)
    {
        var a = new string[8];
        for (int i = 0; i < 8; i++)
            a[i] = $"{b}[{i}]";
        return a;
    }

    /// <summary>[shadows] Bind the cascade array / point cube array units (always: GL rejects a draw whose array sampler is
    /// left on unit 0 next to the 2D diffuse sampler) and this frame's cascades and shadowed point lights. [integration] Only
    /// the variants whose frame has cascades / shadowed point lights declare them (the writes are no-ops elsewhere).</summary>
    internal static void SetShadowExtras(Shader s, in FrameParams f)
    {
        s.SetUniform("u_shadowCascades", CascadedShadowMap.TextureUnit);
        s.SetUniform("u_shadowPointMap", PointShadowMaps.TextureUnit);
        var c = f.ShadowsOn ? f.Cascades : null;
        int nc = c?.Count ?? 0;
        s.SetUniform("u_shadowCsmCount", nc);
        if (nc > 0)
        {
            for (int i = 0; i < nc; i++)
            {
                s.SetUniform(_nCsmVP[i], c!.ViewProj[i]);
                s.SetUniform(_nCsmInfo[i], c.Info[i]);
            }
            s.SetUniform("u_shadowCsmParams", c!.Params);
            s.SetUniform("u_shadowCsmFade", c.Fade);
            s.SetUniform("u_shadowCsmViewDir", c.ViewDir);
            s.SetUniform("u_shadowCsmRes", c.Resolution);
        }
        int np = f.PointShadows == null ? 0 : Math.Min(f.PointShadowCount, PointShadowMaps.MaxLights);
        s.SetUniform("u_shadowPointCount", np);
        if (np == 0)
            return;
        for (int k = 0; k < np; k++)
        {
            ref var p = ref f.PointShadows![k];
            s.SetUniform(_nPtA[k], new Vector4(p.Position, p.LightIndex));
            s.SetUniform(_nPtB[k], new Vector4(p.Near, p.Far, p.Radius, p.Strength));
            s.SetUniform(_nPtC[k], new Vector4(p.SourceRadius, p.Slot, 0, 0));
        }
        s.SetUniform("u_shadowPointParams", f.PointShadowParams);
        s.SetUniform("u_shadowPointRes", f.PointShadowResolution);
    }

    private static readonly string[] _nSpotLight = { "u_shadowSpotLight0", "u_shadowSpotLight1" },
        _nSpotVP = { "u_shadowSpotVP0", "u_shadowSpotVP1" }, _nSpotP = { "u_shadowSpotP0", "u_shadowSpotP1" };

    /// <summary>Shared helper for lit families: the shadowed spot lights (<see cref="LightComponent.CastShadows"/>). Always
    /// sets the count (programs are shared and keep their last values). [integration] Both slots are layers of one array
    /// (<see cref="SpotShadowMaps"/>); only the variants with shadowed spots declare these uniforms.</summary>
    protected void SetSpotShadows(in FrameParams f)
    {
        int n = f.SpotShadows == null ? 0 : Math.Min(f.SpotShadowCount, LightComponent.MaxSpotShadows);
        SetUniform("u_shadowSpotCount", n);
        if (n == 0)
            return;
        SetUniform("u_shadowSpots", SpotShadowMaps.TextureUnit);
        var res = Vector2.Zero;
        for (int k = 0; k < n; k++)
        {
            var s = f.SpotShadows![k];
            SetUniform(_nSpotLight[k], s.LightIndex);
            SetUniform(_nSpotVP[k], s.ViewProj);
            SetUniform(_nSpotP[k], s.Params);
            if (k == 0)
                res.X = s.Resolution;
            else
                res.Y = s.Resolution;
        }
        SetUniform("u_shadowSpotRes", res);
    }

    /// <summary>Shared helper for lit families: bind the sky gradient and fog parameters. The sky
    /// uniforms are bound even when the gradient is disabled, because fog can still fall back to a
    /// flat colour and the shader reads the same names either way.</summary>
    protected void SetSkyFog(in FrameParams f)
    {
        bool fogOn = f.Fog is { Enabled: true };
        SetUniform("u_fogOn", fogOn ? 1 : 0);
        if (!fogOn)
            return;

        var fog = f.Fog!;
        SetUniform("u_fogDensity", fog.Density);
        SetUniform("u_fogMode", f.FogMode);   // [materials]
        if (f.FogMode != 0)
        {
            SetUniform("u_fogFwd", f.FogForward);
            SetUniform("u_fogRange", new Vector2(f.FogNear, f.FogFar));
        }

        // Fog matches the sky only when there IS a sky; otherwise it would blend toward a gradient
        // nobody can see, and distant geometry would fade to the wrong colour.
        bool useSky = fog.UseSkyColor && f.Sky is { Enabled: true };
        SetUniform("u_fogUseSky", useSky ? 1 : 0);
        SetUniform("u_fogColor", fog.Color);

        var sky = f.Sky ?? new SkySettings();
        SetUniform("u_skyHorizon", sky.Horizon);
        SetUniform("u_skyZenith", sky.Zenith);
        SetUniform("u_skyGround", sky.Ground);
        SetUniform("u_sunDir", f.SunToward);
        SetUniform("u_sunTint", f.SunTint);
        SetUniform("u_sunGlow", sky.SunGlow);
    }

    /// <summary>Shared helper for lit families: bind ambient, view position and the light array.</summary>
    protected void SetLights(in FrameParams f)
    {
        SetUniform("u_ambientColor", f.Ambient);
        SetUniform("u_hemiAmbient", f.AmbientGround.HasValue ? 1 : 0);
        SetUniform("u_ambientGround", f.AmbientGround ?? f.Ambient);
        var cube = f.AmbientCube;
        SetUniform("u_hasAmbCube", cube != null ? 1 : 0);
        if (cube != null)
        {
            SetUniform("u_ambPX", cube.PosX);
            SetUniform("u_ambNX", cube.NegX);
            SetUniform("u_ambPY", cube.PosY);
            SetUniform("u_ambNY", cube.NegY);
            SetUniform("u_ambPZ", cube.PosZ);
            SetUniform("u_ambNZ", cube.NegZ);
        }
        SetUniform("u_envSky", f.EnvSky);
        SetUniform("u_envGround", f.EnvGround);
        SetUniform("u_envSpecular", f.EnvSpecular);
        SetUniform("u_envDielectric", f.EnvDielectric);
        SetUniform("u_viewPos", f.ViewPos);
        // Orthographic projection (M44 = 1): every fragment sees the camera along the same direction, as in three.js.
        bool ortho = MathF.Abs(f.Proj.M44 - 1f) < 1e-4f && MathF.Abs(f.Proj.M34) < 1e-4f;
        SetUniform("u_orthoViewDir", ortho ? Vector3.Normalize(new Vector3(f.View.M13, f.View.M23, f.View.M33)) : Vector3.Zero);
        SetUniform("u_toonBands", (float)f.ToonBands);
        SetUniform("u_toonSoft", f.ToonSoft);
        SetUniform("u_lightCount", f.LightCount);
        SetUniform("u_lightRangeCut", (MeshRenderer.LightRangeCutAB ?? MeshRenderer.LightRangeCut) ? 1 : 0);   // [malleus-perf2]
        for (int i = 0; i < f.LightCount; i++)
        {
            var l = f.Lights[i];
            SetUniform(_nType[i], l.Type);
            SetUniform(_nVec[i], l.Vec);
            SetUniform(_nColor[i], l.Color);
            SetUniform(_nRange[i], l.Range);
            SetUniform(_nDecay[i], l.Decay);
            if (l.Type == 1)
                SetUniform(_nDir[i], l.Dir);   // [materials] (source radius, see SourceRadius)
            if (l.Type == 2)
            {
                SetUniform(_nDir[i], l.Dir);
                SetUniform(_nCone[i], l.Cone);
            }
        }
    }

    /// <summary>Frame-wide uniforms shared by every built-in lit family (lights, shadow, sky/fog,
    /// output mode).</summary>
    protected void SetSurfaceFrame(in FrameParams f)
    {
        SetLights(f);
        SetShadow(f);
        SetSpotShadows(f);
        SetSkyFog(f);
        SetUniform("u_hdrOut", f.HdrOut ? 1 : 0);
        SetOutput(f);
    }

    /// <summary>Frame-wide output uniforms (in-shader tonemap + encode, three.js alpha). Unlit families call
    /// this next to <c>u_hdrOut</c>; lit ones get it from <see cref="SetSurfaceFrame"/>.</summary>
    protected internal void SetOutput(in FrameParams f)
    {
        SetUniform("u_outMode", f.OutTransform ? 1 : 0);
        SetUniform("u_threeAlpha", f.ThreeAlpha ? 1 : 0);
        SetUniform("u_sceneInfo", SceneTextures.Info);            // [pipeline] SceneTextures: grab uv scale + valid flag
        SetUniform("u_sceneDepthProj", SceneTextures.DepthProj);  // [pipeline] depth → view distance
        VolumetricFog.Apply(this);                                 // [wyrdmark-post] froxel fog frame state (BDV_VOLFOG programs)
        BouncedLight.Apply(this);
        SurfaceDetail.Apply(this);                                 // [upscale]
        if (!f.OutTransform)
            return;
        SetUniform("u_outTonemap", (int)f.OutTonemap);
        SetUniform("u_outExposure", f.OutExposure);
        SetUniform("u_outSrgb", f.OutSrgb ? 1 : 0);
        SetUniform("u_outGamma", f.OutGamma);
    }
}

/// <summary>[batching] A program that draws an automatic batch (<see cref="WorldEnvironment.AutoBatch"/>): many objects (or
/// InstancedMeshComponent instances) of one material merged into one vertex buffer, each vertex tagged with its item index
/// (vertex location <see cref="ItemLocation"/>); per-item matrices come from a buffer texture on unit <see cref="ItemUnit"/>.
/// The vertex stage computes exactly what the program's one-by-one variant computes with the same per-item values, so a
/// batch draws the same pixels as the objects drawn one by one in the same order.</summary>
internal abstract class BatchedMeshShader : MeshShader, IBatchProgram
{
    /// <summary>Texture unit of the per-item buffer texture (RGBA32F).</summary>
    internal const int ItemUnit = 15;
    /// <summary>Vertex location of the per-vertex item index (a float).</summary>
    internal const int ItemLocation = 14;
    protected BatchedMeshShader(string name) : base(name) { }
    /// <summary>Floats (a multiple of 4) per item in the item buffer.</summary>
    public abstract int ItemFloats
    {
        get;
    }
    /// <summary>True: items are instances of InstancedMeshComponents (instance matrix + colour); false: whole objects
    /// (model, model-view and normal matrices).</summary>
    public abstract bool Instanced
    {
        get;
    }
    /// <summary>Instanced items also carry a <c>batchId</c> (three.js BatchedMesh): item floats 16 = id, 20–23 = RGBA colour.</summary>
    public virtual bool BatchIds => false;
    /// <summary>True when, drawn with <paramref name="material"/>, the fragment stage's result depends on no screen-space
    /// derivatives: consecutive members may merge into one draw call. False: one sub-draw per member (a multi-draw — exactly
    /// the one-by-one draw boundaries; Apple GPUs may pack fragments of different triangles of one draw call into one 2×2
    /// quad, which changes derivatives along shared edges).</summary>
    public virtual bool MergeSafeFor(Material material) => false;
    public abstract void SetMaterial(Material material);
    public override void SetObject(in Matrix4x4 model, in Matrix4x4 normalMatrix, Material material) => SetMaterial(material);
    /// <summary>One object's item data (<see cref="ItemFloats"/> floats), exactly the values the one-by-one variant binds
    /// for it as uniforms (<paramref name="tag"/>: the component's <c>Tag</c>).</summary>
    public abstract void WriteObject(Span<float> dst, in Matrix4x4 world, in Matrix4x4 view, object? tag);
    /// <summary>The render (MeshRenderer.RenderRoot call) whose frame uniforms are bound.</summary>
    internal int FrameStamp = -1;
    /// <summary>The custom per-vertex attributes the program reads (<see cref="IBatchProgram"/>).</summary>
    public AttributeLayout? Attributes => AttributeLayout;
}
