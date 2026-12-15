using Silk.NET.OpenGL;

namespace BdvEngine.Rhi;

// [webgpu] GL buffer objects and vertex arrays on the RHI (see RhiGl.cs).
public sealed partial class RhiGl
{
    /// <summary>A GL buffer object. Its data lives in an owned GpuBuffer, or — after a BufferData on a buffer the open
    /// encoder still reads (GL orphaning) — in the per-submission transient ring until the next submit, when it is copied
    /// back into owned storage.</summary>
    internal sealed class GlBuf
    {
        public readonly uint Name;
        public GpuBuffer? Owned;
        public ulong OwnedCap;
        /// <summary>Where the current data is (Owned, or the transient ring) and at which byte offset.</summary>
        public GpuBuffer? Gpu;
        public ulong Base;
        public ulong Size;
        public byte[]? TransientCopy;
        public long UsedSerial;
        public int Version;
        public GlBuf(uint name)
        {
            Name = name;
        }
        public void Free()
        {
            Owned?.Dispose();
            Owned = null;
            Gpu = null;
        }
    }

    private readonly Dictionary<uint, GlBuf?> _buffers = new();
    private uint _nextBuffer = 1;
    private GlBuf? _arrayBuffer, _texBufferBinding, _otherBuffer;
    private readonly List<GlBuf> _transientBufs = new();
    private readonly TransientVertexRing _transient;

    private const BufferUsage AllUses = BufferUsage.Vertex | BufferUsage.Index | BufferUsage.Storage | BufferUsage.CopyDst | BufferUsage.CopySrc;

    public uint GenBuffer()
    {
        CheckThread();
        uint n = _nextBuffer++;
        _buffers[n] = new GlBuf(n);
        return n;
    }   // [malleus-perf] guard

    public void DeleteBuffer(uint name)
    {
        if (name == 0 || !_buffers.TryGetValue(name, out var b) || b == null)
            return;
        _buffers.Remove(name);
        if (ReferenceEquals(_arrayBuffer, b))
            _arrayBuffer = null;
        if (ReferenceEquals(_vao.Element, b))
            _vao.Element = null;
        Bury(b.Owned);
        b.Owned = null;
        b.Gpu = null;
        GpuDupes.Forget(false, name);   // [malleus-perf3]
    }

    internal GlBuf? Buf(uint name) => name != 0 && _buffers.TryGetValue(name, out var b) ? b : null;

    public void BindBuffer(BufferTargetARB target, uint name)
    {
        var b = Buf(name);
        if (name != 0 && b == null)
        {
            b = new GlBuf(name);
            _buffers[name] = b;
        }   // a name bound before GenBuffer: GL compat
        switch (target)
        {
            case BufferTargetARB.ArrayBuffer:
                _arrayBuffer = b;
                break;
            case BufferTargetARB.ElementArrayBuffer:
                if (!ReferenceEquals(_vao.Element, b))
                {
                    _vao.Element = b;
                }
                break;
            case BufferTargetARB.TextureBuffer:
                _texBufferBinding = b;
                break;
            default:
                _otherBuffer = b;
                break;
        }
    }

    private GlBuf? Bound(BufferTargetARB target) => target switch
    {
        BufferTargetARB.ArrayBuffer => _arrayBuffer,
        BufferTargetARB.ElementArrayBuffer => _vao.Element,
        BufferTargetARB.TextureBuffer => _texBufferBinding,
        _ => _otherBuffer,
    };

    public unsafe void BufferData(BufferTargetARB target, nuint size, void* data, BufferUsageARB usage)
    {
        var b = Bound(target);
        if (b == null)
        {
            WarnOnce("bufferdata-unbound", "glBufferData with no buffer bound");
            return;
        }
        ulong n = (ulong)size;
        b.Size = n;
        b.Version++;
        var src = data == null ? ReadOnlySpan<byte>.Empty : new ReadOnlySpan<byte>(data, (int)n);
        if (GpuDupes.On)
        {
            if (src.IsEmpty)
                GpuDupes.Forget(false, b.Name);
            else
                GpuDupes.Buffer(b.Name, src);
        }   // [malleus-perf3] diagnostics
        if (b.UsedSerial == Serial && _enc != null)
        {
            // GL orphaning: the open encoder still reads the old contents → new storage for this submission
            var (buf, off) = _transient.Allocate(this, Math.Max(n, 4));
            if (!src.IsEmpty)
                Upload(buf, off, src);
            b.Gpu = buf;
            b.Base = off;
            b.TransientCopy = null;   // [wave 2] moved back by a GPU copy at the end of the encoder (RecordTransientCopies)
            if (!_transientBufs.Contains(b))
                _transientBufs.Add(b);
            return;
        }
        EnsureOwned(b, n);
        b.Gpu = b.Owned;
        b.Base = 0;
        b.TransientCopy = null;
        if (!src.IsEmpty)
            Upload(b.Owned!, 0, src);
    }

    private void EnsureOwned(GlBuf b, ulong n)
    {
        ulong need = Math.Max(16, (n + 3) & ~3UL);
        if (b.Owned != null && b.OwnedCap >= need)
            return;
        Bury(b.Owned);
        ulong cap = b.Owned == null ? need : Math.Max(need, b.OwnedCap + b.OwnedCap / 2);
        b.Owned = Device.CreateBuffer(new BufferDesc(cap, AllUses, "glbuf" + b.Name));
        b.OwnedCap = cap;
    }

    public unsafe void BufferSubData(BufferTargetARB target, nint offset, nuint size, void* data)
    {
        var b = Bound(target);
        if (b == null || data == null || size == 0)
            return;
        if (b.UsedSerial == Serial && _enc != null)
        {
            HazardFlushes++;
            Flush();
        }   // earlier draws must see the old data
        if (b.Gpu == null || !ReferenceEquals(b.Gpu, b.Owned))
        {
            EnsureOwned(b, Math.Max(b.Size, (ulong)offset + size));
            b.Gpu = b.Owned;
            b.Base = 0;
        }
        b.Version++;
        Upload(b.Owned!, (ulong)offset, new ReadOnlySpan<byte>(data, (int)size));
        if (GpuDupes.On)
        {
            if (offset == 0 && (ulong)size == b.Size)
                GpuDupes.Buffer(b.Name, new ReadOnlySpan<byte>(data, (int)size));
            else
                GpuDupes.Forget(false, b.Name);
        }   // [malleus-perf3]
    }

    /// <summary>[malleus-perf] glGetBufferSubData: everything recorded so far is submitted (uploads into the buffer included),
    /// then the bytes are copied back from the GPU (blocking).</summary>
    public unsafe void GetBufferSubData(BufferTargetARB target, nint offset, nuint size, void* data)
    {
        var b = Bound(target);
        if (b == null || data == null || size == 0)
            return;
        var dst = new Span<byte>(data, (int)size);
        if (b.Gpu == null)
        {
            dst.Clear();
            return;
        }
        Flush();
        WaitPending();
        ulong off = b.Base + (ulong)offset, aligned = off & ~3UL;
        var bytes = Device.ReadBuffer(b.Gpu, aligned, ((ulong)size + (off - aligned) + 3) & ~3UL);
        bytes.AsSpan((int)(off - aligned), (int)size).CopyTo(dst);
    }

    // ── [wave 3 perf] upload arena ──────────────────────────────────────────────────────────────────────────────────
    // wgpu's queue.writeBuffer stages every call on its own (≈ 10–20 µs on Metal: a UI flushing 50 times a frame paid ~1 ms).
    // Buffer uploads are appended to a CPU arena instead and land at the next submit as ONE writeBuffer into a staging
    // buffer + one copy per upload, in a command buffer submitted right before the encoder's. That is exactly where a
    // queue.writeBuffer lands (before the submission's commands), and a destination never has draws of the open encoder
    // reading it (BufferSubData on such a buffer submits first, BufferData orphans), so the order is GL's.
    // BDV_WEBGPU_UPLOADARENA=0: direct queue writes (A/B).
    private static readonly bool UploadArenaOn = Environment.GetEnvironmentVariable("BDV_WEBGPU_UPLOADARENA") != "0";
    private byte[] _upArena = new byte[256 << 10];
    private int _upUsed;
    private List<(GpuBuffer Dst, ulong DstOffset, int SrcOffset, int Size)> _upCopies = new();
    /// <summary>[wave 3 perf] Uploads that went through the arena / direct queue writes (counters).</summary>
    public long ArenaUploads
    {
        get; private set;
    }
    public long DirectUploads
    {
        get; private set;
    }

    /// <summary>Upload <paramref name="data"/> to <paramref name="dst"/> at <paramref name="offset"/> before the commands of
    /// the next submission (queue.writeBuffer semantics), through the arena when possible.</summary>
    internal void Upload(GpuBuffer dst, ulong offset, ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
            return;
        CheckThread();   // [malleus-perf] (the arena is not thread-safe either)
        if (!UploadArenaOn || (offset & 3) != 0)
        {
            // an unaligned destination can't be a buffer copy: land the arena first, so this write stays after it
            WaitPending();   // (and never under an encoder in flight)
            if (_upCopies.Count > 0)
                SubmitUploads();
            Device.WriteBuffer(dst, offset, data);
            DirectUploads++;
            return;
        }
        int n = (data.Length + 3) & ~3;
        if (_upUsed + n > _upArena.Length)
        {
            int cap = _upArena.Length;
            while (cap < _upUsed + n)
                cap *= 2;
            Array.Resize(ref _upArena, cap);
        }
        data.CopyTo(_upArena.AsSpan(_upUsed));
        if (n != data.Length)
            _upArena.AsSpan(_upUsed + data.Length, n - data.Length).Clear();
        // consecutive uploads to one buffer that continue each other become one copy
        if (_upCopies.Count > 0 && _upCopies[^1] is var last && ReferenceEquals(last.Dst, dst) && last.DstOffset + (ulong)last.Size == offset && last.SrcOffset + last.Size == _upUsed)
            _upCopies[^1] = (dst, last.DstOffset, last.SrcOffset, last.Size + n);
        else
            _upCopies.Add((dst, offset, _upUsed, n));
        _upUsed += n;
        ArenaUploads++;
    }

    /// <summary>The arena's copies as a command buffer (null when empty): its data written to the staging buffer now.</summary>
    private GpuCommandBuffer? TakeUploads()
    {
        if (TakeUploadJob() is not { } job)
            return null;
        var cb = BuildUploads(job);
        job.Copies.Clear();
        _freeCopyLists.Push(job.Copies);   // [wave 3] recycled at once on the synchronous path (was: a new list per submit,
        return cb;                         // regrown by the next uploads: per-frame garbage)
    }

    /// <summary>The arena's data written to the staging buffer now (queue order), and its copy list (handed over: the arena
    /// continues with the other list). The copies' command buffer is built by <see cref="BuildUploads"/> — on the submission
    /// thread for an asynchronous submit.</summary>
    private (GpuBuffer Stage, List<(GpuBuffer Dst, ulong DstOffset, int SrcOffset, int Size)> Copies)? TakeUploadJob()
    {
        if (_upCopies.Count == 0)
            return null;
        ulong need = (ulong)_upUsed;
        GpuBuffer stageBuf;
        // [wyrdmark-perf-render] the upload belt: the data goes straight into a mapped chunk (no queue.writeBuffer)
        if (BeltOn && need <= BeltChunkMax && BeltTake(_upUsed) is { } chunk)
        {
            _upArena.AsSpan(0, _upUsed).CopyTo(chunk.Bytes);
            chunk.Seal();
            _beltTaken = chunk;
            stageBuf = chunk.Buffer;
            BeltJobs++;
        }
        else
        {
            if (BeltOn)
                BeltFallbacks++;
            // one staging buffer per job in flight (≤ 2, RhiGl.Async.cs): a job's data must not be overwritten before it runs
            _upStageIndex ^= 1;
            ref var stage = ref _upStages[_upStageIndex];
            if (stage == null || stage.Size < need)
            {
                Bury(stage);   // earlier submissions' copies still read it
                ulong cap = Math.Max(need, 1UL << 20);
                if (stage != null)
                    cap = Math.Max(cap, stage.Size * 2);
                stage = Device.CreateBuffer(new BufferDesc(cap, BufferUsage.CopySrc | BufferUsage.CopyDst, "gl-upload-arena"));
            }
            Device.WriteBuffer(stage, 0, _upArena.AsSpan(0, _upUsed));
            stageBuf = stage;
        }
        var copies = _upCopies;
        _upCopies = _freeCopyLists.Count > 0 ? _freeCopyLists.Pop() : new();
        // [malleus-perf2] the arena and its staging buffers grow to the largest burst (a loading frame: 64 MB in MALLEUS) and
        // used to keep that size for good — 64 MB of managed array + two staging buffers of GPU memory. After 600 jobs whose
        // largest needed a quarter of it or less, they shrink to that (a power of two, ≥ 256 KB / 1 MB): no per-frame cost,
        // the next big burst simply grows them again
        _upPeak = Math.Max(_upPeak, _upUsed);
        if (++_upJobs >= 601)   // (odd: the staging buffer in use alternates between windows)
        {
            // (only a loading-size arena shrinks, and to twice the window's peak with 4 MB kept: streaming bursts must not make it
            // shrink and regrow in a cycle — each regrowth is garbage)
            int want = (int)Math.Max(4L << 20, 2L * System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Max(1, _upPeak)));
            if (_upArena.Length >= 16 << 20 && _upArena.Length >= want * 2)
                _upArena = new byte[want];
            ulong stageWant = (ulong)want;
            for (int i = 0; i < _upStages.Length; i++)
                if (i != _upStageIndex && _upStages[i] is { } st && st.Size >= 16UL << 20 && st.Size >= stageWant * 2)
                {
                    Bury(st);
                    _upStages[i] = null;
                }
            _upJobs = 0;
            _upPeak = 0;
        }
        _upUsed = 0;
        return (stageBuf, copies);
    }
    private int _upJobs, _upPeak;   // [malleus-perf2] arena shrink window
    private readonly GpuBuffer?[] _upStages = new GpuBuffer?[2];
    private int _upStageIndex;
    /// <summary>Copy lists of finished jobs, reused by the arena.</summary>
    private readonly Stack<List<(GpuBuffer Dst, ulong DstOffset, int SrcOffset, int Size)>> _freeCopyLists = new();

    private GpuCommandBuffer BuildUploads((GpuBuffer Stage, List<(GpuBuffer Dst, ulong DstOffset, int SrcOffset, int Size)> Copies) job)
    {
        var ce = Device.CreateCommandEncoder("gl-uploads");
        foreach (var (dst, doff, soff, size) in job.Copies)
            if (!dst.IsDisposed)
                ce.CopyBufferToBuffer(job.Stage, (ulong)soff, dst, doff, (ulong)size);
        return ce.Finish();
    }


    /// <summary>Submit pending arena uploads on their own (ahead of the open encoder's submission).</summary>
    private void SubmitUploads()
    {
        WaitPending();
        if (TakeUploads() is { } cb)
        {
            Device.Submit(cb);
            RecallTaken();
        }
    }

    // ── [wyrdmark-perf-render] upload belt ─────────────────────────────────────────────────────────────────────────────
    // queue.writeBuffer stages its data in a buffer wgpu creates for that one call (a new MTLBuffer on Metal, freed when the
    // submission is done) and records the copy in a pending-writes command buffer of its own in front of the submission.
    // The arena wrote its job that way, and the uniform ring and the multi-draw args one writeBuffer each per submit. With
    // the belt the job's bytes (the ring's and the args' included: they are arena uploads now) are copied into a recycled
    // MapWrite | CopySrc chunk (GpuUploadChunk) the CPU writes directly: sealed (unmapped) before the submit, mapped again
    // right after it (wgpu completes the map once the GPU is done with it), reused once mapped. The copies are the same,
    // in the same command buffer ahead of the encoder's. Jobs over BeltChunkMax (loading bursts) keep the staging write.
    // BDV_WEBGPU_BELT=0: the queue writes (A/B; bench toggle `belt`).
    private static readonly bool BeltEnv = Environment.GetEnvironmentVariable("BDV_WEBGPU_BELT") != "0";
    /// <summary>[wyrdmark-perf-render] In-process A/B: true = the queue writes (the path before the belt).</summary>
    public static bool BeltAB;
    private bool BeltOn => BeltEnv && !BeltAB && UploadArenaOn && Device.Backend == GraphicsBackend.WebGpu;
    // chunks: 64 KB .. 8 MB (powers of two, best fit); at most 32 MB held: a bigger job, or one that finds the belt full of
    // chunks in flight, takes the staging write; a chunk idle for 600 jobs is freed (a loading burst gives its memory back)
    private const ulong BeltChunkMin = 64UL << 10, BeltChunkMax = 8UL << 20, BeltMaxBytes = 32UL << 20;
    private const long BeltIdleJobs = 600;
    private sealed class BeltChunk
    {
        public required GpuUploadChunk C; public long Last;
    }
    private readonly List<BeltChunk> _belt = new();
    private ulong _beltBytes;
    private long _beltJob;
    private GpuUploadChunk? _beltTaken;   // the chunk of the job just taken (recalled after its submit)
    private readonly System.Collections.Concurrent.ConcurrentQueue<GpuUploadChunk> _beltSubmitted = new();   // submitted by the worker
    private bool _beltNoChunks;   // the backend has none (GL)
    /// <summary>[wyrdmark-perf-render] Upload jobs through the belt / through the staging write while the belt is on (counters).</summary>
    public long BeltJobs
    {
        get; private set;
    }
    public long BeltFallbacks
    {
        get; private set;
    }
    /// <summary>[wyrdmark-perf-render] Chunks the belt holds and their bytes.</summary>
    public int BeltChunks => _belt.Count;
    public long BeltBytes => (long)_beltBytes;

    /// <summary>The smallest mapped chunk of at least <paramref name="need"/> bytes (a new one when none is free), or null.</summary>
    private GpuUploadChunk? BeltTake(int need)
    {
        if (_beltNoChunks)
            return null;
        while (_beltSubmitted.TryDequeue(out var done))
            done.Recall();
        _beltJob++;
        BeltChunk? best = null;
        foreach (var b in _belt)
            if (b.C.Capacity >= (ulong)need && (best == null || b.C.Capacity < best.C.Capacity) && b.C.Ready)
                best = b;
        if (_beltJob % BeltIdleJobs == 0)
            for (int i = _belt.Count - 1; i >= 0; i--)
                if (_belt[i] != best && _beltJob - _belt[i].Last >= BeltIdleJobs && _belt[i].C.Ready)
                {
                    _beltBytes -= _belt[i].C.Capacity;
                    _belt[i].C.Dispose();
                    _belt.RemoveAt(i);
                }
        ulong cap = Math.Max(BeltChunkMin, System.Numerics.BitOperations.RoundUpToPowerOf2((ulong)need));
        // a chunk over 4× this job's size (a loading burst's, past 1 MB) is not worn down by small jobs while there is room
        // for a right-sized one: it goes idle and is freed, the belt keeps the steady state's size
        if (best != null && !(best.C.Capacity > 4 * cap && best.C.Capacity > 1UL << 20 && _beltBytes + cap <= BeltMaxBytes))
        {
            best.Last = _beltJob;
            return best.C;
        }
        while (_beltBytes + cap > BeltMaxBytes)
        {
            // full: free the largest idle chunk (it did not fit this job), else this job takes the staging write
            BeltChunk? idle = null;
            foreach (var b in _belt)
            if ((idle == null || b.C.Capacity > idle.C.Capacity) && b.C.Ready)
                idle = b;
            if (idle == null)
                return null;
            _beltBytes -= idle.C.Capacity;
            idle.C.Dispose();
            _belt.Remove(idle);
        }
        var chunk = Device.CreateUploadChunk(cap, "gl-upload-belt");
        if (chunk == null)
        {
            _beltNoChunks = true;
            return null;
        }
        if (!chunk.Ready)
        {
            chunk.Dispose();
            return null;
        }
        _belt.Add(new BeltChunk { C = chunk, Last = _beltJob });
        _beltBytes += chunk.Capacity;
        return chunk;
    }

    /// <summary>After the synchronous submit of the job just taken: map its chunk again.</summary>
    private void RecallTaken()
    {
        if (_beltTaken is { } c)
        {
            _beltTaken = null;
            c.Recall();
        }
    }

    private void DisposeBelt()
    {
        foreach (var b in _belt)
            b.C.Dispose();
        _belt.Clear();
        _beltBytes = 0;
    }

    /// <summary>[wave 2] Right before a submit (no pass open): record GPU copies of orphaned buffers' data from the transient
    /// ring back into their owned storage, after every pass of the encoder — earlier draws read the old contents (GL's
    /// order), the next submission the new ones. Replaces wave 1's CPU copy + upload after the submit.</summary>
    private void RecordTransientCopies(GpuCommandEncoder enc)
    {
        foreach (var b in _transientBufs)
        {
            if (b.Gpu == null || ReferenceEquals(b.Gpu, b.Owned) || b.Size == 0)
                continue;
            EnsureOwned(b, b.Size);
            enc.CopyBufferToBuffer(b.Gpu, b.Base, b.Owned!, 0, (b.Size + 3) & ~3UL);
        }
    }

    /// <summary>After a submit, buffers whose data sat in the transient ring move back into owned storage.</summary>
    private void PromoteTransientBuffers()
    {
        foreach (var b in _transientBufs)
        {
            if (!ReferenceEquals(b.Gpu, b.Owned) && b.Gpu != null)
            {
                EnsureOwned(b, b.Size);
                if (b.TransientCopy != null)
                    Device.WriteBuffer(b.Owned!, 0, b.TransientCopy);
                b.Gpu = b.Owned;
                b.Base = 0;
                b.TransientCopy = null;
            }
        }
        _transientBufs.Clear();
    }

    // ── vertex arrays ───────────────────────────────────────────────────────────────────────────────────────────────

    internal struct Attrib
    {
        public bool Enabled, Integer, Normalized;
        public GlBuf? Buffer;
        public int Size, Stride;
        public VertexAttribPointerType Type;
        public long Offset;
        public int Divisor;
    }

    /// <summary>The RHI vertex input of a vertex array: one slot per (buffer, stride, step) group.</summary>
    internal sealed class VaoLayout
    {
        public VertexBufferLayout[] Buffers = Array.Empty<VertexBufferLayout>();
        public GlBuf[] Sources = Array.Empty<GlBuf>();
        public long[] RelOffsets = Array.Empty<long>();
        /// <summary>Byte offsets for SetVertexBuffer (source base + group base), refreshed per draw.</summary>
        public long[] Offsets = Array.Empty<long>();
        public string Key = "";
        /// <summary>[wave 2] This layout with every per-vertex buffer stepping per instance: GL_POINTS drawn as 6-vertex
        /// quads × N instances (point sprites). Shares the source / offset arrays.</summary>
        public VaoLayout Sprite => _sprite ??= new VaoLayout
        {
            Buffers = Buffers.Select(b => b.StepMode == VertexStepMode.Instance ? b : new VertexBufferLayout { Stride = b.Stride, StepMode = VertexStepMode.Instance, Attributes = b.Attributes }).ToArray(),
            Sources = Sources,
            RelOffsets = RelOffsets,
            Offsets = Offsets,
            Key = string.Intern(Key + "|sprite"),
        };
        private VaoLayout? _sprite;

        /// <summary>[wave 3 perf] Locations this layout feeds (bit per location).</summary>
        public uint AttrMask;
        // [wave 3] the derived layouts of every program input mask this layout was drawn with (a vertex array drawn by
        // programs with different inputs no longer rebuilds one cached entry back and forth)
        private Dictionary<uint, (VaoLayout Layout, int[] Slots)>? _fors;

        /// <summary>[wave 3 perf] This layout restricted to the locations a program reads (<paramref name="mask"/>): attributes the
        /// program ignores (a VAO keeps whatever an earlier program pointed at, e.g. an instanced component's per-instance
        /// stream) are dropped with their slots. WebGPU requires every instance-rate buffer of a pipeline to hold
        /// firstInstance + instanceCount records, so a stale small stream would invalidate (wgpu: skip) an indirect draw at a
        /// large firstInstance. Offsets are refreshed from this layout's. Allocation-free once a mask was seen.</summary>
        public VaoLayout For(uint mask)
        {
            if ((AttrMask & ~mask) == 0)
                return this;
            _fors ??= new Dictionary<uint, (VaoLayout, int[])>();
            if (!_fors.TryGetValue(mask, out var e))
                _fors[mask] = e = Derive(mask);
            var f = e.Layout;
            var sl = e.Slots;
            for (int k = 0; k < sl.Length; k++)
                f.Offsets[k] = Offsets[sl[k]];
            return f;
        }

        // (a method of its own: the lambdas capture the mask, and C# allocates such a closure at the START of the method that
        // declares them — in For itself that was ~30 B of garbage on every draw)
        private (VaoLayout Layout, int[] Slots) Derive(uint mask)
        {
            var bufs = new List<VertexBufferLayout>();
            var slots = new List<int>();
            var key = new System.Text.StringBuilder(Key).Append("|m").Append(mask);
            for (int i = 0; i < Buffers.Length; i++)
            {
                var keep = Buffers[i].Attributes.Where(a => (mask & (1u << a.Location)) != 0).ToArray();
                if (keep.Length == 0)
                    continue;
                bufs.Add(keep.Length == Buffers[i].Attributes.Length ? Buffers[i] : new VertexBufferLayout { Stride = Buffers[i].Stride, StepMode = Buffers[i].StepMode, Attributes = keep });
                slots.Add(i);
            }
            var fs = slots.ToArray();
            var lay = new VaoLayout
            {
                Buffers = bufs.ToArray(),
                Sources = fs.Select(i => Sources[i]).ToArray(),
                RelOffsets = fs.Select(i => RelOffsets[i]).ToArray(),
                Offsets = new long[fs.Length],
                Key = string.Intern(key.ToString()),
            };
            foreach (var b in lay.Buffers)
            foreach (var a in b.Attributes)
                lay.AttrMask |= 1u << a.Location;
            return (lay, fs);
        }
    }

    internal sealed class GlVao
    {
        public readonly uint Name;
        public readonly Attrib[] A = new Attrib[16];
        public GlBuf? Element;
        public int Version = 1;
        private int _layoutVersion;
        private VaoLayout? _layout;
        private int[] _bufVersions = Array.Empty<int>();
        public GlVao(uint name)
        {
            Name = name;
        }

        public VaoLayout? Layout(RhiGl gl)
        {
            if (_layout == null || _layoutVersion != Version)
            {
                _layout = Cached(gl);
                _layoutVersion = Version;
            }
            var l = _layout;
            if (l == null)
                return null;
            for (int i = 0; i < l.Sources.Length; i++)
                l.Offsets[i] = (long)l.Sources[i].Base + l.RelOffsets[i];
            return l;
        }

        // [malleus-flora] the layouts this vertex array was drawn with, by attribute state: a mesh whose attribute pointers are
        // re-specified / toggled between draws (instance streams of instanced components — one shared mesh drawn by many
        // components points its instance locations at each component's buffers in turn —, programs reading different
        // locations in the colour and shadow passes) took a full Build — lists, closures, key strings — on EVERY draw
        // (~220 KB of garbage per frame with MALLEUS's tree + foliage pools). A miss builds and remembers (≤ 1024 states,
        // then the cache starts over). [malleus-roads] 1024, not 256: a mesh shared by hundreds of instanced stream cells
        // (roadside props, fences) has one state per cell, and 256 cleared the cache every frame.
        private Dictionary<long, (Attrib[] State, VaoLayout? Layout)>? _cache;
        private VaoLayout? Cached(RhiGl gl)
        {
            long sig = 17;
            for (int i = 0; i < A.Length; i++)
            {
                ref var a = ref A[i];
                if (!a.Enabled || a.Buffer == null)
                {
                    sig = sig * 31 + i;
                    continue;
                }
                sig = sig * 31 + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(a.Buffer);
                sig = sig * 31 + a.Size;
                sig = sig * 31 + (int)a.Type;
                sig = sig * 31 + a.Stride;
                sig = sig * 31 + a.Offset;
                sig = sig * 31 + (a.Divisor * 4 + (a.Integer ? 1 : 0) + (a.Normalized ? 2 : 0));
            }
            _cache ??= new Dictionary<long, (Attrib[], VaoLayout?)>();
            if (_cache.TryGetValue(sig, out var hit) && Same(hit.State))
                return hit.Layout;
            var made = Build(gl);
            if (_cache.Count >= 1024)
                _cache.Clear();
            _cache[sig] = ((Attrib[])A.Clone(), made);
            return made;
        }
        private bool Same(Attrib[] s)
        {
            for (int i = 0; i < A.Length; i++)
            {
                ref var a = ref A[i];
                ref var b = ref s[i];
                bool ea = a.Enabled && a.Buffer != null, eb = b.Enabled && b.Buffer != null;
                if (ea != eb)
                    return false;
                if (!ea)
                    continue;
                if (!ReferenceEquals(a.Buffer, b.Buffer) || a.Size != b.Size || a.Type != b.Type || a.Stride != b.Stride || a.Offset != b.Offset
                    || a.Divisor != b.Divisor || a.Integer != b.Integer || a.Normalized != b.Normalized)
                    return false;
            }
            return true;
        }

        private VaoLayout? Build(RhiGl gl)
        {
            var groups = new List<(GlBuf buf, int stride, int div, List<(int loc, Attrib a)> attrs)>();
            for (int loc = 0; loc < A.Length; loc++)
            {
                var a = A[loc];
                if (!a.Enabled || a.Buffer == null)
                    continue;
                int stride = a.Stride != 0 ? a.Stride : a.Size * TypeSize(a.Type);
                int div = Math.Min(a.Divisor, 1);
                if (a.Divisor > 1)
                    gl.WarnOnce("divisor", $"vertex attribute divisor {a.Divisor} > 1 is not supported on WebGPU (drawn as 1)");
                var g = groups.FindIndex(x => ReferenceEquals(x.buf, a.Buffer) && x.stride == stride && x.div == div);
                if (g < 0)
                {
                    groups.Add((a.Buffer, stride, div, new List<(int, Attrib)>()));
                    g = groups.Count - 1;
                }
                groups[g].attrs.Add((loc, a));
            }
            var buffers = new List<VertexBufferLayout>();
            var sources = new List<GlBuf>();
            var rel = new List<long>();
            var key = new System.Text.StringBuilder();
            foreach (var (buf, stride, div, attrs) in groups)
            {
                long min = long.MaxValue;
                foreach (var (_, a) in attrs)
                    min = Math.Min(min, a.Offset);
                bool fits = true;
                foreach (var (_, a) in attrs)
                if (a.Offset - min + a.Size * TypeSize(a.Type) > stride && stride > 0)
                    fits = false;
                if (fits)
                    Add(buf, stride, div, min, attrs);
                else
                foreach (var e in attrs)
                    Add(buf, stride, div, e.a.Offset, new List<(int, Attrib)> { e });
            }
            void Add(GlBuf buf, int stride, int div, long baseOff, List<(int loc, Attrib a)> attrs)
            {
                var va = new List<VertexAttribute>(attrs.Count);
                key.Append('[').Append(stride).Append(div == 1 ? 'i' : 'v');
                foreach (var (loc, a) in attrs)
                {
                    var f = Format(a);
                    if (f == null)
                    {
                        gl.WarnOnce("vfmt-" + a.Type + a.Size, $"vertex attribute {a.Type}x{a.Size}{(a.Normalized ? " normalized" : "")} has no WebGPU format: dropped");
                        continue;
                    }
                    va.Add(new VertexAttribute(loc, f.Value, (int)(a.Offset - baseOff)));
                    key.Append(loc).Append(':').Append((int)f.Value).Append('@').Append(a.Offset - baseOff).Append(',');
                }
                key.Append(']');
                buffers.Add(new VertexBufferLayout { Stride = stride, StepMode = div == 1 ? VertexStepMode.Instance : VertexStepMode.Vertex, Attributes = va.ToArray() });
                sources.Add(buf);
                rel.Add(baseOff);
            }
            int maxVb = gl.Device.Caps.MaxVertexBuffers;
            if (buffers.Count > maxVb)
            {
                gl.WarnOnce("vbuffers", $"a vertex array needs {buffers.Count} vertex buffers (this adapter allows {maxVb}): skipped");
                return null;
            }
            var made = new VaoLayout
            {
                Buffers = buffers.ToArray(),
                Sources = sources.ToArray(),
                RelOffsets = rel.ToArray(),
                Offsets = new long[sources.Count],
                Key = string.Intern(key.ToString()),
            };
            foreach (var b in made.Buffers)
            foreach (var a in b.Attributes)
                made.AttrMask |= 1u << a.Location;   // [wave 3 perf]
            return made;
        }

        private static int TypeSize(VertexAttribPointerType t) => t switch
        {
            VertexAttribPointerType.Byte or VertexAttribPointerType.UnsignedByte => 1,
            VertexAttribPointerType.Short or VertexAttribPointerType.UnsignedShort or VertexAttribPointerType.HalfFloat => 2,
            VertexAttribPointerType.Double => 8,
            _ => 4,
        };

        private static VertexFormat? Format(in Attrib a)
        {
            switch (a.Type)
            {
                case VertexAttribPointerType.Float:
                    return a.Size switch
                    {
                        1 => VertexFormat.Float32,
                        2 => VertexFormat.Float32x2,
                        3 => VertexFormat.Float32x3,
                        _ => VertexFormat.Float32x4
                    };
                case VertexAttribPointerType.Int when a.Integer:
                    return a.Size switch
                    {
                        1 => VertexFormat.Sint32,
                        2 => VertexFormat.Sint32x2,
                        3 => VertexFormat.Sint32x3,
                        _ => VertexFormat.Sint32x4
                    };
                case VertexAttribPointerType.UnsignedInt when a.Integer:
                    return a.Size switch
                    {
                        1 => VertexFormat.Uint32,
                        2 => VertexFormat.Uint32x2,
                        3 => VertexFormat.Uint32x3,
                        _ => VertexFormat.Uint32x4
                    };
                case VertexAttribPointerType.UnsignedByte when a.Size == 4 && a.Normalized && !a.Integer:
                    return VertexFormat.Unorm8x4;
                case VertexAttribPointerType.UnsignedByte when a.Size == 4 && a.Integer:
                    return VertexFormat.Uint8x4;
                // [malleus-perf] compact vertex formats (Mesh.GpuFormat): normalized 8 / 16-bit integers and half floats
                case VertexAttribPointerType.Byte when a.Size == 4 && a.Normalized && !a.Integer:
                    return VertexFormat.Snorm8x4;
                case VertexAttribPointerType.UnsignedShort when a.Normalized && !a.Integer && a.Size is 2 or 4:
                    return a.Size == 2 ? VertexFormat.Unorm16x2 : VertexFormat.Unorm16x4;
                case VertexAttribPointerType.Short when a.Normalized && !a.Integer && a.Size is 2 or 4:
                    return a.Size == 2 ? VertexFormat.Snorm16x2 : VertexFormat.Snorm16x4;
                case VertexAttribPointerType.HalfFloat when !a.Integer && a.Size is 2 or 4:
                    return a.Size == 2 ? VertexFormat.Float16x2 : VertexFormat.Float16x4;
                default:
                    return null;
            }
        }
    }

    private readonly Dictionary<uint, GlVao?> _vaos = new();
    private uint _nextVao = 1;
    private readonly GlVao _defaultVao;
    private GlVao _vao = null!;

    public uint GenVertexArray()
    {
        uint n = _nextVao++;
        _vaos[n] = new GlVao(n);
        return n;
    }
    public void DeleteVertexArray(uint name)
    {
        if (name == 0 || !_vaos.TryGetValue(name, out var v) || v == null)
            return;
        _vaos.Remove(name);
        if (ReferenceEquals(_vao, v))
            _vao = _defaultVao;
    }
    public void BindVertexArray(uint name)
    {
        if (name == 0)
        {
            _vao = _defaultVao;
            return;
        }
        if (!_vaos.TryGetValue(name, out var v) || v == null)
        {
            v = new GlVao(name);
            _vaos[name] = v;
        }
        _vao = v;
    }
    public void EnableVertexAttribArray(uint loc)
    {
        if (loc < 16 && !_vao.A[loc].Enabled)
        {
            _vao.A[loc].Enabled = true;
            _vao.Version++;
        }
    }
    public void DisableVertexAttribArray(uint loc)
    {
        if (loc < 16 && _vao.A[loc].Enabled)
        {
            _vao.A[loc].Enabled = false;
            _vao.Version++;
        }
    }
    public void VertexAttribPointer(uint loc, int size, VertexAttribPointerType type, bool normalized, int stride, long offset)
        => SetPointer(loc, size, type, normalized, stride, offset, integer: false);
    public void VertexAttribIPointer(uint loc, int size, VertexAttribIType type, int stride, long offset)
        => SetPointer(loc, size, (VertexAttribPointerType)(int)type, false, stride, offset, integer: true);
    private void SetPointer(uint loc, int size, VertexAttribPointerType type, bool normalized, int stride, long offset, bool integer)
    {
        if (loc >= 16)
            return;
        ref var a = ref _vao.A[loc];
        // [malleus-flora] re-specifying an unchanged pointer is a no-op (GL): keep the layout. Renderers re-point instance /
        // custom attribute streams on every draw; each bump rebuilt the VAO layout (lists, closures, key strings) —
        // ~200 KB of garbage per frame with MALLEUS's tree and foliage pools on WebGPU.
        if (ReferenceEquals(a.Buffer, _arrayBuffer) && a.Size == size && a.Type == type && a.Normalized == normalized && a.Stride == stride && a.Offset == offset && a.Integer == integer)
            return;
        a.Buffer = _arrayBuffer;
        a.Size = size;
        a.Type = type;
        a.Normalized = normalized;
        a.Stride = stride;
        a.Offset = offset;
        a.Integer = integer;
        _vao.Version++;
    }
    public void VertexAttribDivisor(uint loc, uint divisor)
    {
        if (loc >= 16 || _vao.A[loc].Divisor == (int)divisor)
            return;
        _vao.A[loc].Divisor = (int)divisor;
        _vao.Version++;
    }
}

/// <summary>[webgpu] Per-submission linear allocator for streamed vertex/index/storage data (GL orphaning): regions stay valid
/// until the next submit. Grows by adding blocks; 256-byte aligned (storage-offset safe).</summary>
internal sealed class TransientVertexRing : IDisposable
{
    private readonly GpuDevice _d;
    private readonly List<GpuBuffer> _blocks = new();
    private int _block;
    private ulong _used;
    private const ulong BlockSize = 4 << 20;

    public TransientVertexRing(GpuDevice d)
    {
        _d = d;
    }

    public (GpuBuffer buffer, ulong offset) Allocate(RhiGl owner, ulong size)
    {
        size = (size + 255) & ~255UL;
        if (size > BlockSize)
        {
            var big = _d.CreateBuffer(new BufferDesc(size, BufferUsage.Vertex | BufferUsage.Index | BufferUsage.Storage | BufferUsage.CopyDst | BufferUsage.CopySrc, "transient-big"));
            owner.Bury(big);
            return (big, 0);
        }
        while (true)
        {
            if (_block >= _blocks.Count)
                _blocks.Add(_d.CreateBuffer(new BufferDesc(BlockSize, BufferUsage.Vertex | BufferUsage.Index | BufferUsage.Storage | BufferUsage.CopyDst | BufferUsage.CopySrc, "transient")));
            if (_used + size <= BlockSize)
            {
                ulong off = _used;
                _used += size;
                return (_blocks[_block], off);
            }
            _block++;
            _used = 0;
        }
    }

    public void Reset()
    {
        _block = 0;
        _used = 0;
    }

    public void Dispose()
    {
        foreach (var b in _blocks)
            b.Dispose();
        _blocks.Clear();
    }
}
