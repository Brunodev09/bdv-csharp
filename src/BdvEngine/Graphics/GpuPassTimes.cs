using Silk.NET.OpenGL;

namespace BdvEngine.Graphics;

/// <summary>
/// <c>BDV_GPUTIME=1</c>: GPU time per labelled render (GL_TIME_ELAPSED queries on GL, render-pass timestamps on WebGPU —
/// both through <see cref="Gfx.Ctx"/>), averaged per frame and printed every <c>BDV_GPUTIME_FRAMES</c> (default 120)
/// frames: three's renders into targets (shadow maps, the scene, composer passes), the engine's frame (the screen render).
/// Queries don't nest: a render inside a timed one counts toward the outer one. Diagnostics only — a timed render ends the
/// open WebGPU pass, and the results arrive a few frames late.
/// </summary>
public static class GpuPassTimes
{
    public static readonly bool On = Environment.GetEnvironmentVariable("BDV_GPUTIME") is "1" or "2" or "3";
    /// <summary><c>BDV_GPUTIME=2</c> (GL): every draw call timed instead, labelled by its program (RenderStats.Program) —
    /// what each material costs on the GPU (timing every draw serialises the GPU: compare the shares, not the sum).</summary>
    public static readonly bool PerDraw = Environment.GetEnvironmentVariable("BDV_GPUTIME") == "2";
    /// <summary>[malleus-perf2] <c>BDV_GPUTIME=3</c> (WebGPU): the world renderer's lanes timed one after the other — each
    /// shadow cascade / point / spot pass, reflections, sky, the opaque lanes (GPU scene, batches, singles, instanced
    /// components by owner, skinned), primitives, the opaque capture, transparent, particles, billboards. Each lane ends the
    /// open render pass (its colour and depth are stored and loaded again, and a tile GPU's hidden-surface removal no longer
    /// spans lanes): compare the shares, and the frame total against an untimed run.</summary>
    public static readonly bool Lanes = Environment.GetEnvironmentVariable("BDV_GPUTIME") == "3";
    private static string _laneLabel = "";
    /// <summary>[malleus-perf2] Lane mode: close the open lane (if any) and time the next one as <paramref name="label"/>.</summary>
    public static void Lane(string label)
    {
        if (!Lanes)
            return;
        if (_active)
            End(_laneLabel);
        _laneLabel = label;
        BeginCore();
    }
    /// <summary>[malleus-perf2] Lane mode: close the open lane.</summary>
    public static void LaneEnd()
    {
        if (Lanes && _active)
            End(_laneLabel);
    }
    private static readonly int Every = int.TryParse(Environment.GetEnvironmentVariable("BDV_GPUTIME_FRAMES"), out var n) && n > 0 ? n : 120;
    private static bool _active;
    private static uint _cur;
    private static readonly Queue<(uint q, string label)> _pending = new();
    private static readonly Stack<uint> _pool = new();
    private static readonly Dictionary<string, (double ms, int count)> _acc = new();
    private static int _frames;

    /// <summary>Start timing (false when off or a timed render is already open).</summary>
    public static bool Begin()
    {
        if (!On || PerDraw || Lanes || _active)
            return false;   // [malleus-perf2]
        return BeginCore();
    }
    public static bool DrawBegin() => PerDraw && !_active && BeginCore();
    public static void DrawEnd() => End(RenderStats.Program ?? "?");
    private static bool BeginCore()
    {
        var gl = Gfx.Ctx;
        _cur = _pool.Count > 0 ? _pool.Pop() : gl.GenQuery();
        gl.BeginQuery(QueryTarget.TimeElapsed, _cur);
        _active = true;
        return true;
    }

    public static void End(string label)
    {
        if (!_active)
            return;
        Gfx.Ctx.EndQuery(QueryTarget.TimeElapsed);
        _active = false;
        _pending.Enqueue((_cur, label));
    }

    /// <summary>Once per frame: collect finished results; print the averages every <see cref="Every"/> frames.</summary>
    public static void FrameEnd()
    {
        if (!On)
            return;
        var gl = Gfx.Ctx;
        while (_pending.Count > 0)
        {
            var (q, label) = _pending.Peek();
            gl.GetQueryObject(q, QueryObjectParameterName.ResultAvailable, out int avail);
            if (avail == 0)
                break;
            ulong ns;
            // [webgpu] the passes' own durations (a first-begin-to-last-end span includes the gaps between submissions)
            if (Gfx.Rhi is { } rhi)
                ns = rhi.GetQueryBusyNs(q);
            else
                gl.GetQueryObject(q, QueryObjectParameterName.Result, out ns);
            _pending.Dequeue();
            _pool.Push(q);
            var (ms, c) = _acc.GetValueOrDefault(label);
            _acc[label] = (ms + ns / 1e6, c + 1);
        }
        if (++_frames % Every != 0)
            return;
        double total = 0;
        foreach (var v in _acc.Values)
            total += v.ms;
        Console.WriteLine($"[gputime] {Every} frames: {total / Every:F2} ms/frame timed");
        foreach (var (label, (ms, c)) in _acc.OrderByDescending(kv => kv.Value.ms))
            Console.WriteLine($"[gputime]   {ms / Every,7:F2} ms/frame  {c / (double)Every,5:F1}×  {ms / Math.Max(1, c),6:F2} ms each  {label}");
        _acc.Clear();
    }
}
