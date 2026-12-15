using System.Numerics;
using Silk.NET.OpenGL;

namespace BdvEngine.Gui;

/// <summary>
/// Tiny anti-aliased CPU rasteriser for making icon textures in code — placeholder art for
/// prototypes with no assets. Shapes are drawn in DESIGN units (default 64 per side), filled with
/// solid colours or 2-colour gradients, supersampled, then uploaded as a smooth-filtered texture.
/// <code>
/// var c = new IconCanvas(96, 96);
/// c.Circle(32, 32, 26, Paint.Radial(UiColor.Parse("#ffb84a"), UiColor.Parse("#7a1f05")));
/// c.Polygon(Paint.Solid(Color.White), (32,10), (40,30), (24,30));
/// Texture tex = c.ToTexture("icon_fire");
/// </code>
/// See <see cref="PlaceholderIcons"/> for a ready-made set (swords, potions, armour, skills...).
/// </summary>
public sealed class IconCanvas
{
    public readonly int Width, Height;
    /// <summary>Design units across the canvas's shorter side (shapes use these coordinates).</summary>
    public readonly float DesignSize;
    private const int SS = 3;
    private readonly int _w, _h;
    private readonly float[] _px;    // premultiplied RGBA, supersampled
    private readonly float _k;       // design unit → supersampled px

    public IconCanvas(int width, int height, float designSize = 64)
    {
        Width = width;
        Height = height;
        DesignSize = designSize;
        _w = width * SS;
        _h = height * SS;
        _px = new float[_w * _h * 4];
        _k = MathF.Min(width, height) * SS / designSize;
    }

    /// <summary>Design-unit extent of the canvas (e.g. 64×128 for a 1×2 item at 64 per cell).</summary>
    public float DesignW => _w / _k;
    public float DesignH => _h / _k;

    // ── shapes ───────────────────────────────────────────────────────────────

    public void Circle(float cx, float cy, float r, in Paint p) => Ellipse(cx, cy, r, r, p);

    public void Ellipse(float cx, float cy, float rx, float ry, in Paint p)
    {
        Fill(cx - rx, cy - ry, cx + rx, cy + ry, p, (x, y) =>
        {
            float dx = (x - cx) / rx, dy = (y - cy) / ry;
            return dx * dx + dy * dy <= 1f;
        });
    }

    public void Ring(float cx, float cy, float r, float thickness, in Paint p)
    {
        float r0 = r - thickness * 0.5f, r1 = r + thickness * 0.5f;
        Fill(cx - r1, cy - r1, cx + r1, cy + r1, p, (x, y) =>
        {
            float d2 = (x - cx) * (x - cx) + (y - cy) * (y - cy);
            return d2 <= r1 * r1 && d2 >= r0 * r0;
        });
    }

    public void Rect(float x, float y, float w, float h, in Paint p, float radius = 0)
    {
        Fill(x, y, x + w, y + h, p, (px, py) =>
        {
            if (radius <= 0)
                return true;
            float qx = MathF.Max(MathF.Abs(px - (x + w / 2)) - (w / 2 - radius), 0);
            float qy = MathF.Max(MathF.Abs(py - (y + h / 2)) - (h / 2 - radius), 0);
            return qx * qx + qy * qy <= radius * radius;
        });
    }

    /// <summary>Thick line with round caps.</summary>
    public void Line(float x0, float y0, float x1, float y1, float width, in Paint p)
    {
        float r = width * 0.5f;
        float dx = x1 - x0, dy = y1 - y0, len2 = dx * dx + dy * dy;
        Fill(MathF.Min(x0, x1) - r, MathF.Min(y0, y1) - r, MathF.Max(x0, x1) + r, MathF.Max(y0, y1) + r, p, (x, y) =>
        {
            float t = len2 > 0 ? Math.Clamp(((x - x0) * dx + (y - y0) * dy) / len2, 0, 1) : 0;
            float ex = x0 + dx * t - x, ey = y0 + dy * t - y;
            return ex * ex + ey * ey <= r * r;
        });
    }

    /// <summary>Filled polygon (non-zero winding), points in design units.</summary>
    public void Polygon(in Paint p, params (float X, float Y)[] pts)
    {
        if (pts.Length < 3)
            return;
        float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
        foreach (var q in pts)
        {
            x0 = MathF.Min(x0, q.X);
            y0 = MathF.Min(y0, q.Y);
            x1 = MathF.Max(x1, q.X);
            y1 = MathF.Max(y1, q.Y);
        }
        Fill(x0, y0, x1, y1, p, (x, y) =>
        {
            int wn = 0;
            for (int i = 0, j = pts.Length - 1; i < pts.Length; j = i++)
            {
                var a = pts[j];
                var b = pts[i];
                if (a.Y <= y)
                {
                    if (b.Y > y && (b.X - a.X) * (y - a.Y) - (x - a.X) * (b.Y - a.Y) > 0)
                        wn++;
                }
                else if (b.Y <= y && (b.X - a.X) * (y - a.Y) - (x - a.X) * (b.Y - a.Y) < 0)
                    wn--;
            }
            return wn != 0;
        });
    }

    /// <summary>Outline a polygon with round-joined thick lines.</summary>
    public void PolygonOutline(float width, in Paint p, params (float X, float Y)[] pts)
    {
        for (int i = 0, j = pts.Length - 1; i < pts.Length; j = i++)
            Line(pts[j].X, pts[j].Y, pts[i].X, pts[i].Y, width, p);
    }

    /// <summary>Soft radial glow (additive-looking light behind an object).</summary>
    public void Glow(float cx, float cy, float r, Color c)
        => Circle(cx, cy, r, Paint.Radial(c, UiColor.WithAlpha(c, 0), 0.5f, 0.5f, 0.5f, 0.5f));

    // ── core fill ────────────────────────────────────────────────────────────

    private delegate bool Inside(float x, float y);

    private void Fill(float dx0, float dy0, float dx1, float dy1, Paint paint, Inside inside)
    {
        int px0 = Math.Max(0, (int)MathF.Floor(dx0 * _k)), py0 = Math.Max(0, (int)MathF.Floor(dy0 * _k));
        int px1 = Math.Min(_w - 1, (int)MathF.Ceiling(dx1 * _k)), py1 = Math.Min(_h - 1, (int)MathF.Ceiling(dy1 * _k));
        float bw = MathF.Max(1e-4f, dx1 - dx0), bh = MathF.Max(1e-4f, dy1 - dy0);
        float inv = 1f / _k;
        for (int y = py0; y <= py1; y++)
        {
            float fy = (y + 0.5f) * inv;
            for (int x = px0; x <= px1; x++)
            {
                float fx = (x + 0.5f) * inv;
                if (!inside(fx, fy))
                    continue;
                var c = Sample(paint, (fx - dx0) / bw, (fy - dy0) / bh);
                int o = (y * _w + x) * 4;
                float a = c.W;
                _px[o] = c.X * a + _px[o] * (1 - a);
                _px[o + 1] = c.Y * a + _px[o + 1] * (1 - a);
                _px[o + 2] = c.Z * a + _px[o + 2] * (1 - a);
                _px[o + 3] = a + _px[o + 3] * (1 - a);
            }
        }
    }

    private static Vector4 Sample(in Paint p, float u, float v)
    {
        if (p.Kind is PaintKind.Solid or PaintKind.None)
            return V(p.A);
        float t;
        if (p.Kind == PaintKind.Linear)
        {
            float a = p.Angle * MathF.PI / 180f;
            float dx = MathF.Sin(a), dy = -MathF.Cos(a);
            float L = MathF.Abs(dx) + MathF.Abs(dy);
            t = ((u - 0.5f) * dx + (v - 0.5f) * dy) / L + 0.5f;
        }
        else
        {
            float ex = (u - p.Cx) / p.Rx, ey = (v - p.Cy) / p.Ry;
            t = MathF.Sqrt(ex * ex + ey * ey);
        }
        t = Math.Clamp(t, 0, 1);
        if (p.MidAt > 0 && p.MidAt < 1)
            return t < p.MidAt ? Vector4.Lerp(V(p.A), V(p.Mid), t / p.MidAt) : Vector4.Lerp(V(p.Mid), V(p.B), (t - p.MidAt) / (1 - p.MidAt));
        return Vector4.Lerp(V(p.A), V(p.B), t);
    }

    private static Vector4 V(Color c) => new(c.R / 255f, c.G / 255f, c.B / 255f, c.A / 255f);

    // ── output ───────────────────────────────────────────────────────────────

    /// <summary>Downsampled straight-alpha RGBA bytes (transparent pixels carry neighbouring
    /// colour so bilinear filtering doesn't fringe dark).</summary>
    public byte[] ToRgba()
    {
        int n = Width * Height;
        var pm = new float[n * 4];
        float norm = 1f / (SS * SS);
        for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
            {
                float r = 0, g = 0, b = 0, a = 0;
                for (int sy = 0; sy < SS; sy++)
                    for (int sx = 0; sx < SS; sx++)
                    {
                        int o = ((y * SS + sy) * _w + x * SS + sx) * 4;
                        r += _px[o];
                        g += _px[o + 1];
                        b += _px[o + 2];
                        a += _px[o + 3];
                    }
                int d = (y * Width + x) * 4;
                pm[d] = r * norm;
                pm[d + 1] = g * norm;
                pm[d + 2] = b * norm;
                pm[d + 3] = a * norm;
            }
        var outB = new byte[n * 4];
        for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
            {
                int d = (y * Width + x) * 4;
                float a = pm[d + 3];
                float r, g, b;
                if (a > 0.004f)
                {
                    r = pm[d] / a;
                    g = pm[d + 1] / a;
                    b = pm[d + 2] / a;
                }
                else
                {
                    // bleed: alpha-weighted colour of the 3×3 neighbourhood
                    float sr = 0, sg = 0, sb = 0, sa = 0;
                    for (int oy = -1; oy <= 1; oy++)
                        for (int ox = -1; ox <= 1; ox++)
                        {
                            int nx = x + ox, ny = y + oy;
                            if (nx < 0 || ny < 0 || nx >= Width || ny >= Height)
                                continue;
                            int q = (ny * Width + nx) * 4;
                            sr += pm[q];
                            sg += pm[q + 1];
                            sb += pm[q + 2];
                            sa += pm[q + 3];
                        }
                    if (sa > 0)
                    {
                        r = sr / sa;
                        g = sg / sa;
                        b = sb / sa;
                    }
                    else
                    {
                        r = g = b = 0;
                    }
                }
                outB[d] = (byte)Math.Clamp(r * 255f + 0.5f, 0, 255);
                outB[d + 1] = (byte)Math.Clamp(g * 255f + 0.5f, 0, 255);
                outB[d + 2] = (byte)Math.Clamp(b * 255f + 0.5f, 0, 255);
                outB[d + 3] = (byte)Math.Clamp(a * 255f + 0.5f, 0, 255);
            }
        return outB;
    }

    /// <summary>Upload as a smooth-filtered texture registered under <paramref name="name"/>.
    /// Needs a GL context (call from setup/Init).</summary>
    public Texture ToTexture(string name)
    {
        var rgba = ToRgba();
        var tex = Texture.CreateBlank(name, Width, Height);
        tex.UploadRgba(Width, Height, rgba);
        var gl = Gfx.Ctx;
        tex.Bind();
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        TextureManager.Register(name, tex);
        return tex;
    }
}
