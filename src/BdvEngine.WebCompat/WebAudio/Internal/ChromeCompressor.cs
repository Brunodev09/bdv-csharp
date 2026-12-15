namespace BdvEngine.WebAudio.Internal;

/// <summary>Chrome's <c>DynamicsCompressor</c> (platform/audio/dynamics_compressor.cc), two channels.</summary>
internal sealed class ChromeCompressor
{
    private const float MeteringReleaseTimeConstant = 0.325f;
    private const float UninitializedValue = -1;
    private const float PreDelay = 0.006f;
    private const float SatReleaseTime = 0.0025f;
    private const int MaxPreDelayFrames = 1024, MaxPreDelayFramesMask = MaxPreDelayFrames - 1, DefaultPreDelayFrames = 256;
    private const float PiOverTwoFloat = (float)(Math.PI / 2);
    internal static readonly double TailTimeSeconds = 5 * (double)MeteringReleaseTimeConstant;

    // constexpr float kABase … evaluated in float like clang does.
    private static readonly float ABase, BBase, CBase, DBase, EBase;

    static ChromeCompressor()
    {
        float z1 = 0.09f, z2 = 0.16f, z3 = 0.42f, z4 = 0.98f;
        ABase = 0.9999999999999998f * z1 + 1.8432219684323923e-16f * z2 - 1.9373394351676423e-16f * z3 + 8.824516011816245e-18f * z4;
        BBase = -1.5788320352845888f * z1 + 2.3305837032074286f * z2 - 0.9141194204840429f * z3 + 0.1623677525612032f * z4;
        CBase = 0.5334142869106424f * z1 - 1.272736789213631f * z2 + 0.9258856042207512f * z3 - 0.18656310191776226f * z4;
        DBase = 0.08783463138207234f * z1 - 0.1694162967925622f * z2 + 0.08588057951595272f * z3 - 0.00429891410546283f * z4;
        EBase = -0.042416883008123074f * z1 + 0.1115693827987602f * z2 - 0.09764676325265872f * z3 + 0.028494263462021576f * z4;
    }

    private readonly float _sampleRate;
    private float _detectorAverage, _compressorGain, _meteringGain;
    private readonly float _meteringReleaseK;
    private readonly float[][] _preDelay = { new float[MaxPreDelayFrames], new float[MaxPreDelayFrames] };
    private int _lastPreDelayFrames = DefaultPreDelayFrames;
    private int _preDelayRead, _preDelayWrite = DefaultPreDelayFrames;
    private float _dbMaxAttackCompressionDiff;
    private float _ratio = UninitializedValue, _slope = UninitializedValue, _linearThreshold = UninitializedValue,
        _dbThreshold = UninitializedValue, _dbKnee = UninitializedValue, _kneeThreshold = UninitializedValue,
        _dbKneeThreshold = UninitializedValue, _dbYKneeThreshold = UninitializedValue, _knee = UninitializedValue;
    public float Reduction;

    public ChromeCompressor(float sampleRate)
    {
        _sampleRate = sampleRate;
        Reset();
        _meteringReleaseK = (float)(1 - Fdlibm.exp(-1 / (sampleRate * (double)MeteringReleaseTimeConstant)));
    }

    public int LatencyFrames => _lastPreDelayFrames;

    public void Reset()
    {
        _detectorAverage = 0;
        _compressorGain = 1;
        _meteringGain = 1;
        Array.Clear(_preDelay[0]);
        Array.Clear(_preDelay[1]);
        _preDelayRead = 0;
        _preDelayWrite = DefaultPreDelayFrames;
        _dbMaxAttackCompressionDiff = -1;
    }

    private static float DecibelsToLinear(float db) => LibM.powf(10, 0.05f * db);
    private static float LinearToDecibels(float lin) => 20 * LibM.log10f(lin);
    private static float EnsureFinite(float x, float d) => float.IsFinite(x) ? x : d;

    private float KneeCurve(float x, float k)
    {
        if (x < _linearThreshold)
            return x;
        return _linearThreshold + (1 - (float)Math.Exp((double)(-k * (x - _linearThreshold)))) / k;
    }

    private float Saturate(float x, float k)
    {
        if (x < _kneeThreshold)
            return KneeCurve(x, k);
        float dbX = LinearToDecibels(x);
        float dbY = _dbYKneeThreshold + _slope * (dbX - _dbKneeThreshold);
        return DecibelsToLinear(dbY);
    }

    private float KAtSlope(float desiredSlope)
    {
        float dbX = _dbThreshold + _dbKnee;
        float x = DecibelsToLinear(dbX);
        float x2 = 1, dbX2 = 0;
        if (!(x < _linearThreshold))
        {
            x2 = (float)(x * 1.001);
            dbX2 = LinearToDecibels(x2);
        }
        float minK = 0.1f, maxK = 10000, k = 5, slope = 1;
        for (int i = 0; i < 15; ++i)
        {
            if (!(x < _linearThreshold))
            {
                float dbY = LinearToDecibels(KneeCurve(x, k));
                float dbY2 = LinearToDecibels(KneeCurve(x2, k));
                slope = (dbY2 - dbY) / (dbX2 - dbX);
            }
            if (slope < desiredSlope)
                maxK = k;
            else
                minK = k;
            k = MathF.Sqrt(minK * maxK);
        }
        return k;
    }

    private float UpdateStaticCurveParameters(float dbThreshold, float dbKnee, float ratio)
    {
        if (dbThreshold != _dbThreshold || dbKnee != _dbKnee || ratio != _ratio)
        {
            _dbThreshold = dbThreshold;
            _linearThreshold = DecibelsToLinear(dbThreshold);
            _dbKnee = dbKnee;
            _ratio = ratio;
            _slope = 1 / _ratio;
            float k = KAtSlope(1 / _ratio);
            _dbKneeThreshold = dbThreshold + dbKnee;
            _kneeThreshold = DecibelsToLinear(_dbKneeThreshold);
            _dbYKneeThreshold = LinearToDecibels(KneeCurve(_kneeThreshold, k));
            _knee = k;
        }
        return _knee;
    }

    private void SetPreDelayTime(float preDelayTime)
    {
        int frames = (int)(uint)(preDelayTime * _sampleRate);
        if (frames > MaxPreDelayFrames - 1)
            frames = MaxPreDelayFrames - 1;
        if (_lastPreDelayFrames != frames)
        {
            _lastPreDelayFrames = frames;
            Array.Clear(_preDelay[0]);
            Array.Clear(_preDelay[1]);
            _preDelayRead = 0;
            _preDelayWrite = frames;
        }
    }

    public void Process(AudioBus source, AudioBus dest, int framesToProcess, float dbThreshold, float dbKnee, float ratio, float attackTime, float releaseTime)
    {
        int numberOfChannels = dest.NumberOfChannels;          // 2
        int numberOfSourceChannels = source.NumberOfChannels;
        float sampleRate = _sampleRate;
        float k = UpdateStaticCurveParameters(dbThreshold, dbKnee, ratio);
        float linearPostGain = Fdlibm.powf(1 / Saturate(1, k), 0.6f);
        float attackFrames = MathF.Max(0.001f, attackTime) * sampleRate;
        float releaseFrames = sampleRate * releaseTime;
        float satReleaseFrames = SatReleaseTime * sampleRate;
        float a = releaseFrames * ABase, b = releaseFrames * BBase, c = releaseFrames * CBase, d = releaseFrames * DBase, e = releaseFrames * EBase;
        SetPreDelayTime(PreDelay);

        var src0 = source.Channel(0).Data;
        var src1 = numberOfSourceChannels > 1 ? source.Channel(1).Data : src0;
        var dst0 = dest.Channel(0).Mutable;
        var dst1 = numberOfChannels > 1 ? dest.Channel(1).Mutable : null;
        var pd0 = _preDelay[0];
        var pd1 = _preDelay[1];

        int frameIndex = 0;
        while (frameIndex < framesToProcess)
        {
            _detectorAverage = EnsureFinite(_detectorAverage, 1);
            float desiredGain = _detectorAverage;
            float scaledDesiredGain = Fdlibm.asinf(desiredGain) / PiOverTwoFloat;
            float envelopeRate;
            bool isReleasing = scaledDesiredGain > _compressorGain;
            float dbCompressionDiff;
            if (scaledDesiredGain == 0)
                dbCompressionDiff = isReleasing ? -1 : 1;
            else
                dbCompressionDiff = LinearToDecibels(_compressorGain / scaledDesiredGain);
            if (isReleasing)
            {
                _dbMaxAttackCompressionDiff = -1;
                dbCompressionDiff = EnsureFinite(dbCompressionDiff, -1);
                float x = dbCompressionDiff;
                x = Math.Clamp(x, -12.0f, 0.0f);
                x = 0.25f * (x + 12);
                float x2 = x * x, x3 = x2 * x, x4 = x2 * x2;
                float calcReleaseFrames = a + b * x + c * x2 + d * x3 + e * x4;
                const float dbSpacing = 5;
                float dbPerFrame = dbSpacing / calcReleaseFrames;
                envelopeRate = DecibelsToLinear(dbPerFrame);
            }
            else
            {
                dbCompressionDiff = EnsureFinite(dbCompressionDiff, 1);
                if (_dbMaxAttackCompressionDiff == -1 || _dbMaxAttackCompressionDiff < dbCompressionDiff)
                    _dbMaxAttackCompressionDiff = dbCompressionDiff;
                float dbEffAttenDiff = MathF.Max(0.5f, _dbMaxAttackCompressionDiff);
                float x = 0.25f / dbEffAttenDiff;
                envelopeRate = 1 - Fdlibm.powf(x, 1 / attackFrames);
            }

            int read = _preDelayRead, write = _preDelayWrite;
            float detectorAverage = _detectorAverage, compressorGain = _compressorGain;
            int loopFrames = Math.Min(32, framesToProcess - frameIndex);
            for (int f = 0; f < loopFrames; ++f)
            {
                float compressorInput = 0;
                float s0 = src0[frameIndex];
                pd0[write] = s0;
                float abs0 = s0 > 0 ? s0 : -s0;
                if (compressorInput < abs0)
                    compressorInput = abs0;
                if (numberOfChannels > 1)
                {
                    float s1 = src1[frameIndex];
                    pd1[write] = s1;
                    float abs1 = s1 > 0 ? s1 : -s1;
                    if (compressorInput < abs1)
                        compressorInput = abs1;
                }
                float scaledInput = compressorInput;
                float absInput = scaledInput > 0 ? scaledInput : -scaledInput;
                float shapedInput = Saturate(absInput, k);
                float attenuation = absInput <= 0.0001f ? 1 : shapedInput / absInput;
                float dbAttenuation = MathF.Max(2.0f, -LinearToDecibels(attenuation));
                float dbPerFrame = dbAttenuation / satReleaseFrames;
                float satReleaseRate = DecibelsToLinear(dbPerFrame) - 1;
                bool isRelease = attenuation > detectorAverage;
                float rate = isRelease ? satReleaseRate : 1;
                detectorAverage += (attenuation - detectorAverage) * rate;
                detectorAverage = MathF.Min(1.0f, detectorAverage);
                detectorAverage = EnsureFinite(detectorAverage, 1);
                if (envelopeRate < 1)
                    compressorGain += (scaledDesiredGain - compressorGain) * envelopeRate;
                else
                {
                    compressorGain *= envelopeRate;
                    compressorGain = MathF.Min(1.0f, compressorGain);
                }
                float postWarp = (float)Math.Sin((double)(PiOverTwoFloat * compressorGain));
                float totalGain = linearPostGain * postWarp;
                float dbRealGain = LinearToDecibels(postWarp);
                if (dbRealGain < _meteringGain)
                    _meteringGain = dbRealGain;
                else
                    _meteringGain += (dbRealGain - _meteringGain) * _meteringReleaseK;
                dst0[frameIndex] = pd0[read] * totalGain;
                if (dst1 != null)
                    dst1[frameIndex] = pd1[read] * totalGain;
                frameIndex++;
                read = (read + 1) & MaxPreDelayFramesMask;
                write = (write + 1) & MaxPreDelayFramesMask;
            }
            _preDelayRead = read;
            _preDelayWrite = write;
            _detectorAverage = MathF.Abs(detectorAverage) < FloatLimits.Min ? 0 : detectorAverage;
            _compressorGain = MathF.Abs(compressorGain) < FloatLimits.Min ? 0 : compressorGain;
        }
        Reduction = _meteringGain;
    }
}
