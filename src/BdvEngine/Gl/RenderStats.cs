using System.Globalization;
using System.Text;

namespace BdvEngine;

/// <summary>
/// Per-frame draw and GL-state counters, broken down by pass (what the renderer is drawing into: a three.js render target,
/// the window, the DOM…), lane (shadow / opaque / transparent / instanced …) and program. Off by default (zero cost but a
/// bool test per counted call); <c>BDV_DRAWSTATS=1</c> or <c>--draw-stats</c> turns it on, and <c>--bench</c> then prints one
/// <c>[drawstats] {json}</c> line: the totals averaged over the measured frames and the full breakdown of one frame.
/// Renderers label their work with <see cref="Pass"/> / <see cref="Lane"/>; <see cref="Shader.Use"/> names the program.
/// </summary>
public static class RenderStats
{
    public static bool Enabled = Environment.GetEnvironmentVariable("BDV_DRAWSTATS") == "1" || Environment.GetCommandLineArgs().Contains("--draw-stats");

    /// <summary>[batching] Automatic batches (re)built so far, all renderers (always counted).</summary>
    public static long AutoBatchBuilds => MeshRenderer.BatchBuilds;
    /// <summary>[batching] Sub-draws issued inside multi-draw calls so far (one multi-draw counts as one draw call in
    /// <see cref="GLStats.DrawCalls"/>; this counts the ranges it drew; always counted).</summary>
    public static long SubDraws;

    /// <summary>What is being drawn into (set by renderers; restored when they finish).</summary>
    public static string Pass = "frame";
    /// <summary>The part of the pass (shadow, opaque, transparent, instanced, …).</summary>
    public static string Lane = "";
    /// <summary>The program bound last (its <see cref="Shader.Name"/>).</summary>
    public static string Program = "";

    public sealed class Counters
    {
        public int Draws, InstancedDraws, Instances, Programs, ProgramsSkipped, Vaos, Textures, Uniforms, Fbos, Uploads;
        public long UploadBytes;
        public void Add(Counters o)
        {
            Draws += o.Draws;
            InstancedDraws += o.InstancedDraws;
            Instances += o.Instances;
            Programs += o.Programs;
            ProgramsSkipped += o.ProgramsSkipped;
            Vaos += o.Vaos;
            Textures += o.Textures;
            Uniforms += o.Uniforms;
            Fbos += o.Fbos;
            Uploads += o.Uploads;
            UploadBytes += o.UploadBytes;
        }
        public void Clear()
        {
            Draws = InstancedDraws = Instances = Programs = ProgramsSkipped = Vaos = Textures = Uniforms = Fbos = Uploads = 0;
            UploadBytes = 0;
        }
        internal string Json() => string.Create(CultureInfo.InvariantCulture,
            $"{{\"draws\":{Draws},\"instanced\":{InstancedDraws},\"instances\":{Instances},\"programs\":{Programs},\"programsSkipped\":{ProgramsSkipped},\"vaos\":{Vaos},\"textures\":{Textures},\"uniforms\":{Uniforms},\"fbos\":{Fbos},\"uploads\":{Uploads},\"uploadKB\":{UploadBytes / 1024.0:0.#}}}");
    }

    /// <summary>[stats] Add <paramref name="ms"/> to a per-frame bench section (reported by <c>--bench</c>; only when enabled).</summary>
    public static void Section(string name, double ms)
    {
        if (!Enabled || !Engine.Benchmarking)
            return;
        Engine.BenchSections[name] = Engine.BenchSections.TryGetValue(name, out var v) ? v + ms : ms;
    }

    /// <summary>This frame's totals.</summary>
    public static readonly Counters Frame = new();
    private static readonly Dictionary<(string pass, string lane), Counters> _byLane = new();
    private static readonly Dictionary<(string pass, string lane, string prog), int> _byProgram = new();
    private static readonly Dictionary<(string pass, string lane, string prog), long> _ticksByProgram = new();
    /// <summary>[stats] Timestamp before a GL draw call (0 when disabled).</summary>
    public static long DrawT0() => Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
    /// <summary>[stats] CPU time of the GL draw call since <paramref name="t0"/> (where the driver's deferred work lands),
    /// accumulated per pass / lane / program.</summary>
    public static void DrawT1(long t0)
    {
        if (!Enabled || t0 == 0)
            return;
        var k = (Pass, Lane, Program);
        long d = System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        _ticksByProgram[k] = _ticksByProgram.TryGetValue(k, out var v) ? v + d : d;
        _drawTicks += d;
    }
    private static long _drawTicks, _drawTicksSum;
    private static readonly List<string> _passOrder = new();
    private static readonly Counters _sum = new();
    private static int _frames;
    private static string? _snapshot;
    /// <summary>The frame index (counted from the first <see cref="EndFrame"/> with <c>capture</c>) whose breakdown is kept.</summary>
    public static int SnapshotFrame = 100;
    /// <summary>True during the frame whose breakdown is kept (renderers may add <see cref="Notes"/> then).</summary>
    public static bool SnapshotFrameActive;
    /// <summary>Free-form facts about the snapshot frame (scene census, …), reported with it.</summary>
    public static readonly Dictionary<string, string> Notes = new();

    private static Counters Cur()
    {
        var key = (Pass, Lane);
        if (!_byLane.TryGetValue(key, out var c))
        {
            _byLane[key] = c = new Counters();
            if (!_passOrder.Contains(Pass))
                _passOrder.Add(Pass);
        }
        return c;
    }

    public static void Draw(int instances = -1)
    {
        if (!Enabled)
            return;
        var c = Cur();
        c.Draws++;
        Frame.Draws++;
        if (instances >= 0)
        {
            c.InstancedDraws++;
            c.Instances += instances;
            Frame.InstancedDraws++;
            Frame.Instances += instances;
        }
        var pk = (Pass, Lane, Program);
        _byProgram[pk] = _byProgram.TryGetValue(pk, out int n) ? n + 1 : 1;
    }
    public static void UseProgram(string name, bool skipped)
    {
        Program = name;
        if (!Enabled)
            return;
        if (skipped)
        {
            Cur().ProgramsSkipped++;
            Frame.ProgramsSkipped++;
            return;
        }
        Cur().Programs++;
        Frame.Programs++;
    }
    public static void Vao()
    {
        if (!Enabled)
            return;
        Cur().Vaos++;
        Frame.Vaos++;
    }
    public static void Texture()
    {
        if (!Enabled)
            return;
        Cur().Textures++;
        Frame.Textures++;
    }
    public static void Uniform()
    {
        if (!Enabled)
            return;
        Cur().Uniforms++;
        Frame.Uniforms++;
    }
    public static void Fbo()
    {
        if (!Enabled)
            return;
        Cur().Fbos++;
        Frame.Fbos++;
    }
    public static void Upload(long bytes)
    {
        if (!Enabled)
            return;
        var c = Cur();
        c.Uploads++;
        c.UploadBytes += bytes;
        Frame.Uploads++;
        Frame.UploadBytes += bytes;
    }

    /// <summary>End of an engine frame: accumulate (when <paramref name="capture"/>), keep the snapshot frame's breakdown,
    /// reset.</summary>
    public static void EndFrame(bool capture)
    {
        if (!Enabled)
            return;
        if (capture)
        {
            _sum.Add(Frame);
            if (_frames == SnapshotFrame)
                _snapshot = Breakdown();
            _frames++;
            SnapshotFrameActive = _frames == SnapshotFrame;
        }
        if (capture)
            _drawTicksSum += _drawTicks;
        _drawTicks = 0;
        Frame.Clear();
        _byLane.Clear();
        _byProgram.Clear();
        _ticksByProgram.Clear();
        _passOrder.Clear();
        Pass = "frame";
        Lane = "";
    }

    private static string Breakdown()
    {
        var sb = new StringBuilder();
        sb.Append("{\"total\":").Append(Frame.Json()).Append(",\"passes\":[");
        bool firstPass = true;
        foreach (var pass in _passOrder)
        {
            var tot = new Counters();
            foreach (var ((p, _), c) in _byLane)
            if (p == pass)
                tot.Add(c);
            if (tot.Draws == 0 && tot.Uploads == 0 && tot.Fbos == 0)
                continue;
            if (!firstPass)
                sb.Append(',');
            firstPass = false;
            sb.Append("{\"pass\":").Append(Str(pass)).Append(",\"total\":").Append(tot.Json()).Append(",\"lanes\":[");
            bool firstLane = true;
            foreach (var ((p, lane), c) in _byLane)
            {
                if (p != pass || (c.Draws == 0 && c.Uploads == 0))
                    continue;
                if (!firstLane)
                    sb.Append(',');
                firstLane = false;
                sb.Append("{\"lane\":").Append(Str(lane)).Append(",\"c\":").Append(c.Json()).Append(",\"programs\":{");
                bool fp = true;
                foreach (var ((pp, ll, prog), n) in _byProgram.OrderByDescending(kv => kv.Value))
                {
                    if (pp != pass || ll != lane)
                        continue;
                    if (!fp)
                        sb.Append(',');
                    fp = false;
                    double us = _ticksByProgram.TryGetValue((pp, ll, prog), out var tk) ? tk * 1e6 / System.Diagnostics.Stopwatch.Frequency : 0;
                    sb.Append(Str($"{prog} ({us:0}us)")).Append(':').Append(n);
                }
                sb.Append("}}");
            }
            sb.Append("]}");
        }
        sb.Append("],\"notes\":{");
        bool fn = true;
        foreach (var (k, v) in Notes)
        {
            if (!fn)
                sb.Append(',');
            fn = false;
            sb.Append(Str(k)).Append(':').Append(Str(v));
        }
        sb.Append("}}");
        return sb.ToString();
    }

    private static string Str(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    /// <summary>The report line's JSON: per-frame means over the captured frames + the snapshot frame's breakdown.</summary>
    public static string Report()
    {
        int n = Math.Max(1, _frames);
        string Avg(int v) => (v / (double)n).ToString("0.#", CultureInfo.InvariantCulture);
        return $"{{\"frames\":{_frames},\"drawCallMs\":{(_drawTicksSum * 1000.0 / System.Diagnostics.Stopwatch.Frequency / n).ToString("0.###", CultureInfo.InvariantCulture)},\"mean\":{{\"draws\":{Avg(_sum.Draws)},\"instanced\":{Avg(_sum.InstancedDraws)},\"instances\":{Avg(_sum.Instances)},\"programs\":{Avg(_sum.Programs)},\"programsSkipped\":{Avg(_sum.ProgramsSkipped)},\"vaos\":{Avg(_sum.Vaos)},\"textures\":{Avg(_sum.Textures)},\"uniforms\":{Avg(_sum.Uniforms)},\"fbos\":{Avg(_sum.Fbos)},\"uploads\":{Avg(_sum.Uploads)},\"uploadKB\":{(_sum.UploadBytes / 1024.0 / n).ToString("0.#", CultureInfo.InvariantCulture)}}},\"frame\":{_snapshot ?? "null"}}}";
    }
}
