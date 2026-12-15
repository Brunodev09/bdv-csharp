// [wyrdmark-streaming] World streaming: the value types a layer sees (chunk, cancel token, build context, focus) and the
// GPU fence the renderer half resolves. Doc: docs/native/streaming.md.
using System.Numerics;

namespace BdvEngine
{
    /// <summary>[wyrdmark-streaming] A pending GPU upload (BdvEngine's <c>GpuUploads</c> hands them out): <see cref="IsDone"/> once
    /// the data is on the GPU. <c>default</c> is done. Without a renderer (a dedicated server) every fence is done.</summary>
    public readonly struct GpuFence : IEquatable<GpuFence>
    {
        internal readonly long Id;
        internal GpuFence(long id)
        {
            Id = id;
        }
        public static GpuFence Done => default;
        public bool IsDone => Id == 0 || Resolver == null || Resolver(Id);
        /// <summary>Installed by BdvEngine (GpuUploads): is the upload with this id done?</summary>
        internal static Func<long, bool>? Resolver;
        public bool Equals(GpuFence o) => Id == o.Id;
        public override bool Equals(object? o) => o is GpuFence f && f.Id == Id;
        public override int GetHashCode() => Id.GetHashCode();
        public override string ToString() => Id == 0 ? "fence(done)" : $"fence({Id}{(IsDone ? " done" : "")})";
    }
}

namespace BdvEngine.Streaming
{
    /// <summary>[wyrdmark-streaming] One square, world-aligned chunk of a layer: indices (<see cref="X"/>, <see cref="Z"/>), edge
    /// <see cref="Size"/> (m), the <see cref="Lod"/> it is built at and the <see cref="Version"/> (bumped by
    /// <see cref="WorldStreamer.Invalidate"/>). World XZ covered: [X·Size, (X+1)·Size) × [Z·Size, (Z+1)·Size).</summary>
    public readonly struct StreamChunk : IEquatable<StreamChunk>
    {
        public readonly int X, Z, Lod, Version;
        public readonly float Size;
        public StreamChunk(int x, int z, float size, int lod = 0, int version = 0)
        {
            X = x;
            Z = z;
            Size = size;
            Lod = lod;
            Version = version;
        }
        public float MinX => X * Size;
        public float MinZ => Z * Size;
        public float MaxX => (X + 1) * Size;
        public float MaxZ => (Z + 1) * Size;
        public Vector2 Min => new(MinX, MinZ);
        public Vector2 Center => new((X + 0.5f) * Size, (Z + 0.5f) * Size);
        /// <summary>(X, Z) packed in a long: unique per layer.</summary>
        public long Key => Pack(X, Z);
        public static long Pack(int x, int z) => ((long)x << 32) | (uint)z;
        public static (int X, int Z) Unpack(long key) => ((int)(key >> 32), (int)(uint)key);
        public bool Equals(StreamChunk o) => X == o.X && Z == o.Z && Lod == o.Lod && Version == o.Version && Size == o.Size;
        public override bool Equals(object? o) => o is StreamChunk c && Equals(c);
        public override int GetHashCode() => HashCode.Combine(X, Z, Lod, Version);
        public override string ToString() => $"chunk({X},{Z} {Size}m lod {Lod} v{Version})";
    }

    /// <summary>[wyrdmark-streaming] Handed to a worker-thread <c>Prepare</c>: <see cref="IsCancelled"/> turns true when the chunk
    /// is no longer wanted (out of range, replaced, invalidated, the streamer cleared). Long prepares poll it and return early;
    /// the result is discarded either way.</summary>
    public readonly struct StreamCancel
    {
        private readonly ChunkSlot? _slot; private readonly int _gen;
        internal StreamCancel(ChunkSlot slot, int gen)
        {
            _slot = slot;
            _gen = gen;
        }
        public bool IsCancelled => _slot != null && (Volatile.Read(ref _slot.CancelGen) != _gen || Jobs.IsCancellationRequested);
    }

    /// <summary>[wyrdmark-streaming] Handed to a main-thread <c>Build</c>: <see cref="Await"/> GPU fences (the chunk turns Ready —
    /// shown — once they are all done, so it appears whole), how much of this frame's budget is left (a sliced build decides how
    /// much to do), how many frames this build already ran, whether it replaces an older version of the chunk (LOD change,
    /// invalidation: the old one stays shown until this one is Ready).</summary>
    public readonly struct StreamBuild
    {
        private readonly ChunkSlot _slot; private readonly long _deadline;
        internal StreamBuild(ChunkSlot slot, long deadlineTicks)
        {
            _slot = slot;
            _deadline = deadlineTicks;
        }
        /// <summary>Ready waits for this fence (call any number of times).</summary>
        public void Await(GpuFence fence)
        {
            if (fence.Id != 0)
                _slot.AddFence(fence);
        }
        /// <summary>Milliseconds left of this frame's streaming budget (≤ 0: over it — finish a slice and return false).</summary>
        public double TimeLeftMs => (_deadline - System.Diagnostics.Stopwatch.GetTimestamp()) * WorldStreamer.MsPerTick;
        /// <summary>Earlier frames this build returned false (0 on the first call).</summary>
        public int Slice => _slot.BuildSlices;
        /// <summary>True when this build replaces a version of the chunk that is still shown.</summary>
        public bool Replacing => _slot.Replaces != null;
    }

    /// <summary>[wyrdmark-streaming] A point the streamer prioritises around: the camera / player (and, on a server, every player).
    /// <see cref="Velocity"/> drives the prefetch window, <see cref="Forward"/> the view-direction bias; Y is ignored (chunks
    /// are 2D) except that a high focus (flying) widens nothing — layers decide their own radius.</summary>
    public struct StreamFocus
    {
        public Vector3 Position, Forward, Velocity;
        public bool Active;
        public StreamFocus(Vector3 position, Vector3 forward = default, Vector3 velocity = default)
        {
            Position = position;
            Forward = forward;
            Velocity = velocity;
            Active = true;
        }
    }

    /// <summary>[wyrdmark-streaming] Per-layer statistics (plain fields: the editor and the dev HUD read them). Counts are the
    /// chunks in each phase now; totals count since the layer was added; times are main-thread / worker milliseconds.</summary>
    public sealed class StreamLayerStats
    {
        public int Wanted, Queued, Preparing, Prepared, Building, Uploading, Resident, Releasing;
        public long Prepares, Builds, Releases, Cancelled, Discarded, Swaps, Faults, Slices;
        public double PrepareMsAvg, PrepareMsMax, BuildMsAvg, BuildMsMax, ReleaseMsAvg;
        /// <summary>Main-thread ms this layer's builds + releases took in the last frame.</summary>
        public double FrameMs;
        public override string ToString() =>
            $"wanted {Wanted} resident {Resident} · q {Queued} prep {Preparing} ready {Prepared} build {Building} up {Uploading} rel {Releasing} · " +
            $"built {Builds} released {Releases} cancelled {Cancelled} discarded {Discarded} swaps {Swaps} · prepare {PrepareMsAvg:F2}/{PrepareMsMax:F1} ms · build {BuildMsAvg:F3}/{BuildMsMax:F2} ms";
    }
}
