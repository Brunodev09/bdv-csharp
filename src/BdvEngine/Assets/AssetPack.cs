// [wyrdmark-assets] Asset packs: the catalogue (BdvEngine.Core AssetCatalog) + loading. Models decode on job workers (the
// streaming API: StreamedAssets refcounts / evicts them), through a content-addressed bake cache (a warm load is a file read
// + block copies); instances share meshes, skins' bind data and clips; materials resolve by name through the game's hook;
// texture arrays come from raw layer files, stacked images or per-layer images with exact texels. Game-agnostic: a pack is
// files + manifests; WYRDMARK's port-assets is the first. Doc: docs/native/assets.md.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Text.Json;

namespace BdvEngine;

/// <summary>[wyrdmark-assets] Options of <see cref="AssetPack.Open"/>.</summary>
public sealed class AssetPackOptions
{
    /// <summary>The catalogue's options (manifest folder, the pack's own lookup rule).</summary>
    public AssetCatalogOptions? Catalog
    {
        get; init;
    }
    /// <summary>glTF attribute → engine attribute names (<c>["_AMAT"] = "aMat"</c>: names an exporter upper-cased).</summary>
    public IReadOnlyDictionary<string, string>? AttributeNames
    {
        get; init;
    }
    /// <summary>The game's material resolver: (material name as the model names it, the pack) → the engine material to draw it
    /// with, or null to use the model's own glTF material (or <see cref="AssetPack.DefaultMaterial"/> from the manifest's
    /// description). Main thread. This is where a game turns its exported material descriptions into its shading (surface hooks).</summary>
    public Func<string, AssetPack, Material?>? ResolveMaterial
    {
        get; init;
    }
    /// <summary>Apply three.js object extras written by three-based exporters to every node: <c>visible</c>, <c>castShadow</c>,
    /// <c>receiveShadow</c>, <c>frustumCulled</c> (default true).</summary>
    public bool ThreeExtras { get; init; } = true;
    /// <summary>Called for every node made (after the three extras): the application's own extras.</summary>
    public Action<SimObject, JsonElement>? OnNode
    {
        get; init;
    }
    /// <summary>Bake cache folder; null = the OS cache (<c>~/Library/Caches/BdvEngine/packs/&lt;pack&gt;</c> on macOS, LocalAppData
    /// elsewhere); "" = no bake.</summary>
    public string? BakeDir
    {
        get; init;
    }
    /// <summary>Decode priority of <see cref="AssetPack.Request"/> (streaming: Low).</summary>
    public JobPriority Priority { get; init; } = JobPriority.Low;
    /// <summary>Keep CPU vertex copies after upload (tools, colliders from meshes).</summary>
    public bool KeepCpu
    {
        get; init;
    }
}

/// <summary>[wyrdmark-assets] One drawable part of an asset: a primitive's mesh (shared), its material name and its transform
/// in the asset's space.</summary>
public readonly record struct AssetPart(Mesh Mesh, string Material, Matrix4x4 Local, string Node, bool Skinned);

/// <summary>[wyrdmark-assets] The drawable parts of one asset file (instancing, the GPU scene, InstancePool prototypes).</summary>
public sealed class AssetModel
{
    public AssetLocation Location { get; init; } = null!;
    public AssetPart[] Parts { get; init; } = Array.Empty<AssetPart>();
    public Vector3 BoundsMin
    {
        get; init;
    }
    public Vector3 BoundsMax
    {
        get; init;
    }
}

/// <summary>
/// [wyrdmark-assets] An asset pack (game-agnostic): look up (kind, id[, variant, level, lod, part]) and get a node tree
/// (skinned meshes + skeleton + Animator with the clips), shared meshes, clips, material parameters, LOD distances.
/// <code>
/// var pack = AssetPack.Open(root, new AssetPackOptions { AttributeNames = …, ResolveMaterial = (name, p) => MyMaterials.For(name, p) });
/// pack.Request(new AssetKey("creatures", "storvald"));                 // any thread: decode queued on a job worker
/// var boss = pack.Instantiate(new AssetKey("creatures", "storvald"), world.NextId, fences);   // main thread
/// var lods = pack.Catalog.Lods("veg", "beech");                       // distances, shadow flags, files
/// Mesh tree = pack.MergedMesh(new AssetKey("veg", "beech", Lod: 1))!;   // one mesh + a per-vertex group index (aGrp)
/// </code>
/// Thread rules: <see cref="Catalog"/>, <see cref="Request"/>, <see cref="Decoded"/>, <see cref="Preload"/> anywhere; everything
/// that makes GPU objects (Instantiate, Model, MergedMesh, Material, TextureArray, Texture) on the main thread.
/// </summary>
public sealed class AssetPack
{
    public AssetCatalog Catalog
    {
        get;
    }
    public AssetPackOptions Options
    {
        get;
    }
    public string Root => Catalog.Root;
    /// <summary>The bake folder in use, or null (bakes off).</summary>
    public string? BakeDir
    {
        get;
    }
    private readonly GlbOptions _glb;
    private readonly string _optsKey;
    private readonly ConcurrentDictionary<string, StreamedAsset> _assets = new(StringComparer.Ordinal);
    private readonly Dictionary<AssetKey, Mesh?> _merged = new();
    private readonly Dictionary<string, Material?> _materials = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Texture?> _textures = new(StringComparer.Ordinal);

    // stats (plain fields)
    public long BakeHits, BakeMisses, BakesWritten, Decodes;
    public double DecodeMsTotal;

    private AssetPack(AssetCatalog cat, AssetPackOptions o)
    {
        Catalog = cat;
        Options = o;
        Action<SimObject, JsonElement>? onNode = null;
        if (o.ThreeExtras)
            onNode = ApplyThreeExtras;
        if (o.OnNode != null)
            onNode = onNode == null ? o.OnNode : onNode + o.OnNode;
        _glb = new GlbOptions { AttributeNames = o.AttributeNames, KeepCpu = o.KeepCpu ? true : null, OnNode = onNode, ResolveMaterial = ResolveForGlb };
        _optsKey = OptionsKey(o);
        BakeDir = o.BakeDir == "" ? null : o.BakeDir ?? DefaultBakeDir(cat.Root);
    }

    /// <summary>Open the pack at <paramref name="root"/> (see <see cref="AssetCatalog.FindRoot"/> for a search order).</summary>
    public static AssetPack Open(string root, AssetPackOptions? options = null)
    {
        var o = options ?? new AssetPackOptions();
        return new AssetPack(AssetCatalog.Open(root, o.Catalog), o);
    }

    private static string DefaultBakeDir(string root)
    {
        string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(root));
        string baseDir = OperatingSystem.IsMacOS()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Caches", "BdvEngine", "packs")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BdvEngine", "packs");
        return Path.Combine(baseDir, name + "-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(root)))[..8].ToLowerInvariant());
    }

    private static string OptionsKey(AssetPackOptions o)
    {
        var sb = new System.Text.StringBuilder("v").Append(GlbLoader.BakeVersion);
        if (o.AttributeNames != null)
        foreach (var (k, v) in o.AttributeNames.OrderBy(p => p.Key, StringComparer.Ordinal))
            sb.Append('|').Append(k).Append('=').Append(v);
        foreach (var (k, v) in GlbLoader.AttributeNames.OrderBy(p => p.Key, StringComparer.Ordinal))
            sb.Append("|g").Append(k).Append('=').Append(v);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(sb.ToString())))[..8].ToLowerInvariant();
    }

    // ───────────────────────────────────────────── decode (any thread)

    /// <summary>The model of <paramref name="key"/> as a streamed asset (decode queued once on a job worker; any thread), or
    /// null when the catalogue has no file for it. Hold it with <see cref="StreamedAsset.AddRef"/> while chunks use it.</summary>
    public StreamedAsset? Request(AssetKey key, JobPriority? priority = null)
        => Catalog.Locate(key) is { } loc ? Request(loc, priority) : null;

    /// <summary>The model at <paramref name="loc"/> as a streamed asset (any thread).</summary>
    public StreamedAsset Request(AssetLocation loc, JobPriority? priority = null)
    {
        if (_assets.TryGetValue(loc.File, out var a) && !a.Evicted)
            return a;
        a = StreamedAssets.Request(loc.FullPath, priority ?? Options.Priority, () => DecodeFile(loc.FullPath, loc.Sha));
        _assets[loc.File] = a;
        return a;
    }

    /// <summary>Decode <paramref name="key"/>'s model now on this thread (waiting for a queued decode) — a streaming Prepare.</summary>
    public GlbDecoded? Decoded(AssetKey key)
    {
        var a = Request(key);
        if (a == null)
            return null;
        if (!a.IsDecoded && !a.Failed)
            a.Job.Complete();
        return a.Glb;
    }

    /// <summary>The decode behind every request: the bake when it matches, else the GLB (and a bake written for next time).</summary>
    public GlbDecoded DecodeFile(string fullPath, string? sha)
    {
        long t0 = Stopwatch.GetTimestamp();
        string? bake = null;
        if (BakeDir != null)
        {
            sha ??= FileKey(fullPath);
            bake = Path.Combine(BakeDir, sha + "." + _optsKey + ".bdvb");
            if (GlbLoader.ReadBake(bake, _glb) is { } hit)
            {
                Interlocked.Increment(ref BakeHits);
                Count(t0);
                return hit;
            }
            Interlocked.Increment(ref BakeMisses);
        }
        var d = GlbLoader.Decode(fullPath, _glb);
        if (bake != null)
        {
            try
            {
                GlbLoader.WriteBake(d, bake);
                Interlocked.Increment(ref BakesWritten);
            }
            catch (Exception e) { Console.Error.WriteLine($"[assets] bake {bake} not written: {e.Message}"); }
        }
        Count(t0);
        return d;
    }

    private void Count(long t0)
    {
        double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        Interlocked.Increment(ref Decodes);
        double o, n;
        do
        {
            o = DecodeMsTotal;
            n = o + ms;
        } while (Interlocked.CompareExchange(ref DecodeMsTotal, n, o) != o);
    }

    private static string FileKey(string path)
    {
        var fi = new FileInfo(path);
        string s = $"{path}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
        return "f" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(s)))[..15].ToLowerInvariant();
    }

    /// <summary>Queue the decode of every model the catalogue names (of <paramref name="kinds"/>, or all) and return one handle
    /// that completes when they are decoded (any thread). A whole-pack warm-up; streaming games request per chunk instead.</summary>
    public JobHandle Preload(params string[] kinds)
    {
        var handles = new List<JobHandle>();
        foreach (var (file, el, kind) in Catalog.Files(".glb"))
        {
            if (kinds.Length > 0 && Array.IndexOf(kinds, kind) < 0)
                continue;
            var loc = Catalog.Make(new AssetKey(kind, file), el, el, file);
            handles.Add(Request(loc).Job);
        }
        return Jobs.Combine(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(handles));
    }

    /// <summary>Models decoded so far, CPU bytes they hold.</summary>
    public int Loaded
    {
        get
        {
            int n = 0;
            foreach (var a in _assets.Values)
            if (a.IsDecoded && !a.Evicted)
                n++;
            return n;
        }
    }
    public long Bytes
    {
        get
        {
            long b = 0;
            foreach (var a in _assets.Values)
            if (!a.Evicted)
                b += a.Glb?.Bytes ?? 0;
            return b;
        }
    }

    // ───────────────────────────────────────────── main thread: scenes, meshes, clips

    /// <summary>A new instance of <paramref name="key"/>'s model (it holds no reference: streaming holders <c>Request(key)!.AddRef()</c>
    /// while their instances live, then <c>Release()</c>; an asset nobody ever referenced is never evicted): its node tree (skinned meshes over its skeleton, an Animator with
    /// its clips, morph components), sharing meshes / clips / materials with every other instance. Waits for the decode if it is
    /// still running. Uploads not done yet go to <paramref name="fences"/> (await them before showing the node). Null when the
    /// catalogue has no file for the key.</summary>
    public SimObject? Instantiate(AssetKey key, Func<int> nextId, List<GpuFence>? fences = null)
    {
        var a = Request(key);
        if (a == null)
            return null;
        var root = a.Instantiate(nextId, fences);
        return root;
    }

    /// <summary>The drawable parts of <paramref name="key"/>'s model in its own space (shared meshes, material names after the
    /// resolver, the node transforms): what instancing and InstancePool prototypes take. Main thread.</summary>
    public AssetModel? Model(AssetKey key)
    {
        var loc = Catalog.Locate(key);
        if (loc == null)
            return null;
        var d = Decoded(key);
        if (d == null)
            return null;
        var parts = new List<AssetPart>();
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        using var doc = JsonDocument.Parse(d.JsonBytes);
        var nodes = doc.RootElement.TryGetProperty("nodes", out var nj) ? nj : default;
        var mats = doc.RootElement.TryGetProperty("materials", out var mj) ? mj : default;
        var meshesJ = doc.RootElement.TryGetProperty("meshes", out var msj) ? msj : default;
        var world = NodeWorlds(doc.RootElement);
        foreach (var ((node, prim), mesh) in d.PrimitiveMeshes.OrderBy(p => p.Key.Node).ThenBy(p => p.Key.Prim))
        {
            var nodeJ = nodes[node];
            var primJ = meshesJ[nodeJ.GetProperty("mesh").GetInt32()].GetProperty("primitives")[prim];
            if (primJ.TryGetProperty("extras", out var pe) && pe.TryGetProperty("noMaterial", out var nm) && nm.ValueKind == JsonValueKind.True)
                continue;
            string matName = primJ.TryGetProperty("material", out var mi) && mats.ValueKind == JsonValueKind.Array && mats[mi.GetInt32()].TryGetProperty("name", out var mn) ? mn.GetString() ?? "" : "";
            var w = world[node];
            parts.Add(new AssetPart(mesh, matName, w, nodeJ.TryGetProperty("name", out var nn) ? nn.GetString() ?? "" : "", mesh.IsSkinned));
            foreach (var c in Corners(mesh.BoundsMin, mesh.BoundsMax))
            {
                var p = Vector3.Transform(c, w);
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
            }
        }
        return new AssetModel { Location = loc, Parts = parts.ToArray(), BoundsMin = min, BoundsMax = max };
    }

    /// <summary>One mesh for the whole model of <paramref name="key"/> (cached): every primitive's vertices in model space,
    /// concatenated, with a per-vertex float <paramref name="groupAttribute"/> = the primitive's group index (three.js geometry
    /// groups: the exporter's <c>extras.geometry.groups</c> material index when present, else the primitive index) — one draw /
    /// one instance set for a multi-material model whose shader branches on the group (WYRDMARK's vegetation, pieces). Same
    /// vertex layout needed across primitives (skinned or not, colours or not). Main thread (shares the decoded data).</summary>
    public Mesh? MergedMesh(AssetKey key, string? groupAttribute = "aGrp")
    {
        if (_merged.TryGetValue(key, out var cached))
            return cached;
        var d = Decoded(key);
        Mesh? r = d == null ? null : Merge(d, groupAttribute);
        _merged[key] = r;
        return r;
    }

    /// <summary>[wyrdmark-assets] The merge behind <see cref="MergedMesh"/> (any thread: CPU-only result).</summary>
    public static Mesh? Merge(GlbDecoded d, string? groupAttribute = "aGrp")
    {
        using var doc = JsonDocument.Parse(d.JsonBytes);
        var root = doc.RootElement;
        var nodes = root.GetProperty("nodes");
        var meshesJ = root.GetProperty("meshes");
        var world = NodeWorlds(root);
        var list = d.PrimitiveMeshes.OrderBy(p => p.Key.Node).ThenBy(p => p.Key.Prim).ToList();
        if (list.Count == 0)
            return null;
        var first = list[0].Value;
        int stride = first.Stride;
        int vtotal = 0, itotal = 0;
        var kept = new List<(Mesh M, Matrix4x4 W, int Group)>();
        foreach (var ((node, prim), m) in list)
        {
            var mj = meshesJ[nodes[node].GetProperty("mesh").GetInt32()];
            var pj = mj.GetProperty("primitives")[prim];
            if (pj.TryGetProperty("extras", out var pe) && pe.TryGetProperty("noMaterial", out var nm) && nm.ValueKind == JsonValueKind.True)
                continue;
            if (m.Stride != stride || m.IsSkinned != first.IsSkinned || m.HasColors != first.HasColors)
                continue;   // another layout: not mergeable
            int group = prim;
            if (mj.TryGetProperty("extras", out var me) && me.TryGetProperty("geometry", out var g) && g.TryGetProperty("groups", out var gs) && gs.ValueKind == JsonValueKind.Array && prim < gs.GetArrayLength() && gs[prim].GetArrayLength() >= 3)
                group = gs[prim][2].GetInt32();
            else if (pj.TryGetProperty("material", out var pm))
                group = pm.GetInt32();
            kept.Add((m, world[node], group));
            vtotal += m.VertexCount;
            itotal += m.IndexCount;
        }
        var verts = new float[vtotal * stride];
        var idx = new uint[itotal];
        var grp = groupAttribute != null ? new float[vtotal] : null;
        // custom streams present on every part merge too (same name and width)
        if (kept.Count == 0)
            return null;
        var names = kept[0].M.CustomAttributes.Select(a => (a.Name, a.ItemSize)).Where(n => kept.All(k => k.M.GetAttribute(n.Name)?.ItemSize == n.ItemSize)).ToList();
        var custom = names.Select(n => new float[vtotal * n.ItemSize]).ToArray();
        int vo = 0, io = 0;
        foreach (var (m, w, group) in kept)
        {
            var src = m.VertexData;
            src.CopyTo(verts.AsSpan(vo * stride));
            if (!w.IsIdentity)
            {
                Matrix4x4.Invert(w, out var inv);
                var nmx = Matrix4x4.Transpose(inv);
                for (int i = 0; i < m.VertexCount; i++)
                {
                    int o = (vo + i) * stride;
                    var p = Vector3.Transform(new Vector3(verts[o], verts[o + 1], verts[o + 2]), w);
                    var n = Vector3.Normalize(Vector3.TransformNormal(new Vector3(verts[o + 3], verts[o + 4], verts[o + 5]), nmx));
                    verts[o] = p.X;
                    verts[o + 1] = p.Y;
                    verts[o + 2] = p.Z;
                    verts[o + 3] = n.X;
                    verts[o + 4] = n.Y;
                    verts[o + 5] = n.Z;
                }
            }
            if (m.Indices32.Length > 0)
            {
                var s = m.Indices32;
                for (int i = 0; i < s.Length; i++)
                    idx[io + i] = (uint)(s[i] + vo);
            }
            else
            {
                var s = m.Indices16;
                for (int i = 0; i < s.Length; i++)
                    idx[io + i] = (uint)(s[i] + vo);
            }
            if (grp != null)
                Array.Fill(grp, group, vo, m.VertexCount);
            for (int a = 0; a < names.Count; a++)
                m.GetAttribute(names[a].Name)!.Data.AsSpan(0, m.VertexCount * names[a].ItemSize).CopyTo(custom[a].AsSpan(vo * names[a].ItemSize));
            vo += m.VertexCount;
            io += m.IndexCount;
        }
        Mesh r;
        if (vtotal <= 65536)
            r = new Mesh(verts, idx.Select(x => (ushort)x).ToArray(), first.IsSkinned, first.HasColors);
        else
            r = new Mesh(verts, idx, first.IsSkinned, first.HasColors);
        for (int a = 0; a < names.Count; a++)
        {
            var src = kept[0].M.GetAttribute(names[a].Name)!;
            var ma = r.SetAttribute(names[a].Name, custom[a], names[a].ItemSize);
            ma.SourceComponent = src.SourceComponent;
            ma.SourceNormalized = src.SourceNormalized;
            ma.SourceName = src.SourceName;
        }
        if (grp != null)
            r.SetAttribute(groupAttribute!, grp, 1);
        return r;
    }

    /// <summary>The clips of <paramref name="key"/>'s model (shared; bound by joint name).</summary>
    public IReadOnlyList<AnimationClip> Clips(AssetKey key) => Decoded(key)?.Clips ?? (IReadOnlyList<AnimationClip>)Array.Empty<AnimationClip>();

    // ───────────────────────────────────────────── materials

    private Material? ResolveForGlb(string name)
    {
        // the GLB's material names → the game's materials (or the pack's default from the manifest's description)
        if (_materials.TryGetValue(name, out var m))
            return m;
        m = Options.ResolveMaterial?.Invoke(name, this) ?? DefaultMaterial(name);
        _materials[name] = m;
        return m;
    }

    /// <summary>The engine material for a material name of this pack's models (the game's resolver, else
    /// <see cref="DefaultMaterial"/>; cached). Main thread.</summary>
    public Material? Material(string name) => ResolveForGlb(name);

    /// <summary>The description of a material name in the pack's <c>materials</c> manifest (<c>materials[id]</c>; a
    /// <c>prefix:id</c> name falls back to <c>id</c>), or <c>default</c>. Any thread.</summary>
    public JsonElement MaterialParams(string name)
    {
        var m = Catalog.Manifest("materials");
        if (m.ValueKind != JsonValueKind.Object || !m.TryGetProperty("materials", out var mats))
            return default;
        if (mats.TryGetProperty(name, out var e))
            return e;
        int c = name.IndexOf(':');
        return c >= 0 && mats.TryGetProperty(name[(c + 1)..], out e) ? e : default;
    }

    /// <summary>A neutral engine material from a three.js-style description (<see cref="MaterialParams"/>): colour (linear),
    /// opacity / transparent, alpha test (+ alpha to coverage), side, depth write, roughness / metalness, emissive, vertex
    /// colours. No game look: a game's resolver replaces it. Null when the name is not described. Main thread.</summary>
    public Material? DefaultMaterial(string name)
    {
        var p = MaterialParams(name);
        if (p.ValueKind != JsonValueKind.Object)
            return null;
        var c = Vec(p, "color", Vector3.One);
        var mat = Materials.New("pack:" + name, new Color(Lin2Srgb(c.X), Lin2Srgb(c.Y), Lin2Srgb(c.Z), 255));
        bool lit = !(p.TryGetProperty("lit", out var l) && l.ValueKind == JsonValueKind.False);
        if (lit)
            mat.WithPbr(F(p, "metalness", 0f), F(p, "roughness", 1f));
        float alphaTest = F(p, "alphaTest", 0f), opacity = F(p, "opacity", 1f);
        bool transparent = p.TryGetProperty("transparent", out var tr) && tr.ValueKind == JsonValueKind.True;
        if (alphaTest > 0f)
        {
            mat.WithBlend(BlendMode.Cutout);
            mat.AlphaCutoff = alphaTest;
            mat.AlphaToCoverage = p.TryGetProperty("alphaToCoverage", out var a2c) && a2c.ValueKind == JsonValueKind.True;
        }
        else if (transparent || opacity < 1f)
            mat.WithBlend(BlendMode.Alpha);
        if (opacity < 1f)
            mat.Color = new Color(mat.Color.R, mat.Color.G, mat.Color.B, (byte)Math.Clamp((int)(opacity * 255f + 0.5f), 0, 255));
        if (p.TryGetProperty("side", out var sd) && sd.GetString() == "double")
            mat.DoubleSided = true;
        if (p.TryGetProperty("depthWrite", out var dw) && dw.ValueKind == JsonValueKind.False)
            mat.DepthWrite = false;
        var em = Vec(p, "emissive", Vector3.Zero);
        if (em != Vector3.Zero)
        {
            mat.Emissive = em;
            mat.EmissiveIntensity = F(p, "emissiveIntensity", 1f);
        }
        return mat;
    }

    private static float F(JsonElement e, string k, float d) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetSingle() : d;
    private static Vector3 Vec(JsonElement e, string k, Vector3 d)
    {
        if (!e.TryGetProperty(k, out var v) || v.ValueKind != JsonValueKind.Array || v.GetArrayLength() < 3)
            return d;
        return new Vector3(v[0].GetSingle(), v[1].GetSingle(), v[2].GetSingle());
    }
    private static byte Lin2Srgb(float c)
    {
        c = Math.Clamp(c, 0f, 1f);
        float s = c <= 0.0031308f ? c * 12.92f : 1.055f * MathF.Pow(c, 1f / 2.4f) - 0.055f;
        return (byte)Math.Clamp((int)(s * 255f + 0.5f), 0, 255);
    }

    // ───────────────────────────────────────────── textures

    /// <summary>A texture file of the pack (PNG / JPEG, relative path), cached by path; sRGB by default. Main thread.</summary>
    public Texture? Texture(string relativePath, TextureOptions? options = null)
    {
        if (_textures.TryGetValue(relativePath, out var t))
            return t;
        var full = Catalog.FullPath(relativePath);
        t = File.Exists(full) ? TextureArrays.Image(relativePath, full, options ?? TextureOptions.Color) : null;
        _textures[relativePath] = t;
        return t;
    }

    /// <summary>A texture array made once and cached under <paramref name="name"/> (see <see cref="TextureArrays"/>).</summary>
    public Texture? TextureArray(string name, Func<AssetPack, Texture?> make)
    {
        if (_textures.TryGetValue("array:" + name, out var t))
            return t;
        t = make(this);
        _textures["array:" + name] = t;
        return t;
    }

    // ───────────────────────────────────────────── helpers

    /// <summary>three.js object extras of a three-based exporter (<c>visible</c>, <c>castShadow</c> / <c>receiveShadow</c> on the
    /// node's mesh components, <c>frustumCulled</c> on their meshes).</summary>
    public static void ApplyThreeExtras(SimObject so, JsonElement node)
    {
        if (!node.TryGetProperty("extras", out var ex) || ex.ValueKind != JsonValueKind.Object)
            return;
        if (ex.TryGetProperty("visible", out var v) && v.ValueKind == JsonValueKind.False)
            so.Visible = false;
        bool? cast = ex.TryGetProperty("castShadow", out var cs) && cs.ValueKind is JsonValueKind.True or JsonValueKind.False ? cs.GetBoolean() : null;
        bool? recv = ex.TryGetProperty("receiveShadow", out var rs) && rs.ValueKind is JsonValueKind.True or JsonValueKind.False ? rs.GetBoolean() : null;
        bool noCull = ex.TryGetProperty("frustumCulled", out var fc) && fc.ValueKind == JsonValueKind.False;
        foreach (var c in so.Components)
        {
            switch (c)
            {
                case MeshComponent mc:
                    if (cast != null)
                        mc.CastShadows = cast;
                    if (recv != null)
                        mc.ReceiveShadows = recv;
                    if (noCull)
                        mc.Mesh.FrustumCulled = false;
                    break;
                case SkinnedMeshComponent sc:
                    if (cast != null)
                        sc.CastShadows = cast;
                    if (recv != null)
                        sc.ReceiveShadows = recv;
                    if (noCull)
                        sc.Mesh.FrustumCulled = false;
                    break;
            }
        }
    }

    private static IEnumerable<Vector3> Corners(Vector3 a, Vector3 b)
    {
        for (int i = 0; i < 8; i++)
            yield return new Vector3((i & 1) != 0 ? b.X : a.X, (i & 2) != 0 ? b.Y : a.Y, (i & 4) != 0 ? b.Z : a.Z);
    }

    /// <summary>World matrices of a glTF's nodes (scene roots at identity).</summary>
    internal static Matrix4x4[] NodeWorlds(JsonElement root)
    {
        var nodes = root.TryGetProperty("nodes", out var nj) ? nj.EnumerateArray().ToArray() : Array.Empty<JsonElement>();
        var local = new Matrix4x4[nodes.Length];
        var parent = new int[nodes.Length];
        Array.Fill(parent, -1);
        for (int i = 0; i < nodes.Length; i++)
        {
            local[i] = LocalMatrix(nodes[i]);
            if (nodes[i].TryGetProperty("children", out var ch))
            foreach (var c in ch.EnumerateArray())
                parent[c.GetInt32()] = i;
        }
        var world = new Matrix4x4[nodes.Length];
        var done = new bool[nodes.Length];
        Matrix4x4 W(int i)
        {
            if (done[i])
                return world[i];
            world[i] = parent[i] < 0 ? local[i] : local[i] * W(parent[i]);
            done[i] = true;
            return world[i];
        }
        for (int i = 0; i < nodes.Length; i++)
            W(i);
        return world;
    }

    private static Matrix4x4 LocalMatrix(JsonElement n)
    {
        if (n.TryGetProperty("matrix", out var m))
        {
            var f = m.EnumerateArray().Select(x => x.GetSingle()).ToArray();
            return new Matrix4x4(f[0], f[1], f[2], f[3], f[4], f[5], f[6], f[7], f[8], f[9], f[10], f[11], f[12], f[13], f[14], f[15]);
        }
        var t = n.TryGetProperty("translation", out var te) ? new Vector3(te[0].GetSingle(), te[1].GetSingle(), te[2].GetSingle()) : Vector3.Zero;
        var r = n.TryGetProperty("rotation", out var re) ? new Quaternion(re[0].GetSingle(), re[1].GetSingle(), re[2].GetSingle(), re[3].GetSingle()) : Quaternion.Identity;
        var s = n.TryGetProperty("scale", out var se) ? new Vector3(se[0].GetSingle(), se[1].GetSingle(), se[2].GetSingle()) : Vector3.One;
        return Matrix4x4.CreateScale(s) * Matrix4x4.CreateFromQuaternion(r) * Matrix4x4.CreateTranslation(t);
    }
}
