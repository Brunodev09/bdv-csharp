using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BdvEngine.CanvasRaster;

namespace BdvEngine;

/// <summary>
/// [fonts] A macOS system font that stb_truetype cannot read, drawn through CoreText the way Chrome draws it (Skia asks CoreText
/// for the glyph path). The case that needs it: <c>PingFang UI</c> (the CJK and full-width font CoreText falls back to from the
/// system UI fonts) ships only in Apple's <c>hvgl</c> outline format on macOS 27, with no <c>glyf</c> / <c>CFF</c> table. The
/// character map, metrics, advances, boxes and outlines come from the CTFont <see cref="CoreTextFallback"/> picked, made at
/// the em size so every number is in font units like a TrueType face's. Glyph ids are CoreText's (CGGlyph). Outlines are
/// cached per glyph. Kerning and OpenType shaping are not applied (a fallback run of single characters).
/// </summary>
internal sealed unsafe class CoreTextFace : FontFace
{
    private const string CG = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string CT = "/System/Library/Frameworks/CoreText.framework/CoreText";

    [StructLayout(LayoutKind.Sequential)]
    private struct CGPoint
    {
        public double X, Y;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct CGSize
    {
        public double W, H;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct CGRect
    {
        public double X, Y, W, H;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct CGPathElement
    {
        public int Type; public CGPoint* Points;
    }

    [DllImport(CT)] private static extern nint CTFontCreateCopyWithAttributes(nint font, double size, nint matrix, nint attributes);
    [DllImport(CT)] private static extern uint CTFontGetUnitsPerEm(nint font);
    [DllImport(CT)] private static extern double CTFontGetAscent(nint font);
    [DllImport(CT)] private static extern double CTFontGetDescent(nint font);
    [DllImport(CT)] private static extern double CTFontGetLeading(nint font);
    [DllImport(CT)] private static extern uint CTFontGetSymbolicTraits(nint font);
    [DllImport(CT)] private static extern byte CTFontGetGlyphsForCharacters(nint font, char* characters, ushort* glyphs, nint count);
    [DllImport(CT)] private static extern double CTFontGetAdvancesForGlyphs(nint font, int orientation, ushort* glyphs, CGSize* advances, nint count);
    [DllImport(CT)] private static extern CGRect CTFontGetBoundingRectsForGlyphs(nint font, int orientation, ushort* glyphs, CGRect* rects, nint count);
    [DllImport(CT)] private static extern nint CTFontCreatePathForGlyph(nint font, ushort glyph, nint matrix);
    [DllImport(CG)] private static extern void CGPathApply(nint path, nint info, delegate* unmanaged[Cdecl]<nint, CGPathElement*, void> function);
    [DllImport(CG)] private static extern void CGPathRelease(nint path);

    private const int OrientationHorizontal = 1;   // kCTFontOrientationHorizontal

    /// <summary>The CTFont at the em size: one point = one font unit. Kept for the face's life (the process).</summary>
    private readonly nint _font;
    public readonly float UnitsPerEm, AscentUnits, DescentUnits, LeadingUnits;

    private readonly object _sync = new();
    private readonly Dictionary<int, int> _cmap = new();
    private readonly Dictionary<int, float> _adv = new();
    private readonly Dictionary<int, (float x0, float y0, float x1, float y1, bool ok)> _box = new();
    private readonly Dictionary<int, Outline?> _outlines = new();

    /// <summary>One glyph's outline in font units, y up: verbs 0 move · 1 line · 2 quad · 3 cubic · 4 close.</summary>
    internal sealed class Outline
    {
        public readonly List<byte> Verbs = new();
        public readonly List<Vector2> Points = new();
    }

    private CoreTextFace(string name, string family, string sub, int weight, bool italic, string path, nint font, uint upem)
        : base(name, family, sub, weight, italic, path)
    {
        _font = font;
        UnitsPerEm = upem;
        AscentUnits = (float)CTFontGetAscent(font);
        DescentUnits = (float)CTFontGetDescent(font);
        LeadingUnits = (float)CTFontGetLeading(font);
        float k = BaseSize / UnitsPerEm;
        Ascent = AscentUnits * k;
        Descent = -DescentUnits * k;
        LineGap = LeadingUnits * k;
    }

    /// <summary>A face for CoreText's pick <paramref name="ctFont"/> (any size; it is copied at the em size), or null when
    /// CoreText cannot give its metrics.</summary>
    internal static CoreTextFace? Create(nint ctFont, string path, string postScriptName, string? family)
    {
        if (ctFont == 0)
            return null;
        uint upem = CTFontGetUnitsPerEm(ctFont);
        if (upem == 0)
            return null;
        nint em = CTFontCreateCopyWithAttributes(ctFont, upem, 0, 0);
        if (em == 0)
            return null;
        uint traits = CTFontGetSymbolicTraits(em);
        bool italic = (traits & 1) != 0, bold = (traits & 2) != 0;   // kCTFontItalicTrait, kCTFontBoldTrait
        string fam = family ?? postScriptName;
        return new CoreTextFace(postScriptName, fam, bold ? (italic ? "Bold Italic" : "Bold") : italic ? "Italic" : "Regular",
                                bold ? 700 : 400, italic, path, em, upem);
    }

    /// <summary>CoreText's glyph for a codepoint (0 = none).</summary>
    public int GlyphOf(int cp)
    {
        lock (_sync)
        {
            if (_cmap.TryGetValue(cp, out int g))
                return g;
            char* u = stackalloc char[2];
            ushort* gl = stackalloc ushort[2];
            int n = cp >= 0x10000 ? 2 : 1;
            if (n == 2)
            {
                u[0] = (char)(0xD800 + ((cp - 0x10000) >> 10));
                u[1] = (char)(0xDC00 + ((cp - 0x10000) & 0x3FF));
            }
            else
                u[0] = (char)cp;
            gl[0] = gl[1] = 0;
            g = CTFontGetGlyphsForCharacters(_font, u, gl, n) != 0 ? gl[0] : 0;
            _cmap[cp] = g;
            return g;
        }
    }

    public override bool HasGlyph(int cp) => GlyphOf(cp) != 0;

    /// <summary>Horizontal advance in font units.</summary>
    public float AdvanceUnits(int glyph)
    {
        lock (_sync)
        {
            if (_adv.TryGetValue(glyph, out var a))
                return a;
            ushort g = (ushort)glyph;
            CGSize s;
            CTFontGetAdvancesForGlyphs(_font, OrientationHorizontal, &g, &s, 1);
            a = (float)s.W;
            _adv[glyph] = a;
            return a;
        }
    }

    /// <summary>The glyph's bounding box in font units (y up); false for an empty glyph.</summary>
    public bool Box(int glyph, out float x0, out float y0, out float x1, out float y1)
    {
        lock (_sync)
        {
            if (!_box.TryGetValue(glyph, out var b))
            {
                ushort g = (ushort)glyph;
                CGRect r;
                CTFontGetBoundingRectsForGlyphs(_font, OrientationHorizontal, &g, &r, 1);
                bool ok = r.W > 0 && r.H > 0 && double.IsFinite(r.X) && double.IsFinite(r.Y);
                b = ((float)r.X, (float)r.Y, (float)(r.X + r.W), (float)(r.Y + r.H), ok);
                _box[glyph] = b;
            }
            x0 = b.x0;
            y0 = b.y0;
            x1 = b.x1;
            y1 = b.y1;
            return b.ok;
        }
    }

    /// <summary>The glyph's outline (font units, y up), cached; null for an empty glyph.</summary>
    public Outline? OutlineOf(int glyph)
    {
        lock (_sync)
        {
            if (_outlines.TryGetValue(glyph, out var o))
                return o;
            o = null;
            nint path = CTFontCreatePathForGlyph(_font, (ushort)glyph, 0);
            if (path != 0)
            {
                var built = new Outline();
                var h = GCHandle.Alloc(built);
                try
                {
                    CGPathApply(path, GCHandle.ToIntPtr(h), &OnElement);
                }
                finally { h.Free(); CGPathRelease(path); }
                if (built.Verbs.Count > 0)
                    o = built;
            }
            _outlines[glyph] = o;
            return o;
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnElement(nint info, CGPathElement* e)
    {
        if (GCHandle.FromIntPtr(info).Target is not Outline o)
            return;
        int n = e->Type switch
        {
            0 => 1,
            1 => 1,
            2 => 2,
            3 => 3,
            _ => 0
        };   // kCGPathElementMoveToPoint … AddCurveToPoint, CloseSubpath
        if (e->Type is < 0 or > 4)
            return;
        o.Verbs.Add((byte)e->Type);
        for (int i = 0; i < n; i++)
            o.Points.Add(new Vector2((float)e->Points[i].X, (float)e->Points[i].Y));
    }

    /// <summary>Append the outline to <paramref name="dst"/>: font units → px at <paramref name="size"/>, y down, Skia's fake
    /// italic skew, then <paramref name="m"/> — what <see cref="Canvas2D.GlyphPath"/> does for TrueType outlines.</summary>
    internal bool AppendPath(int glyph, double size, double originX, double originY, in Affine m, bool italic, PathData dst)
    {
        var o = OutlineOf(glyph);
        if (o == null)
            return false;
        float s = (float)(size / UnitsPerEm);
        float skew = italic ? -0.25f : 0;
        var mm = m;
        Vector2 P(Vector2 v)
        {
            float px = v.X * s, py = -v.Y * s;
            px += skew * py;
            return mm.MapF(new Vector2((float)(originX + px), (float)(originY + py)));
        }
        int k = 0;
        bool open = false;
        foreach (byte verb in o.Verbs)
        {
            switch (verb)
            {
                case 0:
                    if (open)
                        dst.Close();
                    dst.MoveTo(P(o.Points[k++]));
                    open = true;
                    break;
                case 1:
                    dst.LineTo(P(o.Points[k++]));
                    break;
                case 2:
                    dst.QuadTo(P(o.Points[k]), P(o.Points[k + 1]));
                    k += 2;
                    break;
                case 3:
                    dst.CubicTo(P(o.Points[k]), P(o.Points[k + 1]), P(o.Points[k + 2]));
                    k += 3;
                    break;
                case 4:
                    if (open)
                    {
                        dst.Close();
                        open = false;
                    }
                    break;
            }
        }
        if (open)
            dst.Close();
        return true;
    }
}
