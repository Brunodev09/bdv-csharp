// [wyrdmark-ocean] Which water is where: up to four region looks (a murky fen, a boiling sea, an icy sea, river water…)
// blended per pixel over the one ocean surface, with smooth borders.
using System.Numerics;
using System.Runtime.CompilerServices;

namespace BdvEngine;

/// <summary>
/// [wyrdmark-ocean] A world-aligned grid of four region weights (0…1 each, row-major [z][x]) — how much of each of the ocean's
/// <c>OceanComponent.Regions</c> looks the water has there. The GPU filters it (bilinear, per vertex of the surface), so borders are as smooth
/// as the grid is coarse (WYRDMARK: 640² over the world disc, ~33 m texels). Weights apply in order (look 0 first, 3 last),
/// each blending the parameters reached so far towards its own; outside the grid every weight is 0 (the open-sea look).
/// The waves are not part of a look: calm water (fens, rivers, ponds) belongs in <see cref="OceanShoreMap.Openness"/>, which
/// the CPU queries and the GPU share.
/// <code>
/// var regions = new OceanRegionMap(640, 640, origin: new Vector2(-ext, -ext), cellSize: 2 * ext / 640);
/// regions.Bake((x, z) => new Vector4(fen(x, z), cinder(x, z), frost(x, z), river(x, z)));
/// ocean.RegionMap = regions;   // + ocean.Regions[0..3] = OceanRegionLook.Rotfen / Cinderwaste / Frostmark / River
/// </code>
/// </summary>
public sealed class OceanRegionMap
{
    public readonly int Width, Height;
    /// <summary>World xz of texel (0, 0)'s centre.</summary>
    public Vector2 Origin;
    public readonly float CellSize;
    /// <summary>Weights per texel, row-major [z][x] (x, y, z, w = looks 0…3).</summary>
    public readonly Vector4[] Weights;
    /// <summary>Bump after editing <see cref="Weights"/>: the GPU copy re-uploads.</summary>
    public int Version;

    public OceanRegionMap(int width, int height, Vector2 origin, float cellSize)
    {
        Width = Math.Max(2, width);
        Height = Math.Max(2, height);
        Origin = origin;
        CellSize = Math.Max(1e-3f, cellSize);
        Weights = new Vector4[Width * Height];
    }

    /// <summary>Fill every texel from a function of world (x, z) (thread-safe function: runs on the job workers).</summary>
    public void Bake(Func<float, float, Vector4> weights)
    {
        Jobs.For(Height, 4, (z0, z1) =>
        {
            for (int z = z0; z < z1; z++)
                for (int x = 0; x < Width; x++)
                    Weights[z * Width + x] = Vector4.Clamp(weights(Origin.X + x * CellSize, Origin.Y + z * CellSize), Vector4.Zero, Vector4.One);
        });
        Version++;
    }

    /// <summary>Bilinear weights at world (x, z) (what the GPU filters; zero beyond one cell outside the grid).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector4 Sample(float x, float z)
    {
        float u = (x - Origin.X) / CellSize, v = (z - Origin.Y) / CellSize;
        if (u < -1 || v < -1 || u > Width || v > Height)
            return Vector4.Zero;
        u = Math.Clamp(u, 0, Width - 1.0001f);
        v = Math.Clamp(v, 0, Height - 1.0001f);
        int i = (int)u, j = (int)v;
        float fu = u - i, fv = v - j;
        int a = j * Width + i;
        return Vector4.Lerp(Vector4.Lerp(Weights[a], Weights[a + 1], fu), Vector4.Lerp(Weights[a + Width], Weights[a + Width + 1], fu), fv);
    }
}
