// [wyrdmark-streaming] GLB loading split for streaming: Decode (any thread: file bytes → JSON, meshes built with the CPU-only
// Mesh constructor, embedded images decoded to RGBA) and Instantiate (main thread: materials, nodes, skins, clips; the
// meshes and texels go through GpuUploads, each upload's fence returned so a streamed chunk is shown only when its model is
// on the GPU). Repeated Instantiate of one decoded GLB shares its meshes, materials and textures (they instance).
// Doc: docs/native/streaming.md §5.
using System.Numerics;
using System.Text.Json;
using StbImageSharp;

namespace BdvEngine;

/// <summary>[wyrdmark-streaming] A GLB decoded off the main thread (<see cref="GlbLoader.Decode"/>): what
/// <see cref="GlbLoader.Instantiate"/> needs, with the expensive work done — file read, JSON, accessor reads, interleaving,
/// bounds, PNG/JPEG decode. Immutable once made; instantiate it any number of times.</summary>
public sealed class GlbDecoded
{
    public string Name
    {
        get;
    }
    internal readonly byte[] Json;
    internal byte[] Bin;   // [wyrdmark-assets] dropped (empty) once everything that reads it is prebuilt
    /// <summary>[wyrdmark-assets] Per skin, its inverse bind matrices (prebuilt: instances need no accessor reads).</summary>
    internal Matrix4x4[][]? InverseBinds;
    /// <summary>[wyrdmark-assets] Per node with EXT_mesh_gpu_instancing, its instance matrices.</summary>
    internal readonly Dictionary<int, Matrix4x4[]> Instancing = new();
    /// <summary>[wyrdmark-assets] True when the GLB's binary chunk was released (every reader of it prebuilt).</summary>
    public bool BinReleased => Bin.Length == 0;
    internal readonly Dictionary<(int Node, int Prim), Mesh> Meshes = new();
    internal readonly Dictionary<int, ImageResult> Images = new();
    /// <summary>[wyrdmark-assets] The clips, built once on the worker with channels bound by joint name (null: node names repeat,
    /// so each instance builds its own node-bound clips).</summary>
    public AnimationClip[]? Clips
    {
        get; internal set;
    }
    /// <summary>[wyrdmark-assets] The options it was decoded with (attribute names; the material remap used by Instantiate).</summary>
    public GlbOptions? Options
    {
        get; internal set;
    }
    /// <summary>Every mesh of the model (shared by all its instances).</summary>
    public IEnumerable<Mesh> AllMeshes => Meshes.Values;
    internal readonly Dictionary<int, int> MeshNode = new();   // glTF mesh → the first node that uses it
    /// <summary>[wyrdmark-assets] The engine meshes of glTF mesh <paramref name="gltfMesh"/>, one per primitive in order (the
    /// primitives of the first node that uses it); empty when no node does.</summary>
    public Mesh[] MeshPrimitives(int gltfMesh)
    {
        if (!MeshNode.TryGetValue(gltfMesh, out int node))
            return Array.Empty<Mesh>();
        var r = new List<Mesh>();
        for (int p = 0; Meshes.TryGetValue((node, p), out var m); p++)
            r.Add(m);
        return r.ToArray();
    }
    /// <summary>[wyrdmark-assets] The node index → its primitives' meshes.</summary>
    public IReadOnlyDictionary<(int Node, int Prim), Mesh> PrimitiveMeshes => Meshes;
    private JsonDocument? _doc;
    /// <summary>[wyrdmark-assets] The parsed JSON, made once (instances read it; JsonDocument reads are thread-safe).</summary>
    internal JsonDocument Doc
    {
        get
        {
            var d = Volatile.Read(ref _doc);
            if (d != null)
                return d;
            d = JsonDocument.Parse(Json);
            return Interlocked.CompareExchange(ref _doc, d, null) ?? d;
        }
    }
    /// <summary>[wyrdmark-assets] The GLB's JSON chunk (UTF-8).</summary>
    public ReadOnlyMemory<byte> JsonBytes => Json;
    /// <summary>CPU bytes held (vertices, indices, decoded texels): what the asset costs until uploaded and released.</summary>
    public long Bytes
    {
        get; internal set;
    }
    /// <summary>Worker milliseconds the decode took.</summary>
    public double DecodeMs
    {
        get; internal set;
    }
    internal GlbDecoded(string name, byte[] json, byte[] bin)
    {
        Name = name;
        Json = json;
        Bin = bin;
    }

}

public static partial class GlbLoader
{
    [ThreadStatic] private static GlbDecoded? t_pre;
    [ThreadStatic] private static List<GpuFence>? t_fences;
    private static readonly Dictionary<string, GpuFence> _texFences = new();

    /// <summary>[wyrdmark-streaming] Read and decode a <c>.glb</c> on any thread (a streaming Prepare, a <see cref="Jobs.Run"/>).</summary>
    public static GlbDecoded Decode(string path) => Decode(File.ReadAllBytes(path), Path.GetFileNameWithoutExtension(path));

    /// <summary>[wyrdmark-assets] <see cref="Decode(string)"/> with load options.</summary>
    public static GlbDecoded Decode(string path, GlbOptions? options) => Decode(File.ReadAllBytes(path), Path.GetFileNameWithoutExtension(path), options);

    /// <summary>[wyrdmark-streaming] Decode GLB bytes on any thread: no engine object but CPU-only meshes is made.</summary>
    public static GlbDecoded Decode(byte[] glb, string modelName) => Decode(glb, modelName, null);

    /// <summary>[wyrdmark-assets] Decode with load options (any thread).</summary>
    public static GlbDecoded Decode(byte[] glb, string modelName, GlbOptions? options)
    {
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        var (json, bin) = ReadChunks(glb);
        var d = new GlbDecoded(modelName, json, bin) { Options = options };
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var accessors = Arr(root, "accessors");
        var bufferViews = Arr(root, "bufferViews");
        var meshes = Arr(root, "meshes");
        var nodes = Arr(root, "nodes");
        var skins = Arr(root, "skins");
        var images = Arr(root, "images");
        long bytes = 0;
        for (int i = 0; i < nodes.Length; i++)
        {
            if (!nodes[i].TryGetProperty("mesh", out var mi))
                continue;
            bool skinned = nodes[i].TryGetProperty("skin", out var si) && si.GetInt32() < skins.Length;   // as Parse decides
            d.MeshNode.TryAdd(mi.GetInt32(), i);
            int pi = 0;
            foreach (var prim in Arr(meshes[mi.GetInt32()], "primitives"))
            {
                var m = BuildPrimitiveMesh(prim, accessors, bufferViews, bin, skinned, options, meshes[mi.GetInt32()]);
                d.Meshes[(i, pi++)] = m;
                bytes += m.UploadBytes;
            }
        }
        // [wyrdmark-assets] skins and instancing prebuilt, so instances read nothing from the binary chunk
        if (skins.Length > 0)
        {
            d.InverseBinds = new Matrix4x4[skins.Length][];
            for (int k = 0; k < skins.Length; k++)
                d.InverseBinds[k] = ReadInverseBinds(skins[k], accessors, bufferViews, bin);
        }
        for (int i = 0; i < nodes.Length; i++)
            if (ReadInstancing(nodes[i], accessors, bufferViews, bin) is { } im)
                d.Instancing[i] = im;
        for (int k = 0; k < images.Length; k++)
        {
            if (!images[k].TryGetProperty("bufferView", out var bvEl))
                continue;   // embedded images only (as LoadTexture)
            var bv = bufferViews[bvEl.GetInt32()];
            int off = bv.TryGetProperty("byteOffset", out var bo) ? bo.GetInt32() : 0;
            int len = bv.GetProperty("byteLength").GetInt32();
            var img = ImageResult.FromMemory(bin.AsSpan(off, len).ToArray(), ColorComponents.RedGreenBlueAlpha);
            d.Images[k] = img;
            bytes += img.Data.Length;
        }
        // [wyrdmark-assets] clips once, bound by joint name, when node names are unique (every instance shares them)
        var anims = Arr(root, "animations");
        if (anims.Length > 0)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            bool unique = true;
            for (int i = 0; i < nodes.Length && unique; i++)
                unique = seen.Add(nodes[i].TryGetProperty("name", out var nn) ? nn.GetString() ?? $"node{i}" : $"node{i}");
            if (unique)
            {
                var clips = new List<AnimationClip>(anims.Length);
                for (int i = 0; i < anims.Length; i++)
                {
                    var c = BuildClip(anims[i], i, null, accessors, bufferViews, bin, nodes);
                    if (c.Channels.Count > 0 || c.MorphChannels.Count > 0)
                    {
                        clips.Add(c);
                        bytes += c.KeyBytes;
                    }
                }
                d.Clips = clips.ToArray();
            }
        }
        // [wyrdmark-assets] nothing reads the binary chunk any more (meshes, images, skins, instancing, clips prebuilt): drop it
        if (anims.Length == 0 || d.Clips != null)
        {
            bool allImages = true;
            for (int k = 0; k < images.Length; k++)
            if (!d.Images.ContainsKey(k))
                allImages = false;
            if (allImages)
                d.Bin = Array.Empty<byte>();
        }
        d.Bytes = bytes;
        d.DecodeMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        return d;
    }

    /// <summary>[wyrdmark-streaming] Make the model's node tree from a decoded GLB (main thread). Its meshes and textures are
    /// queued in <see cref="GpuUploads"/> (shared with earlier instances: queued once); the fences of what is not on the GPU
    /// yet are added to <paramref name="fences"/> — await them (a streaming Build: <c>b.Await</c>) before showing the model.
    /// Same tree, components, materials and clips as <see cref="Parse"/>.</summary>
    public static SimObject Instantiate(GlbDecoded decoded, Func<int> nextId, List<GpuFence>? fences = null, Func<string, Material?>? resolveMaterial = null)
    {
        ArgumentNullException.ThrowIfNull(decoded);
        var o = decoded.Options;
        if (resolveMaterial != null)
            o = new GlbOptions { AttributeNames = o?.AttributeNames, KeepCpu = o?.KeepCpu, OnNode = o?.OnNode, ResolveMaterial = resolveMaterial };
        return ParseCore(decoded.Json, decoded.Bin, decoded.Name, nextId, o, decoded, fences ?? new List<GpuFence>());
    }
}
