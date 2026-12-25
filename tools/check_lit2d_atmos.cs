#:project ../src/BdvEngine/BdvEngine.csproj
// [rr-atmos] Lit2D atmosphere gate (CPU, no window): the look presets (EnvLook2D on Lit2DEnv.DayCycle) and the
// ambient particles (Particles2D.Ambient.cs: blowing dust, falling leaves, puffs, glowing motes).
//
//   dotnet run -c Release tools/check_lit2d_atmos.cs
//
//   1. Look: neutral changes nothing; presets move the env the way they say (winter: colder sun, less saturation,
//      longer shadows; dust: more and ochre fog); Add sums offsets and blends haze colours by weight; the weather
//      veils' strength and edge shape (VeilScale / VeilEdge), the moon and lamp tints (MoonTint / LampTint) follow
//      the look and reset every day-cycle call.
//   2. Dust: Weather2D.Dust keeps the view filled at its density like rain (±15 %), and empties when it stops.
//   3. Leaves fall, land and lie, then fade; puffs and motes live their life and go; FadeOutKind ends a kind
//      within its time through the fade.
//   4. Stepping dust, leaves, puffs and motes allocates nothing once warm.
using System.Numerics;
using BdvEngine.Lit2D;

int fails = 0;
void C(bool ok, string what, string detail = "")
{
    Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {what,-62} {detail}");
    if (!ok)
        fails++;
}

// ── 1. look presets ─────────────────────────────────────────────────────────────
Console.WriteLine("1. look presets on the day cycle");
var weather = Weather2D.Clear();
var plain = new Lit2DEnv();
plain.DayCycle(11f, weather, 3f);
var neutral = new Lit2DEnv { Look = EnvLook2D.Neutral };
neutral.DayCycle(11f, weather, 3f);
C(plain.SunColor == neutral.SunColor && plain.Grade == neutral.Grade && plain.Tint == neutral.Tint
    && plain.Fog == neutral.Fog && plain.ShadowLen == neutral.ShadowLen, "neutral look changes nothing");
var winterLook = new EnvLook2D
{
    Sun = new Vector3(-0.08f, -0.02f, 0.08f),
    Saturation = -0.2f,
    ShadowLength = 0.35f,
};
var winter = new Lit2DEnv { Look = winterLook };
winter.DayCycle(11f, weather, 3f);
float plainBlue = plain.SunColor.Z / plain.SunColor.X;
float winterBlue = winter.SunColor.Z / winter.SunColor.X;
C(winterBlue > plainBlue * 1.12f, "winter: the sun is colder", $"blue/red {plainBlue:0.000} → {winterBlue:0.000}");
C(MathF.Abs(winter.Grade.Z - plain.Grade.Z * 0.8f) < 1e-4f, "winter: saturation × 0.8",
    $"{plain.Grade.Z:0.000} → {winter.Grade.Z:0.000}");
C(winter.ShadowLen > plain.ShadowLen * 1.3f, "winter: longer shadows",
    $"{plain.ShadowLen:0.00} → {winter.ShadowLen:0.00}");
var dustLook = new EnvLook2D { Haze = 0.22f, HazeColor = new Vector3(0.72f, 0.5f, 0.3f), HazeMix = 0.85f };
var dust = new Lit2DEnv { Look = dustLook };
dust.DayCycle(11f, weather, 3f);
C(dust.Fog > plain.Fog + 0.2f, "dust: haze adds fog", $"{plain.Fog:0.00} → {dust.Fog:0.00}");
C(dust.FogColor.X > dust.FogColor.Z + 0.25f, "dust: the fog turns ochre", $"fog colour {dust.FogColor}");
var sum = EnvLook2D.Add(winterLook, dustLook, 0.5f);
C(MathF.Abs(sum.Saturation + 0.2f) < 1e-6f && MathF.Abs(sum.Haze - 0.11f) < 1e-6f
    && MathF.Abs(sum.HazeMix - 0.425f) < 1e-6f && Vector3.Distance(sum.HazeColor, dustLook.HazeColor) < 1e-5f,
    "Add sums offsets, weights the haze", $"sat {sum.Saturation:0.00} haze {sum.Haze:0.000} mix {sum.HazeMix:0.000}");
// the weather veils: neutral leaves them as the weather gives; a look thins them and shapes them to the edges; the
// next day-cycle call starts from 1 / 0 again (a look is an input, never accumulated)
C(plain.VeilScale == 1f && plain.VeilEdge == 0f, "veils: as the weather gives them by default",
    $"scale {plain.VeilScale:0.00} edge {plain.VeilEdge:0.00}");
var blizzard = new Weather2D { Blizzard = 1f, Snow = 1f, Clouds = 0.9f };
var whiteout = new Lit2DEnv();
whiteout.DayCycle(13f, blizzard, 3f);
var capLook = new EnvLook2D { Haze = -0.42f, Veil = -0.25f, VeilEdge = 0.5f };
var capped = new Lit2DEnv { Look = capLook };
capped.DayCycle(13f, blizzard, 3f);
C(MathF.Abs(capped.VeilScale - 0.75f) < 1e-5f && MathF.Abs(capped.VeilEdge - 0.5f) < 1e-5f,
    "veils: a look thins them and keeps the middle clearer",
    $"scale {capped.VeilScale:0.00} edge {capped.VeilEdge:0.00}");
C(capped.Fog < whiteout.Fog - 0.4f, "veils: a negative haze thins the blizzard's fog",
    $"fog {whiteout.Fog:0.00} → {capped.Fog:0.00}");
capped.DayCycle(13f, blizzard, 3f);
C(MathF.Abs(capped.VeilScale - 0.75f) < 1e-5f && MathF.Abs(capped.VeilEdge - 0.5f) < 1e-5f,
    "veils: the day cycle starts from neutral each call", $"scale {capped.VeilScale:0.00} edge {capped.VeilEdge:0.00}");
var edgeSum = EnvLook2D.Add(capLook, capLook, 1.5f);
C(!capLook.IsNeutral && MathF.Abs(edgeSum.VeilEdge - 1.25f) < 1e-5f && MathF.Abs(edgeSum.Veil + 0.625f) < 1e-5f,
    "veils: Add sums them (the env clamps the edge to 1)", $"veil {edgeSum.Veil:0.000} edge {edgeSum.VeilEdge:0.00}");
// the moon and lamp tints: neutral by default, a night look warms the lamps and cools the moon less, and the next
// day-cycle call starts from 1 again
C(plain.MoonTint == Vector3.One && plain.LampTint == Vector3.One, "moon and lamps: as given by default");
var nightLook = new EnvLook2D { Moon = new Vector3(0f, 0f, -0.2f), Lamps = new Vector3(0.5f, 0.3f, 0f) };
var night = new Lit2DEnv { Look = nightLook };
night.DayCycle(23f, weather, 3f);
night.DayCycle(23f, weather, 3f);
C(Vector3.Distance(night.MoonTint, new Vector3(1f, 1f, 0.8f)) < 1e-5f
    && Vector3.Distance(night.LampTint, new Vector3(1.5f, 1.3f, 1f)) < 1e-5f,
    "moon and lamps: a look tints them, once per day-cycle call", $"moon {night.MoonTint} lamps {night.LampTint}");
var lampSum = EnvLook2D.Add(nightLook, nightLook, 0.5f);
C(!nightLook.IsNeutral && MathF.Abs(lampSum.Lamps.X - 0.75f) < 1e-5f && MathF.Abs(lampSum.Moon.Z + 0.3f) < 1e-5f,
    "moon and lamps: Add sums them", $"lamps {lampSum.Lamps} moon {lampSum.Moon}");

// ── 2. dust ───────────────────────────────────────────────────────────────────────
Console.WriteLine("2. blowing dust");
var frame = new Vector4(0, 0, 1400, 780);
var particles = new Particles2D(16384);
var env = new Lit2DEnv();
env.DayCycle(13f, new Weather2D { Dust = 1f, Clouds = 0.3f }, 0f);
env.Weather = new Weather2D { Dust = 1f, Clouds = 0.3f };
env.Wind = 1.2f;
for (int i = 0; i < 240; i++)
{
    env.Time += 1 / 60f;
    particles.Step(1 / 60f, env, frame);
}
int expected = (int)(1400 * 780 * 0.00042f);
int dusty = particles.CountOf(Particle2DKind.Dust);
C(MathF.Abs(dusty - expected) <= expected * 0.15f, "full dust fills the view to its density",
    $"{dusty} grains (target {expected})");
env.Weather = new Weather2D { Clouds = 0.3f };
for (int i = 0; i < 300; i++)
    particles.Step(1 / 60f, env, frame);
C(particles.CountOf(Particle2DKind.Dust) == 0, "no dust once it stops",
    $"{particles.CountOf(Particle2DKind.Dust)} left");

// ── 3. leaves, puffs, motes ────────────────────────────────────────────────────────
Console.WriteLine("3. leaves, puffs, motes");
var calm = new Lit2DEnv();
calm.DayCycle(15f, Weather2D.Clear(), 0f);
calm.Weather = Weather2D.Clear();
var pool = new Particles2D(4096);
for (int i = 0; i < 200; i++)
    pool.Leaf(200 + i * 4, 300, 40, 0xae7c36ff, lie: 6f);
int fallSteps = (int)(4f * 60);
for (int i = 0; i < fallSteps; i++)
    pool.Step(1 / 60f, calm, frame);
int leaves = pool.CountOf(Particle2DKind.Leaf);
int landed = pool.GroundedOf(Particle2DKind.Leaf);
C(leaves == 200 && landed == 200, "leaves from 40 px have landed within 4 s and lie",
    $"{landed}/{leaves} on the ground");
for (int i = 0; i < 7 * 60; i++)
    pool.Step(1 / 60f, calm, frame);
C(pool.CountOf(Particle2DKind.Leaf) == 0, "then they fade away", $"{pool.CountOf(Particle2DKind.Leaf)} left");
for (int i = 0; i < 50; i++)
{
    pool.Puff(300, 300, 20, 5, 0, 3, 1.2f);
    pool.Mote(400, 300, 10, 6f);
}
C(pool.CountOf(Particle2DKind.Puff) == 50 && pool.CountOf(Particle2DKind.Mote) == 50, "puffs and motes spawn");
for (int i = 0; i < 90; i++)
    pool.Step(1 / 60f, calm, frame);
C(pool.CountOf(Particle2DKind.Puff) == 0 && pool.CountOf(Particle2DKind.Mote) == 50,
    "puffs gone after 1.5 s, motes not");
for (int i = 0; i < 330; i++)
    pool.Step(1 / 60f, calm, frame);
C(pool.CountOf(Particle2DKind.Mote) == 0, "motes gone after their 6 s");
for (int i = 0; i < 40; i++)
    pool.Mote(400, 300, 10, 30f);
for (int i = 0; i < 60; i++)
    pool.Step(1 / 60f, calm, frame);
pool.FadeOutKind(Particle2DKind.Mote, 0.8f);
for (int i = 0; i < 30; i++)
    pool.Step(1 / 60f, calm, frame);
int fading = pool.CountOf(Particle2DKind.Mote);
for (int i = 0; i < 25; i++)
    pool.Step(1 / 60f, calm, frame);
C(fading == 40 && pool.CountOf(Particle2DKind.Mote) == 0, "FadeOutKind: 30 s motes end within 0.8 s, not at once",
    $"{fading} still fading at 0.5 s");

// ── 4. allocation ─────────────────────────────────────────────────────────────────
Console.WriteLine("4. allocation");
var busy = new Particles2D(16384);
var storm = new Lit2DEnv();
storm.DayCycle(14f, new Weather2D { Dust = 0.8f }, 0f);
storm.Weather = new Weather2D { Dust = 0.8f, Rain = 0.2f };
void Busy(int frames)
{
    for (int i = 0; i < frames; i++)
    {
        storm.Time += 1 / 60f;
        busy.Leaf(100 + i % 900, 400, 50, 0x906028ff);
        busy.Puff(600, 380, 22, 6, 0, 3, 1f);
        if (i % 4 == 0)
            busy.Mote(700, 380, 12, 5f);
        busy.Step(1 / 60f, storm, frame);
    }
}
Busy(120);
long before = GC.GetAllocatedBytesForCurrentThread();
Busy(600);
long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
C(allocated == 0, "600 busy frames allocate nothing", $"{allocated} B, {busy.Count} particles alive");

Console.WriteLine(fails == 0 ? "LIT2D ATMOS PASS — looks, dust, leaves, puffs, motes, no allocation"
    : $"LIT2D ATMOS FAIL — {fails} failed");
return fails == 0 ? 0 : 1;
