using System.Numerics;
using System.Runtime.InteropServices;

namespace BdvEngine;

// Vertex colours, cheap AO bakes, displacement and UV projection.
public sealed partial class Geometry
{
    // ── colours ─────────────────────────────────────────────────────────────────────────────

    /// <summary>Set every vertex colour (creates the colour channel).</summary>
    public Geometry SetColor(Vector4 rgba)
    {
        EnsureColors();
        var c = CollectionsMarshal.AsSpan(Colors!);
        c.Fill(rgba);
        return this;
    }

    /// <summary>Set every vertex colour from an engine <see cref="Color"/>.</summary>
    public Geometry SetColor(Color color) => SetColor(color.ToVector4());

    /// <summary>Set every vertex colour from a function of (position, normal) — gradients, masks,
    /// per-part tints: <c>g.ColorBy((p, n) =&gt; Vector4.Lerp(dark, light, p.Y))</c>.</summary>
    public Geometry ColorBy(Func<Vector3, Vector3, Vector4> color)
    {
        EnsureColors();
        var c = CollectionsMarshal.AsSpan(Colors!);
        var p = CollectionsMarshal.AsSpan(Positions);
        var n = CollectionsMarshal.AsSpan(Normals);
        for (int i = 0; i < c.Length; i++)
            c[i] = color(p[i], n[i]);
        return this;
    }

    /// <summary>MULTIPLY the existing colours (white if none) by a function of (position, normal).</summary>
    public Geometry TintBy(Func<Vector3, Vector3, Vector4> tint)
    {
        EnsureColors();
        var c = CollectionsMarshal.AsSpan(Colors!);
        var p = CollectionsMarshal.AsSpan(Positions);
        var n = CollectionsMarshal.AsSpan(Normals);
        for (int i = 0; i < c.Length; i++)
            c[i] *= tint(p[i], n[i]);
        return this;
    }

    /// <summary>Vertical colour gradient from <paramref name="bottom"/> (at the lowest point) to
    /// <paramref name="top"/> (highest) — grass blades, trunks fading into the ground.</summary>
    public Geometry GradientY(Vector4 bottom, Vector4 top)
    {
        var b = GetBounds();
        float h = MathF.Max(b.Size.Y, 1e-6f);
        return ColorBy((p, _) => Vector4.Lerp(bottom, top, (p.Y - b.Min.Y) / h));
    }

    // ── ambient occlusion bakes ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Bake ambient occlusion into the vertex colours by self-occlusion ray casting (multiplied into
    /// any colours already there). For each distinct vertex position, <paramref name="samples"/>
    /// cosine-weighted rays are cast over the hemisphere; hits closer than <paramref name="radius"/>
    /// darken it (linearly with distance, so it fades rather than banding). Co-located vertices get
    /// the same value, so UV seams and hard edges don't show. <paramref name="ground"/> also treats
    /// the plane under the model's lowest point as an occluder — contact darkening for props.
    /// Typical cost: ~5k vertices × 32 samples in well under a second (BVH accelerated).
    /// </summary>
    /// <param name="radius">Occlusion distance; 0 = 35% of the bounds diagonal.</param>
    /// <param name="strength">0 = no effect, 1 = fully occluded points go black.</param>
    public Geometry BakeAO(int samples = 32, float radius = 0, float strength = 1f, bool ground = false, int seed = 1)
    {
        if (VertexCount == 0 || TriangleCount == 0)
            return this;
        var bounds = GetBounds();
        float diag = bounds.Size.Length();
        if (radius <= 0)
            radius = diag * 0.35f;
        float bias = MathF.Max(diag * 2e-4f, 1e-5f);
        var bvh = new TriangleBvh(Positions, Indices);
        var group = WeldGroups(Positions, PositionTolerance(), out int groups);

        // Average normal per welded position.
        var gN = new Vector3[groups];
        var gP = new Vector3[groups];
        var p = CollectionsMarshal.AsSpan(Positions);
        var n = CollectionsMarshal.AsSpan(Normals);
        for (int i = 0; i < p.Length; i++)
        {
            gN[group[i]] += n[i];
            gP[group[i]] = p[i];
        }

        // A fixed cosine-weighted direction set (Fibonacci spiral on the disc, projected up),
        // randomly rotated per vertex to turn banding into fine noise.
        samples = Math.Max(1, samples);
        var dirs = new Vector3[samples];
        float golden = MathF.PI * (3f - MathF.Sqrt(5f));
        for (int s = 0; s < samples; s++)
        {
            float r = MathF.Sqrt((s + 0.5f) / samples);
            float a = s * golden;
            float x = r * MathF.Cos(a), y = r * MathF.Sin(a);
            dirs[s] = new Vector3(x, y, MathF.Sqrt(MathF.Max(0, 1 - x * x - y * y)));
        }

        var ao = new float[groups];
        float groundY = bounds.Min.Y;
        Parallel.For(0, groups, g =>
        {
            var nrm = SafeNormalize(gN[g], Vector3.UnitY);
            var origin = gP[g] + nrm * bias;
            // Tangent frame around the normal, rotated by a per-vertex hash angle.
            var t = SafeNormalize(Vector3.Cross(MathF.Abs(nrm.Y) < 0.99f ? Vector3.UnitY : Vector3.UnitX, nrm), Vector3.UnitX);
            var b = Vector3.Cross(nrm, t);
            float rot = Hash01(g, seed) * MathF.PI * 2;
            float cr = MathF.Cos(rot), sr = MathF.Sin(rot);
            float occl = 0;
            for (int s = 0; s < samples; s++)
            {
                var d = dirs[s];
                float dx = d.X * cr - d.Y * sr, dy = d.X * sr + d.Y * cr;
                var dir = t * dx + b * dy + nrm * d.Z;
                float hit = bvh.Raycast(origin, dir, radius);
                if (ground && dir.Y < -1e-4f)
                {
                    // The ground is a half-space: a point on (or just under) it is occluded at once.
                    float tg = MathF.Max(0f, (groundY - origin.Y) / dir.Y);
                    if (tg < hit)
                        hit = tg;
                }
                if (hit < radius)
                    occl += 1f - hit / radius;
            }
            ao[g] = 1f - strength * (occl / samples);
        });

        EnsureColors();
        var c = CollectionsMarshal.AsSpan(Colors!);
        for (int i = 0; i < c.Length; i++)
        {
            float a = Math.Clamp(ao[group[i]], 0f, 1f);
            c[i] = new Vector4(c[i].X * a, c[i].Y * a, c[i].Z * a, c[i].W);
        }
        return this;
    }

    /// <summary>
    /// Cheap cavity/curvature AO: vertices in creases (neighbours rising above the tangent plane)
    /// darken, ridges stay bright. Instant on any mesh; pairs well with a displaced rock or a
    /// sculpted trunk. Multiplied into the vertex colours.
    /// </summary>
    public Geometry BakeCavity(float strength = 1f, float ridgeBrighten = 0f)
    {
        if (TriangleCount == 0)
            return this;
        var group = WeldGroups(Positions, PositionTolerance(), out int groups);
        var gN = new Vector3[groups];
        var gP = new Vector3[groups];
        var p = CollectionsMarshal.AsSpan(Positions);
        var n = CollectionsMarshal.AsSpan(Normals);
        for (int i = 0; i < p.Length; i++)
        {
            gN[group[i]] += n[i];
            gP[group[i]] = p[i];
        }
        for (int g = 0; g < groups; g++)
            gN[g] = SafeNormalize(gN[g], Vector3.UnitY);

        var sum = new float[groups];
        var cnt = new int[groups];
        var idx = CollectionsMarshal.AsSpan(Indices);
        for (int t = 0; t + 2 < idx.Length; t += 3)
            for (int k = 0; k < 3; k++)
            {
                int a = group[idx[t + k]], b = group[idx[t + (k + 1) % 3]];
                if (a == b)
                    continue;
                var d = gP[b] - gP[a];
                float len = d.Length();
                if (len < 1e-12f)
                    continue;
                sum[a] += Vector3.Dot(gN[a], d / len);
                cnt[a]++;
                sum[b] -= Vector3.Dot(gN[b], d / len);
                cnt[b]++;
            }
        EnsureColors();
        var c = CollectionsMarshal.AsSpan(Colors!);
        for (int i = 0; i < c.Length; i++)
        {
            int g = group[i];
            float concavity = cnt[g] > 0 ? sum[g] / cnt[g] : 0;      // >0 crease, <0 ridge
            float f = concavity > 0 ? 1f - strength * MathF.Min(1f, concavity * 2.5f)
                                    : 1f + ridgeBrighten * MathF.Min(1f, -concavity * 2.5f);
            f = MathF.Max(0f, f);
            c[i] = new Vector4(c[i].X * f, c[i].Y * f, c[i].Z * f, c[i].W);
        }
        return this;
    }

    // ── displacement ────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Push every vertex along its (position-averaged) normal by <paramref name="offset"/>(position,
    /// normal) metres — rocks, terrain bumps, organic blobs:
    /// <code>var noise = new Noise(7);
    /// Geometry.Icosahedron(1, 4).Displace((p, n) =&gt; 0.25f * noise.Fbm(p * 1.8f));</code>
    /// Co-located vertices move together, so UV seams and hard edges never crack. Normals are then
    /// recomputed smooth (call <see cref="FlatNormals"/> afterwards for a low-poly look).
    /// </summary>
    public Geometry Displace(Func<Vector3, Vector3, float> offset, bool recomputeNormals = true)
    {
        var group = WeldGroups(Positions, PositionTolerance(), out int groups);
        var gN = new Vector3[groups];
        var gP = new Vector3[groups];
        var p = CollectionsMarshal.AsSpan(Positions);
        var n = CollectionsMarshal.AsSpan(Normals);
        for (int i = 0; i < p.Length; i++)
        {
            gN[group[i]] += n[i];
            gP[group[i]] = p[i];
        }
        var moved = new Vector3[groups];
        for (int g = 0; g < groups; g++)
        {
            var nn = SafeNormalize(gN[g], Vector3.UnitY);
            moved[g] = gP[g] + nn * offset(gP[g], nn);
        }
        for (int i = 0; i < p.Length; i++)
            p[i] = moved[group[i]];
        if (recomputeNormals)
            ComputeNormals(180f);
        return this;
    }

    /// <summary>Move every vertex by an arbitrary function of its position (co-located vertices
    /// stay together). For bends, twists, tapers: <c>g.Warp(p =&gt; p with { X = p.X + p.Y * p.Y * 0.2f })</c>.
    /// Normals are recomputed with <paramref name="creaseAngle"/> (180 = smooth).</summary>
    public Geometry Warp(Func<Vector3, Vector3> f, float creaseAngle = 180f)
    {
        var p = CollectionsMarshal.AsSpan(Positions);
        for (int i = 0; i < p.Length; i++)
            p[i] = f(p[i]);
        return ComputeNormals(creaseAngle);
    }

    /// <summary>Random per-position offset of up to <paramref name="amount"/> metres (seam-safe) — the
    /// quick way to make a primitive look hand-made or low-poly-organic. Follow with
    /// <see cref="FlatNormals"/> for facets.</summary>
    public Geometry Jitter(float amount, int seed = 1)
    {
        var group = WeldGroups(Positions, PositionTolerance(), out int groups);
        var off = new Vector3[groups];
        for (int g = 0; g < groups; g++)
            off[g] = new Vector3(Hash01(g, seed) - 0.5f, Hash01(g, seed + 7919) - 0.5f, Hash01(g, seed + 15485) - 0.5f) * 2f * amount;
        var p = CollectionsMarshal.AsSpan(Positions);
        for (int i = 0; i < p.Length; i++)
            p[i] += off[group[i]];
        return ComputeNormals(180f);
    }

    // ── UV projection ───────────────────────────────────────────────────────────────────────

    /// <summary>Planar projection along <paramref name="normal"/>: u along the plane's right axis,
    /// v down its up axis, <paramref name="scale"/> repeats per metre. For decals, floors, walls.</summary>
    public Geometry PlanarUV(Vector3 normal, float scale = 1f, Vector2 offset = default)
    {
        var n = SafeNormalize(normal, Vector3.UnitZ);
        var right = SafeNormalize(Vector3.Cross(MathF.Abs(n.Y) > 0.99f ? -Vector3.UnitZ : Vector3.UnitY, n), Vector3.UnitX);
        var up = Vector3.Cross(n, right);
        if (MathF.Abs(n.Y) > 0.99f)
        {
            right = Vector3.UnitX;
            up = n.Y > 0 ? -Vector3.UnitZ : Vector3.UnitZ;
        }
        var p = CollectionsMarshal.AsSpan(Positions);
        var uv = CollectionsMarshal.AsSpan(Uvs);
        for (int i = 0; i < p.Length; i++)
            uv[i] = new Vector2(Vector3.Dot(p[i], right), -Vector3.Dot(p[i], up)) * scale + offset;
        return this;
    }

    /// <summary>
    /// Box (tri-planar) projection: each TRIANGLE is projected along its dominant axis, upright on
    /// walls, at <paramref name="scale"/> repeats per metre. Vertices are split where neighbouring
    /// triangles pick different axes. The standard way to texture arbitrary procedural geometry
    /// (extrusions, merged props, rocks) at a consistent world scale.
    /// </summary>
    public Geometry BoxUV(float scale = 1f, Vector3 offset = default)
    {
        var p = CollectionsMarshal.AsSpan(Positions);
        var idx = CollectionsMarshal.AsSpan(Indices);
        var corner = new Vector2[idx.Length];
        for (int t = 0; t + 2 < idx.Length; t += 3)
        {
            var fn = Vector3.Cross(p[idx[t + 1]] - p[idx[t]], p[idx[t + 2]] - p[idx[t]]);
            float ax = MathF.Abs(fn.X), ay = MathF.Abs(fn.Y), az = MathF.Abs(fn.Z);
            for (int k = 0; k < 3; k++)
            {
                var q = (p[idx[t + k]] + offset) * scale;
                Vector2 uv;
                if (ax >= ay && ax >= az)
                    uv = new Vector2(fn.X > 0 ? -q.Z : q.Z, -q.Y);
                else if (ay >= az)
                    uv = new Vector2(q.X, fn.Y > 0 ? q.Z : -q.Z);
                else
                    uv = new Vector2(fn.Z > 0 ? q.X : -q.X, -q.Y);
                corner[t + k] = uv;
            }
        }
        return RebuildFromCorners(null, corner);
    }

    /// <summary>World-scale UVs: <see cref="BoxUV"/> with one texture repeat every
    /// <paramref name="metersPerRepeat"/> metres — so bricks stay brick-sized on any wall.</summary>
    public Geometry WorldUV(float metersPerRepeat = 1f) => BoxUV(1f / MathF.Max(metersPerRepeat, 1e-6f));

    /// <summary>Cylindrical projection around <paramref name="axis"/> (through the origin): u = angle
    /// (×<paramref name="uRepeat"/> around), v = height × <paramref name="vScale"/> (down). The seam is
    /// split so no triangle smears across the whole texture.</summary>
    public Geometry CylindricalUV(float vScale = 1f, float uRepeat = 1f, Vector3? axis = null)
    {
        var ax = SafeNormalize(axis ?? Vector3.UnitY, Vector3.UnitY);
        var r0 = SafeNormalize(Vector3.Cross(MathF.Abs(ax.Y) < 0.99f ? Vector3.UnitY : Vector3.UnitX, ax), Vector3.UnitX);
        var r1 = Vector3.Cross(ax, r0);
        var p = CollectionsMarshal.AsSpan(Positions);
        var idx = CollectionsMarshal.AsSpan(Indices);
        var corner = new Vector2[idx.Length];
        Span<float> u = stackalloc float[3];
        for (int t = 0; t + 2 < idx.Length; t += 3)
        {
            for (int k = 0; k < 3; k++)
            {
                var q = p[idx[t + k]];
                u[k] = MathF.Atan2(Vector3.Dot(q, r1), Vector3.Dot(q, r0)) / Tau + 0.5f;   // increases to the right seen from outside
            }
            float mx = MathF.Max(u[0], MathF.Max(u[1], u[2])), mn = MathF.Min(u[0], MathF.Min(u[1], u[2]));
            if (mx - mn > 0.5f)
            for (int k = 0; k < 3; k++)
            if (u[k] < 0.5f)
                u[k] += 1f;
            for (int k = 0; k < 3; k++)
                corner[t + k] = new Vector2(u[k] * uRepeat, -Vector3.Dot(p[idx[t + k]], ax) * vScale);
        }
        return RebuildFromCorners(null, corner);
    }

    /// <summary>Spherical (equirectangular) projection from the origin: u = longitude, v = latitude
    /// (top = 0). Seam split as in <see cref="CylindricalUV"/>.</summary>
    public Geometry SphericalUV()
    {
        var p = CollectionsMarshal.AsSpan(Positions);
        var idx = CollectionsMarshal.AsSpan(Indices);
        var corner = new Vector2[idx.Length];
        Span<float> u = stackalloc float[3];
        for (int t = 0; t + 2 < idx.Length; t += 3)
        {
            for (int k = 0; k < 3; k++)
            {
                var q = p[idx[t + k]];
                u[k] = MathF.Atan2(q.X, q.Z) / Tau + 0.5f;
            }
            float mx = MathF.Max(u[0], MathF.Max(u[1], u[2])), mn = MathF.Min(u[0], MathF.Min(u[1], u[2]));
            if (mx - mn > 0.5f)
            for (int k = 0; k < 3; k++)
            if (u[k] < 0.5f)
                u[k] += 1f;
            for (int k = 0; k < 3; k++)
            {
                var q = SafeNormalize(p[idx[t + k]], Vector3.UnitY);
                corner[t + k] = new Vector2(u[k], MathF.Acos(Math.Clamp(q.Y, -1f, 1f)) / MathF.PI);
            }
        }
        return RebuildFromCorners(null, corner);
    }

    /// <summary>Multiply UVs (repeat a texture more often).</summary>
    public Geometry ScaleUV(float u, float v)
    {
        var uv = CollectionsMarshal.AsSpan(Uvs);
        for (int i = 0; i < uv.Length; i++)
            uv[i] = new Vector2(uv[i].X * u, uv[i].Y * v);
        return this;
    }

    /// <summary>Shift UVs.</summary>
    public Geometry OffsetUV(float u, float v)
    {
        var uv = CollectionsMarshal.AsSpan(Uvs);
        for (int i = 0; i < uv.Length; i++)
            uv[i] += new Vector2(u, v);
        return this;
    }

    // ── helpers ─────────────────────────────────────────────────────────────────────────────

    internal static float Hash01(int x, int seed)
    {
        uint h = (uint)x * 0x9E3779B1u ^ (uint)seed * 0x85EBCA77u;
        h ^= h >> 15;
        h *= 0x2C1B3C6Du;
        h ^= h >> 12;
        h *= 0x297A2D39u;
        h ^= h >> 15;
        return (h & 0xFFFFFF) / 16777216f;
    }
}
