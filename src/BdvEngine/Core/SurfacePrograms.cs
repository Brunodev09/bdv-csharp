namespace BdvEngine;

/// <summary>
/// [integration] The built-in surface programs (Unlit / Lit / Pbr × static / instanced / skinned) per frame variant
/// (<see cref="SurfaceFrame"/>), shared by every <see cref="MeshRenderer"/> of the process (world, camera passes,
/// reflections, render targets, probe captures): a variant is compiled once, on the first frame that renders with it,
/// and found again with one array read. The hooked / physical programs have the same structure per material program set
/// (<see cref="SurfaceHookPrograms"/>).
/// <para>Every renderer binds a program's frame uniforms (<see cref="MeshShader.SetFrame"/>) whenever it starts drawing
/// with it, so sharing programs between renderers is safe (the hooked programs have always been shared).</para>
/// </summary>
internal static class SurfacePrograms
{
    private const int Unlit = 0, Lit = 1, Pbr = 2, InstUnlit = 3, InstLit = 4, InstPbr = 5, SkinLit = 6, SkinPbr = 7, Families = 8;
    private static readonly MeshShader?[] _p = new MeshShader?[Families * SurfaceFrame.Count];

    /// <summary>The one-draw-per-object program of a built-in model for frame variant <paramref name="frameKey"/>.</summary>
    public static MeshShader Static(MaterialShading s, int frameKey) => s switch
    {
        MaterialShading.Unlit => Get(Unlit, SurfaceFrame.Solid(frameKey) ? SurfaceFrame.SolidBit : 0),   // [malleus-perf2] (the solid bit)
        MaterialShading.Pbr => Get(Pbr, frameKey),
        _ => Get(Lit, frameKey),
    };

    /// <summary>The instanced program of a built-in model for frame variant <paramref name="frameKey"/>.</summary>
    public static InstancedMeshShader Instanced(MaterialShading s, int frameKey) => (InstancedMeshShader)(s switch
    {
        MaterialShading.Unlit => Get(InstUnlit, SurfaceFrame.Solid(frameKey) ? SurfaceFrame.SolidBit : 0),   // [malleus-perf2]
        MaterialShading.Pbr => Get(InstPbr, frameKey),
        _ => Get(InstLit, frameKey),
    });

    /// <summary>The skinned program of a built-in model (Unlit hookless skinned meshes keep rendering with Lit).</summary>
    public static SkinnedMeshShader Skinned(MaterialShading s, int frameKey)
        => (SkinnedMeshShader)Get(s == MaterialShading.Pbr ? SkinPbr : SkinLit, frameKey);

    private static MeshShader Get(int family, int frameKey)
    {
        int k = SurfaceFrame.For(MaterialShading.Lit, frameKey);   // the legacy models never read the probe
        int i = family * SurfaceFrame.Count + k;
        return _p[i] ??= family switch
        {
            Unlit => new UnlitMeshShader(),
            Lit => new LitMeshShader(k),
            Pbr => new PbrMeshShader(k),
            InstUnlit => new InstancedUnlitMeshShader(),
            InstLit => new InstancedLitMeshShader(k),
            InstPbr => new InstancedPbrMeshShader(k),
            SkinLit => new SkinnedLitMeshShader(k),
            _ => new SkinnedPbrMeshShader(k),
        };
    }

    // [wyrdmark-gpuinst] GPU-instance twins of the instanced programs (InstancePool draws), per (model, frame variant, record
    // layout, dither)
    private static readonly Dictionary<(int family, int frameKey, string layout, bool dither), InstancedMeshShader> _gi = new();

    /// <summary>[wyrdmark-gpuinst] The GPU-instance twin of <see cref="Instanced"/> for a pool's record layout.</summary>
    internal static InstancedMeshShader GpuInstanced(MaterialShading s, int frameKey, GpuInstLayout lay, bool dither)
    {
        int fam = s switch
        {
            MaterialShading.Unlit => InstUnlit,
            MaterialShading.Pbr => InstPbr,
            _ => InstLit
        };
        int k = fam == InstUnlit ? (SurfaceFrame.Solid(frameKey) ? SurfaceFrame.SolidBit : 0) : SurfaceFrame.For(MaterialShading.Lit, frameKey);
        var key = (fam, k, lay.Key, dither);
        if (_gi.TryGetValue(key, out var p))
            return p;
        p = fam switch
        {
            InstUnlit => new InstancedUnlitMeshShader(lay, dither),
            InstPbr => new InstancedPbrMeshShader(k, lay, dither),
            _ => new InstancedLitMeshShader(k, lay, dither),
        };
        return _gi[key] = p;
    }

    // [perf] camera cutout depth pre-pass programs for built-in (hookless) cutout materials: exact same vertex stage
    // as the colour pass, minimal alpha-test fragment stage
    private static MeshShader? _preStatic;
    private static InstancedMeshShader? _preInst;
    private static SkinnedMeshShader? _preSkin;
    private static readonly Dictionary<(string layout, bool dither), InstancedMeshShader> _giPre = new();

    internal static MeshShader PrepassStatic()
        => _preStatic ??= new HookedMeshShader("surf_prepass_static", SurfaceGlsl.StaticVert, SurfaceGlsl.BuiltinDepthFrag, unlit: true, -1, 0, MaterialShading.Unlit);
    internal static InstancedMeshShader PrepassInstanced()
        => _preInst ??= new HookedInstancedShader("surf_prepass_instanced", SurfaceGlsl.InstancedVert, SurfaceGlsl.BuiltinDepthFrag, unlit: true, -1, 0, MaterialShading.Unlit);
    internal static SkinnedMeshShader PrepassSkinned()
        => _preSkin ??= new HookedSkinnedShader("surf_prepass_skinned", SurfaceGlsl.SkinnedVert, SurfaceGlsl.BuiltinDepthFrag, unlit: true, -1, 0, MaterialShading.Unlit);
    internal static InstancedMeshShader GpuInstPrepass(GpuInstLayout lay, bool dither)
    {
        var key = (lay.Key, dither);
        if (_giPre.TryGetValue(key, out var p))
            return p;
        return _giPre[key] = new HookedInstancedShader("gi_surf_prepass_" + lay.Key + (dither ? "_d" : ""),
            GpuInstGlsl.Vertex(SurfaceGlsl.InstancedVert, lay), GpuInstGlsl.Fragment(SurfaceGlsl.BuiltinDepthFrag, dither), unlit: true, -1, 0, MaterialShading.Unlit);
    }

    /// <summary>Tag a built-in program with its variant (diagnostics, budget reports) and count it.</summary>
    internal static void Tag(Shader s, int frameKey)
    {
        s.VariantTag = SurfaceFrame.Tag(frameKey);
        SurfaceFrame.Created(frameKey);
    }

    /// <summary>Programs created so far (for gates).</summary>
    internal static int Count
    {
        get
        {
            int n = 0;
            foreach (var p in _p)
            if (p != null)
                n++;
            return n;
        }
    }
}
