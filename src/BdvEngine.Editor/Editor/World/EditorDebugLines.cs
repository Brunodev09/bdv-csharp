// [wyrdmark-editor] Debug geometry for the viewport: coloured world-space lines drawn by one GPU pass after the game (depth-tested
// against the scene when the frame has no post stack, with the hidden parts drawn faintly — "x-ray"), plus text labels drawn by
// the viewport's ImGui overlay. Filled by the world debug overlays (streaming chunks, physics bodies, nav polys, instance chunks)
// and by game IWorldDebugSources. Reused every frame: no allocation once the buffer has grown.
using System.Numerics;

namespace BdvEngine.Editor;

/// <summary>Lines and labels for one frame of the viewport's debug overlay (world space). Colours are linear RGBA 0..1.</summary>
public sealed class EditorDebugLines
{
    internal float[] V = new float[7 * 8192];   // x y z r g b a per vertex, two vertices per line
    internal int Vertices;
    /// <summary>The most vertices one frame draws (the rest is dropped; <see cref="Dropped"/> counts the lines).</summary>
    public int MaxVertices = 600_000;
    public int Dropped
    {
        get; private set;
    }
    public int LineCount => Vertices / 2;
    internal readonly List<(Vector3 Pos, string Text, Vector4 Color)> Labels = new();
    /// <summary>The most labels one frame shows.</summary>
    public int MaxLabels = 300;

    public void Clear()
    {
        Vertices = 0;
        Dropped = 0;
        Labels.Clear();
    }

    public bool Full => Vertices + 2 > MaxVertices;

    public void Line(Vector3 a, Vector3 b, Vector4 c) => Line(a, b, c, c);

    public void Line(Vector3 a, Vector3 b, Vector4 ca, Vector4 cb)
    {
        if (Vertices + 2 > MaxVertices)
        {
            Dropped++;
            return;
        }
        int need = (Vertices + 2) * 7;
        if (need > V.Length)
            Array.Resize(ref V, Math.Max(need, V.Length * 2));
        int o = Vertices * 7;
        var v = V;
        v[o] = a.X;
        v[o + 1] = a.Y;
        v[o + 2] = a.Z;
        v[o + 3] = ca.X;
        v[o + 4] = ca.Y;
        v[o + 5] = ca.Z;
        v[o + 6] = ca.W;
        v[o + 7] = b.X;
        v[o + 8] = b.Y;
        v[o + 9] = b.Z;
        v[o + 10] = cb.X;
        v[o + 11] = cb.Y;
        v[o + 12] = cb.Z;
        v[o + 13] = cb.W;
        Vertices += 2;
    }

    /// <summary>An axis-aligned box.</summary>
    public void Box(Vector3 min, Vector3 max, Vector4 c)
    {
        Vector3 a = min, b = max;
        Line(new(a.X, a.Y, a.Z), new(b.X, a.Y, a.Z), c);
        Line(new(b.X, a.Y, a.Z), new(b.X, a.Y, b.Z), c);
        Line(new(b.X, a.Y, b.Z), new(a.X, a.Y, b.Z), c);
        Line(new(a.X, a.Y, b.Z), new(a.X, a.Y, a.Z), c);
        Line(new(a.X, b.Y, a.Z), new(b.X, b.Y, a.Z), c);
        Line(new(b.X, b.Y, a.Z), new(b.X, b.Y, b.Z), c);
        Line(new(b.X, b.Y, b.Z), new(a.X, b.Y, b.Z), c);
        Line(new(a.X, b.Y, b.Z), new(a.X, b.Y, a.Z), c);
        Line(new(a.X, a.Y, a.Z), new(a.X, b.Y, a.Z), c);
        Line(new(b.X, a.Y, a.Z), new(b.X, b.Y, a.Z), c);
        Line(new(b.X, a.Y, b.Z), new(b.X, b.Y, b.Z), c);
        Line(new(a.X, a.Y, b.Z), new(a.X, b.Y, b.Z), c);
    }

    /// <summary>An oriented box: <paramref name="world"/> places a box of <paramref name="half"/> extents around the local origin.</summary>
    public void Box(in Matrix4x4 world, Vector3 half, Vector4 c)
    {
        Span<Vector3> p = stackalloc Vector3[8];
        for (int i = 0; i < 8; i++)
            p[i] = Vector3.Transform(new Vector3((i & 1) != 0 ? half.X : -half.X, (i & 2) != 0 ? half.Y : -half.Y, (i & 4) != 0 ? half.Z : -half.Z), world);
        Line(p[0], p[1], c);
        Line(p[1], p[3], c);
        Line(p[3], p[2], c);
        Line(p[2], p[0], c);
        Line(p[4], p[5], c);
        Line(p[5], p[7], c);
        Line(p[7], p[6], c);
        Line(p[6], p[4], c);
        Line(p[0], p[4], c);
        Line(p[1], p[5], c);
        Line(p[2], p[6], c);
        Line(p[3], p[7], c);
    }

    /// <summary>A rectangle on the ground at height <paramref name="y"/>.</summary>
    public void RectXZ(float x0, float z0, float x1, float z1, float y, Vector4 c)
    {
        Line(new(x0, y, z0), new(x1, y, z0), c);
        Line(new(x1, y, z0), new(x1, y, z1), c);
        Line(new(x1, y, z1), new(x0, y, z1), c);
        Line(new(x0, y, z1), new(x0, y, z0), c);
    }

    /// <summary>A rectangle draped over the ground: each edge split into <paramref name="segments"/> pieces whose ends follow
    /// <paramref name="height"/> (+ <paramref name="lift"/>).</summary>
    public void RectXZ(float x0, float z0, float x1, float z1, Func<float, float, float> height, Vector4 c, int segments = 4, float lift = 0.3f)
    {
        segments = Math.Clamp(segments, 1, 64);
        void Edge(float ax, float az, float bx, float bz)
        {
            var prev = new Vector3(ax, height(ax, az) + lift, az);
            for (int i = 1; i <= segments; i++)
            {
                float t = i / (float)segments, x = ax + (bx - ax) * t, z = az + (bz - az) * t;
                var p = new Vector3(x, height(x, z) + lift, z);
                Line(prev, p, c);
                prev = p;
            }
        }
        Edge(x0, z0, x1, z0);
        Edge(x1, z0, x1, z1);
        Edge(x1, z1, x0, z1);
        Edge(x0, z1, x0, z0);
    }

    /// <summary>A horizontal circle.</summary>
    public void Circle(Vector3 center, float radius, Vector4 c, int segments = 48)
    {
        segments = Math.Clamp(segments, 6, 256);
        var prev = center + new Vector3(radius, 0, 0);
        for (int i = 1; i <= segments; i++)
        {
            float a = i * MathF.Tau / segments;
            var p = center + new Vector3(MathF.Cos(a) * radius, 0, MathF.Sin(a) * radius);
            Line(prev, p, c);
            prev = p;
        }
    }

    /// <summary>A circle draped over the ground (a radius ring around the camera: streaming radii, LOD distances).</summary>
    public void Ring(float cx, float cz, float radius, Func<float, float, float> height, Vector4 c, int segments = 96, float lift = 0.5f)
    {
        segments = Math.Clamp(segments, 6, 512);
        Vector3 prev = default;
        for (int i = 0; i <= segments; i++)
        {
            float a = i * MathF.Tau / segments, x = cx + MathF.Cos(a) * radius, z = cz + MathF.Sin(a) * radius;
            var p = new Vector3(x, height(x, z) + lift, z);
            if (i > 0)
                Line(prev, p, c);
            prev = p;
        }
    }

    /// <summary>An upright capsule standing on <paramref name="feet"/> (a character).</summary>
    public void Capsule(Vector3 feet, float radius, float height, Vector4 c, int segments = 16)
    {
        float r = MathF.Max(0.01f, radius), top = MathF.Max(height - r, r);
        Circle(feet + new Vector3(0, r, 0), r, c, segments);
        Circle(feet + new Vector3(0, top, 0), r, c, segments);
        for (int i = 0; i < 4; i++)
        {
            float a = i * MathF.PI / 2;
            var d = new Vector3(MathF.Cos(a) * r, 0, MathF.Sin(a) * r);
            Line(feet + d + new Vector3(0, r, 0), feet + d + new Vector3(0, top, 0), c);
            // the two half circles over the top and under the bottom
            var prevT = feet + d + new Vector3(0, top, 0);
            var prevB = feet + d + new Vector3(0, r, 0);
            for (int k = 1; k <= 4; k++)
            {
                float t = k / 4f * MathF.PI / 2;
                var pt = feet + d * MathF.Cos(t) + new Vector3(0, top + MathF.Sin(t) * r, 0);
                var pb = feet + d * MathF.Cos(t) + new Vector3(0, r - MathF.Sin(t) * r, 0);
                Line(prevT, pt, c);
                Line(prevB, pb, c);
                prevT = pt;
                prevB = pb;
            }
        }
    }

    /// <summary>A small 3-axis cross (contact points, probes).</summary>
    public void Cross(Vector3 p, float size, Vector4 c)
    {
        float s = size * 0.5f;
        Line(p - new Vector3(s, 0, 0), p + new Vector3(s, 0, 0), c);
        Line(p - new Vector3(0, s, 0), p + new Vector3(0, s, 0), c);
        Line(p - new Vector3(0, 0, s), p + new Vector3(0, 0, s), c);
    }

    /// <summary>A line with a small head at <paramref name="b"/>.</summary>
    public void Arrow(Vector3 a, Vector3 b, Vector4 c)
    {
        Line(a, b, c);
        var d = b - a;
        float len = d.Length();
        if (len < 1e-4f)
            return;
        d /= len;
        var side = Vector3.Cross(d, MathF.Abs(d.Y) > 0.9f ? Vector3.UnitX : Vector3.UnitY);
        side = Vector3.Normalize(side) * len * 0.12f;
        Line(b, b - d * len * 0.2f + side, c);
        Line(b, b - d * len * 0.2f - side, c);
    }

    /// <summary>A text label at a world point (drawn over the picture; the first <see cref="MaxLabels"/> of a frame).</summary>
    public void Label(Vector3 at, string text, Vector4 color)
    {
        if (Labels.Count < MaxLabels)
            Labels.Add((at, text, color));
    }
}
