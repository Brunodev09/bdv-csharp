using System.Numerics;
using Silk.NET.OpenGL;

namespace BdvEngine;

/// <summary>
/// The 3D dispatch: walks the scene collecting mesh draws AND lights, then groups the draws by
/// shader family (<see cref="Material.Shading"/> → Unlit / Lit / PBR-lite, or a material's custom
/// <see cref="MeshShader"/>), binds each shader once per frame (with the collected lights), and
/// draws — setting cull state per material. Lighting is the scene's lights: <c>Environment.Sun</c>
/// as light 0, plus every <see cref="LightComponent"/> in the graph (Phase 6), up to
/// <see cref="MeshShader.MaxLights"/>.
/// </summary>
internal sealed partial class MeshRenderer : IDisposable
{
    private readonly GfxContext _gl = Gfx.Ctx;
    // [integration] the built-in surface programs (Unlit / Lit / Pbr × static / instanced / skinned) are per frame variant and
    // shared by every renderer: SurfacePrograms. _fk is this render's variant (SurfaceFrame), fixed once its shadow / probe
    // configuration is known (before anything draws).
    private int _fk;
    /// <summary>[integration] This render's frame variant (<see cref="SurfaceFrame"/>).</summary>
    internal int FrameKey => _fk;
    private readonly DepthShader _depth = new();
    private readonly SkinnedDepthShader _skinnedDepth = new();
    private readonly InstancedDepthShader _instDepth = new();
    // [malleus-perf2] the depth programs of casters that never cut (no discard in their fragment stage)
    private readonly DepthShader _depthSolid = new(true);
    private readonly SkinnedDepthShader _skinnedDepthSolid = new(true);
    private readonly InstancedDepthShader _instDepthSolid = new(true);
    private bool SolidDepth(Material mat) => (SolidDepthAB ?? SolidDepthEnv) && mat.EffectiveCutoff <= 0f;
    private DepthShader DepthFor(Material mat) => SolidDepth(mat) ? _depthSolid : _depth;
    private SkinnedDepthShader SkinnedDepthFor(Material mat) => SolidDepth(mat) ? _skinnedDepthSolid : _skinnedDepth;
    private InstancedDepthShader InstDepthFor(Material mat) => SolidDepth(mat) ? _instDepthSolid : _instDepth;
    private SkyShader _sky = new();   // [wyrdmark-post] (not readonly: rebuilt with the volumetric fog)
    private ShadowMap? _shadowMap;
    // Spot-light shadows (LightComponent.CastShadows): the shadowed spots selected this frame, their maps (one array) and parameters.
    private SpotShadowMaps? _spotMaps;
    private readonly (LightComponent lc, Matrix4x4 world, int index)[] _spotLights = new (LightComponent, Matrix4x4, int)[LightComponent.MaxSpotShadows];
    private readonly SpotShadow[] _spotInfo = new SpotShadow[LightComponent.MaxSpotShadows];
    private int _spotCount;
    private readonly List<(Matrix4x4 world, Mesh mesh, Material mat)> _gsCasters = new();

    /// <summary>Below this many copies of one (mesh, material), a plain loop beats filling and
    /// uploading an instance buffer. Above it, one draw call replaces N.</summary>
    private const int InstanceThreshold = 4;

    private uint _instanceVbo;
    private float[] _instanceData = new float[Mesh.FloatsPerInstance * 256];
    private readonly Dictionary<(Mesh, Material), List<Matrix4x4>> _batches = new();
    private readonly List<(Mesh mesh, Material mat, List<Matrix4x4> xforms)> _instanced = new();
    private readonly List<(Matrix4x4 world, Mesh mesh, Material mat)> _single = new();
    // [attributes] explicit instancing lane (InstancedMeshComponent): one draw per component, per-instance colour/attributes
    private readonly List<(Matrix4x4 world, InstancedMeshComponent imc)> _instComps = new();

    // Per-pass visible subsets of _queue / _skinned.
    private readonly List<(Matrix4x4 world, Mesh mesh, Material mat)> _visible = new();
    private readonly List<TransparentDraw> _transparent = new();
    private readonly List<(Matrix4x4 world, SkinnedMeshComponent smc)> _visibleSkinned = new();
    private readonly List<(Matrix4x4 world, Mesh mesh, Material mat)> _casters = new();
    private readonly BillboardShader _billboard = new();
    private readonly ParticleRenderer _particles = new();
    private readonly Mesh _quad = UnitQuad();

    private readonly List<(Matrix4x4 world, Mesh mesh, Material mat)> _queue = new();
    // Skinned draws are a separate lane: each needs its own joint palette bound, so they can't be
    // batched by shader the way static draws are.
    private readonly List<(Matrix4x4 world, SkinnedMeshComponent smc)> _skinned = new();
    private int _frame;
    private readonly Dictionary<MeshShader, List<(Matrix4x4 world, Mesh mesh, Material mat)>> _groups = new();
    private readonly List<MeshShader> _deadGroups = new();
    private readonly List<(Vector3 anchor, BillboardComponent bb)> _billboards = new();
    private readonly List<(ParticleSystem3D ps, float depth)> _particleSystems = new();
    private readonly List<ParticleSystem3D> _particleDraw = new();
    private readonly GpuLight[] _lights = new GpuLight[MeshShader.MaxLights];
    private int _lightCount;
    // Every light found in the scene walk; the renderer keeps the most relevant MaxLights-1.
    private readonly List<(LightComponent lc, Matrix4x4 world, float score)> _lightCandidates = new();
    private readonly List<(Matrix4x4 world, Mesh mesh, Material mat)> _overlayQueue = new();
    private readonly List<(Matrix4x4 world, SkinnedMeshComponent smc)> _overlaySkinned = new();
    private readonly List<(Matrix4x4 world, Mesh mesh, Material mat, float depth)> _overlayTransparent = new();
    private bool _collectingOverlay;

    // ── render-parity state (see WorldEnvironment.Transparency, Material.Side, per-object shadow flags) ──
    /// <summary>One entry of the sorted transparent pass: a static draw, or a skinned one (<see cref="Skin"/> set).</summary>
    private struct TransparentDraw
    {
        public Matrix4x4 World; public Mesh Mesh; public Material Mat; public float Depth;
        public SkinnedMeshComponent? Skin;
        /// <summary>A transparent <see cref="InstancedMeshComponent"/> (one sorted entry, drawn instanced). [attributes]</summary>
        public InstancedMeshComponent? Instances;
        /// <summary>Per-object receive-shadow override: -1 = the material's, 0 = off, 1 = on.</summary>
        public sbyte Recv;
        // [three] render-list keys (TransparencySettings.ThreeOrder): material id, variant (instanced 2 + skinned 1),
        // NDC z of the bounds centre, object id, push order
        public int MatId, Variant, ObjId, Seq;
        public float Z;
        public object? Tag;
        /// <summary>[batching] The component behind the draw (MeshComponent / InstancedMeshComponent) and its automatic batch.</summary>
        public object? Src;
        public Batch? AB;
        /// <summary>[materials] A blended point cloud / line / sprite (sorted with the meshes).</summary>
        public PrimitiveComponent? Prim;
    }
    /// <summary>Static draws whose component overrides the material's cast / receive flags.</summary>
    private readonly List<(Matrix4x4 world, Mesh mesh, Material mat, bool cast, bool recv)> _queueFlags = new();
    /// <summary>[malleus-perf2] The component behind each <see cref="_queueFlags"/> entry (null: a merged group).</summary>
    private readonly List<MeshComponent?> _queueFlagComps = new();
    /// <summary>Visible opaque draws whose component overrides the material's receive-shadow flag.</summary>
    private readonly List<(Matrix4x4 world, Mesh mesh, Material mat, bool recv)> _recvOverride = new();
    private bool _threeAlpha, _cullFront, _shadowCullBack;

    /// <summary>Set by <see cref="Snapshot"/> for one render: in-shader display output (tonemap + encode)
    /// and/or three.js alpha regardless of the environment's settings.</summary>
    internal bool OutTransform, ForceThreeAlpha;
    internal TonemapMode OutTonemap;
    internal float OutExposure = 1f, OutGamma = 2.2f;
    internal bool OutSrgb = true;

    private static Mesh UnitQuad()
    {
        // pos(3) + normal(3, unused) + uv(2), centred, v flipped so textures are upright.
        var v = new float[]
        {
            -0.5f, -0.5f, 0f,  0f, 0f, 1f,  0f, 1f,
             0.5f, -0.5f, 0f,  0f, 0f, 1f,  1f, 1f,
             0.5f,  0.5f, 0f,  0f, 0f, 1f,  1f, 0f,
            -0.5f,  0.5f, 0f,  0f, 0f, 1f,  0f, 0f,
        };
        return new Mesh(v, new ushort[] { 0, 1, 2, 0, 2, 3 });
    }

    private MeshShader ShaderFor(Material m)
    {
        if (_cutPrePass == 1)
            return SurfaceHookPrograms.Routes(m) ? SurfaceHookPrograms.For(m).DepthPrepass(m.Shading, SurfaceVariant.Static) : SurfacePrograms.PrepassStatic();
        return m.CustomShader as MeshShader
            ?? (SurfaceHookPrograms.Routes(m) ? SurfaceHookPrograms.For(m).Static(m.Shading, Fk(m)) : null)   // [materials] hooks, physical, defines, globals · [malleus-perf2]
            ?? SurfacePrograms.Static(m.Shading, Fk(m));   // [integration] this frame's variant
    }

    /// <summary>Skinned lane: a custom shader's skinned variant, a hook's skinned program, or the built-in
    /// family (Unlit hookless materials keep rendering with Lit, as they always have).</summary>
    private SkinnedMeshShader SkinnedShaderFor(Material m)
    {
        if (_cutPrePass == 1)
            return SurfaceHookPrograms.Routes(m) ? (SkinnedMeshShader)SurfaceHookPrograms.For(m).DepthPrepass(m.Shading, SurfaceVariant.Skinned) : SurfacePrograms.PrepassSkinned();
        if (m.CustomShader is MeshShader cs)
            return cs.SkinnedVariant ?? SurfacePrograms.Skinned(m.Shading, Fk(m));   // [malleus-perf2]
        if (SurfaceHookPrograms.Routes(m))
            return SurfaceHookPrograms.For(m).Skinned(m.Shading, Fk(m));   // [materials]
        return SurfacePrograms.Skinned(m.Shading, Fk(m));
    }

    /// <summary>[integration] Whether <paramref name="m"/> has an instanced program — without building one: the scene walk
    /// asks before this render's frame variant is known. Engine programs always have one; a custom shader its variant.</summary>
    private static bool HasInstancedProgram(Material m) => m.CustomShader == null || (m.CustomShader as MeshShader)?.InstancedVariant != null;

    /// <summary>[integration] The automatic-batch program of a material (only custom shaders have one: the engine's surface
    /// programs never batch), without building a frame-variant program.</summary>
    private static BatchedMeshShader? BatchedProgramFor(Material m, bool instances)
    {
        if (m.CustomShader == null)
            return null;
        if (!instances)
            return (m.CustomShader as MeshShader)?.BatchedVariant;
        return ((m.CustomShader as IExplicitInstancing)?.ExplicitInstancedVariant ?? (m.CustomShader as MeshShader)?.InstancedVariant)?.BatchedVariant;
    }

    /// <summary>The shadow-pass program running a material's own vertex code (hook or custom vertex
    /// stage), or null for the built-in depth shaders.</summary>
    private static ShadowVariantShader? ShadowShaderFor(Material m, SurfaceVariant v)
    {
        if (!m.ShadowUsesShader)
            return null;
        if (m.CustomShader is MeshShader cs)
            return cs.ShadowVariant(v);
        if (SurfaceHookPrograms.Routes(m))
            return SurfaceHookPrograms.For(m).Shadow(m.Shading, v, m.EffectiveCutoff > 0f);   // [materials]
        return null;
    }

    /// <summary>[three] Projection used instead of <c>cam.ProjectionMatrix</c> (a three.js camera's own matrix: GL clip
    /// space, so depth values and gl_FragCoord.z match WebGL). Null = the camera's.</summary>
    internal Matrix4x4? ProjectionOverride;

    private Matrix4x4 Projection(Camera cam, int vw, int vh) => ProjectionOverride ?? cam.ProjectionMatrix(vw, vh);
    /// <summary>[three] View matrix used instead of <c>cam.ViewMatrix</c> (a three.js camera's <c>matrixWorldInverse</c>, so
    /// depth and coplanar ties come out like WebGL). Null = the camera's.</summary>
    internal Matrix4x4? ViewOverride;
    private Matrix4x4 View(Camera cam) => ViewOverride ?? cam.ViewMatrix;

    public void Render(Scene scene, Camera cam, WorldEnvironment env, int vw, int vh) => RenderRoot(scene.Root, scene.Overlay, cam, env, vw, vh);

    /// <summary>[three] Render one subtree (and an optional camera-space overlay subtree) into the bound framebuffer — the
    /// engine side of three.js <c>renderer.render(scene, camera)</c> into a render target.</summary>
    internal void RenderRoot(SimObject root, SimObject? overlay, Camera cam, WorldEnvironment env, int vw, int vh)
    {
        _frame++;
        StatMark(null);
        BeginBatching(env, root);   // [batching]
        StaticMergeBegin(env);   // [malleus-perf2] (after BeginBatching: never with the three.js-order batches)
        _threeAlpha = env.Transparency.ThreeAlpha || ForceThreeAlpha;
        _threeOrderActive = false;
        _mirrorAware = env.FlipMirrored;
        // Cull state is tracked so Back-side materials can flip it; start from the engine default.
        _gl.CullFace(TriangleFace.Back);
        _cullFront = false;
        // [malleus-glue2] the per-material raw state (colour mask, depth func, polygon offset, alpha to coverage, blend
        // equation) is tracked per renderer: never inherit what ANOTHER renderer left. A view pass (view model, FX layer,
        // reflections) runs its own MeshRenderer right after the world's, and the world's last lane may end on a raw-state
        // material — the skinned lane does not restore it — e.g. a colour-masked shadow proxy body: every opaque view-model
        // draw then wrote depth and no colour (MALLEUS REQUESTS #40/#70). Start from the engine defaults, whatever came before.
        ForceResetRawState();
        // Programs of edited hooks are disposed; don't let their (empty) groups pile up.
        if ((_frame & 1023) == 0)
        {
            _deadGroups.Clear();
            foreach (var (sh, list) in _groups)
                if (list.Count == 0)
                    _deadGroups.Add(sh);
            foreach (var sh in _deadGroups)
                _groups.Remove(sh);
        }
        _queue.Clear();
        _queueComps.Clear();
        _queueFlags.Clear();
        _queueFlagComps.Clear();   // [malleus-perf2]
        _recvOverride.Clear();
        _skinned.Clear();
        BeginMotion();   // [upscale]
        _visible.Clear();
        _visibleSkinned.Clear();
        _transparent.Clear();
        _casters.Clear();
        _billboards.Clear();
        _particleSystems.Clear();
        _prims.Clear();
        _primVw = Math.Max(1, vw);
        _primVh = Math.Max(1, vh);   // [materials]

        // Light 0 is always the environment sun (keeps day/night etc. working).
        _lightCount = 0;
        _spotCount = 0;
        _pointCount = 0;
        _pointBudget = Math.Clamp(env.Shadows.Point.MaxLights, 0, PointShadowMaps.MaxLights);   // [shadows]
        _lights[_lightCount++] = new GpuLight
        {
            Type = 0,
            Vec = Vector3.Normalize(-env.Sun.Direction),   // "toward light"
            Color = env.Sun.Color,
        };

        // One scene walk, then a frustum filter PER PASS. What the sun sees and what the camera
        // sees are different sets: an object behind the camera still casts a shadow into view, so
        // culling the shadow pass with the camera's frustum would delete shadows that belong.
        _cullingEnabled = env.Culling;
        _lightCandidates.Clear();
        _collectingOverlay = false;
        _instComps.Clear();   // [attributes]
        _pools.Clear();   // [wyrdmark-gpuinst]
        _layerMask = LayerMaskOverride ?? cam.LayerMask;   // [pipeline]
        if (RenderCensus.On)
            CensusBegin();   // [malleus-perf2] BDV_CENSUS (diagnostics)
        GpuOverridesCurrent = GpuSceneOverridesEnv ?? env.GpuSceneShadowOverrides;
        _gsOverrides = GpuOverridesAB ?? GpuOverridesCurrent;   // [malleus-perf2]
        _laneT = Graphics.GpuPassTimes.Lanes && SharedFrame == null && RecordStamp != 0;   // [malleus-perf2] BDV_GPUTIME=3
        _passLab = Rhi.RhiGl.PassLabels && SharedFrame == null && RecordStamp != 0 && Gfx.Rhi != null;   // [malleus-perf2] BDV_GPU_PASSES
        if (_passLab)
            Gfx.Rhi!.SetPassLabel("world: shadow prep + GPU-scene cull");
        if (!NoGpuScene)
            GpuSceneBeginCollect(env);   // [wave 3 perf]
        else
        {
            _gsActive = false;
            _gsCount = 0;
            _gsCollect = false;
        }   // [pipeline] view passes: CPU lanes only
        Collect(root, cam.Position);
        StaticMergeResolve();   // [malleus-perf2] merged groups / held-back members into the lanes
        StatMark("mr.collect");
        if (SharedFrame is { } shared)
            ImportFrame(shared);   // [pipeline] the world pass's lights + shadow maps
        else
            SelectLights(cam.Position);
        foreach (var (w, c) in _instComps)
            c.Prepare(_gl, w);   // [attributes] uploads + world bounds before any pass
        PrepareSkinPalettes();   // [materials] one joint buffer for every skinned draw of the frame

        var camFrustum = new Frustum(View(cam) * Projection(cam, vw, vh));
        // [wave 3 perf] WebGPU: plain opaque objects draw from the GPU scene (persistent data, GPU culling, indirect draws)
        var shadowCfg = env.Shadows;
        bool shadows = shadowCfg.Enabled && (_queue.Count > 0 || _skinned.Count > 0 || _queueFlags.Count > 0 || _instComps.Count > 0 || _gsCount > 0 || _pools.Count > 0);   // [wyrdmark-gpuinst]
        if (SharedFrame != null)
            shadows = _sharedShadowsOn;   // [pipeline] the world pass's maps (ImportFrame: box or cascades, points)
        else
        {
            _csmCount = 0;   // [shadows]
            if (shadows && shadowCfg.Cascades > 0)
                PrepareCascades(cam, env, vw, vh);   // [shadows] cascaded sun: the array, not the box
            else if (shadows)
            {
                _shadowMap ??= new ShadowMap(shadowCfg.Resolution);
                _shadowMap.Resize(shadowCfg.Resolution);
            }
        }
        // [integration] this render's frame variant: which shadow maps / probe every surface program of it declares and samples
        _fk = SurfaceFrame.Make(shadows ? (_csmCount > 0 ? SurfaceFrame.SunCascades : SurfaceFrame.SunBox) : SurfaceFrame.SunNone,
                                _spotCount, _pointCount > 0, env.Ibl.Probe is { IsReady: true })   // [malleus-kernel] IBL under the frame pipeline too (ForceHdr is its HDR output; probe captures null Ibl.Probe themselves)
            + (shadows && _csmCount > 0 && shadowCfg.Filter == ShadowFilter.Three && shadowCfg.CascadeTaps == 5 ? SurfaceFrame.Csm5Bit : 0)   // [wyrdmark-perf-render] three's 5-tap PCF
            + (shadows && _csmCount > 0 && shadowCfg.Filter == ShadowFilter.Pcss ? SurfaceFrame.PcssBit : 0);   // [perf] strip dead PCSS when unused
        GpuScenePrepare(cam, env, vw, vh, camFrustum, shadows);
        GpuInstPrepare(cam, env, camFrustum, shadows);   // [wyrdmark-gpuinst] (cull for every view before the shadow passes)
        _visible.Clear();
        _transparent.Clear();
        _orderedOpaque.Clear();
        bool sortOpaque = env.Transparency.SortOpaque;
        _transmissive = 0;
        _transMips = false;
        _grabW = vw;
        _grabH = vh;   // [materials]
        for (int qi = 0; qi < _queue.Count; qi++)
        {
            var r = _queue[qi];
            if (!InView(camFrustum, r.mesh, r.world))
                continue;
            if (r.mat.IsTransparent || CountTransmissive(r.mat))   // [materials] transmissive: after the scene capture
            {
                // Sort key is distance from the camera to the object's centre. Per-object rather
                // than per-triangle: a proper solution would sort triangles, but that costs a
                // rebuild every frame and per-object is right for the cases this engine has
                // (water planes, glass panes, foliage cards).
                float d = Vector3.DistanceSquared(cam.Position, r.world.Translation);
                _transparent.Add(new TransparentDraw { World = r.world, Mesh = r.mesh, Mat = r.mat, Depth = d, Recv = -1 });
            }
            else if (sortOpaque && r.mat.RenderOrder != 0)
                _orderedOpaque.Add(r);   // [three] TransparencySettings.SortOpaque
            else
                _visible.Add(r);
        }
        // Components overriding the material's shadow flags (MeshComponent.CastShadows / ReceiveShadows).
        foreach (var r in _queueFlags)
        {
            if (!InView(camFrustum, r.mesh, r.world))
                continue;
            bool overrides = r.recv != r.mat.ReceiveShadows;
            if (r.mat.IsTransparent || CountTransmissive(r.mat))   // [materials]
                _transparent.Add(new TransparentDraw
                {
                    World = r.world,
                    Mesh = r.mesh,
                    Mat = r.mat,
                    Recv = (sbyte)(overrides ? (r.recv ? 1 : 0) : -1),
                    Depth = Vector3.DistanceSquared(cam.Position, r.world.Translation)
                });
            else if (overrides)
                _recvOverride.Add(r.recv ? (r.world, r.mesh, r.mat, true) : (r.world, r.mesh, r.mat, false));
            else
                _visible.Add((r.world, r.mesh, r.mat));
        }

        _visibleSkinned.Clear();
        bool sortSkinned = env.Transparency.SortSkinned;
        foreach (var s in _skinned)
        {
            if (!InView(camFrustum, s.smc.Mesh, s.world, pad: 0.5f))
                continue;
            // Opt-in: translucent skinned meshes (ghosts) sort with the static transparent pass instead of
            // drawing right after the opaque skinned ones, so a ghost over water composites in depth order.
            if ((sortSkinned && s.smc.Material.IsTransparent) || CountTransmissive(s.smc.Material))   // [integration] a refracting skinned mesh draws after the capture
                _transparent.Add(new TransparentDraw
                {
                    World = s.world,
                    Mesh = s.smc.Mesh,
                    Mat = s.smc.Material,
                    Skin = s.smc,
                    Recv = (sbyte)(s.smc.ReceiveShadows is bool sr ? (sr ? 1 : 0) : -1),
                    Depth = Vector3.DistanceSquared(cam.Position, s.world.Translation)
                });
            else
                _visibleSkinned.Add(s);
        }

        bool threeOrder = env.Transparency.ThreeOrder;
        StatMark("mr.lists");
        if (threeOrder)
            BuildThreeLists(camFrustum, cam, vw, vh);
        StatMark("mr.threelists");

        // ── shadow pass: render depth from the sun before anything shades ──
        if (SharedFrame == null)   // [pipeline] a view pass reuses the world pass's maps
        {
            BeforeShadows?.Invoke();   // [wyrdmark-perf-render] (the early froxel fog)
            ShadowTimingBegin(shadows || _spotCount > 0 || _pointCount > 0);   // [shadows] ShadowStats
            Engine.AllocProbe(null);   // [wyrdmark-perf-render] BDV_ALLOC_PHASES (diagnostics)
            if (shadows)
            {
                if (_csmCount > 0)
                    RenderCascadePasses(cam, env);
                else
                    RenderShadowPass(cam, env);
            }   // [shadows] cascades
            Engine.AllocProbe("alloc.sh.sun");
            if (_spotCount > 0)
                RenderSpotShadowPasses(cam, env);
            if (_pointCount > 0)
                RenderPointShadowPasses(cam, env);   // [shadows]
            Engine.AllocProbe("alloc.sh.local");
            ShadowTimingEnd();
        }
        _frameShadowsOn = shadows;   // [pipeline]
        _frameShadowsOnNow = shadows;   // [wyrdmark-post] the volumetric fog reads the cascades in BeforeDraw
        StatMark("mr.shadow");
        if (_laneT)
            Graphics.GpuPassTimes.Lane("world: reflections (BeforeDraw)");   // [malleus-perf2]
        if (_passLab)
            Gfx.Rhi!.SetPassLabel("world: reflections");   // [malleus-perf2] BDV_GPU_PASSES
        BeforeDraw?.Invoke();   // [pipeline] planar reflections (they reuse this frame's lights + shadow maps)

        // In-shader output: Snapshot's Display mode, or PostFx.InShader on the main view (three.js without a
        // composer). The latter also encodes the clear colour, as three converts its background colour.
        bool outT = OutTransform && !ForceHdr;
        var outTm = OutTonemap;
        float outEx = OutExposure, outGamma = OutGamma;
        bool outSrgb = OutSrgb;
        if (!outT && !ForceHdr && env.PostFx is { Enabled: true, InShader: true } pf)   // [materials] ForceHdr: probe captures
        {
            outT = true;
            outTm = pf.Tonemap;
            outEx = pf.Exposure;
            outSrgb = pf.SrgbOutput;
            outGamma = pf.Gamma;
            var sk = env.Sky;
            _gl.ClearColor(EncodeOut(sk.X, outSrgb, outGamma), EncodeOut(sk.Y, outSrgb, outGamma), EncodeOut(sk.Z, outSrgb, outGamma), 1f);
            _gl.Clear(ClearBufferMask.ColorBufferBit);
        }

        var sunToward = Vector3.Normalize(-env.Sun.Direction);
        var frame = new FrameParams(
            Projection(cam, vw, vh), View(cam), cam.Position,
            env.Ambient, _lights, _lightCount,
            shadowsOn: shadows,
            lightViewProj: _shadowMap?.LightViewProj ?? Matrix4x4.Identity,
            shadowBias: shadowCfg.Bias,
            shadowTexel: _shadowMap != null ? 1f / _shadowMap.Resolution : 0f,
            shadowSoftness: shadowCfg.SoftnessTexels,
            shadowStrength: shadowCfg.Strength,
            sky: env.SkyGradient, fog: env.Fog,
            sunToward: sunToward, sunTint: env.Sun.Color,
            ambientGround: env.AmbientGround,
            envSky: env.Reflections.Sky, envGround: env.Reflections.Ground, envSpecular: env.Reflections.Intensity,
            toonBands: env.ToonBands, toonSoft: env.ToonSoftness, envDielectric: env.Reflections.Dielectric, ambientCube: env.AmbientCube,
            hdrOut: env.PostFx.Enabled || outT || ForceHdr)
        {
            Ibl = env.Ibl.Probe != null ? env.Ibl : null,   // [malleus-kernel] (was && !ForceHdr: no IBL at all once the pipeline rendered the world)
            HemisphereUp = env.HemisphereUp,
            SceneColor = SceneColorFor(),   // [materials]
            FogMode = (int)env.Fog.Mode,
            FogNear = env.Fog.Near,
            FogFar = env.Fog.Far,
            FogForward = -Vector3.Normalize(new Vector3(View(cam).M13, View(cam).M23, View(cam).M33)),
            ShadowNormalBias = shadowCfg.NormalBias,
            ShadowFilter = (int)shadowCfg.Filter,
            OutTransform = outT,
            OutTonemap = outTm,
            OutExposure = outEx,
            OutSrgb = outSrgb,
            OutGamma = outGamma,
            ThreeAlpha = _threeAlpha,
            SpotShadows = _spotCount > 0 ? _spotInfo : null,
            SpotShadowCount = _spotCount,
            Cascades = _csmCount > 0 ? _csmFrame : null,   // [shadows]
            PointShadows = _pointCount > 0 ? _pointInfo : null,
            PointShadowCount = _pointCount,
            PointShadowParams = _pointParams,
            PointShadowResolution = _pointMaps?.Resolution ?? 0,
        };

        // [malleus-perf2] BDV_OVERDRAW: the world pass's colour lanes count fragments (measurement only)
        bool odCount = Graphics.OverdrawCount.On && SharedFrame == null && RecordStamp != 0 && Gfx.Rhi != null;
        if (odCount)
        {
            Graphics.OverdrawCount.Active = true;
            Gfx.Rhi!.InvalidatePipelineMemo();
        }
        // Sky first, in place of the clear: no depth trick needed, and it costs what the clear did.
        if (_laneT)
            Graphics.GpuPassTimes.Lane("world: clear + sky gradient");   // [malleus-perf2]
        if (_passLab)
            Gfx.Rhi!.SetPassLabel("world: colour");   // [malleus-perf2] BDV_GPU_PASSES
        if (env.SkyGradient.Enabled && !NoSky)
            DrawSky(env, cam, sunToward, vw, vh);

        // [integration] exactly the frame textures this render's variant declares (no stand-ins for absent features)
        if (shadows)
        {
            if (_csmCount > 0)
                _csm!.BindForReading();
            else
                _shadowMap!.BindForReading();
        }   // [shadows]
        if (_pointCount > 0)
            _pointMaps!.BindForReading();
        if (_spotCount > 0)
            _spotMaps!.BindForReading();

        if (threeOrder)
        {
            // [three] three.js's render lists: every opaque draw in painterSortStable order, then the transparent ones
            StatMark("mr.setup");
            _laneOpaque = true;
            DrawThreeOpaque(frame, env.Instancing);
            _laneOpaque = false;
            DrawOpaquePrims(frame);   // [materials]
            StatMark("mr.opaque");
            DrawWorldLayerTransparent(frame);   // [wyrdmark-fp-look] Material.BeforeOpaqueGrab
            CaptureOpaqueScene();   // [integration] ONE opaque capture: the pipeline's grab and/or the transmission source
            AddTransparentPrims(cam.Position);
            DrawTransparent(frame);
            StatMark("mr.transparent");
            RenderStats.Lane = "";
        }
        else
        {
            RenderStats.Lane = "opaque.single";
            // [malleus-perf2] cutout-last (WorldEnvironment.CutoutLast): leading solid depth-writing RenderOrder > 0 draws
            // (e.g. Terrain) draw before cutouts, while trailing non-depth-writing overlays (e.g. SkyDome) draw after cutouts
            CutoutLastCurrent = CutoutLastEnv ?? env.CutoutLast;
            _cutPhase = (CutoutLastAB ?? CutoutLastCurrent) ? 1 : 0;
            if (_laneT)
                Graphics.GpuPassTimes.Lane("world: opaque ordered (RenderOrder < 0)");   // [malleus-perf2] BDV_GPUTIME=3 lanes
            if (_orderedOpaque.Count > 0)
                DrawOrderedOpaque(frame, before: true);   // [three] negative RenderOrder first
            BuildBatches(env.Instancing, _visible);
            if (_laneT)
                Graphics.GpuPassTimes.Lane("world: opaque GPU scene");
            DrawGpuSceneOpaque(frame);   // [wave 3 perf] the GPU scene's buckets (WebGPU)
            RenderStats.Lane = "opaque.batch";
            if (_laneT)
                Graphics.GpuPassTimes.Lane("world: opaque instanced batches");
            DrawInstancedBatches(frame);
            RenderStats.Lane = "opaque.single";
            if (_laneT)
                Graphics.GpuPassTimes.Lane("world: opaque singles + receive overrides + ordered");
            DrawSingles(frame);
            DrawReceiveOverrides(frame);
            int orderedNext = _orderedOpaque.Count;
            if (_orderedOpaque.Count > 0)
                orderedNext = DrawOrderedOpaqueAfter(frame, 0, stopAtNonSolid: _cutPhase == 1);  // [three] positive RenderOrder after
            RenderStats.Lane = "opaque.imesh";
            if (_laneT)
                Graphics.GpuPassTimes.Lane("world: opaque instanced components");
            DrawInstancedComponents(frame, camFrustum, cam);   // [attributes]
            if (_laneT)
                Graphics.GpuPassTimes.Lane("world: opaque instance pools");
            DrawGpuInstOpaque(frame);   // [wyrdmark-gpuinst]

            RenderStats.Lane = "opaque.skinned";
            if (_laneT)
                Graphics.GpuPassTimes.Lane("world: opaque skinned");
            DrawSkinned(frame);
            if (_cutPhase == 1)
            {
                // [malleus-perf2] cutout-last: the alpha-tested draws of every lane after all the solid ones (same lanes, same order
                // among themselves) — a tile GPU's hidden-surface removal then rejects the cutout fragments that solid geometry covers
                _cutPhase = 2;
                RenderStats.Lane = "opaque.cutout";
                bool prePass = (CutoutPrePassAB ?? CutoutPrePassEnabled) && !odCount;
                if (prePass)
                {
                    // [perf] cutout depth pre-pass: populate closest surviving alpha-tested depths with minimal fragment shaders
                    // (no lighting / CSM / normal / ORM / IBL / fog), then shade only winning fragments with DepthFunc.Equal
                    _cutPrePass = 1;
                    if (_laneT)
                        Graphics.GpuPassTimes.Lane("world: cutout depth prepass");
                    DrawCutoutLanes(frame, camFrustum, cam);
                    _cutPrePass = 2;
                    if (_laneT)
                        Graphics.GpuPassTimes.Lane("world: cutout colour");
                    DrawCutoutLanes(frame, camFrustum, cam);
                    _cutPrePass = 0;
                    ResetRawState();
                }
                else
                    DrawCutoutLanes(frame, camFrustum, cam);
                _cutPhase = 0;
                if (orderedNext < _orderedOpaque.Count)
                    DrawOrderedOpaqueAfter(frame, orderedNext, stopAtNonSolid: false);
            }
            if (_laneT)
                Graphics.GpuPassTimes.Lane("world: opaque primitives");
            DrawOpaquePrims(frame);   // [materials] points / lines / sprites
            DrawWorldLayerTransparent(frame);   // [wyrdmark-fp-look] Material.BeforeOpaqueGrab
            if (_laneT)
                Graphics.GpuPassTimes.Lane("world: opaque capture (grab)");
            CaptureOpaqueScene();   // [integration] ONE opaque capture: the pipeline's grab and/or the transmission source
            AddTransparentPrims(cam.Position);
            if (_laneT)
                Graphics.GpuPassTimes.Lane("world: transparent");
            DrawTransparent(frame);
            RenderStats.Lane = "";
        }
        RestoreCullFace();
        if (_laneT)
            Graphics.GpuPassTimes.Lane("world: particles + billboards + overlay");
        DrawParticles(frame, cam, camFrustum);
        DrawBillboards(frame, cam);
        if (overlay != null)
            DrawOverlay(overlay, cam, frame, vw, vh);
        if (_laneT)
            Graphics.GpuPassTimes.LaneEnd();
        if (odCount)
        {
            Graphics.OverdrawCount.Active = false;
            Gfx.Rhi!.InvalidatePipelineMemo();
        }   // [malleus-perf2]
        RestoreCullFace();
        ResetRawState();   // [malleus-glue2] leave the defaults for whatever renders next (another renderer, the post chain)
        GpuSceneAfterRender();   // [wave 3 perf] (the culling check, when requested)
        GpuInstAfterRender();   // [wyrdmark-gpuinst] (the pools' check, when requested)
        if (_census)
            CensusEndRender(cam, env, vw, vh);   // [malleus-perf2]
    }

    // [stats] time / allocation of RenderRoot's parts (BDV_DRAWSTATS=1 with --bench)
    private long _statT, _statA;
    // [wyrdmark-perf-render] BDV_ALLOC_PHASES: a second probe mark for the stretches of one shadow view (diagnostics)
    private static long _probe2;
    private static void AllocProbe2(string? phase)
    {
        if (!Engine.AllocPhases || !Engine.Benchmarking)
            return;
        long a = GC.GetAllocatedBytesForCurrentThread();
        if (phase != null)
            Engine.BenchSections[phase] = (Engine.BenchSections.TryGetValue(phase, out var v) ? v : 0) + (a - _probe2) / 1024.0;
        _probe2 = a;
    }

    private void StatMark(string? section)
    {
        if (!RenderStats.Enabled)
            return;
        long t = System.Diagnostics.Stopwatch.GetTimestamp(), a = GC.GetAllocatedBytesForCurrentThread();
        if (section != null)
        {
            RenderStats.Section(section, System.Diagnostics.Stopwatch.GetElapsedTime(_statT, t).TotalMilliseconds);
            RenderStats.Section("allocKB." + section, (a - _statA) / 1024.0);
        }
        _statT = t;
        _statA = a;
    }

    private static float EncodeOut(float c, bool srgb, float gamma)
        => srgb ? (c <= 0.0031308f ? c * 12.92f : 1.055f * MathF.Pow(c, 1f / 2.4f) - 0.055f) : MathF.Pow(MathF.Max(c, 0f), 1f / MathF.Max(gamma, 0.01f));

    private void RestoreCullFace()
    {
        if (!_cullFront)
            return;
        _gl.CullFace(TriangleFace.Back);
        _cullFront = false;
    }

    /// <summary>Opaque draws whose component overrides the material's <c>ReceiveShadows</c>: one draw each,
    /// with the shadow lookup switched after the material is bound (they never instance).</summary>
    private void DrawReceiveOverrides(in FrameParams frame)
    {
        if (_recvOverride.Count == 0)
            return;
        MeshShader? bound = null;
        foreach (var (world, mesh, mat, recv) in _recvOverride)
        {
            if (_cutPhase != 0 && !PhaseOk(mat))
                continue;   // [malleus-perf2] cutout-last
            var shader = ShaderFor(mat);
            if (!ReferenceEquals(shader, bound))
            {
                shader.Use();
                shader.SetFrame(frame);
                bound = shader;
            }
            ApplyState(mat);
            FrontFaceFor(world);
            var nrm = Matrix4x4.Invert(world, out var inv) ? Matrix4x4.Transpose(inv) : world;
            shader.SetObject(world, nrm, mat);
            shader.SetUniform("u_matFlags", SurfaceGlsl.MaterialFlags(mat, recv));
            mesh.Draw();
        }
        RestoreState();
    }

    /// <summary>Most relevant lights first: directional lights always, then point/spot lights by
    /// distance relative to their range (minus priority), so a big dungeon with hundreds of torches
    /// lights what the camera is near rather than whatever came first in the scene walk.</summary>
    private void SelectLights(Vector3 camPos)
    {
        for (int i = 0; i < _lightCandidates.Count; i++)
        {
            var (lc, world, _) = _lightCandidates[i];
            float score = lc.Type == LightType.Directional || (lc.Range <= 0f && lc.Falloff == LightFalloff.Physical) ? float.MinValue   // [materials] infinite physical lights count everywhere
                : Vector3.Distance(camPos, world.Translation) / MathF.Max(lc.Range, 0.01f) - lc.Priority;
            _lightCandidates[i] = (lc, world, score);
        }
        if (_lightCandidates.Count > MeshShader.MaxLights - 1)
            _lightCandidates.Sort(static (a, b) => a.score.CompareTo(b.score));
        foreach (var (lc, world, _) in _lightCandidates)
        {
            if (_lightCount >= MeshShader.MaxLights)
                break;
            if (lc.CastShadows && lc.Type == LightType.Spot && _spotCount < LightComponent.MaxSpotShadows)
                _spotLights[_spotCount++] = (lc, world, _lightCount);
            else if (lc.CastShadows && lc.Type == LightType.Point && _pointCount < _pointBudget)   // [shadows]
                _pointLights[_pointCount++] = (lc, world, _lightCount);
            _lights[_lightCount++] = ToGpu(lc, world);
        }
    }

    /// <summary>
    /// The camera-space overlay layer (<see cref="Scene.Overlay"/>): placed relative to the camera,
    /// depth-cleared so it never clips into the world, projected with <see cref="Camera.OverlayFov"/>,
    /// and lit by the same lights at its true world position.
    /// </summary>
    private void DrawOverlay(SimObject overlayRoot, Camera cam, in FrameParams frame, int vw, int vh)
    {
        if (overlayRoot.Children.Count == 0)
            return;
        if (!Matrix4x4.Invert(cam.ViewMatrix, out var camWorld))
            return;

        _overlayQueue.Clear();
        _overlaySkinned.Clear();
        _overlayTransparent.Clear();
        int keepQueue = _queue.Count, keepSkinned = _skinned.Count;
        _collectingOverlay = true;
        Collect(overlayRoot, cam.Position);
        _collectingOverlay = false;
        if (_overlayQueue.Count == 0 && _overlaySkinned.Count == 0)
            return;

        var ov = new FrameParams(cam.OverlayProjectionMatrix(vw, vh), frame.View, frame.ViewPos, frame.Ambient,
            frame.Lights, frame.LightCount, frame.ShadowsOn, frame.LightViewProj, frame.ShadowBias, frame.ShadowTexel,
            frame.ShadowSoftness, frame.ShadowStrength, frame.Sky, frame.Fog, frame.SunToward, frame.SunTint,
            frame.AmbientGround, frame.EnvSky, frame.EnvGround, frame.EnvSpecular, frame.HdrOut, frame.ToonBands, frame.ToonSoft, frame.EnvDielectric, frame.AmbientCube)
        {
            ShadowNormalBias = frame.ShadowNormalBias,
            ShadowFilter = frame.ShadowFilter,
            OutTransform = frame.OutTransform,
            OutTonemap = frame.OutTonemap,
            OutExposure = frame.OutExposure,
            OutSrgb = frame.OutSrgb,
            OutGamma = frame.OutGamma,
            ThreeAlpha = frame.ThreeAlpha,
            SpotShadows = frame.SpotShadows,
            SpotShadowCount = frame.SpotShadowCount,
            Cascades = frame.Cascades,
            PointShadows = frame.PointShadows,
            PointShadowCount = frame.PointShadowCount,   // [shadows]
            PointShadowParams = frame.PointShadowParams,
            PointShadowResolution = frame.PointShadowResolution,
            // [integration] the materials agent's frame inputs (probe, hemisphere axis, scene colour, fog modes) reach the overlay too
            Ibl = frame.Ibl,
            HemisphereUp = frame.HemisphereUp,
            SceneColor = frame.SceneColor,
            FogMode = frame.FogMode,
            FogNear = frame.FogNear,
            FogFar = frame.FogFar,
            FogForward = frame.FogForward,
        };

        _gl.Clear(ClearBufferMask.DepthBufferBit);
        _gl.Enable(EnableCap.DepthTest);

        // Opaque meshes, grouped by shader.
        foreach (var list in _groups.Values)
            list.Clear();
        foreach (var (local, mesh, mat) in _overlayQueue)
        {
            var world = local * camWorld;
            if (mat.IsTransparent)
            {
                _overlayTransparent.Add((world, mesh, mat, Vector3.DistanceSquared(cam.Position, world.Translation)));
                continue;
            }
            var sh = ShaderFor(mat);
            if (!_groups.TryGetValue(sh, out var g))
            {
                g = new();
                _groups[sh] = g;
            }
            g.Add((world, mesh, mat));
        }
        foreach (var (shader, list) in _groups)
        {
            if (list.Count == 0)
                continue;
            shader.Use();
            shader.SetFrame(ov);
            foreach (var (world, mesh, mat) in list)
            {
                ApplyState(mat);
                var nrm = Matrix4x4.Invert(world, out var inv) ? Matrix4x4.Transpose(inv) : world;
                shader.SetObject(world, nrm, mat);
                mesh.Draw();
            }
        }

        // Skinned (first-person arms). The palette is relative to the mesh, so it is computed in
        // overlay space and the draw is moved into the world by camWorld.
        SkinnedMeshShader? bound = null;
        foreach (var (local, smc) in _overlaySkinned)
        {
            var shader = SkinnedShaderFor(smc.Material);
            if (!ReferenceEquals(shader, bound))
            {
                shader.Use();
                shader.SetFrame(ov);
                bound = shader;
            }
            ApplyState(smc.Material);
            AppendPalette(smc, local);
            _jointBuf.Upload(_gl);   // [materials] joint buffer
            BindPalette(shader, smc);
            var world = local * camWorld;
            var nrm = Matrix4x4.Invert(world, out var inv) ? Matrix4x4.Transpose(inv) : world;
            shader.SetObject(world, nrm, smc.Material);
            DrawSided(smc.Mesh, smc.Material);
        }

        if (_overlayTransparent.Count > 0)
        {
            _overlayTransparent.Sort(static (a, b) => b.depth.CompareTo(a.depth));
            MeshShader? tb = null;
            foreach (var (world, mesh, mat, _) in _overlayTransparent)
            {
                var shader = ShaderFor(mat);
                if (!ReferenceEquals(shader, tb))
                {
                    shader.Use();
                    shader.SetFrame(ov);
                    tb = shader;
                }
                ApplyState(mat);
                var nrm = Matrix4x4.Invert(world, out var inv) ? Matrix4x4.Transpose(inv) : world;
                shader.SetObject(world, nrm, mat);
                DrawSided(mesh, mat);
            }
        }
        RestoreState();
    }

    /// <summary>Per-material render state: culling, depth test/write and blend function.
    /// <paramref name="faces"/>: 0 = the material's own side, 1 = back faces only, 2 = front faces only
    /// (the two passes of a transparent <see cref="MaterialSide.Double"/> material).</summary>
    private void ApplyState(Material mat, int faces = 0)
    {
        if (mat.HasRawState || _rawDirty)
            ApplyRawState(mat);   // [three] polygonOffset / colorWrite / depthFunc
        bool front = faces == 1 || (faces == 0 && mat.CullsFront);
        if (faces == 0 && mat.DoubleSided)
            _gl.Disable(EnableCap.CullFace);
        else
            _gl.Enable(EnableCap.CullFace);
        if (front != _cullFront)
        {
            _gl.CullFace(front ? TriangleFace.Front : TriangleFace.Back);
            _cullFront = front;
        }
        if (mat.DepthTest)
            _gl.Enable(EnableCap.DepthTest);
        else
            _gl.Disable(EnableCap.DepthTest);
        _gl.DepthMask(mat.WritesDepth);
        if (_cutPrePass == 1)
        {
            _gl.ColorMask(false, false, false, false);
            _gl.DepthMask(true);
            _gl.DepthFunc(DepthFunction.Lequal);
            _rawDirty = true;
        }
        else if (_cutPrePass == 2 && PrePassEligible(mat))
        {
            _gl.ColorMask(true, true, true, true);
            _gl.DepthMask(false);
            _gl.DepthFunc(DepthFunction.Equal);
            _rawDirty = true;
        }
        // Opaque and cutout surfaces never blend (three.js semantics): a texture's alpha channel
        // must not make a solid material see-through just because blending was left on.
        if (mat.Blend == BlendMode.Opaque || mat.Blend == BlendMode.Cutout)
        {
            _gl.Disable(EnableCap.Blend);
            return;
        }
        _gl.Enable(EnableCap.Blend);
        // three.js alpha (opt-in): the alpha channel accumulates coverage (ONE, ONE_MINUS_SRC_ALPHA) instead of a²,
        // which only changes what lands in an alpha target (snapshots); the colour factors are identical.
        if (mat.Blend == BlendMode.Additive)
        {
            if (_threeAlpha)
                _gl.BlendFuncSeparate(BlendingFactor.SrcAlpha, BlendingFactor.One, BlendingFactor.One, BlendingFactor.One);
            else
                _gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.One);
        }
        else if (_threeAlpha)
            _gl.BlendFuncSeparate(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha, BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha);
        else
            _gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        if (mat.CustomBlend is { } cb)   // [three] Subtractive / Multiply / Custom blending
        {
            _gl.BlendEquationSeparate(EqGl(cb.Equation), EqGl(cb.EquationAlpha));
            _gl.BlendFuncSeparate(FactorGl(cb.Src), FactorGl(cb.Dst), FactorGl(cb.SrcAlpha), FactorGl(cb.DstAlpha));
            _customEquation = true;
        }
        else if (_customEquation)
        {
            _gl.BlendEquation(BlendEquationModeEXT.FuncAdd);
            _customEquation = false;
        }
    }

    // ── [three] opaque RenderOrder (TransparencySettings.SortOpaque) ───────────────────────────────────────────────────
    private readonly List<(Matrix4x4 world, Mesh mesh, Material mat)> _orderedOpaque = new();

    private void DrawOrderedOpaque(in FrameParams frame, bool before)
    {
        if (before)
            _orderedOpaque.Sort(static (a, b) => a.mat.RenderOrder.CompareTo(b.mat.RenderOrder));   // List.Sort: ties keep no order
        MeshShader? bound = null;
        foreach (var (world, mesh, mat) in _orderedOpaque)
        {
            if ((mat.RenderOrder < 0) != before)
                continue;
            var shader = ShaderFor(mat);
            if (!ReferenceEquals(shader, bound))
            {
                shader.Use();
                shader.SetFrame(frame);
                bound = shader;
            }
            ApplyState(mat);
            FrontFaceFor(world);
            var nrm = Matrix4x4.Invert(world, out var inv) ? Matrix4x4.Transpose(inv) : world;
            shader.SetObject(world, nrm, mat);
            mesh.Draw();
        }
        RestoreState();
    }

    private int DrawOrderedOpaqueAfter(in FrameParams frame, int startIndex, bool stopAtNonSolid)
    {
        MeshShader? bound = null;
        int i = startIndex;
        for (; i < _orderedOpaque.Count; i++)
        {
            var (world, mesh, mat) = _orderedOpaque[i];
            if (mat.RenderOrder < 0)
                continue;
            if (stopAtNonSolid && (!mat.WritesDepth || !mat.DepthTest || Discards(mat)))
                break;
            var shader = ShaderFor(mat);
            if (!ReferenceEquals(shader, bound))
            {
                shader.Use();
                shader.SetFrame(frame);
                bound = shader;
            }
            ApplyState(mat);
            FrontFaceFor(world);
            var nrm = Matrix4x4.Invert(world, out var inv) ? Matrix4x4.Transpose(inv) : world;
            shader.SetObject(world, nrm, mat);
            mesh.Draw();
        }
        RestoreState();
        return i;
    }

    // ── [three] raw per-material GL state (Material.CustomBlend / PolygonOffset / ColorWrite / DepthFunc) ──────────
    private bool _rawDirty, _customEquation, _alphaToCoverage;

    private void ApplyRawState(Material mat)
    {
        if (!mat.HasRawState)
        {
            ResetRawState();
            return;
        }
        _rawDirty = true;
        if (mat.PolygonOffset is Vector2 po)
        {
            _gl.Enable(EnableCap.PolygonOffsetFill);
            _gl.PolygonOffset(po.X, po.Y);
        }
        else
            _gl.Disable(EnableCap.PolygonOffsetFill);
        _gl.ColorMask(mat.ColorWrite, mat.ColorWrite, mat.ColorWrite, mat.ColorWrite);
        if (mat.AlphaToCoverage != _alphaToCoverage)
        {
            if (mat.AlphaToCoverage)
                _gl.Enable(EnableCap.SampleAlphaToCoverage);
            else
                _gl.Disable(EnableCap.SampleAlphaToCoverage);
            _alphaToCoverage = mat.AlphaToCoverage;
        }
        _gl.DepthFunc(mat.DepthFunc switch
        {
            DepthCompare.Never => DepthFunction.Never,
            DepthCompare.Always => DepthFunction.Always,
            DepthCompare.Less => DepthFunction.Less,
            DepthCompare.Equal => DepthFunction.Equal,
            DepthCompare.GreaterEqual => DepthFunction.Gequal,
            DepthCompare.Greater => DepthFunction.Greater,
            DepthCompare.NotEqual => DepthFunction.Notequal,
            _ => DepthFunction.Lequal,
        });
    }

    /// <summary>[malleus-glue2] The engine defaults for every raw per-material state, unconditionally (start of a render).</summary>
    private void ForceResetRawState()
    {
        _gl.BlendEquation(BlendEquationModeEXT.FuncAdd);
        _customEquation = false;
        _gl.Disable(EnableCap.PolygonOffsetFill);
        _gl.ColorMask(true, true, true, true);
        _gl.DepthFunc(DepthFunction.Lequal);
        _gl.Disable(EnableCap.SampleAlphaToCoverage);
        _alphaToCoverage = false;
        _rawDirty = false;
    }

    private void ResetRawState()
    {
        if (_customEquation)
        {
            _gl.BlendEquation(BlendEquationModeEXT.FuncAdd);
            _customEquation = false;
        }
        if (!_rawDirty)
            return;
        _gl.Disable(EnableCap.PolygonOffsetFill);
        _gl.ColorMask(true, true, true, true);
        _gl.DepthFunc(DepthFunction.Lequal);
        if (_alphaToCoverage)
        {
            _gl.Disable(EnableCap.SampleAlphaToCoverage);
            _alphaToCoverage = false;
        }
        _rawDirty = false;
    }

    private static BlendEquationModeEXT EqGl(BlendEquation e) => e switch
    {
        BlendEquation.Subtract => BlendEquationModeEXT.FuncSubtract,
        BlendEquation.ReverseSubtract => BlendEquationModeEXT.FuncReverseSubtract,
        BlendEquation.Min => BlendEquationModeEXT.Min,
        BlendEquation.Max => BlendEquationModeEXT.Max,
        _ => BlendEquationModeEXT.FuncAdd,
    };

    internal static BlendingFactor FactorGl(BlendFactor f) => f switch
    {
        BlendFactor.Zero => BlendingFactor.Zero,
        BlendFactor.One => BlendingFactor.One,
        BlendFactor.SrcColor => BlendingFactor.SrcColor,
        BlendFactor.OneMinusSrcColor => BlendingFactor.OneMinusSrcColor,
        BlendFactor.SrcAlpha => BlendingFactor.SrcAlpha,
        BlendFactor.OneMinusSrcAlpha => BlendingFactor.OneMinusSrcAlpha,
        BlendFactor.DstAlpha => BlendingFactor.DstAlpha,
        BlendFactor.OneMinusDstAlpha => BlendingFactor.OneMinusDstAlpha,
        BlendFactor.DstColor => BlendingFactor.DstColor,
        BlendFactor.OneMinusDstColor => BlendingFactor.OneMinusDstColor,
        BlendFactor.SrcAlphaSaturate => BlendingFactor.SrcAlphaSaturate,
        BlendFactor.ConstantColor => BlendingFactor.ConstantColor,
        BlendFactor.OneMinusConstantColor => BlendingFactor.OneMinusConstantColor,
        BlendFactor.ConstantAlpha => BlendingFactor.ConstantAlpha,
        _ => BlendingFactor.OneMinusConstantAlpha,
    };

    /// <summary>Draw with the material's side rule: a transparent <see cref="MaterialSide.Double"/> material
    /// set through <see cref="Material.Side"/> draws back faces, then front faces (three.js two-pass);
    /// everything else is one draw with the state <see cref="ApplyState"/> already set.</summary>
    private void DrawSided(Mesh mesh, Material mat)
    {
        if (!mat.TwoPassTransparent)
        {
            mesh.Draw();
            return;
        }
        ApplyState(mat, 1);
        mesh.Draw();
        ApplyState(mat, 2);
        mesh.Draw();
    }

    private void RestoreState()
    {
        ResetRawState();   // [three]
        ResetFrontFace();  // [three]
        _gl.Enable(EnableCap.DepthTest);
        _gl.DepthMask(true);
        _gl.Enable(EnableCap.Blend);   // later passes (particles, billboards, UI) expect blending on
        _gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        RestoreCullFace();
    }

    /// <summary>
    /// Particle systems, after every solid and transparent surface so they composite over the
    /// scene, and before billboards so a health bar still reads through smoke.
    ///
    /// <para>Systems are culled against the camera frustum by their live-particle bounds and sorted
    /// far-to-near against each other. Sorting WITHIN a system is the system's own job — it depends
    /// on the blend mode, and only alpha needs it.</para>
    /// </summary>
    private Vector3 _particleSortPos;
    private Comparison<ParticleSystem3D>? _particleCmp;
    private void DrawParticles(in FrameParams frame, Camera cam, in Frustum camFrustum)
    {
        if (_particleSystems.Count == 0)
            return;

        _particleDraw.Clear();
        foreach (var (ps, _) in _particleSystems)
        {
            if (ps.LiveCount == 0)
                continue;
            if (_cullingEnabled && !camFrustum.Intersects(ps.WorldBounds))
                continue;
            _particleDraw.Add(ps);
        }
        if (_particleDraw.Count == 0)
            return;

        // (a cached comparison over a field: a lambda capturing `cam` allocated its closure on every call of this method,
        //  even when it returned early)
        _particleSortPos = cam.Position;
        _particleDraw.Sort(_particleCmp ??= (a, b) =>
            Vector3.DistanceSquared(_particleSortPos, b.WorldBounds.Center)
                .CompareTo(Vector3.DistanceSquared(_particleSortPos, a.WorldBounds.Center)));

        var fwd = Vector3.Normalize(cam.Target - cam.Position);
        var right = Vector3.Normalize(Vector3.Cross(fwd, cam.Up));
        var up = Vector3.Cross(right, fwd);

        _particles.Draw(_particleDraw, frame.Proj, frame.View, cam.Position, right, up);
    }

    /// <summary>Fullscreen gradient sky. Depth test and write are off — it fills every pixel and
    /// nothing has been drawn yet, so there is nothing to occlude or be occluded by.</summary>
    private void DrawSky(WorldEnvironment env, Camera cam, Vector3 sunToward, int vw, int vh)
    {
        var vp = View(cam) * Projection(cam, vw, vh);
        if (!Matrix4x4.Invert(vp, out var invVp))
            return;

        _gl.Disable(EnableCap.DepthTest);
        _gl.DepthMask(false);
        _gl.Disable(EnableCap.CullFace);

        if (VolumetricFog.ShaderSupport && !_sky.VolFog)
        {
            _sky.Dispose();
            _sky = new SkyShader();
        }   // [wyrdmark-post]
        _sky.Use();
        _sky.SetSky(env.SkyGradient, sunToward, env.Sun.Color);
        VolumetricFog.Apply(_sky);   // [wyrdmark-post]
        _sky.SetCamera(invVp, cam.Position);
        _quad.Draw();

        _gl.DepthMask(true);
        _gl.Enable(EnableCap.DepthTest);
    }

    /// <summary>Split the draw queue into batches that are worth instancing and the rest.
    /// Batching is by (mesh, material) — the pair that has to be identical for one draw call to
    /// stand in for many.</summary>
    private void BuildBatches(bool instancingEnabled, List<(Matrix4x4 world, Mesh mesh, Material mat)> source)
    {
        foreach (var l in _batches.Values)
            l.Clear();
        _instanced.Clear();
        _single.Clear();

        if (!instancingEnabled)
        {
            foreach (var r in source)
                _single.Add(r);
            return;
        }

        foreach (var (world, mesh, mat) in source)
        {
            if (_mirrorAware && world.GetDeterminant() < 0f)
            {
                _single.Add((world, mesh, mat));
                continue;
            }   // [three] own front face
            var key = (mesh, mat);
            if (!_batches.TryGetValue(key, out var list))
            {
                list = new List<Matrix4x4>();
                _batches[key] = list;
            }
            list.Add(world);
        }

        foreach (var ((mesh, mat), xforms) in _batches)
        {
            if (xforms.Count == 0)
                continue;
            if (xforms.Count >= InstanceThreshold && mesh.InstanceCount < 0)
                _instanced.Add((mesh, mat, xforms));   // [three] instanced geometry draws itself
            else
                foreach (var w in xforms)
                    _single.Add((w, mesh, mat));
        }
    }

    /// <summary>Instanced program for a batch, or null when the material's custom shader has no instanced
    /// variant (the batch then draws one call per object).</summary>
    private InstancedMeshShader? InstancedShaderFor(Material m)
    {
        if (_cutPrePass == 1)
            return SurfaceHookPrograms.Routes(m) ? (InstancedMeshShader)SurfaceHookPrograms.For(m).DepthPrepass(m.Shading, SurfaceVariant.Instanced) : SurfacePrograms.PrepassInstanced();
        if (m.CustomShader != null)
            return (m.CustomShader as MeshShader)?.InstancedVariant;
        if (SurfaceHookPrograms.Routes(m))
            return SurfaceHookPrograms.For(m).Instanced(m.Shading, Fk(m));   // [materials] · [malleus-perf2]
        return SurfacePrograms.Instanced(m.Shading, Fk(m));   // [integration] this frame's variant
    }

    private void DrawInstancedBatches(in FrameParams frame)
    {
        if (_instanced.Count == 0)
            return;

        InstancedMeshShader? bound = null;
        foreach (var (mesh, mat, xforms) in _instanced)
        {
            if (_cutPhase != 0 && !PhaseOk(mat))
                continue;   // [malleus-perf2] cutout-last
            // A custom shader without an instanced variant (a MeshShader subclass that doesn't provide
            // one, or GLSL that can't compile that way) falls back to one draw per object rather than
            // silently rendering with the wrong shader.
            var shader = InstancedShaderFor(mat);
            if (shader == null)
            {
                foreach (var w in xforms)
                    _single.Add((w, mesh, mat));
                continue;
            }

            UploadInstances(mesh, xforms);

            if (!ReferenceEquals(shader, bound))
            {
                shader.Use();
                shader.SetFrame(frame);
                bound = shader;
            }

            ApplyState(mat);

            shader.SetMaterial(mat);
            mesh.DrawInstanced(xforms.Count);
        }
        RestoreState();
    }

    private void DrawSingles(in FrameParams frame)
    {
        if (_single.Count == 0)
            return;

        foreach (var list in _groups.Values)
            list.Clear();
        foreach (var r in _single)
        {
            if (!r.mat.ColorWrite && !r.mat.WritesDepth)
                continue;   // shadow-only material: writes neither colour nor depth in the colour pass
            if (_cutPhase != 0 && !PhaseOk(r.mat))
                continue;   // [malleus-perf2] cutout-last
            var sh = ShaderFor(r.mat);
            if (!_groups.TryGetValue(sh, out var list))
            {
                list = new();
                _groups[sh] = list;
            }
            list.Add(r);
        }

        foreach (var (shader, list) in _groups)
        {
            if (list.Count == 0)
                continue;
            shader.Use();
            shader.SetFrame(frame);
            foreach (var (world, mesh, mat) in list)
            {
                ApplyState(mat);
                FrontFaceFor(world);
                var nrm = Matrix4x4.Invert(world, out var inv) ? Matrix4x4.Transpose(inv) : world;
                shader.SetObject(world, nrm, mat);
                mesh.Draw();
            }
        }
        RestoreState();
    }

    /// <summary>Pack transforms into the shared instance buffer and point this mesh's VAO at it.</summary>
    private unsafe void UploadInstances(Mesh mesh, List<Matrix4x4> xforms)
    {
        if (_instanceVbo == 0)
            _instanceVbo = _gl.GenBuffer();

        int need = xforms.Count * Mesh.FloatsPerInstance;
        if (_instanceData.Length < need)
            _instanceData = new float[Math.Max(need, _instanceData.Length * 2)];

        for (int i = 0; i < xforms.Count; i++)
        {
            var m = xforms[i];
            int o = i * Mesh.FloatsPerInstance;
            _instanceData[o + 0] = m.M11;
            _instanceData[o + 1] = m.M12;
            _instanceData[o + 2] = m.M13;
            _instanceData[o + 3] = m.M14;
            _instanceData[o + 4] = m.M21;
            _instanceData[o + 5] = m.M22;
            _instanceData[o + 6] = m.M23;
            _instanceData[o + 7] = m.M24;
            _instanceData[o + 8] = m.M31;
            _instanceData[o + 9] = m.M32;
            _instanceData[o + 10] = m.M33;
            _instanceData[o + 11] = m.M34;
            _instanceData[o + 12] = m.M41;
            _instanceData[o + 13] = m.M42;
            _instanceData[o + 14] = m.M43;
            _instanceData[o + 15] = m.M44;

            var n = Matrix4x4.Invert(m, out var inv) ? Matrix4x4.Transpose(inv) : m;
            _instanceData[o + 16] = n.M11;
            _instanceData[o + 17] = n.M12;
            _instanceData[o + 18] = n.M13;
            _instanceData[o + 19] = n.M21;
            _instanceData[o + 20] = n.M22;
            _instanceData[o + 21] = n.M23;
            _instanceData[o + 22] = n.M31;
            _instanceData[o + 23] = n.M32;
            _instanceData[o + 24] = n.M33;
        }

        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, _instanceVbo);
        fixed (float* p = _instanceData)
            _gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(need * sizeof(float)), p,
                           BufferUsageARB.StreamDraw);
        RenderStats.Upload(need * 4L);
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);

        mesh.BindInstanceBuffer(_instanceVbo);
    }

    /// <summary>
    /// Depth-only pass from the sun's point of view, filling the shadow map. Runs over the same
    /// two queues the main pass uses, so anything that draws also casts — no separate opt-in to
    /// forget.
    ///
    /// <para>The light frustum is centred on the camera's target rather than the whole scene: a box
    /// big enough for an island would waste nearly all its texels on geometry nobody is looking at.
    /// The trade is that shadows stop at <see cref="ShadowSettings.Distance"/> from the focus.</para>
    /// </summary>
    private void RenderShadowPass(Camera cam, WorldEnvironment env)
    {
        var map = _shadowMap!;
        var sc = env.Shadows;
        map.BeginPass(sc.Focus ?? cam.Target, env.Sun.Direction, sc.Distance, sc.Near, sc.Far, sc.LightDistance, sc.SnapToTexels, sc.DistanceY,
                      glDepth: sc.Filter == ShadowFilter.Three);
        _giView = _giSunView;   // [wyrdmark-gpuinst]
        DrawShadowCasters(map, cam, env.Instancing, spot: false);
        _giView = -1;
        map.EndPass();
        _shadowCullBack = false;
    }

    /// <summary>Spot-light shadows: one perspective depth pass per shadowed spot selected this frame
    /// (<see cref="LightComponent.CastShadows"/>, at most <see cref="LightComponent.MaxSpotShadows"/>), over the same
    /// casters as the sun's pass. The GPU scene's objects (WebGPU) join through their CPU records, culled here against
    /// the spot's frustum (its compute cull only knows the camera and the sun).</summary>
    private void RenderSpotShadowPasses(Camera cam, WorldEnvironment env)
    {
        // [integration] one depth array for every shadowed spot: slot k renders into its own resolution's corner of layer k
        int maxRes = 0;
        for (int k = 0; k < _spotCount; k++)
            maxRes = Math.Max(maxRes, Math.Clamp(_spotLights[k].lc.ShadowResolution, 64, 8192));
        var maps = _spotMaps ??= new SpotShadowMaps();
        maps.Ensure(maxRes, _spotCount);
        if (_passLab)
            Gfx.Rhi!.SetPassLabel("shadow: spot lights");   // [malleus-perf2] BDV_GPU_PASSES
        for (int k = 0; k < _spotCount; k++)
        {
            var (lc, world, index) = _spotLights[k];
            int res = Math.Clamp(lc.ShadowResolution, 64, 8192);
            var dir = Vector3.TransformNormal(lc.Direction, world);
            float near = MathF.Max(lc.ShadowNear, 1e-3f), far = MathF.Max(lc.Range, near * 2f);
            var lvp = ShadowMap.SpotLightViewProj(world.Translation, dir, lc.SpotAngle, near, far);
            if ((lc.Intensity > 0f && lc.Color.LengthSquared() > 0f) || DarkShadowPassesAB)   // [wyrdmark-bgpu] a dark light keeps its slot, renders no pass
            {
                maps.BeginPass(k, res);
                RenderStats.Lane = "shadow.spot";
                _giView = _giSpot0 >= 0 ? _giSpot0 + k : -1;   // [wyrdmark-gpuinst]
                DrawShadowView(lvp, cam, env.Instancing, ShadowViewKind.Light);
                _giView = -1;
                maps.EndPass();
                _shadowCullBack = false;
            }
            _spotInfo[k] = new SpotShadow
            {
                LightIndex = index,
                ViewProj = lvp,
                Params = new Vector4(lc.ShadowBias, lc.ShadowNormalBias, lc.ShadowRadius, Math.Clamp(lc.ShadowStrength, 0f, 1f)),
                Resolution = res,
            };
        }
        RenderStats.Lane = "";
    }

    /// <summary>Every shadow caster of this render into <paramref name="map"/> (between its BeginPass and EndPass): the
    /// static / flagged queues, the GPU scene, skinned meshes, instanced components and (three.js) automatic batches.</summary>
    private void DrawShadowCasters(ShadowMap map, Camera cam, bool instancing, bool spot)
        => DrawShadowView(map.LightViewProj, cam, instancing, spot ? ShadowViewKind.Light : ShadowViewKind.Sun, map);

    /// <summary>[shadows] Every caster of this render inside the light frustum of <paramref name="viewProj"/> into the bound
    /// depth target: the sun's box (<see cref="ShadowViewKind.Sun"/>: GPU scene with its static cache, automatic batches),
    /// a spot or cascade (<see cref="ShadowViewKind.Light"/>), or a point-light face (<see cref="ShadowViewKind.Point"/>:
    /// only the light's candidates, gathered once per light).</summary>
    private void DrawShadowView(in Matrix4x4 viewProj, Camera cam, bool instancing, ShadowViewKind kind, ShadowMap? map = null)
    {
        _shadowCullBack = false;   // BeginPass culls FRONT faces
        AllocProbe2(null);   // [wyrdmark-perf-render] (diagnostics)

        // Cull against the LIGHT's frustum, not the camera's — the shadow map only needs what can
        // land inside the light's box, but that includes plenty the camera can't see.
        var lightFrustum = new Frustum(viewProj);
        bool batches = _autoBatch && kind == ShadowViewKind.Sun;
        _casters.Clear();
        if (batches)
            PrepareShadowBatches();   // [batching] casters of drawn shadow batches skip the one-by-one lanes
        if (kind == ShadowViewKind.Point)
            CollectPointCasters(lightFrustum);   // [shadows]
        else
        {
            for (int qi = 0; qi < _queue.Count; qi++)
            {
                var r = _queue[qi];
                if (batches && _queueShadowDrawn[qi])
                    continue;
                if (r.mat.CastShadows && InView(lightFrustum, r.mesh, r.world) && (_shadowSel == 0 || ShadowSelOk(_queueComps[qi], r.world, r.mesh, r.mat)))
                    _casters.Add(r);   // [malleus-perf2] cache halves
            }
            for (int qi = 0; qi < _queueFlags.Count; qi++)
            {
                var r = _queueFlags[qi];
                if (r.cast && InView(lightFrustum, r.mesh, r.world) && (_shadowSel == 0 || ShadowSelOk(_queueFlagComps[qi], r.world, r.mesh, r.mat)))
                    _casters.Add((r.world, r.mesh, r.mat));
            }
        }

        AllocProbe2("alloc.sv.collect");
        _shadowPass++;
        var lvp = viewProj;
        if (kind == ShadowViewKind.Sun)
            DrawGpuSceneShadows(map!, lvp, cam);   // [wave 3 perf] (static cache + GPU-culled casters, before the CPU lanes)
        else if (_gsActive && kind == ShadowViewKind.Light && _shadowSel != 1)   // [shadows] a cascade: its compute-culled output; a spot: the stored world bounds ([malleus-perf2] never in the static half)
        {
            if (_csmPass >= 0 && _csmPass < CascadedShadowMap.MaxCascades)
            {
                RenderStats.Lane = "shadow.gpuscene";
                ShadowBuckets(1 + _csmPass, lvp, cam);
            }
            else
                _gs!.AppendCastersIn(lightFrustum, _cullingEnabled, _casters);
        }
        AllocProbe2("alloc.sv.gpuscene");
        if (_casters.Count > 0)
        {
            BuildBatches(instancing, _casters);
            AllocProbe2("alloc.sv.build");

            if (_instanced.Count > 0)
            {
                RenderStats.Lane = "shadow.batch";
                // Built-in instanced depth for everything that doesn't move its own vertices (custom
                // shaders without a vertex stage included: the plain depth pass is exact for them).
                Shader? bound = null;
                foreach (var (mesh, mat, xforms) in _instanced)
                {
                    var custom = ShadowShaderFor(mat, SurfaceVariant.Instanced);
                    if (custom == null && mat.CustomShader != null && mat.CustomShader is not MeshShader)
                    {
                        foreach (var w in xforms)
                            _single.Add((w, mesh, mat));
                        continue;
                    }
                    // A double-sided material has no back faces to hide acne behind, so the
                    // front-face culling in BeginPass would drop it out of the map entirely.
                    ShadowCull(mat);
                    UploadInstances(mesh, xforms);
                    if (custom != null)
                    {
                        BindShadowVariant(custom, ref bound, lvp, cam);
                        custom.SetMaterial(mat);
                    }
                    else
                    {
                        var idp = InstDepthFor(mat);   // [malleus-perf2] solid depth program for casters that never cut
                        if (!ReferenceEquals(bound, idp))
                        {
                            idp.Use();
                            idp.SetFrame(lvp);
                            bound = idp;
                        }
                        idp.SetMaterial(mat);
                    }
                    mesh.DrawInstanced(xforms.Count);
                }
            }

            AllocProbe2("alloc.sv.instanced");
            if (_single.Count > 0)
            {
                RenderStats.Lane = "shadow.single";
                Shader? bound = null;
                foreach (var (world, mesh, mat) in _single)
                {
                    ShadowCull(mat);
                    FrontFaceFor(world);
                    var custom = ShadowShaderFor(mat, SurfaceVariant.Static);
                    if (custom != null)
                    {
                        BindShadowVariant(custom, ref bound, lvp, cam);
                        var nrm = Matrix4x4.Invert(world, out var inv) ? Matrix4x4.Transpose(inv) : world;
                        custom.SetObject(world, nrm, mat);
                    }
                    else
                    {
                        var dp = DepthFor(mat);   // [malleus-perf2]
                        if (!ReferenceEquals(bound, dp))
                        {
                            dp.Use();
                            dp.SetFrame(lvp);
                            bound = dp;
                        }
                        dp.SetObject(world, mat);
                    }
                    mesh.Draw();
                }
            }
        }

        AllocProbe2("alloc.sv.single");
        if (_skinned.Count > 0 && _shadowSel != 1)   // [malleus-perf2] (skinned casters are never static)
        {
            RenderStats.Lane = "shadow.skinned";
            Shader? bound = null;
            foreach (var (world, smc) in _skinned)
            {
                var mat = smc.Material;
                if (!(smc.CastShadows ?? mat.CastShadows) || !InView(lightFrustum, smc.Mesh, world, pad: 0.5f))
                    continue;
                if (kind == ShadowViewKind.Point && !smc.CastPointShadows)
                    continue;   // [malleus-people] sun-only casters (a first-person body)
                ShadowCull(mat);
                FrontFaceFor(world);
                smc.Skin.UpdatePalette(world, _frame);
                var custom = ShadowShaderFor(mat, SurfaceVariant.Skinned);
                if (custom != null)
                {
                    BindShadowVariant(custom, ref bound, lvp, cam);
                    BindPalette(custom, smc);   // [materials]
                    var nrm = Matrix4x4.Invert(world, out var inv) ? Matrix4x4.Transpose(inv) : world;
                    custom.SetObject(world, nrm, mat);
                }
                else
                {
                    var sdp = SkinnedDepthFor(mat);   // [malleus-perf2]
                    if (!ReferenceEquals(bound, sdp))
                    {
                        sdp.Use();
                        sdp.SetFrame(lvp);
                        bound = sdp;
                    }
                    BindPalette(sdp, smc);   // [materials]
                    sdp.SetObject(world, mat);
                }
                smc.Mesh.Draw();
            }
        }

        AllocProbe2("alloc.sv.draws");
        RenderStats.Lane = "shadow.imesh";
        ShadowInstancedComponents(lightFrustum, lvp, cam, batches);   // [attributes]
        AllocProbe2("alloc.sv.imesh");
        ShadowGpuInst(lvp, cam);   // [wyrdmark-gpuinst] the pools' casters of this view (_giView)
        AllocProbe2("alloc.sv.gpuinst");
        if (batches)
        {
            RenderStats.Lane = "shadow.autobatch";
            DrawShadowBatches(lvp);
        }   // [batching]
        RenderStats.Lane = "";
        ResetFrontFace();
    }

    /// <summary>Shadow-pass culling for one material (three.js <c>shadowSide</c>): back faces by default (the
    /// pass culls front faces), front faces for a Back-side material, both for double-sided ones.</summary>
    private void ShadowCull(Material mat)
    {
        int faces = mat.ShadowFaces;
        if (faces == 2)
        {
            _gl.Disable(EnableCap.CullFace);
            return;
        }
        _gl.Enable(EnableCap.CullFace);
        bool cullBack = faces == 1;
        if (cullBack != _shadowCullBack)
        {
            _gl.CullFace(cullBack ? TriangleFace.Back : TriangleFace.Front);
            _shadowCullBack = cullBack;
        }
    }

    // Global (every renderer, Snapshot's included): a shadow program's frame stamp must never match a
    // pass of another renderer that bound a different light matrix.
    private static int _shadowPass;

    /// <summary>Use a material's own shadow program; bind its frame uniforms once per pass.</summary>
    private void BindShadowVariant(ShadowVariantShader s, ref Shader? bound, in Matrix4x4 lightViewProj, Camera cam)
    {
        if (ReferenceEquals(bound, s))
            return;
        s.Use();
        bound = s;
        if (s.FrameStamp == _shadowPass)
            return;
        s.FrameStamp = _shadowPass;
        s.SetFrame(lightViewProj, cam.ViewMatrix, cam.Position);
    }

    /// <summary>Skinned meshes. Grouped by shader like the static lane, but each draw also binds
    /// its skeleton's joint palette. The palette is computed on the <see cref="Skin"/> and is
    /// frame-guarded, so a character split across several materials pays for it once.</summary>
    private void DrawSkinned(in FrameParams frame)
    {
        if (_visibleSkinned.Count == 0)
            return;

        SkinnedMeshShader? bound = null;
        foreach (var (world, smc) in _visibleSkinned)
        {
            if (!smc.Material.ColorWrite && !smc.Material.WritesDepth)
                continue;   // shadow-only material: writes neither colour nor depth in the colour pass
            if (_cutPhase != 0 && !PhaseOk(smc.Material))
                continue;   // [malleus-perf2] cutout-last
            var shader = SkinnedShaderFor(smc.Material);
            if (!ReferenceEquals(shader, bound))
            {
                shader.Use();
                shader.SetFrame(frame);
                bound = shader;
            }

            ApplyState(smc.Material);
            FrontFaceFor(world);

            smc.Skin.UpdatePalette(world, _frame);
            BindPalette(shader, smc);   // [materials] joint buffer

            var nrm = Matrix4x4.Invert(world, out var inv) ? Matrix4x4.Transpose(inv) : world;
            shader.SetObject(world, nrm, smc.Material);
            if (smc.ReceiveShadows is bool recv && recv != smc.Material.ReceiveShadows)
                shader.SetUniform("u_matFlags", SurfaceGlsl.MaterialFlags(smc.Material, recv));
            DrawSided(smc.Mesh, smc.Material);
        }
    }

    /// <summary>
    /// Alpha-blended geometry, after everything opaque, sorted far-to-near, with depth WRITES off.
    ///
    /// <para>All three matter. Drawing after opaque means transparent surfaces composite over a
    /// finished background. Sorting far-to-near makes overlapping panes blend in the right order —
    /// unsorted, the result depends on which happened to be drawn first, so the same two panes look
    /// different from either side. And leaving depth writes on would let the nearest transparent
    /// surface reject everything behind it, which is exactly the bug where water hides the sea
    /// floor.</para>
    ///
    /// <para>No instancing here: a batch draws in one call and therefore in one order, which is the
    /// opposite of what sorting needs.</para>
    /// </summary>
    // ── [three] mirrored transforms (WorldEnvironment.FlipMirrored) ─────────────────────────────────────────────────────
    private bool _mirrorAware, _frontCW;
    private bool Mirrored(in Matrix4x4 world) => _mirrorAware && world.GetDeterminant() < 0f;
    /// <summary>glFrontFace for one draw: clockwise for a mirrored world matrix (three's setFlipSided).</summary>
    private void FrontFaceFor(in Matrix4x4 world)
    {
        if (!_mirrorAware)
            return;
        bool cw = world.GetDeterminant() < 0f;
        if (cw == _frontCW)
            return;
        _gl.FrontFace(cw ? FrontFaceDirection.CW : FrontFaceDirection.Ccw);
        _frontCW = cw;
    }
    private void ResetFrontFace()
    {
        if (!_frontCW)
            return;
        _gl.FrontFace(FrontFaceDirection.Ccw);
        _frontCW = false;
    }

    // ── [three] three.js render-list order (TransparencySettings.ThreeOrder) ────────────────────────────────────────────
    private readonly List<MeshComponent?> _queueComps = new();
    /// <summary>[three] The component behind the draw being bound (three-order passes): its <c>Tag</c> lets a layered
    /// renderer bind its own exact per-object matrices. Null outside those draws.</summary>
    internal static object? CurrentTag;
    private readonly List<TransparentDraw> _threeOpaque = new();
    private Matrix4x4 _threeVP;
    private int _threeSeq;
    private bool _threeOrderActive;

    /// <summary>NDC z of a world point (three: <c>_vector4.applyMatrix4(projScreenMatrix)</c>, perspective divide).</summary>
    private float ThreeZ(Vector3 worldCentre)
    {
        var c = Vector4.Transform(new Vector4(worldCentre, 1f), _threeVP);
        return c.W != 0 ? c.Z / c.W : c.Z;
    }

    private void AddThree(TransparentDraw d, Vector3 worldCentre, int objId, int variant)
    {
        d.MatId = d.Mat.SortId;
        d.ObjId = objId;
        d.Variant = variant;
        d.Seq = _threeSeq++;
        d.Z = ThreeZ(worldCentre);
        if (d.Mat.IsTransparent)
            _transparent.Add(d);
        else
            _threeOpaque.Add(d);
    }

    private static Vector3 Centre(Mesh mesh, in Matrix4x4 world) => Vector3.Transform((mesh.BoundsMin + mesh.BoundsMax) * 0.5f, world);

    /// <summary>three's projectObject: every visible draw becomes one render item, opaque or transparent, keyed like three
    /// (the engine's batching / lanes are bypassed so the draw order is three's).</summary>
    private void BuildThreeLists(in Frustum camFrustum, Camera cam, int vw, int vh)
    {
        _threeOrderActive = true;
        _threeVP = View(cam) * Projection(cam, vw, vh);
        _threeSeq = 0;
        _threeOpaque.Clear();
        _transparent.Clear();
        _visible.Clear();
        _orderedOpaque.Clear();
        _recvOverride.Clear();
        _visibleSkinned.Clear();
        _threeViewForItems = View(cam);
        int touched0 = Planner.Touched.Count;
        for (int i = 0; i < _queue.Count; i++)
        {
            var r = _queue[i];
            var qc = _queueComps[i];
            var ab = _autoBatch ? RegisterColorCandidate(qc, r.mesh, r.mat, r.world, null, qc?.Tag) : null;   // [batching] before culling
            if (!InView(camFrustum, r.mesh, r.world))
                continue;
            AddThree(new TransparentDraw { World = r.world, Mesh = r.mesh, Mat = r.mat, Recv = -1, Tag = qc?.Tag, Src = qc, AB = ab }, Centre(r.mesh, r.world), qc?.SortId ?? 0, 0);
        }
        foreach (var r in _queueFlags)
        {
            if (!InView(camFrustum, r.mesh, r.world))
                continue;
            bool overrides = r.recv != r.mat.ReceiveShadows;
            AddThree(new TransparentDraw { World = r.world, Mesh = r.mesh, Mat = r.mat, Recv = (sbyte)(overrides ? (r.recv ? 1 : 0) : -1) },
                     Centre(r.mesh, r.world), 0, 0);
        }
        foreach (var (world, smc) in _skinned)
        {
            if (!InView(camFrustum, smc.Mesh, world, pad: 0.5f))
                continue;
            AddThree(new TransparentDraw { World = world, Mesh = smc.Mesh, Mat = smc.Material, Skin = smc, Recv = (sbyte)(smc.ReceiveShadows is bool sr ? (sr ? 1 : 0) : -1), Tag = smc.Tag },
                     Centre(smc.Mesh, world), smc.SortId, 1);
        }
        foreach (var (world, c) in _instComps)
        {
            if (c.Count <= 0)
                continue;   // [malleus-flora] shadow-only caster
            var ab = _autoBatch ? RegisterColorCandidate(c, c.Mesh, c.Material, world, c, c.Tag) : null;   // [batching]
            if (!ComponentInView(camFrustum, c))
                continue;
            var centre = c.SortCentre is { } sc ? Vector3.Transform(sc, world) : c.HasBounds ? (c.WorldBounds.Min + c.WorldBounds.Max) * 0.5f : world.Translation;
            AddThree(new TransparentDraw { World = world, Mesh = c.Mesh, Mat = c.Material, Recv = -1, Instances = c, Src = c, AB = ab }, centre, c.SortId, 2);
        }
        if (_autoBatch)
            Planner.Validate(touched0);
        _threeOpaque.Sort(ThreeOpaqueOrder);
    }

    /// <summary>three's painterSortStable: renderOrder, material id, variant, z ascending, id (+ push order: JS sort is stable).</summary>
    private static readonly Comparison<TransparentDraw> ThreeOpaqueOrder = static (a, b) =>
        a.Mat.RenderOrder != b.Mat.RenderOrder ? a.Mat.RenderOrder.CompareTo(b.Mat.RenderOrder)
        : a.MatId != b.MatId ? a.MatId.CompareTo(b.MatId)
        : a.Variant != b.Variant ? a.Variant.CompareTo(b.Variant)
        : a.Z != b.Z ? a.Z.CompareTo(b.Z)
        : a.ObjId != b.ObjId ? a.ObjId.CompareTo(b.ObjId)
        : a.Seq.CompareTo(b.Seq);

    /// <summary>three's reversePainterSortStable: renderOrder, z descending, id (+ push order).</summary>
    private static readonly Comparison<TransparentDraw> ThreeTransparentOrder = static (a, b) =>
        a.Mat.RenderOrder != b.Mat.RenderOrder ? a.Mat.RenderOrder.CompareTo(b.Mat.RenderOrder)
        : a.Z != b.Z ? b.Z.CompareTo(a.Z)
        : a.ObjId != b.ObjId ? a.ObjId.CompareTo(b.ObjId)
        : a.Seq.CompareTo(b.Seq);

    // [wyrdmark-fp-look] Material.BeforeOpaqueGrab: the transparent draws that belong to the world image (three.js main-scene
    // transparents under WYRDMARK's post chain: the DOF blurs the world and its fx scene draws sharp on top). They leave the
    // transparent lane and draw — in its order — at the end of the opaque world, before the opaque grab / resolve, so the grab
    // (the DOF's source, refraction) holds them. Allocation-free; one pass over the list when none is flagged.
    private readonly List<TransparentDraw> _worldLayer = new();
    private void DrawWorldLayerTransparent(in FrameParams frame)
    {
        int n = _transparent.Count, keep = 0;
        _worldLayer.Clear();
        for (int i = 0; i < n; i++)
        {
            var t = _transparent[i];
            if (t.Mat.BeforeOpaqueGrab && t.Prim == null)
                _worldLayer.Add(t);
            else
                _transparent[keep++] = t;
        }
        if (_worldLayer.Count == 0)
            return;
        _transparent.RemoveRange(keep, n - keep);
        if (_threeOrderActive)
            _worldLayer.Sort(ThreeTransparentOrder);
        else
            _worldLayer.Sort(static (a, b) => a.Mat.RenderOrder != b.Mat.RenderOrder
            ? a.Mat.RenderOrder.CompareTo(b.Mat.RenderOrder) : b.Depth.CompareTo(a.Depth));
        RestoreCullFace();
        _gl.DepthMask(false);
        DrawEntries(_worldLayer, frame);
        _worldLayer.Clear();
    }

    private void DrawTransparent(in FrameParams frame)
    {
        if (_transparent.Count == 0)
            return;

        // Far to near, with RenderOrder as an explicit override (higher draws later).
        if (_threeOrderActive)
            _transparent.Sort(ThreeTransparentOrder);
        else
            _transparent.Sort(static (a, b) => a.Mat.RenderOrder != b.Mat.RenderOrder
            ? a.Mat.RenderOrder.CompareTo(b.Mat.RenderOrder) : b.Depth.CompareTo(a.Depth));

        _gl.DepthMask(false);
        DrawEntries(_transparent, frame);
    }

    /// <summary>Draw sorted entries one by one (statics, skinned with their palette, instanced components), with each
    /// material's own state.</summary>
    private void DrawEntries(List<TransparentDraw> entries, in FrameParams frame)
    {
        if (entries.Count == 0)
            return;
        MeshShader? bound = null;
        InstancedMeshShader? boundInst = null;
        for (int i = 0; i < entries.Count; i++)
            DrawEntry(entries[i], frame, ref bound, ref boundInst);
        RestoreState();
    }

    /// <summary>One sorted entry: a static, skinned (joint palette) or instanced-component draw with its material's state.</summary>
    private bool _laneOpaque;
    private void DrawEntry(in TransparentDraw t, in FrameParams frame, ref MeshShader? bound, ref InstancedMeshShader? boundInst)
    {
        RenderStats.Lane = _laneOpaque ? (t.Instances != null ? "opaque.imesh" : t.Skin != null ? "opaque.skinned" : "opaque.single")
                                       : (t.Instances != null ? "transparent.imesh" : t.Skin != null ? "transparent.skinned" : "transparent.single");
        var mat = t.Mat;
        var world = t.World;
        if (t.Prim is { } prim)   // [materials]
        {
            PrimShader? pb = null;
            DrawPrim(prim, world, frame, ref pb);
            bound = null;
            boundInst = null;
            return;
        }
        FrontFaceFor(world);
        if (t.Instances is { } imc)   // [attributes] an InstancedMeshComponent, in sorted order
        {
            DrawComponent(imc, frame, ref boundInst);
            bound = null;
            return;
        }
        boundInst = null;
        MeshShader shader = t.Skin != null ? SkinnedShaderFor(mat) : ShaderFor(mat);
        if (!ReferenceEquals(shader, bound))
        {
            shader.Use();
            shader.SetFrame(frame);
            bound = shader;
        }

        // Culling, depth test/write and the blend function (alpha vs additive) per material.
        ApplyState(mat);

        if (t.Skin is { } smc)
        {
            // A skinned entry (Transparency.SortSkinned): its joint palette, then the same draw.
            smc.Skin.UpdatePalette(world, _frame);
            BindPalette(shader, smc);   // [materials]
        }
        var nrm = Matrix4x4.Invert(world, out var inv) ? Matrix4x4.Transpose(inv) : world;
        CurrentTag = t.Tag;
        shader.SetObject(world, nrm, mat);
        CurrentTag = null;
        if (t.Recv >= 0)
            shader.SetUniform("u_matFlags", SurfaceGlsl.MaterialFlags(mat, t.Recv == 1));
        DrawSided(t.Mesh, mat);
    }

    // ── [three] opaque pass in three's order, keeping the engine's automatic instancing inside each material run ──
    private readonly Dictionary<(Mesh, Material), List<Matrix4x4>> _runGroups = new();
    private readonly List<(Mesh, Material)> _runKeys = new();

    /// <summary>The sorted opaque list. Entries sharing renderOrder + material id form a run (three draws them back to back);
    /// within a run, 4+ copies of one (mesh, engine material) draw as one instanced batch at the first copy's place — only
    /// same-material ties change order, and those draw the same surface.</summary>
    private void DrawThreeOpaque(in FrameParams frame, bool instancing)
    {
        var list = _threeOpaque;
        if (list.Count == 0)
            return;
        MeshShader? bound = null;
        InstancedMeshShader? boundInst = null;
        int i = 0;
        while (i < list.Count)
        {
            var a = list[i];
            int j = i + 1;
            while (j < list.Count && list[j].MatId == a.MatId && list[j].Mat.RenderOrder == a.Mat.RenderOrder)
                j++;
            if (_autoBatch)
            {
                // [batching] consecutive entries of one automatic batch draw as that batch (in this order); the rest one by one
                int k = i;
                while (k < j)
                {
                    var ab = list[k].AB;
                    if (ab == null)
                    {
                        DrawEntry(list[k], frame, ref bound, ref boundInst);
                        k++;
                        continue;
                    }
                    int e = k + 1;
                    while (e < j && ReferenceEquals(list[e].AB, ab))
                        e++;
                    DrawColorSegment(ab, list, k, e, frame, ref bound, ref boundInst);
                    k = e;
                }
                i = j;
                continue;
            }
            if (!instancing || j - i < InstanceThreshold)
            {
                for (int k = i; k < j; k++)
                    DrawEntry(list[k], frame, ref bound, ref boundInst);
                i = j;
                continue;
            }
            // group the run's plain statics by (mesh, material)
            foreach (var l in _runGroups.Values)
                l.Clear();
            _runKeys.Clear();
            for (int k = i; k < j; k++)
            {
                var t = list[k];
                if (t.Skin != null || t.Instances != null || t.Recv >= 0 || t.Mesh.InstanceCount >= 0 || Mirrored(t.World))
                    continue;
                var key = (t.Mesh, t.Mat);
                if (!_runGroups.TryGetValue(key, out var xf))
                    _runGroups[key] = xf = new List<Matrix4x4>();
                if (xf.Count == 0)
                    _runKeys.Add(key);
                xf.Add(t.World);
            }
            for (int k = i; k < j; k++)
            {
                var t = list[k];
                var key = (t.Mesh, t.Mat);
                if (t.Skin == null && t.Instances == null && t.Recv < 0 && t.Mesh.InstanceCount < 0 && !Mirrored(t.World)
                    && _runGroups.TryGetValue(key, out var xf) && xf.Count >= InstanceThreshold && InstancedShaderFor(t.Mat) is { } ish)
                {
                    if (_runDrawn.Add(key))   // the first copy of the run draws them all
                    {
                        RenderStats.Lane = "opaque.batch";
                        ResetFrontFace();
                        UploadInstances(t.Mesh, xf);
                        ish.Use();
                        ish.SetFrame(frame);
                        bound = null;
                        boundInst = null;
                        ApplyState(t.Mat);
                        ish.SetMaterial(t.Mat);
                        t.Mesh.DrawInstanced(xf.Count);
                    }
                    continue;
                }
                DrawEntry(t, frame, ref bound, ref boundInst);
            }
            _runDrawn.Clear();
            i = j;
        }
        RestoreState();
    }
    private readonly HashSet<(Mesh, Material)> _runDrawn = new();

    // Camera-facing sprites, drawn after the meshes: depth-tested (so they hide behind geometry)
    // but not depth-writing (so overlapping billboards blend), never culled.
    private void DrawBillboards(in FrameParams frame, Camera cam)
    {
        if (_billboards.Count == 0)
            return;

        var fwd = Vector3.Normalize(cam.Target - cam.Position);
        var right = Vector3.Normalize(Vector3.Cross(fwd, cam.Up));
        var up = Vector3.Cross(right, fwd);

        _gl.Enable(EnableCap.DepthTest);
        _gl.DepthMask(false);
        _gl.Disable(EnableCap.CullFace);

        _billboard.Use();
        _billboard.SetUniform("u_proj", frame.Proj);
        _billboard.SetUniform("u_view", frame.View);
        _billboard.SetUniform("u_camRight", right);
        _billboard.SetUniform("u_camUp", up);

        foreach (var (anchor, bb) in _billboards)
        {
            _billboard.SetUniform("u_worldPos", anchor);
            _billboard.SetUniform("u_size", new Vector2(bb.Width, bb.Height));
            _billboard.SetUniform("u_color", bb.Material.ColorLinear);
            if (bb.Material.DiffuseTexture != null)
            {
                bb.Material.DiffuseTexture.Activate(0);
                _billboard.SetUniform("u_diffuse", 0);
            }
            _quad.Draw();
        }

        _gl.DepthMask(true);
    }

    // Single walk: mesh components → draw queue, light components → light array.
    // [pipeline] Returns the union of the subtree's layers (recorded for the frame's later passes, see LayerStamp).
    private uint Collect(SimObject o, Vector3 camPos)
    {
        // Hidden subtrees cost one test, not a walk. Lights inside them go too, which is what you
        // want — a hidden lamp shouldn't still light the room.
        if (!o.Visible)
            return 0;
        if (SkipNodes != null && SkipNodes.IsMatch(o.Name))
            return 0;   // [malleus-perf2] BDV_SKIP_NODES (measurement only)
        // [pipeline] a view pass of this frame (no light walk) skips subtrees without any of its layers
        if (PruneStamp != 0 && o._layerStamp == PruneStamp && (o._subtreeLayers & _layerMask) == 0)
            return 0;
        bool drawn = (o.Layers & _layerMask) != 0;

        var comps = o.Components;
        for (int i = 0; i < comps.Count; i++)
        {
            if (!drawn && comps[i] is not LightComponent)
                continue;   // [pipeline] another layer (lights light every layer)
            switch (comps[i])
            {
                case MeshComponent mc:
                    if (TrackMotion && !_collectingOverlay)
                        NoteMotion(mc, o.BakedWorldMatrix);   // [upscale]
                    if (_collectingOverlay)
                        _overlayQueue.Add((o.BakedWorldMatrix, mc.Mesh, mc.Material));
                    else if (RenderCensus.SkipActive && CensusSkips(mc))
                        break;   // [malleus-perf2] BDV_CENSUS_SKIP (measurement only)
                    else if (_sm && StaticMergeOffer(o, mc, o.BakedWorldMatrix, mc.CastShadows ?? mc.Material.CastShadows, mc.ReceiveShadows ?? mc.Material.ReceiveShadows,
                                                     mc.CastShadows != null || mc.ReceiveShadows != null))
                        break;   // [malleus-perf2] static merging (opt-in)
                    else if (mc.CastShadows == null && mc.ReceiveShadows == null)
                    {
                        if (_gsCollect && GpuCollect(mc, o.BakedWorldMatrix))   // [wave 3 perf] the GPU scene (WebGPU)
                        {
                            if (_census)
                                CensusAdd(o, "gpuscene", o.BakedWorldMatrix, mc.Mesh, mc.Material, mc.Material.CastShadows, mc);   // [malleus-perf2]
                            break;
                        }
                        _queue.Add((o.BakedWorldMatrix, mc.Mesh, mc.Material));
                        _queueComps.Add(mc);
                        if (_census)
                            CensusAdd(o, "cpu", o.BakedWorldMatrix, mc.Mesh, mc.Material, mc.Material.CastShadows, mc);   // [malleus-perf2]
                    }
                    else
                    {
                        // [malleus-perf2] (WorldEnvironment.GpuSceneShadowOverrides) a component that overrides only how it CASTS (its receive
                        // flag is the material's) draws exactly like a plain one: the GPU scene takes it, with its cast flag per record
                        if (_gsOverrides && _gsCollect && (mc.ReceiveShadows ?? mc.Material.ReceiveShadows) == mc.Material.ReceiveShadows
                            && GpuOverrideOk(mc.Material, mc.CastShadows ?? mc.Material.CastShadows)
                            && GpuCollect(mc, o.BakedWorldMatrix, mc.CastShadows ?? mc.Material.CastShadows))
                        {
                            if (_census)
                                CensusAdd(o, "gpuscene", o.BakedWorldMatrix, mc.Mesh, mc.Material, mc.CastShadows ?? mc.Material.CastShadows, mc);
                            break;
                        }
                        _queueFlags.Add((o.BakedWorldMatrix, mc.Mesh, mc.Material,
                                          mc.CastShadows ?? mc.Material.CastShadows, mc.ReceiveShadows ?? mc.Material.ReceiveShadows));
                        _queueFlagComps.Add(mc);   // [malleus-perf2]
                        if (_census)
                            CensusAdd(o, "cpu.flags", o.BakedWorldMatrix, mc.Mesh, mc.Material, mc.CastShadows ?? mc.Material.CastShadows, mc);   // [malleus-perf2]
                    }
                    break;
                case LodComponent lod:
                    {
                        // Resolve the level here and push the result as an ordinary draw, so frustum
                        // culling, instancing, transparency and shadows all work on it unchanged — and
                        // every instance that picked the same level batches into one call.
                        var world = o.BakedWorldMatrix;
                        float dist = Vector3.Distance(camPos, world.Translation);
                        float scale = MathF.Max(new Vector3(world.M11, world.M12, world.M13).Length(), 1e-4f);
                        if (lod.Select(dist, scale, out var lodMesh, out var lodMat))
                        {
                            if (RenderCensus.SkipActive && CensusSkips(lod))
                                break;   // [malleus-perf2]
                            _queue.Add((world, lodMesh, lodMat));
                            _queueComps.Add(null);
                            if (_census)
                                CensusAdd(o, "cpu.lod", world, lodMesh, lodMat, lodMat.CastShadows, lod);   // [malleus-perf2]
                        }
                        break;
                    }
                case SkinnedMeshComponent smc:
                    if (_collectingOverlay)
                        _overlaySkinned.Add((o.BakedWorldMatrix, smc));
                    else if (RenderCensus.SkipActive && CensusSkips(smc))
                        break;   // [malleus-perf2]
                    else
                    {
                        _skinned.Add((o.BakedWorldMatrix, smc));
                        if (_census)
                            CensusAdd(o, "skinned", o.BakedWorldMatrix, smc.Mesh, smc.Material, smc.CastShadows ?? smc.Material.CastShadows, smc, smc: smc);   // [malleus-perf2]
                    }
                    break;
                case InstancePool ip when !_collectingOverlay:   // [wyrdmark-gpuinst] GPU-driven instance pools
                    if (ip.Visible && ip.InstanceCount > 0)
                        _pools.Add(ip);
                    break;
                case InstancedMeshComponent imc when !_collectingOverlay:   // [attributes]
                    if (imc.Count > 0 || imc.ShadowInstances > 0)
                    {
                        _instComps.Add((o.WorldMatrix, imc));   // [malleus-flora] shadow-only casters
                        if (_census)
                            CensusAdd(o, "imesh", o.WorldMatrix, imc.Mesh, imc.Material, imc.Material.CastShadows, imc, imc: imc);   // [malleus-perf2]
                    }
                    break;
                case LightComponent lc when !_collectingOverlay && SharedFrame == null:
                    _lightCandidates.Add((lc, o.BakedWorldMatrix, 0f));
                    break;
                case ParticleSystem3D ps when !_collectingOverlay:
                    _particleSystems.Add((ps, 0f));
                    break;
                case BillboardComponent bb when !_collectingOverlay:
                    _billboards.Add((o.BakedWorldMatrix.Translation + bb.Offset, bb));
                    break;
                case PrimitiveComponent pc when !_collectingOverlay:   // [materials] points / lines / sprites
                    if (pc.HasContent && pc.Material != null)
                        _prims.Add((o.BakedWorldMatrix, pc));
                    break;
            }
        }
        uint acc = o.Layers;
        var ch = o.Children;
        for (int i = 0; i < ch.Count; i++)
            acc |= Collect(ch[i], camPos);
        if (RecordStamp != 0)
        {
            o._subtreeLayers = acc;
            o._layerStamp = RecordStamp;
        }   // [pipeline]
        return acc;
    }

    /// <summary>Frustum test for one mesh under one transform. <paramref name="pad"/> grows the
    /// bounds by a fraction of their own size — used for skinned meshes, whose stored bounds are
    /// the BIND pose and so understate a limb mid-animation.</summary>
    private bool InView(in Frustum f, Mesh mesh, in Matrix4x4 world, float pad = 0f)
    {
        if (!_cullingEnabled || !mesh.FrustumCulled)
            return true;   // [attributes] FrustumCulled = false never culls
        var b = Frustum.TransformBounds(new Bounds(mesh.BoundsMin, mesh.BoundsMax), world);
        if (pad > 0f)
            b = b.Expanded(b.Size.Length() * pad);
        return f.Intersects(b);
    }

    private bool _cullingEnabled;
    private bool _laneT;   // [malleus-perf2] BDV_GPUTIME=3: this render times its lanes
    /// <summary>[malleus-perf2] Solid program variants (SurfaceFrame.SolidBit): a material that never cuts draws with a program
    /// compiled without the alpha-cutoff discard. <c>BDV_SOLID_PROGRAMS=0</c> off.</summary>
    internal static readonly bool SolidProgramsEnv = Environment.GetEnvironmentVariable("BDV_SOLID_PROGRAMS") is not ("0" or "depth");
    /// <summary>[malleus-perf2] Solid depth programs (casters that never cut): <c>BDV_SOLID_PROGRAMS=0|color</c> off.</summary>
    internal static readonly bool SolidDepthEnv = Environment.GetEnvironmentVariable("BDV_SOLID_PROGRAMS") is not ("0" or "color");
    internal static bool? SolidAB, SolidDepthAB;
    /// <summary>[perf] In Pass 2b of the cutout depth pre-pass, optionally strip <c>u_alphaCutoff</c> discard (SolidBit) when
    /// <c>BDV_CUTOUT_PREPASS_SOLID=1</c> (testing whether Apple TBDR benefits further when Pass 2b has no discard).</summary>
    private static readonly bool CutoutPrePassSolid = Environment.GetEnvironmentVariable("BDV_CUTOUT_PREPASS_SOLID") == "1";
    private int Fk(Material m) => (SolidAB ?? SolidProgramsEnv) && (m.EffectiveCutoff <= 0f || (CutoutPrePassSolid && _cutPrePass == 2 && PrePassEligible(m))) ? _fk + SurfaceFrame.SolidBit : _fk;
    /// <summary>[malleus-perf2] The GPU scene takes components with a cast-shadow override (WorldEnvironment.GpuSceneShadowOverrides).</summary>
    private bool _gsOverrides;
    internal static readonly bool? GpuSceneOverridesEnv = Environment.GetEnvironmentVariable("BDV_GPUSCENE_OVERRIDES") switch { "0" => false, "1" => true, _ => null };
    internal static bool? GpuOverridesAB;
    internal static bool GpuOverridesCurrent;
    /// <summary>A record of this material may cast (or not) on its own: a custom non-MeshShader program without a shadow variant can't cast from the GPU scene.</summary>
    private static bool GpuOverrideOk(Material mat, bool casts)
        => !casts || mat.CastShadows || mat.CustomShader == null || mat.CustomShader is MeshShader || ShadowShaderFor(mat, SurfaceVariant.Instanced) != null;
    /// <summary>[malleus-perf2] Cutout-last phase of the native opaque lanes: 0 = everything, 1 = solid draws only, 2 = alpha-tested only.</summary>
    private int _cutPhase;
    /// <summary>[perf] Cutout depth pre-pass phase inside <c>_cutPhase == 2</c>: 0 = off, 1 = depth pre-pass, 2 = equal-Z colour pass.</summary>
    private int _cutPrePass;
    internal static bool CutoutPrePassEnabled = Environment.GetEnvironmentVariable("BDV_CUTOUT_PREPASS") != "0";
    internal static bool? CutoutPrePassAB;
    internal static readonly bool? CutoutLastEnv = Environment.GetEnvironmentVariable("BDV_CUTOUT_LAST") switch { "0" => false, "1" => true, _ => null };
    /// <summary>[malleus-perf2] RenderAB's flip (null = as configured) and the configured value of the last render.</summary>
    internal static bool? CutoutLastAB;
    internal static bool CutoutLastCurrent;
    /// <summary>[malleus-perf2] The material's fragments can be discarded (alpha test, a hook that discards).</summary>
    private static bool Discards(Material m) => m.EffectiveCutoff > 0f || (m.SurfaceHook?.Discards ?? false);
    /// <summary>[perf] Sample count of the current colour/depth target (set by <see cref="FramePipeline"/>; 1 = single-sampled,
    /// where <see cref="Material.AlphaToCoverage"/> is a hardware no-op so cutout pre-pass is exact for A2C foliage too).</summary>
    internal int TargetSamples = 1;
    private bool PrePassEligible(Material m)
        => m.CustomShader == null && !m.IsTransparent && m.DepthTest && m.WritesDepth && m.ColorWrite
           && (!m.AlphaToCoverage || TargetSamples <= 1) && m.DepthFunc == DepthCompare.LessEqual && m.Shading != MaterialShading.Unlit;
    private bool PhaseOk(Material m) => _cutPrePass == 1 ? (Discards(m) && PrePassEligible(m)) : ((_cutPhase == 2) == Discards(m));

    private void DrawCutoutLanes(in FrameParams frame, in Frustum camFrustum, Camera cam)
    {
        DrawGpuSceneOpaque(frame);
        DrawInstancedBatches(frame);
        DrawSingles(frame);
        DrawReceiveOverrides(frame);
        DrawInstancedComponents(frame, camFrustum, cam);
        DrawGpuInstOpaque(frame);   // [wyrdmark-gpuinst]
        if (_laneT)
            Graphics.GpuPassTimes.Lane(_cutPrePass == 1 ? "world: cutout prepass skinned" : "world: cutout colour skinned");
        DrawSkinned(frame);
    }
    private bool _passLab;   // [malleus-perf2] BDV_GPU_PASSES: this render labels its passes
    /// <summary>[malleus-perf2] <c>BDV_SKIP_NODES=regex</c> (measurement only): scene nodes whose name matches are left out of
    /// every render with their subtrees (colour, shadows, lights) — the marginal cost of a category.</summary>
    private static readonly System.Text.RegularExpressions.Regex? SkipNodes =
        Environment.GetEnvironmentVariable("BDV_SKIP_NODES") is { Length: > 0 } sn ? new System.Text.RegularExpressions.Regex(sn) : null;

    private static GpuLight ToGpu(LightComponent lc, in Matrix4x4 world)
    {
        float half = MathF.Max(lc.SpotAngle, 0.1f) * 0.5f * MathF.PI / 180f;
        float inner = half * (1f - Math.Clamp(lc.SpotPenumbra, 0f, 1f));
        // A spot's direction follows its node's rotation, so parenting a spot to a hand or a
        // camera aims it like a torch.
        var dir = lc.Type == LightType.Spot ? Vector3.Normalize(Vector3.TransformNormal(lc.Direction, world)) : Vector3.Zero;
        // [materials] source radius rides in the direction's length (the shaders normalise it): |dir| = 1 + r (spot), r + 1 along X (point)
        if (lc.SourceRadius > 0f && lc.Type != LightType.Directional)
            dir = (lc.Type == LightType.Spot ? dir : Vector3.UnitX) * (1f + lc.SourceRadius);
        return new GpuLight
        {
            Type = lc.Type switch { LightType.Point => 1, LightType.Spot => 2, _ => 0 },
            Vec = lc.Type == LightType.Directional ? Vector3.Normalize(-lc.Direction) : world.Translation,
            Color = lc.Color * lc.Intensity,
            Range = lc.Range,
            Decay = lc.Falloff == LightFalloff.Physical ? MathF.Max(0.51f, lc.Decay) : 0f,   // [malleus-kernel] LightComponent.Decay
            Dir = dir,
            Cone = new Vector2(MathF.Cos(half), MathF.Cos(inner)),
        };
    }

    // ── [attributes] explicit instancing lane ────────────────────────────────────────────────────────────────────

    /// <summary>Instanced program for an InstancedMeshComponent: a custom shader's explicit-instancing variant first
    /// (three.js ShaderMaterials only instance on InstancedMesh), then the usual instanced variant.</summary>
    private InstancedMeshShader? ComponentShaderFor(Material m)
        => (m.CustomShader as IExplicitInstancing)?.ExplicitInstancedVariant ?? InstancedShaderFor(m);

    private bool ComponentInView(in Frustum f, InstancedMeshComponent c)
        => !_cullingEnabled || !c.FrustumCulled
           || (c.CullBounds is { } cb ? f.Intersects(cb)   // [wyrdmark-terrain] shader-placed instances: their own bounds
               : !c.Mesh.FrustumCulled || (c.HasBounds && f.Intersects(c.WorldBounds)));

    private readonly Dictionary<InstancedMeshShader, List<(Matrix4x4 world, InstancedMeshComponent comp)>> _instCompGroups = new();
    private readonly Dictionary<Shader, List<(Matrix4x4 world, InstancedMeshComponent comp, Mesh mesh, int count, ShadowVariantShader? custom)>> _instCompShadowGroups = new();

    private void DrawInstancedComponents(in FrameParams frame, in Frustum camFrustum, Camera cam)
    {
        if (_instComps.Count == 0)
            return;
        if (_laneT)
        {
            InstancedMeshShader? bound = null;
            foreach (var (world, c) in _instComps)
            {
                if (c.Count <= 0)
                    continue;   // [malleus-flora] shadow-only caster
                if (_cutPhase != 0 && !PhaseOk(c.Material))
                    continue;   // [malleus-perf2] cutout-last
                if (!ComponentInView(camFrustum, c))
                    continue;
                if (c.Material.IsTransparent)
                {
                    var centre = c.HasBounds ? (c.WorldBounds.Min + c.WorldBounds.Max) * 0.5f : world.Translation;
                    _transparent.Add(new TransparentDraw
                    {
                        World = world,
                        Mesh = c.Mesh,
                        Mat = c.Material,
                        Recv = -1,
                        Instances = c,
                        Depth = Vector3.DistanceSquared(cam.Position, centre)
                    });
                    continue;
                }
                FrontFaceFor(world);
                Graphics.GpuPassTimes.Lane("world: imesh " + CensusLabel(c));
                bound = null;   // [malleus-perf2] BDV_GPUTIME=3
                DrawComponent(c, frame, ref bound);
            }
            RestoreState();
            return;
        }
        // [perf] group visible opaque/cutout InstancedMeshComponents by shader (zero-alloc after warm-up) to eliminate redundant shader switches & SetFrame calls
        foreach (var list in _instCompGroups.Values)
            list.Clear();
        foreach (var (world, c) in _instComps)
        {
            if (c.Count <= 0)
                continue;   // [malleus-flora] shadow-only caster
            if (_cutPhase != 0 && !PhaseOk(c.Material))
                continue;   // [malleus-perf2] cutout-last
            if (!ComponentInView(camFrustum, c))
                continue;
            if (c.Material.IsTransparent)
            {
                // One entry of the sorted transparent pass (three sorts an InstancedMesh as one object, by the centre of
                // its instances' bounding sphere); DrawTransparent draws it with its instanced program.
                var centre = c.HasBounds ? (c.WorldBounds.Min + c.WorldBounds.Max) * 0.5f : world.Translation;
                _transparent.Add(new TransparentDraw
                {
                    World = world,
                    Mesh = c.Mesh,
                    Mat = c.Material,
                    Recv = -1,
                    Instances = c,
                    Depth = Vector3.DistanceSquared(cam.Position, centre)
                });
                continue;
            }
            var shader = ComponentShaderFor(c.Material);
            if (shader == null)
                continue;
            if (!_instCompGroups.TryGetValue(shader, out var list))
            {
                list = new();
                _instCompGroups[shader] = list;
            }
            list.Add((world, c));
        }
        foreach (var (shader, list) in _instCompGroups)
        {
            if (list.Count == 0)
                continue;
            shader.Use();
            shader.SetFrame(frame);
            for (int i = 0; i < list.Count; i++)
            {
                var (world, c) = list[i];
                FrontFaceFor(world);
                ApplyState(c.Material);
                shader.SetMaterial(c.Material);
                c.Bind();
                Mesh.ActiveInstanceSource = c;
                if (c.Material.TwoPassTransparent)
                {
                    ApplyState(c.Material, 1);
                    c.Mesh.DrawInstanced(c.Count);
                    ApplyState(c.Material, 2);
                    c.Mesh.DrawInstanced(c.Count);
                }
                else
                    c.Mesh.DrawInstanced(c.Count);
                Mesh.ActiveInstanceSource = null;
            }
        }
        RestoreState();
    }

    private void DrawComponent(InstancedMeshComponent c, in FrameParams frame, ref InstancedMeshShader? bound)
    {
        var shader = ComponentShaderFor(c.Material);
        if (shader == null)
            return;
        if (!ReferenceEquals(shader, bound))
        {
            shader.Use();
            shader.SetFrame(frame);
            bound = shader;
        }
        ApplyState(c.Material);
        shader.SetMaterial(c.Material);
        c.Bind();
        Mesh.ActiveInstanceSource = c;
        if (c.Material.TwoPassTransparent)   // three's two-pass transparent DoubleSide: back faces, then front faces
        {
            ApplyState(c.Material, 1);
            c.Mesh.DrawInstanced(c.Count);
            ApplyState(c.Material, 2);
            c.Mesh.DrawInstanced(c.Count);
        }
        else
            c.Mesh.DrawInstanced(c.Count);
        Mesh.ActiveInstanceSource = null;
    }

    private void ShadowInstancedComponents(in Frustum lightFrustum, in Matrix4x4 lvp, Camera cam, bool batches = true)
    {
        if (_instComps.Count == 0)
            return;
        // [perf] group visible shadow-casting InstancedMeshComponents by shader to minimise program switches & SetFrame calls
        foreach (var list in _instCompShadowGroups.Values)
            list.Clear();
        for (int ci = 0; ci < _instComps.Count; ci++)
        {
            var (world, c) = _instComps[ci];
            if (batches && _autoBatch && _compShadowDrawn[ci])
                continue;   // [batching]
            var mat = c.Material;
            int sn = c.ShadowInstancesFor(_csmPass);   // [malleus-flora] the shadow range ([malleus-fixes] per sun cascade)
            if (sn <= 0 || !mat.CastShadows || !ComponentInView(lightFrustum, c))
                continue;
            if (_shadowSel != 0 && !ShadowSelOk(c, world))
                continue;   // [malleus-perf2] the static-caster cache's halves
            var mesh = c.ShadowMeshFor(_csmPass);       // [malleus-fixes] shadow LOD in the far cascades
            var custom = ShadowShaderFor(mat, SurfaceVariant.Instanced);
            if (custom == null && mat.CustomShader != null && mat.CustomShader is not MeshShader)
                continue;
            Shader key = custom ?? (Shader)InstDepthFor(mat);
            if (!_instCompShadowGroups.TryGetValue(key, out var list))
            {
                list = new();
                _instCompShadowGroups[key] = list;
            }
            list.Add((world, c, mesh, sn, custom));
        }
        Shader? bound = null;
        foreach (var (shader, list) in _instCompShadowGroups)
        {
            if (list.Count == 0)
                continue;
            if (list[0].custom is { } custom)
            {
                BindShadowVariant(custom, ref bound, lvp, cam);
                for (int i = 0; i < list.Count; i++)
                {
                    var (world, c, mesh, sn, _) = list[i];
                    var mat = c.Material;
                    FrontFaceFor(world);
                    ShadowCull(mat);
                    custom.SetMaterial(mat);
                    if (ReferenceEquals(mesh, c.Mesh))
                        c.Bind();
                    else
                        c.BindOn(mesh);
                    Mesh.ActiveInstanceSource = c;
                    mesh.DrawInstanced(sn);
                    Mesh.ActiveInstanceSource = null;
                }
            }
            else
            {
                var idp = (InstancedDepthShader)shader;
                if (!ReferenceEquals(bound, idp))
                {
                    idp.Use();
                    idp.SetFrame(lvp);
                    bound = idp;
                }
                for (int i = 0; i < list.Count; i++)
                {
                    var (world, c, mesh, sn, _) = list[i];
                    var mat = c.Material;
                    FrontFaceFor(world);
                    ShadowCull(mat);
                    idp.SetMaterial(mat);
                    if (ReferenceEquals(mesh, c.Mesh))
                        c.Bind();
                    else
                        c.BindOn(mesh);
                    Mesh.ActiveInstanceSource = c;
                    mesh.DrawInstanced(sn);
                    Mesh.ActiveInstanceSource = null;
                }
            }
        }
    }

    public void Dispose()
    {
        DisposeMaterials();   // [materials] scene-colour capture, joint buffer, sprite VAO
        // [integration] the built-in surface programs are the process's (SurfacePrograms), shared with other renderers
        _depth.Dispose();
        _skinnedDepth.Dispose();
        _instDepth.Dispose();
        _depthSolid.Dispose();
        _skinnedDepthSolid.Dispose();
        _instDepthSolid.Dispose();   // [malleus-perf2]
        _sky.Dispose();
        if (_instanceVbo != 0)
            _gl.DeleteBuffer(_instanceVbo);
        DisposeBatches();   // [batching]
        DisposeGpuScene();  // [wave 3 perf]
        DisposeGpuInst();   // [wyrdmark-gpuinst]
        DisposeStaticMerge();   // [malleus-perf2]
        DisposeShadowCache();   // [malleus-perf2]
        if (!_borrowedMaps)   // [pipeline] a view renderer's maps belong to the world renderer
        {
            _shadowMap?.Dispose();
            _spotMaps?.Dispose();
        }
        DisposeShadowExtras();   // [shadows] (skips borrowed cascade / point maps)
        _billboard.Dispose();
        _particles.Dispose();
        _quad.Dispose();
    }
}
