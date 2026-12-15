using System.Globalization;
using System.Runtime.CompilerServices;

namespace BdvEngine.Dom.Paint;

/// <summary>
/// SMIL animation of SVG content (SVG Animations 2 / SMIL 3 timing) on the DOM clock: <c>&lt;animateMotion&gt;</c> (path /
/// <c>&lt;mpath href&gt;</c> / values / from–to, dur, begin, repeatCount / repeatDur, fill, calcMode, keyPoints + keyTimes,
/// rotate auto / auto-reverse / angle) as the supplemental transform of its parent element. Each inline &lt;svg&gt; is a
/// time container whose time starts when it is first rendered (Chrome: when it is inserted into a loaded document);
/// <c>pauseAnimations</c> / <c>setCurrentTime</c> control it. Animated documents are re-rasterised each frame while their
/// time advances.
/// </summary>
internal static class SvgSmil
{
    /// <summary>The time (seconds) of the document being rendered.</summary>
    [ThreadStatic] internal static double Time;

    private static readonly ConditionalWeakTable<SVGSVGElement, object> _live = new();
    private static readonly List<WeakReference<SVGSVGElement>> _list = new();

    internal static bool Has(SvgNode root)
    {
        if (root.Tag is "animateMotion")
            return true;
        foreach (var k in root.Kids)
        if (Has(k))
            return true;
        return false;
    }

    /// <summary>An animated inline &lt;svg&gt; was painted: repaint it while its time runs.</summary>
    internal static void Register(SVGSVGElement svg)
    {
        lock (_list)
        {
            if (_live.TryGetValue(svg, out _))
                return;
            _live.Add(svg, new object());
            _list.Add(new WeakReference<SVGSVGElement>(svg));
        }
    }

    /// <summary>Each DOM frame: animated documents whose time advanced are repainted.</summary>
    internal static void Tick()
    {
        lock (_list)
        {
            for (int i = _list.Count - 1; i >= 0; i--)
            {
                if (!_list[i].TryGetTarget(out var svg) || !svg._connected)
                {
                    if (svg != null)
                        _live.Remove(svg);
                    _list.RemoveAt(i);
                    continue;
                }
                if (svg.animationsPaused() && svg._smilShown == svg.SmilTime)
                    continue;
                DOM.OnReplacedContentChanged(svg, false);
            }
        }
    }

    /// <summary>Pause every inline SVG time container of the document at <paramref name="seconds"/> (captures: the
    /// comparison protocol pins indefinite animations at t = 0, like infinite CSS animations).</summary>
    internal static void PinAll(Document doc, double seconds)
    {
        foreach (var n in DOM.Walk(doc))
            if (n is SVGSVGElement svg)
            {
                svg.pauseAnimations();
                svg.setCurrentTime(seconds);
            }
    }

    /// <summary>The animateMotion transform of <paramref name="n"/> at <see cref="Time"/> (null: no motion in effect).</summary>
    internal static Css.Affine2? Motion(SvgNode n)
    {
        Css.Affine2? result = null;
        foreach (var k in n.Kids)
        {
            if (k.Tag != "animateMotion")
                continue;
            if (Evaluate(k) is { } m)
                result = m;   // the last active animation wins (no additive="sum")
        }
        return result;
    }

    private static Css.Affine2? Evaluate(SvgNode am)
    {
        double dur = ClockValue(am.Get("dur"));
        if (!(dur > 0))
            return null;
        double begin = Begin(am.Get("begin"));
        double t = Time - begin;
        if (t < 0)
            return null;
        string rc = (am.Get("repeatCount") ?? "").Trim();
        double repeatCount = rc == "indefinite" ? double.PositiveInfinity : double.TryParse(rc, NumberStyles.Float, CultureInfo.InvariantCulture, out var r) && r > 0 ? r : double.NaN;
        string rd = (am.Get("repeatDur") ?? "").Trim();
        double repeatDur = rd == "indefinite" ? double.PositiveInfinity : ClockValue(rd);
        double active = double.IsNaN(repeatCount) && double.IsNaN(repeatDur) ? dur
            : Math.Min(double.IsNaN(repeatCount) ? double.PositiveInfinity : repeatCount * dur, double.IsNaN(repeatDur) ? double.PositiveInfinity : repeatDur);
        double p;
        if (t >= active)
        {
            if ((am.Get("fill") ?? "remove").Trim() != "freeze")
                return null;
            double rem = active % dur;
            p = rem == 0 ? 1 : rem / dur;
        }
        else
            p = t % dur / dur;

        // the motion path
        CanvasPath? path = null;
        foreach (var k in am.Kids)
            if (k.Tag == "mpath" && SvgRaster.Ref(k.Get("href") ?? k.Get("xlink:href")) is { } target)
            {
                path = target.Tag == "path" ? new CanvasPath(target.Get("d") ?? "") : null;
                break;
            }
        if (path == null && am.Get("path") is { } pd)
            path = new CanvasPath(pd);
        if (path == null)
        {
            var pts = new List<(float x, float y)>();
            if (am.Get("values") is { } vals)
                foreach (var v in vals.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (Pair(v) is { } pp)
                    pts.Add(pp);
            if (pts.Count == 0)
            {
                var from = Pair(am.Get("from"));
                var to = Pair(am.Get("to"));
                var by = Pair(am.Get("by"));
                if (from is { } f && to is { } tt)
                {
                    pts.Add(f);
                    pts.Add(tt);
                }
                else if (from is { } f2 && by is { } b)
                {
                    pts.Add(f2);
                    pts.Add((f2.x + b.x, f2.y + b.y));
                }
                else if (to is { } t2)
                {
                    pts.Add((0, 0));
                    pts.Add(t2);
                }
                else if (by is { } b2)
                {
                    pts.Add((0, 0));
                    pts.Add(b2);
                }
            }
            if (pts.Count == 0)
                return null;
            path = new CanvasPath();
            path.moveTo(pts[0].x, pts[0].y);
            for (int i = 1; i < pts.Count; i++)
                path.lineTo(pts[i].x, pts[i].y);
        }
        var sampler = new PathSampler(path.Data);
        if (sampler.IsEmpty)
            return null;

        // keyPoints / keyTimes (fractions of the path length at fractions of the duration)
        double frac = p;
        string calc = (am.Get("calcMode") ?? "paced").Trim();
        var kp = am.Get("keyPoints") is { } kps ? Floats(kps) : null;
        var kt = am.Get("keyTimes") is { } kts ? Floats(kts) : null;
        if (kp != null && kt != null && kp.Count == kt.Count && kp.Count >= 1 && calc != "paced")
        {
            int i = 0;
            while (i + 1 < kt.Count && p >= kt[i + 1])
                i++;
            if (calc == "discrete" || i + 1 >= kt.Count)
                frac = kp[i];
            else
            {
                double span = kt[i + 1] - kt[i];
                frac = span > 0 ? kp[i] + (p - kt[i]) / span * (kp[i + 1] - kp[i]) : kp[i + 1];
            }
        }
        sampler.At(Math.Clamp(frac, 0, 1) * sampler.Length, out var pt, out double ang);
        string rot = (am.Get("rotate") ?? "0").Trim();
        double angle = rot == "auto" ? ang : rot == "auto-reverse" ? ang + Math.PI : (double.TryParse(rot, NumberStyles.Float, CultureInfo.InvariantCulture, out var deg) ? deg * Math.PI / 180 : 0);
        float co = (float)Math.Cos(angle), si = (float)Math.Sin(angle);
        return new Css.Affine2(co, si, -si, co, pt.X, pt.Y);
    }

    private static (float x, float y)? Pair(string? s)
    {
        if (s == null)
            return null;
        var parts = s.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 1)
            return null;
        float x = SvgRaster.Num(parts[0], float.NaN), y = parts.Length > 1 ? SvgRaster.Num(parts[1], float.NaN) : 0;
        return float.IsNaN(x) || float.IsNaN(y) ? null : (x, y);
    }

    private static List<double> Floats(string s)
    {
        var r = new List<double>();
        foreach (var part in s.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                r.Add(v);
        return r;
    }

    private static double Begin(string? s)
    {
        if (string.IsNullOrWhiteSpace(s))
            return 0;
        // the first offset value of a begin list; event / syncbase values are not supported (treated as 0)
        foreach (var part in s.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            double v = ClockValue(part);
            if (!double.IsNaN(v))
                return v;
        }
        return 0;
    }

    /// <summary>A SMIL clock value in seconds: "5.5s", "300ms", "2min", "1h", "00:01.5", "01:00:02", "4" (NaN if invalid).</summary>
    internal static double ClockValue(string? s)
    {
        if (string.IsNullOrWhiteSpace(s))
            return double.NaN;
        s = s.Trim();
        static double D(string v) => double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : double.NaN;
        if (s.Contains(':'))
        {
            var p = s.Split(':');
            return p.Length == 2 ? D(p[0]) * 60 + D(p[1]) : p.Length == 3 ? D(p[0]) * 3600 + D(p[1]) * 60 + D(p[2]) : double.NaN;
        }
        if (s.EndsWith("ms"))
            return D(s[..^2]) / 1000;
        if (s.EndsWith("min"))
            return D(s[..^3]) * 60;
        if (s.EndsWith('h'))
            return D(s[..^1]) * 3600;
        if (s.EndsWith('s'))
            return D(s[..^1]);
        return D(s);
    }
}
