using Silk.NET.OpenGL;

namespace BdvEngine.Rhi;

// [webgpu] Phase B wave 3: device completeness for the GL model on WebGPU (docs/WEBGPU.md §12) —
//  * the stencil test (glStencilFunc / glStencilOp / glStencilMask → the pipeline's depth-stencil state, the reference as
//    dynamic pass state, stencil clears as the pass's stencil load op, stencil contents kept across passes once written);
//  * glPolygonMode(GL_LINE) → wireframe pipelines (wgpu-native's PolygonModeLine);
//  * multisampled renderbuffers (glRenderbufferStorageMultisample) resolved by glBlitFramebuffer;
//  * GL_TIME_ELAPSED query objects → GPU timestamps written at the start / end of every render pass recorded while a query
//    is active (WebGPU on Apple GPUs samples counters at pass boundaries only), resolved at the submit and read back without
//    blocking; and the frame's GPU time for the stats overlay (FrameTiming / GpuFrameMs);
//  * base-instance draws (glDrawArraysInstancedBaseInstance & co: WebGPU's firstInstance; not in GL 4.1).
public sealed partial class RhiGl
{
    // ── wireframe ───────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>glPolygonMode (both faces; GL 4.1 core has no per-face modes). GL_LINE needs the device's PolygonModeLine
    /// feature (Metal: yes); GL_POINT draws filled (reported once).</summary>
    public void PolygonMode(TriangleFace face, Silk.NET.OpenGL.PolygonMode mode)
    {
        bool wire = mode == Silk.NET.OpenGL.PolygonMode.Line;
        if (wire && !Device.Caps.PolygonModeLine)
        {
            WarnOnce("polygon-line", "wireframe (PolygonModeLine) is not available on this device: filled");
            wire = false;
        }
        if (mode == Silk.NET.OpenGL.PolygonMode.Point)
            WarnOnce("polygon-point", "glPolygonMode(GL_POINT) is drawn filled on WebGPU");
        if (_s.Wire != wire)
        {
            _s.Wire = wire;
            Changed();
        }
    }

    // ── stencil ─────────────────────────────────────────────────────────────────────────────────────────────────────

    private uint _passStencilRef;
    /// <summary>Depth-stencil textures whose stencil holds something worth keeping (written by a draw or cleared): their passes
    /// load the stencil; others clear it to 0 (as before wave 3 — cheaper on tile GPUs, same contents).</summary>
    private readonly HashSet<GpuTexture> _stencilValid = new(ReferenceEqualityComparer.Instance);
    private bool _pendingStencil;
    private uint _pendingStencilValue;
    private long _pendingStencilTarget = -1;

    private static GpuStencilOperation StencilOpOf(StencilOp op) => op switch
    {
        Silk.NET.OpenGL.StencilOp.Zero => GpuStencilOperation.Zero,
        Silk.NET.OpenGL.StencilOp.Replace => GpuStencilOperation.Replace,
        Silk.NET.OpenGL.StencilOp.Invert => GpuStencilOperation.Invert,
        Silk.NET.OpenGL.StencilOp.Incr => GpuStencilOperation.IncrementClamp,
        Silk.NET.OpenGL.StencilOp.Decr => GpuStencilOperation.DecrementClamp,
        Silk.NET.OpenGL.StencilOp.IncrWrap => GpuStencilOperation.IncrementWrap,
        Silk.NET.OpenGL.StencilOp.DecrWrap => GpuStencilOperation.DecrementWrap,
        _ => GpuStencilOperation.Keep,
    };

    private static CompareFunction StencilCompare(StencilFunction f) => f switch
    {
        StencilFunction.Never => CompareFunction.Never,
        StencilFunction.Less => CompareFunction.Less,
        StencilFunction.Equal => CompareFunction.Equal,
        StencilFunction.Lequal => CompareFunction.LessEqual,
        StencilFunction.Greater => CompareFunction.Greater,
        StencilFunction.Notequal => CompareFunction.NotEqual,
        StencilFunction.Gequal => CompareFunction.GreaterEqual,
        _ => CompareFunction.Always,
    };

    /// <summary>The stencil part of a draw's pipeline state: on when the test is enabled and the target has a stencil aspect
    /// (GL: no stencil buffer = the test always passes).</summary>
    private void ApplyStencilState(ref Shaders.GpuGlslProgram.PipelineState st, Target t)
    {
        if (!_stencilTest || t.DepthFormat != GpuFormat.Depth24PlusStencil8)
            return;
        var face = new StencilFaceState(StencilCompare(_stencilFunc), StencilOpOf(_stencilFail), StencilOpOf(_stencilZFail), StencilOpOf(_stencilZPass));
        st.StencilFace = face;
        st.StencilReadMask = _stencilFuncMask & 0xFF;
        st.StencilWriteMask = _stencilMask & 0xFF;
        st.StencilKey = 1 | (int)face.Compare << 1 | (int)face.FailOp << 4 | (int)face.DepthFailOp << 7 | (int)face.PassOp << 10
                      | (int)st.StencilReadMask << 13 | (int)st.StencilWriteMask << 21;
    }

    /// <summary>Per stencilled draw: the reference (dynamic state) and, when the draw can write stencil, the target's stencil
    /// becomes worth loading in later passes.</summary>
    private void StencilDraw(GpuRenderPass pass, Target t)
    {
        uint r = (uint)_stencilRef & 0xFF;
        if (r != _passStencilRef)
        {
            pass.SetStencilReference(r);
            _passStencilRef = r;
        }
        if ((_stencilMask & 0xFF) != 0 && (_stencilFail != Silk.NET.OpenGL.StencilOp.Keep || _stencilZFail != Silk.NET.OpenGL.StencilOp.Keep || _stencilZPass != Silk.NET.OpenGL.StencilOp.Keep)
            && t.Depth is { } dv)
            _stencilValid.Add(dv.Texture);
    }

    /// <summary>glClear(GL_STENCIL_BUFFER_BIT) on a depth-stencil target: the next pass's stencil load op.</summary>
    private void ClearStencilAspect(Target t, bool withColorOrDepth)
    {
        if (_s.Scissor && !ScissorCoversTarget(t))
            WarnOnce("stencil-scissor", "scissored stencil clears are not supported on WebGPU: the whole stencil is cleared");
        if ((_stencilMask & 0xFF) != 0xFF)
            WarnOnce("stencil-clear-mask", "stencil clears under a partial stencil write mask clear every bit on WebGPU");
        if (_pass != null)
            EndPass();
        _pendingStencil = true;
        _pendingStencilValue = (uint)_clearStencil & 0xFF;
        _pendingStencilTarget = _drawFbo;
        if (!withColorOrDepth)
        {
            // a stencil-only clear: make sure the pass that applies it runs even when no draw follows (ResolvePendingClears)
            if (_pendingTarget != _drawFbo)
            {
                _pendingColor = _pendingDepth = false;
            }
            _pendingTarget = _drawFbo;
        }
    }

    /// <summary>The stencil half of a pass's depth attachment: a pending clear, else load what an earlier pass wrote, else
    /// clear to 0.</summary>
    private DepthAttachment StencilAttachment(DepthAttachment da)
    {
        var tex = da.View.Texture;
        if (_pendingStencil && _pendingStencilTarget == _drawFbo)
        {
            _pendingStencil = false;
            _pendingStencilTarget = -1;
            da.StencilLoad = LoadAction.Clear;
            da.ClearStencil = _pendingStencilValue;
            if (_pendingStencilValue != 0)
                _stencilValid.Add(tex);
            else
                _stencilValid.Remove(tex);
            return da;
        }
        if (_stencilValid.Contains(tex))
            da.StencilLoad = LoadAction.Load;
        return da;
    }

    // ── base-instance draws ─────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>glDrawArraysInstancedBaseInstance (GL 4.2): instance-rate attributes start at <paramref name="baseInstance"/>.
    /// Note: the translated <c>gl_InstanceID</c> is WebGPU's instance index, which includes the base (GL's doesn't).</summary>
    public void DrawArraysInstancedBaseInstance(PrimitiveType mode, int first, int count, int instances, int baseInstance)
        => Draw(mode, first, count, instances, false, default, 0, baseInstance: baseInstance);

    /// <summary>glDrawElementsInstancedBaseVertexBaseInstance (GL 4.2).</summary>
    public void DrawElementsInstancedBaseVertexBaseInstance(PrimitiveType mode, int count, DrawElementsType type, long offset, int instances, int baseVertex, int baseInstance)
        => Draw(mode, 0, count, instances, true, type, offset, baseVertex, baseInstance: baseInstance);

    // ── multisampling ───────────────────────────────────────────────────────────────────────────────────────────────

    private GpuTexture? _resolveTemp;
    private RenderPassDesc? _resolveDesc;

    /// <summary>Resolve a multisampled source view for a blit: straight into the destination when the blit is a 1:1 copy of the
    /// whole image into a single-sampled view of the same format (a resolve pass; returns <paramref name="src"/>, the caller is
    /// done), else into a temporary single-sampled texture the caller then copies / blits from (returned).</summary>
    private GpuTextureView? ResolveMultisampled(GpuTextureView src, GpuTextureView dst, (int x0, int y0, int x1, int y1) s, (int x0, int y0, int x1, int y1) d, out bool done)
    {
        done = false;
        bool whole = s == (0, 0, src.Width, src.Height) && d == s && dst.Width == src.Width && dst.Height == src.Height;
        if (whole && dst.Texture.Format == src.Texture.Format && dst.Texture.SampleCount == 1)
        {
            if (!AutoResolveDone(src, dst))
                Resolve(src, dst);   // [wyrdmark-gpuprof] already resolved by the passes
            done = true;
            return src;
        }
        var t = _resolveTemp;
        if (t == null || t.Width != src.Width || t.Height != src.Height || t.Format != src.Texture.Format)
        {
            Bury(t);
            _resolveTemp = t = Device.CreateTexture(TextureDesc.D2(src.Width, src.Height, src.Texture.Format, TextureUsage.RenderTarget | TextureUsage.Sampled | TextureUsage.CopySrc, label: "gl-msaa-resolve"));
        }
        Resolve(src, t.View);
        return t.View;
    }

    private void Resolve(GpuTextureView msaa, GpuTextureView single)
    {
        var enc = EncoderForPass();
        // [pipeline] a reused descriptor (WebGPU reads it at once): resolves allocate nothing
        bool reuse = Device.Backend == GraphicsBackend.WebGpu;
        var rpd = reuse ? (_resolveDesc ??= new RenderPassDesc { Color = new ColorAttachment[1], Label = "gl-msaa-resolve" }) : new RenderPassDesc { Color = new ColorAttachment[1], Label = "gl-msaa-resolve" };
        rpd.Color[0] = new ColorAttachment(msaa, LoadAction.Load) { Resolve = single };
        var pass = enc.BeginRenderPass(rpd);
        pass.End();
    }

    // ── GPU timer queries ───────────────────────────────────────────────────────────────────────────────────────────

    private sealed class TimerQuery
    {
        public bool Active, Ended;
        public long EndSerial;             // the encoder (Serial) the query ended in
        public ulong Begin = ulong.MaxValue, End;
        public ulong Busy;                 // [render texture] sum of the timed passes' own durations (no gaps between them)
        public int Outstanding;            // timestamp slots of this query not read back yet
        public bool Partial;               // a pass of the query got no timestamp slots (the set was full)
        // [malleus-perf] the frame timer keeps every timed pass's (begin, end): its GPU time is the UNION of those intervals —
        // the time the GPU spent on the frame's passes, without the idle gaps between submissions (CPU recording, other
        // processes' work between our command buffers) that the first-begin-to-last-end span includes, and without counting
        // twice the overlap of consecutive passes (a tile GPU runs the next pass's vertex stage under this one's fragments)
        public bool Frame;
        public ulong[] Iv = Array.Empty<ulong>();
        public int[] IvLab = Array.Empty<int>();   // [malleus-perf2] BDV_GPU_PASSES: each interval's pass label
        public int IvCount;
        public void AddInterval(ulong b, ulong e, int lab = 0)
        {
            if (IvCount * 2 + 2 > Iv.Length)
                Array.Resize(ref Iv, Math.Max(64, Iv.Length * 2));
            if (IvCount + 1 > IvLab.Length)
                Array.Resize(ref IvLab, Math.Max(32, IvLab.Length * 2));
            Iv[IvCount * 2] = b;
            Iv[IvCount * 2 + 1] = e;
            IvLab[IvCount] = lab;
            IvCount++;
        }
        /// <summary>[malleus-perf] Total length of the union of the recorded intervals (timestamp ticks).</summary>
        public ulong UnionTicks()
        {
            int n = IvCount;
            // insertion sort by begin (a frame has tens of passes, recorded nearly in order): no allocation
            for (int i = 1; i < n; i++)
            {
                ulong b = Iv[i * 2], e = Iv[i * 2 + 1];
                int lab = IvLab[i];
                int j = i - 1;   // [malleus-perf2] the pass label
                while (j >= 0 && Iv[j * 2] > b)
                {
                    Iv[(j + 1) * 2] = Iv[j * 2];
                    Iv[(j + 1) * 2 + 1] = Iv[j * 2 + 1];
                    IvLab[j + 1] = IvLab[j];
                    j--;
                }
                Iv[(j + 1) * 2] = b;
                Iv[(j + 1) * 2 + 1] = e;
                IvLab[j + 1] = lab;
            }
            ulong total = 0, cb = 0, ce = 0;
            bool open = false;
            for (int i = 0; i < n; i++)
            {
                ulong b = Iv[i * 2], e = Iv[i * 2 + 1];
                if (e <= b)
                    continue;
                if (!open)
                {
                    cb = b;
                    ce = e;
                    open = true;
                }
                else if (b <= ce)
                {
                    if (e > ce)
                        ce = e;
                }
                else
                {
                    total += ce - cb;
                    cb = b;
                    ce = e;
                }
            }
            if (open)
                total += ce - cb;
            return total;
        }
        /// <summary>Ended, its encoder submitted (<paramref name="serial"/> = the context's current Serial) and every slot read.</summary>
        public bool Available(long serial) => Ended && Outstanding == 0 && EndSerial < serial;
        public ulong ResultNs(double periodNs) => Begin == ulong.MaxValue || End <= Begin ? 0 : (ulong)((End - Begin) * periodNs);
        public void Reset()
        {
            Active = Ended = Partial = false;
            EndSerial = 0;
            Begin = ulong.MaxValue;
            End = 0;
            Busy = 0;
            Outstanding = 0;
            IvCount = 0;
        }
    }

    // Slots accumulate across the frame's submits (asynchronous ones included: they only write timestamps) and are resolved
    // + read back once — at the end of the frame (MarkFrameEnd), when a query result is asked for, or when the set runs
    // full — into a ring of reusable readbacks: no allocation per frame.
    private const int TimestampSlots = 512;
    private const int TimestampReadbacks = 4;
    private readonly Dictionary<uint, TimerQuery> _timers = new();
    private readonly List<TimerQuery> _activeTimers = new();
    private GpuQuerySet? _tsSet;
    private GpuBuffer? _tsResolve;
    private int _tsUsed;
    private bool _tsResolveNow;
    private GpuReadback?[] _tsReadbacks = new GpuReadback?[TimestampReadbacks];
    private GpuReadback? _tsResolveTarget;   // the readback this submit's resolve copies into
    /// <summary>(query, begin slot, end slot) of every timestamp written since the last resolve.</summary>
    private List<(TimerQuery q, int b, int e, int lab, int fr)> _tsPasses = new();   // [malleus-perf2]
    private readonly List<(GpuReadback read, List<(TimerQuery q, int b, int e, int lab, int fr)> passes)> _tsReads = new();
    private readonly Stack<List<(TimerQuery q, int b, int e, int lab, int fr)>> _tsListPool = new();
    private TimerQuery? _frameTimer;
    private readonly Queue<TimerQuery> _frameTimers = new();
    private readonly Stack<TimerQuery> _frameTimerPool = new();

    /// <summary>Measure each frame's GPU time (the frame's first render pass to its last; <see cref="GpuFrameMs"/>). Off by
    /// default (the engine turns it on while its stats box is shown); one timestamp per render pass (wgpu resets the slots a
    /// pass writes at Finish: a little CPU per pass) and one small readback per frame when on.</summary>
    public bool FrameTiming { get; set; } = Environment.GetEnvironmentVariable("BDV_WEBGPU_GPUTIME") == "1";
    /// <summary>The GPU time of the latest frame whose timestamps have arrived (ms; 0 until one has, or without timestamps).
    /// [malleus-perf] The union of the frame's timed pass intervals (render and compute passes): the GPU's busy time for the
    /// frame, idle gaps between its submissions excluded — the counterpart of WebGL's EXT_disjoint_timer_query_webgl2
    /// TIME_ELAPSED (ANGLE on Metal sums the command buffers' GPU durations). <see cref="GpuFrameSpanMs"/> is the old
    /// first-begin-to-last-end span.</summary>
    public double GpuFrameMs
    {
        get; private set;
    }
    /// <summary>[malleus-perf] The latest frame's first-pass-begin to last-pass-end span (ms), idle gaps included: with the
    /// frame split over several submits (async encoding, frame end), or a GPU shared with other processes, it can be many
    /// times <see cref="GpuFrameMs"/>.</summary>
    public double GpuFrameSpanMs
    {
        get; private set;
    }
    /// <summary>[malleus-perf] Frames whose GPU time has been resolved (a counter: one sample per increment).</summary>
    public long GpuFrameSamples
    {
        get; private set;
    }
    /// <summary>[malleus-perf] Timed passes in the latest resolved frame.</summary>
    public int GpuFramePasses
    {
        get; private set;
    }

    /// <summary>glBeginQuery. GL_TIME_ELAPSED: the GPU time from the first to the last render pass recorded until
    /// <see cref="EndQuery"/> (an open pass is ended so the next draws start a timed pass). Other targets: names only.</summary>
    public void BeginQuery(QueryTarget target, uint name)
    {
        if (target != QueryTarget.TimeElapsed)
        {
            WarnOnce("query-" + target, $"{target} queries are not supported on WebGPU: they read 0");
            return;
        }
        var q = new TimerQuery { Active = true };   // a new record per Begin (a result still in flight updates the old one)
        _timers[name] = q;
        if (!Device.Caps.TimestampQuery)
        {
            q.Active = false;
            q.Ended = true;
            return;
        }
        ResolvePendingClears();
        EndPass();
        _activeTimers.Add(q);
    }

    /// <summary>glEndQuery: ends the open pass (its end timestamp is the query's end).</summary>
    public void EndQuery(QueryTarget target)
    {
        if (target != QueryTarget.TimeElapsed)
            return;
        ResolvePendingClears();
        EndPass();
        foreach (var q in _activeTimers)
        {
            q.Active = false;
            q.Ended = true;
            q.EndSerial = Serial;
        }
        _activeTimers.Clear();
    }

    /// <summary>glGetQueryObject: <c>GL_QUERY_RESULT_AVAILABLE</c> polls without blocking; <c>GL_QUERY_RESULT</c> waits (it
    /// submits and resolves first when needed), in nanoseconds.</summary>
    public ulong GetQueryObject(uint name, QueryObjectParameterName p)
    {
        if (!_timers.TryGetValue(name, out var q))
            return p == QueryObjectParameterName.ResultAvailable ? 1ul : 0ul;
        PollTimestamps();
        if (p == QueryObjectParameterName.ResultAvailable)
            return q.Available(Serial) ? 1ul : 0ul;
        if (!q.Available(Serial) && q.Ended)
        {
            if (q.Outstanding > 0)
            {
                _tsResolveNow = true;
                Flush();
            }   // GL: the result query flushes
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!q.Available(Serial) && sw.ElapsedMilliseconds < 2000)
            {
                PollTimestamps();
                if (!q.Available(Serial))
                    Thread.Yield();
            }
        }
        return q.ResultNs(Device.TimestampPeriodNs);
    }

    /// <summary>[render texture] The summed durations of the render passes a finished GL_TIME_ELAPSED query timed (ns): its GPU
    /// work without the idle gaps between passes (submission latency, other work) that <see cref="GetQueryObject"/>'s
    /// first-begin-to-last-end span includes. Never blocks: 0 while the result is not available.</summary>
    public ulong GetQueryBusyNs(uint name)
    {
        if (!_timers.TryGetValue(name, out var q))
            return 0;
        PollTimestamps();
        return q.Available(Serial) ? (ulong)(q.Busy * Device.TimestampPeriodNs) : 0;
    }

    /// <summary>[malleus-perf] The raw GPU timestamps (ns) of a finished GL_TIME_ELAPSED query: its first pass's start and its
    /// last pass's end (for end-to-end attribution across overlapping passes); false while not available.</summary>
    public bool GetQueryRangeNs(uint name, out ulong beginNs, out ulong endNs)
    {
        beginNs = endNs = 0;
        if (!_timers.TryGetValue(name, out var q) || !q.Available(Serial) || q.Begin == ulong.MaxValue || q.End <= q.Begin)
            return false;
        double per = Device.TimestampPeriodNs;
        beginNs = (ulong)(q.Begin * per);
        endNs = (ulong)(q.End * per);
        return true;
    }

    private bool EnsureTimestampSet()
    {
        if (_tsSet != null)
            return true;
        _tsSet = Device.CreateTimestampQuerySet(TimestampSlots, "gl-timers");
        if (_tsSet == null)
            return false;
        _tsResolve = Device.CreateBuffer(new BufferDesc(TimestampSlots * 8, BufferUsage.QueryResolve | BufferUsage.CopySrc, "gl-timers-resolve"));
        for (int i = 0; i < _tsReadbacks.Length; i++)
            _tsReadbacks[i] = Device.CreateReadback(TimestampSlots * 8, "gl-timers-readback");
        return true;
    }

    private void AddSlot(TimerQuery q, int b, int e)
    {
        _tsPasses.Add((q, b, e, PassLabels ? _passLabel : 0, TimelineFrame));
        q.Outstanding++;
    }   // [wyrdmark-gpuprof] + the engine frame that recorded it

    // ── [wyrdmark-gpuprof] the bench's continuous timeline of stamped passes (Engine.GpuTimeline.cs: gpuPasses) ──
    /// <summary>The engine frame being recorded (the bench sets it at each frame start).</summary>
    public static int TimelineFrame;
    /// <summary>Keep every resolved frame-timer stamp in <see cref="TimelineStamps"/> (the bench's measuring window).</summary>
    public static bool TimelineRecording;
    /// <summary>One resolved pass: the frame that recorded it, its label, begin / end on the GPU clock (ms; B = 0: not written).</summary>
    public struct TimelineStamp
    {
        public int Frame, Label; public double B, E;
    }
    public static readonly List<TimelineStamp> TimelineStamps = new(32768);

    // ── [malleus-perf2] BDV_GPU_PASSES=1: GPU time per labelled pass, from the frame timer's own timestamps (no extra passes) ──
    /// <summary>[malleus-perf2] Label the frame timer's intervals with <see cref="SetPassLabel"/>'s label (BDV_GPU_PASSES=1).</summary>
    public static readonly bool PassLabels = Environment.GetEnvironmentVariable("BDV_GPU_PASSES") == "1";
    private static readonly List<string> _labelNames = new() { "(unlabelled)" };
    private static readonly Dictionary<string, int> _labelIds = new(StringComparer.Ordinal) { ["(unlabelled)"] = 0 };
    private int _passLabel;
    private int[] _gapLabel = Array.Empty<int>();
    private int GapLabel(int lab)
    {
        if (lab >= _gapLabel.Length)
            Array.Resize(ref _gapLabel, Math.Max(lab + 1, _gapLabel.Length * 2));
        if (_gapLabel[lab] == 0)
        {
            string name = "(gap before " + _labelNames[lab] + ")";
            if (!_labelIds.TryGetValue(name, out int id))
            {
                id = _labelNames.Count;
                _labelNames.Add(name);
                _labelIds[name] = id;
            }
            _gapLabel[lab] = id;
        }
        return _gapLabel[lab];
    }
    private int _passDump = int.TryParse(Environment.GetEnvironmentVariable("BDV_GPU_PASSES_DUMP"), out var pd) ? pd : 0;
    /// <summary>[malleus-perf2] Passes begun from now on are labelled <paramref name="label"/> (until the next call).</summary>
    public void SetPassLabel(string label)
    {
        if (!PassLabels)
            return;
        if (!_labelIds.TryGetValue(label, out int id))
        {
            id = _labelNames.Count;
            _labelNames.Add(label);
            _labelIds[label] = id;
        }
        _passLabel = id;
        if (WebGpu.MetalTimeline.Enabled)
            WebGpu.MetalTimeline.PassLabel = label;   // [wyrdmark-gpuprof]
    }
    /// <summary>[wyrdmark-gpuprof] The current pass label's id (save / restore around a pass labelled on its own).</summary>
    internal int PassLabelId
    {
        get => _passLabel; set
        {
            _passLabel = value;
            if (WebGpu.MetalTimeline.Enabled && value < _labelNames.Count)
                WebGpu.MetalTimeline.PassLabel = _labelNames[value];
        }
    }
    /// <summary>[malleus-perf2] Labels known so far (index = id).</summary>
    public static IReadOnlyList<string> PassLabelNames => _labelNames;
    /// <summary>[malleus-perf2] The latest resolved frame's GPU ms per label id, end to end: intervals ordered by their end,
    /// each charged from the later of its begin and the previous end (overlap between consecutive passes is charged once;
    /// the charges sum to the frame's busy time).</summary>
    public double[] FramePassMs { get; private set; } = new double[64];
    private void AttributePasses(TimerQuery f)
    {
        var ms = FramePassMs;
        if (ms.Length < _labelNames.Count)
            FramePassMs = ms = new double[Math.Max(_labelNames.Count, ms.Length * 2)];
        Array.Clear(ms);
        int n = f.IvCount;
        // order by end (insertion sort; the union pass above left them sorted by begin)
        for (int i = 1; i < n; i++)
        {
            ulong b = f.Iv[i * 2], e = f.Iv[i * 2 + 1];
            int lab = f.IvLab[i];
            int j = i - 1;
            while (j >= 0 && f.Iv[j * 2 + 1] > e)
            {
                f.Iv[(j + 1) * 2] = f.Iv[j * 2];
                f.Iv[(j + 1) * 2 + 1] = f.Iv[j * 2 + 1];
                f.IvLab[j + 1] = f.IvLab[j];
                j--;
            }
            f.Iv[(j + 1) * 2] = b;
            f.Iv[(j + 1) * 2 + 1] = e;
            f.IvLab[j + 1] = lab;
        }
        ulong prevEnd = 0;
        double per = Device.TimestampPeriodNs / 1e6;
        if (_passDump > 0 && --_passDump == 0)   // [malleus-perf2] BDV_GPU_PASSES_DUMP=N: the N-th resolved frame's raw intervals
        {
            ulong t0 = n > 0 ? f.Iv[0] : 0;
            for (int i = 0; i < n; i++)
                Console.WriteLine($"[gpupasses] {(f.Iv[i * 2] - t0) * per,8:F3} → {(f.Iv[i * 2 + 1] - t0) * per,8:F3} ms  ({(f.Iv[i * 2 + 1] - f.Iv[i * 2]) * per,6:F3})  {_labelNames[f.IvLab[i]]}");
        }
        for (int i = 0; i < n; i++)
        {
            ulong b = f.Iv[i * 2], e = f.Iv[i * 2 + 1];
            if (e <= b)
                continue;
            // the GPU idle or busy with passes that wrote no timestamps (Metal writes none for depth-only passes: the shadow
            // maps) between the previous end and this pass's begin: charged to "(gap before <label>)"
            if (prevEnd != 0 && b > prevEnd)
            {
                int g = GapLabel(f.IvLab[i]);
                if (ms.Length <= g)
                {
                    Array.Resize(ref ms, Math.Max(g + 1, ms.Length * 2));
                    FramePassMs = ms;
                }
                ms[g] += (b - prevEnd) * per;
            }
            ulong from = Math.Max(b, prevEnd);
            if (e > from)
                ms[f.IvLab[i]] += (e - from) * per;
            if (e > prevEnd)
                prevEnd = e;
        }
    }

    /// <summary>EnsurePass hook. GL_TIME_ELAPSED queries: begin / end timestamps on every pass while one is active. The frame
    /// timer (<see cref="FrameTiming"/>): [malleus-perf] every pass gets a begin and an end timestamp, and the frame's GPU time
    /// is the union of those intervals (the span, last end − first begin, is kept as <see cref="GpuFrameSpanMs"/>). Metal
    /// samples a pass's end counter when its fragment stage ends, so a marker pass with no draws writes nothing usable: such
    /// intervals are skipped.</summary>
    private void TimestampPass(RenderPassDesc rpd)
    {
        if (FrameTiming && _frameTimer == null && Device.Caps.TimestampQuery)
        {
            _frameTimer = _frameTimerPool.Count > 0 ? _frameTimerPool.Pop() : new TimerQuery();
            _frameTimer.Reset();
            _frameTimer.Active = true;
            _frameTimer.Frame = true;
        }
        bool users = _activeTimers.Count > 0;
        if (!users && _frameTimer == null)
            return;
        if (!EnsureTimestampSet())
            return;
        bool wantBegin = users || _frameTimer != null;   // [malleus-perf] begin + end on every pass: the frame time is their union
        int need = wantBegin ? 2 : 1;
        if (_tsUsed + need > TimestampSlots)
        {
            foreach (var q in _activeTimers)
                q.Partial = true;
            if (_frameTimer != null)
                _frameTimer.Partial = true;
            return;
        }
        int b = wantBegin ? _tsUsed : -1, e = _tsUsed + need - 1;
        _tsUsed += need;
        rpd.Timestamps = _tsSet;
        rpd.TimestampBegin = b;
        rpd.TimestampEnd = e;
        if (_frameTimer != null)
            AddSlot(_frameTimer, b, e);   // [malleus-perf] (was: the begin of the first pass only)
        foreach (var q in _activeTimers)
            AddSlot(q, b, e);
        if (_tsUsed > TimestampSlots * 3 / 4)
            _tsResolveNow = true;   // running full: resolve at the next submit
    }

    /// <summary>Submit hook (before Finish): when a resolve is due, resolve every slot used since the last one and copy them
    /// into a free readback, in this encoder.</summary>
    private void ResolveTimestamps(GpuCommandEncoder enc)
    {
        _tsResolveTarget = null;
        if (!_tsResolveNow || _tsUsed == 0 || _tsSet == null)
            return;
        GpuReadback? rb = null;
        foreach (var r in _tsReadbacks)
        if (r is { Busy: false } && !IsQueuedRead(r))
        {
            rb = r;
            break;
        }
        // [wyrdmark-gpuprof] every readback in flight: one more (up to 16) instead of resolving at a later submit. A later
        // submit is the middle of the next frame — on Metal a resolve right behind a compute pass copies the counters before
        // the compute encoder wrote them (the froxel fog's stamps were the previous frame's: "compute timestamps land in the
        // wrong place"), and the encoders in between went out synchronously (TimestampsBlockAsync)
        if (rb == null && _tsReadbacks.Length < 16)
        {
            Array.Resize(ref _tsReadbacks, _tsReadbacks.Length + 1);
            rb = _tsReadbacks[^1] = Device.CreateReadback(TimestampSlots * 8, "gl-timers-readback");
        }
        if (rb == null)
            return;   // every readback in flight: resolve at a later submit
        enc.ResolveQuerySet(_tsSet, 0, _tsUsed, _tsResolve!, 0);
        enc.CopyBufferToBuffer(_tsResolve!, 0, rb.Staging, 0, (ulong)_tsUsed * 8);
        _tsResolveTarget = rb;
    }

    private bool IsQueuedRead(GpuReadback r)
    {
        foreach (var (rr, _) in _tsReads)
        if (ReferenceEquals(rr, r))
            return true;
        return false;
    }

    /// <summary>Submit hook (after the submit): start mapping the resolved slots (non-blocking).</summary>
    private void ReadTimestamps()
    {
        var rb = _tsResolveTarget;
        if (rb == null)
            return;
        _tsResolveTarget = null;
        rb.BeginMap((ulong)_tsUsed * 8);
        _tsReads.Add((rb, _tsPasses));
        _tsPasses = _tsListPool.Count > 0 ? _tsListPool.Pop() : new();
        _tsUsed = 0;
        _tsResolveNow = false;
        PollTimestamps();
    }

    /// <summary>Encoders with a resolve due go out synchronously (the readback is mapped right after their submit).</summary>
    private bool TimestampsBlockAsync => _tsResolveNow && _tsUsed > 0;

    private void PollTimestamps()
    {
        for (int i = 0; i < _tsReads.Count; i++)
        {
            var (read, passes) = _tsReads[i];
            if (!read.Poll())
                continue;
            var data = read.Data;
            foreach (var (q, b, e, lab, fr) in passes)   // [malleus-perf2]
            {
                q.Outstanding--;
                if (data.Length == 0)
                    continue;
                ulong tb = b >= 0 && (b + 1) * 8 <= data.Length ? BitConverter.ToUInt64(data.Slice(b * 8, 8)) : 0;
                ulong te = e >= 0 && (e + 1) * 8 <= data.Length ? BitConverter.ToUInt64(data.Slice(e * 8, 8)) : 0;
                if (tb != 0 && tb < q.Begin)
                    q.Begin = tb;
                if (te > q.End)
                    q.End = te;
                if (tb != 0 && te > tb)
                {
                    q.Busy += te - tb;
                    if (q.Frame)
                        q.AddInterval(tb, te, lab);
                }   // [malleus-perf] [malleus-perf2] + label
                if (q.Frame && TimelineRecording && te != 0 && TimelineStamps.Count < TimelineStamps.Capacity)   // [wyrdmark-gpuprof] every slot once, one timeline
                    TimelineStamps.Add(new TimelineStamp { Frame = fr, Label = lab, B = tb * Device.TimestampPeriodNs / 1e6, E = te * Device.TimestampPeriodNs / 1e6 });
            }
            passes.Clear();
            _tsListPool.Push(passes);
            _tsReads.RemoveAt(i--);
        }
        while (_frameTimers.Count > 0 && _frameTimers.Peek().Available(Serial))
        {
            var f = _frameTimers.Dequeue();
            if (f.Begin != ulong.MaxValue && !f.Partial)
            {
                // [malleus-perf] busy = the union of the passes' intervals; span = first begin to last end (gaps included)
                GpuFrameSpanMs = f.ResultNs(Device.TimestampPeriodNs) / 1e6;
                GpuFrameMs = f.UnionTicks() * Device.TimestampPeriodNs / 1e6;
                GpuFramePasses = f.IvCount;
                if (PassLabels)
                    AttributePasses(f);   // [malleus-perf2]
                GpuFrameSamples++;
            }
            _frameTimerPool.Push(f);
        }
    }

    /// <summary>End of a frame (call after the frame's last submit, e.g. right before presenting): closes the frame timer of
    /// <see cref="FrameTiming"/> and picks up finished timestamp readbacks (<see cref="GpuFrameMs"/>). Also done by
    /// <see cref="EndFrame"/>.</summary>
    public void MarkFrameEnd()
    {
        TextureStageFrameEnd();   // [wyrdmark-assets]
        AutoResolveFrameEnd();    // [wyrdmark-gpuprof]
        if (_frameTimer != null)
        {
            _frameTimer.Active = false;
            _frameTimer.Ended = true;
            _frameTimer.EndSerial = Serial;
            _tsResolveNow = true;
            Flush();   // resolve the frame's slots now (read back without blocking)
            _frameTimers.Enqueue(_frameTimer);
            _frameTimer = null;
            // results that never arrived: [wyrdmark-gpuprof] pooled only once no slot of it is still being read back (a reused
            // timer collected a late frame's stamps into a new frame: spans longer than the frame interval)
            if (_frameTimers.Count > 8)
            {
                var old = _frameTimers.Dequeue();
                if (old.Outstanding == 0)
                    _frameTimerPool.Push(old);
            }
        }
        else if (_tsUsed > 0 && _activeTimers.Count == 0)
        {
            _tsResolveNow = true;
        }   // user queries: resolve at the next submit
        PollTimestamps();
    }

    private void DisposeWave3()
    {
        _tsSet?.Dispose();
        _tsResolve?.Dispose();
        _resolveTemp?.Dispose();
        foreach (var r in _tsReadbacks)
            r?.Dispose();
    }
}
