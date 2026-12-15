#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Procedural geometry showcase — every model here is built in code.
//
//   dotnet run sketches/geometry_demo.cs -- --shot shots/geometry_demo.png --size 1600x900
//   dotnet run sketches/geometry_demo.cs -- --shot /tmp/n.png --probe normals   # view-space normals
//   dotnet run sketches/geometry_demo.cs -- --shot /tmp/c.png --probe colors    # baked vertex colours
//   (--noground drops the floor, --empty keeps only the floor — used by tools/check_geometry.cs)
//
// A lathed goblet, an extruded bevelled sword, a three-strand rope (tubes twisted around a
// Catmull-Rom curve), a rounded crate with procedural planks, a noise-displaced rock with baked AO,
// a torus knot and the four polyhedra. Prints "OBJ <name> <u> <v>" (object centres in normalised
// screen coordinates) for tools/check_geometry.cs.
using BdvEngine;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;

var cli = Environment.GetCommandLineArgs();
string? probe = Arg("--probe");
bool noGround = Has("--noground"), empty = Has("--empty");   // gate helpers
var centres = new List<(string Name, Vector3 P)>();
int frame = 0;

Sketch.Run(
    setup: w =>
    {
        w.Camera.Perspective(fovDegrees: 40, near: 0.1f, far: 200f);
        w.Camera.Position = new Vector3(0.4f, 3.4f, 9.2f);
        w.Camera.Target = new Vector3(0.1f, 0.75f, 0f);

        w.Add(new DirectionalLight(new Vector3(0.55f, -0.85f, 0.25f), new Vector3(1.0f, 0.95f, 0.85f)));
        w.Environment.Ambient = new Vector3(0.36f, 0.38f, 0.44f);
        w.Environment.Sky = new Vector3(0.55f, 0.66f, 0.80f);
        var sky = w.Environment.SkyGradient;
        sky.Enabled = probe == null;
        sky.Horizon = new Vector3(0.80f, 0.82f, 0.84f);
        sky.Zenith = new Vector3(0.36f, 0.52f, 0.76f);
        sky.Ground = new Vector3(0.35f, 0.33f, 0.30f);
        w.Environment.Shadows.Distance = 9f;
        var fog = w.Environment.Fog;
        fog.Enabled = probe == null;
        fog.Density = 0.035f;
        fog.UseSkyColor = true;
        w.Environment.Shadows.Strength = 0.6f;
        if (probe != null) { w.Environment.Shadows.Enabled = false; w.Environment.Sky = Vector3.Zero; }
        w.AddPointLight(new Vector3(-2.5f, 2.6f, 2.5f), new Color(255, 225, 180), intensity: 2.2f, range: 9f);

        var sw = Stopwatch.StartNew();
        var noise = new Noise(7);

        // ── ground: procedural flagstones, one 512² tile every 2.5 m ──
        string flags = probe != null ? Probe(w) : Patterns.Tiles(512, count: 3, grout: 0.012f, tile: Rgba.Hex("#c4bcae"),
                                                                 groutColor: Rgba.Hex("#6e675c"), variation: 0.06f, roughness: 0.8f, seed: 3)
                                                       .CreateMaterial("demo_flags", MaterialShading.Lit);
        if (!noGround) w.Add(Geometry.Ground(160, 160).ScaleUV(64, 64)).Material(flags);
        if (empty) return;

        // ── goblet: a lathe of a Path2D profile (bottom → rim → back down inside) ──
        var profile = new Path2D();
        profile.MoveTo(0, 0);
        profile.LineTo(0.30f, 0);
        profile.QuadraticCurveTo(0.33f, 0.02f, 0.27f, 0.05f);
        profile.SplineThru(new Vector2[] { new(0.12f, 0.08f), new(0.06f, 0.14f), new(0.05f, 0.27f), new(0.095f, 0.33f),
                                           new(0.05f, 0.39f), new(0.06f, 0.46f), new(0.17f, 0.53f), new(0.28f, 0.63f),
                                           new(0.33f, 0.79f), new(0.345f, 0.96f) });
        profile.LineTo(0.325f, 0.965f);
        profile.SplineThru(new Vector2[] { new(0.315f, 0.80f), new(0.26f, 0.67f), new(0.15f, 0.59f), new(0f, 0.565f) });
        var goblet = Geometry.Lathe(profile.GetPoints(5), 64).ComputeNormals(60).Scale(1.25f).Translate(-3.7f, 0, 0.3f);
        w.Add(goblet).Material(Mat("gold", () => Materials.Pbr(new Color(232, 178, 72), metallic: 1f, roughness: 0.28f)));
        centres.Add(("goblet", new Vector3(-3.7f, 0.85f, 0.3f)));

        // ── sword: extruded bevelled blade + rounded guard + wrapped grip, stuck in the ground ──
        var bladeShape = new Shape()
            .MoveTo(-0.016f, 0).LineTo(0.016f, 0).LineTo(0.013f, 0.86f).LineTo(0f, 0.98f).LineTo(-0.013f, 0.86f).ClosePath();
        var blade = Geometry.Extrude(bladeShape, depth: 0.004f, bevelThickness: 0.011f, bevelSize: 0.03f, bevelSegments: 2, smoothAngle: 25f)
                            .Translate(0, 0.03f, -0.002f);
        var guard = Geometry.RoundedBox(0.36f, 0.05f, 0.075f, 0.022f, 3);
        var grip = Geometry.Cylinder(0.021f, 0.024f, 0.23f, 20).Translate(0, -0.14f, 0);
        var wrap = Geometry.Tube(new FuncCurve3(t => new Vector3(0.024f * MathF.Cos(t * 9 * MathF.Tau), -0.025f - t * 0.23f,
                                                                0.024f * MathF.Sin(t * 9 * MathF.Tau))), 360, 0.0065f, 6);
        var pommel = Geometry.Icosahedron(0.042f, 1).Translate(0, -0.29f, 0);
        var swordXf = Matrix4x4.CreateRotationZ(MathF.PI + 0.16f) * Matrix4x4.CreateRotationY(0.5f) * Matrix4x4.CreateTranslation(-2.05f, 0.93f, -0.2f);
        w.Add(blade.Apply(swordXf)).Material(Mat("steel", () => Materials.Pbr(new Color(196, 204, 214), metallic: 1f, roughness: 0.22f)));
        w.Add(guard.Apply(swordXf)).Material(Mat("brass", () => Materials.Pbr(new Color(190, 140, 60), metallic: 1f, roughness: 0.35f)));
        w.Add(Geometry.Merge(grip, pommel).Apply(swordXf)).Material(Mat("leather", () => Materials.Standard("leather", new Color(70, 42, 28))));
        w.Add(wrap.Apply(swordXf)).Material(Mat("cord", () => Materials.Standard("cord", new Color(120, 82, 50))));
        centres.Add(("sword", Vector3.Transform(new Vector3(0, 0.45f, 0), swordXf)));

        // ── rope: three strands twisted around a Catmull-Rom curve lying on the ground ──
        var path = new CatmullRomCurve3(new[]
        {
            new Vector3(-4.2f, 0.07f, 2.1f), new Vector3(-2.6f, 0.07f, 2.9f), new Vector3(-1.0f, 0.07f, 2.3f),
            new Vector3(0.6f, 0.07f, 2.85f), new Vector3(2.1f, 0.07f, 2.2f), new Vector3(3.3f, 0.07f, 2.6f), new Vector3(4.3f, 0.25f, 1.6f),
        });
        const int ropeSegs = 600;
        var frames = path.ComputeFrenetFrames(ropeSegs);
        float ropeLen = path.GetLength();
        var strands = new List<Geometry>();
        for (int k = 0; k < 3; k++)
        {
            int kk = k;
            var strand = new FuncCurve3(t =>
            {
                int i = Math.Clamp((int)MathF.Round(t * ropeSegs), 0, ropeSegs);
                float a = t * ropeLen * 14f + kk * MathF.Tau / 3f;      // 14 rad/m twist
                return path.GetPointAt(t) + (frames.Normals[i] * MathF.Cos(a) + frames.Binormals[i] * MathF.Sin(a)) * 0.032f;
            });
            strands.Add(Geometry.Tube(strand, ropeSegs, 0.036f, 8, capped: true));
        }
        w.Add(Geometry.Merge(strands.ToArray())).Material(Mat("rope", () => Materials.Standard("rope", new Color(196, 168, 118))));
        centres.Add(("rope", path.GetPointAt(0.42f)));

        // ── crate: rounded box with procedural planks ──
        string planks = probe != null ? Probe(w) : Patterns.Planks(512, planks: 5, maxJoints: 0, seed: 4).CreateMaterial("demo_planks", MaterialShading.Lit);
        w.Add(Geometry.RoundedBox(1.1f, 1.1f, 1.1f, 0.07f, 3).RotateY(0.35f).Translate(0.0f, 0.55f, 0.1f)).Material(planks);
        centres.Add(("crate", new Vector3(0.0f, 0.55f, 0.1f)));

        // ── rock: displaced icosphere, box-projected noise texture, baked AO + cavity in vertex colours ──
        var rock = Geometry.Icosahedron(0.75f, 5)
            .Displace((p, n) => 0.22f * noise.Fbm(p * 1.7f, 5) + 0.12f * (noise.Ridged(p * 0.9f + new Vector3(3, 1, 2), 3) - 0.5f))
            .Scale(1.25f, 0.78f, 1.05f).RotateY(0.6f).PlaceOnGround(-0.08f).Translate(2.05f, 0, -0.1f)
            .BoxUV(0.9f).BakeAO(samples: 32, ground: true).BakeCavity(0.6f);
        string rockMat = probe != null ? Probe(w) : FloatMap.Noise(256, NoiseKind.Fbm, frequency: 6, octaves: 6, gain: 0.55f, seed: 5)
            .Colorize(new Gradient((0f, Rgba.Hex("#6a655e")), (0.5f, Rgba.Hex("#8a8479")), (1f, Rgba.Hex("#a39d92"))))
            .ToTexture("demo_rock").Name;
        if (probe == null) { MaterialManager.Register(new Material("rock", rockMat, Color.White)); rockMat = "rock"; }
        w.Add(rock).Material(rockMat);
        centres.Add(("rock", new Vector3(2.05f, 0.45f, -0.1f)));

        // ── torus knot on a lathed pedestal ──
        var pedestal = Geometry.Lathe(new Vector2[] { new(0, 0), new(0.34f, 0), new(0.34f, 0.06f), new(0.22f, 0.1f), new(0.18f, 0.55f),
                                                      new(0.27f, 0.6f), new(0.27f, 0.66f), new(0, 0.66f) }, 40)
                                 .ComputeNormals(40).Translate(3.75f, 0, 0.35f);
        w.Add(pedestal).Material(Mat("marble", () => Materials.Standard("marble", new Color(222, 218, 210))));
        w.Add(Geometry.TorusKnot(0.3f, 0.095f, 200, 20).RotateY(0.3f).Translate(3.75f, 1.18f, 0.35f))
         .Material(Mat("knot", () => Materials.Pbr(new Color(28, 140, 150), metallic: 0.2f, roughness: 0.35f)));
        centres.Add(("knot", Vector3.Transform(new Vector3(0.45f, 0, 0), Matrix4x4.CreateRotationY(0.3f)) + new Vector3(3.75f, 1.18f, 0.35f)));

        // ── the polyhedra, on short columns at the back ──
        (string Name, Geometry G, Color C)[] solids =
        {
            ("tetra", Geometry.Tetrahedron(0.36f), new Color(220, 80, 70)),
            ("octa", Geometry.Octahedron(0.36f), new Color(240, 170, 60)),
            ("dodeca", Geometry.Dodecahedron(0.36f), new Color(90, 170, 90)),
            ("icosa", Geometry.Icosahedron(0.36f), new Color(80, 130, 220)),
            ("icosphere", Geometry.Icosahedron(0.34f, 3), new Color(170, 110, 210)),
        };
        var column = Geometry.Cylinder(0.16f, 0.2f, 0.55f, 24).Translate(0, 0.275f, 0);
        for (int i = 0; i < solids.Length; i++)
        {
            float x = -3.0f + i * 1.5f, z = -2.6f;
            w.Add(column.Clone().Translate(x, 0, z)).Material(Mat("marble", () => Materials.Standard("marble", new Color(222, 218, 210))));
            var s = solids[i];
            w.Add(s.G.RotateY(0.5f + i).RotateX(0.3f).Translate(x, 0.95f, z)).Material(Mat(s.Name, () => Materials.Standard(s.Name, s.C)));
            centres.Add((s.Name, new Vector3(x, 0.95f, z)));
        }
        Console.WriteLine($"TIME build {sw.Elapsed.TotalMilliseconds:F0} ms");

        if (!Has("--shot")) w.Camera.AddControls(new OrbitControls(new Vector3(0.1f, 0.75f, 0f), distance: 9.7f, yaw: 0.04f, pitch: 0.28f));
    },
    update: (w, dt) =>
    {
        if (++frame != 3) return;
        var (vw, vh) = Size();
        foreach (var (name, p) in centres)
        {
            var s = w.Camera.WorldToScreen(p, vw, vh, out bool front);
            if (front) Console.WriteLine($"OBJ {name} {s.X / vw:F4} {s.Y / vh:F4}");
        }
    },
    title: "geometry demo");

// Every object gets the probe material when probing, else its real one.
string Mat(string name, Func<string> real) => probe != null ? ProbeName() : real();
string Probe(World w) => ProbeName();
string ProbeName()
{
    const string n = "__geom_probe";
    if (!MaterialManager.TryPeek(n, out _))
    {
        Materials3D.EnsureWhiteTexture();
        MaterialManager.Register(new Material(n, Materials3D.WhiteTexture, Color.White, new ProbeShader(probe == "colors")));
    }
    return n;
}

(int, int) Size()
{
    var s = Arg("--size");
    if (s != null) { var p = s.Split('x'); return (int.Parse(p[0]), int.Parse(p[1])); }
    return (1280, 720);
}

bool Has(string flag) => Array.IndexOf(cli, flag) >= 0;
string? Arg(string flag) { int i = Array.IndexOf(cli, flag); return i >= 0 && i + 1 < cli.Length ? cli[i + 1] : null; }

/// <summary>Debug shader: view-space normal as colour (blue = facing the camera), or the mesh's
/// per-vertex colour. Back faces are culled like every opaque material, so an inside-out mesh
/// shows its far wall — whose normal points AWAY (blue &lt; 0.5).</summary>
sealed class ProbeShader : MeshShader
{
    private readonly bool _colors;
    public ProbeShader(bool colors) : base(colors ? "geom_probe_colors" : "geom_probe_normals")
    {
        _colors = colors;
        Load(@"#version 410 core
layout(location = 0) in vec3 a_pos;
layout(location = 1) in vec3 a_normal;
layout(location = 12) in vec4 a_color;
uniform mat4 u_proj, u_view, u_model, u_normalMatrix;
out vec3 v_n; out vec4 v_c;
void main() {
    gl_Position = u_proj * u_view * u_model * vec4(a_pos, 1.0);
    v_n = mat3(u_view) * (u_normalMatrix * vec4(a_normal, 0.0)).xyz;
    v_c = a_color;
}", @"#version 410 core
in vec3 v_n; in vec4 v_c;
uniform int u_mode;
out vec4 fragColor;
void main() { fragColor = u_mode == 1 ? vec4(v_c.rgb, 1.0) : vec4(normalize(v_n) * 0.5 + 0.5, 1.0); }");
    }
    public override void SetFrame(in FrameParams f) { SetUniform("u_proj", f.Proj); SetUniform("u_view", f.View); }
    public override void SetObject(in Matrix4x4 model, in Matrix4x4 normalMatrix, Material material)
    {
        SetUniform("u_model", model);
        SetUniform("u_normalMatrix", normalMatrix);
        SetUniform("u_mode", _colors ? 1 : 0);
    }
}
