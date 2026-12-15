using System.Collections.Concurrent;
using System.Diagnostics;
using BdvEngine.CanvasRaster;

namespace BdvEngine.Dom.Paint;

/// <summary>[perf-text] One glyph whose atlas slot is reserved and whose coverage is being rasterised.</summary>
internal sealed class GlyphJob
{
    /// <summary>The glyph's mask box and how to read and fill its outline (prepared on the main thread).</summary>
    public Canvas2D.GlyphMaskSpec Spec;
    /// <summary>text-shadow blur σ (device px) applied after the fill, 0 = none; it grows the mask by <see cref="Grow"/>.</summary>
    public double Blur;
    public int Grow;
    /// <summary>The atlas rect (the final mask: <see cref="W"/>·<see cref="H"/> bytes of <see cref="Mask"/>).</summary>
    public int X, Y, W, H;
    public byte[] Mask = Array.Empty<byte>();
    /// <summary>Rasterised already on the main thread (atlas faces): only the upload is pending.</summary>
    public bool Ready;
    public bool Any;
    /// <summary>-1 being set up, 0 queued, 1 filling (a thread claimed it), 4 publishing, 2 done, 3 done by the main thread
    /// while a worker still filled it (that worker's result is dropped).</summary>
    public int State = -1;
    /// <summary>Holders: the main thread and, while it is queued or filling there, the worker queue. Only a job nobody else
    /// holds is recycled (a worker may still run one the main thread finished itself).</summary>
    public int Refs;
    public long Ticks;
    /// <summary>(diagnostics, BDV_DOM_SPIKE) the filling thread's CPU time (ns): wall ≫ CPU = the thread was not running.</summary>
    public long CpuNs, SysUs, Faults;
    /// <summary>The atlas key (an all-empty result becomes an empty slot for later lookups).</summary>
    public GlyphAtlas.Key Key;
    // (diagnostics)
    public FontFace? Face; public int Glyph, Cp; public float SizePx;
}

/// <summary>
/// [perf-text] Glyph rasterisation off the main thread, never a frame late. A new glyph's atlas slot is reserved at once
/// (its box comes from the glyph header, so the painter can emit its quad and UVs in the same walk) and its coverage is
/// filled on a worker while the main thread goes on painting; the atlas texture is only sampled when the DOM's GPU pass binds
/// it, so <see cref="Flush"/> there waits for (or itself runs) whatever is still pending and uploads the new glyphs in one
/// texture update per atlas shelf. The pixels are those of rasterising on the main thread; Chrome likewise rasterises on raster
/// threads and only the compositor frame waits. <c>BDV_GLYPH_ASYNC=0</c> fills each glyph on the main thread at once (A/B).
/// </summary>
internal static class GlyphJobs
{
    public static readonly bool Async = Environment.GetEnvironmentVariable("BDV_GLYPH_ASYNC") != "0";
    /// <summary>Worker threads (half the cores, 1–6).</summary>
    public static readonly int WorkerCount = Math.Clamp(Environment.ProcessorCount / 2, 1, 6);

    private static readonly ConcurrentQueue<GlyphJob> _queue = new();
    private static readonly List<GlyphJob> _pending = new();   // (main thread) reserved since the last flush, in placement order
    private static readonly Stack<GlyphJob> _free = new();      // (main thread) recycled jobs
    private static SemaphoreSlim? _signal;
    private static bool _loggedError;

    // (stats, main thread)
    public static long Submitted, RanInline, Waits, Steals;
    public static double WaitMs;
    /// <summary>A glyph a worker has been filling this long when the frame needs it is filled again by the main thread (a
    /// worker the OS has preempted never holds a frame up).</summary>
    public const double StealAfterMs = 0.25;

    public static int PendingCount => _pending.Count;

    static GlyphJobs()
    {
        if (Prof.On || Environment.GetEnvironmentVariable("BDV_GLYPH_STATS") == "1")
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Console.WriteLine(Stats());
    }

    // ── main-thread glyph time per DOM frame (diagnostics: what text costs the frame, whatever path rasterised it) ──
    private static int _statFrame = int.MinValue;
    private static long _statTicks;
    private static readonly List<(long at, float ms)> _glyphFrames = new();

    /// <summary>Main-thread time spent on glyphs (reserving / rasterising, waiting, uploading) in the current DOM frame.</summary>
    public static void AddMainTicks(long ticks)
    {
        if (DOM.Frame != _statFrame)
        {
            CloseStatFrame();
            _statFrame = DOM.Frame;
        }
        _statTicks += ticks;
    }

    private static void CloseStatFrame()
    {
        if (_statTicks > 0 && _glyphFrames.Count < 200_000)
            _glyphFrames.Add((Stopwatch.GetTimestamp(), (float)(_statTicks * 1000.0 / Stopwatch.Frequency)));
        _statTicks = 0;
    }

    /// <summary>The frames of the last <paramref name="sec"/> seconds with glyph work on the main thread: how many, how many over
    /// 1 / 4 / 8 / 16 ms, the worst.</summary>
    public static string FrameStats(double sec)
    {
        CloseStatFrame();
        long now = Stopwatch.GetTimestamp(), from = now - (long)(sec * Stopwatch.Frequency);
        int n = 0, o1 = 0, o4 = 0, o8 = 0, o16 = 0;
        float max = 0;
        double sum = 0;
        foreach (var (at, ms) in _glyphFrames)
        {
            if (at < from)
                continue;
            n++;
            sum += ms;
            if (ms > max)
                max = ms;
            if (ms > 1)
                o1++;
            if (ms > 4)
                o4++;
            if (ms > 8)
                o8++;
            if (ms > 16)
                o16++;
        }
        return $"[glyph frames] last {sec:0.#} s: {n} frames with glyph work, {sum:0.0} ms in all, >1 ms {o1}, >4 ms {o4}, >8 ms {o8}, >16 ms {o16}, worst {max:0.00} ms";
    }

    /// <summary>One line of counters (diagnostics).</summary>
    public static string Stats() => FrameStats(10.5) + "\n" + $"[glyph stats] reserved {Submitted} (filled on the main thread {RanInline}), joins that waited {Waits} = {WaitMs:0.0} ms, steals {Steals}, prewarm queued {PrewarmQueued} done {PrewarmDone} ({PrewarmCpuMs:0} ms CPU) taken {PrewarmHits}, ready {Interlocked.Read(ref _readyBytes) >> 10} KB";

    public static GlyphJob Rent()
    {
        var j = _free.Count > 0 ? _free.Pop() : new GlyphJob();
        j.State = -1;
        j.Refs = 1;
        j.Ready = false;
        j.Any = false;
        j.Blur = 0;
        j.Grow = 0;
        j.Ticks = 0;
        j.Face = null;
        return j;
    }

    /// <summary>The main thread is done with a job: recycled unless the worker queue still holds it.</summary>
    public static void Return(GlyphJob j)
    {
        if (Interlocked.Decrement(ref j.Refs) != 0)
            return;   // (the worker that holds it drops it)
        j.Face = null;
        j.Spec = default;
        if (j.Mask.Length > 1 << 18)
            j.Mask = Array.Empty<byte>();   // (keep small buffers only)
        if (_free.Count < 4096)
            _free.Push(j);
    }

    /// <summary>Reserve: the job's slot is placed; fill its coverage now or on a worker.</summary>
    public static void Submit(GlyphJob j)
    {
        _pending.Add(j);
        Submitted++;
        if (j.Ready)
        {
            j.State = 2;
            return;
        }
        if (!Async)
        {
            j.State = 0;
            Execute(j);
            RanInline++;
            return;
        }
        EnsureWorkers();
        j.Refs = 2;   // + the queue
        Volatile.Write(ref j.State, 0);
        _queue.Enqueue(j);
        _signal!.Release();
    }

    private static void EnsureWorkers()
    {
        if (_signal != null)
            return;
        _signal = new SemaphoreSlim(0);
        for (int i = 0; i < WorkerCount; i++)
            new Thread(WorkerLoop) { IsBackground = true, Name = "bdv-glyph-" + i }.Start();
    }

    private static void WorkerLoop()
    {
        var signal = _signal!;
        while (true)
        {
            signal.Wait();
            // the frame's glyphs first; prewarming only while none wait
            while (true)
            {
                if (_queue.TryDequeue(out var j))
                {
                    RunQueued(j);
                    continue;
                }
                if (_prewarm.TryDequeue(out var p))
                {
                    RunPrewarm(p);
                    continue;
                }
                break;
            }
        }
    }

    // ── prewarm: likely glyphs rasterised ahead, in the background ─────────────────────────────────────────────────

    /// <summary>Off unless <c>BDV_GLYPH_PREWARM=1</c>: measured on MOTHLIGHT (idle / Murmur / Veil / 8 windows, paced A/B) it
    /// changed nothing once glyphs fill on workers in optimised code (the main thread's glyph time per frame was ≤ 1 ms with
    /// and without it) while costing CPU (40–160 ms per run) and up to its memory budget — kept for apps whose live text needs it.</summary>
    public static readonly bool PrewarmOn = Environment.GetEnvironmentVariable("BDV_GLYPH_PREWARM") == "1";
    /// <summary>Prewarmed masks not taken yet may hold this many bytes (beyond it nothing more is prewarmed).</summary>
    public const long PrewarmBudget = 8L << 20;
    /// <summary>Only text up to this device size is prewarmed (bigger glyphs are few and their masks large).</summary>
    public const float PrewarmMaxPx = 64;

    internal sealed class Prewarmed
    {
        public byte[]? Mask; public int W, H, Left, Top; public long Ticks;
    }
    private readonly record struct PrewarmItem(GlyphAtlas.Key Key, int Cp, bool Smooth);
    private static readonly ConcurrentQueue<PrewarmItem> _prewarm = new();
    private static readonly ConcurrentDictionary<GlyphAtlas.Key, Prewarmed> _ready = new();
    // (main thread) face / size / style → the last frame it needed a new glyph, in how many frames it did, prewarmed yet
    private static readonly Dictionary<(FontFace, int, byte), (int last, int frames, bool done)> _combos = new();
    /// <summary>A face / size / style is prewarmed once it has needed new glyphs in this many frames (live text: chat lines,
    /// clocks, typing — not a page that appeared once).</summary>
    public const int PrewarmAfterFrames = 3;
    private static long _readyBytes;
    // (stats)
    public static long PrewarmQueued, PrewarmDone, PrewarmHits;
    private static long _prewarmTicks;
    public static double PrewarmCpuMs => _prewarmTicks * 1000.0 / Stopwatch.Frequency;

    /// <summary>Glyphs most text at a size needs (printable ASCII).</summary>
    private const int CommonFirst = 0x21, CommonLast = 0x7E;

    /// <summary>
    /// A new glyph of a face / size / style: once that combination keeps needing new glyphs (in <see cref="PrewarmAfterFrames"/>
    /// frames), queue its common glyphs at every quarter-pixel position for the workers' idle time — the next chat lines, clock
    /// digits and typed text find their glyphs ready.
    /// </summary>
    public static void NoteCombo(in GlyphAtlas.Key k, bool smooth, Func<GlyphAtlas.Key, bool> known)
    {
        if (!PrewarmOn || !Async || k.BlurQ != 0 || k.StrokeQ != 0 || k.SizeQ > PrewarmMaxPx * 64 || k.Face is AtlasFontFace)
            return;
        var ck = (k.Face, k.SizeQ, k.Flags);
        _combos.TryGetValue(ck, out var c);
        if (c.done || (c.frames > 0 && c.last == DOM.Frame))
            return;
        c = (DOM.Frame, c.frames + 1, c.frames + 1 >= PrewarmAfterFrames);
        _combos[ck] = c;
        if (!c.done || Interlocked.Read(ref _readyBytes) > PrewarmBudget)
            return;
        EnsureWorkers();
        int n = 0;
        for (int cp = CommonFirst; cp <= CommonLast; cp++)
        {
            int g = Canvas2D.GlyphIndexOf(k.Face, cp);
            if (g == 0)
                continue;
            for (int sub = 0; sub < 4; sub++)
            {
                var key = new GlyphAtlas.Key(k.Face, g, k.SizeQ, (byte)sub, k.Flags, 0, 0);
                if (known(key) || _ready.ContainsKey(key))
                    continue;
                _prewarm.Enqueue(new PrewarmItem(key, cp, smooth));
                n++;
            }
        }
        PrewarmQueued += n;
        if (n > 0)
            _signal!.Release(Math.Min(n, WorkerCount));
    }

    private static void RunPrewarm(PrewarmItem p)
    {
        if (_ready.ContainsKey(p.Key) || Interlocked.Read(ref _readyBytes) > PrewarmBudget)
            return;
        long t0 = Stopwatch.GetTimestamp();
        var k = p.Key;
        var r = new Prewarmed();
        try
        {
            if (Canvas2D.PrepareGlyphMask(k.Face, k.Glyph, k.SizeQ / 64.0, k.Sub * 0.25, (k.Flags & 1) != 0, (k.Flags & 2) != 0, p.Smooth, 0, false, null, out var spec))
            {
                var m = new byte[spec.W * spec.H];
                if (Canvas2D.GlyphFiller.ForThread.Fill(null, spec, m))
                {
                    r.Mask = m;
                    r.W = spec.W;
                    r.H = spec.H;
                    r.Left = spec.Left;
                    r.Top = spec.Top;
                }
            }
        }
        catch { return; }
        r.Ticks = Stopwatch.GetTimestamp() - t0;
        if (_ready.TryAdd(k, r))
            Interlocked.Add(ref _readyBytes, (r.Mask?.Length ?? 0) + 64);
        Interlocked.Add(ref _prewarmTicks, r.Ticks);
        Interlocked.Increment(ref PrewarmDone);
    }

    /// <summary>A prewarmed mask for <paramref name="k"/> (taken out of the cache: the atlas holds it from now on).
    /// <c>Mask == null</c>: the glyph has no coverage (an empty slot).</summary>
    public static bool TakePrewarmed(in GlyphAtlas.Key k, out Prewarmed r)
    {
        if (_ready.IsEmpty || !_ready.TryRemove(k, out r!))
        {
            r = null!;
            return false;
        }
        Interlocked.Add(ref _readyBytes, -((r.Mask?.Length ?? 0) + 64));
        PrewarmHits++;
        return true;
    }

    /// <summary>Forget prewarmed glyphs of faces / sizes (fonts changed, or a test wants a cold start).</summary>
    public static void ClearPrewarm()
    {
        while (_prewarm.TryDequeue(out _))
        {
        }
        _ready.Clear();
        Interlocked.Exchange(ref _readyBytes, 0);
        _combos.Clear();
    }

    private static void RunQueued(GlyphJob j)
    {
        Execute(j);
        Interlocked.Decrement(ref j.Refs);   // (the queue's hold; 0 = the main thread let it go already: it is dropped)
    }

    /// <summary>Fill (and blur) one queued glyph into its mask. Any thread; touches only locals and the thread's own filler until
    /// it publishes the result (unless the main thread published its own meanwhile).</summary>
    private static void Execute(GlyphJob j)
    {
        if (Interlocked.CompareExchange(ref j.State, 1, 0) != 0)
            return;
        long t0 = Stopwatch.GetTimestamp();
        long c0 = Prof.SpikeMs > 0 ? ThreadCpuNs() : 0;
        var tt0 = Prof.SpikeMs > 0 ? ThreadTimes() : default;
        var mask = Fill(j, j.Mask, out bool any);
        long ticks = Stopwatch.GetTimestamp() - t0;
        if (Interlocked.CompareExchange(ref j.State, 4, 1) != 1)
            return;   // the main thread filled it meanwhile
        j.Mask = mask;
        j.Any = any;
        j.Ticks = ticks;
        if (Prof.SpikeMs > 0)
        {
            j.CpuNs = ThreadCpuNs() - c0;
            var tt1 = ThreadTimes();
            j.SysUs = tt1.sysUs - tt0.sysUs;
            j.Faults = tt1.minflt - tt0.minflt;
        }
        Volatile.Write(ref j.State, 2);
    }

    /// <summary>The glyph's coverage (blurred when it has a text-shadow) in <paramref name="buf"/> when big enough, else a new array.</summary>
    private static byte[] Fill(GlyphJob j, byte[] buf, out bool any)
    {
        ref var g = ref j.Spec;
        int n = g.W * g.H;
        try
        {
            if (j.Blur > 0)
            {
                // the fill in a scratch mask, then Skia's mask blur grown by its reach (Canvas2D.BlurMask)
                var m = new byte[n];
                any = Canvas2D.GlyphFiller.ForThread.Fill(null, g, m);
                return Canvas2D.BlurMask(m, g.W, g.H, j.Blur, out _, out _, out _);
            }
            if (buf.Length < n)
                buf = new byte[Math.Max(n, 256)];
            else
                Array.Clear(buf, 0, n);
            any = Canvas2D.GlyphFiller.ForThread.Fill(null, g, buf);
            return buf;
        }
        catch (Exception e)
        {
            // never leave a hole: an empty mask (the glyph draws nothing) and one line in the log
            if (!_loggedError)
            {
                _loggedError = true;
                Console.Error.WriteLine("[dom glyph] rasterising " + j.Face + " glyph " + j.Glyph + ": " + e.Message);
            }
            any = false;
            return new byte[Math.Max(1, j.W * j.H)];
        }
    }

    /// <summary>
    /// Every reserved glyph filled: still-queued ones run here (newest first: the workers take the oldest), then the ones workers
    /// are filling are waited for — briefly: one filling longer than <see cref="StealAfterMs"/> (its worker preempted) is filled
    /// here too, and whichever result is published first is used (both are the same bytes).
    /// </summary>
    private static void JoinAll()
    {
        if (_pending.Count == 0)
            return;
        for (int i = _pending.Count - 1; i >= 0; i--)
            if (Volatile.Read(ref _pending[i].State) == 0)
            {
                Execute(_pending[i]);
                RanInline++;
            }
        long t0 = 0;
        foreach (var j in _pending)
        {
            var spin = new SpinWait();
            long w0 = 0;
            while (true)
            {
                int st = Volatile.Read(ref j.State);
                if (st is 2 or 3)
                    break;
                if (st == 0)
                {
                    Execute(j);
                    RanInline++;
                    continue;
                }
                if (t0 == 0)
                    t0 = Stopwatch.GetTimestamp();
                if (w0 == 0)
                    w0 = Stopwatch.GetTimestamp();
                if (st == 1 && (Stopwatch.GetTimestamp() - w0) * 1000.0 / Stopwatch.Frequency > StealAfterMs)
                {
                    long ts = Stopwatch.GetTimestamp();
                    var mask = Fill(j, Array.Empty<byte>(), out bool any);
                    if (Interlocked.CompareExchange(ref j.State, 3, 1) == 1)
                    {
                        j.Mask = mask;
                        j.Any = any;
                        j.Ticks = Stopwatch.GetTimestamp() - ts;
                        Steals++;
                        break;
                    }
                    continue;   // (the worker published first)
                }
                spin.SpinOnce(sleep1Threshold: -1);
            }
        }
        if (t0 != 0)
        {
            Waits++;
            WaitMs += (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        }
    }

    /// <summary>The atlas restarted: the reserved slots are gone — finish what runs and drop it all.</summary>
    public static void Discard()
    {
        JoinAll();
        foreach (var j in _pending)
            Return(j);
        _pending.Clear();
    }

    private static byte[] _stage = Array.Empty<byte>();

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct TimeSpec
    {
        public long Sec, Nsec;
    }
    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "clock_gettime")]
    private static extern int ClockGetTime(int clock, out TimeSpec t);
    [System.Runtime.InteropServices.DllImport("libc")] private static extern uint mach_thread_self();
    [System.Runtime.InteropServices.DllImport("libc")] private static extern int mach_port_deallocate(uint task, uint name);
    [System.Runtime.InteropServices.DllImport("libc")] private static extern uint mach_task_self();
    [System.Runtime.InteropServices.DllImport("libc")] private static extern unsafe int thread_info(uint thread, int flavor, int* info, ref uint count);
    [System.Runtime.InteropServices.DllImport("libc")] private static extern unsafe int getrusage(int who, long* usage);

    /// <summary>(diagnostics, macOS) the calling thread's user and system CPU time (µs) and the process's page faults (minor,
    /// major): system time + faults while rasterising = the kernel paging memory in, not the rasteriser.</summary>
    internal static unsafe (long userUs, long sysUs, long minflt, long majflt) ThreadTimes()
    {
        if (!OperatingSystem.IsMacOS())
            return default;
        try
        {
            uint th = mach_thread_self();
            int* info = stackalloc int[10];
            uint count = 10;
            long u = 0, sy = 0;
            if (thread_info(th, 3, info, ref count) == 0)
            {
                u = info[0] * 1_000_000L + info[1];
                sy = info[2] * 1_000_000L + info[3];
            }
            mach_port_deallocate(mach_task_self(), th);
            long* ru = stackalloc long[18];
            getrusage(0, ru);
            return (u, sy, ru[8], ru[9]);
        }
        catch { return default; }
    }

    /// <summary>The calling thread's CPU time in ns (CLOCK_THREAD_CPUTIME_ID; 0 where unavailable).</summary>
    internal static long ThreadCpuNs()
    {
        try
        {
            return ClockGetTime(OperatingSystem.IsMacOS() ? 16 : 3, out var t) == 0 ? t.Sec * 1_000_000_000 + t.Nsec : 0;
        }
        catch { return 0; }
    }

    /// <summary>
    /// Before the atlas is sampled: every reserved glyph filled and uploaded. Glyphs are placed left to right on shelves, so the
    /// ones reserved since the last flush on one shelf form one rectangle (their 1-px gaps and the space under shorter glyphs
    /// are unused atlas texels): one texture update each.
    /// </summary>
    public static void Flush(Action<int, int, int, int, byte[]> upload, Action<GlyphAtlas.Key> empty)
    {
        if (_pending.Count == 0)
            return;
        long f0 = Stopwatch.GetTimestamp();
        try
        {
            FlushCore(upload, empty);
        }
        finally { AddMainTicks(Stopwatch.GetTimestamp() - f0); }
    }

    private static void FlushCore(Action<int, int, int, int, byte[]> upload, Action<GlyphAtlas.Key> empty)
    {
        long pt = Prof.T();
        JoinAll();
        Prof.Add("glyph.join", pt);
        pt = Prof.T();
        int i = 0;
        while (i < _pending.Count)
        {
            var a = _pending[i];
            int k = i + 1, x1 = a.X + a.W, hMax = a.H;
            while (k < _pending.Count && _pending[k].Y == a.Y && _pending[k].X >= x1)
            {
                x1 = _pending[k].X + _pending[k].W;
                hMax = Math.Max(hMax, _pending[k].H);
                k++;
            }
            if (k == i + 1)
                upload(a.X, a.Y, a.W, a.H, a.Mask);
            else
            {
                int rw = x1 - a.X, n = rw * hMax;
                if (_stage.Length < n)
                    _stage = new byte[Math.Max(n, _stage.Length * 2)];
                Array.Clear(_stage, 0, n);
                for (int q = i; q < k; q++)
                {
                    var j = _pending[q];
                    int ox = j.X - a.X;
                    for (int y = 0; y < j.H; y++)
                        Buffer.BlockCopy(j.Mask, y * j.W, _stage, y * rw + ox, j.W);
                }
                upload(a.X, a.Y, rw, hMax, _stage);
            }
            i = k;
        }
        if (Prof.On)
        foreach (var j in _pending)
        if (!j.Ready)
            Prof.Add("glyph.fill", Stopwatch.GetTimestamp() - j.Ticks);
        if (Prof.SpikeMs > 0)
            foreach (var j in _pending)
            {
                double ms = j.Ticks * 1000.0 / Stopwatch.Frequency;
                if (!j.Ready && ms > 1)
                    Console.WriteLine($"[dom slow glyph] {j.Face} glyph {j.Glyph} U+{j.Cp:X4} {j.SizePx:0.##}px {ms:0.00} ms (thread fill, cpu {j.CpuNs / 1e6:0.00} ms, sys {j.SysUs / 1000.0:0.00} ms, faults {j.Faults})");
            }
        foreach (var j in _pending)
        {
            if (!j.Any)
                empty(j.Key);
            // (a prewarm of the same glyph that finished after it was reserved on demand: not needed any more)
            if (!j.Ready && !_ready.IsEmpty && _ready.TryRemove(j.Key, out var dup))
                Interlocked.Add(ref _readyBytes, -((dup.Mask?.Length ?? 0) + 64));
            Return(j);
        }
        _pending.Clear();
        Prof.Add("glyph.upload", pt);
    }
}
