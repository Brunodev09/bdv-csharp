using System.Runtime.CompilerServices;
using BdvEngine.WebAudio.Internal;

namespace BdvEngine.WebAudio;

/// <summary>
/// WebAudio <c>AudioParam</c>: a value with an automation timeline and audio-rate inputs
/// (<c>osc.connect(gain.gain)</c>). The timeline is a port of Chrome's <c>AudioParamHandler</c>
/// (event insertion, clamping to the current time, linear / exponential ramps, setTarget with its
/// discrete time constant, value curves, cancelScheduledValues / cancelAndHoldAtTime), so automation
/// renders sample for sample like Chrome's.
/// <code>
/// g.gain.setValueAtTime(0, t);
/// g.gain.linearRampToValueAtTime(0.8, t + 0.05);
/// g.gain.setTargetAtTime(0, t + 0.3, 0.1);
/// f.frequency.value = 900;           // = setValueAtTime(900, ctx.currentTime)
/// </code>
/// </summary>
public sealed unsafe class AudioParam
{
    internal enum EventType
    {
        SetValue, LinearRampToValue, ExponentialRampToValue, SetTarget, SetValueCurve, SetValueCurveEnd, CancelValues, LastType
    }

    internal sealed class ParamEvent
    {
        public EventType Type;
        public float Value;
        public double Time;
        public float InitialValue;
        public double CallTime;
        public double TimeConstant;
        public double Duration;
        public float[] Curve = Array.Empty<float>();
        public double CurvePointsPerSecond;
        public float CurveEndValue;
        public ParamEvent? SavedEvent;
        public bool HasDefaultCancelledValue;

        public static ParamEvent SetValueEvent(float value, double time) => new() { Type = EventType.SetValue, Value = value, Time = time };
        public static ParamEvent SetValueCurveEndEvent(float value, double time) => new() { Type = EventType.SetValueCurveEnd, Value = value, Time = time };
        public static ParamEvent RampEvent(EventType type, float value, double time, float initial, double callTime)
            => new()
            {
                Type = type,
                Value = value,
                Time = time,
                InitialValue = initial,
                CallTime = callTime
            };
        public static ParamEvent SetTargetEvent(float value, double time, double timeConstant)
            => new()
            {
                Type = EventType.SetTarget,
                Value = value,
                Time = time,
                TimeConstant = timeConstant
            };
        public static ParamEvent SetValueCurveEvent(float[] curve, double time, double duration)
            => new()
            {
                Type = EventType.SetValueCurve,
                Time = time,
                Duration = duration,
                Curve = curve,
                CurvePointsPerSecond = (curve.Length - 1) / duration,
                CurveEndValue = curve[^1]
            };
        public static ParamEvent CancelValuesEvent(double time, ParamEvent? saved)
            => new()
            {
                Type = EventType.CancelValues,
                Time = time,
                SavedEvent = saved
            };
        public ParamEvent CloneGeneral(double? duration = null, float? curveEnd = null) => new()
        {
            Type = Type,
            Value = Value,
            Time = Time,
            InitialValue = InitialValue,
            CallTime = CallTime,
            TimeConstant = TimeConstant,
            Duration = duration ?? Duration,
            Curve = Curve,
            CurvePointsPerSecond = CurvePointsPerSecond,
            CurveEndValue = curveEnd ?? CurveEndValue,
        };
        public void SetCancelledValue(float v)
        {
            Value = v;
            HasDefaultCancelledValue = true;
        }
    }

    // Chrome: kTimeConstantsToConverge, kSetTargetThreshold = exp(-10).
    private const float TimeConstantsToConverge = 10.0f;
    private const float SetTargetThreshold = 4.539992976248485e-05f;

    internal readonly BaseAudioContext Context;
    internal readonly string Name;
    private readonly float _defaultValue, _minValue, _maxValue;
    private float _intrinsic;
    private bool _audioRate;
    private readonly bool _rateFixed;
    private readonly List<ParamEvent> _events = new();
    private readonly HashSet<ParamEvent> _newEvents = new(ReferenceEqualityComparer.Instance);
    /// <summary>Outputs connected into this param (audio-rate modulation), in connection order.</summary>
    internal readonly List<AudioNodeOutput> Inputs = new();
    private float[]? _scratch;

    internal AudioParam(BaseAudioContext context, string name, double defaultValue, float minValue, float maxValue,
                        bool audioRate = true, bool rateFixed = false)
    {
        Context = context;
        Name = name;
        _defaultValue = (float)defaultValue;
        _intrinsic = (float)defaultValue;
        _minValue = minValue;
        _maxValue = maxValue;
        _audioRate = audioRate;
        _rateFixed = rateFixed;
    }

    // ── JS API ───────────────────────────────────────────────────────────────────────────────

    /// <summary><c>param.value</c>. Reading returns the value the renderer computed last (the intrinsic
    /// value); writing clamps to [minValue, maxValue] and schedules <c>setValueAtTime(v, currentTime)</c>.</summary>
    public double value
    {
        get
        {
            lock (Context.GraphLock)
                return _intrinsic;
        }
        set
        {
            using (Context.Mutate())
            {
                SetIntrinsic((float)value);
                SetValueAtTimeInternal(_intrinsic, Context.currentTime);
            }
        }
    }

    public double defaultValue => _defaultValue;
    public double minValue => _minValue;
    public double maxValue => _maxValue;

    /// <summary><c>"a-rate"</c> or <c>"k-rate"</c>. Fixed for AudioBufferSourceNode's playbackRate/detune
    /// and the DynamicsCompressor params (setting those throws, like Chrome).</summary>
    public string automationRate
    {
        get => _audioRate ? "a-rate" : "k-rate";
        set
        {
            if (_rateFixed)
                throw new AudioException("InvalidStateError", $"{Name}.automationRate is fixed and cannot be changed to \"{value}\"");
            if (value == "a-rate")
                _audioRate = true;
            else if (value == "k-rate")
                _audioRate = false;
        }
    }

    public AudioParam setValueAtTime(double value, double startTime)
    {
        CheckTime(startTime, "Time");
        using (Context.Mutate())
            SetValueAtTimeInternal((float)value, startTime);
        return this;
    }

    public AudioParam linearRampToValueAtTime(double value, double endTime)
    {
        CheckTime(endTime, "Time");
        using (Context.Mutate())
        {
            endTime = ClampedToCurrentTime(endTime);
            InsertEvent(ParamEvent.RampEvent(EventType.LinearRampToValue, (float)value, endTime, _intrinsic, Context.currentTime));
        }
        return this;
    }

    public AudioParam exponentialRampToValueAtTime(double value, double endTime)
    {
        CheckTime(endTime, "Time");
        float v = (float)value;
        if (v == 0)
            throw new AudioException("RangeError", $"The float target value provided ({value}) should not be in the range (-1.4013e-45, 1.4013e-45).");
        using (Context.Mutate())
        {
            endTime = ClampedToCurrentTime(endTime);
            InsertEvent(ParamEvent.RampEvent(EventType.ExponentialRampToValue, v, endTime, _intrinsic, Context.currentTime));
        }
        return this;
    }

    public AudioParam setTargetAtTime(double target, double startTime, double timeConstant)
    {
        CheckTime(startTime, "Time");
        CheckTime(timeConstant, "Time constant");
        using (Context.Mutate())
        {
            startTime = ClampedToCurrentTime(startTime);
            if (timeConstant == 0)
                InsertEvent(ParamEvent.SetValueEvent((float)target, startTime));
            else
                InsertEvent(ParamEvent.SetTargetEvent((float)target, startTime, timeConstant));
        }
        return this;
    }

    public AudioParam setValueCurveAtTime(float[] values, double startTime, double duration)
    {
        CheckTime(startTime, "Time");
        if (!(duration > 0))
            throw new AudioException("RangeError", $"Duration must be a finite positive number: {duration}");
        if (values.Length < 2)
            throw new AudioException("InvalidStateError", $"The curve length provided ({values.Length}) is less than the minimum bound (2).");
        var curve = (float[])values.Clone();
        using (Context.Mutate())
        {
            startTime = ClampedToCurrentTime(startTime);
            if (!InsertEvent(ParamEvent.SetValueCurveEvent(curve, startTime, duration), out var err))
                throw err!;
            InsertEvent(ParamEvent.SetValueCurveEndEvent(curve[^1], startTime + duration));
        }
        return this;
    }

    public AudioParam setValueCurveAtTime(double[] values, double startTime, double duration)
        => setValueCurveAtTime(Array.ConvertAll(values, v => (float)v), startTime, duration);
    public AudioParam setValueCurveAtTime(IList<double> values, double startTime, double duration)
        => setValueCurveAtTime(values.Select(v => (float)v).ToArray(), startTime, duration);
    public AudioParam setValueCurveAtTime(BdvEngine.Three.Float32Array values, double startTime, double duration)
        => setValueCurveAtTime(values.array, startTime, duration);

    public AudioParam cancelScheduledValues(double cancelTime)
    {
        CheckTime(cancelTime, "Time");
        using (Context.Mutate())
        {
            cancelTime = ClampedToCurrentTime(cancelTime);
            for (int i = 0; i < _events.Count; i++)
            {
                double start = _events[i].Time;
                if (start >= cancelTime ||
                    (_events[i].Type == EventType.SetValueCurve && start <= cancelTime && start + _events[i].Duration > cancelTime))
                {
                    RemoveCancelledEvents(i);
                    break;
                }
            }
        }
        return this;
    }

    public AudioParam cancelAndHoldAtTime(double cancelTime)
    {
        CheckTime(cancelTime, "Time");
        using (Context.Mutate())
        {
            cancelTime = ClampedToCurrentTime(cancelTime);
            int i;
            for (i = 0; i < _events.Count; i++)
            if (_events[i].Time > cancelTime)
                break;
            int cancelledIndex = i;
            if (i > 0 && (_events[i - 1].Type == EventType.SetTarget || _events[i - 1].Type == EventType.SetValueCurve))
                cancelledIndex = i - 1;
            else if (i >= _events.Count)
                return this;

            var cancelled = _events[cancelledIndex];
            ParamEvent? newEvent = null, newSetValue = null;
            switch (cancelled.Type)
            {
                case EventType.LinearRampToValue:
                case EventType.ExponentialRampToValue:
                    newEvent = ParamEvent.CancelValuesEvent(cancelTime, cancelled.CloneGeneral());
                    break;
                case EventType.SetTarget:
                    if (cancelled.Time < cancelTime)
                    {
                        cancelledIndex++;
                        newEvent = ParamEvent.CancelValuesEvent(cancelTime, null);
                    }
                    break;
                case EventType.SetValueCurve:
                    if (cancelled.Time < cancelTime)
                    {
                        if (cancelTime > cancelled.Time + cancelled.Duration)
                            cancelledIndex++;
                        else
                        {
                            double newDuration = cancelTime - cancelled.Time;
                            float endValue = ValueCurveAtTime(cancelTime, cancelled.Time, cancelled.Duration, cancelled.Curve);
                            newEvent = cancelled.CloneGeneral(newDuration, endValue);
                            newSetValue = ParamEvent.SetValueEvent(endValue, cancelled.Time + newDuration);
                        }
                    }
                    break;
            }
            if (cancelledIndex < _events.Count)
                RemoveCancelledEvents(cancelledIndex);
            if (newEvent != null)
            {
                InsertEvent(newEvent);
                if (newSetValue != null)
                    InsertEvent(newSetValue);
            }
        }
        return this;
    }

    public override string ToString() => $"AudioParam({Name} = {_intrinsic})";

    // ── internals: main-thread side ─────────────────────────────────────────────────────────

    private static void CheckTime(double t, string what)
    {
        if (!(t >= 0))
            throw new AudioException("RangeError", $"{what} must be a finite non-negative number: {t}");
    }

    private void SetIntrinsic(float v) => _intrinsic = Math.Clamp(v, _minValue, _maxValue) is var c && float.IsNaN(v) ? v : Math.Clamp(v, _minValue, _maxValue);

    private double ClampedToCurrentTime(double t) => Math.Max(t, Context.currentTime);

    private void SetValueAtTimeInternal(float value, double startTime)
    {
        startTime = ClampedToCurrentTime(startTime);
        InsertEvent(ParamEvent.SetValueEvent(value, startTime));
    }

    private void InsertEvent(ParamEvent e)
    {
        if (!InsertEvent(e, out var err))
            throw err!;
    }

    private bool InsertEvent(ParamEvent e, out AudioException? error)
    {
        error = null;
        _settled = false;
        double insertTime = e.Time;
        int n = _events.Count;
        if (n > 0)
        {
            long frame = Context.CurrentSampleFrame;
            double sr = Context.SampleRateF;
            int skipped = 0;
            for (int i = 0; i < n; i++)
            {
                var next = i < n - 1 ? _events[i + 1] : null;
                if (IsEventCurrent(_events[i], next, frame, sr))
                    break;
                skipped++;
            }
            if (skipped > 0)
                RemoveOldEvents(skipped);
        }

        if (_events.Count == 0 && (e.Type == EventType.LinearRampToValue || e.Type == EventType.ExponentialRampToValue))
        {
            var sv = ParamEvent.SetValueEvent(e.InitialValue, Context.currentTime);
            _events.Insert(0, sv);
            _newEvents.Add(sv);
        }
        if (_events.Count == 0)
        {
            _events.Add(e);
            _newEvents.Add(e);
            return true;
        }

        int insertionIdx = _events.Count;
        int ub = insertionIdx - 1;
        if (_events[^1].Time > insertTime)
        {
            // upper_bound: first event with time > insertTime
            int lo = 0, hi = _events.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (insertTime < _events[mid].Time)
                    hi = mid;
                else
                    lo = mid + 1;
            }
            insertionIdx = lo;
            ub = insertionIdx;
        }

        if (e.Type == EventType.SetValueCurve)
        {
            double endTime = e.Time + e.Duration;
            for (int i = ub; i >= 0; i--)
            {
                var t = _events[i].Type;
                if (t == EventType.SetValueCurveEnd || t == EventType.CancelValues)
                    continue;
                if (t == EventType.SetValueCurve)
                {
                    double testEnd = _events[i].Time + _events[i].Duration;
                    if (e.Time < testEnd && _events[i].Time < endTime)
                    {
                        error = new AudioException("NotSupportedError", "setValueCurveAtTime overlaps another setValueCurveAtTime");
                        return false;
                    }
                }
                else if (_events[i].Time > e.Time && _events[i].Time < endTime)
                {
                    error = new AudioException("NotSupportedError", "setValueCurveAtTime overlaps an existing event");
                    return false;
                }
                if (_events[i].Time < insertTime)
                    break;
            }
        }
        else
        {
            for (int i = ub; i >= 0; i--)
            {
                var t = _events[i].Type;
                if (t == EventType.SetValueCurveEnd || t == EventType.CancelValues)
                    continue;
                if (t == EventType.SetValueCurve)
                {
                    double endTime = _events[i].Time + _events[i].Duration;
                    if (e.Type != EventType.SetValueCurveEnd && e.Time >= _events[i].Time && e.Time < endTime)
                    {
                        error = new AudioException("NotSupportedError", "event overlaps a setValueCurveAtTime");
                        return false;
                    }
                }
                if (_events[i].Time < insertTime)
                    break;
            }
        }
        _events.Insert(insertionIdx, e);
        _newEvents.Add(e);
        return true;
    }

    private void RemoveCancelledEvents(int first)
    {
        _settled = false;
        if (_newEvents.Count > 0)
        for (int k = first; k < _events.Count; k++)
            _newEvents.Remove(_events[k]);
        _events.RemoveRange(first, _events.Count - first);
    }

    private void RemoveOldEvents(int count)
    {
        int n = _events.Count;
        if (n > 1)
        {
            int toRemove = Math.Min(count, n - 1);
            if (_newEvents.Count > 0)
            for (int k = 0; k < toRemove; k++)
                _newEvents.Remove(_events[k]);
            _events.RemoveRange(0, toRemove);
        }
    }

    // ── internals: render side (called with the graph lock held) ────────────────────────────

    internal bool IsAudioRate => _audioRate;
    internal float IntrinsicValue => _intrinsic;
    internal int NumberOfRenderingConnections => Inputs.Count;

    /// <summary>Chrome's <c>HasSampleAccurateValues</c>: does the timeline (or an input) need per-sample values
    /// in this quantum?</summary>
    internal bool HasSampleAccurateValues()
    {
        if (Inputs.Count > 0)
            return true;
        int n = _events.Count;
        if (n == 0)
            return false;
        long currentFrame = Context.CurrentSampleFrame;
        double sr = Context.SampleRateF;
        const int rq = BaseAudioContext.RenderQuantumFrames;
        var e0 = _events[0];
        if (e0.Time > (currentFrame + rq) / sr)
        {
            if (e0.Type is EventType.SetTarget or EventType.SetValue or EventType.SetValueCurve)
                return false;
        }
        if (n >= 2)
            return true;
        switch (e0.Type)
        {
            case EventType.SetTarget:
                return e0.Time <= (currentFrame + rq) / sr;
            case EventType.SetValue:
            case EventType.LinearRampToValue:
            case EventType.ExponentialRampToValue:
            case EventType.CancelValues:
            case EventType.SetValueCurveEnd:
                return !(e0.Time < currentFrame / sr);
            case EventType.SetValueCurve:
                {
                    double end = e0.Time + e0.Duration, now = currentFrame / sr;
                    return e0.Time <= now && now < end;
                }
        }
        return true;
    }

    /// <summary>The value for this quantum (k-rate): timeline + inputs (first sample).</summary>
    internal float FinalValue()
    {
        Span<float> one = stackalloc float[1];
        one[0] = _intrinsic;
        CalculateFinalValues(one, false);
        return one[0];
    }

    /// <summary>Chrome's audio-thread <c>Value()</c>: the timeline value at the quantum start (no inputs).</summary>
    internal float RenderValue()
    {
        float v = _intrinsic;
        var (has, tv) = ValueForContextTime(v);
        if (has)
            v = tv;
        SetIntrinsic(v);
        return v;
    }

    internal void CalculateSampleAccurateValues(Span<float> values) => CalculateFinalValues(values, _audioRate);

    /// <summary>A skipped (silent) node's <c>ProcessOnlyAudioParams</c>: advance the timeline and pull inputs,
    /// discarding the values. Free when the param has neither, or when every event lies beyond this quantum
    /// (Chrome then just fills the default value).</summary>
    internal void ProcessOnly(int frames)
    {
        if (Inputs.Count == 0)
        {
            if (_events.Count == 0 || _settled)
                return;
            if ((Context.CurrentSampleFrame + frames) / Context.SampleRateF <= _events[0].Time)
                return;
        }
        CalculateSampleAccurateValues(Scratch.AsSpan(0, frames));
    }

    /// <summary>For a dormant node: the first frame at which <see cref="ProcessOnly"/> could do anything
    /// (0 = now). Params with audio-rate inputs are never quiet.</summary>
    internal long QuietUntilFrame()
    {
        if (Inputs.Count > 0)
            return 0;
        if (_events.Count == 0 || _settled)
            return long.MaxValue;
        double f = _events[0].Time * Context.SampleRateF - BaseAudioContext.RenderQuantumFrames;
        return f >= long.MaxValue ? long.MaxValue : Math.Max(0, (long)Math.Floor(f));
    }

    // Every event is in the past and finished (HandleAllEventsInThePast succeeded): until a new event arrives
    // the timeline can only return the intrinsic value, so evaluations short-cut.
    private bool _settled;

    internal void CalculateFinalValues(Span<float> values, bool sampleAccurate)
    {
        if ((_events.Count == 0 || _settled) && Inputs.Count == 0)
        {
            // No timeline (or a finished one), no inputs: the value is the (already clamped) intrinsic value.
            values.Fill(_intrinsic);
            return;
        }
        if (sampleAccurate)
            CalculateTimelineValues(values);
        else
        {
            float value = _intrinsic;
            var (has, tv) = ValueForContextTime(value);
            if (has)
                value = tv;
            values.Fill(value);
            SetIntrinsic(value);
        }

        if (Inputs.Count > 0)
        {
            int n = sampleAccurate ? values.Length : 1;
            var sum = values[..n];
            for (int i = 0; i < Inputs.Count; i++)
            {
                var bus = Inputs[i].Pull();
                SumIntoMono(bus, sum);
            }
            if (!sampleAccurate)
                values.Fill(values[0]);
            float dflt = _defaultValue, lo = _minValue, hi = _maxValue;
            int len = values.Length;
            fixed (float* p = values)
                for (int i = 0; i < len; i++)
                {
                    float v = p[i];
                    if (v != v)
                        v = dflt;   // NaN
                    p[i] = v < lo ? lo : v > hi ? hi : v;
                }
        }
    }

    /// <summary>Unity-gain summing junction into a mono span, down-mixing like AudioBus::SumFrom (speakers).</summary>
    private static void SumIntoMono(AudioBus bus, Span<float> dstSpan)
    {
        int n = dstSpan.Length;
        int ch = bus.NumberOfChannels;
        fixed (float* dst = dstSpan)
        {
            if (ch == 1)
            {
                var c = bus.Channel(0);
                if (c.IsSilent)
                    return;
                fixed (float* s = c.Data)
                for (int i = 0; i < n; i++)
                    dst[i] = dst[i] + s[i];
                return;
            }
            if (ch == 2)
            {
                fixed (float* l = bus.Channel(0).Data, r = bus.Channel(1).Data)
                {
                    for (int i = 0; i < n; i++)
                        dst[i] = l[i] * 0.5f + dst[i];
                    for (int i = 0; i < n; i++)
                        dst[i] = r[i] * 0.5f + dst[i];
                }
                return;
            }
            if (ch == 4)
            {
                for (int c = 0; c < 4; c++)
                fixed (float* s = bus.Channel(c).Data)
                for (int i = 0; i < n; i++)
                    dst[i] = s[i] * 0.25f + dst[i];
                return;
            }
            if (ch == 6)
            {
                float sh = MathF.Sqrt(0.5f);
                fixed (float* L = bus.Channel(0).Data, R = bus.Channel(1).Data, C = bus.Channel(2).Data, SL = bus.Channel(4).Data, SR = bus.Channel(5).Data)
                {
                    for (int i = 0; i < n; i++)
                        dst[i] = L[i] * sh + dst[i];
                    for (int i = 0; i < n; i++)
                        dst[i] = R[i] * sh + dst[i];
                    for (int i = 0; i < n; i++)
                        dst[i] = C[i] + dst[i];
                    for (int i = 0; i < n; i++)
                        dst[i] = SL[i] * 0.5f + dst[i];
                    for (int i = 0; i < n; i++)
                        dst[i] = SR[i] * 0.5f + dst[i];
                }
                return;
            }
            // discrete: first channel only
            var c0 = bus.Channel(0);
            if (c0.IsSilent)
                return;
            fixed (float* s = c0.Data)
            for (int i = 0; i < n; i++)
                dst[i] = dst[i] + s[i];
        }
    }

    private void CalculateTimelineValues(Span<float> values)
    {
        double sr = Context.SampleRateF;
        long start = Context.CurrentSampleFrame;
        long end = start + values.Length;
        SetIntrinsic(ValuesForFrameRange(start, end, _intrinsic, values, sr, sr));
    }

    private (bool, float) ValueForContextTime(float defaultValue)
    {
        if (_events.Count == 0 || Context.currentTime < _events[0].Time)
            return (false, defaultValue);
        double sr = Context.SampleRateF;
        long start = Context.CurrentSampleFrame;
        double controlRate = sr / BaseAudioContext.RenderQuantumFrames;
        Span<float> v = stackalloc float[1];
        float value = ValuesForFrameRange(start, start + 1, defaultValue, v, sr, controlRate);
        return (true, value);
    }

    private float ValuesForFrameRange(long startFrame, long endFrame, float defaultValue, Span<float> values, double sampleRate, double controlRate)
    {
        float last = ValuesForFrameRangeImpl(startFrame, endFrame, defaultValue, values, sampleRate, controlRate);
        // Math.Clamp, inlined over a pinned pointer (Debug builds run these per-sample loops unoptimised)
        float lo = _minValue, hi = _maxValue;
        int n = values.Length;
        fixed (float* p = values)
            for (int i = 0; i < n; i++)
            {
                float v = p[i];
                p[i] = v < lo ? lo : v > hi ? hi : v;
            }
        return last;
    }

    private float ValuesForFrameRangeImpl(long startFrame, long endFrame, float defaultValue, Span<float> values, double sampleRate, double controlRate)
    {
        if (_events.Count == 0 || endFrame / sampleRate <= _events[0].Time)
        {
            values.Fill(defaultValue);
            return defaultValue;
        }
        int numberOfEvents = _events.Count;
        if (_newEvents.Count > 0)
            ClampNewEventsToCurrentTime(startFrame / sampleRate);

        if (numberOfEvents > 0)
        {
            double currentTime = startFrame / sampleRate;
            if (HandleAllEventsInThePast(currentTime, sampleRate, ref defaultValue, values))
                return defaultValue;
        }

        long currentFrame = startFrame;
        int writeIndex = 0;
        // HandleFirstEvent
        {
            double firstEventTime = _events[0].Time;
            if (firstEventTime > startFrame / sampleRate)
            {
                long fillToEndFrame = endFrame;
                double firstEventFrame = Math.Ceiling(firstEventTime * sampleRate);
                if (endFrame > firstEventFrame)
                    fillToEndFrame = (long)firstEventFrame;
                int fillToFrame = (int)Math.Min(fillToEndFrame - startFrame, values.Length);
                values[writeIndex..fillToFrame].Fill(defaultValue);
                writeIndex = fillToFrame;
                currentFrame += fillToFrame;
            }
        }

        float value = defaultValue;
        int skipped = 0;
        numberOfEvents = _events.Count;
        for (int i = 0; i < numberOfEvents && writeIndex < values.Length; i++)
        {
            var ev = _events[i];
            var next = i < numberOfEvents - 1 ? _events[i + 1] : null;
            if (!IsEventCurrent(ev, next, currentFrame, sampleRate))
            {
                skipped++;
                continue;
            }

            ProcessSetTargetFollowedByRamp(i, ref ev, next != null ? next.Type : EventType.LastType, currentFrame, sampleRate, controlRate, ref value);

            float value1 = ev.Value;
            double time1 = ev.Time;
            var (value2, time2, nextType) = HandleCancelValues(ev, next, next != null ? next.Value : value1,
                                                               next != null ? next.Time : endFrame / sampleRate + 1);

            long fillToEndFrame = endFrame > time2 * sampleRate ? (long)Math.Ceiling(time2 * sampleRate) : endFrame;
            int fillToFrame = (int)Math.Min(fillToEndFrame - startFrame, values.Length);

            if (nextType == EventType.LinearRampToValue)
                ProcessLinearRamp(fillToFrame, time1, time2, value1, value2, sampleRate, values, ref currentFrame, ref value, ref writeIndex);
            else if (nextType == EventType.ExponentialRampToValue)
                ProcessExponentialRamp(fillToFrame, time1, time2, value1, value2, sampleRate, values, ref currentFrame, ref value, ref writeIndex);
            else
            {
                switch (ev.Type)
                {
                    case EventType.SetValue:
                    case EventType.SetValueCurveEnd:
                    case EventType.LinearRampToValue:
                        currentFrame = fillToEndFrame;
                        value = ev.Value;
                        values[writeIndex..fillToFrame].Fill(value);
                        writeIndex = fillToFrame;
                        break;
                    case EventType.CancelValues:
                        ProcessCancelValues(fillToFrame, time1, sampleRate, controlRate, fillToEndFrame, ev, i, values, ref currentFrame, ref value, ref writeIndex);
                        break;
                    case EventType.ExponentialRampToValue:
                        currentFrame = fillToEndFrame;
                        value = ev.Value;
                        values[writeIndex..fillToFrame].Fill(value);
                        writeIndex = fillToFrame;
                        break;
                    case EventType.SetTarget:
                        ProcessSetTarget(fillToFrame, time1, value1, sampleRate, controlRate, fillToEndFrame, ev, values, ref currentFrame, ref value, ref writeIndex);
                        break;
                    case EventType.SetValueCurve:
                        ProcessSetValueCurve(fillToFrame, time1, sampleRate, startFrame, endFrame, fillToEndFrame, ev, values, ref currentFrame, ref value, ref writeIndex);
                        break;
                }
            }
        }
        if (skipped > 0)
            RemoveOldEvents(skipped);
        values[writeIndex..].Fill(value);
        return values[^1];
    }

    private static bool IsEventCurrent(ParamEvent ev, ParamEvent? next, long currentFrame, double sampleRate)
    {
        if (next == null)
            return true;
        if (next.Time * sampleRate >= currentFrame)
            return true;
        double eventFrame = ev.Time * sampleRate;
        return (ev.Type == EventType.SetValue || ev.Type == EventType.SetValueCurveEnd) &&
               eventFrame <= currentFrame && currentFrame < eventFrame + 1;
    }

    private void ClampNewEventsToCurrentTime(double currentTime)
    {
        bool clamped = false;
        foreach (var e in _newEvents)
            if (e.Time < currentTime)
            {
                e.Time = currentTime;
                clamped = true;
            }
        if (clamped)
        {
            // std::stable_sort by time (insertion sort: stable, allocation-free, the list is nearly sorted)
            for (int i = 1; i < _events.Count; i++)
            {
                var e = _events[i];
                int j = i - 1;
                while (j >= 0 && _events[j].Time > e.Time)
                {
                    _events[j + 1] = _events[j];
                    j--;
                }
                _events[j + 1] = e;
            }
        }
        _newEvents.Clear();
    }

    private static bool HasSetTargetConverged(float value, float target, double currentTime, double startTime, double timeConstant)
    {
        if (currentTime > startTime + TimeConstantsToConverge * timeConstant)
            return true;
        if (target == 0 && Math.Abs(value) < SetTargetThreshold)
            return true;
        if (target != 0 && Math.Abs(target - value) < SetTargetThreshold * Math.Abs(value))
            return true;
        return false;
    }

    private bool HandleAllEventsInThePast(double currentTime, double sampleRate, ref float defaultValue, Span<float> values)
    {
        var last = _events[^1];
        double lastTime = last.Time;
        if (lastTime + 1.5 * BaseAudioContext.RenderQuantumFrames / sampleRate < currentTime)
        {
            if (last.Type == EventType.SetTarget)
            {
                if (HasSetTargetConverged(defaultValue, last.Value, currentTime, lastTime, last.TimeConstant))
                    defaultValue = last.Value;
                else
                    return false;
            }
            values.Fill(defaultValue);
            RemoveOldEvents(_events.Count);
            _settled = _newEvents.Count == 0;
            return true;
        }
        return false;
    }

    private static double DiscreteTimeConstantForSampleRate(double timeConstant, double sampleRate)
        => 1 - Fdlibm.exp(-1 / (sampleRate * timeConstant));

    private void ProcessSetTargetFollowedByRamp(int eventIndex, ref ParamEvent ev, EventType nextType, long currentFrame,
                                                double sampleRate, double controlRate, ref float value)
    {
        if (ev.Type == EventType.SetTarget && (nextType == EventType.LinearRampToValue || nextType == EventType.ExponentialRampToValue))
        {
            if (Math.Abs(2 * sampleRate * ev.Time - 2 * currentFrame + 1) <= 1)
            {
                value = (float)(ev.Value + (value - ev.Value) * Fdlibm.exp(-(currentFrame / sampleRate - ev.Time) / ev.TimeConstant));
            }
            else
            {
                float dtc = (float)DiscreteTimeConstantForSampleRate(ev.TimeConstant, controlRate);
                value += (ev.Value - value) * dtc;
            }
            _events[eventIndex] = ParamEvent.SetValueEvent(value, currentFrame / sampleRate);
            ev = _events[eventIndex];
        }
    }

    private static float LinearRampAtTime(double t, float value1, double time1, float value2, double time2)
        => (float)(value1 + (value2 - value1) * (t - time1) / (time2 - time1));

    private static float ExponentialRampAtTime(double t, float value1, double time1, float value2, double time2)
        => (value1 == 0.0f || float.IsNegative(value1) != float.IsNegative(value2))
            ? value1
            : (float)(value1 * Fdlibm.pow(value2 / value1, (t - time1) / (time2 - time1)));

    private static float ValueCurveAtTime(double t, double time1, double duration, float[] curve)
    {
        double curveIndex = (curve.Length - 1) / duration * (t - time1);
        int k = (int)Math.Min((ulong)curveIndex, (ulong)(curve.Length - 1));
        int k1 = Math.Min(k + 1, curve.Length - 1);
        float c0 = curve[k], c1 = curve[k1];
        float delta = (float)Math.Min(curveIndex - k, 1.0);
        return c0 + (c1 - c0) * delta;
    }

    private static (float, double, EventType) HandleCancelValues(ParamEvent current, ParamEvent? next, float value2, double time2)
    {
        var nextType = next != null ? next.Type : EventType.LastType;
        if (next != null && next.Type == EventType.CancelValues && next.SavedEvent != null)
        {
            float value1 = current.Value;
            double time1 = current.Time;
            switch (current.Type)
            {
                case EventType.CancelValues:
                case EventType.LinearRampToValue:
                case EventType.ExponentialRampToValue:
                case EventType.SetValueCurveEnd:
                case EventType.SetValue:
                    {
                        var saved = next.SavedEvent;
                        time2 = next.Time;
                        nextType = saved.Type;
                        if (next.HasDefaultCancelledValue)
                            value2 = next.Value;
                        else
                        {
                            if (saved.Type == EventType.LinearRampToValue)
                                value2 = LinearRampAtTime(next.Time, value1, time1, saved.Value, saved.Time);
                            else if (saved.Type == EventType.ExponentialRampToValue)
                                value2 = ExponentialRampAtTime(next.Time, value1, time1, saved.Value, saved.Time);
                            next.SetCancelledValue(value2);
                        }
                        break;
                    }
            }
        }
        return (value2, time2, nextType);
    }

    private static void ProcessLinearRamp(int fillToFrame, double time1, double time2, float value1, float value2, double sampleRate,
                                          Span<float> values, ref long currentFrame, ref float value, ref int writeIndex)
    {
        double deltaTime = time2 - time1;
        float k = deltaTime <= FloatLimits.Min ? 0 : (float)(1 / deltaTime);
        float valueDelta = value2 - value1;
        fixed (float* p = values)
            for (; writeIndex < fillToFrame; writeIndex++)
            {
                float x = (float)((currentFrame / sampleRate - time1) * k);
                value = value1 + x * valueDelta;
                p[writeIndex] = value;
                currentFrame++;
            }
    }

    private static void ProcessExponentialRamp(int fillToFrame, double time1, double time2, float value1, float value2, double sampleRate,
                                               Span<float> values, ref long currentFrame, ref float value, ref int writeIndex)
    {
        if (value1 * value2 <= 0 || time1 >= time2)
        {
            value = value1;
            values[writeIndex..fillToFrame].Fill(value);
            writeIndex = fillToFrame;
            return;
        }
        double deltaTime = time2 - time1;
        double numSampleFrames = deltaTime * sampleRate;
        double multiplier = Fdlibm.pow(value2 / value1, 1.0 / numSampleFrames);
        value = (float)(value1 * Fdlibm.pow(value2 / (double)value1, (currentFrame / sampleRate - time1) / deltaTime));
        double accumulator = value;
        fixed (float* p = values)
            for (; writeIndex < fillToFrame; writeIndex++)
            {
                value = (float)accumulator;
                accumulator *= multiplier;
                currentFrame++;
                p[writeIndex] = value;
            }
        if (currentFrame > time2 * sampleRate - 0.5)
            value = value2;
    }

    private static void ProcessSetTarget(int fillToFrame, double time1, float value1, double sampleRate, double controlRate, long fillToEndFrame,
                                         ParamEvent ev, Span<float> values, ref long currentFrame, ref float value, ref int writeIndex)
    {
        float target = value1;
        float timeConstant = (float)ev.TimeConstant;
        float dtc = (float)DiscreteTimeConstantForSampleRate(timeConstant, controlRate);
        double rampStartFrame = time1 * sampleRate;
        if (rampStartFrame <= currentFrame && currentFrame < rampStartFrame + 1)
            value = (float)(target + (value - target) * Fdlibm.exp(-(currentFrame / sampleRate - time1) / timeConstant));
        else
            value += (target - value) * dtc;

        if (HasSetTargetConverged(value, target, currentFrame / sampleRate, time1, timeConstant))
        {
            currentFrame += fillToFrame - writeIndex;
            values[writeIndex..fillToFrame].Fill(target);
            writeIndex = fillToFrame;
        }
        else
        {
            fixed (float* p = values)
                for (; writeIndex < fillToFrame; writeIndex++)
                {
                    float v = value;
                    value += (target - value) * dtc;
                    p[writeIndex] = v;
                }
            if (writeIndex >= 1)
                value = values[writeIndex - 1];
            currentFrame = fillToEndFrame;
        }
    }

    private static void ProcessSetValueCurve(int fillToFrame, double time1, double sampleRate, long startFrame, long endFrame, long fillToEndFrame,
                                             ParamEvent ev, Span<float> values, ref long currentFrame, ref float value, ref int writeIndex)
    {
        var curve = ev.Curve;
        float curveEndValue = ev.CurveEndValue;
        double duration = ev.Duration;
        double curvePointsPerFrame = ev.CurvePointsPerSecond / sampleRate;
        if (curve.Length == 0 || duration <= 0 || sampleRate <= 0)
        {
            currentFrame = fillToEndFrame;
            values[writeIndex..fillToFrame].Fill(value);
            writeIndex = fillToFrame;
            return;
        }
        int nextEventFillToFrame = fillToFrame;
        {
            double curveEndFrame = Math.Ceiling(sampleRate * (time1 + duration));
            fillToEndFrame = endFrame > curveEndFrame ? (long)curveEndFrame : endFrame;
        }
        fillToFrame = fillToEndFrame < startFrame ? 0 : (int)(fillToEndFrame - startFrame);
        fillToFrame = Math.Min(fillToFrame, values.Length);

        double curveVirtualIndex = 0;
        if (time1 < currentFrame / sampleRate)
        {
            double frameOffset = currentFrame - time1 * sampleRate;
            curveVirtualIndex = curvePointsPerFrame * frameOffset;
        }
        value = curveEndValue;
        long k = 0;
        int last = curve.Length - 1;
        fixed (float* p = values, cv = curve)
            for (; writeIndex < fillToFrame; writeIndex++)
            {
                double cur = curveVirtualIndex + k * curvePointsPerFrame;
                int i0 = cur < curve.Length ? (int)cur : last;
                int i1 = i0 + 1 < last ? i0 + 1 : last;
                float c0 = cv[i0], c1 = cv[i1];
                double delta = cur - i0;
                if (delta > 1.0)
                    delta = 1.0;
                k++;
                value = (float)(c0 + (c1 - c0) * delta);
                p[writeIndex] = value;
            }
        if (writeIndex < nextEventFillToFrame)
        {
            value = curveEndValue;
            values[writeIndex..nextEventFillToFrame].Fill(value);
            writeIndex = nextEventFillToFrame;
        }
        currentFrame += nextEventFillToFrame;
    }

    private void ProcessCancelValues(int fillToFrame, double time1, double sampleRate, double controlRate, long fillToEndFrame,
                                     ParamEvent ev, int eventIndex, Span<float> values, ref long currentFrame, ref float value, ref int writeIndex)
    {
        if (ev.HasDefaultCancelledValue)
            value = ev.Value;
        else
        {
            double cancelFrame = time1 * sampleRate;
            if (eventIndex >= 1 && cancelFrame <= currentFrame && currentFrame < cancelFrame + 1)
            {
                var prev = _events[eventIndex - 1];
                if (prev.Type == EventType.SetTarget)
                {
                    float target = prev.Value;
                    float timeConstant = (float)prev.TimeConstant;
                    float dtc = (float)DiscreteTimeConstantForSampleRate(timeConstant, controlRate);
                    value += (target - value) * dtc;
                }
            }
        }
        values[writeIndex..fillToFrame].Fill(value);
        writeIndex = fillToFrame;
        currentFrame = fillToEndFrame;
    }

    /// <summary>Scratch buffer of one quantum for nodes that need a temporary.</summary>
    internal float[] Scratch => _scratch ??= new float[BaseAudioContext.RenderQuantumFrames];

    /// <summary>For tests: number of scheduled events.</summary>
    internal int EventCount
    {
        get
        {
            lock (Context.GraphLock)
                return _events.Count;
        }
    }
}
