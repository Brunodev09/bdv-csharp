namespace BdvEngine;

/// <summary>
/// WebAudio's <c>DynamicsCompressorNode</c> on the engine's final mix — a port of Chrome's
/// <c>DynamicsCompressorKernel</c>: the same static curve (linear to the threshold, an exponential
/// knee matched to the 1/ratio slope, constant ratio above), the same automatic makeup gain
/// (<c>(1 / curve(1))^0.6</c>), 6 ms look-ahead, adaptive release, attack and metering — so a mix that
/// went through a compressor in the TS prototype sounds (and measures) the same here.
///
/// <code>
/// AudioManager.Compressor = new AudioCompressor();                       // WebAudio defaults
/// AudioManager.Compressor = new AudioCompressor { Threshold = -5, Knee = 4, Ratio = 14,
///                                                 Attack = 0.002f, Release = 0.2f };   // a limiter
/// float grDb = AudioManager.Compressor.Reduction;                         // node.reduction
/// </code>
///
/// <para>It runs on the master bus: live output needs <see cref="AudioManager.MasterBus"/> (set it
/// before audio starts, or assign the compressor before loading clips — see AGENTS.md); on the
/// loopback test device <see cref="AudioManager.RenderMix"/> applies it directly. Usable offline too:
/// <see cref="Process(Span{float}, int, int)"/> on any interleaved buffer.</para>
///
/// <para>Parameters can change while it runs (the audio thread reads them every 32 frames).</para>
/// </summary>
public sealed class AudioCompressor
{
    /// <summary>dB (WebAudio default −24, range −100..0).</summary>
    public float Threshold = -24f;
    /// <summary>dB (default 30, range 0..40).</summary>
    public float Knee = 30f;
    /// <summary>default 12, range 1..20.</summary>
    public float Ratio = 12f;
    /// <summary>Seconds (default 0.003).</summary>
    public float Attack = 0.003f;
    /// <summary>Seconds (default 0.25).</summary>
    public float Release = 0.25f;
    /// <summary>false bypasses (the look-ahead delay is bypassed too).</summary>
    public bool Enabled = true;

    // Chrome's fixed internals.
    private const float PreDelayTime = 0.006f, PostGainDb = 0f, EffectBlend = 1f;
    private const float ReleaseZone1 = 0.09f, ReleaseZone2 = 0.16f, ReleaseZone3 = 0.42f, ReleaseZone4 = 0.98f;
    private const float MeteringReleaseTimeConstant = 0.325f;
    private const int MaxPreDelayFrames = 1024, MaxPreDelayFramesMask = MaxPreDelayFrames - 1, DefaultPreDelayFrames = 256;
    private const int DivisionFrames = 32;
    private const float PiOverTwo = MathF.PI / 2f;
    private const float FloatMin = 1.17549435e-38f;   // std::numeric_limits<float>::min()

    // Static curve used by the audio thread (rebuilt when a parameter changes).
    private Curve _curve;
    private float _curveThreshold = float.NaN, _curveKnee = float.NaN, _curveRatio = float.NaN;

    // Kernel state.
    private readonly float[][] _preDelay = { new float[MaxPreDelayFrames], new float[MaxPreDelayFrames] };
    private int _preDelayRead, _preDelayWrite = DefaultPreDelayFrames, _lastPreDelayFrames = DefaultPreDelayFrames;
    private float _detectorAverage, _compressorGain = 1f, _meteringGain = 1f, _maxAttackCompressionDiffDb = -1f;
    private int _divisionPos;             // frames into the current 32-frame division
    private float _sampleRate;
    // Per-division values.
    private float _envelopeRate = 1f, _scaledDesiredGain = 1f, _masterLinearGain = 1f, _meteringReleaseK;
    private float _satReleaseFrames = 1f;

    /// <summary>Current gain reduction in dB (≤ 0) — WebAudio <c>DynamicsCompressorNode.reduction</c>.</summary>
    public float Reduction => _meteringGain;

    /// <summary>Chrome's automatic makeup gain for the current settings, dB (+3.66 dB for the defaults).</summary>
    public float MakeupGainDb => Lin2Db(Curve.Build(Threshold, Knee, Ratio).Makeup);

    /// <summary>Steady-state output level (dB) for a constant input at <paramref name="inputDb"/>:
    /// the static curve plus the makeup gain — what a held tone settles to.</summary>
    public float CurveDb(float inputDb)
    {
        var c = Curve.Build(Threshold, Knee, Ratio);
        return Lin2Db(c.Saturate(Db2Lin(inputDb))) + Lin2Db(c.Makeup);
    }

    /// <summary>Clear the envelope and look-ahead (Chrome's <c>Reset</c>).</summary>
    public void Reset()
    {
        _detectorAverage = 0f;
        _compressorGain = 1f;
        _meteringGain = 1f;
        Array.Clear(_preDelay[0]);
        Array.Clear(_preDelay[1]);
        _preDelayRead = 0;
        _preDelayWrite = DefaultPreDelayFrames;
        _lastPreDelayFrames = DefaultPreDelayFrames;
        _maxAttackCompressionDiffDb = -1f;
        _divisionPos = 0;
    }

    /// <summary>Compress an interleaved buffer in place (1 or 2 channels; the detector takes the
    /// louder channel, as Chrome's does). State carries across calls, so a stream can be fed in
    /// chunks of any size and comes out identical to one long call.</summary>
    public void Process(Span<float> interleaved, int channels, int sampleRate)
    {
        if (channels < 1 || channels > 2)
            throw new ArgumentException("AudioCompressor: mono or stereo");
        unsafe
        {
            fixed (float* p = interleaved)
                Process(p, interleaved.Length / channels, channels, sampleRate);
        }
    }

    internal unsafe void Process(float* buf, int frames, int channels, int sampleRate)
    {
        if (!Enabled)
            return;
        if (_sampleRate != sampleRate)
        {
            _sampleRate = sampleRate;
            _meteringReleaseK = (float)(1 - Math.Exp(-1.0 / (MeteringReleaseTimeConstant * sampleRate)));
            Reset();
        }
        int i = 0;
        while (i < frames)
        {
            if (_divisionPos == 0)
                BeginDivision();
            int n = Math.Min(DivisionFrames - _divisionPos, frames - i);
            ProcessFrames(buf + i * channels, n, channels);
            _divisionPos = (_divisionPos + n) % DivisionFrames;
            i += n;
        }
    }

    // ── Chrome DynamicsCompressorKernel ─────────────────────────────────────

    private static float Db2Lin(float db) => MathF.Pow(10f, 0.05f * db);
    private static float Lin2Db(float lin) => 20f * MathF.Log10(lin);   // -inf at 0, as Chrome's LinearToDecibels

    /// <summary>Chrome's static compression curve (KneeCurve / Saturate / KAtSlope).</summary>
    private readonly struct Curve
    {
        private readonly float _linearThreshold, _slope, _kneeThresholdDb, _kneeThreshold, _ykneeThresholdDb;
        public readonly float K, Makeup;

        private Curve(float dbThreshold, float dbKnee, float ratio)
        {
            _linearThreshold = Db2Lin(dbThreshold);
            _slope = 1 / ratio;
            _kneeThresholdDb = dbThreshold + dbKnee;
            _kneeThreshold = Db2Lin(_kneeThresholdDb);
            _ykneeThresholdDb = 0;
            K = 0;
            Makeup = 1;
            // KAtSlope: geometric bisection for the knee constant giving slope 1/ratio at the knee end.
            float x = Db2Lin(dbThreshold + dbKnee);
            float minK = 0.1f, maxK = 10000f, k = 5f;
            for (int i = 0; i < 15; i++)
            {
                float slope = SlopeAt(x, k);
                if (slope < 1 / ratio)
                    maxK = k;
                else
                    minK = k;
                k = MathF.Sqrt(minK * maxK);
            }
            K = k;
            _ykneeThresholdDb = Lin2Db(KneeCurve(_kneeThreshold, k));
            Makeup = MathF.Pow(1 / Saturate(1), 0.6f);
        }

        public static Curve Build(float threshold, float knee, float ratio)
            => new(Math.Clamp(threshold, -100f, 0f), Math.Clamp(knee, 0f, 40f), Math.Clamp(ratio, 1f, 20f));

        private float KneeCurve(float x, float k)
        {
            if (x < _linearThreshold)
                return x;
            return _linearThreshold + (1 - MathF.Exp(-k * (x - _linearThreshold))) / k;
        }

        public float Saturate(float x)
        {
            if (x < _kneeThreshold)
                return KneeCurve(x, K);
            float xDb = Lin2Db(x);
            float yDb = _ykneeThresholdDb + _slope * (xDb - _kneeThresholdDb);
            return Db2Lin(yDb);
        }

        private float SlopeAt(float x, float k)
        {
            if (x < _linearThreshold)
                return 1;
            float x2 = x * 1.001f;
            float xDb = Lin2Db(x), x2Db = Lin2Db(x2);
            float yDb = Lin2Db(KneeCurve(x, k)), y2Db = Lin2Db(KneeCurve(x2, k));
            return (y2Db - yDb) / (x2Db - xDb);
        }
    }

    private void SetPreDelay(float seconds)
    {
        int frames = (int)(seconds * _sampleRate);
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

    // Release-curve polynomial coefficients for the current release time.
    private float _kA, _kB, _kC, _kD, _kE;

    /// <summary>The per-division part of Chrome's Process loop (desired gain, envelope rate).</summary>
    private void BeginDivision()
    {
        float sampleRate = _sampleRate;
        float threshold = Threshold, knee = Knee, ratio = Ratio;
        if (threshold != _curveThreshold || knee != _curveKnee || ratio != _curveRatio)
        {
            _curve = Curve.Build(threshold, knee, ratio);
            _curveThreshold = threshold;
            _curveKnee = knee;
            _curveRatio = ratio;
        }
        float attackTime = Math.Clamp(Attack, 0f, 1f), releaseTime = Math.Clamp(Release, 0f, 1f);
        _masterLinearGain = Db2Lin(PostGainDb) * _curve.Makeup;

        attackTime = MathF.Max(0.001f, attackTime);
        float attackFrames = attackTime * sampleRate;
        float releaseFrames = sampleRate * releaseTime;
        const float satReleaseTime = 0.0025f;
        _satReleaseFrames = satReleaseTime * sampleRate;

        float y1 = releaseFrames * ReleaseZone1, y2 = releaseFrames * ReleaseZone2;
        float y3 = releaseFrames * ReleaseZone3, y4 = releaseFrames * ReleaseZone4;
        _kA = 0.9999999999999998f * y1 + 1.8432219684323923e-16f * y2 - 1.9373394351676423e-16f * y3 + 8.824516011816245e-18f * y4;
        _kB = -1.5788320352845888f * y1 + 2.3305837032074286f * y2 - 0.9141194204840429f * y3 + 0.1623677525612032f * y4;
        _kC = 0.5334142869106424f * y1 - 1.272736789213631f * y2 + 0.9258856042207512f * y3 - 0.18656310191776226f * y4;
        _kD = 0.08783463138207234f * y1 - 0.1694162967925622f * y2 + 0.08588057951595272f * y3 - 0.00429891410546283f * y4;
        _kE = -0.042416883008123074f * y1 + 0.1115693827987602f * y2 - 0.09764676325265872f * y3 + 0.028494263462021576f * y4;

        SetPreDelay(PreDelayTime);

        if (float.IsNaN(_detectorAverage) || float.IsInfinity(_detectorAverage))
            _detectorAverage = 1;
        float desiredGain = _detectorAverage;
        float scaledDesiredGain = MathF.Asin(desiredGain) / PiOverTwo;
        _scaledDesiredGain = scaledDesiredGain;

        bool isReleasing = scaledDesiredGain > _compressorGain;
        float compressionDiffDb = Lin2Db(_compressorGain / scaledDesiredGain);
        if (isReleasing)
        {
            _maxAttackCompressionDiffDb = -1;
            if (float.IsNaN(compressionDiffDb) || float.IsInfinity(compressionDiffDb))
                compressionDiffDb = -1;
            float x = Math.Clamp(compressionDiffDb, -12f, 0f);
            x = 0.25f * (x + 12);
            float x2 = x * x, x3 = x2 * x, x4 = x2 * x2;
            float release = _kA + _kB * x + _kC * x2 + _kD * x3 + _kE * x4;
            const float spacingDb = 5;
            float dbPerFrame = spacingDb / release;
            _envelopeRate = Db2Lin(dbPerFrame);
        }
        else
        {
            if (float.IsNaN(compressionDiffDb) || float.IsInfinity(compressionDiffDb))
                compressionDiffDb = 1;
            if (_maxAttackCompressionDiffDb == -1 || _maxAttackCompressionDiffDb < compressionDiffDb)
                _maxAttackCompressionDiffDb = compressionDiffDb;
            float effAttenDiffDb = MathF.Max(0.5f, _maxAttackCompressionDiffDb);
            float x = 0.25f / effAttenDiffDb;
            _envelopeRate = 1 - MathF.Pow(x, 1 / attackFrames);
        }
    }

    private unsafe void ProcessFrames(float* buf, int frames, int channels)
    {
        var curve = _curve;
        int read = _preDelayRead, write = _preDelayWrite;
        float detectorAverage = _detectorAverage, compressorGain = _compressorGain;
        float envelopeRate = _envelopeRate, scaledDesiredGain = _scaledDesiredGain;
        float dryMix = 1 - EffectBlend, wetMix = EffectBlend;
        var d0 = _preDelay[0];
        var d1 = _preDelay[1];
        for (int f = 0; f < frames; f++)
        {
            float* frame = buf + f * channels;
            float compressorInput = 0;
            float s0 = frame[0];
            d0[write] = s0;
            compressorInput = MathF.Max(compressorInput, MathF.Abs(s0));
            if (channels == 2)
            {
                float s1 = frame[1];
                d1[write] = s1;
                compressorInput = MathF.Max(compressorInput, MathF.Abs(s1));
            }

            float absInput = compressorInput;
            float shapedInput = curve.Saturate(absInput);
            float attenuation = absInput <= 0.0001f ? 1 : shapedInput / absInput;
            float attenuationDb = -Lin2Db(attenuation);
            attenuationDb = MathF.Max(2.0f, attenuationDb);
            float dbPerFrame = attenuationDb / _satReleaseFrames;
            float satReleaseRate = Db2Lin(dbPerFrame) - 1;
            bool isRelease = attenuation > detectorAverage;
            float rate = isRelease ? satReleaseRate : 1;
            detectorAverage += (attenuation - detectorAverage) * rate;
            detectorAverage = MathF.Min(1.0f, detectorAverage);
            if (float.IsNaN(detectorAverage) || float.IsInfinity(detectorAverage))
                detectorAverage = 1;

            if (envelopeRate < 1)
                compressorGain += (scaledDesiredGain - compressorGain) * envelopeRate;
            else
            {
                compressorGain *= envelopeRate;
                compressorGain = MathF.Min(1.0f, compressorGain);
            }

            float postWarpCompressorGain = MathF.Sin(PiOverTwo * compressorGain);
            float totalGain = dryMix + wetMix * _masterLinearGain * postWarpCompressorGain;

            float dbRealGain = 20 * MathF.Log10(postWarpCompressorGain);
            if (dbRealGain < _meteringGain)
                _meteringGain = dbRealGain;
            else
                _meteringGain += (dbRealGain - _meteringGain) * _meteringReleaseK;

            frame[0] = d0[read] * totalGain;
            if (channels == 2)
                frame[1] = d1[read] * totalGain;

            read = (read + 1) & MaxPreDelayFramesMask;
            write = (write + 1) & MaxPreDelayFramesMask;
        }
        _preDelayRead = read;
        _preDelayWrite = write;
        _detectorAverage = MathF.Abs(detectorAverage) < FloatMin ? 0f : detectorAverage;
        _compressorGain = MathF.Abs(compressorGain) < FloatMin ? 0f : compressorGain;
    }
}
