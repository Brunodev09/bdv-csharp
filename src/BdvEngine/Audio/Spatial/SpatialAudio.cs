using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Silk.NET.OpenAL;

namespace BdvEngine;

/// <summary>How a <see cref="SpatialAudio"/> voice's level falls with distance.</summary>
public enum SpatialDistanceModel
{
    /// <summary>ref / (ref + rolloff·(d − ref)), d ≥ ref: physical, never silent (Web Audio's 'inverse').</summary>
    Inverse,
    /// <summary>1 − rolloff·(d − ref)/(max − ref), clamped: silent at <c>MaxDistance</c>.</summary>
    Linear,
    /// <summary>(d / ref)^−rolloff.</summary>
    Exponential,
    /// <summary>No attenuation.</summary>
    None,
}

/// <summary>Per-source spatial behaviour (plain fields: the inspector and scene files pick them up).</summary>
public struct SpatialSettings
{
    public SpatialDistanceModel Distance = SpatialDistanceModel.Inverse;
    /// <summary>Distance at full level.</summary>
    public float ReferenceDistance = 1f;
    /// <summary>Past this the voice is culled (one-shots) or silent; <see cref="FarFade"/> fades into it.</summary>
    public float MaxDistance = 100f;
    public float Rolloff = 1f;
    /// <summary>Fraction of <see cref="MaxDistance"/> over which the level fades smoothly to silence (0 = off).
    /// The inverse law never reaches zero; this makes a far source actually go away.</summary>
    public float FarFade = 0.3f;
    /// <summary>Sound cone (degrees) around the voice's <c>Forward</c>: full inside <see cref="ConeInner"/>,
    /// <see cref="ConeOuterGain"/> and the <see cref="ConeOuterLowpass"/> muffle outside <see cref="ConeOuter"/>.</summary>
    public float ConeInner = 360f, ConeOuter = 360f, ConeOuterGain = 0f, ConeOuterLowpass = 20000f;
    /// <summary>Scale on the physical air absorption (ISO 9613-1 at the mixer's temperature / humidity): 0 = off,
    /// &gt; 1 for fog or rain.</summary>
    public float AirAbsorption = 1f;
    /// <summary>Ask the occlusion hook about this voice.</summary>
    public bool Occlude = true;
    /// <summary>Send level into the reverb zones the source stands in.</summary>
    public float ReverbSend = 1f;
    /// <summary>Doppler factor (0 = none).</summary>
    public float Doppler = 1f;
    /// <summary>HRTF rendering (false: equal-power panning — cheaper, e.g. for distant thunder or beds).</summary>
    public bool Hrtf = true;
    /// <summary>0 = point source … 1 = no direction (blends the HRTF toward a centred image).</summary>
    public float Spread = 0f;
    /// <summary>[malleus-kernel] A low-pass on this voice's direct path (Hz; 20000 = off) — Web Audio's per-source
    /// <c>BiquadFilterNode('lowpass')</c> before a panner (a sound heard through a wall, a muffled bell).</summary>
    public float Lowpass = 20000f;
    /// <summary>[malleus-sound] Resonance of <see cref="Lowpass"/> (linear Q; 0.7071 = Butterworth). Web Audio's lowpass Q is in
    /// dB: pass <c>MathF.Pow(10, qDb / 20)</c>.</summary>
    public float LowpassQ = 0.7071f;
    /// <summary>[malleus-sound] How the voice reaches the two ears: <see cref="SpatialPanning.Spatial"/> (HRTF or equal-power by
    /// direction), <see cref="SpatialPanning.Direct"/> (no panning: mono to both ears at unity, stereo L/R — Web Audio's
    /// up-mix of a non-positional source), <see cref="SpatialPanning.Stereo"/> (Web Audio's StereoPannerNode at <see cref="Pan"/>).</summary>
    public SpatialPanning Panning = SpatialPanning.Spatial;
    /// <summary>[malleus-sound] −1 (left) … 1 (right) for <see cref="SpatialPanning.Stereo"/>.</summary>
    public float Pan = 0f;
    /// <summary>[malleus-sound] The submix (bus) the voice is mixed into (<see cref="SpatialAudio.AddSubmix"/>; 0 = straight to the master).</summary>
    public int Submix = 0;
    /// <summary>[malleus-sound] An explicit reverb send (an aux bus): when set, the voice sends only to this zone, at the absolute
    /// level <see cref="ReverbSend"/> (no distance or position weighting — a Web Audio send GainNode), ramped per block.</summary>
    public ReverbZone? SendTo = null;
    /// <summary>[wyrdmark-audio] The explicit send of a positional mono voice carries its equal-power panning (L × gL, R × gR
    /// into a convolution zone) — Web Audio's <c>PannerNode → send GainNode → ConvolverNode</c> wiring, where the reverb follows
    /// the source's side. Off: the mono source feeds both impulse channels.</summary>
    public bool SendPanned = false;

    public SpatialSettings()
    {
    }
    public static SpatialSettings Default => new();
}

/// <summary>[malleus-sound] How a <see cref="SpatialAudio"/> voice is panned (<see cref="SpatialSettings.Panning"/>).</summary>
public enum SpatialPanning
{
    /// <summary>By direction: HRTF, or equal-power when <see cref="SpatialSettings.Hrtf"/> is off (Web Audio's PannerNode).</summary>
    Spatial,
    /// <summary>No panning: a mono voice reaches both ears at unity, a stereo one plays L to the left, R to the right.</summary>
    Direct,
    /// <summary>Web Audio's StereoPannerNode at <see cref="SpatialSettings.Pan"/> (equal-power; a stereo voice keeps its image).</summary>
    Stereo,
}

/// <summary>[malleus-sound] A procedural voice: rendered block by block on the mixer thread at the mixer's rate (live wind,
/// synthesis, streams). Must not allocate or block.</summary>
public interface ISpatialSource
{
    /// <summary>1 (mono) or 2 (stereo).</summary>
    int Channels
    {
        get;
    }
    /// <summary>Fill <paramref name="left"/> (and <paramref name="right"/> for stereo) with the next frames; false = ended.</summary>
    bool Render(Span<float> left, Span<float> right, int sampleRate);
}

/// <summary>Samples a <see cref="SpatialAudio"/> voice plays (any rate: resampled on the fly): mono, a stereo pair
/// ([malleus-sound]) or a procedural <see cref="ISpatialSource"/> ([malleus-sound]).</summary>
public sealed class SpatialClip
{
    public readonly float[] Samples;
    /// <summary>[malleus-sound] The right channel of a stereo clip (null = mono).</summary>
    public readonly float[]? Right;
    /// <summary>[malleus-sound] A procedural source (rendered at the mixer's rate; <see cref="Samples"/> is empty).</summary>
    public readonly ISpatialSource? Source;
    public readonly int SampleRate;
    /// <summary>[malleus-memdiet] A clip kept compressed (its file's bytes), decoded by the mixer as it plays (<see cref="Samples"/>
    /// is empty; <see cref="Frames"/> is its length).</summary>
    public readonly EncodedClip? Encoded;
    /// <summary>[malleus-memdiet] Length in frames (samples per channel), float or encoded.</summary>
    public int Frames => Encoded?.Frames ?? Samples.Length;
    public double Seconds => Source != null ? double.PositiveInfinity : Frames / (double)SampleRate;
    public int Channels => Source != null ? Source.Channels : Encoded != null ? Encoded.Channels : Right != null ? 2 : 1;
    public SpatialClip(float[] mono, int sampleRate)
    {
        Samples = mono;
        SampleRate = sampleRate;
    }
    /// <summary>[malleus-memdiet] A clip played from its encoded bytes (see <see cref="EncodedClip"/>).</summary>
    public SpatialClip(EncodedClip encoded)
    {
        Samples = Array.Empty<float>();
        Encoded = encoded;
        SampleRate = encoded.SampleRate;
    }

    /// <summary>[malleus-memdiet] A file as a clip, channels as the file has them (mono, or the first two as a stereo pair):
    /// MP3s longer than <paramref name="streamAboveSeconds"/> stay compressed in memory and are decoded as they play (negative:
    /// never), anything else is decoded whole. <paramref name="clampUnit"/>: samples clamped to [-1, 1] (Web Audio's
    /// <c>decodeAudioData</c>). Either way a voice plays the same samples, bit for bit.</summary>
    public static SpatialClip LoadFile(string path, double streamAboveSeconds = 5, bool clampUnit = false)
    {
        var bytes = File.ReadAllBytes(path);
        if (streamAboveSeconds >= 0 && EncodedClip.TryCreate(bytes, clampUnit, streamAboveSeconds) is { } e)
            return new SpatialClip(e);
        var d = AudioCodecs.Decode(bytes);
        if (clampUnit)
        foreach (var ch in d.Channels)
            EncodedClip.Clamp(ch);
        return d.Channels.Length >= 2 ? new SpatialClip(d.Channels[0], d.Channels[1], d.SampleRate) : new SpatialClip(d.Channels[0], d.SampleRate);
    }

    /// <summary>[malleus-memdiet] The samples as float arrays (an encoded clip is decoded: allocates — tools and fallbacks).</summary>
    public (float[] Left, float[]? Right) Pcm() => Encoded != null ? Encoded.DecodeAll() : (Samples, Right);
    /// <summary>[malleus-sound] A stereo clip (both channels the same length).</summary>
    public SpatialClip(float[] left, float[] right, int sampleRate)
    {
        if (right.Length != left.Length)
            throw new ArgumentException("stereo channels must have the same length");
        Samples = left;
        Right = right;
        SampleRate = sampleRate;
    }
    /// <summary>[malleus-sound] A procedural voice.</summary>
    public SpatialClip(ISpatialSource source)
    {
        Samples = Array.Empty<float>();
        Source = source;
        SampleRate = 0;
    }

    /// <summary>From a decoded file (channels are averaged to mono).</summary>
    public static SpatialClip From(DecodedAudio d)
    {
        if (d.Channels.Length == 1)
            return new SpatialClip(d.Channels[0], d.SampleRate);
        var m = new float[d.Frames];
        foreach (var c in d.Channels)
        for (int i = 0; i < m.Length; i++)
            m[i] += c[i];
        float k = 1f / d.Channels.Length;
        for (int i = 0; i < m.Length; i++)
            m[i] *= k;
        return new SpatialClip(m, d.SampleRate);
    }

    /// <summary>WAV / MP3 / Ogg Vorbis file.</summary>
    public static SpatialClip Load(string path) => From(AudioCodecs.DecodeFile(path));

    /// <summary>A rendered <see cref="Sound"/>.</summary>
    public static SpatialClip From(Sound s)
    {
        if (s.Channels == 1)
            return new SpatialClip(s.Samples, s.SampleRate);
        int n = s.Samples.Length / s.Channels;
        var m = new float[n];
        for (int i = 0; i < n; i++)
        {
            float a = 0;
            for (int c = 0; c < s.Channels; c++)
                a += s.Samples[i * s.Channels + c];
            m[i] = a / s.Channels;
        }
        return new SpatialClip(m, s.SampleRate);
    }
}

/// <summary>
/// The game's occlusion / obstruction query, implemented with the game's own raycasts. Called on the game thread
/// from <see cref="SpatialAudio.Update"/>, a few voices per frame (<see cref="SpatialAudio.OcclusionQueriesPerUpdate"/>),
/// results smoothed on the mixer thread.
/// </summary>
public interface IAudioOcclusion
{
    /// <summary>0 = clear line of sound … 1 = fully walled off. <paramref name="obstruction"/>: 0..1 of the
    /// direct path blocked by a nearby obstacle while the room path is open (direct sound muffled, reverb kept).</summary>
    float Occlusion(Vector3 listener, Vector3 source, out float obstruction);
}

/// <summary>A playing <see cref="SpatialAudio"/> voice. A value handle: stale handles (the voice finished and was
/// reused) are ignored.</summary>
public readonly struct SpatialSound
{
    internal readonly SpatialAudio.Voice? V;
    internal readonly int Gen;
    internal SpatialSound(SpatialAudio.Voice v, int gen)
    {
        V = v;
        Gen = gen;
    }
    private bool Live => V != null && V.Gen == Gen;
    public bool IsValid => V != null;
    /// <summary>Still sounding (or waiting to start).</summary>
    public bool IsPlaying => Live && !V!.Finished;
    public void SetPosition(Vector3 p)
    {
        if (Live)
        lock (V!)
        {
            V.Pending.Position = p;
            V.Dirty = true;
        }
    }
    public void SetVelocity(Vector3 v)
    {
        if (Live)
        lock (V!)
        {
            V.Pending.Velocity = v;
            V.Dirty = true;
        }
    }
    public void SetForward(Vector3 f)
    {
        if (Live)
        lock (V!)
        {
            V.Pending.Forward = f;
            V.Dirty = true;
        }
    }
    public void SetVolume(float v)
    {
        if (Live)
        lock (V!)
        {
            V.Pending.Volume = v;
            V.Dirty = true;
        }
    }
    public void SetPitch(float p)
    {
        if (Live)
        lock (V!)
        {
            V.Pending.Pitch = p;
            V.Dirty = true;
        }
    }
    public void SetSettings(in SpatialSettings s)
    {
        if (Live)
        lock (V!)
        {
            V.Pending.Settings = s;
            V.Dirty = true;
        }
    }
    /// <summary>Fade out over <paramref name="fade"/> seconds and stop.</summary>
    public void Stop(float fade = 0.05f)
    {
        if (Live)
        lock (V!)
        {
            V.Pending.StopFade = Math.Max(0.001f, fade);
            V.Dirty = true;
        }
    }
    /// <summary>The smoothed occlusion the mixer applies (0..1).</summary>
    public float Occlusion => Live ? V!.OcclusionNow : 0;
    /// <summary>Distance to the listener at the last mixed block.</summary>
    public float Distance => Live ? V!.DistanceNow : 0;
    /// <summary>[malleus-sound] The voice has started sounding (its scheduled start passed).</summary>
    public bool Started => Live && V!.StartedMix;
    /// <summary>[malleus-sound] Read position (seconds into the clip) at the last mixed block.</summary>
    public double Position => Live && V!.Clip.SampleRate > 0 ? V.Pos / V.Clip.SampleRate : 0;
}

/// <summary>
/// [malleus-sound] A submix (bus) of <see cref="SpatialAudio"/>: voices with <see cref="SpatialSettings.Submix"/> = its index and
/// zones with <see cref="ReverbZone.Submix"/> are summed into it; it applies its gain and a low-pass (both eased toward their
/// targets on the mixer thread, Web Audio setTargetAtTime-style) and feeds its <see cref="Parent"/> (0 = the master). Meters:
/// <see cref="RmsDb"/> / <see cref="PeakDb"/> of its output. The way engines build a mix (Unity AudioMixer groups, Unreal submixes):
/// bus volumes change instantly for every voice, an indoor muffle is one filter, and a sound board can meter each bus.
/// </summary>
public sealed class AudioSubmix
{
    public string Name = "bus";
    /// <summary>Index of the submix this one feeds (0 = master; must be lower than this one's index).</summary>
    public int Parent;
    /// <summary>Target gain and the time constant (s) it eases with.</summary>
    public float Gain = 1f, GainTime = 0.02f;
    /// <summary>Target low-pass cut-off (Hz; ≥ 20000 = off), its linear Q and easing time constant (s, log-frequency).</summary>
    public float Lowpass = 20000f, LowpassQ = 0.7071f, LowpassTime = 0.1f;
    /// <summary>Output level of the last ~85 ms (dB, mean of both channels' energy; −120 = silence) and its peak (dB).</summary>
    public float RmsDb = -120f, PeakDb = -120f;
    // mixer state
    internal float GainNow = 1f, CutNow = 20000f, X1L, X2L, Y1L, Y2L, X1R, X2R, Y1R, Y2R, Energy;
    internal bool GainInit;
}

/// <summary>Counters for an overlay or a gate.</summary>
public readonly record struct SpatialStats(int Voices, int HrtfVoices, int ActiveZones, long Blocks, long Underruns, double RenderMsPerSecond, string Sink);

/// <summary>
/// The engine's native spatial audio mixer, built as a game engine's 3D audio is (not a Web Audio graph): voices in
/// preallocated slots rendered on the mixer's own real-time thread in 128-frame blocks, every parameter ramped across
/// the block, nothing allocated per block.
///
/// <para>Per voice: band-limited resampling (cubic Hermite) with pitch and Doppler; distance model with a far fade;
/// sound cone with an outside low-pass; air absorption (ISO 9613-1 at <see cref="Temperature"/> / <see cref="Humidity"/>:
/// four one-poles whose cut-off follows distance, so the loss grows with f² as in air); occlusion and obstruction from the game's <see cref="IAudioOcclusion"/>
/// (gain + low-pass on the direct path, the reverb send kept for obstruction); sends into the
/// <see cref="ReverbZone"/>s around the source; HRTF from <see cref="HrtfSet"/> — minimum-phase measured heads blended
/// bilinearly between the four nearest measurements, applied in the frequency domain (one FFT in, one FFT out for both
/// ears: the two HRIRs are packed into one complex spectrum), interaural delays on fractional delay lines, the filter
/// crossfaded across each block as the direction moves (no stepping, no 43 ms fades) — or equal-power panning for
/// voices that don't need it.</para>
///
/// <para>Output: an OpenAL Soft callback source on the engine's device (stereo float, direct channels) fed from a ring
/// that the mixer thread keeps a few blocks ahead; <see cref="CreateOffline"/> renders into buffers for tests and
/// offline bakes.</para>
/// </summary>
public sealed unsafe class SpatialAudio : IDisposable
{
    public const int BlockFrames = 128;
    public readonly int SampleRate;
    public readonly HrtfSet Hrtf;
    /// <summary>Speed of sound (m/s) for Doppler.</summary>
    public float SpeedOfSound = 343.3f;
    /// <summary>Air conditions for absorption: °C and relative humidity %.</summary>
    public float Temperature = 15f, Humidity = 60f;
    /// <summary>The game's occlusion raycasts (null: no occlusion).</summary>
    public IAudioOcclusion? Occlusion;
    /// <summary>Occlusion queries per <see cref="Update"/> call (round-robin over the voices that ask).</summary>
    public int OcclusionQueriesPerUpdate = 8;
    /// <summary>Time constant (s) of the occlusion smoothing.</summary>
    public float OcclusionSmoothing = 0.08f;
    /// <summary>Direct-path level and cut-off at full occlusion (a solid wall).</summary>
    public float OcclusionGain = 0.13f, OcclusionLowpass = 600f;
    /// <summary>Cut-off at full obstruction (direct path behind an obstacle, room path open).</summary>
    public float ObstructionLowpass = 1500f;
    /// <summary>The voice cap; beyond it the quietest one-shot gives way.</summary>
    public int MaxVoices = 128;
    /// <summary>Overall output level.</summary>
    public float MasterVolume = 1f;
    /// <summary>[malleus-kernel] A low-pass on the whole mix (Hz; ≥ 20000 = off): indoors, deafness, a blow to the head
    /// (Web Audio's master <c>BiquadFilterNode('lowpass')</c>, Q 1 dB). The cutoff eases toward the value with time constant
    /// <see cref="MasterLowpassTime"/> (setTargetAtTime), log-frequency.</summary>
    public float MasterLowpass = 20000f;
    /// <summary>[malleus-kernel] Seconds (time constant) the master low-pass takes to reach <see cref="MasterLowpass"/>.</summary>
    public float MasterLowpassTime = 0.15f;
    /// <summary>[malleus-kernel] Optional dynamics compressor on the mix, after the low-pass (Chrome's DynamicsCompressor:
    /// <see cref="AudioCompressor"/>). Null = none.</summary>
    public AudioCompressor? MasterCompressor;
    /// <summary>[wyrdmark-audio] A Web Audio WaveShaper after the compressor (a soft clip on the master: curve + 2×/4×
    /// oversampling, <see cref="AudioWaveShaper"/>); null = none.</summary>
    public AudioWaveShaper? MasterShaper;
    private float _mlpCut = 20000f, _mlpX1L, _mlpX2L, _mlpY1L, _mlpY2L, _mlpX1R, _mlpX2R, _mlpY1R, _mlpY2R;
    private readonly float[] _mixIl = new float[BlockFrames * 2];
    /// <summary>Follow <see cref="AudioManager.Listener"/> (the camera) in <see cref="Update"/>.</summary>
    public bool ListenerFromAudioManager = true;
    /// <summary>The default (outdoor) zone, used wherever no other zone covers the position.</summary>
    public ReverbZone DefaultZone = ReverbZone.Outdoor();

    // ── voices ──────────────────────────────────────────────────────────────────────────────

    internal struct Params
    {
        public Vector3 Position, Velocity, Forward;
        public float Volume, Pitch, StopFade;
        public SpatialSettings Settings;
    }

    internal sealed class Voice
    {
        public int Gen;
        public volatile bool Finished;
        public bool Active;                 // owned by the mixer
        public Params Pending, Mix;
        public bool Dirty;
        public SpatialClip Clip = null!;
        public bool Loop;
        public double Pos;                  // read position in clip samples
        // smoothed state
        public float Gain, CutAir, CutDirect, PanL, PanR, DelayL, DelayR, Fade = 1;
        public float StopRate;
        public bool First = true;
        public float OcclusionTarget, ObstructionTarget, OcclusionNow, ObstructionNow, DistanceNow;
        public float Az, El;
        // DSP state
        public float Air1, Air2, Air3, Air4;  // air absorption: four one-pole states
        public float B1x1, B1x2, B1y1, B1y2;  // biquad state
        public float Bb0, Bb1, Bb2, Ba1, Ba2; // biquad coefficients (current)
        public readonly float[] Delay = new float[1024], DelayR2 = new float[1024];   // per-ear ITD lines (post-filter)
        public int DelayW;
        public float[] Frame = Array.Empty<float>();       // overlap-save input frame (previous block | this block)
        public float[] Gr = Array.Empty<float>(), Gi = Array.Empty<float>(), Gnr = Array.Empty<float>(), Gni = Array.Empty<float>();   // packed HRTF spectra FFT(hL + i·hR)
        public readonly float[] Sends = new float[8];
        public int OcclusionAsked;
        // [malleus-sound] stereo state (right channel of a stereo clip), scheduled start, explicit send
        public float Air1R, Air2R, Air3R, Air4R;
        public float B1x1R, B1x2R, B1y1R, B1y2R;
        public float[] FrameR = Array.Empty<float>();
        public long StartFrame;
        public volatile bool StartedMix;
        public float SendNow;
        public bool PanSide;
        // [malleus-memdiet] an encoded clip's cursor: its decoder, decoded samples [W0, W0 + WLen) in WinL / WinR, and the index of
        // the sample the decoder returns next (-1: not positioned)
        public EncodedClip? Enc;
        public AudioDecoder? Dec;
        public float[] WinL = Array.Empty<float>(), WinR = Array.Empty<float>();
        public long W0, DecNext = -1;
        public int WLen;
    }

    /// <summary>[malleus-memdiet] Samples an encoded voice keeps decoded (per channel).</summary>
    private const int WinCap = 4096;

    private readonly Voice[] _slots;
    private readonly Stack<Voice> _free = new();
    private readonly List<Voice> _active = new();
    private readonly Queue<Voice> _incoming = new();
    private readonly object _lock = new();
    private int _rr;

    // listener
    private Vector3 _lPos, _lFwd = -Vector3.UnitZ, _lUp = Vector3.UnitY, _lVel;
    private Vector3 _mlPos, _mlFwd = -Vector3.UnitZ, _mlUp = Vector3.UnitY, _mlVel;
    private bool _listenerDirty = true;

    // zones
    private readonly List<ReverbZone> _zones = new();
    private ReverbZone[] _mixZones = Array.Empty<ReverbZone>();
    private bool _zonesDirty = true;

    // scratch (mixer thread)
    private readonly float[] _src = new float[BlockFrames], _mono = new float[BlockFrames], _ear = new float[BlockFrames];
    private readonly float[] _srcR = new float[BlockFrames], _monoR = new float[BlockFrames];   // [malleus-sound] stereo voices

    // [malleus-sound] submixes (buses): index 0 is the master sum; voices and zones pick one by index
    public const int MaxSubmixes = 16;
    private readonly AudioSubmix[] _subs = new AudioSubmix[MaxSubmixes];
    private readonly float[][] _subL = new float[MaxSubmixes][], _subR = new float[MaxSubmixes][];
    private int _subCount = 1;
    /// <summary>[malleus-sound] Convolution zones compute their 8192-frame tail stage on the thread pool (live mixers) or in
    /// line (offline mixers: deterministic). The results are identical; this only moves the work.</summary>
    public bool ConvolutionOnPool;
    /// <summary>[malleus-sound] The master sum's meters (submix 0; its gain is <see cref="MasterVolume"/>).</summary>
    public readonly AudioSubmix Master = new() { Name = "master" };
    // [malleus-sound] the master tap (mono, last TapFrames frames) for analysers
    public const int TapFrames = 8192;
    private readonly float[] _tap = new float[TapFrames];
    private int _tapW;
    private readonly object _tapLock = new();
    private readonly float[] _yA = new float[BlockFrames], _yB = new float[BlockFrames];
    private readonly float[] _outL = new float[BlockFrames], _outR = new float[BlockFrames];
    private long _frame;
    private long _blocks, _renderTicks;
    private float _alphaAir;   // dB/m at 10 kHz

    // sink
    private readonly bool _offline;
    private Thread? _thread;
    private volatile bool _run;
    private readonly float[] _ring;
    private readonly int _ringFrames;
    private long _written, _read;
    private readonly int _targetFrames;
    private uint _alSource, _alBuffer;
    private int _slot;
    private long _underruns;
    private string _sink = "offline";
    private static readonly SpatialAudio?[] _sinks = new SpatialAudio?[8];
    private static SpatialAudio? _shared;

    /// <summary>The shared mixer on the engine's audio device (started on first use; null without a device that
    /// offers OpenAL Soft callback buffers).</summary>
    public static SpatialAudio? Shared
    {
        get
        {
            if (_shared != null)
                return _shared;
            AudioManager.Init();
            if (!AudioManager.HasDevice || AudioManager.SampleRate <= 0)
                return null;
            lock (_sinks)
                _shared ??= new SpatialAudio(AudioManager.SampleRate, offline: false);
            return _shared;
        }
    }

    /// <summary>The engine's per-frame hook (<see cref="AudioManager.Update()"/>): updates the shared mixer if one was
    /// started.</summary>
    internal static void UpdateShared()
    {
        var s = _shared;
        if (s == null)
            return;
        s.EngineGain = AudioManager.MasterVolume;
        s.Update();
    }

    /// <summary><see cref="AudioManager.MasterVolume"/> on the shared mixer (applied with <see cref="MasterVolume"/>).</summary>
    internal volatile float EngineGain = 1f;

    /// <summary>A mixer with no device: <see cref="Render"/> pulls blocks (tests, bakes, deterministic captures).</summary>
    public static SpatialAudio CreateOffline(int sampleRate = 48000) => new(sampleRate, offline: true);

    private SpatialAudio(int sampleRate, bool offline)
    {
        SampleRate = sampleRate;
        Hrtf = HrtfSet.For(sampleRate, sampleRate > 50000 ? 256 : 128);
        _fftN = 2 * BlockFrames;
        while (_fftN - BlockFrames + 1 < Hrtf.Taps)
            _fftN *= 2;
        _fft = new Fft(_fftN);
        _hl = new float[_fftN];
        _hr = new float[_fftN];
        _xr = new float[_fftN];
        _xi = new float[_fftN];
        _yr = new float[_fftN];
        _yi = new float[_fftN];
        _y2r = new float[_fftN];
        _y2i = new float[_fftN];
        _er = new float[_fftN];
        _ei = new float[_fftN];
        _offline = offline;
        _slots = new Voice[MaxVoices];
        for (int i = 0; i < _slots.Length; i++)
        {
            var v = _slots[i] = NewVoice();
            _free.Push(v);
        }
        ConvolutionOnPool = !offline;
        _subs[0] = Master;
        for (int i = 0; i < MaxSubmixes; i++)
        {
            _subL[i] = new float[BlockFrames];
            _subR[i] = new float[BlockFrames];
        }   // [malleus-sound]
        _ringFrames = 16384;
        _ring = new float[_ringFrames * 2];
        _targetFrames = Math.Max(BlockFrames * 6, sampleRate * 25 / 1000 / BlockFrames * BlockFrames);
        UpdateAir();
        if (!offline)
            StartSink();
    }

    private Voice NewVoice()
    {
        int t = Hrtf.Taps;
        return new Voice
        {
            Frame = new float[_fftN],
            FrameR = new float[_fftN],
            Gr = new float[_fftN],
            Gi = new float[_fftN],
            Gnr = new float[_fftN],
            Gni = new float[_fftN],
        };
    }

    // ── game-thread API ─────────────────────────────────────────────────────────────────────

    /// <summary>Place the listener (when <see cref="ListenerFromAudioManager"/> is off).</summary>
    public void SetListener(Vector3 position, Vector3 forward, Vector3 up, Vector3 velocity = default)
    {
        lock (_lock)
        {
            _lPos = position;
            _lFwd = forward;
            _lUp = up;
            _lVel = velocity;
            _listenerDirty = true;
        }
    }

    public void AddZone(ReverbZone z)
    {
        lock (_lock)
        {
            _zones.Add(z);
            _zonesDirty = true;
        }
    }

    /// <summary>[malleus-sound] Add a submix (bus) → its index for <see cref="SpatialSettings.Submix"/> / <see cref="ReverbZone.Submix"/>.
    /// Its <see cref="AudioSubmix.Parent"/> must already exist (a lower index).</summary>
    public int AddSubmix(AudioSubmix s)
    {
        lock (_lock)
        {
            if (_subCount >= MaxSubmixes)
                throw new InvalidOperationException($"at most {MaxSubmixes - 1} submixes");
            if (s.Parent < 0 || s.Parent >= _subCount)
                throw new ArgumentException("a submix's parent must be added before it");
            _subs[_subCount] = s;
            return _subCount++;
        }
    }
    /// <summary>[malleus-sound] Remove every submix but the master (a game unloading: its buses go; voices still routed to
    /// them play into the master).</summary>
    public void ClearSubmixes()
    {
        lock (_lock)
            _subCount = 1;
    }   // (the objects stay: a block in flight still mixes through them)
    /// <summary>[malleus-sound] The submix at an index (0 = the master).</summary>
    public AudioSubmix? Submix(int index) => (uint)index < (uint)_subCount ? _subs[index] : null;
    public int SubmixCount => _subCount;
    /// <summary>[malleus-sound] Seconds of audio this mixer has rendered (its clock: the Web Audio <c>currentTime</c> analogue).</summary>
    public double Time => Volatile.Read(ref _frame) / (double)SampleRate;
    /// <summary>[malleus-sound] Copy the most recent <c>dst.Length</c> (≤ <see cref="TapFrames"/>) mono frames of the master mix.</summary>
    public void ReadTap(Span<float> dst)
    {
        int n = Math.Min(dst.Length, TapFrames);
        lock (_tapLock)
        {
            int r = (_tapW - n + TapFrames) % TapFrames;
            for (int i = 0; i < n; i++)
                dst[i] = _tap[(r + i) % TapFrames];
        }
    }
    public void RemoveZone(ReverbZone z)
    {
        lock (_lock)
        {
            _zones.Remove(z);
            _zonesDirty = true;
        }
    }
    public IReadOnlyList<ReverbZone> Zones => _zones;

    /// <summary>Start a voice at <paramref name="position"/>. One-shots beyond <c>MaxDistance</c> are not started
    /// (an invalid handle comes back); loops always start.</summary>
    public SpatialSound Play(SpatialClip clip, Vector3 position, in SpatialSettings settings, float volume = 1f, float pitch = 1f,
                             bool loop = false, double offsetSeconds = 0, Vector3 forward = default, double startDelay = 0)
    {
        if (!loop && settings.Panning == SpatialPanning.Spatial && Vector3.Distance(position, _lPos) > settings.MaxDistance)
            return default;
        Voice v;
        var dec = clip.Encoded?.Rent();   // [malleus-memdiet] (outside the mixer's lock: a new decoder allocates and indexes its file)
        lock (_lock)
        {
            if (_free.Count == 0)
                StealLocked();
            if (_free.Count == 0)
            {
                if (dec != null)
                    clip.Encoded!.Return(dec);
                return default;
            }
            v = _free.Pop();
            v.Gen++;
            v.Finished = false;
            v.Clip = clip;
            v.Loop = loop;
            v.Pos = offsetSeconds * clip.SampleRate;
            if (v.Dec != null)
            {
                v.Enc!.Return(v.Dec);
                v.Dec = null;
            }   // [malleus-memdiet] (a retired voice has none)
            v.Enc = null;
            if (clip.Encoded is { } enc)   // [malleus-memdiet] its decoder and window (game thread: allocations happen here, never on the mixer's)
            {
                if (v.WinL.Length == 0)
                {
                    v.WinL = new float[WinCap];
                    v.WinR = new float[WinCap];
                }
                v.Enc = enc;
                v.Dec = dec;
                v.WLen = 0;
                v.W0 = 0;
                v.DecNext = -1;
            }
            v.StartFrame = Volatile.Read(ref _frame) + (long)Math.Round(Math.Max(0, startDelay) * SampleRate);   // [malleus-sound] sample-accurate start
            v.StartedMix = false;
            v.SendNow = 0;
            v.Pending = new Params { Position = position, Forward = forward == default ? -Vector3.UnitZ : Vector3.Normalize(forward), Volume = volume, Pitch = pitch, Settings = settings };
            v.Dirty = true;
            v.OcclusionTarget = v.ObstructionTarget = 0;
            v.OcclusionAsked = 0;
            _incoming.Enqueue(v);
        }
        return new SpatialSound(v, v.Gen);
    }

    private void StealLocked()
    {
        // the quietest active one-shot gives way (read without the mixer lock: a heuristic)
        Voice? q = null;
        foreach (var v in _slots)
            if (v.Active && !v.Loop && !v.Finished && (q == null || v.Gain < q.Gain))
                q = v;
        if (q != null)
        lock (q)
        {
            q.Pending.StopFade = 0.01f;
            q.Dirty = true;
        }
    }

    /// <summary>Per frame on the game thread (the engine calls it from <see cref="AudioManager.Update()"/>): listener
    /// from the camera, occlusion queries.</summary>
    public void Update()
    {
        if (ListenerFromAudioManager)
        {
            var l = AudioManager.Listener;
            lock (_lock)
            {
                _lPos = l.Position;
                _lFwd = l.Forward;
                _lUp = l.Up;
                _lVel = l.Velocity;
                _listenerDirty = true;
            }
        }
        var occ = Occlusion;
        if (occ == null)
            return;
        int budget = OcclusionQueriesPerUpdate, n = _slots.Length;
        for (int k = 0; k < n && budget > 0; k++)
        {
            var v = _slots[(_rr + k) % n];
            if (!v.Active || v.Finished || !v.Mix.Settings.Occlude)
                continue;
            Vector3 p;
            lock (v)
                p = v.Pending.Position;
            float o = occ.Occlusion(_lPos, p, out float ob);
            v.OcclusionTarget = Math.Clamp(o, 0, 1);
            v.ObstructionTarget = Math.Clamp(ob, 0, 1);
            v.OcclusionAsked++;
            budget--;
        }
        _rr = (_rr + OcclusionQueriesPerUpdate) % Math.Max(1, n);
    }

    public SpatialStats Stats
    {
        get
        {
            int voices = 0, hrtf = 0;
            foreach (var v in _slots)
            if (v.Active && !v.Finished)
            {
                voices++;
                if (v.Mix.Settings.Hrtf)
                    hrtf++;
            }
            int zones = 0;
            foreach (var z in _mixZones)
            if (z.ReturnGain > 0 || z.InputUsed)
                zones++;
            double sec = _frame / (double)SampleRate;
            double ms = _renderTicks * 1000.0 / Stopwatch.Frequency;
            return new SpatialStats(voices, hrtf, zones, _blocks, _underruns, sec > 0 ? ms / sec : 0, _sink);
        }
    }

    // ── mixing (mixer thread) ───────────────────────────────────────────────────────────────

    /// <summary>Render interleaved stereo (offline mixers; a live one renders on its own thread).</summary>
    public void Render(Span<float> interleaved)
    {
        int frames = interleaved.Length / 2, done = 0;
        while (done < frames)
        {
            int n = Math.Min(BlockFrames, frames - done);
            RenderBlock();
            for (int i = 0; i < n; i++)
            {
                interleaved[(done + i) * 2] = _outL[i];
                interleaved[(done + i) * 2 + 1] = _outR[i];
            }
            done += n;
        }
    }

    private void UpdateAir()
    {
        _alphaAir = (float)AirAbsorptionDbPerMetre(10000, Temperature, Humidity);
    }

    /// <summary>ISO 9613-1 atmospheric absorption (dB/m) at <paramref name="f"/> Hz, sea-level pressure.</summary>
    public static double AirAbsorptionDbPerMetre(double f, double celsius, double humidityPercent)
    {
        double T = celsius + 273.15, T0 = 293.15, T01 = 273.16;
        double C = -6.8346 * Math.Pow(T01 / T, 1.261) + 4.6151;
        double h = humidityPercent * Math.Pow(10, C);
        double frO = 24 + 4.04e4 * h * (0.02 + h) / (0.391 + h);
        double frN = Math.Pow(T / T0, -0.5) * (9 + 280 * h * Math.Exp(-4.170 * (Math.Pow(T / T0, -1.0 / 3) - 1)));
        return 8.686 * f * f * (1.84e-11 * Math.Pow(T / T0, 0.5)
            + Math.Pow(T / T0, -2.5) * (0.01275 * Math.Exp(-2239.1 / T) / (frO + f * f / frO) + 0.1068 * Math.Exp(-3352.0 / T) / (frN + f * f / frN)));
    }

    private void RenderBlock()
    {
        long t0 = Stopwatch.GetTimestamp();
        const int B = BlockFrames;
        Array.Clear(_outL);
        Array.Clear(_outR);
        int subN;
        lock (_lock)
        {
            while (_incoming.Count > 0)
            {
                var v = _incoming.Dequeue();
                v.Active = true;
                v.First = true;
                v.Fade = 1;
                v.StopRate = 0;
                _active.Add(v);
            }
            if (_listenerDirty)
            {
                _mlPos = _lPos;
                _mlFwd = _lFwd;
                _mlUp = _lUp;
                _mlVel = _lVel;
                _listenerDirty = false;
            }
            if (_zonesDirty)
            {
                var list = new List<ReverbZone>(_zones);
                if (!list.Contains(DefaultZone))
                    list.Insert(0, DefaultZone);
                foreach (var z in list)
                {
                    z.Engine ??= new Fdn(SampleRate);
                    if (z.Input.Length < B)
                    {
                        z.Input = new float[B];
                        z.InputR = new float[B];
                    }
                }
                _mixZones = list.ToArray();
                _zonesDirty = false;
            }
            subN = _subCount;
        }
        for (int k = 0; k < subN; k++)
        {
            Array.Clear(_subL[k]);
            Array.Clear(_subR[k]);
        }   // [malleus-sound]
        float tempNow = Temperature, humNow = Humidity;
        if (Math.Abs(_alphaAirT - tempNow) > 0.01f || Math.Abs(_alphaAirH - humNow) > 0.01f)
        {
            _alphaAirT = tempNow;
            _alphaAirH = humNow;
            UpdateAir();
        }
        var zones = _mixZones;
        // listener zone weights (the default zone takes what the others leave; explicit zones are aux buses, not places)
        float other = 0;
        for (int z = 0; z < zones.Length; z++)
        {
            var zz = zones[z];
            zz.Conv?.Swap();
            if (zz.Conv == null)
                zz.Engine!.Configure(zz);
            zz.InputUsed = false;
            if (zz == DefaultZone || zz.Explicit)
                continue;
            zz.ListenerWeight = zz.Weight(_mlPos);
            other = Math.Max(other, zz.ListenerWeight);
        }
        DefaultZone.ListenerWeight = 1f - other;
        // listener frame
        var fwd = SafeNormalize(_mlFwd, -Vector3.UnitZ);
        var right = SafeNormalize(Vector3.Cross(fwd, _mlUp), Vector3.UnitX);
        var up = Vector3.Cross(right, fwd);
        float dt = B / (float)SampleRate;
        float occK = 1f - MathF.Exp(-dt / Math.Max(0.001f, OcclusionSmoothing));
        long frameEnd = _frame + B;

        for (int vi = _active.Count - 1; vi >= 0; vi--)
        {
            var v = _active[vi];
            if (v.Dirty)
            lock (v)
            {
                v.Mix = v.Pending;
                v.Dirty = false;
            }
            ref var p = ref v.Mix;
            if (p.StopFade > 0 && v.StopRate == 0)
                v.StopRate = 1f / (p.StopFade * SampleRate);
            // [malleus-sound] a scheduled start: nothing before its frame (stopped before it began → gone)
            if (v.StartFrame >= frameEnd)
            {
                if (v.StopRate > 0)
                    Retire(vi);
                continue;
            }
            int startOff = (int)Math.Max(0, v.StartFrame - _frame);
            v.StartedMix = true;
            var s = p.Settings;
            bool stereo = v.Clip.Channels == 2;
            int smx = (uint)s.Submix < (uint)subN ? s.Submix : 0;
            var dstL = _subL[smx];
            var dstR = _subR[smx];
            bool spatial = s.Panning == SpatialPanning.Spatial;
            // geometry
            var rel = p.Position - _mlPos;
            float dist = rel.Length();
            v.DistanceNow = dist;
            var dir = dist > 1e-5f ? rel / dist : fwd;
            float x = Vector3.Dot(dir, right), y = Vector3.Dot(dir, up), zf = Vector3.Dot(dir, fwd);
            float az = MathF.Atan2(x, zf) * 180f / MathF.PI, el = MathF.Asin(Math.Clamp(y, -1f, 1f)) * 180f / MathF.PI;
            // occlusion smoothing
            v.OcclusionNow += (v.OcclusionTarget - v.OcclusionNow) * occK;
            v.ObstructionNow += (v.ObstructionTarget - v.ObstructionNow) * occK;
            // level: distance, far fade, cone, occlusion
            float g = DistanceGain(s, dist) * ConeGain(s, p.Forward, -dir, out float coneOut) * p.Volume;
            g *= 1f - (1f - OcclusionGain) * v.OcclusionNow;
            float airDb = _alphaAir * dist * s.AirAbsorption;
            float cutAir = airDb > 0.02f ? 10000f / MathF.Sqrt(MathF.Pow(10f, airDb / 40f) - 1f) : 22000f;
            float cutDir = 22000f;
            if (v.OcclusionNow > 0.001f)
                cutDir = Math.Min(cutDir, Lerp(22000f, OcclusionLowpass, v.OcclusionNow));
            if (v.ObstructionNow > 0.001f)
                cutDir = Math.Min(cutDir, Lerp(22000f, ObstructionLowpass, v.ObstructionNow));
            if (coneOut > 0)
                cutDir = Math.Min(cutDir, Lerp(22000f, s.ConeOuterLowpass, coneOut));
            if (s.Lowpass < 20000f)
                cutDir = Math.Min(cutDir, s.Lowpass);   // [malleus-kernel]
            float nyq = SampleRate * 0.45f;
            cutAir = Math.Min(cutAir, nyq);
            cutDir = Math.Min(cutDir, nyq);
            float q = s.LowpassQ > 0.05f ? s.LowpassQ : 0.7071f;   // [malleus-sound]
            // Doppler
            float pitch = p.Pitch;
            if (s.Doppler > 0 && dist > 1e-3f)
            {
                var sl = -dir;   // source → listener
                float vls = Vector3.Dot(sl, _mlVel), vss = Vector3.Dot(sl, p.Velocity);
                float c = SpeedOfSound;
                vls = Math.Min(vls, c / s.Doppler * 0.9f);
                vss = Math.Min(vss, c / s.Doppler * 0.9f);
                pitch *= Math.Clamp((c - s.Doppler * vls) / (c - s.Doppler * vss), 0.5f, 2f);
            }
            if (v.First)
            {
                v.Gain = g;
                v.CutAir = cutAir;
                v.CutDirect = cutDir;
                v.Air1 = v.Air2 = v.Air3 = v.Air4 = 0;
                v.B1x1 = v.B1x2 = v.B1y1 = v.B1y2 = 0;
                v.Air1R = v.Air2R = v.Air3R = v.Air4R = 0;
                v.B1x1R = v.B1x2R = v.B1y1R = v.B1y2R = 0;
                Array.Clear(v.Delay);
                Array.Clear(v.DelayR2);
                v.DelayW = 0;
                Array.Clear(v.Frame);
                Array.Clear(v.FrameR);
                v.Az = az;
                v.El = el;
                FilterSpectrum(az, el, v.Gr, v.Gi, out v.DelayL, out v.DelayR);
                InitPan(v, s, az, stereo);
                SetBiquad(v, cutDir, q);
                v.SendNow = s.SendTo != null ? s.ReverbSend : 0;
            }
            // a silent loop (far away / faded) only keeps its clock: no DSP until it is audible again
            if (!v.First && g <= 1e-6f && v.Gain <= 1e-6f && v.Loop && v.StopRate == 0 && (s.SendTo == null || s.ReverbSend <= 1e-6f && v.SendNow <= 1e-6f))
            {
                if (v.Clip.Source == null)
                    v.Pos = (v.Pos + (double)pitch * v.Clip.SampleRate / SampleRate * BlockFrames) % Math.Max(1, v.Clip.Frames);   // [malleus-memdiet] (Frames: encoded clips too)
                continue;
            }
            // 1. source block (resampled), 2. level ramp + stop fade
            bool ended = ReadSource(v, v.Clip.Source != null ? 1f : pitch * v.Clip.SampleRate / SampleRate, startOff, stereo);
            float g0 = v.Gain, dg = (g - g0) / B, fadeStart = v.Fade;
            for (int i = 0; i < B; i++)
            {
                float f = v.Fade;
                if (v.StopRate > 0 && i >= startOff)
                {
                    f -= v.StopRate;
                    if (f < 0)
                        f = 0;
                    v.Fade = f;
                }
                float gi = (g0 + dg * (i + 1)) * f;
                _mono[i] = _src[i] * gi;
                if (stereo)
                    _monoR[i] = _srcR[i] * gi;
            }
            v.Gain = g;
            // 3. air one-pole (cut-off glides per block), direct biquad
            if (cutAir < 21000f || v.CutAir < 21000f)
            {
                float aAir0 = OnePole(v.CutAir), aAir1 = OnePole(cutAir);
                float s1 = v.Air1, s2 = v.Air2, s3 = v.Air3, s4 = v.Air4;
                for (int i = 0; i < B; i++)
                {
                    float a = aAir0 + (aAir1 - aAir0) * (i + 1) / B;
                    s1 += (_mono[i] - s1) * a;
                    s2 += (s1 - s2) * a;
                    s3 += (s2 - s3) * a;
                    s4 += (s3 - s4) * a;
                    _mono[i] = s4;
                }
                v.Air1 = s1;
                v.Air2 = s2;
                v.Air3 = s3;
                v.Air4 = s4;
                if (stereo)
                {
                    s1 = v.Air1R;
                    s2 = v.Air2R;
                    s3 = v.Air3R;
                    s4 = v.Air4R;
                    for (int i = 0; i < B; i++)
                    {
                        float a = aAir0 + (aAir1 - aAir0) * (i + 1) / B;
                        s1 += (_monoR[i] - s1) * a;
                        s2 += (s1 - s2) * a;
                        s3 += (s2 - s3) * a;
                        s4 += (s3 - s4) * a;
                        _monoR[i] = s4;
                    }
                    v.Air1R = s1;
                    v.Air2R = s2;
                    v.Air3R = s3;
                    v.Air4R = s4;
                }
            }
            else
            {
                v.Air1 = v.Air2 = v.Air3 = v.Air4 = _mono[B - 1];
                if (stereo)
                    v.Air1R = v.Air2R = v.Air3R = v.Air4R = _monoR[B - 1];
            }
            v.CutAir = cutAir;
            v.CutDirect += (cutDir - v.CutDirect) * 0.5f;     // glides over a few blocks
            if (v.CutDirect < nyq * 0.999f || cutDir < nyq * 0.999f)
            {
                SetBiquad(v, v.CutDirect, q);
                Biquad(v, _mono);
                if (stereo)
                    BiquadR(v, _monoR);
            }
            else
            {
                // [malleus-sound] nothing asked of the direct filter: bypass it (sample-transparent, as an unfiltered Web Audio
                // source) and keep its state where the signal is, so a later cut-off starts without a click
                v.CutDirect = nyq;
                v.B1x1 = _mono[B - 1];
                v.B1x2 = _mono[B - 2];
                v.B1y1 = v.B1x1;
                v.B1y2 = v.B1x2;
                if (stereo)
                {
                    v.B1x1R = _monoR[B - 1];
                    v.B1x2R = _monoR[B - 2];
                    v.B1y1R = v.B1x1R;
                    v.B1y2R = v.B1x2R;
                }
            }
            // 4. reverb sends (pre-filter source; obstruction keeps the room path, occlusion muffles it less than the direct)
            if (s.SendTo is { } zt)
            {
                // [malleus-sound] an explicit aux send: absolute level, ramped, follows the stop fade
                float k0 = v.SendNow * fadeStart, k1 = s.ReverbSend * v.Fade;
                v.SendNow = s.ReverbSend;
                if (k0 > 0.00001f || k1 > 0.00001f)
                {
                    if (s.SendPanned && spatial && !stereo && zt.Conv != null)   // [wyrdmark-audio] post-pan send
                    {
                        EqualPower(az, out float sl, out float sr);
                        float sp = Math.Clamp(s.Spread, 0, 1);
                        sl = Lerp(sl, 0.7071f, sp);
                        sr = Lerp(sr, 0.7071f, sp);
                        AddSendPanned(zt, _src, k0, k1, sl, sr);
                    }
                    else
                        AddSend(zt, _src, stereo ? _srcR : null, k0, k1);
                }
            }
            else if (s.ReverbSend > 0)
            {
                float send = s.ReverbSend * (0.5f + 0.5f * (1f - v.OcclusionNow)) * p.Volume * DistanceGain(s, Math.Min(dist, s.ReferenceDistance * 4)) * v.Fade;
                float others = 0;
                for (int z = 0; z < zones.Length; z++)
                {
                    var zz = zones[z];
                    float w = zz == DefaultZone || zz.Explicit ? 0 : zz.Weight(p.Position);
                    if (zz != DefaultZone)
                        others = Math.Max(others, w);
                    v.Sends[Math.Min(z, 7)] = w;
                }
                for (int z = 0; z < zones.Length && z < 8; z++)
                {
                    var zz = zones[z];
                    if (zz.Explicit)
                        continue;
                    float w = zz == DefaultZone ? 1f - others : v.Sends[z];
                    if (w <= 0.0001f)
                        continue;
                    float k = send * w;
                    AddSend(zz, _src, stereo ? _srcR : null, k, k);
                }
            }
            // 5. direction: HRTF (blended HRIRs, fractional ITD, crossfaded filter), equal power, or [malleus-sound] direct / stereo pan
            if (!spatial)
                PanPlain(v, s, stereo, dstL, dstR);
            else if (s.Hrtf && Hrtf != null)
            {
                bool moved = v.First || Math.Abs(az - v.Az) > 0.2f || Math.Abs(el - v.El) > 0.2f;
                float dl1 = v.DelayL, dr1 = v.DelayR;
                if (moved && !v.First)
                {
                    FilterSpectrum(az, el, v.Gnr, v.Gni, out dl1, out dr1);
                    v.Az = az;
                    v.El = el;
                }
                if (stereo)
                    RenderHrtfStereo(v, moved && !v.First, v.DelayL, dl1, v.DelayR, dr1, Math.Clamp(s.Spread, 0, 1), dstL, dstR);
                else
                    RenderHrtf(v, moved && !v.First, v.DelayL, dl1, v.DelayR, dr1, Math.Clamp(s.Spread, 0, 1), dstL, dstR);
                if (moved && !v.First)
                {
                    (v.Gr, v.Gnr) = (v.Gnr, v.Gr);
                    (v.Gi, v.Gni) = (v.Gni, v.Gi);
                }
                v.DelayL = dl1;
                v.DelayR = dr1;
            }
            else if (stereo)
                PanStereoEqualPower(v, az, Math.Clamp(s.Spread, 0, 1), dstL, dstR);
            else
            {
                EqualPower(az, out float pl, out float pr);
                float spread = Math.Clamp(s.Spread, 0, 1);
                pl = Lerp(pl, 0.7071f, spread);
                pr = Lerp(pr, 0.7071f, spread);
                for (int i = 0; i < B; i++)
                {
                    float t = (i + 1) / (float)B;
                    dstL[i] += _mono[i] * (v.PanL + (pl - v.PanL) * t);
                    dstR[i] += _mono[i] * (v.PanR + (pr - v.PanR) * t);
                }
                v.PanL = pl;
                v.PanR = pr;
            }
            v.First = false;
            bool faded = v.StopRate > 0 && v.Fade <= 0;
            bool culled = !v.Loop && spatial && dist > s.MaxDistance * 1.05f;
            if (ended || faded || culled)
                Retire(vi);
        }
        // reverb returns (each into its submix)
        for (int z = 0; z < zones.Length; z++)
        {
            var zz = zones[z];
            float target = zz.Explicit ? Math.Max(0, zz.ReturnLevel) : zz.ListenerWeight;
            if (zz.Explicit && !zz.ReturnInit)
            {
                zz.ReturnGain = target;
                zz.ReturnInit = true;
            }   // [malleus-sound] an aux starts at its level
            float g0 = zz.ReturnGain;
            zz.ReturnGain = target;
            if (zz.Explicit && g0 <= 0 && target <= 0)
            {
                zz.SilentBlocks = int.MaxValue / 2;
                continue;
            }   // [malleus-sound] a muted aux reverb costs nothing
            var src = zz.InputFrom is { InputUsed: true } from ? from : zz;   // [malleus-sound] a shared send
            bool used = src.InputUsed;
            if (!used)
            {
                Array.Clear(zz.Input);
                Array.Clear(zz.InputR);
                zz.SilentBlocks++;
            }
            else
                zz.SilentBlocks = 0;
            var conv = zz.Conv;
            float tail = conv != null ? conv.TailFrames / (float)SampleRate : zz.DecayTime;
            // a zone keeps running while its tail may still ring (input silent for less than its decay)
            // [malleus-sound] a convolution aux whose input has been silent longer than its impulse holds only zeros: it is
            // paused (its partitions are not advanced) until a send arrives — an idle music hall / zone pair costs nothing
            if ((long)zz.SilentBlocks * B > tail * SampleRate * 1.2f + SampleRate / 10 && ((g0 <= 0 && target <= 0) || conv != null))
                continue;
            int zs = (uint)zz.Submix < (uint)subN ? zz.Submix : 0;
            var inL = used ? src.Input : zz.Input;
            var inR = used ? src.InputR : zz.InputR;
            if (conv != null)
                conv.Process(inL, inR, _subL[zs], _subR[zs], g0, target, !ConvolutionOnPool);
            else
                zz.Engine!.Process(inL, _subL[zs], _subR[zs], B, Math.Max(g0, target));
        }
        // [malleus-sound] submixes, children before parents: gain, low-pass, meters, into the parent
        for (int k = subN - 1; k >= 1; k--)
            ProcessSubmix(_subs[k], _subL[k], _subR[k], _subL[_subs[k].Parent], _subR[_subs[k].Parent]);
        Array.Copy(_subL[0], _outL, B);
        Array.Copy(_subR[0], _outR, B);
        float mv = MasterVolume * EngineGain;
        if (mv != 1f)
        for (int i = 0; i < B; i++)
        {
            _outL[i] *= mv;
            _outR[i] *= mv;
        }
        MasterStage(B);   // [malleus-kernel] master low-pass + compressor
        Meter(Master, _outL, _outR);   // [malleus-sound]
        lock (_tapLock)
        {
            for (int i = 0; i < B; i++)
            {
                _tap[_tapW] = 0.5f * (_outL[i] + _outR[i]);
                if (++_tapW == TapFrames)
                    _tapW = 0;
            }
        }
        _frame += B;
        _blocks++;
        _renderTicks += Stopwatch.GetTimestamp() - t0;
    }

    // ── [malleus-sound] sends, panning modes, submixes ──────────────────────────────────────────

    /// <summary>Add a voice's (pre-filter) source into a zone's input at a gain ramping k0 → k1: a convolution zone takes both
    /// channels (L, R), an FDN zone the mono sum.</summary>
    private static void AddSend(ReverbZone zz, float[] srcL, float[]? srcR, float k0, float k1)
    {
        const int B = BlockFrames;
        var inp = zz.Input;
        var inpR = zz.InputR;
        if (!zz.InputUsed)
        {
            Array.Clear(inp);
            Array.Clear(inpR);
            zz.InputUsed = true;
        }
        float dk = (k1 - k0) / B;
        if (zz.Conv != null)
        {
            var r = srcR ?? srcL;
            for (int i = 0; i < B; i++)
            {
                float k = k0 + dk * (i + 1);
                inp[i] += srcL[i] * k;
                inpR[i] += r[i] * k;
            }
        }
        else if (srcR != null)
        for (int i = 0; i < B; i++)
        {
            float k = (k0 + dk * (i + 1)) * 0.5f;
            inp[i] += (srcL[i] + srcR[i]) * k;
        }
        else
        for (int i = 0; i < B; i++)
            inp[i] += srcL[i] * (k0 + dk * (i + 1));
    }

    /// <summary>[wyrdmark-audio] A mono source into a convolution zone's two channels at the voice's pan gains (k ramps k0 → k1).</summary>
    private static void AddSendPanned(ReverbZone zz, float[] src, float k0, float k1, float gl, float gr)
    {
        const int B = BlockFrames;
        var inp = zz.Input;
        var inpR = zz.InputR;
        if (!zz.InputUsed)
        {
            Array.Clear(inp);
            Array.Clear(inpR);
            zz.InputUsed = true;
        }
        float dk = (k1 - k0) / B;
        for (int i = 0; i < B; i++)
        {
            float k = k0 + dk * (i + 1);
            inp[i] += src[i] * k * gl;
            inpR[i] += src[i] * k * gr;
        }
    }

    /// <summary>Gains for the first block of a voice (no ramp from zero).</summary>
    private static void InitPan(Voice v, in SpatialSettings s, float az, bool stereo)
    {
        if (s.Panning == SpatialPanning.Stereo)
        {
            StereoPanGains(s.Pan, stereo, out v.PanL, out v.PanR, out v.PanSide);
            return;
        }
        if (s.Panning == SpatialPanning.Direct)
        {
            v.PanL = v.PanR = 1;
            return;
        }
        if (stereo)
        {
            StereoEqualPowerGains(az, out v.PanL, out v.PanR, out v.PanSide);
            return;
        }
        EqualPower(az, out v.PanL, out v.PanR);
    }

    /// <summary>Web Audio's StereoPannerNode gains: mono x = (pan + 1)/2; stereo x = pan + 1 (pan ≤ 0) or pan (pan &gt; 0);
    /// gL = cos(x·π/2), gR = sin(x·π/2); side = pan &gt; 0.</summary>
    private static void StereoPanGains(float pan, bool stereo, out float gl, out float gr, out bool side)
    {
        pan = Math.Clamp(pan, -1f, 1f);
        float x = stereo ? (pan <= 0 ? pan + 1 : pan) : (pan + 1) * 0.5f;
        gl = MathF.Cos(x * MathF.PI / 2);
        gr = MathF.Sin(x * MathF.PI / 2);
        side = pan > 0;
    }
    /// <summary>Web Audio's equal-power PannerNode for a stereo input: the azimuth folded to [−90, 90], x = (az + 90)/90 on the
    /// left or az/90 on the right.</summary>
    private static void StereoEqualPowerGains(float az, out float gl, out float gr, out bool side)
    {
        float a = az;
        if (a < -90)
            a = -180 - a;
        else if (a > 90)
            a = 180 - a;
        float x = a <= 0 ? (a + 90) / 90f : a / 90f;
        gl = MathF.Cos(MathF.PI / 2 * x);
        gr = MathF.Sin(MathF.PI / 2 * x);
        side = a > 0;
    }
    /// <summary>The stereo panning law (Web Audio): left side outL = L + R·gL, outR = R·gR; right side outL = L·gL, outR = R + L·gR.
    /// Gains ramp across the block; the two sides meet at the identity, so a side change is seamless.</summary>
    private void MixStereoLaw(Voice v, float gl1, float gr1, bool side1, float[] dstL, float[] dstR)
    {
        const int B = BlockFrames;
        float gl0 = side1 == v.PanSide ? v.PanL : (side1 ? 1 : 0), gr0 = side1 == v.PanSide ? v.PanR : (side1 ? 0 : 1);
        for (int i = 0; i < B; i++)
        {
            float t = (i + 1) / (float)B, gl = gl0 + (gl1 - gl0) * t, gr = gr0 + (gr1 - gr0) * t;
            float l = _mono[i], r = _monoR[i];
            if (!side1)
            {
                dstL[i] += l + r * gl;
                dstR[i] += r * gr;
            }
            else
            {
                dstL[i] += l * gl;
                dstR[i] += r + l * gr;
            }
        }
        v.PanL = gl1;
        v.PanR = gr1;
        v.PanSide = side1;
    }
    private void PanStereoEqualPower(Voice v, float az, float spread, float[] dstL, float[] dstR)
    {
        StereoEqualPowerGains(az, out float gl, out float gr, out bool side);
        if (spread > 0)
        {
            gl = Lerp(gl, side ? 1 : 0, spread);
            gr = Lerp(gr, side ? 0 : 1, spread);
        }   // spread → the plain stereo image
        MixStereoLaw(v, gl, gr, side, dstL, dstR);
    }
    /// <summary>Direct (no panning) or Web Audio stereo-pan voices.</summary>
    private void PanPlain(Voice v, in SpatialSettings s, bool stereo, float[] dstL, float[] dstR)
    {
        const int B = BlockFrames;
        if (s.Panning == SpatialPanning.Direct)
        {
            if (stereo)
            for (int i = 0; i < B; i++)
            {
                dstL[i] += _mono[i];
                dstR[i] += _monoR[i];
            }
            else
            for (int i = 0; i < B; i++)
            {
                dstL[i] += _mono[i];
                dstR[i] += _mono[i];
            }
            return;
        }
        StereoPanGains(s.Pan, stereo, out float gl, out float gr, out bool side);
        if (stereo)
        {
            MixStereoLaw(v, gl, gr, side, dstL, dstR);
            return;
        }
        for (int i = 0; i < B; i++)
        {
            float t = (i + 1) / (float)B;
            dstL[i] += _mono[i] * (v.PanL + (gl - v.PanL) * t);
            dstR[i] += _mono[i] * (v.PanR + (gr - v.PanR) * t);
        }
        v.PanL = gl;
        v.PanR = gr;
    }

    private void ProcessSubmix(AudioSubmix sm, float[] L, float[] R, float[] pL, float[] pR)
    {
        const int B = BlockFrames;
        float target = Math.Max(0, sm.Gain);
        float g0 = sm.GainInit ? sm.GainNow : target;
        sm.GainInit = true;
        float kg = 1f - MathF.Exp(-B / (SampleRate * Math.Max(1e-4f, sm.GainTime)));
        float g1 = g0 + (target - g0) * kg;
        if (MathF.Abs(g1 - target) < 1e-6f)
            g1 = target;
        sm.GainNow = g1;
        float cutT = Math.Clamp(sm.Lowpass, 10f, 22000f);
        float kc = 1f - MathF.Exp(-B / (SampleRate * Math.Max(1e-4f, sm.LowpassTime)));
        sm.CutNow = MathF.Exp(MathF.Log(Math.Max(10f, sm.CutNow)) + (MathF.Log(cutT) - MathF.Log(Math.Max(10f, sm.CutNow))) * kc);
        float dg = (g1 - g0) / B;
        for (int i = 0; i < B; i++)
        {
            float gi = g0 + dg * (i + 1);
            L[i] *= gi;
            R[i] *= gi;
        }
        if (sm.CutNow < 19900f)
        {
            float f = Math.Min(sm.CutNow, SampleRate * 0.49f), w0 = 2 * MathF.PI * f / SampleRate, cs = MathF.Cos(w0);
            float alpha = MathF.Sin(w0) / (2 * Math.Max(0.05f, sm.LowpassQ));
            float a0 = 1 + alpha, b0 = (1 - cs) / 2 / a0, b1 = (1 - cs) / a0, b2 = b0, a1 = -2 * cs / a0, a2 = (1 - alpha) / a0;
            for (int i = 0; i < B; i++)
            {
                float x = L[i], y = b0 * x + b1 * sm.X1L + b2 * sm.X2L - a1 * sm.Y1L - a2 * sm.Y2L;
                sm.X2L = sm.X1L;
                sm.X1L = x;
                sm.Y2L = sm.Y1L;
                sm.Y1L = y;
                L[i] = y;
                x = R[i];
                y = b0 * x + b1 * sm.X1R + b2 * sm.X2R - a1 * sm.Y1R - a2 * sm.Y2R;
                sm.X2R = sm.X1R;
                sm.X1R = x;
                sm.Y2R = sm.Y1R;
                sm.Y1R = y;
                R[i] = y;
            }
        }
        else
        {
            sm.X1L = L[B - 1];
            sm.X2L = L[B - 2];
            sm.Y1L = sm.X1L;
            sm.Y2L = sm.X2L;
            sm.X1R = R[B - 1];
            sm.X2R = R[B - 2];
            sm.Y1R = sm.X1R;
            sm.Y2R = sm.X2R;
        }
        Meter(sm, L, R);
        for (int i = 0; i < B; i++)
        {
            pL[i] += L[i];
            pR[i] += R[i];
        }
    }
    private void Meter(AudioSubmix sm, float[] L, float[] R)
    {
        const int B = BlockFrames;
        float e = 0, pk = 0;
        for (int i = 0; i < B; i++)
        {
            float l = L[i], r = R[i];
            e += l * l + r * r;
            float a = Math.Max(Math.Abs(l), Math.Abs(r));
            if (a > pk)
                pk = a;
        }
        e /= 2 * B;
        float k = 1f - MathF.Exp(-B / (SampleRate * 0.085f));
        sm.Energy += (e - sm.Energy) * k;
        sm.RmsDb = 10f * MathF.Log10(sm.Energy + 1e-12f);
        float pdb = 20f * MathF.Log10(pk + 1e-6f);
        sm.PeakDb = pdb > sm.PeakDb ? pdb : sm.PeakDb - 20f * B / SampleRate;   // falls 20 dB/s
    }
    private float _alphaAirT = float.NaN, _alphaAirH = float.NaN;

    // [malleus-kernel] the master stage: a smoothed RBJ low-pass (Web Audio lowpass, Q = 1 dB) and an optional compressor
    private void MasterStage(int B)
    {
        float target = Math.Clamp(MasterLowpass, 10f, 22000f);
        float k = 1f - MathF.Exp(-B / (SampleRate * Math.Max(1e-4f, MasterLowpassTime)));
        _mlpCut = MathF.Exp(MathF.Log(_mlpCut) + (MathF.Log(target) - MathF.Log(_mlpCut)) * k);
        if (_mlpCut < 19900f)
        {
            float f = Math.Min(_mlpCut, SampleRate * 0.49f), w0 = 2 * MathF.PI * f / SampleRate, cs = MathF.Cos(w0);
            float alpha = MathF.Sin(w0) / (2 * MathF.Pow(10f, 1f / 20f));
            float a0 = 1 + alpha, b0 = (1 - cs) / 2 / a0, b1 = (1 - cs) / a0, b2 = b0, a1 = -2 * cs / a0, a2 = (1 - alpha) / a0;
            for (int i = 0; i < B; i++)
            {
                float x = _outL[i], y = b0 * x + b1 * _mlpX1L + b2 * _mlpX2L - a1 * _mlpY1L - a2 * _mlpY2L;
                _mlpX2L = _mlpX1L;
                _mlpX1L = x;
                _mlpY2L = _mlpY1L;
                _mlpY1L = y;
                _outL[i] = y;
                x = _outR[i];
                y = b0 * x + b1 * _mlpX1R + b2 * _mlpX2R - a1 * _mlpY1R - a2 * _mlpY2R;
                _mlpX2R = _mlpX1R;
                _mlpX1R = x;
                _mlpY2R = _mlpY1R;
                _mlpY1R = y;
                _outR[i] = y;
            }
        }
        else
        {
            _mlpX1L = _outL[B - 1];
            _mlpX2L = B > 1 ? _outL[B - 2] : 0;
            _mlpY1L = _mlpX1L;
            _mlpY2L = _mlpX2L;
            _mlpX1R = _outR[B - 1];
            _mlpX2R = B > 1 ? _outR[B - 2] : 0;
            _mlpY1R = _mlpX1R;
            _mlpY2R = _mlpX2R;
        }
        var comp = MasterCompressor;
        if (comp != null && comp.Enabled)
        {
            for (int i = 0; i < B; i++)
            {
                _mixIl[i * 2] = _outL[i];
                _mixIl[i * 2 + 1] = _outR[i];
            }
            comp.Process(_mixIl.AsSpan(0, B * 2), 2, SampleRate);
            for (int i = 0; i < B; i++)
            {
                _outL[i] = _mixIl[i * 2];
                _outR[i] = _mixIl[i * 2 + 1];
            }
        }
        var shaper = MasterShaper;   // [wyrdmark-audio] the master soft clip (Web Audio WaveShaperNode)
        if (shaper != null && shaper.Enabled)
        {
            shaper.Process(_outL, B, 0);
            shaper.Process(_outR, B, 1);
        }
    }

    private void Retire(int index)
    {
        var v = _active[index];
        _active.RemoveAt(index);
        if (v.Dec != null)
        {
            v.Enc!.Return(v.Dec);
            v.Dec = null;
            v.Enc = null;
        }   // [malleus-memdiet]
        v.Active = false;
        v.Finished = true;
        lock (_lock)
            _free.Push(v);
    }

    /// <summary>Resample the clip into <see cref="_src"/> (and <see cref="_srcR"/> for stereo; cubic Hermite) from
    /// <paramref name="startOff"/> on, or render a procedural source; true when a one-shot ran out.</summary>
    private bool ReadSource(Voice v, float step, int startOff, bool stereo)
    {
        if (startOff > 0)
        {
            Array.Clear(_src, 0, startOff);
            Array.Clear(_srcR, 0, startOff);
        }
        if (v.Clip.Source is { } src)   // [malleus-sound] procedural voice, at the mixer's rate
        {
            bool alive = src.Render(_src.AsSpan(startOff, BlockFrames - startOff), _srcR.AsSpan(startOff, BlockFrames - startOff), SampleRate);
            return !alive;
        }
        if (v.Enc != null)
            return ReadEncoded(v, v.Enc, step, startOff, stereo);   // [malleus-memdiet]
        var x = v.Clip.Samples;
        var xr = v.Clip.Right;
        int n = x.Length;
        double pos = v.Pos;
        bool ended = false;
        for (int i = startOff; i < BlockFrames; i++)
        {
            if (!v.Loop && pos >= n)
            {
                _src[i] = 0;
                if (stereo)
                    _srcR[i] = 0;
                ended = true;
                continue;
            }
            if (v.Loop && pos >= n)
                pos -= n;
            int i0 = (int)pos;
            float t = (float)(pos - i0);
            float xm1 = At(x, i0 - 1, v.Loop), x0 = At(x, i0, v.Loop), x1 = At(x, i0 + 1, v.Loop), x2 = At(x, i0 + 2, v.Loop);
            float c1 = 0.5f * (x1 - xm1), c2 = xm1 - 2.5f * x0 + 2f * x1 - 0.5f * x2, c3 = 0.5f * (x2 - xm1) + 1.5f * (x0 - x1);
            _src[i] = ((c3 * t + c2) * t + c1) * t + x0;
            if (stereo && xr != null)
            {
                xm1 = At(xr, i0 - 1, v.Loop);
                x0 = At(xr, i0, v.Loop);
                x1 = At(xr, i0 + 1, v.Loop);
                x2 = At(xr, i0 + 2, v.Loop);
                c1 = 0.5f * (x1 - xm1);
                c2 = xm1 - 2.5f * x0 + 2f * x1 - 0.5f * x2;
                c3 = 0.5f * (x2 - xm1) + 1.5f * (x0 - x1);
                _srcR[i] = ((c3 * t + c2) * t + c1) * t + x0;
            }
            pos += step;
        }
        v.Pos = pos;
        return ended && !v.Loop;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float At(float[] x, int i, bool loop)
    {
        if ((uint)i < (uint)x.Length)
            return x[i];
        if (!loop || x.Length == 0)
            return 0;
        i %= x.Length;
        if (i < 0)
            i += x.Length;
        return x[i];
    }

    /// <summary>[malleus-memdiet] <see cref="ReadSource"/> for an encoded clip: the same resampling, reading samples through the
    /// voice's decode window (<see cref="EAt"/>) — the same values a float clip of the whole decode holds.</summary>
    private bool ReadEncoded(Voice v, EncodedClip e, float step, int startOff, bool stereo)
    {
        int n = e.Frames;
        double pos = v.Pos;
        bool ended = false, loop = v.Loop, two = stereo && e.Channels > 1;
        // the block's whole read range inside the clip, away from its kept edges (no wrap, no end): the window covers it and the
        // loop below is ReadSource's on the window's arrays
        double last = pos + (double)step * (BlockFrames - 1 - startOff);
        if (step >= 0 && pos >= EncodedClip.Edge + 1 && last + 3 < n - EncodedClip.Edge)
        {
            long lo = (long)pos - 1, hi = (long)last + 2;
            Cover(v, e, lo, hi);
            var xl = v.WinL;
            var xr = v.WinR;
            long w0 = v.W0;
            for (int i = startOff; i < BlockFrames; i++)
            {
                int i0 = (int)pos;
                float t = (float)(pos - i0);
                int k = (int)(i0 - w0);
                float xm1 = xl[k - 1], x0 = xl[k], x1 = xl[k + 1], x2 = xl[k + 2];
                float c1 = 0.5f * (x1 - xm1), c2 = xm1 - 2.5f * x0 + 2f * x1 - 0.5f * x2, c3 = 0.5f * (x2 - xm1) + 1.5f * (x0 - x1);
                _src[i] = ((c3 * t + c2) * t + c1) * t + x0;
                if (two)
                {
                    xm1 = xr[k - 1];
                    x0 = xr[k];
                    x1 = xr[k + 1];
                    x2 = xr[k + 2];
                    c1 = 0.5f * (x1 - xm1);
                    c2 = xm1 - 2.5f * x0 + 2f * x1 - 0.5f * x2;
                    c3 = 0.5f * (x2 - xm1) + 1.5f * (x0 - x1);
                    _srcR[i] = ((c3 * t + c2) * t + c1) * t + x0;
                }
                pos += step;
            }
            v.Pos = pos;
            return false;
        }
        for (int i = startOff; i < BlockFrames; i++)
        {
            if (!loop && pos >= n)
            {
                _src[i] = 0;
                if (stereo)
                    _srcR[i] = 0;
                ended = true;
                continue;
            }
            if (loop && pos >= n)
                pos -= n;
            int i0 = (int)pos;
            float t = (float)(pos - i0);
            float xm1 = EAt(v, e, i0 - 1, loop, false), x0 = EAt(v, e, i0, loop, false), x1 = EAt(v, e, i0 + 1, loop, false), x2 = EAt(v, e, i0 + 2, loop, false);
            float c1 = 0.5f * (x1 - xm1), c2 = xm1 - 2.5f * x0 + 2f * x1 - 0.5f * x2, c3 = 0.5f * (x2 - xm1) + 1.5f * (x0 - x1);
            _src[i] = ((c3 * t + c2) * t + c1) * t + x0;
            if (two)
            {
                xm1 = EAt(v, e, i0 - 1, loop, true);
                x0 = EAt(v, e, i0, loop, true);
                x1 = EAt(v, e, i0 + 1, loop, true);
                x2 = EAt(v, e, i0 + 2, loop, true);
                c1 = 0.5f * (x1 - xm1);
                c2 = xm1 - 2.5f * x0 + 2f * x1 - 0.5f * x2;
                c3 = 0.5f * (x2 - xm1) + 1.5f * (x0 - x1);
                _srcR[i] = ((c3 * t + c2) * t + c1) * t + x0;
            }
            pos += step;
        }
        v.Pos = pos;
        return ended && !loop;
    }

    /// <summary>[malleus-memdiet] Sample <paramref name="i"/> of an encoded clip, as <see cref="At"/> reads a float clip (out of
    /// range: 0, or wrapped for a loop): the kept edges, else the voice's window, decoding forward (or re-entering through a
    /// sample-exact seek after a jump) when the window does not hold it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float EAt(Voice v, EncodedClip e, int i, bool loop, bool right)
    {
        int n = e.Frames;
        if ((uint)i >= (uint)n)
        {
            if (!loop || n == 0)
                return 0;
            i %= n;
            if (i < 0)
                i += n;
        }
        if (i < EncodedClip.Edge)
            return right ? e.HeadR[i] : e.HeadL[i];
        int te = i - (n - EncodedClip.Edge);
        if (te >= 0)
            return right ? e.TailR[te] : e.TailL[te];
        long k = i - v.W0;
        if ((ulong)k >= (ulong)v.WLen)
        {
            Fill(v, e, i);
            k = i - v.W0;
        }
        return right ? v.WinR[k] : v.WinL[k];
    }

    /// <summary>[malleus-memdiet] Make the window hold samples <paramref name="lo"/> … <paramref name="hi"/> (a block's read range,
    /// a few hundred samples): decode forward, dropping what lies before <paramref name="lo"/> when the window fills, or seek to
    /// just before <paramref name="lo"/> after a jump.</summary>
    private static void Cover(Voice v, EncodedClip e, long lo, long hi)
    {
        if (lo >= v.W0 && hi < v.W0 + v.WLen)
            return;
        var d = v.Dec!;
        long end = v.W0 + v.WLen;
        if (v.DecNext != end || lo < v.W0 || lo >= end + WinCap / 2)
        {
            long s = Math.Max(0, lo - 4);
            d.Seek(s);
            v.W0 = s;
            v.WLen = 0;
            v.DecNext = s;
        }
        while (hi >= v.W0 + v.WLen)
        {
            if (v.WLen > WinCap - 1152)
            {
                int drop = (int)Math.Min(v.WLen, Math.Max(0, lo - 4 - v.W0)), keep = v.WLen - drop;
                Array.Copy(v.WinL, drop, v.WinL, 0, keep);
                if (e.Channels > 1)
                    Array.Copy(v.WinR, drop, v.WinR, 0, keep);
                v.W0 += drop;
                v.WLen = keep;
            }
            Decode(v, e, WinCap - v.WLen);
        }
    }

    /// <summary>[malleus-memdiet] Append up to <paramref name="room"/> decoded samples to the window.</summary>
    private static void Decode(Voice v, EncodedClip e, int room)
    {
        var d = v.Dec!;
        int got = d.ReadPlanar(v.WinL.AsSpan(v.WLen, room), e.Channels > 1 ? v.WinR.AsSpan(v.WLen, room) : Span<float>.Empty);
        if (got == 0)
        {   // (past the decoder's end: cannot happen below Frames; keep reads defined)
            Array.Clear(v.WinL, v.WLen, room);
            if (e.Channels > 1)
                Array.Clear(v.WinR, v.WLen, room);
            got = room;
        }
        else if (e.ClampUnit)
        {
            EncodedClip.Clamp(v.WinL.AsSpan(v.WLen, got));
            if (e.Channels > 1)
                EncodedClip.Clamp(v.WinR.AsSpan(v.WLen, got));
        }
        v.WLen += got;
        v.DecNext += got;
    }

    /// <summary>[malleus-memdiet] Make the window hold sample <paramref name="i"/>: decode forward from the decoder's position when
    /// <paramref name="i"/> is just ahead of the window (keeping a few samples behind it for the resampler), else seek to just
    /// before it (sample-exact: the decoder restarts early enough to be bit-identical to a sequential decode).</summary>
    private static void Fill(Voice v, EncodedClip e, int i)
    {
        var d = v.Dec!;
        long end = v.W0 + v.WLen;
        if (v.DecNext != end || i < v.W0 || i >= end + WinCap / 2)
        {
            long s = Math.Max(0, i - 4);
            d.Seek(s);
            v.W0 = s;
            v.WLen = 0;
            v.DecNext = s;
        }
        while (i >= v.W0 + v.WLen)
        {
            if (v.WLen > WinCap - 1152)
            {
                // slide: keep the last 8 samples (the resampler reads one behind the position)
                int keep = Math.Min(8, v.WLen), drop = v.WLen - keep;
                Array.Copy(v.WinL, drop, v.WinL, 0, keep);
                if (e.Channels > 1)
                    Array.Copy(v.WinR, drop, v.WinR, 0, keep);
                v.W0 += drop;
                v.WLen = keep;
            }
            Decode(v, e, WinCap - v.WLen);
        }
    }

    // ── frequency-domain HRTF ───────────────────────────────────────────────────────────────
    // Overlap-save with N = 2·block: the HRIRs (≤ N − block + 1 taps) of both ears go into one complex spectrum,
    // G = FFT(hL + i·hR), so one forward FFT of the voice's block and one inverse FFT of G·X give both ears
    // (Re = left, Im = right). The interaural delays (pure delays commute with the filters) run afterwards on two
    // fractional delay lines. A direction change computes the new G and crossfades the two inverse transforms over
    // the block.
    private readonly int _fftN;
    private readonly Fft _fft;
    private readonly float[] _hl, _hr, _xr, _xi, _yr, _yi, _y2r, _y2i, _er, _ei;

    private void FilterSpectrum(float az, float el, float[] gr, float[] gi, out float dl, out float dr)
    {
        Array.Clear(_hl);
        Array.Clear(_hr);
        Hrtf.Sample(az, el, _hl.AsSpan(0, Hrtf.Taps), _hr.AsSpan(0, Hrtf.Taps), out dl, out dr);
        _fft.Forward(_hl, _hr, gr, gi);
    }

    private void RenderHrtf(Voice v, bool moved, float dl0, float dl1, float dr0, float dr1, float spread, float[] dstL, float[] dstR)
    {
        const int B = BlockFrames;
        int n = _fftN;
        var frame = v.Frame;
        Array.Copy(frame, B, frame, 0, n - B);
        Array.Copy(_mono, 0, frame, n - B, B);
        Array.Clear(_ei);
        _fft.Forward(frame, _ei, _xr, _xi);
        Multiply(_xr, _xi, v.Gr, v.Gi, _er, _ei, n);
        _fft.Inverse(_er, _ei, _yr, _yi);
        if (moved)
        {
            Array.Clear(_ei);
            Multiply(_xr, _xi, v.Gnr, v.Gni, _er, _ei, n);
            _fft.Inverse(_er, _ei, _y2r, _y2i);
            for (int i = 0; i < B; i++)
            {
                float t = (i + 1) / (float)B;
                int k = n - B + i;
                _yr[k] += (_y2r[k] - _yr[k]) * t;
                _yi[k] += (_y2i[k] - _yi[k]) * t;
            }
        }
        // spread: toward the dry centred image
        if (spread > 0)
            for (int i = 0; i < B; i++)
            {
                int k = n - B + i;
                float c = _mono[i] * 0.7071f;
                _yr[k] = _yr[k] * (1 - spread) + c * spread;
                _yi[k] = _yi[k] * (1 - spread) + c * spread;
            }
        // interaural delays: write the filtered ears, read each at its (ramped) fractional delay
        int w0 = v.DelayW;
        for (int i = 0; i < B; i++)
        {
            v.Delay[(w0 + i) & 1023] = _yr[n - B + i];
            v.DelayR2[(w0 + i) & 1023] = _yi[n - B + i];
        }
        v.DelayW = (w0 + B) & 1023;
        ReadDelayed(v.Delay, w0, dl0, dl1, dstL);
        ReadDelayed(v.DelayR2, w0, dr0, dr1, dstR);
    }

    /// <summary>[malleus-sound] HRTF for a stereo voice: the left channel through the left ear's filter, the right through the
    /// right's (Blink's HRTFPanner with a stereo input). One FFT of (xL + i·xR) gives both input spectra, the packed HRIR
    /// spectrum G = FFT(hL + i·hR) both ear filters; Y = XL·HL + i·XR·HR, and one inverse FFT returns yL + i·yR.</summary>
    private void RenderHrtfStereo(Voice v, bool moved, float dl0, float dl1, float dr0, float dr1, float spread, float[] dstL, float[] dstR)
    {
        const int B = BlockFrames;
        int n = _fftN;
        var fl = v.Frame;
        var fr = v.FrameR;
        Array.Copy(fl, B, fl, 0, n - B);
        Array.Copy(_mono, 0, fl, n - B, B);
        Array.Copy(fr, B, fr, 0, n - B);
        Array.Copy(_monoR, 0, fr, n - B, B);
        _fft.Forward(fl, fr, _xr, _xi);
        StereoFilter(_xr, _xi, v.Gr, v.Gi, _er, _ei, n);
        _fft.Inverse(_er, _ei, _yr, _yi);
        if (moved)
        {
            StereoFilter(_xr, _xi, v.Gnr, v.Gni, _er, _ei, n);
            _fft.Inverse(_er, _ei, _y2r, _y2i);
            for (int i = 0; i < B; i++)
            {
                float t = (i + 1) / (float)B;
                int k = n - B + i;
                _yr[k] += (_y2r[k] - _yr[k]) * t;
                _yi[k] += (_y2i[k] - _yi[k]) * t;
            }
        }
        if (spread > 0)
            for (int i = 0; i < B; i++)
            {
                int k = n - B + i;
                _yr[k] = _yr[k] * (1 - spread) + _mono[i] * spread;
                _yi[k] = _yi[k] * (1 - spread) + _monoR[i] * spread;
            }
        int w0 = v.DelayW;
        for (int i = 0; i < B; i++)
        {
            v.Delay[(w0 + i) & 1023] = _yr[n - B + i];
            v.DelayR2[(w0 + i) & 1023] = _yi[n - B + i];
        }
        v.DelayW = (w0 + B) & 1023;
        ReadDelayed(v.Delay, w0, dl0, dl1, dstL);
        ReadDelayed(v.DelayR2, w0, dr0, dr1, dstR);
    }

    /// <summary>Y = XL·HL + i·XR·HR from the packed spectra Z = FFT(xL + i·xR) and G = FFT(hL + i·hR) (k and −k unpacked).</summary>
    private static void StereoFilter(float[] zr, float[] zi, float[] gr, float[] gi, float[] yr, float[] yi, int n)
    {
        for (int k = 0; k < n; k++)
        {
            int m = (n - k) & (n - 1);
            // XL = (Z[k] + conj Z[m]) / 2 ; XR = (Z[k] − conj Z[m]) / 2i ; same for H from G
            float xlr = 0.5f * (zr[k] + zr[m]), xli = 0.5f * (zi[k] - zi[m]);
            float xrr = 0.5f * (zi[k] + zi[m]), xri = -0.5f * (zr[k] - zr[m]);
            float hlr = 0.5f * (gr[k] + gr[m]), hli = 0.5f * (gi[k] - gi[m]);
            float hrr = 0.5f * (gi[k] + gi[m]), hri = -0.5f * (gr[k] - gr[m]);
            float alr = xlr * hlr - xli * hli, ali = xlr * hli + xli * hlr;   // XL·HL
            float arr = xrr * hrr - xri * hri, ari = xrr * hri + xri * hrr;   // XR·HR
            yr[k] = alr - ari;
            yi[k] = ali + arr;                              // + i·(XR·HR)
        }
    }

    private static void Multiply(float[] ar, float[] ai, float[] br, float[] bi, float[] or, float[] oi, int n)
    {
        int i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            int vw = Vector<float>.Count;
            for (; i + vw <= n; i += vw)
            {
                var a = new Vector<float>(ar, i);
                var b = new Vector<float>(ai, i);
                var c = new Vector<float>(br, i);
                var d = new Vector<float>(bi, i);
                Vector.FusedMultiplyAdd(-b, d, a * c).CopyTo(or, i);
                Vector.FusedMultiplyAdd(b, c, a * d).CopyTo(oi, i);
            }
        }
        for (; i < n; i++)
        {
            float a = ar[i], b = ai[i], c = br[i], d = bi[i];
            or[i] = MathF.FusedMultiplyAdd(-b, d, a * c);
            oi[i] = MathF.FusedMultiplyAdd(b, c, a * d);
        }
    }

    /// <summary>Add <paramref name="line"/> read at a delay ramping d0 → d1 (+1 sample, 4-point Lagrange) into dst.</summary>
    private static void ReadDelayed(float[] line, int w0, float d0, float d1, float[] dst)
    {
        const int B = BlockFrames;
        for (int i = 0; i < B; i++)
        {
            float d = d0 + (d1 - d0) * (i + 1) / B + 1f;
            float rp = w0 + i - d;
            int ri = (int)MathF.Floor(rp);
            float t = rp - ri;
            float ym1 = line[(ri - 1) & 1023], y0 = line[ri & 1023], y1 = line[(ri + 1) & 1023], y2 = line[(ri + 2) & 1023];
            float c0 = -t * (t - 1) * (t - 2) / 6f, c1 = (t + 1) * (t - 1) * (t - 2) / 2f, c2 = -(t + 1) * t * (t - 2) / 2f, c3 = (t + 1) * t * (t - 1) / 6f;
            dst[i] += c0 * ym1 + c1 * y0 + c2 * y1 + c3 * y2;
        }
    }

    private float OnePole(float cut) => 1f - MathF.Exp(-2f * MathF.PI * cut / SampleRate);

    private void SetBiquad(Voice v, float cut, float q = 0.7071f)
    {
        // RBJ low-pass, Q = q ([malleus-sound]; 0.7071 before)
        double w = 2 * Math.PI * Math.Min(cut, SampleRate * 0.45) / SampleRate, cs = Math.Cos(w), sn = Math.Sin(w), alpha = sn / (2 * q);
        double a0 = 1 + alpha;
        v.Bb0 = (float)((1 - cs) / 2 / a0);
        v.Bb1 = (float)((1 - cs) / a0);
        v.Bb2 = v.Bb0;
        v.Ba1 = (float)(-2 * cs / a0);
        v.Ba2 = (float)((1 - alpha) / a0);
    }

    private static void Biquad(Voice v, float[] x)
    {
        float x1 = v.B1x1, x2 = v.B1x2, y1 = v.B1y1, y2 = v.B1y2;
        for (int i = 0; i < BlockFrames; i++)
        {
            float xi = x[i];
            float yi = v.Bb0 * xi + v.Bb1 * x1 + v.Bb2 * x2 - v.Ba1 * y1 - v.Ba2 * y2;
            x2 = x1;
            x1 = xi;
            y2 = y1;
            y1 = yi;
            x[i] = yi;
        }
        v.B1x1 = x1;
        v.B1x2 = x2;
        v.B1y1 = y1;
        v.B1y2 = y2;
    }
    private static void BiquadR(Voice v, float[] x)   // [malleus-sound] the right channel of a stereo voice
    {
        float x1 = v.B1x1R, x2 = v.B1x2R, y1 = v.B1y1R, y2 = v.B1y2R;
        for (int i = 0; i < BlockFrames; i++)
        {
            float xi = x[i];
            float yi = v.Bb0 * xi + v.Bb1 * x1 + v.Bb2 * x2 - v.Ba1 * y1 - v.Ba2 * y2;
            x2 = x1;
            x1 = xi;
            y2 = y1;
            y1 = yi;
            x[i] = yi;
        }
        v.B1x1R = x1;
        v.B1x2R = x2;
        v.B1y1R = y1;
        v.B1y2R = y2;
    }

    private static float DistanceGain(in SpatialSettings s, float d)
    {
        float r = Math.Max(1e-4f, s.ReferenceDistance), max = Math.Max(r, s.MaxDistance);
        float g = s.Distance switch
        {
            SpatialDistanceModel.None => 1f,
            SpatialDistanceModel.Linear => 1f - Math.Min(s.Rolloff, 1f) * (Math.Clamp(d, r, max) - r) / Math.Max(1e-4f, max - r),
            SpatialDistanceModel.Exponential => MathF.Pow(Math.Max(d, r) / r, -s.Rolloff),
            _ => r / (r + s.Rolloff * (Math.Max(d, r) - r)),
        };
        if (s.FarFade > 0)
        {
            float start = max * (1 - s.FarFade);
            if (d >= max)
                g = 0;
            else if (d > start)
            {
                float u = (d - start) / (max - start);
                g *= 1 - u * u * (3 - 2 * u);
            }
        }
        return Math.Max(0, g);
    }

    /// <summary>Cone gain; <paramref name="outside"/> = 0 inside the inner cone … 1 beyond the outer.</summary>
    private static float ConeGain(in SpatialSettings s, Vector3 forward, Vector3 toListener, out float outside)
    {
        outside = 0;
        if (s.ConeInner >= 360 && s.ConeOuter >= 360)
            return 1f;
        float c = Vector3.Dot(SafeNormalize(forward, -Vector3.UnitZ), toListener);
        float angle = MathF.Acos(Math.Clamp(c, -1f, 1f)) * 180f / MathF.PI;
        float inner = s.ConeInner / 2, outer = Math.Max(inner, s.ConeOuter / 2);
        if (angle <= inner)
            return 1f;
        if (angle >= outer)
        {
            outside = 1;
            return s.ConeOuterGain;
        }
        float x = (angle - inner) / Math.Max(1e-4f, outer - inner);
        outside = x;
        return 1 - x + s.ConeOuterGain * x;
    }

    private static void EqualPower(float az, out float l, out float r)
    {
        float a = az;
        if (a < -90)
            a = -180 - a;
        else if (a > 90)
            a = 180 - a;
        float p = (a + 90) / 180f;
        l = MathF.Cos(MathF.PI / 2 * p);
        r = MathF.Sin(MathF.PI / 2 * p);
    }

    private static Vector3 SafeNormalize(Vector3 v, Vector3 fallback)
    {
        float l = v.Length();
        return l > 1e-6f ? v / l : fallback;
    }
    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    // ── live sink: render thread + ring + OpenAL Soft callback source ──────────────────────

    private void StartSink()
    {
        var al = AudioManager.WebAudioAL;
        if (al != null && AlExt.CallbackBuffers)
        {
            al.GetError();
            _alBuffer = al.GenBuffer();
            lock (_sinks)
            {
                for (_slot = 1; _slot < _sinks.Length && _sinks[_slot] != null; _slot++)
                {
                }
                if (_slot < _sinks.Length)
                    _sinks[_slot] = this;
            }
            AlExt.BufferCallback(_alBuffer, AlExt.AL_FORMAT_STEREO_FLOAT32, SampleRate, &Fill, (void*)(nint)_slot);
            if (al.GetError() == AudioError.NoError)
            {
                _alSource = al.GenSource();
                al.SetSourceProperty(_alSource, SourceInteger.Buffer, (int)_alBuffer);
                al.SetSourceProperty(_alSource, SourceBoolean.SourceRelative, true);
                al.SetSourceProperty(_alSource, SourceVector3.Position, 0f, 0f, 0f);
                al.SetSourceProperty(_alSource, SourceFloat.RolloffFactor, 0f);
                if (AlExt.DirectChannels && AlExt.Sourcei != null)
                    AlExt.Sourcei(_alSource, AlExt.AL_DIRECT_CHANNELS_SOFT, 1);
                _sink = "OpenAL callback source";
            }
            else
                _sink = "null (callback buffer refused)";
        }
        else
            _sink = al == null ? "null (no audio device)" : "null (no AL_SOFT_callback_buffer)";
        if (_alSource != 0 && AudioManager.IsLoopback)
        {
            // loopback device (tests, captures): the device's render call pulls blocks inside the callback — no thread,
            // so a capture is deterministic and never underruns
            _pull = true;
            _sink += " (loopback, rendered on pull)";
            try
            {
                al!.SourcePlay(_alSource);
            }
            catch { }
            return;
        }
        _run = true;
        _thread = new Thread(ThreadMain) { IsBackground = true, Name = "bdv spatial mixer", Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    private void ThreadMain()
    {
        var clock = Stopwatch.StartNew();
        bool playing = false;
        while (_run)
        {
            long buffered = Volatile.Read(ref _written) - Volatile.Read(ref _read);
            if (_alSource == 0)
            {
                // null sink: consume at wall-clock pace
                long due = (long)(clock.Elapsed.TotalSeconds * SampleRate);
                if (due > Volatile.Read(ref _read))
                    Volatile.Write(ref _read, Math.Min(Volatile.Read(ref _written), due));
            }
            if (buffered + BlockFrames <= _targetFrames)
            {
                ProduceBlock();
                continue;
            }
            if (!playing && _alSource != 0)
            {
                try
                {
                    AudioManager.WebAudioAL?.SourcePlay(_alSource);
                }
                catch { }
                playing = true;
            }
            Thread.Sleep(1);
        }
    }

    /// <summary>Render one block into the ring.</summary>
    private void ProduceBlock()
    {
        RenderBlock();
        long w = _written;
        int pos = (int)(w % _ringFrames);
        bool mute = AudioManager.SpeakersMuted;   // [malleus-sound] the speakers get silence; the mix, meters and tap above are untouched
        for (int i = 0; i < BlockFrames; i++)
        {
            int q = ((pos + i) % _ringFrames) * 2;
            if (mute)
            {
                _ring[q] = 0;
                _ring[q + 1] = 0;
            }
            else
            {
                _ring[q] = _outL[i];
                _ring[q + 1] = _outR[i];
            }
        }
        Volatile.Write(ref _written, w + BlockFrames);
    }

    private bool _pull;

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int Fill(void* user, void* data, int bytes)
    {
        int slot = (int)(nint)user;
        var m = slot > 0 && slot < _sinks.Length ? _sinks[slot] : null;
        var outp = (float*)data;
        int frames = bytes / 8;
        if (m == null)
        {
            new Span<byte>(data, bytes).Clear();
            return bytes;
        }
        if (m._pull)
        while (Volatile.Read(ref m._written) - m._read < frames)
            m.ProduceBlock();
        long avail = Volatile.Read(ref m._written) - Volatile.Read(ref m._read);
        int n = (int)Math.Min(avail, frames);
        long r = m._read;
        for (int i = 0; i < n; i++)
        {
            int q = (int)((r + i) % m._ringFrames) * 2;
            outp[i * 2] = m._ring[q];
            outp[i * 2 + 1] = m._ring[q + 1];
        }
        if (n < frames)
        {
            new Span<float>(outp + n * 2, (frames - n) * 2).Clear();
            m._underruns++;
        }
        Volatile.Write(ref m._read, r + n);
        return bytes;
    }

    public void Dispose()
    {
        _run = false;
        _thread?.Join(500);
        var al = AudioManager.WebAudioAL;
        if (al != null && _alSource != 0)
        {
            try
            {
                al.SourceStop(_alSource);
                al.DeleteSource(_alSource);
                al.DeleteBuffer(_alBuffer);
            }
            catch { }
        }
        _alSource = 0;
        lock (_sinks)
        if (_slot > 0 && _slot < _sinks.Length && _sinks[_slot] == this)
            _sinks[_slot] = null;
        if (ReferenceEquals(_shared, this))
            _shared = null;
    }
}
