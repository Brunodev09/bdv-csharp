using System.Globalization;
using System.Text;
using BdvEngine.Rhi.WebGpu;

namespace BdvEngine;

/// <summary>[wyrdmark-gpuprof] The bench's GPU timeline.
///
/// <para><c>gpuPasses</c> (BDV_GPU_PASSES=1, every backend with timestamps): the measuring window's stamped pass intervals on
/// ONE continuous GPU timeline (frames overlap on a tile GPU: the next frame's first compute runs under this frame's post),
/// cut at each frame's last pass end, every stretch charged to the pass that ends it (from the later of its begin and the
/// previous end) or to "(gap before X)" — so per frame, passes + gaps = the GPU's frame interval. Values: [median, mean] ms.</para>
///
/// <para><c>gpuTimeline</c> (BDV_MTL_TIMELINE=1, macOS WebGPU): Metal's own command-buffer times (MetalTimeline) — wgpu-native
/// gives every pass its own MTLCommandBuffer, so the command buffers time the passes Metal writes no counters for (depth-only
/// passes, resolves, copies, compute passes recorded outside the context). Each command buffer that ends is charged from the
/// previous end, minus the time no command buffer of the process was on the GPU ("(GPU idle)"); stamped passes name their
/// command buffer (equal end times), the others are named after the passes the frame recorded between two stamped ones.</para>
/// </summary>
public sealed partial class Engine
{
    private static readonly int _mtlDumpFrame = int.TryParse(Environment.GetEnvironmentVariable("BDV_MTL_TIMELINE_DUMP"), out var df) ? df : 0;
    private int _mtlFirst = -1;
    private const int OpLogFrame = 20;   // the measured frame whose recorded passes name the unstamped command buffers

    // ── [wyrdmark-gpuprof] in-process A/B: BDV_BENCH_TOGGLE=<feature>:<K> flips a feature every K measured frames ──
    // The GPU is shared on the dev machine: other processes' work changes this process's GPU frame by up to 2× within
    // minutes, so separate runs (even interleaved) compare different contention. Alternating inside one run gives both states
    // the same contention. Reported: the frame intervals of each state (the CPU frame interval lags the GPU by the frames in
    // flight: the first 4 frames after a flip are dropped) and, with BDV_MTL_TIMELINE, the GPU frame intervals of each state.
    private static readonly Dictionary<string, Action<bool>> _toggles = new(StringComparer.OrdinalIgnoreCase)
    {
        ["autoresolve"] = on => Rhi.RhiGl.AutoResolveEnabled = on ? !_arDefault : _arDefault,
        ["timestamps"] = on => { if (Gfx.Rhi != null) Gfx.Rhi.FrameTiming = !on; },   // on = the pass timestamps OFF
        ["doftiles"] = on => DepthOfFieldEffect.ForceTiles = on,   // [wyrdmark-perf-render] on = the near tiles without a near blur (the old frame)
        ["foglate"] = on => FroxelFog.LateAB = on,                 // [wyrdmark-perf-render] on = the froxel fog after the shadow passes (the old order)
        ["regrab"] = on => FramePipeline.RegrabAB = on,            // [wyrdmark-perf-render] on = the post depth grab always copies
        ["aokernel"] = on => GtaoEffect.SharedKernelAB = on,       // [wyrdmark-perf-render] on = SAO in the shared GTAO/SAO kernel
        ["recvcull"] = on => MeshRenderer.ShadowReceiverCullAB = on,   // [wyrdmark-perf-render] on = every caster in the cascade box
        ["oceanfull"] = on => OceanComponent.FullVariantAB = on,   // [wyrdmark-perf-render] on = the full water shader
        ["belt"] = on => Rhi.RhiGl.BeltAB = on,   // [wyrdmark-perf-render] on = queue.writeBuffer staging (no upload belt)
        ["fewsplits"] = on => Rhi.RhiGl.AsyncSplitCost = on ? 1 << 30 : _splitDefault,   // [wyrdmark-perf-render] on = only the 24-pass encoder splits
        ["pointcadence"] = on => MeshRenderer.PointCadenceAB = on,   // [wyrdmark-perf-render] on = every point cube every frame (ShadowAutoUpdate ignored)
        ["sundark"] = on => VolumetricSunEffect.SunDarkAB = on,      // [wyrdmark-perf-render] on = the sun march runs with no sun
        ["inflight"] = on => FramesInFlight = on ? (FramesInFlightDefault == 1 ? 2 : 1) : FramesInFlightDefault,   // [wyrdmark-perf-render] on = the other frames-in-flight bound (1 ↔ 2)
        ["cutoutprepass"] = on => MeshRenderer.CutoutPrePassAB = on ? !MeshRenderer.CutoutPrePassEnabled : null,
        ["fxaa"] = on => FxaaEffect.FastLumaAB = on ? !FxaaEffect.FastLumaEnabled : null,
        ["uidirectblend"] = on => Gui.Box.DirectBlendAB = on ? !Gui.Box.DirectBlendEnabled : null,
        ["shadowhook"] = on => SurfaceHookPrograms.SkipNonDisplacingShadowAB = on ? !SurfaceHookPrograms.SkipNonDisplacingShadow : null,
    };
    private static readonly int _splitDefault = Rhi.RhiGl.AsyncSplitCost;
    private static readonly bool _arDefault = Rhi.RhiGl.AutoResolveEnabled;
    /// <summary>[wyrdmark-perf-render] A game / module adds its own in-process A/B feature for <c>BDV_BENCH_TOGGLE=&lt;name&gt;:K</c>:
    /// <paramref name="flip"/>(true) switches the feature to its alternative state, (false) back to the default (called on the main
    /// thread between frames). A diagnostics hook: costs nothing unless the bench toggles that name.</summary>
    public static void RegisterBenchToggle(string name, Action<bool> flip) => _toggles[name] = flip;
    /// <summary>[wyrdmark-perf-render] A toggle by name; "a+b+c" flips every listed feature together (a whole pass's cuts against
    /// the frame before them, in one run: both states see the same contention).</summary>
    private static bool TryToggle(string name, out Action<bool> flip)
    {
        if (_toggles.TryGetValue(name, out flip!))
            return true;
        if (!name.Contains('+'))
            return false;
        var parts = name.Split('+', StringSplitOptions.RemoveEmptyEntries);
        foreach (var p in parts)
        if (!_toggles.ContainsKey(p))
        {
            Console.WriteLine($"[toggle] unknown feature '{p}' (known: {string.Join(", ", _toggles.Keys)})");
            return false;
        }
        flip = on => { foreach (var p in parts) _toggles[p](on); };
        _toggles[name] = flip;
        return true;
    }
    private static readonly (string name, int k)? _toggle = Environment.GetEnvironmentVariable("BDV_BENCH_TOGGLE") is { } tg && tg.Split(':') is [var tn, var tk] && int.TryParse(tk, out var tkn) && tkn >= 6 ? (tn, tkn) : null;
    private bool _toggleOn;
    private readonly List<(int frame, bool on)> _toggleFrames = new();
    private long _tgWritesPrev = -1;
    private readonly long[] _tgWrites = new long[2], _tgWriteFrames = new long[2];
    /// <summary>Per measured frame (bench row index): flip the toggled feature on schedule; returns the frame's state.</summary>
    private bool ToggleFrame(int measuredFrame, int engineFrame)
    {
        if (_toggle is not { } t || !TryToggle(t.name, out var flip))
            return false;
        bool on = (measuredFrame / t.k) % 2 == 1;
        if (on != _toggleOn)
        {
            flip(on);
            _toggleOn = on;
        }
        _toggleFrames.Add((engineFrame, on));
        // [wyrdmark-perf-render] the queue writes (writeBuffer / writeTexture) of the frame that just ended, by its state
        long w = WgpuDevice.Writes;
        if (_tgWritesPrev >= 0 && _toggleFrames.Count >= 2 && (measuredFrame - 1) % t.k >= 2)
        {
            int st = _toggleFrames[^2].on ? 1 : 0;
            _tgWrites[st] += w - _tgWritesPrev;
            _tgWriteFrames[st]++;
        }
        _tgWritesPrev = w;
        return on;
    }
    /// <summary>The toggle report (",\"toggle\":{…}") from the bench rows' intervals and the Metal timeline.</summary>
    private string ToggleJson(List<double[]> rows)
    {
        if (_toggle is not { } t || _toggleFrames.Count < 4 * t.k)
            return "";
        if (_toggleOn && TryToggle(t.name, out var flip))
        {
            flip(false);
            _toggleOn = false;
        }
        // rows[i] is the interval that ENDED at measured frame i+1's start; the GPU state that bounded it is ~2 frames older
        var cpu = new List<double>[2] { new(), new() };
        var work = new List<double>[2] { new(), new() };   // [wyrdmark-perf-render] the main thread's update + render of the state's frames
        var subs = new List<double>[2] { new(), new() };
        for (int i = 0; i < rows.Count; i++)
        {
            int j = i - 2;
            if (j < 4)
                continue;
            bool st = (j / t.k) % 2 == 1;
            bool clean = j % t.k >= 4;
            if (clean)
                cpu[st ? 1 : 0].Add(rows[i][0]);
            bool own = (i / t.k) % 2 == 1;
            if (i % t.k >= 2)
            {
                work[own ? 1 : 0].Add(rows[i][1] + rows[i][2]);
                subs[own ? 1 : 0].Add(rows[i][7]);
            }
        }
        var gpu = new List<double>[2] { new(), new() };
        if (MetalTimeline.Enabled)
        {
            var endOf = new SortedDictionary<int, double>();
            foreach (var c in MetalTimeline.Records)
            if (c.GpuEnd > 0)
                endOf[c.Frame] = Math.Max(endOf.TryGetValue(c.Frame, out var v) ? v : 0, c.GpuEnd);
            var stateOf = new Dictionary<int, (bool on, int idx)>();
            for (int i = 0; i < _toggleFrames.Count; i++)
                stateOf[_toggleFrames[i].frame] = (_toggleFrames[i].on, i);
            foreach (var (f, e) in endOf)
            {
                if (!stateOf.TryGetValue(f, out var s1) || !stateOf.TryGetValue(f - 1, out var s0) || s0.on != s1.on || !endOf.TryGetValue(f - 1, out var e0))
                    continue;
                if (s1.idx % t.k < 2)
                    continue;
                gpu[s1.on ? 1 : 0].Add((e - e0) * 1e3);
            }
        }
        static string St(List<double> l)
        {
            if (l.Count == 0)
                return "null";
            var a = l.OrderBy(x => x).ToArray();
            return string.Create(CultureInfo.InvariantCulture, $"{{\"median\":{a[a.Length / 2]:0.###},\"mean\":{a.Average():0.###},\"p25\":{a[a.Length / 4]:0.###},\"n\":{a.Length}}}");
        }
        string Wr(int st) => _tgWriteFrames[st] > 0 ? (_tgWrites[st] / (double)_tgWriteFrames[st]).ToString("0.#", CultureInfo.InvariantCulture) : "null";
        string js = string.Create(CultureInfo.InvariantCulture, $",\"toggle\":{{\"feature\":\"{t.name}\",\"period\":{t.k},\"intervalOff\":{St(cpu[0])},\"intervalOn\":{St(cpu[1])},\"gpuOff\":{St(gpu[0])},\"gpuOn\":{St(gpu[1])},\"workOff\":{St(work[0])},\"workOn\":{St(work[1])},\"submitsOff\":{St(subs[0])},\"submitsOn\":{St(subs[1])},\"queueWritesOff\":{Wr(0)},\"queueWritesOn\":{Wr(1)}}}");
        Console.WriteLine("[toggle] " + js.TrimStart(','));
        return js;
    }

    private static bool _abRegistered;
    private void TimelineFrameStart(int frame, bool measuring)
    {
        if (!_abRegistered)
        {
            // [wyrdmark-gpuprof] in-frame pixel proofs (BDV_AB=…): the same frame rendered A, A, B
            _abRegistered = true;
            bool ar = Rhi.RhiGl.AutoResolveEnabled;
            RenderAB.Register("autoresolve", on => Rhi.RhiGl.AutoResolveEnabled = on ? !ar : ar);
        }
        Rhi.RhiGl.TimelineFrame = frame;
        Rhi.RhiGl.TimelineRecording = measuring && Rhi.RhiGl.PassLabels;
        if (!MetalTimeline.Enabled)
            return;
        if (!MetalTimeline.Install())
            return;
        MetalTimeline.Poll();
        MetalTimeline.Recording = measuring;
        MetalTimeline.Frame = frame;
        if (measuring && _mtlFirst < 0)
            _mtlFirst = frame;
        int rel = frame - _mtlFirst;
        MetalTimeline.Logging = measuring && (rel == OpLogFrame || (_mtlDumpFrame > 0 && rel >= _mtlDumpFrame - 1 && rel <= _mtlDumpFrame + 5));
    }

    // ── stamped passes on one timeline (gpuPasses) ──

    /// <summary>gpuPasses on one timeline: (label, median, mean) ms per frame, biggest first; null without enough stamps.</summary>
    private static List<(string label, double median, double mean)>? StampPartition(out double frameMedian, out double frameMean, out int frames)
    {
        frameMedian = frameMean = 0;
        frames = 0;
        var st = Rhi.RhiGl.TimelineStamps;
        if (st.Count < 8)
            return null;
        var names = Rhi.RhiGl.PassLabelNames;
        var ivs = st.Where(s => s.E > 0).OrderBy(s => s.E).ToArray();
        // frame boundaries: the end of each frame's last pass (by the frame that recorded it)
        var lastEnd = new SortedDictionary<int, double>();
        foreach (var s in ivs)
            lastEnd[s.Frame] = Math.Max(lastEnd.TryGetValue(s.Frame, out var v) ? v : 0, s.E);
        var fr = lastEnd.Keys.ToArray();
        if (fr.Length < 8)
            return null;
        var bounds = new List<double>();
        for (int i = 2; i < fr.Length - 2; i++)
            bounds.Add(lastEnd[fr[i]]);   // full frames only
        bounds.Sort();
        frames = bounds.Count - 1;
        if (frames < 3)
            return null;
        var labNames = new List<string>(names);
        var gapIds = new Dictionary<int, int>();
        int GapOf(int lab)
        {
            if (!gapIds.TryGetValue(lab, out int g))
            {
                g = labNames.Count;
                labNames.Add("(gap before " + (lab < names.Count ? names[lab] : "?") + ")");
                gapIds[lab] = g;
            }
            return g;
        }
        var perFrame = new List<double[]>();
        var intervals = new List<double>();
        int k = 0;
        for (int f = 0; f < frames; f++)
        {
            double a = bounds[f], b = bounds[f + 1];
            var acc = new double[names.Count + 64];
            double prev = a;
            while (k < ivs.Length && ivs[k].E <= a)
                k++;
            for (int j = k; j < ivs.Length && ivs[j].E <= b; j++)
            {
                var s = ivs[j];
                double from = s.B > prev ? s.B : prev;
                if (from > prev)
                {
                    int g = GapOf(s.Label);
                    if (g >= acc.Length)
                        Array.Resize(ref acc, g + 64);
                    acc[g] += from - prev;
                }
                if (s.Label >= acc.Length)
                    Array.Resize(ref acc, s.Label + 64);
                acc[s.Label] += s.E - from;
                prev = s.E;
            }
            perFrame.Add(acc);
            intervals.Add(b - a);
        }
        frameMean = intervals.Average();
        intervals.Sort();
        frameMedian = intervals[intervals.Count / 2];
        var outl = new List<(string, double, double)>();
        for (int l = 0; l < labNames.Count; l++)
        {
            var xs = perFrame.Select(a => l < a.Length ? a[l] : 0).OrderBy(x => x).ToArray();
            double mean = xs.Average();
            if (mean <= 0.0005)
                continue;
            outl.Add((labNames[l], xs[xs.Length / 2], mean));
        }
        return outl.OrderByDescending(t => t.Item3).ToList();
    }

    // ── Metal command buffers (gpuTimeline) ──

    private static bool InternalCb(string l) => l.StartsWith("(wgpu internal) Pre Pass", StringComparison.Ordinal) || l.StartsWith("(wgpu internal) Transit", StringComparison.Ordinal) || l.StartsWith("(wgpu internal) PendingWrites", StringComparison.Ordinal);

    /// <summary>The gpuTimeline JSON member (",\"gpuTimeline\":{…}") or "" when unavailable; prints a readable table too.</summary>
    private string TimelineJson()
    {
        if (!MetalTimeline.Enabled)
            return "";
        MetalTimeline.Poll();
        // [wyrdmark-perf-render] the run's command-buffer high-water marks (frame numbers from the run's first frame; measuring from _mtlFirst)
        Console.WriteLine($"[mtl-timeline] {MetalTimeline.Commits} command buffers committed; most in one frame {MetalTimeline.MaxPerFrame} (frame {MetalTimeline.MaxPerFrameAt}), most alive at once {MetalTimeline.MaxPending} (frame {MetalTimeline.MaxPendingAt}); measuring from frame {_mtlFirst}");
        var cbs = MetalTimeline.Records.Where(c => c.GpuEnd > 0 && c.GpuStart > 0).ToArray();
        if (cbs.Length < 50)
            return "";
        var lab = MetalTimeline.Labels;
        var endOf = new SortedDictionary<int, double>();
        var countOf = new Dictionary<int, int>();
        foreach (var c in cbs)
        {
            endOf[c.Frame] = Math.Max(endOf.TryGetValue(c.Frame, out var v) ? v : 0, c.GpuEnd);
            countOf[c.Frame] = (countOf.TryGetValue(c.Frame, out var n) ? n : 0) + 1;
        }
        var fr = endOf.Keys.ToArray();
        if (fr.Length < 8)
            return "";
        int fa = fr[2], fb = fr[^3];
        double W0 = endOf[fa], W1 = endOf[fb];
        int frames = fr.Count(f => f > fa && f <= fb);
        if (frames < 3 || W1 <= W0)
            return "";
        var gpuIv = new List<double>();
        for (int i = 3; i < fr.Length - 2; i++)
            gpuIv.Add((endOf[fr[i]] - endOf[fr[i - 1]]) * 1e3);
        if (_mtlDumpFrame > 0)
            Console.WriteLine("[gpu-timeline] frame intervals: " + string.Join(" ", gpuIv.Take(80).Select(x => x.ToString("F1", CultureInfo.InvariantCulture))));
        gpuIv.Sort();
        // coverage: the union of every command buffer's [GPU start, GPU end] (internal ones included)
        var cov = new List<(double s, double e)>();
        foreach (var c in cbs.OrderBy(c => c.GpuStart))
        {
            double s = Math.Max(c.GpuStart, W0), e = Math.Min(c.GpuEnd, W1);
            if (e <= s)
                continue;
            if (cov.Count > 0 && s <= cov[^1].e)
            {
                if (e > cov[^1].e)
                    cov[^1] = (cov[^1].s, e);
            }
            else
                cov.Add((s, e));
        }
        double Busy(double a, double b)
        {
            double t = 0;
            foreach (var (s, e) in cov)
            {
                if (e <= a)
                    continue;
                if (s >= b)
                    break;
                t += Math.Min(e, b) - Math.Max(s, a);
            }
            return t;
        }
        // names: stamped pass ends (ns on the host clock — Metal's GPU timestamps on Apple GPUs) → labels
        var pl = Rhi.RhiGl.PassLabelNames;
        var stampEnds = Rhi.RhiGl.TimelineStamps.Where(p => p.E > 0).Select(p => (e: p.E / 1e3, lab: p.Label)).OrderBy(p => p.e).ToArray();
        string? Stamped(double end)
        {
            int lo = 0, hi = stampEnds.Length - 1;
            while (lo <= hi)
            {
                int m = (lo + hi) >> 1;
                if (stampEnds[m].e < end - 3e-6)
                    lo = m + 1;
                else
                    hi = m - 1;
            }
            return lo < stampEnds.Length && Math.Abs(stampEnds[lo].e - end) <= 3e-6 && stampEnds[lo].lab < pl.Count ? pl[stampEnds[lo].lab] : null;
        }
        // one frame's op log: the unstamped work it recorded before each stamped pass label, and the passes that share a label
        var before = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var stampedOps = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        {
            int logFrame = _mtlFirst + OpLogFrame;
            var pending = new List<string>();
            foreach (var o in MetalTimeline.Ops)
            {
                if (o.Frame != logFrame)
                    continue;
                if (o.Kind is 'R' or 'C')
                {
                    if (o.Stamped && o.Pass != null)
                    {
                        if (!before.TryGetValue(o.Pass, out var set))
                            before[o.Pass] = set = new();
                        foreach (var p in pending)
                        if (!set.Contains(p))
                            set.Add(p);
                        pending.Clear();
                        if (!stampedOps.TryGetValue(o.Pass, out var so))
                            stampedOps[o.Pass] = so = new();
                        so.Add((o.Kind == 'R' ? "pass " : "compute ") + (o.Label ?? "?"));
                    }
                    else
                        pending.Add((o.Kind == 'R' ? "pass " : "compute ") + (o.Label ?? "?"));
                }
                else if (o.Kind == 't')
                    pending.Add("copy " + o.Label);
            }
        }
        var events = cbs.Where(c => !InternalCb(lab[c.Label]) && c.GpuEnd > W0 && c.GpuEnd <= W1).OrderBy(c => c.GpuEnd).ToArray();
        var named = new string?[events.Length];
        for (int i = 0; i < events.Length; i++)
            named[i] = Stamped(events[i].GpuEnd);
        // several stamped passes under one label (e.g. the GTAO compute and the pass after it): name each by its recorded pass
        {
            var seen = new Dictionary<(int, string), int>();
            foreach (var i in Enumerable.Range(0, events.Length).OrderBy(i => events[i].Commit))
            {
                if (named[i] is not { } l || !stampedOps.TryGetValue(l, out var so) || so.Count < 2)
                    continue;
                var key = (events[i].Frame, l);
                int k = seen.TryGetValue(key, out var kk) ? kk : 0;
                seen[key] = k + 1;
                if (k < so.Count)
                    named[i] = l + " [" + so[k] + "]";
            }
        }
        string? next = null;   // unmatched: named after the next stamped command buffer and what the frame recorded before it
        for (int i = events.Length - 1; i >= 0; i--)
        {
            if (named[i] != null)
            {
                next = named[i];
                continue;
            }
            string what = next != null && before.TryGetValue(next, out var set) && set.Count > 0 ? ": " + string.Join(" + ", set) : "";
            named[i] = "(unstamped before " + (next ?? "the frame end") + what + ")";
        }
        var acc = new Dictionary<string, double>(StringComparer.Ordinal);
        void Add(string k, double v)
        {
            if (v > 0)
                acc[k] = (acc.TryGetValue(k, out var x) ? x : 0) + v;
        }
        const string Idle = "(GPU idle: no command buffer of this process on the GPU)";
        double prev = W0;
        for (int i = 0; i < events.Length; i++)
        {
            double e = events[i].GpuEnd;
            if (e <= prev)
                continue;
            double busy = Busy(prev, e);
            Add(named[i]!, busy * 1e3);
            Add(Idle, (e - prev - busy) * 1e3);
            prev = e;
        }
        double total = (W1 - W0) * 1e3;
        double idleMs = acc.TryGetValue(Idle, out var im) ? im : 0;
        var rows = acc.OrderByDescending(kv => kv.Value).ToArray();
        var cbPer = fr.Where(f => f > fa && f <= fb).Select(f => countOf[f]).OrderBy(x => x).ToArray();
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $",\"gpuTimeline\":{{\"source\":\"Metal command buffers (BDV_MTL_TIMELINE)\",\"frames\":{frames},\"intervalMean\":{total / frames:0.###},\"intervalMedian\":{gpuIv[gpuIv.Count / 2]:0.###},\"intervalP25\":{gpuIv[gpuIv.Count / 4]:0.###},\"idleMean\":{idleMs / frames:0.###},\"commandBuffersPerFrame\":{cbPer[cbPer.Length / 2]},\"dropped\":{MetalTimeline.Dropped},\"byPass\":{{");
        bool first = true;
        foreach (var (k, v) in rows)
        {
            sb.Append(first ? "" : ",").Append('"').Append(k.Replace("\"", "'")).Append("\":").Append((v / frames).ToString("0.###", CultureInfo.InvariantCulture));
            first = false;
        }
        sb.Append("}}");
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"[gpu-timeline] {frames} frames: GPU frame interval mean {total / frames:F2} ms (median {gpuIv[gpuIv.Count / 2]:F2}, p25 {gpuIv[gpuIv.Count / 4]:F2}), idle {idleMs / frames:F2} ms/frame, {cbPer[cbPer.Length / 2]} command buffers/frame"));
        foreach (var (k, v) in rows)
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"[gpu-timeline] {v / frames,7:F3} ms  {k}"));
        return sb.ToString();
    }

    private void TimelineDump()
    {
        if (!MetalTimeline.Enabled || _mtlDumpFrame <= 0)
            return;
        var cbs = MetalTimeline.Records;
        var lab = MetalTimeline.Labels;
        var pl = Rhi.RhiGl.PassLabelNames;
        int f0 = _mtlFirst + _mtlDumpFrame;
        double hb = double.MaxValue;
        foreach (var c in cbs)
        if (c.Frame == f0 && c.GpuStart > 0)
            hb = Math.Min(hb, c.GpuStart);
        foreach (var c in cbs)
            if (c.Frame >= f0 && c.Frame <= f0 + 4)
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"[mtl-dump] f{c.Frame - f0} cb {lab[c.Label],-24} commit {(c.Commit - hb) * 1e3,8:F3}  kernel {(c.KernelStart - hb) * 1e3,8:F3}→{(c.KernelEnd - hb) * 1e3,8:F3}  gpu {(c.GpuStart - hb) * 1e3,8:F3} → {(c.GpuEnd - hb) * 1e3,8:F3} ({(c.GpuEnd - c.GpuStart) * 1e3,6:F3})"));
        foreach (var o in MetalTimeline.Ops)
            if (o.Frame >= f0 - 1 && o.Frame <= f0 + 5)
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"[mtl-dump] f{o.Frame - f0} op {o.Kind} {(o.T - hb) * 1e3,8:F3} {(o.Stamped ? "S" : "-")} {o.Pass} | {o.Label}"));
        foreach (var p in Rhi.RhiGl.TimelineStamps)
            if (p.Frame >= f0 - 1 && p.Frame <= f0 + 5)
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"[mtl-dump] f{p.Frame - f0} pass {(p.B > 0 ? p.B - hb * 1e3 : -1),8:F3} → {(p.E > 0 ? p.E - hb * 1e3 : -1),8:F3} ({(p.B > 0 && p.E > 0 ? p.E - p.B : 0),6:F3})  {pl[p.Label]}"));
    }
}
