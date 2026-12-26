using System.Numerics;
using System.Runtime.CompilerServices;

namespace BdvEngine;

/// <summary>Which built-in shader family a 3D material renders with — the unified renderer maps
/// this to a concrete shader. 2D sprite materials ignore it.
/// <list type="bullet">
/// <item><see cref="Unlit"/>, <see cref="Lit"/> (Blinn-Phong), <see cref="Pbr"/> (the original PBR-lite): unchanged legacy looks.</item>
/// <item><see cref="Physical"/>: the full physical model (energy-conserving GGX + multiple scattering, clearcoat, sheen,
/// iridescence, transmission + volume, specular intensity / colour, IOR, image-based lighting from an
/// <see cref="EnvironmentProbe"/>, specular anti-aliasing) — docs/native/materials.md.</item>
/// <item><see cref="Lambert"/>: diffuse-only physical shading (same light units as Physical, no specular).</item>
/// <item><see cref="Normal"/>: shows the view-space normal as colour (debug / stylised).</item>
/// </list></summary>
public enum MaterialShading
{
    Unlit, Lit, Pbr, Physical, Lambert, Normal
}

/// <summary>Which faces of a mesh a material draws (three.js <c>material.side</c>).</summary>
public enum MaterialSide
{
    /// <summary>Front faces only (counter-clockwise winding) — three.js <c>FrontSide</c>, the default.</summary>
    Front,
    /// <summary>Back faces only, lit with the flipped normal — three.js <c>BackSide</c> (sky domes, the
    /// inside of a room, shells seen from inside).</summary>
    Back,
    /// <summary>Both faces — three.js <c>DoubleSide</c>. Set through <see cref="Material.Side"/> a transparent
    /// material then draws in two passes, back faces first (three's automatic two-pass, see
    /// <see cref="Material.ForceSinglePass"/>).</summary>
    Double,
}

/// <summary>How a material composites against what's already drawn.</summary>
public enum BlendMode
{
    /// <summary>Writes depth, drawn in the fast batched pass, order doesn't matter.</summary>
    Opaque,
    /// <summary>Binary transparency — foliage, fences, grass cards. Texels below
    /// <see cref="Material.AlphaCutoff"/> are DISCARDED; everything else behaves exactly like
    /// <see cref="Opaque"/>: depth-written, instanced, unsorted, and casting a correctly
    /// leaf-shaped shadow. This, not <see cref="Alpha"/>, is what a leaf card wants — sorting a
    /// thousand grass quads every frame to achieve a hard edge would be absurd.</summary>
    Cutout,
    /// <summary>Alpha-blended: drawn after all opaque geometry, sorted back-to-front, and does NOT
    /// write depth. All three are required — without the sort, two panes composite differently
    /// depending on which happened to be drawn first; without disabling depth writes, the nearer
    /// one hides everything behind it.</summary>
    Alpha,
    /// <summary>Additive glow (fire, magic, sparks, portals, light shafts): src·alpha is ADDED to
    /// what's behind, so overlapping layers brighten instead of occluding. Drawn in the sorted
    /// transparent pass without depth writes; order-independent in practice.</summary>
    Additive,
}

/// <summary>Depth comparison (three.js <c>NeverDepth</c> … <c>NotEqualDepth</c>).</summary>
public enum DepthCompare
{
    Never, Always, Less, LessEqual, Equal, GreaterEqual, Greater, NotEqual
}

/// <summary>GL blend factors (the subset three.js exposes as <c>ZeroFactor</c> … <c>SrcAlphaSaturateFactor</c>).</summary>
public enum BlendFactor
{
    Zero, One, SrcColor, OneMinusSrcColor, SrcAlpha, OneMinusSrcAlpha, DstAlpha, OneMinusDstAlpha, DstColor, OneMinusDstColor,
    SrcAlphaSaturate, ConstantColor, OneMinusConstantColor, ConstantAlpha, OneMinusConstantAlpha,
}

/// <summary>GL blend equations (three.js <c>AddEquation</c>, <c>SubtractEquation</c>, <c>ReverseSubtractEquation</c>,
/// <c>MinEquation</c>, <c>MaxEquation</c>).</summary>
public enum BlendEquation
{
    Add, Subtract, ReverseSubtract, Min, Max
}

/// <summary>Separate colour/alpha blend function + equation — <see cref="Material.CustomBlend"/>.</summary>
public readonly record struct BlendState(BlendFactor Src, BlendFactor Dst, BlendFactor SrcAlpha, BlendFactor DstAlpha,
                                         BlendEquation Equation = BlendEquation.Add, BlendEquation EquationAlpha = BlendEquation.Add)
{
    public BlendState(BlendFactor src, BlendFactor dst, BlendEquation equation = BlendEquation.Add) : this(src, dst, src, dst, equation, equation) { }
}

public sealed partial class Material : IDisposable
{
    /// <summary>Custom uniforms (unboxed: animating one every frame allocates nothing).</summary>
    private UniformBlock _uniforms = new();   // [wyrdmark-perf-render] (not readonly: a twin shares its source's block)

    public string Name
    {
        get;
    }
    public string DiffuseTextureName
    {
        get; private set;
    }
    public Texture? DiffuseTexture
    {
        get; private set;
    }

    /// <summary>Base colour (linear, 8 bits per channel, A = opacity). Assigning it clears a
    /// <see cref="ColorLinear"/> override.</summary>
    public Color Color
    {
        get => _color; set
        {
            _color = value;
            _colorLinear = null;
        }
    }
    private Color _color;
    private Vector4? _colorLinear;

    /// <summary>
    /// Base colour as linear floats, unclamped and unquantised (three.js <c>material.color</c> + <c>opacity</c>,
    /// which may exceed 1 for glows and additive decals): <c>m.ColorLinear = new Vector4(2.4f, 2.4f, 2.4f, 1f)</c>.
    /// Reading it returns the override, or <see cref="Color"/> as floats. Setting it does NOT change
    /// <see cref="Blend"/> (set that yourself for W &lt; 1); assigning <see cref="Color"/> drops the override.
    /// </summary>
    public Vector4 ColorLinear
    {
        get => _colorLinear ?? _color.ToVector4(); set => _colorLinear = value;
    }

    /// <summary>True while a <see cref="ColorLinear"/> override is in effect.</summary>
    public bool HasColorLinear => _colorLinear.HasValue;

    /// <summary>3D shader family. Defaults to <see cref="MaterialShading.Lit"/> so existing 3D
    /// materials render exactly as before; the unified renderer dispatches on this.</summary>
    public MaterialShading Shading { get; set; } = MaterialShading.Lit;

    /// <summary>PBR metallic factor [0..1] (used when <see cref="Shading"/> is Pbr).</summary>
    public float Metallic
    {
        get; set;
    }

    /// <summary>PBR roughness factor [0..1] (used when <see cref="Shading"/> is Pbr).</summary>
    public float Roughness { get; set; } = 0.5f;

    /// <summary>When true the renderer disables back-face culling for this material — for
    /// single-sided meshes (e.g. heightmap terrain). Retires the old world-level cull toggle.</summary>
    public bool DoubleSided
    {
        get; set;
    }
    /// <summary>Cast shadows from both faces even when the material is single-sided (three.js
    /// <c>shadowSide = DoubleSide</c>): thin sheets (roof tiles, leaves, cloth) otherwise cast nothing,
    /// because the shadow pass culls front faces.</summary>
    public bool ShadowDoubleSided
    {
        get; set;
    }

    /// <summary>
    /// three.js <c>material.side</c>: <see cref="MaterialSide.Front"/> (default), <see cref="MaterialSide.Back"/>
    /// or <see cref="MaterialSide.Double"/>. <c>Double</c> is the same as <see cref="DoubleSided"/> = true, plus
    /// three's two-pass rule: a transparent double-sided material draws its back faces, then its front faces
    /// (unless <see cref="ForceSinglePass"/>). Assigning <see cref="DoubleSided"/> directly keeps the engine's
    /// original single pass.
    /// </summary>
    public MaterialSide Side
    {
        get => DoubleSided ? MaterialSide.Double : _backSide ? MaterialSide.Back : MaterialSide.Front;
        set
        {
            DoubleSided = value == MaterialSide.Double;
            _backSide = value == MaterialSide.Back;
            _sideTwoPass = value == MaterialSide.Double;
        }
    }
    private bool _backSide, _sideTwoPass;

    /// <summary>three.js <c>material.forceSinglePass</c>: draw a transparent <see cref="MaterialSide.Double"/>
    /// material in ONE pass (no back-then-front split). Only matters for materials whose side was set through
    /// <see cref="Side"/>; <see cref="DoubleSided"/> = true is always single-pass.</summary>
    public bool ForceSinglePass
    {
        get; set;
    }

    /// <summary>True when the renderer culls FRONT faces for this material (<see cref="MaterialSide.Back"/>).</summary>
    internal bool CullsFront => _backSide && !DoubleSided;

    /// <summary>True when the transparent pass draws this material twice (back faces, then front faces).</summary>
    internal bool TwoPassTransparent => _sideTwoPass && DoubleSided && !ForceSinglePass && IsTransparent;

    /// <summary>three.js <c>material.shadowSide</c>: which faces render into the shadow map. Null (default) = three's
    /// rule — Front materials cast with their back faces, Back with their front faces, Double with both
    /// (<see cref="ShadowDoubleSided"/> = true is the same as <c>MaterialSide.Double</c>).</summary>
    public MaterialSide? ShadowSide
    {
        get; set;
    }

    /// <summary>Faces the shadow pass draws: 0 = back faces (cull front, the default), 1 = front faces, 2 = both.</summary>
    internal int ShadowFaces
    {
        get
        {
            if (ShadowSide is { } ss)
                return ss switch
                {
                    MaterialSide.Front => 1,
                    MaterialSide.Back => 0,
                    _ => 2
                };
            if (DoubleSided || ShadowDoubleSided)
                return 2;
            return _backSide ? 1 : 0;
        }
    }

    /// <summary>Whether surfaces with this material are darkened by the sun's shadow map (three.js
    /// <c>mesh.receiveShadow</c>, here per material; see also <see cref="MeshComponent.ReceiveShadows"/>).
    /// Default true. False keeps direct sunlight everywhere — glows, water surfaces, UI-ish 3D, ghosts.</summary>
    public bool ReceiveShadows { get; set; } = true;

    /// <summary>[wyrdmark-ocean] Receive the sun's cascaded shadows through one 2×2 bilinear PCF tap instead of the soft
    /// filter (PCSS blocker search + 8–12 taps): for large surfaces whose own detail hides a penumbra — water, far terrain,
    /// grass. A uniform flag (no extra shader variant).</summary>
    public bool FastShadowFilter
    {
        get; set;
    }

    /// <summary>Opaque, cutout or alpha-blended. Inferred at construction from the colour's alpha,
    /// so a material built with a translucent colour sorts correctly without anyone remembering to
    /// say so. <see cref="BlendMode.Cutout"/> has to be set explicitly: its transparency lives in
    /// the TEXTURE, and an opaque tint colour can't reveal that.</summary>
    public BlendMode Blend
    {
        get; set;
    }

    /// <summary>Alpha below which a texel is discarded, for <see cref="BlendMode.Cutout"/>. 0.5 is
    /// the usual choice. Ignored by the other modes.</summary>
    public float AlphaCutoff { get; set; } = 0.5f;

    /// <summary>The cutoff the shaders should apply — 0 when this material isn't a cutout, which
    /// is how the fragment stages know to skip the texture fetch entirely.</summary>
    public float EffectiveCutoff => Blend == BlendMode.Cutout ? AlphaCutoff : 0f;

    /// <summary>Whether this material writes into the shadow map. Defaults to false only for
    /// <see cref="BlendMode.Alpha"/>: a translucent surface would cast the solid silhouette of its
    /// geometry — water throwing a hard black rectangle across the sea floor. Cutout materials DO
    /// cast, because the depth pass applies the same discard and so casts the leaf shape.</summary>
    public bool CastShadows
    {
        get; set;
    }

    /// <summary>True when this material needs the sorted, depth-write-off transparent pass.</summary>
    public bool IsTransparent => Blend == BlendMode.Alpha || Blend == BlendMode.Additive;

    // ── PBR / surface inputs (3D). All optional; each costs nothing when unset. ──────────────

    /// <summary>Emitted light, linear RGB (added after lighting, so it glows in the dark and blooms
    /// when it exceeds the bloom threshold under post-fx). Multiplied by <see cref="EmissiveIntensity"/>
    /// and by <see cref="EmissiveTexture"/> when set.</summary>
    public Vector3 Emissive
    {
        get; set;
    }
    public float EmissiveIntensity { get; set; } = 1f;
    public Texture? EmissiveTexture
    {
        get; private set;
    }

    /// <summary>glTF-convention occlusion/roughness/metalness map: R = ambient occlusion, G = roughness,
    /// B = metalness. Roughness and metalness multiply <see cref="Roughness"/> / <see cref="Metallic"/>
    /// (set those to 1 to use the map's values as-is, which is what the glTF loader does).</summary>
    public Texture? OrmTexture
    {
        get; private set;
    }
    /// <summary>How strongly the ORM map's R channel darkens ambient/environment light (0..1).</summary>
    public float AoStrength { get; set; } = 1f;

    /// <summary>Strength of <see cref="NormalTexture"/> on 3D meshes (glTF normalTexture.scale).</summary>
    public float NormalScale { get; set; } = 1f;

    /// <summary>Texture coordinate transform applied to every map: uv * scale + offset (three.js
    /// texture.repeat / offset, glTF KHR_texture_transform).</summary>
    public Vector2 UvScale { get; set; } = Vector2.One;
    public Vector2 UvOffset
    {
        get; set;
    }

    /// <summary>Faceted shading from screen-space derivatives (three.js flatShading) — no need to
    /// duplicate vertices to get a low-poly look.</summary>
    public bool FlatShading
    {
        get; set;
    }

    /// <summary>Per-material multiplier on the environment reflection (<see cref="WorldEnvironment.Reflections"/>).</summary>
    public float EnvIntensity { get; set; } = 1f;

    /// <summary>[wyrdmark-perf-render] Prepare switching <see cref="SurfaceHook"/> to <paramref name="next"/> (typically a specialised
    /// variant of the current hook: the same shading with code this view never runs removed): every program this material has
    /// drawn with so far is made for <paramref name="next"/> on a worker thread, with the same pipeline states. Returns true once
    /// assigning <c>SurfaceHook = next</c> compiles nothing on the main thread (call it each frame until then; keep drawing
    /// with the current hook meanwhile). WebGPU only: false on GL.</summary>
    public bool PrepareSurfaceHook(SurfaceHook next) => SurfaceHookPrograms.PrepareSwitch(this, next);

    /// <summary>Override depth writes (null = by blend mode: opaque/cutout write, alpha/additive don't).</summary>
    public bool? DepthWrite
    {
        get; set;
    }
    /// <summary>Depth testing (false = always drawn on top, e.g. markers seen through walls).</summary>
    public bool DepthTest { get; set; } = true;
    /// <summary>Tie-breaker for the transparent pass: higher draws later (on top) regardless of distance.</summary>
    public int RenderOrder
    {
        get; set;
    }
    /// <summary>[wyrdmark-fp-look] A transparent material that belongs to the WORLD image, not to the effects drawn over it:
    /// drawn (sorted like the transparent lane) at the end of the opaque world, BEFORE the pipeline's opaque grab — so the
    /// depth of field / refraction see it as part of the world (three.js main-scene transparents under a post chain that
    /// draws its fx scene after the DOF: WYRDMARK's eclipse veil / disc / corona over the sky). Without a grab it just draws
    /// first among the transparents. Default false (the transparent lane, kept sharp by
    /// <c>DepthOfFieldEffect.TransparentsSharp</c>). docs/native/postfx2.md §3.</summary>
    public bool BeforeOpaqueGrab
    {
        get; set;
    }
    /// <summary>[malleus-perf2] Static merging (<see cref="WorldEnvironment.StaticMerge"/>): null = automatic (plain materials
    /// merge; a surface hook or custom shader keeps a material out, as its vertex code may read local-space positions),
    /// true = merge despite a surface hook (its code is world-space safe), false = never merge this material.</summary>
    public bool? StaticMergeable
    {
        get; set;
    }
    /// <summary>[three] Sort key of <see cref="TransparencySettings.ThreeOrder"/> (three.js <c>material.id</c>); 0 by default.</summary>
    public int SortId
    {
        get; set;
    }
    /// <summary>[batching] Materials with the same non-null key draw identically in the colour pass (the three layer gives
    /// the engine materials of one three.js material + program + receiveShadow one key: they only differ in castShadow),
    /// so their objects may share an automatic batch. Null = the material itself is the key.</summary>
    internal object? DrawBatchKey
    {
        get; set;
    }

    // ── raw GL state per material (three.js blendSrc/blendDst/blendEquation, polygonOffset, colorWrite, depthFunc).
    //    All default to the engine's behaviour; set them only to reproduce a three.js material.
    /// <summary>Explicit blend factors/equations (three.js <c>SubtractiveBlending</c>, <c>MultiplyBlending</c>,
    /// <c>CustomBlending</c>) for a blended material (<see cref="BlendMode.Alpha"/> / <see cref="BlendMode.Additive"/>).
    /// Null = the blend mode's own function.</summary>
    public BlendState? CustomBlend
    {
        get; set;
    }
    /// <summary>three.js <c>polygonOffset</c>: (factor, units) for glPolygonOffset while drawing this material (decals,
    /// coplanar overlays). Null = off.</summary>
    public System.Numerics.Vector2? PolygonOffset
    {
        get; set;
    }
    /// <summary>three.js <c>colorWrite</c>: false writes depth only (occluders, depth pre-passes).</summary>
    public bool ColorWrite { get; set; } = true;
    /// <summary>three.js <c>depthFunc</c> (default <see cref="DepthCompare.LessEqual"/>, the engine's own).</summary>
    public DepthCompare DepthFunc { get; set; } = DepthCompare.LessEqual;
    /// <summary>three.js <c>alphaToCoverage</c>: on a multisampled target the fragment's alpha sets how many samples it
    /// covers (dithered, order-independent cut-outs); no effect on single-sampled targets (as in WebGL).</summary>
    public bool AlphaToCoverage
    {
        get; set;
    }
    /// <summary>True when any of the raw GL state above differs from the defaults.</summary>
    internal bool HasRawState => CustomBlend != null || PolygonOffset != null || !ColorWrite || DepthFunc != DepthCompare.LessEqual || AlphaToCoverage;

    /// <summary>True when the depth buffer should be written for this material.</summary>
    public bool WritesDepth => DepthWrite ?? !IsTransparent;
    public Shader? CustomShader
    {
        get;
    }
    public bool HasCustomShader => CustomShader != null;

    /// <summary>
    /// GLSL injected into the engine's own surface shader (three.js <c>onBeforeCompile</c>): the material
    /// keeps every built-in feature — its <see cref="Shading"/> model, toon bands, shadows, fog, ambient
    /// cube, env reflections, HDR output, pixel-art outlines — and the hook edits positions, surface
    /// inputs or the lit colour at defined points. Works on static, instanced and skinned meshes. Ignored
    /// when the material has a <see cref="CustomShader"/>. See <see cref="BdvEngine.SurfaceHook"/>.
    /// </summary>
    public SurfaceHook? SurfaceHook
    {
        get; set;
    }
    public bool HasSurfaceHook => SurfaceHook != null;

    /// <summary>The shadow pass runs this material's shader code: a <see cref="SurfaceHook"/>'s vertex
    /// displacement and fragment <c>discard</c>/alpha cut, or a custom shader's vertex stage — so swaying
    /// foliage casts a swaying shadow and a cut-away wall a cut shadow. Default true; set false for the
    /// plain mesh silhouette (three.js without a <c>customDepthMaterial</c>).</summary>
    public bool ShadowUsesShader { get; set; } = true;

    /// <summary>Resolved hook programs (per material, re-resolved when the hook's source changes).</summary>
    internal SurfaceHookPrograms? HookPrograms;
    internal int HookProgramsVersion = -1;
    internal SurfaceHook? HookProgramsOwner;
    internal int HookProgramsFeatures = -1, HookProgramsDefines = -1, HookProgramsGlobals = -1;   // [materials]

    /// <summary>Optional tangent-space normal map, bound to texture unit 1
    /// when <see cref="ReceivesLighting"/> is on. Paired with a
    /// <see cref="NormalLitSpriteShader"/> to give a flat sprite per-pixel
    /// directional lighting (the Candide-style 2.5D look). Null → the
    /// sprite draws unlit / flat.</summary>
    public string? NormalTextureName
    {
        get; private set;
    }
    public Texture? NormalTexture
    {
        get; private set;
    }

    /// <summary>When true, the batcher pushes the scene's ambient + point
    /// lights into this material's shader each flush and binds
    /// <see cref="NormalTexture"/> to unit 1. Only meaningful for a
    /// material whose custom shader consumes them (NormalLitSpriteShader).
    /// Off by default so every existing material renders exactly as before.</summary>
    public bool ReceivesLighting
    {
        get; set;
    }

    /// <summary>Precomputed batch key for <see cref="SpriteBatcher"/> —
    /// previously built fresh on every <c>DrawSolid</c>/<c>DrawTextureUV</c>
    /// via string concatenation, allocating once per quad. At tens of
    /// thousands of quads per frame (zoomed-out world with kingdom
    /// fills, borders, terrain) that was the dominant GC pressure +
    /// caused noticeable FPS drops despite a small draw-call count.
    /// Cached at construction since name / shader / texture all form
    /// the Material's immutable identity; <see cref="SetDiffuseTexture"/>
    /// rebuilds it.</summary>
    internal string BatchKey { get; private set; } = "";

    /// <summary>Never disposed when its last user unloads (see <see cref="MaterialManager.Flush"/>).
    /// Set it on materials owned by a cache or library that keeps handing the same instance out —
    /// otherwise despawning the last object using a shared material destroys it for everyone.</summary>
    public bool Persistent
    {
        get; set;
    }

    public Material(string name, string diffuseTextureName, Color color, Shader? shader = null)
    {
        Engine.NoDrawing($"the material '{name}'");
        Name = name;
        DiffuseTextureName = diffuseTextureName;
        Color = color;
        CustomShader = shader;
        // Infer from the colour: a material built translucent almost certainly wants blending, and
        // making that automatic is what stops "my water renders on top of everything" being the
        // first thing every 3D scene runs into.
        Blend = color.A < 255 ? BlendMode.Alpha : BlendMode.Opaque;
        CastShadows = Blend != BlendMode.Alpha;
        if (!string.IsNullOrEmpty(diffuseTextureName))
            DiffuseTexture = TextureManager.Get(diffuseTextureName);
        RecomputeBatchKey();
        CoreHooks.TrackObject?.Invoke(this);   // [editor-save] where it was made: the editor traces a colour back to its line of code
    }

    public void SetDiffuseTexture(string name)
    {
        if (DiffuseTexture != null && _diffuseByName && !_diffuseReleased)
            TextureManager.Flush(DiffuseTextureName);
        _diffuseReleased = false;
        DiffuseTextureName = name;
        DiffuseTexture = string.IsNullOrEmpty(name) ? null : TextureManager.Get(name);
        _diffuseByName = true;
        RecomputeBatchKey();
    }

    /// <summary>Attach (or clear, with null/empty) the tangent-space normal
    /// map. Does not on its own enable lighting — set
    /// <see cref="ReceivesLighting"/> too. The texture must already be
    /// registered (e.g. via <see cref="NormalMapGenerator"/> or the asset
    /// loader).</summary>
    public void SetNormalTexture(string? name)
    {
        if (NormalTexture != null && _normalByName && !_normalReleased)
            TextureManager.Flush(NormalTextureName!);
        _normalReleased = false;
        NormalTextureName = name;
        NormalTexture = string.IsNullOrEmpty(name) ? null : TextureManager.Get(name);
        _normalByName = true;
    }
    private bool _normalByName = true;

    /// <summary>Use a texture object directly (procedural / runtime textures). The caller owns its
    /// lifetime; the material does not reference-count it.</summary>
    public Material SetNormalTexture(Texture? texture, float scale = 1f)
    {
        if (NormalTexture != null && _normalByName && !_normalReleased && NormalTextureName != null)
            TextureManager.Flush(NormalTextureName);
        _normalReleased = false;
        NormalTexture = texture;
        NormalTextureName = texture?.Name;
        _normalByName = false;
        NormalScale = scale;
        return this;
    }

    /// <summary>Set the base-colour map from a texture object (sRGB colour data — create it with
    /// <see cref="TextureOptions.Color"/>). The caller owns its lifetime.</summary>
    public Material SetDiffuseTexture(Texture texture)
    {
        if (DiffuseTexture != null && _diffuseByName && !_diffuseReleased && !string.IsNullOrEmpty(DiffuseTextureName))
            TextureManager.Flush(DiffuseTextureName);
        _diffuseReleased = false;
        DiffuseTexture = texture;
        DiffuseTextureName = texture.Name;
        _diffuseByName = false;
        RecomputeBatchKey();
        return this;
    }
    private bool _diffuseByName = true;

    /// <summary>three.js <c>alphaMap</c>: a greyscale (linear) map whose GREEN channel multiplies the alpha —
    /// soft masks on alpha-blended materials, hard ones with <see cref="BlendMode.Cutout"/> (then the colour pass
    /// cuts; the shadow pass still cuts by the base map's alpha only). Uses the same UV transform as every map.</summary>
    public Texture? AlphaMap
    {
        get; set;
    }
    /// <summary><see cref="AlphaMap"/>. Fluent.</summary>
    public Material WithAlphaMap(Texture? map)
    {
        AlphaMap = map;
        return this;
    }

    /// <summary>Set the ORM map (R occlusion, G roughness, B metalness; linear data).</summary>
    public Material SetOrmTexture(Texture? texture)
    {
        OrmTexture = texture;
        return this;
    }

    /// <summary>Set the emissive map (sRGB colour data) — multiplied by <see cref="Emissive"/> ×
    /// <see cref="EmissiveIntensity"/>; set <see cref="Emissive"/> to white to use the map as-is.</summary>
    public Material SetEmissiveTexture(Texture? texture)
    {
        EmissiveTexture = texture;
        return this;
    }

    private void RecomputeBatchKey()
        => BatchKey = HasCustomShader
            ? CustomShader!.Name + ":" + DiffuseTextureName + ":" + Name
            : "__default_batch__:" + DiffuseTextureName;

    // Values are stored unboxed (UniformBlock), so per-frame uniforms (a water shader's u_time, a
    // hook's animated heat) never allocate.
    public void SetUniform(string name, float v) => _uniforms.Set(name, v);
    public void SetUniform(string name, int v) => _uniforms.Set(name, v);
    public void SetUniform(string name, Vector2 v) => _uniforms.Set(name, v);
    public void SetUniform(string name, Vector3 v) => _uniforms.Set(name, v);
    public void SetUniform(string name, Vector4 v) => _uniforms.Set(name, v);
    public void SetUniform(string name, Matrix4x4 v) => _uniforms.Set(name, v);
    /// <summary>[malleus-environment] A <c>uniform vec4 name[N]</c> array (three.js uniform arrays): the material keeps the
    /// array and uploads its first <paramref name="count"/> elements (all when −1) with every draw — edit it in place each
    /// frame, no allocation. GLSL: <c>uniform vec4 uLights[9];</c>.</summary>
    public void SetUniform(string name, Vector4[] values, int count = -1) => _uniforms.Set(name, values, count);

    /// <summary>Read back a custom uniform set with <see cref="SetUniform(string, float)"/> / <c>Set</c>
    /// (float, int as float, or the first component of a vector). False when it was never set.</summary>
    public bool TryGetUniform(string name, out float value) => _uniforms.TryGet(name, out value);

    /// <summary>Read back a vector uniform (vec2/vec3/vec4 come back zero-padded; a float in X).</summary>
    public bool TryGetUniform(string name, out Vector4 value) => _uniforms.TryGet(name, out value);

    /// <summary>Copy every custom uniform (values and textures) from <paramref name="src"/> — for
    /// per-instance clones of a hooked or custom-shader material.</summary>
    public Material CopyUniformsFrom(Material src)
    {
        _uniforms.CopyFrom(src._uniforms);
        return this;
    }

    /// <summary>[wyrdmark-perf-render] A twin of this material for a second draw of the same surface with another program (a
    /// specialised <see cref="SurfaceHook"/> variant): the same shading settings, and the SAME uniform block — every
    /// <c>Set</c> on either is the other's, so the twin never lags a frame behind. The twin starts with this material's hook;
    /// it casts no shadows (the original's casters do).</summary>
    public Material CreateTwin(string name)
    {
        var t = new Material(name, DiffuseTextureName, Color)
        {
            Shading = Shading,
            Metallic = Metallic,
            Roughness = Roughness,
            DoubleSided = DoubleSided,
            ShadowDoubleSided = ShadowDoubleSided,
            ForceSinglePass = ForceSinglePass,
            ShadowSide = ShadowSide,
            ReceiveShadows = ReceiveShadows,
            FastShadowFilter = FastShadowFilter,
            Blend = Blend,
            AlphaCutoff = AlphaCutoff,
            CastShadows = false,
            EmissiveIntensity = EmissiveIntensity,
            AoStrength = AoStrength,
            NormalScale = NormalScale,
            FlatShading = FlatShading,
            EnvIntensity = EnvIntensity,
            DepthWrite = DepthWrite,
            DepthTest = DepthTest,
            RenderOrder = RenderOrder,
            CustomBlend = CustomBlend,
            ColorWrite = ColorWrite,
            DepthFunc = DepthFunc,
            AlphaToCoverage = AlphaToCoverage,
            SurfaceHook = SurfaceHook,
            ShadowUsesShader = ShadowUsesShader,
            ReceivesLighting = ReceivesLighting,
            AlphaMap = AlphaMap,
        };
        t._uniforms = _uniforms;
        return t;
    }

    /// <summary>Bind a texture to a sampler uniform of a custom shader or hook (units 5 and up).</summary>
    public void SetUniform(string name, Texture texture) => _uniforms.Set(name, texture);
    /// <summary>[integration] True when the material samples <paramref name="t"/> through a custom uniform.</summary>
    internal bool UsesTexture(Texture t) => _uniforms.HasTexture(t);

    // ── fluent configuration (three.js-style: build a material in one expression) ─────────────
    public Material Set(string uniform, float v)
    {
        SetUniform(uniform, v);
        return this;
    }
    public Material Set(string uniform, int v)
    {
        SetUniform(uniform, v);
        return this;
    }
    public Material Set(string uniform, Vector2 v)
    {
        SetUniform(uniform, v);
        return this;
    }
    public Material Set(string uniform, Vector3 v)
    {
        SetUniform(uniform, v);
        return this;
    }
    public Material Set(string uniform, Vector4 v)
    {
        SetUniform(uniform, v);
        return this;
    }
    public Material Set(string uniform, Texture t)
    {
        SetUniform(uniform, t);
        return this;
    }
    /// <summary>[malleus-environment] A vec4 uniform array (see <see cref="SetUniform(string, Vector4[], int)"/>). Fluent.</summary>
    public Material Set(string uniform, Vector4[] values, int count = -1)
    {
        SetUniform(uniform, values, count);
        return this;
    }
    public Material WithColor(Color c)
    {
        Color = c;
        return this;
    }
    /// <summary>Linear float colour (unclamped; <see cref="ColorLinear"/>). Fluent.</summary>
    public Material WithColor(Vector4 linear)
    {
        ColorLinear = linear;
        return this;
    }
    /// <summary>Linear float colour + opacity (unclamped; <see cref="ColorLinear"/>). Fluent.</summary>
    public Material WithColor(Vector3 linear, float opacity = 1f)
    {
        ColorLinear = new Vector4(linear, opacity);
        return this;
    }
    /// <summary>three.js <c>material.side</c> (<see cref="Side"/>). Fluent.</summary>
    public Material WithSide(MaterialSide side)
    {
        Side = side;
        return this;
    }
    /// <summary><see cref="ReceiveShadows"/>. Fluent.</summary>
    public Material WithReceiveShadows(bool on = true)
    {
        ReceiveShadows = on;
        return this;
    }
    public Material WithPbr(float metallic, float roughness)
    {
        Shading = MaterialShading.Pbr;
        Metallic = metallic;
        Roughness = roughness;
        return this;
    }
    public Material WithMaps(Texture? map = null, Texture? normal = null, Texture? orm = null, Texture? emissive = null, float normalScale = 1f)
    {
        if (map != null)
            SetDiffuseTexture(map);
        if (normal != null)
            SetNormalTexture(normal, normalScale);
        if (orm != null)
            SetOrmTexture(orm);
        if (emissive != null)
        {
            SetEmissiveTexture(emissive);
            if (Emissive == Vector3.Zero)
                Emissive = Vector3.One;
        }
        return this;
    }
    public Material WithEmissive(Vector3 linearColor, float intensity = 1f)
    {
        Emissive = linearColor;
        EmissiveIntensity = intensity;
        return this;
    }
    public Material WithBlend(BlendMode blend)
    {
        Blend = blend;
        if (IsTransparent)
            CastShadows = false;
        return this;
    }
    public Material WithUv(Vector2 scale, Vector2 offset = default)
    {
        UvScale = scale;
        UvOffset = offset;
        return this;
    }
    public Material TwoSided(bool on = true)
    {
        DoubleSided = on;
        return this;
    }
    public Material ShadowTwoSided(bool on = true)
    {
        ShadowDoubleSided = on;
        return this;
    }
    public Material Flat(bool on = true)
    {
        FlatShading = on;
        return this;
    }
    public Material AsUnlit()
    {
        Shading = MaterialShading.Unlit;
        return this;
    }
    /// <summary>Attach a <see cref="BdvEngine.SurfaceHook"/> (null removes it). Fluent.</summary>
    public Material WithSurfaceHook(SurfaceHook? hook)
    {
        SurfaceHook = hook;
        return this;
    }
    /// <summary>Whether the shadow pass runs the hook / custom vertex stage (<see cref="ShadowUsesShader"/>).</summary>
    public Material WithShaderShadows(bool on = true)
    {
        ShadowUsesShader = on;
        return this;
    }

    /// <summary>Upload this material's custom uniforms (<see cref="Set(string, float)"/> & co.) to
    /// <paramref name="shader"/>. Hooked materials get their hook's shared uniforms first
    /// (<see cref="SurfaceHook.Set(string, float)"/>), so a material's own value wins.</summary>
    public void ApplyUniforms(Shader shader)
    {
        int unit = 5;
        if (SurfaceHook is { } h && !h.SharedUniforms.IsEmpty)
            h.SharedUniforms.Apply(shader, ref unit);
        _uniforms.Apply(shader, ref unit);
    }

    /// <summary>Release what this material acquired BY NAME: its diffuse / normal map when set from a texture name
    /// (<see cref="TextureManager"/> reference-counts those). <see cref="MaterialManager"/> calls it when the last user
    /// lets go. Maps set as texture objects (<see cref="SetDiffuseTexture(Texture)"/>, <see cref="WithMaps"/>, ORM,
    /// emissive, <see cref="AlphaMap"/>) belong to the caller and stay. The material stays usable: a component using it
    /// again (or <see cref="MaterialManager.Register"/>) re-acquires the named maps.</summary>
    public void Dispose()
    {
        // A texture still alive after the flush (pinned, or other users) stays visible on the material; a disposed one is dropped.
        if (DiffuseTexture != null && _diffuseByName && !_diffuseReleased && !string.IsNullOrEmpty(DiffuseTextureName))
        {
            TextureManager.Flush(DiffuseTextureName);
            if (!TextureManager.Holds(DiffuseTextureName, DiffuseTexture))
                DiffuseTexture = null;
            _diffuseReleased = true;
        }
        if (NormalTexture != null && _normalByName && !_normalReleased && NormalTextureName != null)
        {
            TextureManager.Flush(NormalTextureName);
            if (!TextureManager.Holds(NormalTextureName, NormalTexture))
                NormalTexture = null;
            _normalReleased = true;
        }
    }

    // Named maps given back by Dispose, taken again when the material is used again (Reacquire).
    private bool _diffuseReleased, _normalReleased;

    /// <summary>Undo <see cref="Dispose"/>: a released material that is used again gets its named maps back.</summary>
    internal void Reacquire()
    {
        if (_diffuseReleased)
        {
            _diffuseReleased = false;
            DiffuseTexture = TextureManager.Get(DiffuseTextureName);
        }
        if (_normalReleased)
        {
            _normalReleased = false;
            NormalTexture = TextureManager.Get(NormalTextureName!);
        }
    }
}

/// <summary>Material lifetimes. Every registered material INSTANCE has its own reference count — two distinct
/// materials that share a name are two entries and never alias. A name resolves to the first material registered
/// under it for the by-name calls (<see cref="Get"/>, <see cref="TryPeek"/>, <see cref="Flush"/>: scene files,
/// name-based components); once that one is released the name is free again. A name code still holds (<c>_red =
/// Materials.Standard(…)</c>) brings its material back when it is used again, even if everything drawn with it was
/// removed in between.
///
/// <para>Users hold a reference while they draw: <see cref="MeshComponent"/>, <see cref="InstancedMeshComponent"/> and
/// <see cref="SkinnedMeshComponent"/> take one at construction (<see cref="Acquire"/> / <see cref="Get"/>), give it back
/// in Unload (once, however often Unload runs) and take it again in Load. When the last user lets go the material is
/// unregistered and releases its by-name textures (<see cref="Material.Dispose"/>) unless it is
/// <see cref="Material.Persistent"/>; a material object still held by code stays valid and re-registers on its next
/// use.</para>
/// </summary>
public static class MaterialManager
{
    private sealed class Node
    {
        public required Material Material; public int Count;
    }
    // every registered material, by identity
    private static readonly Dictionary<Material, Node> _byInstance = new(ReferenceEqualityComparer.Instance);
    // name -> the material the by-name calls resolve (other materials in use under a taken name are only in _byInstance)
    private static readonly Dictionary<string, Node> _byName = new();
    // The material a maker gave each name for. A name made up at run time goes with its string. One written in the code
    // never does, and must not be a weak key: the process keeps such a string, the string its material, the material
    // this engine's types, and a run would stay loaded in the live host after every reload.
    private static readonly Dictionary<string, Material> _writtenNames = new();
    private static readonly ConditionalWeakTable<string, Material> _madeUpNames = new();

    /// <summary>Make <paramref name="material"/> resolvable by its name (no reference taken). A name already registered to
    /// a different material keeps resolving to that one; this material is still tracked on its own once a user
    /// acquires it.</summary>
    public static void Register(Material material)
    {
        if (_byInstance.ContainsKey(material) || _byName.ContainsKey(material.Name))
            return;
        Track(material);
    }

    /// <summary>Code was given <paramref name="name"/> instead of the material: it may use it at any later time, also
    /// after the last object drawn with it is gone (a restarted scene frees its old objects after the new ones are
    /// made).</summary>
    internal static void HandOut(string name)
    {
        if (!_byName.TryGetValue(name, out var node))
            return;
        if (string.IsInterned(name) != null)
            _writtenNames[name] = node.Material;
        else
            _madeUpNames.AddOrUpdate(name, node.Material);
    }

    /// <summary>Take a reference on this material INSTANCE (registering it if needed) — what a component drawing a
    /// material object calls. Pair with <see cref="Release"/>.</summary>
    public static Material Acquire(Material material)
    {
        if (!_byInstance.TryGetValue(material, out var node))
            node = Track(material);
        node.Count++;
        return material;
    }

    /// <summary>Give back a reference taken with <see cref="Acquire"/> (or <see cref="Get"/>) on this instance.</summary>
    public static void Release(Material material)
    {
        if (_byInstance.TryGetValue(material, out var node))
            Release(node);
    }

    /// <summary>Look up a material WITHOUT incrementing its reference count — for code that only
    /// wants to inspect or update an existing material (the scene loader updating a colour on hot
    /// reload, the inspector reading current values). <see cref="Get"/> is the "I am now using
    /// this" call and does bump the count.</summary>
    public static bool TryPeek(string name, out Material material)
    {
        if (_byName.TryGetValue(name, out var node))
        {
            material = node.Material;
            return true;
        }
        material = null!;
        return false;
    }

    /// <summary>Take a reference on the material registered under <paramref name="name"/>.</summary>
    public static Material Get(string name)
    {
        if (!_byName.TryGetValue(name, out var node))
        {
            if (!_writtenNames.TryGetValue(name, out var released) && !_madeUpNames.TryGetValue(name, out released))
                throw new InvalidOperationException($"MaterialManager: material '{name}' not registered.");
            node = Track(released);
        }
        node.Count++;
        return node.Material;
    }

    /// <summary>Give back a reference taken with <see cref="Get"/>(<paramref name="name"/>).</summary>
    public static void Flush(string name)
    {
        if (_byName.TryGetValue(name, out var node))
            Release(node);
    }

    /// <summary>True while <paramref name="material"/> (this instance) is registered.</summary>
    public static bool IsRegistered(Material material) => _byInstance.ContainsKey(material);

    /// <summary>References currently held on <paramref name="material"/> (this instance); 0 when unregistered.</summary>
    public static int UserCount(Material material) => _byInstance.TryGetValue(material, out var n) ? n.Count : 0;

    /// <summary>Every registered material (the editor's resource pickers).</summary>
    public static IEnumerable<Material> All => _byInstance.Keys;

    private static Node Track(Material material)
    {
        var node = new Node { Material = material };
        _byInstance[material] = node;
        _byName.TryAdd(material.Name, node);
        material.Reacquire();   // released earlier and used again: its named maps come back
        return node;
    }

    private static void Release(Node node)
    {
        if (--node.Count > 0)
            return;
        // A persistent material belongs to a cache/library that keeps handing it out (shared
        // surfaces, imported model materials): users coming and going must not destroy it.
        if (node.Material.Persistent)
        {
            node.Count = 0;
            return;
        }
        Untrack(node);
        node.Material.Dispose();
    }

    private static void Untrack(Node node)
    {
        var m = node.Material;
        _byInstance.Remove(m);
        if (_byName.TryGetValue(m.Name, out var owner) && ReferenceEquals(owner, node))
            _byName.Remove(m.Name);
    }
}
