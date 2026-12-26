namespace BdvEngine;

/// <summary>A delay or repeat started by <see cref="SceneTimers"/>; keep it to cancel it.</summary>
public sealed class SceneTimer
{
    internal float Remaining;
    internal float Interval;
    internal int CallsLeft;
    internal Action? Callback;
    internal Action<float>? FrameCallback;

    /// <summary>Still waiting to fire (false once it fired for the last time or was cancelled).</summary>
    public bool IsActive { get; internal set; } = true;

    /// <summary>Stop it; it never fires again.</summary>
    public void Cancel() => IsActive = false;
}

/// <summary>
/// A scene's <c>Timers</c>: delays and repeats on the scene's clock. They advance only while the scene is active (a
/// paused or asleep scene's timers wait) and end when it stops.
/// <code>
/// Timers.After(2f, SpawnWave);
/// var ember = Timers.Every(1.5f, SpawnRoadEmber);
/// Timers.Every(0.1f, Flicker, count: 5);
/// Timers.EveryFrame(dt => glow += dt);
/// ember.Cancel();
/// </code>
/// A repeat whose interval passes more than once in a frame fires once per interval.
/// </summary>
public sealed class SceneTimers
{
    private const int Forever = -1;
    private readonly List<SceneTimer> _timers = new();
    private readonly List<SceneTimer> _startedWhileAdvancing = new();
    private bool _advancing;

    /// <summary>How many timers are waiting.</summary>
    public int Count => _timers.Count + _startedWhileAdvancing.Count;

    /// <summary>The waiting timers, in the order they were started (what the editor lists).</summary>
    internal IEnumerable<SceneTimer> Waiting => _timers.Concat(_startedWhileAdvancing).Where(timer => timer.IsActive);

    /// <summary>Call <paramref name="callback"/> once, <paramref name="seconds"/> from now.</summary>
    public SceneTimer After(float seconds, Action callback)
        => Add(new SceneTimer { Remaining = seconds, Interval = seconds, CallsLeft = 1, Callback = callback });

    /// <summary>Call <paramref name="callback"/> every <paramref name="seconds"/>, forever or <paramref name="count"/>
    /// times.</summary>
    public SceneTimer Every(float seconds, Action callback, int? count = null)
    {
        float interval = MathF.Max(0.0001f, seconds);
        var timer = new SceneTimer
        {
            Remaining = interval,
            Interval = interval,
            CallsLeft = count ?? Forever,
            Callback = callback,
        };
        return Add(timer);
    }

    /// <summary>Call <paramref name="callback"/> with the frame's dt on every frame the scene is active, before its
    /// <see cref="GameScene.Update"/>.</summary>
    public SceneTimer EveryFrame(Action<float> callback)
        => Add(new SceneTimer { CallsLeft = Forever, FrameCallback = callback });

    /// <summary>Cancel every timer of the scene.</summary>
    public void CancelAll()
    {
        foreach (var timer in _timers)
            timer.IsActive = false;
        foreach (var timer in _startedWhileAdvancing)
            timer.IsActive = false;
        _timers.Clear();
        _startedWhileAdvancing.Clear();
    }

    /// <summary>Advance by <paramref name="dt"/> seconds, firing what is due (the scene manager calls this each
    /// frame).</summary>
    internal void Advance(float dt)
    {
        _advancing = true;
        try
        {
            for (int i = 0; i < _timers.Count; i++)
                AdvanceOne(_timers[i], dt);
        }
        finally
        {
            _advancing = false;
        }
        _timers.RemoveAll(timer => !timer.IsActive);
        if (_startedWhileAdvancing.Count > 0)
        {
            _timers.AddRange(_startedWhileAdvancing);
            _startedWhileAdvancing.Clear();
        }
    }

    private static void AdvanceOne(SceneTimer timer, float dt)
    {
        if (!timer.IsActive)
            return;
        if (timer.FrameCallback != null)
        {
            timer.FrameCallback(dt);
            return;
        }
        timer.Remaining -= dt;
        while (timer.IsActive && timer.Remaining <= 0)
        {
            if (timer.CallsLeft > 0)
                timer.CallsLeft--;
            bool lastCall = timer.CallsLeft == 0;
            if (lastCall)
                timer.IsActive = false;
            timer.Remaining += timer.Interval;
            timer.Callback?.Invoke();
        }
    }

    private SceneTimer Add(SceneTimer timer)
    {
        if (_advancing)
            _startedWhileAdvancing.Add(timer);
        else
            _timers.Add(timer);
        return timer;
    }
}
