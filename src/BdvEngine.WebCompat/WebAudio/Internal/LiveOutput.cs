using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Silk.NET.OpenAL;

namespace BdvEngine.WebAudio.Internal;

/// <summary>
/// The live AudioContext's output: a render thread fills a stereo ring buffer one 128-frame quantum at
/// a time, kept <see cref="TargetFrames"/> ahead of the device; an OpenAL Soft callback-buffer source
/// (AL_SOFT_callback_buffer, stereo float at the context rate, direct channels, gain 1) drains it on
/// the mixer thread. If the ring runs dry the callback renders the missing quanta itself (so the
/// loopback test device, which pulls as fast as it likes, always gets continuous audio); a callback
/// that can't get the graph lock in time outputs silence and counts an underrun.
/// <para>Robustness on a busy machine: the render thread asks for the user-interactive QoS class (macOS)
/// / highest priority, and the ring target adapts — a callback that finds less than it needs grows the
/// target (up to <see cref="MaxTargetFrames"/>), and after a calm spell it decays back to the latency
/// hint's base, one quantum at a time. suspend() fades the buffered audio out over ~5 ms and drops the
/// rest; the first audio after resume() fades in over one quantum (no clicks at either edge).</para>
/// Without an OpenAL device (or with AudioManager.Disabled) a "null sink" consumes the ring at the
/// wall-clock rate, so <c>currentTime</c> still advances and schedulers keep working.
/// </summary>
internal sealed unsafe class LiveOutput : IDisposable
{
    private const int Quantum = BaseAudioContext.RenderQuantumFrames;
    private readonly AudioContext _ctx;
    public readonly int Rate;
    public readonly int BaseTargetFrames;     // from the latency hint
    public readonly int MaxTargetFrames;
    private int _target;                      // adaptive, BaseTargetFrames … MaxTargetFrames, a multiple of 128
    public int TargetFrames => Volatile.Read(ref _target);
    public readonly bool PullOnly;
    private readonly float[] _ring;          // interleaved stereo
    private readonly int _capacity;          // frames
    private long _written, _read;            // frames (producer under GraphLock, consumer = device)
    private readonly AudioBus _bus = new(2, BaseAudioContext.RenderQuantumFrames);
    private Thread? _thread;
    private readonly AutoResetEvent _wake = new(false);
    private volatile bool _run, _rendering;
    private uint _alBuffer, _alSource;
    private AL? _al;
    private int _slot;
    // diagnostics
    public long Underruns, InlineQuanta, ThreadQuanta, Callbacks, ShortCallbacks, LockTimeouts;
    public int LastRequestFrames;
    public long FirstUnderrunCallback = -1, LastUnderrunCallback = -1;
    public long TimeoutsOnRenderThread;      // lock timeouts while the render thread held the lock (else: the game's thread)
    private volatile bool _threadInLock;
    public long MinBuffered = long.MaxValue;   // lowest ring level a callback found (frames)
    public int PeakTargetFrames;
    public string Sink = "none";
    public string ThreadPriorityInfo = "-";
    private readonly Stopwatch _clock = new();
    private long _nullSinkBase;
    private long _lastTroubleTicks, _lastDecayTicks;
    // edges: fade the ring out on suspend (then drop the rest), fade the first quantum in after resume
    private volatile int _fadeOutPending;     // 1: the next callback fades out what's buffered and drops the rest
    private bool _fadeInNext;                 // producer side: the next rendered quantum ramps up from 0
    private const int FadeOutFrames = 256;
    private volatile bool _sourcePlaying;

    /// <summary>Tests: run the render thread on the loopback device too (instead of pull-only), so a test can
    /// pull the mix at the device's pace and see the ring, the thread and the adaptive target at work.</summary>
    internal static bool LoopbackRenderThread;

    private static LiveOutput?[] _slots = new LiveOutput?[8];

    /// <summary>The page harness (<c>--vt</c>): no render thread and no device — the page's frame loop renders every live
    /// context up to its virtual clock (<see cref="PumpAll"/>), so <c>currentTime</c> and the audio events (onended …) are a
    /// function of the virtual time, like Chrome under vtime.js <c>vaudio</c>.</summary>
    public static bool Deterministic;
    private static readonly List<WeakReference<LiveOutput>> _live = new();
    /// <summary>Render each live context's null sink up to <paramref name="seconds"/> (whole 128-frame quanta).</summary>
    public static void PumpAll(double seconds)
    {
        LiveOutput[] outs;
        lock (_live)
        {
            _live.RemoveAll(w => !w.TryGetTarget(out _));
            outs = _live.Select(w => w.TryGetTarget(out var o) ? o : null).Where(o => o != null).ToArray()!;
        }
        foreach (var o in outs)
            o.Pump(seconds);
    }
    private void Pump(double seconds)
    {
        if (!_rendering)
            return;
        long due = (long)(seconds * Rate);
        while (_ctx.CurrentSampleFrame + Quantum <= due)
        {
            lock (_ctx.GraphLock)
            {
                if (!_rendering)
                    return;
                RenderQuantumLocked();
                Volatile.Write(ref _read, Volatile.Read(ref _written));   // the null sink takes it at once
            }
            _ctx.OnQuantumRendered();
        }
    }

    public LiveOutput(AudioContext ctx, int rate, int targetFrames, bool pullOnly)
    {
        _ctx = ctx;
        Rate = rate;
        BaseTargetFrames = Math.Max(Quantum, (targetFrames + Quantum - 1) / Quantum * Quantum);
        // room to grow: ×4, at least ~170 ms, at most ~0.7 s
        MaxTargetFrames = Math.Clamp(BaseTargetFrames * 4, Math.Max(BaseTargetFrames, rate * 17 / 100), Math.Max(BaseTargetFrames, rate * 7 / 10));
        MaxTargetFrames = (MaxTargetFrames + Quantum - 1) / Quantum * Quantum;
        _target = PeakTargetFrames = BaseTargetFrames;
        PullOnly = pullOnly && !LoopbackRenderThread;
        _capacity = Math.Max(16384, MaxTargetFrames * 2 + 8192);
        _ring = new float[_capacity * 2];
        if (Deterministic)
        lock (_live)
            _live.Add(new WeakReference<LiveOutput>(this));
    }

    public long BufferedFrames => Volatile.Read(ref _written) - Volatile.Read(ref _read);

    /// <summary>Open the OpenAL source (if there is a device with callback buffers) and start rendering.</summary>
    public void Start()
    {
        if (!_rendering && Volatile.Read(ref _written) > 0)
            _fadeInNext = true;   // a resume, not the first start
        _fadeOutPending = 0;
        _rendering = true;
        if (Deterministic)
        {
            Sink = "null (deterministic: rendered by the page's frames)";
            return;
        }
        if (_alSource == 0 && _thread == null)
            OpenSink();
        // A real device starts pulling once the render thread has filled the ring (first-render JIT included):
        // no startup underruns. The loopback device (a test pulling synchronously) plays at once.
        bool deferPlay = !PullOnly && !BdvEngine.AudioManager.IsLoopback && !_sourcePlaying;
        if (_alSource != 0 && !deferPlay)
        {
            _al!.SourcePlay(_alSource);
            _sourcePlaying = true;
        }
        if (!PullOnly && _thread == null)
        {
            _run = true;
            _thread = new Thread(ThreadMain) { IsBackground = true, Name = "WebAudio render", Priority = ThreadPriority.Highest };
            _thread.Start();
        }
        _wake.Set();
    }

    /// <summary>Stop rendering (suspend): the buffered audio fades out within ~5 ms, then the device plays
    /// silence; currentTime holds.</summary>
    public void Pause()
    {
        if (!_rendering)
            return;
        _rendering = false;
        if (_alSource != 0)
            _fadeOutPending = 1;
        else
        lock (_ctx.GraphLock)
            Volatile.Write(ref _read, Volatile.Read(ref _written));   // null sink / loopback: drop at once
        _wake.Set();
    }

    /// <summary>Fade out what's playing and stop the device source (close / device release): waits up to
    /// ~50 ms for the device to take the fade.</summary>
    public void FadeOutAndWait()
    {
        if (_alSource == 0 || PullOnly)
            return;
        bool was = _rendering;
        _rendering = false;
        if (was)
            _fadeOutPending = 1;
        var sw = Stopwatch.StartNew();
        while (_fadeOutPending != 0 && sw.ElapsedMilliseconds < 50)
            Thread.Sleep(2);
    }

    private void OpenSink()
    {
        var al = BdvEngine.AudioManager.WebAudioAL;
        if (al == null || !AlExt.CallbackBuffers)
        {
            Sink = al == null ? "null (no audio device)" : "null (no AL_SOFT_callback_buffer)";
            _clock.Restart();
            _nullSinkBase = 0;
            return;
        }
        _al = al;
        al.GetError();
        _alBuffer = al.GenBuffer();
        _slot = AllocSlot(this);
        AlExt.BufferCallback(_alBuffer, AlExt.AL_FORMAT_STEREO_FLOAT32, Rate, &Fill, (void*)(nint)_slot);
        if (al.GetError() != AudioError.NoError)
        {
            ReleaseSlot(_slot);
            al.DeleteBuffer(_alBuffer);
            _alBuffer = 0;
            _al = null;
            Sink = "null (callback buffer refused)";
            _clock.Restart();
            return;
        }
        _alSource = al.GenSource();
        al.SetSourceProperty(_alSource, SourceInteger.Buffer, (int)_alBuffer);
        al.SetSourceProperty(_alSource, SourceBoolean.Looping, false);
        al.SetSourceProperty(_alSource, SourceBoolean.SourceRelative, true);
        al.SetSourceProperty(_alSource, SourceVector3.Position, 0f, 0f, 0f);
        al.SetSourceProperty(_alSource, SourceFloat.Gain, 1f);
        al.SetSourceProperty(_alSource, SourceFloat.Pitch, 1f);
        al.SetSourceProperty(_alSource, SourceFloat.RolloffFactor, 0f);
        if (AlExt.DirectChannels && AlExt.Sourcei != null)
            AlExt.Sourcei(_alSource, AlExt.AL_DIRECT_CHANNELS_SOFT, 1);
        al.GetError();
        Sink = "OpenAL callback source";
    }

    private static int AllocSlot(LiveOutput o)
    {
        lock (typeof(LiveOutput))
        {
            for (int i = 1; i < _slots.Length; i++)
            if (_slots[i] == null)
            {
                _slots[i] = o;
                return i;
            }
            int n = _slots.Length;
            Array.Resize(ref _slots, n * 2);
            _slots[n] = o;
            return n;
        }
    }

    private static void ReleaseSlot(int slot)
    {
        lock (typeof(LiveOutput))
        if (slot > 0 && slot < _slots.Length)
            _slots[slot] = null;
    }

    // ── producer ────────────────────────────────────────────────────────────────────────────

    /// <summary>Render one quantum into the ring (graph lock held by the caller).</summary>
    private void RenderQuantumLocked()
    {
        _ctx.RenderQuantum(_bus);
        long w = _written;
        int pos = (int)(w % _capacity);
        var l = _bus.Channel(0).Data;
        var r = _bus.Channel(1).Data;
        bool fadeIn = _fadeInNext;
        _fadeInNext = false;
        fixed (float* ring = _ring, pl = l, pr = r)
            for (int i = 0; i < Quantum; i++)
            {
                int p = ((pos + i) % _capacity) * 2;
                float gL = pl[i], gR = pr[i];
                if (fadeIn)
                {
                    float k = (i + 1) / (float)Quantum;
                    gL *= k;
                    gR *= k;
                }
                ring[p] = gL;
                ring[p + 1] = gR;
            }
        if (OutputCapture.On)
            OutputCapture.Append(this, _ring, pos, _capacity);
        Volatile.Write(ref _written, w + Quantum);
    }

    private void ThreadMain()
    {
        ThreadPriorityInfo = RaiseThreadPriority();
        WarmUp();
        long started = Stopwatch.GetTimestamp();
        while (_run)
        {
            if (!_sourcePlaying && _alSource != 0 &&
                (BufferedFrames >= TargetFrames || Stopwatch.GetTimestamp() - started > Stopwatch.Frequency / 4))
            {
                try
                {
                    _al?.SourcePlay(_alSource);
                }
                catch { }
                _sourcePlaying = true;
            }
            if (!_rendering)
            {
                _wake.WaitOne(20);
                continue;
            }
            if (_alSource == 0)
            {
                // null sink: the "device" consumes at the wall-clock rate
                long due = _nullSinkBase + (long)(_clock.Elapsed.TotalSeconds * Rate);
                long avail = BufferedFrames;
                long take = Math.Min(avail, Math.Max(0, due - Volatile.Read(ref _read)));
                if (take > 0)
                    Volatile.Write(ref _read, _read + take);
            }
            DecayTarget();
            if (BufferedFrames + Quantum <= TargetFrames)
            {
                bool done = false;
                lock (_ctx.GraphLock)
                {
                    if (_rendering && BufferedFrames + Quantum <= TargetFrames)
                    {
                        _threadInLock = true;
                        RenderQuantumLocked();
                        _threadInLock = false;
                        ThreadQuanta++;
                        done = true;
                    }
                }
                if (done)
                    _ctx.OnQuantumRendered();
                continue;
            }
            _wake.WaitOne(_alSource == 0 ? 2 : 5);
        }
    }

    private static int _warmedUp;

    /// <summary>Once per process, before the first live render: run every node type's render code through a
    /// tiny offline graph so the JIT compiles it here, not in the middle of the first sounds (a busy machine
    /// can take tens of ms per method; the device isn't pulling yet).</summary>
    internal static void WarmUp()
    {
        if (Interlocked.Exchange(ref _warmedUp, 1) != 0)
            return;
        try
        {
            var oc = new OfflineAudioContext(2, 4 * Quantum, 48000);
            var buf = oc.createBuffer(2, 300, 48000);
            for (int c = 0; c < 2; c++)
            {
                var d = buf.GetChannelArray(c);
                for (int i = 0; i < d.Length; i++)
                    d[i] = (i % 37) / 37f - 0.5f;
            }
            var bus = oc.createDynamicsCompressor();
            var an = oc.createAnalyser();
            bus.connect(an).connect(oc.destination);
            var lfo = oc.createOscillator();
            lfo.frequency.value = 3;
            var lfoGain = oc.createGain();
            lfoGain.gain.value = 40;
            lfo.connect(lfoGain);
            var osc = oc.createOscillator();
            osc.type = "sawtooth";
            lfoGain.connect(osc.frequency);
            var osc2 = oc.createOscillator();
            osc2.frequency.setValueAtTime(200, 0);
            osc2.frequency.linearRampToValueAtTime(400, 0.01);
            var src = oc.createBufferSource();
            src.buffer = buf;
            src.loop = true;
            src.playbackRate.value = 1.3;
            var cs = oc.createConstantSource();
            var bq = oc.createBiquadFilter();
            bq.frequency.setValueAtTime(800, 0);
            bq.frequency.exponentialRampToValueAtTime(3000, 0.01);
            var bq2 = oc.createBiquadFilter();
            bq2.type = "peaking";
            var g = oc.createGain();
            g.gain.setValueAtTime(0.5, 0);
            g.gain.setTargetAtTime(0.1, 0.002, 0.01);
            var pan = oc.createStereoPanner();
            pan.pan.value = 0.3;
            var del = oc.createDelay(0.1);
            del.delayTime.value = 0.001;
            var ws = oc.createWaveShaper();
            ws.curve = new[] { -1f, 0f, 1f };
            var conv = oc.createConvolver();
            conv.buffer = buf;
            var split = oc.createChannelSplitter(2);
            var merge = oc.createChannelMerger(2);
            var p3 = oc.createPanner();
            osc.connect(bq).connect(g).connect(pan).connect(bus);
            osc2.connect(bq2).connect(ws).connect(del).connect(bus);
            src.connect(conv).connect(split);
            split.connect(merge, 0, 1);
            split.connect(merge, 1, 0);
            merge.connect(p3).connect(bus);
            cs.connect(bus);
            foreach (var n in new AudioScheduledSourceNode[] { lfo, osc, osc2, src, cs })
                n.start();
            oc.startRendering().Wait();
            float[] f = new float[an.frequencyBinCount];
            an.getFloatFrequencyData(f);
        }
        catch { /* warm-up is best effort */ }
    }

    // ── adaptive target ────────────────────────────────────────────────────────────────────

    /// <summary>A callback found the ring short (<paramref name="severe"/>: it had to output silence).</summary>
    private void Grow(int requested, bool severe)
    {
        long now = Stopwatch.GetTimestamp();
        Volatile.Write(ref _lastTroubleTicks, now);
        _wake.Set();
        // One stall makes several callbacks in a row come up short: grow once per stall — not again until
        // the render thread has had the time to fill the target it was just given.
        // (Short callbacks and underruns hold separately: a short one must not delay the bigger step.)
        ref long hold = ref severe ? ref _severeHoldUntil : ref _shortHoldUntil;
        if (now < Volatile.Read(ref hold))
            return;
        int t = Volatile.Read(ref _target);
        int step = severe ? Math.Max(t / 2, requested) : Quantum * 2;
        int nt = Math.Min(MaxTargetFrames, (t + step + Quantum - 1) / Quantum * Quantum);
        if (nt > t)
        {
            Volatile.Write(ref _target, nt);
            if (nt > PeakTargetFrames)
                PeakTargetFrames = nt;
        }
        Volatile.Write(ref hold, now + (long)(Stopwatch.Frequency * (double)nt / Rate));
    }
    private long _severeHoldUntil, _shortHoldUntil;

    /// <summary>After 8 s without trouble, give back one quantum of latency every 0.5 s.</summary>
    private void DecayTarget()
    {
        int t = Volatile.Read(ref _target);
        if (t <= BaseTargetFrames)
            return;
        long now = Stopwatch.GetTimestamp(), f = Stopwatch.Frequency;
        if (now - Volatile.Read(ref _lastTroubleTicks) < 8 * f || now - _lastDecayTicks < f / 2)
            return;
        _lastDecayTicks = now;
        Volatile.Write(ref _target, Math.Max(BaseTargetFrames, t - Quantum));
    }

    /// <summary>The render thread competes with the whole machine. On macOS it joins the real-time band the way
    /// audio threads do (Mach time-constraint policy: period = one quantum, computation ≤ half of it,
    /// preemptible — the kernel demotes a thread that overruns, so a too-heavy graph can't starve the
    /// machine); elsewhere (and if that's refused) it runs at the highest normal priority.</summary>
    private string RaiseThreadPriority()
    {
        if (!OperatingSystem.IsMacOS())
            return "priority highest";
        try
        {
            if (NativeLibrary.TryLoad("/usr/lib/libSystem.B.dylib", out var lib) &&
                NativeLibrary.TryGetExport(lib, "thread_policy_set", out var setFn) &&
                NativeLibrary.TryGetExport(lib, "mach_thread_self", out var selfFn) &&
                NativeLibrary.TryGetExport(lib, "mach_timebase_info", out var tbFn))
            {
                uint* tb = stackalloc uint[2];
                if (((delegate* unmanaged[Cdecl]<uint*, int>)tbFn)(tb) != 0 || tb[0] == 0)
                    return "priority highest";
                double nsToAbs = (double)tb[1] / tb[0];
                double periodNs = 1e9 * Quantum / Rate;
                int* policy = stackalloc int[4];
                policy[0] = (int)(periodNs * nsToAbs);          // period
                policy[1] = (int)(periodNs * 0.5 * nsToAbs);    // computation
                policy[2] = (int)(periodNs * nsToAbs);          // constraint
                policy[3] = 1;                                  // preemptible
                const int THREAD_TIME_CONSTRAINT_POLICY = 2, COUNT = 4;
                uint me = ((delegate* unmanaged[Cdecl]<uint>)selfFn)();
                int rc = ((delegate* unmanaged[Cdecl]<uint, int, int*, uint, int>)setFn)(me, THREAD_TIME_CONSTRAINT_POLICY, policy, COUNT);
                return rc == 0 ? "real-time (time-constraint)" : $"priority highest (time-constraint refused: {rc})";
            }
        }
        catch { }
        return "priority highest";
    }

    // ── consumer (OpenAL mixer thread) ─────────────────────────────────────────────────────

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int Fill(void* user, void* data, int bytes)
    {
        try
        {
            int slot = (int)(nint)user;
            var slots = _slots;
            var o = slot > 0 && slot < slots.Length ? slots[slot] : null;
            if (o == null)
            {
                new Span<byte>(data, bytes).Clear();
                return bytes;
            }
            o.Consume((float*)data, bytes / 8);
            return bytes;
        }
        catch
        {
            new Span<byte>(data, bytes).Clear();
            return bytes;
        }
    }

    /// <summary>Copy <paramref name="frames"/> stereo frames out of the ring (rendering inline if it runs dry).</summary>
    public void Consume(float* outp, int frames)
    {
        Callbacks++;
        LastRequestFrames = frames;
        long level = BufferedFrames;
        if (_fadeOutPending != 0)
        {
            FadeOut(outp, frames);
            _wake.Set();
            return;
        }
        if (_rendering)
        {
            if (level < MinBuffered)
                MinBuffered = level;
            if (level < frames && !PullOnly)
            {
                ShortCallbacks++;
                Grow(frames, false);
            }
        }
        int done = 0;
        while (done < frames)
        {
            long avail = BufferedFrames;
            if (avail <= 0)
            {
                if (!_rendering)
                {
                    new Span<float>(outp + done * 2, (frames - done) * 2).Clear();
                    break;
                }
                if (PullOnly)
                {
                    bool r1 = false;
                    if (Monitor.TryEnter(_ctx.GraphLock, 1000))
                    {
                        try
                        {
                            if (BufferedFrames <= 0 && _rendering)
                            {
                                RenderQuantumLocked();
                                InlineQuanta++;
                                r1 = true;
                            }
                        }
                        finally { Monitor.Exit(_ctx.GraphLock); }
                        if (r1)
                            _ctx.OnQuantumRendered();
                        continue;
                    }
                }
                else
                {
                    // The ring is dry. Either the render thread is behind but rendering (then its next quantum
                    // lands in the ring within a fraction of a ms — don't fight it for the lock: Monitor isn't
                    // fair, and a thread rendering back to back would win every time), or nobody is rendering
                    // and the lock is free (render inline), or the lock is held by a stalled thread (wait up
                    // to 3 ms, then play silence).
                    _wake.Set();
                    long t0 = Stopwatch.GetTimestamp(), budget = Stopwatch.Frequency * 3 / 1000;
                    bool got = false, rendered = false;
                    int spins = 0;
                    while (true)
                    {
                        if (BufferedFrames > 0)
                        {
                            got = true;
                            break;
                        }
                        if (Monitor.TryEnter(_ctx.GraphLock))
                        {
                            try
                            {
                                if (BufferedFrames <= 0 && _rendering)
                                {
                                    RenderQuantumLocked();
                                    InlineQuanta++;
                                    rendered = true;
                                }
                            }
                            finally { Monitor.Exit(_ctx.GraphLock); }
                            got = true;
                            break;
                        }
                        if (Stopwatch.GetTimestamp() - t0 > budget)
                            break;
                        if (++spins < 50)
                            Thread.SpinWait(30);
                        else
                            Thread.Yield();
                    }
                    if (rendered)
                        _ctx.OnQuantumRendered();
                    if (got)
                        continue;
                }
                LockTimeouts++;
                if (_threadInLock)
                    TimeoutsOnRenderThread++;
                Underruns++;
                if (FirstUnderrunCallback < 0)
                    FirstUnderrunCallback = Callbacks;
                LastUnderrunCallback = Callbacks;
                Grow(frames, true);
                new Span<float>(outp + done * 2, (frames - done) * 2).Clear();
                break;
            }
            int n = (int)Math.Min(avail, frames - done);
            long r = _read;
            CopyOut(outp + done * 2, r, n, 1f, 0f);
            Volatile.Write(ref _read, r + n);
            done += n;
        }
        _wake.Set();
    }

    private void CopyOut(float* dst, long from, int n, float gain, float gainStep)
    {
        fixed (float* ring = _ring)
            for (int i = 0; i < n; i++)
            {
                int p = (int)((from + i) % _capacity) * 2;
                dst[i * 2] = ring[p] * gain;
                dst[i * 2 + 1] = ring[p + 1] * gain;
                gain += gainStep;
            }
    }

    /// <summary>suspend()/close(): play the next few ms of the ring with a linear fade to 0, drop the rest.</summary>
    private void FadeOut(float* outp, int frames)
    {
        long r = Volatile.Read(ref _read), w = Volatile.Read(ref _written);
        int n = _fadeOutPending == 1 ? (int)Math.Min(Math.Min(w - r, FadeOutFrames), frames) : 0;
        if (n > 0)
            CopyOut(outp, r, n, 1f - 1f / n, -1f / n);
        new Span<float>(outp + n * 2, (frames - n) * 2).Clear();
        // Drop the rest under the graph lock (a quantum being rendered right now must not slip through
        // unfaded); if the lock is busy, drop what we saw and look again next callback (silence meanwhile).
        if (Monitor.TryEnter(_ctx.GraphLock, 3))
        {
            try
            {
                if (!_rendering)
                    Volatile.Write(ref _read, Volatile.Read(ref _written));
                _fadeOutPending = 0;
            }
            finally { Monitor.Exit(_ctx.GraphLock); }
        }
        else
        {
            Volatile.Write(ref _read, w);
            _fadeOutPending = 2;
        }
    }

    public void Dispose()
    {
        FadeOutAndWait();
        _rendering = false;
        _run = false;
        _wake.Set();
        _thread?.Join(500);
        _thread = null;
        CloseSink();
    }

    /// <summary>Release the OpenAL objects (AudioManager is shutting down); keep rendering on the null sink.</summary>
    public void CloseSink()
    {
        if (_alSource != 0 && _al != null)
        {
            try
            {
                _al.SourceStop(_alSource);
                _al.SetSourceProperty(_alSource, SourceInteger.Buffer, 0);
                _al.DeleteSource(_alSource);
                _al.DeleteBuffer(_alBuffer);
            }
            catch { /* device already gone */ }
        }
        ReleaseSlot(_slot);
        _slot = 0;
        _alSource = 0;
        _alBuffer = 0;
        _al = null;
        if (_run)
        {
            Sink = "null (audio device closed)";
            _clock.Restart();
            _nullSinkBase = Volatile.Read(ref _read);
        }
    }
}

/// <summary>
/// <c>BDV_AUDIO_CAPTURE=out.wav</c>: records what the first live AudioContext renders (its output, quantum by quantum, as
/// the ring receives it — fades included) and writes a 32-bit float stereo WAV at exit, with a summary line (length, peak,
/// RMS, loudness per second, silent stretches, the output's underruns). <c>BDV_AUDIO_CAPTURE_SEC</c> caps the length
/// (default 120 s). Pair with <c>--mute</c> (no device: the null sink drains the ring at the wall-clock rate) to measure a
/// game's live audio without playing it.
/// </summary>
internal static class OutputCapture
{
    internal static readonly string? Path = Environment.GetEnvironmentVariable("BDV_AUDIO_CAPTURE") is { Length: > 0 } p ? p : null;
    internal static readonly bool On = Path != null;
    static LiveOutput? _owner;
    static float[]? _data;
    static long _frames;
    static double _firstWallMs = -1;

    internal static void Append(LiveOutput o, float[] ring, int pos, int capacity)
    {
        if (_owner == null)
        {
            _owner = o;
            double sec = double.TryParse(Environment.GetEnvironmentVariable("BDV_AUDIO_CAPTURE_SEC"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s) && s > 0 ? s : 120;
            _data = new float[(long)(sec * o.Rate) * 2];
            _firstWallMs = (DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds;
            BdvEngine.Dev.LiveHosting.AtExit(Write);   // [malleus-glue] (#51)
        }
        if (o != _owner)
            return;
        var d = _data!;
        const int Q = BaseAudioContext.RenderQuantumFrames;
        if ((_frames + Q) * 2 > d.Length)
            return;
        for (int i = 0; i < Q; i++)
        {
            int p = ((pos + i) % capacity) * 2;
            d[(_frames + i) * 2] = ring[p];
            d[(_frames + i) * 2 + 1] = ring[p + 1];
        }
        _frames += Q;
    }

    static void Write()
    {
        var o = _owner;
        var d = _data;
        if (o == null || d == null || Path == null)
            return;
        long n = _frames;
        try
        {
            using (var fs = File.Create(Path))
            using (var w = new BinaryWriter(fs))
            {
                int bytes = checked((int)(n * 2 * 4));
                w.Write("RIFF"u8);
                w.Write(36 + bytes);
                w.Write("WAVE"u8);
                w.Write("fmt "u8);
                w.Write(16);
                w.Write((short)3);
                w.Write((short)2);
                w.Write(o.Rate);
                w.Write(o.Rate * 8);
                w.Write((short)8);
                w.Write((short)32);
                w.Write("data"u8);
                w.Write(bytes);
                w.Write(MemoryMarshal.AsBytes(d.AsSpan(0, (int)(n * 2))));
            }
            double peak = 0, sum = 0;
            var perSec = new System.Text.StringBuilder();
            int silent = 0, secs = 0;
            for (long f0 = 0; f0 < n; f0 += o.Rate)
            {
                long f1 = Math.Min(n, f0 + o.Rate);
                double ss = 0;
                for (long f = f0; f < f1; f++)
                {
                    double l = d[f * 2], r = d[f * 2 + 1];
                    peak = Math.Max(peak, Math.Max(Math.Abs(l), Math.Abs(r)));
                    ss += l * l + r * r;
                }
                sum += ss;
                double db = 10 * Math.Log10(ss / Math.Max(1, (f1 - f0) * 2) + 1e-20);
                if (db < -80)
                    silent++;
                secs++;
                perSec.Append(perSec.Length > 0 ? " " : "").Append(db < -99 ? "-inf" : db.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture));
            }
            double rms = 10 * Math.Log10(sum / Math.Max(1, n * 2) + 1e-20), pk = 20 * Math.Log10(peak + 1e-20);
            Console.Error.WriteLine(FormattableString.Invariant(
                $"[audio-capture] {n / (double)o.Rate:0.00} s @ {o.Rate} Hz → {Path} (first quantum {_firstWallMs:0} ms after process start): peak {pk:0.00} dBFS, RMS {rms:0.00} dBFS, {silent}/{secs} silent seconds, underruns {o.Underruns}, sink {o.Sink}"));
            Console.Error.WriteLine($"[audio-capture] RMS dBFS per second: {perSec}");
        }
        catch (Exception e) { Console.Error.WriteLine($"[audio-capture] write failed: {e.Message}"); }
    }
}
