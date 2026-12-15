using System.Numerics;

namespace BdvEngine;

// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────────────
// [wyrdmark-post] Screen-space sun shafts (docs/native/postfx2.md §7) — the crepuscular rays the froxel fog can't make:
// light from the SKY (cloud gaps, the sun's glow behind a ridge) streaming past silhouettes beyond the fog's range. A
// quarter-resolution mask of the sky pixels near the sun / moon (depth at the far plane × their luminance × a falloff
// around the sun, × the fog's sky transmittance), three radial blurs toward the sun (steps ×10 apart: 90 % → 0.09 % of
// the frame, 10 taps each = the 1000-tap look of GPU Gems 3 ch. 13 for 30 taps), and a colour stage that adds them in the
// fused post pass. Raster passes (they are cheap and run the same on both backends).
// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────────────

/// <summary>
/// [wyrdmark-post] Screen-space sun / moon shafts from the sky (WYRDMARK post 6a). The sun's screen position comes from
/// <c>env.Sun</c> and the camera each frame; the shafts fade out as the sun leaves the view.
/// <code>rp.Post.Add(new SunShaftsEffect { Intensity = 0.8f });   // × env.Sun.Color unless Tint is set</code>
/// </summary>
public sealed class SunShaftsEffect : PostEffect
{
    public SunShaftsEffect() : base("sunshafts") { }
    [Range(0f, 4f)] public float Intensity = 0.8f;
    /// <summary>Colour of the shafts (linear); null = the sun's colour.</summary>
    public Vector3? Tint;
    /// <summary>Largest sky luminance entering the mask (the sun disc can't swamp it; WYRDMARK 6).</summary>
    public float MaxLuminance = 6f;
    /// <summary>Falloff of the mask around the sun (exp(−k·d²), d in frame heights; WYRDMARK 3.2).</summary>
    public float Falloff = 3.2f;
    /// <summary>The sun's screen uv and how much it faces the view (set each frame; read-only for games).</summary>
    public Vector2 SunUv;
    public float SunFade;
    /// <summary>1 shows the blurred shafts alone.</summary>
    [Range(0, 1)] public int Debug;
    /// <summary>[look2] Where on screen (0..1 uv, may lie outside) the rays radiate from; null = the sun's projection. The facing
    /// fade still follows the sun, the off-screen fade this position. (WYRDMARK sets TS's own anchor — WmLook.TsShaftAnchor.)</summary>
    public Vector2? ScreenPosition;
    /// <summary>[look2] How fog dims the mask's sky light: true (default) = the froxel volume's whole transmittance toward the sky;
    /// false = the mist slab only (TS post 6a: exp(−tMist)) — a thick height fog or haze then doesn't eat the rays.</summary>
    public bool ThroughFog = true;

    public override EffectStage Stage => EffectStage.Color;
    public override bool IsProducer => true;
    public override bool ReadsScene => true;
    protected internal override bool NeedsDepth => true;
    protected internal override string Glsl => @"
uniform sampler2D $rays; uniform vec3 $col; uniform float $dbg;
vec3 $apply(vec3 c, vec2 uv) { float r = texture($rays, uv).r; return $dbg > 0.5 ? vec3(r) : c + r * $col; }";

    private const string MaskFrag = @"
uniform sampler2D u_color, u_depth; uniform vec2 uSun; uniform float uAspect, uMax, uFall, uThroughFog;
in vec2 v_uv; out vec4 fragColor;
" + VolumetricFog.ApplyGlsl + @"
uniform vec4 uInv0, uInv1, uInv2, uInv3;   // the inverse view-projection's columns (FullscreenPass takes no mat4)
void main() {
    mat4 uInvVP = mat4(uInv0, uInv1, uInv2, uInv3);
    float d = texture(u_depth, v_uv).r;
    float sky = step(0.9999999, d);
    vec3 c = texture(u_color, v_uv).rgb;
    float l = min(dot(c, vec3(0.2126, 0.7152, 0.0722)), uMax);
    vec2 dv = (v_uv - uSun) * vec2(uAspect, 1.0);
    float m = sky * l * exp(-dot(dv, dv) * uFall);
#ifdef BDV_VOLFOG
    if (m > 0.0 && u_volFogA.x > 0.5) {   // light through the fog: the volume's transmittance toward the sky
        vec4 w = uInvVP * vec4(v_uv * 2.0 - 1.0, 1.0, 1.0);
        vec3 rd = normalize(w.xyz / w.w - u_volFogCam.xyz);
        float fwd = dot(rd, u_volFogFwd.xyz);
        if (uThroughFog > 0.5) {
            if (fwd > 1e-3) { vec4 cl = u_volFogVP * vec4(u_volFogCam.xyz + rd * (u_volFogA.y / fwd), 1.0); m *= bdvVolumeAt(cl.xy / cl.w * 0.5 + 0.5, u_volFogA.y).a; }
        } else if (u_volFogH.x > 0.0 && u_volFogCam.y < u_volFogH.y + 7.0) {   // [look2] the mist slab only (TS mistSeg: × 0.8 up to its top)
            float len = rd.y > 1e-4 ? (u_volFogH.y - u_volFogCam.y) / rd.y : 1e4;
            m *= exp(-u_volFogH.x * 0.8 * clamp(len, 0.0, 1e4));
        }
    }
#endif
    fragColor = vec4(m, 0.0, 0.0, 1.0);
}";
    private const string BlurFrag = @"
uniform sampler2D tSrc; uniform vec2 uSun; uniform float uStep;
in vec2 v_uv; out vec4 fragColor;
void main() {
    vec2 delta = uSun - v_uv; float dist = length(delta);
    vec2 stepv = uStep * delta / max(dist, 1e-4);
    float iters = dist / uStep;
    vec2 uv = v_uv; float s = 0.0, w = 0.0;
    for (int i = 0; i < 10; i++) {
        float on = step(float(i), iters);
        float ww = (1.0 - float(i) * 0.04) * on;
        s += texture(tSrc, uv).r * ww; w += ww;
        uv += stepv;
    }
    fragColor = vec4(s / max(w, 1.0), 0.0, 0.0, 1.0);
}";

    private FullscreenPass? _mask, _blur;
    private RgTexture _scene, _a, _b, _c, _d;
    private RgLambdaPass? _pMask, _p1, _p2, _p3;
    private bool _produced;
    private int _qw, _qh;
    private Vector3 _col;
    private Matrix4x4 _invVP;

    /// <summary>Called by the pipeline before the chain is declared: the sun's position on screen this frame.</summary>
    internal void Frame(Camera cam, WorldEnvironment env, int vw, int vh)
    {
        var view = cam.ViewOverride ?? cam.ViewMatrix;
        var proj = cam.ProjectionOverride ?? cam.ProjectionMatrix(vw, vh);
        Matrix4x4.Invert(view * proj, out _invVP);
        var toward = Vector3.Normalize(-env.Sun.Direction);
        Matrix4x4.Invert(view, out var cw);
        var fwd = Vector3.Normalize(-new Vector3(cw.M31, cw.M32, cw.M33));
        float facing = Vector3.Dot(fwd, toward);
        SunFade = SmoothStep(-0.05f, 0.35f, facing);
        if (SunFade <= 0)
            return;
        if (ScreenPosition is { } sp)
            SunUv = sp;   // [look2]
        else
        {
            var clip = Vector4.Transform(new Vector4(cw.Translation + toward * 1000f, 1f), view * proj);
            if (clip.W <= 0)
            {
                SunFade = 0;
                return;
            }
            SunUv = new Vector2(clip.X / clip.W * 0.5f + 0.5f, clip.Y / clip.W * 0.5f + 0.5f);
        }
        float off = MathF.Max(0, MathF.Max(MathF.Abs(SunUv.X - 0.5f) - 0.9f, MathF.Abs(SunUv.Y - 0.5f) - 0.9f));
        SunFade *= 1 - SmoothStep(0, 0.6f, off);
        _col = (Tint ?? env.Sun.Color) * Intensity * SunFade;
    }
    private static float SmoothStep(float a, float b, float x)
    {
        float t = Math.Clamp((x - a) / (b - a), 0, 1);
        return t * t * (3 - 2 * t);
    }

    protected internal override void Produce(PostContext ctx, RgTexture input)
    {
        _produced = Weight > 0 && Intensity > 0 && SunFade > 0.001f;
        if (!_produced)
            return;
        _scene = input;
        _qw = Math.Max(1, ctx.Width / 4);
        _qh = Math.Max(1, ctx.Height / 4);
        _mask ??= new FullscreenPass("sunshafts.mask", MaskFrag);
        _blur ??= new FullscreenPass("sunshafts.blur", BlurFrag);
        var desc = new RgTextureDesc(_qw, _qh, RgFormat.Rgba16f);
        var g = ctx.RenderGraph;
        g.Add(_pMask ??= new RgLambdaPass("sunshafts.mask")
        {
            OnSetup = b => { b.Read(_scene); _a = b.Create("sunshafts.a", new RgTextureDesc(_qw, _qh, RgFormat.Rgba16f)); },
            OnExecute = c =>
            {
                _mask!.SetTexture("u_color", c, _scene).SetTexture("u_depth", SceneTextures.Depth);
                _mask.Set("uSun", SunUv).Set("uAspect", _qw / (float)_qh).Set("uMax", MaxLuminance).Set("uFall", Falloff).Set("uThroughFog", ThroughFog ? 1f : 0f);
                _mask.Set("uInv0", new Vector4(_invVP.M11, _invVP.M12, _invVP.M13, _invVP.M14)).Set("uInv1", new Vector4(_invVP.M21, _invVP.M22, _invVP.M23, _invVP.M24))
                     .Set("uInv2", new Vector4(_invVP.M31, _invVP.M32, _invVP.M33, _invVP.M34)).Set("uInv3", new Vector4(_invVP.M41, _invVP.M42, _invVP.M43, _invVP.M44));
                _mask.Shader.Use();
                VolumetricFog.Apply(_mask.Shader);   // the fog volume's frame state (unit 30)
                c.Draw(_mask, _a);
            },
        });
        g.Add(_p1 ??= Blur("sunshafts.blur1", () => _a, t => _b = t, 0.09f));
        g.Add(_p2 ??= Blur("sunshafts.blur2", () => _b, t => _c = t, 0.009f));
        g.Add(_p3 ??= Blur("sunshafts.blur3", () => _c, t => _d = t, 0.0009f));
    }

    private RgLambdaPass Blur(string name, Func<RgTexture> src, Action<RgTexture> dst, float step) => new(name)
    {
        OnSetup = b => { b.Read(src()); dst(b.Create(name, new RgTextureDesc(_qw, _qh, RgFormat.Rgba16f))); },
        OnExecute = c =>
        {
            var target = name.EndsWith('1') ? _b : name.EndsWith('2') ? _c : _d;
            _blur!.SetTexture("tSrc", c, src()).Set("uSun", SunUv).Set("uStep", step);
            c.Draw(_blur, target);
        },
    };

    protected internal override void DeclareReads(RgBuilder b)
    {
        if (_produced)
            b.Read(_d);
    }
    protected internal override void Bind(EffectBinder b)
    {
        if (_produced)
            b.Texture("rays", _d);
        else
            b.Texture("rays", FramePipeline.BlackTexture);
        b.Set("col", _produced ? _col : Vector3.Zero);
        b.Set("dbg", (float)Debug);
    }
}
