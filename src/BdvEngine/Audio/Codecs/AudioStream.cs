using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Silk.NET.OpenAL;

namespace BdvEngine;

/// <summary>
/// A long file played while it decodes: music, ambience beds, long dialogue. A decoder thread keeps ~0.5 s of PCM
/// ahead in a ring; an OpenAL Soft callback source plays it on the mixer thread — memory is the ring plus the decoder
/// (tens of KB), not the whole clip. Loops seamlessly (the decoder seeks to 0 sample-exactly), fades, follows the bus
/// volume of its <see cref="AudioChannel"/>.
/// <code>
/// var music = AudioManager.PlayStream("assets/music/night.ogg", new() { Loop = true, Channel = AudioChannel.Music, FadeIn = 2 });
/// music.FadeTo(0.3f, 1.5f);  music.Stop(fadeSeconds: 3);
/// </code>
/// Without OpenAL Soft callback buffers the file is decoded whole and played as a normal clip.
/// </summary>
public sealed unsafe class AudioStream : IDisposable
{
    private readonly AudioDecoder _dec;
    private readonly int _ch;
    public readonly int SampleRate;
    public readonly AudioChannel Channel;
    public bool Loop;
    private readonly float[] _ring;
    private readonly int _frames;
    private long _written, _read;
    private volatile bool _ended, _stopping, _disposed;
    private float _volume = 1, _target = 1, _rate;   // fade: volume glides toward target at _rate per second
    private float _stopAfterFade;
    private uint _src, _buf;
    private int _slot;
    private Thread? _thread;
    private readonly AutoResetEvent _wake = new(false);
    private AudioHandle? _fallback;
    private static readonly List<AudioStream> _all = new();
    private static readonly AudioStream?[] _slots = new AudioStream?[64];

    /// <summary>Frames played so far (the decoder may be ahead).</summary>
    public long Position => Volatile.Read(ref _read);
    /// <summary>Total frames when known.</summary>
    public long Length => _dec.Length;
    public bool IsPlaying => _fallback != null ? _fallback.IsPlaying() : !_disposed && !(_ended && Volatile.Read(ref _written) == Volatile.Read(ref _read));
    public float Volume => _volume;

    internal AudioStream(string path, PlayOptions o)
    {
        _dec = AudioCodecs.OpenFile(path);
        _ch = Math.Min(2, _dec.Channels);
        SampleRate = _dec.SampleRate;
        Channel = o.Channel;
        Loop = o.Loop;
        _frames = Math.Max(SampleRate, 1 << 15);
        _ring = new float[_frames * 2];
        _volume = o.FadeIn > 0 ? 0 : o.Volume;
        _target = o.Volume;
        _rate = o.FadeIn > 0 ? o.Volume / o.FadeIn : 0;
        var al = AudioManager.WebAudioAL;
        if (al == null || !AlExt.CallbackBuffers)
        {
            // no streaming support: decode whole, play as a clip
            _dec.Dispose();
            string name = "stream:" + path;
            AudioManager.Load(name, path);
            _fallback = AudioManager.Play(name, o);
            return;
        }
        _thread = new Thread(Decode) { IsBackground = true, Name = "bdv audio stream", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
        // prime ~0.25 s before the source starts pulling
        for (int i = 0; i < 200 && Volatile.Read(ref _written) < SampleRate / 4 && !_ended; i++)
            Thread.Sleep(1);
        lock (_slots)
        {
            for (_slot = 1; _slot < _slots.Length && _slots[_slot] != null; _slot++)
            {
            }
            if (_slot < _slots.Length)
                _slots[_slot] = this;
        }
        al.GetError();
        _buf = al.GenBuffer();
        AlExt.BufferCallback(_buf, _ch == 2 ? AlExt.AL_FORMAT_STEREO_FLOAT32 : AlExt.AL_FORMAT_MONO_FLOAT32, SampleRate, &Fill, (void*)(nint)_slot);
        _src = al.GenSource();
        al.SetSourceProperty(_src, SourceInteger.Buffer, (int)_buf);
        al.SetSourceProperty(_src, SourceBoolean.SourceRelative, true);
        al.SetSourceProperty(_src, SourceVector3.Position, 0f, 0f, 0f);
        al.SetSourceProperty(_src, SourceFloat.RolloffFactor, 0f);
        if (AlExt.DirectChannels && AlExt.Sourcei != null)
            AlExt.Sourcei(_src, AlExt.AL_DIRECT_CHANNELS_SOFT, 1);
        ApplyGain();
        al.SourcePlay(_src);
        lock (_all)
            _all.Add(this);
    }

    private void Decode()
    {
        var l = new float[4096];
        var r = new float[4096];
        while (!_disposed)
        {
            long free = _frames - (Volatile.Read(ref _written) - Volatile.Read(ref _read));
            if (free < 4096)
            {
                _wake.WaitOne(10);
                continue;
            }
            int n = _dec.ReadPlanar(l, _ch == 2 ? r : Span<float>.Empty);
            if (n == 0)
            {
                if (Loop && !_stopping)
                {
                    _dec.Seek(0);
                    continue;
                }
                _ended = true;
                _wake.WaitOne(50);
                continue;
            }
            long w = _written;
            for (int i = 0; i < n; i++)
            {
                int q = (int)((w + i) % _frames);
                if (_ch == 2)
                {
                    _ring[q * 2] = l[i];
                    _ring[q * 2 + 1] = r[i];
                }
                else
                    _ring[q] = l[i];
            }
            Volatile.Write(ref _written, w + n);
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int Fill(void* user, void* data, int bytes)
    {
        int slot = (int)(nint)user;
        var s = slot > 0 && slot < _slots.Length ? _slots[slot] : null;
        if (s == null)
        {
            new Span<byte>(data, bytes).Clear();
            return bytes;
        }
        var o = (float*)data;
        int frames = bytes / (4 * s._ch);
        long avail = Volatile.Read(ref s._written) - Volatile.Read(ref s._read);
        int n = (int)Math.Min(avail, frames);
        long r = s._read;
        for (int i = 0; i < n; i++)
        {
            int q = (int)((r + i) % s._frames);
            if (s._ch == 2)
            {
                o[i * 2] = s._ring[q * 2];
                o[i * 2 + 1] = s._ring[q * 2 + 1];
            }
            else
                o[i] = s._ring[q];
        }
        if (n < frames)
            new Span<float>(o + n * s._ch, (frames - n) * s._ch).Clear();
        Volatile.Write(ref s._read, r + n);
        s._wake.Set();
        return bytes;
    }

    /// <summary>Glide the volume to <paramref name="volume"/> over <paramref name="seconds"/>.</summary>
    public void FadeTo(float volume, float seconds)
    {
        if (_fallback != null)
        {
            _fallback.FadeTo(volume, seconds);
            return;
        }
        _target = volume;
        _rate = seconds <= 0 ? 0 : Math.Abs(volume - _volume) / seconds;
        if (seconds <= 0)
            _volume = volume;
        ApplyGain();
    }

    /// <summary>Fade out and stop.</summary>
    public void Stop(float fadeSeconds = 0)
    {
        if (_fallback != null)
        {
            _fallback.Stop(fadeSeconds);
            return;
        }
        _stopping = true;
        if (fadeSeconds <= 0)
        {
            Dispose();
            return;
        }
        _stopAfterFade = 1;
        FadeTo(0, fadeSeconds);
    }

    private void Tick(float dt)
    {
        if (_rate > 0 && _volume != _target)
        {
            float step = _rate * dt;
            _volume = Math.Abs(_target - _volume) <= step ? _target : _volume + Math.Sign(_target - _volume) * step;
            ApplyGain();
        }
        if (_stopAfterFade > 0 && _volume <= 0)
            Dispose();
        else if (_ended && Volatile.Read(ref _written) == Volatile.Read(ref _read))
            Dispose();
    }

    private void ApplyGain()
    {
        var al = AudioManager.WebAudioAL;
        if (al != null && _src != 0)
            al.SetSourceProperty(_src, SourceFloat.Gain, Math.Min(AudioManager.MaxSourceGain, _volume * AudioManager.GetBusVolume(Channel) * AudioManager.MasterVolume));
    }

    private static readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private static double _last;

    /// <summary>Fades and end-of-stream clean-up, from <see cref="AudioManager.Update()"/>.</summary>
    internal static void UpdateAll()
    {
        double now = _clock.Elapsed.TotalSeconds;
        float dt = (float)Math.Min(0.25, now - _last);
        _last = now;
        AudioStream[] list;
        lock (_all)
        {
            if (_all.Count == 0)
                return;
            list = _all.ToArray();
        }
        foreach (var s in list)
            s.Tick(dt);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _wake.Set();
        _thread?.Join(200);
        var al = AudioManager.WebAudioAL;
        if (al != null && _src != 0)
        {
            try
            {
                al.SourceStop(_src);
                al.DeleteSource(_src);
                al.DeleteBuffer(_buf);
            }
            catch { }
        }
        _src = 0;
        lock (_slots)
        if (_slot > 0 && _slot < _slots.Length && _slots[_slot] == this)
            _slots[_slot] = null;
        lock (_all)
            _all.Remove(this);
        _dec.Dispose();
    }
}
