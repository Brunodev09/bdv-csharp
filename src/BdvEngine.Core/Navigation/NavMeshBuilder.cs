using System.Numerics;

namespace BdvEngine;

// 2026-11-18 (the sim / view split): the grid builder is the engine core's (a simulation plans paths on it — Malleus's village
// grids); baking out of the live PhysicsWorld is BdvEngine's (Navigation/NavMeshBuilder.cs: NavMeshBake, reached as
// NavMeshBuilder.Build / GenerateLinks through a C# 14 static extension).

/// <summary>Builds a <see cref="NavMesh"/> from a walkability grid (<see cref="FromGrid"/>); the physics bake
/// (<c>NavMeshBuilder.Build</c>, <c>GenerateLinks</c>) lives with the physics in BdvEngine.</summary>
public static class NavMeshBuilder
{
    internal static bool[] Erode(bool[] src, float[] height, int nx, int nz,
                                int radiusCells, float stepHeight)
    {
        var tmp = new bool[src.Length];
        var dst = new bool[src.Length];

        for (int z = 0; z < nz; z++)
            for (int x = 0; x < nx; x++)
            {
                int centre = z * nx + x;
                bool ok = src[centre];
                for (int d = -radiusCells; d <= radiusCells && ok; d++)
                {
                    int sx = x + d;
                    ok = sx >= 0 && sx < nx
                         && src[z * nx + sx]
                         && MathF.Abs(height[z * nx + sx] - height[centre]) <= stepHeight;
                }
                tmp[centre] = ok;
            }

        for (int z = 0; z < nz; z++)
            for (int x = 0; x < nx; x++)
            {
                int centre = z * nx + x;
                bool ok = tmp[centre];
                for (int d = -radiusCells; d <= radiusCells && ok; d++)
                {
                    int sz = z + d;
                    ok = sz >= 0 && sz < nz
                         && tmp[sz * nx + x]
                         && MathF.Abs(height[sz * nx + x] - height[centre]) <= stepHeight;
                }
                dst[centre] = ok;
            }
        return dst;
    }

    internal readonly record struct Rect(int X0, int Z0, int X1, int Z1, float Y);

    /// <summary>
    /// Greedy maximal-rectangle merge: take the longest run of unclaimed same-height cells in a
    /// row, then extend it down as far as every row below matches.
    ///
    /// <para>Not the minimal decomposition — that is NP-hard for general shapes — but it is linear,
    /// deterministic, and turns a big open floor into one polygon, which is what actually matters
    /// for search cost.</para>
    /// </summary>
    internal static List<Rect> MergeRects(bool[] walkable, float[] height, int nx, int nz, float tolerance)
    {
        var used = new bool[walkable.Length];
        var rects = new List<Rect>();

        for (int z = 0; z < nz; z++)
            for (int x = 0; x < nx; x++)
            {
                int i = z * nx + x;
                if (!walkable[i] || used[i])
                    continue;

                float y = height[i];

                // Extend right while the cells stay walkable, unclaimed and at a compatible height.
                int x1 = x;
                while (x1 + 1 < nx && Match(x1 + 1, z))
                    x1++;

                // Extend down while EVERY cell of the next row matches across the full width.
                int z1 = z;
                while (z1 + 1 < nz)
                {
                    bool rowOk = true;
                    for (int cx = x; cx <= x1 && rowOk; cx++)
                        rowOk = Match(cx, z1 + 1);
                    if (!rowOk)
                        break;
                    z1++;
                }

                for (int cz = z; cz <= z1; cz++)
                    for (int cx = x; cx <= x1; cx++)
                        used[cz * nx + cx] = true;

                // Average height over the block, so a rect spanning a gentle rise sits in the middle of
                // it rather than at whichever corner happened to be sampled first.
                float sum = 0f;
                int n = 0;
                for (int cz = z; cz <= z1; cz++)
                    for (int cx = x; cx <= x1; cx++)
                    {
                        sum += height[cz * nx + cx];
                        n++;
                    }

                rects.Add(new Rect(x, z, x1, z1, sum / n));

                bool Match(int cx, int cz)
                {
                    int k = cz * nx + cx;
                    return walkable[k] && !used[k] && MathF.Abs(height[k] - y) <= tolerance;
                }
            }
        return rects;
    }


    /// <summary>
    /// Find and add jump and drop links automatically, by probing outward from every open edge of
    /// the mesh.
    ///
    /// <para>An open edge is a polygon boundary with no portal across it — the lip of a ledge, the
    /// near side of a gap, the rim of a platform. For each sample along one, this probes outward
    /// for a landing polygon and, if the air between the two ends is clear, adds a link.</para>
    ///
    /// <para><b>The clearance check is not optional.</b> Two polygons either side of a wall are
    /// exactly the geometry this looks for — near each other, unconnected — so without a ray
    /// between the ends the generator cheerfully links straight through walls, which is worse than
    /// having no links at all.</para>
    ///
    /// <para>At most one link is kept per ordered polygon pair (the shortest), or a 20m ledge
    /// facing a 20m ledge would produce a link per sample.</para>
    /// </summary>

    public static NavMesh FromGrid(bool[] walkable, int nx, int nz, Vector3 origin, float cell)
    {
        var flat = new float[walkable.Length];
        var rects = MergeRects(walkable, flat, nx, nz, 1f);
        var mesh = new NavMesh { CellSize = cell, StepHeight = 1f };
        var map = new int[nx * nz];
        Array.Fill(map, -1);
        int cells = 0;
        for (int ri = 0; ri < rects.Count; ri++)
        {
            var r = rects[ri];
            mesh.Add(new NavPoly { MinX = origin.X + r.X0 * cell, MaxX = origin.X + (r.X1 + 1) * cell, MinZ = origin.Z + r.Z0 * cell, MaxZ = origin.Z + (r.Z1 + 1) * cell, Y = origin.Y });
            for (int z = r.Z0; z <= r.Z1; z++)
            for (int x = r.X0; x <= r.X1; x++)
            {
                map[z * nx + x] = ri;
                cells++;
            }
        }
        for (int ri = 0; ri < rects.Count; ri++)
        {
            var r = rects[ri];
            if (r.X1 + 1 < nx)
            {
                int x = r.X1 + 1;
                float wx = origin.X + x * cell;
                for (int z = r.Z0; z <= r.Z1;)
                {
                    int nb = map[z * nx + x];
                    int z1 = z;
                    while (z1 + 1 <= r.Z1 && map[(z1 + 1) * nx + x] == nb)
                        z1++;
                    if (nb >= 0)
                        mesh.Link(ri, nb, new Vector3(wx, origin.Y, origin.Z + z * cell), new Vector3(wx, origin.Y, origin.Z + (z1 + 1) * cell));
                    z = z1 + 1;
                }
            }
            if (r.Z1 + 1 < nz)
            {
                int z = r.Z1 + 1;
                float wz = origin.Z + z * cell;
                for (int x = r.X0; x <= r.X1;)
                {
                    int nb = map[z * nx + x];
                    int x1 = x;
                    while (x1 + 1 <= r.X1 && map[z * nx + x1 + 1] == nb)
                        x1++;
                    if (nb >= 0)
                        mesh.Link(ri, nb, new Vector3(origin.X + x * cell, origin.Y, wz), new Vector3(origin.X + (x1 + 1) * cell, origin.Y, wz));
                    x = x1 + 1;
                }
            }
        }
        mesh.WalkableCells = cells;
        mesh.SetGrid(map, nx, nz, origin, cell);
        mesh.ComputeComponents();
        return mesh;
    }

    internal static void LinkAdjacent(NavMesh mesh, float stepHeight)
    {
        var polys = mesh.Polys;
        const float Touch = 1e-3f;

        for (int a = 0; a < polys.Count; a++)
            for (int b = a + 1; b < polys.Count; b++)
            {
                var pa = polys[a];
                var pb = polys[b];
                if (MathF.Abs(pa.Y - pb.Y) > stepHeight)
                    continue;

                // Vertical shared edge: one's right side touching the other's left.
                bool xTouch = MathF.Abs(pa.MaxX - pb.MinX) < Touch || MathF.Abs(pb.MaxX - pa.MinX) < Touch;
                if (xTouch)
                {
                    float z0 = MathF.Max(pa.MinZ, pb.MinZ), z1 = MathF.Min(pa.MaxZ, pb.MaxZ);
                    if (z1 - z0 > Touch)
                    {
                        float x = MathF.Abs(pa.MaxX - pb.MinX) < Touch ? pa.MaxX : pb.MaxX;
                        float y = (pa.Y + pb.Y) * 0.5f;
                        mesh.Link(a, b, new Vector3(x, y, z0), new Vector3(x, y, z1));
                        continue;
                    }
                }

                bool zTouch = MathF.Abs(pa.MaxZ - pb.MinZ) < Touch || MathF.Abs(pb.MaxZ - pa.MinZ) < Touch;
                if (zTouch)
                {
                    float x0 = MathF.Max(pa.MinX, pb.MinX), x1 = MathF.Min(pa.MaxX, pb.MaxX);
                    if (x1 - x0 > Touch)
                    {
                        float z = MathF.Abs(pa.MaxZ - pb.MinZ) < Touch ? pa.MaxZ : pb.MaxZ;
                        float y = (pa.Y + pb.Y) * 0.5f;
                        mesh.Link(a, b, new Vector3(x0, y, z), new Vector3(x1, y, z));
                    }
                }
            }
    }
}
