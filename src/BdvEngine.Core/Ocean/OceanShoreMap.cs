// [wyrdmark-ocean] Where waves live: water depth + openness over the world, shared bit-for-bit by the CPU queries and the GPU.
using System.Numerics;
using System.Runtime.CompilerServices;

namespace BdvEngine;

/// <summary>
/// [wyrdmark-ocean] A world-aligned grid telling the ocean how deep the water is and how open it is (fetch, shelter), so the
/// long swell dies on the shelf while short chop still laps the beach, and sheltered bays / ponds stay still. Each cascade is
/// damped by its own depth scale (<see cref="CascadeDepth"/>: long waves feel the bottom first). The CPU queries and the GPU
/// vertex shader read the SAME floats with the same bilinear arithmetic (the shader fetches texels, it does not filter), so
/// buoyancy matches the drawn surface on the shore too. Outside the grid: <see cref="OutsideDepth"/> / open water.
/// <code>
/// var shore = new OceanShoreMap(512, 512, origin: new Vector2(-8000, -8000), cellSize: 32f);
/// shore.Bake((x, z) => terrain.HeightAt(x, z), seaLevel: 0f);          // depth = sea level − seabed (worker threads)
/// shore.SetOpenness(i, j, 0f); shore.Version++;                          // a still pond
/// ocean.Shore = shore;
/// </code>
/// </summary>
public sealed class OceanShoreMap
{
    public readonly int Width, Height;
    /// <summary>World xz of texel (0, 0)'s centre.</summary>
    public Vector2 Origin;
    public readonly float CellSize;
    /// <summary>Water depth (m) per texel (≤ 0 = dry land), row-major [z][x].</summary>
    public readonly float[] Depth;
    /// <summary>0 … 1 multiplier of every cascade (rivers, ponds, sheltered water = 0), row-major [z][x].</summary>
    public readonly float[] Openness;
    /// <summary>Depth assumed outside the grid (default: open ocean).</summary>
    public float OutsideDepth = 1000f;
    /// <summary>Bump after editing <see cref="Depth"/> / <see cref="Openness"/>: the GPU copy re-uploads.</summary>
    public int Version;
    /// <summary>Depth (m) at which each cascade reaches full height (≈ a quarter of its typical wavelength).</summary>
    public static readonly float[] CascadeDepth = { 14f, 3.5f, 0.7f };

    public OceanShoreMap(int width, int height, Vector2 origin, float cellSize)
    {
        Width = Math.Max(2, width);
        Height = Math.Max(2, height);
        Origin = origin;
        CellSize = Math.Max(1e-3f, cellSize);
        Depth = new float[Width * Height];
        Openness = new float[Width * Height];
        Array.Fill(Depth, 1000f);
        Array.Fill(Openness, 1f);
    }

    /// <summary>Fill <see cref="Depth"/> from a seabed height function (thread-safe function: runs on the job workers).</summary>
    public void Bake(Func<float, float, float> seabedHeight, float seaLevel = 0f)
    {
        Jobs.For(Height, 4, (z0, z1) =>
        {
            for (int z = z0; z < z1; z++)
                for (int x = 0; x < Width; x++)
                    Depth[z * Width + x] = seaLevel - seabedHeight(Origin.X + x * CellSize, Origin.Y + z * CellSize);
        });
        Version++;
    }

    /// <summary>Bilinear depth and openness at world (x, z) (clamped to the grid's edge texels; <see cref="OutsideDepth"/> and
    /// open water beyond one cell outside).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Sample(float x, float z, out float depth, out float open)
    {
        float u = (x - Origin.X) / CellSize, v = (z - Origin.Y) / CellSize;
        if (u < -1 || v < -1 || u > Width || v > Height)
        {
            depth = OutsideDepth;
            open = 1f;
            return;
        }
        u = Math.Clamp(u, 0, Width - 1.0001f);
        v = Math.Clamp(v, 0, Height - 1.0001f);
        int i = (int)u, j = (int)v;
        float fu = u - i, fv = v - j;
        int a = j * Width + i;
        depth = Lerp(Lerp(Depth[a], Depth[a + 1], fu), Lerp(Depth[a + Width], Depth[a + Width + 1], fu), fv);
        open = Lerp(Lerp(Openness[a], Openness[a + 1], fu), Lerp(Openness[a + Width], Openness[a + Width + 1], fu), fv);
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    /// <summary>Height multiplier of cascade <paramref name="c"/> at depth <paramref name="depth"/> and openness
    /// <paramref name="open"/> (the shader's <c>oceanCascadeAtt</c> is the same expression).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Attenuation(int c, float depth, float open)
    {
        float t = Math.Clamp(depth / CascadeDepth[c], 0f, 1f);
        return t * t * (3f - 2f * t) * Math.Clamp(open, 0f, 1f);
    }
}
