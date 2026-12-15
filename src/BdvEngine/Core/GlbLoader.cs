using System.Numerics;
using System.Text.Json;
using StbImageSharp;

namespace BdvEngine;

/// <summary>
/// Minimal, dependency-free glTF-binary (<c>.glb</c>) loader (Q1 — hand-rolled, no external
/// packages, AOT/iOS-safe). v1 supports the GLB container (JSON + BIN chunks), the node hierarchy
/// → <see cref="SimObject"/> tree, indexed mesh primitives (POSITION / NORMAL / TEXCOORD_0), and
/// <c>pbrMetallicRoughness</c> base-colour factor + embedded base-colour texture.
///
/// v2 adds <b>skins and skeletal animation</b>: JOINTS_0 / WEIGHTS_0, inverse bind matrices, and
/// <c>animations</c> (translation / rotation / scale channels, LINEAR + STEP + CUBICSPLINE with its
/// tangents, and <c>extras.markers</c> as clip marks). A model with clips gets an
/// <see cref="Animator"/> on its root — <c>anim.Play("Walk")</c>. Materials: full metallic-roughness
/// PBR with normal / occlusion / emissive maps, KHR_texture_transform, KHR_materials_emissive_strength,
/// alpha modes and COLOR_0.
///
/// NOT yet (add later behind the same call): morph targets, sparse accessors, external / data-URI
/// buffers, and the remaining KHR extensions.
/// </summary>
public static partial class GlbLoader   // [wyrdmark-streaming] partial: off-thread Decode + main-thread Instantiate (GlbLoader.Stream.cs)
{
    private const uint Magic = 0x46546C67; // "glTF"
    private const uint ChunkJson = 0x4E4F534A; // "JSON"
    private const uint ChunkBin = 0x004E4942; // "BIN\0"

    /// <summary>Load a <c>.glb</c> file into a SimObject tree (one wrapper root over the scene's
    /// nodes). <paramref name="nextId"/> supplies unique object ids (usually the World's counter).</summary>
    /// <param name="resolveMaterial">Optional material remap (three.js "traverse and swap"): called
    /// with each glTF material's <c>name</c>; return a registered <see cref="Material"/> to use it
    /// instead of building one from the file. Lets many models share one material library — one
    /// texture upload, batched draws — while the .glb carries only names.</param>
    /// <summary>
    /// Keep depth writes on imported <c>alphaMode: BLEND</c> materials. Off by default, like three.js's GLTFLoader
    /// (which sets <c>depthWrite = false</c> for BLEND) and the engine's transparent default. Turn it on for models
    /// exported from three.js code, where a <c>transparent: true</c> material kept three's default
    /// <c>depthWrite = true</c> (glTF cannot carry the flag). A material you set up yourself keeps whatever
    /// <see cref="Material.DepthWrite"/> you give it — <c>m.DepthWrite = true</c> on a transparent material is honoured.
    /// </summary>
    public static bool BlendDepthWrite
    {
        get; set;
    }

    public static SimObject Load(string path, Func<int> nextId, Func<string, Material?>? resolveMaterial = null)
        => Parse(File.ReadAllBytes(path), Path.GetFileNameWithoutExtension(path), nextId, resolveMaterial);

    public static SimObject Parse(byte[] glb, string modelName, Func<int> nextId, Func<string, Material?>? resolveMaterial = null)
    {
        var (json, bin) = ReadChunks(glb);
        return ParseCore(json, bin, modelName, nextId, resolveMaterial == null ? null : new GlbOptions { ResolveMaterial = resolveMaterial }, null, null);
    }

    /// <summary>[wyrdmark-assets] <see cref="Parse(byte[], string, Func{int}, Func{string, Material?}?)"/> with load options
    /// (attribute names, material remap, CPU copies).</summary>
    public static SimObject Parse(byte[] glb, string modelName, Func<int> nextId, GlbOptions options)
    {
        var (json, bin) = ReadChunks(glb);
        return ParseCore(json, bin, modelName, nextId, options, null, null);
    }

    /// <summary>[wyrdmark-assets] <see cref="Load(string, Func{int}, Func{string, Material?}?)"/> with load options.</summary>
    public static SimObject Load(string path, Func<int> nextId, GlbOptions options)
        => Parse(File.ReadAllBytes(path), Path.GetFileNameWithoutExtension(path), nextId, options);

    /// <summary>[wyrdmark-streaming] Parse with an optional pre-decoded GLB (<paramref name="pre"/>: meshes built and images
    /// decoded on a worker; textures then upload through <see cref="GpuUploads"/>, every upload's fence into
    /// <paramref name="fences"/>). <paramref name="pre"/> null = the original synchronous path, unchanged.</summary>
    private static SimObject ParseCore(byte[] json, byte[] bin, string modelName, Func<int> nextId, GlbOptions? opts, GlbDecoded? pre, List<GpuFence>? fences)
    {
        t_pre = pre;
        t_fences = fences;
        try
        {
            return ParseCoreInner(json, bin, modelName, nextId, opts, pre, fences);
        }
        finally { t_pre = null; t_fences = null; }
    }

    private static SimObject ParseCoreInner(byte[] json, byte[] bin, string modelName, Func<int> nextId, GlbOptions? opts, GlbDecoded? pre, List<GpuFence>? fences)
    {
        var resolveMaterial = opts?.ResolveMaterial;
        // [wyrdmark-assets] a decoded GLB keeps its parsed JSON: instances do not parse it again
        JsonDocument? ownDoc = pre == null ? JsonDocument.Parse(json) : null;
        using var _ownDoc = ownDoc;
        var root = ownDoc?.RootElement ?? pre!.Doc.RootElement;

        var accessors = Arr(root, "accessors");
        var bufferViews = Arr(root, "bufferViews");
        var meshes = Arr(root, "meshes");
        var nodes = Arr(root, "nodes");
        var materials = Arr(root, "materials");
        var textures = Arr(root, "textures");
        var images = Arr(root, "images");
        var skinsJson = Arr(root, "skins");
        var animsJson = Arr(root, "animations");

        // ── materials → registered engine material names ──
        var matNames = new string[materials.Length];
        for (int i = 0; i < materials.Length; i++)
        {
            if (resolveMaterial != null && materials[i].TryGetProperty("name", out var mn)
                && mn.GetString() is { Length: > 0 } glName && resolveMaterial(glName) is { } shared)
            {
                if (!MaterialManager.TryPeek(shared.Name, out _))
                    MaterialManager.Register(shared);
                matNames[i] = shared.Name;
                continue;
            }
            matNames[i] = BuildMaterial(modelName, i, materials[i], textures, images, bufferViews, bin);
        }

        // ── nodes → SimObjects (transforms + hierarchy first; meshes need the skeleton) ──
        var sims = new SimObject[nodes.Length];
        for (int i = 0; i < nodes.Length; i++)
        {
            var nj = nodes[i];
            string name = nj.TryGetProperty("name", out var nm) ? nm.GetString() ?? $"node{i}" : $"node{i}";
            var so = new SimObject(nextId(), name);
            ApplyTransform(so.Transform, nj);
            sims[i] = so;
        }
        for (int i = 0; i < nodes.Length; i++)
            if (nodes[i].TryGetProperty("children", out var ch))
                foreach (var c in ch.EnumerateArray())
                    sims[i].AddChild(sims[c.GetInt32()]);

        // ── skins → Skin objects over those nodes ──
        var skins = new Skin[skinsJson.Length];
        for (int i = 0; i < skinsJson.Length; i++)
            skins[i] = pre?.InverseBinds != null ? BuildSkin(skinsJson[i], sims, pre.InverseBinds[i]) : BuildSkin(skinsJson[i], sims, accessors, bufferViews, bin);

        // ── meshes → components, now that a node's skin (if any) is known ──
        // A glTF mesh referenced from both a skinned and an unskinned node would need two vertex
        // layouts, so primitives are built per node rather than cached per mesh.
        for (int i = 0; i < nodes.Length; i++)
        {
            if (!nodes[i].TryGetProperty("mesh", out var mi))
                continue;
            Skin? skin = nodes[i].TryGetProperty("skin", out var si) && si.GetInt32() < skins.Length
                ? skins[si.GetInt32()]
                : null;

            int pi = 0;
            var meshJson = meshes[mi.GetInt32()];
            // [wyrdmark-assets] EXT_mesh_gpu_instancing: one InstancedMeshComponent per primitive with the node's instance matrices
            Matrix4x4[]? inst = pre != null ? (pre.Instancing.TryGetValue(i, out var pim) ? pim : null) : ReadInstancing(nodes[i], accessors, bufferViews, bin);
            List<(Mesh, float[], MeshMorphs)>? morphParts = null;
            foreach (var prim in Arr(meshJson, "primitives"))
            {
                if (prim.TryGetProperty("extras", out var pxe) && pxe.TryGetProperty("noMaterial", out var nmEl) && nmEl.ValueKind == JsonValueKind.True)
                {
                    pi++;
                    continue;
                }   // [wyrdmark-assets] (three drew nothing)
                // [wyrdmark-streaming] a pre-decoded GLB brings the primitive's mesh (built on a worker, shared by every instance)
                Mesh mesh;
                string mat;
                if (pre != null && pre.Meshes.TryGetValue((i, pi), out var pm))
                {
                    mesh = pm;
                    mat = prim.TryGetProperty("material", out var mp2) ? matNames[mp2.GetInt32()] : DefaultWhite();
                }
                else
                    (mesh, mat) = BuildPrimitive(prim, accessors, bufferViews, bin, matNames, modelName, skinned: skin != null, opts, meshJson);
                pi++;
                // [wyrdmark-assets] a morphing mesh is per instance: this node blends its own copy
                if (mesh.Morphs != null && inst == null)
                {
                    var own = pre != null ? mesh.CloneForMorphs() : mesh;
                    (morphParts ??= new()).Add((own, mesh.VertexData.ToArray(), mesh.Morphs));
                    mesh = own;
                }
                if (fences != null)
                {
                    var f = GpuUploads.Mesh(mesh);
                    if (!f.IsDone)
                        fences.Add(f);
                }
                if (inst != null)
                {
                    var imc = new InstancedMeshComponent(mesh, MaterialManager.Get(mat), inst.Length);
                    for (int k = 0; k < inst.Length; k++)
                        imc.SetMatrixAt(k, inst[k]);
                    imc.Count = inst.Length;
                    sims[i].AddComponent(imc);
                }
                else if (skin != null && mesh.IsSkinned)
                    sims[i].AddComponent(new SkinnedMeshComponent(mesh, mat, skin));
                else
                    sims[i].AddComponent(new MeshComponent(mesh, mat));
            }
            if (morphParts != null)
                sims[i].AddComponent(new MorphTargets(morphParts, NodeWeights(nodes[i], morphParts[0].Item3)));
        }

        // [wyrdmark-assets] the application's node extras, once each node has its components
        if (opts?.OnNode != null)
        for (int i = 0; i < nodes.Length; i++)
            opts.OnNode(sims[i], nodes[i]);

        // ── scene root → one wrapper SimObject ──
        var wrapper = new SimObject(nextId(), modelName);
        var scenes = Arr(root, "scenes");
        int sceneIdx = root.TryGetProperty("scene", out var sc) ? sc.GetInt32() : 0;
        if (scenes.Length > sceneIdx && scenes[sceneIdx].TryGetProperty("nodes", out var rootNodes))
        {
            foreach (var rn in rootNodes.EnumerateArray())
                wrapper.AddChild(sims[rn.GetInt32()]);
        }
        else
        {
            // No scene list: attach every node that isn't someone's child.
            var isChild = new bool[nodes.Length];
            for (int i = 0; i < nodes.Length; i++)
                if (nodes[i].TryGetProperty("children", out var ch))
                    foreach (var c in ch.EnumerateArray())
                        isChild[c.GetInt32()] = true;
            for (int i = 0; i < nodes.Length; i++)
                if (!isChild[i])
                    wrapper.AddChild(sims[i]);
        }

        // ── animations → an Animator on the model root ──
        if (animsJson.Length > 0)
        {
            var animator = new Animator();
            // [wyrdmark-assets] a decoded GLB builds its clips once (channels bound by joint name: every instance shares them)
            if (pre != null && pre.Clips != null)
            foreach (var c in pre.Clips)
                animator.Add(c);
            else
                for (int i = 0; i < animsJson.Length; i++)
                {
                    var clip = BuildClip(animsJson[i], i, sims, accessors, bufferViews, bin, nodes);
                    if (clip.Channels.Count > 0 || clip.MorphChannels.Count > 0)
                        animator.Add(clip);
                }
            if (animator.ClipNames.Count > 0)
                wrapper.AddComponent(animator);
        }
        return wrapper;
    }

    // ──────────────────────────────────────────────────────────── GLB container
    private static (byte[] json, byte[] bin) ReadChunks(byte[] glb)
    {
        if (glb.Length < 12 || BitConverter.ToUInt32(glb, 0) != Magic)
            throw new InvalidDataException("Not a GLB file (bad magic).");
        // header: magic(4) version(4) length(4)
        int pos = 12;
        byte[]? json = null, bin = null;
        while (pos + 8 <= glb.Length)
        {
            uint len = BitConverter.ToUInt32(glb, pos);
            uint type = BitConverter.ToUInt32(glb, pos + 4);
            pos += 8;
            var data = new byte[len];
            Array.Copy(glb, pos, data, 0, (int)len);
            pos += (int)len;
            if (type == ChunkJson)
                json = TrimJson(data);
            else if (type == ChunkBin)
                bin = data;
        }
        if (json == null)
            throw new InvalidDataException("GLB has no JSON chunk.");
        return (json, bin ?? Array.Empty<byte>());
    }

    // The JSON chunk is 4-byte padded — spec-compliant files use spaces, but be defensive and
    // strip any trailing whitespace / NUL padding so JsonDocument.Parse sees a clean value.
    private static byte[] TrimJson(byte[] d)
    {
        int end = d.Length;
        while (end > 0 && (d[end - 1] is 0x00 or 0x20 or (byte)'\n' or (byte)'\r' or (byte)'\t'))
            end--;
        if (end == d.Length)
            return d;
        var r = new byte[end];
        Array.Copy(d, r, end);
        return r;
    }

    // ──────────────────────────────────────────────────────────── primitives
    private static (Mesh, string) BuildPrimitive(
        JsonElement prim, JsonElement[] accessors, JsonElement[] bufferViews, byte[] bin,
        string[] matNames, string modelName, bool skinned = false, GlbOptions? opts = null, JsonElement meshJson = default)
    {
        var mesh = BuildPrimitiveMesh(prim, accessors, bufferViews, bin, skinned, opts, meshJson);
        string mat;
        if (prim.TryGetProperty("material", out var mp))
            mat = matNames[mp.GetInt32()];
        else
            mat = DefaultWhite();
        return (mesh, mat);
    }

    /// <summary>[wyrdmark-streaming] The primitive's mesh alone: pure CPU (accessors → interleaved vertices, the CPU-only Mesh
    /// constructor), safe on a worker thread.
    /// [wyrdmark-assets] Every attribute of the primitive: the built-in streams (POSITION, NORMAL, TEXCOORD_0, COLOR_0 VEC3/VEC4,
    /// JOINTS_0 + WEIGHTS_0 on a skinned node) are interleaved; every other one (TEXCOORD_1…, COLOR_1…, TANGENT, joints on an
    /// unskinned node, application attributes <c>_NAME</c> of any component type) becomes a named float
    /// <see cref="MeshAttribute"/> with its source type kept (<see cref="MeshAttribute.SourceBytes"/> = the file's exact bytes).
    /// Morph targets → <see cref="Mesh.Morphs"/>. Any component type, normalised or not, strided or sparse.</summary>
    private static Mesh BuildPrimitiveMesh(JsonElement prim, JsonElement[] accessors, JsonElement[] bufferViews, byte[] bin, bool skinned, GlbOptions? opts = null, JsonElement meshJson = default)
    {
        var attrs = prim.GetProperty("attributes");
        float[] pos = ReadAccessor(attrs.GetProperty("POSITION").GetInt32(), accessors, bufferViews, bin, 3, out _);
        int vcount = pos.Length / 3;
        float[]? norm = attrs.TryGetProperty("NORMAL", out var n) ? ReadAccessor(n.GetInt32(), accessors, bufferViews, bin, 3, out _) : null;
        float[]? uv = attrs.TryGetProperty("TEXCOORD_0", out var t) ? ReadAccessor(t.GetInt32(), accessors, bufferViews, bin, 2, out _) : null;

        // A node can claim a skin while its primitive carries no joint data; fall back to a static
        // mesh rather than emitting a skinned one whose weights are all zero.
        float[]? joints = null, weights = null;
        if (skinned && attrs.TryGetProperty("JOINTS_0", out var jEl) && attrs.TryGetProperty("WEIGHTS_0", out var wEl))
        {
            joints = ReadAccessor(jEl.GetInt32(), accessors, bufferViews, bin, 4, out _);   // ubyte/ushort/float
            weights = ReadAccessor(wEl.GetInt32(), accessors, bufferViews, bin, 4, out _);   // float / normalised ubyte / ushort
        }
        bool isSkinned = joints != null && weights != null;

        // COLOR_0: VEC3 or VEC4, float or normalised ubyte/ushort — baked AO, tints, vertex paint.
        float[]? colors = null;
        int colorComps = 0;
        if (attrs.TryGetProperty("COLOR_0", out var cEl))
        {
            colors = ReadAccessor(cEl.GetInt32(), accessors, bufferViews, bin, 0, out var ci);
            colorComps = ci.Components;
        }
        bool hasColors = colors != null;

        int stride = (isSkinned ? Mesh.SkinnedFloatsPerVertex : Mesh.FloatsPerVertex) + (hasColors ? Mesh.ColorFloats : 0);
        var verts = new float[vcount * stride];
        for (int i = 0; i < vcount; i++)
        {
            int o = i * stride;
            verts[o + 0] = pos[i * 3 + 0];
            verts[o + 1] = pos[i * 3 + 1];
            verts[o + 2] = pos[i * 3 + 2];
            verts[o + 3] = norm != null ? norm[i * 3 + 0] : 0f;
            verts[o + 4] = norm != null ? norm[i * 3 + 1] : 1f;
            verts[o + 5] = norm != null ? norm[i * 3 + 2] : 0f;
            verts[o + 6] = uv != null ? uv[i * 2 + 0] : 0f;
            verts[o + 7] = uv != null ? uv[i * 2 + 1] : 0f;
            if (isSkinned)
                for (int c = 0; c < 4; c++)
                {
                    verts[o + 8 + c] = joints![i * 4 + c];
                    verts[o + 12 + c] = weights![i * 4 + c];
                }
            if (hasColors)
            {
                int co = o + stride - Mesh.ColorFloats;
                verts[co + 0] = colors![i * colorComps + 0];
                verts[co + 1] = colors[i * colorComps + 1];
                verts[co + 2] = colors[i * colorComps + 2];
                verts[co + 3] = colorComps == 4 ? colors[i * colorComps + 3] : 1f;
            }
        }

        uint[] idx = prim.TryGetProperty("indices", out var ip)
            ? ReadIndices(ip.GetInt32(), accessors, bufferViews, bin)
            : Trivial(vcount);

        Mesh mesh;
        if (vcount <= 65536)
        {
            var s = new ushort[idx.Length];
            for (int i = 0; i < idx.Length; i++)
                s[i] = (ushort)idx[i];
            mesh = new Mesh(verts, s, isSkinned, hasColors);
        }
        else
            mesh = new Mesh(verts, idx, isSkinned, hasColors);
        if (opts?.KeepCpu == true)
            mesh.CpuCopy = MeshCpuCopy.Keep;

        // [wyrdmark-assets] glTF primitive modes other than triangles
        if (prim.TryGetProperty("mode", out var modeEl) && modeEl.GetInt32() != 4)
            mesh.Primitive = modeEl.GetInt32() switch
            {
                0 => Silk.NET.OpenGL.PrimitiveType.Points,
                1 => Silk.NET.OpenGL.PrimitiveType.Lines,
                2 => Silk.NET.OpenGL.PrimitiveType.LineLoop,
                3 => Silk.NET.OpenGL.PrimitiveType.LineStrip,
                5 => Silk.NET.OpenGL.PrimitiveType.TriangleStrip,
                6 => Silk.NET.OpenGL.PrimitiveType.TriangleFan,
                _ => Silk.NET.OpenGL.PrimitiveType.Triangles,
            };

        // [wyrdmark-assets] every other attribute: a typed custom stream under its engine name
        foreach (var a in attrs.EnumerateObject())
        {
            string gn = a.Name;
            if (gn is "POSITION" or "NORMAL" or "TEXCOORD_0" or "COLOR_0")
                continue;
            if (isSkinned && gn is "JOINTS_0" or "WEIGHTS_0")
                continue;
            var data = ReadAccessor(a.Value.GetInt32(), accessors, bufferViews, bin, 0, out var info);
            if (info.Count != vcount)
            {
                Console.Error.WriteLine($"[glb] attribute {gn}: {info.Count} elements for {vcount} vertices — skipped");
                continue;
            }
            if (info.Components > 4)
            {
                // MAT2/3/4 vertex attributes: one vec4 (or narrower) attribute per column, "<name>0".."<name>N"
                int cols = info.Components == 4 ? 2 : info.Components == 9 ? 3 : 4, rows = cols;
                for (int col = 0; col < cols; col++)
                {
                    var cd = new float[vcount * rows];
                    for (int v = 0; v < vcount; v++)
                    for (int r = 0; r < rows; r++)
                        cd[v * rows + r] = data[v * info.Components + col * rows + r];
                    var ca = mesh.SetAttribute(AttributeName(gn, opts?.AttributeNames) + col, cd, rows);
                    ca.SourceComponent = info.Component;
                    ca.SourceNormalized = info.Normalized;
                    ca.SourceName = gn;
                }
                continue;
            }
            var ma = mesh.SetAttribute(AttributeName(gn, opts?.AttributeNames), data, info.Components);
            ma.SourceComponent = info.Component;
            ma.SourceNormalized = info.Normalized;
            ma.SourceName = gn;
        }

        // [wyrdmark-assets] morph targets (POSITION / NORMAL deltas; exact absolute copies in extras.absTargets when present)
        if (prim.TryGetProperty("targets", out var targets) && targets.ValueKind == JsonValueKind.Array && targets.GetArrayLength() > 0)
        {
            int nt = targets.GetArrayLength();
            var dp = new float[nt][];
            var dn = new float[nt][];
            var abs = new float[nt][];
            JsonElement absList = default;
            bool hasAbs = prim.TryGetProperty("extras", out var pex) && pex.TryGetProperty("absTargets", out absList) && absList.ValueKind == JsonValueKind.Array;
            int k = 0;
            foreach (var tg in targets.EnumerateArray())
            {
                dp[k] = tg.TryGetProperty("POSITION", out var tp) ? ReadAccessor(tp.GetInt32(), accessors, bufferViews, bin, 3, out _) : new float[vcount * 3];
                dn[k] = tg.TryGetProperty("NORMAL", out var tn) ? ReadAccessor(tn.GetInt32(), accessors, bufferViews, bin, 3, out _) : null!;
                if (hasAbs && k < absList.GetArrayLength() && absList[k].TryGetProperty("POSITION", out var ap))
                    abs[k] = ReadAccessor(ap.GetInt32(), accessors, bufferViews, bin, 3, out _);
                k++;
            }
            var names = new string[nt];
            for (int i = 0; i < nt; i++)
                names[i] = "target" + i;
            if (meshJson.ValueKind == JsonValueKind.Object && meshJson.TryGetProperty("extras", out var mex) && mex.TryGetProperty("targetNames", out var tnm) && tnm.ValueKind == JsonValueKind.Array)
            {
                int i = 0;
                foreach (var e in tnm.EnumerateArray())
                {
                    if (i < nt)
                        names[i] = e.GetString() ?? names[i];
                    i++;
                }
            }
            var w0 = new float[nt];
            if (meshJson.ValueKind == JsonValueKind.Object && meshJson.TryGetProperty("weights", out var mw) && mw.ValueKind == JsonValueKind.Array)
            {
                int i = 0;
                foreach (var e in mw.EnumerateArray())
                {
                    if (i < nt)
                        w0[i] = e.GetSingle();
                    i++;
                }
            }
            mesh.Morphs = new MeshMorphs(vcount, names, w0, dp, dn, abs);
            mesh.CpuCopy = MeshCpuCopy.Keep;   // its instances blend from these vertices
        }
        return mesh;
    }

    private static uint[] Trivial(int n)
    {
        var a = new uint[n];
        for (int i = 0; i < n; i++)
            a[i] = (uint)i;
        return a;
    }

    // ──────────────────────────────────────────────────────────── skins + animation

    private static Skin BuildSkin(
        JsonElement skin, SimObject[] sims, JsonElement[] accessors, JsonElement[] bufferViews, byte[] bin)
        => BuildSkin(skin, sims, ReadInverseBinds(skin, accessors, bufferViews, bin));

    /// <summary>[wyrdmark-assets] A skin over the instance's nodes with prebuilt inverse binds (shared by every instance).</summary>
    private static Skin BuildSkin(JsonElement skin, SimObject[] sims, Matrix4x4[] inverseBinds)
    {
        var jointIdx = new List<int>();
        foreach (var j in Arr(skin, "joints"))
            jointIdx.Add(j.GetInt32());
        var joints = new SimObject[jointIdx.Count];
        for (int i = 0; i < jointIdx.Count; i++)
            joints[i] = sims[jointIdx[i]];
        return new Skin(joints, inverseBinds);
    }

    internal static Matrix4x4[] ReadInverseBinds(JsonElement skin, JsonElement[] accessors, JsonElement[] bufferViews, byte[] bin)
    {
        int count = Arr(skin, "joints").Length;
        // inverseBindMatrices is optional; absent means identity (joints already in model space).
        var inv = new Matrix4x4[count];
        if (skin.TryGetProperty("inverseBindMatrices", out var ibm))
        {
            var f = ReadFloats(ibm.GetInt32(), accessors, bufferViews, bin, 16);
            for (int i = 0; i < inv.Length && (i + 1) * 16 <= f.Length; i++)
            {
                int o = i * 16;
                // Same convention as ApplyTransform: glTF's column-major floats read straight into
                // System.Numerics' row-major fields give the row-vector form the engine uses.
                inv[i] = new Matrix4x4(
                    f[o + 0], f[o + 1], f[o + 2], f[o + 3],
                    f[o + 4], f[o + 5], f[o + 6], f[o + 7],
                    f[o + 8], f[o + 9], f[o + 10], f[o + 11],
                    f[o + 12], f[o + 13], f[o + 14], f[o + 15]);
            }
        }
        else
        for (int i = 0; i < inv.Length; i++)
            inv[i] = Matrix4x4.Identity;
        return inv;
    }

    /// <param name="sims">The instance's nodes (channels bound to them), or null: channels bound by joint NAME (a clip built
    /// once for every instance of a decoded GLB).</param>
    internal static AnimationClip BuildClip(
        JsonElement anim, int index, SimObject[]? sims,
        JsonElement[] accessors, JsonElement[] bufferViews, byte[] bin, JsonElement[] nodesJson)
    {
        string name = anim.TryGetProperty("name", out var nm) ? nm.GetString() ?? $"clip{index}" : $"clip{index}";
        var samplersJson = Arr(anim, "samplers");
        var channels = new List<AnimationChannel>();
        var morphs = new List<MorphChannel>();
        string NodeName(int n) => nodesJson[n].TryGetProperty("name", out var nn) ? nn.GetString() ?? $"node{n}" : $"node{n}";

        foreach (var ch in Arr(anim, "channels"))
        {
            if (!ch.TryGetProperty("target", out var target))
                continue;
            if (!target.TryGetProperty("node", out var nodeEl))
                continue;      // no node = nothing to drive
            if (!target.TryGetProperty("path", out var pathEl))
                continue;

            bool isWeights = pathEl.GetString() == "weights";   // [wyrdmark-assets] morph target weights
            var path = pathEl.GetString() switch
            {
                "translation" => AnimationPath.Translation,
                "rotation" => AnimationPath.Rotation,
                "scale" => AnimationPath.Scale,
                _ => (AnimationPath?)null,
            };
            if (path == null && !isWeights)
                continue;

            int si = ch.GetProperty("sampler").GetInt32();
            if (si >= samplersJson.Length)
                continue;
            var sj = samplersJson[si];
            if (isWeights)
            {
                int wn = nodeEl.GetInt32();
                if (wn < 0 || wn >= nodesJson.Length)
                    continue;
                var wt = ReadAccessor(sj.GetProperty("input").GetInt32(), accessors, bufferViews, bin, 1, out _);
                var wv = ReadAccessor(sj.GetProperty("output").GetInt32(), accessors, bufferViews, bin, 1, out _);
                var wmode = sj.TryGetProperty("interpolation", out var wie) ? wie.GetString() switch
                {
                    "STEP" => Interpolation.Step,
                    "CUBICSPLINE" => Interpolation.CubicSpline,
                    _ => Interpolation.Linear
                } : Interpolation.Linear;
                int per = wt.Length == 0 ? 0 : wv.Length / wt.Length / (wmode == Interpolation.CubicSpline ? 3 : 1);
                if (per <= 0)
                    continue;
                morphs.Add(new MorphChannel(sims?[wn], NodeName(wn), new AnimationSampler(wt, wv, per, wmode)));
                continue;
            }

            var mode = sj.TryGetProperty("interpolation", out var ie) ? ie.GetString() switch
            {
                "STEP" => Interpolation.Step,
                "CUBICSPLINE" => Interpolation.CubicSpline,
                _ => Interpolation.Linear,
            } : Interpolation.Linear;

            int comps = path == AnimationPath.Rotation ? 4 : 3;
            float[] times = ReadFloats(sj.GetProperty("input").GetInt32(), accessors, bufferViews, bin, 1);
            float[] values = ReadAsFloats(sj.GetProperty("output").GetInt32(), accessors, bufferViews, bin, comps);

            // CUBICSPLINE keeps its in/value/out tangent triples: the sampler evaluates true Hermite.

            int node = nodeEl.GetInt32();
            if (node < 0 || node >= nodesJson.Length)
                continue;
            var smp = new AnimationSampler(times, values, comps, mode);
            channels.Add(sims != null ? new AnimationChannel(sims[node], path!.Value, smp) : new AnimationChannel(NodeName(node), path!.Value, smp));
        }
        var clip = new AnimationClip(name, channels, morphs);
        // Optional timing markers authored in the exporter: extras.markers as {"hit": 0.42, ...}
        // or [{"name": "hit", "time": 0.42}, ...] — the same marks clip.Mark() sets in code.
        if (anim.TryGetProperty("extras", out var extras) && extras.TryGetProperty("markers", out var markers))
        {
            if (markers.ValueKind == JsonValueKind.Object)
            {
                foreach (var m in markers.EnumerateObject())
                    if (m.Value.ValueKind == JsonValueKind.Number)
                        clip.Mark(m.Name, m.Value.GetSingle());
            }
            else if (markers.ValueKind == JsonValueKind.Array)
            {
                // [wyrdmark-assets] a list keeps repeated names ("step" twice per cycle): every occurrence is an event
                foreach (var m in markers.EnumerateArray())
                    if (m.TryGetProperty("name", out var mn) && m.TryGetProperty("time", out var mt) && mt.ValueKind == JsonValueKind.Number)
                        clip.AddMarker(mn.GetString() ?? "", mt.GetSingle());
            }
        }
        return clip;
    }

    // ──────────────────────────────────────────────────────────── accessors
    // [wyrdmark-assets] both through the general accessor reader (GlbLoader.Accessors.cs): any component type, normalised,
    // strided or sparse
    private static float[] ReadFloats(int accessorIdx, JsonElement[] accessors, JsonElement[] bufferViews, byte[] bin, int comps)
        => ReadAccessor(accessorIdx, accessors, bufferViews, bin, comps, out _);

    /// <summary>Read an accessor as floats, converting the integer component types glTF allows for
    /// JOINTS_0 (ubyte/ushort) and normalised WEIGHTS_0.</summary>
    private static float[] ReadAsFloats(int accessorIdx, JsonElement[] accessors, JsonElement[] bufferViews, byte[] bin, int comps)
        => ReadAccessor(accessorIdx, accessors, bufferViews, bin, comps, out _);

    /// <summary>[wyrdmark-assets] EXT_mesh_gpu_instancing on a node: its instance matrices (the exact <c>extras.instanceMatrices</c>
    /// MAT4 accessor when the exporter wrote one, else TRANSLATION / ROTATION / SCALE), or null.</summary>
    internal static Matrix4x4[]? ReadInstancing(JsonElement node, JsonElement[] accessors, JsonElement[] bufferViews, byte[] bin)
    {
        if (!node.TryGetProperty("extensions", out var ext) || !ext.TryGetProperty("EXT_mesh_gpu_instancing", out var gi))
            return null;
        if (node.TryGetProperty("extras", out var ex) && ex.TryGetProperty("instanceMatrices", out var imEl) && imEl.ValueKind == JsonValueKind.Number)
        {
            var f = ReadAccessor(imEl.GetInt32(), accessors, bufferViews, bin, 16, out var info);
            var r = new Matrix4x4[info.Count];
            for (int i = 0; i < r.Length; i++)
            {
                int o = i * 16;
                r[i] = new Matrix4x4(f[o], f[o + 1], f[o + 2], f[o + 3], f[o + 4], f[o + 5], f[o + 6], f[o + 7], f[o + 8], f[o + 9], f[o + 10], f[o + 11], f[o + 12], f[o + 13], f[o + 14], f[o + 15]);
            }
            return r;
        }
        if (!gi.TryGetProperty("attributes", out var at))
            return null;
        float[]? T = at.TryGetProperty("TRANSLATION", out var te) ? ReadAccessor(te.GetInt32(), accessors, bufferViews, bin, 3, out _) : null;
        float[]? R = at.TryGetProperty("ROTATION", out var re) ? ReadAccessor(re.GetInt32(), accessors, bufferViews, bin, 4, out _) : null;
        float[]? S = at.TryGetProperty("SCALE", out var se) ? ReadAccessor(se.GetInt32(), accessors, bufferViews, bin, 3, out _) : null;
        int n = T != null ? T.Length / 3 : R != null ? R.Length / 4 : S != null ? S.Length / 3 : 0;
        var m = new Matrix4x4[n];
        for (int i = 0; i < n; i++)
        {
            var s = S != null ? new Vector3(S[i * 3], S[i * 3 + 1], S[i * 3 + 2]) : Vector3.One;
            var q = R != null ? new Quaternion(R[i * 4], R[i * 4 + 1], R[i * 4 + 2], R[i * 4 + 3]) : Quaternion.Identity;
            var t = T != null ? new Vector3(T[i * 3], T[i * 3 + 1], T[i * 3 + 2]) : Vector3.Zero;
            m[i] = Matrix4x4.CreateScale(s) * Matrix4x4.CreateFromQuaternion(q) * Matrix4x4.CreateTranslation(t);
        }
        return m;
    }

    /// <summary>[wyrdmark-assets] A node's morph weights: its own <c>weights</c>, else the mesh's defaults.</summary>
    private static float[] NodeWeights(JsonElement node, MeshMorphs morphs)
    {
        var w = (float[])morphs.DefaultWeights.Clone();
        if (node.TryGetProperty("weights", out var nw) && nw.ValueKind == JsonValueKind.Array)
        {
            int i = 0;
            foreach (var e in nw.EnumerateArray())
            {
                if (i < w.Length)
                    w[i] = e.GetSingle();
                i++;
            }
        }
        return w;
    }

    private static uint[] ReadIndices(int accessorIdx, JsonElement[] accessors, JsonElement[] bufferViews, byte[] bin)
    {
        var acc = accessors[accessorIdx];
        int count = acc.GetProperty("count").GetInt32();
        int compType = acc.GetProperty("componentType").GetInt32();     // 5121 ubyte / 5123 ushort / 5125 uint
        int accOffset = acc.TryGetProperty("byteOffset", out var ao) ? ao.GetInt32() : 0;
        var bv = bufferViews[acc.GetProperty("bufferView").GetInt32()];
        int bvOffset = bv.TryGetProperty("byteOffset", out var bo) ? bo.GetInt32() : 0;
        int baseOff = bvOffset + accOffset;

        var outp = new uint[count];
        int size = compType switch
        {
            5121 => 1,
            5123 => 2,
            5125 => 4,
            _ => throw new NotSupportedException($"glb: index componentType {compType}")
        };
        for (int i = 0; i < count; i++)
        {
            int p = baseOff + i * size;
            outp[i] = size switch
            {
                1 => bin[p],
                2 => BitConverter.ToUInt16(bin, p),
                _ => BitConverter.ToUInt32(bin, p),
            };
        }
        return outp;
    }

    // ──────────────────────────────────────────────────────────── transforms
    private static void ApplyTransform(Transform tr, JsonElement node)
    {
        if (node.TryGetProperty("matrix", out var mEl))
        {
            Span<float> g = stackalloc float[16];
            int i = 0;
            foreach (var v in mEl.EnumerateArray())
                g[i++] = v.GetSingle();
            // glTF stores column-major (column-vector math); loading the 16 floats straight into
            // System.Numerics' row-major fields yields the row-vector equivalent the engine uses.
            var s = new Matrix4x4(
                g[0], g[1], g[2], g[3],
                g[4], g[5], g[6], g[7],
                g[8], g[9], g[10], g[11],
                g[12], g[13], g[14], g[15]);
            if (Matrix4x4.Decompose(s, out var scale, out var rot, out var trans))
            {
                tr.Position = trans;
                tr.Orientation = rot;
                tr.UseOrientation = true;
                tr.Scale = scale;
            }
            return;
        }

        if (node.TryGetProperty("translation", out var tEl))
            tr.Position = Vec3(tEl);
        if (node.TryGetProperty("scale", out var sEl))
            tr.Scale = Vec3(sEl);
        if (node.TryGetProperty("rotation", out var rEl))
        {
            Span<float> q = stackalloc float[4];
            int i = 0;
            foreach (var v in rEl.EnumerateArray())
                q[i++] = v.GetSingle();
            tr.Orientation = new Quaternion(q[0], q[1], q[2], q[3]);   // glTF [x,y,z,w] == System.Numerics
            tr.UseOrientation = true;
        }
    }

    private static Vector3 Vec3(JsonElement a)
    {
        Span<float> v = stackalloc float[3];
        int i = 0;
        foreach (var e in a.EnumerateArray())
        {
            if (i < 3)
                v[i] = e.GetSingle();
            i++;
        }
        return new Vector3(v[0], v[1], v[2]);
    }

    // ──────────────────────────────────────────────────────────── materials
    private static string BuildMaterial(
        string modelName, int index, JsonElement mat,
        JsonElement[] textures, JsonElement[] images, JsonElement[] bufferViews, byte[] bin)
    {
        string name = $"{modelName}_mat{index}";
        if (Registered(name))
            return name;

        var color = Color.White;
        Texture? baseTex = null, ormTex = null, normalTex = null, emissiveTex = null;
        Vector2 uvScale = Vector2.One, uvOffset = Vector2.Zero;
        float metallic = 1f, roughness = 1f;   // glTF defaults
        bool doubleSided = mat.TryGetProperty("doubleSided", out var ds) && ds.GetBoolean();

        // One decoded texture per (image, colour space), shared by every material in the file.
        Texture? Tex(JsonElement info, bool srgb)
        {
            if (!info.TryGetProperty("index", out var ti))
                return null;
            ReadTextureTransform(info, ref uvScale, ref uvOffset);
            return LoadTexture($"{modelName}_tex{ti.GetInt32()}{(srgb ? "_srgb" : "")}", textures[ti.GetInt32()], images, bufferViews, bin, srgb);
        }

        if (mat.TryGetProperty("pbrMetallicRoughness", out var pbr))
        {
            if (pbr.TryGetProperty("baseColorFactor", out var bcf))
            {
                Span<float> c = stackalloc float[4] { 1, 1, 1, 1 };
                int i = 0;
                foreach (var v in bcf.EnumerateArray())
                {
                    if (i < 4)
                        c[i] = v.GetSingle();
                    i++;
                }
                // Factors are linear; Color bytes are what the shader multiplies, so store as-is.
                color = new Color(F2B(c[0]), F2B(c[1]), F2B(c[2]), F2B(c[3]));
            }
            if (pbr.TryGetProperty("metallicFactor", out var mf))
                metallic = mf.GetSingle();
            if (pbr.TryGetProperty("roughnessFactor", out var rf))
                roughness = rf.GetSingle();
            if (pbr.TryGetProperty("baseColorTexture", out var bct))
                baseTex = Tex(bct, srgb: true);
            if (pbr.TryGetProperty("metallicRoughnessTexture", out var mrt))
                ormTex = Tex(mrt, srgb: false);
        }
        if (mat.TryGetProperty("normalTexture", out var nt))
            normalTex = Tex(nt, srgb: false);
        // glTF keeps occlusion in its own slot but nearly always in the same image as
        // metallicRoughness (R channel); the surface shader reads R from the ORM map.
        if (ormTex == null && mat.TryGetProperty("occlusionTexture", out var ot))
            ormTex = Tex(ot, srgb: false);
        if (mat.TryGetProperty("emissiveTexture", out var et))
            emissiveTex = Tex(et, srgb: true);

        var emissive = Vector3.Zero;
        if (mat.TryGetProperty("emissiveFactor", out var ef))
            emissive = Vec3(ef);
        float emissiveStrength = 1f;
        if (mat.TryGetProperty("extensions", out var ext) &&
            ext.TryGetProperty("KHR_materials_emissive_strength", out var es) &&
            es.TryGetProperty("emissiveStrength", out var esv))
            emissiveStrength = esv.GetSingle();

        Materials3D.EnsureWhiteTexture();
        var m = new Material(name, Materials3D.WhiteTexture, color);
        MaterialManager.Register(m);
        if (baseTex != null)
            m.SetDiffuseTexture(baseTex);
        if (normalTex != null)
        {
            float scale = nt.TryGetProperty("scale", out var sc) ? sc.GetSingle() : 1f;
            m.SetNormalTexture(normalTex, scale);
        }
        if (ormTex != null)
            m.SetOrmTexture(ormTex);
        if (emissiveTex != null)
            m.SetEmissiveTexture(emissiveTex);
        m.Emissive = emissive;
        m.EmissiveIntensity = emissiveStrength;
        m.Shading = MaterialShading.Pbr;      // imported glTF materials render PBR
        m.Metallic = metallic;
        m.Roughness = roughness;
        m.DoubleSided = doubleSided;
        m.UvScale = uvScale;
        m.UvOffset = uvOffset;

        string alphaMode = mat.TryGetProperty("alphaMode", out var am) ? am.GetString() ?? "OPAQUE" : "OPAQUE";
        if (alphaMode == "MASK")
        {
            m.Blend = BlendMode.Cutout;
            m.AlphaCutoff = mat.TryGetProperty("alphaCutoff", out var ac) ? ac.GetSingle() : 0.5f;
            m.CastShadows = true;
        }
        else if (alphaMode == "BLEND")
        {
            m.Blend = BlendMode.Alpha;
            m.CastShadows = false;
            if (BlendDepthWrite)
                m.DepthWrite = true;
        }
        else
        {
            m.Blend = BlendMode.Opaque;
            m.CastShadows = true;
        }
        return name;
    }

    /// <summary>KHR_texture_transform (three.js exports texture.repeat/offset this way).</summary>
    private static void ReadTextureTransform(JsonElement info, ref Vector2 scale, ref Vector2 offset)
    {
        if (!info.TryGetProperty("extensions", out var ext) || !ext.TryGetProperty("KHR_texture_transform", out var tt))
            return;
        if (tt.TryGetProperty("scale", out var s))
        {
            var a = s.EnumerateArray().ToArray();
            scale = new Vector2(a[0].GetSingle(), a[1].GetSingle());
        }
        if (tt.TryGetProperty("offset", out var o))
        {
            var a = o.EnumerateArray().ToArray();
            offset = new Vector2(a[0].GetSingle(), a[1].GetSingle());
        }
    }

    private static readonly Dictionary<string, Texture> _texCache = new();

    private static Texture? LoadTexture(string name, JsonElement texture, JsonElement[] images, JsonElement[] bufferViews, byte[] bin, bool srgb)
    {
        if (_texCache.TryGetValue(name, out var cached))
        {
            if (t_fences != null && _texFences.TryGetValue(name, out var tf) && !tf.IsDone)
                t_fences.Add(tf);   // [wyrdmark-streaming]
            return cached;
        }
        if (!texture.TryGetProperty("source", out var srcEl))
            return null;
        // [wyrdmark-streaming] decoded on a worker: a blank texture now, its texels through GpuUploads (the fence joins the load's)
        if (t_pre != null && t_pre.Images.TryGetValue(srcEl.GetInt32(), out var pimg))
        {
            var ptex = Texture.CreateBlank(name, pimg.Width, pimg.Height);
            var pf = GpuUploads.TextureInto(ptex, pimg.Width, pimg.Height, pimg.Data, srgb ? TextureOptions.Color : TextureOptions.Data);
            _texCache[name] = ptex;
            if (!pf.IsDone)
            {
                _texFences[name] = pf;
                t_fences?.Add(pf);
            }
            return ptex;
        }
        var image = images[srcEl.GetInt32()];
        if (!image.TryGetProperty("bufferView", out var bvEl))
            return null;   // v1: embedded images only

        var bv = bufferViews[bvEl.GetInt32()];
        int off = bv.TryGetProperty("byteOffset", out var bo) ? bo.GetInt32() : 0;
        int len = bv.GetProperty("byteLength").GetInt32();
        var imgBytes = new byte[len];
        Array.Copy(bin, off, imgBytes, 0, len);

        var decoded = ImageResult.FromMemory(imgBytes, ColorComponents.RedGreenBlueAlpha);
        // 3D surfaces want repeat + trilinear mipmaps + anisotropy; colour maps are sRGB.
        var tex = Texture.Create(name, decoded.Width, decoded.Height, decoded.Data, srgb ? TextureOptions.Color : TextureOptions.Data);
        _texCache[name] = tex;
        return tex;
    }

    // ──────────────────────────────────────────────────────────── helpers
    private static byte F2B(float f) => (byte)Math.Clamp((int)(f * 255f + 0.5f), 0, 255);

    private static readonly HashSet<string> _registered = new();
    private static bool Registered(string name) => !_registered.Add(name);

    private static string DefaultWhite()
    {
        const string n = "__glb_white";
        Materials3D.Solid(n, Color.White);   // idempotent
        return n;
    }

    private static JsonElement[] Arr(JsonElement obj, string prop)
        => obj.TryGetProperty(prop, out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray().ToArray()
            : Array.Empty<JsonElement>();
}
