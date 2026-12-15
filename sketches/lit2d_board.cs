#:project ../src/BdvEngine/BdvEngine.csproj
// [rr-lit2d] The Lit2D reference town, native: the same seed, scene, sprites, materials, cases and camera spots as the
// browser reference (rye-and-ruin/ref/lit2d, exported bit-exact to assets/lit2d-ref by its __export()).
//
//   dotnet run sketches/lit2d_board.cs -- --case day [--size 800x450] [--shot out.png --frames 40] [--perf]
//   cases: day dusk night rain rainnight snow close far   (or --hour H --spot S --zoom Z --weather W --t T --freeze)
//   gate switches: --nosun --nolights --nolightshadows --notags; --perf prints medians every 120 frames;
//   --settle-ms M: render allocations are measured once M ms have passed (earlier frames: warm-up, reported apart);
//   the stats and the shot then wait for MeasuredFrames clean frames after the last allocation, over at least 1 s
//   rotation: --fell A (trees near the spot turned ±A rad about their feet) --spin (tumbling barrels in the air)
//   light load: --extralights N (N more lights over the view, night only; the world takes up to Lit2DWorld.MaxLights)
//   spots: plaza hall ford lake far hills town      weather: clear rain snow fog blizzard dust
//
// The camera frames the same world rect as the browser at 1600×900 whatever the framebuffer (retina: --size 800x450
// renders 1600×900 px). BDV_WEBGPU_GPUTIME=1 → GPU ms in the --perf lines; BDV_GPU_PASSES=1 → per-pass GPU ms.
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using BdvEngine;
using BdvEngine.Lit2D;
using StbImageSharp;

var argv = Environment.GetCommandLineArgs();
string? Arg(string flag)
{
    int i = Array.IndexOf(argv, flag);
    return i >= 0 && i + 1 < argv.Length ? argv[i + 1] : null;
}
float Num(string flag, float def) =>
    float.TryParse(Arg(flag), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : def;

// the browser shot cases (ref/lit2d/shoot.mjs invocations)
var cases = new Dictionary<string, (float Hour, string Spot, float Zoom, string Weather)>
{
    ["day"] = (10f, "plaza", 0f, "clear"),
    ["dusk"] = (18.1f, "town", 0f, "clear"),
    ["night"] = (22f, "plaza", 0f, "clear"),
    ["rain"] = (13f, "ford", 0f, "rain"),
    ["rainnight"] = (21.5f, "plaza", 1.3f, "rain"),
    ["snow"] = (11f, "hall", 1.1f, "snow"),
    ["close"] = (16f, "hall", 2.6f, "clear"),
    ["far"] = (9f, "far", 0f, "clear"),
};
var spots = new Dictionary<string, (float X, float Y, float Zoom)>
{
    ["plaza"] = (44.5f, 29f, 1.0f),
    ["hall"] = (33f, 18.5f, 1.8f),
    ["ford"] = (69.5f, 30f, 1.2f),
    ["lake"] = (15f, 46.5f, 1.0f),
    ["far"] = (48f, 32f, 0.55f),
    ["hills"] = (17f, 16f, 0.75f),
    ["town"] = (42f, 28f, 0.6f),
};
var preset = cases.GetValueOrDefault(Arg("--case") ?? "day", cases["day"]);
float hour = Num("--hour", preset.Hour);
string spotName = Arg("--spot") ?? preset.Spot;
var spot = spots.GetValueOrDefault(spotName, spots["plaza"]);
float zoom = Num("--zoom", preset.Zoom > 0f ? preset.Zoom : spot.Zoom);
string weatherKind = Arg("--weather") ?? preset.Weather;
float startT = Num("--t", 20f);
bool freeze = argv.Contains("--freeze");
bool perf = argv.Contains("--perf");
bool tags = !argv.Contains("--notags");
// gate switches: take one effect away to measure what it adds
bool noSun = argv.Contains("--nosun");
bool noLights = argv.Contains("--nolights");
bool noLightShadows = argv.Contains("--nolightshadows");
// rotation check: --fell A turns the trees near the spot by ±A rad about their feet; --spin throws spinning barrels
float fell = Num("--fell", 0f);
// light load: --extralights N adds N small warm lights scattered over the view (seeded), on top of the town's
int extraLights = (int)Num("--extralights", 0f);
bool spin = argv.Contains("--spin");
int statsFrame = (int)Num("--frames", 30f) - 2;
// allocations: frames ≥ 10 after --settle-ms are measured (renderAllocBytes), earlier ones are the warm-up (the WebGPU
// backend allocates ~32 KB once, 0.8-1.8 s after start, whatever the frame number: so the settle is in time). With a
// settle the stats and the shot (Engine.CaptureGate) wait until MeasuredFrames measured frames in a row allocated
// nothing, over at least MinMeasuredMs: a one-off (a late warm-up) then stands alone in allocHits, a per-frame or
// recurring allocation never gets there. The wait is capped in time, not frames: an unpaced window (occluded, or
// --no-vsync) runs 250+ fps, and a frame cap ended such runs with 0-50 measured frames.
long settleMs = (long)Num("--settle-ms", 0f);
const int MeasuredFrames = 60;
const long MinMeasuredMs = 1000;
const long MeasureCapMs = 20000;
bool statsDone = false;
int statsAt = 0;
long allocBytes = 0;
int allocFrames = 0;
int allocHits = 0;
int cleanTail = 0;
long measureFromMs = -1;
long warmAllocBytes = 0;
int warmAllocFrames = 0;
var allocLog = new List<string>(16);
Lit2DWorld.AllocProbe = true;
long startMs = Environment.TickCount64;
string assets = Arg("--assets") ?? Path.Combine(SketchDir(), "..", "assets", "lit2d-ref");

var weather = new Weather2D
{
    Clouds = Num("--clouds", 0.35f),
    Rain = weatherKind == "rain" ? 1f : 0f,
    Snow = weatherKind is "snow" or "blizzard" ? 1f : 0f,
    Blizzard = weatherKind == "blizzard" ? 1f : 0f,
    Dust = weatherKind == "dust" ? 1f : 0f,
    Fog = weatherKind == "fog" ? 0.85f : 0f,
    Wet = weatherKind == "rain" ? 1f : 0f,
    SnowCover = weatherKind == "snow" ? 0.85f : weatherKind == "blizzard" ? 1f : 0f,
};

Lit2DWorld? world = null;
Font? font = null;
Board? board = null;
double time = startT;
int frame = 0;
// the shot two frames after the stats, as the engine's own --frames count did (stats at frames − 2)
Engine.CaptureGate = () => statsDone && frame >= statsAt + 2;
var cpu = new List<double>();
var gpu = new List<double>();
var interval = new List<double>();
long lastTick = Stopwatch.GetTimestamp();

Sketch.Run(
    setup: w =>
    {
        long t0 = Stopwatch.GetTimestamp();
        board = Board.Load(assets);
        world = board.World;
        try
        {
            font = new Font("lit2d.tags", "/System/Library/Fonts/Supplemental/Georgia Bold.ttf", 40);
        }
        catch (Exception)
        {
            font = Font.LoadDefault("lit2d.tags", 40);
        }
        world.Env.DayCycle(hour, weather, (float)time);
        // prewarm particles like the browser (120 steps of 1/30 s over the view's neighbourhood)
        for (int i = 0; i < 120; i++)
        {
            world.Env.DayCycle(hour, weather, (float)time - 4f + i / 30f);
            world.Particles.Step(1f / 30f, world.Env, board.ApproxFrame(spot.X * 32f, spot.Y * 32f, zoom));
        }
        if (fell != 0f)
            board.Fell(fell, spot.X * 32f, spot.Y * 32f, 520f);
        GC.Collect();
        Console.WriteLine($"[lit2d] board ready in {Stopwatch.GetElapsedTime(t0).TotalMilliseconds:F0} ms: "
            + $"{board.StaticCount} statics, {board.People.Count} people, {board.Lights.Count} lights, atlas "
            + $"{world.Atlas.Count} sprites / {world.Atlas.Pages} page(s), backend {(Gfx.IsRhi ? "webgpu" : "gl")}");
    },
    update: (w, dt) =>
    {
        if (!freeze)
            time += dt;
    },
    draw: w =>
    {
        if (world == null || board == null)
            return;
        long now = Stopwatch.GetTimestamp();
        double frameDt = Stopwatch.GetElapsedTime(lastTick, now).TotalMilliseconds;
        lastTick = now;
        float t = (float)time;
        world.Env.DayCycle(hour, weather, t);
        if (noSun)
            world.Env.SunShadow = 0f;
        world.PointLightShadows = !noLightShadows;
        // the browser frames 1600×900 backing px; scale the zoom so any framebuffer shows the same world rect
        float fbScale = Gfx.FramebufferWidth > 0 ? Gfx.FramebufferWidth / 1600f : 1f;
        float fx = spot.X * 32f;
        float fy = spot.Y * 32f;
        world.Camera = new Camera2D(fx, fy - world.Terrain.HeightAt(fx, fy), zoom * fbScale);
        board.Submit(t, freeze ? 0f : 1f / 60f, !noLights);
        if (spin)
            board.Spin(t, fx, fy);
        if (extraLights > 0 && world.Env.Night > 0.001f)
            board.ExtraLights(extraLights, fx, fy, zoom, t);
        long a0 = GC.GetAllocatedBytesForCurrentThread();
        world.Render(freeze ? 0f : (float)Math.Min(0.05, frameDt / 1000.0));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - a0;
        long nowMs = Environment.TickCount64 - startMs;
        bool settled = nowMs >= settleMs;
        if (frame >= 10 && settled)
        {
            measureFromMs = measureFromMs < 0 ? nowMs : measureFromMs;
            allocBytes += allocated;
            allocFrames++;
            allocHits += allocated > 0 ? 1 : 0;
            cleanTail = allocated > 0 ? 0 : cleanTail + 1;
        }
        warmAllocBytes += frame >= 10 && !settled ? allocated : 0;
        warmAllocFrames += frame >= 10 && !settled ? 1 : 0;
        if (frame >= 10 && allocated > 0 && allocLog.Count < 16)
            allocLog.Add($"{allocated} B in frame {frame} ({nowMs} ms):" + StepsThatAllocated(world));
        frame++;
        // (capped in time: a stalled or recurring run still prints and shoots, and the check fails on its short clean
        // tail)
        bool measured = settleMs <= 0 || nowMs >= settleMs + MeasureCapMs
            || (cleanTail >= MeasuredFrames && nowMs - measureFromMs >= MinMeasuredMs);
        if (!statsDone && frame >= statsFrame && measured)
        {
            statsDone = true;
            statsAt = frame;
            var s = world.Stats;
            string cpuMs = s.CpuMs.ToString("F3", CultureInfo.InvariantCulture);
            Console.WriteLine($"[lit2d] stats case {Arg("--case") ?? "day"} sprites {s.Sprites} "
                + $"ground {s.GroundSprites} lights {s.Lights} discs {s.Discs} casters {s.Casters} "
                + $"particles {s.Particles} cpuMs {cpuMs} gpuMB {s.GpuBytes / 1048576} renderAllocBytes "
                + $"{allocBytes} allocFrames {allocFrames} allocHits {allocHits} cleanTail {cleanTail} "
                + $"warmAllocBytes {warmAllocBytes} "
                + $"warmFrames {warmAllocFrames} backend {(Gfx.IsRhi ? "webgpu" : "gl")}");
            foreach (string line in allocLog)
                Console.WriteLine($"[lit2d] render allocated {line}");
        }
        if (frame > 30)
        {
            cpu.Add(world.Stats.CpuMs);
            interval.Add(frameDt);
            if (Gfx.Rhi is { } rhi && rhi.GpuFrameMs > 0)
                gpu.Add(rhi.GpuFrameMs);
        }
        if (perf && frame % 120 == 0 && cpu.Count > 0)
        {
            var s = world.Stats;
            using var proc = Process.GetCurrentProcess();
            Console.WriteLine($"[lit2d] perf cpu {Median(cpu):F2} ms  gpu {Median(gpu):F2} ms  interval "
                + $"{Median(interval):F2} ms  sprites {s.Sprites}  lights {s.Lights}  discs {s.Discs}  casters "
                + $"{s.Casters}  particles {s.Particles}  gpuMem {s.GpuBytes / 1048576.0:F0} MB  rss "
                + $"{proc.WorkingSet64 / 1048576.0:F0} MB  gcHeap {GC.GetTotalMemory(false) / 1048576.0:F1} MB  "
                + $"gc0 {GC.CollectionCount(0)}");
            cpu.Clear();
            gpu.Clear();
            interval.Clear();
        }
    },
    hud: w =>
    {
        if (world == null || board == null || font == null || !tags || zoom < 0.5f)
            return;
        float fbScale = Gfx.FramebufferWidth > 0 ? Gfx.FramebufferWidth / 1600f : 1f;
        float px = 10f * Math.Clamp(zoom, 0.8f, 1.4f) * fbScale;
        float drop = 8f * Math.Max(zoom, 0.6f) * fbScale;
        foreach (var p in board.People)
        {
            if (p.Noble != null)
                Lit2DTags.Draw(world, font, p.Noble, p.X, p.Y, 0f, px, drop);
        }
    },
    title: "Lit2D board — RYE & RUIN reference town",
    width: 800,
    height: 450);

static double Median(List<double> v)
{
    if (v.Count == 0)
        return 0;
    var s = v.ToArray();
    Array.Sort(s);
    return s[s.Length / 2];
}

static string SketchDir([System.Runtime.CompilerServices.CallerFilePath] string path = "") =>
    Path.GetDirectoryName(path) ?? ".";

// the Render steps that allocated in the last frame (Lit2DWorld.AllocProbe), e.g. " scene 21752 B"
static string StepsThatAllocated(Lit2DWorld world) => string.Concat(Enumerable.Range(0, Lit2DWorld.AllocSteps.Length)
    .Where(i => world.AllocByStep[i] > 0).Select(i => $" {Lit2DWorld.AllocSteps[i]} {world.AllocByStep[i]} B"));

/// <summary>A walker of the reference town: ping-pong along its path, two walk frames, fighters flash.</summary>
sealed class Person
{
    public float[] Path = Array.Empty<float>();
    public float[] Seg = Array.Empty<float>();
    public float Len;
    public float Speed;
    public float Phase;
    public int Variant;
    public bool Indoor;
    public bool Lantern;
    public string? Noble;
    public int Fight = -1;
    public float X;
    public float Y;
    public float Z;
    public int[] Frames = new int[3];
}

/// <summary>A light of the reference town (static / window / fire / lantern), flickering like the browser's.</summary>
sealed class TownLight
{
    public float X;
    public float Y;
    public float Z;
    public float Radius;
    public Vector3 Color;
    public float Intensity;
    public float Flicker;
    public float Phase;
    public float Size;
    public Person? Carrier;
}

/// <summary>Loads assets/lit2d-ref into a Lit2DWorld and animates the town exactly like ref/lit2d/main.js.</summary>
sealed class Board
{
    public Lit2DWorld World = null!;
    public readonly List<Person> People = new();
    public readonly List<TownLight> Lights = new();
    public readonly List<Vector2> Fights = new();
    public int StaticCount;
    private float[] _fightCarry = Array.Empty<float>();
    private readonly List<(int Id, Sprite2D Sprite)> _trees = new();
    private int _barrel = -1;

    public static Board Load(string dir)
    {
        var board = new Board();
        var atlas = SpriteAtlas2D.LoadExport(dir);
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(dir, "scene.json")));
        var root = doc.RootElement;
        int tilesW = root.GetProperty("W").GetInt32();
        int tilesH = root.GetProperty("H").GetInt32();
        float tile = root.GetProperty("TILE").GetSingle();
        int wearRes = root.GetProperty("wearRes").GetInt32();
        int occRes = root.GetProperty("occRes").GetInt32();
        var terrain = new Terrain2D(tilesW, tilesH, tile, wearRes)
        {
            WaterLevel = root.GetProperty("waterLevel").GetSingle(),
        };
        var heights = Convert.FromBase64String(root.GetProperty("height").GetString()!);
        Buffer.BlockCopy(heights, 0, terrain.Heights, 0, terrain.Heights.Length * 4);
        Convert.FromBase64String(root.GetProperty("mat").GetString()!).CopyTo(terrain.MaterialIds, 0);
        Convert.FromBase64String(root.GetProperty("wear").GetString()!).CopyTo(terrain.Wear, 0);
        string[] mats = { "grass", "dry", "dirt", "mud", "flagstone", "forest", "riverbed", "rock" };
        var images = new List<byte[]>();
        for (int i = 0; i < mats.Length; i++)
        {
            using var s = File.OpenRead(Path.Combine(dir, $"mat{i}_{mats[i]}.png"));
            images.Add(ImageResult.FromStream(s, ColorComponents.RedGreenBlueAlpha).Data);
        }
        var occluders = new Occluders2D(tilesW, tilesH, tile, occRes);
        occluders.SetRaw(Convert.FromBase64String(root.GetProperty("occ").GetString()!));
        var world = new Lit2DWorld(atlas, terrain, occluders, 24000);
        board.World = world;
        terrain.Upload();
        terrain.SetMaterials(images, 512);
        atlas.Upload(keepCpuPages: false);
        board.AddStatics(root, atlas);
        board.AddPeople(root);
        board.AddLights(root);
        foreach (var e in root.GetProperty("emitters").EnumerateArray())
        {
            string kind = e.GetProperty("kind").GetString()!;
            world.Particles.Emitters.Add(new Emitter2D
            {
                Kind = kind switch
                {
                    "fire" => Particle2DKind.Fire,
                    "flame" => Particle2DKind.Flame,
                    "smoke" => Particle2DKind.Smoke,
                    _ => Particle2DKind.Ember,
                },
                X = e.GetProperty("x").GetSingle(),
                Y = e.GetProperty("y").GetSingle(),
                Z = e.GetProperty("z").GetSingle(),
                Rate = e.GetProperty("rate").GetSingle(),
                Spread = e.GetProperty("spread").GetSingle(),
            });
        }
        foreach (var f in root.GetProperty("fights").EnumerateArray())
            board.Fights.Add(new Vector2(f.GetProperty("x").GetSingle(), f.GetProperty("y").GetSingle()));
        board._fightCarry = new float[board.Fights.Count];
        return board;
    }

    private void AddStatics(JsonElement root, SpriteAtlas2D atlas)
    {
        foreach (var st in root.GetProperty("statics").EnumerateArray())
        {
            string key = st.GetProperty("k").GetString()!;
            int sprite = atlas.IndexOf(key);
            if (sprite < 0)
                throw new InvalidDataException("missing sprite " + key);
            var info = atlas[sprite];
            float x = st.GetProperty("x").GetSingle();
            float y = st.GetProperty("y").GetSingle();
            bool flat = st.GetProperty("layer").GetInt32() <= 1;
            bool volume = st.TryGetProperty("wall", out _) || st.TryGetProperty("roof", out _);
            bool tree = st.TryGetProperty("tree", out _);
            var s = flat ? Sprite2D.Floor(sprite, x, y) : Sprite2D.Standing(sprite, x, y, volume ? 0f : info.Caster);
            s.Z = st.GetProperty("z").GetSingle();
            s.Sway = info.Sway;
            s.SortOffset = st.GetProperty("sortY").GetSingle() - y;
            int id = World.AddStatic(s);
            if (tree)
                _trees.Add((id, s));
            StaticCount++;
            // light sources (braziers, torches, lamps) never shadow their own light
            bool emitter = key is "brazier" or "torchpost" or "lamppost";
            if (info.Occ > 0f && !emitter)
            {
                float h = tree ? 64f : key == "well" ? 30f : info.H * 0.85f;
                World.AddDisc(x, y - info.Occ * 0.4f, info.Occ, h);
            }
        }
        foreach (var d in root.GetProperty("decals").EnumerateArray())
        {
            int sprite = atlas.IndexOf(d.GetProperty("k").GetString()!);
            var s = Sprite2D.Floor(sprite, d.GetProperty("x").GetSingle(), d.GetProperty("y").GetSingle());
            s.Rotation = d.GetProperty("rot").GetSingle();
            s.Scale = d.GetProperty("scale").GetSingle();
            if (d.TryGetProperty("water", out var water) && water.GetInt32() != 0)
                s.Flags |= Sprite2DFlags.Water;
            World.AddStatic(s);
            StaticCount++;
        }
    }

    private void AddPeople(JsonElement root)
    {
        foreach (var p in root.GetProperty("people").EnumerateArray())
        {
            var person = new Person
            {
                Path = p.GetProperty("path").EnumerateArray().Select(v => v.GetSingle()).ToArray(),
                Speed = p.GetProperty("speed").GetSingle(),
                Phase = p.GetProperty("phase").GetSingle(),
                Variant = p.GetProperty("variant").GetInt32(),
                Indoor = p.TryGetProperty("indoor", out _),
                Lantern = p.TryGetProperty("lantern", out _),
                Noble = p.TryGetProperty("noble", out var n) ? n.GetString()!.ToUpperInvariant() : null,
                Fight = p.TryGetProperty("fight", out var f) ? f.GetInt32() : -1,
            };
            var seg = new List<float>();
            float len = 0f;
            for (int i = 0; i + 2 < person.Path.Length; i += 2)
            {
                float l = MathF.Sqrt(MathF.Pow(person.Path[i + 2] - person.Path[i], 2)
                    + MathF.Pow(person.Path[i + 3] - person.Path[i + 1], 2));
                seg.Add(l);
                len += l;
            }
            person.Seg = seg.ToArray();
            person.Len = MathF.Max(len, 1f);
            for (int k = 0; k < 3; k++)
                person.Frames[k] = World.Atlas.IndexOf($"folk{person.Variant}_{k}");
            People.Add(person);
        }
    }

    private void AddLights(JsonElement root)
    {
        foreach (var l in root.GetProperty("lights").EnumerateArray())
        {
            string kind = l.GetProperty("kind").GetString()!;
            float radius = l.GetProperty("radius").GetSingle();
            var c = l.GetProperty("color");
            Lights.Add(new TownLight
            {
                X = l.GetProperty("x").GetSingle(),
                Y = l.GetProperty("y").GetSingle(),
                Z = l.GetProperty("z").GetSingle(),
                Radius = radius,
                Color = new Vector3(c[0].GetSingle(), c[1].GetSingle(), c[2].GetSingle()),
                Intensity = l.GetProperty("intensity").GetSingle(),
                Flicker = l.GetProperty("flicker").GetSingle(),
                Phase = l.GetProperty("phase").GetSingle(),
                Size = kind == "fire" ? 18f : radius > 200f ? 12f : kind == "window" ? 7f : 6f,
            });
        }
        foreach (var p in People)
        {
            if (!p.Lantern)
                continue;
            Lights.Add(new TownLight
            {
                Z = 20f,
                Radius = 120f,
                Color = new Vector3(1f, 0.7f, 0.4f),
                Intensity = 1f,
                Flicker = 0.1f,
                Phase = p.Phase,
                Size = 4f,
                Carrier = p,
            });
        }
    }

    /// <summary>The browser's approxFrame: the view grown by a margin (weather fill before the first frame).</summary>
    public Vector4 ApproxFrame(float x, float y, float zoom)
    {
        float w = 1600f / zoom;
        float h = 900f / zoom;
        return new Vector4(x - w / 2f - 100f, y - h / 2f - 100f, w + 200f, h + 300f);
    }

    /// <summary>Turns the trees within <paramref name="range"/> of (x, y) by ±angle about their feet (felled
    /// trees).</summary>
    public void Fell(float angle, float x, float y, float range)
    {
        int n = 0;
        foreach (var (id, sprite) in _trees)
        {
            if (Vector2.Distance(new Vector2(sprite.X, sprite.Y), new Vector2(x, y)) > range)
                continue;
            var turned = sprite;
            turned.Rotation = (n++ & 1) == 0 ? angle : -angle;
            World.UpdateStatic(id, turned);
        }
        Console.WriteLine($"[lit2d] felled {n} trees by ±{angle:F2} rad");
    }

    /// <summary>n extra lights over the view around (x, y): a fixed hashed layout, gently flickering.</summary>
    public void ExtraLights(int n, float x, float y, float zoom, float time)
    {
        float w = 1600f / zoom;
        float h = 900f / zoom;
        for (int i = 0; i < n; i++)
        {
            float hx = Hash01(i * 2 + 1);
            float hy = Hash01(i * 2 + 2);
            float flicker = 1f + 0.08f * MathF.Sin(time * 7f + i);
            var color = new Vector3(1f, 0.55f + 0.2f * Hash01(i + 7777), 0.22f) * 0.9f * flicker * World.Env.Night;
            float radius = 90f + 60f * Hash01(i + 999);
            World.AddLight(new Light2D(x + (hx - 0.5f) * w, y + (hy - 0.5f) * h, 22f, radius, color));
        }
    }

    private static float Hash01(int i)
    {
        uint v = (uint)i * 2654435761u;
        v ^= v >> 15;
        v *= 2246822519u;
        v ^= v >> 13;
        return (v & 0xFFFFFF) / 16777216f;
    }

    /// <summary>Barrels tumbling through the air around (x, y): standing sprites turning about their middle.</summary>
    public void Spin(float time, float x, float y)
    {
        if (_barrel < 0)
            _barrel = World.Atlas.IndexOf("barrel");
        var info = World.Atlas[_barrel];
        for (int i = 0; i < 4; i++)
        {
            float px = x - 150f + i * 100f;
            float py = y + 40f + (i & 1) * 50f;
            float z = 30f + 22f * i;
            float angle = time * (2f + i) + i;
            World.Draw(Sprite2D.Rotated(_barrel, px, py, z, angle, info.W * 0.5f, info.H * 0.5f));
        }
    }

    /// <summary>This frame's people, discs, lights and blood bursts.</summary>
    public void Submit(float time, float dt, bool lights)
    {
        foreach (var p in People)
            SubmitPerson(p, time);
        float night = World.Env.Night;
        if (lights && night > 0.001f)
        {
            foreach (var l in Lights)
            {
                if (l.Carrier != null)
                {
                    l.X = l.Carrier.X + 6f;
                    l.Y = l.Carrier.Y;
                }
                float f = MathF.Sin(time * 9.1f + l.Phase) * 0.5f + MathF.Sin(time * 23.7f + l.Phase * 1.7f) * 0.3f
                    + MathF.Sin(time * 4.3f + l.Phase * 0.3f) * 0.2f;
                float cur = l.Intensity * (1f + l.Flicker * f);
                World.AddLight(new Light2D(l.X, l.Y, l.Z, l.Radius, l.Color * cur * night, l.Size));
            }
        }
        for (int i = 0; i < Fights.Count; i++)
        {
            _fightCarry[i] += 0.8f * dt;
            if (_fightCarry[i] >= 1f)
            {
                _fightCarry[i] -= 1f;
                World.Particles.Burst(Fights[i].X, Fights[i].Y);
            }
        }
    }

    private void SubmitPerson(Person p, float time)
    {
        float pause = p.Indoor || p.Noble != null ? 0.35f : 0.05f;
        float cycle = p.Len * 2f * (1f + pause);
        float travelled = p.Phase + p.Speed * time;
        float s = travelled % cycle;
        float dir = 1f;
        bool walking = true;
        float half = cycle / 2f;
        if (s > half)
        {
            s = cycle - s;
            dir = -1f;
        }
        float d = s - (half - p.Len) / 2f;
        if (d < 0f || d > p.Len)
            walking = false;
        d = Math.Clamp(d, 0f, p.Len);
        int k = 0;
        while (k < p.Seg.Length - 1 && d > p.Seg[k])
        {
            d -= p.Seg[k];
            k++;
        }
        float t = p.Seg.Length > 0 && p.Seg[k] > 0f ? MathF.Min(d / p.Seg[k], 1f) : 0f;
        float ax = p.Path[k * 2];
        float ay = p.Path[k * 2 + 1];
        float bx = k * 2 + 2 < p.Path.Length ? p.Path[k * 2 + 2] : ax;
        float by = k * 2 + 3 < p.Path.Length ? p.Path[k * 2 + 3] : ay;
        p.X = ax + (bx - ax) * t;
        p.Y = ay + (by - ay) * t;
        p.Z = walking ? MathF.Abs(MathF.Sin(travelled * 0.45f)) * 1.1f : 0f;
        int step = walking ? (int)MathF.Floor(travelled / 7f) % 2 : -1;
        var sprite = Sprite2D.Standing(p.Frames[step < 0 ? 0 : 1 + step], p.X, p.Y);
        sprite.Z = p.Z;
        sprite.FlipX = (bx - ax) * dir < -0.01f;
        if (p.Fight >= 0)
        {
            float ph = (time * 1.1f + p.Fight * 0.37f) % 1f;
            sprite.Flash = ph < 0.1f ? 0.85f * (1f - ph / 0.1f) : 0f;
            sprite.FlashWhite = (int)MathF.Floor(time * 1.1f + p.Fight * 0.37f) % 2;
        }
        World.Draw(sprite);
        World.DrawDisc(p.X, p.Y - 1f, 5.8f, 36f);
    }
}
