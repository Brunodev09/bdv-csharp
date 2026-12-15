namespace BdvEngine.Gui;

/// <summary>
/// A set of running tweens and timers, advanced by whoever owns it. <see cref="Tweens"/> is the engine-wide list (the
/// engine advances it once per tick); a game scene owns one of its own (Framework/SceneTweens.cs), so its tweens pause
/// with the scene and end with it.
/// <code>
/// var list = new TweenList();
/// list.Value(0, 1, 0.5f, v => glow = v);
/// list.Advance(dt);   // once per frame
/// </code>
/// A tween starting on an element property that another tween of the same list is driving replaces it.
/// </summary>
public sealed class TweenList
{
    private readonly List<Tween> _active;
    private readonly List<Tween> _pending;
    private bool _updating;

    /// <param name="capacity">Tweens expected at once (the lists grow past it).</param>
    public TweenList(int capacity = 16)
    {
        _active = new List<Tween>(capacity);
        _pending = new List<Tween>(Math.Max(4, capacity / 4));
    }

    public int ActiveCount => _active.Count;

    public Tween To(Element target, TweenProp prop, float to, float duration, Ease ease = Ease.OutCubic,
        float delay = 0)
    {
        var t = new Tween
        {
            Target = target,
            Prop = prop,
            To = to,
            Duration = MathF.Max(0.0001f, duration),
            Ease = ease,
            Delay = delay,
            FromCurrent = true,
        };
        Add(t);
        return t;
    }

    public Tween FromTo(Element target, TweenProp prop, float from, float to, float duration,
        Ease ease = Ease.OutCubic, float delay = 0)
    {
        var t = new Tween
        {
            Target = target,
            Prop = prop,
            From = from,
            To = to,
            Duration = MathF.Max(0.0001f, duration),
            Ease = ease,
            Delay = delay,
        };
        Add(t);
        if (delay <= 0)
            Set(target, prop, from);
        return t;
    }

    /// <summary>Tween an arbitrary float through a setter.</summary>
    public Tween Value(float from, float to, float duration, Action<float> setter, Ease ease = Ease.OutCubic,
        float delay = 0)
    {
        var t = new Tween
        {
            Prop = TweenProp.Custom,
            From = from,
            To = to,
            Duration = MathF.Max(0.0001f, duration),
            Ease = ease,
            Delay = delay,
            Setter = setter,
        };
        Add(t);
        return t;
    }

    /// <summary>Wait, then run an action (setTimeout). General-purpose, not UI-only.</summary>
    public Tween Delay(float seconds, Action a)
        => Value(0, 1, MathF.Max(0.0001f, seconds), _ => { }, Ease.Linear).Then(a);

    /// <summary>Run an action every <paramref name="seconds"/> until the returned tween is killed (setInterval).
    /// General-purpose, not UI-only.</summary>
    public Tween Every(float seconds, Action a)
    {
        var t = new Tween
        {
            Prop = TweenProp.Custom,
            From = 0,
            To = 1,
            Duration = MathF.Max(0.0001f, seconds),
            Ease = Ease.Linear,
            Repeat = true,
        };
        t.Done = a;
        Add(t);
        return t;
    }

    public Tween FadeIn(Element e, float duration = 0.2f, Ease ease = Ease.OutQuad, float delay = 0)
    {
        e.Visible = true;
        return FromTo(e, TweenProp.Alpha, 0, 1, duration, ease, delay);
    }

    public Tween FadeOut(Element e, float duration = 0.2f, bool remove = false, Ease ease = Ease.InQuad,
        float delay = 0)
    {
        var t = To(e, TweenProp.Alpha, 0, duration, ease, delay);
        t.Then(() =>
        {
            if (remove)
                e.RemoveFromParent();
            else
                e.Visible = false;
        });
        return t;
    }

    /// <summary>Slide from an offset to rest (TranslateX/Y → 0) while fading in.</summary>
    public Tween SlideIn(Element e, float fromX = 0, float fromY = 24, float duration = 0.28f,
        Ease ease = Ease.OutCubic, float delay = 0)
    {
        e.Visible = true;
        if (fromX != 0)
            FromTo(e, TweenProp.TranslateX, fromX, 0, duration, ease, delay);
        if (fromY != 0)
            FromTo(e, TweenProp.TranslateY, fromY, 0, duration, ease, delay);
        if (delay > 0)
        {
            e.TranslateX = fromX;
            e.TranslateY = fromY;
            e.Alpha = 0;
        }
        return FromTo(e, TweenProp.Alpha, 0, 1, duration * 0.8f, Ease.OutQuad, delay);
    }

    /// <summary>Pop in: scale from <paramref name="from"/> to 1 (overshoot) while fading in.
    /// Scale is visual and applies to the whole subtree of a styled <see cref="Box"/>.</summary>
    public Tween PopIn(Element e, float from = 0.85f, float duration = 0.3f, float delay = 0)
    {
        e.Visible = true;
        FromTo(e, TweenProp.Alpha, 0, 1, duration * 0.6f, Ease.OutQuad, delay);
        return FromTo(e, TweenProp.Scale, from, 1, duration, Ease.OutBack, delay);
    }

    /// <summary>Stop every tween on an element (optionally only one property).</summary>
    public void Kill(Element e, TweenProp? prop = null)
    {
        foreach (var t in _active)
            if (t.Target == e && (prop == null || t.Prop == prop))
                t.Alive = false;
        foreach (var t in _pending)
            if (t.Target == e && (prop == null || t.Prop == prop))
                t.Alive = false;
    }

    public bool IsTweening(Element e)
    {
        foreach (var t in _active)
            if (t.Alive && t.Target == e)
                return true;
        return false;
    }

    /// <summary>Remove every tween (scene change, tests). Their <c>Then</c> never runs.</summary>
    public void Clear()
    {
        _active.Clear();
        _pending.Clear();
    }

    /// <summary>Stop and remove every tween: as <see cref="Clear"/>, and each one's <see cref="Tween.IsRunning"/> turns
    /// false (a game scene ending: code holding one of its tweens sees it stopped).</summary>
    public void KillAll()
    {
        foreach (var t in _active)
            t.Alive = false;
        foreach (var t in _pending)
            t.Alive = false;
        Clear();
    }

    private void Add(Tween t)
    {
        if (t.Target != null && t.Prop != TweenProp.Custom)
        {
            foreach (var o in _active)
                if (o.Target == t.Target && o.Prop == t.Prop)
                    o.Alive = false;
            foreach (var o in _pending)
                if (o.Target == t.Target && o.Prop == t.Prop)
                    o.Alive = false;
        }
        if (_updating)
            _pending.Add(t);
        else
            _active.Add(t);
    }

    /// <summary>Advance every tween of this list by <paramref name="dt"/> seconds; tweens started from a callback join
    /// at the end of the step.</summary>
    public void Advance(float dt)
    {
        _updating = true;
        for (int i = 0; i < _active.Count; i++)
        {
            var t = _active[i];
            if (!t.Alive)
                continue;
            float step = dt;
            if (t.Delay > 0)
            {
                t.Delay -= step;
                if (t.Delay > 0)
                    continue;
                step = -t.Delay;
                t.Delay = 0;
            }
            if (!t.Started)
            {
                t.Started = true;
                if (t.FromCurrent && t.Target != null)
                    t.From = Get(t.Target, t.Prop);
            }
            t.Elapsed += step;
            float k = Easing.Apply(t.Ease, t.Elapsed / t.Duration);
            float v = t.From + (t.To - t.From) * k;
            if (t.Prop == TweenProp.Custom)
                t.Setter?.Invoke(v);
            else if (t.Target != null)
                Set(t.Target, t.Prop, v);
            if (t.Repeat)
            {
                while (t.Elapsed >= t.Duration && t.Alive)
                {
                    t.Elapsed -= t.Duration;
                    t.Done?.Invoke();
                }
                continue;
            }
            if (t.Elapsed >= t.Duration)
            {
                t.Alive = false;
                if (t.Prop == TweenProp.Custom)
                    t.Setter?.Invoke(t.To);
                else if (t.Target != null)
                    Set(t.Target, t.Prop, t.To);
                t.Done?.Invoke();
            }
        }
        _updating = false;
        // compact (swap-free, order kept) + append tweens created during callbacks
        int w = 0;
        for (int i = 0; i < _active.Count; i++)
            if (_active[i].Alive)
                _active[w++] = _active[i];
        _active.RemoveRange(w, _active.Count - w);
        if (_pending.Count > 0)
        {
            _active.AddRange(_pending);
            _pending.Clear();
        }
    }

    private static float Get(Element e, TweenProp p) => p switch
    {
        TweenProp.Alpha => e.Alpha,
        TweenProp.Scale => e is Box b ? b.Scale : e.RenderScale,
        TweenProp.TranslateX => e.TranslateX,
        TweenProp.TranslateY => e.TranslateY,
        TweenProp.Width => e.Width,
        TweenProp.Height => e.Height,
        _ => 0,
    };

    private static void Set(Element e, TweenProp p, float v)
    {
        switch (p)
        {
            case TweenProp.Alpha:
                e.Alpha = Math.Clamp(v, 0f, 1f);
                break;
            case TweenProp.Scale:
                if (e is Box b)
                    b.Scale = v;
                else
                    e.RenderScale = v;
                break;
            case TweenProp.TranslateX:
                e.TranslateX = v;
                break;
            case TweenProp.TranslateY:
                e.TranslateY = v;
                break;
            case TweenProp.Width:
                e.Width = v;
                break;
            case TweenProp.Height:
                e.Height = v;
                break;
        }
    }
}
