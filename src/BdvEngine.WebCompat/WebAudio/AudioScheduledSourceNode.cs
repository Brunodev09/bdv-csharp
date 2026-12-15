using BdvEngine.WebAudio.Internal;

namespace BdvEngine.WebAudio;

/// <summary>
/// WebAudio <c>AudioScheduledSourceNode</c>: <c>start(when)</c>, <c>stop(when)</c>, <c>onended</c>.
/// Start/stop land on the frame Chrome picks (time × rate rounded up after snapping to 1/1024 frame);
/// a source that starts between frames is offset by the fraction, as in Chrome.
/// <c>onended</c> runs on the "main thread": offline right after the quantum the source ended in,
/// live on the next engine frame (or <see cref="AudioContext.dispatchEvents"/>).
/// </summary>
public abstract class AudioScheduledSourceNode : AudioNode
{
    internal enum PlaybackState
    {
        Unscheduled, Scheduled, Playing, Finished
    }
    internal const double UnknownTime = -1;
    internal const int ExtraStopFrames = 256;

    internal PlaybackState State = PlaybackState.Unscheduled;
    internal double StartTime;
    internal double EndTime = UnknownTime;
    private readonly List<Action> _endedListeners = new();

    /// <summary><c>src.onended = () => ...</c> (fires once, after the source stops).</summary>
    public Action? onended;

    internal AudioScheduledSourceNode(BaseAudioContext ctx, int outputChannels) : base(ctx, 0, 1, outputChannels) { }

    public void addEventListener(string type, Action listener)
    {
        if (type == "ended")
        lock (_endedListeners)
            _endedListeners.Add(listener);
    }

    public void addEventListener(string type, Action<object> listener) => addEventListener(type, () => listener(this));

    public void removeEventListener(string type, Action listener)
    {
        if (type == "ended")
        lock (_endedListeners)
            _endedListeners.Remove(listener);
    }

    /// <summary><c>start(when = 0)</c>.</summary>
    public virtual void start(double when = 0)
    {
        using (context.Mutate())
        {
            if (State != PlaybackState.Unscheduled)
                throw new AudioException("InvalidStateError", "cannot call start more than once.");
            if (when < 0)
                throw new AudioException("RangeError", $"The start time provided ({when}) is less than the minimum bound (0).");
            context.ActiveSources.Add(this);
            MakeConnection();
            StartTime = Math.Max(when, context.currentTime);
            State = PlaybackState.Scheduled;
        }
    }

    /// <summary><c>stop(when = 0)</c>.</summary>
    public void stop(double when = 0)
    {
        using (context.Mutate())
        {
            if (State == PlaybackState.Unscheduled)
                throw new AudioException("InvalidStateError", "cannot call stop without calling start first.");
            if (when < 0)
                throw new AudioException("RangeError", $"The stop time provided ({when}) is less than the minimum bound (0).");
            EndTime = Math.Max(0.0, when);
        }
    }

    internal bool IsPlayingOrScheduled => State is PlaybackState.Playing or PlaybackState.Scheduled;

    // Start / end frames, cached (TimeToSampleFrame per quantum is measurable with thousands of pending notes).
    private double _cachedStartTime = double.NaN, _cachedEndTime = double.NaN;
    private long _startFrame, _endFrame;
    private long StartFrame => StartTime == _cachedStartTime ? _startFrame : (_startFrame = TimeToSampleFrame(_cachedStartTime = StartTime, context.SampleRateF, 2));
    private long EndFrame => EndTime == _cachedEndTime ? _endFrame : (_endFrame = TimeToSampleFrame(_cachedEndTime = EndTime, context.SampleRateF, 2));

    internal override long WakeFrame(long now)
    {
        if (State == PlaybackState.Unscheduled || State == PlaybackState.Finished)
            return long.MaxValue;
        if (!PendingBeyondQuantum)
            return 0;
        long w = StartFrame - BaseAudioContext.RenderQuantumFrames;
        if (EndTime != UnknownTime)
            w = Math.Min(w, EndFrame - BaseAudioContext.RenderQuantumFrames);
        return w;
    }

    /// <summary>Scheduled to start after this quantum (and not stopped before then): the node would only
    /// write zeros, so it can propagate silence without running (same output as Chrome, less work).</summary>
    internal bool PendingBeyondQuantum
        => State == PlaybackState.Scheduled && StartFrame >= context.CurrentSampleFrame + BaseAudioContext.RenderQuantumFrames &&
           (EndTime == UnknownTime || EndFrame > context.CurrentSampleFrame);
    internal bool HasFinished => State == PlaybackState.Finished;
    internal bool IsFinishedForContext => State == PlaybackState.Finished;

    internal virtual void HandleStoppableSourceNode()
    {
    }

    internal void Finish()
    {
        if (State == PlaybackState.Finished)
            return;
        State = PlaybackState.Finished;
        context.QueueMainThread(NotifyEnded);
    }

    private void NotifyEnded()
    {
        onended?.Invoke();
        Action[] ls;
        lock (_endedListeners)
            ls = _endedListeners.ToArray();
        foreach (var l in ls)
            l();
    }

    /// <summary>Chrome's <c>audio_utilities::TimeToSampleFrame</c>.</summary>
    internal static long TimeToSampleFrame(double time, double sampleRate, int rounding /* 0 nearest, 1 down, 2 up */)
    {
        const double oversample = 1024;
        double frame = Math.Round(time * sampleRate * oversample, MidpointRounding.AwayFromZero) / oversample;
        frame = rounding switch
        {
            0 => Math.Round(frame, MidpointRounding.AwayFromZero),
            1 => Math.Floor(frame),
            _ => Math.Ceiling(frame),
        };
        if (frame >= long.MaxValue)
            return long.MaxValue;
        return (long)frame;
    }

    /// <summary>Chrome's <c>UpdateSchedulingInfo</c>: where in this quantum the source plays.</summary>
    internal (int quantumFrameOffset, int nonSilentFrames, double startFrameOffset) UpdateSchedulingInfo(int quantumFrameSize, AudioBus output)
    {
        int quantumFrameOffset = 0;
        int nonSilent = 0;
        double startFrameOffset = 0;
        double sampleRate = context.SampleRateF;
        long quantumStart = context.CurrentSampleFrame;
        long quantumEnd = quantumStart + quantumFrameSize;
        long startFrame = StartFrame;
        long endFrame = EndTime == UnknownTime ? 0 : EndFrame;

        if (EndTime != UnknownTime && endFrame <= quantumStart)
            Finish();

        var state = State;
        if (state == PlaybackState.Unscheduled || state == PlaybackState.Finished || startFrame >= quantumEnd)
        {
            output.Zero();
            return (0, 0, 0);
        }
        if (state == PlaybackState.Scheduled)
        {
            State = PlaybackState.Playing;
            startFrameOffset = StartTime * sampleRate - startFrame;
        }
        quantumFrameOffset = startFrame > quantumStart ? (int)(startFrame - quantumStart) : 0;
        quantumFrameOffset = Math.Min(quantumFrameOffset, quantumFrameSize);
        nonSilent = quantumFrameSize - quantumFrameOffset;
        if (nonSilent == 0)
        {
            output.Zero();
            return (quantumFrameOffset, 0, startFrameOffset);
        }
        if (quantumFrameOffset > 0)
            for (int i = 0; i < output.NumberOfChannels; i++)
                Array.Clear(output.Channel(i).Mutable, 0, quantumFrameOffset);

        if (EndTime != UnknownTime && endFrame >= quantumStart && endFrame <= quantumEnd)
        {
            if (endFrame < quantumEnd)
            {
                int zeroStart = (int)(endFrame - quantumStart);
                int framesToZero = quantumFrameSize - zeroStart;
                if (framesToZero > nonSilent)
                    nonSilent = 0;
                else
                    nonSilent -= framesToZero;
                for (int i = 0; i < output.NumberOfChannels; i++)
                    Array.Clear(output.Channel(i).Mutable, zeroStart, framesToZero);
            }
            Finish();
        }
        return (quantumFrameOffset, nonSilent, startFrameOffset);
    }
}
