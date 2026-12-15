namespace BdvEngine.Gui;

/// <summary>Easing curves (t in 0..1 → 0..1).</summary>
public enum Ease : byte
{
    Linear, InQuad, OutQuad, InOutQuad, OutCubic, InOutCubic, OutBack, OutElastic, InCubic, OutExpo, InOutSine,
}

public static class Easing
{
    public static float Apply(Ease e, float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        switch (e)
        {
            case Ease.InQuad:
                return t * t;
            case Ease.OutQuad:
                return 1 - (1 - t) * (1 - t);
            case Ease.InOutQuad:
                return t < 0.5f ? 2 * t * t : 1 - MathF.Pow(-2 * t + 2, 2) / 2;
            case Ease.InCubic:
                return t * t * t;
            case Ease.OutCubic:
                return 1 - MathF.Pow(1 - t, 3);
            case Ease.InOutCubic:
                return t < 0.5f ? 4 * t * t * t : 1 - MathF.Pow(-2 * t + 2, 3) / 2;
            case Ease.OutBack:
                {
                    const float c1 = 1.70158f, c3 = c1 + 1;
                    return 1 + c3 * MathF.Pow(t - 1, 3) + c1 * MathF.Pow(t - 1, 2);
                }
            case Ease.OutElastic:
                if (t <= 0 || t >= 1)
                    return t;
                return MathF.Pow(2, -10 * t) * MathF.Sin((t * 10 - 0.75f) * (2 * MathF.PI / 3)) + 1;
            case Ease.OutExpo:
                return t >= 1 ? 1 : 1 - MathF.Pow(2, -10 * t);
            case Ease.InOutSine:
                return -(MathF.Cos(MathF.PI * t) - 1) / 2;
            default:
                return t;
        }
    }
}

/// <summary>Which element property a tween drives.</summary>
public enum TweenProp : byte
{
    Alpha, Scale, TranslateX, TranslateY, Width, Height, Custom
}

/// <summary>A running tween. Keep the reference to <see cref="Kill"/> it or chain
/// <see cref="Then"/>; otherwise fire and forget.</summary>
public sealed class Tween
{
    internal Element? Target;
    internal TweenProp Prop;
    internal float From, To, Duration, Delay, Elapsed;
    internal Ease Ease;
    internal Action<float>? Setter;
    internal Action? Done;
    internal bool Alive = true;
    internal bool Started;
    internal bool FromCurrent;
    internal bool Repeat;

    /// <summary>Run <paramref name="a"/> when this tween completes (not when killed).</summary>
    public Tween Then(Action a)
    {
        Done += a;
        return this;
    }
    public Tween After(float delaySeconds)
    {
        Delay = delaySeconds;
        return this;
    }
    public void Kill() => Alive = false;
    public bool IsRunning => Alive;
}

/// <summary>
/// The engine's tween + timer system. Property tweens for UI elements, plus general-purpose
/// <see cref="Value"/> / <see cref="Delay"/> / <see cref="Every"/> for gameplay code (no UI needed).
/// Advanced once per frame: by the engine when it drives tweens, otherwise by the first
/// <see cref="Root"/> update of the frame (several Roots never double-advance).
/// <code>
/// Tweens.FadeIn(panel, 0.2f);
/// Tweens.SlideIn(toast, fromX: 60, duration: 0.3f);
/// Tweens.To(bar, TweenProp.Scale, 1.0f, 0.25f, Ease.OutBack).Then(() => ...);
/// Tweens.Value(0, 1, 0.5f, v => glow = v);
/// Tweens.FadeOut(modal, 0.15f, remove: true);
/// Tweens.Delay(2f, () => SpawnWave());               // setTimeout
/// var t = Tweens.Every(0.5f, () => regen += 1);       // setInterval — t.Kill() to stop
/// </code>
/// A tween starting on a property that another tween is driving replaces it. The list itself is a
/// <see cref="TweenList"/> (Gui/TweenList.cs); a game scene owns another one (Framework/SceneTweens.cs).
/// </summary>
public static class Tweens
{
    /// <summary>The engine-wide list every method below works on.</summary>
    internal static readonly TweenList Global = new(64);

    public static int ActiveCount => Global.ActiveCount;

    public static Tween To(Element target, TweenProp prop, float to, float duration, Ease ease = Ease.OutCubic,
        float delay = 0)
        => Global.To(target, prop, to, duration, ease, delay);

    public static Tween FromTo(Element target, TweenProp prop, float from, float to, float duration,
        Ease ease = Ease.OutCubic, float delay = 0)
        => Global.FromTo(target, prop, from, to, duration, ease, delay);

    /// <summary>Tween an arbitrary float through a setter.</summary>
    public static Tween Value(float from, float to, float duration, Action<float> setter, Ease ease = Ease.OutCubic,
        float delay = 0)
        => Global.Value(from, to, duration, setter, ease, delay);

    /// <summary>Wait, then run an action (setTimeout). General-purpose, not UI-only.</summary>
    public static Tween Delay(float seconds, Action a) => Global.Delay(seconds, a);

    /// <summary>Run an action every <paramref name="seconds"/> until the returned tween is
    /// killed (setInterval). General-purpose, not UI-only.</summary>
    public static Tween Every(float seconds, Action a) => Global.Every(seconds, a);

    public static Tween FadeIn(Element e, float duration = 0.2f, Ease ease = Ease.OutQuad, float delay = 0)
        => Global.FadeIn(e, duration, ease, delay);

    public static Tween FadeOut(Element e, float duration = 0.2f, bool remove = false, Ease ease = Ease.InQuad,
        float delay = 0)
        => Global.FadeOut(e, duration, remove, ease, delay);

    /// <summary>Slide from an offset to rest (TranslateX/Y → 0) while fading in.</summary>
    public static Tween SlideIn(Element e, float fromX = 0, float fromY = 24, float duration = 0.28f,
        Ease ease = Ease.OutCubic, float delay = 0)
        => Global.SlideIn(e, fromX, fromY, duration, ease, delay);

    /// <summary>Pop in: scale from <paramref name="from"/> to 1 (overshoot) while fading in.
    /// Scale is visual and applies to the whole subtree of a styled <see cref="Box"/>.</summary>
    public static Tween PopIn(Element e, float from = 0.85f, float duration = 0.3f, float delay = 0)
        => Global.PopIn(e, from, duration, delay);

    /// <summary>Stop every tween on an element (optionally only one property).</summary>
    public static void Kill(Element e, TweenProp? prop = null) => Global.Kill(e, prop);

    public static bool IsTweening(Element e) => Global.IsTweening(e);

    /// <summary>Remove every tween (scene change, tests).</summary>
    public static void Clear() => Global.Clear();

    private static double _engineStamp = double.NaN;
    private static double _rootStamp = double.NaN;

    /// <summary>When set, every tween/timer advances by exactly this many seconds per frame, whatever
    /// the real frame time — for deterministic scripted replays and tests that step the game with a
    /// fixed dt (otherwise UI animations run on wall time and drift against the script).</summary>
    public static float? FixedStep;

    /// <summary>Advance all tweens by <paramref name="dt"/>. The engine calls this once per frame;
    /// call it yourself only in a custom loop. Once it has run in a frame, Roots don't advance
    /// tweens again that frame.</summary>
    public static void Update(float dt) => Update((double)dt);

    /// <summary>[dom-fixes] The engine's tick: the DOM gets the exact (double) frame time — under <c>--fixed-dt 0.016</c> its
    /// clock advances by exactly 16 ms a frame (a float dt made it 16.0000008).</summary>
    internal static void Update(double dt)
    {
        EngineTickHook?.Invoke(dt);   // [dom] the HTML DOM's per-tick work (input → events, timers, CSS animations)
        _engineStamp = Time.Total;
        Global.Advance(FixedStep ?? (float)dt);
    }

    /// <summary>[dom] Runs at the start of every engine tick, before tweens and game logic (BdvEngine.Dom hooks in here).</summary>
    internal static event Action<double>? EngineTickHook;

    /// <summary>Root's per-frame hook: advances tweens unless the engine (or another Root) already
    /// did this frame. Frames are told apart by <see cref="Time.Total"/>; when the clock isn't
    /// running (headless tests), every call advances.</summary>
    internal static void UpdateFromRoot(float dt)
    {
        double now = Time.Total;
        if (now == _engineStamp)
            return;
        if (now == _rootStamp && now != 0)
            return;
        _rootStamp = now;
        Global.Advance(FixedStep ?? dt);
    }
}
