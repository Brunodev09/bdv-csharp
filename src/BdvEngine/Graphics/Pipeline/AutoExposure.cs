using System.Numerics;
using System.Runtime.InteropServices;
using BdvEngine.Rhi;
using Silk.NET.OpenGL;

namespace BdvEngine;

// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────────────
// [wyrdmark-post] Histogram auto-exposure (docs/native/postfx2.md §4). A compute pass builds a 256-bin, centre-weighted
// histogram of log2 luminance from the scene (quarter-resolution taps, workgroup-shared bins), a second one-workgroup pass
// takes the percentile-clipped mean (the darkest LowPercent and brightest HighPercent ignored, so the sun disc or a black
// cave mouth can't swing the exposure), adapts toward it at separate up / down speeds, and writes the exposure (clamped to
// this biome's / this hour's limits) into a 1×1 texture the post pass multiplies by — this frame's, no CPU readback.
// OpenGL 4.1: a 64×36 log-luminance pass + a 1×1 pass doing the same weighted mean (ping-pong for the adaptation).
// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────────────

/// <summary>
/// [wyrdmark-post] Eye adaptation for the post chain: place it before the tone curve (<see cref="ColorGradingLut"/> /
/// <see cref="ToneMapEffect"/>). It multiplies the HDR colour by the adapted exposure.
/// <code>
/// var ae = rp.Post.Add(new AutoExposureEffect { Key = 0.16f, MinExposure = 0.8f, MaxExposure = 1.42f, Strength = 0.3f });
/// ae.MaxExposure = (1.42f - 0.36f * night * night) * (1 - 0.18f * gloom);    // per frame: WYRDMARK's limits
/// </code>
/// <see cref="Strength"/> 1 = full adaptation (exposure = Key / mean), WYRDMARK's gentle 0.3 = pow(Key / mean, 0.3).
/// </summary>
public sealed class AutoExposureEffect : PostEffect
{
    public AutoExposureEffect() : base("exposure.auto") { }
    /// <summary>Target mean luminance (after exposure).</summary>
    [Range(0.01f, 1f)] public float Key = 0.16f;
    /// <summary>How fully the exposure follows the scene: exposure = (Key / mean)^Strength.</summary>
    [Range(0f, 1f)] public float Strength = 1f;
    /// <summary>Exposure limits (multipliers): per biome / time of day / weather.</summary>
    [Range(0.01f, 64f)] public float MinExposure = 0.25f, MaxExposure = 4f;
    /// <summary>Exposure compensation in EV (× 2^EV on the adapted exposure, before the limits).</summary>
    [Range(-4f, 4f)] public float Compensation;
    /// <summary>Adaptation speed toward a brighter / darker scene (1/s; WYRDMARK ≈ 1.1 both ways).</summary>
    [Range(0.05f, 20f)] public float SpeedUp = 1.1f, SpeedDown = 1.1f;
    /// <summary>Histogram range (log2 luminance) and the ignored dark / bright fractions.</summary>
    public float MinEv = -10f, MaxEv = 8f;
    [Range(0f, 0.95f)] public float LowPercent = 0.4f;
    [Range(0f, 0.5f)] public float HighPercent = 0.05f;
    /// <summary>Weight of the frame centre (0 = uniform, 1 = WYRDMARK's centre weighting).</summary>
    [Range(0f, 1f)] public float CentreWeight = 0.7f;
    /// <summary>The adapted exposure starts again at the scene's (a teleport, a scene cut) on the next frame.</summary>
    public void Reset() => _reset = true;

    /// <summary>The exposure (x), adapted mean luminance (y) and this frame's mean (z) as a 1×1 texture (for game shaders).</summary>
    public Texture? ExposureTexture => _tex;
    /// <summary>The last exposure read back (async, a few frames late; <see cref="ReadBack"/> on).</summary>
    public float LastExposure, LastMean;
    /// <summary>Read the exposure back to <see cref="LastExposure"/> (async readback; for UIs, tests, the gate).</summary>
    public bool ReadBack;

    public override EffectStage Stage => EffectStage.Color;
    public override bool IsProducer => true;
    public override bool ReadsScene => true;
    protected internal override string Glsl => @"
uniform sampler2D $exp;
vec3 $apply(vec3 c, vec2 uv) { return c * texelFetch($exp, ivec2(0, 0), 0).r; }";

    private Texture? _tex, _texB;      // 1×1 RGBA16F: x exposure, y adapted mean, z frame mean (B: GL ping-pong)
    private bool _reset = true;
    private RgTexture _scene;
    private RgLambdaPass? _pass;
    private ComputeProgram? _hist, _resolve;
    private GpuBuffer? _bins;
    private readonly ComputeUniforms<P> _ubo = new("exposure.params");
    private readonly BindGroupEntry[] _e4 = new BindGroupEntry[4], _e3 = new BindGroupEntry[3];
    private long _last;
    private FullscreenShader? _fLum, _fRes;
    private RenderTexture? _lum;
    private GpuReadbackRequest? _rb;
    private RenderTexture? _rbTex;

    [StructLayout(LayoutKind.Sequential)]
    private struct P
    {
        public Vector4 A;   // minEv, 1/(maxEv-minEv), grid w, grid h
        public Vector4 B;   // low %, high %, key, strength
        public Vector4 C;   // min exposure, max exposure, compensation (×), dt
        public Vector4 D;   // speed up, speed down, reset, centre weight
    }

    protected internal override void Produce(PostContext ctx, RgTexture input)
    {
        _scene = input;
        if (_tex == null)
        {
            _tex = PostTex.Plane("exposure.a", 1, 1, RgFormat.Rgba16f, smooth: false);
            _texB = PostTex.Plane("exposure.b", 1, 1, RgFormat.Rgba16f, smooth: false);
        }
        _gw = Math.Max(1, ctx.Width / 4);
        _gh = Math.Max(1, ctx.Height / 4);
        ctx.RenderGraph.Add(_pass ??= new RgLambdaPass("exposure.histogram", ComputeProgram.Supported ? RgPassKind.Compute : RgPassKind.Raster)
        {
            OnSetup = b => { b.Read(_scene); b.SideEffect(); },
            OnExecute = Exec,
        });
    }
    private int _gw, _gh;

    private P Params()
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        float dt = _last == 0 ? 0 : MathF.Min(0.5f, (float)System.Diagnostics.Stopwatch.GetElapsedTime(_last, now).TotalSeconds);
        if (GlslMeshShader.TimeOverride is float)
            dt = 1f / 60f;
        _last = now;
        float range = MathF.Max(1, MaxEv - MinEv);
        var p = new P
        {
            A = new Vector4(MinEv, 1f / range, _gw, _gh),
            B = new Vector4(Math.Clamp(LowPercent, 0, 0.95f), Math.Clamp(HighPercent, 0, 0.5f), Key, Strength),
            C = new Vector4(MinExposure, MathF.Max(MinExposure, MaxExposure), MathF.Pow(2f, Compensation), dt),
            D = new Vector4(SpeedUp, SpeedDown, _reset ? 1 : 0, CentreWeight),
        };
        _reset = false;
        return p;
    }

    private const string HistGlsl = "#version 450\nlayout(local_size_x = 16, local_size_y = 16) in;\n" + @"
layout(set = 0, binding = 0) uniform texture2D sceneTex;
layout(set = 0, binding = 1) uniform sampler linClamp;
layout(std430, set = 0, binding = 2) buffer Hist { uint bins[256]; float adapted; float pad0, pad1, pad2; };
layout(std140, set = 0, binding = 3) uniform AeP { vec4 pA; vec4 pB; vec4 pC; vec4 pD; };
shared uint lh[256];
void main() {
    uint li = gl_LocalInvocationIndex;
    lh[li] = 0u;
    barrier();
    ivec2 p = ivec2(gl_GlobalInvocationID.xy);
    if (p.x < int(pA.z) && p.y < int(pA.w)) {
        vec2 uv = (vec2(p) + 0.5) / pA.zw;
        vec3 c = textureLod(sampler2D(sceneTex, linClamp), uv, 0.0).rgb;
        float l = dot(max(c, vec3(0.0)), vec3(0.2126, 0.7152, 0.0722));
        uint bin = l < 1e-8 ? 0u : uint(clamp((log2(l) - pA.x) * pA.y, 0.0, 1.0) * 254.0 + 1.0);
        float r = min(1.0, length((uv - 0.5) * vec2(1.4, 1.0)) * 1.3);
        uint w = uint(round(mix(4.0, 4.0 - 2.8 * r, pD.w)));
        atomicAdd(lh[bin], w);
    }
    barrier();
    if (lh[li] > 0u) atomicAdd(bins[li], lh[li]);
}";

    private const string ResolveGlsl = "#version 450\nlayout(local_size_x = 1) in;\n" + @"
layout(std430, set = 0, binding = 0) buffer Hist { uint bins[256]; float adapted; float pad0, pad1, pad2; };
layout(set = 0, binding = 1, rgba16f) uniform writeonly image2D outExp;
layout(std140, set = 0, binding = 2) uniform AeP { vec4 pA; vec4 pB; vec4 pC; vec4 pD; };
void main() {
    float total = 0.0;
    for (int i = 0; i < 256; i++) total += float(bins[i]);
    float lo = total * pB.x, hi = total * (1.0 - pB.y);
    float acc = 0.0, sum = 0.0, wsum = 0.0;
    for (int i = 0; i < 256; i++) {
        float c = float(bins[i]);
        float a = max(min(acc + c, hi) - max(acc, lo), 0.0);   // the part of this bin inside [lo, hi]
        float ev = i == 0 ? pA.x : pA.x + (float(i) - 0.5) / 254.0 / pA.y;
        sum += a * ev; wsum += a;
        acc += c;
        bins[i] = 0u;
    }
    float meanEv = wsum > 0.0 ? sum / wsum : log2(pB.z);
    float prev = adapted;
    if (pD.z > 0.5 || !(prev > -40.0 && prev < 40.0)) prev = meanEv;
    float speed = meanEv > prev ? pD.x : pD.y;
    float cur = prev + (meanEv - prev) * (1.0 - exp(-pC.w * speed));
    adapted = cur;
    float e = clamp(pow(pB.z / exp2(cur), pB.w) * pC.z, pC.x, pC.y);
    imageStore(outExp, ivec2(0, 0), vec4(e, exp2(cur), exp2(meanEv), 1.0));
}";

    private void Exec(RgContext c)
    {
        var p = Params();
        if (ComputeProgram.Supported && ExecCompute(c, p))
        {
            MaybeReadBack();
            return;
        }
        ExecFragment(c, p);
        MaybeReadBack();
    }

    private unsafe bool ExecCompute(RgContext c, in P p)
    {
        _hist ??= new ComputeProgram("exposure.hist", HistGlsl, PostTex.Tex2D(0), PostTex.Samp(1), PostTex.Ssbo(2, readOnly: false), PostTex.Ubo(3));
        _resolve ??= new ComputeProgram("exposure.resolve", ResolveGlsl, PostTex.Ssbo(0, readOnly: false), PostTex.Image(1, GpuFormat.Rgba16Float, TextureDimension.D2), PostTex.Ubo(2));
        if (!_hist.Ok || !_resolve.Ok)
            return false;
        var rhi = Gfx.Rhi!;
        if (_bins == null)
        {
            _bins = rhi.Device.CreateBuffer(new BufferDesc(256 * 4 + 16, BufferUsage.Storage | BufferUsage.CopyDst, "exposure.bins"));
            Span<byte> z = stackalloc byte[256 * 4 + 16];
            z.Clear();
            BitConverter.TryWriteBytes(z[(256 * 4)..], 1e9f);   // "no adapted value yet"
            rhi.Upload(_bins, 0, z);
        }
        var scene = c.GpuTexture(_scene);
        var o = rhi.TextureOf(_tex!.GlHandle);
        if (scene == null || o == null)
            return false;
        _ubo.Upload(in p);
        _e4[0] = BindGroupEntry.Tex(0, scene.View);
        _e4[1] = BindGroupEntry.Samp(1, PostTex.LinearClamp);
        _e4[2] = BindGroupEntry.Buf(2, _bins);
        _e4[3] = BindGroupEntry.Buf(3, _ubo.Buffer);
        _e3[0] = BindGroupEntry.Buf(0, _bins);
        _e3[1] = BindGroupEntry.Tex(1, o.View);
        _e3[2] = BindGroupEntry.Buf(2, _ubo.Buffer);
        var g1 = _hist.Group(_e4);
        var g2 = _resolve.Group(_e3);
        rhi.MarkTextureUsed(c.Gl(_scene));
        rhi.MarkTextureUsed(_tex.GlHandle);
        var cp = rhi.BeginComputePass("exposure");
        cp.SetPipeline(_hist.Pipeline);
        cp.SetBindGroup(0, g1);
        cp.Dispatch((_gw + 15) / 16, (_gh + 15) / 16);
        cp.SetPipeline(_resolve.Pipeline);
        cp.SetBindGroup(0, g2);
        cp.Dispatch(1);
        cp.End();
        return true;
    }

    // ── OpenGL 4.1: log-luminance at 64×36, then a 1×1 weighted mean + adaptation (ping-pong) ──
    private const string LumFrag = @"
uniform sampler2D u_scene; uniform vec4 pA; in vec2 v_uv; out vec4 fragColor;
void main() {
    vec2 t = 1.0 / vec2(64.0, 36.0);
    float s = 0.0;
    for (int y = 0; y < 2; y++) for (int x = 0; x < 2; x++) {
        vec3 c = texture(u_scene, v_uv + (vec2(x, y) - 0.5) * t * 0.5).rgb;
        s += log2(max(dot(max(c, vec3(0.0)), vec3(0.2126, 0.7152, 0.0722)), 1e-6));
    }
    fragColor = vec4(clamp(s * 0.25, pA.x, pA.x + 1.0 / pA.y), 0.0, 0.0, 1.0);
}";
    private const string ResFrag = @"
uniform sampler2D u_lum; uniform sampler2D u_prev; uniform vec4 pA; uniform vec4 pB; uniform vec4 pC; uniform vec4 pD;
out vec4 fragColor;
void main() {
    float s = 0.0, w = 0.0;
    for (int y = 0; y < 36; y++) for (int x = 0; x < 64; x++) {
        vec2 uv = (vec2(x, y) + 0.5) / vec2(64.0, 36.0);
        float r = min(1.0, length((uv - 0.5) * vec2(1.4, 1.0)) * 1.3);
        float ww = 1.0 - 0.7 * r * pD.w;
        s += texelFetch(u_lum, ivec2(x, y), 0).r * ww; w += ww;
    }
    float meanEv = s / w;
    float prev = log2(max(texelFetch(u_prev, ivec2(0, 0), 0).g, 1e-9));
    if (pD.z > 0.5 || !(prev > -40.0 && prev < 40.0)) prev = meanEv;
    float speed = meanEv > prev ? pD.x : pD.y;
    float cur = prev + (meanEv - prev) * (1.0 - exp(-pC.w * speed));
    float e = clamp(pow(pB.z / exp2(cur), pB.w) * pC.z, pC.x, pC.y);
    fragColor = vec4(e, exp2(cur), exp2(meanEv), 1.0);
}";
    private uint _fbo;

    private void ExecFragment(RgContext c, in P p)
    {
        var gl = Gfx.Ctx;
        _fLum ??= new FullscreenShader("exposure_lum", LumFrag);
        _fRes ??= new FullscreenShader("exposure_resolve", ResFrag);
        _lum ??= new RenderTexture("exposure.lum", 64, 36, RenderTextureFormat.Rgba16f, smooth: false);
        var saved = PassState.Save(gl);
        saved.DisableForPasses(gl);
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, _lum.Fbo);
        gl.Viewport(0, 0, 64, 36);
        _fLum.Use();
        gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0);
        gl.BindTexture(TextureTarget.Texture2D, c.Gl(_scene));
        _fLum.SetUniform(_fLum.UniformIfPresent("u_scene"), 0);
        _fLum.SetUniform(_fLum.UniformIfPresent("pA"), p.A);
        BloomFrag.Draw();
        // 1×1: read the previous result (_tex), write the new one into _texB, then swap (the effect samples _tex)
        var prev = _tex!;
        var next = _texB!;
        if (_fbo == 0)
            _fbo = gl.GenFramebuffer();
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo);
        gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, next.GlHandle, 0);
        gl.Viewport(0, 0, 1, 1);
        _fRes.Use();
        gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0);
        gl.BindTexture(TextureTarget.Texture2D, _lum.Texture.GlHandle);
        gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture1);
        gl.BindTexture(TextureTarget.Texture2D, prev.GlHandle);
        _fRes.SetUniform(_fRes.UniformIfPresent("u_lum"), 0);
        _fRes.SetUniform(_fRes.UniformIfPresent("u_prev"), 1);
        _fRes.SetUniform(_fRes.UniformIfPresent("pA"), p.A);
        _fRes.SetUniform(_fRes.UniformIfPresent("pB"), p.B);
        _fRes.SetUniform(_fRes.UniformIfPresent("pC"), p.C);
        _fRes.SetUniform(_fRes.UniformIfPresent("pD"), p.D);
        BloomFrag.Draw();
        gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0);
        gl.BindVertexArray(0);
        saved.Restore(gl);
        FullscreenPass.ForgetBindings();
        (_tex, _texB) = (_texB, _tex);
    }

    private void MaybeReadBack()
    {
        if (!ReadBack || _tex == null)
            return;
        if (_rb != null && _rb.Pending && _rb.Poll() && _rb.Data.Length >= 16)
        {
            var d = MemoryMarshal.Cast<byte, float>(_rb.Data);
            LastExposure = d[0];
            LastMean = d[1];
        }
        // (a 1×1 copy into a render texture we can read asynchronously)
        _rbTex ??= new RenderTexture("exposure.readback", 1, 1, RenderTextureFormat.Rgba32f, smooth: false);
        _copy ??= new FullscreenPass("exposure_copy", "uniform sampler2D tSrc; out vec4 fragColor; void main() { fragColor = texelFetch(tSrc, ivec2(0), 0); }");
        _copy.SetTexture("tSrc", _tex).Draw(_rbTex);
        if (_rb == null || !_rb.Pending)
            _rb = _rbTex.ReadPixelsAsync(_rb);   // (one in flight)
    }
    private FullscreenPass? _copy;

    protected internal override void Bind(EffectBinder b) => b.Texture("exp", _tex);
}
