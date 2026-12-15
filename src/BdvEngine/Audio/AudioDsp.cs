using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Silk.NET.OpenAL;

namespace BdvEngine;

/// <summary>
/// OpenAL Soft extension entry points the WebAudio-parity features use, fetched through
/// <c>alGetProcAddress</c> like <see cref="EfxFx"/> (no extra packages). Every flag is false on a
/// backend without the extension, and each feature degrades on its own (documented per feature).
/// </summary>
internal static unsafe class AlExt
{
    public const int AL_SAMPLE_OFFSET = 0x1025;
    public const int AL_MAX_GAIN = 0x100E;
    public const int AL_DIRECT_CHANNELS_SOFT = 0x1033;
    public const int AL_FORMAT_MONO_FLOAT32 = 0x10010, AL_FORMAT_STEREO_FLOAT32 = 0x10011;
    public const int ALC_DEVICE_CLOCK_SOFT = 0x1600;
    public const int ALC_FREQUENCY = 0x1007, ALC_REFRESH = 0x1008;
    public const int ALC_OUTPUT_MODE_SOFT = 0x19AC, ALC_STEREO_BASIC_SOFT = 0x19AE;

    public static delegate* unmanaged[Cdecl]<uint, int, int, delegate* unmanaged[Cdecl]<void*, void*, int, int>, void*, void> BufferCallback;
    public static delegate* unmanaged[Cdecl]<uint, long, void> PlayAtTime;
    public static delegate* unmanaged[Cdecl]<int, uint*, long, void> PlayAtTimev;
    public static delegate* unmanaged[Cdecl]<int, uint*, void> SourcePlayv;
    public static delegate* unmanaged[Cdecl]<Device*, int, int, long*, void> GetInteger64v;
    public static delegate* unmanaged[Cdecl]<uint, int, int, void> Sourcei;
    public static delegate* unmanaged[Cdecl]<uint, int, float, void> Sourcef;
    public static Device* ClockDevice;

    public static bool CallbackBuffers, StartDelay, DeviceClock, DirectChannels, GainAboveOne;
    /// <summary>Output is OpenAL Soft's basic (pair-wise) stereo panning — the case
    /// <see cref="PanLawMath"/> models exactly.</summary>
    public static bool BasicStereo;
    public static int DeviceRate;

    public static void Load(AL al, ALContext alc, Device* device, bool soft)
    {
        Clear();
        nint P(string n) => (nint)al.GetProcAddress(n);
        Sourcei = (delegate* unmanaged[Cdecl]<uint, int, int, void>)P("alSourcei");
        Sourcef = (delegate* unmanaged[Cdecl]<uint, int, float, void>)P("alSourcef");
        SourcePlayv = (delegate* unmanaged[Cdecl]<int, uint*, void>)P("alSourcePlayv");
        if (al.IsExtensionPresent("AL_SOFT_callback_buffer") && al.IsExtensionPresent("AL_EXT_FLOAT32"))
        {
            BufferCallback = (delegate* unmanaged[Cdecl]<uint, int, int, delegate* unmanaged[Cdecl]<void*, void*, int, int>, void*, void>)P("alBufferCallbackSOFT");
            CallbackBuffers = BufferCallback != null;
        }
        if (al.IsExtensionPresent("AL_SOFT_source_start_delay"))
        {
            PlayAtTime = (delegate* unmanaged[Cdecl]<uint, long, void>)P("alSourcePlayAtTimeSOFT");
            PlayAtTimev = (delegate* unmanaged[Cdecl]<int, uint*, long, void>)P("alSourcePlayAtTimevSOFT");
        }
        if (alc.IsExtensionPresent(device, "ALC_SOFT_device_clock"))
        {
            GetInteger64v = (delegate* unmanaged[Cdecl]<Device*, int, int, long*, void>)alc.GetProcAddress(device, "alcGetInteger64vSOFT");
            DeviceClock = GetInteger64v != null;
            ClockDevice = device;
        }
        StartDelay = PlayAtTime != null && PlayAtTimev != null && DeviceClock;
        DirectChannels = al.IsExtensionPresent("AL_SOFT_direct_channels");
        // OpenAL Soft documents source gains above 1 (AL_MAX_GAIN unclamped, AL_SOFT_gain_clamp_ex
        // reports the mixer limit); other implementations may clamp, so they get the listener headroom path.
        GainAboveOne = soft && al.IsExtensionPresent("AL_SOFT_gain_clamp_ex");
        int rate = 0;
        alc.GetContextProperty(device, (GetContextInteger)ALC_FREQUENCY, 1, &rate);
        DeviceRate = rate > 0 ? rate : 44100;
        int mode = 0;
        if (soft && alc.IsExtensionPresent(device, "ALC_SOFT_output_mode"))
            alc.GetContextProperty(device, (GetContextInteger)ALC_OUTPUT_MODE_SOFT, 1, &mode);
        BasicStereo = soft && (mode == ALC_STEREO_BASIC_SOFT || mode == 0x1501 /* plain stereo, older query */);
        al.GetError();
    }

    public static void Clear()
    {
        BufferCallback = null;
        PlayAtTime = null;
        PlayAtTimev = null;
        SourcePlayv = null;
        GetInteger64v = null;
        Sourcei = null;
        Sourcef = null;
        ClockDevice = null;
        CallbackBuffers = StartDelay = DeviceClock = DirectChannels = GainAboveOne = BasicStereo = false;
        DeviceRate = 0;
    }

    /// <summary>Device clock in nanoseconds (the start of the next mix), or -1.</summary>
    public static long ClockNs()
    {
        if (!DeviceClock || ClockDevice == null)
            return -1;
        long v = 0;
        GetInteger64v(ClockDevice, ALC_DEVICE_CLOCK_SOFT, 1, &v);
        return v;
    }
}

/// <summary>
/// Samples kept in managed memory for clips that need the software path (exact per-source filters):
/// 16-bit like the OpenAL buffer, interleaved.
/// </summary>
internal sealed class ClipSamples
{
    public readonly short[] Data;
    public readonly int Channels, SampleRate, Frames;
    public ClipSamples(short[] data, int channels, int sampleRate)
    {
        Data = data;
        Channels = channels;
        SampleRate = sampleRate;
        Frames = data.Length / channels;
    }
}

/// <summary>
/// A software voice: an OpenAL source fed through an AL_SOFT_callback_buffer, so samples pass through
/// engine DSP (WebAudio biquads) before OpenAL pans, attenuates, reverberates and resamples them as
/// usual. The callback runs on OpenAL's mixer thread (or inside <c>RenderMix</c> on the loopback
/// device); it never allocates, never locks, and reads parameters through one volatile reference
/// swapped by the game thread.
/// </summary>
internal sealed unsafe class DspVoice
{
    /// <summary>Immutable coefficient set (game thread builds, audio thread reads).</summary>
    internal sealed class Chain
    {
        public readonly Biquad.Coefs[] Stages;
        public Chain(Biquad.Coefs[] stages)
        {
            Stages = stages;
        }
    }

    /// <summary>WebAudio StereoPanner on a stereo input, as a 2x2 matrix:
    /// L' = LL·L + RL·R, R' = LR·L + RR·R (immutable; swapped by the game thread).</summary>
    internal sealed class PanMatrix
    {
        public readonly float LL, RL, LR, RR;
        public PanMatrix(float ll, float rl, float lr, float rr)
        {
            LL = ll;
            RL = rl;
            LR = lr;
            RR = rr;
        }

        /// <summary>The spec's stereo-input formula: pan ≤ 0 folds R into L, pan > 0 folds L into R.</summary>
        public static PanMatrix StereoPanner(float pan)
        {
            pan = Math.Clamp(pan, -1f, 1f);
            if (pan <= 0)
            {
                double x = pan + 1;
                return new PanMatrix(1f, (float)Math.Cos(x * Math.PI / 2), 0f, (float)Math.Sin(x * Math.PI / 2));
            }
            return new PanMatrix((float)Math.Cos(pan * Math.PI / 2), 0f, (float)Math.Sin(pan * Math.PI / 2), 1f);
        }
    }

    private const int MaxStages = 8;
    private static DspVoice?[] _slots = new DspVoice?[64];
    private static readonly Queue<int> _free = new();
    private static int _nextSlot = 1;     // slot 0 unused (a null user pointer means nothing)

    public readonly int Slot;
    public readonly uint Buffer;
    private readonly ClipSamples _pcm;
    private readonly bool _loop;
    private long _pos;                     // next clip frame to read (audio thread after start)
    private long _startFrame;
    private long _lead, _leadTotal;        // frames of silence before the clip (scheduled-start alignment)
    private volatile Chain? _chain;
    private volatile PanMatrix? _pan;
    private Chain? _applied;
    private readonly double[] _state = new double[MaxStages * 2 * 4];  // [stage][channel] x1 x2 y1 y2
    private volatile bool _ended;

    /// <summary>Clip frame the voice started from (for the playback position).</summary>
    public long StartFrame => _startFrame;
    /// <summary>Frames of silence played before the clip.</summary>
    public long LeadFrames => _leadTotal;
    public bool Ended => _ended;
    public bool Loop => _loop;
    public ClipSamples Pcm => _pcm;

    private DspVoice(int slot, uint buffer, ClipSamples pcm, bool loop, long startFrame)
    {
        Slot = slot;
        Buffer = buffer;
        _pcm = pcm;
        _loop = loop;
        _startFrame = startFrame;
        _pos = startFrame;
    }

    /// <summary>Make a voice reading <paramref name="pcm"/> from <paramref name="startFrame"/>, with its
    /// own callback buffer. Null when the extension is missing.</summary>
    public static DspVoice? Create(AL al, ClipSamples pcm, bool loop, long startFrame, Chain? chain)
    {
        if (!AlExt.CallbackBuffers)
            return null;
        al.GetError();
        uint buf = al.GenBuffer();
        if (al.GetError() != AudioError.NoError || buf == 0)
            return null;
        int slot = AllocSlot();
        var v = new DspVoice(slot, buf, pcm, loop, startFrame) { _chain = chain };
        _slots[slot] = v;
        AlExt.BufferCallback(buf, pcm.Channels == 2 ? AlExt.AL_FORMAT_STEREO_FLOAT32 : AlExt.AL_FORMAT_MONO_FLOAT32,
                             pcm.SampleRate, &Fill, (void*)(nint)slot);
        if (al.GetError() != AudioError.NoError)
        {
            _slots[slot] = null;
            _free.Enqueue(slot);
            al.DeleteBuffer(buf);
            return null;
        }
        return v;
    }

    private static int AllocSlot()
    {
        // Slots are recycled oldest-first, so one isn't reused while a just-deleted source could
        // conceivably still be finishing a mix (deletion waits for the mix anyway; this is belt and braces).
        if (_free.Count > 16)
            return _free.Dequeue();
        if (_nextSlot >= _slots.Length)
        {
            if (_free.Count > 0)
                return _free.Dequeue();
            Array.Resize(ref _slots, _slots.Length * 2);
        }
        return _nextSlot++;
    }

    /// <summary>Advance the start point before the source plays (scheduled-start grid alignment).</summary>
    public void Skip(long frames)
    {
        if (frames <= 0)
            return;
        long total = _pcm.Frames;
        _startFrame += frames;
        if (_loop && total > 0)
            _startFrame %= total;
        _pos = _startFrame;
    }

    /// <summary>Play <paramref name="frames"/> of silence before the clip (set before the source plays).</summary>
    public void Lead(long frames)
    {
        _lead = _leadTotal = Math.Max(0, frames);
    }

    /// <summary>Swap in new coefficients (takes effect at the next callback block).</summary>
    public void SetChain(Chain? chain) => _chain = chain;

    /// <summary>Stereo voices: the StereoPanner matrix (null = straight through).</summary>
    public void SetPan(PanMatrix? pan) => _pan = pan;

    /// <summary>Free the voice after its source has been deleted.</summary>
    public void Release(AL? al)
    {
        if (_slots[Slot] == this)
        {
            _slots[Slot] = null;
            _free.Enqueue(Slot);
        }
        if (al != null && Buffer != 0)
            al.DeleteBuffer(Buffer);
    }

    public static void ReleaseAll()
    {
        Array.Clear(_slots);
        _free.Clear();
        _nextSlot = 1;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int Fill(void* user, void* data, int bytes)
    {
        try
        {
            int slot = (int)(nint)user;
            var slots = _slots;
            var v = slot > 0 && slot < slots.Length ? slots[slot] : null;
            return v == null ? 0 : v.Render((float*)data, bytes);
        }
        catch { return 0; }   // an exception must never cross into the mixer
    }

    private int Render(float* outp, int bytes)
    {
        int ch = _pcm.Channels;
        int frames = bytes / (4 * ch);
        var src = _pcm.Data;
        long total = _pcm.Frames;
        int written = 0;
        const float k = 1f / 32768f;
        while (written < frames && _lead > 0)
        {
            for (int c = 0; c < ch; c++)
                outp[written * ch + c] = 0f;
            written++;
            _lead--;
        }
        while (written < frames)
        {
            if (_pos >= total)
            {
                if (!_loop || total == 0)
                    break;
                _pos %= total;
            }
            int n = (int)Math.Min(frames - written, total - _pos);
            int si = (int)(_pos * ch), di = written * ch;
            for (int i = 0; i < n * ch; i++)
                outp[di + i] = src[si + i] * k;
            _pos += n;
            written += n;
        }
        if (written < frames)
            _ended = true;

        var chain = _chain;
        if (!ReferenceEquals(chain, _applied))
        {
            if (chain == null || _applied == null || chain.Stages.Length != _applied.Stages.Length)
                Array.Clear(_state);
            _applied = chain;
        }
        if (chain != null && written > 0)
        {
            var st = chain.Stages;
            int stages = Math.Min(st.Length, MaxStages);
            for (int s = 0; s < stages; s++)
            {
                var c = st[s];
                for (int c0 = 0; c0 < ch; c0++)
                {
                    int o = (s * 2 + c0) * 4;
                    double x1 = _state[o], x2 = _state[o + 1], y1 = _state[o + 2], y2 = _state[o + 3];
                    for (int i = 0; i < written; i++)
                    {
                        int idx = i * ch + c0;
                        float x = outp[idx];
                        // Chrome: double accumulation, float output, the float fed back.
                        float y = (float)(c.B0 * x + c.B1 * x1 + c.B2 * x2 - c.A1 * y1 - c.A2 * y2);
                        outp[idx] = y;
                        x2 = x1;
                        x1 = x;
                        y2 = y1;
                        y1 = y;
                    }
                    // Flush denormals so a decayed filter doesn't cost 100x.
                    if (Math.Abs(y1) < 1e-30)
                        y1 = 0;
                    if (Math.Abs(y2) < 1e-30)
                        y2 = 0;
                    _state[o] = x1;
                    _state[o + 1] = x2;
                    _state[o + 2] = y1;
                    _state[o + 3] = y2;
                }
            }
        }
        var pm = _pan;
        if (pm != null && ch == 2)
        {
            for (int i = 0; i < written; i++)
            {
                float l = outp[2 * i], r = outp[2 * i + 1];
                outp[2 * i] = pm.LL * l + pm.RL * r;
                outp[2 * i + 1] = pm.LR * l + pm.RR * r;
            }
        }
        return written * 4 * ch;
    }
}
