using BdvEngine.WebAudio.Internal;
using BdvEngine.Three;

namespace BdvEngine.WebAudio;

public sealed class DelayOptions : AudioNodeOptions
{
    public double maxDelayTime = 1;
    public double? delayTime;
}

/// <summary>WebAudio <c>DelayNode</c> (Chrome's <c>Delay</c> kernel: linear interpolation, a-rate
/// <c>delayTime</c> in [0, maxDelayTime]).</summary>
public sealed class DelayNode : AudioNode
{
    public AudioParam delayTime
    {
        get;
    }
    private readonly double _maxDelayTime;
    private DelayKernel[] _kernels;
    private readonly float[] _values = new float[BaseAudioContext.RenderQuantumFrames];

    public DelayNode(BaseAudioContext context, DelayOptions? options = null) : base(context, 1, 1)
    {
        _maxDelayTime = options?.maxDelayTime ?? 1;
        if (!(_maxDelayTime > 0 && _maxDelayTime < 180))
            throw new AudioException("NotSupportedError", $"The max delay time provided ({_maxDelayTime}) is outside the range (0, 180).");
        delayTime = new AudioParam(context, "Delay.delayTime", 0, 0, (float)_maxDelayTime);
        _kernels = new[] { new DelayKernel(_maxDelayTime, (float)context.SampleRateF) };
        if (options?.delayTime is double d)
            delayTime.value = d;
        ApplyNodeOptions(options);
    }

    internal override double TailTime => _maxDelayTime;
    internal override bool RequiresTailProcessing => true;
    internal override double LatencyTime => 0;

    internal override void CheckNumberOfChannelsForInput(AudioNodeInput input)
    {
        int n = input.NumberOfChannels;
        if (n != Outputs[0].NumberOfChannels)
        {
            var old = _kernels;
            var nk = new DelayKernel[n];
            for (int i = 0; i < n; i++)
            {
                nk[i] = new DelayKernel(_maxDelayTime, (float)context.SampleRateF);
                nk[i].WriteIndex = old[0].WriteIndex;
            }
            // copy delay-line contents with the node's channel mixing rules
            int len = old[0].Buffer.Length;
            for (int s = 0; s < len; s += BaseAudioContext.RenderQuantumFrames)
            {
                int m = Math.Min(BaseAudioContext.RenderQuantumFrames, len - s);
                var ob = new AudioBus(old.Length, BaseAudioContext.RenderQuantumFrames);
                var nb = new AudioBus(n, BaseAudioContext.RenderQuantumFrames);
                for (int c = 0; c < old.Length; c++)
                    Array.Copy(old[c].Buffer, s, ob.Channel(c).Mutable, 0, m);
                nb.CopyFrom(ob, Interpretation);
                for (int c = 0; c < n; c++)
                    Array.Copy(nb.Channel(c).Data, 0, nk[c].Buffer, s, m);
            }
            _kernels = nk;
            Outputs[0].SetNumberOfChannels(n);
        }
        base.CheckNumberOfChannelsForInput(input);
    }

    internal override void Process(int frames)
    {
        var dest = Outputs[0].Bus;
        if (_kernels.Length != dest.NumberOfChannels)
        {
            dest.Zero();
            return;
        }
        var src = Inputs[0].Bus;
        if (!Inputs[0].IsConnected)
            src.Zero();
        if (delayTime.IsAudioRate)
        {
            for (int i = 0; i < _kernels.Length; i++)
            {
                delayTime.CalculateSampleAccurateValues(_kernels[i].DelayTimes.AsSpan(0, frames));
                _kernels[i].ProcessARate(src.Channel(i).Data, dest.Channel(i).Mutable, frames);
            }
        }
        else
        {
            for (int i = 0; i < _kernels.Length; i++)
            {
                _kernels[i].DesiredDelayFrames = delayTime.FinalValue() * (double)context.SampleRateF;
                _kernels[i].ProcessKRate(src.Channel(i).Data, dest.Channel(i).Mutable, frames);
            }
        }
    }

    internal override void ProcessOnlyAudioParams(int frames) => delayTime.ProcessOnly(frames);
    private AudioParam[]? _wake;
    internal override AudioParam[] ParamsForWake => _wake ??= new[] { delayTime };
}

internal sealed class DelayKernel
{
    public readonly float[] Buffer;
    public readonly float[] DelayTimes = new float[BaseAudioContext.RenderQuantumFrames];
    private readonly float[] _temp = new float[BaseAudioContext.RenderQuantumFrames];
    private readonly double _maxDelayTime;
    private readonly float _sampleRate;
    public int WriteIndex;
    public double DesiredDelayFrames;

    public DelayKernel(double maxDelayTime, float sampleRate)
    {
        _maxDelayTime = maxDelayTime;
        _sampleRate = sampleRate;
        Buffer = new float[BaseAudioContext.RenderQuantumFrames + AudioScheduledSourceNode.TimeToSampleFrame(maxDelayTime, sampleRate, 2)];
    }

    private void CopyIn(float[] source, int frames)
    {
        int rem = Buffer.Length - WriteIndex;
        int first = Math.Min(frames, rem);
        Array.Copy(source, 0, Buffer, WriteIndex, first);
        if (frames > rem)
            Array.Copy(source, rem, Buffer, 0, frames - rem);
    }

    public void ProcessARate(float[] source, float[] dest, int frames)
    {
        for (int k = 0; k < frames; k++)
        if (float.IsNaN(DelayTimes[k]))
            DelayTimes[k] = (float)_maxDelayTime;
        CopyIn(source, frames);
        int len = Buffer.Length;
        int w = WriteIndex;
        // Chrome's arm64 ProcessARateVector: float positions, 4 frames at a time.
        int k0 = 0;
        {
            float sr = _sampleRate, lenF = len;
            int vw = w;
            int loops = frames / 4;
            for (int n = 0; n < loops; n++, k0 += 4)
            {
                for (int m = 0; m < 4; m++)
                {
                    int wi = vw + m;
                    if (wi >= len)
                        wi -= len;
                    float delay = MathF.Max(DelayTimes[k0 + m], 0);
                    float desired = delay * sr;
                    float pos = (float)wi + (lenF - desired);
                    if (pos >= lenF)
                        pos -= lenF;
                    int r1 = (int)pos;
                    if (r1 >= len)
                        r1 -= len;
                    int r2 = r1 + 1;
                    if (r2 >= len)
                        r2 -= len;
                    float f = pos - (float)r1;
                    float s1 = Buffer[r1], s2 = Buffer[r2];
                    dest[k0 + m] = s1 + f * (s2 - s1);
                }
                vw += 4;
                if (vw >= len)
                    vw -= len;
            }
            w = WriteIndex + k0;
            if (w >= len)
                w -= len;
        }
        for (int i = k0; i < frames; i++)
        {
            double delay = Math.Max(DelayTimes[i], 0);
            double desired = delay * _sampleRate;
            double readPosition = w + len - desired;
            if (readPosition >= len)
                readPosition -= len;
            int r1 = (int)readPosition;
            int r2 = r1 + 1;
            if (r2 >= len)
                r2 -= len;
            float f = (float)(readPosition - r1);
            float s1 = Buffer[r1], s2 = Buffer[r2];
            ++w;
            if (w >= len)
                w -= len;
            dest[i] = s1 + f * (s2 - s1);
        }
        WriteIndex = w;
    }

    public void ProcessKRate(float[] source, float[] dest, int frames)
    {
        int len = Buffer.Length;
        float sr = _sampleRate;
        double delayTime = DesiredDelayFrames / sr;
        delayTime = Math.Clamp(delayTime, 0.0, _maxDelayTime);
        double desired = delayTime * sr;
        int w = WriteIndex;
        double readPosition = w + len - desired;
        if (readPosition >= len)
            readPosition -= len;
        int r1 = (int)readPosition;
        float f = (float)(readPosition - r1);
        CopyIn(source, frames);
        w += frames;
        if (w >= len)
            w -= len;
        WriteIndex = w;
        int rem = len - r1;
        int first = Math.Min(frames, rem);
        Array.Copy(Buffer, r1, dest, 0, first);
        if (frames > rem)
            Array.Copy(Buffer, 0, dest, rem, frames - rem);
        if (f != 0)
        {
            int r2 = (r1 + 1) % len;
            rem = len - r2;
            first = Math.Min(frames, rem);
            Array.Copy(Buffer, r2, _temp, 0, first);
            if (frames > rem)
                Array.Copy(Buffer, 0, _temp, rem, frames - rem);
            for (int i = 0; i < frames; i++)
                _temp[i] = _temp[i] - dest[i];
            for (int i = 0; i < frames; i++)
                dest[i] = _temp[i] * f + dest[i];
        }
    }
}

public sealed class ChannelSplitterOptions : AudioNodeOptions
{
    public int numberOfOutputs = 6;
}

/// <summary>WebAudio <c>ChannelSplitterNode</c>: output i = input channel i (mono each).</summary>
public sealed class ChannelSplitterNode : AudioNode
{
    public ChannelSplitterNode(BaseAudioContext context, ChannelSplitterOptions? options = null)
        : base(context, 1, Math.Clamp(options?.numberOfOutputs ?? 6, 1, BaseAudioContext.MaxNumberOfChannels), 1, options?.numberOfOutputs ?? 6)
    {
        int n = options?.numberOfOutputs ?? 6;
        if (n < 1 || n > BaseAudioContext.MaxNumberOfChannels)
            throw new AudioException("IndexSizeError", $"number of outputs ({n}) must be between 1 and 32.");
        ChannelCountModeValue = "explicit";
        Interpretation = ChannelInterpretation.Discrete;
        Inputs[0].UpdateInternalBus();
    }

    internal override void SetChannelCount(int count)
    {
        if (count != Outputs.Length)
            throw new AudioException("InvalidStateError", $"channelCount cannot be changed from {Outputs.Length}");
    }

    internal override void SetChannelCountMode(string mode)
    {
        if (mode != "explicit")
            throw new AudioException("InvalidStateError", "channelCountMode cannot be changed from 'explicit'");
    }

    internal override void Process(int frames)
    {
        var src = Inputs[0].Bus;
        for (int i = 0; i < Outputs.Length; i++)
        {
            var dst = Outputs[i].Bus;
            if (i < src.NumberOfChannels)
                dst.Channel(0).CopyFrom(src.Channel(i));
            else
                dst.Zero();
        }
    }
}

public sealed class ChannelMergerOptions : AudioNodeOptions
{
    public int numberOfInputs = 6;
}

/// <summary>WebAudio <c>ChannelMergerNode</c>: input i (down-mixed to mono) → output channel i.</summary>
public sealed class ChannelMergerNode : AudioNode
{
    public ChannelMergerNode(BaseAudioContext context, ChannelMergerOptions? options = null)
        : base(context, Math.Clamp(options?.numberOfInputs ?? 6, 1, BaseAudioContext.MaxNumberOfChannels), 1, options?.numberOfInputs ?? 6, 1)
    {
        int n = options?.numberOfInputs ?? 6;
        if (n < 1 || n > BaseAudioContext.MaxNumberOfChannels)
            throw new AudioException("IndexSizeError", $"number of inputs ({n}) must be between 1 and 32.");
        ChannelCountModeValue = "explicit";
        foreach (var i in Inputs)
            i.UpdateInternalBus();
    }

    internal override void SetChannelCount(int count)
    {
        if (count != 1)
            throw new AudioException("InvalidStateError", "channelCount must be 1");
    }

    internal override void SetChannelCountMode(string mode)
    {
        if (mode != "explicit")
            throw new AudioException("InvalidStateError", "channelCountMode must be 'explicit'");
    }

    internal override void Process(int frames)
    {
        var output = Outputs[0].Bus;
        for (int i = 0; i < Inputs.Length; i++)
        {
            var src = Inputs[i].Bus;
            output.Channel(i).CopyFrom(src.Channel(0));
        }
    }
}

public sealed class WaveShaperOptions : AudioNodeOptions
{
    /// <summary>JS <c>curve</c> (a Float32Array; a float[] converts implicitly).</summary>
    public Float32Array? curve;
    public string? oversample;
}

/// <summary>WebAudio <c>WaveShaperNode</c> — Chrome 154's <c>WaveShaperHandler</c>: the curve lookup as Chrome's
/// vector code computes it (in float: (x+1)·(n−1)/2, clipped, truncated index, linear interpolation), and
/// <c>oversample</c> "2x" / "4x" through Chrome's up/down-samplers (128-tap and 256-tap half-band filters, the
/// second 4× stage through an FFT convolver), with their latency and Chrome's tail rule (∞ when curve(0) ≠ 0).</summary>
public sealed class WaveShaperNode : AudioNode
{
    private const int SubBlock = 128;
    private float[]? _curve;
    private string _oversample = "none";
    private double _tailTime, _latencyTime;
    private Kernel[] _kernels = { new() };
    private readonly float[] _vi = new float[4 * SubBlock], _idx = new float[4 * SubBlock], _v1 = new float[4 * SubBlock],
        _v2 = new float[4 * SubBlock], _f = new float[4 * SubBlock];

    private sealed class Kernel
    {
        public float[]? Temp, Temp2;
        public UpSampler? Up, Up2;
        public DownSampler? Down, Down2;
        public bool Initialized => Temp != null;
        public void LazyInitialize()
        {
            if (Initialized)
                return;
            Temp = new float[SubBlock * 2];
            Temp2 = new float[SubBlock * 4];
            Up = new UpSampler(SubBlock);
            Down = new DownSampler(SubBlock * 2);
            Up2 = new UpSampler(SubBlock * 2);
            Down2 = new DownSampler(SubBlock * 4);
        }
    }

    public WaveShaperNode(BaseAudioContext context, WaveShaperOptions? options = null) : base(context, 1, 1)
    {
        if (options?.curve != null)
            curve = options.curve;
        if (options?.oversample != null)
            oversample = options.oversample;
        ApplyNodeOptions(options);
    }

    /// <summary>JS <c>curve: Float32Array | null</c>: setting copies the elements (a float[] converts implicitly); reading
    /// gives a copy of the curve in use (as Chrome does).</summary>
    public Float32Array? curve
    {
        get => _curve == null ? null : new Float32Array((float[])_curve.Clone());
        set
        {
            if (value != null && value.length < 2)
                throw new AudioException("InvalidAccessError", $"The curve length provided ({value.length}) is less than the minimum bound (2).");
            using (context.Mutate())
            {
                if (value == null || value.length == 0)
                {
                    _curve = null;
                    _tailTime = 0;
                    return;
                }
                _curve = value.AsSpan().ToArray();
                _tailTime = CurveValue(0.0f, _curve) == 0 ? 0 : double.PositiveInfinity;
            }
        }
    }

    /// <summary>Chrome's scalar WaveShaperCurveValue (used for the tail rule).</summary>
    private static double CurveValue(float input, float[] curve)
    {
        double vi = 0.5 * (input + 1) * (curve.Length - 1);
        if (vi < 0)
            return curve[0];
        if (vi >= curve.Length - 1)
            return curve[^1];
        int i1 = (int)vi;
        double f = vi - i1;
        return (1.0 - f) * curve[i1] + f * curve[i1 + 1];
    }

    /// <summary>"none" | "2x" | "4x".</summary>
    public string oversample
    {
        get => _oversample;
        set
        {
            if (value is not ("none" or "2x" or "4x"))
                return;
            using (context.Mutate())
            {
                _oversample = value;
                ApplyOversample();
            }
        }
    }

    private void ApplyOversample()
    {
        foreach (var k in _kernels)
        {
            switch (_oversample)
            {
                case "none":
                    if (k.Initialized)
                    {
                        k.Up!.Reset();
                        k.Down!.Reset();
                        k.Up2!.Reset();
                        k.Down2!.Reset();
                    }
                    break;
                case "2x":
                    k.LazyInitialize();
                    k.Up2!.Reset();
                    k.Down2!.Reset();
                    break;
                default:
                    k.LazyInitialize();
                    break;
            }
        }
        var first = _kernels.Length > 0 ? _kernels[0] : null;
        if (first == null || _oversample == "none")
            _latencyTime = 0;
        else if (_oversample == "2x")
            _latencyTime = (double)(first.Up!.LatencyFrames + first.Down!.LatencyFrames) / context.SampleRateF;
        else
            _latencyTime = (double)(first.Up!.LatencyFrames + first.Down!.LatencyFrames + (first.Up2!.LatencyFrames + first.Down2!.LatencyFrames) / 2) / context.SampleRateF;
    }

    internal override bool RequiresTailProcessing => true;
    internal override double TailTime => _tailTime;
    internal override double LatencyTime => _latencyTime;

    internal override void CheckNumberOfChannelsForInput(AudioNodeInput input)
    {
        int n = input.NumberOfChannels;
        if (n != Outputs[0].NumberOfChannels || _kernels.Length != n)
        {
            Outputs[0].SetNumberOfChannels(n);
            _kernels = new Kernel[n];
            for (int i = 0; i < n; i++)
            {
                _kernels[i] = new Kernel();
                if (_oversample != "none")
                    _kernels[i].LazyInitialize();
            }
        }
        base.CheckNumberOfChannelsForInput(input);
    }

    internal override void Process(int frames)
    {
        var output = Outputs[0].Bus;
        var input = Inputs[0].Bus;
        if (!Inputs[0].IsConnected)
            input.Zero();
        var curve = _curve;
        for (int c = 0; c < _kernels.Length && c < output.NumberOfChannels; c++)
        {
            var src = input.Channel(Math.Min(c, input.NumberOfChannels - 1)).Data;
            var dst = output.Channel(c).Mutable;
            if (curve == null)
            {
                Array.Copy(src, dst, frames);
                continue;
            }
            var k = _kernels[c];
            for (int off = 0; off < frames; off += SubBlock)
            {
                int n = Math.Min(SubBlock, frames - off);
                switch (_oversample)
                {
                    case "none":
                        CurveValues(dst, off, src, off, n, curve);
                        break;
                    case "2x":
                        k.Up!.Process(src, off, k.Temp!);
                        CurveValues(k.Temp!, 0, k.Temp!, 0, n * 2, curve);
                        k.Down!.Process(k.Temp!, dst, off);
                        break;
                    default:
                        k.Up!.Process(src, off, k.Temp!);
                        k.Up2!.Process(k.Temp!, 0, k.Temp2!);
                        CurveValues(k.Temp2!, 0, k.Temp2!, 0, n * 4, curve);
                        k.Down2!.Process(k.Temp2!, k.Temp!, 0);
                        k.Down!.Process(k.Temp!, dst, off);
                        break;
                }
            }
        }
    }

    /// <summary>WaveShaperCurveValues, as Chrome's arm64 build runs it (vDSP element ops + NEON index conversion).</summary>
    private unsafe void CurveValues(float[] dest, int destOff, float[] source, int srcOff, int n, float[] curve)
    {
        int len = curve.Length, max = len - 1;
        float scale = (float)(0.5 * (len - 1));
        float hi = len - 1;
        fixed (float* vi = _vi, idx = _idx, v1 = _v1, v2 = _v2, f = _f, s = source, d = dest, cv = curve)
        {
            for (int k = 0; k < n; k++)
            {
                float v = s[srcOff + k] + 1.0f;     // Vsadd
                v = v * scale;                       // Vsmul
                vi[k] = v < 0 ? 0 : v > hi ? hi : v; // Vclip
            }
            for (int k = 0; k < n; k++)
            {
                float v = vi[k];
                int i1 = v != v ? 0 : v >= 2147483648f ? int.MaxValue : (int)v;   // vcvtq_s32_f32
                i1 = Math.Max(Math.Min(i1, max), 0);
                idx[k] = i1;
                int i2 = Math.Max(Math.Min(i1 + 1, max), 0);
                v1[k] = cv[i1];
                v2[k] = cv[i2];
            }
            for (int k = 0; k < n; k++)
            {
                float fk = vi[k] - idx[k];           // Vsub
                float dv = v2[k] - v1[k];            // Vsub
                dv = fk * dv;                        // Vmul
                d[destOff + k] = dv + v1[k];         // Vadd
            }
        }
    }
}

public sealed class PannerOptions : AudioNodeOptions
{
    public string? panningModel, distanceModel;
    public double? positionX, positionY, positionZ, orientationX, orientationY, orientationZ;
    public double? refDistance, maxDistance, rolloffFactor, coneInnerAngle, coneOuterAngle, coneOuterGain;
}

/// <summary>WebAudio <c>PannerNode</c>: equal-power panning (HRTF falls back to equal-power), the three
/// distance models and cones, k-rate positions (Chrome's equal-power formulas).</summary>
public sealed class PannerNode : AudioNode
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
    public AudioParam orientationX
    {
        get;
    }
    public AudioParam orientationY
    {
        get;
    }
    public AudioParam orientationZ
    {
        get;
    }
    public string panningModel = "equalpower";
    public string distanceModel = "inverse";
    public double refDistance = 1, maxDistance = 10000, rolloffFactor = 1, coneInnerAngle = 360, coneOuterAngle = 360, coneOuterGain = 0;

    public PannerNode(BaseAudioContext context, PannerOptions? options = null) : base(context, 1, 1, 2, 2)
    {
        const float big = float.MaxValue;
        positionX = new AudioParam(context, "Panner.positionX", 0, -big, big);
        positionY = new AudioParam(context, "Panner.positionY", 0, -big, big);
        positionZ = new AudioParam(context, "Panner.positionZ", 0, -big, big);
        orientationX = new AudioParam(context, "Panner.orientationX", 1, -big, big);
        orientationY = new AudioParam(context, "Panner.orientationY", 0, -big, big);
        orientationZ = new AudioParam(context, "Panner.orientationZ", 0, -big, big);
        ChannelCountModeValue = "clamped-max";
        if (options != null)
        {
            if (options.panningModel != null)
                panningModel = options.panningModel;
            if (options.distanceModel != null)
                distanceModel = options.distanceModel;
            if (options.positionX is double px)
                positionX.value = px;
            if (options.positionY is double py)
                positionY.value = py;
            if (options.positionZ is double pz)
                positionZ.value = pz;
            if (options.orientationX is double ox)
                orientationX.value = ox;
            if (options.orientationY is double oy)
                orientationY.value = oy;
            if (options.orientationZ is double oz)
                orientationZ.value = oz;
            if (options.refDistance is double rd)
                refDistance = rd;
            if (options.maxDistance is double md)
                maxDistance = md;
            if (options.rolloffFactor is double rf)
                rolloffFactor = rf;
            if (options.coneInnerAngle is double ci)
                coneInnerAngle = ci;
            if (options.coneOuterAngle is double co)
                coneOuterAngle = co;
            if (options.coneOuterGain is double cg)
                coneOuterGain = cg;
            ApplyNodeOptions(options);
        }
    }

    public void setPosition(double x, double y, double z)
    {
        positionX.value = x;
        positionY.value = y;
        positionZ.value = z;
    }
    public void setOrientation(double x, double y, double z)
    {
        orientationX.value = x;
        orientationY.value = y;
        orientationZ.value = z;
    }

    private HrtfPanner? _hrtf;
    private float[]? _gains;
    private bool IsHrtf => panningModel == "HRTF";
    internal override bool RequiresTailProcessing => IsHrtf;
    internal override double TailTime => IsHrtf ? 0.002 + HrtfDatabase.FftSizeFor((float)context.SampleRateF) / 2 / context.SampleRateF : 0;
    internal override double LatencyTime => IsHrtf ? HrtfDatabase.FftSizeFor((float)context.SampleRateF) / 2 / context.SampleRateF : 0;

    internal override void Process(int frames)
    {
        var output = Outputs[0].Bus;
        if (IsHrtf)
        {
            ProcessHrtf(frames);
            return;
        }      // (runs on with a silent input: its convolver tail)
        if (!Inputs[0].IsConnected)
        {
            output.Zero();
            return;
        }
        var input = Inputs[0].Bus;
        var l = context.listener;
        double sx = positionX.FinalValue(), sy = positionY.FinalValue(), sz = positionZ.FinalValue();
        double lx = l.positionX.FinalValue(), ly = l.positionY.FinalValue(), lz = l.positionZ.FinalValue();
        double fx = l.forwardX.FinalValue(), fy = l.forwardY.FinalValue(), fz = l.forwardZ.FinalValue();
        double ux = l.upX.FinalValue(), uy = l.upY.FinalValue(), uz = l.upZ.FinalValue();
        var (azimuth, _) = AzimuthElevation(sx - lx, sy - ly, sz - lz, fx, fy, fz, ux, uy, uz);
        double dist = Math.Sqrt((sx - lx) * (sx - lx) + (sy - ly) * (sy - ly) + (sz - lz) * (sz - lz));
        double gain = DistanceGain(dist) * ConeGain(sx, sy, sz, lx, ly, lz);
        // EqualPowerPanner::Pan
        azimuth = Math.Clamp(azimuth, -180.0, 180.0);
        if (azimuth < -90)
            azimuth = -180 - azimuth;
        else if (azimuth > 90)
            azimuth = 180 - azimuth;
        var srcL = input.Channel(0).Data;
        var srcR = input.NumberOfChannels > 1 ? input.Channel(1).Data : srcL;
        var dL = output.Channel(0).Mutable;
        var dR = output.Channel(1).Mutable;
        if (input.NumberOfChannels == 1)
        {
            double panPosition = (azimuth + 90) / 180;
            double gl = Fdlibm.cos(0.5 * Math.PI * panPosition), gr = Fdlibm.sin(0.5 * Math.PI * panPosition);
            for (int i = 0; i < frames; i++)
            {
                float x = srcL[i];
                dL[i] = (float)(x * gl * gain);
                dR[i] = (float)(x * gr * gain);
            }
        }
        else
        {
            double panPosition = azimuth <= 0 ? (azimuth + 90) / 90 : azimuth / 90;
            double gl = Fdlibm.cos(0.5 * Math.PI * panPosition), gr = Fdlibm.sin(0.5 * Math.PI * panPosition);
            for (int i = 0; i < frames; i++)
            {
                float inL = srcL[i], inR = srcR[i];
                if (azimuth <= 0)
                {
                    dL[i] = (float)((inL + inR * gl) * gain);
                    dR[i] = (float)(inR * gr * gain);
                }
                else
                {
                    dL[i] = (float)(inL * gl * gain);
                    dR[i] = (float)((inR + inL * gr) * gain);
                }
            }
        }
    }

    /// <summary>Chrome's PannerHandler with the HRTF panner: azimuth / elevation per quantum (the first sample's
    /// position when the positions are automated — Blink's HRTF panner is k-rate), distance and cone gain per sample
    /// when automated.</summary>
    private void ProcessHrtf(int frames)
    {
        var output = Outputs[0].Bus;
        var input = Inputs[0].Bus;
        if (_hrtf == null)
        {
            // [dom-text] Chrome: a realtime context cannot block on the HRTF loader (started when the context was created) — the
            // panner outputs silence until the database is built; an offline context waits for it
            if (context is AudioContext && HrtfDatabase.Loaded((float)context.SampleRateF) == null)
            {
                HrtfDatabase.LoadAsync((float)context.SampleRateF);
                output.Zero();
                return;
            }
            _hrtf = new HrtfPanner((float)context.SampleRateF);
        }
        var l = context.listener;
        bool sampleAccurate = positionX.HasSampleAccurateValues() || positionY.HasSampleAccurateValues() || positionZ.HasSampleAccurateValues()
            || orientationX.HasSampleAccurateValues() || orientationY.HasSampleAccurateValues() || orientationZ.HasSampleAccurateValues()
            || l.positionX.HasSampleAccurateValues() || l.positionY.HasSampleAccurateValues() || l.positionZ.HasSampleAccurateValues()
            || l.forwardX.HasSampleAccurateValues() || l.forwardY.HasSampleAccurateValues() || l.forwardZ.HasSampleAccurateValues()
            || l.upX.HasSampleAccurateValues() || l.upY.HasSampleAccurateValues() || l.upZ.HasSampleAccurateValues();
        var srcL = input.Channel(0).Data;
        var srcR = input.NumberOfChannels > 1 ? input.Channel(1).Data : null;
        var dL = output.Channel(0).Mutable;
        var dR = output.Channel(1).Mutable;
        if (!sampleAccurate)
        {
            double sx = positionX.FinalValue(), sy = positionY.FinalValue(), sz = positionZ.FinalValue();
            double lx = l.positionX.FinalValue(), ly = l.positionY.FinalValue(), lz = l.positionZ.FinalValue();
            var (az, el) = AzimuthElevationF((float)sx, (float)sy, (float)sz, (float)lx, (float)ly, (float)lz, l.forwardX.FinalValue(), l.forwardY.FinalValue(), l.forwardZ.FinalValue(),
                                             l.upX.FinalValue(), l.upY.FinalValue(), l.upZ.FinalValue());
            _hrtf.Pan(az, el, srcL, srcR, dL, dR, frames);
            double dist = Math.Sqrt((sx - lx) * (sx - lx) + (sy - ly) * (sy - ly) + (sz - lz) * (sz - lz));
            float gain = (float)(DistanceGain(dist) * ConeGainAt(sx, sy, sz, lx, ly, lz, orientationX.IntrinsicValue, orientationY.IntrinsicValue, orientationZ.IntrinsicValue));
            for (int i = 0; i < frames; i++)
            {
                dL[i] *= gain;
                dR[i] *= gain;
            }
            return;
        }
        Span<float> px = stackalloc float[frames], py = stackalloc float[frames], pz = stackalloc float[frames];
        Span<float> ox = stackalloc float[frames], oy = stackalloc float[frames], oz = stackalloc float[frames];
        Span<float> lpx = stackalloc float[frames], lpy = stackalloc float[frames], lpz = stackalloc float[frames];
        Span<float> fx = stackalloc float[frames], fy = stackalloc float[frames], fz = stackalloc float[frames];
        Span<float> ux = stackalloc float[frames], uy = stackalloc float[frames], uz = stackalloc float[frames];
        void Vals(AudioParam p, Span<float> v)
        {
            if (p.HasSampleAccurateValues())
                p.CalculateSampleAccurateValues(v);
            else
                v.Fill(p.FinalValue());
        }
        Vals(positionX, px);
        Vals(positionY, py);
        Vals(positionZ, pz);
        Vals(orientationX, ox);
        Vals(orientationY, oy);
        Vals(orientationZ, oz);
        Vals(l.positionX, lpx);
        Vals(l.positionY, lpy);
        Vals(l.positionZ, lpz);
        Vals(l.forwardX, fx);
        Vals(l.forwardY, fy);
        Vals(l.forwardZ, fz);
        Vals(l.upX, ux);
        Vals(l.upY, uy);
        Vals(l.upZ, uz);
        var (az0, el0) = AzimuthElevationF(px[0], py[0], pz[0], lpx[0], lpy[0], lpz[0], fx[0], fy[0], fz[0], ux[0], uy[0], uz[0]);
        _hrtf.Pan(az0, el0, srcL, srcR, dL, dR, frames);
        for (int i = 0; i < frames; i++)
        {
            double sx = px[i], sy = py[i], sz = pz[i], lx = lpx[i], ly = lpy[i], lz = lpz[i];
            double dist = Math.Sqrt((sx - lx) * (sx - lx) + (sy - ly) * (sy - ly) + (sz - lz) * (sz - lz));
            float g = (float)(DistanceGain(dist) * ConeGainAt(sx, sy, sz, lx, ly, lz, ox[i], oy[i], oz[i]));
            dL[i] *= g;
            dR[i] *= g;
        }
    }

    /// <summary>Chrome's <c>CalculateAzimuthElevation</c> with gfx::Vector3dF semantics (float vectors, double
    /// lengths): the HRTF panner picks kernels by index, so a direction on an index boundary must round as in
    /// Chrome.</summary>
    private static (double az, double el) AzimuthElevationF(float sx, float sy, float sz, float lx, float ly, float lz,
                                                           float fx, float fy, float fz, float ux, float uy, float uz)
    {
        float dx = sx - lx, dy = sy - ly, dz = sz - lz;
        if (dx == 0 && dy == 0 && dz == 0)
            return (0, 0);
        Normalize(ref dx, ref dy, ref dz);
        var (rx, ry, rz) = Cross(fx, fy, fz, ux, uy, uz);
        Normalize(ref rx, ref ry, ref rz);
        float nfx = fx, nfy = fy, nfz = fz;
        Normalize(ref nfx, ref nfy, ref nfz);
        var (upx, upy, upz) = Cross(rx, ry, rz, nfx, nfy, nfz);
        float upProj = dx * upx + dy * upy + dz * upz;
        float px = dx - upx * upProj, py = dy - upy * upProj, pz = dz - upz * upProj;
        Normalize(ref px, ref py, ref pz);
        double azimuth = Math.Acos(Math.Clamp(rx * px + ry * py + rz * pz, -1.0f, 1.0f)) * 180.0 / Math.PI;
        if (double.IsNaN(azimuth))
            azimuth = 0;
        double frontBack = px * nfx + py * nfy + pz * nfz;
        if (frontBack < 0.0)
            azimuth = 360.0 - azimuth;
        if (azimuth >= 0.0 && azimuth <= 270.0)
            azimuth = 90.0 - azimuth;
        else
            azimuth = 450.0 - azimuth;
        double elevation = 90 - Math.Acos(Math.Clamp(upProj, -1.0f, 1.0f)) * 180.0 / Math.PI;
        if (double.IsNaN(elevation))
            elevation = 0;
        if (elevation > 90.0)
            elevation = 180.0 - elevation;
        else if (elevation < -90.0)
            elevation = -180.0 - elevation;
        return (azimuth, elevation);

        static void Normalize(ref float x, ref float y, ref float z)
        {
            double l2 = (double)x * x + (double)y * y + (double)z * z;
            if (l2 < 0.0001 * 0.0001)
                return;         // gfx: too short to normalise (straight up: azimuth 0)
            float l = (float)Math.Sqrt(l2);           // gfx::Vector3dF::Length() is a float
            x /= l;
            y /= l;
            z /= l;
        }
        static (float, float, float) Cross(float ax, float ay, float az, float bx, float by, float bz)
        {
            double x = ax, y = ay, z = az;
            return ((float)(y * bz - z * by), (float)(z * bx - x * bz), (float)(x * by - y * bx));
        }
    }

    private double DistanceGain(double d)
    {
        switch (distanceModel)
        {
            case "linear":
                {
                    double dd = Math.Clamp(d, refDistance, maxDistance);
                    double denom = maxDistance - refDistance;
                    return denom <= 0 ? 1 : 1 - Math.Min(rolloffFactor, 1) * (dd - refDistance) / denom;
                }
            case "exponential":
                return Math.Pow(Math.Max(d, refDistance) / refDistance, -rolloffFactor);
            default:
                {
                    double dd = Math.Max(d, refDistance);
                    return refDistance / (refDistance + rolloffFactor * (dd - refDistance));
                }
        }
    }

    private double ConeGain(double sx, double sy, double sz, double lx, double ly, double lz)
        => ConeGainAt(sx, sy, sz, lx, ly, lz, orientationX.IntrinsicValue, orientationY.IntrinsicValue, orientationZ.IntrinsicValue);

    private double ConeGainAt(double sx, double sy, double sz, double lx, double ly, double lz, double ox, double oy, double oz)
    {
        if ((ox == 0 && oy == 0 && oz == 0) || (coneInnerAngle == 360 && coneOuterAngle == 360))
            return 1;
        double vx = lx - sx, vy = ly - sy, vz = lz - sz;
        double vn = Math.Sqrt(vx * vx + vy * vy + vz * vz), on = Math.Sqrt(ox * ox + oy * oy + oz * oz);
        if (vn == 0)
            return 1;
        double cos = (vx * ox + vy * oy + vz * oz) / (vn * on);
        double angle = Math.Acos(Math.Clamp(cos, -1, 1)) * 180 / Math.PI;
        double absAngle = Math.Abs(angle);
        double inner = Math.Abs(coneInnerAngle) / 2, outer = Math.Abs(coneOuterAngle) / 2;
        if (absAngle <= inner)
            return 1;
        if (absAngle >= outer)
            return coneOuterGain;
        double x = (absAngle - inner) / (outer - inner);
        return (1 - x) + coneOuterGain * x;
    }

    private static (double az, double el) AzimuthElevation(double dx, double dy, double dz, double fx, double fy, double fz, double ux, double uy, double uz)
    {
        double len = Math.Sqrt(dx * dx + dy * dy + dz * dz);
        if (len == 0)
            return (0, 0);
        dx /= len;
        dy /= len;
        dz /= len;
        // listener right = forward × up
        double rx = fy * uz - fz * uy, ry = fz * ux - fx * uz, rz = fx * uy - fy * ux;
        double rl = Math.Sqrt(rx * rx + ry * ry + rz * rz);
        if (rl == 0)
            return (0, 0);
        rx /= rl;
        ry /= rl;
        rz /= rl;
        double ul = Math.Sqrt(ux * ux + uy * uy + uz * uz);
        double unx = ux / ul, uny = uy / ul, unz = uz / ul;
        double upProj = dx * unx + dy * uny + dz * unz;
        double px = dx - upProj * unx, py = dy - upProj * uny, pz = dz - upProj * unz;
        double pl = Math.Sqrt(px * px + py * py + pz * pz);
        double azimuth = 0;
        if (pl > 0)
        {
            px /= pl;
            py /= pl;
            pz /= pl;
            azimuth = Math.Acos(Math.Clamp(px * rx + py * ry + pz * rz, -1, 1)) * 180 / Math.PI;
            double front = px * fx + py * fy + pz * fz;
            if (front < 0)
                azimuth = 360 - azimuth;
            if (azimuth >= 0 && azimuth <= 270)
                azimuth = 90 - azimuth;
            else
                azimuth = 450 - azimuth;
        }
        double elevation = 90 - Math.Acos(Math.Clamp(upProj, -1, 1)) * 180 / Math.PI;
        return (azimuth, elevation);
    }
}
