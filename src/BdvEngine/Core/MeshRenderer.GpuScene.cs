using System.Numerics;
using BdvEngine.Rhi;
using Silk.NET.OpenGL;

namespace BdvEngine;

/// <summary>
/// [wave 3 perf] The GPU scene lane (WebGPU only; docs/WEBGPU.md, package 11). Plain opaque <see cref="MeshComponent"/>s of the
/// normal render path (not three.js order / automatic batching) keep their transforms in persistent GPU buffers
/// (<see cref="RhiGpuScene"/>), are frustum-culled by a compute pass against the camera and the sun's light box (the CPU's
/// plane test on the same planes) and drawn per (mesh, material) bucket with ONE indirect draw of the material's instanced
/// program — the program GL's automatic instancing uses for the same objects. Static objects cost a matrix compare per
/// frame on the CPU and nothing else; draw calls no longer grow with the object count.
/// <para><b>Static shadow cache.</b> Shadow casters unchanged for <see cref="RhiGpuScene.StaticFrames"/> frames are rendered
/// into a cached depth map once; each frame the cache is copied into the shadow map and only the dynamic casters (and every
/// caster of the other lanes: skinned, instanced components …) are drawn on top. Depth is a min over casters, so the
/// result is the uncached map. The cache is re-baked when the light box (light view-projection, resolution) changes, a
/// baked caster changes (moves, leaves, changes mesh / material / shadow state) or enough casters became static.</para>
/// Kill switches: <c>BDV_WEBGPU_GPUSCENE=0</c> (the CPU lanes, as on GL), <c>BDV_WEBGPU_SHADOWCACHE=0</c>.
/// </summary>
internal sealed partial class MeshRenderer
{
    internal static bool GpuSceneEnabled = Environment.GetEnvironmentVariable("BDV_WEBGPU_GPUSCENE") != "0";
    internal static bool ShadowCacheEnabled = Environment.GetEnvironmentVariable("BDV_WEBGPU_SHADOWCACHE") != "0";
    /// <summary>[check] Ask the next GPU-scene render to record the per-object visibility (see <see cref="GpuCullCheck"/>).</summary>
    internal static bool GpuCullCheckRequested;

    private RhiGpuScene? _gs;
    private bool _gsActive, _gsShadows, _gsCollect, _gsSortOpaque;
    private int _gsCount;
    private int _gsShadowMode;          // RhiGpuScene.RecordCull's shadowMode this render
    private GpuTexture? _shadowCache;   // the static casters' depth (WebGPU)
    private bool _shadowCacheValid;
    private Matrix4x4 _shadowCacheLvp;
    private GpuTexture? _shadowCacheFor;
    private int[] _bucketShadowSig = Array.Empty<int>();
    /// <summary>[stats] Static shadow cache bakes so far (all renderers).</summary>
    internal static long ShadowCacheBakes, ShadowCacheHits;
    /// <summary>[check] Last cull check: (component, visible to the camera, visible to the light) for every GPU-scene record,
    /// with the CPU frustum test's answers for the same frustums.</summary>
    internal static List<(MeshComponent comp, bool gpuCam, bool gpuLight, bool cpuCam, bool cpuLight)>? LastCullCheck;
    private Frustum _gsCamF, _gsLightF;
    private readonly Frustum[] _gsCascF = new Frustum[RhiGpuScene.MaxCascades];   // [shadows]
    private bool _gsCheck;
    private static readonly bool GpuSceneLog = Environment.GetEnvironmentVariable("BDV_GPUSCENE_LOG") == "1";

    /// <summary>Can this _queue entry draw from the GPU scene? (Everything the instanced program draws exactly like the
    /// one-by-one lanes: opaque / cutout, default depth state, no per-object overrides, not mirrored, indexed triangles.)</summary>
    private bool GpuEligible(Mesh mesh, Material mat, bool sortOpaque)
    {
        if (mesh.InstanceCount >= 0 || mesh.IsSkinned || mesh.Primitive != PrimitiveType.Triangles || !mesh.Indexed)
            return false;
        if (mat.IsTransparent || mat.TwoPassTransparent || mat.HasRawState || !mat.DepthTest || !mat.WritesDepth || mat.NeedsSceneColor)
            return false;   // [materials] transmissive
        if (mat.Blend is not (BlendMode.Opaque or BlendMode.Cutout))
            return false;
        if (sortOpaque && mat.RenderOrder != 0)
            return false;
        if (!HasInstancedProgram(mat))
            return false;   // [integration] (the scene walk runs before the frame variant is known)
        if (mat.CastShadows && ShadowShaderFor(mat, SurfaceVariant.Instanced) == null && mat.CustomShader != null && mat.CustomShader is not MeshShader)
            return false;
        return true;
    }

    /// <summary>Before the scene walk: will this render collect plain opaque meshes into the GPU scene?</summary>
    private void GpuSceneBeginCollect(WorldEnvironment env)
    {
        _gsActive = false;
        _gsCount = 0;
        _gsCollect = GpuSceneEnabled && Gfx.IsRhi && env.Instancing && !env.Transparency.ThreeOrder && !_autoBatch && Gfx.Rhi is { } rhi && RhiGpuScene.Supported(rhi.Device);
        if (!_gsCollect)
            return;
        _gs ??= new RhiGpuScene(Gfx.Rhi!);
        _gs.BeginFrame(_frame);
        _gsSortOpaque = env.Transparency.SortOpaque;
    }

    /// <summary>The scene walk found <paramref name="mc"/> (no per-object shadow overrides): record it in the GPU scene and
    /// return true, or false when its (mesh, material) can't draw from there (it then joins the CPU lanes).</summary>
    private bool GpuCollect(MeshComponent mc, in Matrix4x4 world) => GpuCollect(mc, world, mc.Material.CastShadows);

    /// <summary>[malleus-perf2] <see cref="GpuCollect(MeshComponent, in Matrix4x4)"/> with the record's own cast flag (a
    /// component overriding <see cref="MeshComponent.CastShadows"/>; the GPU scene keeps a cast flag per record).</summary>
    private bool GpuCollect(MeshComponent mc, in Matrix4x4 world, bool casts)
    {
        var mesh = mc.Mesh;
        var mat = mc.Material;
        var gs = _gs!;
        var k = gs.Buckets[gs.BucketFor(mc, mesh, mat)];
        if (k.OkFrame != _frame)
        {
            k.Ok = GpuEligible(mesh, mat, _gsSortOpaque);
            k.OkFrame = _frame;
        }
        if (!k.Ok)
            return false;
        // GL's lanes draw a (mesh, material) pair with fewer than InstanceThreshold copies one by one with the static program
        // and the rest instanced: the GPU scene (instanced program) takes the pairs GL instances (by last frame's count), so
        // a lone object keeps the program — and the exact depth values — it has on GL
        if (k.SeenFrame != _frame)
        {
            k.SeenLast = k.SeenFrame == _frame - 1 ? k.SeenNow : 0;
            k.SeenNow = 0;
            k.SeenFrame = _frame;
        }
        k.SeenNow++;
        if (k.SeenLast < InstanceThreshold)
            return false;
        if (_mirrorAware && world.GetDeterminant() < 0f)
            return false;
        gs.Touch(mc, world, mesh, mat, casts);   // [malleus-perf2]
        _gsCount++;
        return true;
    }

    /// <summary>After the walk: finish this render's GPU-scene lane and record its cull pass (before the shadow pass).</summary>
    private void GpuScenePrepare(Camera cam, WorldEnvironment env, int vw, int vh, in Frustum camFrustum, bool shadows)
    {
        if (!_gsCollect || _gs == null)
            return;
        var rhi = Gfx.Rhi!;
        int n = _gsCount;
        _gs.EndCollect();
        if (n == 0)
        {
            _shadowCacheValid = false;
            return;
        }
        _gsActive = true;


        // the sun's light box, exactly as RenderShadowPass's BeginPass will compute it
        var sc = env.Shadows;
        _gsShadows = shadows && _csmCount == 0;   // [shadows] cascades cull their GPU-scene casters per cascade (MeshRenderer.Shadows)
        Frustum? light = null;
        Matrix4x4 lvp = default;
        if (_gsShadows)
        {
            lvp = ShadowMap.PassLightViewProj(sc.Focus ?? cam.Target, env.Sun.Direction, sc.Distance, sc.Resolution, sc.Near, sc.Far, sc.LightDistance,
                                              sc.SnapToTexels, sc.DistanceY, glDepth: sc.Filter == ShadowFilter.Three);
            light = new Frustum(lvp);
        }
        // the static shadow cache: bake when the light box, the baked set or the casters' depth state changed
        _gsShadowMode = 0;
        var mapTex = _gsShadows && _shadowMap != null ? rhi.GpuTextureOf(_shadowMap.DepthTexture) : null;
        if (mapTex != null && ShadowCacheEnabled && (mapTex.Usage & TextureUsage.CopyDst) != 0)
        {
            bool sigChanged = BucketShadowSignatures();
            bool bake = !_shadowCacheValid || lvp != _shadowCacheLvp || !ReferenceEquals(mapTex, _shadowCacheFor) || _gs.StaticDirty || sigChanged
                        || _gs.Promotable > Math.Max(64, _gs.CasterCount / 20);
            if (bake)
            {
                if (_shadowCache == null || _shadowCache.Width != mapTex.Width || _shadowCache.Height != mapTex.Height || _shadowCache.Format != mapTex.Format)
                {
                    if (_shadowCache != null)
                        rhi.Bury(_shadowCache);
                    _shadowCache = rhi.Device.CreateTexture(TextureDesc.D2(mapTex.Width, mapTex.Height, mapTex.Format, TextureUsage.CopySrc | TextureUsage.CopyDst, label: "shadow-static-cache"));
                }
                _gs.MarkStaticForBake();
                _shadowCacheLvp = lvp;
                _shadowCacheFor = mapTex;
                _shadowCacheValid = true;   // baked by this render's shadow pass
                _gsShadowMode = 2;
            }
            else
                _gsShadowMode = 1;
        }
        else if (_shadowCacheValid || _gs.StaticDirty)
        {
            _shadowCacheValid = false;
            _gs.ClearStatic();
        }
        _gsCheck = GpuCullCheckRequested;
        if (_gsCheck)
        {
            _gsCamF = camFrustum;
            _gsLightF = light ?? camFrustum;
        }
        // [shadows] sun cascades: the compute cull sorts every caster into the cascades whose box holds it
        if (shadows && _csmCount > 0)
        {
            for (int c = 0; c < _csmCount; c++)
                _gsCascF[c] = new Frustum(_csm!.Fit[c].ViewProj);
            _gs.RecordCull(camFrustum, null, _cullingEnabled, 0, _gsCascF.AsSpan(0, Math.Min(_csmCount, RhiGpuScene.MaxCascades)), check: _gsCheck);
        }
        else
            _gs.RecordCull(camFrustum, light, _cullingEnabled, _gsShadowMode, check: _gsCheck);
        if (GpuSceneLog && (_frame % 60) == 0)
            Console.WriteLine($"[gpuscene] frame {_frame}: {n} objects, {_gs.Buckets.Count} buckets, casters {_gs.CasterCount}, shadow mode {_gsShadowMode}, cache bakes {ShadowCacheBakes} hits {ShadowCacheHits}");
    }

    /// <summary>Per-bucket shadow state a baked depth map depends on (cast flag, cutout, cull faces, shadow program, mesh
    /// data); true when any changed since the last call.</summary>
    private bool BucketShadowSignatures()
    {
        var bs = _gs!.Buckets;
        if (_bucketShadowSig.Length < bs.Count)
            Array.Resize(ref _bucketShadowSig, Math.Max(bs.Count, _bucketShadowSig.Length * 2));
        bool changed = false;
        for (int b = 0; b < bs.Count; b++)
        {
            var k = bs[b];
            if (k.Casters <= 0 && _bucketShadowSig[b] == 0)
                continue;   // (pairs drawn on the CPU lanes: nothing baked)
            var m = k.Mat;
            int sig = k.Casters <= 0 ? 0 : HashCode.Combine(m.CastShadows, m.EffectiveCutoff, m.EffectiveCutoff > 0f ? m.DiffuseTexture : null, m.ShadowFaces,
                                       ShadowShaderFor(m, SurfaceVariant.Instanced), k.Mesh.DataVersion, k.FirstIndex, k.IndexCount);
            if (_bucketShadowSig[b] != sig)
            {
                _bucketShadowSig[b] = sig;
                changed = true;
            }
        }
        return changed;
    }

    /// <summary>The opaque GPU-scene buckets: one indirect draw each with the material's instanced program.</summary>
    private void DrawGpuSceneOpaque(in FrameParams frame)
    {
        if (!_gsActive)
            return;
        var gs = _gs!;
        RenderStats.Lane = "opaque.gpuscene";
        ResetFrontFace();
        InstancedMeshShader? bound = null;
        var bs = gs.Buckets;
        for (int b = 0; b < bs.Count; b++)
        {
            var k = bs[b];
            if (k.Count <= 0)
                continue;
            if (_cutPhase != 0 && !PhaseOk(k.Mat))
                continue;   // [malleus-perf2] cutout-last
            var shader = InstancedShaderFor(k.Mat)!;
            if (!ReferenceEquals(shader, bound))
            {
                shader.Use();
                shader.SetFrame(frame);
                bound = shader;
            }
            ApplyState(k.Mat);
            shader.SetMaterial(k.Mat);
            k.Mesh.BindInstanceBuffer(gs.InstanceBuffer);
            k.Mesh.DrawIndirectGpu(gs.Args!, gs.ArgsOffset(0, b), k.Count);
        }
        RestoreState();
        RenderStats.Lane = "";
    }

    /// <summary>The GPU-scene shadow casters, inside the shadow pass (after <see cref="ShadowMap.BeginPass(Vector3, Vector3, float, float?, float?, float?, bool, float?, bool)"/>):
    /// with the static cache, bake it (static casters, then a copy) or restore it (a copy instead of the clear), then the
    /// dynamic casters.</summary>
    private void DrawGpuSceneShadows(ShadowMap map, in Matrix4x4 lvp, Camera cam)
    {
        if (!_gsActive || !_gsShadows)
            return;
        var rhi = Gfx.Rhi!;
        var gs = _gs!;
        RenderStats.Lane = "shadow.gpuscene";
        if (_gsShadowMode != 0)
        {
            // GpuScenePrepare checked the map texture (the one the cache belongs to, copyable)
            var mapTex = rhi.GpuTextureOf(map.DepthTexture)!;
            if (_gsShadowMode == 2)
            {
                ShadowBuckets(2, lvp, cam);                 // the static casters into the (cleared) map
                rhi.ResolveClears();                        // a map no static caster touched still gets its clear
                rhi.CopyTexture(mapTex, _shadowCache!);     // … and into the cache
                ShadowCacheBakes++;
            }
            else
            {
                rhi.DiscardPendingClears();                 // the cache replaces the clear
                rhi.CopyTexture(_shadowCache!, mapTex);
                ShadowCacheHits++;
            }
        }
        ShadowBuckets(1, lvp, cam);
        RenderStats.Lane = "";
    }

    private void ShadowBuckets(int output, in Matrix4x4 lvp, Camera cam)
    {
        var gs = _gs!;
        ResetFrontFace();   // (never mirrored)
        Shader? bound = null;
        var bs = gs.Buckets;
        for (int b = 0; b < bs.Count; b++)
        {
            var k = bs[b];
            if (k.Casters <= 0)
                continue;
            var mat = k.Mat;
            ShadowCull(mat);
            var custom = ShadowShaderFor(mat, SurfaceVariant.Instanced);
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
            k.Mesh.BindInstanceBuffer(gs.InstanceBuffer);
            k.Mesh.DrawIndirectGpu(gs.Args!, gs.ArgsOffset(output, b), k.Casters);
        }
    }

    /// <summary>[check] After a render with <see cref="GpuCullCheckRequested"/>: the GPU's per-object visibility next to the
    /// CPU frustum test (<see cref="InView"/>) for the same frustums.</summary>
    internal void GpuCullCheck()
    {
        if (!_gsCheck || _gs == null)
            return;
        _gsCheck = false;
        var list = new List<(MeshComponent, bool, bool, bool, bool)>();
        foreach (var (comp, vis) in _gs.CheckVisible())
        {
            var w = comp.Owner?.BakedWorldMatrix ?? Matrix4x4.Identity;
            bool cpuCam = InView(_gsCamF, comp.Mesh, w), cpuLight = _gsShadows && comp.Material.CastShadows && InView(_gsLightF, comp.Mesh, w);
            list.Add((comp, (vis & 1) != 0, (vis & 2) != 0, cpuCam, cpuLight));
        }
        LastCullCheck = list;
    }

    /// <summary>[check] Run the cull check of this render (if requested) and publish its summary.</summary>
    private void GpuSceneAfterRender()
    {
        if (!_gsCheck)
            return;
        GpuCullCheck();
        GpuCullCheckRequested = false;
        var l = LastCullCheck!;
        int camG = l.Count(x => x.gpuCam), camC = l.Count(x => x.cpuCam), litG = l.Count(x => x.gpuLight), litC = l.Count(x => x.cpuLight);
        int bad = l.Count(x => x.gpuCam != x.cpuCam || x.gpuLight != x.cpuLight);
        GpuSceneDiagnostics.LastCullCheck = $"objects={l.Count} cam_gpu={camG} cam_cpu={camC} light_gpu={litG} light_cpu={litC} mismatches={bad}";
    }

    private void DisposeGpuScene()
    {
        _gs?.Dispose();
        _shadowCache?.Dispose();
    }
}

/// <summary>[wave 3 perf] Diagnostics of the WebGPU GPU scene (MeshRenderer.GpuScene): the culling check
/// (<c>tools/check_webgpu.cs</c>) and the static shadow cache's counters.</summary>
public static class GpuSceneDiagnostics
{
    /// <summary>The next GPU-scene render records which objects the GPU found visible and compares them with the CPU
    /// frustum test for the same frustums (a blocking readback): <see cref="LastCullCheck"/>.</summary>
    public static void RequestCullCheck() => MeshRenderer.GpuCullCheckRequested = true;
    /// <summary>"objects=N cam_gpu=… cam_cpu=… light_gpu=… light_cpu=… mismatches=K" after a requested check, else null.</summary>
    public static string? LastCullCheck
    {
        get; internal set;
    }
    public static long ShadowCacheBakes => MeshRenderer.ShadowCacheBakes;
    public static long ShadowCacheHits => MeshRenderer.ShadowCacheHits;
    public static bool Enabled => MeshRenderer.GpuSceneEnabled;
    /// <summary>[malleus-gfx] Switch the GPU-driven scene (compute-culled indirect draws) on / off live — an A/B for rendering
    /// faults (REQUESTS #152c: things vanishing as the camera turns); off = every mesh drawn by the CPU path.</summary>
    public static void SetEnabled(bool on) => MeshRenderer.GpuSceneEnabled = on;
}
