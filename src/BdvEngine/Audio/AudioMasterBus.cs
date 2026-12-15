using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Silk.NET.OpenAL;

namespace BdvEngine;

/// <summary>
/// The software master bus: OpenAL can't process its own final mix, so with
/// <see cref="AudioManager.MasterBus"/> on, the game's sources live on an OpenAL Soft LOOPBACK device
/// and a second, real output device pulls that mix through one callback-buffer source
/// (direct channels, unity gain). In between, the mix passes through engine DSP — the
/// <see cref="AudioCompressor"/> — exactly like the loopback test path (<see cref="AudioManager.RenderMix"/>),
/// so what the gate measures is what plays.
///
/// <para>Rendering happens on the output device's mixer thread, on demand (no extra latency beyond
/// the compressor's 6 ms look-ahead); AL calls from the game thread on the loopback context run
/// concurrently, as they do against any OpenAL mixer thread. Needs OpenAL Soft (ALC_SOFT_loopback +
/// AL_SOFT_callback_buffer); without it the engine opens the device directly and the bus reports
/// inactive.</para>
/// </summary>
internal static unsafe class AudioMasterBus
{
    private static ALContext? _alc;
    private static AL? _al;
    private static Device* _outDevice;
    private static Context* _outContext;
    private static uint _source, _buffer;
    private static Device* _loopDevice;
    private static delegate* unmanaged[Cdecl]<Device*, void*, int, void> _render;
    private static int _rate;
    private static long _frames;

    public static bool Active
    {
        get; private set;
    }
    public static int SampleRate => _rate;
    public static long FramesRendered => Interlocked.Read(ref _frames);
    public static string Info { get; private set; } = "off";

    /// <summary>Open the real output device and its pull source. The loopback device for the game is
    /// opened by the caller at the returned rate. Returns false (nothing left open) if unsupported.</summary>
    public static bool OpenOutput(ALContext alc, AL al, out int rate, out bool hrtf)
    {
        rate = 0;
        hrtf = false;
        if (!alc.IsExtensionPresent(null, "ALC_SOFT_loopback"))
        {
            Info = "unavailable (no ALC_SOFT_loopback)";
            return false;
        }
        var dev = alc.OpenDevice("");
        if (dev == null)
        {
            Info = "unavailable (no output device)";
            return false;
        }
        var ctx = alc.CreateContext(dev, null);
        if (ctx == null)
        {
            alc.CloseDevice(dev);
            Info = "unavailable (no output context)";
            return false;
        }
        alc.MakeContextCurrent(ctx);
        if (!al.IsExtensionPresent("AL_SOFT_callback_buffer") || !al.IsExtensionPresent("AL_EXT_FLOAT32"))
        {
            alc.MakeContextCurrent(null);
            alc.DestroyContext(ctx);
            alc.CloseDevice(dev);
            Info = "unavailable (no AL_SOFT_callback_buffer)";
            return false;
        }
        int r = 0;
        alc.GetContextProperty(dev, (GetContextInteger)AlExt.ALC_FREQUENCY, 1, &r);
        rate = r > 0 ? r : 48000;
        int hs = 0;
        if (alc.IsExtensionPresent(dev, "ALC_SOFT_HRTF"))
            alc.GetContextProperty(dev, (GetContextInteger)0x1993 /*ALC_HRTF_STATUS_SOFT*/, 1, &hs);
        hrtf = hs == 1 /* ALC_HRTF_ENABLED_SOFT */;
        _alc = alc;
        _al = al;
        _outDevice = dev;
        _outContext = ctx;
        _rate = rate;
        return true;
    }

    /// <summary>Start pulling from <paramref name="loopDevice"/> (rendered by <paramref name="render"/>).
    /// Leaves the OUTPUT context current; the caller switches back to the loopback context.</summary>
    public static bool Start(Device* loopDevice, delegate* unmanaged[Cdecl]<Device*, void*, int, void> render)
    {
        var al = _al!;
        _alc!.MakeContextCurrent(_outContext);
        var bufferCallback = (delegate* unmanaged[Cdecl]<uint, int, int, delegate* unmanaged[Cdecl]<void*, void*, int, int>, void*, void>)
            al.GetProcAddress("alBufferCallbackSOFT");
        al.GetError();
        _loopDevice = loopDevice;
        _render = render;
        _buffer = al.GenBuffer();
        bufferCallback(_buffer, AlExt.AL_FORMAT_STEREO_FLOAT32, _rate, &Pull, null);
        _source = al.GenSource();
        al.SetSourceProperty(_source, SourceInteger.Buffer, (int)_buffer);
        var sourcei = (delegate* unmanaged[Cdecl]<uint, int, int, void>)al.GetProcAddress("alSourcei");
        if (al.IsExtensionPresent("AL_SOFT_direct_channels"))
            sourcei(_source, AlExt.AL_DIRECT_CHANNELS_SOFT, 1);
        al.SetSourceProperty(_source, SourceBoolean.SourceRelative, true);
        al.SetSourceProperty(_source, SourceFloat.RolloffFactor, 0f);
        al.SetSourceProperty(_source, SourceFloat.Gain, 1f);
        al.SourcePlay(_source);
        bool ok = al.GetError() == AudioError.NoError;
        if (!ok)
        {
            Close();
            return false;
        }
        Active = true;
        Info = $"on ({_rate} Hz, loopback -> output)";
        return true;
    }

    public static void Close()
    {
        if (_alc == null)
        {
            Active = false;
            return;
        }
        var prev = _alc.GetCurrentContext();
        if (_outContext != null)
        {
            _alc.MakeContextCurrent(_outContext);
            if (_source != 0)
            {
                _al!.SourceStop(_source);
                _al.DeleteSource(_source);
            }
            if (_buffer != 0)
                _al!.DeleteBuffer(_buffer);
            _alc.MakeContextCurrent(prev == _outContext ? null : prev);
            _alc.DestroyContext(_outContext);
        }
        if (_outDevice != null)
            _alc.CloseDevice(_outDevice);
        _source = _buffer = 0;
        _outContext = null;
        _outDevice = null;
        _loopDevice = null;
        _render = null;
        _alc = null;
        _al = null;
        Active = false;
        Info = "off";
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int Pull(void* user, void* data, int bytes)
    {
        int frames = bytes / 8;
        try
        {
            var dev = _loopDevice;
            if (dev == null || _render == null)
            {
                new Span<byte>(data, bytes).Clear();
                return bytes;
            }
            _render(dev, data, frames);
            AudioManager.ProcessMaster((float*)data, frames, _rate);
            Interlocked.Add(ref _frames, frames);
        }
        catch { new Span<byte>(data, bytes).Clear(); }
        return bytes;   // always the full request: a short return would end the stream
    }
}
