using System.IO.Compression;
using System.Text.Json;

namespace BdvEngine.WebAudio.Dev;

/// <summary>
/// Replays a WebAudio call trace captured in headless Chrome (tools/baselines/webaudio/capture.mjs +
/// tracer.js) against <see cref="BdvEngine.WebAudio"/> and compares the render with Chrome's. A trace is
/// <c>name.json</c> (ops), <c>name.in.f32</c> (buffer data the ops reference) and <c>name.out.f32</c>
/// (Chrome's output, channel-planar), each optionally gzipped. Calls Chrome made inside an
/// <c>onended</c> handler are replayed inside the same handler here.
/// <code>
/// var t = WebAudioTrace.Load("tools/baselines/webaudio/ref", "biquad_lowpass");
/// var r = t.Replay();
/// Console.WriteLine(r);        // max |Δ|, RMS Δ, peak, relative error per render
/// </code>
/// </summary>
public sealed class WebAudioTrace
{
    public string Name { get; private set; } = "";
    public string ChromeVersion { get; private set; } = "";
    public int Channels
    {
        get; private set;
    }
    public int Length
    {
        get; private set;
    }
    public double SampleRate
    {
        get; private set;
    }
    public float[] Input { get; private set; } = Array.Empty<float>();
    public float[] ChromeOutput { get; private set; } = Array.Empty<float>();
    private JsonElement[] _ops = Array.Empty<JsonElement>();
    private JsonDocument? _doc;

    public int OpCount => _ops.Length;

    public static IEnumerable<string> List(string dir)
        => Directory.GetFiles(dir).Select(Path.GetFileName).Where(f => f!.EndsWith(".json") || f.EndsWith(".json.gz"))
               .Select(f => f!.Replace(".json.gz", "").Replace(".json", "")).OrderBy(n => n, StringComparer.Ordinal);

    public static WebAudioTrace Load(string dir, string name)
    {
        byte[] Read(string file)
        {
            string p = Path.Combine(dir, file);
            if (File.Exists(p + ".gz"))
            {
                using var fs = File.OpenRead(p + ".gz");
                using var gz = new GZipStream(fs, CompressionMode.Decompress);
                using var ms = new MemoryStream();
                gz.CopyTo(ms);
                return ms.ToArray();
            }
            return File.Exists(p) ? File.ReadAllBytes(p) : Array.Empty<byte>();
        }
        var t = new WebAudioTrace();
        t._doc = JsonDocument.Parse(Read(name + ".json"));
        var root = t._doc.RootElement;
        t.Name = root.GetProperty("name").GetString() ?? name;
        t.ChromeVersion = root.TryGetProperty("chrome", out var cv) ? cv.GetString() ?? "" : "";
        t.Channels = root.GetProperty("channels").GetInt32();
        t.Length = root.GetProperty("length").GetInt32();
        t.SampleRate = root.GetProperty("sampleRate").GetDouble();
        t._ops = root.GetProperty("ops").EnumerateArray().ToArray();
        t.Input = ToFloats(Read(name + ".in.f32"));
        t.ChromeOutput = ToFloats(Read(name + ".out.f32"));
        return t;
    }

    private static float[] ToFloats(byte[] b)
    {
        var f = new float[b.Length / 4];
        Buffer.BlockCopy(b, 0, f, 0, f.Length * 4);
        return f;
    }

    /// <summary>Comparison of one render with Chrome's.</summary>
    public sealed class Result
    {
        public string Name = "";
        public float[][] Output = Array.Empty<float[]>();
        public double MaxAbs, Rms, Peak, RenderMs;
        public int MaxAt, MaxChannel;
        public List<string> Reads = new();
        public double WorstReadError;
        public List<string> Notes = new();
        /// <summary>max |Δ| / peak of Chrome's signal.</summary>
        public double Relative => Peak > 0 ? MaxAbs / Peak : MaxAbs;
        public override string ToString()
            => $"{Name,-26} max|Δ| {MaxAbs:E2} (ch{MaxChannel} @{MaxAt})  rms {Rms:E2}  peak {Peak:F3}  rel {Relative:E2}  {RenderMs,6:F1} ms" +
               (Reads.Count > 0 ? $"  reads worst {WorstReadError:E2}" : "") + (Notes.Count > 0 ? "  [" + string.Join("; ", Notes) + "]" : "");
    }

    // ── replay ───────────────────────────────────────────────────────────────────────────────

    private readonly Dictionary<long, object> _map = new();
    private readonly Dictionary<long, List<JsonElement>> _endedBlocks = new();
    private OfflineAudioContext? _ctx;
    private int _disconnectErrors;

    /// <summary>Run the calls Chrome made inside <c>onended</c> handlers (default true). Chrome runs them on the
    /// main thread while the offline render races ahead, so their timing there is not deterministic.</summary>
    public bool ReplayEndedHandlers = true;

    public Result Replay()
    {
        _map.Clear();
        _endedBlocks.Clear();
        // pre-scan onended blocks (Chrome ran them during the render)
        long cur = -1;
        foreach (var op in _ops)
        {
            string k = op[0].GetString()!;
            if (k == "ended_begin")
            {
                cur = op[1].GetInt64();
                if (!_endedBlocks.ContainsKey(cur))
                    _endedBlocks[cur] = new();
                continue;
            }
            if (k == "ended_end")
            {
                cur = -1;
                continue;
            }
            if (cur >= 0)
                _endedBlocks[cur].Add(op);
        }

        var r = new Result { Name = Name };
        int i = 0;
        bool inEnded = false;
        for (; i < _ops.Length; i++)
        {
            var op = _ops[i];
            string k = op[0].GetString()!;
            if (k == "ended_begin")
            {
                inEnded = true;
                continue;
            }
            if (k == "ended_end")
            {
                inEnded = false;
                continue;
            }
            if (inEnded)
                continue;
            if (k == "render")
                break;
            if (k == "fresp")
            {
                FreqResponse(op, r);
                continue;
            }   // at the point of the call (param values then)
            Apply(op);
        }
        if (_ctx == null)
            throw new InvalidOperationException("trace has no context");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var buf = _ctx.startRendering().Result;
        r.RenderMs = sw.Elapsed.TotalMilliseconds;
        // post-render ops (reads)
        for (i++; i < _ops.Length; i++)
        {
            var op = _ops[i];
            string k = op[0].GetString()!;
            if (k == "ended_begin")
            {
                inEnded = true;
                continue;
            }
            if (k == "ended_end")
            {
                inEnded = false;
                continue;
            }
            if (inEnded)
                continue;
            if (k == "read")
                Read(op, r);
            if (k == "fresp")
                FreqResponse(op, r);
        }
        r.Output = Enumerable.Range(0, buf.numberOfChannels).Select(c => buf.GetChannelArray(c)).ToArray();
        Compare(r);
        if (_disconnectErrors > 0)
            r.Notes.Add($"{_disconnectErrors} disconnect mismatches");
        return r;
    }

    private void Compare(Result r)
    {
        double sumSq = 0;
        long n = 0;
        for (int c = 0; c < Channels && c < r.Output.Length; c++)
        {
            var o = r.Output[c];
            for (int i = 0; i < Length; i++)
            {
                float chrome = ChromeOutput[c * Length + i];
                double d = Math.Abs(o[i] - (double)chrome);
                if (double.IsNaN(d))
                    d = double.PositiveInfinity;
                if (d > r.MaxAbs)
                {
                    r.MaxAbs = d;
                    r.MaxAt = i;
                    r.MaxChannel = c;
                }
                sumSq += d * d;
                n++;
                r.Peak = Math.Max(r.Peak, Math.Abs(chrome));
            }
        }
        r.Rms = n > 0 ? Math.Sqrt(sumSq / n) : 0;
    }

    private T Get<T>(JsonElement e) where T : class => (T)_map[e.GetInt64()];
    private object Obj(JsonElement e) => _map[e.GetInt64()];

    private void Apply(JsonElement op)
    {
        string k = op[0].GetString()!;
        switch (k)
        {
            case "ctx":
                {
                    var ctx = new OfflineAudioContext(op[2].GetDouble(), op[3].GetDouble(), op[4].GetDouble());
                    _ctx = ctx;
                    _map[op[1].GetInt64()] = ctx;
                    if (op.GetArrayLength() > 5)
                        _map[op[5].GetInt64()] = ctx.destination;
                    if (op.GetArrayLength() > 6)
                        _map[op[6].GetInt64()] = ctx.listener;
                    break;
                }
            case "param":
                {
                    var owner = Obj(op[2]);
                    string name = op[3].GetString()!;
                    _map[op[1].GetInt64()] = ParamOf(owner, name);
                    break;
                }
            case "node":
                _map[op[1].GetInt64()] = CreateNode(op[2].GetString()!, Get<BaseAudioContext>(op[3]),
                    op.GetArrayLength() > 4 && op[4].ValueKind == JsonValueKind.String ? op[4].GetString() : null,
                    op.GetArrayLength() > 5);
                break;
            case "buffer":
                _map[op[1].GetInt64()] = new AudioBuffer(op[2].GetInt32(), op[3].GetInt32(), op[4].GetDouble());
                break;
            case "bufdata":
                {
                    var b = Get<AudioBuffer>(op[1]);
                    int ch = op[2].GetInt32(), off = op[3].GetInt32(), len = op[4].GetInt32();
                    Array.Copy(Input, off, b.Channels[ch], 0, Math.Min(len, b.length));
                    break;
                }
            case "wave":
                {
                    var ctx = Get<BaseAudioContext>(op[2]);
                    int ro = op[3].GetInt32(), io = op[4].GetInt32(), n = op[5].GetInt32();
                    _map[op[1].GetInt64()] = ctx.createPeriodicWave(Input.AsSpan(ro, n).ToArray(), Input.AsSpan(io, n).ToArray(),
                        new PeriodicWaveConstraints { disableNormalization = op[6].GetBoolean() });
                    break;
                }
            case "setwave":
                Get<OscillatorNode>(op[1]).setPeriodicWave(Get<PeriodicWave>(op[2]));
                break;
            case "set":
                SetProp(Obj(op[1]), op[2].GetString()!, op[3]);
                break;
            case "pv":
                Get<AudioParam>(op[1]).value = op[2].GetDouble();
                break;
            case "auto":
                {
                    var p = Get<AudioParam>(op[1]);
                    string m = op[2].GetString()!;
                    double a1 = op[3].GetDouble();
                    double a2 = op.GetArrayLength() > 4 ? op[4].GetDouble() : 0;
                    switch (m)
                    {
                        case "setValueAtTime":
                            p.setValueAtTime(a1, a2);
                            break;
                        case "linearRampToValueAtTime":
                            p.linearRampToValueAtTime(a1, a2);
                            break;
                        case "exponentialRampToValueAtTime":
                            p.exponentialRampToValueAtTime(a1, a2);
                            break;
                        case "setTargetAtTime":
                            p.setTargetAtTime(a1, a2, op[5].GetDouble());
                            break;
                        case "cancelScheduledValues":
                            p.cancelScheduledValues(a1);
                            break;
                        case "cancelAndHoldAtTime":
                            p.cancelAndHoldAtTime(a1);
                            break;
                    }
                    break;
                }
            case "curve":
                {
                    var p = Get<AudioParam>(op[1]);
                    int off = op[2].GetInt32(), n = op[3].GetInt32();
                    p.setValueCurveAtTime(Input.AsSpan(off, n).ToArray(), op[4].GetDouble(), op[5].GetDouble());
                    break;
                }
            case "connect":
                Get<AudioNode>(op[1]).connect(Get<AudioNode>(op[2]), op[3].GetInt32(), op[4].GetInt32());
                break;
            case "connectp":
                Get<AudioNode>(op[1]).connect(Get<AudioParam>(op[2]), op[3].GetInt32());
                break;
            case "disconnect":
            case "disconnect_throw":
                Disconnect(Get<AudioNode>(op[1]), op[2].GetString()!, k == "disconnect_throw");
                break;
            case "start":
                {
                    var s = Get<AudioScheduledSourceNode>(op[1]);
                    int n = op.GetArrayLength() - 2;
                    if (s is AudioBufferSourceNode b && n >= 2)
                    {
                        if (n == 2)
                            b.start(op[2].GetDouble(), op[3].GetDouble());
                        else
                            b.start(op[2].GetDouble(), op[3].GetDouble(), op[4].GetDouble());
                    }
                    else
                        s.start(n >= 1 ? op[2].GetDouble() : 0);
                    break;
                }
            case "stop":
                {
                    var s = Get<AudioScheduledSourceNode>(op[1]);
                    s.stop(op.GetArrayLength() > 2 ? op[2].GetDouble() : 0);
                    break;
                }
            case "onended":
                {
                    long id = op[1].GetInt64();
                    var s = Get<AudioScheduledSourceNode>(op[1]);
                    if (ReplayEndedHandlers && _endedBlocks.TryGetValue(id, out var block))
                        s.onended = () => { foreach (var o in block) Apply(o); };
                    else
                        s.onended = () => { };
                    break;
                }
        }
    }

    private void Disconnect(AudioNode node, string json, bool expectThrow)
    {
        using var d = JsonDocument.Parse(json);
        var a = d.RootElement.EnumerateArray().ToArray();
        bool threw = false;
        try
        {
            if (a.Length == 0)
                node.disconnect();
            else if (a[0].ValueKind == JsonValueKind.Number)
                node.disconnect(a[0].GetInt32());
            else if (a[0].TryGetProperty("n", out var nid))
            {
                var dest = (AudioNode)_map[nid.GetInt64()];
                if (a.Length == 1)
                    node.disconnect(dest);
                else if (a.Length == 2)
                    node.disconnect(dest, a[1].GetInt32());
                else
                    node.disconnect(dest, a[1].GetInt32(), a[2].GetInt32());
            }
            else if (a[0].TryGetProperty("p", out var pid))
            {
                var p = (AudioParam)_map[pid.GetInt64()];
                if (a.Length == 1)
                    node.disconnect(p);
                else
                    node.disconnect(p, a[1].GetInt32());
            }
        }
        catch (AudioException) { threw = true; }
        if (threw != expectThrow)
            _disconnectErrors++;
    }

    private static AudioParam ParamOf(object owner, string name) => owner switch
    {
        GainNode g when name == "gain" => g.gain,
        OscillatorNode o => name == "frequency" ? o.frequency : o.detune,
        AudioBufferSourceNode b => name == "playbackRate" ? b.playbackRate : b.detune,
        BiquadFilterNode f => name switch { "frequency" => f.frequency, "detune" => f.detune, "Q" => f.Q, _ => f.gain },
        StereoPannerNode p => p.pan,
        DynamicsCompressorNode c => name switch { "threshold" => c.threshold, "knee" => c.knee, "ratio" => c.ratio, "attack" => c.attack, _ => c.release },
        ConstantSourceNode cs => cs.offset,
        DelayNode d => d.delayTime,
        AudioWorkletNode w => w.parameters[name],
        PannerNode pn => name switch
        {
            "positionX" => pn.positionX,
            "positionY" => pn.positionY,
            "positionZ" => pn.positionZ,
            "orientationX" => pn.orientationX,
            "orientationY" => pn.orientationY,
            _ => pn.orientationZ,
        },
        AudioListener l => name switch
        {
            "positionX" => l.positionX,
            "positionY" => l.positionY,
            "positionZ" => l.positionZ,
            "forwardX" => l.forwardX,
            "forwardY" => l.forwardY,
            "forwardZ" => l.forwardZ,
            "upX" => l.upX,
            "upY" => l.upY,
            _ => l.upZ,
        },
        _ => throw new InvalidOperationException($"no param {name} on {owner.GetType().Name}"),
    };

    private AudioNode CreateNode(string kind, BaseAudioContext ctx, string? argsJson, bool ctor)
    {
        JsonElement[] args = Array.Empty<JsonElement>();
        JsonDocument? doc = null;
        if (argsJson != null)
        {
            doc = JsonDocument.Parse(argsJson);
            args = doc.RootElement.EnumerateArray().ToArray();
        }
        double Num(int i, double d) => args.Length > i && args[i].ValueKind == JsonValueKind.Number ? args[i].GetDouble() : d;
        JsonElement? O() => ctor && args.Length > 0 && args[0].ValueKind == JsonValueKind.Object ? args[0] : null;
        double? Opt(string p) => O() is JsonElement o && o.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
        AudioNode n = kind switch
        {
            "Gain" => ctx.createGain(),
            "Oscillator" => ctx.createOscillator(),
            "BufferSource" => ctx.createBufferSource(),
            "BiquadFilter" => ctx.createBiquadFilter(),
            "StereoPanner" => ctx.createStereoPanner(),
            "Convolver" => ctx.createConvolver(),
            "DynamicsCompressor" => ctx.createDynamicsCompressor(),
            "Analyser" => ctx.createAnalyser(),
            "ConstantSource" => ctx.createConstantSource(),
            "Delay" => ctx.createDelay(ctor ? Opt("maxDelayTime") ?? 1 : Num(0, 1)),
            "ChannelSplitter" => ctx.createChannelSplitter((int)(ctor ? Opt("numberOfOutputs") ?? 6 : Num(0, 6))),
            "ChannelMerger" => ctx.createChannelMerger((int)(ctor ? Opt("numberOfInputs") ?? 6 : Num(0, 6))),
            "WaveShaper" => ctx.createWaveShaper(),
            "Panner" => ctx.createPanner(),
            "AudioWorklet" => Worklet(ctx, args),
            "IIRFilter" => ctor
                ? ctx.createIIRFilter(Doubles(O()!.Value.GetProperty("feedforward")), Doubles(O()!.Value.GetProperty("feedback")))
                : ctx.createIIRFilter(Doubles(args[0]), Doubles(args[1])),
            _ => throw new InvalidOperationException("unknown node kind " + kind),
        };
        if (ctor && O() is JsonElement opts)
        {
            // constructor options: apply as property / param sets, in JS order
            foreach (var p in opts.EnumerateObject())
            {
                if (p.Name is "maxDelayTime" or "numberOfInputs" or "numberOfOutputs" or "feedforward" or "feedback")
                    continue;
                if (n is AudioWorkletNode)
                    continue;   // its options went to the constructor
                if (p.Value.ValueKind == JsonValueKind.Object && p.Value.TryGetProperty("__buf", out _))
                {
                    SetProp(n, p.Name, p.Value);
                    continue;
                }
                if (p.Value.ValueKind == JsonValueKind.Number && TryParam(n, p.Name) is AudioParam ap)
                {
                    ap.value = p.Value.GetDouble();
                    continue;
                }
                SetProp(n, p.Name, p.Value);
            }
        }
        doc?.Dispose();
        return n;
    }

    private static AudioParam? TryParam(AudioNode n, string name)
    {
        try
        {
            return ParamOf(n, name);
        }
        catch { return null; }
    }

    private void SetProp(object target, string prop, JsonElement v)
    {
        object? Buf() => v.ValueKind == JsonValueKind.Object && v.TryGetProperty("__buf", out var b) ? _map[b.GetInt64()] : null;
        switch (target)
        {
            case AudioParam ap when prop == "automationRate":
                ap.automationRate = v.GetString()!;
                return;
            case AudioBufferSourceNode s:
                switch (prop)
                {
                    case "buffer":
                        s.buffer = (AudioBuffer?)Buf();
                        return;
                    case "loop":
                        s.loop = v.GetBoolean();
                        return;
                    case "loopStart":
                        s.loopStart = v.GetDouble();
                        return;
                    case "loopEnd":
                        s.loopEnd = v.GetDouble();
                        return;
                }
                break;
            case ConvolverNode c:
                if (prop == "buffer")
                {
                    c.buffer = (AudioBuffer?)Buf();
                    return;
                }
                if (prop == "normalize")
                {
                    c.normalize = v.GetBoolean();
                    return;
                }
                if (prop == "disableNormalization")
                {
                    c.normalize = !v.GetBoolean();
                    return;
                }
                break;
            case OscillatorNode o when prop == "type":
                o.type = v.GetString()!;
                return;
            case BiquadFilterNode f when prop == "type":
                f.type = v.GetString()!;
                return;
            case AnalyserNode a:
                switch (prop)
                {
                    case "fftSize":
                        a.fftSize = v.GetInt32();
                        return;
                    case "smoothingTimeConstant":
                        a.smoothingTimeConstant = v.GetDouble();
                        return;
                    case "minDecibels":
                        a.minDecibels = v.GetDouble();
                        return;
                    case "maxDecibels":
                        a.maxDecibels = v.GetDouble();
                        return;
                }
                break;
            case WaveShaperNode w:
                if (prop == "curve")
                {
                    if (v.ValueKind == JsonValueKind.Null)
                        w.curve = null;
                    else
                        w.curve = Input.AsSpan(v.GetProperty("__f32").GetInt32(), v.GetProperty("n").GetInt32()).ToArray();
                    return;
                }
                if (prop == "oversample")
                {
                    w.oversample = v.GetString()!;
                    return;
                }
                break;
            case PannerNode pn:
                switch (prop)
                {
                    case "panningModel":
                        pn.panningModel = v.GetString()!;
                        return;
                    case "distanceModel":
                        pn.distanceModel = v.GetString()!;
                        return;
                    case "refDistance":
                        pn.refDistance = v.GetDouble();
                        return;
                    case "maxDistance":
                        pn.maxDistance = v.GetDouble();
                        return;
                    case "rolloffFactor":
                        pn.rolloffFactor = v.GetDouble();
                        return;
                    case "coneInnerAngle":
                        pn.coneInnerAngle = v.GetDouble();
                        return;
                    case "coneOuterAngle":
                        pn.coneOuterAngle = v.GetDouble();
                        return;
                    case "coneOuterGain":
                        pn.coneOuterGain = v.GetDouble();
                        return;
                }
                break;
        }
        if (target is AudioNode node)
        {
            switch (prop)
            {
                case "channelCount":
                    node.channelCount = v.GetInt32();
                    return;
                case "channelCountMode":
                    node.channelCountMode = v.GetString()!;
                    return;
                case "channelInterpretation":
                    node.channelInterpretation = v.GetString()!;
                    return;
            }
        }
        throw new InvalidOperationException($"unhandled set {prop} on {target.GetType().Name}");
    }

    private static double[] Doubles(JsonElement a) => a.EnumerateArray().Select(e => e.GetDouble()).ToArray();

    /// <summary>AudioWorkletNode(ctx, name, options) — the processors the synthetic cases define in JS, ported.</summary>
    private static AudioNode Worklet(BaseAudioContext ctx, JsonElement[] args)
    {
        string name = args[0].GetString()!;
        var o = new AudioWorkletNodeOptions();
        if (args.Length > 1 && args[1].ValueKind == JsonValueKind.Object)
        {
            var j = args[1];
            if (j.TryGetProperty("numberOfInputs", out var ni))
                o.numberOfInputs = ni.GetInt32();
            if (j.TryGetProperty("numberOfOutputs", out var no))
                o.numberOfOutputs = no.GetInt32();
            if (j.TryGetProperty("outputChannelCount", out var oc))
                o.outputChannelCount = oc.EnumerateArray().Select(e => e.GetInt32()).ToArray();
            if (j.TryGetProperty("parameterData", out var pd))
                o.parameterData = pd.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetDouble());
        }
        if (name == "wa-gain")
            try
            {
                ctx.audioWorklet.registerProcessor<WaGainProcessor>(name);
            }
            catch (AudioException) { /* already registered */ }
        return new AudioWorkletNode(ctx, name, o);
    }

    /// <summary>cases.js worklet_gain's processor, ported (JS numbers are doubles; stores round to float32).</summary>
    private sealed class WaGainProcessor : AudioWorkletProcessor
    {
        public static AudioParamDescriptor[] parameterDescriptors => new[]
        {
            new AudioParamDescriptor { name = "gain", defaultValue = 1, minValue = 0, maxValue = 2 },
            new AudioParamDescriptor { name = "k", defaultValue = 0.25, automationRate = "k-rate" },
        };

        public override bool process(float[][][] inputs, float[][][] outputs, IReadOnlyDictionary<string, float[]> p)
        {
            var g = p["gain"];
            var k = p["k"];
            var inp = inputs[0];
            var outp = outputs[0];
            for (int c = 0; c < outp.Length; c++)
            {
                var o = outp[c];
                var x = inp.Length > 0 ? inp[Math.Min(c, inp.Length - 1)] : null;
                for (int i = 0; i < o.Length; i++)
                    o[i] = (float)((x != null ? (double)x[i] : 0) * (g.Length > 1 ? g[i] : g[0]) + (double)k[0] * (g.Length > 1 ? 1 : 0) + (inp.Length > 0 ? 0 : 0.125));
            }
            return currentFrame < 7000;
        }
    }

    private void FreqResponse(JsonElement op, Result r)
    {
        var node = Obj(op[1]);
        int off = op[2].GetInt32(), n = op[3].GetInt32();
        var hz = Input.AsSpan(off, n).ToArray();
        var mag = new float[n];
        var ph = new float[n];
        if (node is BiquadFilterNode b)
            b.getFrequencyResponse(hz, mag, ph);
        else
            ((IIRFilterNode)node).getFrequencyResponse(hz, mag, ph);
        double worst = 0;
        for (int i = 0; i < n; i++)
        {
            float em = Input[off + n + i], ep = Input[off + 2 * n + i];
            double dm = float.IsNaN(em) && float.IsNaN(mag[i]) ? 0 : Math.Abs(mag[i] - em) / Math.Max(1e-30, Math.Abs(em));
            double dp = float.IsNaN(ep) && float.IsNaN(ph[i]) ? 0 : Math.Abs(ph[i] - ep);
            if (double.IsNaN(dm) || double.IsNaN(dp))
            {
                dm = 1;
            }
            worst = Math.Max(worst, Math.Max(dm, dp));
        }
        r.Reads.Add($"getFrequencyResponse({node.GetType().Name}): max rel|Δ| mag / |Δ| phase {worst:G4}");
        r.WorstReadError = Math.Max(r.WorstReadError, worst);
    }

    private void Read(JsonElement op, Result r)
    {
        var an = Get<AnalyserNode>(op[1]);
        string m = op[2].GetString()!;
        int off = op[3].GetInt32(), n = op[4].GetInt32();
        var expect = Input.AsSpan(off, n);
        double worst = 0;
        if (op[5].GetString() == "u8")
        {
            var a = new byte[n];
            if (m == "getByteFrequencyData")
                an.getByteFrequencyData(a);
            else
                an.getByteTimeDomainData(a);
            for (int i = 0; i < n; i++)
                worst = Math.Max(worst, Math.Abs(a[i] - expect[i]));
        }
        else
        {
            var a = new float[n];
            if (m == "getFloatFrequencyData")
                an.getFloatFrequencyData(a);
            else
                an.getFloatTimeDomainData(a);
            for (int i = 0; i < n; i++)
            {
                double e = expect[i], g = a[i];
                double d = double.IsInfinity(e) && e == g ? 0 : Math.Abs(g - e);
                if (m == "getFloatFrequencyData" && e < -200)
                    d = Math.Min(d, 0);   // far below any display range
                worst = Math.Max(worst, d);
            }
        }
        r.Reads.Add($"{m}: max |Δ| {worst:G4}");
        r.WorstReadError = Math.Max(r.WorstReadError, worst);
    }
}
