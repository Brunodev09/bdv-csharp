namespace BdvEngine.Rhi;

// [wave 3 perf] Parallel command encoding for the GL-model context (docs/WEBGPU.md, package 11). wgpu v29 records a pass
// cheaply and does the real work — validation + encoding for Metal — in CommandEncoder.Finish, then Queue.Submit. RhiGl
// records the frame on the main thread (GL's model is one serial command stream), but it can hand a finished stretch of
// the frame to a worker thread that runs Finish + Submit while the main thread records the rest: at a pass boundary, once
// the open encoder holds enough work (AsyncSplitCost: draws + 8 per pass) and the worker is idle, the encoder is
// submitted asynchronously and a new one is opened. Ordering stays GL's / the queue's:
//   * at most two encoders are in flight, finished + submitted in order by one worker; every other submit (Flush, the end
//     of the frame, a hazard) first waits for them, so Flush() returns with everything submitted (presenting, readbacks,
//     EndFrame);
//   * queue writes made while they are in flight never touch what they read: buffer uploads go through the upload arena
//     (one staging buffer per job in flight; the data lands with the job's own copies), a texture upload into a texture
//     they read waits for them (WaitPendingFor), the uniform ring rotates per submit (3 buffers), and an encoder using the
//     multi-draw indirect ring (one buffer) is only split off when nothing is in flight;
//   * objects buried while they were recorded (Bury) are disposed after their submit.
// Encoders using GPU timer queries are submitted synchronously. BDV_WEBGPU_ASYNC=0 turns it off (A/B).
public sealed partial class RhiGl
{
    private static readonly bool AsyncEnv = Environment.GetEnvironmentVariable("BDV_WEBGPU_ASYNC") != "0";
    /// <summary>Hand finished stretches of the frame to the submission thread (WebGPU only).</summary>
    public bool AsyncSubmit { get; set; } = AsyncEnv;
    internal const int AsyncSplitCostDefault = 64;
    /// <summary>[wyrdmark-perf-render] The open encoder's cost (draws + 8 per pass) at which a stretch goes to the worker;
    /// <c>BDV_WEBGPU_SPLIT_COST</c> (default 64), bench toggle <c>fewsplits</c> (only the 24-pass splits): measuring submits per frame.</summary>
    internal static int AsyncSplitCost = int.TryParse(Environment.GetEnvironmentVariable("BDV_WEBGPU_SPLIT_COST"), out var sc) && sc > 0 ? sc : AsyncSplitCostDefault;
    private static readonly int MaxJobsInFlight = Math.Clamp(int.TryParse(Environment.GetEnvironmentVariable("BDV_WEBGPU_ASYNC_DEPTH"), out var d) ? d : 2, 1, 2);
    private int _encCost;   // draws + 8 per pass recorded into the open encoder

    private sealed class SubmitJob
    {
        public GpuCommandEncoder Enc = null!;
        public (GpuBuffer Stage, List<(GpuBuffer Dst, ulong DstOffset, int SrcOffset, int Size)> Copies)? Uploads;
        public GpuUploadChunk? Chunk;   // [wyrdmark-perf-render] the upload belt chunk the copies read (recalled after the submit)
    }
    private Thread? _submitThread;
    private readonly SemaphoreSlim _submitGo = new(0);
    private readonly ManualResetEventSlim _allDone = new(true);
    private readonly Queue<SubmitJob> _jobs = new();
    private readonly Stack<SubmitJob> _freeJobs = new();   // [wyrdmark-perf-render] finished jobs, reused (guarded by _jobLock)
    private readonly object _jobLock = new();
    private int _jobsInFlight;          // queued or running (guarded by _jobLock)
    private Exception? _jobError;
    private bool _pendingActive;
    private long _pendingFirst = -1;    // serial of the oldest encoder in flight
    private readonly List<IDisposable> _pendingGrave = new();
    private readonly List<List<(GpuBuffer Dst, ulong DstOffset, int SrcOffset, int Size)>> _doneCopyLists = new();
    private volatile bool _submitStop;
    /// <summary>[stats] Encoders submitted by the worker / main-thread waits for it.</summary>
    public long AsyncSubmits
    {
        get; private set;
    }
    public long AsyncWaits
    {
        get; private set;
    }

    private bool AsyncAvailable => AsyncSubmit && Device.Backend == GraphicsBackend.WebGpu;

    private int JobsInFlight
    {
        get
        {
            lock (_jobLock)
                return _jobsInFlight;
        }
    }

    /// <summary>Another stretch can be handed to the worker now (fewer than <see cref="MaxJobsInFlight"/> in flight; with
    /// the multi-draw indirect ring in use, none — its single buffer is rewritten per submit).</summary>
    private bool PendingIdle()
    {
        if (!_pendingActive)
            return true;
        int n = JobsInFlight;
        if (n == 0)
        {
            WaitPending();
            return true;
        }
        return n < MaxJobsInFlight && _indirect == null;
    }

    /// <summary>Wait for every encoder in flight: after this, everything recorded so far is submitted.</summary>
    internal void WaitPending()
    {
        if (!_pendingActive)
            return;
        if (!_allDone.IsSet)
            AsyncWaits++;
        _allDone.Wait();
        _pendingActive = false;
        _pendingFirst = -1;
        foreach (var g in _pendingGrave)
            g.Dispose();
        _pendingGrave.Clear();
        foreach (var l in _doneCopyLists)
        {
            l.Clear();
            _freeCopyLists.Push(l);
        }
        _doneCopyLists.Clear();
        if (_jobError is { } e)
        {
            _jobError = null;
            Console.WriteLine("[webgpu] async submit failed: " + e.Message);
        }
    }

    /// <summary>Before an upload into a resource last used by <paramref name="usedSerial"/>: wait when that is an encoder in
    /// flight (the write must not land under it).</summary>
    internal void WaitPendingFor(long usedSerial)
    {
        if (_pendingActive && usedSerial >= _pendingFirst)
            WaitPending();
    }

    /// <summary>Hand <paramref name="enc"/> (+ the arena's copies) to the worker: Finish + Submit there, in order.</summary>
    private void StartAsync(GpuCommandEncoder enc, (GpuBuffer Stage, List<(GpuBuffer Dst, ulong DstOffset, int SrcOffset, int Size)> Copies)? uploads)
    {
        if (_submitThread == null)
        {
            _submitThread = new Thread(SubmitLoop) { IsBackground = true, Name = "bdv-webgpu-submit", Priority = ThreadPriority.AboveNormal };
            _submitThread.Start();
        }
        lock (_graveyard)
        {
            _pendingGrave.AddRange(_graveyard);
            _graveyard.Clear();
        }   // [malleus-witches] lock (see DrainGraveyard)
        if (uploads is { } u)
            _doneCopyLists.Add(u.Copies);   // recycled once the job is done (WaitPending)
        if (!_pendingActive)
            _pendingFirst = Serial;
        _pendingActive = true;
        lock (_jobLock)
        {
            var job = _freeJobs.Count > 0 ? _freeJobs.Pop() : new SubmitJob();   // [wyrdmark-perf-render] pooled (guarded by _jobLock)
            job.Enc = enc;
            job.Uploads = uploads;
            job.Chunk = _beltTaken;
            _jobs.Enqueue(job);
            _beltTaken = null;
            _jobsInFlight++;
            _allDone.Reset();
        }
        _submitGo.Release();
        AsyncSubmits++;
    }

    private void SubmitLoop()
    {
        ThreadQos.Set(QosClass.UserInteractive);   // [malleus-perf] the frame's submission is on the main thread's critical path
        var pair = new GpuCommandBuffer[2];
        while (true)
        {
            _submitGo.Wait();
            if (_submitStop)
                return;
            SubmitJob job;
            lock (_jobLock)
                job = _jobs.Dequeue();
            try
            {
                // the arena's copies (their data is already in the job's staging buffer) go ahead of the encoder, as on the
                // synchronous path
                var up = job.Uploads is { } u ? BuildUploads(u) : null;
                var cb = job.Enc.Finish();
                if (up != null)
                {
                    pair[0] = up;
                    pair[1] = cb;
                    Device.Submit(pair);
                    pair[0] = pair[1] = null!;
                }
                else
                    Device.Submit(cb);
            }
            catch (Exception e) { _jobError = e; }
            if (job.Chunk is { } chunk)
                _beltSubmitted.Enqueue(chunk);   // [wyrdmark-perf-render] mapped again by the main thread
            job.Enc = null!;
            job.Uploads = null;
            job.Chunk = null;
            lock (_jobLock)
            {
                _freeJobs.Push(job);   // [wyrdmark-perf-render]
                if (--_jobsInFlight == 0)
                    _allDone.Set();
            }
        }
    }

    private void StopAsync()
    {
        WaitPending();
        if (_submitThread == null)
            return;
        _submitStop = true;
        _submitGo.Release();
        _submitThread.Join(1000);
        _submitThread = null;
    }
}
