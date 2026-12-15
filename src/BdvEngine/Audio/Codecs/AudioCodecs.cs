namespace BdvEngine;

/// <summary>A whole decoded clip: channel-planar float samples.</summary>
public sealed class DecodedAudio
{
    public int SampleRate;
    /// <summary>One array per channel, all <see cref="Frames"/> long.</summary>
    public float[][] Channels = Array.Empty<float[]>();
    public int Frames => Channels.Length > 0 ? Channels[0].Length : 0;
    public double Seconds => SampleRate > 0 ? Frames / (double)SampleRate : 0;
    public AudioFormat Format;

    /// <summary>Interleaved copy (what OpenAL buffers take).</summary>
    public float[] Interleaved()
    {
        int ch = Channels.Length, n = Frames;
        if (ch == 1)
            return (float[])Channels[0].Clone();
        var o = new float[n * ch];
        for (int c = 0; c < ch; c++)
        {
            var s = Channels[c];
            for (int i = 0, j = c; i < n; i++, j += ch)
                o[j] = s[i];
        }
        return o;
    }
}

/// <summary>
/// Native audio decoding: WAV (PCM 8/16/24/32, float), MP3 (MPEG-1/2/2.5 Layer III) and Ogg Vorbis, from bytes, a file
/// or a stream. <see cref="Decode(byte[], int)"/> decodes a whole clip — long MP3s are split across threads at frame
/// boundaries (each part restarts early enough to be bit-identical to one sequential decode).
/// <see cref="Open(Stream, bool)"/> returns a streaming <see cref="AudioDecoder"/> for music and long beds.
/// </summary>
public static class AudioCodecs
{
    /// <summary>What the bytes are (by content, not extension).</summary>
    public static AudioFormat Sniff(ReadOnlySpan<byte> b)
    {
        if (b.Length >= 12 && b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F' && b[8] == 'W' && b[9] == 'A' && b[10] == 'V' && b[11] == 'E')
            return AudioFormat.Wav;
        if (b.Length >= 4 && b[0] == 'O' && b[1] == 'g' && b[2] == 'g' && b[3] == 'S')
            return AudioFormat.Vorbis;
        if (b.Length >= 3 && b[0] == 'I' && b[1] == 'D' && b[2] == '3')
            return AudioFormat.Mp3;
        // a frame sync with a valid Layer III header in the first KB
        for (int i = 0; i + 4 <= b.Length && i < 4096; i++)
        {
            if (b[i] != 0xFF || (b[i + 1] & 0xE0) != 0xE0)
                continue;
            uint h = (uint)(b[i] << 24 | b[i + 1] << 16 | b[i + 2] << 8 | b[i + 3]);
            if (Mp3Decoder.ParseHeader(h, out _))
                return AudioFormat.Mp3;
        }
        return AudioFormat.Unknown;
    }

    /// <summary>A streaming decoder for in-memory bytes.</summary>
    public static AudioDecoder Open(byte[] data) => Sniff(data) switch
    {
        AudioFormat.Mp3 => new Mp3Decoder(data),
        AudioFormat.Vorbis => new VorbisDecoder(data),
        AudioFormat.Wav => new WavStreamDecoder(data),
        _ => throw new InvalidDataException("unrecognised audio data (expected WAV, MP3 or Ogg Vorbis)"),
    };

    /// <summary>A streaming decoder over a stream (read through a small window; a seekable stream also seeks).</summary>
    public static AudioDecoder Open(Stream s, bool ownStream = true)
    {
        Span<byte> head = stackalloc byte[4096];
        long p0 = s.CanSeek ? s.Position : 0;
        int n = 0;
        while (n < head.Length)
        {
            int r = s.Read(head.Slice(n));
            if (r <= 0)
                break;
            n += r;
        }
        if (!s.CanSeek)
            throw new NotSupportedException("AudioCodecs.Open needs a seekable stream");
        s.Position = p0;
        return Sniff(head.Slice(0, n)) switch
        {
            AudioFormat.Mp3 => new Mp3Decoder(s, ownStream),
            AudioFormat.Vorbis => new VorbisDecoder(s, ownStream),
            AudioFormat.Wav => new WavStreamDecoder(ReadAll(s, ownStream)),
            _ => throw new InvalidDataException("unrecognised audio data (expected WAV, MP3 or Ogg Vorbis)"),
        };
    }

    /// <summary>A streaming decoder for a file (opened for reading, closed with the decoder).</summary>
    public static AudioDecoder OpenFile(string path) => Open(File.OpenRead(path), true);

    private static byte[] ReadAll(Stream s, bool own)
    {
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        if (own)
            s.Dispose();
        return ms.ToArray();
    }

    /// <summary>Decode a whole file.</summary>
    public static DecodedAudio DecodeFile(string path, int threads = 0) => Decode(File.ReadAllBytes(path), threads);

    /// <summary>Decode a whole clip into exactly sized arrays. <paramref name="threads"/>: 0 = automatic (MP3 and Ogg clips longer than a few seconds
    /// use up to <see cref="Environment.ProcessorCount"/> threads), 1 = sequential.</summary>
    public static DecodedAudio Decode(byte[] data, int threads = 0)
    {
        var fmt = Sniff(data);
        if (fmt == AudioFormat.Mp3)
            return DecodeMp3(data, threads);
        if (fmt == AudioFormat.Vorbis)
            return DecodeVorbis(data, threads);
        using var d = Open(data);
        return DecodeAll(d, fmt);
    }

    internal static DecodedAudio DecodeAll(AudioDecoder d, AudioFormat fmt)
    {
        int ch = d.Channels;
        if (d.Length >= 0)
        {
            var chans = new float[ch][];
            for (int c = 0; c < ch; c++)
                chans[c] = GC.AllocateUninitializedArray<float>((int)d.Length);
            int got = 0;
            while (got < d.Length)
            {
                int n = d.ReadPlanar(chans, got, (int)d.Length - got);
                if (n == 0)
                    break;
                got += n;
            }
            if (got < d.Length)
            for (int c = 0; c < ch; c++)
                Array.Resize(ref chans[c], got);
            return new DecodedAudio { SampleRate = d.SampleRate, Channels = chans, Format = fmt };
        }
        // unknown length: grow
        var lists = new float[ch][];
        for (int c = 0; c < ch; c++)
            lists[c] = new float[1 << 16];
        int len = 0;
        while (true)
        {
            if (len + 4096 > lists[0].Length)
            for (int c = 0; c < ch; c++)
                Array.Resize(ref lists[c], lists[c].Length * 2);
            int n = d.ReadPlanar(lists, len, 4096);
            if (n == 0)
                break;
            len += n;
        }
        for (int c = 0; c < ch; c++)
            Array.Resize(ref lists[c], len);
        return new DecodedAudio { SampleRate = d.SampleRate, Channels = lists, Format = fmt };
    }

    /// <summary>MP3 frames per thread below which <see cref="Decode(byte[], int)"/> doesn't split a file (100 ≈ 2.6 s
    /// at 44.1 kHz; each extra part re-decodes a few warm-up frames, so shorter parts stop paying off).</summary>
    public static int MinFramesPerPart = 100;

    /// <summary>Ogg Vorbis samples per thread below which <see cref="Decode(byte[], int)"/> doesn't split a file
    /// (120 000 ≈ 2.5 s at 48 kHz; each part parses the headers again, ~0.2 ms, and seeks with a two-page pre-roll, ~0.6 ms).</summary>
    public static int MinVorbisFramesPerPart = 120_000;

    /// <summary>Vorbis: split the timeline into parts decoded on their own threads, each by its own decoder seeking
    /// sample-exactly to its start (a packet's output depends only on the packet before it, so a part that starts two
    /// pages early is bit-identical to a sequential decode). Falls back to sequential when a part comes up short.</summary>
    private static DecodedAudio DecodeVorbis(byte[] data, int threads)
    {
        var head = new VorbisDecoder(data);
        long total = head.Length;
        int parts = total <= 0 || threads == 1 ? 1 : (int)Math.Min(threads > 0 ? threads : Environment.ProcessorCount, total / MinVorbisFramesPerPart);
        if (parts <= 1)
        {
            try
            {
                return DecodeAll(head, AudioFormat.Vorbis);
            }
            finally { head.Dispose(); }
        }
        int ch = head.Channels;
        var chans = new float[ch][];
        for (int c = 0; c < ch; c++)
            chans[c] = GC.AllocateUninitializedArray<float>((int)total);
        bool shortPart = false;
        Parallel.For(0, parts, new ParallelOptions { MaxDegreeOfParallelism = parts }, part =>
        {
            long s0 = total * part / parts, s1 = total * (part + 1) / parts;
            var d = part == 0 ? head : new VorbisDecoder(data);
            try
            {
                if (s0 > 0)
                    d.Seek(s0);
                int pos = (int)s0;
                while (pos < s1)
                {
                    int n = d.ReadPlanar(chans, pos, (int)(s1 - pos));
                    if (n == 0)
                        break;
                    pos += n;
                }
                if (pos < s1)
                    shortPart = true;
            }
            finally { if (part != 0) d.Dispose(); }
        });
        head.Dispose();
        if (!shortPart)
            return new DecodedAudio { SampleRate = head.SampleRate, Channels = chans, Format = AudioFormat.Vorbis };
        using var seq = new VorbisDecoder(data);   // a broken / truncated stream: the sequential answer
        return DecodeAll(seq, AudioFormat.Vorbis);
    }

    private static DecodedAudio DecodeMp3(byte[] data, int threads)
    {
        var head = new Mp3Decoder(data);
        var idx = head.BuildIndex();
        int spf = head.SamplesPerFrame, ch = head.Channels;
        long total = head.Length;
        var chans = new float[ch][];
        for (int c = 0; c < ch; c++)
            chans[c] = GC.AllocateUninitializedArray<float>((int)total);
        int parts = threads == 1 ? 1 : Math.Min(threads > 0 ? threads : Environment.ProcessorCount, idx.Count / MinFramesPerPart);
        if (parts <= 1)
        {
            int got = 0;
            while (got < total)
            {
                int n = head.ReadPlanar(chans, got, (int)total - got);
                if (n == 0)
                    break;
                got += n;
            }
            if (got < total)
            foreach (var c in chans)
                Array.Clear(c, got, (int)total - got);   // truncated stream: silence
            return new DecodedAudio { SampleRate = head.SampleRate, Channels = chans, Format = AudioFormat.Mp3 };
        }
        foreach (var c in chans)
            Array.Clear(c);   // parts that hit a broken frame leave silence, not garbage
        long skip = head.SkipStart, endS = Math.Min(head.EndSample, (long)idx.Count * spf);
        var outL = chans[0];
        var outR = ch > 1 ? chans[1] : null;
        Parallel.For(0, parts, new ParallelOptions { MaxDegreeOfParallelism = parts }, part =>
        {
            int f0 = (int)((long)idx.Count * part / parts), f1 = (int)((long)idx.Count * (part + 1) / parts);
            using var dec = part == 0 ? null : new Mp3Decoder(data);
            var d = dec ?? head;
            int s = Mp3Decoder.WarmupStart(idx, f0);
            d.RestartAt(s);
            var l = new float[1152];
            var r = new float[1152];
            for (int f = s; f < f1; f++)
            {
                int n = d.DecodeFrame(l, r);
                if (n == 0)
                    break;
                if (f < f0)
                    continue;
                long t0 = (long)f * spf;                       // pre-trim timeline
                long lo = Math.Max(t0, skip), hi = Math.Min(t0 + n, endS);
                if (hi <= lo)
                    continue;
                int src = (int)(lo - t0), cnt = (int)(hi - lo);
                long dst = lo - skip;
                Array.Copy(l, src, outL, dst, cnt);
                if (outR != null)
                    Array.Copy(r, src, outR, dst, cnt);
            }
        });
        return new DecodedAudio { SampleRate = head.SampleRate, Channels = chans, Format = AudioFormat.Mp3 };
    }
}
