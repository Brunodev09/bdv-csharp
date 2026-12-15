using System.Globalization;
using System.Numerics;

namespace BdvEngine.CanvasRaster;

/// <summary>SVG path-data parser (Path2D(string)): M L H V C S Q T A Z, absolute and relative; arcs become conics.</summary>
internal static class SvgPath
{
    public static void Parse(string d, PathData path)
    {
        int i = 0, n = d.Length;
        char cmd = '\0';
        Vector2 cur = default, start = default, lastCtrl = default;
        char prevCmd = '\0';

        void SkipWs()
        {
            while (i < n && (char.IsWhiteSpace(d[i]) || d[i] == ','))
                i++;
        }
        bool Number(out float v)
        {
            SkipWs();
            v = 0;
            int s = i;
            if (i < n && (d[i] == '+' || d[i] == '-'))
                i++;
            bool digits = false, dot = false;
            while (i < n && (char.IsDigit(d[i]) || (d[i] == '.' && !dot)))
            {
                if (d[i] == '.')
                    dot = true;
                else
                    digits = true;
                i++;
            }
            if (!digits)
            {
                i = s;
                return false;
            }
            if (i < n && (d[i] == 'e' || d[i] == 'E'))
            {
                int e = i;
                i++;
                if (i < n && (d[i] == '+' || d[i] == '-'))
                    i++;
                if (i < n && char.IsDigit(d[i]))
                {
                    while (i < n && char.IsDigit(d[i]))
                        i++;
                }
                else
                    i = e;
            }
            return float.TryParse(d.AsSpan(s, i - s), NumberStyles.Float, CultureInfo.InvariantCulture, out v);
        }
        bool Flag(out bool f)
        {
            SkipWs();
            f = false;
            if (i < n && (d[i] == '0' || d[i] == '1'))
            {
                f = d[i] == '1';
                i++;
                return true;
            }
            return false;
        }

        while (true)
        {
            SkipWs();
            if (i >= n)
                break;
            char c = d[i];
            if (char.IsLetter(c))
            {
                cmd = c;
                i++;
            }
            else if (cmd == '\0' || cmd == 'Z' || cmd == 'z')
                return;   // number without command
            bool rel = char.IsLower(cmd);
            char up = char.ToUpperInvariant(cmd);
            Vector2 Rel(float x, float y) => rel ? cur + new Vector2(x, y) : new Vector2(x, y);
            switch (up)
            {
                case 'M':
                    {
                        if (!Number(out var x) || !Number(out var y))
                            return;
                        cur = start = Rel(x, y);
                        path.MoveTo(cur);
                        cmd = rel ? 'l' : 'L';   // implicit lineto
                        prevCmd = 'M';
                        continue;
                    }
                case 'Z':
                    path.Close();
                    cur = start;
                    prevCmd = 'Z';
                    continue;
                case 'L':
                    {
                        if (!Number(out var x) || !Number(out var y))
                            return;
                        cur = Rel(x, y);
                        path.LineTo(cur);
                        break;
                    }
                case 'H':
                    {
                        if (!Number(out var x))
                            return;
                        cur = new Vector2(rel ? cur.X + x : x, cur.Y);
                        path.LineTo(cur);
                        break;
                    }
                case 'V':
                    {
                        if (!Number(out var y))
                            return;
                        cur = new Vector2(cur.X, rel ? cur.Y + y : y);
                        path.LineTo(cur);
                        break;
                    }
                case 'C':
                    {
                        if (!Number(out var x1) || !Number(out var y1) || !Number(out var x2) || !Number(out var y2) || !Number(out var x) || !Number(out var y))
                            return;
                        var c1 = Rel(x1, y1);
                        var c2 = Rel(x2, y2);
                        var p = Rel(x, y);
                        path.CubicTo(c1, c2, p);
                        lastCtrl = c2;
                        cur = p;
                        break;
                    }
                case 'S':
                    {
                        if (!Number(out var x2) || !Number(out var y2) || !Number(out var x) || !Number(out var y))
                            return;
                        var c1 = prevCmd is 'C' or 'S' ? 2 * cur - lastCtrl : cur;
                        var c2 = Rel(x2, y2);
                        var p = Rel(x, y);
                        path.CubicTo(c1, c2, p);
                        lastCtrl = c2;
                        cur = p;
                        break;
                    }
                case 'Q':
                    {
                        if (!Number(out var x1) || !Number(out var y1) || !Number(out var x) || !Number(out var y))
                            return;
                        var c1 = Rel(x1, y1);
                        var p = Rel(x, y);
                        path.QuadTo(c1, p);
                        lastCtrl = c1;
                        cur = p;
                        break;
                    }
                case 'T':
                    {
                        if (!Number(out var x) || !Number(out var y))
                            return;
                        var c1 = prevCmd is 'Q' or 'T' ? 2 * cur - lastCtrl : cur;
                        var p = Rel(x, y);
                        path.QuadTo(c1, p);
                        lastCtrl = c1;
                        cur = p;
                        break;
                    }
                case 'A':
                    {
                        if (!Number(out var rx) || !Number(out var ry) || !Number(out var rot) || !Flag(out var large) || !Flag(out var sweep) || !Number(out var x) || !Number(out var y))
                            return;
                        var p = Rel(x, y);
                        ArcTo(path, cur, MathF.Abs(rx), MathF.Abs(ry), rot, large, sweep, p);
                        cur = p;
                        break;
                    }
                default:
                    return;
            }
            prevCmd = up;
        }
    }

    /// <summary>SVG elliptical arc → conics, a port of SkPath::arcTo(rx, ry, angle, arcSize, sweep, x, y) (≤120° per conic).</summary>
    public static void ArcTo(PathData path, Vector2 p0, float rx, float ry, float angle, bool largeArc, bool sweep, Vector2 p1)
    {
        if (!path.HasCurrentPoint)
            path.MoveTo(p0);
        if (rx == 0 || ry == 0)
        {
            path.LineTo(p1);
            return;
        }
        if (p0 == p1)
        {
            path.LineTo(p1);
            return;
        }
        rx = MathF.Abs(rx);
        ry = MathF.Abs(ry);
        var mid = (p0 - p1) * 0.5f;
        // pointTransform.setRotate(-angle)
        float rad = Geom.DegToRad(-angle);
        float sn = Geom.SinSnapToZero(rad), cs = Geom.CosSnapToZero(rad);
        var tmid = new Vector2(cs * mid.X - sn * mid.Y, sn * mid.X + cs * mid.Y);
        float squareRx = rx * rx, squareRy = ry * ry, squareX = tmid.X * tmid.X, squareY = tmid.Y * tmid.Y;
        float radiiScale = squareX / squareRx + squareY / squareRy;
        if (radiiScale > 1)
        {
            radiiScale = MathF.Sqrt(radiiScale);
            rx *= radiiScale;
            ry *= radiiScale;
        }
        // pointTransform.setScale(1/rx, 1/ry); preRotate(-angle)  → p' = S·R·p
        float isx = 1 / rx, isy = 1 / ry;
        Vector2 Unit(Vector2 p) => new((cs * p.X - sn * p.Y) * isx, (sn * p.X + cs * p.Y) * isy);
        var u0 = Unit(p0);
        var u1 = Unit(p1);
        var delta = u1 - u0;
        float d = delta.X * delta.X + delta.Y * delta.Y;
        float scaleFactorSquared = MathF.Max(1 / d - 0.25f, 0f);
        float scaleFactor = MathF.Sqrt(scaleFactorSquared);
        bool ccw = !sweep;
        if (ccw != largeArc)
            scaleFactor = -scaleFactor;
        delta *= scaleFactor;
        var center = (u0 + u1) * 0.5f;
        center += new Vector2(-delta.Y, delta.X);
        u0 -= center;
        u1 -= center;
        float theta1 = MathF.Atan2(u0.Y, u0.X), theta2 = MathF.Atan2(u1.Y, u1.X);
        float thetaArc = theta2 - theta1;
        if (thetaArc < 0 && !ccw)
            thetaArc += MathF.PI * 2;
        else if (thetaArc > 0 && ccw)
            thetaArc -= MathF.PI * 2;
        if (MathF.Abs(thetaArc) < MathF.PI / (1000 * 1000))
        {
            path.LineTo(p1);
            return;
        }
        // pointTransform.setRotate(angle); preScale(rx, ry)  → p' = R·S·p
        float rad2 = Geom.DegToRad(angle);
        float sn2 = Geom.SinSnapToZero(rad2), cs2 = Geom.CosSnapToZero(rad2);
        Vector2 Out(Vector2 p)
        {
            float x = p.X * rx, y = p.Y * ry;
            return new(cs2 * x - sn2 * y, sn2 * x + cs2 * y);
        }
        int segments = (int)MathF.Ceiling(MathF.Abs(thetaArc / (2 * MathF.PI / 3)));
        float thetaWidth = thetaArc / segments;
        float t = MathF.Tan(0.5f * thetaWidth);
        if (!float.IsFinite(t))
            return;
        float startTheta = theta1;
        float w = MathF.Sqrt(0.5f + MathF.Cos(thetaWidth) * 0.5f);
        static bool IsInt(float v) => v == MathF.Floor(v);
        bool expectIntegers = Geom.NearlyZeroF(MathF.PI / 2 - MathF.Abs(thetaWidth)) && IsInt(rx) && IsInt(ry) && IsInt(p1.X) && IsInt(p1.Y);
        for (int i = 0; i < segments; ++i)
        {
            float endTheta = startTheta + thetaWidth;
            float sinEnd = Geom.SinSnapToZero(endTheta), cosEnd = Geom.CosSnapToZero(endTheta);
            var e1 = new Vector2(cosEnd, sinEnd) + center;
            var e0 = e1 + new Vector2(t * sinEnd, -t * cosEnd);
            var m0 = Out(e0);
            var m1 = Out(e1);
            if (expectIntegers)
            {
                m0 = new Vector2(MathF.Floor(m0.X + 0.5f), MathF.Floor(m0.Y + 0.5f));
                m1 = new Vector2(MathF.Floor(m1.X + 0.5f), MathF.Floor(m1.Y + 0.5f));
            }
            path.ConicTo(m0, m1, w);
            startTheta = endTheta;
        }
        path.SetLastPt(p1);
    }
}
