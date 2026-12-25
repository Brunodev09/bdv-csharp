using System.Buffers.Binary;
using System.IO.Compression;

namespace BdvEngine.Dom.Typography;

/// <summary>
/// [dom-text] Web font files → plain sfnt (TrueType / OpenType) bytes, as a browser's font loader (OTS + the WOFF2 reference
/// decoder) turns them before the platform rasteriser sees them:
/// <list type="bullet">
/// <item><b>WOFF 2.0</b> (W3C REC): Brotli stream, the table directory with known-tag indices and UIntBase128 lengths, the
/// <c>glyf</c> / <c>loca</c> transform (contour / point / flag / glyph / composite / bbox / instruction streams, triplet-encoded
/// coordinates, the overlap-simple bitmap) and the <c>hmtx</c> transform (left side bearings rebuilt from the glyph boxes).</item>
/// <item><b>WOFF 1.0</b>: per-table zlib.</item>
/// <item>TrueType / OpenType (<c>0x00010000</c>, <c>true</c>, <c>OTTO</c>) pass through unchanged.</item>
/// </list>
/// Collections (<c>ttcf</c> flavour) are rejected (no web font in use ships one).
/// </summary>
public static class WebFontFile
{
    /// <summary>Decode <paramref name="data"/> (WOFF2, WOFF or an sfnt) into sfnt bytes; throws <see cref="InvalidDataException"/>
    /// on a malformed file.</summary>
    public static byte[] ToSfnt(byte[] data)
    {
        if (data.Length < 12)
            throw new InvalidDataException("font file too short");
        uint sig = U32(data, 0);
        return sig switch
        {
            0x774F4632 => Woff2(data),          // 'wOF2'
            0x774F4646 => Woff1(data),          // 'wOFF'
            0x00010000 or 0x74727565 or 0x4F54544F => data,   // TrueType, 'true', 'OTTO'
            _ => throw new InvalidDataException($"not a font file (signature 0x{sig:x8})"),
        };
    }

    /// <summary>[underhock] CSS <c>size-adjust</c>: a copy of the font whose glyphs, advances and line metrics are all
    /// <paramref name="scale"/> times as large. Every reader divides by the font's units per em, so a smaller em square
    /// (the <c>head</c> table's) is all it takes.</summary>
    public static byte[] ScaleEm(byte[] sfnt, double scale)
    {
        const uint headTag = 0x68656164;
        const int unitsPerEmAt = 18;
        var scaled = (byte[])sfnt.Clone();
        int tables = scaled[4] << 8 | scaled[5];
        for (int table = 0; table < tables; table++)
        {
            int record = 12 + table * 16;
            if (U32(scaled, record) != headTag)
                continue;
            int at = (int)U32(scaled, record + 8) + unitsPerEmAt;
            int unitsPerEm = scaled[at] << 8 | scaled[at + 1];
            int adjusted = Math.Clamp((int)Math.Round(unitsPerEm / scale), 16, 16384);
            scaled[at] = (byte)(adjusted >> 8);
            scaled[at + 1] = (byte)adjusted;
        }
        return scaled;
    }

    /// <summary>The format of a font file from its first bytes: "woff2", "woff", "truetype", "opentype" or null.</summary>
    public static string? Sniff(ReadOnlySpan<byte> head)
    {
        if (head.Length < 4)
            return null;
        return BinaryPrimitives.ReadUInt32BigEndian(head) switch
        {
            0x774F4632 => "woff2",
            0x774F4646 => "woff",
            0x4F54544F => "opentype",
            0x00010000 or 0x74727565 => "truetype",
            _ => null,
        };
    }

    // ── WOFF 1 ────────────────────────────────────────────────────────────────────

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] once per face, heavy: never tier 0
    private static byte[] Woff1(byte[] d)
    {
        uint flavor = U32(d, 4);
        int numTables = U16(d, 12);
        if (44 + numTables * 20 > d.Length)
            throw new InvalidDataException("woff: truncated table directory");
        var tables = new List<(uint tag, byte[] bytes)>(numTables);
        for (int i = 0; i < numTables; i++)
        {
            int e = 44 + i * 20;
            uint tag = U32(d, e);
            int off = (int)U32(d, e + 4), comp = (int)U32(d, e + 8), orig = (int)U32(d, e + 12);
            if (off < 0 || comp < 0 || orig < 0 || (long)off + comp > d.Length)
                throw new InvalidDataException("woff: table out of range");
            byte[] bytes;
            if (comp < orig)
            {
                bytes = new byte[orig];
                using var z = new ZLibStream(new MemoryStream(d, off, comp, writable: false), CompressionMode.Decompress);
                int n = 0;
                while (n < orig)
                {
                    int r = z.Read(bytes, n, orig - n);
                    if (r <= 0)
                        break;
                    n += r;
                }
                if (n != orig)
                    throw new InvalidDataException("woff: zlib table shorter than its original length");
            }
            else
                bytes = d.AsSpan(off, orig).ToArray();
            tables.Add((tag, bytes));
        }
        return BuildSfnt(flavor, tables);
    }

    // ── WOFF 2 ────────────────────────────────────────────────────────────────────

    private static readonly string[] KnownTags =
    {
        "cmap", "head", "hhea", "hmtx", "maxp", "name", "OS/2", "post", "cvt ", "fpgm", "glyf", "loca", "prep", "CFF ", "VORG", "EBDT",
        "EBLC", "gasp", "hdmx", "kern", "LTSH", "PCLT", "VDMX", "vhea", "vmtx", "BASE", "GDEF", "GPOS", "GSUB", "EBSC", "JSTF", "MATH",
        "CBDT", "CBLC", "COLR", "CPAL", "SVG ", "sbix", "acnt", "avar", "bdat", "bloc", "bsln", "cvar", "fdsc", "feat", "fmtx", "fvar",
        "gvar", "hsty", "just", "lcar", "mort", "morx", "opbd", "prop", "trak", "Zapf", "Silf", "Glat", "Gloc", "Feat", "Sill",
    };

    private const uint TagGlyf = 0x676C7966, TagLoca = 0x6C6F6361, TagHmtx = 0x686D7478, TagHead = 0x68656164, TagHhea = 0x68686561, TagMaxp = 0x6D617870;

    private sealed class W2Table
    {
        public uint Tag; public int Version; public uint OrigLength, TransformLength; public bool Transformed; public int Offset; public byte[]? Out;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] once per face, heavy: never tier 0
    private static byte[] Woff2(byte[] d)
    {
        uint flavor = U32(d, 4);
        if (flavor == 0x74746366)
            throw new InvalidDataException("woff2: font collections are not supported");
        int numTables = U16(d, 12);
        uint totalCompressed = U32(d, 20);
        int p = 48;
        var tables = new W2Table[numTables];
        long streamSize = 0;
        for (int i = 0; i < numTables; i++)
        {
            if (p >= d.Length)
                throw new InvalidDataException("woff2: truncated table directory");
            int flags = d[p++];
            int idx = flags & 0x3f;
            uint tag;
            if (idx == 63)
            {
                tag = U32(d, p);
                p += 4;
            }
            else
                tag = TagOf(KnownTags[idx]);
            var t = new W2Table { Tag = tag, Version = (flags >> 6) & 3 };
            t.OrigLength = Base128(d, ref p);
            // glyf / loca: version 0 is the transform, 3 the null transform; every other table: 0 = null transform
            t.Transformed = tag is TagGlyf or TagLoca ? t.Version == 0 : t.Version != 0;
            t.TransformLength = t.Transformed ? Base128(d, ref p) : t.OrigLength;
            if (tag == TagLoca && t.Transformed && t.TransformLength != 0)
                throw new InvalidDataException("woff2: transformed loca must be empty");
            t.Offset = (int)streamSize;
            streamSize += t.TransformLength;
            tables[i] = t;
        }
        if ((long)p + totalCompressed > d.Length || streamSize > 256L << 20)
            throw new InvalidDataException("woff2: bad stream sizes");
        var stream = new byte[streamSize];
        if (!BrotliDecoder.TryDecompress(d.AsSpan(p, (int)totalCompressed), stream, out int written) || written != streamSize)
            throw new InvalidDataException("woff2: Brotli stream did not decode to the table sizes");

        W2Table? glyf = null, loca = null, hmtx = null, head = null, hhea = null, maxp = null;
        foreach (var t in tables)
            switch (t.Tag)
            {
                case TagGlyf:
                    glyf = t;
                    break;
                case TagLoca:
                    loca = t;
                    break;
                case TagHmtx:
                    hmtx = t;
                    break;
                case TagHead:
                    head = t;
                    break;
                case TagHhea:
                    hhea = t;
                    break;
                case TagMaxp:
                    maxp = t;
                    break;
            }
        // untransformed tables are copied as they are
        foreach (var t in tables)
        if (!t.Transformed)
            t.Out = stream.AsSpan(t.Offset, (int)t.OrigLength).ToArray();
        short[]? xMins = null;
        if (glyf is { Transformed: true })
        {
            if (loca == null)
                throw new InvalidDataException("woff2: transformed glyf without loca");
            (glyf.Out, loca.Out, xMins, int indexFormat) = ReconstructGlyf(stream.AsSpan(glyf.Offset, (int)glyf.TransformLength));
            if (head?.Out is { Length: >= 54 } hb)
                BinaryPrimitives.WriteInt16BigEndian(hb.AsSpan(50), (short)indexFormat);
        }
        else if (loca is { Transformed: true })
            throw new InvalidDataException("woff2: transformed loca without transformed glyf");
        if (hmtx is { Transformed: true })
        {
            if (hhea?.Out == null || maxp?.Out == null)
                throw new InvalidDataException("woff2: hmtx transform needs hhea and maxp");
            int numHMetrics = U16(hhea.Out, 34), numGlyphs = U16(maxp.Out, 4);
            xMins ??= GlyphXMins(glyf?.Out, loca?.Out, head?.Out, numGlyphs);
            hmtx.Out = ReconstructHmtx(stream.AsSpan(hmtx.Offset, (int)hmtx.TransformLength), numHMetrics, numGlyphs, xMins);
        }
        foreach (var t in tables)
        if (t.Out == null)
            throw new InvalidDataException("woff2: unsupported transform of " + TagName(t.Tag));
        // the font was transformed: checkSumAdjustment is recomputed below; head.flags bit 11 marks a lossless-modified font
        if (head?.Out is { Length: >= 18 } h)
            BinaryPrimitives.WriteUInt16BigEndian(h.AsSpan(16), (ushort)(U16(h, 16) | 0x0800));
        return BuildSfnt(flavor, tables.Select(t => (t.Tag, t.Out!)).ToList());
    }

    /// <summary>The <c>glyf</c> transform (WOFF2 §5.1–5.3) → glyf + loca tables, each glyph's xMin (for the hmtx transform) and
    /// the loca format.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] once per face, heavy: never tier 0
    private static (byte[] glyf, byte[] loca, short[] xMins, int indexFormat) ReconstructGlyf(ReadOnlySpan<byte> s)
    {
        if (s.Length < 36)
            throw new InvalidDataException("woff2: glyf header truncated");
        int optionFlags = BinaryPrimitives.ReadUInt16BigEndian(s[2..]);
        int numGlyphs = BinaryPrimitives.ReadUInt16BigEndian(s[4..]);
        int indexFormat = BinaryPrimitives.ReadUInt16BigEndian(s[6..]);
        var sizes = new int[7];
        for (int i = 0; i < 7; i++)
            sizes[i] = (int)BinaryPrimitives.ReadUInt32BigEndian(s[(8 + 4 * i)..]);
        int off = 36;
        var streams = new int[8];
        for (int i = 0; i < 7; i++)
        {
            streams[i] = off;
            off += sizes[i];
            if (off > s.Length || sizes[i] < 0)
                throw new InvalidDataException("woff2: glyf stream out of range");
        }
        int overlapOff = -1;
        if ((optionFlags & 1) != 0)
        {
            overlapOff = off;
            off += (numGlyphs + 7) >> 3;
            if (off > s.Length)
                throw new InvalidDataException("woff2: overlap bitmap out of range");
        }
        var src = s.ToArray();
        int nContour = streams[0], nPoints = streams[1], flagS = streams[2], glyphS = streams[3], compS = streams[4], bboxS = streams[5], instrS = streams[6];
        int bboxBitmap = bboxS, bboxBitmapLen = ((numGlyphs + 31) >> 5) << 2;
        int bboxData = bboxS + bboxBitmapLen;

        var glyf = new MemoryStream(Math.Max(1024, s.Length * 2));
        var loca = new int[numGlyphs + 1];
        var xMins = new short[numGlyphs];
        var pts = new List<(int x, int y, bool on)>();
        var endPts = new List<int>();
        var buf = new byte[64];
        for (int g = 0; g < numGlyphs; g++)
        {
            loca[g] = (int)glyf.Position;
            int nc = (short)((src[nContour] << 8) | src[nContour + 1]);
            nContour += 2;
            bool hasBox = (src[bboxBitmap + (g >> 3)] & (0x80 >> (g & 7))) != 0;
            if (nc == 0)
            {
                if (hasBox)
                    throw new InvalidDataException("woff2: empty glyph with a bbox");
                continue;
            }
            if (nc > 0)
            {
                // simple glyph
                endPts.Clear();
                pts.Clear();
                int total = 0;
                for (int c = 0; c < nc; c++)
                {
                    total += Read255(src, ref nPoints);
                    endPts.Add(total - 1);
                }
                int x = 0, y = 0;
                for (int i = 0; i < total; i++)
                {
                    int flag = src[flagS++];
                    bool on = (flag >> 7) == 0;
                    flag &= 0x7f;
                    int dx, dy;
                    if (flag < 10)
                    {
                        dx = 0;
                        dy = WithSign(flag, ((flag & 14) << 7) + src[glyphS]);
                        glyphS += 1;
                    }
                    else if (flag < 20)
                    {
                        dx = WithSign(flag, (((flag - 10) & 14) << 7) + src[glyphS]);
                        dy = 0;
                        glyphS += 1;
                    }
                    else if (flag < 84)
                    {
                        int b0 = flag - 20, b1 = src[glyphS];
                        glyphS += 1;
                        dx = WithSign(flag, 1 + (b0 & 0x30) + (b1 >> 4));
                        dy = WithSign(flag >> 1, 1 + ((b0 & 0x0c) << 2) + (b1 & 0x0f));
                    }
                    else if (flag < 120)
                    {
                        int b0 = flag - 84;
                        dx = WithSign(flag, 1 + ((b0 / 12) << 8) + src[glyphS]);
                        dy = WithSign(flag >> 1, 1 + (((b0 % 12) >> 2) << 8) + src[glyphS + 1]);
                        glyphS += 2;
                    }
                    else if (flag < 124)
                    {
                        int b2 = src[glyphS + 1];
                        dx = WithSign(flag, (src[glyphS] << 4) + (b2 >> 4));
                        dy = WithSign(flag >> 1, ((b2 & 0x0f) << 8) + src[glyphS + 2]);
                        glyphS += 3;
                    }
                    else
                    {
                        dx = WithSign(flag, (src[glyphS] << 8) + src[glyphS + 1]);
                        dy = WithSign(flag >> 1, (src[glyphS + 2] << 8) + src[glyphS + 3]);
                        glyphS += 4;
                    }
                    x += dx;
                    y += dy;
                    pts.Add((x, y, on));
                }
                int instrLen = Read255(src, ref glyphS);
                int xMin, yMin, xMax, yMax;
                if (hasBox)
                {
                    xMin = S16(src, bboxData);
                    yMin = S16(src, bboxData + 2);
                    xMax = S16(src, bboxData + 4);
                    yMax = S16(src, bboxData + 6);
                    bboxData += 8;
                }
                else
                {
                    xMin = yMin = int.MaxValue;
                    xMax = yMax = int.MinValue;
                    foreach (var q in pts)
                    {
                        xMin = Math.Min(xMin, q.x);
                        xMax = Math.Max(xMax, q.x);
                        yMin = Math.Min(yMin, q.y);
                        yMax = Math.Max(yMax, q.y);
                    }
                    if (pts.Count == 0)
                        xMin = yMin = xMax = yMax = 0;
                }
                xMins[g] = (short)xMin;
                W16(glyf, nc);
                W16(glyf, xMin);
                W16(glyf, yMin);
                W16(glyf, xMax);
                W16(glyf, yMax);
                foreach (var e in endPts)
                    W16(glyf, e);
                W16(glyf, instrLen);
                glyf.Write(src, instrS, instrLen);
                instrS += instrLen;
                bool overlap = overlapOff >= 0 && (src[overlapOff + (g >> 3)] & (0x80 >> (g & 7))) != 0;
                WritePoints(glyf, pts, overlap);
            }
            else
            {
                // composite glyph: the component records verbatim, the bbox from the bbox stream (mandatory)
                if (!hasBox)
                    throw new InvalidDataException("woff2: composite glyph without a bbox");
                int start = compS;
                bool haveInstr = false;
                int fl;
                do
                {
                    fl = (src[compS] << 8) | src[compS + 1];
                    haveInstr |= (fl & 0x0100) != 0;
                    int len = 4 + ((fl & 0x0001) != 0 ? 4 : 2);
                    if ((fl & 0x0008) != 0)
                        len += 2;
                    else if ((fl & 0x0040) != 0)
                        len += 4;
                    else if ((fl & 0x0080) != 0)
                        len += 8;
                    compS += len;
                } while ((fl & 0x0020) != 0);
                int xMin = S16(src, bboxData);
                xMins[g] = (short)xMin;
                W16(glyf, -1);
                glyf.Write(src, bboxData, 8);
                bboxData += 8;
                glyf.Write(src, start, compS - start);
                if (haveInstr)
                {
                    int instrLen = Read255(src, ref glyphS);
                    W16(glyf, instrLen);
                    glyf.Write(src, instrS, instrLen);
                    instrS += instrLen;
                }
            }
            // glyph records stay 4-byte aligned (2 for the short loca format, whose offsets are halved)
            int align = indexFormat == 0 ? 2 : 4;
            while (glyf.Position % align != 0)
                glyf.WriteByte(0);
        }
        loca[numGlyphs] = (int)glyf.Position;
        byte[] locaBytes;
        if (indexFormat == 0)
        {
            if (loca[numGlyphs] > 0x1FFFE)
                throw new InvalidDataException("woff2: glyf too large for the short loca format");
            locaBytes = new byte[(numGlyphs + 1) * 2];
            for (int i = 0; i <= numGlyphs; i++)
                BinaryPrimitives.WriteUInt16BigEndian(locaBytes.AsSpan(i * 2), (ushort)(loca[i] / 2));
        }
        else
        {
            locaBytes = new byte[(numGlyphs + 1) * 4];
            for (int i = 0; i <= numGlyphs; i++)
                BinaryPrimitives.WriteUInt32BigEndian(locaBytes.AsSpan(i * 4), (uint)loca[i]);
        }
        return (glyf.ToArray(), locaBytes, xMins, indexFormat);
    }

    /// <summary>Flags (with repeats), x and y coordinates of a simple glyph (the reference encoder's layout).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] once per face, heavy: never tier 0
    private static void WritePoints(MemoryStream o, List<(int x, int y, bool on)> pts, bool overlap)
    {
        int n = pts.Count;
        var flags = new List<byte>(n);
        var xs = new MemoryStream();
        var ys = new MemoryStream();
        int lastX = 0, lastY = 0, lastFlag = -1, repeat = 0;
        for (int i = 0; i < n; i++)
        {
            var q = pts[i];
            int f = q.on ? 0x01 : 0;
            if (overlap && i == 0)
                f |= 0x40;
            int dx = q.x - lastX, dy = q.y - lastY;
            if (dx == 0)
                f |= 0x10;
            else if (dx > -256 && dx < 256)
            {
                f |= 0x02 | (dx > 0 ? 0x10 : 0);
                xs.WriteByte((byte)Math.Abs(dx));
            }
            else
                W16(xs, dx);
            if (dy == 0)
                f |= 0x20;
            else if (dy > -256 && dy < 256)
            {
                f |= 0x04 | (dy > 0 ? 0x20 : 0);
                ys.WriteByte((byte)Math.Abs(dy));
            }
            else
                W16(ys, dy);
            if (f == lastFlag && repeat != 255)
            {
                flags[^1] |= 0x08;
                repeat++;
            }
            else
            {
                if (repeat != 0)
                {
                    flags.Add((byte)repeat);
                }
                flags.Add((byte)f);
                repeat = 0;
            }
            lastX = q.x;
            lastY = q.y;
            lastFlag = f;
        }
        if (repeat != 0)
            flags.Add((byte)repeat);
        // a repeat count byte follows the flag it repeats: rebuild the run-length layout in order
        o.Write(flags.ToArray());
        xs.WriteTo(o);
        ys.WriteTo(o);
    }

    /// <summary>The <c>hmtx</c> transform (WOFF2 §5.4): advances, then the side bearings that were kept; omitted ones are the
    /// glyphs' xMin.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] once per face, heavy: never tier 0
    private static byte[] ReconstructHmtx(ReadOnlySpan<byte> s, int numHMetrics, int numGlyphs, short[] xMins)
    {
        int flags = s[0];
        int p = 1;
        bool noLsb = (flags & 1) != 0, noLeft = (flags & 2) != 0;
        var adv = new ushort[numHMetrics];
        for (int i = 0; i < numHMetrics; i++)
        {
            adv[i] = BinaryPrimitives.ReadUInt16BigEndian(s[p..]);
            p += 2;
        }
        var lsb = new short[numGlyphs];
        for (int i = 0; i < numHMetrics; i++)
        {
            if (noLsb)
                lsb[i] = i < xMins.Length ? xMins[i] : (short)0;
            else
            {
                lsb[i] = BinaryPrimitives.ReadInt16BigEndian(s[p..]);
                p += 2;
            }
        }
        for (int i = numHMetrics; i < numGlyphs; i++)
        {
            if (noLeft)
                lsb[i] = i < xMins.Length ? xMins[i] : (short)0;
            else
            {
                lsb[i] = BinaryPrimitives.ReadInt16BigEndian(s[p..]);
                p += 2;
            }
        }
        var o = new byte[numHMetrics * 4 + (numGlyphs - numHMetrics) * 2];
        int w = 0;
        for (int i = 0; i < numHMetrics; i++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(o.AsSpan(w), adv[i]);
            BinaryPrimitives.WriteInt16BigEndian(o.AsSpan(w + 2), lsb[i]);
            w += 4;
        }
        for (int i = numHMetrics; i < numGlyphs; i++)
        {
            BinaryPrimitives.WriteInt16BigEndian(o.AsSpan(w), lsb[i]);
            w += 2;
        }
        return o;
    }

    /// <summary>xMin of every glyph read from an untransformed glyf / loca (an hmtx transform without a glyf transform).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] once per face, heavy: never tier 0
    private static short[] GlyphXMins(byte[]? glyf, byte[]? loca, byte[]? head, int numGlyphs)
    {
        var r = new short[numGlyphs];
        if (glyf == null || loca == null || head == null)
            return r;
        bool longLoca = S16(head, 50) != 0;
        for (int g = 0; g < numGlyphs; g++)
        {
            int a = longLoca ? (int)U32(loca, g * 4) : U16(loca, g * 2) * 2;
            int b = longLoca ? (int)U32(loca, g * 4 + 4) : U16(loca, g * 2 + 2) * 2;
            if (b > a && a + 4 <= glyf.Length)
                r[g] = (short)S16(glyf, a + 2);
        }
        return r;
    }

    // ── sfnt assembly ─────────────────────────────────────────────────────────────

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] once per face, heavy: never tier 0
    private static byte[] BuildSfnt(uint flavor, List<(uint tag, byte[] bytes)> tables)
    {
        tables.Sort((a, b) => a.tag.CompareTo(b.tag));
        int n = tables.Count;
        int pos = 12 + 16 * n;
        int total = pos;
        foreach (var t in tables)
            total += (t.bytes.Length + 3) & ~3;
        var o = new byte[total];
        BinaryPrimitives.WriteUInt32BigEndian(o, flavor);
        BinaryPrimitives.WriteUInt16BigEndian(o.AsSpan(4), (ushort)n);
        int es = 0;
        while ((2 << es) <= n)
            es++;
        int sr = (1 << es) * 16;
        BinaryPrimitives.WriteUInt16BigEndian(o.AsSpan(6), (ushort)sr);
        BinaryPrimitives.WriteUInt16BigEndian(o.AsSpan(8), (ushort)es);
        BinaryPrimitives.WriteUInt16BigEndian(o.AsSpan(10), (ushort)(n * 16 - sr));
        int headAt = -1;
        for (int i = 0; i < n; i++)
        {
            var (tag, bytes) = tables[i];
            if (tag == TagHead && bytes.Length >= 12)
            {
                headAt = pos;
                Array.Clear(bytes, 8, 4);
            }
            int rec = 12 + 16 * i;
            BinaryPrimitives.WriteUInt32BigEndian(o.AsSpan(rec), tag);
            BinaryPrimitives.WriteUInt32BigEndian(o.AsSpan(rec + 4), Checksum(bytes));
            BinaryPrimitives.WriteUInt32BigEndian(o.AsSpan(rec + 8), (uint)pos);
            BinaryPrimitives.WriteUInt32BigEndian(o.AsSpan(rec + 12), (uint)bytes.Length);
            bytes.CopyTo(o, pos);
            pos += (bytes.Length + 3) & ~3;
        }
        if (headAt >= 0)
            BinaryPrimitives.WriteUInt32BigEndian(o.AsSpan(headAt + 8), 0xB1B0AFBA - Checksum(o));
        return o;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] once per face, heavy: never tier 0
    private static uint Checksum(byte[] b)
    {
        uint sum = 0;
        int n = b.Length & ~3;
        for (int i = 0; i < n; i += 4)
            sum += BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(i));
        if (n < b.Length)
        {
            uint last = 0;
            for (int i = n; i < b.Length; i++)
                last |= (uint)b[i] << (24 - 8 * (i - n));
            sum += last;
        }
        return sum;
    }

    // ── primitives ─────────────────────────────────────────────────────────────────

    private static uint U32(byte[] d, int o) => o + 4 <= d.Length ? BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(o)) : throw new InvalidDataException("font: read past the end");
    private static int U16(byte[] d, int o) => o + 2 <= d.Length ? BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(o)) : throw new InvalidDataException("font: read past the end");
    private static int S16(byte[] d, int o) => o + 2 <= d.Length ? BinaryPrimitives.ReadInt16BigEndian(d.AsSpan(o)) : throw new InvalidDataException("font: read past the end");
    private static int WithSign(int flag, int v) => (flag & 1) != 0 ? v : -v;
    private static void W16(Stream s, int v)
    {
        s.WriteByte((byte)(v >> 8));
        s.WriteByte((byte)v);
    }
    private static uint TagOf(string t) => (uint)(t[0] << 24 | t[1] << 16 | t[2] << 8 | t[3]);
    private static string TagName(uint t) => new(new[] { (char)(t >> 24), (char)((t >> 16) & 0xff), (char)((t >> 8) & 0xff), (char)(t & 0xff) });

    private static uint Base128(byte[] d, ref int p)
    {
        uint acc = 0;
        for (int i = 0; i < 5; i++)
        {
            if (p >= d.Length)
                throw new InvalidDataException("woff2: truncated UIntBase128");
            byte b = d[p++];
            if (i == 0 && b == 0x80)
                throw new InvalidDataException("woff2: UIntBase128 with a leading zero");
            if ((acc & 0xFE000000) != 0)
                throw new InvalidDataException("woff2: UIntBase128 overflow");
            acc = (acc << 7) | (uint)(b & 0x7f);
            if ((b & 0x80) == 0)
                return acc;
        }
        throw new InvalidDataException("woff2: UIntBase128 longer than 5 bytes");
    }

    private static int Read255(byte[] d, ref int p)
    {
        int code = d[p++];
        if (code == 253)
        {
            int v = (d[p] << 8) | d[p + 1];
            p += 2;
            return v;
        }
        if (code == 255)
            return d[p++] + 253;
        if (code == 254)
            return d[p++] + 253 * 2;
        return code;
    }
}
