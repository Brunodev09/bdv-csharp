#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [wyrdmark-gpuinst] 100 000 WYRDMARK trees — the EXPORTED vegetation (wyrdmark/port-assets: veg manifest, GLBs, swatch array):
// 20 tree species × their 3 levels (LOD0 ≤ 22–60 m, LOD1 ≤ 80–220 m, LOD2 crossed impostor cards ≤ 380–2200 m: the
// distances, shadow flags and geometry of the TS game, bit-exact meshes) in one InstancePool, 64 m chunks over 2.56 km,
// three sun cascades with WYRDMARK's per-cascade caster rules (kernel/veg.ts cascadeFilter). One `wm/veg`-like material pair
// (solid + foliage: swatch array by aMat.x, vertex colours, wind by aMat.z, foliage cut-out + alpha-to-coverage + sun
// translucency) as surface hooks → the whole forest is 2 draw groups: one MultiDrawIndexedIndirect each per pass.
// The material is a stand-in for the port's own wm/veg (Wyrdmark game code), close enough for culling / LOD / cost work.
//   dotnet run -c Release sketches/gpuinst_wyrdmark.cs -- --shot x.png [--count N] [--cpu] [--fly] [--bench F] [--cam ground|high]
//   --zone R    instances only within R m of the start (a WYRDMARK-like loaded set: Gloamwood holds ~20k veg within ~450 m)
using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using BdvEngine;

var cli = Environment.GetCommandLineArgs();
string? Arg(string k) { int i = Array.IndexOf(cli, k); return i >= 0 && i + 1 < cli.Length ? cli[i + 1] : null; }
bool Has(string k) => cli.Contains(k);
int count = int.TryParse(Arg("--count"), out var cn) ? cn : 100_000;
float zone = float.TryParse(Arg("--zone"), System.Globalization.CultureInfo.InvariantCulture, out var zr) ? zr : 0f;
bool fly = Has("--fly"), check = Has("--check");
if (Has("--cpu")) InstancePoolDiagnostics.ForceCpu = true;
string assets = Arg("--assets") ?? Path.Combine(Environment.GetEnvironmentVariable("HOME")!, "Desktop/Work/bdv-architect/wyrdmark/port-assets");
const int CH = 64, N = 40;
InstancePool? pool = null; SurfaceHook? solidHook = null, foliageHook = null;
int frame = 0; double t = 0;
string[] Species = { "beech", "beech_b", "beech_small", "birch", "oak", "pine_small", "pine", "pine_b", "fir", "fir_b", "fir_small",
                     "pine_old", "swamp_dead", "fen_ancient", "fir_snow", "dead_white", "steppe_tree", "veil_dead", "pine_frost", "birch_rime" };

Sketch.Run(
    setup: w =>
    {
        w.Camera.Perspective(fovDegrees: 60, near: 0.2f, far: 2200f);
        if (Arg("--cam") == "high") { w.Camera.Position = new Vector3(-60, 60, 160); w.Camera.Target = new Vector3(20, 0, -80); }
        else { w.Camera.Position = new Vector3(0, 2.2f, 0); w.Camera.Target = new Vector3(-12, 3.5f, -40); }
        var env = w.Environment;
        env.Sky = new Vector3(0.58f, 0.68f, 0.8f);
        env.Ambient = new Vector3(0.36f, 0.39f, 0.44f);
        env.Sun.Direction = -Vector3.Normalize(new Vector3(-0.468f, 0.71f, 0.527f));   // WYRDMARK's sun (materials.json uniformsGlobal)
        env.Sun.Color = new Vector3(1.2f, 1.056f, 0.824f) * 2.2f;
        env.Fog.Enabled = true; env.Fog.Color = new Vector3(0.62f, 0.7f, 0.8f); env.Fog.Density = 0.0011f;
        var sh = env.Shadows; sh.Enabled = !Has("--noshadow"); sh.Cascades = 3; sh.MaxDistance = 520; sh.Resolution = 2048;
        w.Add(Primitives.Plane(3000)).Material(Materials.New("wm_ground", new Color(88, 100, 64)).WithPbr(0, 1));

        // ── the swatch array (982 × 64², RGBA8, layer-major, row 0 = v 0) ──
        var swm = JsonDocument.Parse(File.ReadAllText(Path.Combine(assets, "manifests/swatches.json"))).RootElement.GetProperty("swatches");
        int layers = swm.GetProperty("layers").GetInt32(), size = swm.GetProperty("size").GetInt32();
        var raw = File.ReadAllBytes(Path.Combine(assets, swm.GetProperty("rawFile").GetString()!));
        var sw = Texture.CreateArray("wm_swatches", size, size, layers, new TextureOptions { Srgb = true, Smooth = true, Mipmaps = true, Wrap = TextureWrap.Repeat, Anisotropy = 4 }, register: false);
        for (int l = 0; l < layers; l++) sw.SetLayer(l, raw.AsSpan(l * size * size * 4, size * size * 4), regenerateMipmaps: l == layers - 1);
        Mem("swatches uploaded");

        // ── wm/veg as hooks: swatch × vertex colour, wind (aMat.z), emissive (aMat.y); foliage: cut-out + A2C + translucency ──
        const string Uni = "uniform sampler2DArray uSwatches; uniform vec4 uWind;";
        const string Wind = @"
    { float ww = aMat.z * (0.35 + 0.65 * clamp(pos.y * 0.12, 0.0, 1.0));
      if (ww > 0.0) {
        mat4 wm = u_model; vec3 wp = (wm * vec4(pos, 1.0)).xyz; float str = uWind.z;
        float ph = dot(wm[3].xz, vec2(0.13, 0.17));
        float sway = (sin(u_time * (1.1 + str) + ph) * 0.5 + 0.6 + uWind.w) * str;
        float flutter = sin(u_time * (6.0 + 5.0 * str) + dot(wp, vec3(1.7, 2.3, 1.3))) * (0.04 + 0.1 * str);
        vec3 wl = transpose(mat3(wm)) * vec3(uWind.x, 0.0, uWind.y) / max(dot(wm[0].xyz, wm[0].xyz), 1e-6);
        pos += wl * (sway * 0.55 * ww) + vec3(flutter, flutter * 0.6, -flutter) * ww; } }
    vMat = aMat; vSwUv = a_uv;";
        const string Swatch = @"
    { vec4 swc = texture(uSwatches, vec3(vSwUv, vMat.x + 0.1)); albedo *= swc.rgb; alpha *= swc.a; emissive += albedo * vMat.y; }";
        solidHook = new SurfaceHook("wm_veg_solid") { Attributes = "vec3 aMat;", Varyings = "vec3 vMat; vec2 vSwUv;", Uniforms = Uni, Vertex = Wind, Fragment = Swatch };
        foliageHook = new SurfaceHook("wm_veg_foliage")
        {
            Attributes = "vec3 aMat;", Varyings = "vec3 vMat; vec2 vSwUv;", Uniforms = Uni, Vertex = Wind, Fragment = Swatch,
            Light = "diffuseLight += radiance * diffuseColor * (pow(clamp(dot(V, -L), 0.0, 1.0), 3.0) * 0.9 + 0.12) * clamp(-dot(N, L) * 0.5 + 0.5, 0.0, 1.0);",
        };
        var solid = Materials.New("wm_solid", Color.White).WithPbr(0, 0.92f).WithSurfaceHook(solidHook);
        var foliage = Materials.New("wm_foliage", Color.White).WithPbr(0, 0.85f).WithBlend(BlendMode.Cutout).WithSurfaceHook(foliageHook);
        foliage.AlphaCutoff = 0.5f; foliage.AlphaToCoverage = true; foliage.DoubleSided = true;
        foreach (var m in new[] { solid, foliage }) m.Set("uSwatches", sw);
        foreach (var h in new[] { solidHook, foliageHook }) h.Set("uWind", new Vector4(0.478f, 0.878f, 0.3f, 0.1f));

        // ── 20 species: every level of the manifest, its distance, shadow flag and GLB parts ──
        var veg = JsonDocument.Parse(File.ReadAllText(Path.Combine(assets, "manifests/veg.json"))).RootElement.GetProperty("veg");
        var p = new InstancePool("wyrdmark.trees");
        long tl = Stopwatch.GetTimestamp(); int tris0 = 0;
        foreach (var id in Species)
        {
            var def = veg.GetProperty(id);
            var proto = new InstancePrototype(id) { Band = 2f };
            foreach (var lod in def.GetProperty("lods").EnumerateArray())
            {
                var lv = new InstanceLod(lod.GetProperty("dist").GetSingle()) { CastShadows = lod.GetProperty("shadow").GetBoolean() };
                foreach (var (mesh, isFoliage) in Glb.Load(Path.Combine(assets, lod.GetProperty("file").GetString()!)))
                    lv.Add(mesh, isFoliage ? foliage : solid);
                if (lod.GetProperty("i").GetInt32() == 0) tris0 += lod.GetProperty("tris").GetInt32();
                proto.Levels.Add(lv);
            }
            p.AddPrototype(proto);
        }
        Mem("prototypes");
        Console.WriteLine($"[wm] {Species.Length} species loaded from {assets} in {Stopwatch.GetElapsedTime(tl).TotalMilliseconds:F0} ms (LOD0 avg {tris0 / Species.Length} tris)");
        // WYRDMARK kernel/veg.ts cascadeFilter as data: c0 — nothing beyond 150 m; c1 — nothing smaller than 0.6 m; c2 — nothing
        // nearer than 130 m (its LODs that cast end before that), nothing smaller than 1.5 m
        p.CascadeRules[0] = new InstanceShadowRule(maxDistance: 150);
        p.CascadeRules[1] = new InstanceShadowRule(minSize: 0.6f);
        p.CascadeRules[2] = new InstanceShadowRule(minSize: 1.5f, minDistance: 130);
        p.LocalLightShadows = false;   // (WYRDMARK K4: veg out of the fire cube)

        // ── placement: 64 m chunks over 2.56 km, species by patches ──
        var rp = new Random(4242);
        int per = Math.Max(1, count / (N * N));
        double addMs = 0;
        for (int cz = 0; cz < N; cz++)
            for (int cx = 0; cx < N; cx++)
            {
                var m = new List<Matrix4x4>(per); var pr = new List<int>(per);
                for (int i = 0; i < per; i++)
                {
                    float x = (cx - N / 2) * CH + (float)rp.NextDouble() * CH, z = (cz - N / 2) * CH + (float)rp.NextDouble() * CH;
                    float s = 0.8f + 0.45f * (float)rp.NextDouble(), yaw = (float)(rp.NextDouble() * Math.PI * 2);
                    int sp = ((cx / 5) * 3 + (cz / 5) * 7 + rp.Next(3)) % Species.Length;
                    if (zone > 0 && x * x + z * z > zone * zone) continue;
                    if (x * x + z * z < 6 * 6) continue;   // (a clearing at the camera)
                    m.Add(Matrix4x4.CreateScale(s) * Matrix4x4.CreateRotationY(yaw) * Matrix4x4.CreateTranslation(x, 0, z)); pr.Add(sp);
                }
                if (m.Count == 0) continue;
                long ta = Stopwatch.GetTimestamp();
                p.AddChunk(m.ToArray(), pr.ToArray(), key: (cx, cz));
                addMs += Stopwatch.GetElapsedTime(ta).TotalMilliseconds;
            }
        var node = new SimObject(w.NextId(), "wyrdmark.trees"); node.AddComponent(p); w.Add(node);
        pool = p;
        Mem("chunks added");
        Console.WriteLine($"[wm] InstancePool: {p.InstanceCount} trees in {p.ChunkCount} chunks; AddChunk {addMs:F1} ms ({addMs * 1000 / Math.Max(1, p.InstanceCount):F2} µs / instance, first chunk merges the geometry)");
    },
    update: (w, dt) =>
    {
        frame++; t += dt;
        if (frame is 1 or 2 or 5 or 30 or 120) Mem($"frame {frame}");
        if (fly)
        {
            float a = (float)(t * 0.04);
            var pos = new Vector3(MathF.Sin(a) * 600, 2.5f, MathF.Cos(a) * 600);
            w.Camera.Position = pos; w.Camera.Target = pos + new Vector3(MathF.Cos(a), 0.02f, -MathF.Sin(a)) * 40;
        }
        if (check && frame == 20) InstancePoolDiagnostics.RequestCheck();
        if (check && frame == 22) Console.WriteLine($"GPUINSTCHECK {InstancePoolDiagnostics.LastCheck ?? "none"}");
        if (pool != null && frame % 120 == 0)
        {
            var s = pool.Stats;
            Console.WriteLine($"WMSTATS gpu={s.Gpu} trees={s.Instances} chunks={s.Chunks} groups={s.Groups} entries={s.Entries} views={s.Views} capacity={s.Capacity} draws={s.Draws} shadowDraws={s.ShadowDraws} prepareMs={s.PrepareMs:F3} camEntries={s.CameraEntries} shadowEntries={s.ShadowEntries}");
        }
    },
    title: "WYRDMARK trees on InstancePool");

static void Mem(string at) => Console.WriteLine($"[wm-mem] {at}: footprint {ProcessMemory.PhysFootprint / 1048576} MB, peak {ProcessMemory.PhysFootprintPeak / 1048576} MB, managed {GC.GetTotalMemory(false) / 1048576} MB");

/// <summary>Minimal reader of the port-assets vegetation GLBs: per primitive (POSITION, NORMAL, TEXCOORD_0, COLOR_0 vec3,
/// _AMAT vec3, 16-bit indices) a Mesh with vertex colours and the aMat attribute; true = the foliage material.</summary>
static class Glb
{
    public static List<(Mesh mesh, bool foliage)> Load(string path)
    {
        var b = File.ReadAllBytes(path);
        int jlen = BitConverter.ToInt32(b, 12);
        var j = JsonDocument.Parse(b.AsMemory(20, jlen)).RootElement;
        int binStart = 20 + jlen + 8;
        var acc = j.GetProperty("accessors"); var views = j.GetProperty("bufferViews"); var mats = j.GetProperty("materials");
        float[] F(int a, int comps)
        {
            var ac = acc[a]; var bv = views[ac.GetProperty("bufferView").GetInt32()];
            int off = binStart + (bv.TryGetProperty("byteOffset", out var o) ? o.GetInt32() : 0) + (ac.TryGetProperty("byteOffset", out var o2) ? o2.GetInt32() : 0);
            int n = ac.GetProperty("count").GetInt32();
            var r = new float[n * comps]; Buffer.BlockCopy(b, off, r, 0, r.Length * 4); return r;
        }
        ushort[] I(int a)
        {
            var ac = acc[a]; var bv = views[ac.GetProperty("bufferView").GetInt32()];
            int off = binStart + (bv.TryGetProperty("byteOffset", out var o) ? o.GetInt32() : 0) + (ac.TryGetProperty("byteOffset", out var o2) ? o2.GetInt32() : 0);
            int n = ac.GetProperty("count").GetInt32();
            var r = new ushort[n]; Buffer.BlockCopy(b, off, r, 0, n * 2); return r;
        }
        var res = new List<(Mesh, bool)>();
        foreach (var prim in j.GetProperty("meshes")[0].GetProperty("primitives").EnumerateArray())
        {
            var at = prim.GetProperty("attributes");
            var pos = F(at.GetProperty("POSITION").GetInt32(), 3); var nrm = F(at.GetProperty("NORMAL").GetInt32(), 3);
            var uv = F(at.GetProperty("TEXCOORD_0").GetInt32(), 2); var col = F(at.GetProperty("COLOR_0").GetInt32(), 3);
            var amat = F(at.GetProperty("_AMAT").GetInt32(), 3);
            int n = pos.Length / 3;
            var v = new float[n * 12];
            for (int i = 0; i < n; i++)
            {
                int o = i * 12;
                v[o] = pos[i * 3]; v[o + 1] = pos[i * 3 + 1]; v[o + 2] = pos[i * 3 + 2];
                v[o + 3] = nrm[i * 3]; v[o + 4] = nrm[i * 3 + 1]; v[o + 5] = nrm[i * 3 + 2];
                v[o + 6] = uv[i * 2]; v[o + 7] = uv[i * 2 + 1];
                v[o + 8] = col[i * 3]; v[o + 9] = col[i * 3 + 1]; v[o + 10] = col[i * 3 + 2]; v[o + 11] = 1f;
            }
            var mesh = new Mesh(v, I(prim.GetProperty("indices").GetInt32()), skinned: false, colors: true);
            mesh.SetAttribute("aMat", amat, 3);
            bool foliage = mats[prim.GetProperty("material").GetInt32()].GetProperty("name").GetString()!.Contains("foliage");
            res.Add((mesh, foliage));
        }
        return res;
    }
}
