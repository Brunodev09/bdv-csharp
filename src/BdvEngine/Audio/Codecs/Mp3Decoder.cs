using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.InteropServices;

namespace BdvEngine;

/// <summary>
/// MPEG-1 / MPEG-2 / MPEG-2.5 Layer III decoder ("MP3"), written for the engine: CBR, VBR and free of allocation once
/// open; mono, stereo, joint (mid/side, intensity — MPEG-1 and LSF); long, short and mixed blocks; bit reservoir; CRC
/// skipped; ID3v2 / ID3v1 / APE tags skipped; Xing/Info + LAME gapless trimming (encoder delay + 529 decoder delay at
/// the start, padding at the end — what FFmpeg, and so Chrome's <c>decodeAudioData</c>, output).
///
/// <para>Streaming: give it a <see cref="Stream"/> and it reads frames through a 64 KB window. Seeking is
/// sample-exact: it restarts a few frames early (enough to refill the bit reservoir and the filter-bank state) and
/// discards up to the target — the same rule lets <see cref="AudioCodecs.Decode(byte[], int)"/> split a long file
/// across threads with output identical to one sequential decode.</para>
///
/// <para>The hot loops (IMDCT, polyphase synthesis) are SIMD (<see cref="Vector128{T}"/>, NEON on Apple Silicon) over
/// precomputed matrices: a 3 s voice line decodes in well under a millisecond. Every vector multiply-add is an explicit
/// fused one, so results don't depend on whether the JIT has optimised the method yet (bit-identical across runs,
/// threads and seeks).</para>
/// </summary>
[SkipLocalsInit]
public sealed class Mp3Decoder : AudioDecoder
{
    public override AudioFormat Format => AudioFormat.Mp3;

    /// <summary>MPEG version of the stream: 1, 2 or 25 (2.5).</summary>
    public int MpegVersion
    {
        get; private set;
    }
    /// <summary>Samples per channel in one frame: 1152 (MPEG-1) or 576.</summary>
    public int SamplesPerFrame
    {
        get; private set;
    }
    /// <summary>Gapless info from a LAME/Xing tag (encoder delay and padding in samples); -1 when absent.</summary>
    public int EncoderDelay { get; private set; } = -1;
    /// <summary>Encoder padding at the end (samples) from the LAME tag; -1 when absent.</summary>
    public int EncoderPadding { get; private set; } = -1;
    /// <summary>The first frame carried a Xing/Info (or VBRI) header; such a frame is metadata, not audio.</summary>
    public bool HasXingHeader
    {
        get; private set;
    }
    /// <summary>Average bitrate in bits per second (from the frame index, or the first frame).</summary>
    public int Bitrate
    {
        get; private set;
    }

    private const int DecoderDelay = 529;
    private readonly ByteSource _src;
    private readonly long _audioStart, _audioEnd;   // byte range holding frames (tags excluded)
    private long _pos;                              // byte offset of the next frame
    private int _frameNo;                           // index of the next frame (Xing frame excluded)
    private readonly int _xingFrames = -1;
    private long _decoded;                          // samples decoded so far (pre-trim timeline)
    private readonly long _skipStart, _endSample;   // pre-trim timeline: keep [skipStart, endSample)
    private int _version, _srIndex, _channels;      // stream constants (from the first frame)
    private readonly List<FrameInfo>? _index;       // built on demand (seek, parallel decode)
    private bool _indexComplete;

    internal struct FrameInfo
    {
        public long Offset; public int Size, MainBytes, MainDataBegin;
    }

    // ── per-frame state (preallocated) ───────────────────────────────────────────────────────
    private readonly byte[] _res = new byte[8192 + 16];   // bit reservoir: main data of recent frames
    private int _resLen;
    private readonly Granule[,] _gr = new Granule[2, 2];
    private readonly float[][] _xr = { new float[576], new float[576] };
    private readonly float[] _gain = new float[576];
    private readonly short[] _expo = new short[576];   // FFmpeg's exponent (gain − scalefactor term + 400) per line
    private readonly float[] _tmp576 = new float[576];
    private readonly float[][] _overlap = { new float[32 * 18], new float[32 * 18] };
    private readonly float[] _sb = new float[18 * 32];               // subband samples [time][subband]
    private readonly float[][] _ring = { new float[16 * 64], new float[16 * 64] };
    private readonly int[] _ringPos = new int[2];
    private readonly float[] _sfIs = new float[2];

    private sealed class Granule
    {
        public int Part23, BigValues, GlobalGain, ScfCompress, BlockType, Region0, Region1, Preflag, ScfScale, Count1;
        public bool Switching, Mixed;
        public readonly int[] Table = new int[3], SubGain = new int[3];
        public int Scfsi;
        public int LongEnd, ShortStart;
        public readonly int[] Sf = new int[40];
    }

    /// <summary>Open an MP3 held in memory (no copy).</summary>
    public Mp3Decoder(byte[] data) : this(new ByteSource(data)) { }

    /// <summary>Open an MP3 stream; frames are read through a sliding window. <paramref name="ownStream"/>: dispose it
    /// with the decoder.</summary>
    public Mp3Decoder(Stream stream, bool ownStream = true) : this(new ByteSource(stream, ownStream)) { }

    private Mp3Decoder(ByteSource src)
    {
        _src = src;
        for (int g = 0; g < 2; g++)
        for (int c = 0; c < 2; c++)
            _gr[g, c] = new Granule();
        Mp3Huffman.EnsureBuilt();
        long start = 0, end = src.Length;
        // ID3v2 (possibly several, with footer)
        while (true)
        {
            int i = src.Ensure(start, 10, out int av);
            if (av < 10)
                break;
            var b = src.Buf;
            if (b[i] == 'I' && b[i + 1] == 'D' && b[i + 2] == '3')
            {
                int size = (b[i + 6] & 127) << 21 | (b[i + 7] & 127) << 14 | (b[i + 8] & 127) << 7 | (b[i + 9] & 127);
                start += 10 + size + ((b[i + 5] & 0x10) != 0 ? 10 : 0);
                continue;
            }
            break;
        }
        // ID3v1 / APEv2 at the end (seekable sources)
        if (end != long.MaxValue && end >= 128)
        {
            int i = src.Ensure(end - 128, 128, out int av);
            if (av == 128 && src.Buf[i] == 'T' && src.Buf[i + 1] == 'A' && src.Buf[i + 2] == 'G')
                end -= 128;
            if (end >= 32)
            {
                i = src.Ensure(end - 32, 32, out av);
                if (av == 32 && System.Text.Encoding.ASCII.GetString(src.Buf, i, 8) == "APETAGEX")
                    end -= 32 + BinaryPrimitives.ReadInt32LittleEndian(src.Buf.AsSpan(i + 12));
            }
        }
        _audioStart = start;
        _audioEnd = Math.Max(start, end);
        // first frame: sync, stream constants, Xing / LAME tag
        long p = FindFrame(_audioStart, true, out var h);
        if (p < 0)
            throw new InvalidDataException("no MPEG audio Layer III frame found");
        _version = h.Version;
        _srIndex = h.SrIndex;
        _channels = h.Channels;
        MpegVersion = h.Version == 3 ? 1 : h.Version == 2 ? 2 : 25;
        SampleRate = h.SampleRate;
        Channels = h.Channels;
        SamplesPerFrame = h.Lsf ? 576 : 1152;
        Bitrate = h.Bitrate * 1000;
        _pos = p;
        int fi = src.Ensure(p, h.FrameSize, out int fav);
        if (fav >= Math.Min(h.FrameSize, 4 + h.SideInfoBytes + 160))
        {
            int x = fi + 4 + (h.Crc ? 2 : 0) + h.SideInfoBytes;
            var b = src.Buf;
            bool xing = Tag(b, x, "Xing") || Tag(b, x, "Info");
            bool vbri = !xing && Tag(b, fi + 36, "VBRI");
            if (xing)
            {
                HasXingHeader = true;
                uint flags = BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(x + 4));
                int q = x + 8;
                if ((flags & 1) != 0)
                {
                    _xingFrames = (int)BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(q));
                    q += 4;
                }
                if ((flags & 2) != 0)
                    q += 4;
                if ((flags & 4) != 0)
                    q += 100;
                if ((flags & 8) != 0)
                    q += 4;
                if (q + 24 <= fi + fav && (Tag(b, q, "LAME") || Tag(b, q, "Lavf") || Tag(b, q, "Lavc")))
                {
                    int v = b[q + 21] << 16 | b[q + 22] << 8 | b[q + 23];
                    EncoderDelay = v >> 12;
                    EncoderPadding = v & 4095;
                }
            }
            else if (vbri)
            {
                HasXingHeader = true;
                _xingFrames = (int)BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(fi + 36 + 14));
            }
            if (HasXingHeader)
                _pos = p + h.FrameSize;
        }
        if (EncoderDelay >= 0)
        {
            _skipStart = EncoderDelay + DecoderDelay;
            _endSample = _xingFrames > 0 ? (long)_xingFrames * SamplesPerFrame + DecoderDelay - EncoderPadding : long.MaxValue;
        }
        else
        {
            _skipStart = 0;
            _endSample = long.MaxValue;
        }
        if (_xingFrames > 0)
        {
            long total = (long)_xingFrames * SamplesPerFrame;
            Length = Math.Max(0, Math.Min(total, _endSample) - _skipStart);
        }
        Block = new[] { new float[1152], new float[1152] };
        _firstFrame = _pos;
        _index = new List<FrameInfo>();
    }

    private readonly long _firstFrame;

    private static bool Tag(byte[] b, int i, string t)
        => i + 4 <= b.Length && b[i] == t[0] && b[i + 1] == t[1] && b[i + 2] == t[2] && b[i + 3] == t[3];

    // ── headers ──────────────────────────────────────────────────────────────────────────────

    internal struct Header
    {
        public int Version, SrIndex, SampleRate, Bitrate, FrameSize, Channels, Mode, ModeExt, SideInfoBytes;
        public bool Crc, Lsf;
    }

    private static readonly int[] SampleRates = { 44100, 48000, 32000, 22050, 24000, 16000, 11025, 12000, 8000 };
    private static readonly short[] Kbps1 = { 0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320 };
    private static readonly short[] Kbps2 = { 0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160 };

    internal static bool ParseHeader(uint h, out Header hd)
    {
        hd = default;
        if ((h & 0xFFE00000u) != 0xFFE00000u)
            return false;
        int ver = (int)(h >> 19) & 3, layer = (int)(h >> 17) & 3, bri = (int)(h >> 12) & 15, sri = (int)(h >> 10) & 3;
        if (ver == 1 || layer != 1 || bri == 0 || bri == 15 || sri == 3)
            return false;
        hd.Version = ver;
        hd.Lsf = ver != 3;
        hd.SrIndex = sri + (ver == 3 ? 0 : ver == 2 ? 3 : 6);
        hd.SampleRate = SampleRates[hd.SrIndex];
        hd.Bitrate = hd.Lsf ? Kbps2[bri] : Kbps1[bri];
        int pad = (int)(h >> 9) & 1;
        hd.FrameSize = (hd.Lsf ? 72 : 144) * hd.Bitrate * 1000 / hd.SampleRate + pad;
        hd.Mode = (int)(h >> 6) & 3;
        hd.ModeExt = (int)(h >> 4) & 3;
        hd.Channels = hd.Mode == 3 ? 1 : 2;
        hd.Crc = ((h >> 16) & 1) == 0;
        hd.SideInfoBytes = hd.Lsf ? (hd.Channels == 1 ? 9 : 17) : (hd.Channels == 1 ? 17 : 32);
        return true;
    }

    /// <summary>Next frame at or after <paramref name="from"/>. <paramref name="strict"/> (stream start, resync):
    /// the frame after it must be a matching header too, unless the frame ends the file.</summary>
    private long FindFrame(long from, bool strict, out Header h)
    {
        h = default;
        for (long p = from; p + 4 <= _audioEnd; p++)
        {
            int i = _src.Ensure(p, 4, out int av);
            if (av < 4)
                return -1;
            var b = _src.Buf;
            if (b[i] != 0xFF)
                continue;
            uint word = BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(i));
            if (!ParseHeader(word, out h))
                continue;
            if (!strict)
            {
                if (h.Version == _version && h.SrIndex == _srIndex && h.Channels == _channels)
                    return p;
                continue;
            }
            long next = p + h.FrameSize;
            if (next + 4 > _audioEnd)
                return p;
            int j = _src.Ensure(next, 4, out av);
            if (av < 4)
                return p;
            if (ParseHeader(BinaryPrimitives.ReadUInt32BigEndian(_src.Buf.AsSpan(j)), out var h2)
                && h2.Version == h.Version && h2.SrIndex == h.SrIndex && h2.Channels == h.Channels)
                return p;
        }
        return -1;
    }

    // ── block decoding (AudioDecoder) ───────────────────────────────────────────────────────

    protected override bool DecodeBlock()
    {
        while (true)
        {
            if (_decoded >= _endSample)
                return false;
            int n = DecodeFrame(Block[0], Block[1]);
            if (n == 0)
                return false;
            long s0 = _decoded;
            _decoded += n;
            long lo = Math.Max(s0, _skipStart), hi = Math.Min(_decoded, _endSample);
            if (hi <= lo)
                continue;
            BlockOffset = (int)(lo - s0);
            BlockCount = (int)(hi - s0);
            return true;
        }
    }

    /// <summary>Decode the next frame into <paramref name="left"/> / <paramref name="right"/> (pre-trim samples).
    /// Returns samples per channel, 0 at the end.</summary>
    internal int DecodeFrame(float[] left, float[] right)
    {
        Header h;
        while (true)
        {
            if (_pos + 4 > _audioEnd)
                return 0;
            int i = _src.Ensure(_pos, 4, out int av);
            if (av < 4)
                return 0;
            if (_src.Buf[i] == 0xFF && ParseHeader(BinaryPrimitives.ReadUInt32BigEndian(_src.Buf.AsSpan(i)), out h)
                && h.Version == _version && h.SrIndex == _srIndex && h.Channels == _channels)
                break;
            long p = FindFrame(_pos + 1, true, out h);
            if (p < 0)
                return 0;
            _pos = p;
            break;
        }
        int fi = _src.Ensure(_pos, h.FrameSize, out int fav);
        if (fav < h.FrameSize)
        {
            // truncated last frame: decode what is there (FFmpeg does too)
            if (fav < 4 + (h.Crc ? 2 : 0) + h.SideInfoBytes)
                return 0;
        }
        DecodeFrameBytes(_src.Buf, fi, Math.Min(fav, h.FrameSize), h, left, right);
        _pos += h.FrameSize;
        _frameNo++;
        return h.Lsf ? 576 : 1152;
    }

    /// <summary>Scan every frame header from the first audio frame (no decoding) — the seek / split index.</summary>
    internal List<FrameInfo> BuildIndex()
    {
        if (_indexComplete)
            return _index!;
        _index!.Clear();
        long p = _firstFrame;
        while (p + 4 <= _audioEnd)
        {
            int i = _src.Ensure(p, 8, out int av);
            if (av < 4)
                break;
            if (!(_src.Buf[i] == 0xFF && ParseHeader(BinaryPrimitives.ReadUInt32BigEndian(_src.Buf.AsSpan(i)), out var h)
                  && h.Version == _version && h.SrIndex == _srIndex && h.Channels == _channels))
            {
                long q = FindFrame(p + 1, true, out h);
                if (q < 0)
                    break;
                p = q;
                i = _src.Ensure(p, 8, out av);
            }
            if (p + 4 + (h.Crc ? 2 : 0) + h.SideInfoBytes > _audioEnd)
                break;
            i = _src.Ensure(p, 8, out av);
            int side = 4 + (h.Crc ? 2 : 0);
            var b = _src.Buf;
            int mdb = h.Lsf ? b[i + side] : (b[i + side] << 1 | b[i + side + 1] >> 7);
            _index.Add(new FrameInfo { Offset = p, Size = h.FrameSize, MainBytes = h.FrameSize - side - h.SideInfoBytes, MainDataBegin = mdb });
            p += h.FrameSize;
        }
        _indexComplete = true;
        long total = (long)_index.Count * SamplesPerFrame;
        if (_xingFrames <= 0)
            Length = Math.Max(0, Math.Min(total, _endSample) - _skipStart);
        if (_index.Count > 0)
        {
            long bytes = _index[^1].Offset + _index[^1].Size - _index[0].Offset;
            Bitrate = (int)(bytes * 8 * SampleRate / Math.Max(1, total));
        }
        return _index;
    }

    /// <summary>The frame to start decoding from so that frame <paramref name="k"/> decodes exactly as in a sequential
    /// run: frame k−1 (filter-bank overlap and synthesis history) must decode correctly, so its reservoir bytes must
    /// all come from frames we decode.</summary>
    internal static int WarmupStart(List<FrameInfo> idx, int k)
    {
        if (k <= 0)
            return 0;
        int s = k - 1;
        // frames k-1 and k need their main_data_begin bytes in the reservoir: walk back until covered
        for (int target = k; target >= k - 1 && target >= 0; target--)
        {
            if (target >= idx.Count)
                continue;
            int need = idx[target].MainDataBegin, have = 0, f = target - 1;
            while (f >= 0 && have < need)
            {
                have += idx[f].MainBytes;
                f--;
            }
            s = Math.Min(s, f + 1);
        }
        // and a margin: a stream whose main_data_begin overreaches (some encoders) decodes those frames by FFmpeg's
        // rule, which depends on what the reservoir held — after ~1.5 KB of decoded main data that has converged
        int have2 = 0, g = s - 1;
        while (g > 0 && (have2 < 1536 || s - g < 3))
        {
            have2 += idx[g].MainBytes;
            g--;
        }
        return Math.Max(0, g);
    }

    public override void Seek(long frame)
    {
        var idx = BuildIndex();
        frame = Math.Max(0, Length >= 0 ? Math.Min(frame, Length) : frame);
        long pre = frame + _skipStart;                          // pre-trim timeline
        int k = (int)Math.Min(idx.Count, pre / SamplesPerFrame);
        int s = WarmupStart(idx, k);
        ResetState();
        _pos = s < idx.Count ? idx[s].Offset : _audioEnd;
        _frameNo = s;
        _decoded = (long)s * SamplesPerFrame;
        BlockOffset = BlockCount = 0;
        Position = 0;
        // decode (and drop) frames s..k-1, then the head of frame k up to the target
        long drop = pre - _decoded;
        while (drop > 0)
        {
            int n = DecodeFrame(Block[0], Block[1]);
            if (n == 0)
                break;
            long s0 = _decoded;
            _decoded += n;
            if (_decoded > pre)
            {
                long lo = Math.Max(pre, _skipStart), hi = Math.Min(_decoded, _endSample);
                if (hi > lo)
                {
                    BlockOffset = (int)(lo - s0);
                    BlockCount = (int)(hi - s0);
                }
                break;
            }
            drop = pre - _decoded;
        }
        Position = frame;
    }

    private void ResetState()
    {
        _resLen = 0;
        Array.Clear(_overlap[0]);
        Array.Clear(_overlap[1]);
        Array.Clear(_ring[0]);
        Array.Clear(_ring[1]);
        _ringPos[0] = _ringPos[1] = 0;
    }

    /// <summary>Restart at frame <paramref name="frame"/> of the index (pre-trim timeline), state cleared.</summary>
    internal void RestartAt(int frame)
    {
        var idx = BuildIndex();
        ResetState();
        _pos = frame < idx.Count ? idx[frame].Offset : _audioEnd;
        _frameNo = frame;
        _decoded = (long)frame * SamplesPerFrame;
        BlockOffset = BlockCount = 0;
    }

    internal long SkipStart => _skipStart;
    internal long EndSample => _endSample;

    public override void Dispose() => _src.Dispose();

    // ── frame decoding ───────────────────────────────────────────────────────────────────────

    private struct Bits
    {
        public byte[] Buf;
        public int Pos;   // bit position

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly uint Peek32()
        {
            int b = Pos >> 3;
            if ((uint)(b + 8) > (uint)Buf.Length)
                return SlowPeek(b);
            ulong v = BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(Buf), b)));
            return (uint)((v << (Pos & 7)) >> 32);
        }

        /// <summary>The next 64 bits (at least 57 of them valid), MSB first.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly ulong Peek64()
        {
            int b = Pos >> 3;
            if ((uint)(b + 8) > (uint)Buf.Length)
                return (ulong)SlowPeek(b) << 32;
            ulong v = BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(Buf), b)));
            return v << (Pos & 7);
        }

        private readonly uint SlowPeek(int b)
        {
            ulong v = 0;
            for (int i = 0; i < 8; i++)
                v = v << 8 | (b + i >= 0 && b + i < Buf.Length ? Buf[b + i] : 0u);
            return (uint)((v << (Pos & 7)) >> 32);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Read(int n)
        {
            if (n == 0)
                return 0;
            uint v = Peek32() >> (32 - n);
            Pos += n;
            return (int)v;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Bit() => Read(1);
    }


    private static readonly byte[,] SlenTable = { { 0, 0, 0, 0, 3, 1, 1, 1, 2, 2, 2, 3, 3, 3, 4, 4 }, { 0, 1, 2, 3, 0, 1, 2, 3, 1, 2, 3, 1, 2, 3, 2, 3 } };
    private static readonly byte[][] Pretab = { new byte[22], new byte[] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 3, 3, 3, 2, 0 } };
    private static readonly byte[,,] LsfNsf =
    {
        { { 6, 5, 5, 5 }, { 9, 9, 9, 9 }, { 6, 9, 9, 9 } },
        { { 6, 5, 7, 3 }, { 9, 9, 12, 6 }, { 6, 9, 12, 6 } },
        { { 11, 10, 0, 0 }, { 18, 18, 0, 0 }, { 15, 18, 0, 0 } },
        { { 7, 7, 7, 0 }, { 12, 12, 12, 0 }, { 6, 15, 12, 0 } },
        { { 6, 6, 6, 3 }, { 12, 9, 9, 6 }, { 6, 12, 9, 6 } },
        { { 8, 8, 5, 0 }, { 15, 12, 9, 0 }, { 6, 18, 9, 0 } },
    };

    private void DecodeFrameBytes(byte[] buf, int fi, int avail, in Header h, float[] left, float[] right)
    {
        int nch = h.Channels, ngr = h.Lsf ? 1 : 2;
        var side = new Bits { Buf = buf, Pos = (fi + 4 + (h.Crc ? 2 : 0)) * 8 };
        int mainDataBegin;
        if (!h.Lsf)
        {
            mainDataBegin = side.Read(9);
            side.Read(nch == 1 ? 5 : 3);
            for (int ch = 0; ch < nch; ch++)
            {
                _gr[0, ch].Scfsi = 0;
                _gr[1, ch].Scfsi = side.Read(4);
            }
        }
        else
        {
            mainDataBegin = side.Read(8);
            side.Read(nch == 1 ? 1 : 2);
            for (int ch = 0; ch < nch; ch++)
                _gr[0, ch].Scfsi = 0;
        }
        bool msOnly = (h.ModeExt & 3) == 2 && h.Mode == 1;
        for (int gr = 0; gr < ngr; gr++)
            for (int ch = 0; ch < nch; ch++)
            {
                var g = _gr[gr, ch];
                g.Part23 = side.Read(12);
                g.BigValues = Math.Min(side.Read(9), 288);
                g.GlobalGain = side.Read(8);
                if (msOnly)
                    g.GlobalGain -= 2;   // the 1/√2 of mid/side folded into the gain (as FFmpeg does)
                g.ScfCompress = side.Read(h.Lsf ? 9 : 4);
                g.Switching = side.Bit() == 1;
                if (g.Switching)
                {
                    g.BlockType = side.Read(2);
                    g.Mixed = side.Bit() == 1;
                    g.Table[0] = side.Read(5);
                    g.Table[1] = side.Read(5);
                    g.Table[2] = 0;
                    for (int w = 0; w < 3; w++)
                        g.SubGain[w] = side.Read(3);
                    g.Region0 = 0;
                    g.Region1 = 0;
                    if (g.BlockType == 0)
                        g.BlockType = 1;   // reserved; treat as start block
                }
                else
                {
                    g.BlockType = 0;
                    g.Mixed = false;
                    g.Table[0] = side.Read(5);
                    g.Table[1] = side.Read(5);
                    g.Table[2] = side.Read(5);
                    g.SubGain[0] = g.SubGain[1] = g.SubGain[2] = 0;
                    g.Region0 = side.Read(4);
                    g.Region1 = side.Read(3);
                }
                g.Preflag = h.Lsf ? 0 : side.Bit();
                g.ScfScale = side.Bit();
                g.Count1 = side.Bit();
                if (g.BlockType == 2)
                {
                    if (g.Mixed)
                    {
                        g.LongEnd = h.SrIndex <= 2 ? 8 : 6;
                        g.ShortStart = 3;
                    }
                    else
                    {
                        g.LongEnd = 0;
                        g.ShortStart = 0;
                    }
                }
                else
                {
                    g.LongEnd = 22;
                    g.ShortStart = 13;
                }
            }

        // main data → reservoir
        int sideEnd = fi + 4 + (h.Crc ? 2 : 0) + h.SideInfoBytes;
        int mainLen = Math.Max(0, fi + avail - sideEnd);
        // the reservoir holds only the bytes the previous frame left unread (byte-aligned), at most 512 — FFmpeg's
        // rule, so a stream whose main_data_begin reaches into already-read data decodes as Chrome decodes it
        int startBits = (_resLen - mainDataBegin) * 8;
        Buffer.BlockCopy(buf, sideEnd, _res, _resLen, mainLen);
        _resLen += mainLen;
        Array.Clear(_res, _resLen, 16);
        var bits = new Bits { Buf = _res, Pos = Math.Max(0, startBits) };
        int virtualPos = startBits;   // < 0: the reservoir this frame refers to is not there (stream start, after a seek)

        for (int gr = 0; gr < ngr; gr++)
        {
            if (virtualPos < 0)
            {
                // FFmpeg: a granule whose data lies before the reservoir start decodes as silence (overlap only)
                // (its scalefactors read as zero too: a following granule's scfsi copies zeros, as in FFmpeg)
                for (int ch = 0; ch < nch; ch++)
                {
                    Array.Clear(_xr[ch]);
                    Array.Clear(_gr[gr, ch].Sf);
                    virtualPos += _gr[gr, ch].Part23;
                }
                if (virtualPos >= 0)
                    bits.Pos = virtualPos;
            }
            else
                for (int ch = 0; ch < nch; ch++)
                {
                    var g = _gr[gr, ch];
                    int end = bits.Pos + g.Part23;
                    if (h.Lsf)
                        ReadScalefactorsLsf(ref bits, g, ch == 1 && (h.ModeExt & 1) != 0 && h.Mode == 1);
                    else
                        ReadScalefactors(ref bits, g, gr > 0 ? _gr[0, ch] : null);
                    Exponents(g, h.SrIndex);
                    Huffman(ref bits, g, _xr[ch], end, h.SrIndex);
                    bits.Pos = end;
                }
            if (nch == 2 && h.Mode == 1)
                Stereo(_gr[gr, 0], _gr[gr, 1], h);
            for (int ch = 0; ch < nch; ch++)
            {
                var g = _gr[gr, ch];
                var xr = _xr[ch];
                Reorder(g, xr, h.SrIndex);
                Antialias(g, xr);
                Imdct(g, xr, _overlap[ch]);
                Synthesis(ch, (ch == 0 ? left : right).AsSpan(gr * 576, 576));
            }
        }
        int unread = virtualPos < 0 ? 0 : Math.Min(_resLen, (bits.Pos + 7) >> 3);
        int left2 = Math.Min(_resLen - unread, 512);
        Buffer.BlockCopy(_res, _resLen - left2, _res, 0, left2);
        _resLen = left2;
    }

    private static void ReadScalefactors(ref Bits b, Granule g, Granule? g0)
    {
        int slen1 = SlenTable[0, g.ScfCompress], slen2 = SlenTable[1, g.ScfCompress];
        var sf = g.Sf;
        int j = 0;
        if (g.BlockType == 2)
        {
            int n = g.Mixed ? 17 : 18;
            for (int i = 0; i < n; i++)
                sf[j++] = b.Read(slen1);
            for (int i = 0; i < 18; i++)
                sf[j++] = b.Read(slen2);
            sf[j++] = 0;
            sf[j++] = 0;
            sf[j++] = 0;
        }
        else
        {
            for (int k = 0; k < 4; k++)
            {
                int n = k == 0 ? 6 : 5;
                if (g0 != null && (g.Scfsi & (8 >> k)) != 0)
                    for (int i = 0; i < n; i++, j++)
                        sf[j] = g0.Sf[j];
                else
                {
                    int sl = k < 2 ? slen1 : slen2;
                    for (int i = 0; i < n; i++)
                        sf[j++] = b.Read(sl);
                }
            }
            sf[j++] = 0;
        }
        for (; j < 40; j++)
            sf[j] = 0;
    }

    private static void ReadScalefactorsLsf(ref Bits b, Granule g, bool intensityRight)
    {
        int t1 = g.BlockType == 2 ? (g.Mixed ? 2 : 1) : 0, t2;
        int sfc = g.ScfCompress;
        Span<int> slen = stackalloc int[4];
        if (intensityRight)
        {
            sfc >>= 1;
            if (sfc < 180)
            {
                Expand(slen, sfc, 6, 6, 0);
                t2 = 3;
            }
            else if (sfc < 244)
            {
                Expand(slen, sfc - 180, 4, 4, 0);
                t2 = 4;
            }
            else
            {
                Expand(slen, sfc - 244, 3, 0, 0);
                t2 = 5;
            }
        }
        else
        {
            if (sfc < 400)
            {
                Expand(slen, sfc, 5, 4, 4);
                t2 = 0;
            }
            else if (sfc < 500)
            {
                Expand(slen, sfc - 400, 5, 4, 0);
                t2 = 1;
            }
            else
            {
                Expand(slen, sfc - 500, 3, 0, 0);
                t2 = 2;
                g.Preflag = 1;
            }
        }
        var sf = g.Sf;
        int j = 0;
        for (int k = 0; k < 4; k++)
        {
            int n = LsfNsf[t2, t1, k], sl = slen[k];
            for (int i = 0; i < n; i++)
                sf[j++] = b.Read(sl);
        }
        for (; j < 40; j++)
            sf[j] = 0;

        static void Expand(Span<int> s, int v, int n1, int n2, int n3)
        {
            if (n3 != 0)
            {
                s[3] = v % n3;
                v /= n3;
            }
            else
                s[3] = 0;
            if (n2 != 0)
            {
                s[2] = v % n2;
                v /= n2;
            }
            else
                s[2] = 0;
            s[1] = v % n1;
            v /= n1;
            s[0] = v;
        }
    }

    /// <summary>Per-line dequantisation gain 2^(exponent/4) from global gain, subblock gains and scalefactors.</summary>
    private void Exponents(Granule g, int sri)
    {
        int gain = g.GlobalGain - 210, shift = g.ScfScale + 1;
        var pre = Pretab[g.Preflag];
        var bl = Mp3Tables.BandLong[sri];
        var pow = Mp3Huffman.Pow2Q;
        int line = 0;
        for (int i = 0; i < g.LongEnd; i++)
        {
            int e = gain - ((g.Sf[i] + pre[i]) << shift);
            float v = pow[Math.Clamp(e + Mp3Huffman.Pow2Bias, 0, pow.Length - 1)];
            int n = bl[i + 1] - bl[i];
            _gain.AsSpan(line, n).Fill(v);
            _expo.AsSpan(line, n).Fill((short)(e + 400));
            line += n;
        }
        if (g.ShortStart < 13)
        {
            var bs = Mp3Tables.BandShort[sri];
            int k = g.LongEnd;
            for (int i = g.ShortStart; i < 13; i++)
            {
                int n = bs[i + 1] - bs[i];
                for (int w = 0; w < 3; w++)
                {
                    int e = gain - (g.SubGain[w] << 3) - (g.Sf[k++] << shift);
                    _gain.AsSpan(line, n).Fill(pow[Math.Clamp(e + Mp3Huffman.Pow2Bias, 0, pow.Length - 1)]);
                    _expo.AsSpan(line, n).Fill((short)(e + 400));
                    line += n;
                }
            }
        }
    }

    /// <summary>Big-endian 64 bits at byte <paramref name="at"/> (zeros past the end of the buffer).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Load64(byte[] buf, int at)
    {
        if ((uint)(at + 8) > (uint)buf.Length)
            return SlowLoad64(buf, at);
        return BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(buf), at)));
    }

    private static ulong SlowLoad64(byte[] buf, int at)
    {
        ulong v = 0;
        for (int k = 0; k < 8; k++)
            v = v << 8 | ((uint)(at + k) < (uint)buf.Length ? buf[at + k] : 0u);
        return v;
    }

    /// <summary>Huffman decode + requantisation of one granule / channel. The bits live in a 64-bit register
    /// (<c>w</c>: the next <c>avail</c> bits, MSB first) refilled a few bytes at a time, so a pair's table lookup
    /// depends only on a shift of the previous pair's register — not on a reload from memory; signs and zero values
    /// are applied without branches (they are coin flips the branch predictor can't learn).</summary>
    private void Huffman(ref Bits bits, Granule g, float[] xr, int end, int sri)
    {
        byte[] buf = bits.Buf;
        int bp = bits.Pos >> 3;
        ulong w = Load64(buf, bp) << (bits.Pos & 7);
        int avail = 64 - (bits.Pos & 7);
        bp += 8;
        var pow43 = Mp3Huffman.Pow43;
        var gain = _gain;
        var expo = _expo;
        int bigEnd = g.BigValues * 2;
        int r0, r1;
        if (g.Switching)
        {
            r0 = g.BlockType == 2 ? (sri == 8 ? 72 : 36) : (sri <= 2 ? 36 : sri != 8 ? 54 : 108);
            r1 = 576;
        }
        else
        {
            var bl = Mp3Tables.BandLong[sri];
            r0 = bl[Math.Min(g.Region0 + 1, 22)];
            r1 = bl[Math.Min(g.Region0 + g.Region1 + 2, 22)];
        }
        r0 = Math.Min(r0, bigEnd);
        r1 = Math.Min(Math.Max(r1, r0), bigEnd);
        int i = 0;
        ref float xr0 = ref MemoryMarshal.GetArrayDataReference(xr);
        ref float g0 = ref MemoryMarshal.GetArrayDataReference(gain);
        ref float p43 = ref MemoryMarshal.GetArrayDataReference(pow43);
        for (int region = 0; region < 3; region++)
        {
            int stop = region == 0 ? r0 : region == 1 ? r1 : bigEnd;
            int t = g.Table[region];
            int dataId = Mp3Tables.Data[t];
            if (dataId < 0)
            {
                for (; i < stop; i++)
                    xr[i] = 0;
                continue;
            }
            var lut = Mp3Huffman.Big[dataId];
            ref int lut0 = ref MemoryMarshal.GetArrayDataReference(lut);
            int linbits = Mp3Tables.Linbits[t];
            for (; i < stop; i += 2)
            {
                if ((bp << 3) - avail >= end)
                    goto bigDone;   // part2_3 exhausted: the rest is zero (FFmpeg)
                // a pair takes ≤ 47 bits: code ≤ 19 + 2 × (linbits ≤ 13 + sign)
                if (avail < 47)
                {
                    w |= Load64(buf, bp) >> avail;
                    int k = (64 - avail) >> 3;
                    bp += k;
                    avail += k << 3;
                }
                int e = Unsafe.Add(ref lut0, (int)(w >> (64 - 8)));
                int used;
                if (e >= 0)
                    used = e >> 8;
                else
                {
                    int off = (-e) >> 4, sb = (-e) & 15;
                    e = lut[off + (int)((w << 8) >> (64 - sb))];
                    used = 8 + (e >> 8);
                }
                int x = (e >> 4) & 15, y = e & 15;
                w <<= used;
                float vx, vy;
                if (x < 15)
                    vx = Unsafe.Add(ref p43, x) * Unsafe.Add(ref g0, i);   // Pow43[0] = 0
                else
                {
                    if (linbits > 0)
                    {
                        x += (int)(w >> (64 - linbits));
                        w <<= linbits;
                        used += linbits;
                    }
                    vx = Mp3Huffman.Unscale(x, expo[i]);
                }
                int nz = (int)((uint)(-x) >> 31);                       // 1 when x != 0: a sign bit follows
                vx = BitConverter.Int32BitsToSingle(BitConverter.SingleToInt32Bits(vx) ^ (int)((uint)(w >> 63) & (uint)nz) << 31);
                w <<= nz;
                used += nz;
                if (y < 15)
                    vy = Unsafe.Add(ref p43, y) * Unsafe.Add(ref g0, i + 1);
                else
                {
                    if (linbits > 0)
                    {
                        y += (int)(w >> (64 - linbits));
                        w <<= linbits;
                        used += linbits;
                    }
                    vy = Mp3Huffman.Unscale(y, expo[i]);
                }
                nz = (int)((uint)(-y) >> 31);
                vy = BitConverter.Int32BitsToSingle(BitConverter.SingleToInt32Bits(vy) ^ (int)((uint)(w >> 63) & (uint)nz) << 31);
                w <<= nz;
                used += nz;
                avail -= used;
                Unsafe.Add(ref xr0, i) = vx;
                Unsafe.Add(ref xr0, i + 1) = vy;
            }
        }
    bigDone:
        // count1 quads
        var q = g.Count1 == 0 ? Mp3Huffman.QuadA : Mp3Huffman.QuadB;
        ref int q0 = ref MemoryMarshal.GetArrayDataReference(q);
        int lastPos = 0, endPos = -1;
        float one = pow43[1];
        while (i <= 572)
        {
            int pos = (bp << 3) - avail;
            if (pos >= end)
            {
                if (pos > end && lastPos != 0)
                {
                    i -= 4;
                    pos = lastPos;
                }
                endPos = pos;
                break;
            }
            lastPos = pos;
            if (avail < 10)
            {
                w |= Load64(buf, bp) >> avail;
                int k = (64 - avail) >> 3;
                bp += k;
                avail += k << 3;
            }
            int e = Unsafe.Add(ref q0, (int)(w >> (64 - 6)));   // count1 codes are ≤ 6 bits: always first level
            int used = e >> 8, code = e & 15;
            w <<= used;
            for (int k = 0; k < 4; k++)
            {
                int nz = (code >> (3 - k)) & 1;
                int v = BitConverter.SingleToInt32Bits(one * Unsafe.Add(ref g0, i + k)) & -nz;
                v ^= (int)((uint)(w >> 63) & (uint)nz) << 31;
                Unsafe.Add(ref xr0, i + k) = BitConverter.Int32BitsToSingle(v);
                w <<= nz;
                used += nz;
            }
            avail -= used;
            i += 4;
        }
        if (i < 0)
            i = 0;
        Array.Clear(xr, i, 576 - i);
        bits.Pos = endPos >= 0 ? endPos : (bp << 3) - avail;
    }

    private static readonly float Isqrt2 = (float)(1 / Math.Sqrt(2));

    private void Stereo(Granule g0, Granule g1, in Header h)
    {
        float[] t0 = _xr[0], t1 = _xr[1];
        bool ms = (h.ModeExt & 2) != 0;
        if ((h.ModeExt & 1) == 0)
        {
            if (ms)
                for (int i = 0; i < 576; i++)
                {
                    float a = t0[i], b = t1[i];
                    t0[i] = a + b;
                    t1[i] = a - b;
                }
            return;
        }
        // intensity stereo (+ mid/side below the intensity bound), FFmpeg's compute_stereo
        float[,] isTab;
        int sfMax;
        if (!h.Lsf)
        {
            isTab = Mp3Huffman.IsTable;
            sfMax = 7;
        }
        else
        {
            isTab = (g1.ScfCompress & 1) == 0 ? Mp3Huffman.IsLsf0 : Mp3Huffman.IsLsf1;
            sfMax = 16;
        }
        var bs = Mp3Tables.BandShort[h.SrIndex];
        var bl = Mp3Tables.BandLong[h.SrIndex];
        int p = 576;
        Span<bool> nzShort = stackalloc bool[3];
        nzShort.Clear();
        int k = (13 - g1.ShortStart) * 3 + g1.LongEnd - 3;
        for (int i = 12; i >= g1.ShortStart; i--)
        {
            if (i != 11)
                k -= 3;
            int len = bs[i + 1] - bs[i];
            for (int l = 2; l >= 0; l--)
            {
                p -= len;
                bool doMs = true;
                if (!nzShort[l])
                {
                    bool nz = false;
                    for (int j = 0; j < len; j++)
                    if (t1[p + j] != 0)
                    {
                        nz = true;
                        break;
                    }
                    if (nz)
                        nzShort[l] = true;
                    else
                    {
                        int sf = g1.Sf[k + l];
                        if (sf < sfMax)
                        {
                            float v1 = isTab[0, sf], v2 = isTab[1, sf];
                            for (int j = 0; j < len; j++)
                            {
                                float a = t0[p + j];
                                t0[p + j] = a * v1;
                                t1[p + j] = a * v2;
                            }
                            doMs = false;
                        }
                    }
                }
                if (doMs && ms)
                    MsBand(t0, t1, p, len);
            }
        }
        bool nzLong = nzShort[0] | nzShort[1] | nzShort[2];
        for (int i = g1.LongEnd - 1; i >= 0; i--)
        {
            int len = bl[i + 1] - bl[i];
            p -= len;
            bool doMs = true;
            if (!nzLong)
            {
                bool nz = false;
                for (int j = 0; j < len; j++)
                if (t1[p + j] != 0)
                {
                    nz = true;
                    break;
                }
                if (nz)
                    nzLong = true;
                else
                {
                    int sf = g1.Sf[i == 21 ? 20 : i];
                    if (sf < sfMax)
                    {
                        float v1 = isTab[0, sf], v2 = isTab[1, sf];
                        for (int j = 0; j < len; j++)
                        {
                            float a = t0[p + j];
                            t0[p + j] = a * v1;
                            t1[p + j] = a * v2;
                        }
                        doMs = false;
                    }
                }
            }
            if (doMs && ms)
                MsBand(t0, t1, p, len);
        }

        static void MsBand(float[] a, float[] b, int p, int len)
        {
            for (int j = 0; j < len; j++)
            {
                float x = a[p + j], y = b[p + j];
                a[p + j] = (x + y) * Isqrt2;
                b[p + j] = (x - y) * Isqrt2;
            }
        }
    }

    private void Reorder(Granule g, float[] xr, int sri)
    {
        if (g.BlockType != 2)
            return;
        var bs = Mp3Tables.BandShort[sri];
        int p = g.Mixed ? (sri != 8 ? 36 : 72) : 0;
        var tmp = _tmp576;
        for (int i = g.ShortStart; i < 13; i++)
        {
            int len = bs[i + 1] - bs[i];
            int d = 0;
            for (int j = 0; j < len; j++)
            {
                tmp[d++] = xr[p + j];
                tmp[d++] = xr[p + len + j];
                tmp[d++] = xr[p + 2 * len + j];
            }
            Array.Copy(tmp, 0, xr, p, 3 * len);
            p += 3 * len;
        }
    }

    private static void Antialias(Granule g, float[] xr)
    {
        int n;
        if (g.BlockType == 2)
        {
            if (!g.Mixed)
                return;
            n = 1;
        }
        else
            n = 31;
        var cs = Mp3Huffman.Cs;
        var ca = Mp3Huffman.Ca;
        for (int sb = 1; sb <= n; sb++)
        {
            int p = sb * 18;
            for (int i = 0; i < 8; i++)
            {
                float a = xr[p - 1 - i], b = xr[p + i];
                xr[p - 1 - i] = a * cs[i] - b * ca[i];
                xr[p + i] = a * ca[i] + b * cs[i];
            }
        }
    }

    /// <summary>IMDCT + window + overlap-add + frequency inversion for all 32 subbands, into <see cref="_sb"/>
    /// ([time][subband]).</summary>
    private void Imdct(Granule g, float[] xr, float[] overlap)
    {
        // last subband with any non-zero line
        int last = 575;
        while (last >= 0 && xr[last] == 0)
            last--;
        int sbLimit = last < 0 ? 0 : last / 18 + 1;
        int longEnd = g.BlockType == 2 ? (g.Mixed ? 2 : 0) : 32;
        Span<float> y = stackalloc float[36];
        for (int sb = 0; sb < 32; sb++)
        {
            var ov = overlap.AsSpan(sb * 18, 18);
            bool odd = (sb & 1) != 0;
            if (sb >= sbLimit)
            {
                for (int t = 0; t < 18; t++)
                {
                    float v = ov[t];
                    _sb[t * 32 + sb] = odd && (t & 1) != 0 ? -v : v;
                }
                ov.Clear();
                continue;
            }
            var x = xr.AsSpan(sb * 18, 18);
            if (sb < longEnd)
            {
                int wt = g.BlockType == 2 ? 0 : g.BlockType;
                Mp3Huffman.Imdct36(x, y, Mp3Huffman.Win[wt]);
            }
            else
                Mp3Huffman.Imdct12x3(x, y);
            for (int t = 0; t < 18; t++)
            {
                float v = y[t] + ov[t];
                _sb[t * 32 + sb] = odd && (t & 1) != 0 ? -v : v;
                ov[t] = y[18 + t];
            }
        }
    }

    /// <summary>Polyphase synthesis: 18 time slots of 32 subband samples → 576 PCM samples. The matrixing is a fast
    /// 32-point DCT-II (Lee's recursion) run on four time slots at once, one per SIMD lane; the 512-tap window is SIMD
    /// over output samples.</summary>
    private void Synthesis(int ch, Span<float> pcm)
    {
        var ring = _ring[ch];
        var win = Mp3Huffman.SynthWindow;   // D, 512
        int rp = _ringPos[ch];
        Span<Vector128<float>> x = stackalloc Vector128<float>[32];
        Span<Vector128<float>> tmp = stackalloc Vector128<float>[32];
        Span<float> xs = stackalloc float[32 * 4];
        for (int t0 = 0; t0 < 18; t0 += 4)
        {
            int nt = Math.Min(4, 18 - t0);
            // gather: x[k] lane l = subband k of slot t0 + l
            for (int k = 0; k < 32; k++)
            {
                float a0 = _sb[t0 * 32 + k];
                float a1 = nt > 1 ? _sb[(t0 + 1) * 32 + k] : 0;
                float a2 = nt > 2 ? _sb[(t0 + 2) * 32 + k] : 0;
                float a3 = nt > 3 ? _sb[(t0 + 3) * 32 + k] : 0;
                x[k] = Vector128.Create(a0, a1, a2, a3);
            }
            Mp3Huffman.Dct32(x, tmp);
            for (int k = 0; k < 32; k++)
                x[k].CopyTo(xs.Slice(k * 4, 4));
            for (int l = 0; l < nt; l++)
            {
                // V into the ring slot. u[i] = X[16+i] (V[0..15]), u[16+j] = −X[j] (V[48..63]); V[16] = 0;
                // V[17..32] = −V[15..0]; V[33..47] = V[63..49]
                rp = (rp - 1) & 15;
                var v = ring.AsSpan(rp * 64, 64);
                for (int i = 0; i < 16; i++)
                {
                    float hi = xs[(16 + i) * 4 + l], lo = -xs[i * 4 + l];
                    v[i] = hi;
                    v[32 - i] = -hi;
                    v[48 + i] = lo;
                }
                v[16] = 0;
                for (int j = 0; j < 15; j++)
                    v[33 + j] = v[63 - j];
                // out[j] = Σ_i V_{t-2i}[j]·D[64i+j] + V_{t-2i-1}[32+j]·D[64i+32+j]: eight accumulators hold the 32 outputs
                ref float ringRef = ref ring[0];
                ref float wr = ref win[0];
                Vector128<float> o0 = default, o1 = default, o2 = default, o3 = default, o4 = default, o5 = default, o6 = default, o7 = default;
                for (int i = 0; i < 8; i++)
                {
                    ref float va = ref Unsafe.Add(ref ringRef, ((rp + 2 * i) & 15) * 64);
                    ref float vb = ref Unsafe.Add(ref ringRef, ((rp + 2 * i + 1) & 15) * 64 + 32);
                    ref float da = ref Unsafe.Add(ref wr, 64 * i);
                    ref float db = ref Unsafe.Add(ref wr, 64 * i + 32);
                    o0 = Vector128.FusedMultiplyAdd(Vector128.LoadUnsafe(ref vb, 0), Vector128.LoadUnsafe(ref db, 0), Vector128.FusedMultiplyAdd(Vector128.LoadUnsafe(ref va, 0), Vector128.LoadUnsafe(ref da, 0), o0));
                    o1 = Vector128.FusedMultiplyAdd(Vector128.LoadUnsafe(ref vb, 4), Vector128.LoadUnsafe(ref db, 4), Vector128.FusedMultiplyAdd(Vector128.LoadUnsafe(ref va, 4), Vector128.LoadUnsafe(ref da, 4), o1));
                    o2 = Vector128.FusedMultiplyAdd(Vector128.LoadUnsafe(ref vb, 8), Vector128.LoadUnsafe(ref db, 8), Vector128.FusedMultiplyAdd(Vector128.LoadUnsafe(ref va, 8), Vector128.LoadUnsafe(ref da, 8), o2));
                    o3 = Vector128.FusedMultiplyAdd(Vector128.LoadUnsafe(ref vb, 12), Vector128.LoadUnsafe(ref db, 12), Vector128.FusedMultiplyAdd(Vector128.LoadUnsafe(ref va, 12), Vector128.LoadUnsafe(ref da, 12), o3));
                    o4 = Vector128.FusedMultiplyAdd(Vector128.LoadUnsafe(ref vb, 16), Vector128.LoadUnsafe(ref db, 16), Vector128.FusedMultiplyAdd(Vector128.LoadUnsafe(ref va, 16), Vector128.LoadUnsafe(ref da, 16), o4));
                    o5 = Vector128.FusedMultiplyAdd(Vector128.LoadUnsafe(ref vb, 20), Vector128.LoadUnsafe(ref db, 20), Vector128.FusedMultiplyAdd(Vector128.LoadUnsafe(ref va, 20), Vector128.LoadUnsafe(ref da, 20), o5));
                    o6 = Vector128.FusedMultiplyAdd(Vector128.LoadUnsafe(ref vb, 24), Vector128.LoadUnsafe(ref db, 24), Vector128.FusedMultiplyAdd(Vector128.LoadUnsafe(ref va, 24), Vector128.LoadUnsafe(ref da, 24), o6));
                    o7 = Vector128.FusedMultiplyAdd(Vector128.LoadUnsafe(ref vb, 28), Vector128.LoadUnsafe(ref db, 28), Vector128.FusedMultiplyAdd(Vector128.LoadUnsafe(ref va, 28), Vector128.LoadUnsafe(ref da, 28), o7));
                }
                ref float op = ref pcm[(t0 + l) * 32];
                o0.StoreUnsafe(ref op, 0);
                o1.StoreUnsafe(ref op, 4);
                o2.StoreUnsafe(ref op, 8);
                o3.StoreUnsafe(ref op, 12);
                o4.StoreUnsafe(ref op, 16);
                o5.StoreUnsafe(ref op, 20);
                o6.StoreUnsafe(ref op, 24);
                o7.StoreUnsafe(ref op, 28);
            }
        }
        _ringPos[ch] = rp;
    }
}

/// <summary>Shared constant tables for <see cref="Mp3Decoder"/>: Huffman lookup tables (built once from the code
/// tables), dequantisation powers, stereo tables, IMDCT and synthesis matrices.</summary>
[SkipLocalsInit]
internal static class Mp3Huffman
{
    public static int[][] Big = Array.Empty<int[]>();
    public static int[] QuadA = Array.Empty<int>(), QuadB = Array.Empty<int>();
    public static float[] Pow43 = Array.Empty<float>();
    public const int Pow2Bias = 768;
    public static float[] Pow2Q = Array.Empty<float>();
    // values ≥ 15: FFmpeg's l3_unscale — x^(4/3)·2^(exponent/4) rounded to an integer in its fixed-point scale
    // (2^28 / 1.759 above ours); matching that rounding keeps loud passages within float tolerance of Chrome
    private const double ImdctScalar = 1.759;
    private static uint[] _t43Value = Array.Empty<uint>();
    private static sbyte[] _t43Exp = Array.Empty<sbyte>();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Unscale(int value, int exponent)
    {
        int k = 4 * Math.Min(value, 8206) + (exponent & 3);
        int e = _t43Exp[k] - (exponent >> 2);
        ulong m = _t43Value[k];
        if (e > 31)
            return 0;
        if (e > 0)
            m = (m + ((1UL << e) >> 1)) >> e;
        else
            m <<= -e;
        return (float)((double)m * (ImdctScalar / (1 << 28)));
    }
    public static float[,] IsTable = new float[2, 16], IsLsf0 = new float[2, 16], IsLsf1 = new float[2, 16];
    public static float[] Cs = new float[8], Ca = new float[8];
    public static float[][] Win = new float[4][];
    public static float[] Imdct36Cos = new float[18 * 20];   // [k][20] (18 unique outputs padded to 20)
    public static float[] Imdct12Cos = new float[6 * 6];      // [k][6 unique outputs]
    public static float[] Win12 = new float[12];
    public static float[] SynthMatrix = new float[32 * 32];
    public static float[] SynthWindow = new float[512];
    private static readonly object _lock = new();
    private static volatile bool _built;

    public static void EnsureBuilt()
    {
        if (_built)
            return;
        lock (_lock)
        {
            if (_built)
                return;
            Build();
            _built = true;
        }
    }

    // lookup table entry: leaf = (len << 8) | symbol (len ≥ 1); subtable = −((offset << 4) | bits)

    private static int[] BuildLut(ushort[] codes, byte[] lens, int l1)
    {
        int n = codes.Length;
        // first level
        var lut = new List<int>(new int[1 << l1]);
        var subBits = new Dictionary<int, int>();
        for (int s = 0; s < n; s++)
        {
            int len = lens[s];
            if (len == 0)
                continue;
            if (len > l1)
            {
                int prefix = codes[s] >> (len - l1);
                subBits[prefix] = Math.Max(subBits.GetValueOrDefault(prefix), len - l1);
            }
        }
        var subOffset = new Dictionary<int, int>();
        foreach (var (prefix, bits) in subBits.OrderBy(kv => kv.Key))
        {
            subOffset[prefix] = lut.Count;
            lut[prefix] = -((lut.Count << 4) | bits);
            lut.AddRange(new int[1 << bits]);
        }
        for (int s = 0; s < n; s++)
        {
            int len = lens[s];
            if (len == 0)
                continue;
            int code = codes[s];
            if (len <= l1)
            {
                int first = code << (l1 - len), count = 1 << (l1 - len);
                for (int k = 0; k < count; k++)
                    lut[first + k] = (len << 8) | s;
            }
            else
            {
                int prefix = code >> (len - l1), sl = len - l1, bits = subBits[prefix], off = subOffset[prefix];
                int suffix = code & ((1 << sl) - 1);
                int first = suffix << (bits - sl), count = 1 << (bits - sl);
                for (int k = 0; k < count; k++)
                    lut[off + first + k] = (sl << 8) | s;
            }
        }
        return lut.ToArray();
    }

    private static void Build()
    {
        var big = new int[25][];
        foreach (int id in Mp3Tables.Data.Distinct())
        {
            if (id < 0)
                continue;
            var (codes, lens, dim) = TableData(id);
            // symbol index x*dim + y → stored symbol (x << 4) | y
            var c16 = new ushort[256];
            var l16 = new byte[256];
            for (int x = 0; x < dim; x++)
                for (int y = 0; y < dim; y++)
                {
                    c16[x * 16 + y] = codes[x * dim + y];
                    l16[x * 16 + y] = lens[x * dim + y];
                }
            big[id] = BuildLut(c16, l16, 8);
        }
        Big = big;
        QuadA = BuildLut(Mp3Tables.CodesA, Mp3Tables.LensA, 6);
        QuadB = BuildLut(Mp3Tables.CodesB, Mp3Tables.LensB, 6);

        {
            const int size = (8191 + 16) * 4;
            _t43Value = new uint[size];
            _t43Exp = new sbyte[size];
            double[] exp2Lut = { 1.0, 1.18920711500272106672, Math.Sqrt(2), 1.68179283050742908606 };
            double pow43Val = 0;
            for (int i = 1; i < size; i++)
            {
                double value = i / 4;
                if ((i & 3) == 0)
                    pow43Val = value / ImdctScalar * Math.Cbrt(value);
                double f = pow43Val * exp2Lut[i & 3];
                int e = 0;
                double fm = 0;
                if (f != 0)
                {
                    e = Math.ILogB(f) + 1;
                    fm = Math.ScaleB(f, -e);
                }
                long m = (long)Math.Round(fm * (1L << 31), MidpointRounding.ToEven);
                e += 23 - 31 + 5 - 100;
                _t43Value[i] = (uint)m;
                _t43Exp[i] = (sbyte)(-e);
            }
        }
        Pow43 = new float[8207];
        for (int i = 0; i < Pow43.Length; i++)
            Pow43[i] = (float)Math.Pow(i, 4.0 / 3.0);
        Pow2Q = new float[Pow2Bias + 128];
        for (int i = 0; i < Pow2Q.Length; i++)
            Pow2Q[i] = (float)Math.Pow(2, (i - Pow2Bias) / 4.0);

        // intensity stereo, MPEG-1: ratio tan(p·π/12) → L = r/(1+r), R = 1/(1+r)
        for (int i = 0; i < 7; i++)
        {
            float v;
            if (i != 6)
            {
                float f = (float)Math.Tan(i * Math.PI / 12.0);
                v = (float)(f / (1.0 + f));
            }
            else
                v = 1f;
            IsTable[0, i] = v;
            IsTable[1, 6 - i] = v;
        }
        // LSF: io = 2^(-1/4) (scale 0) or 2^(-1/2) (scale 1); odd positions scale L, even scale R
        for (int i = 0; i < 16; i++)
            for (int j = 0; j < 2; j++)
            {
                int e = -(j + 1) * ((i + 1) >> 1);
                float f = (float)Math.Pow(2, e / 4.0);
                int k = i & 1;
                var tab = j == 0 ? IsLsf0 : IsLsf1;
                tab[k ^ 1, i] = f;
                tab[k, i] = 1f;
            }

        double[] ci = { -0.6, -0.535, -0.33, -0.185, -0.095, -0.041, -0.0142, -0.0037 };
        for (int i = 0; i < 8; i++)
        {
            double c = (float)ci[i];
            double cs = 1.0 / Math.Sqrt(1.0 + c * c);
            Cs[i] = (float)cs;
            Ca[i] = (float)(cs * c);
        }

        // IMDCT windows for block types 0, 1, 3 (2 = short: Win12)
        for (int t = 0; t < 4; t++)
            Win[t] = new float[36];
        for (int i = 0; i < 36; i++)
            Win[0][i] = (float)Math.Sin(Math.PI / 36 * (i + 0.5));
        for (int i = 0; i < 18; i++)
            Win[1][i] = Win[0][i];
        for (int i = 18; i < 24; i++)
            Win[1][i] = 1f;
        for (int i = 24; i < 30; i++)
            Win[1][i] = (float)Math.Sin(Math.PI / 12 * (i - 18 + 0.5));
        for (int i = 30; i < 36; i++)
            Win[1][i] = 0f;
        for (int i = 0; i < 6; i++)
            Win[3][i] = 0f;
        for (int i = 6; i < 12; i++)
            Win[3][i] = (float)Math.Sin(Math.PI / 12 * (i - 6 + 0.5));
        for (int i = 12; i < 18; i++)
            Win[3][i] = 1f;
        for (int i = 18; i < 36; i++)
            Win[3][i] = Win[0][i];
        Win[2] = Win[0];
        for (int i = 0; i < 12; i++)
            Win12[i] = (float)Math.Sin(Math.PI / 12 * (i + 0.5));

        // IMDCT-36 unique outputs: z[0..8] = y[0..8], z[9..17] = y[18..26]; y[i] = Σ X[k] cos(π/72·(2i+19)(2k+1))
        for (int k = 0; k < 18; k++)
            for (int zi = 0; zi < 18; zi++)
            {
                int i = zi < 9 ? zi : zi + 9;
                Imdct36Cos[k * 20 + zi] = (float)Math.Cos(Math.PI / 72 * (2 * i + 19) * (2 * k + 1));
            }
        // IMDCT-12 unique outputs: y[0..2] and y[6..8] (y[3..5] = −y[2..0], y[9..11] = y[8..6])
        for (int k = 0; k < 6; k++)
            for (int zi = 0; zi < 6; zi++)
            {
                int i = zi < 3 ? zi : zi + 3;
                Imdct12Cos[k * 6 + zi] = (float)Math.Cos(Math.PI / 24 * (2 * i + 7) * (2 * k + 1));
            }

        // synthesis: unique V rows i = 0..15 and 48..63 of N[i][k] = cos((16+i)(2k+1)π/64), stored [k][32]
        for (int k = 0; k < 32; k++)
            for (int r = 0; r < 32; r++)
            {
                int i = r < 16 ? r : r + 32;
                SynthMatrix[k * 32 + r] = (float)Math.Cos((16 + i) * (2 * k + 1) * Math.PI / 64);
            }
        // D[0..511] from the 257-entry half (D[512−i] = −D[i] unless i is a multiple of 64)
        var w = Mp3Tables.Window;
        for (int i = 0; i <= 256; i++)
        {
            double v = w[i] / 65536.0;
            SynthWindow[i] = (float)v;
            if (i != 0)
                SynthWindow[512 - i] = (float)((i & 63) != 0 ? -v : v);
        }
    }

    private static (ushort[] codes, byte[] lens, int dim) TableData(int id) => id switch
    {
        1 => (Mp3Tables.Codes1, Mp3Tables.Lens1, 2),
        2 => (Mp3Tables.Codes2, Mp3Tables.Lens2, 3),
        3 => (Mp3Tables.Codes3, Mp3Tables.Lens3, 3),
        5 => (Mp3Tables.Codes5, Mp3Tables.Lens5, 4),
        6 => (Mp3Tables.Codes6, Mp3Tables.Lens6, 4),
        7 => (Mp3Tables.Codes7, Mp3Tables.Lens7, 6),
        8 => (Mp3Tables.Codes8, Mp3Tables.Lens8, 6),
        9 => (Mp3Tables.Codes9, Mp3Tables.Lens9, 6),
        10 => (Mp3Tables.Codes10, Mp3Tables.Lens10, 8),
        11 => (Mp3Tables.Codes11, Mp3Tables.Lens11, 8),
        12 => (Mp3Tables.Codes12, Mp3Tables.Lens12, 8),
        13 => (Mp3Tables.Codes13, Mp3Tables.Lens13, 16),
        15 => (Mp3Tables.Codes15, Mp3Tables.Lens15, 16),
        16 => (Mp3Tables.Codes16, Mp3Tables.Lens16, 16),
        24 => (Mp3Tables.Codes24, Mp3Tables.Lens24, 16),
        _ => throw new InvalidOperationException("no Huffman table " + id),
    };

    // Lee's DCT-II: odd-part scale factors 1 / (2 cos(π(2k+1)/(2n))) for n = 32, 16, 8, 4, 2
    private static readonly float[][] LeeC = BuildLee();
    private static float[][] BuildLee()
    {
        var c = new float[33][];
        for (int n = 2; n <= 32; n <<= 1)
        {
            c[n] = new float[n / 2];
            for (int k = 0; k < n / 2; k++)
                c[n][k] = (float)(1.0 / (2.0 * Math.Cos(Math.PI * (2 * k + 1) / (2.0 * n))));
        }
        return c;
    }

    /// <summary>In-place 32-point DCT-II, X[m] = Σ x[k] cos(π(2k+1)m/64), on four independent lanes.</summary>
    public static void Dct32(Span<Vector128<float>> x, Span<Vector128<float>> tmp) => Dct(x, tmp, 32);

    private static void Dct(Span<Vector128<float>> x, Span<Vector128<float>> tmp, int n)
    {
        if (n == 1)
            return;
        int half = n >> 1;
        var c = LeeC[n];
        var a = tmp.Slice(0, half);
        var b = tmp.Slice(half, half);
        for (int k = 0; k < half; k++)
        {
            var p = x[k];
            var q = x[n - 1 - k];
            a[k] = p + q;
            b[k] = (p - q) * Vector128.Create(c[k]);
        }
        Dct(a, x.Slice(0, half), half);
        Dct(b, x.Slice(half, half), half);
        for (int m = 0; m < half; m++)
            x[2 * m] = a[m];
        for (int m = 0; m < half - 1; m++)
            x[2 * m + 1] = b[m] + b[m + 1];
        x[n - 1] = b[half - 1];
    }

    /// <summary>36-point IMDCT of 18 lines, windowed (output y[0..35]).</summary>
    public static void Imdct36(ReadOnlySpan<float> x, Span<float> y, float[] win)
    {
        Vector128<float> a0 = default, a1 = default, a2 = default, a3 = default, a4 = default;
        ref float m = ref Imdct36Cos[0];
        for (int k = 0; k < 18; k++)
        {
            var xk = Vector128.Create(x[k]);
            ref float col = ref Unsafe.Add(ref m, k * 20);
            a0 = Vector128.FusedMultiplyAdd(xk, Vector128.LoadUnsafe(ref col, 0), a0);
            a1 = Vector128.FusedMultiplyAdd(xk, Vector128.LoadUnsafe(ref col, 4), a1);
            a2 = Vector128.FusedMultiplyAdd(xk, Vector128.LoadUnsafe(ref col, 8), a2);
            a3 = Vector128.FusedMultiplyAdd(xk, Vector128.LoadUnsafe(ref col, 12), a3);
            a4 = Vector128.FusedMultiplyAdd(xk, Vector128.LoadUnsafe(ref col, 16), a4);
        }
        Span<float> z = stackalloc float[20];
        a0.CopyTo(z);
        a1.CopyTo(z.Slice(4));
        a2.CopyTo(z.Slice(8));
        a3.CopyTo(z.Slice(12));
        a4.CopyTo(z.Slice(16));
        // y[0..8] = z[0..8], y[9..17] = −z[8..0], y[18..26] = z[9..17], y[27..35] = z[17..9]
        for (int i = 0; i < 9; i++)
        {
            y[i] = z[i] * win[i];
            y[17 - i] = -z[i] * win[17 - i];
            y[18 + i] = z[9 + i] * win[18 + i];
            y[35 - i] = z[9 + i] * win[35 - i];
        }
    }

    /// <summary>Three overlapped 12-point IMDCTs (short block), windowed and placed in the 36-sample block.</summary>
    public static void Imdct12x3(ReadOnlySpan<float> x, Span<float> y)
    {
        y.Clear();
        Span<float> z = stackalloc float[6];
        for (int w = 0; w < 3; w++)
        {
            z.Clear();
            for (int k = 0; k < 6; k++)
            {
                float xk = x[3 * k + w];
                if (xk == 0)
                    continue;
                for (int r = 0; r < 6; r++)
                    z[r] += xk * Imdct12Cos[k * 6 + r];
            }
            // y12[0..2] = z[0..2], y12[3..5] = −z[2..0], y12[6..8] = z[3..5], y12[9..11] = z[5..3]
            int o = 6 + 6 * w;
            for (int i = 0; i < 3; i++)
            {
                y[o + i] += z[i] * Win12[i];
                y[o + 5 - i] += -z[i] * Win12[5 - i];
                y[o + 6 + i] += z[3 + i] * Win12[6 + i];
                y[o + 11 - i] += z[3 + i] * Win12[11 - i];
            }
        }
    }
}
