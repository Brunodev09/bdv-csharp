using System.Diagnostics;
using System.Numerics;
using Silk.NET.OpenAL;

namespace BdvEngine;

/// <summary>Mixer buses. Each has its own volume on <see cref="AudioManager"/>.</summary>
public enum AudioChannel
{
    Sfx,
    Music,
    /// <summary>Beds and room tone — what <see cref="AmbientBed"/> plays on.</summary>
    Ambience,
    /// <summary>Interface clicks: never muffled, never reverberated.</summary>
    Ui,
}

/// <summary>Which voice gives way when <see cref="AudioManager.MaxVoices"/> are all busy. Lower
/// <c>Priority</c> always goes first; this breaks ties within a priority.</summary>
public enum VoiceSteal
{
    Quietest, Oldest
}

/// <summary>Options for a sound played flat (not positioned): UI, music, narration.</summary>
public struct PlayOptions
{
    public float Volume = 1f;
    public bool Loop;
    /// <summary>Pitch (and speed) multiplier.</summary>
    public float Rate = 1f;
    /// <summary>-1 left … +1 right; null is centre.</summary>
    public float? Pan;
    public AudioChannel Channel;
    /// <summary>Random ± fraction applied to the pitch on each play (0.06 = ±6%). The cheapest
    /// cure for the machine-gun effect of one sample played over and over.</summary>
    public float PitchVariation;
    /// <summary>Random ± fraction applied to the volume on each play.</summary>
    public float VolumeVariation;
    /// <summary>Higher wins when voices run out. Default 0.</summary>
    public int Priority;
    /// <summary>Seconds to fade in from silence.</summary>
    public float FadeIn;
    /// <summary>Reverb send 0..1; negative uses the channel default (Sfx/Ambience 1, Music/Ui 0).</summary>
    public float ReverbSend = -1f;
    /// <summary>Seconds into the clip to start from (WebAudio <c>start(when, offset)</c>); loops wrap.
    /// A one-shot whose offset is past its end doesn't play.</summary>
    public float Offset;
    /// <summary>Start at a random point of the clip (a loop at a random phase); overrides <see cref="Offset"/>.</summary>
    public bool RandomOffset;
    /// <summary><see cref="AudioManager.Time"/> to start at (WebAudio <c>when</c>); 0 or a time already
    /// past = now. Sounds given the same StartAt start on the same sample.</summary>
    public double StartAt;
    /// <summary>Per-source filter (WebAudio <c>BiquadFilterNode</c>); null = none. Change it later
    /// with <see cref="AudioHandle.SetFilter"/>.</summary>
    public AudioFilter? Filter;

    public PlayOptions()
    {
    }

    public static PlayOptions Default => new();
}

/// <summary>Options for a sound placed in the world. Unlike <see cref="PlayOptions"/> there is no
/// Pan: panning is derived from where the source sits relative to the listener, which is the whole
/// point of positioning it.</summary>
public struct Play3DOptions
{
    public float Volume = 1f;
    public bool Loop;
    public float Rate = 1f;
    public AudioChannel Channel;
    public Spatial Spatial = Spatial.Default;

    /// <summary>Metres per second, for Doppler. Zero means no pitch shift.</summary>
    public Vector3 Velocity;

    /// <summary>Shortcut for <c>Spatial.ReferenceDistance</c> (0 = use <see cref="Spatial"/>).
    /// The distance at which the sound is at full volume: ~1 for a footstep, ~15 for a waterfall.</summary>
    public float ReferenceDistance;
    /// <summary>Shortcut for <c>Spatial.MaxDistance</c> (0 = use <see cref="Spatial"/>).</summary>
    public float MaxDistance;

    public float PitchVariation;
    public float VolumeVariation;
    public int Priority;
    public float FadeIn;
    /// <summary>Reverb send 0..1; negative uses the channel default.</summary>
    public float ReverbSend = -1f;
    /// <summary>Seconds into the clip to start from; loops wrap. See <see cref="PlayOptions.Offset"/>.</summary>
    public float Offset;
    /// <summary>Start at a random point of the clip; overrides <see cref="Offset"/>.</summary>
    public bool RandomOffset;
    /// <summary><see cref="AudioManager.Time"/> to start at; 0 = now. See <see cref="PlayOptions.StartAt"/>.</summary>
    public double StartAt;
    /// <summary>Per-source filter (distance muffling, a sound behind a wall); null = none.</summary>
    public AudioFilter? Filter;

    public Play3DOptions()
    {
    }

    public static Play3DOptions Default => new();
}

/// <summary>Voice and clip counters, for an overlay or a gate.</summary>
public readonly record struct AudioStats(
    int Voices, int Real, int Virtual, int Clips, long Played, long SkippedInaudible,
    long Stolen, long Rejected, long Throttled);

/// <summary>A loaded clip as <see cref="AudioManager.ListClips"/> reports it (a variation group is one entry).</summary>
public readonly record struct ClipSummary(string Name, double Seconds, int SampleRate, int Channels, string? Path, int Variations);

/// <summary>A loaded clip: an OpenAL buffer plus what voice management needs to know about it.</summary>
internal sealed class ClipInfo
{
    public string Name = "";
    public uint Buffer;
    public int SampleRate, Channels, Frames;
    public float Duration => SampleRate > 0 ? Frames / (float)SampleRate : 0f;
    public int MaxInstances;
    public float MinInterval;
    public double LastStart = double.NegativeInfinity;
    /// <summary>Source file, so the samples can be decoded again if a software voice needs them.</summary>
    public string? Path;
    /// <summary>Samples in managed memory (exact per-source filters); null until needed / not kept.</summary>
    public ClipSamples? Samples;
}

/// <summary>
/// OpenAL-backed mixer: clips from WAV files or from code, flat and positioned playback, voice
/// management, buses, a global muffle and reverb, and generative ambience. Lazy-initialized: the
/// device opens on the first call. With no audio device every API becomes a graceful no-op (Play
/// returns null) — audio never takes a game down.
///
/// <para><b>Voices.</b> At most <see cref="MaxVoices"/> sounds hold a real OpenAL source. When a
/// new sound needs one and none is free, the lowest-<c>Priority</c> voice gives way (ties:
/// <see cref="StealPolicy"/>); if the newcomer is the weakest it is the one dropped. Sounds below
/// <see cref="MinAudibleGain"/> at the listener aren't started at all, and looping sounds go
/// <see cref="AudioHandle.IsVirtual"/> instead of being lost, coming back when they become
/// audible. Per-clip limits (<see cref="ConfigureClip"/>) stop one sound swamping the mix.</para>
///
/// <para><b>Backends.</b> OpenAL Soft is preferred (EFX: real low-pass and reverb); Apple's
/// OpenAL is the fallback (ASA: occlusion and reverb rooms); with neither, the muffle becomes a
/// volume duck and reverb is something you bake into clips with <see cref="Sound.Reverb"/>.
/// <see cref="EffectsBackend"/> says which one you got.</para>
/// </summary>
public static class AudioManager
{
    private static AL? _al;
    private static unsafe Device* _device;
    private static unsafe Context* _context;
    private static ALContext? _alc;
    private static bool _initialized;
    private static bool _failed;
    private static bool _loopback;
    private static unsafe delegate* unmanaged[Cdecl]<Device*, void*, int, void> _renderSamples;
    private static int _loopbackRate;
    private static IAudioFx? _fx;
    private static string _backend = "none";

    private static readonly Dictionary<string, ClipInfo> _clips = new();
    private static readonly Dictionary<string, string[]> _groups = new();
    private static readonly Dictionary<string, int> _groupLast = new();
    private static readonly List<AudioHandle> _active = new();
    private static readonly List<AmbientBed> _beds = new();
    private static AudioHandle? _currentMusic;
    private static readonly SynthRng _rng = new(0x5EED);
    private static long _order;
    private static double _clock;
    private static readonly Stopwatch _wall = Stopwatch.StartNew();
    private static double _lastWall = -1;

    private static long _played, _skipped, _stolen, _rejected, _throttled;

    private static AudioListenerState _listener = AudioListenerState.Default;
    private static float _dopplerFactor = 1f;
    private static float _speedOfSound = 343.3f;

    /// <summary>Where the ears are. Set through <see cref="SetListener"/>.</summary>
    public static AudioListenerState Listener => _listener;

    /// <summary>Let the engine drive the listener from the camera each frame. On by default,
    /// because a camera is the right listener for the overwhelming majority of games. Turn it off
    /// when the ears belong somewhere else — a first-person body while the camera orbits, or a
    /// strategy game where the listener follows the cursor rather than the eye.</summary>
    public static bool AutoListenerFromCamera = true;

    /// <summary>Doppler strength. 0 disables the effect; 1 is physical. Only has any effect on
    /// sources and listeners that have been given a velocity.</summary>
    public static float DopplerFactor
    {
        get => _dopplerFactor;
        set
        {
            _dopplerFactor = MathF.Max(0f, value);
            if (_initialized)
                _al!.DopplerFactor(_dopplerFactor);
        }
    }

    /// <summary>Metres per second, in the same units as your world. Change it with
    /// <see cref="DopplerFactor"/> to exaggerate or suppress the effect.</summary>
    public static float SpeedOfSound
    {
        get => _speedOfSound;
        set
        {
            _speedOfSound = MathF.Max(1f, value);
            if (_initialized)
                _al!.SpeedOfSound(_speedOfSound);
        }
    }

    // ── buses ────────────────────────────────────────────────────────────────

    private static float _masterVolume = 1f, _sfxVolume = 1f, _musicVolume = 1f, _ambienceVolume = 1f, _uiVolume = 1f;

    public static float MasterVolume
    {
        get => _masterVolume; set
        {
            _masterVolume = MathF.Max(0f, value);
            ApplyGains();
        }
    }
    public static float SfxVolume
    {
        get => _sfxVolume; set
        {
            _sfxVolume = MathF.Max(0f, value);
            ApplyGains();
        }
    }
    public static float MusicVolume
    {
        get => _musicVolume; set
        {
            _musicVolume = MathF.Max(0f, value);
            ApplyGains();
        }
    }
    public static float AmbienceVolume
    {
        get => _ambienceVolume; set
        {
            _ambienceVolume = MathF.Max(0f, value);
            ApplyGains();
        }
    }
    public static float UiVolume
    {
        get => _uiVolume; set
        {
            _uiVolume = MathF.Max(0f, value);
            ApplyGains();
        }
    }

    /// <summary>A bus volume by channel — the same values as <see cref="SfxVolume"/> etc.</summary>
    public static float GetBusVolume(AudioChannel channel) => ChannelGain(channel);

    /// <summary>Set a bus volume by channel. Above 1 needs <see cref="MaxSourceGain"/> raised.</summary>
    public static void SetBusVolume(AudioChannel channel, float volume)
    {
        switch (channel)
        {
            case AudioChannel.Music:
                MusicVolume = volume;
                break;
            case AudioChannel.Ambience:
                AmbienceVolume = volume;
                break;
            case AudioChannel.Ui:
                UiVolume = volume;
                break;
            default:
                SfxVolume = volume;
                break;
        }
    }

    // ── gain above 1 ─────────────────────────────────────────────────────────

    private static float _maxSourceGain = 1f, _listenerGain = 1f, _appliedListenerGain = 1f;
    private static bool _listenerGainSet;

    /// <summary>
    /// Ceiling on a source's final gain (instance volume × bus × master). OpenAL clamps it at 1 by
    /// default (AL_MAX_GAIN) — which is why <c>MasterVolume = 2</c> or a bus at 1.5 used to do
    /// nothing; that stays the default. Raise it (e.g. 4 = +12 dB) to let those products go above 1.
    /// On OpenAL Soft this lifts AL_MAX_GAIN per source; elsewhere it's emulated with headroom
    /// (sources scaled down by the ceiling, the listener gain up by it).
    /// </summary>
    public static float MaxSourceGain
    {
        get => _maxSourceGain;
        set
        {
            _maxSourceGain = MathF.Max(1f, value);
            ApplyListenerGain();
            ApplyGains();
        }
    }

    /// <summary>
    /// Gain applied to the whole mix after everything else (OpenAL's listener gain): can exceed 1,
    /// never clamped by AL_MAX_GAIN. The engine only writes it once you set it, so code that set the
    /// listener gain itself keeps working.
    /// </summary>
    public static float ListenerGain
    {
        get => _listenerGain;
        set
        {
            _listenerGain = MathF.Max(0f, value);
            _listenerGainSet = true;
            _appliedListenerGain = float.NaN;
            ApplyListenerGain();
        }
    }

    private static bool GainViaListener => _maxSourceGain > 1f && !AlExt.GainAboveOne;

    private static void ApplyListenerGain()
    {
        if (!_initialized)
            return;
        // Untouched (never set, no headroom emulation): leave the listener gain alone, so code that
        // sets it through OpenAL directly keeps working.
        if (!_listenerGainSet && !GainViaListener && !_speakersMuted && _appliedListenerGain == 1f)
            return;
        float want = _speakersMuted ? 0f : _listenerGain * (GainViaListener ? _maxSourceGain : 1f);   // [malleus-sound] SpeakersMuted
        if (want == _appliedListenerGain)
            return;
        _al!.SetListenerProperty(ListenerFloat.Gain, want);
        _appliedListenerGain = want;
    }

    // ── pan law ──────────────────────────────────────────────────────────────

    private static AudioPanLaw _panLaw = AudioPanLaw.OpenAL;
    private static int _listenerVersion;

    /// <summary>
    /// <see cref="AudioPanLaw.OpenAL"/> (default) or <see cref="AudioPanLaw.WebAudio"/>: equal-power
    /// panning for flat <c>Pan</c> and positioned sounds, unity up-mix for unpanned mono, stereo clips
    /// straight to L/R — the per-channel levels of a WebAudio prototype, without correction tables.
    /// Exact on OpenAL Soft's basic stereo output (the default; see <see cref="PanLawExact"/>).
    /// </summary>
    public static AudioPanLaw PanLaw
    {
        get => _panLaw;
        set
        {
            if (_panLaw == value)
                return;
            _panLaw = value;
            if (!_initialized)
                return;
            foreach (var h in _active)
            if (h.Source != 0 && !h.Stopped)
                ApplyPlacement(h);
        }
    }

    /// <summary>True when the output is OpenAL Soft's basic stereo panning — the case the WebAudio pan
    /// law reproduces exactly (HRTF / UHJ output would colour it).</summary>
    public static bool PanLawExact => AlExt.BasicStereo;

    // ── clock and scheduling ─────────────────────────────────────────────────

    private static int _batchDepth;
    private static readonly List<AudioHandle> _batch = new();
    private static readonly List<AudioHandle> _scheduled = new();

    /// <summary>
    /// The audio clock in seconds — WebAudio's <c>ctx.currentTime</c>: the device's sample clock on
    /// OpenAL Soft (it advances with the samples mixed, so it is exact on the loopback device), the
    /// engine's update clock elsewhere. Use it for <see cref="PlayOptions.StartAt"/>.
    /// </summary>
    public static double Time
    {
        get
        {
            if (_initialized && AlExt.DeviceClock)
                return AlExt.ClockNs() / 1e9;
            return _clock;
        }
    }

    /// <summary>The output sample rate (0 with no device).</summary>
    public static int SampleRate => _initialized ? AlExt.DeviceRate : 0;

    /// <summary>True when <see cref="PlayOptions.StartAt"/> is sample-accurate (OpenAL Soft's
    /// AL_SOFT_source_start_delay); otherwise starts snap to the next update and the clip offset is
    /// advanced by the lateness, so layered loops stay in phase.</summary>
    public static bool SampleAccurateStart => _initialized && AlExt.StartDelay;

    /// <summary>
    /// Start every sound played inside the scope on the same sample (one <c>alSourcePlayv</c>):
    /// <code>using (AudioManager.StartTogether()) { AudioManager.Play("drums"); AudioManager.Play("bass"); }</code>
    /// For a start in the future, give the sounds the same <see cref="PlayOptions.StartAt"/> instead.
    /// </summary>
    public static SyncScope StartTogether()
    {
        _batchDepth++;
        return new SyncScope(true);
    }

    /// <summary>Returned by <see cref="StartTogether"/>; disposing it starts the batch.</summary>
    public readonly struct SyncScope : IDisposable
    {
        private readonly bool _live;
        internal SyncScope(bool live)
        {
            _live = live;
        }
        public void Dispose()
        {
            if (_live)
                EndBatch();
        }
    }

    private static unsafe void EndBatch()
    {
        if (_batchDepth <= 0 || --_batchDepth > 0)
            return;
        int n = 0;
        var ids = stackalloc uint[Math.Max(1, _batch.Count)];
        foreach (var h in _batch)
        {
            if (h.Stopped || h.Source == 0 || !h.Pending)
                continue;
            h.Pending = false;
            ids[n++] = h.Source;
        }
        _batch.Clear();
        if (n == 0 || !_initialized)
            return;
        if (AlExt.SourcePlayv != null)
            AlExt.SourcePlayv(n, ids);
        else
        for (int i = 0; i < n; i++)
            _al!.SourcePlay(ids[i]);
    }

    // ── per-source filters ───────────────────────────────────────────────────

    /// <summary>
    /// Run per-source filters in software (exact WebAudio biquads, through OpenAL Soft callback
    /// buffers) when possible — default true. False forces the EFX approximation (two fixed shelves;
    /// cheaper, approximate). See <see cref="AudioHandle.FilterBackend"/>.
    /// </summary>
    public static bool ExactFilters = true;

    /// <summary>
    /// Keep the samples of clips uploaded with <see cref="LoadPcm"/> in memory so exact per-source
    /// filters can run on them (default false: LoadPcm clips fall back to the EFX approximation).
    /// Clips from WAV files are re-read on demand and <see cref="Load(string, Sound)"/> clips are always
    /// kept, so this only matters for raw PCM.
    /// </summary>
    public static bool RetainPcm;

    // ── master bus ───────────────────────────────────────────────────────────

    private static volatile AudioCompressor? _compressor;
    private static bool _masterBusWarned;

    /// <summary>
    /// Route the final mix through engine DSP before the speakers (needed for <see cref="Compressor"/>
    /// on a live device): the game's sources run on an OpenAL Soft loopback device that a real output
    /// device pulls from. Set before audio starts (first line of the program / sketch). Default off.
    /// </summary>
    public static bool MasterBus;

    /// <summary>True when the live master bus is running (see <see cref="MasterBus"/>).</summary>
    public static bool MasterBusActive => AudioMasterBus.Active;

    /// <summary>Frames the live master bus has pulled so far (diagnostics, tests).</summary>
    public static long MasterBusFrames => AudioMasterBus.FramesRendered;

    /// <summary>
    /// A WebAudio <c>DynamicsCompressorNode</c> on the final mix (null = none, the default). Runs on
    /// the master bus — assigning one before audio starts (or before any clip is loaded) turns the
    /// bus on — and on the loopback test device inside <see cref="RenderMix"/>.
    /// </summary>
    public static AudioCompressor? Compressor
    {
        get => _compressor;
        set
        {
            _compressor = value;
            if (value == null || !_initialized || _loopback || AudioMasterBus.Active)
                return;
            if (_clips.Count == 0 && _active.Count == 0 && PreferOpenALSoft)
            {
                bool want = MasterBus;
                MasterBus = true;
                Shutdown();
                Init();
                MasterBus = want;
            }
            if (!AudioMasterBus.Active && !_masterBusWarned)
            {
                _masterBusWarned = true;
                Console.WriteLine("AudioManager.Compressor: the live mix needs the master bus — set AudioManager.MasterBus = true " +
                                  "(or assign the compressor) before loading clips. Master bus: " + AudioMasterBus.Info);
            }
        }
    }

    /// <summary>Master-bus processing of a rendered stereo block (audio thread or RenderMix).</summary>
    internal static unsafe void ProcessMaster(float* buf, int frames, int sampleRate)
    {
        var c = _compressor;
        c?.Process(buf, frames, 2, sampleRate);
        // the output tap (editor Sound Hall / meters): the last few thousand frames, mono, lock-free
        var tap = _tap;
        int pos = _tapPos;
        for (int i = 0; i < frames; i++)
        {
            tap[pos] = 0.5f * (buf[2 * i] + buf[2 * i + 1]);
            pos = (pos + 1) & (TapSize - 1);
        }
        _tapPos = pos;
        _tapRate = sampleRate;
        Interlocked.Add(ref _tapFrames, frames);
    }

    private const int TapSize = 8192;
    private static readonly float[] _tap = new float[TapSize];
    private static volatile int _tapPos;
    private static int _tapRate;
    private static long _tapFrames;

    /// <summary>The final mix is observable (<see cref="ReadOutput"/>): the live master bus runs, or a loopback device renders.</summary>
    public static bool OutputTapAvailable => AudioMasterBus.Active || _loopback;

    /// <summary>Copy the most recent <paramref name="dst"/>.Length frames of the final mix (mono) — for meters and
    /// analysers. Returns the sample rate (0 when nothing has been mixed through the engine: <see cref="MasterBus"/> off).</summary>
    public static int ReadOutput(Span<float> dst)
    {
        if (Interlocked.Read(ref _tapFrames) == 0)
        {
            dst.Clear();
            return 0;
        }
        int n = Math.Min(dst.Length, TapSize), end = _tapPos;
        for (int i = 0; i < n; i++)
            dst[dst.Length - n + i] = _tap[(end - n + i + TapSize) & (TapSize - 1)];
        if (n < dst.Length)
            dst[..(dst.Length - n)].Clear();
        return _tapRate;
    }

    /// <summary>One line on what this device can do — handy at the top of a sketch's log.</summary>
    public static string Describe()
    {
        Init();
        if (!_initialized)
            return "audio: no device";
        return $"audio: {Backend} | fx {EffectsBackend} | {AlExt.DeviceRate} Hz | start {(AlExt.StartDelay ? "sample-exact" : "per-update")}" +
               $" | filters {(AlExt.CallbackBuffers && ExactFilters ? "exact biquad" : _fx is EfxFx ? "EFX shelves" : _fx is AsaFx ? "ASA occlusion" : "none")}" +
               $" | gain>1 {(AlExt.GainAboveOne ? "AL_MAX_GAIN" : "listener headroom")} | pan law {_panLaw}{(AlExt.BasicStereo ? "" : " (approx)")}" +
               $" | master bus {(AudioMasterBus.Active ? AudioMasterBus.Info : _loopback ? "loopback" : "off")}";
    }

    // ── voices ───────────────────────────────────────────────────────────────

    /// <summary>Real OpenAL sources allowed at once. Past this, quieter / lower-priority sounds
    /// give way. 32 is plenty for a busy scene; the mix gets muddy long before hardware limits.</summary>
    public static int MaxVoices = 32;

    /// <summary>Tie-break among equal-priority voices when stealing.</summary>
    public static VoiceSteal StealPolicy = VoiceSteal.Quietest;

    /// <summary>Predicted gain at the listener (instance volume × distance attenuation, before bus
    /// volumes) below which a one-shot isn't started and a loop goes virtual.</summary>
    public static float MinAudibleGain = 0.01f;

    /// <summary>
    /// Treat a positioned sound farther than its <see cref="Spatial.MaxDistance"/> as inaudible
    /// (default on). OpenAL's clamped inverse model stops attenuating at MaxDistance, so with the
    /// defaults (reference 1, max 100) a sound never drops below 1% however far away it is — every
    /// torch in a dungeon would hold a voice forever. Reading MaxDistance as "audible range" is what
    /// a designer means by it, and what lets distant loops go virtual.
    /// </summary>
    public static bool CullBeyondMaxDistance = true;

    // ── effects ──────────────────────────────────────────────────────────────

    private static float _muffleTarget, _muffle;
    private static ReverbPreset _reverb = ReverbPreset.Generic;
    private static float _reverbMix;

    /// <summary>Which effects backend loaded: <c>EFX (OpenAL Soft)</c>, <c>ASA (Apple OpenAL)</c>
    /// or <c>none</c>. With none, <see cref="Muffle"/> falls back to a volume duck and
    /// <see cref="Reverb"/> does nothing — bake reverb into clips with <see cref="Sound.Reverb"/>.</summary>
    public static string EffectsBackend => _fx?.Name ?? "none";

    /// <summary>The OpenAL implementation in use, e.g. "OpenAL Community 1.1 ALSOFT 1.23.1".</summary>
    public static string Backend => _backend;

    public static bool HasDevice
    {
        get
        {
            Init();
            return _initialized;
        }
    }

    /// <summary>
    /// Global low-pass on the world: 0 = clear, 1 = heavily muffled (underwater, stunned, behind a
    /// thick door). Glides over <see cref="MuffleSeconds"/>. Applies to Sfx and Ambience, and to
    /// Music when <see cref="MuffleMusic"/> is set; never to Ui.
    /// </summary>
    public static float Muffle
    {
        get => _muffleTarget;
        set => _muffleTarget = Math.Clamp(value, 0f, 1f);
    }

    /// <summary>Seconds for <see cref="Muffle"/> to travel the full 0→1 range.</summary>
    public static float MuffleSeconds = 0.25f;
    public static bool MuffleMusic;

    /// <summary>The muffle actually applied right now (it glides toward <see cref="Muffle"/>).</summary>
    public static float CurrentMuffle => _muffle;

    /// <summary>The space everything plays in. Set <see cref="ReverbMix"/> above 0 to hear it.</summary>
    public static ReverbPreset Reverb
    {
        get => _reverb;
        set
        {
            _reverb = value ?? ReverbPreset.Generic;
            _fx?.SetReverb(_reverb, _reverbMix);
            RefreshFx();
        }
    }

    /// <summary>Reverb return level, 0 (dry) … 1.</summary>
    public static float ReverbMix
    {
        get => _reverbMix;
        set
        {
            _reverbMix = Math.Clamp(value, 0f, 1f);
            _fx?.SetReverb(_reverb, _reverbMix);
            RefreshFx();
        }
    }

    /// <summary>True when a reverb is really running on the mix: the backend supports one, it
    /// switched on, and <see cref="ReverbMix"/> is above 0. False with no effects backend — bake
    /// reverb into the clips instead (<see cref="Sound.Reverb"/>).</summary>
    public static bool ReverbActive => _fx?.ReverbActive ?? false;

    public static void SetReverb(ReverbPreset preset, float mix)
    {
        _reverb = preset;
        ReverbMix = mix;
    }

    // ── lifecycle ────────────────────────────────────────────────────────────

    /// <summary>Try OpenAL Soft before the system's OpenAL (default true). OpenAL Soft has EFX
    /// (real filters and reverb) and behaves the same on every platform. On Apple Silicon the
    /// engine's bundled OpenAL Soft native is x64-only, so this falls through to Apple's OpenAL
    /// (ASA reverb and occlusion) unless an arm64 build is present.</summary>
    public static bool PreferOpenALSoft = true;

    /// <summary>Never open a device: every call is the no-device no-op. For servers, CI and
    /// tests that must stay silent. Set before the first audio call (or call
    /// <see cref="Shutdown"/> first).</summary>
    public static bool Disabled;

    /// <summary>[malleus-sound] The speakers get silence while true; nothing else changes: voices start and end on time, the
    /// mixers render, meters and taps read the real mix (so scripted runs that check sound still pass). Unlike
    /// <see cref="Disabled"/> the device stays open, and it can be set at any time (a test run silenced on request).</summary>
    public static bool SpeakersMuted
    {
        get => _speakersMuted;
        set
        {
            if (_speakersMuted == value)
                return;
            _speakersMuted = value;
            if (_initialized)
            {
                _appliedListenerGain = float.NaN;
                ApplyListenerGain();
            }
        }
    }
    private static volatile bool _speakersMuted;

    // ── BdvEngine.WebAudio plumbing (additive): the live AudioContext plays through this device ──
    internal static Action? WebAudioPump;
    internal static Action? WebAudioShutdown;
    internal static AL? WebAudioAL => _initialized ? _al : null;
    /// <summary>The mixer's rate (the loopback rate on the test device), 0 without a device.</summary>
    internal static int WebAudioDeviceRate => !_initialized ? 0 : _loopback ? _loopbackRate : AlExt.DeviceRate;

    public static unsafe void Init()
    {
        if (_initialized || _failed)
            return;
        if (Disabled)
        {
            _failed = true;
            return;
        }
        if ((MasterBus || _compressor != null) && PreferOpenALSoft && TryOpenMasterBus())
            return;
        if (TryOpen(soft: PreferOpenALSoft) || TryOpen(soft: !PreferOpenALSoft))
            return;
        _failed = true;
    }

    /// <summary>The live master bus: a real output device pulling from a loopback device that holds
    /// the game's sources (see <see cref="AudioMasterBus"/>).</summary>
    private static unsafe bool TryOpenMasterBus()
    {
        ALContext? alc = null;
        AL? al = null;
        try
        {
            alc = ALContext.GetApi(true);
            al = AL.GetApi(true);
            if (!AudioMasterBus.OpenOutput(alc, al, out int rate, out bool hrtf))
            {
                al.Dispose();
                alc.Dispose();
                return false;
            }
            var open = (delegate* unmanaged[Cdecl]<byte*, Device*>)alc.GetProcAddress(null, "alcLoopbackOpenDeviceSOFT");
            var render = (delegate* unmanaged[Cdecl]<Device*, void*, int, void>)alc.GetProcAddress(null, "alcRenderSamplesSOFT");
            Device* device = open != null && render != null ? open(null) : null;
            if (device == null)
            {
                AudioMasterBus.Close();
                al.Dispose();
                alc.Dispose();
                return false;
            }
            // Stereo float at the output's rate (no resampling between the two devices); HRTF only if
            // the real device would have used it.
            int* attrs = stackalloc int[] { 0x1990, 0x1501, 0x1991, 0x1406, 0x1007, rate, 0x1992, hrtf ? 1 : 0, 0 };
            var ctx = alc.CreateContext(device, attrs);
            if (ctx == null)
            {
                alc.CloseDevice(device);
                AudioMasterBus.Close();
                al.Dispose();
                alc.Dispose();
                return false;
            }
            if (!AudioMasterBus.Start(device, render))
            {
                alc.MakeContextCurrent(null);
                alc.DestroyContext(ctx);
                alc.CloseDevice(device);
                al.Dispose();
                alc.Dispose();
                return false;
            }
            alc.MakeContextCurrent(ctx);
            _alc = alc;
            _al = al;
            _device = device;
            _context = ctx;
            _renderSamples = render;
            _loopbackRate = rate;
            FinishInit();
            return true;
        }
        catch (Exception e)
        {
            Console.WriteLine($"AudioManager master bus failed, opening the device directly: {e.Message}");
            try
            {
                AudioMasterBus.Close();
                al?.Dispose();
                alc?.Dispose();
            }
            catch { /* best effort */ }
            return false;
        }
    }

    private static unsafe bool TryOpen(bool soft)
    {
        ALContext? alc = null;
        AL? al = null;
        try
        {
            alc = ALContext.GetApi(soft);
            al = AL.GetApi(soft);
            var device = alc.OpenDevice("");
            if (device == null)
            {
                al.Dispose();
                alc.Dispose();
                return false;
            }
            var context = alc.CreateContext(device, null);
            if (context == null)
            {
                alc.CloseDevice(device);
                al.Dispose();
                alc.Dispose();
                return false;
            }
            alc.MakeContextCurrent(context);
            _alc = alc;
            _al = al;
            _device = device;
            _context = context;
            FinishInit();
            return true;
        }
        catch (Exception e)
        {
            if (!soft)
                Console.WriteLine($"AudioManager init failed: {e.Message}");
            try
            {
                al?.Dispose();
                alc?.Dispose();
            }
            catch { /* best effort */ }
            return false;
        }
    }

    private static unsafe void FinishInit()
    {
        _al!.GetError(); // clear

        // Clamped inverse-distance is the model Spatial.GainAt mirrors. Setting it explicitly
        // rather than relying on the AL default is what keeps the prediction honest.
        _al.DistanceModel(DistanceModel.InverseDistanceClamped);
        _al.DopplerFactor(_dopplerFactor);
        _al.SpeedOfSound(_speedOfSound);
        _backend = $"{_al.GetStateProperty(StateString.Vendor)} {_al.GetStateProperty(StateString.Version)}";
        _fx = (IAudioFx?)EfxFx.TryCreate(_al, _alc!, _device) ?? AsaFx.TryCreate(_alc!, _device);
        _fx?.SetReverb(_reverb, _reverbMix);
        AlExt.Load(_al, _alc!, _device, _backend.Contains("ALSOFT", StringComparison.OrdinalIgnoreCase));
        _initialized = true;
        _appliedListenerGain = 1f;   // a fresh context
        ApplyListener();
        if (_listenerGainSet || GainViaListener || _speakersMuted)
        {
            _appliedListenerGain = float.NaN;
            ApplyListenerGain();
        }
    }

    /// <summary>
    /// Open OpenAL Soft's loopback device instead of the speakers: nothing is heard, and
    /// <see cref="RenderMix"/> pulls the mixed output into a buffer. This is how a test measures
    /// what the mixer actually did — the muffle's high-frequency loss, a reverb tail, a voice cap —
    /// instead of only what it was told. Needs OpenAL Soft (ALC_SOFT_loopback); returns false
    /// otherwise, leaving audio uninitialised.
    /// </summary>
    public static unsafe bool InitLoopback(int sampleRate = 44100)
    {
        Shutdown();
        _failed = false;
        try
        {
            var alc = ALContext.GetApi(true);
            var al = AL.GetApi(true);
            if (!alc.IsExtensionPresent(null, "ALC_SOFT_loopback"))
            {
                al.Dispose();
                alc.Dispose();
                return false;
            }
            var open = (delegate* unmanaged[Cdecl]<byte*, Device*>)alc.GetProcAddress(null, "alcLoopbackOpenDeviceSOFT");
            var render = (delegate* unmanaged[Cdecl]<Device*, void*, int, void>)alc.GetProcAddress(null, "alcRenderSamplesSOFT");
            if (open == null || render == null)
            {
                al.Dispose();
                alc.Dispose();
                return false;
            }
            var device = open(null);
            if (device == null)
            {
                al.Dispose();
                alc.Dispose();
                return false;
            }
            // Stereo float at a known rate, HRTF off so panning is plain and measurable.
            int* attrs = stackalloc int[] { 0x1990, 0x1501, 0x1991, 0x1406, 0x1007, sampleRate, 0x1992, 0, 0 };
            var ctx = alc.CreateContext(device, attrs);
            if (ctx == null)
            {
                alc.CloseDevice(device);
                al.Dispose();
                alc.Dispose();
                return false;
            }
            alc.MakeContextCurrent(ctx);
            _alc = alc;
            _al = al;
            _device = device;
            _context = ctx;
            _renderSamples = render;
            _loopbackRate = sampleRate;
            _loopback = true;
            FinishInit();
            return true;
        }
        catch (Exception e)
        {
            Console.WriteLine($"AudioManager loopback init failed: {e.Message}");
            return false;
        }
    }

    public static bool IsLoopback => _loopback;

    /// <summary>
    /// Loopback only: advance the mixer by <paramref name="seconds"/> and return what it produced,
    /// as interleaved stereo floats. <see cref="Update(float)"/> runs every 10 ms of audio, so
    /// fades, muffle glides and ambient beds progress in step with the rendered time.
    /// </summary>
    public static unsafe float[] RenderMix(float seconds)
    {
        if (!_loopback || !_initialized)
            return Array.Empty<float>();
        int frames = (int)(seconds * _loopbackRate);
        var output = new float[frames * 2];
        int chunk = _loopbackRate / 100;
        for (int done = 0; done < frames; done += chunk)
        {
            int n = Math.Min(chunk, frames - done);
            Update(n / (float)_loopbackRate);
            fixed (float* p = &output[done * 2])
            {
                _renderSamples(_device, p, n);
                ProcessMaster(p, n, _loopbackRate);
            }
        }
        return output;
    }

    public static unsafe void Shutdown()
    {
        _failed = false;   // a later Init may try again (e.g. after Disabled is cleared)
        if (!_initialized)
            return;
        WebAudioShutdown?.Invoke();   // live AudioContexts release their OpenAL sources first
        StopAll();
        _beds.Clear();
        _batch.Clear();
        _scheduled.Clear();
        _batchDepth = 0;
        _fx?.Dispose();
        _fx = null;
        foreach (var c in _clips.Values)
        if (c.Buffer != 0)
            _al!.DeleteBuffer(c.Buffer);
        _clips.Clear();
        _groups.Clear();
        _groupLast.Clear();
        // The output device stops pulling before the loopback device it renders goes away.
        AudioMasterBus.Close();
        DspVoice.ReleaseAll();
        AlExt.Clear();
        _alc!.MakeContextCurrent(null);
        _alc.DestroyContext(_context);
        _alc.CloseDevice(_device);
        _al!.Dispose();
        _alc.Dispose();
        _al = null;
        _alc = null;
        _device = null;
        _context = null;
        _initialized = false;
        _loopback = false;
        _backend = "none";
    }

    // ── clips ────────────────────────────────────────────────────────────────

    /// <summary>Decode an audio file — WAV, MP3 or Ogg Vorbis (by content) — and upload it to a buffer keyed by
    /// name. Loading a name that already exists does nothing (use <see cref="LoadPcm"/> to replace). MP3 and Vorbis
    /// decode natively (<see cref="AudioCodecs"/>, long files on several threads); for a game's many voice lines use
    /// <see cref="LoadAsync"/>, for music <see cref="PlayStream"/>.</summary>
    public static void Load(string name, string path)
    {
        Init();
        if (!_initialized)
            return;
        if (_clips.ContainsKey(name))
            return;
        if (!IsWav(path))
        {
            var d = AudioCodecs.DecodeFile(path);
            UploadDecoded(name, d, path);
            return;
        }

        WavDecoder.Pcm pcm;
        try
        {
            pcm = WavDecoder.Decode(path);
        }
        catch (InvalidDataException)
        {
            // 24/32-bit or float WAVs: decode to float and upload through the PCM path.
            var (s, rate, ch) = WavDecoder.DecodeFloat(path);
            LoadPcm(name, s, rate, ch);
            if (_clips.TryGetValue(name, out var fc))
                fc.Path = path;
            return;
        }
        BufferFormat fmt = (pcm.Channels, pcm.BitsPerSample) switch
        {
            (1, 8) => BufferFormat.Mono8,
            (1, 16) => BufferFormat.Mono16,
            (2, 8) => BufferFormat.Stereo8,
            (2, 16) => BufferFormat.Stereo16,
            _ => throw new InvalidDataException($"Unsupported WAV format ({pcm.Channels}ch, {pcm.BitsPerSample}-bit)"),
        };

        uint buf = _al!.GenBuffer();
        unsafe
        {
            fixed (byte* p = pcm.Data)
                _al.BufferData(buf, fmt, p, pcm.Data.Length, pcm.SampleRate);
        }
        int frames = pcm.Data.Length / (pcm.Channels * pcm.BitsPerSample / 8);
        _clips[name] = new ClipInfo { Name = name, Buffer = buf, SampleRate = pcm.SampleRate, Channels = pcm.Channels, Frames = frames, Path = path };
    }

    /// <summary>
    /// Upload float samples (−1..1, interleaved if stereo) as a clip, REPLACING any clip of that
    /// name — sounds already playing it are stopped first, since OpenAL can't swap a buffer under a
    /// playing source. Mono for anything positioned.
    /// </summary>
    public static void LoadPcm(string name, ReadOnlySpan<float> samples, int sampleRate, int channels = 1)
        => LoadPcmCore(name, samples, sampleRate, channels, RetainPcm);

    private static void LoadPcmCore(string name, ReadOnlySpan<float> samples, int sampleRate, int channels, bool retain)
    {
        if (channels != 1 && channels != 2)
            throw new ArgumentException("LoadPcm: mono or stereo only");
        Init();
        if (!_initialized)
            return;
        Unload(name);

        var pcm = new short[samples.Length];
        for (int i = 0; i < samples.Length; i++)
            pcm[i] = Sound.ToPcm16(samples[i]);
        uint buf = _al!.GenBuffer();
        unsafe
        {
            fixed (short* p = pcm)
                _al.BufferData(buf, channels == 1 ? BufferFormat.Mono16 : BufferFormat.Stereo16, p,
                               pcm.Length * sizeof(short), sampleRate);
        }
        _clips[name] = new ClipInfo
        {
            Name = name,
            Buffer = buf,
            SampleRate = sampleRate,
            Channels = channels,
            Frames = samples.Length / channels,
            // The 16-bit copy already made for the upload, kept instead of dropped: what an exact
            // per-source filter reads.
            Samples = retain ? new ClipSamples(pcm, channels, sampleRate) : null,
        };
    }

    /// <summary>Register a rendered <see cref="Sound"/> (e.g. from <see cref="Synth.Render"/>) as
    /// a clip, replacing any clip of that name. Its samples are kept, so exact per-source filters
    /// work on it.</summary>
    public static void Load(string name, Sound sound) => LoadPcmCore(name, sound.Samples, sound.SampleRate, sound.Channels, true);

    /// <summary>Stream a long file (music, beds): decoded on its own thread into a small ring while it plays.
    /// See <see cref="AudioStream"/>. Null without an audio device.</summary>
    public static AudioStream? PlayStream(string path, PlayOptions options = default)
    {
        Init();
        if (!_initialized)
            return null;
        if (options.Volume == 0 && options.Rate == 0)
            options = new PlayOptions { Loop = options.Loop, Channel = options.Channel };
        return new AudioStream(path, options);
    }

    private static bool IsWav(string path)
    {
        try
        {
            using var f = File.OpenRead(path);
            Span<byte> h = stackalloc byte[12];
            return f.Read(h) == 12 && AudioCodecs.Sniff(h) == AudioFormat.Wav;
        }
        catch { return path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase); }
    }

    private static void UploadDecoded(string name, DecodedAudio d, string? path)
    {
        if (d.Channels.Length > 2)
            d = new DecodedAudio { SampleRate = d.SampleRate, Channels = new[] { d.Channels[0], d.Channels[1] }, Format = d.Format };
        LoadPcmCore(name, d.Interleaved(), d.SampleRate, d.Channels.Length, RetainPcm);
        if (_clips.TryGetValue(name, out var c))
            c.Path = path;
    }

    private static readonly System.Collections.Concurrent.ConcurrentQueue<(string name, DecodedAudio? audio, string path, TaskCompletionSource<bool> done, Exception? error)> _decoded = new();

    /// <summary>Decode on a worker thread and upload on the next <see cref="Update()"/> (the main thread): no hitch
    /// for a voice line or a bank of clips. The task completes once the clip is playable (false: no device or a
    /// decode error, logged).</summary>
    public static Task<bool> LoadAsync(string name, string path)
    {
        Init();
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_initialized)
        {
            tcs.SetResult(false);
            return tcs.Task;
        }
        if (_clips.ContainsKey(name))
        {
            tcs.SetResult(true);
            return tcs.Task;
        }
        Task.Run(() =>
        {
            try
            {
                _decoded.Enqueue((name, AudioCodecs.DecodeFile(path, 1), path, tcs, null));
            }
            catch (Exception e) { _decoded.Enqueue((name, null, path, tcs, e)); }
        });
        return tcs.Task;
    }

    private static void DrainDecoded()
    {
        while (_decoded.TryDequeue(out var job))
        {
            if (job.error != null || job.audio == null)
            {
                Console.WriteLine($"AudioManager: can't decode '{job.path}': {job.error?.Message}");
                job.done.TrySetResult(false);
                continue;
            }
            if (!_clips.ContainsKey(job.name))
                UploadDecoded(job.name, job.audio, job.path);
            job.done.TrySetResult(_clips.ContainsKey(job.name));
        }
    }

    /// <summary>Samples for a software voice: kept ones, or the clip's WAV decoded again (cached).</summary>
    internal static ClipSamples? GetSamples(ClipInfo c)
    {
        if (c.Samples != null || c.Path == null)
            return c.Samples;
        try
        {
            short[] data;
            int rate, ch;
            if (!IsWav(c.Path))
            {
                var d = AudioCodecs.DecodeFile(c.Path);
                var f = d.Interleaved();
                data = new short[f.Length];
                for (int i = 0; i < f.Length; i++)
                    data[i] = Sound.ToPcm16(f[i]);
                if (d.Channels.Length != c.Channels || d.SampleRate != c.SampleRate)
                    return null;
                c.Samples = new ClipSamples(data, c.Channels, c.SampleRate);
                return c.Samples;
            }
            try
            {
                var pcm = WavDecoder.Decode(c.Path);
                rate = pcm.SampleRate;
                ch = pcm.Channels;
                if (pcm.BitsPerSample == 16)
                    data = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(pcm.Data.AsSpan(0, pcm.Data.Length & ~1)).ToArray();
                else
                {
                    data = new short[pcm.Data.Length];
                    for (int i = 0; i < data.Length; i++)
                        data[i] = (short)((pcm.Data[i] - 128) << 8);
                }
            }
            catch (InvalidDataException)
            {
                var (f, r, n) = WavDecoder.DecodeFloat(c.Path);
                rate = r;
                ch = n;
                data = new short[f.Length];
                for (int i = 0; i < f.Length; i++)
                    data[i] = Sound.ToPcm16(f[i]);
            }
            if (ch != c.Channels || rate != c.SampleRate)
                return null;
            c.Samples = new ClipSamples(data, ch, rate);
        }
        catch (Exception e) { Console.WriteLine($"AudioManager: can't re-read '{c.Path}' for a software voice: {e.Message}"); c.Path = null; }
        return c.Samples;
    }

    /// <summary>Decode / keep a clip's samples now, so the first exact filter on it doesn't pay for a
    /// WAV decode mid-game. No-op for clips that can't provide them (raw LoadPcm without RetainPcm).</summary>
    public static void PrepareFilters(string name)
    {
        var names = _groups.TryGetValue(name, out var m) ? m : new[] { name };
        foreach (var n in names)
        if (_clips.TryGetValue(n, out var c))
            GetSamples(c);
    }

    /// <summary>
    /// Register several takes of one sound under one name (see <see cref="Synth.Variations"/>).
    /// Each <c>Play(name)</c> picks one at random, never the same one twice running — so ten
    /// footsteps in a row don't sound like one sample on repeat.
    /// </summary>
    public static void Load(string name, IReadOnlyList<Sound> variations)
    {
        Init();
        if (!_initialized || variations.Count == 0)
            return;
        Unload(name);
        var members = new string[variations.Count];
        for (int i = 0; i < variations.Count; i++)
        {
            members[i] = $"{name}#{i}";
            Load(members[i], variations[i]);
        }
        _groups[name] = members;
        _groupLast[name] = -1;
    }

    /// <summary>Free a clip (or a variation group). Sounds playing it stop.</summary>
    public static void Unload(string name)
    {
        if (!_initialized)
            return;
        if (_groups.Remove(name, out var members))
            foreach (var m in members)
                Unload(m);
        if (!_clips.Remove(name, out var clip))
            return;
        foreach (var h in _active)
        if (ReferenceEquals(h.ClipInfo, clip))
            h.Stop();
        _active.RemoveAll(h => h.Stopped);
        if (clip.Buffer != 0)
            _al!.DeleteBuffer(clip.Buffer);
    }

    public static bool HasClip(string name) => _clips.ContainsKey(name) || _groups.ContainsKey(name);

    /// <summary>Every loaded clip, a variation group as one entry (editor Sound Hall, tools). Sorted by name.</summary>
    public static List<ClipSummary> ListClips()
    {
        var list = new List<ClipSummary>();
        var inGroup = new HashSet<string>(_groups.Values.SelectMany(m => m));
        foreach (var (name, members) in _groups)
            if (_clips.TryGetValue(members[0], out var c0))
                list.Add(new ClipSummary(name, c0.Frames / (double)Math.Max(1, c0.SampleRate), c0.SampleRate, c0.Channels, c0.Path, members.Length));
        foreach (var c in _clips.Values)
            if (!inGroup.Contains(c.Name))
                list.Add(new ClipSummary(c.Name, c.Frames / (double)Math.Max(1, c.SampleRate), c.SampleRate, c.Channels, c.Path, 1));
        list.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        return list;
    }

    /// <summary>The samples of a loaded clip (variation <paramref name="variation"/> of a group) as a <see cref="Sound"/>,
    /// or null when they aren't kept (raw <see cref="LoadPcm"/> without <see cref="RetainPcm"/>).</summary>
    public static Sound? ClipSound(string name, int variation = 0)
    {
        if (_groups.TryGetValue(name, out var m))
            name = m[Math.Clamp(variation, 0, m.Length - 1)];
        if (!_clips.TryGetValue(name, out var c) || GetSamples(c) is not { } cs)
            return null;
        var f = new float[cs.Data.Length];
        for (int i = 0; i < f.Length; i++)
            f[i] = cs.Data[i] / 32768f;
        return new Sound(f, cs.SampleRate, cs.Channels);
    }

    /// <summary>Length of a clip in seconds, in double precision (a group's first member), 0 if
    /// unknown — use it to chain <see cref="PlayOptions.StartAt"/> times (intro → loop): a float
    /// <see cref="ClipDuration"/> of a long clip can be a frame off.</summary>
    public static double ClipSeconds(string name)
    {
        if (_groups.TryGetValue(name, out var m))
            name = m[0];
        return _clips.TryGetValue(name, out var c) && c.SampleRate > 0 ? c.Frames / (double)c.SampleRate : 0;
    }

    /// <summary>Length of a clip in seconds (a group's first member), 0 if unknown.</summary>
    public static float ClipDuration(string name)
    {
        if (_groups.TryGetValue(name, out var m))
            name = m[0];
        return _clips.TryGetValue(name, out var c) ? c.Duration : 0f;
    }

    /// <summary>
    /// Per-clip voice rules. <paramref name="maxInstances"/> caps how many copies play at once
    /// (the oldest gives way); <paramref name="minInterval"/> drops a retrigger that comes sooner
    /// than that many seconds after the last — ten hits landing in one frame should be one clang,
    /// not a phasey wall. For a group, applies to each take.
    /// </summary>
    public static void ConfigureClip(string name, int maxInstances = 0, float minInterval = 0f)
    {
        var names = _groups.TryGetValue(name, out var m) ? m : new[] { name };
        foreach (var n in names)
            if (_clips.TryGetValue(n, out var c))
            {
                c.MaxInstances = maxInstances;
                c.MinInterval = minInterval;
            }
    }

    // ── listener ─────────────────────────────────────────────────────────────

    /// <summary>Move the ears. Call every frame while the camera moves; the engine does this for
    /// you unless <see cref="AutoListenerFromCamera"/> is off.</summary>
    public static void SetListener(Vector3 position, Vector3 forward, Vector3 up,
                                   Vector3 velocity = default)
    {
        _listener.Position = position;
        _listener.Forward = forward.LengthSquared() > 1e-8f ? Vector3.Normalize(forward) : -Vector3.UnitZ;
        _listener.Up = up.LengthSquared() > 1e-8f ? Vector3.Normalize(up) : Vector3.UnitY;
        _listener.Velocity = velocity;
        _listenerVersion++;
        ApplyListener();
    }

    private static unsafe void ApplyListener()
    {
        if (!_initialized)
            return;
        var p = _listener.Position;
        var v = _listener.Velocity;
        _al!.SetListenerProperty(ListenerVector3.Position, p.X, p.Y, p.Z);
        _al.SetListenerProperty(ListenerVector3.Velocity, v.X, v.Y, v.Z);

        // Orientation is six floats: forward then up, in that order. Passing them separately or
        // in the wrong order mirrors the stereo image, which is maddening to diagnose by ear.
        var o = stackalloc float[6]
        {
            _listener.Forward.X, _listener.Forward.Y, _listener.Forward.Z,
            _listener.Up.X, _listener.Up.Y, _listener.Up.Z,
        };
        _al.SetListenerProperty(ListenerFloatArray.Orientation, o);
    }

    // ── playing ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Play a sound at a world position, attenuated and panned by where it is relative to the
    /// listener.
    ///
    /// <para>Returns null when there is no audio device, the clip isn't loaded, or voice management
    /// declined it (inaudible, throttled, or outranked) — the same graceful no-op either way, so
    /// audio never takes a game down. A declined LOOP returns a virtual handle instead.</para>
    /// </summary>
    public static AudioHandle? PlayAt(string name, Vector3 position, Play3DOptions options = default)
    {
        if (options.Equals(default(Play3DOptions)))
            options = Play3DOptions.Default;
        if (options.Rate == 0f)
            options.Rate = 1f;
        if (options.Volume == 0f && !options.Loop)
            options.Volume = 1f;
        if (options.Spatial.ReferenceDistance == 0f && options.Spatial.MaxDistance == 0f)
            options.Spatial = Spatial.Default;
        if (options.ReferenceDistance > 0f)
            options.Spatial.ReferenceDistance = options.ReferenceDistance;
        if (options.MaxDistance > 0f)
            options.Spatial.MaxDistance = options.MaxDistance;

        return Start(name, options.Channel, options.Loop, options.Volume, options.Rate, options.PitchVariation,
                     options.VolumeVariation, options.Priority, options.FadeIn, options.ReverbSend,
                     spatial: true, position, options.Velocity, options.Spatial, pan: null,
                     new StartExtras(options.Offset, options.RandomOffset, options.StartAt, options.Filter));
    }

    /// <summary>
    /// Play a loaded clip through the native spatial mixer (<see cref="SpatialAudio.Shared"/>) instead of OpenAL's
    /// panner: HRTF, the distance model and cone, air absorption, Doppler, the occlusion hook and the reverb zones.
    /// <paramref name="name"/> is any loaded clip (a group picks a member the way <see cref="PlayAt"/> does); MP3 / Ogg
    /// clips play from a float decode of their file (not the 16-bit OpenAL copy). <paramref name="volume"/> is scaled by
    /// the <paramref name="channel"/>'s bus volume at the start; <see cref="MasterVolume"/> scales the whole mixer.
    /// Returns an invalid handle (<see cref="SpatialSound.IsValid"/> false) when there is no device, the clip isn't
    /// loaded or its samples aren't kept, or a one-shot starts beyond <c>MaxDistance</c>.
    /// </summary>
    public static SpatialSound PlaySpatial(string name, Vector3 position, SpatialSettings? settings = null, float volume = 1f,
                                           float pitch = 1f, bool loop = false, AudioChannel channel = AudioChannel.Sfx,
                                           Vector3 forward = default)
    {
        var mixer = SpatialAudio.Shared;
        if (mixer == null || !ResolveClip(name, out var clip))
            return default;
        var sc = SpatialClipFor(clip);
        if (sc == null)
            return default;
        return mixer.Play(sc, position, settings ?? SpatialSettings.Default, volume * ChannelGain(channel), pitch, loop, 0, forward);
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ClipInfo, SpatialClip> _spatialClips = new();

    /// <summary>The mono float clip <see cref="PlaySpatial"/> plays for a loaded clip (built once per clip).</summary>
    private static SpatialClip? SpatialClipFor(ClipInfo clip)
    {
        if (_spatialClips.TryGetValue(clip, out var sc))
            return sc;
        try
        {
            if (clip.Path != null && File.Exists(clip.Path) && !IsWav(clip.Path))
                sc = SpatialClip.From(AudioCodecs.DecodeFile(clip.Path));
            else if (GetSamples(clip) is { } cs)
            {
                int ch = Math.Max(1, cs.Channels), n = cs.Data.Length / ch;
                var m = new float[n];
                float k = 1f / (32768f * ch);
                for (int i = 0; i < n; i++)
                {
                    int a = 0;
                    for (int c = 0; c < ch; c++)
                        a += cs.Data[i * ch + c];
                    m[i] = a * k;
                }
                sc = new SpatialClip(m, cs.SampleRate);
            }
        }
        catch (Exception e) { Console.Error.WriteLine($"[audio] PlaySpatial '{clip.Name}': {e.Message}"); }
        if (sc != null)
            _spatialClips.AddOrUpdate(clip, sc);
        return sc;
    }

    /// <summary>Play a sound flat (head-relative): UI, music, narration, ambience beds.</summary>
    public static AudioHandle? Play(string name, PlayOptions options = default)
    {
        if (options.Equals(default(PlayOptions)))
            options = PlayOptions.Default;
        if (options.Volume == 0f && !options.Loop)
            options.Volume = 1f;
        if (options.Rate == 0f)
            options.Rate = 1f;

        return Start(name, options.Channel, options.Loop, options.Volume, options.Rate, options.PitchVariation,
                     options.VolumeVariation, options.Priority, options.FadeIn, options.ReverbSend,
                     spatial: false, Vector3.Zero, Vector3.Zero, Spatial.Default, options.Pan,
                     new StartExtras(options.Offset, options.RandomOffset, options.StartAt, options.Filter));
    }

    /// <summary>The WebAudio-parity play options (offset, scheduled start, filter).</summary>
    private readonly record struct StartExtras(float Offset, bool RandomOffset, double StartAt, AudioFilter? Filter);

    /// <summary>Stop the current music (fading over <paramref name="fade"/> seconds) and start a
    /// looping track on the music channel, fading in over the same time — a crossfade.</summary>
    public static AudioHandle? PlayMusic(string name, float volume = 1f, float fade = 0f)
    {
        _currentMusic?.Stop(fade);
        var opts = PlayOptions.Default;
        opts.Loop = true;
        opts.Volume = volume;
        opts.Channel = AudioChannel.Music;
        opts.FadeIn = fade;
        opts.Priority = int.MaxValue;
        var h = Play(name, opts);
        _currentMusic = h;
        return h;
    }

    public static void StopMusic(float fade = 0f)
    {
        _currentMusic?.Stop(fade);
        _currentMusic = null;
    }

    /// <summary>Stop every sound and every ambient bed, immediately.</summary>
    public static void StopAll()
    {
        foreach (var b in _beds.ToArray())
            b.Stop(0f);
        _beds.Clear();
        foreach (var h in _active.ToArray())
            h.Stop();
        _active.Clear();
        _currentMusic = null;
    }

    private static AudioHandle? Start(string name, AudioChannel channel, bool loop, float volume, float rate,
                                      float pitchVar, float volVar, int priority, float fadeIn, float send,
                                      bool spatial, Vector3 pos, Vector3 vel, Spatial sp, float? pan, StartExtras ex)
    {
        Init();
        if (!_initialized)
            return null;
        if (!ResolveClip(name, out var clip))
            return null;

        if (clip.MinInterval > 0f && _clock - clip.LastStart < clip.MinInterval)
        {
            _throttled++;
            return null;
        }

        // WebAudio start(when, offset): an offset past the end of a one-shot plays nothing.
        double offset = ex.RandomOffset ? _rng.Next() * clip.Duration : Math.Max(0f, ex.Offset);
        if (!loop && offset > 0 && offset >= clip.Duration)
            return null;
        double now = Time;
        double startAt = ex.StartAt > now ? ex.StartAt : 0;

        var h = new AudioHandle(clip, channel, loop, priority, spatial, ++_order)
        {
            Al = _al,
            VariationGain = MathF.Max(0f, 1f + volVar * _rng.Bipolar()),
            Rate = MathF.Max(0.01f, rate * (1f + pitchVar * _rng.Bipolar())),
            Pan = pan,
            Pos = pos,
            Vel = vel,
            SpatialSettings = sp,
            Send = send >= 0f ? Math.Clamp(send, 0f, 1f)
                 : channel == AudioChannel.Sfx || channel == AudioChannel.Ambience ? 1f : 0f,
            Elapsed = offset,
            StartAt = startAt,
            StartTime = startAt > 0 ? startAt : now,
            Filter = ex.Filter,
            FilterNow = ex.Filter,
        };
        h.VolTarget = MathF.Max(0f, volume);
        h.Vol = fadeIn > 0f ? 0f : h.VolTarget;
        if (fadeIn > 0f)
            h.VolRate = h.VolTarget / fadeIn;

        float audible = h.AudibleGain;
        if (audible < MinAudibleGain)
        {
            if (!loop)
            {
                _skipped++;
                return null;
            }
            _active.Add(h);               // virtual from the start; Update realises it when audible
            clip.LastStart = _clock;
            return h;
        }

        if (clip.MaxInstances > 0)
        {
            AudioHandle? oldest = null;
            int count = 0;
            foreach (var a in _active)
            {
                if (a.Stopped || !ReferenceEquals(a.ClipInfo, clip))
                    continue;
                count++;
                if (oldest == null || a.Order < oldest.Order)
                    oldest = a;
            }
            if (count >= clip.MaxInstances && oldest != null)
            {
                oldest.Stop();
                _stolen++;
            }
        }

        if (RealCount() >= MaxVoices)
        {
            var victim = FindVictim(priority, audible, StealPolicy);
            if (victim != null)
            {
                Evict(victim);
                _stolen++;
            }
            else if (loop)
            {
                _active.Add(h);
                clip.LastStart = _clock;
                return h;
            }
            else
            {
                _rejected++;
                return null;
            }
        }

        if (!Realize(h) && !loop)
        {
            _rejected++;
            return null;
        }
        _active.Add(h);
        clip.LastStart = _clock;
        _played++;
        return h;
    }

    private static bool ResolveClip(string name, out ClipInfo clip)
    {
        if (_groups.TryGetValue(name, out var members))
        {
            int last = _groupLast.TryGetValue(name, out var l) ? l : -1;
            int pick = (int)(_rng.Next() * members.Length);
            if (members.Length > 1 && pick == last)
                pick = (pick + 1 + (int)(_rng.Next() * (members.Length - 1))) % members.Length;
            _groupLast[name] = pick;
            name = members[pick];
        }
        return _clips.TryGetValue(name, out clip!);
    }

    private static int RealCount()
    {
        int n = 0;
        foreach (var h in _active)
        if (!h.Stopped && h.Source != 0)
            n++;
        return n;
    }

    /// <summary>The real voice that should give way to a newcomer of this rank, or null if the
    /// newcomer is the weakest. Music never gives way to anything.</summary>
    private static AudioHandle? FindVictim(int priority, float audible, VoiceSteal policy)
    {
        AudioHandle? best = null;
        float bestAud = 0f;
        foreach (var h in _active)
        {
            if (h.Stopped || h.Source == 0 || h.Channel == AudioChannel.Music)
                continue;
            float a = h.AudibleGain;
            if (best == null || Weaker(h, a, best, bestAud, policy))
            {
                best = h;
                bestAud = a;
            }
        }
        if (best == null)
            return null;
        if (best.Priority != priority)
            return best.Priority < priority ? best : null;
        return policy == VoiceSteal.Oldest || bestAud < audible ? best : null;
    }

    private static bool Weaker(AudioHandle h, float a, AudioHandle than, float thanAud, VoiceSteal policy)
    {
        if (h.Priority != than.Priority)
            return h.Priority < than.Priority;
        if (policy == VoiceSteal.Quietest && a != thanAud)
            return a < thanAud;
        return h.Order < than.Order;
    }

    /// <summary>Take a voice away: a loop goes virtual (it may come back), a one-shot stops.</summary>
    private static void Evict(AudioHandle h)
    {
        if (h.Loop)
            Virtualize(h);
        else
            h.Stop();
    }

    private static void Virtualize(AudioHandle h)
    {
        if (h.Source == 0)
            return;
        if (h.Dsp != null || h.Pending)
            h.Elapsed = h.PlaybackSeconds;
        else
        {
            _al!.GetSourceProperty(h.Source, SourceFloat.SecOffset, out float sec);
            h.Elapsed = sec;
        }
        h.ReleaseSource();
    }

    /// <summary>Which filter implementation a voice is getting (see <see cref="AudioHandle.FilterBackend"/>).</summary>
    internal static string FilterBackendOf(AudioHandle h)
    {
        if (h.Filter == null && h.FilterNow == null)
            return "none";
        if (h.Dsp != null)
            return "exact";
        if (h.Source == 0)
            return h.Stopped ? "none" : "virtual";
        if (h.FilterNow != null && !h.FilterNow.EfxRepresentable)
            return "unsupported";
        return _fx switch
        {
            EfxFx => "efx-shelf",
            AsaFx => "asa-occlusion",
            _ => "unsupported"
        };
    }

    private static bool Realize(AudioHandle h)
    {
        var al = _al!;
        al.GetError();
        uint src = al.GenSource();
        if (al.GetError() != AudioError.NoError || src == 0)
            return false;
        h.Source = src;
        h.Al = al;
        h.AppliedGain = -1f;
        h.AppliedMaxGain = 1f;
        h.Shelf = EfxFit.Shelf.None;

        // Where to start in the clip: the play offset, or where a virtual voice's clock has got to.
        var clip = h.ClipInfo;
        long startFrame = 0;
        if (h.Elapsed > 0 && clip.Frames > 0)
        {
            startFrame = (long)Math.Round(h.Elapsed * clip.SampleRate);
            if (h.Loop)
                startFrame %= clip.Frames;
            else if (startFrame >= clip.Frames)
            {
                h.Source = 0;
                al.DeleteSource(src);
                return false;
            }
        }
        h.StartFrame = startFrame;

        // An exact filter runs this voice through engine DSP (a callback buffer); otherwise the clip's buffer.
        if (h.FilterNow != null && WantsDsp(h, out var pcm))
            h.Dsp = DspVoice.Create(al, pcm!, h.Loop, startFrame, BuildChain(h, h.FilterNow));
        if (h.Dsp != null)
        {
            al.SetSourceProperty(src, SourceInteger.Buffer, (int)h.Dsp.Buffer);
            al.SetSourceProperty(src, SourceBoolean.Looping, false);   // the callback loops
        }
        else
        {
            al.SetSourceProperty(src, SourceInteger.Buffer, (int)clip.Buffer);
            al.SetSourceProperty(src, SourceBoolean.Looping, h.Loop);
            if (startFrame > 0)
                AlSourcei(src, AlExt.AL_SAMPLE_OFFSET, (int)startFrame);
        }
        al.SetSourceProperty(src, SourceFloat.Pitch, h.Rate);
        if (h.Spatialised)
        {
            al.SetSourceProperty(src, SourceVector3.Velocity, h.Vel.X, h.Vel.Y, h.Vel.Z);
            h.ApplySpatial();
        }
        ApplyPlacement(h);
        ApplyFx(h);
        if (h.FilterNow != null && h.Dsp == null)
            ApplyFilter(h, h.FilterNow, migrate: false);
        StartSource(h);
        return true;
    }

    private static unsafe void AlSourcei(uint src, int param, int value)
    {
        if (AlExt.Sourcei != null)
            AlExt.Sourcei(src, param, value);
    }

    private static unsafe void AlSourcef(uint src, int param, float value)
    {
        if (AlExt.Sourcef != null)
            AlExt.Sourcef(src, param, value);
        else if (param == AlExt.AL_MAX_GAIN)
            _al!.SetSourceProperty(src, SourceFloat.MaxGain, value);
    }

    /// <summary>Start a realised voice: inside a <see cref="StartTogether"/> batch, at its scheduled
    /// time, or now.</summary>
    private static unsafe void StartSource(AudioHandle h)
    {
        var al = _al!;
        if (h.StartAt > 0)
        {
            double now = Time;
            if (h.StartAt > now)
            {
                if (AlExt.StartDelay)
                {
                    PlayAtTime(h);
                    return;
                }
                h.Pending = true;                 // started by Update when the clock gets there
                if (!_scheduled.Contains(h))
                    _scheduled.Add(h);
                return;
            }
            h.StartAt = 0;
        }
        if (_batchDepth > 0)
        {
            h.Pending = true;
            _batch.Add(h);
            return;
        }
        h.Pending = false;
        al.SourcePlay(h.Source);
    }

    /// <summary>
    /// Schedule a realised voice on the device clock (AL_SOFT_source_start_delay). The start is the
    /// output frame nearest StartAt (robust to the rounding of a sum of durations). OpenAL Soft starts
    /// delayed voices on a 4-frame grid; for a start between grid points a software voice begins at the
    /// grid point before with that many frames of silence (exact), a plain voice whose samples aren't in
    /// memory at the grid point after with its clip advanced to match (sample k of the clip still plays
    /// at start + k, k ≥ 3, faded in by OpenAL). Either way StartAt + n/rate lands exactly n samples
    /// later and same-StartAt sounds share a sample.
    /// </summary>
    private static unsafe void PlayAtTime(AudioHandle h)
    {
        int rate = AlExt.DeviceRate > 0 ? AlExt.DeviceRate : 48000;
        long nowFrame = (long)Math.Round(AlExt.ClockNs() * (double)rate / 1e9);
        long frame = (long)Math.Round(h.StartAt * rate);
        long q = ((frame - nowFrame) % 4 + 4) % 4;
        // Off the grid: a voice whose samples are already in memory becomes a software voice so it can
        // be padded with silence (exact, no fade); anything else skips ahead (OpenAL then fades the voice
        // in over 64 samples, as it does for every mid-clip start).
        if (q != 0 && h.Dsp == null && AlExt.CallbackBuffers && h.ClipInfo.Samples is { } pcm)
        {
            var dsp = DspVoice.Create(_al!, pcm, h.Loop, h.StartFrame, null);
            if (dsp != null)
            {
                _al!.SetSourceProperty(h.Source, SourceInteger.Buffer, 0);
                _al.SetSourceProperty(h.Source, SourceBoolean.Looping, false);
                _al.SetSourceProperty(h.Source, SourceInteger.Buffer, (int)dsp.Buffer);
                h.Dsp = dsp;
            }
        }
        if (q != 0 && h.Dsp != null)
        {
            frame -= q;
            h.Dsp.Lead((long)Math.Round(q * h.Rate * h.ClipInfo.SampleRate / (double)rate));
        }
        else if (q != 0)
        {
            long skip = 4 - q;
            frame += skip;
            var clip = h.ClipInfo;
            long clipSkip = (long)Math.Round(skip * h.Rate * clip.SampleRate / (double)rate);
            if (clipSkip > 0 && clip.Frames > 0)
            {
                long f = h.StartFrame + clipSkip;
                if (h.Loop)
                    f %= clip.Frames;
                if (f < clip.Frames)
                    AlSourcei(h.Source, AlExt.AL_SAMPLE_OFFSET, (int)f);
            }
        }
        long ns = (long)(((Int128)frame * 1_000_000_000 + rate - 1) / rate);
        AlExt.PlayAtTime(h.Source, ns);
        h.Pending = false;
    }

    /// <summary>No start-delay extension: start the voices whose time has come, together, with the
    /// clip offset advanced by how late they are so layered sounds stay in phase.</summary>
    private static unsafe void StartDue()
    {
        if (_scheduled.Count == 0)
            return;
        double now = Time;
        int n = 0;
        var ids = stackalloc uint[_scheduled.Count];
        for (int i = _scheduled.Count - 1; i >= 0; i--)
        {
            var h = _scheduled[i];
            if (h.Stopped || h.Source == 0 || !h.Pending)
            {
                _scheduled.RemoveAt(i);
                continue;
            }
            if (h.StartAt > now)
                continue;
            double late = (now - h.StartAt) * h.Rate;
            if (late > 0 && h.Dsp != null)
                h.Dsp.Skip((long)Math.Round(late * h.ClipInfo.SampleRate));
            else if (late > 0 && h.ClipInfo.Frames > 0)
            {
                long f = (long)Math.Round((h.Elapsed + late) * h.ClipInfo.SampleRate);
                if (h.Loop)
                    f %= h.ClipInfo.Frames;
                if (f < h.ClipInfo.Frames)
                    AlSourcei(h.Source, AlExt.AL_SAMPLE_OFFSET, (int)f);
            }
            h.Pending = false;
            h.StartAt = 0;
            ids[n++] = h.Source;
            _scheduled.RemoveAt(i);
        }
        if (n == 0)
            return;
        if (AlExt.SourcePlayv != null)
            AlExt.SourcePlayv(n, ids);
        else
        for (int i = 0; i < n; i++)
            _al!.SourcePlay(ids[i]);
    }

    internal static void ApplyPanPosition(AudioHandle h) => ApplyPlacement(h);

    /// <summary>Where OpenAL puts the voice: world position (spatial), a point on the unit arc (flat
    /// pan), or — with <see cref="AudioPanLaw.WebAudio"/> — the position and gain that reproduce
    /// WebAudio's equal-power gains.</summary>
    internal static void ApplyPlacement(AudioHandle h)
    {
        if (h.Source == 0)
            return;
        var al = _al!;
        bool web = _panLaw == AudioPanLaw.WebAudio;
        bool mono = h.ClipInfo.Channels == 1;
        float comp = 1f;

        if (h.Spatialised)
        {
            if (web && mono)
            {
                // PannerNode 'equalpower': azimuth from the listener frame, folded to the front,
                // cos/sin — placed head-relative at the true distance so attenuation is unchanged.
                var lis = _listener;
                var rel = h.Pos - lis.Position;
                float d = rel.Length();
                double az = PanLawMath.WebAudioAzimuth(h.Pos, lis);
                var (lt, rt) = PanLawMath.EqualPowerAzimuth(az);
                var (alAz, g) = PanLawMath.Solve(lt, rt);
                var p = PanLawMath.Direction(alAz) * MathF.Max(d, 1e-4f);
                float vr = d > 1e-6f ? Vector3.Dot(h.Vel - lis.Velocity, rel / d) : 0f;
                var v = PanLawMath.Direction(alAz) * vr;
                al.SetSourceProperty(h.Source, SourceBoolean.SourceRelative, true);
                al.SetSourceProperty(h.Source, SourceVector3.Position, p.X, p.Y, p.Z);
                al.SetSourceProperty(h.Source, SourceVector3.Velocity, v.X, v.Y, v.Z);
                h.EqRelative = true;
                h.EqVersion = _listenerVersion;
                comp = (float)g;
            }
            else
            {
                // The one line that separates world audio from head audio: a relative source ignores
                // the listener entirely and always plays dead centre.
                al.SetSourceProperty(h.Source, SourceBoolean.SourceRelative, false);
                al.SetSourceProperty(h.Source, SourceVector3.Position, h.Pos.X, h.Pos.Y, h.Pos.Z);
                if (h.EqRelative)
                    al.SetSourceProperty(h.Source, SourceVector3.Velocity, h.Vel.X, h.Vel.Y, h.Vel.Z);
                h.EqRelative = false;
            }
        }
        else
        {
            al.SetSourceProperty(h.Source, SourceBoolean.SourceRelative, true);
            if (web && mono)
            {
                if (h.Pan is float pan)
                {
                    var (lt, rt) = PanLawMath.EqualPower(pan);
                    var (alAz, g) = PanLawMath.Solve(lt, rt);
                    var p = PanLawMath.Direction(alAz);
                    al.SetSourceProperty(h.Source, SourceVector3.Position, p.X, p.Y, p.Z);
                    comp = (float)g;
                }
                else
                {
                    // WebAudio up-mixes an unpanned mono source at unity on both channels.
                    al.SetSourceProperty(h.Source, SourceVector3.Position, 0f, 0f, 0f);
                    comp = (float)(1.0 / PanLawMath.Centre);
                }
            }
            else if (h.Pan is float pan)
                // Simulate stereo pan with positional audio: place the source on a unit arc.
                al.SetSourceProperty(h.Source, SourceVector3.Position, pan, 0f, -MathF.Sqrt(MathF.Max(0f, 1f - pan * pan)));
            else
                al.SetSourceProperty(h.Source, SourceVector3.Position, 0f, 0f, 0f);
        }

        // Stereo clips: WebAudio sends L to L and R to R (direct channels, whatever the output mode); a
        // panned one goes through StereoPanner's stereo formula, which needs a software voice.
        if (!mono && AlExt.DirectChannels)
        {
            bool direct = web;
            if (direct != h.DirectChannels)
            {
                AlSourcei(h.Source, AlExt.AL_DIRECT_CHANNELS_SOFT, direct ? 1 : 0);
                h.DirectChannels = direct;
            }
        }
        if (!mono && !h.Spatialised)
        {
            if (web && h.Pan is float sp && EnsureDsp(h))
                h.Dsp!.SetPan(DspVoice.PanMatrix.StereoPanner(sp));
            else
                h.Dsp?.SetPan(null);
        }

        if (comp != h.PanComp)
        {
            h.PanComp = comp;
            h.AppliedGain = -1f;
        }
        ApplyGain(h);
    }

    private static float ChannelGain(AudioChannel ch) => ch switch
    {
        AudioChannel.Music => _musicVolume,
        AudioChannel.Ambience => _ambienceVolume,
        AudioChannel.Ui => _uiVolume,
        _ => _sfxVolume,
    };

    private static bool Muffled(AudioChannel ch)
        => ch == AudioChannel.Sfx || ch == AudioChannel.Ambience || (ch == AudioChannel.Music && MuffleMusic);

    internal static void ApplyGain(AudioHandle h)
    {
        if (h.Source == 0 || h.Stopped)
            return;
        float g = h.Vol * h.VariationGain * ChannelGain(h.Channel) * _masterVolume;
        // No effects backend: the muffle can only be a duck. Better than nothing, and documented.
        if (_fx == null && Muffled(h.Channel))
            g *= 1f - 0.5f * _muffle;
        // Gain above 1: OpenAL clamps the source gain at AL_MAX_GAIN (1 unless raised). The pan-law
        // correction rides on top of the ceiling, so a centred WebAudio-law voice isn't clipped by it.
        float ceiling = _maxSourceGain;
        if (GainViaListener)
        {
            g /= _maxSourceGain;
            ceiling = 1f;
        }
        float comp = h.PanComp;
        float maxGain = ceiling * comp;
        if (maxGain != h.AppliedMaxGain)
        {
            h.AppliedMaxGain = maxGain;
            AlSourcef(h.Source, AlExt.AL_MAX_GAIN, maxGain);
        }
        g *= comp;
        if (g == h.AppliedGain)
            return;
        h.AppliedGain = g;
        _al!.SetSourceProperty(h.Source, SourceFloat.Gain, g);
    }

    internal static void ApplyFx(AudioHandle h)
    {
        if (_fx == null || h.Source == 0 || h.Stopped)
            return;
        _fx.ApplySource(h.Source, Muffled(h.Channel) ? _muffle : 0f, h.Send, h.Shelf);
    }

    // ── per-source filters (implementation) ─────────────────────────────────

    private static bool WantsDsp(AudioHandle h, out ClipSamples? pcm)
    {
        pcm = null;
        if (!ExactFilters || !AlExt.CallbackBuffers)
            return false;
        pcm = GetSamples(h.ClipInfo);
        return pcm != null;
    }

    /// <summary>Coefficients for a software voice: the chain at the clip's rate, with frequencies
    /// divided by the playback rate (the voice filters in the clip's time base; OpenAL then resamples,
    /// which lands every frequency back where WebAudio puts it).</summary>
    internal static DspVoice.Chain? BuildChain(AudioHandle h, AudioFilter? f)
    {
        if (f == null)
            return null;
        var stages = new Biquad.Coefs[f.Stages];
        int i = 0;
        double scale = 1.0 / Math.Max(0.01, h.Rate);
        for (var s = f; s != null; s = s.Next)
            stages[i++] = Biquad.Coefficients(s, h.ClipInfo.SampleRate, scale);
        return new DspVoice.Chain(stages);
    }

    /// <summary>Put <paramref name="f"/> (the current, possibly mid-glide, filter) on a real voice:
    /// new coefficients for a software voice; for a plain voice either a switch to a software voice
    /// at the same sample, or the EFX approximation.</summary>
    internal static void ApplyFilter(AudioHandle h, AudioFilter? f, bool migrate = true)
    {
        if (h.Source == 0 || h.Stopped || !_initialized)
            return;
        if (h.Dsp != null)
        {
            h.Dsp.SetChain(BuildChain(h, f));
            return;
        }
        if (migrate && f != null && WantsDsp(h, out var pcm) && MigrateToDsp(h, pcm!, f))
            return;
        var shelf = f == null ? EfxFit.Shelf.None
                  : _fx is EfxFx or AsaFx ? f.FallbackShelf(AlExt.DeviceRate > 0 ? AlExt.DeviceRate : 48000) : EfxFit.Shelf.None;
        if (shelf == h.Shelf)
            return;
        h.Shelf = shelf;
        ApplyFx(h);
    }

    /// <summary>Make sure a real voice runs through engine DSP: a not-yet-started voice is re-pointed
    /// at a callback buffer in place, a playing one migrates at the same sample.</summary>
    private static bool EnsureDsp(AudioHandle h)
    {
        if (h.Dsp != null)
            return true;
        if (h.Source == 0 || !AlExt.CallbackBuffers)
            return false;
        var pcm = GetSamples(h.ClipInfo);
        if (pcm == null)
            return false;
        var al = _al!;
        al.GetSourceProperty(h.Source, GetSourceInteger.SourceState, out int state);
        if (state == (int)SourceState.Initial)
        {
            var dsp = DspVoice.Create(al, pcm, h.Loop, h.StartFrame, BuildChain(h, h.FilterNow));
            if (dsp == null)
                return false;
            al.SetSourceProperty(h.Source, SourceInteger.Buffer, 0);
            al.SetSourceProperty(h.Source, SourceBoolean.Looping, false);
            al.SetSourceProperty(h.Source, SourceInteger.Buffer, (int)dsp.Buffer);
            h.Dsp = dsp;
            return true;
        }
        return MigrateToDsp(h, pcm, h.FilterNow);
    }

    /// <summary>Swap a playing static-buffer voice onto a software voice, continuing from the sample
    /// it was at (both commands land in the same mix, so there's no gap in practice).</summary>
    private static bool MigrateToDsp(AudioHandle h, ClipSamples pcm, AudioFilter? f)
    {
        var al = _al!;
        al.GetSourceProperty(h.Source, (GetSourceInteger)AlExt.AL_SAMPLE_OFFSET, out int offset);
        al.GetSourceProperty(h.Source, GetSourceInteger.SourceState, out int state);
        var dsp = DspVoice.Create(al, pcm, h.Loop, Math.Max(0, offset), BuildChain(h, f));
        if (dsp == null)
            return false;
        bool playing = state == (int)SourceState.Playing && !h.Pending;
        al.SourceStop(h.Source);
        al.SetSourceProperty(h.Source, SourceInteger.Buffer, 0);
        al.SetSourceProperty(h.Source, SourceBoolean.Looping, false);
        al.SetSourceProperty(h.Source, SourceInteger.Buffer, (int)dsp.Buffer);
        h.Dsp = dsp;
        if (h.Shelf != EfxFit.Shelf.None)
        {
            h.Shelf = EfxFit.Shelf.None;
            ApplyFx(h);
        }
        if (h.StartAt > Time)
            StartSource(h);            // still waiting for its scheduled start
        else if (playing || h.Pending)
        {
            h.Pending = false;
            al.SourcePlay(h.Source);
        }
        return true;
    }

    private static void RefreshFx()
    {
        foreach (var h in _active)
            ApplyFx(h);
    }

    private static void ApplyGains()
    {
        if (!_initialized)
            return;
        foreach (var h in _active)
            ApplyGain(h);
    }

    // ── per frame ────────────────────────────────────────────────────────────

    /// <summary>Advance fades, the muffle glide, virtual voices and ambient beds, and reap finished
    /// sounds. The engine calls this once per frame; it measures its own time step.</summary>
    public static void Update()
    {
        double now = _wall.Elapsed.TotalSeconds;
        float dt = _lastWall < 0 ? 0f : (float)Math.Min(now - _lastWall, 0.1);
        _lastWall = now;
        Update(dt);
    }

    /// <summary>Advance by an explicit time step — for tests and offline rendering.</summary>
    public static void Update(float dt)
    {
        SpatialAudio.UpdateShared();
        DrainDecoded();
        AudioStream.UpdateAll();
        WebAudioPump?.Invoke();   // BdvEngine.WebAudio: AudioContext events (onended, statechange) on this thread
        if (!_initialized)
            return;
        _clock += dt;
        double now = double.NaN;     // the device clock, read only if a scheduled voice needs it

        // Muffle glide; re-applied to every source while it moves (EFX copies filter parameters
        // at attach time, so a changed filter has to be re-attached).
        if (_muffle != _muffleTarget)
        {
            float step = dt / MathF.Max(MuffleSeconds, 1e-3f);
            _muffle = _muffle < _muffleTarget ? MathF.Min(_muffleTarget, _muffle + step)
                                              : MathF.Max(_muffleTarget, _muffle - step);
            foreach (var h in _active)
            {
                ApplyFx(h);
                ApplyGain(h);
            }
        }

        for (int i = _active.Count - 1; i >= 0; i--)
        {
            var h = _active[i];
            if (h.Stopped)
            {
                Remove(i, h);
                continue;
            }

            if (h.VolRate > 0f)
            {
                float step = h.VolRate * dt;
                h.Vol = h.Vol < h.VolTarget ? MathF.Min(h.VolTarget, h.Vol + step) : MathF.Max(h.VolTarget, h.Vol - step);
                if (h.Vol == h.VolTarget)
                {
                    h.VolRate = 0f;
                    if (h.StopWhenFaded)
                    {
                        h.Stop();
                        Remove(i, h);
                        continue;
                    }
                }
                ApplyGain(h);
            }

            if (h.GlideDur > 0f)
            {
                h.GlideT += dt;
                float t = MathF.Min(1f, h.GlideT / h.GlideDur);
                var cur = AudioFilter.Lerp(h.GlideFrom!, h.GlideTo!, t);
                if (t >= 1f)
                {
                    cur = h.GlideClears ? null : h.GlideTo;
                    h.GlideDur = 0f;
                    h.GlideFrom = h.GlideTo = null;
                }
                h.FilterNow = cur;
                ApplyFilter(h, cur);
            }

            if (h.Source == 0)
            {
                // A virtual voice's clock runs from its scheduled start.
                if (h.StartAt > 0 && double.IsNaN(now))
                    now = Time;
                if (h.StartAt <= 0 || h.StartAt <= now)
                {
                    h.StartAt = 0;
                    h.Elapsed += dt * h.Rate;
                }
            }
            else if (!h.IsPlaying())
            {
                h.Stop();
                Remove(i, h);
            }
            else if (h.EqRelative && h.EqVersion != _listenerVersion)
                ApplyPlacement(h);
        }

        StartDue();
        Rebalance();

        for (int i = _beds.Count - 1; i >= 0; i--)
        {
            var b = _beds[i];
            b.Tick(dt);
            if (b.Finished)
                _beds.RemoveAt(i);
        }
    }

    private static void Remove(int i, AudioHandle h)
    {
        _active.RemoveAt(i);
        if (_currentMusic == h)
            _currentMusic = null;
    }

    /// <summary>Real loops that fell out of earshot free their voice; virtual loops that became
    /// audible take one back — from a free slot, or from a strictly weaker voice. Strictly, so two
    /// equal sounds can't trade a voice back and forth every frame.</summary>
    private static void Rebalance()
    {
        foreach (var h in _active)
            if (!h.Stopped && h.Loop && h.Source != 0 && h.AudibleGain < MinAudibleGain * 0.5f)
                Virtualize(h);

        List<AudioHandle>? waiting = null;
        foreach (var h in _active)
            if (!h.Stopped && h.Source == 0 && h.AudibleGain >= MinAudibleGain)
                (waiting ??= new()).Add(h);
        if (waiting == null)
            return;
        waiting.Sort((a, b) => b.Priority != a.Priority ? b.Priority.CompareTo(a.Priority)
                                                        : b.AudibleGain.CompareTo(a.AudibleGain));

        int real = RealCount();
        foreach (var h in waiting)
        {
            if (real >= MaxVoices)
            {
                var victim = FindVictim(h.Priority, h.AudibleGain, VoiceSteal.Quietest);
                if (victim == null)
                    break;
                Evict(victim);
                real--;
            }
            if (Realize(h))
                real++;
        }
    }

    // ── ambience ─────────────────────────────────────────────────────────────

    internal static void AddBed(AmbientBed bed)
    {
        if (!_beds.Contains(bed))
            _beds.Add(bed);
    }

    /// <summary>Beds currently running.</summary>
    public static IReadOnlyList<AmbientBed> Beds => _beds;

    // ── inspection ───────────────────────────────────────────────────────────

    /// <summary>Every live sound, real and virtual.</summary>
    public static IReadOnlyList<AudioHandle> Voices => _active;

    public static int RealVoiceCount => RealCount();

    public static AudioStats Stats
    {
        get
        {
            int real = RealCount(), live = _active.Count(h => !h.Stopped);
            return new AudioStats(live, real, live - real, _clips.Count, _played, _skipped, _stolen, _rejected, _throttled);
        }
    }

    /// <summary>Apple backend only: a source's occlusion as the driver reports it (NaN elsewhere).
    /// The one observable the ASA path has, used by the gate.</summary>
    public static float DebugReadOcclusion(AudioHandle h)
        => _fx is AsaFx asa && h.Source != 0 ? asa.ReadOcclusion(h.Source) : float.NaN;
}
