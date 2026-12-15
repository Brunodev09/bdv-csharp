#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [shadows] The scenes of tools/check_shadows.cs — each one also exists as a three.js r186 page
// (tools/baselines/three/pages/shadows.js, same geometry, lights and camera), so the shadows can be compared.
//
//   dotnet run sketches/shadow_gate.cs -- --shot out.png --size 800x450 --dpr 1 --scene csm|point|foliage|skinned [--noshadow]
//        [--filter pcf|pcss] [--cascades N] [--yaw deg] [--pitch deg] [--dx m] [--nosnap] [--gl]
//   dotnet run -c Release sketches/shadow_gate.cs -- --scene perf --bench 300 [--noshadow] [--n 4000]   (perf report)
//
// Lighting is linear and unambient (Lit shading, no ambient, no tonemap): a render with shadows divided by the same
// render without them is the shadow visibility, in either engine.
using BdvEngine;
using System.Numerics;

string scene = Arg("--scene", "csm");
bool shadows = !args.Contains("--noshadow");
bool pcss = Arg("--filter", "pcf") == "pcss";
float yaw = float.Parse(Arg("--yaw", "0"), System.Globalization.CultureInfo.InvariantCulture);
float pitch = float.Parse(Arg("--pitch", "0"), System.Globalization.CultureInfo.InvariantCulture);
float dx = float.Parse(Arg("--dx", "0"), System.Globalization.CultureInfo.InvariantCulture);
int nPerf = int.Parse(Arg("--n", "4000"));
int sweep = int.Parse(Arg("--sweep", "0")), sweepFrame = 0;
int only = int.Parse(Arg("--light", "-1"));   // keep only light N (point: 0 / 1; skinned: 0 = sun, 1 = point)
int dark = int.Parse(Arg("--dark", "-1"));     // [wyrdmark-bgpu] point scene: light N stays (shadowed) at intensity 0
int faceLog = 0;
var stats = new System.Diagnostics.Stopwatch();

Sketch.Run(setup: w =>
{
    var env = w.Environment;
    env.Ambient = Vector3.Zero;
    env.AmbientGround = null;
    env.Sky = new Vector3(0.05f, 0.06f, 0.08f);
    env.Fog.Enabled = false;
    var sh = env.Shadows;
    sh.Strength = 1f;
    // the sun of the outdoor scenes: SunLight(0xffffff, 3) at (0.45, 0.8, 0.35) in three
    void Sun(float intensity = 0.9f)
    {
        env.Sun = new DirectionalLight(-new Vector3(0.45f, 0.8f, 0.35f), new Vector3(intensity));
        sh.Enabled = shadows;
        sh.Cascades = int.Parse(Arg("--cascades", "2"));
        sh.MaxDistance = float.Parse(Arg("--maxdist", "100"), System.Globalization.CultureInfo.InvariantCulture);
        sh.SplitLambda = float.Parse(Arg("--lambda", "0.5"), System.Globalization.CultureInfo.InvariantCulture);   // three's SunLight: 0.5
        sh.Resolution = int.Parse(Arg("--res", "2048"));
        sh.SoftnessTexels = float.Parse(Arg("--soft", "2"), System.Globalization.CultureInfo.InvariantCulture);   // three radius 3 ≈ 2 (three's kernel is 3 × 1.5 texels)
        sh.Filter = pcss ? ShadowFilter.Pcss : ShadowFilter.Three;
        if (pcss) sh.LightAngle = 2.5f;
    }
    void NoSun() { env.Sun = new DirectionalLight(new Vector3(0, -1, 0), Vector3.Zero); sh.Enabled = false; }
    void Cam(float fov, Vector3 pos, Vector3 target, float near = 0.1f, float far = 400f)
    {
        w.Camera.Perspective(fov, near, far);
        // --yaw / --pitch turn the camera about its own position, --dx slides it sideways (stability checks)
        var fwd = Vector3.Normalize(target - pos);
        var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw * MathF.PI / 180f);
        fwd = Vector3.Transform(fwd, q);
        var right = Vector3.Normalize(Vector3.Cross(fwd, Vector3.UnitY));
        fwd = Vector3.Transform(fwd, Quaternion.CreateFromAxisAngle(right, pitch * MathF.PI / 180f));
        pos += right * dx;
        w.Camera.Position = pos; w.Camera.LookAt(pos + fwd * 10f);
    }
    Material Mat(string name, Color c) { var m = Materials.New(name, c); m.Roughness = 1f; return m; }
    void Box(string name, float x, float y, float z, float sx, float sy, float sz, Color c) =>
        w.Add(Geometry.Box(sx, sy, sz).Translate(0, sy / 2, 0)).At(x, y, z).Material(Mat(name, c));

    switch (scene)
    {
        case "csm":
        {
            Sun();
            if (args.Contains("--nosnap")) CascadedShadowMap.DebugNoSnap = true;
            if (args.Contains("--steep")) Cam(55, new Vector3(0, 6f, 4f), new Vector3(0, 0, -2f));   // the pixel stability check's view
            else Cam(55, new Vector3(0, 3.2f, 9), new Vector3(0, 0.6f, -8));
            w.Add(Primitives.Plane(200)).Material(Mat("g_ground", new Color(128, 128, 128)));
            Box("g_b0", -2, 0, 4, 1, 1, 1, new Color(192, 80, 48)); Box("g_b1", 2.2f, 0, 2, 0.6f, 2.5f, 0.6f, new Color(48, 96, 192));
            Box("g_b2", 0, 0, -6, 3, 1.5f, 0.5f, new Color(208, 160, 64)); Box("g_b3", -6, 0, -20, 2, 4, 2, new Color(128, 128, 128));
            Box("g_b4", 5, 0, -35, 3, 6, 3, new Color(144, 144, 112)); Box("g_b5", -10, 0, -60, 4, 10, 4, new Color(160, 112, 80));
            Box("g_b6", 9, 0, -80, 3, 12, 3, new Color(120, 140, 160));
            var post = Mat("g_post", new Color(106, 74, 48));
            var pm = Geometry.Box(0.3f, 2f, 0.3f).Translate(0, 1, 0).ToMesh();
            for (int i = 0; i < 12; i++) w.Add(pm, post).At(-7 + i * 1.3f, 0, -3 - i * 1.6f);
            // a thin slab at grazing light (acne check) and a fence of thin bars (fine detail at distance)
            w.Add(Geometry.Box(6, 0.05f, 2).Translate(0, 0.025f, 0)).At(-4, 1.2f, -10).Material(Mat("g_slab", new Color(150, 150, 150)));
            for (int i = 0; i < 20; i++) Box("g_bar", 2 + i * 0.35f, 0, -14, 0.08f, 1.6f, 0.08f, new Color(90, 90, 90));
            break;
        }
        case "point":
        {
            NoSun();
            Cam(60, new Vector3(0, 2.2f, 5.5f), new Vector3(0, 1f, 0), 0.05f, 100f);
            var wall = Mat("p_wall", new Color(200, 200, 200));
            w.Add(Primitives.Plane(12)).Material(wall);
            w.Add(Geometry.Box(12, 4, 0.2f).Translate(0, 2, 0)).At(0, 0, -3).Material(wall);
            w.Add(Geometry.Box(0.2f, 4, 12).Translate(0, 2, 0)).At(-4, 0, 0).Material(wall);
            w.Add(Geometry.Box(0.2f, 4, 12).Translate(0, 2, 0)).At(4, 0, 0).Material(wall);
            Box("p_box", -0.8f, 0, -0.5f, 0.8f, 0.8f, 0.8f, new Color(200, 90, 50));
            Box("p_col", 1.1f, 0, -0.2f, 0.3f, 1.6f, 0.3f, new Color(70, 110, 200));
            Box("p_shelf", 0.2f, 1.22f, -1.4f, 1.2f, 0.06f, 0.8f, new Color(120, 90, 60));
            Box("p_stool", -2.2f, 0, 0.8f, 0.5f, 0.5f, 0.5f, new Color(150, 150, 90));
            if (only != 1) Light(w, new Vector3(-0.2f, 1.1f, 0.6f), new Color(255, 170, 90), dark == 0 ? 0f : 6f, 9f);
            if (only != 0) Light(w, new Vector3(2.4f, 2.4f, -1.6f), new Color(150, 180, 255), dark == 1 ? 0f : 5f, 9f);
            if (pcss) env.Shadows.Point.Filter = ShadowFilter.Pcss;
            break;
        }
        case "foliage":
        {
            Sun();
            if (args.Contains("--top")) Cam(50, new Vector3(0.01f, 9, 0.6f), new Vector3(0, 0, 0.5f));
            else Cam(50, new Vector3(0, 4.5f, 7), new Vector3(0, 0.3f, 0));
            w.Add(Primitives.Plane(60)).Material(Mat("f_ground", new Color(128, 128, 128)));
            var tex = Texture.Create("f_leaf", 16, 16, LeafRgba(), TextureOptions.Pixel);
            var hook = new SurfaceHook("gate_sway") { Uniforms = "uniform float u_sway;", Vertex = "pos.x += pos.y * 0.35 * sin(u_sway + u_model[3].x * 1.7 + u_model[3].z * 0.9);" };
            var leaf = Mat("f_leaf", new Color(80, 160, 70)).WithMaps(tex).WithBlend(BlendMode.Cutout).WithSurfaceHook(hook).TwoSided().Set("u_sway", 0.8f);
            leaf.AlphaCutoff = 0.5f;
            leaf.CastShadows = true;
            var cards = new InstancedMeshComponent(LeafMesh(), leaf, 400);
            uint seed = 12345;
            for (int i = 0; i < 400; i++)
            {
                float x = -4 + (i % 20) * 0.4f + Rnd(ref seed) * 0.2f, z = -4 + (i / 20) * 0.4f + Rnd(ref seed) * 0.2f;
                float a = Rnd(ref seed) * 6.2831853f, t = 0.3f + Rnd(ref seed) * 0.5f;
                var m = Matrix4x4.CreateRotationX(-t) * Matrix4x4.CreateRotationY(a) * Matrix4x4.CreateTranslation(x, 0.9f + Rnd(ref seed) * 0.6f, z);
                cards.SetMatrixAt(i, m);
            }
            var node = new SimObject(w.NextId(), "f_cards"); node.AddComponent(cards); w.Add(node);
            break;
        }
        case "skinned":
        {
            Sun();
            if (only == 1) { env.Sun = new DirectionalLight(new Vector3(0, -1, 0), Vector3.Zero); sh.Enabled = false; }
            Cam(50, new Vector3(1.5f, 3.5f, 6), new Vector3(-0.5f, 1, 0));
            w.Add(Primitives.Plane(60)).Material(Mat("s_ground", new Color(128, 128, 128)));
            var (_, skinned) = Column(0.5f, 3f, 6);
            var m = Mat("s_tube", new Color(176, 96, 144));
            MaterialManager.Register(m);
            var node = new SimObject(w.NextId(), "s_tube");
            node.Transform.Position = new Vector3(-1, 0, 0);
            var j0 = new SimObject(w.NextId(), "j0"); var j1 = new SimObject(w.NextId(), "j1");
            j1.Transform.Position = new Vector3(0, 1.5f, 0);
            node.AddChild(j0); j0.AddChild(j1);
            w.Add(node);
            var skin = Skin.Bind(node, j0, j1);
            node.AddComponent(new SkinnedMeshComponent(skinned, m.Name, skin));
            j1.Transform.Orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 1.0f);
            j1.Transform.UseOrientation = true;
            if (only != 0) Light(w, new Vector3(0.6f, 1.6f, 1.4f), new Color(255, 200, 140), 4f, 8f);
            break;
        }
        case "perf":
        {
            // thousands of casters: nPerf boxes (shared mesh + material → the GPU scene on WebGPU / instancing on GL),
            // 3000 swaying instanced leaf cards, 12 skinned tubes, 4 cascades and 2 shadowed point lights
            Sun();
            sh.Cascades = int.Parse(Arg("--cascades", "4"));
            sh.MaxDistance = 120f;
            sh.FarCascadeInterval = int.Parse(Arg("--stagger", "1"));
            Cam(60, new Vector3(0, 2.5f, 30), new Vector3(0, 1, 0));
            w.Add(Primitives.Plane(400)).Material(Mat("q_ground", new Color(128, 128, 128)));
            var bm = Geometry.Box(1, 1, 1).Translate(0, 0.5f, 0).ToMesh();
            var bmat = Mat("q_box", new Color(150, 120, 100));
            uint seed = 777;
            int side = (int)MathF.Ceiling(MathF.Sqrt(nPerf));
            for (int i = 0; i < nPerf; i++)
            {
                float x = -100 + (i % side) * 200f / side + Rnd(ref seed) * 2, z = -100 + (i / side) * 200f / side + Rnd(ref seed) * 2;
                w.Add(bm, bmat).At(x, 0, z).Scale(0.6f + Rnd(ref seed), 0.5f + Rnd(ref seed) * 3f, 0.6f + Rnd(ref seed));
            }
            var tex = Texture.Create("q_leaf", 16, 16, LeafRgba(), TextureOptions.Pixel);
            var hook = new SurfaceHook("gate_sway") { Uniforms = "uniform float u_sway;", Vertex = "pos.x += pos.y * 0.35 * sin(u_sway + u_model[3].x * 1.7 + u_model[3].z * 0.9);" };
            var leaf = Mat("q_leaf", new Color(80, 160, 70)).WithMaps(tex).WithBlend(BlendMode.Cutout).WithSurfaceHook(hook).TwoSided().Set("u_sway", 0.8f);
            leaf.CastShadows = true;
            var cards = new InstancedMeshComponent(LeafMesh(), leaf, 3000);
            for (int i = 0; i < 3000; i++)
                cards.SetMatrixAt(i, Matrix4x4.CreateRotationY(Rnd(ref seed) * 6.28f) * Matrix4x4.CreateTranslation(-20 + Rnd(ref seed) * 40, 0.5f + Rnd(ref seed) * 2, -20 + Rnd(ref seed) * 40));
            var cn = new SimObject(w.NextId(), "q_cards"); cn.AddComponent(cards);
            if (!args.Contains("--noleaves")) w.Add(cn);
            var (_, skinned) = Column(0.5f, 3f, 6);
            var tm = Mat("q_tube", new Color(176, 96, 144)); MaterialManager.Register(tm);
            for (int k = 0; k < 12; k++)
            {
                var node = new SimObject(w.NextId(), "q_tube" + k);
                node.Transform.Position = new Vector3(-12 + k * 2.2f, 0, 8);
                var j0 = new SimObject(w.NextId(), "j0"); var j1 = new SimObject(w.NextId(), "j1");
                j1.Transform.Position = new Vector3(0, 1.5f, 0);
                node.AddChild(j0); j0.AddChild(j1); w.Add(node);
                node.AddComponent(new SkinnedMeshComponent(skinned, tm.Name, Skin.Bind(node, j0, j1)));
                j1.Transform.Orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.3f + k * 0.07f); j1.Transform.UseOrientation = true;
            }
            if (!args.Contains("--nopoint"))
            {
                Light(w, new Vector3(-4, 1.5f, 18), new Color(255, 170, 90), 8f, 10f);
                Light(w, new Vector3(5, 1.5f, 16), new Color(150, 180, 255), 8f, 10f);
            }
            break;
        }
    }

    void Light(World w2, Vector3 p, Color c, float intensity, float range)
    {
        var h = w2.AddPointLight(p, c, intensity, range, LightFalloff.Physical);
        var lc = h.Object.GetComponent<LightComponent>()!;
        lc.CastShadows = shadows; lc.ShadowNear = 0.15f; lc.SourceRadius = 0.06f;
        lc.ShadowRadius = 0.75f;   // = three's radius 1.5 (three offsets cube taps by radius / mapSize: half a face texel per unit)
        env.Shadows.Point.Resolution = 512;
        if (pcss) env.Shadows.Point.Filter = ShadowFilter.Pcss;
    }
},
update: (w, dt) =>
{
    if (++faceLog == 3) Console.WriteLine($"[gate] pointFaces={ShadowStats.PointFaces} pointLights={ShadowStats.PointFaces / 6}");   // [wyrdmark-bgpu]
    if (sweep > 0)
    {
        // stability probe: turn and slide the camera a little every frame; print where a fixed ground point falls in each
        // cascade's texel grid (a stable fit moves the grid by whole texels: the fraction never changes) and the texel size
        sweepFrame++;
        float yy = sweepFrame * 0.173f * MathF.PI / 180f, sx = sweepFrame * 0.0137f;
        var pos0 = new Vector3(0, 3.2f, 9);
        var fwd = Vector3.Transform(Vector3.Normalize(new Vector3(0, 0.6f, -8) - pos0), Quaternion.CreateFromAxisAngle(Vector3.UnitY, yy));
        var right = Vector3.Normalize(Vector3.Cross(fwd, Vector3.UnitY));
        w.Camera.Position = pos0 + right * sx; w.Camera.LookAt(w.Camera.Position + fwd * 10f);
        if (sweepFrame > 2 && sweepFrame <= sweep + 2)
        {
            var sb = new System.Text.StringBuilder($"sweep frame={sweepFrame}");
            var probe = new Vector3(3, 0, -5);
            for (int c = 0; c < ShadowStats.Cascades; c++)
            {
                var lp = Vector4.Transform(new Vector4(probe, 1), ShadowStats.CascadeViewProj[c]);
                float res = w.Environment.Shadows.Resolution;
                float tx = (lp.X * 0.5f + 0.5f) * res, ty = (lp.Y * 0.5f + 0.5f) * res;
                sb.Append(System.FormattableString.Invariant($" c{c}={tx - MathF.Floor(tx):F4},{ty - MathF.Floor(ty):F4},{ShadowStats.CascadeTexel[c]:F6}"));
            }
            Console.WriteLine(sb.ToString());
        }
        if (sweepFrame == sweep + 3) Environment.Exit(0);
    }
    if (scene == "perf" && Engine.Benchmarking)
    {
        // report the shadow passes' CPU time and the shadow maps' memory with the engine's bench sections
        Engine.BenchSections["shadow.cpu"] = ShadowStats.CpuMs;
        Engine.BenchSections["shadow.gpu"] = ShadowStats.GpuMs;
        Engine.BenchSections["shadow.views"] = ShadowStats.CascadesRendered + ShadowStats.PointFaces;
        Engine.BenchSections["shadow.mb"] = ShadowStats.MapBytes / 1048576.0;
    }
});

string Arg(string name, string def) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : def; }

// deterministic [0, 1) shared with the three.js page (same integer LCG)
static float Rnd(ref uint s) { s = s * 1664525u + 1013904223u; return (s >> 8) / 16777216f; }

// 16x16 leaf: a disk with a ring cut out (symmetric, so texture row order does not matter)
static byte[] LeafRgba()
{
    var px = new byte[16 * 16 * 4];
    for (int y = 0; y < 16; y++)
        for (int x = 0; x < 16; x++)
        {
            float ddx = x - 7.5f, ddy = y - 7.5f, r = MathF.Sqrt(ddx * ddx + ddy * ddy);
            bool on = r < 7.5f && !(r >= 4f && r <= 5.2f);
            int o = (y * 16 + x) * 4;
            px[o] = 255; px[o + 1] = 255; px[o + 2] = 255; px[o + 3] = (byte)(on ? 255 : 0);
        }
    return px;
}

// a 0.6 x 0.6 card in the XY plane from y = 0 to 0.6, 2 x 2 quads (pos, normal, uv)
static Mesh LeafMesh()
{
    var v = new List<float>(); var idx = new List<ushort>();
    for (int j = 0; j <= 2; j++)
        for (int i = 0; i <= 2; i++)
        {
            float u = i / 2f, t = j / 2f;
            v.AddRange(new[] { -0.3f + 0.6f * u, 0.6f * t, 0f, 0f, 0f, 1f, u, 1 - t });
        }
    for (int j = 0; j < 2; j++)
        for (int i = 0; i < 2; i++)
        {
            ushort a = (ushort)(j * 3 + i), b = (ushort)(a + 1), c = (ushort)(a + 3), d = (ushort)(a + 4);
            idx.AddRange(new[] { a, b, d, a, d, c });
        }
    return new Mesh(v.ToArray(), idx.ToArray());
}

// a box column (y 0..h, segs height segments) in the skinned layout: the bottom follows joint 0, the top joint 1
static (Mesh Static, Mesh Skinned) Column(float width, float h, int segs)
{
    var src = Geometry.Box(width, h, width, 1, segs, 1).Translate(0, h / 2, 0).ToMesh();
    var v = src.VertexData;
    int n = src.VertexCount;
    var sv = new float[n * 8];
    var kv = new float[n * Mesh.SkinnedFloatsPerVertex];
    for (int i = 0; i < n; i++)
    {
        for (int k = 0; k < 8; k++) { sv[i * 8 + k] = v[i * src.Stride + k]; kv[i * 16 + k] = v[i * src.Stride + k]; }
        float y = v[i * src.Stride + 1];
        float w1 = Math.Clamp((y - 1f) / 1f, 0f, 1f);
        kv[i * 16 + 8] = 0; kv[i * 16 + 9] = 1;
        kv[i * 16 + 12] = 1 - w1; kv[i * 16 + 13] = w1;
    }
    var idx = src.Indices32.Length > 0 ? src.Indices32.ToArray() : src.Indices16.ToArray().Select(x => (uint)x).ToArray();
    return (new Mesh(sv, idx), new Mesh(kv, idx, skinned: true));
}
