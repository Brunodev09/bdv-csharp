// [wyrdmark-ocean] The ocean's FFT cascades on the GPU (WebGPU compute), and the GL fallback that uploads the CPU field.
using System.Numerics;
using System.Runtime.InteropServices;
using BdvEngine.Rhi;
using Silk.NET.OpenGL;

namespace BdvEngine;

/// <summary>
/// [wyrdmark-ocean] Produces, every frame, the textures the ocean surface samples: <see cref="Displacement"/> (2D array, one
/// layer per cascade, Rgba16f: Dx, Dy, Dz, persistent foam) and <see cref="Derivatives"/> (∂h/∂x, ∂h/∂z, ∂Dx/∂x, ∂Dz/∂z),
/// both with full mip chains.
/// <para><b>WebGPU:</b> one compute pass — a row kernel evaluates the spectrum of each mode at this time (the same radial
/// table and random numbers as the CPU) straight into workgroup memory and inverse-transforms its row (Stockham radix-2,
/// 4 complex fields packed in 2 vec4s), a column kernel transforms the columns, assembles displacement and slopes, the
/// Jacobian, and updates the persistent whitecap foam (injected where the surface folds, decaying over seconds), then 8
/// downsample dispatches build the mips. 3 cascades × 256² × 8 real fields.</para>
/// <para><b>OpenGL</b> (no compute): the CPU wave field (<see cref="OceanWaves"/>, 128² per cascade) with finite-difference
/// slopes and the same foam rule, uploaded each frame.</para>
/// </summary>
internal sealed class OceanGpu : IDisposable
{
    public const int N = OceanSpectrum.N;
    public Texture Displacement { get; private set; } = null!;
    public Texture Derivatives { get; private set; } = null!;
    // GL: two sets of field textures, written alternately — re-uploading into the set the previous frame still samples makes the
    // driver wait for that frame (≈ a frame of main-thread stall)
    private Texture? _glDispB, _glDerivB, _glDispC, _glDerivC;
    private int _glSet;
    public bool Compute
    {
        get; private set;
    }
    public int Resolution
    {
        get; private set;
    }
    /// <summary>GPU time of the compute pass (WebGPU, when timing is on), ms.</summary>
    public readonly GpuTimer Timer = new(30);
    public bool TimeGpu;
    // foam rule (per cascade: Jacobian below Bias starts foam; Gain = how fast it saturates)
    public Vector3 FoamBias = new(0.62f, 0.52f, 0.35f);
    public float FoamGain = 2.2f;
    /// <summary>Seconds for whitecap foam to fade to a third.</summary>
    public float FoamLife = 3.5f;

    private readonly OceanWaves _waves;
    private bool _failed;

    // ── WebGPU ──
    private GpuComputePipeline? _rows, _cols, _down;
    private GpuBindGroupLayout? _bglMain, _bglDown;
    private GpuBuffer? _uniforms, _modes, _radial, _spec, _foam;
    private GpuBindGroup? _groupMain;
    private GpuTexture? _gDisp, _gDeriv;
    private GpuTextureView? _vDisp0, _vDeriv0;
    private readonly GpuBindGroup?[] _groupDown = new GpuBindGroup?[16];
    private readonly GpuTextureView?[] _downViews = new GpuTextureView?[64];
    private int _radialVersion = -1;
    private int _mips;

    // ── GL ──
    private float[]? _glFoam;
    /// <summary>[gate] GL: the last uploaded displacement of each cascade (RGBA floats).</summary>
    internal double GlTime;
    internal readonly float[]?[] GlLast = new float[]?[OceanSpectrum.CascadeCount];

    public OceanGpu(OceanWaves waves)
    {
        _waves = waves;
    }

    public bool Ready => Displacement != null && !_failed;

    public void Ensure()
    {
        if (Displacement != null || _failed)
            return;
        Compute = Gfx.Rhi is { } r && r.Device.Caps.Compute && Environment.GetEnvironmentVariable("BDV_OCEAN_CPU") != "1";
        Resolution = Compute ? N : _waves.CpuResolution;
        var opt = new TextureOptions { Srgb = false, Mipmaps = true, Smooth = true, Wrap = TextureWrap.Repeat, Anisotropy = 4 };
        Displacement = Texture.CreateArray("__ocean_disp", Resolution, Resolution, OceanSpectrum.CascadeCount, TextureFormat.RGBA, TexelType.HalfFloat, opt, register: false);
        Derivatives = Texture.CreateArray("__ocean_deriv", Resolution, Resolution, OceanSpectrum.CascadeCount, TextureFormat.RGBA, TexelType.HalfFloat, opt, register: false);
        _mips = 1;
        for (int s = Resolution; s > 1; s >>= 1)
            _mips++;
        // allocate the mip chains now (zeros), so the views below exist
        foreach (var t in new[] { Displacement, Derivatives })
        {
            t.Bind();
            Gfx.Ctx.GenerateMipmap(TextureTarget.Texture2DArray);
        }
        if (!Compute)
        {
            _glDispB = Texture.CreateArray("__ocean_disp_b", Resolution, Resolution, OceanSpectrum.CascadeCount, TextureFormat.RGBA, TexelType.HalfFloat, opt, register: false);
            _glDerivB = Texture.CreateArray("__ocean_deriv_b", Resolution, Resolution, OceanSpectrum.CascadeCount, TextureFormat.RGBA, TexelType.HalfFloat, opt, register: false);
            _glDispC = Texture.CreateArray("__ocean_disp_c", Resolution, Resolution, OceanSpectrum.CascadeCount, TextureFormat.RGBA, TexelType.HalfFloat, opt, register: false);
            _glDerivC = Texture.CreateArray("__ocean_deriv_c", Resolution, Resolution, OceanSpectrum.CascadeCount, TextureFormat.RGBA, TexelType.HalfFloat, opt, register: false);
        }
        if (Compute)
        {
            var rhi = Gfx.Rhi!;
            rhi.AddStorageUsage(Displacement.GlHandle);
            rhi.AddStorageUsage(Derivatives.GlHandle);
            try
            {
                BuildCompute(rhi);
            }
            catch (Exception e)
            {
                Console.Error.WriteLine("[ocean] compute FFT unavailable (" + e.Message.Split('\n')[0] + "): the CPU field is uploaded instead");
                if (Environment.GetEnvironmentVariable("BDV_COMPUTE_VERBOSE") == "1")
                    Console.Error.WriteLine(e);
                Compute = false;
                Displacement.Dispose();
                Derivatives.Dispose();
                Displacement = null!;
                Derivatives = null!;
                Environment.SetEnvironmentVariable("BDV_OCEAN_CPU", "1");
                Ensure();
            }
        }
    }

    // ───────────────────────────── WebGPU compute ─────────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    private struct Params
    {
        public float Tau, Lam, WindCos, WindSin;
        public float FoamDecay, FoamGain, LnK0, LnK1;
        public float RadialN, KGeom, Pad1, Pad2;
        public Vector4 Sizes, KMin, KMax, FoamBias;
    }

    private const string Common = @"
struct P {
  tau: f32, lam: f32, windCos: f32, windSin: f32,
  foamDecay: f32, foamGain: f32, lnK0: f32, lnK1: f32,
  radialN: f32, kGeom: f32, pad1: f32, pad2: f32,
  sizes: vec4f, kmin: vec4f, kmax: vec4f, foamBias: vec4f,
};
const N: u32 = 256u;
const HALF: u32 = 128u;
const PI: f32 = 3.14159265358979;
";

    private const string MainWgsl = Common + @"
@group(0) @binding(0) var<uniform> p: P;
@group(0) @binding(1) var<storage, read> modes: array<vec4f>;
@group(0) @binding(2) var<storage, read> radial: array<vec2f>;
@group(0) @binding(3) var<storage, read_write> spec: array<vec4f>;
@group(0) @binding(4) var<storage, read_write> foam: array<f32>;
@group(0) @binding(5) var dispOut: texture_storage_2d_array<rgba16float, write>;
@group(0) @binding(6) var derivOut: texture_storage_2d_array<rgba16float, write>;

var<workgroup> bufA: array<vec4f, 512>;
var<workgroup> bufB: array<vec4f, 512>;

fn cmul(a: vec2f, b: vec2f) -> vec2f { return vec2f(a.x * b.x - a.y * b.y, a.x * b.y + a.y * b.x); }
fn cmul2(v: vec4f, w: vec2f) -> vec4f { return vec4f(cmul(v.xy, w), cmul(v.zw, w)); }
fn signedIdx(i: u32) -> f32 { return select(f32(i), f32(i) - f32(N), i >= HALF); }

fn radialAt(k: f32) -> vec2f {
  let n = u32(p.radialN);
  let u = (log(k) - p.lnK0) / (p.lnK1 - p.lnK0) * (p.radialN - 1.0);
  if (u <= 0.0) { return radial[0]; }
  if (u >= p.radialN - 1.0) { return radial[n - 1u]; }
  let i = u32(u);
  return mix(radial[i], radial[i + 1u], u - f32(i));
}

fn modeAmp(c: u32, kx: f32, kz: f32, k: f32) -> f32 {
  let r = radialAt(k);
  let dk = 2.0 * PI / p.sizes[c];
  let c2 = max(0.0, 0.5 * (1.0 + (kx * p.windCos + kz * p.windSin) / k));
  return select(0.0, r.x * dk * pow(c2, 0.5 * r.y), c2 > 0.0);
}

// the four packed complex fields of mode (c, x, z) now: (DY + i DX, DZ + i DXDZ), (DYDX + i DYDZ, DXDX + i DZDZ)
fn spectrumAt(c: u32, x: u32, z: u32, o0: ptr<function, vec4f>, o1: ptr<function, vec4f>) {
  let dk = 2.0 * PI / p.sizes[c];
  let kx = signedIdx(x) * dk;
  let kz = signedIdx(z) * dk;
  let k = sqrt(kx * kx + kz * kz);
  if (k <= 0.0 || k < p.kmin[c] || k >= p.kmax[c]) { *o0 = vec4f(0.0); *o1 = vec4f(0.0); return; }
  let base = c * N * N;
  let md = modes[base + z * N + x];
  let mn = modes[base + ((N - z) % N) * N + ((N - x) % N)];
  let a = md.xy * modeAmp(c, kx, kz, k);
  let bm = mn.xy * modeAmp(c, -kx, -kz, k);
  let b = vec2f(bm.x, -bm.y);
  let ph = 2.0 * PI * fract(md.z * p.tau);
  let cs = cos(ph);
  let sn = sin(ph);
  let h = cmul(a, vec2f(cs, -sn)) + cmul(b, vec2f(cs, sn));
  let kxn = kx / k * p.lam;
  let kzn = kz / k * p.lam;
  // the finest cascade's waves beyond what the CPU queries carry shape the normals, never the mesh (sub-metre: the mesh
  // can't draw them anyway), so the drawn surface and the queries share every displacing mode
  let geom = select(1.0, 0.0, c == 2u && k > p.kGeom);
  let g1 = h * (1.0 - kxn) * geom;
  let dz = vec2f(-h.y, h.x) * kzn * geom;
  let dxdz = -h * (kxn * kz);
  let g2 = dz + vec2f(-dxdz.y, dxdz.x);
  let g3 = cmul(vec2f(-kz, kx), h);
  let g4 = -cmul(vec2f(kxn * kx, kzn * kz), h);
  *o0 = vec4f(g1, g2);
  *o1 = vec4f(g3, g4);
}

// inverse radix-2 Stockham over 256 elements (2 vec4 each) in workgroup memory: 8 stages, A → B → … → A
fn fftStage(j: u32, ns: u32, fromA: bool) {
  let k = j & (ns - 1u);
  let ang = PI * f32(k) / f32(ns);
  let w = vec2f(cos(ang), sin(ang));
  let idx = ((j - k) << 1u) + k;
  if (fromA) {
    let a0 = bufA[2u * j]; let a1 = bufA[2u * j + 1u];
    let b0 = cmul2(bufA[2u * (j + HALF)], w); let b1 = cmul2(bufA[2u * (j + HALF) + 1u], w);
    bufB[2u * idx] = a0 + b0; bufB[2u * idx + 1u] = a1 + b1;
    bufB[2u * (idx + ns)] = a0 - b0; bufB[2u * (idx + ns) + 1u] = a1 - b1;
  } else {
    let a0 = bufB[2u * j]; let a1 = bufB[2u * j + 1u];
    let b0 = cmul2(bufB[2u * (j + HALF)], w); let b1 = cmul2(bufB[2u * (j + HALF) + 1u], w);
    bufA[2u * idx] = a0 + b0; bufA[2u * idx + 1u] = a1 + b1;
    bufA[2u * (idx + ns)] = a0 - b0; bufA[2u * (idx + ns) + 1u] = a1 - b1;
  }
}
fn fft256(j: u32) {
  var ns = 1u;
  var fromA = true;
  for (var s = 0u; s < 8u; s = s + 1u) {
    fftStage(j, ns, fromA);
    workgroupBarrier();
    ns = ns << 1u;
    fromA = !fromA;
  }
}

@compute @workgroup_size(128)
fn rows(@builtin(workgroup_id) wg: vec3u, @builtin(local_invocation_index) t: u32) {
  let z = wg.x;
  let c = wg.y;
  for (var e = 0u; e < 2u; e = e + 1u) {
    let x = t + e * HALF;
    var s0: vec4f; var s1: vec4f;
    spectrumAt(c, x, z, &s0, &s1);
    bufA[2u * x] = s0; bufA[2u * x + 1u] = s1;
  }
  workgroupBarrier();
  fft256(t);
  for (var e = 0u; e < 2u; e = e + 1u) {
    let x = t + e * HALF;
    let o = ((c * N + z) * N + x) * 2u;
    spec[o] = bufA[2u * x]; spec[o + 1u] = bufA[2u * x + 1u];
  }
}

@compute @workgroup_size(128)
fn cols(@builtin(workgroup_id) wg: vec3u, @builtin(local_invocation_index) t: u32) {
  let x = wg.x;
  let c = wg.y;
  for (var e = 0u; e < 2u; e = e + 1u) {
    let z = t + e * HALF;
    let o = ((c * N + z) * N + x) * 2u;
    bufA[2u * z] = spec[o]; bufA[2u * z + 1u] = spec[o + 1u];
  }
  workgroupBarrier();
  fft256(t);
  for (var e = 0u; e < 2u; e = e + 1u) {
    let z = t + e * HALF;
    let s0 = bufA[2u * z];
    let s1 = bufA[2u * z + 1u];
    // s0 = (Dy, Dx, Dz, Dxdz), s1 = (Dydx, Dydz, Dxdx, Dzdz)
    let jac = (1.0 + s1.z) * (1.0 + s1.w) - s0.w * s0.w;
    let fi = (c * N + z) * N + x;
    var f = foam[fi] * p.foamDecay;
    f = max(f, clamp((p.foamBias[c] - jac) * p.foamGain, 0.0, 1.0));
    foam[fi] = f;
    textureStore(dispOut, vec2i(i32(x), i32(z)), i32(c), vec4f(s0.y, s0.x, s0.z, f));
    textureStore(derivOut, vec2i(i32(x), i32(z)), i32(c), s1);
  }
}
";

    private const string DownWgsl = @"
@group(0) @binding(0) var srcDisp: texture_2d_array<f32>;
@group(0) @binding(1) var srcDeriv: texture_2d_array<f32>;
@group(0) @binding(2) var dstDisp: texture_storage_2d_array<rgba16float, write>;
@group(0) @binding(3) var dstDeriv: texture_storage_2d_array<rgba16float, write>;
@compute @workgroup_size(8, 8, 1)
fn down(@builtin(global_invocation_id) g: vec3u) {
  let size = textureDimensions(dstDisp);
  if (g.x >= size.x || g.y >= size.y) { return; }
  let s = vec2i(g.xy) * 2;
  let l = i32(g.z);
  let a = textureLoad(srcDisp, s, l, 0) + textureLoad(srcDisp, s + vec2i(1, 0), l, 0) + textureLoad(srcDisp, s + vec2i(0, 1), l, 0) + textureLoad(srcDisp, s + vec2i(1, 1), l, 0);
  let b = textureLoad(srcDeriv, s, l, 0) + textureLoad(srcDeriv, s + vec2i(1, 0), l, 0) + textureLoad(srcDeriv, s + vec2i(0, 1), l, 0) + textureLoad(srcDeriv, s + vec2i(1, 1), l, 0);
  textureStore(dstDisp, vec2i(g.xy), l, a * 0.25);
  textureStore(dstDeriv, vec2i(g.xy), l, b * 0.25);
}
";

    private unsafe void BuildCompute(RhiGl rhi)
    {
        var d = rhi.Device;
        _bglMain = d.CreateBindGroupLayout(new BindGroupLayoutDesc
        {
            Entries = new[]
            {
                BindGroupLayoutEntry.Uniform(0, ShaderStage.Compute),
                BindGroupLayoutEntry.Storage(1, ShaderStage.Compute, readOnly: true),
                BindGroupLayoutEntry.Storage(2, ShaderStage.Compute, readOnly: true),
                BindGroupLayoutEntry.Storage(3, ShaderStage.Compute, readOnly: false),
                BindGroupLayoutEntry.Storage(4, ShaderStage.Compute, readOnly: false),
                new BindGroupLayoutEntry { Binding = 5, Visibility = ShaderStage.Compute, Kind = BindingKind.StorageTexture, StorageFormat = GpuFormat.Rgba16Float, ViewDimension = TextureDimension.D2Array },
                new BindGroupLayoutEntry { Binding = 6, Visibility = ShaderStage.Compute, Kind = BindingKind.StorageTexture, StorageFormat = GpuFormat.Rgba16Float, ViewDimension = TextureDimension.D2Array },
            },
            Label = "ocean.fft",
        });
        var main = d.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Compute, Wgsl = MainWgsl, EntryPoint = "rows", Label = "ocean.fft" });
        var mainC = d.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Compute, Wgsl = MainWgsl, EntryPoint = "cols", Label = "ocean.fft.cols" });
        var layout = d.CreatePipelineLayout(_bglMain);
        _rows = d.CreateComputePipeline(new ComputePipelineDesc { Layout = layout, Module = main, Label = "ocean.rows" });
        _cols = d.CreateComputePipeline(new ComputePipelineDesc { Layout = layout, Module = mainC, Label = "ocean.cols" });
        _bglDown = d.CreateBindGroupLayout(new BindGroupLayoutDesc
        {
            Entries = new[]
            {
                BindGroupLayoutEntry.Texture(0, ShaderStage.Compute, TextureSampleType.UnfilterableFloat, TextureDimension.D2Array),
                BindGroupLayoutEntry.Texture(1, ShaderStage.Compute, TextureSampleType.UnfilterableFloat, TextureDimension.D2Array),
                new BindGroupLayoutEntry { Binding = 2, Visibility = ShaderStage.Compute, Kind = BindingKind.StorageTexture, StorageFormat = GpuFormat.Rgba16Float, ViewDimension = TextureDimension.D2Array },
                new BindGroupLayoutEntry { Binding = 3, Visibility = ShaderStage.Compute, Kind = BindingKind.StorageTexture, StorageFormat = GpuFormat.Rgba16Float, ViewDimension = TextureDimension.D2Array },
            },
            Label = "ocean.down",
        });
        var down = d.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Compute, Wgsl = DownWgsl, EntryPoint = "down", Label = "ocean.down" });
        _down = d.CreateComputePipeline(new ComputePipelineDesc { Layout = d.CreatePipelineLayout(_bglDown), Module = down, Label = "ocean.down" });

        int C = OceanSpectrum.CascadeCount;
        _uniforms = d.CreateBuffer(new BufferDesc((ulong)sizeof(Params), BufferUsage.Uniform | BufferUsage.CopyDst, "ocean.params"));
        _modes = d.CreateBuffer(new BufferDesc((ulong)(C * N * N * 16), BufferUsage.Storage | BufferUsage.CopyDst, "ocean.modes"));
        _radial = d.CreateBuffer(new BufferDesc((ulong)(OceanSpectrum.RadialCount * 8), BufferUsage.Storage | BufferUsage.CopyDst, "ocean.radial"));
        _spec = d.CreateBuffer(new BufferDesc((ulong)(C * N * N * 32), BufferUsage.Storage, "ocean.spec"));
        _foam = d.CreateBuffer(new BufferDesc((ulong)(C * N * N * 4), BufferUsage.Storage | BufferUsage.CopyDst, "ocean.foam"));
        rhi.Upload(_modes, 0, MemoryMarshal.AsBytes(_waves.Spectrum.ModeTable().AsSpan()));
        rhi.Upload(_foam, 0, new byte[C * N * N * 4]);
    }

    private readonly float[] _radialBytes = new float[OceanSpectrum.RadialCount * 2];

    /// <summary>Record this frame's cascades (time = the waves' clock) — call before the frame renders.</summary>
    public void Update(float dt)
    {
        Ensure();
        if (_failed || Displacement == null)
            return;
        if (!Compute)
        {
            UpdateGl(dt);
            return;
        }
        var rhi = Gfx.Rhi!;
        if (!RefreshGroups(rhi))
            return;
        if (_radialVersion != _waves.AppliedVersion)
        {
            var a = _waves.RadialAmplitude;
            var s = _waves.RadialSpread;
            for (int i = 0; i < OceanSpectrum.RadialCount; i++)
            {
                _radialBytes[i * 2] = a[i];
                _radialBytes[i * 2 + 1] = s[i];
            }
            rhi.Upload(_radial!, 0, MemoryMarshal.AsBytes(_radialBytes.AsSpan()));
            _radialVersion = _waves.AppliedVersion;
        }
        var pr = _waves.AppliedParams;
        double tau = _waves.Time / OceanSpectrum.RepeatPeriod;
        tau -= Math.Floor(tau);
        var prm = new Params
        {
            Tau = (float)tau,
            Lam = (float)pr.Chop,
            WindCos = (float)pr.WindCos,
            WindSin = (float)pr.WindSin,
            FoamDecay = MathF.Exp(-Math.Max(dt, 0f) / Math.Max(0.05f, FoamLife)),
            FoamGain = FoamGain,
            LnK0 = (float)Math.Log(OceanSpectrum.RadialK0),
            LnK1 = (float)Math.Log(OceanSpectrum.RadialK1),
            RadialN = OceanSpectrum.RadialCount,
            KGeom = (float)OceanSpectrum.CpuKMax(2, _waves.CpuResolution, _waves.CpuBand),
            Sizes = new Vector4(OceanSpectrum.Sizes[0], OceanSpectrum.Sizes[1], OceanSpectrum.Sizes[2], 0),
            KMin = new Vector4(OceanSpectrum.KMin[0], OceanSpectrum.KMin[1], OceanSpectrum.KMin[2], 0),
            KMax = new Vector4(OceanSpectrum.KMax(0), OceanSpectrum.KMax(1), OceanSpectrum.KMax(2), 0),
            FoamBias = new Vector4(FoamBias, 0),
        };
        rhi.Upload(_uniforms!, 0, MemoryMarshal.AsBytes(new ReadOnlySpan<Params>(in prm)));
        rhi.MarkTextureUsed(Displacement.GlHandle);
        rhi.MarkTextureUsed(Derivatives.GlHandle);
        if (TimeGpu)
            Timer.Begin();
        if (Rhi.RhiGl.PassLabels)
            rhi.SetPassLabel("ocean: FFT compute");   // BDV_GPU_PASSES (diagnostics)
        var cp = rhi.BeginComputePass(null!);   // (unlabelled: a labelled pass allocates a UTF-8 scratch per frame in the RHI)
        cp.SetPipeline(_rows!);
        cp.SetBindGroup(0, _groupMain!);
        cp.Dispatch(N, OceanSpectrum.CascadeCount);
        cp.SetPipeline(_cols!);
        cp.SetBindGroup(0, _groupMain!);
        cp.Dispatch(N, OceanSpectrum.CascadeCount);
        cp.SetPipeline(_down!);
        for (int l = 1; l < _mips; l++)
        {
            int s = Math.Max(1, N >> l);
            cp.SetBindGroup(0, _groupDown[l]!);
            cp.Dispatch((s + 7) / 8, (s + 7) / 8, OceanSpectrum.CascadeCount);
        }
        cp.End();
        if (TimeGpu)
            Timer.End();
    }

    /// <summary>(Re)build the bind groups when the textures' GPU images changed (storage usage, a device reset).</summary>
    private bool RefreshGroups(RhiGl rhi)
    {
        var td = rhi.TextureOf(Displacement.GlHandle);
        var tv = rhi.TextureOf(Derivatives.GlHandle);
        if (td == null || tv == null || (td.Usage & TextureUsage.Storage) == 0 || (tv.Usage & TextureUsage.Storage) == 0)
        {
            if (!_warned)
            {
                Console.Error.WriteLine("[ocean] cascade textures have no storage usage: compute FFT skipped");
                _warned = true;
            }
            return false;
        }
        if (ReferenceEquals(td, _gDisp) && ReferenceEquals(tv, _gDeriv) && _groupMain != null)
            return true;
        var d = rhi.Device;
        int C = OceanSpectrum.CascadeCount;
        _gDisp = td;
        _gDeriv = tv;
        _vDisp0 = td.CreateView(TextureDimension.D2Array, 0, 1, 0, C);
        _vDeriv0 = tv.CreateView(TextureDimension.D2Array, 0, 1, 0, C);
        _groupMain = d.CreateBindGroup(new BindGroupDesc
        {
            Layout = _bglMain!,
            Entries = new[]
            {
                BindGroupEntry.Buf(0, _uniforms!), BindGroupEntry.Buf(1, _modes!), BindGroupEntry.Buf(2, _radial!),
                BindGroupEntry.Buf(3, _spec!), BindGroupEntry.Buf(4, _foam!), BindGroupEntry.Tex(5, _vDisp0), BindGroupEntry.Tex(6, _vDeriv0),
            },
            Label = "ocean.fft",
        });
        _mips = Math.Min(_mips, Math.Min(td.MipLevels, tv.MipLevels));
        for (int l = 1; l < _mips; l++)
        {
            var sD = td.CreateView(TextureDimension.D2Array, l - 1, 1, 0, C);
            var sV = tv.CreateView(TextureDimension.D2Array, l - 1, 1, 0, C);
            var dD = td.CreateView(TextureDimension.D2Array, l, 1, 0, C);
            var dV = tv.CreateView(TextureDimension.D2Array, l, 1, 0, C);
            _groupDown[l] = d.CreateBindGroup(new BindGroupDesc
            {
                Layout = _bglDown!,
                Entries = new[] { BindGroupEntry.Tex(0, sD), BindGroupEntry.Tex(1, sV), BindGroupEntry.Tex(2, dD), BindGroupEntry.Tex(3, dV) },
                Label = "ocean.down" + l,
            });
        }
        return true;
    }
    private bool _warned;

    // ───────────────────────────── GL: the CPU field ─────────────────────────────

    private void UpdateGl(float dt)
    {
        int M = Resolution, C = OceanSpectrum.CascadeCount;
        if (_glDispC0 == null)
        {
            _glDispC0 = new float[C][];
            _glDerivC0 = new float[C][];
            _glScratchC = new float[C][];
            _glFoam = new float[C * M * M];
            _glDispH = new Half[C][];
            _glDerivH = new Half[C][];
            for (int c = 0; c < C; c++)
            {
                _glDispC0[c] = new float[M * M * 4];
                _glDerivC0[c] = new float[M * M * 4];
                _glScratchC[c] = new float[M * M * 8];
                _glDispH[c] = new Half[M * M * 4];
                _glDerivH[c] = new Half[M * M * 4];
            }
            _glPrep = PrepCascades;
        }
        if (_waves.Evaluations == 0)
            return;
        // write the set the previous frame did not draw with, then show it
        // a ring of three sets: a GPU-bound frame loop runs two frames ahead, and the set written now must not be one still read
        if (_glDispB != null && _glDispC != null)
        {
            (Displacement, _glDispB, _glDispC) = (_glDispB, _glDispC, Displacement);
            (Derivatives, _glDerivB, _glDerivC) = (_glDerivB!, _glDerivC!, Derivatives);
        }
        long u0 = System.Diagnostics.Stopwatch.GetTimestamp();
        _glDecay = MathF.Exp(-Math.Max(dt, 0f) / Math.Max(0.05f, FoamLife));
        _glTimeNow = _waves.Time;
        _glOk = 0;
        // [wyrdmark-ocean] the three cascades' fields prepared in parallel on the job workers (one cascade per chunk; the main
        // thread takes one), then uploaded through pixel-unpack buffers — the main thread's share is a third of the prep
        Jobs.For(C * 64, 64, _glPrep!);
        if (Volatile.Read(ref _glOk) != C)
            return;
        for (int c = 0; c < C; c++)
        {
            // half floats (the arrays' own format: the driver converts nothing on the main thread) through pixel-unpack buffers
            Displacement.UpdateLayerHalf(c, 0, 0, M, M, _glDispH![c], false, streamed: true);
            Derivatives.UpdateLayerHalf(c, 0, 0, M, M, _glDerivH![c], false, streamed: true);
        }
        GlTime = _glTimeNow;
        long u1 = System.Diagnostics.Stopwatch.GetTimestamp();
        Displacement.GenerateMipmaps();
        Derivatives.GenerateMipmaps();
        long u2 = System.Diagnostics.Stopwatch.GetTimestamp();
        GlUploadMs = (u1 - u0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        GlMipMs = (u2 - u1) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
    }

    private float[][]? _glDispC0, _glDerivC0, _glScratchC;
    private Half[][]? _glDispH, _glDerivH;
    private Action<int, int>? _glPrep;
    private float _glDecay;
    private double _glTimeNow;
    private int _glOk;

    /// <summary>Job body: cascades [a/64, b/64) — the CPU field extrapolated to the frame's time, its derivatives, the foam.</summary>
    private void PrepCascades(int a, int b)
    {
        int M = Resolution;
        for (int c = a / 64; c < (b + 63) / 64 && c < OceanSpectrum.CascadeCount; c++)
        {
            var disp = _glDispC0![c];
            var deriv = _glDerivC0![c];
            if (!_waves.CopyRenderGrid(c, disp, deriv, _glTimeNow, _glScratchC![c]))
                continue;
            var foam = _glFoam!.AsSpan(c * M * M, M * M);
            float bias = c == 0 ? FoamBias.X : c == 1 ? FoamBias.Y : FoamBias.Z, decay = _glDecay;
            for (int i = 0; i < M * M; i++)
            {
                float jac = disp[i * 4 + 3];   // CopyRenderGrid leaves the Jacobian in w
                float f = MathF.Max(foam[i] * decay, Math.Clamp((bias - jac) * FoamGain, 0f, 1f));
                foam[i] = f;
                disp[i * 4 + 3] = f;
            }
            if (KeepLast)
                disp.AsSpan().CopyTo(GlLast[c] ??= new float[disp.Length]);
            var dh = _glDispH![c];
            var gh = _glDerivH![c];
            for (int i = 0; i < disp.Length; i++)
            {
                dh[i] = (Half)disp[i];
                gh[i] = (Half)deriv[i];
            }
            Interlocked.Increment(ref _glOk);
        }
    }

    /// <summary>[gate] Keep a copy of the last uploaded GL field per cascade (<see cref="GlLast"/>: the verify reads it).</summary>
    internal static bool KeepLast = true;

    /// <summary>[stats] GL: main-thread ms of the field upload (incl. the CPU-side prep) and of the mip rebuild, last frame.</summary>
    public double GlUploadMs, GlMipMs;

    public void Dispose()
    {
        Displacement?.Dispose();
        Derivatives?.Dispose();
        _glDispB?.Dispose();
        _glDerivB?.Dispose();
        _glDispC?.Dispose();
        _glDerivC?.Dispose();
        if (Gfx.Rhi is { } rhi)
        {
            if (_uniforms != null)
                rhi.Bury(_uniforms);
            if (_modes != null)
                rhi.Bury(_modes);
            if (_radial != null)
                rhi.Bury(_radial);
            if (_spec != null)
                rhi.Bury(_spec);
            if (_foam != null)
                rhi.Bury(_foam);
        }
    }
}
