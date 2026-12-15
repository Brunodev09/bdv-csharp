#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Render-parity scenes: each mirrors threejs-ref/pages/render_<scene>.js (three.js r186) so the two can be diffed
// pixel for pixel, plus engine-only checks. Driven by tools/check_parity.cs.
//
//   dotnet run sketches/parity_test.cs -- --scene shadow  [--legacy | --noshadow]   --shot out.png
//   dotnet run sketches/parity_test.cs -- --scene side    [--legacy]                --shot out.png
//   dotnet run sketches/parity_test.cs -- --scene receive [--perobject]             --shot out.png
//   dotnet run sketches/parity_test.cs -- --scene float   [--legacy]                --shot out.png
//   dotnet run sketches/parity_test.cs -- --scene range                             --shot out.png
//   dotnet run sketches/parity_test.cs -- --scene texture                           --shot out.png
//   dotnet run sketches/parity_test.cs -- --scene alpha --out panels.png [--legacy] --shot out.png
//   dotnet run sketches/parity_test.cs -- --scene skinsort [--nosort]               --shot out.png
//   dotnet run sketches/parity_test.cs -- --scene texfn                             --shot out.png
//   dotnet run sketches/parity_test.cs -- --scene hidden                            --shot out.png
//
// Shared rig (= pages/render_rig.js): HemisphereLight(0xf2f0ff, 0x8a8070, 1.55) → Ambient/AmbientGround = Lin·I/π,
// DirectionalLight(0xfff2dc, 2.1) from (0.6, 0.9, 0.45), MeshStandardMaterial roughness 1 → WithPbr(0, 1),
// renderer.toneMapping + SRGBColorSpace → PostFx.InShader (three without a composer).
using BdvEngine;
using System;
using System.Diagnostics;
using System.Linq;
using System.Numerics;

var cli = Environment.GetCommandLineArgs();
string Arg(string name, string def) { int i = Array.IndexOf(cli, name); return i >= 0 && i + 1 < cli.Length ? cli[i + 1] : def; }
bool Has(string n) => Array.IndexOf(cli, n) >= 0;
string sceneName = Arg("--scene", "shadow");
int ids = 1000;

static float S2L(float c) => c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
static Vector3 Lin(uint hex) => new(S2L(((hex >> 16) & 255) / 255f), S2L(((hex >> 8) & 255) / 255f), S2L((hex & 255) / 255f));

Material Std(uint hex) => Materials.New(null, Color.White).WithPbr(0f, 1f).WithColor(Lin(hex));
Material Glass(uint hex, float opacity) { var m = Std(hex).WithColor(Lin(hex), opacity).WithBlend(BlendMode.Alpha); m.DepthWrite = true; return m; }

void Rig(WorldEnvironment env, TonemapMode tm = TonemapMode.Neutral, uint bg = 0x202028)
{
    env.Sky = Lin(bg);
    env.Ambient = Lin(0xf2f0ff) * (1.55f / MathF.PI);
    env.AmbientGround = Lin(0x8a8070) * (1.55f / MathF.PI);
    env.Sun = new DirectionalLight(-Vector3.Normalize(new Vector3(0.6f, 0.9f, 0.45f)), Lin(0xfff2dc) * 2.1f);
    env.Reflections.Intensity = 0f;
    env.Fog.Enabled = false;
    env.Shadows.Enabled = false;
    var fx = env.PostFx;
    fx.Enabled = true; fx.InShader = true; fx.Tonemap = tm; fx.SrgbOutput = true; fx.Exposure = 1f;
    fx.Bloom.Enabled = false;
}

void Cam(Camera c, float fov, Vector3 pos, Vector3 target) { c.Perspective(fov, 0.1f, 500f); c.Position = pos; c.Target = target; }

ObjectHandle Put(World w, Geometry g, Material m, float x, float y, float z) => w.Add(g.ToMesh(), m).At(x, y, z);

void ThreeSun(ShadowSettings sh, float radius)
{
    sh.Enabled = true;
    sh.Filter = ShadowFilter.Three; sh.Bias = -0.0006f; sh.NormalBias = 0.02f; sh.SoftnessTexels = radius;
    sh.Resolution = 2048; sh.Distance = 8f; sh.Near = 1f; sh.Far = 140f; sh.LightDistance = 60f; sh.Focus = Vector3.Zero; sh.Strength = 1f;
}

Sketch.Run(setup: w =>
{
    var env = w.Environment;
    switch (sceneName)
    {
        case "shadow":
        {
            Rig(env);
            Cam(w.Camera, 40, new(4.5f, 3.2f, 6f), new(0, 0.8f, 0));
            var sh = env.Shadows;
            if (Has("--legacy"))
            {
                // What the Netherreign port ran: engine defaults (slope-scaled Bias 0.0016 over the default light box,
                // 3×3 nearest PCF), SoftnessTexels 2, Strength 1 — and no normal bias.
                sh.Enabled = true; sh.Resolution = 2048; sh.Distance = 8f; sh.Focus = Vector3.Zero; sh.Strength = 1f; sh.SoftnessTexels = 2f;
                sh.NormalBias = float.Parse(Arg("--nb", "0"), System.Globalization.CultureInfo.InvariantCulture);
            }
            else ThreeSun(sh, 3f);
            if (Has("--noshadow")) sh.Enabled = false;
            Put(w, Geometry.Ground(20, 20), Std(0x9a8f78), 0, 0, 0);
            Put(w, Geometry.Cylinder(0.42f, 0.5f, 1.0f, 48), Std(0x6a7fa0), 0, 0.5f, 0);
            Put(w, Geometry.Sphere(0.32f, 64, 48), Std(0xd9b48f), 0, 1.3f, 0);
            Put(w, Geometry.Cylinder(0.36f, 0.85f, 0.1f, 64), Std(0x8a5a3a), 0, 1.52f, 0);
            Put(w, Geometry.Cone(0.4f, 0.75f, 64), Std(0x8a5a3a), 0, 1.94f, 0);
            Put(w, Geometry.Sphere(0.55f, 64, 48), Std(0xc0c4c8), 2.0f, 0.55f, 0.8f);
            Put(w, Geometry.Box(2.2f, 0.08f, 1.4f), Std(0xa04a3a), -2.2f, 1.0f, 0.6f).RotateEuler(0, 0, 0.55f);
            Put(w, Geometry.Sphere(0.6f, 64, 32, 0, MathF.Tau, 0, MathF.PI / 2), Std(0x5f8a5a), 0.6f, 0, -2.2f);
            // The villager-style thin brim: a closed lathe profile wound clockwise (th 0.025) on a post.
            var prof = new[] { new Vector2(0.225f, 0.025f), new Vector2(0.525f, 0.001f), new Vector2(0.75f, -0.06f),
                               new Vector2(0.7425f, -0.085f), new Vector2(0.525f, -0.024f), new Vector2(0.225f, 0f) };
            Put(w, Geometry.Cylinder(0.06f, 0.06f, 1.2f, 16), Std(0x6a6a60), -0.6f, 0.6f, 2.4f);
            Put(w, Geometry.Lathe(prof, 48), Std(0x8a5a3a), -0.6f, 1.2f, 2.4f);
            Console.WriteLine($"PARITY shadow filter={sh.Filter} enabled={sh.Enabled}");
            break;
        }
        case "side":
        {
            Rig(env);
            Cam(w.Camera, 40, new(0, 1.6f, 7.5f), new(0, 1.0f, 0));
            Put(w, Geometry.Box(2.4f, 2.6f, 0.2f), Std(0xc85a3a), -2.6f, 1.3f, -2);
            Put(w, Geometry.Box(2.4f, 2.6f, 0.2f), Std(0xe8d8a0), 0, 1.3f, -2);
            Put(w, Geometry.Box(2.4f, 2.6f, 0.2f), Std(0x3a6ac8), 2.6f, 1.3f, -2);
            Put(w, Geometry.Ground(20, 20), Std(0x6a6a60), 0, 0, 0);
            var knot = Geometry.TorusKnot(0.5f, 0.18f, 128, 24);
            Put(w, knot, Glass(0x40c0a0, 0.5f), -2.4f, 1.2f, 0);
            var dbl = Glass(0x40c0a0, 0.5f);
            if (Has("--legacy")) dbl.DoubleSided = true;           // the original single pass
            else dbl.Side = MaterialSide.Double;                    // three: back faces, then front faces
            Put(w, knot, dbl, 0, 1.2f, 0);
            Put(w, knot, Glass(0x40c0a0, 0.5f).WithSide(MaterialSide.Back), 2.4f, 1.2f, 0);
            Put(w, Geometry.Sphere(0.5f, 64, 48), Std(0xd0a040).WithSide(MaterialSide.Back), 0, 0.5f, 1.6f);
            Console.WriteLine($"PARITY side legacy={Has("--legacy")} twopass={dbl.Side == MaterialSide.Double && !dbl.ForceSinglePass}");
            break;
        }
        case "receive":
        {
            Rig(env);
            ThreeSun(env.Shadows, 2f);
            Cam(w.Camera, 40, new(0, 6f, 8f), new(0, 0.5f, 0));
            var left = Std(0x9a8f78); left.CastShadows = false;
            Put(w, Geometry.Ground(5, 8), left, -2.5f, 0, 0);
            var rightMat = Std(0x9a8f78); rightMat.CastShadows = false;
            var right = Put(w, Geometry.Ground(5, 8), rightMat, 2.5f, 0, 0);
            if (Has("--perobject")) right.Object.GetComponent<MeshComponent>()!.ReceiveShadows = false;   // three mesh.receiveShadow
            else rightMat.ReceiveShadows = false;                                                          // per material
            Put(w, Geometry.Box(1.2f, 2.4f, 1.2f), Std(0x6a7fa0), 1.2f, 1.2f, -0.6f);
            var ball = Put(w, Geometry.Sphere(0.6f, 64, 48), Std(0xc85a3a), -1.6f, 0.9f, 1.2f);
            ball.Object.GetComponent<MeshComponent>()!.CastShadows = false;                                 // three mesh.castShadow = false
            Console.WriteLine($"PARITY receive perobject={Has("--perobject")}");
            break;
        }
        case "float":
        {
            Rig(env, TonemapMode.AcesFilmic);
            Cam(w.Camera, 40, new(0, 3f, 6f), new(0, 0.6f, 0));
            Put(w, Geometry.Ground(10, 10), Std(0x707070), 0, 0, 0);
            var glow = Materials.New(null, Color.White).AsUnlit();
            if (Has("--legacy")) glow.Color = Color.FromFloats(2.4f, 1.2f, 0.3f);   // byte colour: clamps at 1
            else glow.ColorLinear = new Vector4(2.4f, 1.2f, 0.3f, 1f);
            Put(w, Geometry.Box(1.2f, 1.2f, 1.2f), glow, -1.5f, 0.6f, 0);
            Put(w, Geometry.Box(1.2f, 1.2f, 1.2f), Materials.New(null, Color.White).AsUnlit().WithColor(new Vector4(1f, 1f, 0.3f, 1f)), 1.5f, 0.6f, 0);
            var decal = Materials.New(null, Color.White).AsUnlit().WithBlend(BlendMode.Additive);
            if (Has("--legacy")) decal.Color = Color.FromFloats(1.8f, 0.9f, 0.3f, 0.6f);
            else decal.ColorLinear = new Vector4(1.8f, 0.9f, 0.3f, 0.6f);
            decal.DepthWrite = false;
            Put(w, Geometry.Ground(2.4f, 2.4f), decal, 0, 0.01f, 1.8f);
            Console.WriteLine($"PARITY float legacy={Has("--legacy")}");
            break;
        }
        case "range":
        {
            Rig(env);
            Cam(w.Camera, 40, new(0, 1.5f, 6f), new(0, 0.8f, 0));
            var knot = Geometry.TorusKnot(0.7f, 0.22f, 128, 16).BuildMesh();
            knot.SetDrawRange(0, knot.IndexCount / 2);
            w.Add(knot, Std(0xc85a3a).WithSide(MaterialSide.Double)).At(-1.4f, 1.0f, 0);
            var sph = Geometry.Sphere(0.8f, 48, 32).BuildMesh();
            sph.SetDrawRange(0, sph.IndexCount / 3 / 3 * 3);
            w.Add(sph, Std(0x3a6ac8).WithSide(MaterialSide.Double)).At(1.4f, 1.0f, 0);
            Console.WriteLine($"PARITY range knot {knot.DrawCount}/{knot.IndexCount} sphere {sph.DrawCount}/{sph.IndexCount}");
            break;
        }
        case "texture":
        {
            Rig(env);
            Cam(w.Camera, 40, new(0, 0, 5f), Vector3.Zero);
            const int N = 64;
            // Engine textures put row 0 at the TOP (v = 0); three's DataTexture row 0 is the bottom: row r here = three row N-1-r.
            var rgba = new float[N * N * 4];
            var red = new float[N * N];
            for (int r = 0; r < N; r++)
                for (int x = 0; x < N; x++)
                {
                    int y = N - 1 - r, i = r * N + x;
                    rgba[i * 4] = x / (float)(N - 1); rgba[i * 4 + 1] = y / (float)(N - 1);
                    rgba[i * 4 + 2] = (((x >> 3) + (y >> 3)) & 1) != 0 ? 0.9f : 0.1f; rgba[i * 4 + 3] = 1f;
                    red[i] = 0.5f + 0.5f * MathF.Sin(x * 0.3f) * MathF.Cos(y * 0.2f);
                }
            var t1 = Texture.CreateData("par_rgba", N, N, rgba, TextureFormat.RGBA);
            uint handle = t1.GlHandle;
            // three rows 8..23 × columns 20..43 → engine region (20, N-24) 24×16, uploaded as a sub-region
            var block = new float[24 * 16 * 4];
            for (int i = 0; i < 24 * 16; i++) { block[i * 4] = 1f; block[i * 4 + 1] = 0f; block[i * 4 + 2] = 1f; block[i * 4 + 3] = 1f; }
            t1.Update(20, N - 24, 24, 16, block);
            var t2 = Texture.CreateData("par_red", N, N, red, TextureFormat.R);
            Put(w, Geometry.Plane(2, 2), Materials.New(null, Color.White).AsUnlit().WithMaps(map: t1), -1.15f, 0, 0);
            Put(w, Geometry.Plane(2, 2), Materials.New(null, Color.White).AsUnlit().WithMaps(map: t2), 1.15f, 0, 0);
            Console.WriteLine($"PARITY texture float={t1.Type} red={t2.Format} handle_same={t1.GlHandle == handle}");
            break;
        }
        case "alpha":
        {
            // A three.js-style portrait render into straight RGBA, shown as panels like pages/render_alpha.js.
            const int N = 256;
            var scene = new Scene();
            var cam = new Camera();
            cam.Perspective(35, 0.1f, 50f); cam.Position = new Vector3(0, 0.3f, 4.8f); cam.Target = new Vector3(0, 0.1f, 0);
            var penv = new WorldEnvironment();
            Rig(penv);
            penv.PostFx.Enabled = false; penv.PostFx.InShader = false;   // the snapshot options decide the output
            penv.Sky = Vector3.Zero;
            void Add(Geometry g, Material m, float x, float y, float z)
            {
                var o = new SimObject(ids++, "p" + ids);
                o.AddComponent(new MeshComponent(g.ToMesh(), m));
                o.Transform.Position = new Vector3(x, y, z);
                scene.AddObject(o);
            }
            Add(Geometry.Sphere(0.6f, 64, 48), Std(0xc85a3a), -0.25f, 0.1f, -0.4f);
            Add(Geometry.Plane(1.4f, 1.0f), Glass(0x3a6ac8, 0.5f).WithSide(MaterialSide.Double), 0.45f, 0.15f, 0.3f);
            var add = Materials.New(null, Color.White).AsUnlit().WithBlend(BlendMode.Additive).WithColor(new Vector4(0.3f, 1.2f, 0.4f, 0.6f));
            add.DepthWrite = false;
            Add(Geometry.Sphere(0.35f, 48, 32), add, -0.75f, -0.55f, 0.5f);
            Add(Geometry.Torus(0.3f, 0.1f, 24, 64), Glass(0xe8d8a0, 0.3f), 0.7f, -0.6f, 0.2f);
            scene.Load();
            var sw = Stopwatch.StartNew();
            if (Has("--postfx")) { penv.PostFx.Tonemap = TonemapMode.Neutral; penv.PostFx.SrgbOutput = true; penv.PostFx.Bloom.Enabled = false; }
            byte[] px = Has("--legacy")
                ? Snapshot.Render(scene, cam, penv, N, N, transparentBackground: true, supersample: 2)
                : Has("--postfx")
                    ? Snapshot.Render(scene, cam, penv, N, N, new SnapshotOptions { Output = SnapshotOutput.PostFx, Supersample = 2 })
                    : Snapshot.Render(scene, cam, penv, N, N, new SnapshotOptions { Tonemap = TonemapMode.Neutral, Supersample = 2 });
            double ms = sw.Elapsed.TotalMilliseconds;
            var panels = new byte[3 * N * N * 4];
            for (int y = 0; y < N; y++)
                for (int x = 0; x < N; x++)
                {
                    int s = (y * N + x) * 4, a = px[s + 3];
                    int o0 = (y * 3 * N + x) * 4, o1 = o0 + N * 4, o2 = o0 + 2 * N * 4;
                    for (int k = 0; k < 3; k++) { panels[o0 + k] = (byte)Math.Round(px[s + k] * a / 255.0); panels[o1 + k] = px[s + k]; panels[o2 + k] = (byte)a; }
                    panels[o0 + 3] = panels[o1 + 3] = panels[o2 + 3] = 255;
                }
            Snapshot.SavePng(Arg("--out", "/tmp/parity_alpha.png"), panels, 3 * N, N);
            // Probe: the pane over empty background (right part of the plane, outside the sphere) and an opaque sphere pixel.
            int Alpha(int x, int y) => px[(y * N + x) * 4 + 3];
            Console.WriteLine($"PARITY alpha pane={Alpha(225, 90)} opaque={Alpha(70, 110)} empty={Alpha(250, 5)} ms={ms:F1}");
            Rig(env);
            break;
        }
        case "skinsort":
        {
            // A translucent skinned "ghost" standing IN FRONT of a translucent water plane: with SortSkinned the ghost
            // (nearer) composites over the water like three.js; without, the water paints over it.
            Rig(env);
            env.PostFx.InShader = false; env.PostFx.Enabled = false;
            env.Transparency.SortSkinned = !Has("--nosort");
            Cam(w.Camera, 40, new(0, 2.2f, 5.5f), new(0, 0.6f, 0));
            Put(w, Geometry.Ground(12, 12), Std(0x404048), 0, -0.6f, 0);
            var water = Materials.New("par_water", Color.White).AsUnlit().WithColor(new Vector4(0.1f, 0.3f, 1f, 0.5f)).WithBlend(BlendMode.Alpha);
            Put(w, Geometry.Ground(12, 12), water, 0, 0.0f, -1.5f);
            var rig = w.Load("sketches/assets/bendy.glb").At(0f, -0.2f, 1.2f).Scale(0.9f);
            var anim = rig.Object.GetComponent<Animator>();
            if (anim != null) { anim.Play("Bend"); anim.Seek(0.3f); anim.Speed = 0f; }
            void Ghost(SimObject o)
            {
                foreach (var c in o.Components)
                    if (c is SkinnedMeshComponent smc)
                    {
                        smc.Material.Shading = MaterialShading.Unlit;
                        smc.Material.ColorLinear = new Vector4(1f, 0.15f, 0.1f, 0.6f);
                        smc.Material.Blend = BlendMode.Alpha;
                        smc.Material.CastShadows = false;
                    }
                foreach (var ch in o.Children) Ghost(ch);
            }
            Ghost(rig.Object);
            Console.WriteLine($"PARITY skinsort sorted={env.Transparency.SortSkinned}");
            break;
        }
        case "texfn":
        {
            // Engine-only texture checks: in-place update keeps the GL texture, a texture array samples by layer,
            // UpdateFrom reads a dirty rectangle out of a CPU image, MaxLevel clamps the mip chain.
            Rig(env);
            env.PostFx.InShader = false; env.PostFx.Enabled = false;
            Cam(w.Camera, 40, new(0, 0, 5f), Vector3.Zero);
            byte[] Solid(int n, byte r, byte g, byte b) { var p = new byte[n * n * 4]; for (int i = 0; i < n * n; i++) { p[i * 4] = r; p[i * 4 + 1] = g; p[i * 4 + 2] = b; p[i * 4 + 3] = 255; } return p; }
            var t = Texture.Create("par_upd", 8, 8, Solid(8, 255, 0, 0), TextureOptions.Pixel);
            uint h0 = t.GlHandle;
            t.Update(Solid(8, 0, 255, 0));                                   // whole texture, in place
            var img = Solid(16, 0, 0, 0);
            for (int y = 2; y < 6; y++) for (int x = 3; x < 7; x++) { int i = (y * 16 + x) * 4; img[i] = 255; img[i + 1] = 255; img[i + 2] = 255; }
            var t2 = Texture.Create("par_dirty", 16, 16, Solid(16, 0, 0, 255), TextureOptions.Pixel);
            t2.UpdateFrom(3, 2, 4, 4, img, 16);                               // white square into a blue texture
            var arr = Texture.CreateArray("par_arr", 4, 4, 3, TextureOptions.Pixel);
            arr.SetLayer(0, Solid(4, 255, 0, 0)); arr.SetLayer(1, Solid(4, 0, 255, 0)); arr.SetLayer(2, Solid(4, 255, 255, 0));
            var layerHook = new SurfaceHook("par_layer") { Uniforms = "uniform sampler2DArray u_layers; uniform float u_layer;",
                                                           Fragment = "albedo = texture(u_layers, vec3(uv, u_layer)).rgb;" };
            var mip = Texture.Create("par_mip", 64, 64, Solid(64, 128, 128, 128), new TextureOptions { MaxLevel = 2 });
            Put(w, Geometry.Plane(1.5f, 1.5f), Materials.New(null, Color.White).AsUnlit().WithMaps(map: t), -2.4f, 0, 0);
            Put(w, Geometry.Plane(1.5f, 1.5f), Materials.New(null, Color.White).AsUnlit().WithMaps(map: t2), -0.8f, 0, 0);
            Put(w, Geometry.Plane(1.5f, 1.5f), Materials.New(null, Color.White).AsUnlit().WithSurfaceHook(layerHook).Set("u_layers", arr).Set("u_layer", 2f), 0.8f, 0, 0);
            Put(w, Geometry.Plane(1.5f, 1.5f), Materials.New(null, Color.White).AsUnlit().WithMaps(map: mip), 2.4f, 0, 0);
            Console.WriteLine($"PARITY texfn handle_same={t.GlHandle == h0} array={arr.IsArray} layers={arr.Layers}");
            break;
        }
        case "hidden":
        {
            // Cost of a hidden subtree: 20 000 nodes under one parent, visible / hidden / hidden + UpdateWhenHidden = false.
            Rig(env);
            env.PostFx.InShader = false; env.PostFx.Enabled = false;
            var scene = new Scene();
            var parent = new SimObject(ids++, "chunk");
            scene.AddObject(parent);
            SimObject? probe = null;
            for (int i = 0; i < 200; i++)
            {
                var g = new SimObject(ids++, "g");
                g.Transform.Position = new Vector3(i, 0, 0);
                parent.AddChild(g);
                for (int k = 0; k < 99; k++)
                {
                    var c = new SimObject(ids++, "c");
                    c.Transform.Position = new Vector3(0, k * 0.1f, 0);
                    c.Transform.Rotation = new Vector3(0, k * 0.01f, 0);
                    g.AddChild(c);
                    probe ??= c;
                }
            }
            double Time(Action a) { for (int i = 0; i < 20; i++) a(); var sw = Stopwatch.StartNew(); for (int i = 0; i < 200; i++) a(); return sw.Elapsed.TotalMilliseconds / 200.0; }
            void Frame() { scene.Update(0.016); scene.RebakeMatrices(); }
            double vis = Time(Frame);
            parent.Visible = false;
            double hid = Time(Frame);
            parent.UpdateWhenHidden = false;
            double paused = Time(Frame);
            // correctness: move the hidden parent; a grandchild's world matrix must follow on read
            parent.Transform.Position = new Vector3(5, 7, 9);
            Frame();
            var expect = probe!.Transform.GetMatrix() * probe.Parent!.Transform.GetMatrix() * parent.Transform.GetMatrix();
            var got = probe.WorldMatrix;
            float err = MathF.Abs(got.M41 - expect.M41) + MathF.Abs(got.M42 - expect.M42) + MathF.Abs(got.M43 - expect.M43);
            parent.Visible = true;
            Frame();
            float err2 = MathF.Abs(probe.WorldMatrix.M42 - expect.M42);
            Console.WriteLine($"PARITY hidden nodes=20201 visible_ms={vis:F3} hidden_ms={hid:F3} paused_ms={paused:F4} lazy_err={err:G3} reshow_err={err2:G3}");
            break;
        }
        default:
            Console.WriteLine($"unknown scene {sceneName}");
            break;
    }
});
