using System.Numerics;

namespace BdvEngine;

// three.js-parity generators. Each is a direct port of the three.js class of the same name (r160+):
// identical parameters, defaults, vertex order, vertex and triangle counts. Only V is flipped
// (v = 1 - v_three) because the engine samples row 0 of an image at v = 0 (glTF convention).
public sealed partial class Geometry
{
    private const float Tau = MathF.PI * 2f;

    // ── Box ─────────────────────────────────────────────────────────────────────────────────

    /// <summary>Axis-aligned box centred on the origin (three.js <c>BoxGeometry</c>). Each face has its
    /// own vertices (hard edges) and a full 0..1 UV square.
    /// Vertices: 2·((sw+1)(sh+1) + (sw+1)(sd+1) + (sd+1)(sh+1)); triangles: 4·(sw·sh + sw·sd + sd·sh).</summary>
    public static Geometry Box(float width = 1, float height = 1, float depth = 1,
                               int widthSegments = 1, int heightSegments = 1, int depthSegments = 1)
    {
        widthSegments = Math.Max(1, widthSegments);
        heightSegments = Math.Max(1, heightSegments);
        depthSegments = Math.Max(1, depthSegments);
        var g = new Geometry();
        // u, v, w are axis indices (0=x,1=y,2=z), exactly like three's buildPlane('z','y','x', ...).
        // one group per face, material index 0..5 (+x −x +y −y +z −z), as three.js
        int s0 = g.Indices.Count;
        BuildPlane(g, 2, 1, 0, -1, -1, depth, height, width, depthSegments, heightSegments);    // +x
        g.AddGroup(s0, g.Indices.Count - s0, 0);
        s0 = g.Indices.Count;
        BuildPlane(g, 2, 1, 0, 1, -1, depth, height, -width, depthSegments, heightSegments);    // -x
        g.AddGroup(s0, g.Indices.Count - s0, 1);
        s0 = g.Indices.Count;
        BuildPlane(g, 0, 2, 1, 1, 1, width, depth, height, widthSegments, depthSegments);       // +y
        g.AddGroup(s0, g.Indices.Count - s0, 2);
        s0 = g.Indices.Count;
        BuildPlane(g, 0, 2, 1, 1, -1, width, depth, -height, widthSegments, depthSegments);     // -y
        g.AddGroup(s0, g.Indices.Count - s0, 3);
        s0 = g.Indices.Count;
        BuildPlane(g, 0, 1, 2, 1, -1, width, height, depth, widthSegments, heightSegments);     // +z
        g.AddGroup(s0, g.Indices.Count - s0, 4);
        s0 = g.Indices.Count;
        BuildPlane(g, 0, 1, 2, -1, -1, width, height, -depth, widthSegments, heightSegments);   // -z
        g.AddGroup(s0, g.Indices.Count - s0, 5);
        return g;
    }

    private static void BuildPlane(Geometry g, int u, int v, int w, float udir, float vdir,
                                   float width, float height, float depth, int gridX, int gridY)
    {
        float segW = width / gridX, segH = height / gridY;
        float wh = width / 2, hh = height / 2, dh = depth / 2;
        int gx1 = gridX + 1, gy1 = gridY + 1;
        int start = g.VertexCount;
        Span<float> vec = stackalloc float[3];
        for (int iy = 0; iy < gy1; iy++)
        {
            float y = iy * segH - hh;
            for (int ix = 0; ix < gx1; ix++)
            {
                float x = ix * segW - wh;
                vec[u] = x * udir;
                vec[v] = y * vdir;
                vec[w] = dh;
                var pos = new Vector3(vec[0], vec[1], vec[2]);
                vec[u] = 0;
                vec[v] = 0;
                vec[w] = depth > 0 ? 1 : -1;
                var nrm = new Vector3(vec[0], vec[1], vec[2]);
                g.AddVertex(pos, nrm, new Vector2((float)ix / gridX, (float)iy / gridY));
            }
        }
        for (int iy = 0; iy < gridY; iy++)
            for (int ix = 0; ix < gridX; ix++)
            {
                int a = start + ix + gx1 * iy;
                int b = start + ix + gx1 * (iy + 1);
                int c = start + ix + 1 + gx1 * (iy + 1);
                int d = start + ix + 1 + gx1 * iy;
                g.AddTriangle(a, b, d);
                g.AddTriangle(b, c, d);
            }
    }

    /// <summary>
    /// Box with rounded edges and corners (three.js addon <c>RoundedBoxGeometry</c> parameters, but
    /// indexed and smooth). <paramref name="segments"/> is the number of steps around each 90° edge
    /// arc per face (three.js semantics); <paramref name="radius"/> is clamped to half the smallest
    /// side. Every face keeps a full 0..1 UV square, so box-style textures (crates) still map.
    /// Vertices: 6·(2·segments+2)²; triangles: 12·(2·segments+1)².
    /// </summary>
    public static Geometry RoundedBox(float width = 1, float height = 1, float depth = 1, float radius = 0.1f, int segments = 2)
    {
        segments = Math.Max(1, segments);
        radius = MathF.Max(0f, MathF.Min(radius, MathF.Min(width, MathF.Min(height, depth)) * 0.5f));
        int n = segments * 2 + 1;     // grid segments per face edge
        var g = Box(1, 1, 1, n, n, n);
        if (radius <= 0f)
            return g.Scale(width, height, depth);

        var half = new Vector3(width, height, depth) * 0.5f;
        var inner = half - new Vector3(radius);
        // Face grids come out uniform in [-0.5, 0.5]. Remap each coordinate so the rounded zone gets
        // `segments` steps evenly spaced in ANGLE (x = inner + r·tan θ, θ up to 45° on each face —
        // the neighbouring face covers the other 45°) and the flat middle is one segment.
        var p = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(g.Positions);
        var nrm = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(g.Normals);
        var uvs = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(g.Uvs);
        for (int i = 0; i < p.Length; i++)
        {
            // UVs follow the remapped (unrolled) surface coordinate, so each face's 0..1 spans its
            // flat part plus its half of the rounded edges, uniformly — not the uniform grid.
            var fn = nrm[i];
            int ua = MathF.Abs(fn.X) > 0.5f ? 2 : 0;           // ±x faces: u runs along z; others along x
            int va = MathF.Abs(fn.Y) > 0.5f ? 2 : 1;           // ±y faces: v runs along z; others along y
            uvs[i] = new Vector2(0.5f + Remap(uvs[i].X - 0.5f, Axis(inner, ua), radius, segments, n) / (2 * Axis(half, ua)),
                                 0.5f + Remap(uvs[i].Y - 0.5f, Axis(inner, va), radius, segments, n) / (2 * Axis(half, va)));

            var q = new Vector3(Remap(p[i].X, inner.X, radius, segments, n),
                                Remap(p[i].Y, inner.Y, radius, segments, n),
                                Remap(p[i].Z, inner.Z, radius, segments, n));
            // the face's own axis sits exactly on the surface: |q| = half on that axis
            var c = Vector3.Clamp(q, -inner, inner);
            var d = q - c;
            var dn = SafeNormalize(d, nrm[i]);
            p[i] = c + dn * radius;
            nrm[i] = dn;
        }
        return g;

        static float Axis(Vector3 v, int a) => a == 0 ? v.X : a == 1 ? v.Y : v.Z;

        static float Remap(float t, float innerHalf, float r, int seg, int n)
        {
            // t is k/n - 0.5 for k = 0..n; k in [0, seg] is the low rounded zone, [seg+1, n] the high one.
            int k = (int)MathF.Round((t + 0.5f) * n);
            float s = MathF.Sign(t);
            if (k == 0 || k == n)
                return s * (innerHalf + r);          // on this face's own plane
            int j = k <= seg ? seg - k : k - (seg + 1);                // 0 at the flat edge, seg at the outer edge
            float theta = j / (float)seg * (MathF.PI / 4f);
            return s * (innerHalf + r * MathF.Tan(theta));
        }
    }

    // ── Plane / Circle / Ring ───────────────────────────────────────────────────────────────

    /// <summary>Flat rectangle in the XY plane facing +Z (three.js <c>PlaneGeometry</c>). For a floor,
    /// <c>.RotateX(-MathF.PI / 2)</c> — or use <see cref="Ground"/>.
    /// Vertices: (sx+1)(sy+1); triangles: 2·sx·sy.</summary>
    public static Geometry Plane(float width = 1, float height = 1, int widthSegments = 1, int heightSegments = 1)
    {
        int gx = Math.Max(1, widthSegments), gy = Math.Max(1, heightSegments);
        int gx1 = gx + 1, gy1 = gy + 1;
        float sw = width / gx, sh = height / gy;
        var g = new Geometry(gx1 * gy1, gx * gy * 6);
        for (int iy = 0; iy < gy1; iy++)
        {
            float y = iy * sh - height / 2;
            for (int ix = 0; ix < gx1; ix++)
            {
                float x = ix * sw - width / 2;
                g.AddVertex(new Vector3(x, -y, 0), Vector3.UnitZ, new Vector2((float)ix / gx, (float)iy / gy));
            }
        }
        for (int iy = 0; iy < gy; iy++)
            for (int ix = 0; ix < gx; ix++)
            {
                int a = ix + gx1 * iy, b = ix + gx1 * (iy + 1), c = ix + 1 + gx1 * (iy + 1), d = ix + 1 + gx1 * iy;
                g.AddTriangle(a, b, d);
                g.AddTriangle(b, c, d);
            }
        return g;
    }

    /// <summary>A floor: <see cref="Plane"/> rotated to lie in XZ facing +Y. UV v runs toward −Z, so
    /// a texture reads upright when viewed from +Z looking forward.</summary>
    public static Geometry Ground(float width = 1, float depth = 1, int widthSegments = 1, int depthSegments = 1)
        => Plane(width, depth, widthSegments, depthSegments).RotateX(-MathF.PI / 2);

    /// <summary>Filled disc (or pie slice) in XY facing +Z (three.js <c>CircleGeometry</c>).
    /// Vertices: segments+2; triangles: segments.</summary>
    public static Geometry Circle(float radius = 1, int segments = 32, float thetaStart = 0, float thetaLength = Tau)
    {
        segments = Math.Max(3, segments);
        var g = new Geometry(segments + 2, segments * 3);
        g.AddVertex(Vector3.Zero, Vector3.UnitZ, new Vector2(0.5f, 0.5f));
        for (int s = 0; s <= segments; s++)
        {
            float seg = thetaStart + (float)s / segments * thetaLength;
            var v = new Vector3(radius * MathF.Cos(seg), radius * MathF.Sin(seg), 0);
            g.AddVertex(v, Vector3.UnitZ, new Vector2((v.X / radius + 1) / 2, 1 - (v.Y / radius + 1) / 2));
        }
        for (int i = 1; i <= segments; i++)
            g.AddTriangle(i, i + 1, 0);
        return g;
    }

    /// <summary>Flat annulus in XY facing +Z (three.js <c>RingGeometry</c>).
    /// Vertices: (phiSegments+1)(thetaSegments+1); triangles: 2·thetaSegments·phiSegments.</summary>
    public static Geometry Ring(float innerRadius = 0.5f, float outerRadius = 1, int thetaSegments = 32, int phiSegments = 1,
                                float thetaStart = 0, float thetaLength = Tau)
    {
        thetaSegments = Math.Max(3, thetaSegments);
        phiSegments = Math.Max(1, phiSegments);
        var g = new Geometry();
        float radius = innerRadius, step = (outerRadius - innerRadius) / phiSegments;
        for (int j = 0; j <= phiSegments; j++)
        {
            for (int i = 0; i <= thetaSegments; i++)
            {
                float seg = thetaStart + (float)i / thetaSegments * thetaLength;
                var v = new Vector3(radius * MathF.Cos(seg), radius * MathF.Sin(seg), 0);
                g.AddVertex(v, Vector3.UnitZ, new Vector2((v.X / outerRadius + 1) / 2, 1 - (v.Y / outerRadius + 1) / 2));
            }
            radius += step;
        }
        for (int j = 0; j < phiSegments; j++)
        {
            int level = j * (thetaSegments + 1);
            for (int i = 0; i < thetaSegments; i++)
            {
                int s = i + level;
                int a = s, b = s + thetaSegments + 1, c = s + thetaSegments + 2, d = s + 1;
                g.AddTriangle(a, b, d);
                g.AddTriangle(b, c, d);
            }
        }
        return g;
    }

    // ── Sphere ──────────────────────────────────────────────────────────────────────────────

    /// <summary>UV sphere (three.js <c>SphereGeometry</c>; note three's default radius is 1, i.e. 2 m
    /// across). Partial spheres via phi (around Y) and theta (from the top).
    /// Vertices: (w+1)(h+1); triangles: 2·w·(h−1) for a full sphere (pole rows are single triangles).</summary>
    public static Geometry Sphere(float radius = 1, int widthSegments = 32, int heightSegments = 16,
                                  float phiStart = 0, float phiLength = Tau, float thetaStart = 0, float thetaLength = MathF.PI)
    {
        widthSegments = Math.Max(3, widthSegments);
        heightSegments = Math.Max(2, heightSegments);
        float thetaEnd = MathF.Min(thetaStart + thetaLength, MathF.PI);
        var g = new Geometry((widthSegments + 1) * (heightSegments + 1), widthSegments * heightSegments * 6);
        var grid = new int[heightSegments + 1, widthSegments + 1];
        int index = 0;
        for (int iy = 0; iy <= heightSegments; iy++)
        {
            float v = (float)iy / heightSegments;
            float uOffset = 0;
            if (iy == 0 && thetaStart == 0)
                uOffset = 0.5f / widthSegments;
            else if (iy == heightSegments && thetaEnd >= MathF.PI)
                uOffset = -0.5f / widthSegments;
            for (int ix = 0; ix <= widthSegments; ix++)
            {
                float u = (float)ix / widthSegments;
                float phi = phiStart + u * phiLength, theta = thetaStart + v * thetaLength;
                var p = new Vector3(-radius * MathF.Cos(phi) * MathF.Sin(theta),
                                    radius * MathF.Cos(theta),
                                    radius * MathF.Sin(phi) * MathF.Sin(theta));
                g.AddVertex(p, SafeNormalize(p, Vector3.UnitY), new Vector2(u + uOffset, v));
                grid[iy, ix] = index++;
            }
        }
        for (int iy = 0; iy < heightSegments; iy++)
            for (int ix = 0; ix < widthSegments; ix++)
            {
                int a = grid[iy, ix + 1], b = grid[iy, ix], c = grid[iy + 1, ix], d = grid[iy + 1, ix + 1];
                if (iy != 0 || thetaStart > 0)
                    g.AddTriangle(a, b, d);
                if (iy != heightSegments - 1 || thetaEnd < MathF.PI)
                    g.AddTriangle(b, c, d);
            }
        return g;
    }

    // ── Polyhedra ───────────────────────────────────────────────────────────────────────────

    /// <summary>Generic polyhedron projected onto a sphere (three.js <c>PolyhedronGeometry</c>):
    /// <paramref name="vertices"/> are xyz triples, <paramref name="indices"/> CCW faces. Each face
    /// splits into (detail+1)² triangles; detail 0 is faceted (flat normals), detail &gt; 0 smooth
    /// (normal = direction from the centre). Non-indexed, like three: vertices = 3 × triangles.</summary>
    public static Geometry Polyhedron(float[] vertices, int[] indices, float radius = 1, int detail = 0)
    {
        detail = Math.Max(0, detail);
        var pts = new List<Vector3>();
        Vector3 V(int i) => new(vertices[i * 3], vertices[i * 3 + 1], vertices[i * 3 + 2]);
        for (int i = 0; i + 2 < indices.Length; i += 3)
            SubdivideFace(V(indices[i]), V(indices[i + 1]), V(indices[i + 2]), detail, pts);

        var g = new Geometry(pts.Count, pts.Count);
        for (int i = 0; i < pts.Count; i++)
        {
            var p = Vector3.Normalize(pts[i]) * radius;
            g.AddVertex(p, Vector3.Normalize(p), default);
            g.Indices.Add(i);
        }
        // Spherical UVs with three's seam corrections.
        var uv = new Vector2[pts.Count];
        for (int i = 0; i < pts.Count; i++)
        {
            var p = g.Positions[i];
            uv[i] = new Vector2(Azimuth(p) / 2 / MathF.PI + 0.5f, Inclination(p) / MathF.PI + 0.5f);
        }
        for (int i = 0; i + 2 < pts.Count; i += 3)
        {
            var centroid = (g.Positions[i] + g.Positions[i + 1] + g.Positions[i + 2]) / 3f;
            float azi = Azimuth(centroid);
            for (int k = 0; k < 3; k++)
            {
                var p = g.Positions[i + k];
                if (azi < 0 && uv[i + k].X == 1)
                    uv[i + k].X -= 1;
                if (p.X == 0 && p.Z == 0)
                    uv[i + k].X = azi / 2 / MathF.PI + 0.5f;
            }
            float mx = MathF.Max(uv[i].X, MathF.Max(uv[i + 1].X, uv[i + 2].X));
            float mn = MathF.Min(uv[i].X, MathF.Min(uv[i + 1].X, uv[i + 2].X));
            if (mx > 0.9f && mn < 0.1f)
                for (int k = 0; k < 3; k++)
                if (uv[i + k].X < 0.2f)
                    uv[i + k].X += 1;
        }
        // three stores (u, 1 − v) with v = inclination/π + 0.5; the engine's flipped V is that v itself.
        for (int i = 0; i < pts.Count; i++)
            g.Uvs[i] = uv[i];
        if (detail == 0)
            g.FlatNormals();
        return g;

        static float Azimuth(Vector3 v) => MathF.Atan2(v.Z, -v.X);
        static float Inclination(Vector3 v) => MathF.Atan2(-v.Y, MathF.Sqrt(v.X * v.X + v.Z * v.Z));
    }

    private static void SubdivideFace(Vector3 a, Vector3 b, Vector3 c, int detail, List<Vector3> outPts)
    {
        int cols = detail + 1;
        var v = new Vector3[cols + 1][];
        for (int i = 0; i <= cols; i++)
        {
            var aj = Vector3.Lerp(a, c, (float)i / cols);
            var bj = Vector3.Lerp(b, c, (float)i / cols);
            int rows = cols - i;
            v[i] = new Vector3[rows + 1];
            for (int j = 0; j <= rows; j++)
                v[i][j] = (j == 0 && i == cols) ? aj : Vector3.Lerp(aj, bj, (float)j / rows);
        }
        for (int i = 0; i < cols; i++)
            for (int j = 0; j < 2 * (cols - i) - 1; j++)
            {
                int k = j / 2;
                if (j % 2 == 0)
                {
                    outPts.Add(v[i][k + 1]);
                    outPts.Add(v[i + 1][k]);
                    outPts.Add(v[i][k]);
                }
                else
                {
                    outPts.Add(v[i][k + 1]);
                    outPts.Add(v[i + 1][k + 1]);
                    outPts.Add(v[i + 1][k]);
                }
            }
    }

    private static readonly float Phi = (1f + MathF.Sqrt(5f)) / 2f;

    /// <summary>20-sided (three.js <c>IcosahedronGeometry</c>). detail ≥ 2 makes a good "icosphere";
    /// triangles = 20·(detail+1)².</summary>
    public static Geometry Icosahedron(float radius = 1, int detail = 0)
    {
        float t = Phi;
        float[] v = { -1, t, 0, 1, t, 0, -1, -t, 0, 1, -t, 0, 0, -1, t, 0, 1, t, 0, -1, -t, 0, 1, -t, t, 0, -1, t, 0, 1, -t, 0, -1, -t, 0, 1 };
        int[] i = { 0, 11, 5, 0, 5, 1, 0, 1, 7, 0, 7, 10, 0, 10, 11, 1, 5, 9, 5, 11, 4, 11, 10, 2, 10, 7, 6, 7, 1, 8,
                    3, 9, 4, 3, 4, 2, 3, 2, 6, 3, 6, 8, 3, 8, 9, 4, 9, 5, 2, 4, 11, 6, 2, 10, 8, 6, 7, 9, 8, 1 };
        return Polyhedron(v, i, radius, detail);
    }

    /// <summary>8-sided (three.js <c>OctahedronGeometry</c>); triangles = 8·(detail+1)².</summary>
    public static Geometry Octahedron(float radius = 1, int detail = 0)
    {
        float[] v = { 1, 0, 0, -1, 0, 0, 0, 1, 0, 0, -1, 0, 0, 0, 1, 0, 0, -1 };
        int[] i = { 0, 2, 4, 0, 4, 3, 0, 3, 5, 0, 5, 2, 1, 2, 5, 1, 5, 3, 1, 3, 4, 1, 4, 2 };
        return Polyhedron(v, i, radius, detail);
    }

    /// <summary>4-sided (three.js <c>TetrahedronGeometry</c>); triangles = 4·(detail+1)².</summary>
    public static Geometry Tetrahedron(float radius = 1, int detail = 0)
    {
        float[] v = { 1, 1, 1, -1, -1, 1, -1, 1, -1, 1, -1, -1 };
        int[] i = { 2, 1, 0, 0, 3, 2, 1, 3, 0, 2, 3, 1 };
        return Polyhedron(v, i, radius, detail);
    }

    /// <summary>12 pentagons (three.js <c>DodecahedronGeometry</c>); triangles = 36·(detail+1)².</summary>
    public static Geometry Dodecahedron(float radius = 1, int detail = 0)
    {
        float t = Phi, r = 1 / t;
        float[] v =
        {
            -1, -1, -1, -1, -1, 1, -1, 1, -1, -1, 1, 1, 1, -1, -1, 1, -1, 1, 1, 1, -1, 1, 1, 1,
            0, -r, -t, 0, -r, t, 0, r, -t, 0, r, t,
            -r, -t, 0, -r, t, 0, r, -t, 0, r, t, 0,
            -t, 0, -r, t, 0, -r, -t, 0, r, t, 0, r,
        };
        int[] i =
        {
            3, 11, 7, 3, 7, 15, 3, 15, 13, 7, 19, 17, 7, 17, 6, 7, 6, 15, 17, 4, 8, 17, 8, 10, 17, 10, 6, 8, 0, 16, 8, 16, 2, 8, 2, 10,
            0, 12, 1, 0, 1, 18, 0, 18, 16, 6, 10, 2, 6, 2, 13, 6, 13, 15, 2, 16, 18, 2, 18, 3, 2, 3, 13, 18, 1, 9, 18, 9, 11, 18, 11, 3,
            4, 14, 12, 4, 12, 0, 4, 0, 8, 11, 9, 5, 11, 5, 19, 11, 19, 7, 19, 5, 14, 19, 14, 4, 19, 4, 17, 1, 12, 14, 1, 14, 5, 1, 5, 9,
        };
        return Polyhedron(v, i, radius, detail);
    }

    // ── Cylinder / Cone / Capsule ───────────────────────────────────────────────────────────

    /// <summary>Cylinder or frustum along Y, centred on the origin (three.js <c>CylinderGeometry</c>).
    /// A zero radius drops that cap and its degenerate triangles.
    /// Vertices: (r+1)(h+1) + per cap (2r+1); triangles: 2·r·h (minus r per zero-radius end) + r per cap.</summary>
    public static Geometry Cylinder(float radiusTop = 1, float radiusBottom = 1, float height = 1, int radialSegments = 32,
                                    int heightSegments = 1, bool openEnded = false, float thetaStart = 0, float thetaLength = Tau)
    {
        radialSegments = Math.Max(3, radialSegments);
        heightSegments = Math.Max(1, heightSegments);
        var g = new Geometry();
        float halfHeight = height / 2;
        var grid = new int[heightSegments + 1, radialSegments + 1];
        float slope = (radiusBottom - radiusTop) / height;
        for (int y = 0; y <= heightSegments; y++)
        {
            float v = (float)y / heightSegments;
            float radius = v * (radiusBottom - radiusTop) + radiusTop;
            for (int x = 0; x <= radialSegments; x++)
            {
                float u = (float)x / radialSegments;
                float theta = u * thetaLength + thetaStart;
                float s = MathF.Sin(theta), c = MathF.Cos(theta);
                grid[y, x] = g.AddVertex(new Vector3(radius * s, -v * height + halfHeight, radius * c),
                                         Vector3.Normalize(new Vector3(s, slope, c)), new Vector2(u, v));
            }
        }
        for (int x = 0; x < radialSegments; x++)
            for (int y = 0; y < heightSegments; y++)
            {
                int a = grid[y, x], b = grid[y + 1, x], c = grid[y + 1, x + 1], d = grid[y, x + 1];
                if (radiusTop > 0 || y != 0)
                    g.AddTriangle(a, b, d);
                if (radiusBottom > 0 || y != heightSegments - 1)
                    g.AddTriangle(b, c, d);
            }
        g.AddGroup(0, g.Indices.Count, 0);   // groups as three.js: torso 0, top cap 1, bottom cap 2
        if (!openEnded)
        {
            int c0 = g.Indices.Count;
            if (radiusTop > 0)
            {
                Cap(true, radiusTop);
                g.AddGroup(c0, g.Indices.Count - c0, 1);
                c0 = g.Indices.Count;
            }
            if (radiusBottom > 0)
            {
                Cap(false, radiusBottom);
                g.AddGroup(c0, g.Indices.Count - c0, 2);
            }
        }
        return g;

        void Cap(bool top, float radius)
        {
            float sign = top ? 1 : -1;
            int centerStart = g.VertexCount;
            for (int x = 1; x <= radialSegments; x++)
                g.AddVertex(new Vector3(0, halfHeight * sign, 0), new Vector3(0, sign, 0), new Vector2(0.5f, 0.5f));
            int centerEnd = g.VertexCount;
            for (int x = 0; x <= radialSegments; x++)
            {
                float u = (float)x / radialSegments;
                float theta = u * thetaLength + thetaStart;
                float c = MathF.Cos(theta), s = MathF.Sin(theta);
                g.AddVertex(new Vector3(radius * s, halfHeight * sign, radius * c), new Vector3(0, sign, 0),
                            new Vector2(c * 0.5f + 0.5f, 1 - (s * 0.5f * sign + 0.5f)));
            }
            for (int x = 0; x < radialSegments; x++)
            {
                int c = centerStart + x, i = centerEnd + x;
                if (top)
                    g.AddTriangle(i, i + 1, c);
                else
                    g.AddTriangle(i + 1, i, c);
            }
        }
    }

    /// <summary>Cone along Y with its base at −height/2 (three.js <c>ConeGeometry</c> = a cylinder with
    /// a zero top radius).</summary>
    public static Geometry Cone(float radius = 1, float height = 1, int radialSegments = 32, int heightSegments = 1,
                                bool openEnded = false, float thetaStart = 0, float thetaLength = Tau)
        => Cylinder(0, radius, height, radialSegments, heightSegments, openEnded, thetaStart, thetaLength);

    /// <summary>Pill along Y: a cylinder of <paramref name="length"/> with hemispherical ends, total
    /// height length + 2·radius (three.js r150 <c>CapsuleGeometry</c>, built as a lathe).
    /// Vertices: (radialSegments+1)(4·capSegments+2); triangles: 2·radialSegments·(4·capSegments+1).</summary>
    public static Geometry Capsule(float radius = 1, float length = 1, int capSegments = 4, int radialSegments = 8)
    {
        var path = new Path2D();
        path.AbsArc(0, -length / 2, radius, MathF.PI * 1.5f, 0);
        path.AbsArc(0, length / 2, radius, 0, MathF.PI * 0.5f);
        return Lathe(path.GetPoints(Math.Max(1, capSegments)), Math.Max(3, radialSegments));
    }

    // ── Torus / TorusKnot ───────────────────────────────────────────────────────────────────

    /// <summary>Donut in the XY plane around Z (three.js <c>TorusGeometry</c>): ring radius
    /// <paramref name="radius"/>, tube radius <paramref name="tube"/>. Lay it flat with
    /// <c>.RotateX(MathF.PI / 2)</c>. Vertices: (radial+1)(tubular+1); triangles: 2·radial·tubular.</summary>
    public static Geometry Torus(float radius = 1, float tube = 0.4f, int radialSegments = 12, int tubularSegments = 48, float arc = Tau)
    {
        radialSegments = Math.Max(3, radialSegments);
        tubularSegments = Math.Max(3, tubularSegments);
        var g = new Geometry((radialSegments + 1) * (tubularSegments + 1), radialSegments * tubularSegments * 6);
        for (int j = 0; j <= radialSegments; j++)
            for (int i = 0; i <= tubularSegments; i++)
            {
                float u = (float)i / tubularSegments * arc;
                float v = (float)j / radialSegments * Tau;
                var p = new Vector3((radius + tube * MathF.Cos(v)) * MathF.Cos(u),
                                    (radius + tube * MathF.Cos(v)) * MathF.Sin(u),
                                    tube * MathF.Sin(v));
                var center = new Vector3(radius * MathF.Cos(u), radius * MathF.Sin(u), 0);
                g.AddVertex(p, SafeNormalize(p - center, Vector3.UnitZ),
                            new Vector2((float)i / tubularSegments, 1 - (float)j / radialSegments));
            }
        for (int j = 1; j <= radialSegments; j++)
            for (int i = 1; i <= tubularSegments; i++)
            {
                int a = (tubularSegments + 1) * j + i - 1;
                int b = (tubularSegments + 1) * (j - 1) + i - 1;
                int c = (tubularSegments + 1) * (j - 1) + i;
                int d = (tubularSegments + 1) * j + i;
                g.AddTriangle(a, b, d);
                g.AddTriangle(b, c, d);
            }
        return g;
    }

    /// <summary>(p,q) torus knot (three.js <c>TorusKnotGeometry</c>).
    /// Vertices: (tubular+1)(radial+1); triangles: 2·tubular·radial.</summary>
    public static Geometry TorusKnot(float radius = 1, float tube = 0.4f, int tubularSegments = 64, int radialSegments = 8, int p = 2, int q = 3)
    {
        tubularSegments = Math.Max(3, tubularSegments);
        radialSegments = Math.Max(3, radialSegments);
        var g = new Geometry((tubularSegments + 1) * (radialSegments + 1), tubularSegments * radialSegments * 6);
        for (int i = 0; i <= tubularSegments; i++)
        {
            float u = (float)i / tubularSegments * p * Tau;
            var p1 = KnotPoint(u, p, q, radius);
            var p2 = KnotPoint(u + 0.01f, p, q, radius);
            var T = p2 - p1;
            var N = p2 + p1;
            var B = Vector3.Cross(T, N);
            N = Vector3.Cross(B, T);
            B = Vector3.Normalize(B);
            N = Vector3.Normalize(N);
            for (int j = 0; j <= radialSegments; j++)
            {
                float v = (float)j / radialSegments * Tau;
                float cx = -tube * MathF.Cos(v), cy = tube * MathF.Sin(v);
                var pos = p1 + cx * N + cy * B;
                g.AddVertex(pos, SafeNormalize(pos - p1, N), new Vector2((float)i / tubularSegments, 1 - (float)j / radialSegments));
            }
        }
        for (int j = 1; j <= tubularSegments; j++)
            for (int i = 1; i <= radialSegments; i++)
            {
                int a = (radialSegments + 1) * (j - 1) + (i - 1);
                int b = (radialSegments + 1) * j + (i - 1);
                int c = (radialSegments + 1) * j + i;
                int d = (radialSegments + 1) * (j - 1) + i;
                g.AddTriangle(a, b, d);
                g.AddTriangle(b, c, d);
            }
        return g;

        static Vector3 KnotPoint(float u, int p, int q, float radius)
        {
            float cu = MathF.Cos(u), su = MathF.Sin(u), quOverP = (float)q / p * u, cs = MathF.Cos(quOverP);
            return new Vector3(radius * (2 + cs) * 0.5f * cu, radius * (2 + cs) * su * 0.5f, radius * MathF.Sin(quOverP) * 0.5f);
        }
    }

    // ── Lathe ───────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Revolve a 2D profile around the Y axis (three.js <c>LatheGeometry</c>): each point is
    /// (radius, height). Order the points BOTTOM to TOP for outward-facing surfaces (a cup's inner
    /// wall then comes back down, which faces inward — correct). Normals follow the profile, averaged
    /// at interior points. Vertices: (segments+1)·points; triangles: 2·segments·(points−1).
    /// </summary>
    public static Geometry Lathe(IReadOnlyList<Vector2> points, int segments = 12, float phiStart = 0, float phiLength = Tau)
    {
        if (points.Count < 2)
            throw new ArgumentException("Lathe needs at least 2 profile points.");
        segments = Math.Max(1, segments);
        phiLength = Math.Clamp(phiLength, 0, Tau);
        int n = points.Count;
        var init = new Vector2[n];
        Vector2 prev = default;
        for (int j = 0; j < n; j++)
        {
            if (j == 0)
            {
                var d = points[1] - points[0];
                prev = new Vector2(d.Y, -d.X);
                init[j] = SafeNormalize2(prev);
            }
            else if (j == n - 1)
                init[j] = SafeNormalize2(prev);
            else
            {
                var d = points[j + 1] - points[j];
                var cur = new Vector2(d.Y, -d.X);
                init[j] = SafeNormalize2(SafeNormalize2(cur) + SafeNormalize2(prev));
                prev = cur;
            }
        }
        var g = new Geometry((segments + 1) * n, segments * (n - 1) * 6);
        for (int i = 0; i <= segments; i++)
        {
            float phi = phiStart + (float)i / segments * phiLength;
            float s = MathF.Sin(phi), c = MathF.Cos(phi);
            for (int j = 0; j < n; j++)
            {
                var pt = points[j];
                g.AddVertex(new Vector3(pt.X * s, pt.Y, pt.X * c),
                            SafeNormalize(new Vector3(init[j].X * s, init[j].Y, init[j].X * c), Vector3.UnitY),
                            new Vector2((float)i / segments, 1 - (float)j / (n - 1)));
            }
        }
        for (int i = 0; i < segments; i++)
            for (int j = 0; j < n - 1; j++)
            {
                int b0 = j + i * n;
                int a = b0, b = b0 + n, c = b0 + n + 1, d = b0 + 1;
                g.AddTriangle(a, b, d);
                g.AddTriangle(c, d, b);
            }
        return g;

        static Vector2 SafeNormalize2(Vector2 v)
        {
            float l = v.Length();
            return l > 1e-12f ? v / l : new Vector2(1, 0);
        }
    }
}
