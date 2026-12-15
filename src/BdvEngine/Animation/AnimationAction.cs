using System.Numerics;

namespace BdvEngine;

/// <summary>How an action behaves at the end of its clip.</summary>
public enum LoopMode
{
    /// <summary>Play once, then finish (hold the last frame when <see cref="AnimationAction.ClampWhenFinished"/>).</summary>
    Once,
    /// <summary>Wrap to the start (up to <see cref="AnimationAction.Repetitions"/> times).</summary>
    Repeat,
    /// <summary>Play forward, then backward, then forward... each direction counts as one repetition.</summary>
    PingPong,
}

/// <summary>
/// One clip playing on one layer of one <see cref="Animator"/> — the playhead, its weight and fades,
/// loop mode, time scale, time warp and events. three.js's <c>AnimationAction</c>, with phase timing
/// and marker events added. Get one with <see cref="Animator.Action(string, AnimationLayer?)"/> or,
/// more usually, from <see cref="AnimationLayer.Play(string, float, LoopMode?, PhaseTiming?, float?, float, float)"/>.
///
/// <code>
/// var walk = anim.Action("Walk");             // cached: the same object every call
/// walk.Play();
/// var run = anim.Action("Run").SyncPhaseWith(walk);
/// walk.CrossFadeTo(run, 0.3f);
///
/// var swing = upper.Play("Swing", fade: 0.08f, timing: (0.30f, 0.12f, 0.40f), fadeOut: 0.15f);
/// swing.Once("windupEnd", a => hitbox.Enabled = true)
///      .Once("activeEnd", a => hitbox.Enabled = false)
///      .Then(a => state = State.Idle);
/// </code>
///
/// <para>Actions are cached per (clip, layer), as in three.js: playing the same clip again restarts
/// the same action rather than stacking a second copy.</para>
/// </summary>
public sealed class AnimationAction
{
    public Animator Animator
    {
        get;
    }
    public AnimationLayer Layer
    {
        get;
    }
    public AnimationClip Clip
    {
        get;
    }
    public string Name => Clip.Name;

    /// <summary>Playback rate of this action. 1 = authored speed (or warped speed); negative plays
    /// backwards. Multiplies the animator's <see cref="Animator.Speed"/>.</summary>
    public float TimeScale = 1f;

    /// <summary>User weight (0..1+). Multiplied by the current fade to give <see cref="EffectiveWeight"/>.</summary>
    public float Weight = 1f;

    public LoopMode Loop = LoopMode.Repeat;

    /// <summary>Passes before a Repeat/PingPong action finishes. Infinite by default.</summary>
    public int Repetitions = int.MaxValue;

    /// <summary>At the end of a one-shot: true holds the last frame (still weighted, paused); false
    /// disables the action so it stops contributing.</summary>
    public bool ClampWhenFinished;

    /// <summary>Seconds (of action time) over which a one-shot automatically fades to zero as it
    /// reaches its end — so an attack on an upper-body layer hands back to the locomotion under it
    /// without anyone scheduling a fade. 0 = off.</summary>
    public float FadeOutAtEnd;

    /// <summary>Frozen playhead; the action still contributes its pose.</summary>
    public bool Paused;

    /// <summary>When false the action contributes nothing and does not advance.</summary>
    public bool Enabled = true;

    /// <summary>Raised when the action finishes (a one-shot reaching its end, or the last repetition).</summary>
    public event Action<AnimationAction>? Finished;

    /// <summary>Raised each time a Repeat/PingPong action wraps.</summary>
    public event Action<AnimationAction>? Looped;

    // ── playhead ──
    private float _time;            // action time within the current pass, 0..Duration
    private int _loopCount;         // completed passes
    private bool _armStart = true;  // first segment after a reset includes its start instant

    public bool IsFinished
    {
        get; private set;
    }

    /// <summary>True while the action is in its layer's active set (playing, paused, fading).</summary>
    public bool IsActive
    {
        get; internal set;
    }

    // ── fade (multiplies Weight) ──
    private float _fade = 1f, _fadeFrom, _fadeTo, _fadeElapsed, _fadeDuration;
    private bool _fading, _stopAtFadeEnd;
    internal bool PendingStop;

    // ── time-scale ramp ──
    private float _tsFrom = 1f, _tsTo = 1f, _tsElapsed, _tsDuration;
    private bool _tsRamping;

    // ── time warp ──
    private TimeWarp? _warp;
    private PhaseTiming? _phases;
    private (string, float)[]? _pins;
    private float _fitSeconds = -1f;
    private int _warpMarkerVersion = -1;

    // ── binding (owned by the Animator; cached here so the hot path skips a dictionary) ──
    internal ClipBinding? Binding;
    internal bool BoundAdditive;
    internal AdditiveReference BoundReference;
    internal Quaternion[] RefInvR = Array.Empty<Quaternion>();
    internal Vector3[] RefT = Array.Empty<Vector3>();
    internal Vector3[] RefS = Array.Empty<Vector3>();

    // ── events ──
    private sealed class EventEntry
    {
        public string? Marker;
        public float ActionTime = float.NaN;
        public float ClipTime = float.NaN;
        public Action<AnimationAction> Callback = null!;
        public bool Once;
        public bool Fired;
    }
    private readonly List<EventEntry> _events = new();
    private int _eventsResolvedStamp = -1;
    private int _warpStamp;
    private Action<AnimationAction>? _then;
    private bool _hasFiredOnce;

    internal AnimationAction(Animator animator, AnimationLayer layer, AnimationClip clip)
    {
        Animator = animator;
        Layer = layer;
        Clip = clip;
    }

    // ───────────────────────────────────────────────────────────── state

    /// <summary>Length of one pass in action seconds — the clip duration, or the warped duration
    /// when timing is set.</summary>
    public float Duration
    {
        get
        {
            EnsureWarp();
            return _warp?.Duration ?? Clip.Duration;
        }
    }

    /// <summary>Action time within the current pass, in seconds (0..<see cref="Duration"/>). With
    /// timing set this is real time since the action started; without, it equals clip time.
    /// Setting it jumps the playhead (no events fire).</summary>
    public float Time
    {
        get => _time;
        set => _time = Math.Clamp(value, 0f, MathF.Max(Duration, 0f));
    }

    /// <summary>Completed passes (Repeat/PingPong).</summary>
    public int LoopCount => _loopCount;

    /// <summary>Playhead in action time AFTER ping-pong reversal.</summary>
    public float EvaluatedTime => Loop == LoopMode.PingPong && (_loopCount & 1) == 1 ? Duration - _time : _time;

    /// <summary>Where in the CLIP the pose is sampled — after loop mode and time warp.</summary>
    public float ClipTime
    {
        get
        {
            float t = EvaluatedTime;
            return _warp != null ? _warp.ToClip(t) : t;
        }
    }

    public float NormalizedTime
    {
        get
        {
            float d = Duration;
            return d > 0f ? EvaluatedTime / d : 0f;
        }
    }

    /// <summary>Playing and contributing: active, enabled, not paused.</summary>
    public bool IsRunning => IsActive && Enabled && !Paused;

    /// <summary>Current fade multiplier, 0..1.</summary>
    public float FadeFactor => _fade;

    public bool IsFadingOut => _fading && _fadeTo < _fadeFrom;

    /// <summary>The weight the mixer uses this frame: Weight x fade x end-of-clip fade, 0 when
    /// inactive or disabled.</summary>
    public float EffectiveWeight
    {
        get
        {
            if (!IsActive || !Enabled)
                return 0f;
            float w = Weight * _fade;
            if (FadeOutAtEnd > 0f && IsLastPass)
            {
                float remaining = EffectiveTimeScale >= 0f ? Duration - _time : _time;
                if (remaining < FadeOutAtEnd)
                    w *= MathF.Max(remaining, 0f) / FadeOutAtEnd;
            }
            return w;
        }
    }

    private bool IsLastPass => Loop == LoopMode.Once || (Repetitions != int.MaxValue && _loopCount >= Repetitions - 1);

    /// <summary>TimeScale including any ramp in progress (0 while paused).</summary>
    public float EffectiveTimeScale
    {
        get
        {
            if (Paused)
                return 0f;
            if (!_tsRamping)
                return TimeScale;
            float f = _tsDuration > 1e-6f ? Math.Clamp(_tsElapsed / _tsDuration, 0f, 1f) : 1f;
            return TimeScale * (_tsFrom + (_tsTo - _tsFrom) * f);
        }
    }

    // ───────────────────────────────────────────────────────────── control

    /// <summary>Start (or resume) contributing. A finished action restarts from the beginning.</summary>
    public AnimationAction Play()
    {
        if (IsFinished || PendingStop)
            Reset();
        Enabled = true;
        Paused = false;
        PendingStop = false;
        Layer.Activate(this);
        return this;
    }

    /// <summary>Stop contributing immediately and rewind.</summary>
    public AnimationAction Stop()
    {
        Layer.Deactivate(this);
        Reset();
        _fading = false;
        _fade = 1f;
        PendingStop = false;
        return this;
    }

    /// <summary>Rewind to the start without changing whether the action is playing. Clears per-play
    /// callbacks registered with <see cref="Once"/> / <see cref="Then"/>.</summary>
    public AnimationAction Reset()
    {
        _time = 0f;
        _loopCount = 0;
        _armStart = true;
        IsFinished = false;
        Paused = false;
        Enabled = true;
        _then = null;
        if (_hasFiredOnce || _events.Count > 0)
        {
            _events.RemoveAll(static e => e.Once);
            foreach (var e in _events)
                e.Fired = false;
            _hasFiredOnce = false;
        }
        return this;
    }

    /// <summary>Jump the playhead (action seconds; wrapped for loops, clamped for one-shots). No events fire.</summary>
    public AnimationAction Seek(float actionSeconds)
    {
        float d = Duration;
        if (d <= 0f)
        {
            _time = 0f;
            return this;
        }
        if (Loop == LoopMode.Once)
            _time = Math.Clamp(actionSeconds, 0f, d);
        else
        {
            float t = actionSeconds % d;
            _time = t < 0f ? t + d : t;
        }
        return this;
    }

    /// <summary>Fade from the current weight up to full over <paramref name="seconds"/>, starting
    /// the action (at weight 0) if it wasn't playing.</summary>
    public AnimationAction FadeIn(float seconds)
    {
        if (!IsActive || PendingStop)
            _fade = 0f;
        Play();
        StartFade(1f, seconds, stopAtEnd: false);
        return this;
    }

    /// <summary>Fade to zero over <paramref name="seconds"/>, then stop.</summary>
    public AnimationAction FadeOut(float seconds)
    {
        if (!IsActive)
            return this;
        if (seconds <= 0f)
            return Stop();
        StartFade(0f, seconds, stopAtEnd: true);
        return this;
    }

    /// <summary>Fade this out and <paramref name="other"/> in over the same time.
    /// <paramref name="syncDurations"/> ramps both time scales so their cycles line up (three's "warp").</summary>
    public AnimationAction CrossFadeTo(AnimationAction other, float seconds, bool syncDurations = false)
    {
        other.CrossFadeFrom(this, seconds, syncDurations);
        return other;
    }

    /// <summary>Fade <paramref name="other"/> out and this in.</summary>
    public AnimationAction CrossFadeFrom(AnimationAction other, float seconds, bool syncDurations = false)
    {
        other.FadeOut(seconds);
        FadeIn(seconds);
        if (syncDurations && Duration > 0f && other.Duration > 0f)
        {
            // Outgoing ends the fade running at the incoming cycle length; incoming starts at the
            // outgoing one — so mid-fade both complete a cycle in the same time and feet line up.
            other.RampTimeScale(1f, other.Duration / Duration, seconds);
            RampTimeScale(Duration / other.Duration, 1f, seconds);
        }
        return this;
    }

    /// <summary>Cancel any fade, leaving the weight where it is.</summary>
    public AnimationAction StopFading()
    {
        _fading = false;
        _stopAtFadeEnd = false;
        return this;
    }

    /// <summary>Set the fade multiplier directly (0..1), cancelling any fade.</summary>
    public AnimationAction SetFade(float fade)
    {
        _fade = Math.Clamp(fade, 0f, 1f);
        _fading = false;
        return this;
    }

    /// <summary>Multiply the time scale from <paramref name="from"/> to <paramref name="to"/> over
    /// <paramref name="seconds"/> (then hold <paramref name="to"/>).</summary>
    public AnimationAction RampTimeScale(float from, float to, float seconds)
    {
        _tsFrom = from;
        _tsTo = to;
        _tsElapsed = 0f;
        _tsDuration = MathF.Max(seconds, 0f);
        _tsRamping = true;
        return this;
    }

    /// <summary>Jump to the same normalized phase as <paramref name="other"/> — locomotion blends
    /// (walk to run) keep the feet in step.</summary>
    public AnimationAction SyncPhaseWith(AnimationAction other)
    {
        float d = Duration;
        _time = d > 0f ? Math.Clamp(other.NormalizedTime, 0f, 1f) * d : 0f;
        return this;
    }

    public AnimationAction SetLoop(LoopMode mode, int repetitions = int.MaxValue)
    {
        Loop = mode;
        Repetitions = Math.Max(repetitions, 1);
        return this;
    }

    public AnimationAction SetWeight(float weight)
    {
        Weight = weight;
        return this;
    }
    public AnimationAction SetTimeScale(float scale)
    {
        TimeScale = scale;
        return this;
    }
    public AnimationAction Clamp(bool clamp = true)
    {
        ClampWhenFinished = clamp;
        return this;
    }

    // ───────────────────────────────────────────────────────────── timing (time warp)

    /// <summary>Pin the clip's <c>windupEnd</c>/<c>activeEnd</c> markers so each phase lasts exactly
    /// as long as gameplay says. See <see cref="PhaseTiming"/>.</summary>
    public AnimationAction SetTiming(PhaseTiming timing)
    {
        float clipPos = ClipTime;
        _phases = timing;
        _pins = null;
        _fitSeconds = -1f;
        RebuildWarp(clipPos);
        return this;
    }

    /// <summary>Pin arbitrary markers to action times: <c>SetTiming(("plant", 0.2f), ("end", 0.9f))</c>.</summary>
    public AnimationAction SetTiming(params (string marker, float at)[] pins)
    {
        float clipPos = ClipTime;
        _phases = null;
        _pins = pins;
        _fitSeconds = -1f;
        RebuildWarp(clipPos);
        return this;
    }

    /// <summary>Play the whole clip in exactly <paramref name="seconds"/> (uniform time warp).</summary>
    public AnimationAction SetDuration(float seconds)
    {
        float clipPos = ClipTime;
        _phases = null;
        _pins = null;
        _fitSeconds = MathF.Max(seconds, 0f);
        RebuildWarp(clipPos);
        return this;
    }

    /// <summary>Back to the clip's authored timing.</summary>
    public AnimationAction ClearTiming()
    {
        if (_warp == null && _phases == null && _pins == null && _fitSeconds < 0f)
            return this;
        float clipPos = ClipTime;
        _phases = null;
        _pins = null;
        _fitSeconds = -1f;
        _warp = null;
        _time = clipPos;
        _warpStamp++;
        return this;
    }

    /// <summary>The active time warp, or null when playing at authored timing.</summary>
    public TimeWarp? Warp
    {
        get
        {
            EnsureWarp();
            return _warp;
        }
    }

    /// <summary>Action time at which the clip reaches marker <paramref name="marker"/> — e.g. how long
    /// after the swing starts the hit lands. NaN when the clip has no such marker.</summary>
    public float TimeOfMarker(string marker)
    {
        if (!Clip.TryGetMarker(marker, out float ct))
            return float.NaN;
        EnsureWarp();
        return _warp != null ? _warp.ToAction(ct) : ct;
    }

    private void EnsureWarp()
    {
        if (_warpMarkerVersion == Clip.MarkerVersion)
            return;
        if (_phases == null && _pins == null)
        {
            _warpMarkerVersion = Clip.MarkerVersion;
            return;
        }
        RebuildWarp(float.NaN);
    }

    private void RebuildWarp(float keepClipTime)
    {
        _warpMarkerVersion = Clip.MarkerVersion;
        if (_phases is { } ph)
            _warp = TimeWarp.FromPhases(Clip, ph);
        else if (_pins != null)
            _warp = TimeWarp.FromMarkers(Clip, _pins);
        else if (_fitSeconds >= 0f)
            _warp = TimeWarp.Uniform(Clip.Duration, _fitSeconds);
        else
            _warp = null;
        _warpStamp++;
        // Retiming mid-play keeps the pose: find where the current clip position falls on the new timeline.
        if (!float.IsNaN(keepClipTime) && (_time > 0f || _loopCount > 0))
            _time = _warp != null ? _warp.ToAction(keepClipTime) : keepClipTime;
    }

    // ───────────────────────────────────────────────────────────── events

    /// <summary>Call <paramref name="callback"/> every time the playhead crosses clip marker
    /// <paramref name="marker"/> (persistent: survives restarts). For a per-attack callback use
    /// <see cref="Once"/>, or this list grows on every play.</summary>
    public AnimationAction On(string marker, Action<AnimationAction> callback) => AddEvent(marker, float.NaN, callback, once: false);

    /// <summary>Call <paramref name="callback"/> the next time the playhead crosses
    /// <paramref name="marker"/> during THIS play; dropped on restart. The fluent per-play form:
    /// <c>layer.Play("Swing", timing: ...).Once("windupEnd", Hit)</c>.</summary>
    public AnimationAction Once(string marker, Action<AnimationAction> callback) => AddEvent(marker, float.NaN, callback, once: true);

    /// <summary>Call <paramref name="callback"/> when the action has been playing for
    /// <paramref name="actionSeconds"/> (action time, i.e. after any timing warp).</summary>
    public AnimationAction OnTime(float actionSeconds, Action<AnimationAction> callback, bool once = false)
        => AddEvent(null, actionSeconds, callback, once);

    /// <summary>Call <paramref name="callback"/> when THIS play finishes (dropped on restart).</summary>
    public AnimationAction Then(Action<AnimationAction> callback)
    {
        _then += callback;
        return this;
    }

    private AnimationAction AddEvent(string? marker, float actionTime, Action<AnimationAction> cb, bool once)
    {
        if (marker != null && !Clip.TryGetMarker(marker, out _))
            Console.Error.WriteLine($"[anim] '{Clip.Name}' has no marker '{marker}' (has: {string.Join(", ", Clip.Markers.Keys)}); event will not fire.");
        _events.Add(new EventEntry { Marker = marker, ActionTime = actionTime, Callback = cb, Once = once });
        _eventsResolvedStamp = -1;
        if (!once && _events.Count == 33)
            Console.Error.WriteLine($"[anim] action '{Clip.Name}' now has 33 persistent On() callbacks — " +
                                    "registering per play? Use Once() for per-play callbacks.");
        return this;
    }

    private void ResolveEvents()
    {
        int stamp = _warpStamp * 7919 + Clip.MarkerVersion;
        if (_eventsResolvedStamp == stamp)
            return;
        _eventsResolvedStamp = stamp;
        foreach (var e in _events)
        {
            if (e.Marker != null)
                e.ClipTime = Clip.TryGetMarker(e.Marker, out float ct) ? ct : float.NaN;
            else
                e.ClipTime = _warp != null ? _warp.ToClip(e.ActionTime) : e.ActionTime;
        }
        _events.Sort(static (a, b) => a.ClipTime.CompareTo(b.ClipTime));
    }

    internal void RaiseFinished()
    {
        Finished?.Invoke(this);
        var then = _then;
        _then = null;
        then?.Invoke(this);
    }

    internal void RaiseLooped() => Looped?.Invoke(this);

    // ───────────────────────────────────────────────────────────── per-frame

    private void StartFade(float to, float seconds, bool stopAtEnd)
    {
        _stopAtFadeEnd = stopAtEnd;
        if (seconds <= 0f)
        {
            _fade = to;
            _fading = false;
            if (stopAtEnd && to <= 0f)
            {
                Enabled = false;
                PendingStop = true;
            }
            return;
        }
        _fadeFrom = _fade;
        _fadeTo = to;
        _fadeElapsed = 0f;
        _fadeDuration = seconds;
        _fading = true;
    }

    /// <summary>Advance by the animator's scaled delta. Never mutates the layer's action list:
    /// stops are flagged and applied by the layer afterwards, and events are queued on the animator
    /// and dispatched once every action has moved.</summary>
    internal void Advance(float dt, float fadeDt)
    {
        if (_fading)
        {
            _fadeElapsed += fadeDt;
            float f = Math.Clamp(_fadeElapsed / _fadeDuration, 0f, 1f);
            _fade = _fadeFrom + (_fadeTo - _fadeFrom) * f;
            if (f >= 1f)
            {
                _fading = false;
                if (_stopAtFadeEnd && _fade <= 0f)
                {
                    Enabled = false;
                    PendingStop = true;
                    return;
                }
            }
        }
        if (_tsRamping)
        {
            _tsElapsed += fadeDt;
            if (_tsElapsed >= _tsDuration)
            {
                _tsRamping = false;
                TimeScale *= _tsTo;
            }
        }

        if (!Enabled || Paused)
            return;
        float d = dt * EffectiveTimeScale;
        if (d == 0f)
            return;

        EnsureWarp();
        float dur = Duration;
        if (dur <= 0f)
        {
            if (Loop == LoopMode.Once || Repetitions != int.MaxValue)
                Finish();
            return;
        }

        if (Loop == LoopMode.Once)
        {
            float prev = _time, next = prev + d;
            bool done = false;
            if (next >= dur)
            {
                next = dur;
                done = true;
            }
            else if (next <= 0f && d < 0f)
            {
                next = 0f;
                done = true;
            }
            Emit(prev, next, 0, _armStart);
            _armStart = false;
            _time = next;
            if (done)
                Finish();
            return;
        }

        // Repeat / PingPong: walk across pass boundaries. Events are emitted for at most a few
        // passes per frame — a tiny clip under a huge dt would otherwise flood the queue.
        int emitted = 0;
        while (true)
        {
            bool include = _armStart;
            _armStart = false;
            if (d > 0f)
            {
                float room = dur - _time;
                if (d < room)
                {
                    if (emitted++ < 4)
                        Emit(_time, _time + d, _loopCount, include);
                    _time += d;
                    break;
                }
                if (emitted++ < 4)
                    Emit(_time, dur, _loopCount, include);
                d -= room;
                _loopCount++;
                if (_loopCount >= Repetitions)
                {
                    _loopCount = Repetitions - 1;
                    _time = dur;
                    Finish();
                    break;
                }
                _time = 0f;
                if (Loop == LoopMode.Repeat)
                    _armStart = true;   // a fresh pass: its start instant counts
                Animator.QueueLooped(this);
                if (d > dur * 8f)
                {
                    d %= dur;
                }
            }
            else
            {
                float room = _time;
                if (-d < room)
                {
                    if (emitted++ < 4)
                        Emit(_time, _time + d, _loopCount, include);
                    _time += d;
                    break;
                }
                if (emitted++ < 4)
                    Emit(_time, 0f, _loopCount, include);
                d += room;
                _loopCount++;
                if (_loopCount >= Repetitions)
                {
                    _loopCount = Repetitions - 1;
                    _time = 0f;
                    Finish();
                    break;
                }
                _time = dur;
                if (Loop == LoopMode.Repeat)
                    _armStart = true;
                Animator.QueueLooped(this);
                if (-d > dur * 8f)
                {
                    d = -(-d % dur);
                }
            }
        }
    }

    private void Finish()
    {
        if (IsFinished)
            return;
        IsFinished = true;
        if (ClampWhenFinished)
            Paused = true;
        else
            Enabled = false;
        Animator.QueueFinished(this);
    }

    internal void ClearFinished()
    {
        IsFinished = false;
        Paused = false;
        Enabled = true;
    }

    // Fire markers / events whose CLIP time lies in the span the playhead just crossed, in the order
    // it crossed them. a and b are action times within pass `pass`.
    private void Emit(float a, float b, int pass, bool includeStart)
    {
        var names = Clip.MarkerNameArray;
        if (names.Length == 0 && _events.Count == 0)
            return;

        float dur = Duration;
        bool reversed = Loop == LoopMode.PingPong && (pass & 1) == 1;
        float ea = reversed ? dur - a : a, eb = reversed ? dur - b : b;
        float ca = _warp != null ? _warp.ToClip(ea) : ea;
        float cb = _warp != null ? _warp.ToClip(eb) : eb;
        if (ca == cb && !includeStart)
            return;
        bool forward = cb >= ca;

        var times = Clip.MarkerTimeArray;
        if (_events.Count > 0)
            ResolveEvents();

        if (forward)
        {
            int ie = 0;
            for (int im = 0; im <= times.Length; im++)
            {
                float mt = im < times.Length ? times[im] : float.PositiveInfinity;
                // events due before this marker
                for (; ie < _events.Count && (float.IsNaN(_events[ie].ClipTime) || _events[ie].ClipTime <= mt); ie++)
                    if (InForward(_events[ie].ClipTime, ca, cb, includeStart))
                        Fire(_events[ie]);
                if (im < times.Length && InForward(mt, ca, cb, includeStart))
                    Animator.QueueMarker(this, names[im]);
            }
        }
        else
        {
            int ie = _events.Count - 1;
            for (int im = times.Length - 1; im >= -1; im--)
            {
                float mt = im >= 0 ? times[im] : float.NegativeInfinity;
                for (; ie >= 0 && _events[ie].ClipTime >= mt; ie--)
                    if (InBackward(_events[ie].ClipTime, ca, cb, includeStart))
                        Fire(_events[ie]);
                if (im >= 0 && InBackward(mt, ca, cb, includeStart))
                    Animator.QueueMarker(this, names[im]);
            }
        }
    }

    private static bool InForward(float t, float from, float to, bool inclusive)
        => (inclusive ? t >= from : t > from) && t <= to;

    private static bool InBackward(float t, float from, float to, bool inclusive)
        => (inclusive ? t <= from : t < from) && t >= to;

    private void Fire(EventEntry e)
    {
        if (float.IsNaN(e.ClipTime) || (e.Once && e.Fired))
            return;
        if (e.Once)
        {
            e.Fired = true;
            _hasFiredOnce = true;
        }
        Animator.QueueCallback(this, e.Callback);
    }

    public override string ToString()
        => $"Action '{Clip.Name}' on '{Layer.Name}' t={_time:0.###}/{Duration:0.###} w={EffectiveWeight:0.##}" +
           (IsFinished ? " finished" : "") + (Paused ? " paused" : "");
}

/// <summary>A clip's channels resolved to rig joint indices, cached per (animator, clip).</summary>
internal sealed class ClipBinding
{
    public int RigVersion;
    public int Count;
    public int[] Joint = Array.Empty<int>();
    public AnimationPath[] Path = Array.Empty<AnimationPath>();
    public AnimationSampler[] Sampler = Array.Empty<AnimationSampler>();
    public bool RestRelative;
}
