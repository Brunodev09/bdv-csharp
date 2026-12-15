// [dom-fixes] CSSAnimation / CSSTransition: the Animation objects document.getAnimations() / el.getAnimations() list for CSS
// @keyframes animations and transitions (CSS Animations 2 / CSS Transitions 2), bound to the running CSS animation engine
// (Css/Animations.cs) — reading currentTime / startTime / playState reflects the CSS animation, pause() / play() /
// currentTime = … / finish() / cancel() drive it (pause() and play() then override animation-play-state, like Chrome).
using BdvEngine.Dom.Css;

namespace BdvEngine.Dom
{
    /// <summary>A CSS <c>@keyframes</c> animation as a Web Animation (<c>animationName</c>; the effect's target and timing are
    /// the element's and its <c>animation-*</c> values).</summary>
    public sealed class CSSAnimation : Animation
    {
        internal readonly Element _target;
        internal readonly RunningAnimation _run;
        private readonly KeyframeEffect _fx;

        internal CSSAnimation(Element target, RunningAnimation run) : base(null, DocumentTimeline.Default)
        {
            _target = target;
            _run = run;
            var d = run.Def;
            _fx = new KeyframeEffect(target, null, new EffectTiming
            {
                duration = (double)d.DurationMs,
                delay = d.DelayMs,
                iterations = d.Iterations,
                direction = d.Direction,
                fill = d.FillMode,
            });
            _fx._animation = this;
        }

        public string animationName => _run.Name;
        public override AnimationEffect? effect
        {
            get => _fx; set
            {
            }
        }

        private double End => _run.Def.DelayMs + (double.IsInfinity(_run.Def.Iterations) ? double.PositiveInfinity : _run.Def.DurationMs * _run.Def.Iterations);

        public override double? currentTime
        {
            get
            {
                if (_run.Cancelled || double.IsNaN(_run.StartMs))
                    return null;
                double t = (_run.PausedAt >= 0 ? _run.PausedAt : DOM.Now) - _run.StartMs;
                return _run.Finished ? Math.Min(t, End) : t;
            }
            set
            {
                if (value is not double t || _run.Cancelled)
                    return;
                if (double.IsNaN(_run.StartMs))
                    _run.StartMs = DOM.Now;
                if (_run.PausedAt >= 0)
                    _run.StartMs = _run.PausedAt - t;
                else
                    _run.StartMs = DOM.Now - t;
                _run.Finished = false;
                _run.Frames = null;
                Touch();
            }
        }

        public override double? startTime => _run.Cancelled || double.IsNaN(_run.StartMs) || _run.PausedAt >= 0 ? null : _run.StartMs;

        public override string playState => _run.Cancelled ? "idle" : _run.Finished || (currentTime is double c && c >= End) ? "finished" : _run.PausedAt >= 0 ? "paused" : "running";
        public override bool pending => false;

        public override void pause()
        {
            if (_run.Cancelled)
                return;
            if (_run.PausedAt < 0)
                _run.PausedAt = DOM.Now;
            _run.Pinned = true;   // overrides animation-play-state until play()
            Touch();
        }

        public override void play()
        {
            if (_run.Cancelled)
            {
                _run.Cancelled = false;
                _run.StartMs = DOM.Now;
                _run.PausedAt = -1;
                _run.Finished = false;
            }
            else if (_run.PausedAt >= 0)
            {
                _run.StartMs += DOM.Now - _run.PausedAt;
                _run.PausedAt = -1;
            }
            else if (_run.Finished)
            {
                _run.StartMs = DOM.Now;
                _run.Finished = false;
            }
            _run.Pinned = true;
            Touch();
        }

        public override void finish()
        {
            if (double.IsInfinity(End))
                throw new DOMException("Failed to execute 'finish' on 'Animation': Cannot finish Animation with an infinite target effect end.", "InvalidStateError");
            currentTime = End;
        }

        public override void cancel()
        {
            if (_run.Cancelled)
                return;
            _run.Cancelled = true;
            _run.Pinned = true;
            Touch();
            dispatchEvent(new AnimationPlaybackEvent("cancel", null, DOM.Now) { isTrusted = true });
        }

        private void Touch()
        {
            if (_target._connected)
            {
                StyleEngine.Mark(_target, rematch: false, subtree: false);
                Animations.Wake(_target);
            }
        }
    }

    /// <summary>A CSS transition as a Web Animation (<c>transitionProperty</c>; the effect: the element, the transition's
    /// duration / delay).</summary>
    public sealed class CSSTransition : Animation
    {
        internal readonly Element _target;
        internal readonly RunningTransition _tr;
        private readonly string _prop;
        private readonly KeyframeEffect _fx;

        internal CSSTransition(Element target, string property, RunningTransition tr) : base(null, DocumentTimeline.Default)
        {
            _target = target;
            _tr = tr;
            _prop = property;
            _fx = new KeyframeEffect(target, null, new EffectTiming { duration = (double)tr.DurationMs, delay = tr.DelayMs, fill = "backwards" });
            _fx._animation = this;
        }

        public string transitionProperty => _prop;
        public override AnimationEffect? effect
        {
            get => _fx; set
            {
            }
        }
        private bool Live => _target._st?.Anim?.Transitions.ContainsValue(_tr) == true;

        public override double? currentTime
        {
            get => Live ? (_tr.PausedAt >= 0 ? _tr.PausedAt : DOM.Now) - _tr.StartMs : null;
            set
            {
                if (value is not double t || !Live)
                    return;
                if (_tr.PausedAt >= 0)
                    _tr.StartMs = _tr.PausedAt - t;
                else
                    _tr.StartMs = DOM.Now - t;
                Touch();
            }
        }
        public override double? startTime => Live && _tr.PausedAt < 0 ? _tr.StartMs : null;
        public override string playState => !Live ? "idle" : _tr.PausedAt >= 0 ? "paused" : "running";
        public override bool pending => false;
        public override void pause()
        {
            if (Live && _tr.PausedAt < 0)
            {
                _tr.PausedAt = DOM.Now;
                Touch();
            }
        }
        public override void play()
        {
            if (Live && _tr.PausedAt >= 0)
            {
                _tr.StartMs += DOM.Now - _tr.PausedAt;
                _tr.PausedAt = -1;
                Touch();
            }
        }
        public override void finish() => currentTime = _tr.DelayMs + _tr.DurationMs;
        public override void cancel()
        {
            if (!Live)
                return;
            var trs = _target._st!.Anim!.Transitions;
            foreach (var kv in trs.ToList())
            if (ReferenceEquals(kv.Value, _tr))
                trs.Remove(kv.Key);
            Touch();
            dispatchEvent(new AnimationPlaybackEvent("cancel", null, DOM.Now) { isTrusted = true });
        }

        private void Touch()
        {
            if (_target._connected)
            {
                StyleEngine.Mark(_target, rematch: false, subtree: false);
                Animations.Wake(_target);
            }
        }
    }
}

namespace BdvEngine.Dom.Css
{
    internal static class CssAnimationObjects
    {
        /// <summary>The CSS transitions and animations of <paramref name="el"/> (with <paramref name="subtree"/>, of it and its
        /// descendants; null = the document) that are running, paused or filling, in composite order (Chrome): every
        /// transition first (tree order), then every animation (tree order, animation-name order).</summary>
        internal static List<Animation> For(Document doc, Element? el, bool subtree)
        {
            var transitions = new List<Animation>();
            var anims = new List<Animation>();
            IEnumerable<Node> nodes = el == null ? DOM.Walk(doc) : subtree ? DOM.Walk(el) : new Node[] { el };
            foreach (var n in nodes)
            {
                if (n is not Element e || e._st?.Anim is not { } st)
                    continue;
                foreach (var (p, tr) in st.Transitions)
                    transitions.Add(tr.Obj ??= new CSSTransition(e, Props.NameOf(p), tr));
                foreach (var run in st.Animations)
                {
                    if (run.Cancelled || double.IsNaN(run.StartMs))
                        continue;
                    if (run.Finished)
                        continue;   // no longer in effect (no forwards fill)
                    anims.Add(run.Obj ??= new CSSAnimation(e, run));
                }
            }
            transitions.AddRange(anims);
            return transitions;
        }
    }
}
