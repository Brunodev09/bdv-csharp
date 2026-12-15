using System.Diagnostics;
using System.Text;

namespace BdvEngine;

/// <summary>
/// <c>BDV_FRAMELOG=file.tsv</c>: one line per engine frame with CPU timestamps (ms since start) of the frame's phases —
/// update start / end, render start, swap-chain image acquire begin / end, present, frame end — plus a tag the running
/// app sets (<see cref="Tag"/>: the web host writes the rAF timestamp, the rAF callbacks run and the DOM canvases'
/// content versions). For presentation analysis: duplicates (an unchanged canvas presented again), skips, acquire
/// stalls (the presentation queue full), present intervals. Written at exit.
/// </summary>
public static class FrameLog
{
    public static readonly bool On = Environment.GetEnvironmentVariable("BDV_FRAMELOG") is { Length: > 0 };
    static readonly string? _path = Environment.GetEnvironmentVariable("BDV_FRAMELOG");
    static readonly long _t0 = Stopwatch.GetTimestamp();
    static readonly List<double[]> _rows = new();
    static readonly List<string> _tags = new();
    static double[] _cur = New();
    static string _tag = "";
    static bool _hooked;

    public enum P
    {
        UpdStart, UpdEnd, RenStart, AcqStart, AcqEnd, Present, End, InputEvent, Count
    }
    static double[] New()
    {
        var a = new double[(int)P.Count];
        Array.Fill(a, double.NaN);
        return a;
    }

    public static double Now => Stopwatch.GetElapsedTime(_t0).TotalMilliseconds;

    /// <summary>Record phase <paramref name="p"/> of the current frame (UpdStart begins a new frame).</summary>
    public static void Mark(P p)
    {
        if (!On)
            return;
        if (!_hooked)
        {
            _hooked = true;
            BdvEngine.Dev.LiveHosting.AtExit(Write);
        }   // [malleus-glue] not ProcessExit (a hosted run would stay loaded, #51)
        if (p == P.UpdStart && !double.IsNaN(_cur[(int)P.UpdStart]))
        {
            _rows.Add(_cur);
            _tags.Add(_tag);
            _cur = New();
            _tag = "";
        }
        if (p == P.InputEvent && !double.IsNaN(_cur[(int)p]))
            return;   // the first OS input event seen in this frame
        _cur[(int)p] = Now;
    }

    /// <summary>App data for the current frame (free text, tab-separated fields).</summary>
    public static string Tag
    {
        get => _tag; set
        {
            if (On)
                _tag = value;
        }
    }

    static void Write()
    {
        if (_path == null)
            return;
        _rows.Add(_cur);
        _tags.Add(_tag);
        var sb = new StringBuilder("frame\tupd0\tupd1\tren0\tacq0\tacq1\tpresent\tend\tinput\ttag\n");
        for (int i = 0; i < _rows.Count; i++)
        {
            sb.Append(i);
            foreach (var v in _rows[i])
                sb.Append('\t').Append(double.IsNaN(v) ? "" : v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
            sb.Append('\t').Append(_tags[i]).Append('\n');
        }
        try
        {
            File.WriteAllText(_path, sb.ToString());
            Console.Error.WriteLine($"[framelog] {_rows.Count} frames → {_path}");
        }
        catch { }
    }
}
