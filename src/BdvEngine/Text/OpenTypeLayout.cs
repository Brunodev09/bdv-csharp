using System.Runtime.CompilerServices;

namespace BdvEngine;

/// <summary>
/// [malleus-fonts] OpenType layout of a TTF/OTF face — what HarfBuzz (Chrome, every platform) does to horizontal text in a
/// simple script before it is drawn: the GSUB substitutions of the default features (<c>ccmp locl rlig calt clig liga rclt</c>:
/// ligatures, contextual alternates; single, multiple, ligature, context, chaining context, extension and reverse-chaining
/// lookups) and the GPOS positioning of <c>kern</c> (pair adjustment, formats 1 and 2, single adjustment, contextual
/// positioning, extension lookups), with lookup flags (ignore marks / bases / ligatures, mark filtering sets) from GDEF. A face
/// whose GPOS has no <c>kern</c> feature kerns from its legacy <c>kern</c> table instead (HarfBuzz's rule). As in Blink,
/// <c>liga clig dlig hlig calt</c> are off when letter-spacing is not 0 (<see cref="Shape"/>'s <c>ligatures</c>).
/// <para>Tables are read in place from the font bytes (no parse trees): shaping a run allocates nothing.</para>
/// <code>
/// var ot = OpenTypeLayout.For(face);                       // null for faces without a font file (atlases)
/// var buf = new ShapeBuffer();
/// buf.Clear(); foreach (var r in "office".EnumerateRunes()) buf.Add(ot.GlyphOf(r.Value), r.Value, cluster);
/// ot.Shape(buf, ligatures: true);                           // → buf.Glyph / Cluster / Advance / OffsetX (font units)
/// </code>
/// </summary>
public sealed class OpenTypeLayout
{
    private readonly byte[] _d;
    private readonly int _gsub, _gpos, _gdef, _kern, _hmtx, _cmapFace;
    private readonly int _numHMetrics, _numGlyphs;
    private readonly FontFace _face;
    /// <summary>Font units per em (head.unitsPerEm).</summary>
    public readonly int UnitsPerEm;
    /// <summary>GSUB lookups of the default features, in lookup-list order (with / without the ligature features).</summary>
    private readonly int[] _subLig, _subNoLig;
    private readonly int[] _subFigures;   // "tnum": digits of one width
    private readonly int[] _posKern;
    private readonly bool _gposHasKern;
    private readonly int _gdefClassDef, _gdefMarkAttach, _gdefMarkSets;
    /// <summary>Feature tags present in GSUB / GPOS (for reports and gates).</summary>
    public readonly string[] SubstitutionFeatures, PositioningFeatures;
    /// <summary>True when the default features substitute anything (ligatures, alternates) — layout must shape whole runs.</summary>
    public bool Substitutes => _subLig.Length > 0;
    /// <summary>True when the default features change anything at all (substitutions, GPOS kern or a legacy kern table).</summary>
    public bool Active => _subLig.Length > 0 || _posKern.Length > 0 || _kern > 0;

    private static readonly ConditionalWeakTable<FontFace, OpenTypeLayout?> _cache = new();

    /// <summary>The layout tables of a face backed by a font file (null for atlas faces and unreadable files).</summary>
    public static OpenTypeLayout? For(FontFace face)
    {
        var src = face is VariationFace v ? v.Base : face;
        lock (_cache)
        {
            if (_cache.TryGetValue(src, out var ot))
                return ot;
            try
            {
                ot = src.TtfData is { } data ? new OpenTypeLayout(src, data, src.FaceIndex) : null;
            }
            catch (Exception e) { Console.Error.WriteLine($"[fonts] OpenType layout of {src}: {e.Message}"); ot = null; }
            _cache.AddOrUpdate(src, ot);
            return ot;
        }
    }

    private static readonly string[] SubDefault = { "ccmp", "locl", "rlig", "rclt", "calt", "clig", "liga" };
    private static readonly string[] SubLigOnly = { "calt", "clig", "liga", "dlig", "hlig" };

    private OpenTypeLayout(FontFace face, byte[] d, int faceIndex)
    {
        _face = face;
        _d = d;
        int font = 0;
        if (d.Length >= 12 && d[0] == 't' && d[1] == 't' && d[2] == 'c' && d[3] == 'f')
            font = (int)U32(12 + 4 * faceIndex);
        int n = U16(font + 4);
        int head = 0, hhea = 0, maxp = 0;
        for (int i = 0; i < n; i++)
        {
            int r = font + 12 + 16 * i;
            uint tag = U32(r);
            int off = (int)U32(r + 8);
            switch (tag)
            {
                case 0x47535542:
                    _gsub = off;
                    break;   // GSUB
                case 0x47504F53:
                    _gpos = off;
                    break;   // GPOS
                case 0x47444546:
                    _gdef = off;
                    break;   // GDEF
                case 0x6B65726E:
                    _kern = off;
                    break;   // kern
                case 0x686D7478:
                    _hmtx = off;
                    break;   // hmtx
                case 0x68656164:
                    head = off;
                    break;
                case 0x68686561:
                    hhea = off;
                    break;
                case 0x6D617870:
                    maxp = off;
                    break;
            }
        }
        _cmapFace = font;
        UnitsPerEm = head > 0 ? U16(head + 18) : 1000;
        _numHMetrics = hhea > 0 ? U16(hhea + 34) : 0;
        _numGlyphs = maxp > 0 ? U16(maxp + 4) : 0;
        if (_gdef > 0)
        {
            _gdefClassDef = Off16(_gdef, _gdef + 4);
            _gdefMarkAttach = Off16(_gdef, _gdef + 10);
            _gdefMarkSets = U16(_gdef + 2) >= 2 && U16(_gdef) == 1 ? Off16(_gdef, _gdef + 12) : 0;
        }
        SubstitutionFeatures = _gsub > 0 ? FeatureTags(_gsub) : Array.Empty<string>();
        PositioningFeatures = _gpos > 0 ? FeatureTags(_gpos) : Array.Empty<string>();
        _subLig = _gsub > 0 ? Lookups(_gsub, SubDefault, null) : Array.Empty<int>();
        _subNoLig = _gsub > 0 ? Lookups(_gsub, SubDefault, SubLigOnly) : Array.Empty<int>();
        _subFigures = _gsub > 0 ? Lookups(_gsub, new[] { "tnum" }, null) : Array.Empty<int>();
        _posKern = _gpos > 0 ? Lookups(_gpos, new[] { "kern" }, null) : Array.Empty<int>();
        _gposHasKern = _posKern.Length > 0;
        if (_gposHasKern)
            _kern = 0;   // HarfBuzz: the legacy table only when GPOS has no kern feature
        else if (_kern > 0 && !KernTableUsable())
            _kern = 0;
    }

    public override string ToString()
        => $"{_face.Family}: GSUB [{string.Join(' ', SubstitutionFeatures)}] GPOS [{string.Join(' ', PositioningFeatures)}]{(_kern > 0 ? " kern-table" : "")}";

    // ── reading ────────────────────────────────────────────────────────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)] private int U16(int o) => (_d[o] << 8) | _d[o + 1];
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private short S16(int o) => (short)((_d[o] << 8) | _d[o + 1]);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private uint U32(int o) => (uint)((_d[o] << 24) | (_d[o + 1] << 16) | (_d[o + 2] << 8) | _d[o + 3]);
    private int Off16(int table, int at)
    {
        int v = U16(at);
        return v == 0 ? 0 : table + v;
    }

    private string Tag(int o) => new(new[] { (char)_d[o], (char)_d[o + 1], (char)_d[o + 2], (char)_d[o + 3] });

    /// <summary>Glyph id of a codepoint (cmap through stb).</summary>
    public int GlyphOf(int cp) => _face.TtfInfo is { } info ? StbTrueTypeSharp.StbTrueType.stbtt_FindGlyphIndex(info, cp) : 0;

    /// <summary>Advance of a glyph in font units (hmtx).</summary>
    public int Advance(int gid)
    {
        if (_hmtx == 0 || _numHMetrics == 0)
            return 0;
        int i = gid < _numHMetrics ? gid : _numHMetrics - 1;
        return U16(_hmtx + 4 * i);
    }

    /// <summary>The coverage index of a glyph (−1 = not covered).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private int Coverage(int cov, int g)
    {
        int fmt = U16(cov);
        if (fmt == 1)
        {
            int lo = 0, hi = U16(cov + 2) - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                int v = U16(cov + 4 + 2 * mid);
                if (v == g)
                    return mid;
                if (v < g)
                    lo = mid + 1;
                else
                    hi = mid - 1;
            }
        }
        else if (fmt == 2)
        {
            int lo = 0, hi = U16(cov + 2) - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                int r = cov + 4 + 6 * mid;
                int s = U16(r), e = U16(r + 2);
                if (g < s)
                    hi = mid - 1;
                else if (g > e)
                    lo = mid + 1;
                else
                    return U16(r + 4) + g - s;
            }
        }
        return -1;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private int ClassOf(int cd, int g)
    {
        if (cd == 0)
            return 0;
        int fmt = U16(cd);
        if (fmt == 1)
        {
            int start = U16(cd + 2), count = U16(cd + 4);
            return g >= start && g < start + count ? U16(cd + 6 + 2 * (g - start)) : 0;
        }
        if (fmt == 2)
        {
            int lo = 0, hi = U16(cd + 2) - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                int r = cd + 4 + 6 * mid;
                int s = U16(r), e = U16(r + 2);
                if (g < s)
                    hi = mid - 1;
                else if (g > e)
                    lo = mid + 1;
                else
                    return U16(r + 4);
            }
        }
        return 0;
    }

    /// <summary>GDEF glyph class: 1 base, 2 ligature, 3 mark, 4 component (0 = unclassified).</summary>
    public int GlyphClass(int g) => ClassOf(_gdefClassDef, g);

    // ── features → lookups ─────────────────────────────────────────────────────

    private string[] FeatureTags(int table)
    {
        int fl = Off16(table, table + 6);
        if (fl == 0)
            return Array.Empty<string>();
        var set = new SortedSet<string>(StringComparer.Ordinal);
        int n = U16(fl);
        for (int i = 0; i < n; i++)
            set.Add(Tag(fl + 2 + 6 * i));
        return set.ToArray();
    }

    /// <summary>The LangSys HarfBuzz picks for Latin text in an English document (<c>lang="en"</c>): script <c>latn</c>, then
    /// <c>DFLT</c> / <c>dflt</c>; language <c>ENG </c> when the script has it, else the default LangSys.</summary>
    private int LangSys(int table)
    {
        int sl = Off16(table, table + 4);
        if (sl == 0)
            return 0;
        int n = U16(sl);
        int script = 0;
        foreach (var want in new[] { "latn", "DFLT", "dflt" })
        {
            for (int i = 0; i < n && script == 0; i++)
            if (Tag(sl + 2 + 6 * i) == want)
                script = sl + U16(sl + 2 + 6 * i + 4);
            if (script != 0)
                break;
        }
        if (script == 0 && n > 0)
            script = sl + U16(sl + 2 + 4);
        if (script == 0)
            return 0;
        int ln = U16(script + 2);
        for (int i = 0; i < ln; i++)
            if (Tag(script + 4 + 6 * i) == "ENG ")
                return script + U16(script + 4 + 6 * i + 4);
        return Off16(script, script);
    }

    private int[] Lookups(int table, string[] features, string[]? exclude)
    {
        int ls = LangSys(table);
        if (ls == 0)
            return Array.Empty<int>();
        int fl = Off16(table, table + 6);
        if (fl == 0)
            return Array.Empty<int>();
        var inc = new SortedSet<int>();
        var exc = new SortedSet<int>();
        void Feature(int fi)
        {
            if (fi == 0xFFFF || fi >= U16(fl))
                return;
            int rec = fl + 2 + 6 * fi;
            string tag = Tag(rec);
            int ft = fl + U16(rec + 4);
            bool want = Array.IndexOf(features, tag) >= 0, drop = exclude != null && Array.IndexOf(exclude, tag) >= 0;
            if (!want && !drop)
                return;
            int cnt = U16(ft + 2);
            for (int k = 0; k < cnt; k++)
            {
                int li = U16(ft + 4 + 2 * k);
                if (want && !drop)
                    inc.Add(li);
                else if (drop)
                    exc.Add(li);
            }
        }
        Feature(U16(ls + 2));   // required feature
        int fc = U16(ls + 4);
        for (int i = 0; i < fc; i++)
            Feature(U16(ls + 6 + 2 * i));
        // a lookup shared with a feature that stays on (ccmp …) stays on
        return inc.ToArray();
    }

    // ── lookups ────────────────────────────────────────────────────────────────

    private int LookupList(int table) => Off16(table, table + 8);

    private struct Lookup
    {
        public int Type, Flag, Count, Subs, MarkSet;
    }

    private Lookup GetLookup(int table, int index)
    {
        int ll = LookupList(table);
        int lk = ll + U16(ll + 2 + 2 * index);
        var l = new Lookup { Type = U16(lk), Flag = U16(lk + 2), Count = U16(lk + 4), Subs = lk + 6 };
        l.MarkSet = (l.Flag & 0x10) != 0 ? U16(lk + 6 + 2 * l.Count) : -1;
        return l;
    }

    /// <summary>Glyphs a lookup with this flag skips (GDEF classes, mark attachment type, mark filtering set).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private bool Skip(int g, int flag, int markSet)
    {
        if (flag == 0 || _gdefClassDef == 0)
            return false;
        int c = ClassOf(_gdefClassDef, g);
        if (c == 1 && (flag & 2) != 0)
            return true;
        if (c == 2 && (flag & 4) != 0)
            return true;
        if (c == 3)
        {
            if ((flag & 8) != 0)
                return true;
            if ((flag & 0x10) != 0 && markSet >= 0 && _gdefMarkSets != 0)
            {
                int cnt = U16(_gdefMarkSets + 2);
                if (markSet < cnt)
                {
                    int cov = _gdefMarkSets + (int)U32(_gdefMarkSets + 4 + 4 * markSet);
                    return Coverage(cov, g) < 0;
                }
            }
            int mat = flag >> 8;
            if (mat != 0 && _gdefMarkAttach != 0 && ClassOf(_gdefMarkAttach, g) != mat)
                return true;
        }
        return false;
    }

    // ── shaping ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Apply the face's default substitutions and positioning to <paramref name="b"/> (glyph ids from <see cref="GlyphOf"/>):
    /// glyphs are substituted in place (clusters keep the first character's index; a ligature's components merge into it)
    /// and <see cref="ShapeBuffer.Advance"/> / <see cref="ShapeBuffer.OffsetX"/> / <see cref="ShapeBuffer.OffsetY"/> are set
    /// in font units (hmtx advances plus kerning). <paramref name="ligatures"/> false = Blink's letter-spacing rule;
    /// <paramref name="tabularFigures"/> = digits of one width, where the face has them.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    public void Shape(ShapeBuffer b, bool ligatures = true, bool kerning = true, bool tabularFigures = false)
    {
        var subs = ligatures ? _subLig : _subNoLig;
        if (tabularFigures && _subFigures.Length > 0)
            subs = [.. subs.Union(_subFigures).Order()];   // the lookups run in the order of the font's list
        for (int i = 0; i < subs.Length; i++)
            ApplySubstLookup(b, subs[i]);
        for (int i = 0; i < b.Count; i++)
        {
            b.Advance[i] = Advance(b.Glyph[i]);
            b.OffsetX[i] = 0;
            b.OffsetY[i] = 0;
        }
        if (!kerning)
            return;
        if (_posKern.Length > 0)
        for (int i = 0; i < _posKern.Length; i++)
            ApplyPosLookup(b, _posKern[i]);
        else if (_kern > 0)
            ApplyKernTable(b);
    }

    // ── GSUB ───────────────────────────────────────────────────────────────────

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private void ApplySubstLookup(ShapeBuffer b, int index)
    {
        var l = GetLookup(_gsub, index);
        int ll = LookupList(_gsub);
        int lkStart = ll + U16(ll + 2 + 2 * index);
        int type = l.Type;
        if (type == 7 && l.Count > 0)
        {
            int st = lkStart + U16(l.Subs);
            type = U16(st + 2);
        }
        if (type == 8)
        {
            for (int i = b.Count - 1; i >= 0; i--)
            {
                if (Skip(b.Glyph[i], l.Flag, l.MarkSet))
                    continue;
                for (int s = 0; s < l.Count; s++)
                if (SubstAt(b, i, l, lkStart, s, out _))
                    break;
            }
            return;
        }
        int pos = 0;
        while (pos < b.Count)
        {
            int next = pos + 1;
            if (!Skip(b.Glyph[pos], l.Flag, l.MarkSet))
                for (int s = 0; s < l.Count; s++)
                    if (SubstAt(b, pos, l, lkStart, s, out int adv))
                    {
                        next = pos + adv;
                        break;
                    }   // 0: a glyph was deleted
            pos = next;
        }
    }

    /// <summary>Apply subtable <paramref name="s"/> of a GSUB lookup at <paramref name="pos"/>; <paramref name="advance"/> = glyphs
    /// consumed (the position after the substituted sequence).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private bool SubstAt(ShapeBuffer b, int pos, in Lookup l, int lkStart, int s, out int advance)
    {
        advance = 1;
        int st = lkStart + U16(l.Subs + 2 * s);
        int type = l.Type;
        if (type == 7)
        {
            type = U16(st + 2);
            st += (int)U32(st + 4);
        }
        int g = b.Glyph[pos];
        switch (type)
        {
            case 1:
                {
                    int fmt = U16(st), ci = Coverage(st + U16(st + 2), g);
                    if (ci < 0)
                        return false;
                    b.Glyph[pos] = fmt == 1 ? (g + S16(st + 4)) & 0xFFFF : (ci < U16(st + 4) ? U16(st + 6 + 2 * ci) : g);
                    return true;
                }
            case 2:
                {
                    int ci = Coverage(st + U16(st + 2), g);
                    if (ci < 0 || ci >= U16(st + 4))
                        return false;
                    int seq = st + U16(st + 6 + 2 * ci);
                    int n = U16(seq);
                    if (n == 0)
                    {
                        b.RemoveAt(pos);
                        advance = 0;
                        return true;
                    }
                    int cl = b.Cluster[pos], cp = b.Cp[pos];
                    b.Glyph[pos] = U16(seq + 2);
                    for (int k = 1; k < n; k++)
                        b.Insert(pos + k, U16(seq + 2 + 2 * k), cp, cl);
                    advance = n;
                    return true;
                }
            case 3:
                return false;   // alternates: only on request (aalt / salt …), never by default
            case 4:
                {
                    int ci = Coverage(st + U16(st + 2), g);
                    if (ci < 0 || ci >= U16(st + 4))
                        return false;
                    int set = st + U16(st + 6 + 2 * ci);
                    int ln = U16(set);
                    Span<int> at = stackalloc int[16];
                    for (int k = 0; k < ln; k++)
                    {
                        int lig = set + U16(set + 2 + 2 * k);
                        int comp = U16(lig + 2);
                        if (comp > 16)
                            continue;
                        at[0] = pos;
                        int p = pos;
                        bool ok = true;
                        for (int c = 1; c < comp && ok; c++)
                        {
                            p = NextUnskipped(b, p, l.Flag, l.MarkSet);
                            if (p < 0 || b.Glyph[p] != U16(lig + 4 + 2 * (c - 1)))
                                ok = false;
                            else
                                at[c] = p;
                        }
                        if (!ok)
                            continue;
                        b.Glyph[pos] = U16(lig);
                        b.LigComponents[pos] = (byte)Math.Min(255, comp);
                        // remove the components (back to front); skipped marks between them stay, after the ligature
                        for (int c = comp - 1; c >= 1; c--)
                            b.RemoveAt(at[c]);
                        advance = 1;
                        return true;
                    }
                    return false;
                }
            case 5:
                return ContextAt(b, pos, l, st, chaining: false, sub: true, out advance);
            case 6:
                return ContextAt(b, pos, l, st, chaining: true, sub: true, out advance);
            case 8:
                {
                    // reverse chaining single: coverage, backtrack coverages, lookahead coverages, substitutes
                    int ci = Coverage(st + U16(st + 2), g);
                    if (ci < 0)
                        return false;
                    int bc = U16(st + 4), o = st + 6;
                    int p = pos;
                    for (int k = 0; k < bc; k++)
                    {
                        p = PrevUnskipped(b, p, l.Flag, l.MarkSet);
                        if (p < 0 || Coverage(st + U16(o + 2 * k), b.Glyph[p]) < 0)
                            return false;
                    }
                    o += 2 * bc;
                    int lc = U16(o);
                    o += 2;
                    p = pos;
                    for (int k = 0; k < lc; k++)
                    {
                        p = NextUnskipped(b, p, l.Flag, l.MarkSet);
                        if (p < 0 || Coverage(st + U16(o + 2 * k), b.Glyph[p]) < 0)
                            return false;
                    }
                    o += 2 * lc;
                    int gc = U16(o);
                    if (ci < gc)
                        b.Glyph[pos] = U16(o + 2 + 2 * ci);
                    return true;
                }
        }
        return false;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private int NextUnskipped(ShapeBuffer b, int p, int flag, int markSet)
    {
        for (p++; p < b.Count; p++)
        if (!Skip(b.Glyph[p], flag, markSet))
            return p;
        return -1;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private int PrevUnskipped(ShapeBuffer b, int p, int flag, int markSet)
    {
        for (p--; p >= 0; p--)
        if (!Skip(b.Glyph[p], flag, markSet))
            return p;
        return -1;
    }

    // ── (chaining) context, GSUB 5/6 and GPOS 7/8 ──────────────────────────────

    /// <summary>Match a (chaining) context subtable at <paramref name="pos"/>; on a match apply its nested lookups.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private bool ContextAt(ShapeBuffer b, int pos, in Lookup l, int st, bool chaining, bool sub, out int advance)
    {
        advance = 1;
        int fmt = U16(st);
        int g = b.Glyph[pos];
        Span<int> m = stackalloc int[64];
        if (fmt == 1)
        {
            int ci = Coverage(st + U16(st + 2), g);
            if (ci < 0 || ci >= U16(st + 4))
                return false;
            int rs = Off16(st, st + 6 + 2 * ci);
            if (rs == 0)
                return false;
            int rn = U16(rs);
            for (int r = 0; r < rn; r++)
            {
                int rule = rs + U16(rs + 2 + 2 * r);
                if (MatchRule(b, pos, l, rule, chaining, 0, 0, 0, 0, m, out int inCount, out int recs, out int recCount))
                {
                    advance = Apply(b, l, m, inCount, recs, recCount, sub);
                    return true;
                }
            }
            return false;
        }
        if (fmt == 2)
        {
            int ci = Coverage(st + U16(st + 2), g);
            if (ci < 0)
                return false;
            int btCd = 0, inCd, laCd = 0, setCount, sets;
            if (chaining)
            {
                btCd = Off16(st, st + 4);
                inCd = Off16(st, st + 6);
                laCd = Off16(st, st + 8);
                setCount = U16(st + 10);
                sets = st + 12;
            }
            else
            {
                inCd = Off16(st, st + 4);
                setCount = U16(st + 6);
                sets = st + 8;
            }
            int cls = ClassOf(inCd, g);
            if (cls >= setCount)
                return false;
            int rs = Off16(st, sets + 2 * cls);
            if (rs == 0)
                return false;
            int rn = U16(rs);
            for (int r = 0; r < rn; r++)
            {
                int rule = rs + U16(rs + 2 + 2 * r);
                if (MatchRule(b, pos, l, rule, chaining, 1, btCd, inCd, laCd, m, out int inCount, out int recs, out int recCount))
                {
                    advance = Apply(b, l, m, inCount, recs, recCount, sub);
                    return true;
                }
            }
            return false;
        }
        if (fmt == 3)
        {
            int o = st + 2;
            int btN = 0, bt = 0;
            if (chaining)
            {
                btN = U16(o);
                bt = o + 2;
                o += 2 + 2 * btN;
            }
            int inN, inp;
            int recCount;
            if (chaining)
            {
                inN = U16(o);
                inp = o + 2;
                o += 2 + 2 * inN;
            }
            else
            {
                inN = U16(o);
                recCount = U16(o + 2);
                inp = o + 4;
                o += 4 + 2 * inN;
            }
            int laN = 0, la = 0;
            if (chaining)
            {
                laN = U16(o);
                la = o + 2;
                o += 2 + 2 * laN;
                recCount = U16(o);
                o += 2;
            }
            else
                recCount = U16(st + 4);
            if (inN == 0 || inN > m.Length)
                return false;
            m[0] = pos;
            if (Coverage(st + U16(inp), g) < 0)
                return false;
            int p = pos;
            for (int k = 1; k < inN; k++)
            {
                p = NextUnskipped(b, p, l.Flag, l.MarkSet);
                if (p < 0 || Coverage(st + U16(inp + 2 * k), b.Glyph[p]) < 0)
                    return false;
                m[k] = p;
            }
            int last = p;
            p = pos;
            for (int k = 0; k < btN; k++)
            {
                p = PrevUnskipped(b, p, l.Flag, l.MarkSet);
                if (p < 0 || Coverage(st + U16(bt + 2 * k), b.Glyph[p]) < 0)
                    return false;
            }
            p = last;
            for (int k = 0; k < laN; k++)
            {
                p = NextUnskipped(b, p, l.Flag, l.MarkSet);
                if (p < 0 || Coverage(st + U16(la + 2 * k), b.Glyph[p]) < 0)
                    return false;
            }
            advance = Apply(b, l, m, inN, o, recCount, sub);
            return true;
        }
        return false;
    }

    /// <summary>Match one rule of a format 1 (glyphs) or 2 (classes) context table. <paramref name="kind"/> 0 = glyph ids, 1 = classes.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private bool MatchRule(ShapeBuffer b, int pos, in Lookup l, int rule, bool chaining, int kind, int btCd, int inCd, int laCd,
                           Span<int> m, out int inCount, out int recs, out int recCount)
    {
        inCount = 0;
        recs = 0;
        recCount = 0;
        int o = rule;
        int btN = 0, bt = 0;
        if (chaining)
        {
            btN = U16(o);
            bt = o + 2;
            o += 2 + 2 * btN;
        }
        int inN = U16(o);
        int inp;
        if (chaining)
        {
            inp = o + 2;
            o += 2 + 2 * Math.Max(0, inN - 1);
        }
        else
        {
            recCount = U16(o + 2);
            inp = o + 4;
            o += 4 + 2 * Math.Max(0, inN - 1);
        }
        int laN = 0, la = 0;
        if (chaining)
        {
            laN = U16(o);
            la = o + 2;
            o += 2 + 2 * laN;
            recCount = U16(o);
            o += 2;
        }
        if (inN == 0 || inN > m.Length)
            return false;
        m[0] = pos;
        int p = pos;
        for (int k = 1; k < inN; k++)
        {
            p = NextUnskipped(b, p, l.Flag, l.MarkSet);
            if (p < 0)
                return false;
            int want = U16(inp + 2 * (k - 1));
            int have = kind == 0 ? b.Glyph[p] : ClassOf(inCd, b.Glyph[p]);
            if (have != want)
                return false;
            m[k] = p;
        }
        int last = p;
        p = pos;
        for (int k = 0; k < btN; k++)
        {
            p = PrevUnskipped(b, p, l.Flag, l.MarkSet);
            if (p < 0)
                return false;
            int want = U16(bt + 2 * k);
            if ((kind == 0 ? b.Glyph[p] : ClassOf(btCd, b.Glyph[p])) != want)
                return false;
        }
        p = last;
        for (int k = 0; k < laN; k++)
        {
            p = NextUnskipped(b, p, l.Flag, l.MarkSet);
            if (p < 0)
                return false;
            int want = U16(la + 2 * k);
            if ((kind == 0 ? b.Glyph[p] : ClassOf(laCd, b.Glyph[p])) != want)
                return false;
        }
        inCount = inN;
        recs = o;
        return true;
    }

    /// <summary>Apply a matched rule's nested lookups (sequence index → lookup) at the matched positions; returns the glyphs
    /// the match covers afterwards (where the outer lookup continues).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private int Apply(ShapeBuffer b, in Lookup outer, Span<int> m, int inCount, int recs, int recCount, bool sub)
    {
        int start = m[0], end = m[inCount - 1] + 1;
        for (int r = 0; r < recCount; r++)
        {
            int seq = U16(recs + 4 * r), li = U16(recs + 4 * r + 2);
            if (seq >= inCount)
                continue;
            int at = m[seq];
            int before = b.Count;
            if (sub)
                ApplySubstOnce(b, li, at);
            else
                ApplyPosOnce(b, li, at);
            int delta = b.Count - before;
            if (delta != 0)
            {
                end += delta;
                for (int k = seq + 1; k < inCount; k++)
                    m[k] += delta;
            }
        }
        return Math.Max(1, end - start);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private void ApplySubstOnce(ShapeBuffer b, int index, int pos)
    {
        if (pos < 0 || pos >= b.Count)
            return;
        var l = GetLookup(_gsub, index);
        int ll = LookupList(_gsub);
        int lkStart = ll + U16(ll + 2 + 2 * index);
        if (Skip(b.Glyph[pos], l.Flag, l.MarkSet))
            return;
        for (int s = 0; s < l.Count; s++)
        if (SubstAt(b, pos, l, lkStart, s, out _))
            return;
    }

    // ── GPOS ───────────────────────────────────────────────────────────────────

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private void ApplyPosLookup(ShapeBuffer b, int index)
    {
        var l = GetLookup(_gpos, index);
        int ll = LookupList(_gpos);
        int lkStart = ll + U16(ll + 2 + 2 * index);
        int pos = 0;
        while (pos < b.Count)
        {
            int next = pos + 1;
            if (!Skip(b.Glyph[pos], l.Flag, l.MarkSet))
                for (int s = 0; s < l.Count; s++)
                    if (PosAt(b, pos, l, lkStart, s, out int adv))
                    {
                        next = pos + Math.Max(1, adv);
                        break;
                    }
            pos = next;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private void ApplyPosOnce(ShapeBuffer b, int index, int pos)
    {
        if (pos < 0 || pos >= b.Count)
            return;
        var l = GetLookup(_gpos, index);
        int ll = LookupList(_gpos);
        int lkStart = ll + U16(ll + 2 + 2 * index);
        if (Skip(b.Glyph[pos], l.Flag, l.MarkSet))
            return;
        for (int s = 0; s < l.Count; s++)
        if (PosAt(b, pos, l, lkStart, s, out _))
            return;
    }

    private static int ValueSize(int fmt) => 2 * System.Numerics.BitOperations.PopCount((uint)(fmt & 0xFF));

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private void ApplyValue(ShapeBuffer b, int i, int rec, int fmt)
    {
        int o = rec;
        if ((fmt & 1) != 0)
        {
            b.OffsetX[i] += S16(o);
            o += 2;
        }
        if ((fmt & 2) != 0)
        {
            b.OffsetY[i] += S16(o);
            o += 2;
        }
        if ((fmt & 4) != 0)
        {
            b.Advance[i] += S16(o);
            o += 2;
        }
        // yAdvance and device tables: no effect on horizontal text at these sizes
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private bool PosAt(ShapeBuffer b, int pos, in Lookup l, int lkStart, int s, out int advance)
    {
        advance = 1;
        int st = lkStart + U16(l.Subs + 2 * s);
        int type = l.Type;
        if (type == 9)
        {
            type = U16(st + 2);
            st += (int)U32(st + 4);
        }
        int g = b.Glyph[pos];
        switch (type)
        {
            case 1:
                {
                    int fmt = U16(st), ci = Coverage(st + U16(st + 2), g);
                    if (ci < 0)
                        return false;
                    int vf = U16(st + 4);
                    if (fmt == 1)
                        ApplyValue(b, pos, st + 6, vf);
                    else if (ci < U16(st + 6))
                        ApplyValue(b, pos, st + 8 + ci * ValueSize(vf), vf);
                    return true;
                }
            case 2:
                {
                    int fmt = U16(st), ci = Coverage(st + U16(st + 2), g);
                    if (ci < 0)
                        return false;
                    int p2 = NextUnskipped(b, pos, l.Flag, l.MarkSet);
                    if (p2 < 0)
                        return false;
                    int g2 = b.Glyph[p2];
                    int vf1 = U16(st + 4), vf2 = U16(st + 6);
                    int s1 = ValueSize(vf1), s2 = ValueSize(vf2);
                    if (fmt == 1)
                    {
                        if (ci >= U16(st + 8))
                            return false;
                        int set = st + U16(st + 10 + 2 * ci);
                        int n = U16(set), recSize = 2 + s1 + s2;
                        int lo = 0, hi = n - 1;
                        while (lo <= hi)
                        {
                            int mid = (lo + hi) >> 1;
                            int r = set + 2 + mid * recSize;
                            int sg = U16(r);
                            if (sg == g2)
                            {
                                ApplyValue(b, pos, r + 2, vf1);
                                ApplyValue(b, p2, r + 2 + s1, vf2);
                                advance = vf2 != 0 ? p2 - pos + 1 : p2 - pos;
                                return true;
                            }
                            if (sg < g2)
                                lo = mid + 1;
                            else
                                hi = mid - 1;
                        }
                        return false;
                    }
                    if (fmt == 2)
                    {
                        int cd1 = st + U16(st + 8), cd2 = st + U16(st + 10);
                        int c1n = U16(st + 12), c2n = U16(st + 14);
                        int c1 = ClassOf(cd1, g), c2 = ClassOf(cd2, g2);
                        if (c1 >= c1n || c2 >= c2n)
                            return false;
                        int r = st + 16 + (c1 * c2n + c2) * (s1 + s2);
                        ApplyValue(b, pos, r, vf1);
                        ApplyValue(b, p2, r + s1, vf2);
                        advance = vf2 != 0 ? p2 - pos + 1 : p2 - pos;
                        return true;
                    }
                    return false;
                }
            case 7:
                return ContextAt(b, pos, l, st, chaining: false, sub: false, out advance);
            case 8:
                return ContextAt(b, pos, l, st, chaining: true, sub: false, out advance);
        }
        return false;   // cursive / mark attachment: not used by horizontal Latin text without combining marks
    }

    // ── legacy kern table ──────────────────────────────────────────────────────

    private bool KernTableUsable()
    {
        int ver = U16(_kern);
        if (ver == 0)
            return U16(_kern + 2) > 0;
        return U32(_kern) == 0x00010000 && U32(_kern + 4) > 0;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private void ApplyKernTable(ShapeBuffer b)
    {
        for (int i = 0; i + 1 < b.Count; i++)
        {
            int k = KernPair(b.Glyph[i], b.Glyph[i + 1]);
            if (k != 0)
                b.Advance[i] += k;
        }
    }

    /// <summary>Kerning of a glyph pair from the legacy kern table (format 0 subtables, horizontal, not cross-stream).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    public int KernPair(int a, int c)
    {
        if (_kern == 0)
            return 0;
        uint key = ((uint)a << 16) | (uint)c;
        int total = 0;
        if (U16(_kern) == 0)
        {
            int n = U16(_kern + 2), o = _kern + 4;
            for (int t = 0; t < n; t++)
            {
                int len = U16(o + 2), cov = U16(o + 4);
                if ((cov >> 8) == 0 && (cov & 1) == 1 && (cov & 4) == 0)
                    total += Pairs(o + 6, key, (cov & 8) != 0, total);
                o += len;
            }
        }
        else
        {
            int n = (int)U32(_kern + 4), o = _kern + 8;
            for (int t = 0; t < n; t++)
            {
                int len = (int)U32(o), cov = U16(o + 4);
                if ((cov & 0xFF) == 0 && (cov & 0xE000) == 0)
                    total += Pairs(o + 8, key, false, total);
                o += len;
            }
        }
        return total;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private int Pairs(int o, uint key, bool overrideAcc, int acc)
    {
        int n = U16(o);
        int lo = 0, hi = n - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            int r = o + 8 + 6 * mid;
            uint k = U32(r);
            if (k == key)
            {
                int v = S16(r + 4);
                return overrideAcc ? v - acc : v;
            }
            if (k < key)
                lo = mid + 1;
            else
                hi = mid - 1;
        }
        return 0;
    }

    /// <summary>Kerning between two glyphs in font units through the face's own rule (GPOS kern lookups, else the kern table):
    /// for callers that position glyph by glyph.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    public int PairKerning(int a, int c)
    {
        if (_posKern.Length == 0)
            return KernPair(a, c);
        var b = _pair ??= new ShapeBuffer();
        lock (b)
        {
            b.Clear();
            b.Add(a, 0, 0);
            b.Add(c, 0, 1);
            b.Advance[0] = 0;
            b.Advance[1] = 0;
            b.OffsetX[0] = b.OffsetX[1] = 0;
            for (int i = 0; i < _posKern.Length; i++)
                ApplyPosLookup(b, _posKern[i]);
            return b.Advance[0];
        }
    }
    private ShapeBuffer? _pair;
}

/// <summary>[malleus-fonts] A glyph run being shaped (see <see cref="OpenTypeLayout.Shape"/>): glyph ids, the codepoint and
/// character index (cluster) each glyph came from, advances and offsets in font units. Reused: no allocation once grown.</summary>
public sealed class ShapeBuffer
{
    public int Count;
    public int[] Glyph = new int[64], Cluster = new int[64], Cp = new int[64], Advance = new int[64], OffsetX = new int[64], OffsetY = new int[64];
    /// <summary>Characters a ligature glyph stands for (1 for plain glyphs).</summary>
    public byte[] LigComponents = new byte[64];

    public void Clear() => Count = 0;

    public void Add(int glyph, int cp, int cluster)
    {
        Ensure(Count + 1);
        Glyph[Count] = glyph;
        Cp[Count] = cp;
        Cluster[Count] = cluster;
        Advance[Count] = 0;
        OffsetX[Count] = 0;
        OffsetY[Count] = 0;
        LigComponents[Count] = 1;
        Count++;
    }

    internal void Insert(int at, int glyph, int cp, int cluster)
    {
        Ensure(Count + 1);
        int n = Count - at;
        Array.Copy(Glyph, at, Glyph, at + 1, n);
        Array.Copy(Cp, at, Cp, at + 1, n);
        Array.Copy(Cluster, at, Cluster, at + 1, n);
        Array.Copy(Advance, at, Advance, at + 1, n);
        Array.Copy(OffsetX, at, OffsetX, at + 1, n);
        Array.Copy(OffsetY, at, OffsetY, at + 1, n);
        Array.Copy(LigComponents, at, LigComponents, at + 1, n);
        Glyph[at] = glyph;
        Cp[at] = cp;
        Cluster[at] = cluster;
        Advance[at] = 0;
        OffsetX[at] = 0;
        OffsetY[at] = 0;
        LigComponents[at] = 1;
        Count++;
    }

    internal void RemoveAt(int at)
    {
        int n = Count - at - 1;
        Array.Copy(Glyph, at + 1, Glyph, at, n);
        Array.Copy(Cp, at + 1, Cp, at, n);
        Array.Copy(Cluster, at + 1, Cluster, at, n);
        Array.Copy(Advance, at + 1, Advance, at, n);
        Array.Copy(OffsetX, at + 1, OffsetX, at, n);
        Array.Copy(OffsetY, at + 1, OffsetY, at, n);
        Array.Copy(LigComponents, at + 1, LigComponents, at, n);
        Count--;
    }

    private void Ensure(int n)
    {
        if (n <= Glyph.Length)
            return;
        int c = Math.Max(n, Glyph.Length * 2);
        Array.Resize(ref Glyph, c);
        Array.Resize(ref Cluster, c);
        Array.Resize(ref Cp, c);
        Array.Resize(ref Advance, c);
        Array.Resize(ref OffsetX, c);
        Array.Resize(ref OffsetY, c);
        Array.Resize(ref LigComponents, c);
    }
}
