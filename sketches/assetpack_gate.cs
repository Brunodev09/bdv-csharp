#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [wyrdmark-assets] The GPU half of tools/check_assetpack.cs on the exported WYRDMARK pack (docs/native/assets.md):
//   --checks   texture arrays texel-equal after upload (swatch raw file, ground stacked PNG; immediate + GpuUploads budget),
//              mips filtered in linear space, morph targets, Parse == streamed Instantiate (data and pixels), upload footprint
//   --lineup creatures|pieces|hero|items   a lineup of exported models under a neutral studio light (raw export, neutral material:
//              swatch albedo × vertex tint, no game look) → --shot
//   dotnet run -c Release sketches/assetpack_gate.cs -- --checks --exit-after 40
//   dotnet run -c Release sketches/assetpack_gate.cs -- --lineup creatures --shot out.png --size 1600x900 --nostats
using System.Numerics;
using System.Text.Json;
using BdvEngine;

var cli = Environment.GetCommandLineArgs();
string? Arg(string k) { int i = Array.IndexOf(cli, k); return i >= 0 && i + 1 < cli.Length ? cli[i + 1] : null; }
string root = Arg("--pack") ?? Path.Combine(Environment.GetEnvironmentVariable("HOME")!, "Desktop/Work/bdv-architect/wyrdmark/port-assets");
bool checks = cli.Contains("--checks");
string? lineup = Arg("--lineup");
var names = new Dictionary<string, string> { ["_AMAT"] = "aMat", ["_ATINT"] = "aTint", ["_SKININDEX"] = "skinIndex", ["_SKINWEIGHT"] = "skinWeight" };
AssetPack? pack = null; Texture? swatches = null; SurfaceHook? hook = null, foliageHook = null;
int frame = 0; long peak0 = 0; World? W = null;
var fails = new List<string>();
void Check(string name, bool ok, string detail) { Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {name}: {detail}"); if (!ok) fails.Add(name); }

// The preview look (NOT the game's look: that is the port's wm/* surface hooks): swatch texel by aMat.x × the vertex tint,
// foliage cut out by the swatch alpha. Everything else neutral PBR under a studio rig.
Material Preview(string name, AssetPack p)
{
    var desc = p.MaterialParams(name);
    var patch = desc.ValueKind == JsonValueKind.Object && desc.TryGetProperty("patch", out var pa) && pa.ValueKind == JsonValueKind.Array ? pa.EnumerateArray().Select(x => x.GetString()).ToHashSet() : new HashSet<string?>();
    var m = p.DefaultMaterial(name) ?? Materials.New("preview:" + name, Color.White).WithPbr(0, 0.9f);
    if (patch.Contains("swatch")) m.WithSurfaceHook(patch.Contains("foliage") ? foliageHook : hook).Set("uSwatches", swatches!);
    if (patch.Contains("foliage")) { m.WithBlend(BlendMode.Cutout); m.AlphaCutoff = 0.5f; m.DoubleSided = true; }
    return m;
}

Sketch.Run(
    setup: w =>
    {
        W = w;
        peak0 = ProcessMemory.PhysFootprintPeak;
        // ── the swatch array, from the manifest's description (raw layer-major file, its sampler) ──
        var cat = AssetCatalog.Open(root);
        var sw = cat.Manifest("swatches").GetProperty("swatches");
        int size = sw.GetProperty("size").GetInt32(), layers = sw.GetProperty("layers").GetInt32();
        var raw = File.ReadAllBytes(cat.FullPath(sw.GetProperty("rawFile").GetString()!));
        var so = TextureArrays.Options(sw.GetProperty("sampler"));
        long tu = System.Diagnostics.Stopwatch.GetTimestamp();
        swatches = TextureArrays.FromRaw("wm.swatches", raw, size, size, layers, so);
        Console.WriteLine($"[assets] swatch array {layers} × {size}² uploaded in {System.Diagnostics.Stopwatch.GetElapsedTime(tu).TotalMilliseconds:F1} ms (srgb {so.Srgb}, mag {so.MagFilter}, min {so.MinFilter}, mips {so.Mipmaps}, aniso {so.Anisotropy})");
        hook = new SurfaceHook("assets_preview")
        {
            Attributes = "vec3 aMat;", Varyings = "vec3 vMat; vec2 vSwUv;", Uniforms = "uniform sampler2DArray uSwatches;",
            Vertex = "vMat = aMat; vSwUv = a_uv;",
            Fragment = "{ vec4 swc = texture(uSwatches, vec3(vSwUv, vMat.x + 0.1)); albedo *= swc.rgb; }",
        };
        foliageHook = new SurfaceHook("assets_preview_foliage")
        {
            Attributes = "vec3 aMat;", Varyings = "vec3 vMat; vec2 vSwUv;", Uniforms = "uniform sampler2DArray uSwatches;",
            Vertex = "vMat = aMat; vSwUv = a_uv;",
            Fragment = "{ vec4 swc = texture(uSwatches, vec3(vSwUv, vMat.x + 0.1)); albedo *= swc.rgb; alpha *= swc.a; }",
        };
        pack = AssetPack.Open(root, new AssetPackOptions { AttributeNames = names, ResolveMaterial = (n, p) => Preview(n, p), KeepCpu = true });

        var env = w.Environment;
        env.Sky = new Vector3(0.34f, 0.35f, 0.37f);
        env.Ambient = new Vector3(0.42f, 0.42f, 0.44f);
        env.Sun.Direction = -Vector3.Normalize(new Vector3(-0.45f, 0.8f, 0.55f));
        env.Sun.Color = new Vector3(1.0f, 0.98f, 0.95f) * 2.4f;
        env.Shadows.Enabled = true; env.Shadows.Cascades = 2; env.Shadows.MaxDistance = 80; env.Shadows.Resolution = 2048;
        w.Add(Primitives.Plane(400)).Material(Materials.New("studio_floor", new Color(120, 120, 124)).WithPbr(0, 0.95f));

        if (checks) RunChecks(w, cat, raw, size, layers, so);
        if (lineup != null) BuildLineup(w, lineup);
    },
    update: (w, dt) =>
    {
        frame++;
        if (frame == 30 && checks)
        {
            Console.WriteLine($"[upload-mem] footprint {ProcessMemory.PhysFootprint >> 20} MB, peak {ProcessMemory.PhysFootprintPeak >> 20} MB (+{(ProcessMemory.PhysFootprintPeak - peak0) >> 20} MB over the start)");
            Console.WriteLine(fails.Count == 0 ? "ASSETGPU PASS" : $"ASSETGPU FAIL ({string.Join(", ", fails)})");
        }
    },
    title: "WYRDMARK asset pack");

void RunChecks(World w, AssetCatalog cat, byte[] raw, int size, int layers, TextureOptions so)
{
    // T1 texel-equal swatch array (immediate upload)
    int lb = size * size * 4, exact = 0;
    for (int l = 0; l < layers; l++) if (swatches!.ReadLayer(l).AsSpan().SequenceEqual(raw.AsSpan(l * lb, lb))) exact++;
    Check("T1 swatch array texel-equal on the GPU", exact == layers, $"{exact} / {layers} layers read back == the raw file ({(Gfx.Rhi != null ? "webgpu" : "gl")})");
    // T2 mips in linear space: level 1 vs a CPU box filter of level 0 in linear light (sRGB decode → mean → encode)
    int worst = 0; long over1 = 0, texels = 0;
    for (int l = 0; l < layers; l += 7)
    {
        var mip1 = swatches!.ReadLayer(l, 1);
        for (int y = 0; y < size / 2; y++)
            for (int x = 0; x < size / 2; x++)
                for (int c = 0; c < 4; c++)
                {
                    double sum = 0;
                    for (int k = 0; k < 4; k++)
                    {
                        int sx = x * 2 + (k & 1), sy = y * 2 + (k >> 1);
                        double v = raw[l * lb + (sy * size + sx) * 4 + c] / 255.0;
                        sum += c == 3 ? v : (v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4));
                    }
                    double mean = sum / 4, enc = c == 3 ? mean : (mean <= 0.0031308 ? mean * 12.92 : 1.055 * Math.Pow(mean, 1 / 2.4) - 0.055);
                    int want = (int)Math.Round(enc * 255), got = mip1[(y * (size / 2) + x) * 4 + c];
                    int d = Math.Abs(want - got); worst = Math.Max(worst, d); if (d > 1) over1++; texels++;
                }
    }
    Check("T2 swatch mips filtered in linear space", worst <= 2 && over1 * 1000 <= texels, $"mip 1 of {layers / 7 + 1} layers vs a linear-light box filter: max |Δ| {worst}, {over1} of {texels} channels off by > 1");
    // T3 the same array streamed through GpuUploads' budget
    var t3 = TextureArrays.FromRaw("wm.swatches.budgeted", raw, size, size, layers, so, budgeted: true, out var fence);
    int frames = 0; while (!fence.IsDone && frames++ < 1000) GpuUploads.Pump();
    int exact3 = 0; for (int l = 0; l < layers; l++) if (t3.ReadLayer(l).AsSpan().SequenceEqual(raw.AsSpan(l * lb, lb))) exact3++;
    Check("T3 budgeted array upload texel-equal", exact3 == layers && fence.IsDone, $"{exact3} / {layers} layers in {frames} pumps of ≤ {GpuUploads.BudgetBytes >> 20} MB");
    // T4 the ground array: one PNG, 35 layers stacked (textures.json → materials.json textures)
    var tex = cat.Manifest("materials").GetProperty("textures");
    var gid = cat.Manifest("textures").GetProperty("textures").GetProperty("ground_array").GetProperty("id").GetString()!;
    var gd = tex.GetProperty(gid);
    int gl = gd.GetProperty("layers").GetInt32();
    var g = TextureArrays.FromStacked("wm.ground", cat.FullPath(gd.GetProperty("file").GetString()!), gl, TextureArrays.Options(gd));
    var (gw, gh, gpx) = TextureArrays.Decode(cat.FullPath(gd.GetProperty("file").GetString()!));
    int glb = gw * (gh / gl) * 4, gex = 0;
    for (int l = 0; l < gl; l++) if (g.ReadLayer(l).AsSpan().SequenceEqual(gpx.AsSpan(l * glb, glb))) gex++;
    Check("T4 ground array (stacked PNG) texel-equal", gex == gl, $"{gex} / {gl} layers of {gw}×{gh / gl} (sampler from the manifest: mag {TextureArrays.Options(gd).MagFilter}, min {TextureArrays.Options(gd).MinFilter}, wrap {TextureArrays.Options(gd).Wrap})");

    // M1 morph targets: a bow at full draw == its exact target
    var bowKey = new AssetKey("items", "bow_hunter");
    var bow = pack!.Instantiate(bowKey, w.NextId)!;
    var mt = bow.Descendants().Select(n => n.GetComponent<MorphTargets>()).FirstOrDefault(m => m != null);
    bool m1 = false; string md = "no MorphTargets component";
    if (mt != null)
    {
        var node = bow.Descendants().First(n => n.GetComponent<MorphTargets>() != null);
        var mesh = node.Components.OfType<MeshComponent>().First().Mesh;
        var morphs = mesh.Morphs!;
        mt.Weights[0] = 1f; mt.Apply();
        var v = mesh.VertexData; int st = mesh.Stride; double err = 0;
        for (int i = 0; i < mesh.VertexCount; i++) for (int c = 0; c < 3; c++) err = Math.Max(err, Math.Abs(v[i * st + c] - morphs.Absolute[0]![i * 3 + c]));
        mt.Weights[0] = 0.5f; mt.Apply();
        var v2 = mesh.VertexData; double err2 = 0;
        var baseMesh = pack.Decoded(bowKey)!.PrimitiveMeshes.Values.First(m => m.Morphs != null).VertexData;
        for (int i = 0; i < mesh.VertexCount; i++) for (int c = 0; c < 3; c++) { float b0 = baseMesh[i * st + c]; float want = b0 * 0.5f + morphs.Absolute[0]![i * 3 + c] * 0.5f; err2 = Math.Max(err2, Math.Abs(v2[i * st + c] - want)); }
        // a second instance is untouched (each instance blends its own copy)
        var bow2 = pack.Instantiate(bowKey, w.NextId)!;
        var mesh2 = bow2.Descendants().First(n => n.GetComponent<MorphTargets>() != null).Components.OfType<MeshComponent>().First().Mesh;
        bool separate = !ReferenceEquals(mesh, mesh2) && mesh2.VertexData.SequenceEqual(baseMesh);
        m1 = err == 0 && err2 < 1e-6 && separate && mt.Blends >= 2;
        md = $"{morphs.Count} target '{morphs.Names[0]}' over {mesh.VertexCount} vertices: weight 1 → max |Δ| vs the exact target {err:E1}; 0.5 → {err2:E1} vs three's base·(1−w)+w·target; second instance untouched {separate}";
    }
    Check("M1 morph targets blend per instance", m1, md);

    // P1 Parse (synchronous) == streamed Instantiate, structure and pixels, for one of each kind
    var keys = new[] { new AssetKey("creatures", "storvald"), new AssetKey("hero", "bodies.0"), new AssetKey("pieces", "darkwood_door"), new AssetKey("veg", "beech"), new AssetKey("ships", "karve"), new AssetKey("items", "bow_hunter") };
    int same = 0; var notes = new List<string>();
    foreach (var k in keys)
    {
        var loc = pack.Catalog.Locate(k);
        if (loc == null) { notes.Add($"{k}: not in the pack"); continue; }
        var a = GlbLoader.Load(loc.FullPath, w.NextId, new GlbOptions { AttributeNames = names, ResolveMaterial = n => pack.Material(n), OnNode = AssetPack.ApplyThreeExtras });
        var fences = new List<GpuFence>();
        var b = pack.Instantiate(k, w.NextId, fences)!;
        GpuUploads.Drain();
        string diff = SameTree(a, b);
        var pa = Render(a); var pb = Render(b);
        int px = 0; for (int i = 0; i < pa.Length; i++) if (pa[i] != pb[i]) px++;
        if (diff == "" && px == 0) same++; else notes.Add($"{k}: {(diff == "" ? "" : diff + "; ")}{px} bytes differ on screen");
    }
    Check("P1 Parse == streamed Instantiate (tree, data, pixels)", same == keys.Length, $"{same} / {keys.Length} models identical{(notes.Count > 0 ? ": " + string.Join(" | ", notes) : "")}");
}

static string SameTree(SimObject a, SimObject b)
{
    var na = a.Descendants().ToList(); var nb = b.Descendants().ToList();
    if (na.Count != nb.Count) return $"{na.Count} vs {nb.Count} nodes";
    for (int i = 0; i < na.Count; i++)
    {
        var x = na[i]; var y = nb[i];
        if (x.Name != y.Name && i > 0) return $"node {i}: {x.Name} vs {y.Name}";
        if (x.Transform.Position != y.Transform.Position || x.Transform.Orientation != y.Transform.Orientation || x.Transform.Scale != y.Transform.Scale) return $"node {x.Name}: transform";
        if (x.Visible != y.Visible) return $"node {x.Name}: visibility";
        var cx = x.Components.Select(c => c.GetType().Name).ToList(); var cy = y.Components.Select(c => c.GetType().Name).ToList();
        if (!cx.SequenceEqual(cy)) return $"node {x.Name}: components [{string.Join(",", cx)}] vs [{string.Join(",", cy)}]";
        var mx = x.Components.Select(c => c switch { MeshComponent m => m.Mesh, SkinnedMeshComponent s => s.Mesh, _ => null }).Where(m => m != null).ToList();
        var my = y.Components.Select(c => c switch { MeshComponent m => m.Mesh, SkinnedMeshComponent s => s.Mesh, _ => null }).Where(m => m != null).ToList();
        for (int k = 0; k < mx.Count; k++)
        {
            if (!mx[k]!.VertexData.SequenceEqual(my[k]!.VertexData)) return $"node {x.Name}: vertices";
            if (mx[k]!.CustomAttributes.Count != my[k]!.CustomAttributes.Count) return $"node {x.Name}: custom attributes";
        }
        var ax = x.GetComponent<Animator>(); var ay = y.GetComponent<Animator>();
        if ((ax == null) != (ay == null)) return $"node {x.Name}: animator";
        if (ax != null && !ax.ClipNames.OrderBy(s => s).SequenceEqual(ay!.ClipNames.OrderBy(s => s))) return $"node {x.Name}: clips";
    }
    return "";
}

byte[] Render(SimObject o)
{
    var scene = new Scene();
    scene.AddObject(o);
    scene.RebakeMatrices();
    var min = new Vector3(float.MaxValue); var max = new Vector3(float.MinValue);
    foreach (var n in o.Descendants())
        foreach (var c in n.Components)
        {
            Mesh? m = c switch { MeshComponent mc => mc.Mesh, SkinnedMeshComponent sk => sk.Mesh, _ => null };
            if (m == null) continue;
            var bb = Frustum.TransformBounds(new Bounds(m.BoundsMin, m.BoundsMax), n.WorldMatrix);
            min = Vector3.Min(min, bb.Min); max = Vector3.Max(max, bb.Max);
        }
    var ctr = (min + max) * 0.5f; float r = MathF.Max((max - min).Length() * 0.5f, 0.1f);
    var cam = new Camera(); cam.Perspective(fovDegrees: 30, near: 0.05f, far: r * 10 + 10);
    cam.Position = ctr + Vector3.Normalize(new Vector3(0.5f, 0.35f, 1f)) * r * 3.2f; cam.Target = ctr;
    var px = Snapshot.Render(scene, cam, W!.Environment, 256, 256, transparentBackground: false, supersample: 1);
    scene.Root.RemoveChild(o);
    return px;
}

void BuildLineup(World w, string what)
{
    var p = pack!;
    List<AssetKey> keys = what switch
    {
        "creatures" => new[] { "storvald", "gloamtroll", "frostwolf", "hart", "woolhorn", "grimling", "bristleback", "draugr", "wight", "haugbui", "mossgrave", "rime_wyvern", "skoll", "spinner", "fen_wraith", "cairn_golem", "vargman", "hulder", "veilmoth", "crow", "heath_hen", "fish_salmon", "barkbrute", "slagbrute" }
                        .Where(id => p.Catalog.TryGet("creatures", id, out _)).Select(id => new AssetKey("creatures", id)).ToList(),
        "pieces" => new[] { "darkwood_wall_1x1", "darkwood_door", "darkwood_roof26", "darkwood_stair", "darkwood_gate", "ashstone_arch", "ashstone_wall_2x2", "ashstone_pillar_2", "bed_carved", "chest_reinforced", "chair_carved", "bench", "campfire", "brazier", "cauldron", "anvils", "beehive", "ballista", "banner_war", "candelabrum", "cinderforge", "blastfurnace", "cooking_station", "butcher_table" }
                        .Where(id => p.Catalog.TryGet("pieces", id, out _)).Select(id => new AssetKey("pieces", id)).ToList(),
        "hero" => new List<AssetKey> { new("hero", "bodies.0"), new("hero", "bodies.1") },
        _ => p.Catalog.Ids(what).Take(24).Select(id => new AssetKey(what, id)).ToList(),
    };
    int cols = what == "hero" ? 2 : 6;
    float cell = what == "hero" ? 1.6f : what == "pieces" ? 4.2f : 3.6f;
    int i = 0; float maxH = 0;
    foreach (var k in keys)
    {
        var o = p.Instantiate(k, w.NextId);
        if (o == null) { Console.WriteLine($"[lineup] {k}: missing"); continue; }
        // fit the model in its cell (raw export: the model's own scale, shrunk only when it would overlap)
        var b = ModelBounds(o);
        float ext = MathF.Max(b.Max.X - b.Min.X, b.Max.Z - b.Min.Z), s = ext > cell * 0.9f ? cell * 0.9f / ext : 1f;
        int cx = i % cols, cz = i / cols;
        o.Transform.Scale = new Vector3(s);
        var c0 = (b.Min + b.Max) * 0.5f;
        o.Transform.Position = new Vector3((cx - (cols - 1) * 0.5f) * cell - c0.X * s, -b.Min.Y * s, -cz * cell * 1.1f - c0.Z * s);
        o.Transform.Orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, what == "hero" ? 0.35f : 0.6f); o.Transform.UseOrientation = true;
        var anim = o.GetComponent<Animator>();
        if (anim != null && anim.Has("idle")) anim.Play("idle");
        w.Add(o);
        maxH = MathF.Max(maxH, (b.Max.Y - b.Min.Y) * s);
        i++;
    }
    int rows = (i + cols - 1) / cols;
    float width = cols * cell, depth = rows * cell * 1.1f;
    var ctr = new Vector3(0, what == "hero" ? 0.95f : 0.6f, -(depth - cell * 1.1f) * 0.5f);
    w.Camera.Perspective(fovDegrees: 30, near: 0.1f, far: 400);
    w.Camera.Position = ctr + (what == "hero" ? new Vector3(0, 0.25f, 4.6f) : new Vector3(0, width * 0.62f, width * 1.12f));
    w.Camera.Target = ctr;
    Console.WriteLine($"[lineup] {what}: {i} models");
}

static (Vector3 Min, Vector3 Max) ModelBounds(SimObject o)
{
    var min = new Vector3(float.MaxValue); var max = new Vector3(float.MinValue);
    o.Transform.Position = Vector3.Zero;
    foreach (var n in o.Descendants())
        foreach (var c in n.Components)
        {
            Mesh? m = c switch { MeshComponent mc => mc.Mesh, SkinnedMeshComponent sk => sk.Mesh, _ => null };
            if (m == null) continue;
            var w = LocalWorld(n, o);
            foreach (var corner in new[] { m.BoundsMin, m.BoundsMax, new Vector3(m.BoundsMin.X, m.BoundsMin.Y, m.BoundsMax.Z), new Vector3(m.BoundsMax.X, m.BoundsMin.Y, m.BoundsMin.Z), new Vector3(m.BoundsMin.X, m.BoundsMax.Y, m.BoundsMin.Z), new Vector3(m.BoundsMax.X, m.BoundsMax.Y, m.BoundsMin.Z), new Vector3(m.BoundsMin.X, m.BoundsMax.Y, m.BoundsMax.Z), new Vector3(m.BoundsMax.X, m.BoundsMin.Y, m.BoundsMax.Z) })
            { var q = Vector3.Transform(corner, w); min = Vector3.Min(min, q); max = Vector3.Max(max, q); }
        }
    if (min.X > max.X) { min = -Vector3.One * 0.5f; max = Vector3.One * 0.5f; }
    return (min, max);
}

static Matrix4x4 LocalWorld(SimObject n, SimObject root)
{
    var m = Matrix4x4.Identity;
    for (var x = n; x != null && x != root; x = x.Parent) m *= x.Transform.GetMatrix();
    return m;
}
