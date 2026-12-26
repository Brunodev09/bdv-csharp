#:project ../src/BdvEngine/BdvEngine.csproj
#:property AllowUnsafeBlocks=true
// [upscale] The test scene of temporal upscaling (tools/check_upscale.cs): brick and tile textures at grazing angles, a
// wire fence, thin poles, leaf cards and moving balls. Every step draws the same moments at another resolution /
// resolve and saves a picture; the supersampled step is the reference the others are measured against.
//
//   dotnet run sketches/upscale_test.cs -- --view up50          look at one variant (ref native old50 up50 up67 up33)
//   dotnet run sketches/upscale_test.cs -- --batch DIR --fixed-dt 0.016667        every variant, saved as
//   DIR/<name>.ppm
using BdvEngine;
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;

var cli = Environment.GetCommandLineArgs();
string? Arg(string name)
{
    int i = Array.IndexOf(cli, name);
    return i >= 0 && i + 1 < cli.Length ? cli[i + 1] : null;
}

string? batchDir = Arg("--batch");
string view = Arg("--view") ?? "up50";
const float Step = 1f / 60f;
const int Settle = 72;
const int PanFrames = 40;
var taa = new TaaEffect { Enabled = false };
var fxaa = new FxaaEffect { Enabled = false };
var balls = new List<ObjectHandle>();
SimObject? bend = null;
var steps = new List<(string Name, string Variant, bool Pan, int Frames)>();
int stepIndex = -1;
int stepFrame = 0;
bool captured = false;
double gpuSum = 0;
int gpuCount = 0;

foreach (var variant in (Arg("--variants") ?? "ref native old50 up50 up50nomotion up67 up33").Split(' '))
{
    steps.Add((variant + ".still", variant, false, Settle));
    steps.Add((variant + ".still2", variant, false, Settle + 1));
    steps.Add((variant + ".pan", variant, true, Settle + PanFrames));
    steps.Add((variant + ".move", variant, false, Settle + PanFrames));
}

Sketch.Run(setup: w =>
{
    var env = w.Environment;
    env.Pipeline.Enabled = true;
    env.Pipeline.Msaa = 0;
    env.Pipeline.Stats.FrameGpuTiming = true;
    env.Pipeline.Post.Add(taa);
    env.Pipeline.Post.Add(new ToneMapEffect());
    env.Pipeline.Post.Add(fxaa);
    env.Sky = new Vector3(0.45f, 0.62f, 0.85f);
    env.Ambient = new Vector3(0.38f, 0.42f, 0.5f);
    env.Sun.Direction = Vector3.Normalize(new Vector3(-0.5f, -1f, -0.45f));
    env.Sun.Color = new Vector3(1.6f, 1.5f, 1.3f);
    env.Shadows.Enabled = true;
    env.Shadows.Cascades = 3;
    env.Shadows.MaxDistance = 60f;
    env.Shadows.Resolution = 2048;
    w.Camera.Perspective(fovDegrees: 55, near: 0.1f, far: 300f);
    BuildScene(w);
    if (batchDir == null)
        Apply(w, view);
}, update: (w, dt) =>
{
    if (batchDir == null)
    {
        Pose(w, 0.4f * MathF.Sin(stepFrame * Step * 0.5f), stepFrame * Step);
        stepFrame++;
        return;
    }
    Tick(w);
}, title: "Temporal upscaling", width: 1280, height: 720);

void Tick(World w)
{
    if (stepIndex >= steps.Count)
        return;
    if (captured || stepIndex < 0)
    {
        if (stepIndex >= 0 && gpuCount > 0)
            Console.WriteLine($"[step] {steps[stepIndex].Name} gpuMs={gpuSum / gpuCount:F3}");
        captured = false;
        stepIndex++;
        stepFrame = 0;
        gpuSum = 0;
        gpuCount = 0;
        if (stepIndex >= steps.Count)
        {
            Console.WriteLine("[batch] done");
            Environment.ExitCode = 0;
            return;
        }
        Apply(w, steps[stepIndex].Variant);
        taa.Reset();
    }
    var step = steps[stepIndex];
    // a pan turns the camera while the objects move, `move` moves only the objects: the captured moment is the same in
    // every variant
    bool moving = step.Pan || step.Name.EndsWith(".move", StringComparison.Ordinal);
    float clock = (stepFrame - step.Frames) * Step;
    float turn = step.Pan ? 0.35f * MathF.Max(-PanFrames, stepFrame - step.Frames) / PanFrames : 0f;
    Pose(w, turn, 2f + (moving ? clock : 0f));
    if (stepFrame > 20)
    {
        gpuSum += w.Environment.Pipeline.Stats.FrameGpuMs;
        gpuCount++;
    }
    if (stepFrame == step.Frames)
    {
        Screenshot.PendingPath = Path.Combine(batchDir!, step.Name + ".ppm");
        captured = true;
    }
    stepFrame++;
}

void Apply(World w, string variant)
{
    var pipeline = w.Environment.Pipeline;
    taa.Enabled = variant != "ref";
    taa.Upscale = variant.StartsWith("up", StringComparison.Ordinal);
    taa.ObjectMotion = !variant.EndsWith("nomotion", StringComparison.Ordinal);
    pipeline.Msaa = variant == "ref" ? 4 : 0;
    pipeline.RenderScale = variant switch
    {
        "ref" => 2f,
        "native" => 1f,
        "up67" => 0.667f,
        "up33" => 0.3333f,
        _ => 0.5f,
    };
}

void Pose(World w, float turn, float clock)
{
    var eye = new Vector3(0.6f, 1.7f, 7.5f);
    w.Camera.Position = eye;
    w.Camera.Target = eye + new Vector3(MathF.Sin(turn), -0.12f, -MathF.Cos(turn)) * 5f;
    if (bend != null)
        bend.Transform.Rotation = new Vector3(0, 0, 0.6f * MathF.Sin(clock * 5f));
    for (int i = 0; i < balls.Count; i++)
        balls[i].At(-3f + i * 2.2f + MathF.Sin(clock * 2.4f + i) * 1.1f, 0.9f
            + 0.5f * MathF.Abs(MathF.Sin(clock * 3f + i)), 2.2f);
}

void BuildScene(World w)
{
    var brick = Materials.New("brick").WithPbr(0f,
        0.9f).WithMaps(Pattern("up_brick", 512, Brick)).WithUv(new Vector2(4, 2));
    var tile = Materials.New("tile").WithPbr(0f,
        0.7f).WithMaps(Pattern("up_tile", 512, Tile)).WithUv(new Vector2(12, 12));
    var metal = Materials.New("wire").WithColor(new Vector3(0.12f, 0.12f, 0.13f)).WithPbr(0.4f, 0.5f);
    var ball = Materials.New("ball").WithPbr(0f,
        0.6f).WithMaps(Pattern("up_ball", 512, Tile)).WithUv(new Vector2(3, 2));
    var leaf = Materials.New("leaf").WithPbr(0f,
        0.8f).WithMaps(Pattern("up_leaf", 256, Leaf)).WithBlend(BlendMode.Cutout);
    leaf.AlphaCutoff = 0.5f;
    leaf.DoubleSided = true;
    w.Add(Primitives.Plane(40).Mesh, tile);
    w.Add(Geometry.Box(12f, 4f, 0.4f).ToMesh(), brick).At(-3f, 2f, -4f);
    w.Add(Geometry.Box(0.4f, 4f, 9f).ToMesh(), brick).At(5f, 2f, 0f);
    for (int i = 0; i < 26; i++)
        w.Add(Geometry.Cylinder(0.012f, 0.012f, 1.6f, 6).ToMesh(), metal).At(-5.5f + i * 0.28f, 0.8f, -1f);
    for (int i = 0; i < 6; i++)
        w.Add(Geometry.Box(7.2f, 0.014f, 0.014f).ToMesh(), metal).At(-2f, 0.25f + i * 0.26f, -1f);
    for (int i = 0; i < 5; i++)
        w.Add(Geometry.Cylinder(0.03f, 0.03f, 3.6f, 8).ToMesh(), metal).At(3.4f, 1.8f, -3f + i * 1.3f);
    var random = new Random(5);
    var card = Geometry.Plane(0.5f, 0.5f).ToMesh();
    for (int i = 0; i < 160; i++)
    {
        float angle = random.NextSingle() * MathF.Tau;
        float radius = MathF.Sqrt(random.NextSingle()) * 1.1f;
        w.Add(card, leaf)
            .At(-4.6f + MathF.Cos(angle) * radius, 2.2f + (random.NextSingle() - 0.5f) * 1.6f, 0.6f
                + MathF.Sin(angle) * radius)
            .RotateEuler(random.NextSingle() * 3f, random.NextSingle() * 6f, random.NextSingle() * 3f);
    }
    w.Add(Geometry.Cylinder(0.1f, 0.16f, 1.8f, 8).ToMesh(), metal).At(-4.6f, 0.9f, 0.6f);
    for (int i = 0; i < 3; i++)
        balls.Add(w.Add(Geometry.Sphere(0.35f).ToMesh(), ball).RotateEuler(0.4f, 0.8f, 0f));
    bend = AddColumn(w, ball);
    var sign = Materials.New("sign").WithMaps(Pattern("up_sign", 256, Brick)).AsUnlit();
    w.Add(Geometry.Box(1.1f, 0.6f, 0.05f, 1, 1, 1).ToMesh(), sign).At(-3.4f, 3.2f, -0.6f);
}

// a skinned column: its upper half swings on the second joint, which is returned
static SimObject AddColumn(World w, Material material)
{
    const float Height = 1.7f;
    var source = Geometry.Box(0.45f, Height, 0.45f, 1, 14, 1).Translate(0, Height / 2, 0).ToMesh();
    var from = source.VertexData;
    int count = source.VertexCount;
    var skinned = new float[count * Mesh.SkinnedFloatsPerVertex];
    for (int i = 0; i < count; i++)
    {
        for (int k = 0; k < 8; k++)
            skinned[i * 16 + k] = from[i * source.Stride + k];
        float upper = Math.Clamp((from[i * source.Stride + 1] - Height * 0.35f) / (Height * 0.3f), 0f, 1f);
        skinned[i * 16 + 9] = 1;
        skinned[i * 16 + 12] = 1 - upper;
        skinned[i * 16 + 13] = upper;
    }
    var indices = new List<uint>();
    foreach (var index in source.Indices16)
        indices.Add(index);
    var mesh = new Mesh(skinned, indices.ToArray(), skinned: true);
    var node = new SimObject(w.NextId(), "column");
    node.Transform.Position = new Vector3(2.2f, 0f, 1.6f);
    var lower = new SimObject(w.NextId(), "lower");
    var swinging = new SimObject(w.NextId(), "swinging");
    swinging.Transform.Position = new Vector3(0, Height * 0.5f, 0);
    node.AddChild(lower);
    lower.AddChild(swinging);
    w.Add(node);
    MaterialManager.Register(material);
    node.AddComponent(new SkinnedMeshComponent(mesh, material.Name, Skin.Bind(node, lower, swinging)));
    return swinging;
}

static Texture Pattern(string name, int size, Func<float, float, Vector4> paint)
{
    var pixels = new byte[size * size * 4];
    for (int y = 0; y < size; y++)
    {
        for (int x = 0; x < size; x++)
        {
            var c = paint((x + 0.5f) / size, (y + 0.5f) / size);
            int at = (y * size + x) * 4;
            pixels[at] = (byte)(Math.Clamp(c.X, 0, 1) * 255);
            pixels[at + 1] = (byte)(Math.Clamp(c.Y, 0, 1) * 255);
            pixels[at + 2] = (byte)(Math.Clamp(c.Z, 0, 1) * 255);
            pixels[at + 3] = (byte)(Math.Clamp(c.W, 0, 1) * 255);
        }
    }
    return Texture.Create(name, size, size, pixels, TextureOptions.Color);
}

static float Grain(float x, float y)
    => (MathF.Sin(x * 127.1f + y * 311.7f) * 43758.547f) is var v ? v - MathF.Floor(v) : 0f;

static Vector4 Brick(float u, float v)
{
    float row = MathF.Floor(v * 8f);
    float along = u * 4f + (row % 2) * 0.5f;
    float fx = along - MathF.Floor(along);
    float fy = v * 8f - row;
    bool mortar = fx < 0.05f || fy < 0.1f;
    float shade = 0.75f + 0.35f * Grain(MathF.Floor(along) % 4, row);
    float speck = 0.85f + 0.3f * Grain(MathF.Floor(u * 256f), MathF.Floor(v * 256f));
    var c = mortar ? new Vector3(0.72f, 0.7f, 0.66f) : new Vector3(0.62f, 0.27f, 0.2f) * shade;
    return new Vector4(c * speck, 1f);
}

static Vector4 Tile(float u, float v)
{
    float fx = u * 2f - MathF.Floor(u * 2f);
    float fy = v * 2f - MathF.Floor(v * 2f);
    bool line = fx < 0.03f || fy < 0.03f;
    bool dark = ((int)MathF.Floor(u * 2f) + (int)MathF.Floor(v * 2f)) % 2 == 0;
    float speck = 0.85f + 0.3f * Grain(MathF.Floor(u * 200f), MathF.Floor(v * 200f));
    var c = line ? new Vector3(0.2f) : dark ? new Vector3(0.5f, 0.48f, 0.44f) : new Vector3(0.75f, 0.73f, 0.68f);
    return new Vector4(c * speck, 1f);
}

static Vector4 Leaf(float u, float v)
{
    float x = u - 0.5f;
    float width = 0.34f * MathF.Sin(v * MathF.PI);
    float vein = MathF.Abs(x) < 0.015f ? 1.35f : 1f;
    bool notch = MathF.Abs(x) > width * (0.75f + 0.25f * MathF.Sin(v * 60f));
    return new Vector4(new Vector3(0.2f, 0.42f, 0.13f) * vein, notch ? 0f : 1f);
}
