using System.Buffers.Binary;

namespace BdvEngine;

internal static class WavDecoder
{
    public sealed class Pcm
    {
        public byte[] Data = Array.Empty<byte>();
        public int Channels;
        public int SampleRate;
        public int BitsPerSample;
        /// <summary>1 = integer PCM, 3 = IEEE float (WAVE_FORMAT_EXTENSIBLE is resolved to one of these).</summary>
        public int Format;
    }

    /// <summary>8/16-bit integer PCM only — the formats OpenAL takes directly. Anything else
    /// throws; <see cref="DecodeFloat"/> reads the rest.</summary>
    public static Pcm Decode(string path)
    {
        var pcm = Parse(path);
        if (pcm.Format != 1)
            throw new InvalidDataException($"WAV must be PCM (got format {pcm.Format}): {path}");
        if (pcm.BitsPerSample != 8 && pcm.BitsPerSample != 16)
            throw new InvalidDataException($"WAV must be 8 or 16-bit (got {pcm.BitsPerSample}): {path}");
        return pcm;
    }

    /// <summary>Any common WAV — 8/16/24/32-bit PCM or 32-bit float — as interleaved floats.</summary>
    public static (float[] samples, int sampleRate, int channels) DecodeFloat(string path)
        => DecodeFloat(Parse(path), path);

    /// <summary><see cref="DecodeFloat(string)"/> from WAV bytes in memory (WebAudio <c>decodeAudioData</c>).</summary>
    public static (float[] samples, int sampleRate, int channels) DecodeFloat(byte[] bytes)
        => DecodeFloat(Parse(bytes, "<memory>"), "<memory>");

    private static (float[] samples, int sampleRate, int channels) DecodeFloat(Pcm pcm, string path)
    {
        var d = pcm.Data;
        int bits = pcm.BitsPerSample;
        int n = d.Length / Math.Max(1, bits / 8);
        var s = new float[n];
        for (int i = 0; i < n; i++)
        {
            s[i] = (pcm.Format, bits) switch
            {
                (3, 32) => BinaryPrimitives.ReadSingleLittleEndian(d.AsSpan(i * 4)),
                (1, 8) => (d[i] - 128) / 128f,
                (1, 16) => BinaryPrimitives.ReadInt16LittleEndian(d.AsSpan(i * 2)) / 32768f,
                (1, 24) => ((d[i * 3] | (d[i * 3 + 1] << 8) | ((sbyte)d[i * 3 + 2] << 16))) / 8388608f,
                (1, 32) => BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(i * 4)) / 2147483648f,
                _ => throw new InvalidDataException($"Unsupported WAV encoding (format {pcm.Format}, {bits}-bit): {path}"),
            };
        }
        return (s, pcm.SampleRate, pcm.Channels);
    }

    private static Pcm Parse(string path) => Parse(File.ReadAllBytes(path), path);

    private static Pcm Parse(byte[] bytes, string path)
    {
        if (bytes.Length < 44)
            throw new InvalidDataException($"WAV too small: {path}");

        if (bytes[0] != 'R' || bytes[1] != 'I' || bytes[2] != 'F' || bytes[3] != 'F')
            throw new InvalidDataException($"Not a RIFF file: {path}");
        if (bytes[8] != 'W' || bytes[9] != 'A' || bytes[10] != 'V' || bytes[11] != 'E')
            throw new InvalidDataException($"Not a WAVE file: {path}");

        int p = 12;
        int audioFormat = 0, channels = 0, bits = 0;
        int sampleRate = 0;
        byte[] data = Array.Empty<byte>();

        while (p + 8 <= bytes.Length)
        {
            string id = System.Text.Encoding.ASCII.GetString(bytes, p, 4);
            int chunkSize = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(p + 4, 4));
            p += 8;
            if (id == "fmt ")
            {
                audioFormat = (ushort)BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(p, 2));
                channels = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(p + 2, 2));
                sampleRate = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(p + 4, 4));
                bits = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(p + 14, 2));
                // WAVE_FORMAT_EXTENSIBLE: the real format is the first two bytes of the sub-format GUID.
                if (audioFormat == 0xFFFE && chunkSize >= 26)
                    audioFormat = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(p + 24, 2));
            }
            else if (id == "data")
            {
                chunkSize = Math.Min(chunkSize, bytes.Length - p);
                data = new byte[chunkSize];
                Array.Copy(bytes, p, data, 0, chunkSize);
                break;
            }
            p += chunkSize + (chunkSize & 1); // chunks are word-aligned
        }

        if (channels != 1 && channels != 2)
            throw new InvalidDataException($"WAV must be mono or stereo (got {channels} ch): {path}");

        return new Pcm { Data = data, Channels = channels, SampleRate = sampleRate, BitsPerSample = bits, Format = audioFormat };
    }
}
