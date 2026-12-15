namespace BdvEngine;

/// <summary>How a layer combines with the layers below it.</summary>
public enum LayerBlend
{
    /// <summary>Replace the pose below by the layer weight (x mask) — an upper-body attack over a walk.</summary>
    Override,
    /// <summary>Add the clip's motion RELATIVE TO ITS REFERENCE on top of whatever is below — a hit
    /// flinch, breathing, a recoil, on top of any locomotion or attack.</summary>
    Additive,
}

/// <summary>What an additive clip's motion is measured against.</summary>
public enum AdditiveReference
{
    /// <summary>The clip's own first frame (three.js's default): a clip that starts and ends at its
    /// first pose adds nothing at either end.</summary>
    FirstFrame,
    /// <summary>The rig's rest pose: keys are offsets from the bind pose.</summary>
    RestPose,
}

/// <summary>
/// One layer of an <see cref="Animator"/>'s stack: a set of actions mixed together, then combined
/// with the layers below by <see cref="Weight"/>, <see cref="Mask"/> and <see cref="Blend"/>.
/// Layer 0 (<see cref="Animator.Base"/>) is the full-body base the legacy API drives.
///
/// <code>
/// var upper = anim.AddLayer("upper", JointMask.Subtree("spine"));
/// var hits  = anim.AddLayer("hits", blend: LayerBlend.Additive);
/// anim.Base.Play("Walk");
/// upper.Play("Swing", fade: 0.08f, timing: (0.3f, 0.12f, 0.4f), fadeOut: 0.15f);
/// hits.Play("Flinch");
/// </code>
/// </summary>
public sealed class AnimationLayer
{
    public Animator Animator
    {
        get;
    }
    public string Name
    {
        get;
    }
    public int Index
    {
        get;
    }

    private LayerBlend _blend;
    private AdditiveReference _reference;

    /// <summary>Override or additive. Changing it rebinds the layer's actions.</summary>
    public LayerBlend Blend
    {
        get => _blend; set
        {
            _blend = value;
            Version++;
        }
    }

    /// <summary>Reference for additive clips (ignored by override layers).</summary>
    public AdditiveReference AdditiveReference
    {
        get => _reference; set
        {
            _reference = value;
            Version++;
        }
    }

    /// <summary>Which joints this layer may touch (null = all).</summary>
    public JointMask? Mask
    {
        get => _mask;
        set
        {
            _mask = value;
            _maskWeights = null;
        }
    }
    private JointMask? _mask;
    private float[]? _maskWeights;
    private int _maskRigVersion = -1, _maskVersion = -1;

    /// <summary>Layer weight, 0..1 (multiplies every action's weight; fade with <see cref="FadeTo"/>).</summary>
    public float Weight = 1f;

    /// <summary>When true (the default for Override layers), <see cref="Play"/> fades out / stops the
    /// layer's other actions. Additive layers stack: a second flinch adds to the first.</summary>
    public bool Exclusive;

    internal readonly List<AnimationAction> Active = new();
    internal int Version;

    private float _wFrom, _wTo, _wElapsed, _wDuration;
    private bool _wFading;

    /// <summary>Actions currently contributing (playing, paused, or fading).</summary>
    public IReadOnlyList<AnimationAction> Actions => Active;

    /// <summary>The action most recently started by <see cref="Play"/> / <see cref="CrossFade"/>.</summary>
    public AnimationAction? Current
    {
        get; private set;
    }

    internal AnimationLayer(Animator animator, string name, int index, LayerBlend blend, JointMask? mask, float weight)
    {
        Animator = animator;
        Name = name;
        Index = index;
        _blend = blend;
        _mask = mask;
        Weight = weight;
        Exclusive = blend == LayerBlend.Override;
    }

    /// <summary>Weight including a fade in progress.</summary>
    public float EffectiveWeight => Weight;

    /// <summary>Fade the layer weight to <paramref name="weight"/> over <paramref name="seconds"/>.</summary>
    public AnimationLayer FadeTo(float weight, float seconds)
    {
        if (seconds <= 0f)
        {
            Weight = weight;
            _wFading = false;
            return this;
        }
        _wFrom = Weight;
        _wTo = weight;
        _wElapsed = 0f;
        _wDuration = seconds;
        _wFading = true;
        return this;
    }

    internal void AdvanceWeight(float dt)
    {
        if (!_wFading)
            return;
        _wElapsed += dt;
        float f = Math.Clamp(_wElapsed / _wDuration, 0f, 1f);
        Weight = _wFrom + (_wTo - _wFrom) * f;
        if (f >= 1f)
            _wFading = false;
    }

    internal float[]? ResolveMask(Rig rig)
    {
        if (_mask == null)
            return null;
        if (_maskWeights == null || _maskRigVersion != rig.Version || _maskVersion != _mask.Version)
        {
            _maskWeights = _mask.Resolve(rig);
            _maskRigVersion = rig.Version;
            _maskVersion = _mask.Version;
        }
        return _maskWeights;
    }

    /// <summary>Mask weight of one joint (1 when unmasked).</summary>
    public float MaskWeight(string joint) => _mask == null ? 1f : _mask.WeightOf(Animator.Rig, joint);

    // ───────────────────────────────────────────────────────────── playing

    /// <summary>
    /// Play a clip on this layer and return its action.
    /// </summary>
    /// <param name="fade">Seconds to fade in (and, on an exclusive layer, to fade the others out). 0 cuts.</param>
    /// <param name="loop">Loop mode. Default: <c>Once</c> when <paramref name="timing"/> or
    /// <paramref name="duration"/> is given (those describe one-shots), else <c>Repeat</c>.</param>
    /// <param name="timing">Pin the clip's windupEnd/activeEnd markers to these phase durations.</param>
    /// <param name="duration">Fit the whole clip into this many seconds.</param>
    /// <param name="fadeOut">One-shots only: fade to zero over the last this-many seconds, so the
    /// layer hands back to what is below without a pop. One-shots WITHOUT a fadeOut on an override
    /// layer hold their last frame (clamp) until stopped or replaced.</param>
    /// <param name="speed">Action time scale.</param>
    public AnimationAction Play(string clip, float fade = 0f, LoopMode? loop = null, PhaseTiming? timing = null,
                                float? duration = null, float fadeOut = 0f, float speed = 1f)
        => Play(Animator.ClipOrPlaceholder(clip), fade, loop, timing, duration, fadeOut, speed);

    /// <inheritdoc cref="Play(string, float, LoopMode?, PhaseTiming?, float?, float, float)"/>
    public AnimationAction Play(AnimationClip clip, float fade = 0f, LoopMode? loop = null, PhaseTiming? timing = null,
                                float? duration = null, float fadeOut = 0f, float speed = 1f)
    {
        var a = Animator.Action(clip, this);
        bool oneShot = loop == LoopMode.Once || (loop == null && (timing != null || duration != null));
        a.Loop = loop ?? (oneShot ? LoopMode.Once : LoopMode.Repeat);
        a.Repetitions = int.MaxValue;
        a.TimeScale = speed;
        a.Weight = 1f;
        a.FadeOutAtEnd = a.Loop == LoopMode.Once ? MathF.Max(fadeOut, 0f) : 0f;
        a.ClampWhenFinished = a.Loop == LoopMode.Once && _blend == LayerBlend.Override && fadeOut <= 0f;
        if (timing is { } t)
            a.SetTiming(t);
        else if (duration is { } d)
            a.SetDuration(d);
        else
            a.ClearTiming();
        Start(a, fade);
        return a;
    }

    /// <summary>Play the whole clip as a one-shot lasting exactly <paramref name="seconds"/>.</summary>
    public AnimationAction PlayFor(string clip, float seconds, float fade = 0f, float fadeOut = 0f)
        => Play(clip, fade, LoopMode.Once, null, seconds, fadeOut);

    /// <summary>Blend to a clip over <paramref name="seconds"/>. Re-requesting the clip already playing
    /// is a no-op (safe to call every frame from state logic).</summary>
    public AnimationAction CrossFade(string clip, float seconds = 0.2f, LoopMode loop = LoopMode.Repeat)
    {
        var c = Animator.ClipOrPlaceholder(clip);
        if (Current != null && ReferenceEquals(Current.Clip, c) && Current.IsActive && !Current.IsFadingOut && !Current.PendingStop)
            return Current;
        return Play(c, seconds, loop);
    }

    /// <summary>Start an already-configured action as this layer's current one.</summary>
    internal void Start(AnimationAction a, float fade)
    {
        if (Exclusive)
        {
            for (int i = Active.Count - 1; i >= 0; i--)
            {
                var o = Active[i];
                if (ReferenceEquals(o, a))
                    continue;
                if (fade > 0f)
                    o.FadeOut(fade);
                else
                    o.Stop();
            }
        }
        if (fade > 0f)
        {
            bool live = a.IsActive && !a.PendingStop;
            a.Reset();
            if (!live)
                a.SetFade(0f);
            a.FadeIn(fade);
        }
        else
        {
            a.Reset();
            a.SetFade(1f);
            a.Play();
        }
        Current = a;
    }

    /// <summary>Stop every action on this layer — immediately, or fading out over <paramref name="fadeOut"/>.</summary>
    public void Stop(float fadeOut = 0f)
    {
        for (int i = Active.Count - 1; i >= 0; i--)
        {
            if (i >= Active.Count)
                continue;
            if (fadeOut > 0f)
                Active[i].FadeOut(fadeOut);
            else
                Active[i].Stop();
        }
        if (fadeOut <= 0f)
            Current = null;
    }

    /// <summary>True when an action for <paramref name="clip"/> is contributing on this layer.</summary>
    public bool IsPlaying(string clip)
    {
        for (int i = 0; i < Active.Count; i++)
            if (string.Equals(Active[i].Clip.Name, clip, StringComparison.OrdinalIgnoreCase) && Active[i].EffectiveWeight > 0f)
                return true;
        return false;
    }

    internal void Activate(AnimationAction a)
    {
        if (a.IsActive)
            return;
        a.IsActive = true;
        Active.Add(a);
    }

    internal void Deactivate(AnimationAction a)
    {
        if (!a.IsActive)
            return;
        a.IsActive = false;
        Active.Remove(a);
        if (ReferenceEquals(Current, a) && !a.IsFinished)
        { /* keep Current for inspection */
        }
    }

    /// <summary>Drop actions that finished (unclamped) or faded out. Runs after a whole advance pass
    /// so nothing is removed from the list while it is being iterated.</summary>
    internal void Compact()
    {
        for (int i = Active.Count - 1; i >= 0; i--)
        {
            var a = Active[i];
            if (a.Enabled && !a.PendingStop)
                continue;
            Active.RemoveAt(i);
            a.IsActive = false;
            if (a.PendingStop)
            {
                a.PendingStop = false;
                a.Reset();
                a.SetFade(1f);
            }
        }
    }

    public override string ToString() => $"Layer '{Name}' ({_blend}, w={Weight:0.##}, {Active.Count} actions)";
}
