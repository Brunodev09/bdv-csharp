# Exported asset packs: GLB attributes, morphs, texture arrays, catalogues (`[wyrdmark-assets]`)

Engine package E11 of the WYRDMARK port (wave 2, 2026-11-26). Status: **done** — gate `tools/check_assetpack.cs` green on
GL and WebGPU on the real exported pack (`wyrdmark/port-assets`, 633 MB, 2,447 GLBs). Every content agent and the P1
kernel load the exported art through this API. **Assets are exported, never remodelled**: nothing here builds geometry.

| Piece | Assembly / file | What |
|---|---|---|
| `GlbLoader` (every attribute, morphs, sparse, instancing, repeated markers, shared clips) | BdvEngine `Core/GlbLoader*.cs` | glTF 2.0 binary → SimObject tree / CPU meshes, bit-exact |
| `MeshAttribute.SourceComponent / SourceBytes`, `AttributeComponent` | BdvEngine `3d/MeshAttributes.cs`, `Core/GlbLoader.Accessors.cs` | typed custom vertex streams (floats on the GPU, the file's exact typed array on demand) |
| `MeshMorphs`, `MorphTargets`, `MorphChannel` | BdvEngine `3d/MorphTargets.cs`, `Animation/AnimationClip.cs`, `Animator.cs` | glTF morph targets + the `weights` animation path, per-instance CPU blend on change |
| `AnimationClip.AddMarker / MarkerList` | BdvEngine `Animation/AnimationClip.cs` | repeated clip markers (`step` twice per cycle) — every occurrence fires |
| `AssetCatalog`, `AssetKey`, `AssetLocation` | **BdvEngine.Core** `Assets/AssetCatalog.cs` | the manifests: (kind, id, variant, level, lod, part) → file + data. No GPU: sim and server read it |
| `AssetPack`, `AssetModel`, `AssetPart` | BdvEngine `Assets/AssetPack.cs` | decode on job workers through a bake cache, Instantiate / Model / MergedMesh / Clips, material resolver hook, textures |
| `GlbLoader.WriteBake / ReadBake` | BdvEngine `Core/GlbLoader.Bake.cs` | the fast binary format (content-addressed, versioned) |
| `TextureArrays`, `Texture.SetLayers / ReadLayer`, `GpuUploads.TextureLayers` | BdvEngine `Assets/TextureArrays.cs`, `Graphics/Texture.cs`, `Graphics/GpuUploads.cs` | exact texel arrays from raw / stacked / per-layer files, three.js sampler descriptions, budgeted uploads |
| WebGPU texture staging + sRGB array mips | BdvEngine `Graphics/Rhi/Engine/RhiGl.Textures.cs`, `RhiMipmaps.cs`, `Rhi.cs`, `WebGpu/WgpuDevice.cs` | bounded upload memory for any array / volume; one compute pass per mip level for sRGB arrays |

Gate: `dotnet run -c Release tools/check_assetpack.cs` (+ `-- --webgpu`); sketches `sketches/assetpack_gate.cs` (GPU checks +
lineup shots), `sketches/assetpack_upload.cs` (upload-memory probe), `sketches/assetpack_access.cs` (can this process read the pack?).

## 1. Where the pack lives at runtime

A pack is a folder: content files + `manifests/<kind>.json`. Give the game a configurable root and a search order:

```csharp
string? root = AssetCatalog.FindRoot(
    Environment.GetEnvironmentVariable("WYRDMARK_ASSETS"),                 // explicit override
    Path.Combine(AppContext.BaseDirectory, "assets/port-assets"),           // shipped build (publish copies it)
    Path.Combine(projectDir, "assets/port-assets"),                         // src/Examples/Wyrdmark/assets/port-assets (gitignored)
    Path.Combine(home, "Desktop/Work/bdv-architect/wyrdmark/port-assets")); // the exporter's output (developer machine)
var pack = AssetPack.Open(root ?? throw new DirectoryNotFoundException("WYRDMARK asset pack"), options);
```

`src/Examples/*/assets/` is gitignored (MALLEUS's convention): put the pack there as an APFS clone (`cp -cR`, no extra
space) or a symlink. **Measured 2026-11-26** (`sketches/assetpack_access.cs`): reading `~/Desktop/…/port-assets` works
directly **and through a symlink** from a plain `dotnet run` started through `onelock.sh`, from `tools/bdv-live` (live host,
port 5343) and from `tools/bdv-editor`. macOS privacy rules gate `~/Desktop` per *responsible app*: processes started from
these agent shells inherit the terminal app's access; a process started another way (launchd, Finder, a different terminal
app without Desktop access) can be refused — if a host reports `UnauthorizedAccessException`, use a clone under the project
(`cp -cR`), not a symlink (a symlink still resolves into `~/Desktop`).

## 2. GlbLoader: every attribute, exactly

- **Built-in streams** (interleaved): `POSITION NORMAL TEXCOORD_0 COLOR_0` (VEC3 or VEC4, float or normalised ints) and, on a
  skinned node, `JOINTS_0 / WEIGHTS_0` (u8 / u16 / float joints; float / normalised u8 / u16 weights).
- **Every other attribute** becomes a named float `MeshAttribute` that surface hooks read by name
  (`SurfaceHook.Attributes = "vec3 aMat;"`): `TEXCOORD_1…` → `uv1…`, `COLOR_1…` → `color1…`, `TANGENT` → `tangent`, joints /
  weights on an unskinned node → `skinIndex / skinWeight`, application attributes keep their glTF name (`_AMAT`) unless
  renamed: `GlbOptions.AttributeNames` per load, `GlbLoader.AttributeNames` process-wide, `AssetPackOptions.AttributeNames`.
  Any component type (`5120…5126`), normalised or not, any width (SCALAR…VEC4; MAT2/3/4 split into column attributes).
  `SourceComponent` / `SourceNormalized` / `SourceName` keep what the file had; `SourceBytes()` reproduces its exact typed
  array (`_ATINT` comes back as the u8 array, joints as u16).
- **Accessors** the spec's way: byteStride, matrix column padding, **sparse** (with or without a base bufferView). Tight
  float data is one block copy.
- **Morph targets** (`targets[]` POSITION / NORMAL deltas, `mesh.weights`, `extras.targetNames`; exact absolute targets in
  `primitive.extras.absTargets` when an exporter writes them) → `Mesh.Morphs`. See §3.
- **EXT_mesh_gpu_instancing** → one `InstancedMeshComponent` per primitive (the exact `extras.instanceMatrices` when present,
  else TRANSLATION / ROTATION / SCALE).
- **Primitive modes** other than triangles; `extras.noMaterial` primitives skipped (three drew nothing).
- **Clips**: translation / rotation / scale channels as before, plus `weights` channels (`AnimationClip.MorphChannels`);
  `extras.markers` lists keep repeated names (`AddMarker`: every occurrence fires its event; the first is the one
  `TryGetMarker` and time warps use). A decoded GLB builds its clips **once** with channels bound by joint name, so every
  instance shares them (when node names are unique — exporters suffix duplicates).
- **Streaming and synchronous loads are the same**: `Decode` (any thread) prebuilds meshes, images, skins' inverse binds,
  instance matrices and clips, then drops the binary chunk; `Instantiate` (main) reads nothing from it. Gate A2/P1: the
  streamed instance equals `GlbLoader.Load` node for node, vertex for vertex, pixel for pixel.

```csharp
var opts = new GlbOptions { AttributeNames = new Dictionary<string, string> { ["_AMAT"] = "aMat" }, ResolveMaterial = n => …, OnNode = (so, json) => … };
SimObject model = GlbLoader.Load(path, world.NextId, opts);            // synchronous
GlbDecoded d = GlbLoader.Decode(path, opts);                            // any thread
SimObject inst = GlbLoader.Instantiate(d, world.NextId, fences);        // main thread, uploads fenced
Mesh[] prims = d.MeshPrimitives(0);                                    // the CPU meshes of glTF mesh 0
```

## 3. Morph targets

`MorphTargets` (a component the loader adds to every node whose mesh has targets) holds `Weights` (edit in place, or
`Set("draw", 0.7f)`); at the next update — only when a weight moved — it re-blends **that instance's own copy** of the
meshes: `base + Σ wᵢ·Δᵢ`, or with exact absolute targets three's `base·(1 − Σw) + Σ wᵢ·targetᵢ` (bit-identical arithmetic).
Animation `weights` channels mix like three's PropertyMixer (a total weight under 1 fills from the initial weights) and
call `Apply()` right away. Cost: nothing while weights hold still; one O(vertices × targets) blend + one vertex upload when
they change. For many morphs over dense meshes (faces) use `SparseMorphs` (GPU, surface hook; MALLEUS people).

## 4. Texture arrays

```csharp
var sw = cat.Manifest("swatches").GetProperty("swatches");
var opts = TextureArrays.Options(sw.GetProperty("sampler"));           // three.js description → TextureOptions (srgb, nearest mag, trilinear min, repeat, aniso 4)
Texture swatches = TextureArrays.FromRaw("wm.swatches", File.ReadAllBytes(raw), 64, 64, 982, opts);           // now
Texture streamed = TextureArrays.FromRaw("wm.swatches", bytes, 64, 64, 982, opts, budgeted: true, out var fence); // GpuUploads budget
Texture ground   = TextureArrays.FromStacked("wm.ground", png, layers: 35, TextureArrays.Options(desc));
Texture other    = TextureArrays.FromLayers("x", pngPaths, opts);
byte[] texels    = swatches.ReadLayer(layer, level);                   // verification readback (both backends)
```

Rows go up as stored (three's `DataArrayTexture` convention: row 0 = v 0); `TextureArrays.Image(…, flipY: true)` for a
three image texture uploaded with `flipY`. `Texture.SetLayers(first, count, bytes)` fills many layers in one call;
`Texture.CreateArray` now honours `MinFilter` / `MagFilter` / `WrapT`.

**The WebGPU spike, found and fixed.** Uploading WYRDMARK's 982-layer swatch array made the footprint jump from 0.1 to
**4.8 GB** (`sketches/assetpack_upload.cs`). The per-layer `queue.writeTexture` calls were *not* the cause (+20 MB): the
array is sRGB, and sRGB arrays could not use the compute mip path (an sRGB format cannot be a storage texture), so their mip
chain was one render pass per layer and level — 5,892 passes + views in one frame. Now:
- sRGB arrays get their mips in compute through an rgba8unorm scratch (copy-compatible), decoded → averaged in linear light
  → encoded (WebGL's `generateMipmap` on SRGB8_ALPHA8); one dispatch per level for all layers;
- texture uploads are chunked (≤ 8 MB per `queue.writeTexture`, many layers per call: `GpuDevice.WriteTextureLayers`) and
  after `BDV_TEX_STAGE_MB` (48 MB) staged since the last wait, the work so far is submitted and waited for, so any array,
  volume or huge texture uploads in bounded staging memory; `GpuUploads.TextureLayers` streams arrays within the frame budget.
Result: peak **+0.29–0.31 GB** for the whole swatch array incl. mips (the engine's first frames alone cost +0.21 GB), upload
call 20 ms with `SetLayers` (160 ms layer by layer, was 560 ms). Not routed through the buffer upload arena on purpose: the
arena copies into a managed buffer, then a staging buffer, then the texture — two extra copies with no memory win.

## 5. AssetCatalog (BdvEngine.Core) — the manifests

```csharp
var cat = AssetCatalog.Open(root);
AssetLocation? l = cat.Locate(new AssetKey("veg", "beech", Lod: 1));    // file, LodDistance 120, CastShadows, Bounds, Sha, Element (the lod JSON), Entry
var lods = cat.Lods("veg", "beech");                                    // every level
cat.Locate(new AssetKey("creatures", "storvald", Variant: 0, Level: 2)); // a build (nearest variant, then level)
cat.Locate(new AssetKey("props", "mine_rock", Part: "3"));              // a `variants` key
cat.Locate(new AssetKey("hero", "bodies.0"));                           // a path inside a single-object manifest
cat.Locate(new AssetKey("pieces", "darkwood_door", Part: "dyn"));       // a path inside the entry
foreach (var id in cat.Ids("creatures")) …; cat.TryGet("items", id, out JsonElement entry); cat.Files(".glb");
```

Conventions (a pack that follows them needs no code): `manifests/<kind>.json` = `{ "<kind>": { "<id>": entry } }` (or the map
at the root); an entry names its file with `file`, or has `lods: [{ i, dist, shadow, file }]`, `builds: [{ variant, level,
file }]` or `variants: { key: { file } }`; `sha`, `bounds`, `bytes` anywhere on the way. Packs with other shapes add
`AssetCatalogOptions.Locator`. Everything else in an entry (sockets, eyes, colliders, lights, sample layouts) is the
game's data: read it from `AssetLocation.Element` / `Entry`.

## 6. AssetPack — loading

```csharp
var pack = AssetPack.Open(root, new AssetPackOptions
{
    AttributeNames = new Dictionary<string, string> { ["_AMAT"] = "aMat", ["_ATINT"] = "aTint", ["_SKININDEX"] = "skinIndex", ["_SKINWEIGHT"] = "skinWeight" },
    ResolveMaterial = (name, p) => GameMaterials.For(name, p),         // the game's look (surface hooks); null → the GLB's own / the neutral default
});
StreamedAsset? a = pack.Request(key);                                   // any thread: decode queued (job workers, Low priority), refcounted, evicted after a linger
SimObject? o = pack.Instantiate(key, world.NextId, fences);             // main: tree + SkinnedMeshComponents + Animator (shared clips) + MorphTargets
AssetModel? m = pack.Model(key);                                        // parts (shared mesh, material name, local matrix) for instancing / InstancePool
Mesh? one = pack.MergedMesh(key, "aGrp");                               // all primitives in one mesh + a per-vertex group index (one draw)
IReadOnlyList<AnimationClip> clips = pack.Clips(key);
Material? mat = pack.Material("M:wm/solid");                            // resolver → default from materials.json → null
JsonElement desc = pack.MaterialParams("M:wm/foliage");                 // the exported three.js description (patch flags, params, uniforms)
JobHandle all = pack.Preload();                                         // every model (warm-up, tools)
```

- **Bake cache**: every decode first looks for `<BakeDir>/<content sha>.<options hash>.bdvb` (the engine's arrays, read
  straight into their final arrays), else decodes the GLB and writes the bake (atomic rename). Default folder: the OS
  cache (`~/Library/Caches/BdvEngine/packs/<pack>-<hash>`); `BakeDir = ""` turns it off. Keys: the manifest's `sha`, else the
  hash in a content-addressed name, else path + size + mtime; bumping `GlbLoader.BakeVersion` rebuilds every bake.
- **Materials**: `ResolveMaterial` is the generic hook (name → engine material). `DefaultMaterial(name)` turns a three.js
  description (colour, opacity, alpha test + A2C, side, depth write, roughness, metalness, emissive) into a neutral engine
  material — no game look. `prefix:id` names fall back to `id`.
- **three.js extras** (`ThreeExtras`, default on): node `visible`, `castShadow` / `receiveShadow` on its mesh components,
  `frustumCulled: false` on its meshes. `OnNode` for anything else.

## 7. Numbers (gate, M4, 10 cores, machine shared with other agents)

| | native | WYRDMARK in Chrome |
|---|---|---|
| exactness | 17,048 / 17,048 attribute arrays bit-equal (all 2,447 GLBs); 7.3 M clip keys sample exactly (≤ 6e-8), between keys ≤ 2e-6 of three's slerpFlat; 6,774 clips' markers == events | (the source) |
| load **every** model of the pack (2,447 GLBs, 633 MB) through `AssetPack.Preload` (9 job workers), new process | **0.43–0.80 s** from warm bakes; 0.66–2.07 s from the GLBs (no bake); 0.87–1.43 s first run (GLB decode + writing 665 MB of bakes) — three gate runs, machine shared with other agents (one run under swap pressure: 2.0 / 1.7 / 3.2 s) | `/?quick=1&biome=hearth` boots to `__ready` in **7.1–7.3 s** — for the start zone's assets only (`scripts/eval.mjs`, 2026-11-26) |
| resident decoded data, whole pack | 626–662 MB of meshes / clips (footprint +0.88 GB from bakes, +1.28 GB from GLBs: read buffers not yet returned to the OS) | JS heap at ready 114–177 MB (start zone only; the TS game builds the rest on demand) |
| decode CPU, whole pack | 2.7 s (bakes) – 4.8 s (GLBs) summed over the workers | (built procedurally in JS per asset) |
| swatch array upload (982 × 64², mips) | WebGPU: peak +0.29–0.31 GB incl. the engine's first frames, 20 ms (`SetLayers`) – 220 ms (first run, compute pipeline made); was +4.8 GB. GL: 26 ms | (WebGL: driver-managed) |
| GPU exactness | 982 / 982 swatch layers and 35 / 35 ground layers read back texel-equal (GL + WebGPU, immediate and budgeted); mip 1 within ±1 of a linear-light box filter; bow morph at w = 1 equals the exact target bit for bit; 6 models Parse == streamed Instantiate (tree, vertices, pixels) | |

## 8. For the WYRDMARK port: `SvcView.Assets` on top of this

The kernel (P1) implements `Wyrdmark.IAssets` (src/Examples/Wyrdmark/Contracts/Services.Assets.View.cs) as a thin adapter;
nothing WYRDMARK-specific is needed in the engine:

```csharp
sealed class Assets : IAssets
{
    public bool Live => true;
    readonly AssetPack _pack;
    Texture? _swatches;
    public Assets(string root) => _pack = AssetPack.Open(root, new AssetPackOptions
    {
        AttributeNames = new Dictionary<string, string> { ["_AMAT"] = "aMat", ["_ATINT"] = "aTint", ["_SKININDEX"] = "skinIndex", ["_SKINWEIGHT"] = "skinWeight" },
        ResolveMaterial = (name, p) => WmMaterials.Resolve(name, p),   // port of gfx/mat.ts patch(): swatch/wind/foliage/wet/emit/piece/grp hooks
    });
    public AssetInfo? Info(string kind, string id)                     // anywhere (cache it per key)
    {
        if (!_pack.Catalog.TryGet(kind, id, out var e)) return null;
        var info = e.Deserialize<AssetInfo>(Data.JsonOptions);            // the kernel's DataRow JSON options (Extra keeps the rest)
        if (info != null) { info.Kind = kind; info.Id = id; }
        return info;
    }
    public SimObject? Instantiate(string kind, string id, int variant = 0, int level = 1)
    {
        var o = _pack.Instantiate(new AssetKey(kind, id, variant, level), Kernel.World.NextId);
        if (o != null && kind == "creatures" && level > 1) o.Transform.Scale *= 1 + 0.08f * (level - 1);   // kernel visualScale (not baked)
        return o;   // rootTRS / extras.liveTRS from AssetLocation.Element when the kind has it
    }
    public Mesh? Mesh(string kind, string id, int lod = 0) => _pack.MergedMesh(new AssetKey(kind, id, Lod: lod), "aGrp");   // TS unifyGroups: one wm/veg mesh per (def, LOD)
    public Texture? Icon(string id) => _pack.Catalog.Manifest("icons").GetProperty("icons") is var ic && FindIcon(ic, id) is { } f ? _pack.Texture(f) : null;
    public Material? Material(string name) => _pack.Material(name);
    public Texture? Swatches(string name) => _swatches ??= _pack.TextureArray(name, p =>
    {
        var sw = p.Catalog.Manifest("swatches").GetProperty("swatches");
        return TextureArrays.FromRaw("wm.swatches", File.ReadAllBytes(p.Catalog.FullPath(sw.GetProperty("rawFile").GetString()!)),
            sw.GetProperty("size").GetInt32(), sw.GetProperty("size").GetInt32(), sw.GetProperty("layers").GetInt32(), TextureArrays.Options(sw.GetProperty("sampler")));
    });
}
```

- **Swatch layer remap**: `_AMAT.x` holds the exporting page's layer numbers; every GLB has `asset.extras.swatchLayers`.
  Within one full export it is the identity against `swatches.json` (the gate checks the TS verifier's 10,849 refs);
  after a partial re-export remap `aMat.x` by name once at load (an `OnNode`, or a pass over `MeshAttribute.Data`).
- **Vegetation**: `Catalog.Lods("veg", id)` → `InstanceLod(dist) { CastShadows = shadow }` with `pack.Model(key).Parts` (or the
  merged mesh with `aGrp`) — `sketches/gpuinst_wyrdmark.cs` is the pattern; its `Glb` reader can now be `pack.Model`.
- **Pieces**: `pack.MergedMesh(("pieces", id))` (pieceMatArray groups in `aGrp`) + the kernel's per-instance `aOverlay`;
  `Part: "dyn"` for the behaviour parts (door leaves, flames).
- **Creatures**: `Instantiate(("creatures", id, variant, level))`; skeleton / sockets / eyes / upperMask / lights / clips
  metadata from `AssetLocation.Element`; the TS Animator semantics (undriven bones at rest, upper mask, cross-fades) are the
  kernel's animator port on the shared clips. `clipLib` (exact keyframe JSON) stays manifest data.
- **Hero**: `("hero", "bodies.<b>")` for the body (skeleton + default look + every human clip); chunk GLBs through
  `Part` paths (`("hero", "base.<b>.<cat>")`…) or `Catalog.Make` from the composer's own walk of hero.json; `_ATINT` arrives
  as `aTint` (u8 class) for the tint LUT; `_SKININDEX/_SKINWEIGHT` as `skinIndex/skinWeight` for the composer's re-skin.
- **Bows**: `MorphTargets.Weights[0] = drawTension`.
- **Sim / server** (Wyrdmark.Sim): `AssetCatalog` only (bounds, colliders, sample layouts) — no GPU.

## 9. Gaps (not closed, and why)

- Vertex streams are floats on the GPU (u8 `_ATINT` takes 4 bytes per vertex, not 1): the GL 4.1 path's attribute system
  is float-only; packing integer formats is a renderer-wide change with no measurable cost here (109 hero chunks).
- Morphs blend on the CPU per instance (right for 8 single-target bows); a GPU path for many morphing instances would be
  `SparseMorphs` + per-instance weights in the instance records.
- `Instantiate` walks the (once-parsed) GLB JSON per instance to make the node tree; a prebuilt node template would make it
  a pure copy (measure first: P1 work lands in the kernel's spawner).
- JOINTS_1 / WEIGHTS_1 (8 influences) load as custom streams; the skinning shader uses 4 (the exported files use 4).
