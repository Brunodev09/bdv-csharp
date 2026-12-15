// [wyrdmark-ocean] Interactive water around the camera: wakes, splashes, swimmers — iWave (Tessendorf 2004) in compute.
using System.Numerics;
using System.Runtime.InteropServices;
using BdvEngine.Rhi;

namespace BdvEngine;

/// <summary>
/// [wyrdmark-ocean] A camera-following field of small waves the world makes: hulls, oars, swimmers, splashes. iWave: the
/// vertical-derivative operator √(−∇²) as a 13×13 convolution, so the field disperses like deep water (ω² = g k) — a moving
/// hull leaves a true Kelvin wake (the 19.5° V with its curved transverse waves), not the Mach cone a plain wave equation
/// gives. Plus a foam layer: injected by the sources, spreading a little, fading over seconds. 512² texels over
/// <see cref="Size"/> m, recentred on the camera in whole texels (the state is shifted, never resampled).
/// <para>WebGPU: one compute pass per frame (sim steps at 60 Hz from workgroup-memory tiles + an output kernel writing
/// (height, ∂h/∂x, ∂h/∂z, foam) Rgba16f for the surface). OpenGL: off (no compute); the CPU queries never include it
/// (it is visual: centimetre ripples).</para>
/// </summary>
internal sealed class OceanInteraction : IDisposable
{
    public const int N = 512;
    public const int MaxSources = 48;
    public float Size = 192f;
    public bool Enabled = true;
    /// <summary>Damping (1/s) and foam lifetime (s).</summary>
    public float Damping = 0.35f, FoamLife = 6f;
    public bool Active
    {
        get; private set;
    }
    public Texture? Texture
    {
        get; private set;
    }
    /// <summary>(x0, z0, size, on) for the surface shader.</summary>
    public Vector4 Transform;
    public long Steps;

    private readonly Vector4[] _srcA = new Vector4[MaxSources], _srcB = new Vector4[MaxSources];
    private int _nSrc;
    private int _ox, _oz;          // texel origin (world texel index of texel 0)
    private bool _first = true, _failed;
    private double _acc;
    private int _ping;

    private GpuComputePipeline? _step, _out;
    private GpuBindGroupLayout? _bgl;
    private GpuBuffer? _uni, _kernel, _stA, _stB;
    private readonly GpuBindGroup?[] _groups = new GpuBindGroup?[2];
    private GpuTexture? _gTex;

    // ── sources ──
    /// <summary>Disturb the water along segment a→b (radius m): <paramref name="imp"/> = height impulse (m, negative pushes
    /// down), <paramref name="foam"/> 0..1.</summary>
    public void Splat(Vector2 a, Vector2 b, float radius, float imp, float foam)
    {
        if (!Enabled)
            return;
        float half = Size * 0.5f, cx = (_ox + N / 2) * Texel, cz = (_oz + N / 2) * Texel;
        if (MathF.Abs(a.X - cx) > half * 1.1f || MathF.Abs(a.Y - cz) > half * 1.1f)
            return;
        if (_nSrc >= MaxSources)
        {
            int wi = 0;
            for (int i = 1; i < _nSrc; i++)
            if (MathF.Abs(_srcB[i].Y) + _srcB[i].Z < MathF.Abs(_srcB[wi].Y) + _srcB[wi].Z)
                wi = i;
            if (MathF.Abs(imp) + foam < MathF.Abs(_srcB[wi].Y) + _srcB[wi].Z)
                return;
            _srcA[wi] = new Vector4(a, b.X, b.Y);
            _srcB[wi] = new Vector4(radius, imp, foam, 0);
            return;
        }
        _srcA[_nSrc] = new Vector4(a, b.X, b.Y);
        _srcB[_nSrc] = new Vector4(radius, imp, foam, 0);
        _nSrc++;
    }
    private float Texel => Size / N;

    public void Ripple(Vector3 p, float strength, float radius) => Splat(new(p.X, p.Z), new(p.X, p.Z), radius, -0.04f * strength, MathF.Min(1, 0.25f * strength));
    public void Splash(Vector3 p, float radius, float strength)
    {
        Splat(new(p.X, p.Z), new(p.X, p.Z), radius, -0.25f * strength, 0.9f);
        Splat(new(p.X, p.Z), new(p.X, p.Z), radius * 2.4f, 0.05f * strength, 0.4f);
    }
    /// <summary>A hull this frame: the displaced water under it (the Kelvin wake's source), a bow wave, foam along the sides and
    /// a churned stern trail.</summary>
    public void Wake(Vector3 bow, Vector3 heading, float speed, float beam)
    {
        if (speed < 0.2f)
            return;
        var d = Vector2.Normalize(new Vector2(heading.X, heading.Z));
        var side = new Vector2(-d.Y, d.X);
        var b = new Vector2(bow.X, bow.Z);
        float len = beam * 3.6f, s = MathF.Min(1f, speed / 6f);
        // the hull pushes the water down along its length (pressure source moving with it)
        Splat(b - d * len * 0.15f, b - d * len * 0.85f, beam * 0.55f, -0.09f * s, 0f);
        // bow wave: water heaped and thrown aside
        Splat(b + side * beam * 0.2f, b - side * beam * 0.2f, beam * 0.45f, 0.06f * s, 0.55f * s);
        // foam along the sides and the churned stern
        Splat(b - d * len * 0.1f + side * beam * 0.5f, b - d * len * 0.9f + side * beam * 0.55f, beam * 0.22f, 0f, 0.35f * s);
        Splat(b - d * len * 0.1f - side * beam * 0.5f, b - d * len * 0.9f - side * beam * 0.55f, beam * 0.22f, 0f, 0.35f * s);
        Splat(b - d * len, b - d * len * 1.15f, beam * 0.45f, -0.01f * s, 0.9f * s);
    }

    // ── simulation ──
    [StructLayout(LayoutKind.Sequential)]
    private struct Params
    {
        public int ShiftX, ShiftZ, NSrc, Clear;
        public float A, B, C, FoamDecay;    // h' = h·A − hprev·B − (G∗h)·C
        public Vector4 Origin;              // world x0, z0, texel size, 0
        public Vector4 Edge;                // absorbing border width (texels), 0, 0, 0
    }

    private const string Wgsl = @"
struct P { shiftX: i32, shiftZ: i32, nSrc: i32, clear: i32, a: f32, b: f32, c: f32, foamDecay: f32, origin: vec4f, edge: vec4f, };
const N: i32 = 512;
const R: i32 = 6;
@group(0) @binding(0) var<uniform> p: P;
@group(0) @binding(1) var<storage, read> kern: array<vec4f, 43>;
@group(0) @binding(2) var<storage, read> src: array<vec4f>;
@group(0) @binding(3) var<storage, read_write> dst: array<vec4f>;
@group(0) @binding(4) var<uniform> srcs: array<vec4f, 96>;
@group(0) @binding(5) var outTex: texture_storage_2d<rgba16float, write>;

var<workgroup> tile: array<f32, 784>;   // (16 + 2R)²

fn at(x: i32, z: i32) -> vec4f {
  if (x < 0 || z < 0 || x >= N || z >= N) { return vec4f(0.0); }
  return src[z * N + x];
}
fn kw(i: i32) -> f32 { return kern[i / 4][i % 4]; }

@compute @workgroup_size(16, 16, 1)
fn step(@builtin(global_invocation_id) g: vec3u, @builtin(local_invocation_id) l: vec3u, @builtin(workgroup_id) wg: vec3u) {
  let base = vec2i(wg.xy) * 16 - vec2i(R);
  let li = i32(l.y) * 16 + i32(l.x);
  for (var i = li; i < 784; i = i + 256) {
    let tx = i % 28; let tz = i / 28;
    let q = base + vec2i(tx, tz);
    tile[i] = at(q.x + p.shiftX, q.y + p.shiftZ).x;
  }
  workgroupBarrier();
  let x = i32(g.x); let z = i32(g.y);
  if (p.clear != 0) { dst[z * N + x] = vec4f(0.0); return; }
  let s = at(x + p.shiftX, z + p.shiftZ);
  // vertical derivative: G ∗ h
  var vd = 0.0;
  let cx = i32(l.x) + R; let cz = i32(l.y) + R;
  for (var j = -R; j <= R; j = j + 1) {
    for (var i = -R; i <= R; i = i + 1) {
      vd = vd + kw((j + R) * 13 + (i + R)) * tile[(cz + j) * 28 + (cx + i)];
    }
  }
  var h = s.x * p.a - s.y * p.b - vd * p.c;
  // foam: decay, spread a little to the neighbours
  let fa = (at(x + 1 + p.shiftX, z + p.shiftZ).z + at(x - 1 + p.shiftX, z + p.shiftZ).z + at(x + p.shiftX, z + 1 + p.shiftZ).z + at(x + p.shiftX, z - 1 + p.shiftZ).z) * 0.25;
  var foam = mix(s.z, fa, 0.06) * p.foamDecay;   // a slow diffusion: foam drifts apart a little as it ages
  // sources (capsules)
  let w = p.origin.xy + (vec2f(f32(x), f32(z)) + 0.5) * p.origin.z;
  for (var k = 0; k < p.nSrc; k = k + 1) {
    let a = srcs[k * 2]; let b = srcs[k * 2 + 1];
    let pa = w - a.xy; let ba = a.zw - a.xy;
    let t = clamp(dot(pa, ba) / max(dot(ba, ba), 1e-6), 0.0, 1.0);
    let d = length(pa - ba * t);
    if (d < b.x) {
      let q = d / b.x; var ks = 1.0 - q * q; ks = ks * ks;
      h = h + b.y * ks * 0.5;
      foam = min(max(foam, b.z * ks) + b.z * ks * 0.02, 1.3);
    }
  }
  // absorbing border
  let e = min(vec2f(f32(x), f32(z)), vec2f(f32(N - 1 - x), f32(N - 1 - z))) / p.edge.x;
  let edge = clamp(min(e.x, e.y), 0.0, 1.0);
  h = clamp(h * mix(0.92, 1.0, edge), -2.0, 2.0);
  dst[z * N + x] = vec4f(h, s.x * mix(0.92, 1.0, edge), foam * mix(0.95, 1.0, edge), 0.0);
}

@compute @workgroup_size(16, 16, 1)
fn outp(@builtin(global_invocation_id) g: vec3u) {
  let x = i32(g.x); let z = i32(g.y);
  let c = dst[z * N + x];
  let hx = (dst[z * N + min(x + 1, N - 1)].x - dst[z * N + max(x - 1, 0)].x) / (2.0 * p.origin.z);
  let hz = (dst[min(z + 1, N - 1) * N + x].x - dst[max(z - 1, 0) * N + x].x) / (2.0 * p.origin.z);
  textureStore(outTex, vec2i(x, z), vec4f(c.x, hx, hz, c.z));
}
";

    public void Update(float dt, Vector3 camera, float seaLevel)
    {
        Active = false;
        if (!Enabled || _failed)
        {
            _nSrc = 0;
            return;
        }
        if (Gfx.Rhi is not { } rhi || !rhi.Device.Caps.Compute)
        {
            UpdateFragment(dt, camera, seaLevel);
            return;
        }
        if (camera.Y - seaLevel > 150f)
        {
            _nSrc = 0;
            return;
        }
        try
        {
            Ensure(rhi);
        }
        catch (Exception e) { _failed = true; Console.Error.WriteLine("[ocean] interaction field unavailable: " + e.Message.Split('\n')[0]); return; }
        var gt = rhi.TextureOf(Texture!.GlHandle);
        if (gt == null || (gt.Usage & TextureUsage.Storage) == 0)
            return;
        if (!ReferenceEquals(gt, _gTex))
        {
            _gTex = gt;
            _groups[0] = _groups[1] = null;
        }
        int nox = (int)MathF.Floor(camera.X / Texel) - N / 2, noz = (int)MathF.Floor(camera.Z / Texel) - N / 2;
        int sx = nox - _ox, sz = noz - _oz;
        bool clear = _first || Math.Abs(sx) >= N || Math.Abs(sz) >= N;
        if (clear)
        {
            sx = 0;
            sz = 0;
            _first = false;
        }
        _ox = nox;
        _oz = noz;
        _acc = Math.Min(_acc + dt, 2 / 60.0);
        int steps = 0;
        var cp = (GpuComputePass?)null;
        while ((_acc >= 1 / 60.0 || clear) && steps < 2)   // ≤ 2: each step of a frame owns one of the two uniform buffers
        {
            _acc = Math.Max(0, _acc - 1 / 60.0);
            Step(rhi, ref cp, steps == 0 ? sx : 0, steps == 0 ? sz : 0, steps == 0 ? _nSrc : 0, clear);
            clear = false;
            steps++;
        }
        if (steps > 0)
        {
            _nSrc = 0;
            cp!.SetPipeline(_out!);
            cp.SetBindGroup(0, Group(rhi, _ping ^ 1));   // the last step wrote buffer (_ping ^ 1)
            cp.Dispatch(N / 16, N / 16);
            cp.End();
        }
        Active = true;
        Transform = new Vector4(_ox * Texel, _oz * Texel, Size, 1);
    }

    private readonly Params[] _p = new Params[1];
    private readonly Vector4[] _srcBuf = new Vector4[MaxSources * 2];

    private void Step(RhiGl rhi, ref GpuComputePass? cp, int sx, int sz, int nsrc, bool clear)
    {
        float dt = 1 / 60f, alpha = Damping, g = 9.81f / Texel;   // gravity in texels / s²
        float den = 1 + alpha * dt;
        _p[0] = new Params
        {
            ShiftX = sx,
            ShiftZ = sz,
            NSrc = nsrc,
            Clear = clear ? 1 : 0,
            A = (2 - alpha * dt) / den,
            B = 1 / den,
            C = g * dt * dt / den,
            FoamDecay = MathF.Exp(-dt / FoamLife),
            Origin = new Vector4(_ox * Texel, _oz * Texel, Texel, 0),
            Edge = new Vector4(24, 0, 0, 0),
        };
        for (int i = 0; i < nsrc; i++)
        {
            _srcBuf[i * 2] = _srcA[i];
            _srcBuf[i * 2 + 1] = _srcB[i];
        }
        // uniforms must differ per step inside one pass: one small uniform buffer per ping-pong direction
        var u = _ping == 0 ? _uni! : _uniB!;
        rhi.Upload(u, 0, MemoryMarshal.AsBytes(_p.AsSpan()));
        if (nsrc > 0)
            rhi.Upload(_srcU!, 0, MemoryMarshal.AsBytes(_srcBuf.AsSpan(0, MaxSources * 2)));
        if (cp == null && Rhi.RhiGl.PassLabels)
            rhi.SetPassLabel("ocean: wake compute");   // BDV_GPU_PASSES (diagnostics)
        cp ??= rhi.BeginComputePass(null!);   // (unlabelled: see OceanGpu)
        cp.SetPipeline(_step!);
        cp.SetBindGroup(0, Group(rhi, _ping));
        cp.Dispatch(N / 16, N / 16);
        _ping ^= 1;
        Steps++;
    }

    private GpuBuffer? _uniB, _srcU;

    /// <summary>Bind group reading buffer <paramref name="from"/> and writing the other one.</summary>
    private GpuBindGroup Group(RhiGl rhi, int from)
    {
        if (_groups[from] is { } g)
            return g;
        var view = _gTex!.CreateView(TextureDimension.D2, 0, 1, 0, 1);
        return _groups[from] = rhi.Device.CreateBindGroup(new BindGroupDesc
        {
            Layout = _bgl!,
            Entries = new[]
            {
                BindGroupEntry.Buf(0, from == 0 ? _uni! : _uniB!), BindGroupEntry.Buf(1, _kernel!),
                BindGroupEntry.Buf(2, from == 0 ? _stA! : _stB!), BindGroupEntry.Buf(3, from == 0 ? _stB! : _stA!),
                BindGroupEntry.Buf(4, _srcU!), BindGroupEntry.Tex(5, view),
            },
            Label = "ocean.iwave",
        });
    }

    private unsafe void Ensure(RhiGl rhi)
    {
        if (_step != null)
            return;
        var d = rhi.Device;
        Texture = Texture.CreateData("__ocean_dyn", N, N, new float[N * N * 4], TextureFormat.RGBA, halfFloat: true,
            new TextureOptions { Srgb = false, Mipmaps = false, Smooth = true, Wrap = TextureWrap.Clamp, Anisotropy = 1 }, register: false);
        rhi.AddStorageUsage(Texture.GlHandle);
        _bgl = d.CreateBindGroupLayout(new BindGroupLayoutDesc
        {
            Entries = new[]
            {
                BindGroupLayoutEntry.Uniform(0, ShaderStage.Compute),
                BindGroupLayoutEntry.Storage(1, ShaderStage.Compute, readOnly: true),
                BindGroupLayoutEntry.Storage(2, ShaderStage.Compute, readOnly: true),
                BindGroupLayoutEntry.Storage(3, ShaderStage.Compute, readOnly: false),
                BindGroupLayoutEntry.Uniform(4, ShaderStage.Compute),
                new BindGroupLayoutEntry { Binding = 5, Visibility = ShaderStage.Compute, Kind = BindingKind.StorageTexture, StorageFormat = GpuFormat.Rgba16Float, ViewDimension = TextureDimension.D2 },
            },
            Label = "ocean.iwave",
        });
        var layout = d.CreatePipelineLayout(_bgl);
        _step = d.CreateComputePipeline(new ComputePipelineDesc { Layout = layout, Module = d.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Compute, Wgsl = Wgsl, EntryPoint = "step", Label = "ocean.iwave.step" }), Label = "ocean.iwave.step" });
        _out = d.CreateComputePipeline(new ComputePipelineDesc { Layout = layout, Module = d.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Compute, Wgsl = Wgsl, EntryPoint = "outp", Label = "ocean.iwave.out" }), Label = "ocean.iwave.out" });
        _uni = d.CreateBuffer(new BufferDesc((ulong)sizeof(Params), BufferUsage.Uniform | BufferUsage.CopyDst, "ocean.iwave.p0"));
        _uniB = d.CreateBuffer(new BufferDesc((ulong)sizeof(Params), BufferUsage.Uniform | BufferUsage.CopyDst, "ocean.iwave.p1"));
        _srcU = d.CreateBuffer(new BufferDesc((ulong)(MaxSources * 2 * 16), BufferUsage.Uniform | BufferUsage.CopyDst, "ocean.iwave.src"));
        _stA = d.CreateBuffer(new BufferDesc((ulong)(N * N * 16), BufferUsage.Storage | BufferUsage.CopyDst, "ocean.iwave.a"));
        _stB = d.CreateBuffer(new BufferDesc((ulong)(N * N * 16), BufferUsage.Storage | BufferUsage.CopyDst, "ocean.iwave.b"));
        _kernel = d.CreateBuffer(new BufferDesc(43 * 16, BufferUsage.Storage | BufferUsage.CopyDst, "ocean.iwave.kernel"));
        rhi.Upload(_kernel, 0, MemoryMarshal.AsBytes(Kernel().AsSpan()));
        rhi.Upload(_srcU, 0, new byte[MaxSources * 2 * 16]);
    }

    /// <summary>iWave's vertical-derivative kernel G(r) = Σ q² e^{−σq²} J0(q r) / G0 (13×13, r in texels).</summary>
    private static float[] Kernel()
    {
        const int P = 6;
        const double dq = 0.001, sigma = 1.0;
        const int nq = 10000;
        double G0 = 0;
        for (int n = 1; n <= nq; n++)
        {
            double q = n * dq;
            G0 += q * q * Math.Exp(-sigma * q * q);
        }
        var k = new float[43 * 4];
        for (int j = -P; j <= P; j++)
            for (int i = -P; i <= P; i++)
            {
                double r = Math.Sqrt(i * i + j * j), s = 0;
                for (int n = 1; n <= nq; n++)
                {
                    double q = n * dq;
                    s += q * q * Math.Exp(-sigma * q * q) * BesselJ0(q * r);
                }
                k[(j + P) * 13 + (i + P)] = (float)(s / G0);
            }
        return k;
    }

    private static double BesselJ0(double x)
    {
        double ax = Math.Abs(x);
        if (ax < 8.0)
        {
            double y = x * x;
            double a1 = 57568490574.0 + y * (-13362590354.0 + y * (651619640.7 + y * (-11214424.18 + y * (77392.33017 + y * (-184.9052456)))));
            double a2 = 57568490411.0 + y * (1029532985.0 + y * (9494680.718 + y * (59272.64853 + y * (267.8532712 + y))));
            return a1 / a2;
        }
        double z = 8.0 / ax, y2 = z * z, xx = ax - 0.785398164;
        double b1 = 1.0 + y2 * (-0.1098628627e-2 + y2 * (0.2734510407e-4 + y2 * (-0.2073370639e-5 + y2 * 0.2093887211e-6)));
        double b2 = -0.1562499995e-1 + y2 * (0.1430488765e-3 + y2 * (-0.6911147651e-5 + y2 * (0.7621095161e-6 - y2 * 0.934935152e-7)));
        return Math.Sqrt(0.636619772 / ax) * (Math.Cos(xx) * b1 - z * Math.Sin(xx) * b2);
    }

    // ───────────────────────────── OpenGL: the same iWave in fragment passes ─────────────────────────────

    private RenderTarget? _fA, _fB, _fOut;
    private FullscreenPass? _fStep, _fOutPass;
    private Texture? _fKern, _fSrc;
    private readonly float[] _fSrcData = new float[MaxSources * 2 * 4];

    private const string FragStep = @"
in vec2 v_uv; out vec4 fragColor;
uniform sampler2D u_prev;    // state (h, h previous, foam, 0)
uniform sampler2D u_kern;    // 13×13 vertical-derivative kernel (r)
uniform sampler2D u_src;     // sources: row 0 (a.xz, b.xz), row 1 (radius, impulse, foam, 0)
uniform vec4 u_shift;        // texel shift x, z, sources, clear
uniform vec4 u_abc;          // h' = h·a − hprev·b − (G∗h)·c, foam decay
uniform vec4 u_origin;       // world x0, z0, texel size, border width (texels)
const int N = 512;
vec4 at(ivec2 p) { if (p.x < 0 || p.y < 0 || p.x >= N || p.y >= N) return vec4(0.0); return texelFetch(u_prev, p, 0); }
void main() {
    ivec2 c = ivec2(gl_FragCoord.xy);
    if (u_shift.w > 0.5) { fragColor = vec4(0.0); return; }
    ivec2 q = c + ivec2(u_shift.xy);
    vec4 s = at(q);
    float vd = 0.0;
    for (int j = -6; j <= 6; j++) for (int i = -6; i <= 6; i++) vd += texelFetch(u_kern, ivec2(i + 6, j + 6), 0).r * at(q + ivec2(i, j)).x;
    float h = s.x * u_abc.x - s.y * u_abc.y - vd * u_abc.z;
    float fa = (at(q + ivec2(1, 0)).z + at(q - ivec2(1, 0)).z + at(q + ivec2(0, 1)).z + at(q - ivec2(0, 1)).z) * 0.25;
    float foam = mix(s.z, fa, 0.06) * u_abc.w;
    vec2 w = u_origin.xy + (vec2(c) + 0.5) * u_origin.z;
    int ns = int(u_shift.z + 0.5);
    for (int k = 0; k < 48; k++) {
        if (k >= ns) break;
        vec4 a = texelFetch(u_src, ivec2(k, 0), 0), b = texelFetch(u_src, ivec2(k, 1), 0);
        vec2 pa = w - a.xy, ba = a.zw - a.xy;
        float t = clamp(dot(pa, ba) / max(dot(ba, ba), 1e-6), 0.0, 1.0);
        float d = length(pa - ba * t);
        if (d < b.x) { float r = d / b.x; float ks = 1.0 - r * r; ks *= ks; h += b.y * ks * 0.5; foam = min(max(foam, b.z * ks) + b.z * ks * 0.02, 1.3); }
    }
    vec2 e = min(vec2(c), vec2(float(N - 1)) - vec2(c)) / u_origin.w;
    float edge = clamp(min(e.x, e.y), 0.0, 1.0);
    h = clamp(h * mix(0.92, 1.0, edge), -2.0, 2.0);
    fragColor = vec4(h, s.x * mix(0.92, 1.0, edge), foam * mix(0.95, 1.0, edge), 0.0);
}";

    private const string FragOut = @"
in vec2 v_uv; out vec4 fragColor;
uniform sampler2D u_state; uniform vec4 u_origin;
void main() {
    ivec2 c = ivec2(gl_FragCoord.xy);
    vec4 s = texelFetch(u_state, c, 0);
    float hx = (texelFetch(u_state, ivec2(min(c.x + 1, 511), c.y), 0).x - texelFetch(u_state, ivec2(max(c.x - 1, 0), c.y), 0).x) / (2.0 * u_origin.z);
    float hz = (texelFetch(u_state, ivec2(c.x, min(c.y + 1, 511)), 0).x - texelFetch(u_state, ivec2(c.x, max(c.y - 1, 0)), 0).x) / (2.0 * u_origin.z);
    fragColor = vec4(s.x, hx, hz, s.z);
}";

    /// <summary>OpenGL (no compute): the same simulation as fragment passes over two Rgba16f ping-pong targets (Apple's GL renders
    /// float32 targets slowly; half floats hold centimetre ripples to 1 mm).</summary>
    private void UpdateFragment(float dt, Vector3 camera, float seaLevel)
    {
        if (camera.Y - seaLevel > 150f)
        {
            _nSrc = 0;
            return;
        }
        try
        {
            if (_fStep == null)
            {
                _fA = new RenderTarget("__ocean_dyn_a", N, N, format: RenderTextureFormat.Rgba16f, depth: false);
                _fB = new RenderTarget("__ocean_dyn_b", N, N, format: RenderTextureFormat.Rgba16f, depth: false);
                _fOut = new RenderTarget("__ocean_dyn_out", N, N, format: RenderTextureFormat.Rgba16f, depth: false);
                var k = Kernel();
                var kt = new float[13 * 13];
                for (int i = 0; i < kt.Length; i++)
                    kt[i] = k[i];
                _fKern = Texture.CreateData("__ocean_dyn_kernel", 13, 13, kt, TextureFormat.R, register: false);
                _fSrc = Texture.CreateData("__ocean_dyn_src", MaxSources, 2, _fSrcData, TextureFormat.RGBA, register: false);
                _fStep = new FullscreenPass("ocean.iwave.step", FragStep).SetTexture("u_kern", _fKern).SetTexture("u_src", _fSrc);
                _fOutPass = new FullscreenPass("ocean.iwave.out", FragOut);
                Texture = _fOut.Texture;
            }
        }
        catch (Exception e) { _failed = true; Console.Error.WriteLine("[ocean] interaction field (fragment) unavailable: " + e.Message.Split('\n')[0]); return; }
        int nox = (int)MathF.Floor(camera.X / Texel) - N / 2, noz = (int)MathF.Floor(camera.Z / Texel) - N / 2;
        int sx = nox - _ox, sz = noz - _oz;
        bool clear = _first || Math.Abs(sx) >= N || Math.Abs(sz) >= N;
        if (clear)
        {
            sx = 0;
            sz = 0;
            _first = false;
        }
        _ox = nox;
        _oz = noz;
        _acc = Math.Min(_acc + dt, 2 / 60.0);
        float sdt = 1 / 60f, alpha = Damping, g = 9.81f / Texel, den = 1 + alpha * sdt;
        _fStep!.Set("u_abc", (2 - alpha * sdt) / den, 1 / den, g * sdt * sdt / den, MathF.Exp(-sdt / FoamLife));
        _fStep.Set("u_origin", _ox * Texel, _oz * Texel, Texel, 24f);
        int steps = 0;
        while ((_acc >= 1 / 60.0 || clear) && steps < 2)
        {
            _acc = Math.Max(0, _acc - 1 / 60.0);
            int n = steps == 0 ? _nSrc : 0;
            if (n > 0)
            {
                for (int i = 0; i < n; i++)
                {
                    var a = _srcA[i];
                    var b = _srcB[i];
                    _fSrcData[i * 4] = a.X;
                    _fSrcData[i * 4 + 1] = a.Y;
                    _fSrcData[i * 4 + 2] = a.Z;
                    _fSrcData[i * 4 + 3] = a.W;
                    int o = (MaxSources + i) * 4;
                    _fSrcData[o] = b.X;
                    _fSrcData[o + 1] = b.Y;
                    _fSrcData[o + 2] = b.Z;
                    _fSrcData[o + 3] = b.W;
                }
                _fSrc!.Update(_fSrcData);
            }
            _fStep.Set("u_shift", steps == 0 ? sx : 0, steps == 0 ? sz : 0, n, clear ? 1 : 0);
            var (from, to) = _ping == 0 ? (_fA!, _fB!) : (_fB!, _fA!);
            _fStep.SetTexture("u_prev", from.Texture);
            to.Draw(_fStep);
            _ping ^= 1;
            clear = false;
            steps++;
            Steps++;
        }
        if (steps > 0)
        {
            _nSrc = 0;
            var last = _ping == 0 ? _fA! : _fB!;
            _fOutPass!.SetTexture("u_state", last.Texture).Set("u_origin", _ox * Texel, _oz * Texel, Texel, 0);
            _fOut!.Draw(_fOutPass);
        }
        Active = true;
        Transform = new Vector4(_ox * Texel, _oz * Texel, Size, 1);
    }

    public void Dispose()
    {
        _fA?.Dispose();
        _fB?.Dispose();
        _fOut?.Dispose();
        _fStep?.Dispose();
        _fOutPass?.Dispose();
        _fKern?.Dispose();
        _fSrc?.Dispose();
        if (_fOut == null)
            Texture?.Dispose();
        if (Gfx.Rhi is { } rhi)
        foreach (var b in new[] { _uni, _uniB, _srcU, _stA, _stB, _kernel })
        if (b != null)
            rhi.Bury(b);
    }
}
