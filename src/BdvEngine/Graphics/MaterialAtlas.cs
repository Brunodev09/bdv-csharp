using System.Numerics;

namespace BdvEngine;

/// <summary>[malleus-perf2] How a <see cref="MaterialAtlas"/> stores its images.</summary>
public enum MaterialAtlasKind
{
    /// <summary>One 2D page per map, regions shelf-packed in power-of-two cells aligned to their size (a cell maps to whole
    /// texels at every mip level, so the GPU's mip chain never mixes two regions) with a gutter of edge (or, for tiling
    /// regions, wrapped) texels. Images of any size. Sampled with an explicit level of detail clamped to the region and a
    /// half-texel inset: no bleeding at any distance. Tiling inside a region is exact at full resolution and fades into the
    /// region's mean at the levels where the gutter runs out — use <see cref="Array"/> for surfaces that tile.</summary>
    Packed,
    /// <summary>One 2D texture ARRAY per map, a layer per image (every image resampled to the layer size): each layer
    /// wraps and mips on its own — the right tool for tiling surfaces (walls, floors, bark).</summary>
    Array,
}

/// <summary>[malleus-perf2] One image of a <see cref="MaterialAtlas"/>: RGBA8 pixels, row 0 = top.</summary>
public readonly record struct AtlasImage(byte[] Rgba, int Width, int Height)
{
    /// <summary>Load a PNG / JPG (any size) from a path.</summary>
    public static AtlasImage Load(string path)
    {
        using var s = File.OpenRead(path);
        var img = StbImageSharp.ImageResult.FromStream(s, StbImageSharp.ColorComponents.RedGreenBlueAlpha);
        return new AtlasImage(img.Data, img.Width, img.Height);
    }
    /// <summary>A flat colour (e.g. a default normal (128, 128, 255) or ORM (255, 255, 0)).</summary>
    public static AtlasImage Solid(byte r, byte g, byte b, byte a = 255, int size = 4)
    {
        var px = new byte[size * size * 4];
        for (int i = 0; i < size * size; i++)
        {
            px[i * 4] = r;
            px[i * 4 + 1] = g;
            px[i * 4 + 2] = b;
            px[i * 4 + 3] = a;
        }
        return new AtlasImage(px, size, size);
    }
}

/// <summary>
/// [malleus-perf2] The engine's texture atlas for 3D (the 2D <see cref="Atlas"/> packs sprite sheets): many textures — loaded
/// or procedural, with their normal and ORM maps packed in lockstep — in ONE material, so meshes that used different
/// textures share a material and can instance, merge (<see cref="WorldEnvironment.StaticMerge"/>) or batch. Each object
/// says which region it shows through a per-vertex (<see cref="Bind"/>) or per-instance (<see cref="SetInstance"/>)
/// attribute <c>aAtlas</c>; the material's surface hook samples the atlas pages with the mesh's own uv.
/// <code>
/// var atlas = new MaterialAtlas("props", MaterialAtlasKind.Packed, maps: 3);      // albedo, normal, ORM
/// int oak = atlas.Add(AtlasImage.Load("oak.png"), AtlasImage.Load("oak_n.png"), AtlasImage.Load("oak_orm.png"));
/// int iron = atlas.Add(ironRgba, ironN, ironOrm);
/// atlas.Build();
/// var mat = atlas.CreateMaterial("props");                                          // one material for every prop
/// w.Add(atlas.Bind(chestMesh, oak), mat); w.Add(atlas.Bind(chestMesh, iron), mat);  // per-vertex region
/// atlas.SetInstance(fences, i, oak);                                                // per-instance region (InstancedMeshComponent)
/// </code>
/// <para><b>When to use which:</b> <see cref="MaterialAtlasKind.Packed"/> for props and decals whose uv stay in [0, 1]
/// (different sizes welcome); <see cref="MaterialAtlasKind.Array"/> for tiling surfaces (uv beyond [0, 1]) of one size.</para>
/// <para><b>Picture:</b> a region sampled from the atlas is the image sampled on its own at full resolution; the packed kind
/// clamps the level of detail to the region (its smallest mips are not reached) and samples without anisotropy — at grazing
/// angles a little blurrier than the image's own texture with anisotropic filtering; the array kind is exactly the image's
/// own texture (same sampler) when its size is the layer size.</para>
/// </summary>
public sealed class MaterialAtlas
{
    private sealed class Entry
    {
        public AtlasImage[] Maps = null!; public bool Tile; public int CellX, CellY, CellW, CellH; public Vector4 Region;
    }

    public string Name
    {
        get;
    }
    public MaterialAtlasKind Kind
    {
        get;
    }
    /// <summary>Maps per image: 1 = albedo, 2 = + normal, 3 = + ORM (occlusion, roughness, metalness in R, G, B).</summary>
    public int Maps
    {
        get;
    }
    /// <summary>Packed: the page size (square, power of two). Array: the layer size.</summary>
    public int Size
    {
        get;
    }
    /// <summary>Packed: gutter texels around each region at full resolution (power of two keeps cells aligned).</summary>
    public int Gutter
    {
        get;
    }
    /// <summary>Array kind: the layers' anisotropic filtering (as <see cref="TextureOptions.Anisotropy"/>; set before
    /// <see cref="Build"/>). Use the value the images' own textures had for the same look.</summary>
    public float Anisotropy = 8f;
    /// <summary>The pages (Packed: 2D textures) or arrays (Array: 2D texture arrays), one per map; after <see cref="Build"/>.</summary>
    public Texture[] Textures { get; private set; } = Array.Empty<Texture>();
    private readonly List<Entry> _entries = new();
    private bool _built;

    public MaterialAtlas(string name, MaterialAtlasKind kind, int maps = 1, int size = 2048, int gutter = 8)
    {
        if (maps is < 1 or > 3)
            throw new ArgumentOutOfRangeException(nameof(maps), "1 (albedo), 2 (+ normal) or 3 (+ ORM)");
        Name = name;
        Kind = kind;
        Maps = maps;
        Size = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Max(16, size));
        Gutter = Math.Max(1, gutter);
    }

    /// <summary>Add an image (its normal / ORM maps, when the atlas has them, must have the albedo's size). <paramref name="tile"/>:
    /// the region's gutter wraps (uv beyond [0, 1] repeat inside the region). Returns the handle.</summary>
    public int Add(AtlasImage albedo, AtlasImage? normal = null, AtlasImage? orm = null, bool tile = false)
    {
        if (_built)
            throw new InvalidOperationException("MaterialAtlas.Add after Build");
        var maps = new AtlasImage[Maps];
        maps[0] = albedo;
        if (Maps > 1)
            maps[1] = normal ?? AtlasImage.Solid(128, 128, 255);
        if (Maps > 2)
            maps[2] = orm ?? AtlasImage.Solid(255, 255, 0);
        for (int i = 1; i < Maps; i++)
            if (maps[i].Width != albedo.Width || maps[i].Height != albedo.Height)
                maps[i] = Resample(maps[i], albedo.Width, albedo.Height);
        _entries.Add(new Entry { Maps = maps, Tile = tile });
        return _entries.Count - 1;
    }

    /// <summary>The region of a handle as the shader reads it (Packed: uv origin xy + uv size zw in the page; Array: layer in x).</summary>
    public Vector4 Region(int handle) => _entries[handle].Region;

    /// <summary>Pack and upload (once). Throws when the packed regions don't fit the page (use a bigger page or the array kind).</summary>
    public void Build()
    {
        if (_built)
            return;
        _built = true;
        Textures = Kind == MaterialAtlasKind.Packed ? BuildPacked() : BuildArray();
    }

    private Texture[] BuildArray()
    {
        int n = Math.Max(1, _entries.Count), L = Size;
        var tex = new Texture[Maps];
        for (int m = 0; m < Maps; m++)
        {
            tex[m] = Texture.CreateArray($"{Name}.array{m}", L, L, n, new TextureOptions { Srgb = m == 0, Wrap = TextureWrap.Repeat, Mipmaps = true, Anisotropy = Anisotropy }, register: false);
            for (int i = 0; i < _entries.Count; i++)
            {
                var img = _entries[i].Maps[m];
                if (img.Width != L || img.Height != L)
                    img = Resample(img, L, L);
                tex[m].SetLayer(i, img.Rgba, regenerateMipmaps: false);
            }
            tex[m].GenerateMipmaps();
        }
        for (int i = 0; i < _entries.Count; i++)
            _entries[i].Region = new Vector4(i, 0, 1, 1);
        return tex;
    }

    private Texture[] BuildPacked()
    {
        int G = Gutter, P = Size;
        foreach (var e in _entries)
        {
            e.CellW = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)(e.Maps[0].Width + 2 * G));
            e.CellH = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)(e.Maps[0].Height + 2 * G));
            if (e.CellW > P || e.CellH > P)
                throw new InvalidOperationException($"MaterialAtlas '{Name}': a {e.Maps[0].Width}×{e.Maps[0].Height} image needs a page over {P}");
        }
        // shelves of power-of-two heights, tallest first: every shelf's y is a multiple of its height (sums of larger powers of
        // two), every cell's x is aligned up to its width — each cell sits at a multiple of its own size
        var order = Enumerable.Range(0, _entries.Count).OrderByDescending(i => _entries[i].CellH).ThenByDescending(i => _entries[i].CellW).ToList();
        int x = 0, y = 0, shelfH = 0;
        foreach (int i in order)
        {
            var e = _entries[i];
            if (shelfH == 0)
                shelfH = e.CellH;
            int ax = (x + e.CellW - 1) / e.CellW * e.CellW;
            if (ax + e.CellW > P)
            {
                y += shelfH;
                shelfH = e.CellH;
                ax = 0;
            }
            if (y + e.CellH > P)
                throw new InvalidOperationException($"MaterialAtlas '{Name}': {_entries.Count} images don't fit a {P}² page (use a bigger page or MaterialAtlasKind.Array)");
            e.CellX = ax;
            e.CellY = y;
            x = ax + e.CellW;
            // a tiling region carries a negative width: the shader wraps its uv instead of clamping them
            e.Region = new Vector4((ax + G) / (float)P, (y + G) / (float)P, (e.Tile ? -1f : 1f) * e.Maps[0].Width / (float)P, e.Maps[0].Height / (float)P);
        }
        var tex = new Texture[Maps];
        var page = new byte[P * P * 4];
        for (int m = 0; m < Maps; m++)
        {
            Array.Clear(page);
            foreach (var e in _entries)
                Blit(page, P, e, m, G);
            tex[m] = Texture.CreateData($"{Name}.page{m}", P, P, page, TextureFormat.RGBA,
                                        new TextureOptions { Srgb = m == 0, Wrap = TextureWrap.Clamp, Mipmaps = true, Anisotropy = 1 }, register: false);
        }
        return tex;
    }

    /// <summary>The image into its cell, the whole cell filled: inside the image its pixels, around it the nearest edge pixel
    /// (or the wrapped pixel for a tiling region) — so the cell's mips average only this image.</summary>
    private static void Blit(byte[] page, int P, Entry e, int map, int G)
    {
        var img = e.Maps[map];
        int w = img.Width, h = img.Height;
        for (int cy = 0; cy < e.CellH; cy++)
        {
            int sy = cy - G;
            sy = e.Tile ? ((sy % h) + h) % h : Math.Clamp(sy, 0, h - 1);
            int row = ((e.CellY + cy) * P + e.CellX) * 4;
            for (int cx = 0; cx < e.CellW; cx++)
            {
                int sx = cx - G;
                sx = e.Tile ? ((sx % w) + w) % w : Math.Clamp(sx, 0, w - 1);
                int s = (sy * w + sx) * 4, d = row + cx * 4;
                page[d] = img.Rgba[s];
                page[d + 1] = img.Rgba[s + 1];
                page[d + 2] = img.Rgba[s + 2];
                page[d + 3] = img.Rgba[s + 3];
            }
        }
    }

    /// <summary>Bilinear resample (CPU; build time only).</summary>
    public static AtlasImage Resample(AtlasImage src, int w, int h)
    {
        var dst = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                float fx = (x + 0.5f) * src.Width / w - 0.5f, fy = (y + 0.5f) * src.Height / h - 0.5f;
                int x0 = Math.Clamp((int)MathF.Floor(fx), 0, src.Width - 1), y0 = Math.Clamp((int)MathF.Floor(fy), 0, src.Height - 1);
                int x1 = Math.Min(x0 + 1, src.Width - 1), y1 = Math.Min(y0 + 1, src.Height - 1);
                float tx = Math.Clamp(fx - x0, 0, 1), ty = Math.Clamp(fy - y0, 0, 1);
                for (int c = 0; c < 4; c++)
                {
                    float a = src.Rgba[(y0 * src.Width + x0) * 4 + c], b = src.Rgba[(y0 * src.Width + x1) * 4 + c];
                    float cc = src.Rgba[(y1 * src.Width + x0) * 4 + c], d = src.Rgba[(y1 * src.Width + x1) * 4 + c];
                    dst[(y * w + x) * 4 + c] = (byte)Math.Clamp(MathF.Round((a + (b - a) * tx) * (1 - ty) + (cc + (d - cc) * tx) * ty), 0, 255);
                }
            }
        return new AtlasImage(dst, w, h);
    }

    /// <summary>A copy of <paramref name="mesh"/> that shows region <paramref name="handle"/> (a per-vertex <c>aAtlas</c>
    /// attribute; the vertex data is copied — share the result between all objects showing that region).</summary>
    public Mesh Bind(Mesh mesh, int handle)
    {
        var v = mesh.VertexData.ToArray();
        Mesh copy = mesh.Indices32.Length > 0 ? new Mesh(v, mesh.Indices32.ToArray(), colors: mesh.HasColors) : new Mesh(v, mesh.Indices16.ToArray(), colors: mesh.HasColors);
        var r = Region(handle);
        var a = new float[copy.VertexCount * 4];
        for (int i = 0; i < copy.VertexCount; i++)
        {
            a[i * 4] = r.X;
            a[i * 4 + 1] = r.Y;
            a[i * 4 + 2] = r.Z;
            a[i * 4 + 3] = r.W;
        }
        copy.SetAttribute("aAtlas", a, 4);
        return copy;
    }

    /// <summary>Instance <paramref name="index"/> of <paramref name="c"/> shows region <paramref name="handle"/> (a per-instance
    /// <c>aAtlas</c> attribute, created on first use).</summary>
    public void SetInstance(InstancedMeshComponent c, int index, int handle)
    {
        var at = c.FindInstanceAttribute("aAtlas") ?? c.SetInstanceAttribute("aAtlas", 4);
        var r = Region(handle);
        at.Data[index * 4] = r.X;
        at.Data[index * 4 + 1] = r.Y;
        at.Data[index * 4 + 2] = r.Z;
        at.Data[index * 4 + 3] = r.W;
        at.MarkDirty();
    }

    /// <summary>One material for every region of the atlas (shading as <paramref name="shading"/>); its colour, roughness,
    /// metalness … multiply what the maps give, as with a single-texture material. Static merging may merge it (its hook
    /// reads no object-space position).</summary>
    public Material CreateMaterial(string name, MaterialShading shading = MaterialShading.Pbr)
    {
        Build();
        var m = Materials.New(name, new Color(255, 255, 255));
        m.Shading = shading;
        m.SurfaceHook = Hook();
        m.StaticMergeable = true;
        for (int i = 0; i < Maps; i++)
            m.Set("u_atlas" + i, Textures[i]);
        m.Set("u_atlasPage", (float)Size);
        return m;
    }

    private SurfaceHook Hook()
    {
        bool packed = Kind == MaterialAtlasKind.Packed;
        string samp = packed ? "sampler2D" : "sampler2DArray";
        var uni = $"uniform {samp} u_atlas0;" + (Maps > 1 ? $" uniform {samp} u_atlas1;" : "") + (Maps > 2 ? $" uniform {samp} u_atlas2;" : "") + " uniform float u_atlasPage;";
        string fetch = packed
            ? @"
vec4 atlasFetch_(int k, vec2 uv, vec4 r) {
  vec2 pg = vec2(u_atlasPage), sz = abs(r.zw);
  vec2 gx = dFdx(uv) * sz * pg, gy = dFdy(uv) * sz * pg;
  float lodMax = max(0.0, floor(log2(max(1.0, min(sz.x, sz.y) * u_atlasPage))) - 1.0);
  float lod = clamp(0.5 * log2(max(max(dot(gx, gx), dot(gy, gy)), 1e-12)), 0.0, lodMax);
  vec2 h = 0.5 * exp2(lod) / pg;
  vec2 f = r.z < 0.0 ? fract(uv) : clamp(uv, 0.0, 1.0);
  vec2 p = clamp(r.xy + f * sz, r.xy + h, r.xy + sz - h);
  if (k == 0) return textureLod(u_atlas0, p, lod);" + (Maps > 1 ? "\n  if (k == 1) return textureLod(u_atlas1, p, lod);" : "") + (Maps > 2 ? "\n  return textureLod(u_atlas2, p, lod);" : "\n  return vec4(0.0);") + "\n}"
            : @"
vec4 atlasFetch_(int k, vec2 uv, vec4 r) {
  if (k == 0) return texture(u_atlas0, vec3(uv, r.x));" + (Maps > 1 ? "\n  if (k == 1) return texture(u_atlas1, vec3(uv, r.x));" : "") + (Maps > 2 ? "\n  return texture(u_atlas2, vec3(uv, r.x));" : "\n  return vec4(0.0);") + "\n}";
        var frag = "vec4 at0_ = atlasFetch_(0, uv, v_atlas); albedo *= at0_.rgb; alpha *= at0_.a;";
        if (Maps > 1)
            frag += @"
{ vec3 dp1 = dFdx(v_worldPos), dp2 = dFdy(v_worldPos); vec2 du1 = dFdx(uv), du2 = dFdy(uv);
  vec3 p2 = cross(dp2, N), p1 = cross(N, dp1);
  vec3 T = p2 * du1.x + p1 * du2.x, B = p2 * du1.y + p1 * du2.y;
  float im = inversesqrt(max(max(dot(T, T), dot(B, B)), 1e-20));
  vec3 nm = atlasFetch_(1, uv, v_atlas).xyz * 2.0 - 1.0;
  N = normalize(mat3(T * im, B * im, N) * nm); }";
        if (Maps > 2)
            frag += "\n{ vec3 orm_ = atlasFetch_(2, uv, v_atlas).rgb; ao *= orm_.r; rough *= orm_.g; metal *= orm_.b; }";
        return new SurfaceHook($"bdv.atlas.{(packed ? "packed" : "array")}{Maps}")
        {
            Uniforms = uni,
            Attributes = "vec4 aAtlas;",
            Varyings = "flat vec4 v_atlas;",
            Vertex = "v_atlas = aAtlas;",
            FragmentHelpers = fetch,
            Fragment = frag,
        };
    }
}
