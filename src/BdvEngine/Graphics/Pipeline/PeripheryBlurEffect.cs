using System.Numerics;

namespace BdvEngine;

/// <summary>
/// [malleus-dreadlook] The edges of the frame out of focus: a soft copy of the scene — the bloom's own Gaussian pyramid run with no
/// threshold (compute on WebGPU: a row and a column dispatch per level from workgroup memory; fragment passes on GL) from
/// <see cref="Resolution"/> of the frame — blended over the picture by a radial mask. A Color stage that reads the scene, so it
/// fuses into its pass with no break; one extra texture read a pixel (two with <see cref="Wide"/>), instead of a many-tap gather
/// over most of the screen. At <see cref="PostEffect.Weight"/> 0 or <see cref="Amount"/> 0 nothing runs (no passes, the
/// composite skipped). Uses: tunnel vision (fear, exhaustion), a cheap peripheral depth-of-field, a frosted frame.
/// <code>
/// var blur = chain.InsertAfter(gather, new PeripheryBlurEffect());
/// blur.Amount = 0.6f; blur.Inner = 0.3f; blur.Width = 0.4f;   // each frame
/// </code>
/// The mask: r = 0.85 · |(uv − ½) · (1 + Stretch · (aspect − 1), 1)| (Stretch 1 = round on the screen, 0 = the screen's own oval),
/// blur = Amount · smoothstep(Inner, Inner + Width, r).
/// </summary>
public sealed class PeripheryBlurEffect : PostEffect
{
    public PeripheryBlurEffect() : base("periphery-blur")
    {
        // the bloom's pyramid with no threshold: everything brighter than black goes in (NaN guard and a soft luminance cap kept)
        _src = new BloomEffect { Threshold = 0, SmoothWidth = 1e-4f, MaxLuminance = 8, NanGuard = true, AntiFlicker = true };
    }
    /// <summary>How much of the soft copy replaces the picture at the edge (0 = none: nothing runs).</summary>
    [Range(0f, 1f)] public float Amount;
    /// <summary>Where the blur begins and how far it takes to reach full (in the mask's units, see the class notes).</summary>
    [Range(0f, 1.5f)] public float Inner = 0.4f;
    [Range(0.01f, 1.5f)] public float Width = 0.4f;
    /// <summary>How round the mask is on a wide screen (1 round, 0 the screen's own oval).</summary>
    [Range(0f, 1f)] public float Stretch = 1;
    /// <summary>0 = the first level only (σ ≈ 2 texels of <see cref="Resolution"/>), 1 = the second (twice as wide); between = blend.</summary>
    [Range(0f, 1f)] public float Wide;
    /// <summary>The first level's size relative to the frame (0.25 = a quarter: σ ≈ 8 frame pixels).</summary>
    [Range(0.125f, 1f)] public float Resolution = 0.25f;

    private readonly BloomEffect _src;
    private BloomPasses? _passes;
    private readonly RgTexture[] _mips = new RgTexture[BloomEffect.Levels];
    private bool _produced;

    public override EffectStage Stage => EffectStage.Color;
    public override bool IsProducer => true;
    public override bool ReadsScene => true;
    protected internal override string Glsl => @"
uniform sampler2D $b0, $b1;
uniform vec4 $mask;   // amount, inner, width, stretch
uniform float $wide;
vec3 $apply(vec3 c, vec2 uv) {
    vec2 d = uv - 0.5; float r = length(d * vec2(1.0 + $mask.w * (u_aspect - 1.0), 1.0)) * 0.85;
    float m = $mask.x * smoothstep($mask.y, $mask.y + $mask.z, r);
    if (m < 0.003) return c;
    vec3 b = texture($b0, uv).rgb;
    if ($wide > 0.003) b = mix(b, texture($b1, uv).rgb, $wide);
    return mix(c, b, min(1.0, m));
}";

    protected internal override void Produce(PostContext ctx, RgTexture input)
    {
        _produced = Weight > 0f && Amount > 0.003f;
        if (!_produced)
            return;
        _src.Resolution = Resolution;
        (_passes ??= new BloomPasses(_src, "periphery-blur") { Count = 2 }).Declare(ctx, input, _mips);   // (two levels: the composite reads only those)
    }
    protected internal override void DeclareReads(RgBuilder b)
    {
        if (_produced)
        {
            b.Read(_mips[0]);
            b.Read(_mips[1]);
        }
    }
    protected internal override void Bind(EffectBinder b)
    {
        if (_produced)
        {
            b.Texture("b0", _mips[0]);
            b.Texture("b1", _mips[1]);
        }
        else
        {
            b.Texture("b0", FramePipeline.BlackTexture);
            b.Texture("b1", FramePipeline.BlackTexture);
        }
        b.Set("mask", new Vector4(_produced ? Amount : 0f, Inner, MathF.Max(0.01f, Width), Stretch));
        b.Set("wide", Wide);
    }
}
