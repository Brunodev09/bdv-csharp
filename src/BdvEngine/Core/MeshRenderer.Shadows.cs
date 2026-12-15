using System.Numerics;

namespace BdvEngine;

/// <summary>Which shadow view a depth pass renders (<see cref="MeshRenderer"/>.DrawShadowView).</summary>
internal enum ShadowViewKind
{
    /// <summary>The sun's single box map: GPU scene (compute-culled, static cache) and automatic batches.</summary>
    Sun,
    /// <summary>A spot light or a sun cascade: every lane culled on the CPU against the view's frustum.</summary>
    Light,
    /// <summary>A point-light cube face: only the light's candidates (gathered once per light by range).</summary>
    Point,
}

/// <summary>
/// [shadows] Cascaded sun shadows and point-light shadows (docs/native/shadows.md): fitting, staggering, the depth passes
/// and the per-frame shader parameters. The colour pass reads them through <see cref="FrameParams.Cascades"/> and
/// <see cref="FrameParams.PointShadows"/> (SurfaceGlsl.ShadowsGlsl).
/// </summary>
internal sealed partial class MeshRenderer
{
    private CascadedShadowMap? _csm;
    /// <summary>The cascade whose depth pass is drawing (−1 outside cascade passes): picks the GPU scene's output.</summary>
    private int _csmPass = -1;
    private readonly CascadeFrame _csmFrame = new();
    private int _csmCount;

    private PointShadowMaps? _pointMaps;
    private readonly PointShadow[] _pointInfo = new PointShadow[PointShadowMaps.MaxLights];
    private readonly (LightComponent lc, Matrix4x4 world, int index)[] _pointLights = new (LightComponent, Matrix4x4, int)[PointShadowMaps.MaxLights];
    private int _pointCount, _pointBudget;
    private Vector4 _pointParams;
    // the current light's candidate casters (by range), gathered once and tested per face
    private readonly List<(Matrix4x4 world, Mesh mesh, Material mat)> _ptCand = new();


    // ── ShadowStats: CPU time per frame always (two timestamps), GPU time through a ring of timer queries on request ──
    private long _shadowT0;
    private bool _shadowTimed, _shadowQueryOpen;
    private readonly uint[] _shadowQ = new uint[4];
    private readonly bool[] _shadowQPending = new bool[4];
    private int _shadowQNext;

    private void ShadowTimingBegin(bool any)
    {
        _shadowTimed = any;
        // [malleus-perf2] a renderer without shadow passes this frame (a camera pass, the view model, a reflection, a capture
        // — they borrow the world's maps) leaves the stats alone: it used to zero them after the world renderer wrote them, so
        // in a game ShadowStats.CpuMs read 0 and GpuMs never got its result read
        if (!any)
            return;
        _shadowT0 = System.Diagnostics.Stopwatch.GetTimestamp();
        if (!ShadowStats.GpuTiming || BdvEngine.Graphics.GpuPassTimes.On)
            return;
        // collect finished queries (results arrive a few frames late)
        for (int i = 0; i < _shadowQ.Length; i++)
        {
            if (!_shadowQPending[i])
                continue;
            _gl.GetQueryObject(_shadowQ[i], Silk.NET.OpenGL.QueryObjectParameterName.ResultAvailable, out int avail);
            if (avail == 0)
                continue;
            ulong ns;
            if (Gfx.Rhi is { } rhi)
                ns = rhi.GetQueryBusyNs(_shadowQ[i]);
            else
                _gl.GetQueryObject(_shadowQ[i], Silk.NET.OpenGL.QueryObjectParameterName.Result, out ns);
            if (ns > 0)
                ShadowStats.GpuMs = ns / 1e6;   // [malleus-perf2] (0: no result for that frame — keep the last one)
            _shadowQPending[i] = false;
        }
        int q = _shadowQNext;
        if (_shadowQPending[q])
            return;   // ring full: skip timing this frame
        if (_shadowQ[q] == 0)
            _shadowQ[q] = _gl.GenQuery();
        _gl.BeginQuery(Silk.NET.OpenGL.QueryTarget.TimeElapsed, _shadowQ[q]);
        _shadowQueryOpen = true;
    }

    private void ShadowTimingEnd()
    {
        if (!_shadowTimed)
            return;
        if (_shadowQueryOpen)
        {
            _gl.EndQuery(Silk.NET.OpenGL.QueryTarget.TimeElapsed);
            _shadowQPending[_shadowQNext] = true;
            _shadowQNext = (_shadowQNext + 1) % _shadowQ.Length;
            _shadowQueryOpen = false;
        }
        // [malleus-perf2] summed over the frame's renderers that drew shadow passes (a reflection's own passes add to the world's)
        double ms = System.Diagnostics.Stopwatch.GetElapsedTime(_shadowT0).TotalMilliseconds;
        if (ShadowStats.Frame != Engine.FramesRendered)
        {
            ShadowStats.Frame = Engine.FramesRendered;
            ShadowStats.CpuMs = ms;
        }
        else
            ShadowStats.CpuMs += ms;
        long bytes = (_csm?.Bytes ?? 0) + (_pointMaps?.Bytes ?? 0) + (_shadowMap != null ? (long)_shadowMap.Resolution * _shadowMap.Resolution * 4 : 0);
        bytes += _spotMaps?.Bytes ?? 0;   // [integration] the spot array
        ShadowStats.MapBytes = bytes;
    }

    // [integration] (no stand-in textures for absent features: a program variant declares only the shadow samplers its frame
    // binds — SurfaceFrame — so no array sampler is ever left on an empty unit)

    private void DisposeShadowExtras()
    {
        if (!_borrowedMaps)
        {
            _csm?.Dispose();
            _pointMaps?.Dispose();
        }   // [pipeline] a view renderer borrows the world's
        for (int i = 0; i < _shadowQ.Length; i++)
        if (_shadowQ[i] != 0)
        {
            _gl.DeleteQuery(_shadowQ[i]);
            _shadowQ[i] = 0;
        }
    }

    /// <summary>Fit this frame's cascades (before the GPU scene and the shadow pass).</summary>
    private void PrepareCascades(Camera cam, WorldEnvironment env, int vw, int vh)
    {
        var sc = env.Shadows;
        int n = Math.Clamp(sc.Cascades, 1, CascadedShadowMap.MaxCascades);
        _csm ??= new CascadedShadowMap();
        _csm.Ensure(sc.Resolution, n);
        float inset = (sc.Filter == ShadowFilter.Pcss ? MathF.Max(sc.MaxSoftnessTexels, sc.SoftnessTexels) : sc.SoftnessTexels) + 1.5f;
        _csm.FitCascades(View(cam), Projection(cam, vw, vh), env.Sun.Direction, sc, n, inset);
        _csmCount = n;
    }

    /// <summary>The due cascades' depth passes (cascade 0 every frame; the others every <see cref="ShadowSettings.FarCascadeInterval"/>
    /// frames, round-robin, or as soon as the camera moved them off their slack), then this frame's shader parameters from
    /// the matrices each cascade was actually rendered with.</summary>
    private void RenderCascadePasses(Camera cam, WorldEnvironment env)
    {
        var csm = _csm!;
        var sc = env.Shadows;
        int interval = Math.Max(1, sc.FarCascadeInterval);
        ShadowStats.CascadesRendered = 0;
        bool frozen = CascadesFrozen(env);   // [wyrdmark-perf-render] a dim sun: the last maps stay (each rendered once at least)
        if (frozen)
        {
            FrozenFrames++;
            if (FrozenFrames == 1)
                Console.WriteLine($"[shadows] sun at or below RefreshMinSun {sc.RefreshMinSun}: the cascades keep their last maps (no depth pass)");
        }
        for (int i = 0; i < _csmCount; i++)
        {
            bool due = i == 0 || interval <= 1 || (_frame + i) % interval == 0 || !csm.StillCovers(i);
            if (frozen && csm.RenderedFrame[i] != int.MinValue)
                due = false;
            if (!due)
                continue;
            ref var fit = ref csm.Fit[i];
            if (_laneT)
                Graphics.GpuPassTimes.Lane(i == 0 ? "shadow: cascade 0" : i == 1 ? "shadow: cascade 1" : "shadow: cascade " + i);   // [malleus-perf2]
            if (_passLab)
                Gfx.Rhi!.SetPassLabel(i == 0 ? "shadow: cascade 0" : i == 1 ? "shadow: cascade 1" : i == 2 ? "shadow: cascade 2" : "shadow: cascade 3");
            RenderStats.Lane = "shadow.cascade";
            _csmPass = i;
            _giView = _giCascade0 >= 0 ? _giCascade0 + i : -1;   // [wyrdmark-gpuinst]
            int draws0 = GLStats.DrawCalls;   // [malleus-perf] per-cascade draw count (ShadowStats.CascadeDraws)
            if (!RenderCascadeCached(i, fit.ViewProj, cam, env))   // [malleus-perf2] the static-caster cache (or the plain pass)
            {
                csm.BeginPass(i);
                DrawShadowView(fit.ViewProj, cam, env.Instancing, ShadowViewKind.Light);
                csm.EndPass();
            }
            ShadowStats.CascadeDraws[i] = GLStats.DrawCalls - draws0;
            ShadowStats.CascadeDrawFrame[i] = _frame;
            _csmPass = -1;
            _giView = -1;   // [wyrdmark-gpuinst]
            _shadowCullBack = false;
            csm.ViewProj[i] = fit.ViewProj;
            csm.Info[i] = new Vector4(fit.Texel, fit.DepthRange, fit.Inset, fit.Radius);
            csm.RenderedFrame[i] = _frame;
            ShadowStats.CascadesRendered++;
        }
        RenderStats.Lane = "";

        ShadowStats.Cascades = _csmCount;
        for (int i = 0; i < _csmCount; i++)
        {
            ShadowStats.CascadeViewProj[i] = csm.ViewProj[i];
            ShadowStats.CascadeTexel[i] = csm.Info[i].X;
        }
        for (int i = 0; i <= _csmCount; i++)
            ShadowStats.CascadeSplits[i] = csm.Splits[i];   // [malleus-fixes]
        var f = _csmFrame;
        f.Count = _csmCount;
        for (int i = 0; i < _csmCount; i++)
        {
            f.ViewProj[i] = csm.ViewProj[i];
            f.Info[i] = csm.Info[i];
        }
        float maxD = csm.Splits[_csmCount];
        bool pcss = sc.Filter == ShadowFilter.Pcss;
        f.Params = new Vector4(sc.DepthBiasTexels, sc.NormalBiasTexels, Math.Clamp(sc.CascadeBlend, 0f, 0.5f), MathF.Max(sc.SoftnessTexels, 0f));
        f.Fade = new Vector4(maxD * (1f - Math.Clamp(sc.FadeOut, 0f, 1f)), maxD,
                             pcss ? 2f * MathF.Tan(MathF.Max(sc.LightAngle, 0.01f) * 0.5f * MathF.PI / 180f) : 0f,
                             MathF.Max(sc.MaxSoftnessTexels, sc.SoftnessTexels));
        var v = View(cam);
        f.ViewDir = Vector3.Normalize(-new Vector3(v.M13, v.M23, v.M33));
        f.Resolution = csm.Resolution;
    }

    /// <summary>[wyrdmark-perf-render] <see cref="ShadowSettings.RefreshMinSun"/>: the sun is too dim for its cascades to refresh.</summary>
    internal static bool CascadesFrozen(WorldEnvironment env)
    {
        float min = RefreshMinEnv ?? env.Shadows.RefreshMinSun;
        if (min <= 0f)
            return false;
        var c = env.Sun.Color;
        return MathF.Max(c.X, MathF.Max(c.Y, c.Z)) <= min;
    }
    internal static int FrozenFrames;
    /// <summary>Checks: <c>BDV_SHADOW_REFRESH_MIN</c> overrides <see cref="ShadowSettings.RefreshMinSun"/> (e.g. 1e9 = always frozen).</summary>
    internal static readonly float? RefreshMinEnv = float.TryParse(Environment.GetEnvironmentVariable("BDV_SHADOW_REFRESH_MIN"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var rm) ? rm : null;

    /// <summary>Each shadowed point light: its candidates by range, then six face passes culled per face.</summary>
    /// <summary>[wyrdmark-bgpu] A/B only: BDV_SHADOW_DARK_PASSES=1 renders dark lights' shadow passes as before.</summary>
    internal static readonly bool DarkShadowPassesAB = Environment.GetEnvironmentVariable("BDV_SHADOW_DARK_PASSES") == "1";
    /// <summary>[wyrdmark-perf-render] The cube each point-light slot holds: the light rendered into it, the cube generation, and the
    /// shadow parameters it was rendered with (<see cref="LightComponent.ShadowAutoUpdate"/>).</summary>
    private readonly (LightComponent? Owner, int Gen, PointShadow Info)[] _pointKept = new (LightComponent?, int, PointShadow)[PointShadowMaps.MaxLights];
    /// <summary>[wyrdmark-perf-render] In-process A/B: true = every point cube renders every frame (ShadowAutoUpdate ignored).</summary>
    public static bool PointCadenceAB;
    /// <summary>[wyrdmark-perf-render] Point-light cubes kept from an earlier frame (no faces rendered) — counter.</summary>
    public static long KeptPointCubes;
    private void RenderPointShadowPasses(Camera cam, WorldEnvironment env)
    {
        var ps = env.Shadows.Point;
        int res = Math.Clamp(ps.Resolution, 16, 4096);
        _pointMaps ??= new PointShadowMaps();
        _pointMaps.Ensure(res, _pointCount);
        ShadowStats.PointFaces = 0;
        for (int k = 0; k < _pointCount; k++)
        {
            var (lc, world, index) = _pointLights[k];
            var pos = world.Translation;
            float near = MathF.Max(lc.ShadowNear, 1e-3f), far = MathF.Max(lc.Range, near * 2f);
            // [wyrdmark-bgpu] a dark light (Intensity ≤ 0 or black) keeps its shadow slot — the frame's program variant (and so
            // no compile hitch when it lights up, three's castShadow-stays-on) — but renders none of its six faces: what it
            // would shadow is lit by nothing (three: shadow.autoUpdate = false while dark)
            bool dark = (lc.Intensity <= 0f || lc.Color.LengthSquared() <= 0f) && !DarkShadowPassesAB;
            // [wyrdmark-perf-render] three shadow.autoUpdate = false: no needsUpdate this frame → the cube this light rendered into this
            // slot last time stays, with the position / range it was rendered from (three's shadow.matrix stays with its map)
            ref var kept = ref _pointKept[k];
            if (!dark && !lc.ShadowAutoUpdate && !lc.ShadowNeedsUpdate && !PointCadenceAB && ReferenceEquals(kept.Owner, lc) && kept.Gen == _pointMaps.Generation)
            {
                var info = kept.Info;
                info.LightIndex = index;
                info.Radius = MathF.Max(lc.ShadowRadius, 0f);
                info.Strength = Math.Clamp(lc.ShadowStrength, 0f, 1f);
                _pointInfo[k] = info;
                KeptPointCubes++;
                continue;
            }
            if (!dark)
                GatherPointCandidates(pos, far);
            if (_laneT)
                Graphics.GpuPassTimes.Lane("shadow: point lights");   // [malleus-perf2]
            if (_passLab)
                Gfx.Rhi!.SetPassLabel("shadow: point lights");
            for (int face = 0; face < 6 && !dark; face++)
            {
                var lvp = PointShadowMaps.FaceViewProj(pos, face, near, far);
                _pointMaps.BeginPass(k, face);
                RenderStats.Lane = "shadow.point";
                _giView = _giPoint0 >= 0 ? _giPoint0 + k * 6 + face : -1;   // [wyrdmark-gpuinst]
                DrawShadowView(lvp, cam, env.Instancing, ShadowViewKind.Point);
                _giView = -1;
                _pointMaps.EndPass();
                _shadowCullBack = false;
                ShadowStats.PointFaces++;
            }
            _pointInfo[k] = new PointShadow
            {
                LightIndex = index,
                Slot = k,
                Position = pos,
                Near = near,
                Far = far,
                Radius = MathF.Max(lc.ShadowRadius, 0f),
                Strength = Math.Clamp(lc.ShadowStrength, 0f, 1f),
                SourceRadius = lc.SourceRadius > 0f ? lc.SourceRadius : LightComponent.DefaultPcssSourceRadius,
            };
            if (!dark)
            {
                kept = (lc, _pointMaps.Generation, _pointInfo[k]);
                lc.ShadowNeedsUpdate = false;
            }   // [wyrdmark-perf-render]
        }
        RenderStats.Lane = "";
        _pointParams = new Vector4(ps.DepthBiasTexels, ps.NormalBiasTexels, ps.Filter == ShadowFilter.Pcss ? 1f : 0f, MathF.Max(ps.MaxSoftnessTexels, 1f));
    }

    /// <summary>Casters of the static / flagged queues and the GPU scene within <paramref name="range"/> of a point light.</summary>
    private void GatherPointCandidates(Vector3 pos, float range)
    {
        _ptCand.Clear();
        float r2 = range * range;
        foreach (var r in _queue)
            if (r.mat.CastShadows && NearLight(r.mesh, r.world, pos, r2))
                _ptCand.Add(r);
        foreach (var r in _queueFlags)
            if (r.cast && NearLight(r.mesh, r.world, pos, r2))
                _ptCand.Add((r.world, r.mesh, r.mat));
        if (_gsActive)
            _gs!.AppendCastersNear(pos, range, _cullingEnabled, _ptCand);
    }

    private bool NearLight(Mesh mesh, in Matrix4x4 world, Vector3 pos, float r2)
    {
        if (!_cullingEnabled || !mesh.FrustumCulled)
            return true;
        var b = Frustum.TransformBounds(new Bounds(mesh.BoundsMin, mesh.BoundsMax), world);
        return Vector3.DistanceSquared(b.ClosestPoint(pos), pos) <= r2;
    }

    /// <summary>A point face's casters: the light's candidates inside the face frustum.</summary>
    private void CollectPointCasters(in Frustum f)
    {
        foreach (var r in _ptCand)
        if (InView(f, r.mesh, r.world))
            _casters.Add(r);
    }
}

/// <summary>[shadows] Shadow-pass statistics of the last rendered frame (gates, profiling; the last renderer to draw wins).</summary>
public static class ShadowStats
{
    /// <summary>Cascades rendered in the last frame (staggered ones are skipped).</summary>
    public static int CascadesRendered
    {
        get; internal set;
    }
    /// <summary>Point-light cube faces rendered in the last frame.</summary>
    public static int PointFaces
    {
        get; internal set;
    }
    /// <summary>Main-thread milliseconds spent recording the last frame's shadow passes (culling, sorting, draw calls), summed
    /// over the renderers that drew any (<see cref="Frame"/> = the engine frame it belongs to).</summary>
    public static double CpuMs
    {
        get; internal set;
    }
    /// <summary>[malleus-perf2] <see cref="Engine.FramesRendered"/> when <see cref="CpuMs"/> was last written.</summary>
    public static int Frame { get; internal set; } = -1;
    /// <summary>GPU milliseconds of the shadow passes (a timer query a few frames late), when <see cref="GpuTiming"/> is on
    /// (or <c>BDV_SHADOW_GPUTIME=1</c>); 0 otherwise. A timed WebGPU pass ends the open render pass: diagnostics only.</summary>
    public static double GpuMs
    {
        get; internal set;
    }
    /// <summary>Measure <see cref="GpuMs"/>.</summary>
    public static bool GpuTiming = Environment.GetEnvironmentVariable("BDV_SHADOW_GPUTIME") == "1";
    /// <summary>Bytes of every shadow map the last renderer holds (sun box or cascade array, spot maps, point cube array).</summary>
    public static long MapBytes
    {
        get; internal set;
    }
    /// <summary>The sun cascades of the last frame (count 0 = the box map or no sun shadow): each cascade's world → light
    /// clip matrix as last rendered (GL depth) and the world size of one of its texels.</summary>
    public static int Cascades
    {
        get; internal set;
    }
    public static readonly Matrix4x4[] CascadeViewProj = new Matrix4x4[CascadedShadowMap.MaxCascades];
    public static readonly float[] CascadeTexel = new float[CascadedShadowMap.MaxCascades];
    /// <summary>[malleus-fixes] The view distances the cascades split at (0 = near, [Cascades] = the shadow distance): a game
    /// orders its casters for <see cref="InstancedMeshComponent.FarCascadeShadowCount"/> by them.</summary>
    public static readonly float[] CascadeSplits = new float[CascadedShadowMap.MaxCascades + 1];
    /// <summary>[malleus-perf] Draw calls of each cascade's depth pass the last time it was rendered (GPU-scene indirect draws
    /// count one each), and the frame they were counted in — how many casters each cascade really redraws.</summary>
    public static readonly int[] CascadeDraws = new int[CascadedShadowMap.MaxCascades];
    public static readonly long[] CascadeDrawFrame = new long[CascadedShadowMap.MaxCascades];
}
