using System.Numerics;
using System.Text;
using Silk.NET.OpenGL;

namespace BdvEngine;

// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────────────
// [pipeline] Post effects that FUSE (docs/native/pipeline.md "Post chain").
//
// An effect is a GLSL snippet of one of three kinds, which decides what it may do and how it fuses with its neighbours:
//   Color    vec3 $apply(vec3 c, vec2 uv)   pointwise: grade, tonemap, vignette, tunnel, fade, grain, bloom composite …
//   Distort  vec2 $distort(vec2 uv)         moves where the image is read: warp, melt, shake …
//   Gather   vec3 $gather(vec2 uv)          reads the input image around uv (bdvInput): FXAA, chromatic split, blur, sharpen …
// Consecutive effects become ONE full-screen pass as long as the pass has the shape  Distort* Gather? Color* — a new pass
// starts only where an effect would have to read the previous effect's output at another pixel. Seven dread layers, a
// grade and the tonemap are one pass; FXAA after them is a second. `$` in a snippet is the effect's own prefix (its
// uniforms and functions never collide, the same effect may appear twice).
// Enabled is structural (programs are cached per structure: toggling back costs nothing); Weight is a uniform: 0 skips
// the effect inside the pass, values between blend it with its input.
// Producers (bloom) run their own graph passes (compute on WebGPU) before the pass that composites their result.
// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────────────

/// <summary>How a post effect reads its input — and so what it can fuse with (see <see cref="PostEffect"/>).</summary>
public enum EffectStage
{
    /// <summary>Pointwise colour transform: <c>vec3 $apply(vec3 c, vec2 uv)</c>.</summary>
    Color,
    /// <summary>Moves where the input is read: <c>vec2 $distort(vec2 uv)</c>.</summary>
    Distort,
    /// <summary>Reads the input image around the pixel (<c>bdvInput(uv)</c>): <c>vec3 $gather(vec2 uv)</c>.</summary>
    Gather,
}

/// <summary>
/// One effect of a <see cref="PostChain"/>. Subclass it for an effect with C# parameters (override <see cref="Glsl"/> and
/// <see cref="Bind"/>), or use <see cref="ShaderEffect"/> for GLSL with named uniforms.
/// </summary>
public abstract class PostEffect
{
    protected PostEffect(string name)
    {
        Name = name;
    }
    public string Name
    {
        get; set;
    }
    /// <summary>In the chain or not (structural: the fused programs are rebuilt, then cached, when it changes).</summary>
    public bool Enabled = true;
    /// <summary>0 = no effect (skipped inside its pass, no cost beyond a uniform test), 1 = full, between = blended with the
    /// effect's input. Animate it freely.</summary>
    [Range(0f, 1f)] public float Weight = 1f;

    /// <summary>The effect's kind (what it may read, how it fuses).</summary>
    public abstract EffectStage Stage
    {
        get;
    }
    /// <summary>[wyrdmark-post] When it runs: in the post chain (default) or inside the world pass after its opaque lanes
    /// (<see cref="GtaoEffect"/>: before water, glass and particles draw).</summary>
    public virtual EffectPhase Phase => EffectPhase.Post;
    /// <summary>[wyrdmark-post] The effect reads the opaque world (<see cref="SceneTextures"/> grabbed between the opaque and
    /// transparent lanes) in the post chain (a DOF that keeps transparents sharp, TAA's reactive mask).</summary>
    internal virtual bool WantsOpaqueGrab => false;
    /// <summary>GLSL with <c>$</c> placeholders: uniforms + the stage's function (<c>$apply</c> / <c>$distort</c> / <c>$gather</c>).</summary>
    protected internal abstract string Glsl
    {
        get;
    }
    /// <summary>A number identifying the GLSL variant (0 if <see cref="Glsl"/> never changes): programs are cached by it.</summary>
    protected internal virtual int Variant => 0;
    /// <summary>The result is display-referred (tonemapped and encoded): later intermediates can be 8-bit.</summary>
    protected internal virtual bool OutputsDisplay => false;
    /// <summary>The snippet calls <c>bdvDepth</c> / <c>bdvViewDistance</c> (the world's depth is bound).</summary>
    protected internal virtual bool NeedsDepth => false;
    /// <summary>Upload this frame's uniforms (called with the fused program bound).</summary>
    protected internal virtual void Bind(EffectBinder b)
    {
    }

    // ── producers: effects with passes of their own (bloom, god rays, …) ──
    /// <summary>True: <see cref="Produce"/> declares frame-graph passes before the fused pass that holds this effect's
    /// <see cref="Glsl"/> (which composites what they made, sampling it with <see cref="EffectBinder.Texture(string, RgTexture)"/>).</summary>
    public virtual bool IsProducer => false;
    /// <summary>A producer reading the chain's input (the scene), not the image at its own position: no pass break before it.</summary>
    public virtual bool ReadsScene => false;
    /// <summary>Declare this frame's passes (<c>ctx.RenderGraph.Add(…)</c>); <paramref name="input"/> is the image they read.</summary>
    protected internal virtual void Produce(PostContext ctx, RgTexture input)
    {
    }
    /// <summary>Declare the textures <see cref="Bind"/> samples (the fused pass reads them: keeps the producer's passes alive).</summary>
    protected internal virtual void DeclareReads(RgBuilder b)
    {
    }
}

/// <summary>Sets one effect's uniforms inside the fused program (names are the effect's local names, without the prefix).
/// Locations are cached per program: no lookups or allocations after the first frame.</summary>
public sealed class EffectBinder
{
    internal FusedProgram Program = null!;
    internal int Index;
    internal int NextUnit;
    internal RgContext? Ctx;
    private Dictionary<string, Shader.Location> _locs = null!;

    internal void Begin(FusedProgram p, int index, Dictionary<string, Shader.Location> cache, RgContext ctx)
    {
        Program = p;
        Index = index;
        _locs = cache;
        Ctx = ctx;
    }

    private Shader.Location Loc(string local)
    {
        if (!_locs.TryGetValue(local, out var l))
        {
            l = Program.Shader.UniformIfPresent("e" + Index + "_" + local);
            _locs[local] = l;
        }
        return l;
    }

    public void Set(string name, float v)
    {
        var l = Loc(name);
        if (Shader.IsPresent(l))
            Program.Shader.SetUniform(l, v);
    }
    public void Set(string name, int v)
    {
        var l = Loc(name);
        if (Shader.IsPresent(l))
            Program.Shader.SetUniform(l, v);
    }
    public void Set(string name, Vector2 v)
    {
        var l = Loc(name);
        if (Shader.IsPresent(l))
            Program.Shader.SetUniform(l, v);
    }
    public void Set(string name, Vector3 v)
    {
        var l = Loc(name);
        if (Shader.IsPresent(l))
            Program.Shader.SetUniform(l, v);
    }
    public void Set(string name, Vector4 v)
    {
        var l = Loc(name);
        if (Shader.IsPresent(l))
            Program.Shader.SetUniform(l, v);
    }
    /// <summary>[wyrdmark-post] A mat4 uniform (camera matrices of reprojecting effects).</summary>
    public void Set(string name, in Matrix4x4 v)
    {
        var l = Loc(name);
        if (Shader.IsPresent(l))
            Program.Shader.SetUniform(l, v);
    }
    /// <summary>Bind a texture to the effect's sampler <paramref name="name"/> (a free unit of the pass).</summary>
    public void Texture(string name, Texture? tex) => TextureGl(name, tex?.GlHandle ?? 0, tex);
    /// <summary>Bind a frame-graph texture (a producer's output) to the effect's sampler <paramref name="name"/>.</summary>
    public void Texture(string name, RgTexture tex) => TextureGl(name, Ctx!.Gl(tex), null);

    private void TextureGl(string name, uint gl, Texture? t)
    {
        var l = Loc(name);
        if (!Shader.IsPresent(l))
            return;
        int unit = NextUnit++;
        var g = Gfx.Ctx;
        if (t != null)
            t.Activate(unit);
        else
        {
            g.ActiveTexture(TextureUnit.Texture0 + unit);
            g.BindTexture(TextureTarget.Texture2D, gl);
        }
        Program.Shader.SetUniform(l, unit);
    }
}

/// <summary>
/// A post effect written in GLSL: <code>
/// var tunnel = new ShaderEffect("tunnel", EffectStage.Color, @"
///     uniform float $amount;
///     vec3 $apply(vec3 c, vec2 uv) { float r = length(uv - 0.5); return c * (1.0 - $amount * smoothstep(0.25, 0.75, r)); }")
///     .Set("amount", 0.3f);
/// </code>
/// Built-ins every snippet may use: <c>u_time</c>, <c>u_resolution</c> (output px), <c>u_texel</c> (1 / input size),
/// <c>u_aspect</c>, <c>bdvInput(uv)</c> / <c>bdvInputLod(uv, lod)</c> (the pass's input image: Gather effects),
/// <c>bdvScene(uv)</c> (the scene as rendered, before any effect),
/// <c>bdvLuma(c)</c>, <c>bdvHash(p)</c>; with <see cref="UsesDepth"/>: <c>bdvDepth(uv)</c> (the world's window depth) and
/// <c>bdvViewDistance(depth)</c>. three.js ShaderPass shaders port by moving their <c>main</c> body into the stage function.
/// </summary>
public sealed class ShaderEffect : PostEffect
{
    private struct U
    {
        public string Name; public int Kind; public Vector4 V; public int I; public Texture? Tex;
    }
    private U[] _u = new U[8];
    private int _n;
    private string _glsl;
    private int _variant;
    private readonly EffectStage _stage;

    public ShaderEffect(string name, EffectStage stage, string glsl) : base(name) { _stage = stage; _glsl = glsl; _variant = StableHash(glsl); }
    public override EffectStage Stage => _stage;
    protected internal override string Glsl => _glsl;
    protected internal override int Variant => _variant;
    /// <summary>Replace the GLSL (recompiles the passes that hold it on next use).</summary>
    public string Source
    {
        get => _glsl; set
        {
            _glsl = value;
            _variant = StableHash(value);
        }
    }
    /// <summary>The snippet reads the world depth (<c>bdvDepth</c>).</summary>
    public bool UsesDepth;
    /// <summary>The snippet's result is display-referred (it tonemaps / encodes).</summary>
    public bool Display;
    protected internal override bool NeedsDepth => UsesDepth;
    protected internal override bool OutputsDisplay => Display;

    private ref U Slot(string name)
    {
        for (int i = 0; i < _n; i++)
            if (ReferenceEquals(_u[i].Name, name) || _u[i].Name == name)
                return ref _u[i];
        if (_n == _u.Length)
            Array.Resize(ref _u, _n * 2);
        _u[_n].Name = name;
        return ref _u[_n++];
    }
    public ShaderEffect Set(string name, float v)
    {
        ref var u = ref Slot(name);
        u.Kind = 1;
        u.V = new Vector4(v, 0, 0, 0);
        return this;
    }
    public ShaderEffect Set(string name, Vector2 v)
    {
        ref var u = ref Slot(name);
        u.Kind = 2;
        u.V = new Vector4(v, 0, 0);
        return this;
    }
    public ShaderEffect Set(string name, Vector3 v)
    {
        ref var u = ref Slot(name);
        u.Kind = 3;
        u.V = new Vector4(v, 0);
        return this;
    }
    public ShaderEffect Set(string name, Vector4 v)
    {
        ref var u = ref Slot(name);
        u.Kind = 4;
        u.V = v;
        return this;
    }
    public ShaderEffect SetInt(string name, int v)
    {
        ref var u = ref Slot(name);
        u.Kind = 0;
        u.I = v;
        return this;
    }
    public ShaderEffect SetTexture(string name, Texture? t)
    {
        ref var u = ref Slot(name);
        u.Kind = 5;
        u.Tex = t;
        return this;
    }
    /// <summary>The value last set for <paramref name="name"/> (x component; 0 when unset).</summary>
    public float Get(string name)
    {
        for (int i = 0; i < _n; i++)
            if (_u[i].Name == name)
                return _u[i].V.X;
        return 0f;
    }

    protected internal override void Bind(EffectBinder b)
    {
        for (int i = 0; i < _n; i++)
        {
            ref var u = ref _u[i];
            switch (u.Kind)
            {
                case 0:
                    b.Set(u.Name, u.I);
                    break;
                case 1:
                    b.Set(u.Name, u.V.X);
                    break;
                case 2:
                    b.Set(u.Name, new Vector2(u.V.X, u.V.Y));
                    break;
                case 3:
                    b.Set(u.Name, new Vector3(u.V.X, u.V.Y, u.V.Z));
                    break;
                case 4:
                    b.Set(u.Name, u.V);
                    break;
                case 5:
                    b.Texture(u.Name, u.Tex);
                    break;
            }
        }
    }

    internal static int StableHash(string s)
    {
        unchecked
        {
            int h = 17;
            foreach (char c in s)
                h = h * 31 + c;
            return h;
        }
    }
}

// ── built-in effects ─────────────────────────────────────────────────────────────────────────────────────────────────

/// <summary>Exposure, a tone curve and the output encoding (the HDR → display step). Display-referred afterwards.</summary>
public sealed class ToneMapEffect : PostEffect
{
    public ToneMapEffect() : base("tonemap") { }
    public TonemapMode Curve = TonemapMode.AgX;
    [Range(0.05f, 8f)] public float Exposure = 1f;
    /// <summary>Encode with the exact sRGB transfer function (else the <see cref="Gamma"/> power curve; 0 = leave linear).</summary>
    public bool Srgb = true;
    [Range(0f, 3f)] public float Gamma = 2.2f;
    public override EffectStage Stage => EffectStage.Color;
    protected internal override int Variant => (int)Curve * 4 + (Srgb ? 1 : Gamma > 0 ? 2 : 3);
    protected internal override bool OutputsDisplay => Srgb || Gamma > 0;
    protected internal override string Glsl => PostGlsl.ToneMap(Curve, Srgb ? 1 : Gamma > 0 ? 2 : 0);
    protected internal override void Bind(EffectBinder b)
    {
        b.Set("exposure", Exposure);
        b.Set("gamma", MathF.Max(Gamma, 0.01f));
    }
}

/// <summary>Colour grade in linear light: exposure trim, saturation, a power contrast around mid-grey (never clips deep darks),
/// tint, and split toning (shadow / highlight tints).</summary>
public sealed class GradeEffect : PostEffect
{
    public GradeEffect() : base("grade") { }
    [Range(0f, 4f)] public float Exposure = 1f;
    [Range(0f, 3f)] public float Saturation = 1f;
    [Range(0.2f, 3f)] public float Contrast = 1f;
    public Vector3 Tint = Vector3.One, ShadowTint = Vector3.One, HighlightTint = Vector3.One;
    public override EffectStage Stage => EffectStage.Color;
    protected internal override string Glsl => @"
uniform float $exposure, $saturation, $contrast; uniform vec3 $tint, $shadowTint, $highTint;
vec3 $apply(vec3 c, vec2 uv) {
    c *= $exposure * $tint;
    float l = bdvLuma(c);
    c = mix(vec3(l), c, $saturation);
    c = mix(c * $shadowTint, c * $highTint, smoothstep(0.02, 0.6, l));
    return 0.18 * pow(max(c, vec3(0.0)) / 0.18, vec3($contrast));
}";
    protected internal override void Bind(EffectBinder b)
    {
        b.Set("exposure", Exposure);
        b.Set("saturation", Saturation);
        b.Set("contrast", Contrast);
        b.Set("tint", Tint);
        b.Set("shadowTint", ShadowTint);
        b.Set("highTint", HighlightTint);
    }
}

/// <summary>Darken (or tint) toward the frame's edges.</summary>
public sealed class VignetteEffect : PostEffect
{
    public VignetteEffect() : base("vignette") { }
    [Range(0f, 1f)] public float Amount = 0.35f;
    /// <summary>Radius where the darkening starts / is full (fraction of the half-diagonal).</summary>
    public float Inner = 0.2f, Outer = 1.05f;
    public Vector3 Color = Vector3.Zero;
    public override EffectStage Stage => EffectStage.Color;
    protected internal override string Glsl => @"
uniform float $amount, $inner, $outer; uniform vec3 $color;
vec3 $apply(vec3 c, vec2 uv) {
    vec2 d = uv - 0.5; float r = length(d * vec2(u_aspect, 1.0)) * 0.85;
    return mix($color, c, mix(1.0 - $amount, 1.0, smoothstep($outer, $inner, r)));
}";
    protected internal override void Bind(EffectBinder b)
    {
        b.Set("amount", Amount);
        b.Set("inner", Inner);
        b.Set("outer", Outer);
        b.Set("color", Color);
    }
}

/// <summary>Radial chromatic aberration (red and blue split along the radius).</summary>
public sealed class ChromaticAberrationEffect : PostEffect
{
    public ChromaticAberrationEffect() : base("chromatic") { }
    /// <summary>Split at the frame edge, in uv units.</summary>
    [Range(0f, 0.05f)] public float Amount = 0.003f;
    public override EffectStage Stage => EffectStage.Gather;
    protected internal override string Glsl => @"
uniform float $amount;
vec3 $gather(vec2 uv) { vec2 d = (uv - 0.5) * $amount * 2.0; return vec3(bdvInput(uv + d).r, bdvInput(uv).g, bdvInput(uv - d).b); }";
    protected internal override void Bind(EffectBinder b) => b.Set("amount", Amount);
}

/// <summary>Animated film grain, stronger in the mid-tones.</summary>
public sealed class GrainEffect : PostEffect
{
    public GrainEffect() : base("grain") { }
    [Range(0f, 0.2f)] public float Amount = 0.03f;
    public override EffectStage Stage => EffectStage.Color;
    protected internal override string Glsl => @"
uniform float $amount;
vec3 $apply(vec3 c, vec2 uv) { float g = bdvHash(uv * u_resolution + fract(u_time * 13.7)) - 0.5; return c + g * $amount * (0.4 + 0.6 * sqrt(max(bdvLuma(c), 0.0))); }";
    protected internal override void Bind(EffectBinder b) => b.Set("amount", Amount);
}

/// <summary>Fade toward a colour (transitions, death, waking).</summary>
public sealed class FadeEffect : PostEffect
{
    public FadeEffect() : base("fade") { }
    [Range(0f, 1f)] public float Amount;
    public Vector3 Color = Vector3.Zero;
    public override EffectStage Stage => EffectStage.Color;
    protected internal override string Glsl => @"
uniform float $amount; uniform vec3 $color;
vec3 $apply(vec3 c, vec2 uv) { return mix(c, $color, clamp($amount, 0.0, 1.0)); }";
    protected internal override void Bind(EffectBinder b)
    {
        b.Set("amount", Amount);
        b.Set("color", Color);
    }
}

/// <summary>A light unsharp mask on luminance, limited so it never rings (renders below the screen's density).</summary>
public sealed class SharpenEffect : PostEffect
{
    public SharpenEffect() : base("sharpen") { }
    [Range(0f, 1f)] public float Amount = 0.2f;
    [Range(0f, 0.2f)] public float Limit = 0.045f;
    public override EffectStage Stage => EffectStage.Gather;
    protected internal override string Glsl => @"
uniform float $amount, $limit;
vec3 $gather(vec2 uv) {
    vec3 b = bdvInput(uv).rgb;
    vec3 n = bdvInput(uv + vec2(u_texel.x, 0.0)).rgb + bdvInput(uv - vec2(u_texel.x, 0.0)).rgb + bdvInput(uv + vec2(0.0, u_texel.y)).rgb + bdvInput(uv - vec2(0.0, u_texel.y)).rgb;
    return b + clamp(bdvLuma(b * 4.0 - n) * $amount, -$limit, $limit);
}";
    protected internal override void Bind(EffectBinder b)
    {
        b.Set("amount", Amount);
        b.Set("limit", Limit);
    }
}

/// <summary>Fast approximate anti-aliasing on the display-referred image (luminance-edge search, subpixel blend) — the
/// quality of three.js's FXAAShader; place it after the tonemap.</summary>
public sealed class FxaaEffect : PostEffect
{
    internal static bool FastLumaEnabled = Environment.GetEnvironmentVariable("BDV_FXAA_FAST") != "0";
    internal static bool? FastLumaAB;
    internal static bool FastLumaActive => FastLumaAB ?? FastLumaEnabled;

    public FxaaEffect() : base("fxaa") { }
    [Range(0f, 0.2f)] public float ContrastThreshold = 0.0312f;
    [Range(0f, 0.5f)] public float RelativeThreshold = 0.063f;
    [Range(0f, 1f)] public float Subpixel = 1f;
    public override EffectStage Stage => EffectStage.Gather;
    protected internal override bool OutputsDisplay => true;
    protected internal override string Glsl => PostGlsl.Fxaa;
    protected internal override void Bind(EffectBinder b)
    {
        b.Set("contrast", ContrastThreshold);
        b.Set("relative", RelativeThreshold);
        b.Set("subpixel", Subpixel);
    }
}

/// <summary>The ordered post effects of a <see cref="RenderPipelineSettings"/>. Empty = tonemap with the environment's
/// <see cref="PostFxSettings"/> exposure / curve / encoding.</summary>
public sealed class PostChain
{
    public List<PostEffect> Effects { get; } = new();
    public T Add<T>(T effect) where T : PostEffect
    {
        Effects.Add(effect);
        return effect;
    }
    public T Insert<T>(int index, T effect) where T : PostEffect
    {
        Effects.Insert(Math.Clamp(index, 0, Effects.Count), effect);
        return effect;
    }
    /// <summary>Insert right after <paramref name="after"/> (at the end when it isn't in the chain).</summary>
    public T InsertAfter<T>(PostEffect after, T effect) where T : PostEffect
    {
        int i = Effects.IndexOf(after);
        Effects.Insert(i < 0 ? Effects.Count : i + 1, effect);
        return effect;
    }
    public bool Remove(PostEffect effect) => Effects.Remove(effect);
    public PostEffect? Find(string name)
    {
        foreach (var e in Effects)
            if (e.Name == name)
                return e;
        return null;
    }
}

/// <summary>What a producer sees while declaring its passes.</summary>
public sealed class PostContext
{
    internal RenderGraph Graph = null!;
    internal FramePipeline Pipeline = null!;
    public RenderGraph RenderGraph => Graph;
    /// <summary>Size of the image the effect is given (the rendered resolution, or the window's after a temporal
    /// upscale).</summary>
    public int Width, Height;
    /// <summary>The window's size.</summary>
    public int OutputWidth, OutputHeight;
    public bool Compute => Gfx.IsRhi && Gfx.Rhi!.Device.Caps.Compute;
}

/// <summary>A fused full-screen program: one pass of the chain.</summary>
internal sealed class FusedProgram : IDisposable
{
    public FullscreenShader Shader = null!;
    public PostEffect[] Effects = Array.Empty<PostEffect>();
    public Shader.Location[] Weights = Array.Empty<Shader.Location>();
    public readonly Dictionary<string, Shader.Location>[] Caches;
    public Shader.Location LInput, LDepth, LDepthProj, LRes, LTexel, LTime, LAspect, LScene, LOverlay;
    public bool NeedsDepth, NeedsScene, NeedsOverlay;   // [overlay] NeedsOverlay: an effect calls bdvOverlay(uv)
    public FusedProgram(int n)
    {
        Caches = new Dictionary<string, Shader.Location>[n];
        for (int i = 0; i < n; i++)
            Caches[i] = new();
    }
    public void Dispose() => Shader.Dispose();

    public static FusedProgram Build(string name, PostEffect[] effects, bool writeLumaAlpha = false, bool fxaaLumaAlpha = false)
    {
        var p = new FusedProgram(effects.Length) { Effects = effects };
        foreach (var e in effects)
        {
            p.NeedsDepth |= e.NeedsDepth;
            p.NeedsScene |= e.Glsl.Contains("bdvScene(");
            p.NeedsOverlay |= e.Glsl.Contains("bdvOverlay(");   // [overlay]
        }
        var sb = new StringBuilder();
        sb.Append(PostGlsl.Header);
        if (fxaaLumaAlpha)
            sb.Append("#define BDV_FXAA_LUMA_ALPHA 1\n");
        if (p.NeedsDepth)
            sb.Append(PostGlsl.DepthHelpers);
        if (p.NeedsOverlay)
            sb.Append(PostGlsl.OverlayHelpers);   // [overlay]
        if (p.NeedsScene)
            sb.Append("uniform sampler2D u_scene;\nvec4 bdvScene(vec2 uv) { return texture(u_scene, uv); }\n");
        for (int i = 0; i < effects.Length; i++)
        {
            string pre = "e" + i + "_";
            sb.Append("\n// ── ").Append(effects[i].Name).Append(" (").Append(effects[i].Stage).Append(")\nuniform float ").Append(pre).Append("w;\n");
            sb.Append(effects[i].Glsl.Replace("$", pre)).Append('\n');
        }
        // Sequential semantics in one pass. Pass k of the chain reads its input at d_k(uv) (Distort), around uv (Gather) or at
        // uv (Color). So: walk BACK from the output to find the coordinate each effect works at (a distortion moves it for
        // everything before it), then evaluate forward. A Gather may only be preceded by distortions: its reads of the
        // input go through them (bdvInput → bdvDistort, applied last-first).
        int g = Array.FindIndex(effects, e => e.Stage == EffectStage.Gather);
        sb.Append("\nvec2 bdvDistort(vec2 uv) {\n");
        for (int d = g - 1; d >= 0; d--)
        {
            if (effects[d].Stage != EffectStage.Distort)
                throw new InvalidOperationException($"post: {effects[g].Name} (Gather) can only follow distortions in a pass");
            sb.Append("    if (e").Append(d).Append("_w > 0.0) uv = mix(uv, e").Append(d).Append("_distort(uv), e").Append(d).Append("_w);\n");
        }
        sb.Append("    return uv;\n}\n");
        sb.Append("\nvoid main() {\n    vec2 u = v_uv;\n");
        int start = g >= 0 ? g + 1 : 0;
        for (int k = effects.Length - 1; k >= start; k--)
        {
            if (effects[k].Stage == EffectStage.Gather)
                throw new InvalidOperationException($"post: two gathers in one pass ({effects[k].Name})");
            if (effects[k].Stage == EffectStage.Color)
                sb.Append("    vec2 u").Append(k).Append(" = u;\n");
            else
                sb.Append("    if (e").Append(k).Append("_w > 0.0) u = mix(u, e").Append(k).Append("_distort(u), e").Append(k).Append("_w);\n");
        }
        bool skipOuterFetch = g == 0 && effects[0] is FxaaEffect;
        if (skipOuterFetch)
        {
            sb.Append("    vec4 src;\n    vec3 c;\n");
            sb.Append("    if (e0_w >= 1.0) { src = vec4(0.0, 0.0, 0.0, 1.0); c = e0_gather(u); }\n");
            sb.Append("    else { src = bdvInput(u); c = src.rgb; if (e0_w > 0.0) c = mix(c, e0_gather(u), e0_w); }\n");
        }
        else
        {
            sb.Append(g >= 0 ? "    vec4 src = bdvInput(u);\n" : "    vec4 src = texture(u_input, u);\n");
            sb.Append("    vec3 c = src.rgb;\n");
            if (g >= 0)
                sb.Append("    if (e").Append(g).Append("_w > 0.0) c = mix(c, e").Append(g).Append("_gather(u), e").Append(g).Append("_w);\n");
        }
        for (int k = start; k < effects.Length; k++)
            if (effects[k].Stage == EffectStage.Color)
                sb.Append("    if (e").Append(k).Append("_w > 0.0) c = mix(c, e").Append(k).Append("_apply(c, u").Append(k).Append("), e").Append(k).Append("_w);\n");
        sb.Append(writeLumaAlpha ? "    fragColor = vec4(c, dot(c, vec3(0.3, 0.59, 0.11)));\n}\n" : "    fragColor = vec4(c, src.a);\n}\n");
        p.Shader = new FullscreenShader("post_" + name, sb.ToString());
        var s = p.Shader;
        p.LInput = s.UniformIfPresent("u_input");
        p.LDepth = s.UniformIfPresent("u_sceneDepth");
        p.LDepthProj = s.UniformIfPresent("u_sceneDepthProj");
        p.LRes = s.UniformIfPresent("u_resolution");
        p.LTexel = s.UniformIfPresent("u_texel");
        p.LTime = s.UniformIfPresent("u_time");
        p.LAspect = s.UniformIfPresent("u_aspect");
        p.LScene = s.UniformIfPresent("u_scene");
        p.LOverlay = s.UniformIfPresent("u_overlayDepth");   // [overlay]
        p.Weights = new Shader.Location[effects.Length];
        for (int i = 0; i < effects.Length; i++)
            p.Weights[i] = s.UniformIfPresent("e" + i + "_w");
        return p;
    }
}

/// <summary>GLSL of the built-in effects and of every fused pass.</summary>
internal static class PostGlsl
{
    public const string Header = @"#version 410 core
in vec2 v_uv;
out vec4 fragColor;
uniform sampler2D u_input;
uniform vec2 u_resolution;
uniform vec2 u_texel;
uniform float u_time;
uniform float u_aspect;
vec2 bdvDistort(vec2 uv);
vec4 bdvInput(vec2 uv) { return texture(u_input, bdvDistort(uv)); }
vec4 bdvInputLod(vec2 uv, float lod) { return textureLod(u_input, bdvDistort(uv), lod); }
float bdvLuma(vec3 c) { return dot(c, vec3(0.2126, 0.7152, 0.0722)); }
float bdvHash(vec2 p) { return fract(sin(dot(p, vec2(12.9898, 78.233))) * 43758.5453); }
";

    public const string DepthHelpers = @"
uniform sampler2D u_sceneDepth;
uniform vec4 u_sceneDepthProj;
float bdvDepth(vec2 uv) { return texture(u_sceneDepth, uv).r; }
float bdvViewDistance(float depth) {
    float n = depth * 2.0 - 1.0;
    return -(u_sceneDepthProj.y - n * u_sceneDepthProj.w) / (n * u_sceneDepthProj.z - u_sceneDepthProj.x);
}
";

    /// <summary>[overlay] <c>bdvOverlay(uv)</c>: 1 where a camera pass that clears depth (a first-person viewmodel) drew over the
    /// world after the depth grab, else 0 — <c>bdvDepth</c> there is the world BEHIND it (see <see cref="SceneTextures.OverlayDepth"/>).</summary>
    public const string OverlayHelpers = @"
uniform sampler2D u_overlayDepth;
float bdvOverlay(vec2 uv) { return texture(u_overlayDepth, uv).r < 0.99999 ? 1.0 : 0.0; }
";

    /// <summary>Exposure + curve + encode (0 = linear, 1 = sRGB, 2 = gamma power). The curves are three.js r186's.</summary>
    public static string ToneMap(TonemapMode mode, int encode)
    {
        string curve = mode switch
        {
            TonemapMode.Reinhard => "c = clamp(c / (vec3(1.0) + c), 0.0, 1.0);",
            TonemapMode.Aces => "c = clamp((c * (2.51 * c + 0.03)) / (c * (2.43 * c + 0.59) + 0.14), 0.0, 1.0);",
            TonemapMode.AcesFilmic => "c = $acesFilmic(c);",
            TonemapMode.Neutral => "c = $neutral(c);",
            TonemapMode.AgX => "c = $agx(c);",
            TonemapMode.Cineon => "c = max(vec3(0.0), c - 0.004); c = pow((c * (6.2 * c + 0.5)) / (c * (6.2 * c + 1.7) + 0.06), vec3(2.2));",
            _ => "",
        };
        string enc = encode switch
        {
            1 => "c = mix(1.055 * pow(max(c, vec3(0.0)), vec3(0.41666)) - 0.055, c * 12.92, vec3(lessThanEqual(c, vec3(0.0031308))));",
            2 => "c = pow(max(c, vec3(0.0)), vec3(1.0 / $gamma));",
            _ => "",
        };
        return @"
uniform float $exposure, $gamma;
vec3 $acesFilmic(vec3 color) {
    const mat3 ACESInputMat = mat3(vec3(0.59719, 0.07600, 0.02840), vec3(0.35458, 0.90834, 0.13383), vec3(0.04823, 0.01566, 0.83777));
    const mat3 ACESOutputMat = mat3(vec3(1.60475, -0.10208, -0.00327), vec3(-0.53108, 1.10813, -0.07276), vec3(-0.07367, -0.00605, 1.07602));
    color /= 0.6;
    color = ACESInputMat * color;
    vec3 a = color * (color + 0.0245786) - 0.000090537;
    vec3 b = color * (0.983729 * color + 0.4329510) + 0.238081;
    color = ACESOutputMat * (a / b);
    return clamp(color, 0.0, 1.0);
}
vec3 $agx(vec3 color) {
    const mat3 toRec2020 = mat3(vec3(0.6274, 0.0691, 0.0164), vec3(0.3293, 0.9195, 0.0880), vec3(0.0433, 0.0113, 0.8956));
    const mat3 fromRec2020 = mat3(vec3(1.6605, -0.1246, -0.0182), vec3(-0.5876, 1.1329, -0.1006), vec3(-0.0728, -0.0083, 1.1187));
    const mat3 inset = mat3(vec3(0.856627153315983, 0.137318972929847, 0.11189821299995), vec3(0.0951212405381588, 0.761241990602591, 0.0767994186031903), vec3(0.0482516061458583, 0.101439036467562, 0.811302368396859));
    const mat3 outset = mat3(vec3(1.1271005818144368, -0.1413297634984383, -0.14132976349843826), vec3(-0.11060664309660323, 1.157823702216272, -0.11060664309660294), vec3(-0.016493938717834573, -0.016493938717834257, 1.2519364065950405));
    const float minEv = -12.47393, maxEv = 4.026069;
    color = inset * (toRec2020 * color);
    color = clamp((log2(max(color, 1e-10)) - minEv) / (maxEv - minEv), 0.0, 1.0);
    vec3 x2 = color * color; vec3 x4 = x2 * x2;
    color = 15.5 * x4 * x2 - 40.14 * x4 * color + 31.96 * x4 - 6.868 * x2 * color + 0.4298 * x2 + 0.1191 * color - 0.00232;
    color = outset * color;
    color = pow(max(vec3(0.0), color), vec3(2.2));
    return clamp(fromRec2020 * color, 0.0, 1.0);
}
vec3 $neutral(vec3 color) {
    const float StartCompression = 0.8 - 0.04;
    const float Desaturation = 0.15;
    float x = min(color.r, min(color.g, color.b));
    float offset = x < 0.08 ? x - 6.25 * x * x : 0.04;
    color -= offset;
    float peak = max(color.r, max(color.g, color.b));
    if (peak < StartCompression) return color;
    float d = 1.0 - StartCompression;
    float newPeak = 1.0 - d * d / (peak + d - StartCompression);
    color *= newPeak / peak;
    float g = 1.0 - 1.0 / (Desaturation * (peak - newPeak) + 1.0);
    return mix(color, vec3(newPeak), g);
}
vec3 $apply(vec3 c, vec2 uv) {
    c *= $exposure;
    " + curve + @"
    " + enc + @"
    return c;
}";
    }

    /// <summary>FXAA (luminance neighbourhood, edge direction, a 6-step edge search with an 8-texel guess, subpixel blend), unrolled.</summary>
    public const string Fxaa = @"
uniform float $contrast, $relative, $subpixel;
#ifdef BDV_FXAA_LUMA_ALPHA
float $l(vec2 uv) { return bdvInput(uv).a; }
#else
float $l(vec2 uv) { return dot(bdvInput(uv).rgb, vec3(0.3, 0.59, 0.11)); }
#endif
vec3 $gather(vec2 uv) {
    vec2 t = u_texel;
    vec4 mTex = bdvInput(uv);
#ifdef BDV_FXAA_LUMA_ALPHA
    float m = mTex.a;
    float n, e, s, w, ne, sw;
    bool oneToOne = abs(u_resolution.x * t.x - 1.0) < 0.001 && abs(u_resolution.y * t.y - 1.0) < 0.001;
    if (oneToOne) {
        vec4 g0 = textureGather(u_input, uv + 0.5 * t, 3);
        vec4 g1 = textureGather(u_input, uv - 0.5 * t, 3);
        n = g0.x; ne = g0.y; e = g0.z;
        w = g1.x; s = g1.z; sw = g1.w;
    } else {
        n = $l(uv + vec2(0.0, t.y)); e = $l(uv + vec2(t.x, 0.0));
        s = $l(uv - vec2(0.0, t.y)); w = $l(uv - vec2(t.x, 0.0));
    }
    float hi = max(max(max(max(n, e), s), w), m), lo = min(min(min(min(n, e), s), w), m), contrast = hi - lo;
    if (contrast < max($contrast, $relative * hi)) return mTex.rgb;
    if (!oneToOne) { ne = $l(uv + t); sw = $l(uv - t); }
    float nw = $l(uv + vec2(-t.x, t.y)), se = $l(uv + vec2(t.x, -t.y));
#else
    float m = dot(mTex.rgb, vec3(0.3, 0.59, 0.11));
    float n = $l(uv + vec2(0.0, t.y)), e = $l(uv + vec2(t.x, 0.0)), s = $l(uv - vec2(0.0, t.y)), w = $l(uv - vec2(t.x, 0.0));
    float hi = max(max(max(max(n, e), s), w), m), lo = min(min(min(min(n, e), s), w), m), contrast = hi - lo;
    if (contrast < max($contrast, $relative * hi)) return mTex.rgb;
    float ne = $l(uv + t), nw = $l(uv + vec2(-t.x, t.y)), se = $l(uv + vec2(t.x, -t.y)), sw = $l(uv - t);
#endif
    float f = (2.0 * (n + e + s + w) + ne + nw + se + sw) * (1.0 / 12.0);
    f = clamp(abs(f - m) / contrast, 0.0, 1.0);
    float pixelBlend = smoothstep(0.0, 1.0, f); pixelBlend *= pixelBlend * $subpixel;
    float horizontal = abs(n + s - 2.0 * m) * 2.0 + abs(ne + se - 2.0 * e) + abs(nw + sw - 2.0 * w);
    float vertical = abs(e + w - 2.0 * m) * 2.0 + abs(ne + nw - 2.0 * n) + abs(se + sw - 2.0 * s);
    bool isH = horizontal >= vertical;
    float pL = isH ? n : e, nL = isH ? s : w;
    float pG = abs(pL - m), nG = abs(nL - m);
    float stepLen = isH ? t.y : t.x, opposite, gradient;
    if (pG < nG) { stepLen = -stepLen; opposite = nL; gradient = nG; } else { opposite = pL; gradient = pG; }
    vec2 uvEdge = uv; vec2 edgeStep;
    if (isH) { uvEdge.y += stepLen * 0.5; edgeStep = vec2(t.x, 0.0); } else { uvEdge.x += stepLen * 0.5; edgeStep = vec2(0.0, t.y); }
    float edgeL = (m + opposite) * 0.5, gt = gradient * 0.25;
    vec2 puv = uvEdge + edgeStep; float pd = $l(puv) - edgeL; bool pEnd = abs(pd) >= gt;
    if (!pEnd) { puv += edgeStep * 1.5; pd = $l(puv) - edgeL; pEnd = abs(pd) >= gt; }
    if (!pEnd) { puv += edgeStep * 2.0; pd = $l(puv) - edgeL; pEnd = abs(pd) >= gt; }
    if (!pEnd) { puv += edgeStep * 2.0; pd = $l(puv) - edgeL; pEnd = abs(pd) >= gt; }
    if (!pEnd) { puv += edgeStep * 2.0; pd = $l(puv) - edgeL; pEnd = abs(pd) >= gt; }
    if (!pEnd) { puv += edgeStep * 4.0; pd = $l(puv) - edgeL; pEnd = abs(pd) >= gt; }
    if (!pEnd) puv += edgeStep * 8.0;
    vec2 nuv = uvEdge - edgeStep; float nd = $l(nuv) - edgeL; bool nEnd = abs(nd) >= gt;
    if (!nEnd) { nuv -= edgeStep * 1.5; nd = $l(nuv) - edgeL; nEnd = abs(nd) >= gt; }
    if (!nEnd) { nuv -= edgeStep * 2.0; nd = $l(nuv) - edgeL; nEnd = abs(nd) >= gt; }
    if (!nEnd) { nuv -= edgeStep * 2.0; nd = $l(nuv) - edgeL; nEnd = abs(nd) >= gt; }
    if (!nEnd) { nuv -= edgeStep * 2.0; nd = $l(nuv) - edgeL; nEnd = abs(nd) >= gt; }
    if (!nEnd) { nuv -= edgeStep * 4.0; nd = $l(nuv) - edgeL; nEnd = abs(nd) >= gt; }
    if (!nEnd) nuv -= edgeStep * 8.0;
    float pDist = isH ? puv.x - uv.x : puv.y - uv.y, nDist = isH ? uv.x - nuv.x : uv.y - nuv.y;
    float shortest; bool deltaSign;
    if (pDist <= nDist) { shortest = pDist; deltaSign = pd >= 0.0; } else { shortest = nDist; deltaSign = nd >= 0.0; }
    float edgeBlend = deltaSign == (m - edgeL >= 0.0) ? 0.0 : 0.5 - shortest / (pDist + nDist);
    float finalBlend = max(pixelBlend, edgeBlend);
    if (isH) uv.y += stepLen * finalBlend; else uv.x += stepLen * finalBlend;
    return bdvInput(uv).rgb;
}";
}
