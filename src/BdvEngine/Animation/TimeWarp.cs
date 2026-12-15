namespace BdvEngine;

/// <summary>
/// Gameplay phase durations for a one-shot (an attack, a cast, a dodge), in seconds of real time.
/// The clip's <c>windupEnd</c> and <c>activeEnd</c> markers are pinned to them; each phase plays at
/// whatever rate makes it fit, so animation and hit timing can never drift apart.
///
/// <code>
/// clip.Mark("windupEnd", 0.42f).Mark("activeEnd", 0.55f);
/// upper.Play("Swing", timing: (windup: 0.30f, active: 0.12f, recovery: 0.40f));
/// // windupEnd lands at exactly 0.30s, activeEnd at 0.42s, the clip ends at 0.82s
/// </code>
///
/// <para>A negative <see cref="Recovery"/> keeps the recovery at the clip's authored speed.</para>
/// </summary>
public readonly record struct PhaseTiming(float Windup, float Active, float Recovery)
{
    /// <summary>Marker that ends the windup (alias: <c>activeStart</c>).</summary>
    public const string WindupEndMarker = "windupEnd";
    /// <summary>Marker that ends the active window (alias: <c>recoveryStart</c>).</summary>
    public const string ActiveEndMarker = "activeEnd";

    public static implicit operator PhaseTiming((float windup, float active, float recovery) t)
        => new(t.windup, t.active, t.recovery);

    /// <summary>Total length when <see cref="Recovery"/> is explicit.</summary>
    public float Total => Windup + Active + MathF.Max(Recovery, 0f);
}

/// <summary>
/// A monotonic piecewise-linear map from action time (real seconds since the action started) to
/// clip time. Each knot pins one clip time to one action time; between knots the clip plays at a
/// constant rate. This is what makes markers land exactly on gameplay timings.
/// </summary>
public sealed class TimeWarp
{
    private readonly float[] _action;
    private readonly float[] _clip;

    private TimeWarp(float[] action, float[] clip)
    {
        _action = action;
        _clip = clip;
    }

    /// <summary>Length in action (real) seconds.</summary>
    public float Duration => _action[^1];

    /// <summary>Length in clip seconds.</summary>
    public float ClipDuration => _clip[^1];

    public int KnotCount => _action.Length;

    /// <summary>Knots as (action seconds, clip seconds), starting at (0, 0). Both columns must be
    /// non-decreasing; a zero-length action span makes that part of the clip instantaneous.</summary>
    public static TimeWarp FromKnots(params (float action, float clip)[] knots)
    {
        var a = new List<float> { 0f };
        var c = new List<float> { 0f };
        foreach (var (ka, kc) in knots)
        {
            if (ka < a[^1] - 1e-6f || kc < c[^1] - 1e-6f)
                throw new ArgumentException(
                    $"TimeWarp: knots must be non-decreasing (got action {ka}, clip {kc} after {a[^1]}, {c[^1]}). " +
                    "Markers out of order, or a phase duration is negative.");
            if (MathF.Abs(ka - a[^1]) < 1e-9f && MathF.Abs(kc - c[^1]) < 1e-9f)
                continue;
            a.Add(MathF.Max(ka, a[^1]));
            c.Add(MathF.Max(kc, c[^1]));
        }
        if (a.Count == 1)
        {
            a.Add(0f);
            c.Add(0f);
        }
        return new TimeWarp(a.ToArray(), c.ToArray());
    }

    /// <summary>Play the whole clip in <paramref name="seconds"/>.</summary>
    public static TimeWarp Uniform(float clipDuration, float seconds)
        => FromKnots((MathF.Max(seconds, 0f), MathF.Max(clipDuration, 0f)));

    /// <summary>Pin the clip's <c>windupEnd</c> / <c>activeEnd</c> markers to <paramref name="timing"/>.</summary>
    public static TimeWarp FromPhases(AnimationClip clip, PhaseTiming timing)
    {
        if (!TryMarker(clip, PhaseTiming.WindupEndMarker, "activeStart", out float m1) ||
            !TryMarker(clip, PhaseTiming.ActiveEndMarker, "recoveryStart", out float m2))
        {
            // Degrade predictably: no markers means no phases to pin, so fit the whole clip to the
            // total and say so once, loudly enough to notice.
            Warn(clip, $"[anim] clip '{clip.Name}' has no '{PhaseTiming.WindupEndMarker}'/'{PhaseTiming.ActiveEndMarker}' " +
                       "markers; phase timing falls back to uniform scaling. Add them with clip.Mark(name, seconds).");
            float total = timing.Recovery >= 0f ? timing.Total : timing.Windup + timing.Active + clip.Duration * 0.4f;
            return Uniform(clip.Duration, total);
        }
        float w = MathF.Max(timing.Windup, 0f), a = MathF.Max(timing.Active, 0f);
        float r = timing.Recovery >= 0f ? timing.Recovery : MathF.Max(clip.Duration - m2, 0f);
        return FromKnots((w, m1), (w + a, m2), (w + a + r, clip.Duration));
    }

    /// <summary>Pin named markers to action times: <c>("windupEnd", 0.3f), ("activeEnd", 0.42f), ("end", 0.8f)</c>.
    /// <c>"end"</c> means the clip's last frame. Unlisted spans keep proportional speed.</summary>
    public static TimeWarp FromMarkers(AnimationClip clip, params (string marker, float at)[] pins)
    {
        var knots = new List<(float, float)>();
        foreach (var (name, at) in pins)
        {
            float ct;
            if (string.Equals(name, "end", StringComparison.OrdinalIgnoreCase))
                ct = clip.Duration;
            else if (!clip.TryGetMarker(name, out ct))
                throw new ArgumentException($"TimeWarp: clip '{clip.Name}' has no marker '{name}'. " +
                                            $"Has: {string.Join(", ", clip.Markers.Keys)}");
            knots.Add((at, ct));
        }
        knots.Sort((x, y) => x.Item2.CompareTo(y.Item2));
        // If the last pin isn't the clip end, finish at the speed of the last pinned span (or 1x).
        if (knots.Count == 0 || knots[^1].Item2 < clip.Duration - 1e-6f)
        {
            float la = knots.Count > 0 ? knots[^1].Item1 : 0f, lc = knots.Count > 0 ? knots[^1].Item2 : 0f;
            float rate = 1f;
            if (knots.Count > 0 && la > 1e-6f)
                rate = lc / la;
            if (rate <= 1e-6f)
                rate = 1f;
            knots.Add((la + (clip.Duration - lc) / rate, clip.Duration));
        }
        return FromKnots(knots.ToArray());
    }

    private static bool TryMarker(AnimationClip clip, string name, string alias, out float t)
        => clip.TryGetMarker(name, out t) || clip.TryGetMarker(alias, out t);

    private static readonly HashSet<string> _warned = new();
    private static void Warn(AnimationClip clip, string msg)
    {
        lock (_warned)
        if (!_warned.Add(clip.Name))
            return;
        Console.Error.WriteLine(msg);
    }

    /// <summary>Clip time at action time <paramref name="t"/> (clamped to the ends).</summary>
    public float ToClip(float t)
    {
        var a = _action;
        int n = a.Length;
        if (t <= a[0])
            return _clip[0];
        if (t >= a[n - 1])
            return _clip[n - 1];
        int i = 1;
        while (i < n - 1 && a[i] < t)
            i++;           // knot counts are tiny; linear beats binary here
        float span = a[i] - a[i - 1];
        if (span <= 1e-9f)
            return _clip[i];
        return _clip[i - 1] + (t - a[i - 1]) / span * (_clip[i] - _clip[i - 1]);
    }

    /// <summary>Action time at which the clip reaches <paramref name="clipTime"/> (the first such
    /// time when a span is instantaneous).</summary>
    public float ToAction(float clipTime)
    {
        var c = _clip;
        int n = c.Length;
        if (clipTime <= c[0])
            return _action[0];
        if (clipTime >= c[n - 1])
            return _action[n - 1];
        int i = 1;
        while (i < n - 1 && c[i] < clipTime)
            i++;
        float span = c[i] - c[i - 1];
        if (span <= 1e-9f)
            return _action[i - 1];
        return _action[i - 1] + (clipTime - c[i - 1]) / span * (_action[i] - _action[i - 1]);
    }
}
