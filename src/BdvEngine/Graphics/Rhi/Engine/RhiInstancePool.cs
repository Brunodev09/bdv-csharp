using System.Numerics;
using System.Runtime.InteropServices;

namespace BdvEngine.Rhi;

/// <summary>
/// [wyrdmark-gpuinst] The WebGPU compute side of one <see cref="InstancePool"/> (docs/native/gpuinst.md). Per pool: the
/// prototype + draw-entry tables and the chunk-generation / hide bits (uploaded only when they change) and the pipelines.
/// Per render (<see cref="FrameGpu"/>, one per renderer): ONE compute pass — <c>cull</c> (a thread per record slot: chunk
/// generation + hide bit, world box, camera distance → level + crossfade band, then every planned view: frustum (+ light
/// sphere) test and the view's caster rule; each surviving (view, level) appends the slot's 4-byte entry to its list with an
/// atomic, inside the capacity the CPU planner reserved) and <c>finalize</c> (a thread per (view, draw entry): the
/// DrawIndexedIndirect arguments of every part of every level from its list's count and base). Per render the CPU uploads the
/// views (in the uniform block) and the list table, a few KB, and reads nothing back (except the gate's check).
/// </summary>
internal sealed class RhiInstancePool : IDisposable
{
    private readonly RhiGl _gl;
    private readonly GpuDevice _d;
    private GpuBuffer? _meta, _bits;
    private GpuComputePipeline? _cull, _fin;
    private GpuBindGroupLayout? _bgl;
    private int _metaWords, _bitsWords;
    private int _layoutVersion = -1, _storageVersion = -1, _metaVersion = -1;
    private int _entryOff, _hiddenOff = -1;
    private uint[] _metaScratch = Array.Empty<uint>();
    internal int MetaVersion;   // bumped when _meta / _bits were recreated (frames rebuild their bind groups)
    private string? _passLabel;   // [wyrdmark-gpuprof]

    public RhiInstancePool(RhiGl gl)
    {
        _gl = gl;
        _d = gl.Device;
    }

    public static bool Supported(GpuDevice d) => d.Caps.Compute && d.Caps.IndirectFirstInstance && d.Backend == GraphicsBackend.WebGpu;

    /// <summary>Byte offset of draw entry <paramref name="entry"/>'s arguments in view <paramref name="view"/>.</summary>
    public static ulong ArgsOffset(InstancePool p, int view, int entry) => (ulong)((view * p.Entries.Length + entry) * 20);

    private const int HeaderBytes = 64, ViewVec4 = 16;   // [wyrdmark-perf-render] 8 → 16: + the extra planes P6–P11 at 8–13

    [StructLayout(LayoutKind.Sequential)]
    private struct Header
    {
        public Vector4 Cam;   // xyz camera, w LodScale
        public uint Slots, Views, Stride, Lp;
        public uint Ep, Total, EntryOff, HiddenOff;
        public uint GroupsX, Work, MaskOff, Pad2;
    }

    /// <summary>One renderer's per-render buffers: uniform block (header + views), lists, arguments, its bind group.</summary>
    internal sealed class FrameGpu : IDisposable
    {
        public GpuBuffer? U, Lists, Args, Wk;
        public int WkWords;
        public uint[] WkScratch = Array.Empty<uint>();
        public GpuBindGroup? Group;
        public GpuBuffer? RecGpu, EntGpu;
        public int ListsWords, ArgsBytes, MetaVersion = -1;
        public long UsedSerial = -1;
        public uint[] ListScratch = Array.Empty<uint>();
        public readonly byte[] UScratch = new byte[HeaderBytes + InstancePool.MaxViews * ViewVec4 * 16];
        public void Dispose()
        {
            U?.Dispose();
            Lists?.Dispose();
            Args?.Dispose();
            Wk?.Dispose();
            Group?.Dispose();
            U = Lists = Args = Wk = null;
            Group = null;
        }
    }

    /// <summary>Upload this render's tables and record the cull + finalize pass (after <see cref="InstancePool.Plan"/>; before
    /// any pass that draws the pool).</summary>
    public void Record(InstancePoolFrame frame)
    {
        var p = frame.Pool;
        var f = frame.Gpu as FrameGpu ?? (FrameGpu)(frame.Gpu = new FrameGpu());
        // the same frame used twice in one submission: its queue writes would land under the first use's commands
        if (f.UsedSerial == _gl.Serial && _gl.EncoderOpen)
            _gl.Flush();
        var gl = Gfx.Ctx;
        p.SyncRecords(gl);
        frame.EnsureEntries(gl, frame.EntryCapacity);
        // orphaned (transient) storage can't be bound at offset 0: submit so the data is back in owned storage
        if (_gl.Buf(p.RecBuf) is { Base: not 0 } || _gl.Buf(frame.EntryBuf) is { Base: not 0 })
            _gl.Flush();
        int V = frame.ViewCount, LP = p.ListsPerView, EP = p.Entries.Length;
        SyncPool(p);
        // lists: base, cap, count (0), overflow (0)
        int nl = V * LP;
        int listsWords = Math.Max(4, nl * 4);
        if (f.Lists == null || listsWords > f.ListsWords)
        {
            if (f.Lists != null)
                _gl.Bury(f.Lists);
            f.ListsWords = Math.Max(listsWords, f.ListsWords * 3 / 2);
            f.Lists = _d.CreateBuffer(new BufferDesc((ulong)(f.ListsWords * 4), BufferUsage.Storage | BufferUsage.CopyDst | BufferUsage.CopySrc, "gpuinst.lists"));
            f.Group = null;
        }
        if (f.ListScratch.Length < nl * 4)
            f.ListScratch = new uint[f.ListsWords];
        for (int i = 0; i < nl; i++)
        {
            int o = i * 4;
            f.ListScratch[o] = (uint)frame.ListBase[i];
            f.ListScratch[o + 1] = (uint)frame.ListCap[i];
            f.ListScratch[o + 2] = 0;
            f.ListScratch[o + 3] = 0;
        }
        if (nl > 0)
            _gl.Upload(f.Lists, 0, MemoryMarshal.AsBytes(f.ListScratch.AsSpan(0, nl * 4)));
        // args: V × EP draws
        int argsBytes = Math.Max(20, V * EP * 20);
        if (f.Args == null || argsBytes > f.ArgsBytes)
        {
            if (f.Args != null)
                _gl.Bury(f.Args);
            f.ArgsBytes = Math.Max(argsBytes, f.ArgsBytes * 3 / 2);
            f.Args = _d.CreateBuffer(new BufferDesc((ulong)f.ArgsBytes, BufferUsage.Storage | BufferUsage.Indirect | BufferUsage.CopySrc | BufferUsage.CopyDst, "gpuinst.args"));
            f.Group = null;
        }
        // the work list (pages of the chunks some view can see) + each chunk's view mask (Plan): the cull threads run only there
        int nw = frame.Work.Count, nc = p.ChunkSlots;
        int wkWords = Math.Max(4, nw + nc * 2);
        if (f.Wk == null || wkWords > f.WkWords)
        {
            if (f.Wk != null)
                _gl.Bury(f.Wk);
            f.WkWords = Math.Max(wkWords, f.WkWords * 3 / 2);
            f.Wk = _d.CreateBuffer(new BufferDesc((ulong)(f.WkWords * 4), BufferUsage.Storage | BufferUsage.CopyDst, "gpuinst.work"));
            f.Group = null;
        }
        if (f.WkScratch.Length < nw + nc * 2)
            f.WkScratch = new uint[f.WkWords];
        for (int i = 0; i < nw; i++)
            f.WkScratch[i] = (uint)frame.Work[i];
        for (int c = 0; c < nc; c++)
        {
            ulong m = frame.ChunkViews[c];
            f.WkScratch[nw + c * 2] = (uint)m;
            f.WkScratch[nw + c * 2 + 1] = (uint)(m >> 32);
        }
        if (nw + nc * 2 > 0)
            _gl.Upload(f.Wk, 0, MemoryMarshal.AsBytes(f.WkScratch.AsSpan(0, nw + nc * 2)));
        // uniform block: header + views
        f.U ??= _d.CreateBuffer(new BufferDesc((ulong)f.UScratch.Length, BufferUsage.Uniform | BufferUsage.CopyDst, "gpuinst.u"));
        int slots = nw * InstancePool.PageSize;   // threads: the work pages' slots
        int groups = (slots + 63) / 64, gx = Math.Min(Math.Max(groups, 1), 65535), gy = (groups + gx - 1) / gx;
        var h = new Header
        {
            Cam = new Vector4(frame.Camera, frame.LodScale),
            Slots = (uint)slots,
            Views = (uint)V,
            Stride = (uint)p.Stride,
            Lp = (uint)LP,
            Ep = (uint)EP,
            Total = (uint)(V * EP),
            EntryOff = (uint)_entryOff,
            HiddenOff = (uint)_hiddenOff,
            GroupsX = (uint)gx,
            Work = (uint)nw,
            MaskOff = (uint)nw,
        };
        MemoryMarshal.Write(f.UScratch.AsSpan(0, HeaderBytes), in h);
        var vs = MemoryMarshal.Cast<byte, uint>(f.UScratch.AsSpan(HeaderBytes));
        for (int v = 0; v < V; v++)
        {
            ref readonly var w = ref frame.Views[v];
            var s = vs.Slice(v * ViewVec4 * 4, ViewVec4 * 4);
            Put(s, 0, w.P0);
            Put(s, 4, w.P1);
            Put(s, 8, w.P2);
            Put(s, 12, w.P3);
            Put(s, 16, w.P4);
            Put(s, 20, w.P5);
            Put(s, 24, w.Sphere);
            Put(s, 32, w.P6);
            Put(s, 36, w.P7);
            Put(s, 40, w.P8);
            Put(s, 44, w.P9);
            Put(s, 48, w.P10);
            Put(s, 52, w.P11);   // [wyrdmark-perf-render]
            s[28] = (uint)w.Kind | ((uint)w.MinLod << 8);
            s[29] = BitConverter.SingleToUInt32Bits(w.MinSize);
            s[30] = BitConverter.SingleToUInt32Bits(w.MinDist);
            s[31] = BitConverter.SingleToUInt32Bits(w.MaxDist);
        }
        _gl.Upload(f.U, 0, f.UScratch.AsSpan(0, HeaderBytes + V * ViewVec4 * 16));
        EnsurePipelines();
        var rec = _gl.GpuBufferOf(p.RecBuf);
        var ent = _gl.GpuBufferOf(frame.EntryBuf);
        if (rec == null || ent == null)
            return;
        if (f.Group == null || !ReferenceEquals(rec, f.RecGpu) || !ReferenceEquals(ent, f.EntGpu) || f.MetaVersion != MetaVersion)
        {
            if (f.Group != null)
                _gl.Bury(f.Group);
            f.RecGpu = rec;
            f.EntGpu = ent;
            f.MetaVersion = MetaVersion;
            f.Group = _d.CreateBindGroup(new BindGroupDesc
            {
                Layout = _bgl!,
                Entries = new[]
                {
                    BindGroupEntry.Buf(0, f.U), BindGroupEntry.Buf(1, _meta!), BindGroupEntry.Buf(2, rec), BindGroupEntry.Buf(3, _bits!),
                    BindGroupEntry.Buf(4, f.Lists), BindGroupEntry.Buf(5, ent), BindGroupEntry.Buf(6, f.Args), BindGroupEntry.Buf(7, f.Wk!),
                },
                Label = "gpuinst",
            });
        }
        // [wyrdmark-gpuprof] through the context: the pass is timed with the frame (BDV_GPU_PASSES / the bench timeline), labelled
        int prevLab = _gl.PassLabelId;
        if (RhiGl.PassLabels)
            _gl.SetPassLabel(_passLabel ??= "gpuinst cull: " + p.PoolName);
        var cp = _gl.BeginComputePass("gpuinst");
        if (RhiGl.PassLabels)
            _gl.PassLabelId = prevLab;
        cp.SetBindGroup(0, f.Group);
        if (slots > 0 && V > 0)
        {
            cp.SetPipeline(_cull!);
            cp.Dispatch(gx, gy);
        }
        if (V * EP > 0)
        {
            cp.SetPipeline(_fin!);
            cp.Dispatch((V * EP + 63) / 64);
        }
        cp.End();
        _gl.MarkBufferUsed(p.RecBuf);
        _gl.MarkBufferUsed(frame.EntryBuf);
        f.UsedSerial = _gl.Serial;
    }

    /// <summary>The pool's tables: prototypes + draw entries (after a layout change), chunk generations + hide bits (dirty words).</summary>
    private void SyncPool(InstancePool p)
    {
        int EP = p.Entries.Length;
        int protoWords = p.ProtoMeta.Length;
        int entryOff = protoWords, metaWords = entryOff + Math.Max(1, EP) * 4;
        bool layoutChanged = p.LayoutVersion != _layoutVersion || p.MetaVersion != _metaVersion;
        if (_meta == null || metaWords > _metaWords)
        {
            if (_meta != null)
                _gl.Bury(_meta);
            _metaWords = Math.Max(metaWords, _metaWords * 3 / 2);
            _meta = _d.CreateBuffer(new BufferDesc((ulong)(_metaWords * 4), BufferUsage.Storage | BufferUsage.CopyDst, "gpuinst.meta"));
            MetaVersion++;
            layoutChanged = true;
        }
        if (layoutChanged)
        {
            _entryOff = entryOff;
            if (_metaScratch.Length < metaWords)
                _metaScratch = new uint[metaWords];
            p.ProtoMeta.CopyTo(_metaScratch, 0);
            for (int e = 0; e < EP; e++)
            {
                ref readonly var en = ref p.Entries[e];
                int o = entryOff + e * 4;
                _metaScratch[o] = (uint)en.IndexCount;
                _metaScratch[o + 1] = (uint)en.FirstIndex;
                _metaScratch[o + 2] = (uint)en.ListLocal;
                _metaScratch[o + 3] = 0;
            }
            _gl.Upload(_meta, 0, MemoryMarshal.AsBytes(_metaScratch.AsSpan(0, metaWords)));
            _layoutVersion = p.LayoutVersion;
            _metaVersion = p.MetaVersion;
        }
        int chunkWords = Math.Max(1, p.ChunkTable.Length);
        int hiddenWords = Math.Max(1, p.Hidden.Length);
        int bitsWords = chunkWords + hiddenWords;
        if (_bits == null || bitsWords > _bitsWords || chunkWords != _hiddenOff || p.StorageVersion != _storageVersion)
        {
            if (_bits == null || bitsWords > _bitsWords)
            {
                if (_bits != null)
                    _gl.Bury(_bits);
                _bitsWords = Math.Max(bitsWords, _bitsWords * 3 / 2);
                _bits = _d.CreateBuffer(new BufferDesc((ulong)(_bitsWords * 4), BufferUsage.Storage | BufferUsage.CopyDst, "gpuinst.bits"));
                MetaVersion++;
            }
            _hiddenOff = chunkWords;
            if (p.ChunkTable.Length > 0)
                _gl.Upload(_bits, 0, MemoryMarshal.AsBytes(p.ChunkTable.AsSpan()));
            if (p.Hidden.Length > 0)
                _gl.Upload(_bits, (ulong)(_hiddenOff * 4), MemoryMarshal.AsBytes(p.Hidden.AsSpan()));
            _storageVersion = p.StorageVersion;
            p.ChunkDirtyLo = p.HiddenDirtyLo = int.MaxValue;
            p.ChunkDirtyHi = p.HiddenDirtyHi = -1;
            return;
        }
        if (p.ChunkDirtyHi > p.ChunkDirtyLo)
        {
            int lo = p.ChunkDirtyLo, hi = Math.Min(p.ChunkDirtyHi, p.ChunkTable.Length);
            if (hi > lo)
                _gl.Upload(_bits, (ulong)(lo * 4), MemoryMarshal.AsBytes(p.ChunkTable.AsSpan(lo, hi - lo)));
        }
        if (p.HiddenDirtyHi > p.HiddenDirtyLo)
        {
            int lo = p.HiddenDirtyLo, hi = Math.Min(p.HiddenDirtyHi, p.Hidden.Length);
            if (hi > lo)
                _gl.Upload(_bits, (ulong)((_hiddenOff + lo) * 4), MemoryMarshal.AsBytes(p.Hidden.AsSpan(lo, hi - lo)));
        }
        p.ChunkDirtyLo = p.HiddenDirtyLo = int.MaxValue;
        p.ChunkDirtyHi = p.HiddenDirtyHi = -1;
    }

    private static void Put(Span<uint> s, int o, Vector4 v)
    {
        s[o] = BitConverter.SingleToUInt32Bits(v.X);
        s[o + 1] = BitConverter.SingleToUInt32Bits(v.Y);
        s[o + 2] = BitConverter.SingleToUInt32Bits(v.Z);
        s[o + 3] = BitConverter.SingleToUInt32Bits(v.W);
    }

    /// <summary>[check] Read a frame's last pass back (blocking: submits): list counters (base, cap, count, overflow per list),
    /// entries and draw arguments (5 u32 per (view, entry)).</summary>
    public (uint[] lists, uint[] entries, uint[] args) ReadBack(InstancePoolFrame frame)
    {
        var f = (FrameGpu)frame.Gpu!;
        var p = frame.Pool;
        _gl.Flush();
        _d.WaitIdle();
        int nl = frame.ViewCount * p.ListsPerView;
        var lists = MemoryMarshal.Cast<byte, uint>(_d.ReadBuffer(f.Lists!, 0, (ulong)Math.Max(16, nl * 16))).ToArray();
        var ent = MemoryMarshal.Cast<byte, uint>(_d.ReadBuffer(_gl.GpuBufferOf(frame.EntryBuf)!, 0, (ulong)Math.Max(4, frame.EntryCapacity * 4))).ToArray();
        var args = MemoryMarshal.Cast<byte, uint>(_d.ReadBuffer(f.Args!, 0, (ulong)Math.Max(20, frame.ViewCount * p.Entries.Length * 20))).ToArray();
        return (lists, ent, args);
    }

    private void EnsurePipelines()
    {
        if (_cull != null)
            return;
        _bgl = _d.CreateBindGroupLayout(new BindGroupLayoutDesc
        {
            Entries = new[]
            {
                BindGroupLayoutEntry.Uniform(0, ShaderStage.Compute),
                BindGroupLayoutEntry.Storage(1, ShaderStage.Compute),
                BindGroupLayoutEntry.Storage(2, ShaderStage.Compute),
                BindGroupLayoutEntry.Storage(3, ShaderStage.Compute),
                BindGroupLayoutEntry.Storage(4, ShaderStage.Compute, readOnly: false),
                BindGroupLayoutEntry.Storage(5, ShaderStage.Compute, readOnly: false),
                BindGroupLayoutEntry.Storage(6, ShaderStage.Compute, readOnly: false),
                BindGroupLayoutEntry.Storage(7, ShaderStage.Compute),
            },
            Label = "gpuinst",
        });
        var layout = _d.CreatePipelineLayout(_bgl);
        string wgsl = Wgsl.Replace("PAGEu", InstancePool.PageSize + "u", StringComparison.Ordinal);
        var mc = _d.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Compute, Wgsl = wgsl, EntryPoint = "cull", Label = "gpuinst.cull" });
        var mf = _d.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Compute, Wgsl = wgsl, EntryPoint = "finalize", Label = "gpuinst.finalize" });
        _cull = _d.CreateComputePipeline(new ComputePipelineDesc { Layout = layout, Module = mc, Label = "gpuinst.cull" });
        _fin = _d.CreateComputePipeline(new ComputePipelineDesc { Layout = layout, Module = mf, Label = "gpuinst.finalize" });
    }

    public void Dispose()
    {
        _meta?.Dispose();
        _bits?.Dispose();
        _cull?.Dispose();
        _fin?.Dispose();
        _bgl?.Dispose();
        _meta = _bits = null;
        _cull = _fin = null;
        _bgl = null;
    }

    /// <summary>The kernels. <c>cull</c> mirrors <see cref="InstancePool.CullSlot"/> operation for operation (same plane test as
    /// <see cref="Frustum.Intersects"/>, squared-distance level tests, the same fade code).</summary>
    private const string Wgsl = @"
struct U {
  cam: vec4<f32>,
  slots: u32, views: u32, stride: u32, lp: u32,
  ep: u32, total: u32, entryOff: u32, hiddenOff: u32,
  groupsX: u32, work: u32, maskOff: u32, pad2: u32,
  view: array<vec4<f32>, 1024>,
};
@group(0) @binding(0) var<uniform> u: U;
@group(0) @binding(1) var<storage, read> pmeta: array<u32>;
@group(0) @binding(2) var<storage, read> rec: array<vec4<f32>>;
@group(0) @binding(3) var<storage, read> bits: array<u32>;
@group(0) @binding(4) var<storage, read_write> lists: array<atomic<u32>>;
@group(0) @binding(5) var<storage, read_write> outE: array<u32>;
@group(0) @binding(6) var<storage, read_write> args: array<u32>;
@group(0) @binding(7) var<storage, read> wk: array<u32>;

fn mf(i: u32) -> f32 { return bitcast<f32>(pmeta[i]); }

fn outside(p: vec4<f32>, c: vec3<f32>, e: vec3<f32>) -> bool {
  let dist = p.x * c.x + p.y * c.y + p.z * c.z + p.w;
  let reach = abs(p.x) * e.x + abs(p.y) * e.y + abs(p.z) * e.z;
  return dist + reach < 0.0;
}

fn sees(vb: u32, c: vec3<f32>, e: vec3<f32>) -> bool {
  let sp = u.view[vb + 6u];
  if (sp.w > 0.0) {
    let qx = max(abs(c.x - sp.x) - e.x, 0.0); let qy = max(abs(c.y - sp.y) - e.y, 0.0); let qz = max(abs(c.z - sp.z) - e.z, 0.0);
    if (qx * qx + qy * qy + qz * qz > sp.w * sp.w) { return false; }
  }
  for (var k = 0u; k < 6u; k = k + 1u) { if (outside(u.view[vb + k], c, e)) { return false; } }
  for (var k = 8u; k < 14u; k = k + 1u) { if (outside(u.view[vb + k], c, e)) { return false; } }   // [wyrdmark-perf-render] P6–P11
  return true;
}

fn emit(v: u32, ll: u32, code: u32) {
  let li = (v * u.lp + ll) * 4u;
  let k = atomicAdd(&lists[li + 2u], 1u);
  if (k < atomicLoad(&lists[li + 1u])) { outE[atomicLoad(&lists[li]) + k] = code; }
  else { atomicAdd(&lists[li + 3u], 1u); }
}

@compute @workgroup_size(64) fn cull(@builtin(global_invocation_id) gid: vec3<u32>) {
  let idx = gid.x + gid.y * u.groupsX * 64u;
  if (idx >= u.slots) { return; }
  let s = wk[idx / PAGEu] * PAGEu + (idx % PAGEu);   // a slot of a work page
  let rb = s * u.stride;
  let h = bitcast<vec4<u32>>(rec[rb + 3u]);
  let proto = h.x;
  if (proto == 0xFFFFFFFFu) { return; }
  if (bits[h.y] != ((h.z << 1u) | 1u)) { return; }
  if ((bits[u.hiddenOff + (s >> 5u)] & (1u << (s & 31u))) != 0u) { return; }
  let r0 = rec[rb]; let r1 = rec[rb + 1u]; let r2 = rec[rb + 2u];
  let pb = proto * 32u;
  let lcx = mf(pb); let lcy = mf(pb + 1u); let lcz = mf(pb + 2u);
  let lex = mf(pb + 4u); let ley = mf(pb + 5u); let lez = mf(pb + 6u);
  let radius = mf(pb + 3u);
  if ((pmeta[pb + 7u] & 2u) != 0u) { return; }   // a hidden prototype
  let c = vec3<f32>(lcx * r0.x + lcy * r1.x + lcz * r2.x + r0.w, lcx * r0.y + lcy * r1.y + lcz * r2.y + r1.w, lcx * r0.z + lcy * r1.z + lcz * r2.z + r2.w);
  let e = vec3<f32>(abs(r0.x) * lex + abs(r1.x) * ley + abs(r2.x) * lez,
                    abs(r0.y) * lex + abs(r1.y) * ley + abs(r2.y) * lez,
                    abs(r0.z) * lex + abs(r1.z) * ley + abs(r2.z) * lez);
  let dx = r0.w - u.cam.x; let dy = r1.w - u.cam.y; let dz = r2.w - u.cam.z;
  let d2 = dx * dx + dy * dy + dz * dz;
  let s0 = sqrt(r0.x * r0.x + r0.y * r0.y + r0.z * r0.z);
  let s1 = sqrt(r1.x * r1.x + r1.y * r1.y + r1.z * r1.z); let s2 = sqrt(r2.x * r2.x + r2.y * r2.y + r2.z * r2.z);
  let size = radius * max(s0, max(s1, s2));
  var k = u.cam.w;
  if ((pmeta[pb + 7u] & 1u) != 0u) { k = k * s0; }
  let b = mf(pb + 9u) * k;
  let n = pmeta[pb + 8u];
  var lvl = -1; var inBand = false; var q = 127u; var t = 0.0;
  for (var l = 0u; l < n; l = l + 1u) {
    t = mf(pb + 12u + l) * k;
    let a = t - b;
    if (a > 0.0 && d2 < a * a) { lvl = i32(l); break; }
    let z = t + b;
    if (d2 < z * z) { lvl = i32(l); inBand = b > 0.0; break; }
  }
  if (lvl < 0) { return; }
  if (inBand) {
    let x = clamp((sqrt(d2) - (t - b)) / (2.0 * b), 0.0, 1.0);
    let sm = x * x * (3.0 - 2.0 * x);
    q = u32(floor((1.0 - sm) * 127.0 + 0.5));
  }
  let castMask = pmeta[pb + 10u]; let lo = pmeta[pb + 11u];
  let ul = u32(lvl);
  let mlo = wk[u.maskOff + h.y * 2u]; let mhi = wk[u.maskOff + h.y * 2u + 1u];   // the views that can see this chunk
  for (var v = 0u; v < u.views; v = v + 1u) {
    if (v < 32u) { if ((mlo & (1u << v)) == 0u) { continue; } } else { if ((mhi & (1u << (v - 32u))) == 0u) { continue; } }
    let vb = v * 16u;
    if (!sees(vb, c, e)) { continue; }
    let rv = u.view[vb + 7u];
    let rule = bitcast<u32>(rv.x);
    if ((rule & 255u) == 0u) {
      if (!inBand) { emit(v, lo + ul, s | (127u << 24u)); }
      else {
        if (q > 0u) { emit(v, lo + ul, s | (q << 24u)); }
        if (ul + 1u < n && q < 127u) { emit(v, lo + ul + 1u, s | (q << 24u) | 0x80000000u); }
      }
    } else {
      var sl = ul;
      if (inBand && q < 64u) { sl = sl + 1u; }
      if (sl >= n) { continue; }
      sl = min(max(sl, (rule >> 8u) & 255u), n - 1u);
      if ((castMask & (1u << sl)) == 0u) { continue; }
      if (size < rv.y || d2 < rv.z * rv.z || d2 > rv.w * rv.w) { continue; }
      emit(v, lo + sl, s | (127u << 24u));
    }
  }
}

@compute @workgroup_size(64) fn finalize(@builtin(global_invocation_id) gid: vec3<u32>) {
  let i = gid.x;
  if (i >= u.total) { return; }
  let v = i / u.ep; let en = i % u.ep;
  let eb = u.entryOff + en * 4u;
  let li = (v * u.lp + pmeta[eb + 2u]) * 4u;
  let cnt = min(atomicLoad(&lists[li + 2u]), atomicLoad(&lists[li + 1u]));
  let a = i * 5u;
  args[a] = pmeta[eb]; args[a + 1u] = cnt; args[a + 2u] = pmeta[eb + 1u]; args[a + 3u] = 0u; args[a + 4u] = atomicLoad(&lists[li]);
}
";
}
