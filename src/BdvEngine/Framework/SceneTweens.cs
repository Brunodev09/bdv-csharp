using System.Numerics;
using BdvEngine.Gui;

namespace BdvEngine;

/// <summary>
/// A scene's <c>Tweens</c>: animate objects, UI elements and plain values over time on the scene's own
/// <see cref="TweenList"/> (the engine's tween machinery). They advance only while the scene is active and end when
/// it stops.
/// <code>
/// Tweens.MoveTo(coach, new Vector3(0, 0, -40), 3f);
/// Tweens.PunchScale(coach, scale: 1.08f, duration: 0.15f);
/// Tweens.FadeTo(panel, 0f, 0.2f);
/// Tweens.Value(0, 1, 0.5f, v => glow = v).Then(() => ...);
/// </code>
/// A move, scale or rotation of an object replaces the one of the same kind still running on it, as a UI tween on
/// the same property does.
/// </summary>
public sealed class SceneTweens
{
    private enum Channel
    {
        Position,
        Scale,
        Rotation,
    }

    private readonly TweenList _list = new();
    private readonly Dictionary<(SimObject Target, Channel Channel), Tween> _objectTweens = new();
    private readonly Dictionary<SimObject, Vector3> _scaleAtRest = new();

    /// <summary>How many tweens are running.</summary>
    public int ActiveCount => _list.ActiveCount;

    /// <summary>Tween a float from <paramref name="from"/> to <paramref name="to"/> through
    /// <paramref name="setter"/>.</summary>
    public Tween Value(float from, float to, float duration, Action<float> setter, Ease ease = Ease.OutCubic,
        float delay = 0)
        => _list.Value(from, to, duration, setter, ease, delay);

    /// <summary>Tween a UI element's property to <paramref name="to"/>.</summary>
    public Tween To(Element target, TweenProp prop, float to, float duration, Ease ease = Ease.OutCubic,
        float delay = 0)
        => _list.To(target, prop, to, duration, ease, delay);

    /// <summary>Fade a UI element to <paramref name="alpha"/> (0 transparent … 1 opaque).</summary>
    public Tween FadeTo(Element target, float alpha, float duration, Ease ease = Ease.OutQuad, float delay = 0)
        => _list.To(target, TweenProp.Alpha, alpha, duration, ease, delay);

    /// <summary>Show a UI element and fade it in from transparent.</summary>
    public Tween FadeIn(Element target, float duration = 0.2f) => _list.FadeIn(target, duration);

    /// <summary>Fade a UI element out, then hide it (or <paramref name="remove"/> it from its parent).</summary>
    public Tween FadeOut(Element target, float duration = 0.2f, bool remove = false)
        => _list.FadeOut(target, duration, remove);

    /// <summary>Move an object from where it is to the local position <paramref name="to"/>.</summary>
    public Tween MoveTo(SimObject target, Vector3 to, float duration, Ease ease = Ease.OutCubic, float delay = 0)
    {
        var from = target.Transform.Position;
        Action<float> move = k => target.Transform.Position = Vector3.Lerp(from, to, k);
        var tween = _list.Value(0, 1, duration, move, ease, delay);
        return Replace(target, Channel.Position, tween);
    }

    /// <summary>Scale an object from its scale now to <paramref name="to"/>.</summary>
    public Tween ScaleTo(SimObject target, Vector3 to, float duration, Ease ease = Ease.OutCubic, float delay = 0)
    {
        _scaleAtRest.Remove(target);
        var from = target.Transform.Scale;
        var tween = _list.Value(0, 1, duration, k => target.Transform.Scale = Vector3.Lerp(from, to, k), ease, delay);
        return Replace(target, Channel.Scale, tween);
    }

    /// <summary>Scale an object uniformly to <paramref name="to"/>.</summary>
    public Tween ScaleTo(SimObject target, float to, float duration, Ease ease = Ease.OutCubic, float delay = 0)
        => ScaleTo(target, new Vector3(to), duration, ease, delay);

    /// <summary>Rotate an object from its Euler rotation now to <paramref name="to"/> (radians).</summary>
    public Tween RotateTo(SimObject target, Vector3 to, float duration, Ease ease = Ease.OutCubic, float delay = 0)
    {
        var from = target.Transform.Rotation;
        Action<float> turn = k => target.Transform.Rotation = Vector3.Lerp(from, to, k);
        var tween = _list.Value(0, 1, duration, turn, ease, delay);
        return Replace(target, Channel.Rotation, tween);
    }

    /// <summary>A quick bump: scale up by <paramref name="scale"/> and back over <paramref name="duration"/> seconds. A
    /// punch during a punch starts again from the scale at rest, so repeated hits never grow the object.</summary>
    public Tween PunchScale(SimObject target, float scale = 1.1f, float duration = 0.15f)
    {
        if (!_scaleAtRest.TryGetValue(target, out var rest))
        {
            rest = target.Transform.Scale;
            _scaleAtRest[target] = rest;
        }
        Action<float> punch = k => target.Transform.Scale = rest * PunchFactor(k, scale);
        var tween = _list.Value(0, 1, duration, punch, Ease.Linear);
        tween.Then(() => _scaleAtRest.Remove(target));
        return Replace(target, Channel.Scale, tween);
    }

    /// <summary>Stop every tween this scene runs on <paramref name="target"/> (where they are now).</summary>
    public void Kill(SimObject target)
    {
        foreach (Channel channel in Enum.GetValues<Channel>())
        {
            if (_objectTweens.Remove((target, channel), out var tween))
                tween.Kill();
        }
        _scaleAtRest.Remove(target);
    }

    /// <summary>Stop every tween this scene runs on a UI element.</summary>
    public void Kill(Element target) => _list.Kill(target);

    internal void Advance(float dt) => _list.Advance(dt);

    internal void KillAll()
    {
        _list.KillAll();
        _objectTweens.Clear();
        _scaleAtRest.Clear();
    }

    // up and back down: 1 → scale → 1 along half a sine, landing exactly on 1 (sin π is not quite 0 in floats)
    private static float PunchFactor(float progress, float scale)
    {
        bool finished = progress >= 1f;
        return finished ? 1f : 1f + (scale - 1f) * MathF.Sin(MathF.PI * progress);
    }

    private Tween Replace(SimObject target, Channel channel, Tween tween)
    {
        var key = (target, channel);
        if (_objectTweens.TryGetValue(key, out var running))
            running.Kill();
        _objectTweens[key] = tween;
        tween.Then(() =>
        {
            if (_objectTweens.TryGetValue(key, out var current) && current == tween)
                _objectTweens.Remove(key);
        });
        return tween;
    }
}
