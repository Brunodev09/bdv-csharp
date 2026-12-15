using System.Numerics;

namespace BdvEngine;

public sealed partial class Geometry
{
    // ── ShapeFill ───────────────────────────────────────────────────────────────────────────

    /// <summary>A flat, triangulated <see cref="Shape"/> (with holes) in the XY plane facing +Z
    /// (three.js <c>ShapeGeometry</c>). UVs are the shape's own coordinates in metres (v flipped), so
    /// a repeating texture tiles at 1 per metre. Triangles = points + 2·holes − 2.</summary>
    public static Geometry ShapeFill(Shape shape, int curveSegments = 12) => ShapeFill(new[] { shape }, curveSegments);

    /// <summary>Several shapes in one geometry.</summary>
    public static Geometry ShapeFill(IEnumerable<Shape> shapes, int curveSegments = 12)
    {
        var g = new Geometry();
        foreach (var shape in shapes)
        {
            int offset = g.VertexCount;
            var (contour, holes) = shape.ExtractPoints(curveSegments);
            if (!ShapeUtils.IsClockWise(contour))
                contour.Reverse();
            foreach (var h in holes)
            if (ShapeUtils.IsClockWise(h))
                h.Reverse();
            var tris = ShapeUtils.TriangulateShape(contour, holes);
            var all = new List<Vector2>(contour);
            foreach (var h in holes)
                all.AddRange(h);
            foreach (var v in all)
                g.AddVertex(new Vector3(v.X, v.Y, 0), Vector3.UnitZ, new Vector2(v.X, 1 - v.Y));
            foreach (int i in tris)
                g.Indices.Add(i + offset);
        }
        return g;
    }

    // ── Extrude ─────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Extrude a <see cref="Shape"/> (with holes) along +Z from 0 to <paramref name="depth"/>, with an
    /// optional rounded bevel (three.js <c>ExtrudeGeometry</c>, same parameters and defaults). The
    /// bevel grows OUTWARD by <paramref name="bevelSize"/> and adds <paramref name="bevelThickness"/>
    /// in front of and behind the body (so the solid spans −bevelThickness .. depth+bevelThickness).
    /// <para><paramref name="extrudePath"/>: sweep along a 3D curve instead of +Z (bevel is then off,
    /// as in three.js). <paramref name="smoothAngle"/> (degrees): side walls and bevels whose faces
    /// meet below this angle are smooth-shaded, sharper corners stay crisp; the caps are always flat.
    /// three.js shades everything flat — pass 0 for that look.</para>
    /// UVs are world-scale (metres) like three's <c>WorldUVGenerator</c>.
    /// </summary>
    /// <param name="bevelSize">Default <c>bevelThickness − 0.1</c> like three.js, but never less than
    /// half the thickness (three's default goes negative for thin bevels).</param>
    public static Geometry Extrude(Shape shape, float depth = 1, int steps = 1, bool bevelEnabled = true,
                                   float bevelThickness = 0.2f, float? bevelSize = null, float bevelOffset = 0,
                                   int bevelSegments = 3, int curveSegments = 12, Curve3? extrudePath = null,
                                   float smoothAngle = 40f)
    {
        steps = Math.Max(1, steps);
        float bSize = bevelSize ?? MathF.Max(bevelThickness - 0.1f, bevelThickness * 0.5f);
        int bSegs = bevelSegments;
        Vector3[]? pathPts = null;
        FrenetFrames? frames = null;
        if (extrudePath != null)
        {
            pathPts = extrudePath.GetSpacedPoints(steps);
            frames = extrudePath.ComputeFrenetFrames(steps, false);
            bevelEnabled = false;
        }
        if (!bevelEnabled)
        {
            bSegs = 0;
            bevelThickness = 0;
            bSize = 0;
            bevelOffset = 0;
        }
        bSegs = Math.Max(0, bSegs);

        var (contour, holes) = shape.ExtractPoints(curveSegments);
        ShapeUtils.RemoveDupEndPts(contour);
        foreach (var h in holes)
            ShapeUtils.RemoveDupEndPts(h);
        holes.RemoveAll(h => h.Count < 3);
        if (contour.Count < 3)
            return new Geometry();
        // Normalise orientation: outline clockwise, holes counter-clockwise (three.js convention —
        // the bevel vectors and side-wall winding below rely on it).
        if (!ShapeUtils.IsClockWise(contour))
            contour.Reverse();
        foreach (var h in holes)
        if (ShapeUtils.IsClockWise(h))
            h.Reverse();

        var faces = ShapeUtils.TriangulateShape(contour, holes);
        var vertices = new List<Vector2>(contour);
        foreach (var h in holes)
            vertices.AddRange(h);
        int vlen = vertices.Count, flen = faces.Count / 3;

        var contourMoves = BevelVectors(contour);
        var holeMoves = holes.Select(BevelVectors).ToList();
        var vertMoves = new List<Vector2>(contourMoves);
        foreach (var hm in holeMoves)
            vertMoves.AddRange(hm);

        // Layered vertex positions ("placeholder" in three.js): bevel layers behind, the body's
        // step layers, bevel layers in front. Every layer has vlen points.
        var layers = new List<Vector3>();
        void V(float x, float y, float z) => layers.Add(new Vector3(x, y, z));
        void Layer(float z, float bs, int pathIndex)
        {
            for (int i = 0; i < vlen; i++)
            {
                var vert = vertices[i] + vertMoves[i] * bs;
                if (pathPts == null)
                    V(vert.X, vert.Y, z);
                else
                {
                    var p = pathPts[pathIndex] + frames!.Normals[pathIndex] * vert.X + frames.Binormals[pathIndex] * vert.Y;
                    layers.Add(p);
                }
            }
        }
        for (int b = 0; b < bSegs; b++)
        {
            float t = (float)b / bSegs;
            float z = bevelThickness * MathF.Cos(t * MathF.PI / 2);
            float bs = bSize * MathF.Sin(t * MathF.PI / 2) + bevelOffset;
            Layer(-z, bs, 0);
        }
        float bsBody = bSize + bevelOffset;
        Layer(0, bevelEnabled ? bsBody : 0, 0);
        for (int s = 1; s <= steps; s++)
            Layer(depth / steps * s, bevelEnabled ? bsBody : 0, s);
        for (int b = bSegs - 1; b >= 0; b--)
        {
            float t = (float)b / bSegs;
            float z = bevelThickness * MathF.Cos(t * MathF.PI / 2);
            float bs = bSize * MathF.Sin(t * MathF.PI / 2) + bevelOffset;
            Layer(depth + z, bs, steps);
        }
        int lastLayer = steps + bSegs * 2;

        // Caps: flat, their own vertices. Bottom winds reversed (faces −Z), top as triangulated (+Z).
        var caps = new Geometry();
        // side: 0 = cap (uv = xy), 1 = side wall using x for u, 2 = side wall using y for u
        void Tri(Geometry g, int a, int b, int c, int side)
        {
            Vector3 pa = layers[a], pb = layers[b], pc = layers[c];
            int i0 = g.VertexCount;
            if (side != 0)
            {
                bool useX = side == 1;
                g.AddVertex(pa, default, new Vector2(useX ? pa.X : pa.Y, pa.Z));
                g.AddVertex(pb, default, new Vector2(useX ? pb.X : pb.Y, pb.Z));
                g.AddVertex(pc, default, new Vector2(useX ? pc.X : pc.Y, pc.Z));
            }
            else
            {
                g.AddVertex(pa, default, new Vector2(pa.X, 1 - pa.Y));
                g.AddVertex(pb, default, new Vector2(pb.X, 1 - pb.Y));
                g.AddVertex(pc, default, new Vector2(pc.X, 1 - pc.Y));
            }
            g.AddTriangle(i0, i0 + 1, i0 + 2);
        }
        for (int i = 0; i < flen; i++)
            Tri(caps, faces[3 * i + 2], faces[3 * i + 1], faces[3 * i], 0);
        int topOff = vlen * lastLayer;
        for (int i = 0; i < flen; i++)
            Tri(caps, faces[3 * i] + topOff, faces[3 * i + 1] + topOff, faces[3 * i + 2] + topOff, 0);
        caps.FlatNormals().MergeVertices();

        // Side walls (and bevel rings): quads between consecutive layers, per outline.
        var sides = new Geometry();
        int layerOffset = 0;
        void Walls(int count)
        {
            for (int i = count - 1; i >= 0; i--)
            {
                int j = i, k = i - 1 < 0 ? count - 1 : i - 1;
                for (int s = 0; s < lastLayer; s++)
                {
                    int s1 = vlen * s, s2 = vlen * (s + 1);
                    int a = layerOffset + j + s1, b = layerOffset + k + s1, c = layerOffset + k + s2, d = layerOffset + j + s2;
                    // three.js WorldUVGenerator.generateSideWallUV: u runs along whichever of x/y
                    // the quad's bottom edge spans more, v along z — decided once per quad.
                    Vector3 pa = layers[a], pb = layers[b];
                    int mode = MathF.Abs(pa.Y - pb.Y) < MathF.Abs(pa.X - pb.X) ? 1 : 2;
                    Tri(sides, a, b, d, mode);
                    Tri(sides, b, c, d, mode);
                }
            }
            layerOffset += count;
        }
        Walls(contour.Count);
        foreach (var h in holes)
            Walls(h.Count);
        if (smoothAngle > 0)
            sides.ComputeNormals(smoothAngle);
        else
            sides.FlatNormals();
        sides.MergeVertices();

        // groups as three.js: the caps (material 0), then the side walls and bevels (material 1)
        int capIdx = caps.Indices.Count;
        caps.Append(sides);
        caps.AddGroup(0, capIdx, 0).AddGroup(capIdx, caps.Indices.Count - capIdx, 1);
        return caps;
    }

    /// <summary>three.js ExtrudeGeometry getBevelVec: the offset that moves each outline point one
    /// unit outward (for a clockwise outline), un-normalised at corners so they stay sharp, clamped
    /// against spikes.</summary>
    private static List<Vector2> BevelVectors(List<Vector2> pts)
    {
        var res = new List<Vector2>(pts.Count);
        int n = pts.Count;
        for (int i = 0; i < n; i++)
        {
            var inPt = pts[i];
            var inPrev = pts[(i - 1 + n) % n];
            var inNext = pts[(i + 1) % n];
            res.Add(BevelVec(inPt, inPrev, inNext));
        }
        return res;

        static Vector2 BevelVec(Vector2 inPt, Vector2 inPrev, Vector2 inNext)
        {
            float vtx, vty, shrink;
            float vpx = inPt.X - inPrev.X, vpy = inPt.Y - inPrev.Y;
            float vnx = inNext.X - inPt.X, vny = inNext.Y - inPt.Y;
            float vpLenSq = vpx * vpx + vpy * vpy;
            float collinear = vpx * vny - vpy * vnx;
            if (MathF.Abs(collinear) > 1e-10f)
            {
                float vpLen = MathF.Sqrt(vpLenSq), vnLen = MathF.Sqrt(vnx * vnx + vny * vny);
                float ppsx = inPrev.X - vpy / vpLen, ppsy = inPrev.Y + vpx / vpLen;
                float pnsx = inNext.X - vny / vnLen, pnsy = inNext.Y + vnx / vnLen;
                float sf = ((pnsx - ppsx) * vny - (pnsy - ppsy) * vnx) / (vpx * vny - vpy * vnx);
                vtx = ppsx + vpx * sf - inPt.X;
                vty = ppsy + vpy * sf - inPt.Y;
                float lsq = vtx * vtx + vty * vty;
                if (lsq <= 2)
                    return new Vector2(vtx, vty);
                shrink = MathF.Sqrt(lsq / 2);
            }
            else
            {
                bool sameDir;
                if (vpx > 1e-10f)
                    sameDir = vnx > 1e-10f;
                else if (vpx < -1e-10f)
                    sameDir = vnx < -1e-10f;
                else
                    sameDir = MathF.Sign(vpy) == MathF.Sign(vny);
                if (sameDir)
                {
                    vtx = -vpy;
                    vty = vpx;
                    shrink = MathF.Sqrt(vpLenSq);
                }
                else
                {
                    vtx = vpx;
                    vty = vpy;
                    shrink = MathF.Sqrt(vpLenSq / 2);
                }
            }
            return new Vector2(vtx / shrink, vty / shrink);
        }
    }

    // ── Tube ────────────────────────────────────────────────────────────────────────────────

    /// <summary>A tube of constant <paramref name="radius"/> swept along a curve (three.js
    /// <c>TubeGeometry</c>). Vertices: (tubular+1)(radial+1); triangles: 2·tubular·radial, plus
    /// radial per end with <paramref name="capped"/> (three.js has no caps).</summary>
    public static Geometry Tube(Curve3 path, int tubularSegments = 64, float radius = 1, int radialSegments = 8,
                                bool closed = false, bool capped = false)
        => Tube(path, tubularSegments, _ => radius, radialSegments, closed, capped);

    /// <summary>A tube whose radius varies along the curve: <paramref name="radius"/> gets the length
    /// fraction u ∈ [0,1] (tapered branches, horns, tentacles, rope fraying). Normals account for the
    /// taper.</summary>
    public static Geometry Tube(Curve3 path, int tubularSegments, Func<float, float> radius, int radialSegments = 8,
                                bool closed = false, bool capped = false)
    {
        tubularSegments = Math.Max(1, tubularSegments);
        radialSegments = Math.Max(3, radialSegments);
        var frames = path.ComputeFrenetFrames(tubularSegments, closed);
        float length = path.GetLength();
        var g = new Geometry((tubularSegments + 1) * (radialSegments + 1), tubularSegments * radialSegments * 6);
        for (int i = 0; i <= tubularSegments; i++)
        {
            int fi = (closed && i == tubularSegments) ? 0 : i;
            float u = (float)fi / tubularSegments;
            var P = path.GetPointAt(u);
            var N = frames.Normals[fi];
            var B = frames.Binormals[fi];
            var T = frames.Tangents[fi];
            float r = radius(closed && i == tubularSegments ? 1f : u);
            // dr/ds tilts the normal on a tapering tube.
            const float du = 1e-3f;
            float drds = length > 1e-6f ? (radius(MathF.Min(1, u + du)) - radius(MathF.Max(0, u - du))) / ((MathF.Min(1, u + du) - MathF.Max(0, u - du)) * length) : 0;
            for (int j = 0; j <= radialSegments; j++)
            {
                float v = (float)j / radialSegments * Tau;
                float sin = MathF.Sin(v), cos = -MathF.Cos(v);
                var radial = SafeNormalize(cos * N + sin * B, N);
                var nrm = SafeNormalize(radial - T * drds, radial);
                g.AddVertex(P + radial * r, nrm, new Vector2((float)i / tubularSegments, 1 - (float)j / radialSegments));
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
        if (capped && !closed)
        {
            Cap(0, -frames.Tangents[0], false);
            Cap(tubularSegments, frames.Tangents[tubularSegments], true);
        }
        return g;

        void Cap(int ring, Vector3 normal, bool end)
        {
            var center = path.GetPointAt(end ? 1f : 0f);
            int c = g.AddVertex(center, normal, new Vector2(0.5f, 0.5f));
            int start = g.VertexCount;
            int rs = ring * (radialSegments + 1);
            for (int j = 0; j <= radialSegments; j++)
            {
                float v = (float)j / radialSegments * Tau;
                g.AddVertex(g.Positions[rs + j], normal, new Vector2(0.5f - 0.5f * MathF.Cos(v), 0.5f + 0.5f * MathF.Sin(v)));
            }
            for (int j = 0; j < radialSegments; j++)
            {
                if (end)
                    g.AddTriangle(c, start + j + 1, start + j);
                else
                    g.AddTriangle(c, start + j, start + j + 1);
            }
        }
    }
}
