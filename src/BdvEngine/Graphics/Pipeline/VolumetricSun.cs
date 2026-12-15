using System.Numerics;

namespace BdvEngine;

// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────────────
// [look2] Sun shafts by ray march (docs/native/postfx2.md §1b). WYRDMARK's (TS post VOL_FS / FOG_FS) light through the
// canopy: per pixel of a reduced-resolution target (TS high ¼) a ray from the eye to the surface (≤ 140 m) marches N
// quadratic steps, jittered by interleaved-gradient noise, summing the cascades' sun visibility × (air + fog ×
// SunScatter) × the fog's transmittance so far. The fused post pass upsamples it with TS's depth-aware bilinear and adds
// sun colour × the integral × phase(view·sun) (the phase per march texel). With it the froxel volume drops its own sun term (and its shadow taps), so
// the light is counted once. The froxel grid (8 px tiles, temporal) smeared thin beams; the march keeps them.
// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────────────

/// <summary>
/// [look2] The volumetric fog's sun light marched per pixel (needs <see cref="VolumetricFogSettings.SunMarch"/> and compute).
/// <code>
/// rp.VolumetricFog.SunMarch = true;            // steps 20, ¼ res, 140 m (TS high)
/// rp.Post.Add(new VolumetricSunEffect());       // runs the march and adds the light
/// </code>
/// </summary>
public sealed class VolumetricSunEffect : PostEffect
{
    public VolumetricSunEffect() : base("volfog.sun") { }
    /// <summary>1 = the marched light alone (debug).</summary>
    [Range(0, 1)] public int Debug;

    public override EffectStage Stage => EffectStage.Color;
    public override bool IsProducer => true;
    public override bool ReadsScene => true;
    protected internal override bool NeedsDepth => true;
    internal override bool WantsOpaqueGrab => true;   // the march reads the opaque depth grab

    /// <summary>An enabled sun-march effect in this chain (the froxels then leave the sun to it).</summary>
    internal static bool InChain(PostChain post)
    {
        foreach (var e in post.Effects)
        if (e is VolumetricSunEffect v && v.Enabled && v.Weight > 0)
            return true;
        return false;
    }

    protected internal override string Glsl => @"
uniform sampler2D $sun; uniform vec4 $size; uniform vec3 $col; uniform vec4 $pf;
vec3 $apply(vec3 c, vec2 uv) {
    if ($pf.z < 0.5) return c;
    float d = bdvDepth(uv);
    float z = d >= 0.9999999 ? 1e4 : min(bdvViewDistance(d), 1e4);
    // TS volUp: bilinear over the 4 nearest march texels, each weighted by how close its depth is to this pixel's
    vec2 hp = uv * $size.xy - 0.5; vec2 b = floor(hp); vec2 f = hp - b;
    vec2 t00 = texture($sun, (b + vec2(0.5, 0.5)) / $size.xy).rg, t10 = texture($sun, (b + vec2(1.5, 0.5)) / $size.xy).rg;
    vec2 t01 = texture($sun, (b + vec2(0.5, 1.5)) / $size.xy).rg, t11 = texture($sun, (b + vec2(1.5, 1.5)) / $size.xy).rg;
    vec4 sv = vec4(t00.x, t10.x, t01.x, t11.x), zv = vec4(t00.y, t10.y, t01.y, t11.y);
    vec4 dz = abs(zv - z);
    vec4 wt = vec4((1.0 - f.x) * (1.0 - f.y), f.x * (1.0 - f.y), (1.0 - f.x) * f.y, f.x * f.y) * exp(-dz / (0.05 * min(z, 4000.0) + 0.25));
    float ws = dot(wt, vec4(1.0)), s;
    if (ws < 1e-4) { float m = min(min(dz.x, dz.y), min(dz.z, dz.w)); s = m == dz.x ? sv.x : m == dz.y ? sv.y : m == dz.z ? sv.z : sv.w; }
    else s = dot(wt, sv) / ws;
    vec3 add = $col * max(s, 0.0);   // (the march stored integral × phase)
    return $pf.w > 0.5 ? add : c + add;
}";

    private bool _ran;
    private RgLambdaPass? _pass;
    /// <summary>[wyrdmark-perf-render] In-process A/B: true = march even with no sun. Counter: marches skipped for a dark sun.</summary>
    public static bool SunDarkAB;
    public static long SkippedDark;
    private int _fw, _fh;
    private long _serial = -1;

    protected internal override void Produce(PostContext ctx, RgTexture input)
    {
        _ran = false;
        if (Weight <= 0 || FroxelFog.Current is not { MarchOn: true })
            return;
        _fw = ctx.Width;
        _fh = ctx.Height;
        ctx.RenderGraph.Add(_pass ??= new RgLambdaPass("volfog.sun", RgPassKind.Compute)
        {
            OnSetup = b => b.SideEffect(),
            OnExecute = _ =>
            {
                var ff = FroxelFog.Current;
                // [wyrdmark-perf-render] no sun (a dungeon pocket, night: colour 0) adds sun × integral = 0: the march is skipped and the
                // apply returns the pixel as it is — the same image (the debug view keeps the march)
                bool dark = ff != null && Debug == 0 && !SunDarkAB && ff.MarchSunCol.X <= 0f && ff.MarchSunCol.Y <= 0f && ff.MarchSunCol.Z <= 0f;
                if (dark)
                    SkippedDark++;
                _ran = ff != null && !dark && ff.RunSerial != _serial && ff.March(_fw, _fh);   // the fog ran this frame (else: stale cascades)
                if (ff != null)
                    _serial = ff.RunSerial;
            },
        });
    }

    protected internal override void Bind(EffectBinder b)
    {
        var ff = FroxelFog.Current;
        bool on = _ran && ff?.MarchTexture != null;
        b.Texture("sun", on ? ff!.MarchTexture : FramePipeline.BlackTexture);
        b.Set("size", on ? new Vector4(ff!.MarchSize, 0, 0) : Vector4.One);
        b.Set("col", on ? new Vector3(ff!.MarchSunCol.X, ff.MarchSunCol.Y, ff.MarchSunCol.Z) : Vector3.Zero);
        b.Set("pf", new Vector4(0, 0, on ? 1 : 0, Debug));
    }
}
