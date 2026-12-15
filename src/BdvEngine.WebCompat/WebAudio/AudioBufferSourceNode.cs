using BdvEngine.WebAudio.Internal;

namespace BdvEngine.WebAudio;

public sealed class AudioBufferSourceOptions
{
    public AudioBuffer? buffer;
    public double? detune;
    public bool? loop;
    public double? loopEnd;
    public double? loopStart;
    public double? playbackRate;
}

/// <summary>
/// WebAudio <c>AudioBufferSourceNode</c> — a port of Chrome's <c>AudioBufferSourceHandler</c>:
/// <c>buffer</c>, <c>loop</c> / <c>loopStart</c> / <c>loopEnd</c>, k-rate <c>playbackRate</c> and
/// <c>detune</c>, <c>start(when, offset, duration)</c>, <c>stop(when)</c>, <c>onended</c>. Playback at
/// rate 1 on whole frames copies samples; anything else (another sample rate, a rate ≠ 1, a start
/// between frames) uses Chrome's linear interpolation in double precision.
/// </summary>
public sealed class AudioBufferSourceNode : AudioScheduledSourceNode
{
    private const double MaxRate = 1024.0;

    public AudioParam playbackRate
    {
        get;
    }
    public AudioParam detune
    {
        get;
    }

    private AudioBuffer? _buffer;
    private bool _bufferHasBeenSet;
    private bool _isLooping, _didSetLooping;
    private double _loopStart, _loopEnd;
    private double _effectiveLoopStart, _effectiveLoopEnd;
    private double _virtualReadIndex;
    private bool _isGrain, _isDurationGiven;
    private double _grainOffset, _grainDuration = 0.020;
    private double _bufferPlayedFrames;
    private double _minPlaybackRate = 1.0;

    public AudioBufferSourceNode(BaseAudioContext context, AudioBufferSourceOptions? options = null) : base(context, 1)
    {
        playbackRate = new AudioParam(context, "AudioBufferSource.playbackRate", 1.0, float.MinValue, float.MaxValue, audioRate: false, rateFixed: true);
        detune = new AudioParam(context, "AudioBufferSource.detune", 0.0, float.MinValue, float.MaxValue, audioRate: false, rateFixed: true);
        if (options != null)
        {
            if (options.buffer != null)
                buffer = options.buffer;
            if (options.detune is double d)
                detune.value = d;
            if (options.loop is bool l)
                loop = l;
            if (options.loopEnd is double le)
                loopEnd = le;
            if (options.loopStart is double ls)
                loopStart = ls;
            if (options.playbackRate is double pr)
                playbackRate.value = pr;
        }
    }

    /// <summary>The buffer to play (may be set once to a non-null buffer, like JS).</summary>
    public AudioBuffer? buffer
    {
        get => _buffer;
        set
        {
            using (context.Mutate())
            {
                if (value != null && _bufferHasBeenSet)
                    throw new AudioException("InvalidStateError", "Cannot set buffer to non-null after it has been already been set to a non-null buffer");
                if (value == null)
                    _buffer = null;
                else
                {
                    _bufferHasBeenSet = true;
                    _buffer = value;
                    Outputs[0].SetNumberOfChannels(value.numberOfChannels);
                    if (_isGrain)
                        ClampGrainParameters();
                }
                UpdateEffectiveLoopPoints();
                _virtualReadIndex = 0;
                _bufferPlayedFrames = 0;
            }
        }
    }

    public bool loop
    {
        get => _isLooping;
        set
        {
            using (context.Mutate())
            {
                _isLooping = value;
                if (value)
                    _didSetLooping = true;
                UpdateEffectiveLoopPoints();
            }
        }
    }

    public double loopStart
    {
        get => _loopStart;
        set
        {
            using (context.Mutate())
            {
                _loopStart = value;
                UpdateEffectiveLoopPoints();
            }
        }
    }

    public double loopEnd
    {
        get => _loopEnd;
        set
        {
            using (context.Mutate())
            {
                _loopEnd = value;
                UpdateEffectiveLoopPoints();
            }
        }
    }

    public override void start(double when = 0)
    {
        using (context.Mutate())
            base.start(when);
    }

    /// <summary><c>start(when, offset)</c>: begin <paramref name="offset"/> seconds into the buffer.</summary>
    public void start(double when, double offset) => StartSource(when, offset, _buffer?.duration ?? 0, false);

    /// <summary><c>start(when, offset, duration)</c>: play <paramref name="duration"/> seconds of the buffer (loops count).</summary>
    public void start(double when, double offset, double duration) => StartSource(when, offset, duration, true);

    private void StartSource(double when, double grainOffset, double grainDuration, bool durationGiven)
    {
        using (context.Mutate())
        {
            if (State != PlaybackState.Unscheduled)
                throw new AudioException("InvalidStateError", "cannot call start more than once.");
            if (when < 0)
                throw new AudioException("RangeError", $"The start time provided ({when}) is less than the minimum bound (0).");
            if (grainOffset < 0)
                throw new AudioException("RangeError", $"The offset provided ({grainOffset}) is less than the minimum bound (0).");
            if (grainDuration < 0)
                throw new AudioException("RangeError", $"The duration provided ({grainDuration}) is less than the minimum bound (0).");
            context.ActiveSources.Add(this);
            MakeConnection();
            _isDurationGiven = durationGiven;
            _isGrain = true;
            _grainOffset = grainOffset;
            _grainDuration = grainDuration;
            StartTime = Math.Max(when, context.currentTime);
            if (_buffer != null)
                ClampGrainParameters();
            State = PlaybackState.Scheduled;
        }
    }

    private void ClampGrainParameters()
    {
        var b = _buffer!;
        double bufferDuration = b.duration;
        _grainOffset = Math.Clamp(_grainOffset, 0.0, bufferDuration);
        if (!_isDurationGiven)
            _grainDuration = double.PositiveInfinity;
        else
            _grainDuration = Math.Max(0.0, _grainDuration);
        if (playbackRate.IntrinsicValue == 1.0f && detune.IntrinsicValue == 0.0f)
            _virtualReadIndex = TimeToSampleFrame(_grainOffset, b.sampleRate, 0);
        else
            _virtualReadIndex = _grainOffset * b.sampleRate;
    }

    private void UpdateEffectiveLoopPoints()
    {
        if (_buffer == null)
        {
            _effectiveLoopStart = 0;
            _effectiveLoopEnd = 0;
            return;
        }
        double dur = _buffer.duration;
        if (!_isLooping)
        {
            _effectiveLoopStart = 0;
            _effectiveLoopEnd = dur;
            return;
        }
        double start = Math.Clamp(_loopStart, 0.0, dur);
        double end = _loopEnd;
        end = end == 0 ? dur : Math.Clamp(end, 0.0, dur);
        if (start < end)
        {
            _effectiveLoopStart = start;
            _effectiveLoopEnd = end;
        }
        else
        {
            _effectiveLoopStart = 0;
            _effectiveLoopEnd = dur;
        }
    }

    // ── rendering ───────────────────────────────────────────────────────────────────────────

    internal override bool PropagatesSilence => !IsPlayingOrScheduled || PendingBeyondQuantum;

    private int NumberOfChannelsOut => Outputs[0].NumberOfChannels;

    internal override void Process(int frames)
    {
        var output = Outputs[0].Bus;
        if (_buffer == null)
        {
            output.Zero();
            if (State != PlaybackState.Unscheduled)
                Finish();
            return;
        }
        if (NumberOfChannelsOut != _buffer.numberOfChannels)
        {
            output.Zero();
            return;
        }
        var (quantumFrameOffset, bufferFrames, startTimeOffset) = UpdateSchedulingInfo(frames, output);
        if (bufferFrames == 0)
        {
            output.Zero();
            return;
        }
        if (!RenderFromBuffer(output, quantumFrameOffset, bufferFrames, startTimeOffset))
        {
            output.Zero();
            return;
        }
        output.ClearSilentFlag();
    }

    private double ComputePlaybackRate()
    {
        double sampleRateFactor = 1.0;
        if (_buffer != null)
            sampleRateFactor = _buffer.sampleRate / context.SampleRateF;
        double basePlaybackRate = playbackRate.FinalValue();
        double final = sampleRateFactor * basePlaybackRate;
        final *= Fdlibm.pow(2, detune.FinalValue() / 1200f);
        final = Math.Clamp(final, -MaxRate, MaxRate);
        if (final < _minPlaybackRate)
            _minPlaybackRate = final;
        return final;
    }

    private bool RenderFromBuffer(AudioBus bus, int destinationFrameOffset, int numberOfFrames, double startTimeOffset)
    {
        var buf = _buffer!;
        int numberOfChannels = NumberOfChannelsOut;
        var dest = bus.Channels;
        if (destinationFrameOffset > 0)
            for (int i = 0; i < numberOfChannels; i++)
                Array.Clear(dest[i].Mutable, 0, destinationFrameOffset);

        int writeIndex = destinationFrameOffset;
        int bufferLength = buf.length;
        double bufferSampleRate = buf.sampleRate;
        double virtualStartFrame = _effectiveLoopStart * bufferSampleRate;
        double virtualEndFrame = _effectiveLoopEnd * bufferSampleRate;
        double virtualDeltaFrames = virtualEndFrame - virtualStartFrame;
        double rate = ComputePlaybackRate();
        if (Math.Abs(rate) > virtualDeltaFrames)
            return false;

        double virtualReadIndex = _virtualReadIndex;
        int framesToProcess = numberOfFrames;
        if (rate >= 0)
        {
            if (_isLooping && virtualReadIndex >= virtualEndFrame)
            {
                virtualReadIndex = virtualStartFrame;
                virtualReadIndex = Math.Min(virtualReadIndex, bufferLength - 1);
                _virtualReadIndex = virtualReadIndex;
            }
            if (startTimeOffset < 0 && rate != 0)
            {
                double skipped = Math.Abs(startTimeOffset * rate);
                virtualReadIndex += skipped;
                _bufferPlayedFrames += skipped;
            }
        }
        else
        {
            if (_isLooping && virtualReadIndex < virtualStartFrame)
            {
                virtualReadIndex = virtualStartFrame;
                _virtualReadIndex = virtualReadIndex;
            }
            if (startTimeOffset < 0)
            {
                double skipped = Math.Abs(startTimeOffset * rate);
                virtualReadIndex -= skipped;
                _bufferPlayedFrames += skipped;
            }
            while (framesToProcess > 0 && virtualReadIndex >= bufferLength)
            {
                for (int c = 0; c < numberOfChannels; c++)
                    dest[c].Mutable[writeIndex] = 0f;
                writeIndex++;
                virtualReadIndex += rate;
                framesToProcess--;
            }
        }

        bool stoppingThisQuantum = false;
        if (_isDurationGiven)
        {
            double maxSourceFrames = _grainDuration * bufferSampleRate;
            double sourceFramesLeft = maxSourceFrames - _bufferPlayedFrames;
            if (sourceFramesLeft <= 0.0)
            {
                framesToProcess = 0;
                stoppingThisQuantum = true;
            }
            else if (rate != 0.0)
            {
                double framesUntilLimit = Math.Ceiling(sourceFramesLeft / Math.Abs(rate));
                if (framesUntilLimit < framesToProcess)
                {
                    framesToProcess = (int)framesUntilLimit;
                    stoppingThisQuantum = true;
                }
            }
        }
        if (!_isLooping && ((rate >= 0 && virtualReadIndex >= bufferLength) || (rate < 0 && virtualReadIndex < 0)))
        {
            virtualReadIndex = Math.Clamp(virtualReadIndex, 0.0, bufferLength);
            framesToProcess = 0;
            stoppingThisQuantum = true;
        }

        if (rate == 1 && virtualReadIndex == Math.Floor(virtualReadIndex) &&
            virtualDeltaFrames == Math.Floor(virtualDeltaFrames) && virtualEndFrame == Math.Floor(virtualEndFrame))
            ProcessFastPath(virtualDeltaFrames, virtualEndFrame, bufferLength, numberOfChannels, framesToProcess, ref writeIndex, ref virtualReadIndex, dest);
        else
            ProcessInterpolatedPath(virtualStartFrame, virtualDeltaFrames, virtualEndFrame, bufferLength, numberOfChannels, rate,
                                    framesToProcess, ref writeIndex, ref virtualReadIndex, dest);

        bus.ClearSilentFlag();
        if (rate != 0)
        {
            int processed = writeIndex - destinationFrameOffset;
            _bufferPlayedFrames += processed * Math.Abs(rate);
        }
        if (stoppingThisQuantum)
        {
            int end = destinationFrameOffset + numberOfFrames;
            if (end > writeIndex)
                for (int c = 0; c < numberOfChannels; c++)
                    Array.Clear(dest[c].Mutable, writeIndex, end - writeIndex);
            Finish();
        }
        _virtualReadIndex = virtualReadIndex;
        return true;
    }

    private void RenderSilenceAndFinish(BusChannel[] dest, int numberOfChannels, int index, int frames)
    {
        if (frames > 0)
            for (int c = 0; c < numberOfChannels; c++)
                Array.Clear(dest[c].Mutable, index, frames);
        Finish();
    }

    private void ProcessFastPath(double virtualDeltaFrames, double virtualEndFrame, int bufferLength, int numberOfChannels,
                                 int framesToProcess, ref int writeIndex, ref double virtualReadIndex, BusChannel[] dest)
    {
        var src = _buffer!.Channels;
        uint readIndex = (uint)virtualReadIndex;
        uint deltaFrames = (uint)virtualDeltaFrames;
        uint endFrame = (uint)virtualEndFrame;
        while (framesToProcess > 0)
        {
            int framesToEnd = (int)(endFrame - readIndex);
            int framesThisTime = Math.Min(framesToProcess, framesToEnd);
            framesThisTime = Math.Max(0, framesThisTime);
            for (int c = 0; c < numberOfChannels; c++)
                Array.Copy(src[c], (int)readIndex, dest[c].Mutable, writeIndex, framesThisTime);
            writeIndex += framesThisTime;
            readIndex += (uint)framesThisTime;
            framesToProcess -= framesThisTime;
            double tempReadIndex = readIndex;
            if (deltaFrames <= 0)
            {
                Finish();
                break;
            }
            if (tempReadIndex >= endFrame)
            {
                if (!_isLooping)
                {
                    RenderSilenceAndFinish(dest, numberOfChannels, writeIndex, framesToProcess);
                    readIndex = Math.Min(readIndex, (uint)bufferLength);
                    break;
                }
                double overflow = tempReadIndex - endFrame;
                tempReadIndex = endFrame - deltaFrames + ((overflow) % (deltaFrames));
            }
            readIndex = (uint)tempReadIndex;
        }
        virtualReadIndex = readIndex;
    }

    private void ProcessInterpolatedPath(double virtualStartFrame, double virtualDeltaFrames, double virtualEndFrame, int bufferLength,
                                         int numberOfChannels, double rate, int framesToProcess, ref int writeIndex,
                                         ref double virtualReadIndex, BusChannel[] dest)
    {
        var src = _buffer!.Channels;
        uint maxIndex = (uint)(bufferLength - 1);
        for (int i = 0; i < framesToProcess; ++i)
        {
            int framesRemaining = framesToProcess - i - 1;
            uint readIndex = (uint)virtualReadIndex;
            double interpolationFactor = virtualReadIndex - readIndex;
            uint readIndex2 = readIndex + 1;
            if (_isLooping && readIndex < virtualEndFrame && readIndex2 >= virtualEndFrame)
            {
                double wrapped;
                if (virtualDeltaFrames >= 1.0)
                    wrapped = virtualReadIndex + 1.0 - virtualDeltaFrames;
                else if (virtualDeltaFrames > 0)
                    wrapped = virtualStartFrame + ((virtualReadIndex + 1.0 - virtualStartFrame) % (virtualDeltaFrames));
                else
                    wrapped = virtualStartFrame;
                readIndex2 = wrapped >= 0 ? (uint)wrapped : 0;
            }
            else if (readIndex2 >= (uint)bufferLength)
                readIndex2 = readIndex;
            readIndex = Math.Min(readIndex, maxIndex);
            readIndex2 = Math.Min(readIndex2, maxIndex);
            for (int c = 0; c < numberOfChannels; ++c)
            {
                var s = src[c];
                double sample;
                if (readIndex == readIndex2 && readIndex >= 1)
                {
                    double sample1 = s[readIndex - 1];
                    double sample2 = s[readIndex];
                    sample = sample2 + (sample2 - sample1) * interpolationFactor;
                }
                else
                {
                    double sample1 = s[readIndex];
                    double sample2 = s[readIndex2];
                    sample = (1.0 - interpolationFactor) * sample1 + interpolationFactor * sample2;
                }
                dest[c].Mutable[writeIndex] = ClampToFloat(sample);
            }
            ++writeIndex;
            virtualReadIndex += rate;
            if (virtualDeltaFrames <= 0)
            {
                Finish();
                break;
            }
            if (rate >= 0 && virtualReadIndex >= virtualEndFrame)
            {
                if (!_isLooping)
                {
                    RenderSilenceAndFinish(dest, numberOfChannels, writeIndex, framesRemaining);
                    virtualReadIndex = Math.Min(virtualReadIndex, bufferLength);
                    break;
                }
                double overflow = virtualReadIndex - virtualEndFrame;
                virtualReadIndex = virtualEndFrame - virtualDeltaFrames + ((overflow) % (virtualDeltaFrames));
            }
            else if (rate < 0 && virtualReadIndex < virtualStartFrame)
            {
                if (!_isLooping)
                {
                    RenderSilenceAndFinish(dest, numberOfChannels, writeIndex, framesRemaining);
                    virtualReadIndex = Math.Max(0.0, virtualReadIndex);
                    break;
                }
                double overflow = virtualStartFrame - virtualReadIndex;
                virtualReadIndex = virtualStartFrame + virtualDeltaFrames - ((overflow) % (virtualDeltaFrames));
            }
        }
    }

    private static float ClampToFloat(double d) => d >= float.MaxValue ? float.MaxValue : d <= float.MinValue ? float.MinValue : (float)d;

    internal override void HandleStoppableSourceNode()
    {
        if (EndTime != UnknownTime && context.CurrentTimeRender > EndTime)
        {
            Finish();
            return;
        }
        double minRate = _minPlaybackRate;
        bool isFinite = !_didSetLooping || _isDurationGiven;
        if (isFinite && _buffer != null && IsPlayingOrScheduled && minRate > 0)
        {
            double sourceDuration = _isDurationGiven ? _grainDuration : _buffer.duration;
            double actual = sourceDuration / minRate;
            double stopTime = StartTime + actual + ExtraStopFrames / context.SampleRateF;
            if (context.CurrentTimeRender > stopTime)
                Finish();
        }
    }
}
