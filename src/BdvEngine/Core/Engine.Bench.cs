using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace BdvEngine;

/// <summary>
/// <c>--bench N [--bench-warm ms]</c>: uncapped frame-time measurement, the method of docs/audits/performance.md. The
/// window is hidden and never swapped (on macOS a visible window is paced at 60 Hz by the compositor whatever the swap
/// interval), the frame renders into an offscreen target of exactly <c>--size</c>, and a fence ring keeps at most two
/// frames in flight (like a swap chain; the wait shows up as <c>wait</c>). Once <see cref="BenchReadyProbe"/> says the app
/// is ready (null: from the first frame) and <c>--bench-warm</c> ms (default 5000) have passed, N frames are recorded;
/// then one line <c>[bench] {json}</c> is printed (medians / p95 / means in ms: frame interval, update, render, fence
/// wait; main-thread and process CPU per frame; GC) and the window closes.
/// </summary>
public sealed partial class Engine
{
    private static readonly int _benchN = (int)BenchArg("--bench", 0);
    private static readonly double _benchWarmMs = BenchArg("--bench-warm", 5000);
    /// <summary><c>--bench-warm-frames N</c>: warm up N frames after ready instead of <c>--bench-warm</c> ms (with a
    /// deterministic page clock — <c>--vt</c> — both engines then measure the same stretch of the game).</summary>
    private static readonly int _benchWarmFrames = (int)BenchArg("--bench-warm-frames", -1);
    private int _bReadyFrame = -1;

    /// <summary>True under <c>--bench N</c>.</summary>
    public static bool Benchmarking => _benchN > 0;

    /// <summary>Polled once a frame until true: the app is in the state to measure (a game: playing). Null = ready from
    /// the first frame.</summary>
    public static Func<bool>? BenchReadyProbe;

    /// <summary>Extra per-frame sections an app times itself (ms this frame), reported with the engine's.</summary>
    public static readonly Dictionary<string, double> BenchSections = new(StringComparer.Ordinal);

    private static double BenchArg(string flag, double def)
    {
        var a = Environment.GetCommandLineArgs();
        int i = Array.IndexOf(a, flag);
        return i >= 0 && i + 1 < a.Length && double.TryParse(a[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : def;
    }

    private long _bReadyTs = -1, _bFrameStart, _bUpdEnd, _bRenStart, _bRenEnd, _bWait, _bMeasureT0;
    private bool _bMeasuring;
    private int _bFrame, _bDraws, _bDrawsUpdate, _bDrawBase;
    private long _bGpuMark, _bSubMark, _bPassMark;   // [wave 3 perf] RhiGl draw / submit counters at the frame start
    private readonly nint[] _bFences = new nint[3];
    private readonly List<double[]> _bRows = new();
    private readonly Dictionary<string, List<double>> _bSect = new(StringComparer.Ordinal);
    private double _bThr0, _bProc0, _bReadyAtMs;
    private int _bGc0, _bGc1, _bGc2, _bGcSeen;
    private long _bAlloc0;
    private readonly List<double> _bGpu = new();   // [malleus-environment] WebGPU frame GPU time (timestamp queries)
    private readonly List<double> _bGpuSpan = new();   // [malleus-perf] the same frames' first-begin-to-last-end span
    private long _bGpuSeen;                           // [malleus-perf] RhiGl.GpuFrameSamples already recorded
    private long _bFootPeak;                          // [malleus-perf] phys_footprint sampled while measuring (max)
    private string? _drawLogReport;                   // [malleus-perf3] BDV_DRAWLOG: the recorded frame's draw report
    private readonly Dictionary<string, List<double>> _bPassMs = new(StringComparer.Ordinal);   // [malleus-perf2] BDV_GPU_PASSES
    private long _bWritten0, _bWrites0;   // [malleus-perf2] bytes / calls handed to queue.writeBuffer / writeTexture while measuring
    private long _bGiDraws0, _bGiCalls0, _bGiEntries0;   // [wyrdmark-gpuprof]

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
    private static readonly bool BenchGpuTime = Environment.GetEnvironmentVariable("BDV_BENCH_GPUTIME") != "0";   // [wyrdmark-gpuprof]

    /// <summary>Start of an engine frame; true when the measurement is complete (the window is closing).</summary>
    private bool BenchFrameStart()
    {
        long now = Stopwatch.GetTimestamp();
        RenderStats.EndFrame(capture: _bFrameStart != 0 && _bMeasuring);
        if (_bFrameStart != 0 && _bMeasuring)
        {
            int gcNow = GC.CollectionCount(0);
            // [wave 3 perf] WebGPU draw calls / encoder submits recorded since the last frame start (update included)
            long gd = Gfx.Rhi?.DrawCount ?? 0, gs = Gfx.Rhi?.SubmitCount ?? 0, gp = Gfx.Rhi?.PassCount ?? 0;
            _bRows.Add(new[] { Ms(now - _bFrameStart), Ms(_bUpdEnd - _bFrameStart), Ms(_bRenEnd - _bRenStart), Ms(_bWait), _bDraws, gcNow != _bGcSeen ? 1 : 0, gd - _bGpuMark, gs - _bSubMark, gp - _bPassMark });
            _bGcSeen = gcNow;
            foreach (var (k, v) in BenchSections)
            {
                if (!_bSect.TryGetValue(k, out var l))
                    _bSect[k] = l = new();
                l.Add(v);
            }
            // [malleus-environment] (the newest resolved frame) [malleus-perf] once per resolved frame (not the same sample
            // again while the next one is in flight), busy = the union of the frame's pass intervals, + the span
            if (Gfx.Rhi is { } brhi && brhi.GpuFrameSamples != _bGpuSeen && brhi.GpuFrameMs > 0)
            {
                _bGpuSeen = brhi.GpuFrameSamples;
                _bGpu.Add(brhi.GpuFrameMs);
                _bGpuSpan.Add(brhi.GpuFrameSpanMs);
                if (Rhi.RhiGl.PassLabels)   // [malleus-perf2] BDV_GPU_PASSES: the frame's GPU ms per labelled pass
                {
                    var pm = brhi.FramePassMs;
                    var names = Rhi.RhiGl.PassLabelNames;
                    for (int li = 0; li < names.Count && li < pm.Length; li++)
                    {
                        if (!_bPassMs.TryGetValue(names[li], out var pl))
                        {
                            _bPassMs[names[li]] = pl = new List<double>();
                            for (int z = 0; z < _bGpu.Count - 1; z++)
                                pl.Add(0);
                        }
                        pl.Add(pm[li]);
                    }
                }
            }
            if ((_bRows.Count & 31) == 0)
                _bFootPeak = Math.Max(_bFootPeak, ProcessMemory.PhysFootprint);   // [malleus-perf]
            if (Rhi.DrawLog.On)
            {
                if (Rhi.DrawLog.Recording)
                {
                    Rhi.DrawLog.Recording = false;
                    _drawLogReport = Rhi.DrawLog.Report();
                }
                else if (_bRows.Count == 60)
                    Rhi.DrawLog.Recording = true;
            }   // [malleus-perf3]
            if (RenderCensus.On && _bRows.Count == RenderCensus.AtFrame)
                RenderCensus.Armed = true;   // [malleus-perf2] BDV_CENSUS
            if (Graphics.OverdrawCount.On && _bRows.Count == Graphics.OverdrawCount.AtFrame)
                Graphics.OverdrawCount.Armed = true;   // [malleus-perf2] BDV_OVERDRAW
            if (RenderAB.Feature != null)
                RenderAB.Frame = _bRows.Count;   // [malleus-perf2] BDV_AB
            if (_bRows.Count >= _benchN)
            {
                BenchReport(now);
                _window.Close();
                return true;
            }
        }
        TimelineFrameStart(_bFrame + 1, _bMeasuring);   // [wyrdmark-gpuprof] BDV_MTL_TIMELINE: Metal command buffers of this frame
        if (_bMeasuring)
            ToggleFrame(_bRows.Count, _bFrame + 1);   // [wyrdmark-gpuprof] BDV_BENCH_TOGGLE: in-process A/B
        BenchSections.Clear();
        if (Rhi.RhiGl.PassLabels)
            Gfx.Rhi?.SetPassLabel("frame start (update-time renders: probes, canvases, captures)");   // [malleus-perf2]
        _bGpuMark = Gfx.Rhi?.DrawCount ?? 0;
        _bSubMark = Gfx.Rhi?.SubmitCount ?? 0;
        _bPassMark = Gfx.Rhi?.PassCount ?? 0;   // [wave 3 perf]
        _bDrawBase = GLStats.DrawCalls;   // (reset at render start: draws issued during update — a web page's renderer.render — count too)
        _bFrameStart = now;
        _bWait = 0;
        _bFrame++;
        if (_bReadyTs < 0 && (BenchReadyProbe == null || SafeProbe()))
        {
            _bReadyTs = now;
            _bReadyFrame = _bFrame;
            _bReadyAtMs = (DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds;
            // [wyrdmark-gpuprof] BDV_BENCH_GPUTIME=0: no pass timestamps while measuring (Metal samples counters at every pass's
            // stage boundaries — the timestamps' own cost on the frame; the Metal timeline still times the frame)
            if (Gfx.Rhi != null && BenchGpuTime)
                Gfx.Rhi.FrameTiming = true;   // [malleus-environment] GPU ms per frame in the report (warms up with the bench)
        }
        if (_bReadyTs >= 0 && !_bMeasuring && (_benchWarmFrames >= 0 ? _bFrame - _bReadyFrame >= _benchWarmFrames : Ms(now - _bReadyTs) >= _benchWarmMs))
        {
            _bMeasuring = true;
            Rhi.RhiGl.AllocDrawsReset();   // [wyrdmark-perf-render] BDV_ALLOC_DRAWS counts the measured frames only
            _bMeasureT0 = now;
            _bThr0 = ThreadCpuMs();
            _bProc0 = Process.GetCurrentProcess().TotalProcessorTime.TotalMilliseconds;
            _bGc0 = GC.CollectionCount(0);
            _bGc1 = GC.CollectionCount(1);
            _bGc2 = GC.CollectionCount(2);
            _bGcSeen = _bGc0;
            _bAlloc0 = GC.GetTotalAllocatedBytes(false);
            _bWritten0 = Rhi.WebGpu.WgpuDevice.WrittenBytes;
            _bWrites0 = Rhi.WebGpu.WgpuDevice.Writes;   // [malleus-perf2]
            _bGiDraws0 = MeshRenderer.GpuInstIndirectDraws;
            _bGiCalls0 = MeshRenderer.GpuInstIndirectCalls;
            _bGiEntries0 = MeshRenderer.GpuInstIndirectSkipped;   // [wyrdmark-gpuprof]
            AllocTrace.Start();
            if (Dom.Prof.On)   // [rr-bench] Prof, not DOM: touching DOM here ran its static constructor (3.3 MB) inside the measured frames
                Dom.Prof.Reset();   // [perf-dom] BDV_DOM_PROF=1: the DOM's sections over the measured frames
            if (AllocTrace.Instance != null)
                AllocTrace.Instance.Recording = true;
        }
        return false;
    }

    private static bool SafeProbe()
    {
        try
        {
            return BenchReadyProbe!();
        }
        catch { return false; }
    }

    private void BenchUpdateEnd()
    {
        _bUpdEnd = Stopwatch.GetTimestamp();
        _bDrawsUpdate = GLStats.DrawCalls - _bDrawBase;
    }
    private void BenchRenderStart() => _bRenStart = Stopwatch.GetTimestamp();

    /// <summary>End of the frame's GPU submission: fence it, and wait for the fence from two frames ago.</summary>
    private void BenchRenderEnd()
    {
        _bRenEnd = Stopwatch.GetTimestamp();
        _bDraws = GLStats.DrawCalls + _bDrawsUpdate;
        int slot = _bFrame % 3;
        if (_bFences[slot] != 0)
            _gl.DeleteSync(_bFences[slot]);
        _bFences[slot] = _gl.FenceSync(Silk.NET.OpenGL.SyncCondition.SyncGpuCommandsComplete, Silk.NET.OpenGL.SyncBehaviorFlags.None);
        _gl.Flush();
        int old = (_bFrame + 1) % 3;
        if (_bFences[old] != 0)
        {
            long t0 = Stopwatch.GetTimestamp();
            _gl.ClientWaitSync(_bFences[old], Silk.NET.OpenGL.SyncObjectMask.Bit, 1_000_000_000UL);
            _bWait = Stopwatch.GetTimestamp() - t0;
            _gl.DeleteSync(_bFences[old]);
            _bFences[old] = 0;
        }
    }

    private void BenchReport(long now)
    {
        Rhi.RhiGl.AllocDrawsReport(_bRows.Count);   // [wyrdmark-perf-render] BDV_ALLOC_DRAWS (diagnostics)
        int n = _bRows.Count;
        double wall = Ms(now - _bMeasureT0);
        double thr = ThreadCpuMs() - _bThr0, proc = Process.GetCurrentProcess().TotalProcessorTime.TotalMilliseconds - _bProc0;
        static string Stat(IEnumerable<double> xs)
        {
            var a = xs.Where(double.IsFinite).OrderBy(x => x).ToArray();
            if (a.Length == 0)
                return "null";
            double Q(double q) => a[Math.Min(a.Length - 1, (int)Math.Floor(q * (a.Length - 1) + 0.5))];
            return string.Create(CultureInfo.InvariantCulture, $"{{\"median\":{Q(0.5):0.###},\"p95\":{Q(0.95):0.###},\"mean\":{a.Average():0.###}}}");
        }
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"{{\"frames\":{n},\"warmMs\":{_benchWarmMs},\"readyAtMs\":{_bReadyAtMs:0},\"size\":\"{_offFbW}x{_offFbH}\"");
        // [malleus-perf] work = interval − fence wait: the main thread's own time per frame (update + render + present)
        sb.Append($",\"work\":{Stat(_bRows.Select(r => r[0] - r[3]))}");
        sb.Append($",\"interval\":{Stat(_bRows.Select(r => r[0]))},\"update\":{Stat(_bRows.Select(r => r[1]))},\"render\":{Stat(_bRows.Select(r => r[2]))},\"wait\":{Stat(_bRows.Select(r => r[3]))},\"drawCalls\":{Stat(_bRows.Select(r => r[4]))}");
        if (Gfx.Rhi != null)
            sb.Append(CultureInfo.InvariantCulture, $",\"pipelines\":{Rhi.Shaders.PipelineStats.Created},\"pipelineMs\":{Rhi.Shaders.PipelineStats.Milliseconds:0},\"shaderMs\":{RhiShaderStats.Milliseconds:0}");   // [wave 3 perf] startup work
        if (Gfx.Rhi != null)
            sb.Append(CultureInfo.InvariantCulture, $",\"pipelinesPrecached\":{Rhi.Shaders.PipelinePrecache.PrecachedPipelines},\"precacheMs\":{Rhi.Shaders.PipelinePrecache.PrecacheMs:0},\"programsTaken\":{Rhi.Shaders.PipelinePrecache.Taken}");   // [malleus-perf]
        if (Gfx.Rhi != null)
            sb.Append($",\"gpuDraws\":{Stat(_bRows.Select(r => r[6]))},\"submits\":{Stat(_bRows.Select(r => r[7]))},\"passes\":{Stat(_bRows.Select(r => r[8]))}");   // [wave 3 perf]
        foreach (var (k, l) in _bSect)
            sb.Append($",\"{k}\":{Stat(l)}");
        // frames during which a gen-0+ collection ran vs the others (the GC's share of the tail)
        sb.Append($",\"intervalGcFrames\":{Stat(_bRows.Where(r => r[5] > 0).Select(r => r[0]))},\"intervalNoGc\":{Stat(_bRows.Where(r => r[5] == 0).Select(r => r[0]))}");
        sb.Append(CultureInfo.InvariantCulture, $",\"fps\":{n / (wall / 1000):0.#},\"threadCpuMsPerFrame\":{thr / n:0.###},\"processCpuMsPerFrame\":{proc / n:0.###}");
        sb.Append(CultureInfo.InvariantCulture, $",\"gc\":[{GC.CollectionCount(0) - _bGc0},{GC.CollectionCount(1) - _bGc1},{GC.CollectionCount(2) - _bGc2}],\"allocKBPerFrame\":{(GC.GetTotalAllocatedBytes(false) - _bAlloc0) / 1024.0 / n:0.#}");
        sb.Append(CultureInfo.InvariantCulture, $",\"uploadKBPerFrame\":{(Rhi.WebGpu.WgpuDevice.WrittenBytes - _bWritten0) / 1024.0 / n:0.#},\"uploadsPerFrame\":{(Rhi.WebGpu.WgpuDevice.Writes - _bWrites0) / (double)n:0.#}");   // [malleus-perf2]
        // [wyrdmark-perf-render] kept point cubes, skipped sun marches, frames in flight
        sb.Append(CultureInfo.InvariantCulture, $",\"keptPointCubes\":{MeshRenderer.KeptPointCubes},\"sunMarchSkipped\":{VolumetricSunEffect.SkippedDark},\"framesInFlight\":{FramesInFlight}");
        if (Gfx.Rhi is { BeltJobs: > 0 } rb)   // [wyrdmark-perf-render] the upload belt
            sb.Append(CultureInfo.InvariantCulture, $",\"uploadBelt\":{{\"jobs\":{rb.BeltJobs},\"fallbacks\":{rb.BeltFallbacks},\"chunks\":{rb.BeltChunks},\"MB\":{rb.BeltBytes / 1048576.0:0.##}}}");
        // [malleus-environment] GPU time per frame (WebGPU timestamps: the frame's first render pass to its last, idle gaps
        // included) and process memory (resident set; macOS reports no peak — sample `footprint <pid>` for GPU allocations)
        if (_bGpu.Count > 0)
            sb.Append($",\"gpu\":{Stat(_bGpu)}");
        // [wyrdmark-gpuprof] BDV_GPU_PASSES: the stamped passes on one timeline, cut per frame (passes + gaps = the GPU frame
        // interval; Engine.GpuTimeline.cs); the old per-frame-timer attribution (frames overlap: it did not add up) as a fallback
        if (StampPartition(out double tlMed, out double tlMean, out int tlFrames) is { } part)
        {
            sb.Append(CultureInfo.InvariantCulture, $",\"gpuPassesFrame\":{{\"frames\":{tlFrames},\"median\":{tlMed:0.###},\"mean\":{tlMean:0.###}}}");
            sb.Append(",\"gpuPasses\":{");
            bool first = true;
            foreach (var (k, med, mean) in part)
            {
                sb.Append(CultureInfo.InvariantCulture, $"{(first ? "" : ",")}\"{k}\":[{med:0.###},{mean:0.###}]");
                first = false;
            }
            sb.Append('}');
        }
        else if (_bPassMs.Count > 0)   // [malleus-perf2] BDV_GPU_PASSES: median / mean GPU ms per labelled pass
        {
            sb.Append(",\"gpuPasses\":{");
            bool first = true;
            foreach (var (k, l) in _bPassMs.OrderByDescending(kv => kv.Value.Count > 0 ? kv.Value.Average() : 0))
            {
                if (l.Count == 0 || l.Average() <= 0)
                    continue;
                var o = l.OrderBy(x => x).ToArray();
                sb.Append(CultureInfo.InvariantCulture, $"{(first ? "" : ",")}\"{k}\":[{o[o.Length / 2]:0.###},{l.Average():0.###}]");
                first = false;
            }
            sb.Append('}');
        }
        sb.Append(TimelineJson());   // [wyrdmark-gpuprof] BDV_MTL_TIMELINE: Metal's command buffers
        sb.Append(ToggleJson(_bRows));   // [wyrdmark-gpuprof] BDV_BENCH_TOGGLE
        if (MeshRenderer.GpuInstIndirectDraws > _bGiDraws0)   // [wyrdmark-gpuprof] InstancePool indirect draws / multi-draw calls / entries considered per frame
            sb.Append(CultureInfo.InvariantCulture, $",\"gpuinstIndirect\":{{\"draws\":{(MeshRenderer.GpuInstIndirectDraws - _bGiDraws0) / (double)n:0.#},\"calls\":{(MeshRenderer.GpuInstIndirectCalls - _bGiCalls0) / (double)n:0.#},\"entries\":{(MeshRenderer.GpuInstIndirectSkipped - _bGiEntries0) / (double)n:0.#}}}");
        if (Gfx.Rhi is { AutoResolvedBlits: > 0 } arr)
            sb.Append(CultureInfo.InvariantCulture, $",\"autoResolvedBlits\":{arr.AutoResolvedBlits}");   // [wyrdmark-gpuprof] resolves the passes already did
        // [malleus-perf] the span (gaps between submissions included) next to the busy time, the GPU samples' low tail
        // (a shared GPU only ever adds time: the 10th percentile is the cost with the least interference) and their count
        if (_bGpuSpan.Count > 0)
        {
            var g = _bGpu.OrderBy(x => x).ToArray();
            sb.Append(CultureInfo.InvariantCulture, $",\"gpuSpan\":{Stat(_bGpuSpan)},\"gpuP10\":{g[(int)(0.1 * (g.Length - 1))]:0.###},\"gpuSamples\":{g.Length}");
        }
        // [malleus-perf] hitches: frames that would miss a 60 Hz / 30 Hz deadline, the worst frame, p99
        {
            var iv = _bRows.Select(r => r[0]).Where(double.IsFinite).OrderBy(x => x).ToArray();
            if (iv.Length > 0)
                sb.Append(CultureInfo.InvariantCulture, $",\"over16ms\":{iv.Count(x => x > 1000.0 / 60)},\"over33ms\":{iv.Count(x => x > 1000.0 / 30)},\"p99\":{iv[(int)Math.Floor(0.99 * (iv.Length - 1) + 0.5)]:0.###},\"max\":{iv[^1]:0.###}");
        }
        // [malleus-perf] memory as the OS accounts it (GPU allocations included on Apple silicon: unified memory)
        {
            long foot = ProcessMemory.PhysFootprint;
            _bFootPeak = Math.Max(_bFootPeak, foot);
            sb.Append(CultureInfo.InvariantCulture, $",\"footprintMB\":{foot / 1048576.0:0},\"footprintMeasuredPeakMB\":{_bFootPeak / 1048576.0:0},\"footprintPeakMB\":{ProcessMemory.PhysFootprintPeak / 1048576.0:0},\"residentPeakMB\":{ProcessMemory.ResidentPeak / 1048576.0:0}");
            if (Gfx.Rhi != null)
                sb.Append(CultureInfo.InvariantCulture, $",\"metalMB\":{ProcessMemory.MetalAllocated / 1048576.0:0}");
            if (ShadowStats.Cascades > 0)   // [malleus-perf] what each sun cascade redrew the last time it rendered
            {
                sb.Append(",\"cascadeDraws\":[");
                for (int i = 0; i < ShadowStats.Cascades; i++)
                    sb.Append(i > 0 ? "," : "").Append(ShadowStats.CascadeDraws[i]);
                sb.Append(']');
            }
            // [malleus-perf2] the shadow passes' last CPU / GPU ms (GPU with BDV_SHADOW_GPUTIME=1): the stats a game reads
            sb.Append(CultureInfo.InvariantCulture, $",\"shadowCpuMs\":{ShadowStats.CpuMs:0.###},\"shadowGpuMs\":{(double.IsFinite(ShadowStats.GpuMs) ? ShadowStats.GpuMs : -1):0.###}");
            sb.Append(CultureInfo.InvariantCulture, $",\"meshCpuMB\":{MeshMemory.CpuBytes / 1048576.0:0.#},\"meshGpuMB\":{MeshMemory.GpuBytes / 1048576.0:0.#},\"meshes\":{MeshMemory.Meshes},\"meshReadbacks\":{MeshMemory.Readbacks}");
        }
        using (var me = Process.GetCurrentProcess())
            sb.Append(CultureInfo.InvariantCulture, $",\"workingSetMB\":{me.WorkingSet64 / 1048576.0:0},\"managedMB\":{GC.GetTotalMemory(false) / 1048576.0:0}");
        sb.Append(CultureInfo.InvariantCulture, $",\"load\":\"{LoadAvg()}\"}}");
        Console.WriteLine("[bench] " + sb);
        if (Environment.GetEnvironmentVariable("BDV_DOM_PROF") == "1")
            Console.Write("[domprof]\n" + Dom.Prof.Report(n));   // [perf-dom]
        TimelineDump();   // [wyrdmark-gpuprof]
        if (RenderStats.Enabled)
            Console.WriteLine("[drawstats] " + RenderStats.Report());
        if (AllocTrace.Instance != null)
        {
            AllocTrace.Instance.Recording = false;
            Console.WriteLine("[alloc] " + AllocTrace.Instance.Report(n));
        }
        if (MeshMemory.Track)
            Console.WriteLine("[meshkept]\n" + MeshMemory.KeptReport(40));   // [malleus-perf2]
        if (Rhi.WebGpu.GpuTally.On)
            Console.WriteLine("[gputally]\n" + Rhi.WebGpu.GpuTally.Report(50));   // [malleus-perf2]
        if (Rhi.GpuDupes.On)
            Console.WriteLine("[dupes]\n" + Rhi.GpuDupes.Report(60));   // [malleus-perf3]
        if (_drawLogReport != null)
            Console.WriteLine("[drawlog]\n" + _drawLogReport);   // [malleus-perf3]
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec
    {
        public long Sec, Nsec;
    }
    [DllImport("libc", EntryPoint = "clock_gettime")] private static extern int ClockGettime(int clk, out Timespec ts);

    /// <summary>CPU time of the calling thread (CLOCK_THREAD_CPUTIME_ID), ms; NaN where unavailable.</summary>
    private static double ThreadCpuMs()
    {
        try
        {
            return ClockGettime(OperatingSystem.IsMacOS() ? 16 : 3, out var ts) == 0 ? ts.Sec * 1000.0 + ts.Nsec / 1e6 : double.NaN;
        }
        catch { return double.NaN; }
    }

    private static string LoadAvg()
    {
        try
        {
            var p = Process.Start(new ProcessStartInfo("sysctl", "-n vm.loadavg") { RedirectStandardOutput = true });
            var s = p!.StandardOutput.ReadToEnd().Trim().Trim('{', '}').Trim();
            p.WaitForExit();
            return s;
        }
        catch { return ""; }
    }
}

/// <summary>[stats] <c>BDV_ALLOC_TRACE=1</c> with <c>--bench</c>: samples the runtime's allocation ticks (one per ~100 KB
/// allocated) by type while measuring and prints the top types with the bench report — where per-frame garbage comes from.</summary>
internal sealed class AllocTrace : System.Diagnostics.Tracing.EventListener
{
    internal static AllocTrace? Instance;
    internal volatile bool Recording;
    private readonly Dictionary<string, (long bytes, int ticks)> _byType = new();
    internal static void Start()
    {
        if (Environment.GetEnvironmentVariable("BDV_ALLOC_TRACE") == "1")
            Instance ??= new AllocTrace();
    }
    protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource source)
    {
        if (source.Name == "Microsoft-Windows-DotNETRuntime")
            EnableEvents(source, System.Diagnostics.Tracing.EventLevel.Verbose, (System.Diagnostics.Tracing.EventKeywords)0x1);   // GC keyword: AllocationTick
    }
    protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs e)
    {
        if (!Recording || e.EventName == null || !e.EventName.StartsWith("GCAllocationTick") || e.Payload == null)
            return;
        string type = "?";
        long amount = 0;
        for (int i = 0; i < e.PayloadNames!.Count; i++)
        {
            if (e.PayloadNames[i] == "TypeName")
                type = e.Payload[i] as string ?? "?";
            else if (e.PayloadNames[i] == "AllocationAmount64" && e.Payload[i] is ulong a64)
                amount = (long)a64;
            else if (e.PayloadNames[i] == "AllocationAmount" && amount == 0 && e.Payload[i] is uint a32)
                amount = a32;
        }
        lock (_byType)
        {
            _byType.TryGetValue(type, out var v);
            _byType[type] = (v.bytes + amount, v.ticks + 1);
        }
    }
    internal string Report(int frames)
    {
        lock (_byType)
            return string.Join(", ", _byType.OrderByDescending(kv => kv.Value.bytes).Take(25)
                .Select(kv => $"{kv.Key}: {kv.Value.bytes / 1024.0 / Math.Max(1, frames):0.#} KB/frame"));
    }
}
