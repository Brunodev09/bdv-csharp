using System.Numerics;

namespace BdvEngine;

/// <summary>
/// Projected decals (three.js <c>DecalGeometry</c> behaviour): the part of a mesh inside an oriented box, cut out along
/// the box faces, with uvs spanning the box's front face — blood on a wall, scorch on a beam, a sigil on a body. The
/// result is a new <see cref="Geometry"/> in WORLD space that hugs the surface; add it at the origin with a
/// polygon-offset / alpha material. Native design: only the triangles the mesh's cached BVH finds inside the box are
/// clipped (three walks every triangle), output is indexed (one fan per clipped polygon).
/// <code>
/// var g = Decal.Project(wall.Mesh, wall.Node.WorldMatrix, hit.Point, Decal.Facing(hit.Normal, spin), new(0.4f, 0.4f, 0.3f));
/// w.Add(g).Material(bloodDecal);
/// </code>
/// </summary>
public static class Decal
{
    /// <summary>An orientation whose −Z looks into the surface along <paramref name="normal"/> (the box's front face lies
    /// on the surface), spun by <paramref name="spin"/> radians around it.</summary>
    public static Quaternion Facing(Vector3 normal, float spin = 0)
    {
        var q = Sdf.FromTo(Vector3.UnitZ, Vector3.Normalize(normal));
        return spin == 0 ? q : Quaternion.CreateFromAxisAngle(Vector3.Normalize(normal), spin) * q;
    }

    /// <summary>Project onto a renderable mesh placed at <paramref name="meshWorld"/>.</summary>
    /// <param name="size">Box size: x, y span the decal image, z its depth (how far it reaches over curved surfaces).</param>
    /// <param name="offset">Push the result along the surface normals (metres) to beat z-fighting without polygon offset.</param>
    /// <param name="maxAngleDegrees">Drop triangles whose normal turns further than this from the projection direction
    /// (180 = keep all, as three.js).</param>
    public static Geometry Project(Mesh mesh, in Matrix4x4 meshWorld, Vector3 position, Quaternion orientation, Vector3 size,
                                   float offset = 0, float maxAngleDegrees = 180)
    {
        var mb = Raycaster.BvhFor(mesh);
        if (mb == null)
            return new Geometry();
        var data = mesh.VertexArray;
        int st = mesh.Stride;   // the CPU copy (a span can't be captured)
        return Clip(mb.Bvh, mb.Idx, v => new Vector3(data[v * st], data[v * st + 1], data[v * st + 2]),
                    v => new Vector3(data[v * st + 3], data[v * st + 4], data[v * st + 5]), meshWorld, position, orientation, size, offset, maxAngleDegrees);
    }

    /// <summary>Project onto a <see cref="Geometry"/> placed at <paramref name="world"/>.</summary>
    public static Geometry Project(Geometry g, in Matrix4x4 world, Vector3 position, Quaternion orientation, Vector3 size,
                                   float offset = 0, float maxAngleDegrees = 180)
    {
        var bvh = new TriangleBvh(g.Positions, g.Indices);
        return Clip(bvh, g.Indices.ToArray(), v => g.Positions[v], v => g.Normals[v], world, position, orientation, size, offset, maxAngleDegrees);
    }

    private struct DV
    {
        public Vector3 P, N;
    }

    private static Geometry Clip(TriangleBvh bvh, int[] idx, Func<int, Vector3> pos, Func<int, Vector3> nrm, Matrix4x4 world,
                                 Vector3 position, Quaternion orientation, Vector3 size, float offset, float maxAngle)
    {
        var proj = Matrix4x4.CreateFromQuaternion(orientation) * Matrix4x4.CreateTranslation(position);
        Matrix4x4.Invert(proj, out var toDecal);
        Matrix4x4.Invert(world, out var toLocal);
        var normalM = Matrix4x4.Transpose(toLocal);
        var half = size * 0.5f;
        // the decal box as a local-space AABB for the BVH query
        var lmin = new Vector3(float.MaxValue);
        var lmax = new Vector3(float.MinValue);
        for (int c = 0; c < 8; c++)
        {
            var corner = new Vector3((c & 1) != 0 ? half.X : -half.X, (c & 2) != 0 ? half.Y : -half.Y, (c & 4) != 0 ? half.Z : -half.Z);
            var l = Vector3.Transform(Vector3.Transform(corner, proj), toLocal);
            lmin = Vector3.Min(lmin, l);
            lmax = Vector3.Max(lmax, l);
        }
        var cand = new List<int>();
        bvh.Query(lmin, lmax, cand);
        cand.Sort();   // deterministic output order (index-buffer order)
        var dir = Vector3.Transform(-Vector3.UnitZ, orientation);
        float cosMax = maxAngle >= 180 ? -2 : MathF.Cos(maxAngle * MathF.PI / 180);
        var outG = new Geometry();
        var poly = new List<DV>(12);
        var tmp = new List<DV>(12);
        foreach (int t in cand)
        {
            poly.Clear();
            for (int k = 0; k < 3; k++)
            {
                int v = idx[t * 3 + k];
                var wp = Vector3.Transform(pos(v), world);
                var wn = Vector3.Normalize(Vector3.TransformNormal(nrm(v), normalM));
                poly.Add(new DV { P = Vector3.Transform(wp, toDecal), N = wn });
            }
            if (maxAngle < 180)
            {
                var fn = Vector3.Cross(Vector3.Transform(poly[1].P, proj) - Vector3.Transform(poly[0].P, proj), Vector3.Transform(poly[2].P, proj) - Vector3.Transform(poly[0].P, proj));
                if (fn.LengthSquared() == 0 || Vector3.Dot(Vector3.Normalize(fn), -dir) < cosMax)
                    continue;
            }
            for (int axis = 0; axis < 3 && poly.Count >= 3; axis++)
                for (int sgn = -1; sgn <= 1 && poly.Count >= 3; sgn += 2)
                {
                    float h = axis == 0 ? half.X : axis == 1 ? half.Y : half.Z;
                    tmp.Clear();
                    for (int i = 0; i < poly.Count; i++)
                    {
                        var a = poly[i];
                        var b = poly[(i + 1) % poly.Count];
                        float da = h - sgn * Comp(a.P, axis), db = h - sgn * Comp(b.P, axis);   // ≥ 0 inside
                        if (da >= 0)
                            tmp.Add(a);
                        if ((da >= 0) != (db >= 0))
                        {
                            float s = da / (da - db);
                            tmp.Add(new DV { P = Vector3.Lerp(a.P, b.P, s), N = Vector3.Normalize(Vector3.Lerp(a.N, b.N, s)) });
                        }
                    }
                    (poly, tmp) = (tmp, poly);
                }
            if (poly.Count < 3)
                continue;
            int start = outG.VertexCount;
            foreach (var d in poly)
            {
                var wp = Vector3.Transform(d.P, proj) + d.N * offset;
                outG.AddVertex(wp, d.N, new Vector2(d.P.X / size.X + 0.5f, 0.5f - d.P.Y / size.Y));
            }
            for (int i = 1; i + 1 < poly.Count; i++)
                outG.AddTriangle(start, start + i, start + i + 1);
        }
        return outG;

        static float Comp(Vector3 v, int a) => a == 0 ? v.X : a == 1 ? v.Y : v.Z;
    }
}
