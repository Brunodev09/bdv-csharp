using System.Numerics;

namespace BdvEngine;

/// <summary>
/// An acoustic zone for <see cref="SpatialAudio"/>: a box (or the whole world for the default zone) with its own
/// reverb. A voice sends to the zones its source stands in, the listener hears the zones it stands in, both blended
/// over <see cref="BlendDistance"/> at the edges — so walking from the street into the church crossfades from the
/// street's short slap to the nave's long tail, and a bell inside the church rings in the church's reverb even when you
/// hear it from outside (through the walls: the occlusion hook scales the send too).
///
/// <para>The reverb is an 8-line feedback delay network (Householder mixing, per-line high-frequency damping from
/// <see cref="HighFrequencyDecay"/>, 4-stage input diffusion, pre-delay, an early-reflection tap pattern scaled by
/// <see cref="Size"/>), decorrelated stereo out — the structure modern engines use for zone reverbs, a few dozen
/// operations per sample instead of a long convolution. <see cref="DecayTime"/> is the measured RT60.</para>
/// </summary>
public sealed class ReverbZone
{
    public string Name = "zone";
    /// <summary>Box centre and half extents (world units); ignored for <see cref="Infinite"/> zones.</summary>
    public Vector3 Center, HalfExtents = new(5, 5, 5);
    /// <summary>The weight falls from 1 at the box surface to 0 this far outside it.</summary>
    public float BlendDistance = 2f;
    /// <summary>A zone that covers everything (the outdoor / default zone).</summary>
    public bool Infinite;
    /// <summary>When zones overlap, the higher priority wins the overlap.</summary>
    public int Priority;

    /// <summary>RT60 at low and mid frequencies, seconds.</summary>
    public float DecayTime = 1.5f;
    /// <summary>RT60 at 8 kHz as a fraction of <see cref="DecayTime"/> (stone ~0.5, wood ~0.35, open air ~0.3).</summary>
    public float HighFrequencyDecay = 0.5f;
    /// <summary>Seconds before the reverb starts.</summary>
    public float PreDelay = 0.015f;
    /// <summary>Room size factor (scales the delay lines and early reflections; 1 ≈ a 10 m room).</summary>
    public float Size = 1f;
    /// <summary>Input diffusion 0..1 (0 = grainy echoes, 1 = smooth wash).</summary>
    public float Diffusion = 0.7f;
    /// <summary>Level of the reverb return.</summary>
    public float Wet = 0.35f;
    /// <summary>Level of the early reflections relative to the tail.</summary>
    public float EarlyReflections = 0.4f;

    public static ReverbZone Outdoor() => new() { Name = "outdoor", Infinite = true, DecayTime = 0.9f, HighFrequencyDecay = 0.4f, PreDelay = 0.012f, Size = 1.6f, Diffusion = 0.5f, Wet = 0.25f, EarlyReflections = 0.25f };
    public static ReverbZone Room(Vector3 center, Vector3 halfExtents) => new() { Name = "room", Center = center, HalfExtents = halfExtents, DecayTime = 0.5f, HighFrequencyDecay = 0.5f, PreDelay = 0.003f, Size = 0.5f, Wet = 0.3f, EarlyReflections = 0.6f };
    public static ReverbZone Hall(Vector3 center, Vector3 halfExtents) => new() { Name = "hall", Center = center, HalfExtents = halfExtents, DecayTime = 3.6f, HighFrequencyDecay = 0.45f, PreDelay = 0.03f, Size = 2.2f, Wet = 0.5f, EarlyReflections = 0.4f };
    public static ReverbZone Church(Vector3 center, Vector3 halfExtents) => new() { Name = "church", Center = center, HalfExtents = halfExtents, DecayTime = 4.3f, HighFrequencyDecay = 0.49f, PreDelay = 0.022f, Size = 2.6f, Diffusion = 0.8f, Wet = 0.6f, EarlyReflections = 0.5f };
    public static ReverbZone Cave(Vector3 center, Vector3 halfExtents) => new() { Name = "cave", Center = center, HalfExtents = halfExtents, DecayTime = 3.2f, HighFrequencyDecay = 0.28f, PreDelay = 0.03f, Size = 1.8f, Diffusion = 0.6f, Wet = 0.6f, EarlyReflections = 0.6f };
    public static ReverbZone Forest() => new() { Name = "forest", Infinite = true, DecayTime = 1.5f, HighFrequencyDecay = 0.4f, PreDelay = 0.008f, Size = 1.3f, Diffusion = 0.85f, Wet = 0.3f, EarlyReflections = 0.35f };

    /// <summary>1 inside the box, falling linearly to 0 at <see cref="BlendDistance"/> outside it.</summary>
    public float Weight(Vector3 p)
    {
        if (Infinite)
            return 1f;
        var d = Vector3.Abs(p - Center) - HalfExtents;
        float outside = Vector3.Max(d, Vector3.Zero).Length();
        if (outside <= 0)
            return 1f;
        return BlendDistance <= 0 ? 0f : Math.Max(0f, 1f - outside / BlendDistance);
    }

    /// <summary>How much the listener hears this zone at the last mixed block (0..1).</summary>
    public float Audible => ListenerWeight;

    /// <summary>[malleus-sound] An aux reverb (a send bus, not a place): voices reach it only through
    /// <see cref="SpatialSettings.SendTo"/>, and the listener hears it at <see cref="ReturnLevel"/> wherever they are.</summary>
    public bool Explicit;
    /// <summary>[malleus-sound] Return level of an <see cref="Explicit"/> zone (ramped per block; ease it on the game side).</summary>
    public float ReturnLevel = 1f;
    /// <summary>[malleus-sound] The submix the zone's return is mixed into (0 = master).</summary>
    public int Submix;
    /// <summary>[malleus-sound] Also hear what is sent to another (explicit) zone: one aux send feeding two reverbs (an A/B
    /// crossfade between impulses). A muted explicit zone (return 0 and fading to 0) is not processed at all; give it a new
    /// impulse before raising it again.</summary>
    public ReverbZone? InputFrom;
    /// <summary>[malleus-sound] Use a stereo impulse response instead of the FDN (<see cref="ImpulseResponse"/>: partitioned
    /// convolution, 128-frame head on the mixer thread, 1024- and 8192-frame stages for the tail, the longest on the thread
    /// pool). Mono or stereo sends (L → IR left, R → IR right). Safe while playing: the engine state is allocated here and
    /// swapped in at the next block (the old tail is dropped — Web Audio's ConvolverNode buffer change). Null: back to the FDN.</summary>
    public void SetImpulse(ImpulseResponse? ir)
    {
        if (ir == null)
        {
            Conv = null;
            return;
        }
        var c = Conv ?? new ConvolutionEngine();
        c.SetPending(ir);
        Conv = c;
        SilentBlocks = int.MaxValue / 2;   // [malleus-sound] a fresh filter rings with nothing: paused until a send comes
    }
    /// <summary>[malleus-sound] Prepare and set an impulse (left, right) in one call.</summary>
    public void SetImpulse(float[] left, float[]? right = null) => SetImpulse(ImpulseResponse.Prepare(left, right));

    // ── mixer state (mixer thread) ──────────────────────────────────────────────────────────
    internal Fdn? Engine;
    internal volatile ConvolutionEngine? Conv;   // [malleus-sound]
    internal float ListenerWeight, ReturnGain;
    internal bool ReturnInit;   // [malleus-sound]
    internal float[] Input = Array.Empty<float>();
    internal float[] InputR = Array.Empty<float>();   // [malleus-sound] right send channel (convolution zones)
    internal bool InputUsed;
    internal int SilentBlocks;
}

/// <summary>The feedback delay network behind a <see cref="ReverbZone"/>.</summary>
internal sealed class Fdn
{
    private const int N = 8;
    private static readonly int[] BaseLengths = { 1031, 1327, 1523, 1801, 2063, 2357, 2621, 2953 };   // samples at 48 kHz, size 1
    private static readonly int[] DiffuserLengths = { 142, 107, 379, 277 };
    private static readonly float[] EarlyTimes = { 0.0043f, 0.0071f, 0.0119f, 0.0167f, 0.0213f, 0.0281f, 0.0347f, 0.0419f };
    private static readonly float[] EarlyGains = { 0.84f, -0.71f, 0.62f, -0.55f, 0.47f, -0.40f, 0.33f, -0.27f };
    private readonly float[][] _lines = new float[N][];
    private readonly int[] _len = new int[N];
    private readonly int[] _pos = new int[N];
    private readonly float[] _g = new float[N], _a = new float[N], _lp = new float[N];
    private readonly float[][] _diff = new float[4][];
    private readonly int[] _diffPos = new int[4];
    private readonly float[] _pre;
    private int _preW, _preLen;
    private readonly float[] _early;
    private int _earlyW;
    private readonly int[] _earlyTap = new int[8];
    private float _diffusion, _wet, _earlyLevel;
    private readonly int _rate;
    private ReverbZone? _cfg;
    private float _cfgDecay, _cfgHf, _cfgSize, _cfgPre, _cfgDiff;

    public Fdn(int rate, float maxSize = 3f)
    {
        _rate = rate;
        double k = rate / 48000.0 * maxSize;
        for (int i = 0; i < N; i++)
            _lines[i] = new float[(int)(BaseLengths[i] * k) + 4];
        for (int i = 0; i < 4; i++)
            _diff[i] = new float[(int)(DiffuserLengths[i] * rate / 48000.0 * maxSize) + 2];
        _pre = new float[(int)(0.2 * rate) + 2];
        _early = new float[(int)(0.05 * maxSize * rate) + 2];
    }

    /// <summary>Pick up the zone's parameters (when they change; cheap).</summary>
    public void Configure(ReverbZone z)
    {
        if (ReferenceEquals(_cfg, z) && _cfgDecay == z.DecayTime && _cfgHf == z.HighFrequencyDecay && _cfgSize == z.Size && _cfgPre == z.PreDelay && _cfgDiff == z.Diffusion)
        {
            _wet = z.Wet;
            _earlyLevel = z.EarlyReflections;
            return;
        }
        _cfg = z;
        _cfgDecay = z.DecayTime;
        _cfgHf = z.HighFrequencyDecay;
        _cfgSize = z.Size;
        _cfgPre = z.PreDelay;
        _cfgDiff = z.Diffusion;
        float size = Math.Clamp(z.Size, 0.1f, 3f);
        double k = _rate / 48000.0 * size;
        float t60 = Math.Max(0.05f, z.DecayTime), t60hi = Math.Max(0.02f, z.DecayTime * Math.Clamp(z.HighFrequencyDecay, 0.05f, 1f));
        for (int i = 0; i < N; i++)
        {
            _len[i] = Math.Clamp((int)(BaseLengths[i] * k), 8, _lines[i].Length - 1);
            _pos[i] %= _len[i];
            double gLo = Math.Pow(10, -3.0 * _len[i] / (t60 * _rate));
            double gHi = Math.Pow(10, -3.0 * _len[i] / (t60hi * _rate));
            double r = Math.Clamp(gHi / gLo, 0.01, 1.0);
            _a[i] = (float)((1 - r) / (1 + r));         // one-pole: DC gain 1, Nyquist gain r
            _g[i] = (float)gLo;
        }
        _preLen = Math.Clamp((int)(z.PreDelay * _rate), 1, _pre.Length - 1);
        for (int i = 0; i < 8; i++)
            _earlyTap[i] = Math.Clamp((int)(EarlyTimes[i] * size * _rate), 1, _early.Length - 1);
        _diffusion = Math.Clamp(z.Diffusion, 0, 1) * 0.72f;
        _wet = z.Wet;
        _earlyLevel = z.EarlyReflections;
    }

    public void Clear()
    {
        foreach (var l in _lines)
            Array.Clear(l);
        foreach (var d in _diff)
            Array.Clear(d);
        Array.Clear(_pre);
        Array.Clear(_early);
        Array.Clear(_lp);
    }

    /// <summary>input (mono) → stereo, added into <paramref name="outL"/>/<paramref name="outR"/> × gain.</summary>
    public void Process(float[] input, float[] outL, float[] outR, int frames, float gain)
    {
        float wet = _wet * gain, er = _earlyLevel * gain;
        const float mix = 2f / N;
        Span<float> y = stackalloc float[N];
        for (int n = 0; n < frames; n++)
        {
            float x = input[n];
            // pre-delay
            _pre[_preW] = x;
            int pr = _preW - _preLen;
            if (pr < 0)
                pr += _pre.Length;
            float xd = _pre[pr];
            if (++_preW == _pre.Length)
                _preW = 0;
            // early reflections (tapped from the pre-delayed input)
            _early[_earlyW] = xd;
            float el = 0, erR = 0;
            for (int t = 0; t < 8; t++)
            {
                int ri = _earlyW - _earlyTap[t];
                if (ri < 0)
                    ri += _early.Length;
                float v = _early[ri] * EarlyGains[t];
                if ((t & 1) == 0)
                    el += v;
                else
                    erR += v;
            }
            if (++_earlyW == _early.Length)
                _earlyW = 0;
            // input diffusion: four Schroeder allpasses
            float d = xd;
            for (int s = 0; s < 4; s++)
            {
                var buf = _diff[s];
                int len = Math.Max(1, (int)(buf.Length - 2));
                int p = _diffPos[s];
                float z = buf[p];
                float v = d + _diffusion * z;
                buf[p] = v;
                d = z - _diffusion * v;
                if (++p >= len)
                    p = 0;
                _diffPos[s] = p;
            }
            // delay lines: read, damp, Householder mix, write back with the input
            float sum = 0;
            for (int i = 0; i < N; i++)
            {
                var line = _lines[i];
                float v = line[_pos[i]];
                _lp[i] = v + _a[i] * (_lp[i] - v);       // one-pole lowpass (HF decay)
                y[i] = _lp[i] * _g[i];
                sum += y[i];
            }
            float L = 0, R = 0;
            for (int i = 0; i < N; i++)
            {
                float fb = y[i] - mix * sum;
                var line = _lines[i];
                line[_pos[i]] = fb + ((i & 1) == 0 ? d : -d);
                if (++_pos[i] >= _len[i])
                    _pos[i] = 0;
                if ((i & 1) == 0)
                    L += (i & 2) == 0 ? y[i] : -y[i];
                else
                    R += (i & 2) == 0 ? y[i] : -y[i];
            }
            outL[n] += 0.5f * L * wet + el * er;
            outR[n] += 0.5f * R * wet + erR * er;
        }
    }
}
