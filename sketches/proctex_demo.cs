#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Procedural texture showcase — every texture here is generated in code, tileable, at 512².
//
//   dotnet run sketches/proctex_demo.cs -- --shot shots/proctex_demo.png --size 1600x900
//   dotnet run sketches/proctex_demo.cs -- --shot shots/proctex_demo.png --size 1600x900 --save shots/proctex
//
// Back wall: each map shown 2×2 so any seam would be obvious (top row: colour patterns; middle:
// noise kinds through colour ramps; bottom: derived maps and the canvas painter). Front: the
// patterns as full materials (albedo + normal + ORM) on rounded blocks. Prints "TIME <name> <ms>".
// --save <dir> writes every map as PNG for inspection.
using BdvEngine;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;

var cli = Environment.GetCommandLineArgs();
string? saveDir = Arg("--save");
const int S = 512;

Sketch.Run(
    setup: w =>
    {
        w.Camera.Perspective(fovDegrees: 42, near: 0.1f, far: 200f);
        w.Camera.Position = new Vector3(0, 2.3f, 9.4f);
        w.Camera.Target = new Vector3(0, 1.85f, 0);
        w.Add(new DirectionalLight(new Vector3(0.35f, -0.75f, -0.6f), new Vector3(0.95f, 0.92f, 0.85f)));
        w.Environment.Ambient = new Vector3(0.42f, 0.42f, 0.46f);
        w.Environment.Sky = new Vector3(0.20f, 0.22f, 0.26f);
        w.Environment.Shadows.Distance = 10f;
        w.Environment.Reflections.Intensity = 0.8f;   // gives the metal cube something to reflect
        w.AddPointLight(new Vector3(0, 1.8f, 4.2f), new Color(255, 240, 220), intensity: 1.6f, range: 7f);

        // ── generate (timed) ──
        var maps = new List<(string Name, SurfaceMaps M)>();
        SurfaceMaps Timed(string name, Func<SurfaceMaps> f)
        {
            var sw = Stopwatch.StartNew();
            var m = f();
            Console.WriteLine($"TIME {name} {sw.Elapsed.TotalMilliseconds:F1} ms");
            maps.Add((name, m));
            return m;
        }
        var bricks = Timed("bricks", () => Patterns.Bricks(S, seed: 2));
        var ashlar = Timed("ashlar", () => Patterns.Ashlar(S, seed: 3));
        var planks = Timed("planks", () => Patterns.Planks(S, seed: 4));
        var cobbles = Timed("cobbles", () => Patterns.Cobbles(S, seed: 5));
        var tiles = Timed("tiles", () => Patterns.Tiles(S, seed: 6));
        var ground = Timed("ground", () => Patterns.Ground(S, seed: 7));
        var metal = Timed("metal", () => Patterns.Metal(S, seed: 8));

        FloatMap TimedNoise(string name, Func<FloatMap> f)
        {
            var sw = Stopwatch.StartNew();
            var m = f();
            Console.WriteLine($"TIME {name} {sw.Elapsed.TotalMilliseconds:F1} ms");
            return m;
        }
        var fbm = TimedNoise("noise_fbm", () => FloatMap.Noise(S, NoiseKind.Fbm, frequency: 4, octaves: 6, seed: 1));
        var ridged = TimedNoise("noise_ridged", () => FloatMap.Noise(S, NoiseKind.Ridged, frequency: 3, octaves: 5, seed: 2));
        var turb = TimedNoise("noise_turbulence", () => FloatMap.Noise(S, NoiseKind.Turbulence, frequency: 4, octaves: 5, seed: 3));
        var cellsMap = TimedNoise("noise_voronoi_edge", () => FloatMap.Noise(S, NoiseKind.VoronoiEdge, frequency: 8, seed: 4));
        var cellId = FloatMap.Noise(S, NoiseKind.Cells, frequency: 8, seed: 4);

        var swN = Stopwatch.StartNew();
        var bricksNormal = bricks.NormalMap();
        Console.WriteLine($"TIME normal_map {swN.Elapsed.TotalMilliseconds:F1} ms");
        var swO = Stopwatch.StartNew();
        var bricksOrm = bricks.OrmMap();
        Console.WriteLine($"TIME orm_pack {swO.Elapsed.TotalMilliseconds:F1} ms");

        // Canvas painter: shapes, gradients, blend modes, wrap-around drawing.
        var swP = Stopwatch.StartNew();
        var canvas = new TexturePainter(S).Clear(Rgba.Hex("#22313f"));
        canvas.RadialGradient(Gradient.Of(Rgba.Hex("#f6d27a"), Rgba.Hex("#e0703a"), Rgba.Hex("#22313f")), new Vector2(256, 256), 230, clip: true);
        canvas.Blend = PaintBlend.Normal;
        for (int i = 0; i < 12; i++)
        {
            float a = i * MathF.Tau / 12;
            canvas.Line(256, 256, 256 + MathF.Cos(a) * 300, 256 + MathF.Sin(a) * 300, 6, Rgba.Rgb(1, 1, 1, 0.35f));
        }
        canvas.FillCircle(500, 40, 60, Rgba.Hex("#4fb3bf"));               // crosses the corner → wraps
        canvas.StrokeCircle(256, 256, 120, 10, Rgba.Hex("#fff3d6"));
        canvas.FillRoundRect(60, 380, 150, 90, 24, Rgba.Hex("#7a4fbf"));
        canvas.FillPolygon(Shape.Star(5, 70, 30).GetPoints(1).ConvertAll(p => p + new Vector2(400, 420)), Rgba.Hex("#e8e05a"));
        canvas.Blend = PaintBlend.Multiply;
        canvas.LinearGradient(Gradient.Of(Rgba.Gray(1f), Rgba.Gray(0.55f)), new Vector2(0, 0), new Vector2(0, S));
        canvas.Blend = PaintBlend.Normal;
        Console.WriteLine($"TIME painter {swP.Elapsed.TotalMilliseconds:F1} ms");

        // ── back wall: 5 × 3 panels, each tiled 2×2 ──
        var wall = new List<(string Name, TexturePainter P)>
        {
            ("bricks", bricks.Albedo), ("ashlar", ashlar.Albedo), ("planks", planks.Albedo), ("cobbles", cobbles.Albedo), ("tiles", tiles.Albedo),
            ("fbm", fbm.Colorize(new Gradient((0f, Rgba.Hex("#1d3b5a")), (0.45f, Rgba.Hex("#3f7fb0")), (0.5f, Rgba.Hex("#d8c890")), (0.6f, Rgba.Hex("#4f8a3a")), (1f, Rgba.Hex("#f0f0f0"))))),
            ("ridged", ridged.Colorize(Gradient.Of(Rgba.Hex("#151018"), Rgba.Hex("#5a3d6e"), Rgba.Hex("#f0e6ff")))),
            ("turbulence", turb.Colorize(Gradient.Of(Rgba.Hex("#202830"), Rgba.Hex("#c0ccd8")))),
            ("voronoi", cellId.Colorize(Gradient.Of(Rgba.Hex("#c0392b"), Rgba.Hex("#f1c40f"), Rgba.Hex("#27ae60"), Rgba.Hex("#2980b9"))).Apply((x, y, c) => c * (0.35f + 0.65f * cellsMap[x, y]))),
            ("ground", ground.Albedo),
            ("bricks_normal", bricksNormal), ("bricks_orm", bricksOrm), ("metal", metal.Albedo), ("bricks_height", bricks.Height.ToGrayscale()), ("canvas", canvas),
        };
        const float panel = 1.12f, gapP = 0.1f;
        for (int i = 0; i < wall.Count; i++)
        {
            int col = i % 5, row = i / 5;
            float x = (col - 2) * (panel + gapP), y = 3.5f - row * (panel + gapP);
            var (name, p) = wall[i];
            var tex = p.ToTexture("ptx_" + name, p.IsColor ? TextureOptions.Color : TextureOptions.Data);
            string mat = "ptx_mat_" + name;
            if (!MaterialManager.TryPeek(mat, out _))
                MaterialManager.Register(new Material(mat, tex.Name, Color.White) { Shading = MaterialShading.Unlit });
            w.Add(Geometry.Plane(panel, panel).ScaleUV(2, 2).Translate(x, y, -1.2f)).Material(mat);
            if (saveDir != null) p.SavePng(Path.Combine(saveDir, name + ".png"));
        }

        // ── front: the patterns as lit materials on rounded blocks ──
        var floorMat = tiles.CreateMaterial("ptx_floor", MaterialShading.Lit);
        w.Add(Geometry.Ground(30, 30).ScaleUV(15, 15)).Material(floorMat);
        (string Name, SurfaceMaps M)[] blocks = { ("bricks", bricks), ("ashlar", ashlar), ("planks", planks), ("cobbles", cobbles), ("metal", metal) };
        for (int i = 0; i < blocks.Length; i++)
        {
            float x = (i - 2) * 1.25f;
            string mat = blocks[i].M.CreateMaterial("ptx_block_" + blocks[i].Name, blocks[i].Name == "metal" ? MaterialShading.Pbr : MaterialShading.Lit);
            w.Add(Geometry.RoundedBox(0.8f, 0.8f, 0.8f, 0.05f, 3).RotateY(0.55f).Translate(x, 0.4f, 2.3f)).Material(mat);
        }
        if (saveDir != null) foreach (var (name, m) in maps) m.SavePngs(Path.Combine(saveDir, name));
        if (!Has("--shot")) w.Camera.AddControls(new OrbitControls(new Vector3(0, 1.75f, 0), distance: 8.7f, yaw: 0f, pitch: 0.07f));
    },
    title: "procedural textures");

bool Has(string flag) => Array.IndexOf(cli, flag) >= 0;
string? Arg(string flag) { int i = Array.IndexOf(cli, flag); return i >= 0 && i + 1 < cli.Length ? cli[i + 1] : null; }
