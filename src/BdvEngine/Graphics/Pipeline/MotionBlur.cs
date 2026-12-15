using System.Numerics;

namespace BdvEngine;

/// <summary>
/// [wyrdmark-post] Camera motion blur (WYRDMARK's optional <c>motionBlur</c> setting, post 6 compose): every pixel is smeared
/// along its own screen motion from the camera's movement — the previous frame's view-projection of the point the depth
/// buffer holds — background only (it fades in between <see cref="NearStart"/> and <see cref="NearEnd"/> metres, so the
/// player and what they hold stay crisp), at most <see cref="MaxLength"/> of the frame. One Gather stage: it fuses with the
/// colour work after it (one texture read per tap, 7 taps).
/// <code>rp.Post.Insert(0, new MotionBlurEffect { Amount = 0.6f });</code>
/// </summary>
public sealed class MotionBlurEffect : PostEffect
{
    public MotionBlurEffect() : base("motionblur") { }
    /// <summary>Fraction of the frame-to-frame motion smeared (WYRDMARK 0.6).</summary>
    [Range(0f, 2f)] public float Amount = 0.6f;
    /// <summary>Longest smear (fraction of the frame; WYRDMARK 0.035).</summary>
    [Range(0f, 0.2f)] public float MaxLength = 0.035f;
    /// <summary>Distance range over which the blur fades in (m).</summary>
    public float NearStart = 5f, NearEnd = 14f;

    public override EffectStage Stage => EffectStage.Gather;
    protected internal override bool NeedsDepth => true;
    protected internal override string Glsl => @"
uniform mat4 $invVP, $prevVP; uniform vec4 $p;   // amount, max length, near start, near end
vec3 $gather(vec2 uv) {
    vec3 col = bdvInput(uv).rgb;
    if ($p.x <= 0.0) return col;
    float d = bdvDepth(uv);
    float z = d >= 0.9999999 ? 1e5 : bdvViewDistance(d);
    vec4 wp = $invVP * vec4(uv * 2.0 - 1.0, min(d, 0.9999999) * 2.0 - 1.0, 1.0); wp /= wp.w;
    vec4 pc = $prevVP * vec4(wp.xyz, 1.0);
    if (pc.w <= 0.0) return col;
    vec2 v = (uv - (pc.xy / pc.w * 0.5 + 0.5)) * $p.x * smoothstep($p.z, $p.w, z);
    float L = length(v);
    if (L < 0.0008) return col;
    if (L > $p.y) v *= $p.y / L;
    for (int i = 1; i <= 6; i++) col += bdvInput(uv - v * (float(i) / 6.0 - 0.5)).rgb;
    return col / 7.0;
}";

    private Matrix4x4 _vp, _prev;
    private bool _have;
    /// <summary>Called by the pipeline each frame with the (unjittered) camera.</summary>
    internal void Frame(Camera cam, int vw, int vh)
    {
        var vp = (cam.ViewOverride ?? cam.ViewMatrix) * (cam.ProjectionOverride ?? cam.ProjectionMatrix(vw, vh));
        _prev = _have ? _vp : vp;
        _vp = vp;
        _have = true;
    }
    /// <summary>Forget the previous camera (a cut / teleport: no smear across it).</summary>
    public void Reset() => _have = false;

    protected internal override void Bind(EffectBinder b)
    {
        Matrix4x4.Invert(_vp, out var inv);
        b.Set("invVP", inv);
        b.Set("prevVP", _prev);
        b.Set("p", new Vector4(Amount, MaxLength, NearStart, MathF.Max(NearStart + 0.01f, NearEnd)));
    }
}
