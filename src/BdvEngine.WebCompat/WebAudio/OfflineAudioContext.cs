using BdvEngine.WebAudio.Internal;

namespace BdvEngine.WebAudio;

public sealed class OfflineAudioContextOptions
{
    public double numberOfChannels = 1;
    public double length;
    public double sampleRate;
}

/// <summary>The <c>complete</c> event of an offline render.</summary>
public sealed class OfflineAudioCompletionEvent
{
    public AudioBuffer renderedBuffer
    {
        get;
    }
    internal OfflineAudioCompletionEvent(AudioBuffer b)
    {
        renderedBuffer = b;
    }
}

/// <summary>
/// WebAudio <c>OfflineAudioContext</c>: renders the graph as fast as possible into an
/// <see cref="AudioBuffer"/> of <c>length</c> frames, in 128-frame quanta like Chrome.
/// <code>
/// var oc = new OfflineAudioContext(2, Math.ceil(seconds * sr), sr);
/// ... build the graph exactly as in TS ...
/// AudioBuffer buf = await oc.startRendering();     // completes synchronously (the Task is already done)
/// </code>
/// <para><c>startRendering()</c> renders on the calling thread. Event handlers (<c>onended</c>,
/// <c>statechange</c>) run when the render completes — what Chrome does in practice, because its offline
/// render outruns the main thread (so an <c>onended</c> that disconnects a filter never cuts its tail);
/// set <see cref="dispatchEventsDuringRender"/> to run them right after the quantum they happened in.
/// <c>suspend(t)</c> resolves when rendering reaches <c>t</c> (pending events run first, then its
/// continuation, inline; rendering then carries on). <see cref="startRenderingAsync"/> renders on a
/// worker thread instead.</para>
/// </summary>
public sealed class OfflineAudioContext : BaseAudioContext
{
    private readonly int _channels, _length;
    private bool _started;
    private readonly SortedDictionary<long, TaskCompletionSource> _suspends = new();
    private readonly List<Action<OfflineAudioCompletionEvent>> _completeListeners = new();

    /// <summary><c>oncomplete = e => e.renderedBuffer</c></summary>
    public Action<OfflineAudioCompletionEvent>? oncomplete;

    /// <summary>Engine extension: run event handlers between quanta (right after the quantum an event
    /// happened in) instead of when the render completes. Default false (Chrome-like).</summary>
    public bool dispatchEventsDuringRender;

    public OfflineAudioContext(double numberOfChannels, double length, double sampleRate)
        : base(ValidateRate(sampleRate), ValidateChannels(numberOfChannels))
    {
        _channels = (int)numberOfChannels;
        _length = (int)length;
        if (_length < 1)
            throw new AudioException("NotSupportedError", $"The number of frames provided ({length}) is less than the minimum bound (1).");
    }

    public OfflineAudioContext(OfflineAudioContextOptions options)
        : this(options.numberOfChannels, options.length, options.sampleRate) { }

    /// <summary>Anonymous-object form: <c>new OfflineAudioContext(new { numberOfChannels = 2, length = n, sampleRate = 44100 })</c>.</summary>
    public OfflineAudioContext(object options) : this(FromObject(options)) { }

    private static OfflineAudioContextOptions FromObject(object o)
    {
        if (o is OfflineAudioContextOptions oo)
            return oo;
        var r = new OfflineAudioContextOptions();
        foreach (var (name, v) in OptionMembers.Of(o))
        {
            double d = Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture);
            if (name == "numberOfChannels")
                r.numberOfChannels = d;
            else if (name == "length")
                r.length = d;
            else if (name == "sampleRate")
                r.sampleRate = d;
        }
        return r;
    }

    private static double ValidateRate(double sr)
    {
        if (!(sr >= 3000 && sr <= 768000))
            throw new AudioException("NotSupportedError", $"The sampleRate provided ({sr}) is outside the range [3000, 768000].");
        return sr;
    }

    private static int ValidateChannels(double n)
    {
        int c = (int)n;
        if (c < 1 || c > MaxNumberOfChannels)
            throw new AudioException("NotSupportedError", $"The number of channels provided ({n}) is outside the range [1, {MaxNumberOfChannels}].");
        return c;
    }

    public int length => _length;

    public void addEventListener(string type, Action<OfflineAudioCompletionEvent> listener)
    {
        if (type == "complete")
            _completeListeners.Add(listener);
    }

    /// <summary>Render everything; the returned Task is already completed.</summary>
    public Task<AudioBuffer> startRendering()
    {
        if (_started)
            throw new AudioException("InvalidStateError", "cannot call startRendering more than once");
        _started = true;
        return Task.FromResult(RenderAll());
    }

    /// <summary>Render on a thread-pool thread (event handlers run on that thread).</summary>
    public Task<AudioBuffer> startRenderingAsync()
    {
        if (_started)
            throw new AudioException("InvalidStateError", "cannot call startRendering more than once");
        _started = true;
        return Task.Run(RenderAll);
    }

    /// <summary><c>suspend(t)</c>: resolves when the render reaches <paramref name="suspendTime"/> (quantum-aligned).</summary>
    public Task suspend(double suspendTime)
    {
        if (suspendTime < 0)
            throw new AudioException("InvalidStateError", $"negative suspend time ({suspendTime}) is not allowed");
        if (state == "closed")
            throw new AudioException("InvalidStateError", "the rendering is already finished");
        if (_length / SampleRateF <= suspendTime)
            throw new AudioException("InvalidStateError", $"cannot schedule a suspend at {suspendTime} seconds because it is greater than or equal to the total render duration");
        long frame = (long)(suspendTime * SampleRateF);
        frame = (frame + RenderQuantumFrames - 1) / RenderQuantumFrames * RenderQuantumFrames;   // round up (Chrome)
        lock (GraphLock)
        {
            if (frame < CurrentSampleFrame)
                throw new AudioException("InvalidStateError", "cannot schedule a suspend in the past");
            if (_suspends.ContainsKey(frame))
                throw new AudioException("InvalidStateError", $"cannot schedule more than one suspend at frame {frame}");
            var tcs = new TaskCompletionSource();
            _suspends[frame] = tcs;
            return tcs.Task;
        }
    }

    /// <summary>Offline <c>resume()</c>: rendering continues by itself after a suspend; this resolves at once.</summary>
    public Task resume() => Task.CompletedTask;

    private AudioBuffer RenderAll()
    {
        SetState("running");
        var target = new AudioBuffer(_channels, _length, SampleRateF);
        var bus = new AudioBus(_channels, RenderQuantumFrames);
        int processed = 0;
        while (processed < _length)
        {
            TaskCompletionSource? suspend = null;
            lock (GraphLock)
            {
                if (_suspends.Count > 0)
                {
                    var first = _suspends.First();
                    if (first.Key <= CurrentSampleFrame)
                    {
                        suspend = first.Value;
                        _suspends.Remove(first.Key);
                    }
                }
            }
            if (suspend != null)
            {
                DrainMainThreadEvents();
                suspend.SetResult();
            }
            lock (GraphLock)
                RenderQuantum(bus);
            int n = Math.Min(RenderQuantumFrames, _length - processed);
            for (int c = 0; c < _channels; c++)
                Array.Copy(bus.Channel(c).Data, 0, target.Channels[c], processed, n);
            processed += n;
            if (dispatchEventsDuringRender && !MainThreadEvents.IsEmpty)
                DrainMainThreadEvents();
        }
        SetState("closed");
        DrainMainThreadEvents();
        var ev = new OfflineAudioCompletionEvent(target);
        oncomplete?.Invoke(ev);
        foreach (var l in _completeListeners)
            l(ev);
        return target;
    }
}
