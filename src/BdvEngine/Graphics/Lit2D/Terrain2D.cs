// [rr-lit2d] Lit2D ground: a heightfield (hills lift the ground and everything on it), painted tileable materials
// blended
// per tile, worn paths, water below the water level (depth-tinted riverbed).
using Silk.NET.OpenGL;

namespace BdvEngine.Lit2D;

/// <summary>
/// The ground of a <see cref="Lit2DWorld"/>: <see cref="TilesW"/> × <see cref="TilesH"/> tiles of <see cref="Tile"/>
/// px.
/// <see cref="Heights"/> holds the corner heights ((W+1) × (H+1), px up the screen), <see cref="MaterialIds"/> one of 8
/// painted materials per tile (0 grass, 1 dry, 2 dirt, 3 mud, 4 cobbles, 5 forest floor, 6 riverbed, 7 rock),
/// <see cref="Wear"/> worn paths (0..255 at <see cref="WearRes"/> texels per tile). Call <see cref="Upload"/> after
/// edits.
/// </summary>
public sealed partial class Terrain2D : IDisposable
{
    public const int Materials = 8;
    /// <summary>Terrain mesh vertices per tile edge.</summary>
    private const int Sub = 4;
    public readonly int TilesW;
    public readonly int TilesH;
    public readonly float Tile;
    public readonly int WearRes;
    public readonly float[] Heights;
    public readonly byte[] MaterialIds;
    public readonly byte[] Wear;
    public float WaterLevel;
    /// <summary>[hallowdeep] Calm water on the eight-material ground: few glints and a thin shore, as painted ground has
    /// (false: the dense sparkle of wind on open water).</summary>
    public bool CalmWater;
    /// <summary>The 8 material images (512² RGBA8 straight, tileable over 256 world px).</summary>
    public Texture? MaterialArray
    {
        get; private set;
    }

    internal uint HeightTex;
    internal uint MatWeights0;
    internal uint MatWeights1;
    internal uint WearTex;
    internal uint MeshVao;
    internal uint MeshVbo;
    internal uint MeshIbo;
    internal int MeshIndexCount;
    /// <summary>[rr-lit2d] Highest and lowest ground (px) as last uploaded: how far hills lift the picture (a game
    /// grows its visible rows by it).</summary>
    public float MaxHeight
    {
        get; internal set;
    }

    public float MinHeight
    {
        get; internal set;
    }
    internal long GpuBytes;

    public Terrain2D(int tilesW, int tilesH, float tile = 32f, int wearRes = 4)
    {
        TilesW = tilesW;
        TilesH = tilesH;
        Tile = tile;
        WearRes = wearRes;
        Heights = new float[(tilesW + 1) * (tilesH + 1)];
        MaterialIds = new byte[tilesW * tilesH];
        Wear = new byte[tilesW * wearRes * tilesH * wearRes];
    }

    /// <summary>Sets the 8 materials from RGBA8 images of <paramref name="size"/>² (straight alpha).</summary>
    public void SetMaterials(IReadOnlyList<byte[]> rgba, int size)
    {
        if (rgba.Count != Materials)
            throw new ArgumentException($"Terrain2D needs {Materials} materials, got {rgba.Count}");
        MaterialArray?.Dispose();
        var options = new TextureOptions
        {
            Srgb = true,
            Wrap = TextureWrap.Repeat,
            Mipmaps = true,
            Anisotropy = 4f,
            MinFilter = TextureFilter.LinearMipmapLinear,
            MagFilter = TextureFilter.Linear,
        };
        MaterialArray = Texture.CreateArray("lit2d.materials", size, size, Materials, options, register: false);
        for (int i = 0; i < Materials; i++)
            MaterialArray.SetLayer(i, rgba[i], regenerateMipmaps: false);
        MaterialArray.GenerateMipmaps();
    }

    /// <summary>Bilinear ground height at a floor point (px), like the GPU's (the GPU refines it
    /// bicubically).</summary>
    public float HeightAt(float x, float y)
    {
        float fx = Math.Clamp(x / Tile, 0f, TilesW - 0.001f);
        float fy = Math.Clamp(y / Tile, 0f, TilesH - 0.001f);
        int i = (int)fx;
        int j = (int)fy;
        float u = fx - i;
        float v = fy - j;
        int stride = TilesW + 1;
        float a = Heights[j * stride + i];
        float b = Heights[j * stride + i + 1];
        float c = Heights[(j + 1) * stride + i];
        float d = Heights[(j + 1) * stride + i + 1];
        return (a + (b - a) * u) * (1 - v) + (c + (d - c) * u) * v;
    }

    /// <summary>(Re)creates the GPU copies: height (R32F), material weights (2 × RGBA8 per tile), wear (R8), the
    /// mesh.</summary>
    public unsafe void Upload()
    {
        var gl = Gfx.Ctx;
        Free();
        MaxHeight = 0f;
        MinHeight = 0f;
        foreach (float h in Heights)
        {
            MaxHeight = MathF.Max(MaxHeight, h);
            MinHeight = MathF.Min(MinHeight, h);
        }
        HeightTex = Lit2DGl.CreateTexture(TilesW + 1, TilesH + 1, InternalFormat.R32f, PixelFormat.Red, PixelType.Float,
            Heights, nearest: true, repeat: false);
        CreateMasks();
        GpuBytes = (TilesW + 1) * (TilesH + 1) * 4L + TilesW * TilesH * 8L + (long)Wear.Length;
        BuildMesh(gl);
    }

    /// <summary>[rr-lit2d] Re-sends <see cref="MaterialIds"/> and <see cref="Wear"/> (a road laid, paths worn) without
    /// rebuilding the heights or the mesh.</summary>
    public void UpdateMasks()
    {
        var gl = Gfx.Ctx;
        foreach (uint t in new[] { MatWeights0, MatWeights1, WearTex })
        {
            if (t != 0)
                gl.DeleteTexture(t);
        }
        CreateMasks();
    }

    private void CreateMasks()
    {
        var w0 = new byte[TilesW * TilesH * 4];
        var w1 = new byte[TilesW * TilesH * 4];
        for (int i = 0; i < TilesW * TilesH; i++)
        {
            int m = MaterialIds[i];
            (m < 4 ? w0 : w1)[i * 4 + (m & 3)] = 255;
        }
        MatWeights0 = Lit2DGl.CreateTexture(TilesW, TilesH, InternalFormat.Rgba8, PixelFormat.Rgba,
            PixelType.UnsignedByte, w0, nearest: false, repeat: false);
        MatWeights1 = Lit2DGl.CreateTexture(TilesW, TilesH, InternalFormat.Rgba8, PixelFormat.Rgba,
            PixelType.UnsignedByte, w1, nearest: false, repeat: false);
        WearTex = Lit2DGl.CreateTexture(TilesW * WearRes, TilesH * WearRes, InternalFormat.R8, PixelFormat.Red,
            PixelType.UnsignedByte, Wear, nearest: false, repeat: false);
    }

    private unsafe void BuildMesh(GfxContext gl)
    {
        int nx = TilesW * Sub + 1;
        int ny = TilesH * Sub + 1;
        var pos = new float[nx * ny * 2];
        for (int j = 0; j < ny; j++)
        {
            for (int i = 0; i < nx; i++)
            {
                pos[(j * nx + i) * 2] = i / (float)Sub * Tile;
                pos[(j * nx + i) * 2 + 1] = j / (float)Sub * Tile;
            }
        }
        var idx = new uint[(nx - 1) * (ny - 1) * 6];
        int k = 0;
        for (int j = 0; j < ny - 1; j++)
        {
            for (int i = 0; i < nx - 1; i++)
            {
                uint a = (uint)(j * nx + i);
                idx[k++] = a;
                idx[k++] = a + 1;
                idx[k++] = a + (uint)nx;
                idx[k++] = a + 1;
                idx[k++] = a + (uint)nx + 1;
                idx[k++] = a + (uint)nx;
            }
        }
        MeshIndexCount = idx.Length;
        MeshVao = gl.GenVertexArray();
        gl.BindVertexArray(MeshVao);
        MeshVbo = gl.GenBuffer();
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, MeshVbo);
        fixed (float* p = pos)
            gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(pos.Length * 4), p, BufferUsageARB.StaticDraw);
        gl.EnableVertexAttribArray(0);
        gl.VertexAttribPointer(0, 2, VertexAttribPointerType.Float, false, 8, (void*)0);
        MeshIbo = gl.GenBuffer();
        gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, MeshIbo);
        fixed (uint* p = idx)
            gl.BufferData(BufferTargetARB.ElementArrayBuffer, (nuint)(idx.Length * 4), p, BufferUsageARB.StaticDraw);
        gl.BindVertexArray(0);
        GpuBytes += pos.Length * 4L + idx.Length * 4L;
    }

    /// <summary>
    /// [rr-lit2d] The index range (first, count) of the mesh rows whose floor y lies in [<paramref name="y0"/>,
    /// <paramref name="y1"/>] (world px, one tile of margin): rows are contiguous in the index buffer.
    /// </summary>
    internal (int First, int Count) RowRange(float y0, float y1)
    {
        int nx = TilesW * Sub + 1;
        int rows = TilesH * Sub;
        float rowPx = Tile / Sub;
        int r0 = Math.Clamp((int)MathF.Floor(y0 / rowPx) - Sub, 0, rows);
        int r1 = Math.Clamp((int)MathF.Ceiling(y1 / rowPx) + Sub, 0, rows);
        int perRow = (nx - 1) * 6;
        return (r0 * perRow, (r1 - r0) * perRow);
    }

    private void Free()
    {
        var gl = Gfx.Ctx;
        foreach (uint t in new[] { HeightTex, MatWeights0, MatWeights1, WearTex })
        {
            if (t != 0)
                gl.DeleteTexture(t);
        }
        FreeIndoor(gl); // [rr-lit2d]
        if (MeshVao != 0)
        {
            gl.DeleteVertexArray(MeshVao);
            gl.DeleteBuffer(MeshVbo);
            gl.DeleteBuffer(MeshIbo);
        }
        HeightTex = 0;
        MatWeights0 = 0;
        MatWeights1 = 0;
        WearTex = 0;
        MeshVao = 0;
    }

    public void Dispose()
    {
        if (Gfx.HasGpu)
            Free();
        MaterialArray?.Dispose();
        MaterialArray = null;
        PaintedArray?.Dispose();
        PaintedArray = null;
    }
}

/// <summary>
/// Static occluders of a <see cref="Lit2DWorld"/> as a world-space height map: <see cref="Res"/> texels per tile, two
/// bytes per texel (R = coverage, G = coverage × height / 510, so linear filtering keeps G / R = the height). Walls and
/// roofed buildings go here: they block point lights (shadows end where the light rises above them) and cast the sun
/// shadows of their real volume (a roof profile casts a roof-shaped shadow).
/// </summary>
public sealed class Occluders2D : IDisposable
{
    public readonly int Res;
    public readonly int Width;
    public readonly int Height;
    public readonly float Tile;
    public readonly byte[] Map;
    internal uint Tex;
    internal int Version;

    public Occluders2D(int tilesW, int tilesH, float tile = 32f, int res = 8)
    {
        Res = res;
        Tile = tile;
        Width = tilesW * res;
        Height = tilesH * res;
        Map = new byte[Width * Height * 2];
    }

    /// <summary>Adds a volume over the floor rectangle (tiles): its height (px) at each floor point, 0 = outside. 4×4
    /// supersampled; overlapping volumes keep the higher.</summary>
    public void AddVolume(float x0, float y0, float x1, float y1, Func<float, float, float> heightAt) =>
        AddShape(x0, y0, x1, y1, new FnShape(heightAt));

    /// <summary>Adds a box of constant height over the floor rectangle (tiles).</summary>
    public void AddBox(float x0, float y0, float x1, float y1, float height) =>
        AddShape(x0, y0, x1, y1, new BoxShape(height));

    /// <summary>[rr-lit2d] Adds a gabled house over the floor rectangle (tiles): walls <paramref name="wall"/> px
    /// high, the roof rising <paramref name="rise"/> px more to a ridge along x at the middle row.</summary>
    public void AddGable(float x0, float y0, float x1, float y1, float wall, float rise) =>
        AddShape(x0, y0, x1, y1, new GableShape(wall, rise, (y0 + y1) * 0.5f, (y1 - y0) * 0.5f));

    // [rr-lit2d] heights as struct shapes: boxes and gables (a town's rebuild adds hundreds) allocate no closures
    private interface IShape
    {
        float At(float x, float y);
    }

    private readonly struct FnShape(Func<float, float, float> fn) : IShape
    {
        public float At(float x, float y) => fn(x, y);
    }

    private readonly struct BoxShape(float height) : IShape
    {
        public float At(float x, float y) => height;
    }

    private readonly struct GableShape(float wall, float rise, float centre, float halfDepth) : IShape
    {
        public float At(float x, float y) => wall + rise * Math.Clamp(1f - MathF.Abs(y - centre) / halfDepth, 0f, 1f);
    }

    private void AddShape<T>(float x0, float y0, float x1, float y1, T shape) where T : struct, IShape
    {
        int i0 = Math.Max(0, (int)MathF.Floor(x0 * Res));
        int i1 = Math.Min(Width - 1, (int)MathF.Ceiling(x1 * Res));
        int j0 = Math.Max(0, (int)MathF.Floor(y0 * Res));
        int j1 = Math.Min(Height - 1, (int)MathF.Ceiling(y1 * Res));
        for (int j = j0; j <= j1; j++)
        {
            for (int i = i0; i <= i1; i++)
            {
                int cov = 0;
                float sum = 0f;
                for (int sy = 0; sy < 4; sy++)
                {
                    for (int sx = 0; sx < 4; sx++)
                    {
                        float x = (i + (sx + 0.5f) / 4f) / Res;
                        float y = (j + (sy + 0.5f) / 4f) / Res;
                        float h = x >= x0 && x < x1 && y >= y0 && y < y1 ? shape.At(x, y) : 0f;
                        if (h > 0f)
                        {
                            cov++;
                            sum += h;
                        }
                    }
                }
                if (cov == 0)
                    continue;
                int o = (j * Width + i) * 2;
                byte g = (byte)Math.Clamp(MathF.Round(sum / 16f / 510f * 255f), 0f, 255f);
                byte r = (byte)Math.Clamp(MathF.Round(cov / 16f * 255f), 0f, 255f);
                if (g > Map[o + 1])
                {
                    Map[o] = Math.Max(Map[o], r);
                    Map[o + 1] = g;
                }
            }
        }
        Version++;
    }

    /// <summary>[rr-lit2d] Removes every occluder (rebuild after buildings change).</summary>
    public void Clear()
    {
        Array.Clear(Map);
        Version++;
    }

    /// <summary>Replaces the whole map (an exported one: RG8, <see cref="Width"/> × <see cref="Height"/>).</summary>
    public void SetRaw(ReadOnlySpan<byte> rg)
    {
        rg.CopyTo(Map);
        Version++;
    }

    internal void Upload()
    {
        // [rr-lit2d] a changed map (buildings placed, roofs on/off) updates the texture in place: recreating it
        // made a new GPU texture and its backend objects each time
        if (Tex != 0)
        {
            Lit2DGl.Update(Tex, Width, Height, PixelFormat.RG, PixelType.UnsignedByte, Map);
            return;
        }
        Tex = Lit2DGl.CreateTexture(Width, Height, InternalFormat.RG8, PixelFormat.RG, PixelType.UnsignedByte, Map,
            nearest: false, repeat: false);
    }

    public void Dispose()
    {
        if (Tex != 0 && Gfx.HasGpu)
            Gfx.Ctx.DeleteTexture(Tex);
        Tex = 0;
    }
}
