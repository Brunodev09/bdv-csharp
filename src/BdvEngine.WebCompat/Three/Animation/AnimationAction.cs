namespace BdvEngine.Three;

/// <summary>
/// three.js <c>AnimationAction</c>: schedules the playback of an <see cref="AnimationClip"/> on an
/// <see cref="AnimationMixer"/> (looping, weights, fades, time warps). Create with <see cref="AnimationMixer.clipAction(AnimationClip, Object3D?, int?)"/>.
/// </summary>
public class AnimationAction
{
    internal readonly AnimationMixer _mixer;
    internal readonly AnimationClip _clip;
    internal readonly Object3D? _localRoot;
    /// <summary>NormalAnimationBlendMode or AdditiveAnimationBlendMode.</summary>
    public int blendMode;

    internal readonly InterpolantSettings _interpolantSettings;
    internal readonly Interpolant[] _interpolants; // bound by the mixer
    internal readonly PropertyMixer?[] _propertyBindings; // inside: PropertyMixer (managed by the mixer)

    internal int? _cacheIndex; // for the memory manager
    internal int? _byClipCacheIndex; // for the memory manager

    internal Interpolant? _timeScaleInterpolant;
    internal Interpolant? _weightInterpolant;
    internal double? _restoreTimeScale;

    /// <summary>LoopOnce, LoopRepeat (default) or LoopPingPong.</summary>
    public int loop = THREE.LoopRepeat;
    internal double _loopCount = -1;

    // global mixer time when the action is to be started; it's set back to null upon start of the action
    internal double? _startTime;

    /// <summary>Local time of the action (seconds, starting at 0); scaled by <see cref="timeScale"/>.</summary>
    public double time = 0;
    public double timeScale = 1;
    internal double _effectiveTimeScale = 1;
    public double weight = 1;
    internal double _effectiveWeight = 1;

    /// <summary>Number of repetitions of the clip (infinite by default); no effect with LoopOnce.</summary>
    public double repetitions = double.PositiveInfinity;
    /// <summary>true → effective time scale 0 (the action is paused).</summary>
    public bool paused = false;
    /// <summary>false → effective weight 0 (the action is disabled).</summary>
    public bool enabled = true;
    /// <summary>true → the last frame is held when the action finishes (paused instead of disabled).</summary>
    public bool clampWhenFinished = false;
    public bool zeroSlopeAtStart = true; // for smooth interpolation w/o separate clips for start, loop and end
    public bool zeroSlopeAtEnd = true; // for smooth interpolation w/o separate clips for start, loop and end

    public AnimationAction(AnimationMixer mixer, AnimationClip clip, Object3D? localRoot = null, int? blendMode = null)
    {
        _mixer = mixer;
        _clip = clip;
        _localRoot = localRoot;
        this.blendMode = blendMode ?? clip.blendMode;

        var tracks = clip.tracks;
        int nTracks = tracks.Count;
        var interpolants = new Interpolant[nTracks];

        var interpolantSettings = new InterpolantSettings { endingStart = THREE.ZeroCurvatureEnding, endingEnd = THREE.ZeroCurvatureEnding };

        for (int i = 0; i != nTracks; ++i)
        {
            var interpolant = tracks[i].createInterpolant(null);
            interpolants[i] = interpolant;
            interpolant.settings = interpolantSettings;
        }

        _interpolantSettings = interpolantSettings;
        _interpolants = interpolants; // bound by the mixer
        // inside: PropertyMixer (managed by the mixer)
        _propertyBindings = new PropertyMixer?[nTracks];
    }

    // State & Scheduling

    /// <summary>Activates the action in the mixer (does not reset it; see <see cref="reset"/>).</summary>
    public AnimationAction play()
    {
        _mixer._activateAction(this);
        return this;
    }

    /// <summary>Deactivates the action and resets it.</summary>
    public AnimationAction stop()
    {
        _mixer._deactivateAction(this);
        return reset();
    }

    /// <summary>Resets time, loop count, scheduling, fading and warping (paused = false, enabled = true).</summary>
    public AnimationAction reset()
    {
        paused = false;
        enabled = true;
        time = 0; // restart clip
        _loopCount = -1; // forget previous loops
        _startTime = null; // forget scheduling
        return stopFading().stopWarping();
    }

    /// <summary>Whether the action is currently running (enabled, not paused, non-zero time scale, started, active).</summary>
    public bool isRunning() => enabled && !paused && timeScale != 0 && _startTime == null && _mixer._isActiveAction(this);

    /// <summary>Whether the action is activated in the mixer (returns true also when not running yet).</summary>
    public bool isScheduled() => _mixer._isActiveAction(this);

    /// <summary>Defers starting the action until the mixer's time reaches <paramref name="time"/>.</summary>
    public AnimationAction startAt(double time)
    {
        _startTime = time;
        return this;
    }

    /// <summary>Sets the loop mode and repetitions (three leaves <c>repetitions</c> undefined when omitted, which
    /// behaves like the infinite default).</summary>
    public AnimationAction setLoop(int mode, double repetitions = double.PositiveInfinity)
    {
        loop = mode;
        this.repetitions = repetitions;
        return this;
    }

    // Weight

    /// <summary>Sets the weight and stops any scheduled fading (the effective weight is 0 when disabled).</summary>
    public AnimationAction setEffectiveWeight(double weight)
    {
        this.weight = weight;
        // note: same logic as when updated at runtime
        _effectiveWeight = enabled ? weight : 0;
        return stopFading();
    }

    /// <summary>The weight resulting from fading and enabling.</summary>
    public double getEffectiveWeight() => _effectiveWeight;

    /// <summary>Fades the weight from 0 to 1 over <paramref name="duration"/> seconds.</summary>
    public AnimationAction fadeIn(double duration) => _scheduleFading(duration, 0, 1);

    /// <summary>Fades the weight from 1 to 0 over <paramref name="duration"/> seconds.</summary>
    public AnimationAction fadeOut(double duration) => _scheduleFading(duration, 1, 0);

    /// <summary>Fades this action in and <paramref name="fadeOutAction"/> out; <paramref name="warp"/> also warps the
    /// time scales so the clip durations match during the transition.</summary>
    public AnimationAction crossFadeFrom(AnimationAction fadeOutAction, double duration, bool warp = false)
    {
        fadeOutAction.fadeOut(duration);
        fadeIn(duration);

        if (warp)
        {
            double fadeInDuration = _clip.duration, fadeOutDuration = fadeOutAction._clip.duration,
                startEndRatio = fadeOutDuration / fadeInDuration, endStartRatio = fadeInDuration / fadeOutDuration;

            fadeOutAction._restoreTimeScale = fadeOutAction.timeScale;
            _restoreTimeScale = timeScale;

            fadeOutAction.warp(1.0, startEndRatio, duration);
            this.warp(endStartRatio, 1.0, duration);
        }

        return this;
    }

    /// <summary>Fades this action out and <paramref name="fadeInAction"/> in (see <see cref="crossFadeFrom"/>).</summary>
    public AnimationAction crossFadeTo(AnimationAction fadeInAction, double duration, bool warp = false) => fadeInAction.crossFadeFrom(this, duration, warp);

    /// <summary>Stops any scheduled fading.</summary>
    public AnimationAction stopFading()
    {
        var weightInterpolant = _weightInterpolant;
        if (weightInterpolant != null)
        {
            _weightInterpolant = null;
            _mixer._takeBackControlInterpolant(weightInterpolant);
        }
        return this;
    }

    // Time Scale Control

    /// <summary>Sets the time scale and stops any scheduled warping (the effective time scale is 0 when paused).</summary>
    public AnimationAction setEffectiveTimeScale(double timeScale)
    {
        this.timeScale = timeScale;
        _effectiveTimeScale = paused ? 0 : timeScale;
        return stopWarping();
    }

    /// <summary>The time scale resulting from warping and pausing.</summary>
    public double getEffectiveTimeScale() => _effectiveTimeScale;

    /// <summary>Sets the time scale so that one loop takes <paramref name="duration"/> seconds.</summary>
    public AnimationAction setDuration(double duration)
    {
        timeScale = _clip.duration / duration;
        return stopWarping();
    }

    /// <summary>Copies time and time scale of <paramref name="action"/>.</summary>
    public AnimationAction syncWith(AnimationAction action)
    {
        time = action.time;
        timeScale = action.timeScale;
        return stopWarping();
    }

    /// <summary>Decelerates the action to a halt over <paramref name="duration"/> seconds.</summary>
    public AnimationAction halt(double duration) => warp(_effectiveTimeScale, 0, duration);

    /// <summary>Changes the time scale from <paramref name="startTimeScale"/> to <paramref name="endTimeScale"/> over
    /// <paramref name="duration"/> seconds.</summary>
    public AnimationAction warp(double startTimeScale, double endTimeScale, double duration)
    {
        var mixer = _mixer;
        double now = mixer.time, ts = timeScale;
        var interpolant = _timeScaleInterpolant;
        if (interpolant == null)
        {
            interpolant = mixer._lendControlInterpolant();
            _timeScaleInterpolant = interpolant;
        }
        var times = interpolant.parameterPositions;
        var values = interpolant.sampleValues;
        times[0] = now;
        times[1] = now + duration;
        values[0] = startTimeScale / ts;
        values[1] = endTimeScale / ts;
        return this;
    }

    /// <summary>Stops any scheduled warping.</summary>
    public AnimationAction stopWarping()
    {
        var timeScaleInterpolant = _timeScaleInterpolant;
        if (timeScaleInterpolant != null)
        {
            _timeScaleInterpolant = null;
            _mixer._takeBackControlInterpolant(timeScaleInterpolant);
        }
        _restoreTimeScale = null;
        return this;
    }

    // Object Accessors

    public AnimationMixer getMixer() => _mixer;
    public AnimationClip getClip() => _clip;
    public Object3D getRoot() => _localRoot ?? _mixer._root;

    // Interna

    internal void _update(double time, double deltaTime, double timeDirection, int accuIndex)
    {
        // called by the mixer
        if (!enabled)
        {
            // call ._updateWeight() to update ._effectiveWeight
            _updateWeight(time);
            return;
        }

        var startTime = _startTime;
        if (startTime != null)
        {
            // check for scheduled start of action
            double timeRunning = (time - startTime.Value) * timeDirection;
            if (timeRunning < 0 || timeDirection == 0)
            {
                deltaTime = 0;
            }
            else
            {
                _startTime = null; // unschedule
                deltaTime = timeDirection * timeRunning;
            }
        }

        // apply time scale and advance time
        deltaTime *= _updateTimeScale(time);
        double clipTime = _updateTime(deltaTime);

        // note: _updateTime may disable the action resulting in an effective weight of 0
        double w = _updateWeight(time);

        if (w > 0)
        {
            var interpolants = _interpolants;
            var propertyMixers = _propertyBindings;
            switch (blendMode)
            {
                case THREE.AdditiveAnimationBlendMode:
                    for (int j = 0, m = interpolants.Length; j != m; ++j)
                    {
                        interpolants[j].evaluate(clipTime);
                        propertyMixers[j]!.accumulateAdditive(w);
                    }
                    break;
                case THREE.NormalAnimationBlendMode:
                default:
                    for (int j = 0, m = interpolants.Length; j != m; ++j)
                    {
                        interpolants[j].evaluate(clipTime);
                        propertyMixers[j]!.accumulate(accuIndex, w);
                    }
                    break;
            }
        }
    }

    internal double _updateWeight(double time)
    {
        double w = 0;
        if (enabled)
        {
            w = weight;
            var interpolant = _weightInterpolant;
            if (interpolant != null)
            {
                double interpolantValue = interpolant.evaluate(time)[0];
                w *= interpolantValue;
                if (time > interpolant.parameterPositions[1])
                {
                    stopFading();
                    if (interpolantValue == 0)
                    {
                        // faded out, disable
                        enabled = false;
                    }
                }
            }
        }
        _effectiveWeight = w;
        return w;
    }

    internal double _updateTimeScale(double time)
    {
        double ts = 0;
        if (!paused)
        {
            ts = timeScale;
            var interpolant = _timeScaleInterpolant;
            if (interpolant != null)
            {
                double interpolantValue = interpolant.evaluate(time)[0];
                ts *= interpolantValue;
                if (time > interpolant.parameterPositions[1])
                {
                    if (ts == 0)
                    {
                        // motion has halted, pause
                        paused = true;
                    }
                    else
                    {
                        if (_restoreTimeScale != null)
                            ts = _restoreTimeScale.Value;
                        // warp done - apply final time scale
                        timeScale = ts;
                    }
                    stopWarping();
                }
            }
        }
        _effectiveTimeScale = ts;
        return ts;
    }

    internal double _updateTime(double deltaTime)
    {
        double duration = _clip.duration;
        int loopMode = loop;
        double t = time + deltaTime;
        double loopCount = _loopCount;
        bool pingPong = loopMode == THREE.LoopPingPong;

        if (deltaTime == 0)
        {
            if (loopCount == -1)
                return t;
            return (pingPong && (ToInt32(loopCount) & 1) == 1) ? duration - t : t;
        }

        if (loopMode == THREE.LoopOnce)
        {
            if (loopCount == -1)
            {
                // just started
                _loopCount = 0;
                _setEndings(true, true, false);
            }

            // handle_stop:
            if (t >= duration)
                t = duration;
            else if (t < 0)
                t = 0;
            else
            {
                time = t;
                return t;
            }

            if (clampWhenFinished)
                paused = true;
            else
                enabled = false;

            time = t;
            _mixer.dispatchEvent(new Event("finished") { action = this, direction = deltaTime < 0 ? -1 : 1 });
        }
        else
        {
            // repetitive Repeat or PingPong
            if (loopCount == -1)
            {
                // just started
                if (deltaTime >= 0)
                {
                    loopCount = 0;
                    _setEndings(true, repetitions == 0, pingPong);
                }
                else
                {
                    // when looping in reverse direction, the initial transition through zero counts as a repetition,
                    // so leave loopCount at -1
                    _setEndings(repetitions == 0, true, pingPong);
                }
            }

            if (t >= duration || t < 0)
            {
                // wrap around
                double loopDelta = Math.Floor(t / duration); // signed
                t -= duration * loopDelta;
                loopCount += Math.Abs(loopDelta);
                double pending = repetitions - loopCount;

                if (pending <= 0)
                {
                    // have to stop (switch state, clamp time, fire event)
                    if (clampWhenFinished)
                        paused = true;
                    else
                        enabled = false;

                    t = deltaTime > 0 ? duration : 0;
                    time = t;
                    _mixer.dispatchEvent(new Event("finished") { action = this, direction = deltaTime > 0 ? 1 : -1 });
                }
                else
                {
                    // keep running
                    if (pending == 1)
                    {
                        // entering the last round
                        bool atStart = deltaTime < 0;
                        _setEndings(atStart, !atStart, pingPong);
                    }
                    else
                    {
                        _setEndings(false, false, pingPong);
                    }

                    _loopCount = loopCount;
                    time = t;
                    _mixer.dispatchEvent(new Event("loop") { action = this, loopDelta = loopDelta });
                }
            }
            else
            {
                _loopCount = loopCount;
                time = t;
            }

            if (pingPong && (ToInt32(loopCount) & 1) == 1)
            {
                // invert time for the "pong round"
                return duration - t;
            }
        }

        return t;
    }

    /// <summary>JS ToInt32 (for <c>loopCount &amp; 1</c>).</summary>
    private static int ToInt32(double d)
    {
        if (double.IsNaN(d) || double.IsInfinity(d))
            return 0;
        return unchecked((int)(long)Math.Truncate(d % 4294967296.0));
    }

    internal void _setEndings(bool atStart, bool atEnd, bool pingPong)
    {
        var settings = _interpolantSettings;
        if (pingPong)
        {
            settings.endingStart = THREE.ZeroSlopeEnding;
            settings.endingEnd = THREE.ZeroSlopeEnding;
        }
        else
        {
            // assuming for LoopOnce atStart == atEnd == true
            if (atStart)
                settings.endingStart = zeroSlopeAtStart ? THREE.ZeroSlopeEnding : THREE.ZeroCurvatureEnding;
            else
                settings.endingStart = THREE.WrapAroundEnding;

            if (atEnd)
                settings.endingEnd = zeroSlopeAtEnd ? THREE.ZeroSlopeEnding : THREE.ZeroCurvatureEnding;
            else
                settings.endingEnd = THREE.WrapAroundEnding;
        }
    }

    internal AnimationAction _scheduleFading(double duration, double weightNow, double weightThen)
    {
        var mixer = _mixer;
        double now = mixer.time;
        var interpolant = _weightInterpolant;
        if (interpolant == null)
        {
            interpolant = mixer._lendControlInterpolant();
            _weightInterpolant = interpolant;
        }
        var times = interpolant.parameterPositions;
        var values = interpolant.sampleValues;
        times[0] = now;
        values[0] = weightNow;
        times[1] = now + duration;
        values[1] = weightThen;
        return this;
    }

    public override string ToString() => $"AnimationAction('{_clip.name}')";
}
