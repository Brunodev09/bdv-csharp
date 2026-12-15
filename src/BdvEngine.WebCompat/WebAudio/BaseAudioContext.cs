using System.Collections.Concurrent;
using BdvEngine.WebAudio.Internal;

namespace BdvEngine.WebAudio;

/// <summary>
/// WebAudio <c>BaseAudioContext</c>: the node factories, <c>currentTime</c>, <c>sampleRate</c>,
/// <c>state</c>, <c>destination</c>, <c>listener</c> and <c>statechange</c>. Rendering runs in 128-frame
/// quanta like Chrome; <see cref="OfflineAudioContext"/> renders into a buffer, <see cref="AudioContext"/>
/// plays through the engine's OpenAL output.
/// </summary>
public abstract class BaseAudioContext
{
    /// <summary>Chrome's render quantum.</summary>
    public const int RenderQuantumFrames = 128;
    internal const int MaxNumberOfChannels = 32;

    /// <summary>Guards the graph: API calls lock it briefly; the renderer holds it for one quantum.</summary>
    internal readonly object GraphLock = new();

    /// <summary>Bumped by every graph / automation change (under <see cref="GraphLock"/>): dormant nodes
    /// (silent chains that would only repeat their silence) go back to work when it moves.</summary>
    internal long Epoch;

    /// <summary><c>using (ctx.Mutate()) { … }</c>: take the graph lock for a change (bumps <see cref="Epoch"/>).</summary>
    internal MutationScope Mutate()
    {
        Monitor.Enter(GraphLock);
        Epoch++;
        return new MutationScope(GraphLock);
    }

    internal readonly struct MutationScope : IDisposable
    {
        private readonly object _lock;
        public MutationScope(object l)
        {
            _lock = l;
        }
        public void Dispose() => Monitor.Exit(_lock);
    }
    private long _frame;
    internal readonly double SampleRateF;
    private string _state = "suspended";
    internal readonly List<AudioScheduledSourceNode> ActiveSources = new();
    internal readonly List<AudioNode> AutomaticPullNodes = new();
    internal readonly List<AudioNode> TailNodes = new();

    internal void AddTailNode(AudioNode n)
    {
        if (!TailNodes.Contains(n))
            TailNodes.Add(n);
    }
    /// <summary>[perf-mem] Outputs of collected nodes (their finalizer), disconnected at the next quantum.</summary>
    internal readonly ConcurrentQueue<AudioNodeOutput[]> DisposedOutputs = new();

    /// <summary>[perf-mem] Diagnostics: the nodes reachable backwards from the destination (enabled and disabled
    /// connections), by type and state — what the graph keeps alive.</summary>
    public string GraphCensus()
    {
        using (Mutate())
        {
            var seen = new HashSet<AudioNode>(ReferenceEqualityComparer.Instance);
            var stack = new Stack<AudioNode>();
            stack.Push(destination);
            foreach (var n in AutomaticPullNodes)
                stack.Push(n);
            foreach (var n in TailNodes)
                stack.Push(n);
            foreach (var n in ActiveSources)
                stack.Push(n);
            var by = new Dictionary<string, (int N, long Bytes)>();
            while (stack.Count > 0)
            {
                var n = stack.Pop();
                if (!seen.Add(n))
                    continue;
                long bytes = 0;
                if (n is AudioBufferSourceNode bs && bs.buffer is { } b)
                    bytes = 4L * b.length * b.numberOfChannels;
                string state = n is AudioScheduledSourceNode sn ? sn.State.ToString() : "";
                bool anyIn = false;
                foreach (var i in n.Inputs)
                if (i.Outputs.Count > 0)
                    anyIn = true;
                string k = $"{n.GetType().Name} {state} disabled={n.IsDisabled} ref={Math.Min(n.ConnectionRefCount, 2)} enabledIn={anyIn}";
                by.TryGetValue(k, out var v);
                by[k] = (v.N + 1, v.Bytes + bytes);
                foreach (var i in n.Inputs)
                {
                    foreach (var o in i.Outputs)
                        stack.Push(o.Node);
                }
                foreach (var o in n.Outputs)
                foreach (var i in o.ConnectedInputs)
                    stack.Push(i.Node);
            }
            var sb = new System.Text.StringBuilder($"[audio-graph] {seen.Count} nodes reachable; active sources {ActiveSources.Count}, tail {TailNodes.Count}\n");
            foreach (var (k, (n, bytes)) in by.OrderByDescending(x => x.Value.N))
                sb.Append($"[audio-graph] {n,6}  {bytes / 1048576.0,7:F1} MB  {k}\n");
            return sb.ToString();
        }
    }
    internal readonly ConcurrentQueue<Action> MainThreadEvents = new();
    private readonly List<Action> _stateListeners = new();
    private Dictionary<string, PeriodicWave>? _basicWaves;

    public AudioDestinationNode destination
    {
        get;
    }
    public AudioListener listener
    {
        get;
    }

    /// <summary><c>ctx.onstatechange = () => ...</c></summary>
    public Action? onstatechange;

    internal BaseAudioContext(double sampleRate, int destinationChannels)
    {
        SampleRateF = (float)sampleRate;
        destination = new AudioDestinationNode(this, destinationChannels);
        listener = new AudioListener(this);
    }

    public double sampleRate => SampleRateF;

    /// <summary>Seconds of audio rendered so far (the render clock).</summary>
    public double currentTime => Volatile.Read(ref _frame) / SampleRateF;

    /// <summary>"suspended", "running" or "closed".</summary>
    public string state => _state;

    internal long CurrentSampleFrame => _frame;
    internal double CurrentTimeRender => _frame / SampleRateF;

    public void addEventListener(string type, Action listener)
    {
        if (type == "statechange")
        lock (_stateListeners)
            _stateListeners.Add(listener);
    }

    public void addEventListener(string type, Action<object> listener) => addEventListener(type, () => listener(this));

    public void removeEventListener(string type, Action listener)
    {
        if (type == "statechange")
        lock (_stateListeners)
            _stateListeners.Remove(listener);
    }

    internal void SetState(string s)
    {
        if (_state == "closed" || _state == s)
            return;
        _state = s;
        QueueMainThread(FireStateChange);
    }

    private void FireStateChange()
    {
        onstatechange?.Invoke();
        Action[] ls;
        lock (_stateListeners)
            ls = _stateListeners.ToArray();
        foreach (var l in ls)
            l();
    }

    /// <summary>Queue a callback for the "main thread" (offline: right after the current quantum;
    /// live: the next <see cref="AudioContext.dispatchEvents"/> / engine frame).</summary>
    internal virtual void QueueMainThread(Action a) => MainThreadEvents.Enqueue(a);

    // ── factories (JS names) ─────────────────────────────────────────────────────────────────

    public GainNode createGain() => new(this);
    public OscillatorNode createOscillator() => new(this);
    public AudioBufferSourceNode createBufferSource() => new(this);
    public BiquadFilterNode createBiquadFilter() => new(this);
    public StereoPannerNode createStereoPanner() => new(this);
    public ConvolverNode createConvolver() => new(this);
    public DynamicsCompressorNode createDynamicsCompressor() => new(this);
    public AnalyserNode createAnalyser() => new(this);
    public ConstantSourceNode createConstantSource() => new(this);
    public DelayNode createDelay(double maxDelayTime = 1) => new(this, new DelayOptions { maxDelayTime = maxDelayTime });
    public ChannelSplitterNode createChannelSplitter(int numberOfOutputs = 6) => new(this, new ChannelSplitterOptions { numberOfOutputs = numberOfOutputs });
    public ChannelMergerNode createChannelMerger(int numberOfInputs = 6) => new(this, new ChannelMergerOptions { numberOfInputs = numberOfInputs });
    public WaveShaperNode createWaveShaper() => new(this);
    public PannerNode createPanner() => new(this);
    /// <summary><c>ctx.audioWorklet</c>: register processors, then <c>new AudioWorkletNode(ctx, name, options)</c>.</summary>
    public AudioWorklet audioWorklet { get; } = new();
    /// <summary><c>createIIRFilter(feedforward, feedback)</c> (1–20 coefficients each; feedback[0] ≠ 0).</summary>
    public IIRFilterNode createIIRFilter(double[] feedforward, double[] feedback) => new(this, new IIRFilterOptions { feedforward = feedforward, feedback = feedback });
    public IIRFilterNode createIIRFilter(IEnumerable<double> feedforward, IEnumerable<double> feedback) => createIIRFilter(feedforward.ToArray(), feedback.ToArray());

    /// <summary><c>ctx.createBuffer(channels, length, sampleRate)</c> (JS numbers).</summary>
    public AudioBuffer createBuffer(double numberOfChannels, double length, double sampleRate)
        => new((int)numberOfChannels, (int)length, sampleRate);

    public PeriodicWave createPeriodicWave(float[] real, float[] imag, PeriodicWaveConstraints? constraints = null)
        => new(this, new PeriodicWaveOptions { real = real, imag = imag, disableNormalization = constraints?.disableNormalization ?? false });
    public PeriodicWave createPeriodicWave(double[] real, double[] imag, PeriodicWaveConstraints? constraints = null)
        => createPeriodicWave(Array.ConvertAll(real, v => (float)v), Array.ConvertAll(imag, v => (float)v), constraints);
    public PeriodicWave createPeriodicWave(BdvEngine.Three.Float32Array real, BdvEngine.Three.Float32Array imag, PeriodicWaveConstraints? constraints = null)
        => new(this, new PeriodicWaveOptions { real = real, imag = imag, disableNormalization = constraints?.disableNormalization ?? false });

    /// <summary>
    /// <c>decodeAudioData</c>: WAV, MP3 (MPEG-1/2/2.5 Layer III, CBR/VBR, gapless via LAME/Xing) and Ogg Vorbis, decoded by
    /// the engine's native decoders (<see cref="BdvEngine.AudioCodecs"/>), then exactly what Chrome does to the result:
    /// MP3 samples clamped to [-1, 1] (Vorbis keeps its overshoot, as in Chrome), and — when the file's rate differs from the context's — every channel resampled to
    /// the context rate with Chrome's decode-time sinc resampler. Measured against Chrome's own <c>decodeAudioData</c>
    /// by tools/check_audio_codecs.cs. Rejects (like the browser's promise) with an <see cref="AudioException"/>
    /// named "EncodingError" for data it can't decode.
    /// </summary>
    public Task<AudioBuffer> decodeAudioData(byte[] data) => decodeAudioData(data, null, null);

    /// <summary><c>decodeAudioData(buffer, success, error)</c>: the legacy callback form (both callbacks run on the
    /// "main thread", after the returned task completes).</summary>
    public Task<AudioBuffer> decodeAudioData(byte[] data, Action<AudioBuffer>? successCallback, Action<object>? errorCallback = null)
    {
        AudioBuffer b;
        try
        {
            b = DecodeToBuffer(data, (float)SampleRateF);
        }
        catch (Exception e)
        {
            var err = e as AudioException ?? new AudioException("EncodingError", "Unable to decode audio data: " + e.Message);
            if (errorCallback != null)
                QueueMainThread(() => errorCallback(err));
            return Task.FromException<AudioBuffer>(err);
        }
        if (successCallback != null)
            QueueMainThread(() => successCallback(b));
        return Task.FromResult(b);
    }

    /// <summary><c>decodeAudioData</c> on a worker thread (the browser decodes off the main thread too): for long files.</summary>
    public Task<AudioBuffer> decodeAudioDataAsync(byte[] data) => Task.Run(() => DecodeToBuffer(data, (float)SampleRateF));

    /// <summary>The decode + Chrome's post-processing (clamp, resample to <paramref name="contextRate"/>).</summary>
    internal static AudioBuffer DecodeToBuffer(byte[] data, float contextRate)
    {
        if (data == null || data.Length == 0)
            throw new AudioException("EncodingError", "Unable to decode audio data");
        if (BdvEngine.AudioCodecs.Sniff(data) == BdvEngine.AudioFormat.Unknown)
            throw new AudioException("EncodingError", "Unable to decode audio data");
        var d = BdvEngine.AudioCodecs.Decode(data);
        int channels = Math.Max(1, d.Channels.Length);
        if (d.Frames == 0)
            throw new AudioException("EncodingError", "Unable to decode audio data");
        // Chrome takes interleaved float from decoders that offer it (FFmpeg's MP3 decoder) and converts with clamping
        // to [-1, 1]; planar-only decoders (Vorbis) are copied as they are, overshoot included
        if (d.Format == BdvEngine.AudioFormat.Mp3)
            foreach (var ch in d.Channels)
                for (int i = 0; i < ch.Length; i++)
                {
                    float v = ch[i];
                    if (v > 1f)
                        ch[i] = 1f;
                    else if (v < -1f)
                        ch[i] = -1f;
                }
        double srcRate = d.SampleRate, dstRate = contextRate;
        float[][] chans = d.Channels;
        if (srcRate != dstRate)
        {
            bool silent = true;
            foreach (var ch in chans)
            {
                foreach (var v in ch)
                if (v != 0)
                {
                    silent = false;
                    break;
                }
                if (!silent)
                    break;
            }
            double ratio = srcRate / dstRate;
            var outCh = new float[channels][];
            for (int c = 0; c < channels; c++)
                outCh[c] = silent ? new float[(int)(chans[c].Length / ratio)] : new SincResampler(ratio).Process(chans[c]);
            chans = outCh;
        }
        var b = new AudioBuffer(channels, Math.Max(1, chans[0].Length), dstRate);
        for (int c = 0; c < channels; c++)
            Array.Copy(chans[c], b.Channels[c], chans[c].Length);
        return b;
    }

    internal PeriodicWave BasicWave(string type)
    {
        lock (GraphLock)
        {
            _basicWaves ??= new();
            if (!_basicWaves.TryGetValue(type, out var w))
            {
                w = PeriodicWave.CreateBasic(this, type);
                _basicWaves[type] = w;
            }
            return w;
        }
    }

    // ── rendering ────────────────────────────────────────────────────────────────────────────

    /// <summary>Render one quantum into <paramref name="output"/> (graph lock held by the caller).
    /// Returns callbacks to run on the "main thread" (onended, ...).</summary>
    internal void RenderQuantum(AudioBus output)
    {
        var bus = destination.Inputs[0].Pull(RenderQuantumFrames);
        if (!ReferenceEquals(bus, output))
            output.CopyFrom(bus);
        for (int i = 0; i < AutomaticPullNodes.Count; i++)
        {
            var n = AutomaticPullNodes[i];
            if (!n.Outputs[0].IsConnected)
                n.ProcessIfNecessary(RenderQuantumFrames);
        }
        // HandlePostRenderTasks: stoppable sources, release finished ones.
        for (int i = ActiveSources.Count - 1; i >= 0; i--)
        {
            var src = ActiveSources[i];
            if (src.IsFinishedForContext)
            {
                ActiveSources.RemoveAt(i);
                src.BreakConnection();
            }
        }
        for (int i = 0; i < ActiveSources.Count; i++)
            ActiveSources[i].HandleStoppableSourceNode();
        for (int i = TailNodes.Count - 1; i >= 0; i--)
        {
            var n = TailNodes[i];
            if (n.PropagatesSilence)
            {
                TailNodes.RemoveAt(i);
                n.DisableOutputs();
            }
        }
        // [perf-mem] nodes the game dropped and the GC collected (AudioNode's finalizer): their connections go (Chrome:
        // AudioHandler::Dispose at the next graph lock) — realtime contexts only (an offline render keeps its whole graph)
        while (DisposedOutputs.TryDequeue(out var outs))
        foreach (var o in outs)
            AudioNode.DisposeOutput(o);
        Volatile.Write(ref _frame, _frame + RenderQuantumFrames);
    }

    /// <summary>Run queued main-thread callbacks (event handlers). Handlers run outside the graph lock.</summary>
    internal int DrainMainThreadEvents()
    {
        int n = 0;
        while (MainThreadEvents.TryDequeue(out var a))
        {
            n++;
            try
            {
                a();
            }
            catch (Exception e) { Console.WriteLine($"[webaudio] event handler threw: {e.Message}"); }
        }
        return n;
    }

    internal void ResetClockForTests(long frame) => _frame = frame;
}

/// <summary><c>ctx.destination</c>: the context's output (channelCount = the context's channels,
/// mode "explicit", so everything connected is up/down-mixed to it).</summary>
public sealed class AudioDestinationNode : AudioNode
{
    public int maxChannelCount
    {
        get;
    }

    internal AudioDestinationNode(BaseAudioContext ctx, int channels) : base(ctx, 1, 0, 1, channels)
    {
        maxChannelCount = channels;
        ChannelCountModeValue = "explicit";
        Inputs[0].UpdateInternalBus();
    }

    internal override void SetChannelCount(int count)
    {
        if (count < 1 || count > maxChannelCount)
            throw new AudioException("IndexSizeError", $"The channel count provided ({count}) is outside the range [1, {maxChannelCount}].");
        base.SetChannelCount(count);
    }

    internal override void Process(int frames)
    {
    }
}

/// <summary><c>ctx.listener</c> (positions for <see cref="PannerNode"/>).</summary>
public sealed class AudioListener
{
    public AudioParam positionX
    {
        get;
    }
    public AudioParam positionY
    {
        get;
    }
    public AudioParam positionZ
    {
        get;
    }
    public AudioParam forwardX
    {
        get;
    }
    public AudioParam forwardY
    {
        get;
    }
    public AudioParam forwardZ
    {
        get;
    }
    public AudioParam upX
    {
        get;
    }
    public AudioParam upY
    {
        get;
    }
    public AudioParam upZ
    {
        get;
    }

    internal AudioListener(BaseAudioContext ctx)
    {
        const float big = float.MaxValue;
        positionX = new AudioParam(ctx, "AudioListener.positionX", 0, -big, big);
        positionY = new AudioParam(ctx, "AudioListener.positionY", 0, -big, big);
        positionZ = new AudioParam(ctx, "AudioListener.positionZ", 0, -big, big);
        forwardX = new AudioParam(ctx, "AudioListener.forwardX", 0, -big, big);
        forwardY = new AudioParam(ctx, "AudioListener.forwardY", 0, -big, big);
        forwardZ = new AudioParam(ctx, "AudioListener.forwardZ", -1, -big, big);
        upX = new AudioParam(ctx, "AudioListener.upX", 0, -big, big);
        upY = new AudioParam(ctx, "AudioListener.upY", 1, -big, big);
        upZ = new AudioParam(ctx, "AudioListener.upZ", 0, -big, big);
    }

    public void setPosition(double x, double y, double z)
    {
        positionX.value = x;
        positionY.value = y;
        positionZ.value = z;
    }
    public void setOrientation(double x, double y, double z, double xUp, double yUp, double zUp)
    {
        forwardX.value = x;
        forwardY.value = y;
        forwardZ.value = z;
        upX.value = xUp;
        upY.value = yUp;
        upZ.value = zUp;
    }
}
