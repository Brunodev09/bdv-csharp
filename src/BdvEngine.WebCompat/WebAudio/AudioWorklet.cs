using System.Collections.Concurrent;
using System.Reflection;

namespace BdvEngine.WebAudio;

/// <summary>
/// <c>ctx.audioWorklet</c>. A JS worklet module calls <c>registerProcessor(name, class)</c>; here the processor is a C#
/// class registered the same way — then <c>addModule</c> (kept so ported code compiles: the classes are already
/// loaded) and <c>new AudioWorkletNode(ctx, name, options)</c> work as in the browser.
/// <code>class Noise : AudioWorkletProcessor
/// {
///     public static AudioParamDescriptor[] parameterDescriptors => new[] { new AudioParamDescriptor { name = "gain", defaultValue = 0.2 } };
///     readonly Random r = new(1);
///     public override bool process(float[][][] inputs, float[][][] outputs, IReadOnlyDictionary&lt;string, float[]&gt; parameters)
///     {
///         var g = parameters["gain"];                          // 128 values, or 1 when constant this quantum
///         foreach (var ch in outputs[0]) for (int i = 0; i &lt; ch.Length; i++) ch[i] = (float)(r.NextDouble() * 2 - 1) * g[g.Length &gt; 1 ? i : 0];
///         return true;                                         // keep alive (false: may stop once the inputs are silent)
///     }
/// }
/// ctx.audioWorklet.registerProcessor&lt;Noise&gt;("noise");
/// await ctx.audioWorklet.addModule("noise.js");
/// var node = new AudioWorkletNode(ctx, "noise", new AudioWorkletNodeOptions { outputChannelCount = new[] { 2 } });
/// node.connect(ctx.destination);</code>
/// </summary>
public sealed class AudioWorklet
{
    internal sealed record Registration(Func<AudioWorkletNodeOptions, AudioWorkletProcessor> Factory, AudioParamDescriptor[] Descriptors);
    private readonly Dictionary<string, Registration> _processors = new();

    internal AudioWorklet()
    {
    }

    /// <summary>Register <typeparamref name="T"/> under <paramref name="name"/>: its public static <c>parameterDescriptors</c>
    /// (if any) declare the node's AudioParams; it is constructed with <c>new T(options)</c> or <c>new T()</c>.</summary>
    public void registerProcessor<T>(string name) where T : AudioWorkletProcessor
    {
        var withOptions = typeof(T).GetConstructor(new[] { typeof(AudioWorkletNodeOptions) });
        var plain = typeof(T).GetConstructor(Type.EmptyTypes);
        if (withOptions == null && plain == null)
            throw new AudioException("NotSupportedError", $"{typeof(T).Name} needs a constructor () or (AudioWorkletNodeOptions)");
        registerProcessor(name, o => (AudioWorkletProcessor)(withOptions != null ? withOptions.Invoke(new object[] { o }) : plain!.Invoke(null)),
                          Descriptors(typeof(T)));
    }

    /// <summary>Register a factory (and the parameter descriptors) under <paramref name="name"/>.</summary>
    public void registerProcessor(string name, Func<AudioWorkletNodeOptions, AudioWorkletProcessor> factory, AudioParamDescriptor[]? parameterDescriptors = null)
    {
        if (string.IsNullOrEmpty(name))
            throw new AudioException("NotSupportedError", "The processor name cannot be empty.");
        lock (_processors)
        {
            if (_processors.ContainsKey(name))
                throw new AudioException("NotSupportedError", $"A class with name:'{name}' is already registered.");
            var d = parameterDescriptors ?? Array.Empty<AudioParamDescriptor>();
            var seen = new HashSet<string>();
            foreach (var p in d)
            {
                if (!seen.Add(p.name))
                    throw new AudioException("NotSupportedError", $"Duplicated name \"{p.name}\" in parameterDescriptors.");
                if (p.defaultValue < p.minValue || p.defaultValue > p.maxValue)
                    throw new AudioException("InvalidStateError", $"The default value of \"{p.name}\" is outside [minValue, maxValue].");
            }
            _processors[name] = new Registration(factory, d);
        }
    }

    /// <summary><c>addModule(url)</c>: processors are C# classes registered with <see cref="registerProcessor{T}"/>, so this
    /// only completes (kept for <c>await ctx.audioWorklet.addModule(url)</c>).</summary>
    public Task addModule(string moduleURL, object? options = null) => Task.CompletedTask;

    internal Registration Get(string name)
    {
        lock (_processors)
            return _processors.TryGetValue(name, out var r) ? r
                : throw new AudioException("InvalidStateError", $"AudioWorkletNode cannot be created: The node name '{name}' is not defined in AudioWorkletGlobalScope.");
    }

    private static AudioParamDescriptor[] Descriptors(Type t)
    {
        const BindingFlags F = BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy;
        object? v = t.GetProperty("parameterDescriptors", F)?.GetValue(null) ?? t.GetField("parameterDescriptors", F)?.GetValue(null);
        return v switch
        {
            null => Array.Empty<AudioParamDescriptor>(),
            AudioParamDescriptor[] a => a,
            IEnumerable<AudioParamDescriptor> e => e.ToArray(),
            _ => throw new AudioException("TypeError", $"{t.Name}.parameterDescriptors must be AudioParamDescriptor[]"),
        };
    }
}

/// <summary>An entry of a processor's static <c>parameterDescriptors</c>.</summary>
public sealed class AudioParamDescriptor
{
    public string name = "";
    public double defaultValue;
    public double minValue = -3.4028234663852886e38;
    public double maxValue = 3.4028234663852886e38;
    /// <summary>"a-rate" (default) or "k-rate".</summary>
    public string automationRate = "a-rate";
}

public sealed class AudioWorkletNodeOptions : AudioNodeOptions
{
    public int numberOfInputs = 1;
    public int numberOfOutputs = 1;
    /// <summary>Channels per output (default: 1, or follows the input with one input and one output).</summary>
    public int[]? outputChannelCount;
    /// <summary>Initial values of the processor's AudioParams by name.</summary>
    public Dictionary<string, double>? parameterData;
    /// <summary>Anything the processor's constructor should see (structured-clone in JS; passed as is here).</summary>
    public object? processorOptions;
}

/// <summary>One end of a <c>MessageChannel</c>: <c>node.port</c> ↔ <c>processor.port</c>. Messages to the node run on
/// the main thread (the engine frame / <c>dispatchEvents</c>); messages to the processor run on the render thread
/// right before its next <c>process</c>.</summary>
public sealed class MessagePort
{
    public Action<JsMessageEvent>? onmessage;
    internal MessagePort? Other;
    internal Action<Action>? Deliver;   // how a message reaches this end
    private bool _closed;

    public void postMessage(object? message)
    {
        var o = Other;
        if (_closed || o == null || o._closed)
            return;
        o.Deliver?.Invoke(() => o.onmessage?.Invoke(new JsMessageEvent(message)));
    }

    public void start()
    {
    }
    public void close() => _closed = true;
}

/// <summary>
/// Base class of an AudioWorklet processor (JS <c>AudioWorkletProcessor</c>). <c>process</c> runs on the render thread
/// once per 128-frame quantum: <c>inputs[i][c]</c> (an input with nothing connected has no channels),
/// <c>outputs[o][c]</c> (zeroed beforehand), and per parameter 128 values (1 when constant over the quantum).
/// Return true to keep processing while the inputs are silent. An exception stops the processor (silence) and fires
/// the node's <c>onprocessorerror</c>. <see cref="currentFrame"/>, <see cref="currentTime"/>, <see cref="sampleRate"/>
/// are the AudioWorkletGlobalScope globals.
/// </summary>
public abstract class AudioWorkletProcessor
{
    [ThreadStatic] internal static MessagePort? NextPort;   // linked to the node's port before the constructor runs
    public MessagePort port { get; internal set; } = NextPort ?? new MessagePort();
    public long currentFrame
    {
        get; internal set;
    }
    public double currentTime
    {
        get; internal set;
    }
    public float sampleRate
    {
        get; internal set;
    }

    public abstract bool process(float[][][] inputs, float[][][] outputs, IReadOnlyDictionary<string, float[]> parameters);
}

/// <summary>WebAudio <c>AudioWorkletNode</c>: runs a registered <see cref="AudioWorkletProcessor"/>.</summary>
public sealed class AudioWorkletNode : AudioNode
{
    private readonly AudioWorkletProcessor _processor;
    private readonly int[]? _fixedChannels;
    private readonly (AudioParamDescriptor d, AudioParam p)[] _params;
    private readonly Dictionary<string, float[]> _paramValues = new();
    private readonly Dictionary<string, float[]> _paramFull = new(), _paramOne = new();
    private readonly ConcurrentQueue<Action> _toProcessor = new();
    private float[][][] _in, _out;
    private bool _active = true, _error;

    /// <summary>The processor's AudioParams by name (JS <c>node.parameters.get(name)</c>).</summary>
    public AudioParamMap parameters
    {
        get;
    }
    public MessagePort port
    {
        get;
    }
    /// <summary>Fired (on the main thread) when the processor's constructor or <c>process</c> throws.</summary>
    public Action<Exception>? onprocessorerror;

    public AudioWorkletNode(BaseAudioContext context, string name, AudioWorkletNodeOptions? options = null)
        : base(context, Check(options ?? new AudioWorkletNodeOptions()).numberOfInputs, (options ?? new AudioWorkletNodeOptions()).numberOfOutputs,
               OutputChannels(options ?? new AudioWorkletNodeOptions(), 0))
    {
        var o = options ?? new AudioWorkletNodeOptions();
        var reg = context.audioWorklet.Get(name);
        _fixedChannels = o.outputChannelCount;
        for (int i = 1; i < Outputs.Length; i++)
            Outputs[i].SetNumberOfChannels(OutputChannels(o, i));
        _params = reg.Descriptors.Select(d =>
        {
            var p = new AudioParam(context, "AudioWorkletNode." + d.name, d.defaultValue, (float)d.minValue, (float)d.maxValue, d.automationRate != "k-rate");
            if (o.parameterData != null && o.parameterData.TryGetValue(d.name, out var v))
                p.value = v;
            return (d, p);
        }).ToArray();
        foreach (var (d, _) in _params)
        {
            _paramFull[d.name] = new float[BaseAudioContext.RenderQuantumFrames];
            _paramOne[d.name] = new float[1];
        }
        parameters = new AudioParamMap(_params.ToDictionary(x => x.d.name, x => x.p));
        _in = new float[Inputs.Length][][];
        _out = new float[Outputs.Length][][];
        for (int i = 0; i < _in.Length; i++)
            _in[i] = Array.Empty<float[]>();
        for (int i = 0; i < _out.Length; i++)
            _out[i] = Array.Empty<float[]>();
        port = new MessagePort { Deliver = a => context.QueueMainThread(a) };
        var processorPort = new MessagePort { Deliver = _toProcessor.Enqueue, Other = port };
        port.Other = processorPort;
        AudioWorkletProcessor.NextPort = processorPort;
        try
        {
            _processor = reg.Factory(o);
        }
        catch (Exception e)
        {
            _processor = new NullProcessor();
            _error = true;
            context.QueueMainThread(() => onprocessorerror?.Invoke(e));
        }
        finally { AudioWorkletProcessor.NextPort = null; }
        _processor.sampleRate = (float)context.SampleRateF;
        _processor.port = processorPort;
        ApplyNodeOptions(o);
    }

    private sealed class NullProcessor : AudioWorkletProcessor
    {
        public override bool process(float[][][] inputs, float[][][] outputs, IReadOnlyDictionary<string, float[]> parameters) => false;
    }

    private static AudioWorkletNodeOptions Check(AudioWorkletNodeOptions o)
    {
        if (o.numberOfInputs == 0 && o.numberOfOutputs == 0)
            throw new AudioException("NotSupportedError", "AudioWorkletNode cannot have zero inputs and zero outputs.");
        if (o.outputChannelCount != null)
        {
            if (o.outputChannelCount.Length != o.numberOfOutputs)
                throw new AudioException("IndexSizeError", $"outputChannelCount length ({o.outputChannelCount.Length}) does not match numberOfOutputs ({o.numberOfOutputs}).");
            foreach (int c in o.outputChannelCount)
                if (c < 1 || c > BaseAudioContext.MaxNumberOfChannels)
                    throw new AudioException("NotSupportedError", $"Invalid output channel count {c}.");
        }
        return o;
    }

    private static int OutputChannels(AudioWorkletNodeOptions o, int output) =>
        o.outputChannelCount != null && output < o.outputChannelCount.Length ? o.outputChannelCount[output] : 1;

    // One input, one output, no explicit count: the output follows the input's computed channel count.
    internal override void CheckNumberOfChannelsForInput(AudioNodeInput input)
    {
        if (_fixedChannels == null && Inputs.Length == 1 && Outputs.Length == 1)
            Outputs[0].SetNumberOfChannels(input.NumberOfChannels);
        base.CheckNumberOfChannelsForInput(input);
    }

    // process() returning false lets the node go quiet once its inputs are silent (Chrome: tail 0 vs ∞).
    internal override bool RequiresTailProcessing => true;
    internal override double TailTime => _active && !_error ? double.PositiveInfinity : 0;

    internal override void Process(int frames)
    {
        while (_toProcessor.TryDequeue(out var m))
        {
            try
            {
                m();
            }
            catch (Exception e) { Console.WriteLine($"[webaudio] processor onmessage threw: {e.Message}"); }
        }
        if (_error)
        {
            foreach (var o in Outputs)
                o.Bus.Zero();
            return;
        }
        for (int i = 0; i < Inputs.Length; i++)
        {
            var input = Inputs[i];
            if (!input.IsConnected)
            {
                _in[i] = Array.Empty<float[]>();
                continue;
            }
            var bus = input.Bus;
            int ch = bus.NumberOfChannels;
            if (_in[i].Length != ch)
            {
                _in[i] = new float[ch][];
                for (int c = 0; c < ch; c++)
                    _in[i][c] = new float[frames];
            }
            for (int c = 0; c < ch; c++)
                Array.Copy(bus.Channel(c).Data, _in[i][c], frames);
        }
        for (int o = 0; o < Outputs.Length; o++)
        {
            int ch = Outputs[o].NumberOfChannels;
            if (_out[o].Length != ch)
            {
                _out[o] = new float[ch][];
                for (int c = 0; c < ch; c++)
                    _out[o][c] = new float[frames];
            }
            else
            foreach (var a in _out[o])
                Array.Clear(a);
        }
        foreach (var (d, p) in _params)
        {
            if (p.HasSampleAccurateValues() && p.IsAudioRate)
            {
                var full = _paramFull[d.name];
                p.CalculateSampleAccurateValues(full.AsSpan(0, frames));
                bool constant = true;
                for (int i = 1; i < frames && constant; i++)
                    constant = full[i] == full[0];
                if (constant)
                {
                    _paramOne[d.name][0] = full[0];
                    _paramValues[d.name] = _paramOne[d.name];
                }
                else
                    _paramValues[d.name] = full;
            }
            else
            {
                _paramOne[d.name][0] = p.HasSampleAccurateValues() ? p.FinalValue() : p.RenderValue();
                _paramValues[d.name] = _paramOne[d.name];
            }
        }
        _processor.currentFrame = context.CurrentSampleFrame;
        _processor.currentTime = context.CurrentTimeRender;
        try
        {
            _active = _processor.process(_in, _out, _paramValues);
        }
        catch (Exception e)
        {
            _error = true;
            _active = false;
            context.QueueMainThread(() => onprocessorerror?.Invoke(e));
            foreach (var o in Outputs)
                o.Bus.Zero();
            return;
        }
        for (int o = 0; o < Outputs.Length; o++)
        {
            var bus = Outputs[o].Bus;
            for (int c = 0; c < bus.NumberOfChannels && c < _out[o].Length; c++)
                Array.Copy(_out[o][c], bus.Channel(c).Mutable, frames);
        }
    }

    internal override void ProcessOnlyAudioParams(int frames)
    {
        foreach (var (_, p) in _params)
            p.ProcessOnly(frames);
    }
}

/// <summary>JS <c>AudioParamMap</c> (read-only map name → AudioParam): <c>get</c>, <c>has</c>, <c>size</c>, iteration.</summary>
public sealed class AudioParamMap : IReadOnlyDictionary<string, AudioParam>
{
    private readonly Dictionary<string, AudioParam> _map;
    internal AudioParamMap(Dictionary<string, AudioParam> map)
    {
        _map = map;
    }
    public AudioParam? get(string name) => _map.TryGetValue(name, out var p) ? p : null;
    public bool has(string name) => _map.ContainsKey(name);
    public int size => _map.Count;
    public AudioParam this[string key] => _map[key];
    public IEnumerable<string> Keys => _map.Keys;
    public IEnumerable<AudioParam> Values => _map.Values;
    public int Count => _map.Count;
    public bool ContainsKey(string key) => _map.ContainsKey(key);
    public bool TryGetValue(string key, out AudioParam value) => _map.TryGetValue(key, out value!);
    public IEnumerator<KeyValuePair<string, AudioParam>> GetEnumerator() => _map.GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => _map.GetEnumerator();
}
