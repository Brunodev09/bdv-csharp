#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
#:project ../tools/SdfModels/SdfModels.csproj
// The SDF sculpting kit on MALLEUS's "Crouching Shadow" (tools/SdfModels/ShadowModel.cs, a port of
// malleus/src/session/shadowmodel.ts). The sculpture is meshed off the main thread (SdfMesher.BuildAsync) while the
// window keeps rendering; the meshes are added when the build finishes.
//
//   dotnet run sketches/sdf_demo.cs -- --shot shots/sdf_demo.png --size 1280x720
//   dotnet run sketches/sdf_demo.cs -- --view head --probe normals --shot /tmp/n.png   # view-space normals
//   dotnet run sketches/sdf_demo.cs -- --probe colors --shot /tmp/c.png                # painted colours × AO
//   dotnet run sketches/sdf_demo.cs -- --ts <prefix> ...       # render TS-built meshes (<prefix>_body.bin, _head.bin, _teeth.bin)
//   --res 0.0095 (body cell size; the head uses 0.4 of it)   --view body|head|side   --nobg
//
// Prints "BUILD body=… head=… ms", "ASYNC frames=N maxframe=… ms" and "COUNTS …" for tools/check_sdf.cs.
using BdvEngine;
using SdfModels;
using System.Diagnostics;
using System.Numerics;

var cli = Environment.GetCommandLineArgs();
string? probe = Arg("--probe"), ts = Arg("--ts");
string view = Arg("--view") ?? "body";
float res = float.TryParse(Arg("--res"), System.Globalization.CultureInfo.InvariantCulture, out var rr) ? rr : 0.0095f;
int captureFrame = int.TryParse(Arg("--frames"), out var cf) ? cf : 30;
Task<(Mesh body, Mesh head, Mesh teeth, string info)>? build = null;
bool added = false;
int framesDuringBuild = 0; double maxFrameMs = 0;
var frameClock = Stopwatch.StartNew();
int frame = 0;

Sketch.Run(
    setup: w =>
    {
        w.Camera.Perspective(fovDegrees: 40, near: 0.02f, far: 50f);
        var (pos, target) = view switch
        {
            "head" => (new Vector3(0.16f, 1.17f, 0.75f), new Vector3(0, 1.1f, 0.33f)),
            "side" => (new Vector3(1.6f, 0.9f, 0.6f), new Vector3(0, 0.55f, 0.3f)),
            _ => (new Vector3(1.0f, 0.95f, 2.5f), new Vector3(0, 0.65f, 0.3f)),
        };
        w.Camera.Position = pos; w.Camera.Target = target;
        if (probe != null)
        {
            w.Environment.Sky = Vector3.Zero; w.Environment.SkyGradient.Enabled = false; w.Environment.Shadows.Enabled = false;
            w.Environment.Fog.Enabled = false; w.Environment.Ambient = Vector3.Zero;
        }
        else
        {
            w.Environment.Sky = new Vector3(0.02f, 0.022f, 0.026f);
            w.Environment.Ambient = new Vector3(0.05f, 0.055f, 0.065f);
            w.Add(new DirectionalLight(new Vector3(-0.45f, -0.8f, -0.55f), new Vector3(0.9f, 0.85f, 0.8f)));
            w.AddPointLight(new Vector3(0.5f, 1.35f, 1.1f), new Color(255, 214, 170), intensity: 1.6f, range: 3f);   // a candle in front of him
            if (!Has("--nobg")) w.Add(Geometry.Ground(6, 6)).Material(Materials.Standard(new Color(40, 38, 36)));
        }
        build = Task.Run(async () =>
        {
            var sw = Stopwatch.StartNew();
            if (ts != null)
                return (LoadTs(ts + "_body.bin"), LoadTs(ts + "_head.bin"), LoadTs(ts + "_teeth.bin"), "ts");
            var parts = await ShadowModel.PartsAsync(res);
            string info = $"BUILD body={parts.Body.Stats.TotalMs:F1} head={parts.Head.Stats.TotalMs:F1} total={sw.Elapsed.TotalMilliseconds:F1} ms\n" +
                          $"COUNTS body {parts.Body.VertexCount} {parts.Body.TriangleCount} head {parts.Head.VertexCount} {parts.Head.TriangleCount} teeth {parts.Teeth.VertexCount} {parts.Teeth.TriangleCount}";
            return (parts.Body.ToMesh(), parts.Head.ToMesh(), parts.Teeth.BuildMesh(), info);
        });
    },
    update: (w, dt) =>
    {
        frame++;
        double ms = frameClock.Elapsed.TotalMilliseconds; frameClock.Restart();
        if (added || build == null) return;
        if (!build.IsCompleted)
        {
            framesDuringBuild++; if (frame > 2) maxFrameMs = Math.Max(maxFrameMs, ms);
            if (frame < captureFrame - 4) return;
            build.Wait();   // a --shot run must show the model: block only right before the captured frame
        }
        var (body, head, teeth, info) = build.Result;
        Console.WriteLine(info);
        Console.WriteLine($"ASYNC frames={framesDuringBuild} maxframe={maxFrameMs:F1} ms");
        string skin = probe != null ? ProbeMat() : RegisterMat("sdf_skin", Materials.Pbr(Color.White, metallic: 0, roughness: 0.66f));
        string teethM = probe != null ? ProbeMat() : RegisterMat("sdf_teeth", Materials.Pbr(Color.White, metallic: 0, roughness: 0.38f));
        string eyeM = probe != null ? ProbeMat() : RegisterMat("sdf_eye", Materials.Pbr(new Color(0x6d, 0x70, 0x67), metallic: 0, roughness: 0.1f));
        w.Add(body).Material(skin);
        var headPos = new Vector3(0, 1.07f, 0.29f);
        w.Add(head).At(headPos).Material(skin);
        w.Add(teeth).At(headPos).Material(teethM);
        foreach (int sx in new[] { -1, 1 })
            w.Add(Geometry.Sphere(0.0078f, 18, 12)).At(headPos + new Vector3(sx * 0.034f, 0.115f, 0.069f)).Material(eyeM);
        added = true;
    },
    title: "SDF sculpt — the Crouching Shadow");

string RegisterMat(string name, string mat) => mat;

Mesh LoadTs(string file)
{
    var bytes = File.ReadAllBytes(file);
    var u = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(bytes);
    int n = (int)u[0], ni = (int)u[1];
    var f = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(bytes.AsSpan(8));
    var v = new float[n * 12];
    for (int i = 0; i < n; i++)
    {
        int o = i * 12;
        v[o] = f[i * 3]; v[o + 1] = f[i * 3 + 1]; v[o + 2] = f[i * 3 + 2];
        v[o + 3] = f[n * 3 + i * 3]; v[o + 4] = f[n * 3 + i * 3 + 1]; v[o + 5] = f[n * 3 + i * 3 + 2];
        v[o + 6] = f[n * 9 + i * 2]; v[o + 7] = 1 - f[n * 9 + i * 2 + 1];
        v[o + 8] = f[n * 6 + i * 3]; v[o + 9] = f[n * 6 + i * 3 + 1]; v[o + 10] = f[n * 6 + i * 3 + 2]; v[o + 11] = 1;
    }
    var idx = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(bytes.AsSpan(8 + n * 11 * 4)).ToArray();
    if (ni == 0) { idx = new uint[n]; for (int i = 0; i < n; i++) idx[i] = (uint)i; }
    return new Mesh(v, idx, skinned: false, colors: true);
}

string ProbeMat()
{
    string n = "__sdf_probe_" + probe;
    if (!MaterialManager.TryPeek(n, out _))
    {
        Materials3D.EnsureWhiteTexture();
        MaterialManager.Register(new Material(n, Materials3D.WhiteTexture, Color.White, new ProbeShader(probe == "colors")));
    }
    return n;
}

bool Has(string flag) => Array.IndexOf(cli, flag) >= 0;
string? Arg(string flag) { int i = Array.IndexOf(cli, flag); return i >= 0 && i + 1 < cli.Length ? cli[i + 1] : null; }

/// <summary>Debug shader: view-space normal × 0.5 + 0.5 (the three.js MeshNormalMaterial encoding), or the raw vertex
/// colour — no lighting, no tone mapping, so the same geometry gives the same pixels in any renderer.</summary>
sealed class ProbeShader : MeshShader
{
    private readonly bool _colors;
    public ProbeShader(bool colors) : base(colors ? "sdf_probe_colors" : "sdf_probe_normals")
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
