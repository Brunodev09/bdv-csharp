using System.Numerics;
using System.Text;

namespace BdvEngine;

/// <summary>
/// The physical surface layers of a <see cref="Material"/> (<see cref="MaterialShading.Physical"/>): specular intensity and
/// colour, index of refraction, clearcoat, sheen, thin-film iridescence, transmission with a volume, plus separate
/// roughness / metalness maps, alpha hashing, dithering and per-material tone-mapping opt-out. Every layer costs nothing
/// until it is switched on: the program is compiled per <em>feature set</em> (a layer at its neutral value is compiled out),
/// so a plain physical material runs the base GGX path only. docs/native/materials.md.
/// </summary>
public sealed partial class Material
{
    // ── specular (KHR_materials_specular / ior) ──
    /// <summary>Strength of the dielectric specular reflection (0 = none, 1 = physical). Multiplies <see cref="SpecularColor"/>.</summary>
    public float SpecularIntensity { get; set; } = 1f;
    /// <summary>Tint of the dielectric specular reflection at normal incidence (linear RGB; white = neutral).</summary>
    public Vector3 SpecularColor { get; set; } = Vector3.One;
    /// <summary>Index of refraction of the dielectric (1.5 = glass / plastic: F0 = 0.04). Also bends transmission.</summary>
    public float Ior { get; set; } = 1.5f;
    /// <summary>Optional specular map: RGB multiplies <see cref="SpecularColor"/> (sRGB colour data), A multiplies
    /// <see cref="SpecularIntensity"/>.</summary>
    public Texture? SpecularMap
    {
        get; set;
    }

    // ── separate metal / roughness maps (the ORM map packs both; these are for maps authored on their own) ──
    /// <summary>Roughness map (GREEN channel multiplies <see cref="Roughness"/>), used in addition to the ORM map.</summary>
    public Texture? RoughnessMap
    {
        get; set;
    }
    /// <summary>Metalness map (BLUE channel multiplies <see cref="Metallic"/>), used in addition to the ORM map.</summary>
    public Texture? MetalnessMap
    {
        get; set;
    }

    // ── clearcoat (KHR_materials_clearcoat) ──
    /// <summary>Weight of a clear lacquer layer over the base (0 = off … 1). Varnish, wet stone, car paint, polished wood.</summary>
    public float Clearcoat
    {
        get; set;
    }
    /// <summary>Roughness of the clearcoat layer.</summary>
    public float ClearcoatRoughness
    {
        get; set;
    }
    /// <summary>R multiplies <see cref="Clearcoat"/>, G multiplies <see cref="ClearcoatRoughness"/> (linear data).</summary>
    public Texture? ClearcoatMap
    {
        get; set;
    }
    /// <summary>Tangent-space normal map of the coat only (the base keeps <c>NormalTexture</c>); null = the geometric normal.</summary>
    public Texture? ClearcoatNormalMap
    {
        get; set;
    }
    public float ClearcoatNormalScale { get; set; } = 1f;

    // ── sheen (KHR_materials_sheen: cloth, fur, dust, velvet) ──
    /// <summary>Sheen colour (linear RGB; black = off). Retro-reflective fuzz at grazing angles.</summary>
    public Vector3 SheenColor
    {
        get; set;
    }
    /// <summary>Sheen roughness (0.3 = satin … 1 = velvet / fur).</summary>
    public float SheenRoughness { get; set; } = 1f;
    /// <summary>RGB multiplies <see cref="SheenColor"/> (sRGB colour data), A multiplies <see cref="SheenRoughness"/>.</summary>
    public Texture? SheenMap
    {
        get; set;
    }

    // ── thin-film iridescence (KHR_materials_iridescence: feathers, beetles, oil, soap) ──
    /// <summary>Weight of a thin interference film over the surface (0 = off … 1).</summary>
    public float Iridescence
    {
        get; set;
    }
    /// <summary>Index of refraction of the film.</summary>
    public float IridescenceIor { get; set; } = 1.3f;
    /// <summary>Film thickness range in nanometres: X = thinnest, Y = thickest (Y is used when there is no map).</summary>
    public Vector2 IridescenceThickness { get; set; } = new(100f, 400f);
    /// <summary>R multiplies <see cref="Iridescence"/>, G picks the thickness within <see cref="IridescenceThickness"/>.</summary>
    public Texture? IridescenceMap
    {
        get; set;
    }

    // ── transmission + volume (KHR_materials_transmission / volume: glass, water, wax, leaves) ──
    /// <summary>Fraction of light refracted through the surface (0 = opaque … 1 = clear glass). A transmissive material
    /// draws after the opaque scene and refracts it (the renderer captures the opaque scene once per frame when one is
    /// visible), blurred by roughness.</summary>
    public float Transmission
    {
        get; set;
    }
    /// <summary>Volume thickness in object-space units (0 = a thin wall: no refraction offset, no absorption).</summary>
    public float Thickness
    {
        get; set;
    }
    /// <summary>Colour white light becomes after travelling <see cref="AttenuationDistance"/> through the volume.</summary>
    public Vector3 AttenuationColor { get; set; } = Vector3.One;
    /// <summary>Distance (world units) for <see cref="AttenuationColor"/>; 0 or infinity = no absorption.</summary>
    public float AttenuationDistance
    {
        get; set;
    }
    /// <summary>R multiplies <see cref="Transmission"/>, G multiplies <see cref="Thickness"/>.</summary>
    public Texture? TransmissionMap
    {
        get; set;
    }

    // ── coverage, output ──
    /// <summary>Stochastic (hashed) alpha test: each fragment survives with probability = alpha, stable in object space —
    /// order-independent soft transparency that writes depth (hair, foliage fade, dissolve). Use with an opaque or
    /// cutout blend.</summary>
    public bool AlphaHash
    {
        get; set;
    }
    /// <summary>Add ±½ LSB of triangular noise before output, so 8-bit targets show no banding in dark gradients.</summary>
    public bool Dithering
    {
        get; set;
    }
    /// <summary>False: this material skips the in-shader tone mapping (encodes only), for UI-ish 3D, light shafts or
    /// pre-graded sprites drawn straight to a display target. Under the post stack (HDR target) it changes nothing.</summary>
    public bool ToneMapped { get; set; } = true;

    // ── program defines (preprocessor switches for hooks / custom shaders: three's material.defines) ──
    private SortedDictionary<string, string>? _defines;
    private string? _definesKey;
    private int _definesVersion;

    /// <summary>Preprocessor defines added to this material's programs (both stages), e.g. <c>m.Define("NO_WET")</c> lets a
    /// global hook skip it with <c>#ifndef NO_WET</c>. Programs are cached per define set.</summary>
    public IReadOnlyDictionary<string, string> Defines => (IReadOnlyDictionary<string, string>?)_defines ?? EmptyDefines;
    private static readonly SortedDictionary<string, string> EmptyDefines = new();

    /// <summary>Add (or change) a define. Fluent.</summary>
    public Material Define(string name, string value = "")
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("define name", nameof(name));
        _defines ??= new(StringComparer.Ordinal);
        if (_defines.TryGetValue(name, out var old) && old == value)
            return this;
        _defines[name] = value;
        _definesKey = null;
        _definesVersion++;
        return this;
    }

    /// <summary>Remove a define. Fluent.</summary>
    public Material Undefine(string name)
    {
        if (_defines != null && _defines.Remove(name))
        {
            _definesKey = null;
            _definesVersion++;
        }
        return this;
    }

    internal bool HasDefines => _defines is { Count: > 0 };
    internal int DefinesVersion => _definesVersion;

    /// <summary>The <c>#define</c> lines of <see cref="Defines"/> (cached).</summary>
    internal string DefinesGlsl
    {
        get
        {
            if (_definesKey != null)
                return _definesKey;
            if (_defines == null || _defines.Count == 0)
                return _definesKey = "";
            var sb = new StringBuilder();
            foreach (var (k, v) in _defines)
                sb.Append("#define ").Append(k).Append(' ').Append(v).Append('\n');
            return _definesKey = sb.ToString();
        }
    }

    /// <summary>Feature bits of the physical program this material needs (a layer at its neutral value is off).</summary>
    internal int PhysicalFeatures
    {
        get
        {
            int f = 0;
            if (Clearcoat > 0f)
                f |= PhysFeature.Clearcoat;
            if (SheenColor.X > 0f || SheenColor.Y > 0f || SheenColor.Z > 0f)
                f |= PhysFeature.Sheen;
            if (Iridescence > 0f)
                f |= PhysFeature.Iridescence;
            if (Transmission > 0f)
                f |= PhysFeature.Transmission;
            if (SpecularIntensity != 1f || SpecularColor != Vector3.One || Ior != 1.5f || SpecularMap != null)
                f |= PhysFeature.Specular;
            if (RoughnessMap != null)
                f |= PhysFeature.RoughMap;
            if (MetalnessMap != null)
                f |= PhysFeature.MetalMap;
            if (ClearcoatMap != null && (f & PhysFeature.Clearcoat) != 0)
                f |= PhysFeature.ClearcoatMap;
            if (ClearcoatNormalMap != null && (f & PhysFeature.Clearcoat) != 0)
                f |= PhysFeature.ClearcoatNormalMap;
            if (SheenMap != null && (f & PhysFeature.Sheen) != 0)
                f |= PhysFeature.SheenMap;
            if (TransmissionMap != null && (f & PhysFeature.Transmission) != 0)
                f |= PhysFeature.TransmissionMap;
            if (SpecularMap != null)
                f |= PhysFeature.SpecularMap;
            if (IridescenceMap != null && (f & PhysFeature.Iridescence) != 0)
                f |= PhysFeature.IridescenceMap;
            if (AlphaHash)
                f |= PhysFeature.AlphaHash;
            if (Dithering)
                f |= PhysFeature.Dithering;
            if (!ToneMapped)
                f |= PhysFeature.NoToneMap;
            return f;
        }
    }

    /// <summary>True when the material refracts the opaque scene (draws after the scene-colour capture).</summary>
    public bool NeedsSceneColor => Transmission > 0f && Shading == MaterialShading.Physical;

    // ── fluent configuration ──
    /// <summary>The physical model (<see cref="MaterialShading.Physical"/>) with metal / roughness. Fluent.</summary>
    public Material WithPhysical(float metallic, float roughness)
    {
        Shading = MaterialShading.Physical;
        Metallic = metallic;
        Roughness = roughness;
        return this;
    }
    public Material WithClearcoat(float weight, float roughness = 0f, Texture? normalMap = null, float normalScale = 1f)
    {
        Clearcoat = weight;
        ClearcoatRoughness = roughness;
        ClearcoatNormalMap = normalMap;
        ClearcoatNormalScale = normalScale;
        return this;
    }
    public Material WithSheen(Vector3 color, float roughness = 1f)
    {
        SheenColor = color;
        SheenRoughness = roughness;
        return this;
    }
    public Material WithIridescence(float weight, float ior = 1.3f, float thicknessMin = 100f, float thicknessMax = 400f)
    {
        Iridescence = weight;
        IridescenceIor = ior;
        IridescenceThickness = new Vector2(thicknessMin, thicknessMax);
        return this;
    }
    public Material WithTransmission(float transmission, float thickness = 0f, Vector3? attenuationColor = null, float attenuationDistance = 0f)
    {
        Transmission = transmission;
        Thickness = thickness;
        AttenuationColor = attenuationColor ?? Vector3.One;
        AttenuationDistance = attenuationDistance;
        return this;
    }
    public Material WithSpecular(float intensity, Vector3? color = null, float ior = 1.5f)
    {
        SpecularIntensity = intensity;
        SpecularColor = color ?? Vector3.One;
        Ior = ior;
        return this;
    }
}

/// <summary>Feature bits of a physical program (<see cref="Material.PhysicalFeatures"/>): one compiled permutation per set.</summary>
internal static class PhysFeature
{
    public const int Clearcoat = 1, Sheen = 2, Iridescence = 4, Transmission = 8, Specular = 16, RoughMap = 32, MetalMap = 64,
        ClearcoatMap = 128, ClearcoatNormalMap = 256, SheenMap = 512, TransmissionMap = 1024, SpecularMap = 2048, IridescenceMap = 4096,
        AlphaHash = 8192, Dithering = 16384, NoToneMap = 32768;

    /// <summary>The <c>#define</c> lines of a feature set.</summary>
    public static string Glsl(int f)
    {
        if (f == 0)
            return "";
        var sb = new StringBuilder();
        void D(int bit, string name)
        {
            if ((f & bit) != 0)
                sb.Append("#define ").Append(name).Append('\n');
        }
        D(Clearcoat, "PHYS_CLEARCOAT");
        D(Sheen, "PHYS_SHEEN");
        D(Iridescence, "PHYS_IRIDESCENCE");
        D(Transmission, "PHYS_TRANSMISSION");
        D(Specular, "PHYS_SPECULAR");
        D(RoughMap, "PHYS_ROUGHMAP");
        D(MetalMap, "PHYS_METALMAP");
        D(ClearcoatMap, "PHYS_CCMAP");
        D(ClearcoatNormalMap, "PHYS_CCNORMALMAP");
        D(SheenMap, "PHYS_SHEENMAP");
        D(TransmissionMap, "PHYS_TRANSMAP");
        D(SpecularMap, "PHYS_SPECMAP");
        D(IridescenceMap, "PHYS_IRIDMAP");
        D(AlphaHash, "ALPHA_HASH");
        D(Dithering, "DITHERING");
        D(NoToneMap, "NO_TONEMAP");
        return sb.ToString();
    }
}
