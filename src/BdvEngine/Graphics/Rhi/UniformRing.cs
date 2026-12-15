using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BdvEngine.Rhi;

/// <summary>[webgpu] Per-frame uniform memory: draws append their std140 blocks to a CPU staging array (lock-free, so
/// worker threads can encode too); <see cref="Flush"/> uploads the used range in ONE WriteBuffer before the frame's
/// Submit, and bindings select each block with a dynamic offset. Rotates through <c>frames</c> GPU buffers so the GL
/// backend never overwrites a range an in-flight frame still reads (WebGPU's queue writes are already ordered).
/// Capacity grows between frames when a frame overflowed (bind groups made over <see cref="Buffer"/> must then be
/// rebuilt: check <see cref="Version"/>).</summary>
public sealed class UniformRing : IDisposable
{
    private readonly GpuDevice _d;
    private readonly int _frames;
    private GpuBuffer[] _buffers;
    private byte[] _staging;
    private int _used;
    private int _frame;
    private bool _overflowed;
    public int Alignment
    {
        get;
    }
    public int Capacity => _staging.Length;
    /// <summary>Bumped whenever the buffers are recreated (grown).</summary>
    public int Version
    {
        get; private set;
    }
    /// <summary>[wave 3 perf] This frame overflowed: <see cref="NextFrame"/> replaces (disposes) the buffers.</summary>
    public bool Overflowed => _overflowed;
    /// <summary>Bytes appended this frame.</summary>
    public int Used => Volatile.Read(ref _used);

    public UniformRing(GpuDevice d, int capacity = 4 << 20, int frames = 3)
    {
        _d = d;
        _frames = frames;
        Alignment = Math.Max(256, d.Caps.MinUniformBufferOffsetAlignment);
        _staging = GC.AllocateUninitializedArray<byte>(capacity, pinned: true);
        _buffers = CreateBuffers(capacity);
    }

    private GpuBuffer[] CreateBuffers(int capacity)
    {
        var b = new GpuBuffer[_frames];
        for (int i = 0; i < _frames; i++)
            b[i] = _d.CreateBuffer(new BufferDesc((ulong)capacity, BufferUsage.Uniform | BufferUsage.CopyDst, $"uniform-ring-{i}"));
        return b;
    }

    /// <summary>The GPU buffer this frame's offsets point into.</summary>
    public GpuBuffer Buffer => _buffers[_frame];
    /// <summary>All rotation buffers (make one bind group per buffer).</summary>
    public IReadOnlyList<GpuBuffer> Buffers => _buffers;
    public int FrameSlot => _frame;

    /// <summary>Reserve <paramref name="size"/> bytes; returns the staging span to fill and its dynamic offset.</summary>
    public Span<byte> Allocate(int size, out uint offset)
    {
        int aligned = (size + Alignment - 1) & ~(Alignment - 1);
        int end = Interlocked.Add(ref _used, aligned);
        if (end > _staging.Length)
        {
            _overflowed = true;
            offset = 0;   // overflow: alias the start (wrong values for this frame only; capacity doubles next frame)
            return _scratch.Length >= size ? _scratch.AsSpan(0, size) : (_scratch = new byte[size * 2]).AsSpan(0, size);
        }
        int start = end - aligned;
        offset = (uint)start;
        return _staging.AsSpan(start, size);
    }
    private byte[] _scratch = new byte[1024];

    public uint Push(ReadOnlySpan<byte> data)
    {
        data.CopyTo(Allocate(data.Length, out uint off));
        return off;
    }

    public uint Push<T>(in T value) where T : unmanaged => Push(MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in value)));

    /// <summary>[wyrdmark-perf-render] The bytes <see cref="Flush"/> would write (for a caller that uploads them its own way).</summary>
    public ReadOnlySpan<byte> PendingBytes => _staging.AsSpan(0, Math.Min(_used, _staging.Length));

    /// <summary>Upload everything appended this frame. Call once, after encoding and before Submit.</summary>
    public void Flush()
    {
        int used = Math.Min(_used, _staging.Length);
        if (used > 0)
            _d.WriteBuffer(Buffer, 0, _staging.AsSpan(0, used));
    }

    /// <summary>Start the next frame: rotate the buffer, reset the cursor, grow if the last frame overflowed.</summary>
    public void NextFrame()
    {
        if (_overflowed)
        {
            int cap = _staging.Length * 2;
            while (cap < _used)
                cap *= 2;
            foreach (var b in _buffers)
                b.Dispose();
            _staging = GC.AllocateUninitializedArray<byte>(cap, pinned: true);
            _buffers = CreateBuffers(cap);
            _overflowed = false;
            Version++;
        }
        _frame = (_frame + 1) % _frames;
        _used = 0;
    }

    public void Dispose()
    {
        foreach (var b in _buffers)
            b.Dispose();
    }
}
