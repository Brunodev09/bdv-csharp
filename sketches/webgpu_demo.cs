#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Lit, textured, shadow-mapped meshes through every path — the WebGPU backend's picture test.
//   dotnet run sketches/webgpu_demo.cs -- --shot a.png                    engine, OpenGL (the reference: MeshRenderer)
//   dotnet run sketches/webgpu_demo.cs -- --webgpu --shot b.png           engine, WebGPU (RhiSceneRenderer, translated engine shaders)
//   dotnet run sketches/webgpu_demo.cs -- --rhi gl --shot c.png           RHI host, GL backend   (same renderer as b, other backend)
//   dotnet run sketches/webgpu_demo.cs -- --rhi webgpu --shot d.png       RHI host, WebGPU backend
// Add --size WxH (default 1280x720); everything is static so frame N is the same picture on every path.
using System.Numerics;
using BdvEngine;
using BdvEngine.Rhi;

int ai = Array.IndexOf(args, "--rhi");
if (ai >= 0)
{
    var o = RhiHostOptions.FromArgs(args);
    o.Backend = ai + 1 < args.Length && args[ai + 1] == "gl" ? GraphicsBackend.Gl : GraphicsBackend.WebGpu;
    o.Headless = !args.Contains("--window");
    o.GlResourceHost = true;
    if (o.ShotPath != null && !args.Contains("--frames")) o.ShotFrame = 3;
    RhiHost.Run(o, new DemoApp());
    return;
}
Sketch.Run(setup: Demo.Build, title: "webgpu demo");

static class Demo
{
    public static void Build(World w)
    {
        w.Camera.Perspective(fovDegrees: 50);
        w.Camera.Position = new Vector3(5.5f, 4.2f, 7.5f);
        w.Camera.LookAt(new Vector3(0, 0.7f, 0));
        w.Environment.Sky = new Vector3(0.42f, 0.55f, 0.72f);
        w.Environment.Ambient = new Vector3(0.22f, 0.24f, 0.30f);
        w.Environment.Sun.Direction = new Vector3(-0.9f, -1f, -0.45f);
        w.Environment.Shadows.Distance = 9;
        w.Environment.Shadows.Strength = 0.9f;
        w.Environment.Shadows.Focus = new Vector3(0, 0, 0);

        var checker = Checker("demo_checker", 256, 32, new Color(214, 206, 186), new Color(126, 112, 96));
        var bricks = Bricks("demo_bricks", 256);
        var normal = Bumps("demo_bumps", 128);

        w.Add(Primitives.Plane(16)).At(0, 0, 0).Material(Materials.New("demo_ground", Color.White).WithMaps(map: checker).WithPbr(0, 0.9f));
        w.Add(Primitives.Cube()).At(-1.6f, 0.5f, 0.2f).RotateEuler(0, 0.5f, 0)
         .Material(Materials.New("demo_brick", Color.White).WithMaps(map: bricks, normal: normal).WithPbr(0, 0.7f));
        w.Add(Primitives.Sphere(32, 24)).At(0.4f, 0.8f, -0.6f).Scale(1.6f)
         .Material(Materials.New("demo_gold", new Color(230, 190, 90)).WithPbr(1f, 0.3f));
        w.Add(Primitives.Torus()).At(1.9f, 0.5f, 1.2f).RotateEuler(1.2f, 0.3f, 0).Scale(1.4f)
         .Material(Materials.Standard(new Color(70, 140, 220)));
        w.Add(Primitives.Cylinder(0.3f, 0.3f, 1.6f)).At(-0.4f, 0.8f, 1.9f)
         .Material(Materials.New("demo_glow", new Color(60, 60, 60)).WithEmissive(new Vector3(1.0f, 0.45f, 0.15f), 1.5f));
        w.Add(Primitives.Cone(0.45f, 1.1f)).At(2.4f, 0.55f, -1.4f).Material(Materials.Unlit(new Color(240, 90, 120)));
        w.Add(Primitives.Cube()).At(-2.6f, 0.6f, -1.6f).Scale(1.2f)
         .Material(Materials.New("demo_glass", new Color(120, 220, 200, 120)).WithBlend(BlendMode.Alpha));
        // a cutout card: alpha-tested texture, double-sided, casts a holed shadow (the depth pass samples the texture too)
        var fence = Fence("demo_fence", 128);
        var card = Materials.New("demo_fence_mat", Color.White).WithMaps(map: fence).WithBlend(BlendMode.Cutout);
        card.DoubleSided = true;
        w.Add(Primitives.Plane(2.2f)).At(-0.2f, 1.1f, -2.6f).RotateEuler(MathF.PI / 2, 0, 0).Material(card);
        w.AddPointLight(new Vector3(-0.5f, 1.6f, 2.6f), new Color(255, 160, 90), intensity: 4, range: 6);
        w.AddPointLight(new Vector3(2.5f, 2.2f, -2f), new Color(110, 160, 255), intensity: 3, range: 7);
    }

    static Texture Checker(string name, int size, int cell, Color a, Color b)
    {
        var px = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                var c = ((x / cell + y / cell) & 1) == 0 ? a : b;
                int i = (y * size + x) * 4;
                px[i] = c.R; px[i + 1] = c.G; px[i + 2] = c.B; px[i + 3] = 255;
            }
        return Texture.Create(name, size, size, px, new TextureOptions { Srgb = true, Wrap = TextureWrap.Repeat, Mipmaps = true, Anisotropy = 4 });
    }

    static Texture Fence(string name, int size)
    {
        var px = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                bool bar = x % 32 < 6 || y % 32 < 6;
                int i = (y * size + x) * 4;
                px[i] = 120; px[i + 1] = 84; px[i + 2] = 50; px[i + 3] = (byte)(bar ? 255 : 0);
            }
        return Texture.Create(name, size, size, px, new TextureOptions { Srgb = true, Mipmaps = false, Smooth = false });
    }

    static Texture Bricks(string name, int size)
    {
        var px = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                int row = y / 32, xo = (x + (row % 2) * 32) % 64;
                bool mortar = y % 32 < 3 || xo < 3;
                int n = (x * 73 + y * 151) % 23;
                int i = (y * size + x) * 4;
                px[i] = (byte)(mortar ? 200 : 150 + n); px[i + 1] = (byte)(mortar ? 196 : 66 + n / 2); px[i + 2] = (byte)(mortar ? 186 : 48); px[i + 3] = 255;
            }
        return Texture.Create(name, size, size, px, new TextureOptions { Srgb = true, Mipmaps = true });
    }

    static Texture Bumps(string name, int size)
    {
        var px = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float u = x / (float)size * MathF.PI * 8, v = y / (float)size * MathF.PI * 8;
                var n = Vector3.Normalize(new Vector3(MathF.Cos(u) * 0.35f, MathF.Cos(v) * 0.35f, 1));
                int i = (y * size + x) * 4;
                px[i] = (byte)((n.X * 0.5f + 0.5f) * 255); px[i + 1] = (byte)((n.Y * 0.5f + 0.5f) * 255); px[i + 2] = (byte)((n.Z * 0.5f + 0.5f) * 255); px[i + 3] = 255;
            }
        return Texture.Create(name, size, size, px, TextureOptions.Data);
    }
}

/// <summary>The same World rendered by RhiSceneRenderer inside the bare RHI host (no Engine).</summary>
sealed class DemoApp : IRhiApp
{
    World _w = null!;
    RhiSceneRenderer _r = null!;

    public void Init(RhiFrame f)
    {
        AssetManager.Init();
        Registrations.RegisterDefaults();
        _w = new World();
        Demo.Build(_w);
        _w.Scene.Load();
        _r = new RhiSceneRenderer(f.Device);
    }

    public void Frame(RhiFrame f)
    {
        _w.Scene.RebakeMatrices();
        var enc = f.Device.CreateCommandEncoder();
        _r.Render(enc, _w.Scene, _w.Camera, _w.Environment, f.Color, f.Depth, f.Width, f.Height);
        f.Device.Submit(enc.Finish());
        if (f.Index == 0) Console.WriteLine($"[demo] rhi draws={_r.DrawCalls} unsupported={_r.Unsupported} errors={f.Device.ErrorCount} {f.Device.LastError}");
    }

    public void Shutdown() => _r.Dispose();
}
