#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [wyrdmark-gpuinst] Test scene of InstancePool (GPU-driven instancing, docs/native/gpuinst.md), used by tools/check_gpuinst.cs:
// a forest of three prototypes (broadleaf, conifer: 3 mesh LODs + a billboard impostor; bush: 2 LODs) in 64 m chunks
// around the camera, hooked bark (per-instance data → wind + tint), cut-out leaves with alpha-to-coverage + translucency,
// three sun cascades, optionally a shadowed point light and spot light.
//   --check            at frame 20: every pool's GPU lists vs the CPU reference → GPUINSTCHECK … mismatches=0 PASS
//   --cpu              cull on the CPU (the reference path) even on WebGPU
//   --count N          instances (default 6000)          --lights   + a shadowed point light and spot light
//   --hide             hide every third instance (hide bits)   --churn   remove / re-add chunks at frames 6–12
//   --rules            per-cascade caster rules (cascade 1: MinLod 1; cascade 2: MinLod 2, MinSize 1)
//   --custom           the conifers drawn with a Materials.Shader (custom GLSL) material
//   --hideproto        hide a whole prototype (the conifers)
//   --noshadow         no sun shadows     --nopool  no pool at all (empty-ground reference)    --stats   pool counters at the end
//   --cam near|far|top camera presets     --band B  crossfade band (default 4)    --nodither  levels pop
//   --protoorder       [wyrdmark-flora] prototype-major draw order (the default is near-first: level-major)
//   --allentries       [wyrdmark-flora] issue every indirect entry (the default skips the entries the plan gave no room)
//   --skipgap N        [wyrdmark-flora] shortest empty stretch that splits a multi-draw, every view (default: near 1, far shadow views 8)
using System.Numerics;
using BdvEngine;

var cli = Environment.GetCommandLineArgs();
string? Arg(string k) { int i = Array.IndexOf(cli, k); return i >= 0 && i + 1 < cli.Length ? cli[i + 1] : null; }
bool Has(string k) => cli.Contains(k);
int count = int.TryParse(Arg("--count"), out var cn) ? cn : 6000;
int frames = int.TryParse(Arg("--frames"), out var fr) ? fr : 30;
float bandArg = float.TryParse(Arg("--band"), System.Globalization.CultureInfo.InvariantCulture, out var bnd) ? bnd : 4f;
string camMode = Arg("--cam") ?? "near";
bool check = Has("--check"), hide = Has("--hide"), churn = Has("--churn"), rules = Has("--rules"), lights = Has("--lights"), stats = Has("--stats");
if (Has("--cpu")) InstancePoolDiagnostics.ForceCpu = true;
if (Has("--allentries")) InstancePoolDiagnostics.SkipEmpty = false;   // [wyrdmark-flora]
if (int.TryParse(Arg("--skipgap"), out var sgap)) InstancePoolDiagnostics.SkipGap = sgap;   // [wyrdmark-flora]
long ind0 = 0, ent0 = 0, call0 = 0;
int frame = 0;
InstancePool? pool = null;
var chunks = new List<InstanceChunk>();
var chunkData = new List<(Matrix4x4[] m, int[] p, float[] d)>();

Sketch.Run(
    setup: w =>
    {
        w.Camera.Perspective(fovDegrees: 60, near: 0.3f, far: 900f);
        (w.Camera.Position, w.Camera.Target) = camMode switch
        {
            "far" => (new Vector3(-30, 14, 140), new Vector3(10, 0, -60)),
            "top" => (new Vector3(5, 120, 60), new Vector3(0, 0, -40)),
            _ => (new Vector3(4, 5, 26), new Vector3(-6, 3, -30)),
        };
        var env = w.Environment;
        env.Sky = new Vector3(0.55f, 0.65f, 0.78f);
        env.Ambient = new Vector3(0.30f, 0.33f, 0.38f);
        env.Sun.Direction = Vector3.Normalize(new Vector3(0.45f, -0.7f, 0.35f));
        env.Fog.Enabled = false;
        var sh = env.Shadows;
        sh.Enabled = !Has("--noshadow"); sh.Cascades = 3; sh.MaxDistance = 160; sh.Resolution = 2048;
        w.Add(Primitives.Plane(1400)).Material(Materials.New("gi_ground", new Color(104, 120, 84)).WithPbr(0, 1));
        if (Has("--nopool")) return;

        // ── materials ──
        var bark = Materials.New("gi_bark", new Color(110, 82, 60)).WithPbr(0, 0.95f).WithSurfaceHook(new SurfaceHook("gi_bark_wind")
        {
            Attributes = "vec4 aSeed;",
            Varyings = "float vSeed;",
            Vertex = "pos.x += sin(u_time * 1.7 + aSeed.x * 6.283) * 0.03 * max(pos.y, 0.0); vSeed = aSeed.y;",
            Fragment = "albedo *= 0.7 + 0.6 * vSeed;",
        });
        var px = new byte[64 * 64 * 4];
        var rng0 = new Random(77);
        for (int y = 0; y < 64; y++) for (int x = 0; x < 64; x++)
            {
                int o = (y * 64 + x) * 4; float n = (float)(0.5 + 0.5 * Math.Sin(x * 0.7 + Math.Sin(y * 0.45) * 2.0) * Math.Cos(y * 0.6 + x * 0.13));
                px[o] = (byte)(40 + 40 * n); px[o + 1] = (byte)(110 + 70 * n); px[o + 2] = (byte)(30 + 20 * n); px[o + 3] = (byte)(n + 0.25 * rng0.NextDouble() > 0.42 ? 255 : 0);
            }
        var leafTex = Texture.Create("gi_leaf", 64, 64, px, new TextureOptions { Srgb = true, Smooth = true, Mipmaps = true, Wrap = TextureWrap.Repeat });
        var leaf = Materials.New("gi_leaf", Color.White).WithPbr(0, 0.8f).WithMaps(map: leafTex).WithBlend(BlendMode.Cutout);
        leaf.AlphaCutoff = 0.5f; leaf.AlphaToCoverage = !Has("--noa2c"); leaf.DoubleSided = true;
        leaf.WithSurfaceHook(new SurfaceHook("gi_leaf_sway")
        {
            Attributes = "vec4 aSeed;",
            Vertex = "pos.xz += vec2(sin(u_time * 2.3 + aSeed.x * 9.0 + pos.y), cos(u_time * 1.9 + aSeed.x * 7.0)) * 0.06 * max(pos.y - 2.0, 0.0) / 4.0;",
            Light = "diffuseLight += radiance * diffuseColor * 0.5 * pow(clamp(dot(V, -L), 0.0, 1.0), 3.0);",
            Final = Has("--debuglod") ? "#ifdef GPU_INSTANCES\n color = vec3(v_giLod.y, v_giLod.x, 0.2);\n#endif" : null,
        });
        var conifer = Materials.New("gi_needles", new Color(52, 86, 58)).WithPbr(0, 0.85f).WithSurfaceHook(new SurfaceHook("gi_needles_sway")
        {
            Attributes = "vec4 aSeed;",
            Vertex = "pos.x += sin(u_time * 1.3 + aSeed.x * 6.283) * 0.04 * max(pos.y - 1.0, 0.0);",
        });
        if (Has("--custom"))
        {
            // a custom-GLSL material (Materials.Shader) on the conifers: its GPU-instance twin, per-instance data in its vertex stage
            conifer = Materials.Shader("gi_custom_conifer", @"
in float vSeedY;
void main() {
    vec3 n = normalize(v_normal); vec3 L = normalize(vec3(0.45, 0.7, 0.35));
    vec3 base = vec3(0.16, 0.30, 0.20) * (0.75 + 0.5 * vSeedY);
    fragColor = vec4(base * (0.35 + 0.65 * max(dot(n, L), 0.0)), 1.0);
}", @"
in vec4 aSeed;
out float vSeedY;
void main() { standardVertex(); vSeedY = aSeed.y; }");
        }
        var imp = Materials.New("gi_impostor", new Color(70, 110, 60)).WithPbr(0, 0.9f).WithMaps(map: leafTex).WithBlend(BlendMode.Cutout);
        imp.AlphaCutoff = 0.5f; imp.CastShadows = false; imp.DoubleSided = true;
        imp.WithSurfaceHook(new SurfaceHook("gi_impostor_bb")
        {
            WorldVertex = @"
    vec3 giRoot = u_model[3].xyz; float giS = length(u_model[1].xyz);
    vec3 giTc = u_cameraPos - giRoot; giTc.y = 0.0; giTc = normalize(giTc + vec3(1e-4, 0.0, 0.0));
    vec3 giRight = vec3(giTc.z, 0.0, -giTc.x);
    world = vec4(giRoot + giRight * (a_pos.x * 3.8 * giS) + vec3(0.0, (a_pos.y + 0.5) * 7.0 * giS, 0.0), 1.0);
    worldNormal = normalize(giTc + vec3(0.0, 0.6, 0.0));",
        });

        // ── geometry: broadleaf (trunk + crown), conifer (trunk + cone), bush ──
        Mesh Trunk(int seg, float h) => Geometry.Cylinder(0.2f, 0.32f, h, seg).Translate(0, h / 2, 0).BuildMesh();
        Mesh Crown(int detail) => Geometry.Icosahedron(1.9f, detail).Translate(0, 5.0f, 0).BuildMesh();
        Mesh ConeM(int seg) => Geometry.Cone(1.7f, 6.5f, seg).Translate(0, 4.2f, 0).BuildMesh();
        Mesh BushM(int detail) => Geometry.Icosahedron(0.7f, detail).Translate(0, 0.5f, 0).BuildMesh();
        var quad = Geometry.Plane(1, 1).BuildMesh();
        bool dither = !Has("--nodither");
        var p = new InstancePool("gi_forest", colors: false, data: ("aSeed", 4)) { LodScale = 1f };
        var broad = new InstancePrototype("broadleaf") { Band = bandArg }
            .Lod(30, (Trunk(12, 4.2f), bark), (Crown(2), leaf))
            .Lod(90, (Trunk(6, 4.2f), bark), (Crown(1), leaf))
            .Lod(250, (Trunk(4, 4.2f), bark), (Crown(0), leaf))
            .Lod(800, (quad, imp));
        broad.Levels[3].CastShadows = false;
        var fir = new InstancePrototype("conifer") { Band = bandArg }
            .Lod(30, (Trunk(10, 2.5f), bark), (ConeM(16), conifer))
            .Lod(90, (Trunk(5, 2.5f), bark), (ConeM(8), conifer))
            .Lod(250, (Trunk(3, 2.5f), bark), (ConeM(5), conifer))
            .Lod(800, (quad, imp));
        fir.Levels[3].CastShadows = false;
        var bush = new InstancePrototype("bush") { Band = bandArg * 0.5f }.Lod(25, (BushM(1), leaf)).Lod(60, (BushM(0), leaf));
        foreach (var pr in new[] { broad, fir, bush }) foreach (var l in pr.Levels) l.Dither = dither;
        p.AddPrototype(broad); p.AddPrototype(fir); p.AddPrototype(bush);
        if (rules)
        {
            p.CascadeRules[1] = new InstanceShadowRule(minLod: 1);
            p.CascadeRules[2] = new InstanceShadowRule(minLod: 2, minSize: 1f);
        }
        // ── instances: 64 m chunks over 768 m × 768 m ──
        var rng = new Random(4242);
        const int CH = 64, N = 12;
        int perChunk = Math.Max(1, count / (N * N));
        for (int cz = 0; cz < N; cz++)
            for (int cx = 0; cx < N; cx++)
            {
                var m = new Matrix4x4[perChunk]; var pr = new int[perChunk]; var d = new float[perChunk * 4];
                for (int i = 0; i < perChunk; i++)
                {
                    float x = (cx - N / 2) * CH + (float)rng.NextDouble() * CH, z = (cz - N / 2) * CH + (float)rng.NextDouble() * CH;
                    float s = 0.7f + 0.7f * (float)rng.NextDouble(), yaw = (float)(rng.NextDouble() * Math.PI * 2);
                    int kind = rng.Next(10) < 4 ? 0 : rng.Next(10) < 7 ? 1 : 2;
                    m[i] = Matrix4x4.CreateScale(s) * Matrix4x4.CreateRotationY(yaw) * Matrix4x4.CreateTranslation(x, 0, z);
                    pr[i] = kind;
                    d[i * 4] = (float)rng.NextDouble(); d[i * 4 + 1] = (float)rng.NextDouble();
                }
                chunkData.Add((m, pr, d));
                chunks.Add(p.AddChunk(m, pr, d, key: (cx, cz)));
            }
        if (hide) for (int c = 0; c < chunks.Count; c++) for (int i = 0; i < perChunk; i += 3) p.SetHidden(chunks[c], i, true);
        if (Has("--hideproto")) p.SetPrototypeVisible(1, false);   // every conifer off (WYRDMARK setReveal)
        if (Has("--protoorder")) p.DrawOrder = InstanceDrawOrder.Prototype;   // [wyrdmark-flora]
        var node = new SimObject(w.NextId(), "gi_forest"); node.AddComponent(p); w.Add(node);
        pool = p;
        if (lights)
        {
            var a = w.AddPointLight(new Vector3(-4, 3.5f, 6), new Color(255, 180, 110), 30f, 26f, LightFalloff.Physical);
            var lc = a.Object.GetComponent<LightComponent>()!; lc.CastShadows = true; lc.ShadowNear = 0.1f;
            var spot = new SimObject(w.NextId(), "gi_spot");
            spot.Transform.Position = new Vector3(8, 9, 10);
            var sc = new LightComponent { Type = LightType.Spot, Color = new Vector3(0.9f, 0.95f, 1f), Intensity = 60f, Range = 60f, SpotAngle = 50f, Falloff = LightFalloff.Physical, CastShadows = true,
                                          Direction = Vector3.Normalize(new Vector3(-0.5f, -0.8f, -1f)) };
            spot.AddComponent(sc); w.Add(spot);
        }
        Console.WriteLine($"[gi] {p.InstanceCount} instances in {p.ChunkCount} chunks, {p.Prototypes.Count} prototypes");
    },
    update: (w, dt) =>
    {
        frame++;
        if (pool == null) return;
        if (churn && frame >= 6 && frame <= 12)
        {
            // remove every other chunk, then put them back (pages recycled, generations bumped)
            for (int c = frame % 2; c < chunks.Count; c += 2)
            {
                if (frame < 10) { pool.RemoveChunk(chunks[c]); }
                else if (!pool.Valid(chunks[c])) { var (m, pr, d) = chunkData[c]; chunks[c] = pool.AddChunk(m, pr, d); if (hide) for (int i = 0; i < m.Length; i += 3) pool.SetHidden(chunks[c], i, true); }
            }
        }
        if (check && frame == 20) InstancePoolDiagnostics.RequestCheck();
        if (check && frame == 22)
        {
            var r = InstancePoolDiagnostics.LastCheck;
            bool pass = r != null && r.Contains(" mismatches=0 ") && r.Contains(" overflow=0 ") && r.Contains(" args_bad=0") && !r.Contains(" entries=0 ");
            Console.WriteLine($"GPUINSTCHECK {r ?? "no check ran (GL, or CPU path)"} {(pass ? "PASS" : "FAIL")}");
        }
        if (stats && frame == frames - 2) { ind0 = InstancePoolDiagnostics.IndirectDraws; ent0 = InstancePoolDiagnostics.IndirectEntries; call0 = InstancePoolDiagnostics.IndirectCalls; }
        if (stats && frame == frames - 1)
        {
            var s = pool.Stats;
            Console.WriteLine($"GPUINSTINDIRECT issued={InstancePoolDiagnostics.IndirectDraws - ind0} entries={InstancePoolDiagnostics.IndirectEntries - ent0} calls={InstancePoolDiagnostics.IndirectCalls - call0}");   // [wyrdmark-flora] one frame
            Console.WriteLine($"GPUINSTSTATS gpu={s.Gpu} instances={s.Instances} chunks={s.Chunks} pages={s.Pages} groups={s.Groups} entries={s.Entries} views={s.Views} capacity={s.Capacity} draws={s.Draws} shadowDraws={s.ShadowDraws} camEntries={s.CameraEntries} shadowEntries={s.ShadowEntries} prepareMs={s.PrepareMs:F3} mdi={InstancePoolDiagnostics.MultiDrawCalls}");
        }
    },
    title: "gpuinst gate");
