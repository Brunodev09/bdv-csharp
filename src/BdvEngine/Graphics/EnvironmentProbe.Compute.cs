using System.Runtime.InteropServices;
using BdvEngine.Rhi;

namespace BdvEngine;

/// <summary>
/// [materials] The probe's prefilter as compute on WebGPU: the capture's mip chain and every GGX / irradiance level are
/// dispatches of one compute shader writing all six faces at once (storage texture arrays) — a 128² probe is 13
/// dispatches in one compute pass instead of ~80 small render passes. GL 4.1 has no compute: it keeps the fragment passes
/// (same maths, same pictures).
/// </summary>
public sealed partial class EnvironmentProbe
{
    private ProbeCompute? _compute;
    private bool _computeTried;

    /// <summary>True when this probe prefilters with compute (WebGPU).</summary>
    public bool UsesCompute => Compute() != null;

    private ProbeCompute? Compute()
    {
        if (_computeTried)
            return _compute;
        _computeTried = true;
        if (Environment.GetEnvironmentVariable("BDV_PROBE_COMPUTE") == "0" || Gfx.Rhi is not { } rhi)
            return null;
        try
        {
            if (rhi.EnableStorage(_source.GlHandle) == null || rhi.EnableStorage(Cube.GlHandle) == null)
                return null;
            _compute = new ProbeCompute(rhi);
        }
        catch (Exception e) { Console.WriteLine($"[probe] compute prefilter unavailable ({e.Message.Split('\n')[0]}): fragment passes"); _compute = null; }
        return _compute;
    }

    /// <summary>Compute: the capture's mip chain.</summary>
    private void ComputeMips(ProbeCompute c)
    {
        var src = Gfx.Rhi!.GpuTextureOf(_source.GlHandle)!;
        int mips = src.MipLevels;
        Span<ProbeCompute.Params> ps = stackalloc ProbeCompute.Params[Math.Max(1, mips - 1)];
        for (int k = 1; k < mips; k++)
            ps[k - 1] = new ProbeCompute.Params { Mode = 0, SrcLod = 0, Size = (uint)Math.Max(1, Size >> k) };
        c.Run(0, ps[..(mips - 1)], k => (src.CreateView(TextureDimension.Cube, k, 1, 0, 6), src.CreateView(TextureDimension.D2Array, k + 1, 1, 0, 6)), _source.GlHandle, _source.GlHandle);
    }

    /// <summary>Compute: levels [<paramref name="from"/>, <paramref name="to"/>] of <paramref name="target"/> (GgxLevels = irradiance).</summary>
    private void ComputeLevels(ProbeCompute c, Texture target, int from, int to)
    {
        var rhi = Gfx.Rhi!;
        if (rhi.EnableStorage(target.GlHandle) == null)
            return;
        var src = rhi.GpuTextureOf(_source.GlHandle)!;
        var dst = rhi.GpuTextureOf(target.GlHandle)!;
        int n = to - from + 1;
        Span<ProbeCompute.Params> ps = stackalloc ProbeCompute.Params[n];
        float texelSolid = 4f * MathF.PI / (6f * Size * Size), maxLod = MathF.Log2(Size);
        for (int i = 0; i < n; i++)
        {
            int k = from + i;
            ps[i] = k >= GgxLevels
                ? new ProbeCompute.Params { Mode = 2, Samples = (uint)IrradianceSamples, TexelSolid = texelSolid, MaxLod = maxLod, Size = (uint)Math.Max(1, Size >> k) }
                : new ProbeCompute.Params
                {
                    Mode = k == 0 ? 0u : 1u,
                    Rough = k == 0 ? 0f : MathF.Pow(2f, (k - (GgxLevels - 1)) * 0.5f),
                    Samples = (uint)Samples,
                    TexelSolid = texelSolid,
                    MaxLod = maxLod,
                    Size = (uint)Math.Max(1, Size >> k),
                };
        }
        var full = src.CreateView(TextureDimension.Cube, 0, src.MipLevels, 0, 6);
        int slotBase = Math.Max(1, src.MipLevels - 1) + from;
        c.Run(slotBase, ps, i => (full, dst.CreateView(TextureDimension.D2Array, from + i, 1, 0, 6)), _source.GlHandle, target.GlHandle);
    }

    /// <summary>The compute pipeline and its per-dispatch uniforms.</summary>
    internal sealed class ProbeCompute : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct Params
        {
            public float Rough, TexelSolid, MaxLod, SrcLod; public uint Samples, Mode, Size, Pad;
        }

        private const int Slot = 256, Slots = 32;
        private readonly RhiGl _gl;
        private readonly GpuDevice _d;
        private readonly GpuBindGroupLayout _bgl;
        private readonly GpuComputePipeline _pipe;
        private readonly GpuSampler _samp;
        private readonly GpuBuffer _params;
        private readonly List<IDisposable> _garbage = new();

        public ProbeCompute(RhiGl gl)
        {
            _gl = gl;
            _d = gl.Device;
            _bgl = _d.CreateBindGroupLayout(new BindGroupLayoutDesc
            {
                Entries = new[]
                {
                    BindGroupLayoutEntry.Uniform(0, ShaderStage.Compute),
                    BindGroupLayoutEntry.Texture(1, ShaderStage.Compute, TextureSampleType.Float, TextureDimension.Cube),
                    BindGroupLayoutEntry.Sampler(2, ShaderStage.Compute),
                    new BindGroupLayoutEntry { Binding = 3, Visibility = ShaderStage.Compute, Kind = BindingKind.StorageTexture, StorageFormat = GpuFormat.Rgba16Float, ViewDimension = TextureDimension.D2Array },
                },
                Label = "probe.prefilter",
            });
            var module = _d.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Compute, Wgsl = Wgsl, EntryPoint = "main", Label = "probe.prefilter" });
            _pipe = _d.CreateComputePipeline(new ComputePipelineDesc { Layout = _d.CreatePipelineLayout(_bgl), Module = module, Label = "probe.prefilter" });
            _samp = _d.CreateSampler(SamplerDesc.Linear(AddressMode.ClampToEdge, mips: true));
            _params = _d.CreateBuffer(new BufferDesc(Slot * Slots, BufferUsage.Uniform | BufferUsage.CopyDst, "probe.params"));
        }

        /// <summary>One compute pass: dispatch i reads view(i).src and writes view(i).dst with params[i].</summary>
        /// <summary>Dispatch i uses uniform slot <paramref name="slotBase"/> + i: every dispatch of a bake has its own slot (the
        /// uploads land before the whole submission), and a slot always holds the same values for a probe.</summary>
        public void Run(int slotBase, ReadOnlySpan<Params> ps, Func<int, (GpuTextureView src, GpuTextureView dst)> views, uint srcName, uint dstName)
        {
            int n = Math.Min(ps.Length, Slots - slotBase);
            if (n <= 0)
                return;
            Span<byte> bytes = stackalloc byte[Slot * n];
            bytes.Clear();
            for (int i = 0; i < n; i++)
                MemoryMarshal.Write(bytes.Slice(i * Slot), in ps[i]);
            _gl.Upload(_params, (ulong)(slotBase * Slot), bytes);
            FlushGarbage();
            var enc = _gl.ComputeEncoder();
            var cp = enc.BeginComputePass("probe.prefilter");
            cp.SetPipeline(_pipe);
            for (int i = 0; i < n; i++)
            {
                var (sv, dv) = views(i);
                var bg = _d.CreateBindGroup(new BindGroupDesc
                {
                    Layout = _bgl,
                    Entries = new[] { BindGroupEntry.Buf(0, _params, (ulong)((slotBase + i) * Slot), (ulong)System.Runtime.CompilerServices.Unsafe.SizeOf<Params>()), BindGroupEntry.Tex(1, sv), BindGroupEntry.Samp(2, _samp), BindGroupEntry.Tex(3, dv) },
                    Label = "probe.level",
                });
                cp.SetBindGroup(0, bg);
                int g = (int)((ps[i].Size + 7) / 8);
                cp.Dispatch(g, g, 6);
                _garbage.Add(bg);
                _garbage.Add(dv);
                if (!_garbage.Contains(sv))
                    _garbage.Add(sv);
            }
            cp.End();
            _gl.MarkTextureUsed(srcName);
            _gl.MarkTextureUsed(dstName);
        }

        // bind groups and views of a pass are released by the next one (the GPU keeps what submitted work uses)
        private void FlushGarbage()
        {
            foreach (var g in _garbage)
                _gl.Bury(g);   // released once the GPU is past the work using them
            _garbage.Clear();
        }

        public void Dispose()
        {
            FlushGarbage();
            _params.Dispose();
            _samp.Dispose();
            _pipe.Dispose();
            _bgl.Dispose();
        }

        private const string Wgsl = @"
struct P { rough: f32, texelSolid: f32, maxLod: f32, srcLod: f32, samples: u32, mode: u32, size: u32, pad: u32 };
@group(0) @binding(0) var<uniform> p: P;
@group(0) @binding(1) var src: texture_cube<f32>;
@group(0) @binding(2) var samp: sampler;
@group(0) @binding(3) var dst: texture_storage_2d_array<rgba16float, write>;
const PI: f32 = 3.14159265359;

// direction of a face texel (the cube-map major-axis table; t runs along the stored rows, as the fragment version)
fn faceDir(f: u32, uv: vec2<f32>) -> vec3<f32> {
  let c = uv * 2.0 - 1.0;
  switch f {
    case 0u: { return normalize(vec3<f32>(1.0, -c.y, -c.x)); }
    case 1u: { return normalize(vec3<f32>(-1.0, -c.y, c.x)); }
    case 2u: { return normalize(vec3<f32>(c.x, 1.0, c.y)); }
    case 3u: { return normalize(vec3<f32>(c.x, -1.0, -c.y)); }
    case 4u: { return normalize(vec3<f32>(c.x, -c.y, 1.0)); }
    default: { return normalize(vec3<f32>(-c.x, -c.y, -1.0)); }
  }
}
fn hammersley(i: u32, n: u32) -> vec2<f32> {
  var b = i;
  b = (b << 16u) | (b >> 16u);
  b = ((b & 0x55555555u) << 1u) | ((b & 0xAAAAAAAAu) >> 1u);
  b = ((b & 0x33333333u) << 2u) | ((b & 0xCCCCCCCCu) >> 2u);
  b = ((b & 0x0F0F0F0Fu) << 4u) | ((b & 0xF0F0F0F0u) >> 4u);
  b = ((b & 0x00FF00FFu) << 8u) | ((b & 0xFF00FF00u) >> 8u);
  return vec2<f32>((f32(i) + 0.5) / f32(n), f32(b) * 2.3283064365386963e-10);
}
fn basis(n: vec3<f32>) -> mat3x3<f32> {
  let up = select(vec3<f32>(1.0, 0.0, 0.0), vec3<f32>(0.0, 0.0, 1.0), abs(n.z) < 0.999);
  let t = normalize(cross(up, n));
  return mat3x3<f32>(t, cross(n, t), n);
}
fn prefilter(n: vec3<f32>, r: f32) -> vec3<f32> {
  let a = max(r * r, 1e-4);
  let a2 = a * a;
  let tbn = basis(n);
  var sum = vec3<f32>(0.0);
  var w = 0.0;
  for (var i = 0u; i < p.samples; i = i + 1u) {
    let xi = hammersley(i, p.samples);
    let phi = 2.0 * PI * xi.x;
    let cosT = sqrt((1.0 - xi.y) / (1.0 + (a2 - 1.0) * xi.y));
    let sinT = sqrt(1.0 - cosT * cosT);
    let h = tbn * vec3<f32>(sinT * cos(phi), sinT * sin(phi), cosT);
    let l = 2.0 * cosT * h - n;
    let nol = dot(n, l);
    if (nol <= 0.0) { continue; }
    let d = cosT * cosT * (a2 - 1.0) + 1.0;
    let pdf = a2 / (PI * d * d) * 0.25;
    let lod = clamp(0.5 * log2(1.0 / (f32(p.samples) * pdf * p.texelSolid)) + 1.0, 0.0, p.maxLod);
    sum = sum + textureSampleLevel(src, samp, l, lod).rgb * nol;
    w = w + nol;
  }
  return sum / max(w, 1e-6);
}
fn irradiance(n: vec3<f32>) -> vec3<f32> {
  let tbn = basis(n);
  var sum = vec3<f32>(0.0);
  for (var i = 0u; i < p.samples; i = i + 1u) {
    let xi = hammersley(i, p.samples);
    let phi = 2.0 * PI * xi.x;
    let s = sqrt(xi.y);
    let c = sqrt(1.0 - xi.y);
    let l = tbn * vec3<f32>(s * cos(phi), s * sin(phi), c);
    let pdf = max(c, 1e-3) / PI;
    let lod = clamp(0.5 * log2(1.0 / (f32(p.samples) * pdf * p.texelSolid)) + 1.0, 0.0, p.maxLod);
    sum = sum + textureSampleLevel(src, samp, l, lod).rgb;
  }
  return sum / f32(p.samples);
}
@compute @workgroup_size(8, 8, 1)
fn main(@builtin(global_invocation_id) id: vec3<u32>) {
  if (id.x >= p.size || id.y >= p.size || id.z >= 6u) { return; }
  let uv = (vec2<f32>(id.xy) + 0.5) / f32(p.size);
  let n = faceDir(id.z, uv);
  var c: vec3<f32>;
  if (p.mode == 0u) { c = textureSampleLevel(src, samp, n, p.srcLod).rgb; }
  else if (p.mode == 1u) { c = prefilter(n, p.rough); }
  else { c = irradiance(n); }
  textureStore(dst, vec2<i32>(id.xy), i32(id.z), vec4<f32>(c, 1.0));
}
";
    }
}
