namespace BdvEngine;

/// <summary>
/// Monotonic game clock. Engine.OnUpdate advances it once per frame so any system that
/// needs "current time" — animations, particles, shaders — can read it without
/// threading delta through every call site.
///
/// <para><b>Time control</b> (the C# console, debugging, tests): <see cref="Paused"/> stops game ticks (frames still render),
/// <see cref="Scale"/> stretches every tick's delta, <see cref="Step"/> runs ticks while paused. The docked editor's play /
/// pause / time scale combine with these.</para>
/// </summary>
public static class Time
{
    public static double Total
    {
        get; private set;
    }
    public static float TotalF => (float)Total;
    public static double Delta
    {
        get; private set;
    }
    /// <summary>Game ticks so far (<see cref="Advance"/> calls).</summary>
    public static long Ticks
    {
        get; private set;
    }

    /// <summary>No game ticks: the game's update, scene behaviours, tweens, audio and camera controls stand still; rendering and
    /// input go on. <see cref="Step"/> advances it tick by tick.</summary>
    public static bool Paused
    {
        get; set;
    }

    private static float _scale = 1f;
    /// <summary>Multiplies every tick's delta (1 = real time, 0.25 = slow motion, 2 = fast). 0 stops time like <see cref="Paused"/>.</summary>
    public static float Scale
    {
        get => _scale; set => _scale = float.IsFinite(value) ? Math.Max(0f, value) : 1f;
    }

    private static int _pendingSteps;
    /// <summary>Run <paramref name="ticks"/> game ticks on the next frame, also while <see cref="Paused"/> (each one the fixed
    /// step: <c>--fixed-dt</c>, else 1/60 s).</summary>
    public static void Step(int ticks = 1)
    {
        if (ticks > 0)
            Interlocked.Add(ref _pendingSteps, ticks);
    }

    /// <summary>The engine: how many explicit steps to run this frame (and forget them).</summary>
    internal static int TakeSteps() => Interlocked.Exchange(ref _pendingSteps, 0);

    public static void Advance(double deltaSeconds)
    {
        Delta = deltaSeconds;
        Total += deltaSeconds;
        Ticks++;
    }

    public static void Reset()
    {
        Total = 0;
        Delta = 0;
        Ticks = 0;
    }
}
