using System.Numerics;
using System.Runtime.CompilerServices;
using BdvEngine.Rhi;
using Silk.NET.OpenGL;

namespace BdvEngine;

/// <summary>
/// [malleus-perf2] The static-caster cache of the sun cascades (WebGPU; <see cref="ShadowSettings.StaticCasterCache"/>, OFF by
/// default — MALLEUS's casters sway, measured 0 ms — <c>BDV_SHADOW_STATIC_CACHE=1|0</c> overrides it). A cascade's depth is the per-texel minimum over its casters, whatever the
/// order: so the casters that have not changed for <see cref="StillFrames"/> frames and draw with the plain depth program
/// (no vertex hook, no custom shader, no alpha test, not skinned) are rendered once into a cache layer, and every later
/// render of that cascade with the SAME light matrix (bit for bit) and the same static set copies the cache layer in and
/// draws only the other casters on top — the map is the uncached map, texel for texel. A cascade re-fitted to a moved camera
/// (another matrix), a static caster that moves / changes / leaves, or a caster that becomes static re-bakes it.
/// <para>What it saves: the far cascades are re-fitted only when the camera leaves their slack (they keep their matrix while
/// you walk), and every cascade keeps its matrix while the camera stands still — their static scenery (terrain, buildings,
/// rocks) is then drawn once instead of every render. The GPU-scene static cache does the same for the single sun box.</para>
/// </summary>
internal sealed partial class MeshRenderer
{
    internal static readonly bool? ShadowStaticCacheEnv = Environment.GetEnvironmentVariable("BDV_SHADOW_STATIC_CACHE") switch { "0" => false, "1" => true, _ => null };
    /// <summary>[malleus-perf2] Surface programs skip a point / spot light's maths where the fragment is beyond the light's
    /// range (its radiance there is exactly 0 either way: the same picture). <c>BDV_LIGHT_RANGE_CUT=0</c> off.</summary>
    internal static readonly bool LightRangeCut = Environment.GetEnvironmentVariable("BDV_LIGHT_RANGE_CUT") != "0";
    internal static bool? LightRangeCutAB;
    /// <summary>[malleus-perf2] RenderAB's flip (null = as configured).</summary>
    internal static bool? ShadowCacheAB;
    internal static bool ShadowCacheCurrent;
    /// <summary>[stats] Cascade renders that baked / reused the static cache (all renderers).</summary>
    internal static long CascadeCacheBakes, CascadeCacheHits;
    /// <summary>Frames a caster must stay unchanged to count as static.</summary>
    private const int StillFrames = 30;

    private GpuTexture? _cscCache, _cscFor;
    private readonly Matrix4x4[] _cscLvp = new Matrix4x4[CascadedShadowMap.MaxCascades];
    private readonly long[] _cscSig = new long[CascadedShadowMap.MaxCascades];
    private readonly bool[] _cscValid = new bool[CascadedShadowMap.MaxCascades];
    /// <summary>The cascade pass draws: 0 = every caster, 1 = the static ones only, 2 = the others only.</summary>
    private int _shadowSel;
    private bool _cscWarned;

    /// <summary>Plain-depth casters: what the static cache may hold (their depth depends only on transform and mesh).</summary>
    private static bool PlainDepth(Material mat, SurfaceVariant v)
        => mat.CustomShader == null && mat.EffectiveCutoff <= 0f && ShadowShaderFor(mat, v) == null;

    private const long Golden = unchecked((long)0x9E3779B97F4A7C15UL);
    private static long Mix(long h)
    {
        h ^= (long)((ulong)h >> 33);
        h *= unchecked((long)0xff51afd7ed558ccdUL);
        h ^= (long)((ulong)h >> 33);
        return h;
    }

    /// <summary>Is this mesh caster static this frame? (Its tracking is updated once per render.)</summary>
    private bool StillCaster(MeshComponent? mc, in Matrix4x4 world, Mesh mesh, Material mat)
    {
        if (mc == null || mesh.IsSkinned || mesh.InstanceCount >= 0 || !PlainDepth(mat, SurfaceVariant.Static))
            return false;
        if (mc.ScFrame != _frame)
        {
            var ver = (mesh.DataVersion, mesh.DrawStart, mesh.DrawCount);   // (vertex edits and draw ranges)
            bool same = mc.ScWorld == world && ReferenceEquals(mc.ScMesh, mesh) && mc.ScMeshVersion == ver && ReferenceEquals(mc.ScMat, mat)
                        && mc.ScFaces == mat.ShadowFaces;
            if (same)
            {
                if (mc.ScStill < int.MaxValue)
                    mc.ScStill++;
            }
            else
            {
                mc.ScStill = 0;
                mc.ScEpoch++;
                mc.ScWorld = world;
                mc.ScMesh = mesh;
                mc.ScMeshVersion = ver;
                mc.ScMat = mat;
                mc.ScFaces = mat.ShadowFaces;
            }
            mc.ScFrame = _frame;
        }
        return mc.ScStill >= StillFrames;
    }

    /// <summary>Is this instanced component static this frame?</summary>
    private bool StillCaster(InstancedMeshComponent c, in Matrix4x4 world)
    {
        if (!PlainDepth(c.Material, SurfaceVariant.Instanced) || c.Mesh.InstanceCount >= 0)
            return false;
        if (c.ScFrame != _frame)
        {
            var sm = c.ShadowMesh;
            var ver = (c.Mesh.DataVersion, c.Mesh.DrawStart, c.Mesh.DrawCount, sm?.DataVersion ?? 0, sm?.DrawStart ?? 0, sm?.DrawCount ?? 0);
            bool same = c.ScWorld == world && c.ScMatrixVersion == c.MatrixVersion && ReferenceEquals(c.ScMesh, c.Mesh) && c.ScMeshVersion == ver
                        && ReferenceEquals(c.ScShadowMesh, c.ShadowMesh) && ReferenceEquals(c.ScMat, c.Material) && c.ScFaces == c.Material.ShadowFaces
                        && c.ScShadowN == c.ShadowInstances && c.ScFarN == (c.FarCascadeShadowCount ?? -1);
            if (same)
            {
                if (c.ScStill < int.MaxValue)
                    c.ScStill++;
            }
            else
            {
                c.ScStill = 0;
                c.ScEpoch++;
                c.ScWorld = world;
                c.ScMatrixVersion = c.MatrixVersion;
                c.ScMesh = c.Mesh;
                c.ScMeshVersion = ver;
                c.ScShadowMesh = c.ShadowMesh;
                c.ScMat = c.Material;
                c.ScFaces = c.Material.ShadowFaces;
                c.ScShadowN = c.ShadowInstances;
                c.ScFarN = c.FarCascadeShadowCount ?? -1;
            }
            c.ScFrame = _frame;
        }
        return c.ScStill >= StillFrames;
    }

    /// <summary>The static set of cascade <paramref name="i"/> as one order-independent signature (count in <paramref name="n"/>).</summary>
    private long StaticSignature(int i, in Frustum f, out int n)
    {
        long sig = 0;
        n = 0;
        for (int qi = 0; qi < _queue.Count; qi++)
        {
            var r = _queue[qi];
            if (!r.mat.CastShadows || !InView(f, r.mesh, r.world))
                continue;
            var mc = _queueComps[qi];
            if (!StillCaster(mc, r.world, r.mesh, r.mat))
                continue;
            sig += Mix((long)RuntimeHelpers.GetHashCode(mc!) * Golden ^ mc!.ScEpoch);
            n++;
        }
        for (int qi = 0; qi < _queueFlags.Count; qi++)
        {
            var r = _queueFlags[qi];
            if (!r.cast || !InView(f, r.mesh, r.world))
                continue;
            var mc = _queueFlagComps[qi];
            if (!StillCaster(mc, r.world, r.mesh, r.mat))
                continue;
            sig += Mix((long)RuntimeHelpers.GetHashCode(mc!) * Golden ^ mc!.ScEpoch ^ 0x55);
            n++;
        }
        for (int ci = 0; ci < _instComps.Count; ci++)
        {
            var (w, c) = _instComps[ci];
            int sn = c.ShadowInstancesFor(i);
            if (sn <= 0 || !c.Material.CastShadows || !ComponentInView(f, c) || !StillCaster(c, w))
                continue;
            sig += Mix((long)RuntimeHelpers.GetHashCode(c) * Golden ^ c.ScEpoch ^ ((long)sn << 32));
            n++;
        }
        return sig ^ Mix(n + 0x1234);
    }

    /// <summary>For the casters of the CPU lanes during a cached cascade pass: does <paramref name="mc"/> draw in this half?</summary>
    private bool ShadowSelOk(MeshComponent? mc, in Matrix4x4 world, Mesh mesh, Material mat)
        => _shadowSel == 0 || (_shadowSel == 1) == StillCaster(mc, world, mesh, mat);
    private bool ShadowSelOk(InstancedMeshComponent c, in Matrix4x4 world)
        => _shadowSel == 0 || (_shadowSel == 1) == StillCaster(c, world);

    /// <summary>Render cascade <paramref name="i"/>'s depth, through the static cache when it applies. Returns false when the
    /// caller must render it the plain way.</summary>
    private bool RenderCascadeCached(int i, in Matrix4x4 lvp, Camera cam, WorldEnvironment env)
    {
        ShadowCacheCurrent = ShadowStaticCacheEnv ?? env.Shadows.StaticCasterCache;
        if (!(ShadowCacheAB ?? ShadowCacheCurrent) || Gfx.Rhi is not { } rhi || _csm == null)
            return false;
        var live = rhi.GpuTextureOf(_csm.DepthTexture);
        if (live == null || (live.Usage & (TextureUsage.CopySrc | TextureUsage.CopyDst)) != (TextureUsage.CopySrc | TextureUsage.CopyDst))
        {
            if (live != null && !_cscWarned)
            {
                _cscWarned = true;
                Console.WriteLine($"[shadows] the cascade array can't be copied (usage {live.Usage}): static-caster cache off");
            }
            return false;
        }
        var f = new Frustum(lvp);
        long sig = StaticSignature(i, f, out int n);
        if (n == 0)
        {
            _cscValid[i] = false;
            return false;
        }
        if (!ReferenceEquals(live, _cscFor) || _cscCache == null || _cscCache.Width != live.Width || _cscCache.DepthOrLayers != live.DepthOrLayers || _cscCache.Format != live.Format)
        {
            if (_cscCache != null)
                rhi.Bury(_cscCache);
            _cscCache = rhi.Device.CreateTexture(new TextureDesc
            {
                Width = live.Width,
                Height = live.Height,
                DepthOrLayers = live.DepthOrLayers,
                MipLevels = 1,
                Format = live.Format,
                Usage = TextureUsage.CopySrc | TextureUsage.CopyDst,
                Dimension = TextureDimension.D2,
                SampleCount = 1,
                Label = "cascade-static-cache",
            });
            _cscFor = live;
            Array.Clear(_cscValid);
        }
        _csm.BeginPass(i);
        if (_cscValid[i] && _cscLvp[i] == lvp && _cscSig[i] == sig)
        {
            rhi.DiscardPendingClears();   // the cache replaces the clear
            rhi.ComputeEncoder().CopyTextureToTexture(_cscCache, live, live.Width, live.Height, 0, 0, i, i);
            CascadeCacheHits++;
        }
        else
        {
            _shadowSel = 1;
            try
            {
                DrawShadowView(lvp, cam, env.Instancing, ShadowViewKind.Light);
            }   // the static casters into the cleared layer
            finally { _shadowSel = 0; }
            _gl.Enable(EnableCap.CullFace);
            _gl.CullFace(TriangleFace.Front);   // (the pass's own cull state for the second half)
            rhi.ResolveClears();                                              // (cleared even when they drew nothing)
            rhi.ComputeEncoder().CopyTextureToTexture(live, _cscCache, live.Width, live.Height, 0, 0, i, i);
            _cscValid[i] = true;
            _cscLvp[i] = lvp;
            _cscSig[i] = sig;
            CascadeCacheBakes++;
        }
        _shadowSel = 2;
        try
        {
            DrawShadowView(lvp, cam, env.Instancing, ShadowViewKind.Light);
        }   // the other casters on top
        finally { _shadowSel = 0; }
        _csm.EndPass();
        return true;
    }

    private void DisposeShadowCache()
    {
        _cscCache?.Dispose();
        _cscCache = null;
    }
}
