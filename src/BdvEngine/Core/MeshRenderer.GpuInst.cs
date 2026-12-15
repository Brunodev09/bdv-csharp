using System.Numerics;
using BdvEngine.Rhi;
using Silk.NET.OpenGL;

namespace BdvEngine;

/// <summary>
/// [wyrdmark-gpuinst] The renderer's side of <see cref="InstancePool"/> (docs/native/gpuinst.md): the pools the scene walk found,
/// the views of this render (camera; the sun cascades or the sun box; every shadowed spot; every face of every shadowed point
/// light), one cull per pool before the shadow passes (a compute pass on WebGPU, the parallel CPU reference on GL or with
/// <c>BDV_GPUINST=cpu</c>), then in each pass one draw per material group: a MultiDrawIndexedIndirect over the group's
/// (prototype, level, part) arguments on WebGPU, the non-empty ranges one by one on GL.
/// </summary>
internal sealed partial class MeshRenderer
{
    /// <summary><c>BDV_GPUINST=cpu</c>: cull pools on the CPU even on WebGPU (A/B, the gate's reference picture).</summary>
    internal static bool GpuInstForceCpu = Environment.GetEnvironmentVariable("BDV_GPUINST") == "cpu";
    /// <summary>[check] Ask the next render to read every pool's GPU lists back and compare them with the CPU reference.</summary>
    internal static bool GpuInstCheckRequested;
    internal static string? GpuInstLastCheck;

    private readonly List<InstancePool> _pools = new();
    private readonly List<InstancePoolFrame> _poolFrames = new();
    private readonly InstanceView[] _giBase = new InstanceView[InstancePool.MaxViews];
    private readonly InstanceView[] _giScratch = new InstanceView[InstancePool.MaxViews];
    private readonly int[] _giKind = new int[InstancePool.MaxViews];   // 0 camera, 1 cascade c (_giArg), 2 sun box, 3 spot, 4 point face
    private readonly int[] _giArg = new int[InstancePool.MaxViews];
    private int _giViews;
    /// <summary>The renderer view a shadow pass is drawing (-1 none): set around each shadow pass's DrawShadowView.</summary>
    private int _giView = -1;
    private int _giSunView = -1, _giCascade0 = -1, _giSpot0 = -1, _giPoint0 = -1;
    private bool _giGpu, _giCheck;
    private static readonly Dictionary<(string layout, bool solid), GpuInstDepthShader> _giDepth = new();
    private static readonly HashSet<Material> _giWarned = new(ReferenceEqualityComparer.Instance);

    /// <summary>The renderer views (shared by all pools) and each pool's own view list (its caster rules; local lights only
    /// when it casts into them): pool view = <c>pool.ViewMap[renderer view]</c>.</summary>
    // ── [wyrdmark-perf-render] shadow-receiver caster culling ──
    /// <summary>Set by the frame pipeline for its world pass when every receiver of this frame's sun shadows is inside the main
    /// camera's frustum (no planar reflection, no camera pass with its own camera). Off elsewhere.</summary>
    internal bool ShadowReceiverCull;
    /// <summary><c>BDV_SHADOW_RECV_CULL=0</c> turns it off; <see cref="ShadowReceiverCullAB"/> (bench / RenderAB "recvcull") flips it.</summary>
    internal static readonly bool ShadowReceiverCullEnv = Environment.GetEnvironmentVariable("BDV_SHADOW_RECV_CULL") != "0";
    internal static bool ShadowReceiverCullAB;
    private bool ShadowReceiverCullOn(WorldEnvironment env) => ShadowReceiverCull && ShadowReceiverCullEnv && !ShadowReceiverCullAB
        && !(ShadowCacheAB ?? ShadowCacheCurrent) && PlanarReflection.Active.Count == 0;

    /// <summary>[wyrdmark-perf-render] The receiver extrusion of a sun shadow view: of the camera frustum's planes (its far plane
    /// moved to the shadows' reach), the ones the light travels away from — a caster entirely outside such a plane throws its
    /// shadow further outside, never onto a visible receiver. Each plane is pushed out by <paramref name="texel"/> × (the filter
    /// radius + the normal offset + 3): the texels a visible receiver's lookup can touch keep every caster. The map is the same
    /// wherever the frame samples it (visible pixels, the fog's view rays); only texels nothing reads lose casters.</summary>
    internal static int ShadowReceiverPlanes(in Frustum camFrustum, Vector3 camPos, Vector3 camFwd, Vector3 lightTravel, float reach, float margin, Span<Vector4> dst)
    {
        Span<Vector4> p = stackalloc Vector4[6];
        camFrustum.CopyPlanes(p);
        p[5] = new Vector4(-camFwd, Vector3.Dot(camFwd, camPos) + reach);   // far: the shadows' reach along the view (inward: −fwd)
        int n = 0;
        for (int i = 0; i < 6 && n < dst.Length; i++)
        {
            var nin = new Vector3(p[i].X, p[i].Y, p[i].Z);
            if (Vector3.Dot(nin, lightTravel) > 0f)
                continue;   // the light comes back into the frustum through this plane
            dst[n++] = new Vector4(nin, p[i].W + margin);
        }
        return n;
    }

    private void AddReceiverPlanes(ref InstanceView v, Camera cam, in Frustum camFrustum, WorldEnvironment env, float texel)
    {
        var sc = env.Shadows;
        var view = View(cam);
        Matrix4x4.Invert(view, out var camWorld);
        var fwd = Vector3.Normalize(-new Vector3(camWorld.M31, camWorld.M32, camWorld.M33));
        float radius = sc.Filter == ShadowFilter.Pcss ? MathF.Max(sc.MaxSoftnessTexels, sc.SoftnessTexels) : sc.SoftnessTexels;
        float margin = texel * (radius + MathF.Max(0f, sc.NormalBiasTexels) + 3f);
        Span<Vector4> q = stackalloc Vector4[6];
        int k = ShadowReceiverPlanes(camFrustum, camWorld.Translation, fwd, Vector3.Normalize(env.Sun.Direction), sc.MaxDistance + margin, margin, q);
        if (k > 0)
            v.P6 = q[0];
        if (k > 1)
            v.P7 = q[1];
        if (k > 2)
            v.P8 = q[2];
        if (k > 3)
            v.P9 = q[3];
        if (k > 4)
            v.P10 = q[4];
        if (k > 5)
            v.P11 = q[5];
        ShadowReceiverPlanesSet++;
    }
    /// <summary>[wyrdmark-perf-render] Shadow views that got receiver planes (stats / gate).</summary>
    internal static long ShadowReceiverPlanesSet;

    private void GpuInstPrepare(Camera cam, WorldEnvironment env, in Frustum camFrustum, bool shadows)
    {
        _poolFrames.Clear();
        if (_pools.Count == 0)
            return;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        int n = 0;
        _giSunView = _giCascade0 = _giSpot0 = _giPoint0 = -1;
        _giBase[n] = InstanceView.Of(camFrustum, 0, InstanceShadowRule.All, -1);
        _giKind[n] = 0;
        n++;
        if (SharedFrame == null && shadows)
        {
            var sc = env.Shadows;
            if (_csmCount > 0 && !(CascadesFrozen(env) && _csm!.RenderedFrame[0] != int.MinValue))   // [wyrdmark-perf-render] (frozen: no cascade pass)
            {
                _giCascade0 = n;
                for (int c = 0; c < _csmCount && n < InstancePool.MaxViews; c++)
                {
                    _giBase[n] = InstanceView.Of(new Frustum(_csm!.Fit[c].ViewProj), 1, InstanceShadowRule.All, c);
                    _giKind[n] = 1;
                    _giArg[n] = c;
                    n++;
                }
                // [wyrdmark-perf-render] the cascades rendered every frame (cascade 0; all of them at interval 1) skip the casters
                // whose shadow cannot reach a visible receiver (staggered ones are reused next frame, under another frustum)
                if (ShadowReceiverCullOn(env))
                    for (int c = 0; c < _csmCount; c++)
                        if (c == 0 || Math.Max(1, sc.FarCascadeInterval) <= 1)
                            AddReceiverPlanes(ref _giBase[_giCascade0 + c], cam, camFrustum, env, _csm!.Fit[c].Texel);
            }
            else
            {
                var lvp = ShadowMap.PassLightViewProj(sc.Focus ?? cam.Target, env.Sun.Direction, sc.Distance, sc.Resolution, sc.Near, sc.Far, sc.LightDistance,
                                                      sc.SnapToTexels, sc.DistanceY, glDepth: sc.Filter == ShadowFilter.Three);
                _giSunView = n;
                _giBase[n] = InstanceView.Of(new Frustum(lvp), 1, InstanceShadowRule.All, 10);
                _giKind[n] = 2;
                n++;
            }
        }
        if (SharedFrame == null)
        {
            if (_spotCount > 0)
                _giSpot0 = n;
            for (int k = 0; k < _spotCount && n < InstancePool.MaxViews; k++)
            {
                var (lc, world, _) = _spotLights[k];
                var dir = Vector3.TransformNormal(lc.Direction, world);
                float near = MathF.Max(lc.ShadowNear, 1e-3f), far = MathF.Max(lc.Range, near * 2f);
                var lvp = ShadowMap.SpotLightViewProj(world.Translation, dir, lc.SpotAngle, near, far);
                _giBase[n] = InstanceView.Of(new Frustum(lvp), 1, InstanceShadowRule.All, 20 + k);
                _giKind[n] = 3;
                n++;
            }
            if (_pointCount > 0)
                _giPoint0 = n;
            for (int k = 0; k < _pointCount && n + 6 <= InstancePool.MaxViews; k++)
            {
                var (lc, world, _) = _pointLights[k];
                var pos = world.Translation;
                float near = MathF.Max(lc.ShadowNear, 1e-3f), far = MathF.Max(lc.Range, near * 2f);
                for (int face = 0; face < 6; face++)
                {
                    _giBase[n] = InstanceView.Of(new Frustum(PointShadowMaps.FaceViewProj(pos, face, near, far)), 1, InstanceShadowRule.All, 100 + k * 6 + face, new Vector4(pos, far));
                    _giKind[n] = 4;
                    n++;
                }
            }
        }
        _giViews = n;
        _giGpu = !GpuInstForceCpu && Gfx.Rhi is { } rhi && RhiInstancePool.Supported(rhi.Device);
        _giCheck = GpuInstCheckRequested && _giGpu;
        _poolFrames.Clear();
        foreach (var p in _pools)
        {
            long tp = System.Diagnostics.Stopwatch.GetTimestamp();
            var f = p.FrameFor(this);
            _poolFrames.Add(f);
            int m = 0;
            for (int v = 0; v < n; v++)
            {
                f.ViewMap[v] = -1;
                if (_giKind[v] >= 3 && !p.LocalLightShadows)
                    continue;
                var rule = _giKind[v] switch
                {
                    0 => InstanceShadowRule.All,
                    1 => p.CascadeRules[Math.Min(_giArg[v], p.CascadeRules.Length - 1)],
                    2 => p.SunRule,
                    _ => p.LocalLightRule,
                };
                var w = _giBase[v];
                w.MinLod = Math.Clamp(rule.MinLod, 0, InstancePool.MaxLevels - 1);
                w.MinSize = rule.MinSize;
                w.MinDist = rule.MinDistance;
                w.MaxDist = rule.MaxDistance;
                _giScratch[m] = w;
                f.ViewMap[v] = m;
                m++;
            }
            p.Plan(f, _giScratch.AsSpan(0, m), cam.Position);
            f.CulledOnGpu = _giGpu;
            if (_giGpu)
            {
                var g = p.Gpu as RhiInstancePool ?? (RhiInstancePool)(p.Gpu = new RhiInstancePool(Gfx.Rhi!));
                g.Record(f);
                p.Stats.CameraEntries = p.Stats.ShadowEntries = -1;
            }
            else
            {
                p.SyncRecords(_gl);
                p.CullCpu(f);
                f.UploadCpuEntries(_gl);
                int cam0 = 0, sh = 0;
                for (int v = 0; v < m; v++)
                for (int l = 0; l < p.ListsPerView; l++)
                {
                    int c = f.CpuListCount(v, l);
                    if (v == 0)
                        cam0 += c;
                    else
                        sh += c;
                }
                p.Stats.CameraEntries = cam0;
                p.Stats.ShadowEntries = sh;
            }
            p.Stats.Gpu = _giGpu;
            p.Stats.Views = m;
            p.Stats.Capacity = f.EntryCapacity;
            p.Stats.Instances = p.InstanceCount;
            p.Stats.Chunks = p.ChunkCount;
            p.Stats.Pages = p.Slots / InstancePool.PageSize;
            p.Stats.Groups = p.Groups.Count;
            p.Stats.Entries = p.Entries.Length;
            p.Stats.Lists = p.ListsPerView;
            p.Stats.Draws = p.Stats.ShadowDraws = 0;
            p.Stats.PrepareMs = System.Diagnostics.Stopwatch.GetElapsedTime(tp).TotalMilliseconds;
        }
        if (RenderStats.Enabled)
            RenderStats.Section("mr.gpuinst", System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
    }

    /// <summary>The colour program of a group (the material's instanced program, as its GPU-instance twin).</summary>
    private InstancedMeshShader? GiColorProgram(Material m, GpuInstLayout lay, bool dither)
    {
        if (_cutPrePass == 1)
            return SurfaceHookPrograms.Routes(m) ? SurfaceHookPrograms.For(m).GpuInstDepthPrepass(m.Shading, lay, dither) : SurfacePrograms.GpuInstPrepass(lay, dither);
        if (m.CustomShader is GlslMeshShader glsl)
            return glsl.GpuInstancedVariant(lay, dither);   // Materials.Shader
        if (m.CustomShader != null)
        {
            if (_giWarned.Add(m))
                Console.WriteLine($"[gpuinst] material '{m.Name}': its custom MeshShader has no GPU-instance twin (use Materials.Shader or a surface hook)");
            return null;
        }
        if (SurfaceHookPrograms.Routes(m))
            return SurfaceHookPrograms.For(m).GpuInstanced(m.Shading, Fk(m), lay, dither);
        return SurfacePrograms.GpuInstanced(m.Shading, Fk(m), lay, dither);
    }

    /// <summary>The colour pass: every pool's camera view, one draw per material group.</summary>
    private void DrawGpuInstOpaque(in FrameParams frame)
    {
        if (_poolFrames.Count == 0)
            return;
        RenderStats.Lane = "opaque.gpuinst";
        ResetFrontFace();
        InstancedMeshShader? bound = null;
        foreach (var f in _poolFrames)
        {
            var p = f.Pool;
            int pv = f.ViewMap[0];
            if (pv < 0)
                continue;
            bool bindRec = true;
            foreach (var g in p.Groups)
            {
                if (_cutPhase != 0)
                {
                    bool cut = Discards(g.Mat) || g.Dither;
                    if (_cutPrePass == 1 ? !(cut && PrePassEligible(g.Mat)) : (_cutPhase == 2) != cut)
                        continue;
                }
                var shader = GiColorProgram(g.Mat, p.Layout, g.Dither);
                if (shader == null)
                    continue;
                if (bindRec)
                {
                    p.BindRecords(_gl);
                    bindRec = false;
                }
                if (!ReferenceEquals(shader, bound))
                {
                    shader.Use();
                    shader.SetFrame(frame);
                    bound = shader;
                }
                shader.SetUniform("u_giRec", GpuInstGlsl.RecordUnit);
                ApplyState(g.Mat);
                shader.SetMaterial(g.Mat);
                DrawGroup(f, g, pv, GpuInstSkipGap);
                if (_cutPrePass != 1)
                    p.Stats.Draws++;
            }
        }
        RestoreState();
        RenderStats.Lane = "";
    }

    /// <summary>[wyrdmark-flora] Indirect draws issued / entries considered by the GPU-culled pools (stats: the ratio is what the
    /// plan's capacities saved).</summary>
    public static long GpuInstIndirectDraws, GpuInstIndirectSkipped, GpuInstIndirectCalls;
    /// <summary>[wyrdmark-gpuprof] A/B only: <c>BDV_GPUINST_NOSHADOW=1</c> — pools cast into no shadow view.</summary>
    internal static readonly bool GpuInstNoShadowAB = Environment.GetEnvironmentVariable("BDV_GPUINST_NOSHADOW") == "1";
    internal static bool GpuInstSkipEmpty = Environment.GetEnvironmentVariable("BDV_GPUINST_SKIPEMPTY") != "0";
    /// <summary>[wyrdmark-flora] Shortest stretch of empty entries that splits a group's multi-draw in two; shorter stretches
    /// are drawn through (leading and trailing empty entries are always trimmed). Near views (the camera and the first sun
    /// cascade: their empty entries are mostly near-LOD meshes) split at every empty entry (BDV_GPUINST_SKIPGAP, default 1);
    /// the far shadow views (cascades 1+, point and spot faces) at 8 (BDV_GPUINST_SKIPGAP_FAR) — measured on the WYRDMARK
    /// board (wgpu on Metal): splitting the far cascades at every empty entry cost 1–2.5 ms at peaks_far, splitting the near
    /// views saved 2–3 ms at gloam_1010.</summary>
    internal static int GpuInstSkipGap = int.TryParse(Environment.GetEnvironmentVariable("BDV_GPUINST_SKIPGAP"), out var sg) && sg > 0 ? sg : 1;
    internal static int GpuInstSkipGapFar = int.TryParse(Environment.GetEnvironmentVariable("BDV_GPUINST_SKIPGAP_FAR"), out var sgf) && sgf > 0 ? sgf : 8;

    /// <summary>One group's draws in pool view <paramref name="pv"/>: one multi-draw (GPU) or its non-empty ranges (CPU).</summary>
    private void DrawGroup(InstancePoolFrame f, InstancePool.DrawGroup g, int pv, int skipGap)
    {
        var p = f.Pool;
        var mesh = g.Merged;
        int LP = p.ListsPerView;
        if (f.CulledOnGpu)
        {
            if (f.Gpu is not RhiInstancePool.FrameGpu { Args: { } args })
                return;
            mesh.BindInstanceEntries(f.EntryBuf, 0);
            // [wyrdmark-flora] only the runs of entries the plan gave room in this view: an entry whose list capacity is 0 can't
            // hold an instance, and a multi-draw is looped per entry where the API has none (wgpu on Metal) — every empty
            // indirect draw still costs the GPU's command processor and the encoder (a 106-def vegetation pool: ~280 entries
            // × camera + 3 cascades = 1,100+ indirect draws a frame, most of them empty)
            // (runs closer than skipGap empty entries are merged into one call: GpuInstSkipGap / GpuInstSkipGapFar)
            int e0 = g.FirstEntry, e1 = g.FirstEntry + g.EntryCount, run = -1, last = -1, gap = Math.Max(1, skipGap);
            for (int e = e0; e <= e1; e++)
            {
                bool end = e == e1;
                bool live = !end && (!GpuInstSkipEmpty || f.ListCap[pv * LP + p.Entries[e].ListLocal] > 0);
                if (!live && !end)
                    continue;
                if (run >= 0 && (end || e - last - 1 >= gap))
                {
                    int n = last + 1 - run;
                    mesh.DrawIndirectMultiGpu(args, RhiInstancePool.ArgsOffset(p, pv, run), n, 0);
                    GpuInstIndirectDraws += n;
                    GpuInstIndirectCalls++;
                    run = -1;
                }
                if (live)
                {
                    if (run < 0)
                        run = e;
                    last = e;
                }
            }
            GpuInstIndirectSkipped += g.EntryCount;
            return;
        }
        bool baseInst = _gl.SupportsBaseInstance;
        if (baseInst)
            mesh.BindInstanceEntries(f.EntryBuf, 0);
        for (int e = g.FirstEntry; e < g.FirstEntry + g.EntryCount; e++)
        {
            ref readonly var en = ref p.Entries[e];
            int li = pv * LP + en.ListLocal;
            int cnt = Math.Min(f.CpuCount[li], f.ListCap[li]);
            if (cnt <= 0)
                continue;
            if (!baseInst)
                mesh.BindInstanceEntries(f.EntryBuf, f.ListBase[li] * 4L);
            mesh.DrawRangeInstanced(en.FirstIndex, en.IndexCount, cnt, baseInst ? f.ListBase[li] : 0);
        }
    }

    /// <summary>Every pool's casters into the shadow view being drawn (<see cref="_giView"/>), one draw per casting group.</summary>
    private void ShadowGpuInst(in Matrix4x4 lvp, Camera cam)
    {
        if (_poolFrames.Count == 0 || _giView < 0 || _giView >= _giViews || _shadowSel == 1)
            return;   // (pool casters are never in a static-caster cache)
        if (GpuInstNoShadowAB)
            return;   // [wyrdmark-gpuprof] A/B: the pools' share of the shadow passes
        RenderStats.Lane = "shadow.gpuinst";
        Shader? bound = null;
        foreach (var f in _poolFrames)
        {
            var p = f.Pool;
            int pv = f.ViewMap[_giView];
            if (pv < 0)
                continue;
            bool bindRec = true;
            foreach (var g in p.Groups)
            {
                if (!g.Casts)
                    continue;
                var mat = g.Mat;
                if (mat.CustomShader != null && mat.CustomShader is not GlslMeshShader)
                    continue;
                if (bindRec)
                {
                    p.BindRecords(_gl);
                    bindRec = false;
                }
                ShadowCull(mat);
                ShadowVariantShader? hooked = !mat.ShadowUsesShader ? null
                    : mat.CustomShader is GlslMeshShader glsl ? glsl.GpuInstShadowVariant(p.Layout)
                    : SurfaceHookPrograms.Routes(mat) ? SurfaceHookPrograms.For(mat).GpuInstShadow(mat.Shading, mat.EffectiveCutoff > 0f, p.Layout) : null;
                if (hooked != null)
                {
                    BindShadowVariant(hooked, ref bound, lvp, cam);
                    hooked.SetUniform("u_giRec", GpuInstGlsl.RecordUnit);
                    hooked.SetMaterial(mat);
                }
                else
                {
                    bool solid = SolidDepth(mat);
                    if (!_giDepth.TryGetValue((p.Layout.Key, solid), out var dp))
                        _giDepth[(p.Layout.Key, solid)] = dp = new GpuInstDepthShader(p.Layout, solid);
                    if (!ReferenceEquals(bound, dp))
                    {
                        dp.Use();
                        dp.SetFrame(lvp);
                        bound = dp;
                    }
                    dp.SetUniform("u_giRec", GpuInstGlsl.RecordUnit);
                    dp.SetMaterial(mat);
                }
                DrawGroup(f, g, pv, _giView == _giCascade0 ? GpuInstSkipGap : GpuInstSkipGapFar);   // [wyrdmark-flora] near / far shadow views
                p.Stats.ShadowDraws++;
            }
        }
        RenderStats.Lane = "";
    }

    /// <summary>[check] After a render with <see cref="GpuInstCheckRequested"/>: every pool's GPU lists against the CPU
    /// reference (same plan, same views): per list the sorted entries must be equal; fade codes may differ by one step.
    /// A mismatching instance whose CPU margins (plane distance, level threshold) are within 1e-4 relative is a boundary tie
    /// (the GPU's float rounding), counted apart.</summary>
    private void GpuInstAfterRender()
    {
        if (!_giCheck)
            return;
        _giCheck = false;
        GpuInstCheckRequested = false;
        var sb = new System.Text.StringBuilder();
        int bad = 0, ties = 0, total = 0, lists = 0, overflow = 0, argsBad = 0;
        foreach (var f in _poolFrames)
        {
            var p = f.Pool;
            if (!f.CulledOnGpu || p.Gpu is not RhiInstancePool gpu || f.Gpu == null)
                continue;
            var (gl, ge, ga) = gpu.ReadBack(f);
            p.CullCpu(f);
            int LP = p.ListsPerView;
            for (int li = 0; li < f.ViewCount * LP; li++)
            {
                lists++;
                int gc = (int)gl[li * 4 + 2], cap = f.ListCap[li], cc = f.CpuCount[li];
                overflow += (int)gl[li * 4 + 3];
                if (gc > cap || cc > cap)
                {
                    bad++;
                    continue;
                }
                total += cc;
                var ga2 = new Dictionary<uint, uint>();
                for (int i = 0; i < gc; i++)
                {
                    uint x = ge[f.ListBase[li] + i];
                    ga2[x & 0xFFFFFFu] = x;
                }
                var gb2 = new Dictionary<uint, uint>();
                for (int i = 0; i < cc; i++)
                {
                    uint x = f.CpuEntries[f.ListBase[li] + i];
                    gb2[x & 0xFFFFFFu] = x;
                }
                if (ga2.Count != gc || gb2.Count != cc)
                    bad++;   // a slot twice in one list
                foreach (var (slot, code) in gb2)
                {
                    if (ga2.TryGetValue(slot, out var g2))
                    {
                        int qa = (int)((g2 >> 24) & 127), qb = (int)((code >> 24) & 127);
                        if ((g2 >> 31) != (code >> 31) || Math.Abs(qa - qb) > 1)
                        {
                            if (Tie(f, (int)slot))
                                ties++;
                            else
                                bad++;
                        }
                    }
                    else if (Tie(f, (int)slot))
                        ties++;
                    else
                        bad++;
                }
                foreach (var slot in ga2.Keys)
                if (!gb2.ContainsKey(slot))
                {
                    if (Tie(f, (int)slot))
                        ties++;
                    else
                        bad++;
                }
            }
            // the arguments: every (view, entry) = its list's count and base, its range of the merged mesh
            for (int v = 0; v < f.ViewCount; v++)
                for (int e = 0; e < p.Entries.Length; e++)
                {
                    int a = (v * p.Entries.Length + e) * 5;
                    ref readonly var en = ref p.Entries[e];
                    int li = v * LP + en.ListLocal;
                    if (ga[a] != en.IndexCount || ga[a + 2] != en.FirstIndex || ga[a + 4] != f.ListBase[li] || ga[a + 1] != Math.Min(gl[li * 4 + 2], gl[li * 4 + 1]))
                        argsBad++;
                }
        }
        GpuInstLastCheck = $"pools={_poolFrames.Count} lists={lists} entries={total} mismatches={bad} ties={ties} overflow={overflow} args_bad={argsBad}";
    }

    /// <summary>[check] Is <paramref name="slot"/> within float rounding of a decision (a plane, a level threshold, a band edge)?</summary>
    private static bool Tie(InstancePoolFrame f, int slot)
    {
        var p = f.Pool;
        var r = p.Rec.AsSpan(slot * p.Stride * 4, 16);
        uint proto = BitConverter.SingleToUInt32Bits(r[12]);
        if (proto >= (uint)p.Prototypes.Count)
            return false;
        if (!p.Classify(r, proto, f.Camera, f.LodScale, out var c, out var e, out float d2, out _, out _, out _, out _))
            return true;   // (culled by distance on the CPU: a near-threshold one)
        float d = MathF.Sqrt(d2), eps = 1e-4f * MathF.Max(1f, d + e.Length());
        var pm = p.ProtoMeta.AsSpan((int)proto * InstancePool.ProtoWords, InstancePool.ProtoWords);
        float k = f.LodScale;
        if ((pm[7] & 1u) != 0)
            k *= MathF.Sqrt(r[0] * r[0] + r[1] * r[1] + r[2] * r[2]);
        float b = BitConverter.UInt32BitsToSingle(pm[9]) * k;
        for (int l = 0; l < (int)pm[8]; l++)
        {
            float t = BitConverter.UInt32BitsToSingle(pm[12 + l]) * k;
            if (MathF.Abs(d - (t - b)) < eps || MathF.Abs(d - (t + b)) < eps || b > 0 && MathF.Abs(d - t) < b * 0.02f + eps)
                return true;
        }
        for (int v = 0; v < f.ViewCount; v++)
        {
            ref readonly var w = ref f.Views[v];
            foreach (var pl in new[] { w.P0, w.P1, w.P2, w.P3, w.P4, w.P5 })
            {
                float dist = pl.X * c.X + pl.Y * c.Y + pl.Z * c.Z + pl.W, reach = MathF.Abs(pl.X) * e.X + MathF.Abs(pl.Y) * e.Y + MathF.Abs(pl.Z) * e.Z;
                if (MathF.Abs(dist + reach) < eps)
                    return true;
            }
            if (w.Sphere.W > 0f)
            {
                var q = Vector3.Max(Vector3.Abs(c - new Vector3(w.Sphere.X, w.Sphere.Y, w.Sphere.Z)) - e, Vector3.Zero);
                if (MathF.Abs(q.Length() - w.Sphere.W) < eps)
                    return true;
            }
        }
        return false;
    }

    private void DisposeGpuInst()
    {
        foreach (var f in _poolFrames)
            f.Pool.DropFrame(f);
        _poolFrames.Clear();
        _pools.Clear();
    }
}

/// <summary>[wyrdmark-gpuinst] Diagnostics of instance pools (the gate, tools).</summary>
public static class InstancePoolDiagnostics
{
    /// <summary>The next render compares every pool's GPU lists with the CPU reference (a blocking readback): <see cref="LastCheck"/>.</summary>
    public static void RequestCheck() => MeshRenderer.GpuInstCheckRequested = true;
    /// <summary>"pools=… lists=… entries=… mismatches=K ties=T overflow=0 args_bad=0" after a requested check, else null.</summary>
    public static string? LastCheck => MeshRenderer.GpuInstLastCheck;
    /// <summary>Cull pools on the CPU even on WebGPU (the reference path).</summary>
    public static bool ForceCpu
    {
        get => MeshRenderer.GpuInstForceCpu; set => MeshRenderer.GpuInstForceCpu = value;
    }
    /// <summary>MultiDrawIndexedIndirect calls issued so far (WebGPU).</summary>
    public static long MultiDrawCalls => Gfx.Rhi?.GpuMultiDrawCalls ?? 0;
    /// <summary>[wyrdmark-flora] Indirect draws issued by the GPU-culled pools so far (entries with room in their view), and the
    /// entries considered (a group's every entry per view): the plan skips the rest.</summary>
    public static long IndirectDraws => MeshRenderer.GpuInstIndirectDraws;
    public static long IndirectEntries => MeshRenderer.GpuInstIndirectSkipped;
    /// <summary>[wyrdmark-flora] Off: every entry of a group is drawn (the old behaviour, A/B only).</summary>
    public static bool SkipEmpty
    {
        get => MeshRenderer.GpuInstSkipEmpty; set => MeshRenderer.GpuInstSkipEmpty = value;
    }
    /// <summary>[wyrdmark-flora] Shortest empty stretch that splits a multi-draw (1 = every empty entry is skipped; BDV_GPUINST_SKIPGAP).</summary>
    public static int SkipGap
    {
        get => MeshRenderer.GpuInstSkipGap; set => MeshRenderer.GpuInstSkipGap = MeshRenderer.GpuInstSkipGapFar = Math.Max(1, value);
    }
    /// <summary>[wyrdmark-flora] The far shadow views' own threshold (cascades 1+, point / spot faces; BDV_GPUINST_SKIPGAP_FAR,
    /// default 8; set it after <see cref="SkipGap"/>, which sets both).</summary>
    public static int SkipGapFar
    {
        get => MeshRenderer.GpuInstSkipGapFar; set => MeshRenderer.GpuInstSkipGapFar = Math.Max(1, value);
    }
    /// <summary>[wyrdmark-flora] Multi-draw calls the pools issued so far (runs of entries).</summary>
    public static long IndirectCalls => MeshRenderer.GpuInstIndirectCalls;
}
