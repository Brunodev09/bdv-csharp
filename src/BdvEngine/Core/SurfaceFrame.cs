using System.Text;

namespace BdvEngine;

/// <summary>
/// [integration] The frame-wide resources a surface program samples, as a compile-time variant key (the role of Unity's
/// shader keywords / Unreal's permutation domain / Godot 4's scene shader variants). A program declares and samples ONLY
/// what its frame configuration uses — the sun's shadow (none / the single box / the cascade array), the shadowed spot
/// lights (0–2, one depth array), the point-light cube array, the image-based light probe — so a texture-heavy material
/// never pays sampler slots for frame features the scene does not have, and a frame without a feature runs no code for it.
///
/// <para><b>Key.</b> <c>sun + 3·spots + 9·point + 18·ibl</c>: 36 values, of which a program family only distinguishes the
/// dimensions it reads (<see cref="For"/>: Unlit / Normal programs ignore all of them, the legacy Lit / Pbr models the
/// probe). Programs exist only for keys a scene actually renders with (created on first use, cached in flat arrays indexed
/// by the key: a steady-state lookup is an array read, no allocation). A scene that never changes its shadow / probe setup
/// compiles one variant per material program, exactly as before.</para>
/// <para>Scene colour (<c>u_sceneColor</c>) is the material's own feature (<see cref="PhysFeature.Transmission"/>) and the joint
/// buffer only exists in skinned vertex stages: neither is part of the key.</para>
/// </summary>
internal static class SurfaceFrame
{
    public const int Count = 288;   // [wyrdmark-perf-render] × 2: Csm5Bit · [perf] × 2: PcssBit
    public const int SunNone = 0, SunBox = 1, SunCascades = 2;
    /// <summary>[malleus-perf2] Added to a key for a material that never cuts (no alpha cutoff): its program is compiled
    /// without the engine's alpha-cutoff <c>discard</c> (<see cref="Strip"/>). A fragment program that contains a discard —
    /// even one that never runs — is "may discard" to a tile GPU: Apple's hidden-surface removal can't defer it, so every
    /// fragment of it that passes the depth test is shaded, also the ones covered later. Without it, opaque surfaces are
    /// shaded once per pixel. The output is the same (the discard never ran for these materials).</summary>
    public const int SolidBit = 36;
    public static bool Solid(int key) => key % Csm5Bit >= SolidBit;   // [wyrdmark-perf-render] (the csm bit above it)
    public static int WithSolid(int key, bool solid) => (key % SolidBit) + (solid ? SolidBit : 0) + (Csm5(key) ? Csm5Bit : 0) + (Pcss(key) ? PcssBit : 0);
    /// <summary>[malleus-perf2] A solid variant's fragment source: the engine's alpha-cutoff discard lines removed (hook code
    /// and the alpha-hash discard are left as they are).</summary>
    public static string Strip(string fs, int key) => !Solid(key) ? fs
        : fs.Replace("if (u_alphaCutoff > 0.0 && base.a < u_alphaCutoff) discard;", "/* [malleus-perf2] solid: no cutoff discard */", StringComparison.Ordinal)
            .Replace("if (u_alphaCutoff > 0.0 && alpha < u_alphaCutoff) discard;", "/* [malleus-perf2] solid: no cutoff discard */", StringComparison.Ordinal);

    /// <summary>[wyrdmark-perf-render] Added to a key whose cascaded sun filters with three.js r186 <c>PCFShadowMap</c>'s
    /// 5 Vogel taps (<see cref="ShadowSettings.CascadeTaps"/> = 5) instead of the engine's 8.</summary>
    public const int Csm5Bit = 72;
    public static bool Csm5(int key) => key % PcssBit >= Csm5Bit;

    /// <summary>[perf] Added to a key whose cascaded sun uses <see cref="ShadowFilter.Pcss"/>: non-PCSS frames omit the
    /// 8-tap blocker search and 12-tap filter branch from every lit / physical shader (lower register pressure).</summary>
    public const int PcssBit = 144;
    public static bool Pcss(int key) => key >= PcssBit;

    /// <summary>The key the engine's pre-variant programs effectively had (sun box + two spot slots): the default of the
    /// public parameterless built-in program constructors.</summary>
    public const int Legacy = SunBox + 3 * 2;

    public static int Make(int sun, int spots, bool point, bool ibl) =>
        Math.Clamp(sun, 0, 2) + 3 * Math.Clamp(spots, 0, 2) + (point ? 9 : 0) + (ibl ? 18 : 0);

    public static int Sun(int key) => key % SolidBit % 3;
    public static int Spots(int key) => key % SolidBit / 3 % 3;
    public static bool Point(int key) => key % SolidBit / 9 % 2 != 0;
    public static bool Ibl(int key) => key % SolidBit >= 18;

    /// <summary>The part of <paramref name="key"/> a program of <paramref name="shading"/> reads (fewer variants: an unlit
    /// program is the same in every frame, a legacy model never samples the probe).</summary>
    public static int For(MaterialShading shading, int key) => (shading switch
    {
        MaterialShading.Unlit or MaterialShading.Normal => 0,
        MaterialShading.Lit or MaterialShading.Pbr => key % SolidBit % 18,
        _ => key % SolidBit,
    }) + (Solid(key) ? SolidBit : 0)   // [malleus-perf2] the solid bit survives
       + (Csm5(key) && shading is not (MaterialShading.Unlit or MaterialShading.Normal) && Sun(key) == SunCascades ? Csm5Bit : 0)   // [wyrdmark-perf-render] lit + cascades only
       + (Pcss(key) && shading is not (MaterialShading.Unlit or MaterialShading.Normal) && Sun(key) == SunCascades ? PcssBit : 0);   // [perf] lit + cascades only

    private static readonly string[] _defines = new string[Count], _tags = new string[Count];

    /// <summary>The <c>#define</c> lines of a key (cached: one string per key for the process).</summary>
    public static string Defines(int key)
    {
        key = Math.Clamp(key, 0, Count - 1);
        return _defines[key] ??= $"#define BDV_SUN_SHADOW {Sun(key)}\n#define BDV_SPOT_SHADOWS {Spots(key)}\n#define BDV_POINT_SHADOWS {(Point(key) ? 1 : 0)}\n#define BDV_IBL {(Ibl(key) ? 1 : 0)}\n"
            + (Solid(key) ? "#define BDV_SOLID 1\n" : "")
            + (Csm5(key) ? "#define BDV_CSM5 1\n" : "")
            + (Pcss(key) ? "#define BDV_SUN_PCSS 1\n" : "");
    }

    /// <summary>Readable form for diagnostics: <c>sun=cascades spots=2 point ibl</c>.</summary>
    public static string Tag(int key)
    {
        key = Math.Clamp(key, 0, Count - 1);
        return _tags[key] ??= $"sun={(Sun(key) switch { 0 => "none", 1 => "box", _ => "cascades" })} spots={Spots(key)}{(Point(key) ? " point" : "")}{(Ibl(key) ? " ibl" : "")}{(Solid(key) ? " solid" : "")}{(Csm5(key) ? " csm5" : "")}{(Pcss(key) ? " pcss" : "")}";
    }

    /// <summary>The frame-wide samplers a key declares in a fragment stage of <paramref name="shading"/> (+ the physical
    /// model's BRDF table): what the budget report calls "the frame's" textures.</summary>
    public static void FrameSamplers(MaterialShading shading, int key, List<string> into)
    {
        bool lit = shading is not (MaterialShading.Unlit or MaterialShading.Normal);
        if (lit)
        {
            if (Sun(key) == SunBox)
                into.Add("u_shadowMap");
            if (Sun(key) == SunCascades)
                into.Add("u_shadowCascades");
            if (Spots(key) > 0)
                into.Add("u_shadowSpots");
            if (Point(key))
                into.Add("u_shadowPointMap");
        }
        if (SurfaceGlsl.IsPhysical(shading))
        {
            if (Ibl(key) && shading != MaterialShading.Normal)
                into.Add("u_envMap");
            into.Add("u_brdfLut");
        }
    }

    /// <summary>True for a sampler the engine binds once per frame (shadow maps, probe, BRDF table, scene colour, joint
    /// buffer): the budget report lists them as the frame's, everything else as the material's.</summary>
    public static bool IsFrameSampler(string name) => name is "u_shadowMap" or "u_shadowSpots" or "u_shadowCascades" or "u_shadowPointMap"
        or "u_envMap" or "u_brdfLut" or "u_sceneColor" or "u_jointBuf" or "u_volFog" or "u_bounce";   // [wyrdmark-post]

    // ── statistics (gates, docs/native/materials.md "Program variants") ──

    /// <summary>Surface programs created in this process (built-in families + hooked / physical programs), per key.</summary>
    public static readonly int[] ProgramsPerKey = new int[Count];
    public static int Programs;
    /// <summary>Programs whose sampler budget check failed (their draws are skipped, reported once each).</summary>
    public static int OverBudget;

    internal static void Created(int key)
    {
        Programs++;
        ProgramsPerKey[Math.Clamp(key, 0, Count - 1)]++;
    }

    /// <summary>One line: programs per key (only keys that have any).</summary>
    public static string Summary()
    {
        var sb = new StringBuilder();
        sb.Append($"surface programs={Programs} over_budget={OverBudget} keys=");
        bool first = true;
        for (int k = 0; k < Count; k++)
        {
            if (ProgramsPerKey[k] == 0)
                continue;
            if (!first)
                sb.Append(", ");
            sb.Append('[').Append(Tag(k)).Append("]:").Append(ProgramsPerKey[k]);
            first = false;
        }
        if (first)
            sb.Append("none");
        return sb.ToString();
    }
}
