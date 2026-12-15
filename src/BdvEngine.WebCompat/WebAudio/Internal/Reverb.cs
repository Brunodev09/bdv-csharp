namespace BdvEngine.WebAudio.Internal;

/// <summary>Chrome's <c>Reverb</c>: one <see cref="ReverbConvolver"/> per response channel (≥ 2).</summary>
internal sealed unsafe class Reverb
{
    private const float GainCalibration = -58;
    private const float GainCalibrationSampleRate = 44100;
    private const float MinPower = 0.000125f;
    private readonly ReverbConvolver[] _convolvers;
    private readonly int _responseChannels;
    private readonly AudioBus? _temp;
    public readonly int ImpulseResponseLength;

    public Reverb(float[][] response, float sampleRate, int renderSliceSize, int maxFftSize, bool normalize)
    {
        float scale = 1;
        if (normalize)
            scale = CalculateNormalizationScale(response, sampleRate);
        ImpulseResponseLength = response[0].Length;
        _responseChannels = response.Length;
        int num = Math.Max(_responseChannels, 2);
        _convolvers = new ReverbConvolver[num];
        int phase = 0;
        for (int i = 0; i < num; i++)
        {
            _convolvers[i] = new ReverbConvolver(response[Math.Min(i, _responseChannels - 1)], renderSliceSize, maxFftSize, phase, scale);
            phase += renderSliceSize;
        }
        if (_responseChannels == 4)
            _temp = new AudioBus(2, renderSliceSize);
    }

    private static float CalculateNormalizationScale(float[][] response, float sampleRate)
    {
        int channels = response.Length, length = response[0].Length;
        float power = 0;
        for (int c = 0; c < channels; c++)
        {
            var d = response[c];
            if (Accelerate.Use)
            {
                fixed (float* p = d)
                    power += Accelerate.Svesq(p, length);
                continue;
            }
            // vDSP_svesq: sum of squares (accumulated in double here, rounded once).
            double sum = 0;
            for (int i = 0; i < length; i++)
                sum += (double)d[i] * d[i];
            power += (float)sum;
        }
        power = MathF.Sqrt(power / (channels * length));
        if (!float.IsFinite(power) || power < MinPower)
            power = MinPower;
        float scale = 1 / power;
        scale *= Fdlibm.powf(10, GainCalibration * 0.05f);
        if (sampleRate != 0)
            scale *= GainCalibrationSampleRate / sampleRate;
        if (channels == 4)
            scale *= 0.5f;
        return scale;
    }

    public void Process(AudioBus source, AudioBus dest, int frames)
    {
        if (dest.NumberOfChannels > 2)
        {
            dest.Zero();
            return;
        }
        int nIn = source.NumberOfChannels, nOut = dest.NumberOfChannels, nResp = _responseChannels;
        var srcL = source.Channel(0);
        var dstL = dest.Channel(0);
        if (nIn == 2 && (nResp == 1 || nResp == 2) && nOut == 2)
        {
            _convolvers[0].Process(srcL, dstL, frames);
            _convolvers[1].Process(source.Channel(1), dest.Channel(1), frames);
        }
        else if (nIn == 1 && nOut == 2 && nResp == 2)
        {
            _convolvers[0].Process(srcL, dstL, frames);
            _convolvers[1].Process(srcL, dest.Channel(1), frames);
        }
        else if (nIn == 1 && nResp == 1)
        {
            _convolvers[0].Process(srcL, dstL, frames);
            if (nOut == 2)
                dest.Channel(1).Zero();
        }
        else if (nIn == 2 && nResp == 4 && nOut == 2)
        {
            _convolvers[0].Process(srcL, dstL, frames);
            _convolvers[1].Process(srcL, dest.Channel(1), frames);
            _convolvers[2].Process(source.Channel(1), _temp!.Channel(0), frames);
            _convolvers[3].Process(source.Channel(1), _temp.Channel(1), frames);
            dest.SumFrom(_temp);
        }
        else if (nIn == 1 && nResp == 4 && nOut == 2)
        {
            _convolvers[0].Process(srcL, dstL, frames);
            _convolvers[1].Process(srcL, dest.Channel(1), frames);
            _convolvers[2].Process(srcL, _temp!.Channel(0), frames);
            _convolvers[3].Process(srcL, _temp.Channel(1), frames);
            dest.SumFrom(_temp);
        }
        else
            dest.Zero();
    }
}

internal sealed class ReverbConvolver
{
    private const int MinFftSize = 128;
    private readonly List<ReverbConvolverStage> _stages = new();
    private readonly ReverbAccumulationBuffer _accumulation;

    public ReverbConvolver(float[] ir, int renderSliceSize, int maxFftSize, int convolverRenderPhase, float scale)
    {
        int total = ir.Length;
        _accumulation = new ReverbAccumulationBuffer(total + renderSliceSize);
        int stageOffset = 0, i = 0, fftSize = MinFftSize;
        while (stageOffset < total)
        {
            int stageSize = fftSize / 2;
            if (stageSize + stageOffset > total)
                stageSize = total - stageOffset;
            int renderPhase = convolverRenderPhase + i * renderSliceSize;
            bool direct = stageOffset == 0;
            _stages.Add(new ReverbConvolverStage(ir, 0, stageOffset, stageSize, fftSize, renderPhase, renderSliceSize, _accumulation, scale, direct));
            stageOffset += stageSize;
            ++i;
            if (!direct)
                fftSize *= 2;
            if (fftSize > maxFftSize)
                fftSize = maxFftSize;
        }
    }

    public void Process(BusChannel source, BusChannel dest, int frames)
    {
        var src = source.Data;
        bool silent = source.IsSilent;
        foreach (var s in _stages)
            s.Process(src, silent, frames);
        _accumulation.ReadAndClear(dest.Mutable, frames);
    }
}

internal sealed class ReverbAccumulationBuffer
{
    private readonly float[] _buffer;
    private int _readIndex;
    public ReverbAccumulationBuffer(int length)
    {
        _buffer = new float[length];
    }
    public int Length => _buffer.Length;

    public void ReadAndClear(float[] dest, int frames)
    {
        int len = _buffer.Length;
        int avail = len - _readIndex;
        int n1 = Math.Min(frames, avail), n2 = frames - n1;
        Array.Copy(_buffer, _readIndex, dest, 0, n1);
        Array.Clear(_buffer, _readIndex, n1);
        if (n2 > 0)
        {
            Array.Copy(_buffer, 0, dest, n1, n2);
            Array.Clear(_buffer, 0, n2);
        }
        _readIndex = (_readIndex + frames) % len;
    }

    public void UpdateReadIndex(ref int readIndex, int frames) => readIndex = (readIndex + frames) % _buffer.Length;

    public unsafe void Accumulate(float[] source, int frames, ref int readIndex, int delayFrames)
    {
        int len = _buffer.Length;
        int writeIndex = (int)(((long)readIndex + delayFrames) % len);
        readIndex = (readIndex + frames) % len;
        int avail = len - writeIndex;
        int n1 = Math.Min(frames, avail), n2 = frames - n1;
        if (Accelerate.Use)
        {
            // vector_math::Vadd (vDSP_vadd on a Mac, as Chrome): the same sums, one call
            fixed (float* s = source, b = _buffer)
            {
                Accelerate.Vadd(s, b + writeIndex, b + writeIndex, n1);
                if (n2 > 0)
                    Accelerate.Vadd(s + n1, b, b, n2);
            }
            return;
        }
        for (int i = 0; i < n1; i++)
            _buffer[writeIndex + i] = source[i] + _buffer[writeIndex + i];
        for (int i = 0; i < n2; i++)
            _buffer[i] = source[n1 + i] + _buffer[i];
    }
}

internal sealed class ReverbConvolverStage
{
    private readonly ReverbAccumulationBuffer _acc;
    private int _accReadIndex;
    private readonly bool _direct;
    private readonly FftFrame? _kernel;
    private readonly FftConvolver? _fftConvolver;
    private readonly DirectConvolver? _directConvolver;
    private readonly float[] _temporary;
    private readonly float[] _preDelay;
    private readonly int _preDelayLength, _postDelayLength;
    private int _preReadWriteIndex;
    private long _framesProcessed;
    // Silence bookkeeping (exact skip of all-zero blocks): which pre-delay slices hold a silent quantum,
    // and whether the kernel is finite (0·Inf = NaN must still reach the output as in Chrome).
    private readonly int _slice;
    private readonly bool[] _preSilent;
    private readonly bool _kernelFinite = true;

    public ReverbConvolverStage(float[] ir, int reverbTotalLatency, int stageOffset, int stageLength, int fftSize, int renderPhase,
                                int renderSliceSize, ReverbAccumulationBuffer acc, float scale, bool direct)
    {
        _acc = acc;
        _direct = direct;
        if (!direct)
        {
            _kernel = new FftFrame(fftSize);
            _kernel.DoPaddedFFT(ir.AsSpan(stageOffset, stageLength));
            _kernel.TrimScratch();   // [perf-mem] a kernel keeps only its bins (the pad doubled every partition's memory)
            if (scale != 1)
                _kernel.ScaleFFT(scale);
            _kernelFinite = _kernel.IsFinite();
            _fftConvolver = new FftConvolver(fftSize);
        }
        else
        {
            var k = new float[fftSize / 2];
            Array.Copy(ir, 0, k, 0, stageLength);
            if (scale != 1)
            for (int i = 0; i < stageLength; i++)
                k[i] = k[i] * scale;
            foreach (var v in k)
            if (!float.IsFinite(v))
                _kernelFinite = false;
            _directConvolver = new DirectConvolver(renderSliceSize, k);
        }
        _temporary = new float[renderSliceSize];
        int totalDelay = stageOffset + reverbTotalLatency;
        int halfSize = fftSize / 2;
        if (!direct && totalDelay >= halfSize)
            totalDelay -= halfSize;
        int maxPreDelay = Math.Min(halfSize, totalDelay);
        int pre = totalDelay > 0 ? renderPhase % maxPreDelay : 0;
        if (renderSliceSize > 0)
            pre = (pre / renderSliceSize) * renderSliceSize;
        if (pre > totalDelay)
            pre = 0;
        _preDelayLength = pre;
        _postDelayLength = totalDelay - pre;
        int delayBufferSize = _preDelayLength < fftSize ? fftSize : _preDelayLength;
        delayBufferSize = delayBufferSize < renderSliceSize ? renderSliceSize : delayBufferSize;
        _preDelay = new float[delayBufferSize];
        _slice = Math.Max(1, renderSliceSize);
        _preSilent = new bool[delayBufferSize / _slice + 1];
        Array.Fill(_preSilent, true);
    }

    public void Process(float[] source, bool sourceSilent, int frames)
    {
        float[] preDelayedSource;
        int preDelayedSourceOffset;
        float[] temporary;
        bool inSilent;
        if (_preDelayLength > 0)
        {
            if (_preReadWriteIndex + frames > _preDelay.Length)
                return;
            preDelayedSource = _preDelay;
            preDelayedSourceOffset = _preReadWriteIndex;
            temporary = _temporary;
            inSilent = frames == _slice && _preSilent[_preReadWriteIndex / _slice];
        }
        else
        {
            preDelayedSource = source;
            preDelayedSourceOffset = 0;
            temporary = _preDelay;
            inSilent = sourceSilent;
        }
        if (_framesProcessed < _preDelayLength)
        {
            _acc.UpdateReadIndex(ref _accReadIndex, frames);
        }
        else
        {
            bool outputZero = _direct
                ? _directConvolver!.Process(preDelayedSource, preDelayedSourceOffset, temporary, frames, inSilent && _kernelFinite)
                : _fftConvolver!.Process(_kernel!, preDelayedSource, preDelayedSourceOffset, temporary, frames, inSilent && _kernelFinite);
            // adding an all-zero block changes nothing: just advance (what Accumulate does besides the adds)
            if (outputZero)
                _acc.UpdateReadIndex(ref _accReadIndex, frames);
            else
                _acc.Accumulate(temporary, frames, ref _accReadIndex, _postDelayLength);
        }
        if (_preDelayLength > 0)
        {
            Array.Copy(source, 0, _preDelay, _preReadWriteIndex, frames);
            if (frames == _slice)
                _preSilent[_preReadWriteIndex / _slice] = sourceSilent;
            _preReadWriteIndex += frames;
            if (_preReadWriteIndex >= _preDelayLength)
                _preReadWriteIndex = 0;
        }
        _framesProcessed += frames;
    }
}

internal sealed unsafe class FftConvolver
{
    private readonly FftFrame _frame;
    private int _rw;
    private readonly float[] _input, _output, _overlap;
    // Exact silence skip: a block of all-zero input transforms to all-zero output, so the FFT pair is
    // skipped and the overlap carried over as is (x + 0 == x).
    private bool _blockLive;              // a non-silent quantum went into the current input block
    private bool _outputZero = true;      // _output[0, half) (being read out now) is all zero
    private bool _overlapZero = true;     // _overlap is all zero

    public FftConvolver(int fftSize)
    {
        _frame = new FftFrame(fftSize);
        _input = new float[fftSize];
        _output = new float[fftSize];
        _overlap = new float[fftSize / 2];
    }

    /// <summary>Chrome's <c>FFTConvolver::Process</c>. <paramref name="sourceSilent"/>: the source frames are
    /// known zero. Returns true when everything written to <paramref name="dest"/> is zero.</summary>
    public bool Process(FftFrame kernel, float[] source, int sourceOffset, float[] dest, int frames, bool sourceSilent)
    {
        int half = _frame.Size / 2;
        int done = 0;
        bool allZero = true;
        while (done < frames)
        {
            int n = Math.Min(frames - done, half - _rw);
            Array.Copy(source, sourceOffset + done, _input, _rw, n);
            if (!sourceSilent)
                _blockLive = true;
            Array.Copy(_output, _rw, dest, done, n);
            allZero &= _outputZero;
            _rw += n;
            done += n;
            if (_rw == half)
            {
                if (_blockLive)
                {
                    _frame.DoFFT(_input);
                    _frame.Multiply(kernel);
                    _frame.DoInverseFFT(_output);
                    if (Accelerate.Use)
                    {
                        fixed (float* o = _output, v = _overlap)
                            Accelerate.Vadd(o, v, o, half);
                    }
                    else
                    for (int i = 0; i < half; i++)
                        _output[i] = _output[i] + _overlap[i];
                    Array.Copy(_output, half, _overlap, 0, half);
                    _outputZero = _overlapZero = false;
                }
                else
                {
                    // IFFT(0) + overlap == overlap; the next overlap is IFFT(0)'s upper half == 0
                    if (!(_outputZero && _overlapZero))
                        Array.Copy(_overlap, 0, _output, 0, half);
                    if (!_overlapZero)
                        Array.Clear(_overlap);
                    _outputZero = _overlapZero;
                    _overlapZero = true;
                }
                _blockLive = false;
                _rw = 0;
            }
        }
        return allZero;
    }
}

internal sealed unsafe class DirectConvolver
{
    private readonly float[] _kernel;
    private readonly float[] _buffer;

    public DirectConvolver(int inputBlockSize, float[] kernel)
    {
        _kernel = kernel;
        _buffer = new float[kernel.Length - 1 + inputBlockSize];
    }

    private bool _historyZero = true;

    public void Reset()
    {
        Array.Clear(_buffer);
        _historyZero = true;
    }

    /// <summary>Returns true when the block is known all zero (silent input and history: nothing computed).</summary>
    public bool Process(float[] source, int sourceOffset, float[] dest, int frames, bool sourceSilent)
        => Run(source, sourceOffset, dest, 0, frames, sourceSilent);

    /// <summary>source[0, frames) → dest[destOffset, destOffset + frames).</summary>
    public void ProcessTo(float[] source, float[] dest, int destOffset, int frames) => Run(source, 0, dest, destOffset, frames, false);

    private bool Run(float[] source, int sourceOffset, float[] dest, int destOffset, int frames, bool sourceSilent)
    {
        int k = _kernel.Length, history = k - 1;
        Array.Copy(source, sourceOffset, _buffer, history, frames);
        bool zero = sourceSilent && _historyZero;
        _historyZero = sourceSilent && (frames >= history || _historyZero);
        if (zero)
        {
            Array.Copy(_buffer, frames, _buffer, 0, history);
            return true;
        }
        if (Accelerate.Use)
        {
            fixed (float* b = _buffer, kk = _kernel, d = dest)
                Accelerate.Conv(b, kk + (k - 1), d + destOffset, frames, k);
            Array.Copy(_buffer, frames, _buffer, 0, history);
            return false;
        }
        // vDSP_conv(buffer, 1, &kernel[k-1], -1, dest, 1, frames, k): sum over p of buffer[n+p]·kernel[k-1-p]
        for (int n = 0; n < frames; n++)
        {
            float sum = 0;
            for (int p = 0; p < k; p++)
                sum += _buffer[n + p] * _kernel[k - 1 - p];
            dest[destOffset + n] = sum;
        }
        Array.Copy(_buffer, frames, _buffer, 0, history);
        return false;
    }
}
