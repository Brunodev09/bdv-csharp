using System.Buffers.Binary;
using System.Numerics;
using BdvEngine.CanvasRaster;

namespace BdvEngine;

/// <summary>
/// OpenType font variations for TrueType-outline variable fonts (San Francisco: wght / opsz / wdth / GRAD): axes (fvar),
/// axis remapping (avar), glyph outline and phantom-point deltas (gvar, with IUP for sparse point sets) and advance-width
/// deltas (HVAR). Outlines are read from glyf/loca directly (simple and composite glyphs).
/// </summary>
internal sealed class VarFont
{
    private readonly byte[] _d;
    private readonly int _glyf, _loca, _gvar, _hvar, _hmtx, _avar, _trak, _gpos, _gdef;
    private readonly bool _longLoca;
    private readonly int _numHMetrics, _numGlyphs;
    public readonly int UnitsPerEm;
    public readonly (string tag, float min, float def, float max)[] Axes;
    private readonly List<(float from, float to)>[]? _avarMaps;
    // gvar
    private readonly int _gvAxisCount, _gvSharedCount, _gvShared, _gvData, _gvGlyphCount;
    private readonly bool _gvLongOffsets;
    private readonly int _gvOffsets;

    private static readonly Dictionary<string, VarFont?> _cache = new();

    /// <summary>The variation data of a font file (null when it is not a TrueType variable font).</summary>
    public static VarFont? Load(string path)
    {
        lock (_cache)
        {
            if (_cache.TryGetValue(path, out var v))
                return v;
            try
            {
                v = File.Exists(path) ? Create(File.ReadAllBytes(path)) : null;
            }
            catch { v = null; }
            _cache[path] = v;
            return v;
        }
    }

    private static VarFont? Create(byte[] d)
    {
        var t = Tables(d);
        if (!t.ContainsKey("fvar") || !t.ContainsKey("gvar") || !t.ContainsKey("glyf"))
            return null;
        return new VarFont(d, t);
    }

    private static Dictionary<string, int> Tables(byte[] d)
    {
        var t = new Dictionary<string, int>();
        int n = U16(d, 4);
        for (int i = 0; i < n; i++)
        {
            int r = 12 + 16 * i;
            string tag = System.Text.Encoding.ASCII.GetString(d, r, 4);
            t[tag] = (int)U32(d, r + 8);
        }
        return t;
    }

    private VarFont(byte[] d, Dictionary<string, int> t)
    {
        _d = d;
        _glyf = t["glyf"];
        _loca = t["loca"];
        _gvar = t["gvar"];
        _hvar = t.GetValueOrDefault("HVAR", -1);
        _hmtx = t["hmtx"];
        _avar = t.GetValueOrDefault("avar", -1);
        _trak = t.GetValueOrDefault("trak", -1);
        _gpos = t.GetValueOrDefault("GPOS", -1);
        _gdef = t.GetValueOrDefault("GDEF", -1);
        int head = t["head"];
        UnitsPerEm = U16(d, head + 18);
        _longLoca = I16(d, head + 50) != 0;
        _numHMetrics = U16(d, t["hhea"] + 34);
        _numGlyphs = U16(d, t["maxp"] + 4);
        // fvar
        int fv = t["fvar"];
        int axOff = U16(d, fv + 4), axCount = U16(d, fv + 8), axSize = U16(d, fv + 10);
        Axes = new (string, float, float, float)[axCount];
        for (int a = 0; a < axCount; a++)
        {
            int r = fv + axOff + a * axSize;
            Axes[a] = (System.Text.Encoding.ASCII.GetString(d, r, 4), Fixed(d, r + 4), Fixed(d, r + 8), Fixed(d, r + 12));
        }
        // avar
        if (_avar >= 0)
        {
            int count = U16(d, _avar + 6);
            _avarMaps = new List<(float, float)>[count];
            int p = _avar + 8;
            for (int a = 0; a < count; a++)
            {
                int n = U16(d, p);
                p += 2;
                _avarMaps[a] = new List<(float, float)>(n);
                for (int k = 0; k < n; k++)
                {
                    _avarMaps[a].Add((F2Dot14(d, p), F2Dot14(d, p + 2)));
                    p += 4;
                }
            }
        }
        // gvar
        _gvAxisCount = U16(d, _gvar + 4);
        _gvSharedCount = U16(d, _gvar + 6);
        _gvShared = _gvar + (int)U32(d, _gvar + 8);
        _gvGlyphCount = U16(d, _gvar + 12);
        _gvLongOffsets = (U16(d, _gvar + 14) & 1) != 0;
        _gvData = _gvar + (int)U32(d, _gvar + 16);
        _gvOffsets = _gvar + 20;
    }

    // ── coordinates ─────────────────────────────────────────────────────────────

    /// <summary>Normalized coordinates (−1..1, after avar) for user values by axis tag (missing axes: default).</summary>
    public float[] Normalize(IReadOnlyDictionary<string, float> user)
    {
        var n = new float[Axes.Length];
        for (int a = 0; a < Axes.Length; a++)
        {
            var (tag, min, def, max) = Axes[a];
            float v = user.TryGetValue(tag, out var u) ? Math.Clamp(u, min, max) : def;
            float c = v < def ? (def > min ? -(def - v) / (def - min) : 0) : v > def ? (max > def ? (v - def) / (max - def) : 0) : 0;
            if (_avarMaps != null && a < _avarMaps.Length && _avarMaps[a].Count > 0)
            {
                var m = _avarMaps[a];
                for (int k = 1; k < m.Count; k++)
                    if (c <= m[k].from)
                    {
                        var (f0, t0) = m[k - 1];
                        var (f1, t1) = m[k];
                        c = f1 == f0 ? t0 : t0 + (t1 - t0) * (c - f0) / (f1 - f0);
                        break;
                    }
            }
            n[a] = MathF.Round(c * 16384) / 16384;
        }
        return n;
    }

    // ── outlines ────────────────────────────────────────────────────────────────

    private struct Pt
    {
        public float X, Y; public bool On;
    }

    /// <summary>The varied outline of <paramref name="glyph"/> in font units (y up) and its varied advance (font units).
    /// Contours of quadratic segments as (points, on-curve flags, contour end indices).</summary>
    public bool Outline(int glyph, float[] coords, List<Vector2> pts, List<bool> on, List<int> ends, out float advance)
    {
        pts.Clear();
        on.Clear();
        ends.Clear();
        advance = BaseAdvance(glyph);
        var list = new List<Pt>();
        var endList = new List<int>();
        if (!Load(glyph, coords, list, endList, 0, out float advDelta))
        {
            advance += advDelta;
            return false;
        }
        advance += AdvanceDelta(glyph, coords, advDelta);
        foreach (var p in list)
        {
            pts.Add(new Vector2(p.X, p.Y));
            on.Add(p.On);
        }
        ends.AddRange(endList);
        return true;
    }

    /// <summary>The varied advance width (font units).</summary>
    public float Advance(int glyph, float[] coords)
    {
        float b = BaseAdvance(glyph);
        if (_hvar >= 0)
            return b + HvarDelta(glyph, coords);
        var list = new List<Pt>();
        var ends = new List<int>();
        Load(glyph, coords, list, ends, 0, out float d);
        return b + d;
    }

    private float AdvanceDelta(int glyph, float[] coords, float phantomDelta) => _hvar >= 0 ? HvarDelta(glyph, coords) : phantomDelta;

    private int BaseAdvance(int glyph)
    {
        int i = Math.Min(glyph, _numHMetrics - 1);
        return U16(_d, _hmtx + 4 * i);
    }

    private int Lsb(int glyph)
    {
        if (glyph < _numHMetrics)
            return I16(_d, _hmtx + 4 * glyph + 2);
        return I16(_d, _hmtx + 4 * _numHMetrics + 2 * (glyph - _numHMetrics));
    }

    private (int off, int len) GlyfRange(int glyph)
    {
        if (glyph < 0 || glyph >= _numGlyphs)
            return (0, 0);
        int a, b;
        if (_longLoca)
        {
            a = (int)U32(_d, _loca + 4 * glyph);
            b = (int)U32(_d, _loca + 4 * glyph + 4);
        }
        else
        {
            a = U16(_d, _loca + 2 * glyph) * 2;
            b = U16(_d, _loca + 2 * glyph + 2) * 2;
        }
        return (_glyf + a, b - a);
    }

    /// <summary>Append the varied points of a glyph (recursing into components). Returns false for an empty glyph.
    /// <paramref name="advDelta"/>: the phantom-point advance delta.</summary>
    private bool Load(int glyph, float[] coords, List<Pt> outPts, List<int> outEnds, int depth, out float advDelta)
    {
        advDelta = 0;
        var (off, len) = GlyfRange(glyph);
        if (depth > 8)
            return false;
        if (len <= 0)
        {
            // empty glyph: still has phantom points
            var ph = new Pt[4];
            Phantoms(glyph, 0, ph, 0);
            ApplyDeltas(glyph, coords, ph, Array.Empty<int>());
            advDelta = (ph[1].X - ph[0].X) - BaseAdvance(glyph);
            return false;
        }
        int nc = I16(_d, off);
        int xMin = I16(_d, off + 2);
        if (nc >= 0)
        {
            int p = off + 10;
            var ends = new int[nc];
            for (int i = 0; i < nc; i++)
            {
                ends[i] = U16(_d, p);
                p += 2;
            }
            int n = nc == 0 ? 0 : ends[^1] + 1;
            int instr = U16(_d, p);
            p += 2 + instr;
            var flags = new byte[n];
            for (int i = 0; i < n;)
            {
                byte f = _d[p++];
                flags[i++] = f;
                if ((f & 8) != 0)
                {
                    int rep = _d[p++];
                    for (int k = 0; k < rep && i < n; k++)
                        flags[i++] = f;
                }
            }
            var pts = new Pt[n + 4];
            int v = 0;
            for (int i = 0; i < n; i++)
            {
                byte f = flags[i];
                if ((f & 2) != 0)
                {
                    int dx = _d[p++];
                    v += (f & 16) != 0 ? dx : -dx;
                }
                else if ((f & 16) == 0)
                {
                    v += I16(_d, p);
                    p += 2;
                }
                pts[i].X = v;
                pts[i].On = (f & 1) != 0;
            }
            v = 0;
            for (int i = 0; i < n; i++)
            {
                byte f = flags[i];
                if ((f & 4) != 0)
                {
                    int dy = _d[p++];
                    v += (f & 32) != 0 ? dy : -dy;
                }
                else if ((f & 32) == 0)
                {
                    v += I16(_d, p);
                    p += 2;
                }
                pts[i].Y = v;
            }
            Phantoms(glyph, xMin, pts, n);
            ApplyDeltas(glyph, coords, pts, ends);
            advDelta = (pts[n + 1].X - pts[n].X) - BaseAdvance(glyph);
            // phantom point 1 moves the glyph horizontally (lsb change): outlines are relative to it
            float shift = pts[n].X - (xMin - Lsb(glyph));
            int baseIdx = outPts.Count;
            for (int i = 0; i < n; i++)
                outPts.Add(new Pt { X = pts[i].X - shift, Y = pts[i].Y, On = pts[i].On });
            foreach (var e in ends)
                outEnds.Add(baseIdx + e);
            return n > 0;
        }
        else
        {
            // composite: one "point" per component (its offset) + 4 phantoms
            var comps = new List<(int glyph, int flags, float dx, float dy, float a, float b, float c, float d)>();
            int p = off + 10;
            while (true)
            {
                int flags = U16(_d, p), gi = U16(_d, p + 2);
                p += 4;
                float dx, dy;
                if ((flags & 1) != 0)
                {
                    dx = I16(_d, p);
                    dy = I16(_d, p + 2);
                    p += 4;
                }
                else
                {
                    dx = (sbyte)_d[p];
                    dy = (sbyte)_d[p + 1];
                    p += 2;
                }
                float ta = 1, tb = 0, tc = 0, td = 1;
                if ((flags & 8) != 0)
                {
                    ta = td = F2Dot14(_d, p);
                    p += 2;
                }
                else if ((flags & 0x40) != 0)
                {
                    ta = F2Dot14(_d, p);
                    td = F2Dot14(_d, p + 2);
                    p += 4;
                }
                else if ((flags & 0x80) != 0)
                {
                    ta = F2Dot14(_d, p);
                    tb = F2Dot14(_d, p + 2);
                    tc = F2Dot14(_d, p + 4);
                    td = F2Dot14(_d, p + 6);
                    p += 8;
                }
                comps.Add((gi, flags, dx, dy, ta, tb, tc, td));
                if ((flags & 0x20) == 0)
                    break;
            }
            int n = comps.Count;
            var pts = new Pt[n + 4];
            for (int i = 0; i < n; i++)
            {
                pts[i].X = comps[i].dx;
                pts[i].Y = comps[i].dy;
            }
            Phantoms(glyph, xMin, pts, n);
            ApplyDeltas(glyph, coords, pts, Array.Empty<int>(), composite: true);
            advDelta = (pts[n + 1].X - pts[n].X) - BaseAdvance(glyph);
            float shift = pts[n].X - (xMin - Lsb(glyph));
            bool any = false;
            for (int i = 0; i < n; i++)
            {
                var c = comps[i];
                var sub = new List<Pt>();
                var subEnds = new List<int>();
                if (!Load(c.glyph, coords, sub, subEnds, depth + 1, out _))
                    continue;
                any = true;
                int baseIdx = outPts.Count;
                float ox = (c.flags & 2) != 0 ? pts[i].X - shift : 0, oy = (c.flags & 2) != 0 ? pts[i].Y : 0;
                foreach (var q in sub)
                    outPts.Add(new Pt { X = c.a * q.X + c.c * q.Y + ox, Y = c.b * q.X + c.d * q.Y + oy, On = q.On });
                foreach (var e in subEnds)
                    outEnds.Add(baseIdx + e);
            }
            return any;
        }
    }

    private void Phantoms(int glyph, int xMin, Pt[] pts, int n)
    {
        float lsbOrigin = xMin - Lsb(glyph);
        pts[n] = new Pt { X = lsbOrigin, Y = 0 };
        pts[n + 1] = new Pt { X = lsbOrigin + BaseAdvance(glyph), Y = 0 };
        pts[n + 2] = new Pt { X = 0, Y = 0 };
        pts[n + 3] = new Pt { X = 0, Y = 0 };
    }

    // ── gvar ────────────────────────────────────────────────────────────────────

    private void ApplyDeltas(int glyph, float[] coords, Pt[] pts, int[] ends, bool composite = false)
    {
        if (glyph >= _gvGlyphCount)
            return;
        int a, b;
        if (_gvLongOffsets)
        {
            a = (int)U32(_d, _gvOffsets + 4 * glyph);
            b = (int)U32(_d, _gvOffsets + 4 * glyph + 4);
        }
        else
        {
            a = U16(_d, _gvOffsets + 2 * glyph) * 2;
            b = U16(_d, _gvOffsets + 2 * glyph + 2) * 2;
        }
        if (b <= a)
            return;
        int gv = _gvData + a;
        int countWord = U16(_d, gv);
        bool sharedPoints = (countWord & 0x8000) != 0;
        int tupleCount = countWord & 0x0FFF;
        int dataOff = gv + U16(_d, gv + 2);
        int hp = gv + 4;
        int nPts = pts.Length;
        var orig = (Pt[])pts.Clone();
        int sp = dataOff;
        ushort[]? shared = null;
        if (sharedPoints)
            shared = ReadPoints(ref sp, nPts);
        var peak = new float[_gvAxisCount];
        var start = new float[_gvAxisCount];
        var end = new float[_gvAxisCount];
        var dx = new float[nPts];
        var dy = new float[nPts];
        for (int t = 0; t < tupleCount; t++)
        {
            int size = U16(_d, hp), idx = U16(_d, hp + 2);
            hp += 4;
            if ((idx & 0x8000) != 0)
            {
                for (int k = 0; k < _gvAxisCount; k++)
                    peak[k] = F2Dot14(_d, hp + 2 * k);
                hp += 2 * _gvAxisCount;
            }
            else
            {
                int si = idx & 0x0FFF;
                for (int k = 0; k < _gvAxisCount; k++)
                    peak[k] = F2Dot14(_d, _gvShared + (si * _gvAxisCount + k) * 2);
            }
            bool inter = (idx & 0x4000) != 0;
            if (inter)
            {
                for (int k = 0; k < _gvAxisCount; k++)
                    start[k] = F2Dot14(_d, hp + 2 * k);
                hp += 2 * _gvAxisCount;
                for (int k = 0; k < _gvAxisCount; k++)
                    end[k] = F2Dot14(_d, hp + 2 * k);
                hp += 2 * _gvAxisCount;
            }
            int tupleData = sp;
            sp += size;
            float scalar = 1;
            for (int k = 0; k < _gvAxisCount && scalar != 0; k++)
            {
                float pk = peak[k];
                if (pk == 0)
                    continue;
                float v = k < coords.Length ? coords[k] : 0;
                if (v == pk)
                    continue;
                if (inter)
                {
                    float s0 = start[k], e0 = end[k];
                    if (s0 > pk || pk > e0 || (s0 < 0 && e0 > 0 && pk != 0))
                        continue;
                    if (v < s0 || v > e0)
                    {
                        scalar = 0;
                        break;
                    }
                    scalar *= v < pk ? (pk == s0 ? 1 : (v - s0) / (pk - s0)) : (e0 == pk ? 1 : (e0 - v) / (e0 - pk));
                }
                else
                {
                    if (v == 0 || v < MathF.Min(0, pk) || v > MathF.Max(0, pk))
                    {
                        scalar = 0;
                        break;
                    }
                    scalar *= v / pk;
                }
            }
            if (scalar == 0)
                continue;
            int q = tupleData;
            ushort[]? points = (idx & 0x2000) != 0 ? ReadPoints(ref q, nPts) : shared;
            int count = points?.Length ?? nPts;
            var xs = ReadDeltas(ref q, count);
            var ys = ReadDeltas(ref q, count);
            if (points == null)
            {
                for (int i = 0; i < nPts; i++)
                {
                    dx[i] += xs[i] * scalar;
                    dy[i] += ys[i] * scalar;
                }
            }
            else
            {
                var tx = new float[nPts];
                var ty = new float[nPts];
                var touched = new bool[nPts];
                for (int i = 0; i < count; i++)
                {
                    int pi = points[i];
                    if (pi >= nPts)
                        continue;
                    tx[pi] += xs[i];
                    ty[pi] += ys[i];
                    touched[pi] = true;
                }
                if (!composite)
                    Iup(orig, ends, touched, tx, ty, nPts - 4);
                for (int i = 0; i < nPts; i++)
                {
                    dx[i] += tx[i] * scalar;
                    dy[i] += ty[i] * scalar;
                }
            }
        }
        for (int i = 0; i < nPts; i++)
        {
            pts[i].X += dx[i];
            pts[i].Y += dy[i];
        }
    }

    /// <summary>Infer deltas of untouched points of each contour from the touched ones (IUP).</summary>
    private static void Iup(Pt[] o, int[] ends, bool[] touched, float[] tx, float[] ty, int nOutline)
    {
        int s = 0;
        foreach (int e in ends)
        {
            if (e >= nOutline)
                break;
            int first = -1;
            for (int i = s; i <= e; i++)
            if (touched[i])
            {
                first = i;
                break;
            }
            if (first >= 0)
            {
                int cur = first;
                do
                {
                    int next = cur + 1 > e ? s : cur + 1;
                    while (!touched[next])
                        next = next + 1 > e ? s : next + 1;
                    // untouched between cur and next (cyclic)
                    for (int i = cur + 1 > e ? s : cur + 1; i != next; i = i + 1 > e ? s : i + 1)
                    {
                        tx[i] = Interp(o[i].X, o[cur].X, o[next].X, tx[cur], tx[next]);
                        ty[i] = Interp(o[i].Y, o[cur].Y, o[next].Y, ty[cur], ty[next]);
                    }
                    cur = next;
                } while (cur != first);
            }
            s = e + 1;
        }
    }

    private static float Interp(float p, float p1, float p2, float d1, float d2)
    {
        if (p1 == p2)
            return d1 == d2 ? d1 : 0;
        if (p1 > p2)
        {
            (p1, p2) = (p2, p1);
            (d1, d2) = (d2, d1);
        }
        if (p <= p1)
            return d1;
        if (p >= p2)
            return d2;
        return d1 + (d2 - d1) * (p - p1) / (p2 - p1);
    }

    private ushort[]? ReadPoints(ref int p, int nPts)
    {
        int count = _d[p++];
        if (count == 0)
            return null;   // all points
        if ((count & 0x80) != 0)
            count = ((count & 0x7F) << 8) | _d[p++];
        var r = new ushort[count];
        int i = 0, last = 0;
        while (i < count)
        {
            int c = _d[p++];
            bool words = (c & 0x80) != 0;
            int run = (c & 0x7F) + 1;
            for (int k = 0; k < run && i < count; k++)
            {
                int v;
                if (words)
                {
                    v = U16(_d, p);
                    p += 2;
                }
                else
                    v = _d[p++];
                last += v;
                r[i++] = (ushort)last;
            }
        }
        return r;
    }

    private float[] ReadDeltas(ref int p, int count)
    {
        var r = new float[count];
        int i = 0;
        while (i < count)
        {
            int c = _d[p++];
            int run = (c & 0x3F) + 1;
            if ((c & 0x80) != 0)
            {
                i += run;
                continue;
            }
            bool words = (c & 0x40) != 0;
            for (int k = 0; k < run && i < count; k++)
            {
                if (words)
                {
                    r[i++] = I16(_d, p);
                    p += 2;
                }
                else
                    r[i++] = (sbyte)_d[p++];
            }
        }
        return r;
    }

    // ── HVAR (item variation store) ─────────────────────────────────────────────

    private float HvarDelta(int glyph, float[] coords)
    {
        int h = _hvar;
        int store = h + (int)U32(_d, h + 4);
        int mapOff = (int)U32(_d, h + 8);
        int outer, inner;
        if (mapOff != 0)
        {
            int m = h + mapOff;
            int format = _d[m], entryFormat = _d[m + 1];
            int mapCount = format == 0 ? U16(_d, m + 2) : (int)U32(_d, m + 2);
            int data = m + (format == 0 ? 4 : 6);
            int entrySize = ((entryFormat >> 4) & 3) + 1, innerBits = (entryFormat & 0xF) + 1;
            int gi = Math.Min(glyph, mapCount - 1);
            uint entry = 0;
            for (int k = 0; k < entrySize; k++)
                entry = (entry << 8) | _d[data + gi * entrySize + k];
            outer = (int)(entry >> innerBits);
            inner = (int)(entry & ((1u << innerBits) - 1));
        }
        else
        {
            outer = 0;
            inner = glyph;
        }
        return ItemDelta(store, outer, inner, coords);
    }

    private float ItemDelta(int store, int outer, int inner, float[] coords)
    {
        int regionList = store + (int)U32(_d, store + 2);
        int dataCount = U16(_d, store + 6);
        if (outer >= dataCount)
            return 0;
        int data = store + (int)U32(_d, store + 8 + 4 * outer);
        int itemCount = U16(_d, data), wordCount = U16(_d, data + 2), regionCount = U16(_d, data + 4);
        bool longWords = (wordCount & 0x8000) != 0;
        wordCount &= 0x7FFF;
        if (inner >= itemCount)
            return 0;
        int regionIdx = data + 6;
        int rowSize = longWords ? wordCount * 4 + (regionCount - wordCount) * 2 : wordCount * 2 + (regionCount - wordCount);
        int row = regionIdx + regionCount * 2 + inner * rowSize;
        int axisCount = U16(_d, regionList);
        float sum = 0;
        int q = row;
        for (int r = 0; r < regionCount; r++)
        {
            int delta;
            if (r < wordCount)
            {
                if (longWords)
                {
                    delta = (int)U32(_d, q);
                    q += 4;
                }
                else
                {
                    delta = I16(_d, q);
                    q += 2;
                }
            }
            else
            {
                if (longWords)
                {
                    delta = I16(_d, q);
                    q += 2;
                }
                else
                {
                    delta = (sbyte)_d[q];
                    q += 1;
                }
            }
            int ri = U16(_d, regionIdx + 2 * r);
            int reg = regionList + 4 + ri * axisCount * 6;
            float scalar = 1;
            for (int a = 0; a < axisCount && scalar != 0; a++)
            {
                float s = F2Dot14(_d, reg + a * 6), pk = F2Dot14(_d, reg + a * 6 + 2), e = F2Dot14(_d, reg + a * 6 + 4);
                if (pk == 0 || s > pk || pk > e || (s < 0 && e > 0))
                    continue;
                float v = a < coords.Length ? coords[a] : 0;
                if (v == pk)
                    continue;
                if (v <= s || v >= e)
                {
                    scalar = 0;
                    break;
                }
                scalar *= v < pk ? (v - s) / (pk - s) : (e - v) / (e - pk);
            }
            sum += delta * scalar;
        }
        return sum;
    }

    // ── GPOS pair kerning (with variation deltas from GDEF's item variation store) ──

    private List<int>? _kernSubtables;

    private List<int> KernSubtables()
    {
        if (_kernSubtables != null)
            return _kernSubtables;
        var list = new List<int>();
        if (_gpos >= 0)
        {
            int featList = _gpos + U16(_d, _gpos + 6), lookupList = _gpos + U16(_d, _gpos + 8);
            var lookups = new SortedSet<int>();
            int fc = U16(_d, featList);
            for (int i = 0; i < fc; i++)
            {
                int r = featList + 2 + 6 * i;
                if (System.Text.Encoding.ASCII.GetString(_d, r, 4) != "kern")
                    continue;
                int f = featList + U16(_d, r + 4);
                int n = U16(_d, f + 2);
                for (int k = 0; k < n; k++)
                    lookups.Add(U16(_d, f + 4 + 2 * k));
            }
            foreach (int li in lookups)
            {
                int l = lookupList + U16(_d, lookupList + 2 + 2 * li);
                int type = U16(_d, l), sub = U16(_d, l + 4);
                for (int k = 0; k < sub; k++)
                {
                    int st = l + U16(_d, l + 6 + 2 * k);
                    if (type == 9)
                    {
                        if (U16(_d, st + 2) != 2)
                            continue;
                        st += (int)U32(_d, st + 4);
                    }
                    else if (type != 2)
                        continue;
                    list.Add(st);
                }
                list.Add(-1);   // lookup boundary: the first matching subtable of a lookup applies
            }
        }
        return _kernSubtables = list;
    }

    private readonly Dictionary<(int, int, int), float> _kernCache = new();

    /// <summary>Pair kerning (font units) between two glyphs at normalized coordinates (cache key: <paramref name="instanceId"/>).</summary>
    public float Kerning(int g1, int g2, float[] coords, int instanceId)
    {
        lock (_kernCache)
        {
            if (_kernCache.TryGetValue((g1, g2, instanceId), out var cached))
                return cached;
            float sum = 0;
            bool doneInLookup = false;
            foreach (int st in KernSubtables())
            {
                if (st < 0)
                {
                    doneInLookup = false;
                    continue;
                }
                if (doneInLookup)
                    continue;
                if (PairValue(st, g1, g2, coords, out float v))
                {
                    sum += v;
                    doneInLookup = true;
                }
            }
            if (_kernCache.Count > 200000)
                _kernCache.Clear();
            _kernCache[(g1, g2, instanceId)] = sum;
            return sum;
        }
    }

    private bool PairValue(int st, int g1, int g2, float[] coords, out float value)
    {
        value = 0;
        int format = U16(_d, st);
        int cov = CoverageIndex(st + U16(_d, st + 2), g1);
        if (cov < 0)
            return false;
        int vf1 = U16(_d, st + 4), vf2 = U16(_d, st + 6);
        int len1 = ValueSize(vf1), len2 = ValueSize(vf2);
        if (format == 1)
        {
            int setCount = U16(_d, st + 8);
            if (cov >= setCount)
                return false;
            int set = st + U16(_d, st + 10 + 2 * cov);
            int n = U16(_d, set);
            int rec = 2 + len1 + len2;
            int lo = 0, hi = n - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                int r = set + 2 + mid * rec;
                int g = U16(_d, r);
                if (g == g2)
                {
                    value = XAdvance(st, r + 2, vf1, coords);
                    return true;
                }
                if (g < g2)
                    lo = mid + 1;
                else
                    hi = mid - 1;
            }
            return false;
        }
        if (format == 2)
        {
            int cd1 = st + U16(_d, st + 8), cd2 = st + U16(_d, st + 10);
            int c1n = U16(_d, st + 12), c2n = U16(_d, st + 14);
            int c1 = ClassOf(cd1, g1), c2 = ClassOf(cd2, g2);
            if (c1 >= c1n || c2 >= c2n)
                return false;
            int r = st + 16 + (c1 * c2n + c2) * (len1 + len2);
            value = XAdvance(st, r, vf1, coords);
            return true;
        }
        return false;
    }

    private static int ValueSize(int vf)
    {
        int n = 0;
        for (int b = 0; b < 8; b++)
        if ((vf & (1 << b)) != 0)
            n += 2;
        return n;
    }

    private float XAdvance(int st, int rec, int vf, float[] coords)
    {
        float x = 0;
        int p = rec;
        if ((vf & 1) != 0)
            p += 2;
        if ((vf & 2) != 0)
            p += 2;
        if ((vf & 4) != 0)
        {
            x = I16(_d, p);
            p += 2;
        }
        if ((vf & 8) != 0)
            p += 2;
        if ((vf & 0x10) != 0)
            p += 2;
        if ((vf & 0x20) != 0)
            p += 2;
        if ((vf & 0x40) != 0)
        {
            int dev = U16(_d, p);
            if (dev != 0 && _gdef >= 0)
            {
                int d = st + dev;
                if (U16(_d, d + 4) == 0x8000)
                {
                    int outer = U16(_d, d), inner = U16(_d, d + 2);
                    int storeOff = U16(_d, _gdef) == 1 && U16(_d, _gdef + 2) >= 3 ? (int)U32(_d, _gdef + 14) : 0;
                    if (storeOff != 0)
                        x += ItemDelta(_gdef + storeOff, outer, inner, coords);
                }
            }
        }
        return x;
    }

    private int CoverageIndex(int cov, int g)
    {
        int fmt = U16(_d, cov), n = U16(_d, cov + 2);
        if (fmt == 1)
        {
            int lo = 0, hi = n - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                int v = U16(_d, cov + 4 + 2 * mid);
                if (v == g)
                    return mid;
                if (v < g)
                    lo = mid + 1;
                else
                    hi = mid - 1;
            }
            return -1;
        }
        if (fmt == 2)
        {
            int lo = 0, hi = n - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                int r = cov + 4 + 6 * mid;
                int s = U16(_d, r), e = U16(_d, r + 2);
                if (g < s)
                    hi = mid - 1;
                else if (g > e)
                    lo = mid + 1;
                else
                    return U16(_d, r + 4) + g - s;
            }
        }
        return -1;
    }

    private int ClassOf(int cd, int g)
    {
        int fmt = U16(_d, cd);
        if (fmt == 1)
        {
            int start = U16(_d, cd + 2), n = U16(_d, cd + 4);
            return g >= start && g < start + n ? U16(_d, cd + 6 + 2 * (g - start)) : 0;
        }
        if (fmt == 2)
        {
            int n = U16(_d, cd + 2);
            int lo = 0, hi = n - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                int r = cd + 4 + 6 * mid;
                int s = U16(_d, r), e = U16(_d, r + 2);
                if (g < s)
                    hi = mid - 1;
                else if (g > e)
                    lo = mid + 1;
                else
                    return U16(_d, r + 4);
            }
        }
        return 0;
    }

    // ── trak (AAT tracking: what CoreText adds to every advance at a size) ──────

    /// <summary>The normal-track tracking at <paramref name="sizePx"/> in font units (linear between the table's sizes).</summary>
    public float Tracking(float sizePx)
    {
        if (_trak < 0)
            return 0;
        int horiz = U16(_d, _trak + 6);
        if (horiz == 0)
            return 0;
        int h = _trak + horiz;
        int nTracks = U16(_d, h), nSizes = U16(_d, h + 2);
        int sizes = _trak + (int)U32(_d, h + 4);
        if (nSizes == 0)
            return 0;
        for (int t = 0; t < nTracks; t++)
        {
            int e = h + 8 + 8 * t;
            if (Fixed(_d, e) != 0)
                continue;
            int vals = _trak + U16(_d, e + 6);
            float V(int i) => I16(_d, vals + 2 * i);
            float S(int i) => Fixed(_d, sizes + 4 * i);
            if (sizePx <= S(0))
                return V(0);
            for (int i = 1; i < nSizes; i++)
                if (sizePx <= S(i))
                    return V(i - 1) + (V(i) - V(i - 1)) * (sizePx - S(i - 1)) / (S(i) - S(i - 1));
            return V(nSizes - 1);
        }
        return 0;
    }

    // ── binary helpers ──────────────────────────────────────────────────────────

    private static int U16(byte[] d, int o) => (d[o] << 8) | d[o + 1];
    private static int I16(byte[] d, int o) => (short)((d[o] << 8) | d[o + 1]);
    private static uint U32(byte[] d, int o) => BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(o, 4));
    private static float Fixed(byte[] d, int o) => (int)U32(d, o) / 65536f;
    private static float F2Dot14(byte[] d, int o) => (short)U16(d, o) / 16384f;
}

/// <summary>A named instance of a variable TrueType face (e.g. San Francisco at weight 700, optical size 13): shares the
/// base face's cmap / metrics / kerning; outlines and advances come from <see cref="VarFont"/>.</summary>
internal sealed class VariationFace : FontFace
{
    public readonly FontFace Base;
    public readonly VarFont Var;
    public readonly float[] Coords;
    /// <summary>CoreText's tracking at this instance's size (font units added to every advance).</summary>
    public readonly float TrackingUnits;
    private readonly Dictionary<int, float> _adv = new();

    public VariationFace(FontFace @base, VarFont v, float[] coords, int weight, string tag, float tracking)
        : base(@base.Name + "@" + tag, @base.Family, @base.SubFamily, weight, @base.Italic, @base.Path)
    {
        Base = @base;
        Var = v;
        Coords = coords;
        TrackingUnits = tracking;
        Ascent = @base.Ascent;
        Descent = @base.Descent;
        LineGap = @base.LineGap;
    }

    private static int _ids;
    private readonly int _id = Interlocked.Increment(ref _ids);

    /// <summary>GPOS pair kerning in font units at this instance's variation coordinates.</summary>
    public float KerningUnits(int g1, int g2) => Var.Kerning(g1, g2, Coords, _id);

    /// <summary>Advance in font units (variations + tracking).</summary>
    public float AdvanceUnits(int glyph)
    {
        lock (_adv)
        {
            if (_adv.TryGetValue(glyph, out var a))
                return a;
            a = Var.Advance(glyph, Coords) + TrackingUnits;
            _adv[glyph] = a;
            return a;
        }
    }

    private static readonly Dictionary<(string path, int weight, int quarterPx), VariationFace> _instances = new();

    /// <summary>The instance of a variable face for a CSS weight and an optical size (font size in px), or the face
    /// itself when it has no variations.</summary>
    public static FontFace For(FontFace face, int weight, double sizePx)
    {
        if (face is VariationFace vf)
            face = vf.Base;
        var v = VarFont.Load(face.Path);
        if (v == null)
            return face;
        bool hasOpsz = v.Axes.Any(a => a.tag == "opsz"), hasWght = v.Axes.Any(a => a.tag == "wght");
        if (!hasOpsz && !hasWght)
            return face;
        int q = (int)Math.Round(sizePx * 4);   // per size: the optical size and the tracking follow it
        var key = (face.Path, weight, q);
        lock (_instances)
        {
            if (_instances.TryGetValue(key, out var inst))
                return inst;
            var user = new Dictionary<string, float>();
            if (hasWght)
                user["wght"] = weight;
            if (hasOpsz)
                user["opsz"] = (float)sizePx;
            inst = new VariationFace(face, v, v.Normalize(user), weight, $"w{weight}s{q / 4.0}", v.Tracking((float)sizePx));
            if (_instances.Count > 512)
                _instances.Clear();
            _instances[key] = inst;
            return inst;
        }
    }
}
