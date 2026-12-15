using BdvEngine.CanvasRaster;

namespace BdvEngine;

// [dom] SVG text: glyphs positioned one by one in user space (x / y / dx / dy / rotate lists, textPath, textLength), painted
// with the canvas text machinery — fills like fillText (CoreText-like smoothing dilation, contrast LUT, ¼-px snapping),
// strokes like strokeText (glyph outlines stroked in user space).
public sealed partial class Canvas2D
{
    /// <summary>A glyph placed in user space: face + glyph id, the origin on the baseline, a rotation (degrees, about the
    /// origin) and a horizontal scale (lengthAdjust="spacingAndGlyphs").</summary>
    internal struct PlacedSvgGlyph
    {
        public FontFace Face;
        public int Glyph, Codepoint;
        public double X, Y, Rotate, ScaleX;
    }

    private static Affine GlyphMatrix(in PlacedSvgGlyph g)
    {
        var m = new Affine(1, 0, 0, 1, g.X, g.Y);
        if (g.Rotate != 0)
        {
            double r = g.Rotate * Math.PI / 180, co = Math.Cos(r), si = Math.Sin(r);
            m = m.Multiply(new Affine(co, si, -si, co, 0, 0));
        }
        double sx = g.ScaleX == 0 ? 1 : g.ScaleX;
        if (sx != 1)
            m = m.Multiply(new Affine(sx, 0, 0, 1, 0, 0));
        return m;
    }

    /// <summary>The outline of one placed glyph in user space (empty for blank / atlas glyphs).</summary>
    internal static bool SvgGlyphOutline(in PlacedSvgGlyph g, double size, bool synthItalic, PathData dst)
    {
        if (Info(g.Face) == null)
            return false;
        return GlyphPath(g.Face, g.Glyph, size, 0, 0, GlyphMatrix(g), synthItalic, dst) && !dst.IsEmpty;
    }

    /// <summary>Fill placed glyphs with the current fill style (fillText's rasterisation: each glyph its own mask).</summary>
    internal void FillSvgGlyphs(IReadOnlyList<PlacedSvgGlyph> glyphs, double size, bool synthBold, bool synthItalic)
    {
        if (glyphs.Count == 0 || !CtmInvertible || size <= 0)
            return;
        var ctm = _s.Dev;
        double devSize = size * Math.Sqrt(Math.Abs(ctm.Det));
        double smoothLift = SmoothingDilation(devSize) / 2 * TextSmoothingLift;
        var paths = new List<PathData>(glyphs.Count);
        var atlas = new List<(PlacedGlyph g, double x, double y)>();
        foreach (var g in glyphs)
        {
            var gm = ctm.Multiply(GlyphMatrix(g));
            double devX = gm.E, devY = gm.F;
            // Skia positions axis-aligned glyphs at ¼-px x and whole-px y in device space
            if (gm.IsScaleTranslate)
            {
                devX = Math.Floor(devX * 4 + 0.5) / 4;
                devY = Math.Floor(devY + 0.5);
            }
            if (Info(g.Face) == null)
            {
                if (g.Rotate == 0 && (g.ScaleX == 0 || g.ScaleX == 1))
                    atlas.Add((new PlacedGlyph { Face = g.Face, Glyph = g.Glyph, Codepoint = g.Codepoint }, g.X, g.Y));
                continue;
            }
            var p = new PathData();
            if (!GlyphPath(g.Face, g.Glyph, size, 0, 0, new Affine(gm.A, gm.B, gm.C, gm.D, devX, devY - smoothLift), synthItalic, p) || p.IsEmpty)
                continue;
            paths.Add(p);
        }
        if (paths.Count == 0 && atlas.Count == 0)
            return;
        float dilate = (float)SmoothingDilation(devSize);
        bool bold = synthBold || dilate > 0;
        float boldOutset = (float)((synthBold ? devSize * BoldRatio(devSize) : 0) + dilate);
        var fill = _s.Fill;
        var lut = TextGamma.Lut(fill.IsColor ? TextGamma.Level(fill.Color.R, fill.Color.G, fill.Color.B) : 1);
        Draw((b0, scan, oxx, oyy) =>
        {
            Blitter b = lut != null ? _lutBlitter.Set(b0, lut) : b0;
            var tmp = new PathData();
            foreach (var p in paths)
            {
                var dp = Translated(p, tmp, oxx, oyy);
                if (bold)
                {
                    var outline = new PathData();
                    _stroker.Stroke(dp, outline, boldOutset, LineCapKind.Butt, LineJoinKind.Miter, 4, 1);
                    var both = new PathData();
                    both.CopyFrom(dp);
                    both.AddPath(outline, Affine.Identity);
                    scan.FillPathText(both, b);
                }
                else
                    scan.FillPathText(dp, b);
            }
            foreach (var (g, gx, gy) in atlas)
                DrawAtlasGlyph(g, gx, gy, size, 1, b, oxx, oyy);
        }, fill);
    }

    /// <summary>Stroke placed glyphs with the current stroke state (width, joins, dashes): each glyph outline is stroked in
    /// user space like any path.</summary>
    internal void StrokeSvgGlyphs(IReadOnlyList<PlacedSvgGlyph> glyphs, double size, bool synthItalic)
    {
        if (glyphs.Count == 0 || !CtmInvertible || size <= 0)
            return;
        foreach (var g in glyphs)
        {
            var p = new PathData();
            if (!SvgGlyphOutline(g, size, synthItalic, p))
                continue;
            StrokeUser(p);
        }
    }
}
