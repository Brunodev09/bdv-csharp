#:project ../src/BdvEngine/BdvEngine.csproj
#:property AllowUnsafeBlocks=true
// [bounce] The test rooms of bounced light (tools/check_bounce.cs).
//   furnace   a closed room whose walls all glow the same: a grey ball must come out at wall brightness × its grey
//   room      white floor and ceiling, a red and a green wall, sunlight through a gap in the roof
//   leak      the same sunlit room, and a dark one behind its wall
//
//   dotnet run sketches/bounce_test.cs -- --view room [--off]     look at one (arrow keys / mouse to move)
//   dotnet run sketches/bounce_test.cs -- --batch DIR --fixed-dt 0.016667      every step, saved as DIR/<name>.ppm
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
string? view = Arg("--view");
var steps = new List<Step>
{
    new("furnace", "furnace", 200),
    new("furnace.pbr", "furnace", 100) { Physical = true },
    new("room.off", "room", 60) { Bounce = false },
    new("room.on", "room", 200),
    new("room.on2", "room", 1),
    new("room.pbr", "room", 160) { Physical = true },
    new("room.night", "room", 160) { Sun = false },
    new("room.nightoff", "room", 60) { Sun = false, Bounce = false },
    new("leak.off", "leak", 60) { Bounce = false },
    new("leak.on", "leak", 220),
};
var shown = new List<ObjectHandle>();
int index = -1;
int frame = 0;
bool saved = false;
double gpuOn = 0;
double gpuOff = 0;
int framesOn = 0;
int framesOff = 0;

Sketch.Run(setup: world =>
{
    var env = world.Environment;
    env.Pipeline.Enabled = true;
    env.Pipeline.Msaa = 4;
    env.Pipeline.Stats.FrameGpuTiming = true;
    env.Pipeline.Post.Add(new ToneMapEffect { Curve = TonemapMode.None });
    env.Shadows.Enabled = true;
    env.Shadows.Strength = 1f;   // no light left in the shadows as a stand-in for bounces
    env.Shadows.Cascades = 3;
    env.Shadows.Distance = 40f;
    env.Pipeline.BouncedLight.Range = 16f;
    if (batchDir != null)
        return;
    Show(world, new Step("view", view ?? "room", 0) { Bounce = Array.IndexOf(cli, "--off") < 0 });
}, update: (world, _) =>
{
    if (batchDir != null)
        Advance(world);
}, title: "BdvEngine — bounced light", width: 960, height: 600);

void Advance(World world)
{
    if (index < 0 || saved)
    {
        saved = false;
        frame = 0;
        if (++index >= steps.Count)
        {
            double without = gpuOff / Math.Max(framesOff, 1);
            double with = gpuOn / Math.Max(framesOn, 1);
            Console.WriteLine(FormattableString.Invariant($"[gpu] frame ms without {without:F3} with {with:F3}"));
            Console.WriteLine("[batch] done");
            Environment.Exit(0);
        }
        Show(world, steps[index]);
    }
    var step = steps[index];
    Look(world, step, frame);
    if (frame > 40)
    {
        double ms = world.Environment.Pipeline.Stats.FrameGpuMs;
        gpuOn += step.Bounce ? ms : 0;
        gpuOff += step.Bounce ? 0 : ms;
        framesOn += step.Bounce ? 1 : 0;
        framesOff += step.Bounce ? 0 : 1;
    }
    if (frame == step.Frames)
    {
        Screenshot.PendingPath = Path.Combine(batchDir!, step.Name + ".ppm");
        saved = true;
    }
    frame++;
}

// the furnace is looked at all around first (light comes only from what was seen); the others stand still
void Look(World world, Step step, int at)
{
    var eye = step.Room switch
    {
        "furnace" => new Vector3(0f, 1.5f, 1.8f),
        "leak" => new Vector3(1.6f, 1.6f, 2.6f),
        _ => new Vector3(0f, 1.6f, 3.4f),
    };
    var toward = new Vector3(0f, -0.05f, -1f);
    if (step.Room == "furnace" && at < step.Frames - 60)
    {
        float part = at / (float)(step.Frames - 60);
        float angle = part * MathF.Tau * 3f;
        toward = new Vector3(MathF.Sin(angle), (part - 0.5f) * 2.6f, -MathF.Cos(angle));
    }
    if (step.Room == "leak")
    {
        // first the sunlit room, then through the wall into the dark one
        bool lit = at < step.Frames / 2;
        eye = lit ? new Vector3(-1.2f, 1.6f, 2.6f) : new Vector3(4.4f, 1.6f, 2.6f);
        toward = lit ? new Vector3(-0.25f, -0.1f, -1f) : new Vector3(-0.35f, -0.1f, -1f);
    }
    world.Camera.Position = eye;
    world.Camera.Target = eye + toward;
}

void Show(World world, Step step)
{
    foreach (var item in shown)
        item.Object.Parent?.RemoveChild(item.Object);
    shown.Clear();
    var env = world.Environment;
    env.Pipeline.BouncedLight.Enabled = step.Bounce;
    env.Ambient = Vector3.Zero;   // (it would bounce as well)
    env.Sky = step.Room == "furnace" ? Vector3.Zero : new Vector3(0.35f, 0.5f, 0.75f);
    env.Sun.Direction = Vector3.Normalize(new Vector3(0.12f, -1f, -0.3f));
    env.Sun.Color = step.Sun && step.Room != "furnace" ? new Vector3(3f, 2.8f, 2.4f) : Vector3.Zero;
    if (step.Room == "furnace")
        Furnace(world, step);
    else
        Rooms(world, step);
    Look(world, step, 0);
}

Material Paint(Step step, string name, Vector3 color)
{
    var material = Materials.New(name + step.Name).WithColor(color);
    return step.Physical ? material.WithPhysical(0f, 1f) : material;
}

void Box(World world, Material material, Vector3 from, Vector3 to)
{
    var size = to - from;
    var mesh = Geometry.Box(size.X, size.Y, size.Z, 1, 1, 1).ToMesh();
    shown.Add(world.Add(mesh, material).At((from + to) * 0.5f));
}

void Shell(World world, Material material, Vector3 from, Vector3 to, Material? left = null, Material? right = null,
    bool roof = true)
{
    const float Thick = 0.6f;
    var low = from - new Vector3(Thick);
    var high = to + new Vector3(Thick);
    Box(world, material, low, new Vector3(high.X, from.Y, high.Z));
    if (roof)
        Box(world, material, new Vector3(low.X, to.Y, low.Z), high);
    Box(world, left ?? material, low, new Vector3(from.X, high.Y, high.Z));
    Box(world, right ?? material, new Vector3(to.X, low.Y, low.Z), high);
    Box(world, material, low, new Vector3(high.X, high.Y, from.Z));
    Box(world, material, new Vector3(low.X, low.Y, to.Z), high);
}

void Furnace(World world, Step step)
{
    var glow = Materials.New("glow" + step.Name).WithColor(new Vector3(0.6f)).AsUnlit();
    Shell(world, glow, new Vector3(-3f, 0f, -3f), new Vector3(3f, 3f, 3f));
    shown.Add(world.Add(Primitives.Sphere(48, 32).Mesh, Paint(step, "ball", new Vector3(0.5f))).At(0f, 1.4f,
        -1f).Scale(1.4f));
}

void Rooms(World world, Step step)
{
    var white = Paint(step, "white", new Vector3(0.8f));
    var red = Paint(step, "red", new Vector3(0.75f, 0.08f, 0.06f));
    var green = Paint(step, "green", new Vector3(0.08f, 0.55f, 0.1f));
    Shell(world, white, new Vector3(-3f, 0f, -3f), new Vector3(3f, 3f, 4f), red, step.Room == "leak" ? white
        : green, roof: false);
    // a roof with a gap along the left
    Box(world, white, new Vector3(-1.4f, 3f, -3.6f), new Vector3(3.6f, 3.6f, 4.6f));
    Box(world, white, new Vector3(-3.6f, 3f, -3.6f), new Vector3(-2.6f, 3.6f, 4.6f));
    Box(world, white, new Vector3(-3.6f, 3f, 0.5f), new Vector3(0f, 3.6f, 4.6f));
    Box(world, white, new Vector3(-0.2f, 0f, -1.8f), new Vector3(0.8f, 1.9f, -0.8f));
    Box(world, white, new Vector3(1f, 0f, -0.6f), new Vector3(1.9f, 0.9f, 0.3f));
    if (step.Room == "leak")
        Shell(world, white, new Vector3(3.6f, 0f, -3f), new Vector3(7f, 3f, 4f));
}

/// <summary>One picture: which room, for how many frames, and what differs from the usual.</summary>
sealed record Step(string Name, string Room, int Frames)
{
    public bool Bounce { get; init; } = true;
    public bool Sun { get; init; } = true;
    public bool Physical { get; init; }
}
