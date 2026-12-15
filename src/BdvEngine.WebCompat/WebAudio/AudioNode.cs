using BdvEngine.WebAudio.Internal;

namespace BdvEngine.WebAudio;

/// <summary>A WebAudio DOMException (<c>e.name</c> is "InvalidStateError", "InvalidAccessError",
/// "IndexSizeError", "NotSupportedError", "RangeError", ...). Ported <c>try { ... } catch { }</c> blocks
/// catch it as any exception.</summary>
public sealed class AudioException : Exception
{
    public string name
    {
        get;
    }
    public AudioException(string name, string message) : base($"{name}: {message}") { this.name = name; }
}

/// <summary>
/// WebAudio <c>AudioNode</c>: <c>connect</c> / <c>disconnect</c> (every overload), <c>channelCount</c>,
/// <c>channelCountMode</c>, <c>channelInterpretation</c>, with Chrome's mixing rules (inputs sum with
/// "speakers" up/down-mixing; mono stays mono through max-mode nodes until something up-mixes it).
/// Rendering is Chrome's pull model: each node processes once per 128-frame quantum, and a node whose
/// inputs are silent stops processing once its tail time has passed.
/// </summary>
public abstract class AudioNode
{
    /// <summary>The context this node belongs to.</summary>
    public BaseAudioContext context
    {
        get;
    }

    internal readonly AudioNodeInput[] Inputs;
    internal readonly AudioNodeOutput[] Outputs;
    internal int ChannelCountValue;
    internal string ChannelCountModeValue = "max";
    internal ChannelInterpretation Interpretation = ChannelInterpretation.Speakers;
    private long _lastProcessedFrame = -1;
    private double _lastNonSilentTime;

    internal AudioNode(BaseAudioContext context, int inputs, int outputs, int outputChannels = 1, int channelCount = 2)
    {
        this.context = context;
        Inputs = new AudioNodeInput[inputs];
        for (int i = 0; i < inputs; i++)
            Inputs[i] = new AudioNodeInput(this, i);
        Outputs = new AudioNodeOutput[outputs];
        for (int i = 0; i < outputs; i++)
            Outputs[i] = new AudioNodeOutput(this, i, outputChannels);
        ChannelCountValue = channelCount;
        // (an offline render's graph dies with its context: nothing to hand back)
        if (outputs == 0 || context is not AudioContext)
            GC.SuppressFinalize(this);
    }

    /// <summary>[perf-mem] Chrome's <c>AudioHandler::Dispose</c>. The graph references an upstream node only through
    /// connections a downstream input holds; once that connection is disabled (its sources finished) the reference is
    /// weak (<see cref="AudioNodeInput.DisabledOutputs"/>), so a node the game no longer holds is collected — and, as when
    /// Oilpan collects a Blink AudioNode, its connections are then removed on the render thread
    /// (<see cref="BaseAudioContext.RenderQuantum"/>): each downstream node loses a connection count and disables in turn
    /// when it was the last. Without this a node fed by two finished one-shot chains (a filter after a noise burst and its
    /// click) stayed enabled forever, holding everything after it: 220 MB after a winning MOTHLIGHT session.</summary>
    ~AudioNode()
    {
        context.DisposedOutputs.Enqueue(Outputs);
    }

    /// <summary>[perf-mem] Remove a collected node's connections (graph lock held): Blink's
    /// <c>AudioNodeOutput::DisconnectAll</c> → <c>AudioNodeInput::Disconnect</c> + <c>BreakConnectionWithLock</c>.</summary>
    internal static void DisposeOutput(AudioNodeOutput o)
    {
        foreach (var i in o.ConnectedInputs.ToArray())
        {
            bool wasEnabled = i.Outputs.Remove(o);
            if (!wasEnabled)
                i.DisabledOutputs.Remove(o);   // (a collected node's weak entry is already gone)
            o.ConnectedInputs.Remove(i);
            if (wasEnabled)
                i.Node.CheckNumberOfChannelsForInput(i);
            i.Node.BreakConnection();
        }
        foreach (var p in o.ConnectedParams.ToArray())
        {
            p.Inputs.Remove(o);
            o.ConnectedParams.Remove(p);
        }
    }

    public int numberOfInputs => Inputs.Length;
    public int numberOfOutputs => Outputs.Length;

    public int channelCount
    {
        get => ChannelCountValue;
        set
        {
            using (context.Mutate())
                SetChannelCount(value);
        }
    }

    /// <summary><c>"max"</c>, <c>"clamped-max"</c> or <c>"explicit"</c>.</summary>
    public string channelCountMode
    {
        get => ChannelCountModeValue;
        set
        {
            using (context.Mutate())
                SetChannelCountMode(value);
        }
    }

    /// <summary><c>"speakers"</c> or <c>"discrete"</c>.</summary>
    public string channelInterpretation
    {
        get => Interpretation == ChannelInterpretation.Speakers ? "speakers" : "discrete";
        set
        {
            using (context.Mutate())
            {
                if (value == "speakers")
                    Interpretation = ChannelInterpretation.Speakers;
                else if (value == "discrete")
                    Interpretation = ChannelInterpretation.Discrete;
            }
        }
    }

    internal virtual void SetChannelCount(int count)
    {
        if (count <= 0 || count > BaseAudioContext.MaxNumberOfChannels)
            throw new AudioException("NotSupportedError", $"The channel count provided ({count}) is outside the range [1, {BaseAudioContext.MaxNumberOfChannels}].");
        if (ChannelCountValue != count)
        {
            ChannelCountValue = count;
            if (ChannelCountModeValue != "max")
                UpdateChannelsForInputs();
        }
    }

    internal virtual void SetChannelCountMode(string mode)
    {
        if (mode != "max" && mode != "clamped-max" && mode != "explicit")
            return;
        if (mode != ChannelCountModeValue)
        {
            ChannelCountModeValue = mode;
            UpdateChannelsForInputs();
        }
    }

    internal void UpdateChannelsForInputs()
    {
        foreach (var input in Inputs)
            CheckNumberOfChannelsForInput(input);
    }

    // ── connect / disconnect ────────────────────────────────────────────────────────────────

    /// <summary><c>a.connect(b)</c> — returns <paramref name="destination"/> so calls chain:
    /// <c>src.connect(filter).connect(ctx.destination)</c>.</summary>
    public AudioNode connect(AudioNode destination, int output = 0, int input = 0)
    {
        if (destination == null)
            throw new ArgumentNullException(nameof(destination));
        if (output < 0 || output >= Outputs.Length)
            throw new AudioException("IndexSizeError", $"output index ({output}) exceeds number of outputs ({Outputs.Length}).");
        if (input < 0 || input >= destination.Inputs.Length)
            throw new AudioException("IndexSizeError", $"input index ({input}) exceeds number of inputs ({destination.Inputs.Length}).");
        if (!ReferenceEquals(destination.context, context))
            throw new AudioException("InvalidAccessError", "cannot connect to an AudioNode belonging to a different audio context.");
        using (context.Mutate())
        {
            var o = Outputs[output];
            var i = destination.Inputs[input];
            if (!i.Outputs.Contains(o) && !i.DisabledOutputs.Contains(o))
            {
                if (o.IsEnabled)
                    i.Outputs.Add(o);
                else
                    i.DisabledOutputs.Add(o);
                o.ConnectedInputs.Add(i);
                if (o.IsEnabled)
                    destination.CheckNumberOfChannelsForInput(i);
                destination.OnInputConnected(i);
                destination.MakeConnection();
            }
        }
        return destination;
    }

    /// <summary><c>a.connect(param)</c>: audio-rate modulation of an AudioParam (summed with its value).</summary>
    public void connect(AudioParam destination, int output = 0)
    {
        if (destination == null)
            throw new ArgumentNullException(nameof(destination));
        if (output < 0 || output >= Outputs.Length)
            throw new AudioException("IndexSizeError", $"output index ({output}) exceeds number of outputs ({Outputs.Length}).");
        if (!ReferenceEquals(destination.Context, context))
            throw new AudioException("InvalidAccessError", "cannot connect to an AudioParam belonging to a different audio context.");
        using (context.Mutate())
        {
            var o = Outputs[output];
            if (!destination.Inputs.Contains(o))
            {
                destination.Inputs.Add(o);
                o.ConnectedParams.Add(destination);
            }
        }
    }

    /// <summary>Disconnect every outgoing connection.</summary>
    public void disconnect()
    {
        using (context.Mutate())
            foreach (var o in Outputs)
                DisconnectAll(o);
    }

    /// <summary>Disconnect every connection of output <paramref name="output"/>.</summary>
    public void disconnect(int output)
    {
        if (output < 0 || output >= Outputs.Length)
            throw new AudioException("IndexSizeError", $"output index ({output}) exceeds number of outputs ({Outputs.Length}).");
        using (context.Mutate())
            DisconnectAll(Outputs[output]);
    }

    /// <summary>Disconnect every connection to <paramref name="destination"/> (throws InvalidAccessError if
    /// there is none).</summary>
    public void disconnect(AudioNode destination)
    {
        using (context.Mutate())
        {
            bool any = false;
            foreach (var o in Outputs)
                foreach (var i in destination.Inputs)
                    any |= Disconnect(o, i);
            if (!any)
                throw new AudioException("InvalidAccessError", "the given destination is not connected.");
        }
    }

    public void disconnect(AudioNode destination, int output)
    {
        if (output < 0 || output >= Outputs.Length)
            throw new AudioException("IndexSizeError", $"output index ({output}) exceeds number of outputs ({Outputs.Length}).");
        using (context.Mutate())
        {
            bool any = false;
            foreach (var i in destination.Inputs)
                any |= Disconnect(Outputs[output], i);
            if (!any)
                throw new AudioException("InvalidAccessError", "output is not connected to the given destination.");
        }
    }

    public void disconnect(AudioNode destination, int output, int input)
    {
        if (output < 0 || output >= Outputs.Length)
            throw new AudioException("IndexSizeError", $"output index ({output}) exceeds number of outputs ({Outputs.Length}).");
        if (input < 0 || input >= destination.Inputs.Length)
            throw new AudioException("IndexSizeError", $"input index ({input}) exceeds number of inputs ({destination.Inputs.Length}).");
        using (context.Mutate())
        {
            if (!Disconnect(Outputs[output], destination.Inputs[input]))
                throw new AudioException("InvalidAccessError", "output is not connected to the input of the destination.");
        }
    }

    public void disconnect(AudioParam destination)
    {
        using (context.Mutate())
        {
            bool any = false;
            foreach (var o in Outputs)
                any |= Disconnect(o, destination);
            if (!any)
                throw new AudioException("InvalidAccessError", "the given AudioParam is not connected.");
        }
    }

    public void disconnect(AudioParam destination, int output)
    {
        if (output < 0 || output >= Outputs.Length)
            throw new AudioException("IndexSizeError", $"output index ({output}) exceeds number of outputs ({Outputs.Length}).");
        using (context.Mutate())
        {
            if (!Disconnect(Outputs[output], destination))
                throw new AudioException("InvalidAccessError", "specified output is not connected to the given AudioParam.");
        }
    }

    private static void DisconnectAll(AudioNodeOutput o)
    {
        foreach (var i in o.ConnectedInputs.ToArray())
            Disconnect(o, i);
        foreach (var p in o.ConnectedParams.ToArray())
            Disconnect(o, p);
    }

    private static bool Disconnect(AudioNodeOutput o, AudioNodeInput i)
    {
        bool wasEnabled = i.Outputs.Remove(o);
        if (!wasEnabled && !i.DisabledOutputs.Remove(o))
            return false;
        o.ConnectedInputs.Remove(i);
        if (wasEnabled)
            i.Node.CheckNumberOfChannelsForInput(i);
        i.Node.BreakConnection();
        return true;
    }

    // ── Chrome's output disabling: a chain whose source has finished stops being pulled ─────────
    // connection_ref_count_ counts incoming connections (+1 while a scheduled source is active). When
    // it drops, the node's outputs are disabled (removed from the inputs they feed) — after its tail
    // for nodes that have one — and the disabling cascades down single-input chains.

    internal int ConnectionRefCount;
    internal bool IsDisabled;
    /// <summary>Nodes with a tail (filters, convolver, delay, compressor, analyser) keep running after their
    /// input stops, until <see cref="PropagatesSilence"/>.</summary>
    internal virtual bool RequiresTailProcessing => false;

    internal void MakeConnection()
    {
        ConnectionRefCount++;
        context.TailNodes.Remove(this);
        if (IsDisabled && ConnectionRefCount > 0)
            EnableOutputs();
    }

    internal void BreakConnection()
    {
        ConnectionRefCount--;
        if (ConnectionRefCount == 0)
            DisableOutputsIfNecessary();
    }

    private void DisableOutputsIfNecessary()
    {
        if (ConnectionRefCount <= 1 && !IsDisabled)
        {
            if (RequiresTailProcessing)
                context.AddTailNode(this);
            else
                DisableOutputs();
        }
    }

    internal void DisableOutputs()
    {
        // No Epoch bump: disabling only makes downstream quieter, and a node that wakes early just re-plans.
        var work = new List<AudioNode>();
        DisableOutputsInternal(work);
        while (work.Count > 0)
        {
            var h = work[^1];
            work.RemoveAt(work.Count - 1);
            if (!h.IsDisabled && h.ConnectionRefCount <= 1)
            {
                if (h.RequiresTailProcessing)
                    h.context.AddTailNode(h);
                else
                    h.DisableOutputsInternal(work);
            }
        }
    }

    private void DisableOutputsInternal(List<AudioNode> work)
    {
        IsDisabled = true;
        foreach (var o in Outputs)
            o.DisableAndEnqueue(work);
    }

    private void EnableOutputs()
    {
        context.Epoch++;
        var work = new List<AudioNode>();
        EnableOutputsInternal(work);
        while (work.Count > 0)
        {
            var h = work[^1];
            work.RemoveAt(work.Count - 1);
            h.context.TailNodes.Remove(h);
            if (h.IsDisabled && h.ConnectionRefCount > 0)
                h.EnableOutputsInternal(work);
        }
    }

    private void EnableOutputsInternal(List<AudioNode> work)
    {
        IsDisabled = false;
        foreach (var o in Outputs)
            o.EnableAndEnqueue(work);
    }

    private static bool Disconnect(AudioNodeOutput o, AudioParam p)
    {
        if (!p.Inputs.Remove(o))
            return false;
        o.ConnectedParams.Remove(p);
        return true;
    }

    // ── rendering (graph lock held) ─────────────────────────────────────────────────────────

    /// <summary>Seconds this node keeps producing sound after its input goes silent.</summary>
    internal virtual double TailTime => 0;
    internal virtual double LatencyTime => 0;

    /// <summary>Chrome's <c>PropagatesSilence</c>: silent inputs and the tail has run out.</summary>
    internal virtual bool PropagatesSilence =>
        _lastNonSilentTime + LatencyTime + TailTime < context.CurrentTimeRender;

    internal abstract void Process(int frames);

    /// <summary>When the node is skipped (silent), automation still advances.</summary>
    internal virtual void ProcessOnlyAudioParams(int frames)
    {
    }

    /// <summary>Chrome's <c>CheckNumberOfChannelsForInput</c>: react to the input's channel count
    /// (most nodes follow it with their output).</summary>
    internal virtual void CheckNumberOfChannelsForInput(AudioNodeInput input) => input.UpdateInternalBus();

    internal virtual void OnInputConnected(AudioNodeInput input)
    {
    }

    internal virtual void PullInputs(int frames)
    {
        foreach (var input in Inputs)
            input.Pull(frames);
    }

    // Dormancy (an optimisation with Chrome's exact output): a node that propagates silence, whose inputs are
    // dormant too and whose params have nothing due, would only repeat the same silence — it sleeps until the
    // earliest frame anything upstream or in its timelines can change, or until the graph changes (epoch).
    private long _sleepUntil, _sleepEpoch = -1;

    /// <summary>Frame until which this node's outputs stay silent without processing (0 = awake).</summary>
    internal long DormantUntil => _sleepEpoch == context.Epoch ? _sleepUntil : 0;

    /// <summary>The params this node evaluates (for dormancy).</summary>
    internal virtual AudioParam[] ParamsForWake => Array.Empty<AudioParam>();

    /// <summary>The earliest frame this silent node could have work: its inputs' wake frames and its params'.</summary>
    internal virtual long WakeFrame(long now)
    {
        long wake = long.MaxValue, horizon = now + BaseAudioContext.RenderQuantumFrames;
        foreach (var input in Inputs)
        {
            var outs = input.Outputs;
            for (int k = 0; k < outs.Count; k++)
            {
                long w = outs[k].Node.DormantUntil;
                if (w <= horizon)
                    return 0;
                if (w < wake)
                    wake = w;
            }
        }
        foreach (var p in ParamsForWake)
        {
            long w = p.QuietUntilFrame();
            if (w <= horizon)
                return 0;
            if (w < wake)
                wake = w;
        }
        return wake;
    }

    internal void ProcessIfNecessary(int frames)
    {
        long now = context.CurrentSampleFrame;
        if (_lastProcessedFrame == now)
            return;
        _lastProcessedFrame = now;
        if (now < _sleepUntil && _sleepEpoch == context.Epoch)
            return;
        PullInputs(frames);
        bool silentInputs = InputsAreSilent();
        if (silentInputs && PropagatesSilence)
        {
            SilenceOutputs();
            ProcessOnlyAudioParams(frames);
            long wake = WakeFrame(now);
            if (wake > now + frames)
            {
                _sleepUntil = wake;
                _sleepEpoch = context.Epoch;
            }
        }
        else
        {
            foreach (var o in Outputs)
                o.Bus.ClearSilentFlag();
            if (Dev.WebAudioDsp.Profile)
            {
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                Process(frames);
                Dev.WebAudioDsp.Account(GetType().Name, System.Diagnostics.Stopwatch.GetTimestamp() - t0);
            }
            else
                Process(frames);
        }
        if (!silentInputs)
            _lastNonSilentTime = (now + frames) / context.SampleRateF;
    }

    private bool InputsAreSilent()
    {
        foreach (var input in Inputs)
        if (!input.Bus.IsSilent)
            return false;
        return true;
    }

    private void SilenceOutputs()
    {
        foreach (var o in Outputs)
        if (o.IsConnected)
            o.Bus.Zero();
    }

    internal static ChannelInterpretation ParseInterpretation(string? s)
        => s == "discrete" ? ChannelInterpretation.Discrete : ChannelInterpretation.Speakers;

    /// <summary>Apply <c>AudioNodeOptions</c> (channelCount / channelCountMode / channelInterpretation).</summary>
    internal void ApplyNodeOptions(AudioNodeOptions? o)
    {
        if (o == null)
            return;
        if (o.channelCount is double cc)
            channelCount = (int)cc;
        if (o.channelCountMode != null)
            channelCountMode = o.channelCountMode;
        if (o.channelInterpretation != null)
            channelInterpretation = o.channelInterpretation;
    }
}

/// <summary>One output of a node: its bus for the current quantum and what it feeds.</summary>
internal sealed class AudioNodeOutput
{
    public readonly AudioNode Node;
    public readonly int Index;
    public AudioBus Bus;
    public readonly List<AudioNodeInput> ConnectedInputs = new();
    public readonly List<AudioParam> ConnectedParams = new();

    public AudioNodeOutput(AudioNode node, int index, int channels)
    {
        Node = node;
        Index = index;
        Bus = new AudioBus(channels, BaseAudioContext.RenderQuantumFrames);
    }

    public int NumberOfChannels => Bus.NumberOfChannels;
    public bool IsConnected => ConnectedInputs.Count > 0 || ConnectedParams.Count > 0;
    public bool IsEnabled = true;

    public void DisableAndEnqueue(List<AudioNode> work)
    {
        if (!IsEnabled)
            return;
        IsEnabled = false;
        foreach (var input in ConnectedInputs)
        {
            if (input.DisabledOutputs.Contains(this))
                continue;
            input.DisabledOutputs.Add(this);
            input.Outputs.Remove(this);
            input.Node.CheckNumberOfChannelsForInput(input);
            work.Add(input.Node);
        }
    }

    public void EnableAndEnqueue(List<AudioNode> work)
    {
        if (IsEnabled)
            return;
        IsEnabled = true;
        foreach (var input in ConnectedInputs)
        {
            if (input.Outputs.Contains(this))
                continue;
            input.Outputs.Add(this);
            input.DisabledOutputs.Remove(this);
            input.Node.CheckNumberOfChannelsForInput(input);
            work.Add(input.Node);
        }
    }

    public void SetNumberOfChannels(int n)
    {
        if (n == Bus.NumberOfChannels)
            return;
        Bus = new AudioBus(n, BaseAudioContext.RenderQuantumFrames);
        foreach (var i in ConnectedInputs.ToArray())
            i.Node.CheckNumberOfChannelsForInput(i);
    }

    public AudioBus Pull()
    {
        Node.ProcessIfNecessary(BaseAudioContext.RenderQuantumFrames);
        return Bus;
    }
}

/// <summary>One input of a node: a unity-gain summing junction over the outputs connected to it.</summary>
internal sealed class AudioNodeInput
{
    public readonly AudioNode Node;
    public readonly int Index;
    public readonly List<AudioNodeOutput> Outputs = new();          // enabled (rendering) connections
    // connected but disabled (finished upstream) — held WEAKLY, like Chrome's raw pointers: nothing downstream keeps a finished
    // upstream node alive (Blink's AudioNode only keeps its downstream nodes alive, connected_nodes_); once the game drops it,
    // it is collected — Chrome's AudioHandler::Dispose → AudioNodeOutput::DisconnectAll. [perf-mem] A strong list kept every
    // finished one-shot chain (a panner + filters + buffers per raindrop / click) alive for good: 400 MB after a winning session.
    public readonly WeakOutputList DisabledOutputs = new();
    private AudioBus _summing = new(1, BaseAudioContext.RenderQuantumFrames);

    public AudioNodeInput(AudioNode node, int index)
    {
        Node = node;
        Index = index;
    }

    public bool IsConnected => Outputs.Count > 0;

    public int NumberOfChannels
    {
        get
        {
            var mode = Node.ChannelCountModeValue;
            if (mode == "explicit")
                return Node.ChannelCountValue;
            int max = 1;
            foreach (var o in Outputs)
                max = Math.Max(max, o.NumberOfChannels);
            if (mode == "clamped-max")
                max = Math.Min(max, Node.ChannelCountValue);
            return max;
        }
    }

    public void UpdateInternalBus()
    {
        int n = NumberOfChannels;
        if (n != _summing.NumberOfChannels)
            _summing = new AudioBus(n, BaseAudioContext.RenderQuantumFrames);
        _direct = Outputs.Count == 1 && Node.ChannelCountModeValue == "max";
    }

    // One max-mode connection: the input reads the output's bus directly (no copy). Refreshed with the bus.
    private bool _direct;
    private bool Direct => _direct;

    /// <summary>The input's bus for this quantum (valid after <see cref="Pull"/>).</summary>
    public AudioBus Bus => Direct ? Outputs[0].Bus : _summing;

    public AudioBus Pull(int frames)
    {
        if (Direct)
            return Outputs[0].Pull();
        var bus = _summing;
        bus.Zero();
        if (Outputs.Count == 0)
            return bus;
        var interp = Node.Interpretation;
        // Index loop: a node processed while we pull may not change this list (graph lock), but
        // copy-free iteration keeps the hot path allocation-free.
        for (int k = 0; k < Outputs.Count; k++)
            bus.SumFrom(Outputs[k].Pull(), interp);
        return bus;
    }
}

/// <summary><c>AudioNodeOptions</c>: channelCount / channelCountMode / channelInterpretation.</summary>
public class AudioNodeOptions
{
    public double? channelCount;
    public string? channelCountMode;
    public string? channelInterpretation;
}

/// <summary>[perf-mem] An input's disabled connections, held weakly (see <see cref="AudioNodeInput.DisabledOutputs"/>): a
/// collected upstream node simply drops out, as Chrome's dispose of its handler removes it from <c>disabled_outputs_</c>.</summary>
internal sealed class WeakOutputList
{
    private readonly List<WeakReference<AudioNodeOutput>> _items = new();
    private int _purgeAt = 16;

    /// <summary>Live (not yet collected) disabled connections.</summary>
    public int Count
    {
        get
        {
            Purge();
            return _items.Count;
        }
    }

    public bool Contains(AudioNodeOutput o)
    {
        foreach (var w in _items)
        if (w.TryGetTarget(out var t) && ReferenceEquals(t, o))
            return true;
        return false;
    }

    public void Add(AudioNodeOutput o)
    {
        if (_items.Count >= _purgeAt)
        {
            Purge();
            _purgeAt = Math.Max(16, _items.Count * 2);
        }
        _items.Add(new WeakReference<AudioNodeOutput>(o));
    }

    public bool Remove(AudioNodeOutput o)
    {
        for (int i = 0; i < _items.Count; i++)
            if (_items[i].TryGetTarget(out var t) && ReferenceEquals(t, o))
            {
                _items.RemoveAt(i);
                return true;
            }
        return false;
    }

    private void Purge() => _items.RemoveAll(static w => !w.TryGetTarget(out _));
}
