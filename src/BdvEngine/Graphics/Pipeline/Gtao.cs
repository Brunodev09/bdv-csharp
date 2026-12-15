using System.Numerics;
using System.Runtime.InteropServices;
using BdvEngine.Rhi;
using Silk.NET.OpenGL;

namespace BdvEngine;

// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────────────
// [wyrdmark-post] Ground-truth ambient occlusion (Jimenez et al. 2016) — docs/native/postfx2.md §2. Runs INSIDE the world
// pass, between its opaque and transparent lanes (EffectPhase.AfterOpaque): the opaque depth (the pipeline's opaque grab)
// → half-resolution view depth → GTAO (per pixel: 2 slice directions rotated by interleaved-gradient noise and the frame,
// a horizon search of N steps each way within Radius metres, the cosine-weighted visible arc against the depth-derived
// normal) → a 5×5 depth-aware denoise → applied to the opaque colour with a depth-aware (bilateral) upsample, BEFORE water,
// glass and particles draw: they are never darkened by the AO of what lies behind them. Emissive pixels are left alone,
// and with the volumetric fog on the occlusion darkens the surface and not the fog in front of it (c·ao + S·(1 − ao)).
// WebGPU: three compute dispatches; OpenGL 4.1: the same GLSL in half-resolution fragment passes.
// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────────────

/// <summary>When a post effect runs: in the post chain (default), or inside the world pass right after its opaque lanes.</summary>
public enum EffectPhase
{
    Post, AfterOpaque
}

/// <summary>[look2] <see cref="GtaoEffect.Method"/>: ground-truth AO (horizon search) or WYRDMARK's SAO (TS post AO_FS).</summary>
public enum AoMethod
{
    Gtao, Sao
}

/// <summary>
/// [wyrdmark-post] Ground-truth ambient occlusion (GTAO), half resolution, applied before the transparent lane
/// (<see cref="BeforeTransparents"/>, default) or in the fused post pass without splitting the world pass.
/// <code>
/// rp.Post.Add(new GtaoEffect { Radius = 1.1f, Strength = 0.8f, Steps = 8 });   // WYRDMARK's per-biome LOOKS.ao → Strength
/// </code>
/// </summary>
public sealed class GtaoEffect : PostEffect
{
    public GtaoEffect() : base("gtao") { }
    /// <summary>World radius of the occlusion search (m).</summary>
    [Range(0.1f, 8f)] public float Radius = 1.1f;
    /// <summary>0 = no darkening, 1 = full GTAO (WYRDMARK LOOKS.ao 0.8 – 0.95).</summary>
    [Range(0f, 1.5f)] public float Strength = 0.8f;
    /// <summary>Power on the result (contrast of the occlusion).</summary>
    [Range(0.5f, 3f)] public float Power = 1.2f;
    /// <summary>Horizon steps per side (6 = low, 8 = medium, 12 = high) and slice directions (2 / 3).</summary>
    [Range(2, 24)] public int Steps = 8;
    [Range(1, 4)] public int Slices = 2;
    /// <summary>Largest search radius on screen (pixels of the half-resolution buffer).</summary>
    public float MaxPixels = 90f;
    /// <summary>View distance where the occlusion fades out (start, end; m).</summary>
    public float FadeStart = 90f, FadeEnd = 170f;
    /// <summary>Luminance above which a pixel counts as emissive and is left alone (start, full).</summary>
    public float EmissiveStart = 1.3f, EmissiveEnd = 4f;
    /// <summary>Rotate the slice directions every frame (with TAA, which accumulates them; off: a stable pattern).</summary>
    public bool TemporalNoise;
    /// <summary>[look2] The occlusion estimator: <see cref="AoMethod.Gtao"/> (horizon search, default) or <see cref="AoMethod.Sao"/>
    /// — WYRDMARK's (TS post AO_FS) scalable AO: <see cref="SaoSamples"/> golden-spiral samples within <see cref="Radius"/>
    /// weighted (r² − d²)³, the normal from depth, × <see cref="SaoIntensity"/>, faded out 90 – 170 m. Same denoise and composite.</summary>
    public AoMethod Method = AoMethod.Gtao;
    [Range(4, 32)] public int SaoSamples = 12;
    [Range(0f, 4f)] public float SaoIntensity = 1f;
    /// <summary>0 off · 1 shows the occlusion instead of the shaded colour · 2 (post mode) shows the overlay mask: the pixels a
    /// viewmodel drew (no occlusion there) magenta, the rest dimmed.</summary>
    [Range(0, 2)] public int Debug;
    /// <summary>Last frame's GPU ms of the occlusion (with <see cref="GpuTiming"/>) and whether compute ran.</summary>
    public bool GpuTiming;
    public double GpuMs;
    public bool UsedCompute;

    /// <summary>true (default, WYRDMARK's order): the occlusion is applied inside the world pass before the transparent lane —
    /// exact for water, glass and particles, but it splits the (multisampled) world pass: the targets are stored and reloaded
    /// once more (≈ 1–3 ms on a tile GPU at 1600×900 with 4× MSAA). false: computed from the frame's depth after the world
    /// pass and applied in the fused post pass (no split; transparent surfaces that write depth get their own occlusion,
    /// particles that don't are darkened like the surface behind them).</summary>
    public bool BeforeTransparents = true;

    public override EffectPhase Phase => BeforeTransparents ? EffectPhase.AfterOpaque : EffectPhase.Post;
    public override EffectStage Stage => EffectStage.Color;
    public override bool IsProducer => !BeforeTransparents;
    public override bool ReadsScene => true;
    protected internal override bool NeedsDepth => !BeforeTransparents;
    protected internal override int Variant => BeforeTransparents ? 0 : 1;
    protected internal override string Glsl => BeforeTransparents ? "vec3 $apply(vec3 c, vec2 uv) { return c; }" : PostApply;

    // the post-chain composite (BeforeTransparents = false): the same bilateral upsample, emissive guard (on the pixel's own
    // colour), distance fade and fog-aware blend as the in-pass composite
    private const string PostApply = @"
uniform sampler2D $ao; uniform vec4 $size; uniform vec4 $p; uniform vec4 $e; uniform mat4 $invVP;
" + VolumetricFog.ApplyGlsl + @"
vec3 $apply(vec3 c, vec2 uv) {
    float d = bdvDepth(uv);
    // [overlay] where a viewmodel drew after the world (a held staff, candle, scroll), the depth here is the world BEHIND it:
    // its occlusion (the shading under a bench, a wall's foot) must not print onto the item
    float ov = bdvOverlay(uv);
    if ($p.w > 1.5) return ov > 0.5 ? vec3(1.0, 0.0, 1.0) : c * 0.15;
    if (d >= 0.99999 || ov > 0.5) return c;
    float z = bdvViewDistance(d);
    vec2 hp = uv * $size.xy - 0.5; vec2 b = floor(hp); vec2 f = hp - b;
    vec2 t00 = texture($ao, (b + vec2(0.5, 0.5)) / $size.xy).rg, t10 = texture($ao, (b + vec2(1.5, 0.5)) / $size.xy).rg;
    vec2 t01 = texture($ao, (b + vec2(0.5, 1.5)) / $size.xy).rg, t11 = texture($ao, (b + vec2(1.5, 1.5)) / $size.xy).rg;
    float k = 1.0 / (z * 0.04 + 0.05);
    vec4 w = vec4((1.0 - f.x) * (1.0 - f.y), f.x * (1.0 - f.y), (1.0 - f.x) * f.y, f.x * f.y) * exp(-abs(vec4(t00.y, t10.y, t01.y, t11.y) - z) * k) + 1e-5;
    float ao = dot(w, vec4(t00.x, t10.x, t01.x, t11.x)) / dot(w, vec4(1.0));
    float bright = 1.0 - smoothstep($e.x, $e.y, bdvLuma(c));
    ao = clamp(mix(1.0, ao, clamp($p.x, 0.0, 1.5) * bright * (1.0 - smoothstep($p.y, $p.z, z))), 0.0, 1.0);
    if ($p.w > 0.5) return vec3(ao);
    vec4 wp = $invVP * vec4(uv * 2.0 - 1.0, d * 2.0 - 1.0, 1.0);
    vec3 S = bdvVolumetricFogST(wp.xyz / wp.w).rgb;
    return c * ao + S * (1.0 - ao);
}";

    // ── post mode: the occlusion passes as a graph pass from the frame's depth grab ──
    private RgLambdaPass? _postPass;
    private Camera? _cam; private int _vw, _vh, _fw, _fh;
    private P _postP;
    private Matrix4x4 _postInv;
    /// <summary>Called by the pipeline each frame (post mode needs the camera).</summary>
    internal void Frame(Camera cam, int vw, int vh)
    {
        _cam = cam;
        _vw = vw;
        _vh = vh;
    }

    protected internal override void Produce(PostContext ctx, RgTexture input)
    {
        if (BeforeTransparents || _cam == null || Weight <= 0)
            return;
        _fw = ctx.Width;
        _fh = ctx.Height;
        ctx.RenderGraph.Add(_postPass ??= new RgLambdaPass("gtao", RgPassKind.Compute) { OnSetup = b => b.SideEffect(), OnExecute = _ => RunPost() });
        _postPass.Kind = ctx.Compute ? RgPassKind.Compute : RgPassKind.Raster;
    }

    private void RunPost()
    {
        _frame++;
        int hw = Math.Max(1, (_fw + 1) / 2), hh = Math.Max(1, (_fh + 1) / 2);
        bool compute = ComputeProgram.Supported;
        if (hw != _hw || hh != _hh || (compute && _aoA == null) || (!compute && _rtA == null))
            Allocate(hw, hh, compute);
        _postP = Params(_cam!, _vw, _vh, hw, hh, _fw, _fh);
        var view = _cam!.ViewOverride ?? _cam.ViewMatrix;
        var proj = _cam.ProjectionOverride ?? _cam.ProjectionMatrix(_vw, _vh);
        Matrix4x4.Invert(view * proj, out _postInv);
        bool timed = GpuTiming && Gfx.IsRhi;
        if (timed)
            (_timer ??= new GpuTimer(30)).Begin();
        bool ok = compute && RunCompute(_postP);
        if (!ok)
            RunFragment(_postP);
        UsedCompute = ok;
        if (timed)
        {
            _timer!.End();
            GpuMs = _timer.Ms;
        }
    }

    protected internal override void Bind(EffectBinder b)
    {
        if (BeforeTransparents)
            return;
        bool have = _aoB != null || _rtB != null;
        b.Texture("ao", have ? (_aoB ?? _rtB!.Texture) : FramePipeline.BlackTexture);
        b.Set("size", new Vector4(_hw, _hh, 0, 0));
        b.Set("p", new Vector4(have ? Strength : 0f, FadeStart, MathF.Max(FadeStart + 1, FadeEnd), Debug));
        b.Set("e", new Vector4(EmissiveStart, MathF.Max(EmissiveStart + 0.01f, EmissiveEnd), 0, 0));
        b.Set("invVP", _postInv);
        VolumetricFog.Apply(b.Program.Shader);
    }

    private Texture? _depthH, _aoA, _aoB;
    private int _hw, _hh;
    private ComputeProgram? _prep, _ao, _blur;
    private readonly ComputeUniforms<P> _ubo = new("gtao.params");
    private readonly BindGroupEntry[] _e = new BindGroupEntry[5];
    private FullscreenShader? _apply, _fPrep, _fAo, _fBlur;
    private RenderTexture? _rtDepth, _rtA, _rtB;
    private int _frame;
    private GpuTimer? _timer;

    [StructLayout(LayoutKind.Sequential)]
    private struct P
    {
        public Vector4 Size;       // half w, half h, full w, full h
        public Vector4 Proj;       // 1/P00, 1/P11, depth proj terms packed below
        public Vector4 DepthProj;  // M33, M43, M34, M44
        public Vector4 Ao;         // radius, steps, slices, max px
        public Vector4 Misc;       // frame rotation, power, proj scale (px per unit at z = 1, half res), -
    }

    // the occlusion maths, shared by the compute and fragment paths: AO_DEPTH(ivec2) → half-res linear depth
    private const string Core = @"
vec3 aoViewPos(vec2 uv, float z) { return vec3((uv * 2.0 - 1.0) * gProj.xy * z, -z); }
float aoIGN(vec2 p) { return fract(52.9829189 * fract(dot(p, vec2(0.06711056, 0.00583715)))); }
float aoFastAcos(float x) { float a = abs(x); float r = (-0.156583 * a + 1.570796) * sqrt(1.0 - a); return x >= 0.0 ? r : 3.141593 - r; }
// GTAO at half-res pixel ip: (ao, view depth)
vec2 aoCompute(ivec2 ip) {
    vec2 hs = gSize.xy;
    float z = AO_DEPTH(ip);
    if (z <= 0.0 || z > 1e4) return vec2(1.0, 1e5);
    vec2 uv = (vec2(ip) + 0.5) / hs;
    vec3 P = aoViewPos(uv, z);
    ivec2 mx = ivec2(hs) - 1;
    vec3 Pr = aoViewPos(uv + vec2(1.0 / hs.x, 0.0), AO_DEPTH(min(ip + ivec2(1, 0), mx)));
    vec3 Pl = aoViewPos(uv - vec2(1.0 / hs.x, 0.0), AO_DEPTH(max(ip - ivec2(1, 0), ivec2(0))));
    vec3 Pu = aoViewPos(uv + vec2(0.0, 1.0 / hs.y), AO_DEPTH(min(ip + ivec2(0, 1), mx)));
    vec3 Pd = aoViewPos(uv - vec2(0.0, 1.0 / hs.y), AO_DEPTH(max(ip - ivec2(0, 1), ivec2(0))));
    vec3 dx = abs(Pr.z - P.z) < abs(P.z - Pl.z) ? Pr - P : P - Pl;
    vec3 dy = abs(Pu.z - P.z) < abs(P.z - Pd.z) ? Pu - P : P - Pd;
    vec3 N = normalize(cross(dx, dy));
    if (dot(N, P) > 0.0) N = -N;
    vec3 V = normalize(-P);
    float R = gAo.x;
    float rPx = min(R * gMisc.z / z, gAo.w);
    if (rPx < 1.0) return vec2(1.0, z);
    int steps = int(gAo.y), slices = int(gAo.z);
    float noise = aoIGN(vec2(ip)), jit = fract(noise * 7.13 + 0.37);
    float vis = 0.0;
    for (int s = 0; s < 4; s++) {
        if (s >= slices) break;
        float phi = (float(s) + noise) / float(slices) * 3.141593 + gMisc.x;
        vec2 d = vec2(cos(phi), sin(phi));
        vec3 dirV = vec3(d, 0.0);
        vec3 ortho = dirV - V * dot(dirV, V);
        vec3 axis = cross(dirV, V);
        vec3 Np = N - axis * dot(N, axis);
        float nl = length(Np);
        float cn = clamp(dot(Np, V) / max(nl, 1e-4), -1.0, 1.0);
        float n = sign(dot(Np, ortho)) * aoFastAcos(cn);
        float h0 = -1.0, h1 = -1.0;
        for (int k = 0; k < 24; k++) {
            if (k >= steps) break;
            float t = (float(k) + jit) / float(steps);
            t = t * t;
            vec2 off = d * max(t * rPx, 1.0 + float(k));
            for (int side = 0; side < 2; side++) {
                vec2 q = vec2(ip) + 0.5 + (side == 0 ? off : -off);
                if (q.x < 0.0 || q.y < 0.0 || q.x >= hs.x || q.y >= hs.y) continue;
                float zs = AO_DEPTH(ivec2(q));
                vec3 S = aoViewPos(q / hs, zs) - P;
                float l2 = dot(S, S);
                float ch = dot(S, V) * inversesqrt(max(l2, 1e-8));
                float fall = clamp(1.0 - l2 / (R * R), 0.0, 1.0);
                ch = mix(-1.0, ch, fall);
                if (side == 0) h0 = max(h0, ch); else h1 = max(h1, ch);
            }
        }
        float a0 = n + max(-aoFastAcos(h1) - n, -1.570796);
        float a1 = n + min(aoFastAcos(h0) - n, 1.570796);
        float sn = sin(n);
        vis += nl * 0.25 * ((-cos(2.0 * a0 - n) + cn + 2.0 * a0 * sn) + (-cos(2.0 * a1 - n) + cn + 2.0 * a1 * sn));
    }
    float ao = clamp(vis / float(slices), 0.0, 1.0);
    return vec2(pow(ao, gMisc.y), z);
}
// [look2] WYRDMARK's SAO (TS post AO_FS) at half-res pixel ip: (ao, view depth); gMisc.w = intensity, gAo.y = samples
vec2 aoComputeSao(ivec2 ip) {
    vec2 hs = gSize.xy;
    float z = AO_DEPTH(ip);
    if (z <= 0.0 || z > 1e4) return vec2(1.0, 1e5);
    vec2 uv = (vec2(ip) + 0.5) / hs;
    vec3 P = aoViewPos(uv, z);
    ivec2 mx = ivec2(hs) - 1;
    vec3 Pr = aoViewPos(uv + vec2(1.0 / hs.x, 0.0), AO_DEPTH(min(ip + ivec2(1, 0), mx)));
    vec3 Pl = aoViewPos(uv - vec2(1.0 / hs.x, 0.0), AO_DEPTH(max(ip - ivec2(1, 0), ivec2(0))));
    vec3 Pu = aoViewPos(uv + vec2(0.0, 1.0 / hs.y), AO_DEPTH(min(ip + ivec2(0, 1), mx)));
    vec3 Pd = aoViewPos(uv - vec2(0.0, 1.0 / hs.y), AO_DEPTH(max(ip - ivec2(0, 1), ivec2(0))));
    vec3 dx = abs(Pr.z - P.z) < abs(P.z - Pl.z) ? Pr - P : P - Pl;
    vec3 dy = abs(Pu.z - P.z) < abs(P.z - Pd.z) ? Pu - P : P - Pd;
    vec3 N = normalize(cross(dx, dy));
    if (dot(N, P) > 0.0) N = -N;
    float R = gAo.x;
    float rPx = min(R * gMisc.z * 2.0 / z, 90.0);   // full-res pixels (TS: uRadius · uProjScale / z, ≤ 90)
    if (rPx <= 1.5 || z >= 170.0) return vec2(1.0, z);
    float rot = aoIGN(vec2(ip)) * 6.2831853;
    float r2 = R * R, sum = 0.0;
    int n = int(gAo.y);
    for (int i = 0; i < 32; i++) {
        if (i >= n) break;
        float a = (float(i) + 0.5) / float(n);
        float ang = a * 7.0 * 6.2831853 / 3.0 + rot;   // 7 turns per 3… golden-ish spiral
        vec2 q = clamp(vec2(ip) + 0.5 + vec2(cos(ang), sin(ang)) * (rPx * a * 0.5), vec2(0.5), hs - 0.5);
        vec3 v = aoViewPos(q / hs, AO_DEPTH(ivec2(q))) - P;
        float vv = dot(v, v), vn = dot(v, N);
        float f = max(r2 - vv, 0.0);
        sum += f * f * f * max((vn - 0.012 - 0.0015 * z) / (0.01 + vv), 0.0);
    }
    float ao = max(0.0, 1.0 - sum * gMisc.w * 5.0 / (r2 * r2 * r2 * float(n)));
    return vec2(mix(ao, 1.0, smoothstep(90.0, 170.0, z)), z);
}
// 5×5 depth-aware denoise
vec2 aoBlur(ivec2 ip) {
    vec2 c0 = AO_RAW(ip);
    if (c0.y > 1e4) return c0;
    float s = 0.0, w = 0.0;
    ivec2 mx = ivec2(gSize.xy) - 1;
    for (int y = -2; y <= 2; y++) for (int x = -2; x <= 2; x++) {
        vec2 t = AO_RAW(clamp(ip + ivec2(x, y), ivec2(0), mx));
        float ww = exp(-0.18 * float(x * x + y * y)) * max(0.0, 1.0 - abs(t.y - c0.y) / (c0.y * 0.05 + 0.08));
        s += t.x * ww; w += ww;
    }
    return vec2(s / max(w, 1e-4), c0.y);
}
float aoLinearDepth(float d) {
    float n = d * 2.0 - 1.0;
    return -(gDepthProj.y - n * gDepthProj.w) / (n * gDepthProj.z - gDepthProj.x);
}
";

    private static string Block(bool compute) => compute
        ? "layout(std140, set = 0, binding = 4) uniform AoP { vec4 gSize; vec4 gProj; vec4 gDepthProj; vec4 gAo; vec4 gMisc; };\n"
        : "uniform vec4 gSize; uniform vec4 gProj; uniform vec4 gDepthProj; uniform vec4 gAo; uniform vec4 gMisc;\n";

    private static readonly string PrepC = "#version 450\nlayout(local_size_x = 8, local_size_y = 8) in;\n" + @"
layout(set = 0, binding = 0, r32f) uniform writeonly image2D outDepth;
layout(set = 0, binding = 1) uniform texture2D depthTex;
layout(set = 0, binding = 2) uniform sampler pointClamp;
" + Block(true) + @"
#define AO_DEPTH(c) 0.0
#define AO_RAW(c) vec2(0.0)
" + Core + @"
void main() {
    ivec2 ip = ivec2(gl_GlobalInvocationID.xy);
    if (ip.x >= int(gSize.x) || ip.y >= int(gSize.y)) return;
    ivec2 f = ip * 2; ivec2 m = ivec2(gSize.zw) - 1;
    float d = min(min(texelFetch(sampler2D(depthTex, pointClamp), min(f, m), 0).r, texelFetch(sampler2D(depthTex, pointClamp), min(f + ivec2(1, 0), m), 0).r),
                  min(texelFetch(sampler2D(depthTex, pointClamp), min(f + ivec2(0, 1), m), 0).r, texelFetch(sampler2D(depthTex, pointClamp), min(f + ivec2(1, 1), m), 0).r));
    imageStore(outDepth, ip, vec4(d >= 0.99999 ? 2e5 : aoLinearDepth(d), 0.0, 0.0, 0.0));
}";
    private static readonly string AoC = "#version 450\nlayout(local_size_x = 8, local_size_y = 8) in;\n" + @"
layout(set = 0, binding = 0, rgba16f) uniform writeonly image2D outAo;
layout(set = 0, binding = 1) uniform texture2D depthH;
layout(set = 0, binding = 2) uniform sampler pointClamp;
" + Block(true) + @"
#define AO_DEPTH(c) texelFetch(sampler2D(depthH, pointClamp), c, 0).r
#define AO_RAW(c) vec2(0.0)
" + Core + @"
void main() {
    ivec2 ip = ivec2(gl_GlobalInvocationID.xy);
    if (ip.x >= int(gSize.x) || ip.y >= int(gSize.y)) return;
    imageStore(outAo, ip, vec4(gMisc.w > 0.0 ? aoComputeSao(ip) : aoCompute(ip), 0.0, 1.0));   // [look2]
}";
    // [wyrdmark-perf-render] the SAO method's own kernel: the same code as AoC's SAO branch without the GTAO horizon search
    // compiled beside it (a kernel's registers are sized for its largest path: the unused GTAO loops held the SAO's occupancy down)
    private static readonly string AoSaoC = AoC.Replace("imageStore(outAo, ip, vec4(gMisc.w > 0.0 ? aoComputeSao(ip) : aoCompute(ip), 0.0, 1.0));   // [look2]",
                                                        "imageStore(outAo, ip, vec4(aoComputeSao(ip), 0.0, 1.0));   // [wyrdmark-perf-render] SAO only");
    private ComputeProgram? _aoSao;
    internal static bool SharedKernelAB = Environment.GetEnvironmentVariable("BDV_AO_SHARED_KERNEL") == "1";
    private static readonly string BlurC = "#version 450\nlayout(local_size_x = 8, local_size_y = 8) in;\n" + @"
layout(set = 0, binding = 0, rgba16f) uniform writeonly image2D outAo;
layout(set = 0, binding = 1) uniform texture2D aoTex;
layout(set = 0, binding = 2) uniform sampler pointClamp;
" + Block(true) + @"
#define AO_DEPTH(c) 0.0
#define AO_RAW(c) texelFetch(sampler2D(aoTex, pointClamp), c, 0).rg
" + Core + @"
void main() {
    ivec2 ip = ivec2(gl_GlobalInvocationID.xy);
    if (ip.x >= int(gSize.x) || ip.y >= int(gSize.y)) return;
    imageStore(outAo, ip, vec4(aoBlur(ip), 0.0, 1.0));
}";

    // GL fragment versions
    private static readonly string PrepF = Block(false) + @"
uniform sampler2D u_depth; out vec4 fragColor;
#define AO_DEPTH(c) 0.0
#define AO_RAW(c) vec2(0.0)
" + Core + @"
void main() {
    ivec2 f = ivec2(gl_FragCoord.xy) * 2; ivec2 m = ivec2(gSize.zw) - 1;
    float d = min(min(texelFetch(u_depth, min(f, m), 0).r, texelFetch(u_depth, min(f + ivec2(1, 0), m), 0).r),
                  min(texelFetch(u_depth, min(f + ivec2(0, 1), m), 0).r, texelFetch(u_depth, min(f + ivec2(1, 1), m), 0).r));
    fragColor = vec4(d >= 0.99999 ? 2e5 : aoLinearDepth(d), 0.0, 0.0, 1.0);
}";
    private static readonly string AoF = Block(false) + @"
uniform sampler2D u_depthH; out vec4 fragColor;
#define AO_DEPTH(c) texelFetch(u_depthH, c, 0).r
#define AO_RAW(c) vec2(0.0)
" + Core + "void main() { ivec2 ip = ivec2(gl_FragCoord.xy); fragColor = vec4(gMisc.w > 0.0 ? aoComputeSao(ip) : aoCompute(ip), 0.0, 1.0); }";   // [look2]
    private static readonly string BlurF = Block(false) + @"
uniform sampler2D u_ao; out vec4 fragColor;
#define AO_DEPTH(c) 0.0
#define AO_RAW(c) texelFetch(u_ao, c, 0).rg
" + Core + "void main() { fragColor = vec4(aoBlur(ivec2(gl_FragCoord.xy)), 0.0, 1.0); }";

    // the composite onto the world's colour target: bilateral upsample, emissive guard, distance fade, fog-aware
    private const string ApplyF = @"
uniform sampler2D u_ao; uniform sampler2D u_depth; uniform sampler2D u_color;
uniform vec4 gSize; uniform vec4 gDepthProj; uniform vec4 u_aoP;   // strength, fade start, fade end, debug
uniform vec4 u_aoE;   // emissive start, end
uniform mat4 u_invVP;
in vec2 v_uv; out vec4 fragColor;
" + VolumetricFog.ApplyGlsl + @"
float aoLinearDepth(float d) { float n = d * 2.0 - 1.0; return -(gDepthProj.y - n * gDepthProj.w) / (n * gDepthProj.z - gDepthProj.x); }
void main() {
    float d = texture(u_depth, v_uv).r;
    if (d >= 0.99999) { fragColor = vec4(0.0, 0.0, 0.0, 1.0); return; }
    float z = aoLinearDepth(d);
    vec2 hp = v_uv * gSize.xy - 0.5; vec2 b = floor(hp); vec2 f = hp - b;
    vec2 t00 = texture(u_ao, (b + vec2(0.5, 0.5)) / gSize.xy).rg, t10 = texture(u_ao, (b + vec2(1.5, 0.5)) / gSize.xy).rg;
    vec2 t01 = texture(u_ao, (b + vec2(0.5, 1.5)) / gSize.xy).rg, t11 = texture(u_ao, (b + vec2(1.5, 1.5)) / gSize.xy).rg;
    float k = 1.0 / (z * 0.04 + 0.05);
    vec4 w = vec4((1.0 - f.x) * (1.0 - f.y), f.x * (1.0 - f.y), (1.0 - f.x) * f.y, f.x * f.y) * exp(-abs(vec4(t00.y, t10.y, t01.y, t11.y) - z) * k) + 1e-5;
    float ao = dot(w, vec4(t00.x, t10.x, t01.x, t11.x)) / dot(w, vec4(1.0));
    vec3 col = texture(u_color, v_uv).rgb;
    float bright = 1.0 - smoothstep(u_aoE.x, u_aoE.y, dot(col, vec3(0.2126, 0.7152, 0.0722)));
    ao = mix(1.0, ao, clamp(u_aoP.x, 0.0, 1.5) * bright * (1.0 - smoothstep(u_aoP.y, u_aoP.z, z)));
    ao = clamp(ao, 0.0, 1.0);
    if (u_aoP.w > 0.5) { fragColor = vec4(vec3(ao), 0.0); return; }   // debug: (blend One, Zero) shows it
    // the fog in front of the surface is not occluded: c' = c·ao + S·(1 − ao)
    vec4 wp = u_invVP * vec4(v_uv * 2.0 - 1.0, d * 2.0 - 1.0, 1.0);
    vec3 S = bdvVolumetricFogST(wp.xyz / wp.w).rgb;
    fragColor = vec4(S * (1.0 - ao), ao);
}";

    /// <summary>Called by the pipeline inside the world pass after the opaque lanes and the opaque grab
    /// (<see cref="SceneTextures"/> hold the opaque colour + depth); the world target is bound after it.</summary>
    internal void AfterOpaque(int w, int h, Camera cam, int vw, int vh, uint colorFbo, Action rebindWorld)
    {
        _frame++;
        int hw = Math.Max(1, (w + 1) / 2), hh = Math.Max(1, (h + 1) / 2);
        bool compute = ComputeProgram.Supported;
        if (hw != _hw || hh != _hh || (compute && _aoA == null) || (!compute && _rtA == null))
            Allocate(hw, hh, compute);
        var p = Params(cam, vw, vh, hw, hh, w, h);
        bool timed = GpuTiming && Gfx.IsRhi;
        if (timed)
            (_timer ??= new GpuTimer(30)).Begin();
        bool ok = compute && RunCompute(p);
        if (!ok)
            RunFragment(p);
        UsedCompute = ok;
        if (timed)
        {
            _timer!.End();
            GpuMs = _timer.Ms;
        }   // (the occlusion passes; the composite is one full-screen draw in the world pass)
        // composite onto the (multisampled) world colour target
        rebindWorld();
        Apply(p, cam, vw, vh, ok);
    }

    private P Params(Camera cam, int vw, int vh, int hw, int hh, int w, int h)
    {
        var proj = cam.ProjectionOverride ?? cam.ProjectionMatrix(vw, vh);
        return new P
        {
            Size = new Vector4(hw, hh, w, h),
            Proj = new Vector4(1f / proj.M11, 1f / proj.M22, 0, 0),
            DepthProj = SceneTextures.ProjTerms(proj),
            Ao = new Vector4(MathF.Max(0.05f, Radius), Method == AoMethod.Sao ? Math.Clamp(SaoSamples, 4, 32) : Math.Clamp(Steps, 2, 24), Math.Clamp(Slices, 1, 4), MaxPixels),
            Misc = new Vector4(TemporalNoise ? (_frame % 6) * 0.5236f : 0f, Power, 0.5f * hh * proj.M22, Method == AoMethod.Sao ? MathF.Max(1e-4f, SaoIntensity) : 0f),   // [look2] w > 0: SAO
        };
    }

    private void Allocate(int hw, int hh, bool compute)
    {
        _depthH?.Dispose();
        _aoA?.Dispose();
        _aoB?.Dispose();
        _rtDepth?.Dispose();
        _rtA?.Dispose();
        _rtB?.Dispose();
        _depthH = _aoA = _aoB = null;
        _rtDepth = _rtA = _rtB = null;
        _prep?.ForgetGroups();
        _ao?.ForgetGroups();
        _aoSao?.ForgetGroups();
        _blur?.ForgetGroups();
        if (compute)
        {
            _depthH = PostTex.Plane("gtao.depth", hw, hh, RgFormat.R32f, smooth: false);
            _aoA = PostTex.Plane("gtao.a", hw, hh, RgFormat.Rgba16f, smooth: true);
            _aoB = PostTex.Plane("gtao.b", hw, hh, RgFormat.Rgba16f, smooth: true);
        }
        else
        {
            _rtDepth = new RenderTexture("gtao.depth", hw, hh, RenderTextureFormat.Rgba32f, smooth: false);
            _rtA = new RenderTexture("gtao.a", hw, hh, RenderTextureFormat.Rgba16f, smooth: true);
            _rtB = new RenderTexture("gtao.b", hw, hh, RenderTextureFormat.Rgba16f, smooth: true);
        }
        _hw = hw;
        _hh = hh;
    }

    private bool RunCompute(in P p)
    {
        var rhi = Gfx.Rhi!;
        _prep ??= new ComputeProgram("gtao.prep", PrepC, PostTex.Image(0, GpuFormat.R32Float, TextureDimension.D2), PostTex.Tex2D(1, TextureSampleType.UnfilterableFloat), PostTex.Samp(2, false), PostTex.Ubo(4));
        _ao ??= new ComputeProgram("gtao.ao", AoC, PostTex.Image(0, GpuFormat.Rgba16Float, TextureDimension.D2), PostTex.Tex2D(1, TextureSampleType.UnfilterableFloat), PostTex.Samp(2, false), PostTex.Ubo(4));
        _blur ??= new ComputeProgram("gtao.blur", BlurC, PostTex.Image(0, GpuFormat.Rgba16Float, TextureDimension.D2), PostTex.Tex2D(1, TextureSampleType.UnfilterableFloat), PostTex.Samp(2, false), PostTex.Ubo(4));
        if (!_prep.Ok || !_ao.Ok || !_blur.Ok)
            return false;
        var aoProg = _ao;
        if (Method == AoMethod.Sao && !SharedKernelAB)   // [wyrdmark-perf-render]
        {
            _aoSao ??= new ComputeProgram("gtao.sao", AoSaoC, PostTex.Image(0, GpuFormat.Rgba16Float, TextureDimension.D2), PostTex.Tex2D(1, TextureSampleType.UnfilterableFloat), PostTex.Samp(2, false), PostTex.Ubo(4));
            if (_aoSao.Ok)
                aoProg = _aoSao;
        }
        var depth = rhi.TextureOf(SceneTextures.DepthName);
        var dh = rhi.TextureOf(_depthH!.GlHandle);
        var a = rhi.TextureOf(_aoA!.GlHandle);
        var b = rhi.TextureOf(_aoB!.GlHandle);
        if (depth == null || dh == null || a == null || b == null)
            return false;
        _ubo.Upload(in p);
        var e = _e.AsSpan(0, 4);
        e[2] = BindGroupEntry.Samp(2, PostTex.PointClamp);
        e[3] = BindGroupEntry.Buf(4, _ubo.Buffer);
        e[0] = BindGroupEntry.Tex(0, dh.View);
        e[1] = BindGroupEntry.Tex(1, depth.View);
        var g1 = _prep.Group(e);
        e[0] = BindGroupEntry.Tex(0, a.View);
        e[1] = BindGroupEntry.Tex(1, dh.View);
        var g2 = aoProg.Group(e);
        e[0] = BindGroupEntry.Tex(0, b.View);
        e[1] = BindGroupEntry.Tex(1, a.View);
        var g3 = _blur.Group(e);
        rhi.MarkTextureUsed(SceneTextures.DepthName);
        rhi.MarkTextureUsed(_depthH.GlHandle);
        rhi.MarkTextureUsed(_aoA.GlHandle);
        rhi.MarkTextureUsed(_aoB.GlHandle);
        var cp = rhi.BeginComputePass("gtao");
        int gx = (_hw + 7) / 8, gy = (_hh + 7) / 8;
        cp.SetPipeline(_prep.Pipeline);
        cp.SetBindGroup(0, g1);
        cp.Dispatch(gx, gy);
        cp.SetPipeline(aoProg.Pipeline);
        cp.SetBindGroup(0, g2);
        cp.Dispatch(gx, gy);
        cp.SetPipeline(_blur.Pipeline);
        cp.SetBindGroup(0, g3);
        cp.Dispatch(gx, gy);
        cp.End();
        return true;
    }

    private void RunFragment(in P p)
    {
        var gl = Gfx.Ctx;
        _fPrep ??= new FullscreenShader("gtao_prep", PrepF);
        _fAo ??= new FullscreenShader("gtao_ao", AoF);
        _fBlur ??= new FullscreenShader("gtao_blur", BlurF);
        var saved = PassState.Save(gl);
        saved.DisableForPasses(gl);
        Pass(gl, _fPrep, _rtDepth!, "u_depth", SceneTextures.DepthName, p);
        Pass(gl, _fAo, _rtA!, "u_depthH", _rtDepth!.Texture.GlHandle, p);
        Pass(gl, _fBlur, _rtB!, "u_ao", _rtA!.Texture.GlHandle, p);
        gl.BindVertexArray(0);
        saved.Restore(gl);
        FullscreenPass.ForgetBindings();
    }

    private static void Pass(GfxContext gl, FullscreenShader s, RenderTexture target, string input, uint tex, in P p)
    {
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, target.Fbo);
        gl.Viewport(0, 0, (uint)target.Width, (uint)target.Height);
        s.Use();
        gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0);
        gl.BindTexture(TextureTarget.Texture2D, tex);
        s.SetUniform(s.UniformIfPresent(input), 0);
        SetBlock(s, p);
        BloomFrag.Draw();
    }

    private static void SetBlock(Shader s, in P p)
    {
        s.SetUniform(s.UniformIfPresent("gSize"), p.Size);
        s.SetUniform(s.UniformIfPresent("gProj"), p.Proj);
        s.SetUniform(s.UniformIfPresent("gDepthProj"), p.DepthProj);
        s.SetUniform(s.UniformIfPresent("gAo"), p.Ao);
        s.SetUniform(s.UniformIfPresent("gMisc"), p.Misc);
    }

    private void Apply(in P p, Camera cam, int vw, int vh, bool compute)
    {
        var gl = Gfx.Ctx;
        _apply ??= new FullscreenShader("gtao_apply", ApplyF);
        var view = cam.ViewOverride ?? cam.ViewMatrix;
        var proj = cam.ProjectionOverride ?? cam.ProjectionMatrix(vw, vh);
        Matrix4x4.Invert(view * proj, out var inv);
        gl.Disable(EnableCap.DepthTest);
        gl.DepthMask(false);
        gl.Disable(EnableCap.CullFace);
        gl.Disable(EnableCap.ScissorTest);
        gl.Enable(EnableCap.Blend);
        if (Debug > 0)
            gl.BlendFuncSeparate(BlendingFactor.One, BlendingFactor.Zero, BlendingFactor.Zero, BlendingFactor.One);
        else
            gl.BlendFuncSeparate(BlendingFactor.One, BlendingFactor.SrcAlpha, BlendingFactor.Zero, BlendingFactor.One);   // dst·ao + S·(1 − ao); alpha kept
        var s = _apply;
        s.Use();
        uint aoTex = compute ? _aoB!.GlHandle : _rtB!.Texture.GlHandle;
        gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0);
        gl.BindTexture(TextureTarget.Texture2D, aoTex);
        gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture1);
        gl.BindTexture(TextureTarget.Texture2D, SceneTextures.DepthName);
        gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture2);
        gl.BindTexture(TextureTarget.Texture2D, SceneTextures.ColorName);
        s.SetUniform(s.UniformIfPresent("u_ao"), 0);
        s.SetUniform(s.UniformIfPresent("u_depth"), 1);
        s.SetUniform(s.UniformIfPresent("u_color"), 2);
        SetBlock(s, p);
        s.SetUniform(s.UniformIfPresent("u_aoP"), new Vector4(Strength, FadeStart, MathF.Max(FadeStart + 1, FadeEnd), Debug));
        s.SetUniform(s.UniformIfPresent("u_aoE"), new Vector4(EmissiveStart, MathF.Max(EmissiveStart + 0.01f, EmissiveEnd), 0, 0));
        s.SetUniform(s.UniformIfPresent("u_invVP"), inv);
        VolumetricFog.Apply(s);
        BloomFrag.Draw();
        gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0);
        gl.BindVertexArray(0);
        gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        gl.Enable(EnableCap.DepthTest);
        gl.DepthMask(true);
        gl.Enable(EnableCap.CullFace);
        FullscreenPass.ForgetBindings();
    }
}
