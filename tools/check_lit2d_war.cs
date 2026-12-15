#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
// [rr-war] Lit2D combat particles gate (docs/native/lit2d.md, "Combat particles"): kicked dust (atmos's Puff kind,
// tinted ochre), Particle2DKind.Water droplets and the directional blood spray RYE & RUIN's war module draws with.
//
//   dotnet run -c Release tools/check_lit2d_war.cs        (CPU only, well under a second)
//
// Checks:
//   1. dust: a puff spreads out, stays low on the ground and is gone within its life (~1.3 s)
//   2. water: droplets rise, fall back, land within 1.6 s and leave splash rings where they land
//   3. blood: a spray thrown along +x lands to the right of the wound (mean x moves, y barely), a zero direction
//      throws all round (the mean stays near the wound); every drop has landed by 2 s
//   4. emit: a one-shot Emit from a source spawns exactly the count asked, with the source's kind
//   5. no allocation: 2 000 frames of stepping with puffs, sprays and one-shot emits allocate nothing
using System.Numerics;
using BdvEngine.Lit2D;
using GateKit;

var env = new Lit2DEnv { Wind = 0f };
var frame = new Vector4(-500, -500, 1000, 1000);
const float Dt = 1f / 60f;

// ── 1. dust ───────────────────────────────────────────────────────────────────
var dust = new Particles2D(512);
dust.KickDust(0, 0, 12, 4, 30);
int dustBorn = dust.CountOf(Particle2DKind.Puff);
float spreadStart = Spread(dust, Particle2DKind.Puff);
Steps(dust, 0.3f);
float spreadLater = Spread(dust, Particle2DKind.Puff);
var dustMean = dust.MeanOf(Particle2DKind.Puff);
Gate.Check("dust: a puff spawns", dustBorn == 12, $"{dustBorn} puffs");
Gate.Check("dust: it spreads", spreadLater > spreadStart + 2, $"mean distance {spreadStart:F1} → {spreadLater:F1} px");
Gate.Check("dust: it stays low", dustMean.Z < 8, $"mean height {dustMean.Z:F1} px after 0.3 s");
Steps(dust, 1.1f);
Gate.Check("dust: it settles away", dust.CountOf(Particle2DKind.Puff) == 0,
    $"{dust.CountOf(Particle2DKind.Puff)} left after 1.4 s");

// ── 2. water ──────────────────────────────────────────────────────────────────
var water = new Particles2D(512);
water.Droplets(0, 0, 20, 6, 40);
float startZ = water.MeanOf(Particle2DKind.Water).Z;
Steps(water, 0.12f);
float riseZ = water.MeanOf(Particle2DKind.Water).Z;
int splashes = 0;
for (float t = 0; t < 1.6f; t += Dt)
{
    water.Step(Dt, env, frame);
    splashes = Math.Max(splashes, water.CountOf(Particle2DKind.Splash));
}
Gate.Check("water: droplets rise first", riseZ > startZ, $"mean height {startZ:F1} → {riseZ:F1} px");
Gate.Check("water: every droplet lands", water.CountOf(Particle2DKind.Water) == 0,
    $"{water.CountOf(Particle2DKind.Water)} still flying after 1.7 s");
Gate.Check("water: landing rings", splashes >= 4, $"up to {splashes} splash rings at once");

// ── 3. blood ──────────────────────────────────────────────────────────────────
var blood = new Particles2D(512);
blood.Burst(100, 100, 1, 0, 16);
Steps(blood, 0.25f);
var thrown = blood.MeanOf(Particle2DKind.Blood);
Gate.Check("blood: a directed spray flies along the blow", thrown.X > 110 && MathF.Abs(thrown.Y - 100) < 8,
    $"mean drop at ({thrown.X:F1}, {thrown.Y:F1}) from (100, 100)");
var round = new Particles2D(512);
round.Burst(100, 100, 0, 0, 40);
Steps(round, 0.25f);
var allRound = round.MeanOf(Particle2DKind.Blood);
Gate.Check("blood: no direction sprays all round", Vector2.Distance(new(allRound.X, allRound.Y), new(100, 100)) < 12,
    $"mean drop at ({allRound.X:F1}, {allRound.Y:F1})");
Steps(blood, 1.8f);
Gate.Check("blood: every drop lands", blood.CountOf(Particle2DKind.Blood) == 0,
    $"{blood.CountOf(Particle2DKind.Blood)} still flying after 2 s");

// ── 4. one-shot emit ──────────────────────────────────────────────────────────
var flames = new Particles2D(512);
var source = new Emitter2D { Kind = Particle2DKind.Fire, X = 40, Y = 40, Z = 30, Spread = 20 };
flames.Emit(source, 9);
flames.Emit(source with { Kind = Particle2DKind.Smoke }, 4);
Gate.Check("emit: the count asked", flames.CountOf(Particle2DKind.Fire) == 9
    && flames.CountOf(Particle2DKind.Smoke) == 4 && flames.Emitters.Count == 0,
    $"{flames.CountOf(Particle2DKind.Fire)} fire, {flames.CountOf(Particle2DKind.Smoke)} smoke, shared list untouched");

// ── 5. no allocation ──────────────────────────────────────────────────────────
var pool = new Particles2D(4096);
for (int i = 0; i < 120; i++)
{
    Churn(pool, i);
}
long before = GC.GetAllocatedBytesForCurrentThread();
for (int i = 0; i < 2000; i++)
{
    Churn(pool, i);
}
long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
Gate.Check("no allocation per frame", allocated == 0, $"{allocated} bytes over 2 000 frames ({pool.Count} live)");

return Gate.Report("lit2d war particles OK", "lit2d war particles FAILED");

void Steps(Particles2D particles, float seconds)
{
    for (float t = 0; t < seconds; t += Dt)
    {
        particles.Step(Dt, env, frame);
    }
}

static float Spread(Particles2D particles, Particle2DKind kind) => particles.SpreadOf(kind);

void Churn(Particles2D particles, int i)
{
    if (i % 10 == 0)
    {
        particles.KickDust(i % 50, 0, 6, 4, 30);
        particles.Droplets(0, i % 40, 6, 4, 30);
        particles.Burst(0, 0, 1, 0, 8);
        particles.Emit(new Emitter2D { Kind = Particle2DKind.Ember, X = 5, Y = 5, Z = 20, Spread = 8 }, 3);
    }
    particles.Step(Dt, env, frame);
}
