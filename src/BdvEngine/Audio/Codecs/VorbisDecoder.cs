using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace BdvEngine;

/// <summary>
/// Ogg Vorbis decoder (Vorbis I), written for the engine: floor 0 and floor 1, residue types 0/1/2, channel coupling,
/// any block sizes, 1–8 channels; gapless from the Ogg granule positions (the last page trims the end, a negative start
/// offset trims the beginning — what FFmpeg, and so Chrome's <c>decodeAudioData</c>, output). Streams through a 64 KB
/// window from a <see cref="Stream"/>; seeks by page index with an exact pre-roll; no allocation per packet.
/// </summary>
[SkipLocalsInit]
public sealed class VorbisDecoder : AudioDecoder
{
    public override AudioFormat Format => AudioFormat.Vorbis;
    /// <summary>Short and long block sizes from the identification header.</summary>
    public int BlockSize0
    {
        get;
    }
    public int BlockSize1
    {
        get;
    }
    /// <summary>Nominal bitrate from the identification header (bits per second, 0 if unset).</summary>
    public int NominalBitrate
    {
        get;
    }
    /// <summary>The vendor string from the comment header.</summary>
    public string Vendor { get; private set; } = "";

    private readonly Ogg _ogg;
    private readonly Codebook[] _books;
    private readonly Floor[] _floors;
    private readonly Residue[] _residues;
    private readonly Mapping[] _maps;
    private readonly (bool blockFlag, int mapping)[] _modes;
    private readonly int _modeBits;
    private readonly float[][] _win = new float[2][];   // rising halves, n0/2 and n1/2 long
    private readonly Imdct _imdct0, _imdct1;
    // per-packet scratch
    private readonly float[][] _buf;          // per channel: the block's spectrum, then its IMDCT (blocksize1)
    private readonly float[][] _prev;         // per channel: previous block's windowed right half (blocksize1/2)
    private readonly float[][] _floorOut;     // per channel floor curve (blocksize1/2)
    private readonly bool[] _noResidue, _floorUnused;
    private readonly int[] _subCh;
    private readonly int[] _floorY;
    private readonly int[][] _classifications;
    private readonly float[] _resInterleave;
    private int _prevN;                       // previous block size; 0 = no previous block yet
    private long _pcmPos;                     // granule position of the next output sample (may be < 0 before a sync)
    private bool _synced = true;
    private readonly long _skipStart;
    private long _endGranule = long.MaxValue;
    private readonly long _audioStartOffset;  // file offset of the first audio page

    public VorbisDecoder(byte[] data) : this(new ByteSource(data)) { }
    public VorbisDecoder(Stream stream, bool ownStream = true) : this(new ByteSource(stream, ownStream)) { }

    private VorbisDecoder(ByteSource src)
    {
        _ogg = new Ogg(src);
        // identification header
        if (!_ogg.NextPacket(out var p) || p.Length < 30 || p[0] != 1 || !IsVorbis(p))
            throw new InvalidDataException("not an Ogg Vorbis stream");
        if (BinaryPrimitives.ReadUInt32LittleEndian(p.Slice(7)) != 0)
            throw new InvalidDataException("unsupported Vorbis version");
        Channels = p[11];
        SampleRate = (int)BinaryPrimitives.ReadUInt32LittleEndian(p.Slice(12));
        NominalBitrate = BinaryPrimitives.ReadInt32LittleEndian(p.Slice(20));
        BlockSize0 = 1 << (p[28] & 15);
        BlockSize1 = 1 << (p[28] >> 4);
        if (Channels < 1 || SampleRate <= 0 || BlockSize0 < 64 || BlockSize1 < BlockSize0 || BlockSize1 > 8192)
            throw new InvalidDataException("bad Vorbis identification header");
        // comment header
        if (!_ogg.NextPacket(out p) || p[0] != 3 || !IsVorbis(p))
            throw new InvalidDataException("missing Vorbis comment header");
        if (p.Length >= 11)
        {
            int vl = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(p.Slice(7)), (uint)Math.Max(0, p.Length - 11));
            Vendor = System.Text.Encoding.UTF8.GetString(p.Slice(11, vl));
        }
        // setup header
        if (!_ogg.NextPacket(out p) || p[0] != 5 || !IsVorbis(p))
            throw new InvalidDataException("missing Vorbis setup header");
        var r = new BitReader(p.Slice(7).ToArray());
        _books = new Codebook[r.Read(8) + 1];
        for (int i = 0; i < _books.Length; i++)
            _books[i] = Codebook.Parse(ref r);
        int times = r.Read(6) + 1;
        for (int i = 0; i < times; i++)
        if (r.Read(16) != 0)
            throw new InvalidDataException("bad Vorbis time domain transform");
        _floors = new Floor[r.Read(6) + 1];
        for (int i = 0; i < _floors.Length; i++)
            _floors[i] = Floor.Parse(ref r, _books);
        _residues = new Residue[r.Read(6) + 1];
        for (int i = 0; i < _residues.Length; i++)
            _residues[i] = Residue.Parse(ref r, _books);
        _maps = new Mapping[r.Read(6) + 1];
        for (int i = 0; i < _maps.Length; i++)
            _maps[i] = Mapping.Parse(ref r, Channels);
        _modes = new (bool, int)[r.Read(6) + 1];
        for (int i = 0; i < _modes.Length; i++)
        {
            bool bf = r.Read(1) == 1;
            if (r.Read(16) != 0 || r.Read(16) != 0)
                throw new InvalidDataException("bad Vorbis mode");
            int m = r.Read(8);
            if (m >= _maps.Length)
                throw new InvalidDataException("bad Vorbis mode mapping");
            _modes[i] = (bf, m);
        }
        if (r.Read(1) != 1)
            throw new InvalidDataException("Vorbis setup header framing bit missing");
        _modeBits = ILog(_modes.Length - 1);

        // windows, transforms, scratch
        for (int b = 0; b < 2; b++)
        {
            int n = (b == 0 ? BlockSize0 : BlockSize1) / 2;
            var w = _win[b] = new float[n];
            for (int i = 0; i < n; i++)
            {
                double s = Math.Sin((i + 0.5) / n * Math.PI / 2);
                w[i] = (float)Math.Sin(Math.PI / 2 * s * s);
            }
        }
        _imdct0 = new Imdct(BlockSize0);
        _imdct1 = new Imdct(BlockSize1);
        int n2 = BlockSize1 / 2;
        _buf = new float[Channels][];
        _prev = new float[Channels][];
        _floorOut = new float[Channels][];
        for (int c = 0; c < Channels; c++)
        {
            _buf[c] = new float[BlockSize1];
            _prev[c] = new float[n2];
            _floorOut[c] = new float[n2];
        }
        _noResidue = new bool[Channels];
        _floorUnused = new bool[Channels];
        _subCh = new int[Channels];
        int maxValues = 2;
        foreach (var f in _floors)
            maxValues = Math.Max(maxValues, f.Values);
        _floorY = new int[maxValues];
        int maxParts = 1;
        foreach (var rs in _residues)
            maxParts = Math.Max(maxParts, (int)Math.Min(rs.End, (long)n2 * Channels) / rs.PartitionSize + rs.ClassBookDims);
        _classifications = new int[Channels][];
        for (int c = 0; c < Channels; c++)
            _classifications[c] = new int[maxParts + 8];
        _resInterleave = new float[n2 * Channels];
        Block = new float[Channels][];
        for (int c = 0; c < Channels; c++)
            Block[c] = new float[BlockSize1];

        _audioStartOffset = _ogg.PageStartOfNextPacket;
        // gapless: total length from the last page; a start offset from the first audio page's granule
        long last = _ogg.LastGranule();
        if (last >= 0)
            _endGranule = last;
        _skipStart = ComputeStartSkip();
        Length = _endGranule != long.MaxValue ? Math.Max(0, _endGranule) : -1;
        _pcmPos = -_skipStart;
    }

    private static bool IsVorbis(ReadOnlySpan<byte> p) => p.Length >= 7 && p[1] == 'v' && p[2] == 'o' && p[3] == 'r' && p[4] == 'b' && p[5] == 'i' && p[6] == 's';

    /// <summary>A stream whose first audio page's granule is below what its packets produce starts mid-stream (an
    /// encoder pre-roll): that many leading samples are dropped. Computed from the block sizes alone.</summary>
    private long ComputeStartSkip()
    {
        var save = _ogg.Save();
        long produced = 0;
        int prev = 0;
        long granule = -1;
        while (_ogg.NextPacket(out var p, out bool pageEnd, out long g))
        {
            int n = PacketBlockSize(p);
            if (n > 0)
            {
                if (prev > 0)
                    produced += prev / 4 + n / 4;
                prev = n;
            }
            if (pageEnd && g >= 0)
            {
                granule = g;
                break;
            }
        }
        _ogg.Restore(save);
        if (granule < 0 || granule >= produced)
            return 0;
        return produced - granule;
    }

    private int PacketBlockSize(ReadOnlySpan<byte> p)
    {
        if (p.Length == 0 || (p[0] & 1) != 0)
            return 0;
        int mode = (p[0] >> 1) & ((1 << _modeBits) - 1);
        if (_modeBits > 7 && p.Length > 1)
            mode = (p[0] >> 1 | p[1] << 7) & ((1 << _modeBits) - 1);
        if (mode >= _modes.Length)
            return 0;
        return _modes[mode].blockFlag ? BlockSize1 : BlockSize0;
    }

    internal static int ILog(int v)
    {
        int r = 0;
        while (v > 0)
        {
            r++;
            v >>= 1;
        }
        return r;
    }

    // ── AudioDecoder ────────────────────────────────────────────────────────────────────────

    protected override bool DecodeBlock()
    {
        while (true)
        {
            if (!_ogg.NextPacket(out var pkt, out bool pageEnd, out long pageGranule))
                return false;
            int n = DecodePacket(pkt);
            if (n < 0)
                continue;
            long p0 = _pcmPos, p1 = p0 + n;
            if (pageEnd && pageGranule >= 0)
            {
                if (!_synced)
                {
                    p1 = pageGranule;
                    p0 = p1 - n;
                    _synced = true;
                }   // after a seek: the page says where we are
                if (_ogg.LastPageOfStream && pageGranule < p1)
                    p1 = Math.Max(p0, pageGranule);
            }
            _pcmPos = p0 + n;
            if (!_synced)
                continue;
            long lo = Math.Max(p0, 0), hi = Math.Min(p1, _endGranule);
            if (hi <= lo)
            {
                if (p0 >= _endGranule)
                    return false;
                continue;
            }
            BlockOffset = (int)(lo - p0);
            BlockCount = (int)(hi - p0);
            _blockLo = lo;
            _blockHi = hi;
            return true;
        }
    }

    private long _blockLo, _blockHi;   // granule range of the current block's unread part

    public override void Seek(long frame)
    {
        frame = Math.Max(0, Length >= 0 ? Math.Min(frame, Length) : frame);
        // two pages before the one holding the target: their packets warm up the overlap, a page end syncs the clock
        long start = _ogg.FindPageBefore(frame, _audioStartOffset, 2);
        _ogg.SeekToPage(start, skipContinued: true);
        _prevN = 0;
        BlockOffset = BlockCount = 0;
        if (start == _audioStartOffset)
        {
            _pcmPos = -_skipStart;
            _synced = true;
        }
        else
            _synced = false;
        while (DecodeBlock())
        {
            if (_blockHi > frame)
            {
                if (frame > _blockLo)
                    BlockOffset += (int)(frame - _blockLo);
                break;
            }
            BlockOffset = BlockCount;
        }
        Position = frame;
    }

    // ── packet decoding ─────────────────────────────────────────────────────────────────────

    /// <summary>Decode one audio packet into <see cref="AudioDecoder.Block"/>; returns the number of samples it
    /// completes (0 for the first block), −1 for a non-audio or broken packet.</summary>
    private int DecodePacket(ReadOnlySpan<byte> pkt)
    {
        if (pkt.Length == 0)
            return -1;
        var r = new BitReader(pkt);
        if (r.Read(1) != 0)
            return -1;
        int mode = r.Read(_modeBits);
        if (mode >= _modes.Length)
            return -1;
        var (longBlock, mapIndex) = _modes[mode];
        int n = longBlock ? BlockSize1 : BlockSize0;
        bool prevLong = true, nextLong = true;
        if (longBlock)
        {
            prevLong = r.Read(1) == 1;
            nextLong = r.Read(1) == 1;
        }
        int n2 = n / 2;
        var map = _maps[mapIndex];
        int ch = Channels;

        // floors
        for (int c = 0; c < ch; c++)
        {
            var floor = _floors[map.Floor[map.Mux[c]]];
            _floorUnused[c] = !floor.Decode(ref r, _books, _floorY, _floorOut[c], n2);
        }
        // nonzero propagation through coupling
        for (int c = 0; c < ch; c++)
            _noResidue[c] = _floorUnused[c];
        for (int s = 0; s < map.CouplingSteps; s++)
        {
            int m = map.Magnitude[s], a = map.Angle[s];
            if (!_floorUnused[m] || !_floorUnused[a])
            {
                _noResidue[m] = false;
                _noResidue[a] = false;
            }
        }
        // residues per submap
        for (int c = 0; c < ch; c++)
            Array.Clear(_buf[c], 0, n2);
        var subCh = _subCh;
        for (int sm = 0; sm < map.Submaps; sm++)
        {
            int count = 0;
            for (int c = 0; c < ch; c++)
            if (map.Mux[c] == sm)
                subCh[count++] = c;
            _residues[map.Residue[sm]].Decode(ref r, _books, _buf, subCh, count, _noResidue, n2, _classifications, _resInterleave);
        }
        // inverse coupling
        for (int s = map.CouplingSteps - 1; s >= 0; s--)
        {
            var mv = _buf[map.Magnitude[s]];
            var av = _buf[map.Angle[s]];
            for (int i = 0; i < n2; i++)
            {
                float m = mv[i], a = av[i];
                if (m > 0)
                {
                    if (a > 0)
                    {
                        av[i] = m - a;
                    }
                    else
                    {
                        av[i] = m;
                        mv[i] = m + a;
                    }
                }
                else
                {
                    if (a > 0)
                    {
                        av[i] = m + a;
                    }
                    else
                    {
                        av[i] = m;
                        mv[i] = m - a;
                    }
                }
            }
        }
        // floor × residue, IMDCT
        var imdct = longBlock ? _imdct1 : _imdct0;
        for (int c = 0; c < ch; c++)
        {
            var b = _buf[c];
            if (_floorUnused[c])
                Array.Clear(b, 0, n);
            else
            {
                var f = _floorOut[c];
                int i = 0;
                if (Vector.IsHardwareAccelerated)
                {
                    int w = Vector<float>.Count;
                    for (; i + w <= n2; i += w)
                        (new Vector<float>(b, i) * new Vector<float>(f, i)).CopyTo(b, i);
                }
                for (; i < n2; i++)
                    b[i] *= f[i];
                imdct.Inverse(b);
            }
        }
        // window + overlap-add: output j ↔ previous right half prev[j] and this block's sample curOff + j
        int outN = 0;
        int leftN = longBlock && !prevLong ? BlockSize0 : n;      // overlap sizes of this block's halves
        int rightN = longBlock && !nextLong ? BlockSize0 : n;
        if (_prevN > 0)
        {
            int prevQ = _prevN / 4, curQ = n / 4;
            outN = prevQ + curQ;
            int ov = Math.Min(_prevN, leftN) / 2;                 // the previous right slope and this left slope agree
            var wl = _win[ov * 2 == BlockSize0 ? 0 : 1];
            int curOff = curQ - prevQ, ls = n / 4 - ov / 2;       // ls: this block's left slope start
            int prevHalf = _prevN / 2;
            for (int c = 0; c < ch; c++)
            {
                var b = _buf[c];
                var o = Block[c];
                // previous block's tail (zero past its end)
                int pn = Math.Min(outN, prevHalf);
                Array.Copy(_prev[c], 0, o, 0, pn);
                if (pn < outN)
                    Array.Clear(o, pn, outN - pn);
                // this block: slope region [ls, ls + ov) windowed, [ls + ov, n2) as is, all shifted by −curOff
                int s0 = Math.Max(ls, curOff), s1 = Math.Min(ls + ov, curOff + outN);
                MulAdd(o, s0 - curOff, b, s0, wl, s0 - ls, s1 - s0);
                int f0 = Math.Max(ls + ov, curOff), f1 = Math.Min(n2, curOff + outN);
                Add(o, f0 - curOff, b, f0, f1 - f0);
            }
        }
        // keep this block's right half, windowed: [n2, rs) as is, [rs, rs + ov) falling slope, the rest zero
        {
            int ov = rightN / 2;
            var wr = _win[rightN == BlockSize0 ? 0 : 1];
            int rs = n2 + n / 4 - ov / 2;                                // right slope start
            for (int c = 0; c < ch; c++)
            {
                var b = _buf[c];
                var prev = _prev[c];
                Array.Copy(b, n2, prev, 0, rs - n2);
                for (int i = 0; i < ov; i++)
                    prev[rs - n2 + i] = b[rs + i] * wr[ov - 1 - i];
                int z = rs - n2 + ov;
                if (z < n2)
                    Array.Clear(prev, z, n2 - z);
            }
        }
        _prevN = n;
        return outN;
    }

    /// <summary>o[oi..oi+n) += b[bi..bi+n) · w[wi..wi+n)</summary>
    private static void MulAdd(float[] o, int oi, float[] b, int bi, float[] w, int wi, int n)
    {
        if (n <= 0)
            return;
        int i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            int vw = Vector<float>.Count;
            for (; i + vw <= n; i += vw)
                Vector.FusedMultiplyAdd(new Vector<float>(b, bi + i), new Vector<float>(w, wi + i), new Vector<float>(o, oi + i)).CopyTo(o, oi + i);
        }
        for (; i < n; i++)
            o[oi + i] = MathF.FusedMultiplyAdd(b[bi + i], w[wi + i], o[oi + i]);
    }

    /// <summary>o[oi..oi+n) += b[bi..bi+n)</summary>
    private static void Add(float[] o, int oi, float[] b, int bi, int n)
    {
        if (n <= 0)
            return;
        int i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            int vw = Vector<float>.Count;
            for (; i + vw <= n; i += vw)
                (new Vector<float>(o, oi + i) + new Vector<float>(b, bi + i)).CopyTo(o, oi + i);
        }
        for (; i < n; i++)
            o[oi + i] += b[bi + i];
    }

    public override void Dispose() => _ogg.Dispose();

    // ── bit reader (LSB first) ──────────────────────────────────────────────────────────────

    internal ref struct BitReader
    {
        private readonly ReadOnlySpan<byte> _d;
        private int _pos;       // bit position
        public BitReader(ReadOnlySpan<byte> d)
        {
            _d = d;
            _pos = 0;
        }
        public readonly int BitPos => _pos;
        public readonly bool AtEnd => _pos >= _d.Length * 8;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint Peek32()
        {
            int b = _pos >> 3, sh = _pos & 7;
            ulong v;
            if (b + 8 <= _d.Length)
                v = BinaryPrimitives.ReadUInt64LittleEndian(_d.Slice(b));
            else
            {
                v = 0;
                for (int i = 0; i < 8 && b + i < _d.Length; i++)
                    v |= (ulong)_d[b + i] << (8 * i);
            }
            return (uint)(v >> sh);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Read(int n)
        {
            if (n == 0)
                return 0;
            uint v = n == 32 ? Peek32() : Peek32() & ((1u << n) - 1);
            _pos += n;
            return (int)v;
        }

        public void Skip(int n) => _pos += n;
    }

    // ── codebooks ───────────────────────────────────────────────────────────────────────────

    internal sealed class Codebook
    {
        public int Dims, Entries;
        public byte[] Lengths = Array.Empty<byte>();
        public float[]? Vectors;          // [entry * Dims + d]
        private const int FastBits = 10;
        private short[] _fast = Array.Empty<short>();     // entry + 1 (0 = not in the fast table), indexed by the next FastBits bits
        private byte[] _fastLen = Array.Empty<byte>();
        private uint[] _sortedCodes = Array.Empty<uint>(); // MSB-first codes, left aligned, sorted ascending (codes > FastBits)
        private int[] _sortedEntry = Array.Empty<int>();
        private byte[] _sortedLen = Array.Empty<byte>();
        private int _single = -1;          // codebook with one used entry

        public static Codebook Parse(ref BitReader r)
        {
            if (r.Read(24) != 0x564342)
                throw new InvalidDataException("bad Vorbis codebook sync");
            var c = new Codebook { Dims = r.Read(16), Entries = r.Read(24) };
            var len = c.Lengths = new byte[c.Entries];
            bool ordered = r.Read(1) == 1;
            if (!ordered)
            {
                bool sparse = r.Read(1) == 1;
                for (int i = 0; i < c.Entries; i++)
                {
                    if (sparse && r.Read(1) == 0)
                    {
                        len[i] = 0;
                        continue;
                    }
                    len[i] = (byte)(r.Read(5) + 1);
                }
            }
            else
            {
                int cur = r.Read(5) + 1, i = 0;
                while (i < c.Entries)
                {
                    int num = r.Read(ILog(c.Entries - i));
                    if (i + num > c.Entries)
                        throw new InvalidDataException("bad Vorbis codebook lengths");
                    for (int k = 0; k < num; k++)
                        len[i++] = (byte)cur;
                    cur++;
                }
            }
            int lookup = r.Read(4);
            if (lookup == 1 || lookup == 2)
            {
                float min = Float32Unpack((uint)r.Read(32)), delta = Float32Unpack((uint)r.Read(32));
                int valueBits = r.Read(4) + 1;
                bool seq = r.Read(1) == 1;
                long values = lookup == 1 ? Lookup1Values(c.Entries, c.Dims) : (long)c.Entries * c.Dims;
                var mult = new ushort[values];
                for (long i = 0; i < values; i++)
                    mult[i] = (ushort)r.Read(valueBits);
                var v = c.Vectors = new float[(long)c.Entries * c.Dims];
                for (int e = 0; e < c.Entries; e++)
                {
                    float last = 0;
                    long div = 1;
                    for (int d = 0; d < c.Dims; d++)
                    {
                        long off = lookup == 1 ? (e / div) % values : (long)e * c.Dims + d;
                        float val = mult[off] * delta + min + last;
                        v[e * c.Dims + d] = val;
                        if (seq)
                            last = val;
                        if (lookup == 1)
                            div *= values;
                    }
                }
            }
            else if (lookup != 0)
                throw new InvalidDataException("bad Vorbis codebook lookup type");
            c.BuildTables();
            return c;
        }

        private static long Lookup1Values(int entries, int dims)
        {
            long r = (long)Math.Floor(Math.Exp(Math.Log(entries) / dims));
            while (Pow(r + 1, dims) <= entries)
                r++;
            while (r > 0 && Pow(r, dims) > entries)
                r--;
            return r;
            static long Pow(long b, int e)
            {
                long x = 1;
                for (int i = 0; i < e; i++)
                {
                    x *= b;
                    if (x > int.MaxValue)
                        return x;
                }
                return x;
            }
        }

        internal static float Float32Unpack(uint x)
        {
            uint mant = x & 0x1fffff;
            int exp = (int)((x & 0x7fe00000) >> 21);
            double v = Math.ScaleB((double)mant, exp - 788);
            return (float)((x & 0x80000000) != 0 ? -v : v);
        }

        private void BuildTables()
        {
            var len = Lengths;
            int used = 0, lastUsed = -1;
            for (int i = 0; i < Entries; i++)
            if (len[i] > 0)
            {
                used++;
                lastUsed = i;
            }
            if (used == 0)
                return;
            if (used == 1)
            {
                _single = lastUsed;
                return;
            }
            // codeword assignment in entry order (the spec's rule), MSB-first, left aligned in 32 bits
            var codes = new uint[Entries];
            Span<uint> available = stackalloc uint[33];
            available.Clear();
            int k = 0;
            while (len[k] == 0)
                k++;
            codes[k] = 0;
            for (int i = 1; i <= len[k]; i++)
                available[i] = 1u << (32 - i);
            for (int i = k + 1; i < Entries; i++)
            {
                int z = len[i];
                if (z == 0)
                    continue;
                while (z > 0 && available[z] == 0)
                    z--;
                if (z == 0)
                    throw new InvalidDataException("overspecified Vorbis Huffman tree");
                uint res = available[z];
                available[z] = 0;
                codes[i] = res;
                for (int y = len[i]; y > z; y--)
                    available[y] = res + (1u << (32 - y));
            }
            // fast table: index = next FastBits bits read LSB-first = bit-reversed MSB-first prefix
            _fast = new short[1 << FastBits];
            _fastLen = new byte[1 << FastBits];
            var slow = new List<(uint code, int entry, byte len)>();
            for (int e = 0; e < Entries; e++)
            {
                int l = len[e];
                if (l == 0)
                    continue;
                if (l <= FastBits)
                {
                    uint rev = BitReverse(codes[e]) & ((1u << l) - 1);
                    for (uint j = rev; j < (1u << FastBits); j += 1u << l)
                    {
                        _fast[j] = (short)(e + 1);
                        _fastLen[j] = (byte)l;
                    }
                }
                else
                    slow.Add((codes[e], e, (byte)l));
            }
            slow.Sort((a, b) => a.code.CompareTo(b.code));
            _sortedCodes = slow.Select(s => s.code).ToArray();
            _sortedEntry = slow.Select(s => s.entry).ToArray();
            _sortedLen = slow.Select(s => s.len).ToArray();
        }

        private static uint BitReverse(uint n)
        {
            n = ((n & 0xAAAAAAAA) >> 1) | ((n & 0x55555555) << 1);
            n = ((n & 0xCCCCCCCC) >> 2) | ((n & 0x33333333) << 2);
            n = ((n & 0xF0F0F0F0) >> 4) | ((n & 0x0F0F0F0F) << 4);
            n = ((n & 0xFF00FF00) >> 8) | ((n & 0x00FF00FF) << 8);
            return (n >> 16) | (n << 16);
        }

        /// <summary>Next entry; −1 when nothing matches (end of packet / corrupt).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Decode(ref BitReader r)
        {
            if (_single >= 0)
            {
                r.Skip(Lengths[_single]);
                return _single;
            }
            uint bits = r.Peek32();
            int f = _fast[bits & ((1 << FastBits) - 1)];
            if (f != 0)
            {
                r.Skip(_fastLen[bits & ((1 << FastBits) - 1)]);
                return f - 1;
            }
            return DecodeSlow(ref r, bits);
        }

        private int DecodeSlow(ref BitReader r, uint bits)
        {
            if (_sortedCodes.Length == 0)
                return -1;
            uint code = BitReverse(bits);
            int lo = 0, hi = _sortedCodes.Length;
            while (hi - lo > 1)
            {
                int mid = (lo + hi) >> 1;
                if (_sortedCodes[mid] <= code)
                    lo = mid;
                else
                    hi = mid;
            }
            int l = _sortedLen[lo];
            uint mask = l >= 32 ? 0xFFFFFFFF : ~(0xFFFFFFFFu >> l);
            if ((code & mask) != _sortedCodes[lo])
                return -1;
            r.Skip(l);
            return _sortedEntry[lo];
        }
    }

    // ── floors ──────────────────────────────────────────────────────────────────────────────

    internal sealed class Floor
    {
        public int Type;
        // floor 1
        public int[] PartitionClass = Array.Empty<int>();
        public int[] ClassDims = Array.Empty<int>(), ClassSub = Array.Empty<int>(), ClassMaster = Array.Empty<int>();
        public int[][] SubBooks = Array.Empty<int[]>();
        public int Multiplier, Values;
        public int[] X = Array.Empty<int>();
        public int[] Sorted = Array.Empty<int>(), Low = Array.Empty<int>(), High = Array.Empty<int>();
        // floor 0
        public int Order, Rate, BarkSize, AmpBits, AmpOffset;
        public int[] Books0 = Array.Empty<int>();
        private float[]? _lsp; private int[]? _barkMap; private int _barkN;

        private static readonly int[] RangeOf = { 256, 128, 86, 64 };
        private static readonly float[] InverseDb = BuildInverseDb();

        private static float[] BuildInverseDb()
        {
            var t = new float[256];
            for (int i = 0; i < 256; i++)
                t[i] = (float)Math.Pow(10, (i - 255) * (140.0 / 256) / 20);
            return t;
        }

        public static Floor Parse(ref BitReader r, Codebook[] books)
        {
            var f = new Floor { Type = r.Read(16) };
            if (f.Type == 0)
            {
                f.Order = r.Read(8);
                f.Rate = r.Read(16);
                f.BarkSize = r.Read(16);
                f.AmpBits = r.Read(6);
                f.AmpOffset = r.Read(8);
                f.Books0 = new int[r.Read(4) + 1];
                for (int i = 0; i < f.Books0.Length; i++)
                    f.Books0[i] = r.Read(8);
                return f;
            }
            if (f.Type != 1)
                throw new InvalidDataException("bad Vorbis floor type");
            int parts = r.Read(5), maxClass = -1;
            f.PartitionClass = new int[parts];
            for (int i = 0; i < parts; i++)
            {
                f.PartitionClass[i] = r.Read(4);
                maxClass = Math.Max(maxClass, f.PartitionClass[i]);
            }
            int nc = maxClass + 1;
            f.ClassDims = new int[nc];
            f.ClassSub = new int[nc];
            f.ClassMaster = new int[nc];
            f.SubBooks = new int[nc][];
            for (int c = 0; c < nc; c++)
            {
                f.ClassDims[c] = r.Read(3) + 1;
                f.ClassSub[c] = r.Read(2);
                f.ClassMaster[c] = f.ClassSub[c] != 0 ? r.Read(8) : -1;
                f.SubBooks[c] = new int[1 << f.ClassSub[c]];
                for (int j = 0; j < f.SubBooks[c].Length; j++)
                    f.SubBooks[c][j] = r.Read(8) - 1;
            }
            f.Multiplier = r.Read(2) + 1;
            int rangeBits = r.Read(4);
            var xs = new List<int> { 0, 1 << rangeBits };
            for (int i = 0; i < parts; i++)
                for (int j = 0; j < f.ClassDims[f.PartitionClass[i]]; j++)
                    xs.Add(r.Read(rangeBits));
            f.X = xs.ToArray();
            f.Values = xs.Count;
            f.Sorted = Enumerable.Range(0, f.Values).OrderBy(i => f.X[i]).ThenBy(i => i).ToArray();
            f.Low = new int[f.Values];
            f.High = new int[f.Values];
            for (int i = 2; i < f.Values; i++)
            {
                int lo = 0, hi = 1, lx = -1, hx = int.MaxValue;
                for (int j = 0; j < i; j++)
                {
                    int x = f.X[j];
                    if (x < f.X[i] && x > lx)
                    {
                        lx = x;
                        lo = j;
                    }
                    if (x > f.X[i] && x < hx)
                    {
                        hx = x;
                        hi = j;
                    }
                }
                f.Low[i] = lo;
                f.High[i] = hi;
            }
            return f;
        }

        /// <summary>Decode this packet's floor and render the curve into <paramref name="curve"/>[0..n2). Returns
        /// false when the channel is unused.</summary>
        public bool Decode(ref BitReader r, Codebook[] books, int[] y, float[] curve, int n2)
        {
            if (Type == 0)
                return Decode0(ref r, books, curve, n2);
            if (r.Read(1) == 0)
                return false;
            int range = RangeOf[Multiplier - 1], bits = ILog(range - 1);
            y[0] = r.Read(bits);
            y[1] = r.Read(bits);
            int off = 2;
            for (int i = 0; i < PartitionClass.Length; i++)
            {
                int cls = PartitionClass[i], cdim = ClassDims[cls], cbits = ClassSub[cls], csub = (1 << cbits) - 1;
                int cval = 0;
                if (cbits > 0)
                {
                    cval = books[ClassMaster[cls]].Decode(ref r);
                    if (cval < 0)
                        cval = 0;
                }
                for (int j = 0; j < cdim; j++)
                {
                    int book = SubBooks[cls][cval & csub];
                    cval >>= cbits;
                    if (book >= 0)
                    {
                        int v = books[book].Decode(ref r);
                        y[off++] = v < 0 ? 0 : v;
                    }
                    else
                        y[off++] = 0;
                }
            }
            // amplitude synthesis (step 1)
            Span<bool> step2 = stackalloc bool[Values];
            Span<int> fy = stackalloc int[Values];
            step2[0] = step2[1] = true;
            fy[0] = y[0];
            fy[1] = y[1];
            for (int i = 2; i < Values; i++)
            {
                int lo = Low[i], hi = High[i];
                int pred = RenderPoint(X[lo], fy[lo], X[hi], fy[hi], X[i]);
                int val = y[i], highroom = range - pred, lowroom = pred;
                int room = highroom < lowroom ? highroom * 2 : lowroom * 2;
                if (val != 0)
                {
                    step2[lo] = step2[hi] = step2[i] = true;
                    if (val >= room)
                        fy[i] = highroom > lowroom ? val - lowroom + pred : pred - val + highroom - 1;
                    else
                        fy[i] = (val & 1) != 0 ? pred - ((val + 1) >> 1) : pred + (val >> 1);
                }
                else
                {
                    step2[i] = false;
                    fy[i] = pred;
                }
            }
            // curve synthesis (step 2)
            int lx = 0, ly = fy[Sorted[0]] * Multiplier;
            for (int q = 1; q < Values; q++)
            {
                int j = Sorted[q];
                if (!step2[j])
                    continue;
                int hy = fy[j] * Multiplier, hx = X[j];
                if (lx != hx)
                    RenderLine(lx, ly, hx, hy, curve, n2);
                lx = hx;
                ly = hy;
            }
            if (lx < n2)
            {
                float v = InverseDb[Math.Clamp(ly, 0, 255)];
                for (int i = lx; i < n2; i++)
                    curve[i] = v;
            }
            return true;
        }

        private static int RenderPoint(int x0, int y0, int x1, int y1, int x)
        {
            int dy = y1 - y0, adx = x1 - x0, ady = Math.Abs(dy);
            int err = ady * (x - x0), off = err / adx;
            return dy < 0 ? y0 - off : y0 + off;
        }

        private static void RenderLine(int x0, int y0, int x1, int y1, float[] v, int n)
        {
            int dy = y1 - y0, adx = x1 - x0, ady = Math.Abs(dy);
            int bas = dy / adx, sy = dy < 0 ? bas - 1 : bas + 1;
            int x = x0, y = y0, err = 0;
            ady -= Math.Abs(bas) * adx;
            if (x < n)
                v[x] = InverseDb[Math.Clamp(y, 0, 255)];
            int end = Math.Min(x1, n);
            for (x = x0 + 1; x < end; x++)
            {
                err += ady;
                if (err >= adx)
                {
                    err -= adx;
                    y += sy;
                }
                else
                    y += bas;
                v[x] = InverseDb[Math.Clamp(y, 0, 255)];
            }
        }

        private bool Decode0(ref BitReader r, Codebook[] books, float[] curve, int n2)
        {
            int amp = r.Read(AmpBits);
            if (amp == 0)
                return false;
            int bookNo = r.Read(ILog(Books0.Length));
            if (bookNo >= Books0.Length)
                return false;
            var book = books[Books0[bookNo]];
            _lsp ??= new float[Order + book.Dims + 1];
            var coef = _lsp;
            int i = 0;
            float last = 0;
            while (i < Order)
            {
                int e = book.Decode(ref r);
                if (e < 0 || book.Vectors == null)
                    return false;
                for (int d = 0; d < book.Dims && i < Order; d++)
                    coef[i++] = book.Vectors[e * book.Dims + d] + last;
                last = coef[i - 1];
            }
            // bark map for this block size
            if (_barkMap == null || _barkN != n2)
            {
                _barkN = n2;
                _barkMap = new int[n2 + 1];
                static double Bark(double x) => 13.1 * Math.Atan(.00074 * x) + 2.24 * Math.Atan(.0000000185 * x * x) + .0001 * x;
                for (int k = 0; k < n2; k++)
                    _barkMap[k] = Math.Min(BarkSize - 1, (int)Math.Floor(Bark(Rate * k / (2.0 * n2)) * BarkSize / Bark(.5 * Rate)));
                _barkMap[n2] = -1;
            }
            double ampD = amp;
            float offset = AmpOffset;
            int idx = 0;
            while (idx < n2)
            {
                double omega = Math.PI * _barkMap[idx] / BarkSize;
                double p, q, cw = Math.Cos(omega);
                if ((Order & 1) != 0)
                {
                    p = 1 - cw * cw;
                    q = 0.25;
                    for (int j = 0; j < (Order - 3) / 2 + 1; j++)
                    {
                        double t = cw - Math.Cos(coef[2 * j + 1]);
                        p *= 4 * t * t;
                    }
                    for (int j = 0; j < (Order - 1) / 2 + 1; j++)
                    {
                        double t = cw - Math.Cos(coef[2 * j]);
                        q *= 4 * t * t;
                    }
                }
                else
                {
                    p = (1 - cw) / 2;
                    q = (1 + cw) / 2;
                    for (int j = 0; j < (Order - 2) / 2 + 1; j++)
                    {
                        double t = cw - Math.Cos(coef[2 * j + 1]);
                        p *= 4 * t * t;
                    }
                    for (int j = 0; j < (Order - 2) / 2 + 1; j++)
                    {
                        double t = cw - Math.Cos(coef[2 * j]);
                        q *= 4 * t * t;
                    }
                }
                double lin = Math.Exp(.11512925 * (ampD * AmpOffset / ((1 << AmpBits) - 1) / Math.Sqrt(p + q) - AmpOffset));
                int b = _barkMap[idx];
                while (idx < n2 && _barkMap[idx] == b)
                    curve[idx++] = (float)lin;
            }
            return true;
        }
    }

    // ── residues ────────────────────────────────────────────────────────────────────────────

    internal sealed class Residue
    {
        public int Type, PartitionSize, Classifications, ClassBook, ClassBookDims;
        public long Begin, End;
        public int[,] Books = new int[0, 8];

        public static Residue Parse(ref BitReader r, Codebook[] books)
        {
            var s = new Residue { Type = r.Read(16) };
            if (s.Type > 2)
                throw new InvalidDataException("bad Vorbis residue type");
            s.Begin = r.Read(24);
            s.End = r.Read(24);
            s.PartitionSize = r.Read(24) + 1;
            s.Classifications = r.Read(6) + 1;
            s.ClassBook = r.Read(8);
            s.ClassBookDims = books[s.ClassBook].Dims;
            var cascade = new int[s.Classifications];
            for (int i = 0; i < s.Classifications; i++)
            {
                int low = r.Read(3);
                int high = r.Read(1) == 1 ? r.Read(5) : 0;
                cascade[i] = high * 8 + low;
            }
            s.Books = new int[s.Classifications, 8];
            for (int i = 0; i < s.Classifications; i++)
                for (int j = 0; j < 8; j++)
                    s.Books[i, j] = (cascade[i] & (1 << j)) != 0 ? r.Read(8) : -1;
            return s;
        }

        public void Decode(ref BitReader r, Codebook[] books, float[][] buf, int[] chans, int ch, bool[] noDecode, int n2,
                           int[][] cls, float[] interleave)
        {
            if (ch == 0)
                return;
            if (Type == 2)
            {
                bool any = false;
                for (int i = 0; i < ch; i++)
                if (!noDecode[chans[i]])
                    any = true;
                if (!any)
                    return;
                int size = n2 * ch;
                Array.Clear(interleave, 0, size);
                DecodeVectors(ref r, books, size, 1, cls, interleave, null, true, chans, noDecode);
                for (int c = 0; c < ch; c++)
                {
                    var dst = buf[chans[c]];
                    for (int i = 0, j = c; i < n2; i++, j += ch)
                        dst[i] += interleave[j];
                }
                return;
            }
            DecodeVectors(ref r, books, n2, ch, cls, null, buf, false, chans, noDecode);
        }

        private void DecodeVectors(ref BitReader r, Codebook[] books, int actualSize, int vectors, int[][] cls,
                                   float[]? single, float[][]? buf, bool type2, int[] chans, bool[] noDecode)
        {
            long limitBegin = Math.Min(Begin, actualSize), limitEnd = Math.Min(End, actualSize);
            int nToRead = (int)(limitEnd - limitBegin);
            if (nToRead <= 0)
                return;
            int partsToRead = nToRead / PartitionSize;
            var classBook = books[ClassBook];
            int cpc = classBook.Dims;
            for (int pass = 0; pass < 8; pass++)
            {
                int pc = 0;
                while (pc < partsToRead)
                {
                    if (pass == 0)
                    {
                        for (int j = 0; j < vectors; j++)
                        {
                            if (!type2 && noDecode[chans[j]])
                                continue;
                            int temp = classBook.Decode(ref r);
                            if (temp < 0)
                                return;   // end of packet
                            var cj = cls[j];
                            for (int i = cpc - 1; i >= 0; i--)
                            {
                                if (pc + i < cj.Length)
                                    cj[pc + i] = temp % Classifications;
                                temp /= Classifications;
                            }
                        }
                    }
                    for (int i = 0; i < cpc && pc < partsToRead; i++, pc++)
                    {
                        for (int j = 0; j < vectors; j++)
                        {
                            if (!type2 && noDecode[chans[j]])
                                continue;
                            int vq = Books[cls[j][pc], pass];
                            if (vq < 0)
                                continue;
                            var book = books[vq];
                            int offset = (int)limitBegin + pc * PartitionSize;
                            var v = type2 ? single! : buf![chans[j]];
                            if (!DecodePartition(ref r, book, v, offset))
                                return;
                        }
                    }
                }
            }
        }

        private bool DecodePartition(ref BitReader r, Codebook book, float[] v, int offset)
        {
            var vec = book.Vectors;
            if (vec == null)
                return false;
            int dims = book.Dims;
            if (Type == 0)
            {
                int step = PartitionSize / dims;
                for (int i = 0; i < step; i++)
                {
                    int e = book.Decode(ref r);
                    if (e < 0)
                        return false;
                    int b = e * dims;
                    for (int j = 0; j < dims; j++)
                        v[offset + i + j * step] += vec[b + j];
                }
            }
            else
            {
                int i = 0;
                while (i < PartitionSize)
                {
                    int e = book.Decode(ref r);
                    if (e < 0)
                        return false;
                    int b = e * dims;
                    for (int j = 0; j < dims && i < PartitionSize; j++, i++)
                        v[offset + i] += vec[b + j];
                }
            }
            return true;
        }
    }

    // ── mappings ────────────────────────────────────────────────────────────────────────────

    internal sealed class Mapping
    {
        public int Submaps, CouplingSteps;
        public int[] Magnitude = Array.Empty<int>(), Angle = Array.Empty<int>(), Mux = Array.Empty<int>();
        public int[] Floor = Array.Empty<int>(), Residue = Array.Empty<int>();

        public static Mapping Parse(ref BitReader r, int channels)
        {
            if (r.Read(16) != 0)
                throw new InvalidDataException("bad Vorbis mapping type");
            var m = new Mapping { Submaps = r.Read(1) == 1 ? r.Read(4) + 1 : 1 };
            if (r.Read(1) == 1)
            {
                m.CouplingSteps = r.Read(8) + 1;
                m.Magnitude = new int[m.CouplingSteps];
                m.Angle = new int[m.CouplingSteps];
                int bits = ILog(channels - 1);
                for (int i = 0; i < m.CouplingSteps; i++)
                {
                    m.Magnitude[i] = r.Read(bits);
                    m.Angle[i] = r.Read(bits);
                    if (m.Magnitude[i] == m.Angle[i] || m.Magnitude[i] >= channels || m.Angle[i] >= channels)
                        throw new InvalidDataException("bad Vorbis channel coupling");
                }
            }
            if (r.Read(2) != 0)
                throw new InvalidDataException("bad Vorbis mapping reserved bits");
            m.Mux = new int[channels];
            if (m.Submaps > 1)
            for (int c = 0; c < channels; c++)
                m.Mux[c] = r.Read(4);
            m.Floor = new int[m.Submaps];
            m.Residue = new int[m.Submaps];
            for (int s = 0; s < m.Submaps; s++)
            {
                r.Read(8);
                m.Floor[s] = r.Read(8);
                m.Residue[s] = r.Read(8);
            }
            return m;
        }
    }

    // ── inverse MDCT (via a DCT-IV of size N/2 computed with an N/4-point complex FFT) ───────

    internal sealed unsafe class Imdct
    {
        private readonly int _n, _m, _l;           // N, M = N/2, L = N/4
        private readonly float[] _preRe, _preIm, _postRe, _postIm, _twRe, _twIm;
        private readonly int[] _rev;
        private readonly float[] _zr, _zi, _u;

        public Imdct(int n)
        {
            _n = n;
            _m = n / 2;
            _l = n / 4;
            _preRe = new float[_l];
            _preIm = new float[_l];
            _postRe = new float[_l];
            _postIm = new float[_l];
            for (int k = 0; k < _l; k++)
            {
                double a = Math.PI * (k + 0.125) / _m;
                _preRe[k] = (float)Math.Cos(a);
                _preIm[k] = (float)Math.Sin(a);
                _postRe[k] = (float)Math.Cos(a);
                _postIm[k] = (float)Math.Sin(a);
            }
            _twRe = new float[_l / 2 + 1];
            _twIm = new float[_l / 2 + 1];
            for (int k = 0; k <= _l / 2; k++)
            {
                double a = 2 * Math.PI * k / _l;
                _twRe[k] = (float)Math.Cos(a);
                _twIm[k] = (float)Math.Sin(a);
            }
            _rev = new int[_l];
            int bits = ILog(_l) - 1;
            for (int i = 0; i < _l; i++)
            {
                int r = 0;
                for (int b = 0; b < bits; b++)
                if ((i & (1 << b)) != 0)
                    r |= 1 << (bits - 1 - b);
                _rev[i] = r;
            }
            _zr = new float[_l];
            _zi = new float[_l];
            _u = new float[_m];
            _vdsp = Vdsp.Dct4Setup(_m);
            if (_vdsp != 0)
            {
                _alignedIn = (float*)System.Runtime.InteropServices.NativeMemory.AlignedAlloc((nuint)(_m * 4), 64);
                _alignedOut = (float*)System.Runtime.InteropServices.NativeMemory.AlignedAlloc((nuint)(_m * 4), 64);
            }
        }

        ~Imdct()
        {
            if (_alignedIn != null)
                System.Runtime.InteropServices.NativeMemory.AlignedFree(_alignedIn);
            if (_alignedOut != null)
                System.Runtime.InteropServices.NativeMemory.AlignedFree(_alignedOut);
        }

        private readonly nint _vdsp;
        private readonly float* _alignedIn, _alignedOut;

        /// <summary>In place: <paramref name="x"/>[0..N/2) spectrum → x[0..N) time samples,
        /// y[i] = Σ X[k] cos(2π/N (i + 1/2 + N/4)(k + 1/2)).</summary>
        public unsafe void Inverse(float[] x)
        {
            if (_vdsp != 0)
            {
                // vDSP picks its code path by buffer alignment: run it on 64-byte-aligned buffers so the result is the
                // same on every call (managed arrays move and align differently)
                new ReadOnlySpan<float>(x, 0, _m).CopyTo(new Span<float>(_alignedIn, _m));
                Vdsp.Dct4(_vdsp, _alignedIn, _alignedOut);
                new ReadOnlySpan<float>(_alignedOut, _m).CopyTo(_u);
                Unfold(x);
                return;
            }
            int m = _m, l = _l;
            // pre-twiddle into bit-reversed order: w_p = (x[2p] − i·x[M−1−2p]) · e^{iπ(p+1/8)/M}
            for (int p = 0; p < l; p++)
            {
                float a = x[2 * p], b = -x[m - 1 - 2 * p], c = _preRe[p], s = _preIm[p];
                int q = _rev[p];
                _zr[q] = a * c - b * s;
                _zi[q] = a * s + b * c;
            }
            // inverse FFT (e^{+2πi pq/L}), radix 2
            for (int size = 2; size <= l; size <<= 1)
            {
                int half = size >> 1, step = l / size;
                for (int start = 0; start < l; start += size)
                {
                    for (int k = 0; k < half; k++)
                    {
                        int t = k * step;                     // < L/2
                        float wr = _twRe[t], wi = _twIm[t];
                        int i0 = start + k, i1 = i0 + half;
                        float xr = _zr[i1] * wr - _zi[i1] * wi, xi = _zr[i1] * wi + _zi[i1] * wr;
                        _zr[i1] = _zr[i0] - xr;
                        _zi[i1] = _zi[i0] - xi;
                        _zr[i0] += xr;
                        _zi[i0] += xi;
                    }
                }
            }
            // post-twiddle: Z_q = e^{iπ(q+1/8)/M}·(...) → u[2q] = Re, u[M−1−2q] = Im
            var u = _u;
            for (int q = 0; q < l; q++)
            {
                float zr = _zr[q], zi = _zi[q], c = _postRe[q], s = _postIm[q];
                u[2 * q] = zr * c - zi * s;
                u[m - 1 - 2 * q] = zr * s + zi * c;
            }
            Unfold(x);
        }

        /// <summary>The DCT-IV u (in <see cref="_u"/>) unfolded into the N IMDCT outputs: index k = i + M/2;
        /// k &lt; M → u[k]; k &lt; 2M → −u[2M−1−k]; else −u[k−2M].</summary>
        private void Unfold(float[] x)
        {
            var u = _u;
            int m = _m, h = m / 2;
            // i in [0, M/2): k = i + h in [h, M) → u[i + h]
            Array.Copy(u, h, x, 0, m - h);
            // i in [M/2, 3M/2): k in [M, 2M) → −u[2M−1−k] = −u[3M/2 − 1 − i]
            for (int i = m - h, j = m - 1; i < m - h + m; i++, j--)
                x[i] = -u[j];
            // i in [3M/2, 2M): k in [2M, 5M/2) → −u[k − 2M] = −u[i − 3M/2]
            for (int i = m - h + m, j = 0; i < 2 * m; i++, j++)
                x[i] = -u[j];
        }
    }

    // ── Ogg pages and packets ───────────────────────────────────────────────────────────────

    internal sealed class Ogg : IDisposable
    {
        private readonly ByteSource _src;
        private long _pagePos = 0;          // file offset of the current page
        private long _nextPage = 0;         // file offset of the page after it
        private int _segIndex, _segCount;
        private readonly byte[] _lacing = new byte[255];
        private long _bodyPos;              // file offset of the next segment's data
        private long _granule;
        private bool _eos;
        private int _serial = -1;
        private byte[] _packet = new byte[1 << 16];
        private int _packetLen;
        public bool LastPageOfStream
        {
            get; private set;
        }
        public long PageStartOfNextPacket => _segIndex >= _segCount ? _nextPage : _pagePos;

        public Ogg(ByteSource s)
        {
            _src = s;
        }

        public record struct State(long PagePos, long NextPage, int SegIndex, int SegCount, long BodyPos, long Granule, bool Eos, byte[] Lacing);
        public State Save() => new(_pagePos, _nextPage, _segIndex, _segCount, _bodyPos, _granule, _eos, (byte[])_lacing.Clone());
        public void Restore(State s)
        {
            _pagePos = s.PagePos;
            _nextPage = s.NextPage;
            _segIndex = s.SegIndex;
            _segCount = s.SegCount;
            _bodyPos = s.BodyPos;
            _granule = s.Granule;
            _eos = s.Eos;
            Array.Copy(s.Lacing, _lacing, 255);
        }

        private bool ReadPage(long at)
        {
            while (true)
            {
                int i = _src.Ensure(at, 27, out int av);
                if (av < 27)
                    return false;
                var b = _src.Buf;
                if (b[i] != 'O' || b[i + 1] != 'g' || b[i + 2] != 'g' || b[i + 3] != 'S')
                {
                    // resync: scan for the next capture pattern
                    long p = at + 1;
                    bool found = false;
                    while (true)
                    {
                        int j = _src.Ensure(p, 4096, out int av2);
                        if (av2 < 4)
                            return false;
                        for (int k = 0; k + 4 <= av2; k++)
                            if (_src.Buf[j + k] == 'O' && _src.Buf[j + k + 1] == 'g' && _src.Buf[j + k + 2] == 'g' && _src.Buf[j + k + 3] == 'S')
                            {
                                at = p + k;
                                found = true;
                                break;
                            }
                        if (found)
                            break;
                        p += av2 - 3;
                    }
                    continue;
                }
                int htype = b[i + 5];
                long gran = BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(i + 6));
                int serial = BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(i + 14));
                int nseg = b[i + 26];
                i = _src.Ensure(at, 27 + nseg, out av);
                if (av < 27 + nseg)
                    return false;
                b = _src.Buf;
                int body = 0;
                for (int k = 0; k < nseg; k++)
                {
                    _lacing[k] = b[i + 27 + k];
                    body += _lacing[k];
                }
                if (_serial == -1)
                    _serial = serial;
                _pagePos = at;
                _nextPage = at + 27 + nseg + body;
                if (serial != _serial)
                {
                    at = _nextPage;
                    continue;
                }   // another logical stream: skip
                _segIndex = 0;
                _segCount = nseg;
                _bodyPos = at + 27 + nseg;
                _granule = gran;
                _eos = (htype & 4) != 0;
                LastPageOfStream = _eos || _nextPage >= _src.Length;
                return true;
            }
        }

        public bool NextPacket(out ReadOnlySpan<byte> packet) => NextPacket(out packet, out _, out _);

        /// <summary>Next complete packet; <paramref name="pageEnd"/>: it is the last packet completed on its page
        /// (whose granule position is <paramref name="granule"/>).</summary>
        public bool NextPacket(out ReadOnlySpan<byte> packet, out bool pageEnd, out long granule)
        {
            _packetLen = 0;
            packet = default;
            pageEnd = false;
            granule = -1;
            while (true)
            {
                if (_segIndex >= _segCount)
                {
                    if (!ReadPage(_nextPage))
                        return false;
                }
                int seg = _lacing[_segIndex++];
                if (_packetLen + seg > _packet.Length)
                    Array.Resize(ref _packet, Math.Max(_packet.Length * 2, _packetLen + seg));
                int i = _src.Ensure(_bodyPos, seg, out int av);
                if (av < seg)
                    return false;
                Buffer.BlockCopy(_src.Buf, i, _packet, _packetLen, seg);
                _packetLen += seg;
                _bodyPos += seg;
                if (seg < 255)
                {
                    // packet complete; is it the last one completed on this page?
                    bool last = true;
                    for (int k = _segIndex; k < _segCount; k++)
                    if (_lacing[k] < 255)
                    {
                        last = false;
                        break;
                    }
                    pageEnd = last;
                    granule = _granule;
                    packet = new ReadOnlySpan<byte>(_packet, 0, _packetLen);
                    return true;
                }
            }
        }

        /// <summary>Granule position of the stream's last page (seekable sources), −1 if unknown.</summary>
        public long LastGranule()
        {
            if (_src.Length == long.MaxValue)
                return -1;
            long len = _src.Length;
            for (long back = Math.Min(len, 65536); back <= len; back = Math.Min(len, back * 4))
            {
                long from = len - back;
                int i = _src.Ensure(from, (int)back, out int av);
                var b = _src.Buf;
                long best = -1;
                for (int k = av - 27; k >= 0; k--)
                {
                    if (b[i + k] != 'O' || b[i + k + 1] != 'g' || b[i + k + 2] != 'g' || b[i + k + 3] != 'S')
                        continue;
                    int serial = BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(i + k + 14));
                    if (_serial != -1 && serial != _serial)
                        continue;
                    long g = BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(i + k + 6));
                    if (g >= 0)
                    {
                        best = g;
                        break;
                    }
                }
                if (best >= 0)
                {
                    RestoreWindow();
                    return best;
                }
                if (back == len)
                    break;
            }
            RestoreWindow();
            return -1;
        }

        private void RestoreWindow()
        {
        }

        /// <summary>File offset of a page whose granule is at most <paramref name="target"/>, <paramref name="pagesBack"/>
        /// pages before the first page past it (pre-roll for the overlap); the audio start when the target is early.</summary>
        public long FindPageBefore(long target, long audioStart, int pagesBack)
        {
            var pages = new List<long>();
            long p = audioStart;
            while (true)
            {
                int i = _src.Ensure(p, 27, out int av);
                if (av < 27)
                    break;
                var b = _src.Buf;
                if (b[i] != 'O' || b[i + 1] != 'g' || b[i + 2] != 'g' || b[i + 3] != 'S')
                    break;
                long g = BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(i + 6));
                int nseg = b[i + 26];
                i = _src.Ensure(p, 27 + nseg, out av);
                if (av < 27 + nseg)
                    break;
                int body = 0;
                for (int k = 0; k < nseg; k++)
                    body += _src.Buf[i + 27 + k];
                if (g >= 0 && g > target)
                    break;
                pages.Add(p);
                p += 27 + nseg + body;
            }
            if (pages.Count <= pagesBack)
                return audioStart;
            return pages[pages.Count - 1 - pagesBack];
        }

        /// <summary>Continue reading at the page at <paramref name="offset"/>; a packet continued from the previous page
        /// is skipped.</summary>
        public void SeekToPage(long offset, bool skipContinued)
        {
            _segIndex = _segCount = 0;
            _nextPage = offset;
            if (!ReadPage(offset))
                return;
            int i = _src.Ensure(_pagePos, 27, out _);
            bool continued = (_src.Buf[i + 5] & 1) != 0;
            if (skipContinued && continued)
            {
                while (_segIndex < _segCount)
                {
                    int seg = _lacing[_segIndex++];
                    _bodyPos += seg;
                    if (seg < 255)
                        break;
                }
            }
        }

        public void Dispose() => _src.Dispose();
    }
}
