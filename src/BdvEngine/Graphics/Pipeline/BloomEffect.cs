using System.Numerics;
using System.Runtime.InteropServices;
using BdvEngine.Rhi;
using Silk.NET.OpenGL;

namespace BdvEngine;

/// <summary>
/// Luminance bloom over a five-level Gaussian pyramid (the look of three.js's UnrealBloomPass: threshold, kernel radii
/// 6/10/14/18/22 at σ = radius / 3, <see cref="Radius"/>-weighted recombination ×3·<see cref="Strength"/>).
/// <para><b>How it runs.</b> On WebGPU each level is two compute dispatches — a row pass and a column pass that load their
/// line (plus the kernel's halo) into workgroup memory once and convolve from there; the first row pass also extracts the
/// bright parts straight from the scene, so there is no bright-pass texture. On OpenGL it is the same arithmetic in
/// fragment passes. The ten level textures are frame-graph transients (aliased with whatever else is dead), and the
/// recombination is not a pass at all: it is a colour stage fused into the next post pass (with the grade and the tonemap).</para>
/// </summary>
public sealed class BloomEffect : PostEffect
{
    public BloomEffect() : base("bloom") { }
    /// <summary>three's <c>strength</c>.</summary>
    [Range(0f, 3f)] public float Strength = 0.8f;
    /// <summary>three's <c>radius</c> (0 favours the fine levels, 1 the wide ones).</summary>
    [Range(0f, 1f)] public float Radius = 0.4f;
    /// <summary>Luminance where a pixel starts to glow (linear HDR).</summary>
    [Range(0f, 10f)] public float Threshold = 0.85f;
    /// <summary>Width of the threshold's smooth ramp.</summary>
    [Range(0f, 1f)] public float SmoothWidth = 0.01f;
    /// <summary>Resolution of the first level relative to the frame (three: 0.5).</summary>
    [Range(0.125f, 1f)] public float Resolution = 0.5f;
    /// <summary>Zero NaN / Inf input (a broken material can't smear the frame).</summary>
    public bool NanGuard = true;
    /// <summary>Soft cap on the luminance entering the bloom (0 = none): a tiny overbright patch can't pop the glow on and off.</summary>
    public float MaxLuminance;
    /// <summary>Extract the bright parts with four taps instead of one (stable on thin bright edges at low resolution).</summary>
    public bool AntiFlicker;
    /// <summary>Per-level tint (three's <c>bloomTintColors</c>).</summary>
    public Vector3[] Tints = { Vector3.One, Vector3.One, Vector3.One, Vector3.One, Vector3.One };

    internal const int Levels = 5;
    internal static readonly int[] KernelRadii = { 6, 10, 14, 18, 22 };
    private static readonly float[] Factors = { 1.0f, 0.8f, 0.6f, 0.4f, 0.2f };
    private readonly RgTexture[] _mips = new RgTexture[Levels];
    private bool _produced;
    private BloomPasses? _passes;

    public override EffectStage Stage => EffectStage.Color;
    public override bool IsProducer => true;
    /// <summary>Bloom what the scene rendered (default), not the image at the effect's place in the chain: the extraction
    /// needs no materialised intermediate, so the composite fuses with whatever surrounds it.</summary>
    public bool FromScene = true;
    public override bool ReadsScene => FromScene;
    /// <summary>[malleus-environment] Extra light added to the scene where the bright parts are extracted (with
    /// <see cref="FromScene"/>): a producer earlier in the chain — god rays — hands its texture here each frame (before the
    /// bloom's Produce; <see cref="RgTexture.None"/> = none), × <see cref="ExtraTint"/>. The shafts then bloom like any
    /// other light (as three's composer did with the rays composited before UnrealBloomPass) while the chain stays one fused
    /// pass — reading the chain instead (<c>FromScene = false</c>) materialises it: a pass break.</summary>
    public RgTexture ExtraSource;
    /// <summary>[malleus-environment] Multiplier of <see cref="ExtraSource"/> (linear HDR).</summary>
    public Vector3 ExtraTint = Vector3.One;
    protected internal override string Glsl => @"
uniform sampler2D $m0, $m1, $m2, $m3, $m4;
uniform vec3 $w0, $w1, $w2, $w3, $w4;
vec3 $apply(vec3 c, vec2 uv) {
    return c + $w0 * texture($m0, uv).rgb + $w1 * texture($m1, uv).rgb + $w2 * texture($m2, uv).rgb
             + $w3 * texture($m3, uv).rgb + $w4 * texture($m4, uv).rgb;
}";

    protected internal override void Produce(PostContext ctx, RgTexture input)
    {
        _produced = Weight > 0f && Strength > 0f;
        // [malleus-main] 2026-11-17: the extra source is this frame's only — taken and cleared here. A producer that hands it over
        // sets it again every frame; one that stops (god rays switched off) left a stale render-graph handle that the next frame's
        // graph had given to another texture, added ×ExtraTint: the whole view went white after the heavenly ladder's glory.
        var extra = ExtraSource;
        ExtraSource = RgTexture.None;
        if (!_produced)
            return;
        (_passes ??= new BloomPasses(this)).Declare(ctx, input, _mips, FromScene ? extra : RgTexture.None);   // [malleus-environment]
    }

    protected internal override void DeclareReads(RgBuilder b)
    {
        if (_produced)
        foreach (var m in _mips)
            b.Read(m);
    }

    private static readonly string[] MipNames = { "m0", "m1", "m2", "m3", "m4" }, WeightNames = { "w0", "w1", "w2", "w3", "w4" };

    protected internal override void Bind(EffectBinder b)
    {
        for (int i = 0; i < Levels; i++)
        {
            if (_produced)
                b.Texture(MipNames[i], _mips[i]);
            else
                b.Texture(MipNames[i], FramePipeline.BlackTexture);
            float f = Factors[i];
            float w = _produced ? 3f * Strength * (f + (1.2f - 2f * f) * Radius) : 0f;
            b.Set(WeightNames[i], (i < Tints.Length ? Tints[i] : Vector3.One) * w);
        }
    }

    internal static float[] Coefficients(int radius)
    {
        var c = new float[24];
        float sigma = radius / 3f;
        for (int i = 0; i < radius; i++)
            c[i] = 0.39894f * MathF.Exp(-0.5f * i * i / (sigma * sigma)) / sigma;
        return c;
    }
}

/// <summary>The bloom's graph passes (compute on WebGPU, fragment on GL).</summary>
internal sealed class BloomPasses
{
    private readonly BloomEffect _fx;
    private readonly RgLambdaPass[] _h = new RgLambdaPass[BloomEffect.Levels], _v = new RgLambdaPass[BloomEffect.Levels];
    private readonly RgLambdaPass _bright, _computeAll;
    private readonly RgTexture[] _hT = new RgTexture[BloomEffect.Levels];
    private RgTexture _input, _brightT;
    private RgTexture _extra;   // [malleus-environment] BloomEffect.ExtraSource this frame (None = none)
    private RgTexture[] _out = null!;
    private readonly (int w, int h)[] _size = new (int, int)[BloomEffect.Levels];
    private bool _compute;
    private static readonly float[][] Coef = BloomEffect.KernelRadii.Select(BloomEffect.Coefficients).ToArray();
    private static readonly string[] HNames = { "bloom.h0", "bloom.h1", "bloom.h2", "bloom.h3", "bloom.h4" }, MipNames = { "bloom.mip0", "bloom.mip1", "bloom.mip2", "bloom.mip3", "bloom.mip4" };

    private readonly string _name;
    /// <summary>[malleus-dreadlook] How many levels run (the first N; the bloom: all five). A soft copy of the scene needs two.</summary>
    public int Count = BloomEffect.Levels;
    public BloomPasses(BloomEffect fx, string name = "bloom")   // [malleus-dreadlook] name: another pyramid's passes (PeripheryBlurEffect)
    {
        _fx = fx;
        _name = name;
        // [webgpu] every level in ONE compute pass (ten dispatches, the barriers between them are the API's)
        _computeAll = new RgLambdaPass(name, RgPassKind.Compute)
        {
            OnSetup = b =>
            {
                b.Read(_input);
                if (_extra.IsValid)
                    b.Read(_extra);   // [malleus-environment]
                for (int k = 0; k < Count; k++)
                {
                    _hT[k] = b.Create(HNames[k], Desc(k, true));
                    _out[k] = b.Create(MipNames[k], Desc(k, true));
                }   // [malleus-dreadlook] Count
            },
            OnExecute = ExecCompute,
        };
        _bright = new RgLambdaPass(name + ".bright") { OnSetup = b => { b.Read(_input); if (_extra.IsValid) b.Read(_extra); _brightT = b.Create("bloom.bright", Desc(0, false)); }, OnExecute = ExecBright };
        for (int i = 0; i < BloomEffect.Levels; i++)
        {
            int k = i;
            _h[i] = new RgLambdaPass(name + ".h" + i, RgPassKind.Raster)
            {
                OnSetup = b =>
                {
                    b.Read(k == 0 ? (_compute ? _input : _brightT) : _out[k - 1]);
                    _hT[k] = b.Create(HNames[k], Desc(k, _compute));
                },
                OnExecute = c => ExecBlur(c, k, horizontal: true),
            };
            _v[i] = new RgLambdaPass(name + ".v" + i, RgPassKind.Raster)
            {
                OnSetup = b => { b.Read(_hT[k]); _out[k] = b.Create(MipNames[k], Desc(k, _compute)); },
                OnExecute = c => ExecBlur(c, k, horizontal: false),
            };
        }
    }

    private RgTextureDesc Desc(int level, bool storage) => new(_size[level].w, _size[level].h, RgFormat.Rgba16f, 1, storage);

    public void Declare(PostContext ctx, RgTexture input, RgTexture[] outputs, RgTexture extra = default)
    {
        _input = input;
        _out = outputs;
        _extra = extra;
        _compute = ctx.Compute && BloomCompute.Available;
        int w = Math.Max(1, (int)MathF.Round(ctx.Width * _fx.Resolution)), h = Math.Max(1, (int)MathF.Round(ctx.Height * _fx.Resolution));
        for (int i = 0; i < BloomEffect.Levels; i++)
        {
            _size[i] = (w, h);
            w = Math.Max(1, (int)MathF.Round(w / 2f));
            h = Math.Max(1, (int)MathF.Round(h / 2f));
        }
        var g = ctx.Graph;
        if (_compute)
        {
            g.Add(_computeAll);
            return;
        }
        g.Add(_bright);
        for (int i = 0; i < Count; i++)
        {
            g.Add(_h[i]);
            g.Add(_v[i]);
        }   // [malleus-dreadlook] Count
    }

    // ── OpenGL (and WebGPU without compute): fragment passes ──
    private static BloomFrag? _frag;

    private void ExecBright(RgContext c)
    {
        var f = _frag ??= new BloomFrag();
        c.BindTarget(_brightT);
        var s = f.Bright;
        s.Use();
        Bind(s, f.LBrightSrc, c.Gl(_input), 0);
        var d = c.Desc(_brightT);
        s.SetUniform(f.LBrightTexel, new Vector2(1f / d.Width, 1f / d.Height));
        s.SetUniform(f.LBrightParams, new Vector4(_fx.Threshold, _fx.SmoothWidth, _fx.MaxLuminance, (_fx.NanGuard ? 1 : 0) + (_fx.AntiFlicker ? 2 : 0)));
        // [malleus-environment] extra light (god rays) added before the threshold
        Bind(s, f.LBrightExtra, _extra.IsValid ? c.Gl(_extra) : FramePipeline.BlackTexture.GlHandle, 1);
        s.SetUniform(f.LBrightExtraTint, _extra.IsValid ? new Vector4(_fx.ExtraTint, 1) : Vector4.Zero);
        BloomFrag.Draw();
    }

    private void ExecCompute(RgContext c)
    {
        var cp = Gfx.Rhi!.BeginComputePass(_name);   // [malleus-dreadlook]
        for (int i = 0; i < Count; i++)   // [malleus-dreadlook] Count
        {
            BloomCompute.Dispatch(c, i == 0 ? _input : _out[i - 1], _hT[i], true, BloomEffect.KernelRadii[i], Coef[i], brightFromScene: i == 0, _fx, cp, i == 0 ? _extra : RgTexture.None);
            BloomCompute.Dispatch(c, _hT[i], _out[i], false, BloomEffect.KernelRadii[i], Coef[i], brightFromScene: false, _fx, cp);
        }
        cp.End();
    }

    private void ExecBlur(RgContext c, int level, bool horizontal)
    {
        var src = horizontal ? (level == 0 ? (_compute ? _input : _brightT) : _out[level - 1]) : _hT[level];
        var dst = horizontal ? _hT[level] : _out[level];
        var f = _frag ??= new BloomFrag();
        c.BindTarget(dst);
        var s = f.Blur;
        s.Use();
        Bind(s, f.LBlurSrc, c.Gl(src), 0);
        var d = c.Desc(dst);
        s.SetUniform(f.LBlurTexel, new Vector2(1f / d.Width, 1f / d.Height));
        s.SetUniform(f.LBlurDir, horizontal ? new Vector2(1, 0) : new Vector2(0, 1));
        s.SetUniform(f.LBlurRadius, BloomEffect.KernelRadii[level]);
        unsafe
        {
            fixed (float* p = Coef[level])
                s.SetUniformFloats(f.LBlurW, p, 4, 6);
        }
        BloomFrag.Draw();
    }

    private static void Bind(Shader s, in Shader.Location l, uint tex, int unit)
    {
        var gl = Gfx.Ctx;
        gl.ActiveTexture(TextureUnit.Texture0 + unit);
        gl.BindTexture(TextureTarget.Texture2D, tex);
        s.SetUniform(l, unit);
        gl.ActiveTexture(TextureUnit.Texture0);
    }
}

internal sealed class BloomFrag
{
    public readonly FullscreenShader Bright, Blur;
    public readonly Shader.Location LBrightExtra, LBrightExtraTint;   // [malleus-environment]
    public readonly Shader.Location LBrightSrc, LBrightTexel, LBrightParams, LBlurSrc, LBlurTexel, LBlurDir, LBlurRadius, LBlurW;
    private static uint _vao;

    public const string Clean = @"
vec3 bdvBloomClean(vec3 c, vec4 p) {
    if (mod(p.w, 2.0) >= 1.0 && (any(isnan(c)) || any(isinf(c)))) c = vec3(0.0);
    c = max(c, vec3(0.0));
    float l = dot(c, vec3(0.2126, 0.7152, 0.0722));
    if (p.z > 0.0 && l > p.z) c *= p.z / l;
    return c;
}";

    public BloomFrag()
    {
        Bright = new FullscreenShader("bloom_bright", @"
in vec2 v_uv; out vec4 fragColor;
uniform sampler2D u_src; uniform vec2 u_texel; uniform vec4 u_params;   // threshold, smooth width, max luminance, flags (1 guard, 2 four taps)
uniform sampler2D u_extra; uniform vec4 u_extraTint;   // [malleus-environment] extra light (rgb tint, w = on)
" + Clean + @"
void main() {
    vec3 c;
    if (u_params.w >= 2.0) {
        vec2 o = u_texel * 0.25;
        c = 0.25 * (bdvBloomClean(texture(u_src, v_uv + vec2(-o.x, -o.y)).rgb, u_params) + bdvBloomClean(texture(u_src, v_uv + vec2(o.x, -o.y)).rgb, u_params)
                  + bdvBloomClean(texture(u_src, v_uv + vec2(-o.x, o.y)).rgb, u_params) + bdvBloomClean(texture(u_src, v_uv + vec2(o.x, o.y)).rgb, u_params));
    } else c = bdvBloomClean(texture(u_src, v_uv).rgb, u_params);
    if (u_extraTint.w > 0.0) c += u_extraTint.rgb * texture(u_extra, v_uv).rgb;
    float a = smoothstep(u_params.x, u_params.x + u_params.y, dot(c, vec3(0.2126, 0.7152, 0.0722)));
    fragColor = vec4(c * a, 1.0);
}");
        Blur = new FullscreenShader("bloom_blur", @"
in vec2 v_uv; out vec4 fragColor;
uniform sampler2D u_src; uniform vec2 u_texel, u_dir; uniform int u_radius; uniform vec4 u_w[6];
void main() {
    vec3 sum = texture(u_src, v_uv).rgb * u_w[0].x;
    for (int i = 1; i < 22; i++) {
        if (i >= u_radius) break;
        vec2 o = u_dir * u_texel * float(i);
        sum += (texture(u_src, v_uv + o).rgb + texture(u_src, v_uv - o).rgb) * u_w[i / 4][i % 4];
    }
    fragColor = vec4(sum, 1.0);
}");
        LBrightSrc = Bright.Uniform("u_src");
        LBrightTexel = Bright.UniformIfPresent("u_texel");
        LBrightParams = Bright.Uniform("u_params");
        LBrightExtra = Bright.UniformIfPresent("u_extra");
        LBrightExtraTint = Bright.UniformIfPresent("u_extraTint");   // [malleus-environment]
        LBlurSrc = Blur.Uniform("u_src");
        LBlurTexel = Blur.Uniform("u_texel");
        LBlurDir = Blur.Uniform("u_dir");
        LBlurRadius = Blur.Uniform("u_radius");
        LBlurW = Blur.Uniform("u_w[0]");
    }

    public static void Draw()
    {
        var gl = Gfx.Ctx;
        if (_vao == 0)
            _vao = gl.GenVertexArray();
        gl.BindVertexArray(_vao);
        gl.DrawArrays(PrimitiveType.Triangles, 0, 3);
        GLStats.IncDrawCalls(3);
    }
}

/// <summary>[webgpu] The bloom's compute kernels (WGSL): one row / column convolution per dispatch from workgroup memory.</summary>
internal static class BloomCompute
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Params
    {
        public uint DstW, DstH; public float InvW, InvH;
        public uint Dir, Radius, Mode, Flags;
        public Vector4 Bright;    // threshold, smooth width, max luminance, 0
        public Vector4 W0, W1, W2, W3, W4, W5;
        public Vector4 Extra;     // [malleus-environment] extra light tint (xyz), w = 1 when bound
    }

    private const string Wgsl = @"
struct P { dst: vec2u, inv: vec2f, dir: u32, radius: u32, mode: u32, flags: u32, bright: vec4f, w: array<vec4f, 6>, extra: vec4f };
@group(0) @binding(0) var src: texture_2d<f32>;
@group(0) @binding(1) var smp: sampler;
@group(0) @binding(2) var dst: texture_storage_2d<rgba16float, write>;
@group(0) @binding(3) var<uniform> p: P;
@group(0) @binding(4) var extra: texture_2d<f32>;   // [malleus-environment] extra light (god rays), added before the threshold
var<workgroup> line: array<vec3f, 106>;

fn coef(i: u32) -> f32 { return p.w[i / 4u][i % 4u]; }
fn clean(c0: vec3f) -> vec3f {
    var c = c0;
    if ((p.flags & 1u) != 0u && (any(c != c) || any(abs(c) > vec3f(65000.0)))) { c = vec3f(0.0); }
    c = max(c, vec3f(0.0));
    let l = dot(c, vec3f(0.2126, 0.7152, 0.0722));
    if (p.bright.z > 0.0 && l > p.bright.z) { c = c * (p.bright.z / l); }
    return c;
}
fn fetch(xy: vec2i) -> vec3f {
    let q = (vec2f(clamp(xy, vec2i(0), vec2i(p.dst) - vec2i(1))) + 0.5) * p.inv;
    if (p.mode == 0u) { return textureSampleLevel(src, smp, q, 0.0).rgb; }
    var c: vec3f;
    if ((p.flags & 2u) != 0u) {
        let o = p.inv * 0.25;
        c = 0.25 * (clean(textureSampleLevel(src, smp, q + vec2f(-o.x, -o.y), 0.0).rgb) + clean(textureSampleLevel(src, smp, q + vec2f(o.x, -o.y), 0.0).rgb)
                  + clean(textureSampleLevel(src, smp, q + vec2f(-o.x, o.y), 0.0).rgb) + clean(textureSampleLevel(src, smp, q + vec2f(o.x, o.y), 0.0).rgb));
    } else { c = clean(textureSampleLevel(src, smp, q, 0.0).rgb); }
    if (p.extra.w > 0.0) { c = c + p.extra.xyz * textureSampleLevel(extra, smp, q, 0.0).rgb; }
    let a = smoothstep(p.bright.x, p.bright.x + p.bright.y, dot(c, vec3f(0.2126, 0.7152, 0.0722)));
    return c * a;
}
@compute @workgroup_size(64, 1, 1)
fn blur(@builtin(workgroup_id) wg: vec3u, @builtin(local_invocation_index) li: u32) {
    let R = i32(p.radius);
    let horiz = p.dir == 0u;
    let len = i32(select(p.dst.y, p.dst.x, horiz));
    let start = i32(wg.x) * 64;
    let other = i32(wg.y);
    let span = 64 + 2 * (R - 1);
    for (var i = i32(li); i < span; i = i + 64) {
        let a = start - (R - 1) + i;
        line[i] = fetch(select(vec2i(other, a), vec2i(a, other), horiz));
    }
    workgroupBarrier();
    let a = start + i32(li);
    if (a >= len) { return; }
    let c = i32(li) + R - 1;
    var sum = line[c] * coef(0u);
    for (var k = 1; k < R; k = k + 1) { sum = sum + (line[c - k] + line[c + k]) * coef(u32(k)); }
    textureStore(dst, select(vec2i(other, a), vec2i(a, other), horiz), vec4f(sum, 1.0));
}";

    private static GpuComputePipeline? _pipe;
    private static GpuBindGroupLayout? _bgl;
    private static GpuSampler? _samp;
    private static bool _failed;
    private static readonly Dictionary<(GpuTexture, GpuTexture, GpuTexture?, int), (GpuBindGroup group, GpuBuffer buf)> _groups = new();

    public static bool Available
    {
        get
        {
            if (_failed || Gfx.Rhi is not { } rhi || !rhi.Device.Caps.Compute)
                return false;
            if (_pipe != null)
                return true;
            try
            {
                var d = rhi.Device;
                _bgl = d.CreateBindGroupLayout(new BindGroupLayoutDesc
                {
                    Entries = new[]
                    {
                        BindGroupLayoutEntry.Texture(0, ShaderStage.Compute),
                        BindGroupLayoutEntry.Sampler(1, ShaderStage.Compute),
                        new BindGroupLayoutEntry { Binding = 2, Visibility = ShaderStage.Compute, Kind = BindingKind.StorageTexture, StorageFormat = GpuFormat.Rgba16Float, ViewDimension = TextureDimension.D2 },
                        BindGroupLayoutEntry.Uniform(3, ShaderStage.Compute),
                        BindGroupLayoutEntry.Texture(4, ShaderStage.Compute),   // [malleus-environment] extra light
                    },
                    Label = "bloom",
                });
                var m = d.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Compute, Wgsl = Wgsl, EntryPoint = "blur", Label = "bloom.blur" });
                _pipe = d.CreateComputePipeline(new ComputePipelineDesc { Layout = d.CreatePipelineLayout(_bgl), Module = m, Label = "bloom.blur" });
                _samp = d.CreateSampler(new SamplerDesc { MinFilter = FilterMode.Linear, MagFilter = FilterMode.Linear, MipFilter = FilterMode.Nearest, AddressU = AddressMode.ClampToEdge, AddressV = AddressMode.ClampToEdge, AddressW = AddressMode.ClampToEdge, LodMin = 0, LodMax = 0 });
                return true;
            }
            catch (Exception e) { _failed = true; Console.Error.WriteLine("[pipeline] bloom compute unavailable: " + e.Message); return false; }
        }
    }

    public static unsafe void Dispatch(RgContext c, RgTexture src, RgTexture dst, bool horizontal, int radius, float[] coef, bool brightFromScene, BloomEffect fx, GpuComputePass cp, RgTexture extra = default)
    {
        var rhi = Gfx.Rhi!;
        var s = c.GpuTexture(src);
        var t = c.GpuTexture(dst);
        if (s == null || t == null)
            return;
        // [malleus-environment] the extra light (or the 1×1 black texture: the layout always has binding 4)
        var x = extra.IsValid ? c.GpuTexture(extra) : null;
        var xb = x ?? rhi.TextureOf(FramePipeline.BlackTexture.GlHandle);
        if (xb == null)
            return;
        var dd = c.Desc(dst);
        var pr = new Params
        {
            DstW = (uint)dd.Width,
            DstH = (uint)dd.Height,
            InvW = 1f / dd.Width,
            InvH = 1f / dd.Height,
            Dir = horizontal ? 0u : 1u,
            Radius = (uint)radius,
            Mode = brightFromScene ? 1u : 0u,
            Flags = (fx.NanGuard ? 1u : 0u) | (fx.AntiFlicker ? 2u : 0u),
            Bright = new Vector4(fx.Threshold, fx.SmoothWidth, fx.MaxLuminance, 0),
            W0 = new Vector4(coef[0], coef[1], coef[2], coef[3]),
            W1 = new Vector4(coef[4], coef[5], coef[6], coef[7]),
            W2 = new Vector4(coef[8], coef[9], coef[10], coef[11]),
            W3 = new Vector4(coef[12], coef[13], coef[14], coef[15]),
            W4 = new Vector4(coef[16], coef[17], coef[18], coef[19]),
            W5 = new Vector4(coef[20], coef[21], coef[22], coef[23]),
            Extra = x != null ? new Vector4(fx.ExtraTint, 1) : Vector4.Zero,
        };
        int key = (horizontal ? 1 : 0) | (brightFromScene ? 2 : 0) | (radius << 2);
        if (_groups.Count > 256)
        {
            foreach (var g in _groups.Values)
            {
                rhi.Bury(g.group);
                rhi.Bury(g.buf);
            }
            _groups.Clear();
        }
        if (!_groups.TryGetValue((s, t, xb, key), out var e))
        {
            var buf = rhi.Device.CreateBuffer(new BufferDesc((ulong)sizeof(Params), BufferUsage.Uniform | BufferUsage.CopyDst, "bloom.params"));
            var grp = rhi.Device.CreateBindGroup(new BindGroupDesc
            {
                Layout = _bgl!,
                Entries = new[] { BindGroupEntry.Tex(0, s.View), BindGroupEntry.Samp(1, _samp!), BindGroupEntry.Tex(2, t.View), BindGroupEntry.Buf(3, buf), BindGroupEntry.Tex(4, xb.View) },
                Label = "bloom",
            });
            _groups[(s, t, xb, key)] = e = (grp, buf);
        }
        rhi.Upload(e.buf, 0, MemoryMarshal.AsBytes(new ReadOnlySpan<Params>(in pr)));
        rhi.MarkTextureUsed(c.Gl(src));
        rhi.MarkTextureUsed(c.Gl(dst));
        if (x != null)
            rhi.MarkTextureUsed(c.Gl(extra));
        cp.SetPipeline(_pipe!);
        cp.SetBindGroup(0, e.group);
        int len = horizontal ? dd.Width : dd.Height, lines = horizontal ? dd.Height : dd.Width;
        cp.Dispatch((len + 63) / 64, lines);
    }
}
