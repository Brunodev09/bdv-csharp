using System.Collections;
using System.Globalization;
using BdvEngine.Js;
using Event = BdvEngine.Three.Event;

// Web Animations (Level 1): Element.animate(keyframes, options) → Animation, on the DOM's document timeline (DOM.Now).
//
// Timing model per the spec (delay / endDelay / fill / iterations / iterationStart / direction / effect easing, phases,
// the "update the finished state" procedure with hold times, pending play / pause tasks resolved at the next frame with the
// frame time the animation was first rendered at, like Chrome). Keyframes: array form and property-indexed form, computed
// offsets, per-keyframe easing, implicit 0% / 100% keyframes from the underlying value. Effects compose on top of CSS
// animations (and under CSS transitions) in creation order, inside the same style pipeline as @keyframes (Css.Animations).
// Events (finish / cancel / remove) are dispatched during the DOM tick's "update animations and send events" step, after
// the finished promises resolved; replaced filling animations are removed automatically (replaceState = "removed").

namespace BdvEngine.Dom
{
    /// <summary>Effect timing (<c>EffectTiming</c> / <c>OptionalEffectTiming</c>): what <c>animate()</c>'s options,
    /// <c>getTiming()</c> and <c>updateTiming()</c> use. Unset members keep their defaults.</summary>
    public class EffectTiming
    {
        public double? delay, endDelay, iterationStart, iterations;
        /// <summary>Milliseconds (a number) or "auto" (= 0 for keyframe effects).</summary>
        public object? duration;
        /// <summary>"none" | "forwards" | "backwards" | "both" | "auto".</summary>
        public string? fill;
        /// <summary>"normal" | "reverse" | "alternate" | "alternate-reverse".</summary>
        public string? direction;
        public string? easing;
    }

    /// <summary>Options of <c>element.animate(keyframes, options)</c> (anonymous objects / tsnet literals work too).</summary>
    public sealed class KeyframeAnimationOptions : EffectTiming
    {
        public string? id;
        public string? composite;
        public string? pseudoElement;
    }

    /// <summary><c>effect.getComputedTiming()</c>.</summary>
    public sealed class ComputedEffectTiming : EffectTiming
    {
        public double endTime, activeDuration;
        public double? localTime, progress, currentIteration;
    }

    /// <summary>A Web Animations keyframe (<c>{ opacity: 0, transform: 'scale(2)', offset: 0.3, easing: 'ease-in' }</c>):
    /// <see cref="offset"/> / <see cref="easing"/> / <see cref="composite"/> plus any camelCase CSS property through the
    /// indexer (<c>new Keyframe { ["opacity"] = 0.0, offset = 0.3 }</c>). Plain objects (anonymous types, dictionaries, tsnet
    /// literals) are accepted wherever a keyframe is.</summary>
    public class Keyframe : IJsObject, IEnumerable<KeyValuePair<string, object?>>
    {
        internal readonly List<KeyValuePair<string, object?>> _props = new();
        public double? offset;
        public string? easing;
        public string? composite;
        /// <summary>The computed offset (keyframes returned by <c>getKeyframes()</c>).</summary>
        public double? computedOffset;

        public object? this[string property]
        {
            get
            {
                foreach (var kv in _props)
                if (kv.Key == property)
                    return kv.Value;
                return null;
            }
            set
            {
                switch (property)
                {
                    case "offset":
                        offset = value == null || value is JsNull ? null : Js.Js.ToNumber(value);
                        return;
                    case "easing":
                        easing = value == null ? null : Js.Js.ToStr(value);
                        return;
                    case "composite":
                        composite = value == null ? null : Js.Js.ToStr(value);
                        return;
                    case "computedOffset":
                        computedOffset = value == null ? null : Js.Js.ToNumber(value);
                        return;
                }
                int i = _props.FindIndex(kv => kv.Key == property);
                if (i >= 0)
                    _props[i] = new(property, value);
                else
                    _props.Add(new(property, value));
            }
        }
        public void Add(string property, object? value) => this[property] = value;
        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => _props.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        string? IJsObject.__className => null;
        void IJsObject.__keys(List<string> into)
        {
            into.Add("offset");
            into.Add("easing");
            into.Add("composite");
            foreach (var kv in _props)
                into.Add(kv.Key);
            if (computedOffset != null)
                into.Add("computedOffset");
        }
        bool IJsObject.__tryGet(string key, out object? value)
        {
            switch (key)
            {
                case "offset":
                    value = offset is double o ? o : JsNull.Value;
                    return true;
                case "easing":
                    value = easing ?? "linear";
                    return true;
                case "composite":
                    value = composite ?? "auto";
                    return true;
                case "computedOffset":
                    value = computedOffset;
                    return computedOffset != null;
            }
            foreach (var kv in _props)
            if (kv.Key == key)
            {
                value = kv.Value;
                return true;
            }
            value = null;
            return false;
        }
        bool IJsObject.__trySet(string key, object? value)
        {
            this[key] = value;
            return true;
        }
    }

    /// <summary><c>AnimationEffect</c>: timing (<c>getTiming</c>, <c>getComputedTiming</c>, <c>updateTiming</c>).</summary>
    public class AnimationEffect
    {
        internal double _delay, _endDelay, _iterationStart, _iterations = 1, _duration;
        internal string _fill = "auto", _direction = "normal", _easing = "linear";
        internal Css.Timing _timing = Css.Timing.Linear;
        internal Animation? _animation;

        public EffectTiming getTiming() => new() { delay = _delay, endDelay = _endDelay, fill = _fill, iterationStart = _iterationStart, iterations = _iterations, duration = _duration, direction = _direction, easing = _easing };

        public ComputedEffectTiming getComputedTiming()
        {
            double? local = LocalTime;
            var c = Css.WebAnim.Compute(this, local, _animation?.playbackRate ?? 1);
            return new ComputedEffectTiming
            {
                delay = _delay,
                endDelay = _endDelay,
                fill = FillMode,
                iterationStart = _iterationStart,
                iterations = _iterations,
                duration = _duration,
                direction = _direction,
                easing = _easing,
                endTime = EndTime,
                activeDuration = ActiveDuration,
                localTime = local,
                progress = c.progress,
                currentIteration = c.iteration,
            };
        }

        /// <summary><c>effect.updateTiming({ duration, iterations, … })</c>.</summary>
        public void updateTiming(object? timing = null)
        {
            Apply(timing, validateOnly: true);
            Apply(timing, validateOnly: false);
            _animation?.TimingChanged();
        }

        internal double ActiveDuration => _iterations == 0 || _duration == 0 ? 0 : _duration * _iterations;
        /// <summary>Chrome keeps times in seconds: delay + active + endDelay rounds like (d/1000 + a/1000 + e/1000) × 1000.</summary>
        internal double EndTime => Math.Max((_delay / 1000 + ActiveDuration / 1000 + _endDelay / 1000) * 1000, 0);
        internal string FillMode => _fill == "auto" ? "none" : _fill;
        internal double? LocalTime => _animation?.currentTime;

        internal void Apply(object? o, bool validateOnly)
        {
            if (o == null || o is JsNull)
                return;
            if (o is double || o is int || o is float || o is long)
            {
                double d = Js.Js.ToNumber(o);
                if (double.IsNaN(d) || d < 0)
                    throw new JsError.TypeError("Failed to execute 'animate' on 'Element': duration must be non-negative or auto.");
                if (!validateOnly)
                    _duration = d;
                return;
            }
            object? Get(string n) => o is EffectTiming et ? n switch
            {
                "delay" => et.delay,
                "endDelay" => et.endDelay,
                "iterationStart" => et.iterationStart,
                "iterations" => et.iterations,
                "duration" => et.duration,
                "fill" => et.fill,
                "direction" => et.direction,
                "easing" => et.easing,
                _ => null,
            } : EventInitReader.Get(o, n) is var v && v is JsNull ? null : EventInitReader.Get(o, n);
            if (Get("delay") is { } dl)
            {
                var d = Js.Js.ToNumber(dl);
                if (!double.IsFinite(d))
                    throw new JsError.TypeError("delay must be finite.");
                if (!validateOnly)
                    _delay = d;
            }
            if (Get("endDelay") is { } ed)
            {
                var d = Js.Js.ToNumber(ed);
                if (!double.IsFinite(d))
                    throw new JsError.TypeError("endDelay must be finite.");
                if (!validateOnly)
                    _endDelay = d;
            }
            if (Get("iterationStart") is { } its)
            {
                var d = Js.Js.ToNumber(its);
                if (double.IsNaN(d) || d < 0 || double.IsInfinity(d))
                    throw new JsError.TypeError("iterationStart must be non-negative.");
                if (!validateOnly)
                    _iterationStart = d;
            }
            if (Get("iterations") is { } it)
            {
                var d = Js.Js.ToNumber(it);
                if (double.IsNaN(d) || d < 0)
                    throw new JsError.TypeError("iterationCount must be non-negative.");
                if (!validateOnly)
                    _iterations = d;
            }
            if (Get("duration") is { } du)
            {
                if (du is string s)
                {
                    if (s != "auto")
                        throw new JsError.TypeError($"duration must be non-negative or auto.");
                    if (!validateOnly)
                        _duration = 0;
                }
                else
                {
                    var d = Js.Js.ToNumber(du);
                    if (double.IsNaN(d) || d < 0)
                        throw new JsError.TypeError("Failed to execute 'animate' on 'Element': duration must be non-negative or auto.");
                    if (!validateOnly)
                        _duration = d;
                }
            }
            if (Get("fill") is { } fl)
            {
                var s = Js.Js.ToStr(fl);
                if (s is not ("none" or "forwards" or "backwards" or "both" or "auto"))
                    throw new JsError.TypeError($"The provided value '{s}' is not a valid enum value of type FillMode.");
                if (!validateOnly)
                    _fill = s;
            }
            if (Get("direction") is { } dr)
            {
                var s = Js.Js.ToStr(dr);
                if (s is not ("normal" or "reverse" or "alternate" or "alternate-reverse"))
                    throw new JsError.TypeError($"The provided value '{s}' is not a valid enum value of type PlaybackDirection.");
                if (!validateOnly)
                    _direction = s;
            }
            if (Get("easing") is { } es)
            {
                var s = Js.Js.ToStr(es).Trim();
                var tf = Css.WebAnim.ParseEasing(s) ?? throw new JsError.TypeError($"'{s}' is not a valid value for easing");
                if (!validateOnly)
                {
                    _easing = s;
                    _timing = tf;
                }
            }
        }
    }

    /// <summary><c>KeyframeEffect</c>: the keyframes of an animation and its target element.</summary>
    public sealed class KeyframeEffect : AnimationEffect
    {
        internal List<Css.WebKeyframe> _frames = new();
        internal Css.KeyframesRule? _rule;
        internal Css.RunningAnimation? _run;   // keyframe styles computed for the target (reuses the @keyframes machinery)

        public KeyframeEffect(Element? target, object? keyframes, object? options = null)
        {
            this.target = target;
            Apply(options, validateOnly: true);
            Apply(options, validateOnly: false);
            if (options != null && options is not (double or int or float or long))
            {
                if (EventInitReader.Get(options, "composite") is string c)
                    composite = c;
                if (EventInitReader.Get(options, "pseudoElement") is string pe)
                    pseudoElement = pe;
            }
            setKeyframes(keyframes);
        }

        public Element? target
        {
            get; set;
        }
        public string? pseudoElement
        {
            get; set;
        }
        /// <summary>"replace" (only replace is applied; "add" / "accumulate" are accepted and treated as replace).</summary>
        public string composite { get; set; } = "replace";

        /// <summary>The keyframes with their computed offsets, values as strings (like the browser).</summary>
        public JsArray<Keyframe> getKeyframes()
        {
            var r = new JsArray<Keyframe>();
            foreach (var f in _frames)
            {
                var k = new Keyframe { offset = f.Offset, easing = f.Easing, composite = f.Composite ?? "auto", computedOffset = f.Computed };
                foreach (var (name, value) in f.Props)
                    k[name] = value;
                r.push(k);
            }
            return r;
        }

        public void setKeyframes(object? keyframes)
        {
            _frames = Css.WebAnim.ProcessKeyframes(keyframes);
            _rule = null;
            _run = null;
            _animation?.TimingChanged();
        }
    }

    /// <summary><c>AnimationTimeline</c> / <c>document.timeline</c>: <c>currentTime</c> = the DOM clock (ms).</summary>
    public class AnimationTimeline
    {
        public double? currentTime => DOM.Now;
    }
    public sealed class DocumentTimeline : AnimationTimeline
    {
        internal static readonly DocumentTimeline Default = new();
        public DocumentTimeline(object? options = null)
        {
        }
    }

    /// <summary><c>finish</c> / <c>cancel</c> / <c>remove</c> events of an <see cref="Animation"/>.</summary>
    public sealed class AnimationPlaybackEvent : DomEvent
    {
        public double? currentTime
        {
            get;
        }
        public double? timelineTime
        {
            get;
        }
        public AnimationPlaybackEvent(string type, double? currentTime = null, double? timelineTime = null) : base(type) { this.currentTime = currentTime; this.timelineTime = timelineTime; }
    }

    /// <summary>
    /// A Web Animation (<c>element.animate(...)</c> or <c>new Animation(effect)</c>): <c>play</c> / <c>pause</c> /
    /// <c>cancel</c> / <c>finish</c> / <c>reverse</c> / <c>updatePlaybackRate</c>, <c>currentTime</c> / <c>startTime</c>
    /// (settable), <c>playState</c>, <c>pending</c>, <c>replaceState</c>, <c>onfinish</c> / <c>oncancel</c> / <c>onremove</c>,
    /// and the <c>ready</c> / <c>finished</c> promises (JS promises: <c>await anim.finished</c>, <c>.then(…)</c>).
    /// </summary>
    /// <summary>[dom-fixes] Not sealed: <see cref="CSSAnimation"/> / <see cref="CSSTransition"/> (what getAnimations() lists for
    /// CSS animations and transitions) override the timing members to drive the CSS animation engine.</summary>
    public class Animation : EventTarget
    {
        private static long _seq;
        internal readonly long Seq = _seq++;
        private AnimationEffect? _effect;
        internal double? _start, _hold, _prevCurrent;
        internal double _rate = 1;
        internal double? _pendingRate;
        internal bool _pendingPlay, _pendingPause;
        internal double _readyTime;
        private JsPromise<Animation> _ready, _finished;
        private bool _readyDone, _finishedDone, _finishQueued;
        internal string _replaceState = "active";

        public Animation(AnimationEffect? effect = null, AnimationTimeline? timeline = null)
        {
            _ready = NewPromise();
            _finished = NewPromise();
            _readyDone = true;
            _ready.Resolve(this);
            this.effect = effect;
            this.timeline = timeline ?? DocumentTimeline.Default;
        }
        private static JsPromise<Animation> NewPromise() => new();

        public string id { get; set; } = "";
        public AnimationTimeline? timeline
        {
            get; set;
        }
        public virtual AnimationEffect? effect
        {
            get => _effect;
            set
            {
                if (ReferenceEquals(_effect, value))
                    return;
                if (_effect != null)
                {
                    Css.WebAnim.Detach(this);
                    _effect._animation = null;
                }
                _effect = value;
                if (value != null)
                {
                    value._animation?.SetEffectNull();
                    value._animation = this;
                    if (PlayStateCore() != "idle")
                        Css.WebAnim.Attach(this);
                }
                UpdateFinishedState(false, false);
            }
        }
        private void SetEffectNull()
        {
            Css.WebAnim.Detach(this);
            _effect = null;
        }

        public JsPromise<Animation> ready => _ready;
        public JsPromise<Animation> finished => _finished;
        public string replaceState => _replaceState;
        public virtual bool pending => _pendingPlay || _pendingPause;
        public double playbackRate
        {
            get => _rate; set
            {
                _pendingRate = null;
                var prev = currentTime;
                _rate = value;
                if (prev != null)
                    currentTime = prev;
            }
        }
        public virtual string playState => PlayStateCore();

        public Delegate? onfinish
        {
            get => GetHandler("finish"); set => SetHandler("finish", value);
        }
        public Delegate? oncancel
        {
            get => GetHandler("cancel"); set => SetHandler("cancel", value);
        }
        public Delegate? onremove
        {
            get => GetHandler("remove"); set => SetHandler("remove", value);
        }

        internal double? TimelineTime => timeline?.currentTime;
        internal double EffectEnd => _effect?.EndTime ?? 0;

        /// <summary>The current time in ms (null when idle); setting it seeks.</summary>
        public virtual double? currentTime
        {
            get => CurrentTimeCore();
            set
            {
                if (value == null)
                {
                    if (CurrentTimeCore() != null)
                        throw new JsError.TypeError("currentTime may not be changed from resolved to unresolved");
                    return;
                }
                SilentlySetCurrentTime(value.Value);
                if (_pendingPause)
                {
                    _hold = value;
                    ApplyPendingRate();
                    _start = null;
                    _pendingPause = false;
                    ResolveReady();
                }
                UpdateFinishedState(true, false);
                Css.WebAnim.Restyle(this);
            }
        }

        /// <summary>The start time on the timeline (ms), null while paused / pending; setting it plays from there.</summary>
        public virtual double? startTime
        {
            get => _start;
            set
            {
                var tt = TimelineTime;
                if (tt == null)
                    _start = null;
                ApplyPendingRate();
                var prev = CurrentTimeCore();
                _start = value;
                if (value != null)
                {
                    if (_rate != 0)
                        _hold = null;
                }
                else
                    _hold = prev;
                if (_pendingPlay || _pendingPause)
                {
                    _pendingPlay = _pendingPause = false;
                    ResolveReady();
                }
                UpdateFinishedState(true, false);
                if (PlayStateCore() != "idle")
                    Css.WebAnim.Attach(this);
                Css.WebAnim.Restyle(this);
            }
        }

        internal double? CurrentTimeCore()
        {
            if (_hold != null)
                return _hold;
            if (TimelineTime is not double tt || _start is not double st)
                return null;
            return (tt - st) * _rate;
        }

        private string PlayStateCore()
        {
            var ct = CurrentTimeCore();
            if (ct == null && _start == null && !_pendingPlay && !_pendingPause)
                return "idle";
            if (_pendingPause || (_start == null && !_pendingPlay))
                return "paused";
            double rate = _pendingRate ?? _rate;   // the effective playback rate
            if (ct != null && ((rate > 0 && ct >= EffectEnd) || (rate < 0 && ct <= 0)))
                return "finished";
            return "running";
        }

        private void SilentlySetCurrentTime(double seek)
        {
            if (_hold != null || _start == null || TimelineTime == null || _rate == 0)
                _hold = seek;
            else
                _start = TimelineTime.Value - seek / _rate;
            if (TimelineTime == null)
                _start = null;
            _prevCurrent = null;
        }

        private void ApplyPendingRate()
        {
            if (_pendingRate is double r)
            {
                _rate = r;
                _pendingRate = null;
            }
        }

        private void ResolveReady()
        {
            if (!_readyDone)
            {
                _readyDone = true;
                _ready.Resolve(this);
            }
        }

        /// <summary>Play (or resume); a finished animation rewinds (auto-rewind).</summary>
        public virtual void play() => PlayCore(autoRewind: true);

        private void PlayCore(bool autoRewind)
        {
            bool abortedPause = _pendingPause, hasPendingReady = false;
            double? seek = null;
            double rate = _pendingRate ?? _rate;
            var ct = CurrentTimeCore();
            double end = EffectEnd;
            if (rate > 0 && autoRewind && (ct == null || ct < 0 || ct >= end))
                seek = 0;
            else if (rate < 0 && autoRewind && (ct == null || ct <= 0 || ct > end))
            {
                if (double.IsPositiveInfinity(end))
                    throw new DOMException("Cannot play reversed Animation with infinite target effect end.", "InvalidStateError");
                seek = end;
            }
            else if (rate == 0 && ct == null)
                seek = 0;
            if (seek != null)
            {
                _start = null;
                _hold = seek;
            }
            if (_hold != null)
                _start = null;
            if (_pendingPlay || _pendingPause)
            {
                _pendingPause = false;
                hasPendingReady = true;
            }
            if (_hold == null && seek == null && !abortedPause && _pendingRate == null)
                return;
            if (!hasPendingReady)
            {
                _ready = NewPromise();
                _readyDone = false;
            }
            _pendingPlay = true;
            _readyTime = TimelineTime ?? 0;
            UpdateFinishedState(false, false);
            Css.WebAnim.Attach(this);
            Css.WebAnim.Restyle(this);
        }

        public virtual void pause()
        {
            if (_pendingPause || PlayStateCore() == "paused")
                return;
            double? seek = null;
            if (CurrentTimeCore() == null)
            {
                if (_rate >= 0)
                    seek = 0;
                else
                {
                    if (double.IsPositiveInfinity(EffectEnd))
                        throw new DOMException("Cannot pause, Animation has infinite target effect end.", "InvalidStateError");
                    seek = EffectEnd;
                }
            }
            if (seek != null)
                _hold = seek;
            if (_pendingPlay)
                _pendingPlay = false;
            else
            {
                _ready = NewPromise();
                _readyDone = false;
            }
            _pendingPause = true;
            _readyTime = TimelineTime ?? 0;
            UpdateFinishedState(false, false);
            Css.WebAnim.Attach(this);
            Css.WebAnim.Restyle(this);
        }

        /// <summary>Jump to the end (or start, when reversed) and finish now.</summary>
        public virtual void finish()
        {
            double rate = _pendingRate ?? _rate;
            if (rate == 0 || (rate > 0 && double.IsPositiveInfinity(EffectEnd)))
                throw new DOMException("Failed to execute 'finish' on 'Animation': Cannot finish Animation with a playbackRate of 0 or an infinite target effect end.", "InvalidStateError");
            ApplyPendingRate();
            double limit = _rate > 0 ? EffectEnd : 0;
            SilentlySetCurrentTime(limit);
            if (_start == null && TimelineTime is double tt)
                _start = tt - limit / _rate;
            if (_pendingPause && _start != null)
            {
                _hold = null;
                _pendingPause = false;
                ResolveReady();
            }
            if (_pendingPlay && _start != null)
            {
                _pendingPlay = false;
                ResolveReady();
            }
            UpdateFinishedState(true, true);
            Css.WebAnim.Attach(this);
            Css.WebAnim.Restyle(this);
        }

        /// <summary>Stop and remove the effect; <c>finished</c> rejects with AbortError, <c>cancel</c> fires.</summary>
        public virtual void cancel()
        {
            if (PlayStateCore() != "idle")
            {
                if (_pendingPlay || _pendingPause)
                {
                    _pendingPlay = _pendingPause = false;
                    var r = _ready;
                    RejectHandled(r);
                    _ready = NewPromise();
                    _readyDone = true;
                    _ready.Resolve(this);
                }
                if (!_finishedDone)
                    RejectHandled(_finished);
                _finished = NewPromise();
                _finishedDone = false;
                _finishQueued = false;
                Css.WebAnim.QueueEvent(this, new AnimationPlaybackEvent("cancel", null, TimelineTime));
            }
            _hold = null;
            _start = null;
            Css.WebAnim.Detach(this);
            Css.WebAnim.Restyle(this);
        }
        private static void RejectHandled(JsPromise<Animation> p)
        {
            p._handled = true;
            p.Reject(new DOMException("The user aborted a request.", "AbortError"));
        }

        /// <summary>Play backwards from the current position.</summary>
        public void reverse()
        {
            if (TimelineTime == null)
                throw new DOMException("Cannot reverse an animation with no active timeline", "InvalidStateError");
            double orig = _pendingRate ?? _rate;
            _pendingRate = -orig;
            try
            {
                PlayCore(autoRewind: true);
            }
            catch { _pendingRate = orig == _rate ? null : orig; throw; }
        }

        /// <summary>Change the rate at the next frame without jumping.</summary>
        public void updatePlaybackRate(double rate)
        {
            _pendingRate = rate;
            var state = PlayStateCore();
            if (state is "idle" or "paused")
                ApplyPendingRate();
            else if (state == "finished")
            {
                var unconstrained = _start is double st && TimelineTime is double tt ? (tt - st) * _rate : (double?)null;
                ApplyPendingRate();
                if (_rate == 0)
                    _start = TimelineTime;
                else if (unconstrained is double u && TimelineTime is double tt2)
                    _start = tt2 - u / _rate;
                UpdateFinishedState(false, false);
            }
            else
                PlayCore(autoRewind: false);
        }

        /// <summary>Keep a replaced animation (not removed automatically).</summary>
        public void persist()
        {
            _replaceState = "persisted";
            Css.WebAnim.Attach(this);
        }

        /// <summary>Write the effect's current values into the target's inline style.</summary>
        public void commitStyles() => Css.WebAnim.CommitStyles(this);

        internal void TimingChanged()
        {
            UpdateFinishedState(false, false);
            Css.WebAnim.Restyle(this);
        }

        /// <summary>The spec's "update an animation's finished state".</summary>
        internal void UpdateFinishedState(bool didSeek, bool syncNotify)
        {
            double? unconstrained = didSeek ? CurrentTimeCore() : (_start is double st && TimelineTime is double tt ? (tt - st) * _rate : _hold);
            if (unconstrained is double u && _start != null && !_pendingPlay && !_pendingPause)
            {
                double end = EffectEnd;
                if (_rate > 0 && u >= end)
                    _hold = didSeek ? u : Math.Max(_prevCurrent ?? double.NegativeInfinity, end);
                else if (_rate < 0 && u <= 0)
                    _hold = didSeek ? u : Math.Min(_prevCurrent ?? double.PositiveInfinity, 0);
                else if (_rate != 0 && TimelineTime is double tt2 && _hold != null)
                {
                    if (didSeek)
                        _start = tt2 - _hold.Value / _rate;
                    _hold = null;
                }
            }
            _prevCurrent = CurrentTimeCore();
            bool fin = PlayStateCore() == "finished";
            if (fin && !_finishedDone)
            {
                if (syncNotify)
                {
                    _finishQueued = false;
                    FinishNotify();
                }
                else if (!_finishQueued)
                {
                    _finishQueued = true;
                    JsEventLoop.QueueMicrotask(() => { if (_finishQueued) { _finishQueued = false; FinishNotify(); } });
                }
            }
            if (!fin && _finishedDone)
            {
                _finished = NewPromise();
                _finishedDone = false;
            }
        }

        private void FinishNotify()
        {
            if (PlayStateCore() != "finished")
                return;
            _finishedDone = true;
            _finished.Resolve(this);
            Css.WebAnim.QueueEvent(this, new AnimationPlaybackEvent("finish", CurrentTimeCore(), TimelineTime));
        }

        /// <summary>Resolve pending play / pause at the frame's timeline time.</summary>
        internal void RunPendingTasks()
        {
            if (_pendingPlay)
            {
                double ready = _readyTime;
                if (_hold is double h)
                {
                    ApplyPendingRate();
                    _start = _rate == 0 ? ready : ready - h / _rate;
                    if (_rate != 0)
                        _hold = null;
                }
                else if (_start is double st && _pendingRate is double pr)
                {
                    var ct = (ready - st) * _rate;
                    ApplyPendingRate();
                    _start = _rate == 0 ? ready : ready - ct / pr;
                }
                _pendingPlay = false;
                ResolveReady();
                UpdateFinishedState(false, false);
            }
            if (_pendingPause)
            {
                if (_start is double st && _hold == null)
                    _hold = (_readyTime - st) * _rate;
                ApplyPendingRate();
                _start = null;
                _pendingPause = false;
                ResolveReady();
                UpdateFinishedState(false, false);
            }
        }
    }
}

namespace BdvEngine.Dom.Css
{
    /// <summary>One processed keyframe.</summary>
    internal sealed class WebKeyframe
    {
        public double? Offset;
        public double Computed;
        public string Easing = "linear";
        public Timing Timing = Timing.Linear;
        public string? Composite;
        public readonly List<(string name, string value)> Props = new();   // camelCase name, value text
    }

    /// <summary>Engine side of Web Animations: keyframe processing, the timing model, composition into the computed style,
    /// the per-frame update and events.</summary>
    internal static class WebAnim
    {
        private static readonly List<Animation> _live = new();
        private static readonly List<(Animation a, AnimationPlaybackEvent e)> _events = new();

        // ── keyframes ─────────────────────────────────────────────────────────────────────────

        internal static Timing? ParseEasing(string s)
        {
            if (s.Length == 0)
                return null;
            var t = StyleCompute.Tokens(s);
            int a = 0, b = t.Count;
            while (a < b && t[a].Type == Tk.Whitespace)
                a++;
            while (b > a && t[b - 1].Type == Tk.Whitespace)
                b--;
            if (a >= b)
                return null;
            return Timing.Parse(t, a, b);
        }

        private static IEnumerable<KeyValuePair<string, object?>> Members(object o)
        {
            switch (o)
            {
                case BdvEngine.Dom.Keyframe k:
                    if (k.offset != null)
                        yield return new("offset", k.offset);
                    if (k.easing != null)
                        yield return new("easing", k.easing);
                    if (k.composite != null)
                        yield return new("composite", k.composite);
                    foreach (var kv in k)
                        yield return kv;
                    yield break;
                case IDictionary<string, object?> d:
                    foreach (var kv in d)
                        yield return kv;
                    yield break;
                case IJsObject jo:
                    {
                        var keys = new List<string>();
                        JsKeys.Own(jo, keys);
                        foreach (var key in keys)
                        {
                            jo.__tryGet(key, out var v);
                            yield return new(key, v);
                        }
                        yield break;
                    }
                case IDictionary dict:
                    foreach (DictionaryEntry de in dict)
                        yield return new(Js.Js.ToStr(de.Key), de.Value);
                    yield break;
            }
            foreach (var p in o.GetType().GetProperties())
            if (p.CanRead && p.GetIndexParameters().Length == 0)
                yield return new(p.Name, p.GetValue(o));
            foreach (var f in o.GetType().GetFields())
                yield return new(f.Name, f.GetValue(o));
        }

        private static string ValueText(object? v) => v switch
        {
            null or JsNull => "",
            string s => s,
            double d => Js.Js.ToStr(d),
            _ => Js.Js.ToStr(v),
        };

        private static bool IsSequence(object o) => o is IJsArray || (o is IEnumerable && o is not string && o is not IDictionary && o is not IDictionary<string, object?> && o is not BdvEngine.Dom.Keyframe && o is not IJsObject);

        private static WebKeyframe FrameFrom(object o)
        {
            var f = new WebKeyframe();
            foreach (var (k, v) in Members(o))
            {
                switch (k)
                {
                    case "offset":
                        if (v == null || v is JsNull)
                            break;
                        var off = Js.Js.ToNumber(v);
                        if (double.IsNaN(off) || off < 0 || off > 1)
                            throw new JsError.TypeError("Offsets must be null or in the range [0,1].");
                        f.Offset = off;
                        break;
                    case "easing":
                        {
                            var s = ValueText(v).Trim();
                            f.Timing = ParseEasing(s) ?? throw new JsError.TypeError($"'{s}' is not a valid value for easing");
                            f.Easing = s;
                            break;
                        }
                    case "composite":
                        f.Composite = v == null || v is JsNull ? null : ValueText(v);
                        break;
                    case "computedOffset":
                        break;
                    default:
                        if (v != null)
                            f.Props.Add((k, ValueText(v)));
                        break;
                }
            }
            return f;
        }

        /// <summary>"process a keyframes argument" + "compute missing keyframe offsets".</summary>
        internal static List<WebKeyframe> ProcessKeyframes(object? keyframes)
        {
            var list = new List<WebKeyframe>();
            if (keyframes == null || keyframes is JsNull)
                return list;
            if (IsSequence(keyframes))
            {
                IEnumerable items = keyframes is IJsArray ja ? Enumerable.Range(0, ja.Count).Select(ja.GetBoxed) : (IEnumerable)keyframes;
                foreach (var it in items)
                if (it != null && it is not JsNull)
                    list.Add(FrameFrom(it));
                else
                    list.Add(new WebKeyframe());
                double last = double.NegativeInfinity;
                foreach (var f in list)
                    if (f.Offset is double o)
                    {
                        if (o < last)
                            throw new JsError.TypeError("Offsets must be monotonically non-decreasing.");
                        last = o;
                    }
            }
            else
            {
                // property-indexed: { opacity: [0, 1], transform: ['…', '…'], offset?: [...], easing?: '…' | [...] }
                var props = new List<(string name, List<object?> values)>();
                List<object?>? offsets = null, easings = null;
                object? composite = null;
                foreach (var (k, v) in Members(keyframes))
                {
                    var vals = v != null && IsSequence(v) ? (v is IJsArray va ? Enumerable.Range(0, va.Count).Select(va.GetBoxed).ToList() : ((IEnumerable)v).Cast<object?>().ToList()) : new List<object?> { v };
                    if (k == "offset")
                        offsets = vals;
                    else if (k == "easing")
                        easings = vals;
                    else if (k == "composite")
                        composite = v;
                    else
                        props.Add((k, vals));
                }
                var byOffset = new List<WebKeyframe>();
                foreach (var (name, vals) in props)
                {
                    int n = vals.Count;
                    for (int i = 0; i < n; i++)
                    {
                        double off = n == 1 ? 1 : i / (double)(n - 1);
                        var f = byOffset.FirstOrDefault(x => x.Computed == off);
                        if (f == null)
                        {
                            f = new WebKeyframe { Computed = off };
                            byOffset.Add(f);
                        }
                        if (vals[i] != null)
                            f.Props.Add((name, ValueText(vals[i])));
                    }
                }
                byOffset.Sort((a, b) => a.Computed.CompareTo(b.Computed));
                for (int i = 0; i < byOffset.Count; i++)
                {
                    if (offsets != null && i < offsets.Count && offsets[i] != null && offsets[i] is not JsNull)
                        byOffset[i].Offset = Js.Js.ToNumber(offsets[i]);
                    object? e = easings == null ? null : easings.Count == 0 ? null : easings[i % easings.Count];
                    if (e != null)
                    {
                        var s = ValueText(e).Trim();
                        byOffset[i].Timing = ParseEasing(s) ?? throw new JsError.TypeError($"'{s}' is not a valid value for easing");
                        byOffset[i].Easing = s;
                    }
                    if (composite != null)
                        byOffset[i].Composite = ValueText(composite);
                }
                list = byOffset;
            }
            // computed offsets
            int count = list.Count;
            for (int i = 0; i < count; i++)
                list[i].Computed = list[i].Offset ?? double.NaN;
            if (count > 1 && double.IsNaN(list[0].Computed))
                list[0].Computed = 0;
            if (count > 0 && double.IsNaN(list[^1].Computed))
                list[^1].Computed = 1;
            for (int i = 1; i < count; i++)
            {
                if (!double.IsNaN(list[i].Computed))
                    continue;
                int j = i;
                while (j < count && double.IsNaN(list[j].Computed))
                    j++;
                double a = list[i - 1].Computed, b = list[j].Computed;
                for (int k = i; k < j; k++)
                    list[k].Computed = a + (b - a) * (k - i + 1) / (j - i + 1);
                i = j;
            }
            return list;
        }

        // ── timing model ──────────────────────────────────────────────────────────────────────

        internal readonly struct Progress
        {
            public readonly double? progress, iteration;
            public readonly char phase;   // 'b' before, 'a' active, 'f' after, 'i' idle (no local time)
            public Progress(double? p, double? it, char ph)
            {
                progress = p;
                iteration = it;
                phase = ph;
            }
        }

        /// <summary>Iteration progress (before the effect easing) and current iteration at <paramref name="local"/>.</summary>
        internal static Progress Compute(AnimationEffect fx, double? local, double rate)
        {
            if (local is not double tms)
                return new Progress(null, null, 'i');
            // Chrome computes the timing model in seconds (doubles): rounding at step boundaries follows from that
            double t = tms / 1000, delay = fx._delay / 1000, durS = fx._duration / 1000;
            double active = fx._iterations == 0 || durS == 0 ? 0 : durS * fx._iterations;
            double end = Math.Max(delay + active + fx._endDelay / 1000, 0);
            double beforeBound = Math.Max(Math.Min(delay, end), 0), afterBound = Math.Max(Math.Min(delay + active, end), 0);
            // Blink compares times with a 1 µs tolerance (IsWithinAnimationTimeEpsilon)
            const double eps = 1e-6;
            char phase = t < beforeBound - eps || (rate < 0 && Math.Abs(t - beforeBound) <= eps) ? 'b'
                : t > afterBound + eps || (rate >= 0 && Math.Abs(t - afterBound) <= eps) ? 'f' : 'a';
            string fill = fx.FillMode;
            double? activeTime = phase switch
            {
                'b' => fill is "backwards" or "both" ? Math.Max(t - delay, 0) : null,
                'a' => t - delay,
                _ => fill is "forwards" or "both" ? Math.Max(Math.Min(t - delay, active), 0) : null,
            };
            if (activeTime is not double at)
                return new Progress(null, null, phase);
            double dur = durS, iters = fx._iterations, start = fx._iterationStart;
            double overall = dur == 0 ? (phase == 'b' ? start : start + iters) : at / dur + start;
            double simple = double.IsInfinity(overall) ? start % 1 : overall % 1;
            if (simple == 0 && (phase == 'a' || phase == 'f') && Math.Abs(at - active) <= eps && iters != 0 && overall != 0)
                simple = 1;
            double iteration = phase == 'f' && double.IsInfinity(iters) ? double.PositiveInfinity : simple == 1 ? Math.Floor(overall) - 1 : Math.Floor(overall);
            return new Progress(simple, iteration, phase);
        }

        /// <summary>Directed + eased progress, null when the effect is not in effect.</summary>
        internal static double? Transformed(AnimationEffect fx, Progress p)
        {
            if (p.progress is not double s)
                return null;
            double it = p.iteration ?? 0;
            bool forwards = fx._direction switch
            {
                "reverse" => false,
                "alternate" => double.IsInfinity(it) || ((long)it % 2) == 0,
                "alternate-reverse" => !(double.IsInfinity(it) || ((long)it % 2) == 0),
                _ => true,
            };
            double directed = forwards ? s : 1 - s;
            bool before = (p.phase == 'b' && forwards) || (p.phase == 'f' && !forwards);
            return Ease(fx._timing, directed, before);
        }

        /// <summary>A timing function in double precision (Chrome's gfx::CubicBezier solver; steps with the before flag of
        /// CSS Easing; linear() through the engine's evaluator).</summary>
        internal static double Ease(Timing tf, double x, bool before)
        {
            if (tf.Steps > 0)
            {
                int n = tf.Steps;
                string pos = tf.StepPos;
                double cur = Math.Floor(x * n);
                if (pos is "start" or "jump-start" or "jump-both")
                    cur += 1;
                if (before && (x * n) % 1 == 0)
                    cur -= 1;
                if (x >= 0 && cur < 0)
                    cur = 0;
                int jumps = pos switch
                {
                    "jump-none" => n - 1,
                    "jump-both" => n + 1,
                    _ => n
                };
                if (x <= 1 && cur > jumps)
                    cur = jumps;
                return jumps <= 0 ? 1 : cur / jumps;
            }
            if (tf.LinearPts != null)
                return tf.Apply((float)x);
            double x1 = tf.X1, y1 = tf.Y1, x2 = tf.X2, y2 = tf.Y2;
            if (x1 == y1 && x2 == y2)
                return x;
            if (x <= 0)
            {
                double g = x1 > 0 ? y1 / x1 : y1 == 0 && x2 > 0 ? y2 / x2 : 0;
                return g * x;
            }
            if (x >= 1)
            {
                double g = x2 < 1 ? (y2 - 1) / (x2 - 1) : x2 == 1 && x1 < 1 ? (y1 - 1) / (x1 - 1) : 0;
                return 1 + g * (x - 1);
            }
            double cx = 3 * x1, bx = 3 * (x2 - x1) - cx, ax = 1 - cx - bx;
            double cy = 3 * y1, by = 3 * (y2 - y1) - cy, ay = 1 - cy - by;
            double SampleX(double t) => ((ax * t + bx) * t + cx) * t;
            double SampleY(double t) => ((ay * t + by) * t + cy) * t;
            double SampleDX(double t) => (3 * ax * t + 2 * bx) * t + cx;
            const double eps = 1e-7;
            double t2 = x;
            for (int i = 0; i < 8; i++)
            {
                double x2v = SampleX(t2) - x;
                if (Math.Abs(x2v) < eps)
                    return SampleY(t2);
                double d2 = SampleDX(t2);
                if (Math.Abs(d2) < 1e-6)
                    break;
                t2 -= x2v / d2;
            }
            double t0 = 0, t1 = 1;
            t2 = x;
            while (t0 < t1)
            {
                double x2v = SampleX(t2);
                if (Math.Abs(x2v - x) < eps)
                    return SampleY(t2);
                if (x > x2v)
                    t0 = t2;
                else
                    t1 = t2;
                t2 = (t1 - t0) * 0.5 + t0;
                if (t1 - t0 < 1e-12)
                    break;
            }
            return SampleY(t2);
        }

        // ── registry / events / update ────────────────────────────────────────────────────────

        internal static void Attach(Animation a)
        {
            if (!_live.Contains(a))
                _live.Add(a);
            if (a.effect is KeyframeEffect { target: { } el })
            {
                var st = StyleEngine.St(el);
                st.Anim ??= new AnimState();
                if (!st.Anim.Web.Contains(a))
                {
                    st.Anim.Web.Add(a);
                    st.Anim.Web.Sort((x, y) => x.Seq.CompareTo(y.Seq));
                }
            }
            DOM.EnsureHooked();
        }

        internal static void Detach(Animation a)
        {
            _live.Remove(a);
            if (a.effect is KeyframeEffect { target: { } el } && el._st?.Anim is { } an)
            {
                an.Web.Remove(a);
                Restyle(a);
            }
        }

        internal static void Restyle(Animation a)
        {
            if (a.effect is KeyframeEffect { target: { } el })
            {
                if (el._connected)
                    StyleEngine.Mark(el, rematch: false, subtree: false);
            }
        }

        internal static void QueueEvent(Animation a, AnimationPlaybackEvent e)
        {
            _events.Add((a, e));
            DOM.EnsureHooked();
        }

        /// <summary>"update animations and send events" (each DOM tick, before animation-frame callbacks).</summary>
        internal static void Update()
        {
            if (_live.Count > 0)
            {
                foreach (var a in _live.ToArray())
                {
                    a.RunPendingTasks();
                    a.UpdateFinishedState(false, false);
                }
                JsEventLoop.RunMicrotasks();
                RemoveReplaced();
                // drop effects that no longer apply (finished without fill, removed)
                foreach (var a in _live.ToArray())
                {
                    if (a.replaceState == "removed" || !Relevant(a))
                    {
                        if (!InEffect(a) && a.playState != "running" && a.playState != "paused")
                            Unlink(a);
                    }
                }
            }
            if (_events.Count > 0)
            {
                var batch = _events.ToArray();
                _events.Clear();
                foreach (var (a, e) in batch)
                    a.dispatchEvent(e);
                JsEventLoop.RunMicrotasks();
            }
        }

        private static void Unlink(Animation a)
        {
            _live.Remove(a);
            if (a.effect is KeyframeEffect { target: { } el } && el._st?.Anim is { } an && an.Web.Remove(a))
                Restyle(a);
        }

        internal static bool InEffect(Animation a)
        {
            if (a.replaceState == "removed" || a.effect == null)
                return false;
            var p = Compute(a.effect, a.currentTime, a.playbackRate);
            return p.progress != null;
        }

        /// <summary>Current or in effect (what getAnimations() returns).</summary>
        internal static bool Relevant(Animation a)
        {
            if (a.effect == null || a.replaceState == "removed")
                return false;
            var state = a.playState;
            if (state == "idle")
                return false;
            var p = Compute(a.effect, a.currentTime, a.playbackRate);
            bool current = p.phase == 'a' || (a.playbackRate > 0 && p.phase == 'b') || (a.playbackRate < 0 && p.phase == 'f') || (state == "paused" || a.pending) && p.phase != 'f';
            return current || p.progress != null;
        }

        private static void RemoveReplaced()
        {
            var byTarget = new Dictionary<Element, List<Animation>>();
            foreach (var a in _live)
                if (a.effect is KeyframeEffect { target: { } el } && a.replaceState == "active" && a.playState == "finished" && a.effect.FillMode is "forwards" or "both" && InEffect(a))
                {
                    if (!byTarget.TryGetValue(el, out var l))
                        byTarget[el] = l = new();
                    l.Add(a);
                }
            foreach (var (el, list) in byTarget)
            {
                if (list.Count < 2)
                    continue;
                list.Sort((x, y) => x.Seq.CompareTo(y.Seq));
                for (int i = 0; i < list.Count - 1; i++)
                {
                    var props = Targets(list[i]);
                    var later = new HashSet<string>();
                    for (int j = i + 1; j < list.Count; j++)
                        later.UnionWith(Targets(list[j]));
                    if (props.Count > 0 && props.All(later.Contains))
                    {
                        list[i]._replaceState = "removed";
                        QueueEvent(list[i], new AnimationPlaybackEvent("remove", list[i].currentTime, list[i].timeline?.currentTime));
                        Restyle(list[i]);
                    }
                }
            }
        }

        private static HashSet<string> Targets(Animation a)
        {
            var s = new HashSet<string>();
            if (a.effect is KeyframeEffect fx)
            foreach (var f in fx._frames)
            foreach (var (n, _) in f.Props)
                s.Add(Props.Canonical(Props.FromCamel(n)));
            return s;
        }

        /// <summary><c>element.getAnimations()</c> (Web Animations only; CSS animations / transitions are not listed).</summary>
        internal static List<Animation> For(Element? el, bool subtree)
        {
            var r = new List<Animation>();
            foreach (var a in _live)
            {
                if (!Relevant(a))
                    continue;
                if (a.effect is not KeyframeEffect { target: { } t })
                    continue;
                if (el == null || t == el || (subtree && IsInclusiveDescendant(t, el)))
                    r.Add(a);
            }
            r.Sort((x, y) => x.Seq.CompareTo(y.Seq));
            return r;
        }
        private static bool IsInclusiveDescendant(Node n, Node root)
        {
            for (Node? x = n; x != null; x = x._parent)
            if (x == root)
                return true;
            return false;
        }

        // ── composition ───────────────────────────────────────────────────────────────────────

        private static KeyframesRule RuleFor(KeyframeEffect fx)
        {
            if (fx._rule != null)
                return fx._rule;
            var rule = new KeyframesRule { Name = "" };
            foreach (var f in fx._frames)
            {
                var decls = new List<Declaration>();
                foreach (var (n, v) in f.Props)
                {
                    var name = n.StartsWith("--") ? n : Props.FromCamel(n);
                    if (v.Length == 0)
                        continue;
                    Shorthand.Expand(name, v, false, decls);
                }
                rule.Frames.Add(new Keyframe { Offsets = new[] { (float)f.Computed }, Decls = decls.Where(d => !d.IsCustom).ToArray(), TimingFunction = f.Easing });
            }
            return fx._rule = rule;
        }

        /// <summary>Apply one Web Animation's current value over <paramref name="cs"/>; false when it has no effect now.</summary>
        internal static bool Apply(Element e, ElementState st, Animation a, ComputedStyle cs)
        {
            if (a.effect is not KeyframeEffect fx || a.replaceState == "removed")
                return false;
            var p = Compute(fx, a.currentTime, a.playbackRate);
            if (Transformed(fx, p) is not double x)
                return false;
            var rule = RuleFor(fx);
            if (rule.Frames.Count == 0)
                return false;
            var run = fx._run ??= new RunningAnimation { Name = "", Rule = rule, Def = new AnimationDef() };
            if (!ReferenceEquals(run.Rule, rule))
            {
                run.Rule = rule;
                run.Frames = null;
            }
            Animations.EnsureFramesFor(e, st, run);
            var frames = run.Frames!;
            var props = new HashSet<P>();
            foreach (var f in frames)
                props.UnionWith(f.props);
            var keys = new List<(float off, object? v, Timing? tf)>(frames.Count + 2);
            foreach (var pid in props)
            {
                keys.Clear();
                foreach (var f in frames)
                if (f.props.Contains(pid))
                    keys.Add((f.offset, Animations.Get(f.style, pid), f.timing));
                var under = Animations.Get(cs, pid);
                if (keys[0].off != 0)
                    keys.Insert(0, (0f, under, null));
                if (keys[^1].off != 1)
                    keys.Add((1f, under, null));
                object? value;
                int n = keys.Count;
                if (x < 0 && keys.Count(k => k.off == 0) > 1)
                    value = keys[0].v;
                else if (x >= 1 && keys.Count(k => k.off == 1) > 1)
                    value = keys[^1].v;
                else
                {
                    int si = -1;
                    for (int i = 0; i < n; i++)
                    if (keys[i].off <= x && keys[i].off < 1)
                        si = i;
                    if (si < 0)
                    {
                        for (int i = 0; i < n; i++)
                        if (keys[i].off == 0)
                            si = i;
                        if (si < 0)
                            si = 0;
                    }
                    int ei = Math.Min(si + 1, n - 1);
                    var s0 = keys[si];
                    var e0 = keys[ei];
                    double span = e0.off - s0.off;
                    double local = span == 0 ? 0 : (x - s0.off) / span;
                    float tl = (float)(s0.tf != null ? Ease(s0.tf, local, false) : local);
                    value = Animations.Lerp(pid, s0.v, e0.v, tl);
                }
                if (value != null)
                    Animations.Set(cs, pid, value);
            }
            return true;
        }

        /// <summary><c>animation.commitStyles()</c>: the effect's current values into the inline style.</summary>
        internal static void CommitStyles(Animation a)
        {
            if (a.effect is not KeyframeEffect { target: HTMLElement el } fx)
                return;
            Layout.LayoutEngine.Flush(el.OwnerDocOrSelf());
            var cs = CSSStyleDeclaration.Computed(el, null);
            foreach (var name in Targets(a))
                el.style.setProperty(name, cs.getPropertyValue(name));
        }
    }
}
