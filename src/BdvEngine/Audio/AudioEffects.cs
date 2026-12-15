using Silk.NET.OpenAL;

namespace BdvEngine;

/// <summary>
/// A reverb character. The EFX numbers are the standard EAX-derived presets OpenAL Soft ships
/// (efx-presets.h); the same preset also picks an Apple ASA room type and drives the offline
/// <see cref="Sound.Reverb"/> bake, so one name means roughly the same space on every backend.
/// </summary>
public sealed record ReverbPreset(
    string Name,
    float Density, float Diffusion, float Gain, float GainHF, float DecayTime, float DecayHFRatio,
    float ReflectionsGain, float ReflectionsDelay, float LateReverbGain, float LateReverbDelay,
    float AirAbsorptionGainHF = 0.9943f, float RoomRolloffFactor = 0f, bool DecayHFLimit = true)
{
    public static readonly ReverbPreset Generic = new("generic", 1f, 1f, 0.3162f, 0.8913f, 1.49f, 0.83f, 0.05f, 0.007f, 1.2589f, 0.011f);
    public static readonly ReverbPreset Room = new("room", 0.4287f, 1f, 0.3162f, 0.5929f, 0.4f, 0.83f, 0.1503f, 0.002f, 1.0629f, 0.003f);
    public static readonly ReverbPreset Hallway = new("hallway", 0.3645f, 1f, 0.3162f, 0.7079f, 1.49f, 0.59f, 0.2458f, 0.007f, 1.6615f, 0.011f);
    public static readonly ReverbPreset StoneCorridor = new("stonecorridor", 1f, 1f, 0.3162f, 0.7612f, 2.7f, 0.79f, 0.2471f, 0.013f, 1.5758f, 0.02f);
    public static readonly ReverbPreset Cave = new("cave", 1f, 1f, 0.3162f, 1f, 2.91f, 1.3f, 0.5f, 0.015f, 0.7063f, 0.022f, DecayHFLimit: false);
    public static readonly ReverbPreset Arena = new("arena", 1f, 1f, 0.3162f, 0.4477f, 7.24f, 0.33f, 0.2612f, 0.02f, 1.0186f, 0.03f);
    public static readonly ReverbPreset Forest = new("forest", 1f, 0.3f, 0.3162f, 0.0224f, 1.49f, 0.54f, 0.0525f, 0.162f, 0.7682f, 0.088f);
    public static readonly ReverbPreset Underwater = new("underwater", 0.3645f, 1f, 0.3162f, 0.01f, 1.49f, 0.1f, 0.5963f, 0.007f, 7.0795f, 0.011f);

    /// <summary>Offline equivalent for <see cref="Sound.Reverb"/>: decay, damping, pre-delay.</summary>
    public (float decay, float damp, float predelay) OfflineParams
        => (DecayTime, Math.Clamp(1f - GainHF * DecayHFRatio * 0.8f, 0.05f, 0.9f), ReflectionsDelay + LateReverbDelay);
}

/// <summary>What an effects backend can do to the mix.</summary>
internal interface IAudioFx : IDisposable
{
    string Name
    {
        get;
    }
    bool Muffle
    {
        get;
    }
    bool Reverb
    {
        get;
    }
    /// <summary>A reverb is actually running: supported, switched on, and mixed above 0.</summary>
    bool ReverbActive
    {
        get;
    }
    void SetReverb(ReverbPreset preset, float mix);
    /// <summary>Apply the current muffle (0..1), this source's reverb send (0..1) and its per-source
    /// filter approximation (<see cref="EfxFit.Shelf.None"/> when it has none).</summary>
    void ApplySource(uint source, float muffle, float send, EfxFit.Shelf shelf);
}

/// <summary>
/// OpenAL Soft's EFX (ALC_EXT_EFX): a shared low-pass filter on every source's direct path for
/// the muffle, and an auxiliary effect slot holding a reverb that every source sends into.
///
/// <para>Called through function pointers from <c>alGetProcAddress</c> rather than the
/// Silk.NET.OpenAL.Extensions.Creative package: the entry points are four-line C functions, and
/// this keeps the engine's dependencies unchanged.</para>
/// </summary>
internal sealed unsafe class EfxFx : IAudioFx
{
    private const int AL_EFFECT_TYPE = 0x8001, AL_EFFECT_REVERB = 0x0001;
    private const int AL_FILTER_TYPE = 0x8001, AL_FILTER_LOWPASS = 0x0001, AL_FILTER_BANDPASS = 0x0003;
    private const int AL_LOWPASS_GAIN = 0x0001, AL_LOWPASS_GAINHF = 0x0002;
    private const int AL_BANDPASS_GAIN = 0x0001, AL_BANDPASS_GAINLF = 0x0002, AL_BANDPASS_GAINHF = 0x0003;
    private const int AL_EFFECTSLOT_EFFECT = 0x0001, AL_EFFECTSLOT_GAIN = 0x0002;
    private const int AL_DIRECT_FILTER = 0x20005, AL_AUXILIARY_SEND_FILTER = 0x20006;
    private const int AL_REVERB_DENSITY = 0x0001, AL_REVERB_DIFFUSION = 0x0002, AL_REVERB_GAIN = 0x0003,
        AL_REVERB_GAINHF = 0x0004, AL_REVERB_DECAY_TIME = 0x0005, AL_REVERB_DECAY_HFRATIO = 0x0006,
        AL_REVERB_REFLECTIONS_GAIN = 0x0007, AL_REVERB_REFLECTIONS_DELAY = 0x0008,
        AL_REVERB_LATE_REVERB_GAIN = 0x0009, AL_REVERB_LATE_REVERB_DELAY = 0x000A,
        AL_REVERB_AIR_ABSORPTION_GAINHF = 0x000B, AL_REVERB_ROOM_ROLLOFF_FACTOR = 0x000C,
        AL_REVERB_DECAY_HFLIMIT = 0x000D;

    private readonly AL _al;
    private readonly delegate* unmanaged[Cdecl]<int, uint*, void> _genEffects, _genFilters, _genSlots;
    private readonly delegate* unmanaged[Cdecl]<int, uint*, void> _delEffects, _delFilters, _delSlots;
    private readonly delegate* unmanaged[Cdecl]<uint, int, int, void> _effecti, _filteri, _sloti, _sourcei;
    private readonly delegate* unmanaged[Cdecl]<uint, int, float, void> _effectf, _filterf, _slotf;
    private readonly delegate* unmanaged[Cdecl]<uint, int, int, int, int, void> _source3i;

    private uint _effect, _slot, _direct, _send;
    private int _directType = AL_FILTER_LOWPASS, _sendType = AL_FILTER_LOWPASS;
    private float _mix;

    public string Name => "EFX (OpenAL Soft)";
    public bool Muffle => true;
    public bool Reverb => true;
    public bool ReverbActive => _mix > 0f;

    private EfxFx(AL al)
    {
        _al = al;
        nint P(string n) => (nint)al.GetProcAddress(n);
        _genEffects = (delegate* unmanaged[Cdecl]<int, uint*, void>)P("alGenEffects");
        _delEffects = (delegate* unmanaged[Cdecl]<int, uint*, void>)P("alDeleteEffects");
        _genFilters = (delegate* unmanaged[Cdecl]<int, uint*, void>)P("alGenFilters");
        _delFilters = (delegate* unmanaged[Cdecl]<int, uint*, void>)P("alDeleteFilters");
        _genSlots = (delegate* unmanaged[Cdecl]<int, uint*, void>)P("alGenAuxiliaryEffectSlots");
        _delSlots = (delegate* unmanaged[Cdecl]<int, uint*, void>)P("alDeleteAuxiliaryEffectSlots");
        _effecti = (delegate* unmanaged[Cdecl]<uint, int, int, void>)P("alEffecti");
        _effectf = (delegate* unmanaged[Cdecl]<uint, int, float, void>)P("alEffectf");
        _filteri = (delegate* unmanaged[Cdecl]<uint, int, int, void>)P("alFilteri");
        _filterf = (delegate* unmanaged[Cdecl]<uint, int, float, void>)P("alFilterf");
        _sloti = (delegate* unmanaged[Cdecl]<uint, int, int, void>)P("alAuxiliaryEffectSloti");
        _slotf = (delegate* unmanaged[Cdecl]<uint, int, float, void>)P("alAuxiliaryEffectSlotf");
        _sourcei = (delegate* unmanaged[Cdecl]<uint, int, int, void>)P("alSourcei");
        _source3i = (delegate* unmanaged[Cdecl]<uint, int, int, int, int, void>)P("alSource3i");
    }

    private bool Complete => _genEffects != null && _delEffects != null && _genFilters != null && _delFilters != null
        && _genSlots != null && _delSlots != null && _effecti != null && _effectf != null && _filteri != null
        && _filterf != null && _sloti != null && _slotf != null && _sourcei != null && _source3i != null;

    public static EfxFx? TryCreate(AL al, ALContext alc, Device* device)
    {
        if (!alc.IsExtensionPresent(device, "ALC_EXT_EFX"))
            return null;
        var fx = new EfxFx(al);
        if (!fx.Complete)
            return null;
        al.GetError();
        uint id;
        fx._genEffects(1, &id);
        fx._effect = id;
        fx._genSlots(1, &id);
        fx._slot = id;
        fx._genFilters(1, &id);
        fx._direct = id;
        fx._genFilters(1, &id);
        fx._send = id;
        fx._effecti(fx._effect, AL_EFFECT_TYPE, AL_EFFECT_REVERB);
        fx._filteri(fx._direct, AL_FILTER_TYPE, AL_FILTER_LOWPASS);
        fx._filteri(fx._send, AL_FILTER_TYPE, AL_FILTER_LOWPASS);
        if (al.GetError() != AudioError.NoError)
        {
            fx.Dispose();
            return null;
        }
        fx.SetReverb(ReverbPreset.Generic, 0f);
        return fx;
    }

    public void SetReverb(ReverbPreset p, float mix)
    {
        _mix = Math.Clamp(mix, 0f, 1f);
        _effectf(_effect, AL_REVERB_DENSITY, p.Density);
        _effectf(_effect, AL_REVERB_DIFFUSION, p.Diffusion);
        _effectf(_effect, AL_REVERB_GAIN, p.Gain);
        _effectf(_effect, AL_REVERB_GAINHF, p.GainHF);
        _effectf(_effect, AL_REVERB_DECAY_TIME, Math.Clamp(p.DecayTime, 0.1f, 20f));
        _effectf(_effect, AL_REVERB_DECAY_HFRATIO, Math.Clamp(p.DecayHFRatio, 0.1f, 2f));
        _effectf(_effect, AL_REVERB_REFLECTIONS_GAIN, Math.Clamp(p.ReflectionsGain, 0f, 3.16f));
        _effectf(_effect, AL_REVERB_REFLECTIONS_DELAY, Math.Clamp(p.ReflectionsDelay, 0f, 0.3f));
        _effectf(_effect, AL_REVERB_LATE_REVERB_GAIN, Math.Clamp(p.LateReverbGain, 0f, 10f));
        _effectf(_effect, AL_REVERB_LATE_REVERB_DELAY, Math.Clamp(p.LateReverbDelay, 0f, 0.1f));
        _effectf(_effect, AL_REVERB_AIR_ABSORPTION_GAINHF, Math.Clamp(p.AirAbsorptionGainHF, 0.892f, 1f));
        _effectf(_effect, AL_REVERB_ROOM_ROLLOFF_FACTOR, Math.Clamp(p.RoomRolloffFactor, 0f, 10f));
        _effecti(_effect, AL_REVERB_DECAY_HFLIMIT, p.DecayHFLimit ? 1 : 0);
        // Re-attaching is what makes a slot pick up an edited effect.
        _sloti(_slot, AL_EFFECTSLOT_EFFECT, (int)_effect);
        _slotf(_slot, AL_EFFECTSLOT_GAIN, _mix);
    }

    public void ApplySource(uint source, float muffle, float send, EfxFit.Shelf shelf)
    {
        // EFX copies a filter's parameters when it is attached, so one filter object is reused:
        // set it up for this source, attach, move on. A per-source filter rides on the same direct
        // filter (its shelves multiply the muffle's); one with a low cut needs the band-pass type.
        float gain = (1f - 0.35f * muffle) * shelf.Gain;
        float gainHF = MathF.Exp(-4.5f * muffle) * shelf.GainHF;
        if (shelf.GainLF >= 1f)
        {
            SetType(_direct, ref _directType, AL_FILTER_LOWPASS);
            _filterf(_direct, AL_LOWPASS_GAIN, gain);
            _filterf(_direct, AL_LOWPASS_GAINHF, gainHF);
        }
        else
        {
            SetType(_direct, ref _directType, AL_FILTER_BANDPASS);
            _filterf(_direct, AL_BANDPASS_GAIN, gain);
            _filterf(_direct, AL_BANDPASS_GAINLF, shelf.GainLF);
            _filterf(_direct, AL_BANDPASS_GAINHF, gainHF);
        }
        _sourcei(source, AL_DIRECT_FILTER, (int)_direct);

        float sendGain = Math.Clamp(send, 0f, 1f) * shelf.Gain, sendHF = MathF.Exp(-3f * muffle) * shelf.GainHF;
        if (shelf.GainLF >= 1f)
        {
            SetType(_send, ref _sendType, AL_FILTER_LOWPASS);
            _filterf(_send, AL_LOWPASS_GAIN, sendGain);
            _filterf(_send, AL_LOWPASS_GAINHF, sendHF);
        }
        else
        {
            SetType(_send, ref _sendType, AL_FILTER_BANDPASS);
            _filterf(_send, AL_BANDPASS_GAIN, sendGain);
            _filterf(_send, AL_BANDPASS_GAINLF, shelf.GainLF);
            _filterf(_send, AL_BANDPASS_GAINHF, sendHF);
        }
        _source3i(source, AL_AUXILIARY_SEND_FILTER, send > 0f && _mix > 0f ? (int)_slot : 0, 0, (int)_send);
    }

    private void SetType(uint filter, ref int current, int type)
    {
        if (current == type)
            return;
        _filteri(filter, AL_FILTER_TYPE, type);
        current = type;
    }

    public void Dispose()
    {
        uint id;
        if (_slot != 0)
        {
            _sloti(_slot, AL_EFFECTSLOT_EFFECT, 0);
            id = _slot;
            _delSlots(1, &id);
            _slot = 0;
        }
        if (_effect != 0)
        {
            id = _effect;
            _delEffects(1, &id);
            _effect = 0;
        }
        if (_direct != 0)
        {
            id = _direct;
            _delFilters(1, &id);
            _direct = 0;
        }
        if (_send != 0)
        {
            id = _send;
            _delFilters(1, &id);
            _send = 0;
        }
    }
}

/// <summary>
/// Apple's OpenAL (the one macOS ships, and what loads on Apple Silicon while the bundled OpenAL
/// Soft native is x64-only) has no EFX, but it has ALC_EXT_ASA: a global reverb with room types and
/// per-source send, plus per-source occlusion — a low-pass in dB, which is exactly a muffle.
/// </summary>
internal sealed unsafe class AsaFx : IAudioFx
{
    private const uint ReverbOn = 0x72766F6E;          // 'rvon'
    private const uint ReverbGlobalLevel = 0x7276676C; // 'rvgl'
    private const uint ReverbRoomType = 0x72767274;    // 'rvrt'
    private const uint ReverbSendLevel = 0x7276736C;   // 'rvsl'
    private const uint Occlusion = 0x6F63636C;         // 'occl'

    private readonly delegate* unmanaged[Cdecl]<uint, void*, uint, int> _setListener;
    private readonly delegate* unmanaged[Cdecl]<uint, uint, void*, uint, int> _setSource;
    private readonly delegate* unmanaged[Cdecl]<uint, uint, void*, uint*, int> _getSource;
    private bool _reverbOn;
    private float _mix;

    public string Name => "ASA (Apple OpenAL)";
    public bool Muffle => true;
    public bool Reverb => true;
    public bool ReverbActive => _reverbOn && _mix > 0f;

    private AsaFx(ALContext alc, Device* device)
    {
        _setListener = (delegate* unmanaged[Cdecl]<uint, void*, uint, int>)alc.GetProcAddress(device, "alcASASetListener");
        _setSource = (delegate* unmanaged[Cdecl]<uint, uint, void*, uint, int>)alc.GetProcAddress(device, "alcASASetSource");
        _getSource = (delegate* unmanaged[Cdecl]<uint, uint, void*, uint*, int>)alc.GetProcAddress(device, "alcASAGetSource");
    }

    public static AsaFx? TryCreate(ALContext alc, Device* device)
    {
        if (!alc.IsExtensionPresent(device, "ALC_EXT_ASA"))
            return null;
        var fx = new AsaFx(alc, device);
        if (fx._setListener == null || fx._setSource == null)
            return null;
        return fx;
    }

    public void SetReverb(ReverbPreset p, float mix)
    {
        _mix = Math.Clamp(mix, 0f, 1f);
        if (_mix > 0f && !_reverbOn)
        {
            uint on = 1;
            _reverbOn = _setListener(ReverbOn, &on, sizeof(uint)) == 0;
        }
        if (!_reverbOn)
            return;
        int room = p.DecayTime switch
        {
            < 0.6f => 0,   // SmallRoom
            < 1.2f => 1,   // MediumRoom
            < 1.8f => 2,   // LargeRoom
            < 2.5f => 3,   // MediumHall
            < 3.5f => 4,   // LargeHall
            _ => 8,        // Cathedral
        };
        _setListener(ReverbRoomType, &room, sizeof(int));
        // Global level is in dB (-40..40); the mix maps onto -40 (off) .. 0 dB.
        float db = _mix <= 0f ? -40f : 20f * MathF.Log10(_mix);
        _setListener(ReverbGlobalLevel, &db, sizeof(float));
    }

    public void ApplySource(uint source, float muffle, float send, EfxFit.Shelf shelf)
    {
        float occ = -40f * Math.Clamp(muffle, 0f, 1f);   // dB, -100 = fully occluded
        // A per-source low-pass becomes more occlusion: its loss at 5 kHz, in dB (ASA has no high-pass).
        if (shelf.GainHF < 1f)
            occ = MathF.Max(-100f, occ + 20f * MathF.Log10(MathF.Max(shelf.GainHF, 1e-5f)));
        _setSource(Occlusion, source, &occ, sizeof(float));
        if (_reverbOn)
        {
            float lvl = Math.Clamp(send, 0f, 1f);
            _setSource(ReverbSendLevel, source, &lvl, sizeof(float));
        }
    }

    /// <summary>Read a source's occlusion back — the only way to observe this backend at all,
    /// since Apple's OpenAL can't render to a buffer.</summary>
    public float ReadOcclusion(uint source)
    {
        if (_getSource == null)
            return float.NaN;
        float v = 0;
        uint size = sizeof(float);
        return _getSource(Occlusion, source, &v, &size) == 0 ? v : float.NaN;
    }

    public void Dispose()
    {
    }
}
