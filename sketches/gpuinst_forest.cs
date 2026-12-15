#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [wyrdmark-gpuinst] 100 000+ trees, 20 species × 3 mesh LODs + a billboard impostor level, in 64 m chunks over a
// 2.56 km square, three sun cascades — InstancePool (GPU-driven: compute cull + LOD + MultiDrawIndexedIndirect) against the
// way WYRDMARK / MALLEUS do it today (InstancedMeshComponent pools per species × LOD refilled on the CPU as the camera moves).
// ENGINE TEST RIG — placeholder geometry: the real exported WYRDMARK vegetation (wyrdmark/port-assets/) replaces it when
// it is published (--assets DIR).
//   dotnet run -c Release sketches/gpuinst_forest.cs -- --shot x.png [--mode gpu|cpu|imc] [--count N] [--fly] [--bench F]
//   --mode gpu   InstancePool, compute culling (default on WebGPU)    cpu  InstancePool, CPU culling (the GL path)
//   --mode imc   baseline: one InstancedMeshComponent per (species, LOD), refilled on the CPU every 20 m of travel /
//                every frame with --refill-every-frame (WYRDMARK veg.ts fill + three's per-object culling)
//   --fly        the camera flies a fixed loop over the forest (streaming-like refills for imc)
//   --perf       print FORESTPERF lines (render CPU ms per frame, pool prepare ms, draws) every 60 frames
using System.Diagnostics;
using System.Numerics;
using BdvEngine;

var cli = Environment.GetCommandLineArgs();
string? Arg(string k) { int i = Array.IndexOf(cli, k); return i >= 0 && i + 1 < cli.Length ? cli[i + 1] : null; }
bool Has(string k) => cli.Contains(k);
int count = int.TryParse(Arg("--count"), out var cn) ? cn : 100_000;
string mode = Arg("--mode") ?? "gpu";
bool fly = Has("--fly"), perf = Has("--perf"), everyFrame = Has("--refill-every-frame");
if (mode == "cpu") InstancePoolDiagnostics.ForceCpu = true;
const int Species = 20, CH = 64, N = 40;                     // 40 × 40 chunks of 64 m = 2.56 km
float[] lodDist = { 30, 120, 300, 1400 };                     // LOD0 ≤ 30 m, LOD1 ≤ 120 m, LOD2 ≤ 300 m, impostor ≤ 1.4 km
int frame = 0; double t = 0;
InstancePool? pool = null;
// baseline (imc): per species × level an InstancedMeshComponent; per-chunk cached matrices
var imc = new InstancedMeshComponent[Species, 4];
var chunkM = new List<Matrix4x4[]>(); var chunkP = new List<int[]>(); var chunkD = new List<float[]>(); var chunkCol = new List<Vector4[]>(); var chunkC = new List<Vector2>();
Vector3 lastFill = new(float.MaxValue);
var sw = new Stopwatch(); double ImcLastMs = 0; double accRender = 0, accPrep = 0; int accN = 0;

Sketch.Run(
    setup: w =>
    {
        w.Camera.Perspective(fovDegrees: 60, near: 0.3f, far: 1600f);
        w.Camera.Position = new Vector3(0, 7, 40); w.Camera.Target = new Vector3(-20, 4, -60);
        var env = w.Environment;
        env.Sky = new Vector3(0.55f, 0.65f, 0.78f);
        env.Ambient = new Vector3(0.30f, 0.33f, 0.38f);
        env.Sun.Direction = Vector3.Normalize(new Vector3(0.45f, -0.7f, 0.35f));
        env.Fog.Enabled = true; env.Fog.Color = new Vector3(0.62f, 0.7f, 0.8f); env.Fog.Density = 0.0012f;
        var sh = env.Shadows; sh.Enabled = !Has("--noshadow"); sh.Cascades = 3; sh.MaxDistance = 180; sh.Resolution = 2048;
        w.Add(Primitives.Plane(3000)).Material(Materials.New("fo_ground", new Color(96, 112, 76)).WithPbr(0, 1));

        // ── 20 rig species: trunk + crown at 3 detail levels, an impostor card level ──
        var px = new byte[64 * 64 * 4]; var r0 = new Random(77);
        for (int y = 0; y < 64; y++) for (int x = 0; x < 64; x++)
            {
                int o = (y * 64 + x) * 4; float n = (float)(0.5 + 0.5 * Math.Sin(x * 0.7 + Math.Sin(y * 0.45) * 2.0) * Math.Cos(y * 0.6 + x * 0.13));
                px[o] = (byte)(200 + 55 * n); px[o + 1] = (byte)(200 + 55 * n); px[o + 2] = (byte)(200 + 55 * n); px[o + 3] = (byte)(n + 0.25 * r0.NextDouble() > 0.42 ? 255 : 0);
            }
        var leafTex = Texture.Create("fo_leaf", 64, 64, px, new TextureOptions { Srgb = true, Smooth = true, Mipmaps = true, Wrap = TextureWrap.Repeat });
        var wind = new SurfaceHook("fo_wind")
        {
            Attributes = "vec4 aSeed;",
            Vertex = "pos.x += sin(u_time * 1.6 + aSeed.x * 6.283) * 0.025 * max(pos.y - 1.0, 0.0);",
        };
        var bark = Materials.New("fo_bark", new Color(104, 80, 62)).WithPbr(0, 0.95f).WithSurfaceHook(wind);
        var leafHook = new SurfaceHook("fo_leaf_wind")
        {
            Attributes = "vec4 aSeed; vec4 aTint;",
            Varyings = "vec3 vTint;",
            Vertex = "pos.x += sin(u_time * 1.6 + aSeed.x * 6.283) * 0.025 * max(pos.y - 1.0, 0.0); vTint = aTint.rgb;",
            Fragment = "albedo *= vTint;",
        };
        var impostorHook = new SurfaceHook("fo_impostor")
        {
            Attributes = "vec4 aSeed; vec4 aTint;",
            Varyings = "vec3 vTint;",
            Vertex = "vTint = aTint.rgb;",
            Fragment = "albedo *= vTint;",
            WorldVertex = @"
    vec3 r = u_model[3].xyz; float s = length(u_model[1].xyz);
    vec3 tc = u_cameraPos - r; tc.y = 0.0; tc = normalize(tc + vec3(1e-4, 0.0, 0.0));
    vec3 rt = vec3(tc.z, 0.0, -tc.x);
    world = vec4(r + rt * (a_pos.x * aSeed.z * s) + vec3(0.0, (a_pos.y + 0.5) * aSeed.w * s, 0.0), 1.0);
    worldNormal = normalize(tc + vec3(0.0, 0.7, 0.0));",
        };
        var rng = new Random(9);
        var protos = new InstancePrototype[Species];
        var quad = Geometry.Plane(1, 1).BuildMesh();
        // one foliage material and one impostor material for every species (WYRDMARK: one veg material, per-instance tint)
        var leafShared = Materials.New("fo_leaf", Color.White).WithPbr(0, 0.8f).WithMaps(map: leafTex).WithBlend(BlendMode.Cutout).WithSurfaceHook(leafHook);
        leafShared.AlphaCutoff = 0.5f; leafShared.AlphaToCoverage = true; leafShared.DoubleSided = true;
        var impShared = Materials.New("fo_imp", Color.White).WithPbr(0, 0.9f).WithMaps(map: leafTex).WithBlend(BlendMode.Cutout).WithSurfaceHook(impostorHook);
        impShared.AlphaCutoff = 0.5f; impShared.CastShadows = false; impShared.DoubleSided = true;
        var tints = new Vector4[Species];
        var leafMats = new Material[Species]; var impMats = new Material[Species];
        var parts = new (Mesh trunk, Mesh crown)[Species, 3];
        for (int s = 0; s < Species; s++)
        {
            bool conifer = s % 3 == 1;
            float h = 3.5f + (float)rng.NextDouble() * 5f, cr = 1.2f + (float)rng.NextDouble() * 1.6f;
            var tint = new Color((byte)rng.Next(40, 110), (byte)rng.Next(90, 160), (byte)rng.Next(30, 80));
            tints[s] = tint.ToVector4();
            var leaf = leafShared;
            leafMats[s] = leaf;
            for (int l = 0; l < 3; l++)
            {
                int seg = new[] { 10, 6, 4 }[l];
                var trunk = Geometry.Cylinder(0.12f + 0.05f * cr, 0.2f + 0.07f * cr, h, seg).Translate(0, h / 2, 0).BuildMesh();
                var crown = conifer ? Geometry.Cone(cr, h * 1.1f, new[] { 14, 8, 5 }[l]).Translate(0, h * 0.95f, 0).BuildMesh()
                                    : Geometry.Icosahedron(cr, 2 - l).Translate(0, h + cr * 0.6f, 0).BuildMesh();
                parts[s, l] = (trunk, crown);
            }
            var p = new InstancePrototype($"species{s}") { Band = 4f }
                .Lod(lodDist[0], (parts[s, 0].trunk, bark), (parts[s, 0].crown, leaf))
                .Lod(lodDist[1], (parts[s, 1].trunk, bark), (parts[s, 1].crown, leaf))
                .Lod(lodDist[2], (parts[s, 2].trunk, bark), (parts[s, 2].crown, leaf));
            var imp = impShared;
            impMats[s] = imp;
            p.Lod(lodDist[3], (quad, imp));
            p.Levels[3].CastShadows = false;
            protos[s] = p;
        }
        // ── placement: 40 × 40 chunks ──
        int per = Math.Max(1, count / (N * N));
        var rp = new Random(4242);
        double addMs = 0;
        for (int cz = 0; cz < N; cz++)
            for (int cx = 0; cx < N; cx++)
            {
                var m = new Matrix4x4[per]; var pr = new int[per]; var d = new float[per * 8]; var col = new Vector4[per];
                for (int i = 0; i < per; i++)
                {
                    float x = (cx - N / 2) * CH + (float)rp.NextDouble() * CH, z = (cz - N / 2) * CH + (float)rp.NextDouble() * CH;
                    float sc = 0.75f + 0.6f * (float)rp.NextDouble(), yaw = (float)(rp.NextDouble() * Math.PI * 2);
                    m[i] = Matrix4x4.CreateScale(sc) * Matrix4x4.CreateRotationY(yaw) * Matrix4x4.CreateTranslation(x, 0, z);
                    int s = ((cx / 6 + cz / 6) * 7 + rp.Next(4)) % Species;
                    pr[i] = s; col[i] = tints[s] * (0.85f + 0.3f * (float)rp.NextDouble()); col[i].W = 1;
                    var b = protos[s].GetBounds();
                    d[i * 8] = (float)rp.NextDouble(); d[i * 8 + 1] = (float)rp.NextDouble(); d[i * 8 + 2] = (b.Max.X - b.Min.X) * 1.1f; d[i * 8 + 3] = (b.Max.Y - b.Min.Y) * 1.02f;
                    d[i * 8 + 4] = col[i].X; d[i * 8 + 5] = col[i].Y; d[i * 8 + 6] = col[i].Z; d[i * 8 + 7] = 1f;
                }
                chunkM.Add(m); chunkP.Add(pr); chunkD.Add(d); chunkCol.Add(col); chunkC.Add(new Vector2((cx - N / 2 + 0.5f) * CH, (cz - N / 2 + 0.5f) * CH));
                if (mode != "imc") { pool ??= new InstancePool("forest", data: new[] { ("aSeed", 4), ("aTint", 4) }); if (pool.Prototypes.Count == 0) foreach (var p in protos) pool.AddPrototype(p); long ta = Stopwatch.GetTimestamp(); pool.AddChunk(m, pr, d); addMs += Stopwatch.GetElapsedTime(ta).TotalMilliseconds; }
            }
        if (pool != null)
        {
            pool.CascadeRules[1] = new InstanceShadowRule(minLod: 1);
            pool.CascadeRules[2] = new InstanceShadowRule(minLod: 2, minSize: 1.5f, minDistance: 40);
            var node = new SimObject(w.NextId(), "forest"); node.AddComponent(pool); w.Add(node);
            Console.WriteLine($"[forest] InstancePool: {pool.InstanceCount} instances, {pool.ChunkCount} chunks, {Species} species × 4 levels; AddChunk total {addMs:F1} ms ({addMs * 1000 / Math.Max(1, pool.InstanceCount):F2} µs per instance)");
        }
        else
        {
            var root = new SimObject(w.NextId(), "forest.imc"); w.Add(root);
            for (int s = 0; s < Species; s++)
                for (int l = 0; l < 4; l++)
                {
                    // one component per (species, level, part): the per-def-per-LOD pools of WYRDMARK (two parts → two pools)
                    var trunk = l < 3 ? new InstancedMeshComponent(parts[s, l].trunk, bark, 1) { Count = 0 } : null;
                    var c = new InstancedMeshComponent(l < 3 ? parts[s, l].crown : quad, l < 3 ? leafMats[s] : impMats[s], 1) { Count = 0 };
                    c.SetInstanceAttribute("aSeed", 4); c.SetInstanceAttribute("aTint", 4);
                    if (l == 3) c.ShadowCount = 0;
                    var n1 = new SimObject(w.NextId(), $"imc.{s}.{l}"); n1.AddComponent(c); root.AddChild(n1);
                    if (trunk != null) { trunk.SetInstanceAttribute("aSeed", 4); var n2 = new SimObject(w.NextId(), $"imc.{s}.{l}.t"); n2.AddComponent(trunk); root.AddChild(n2); imcTrunk[s, l] = trunk; }
                    imc[s, l] = c;
                }
            Console.WriteLine($"[forest] InstancedMeshComponent baseline: {chunkM.Count * per} instances, {Species * 7} components");
        }
    },
    update: (w, dt) =>
    {
        frame++; t += dt;
        if (fly)
        {
            float a = (float)(t * 0.05);
            var p = new Vector3(MathF.Sin(a) * 700, 9 + 4 * MathF.Sin(a * 3), MathF.Cos(a) * 700);
            w.Camera.Position = p; w.Camera.Target = p + new Vector3(MathF.Cos(a), -0.08f, -MathF.Sin(a)) * 50;
        }
        if (mode == "imc") ImcFill(w.Camera.Position);
        if (perf)
        {
            accRender += Engine.LastRenderWorkMs; accPrep += pool?.Stats.PrepareMs ?? ImcLastMs; accN++;
            if (frame % 60 == 0)
            {
                var s = pool?.Stats;
                Console.WriteLine($"FORESTPERF mode={mode} frame={frame} renderCpuMs={accRender / accN:F3} prepMs={accPrep / accN:F3} draws={GLStats.DrawCalls} poolDraws={s?.Draws ?? -1} shadowDraws={s?.ShadowDraws ?? -1} capacity={s?.Capacity ?? -1} gcMB={GC.GetTotalMemory(false) / 1048576.0:F0}");
                accRender = accPrep = 0; accN = 0;
            }
        }
    },
    title: "gpuinst forest (engine test rig)");

// ── the baseline: CPU LOD fill into per-(species, level) InstancedMeshComponents (WYRDMARK kernel/veg.ts, natively) ──
static int Level(float d, float[] lod) { for (int l = 0; l < lod.Length; l++) if (d < lod[l]) return l; return -1; }
void ImcFill(Vector3 cam)
{
    if (!everyFrame && Vector3.DistanceSquared(cam, lastFill) < 20 * 20) { ImcLastMs = 0; return; }
    lastFill = cam;
    long t0 = Stopwatch.GetTimestamp();
    var counts = new int[Species, 4];
    var buf = ImcBuf;
    for (int c = 0; c < chunkM.Count; c++)
    {
        var cc = chunkC[c]; float dc = Vector2.Distance(cc, new Vector2(cam.X, cam.Z));
        if (dc - CH * 0.71f > lodDist[3]) continue;
        var m = chunkM[c]; var pr = chunkP[c]; var dd = chunkD[c]; var cl = chunkCol[c];
        for (int i = 0; i < m.Length; i++)
        {
            float d = Vector3.Distance(cam, m[i].Translation);
            int l = Level(d, lodDist); if (l < 0) continue;
            int s = pr[i]; int k = counts[s, l]++;
            var list = buf[s, l] ??= new List<Matrix4x4>(); var dl = ImcData[s, l] ??= new List<Vector4>();
            var v = new Vector4(dd[i * 8], dd[i * 8 + 1], dd[i * 8 + 2], dd[i * 8 + 3]);
            var cll = ImcCol[s, l] ??= new List<Vector4>();
            if (k < list.Count) { list[k] = m[i]; dl[k] = v; cll[k] = cl[i]; } else { list.Add(m[i]); dl.Add(v); cll.Add(cl[i]); }
        }
    }
    for (int s = 0; s < Species; s++)
        for (int l = 0; l < 4; l++)
        {
            int n = counts[s, l]; var c = imc[s, l]; var tr = imcTrunk[s, l];
            foreach (var comp in tr != null ? new[] { c, tr } : new[] { c })
            {
                if (comp.Capacity < n) { int cap = Math.Max(n, comp.Capacity * 2); comp.SetMatrixData(new float[cap * 16]); comp.SetInstanceAttribute("aSeed", 4, new float[cap * 4]); if (!ReferenceEquals(comp, tr)) comp.SetInstanceAttribute("aTint", 4, new float[cap * 4]); }
                var md = comp.MatrixData; var list = buf[s, l]; var dl = ImcData[s, l]; var ad = comp.FindInstanceAttribute("aSeed")!;
                for (int i = 0; i < n; i++)
                {
                    var mm = list![i]; System.Runtime.InteropServices.MemoryMarshal.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(md.AsSpan(i * 16, 16)), in mm);
                    var v = dl![i]; ad.Data[i * 4] = v.X; ad.Data[i * 4 + 1] = v.Y; ad.Data[i * 4 + 2] = v.Z; ad.Data[i * 4 + 3] = v.W;
                    if (!ReferenceEquals(comp, tr)) { var tn = comp.FindInstanceAttribute("aTint")!; var cv = ImcCol[s, l]![i]; tn.Data[i * 4] = cv.X; tn.Data[i * 4 + 1] = cv.Y; tn.Data[i * 4 + 2] = cv.Z; tn.Data[i * 4 + 3] = 1; }
                }
                comp.Count = n; comp.MarkMatricesDirty(); ad.MarkDirty(); comp.FindInstanceAttribute("aTint")?.MarkDirty();
            }
        }
    ImcLastMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
}
partial class Program
{
    static readonly List<Matrix4x4>?[,] ImcBuf = new List<Matrix4x4>?[20, 4];
    static readonly List<Vector4>?[,] ImcData = new List<Vector4>?[20, 4];
    static readonly List<Vector4>?[,] ImcCol = new List<Vector4>?[20, 4];
    static readonly InstancedMeshComponent?[,] imcTrunk = new InstancedMeshComponent?[20, 4];
}
