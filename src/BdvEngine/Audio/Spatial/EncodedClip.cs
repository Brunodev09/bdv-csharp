namespace BdvEngine;

/// <summary>
/// [malleus-memdiet] A clip kept COMPRESSED in memory (its MP3 bytes) that <see cref="SpatialAudio"/> decodes as it plays —
/// what engines call "compressed in memory" (Unity) / streamed audio (Unreal, Wwise), next to the "decompress on load"
/// float clips. A long recording costs its file's size instead of 4 bytes per sample (MALLEUS's 112 recordings over 5 s:
/// 409 MB of float PCM against ~30 MB of MP3).
/// <para>Same sound, bit for bit: every sample a voice reads equals the sample a whole decode
/// (<see cref="AudioCodecs.Decode(byte[], int)"/>) gives at that index — the decoder runs forward from where the voice is,
/// and a jump (a start offset, a loop's wrap, a silent loop catching up) re-enters through the decoder's sample-exact
/// <see cref="AudioDecoder.Seek"/>, which restarts early enough to be bit-identical to a sequential decode. The first and
/// last <see cref="Edge"/> samples are kept decoded, so the resampler's 4-tap window across a loop's seam never seeks.
/// Gate: <c>tools/check_encoded_clip.cs</c> (every sample of every clip of a folder, and mixer renders of streamed against
/// float clips: identical output).</para>
/// <para>Cost: decoding on the mixer thread, one MP3 frame (1 152 samples) every ~26–36 ms per sounding voice; a jump
/// re-decodes the 2–4 frames before it. Decoders are pooled per clip and rented on the game thread at
/// <see cref="SpatialAudio.Play"/> (nothing is allocated on the mixer thread).</para>
/// </summary>
public sealed class EncodedClip
{
    /// <summary>Samples kept decoded at each end (the resampler reads one before and two after the read position).</summary>
    public const int Edge = 8;
    /// <summary>The encoded file.</summary>
    public readonly byte[] Data;
    /// <summary>Exact length in frames (samples per channel), as a whole decode gives it.</summary>
    public readonly int Frames;
    public readonly int SampleRate, Channels;
    /// <summary>Decoded samples are clamped to [-1, 1] (as Web Audio's <c>decodeAudioData</c> does).</summary>
    public readonly bool ClampUnit;
    internal readonly float[] HeadL, HeadR, TailL, TailR;
    private readonly Stack<AudioDecoder> _pool = new();
    private static long _bytes;
    /// <summary>Encoded bytes held by every encoded clip made so far (diagnostics).</summary>
    public static long Bytes => Interlocked.Read(ref _bytes);

    private EncodedClip(byte[] data, int frames, int sr, int ch, bool clamp, float[] hl, float[] hr, float[] tl, float[] tr)
    {
        Data = data;
        Frames = frames;
        SampleRate = sr;
        Channels = ch;
        ClampUnit = clamp;
        HeadL = hl;
        HeadR = hr;
        TailL = tl;
        TailR = tr;
        Interlocked.Add(ref _bytes, data.Length);
    }

    /// <summary>An encoded clip of these bytes (MP3 only), or null when they are not MP3, are shorter than
    /// <paramref name="minSeconds"/> or fail to decode. Decodes the whole file once (on the calling thread, through a small
    /// window: no full-length array) for its exact length and its edges.</summary>
    public static EncodedClip? TryCreate(byte[] data, bool clampUnit = false, double minSeconds = 0)
    {
        if (AudioCodecs.Sniff(data) != AudioFormat.Mp3)
            return null;
        try
        {
            using var d = new Mp3Decoder(data);
            if (d.Length < 0 && minSeconds > 0)
                d.BuildIndex();   // (no Xing/LAME length: the frame count from the headers, no decoding)
            if (d.Length >= 0 && d.SampleRate > 0 && d.Length < minSeconds * d.SampleRate)
                return null;
            d.Seek(0);
            int ch = Math.Min(2, d.Channels), sr = d.SampleRate;
            if (ch < 1 || sr <= 0)
                return null;
            const int Chunk = 4608;
            var l = new float[Chunk];
            var r = new float[Chunk];
            float[] hl = new float[Edge], hr = new float[Edge], ringL = new float[Edge], ringR = new float[Edge];
            long n = 0;
            while (true)
            {
                int got = d.ReadPlanar(l, ch > 1 ? r : Span<float>.Empty);
                if (got == 0)
                    break;
                if (clampUnit)
                {
                    Clamp(l.AsSpan(0, got));
                    if (ch > 1)
                        Clamp(r.AsSpan(0, got));
                }
                for (int i = 0; i < got; i++)
                {
                    long k = n + i;
                    float a = l[i], b = ch > 1 ? r[i] : 0;
                    if (k < Edge)
                    {
                        hl[k] = a;
                        hr[k] = b;
                    }
                    ringL[k % Edge] = a;
                    ringR[k % Edge] = b;
                }
                n += got;
            }
            if (n < 4 * Edge || n > int.MaxValue || n < minSeconds * sr)
                return null;
            float[] tl = new float[Edge], tr = new float[Edge];
            for (int i = 0; i < Edge; i++)
            {
                long k = n - Edge + i;
                tl[i] = ringL[k % Edge];
                tr[i] = ringR[k % Edge];
            }
            return new EncodedClip(data, (int)n, sr, ch, clampUnit, hl, hr, tl, tr);
        }
        catch { return null; }
    }

    internal static void Clamp(Span<float> x)
    {
        for (int i = 0; i < x.Length; i++)
        {
            float v = x[i];
            x[i] = v > 1 ? 1 : v < -1 ? -1 : v;
        }
    }

    /// <summary>A decoder of this clip (pooled; game thread: a new one allocates, its seek index included).</summary>
    internal AudioDecoder Rent()
    {
        lock (_pool)
        if (_pool.Count > 0)
            return _pool.Pop();
        var d = new Mp3Decoder(Data);
        d.BuildIndex();
        return d;
    }
    internal void Return(AudioDecoder d)
    {
        lock (_pool)
            _pool.Push(d);
    }

    /// <summary>The whole clip decoded (channel arrays as a float clip holds them; for tools and fallbacks — allocates).</summary>
    public (float[] L, float[]? R) DecodeAll()
    {
        using var d = new Mp3Decoder(Data);
        var l = new float[Frames];
        var r = Channels > 1 ? new float[Frames] : null;
        int got = 0;
        while (got < Frames)
        {
            int k = d.ReadPlanar(l.AsSpan(got), r != null ? r.AsSpan(got) : Span<float>.Empty);
            if (k == 0)
                break;
            got += k;
        }
        if (ClampUnit)
        {
            Clamp(l);
            if (r != null)
                Clamp(r);
        }
        return (l, r);
    }
}
