#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine.Core/BdvEngine.Core.csproj
// [wyrdmark-cloth] The engine cloth + wind gate (docs/native/cloth.md).
//
//   dotnet run -c Release tools/check_cloth.cs                    (CPU in-process + the sketch on WebGPU and GL; ~3-6 min)
//   dotnet run -c Release tools/check_cloth.cs -- --cpu-only      (in-process: seconds)
//   ... -- --only stability,cost
//
// In-process (BdvEngine.Core, no GPU — what a server links), on WYRDMARK's EXPORTED cape (sketches/assets/wyrdmark-cloth,
// copied from wyrdmark/port-assets: the cape grid's constraint data + the karve's sail mesh) worn by a synthetic wearer whose
// proxies are WYRDMARK's BODY_CAPSULES (the hero rig + clips run in the sketch section):
//   assets       grid / mesh / exported-list builders: coloured batches never touch a particle twice, tethers ≥ rest paths
//   wind         seeded fronts are reproducible, a front travels down-wind at its speed, shelter zones, 8 threads sample
//                while the field steps (lock-free snapshot), turbulence is coherent (near points agree, far ones don't)
//   stability    30 / 60 / 90 / 144 / 240 Hz × idle / run / sprint / roll / swim × storm wind with fronts: no NaN, no
//                explosion (speed, stretch ≤ 1.2 × rest, nothing beyond the cape's reach), a 10-minute run
//   collision    no free particle inside a body proxy after any frame (≤ 2 mm) through all of the above
//   aero         a flag streams down-wind; Galilean: carried at −v through still air = held in a +v wind (sail pull)
//   determinism  same inputs twice → bit-identical; 12 cloths on the job workers vs serial → identical; Deterministic mode
//                with an irregular frame pacing → identical twice
//   sleep        a banner indoors (zone scale 0) sleeps within 2 s and wakes when its pole moves
//   freeze       a frozen cape is carried rigidly by its anchor (rotation included) and resumes without a jolt
//   teleport     a 200 m anchor jump carries the cape intact
//   cost         10 caped wearers + 2 sails, stepped on the job workers like ClothSystem: main-thread ms (target ≤ 0.3),
//                summed CPU ms, 0 B allocated per frame
// Sketch (sketches/cloth_test.cs, both backends): capes walking into the wind, the run clip, roll, swim, the karve under
// sail on the ocean, banners; penetration from the engine's own measure, GPU batch vs CPU parity (WebGPU).
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;
using BdvEngine;
using GateKit;

var argv = Environment.GetCommandLineArgs().Skip(1).ToArray();
bool cpuOnly = argv.Contains("--cpu-only");
string? onlyArg = argv.SkipWhile(a => a != "--only").Skip(1).FirstOrDefault();
bool Section(string name) => onlyArg == null || onlyArg.Split(',').Contains(name);
string assets = Path.Combine(Gate.Root, "sketches", "assets", "wyrdmark-cloth");
string portAssets = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
    + "/Desktop/Work/bdv-architect/wyrdmark/port-assets";
bool haveExport = File.Exists(Path.Combine(assets, "capes.json"));
Gate.Info(haveExport ? "exported WYRDMARK cape + karve: " + assets : "exported assets missing (" + assets + "): grid capes (capeLayout) instead");
var cape = Wear.LoadCape(assets, haveExport);
Gate.Info(cape.ToString());

// ─────────────────────────────── assets ───────────────────────────────
if (Section("assets"))
{
    bool batchesOk = true; string bad = "";
    foreach (var a in new[] { cape, ClothAsset.Grid("g", 7, 10, Wear.CapeLayout), Wear.Sail(assets, haveExport) })
    {
        for (int k = 0; k < a.BatchCount; k++)
        {
            var seen = new HashSet<int>();
            for (int q = a.BatchStart[k]; q < a.BatchStart[k + 1]; q++)
                if (!seen.Add(a.ConA[q]) || !seen.Add(a.ConB[q])) { batchesOk = false; bad = $"{a.Name} batch {k}"; }
        }
        Gate.Info($"assets      : {a}");
    }
    Gate.Check("constraint batches never touch a particle twice (GPU-parallel safe)", batchesOk, bad);
    bool tethers = true;
    for (int i = 0; i < cape.ParticleCount; i++)
    {
        int t = cape.TetherTo[i]; if (t < 0) continue;
        if (cape.TetherLength[i] + 1e-4f < Vector3.Distance(cape.Rest[i], cape.Rest[t])) tethers = false;
    }
    Gate.Check("tethers are never shorter than the straight rest distance", tethers, "");
    if (haveExport) Gate.Check("WYRDMARK cape_wolf: 70 particles, 7 pinned, 337 exported constraints (11 between two pins dropped)", cape.ParticleCount == 70 && cape.ParticleCount - cape.FreeCount == 7 && cape.ConstraintCount == 337 - 11, cape.ToString());
}

// ─────────────────────────────── wind ───────────────────────────────
if (Section("wind"))
{
    WindField Mk() { var f = new WindField { Direction = 0.7f, Strength = 0.6f, GustRate = 6, Seed = 42 }; f.Reset(); return f; }
    var w1 = Mk(); var w2 = Mk();
    for (int i = 0; i < 3600; i++) { w1.Step(1 / 60f, Vector3.Zero); w2.Step(1 / 60f, Vector3.Zero); }
    bool same = w1.FrontCount == w2.FrontCount;
    for (int i = 0; i < 200 && same; i++) { var p = new Vector3(i * 7.3f - 700, 1.5f, i * 3.1f - 300); same = w1.Sample(p).Velocity == w2.Sample(p).Velocity; }
    Gate.Check("seeded gust fronts are reproducible (same seed, same steps → identical field)", same && w1.FrontCount > 0, $"{w1.FrontCount} fronts after 60 s");
    // a scripted front reaches the observer in ~lead seconds and travels at its speed
    var w = new WindField { Direction = 0, Strength = 0.4f, Turbulence = 0, TurbulenceFloor = 0 }; w.Reset();
    w.SpawnGust(0.9f, Vector3.Zero, leadSeconds: 3);
    float peakT = 0, peak = 0;
    for (int i = 0; i < 600; i++) { w.Step(1 / 60f, Vector3.Zero); float g = w.GustAt(0, 0); if (g > peak) { peak = g; peakT = (i + 1) / 60f; } }
    var f0 = w.Front(0);
    Gate.Info($"wind        : scripted front (lead 3 s) peaked {peak:F2} at t = {peakT:F2} s (speed {f0.Speed:F1} m/s, width {f0.Width:F0} m)");
    Gate.Check("a scripted gust reaches its target near its lead time", peak > 0.8f && peakT > 2.2f && peakT < 4.5f, $"peak {peak:F2} at {peakT:F2} s");
    var ws = w.Sample(new Vector3(0, 1, 0)).Velocity; w.Zones.Add(new WindZone(new Vector3(-5, -1, -5), new Vector3(5, 4, 5), 0f, 0.5f)); w.Publish();
    var wz = w.Sample(new Vector3(0, 1, 0));
    Gate.Check("a shelter zone stills the wind inside", wz.Velocity.Length() < 0.01f && wz.Exposure == 0, $"{wz.Velocity.Length():F3} m/s inside (outside {ws.Length():F2})");
    // thread safety: 8 threads sample while the field steps and spawns fronts
    var wt = new WindField { Strength = 0.8f, GustRate = 60, Seed = 7 }; wt.Reset();
    int bad = 0; long n = 0; bool stop = false;
    var threads = Enumerable.Range(0, 8).Select(k => new Thread(() =>
    {
        var r = new Random(k); long m = 0;
        while (!Volatile.Read(ref stop)) { var s = wt.Sample(new Vector3(r.NextSingle() * 400, 2, r.NextSingle() * 400)); if (!float.IsFinite(s.Velocity.X + s.Velocity.Y + s.Velocity.Z) || s.Speed > 60) Interlocked.Increment(ref bad); m++; }
        Interlocked.Add(ref n, m);
    })).ToArray();
    foreach (var t in threads) t.Start();
    // (2026-11-27, main) step for at least 2000 steps AND 300 ms: with the engine optimised the 2000 steps finished before the
    // samplers got 1000 reads in (397–739 samples, 0 bad) — the check measured relative speed, not thread safety
    var stepFor = System.Diagnostics.Stopwatch.StartNew();
    for (int i = 0; i < 2000 || (stepFor.ElapsedMilliseconds < 300 && i < 200_000); i++) wt.Step(1 / 60f, new Vector3(200, 0, 200));
    Volatile.Write(ref stop, true); foreach (var t in threads) t.Join();
    Gate.Check("8 threads sample while the field steps (lock-free snapshots)", bad == 0 && n > 1000, $"{n} samples, {bad} bad");
    // coherence: turbulence at 0.3 m apart nearly equal, at 30 m uncorrelated-ish
    var wc = new WindField { Strength = 0.5f, Turbulence = 0.3f }; wc.Reset(); wc.Step(0.1f, Vector3.Zero);
    double near = 0, far = 0; var mean = wc.Sample(new Vector3(0, 2, 0)).Velocity;
    for (int i = 0; i < 400; i++)
    {
        var p = new Vector3(i * 1.7f, 2, i * 0.9f);
        near += (wc.Sample(p).Velocity - wc.Sample(p + new Vector3(0.3f, 0, 0)).Velocity).Length();
        far += (wc.Sample(p).Velocity - wc.Sample(p + new Vector3(30f, 0, 11)).Velocity).Length();
    }
    Gate.Info($"wind        : turbulence difference at 0.3 m {near / 400:F2} m/s, at 32 m {far / 400:F2} m/s (mean speed {wc.MeanSpeed:F1} m/s)");
    Gate.Check("turbulence is spatially coherent (near points move together)", near < far * 0.25, $"{near / 400:F3} vs {far / 400:F3}");
    var sw = Stopwatch.StartNew(); int ns = 200000; var acc = Vector3.Zero;
    for (int i = 0; i < ns; i++) acc += wc.Sample(new Vector3(i * 0.37f, 1.5f, i * 0.11f)).Velocity;
    Gate.Info($"wind        : Sample {sw.Elapsed.TotalMilliseconds * 1000 / ns:F3} µs ({acc.X:F0})");
}

// ─────────────────────────────── stability + collision ───────────────────────────────
float worstPen = 0; string worstPenAt = "";
if (Section("stability") || Section("collision"))
{
    var storm = new WindField { Direction = 4.712f, Strength = 1f, GustRate = 8, GustMax = 1, Seed = 3 }; storm.Reset();
    bool allOk = true; string fail = "";
    foreach (int hz in new[] { 30, 60, 90, 144, 240 })
        foreach (var motion in new[] { "idle", "run", "sprint", "roll", "swim" })
        {
            var r = Wear.Run(cape, storm, motion, hz, seconds: 20, measure: true);
            Gate.Info($"stability   : {hz,3} Hz {motion,-6} → max speed {r.MaxSpeed,5:F1} m/s, edge stretch mean ×{r.MeanStretch:F4} / p99 ×{r.P99Stretch:F3} / max ×{r.MaxStretch:F2}, reach {r.MaxReach:F2} m (cape {r.CapeLength:F2}), penetration {r.MaxPen * 1000:F2} mm{(r.Bad ? " NaN/exploded" : "")}");
            bool ok = !r.Bad && r.MeanStretch < 1.02f && r.P99Stretch < 1.25f && r.MaxStretch < 2.5f && r.MaxReach < r.CapeLength * 1.25f + 0.25f && r.MaxSpeed < 60f;
            if (!ok) { allOk = false; fail += $"{hz}Hz {motion}; "; }
            if (r.MaxPen > worstPen) { worstPen = r.MaxPen; worstPenAt = $"{hz} Hz {motion}"; }
        }
    // a fresh breeze (WYRDMARK's default 0.55): the everyday case is tighter
    var breeze = new WindField { Direction = 4.712f, Strength = 0.55f, GustRate = 2, Seed = 5 };
    float bp99 = 0, bmean = 0; string bAt = ""; Wear.RunResult roll = default;
    foreach (var motion in new[] { "idle", "run", "sprint", "swim", "roll" })
    {
        var r = Wear.Run(cape, breeze, motion, 60, seconds: 20, measure: true);
        Gate.Info($"stability   : fresh breeze (0.55) 60 Hz {motion,-6}: edge stretch mean ×{r.MeanStretch:F4}, p99 ×{r.P99Stretch:F3}, penetration {r.MaxPen * 1000:F2} mm");
        if (r.MaxPen > worstPen) { worstPen = r.MaxPen; worstPenAt = $"breeze {motion}"; }
        if (motion == "roll") { roll = r; continue; }
        if (r.P99Stretch > bp99) { bp99 = r.P99Stretch; bAt = motion; }
        bmean = MathF.Max(bmean, r.MeanStretch);
    }
    Gate.Check("in a fresh breeze 99 % of the edges stay within 15 % of their rest length, mean ≤ 1 % (idle / run / sprint / swim)", bp99 <= 1.15f && bmean <= 1.01f, $"p99 ×{bp99:F3} ({bAt}), mean ×{bmean:F4}");
    Gate.Check("…and through a roll (the cape wraps the turning body) p99 ≤ 25 %, mean ≤ 2 %", roll.P99Stretch <= 1.25f && roll.MeanStretch <= 1.02f, $"p99 ×{roll.P99Stretch:F3}, mean ×{roll.MeanStretch:F4}");
    var longRun = Wear.Run(cape, storm, "run", 60, seconds: 600, measure: false);
    Gate.Info($"stability   : 10-minute run in a storm at 60 Hz → max speed {longRun.MaxSpeed:F1} m/s, edge stretch max ×{longRun.MaxStretch:F2}{(longRun.Bad ? " NaN" : "")}");
    Gate.Info("stability   : (the max is the shoulder corners: WYRDMARK pins the cape's top row inside the shoulder proxies, under the mantle)");
    Gate.Check("no explosion at 30–240 Hz × idle / run / sprint / roll / swim in a storm (speed < 60 m/s, edge stretch mean ≤ ×1.02 / p99 ≤ ×1.25, reach)", allOk, fail);
    Gate.Check("a 10-minute storm run stays stable", !longRun.Bad && longRun.MaxStretch < 2.5f && longRun.MaxSpeed < 60f, $"stretch ×{longRun.MaxStretch:F2}");
    Gate.Check("no penetration of the body proxies (≤ 2 mm after every frame)", worstPen <= 0.002f, $"{worstPen * 1000:F2} mm at {worstPenAt}");
}

// ─────────────────────────────── aero ───────────────────────────────
if (Section("aero"))
{
    // a flag pinned along its left edge in a steady 9 m/s wind along +x streams down-wind
    var flag = ClothAsset.Grid("flag", 12, 8, (u, v) => new Vector3(0, 2 - v * 1.2f, u * 1.8f), pin: (i, j) => (byte)(i == 0 ? 1 : 0));
    (float X, float Y) Fly(float strength)
    {
        var wf = new WindField { Direction = 0, Strength = strength, Turbulence = 0.15f }; wf.Reset();
        var s = new ClothSim(flag, new ClothParams(), wf);
        float mx = 0, my = 0; int k = 0;
        for (int i = 0; i < 600; i++)
        {
            wf.Step(1 / 60f, Vector3.Zero); s.SetAnchor(0, Matrix4x4.Identity); s.Step(1 / 60f);
            if (i >= 300) { for (int p = 0; p < flag.ParticleCount; p++) { var q = s.WorldPosition(p); mx += q.X; my += q.Y; k++; } }
        }
        return (mx / k, my / k);
    }
    var weak = Fly(0.1f); var strong = Fly(0.6f);
    Gate.Info($"aero        : flag (pole along y, span 1.8 m) in a 2.4 m/s breeze: mean x {weak.X:F2}, height {weak.Y:F2} · in an 11.4 m/s wind: x {strong.X:F2}, height {strong.Y:F2}");
    Gate.Check("a flag streams down-wind, further and higher in a stronger wind", strong.X > 0.5f && strong.X > weak.X + 0.15f && strong.Y > weak.Y, $"x {weak.X:F2} → {strong.X:F2}, y {weak.Y:F2} → {strong.Y:F2}");
    // Galilean: a sail carried at −v through still air pulls like one held in a +v wind (InertiaScale 1 = world space)
    var sail = Wear.Sail(assets, haveExport);
    Vector3 Pull(bool moving)
    {
        var wf = new WindField { Direction = MathF.PI / 2, Strength = moving ? 0 : 0.5f, BaseSpeed = 0, SpeedPerStrength = 12f, Turbulence = 0, TurbulenceFloor = 0 }; wf.Reset();
        var p = new ClothParams { AreaDensity = 0.45f, Drag = 0.6f, LinearDrag = 0.15f, Lift = 0.25f, Flutter = 0 };
        var c = new ClothSim(sail, p, wf);
        Vector3 F = Vector3.Zero; int k = 0;
        for (int i = 0; i < 600; i++)
        {
            var pos = moving ? new Vector3(0, 0, -6f * i / 60f) : Vector3.Zero;   // (the sail faces ±z: across its plane)
            var m = Matrix4x4.CreateTranslation(pos);
            c.SetAnchor(0, m); c.SetAnchor(1, m); wf.Step(1 / 60f, Vector3.Zero); c.Step(1 / 60f);
            if (i >= 300) { F += c.Stats.AeroForce; k++; }
        }
        return F / k;
    }
    var fm = Pull(true); var fh = Pull(false);
    Gate.Info($"aero        : sail pull carried at 6 m/s through still air {fm.Length():F0} N ({fm.X:F0}, {fm.Y:F0}, {fm.Z:F0}) vs held in a 6 m/s wind {fh.Length():F0} N");
    Gate.Check("apparent wind: moving through still air pulls like standing in the wind (±10 %)", fm.Length() > 10 && MathF.Abs(fm.Length() - fh.Length()) < 0.1f * fh.Length() && Vector3.Dot(fm, fh) > 0.95f * fm.Length() * fh.Length(), $"{fm.Length():F0} N vs {fh.Length():F0} N");
}

// ─────────────────────────────── determinism ───────────────────────────────
if (Section("determinism"))
{
    var storm = new WindField { Direction = 1, Strength = 0.8f, GustRate = 10, Seed = 9 };
    ulong RunHash(int threads, bool det, bool irregular)
    {
        storm.Reset();
        var sims = Enumerable.Range(0, 12).Select(_ => new ClothSim(cape, new ClothParams { Deterministic = det }, storm)).ToArray();
        var bodies = Enumerable.Range(0, 12).Select(i => new Wear.Body(i * 0.37f)).ToArray();
        for (int f = 0; f < 600; f++)
        {
            float dt = irregular ? (f % 3 == 0 ? 1 / 30f : f % 7 == 0 ? 1 / 144f : 1 / 60f) : 1 / 60f;
            storm.Step(dt, Vector3.Zero);
            for (int i = 0; i < 12; i++) { bodies[i].Advance(dt, "run"); bodies[i].Apply(sims[i]); }
            if (threads > 1) Jobs.For(12 * 64, 64, (a, b) => { for (int k = a / 64; k < (b + 63) / 64 && k < 12; k++) sims[k].Step(dt); });
            else for (int i = 0; i < 12; i++) sims[i].Step(dt);
        }
        ulong h = 1469598103934665603;
        foreach (var s in sims) foreach (var x in s.X) { foreach (var c in new[] { x.X, x.Y, x.Z }) { h ^= (uint)BitConverter.SingleToInt32Bits(c); h *= 1099511628211; } }
        return h;
    }
    ulong a = RunHash(1, false, false), b = RunHash(1, false, false), c = RunHash(8, false, false);
    ulong d1 = RunHash(8, true, true), d2 = RunHash(1, true, true);
    Gate.Info($"determinism : serial {a:x16} / again {b:x16} / jobs {c:x16}; Deterministic + irregular pacing {d1:x16} / {d2:x16}");
    Gate.Check("same inputs → bit-identical", a == b, "");
    Gate.Check("job workers → identical to serial", a == c, "");
    Gate.Check("Deterministic mode with an irregular frame pacing → identical", d1 == d2, "");
}

// ─────────────────────────────── sleep / freeze / teleport ───────────────────────────────
if (Section("sleep"))
{
    var banner = ClothAsset.Grid("banner", 7, 11, (u, v) => new Vector3((u - 0.5f), -v * 2.1f, 0.12f));
    var wf = new WindField { Strength = 0.6f }; wf.Zones.Add(new WindZone(new Vector3(-10, -10, -10), new Vector3(10, 10, 10), 0, 0)); wf.Reset();
    var s = new ClothSim(banner, new ClothParams(), wf);
    var pole = Matrix4x4.CreateTranslation(0, 3, 0);
    int sleptAt = -1;
    for (int i = 0; i < 600; i++) { wf.Step(1 / 60f, Vector3.Zero); s.SetAnchor(0, pole); s.Step(1 / 60f); if (s.IsSleeping && sleptAt < 0) sleptAt = i; }
    Gate.Check("an indoor banner falls asleep", sleptAt >= 0 && sleptAt < 360, $"asleep at frame {sleptAt}");
    pole = Matrix4x4.CreateTranslation(0.3f, 3, 0); s.SetAnchor(0, pole); s.Step(1 / 60f);
    Gate.Check("moving its pole wakes it", !s.IsSleeping, "");
}
if (Section("freeze"))
{
    var s = new ClothSim(cape, new ClothParams());
    var body = new Wear.Body(0); body.Apply(s);
    for (int i = 0; i < 120; i++) { body.Advance(1 / 60f, "idle"); body.Apply(s); s.Step(1 / 60f); }
    s.Freeze();
    var before = s.X.Select((x, i) => s.WorldPosition(i)).ToArray();
    var rot = Matrix4x4.CreateRotationY(1.2f) * Matrix4x4.CreateTranslation(5, 0, -3);
    var a0 = s.Anchor(0);
    s.SetAnchor(0, a0 * rot); s.CarryFrozen();
    float err = 0; for (int i = 0; i < before.Length; i++) err = MathF.Max(err, Vector3.Distance(Vector3.Transform(before[i], rot), s.WorldPosition(i)));
    Gate.Check("a frozen cape is carried rigidly by its anchor", err < 1e-3f, $"{err * 1000:F3} mm");
    // back where its body is (the colliders it was resting on), then resume
    s.SetAnchor(0, a0); s.CarryFrozen(); s.Unfreeze(); body.Apply(s); s.Step(1 / 60f);
    Gate.Check("…and resumes without a jolt", s.Stats.MaxSpeed < 1.5f, $"max speed {s.Stats.MaxSpeed:F2} m/s on the first frame");
}
if (Section("teleport"))
{
    var s = new ClothSim(cape, new ClothParams(), WindField.Default);
    var body = new Wear.Body(0);
    for (int i = 0; i < 120; i++) { body.Advance(1 / 60f, "run"); body.Apply(s); s.Step(1 / 60f); }
    body.Offset += new Vector3(200, 0, -50); body.Advance(1 / 60f, "run"); body.Apply(s); s.Step(1 / 60f);
    float st = Wear.MaxStretch(s);
    Gate.Check("a 200 m teleport carries the cape intact", s.Stats.Teleported && st < 1.25f && s.Stats.MaxSpeed < 15f, $"teleported {s.Stats.Teleported}, stretch ×{st:F3}, speed {s.Stats.MaxSpeed:F1}");
}

// ─────────────────────────────── resolution LOD ───────────────────────────────
if (Section("lod"))
{
    var coarseA = cape.Coarse;
    Gate.Check("a grid cape has a half-resolution version", coarseA != null && coarseA.ParticleCount < cape.ParticleCount / 2 + 8, coarseA?.ToString() ?? "none");
    if (coarseA != null)
    {
        var wind = new WindField { Direction = 4.712f, Strength = 0.55f }; wind.Reset();
        var fine = new ClothSim(cape, new ClothParams(), wind); var coarse = new ClothSim(coarseA, fine.Params, wind);
        var body = new Wear.Body(0.2f);
        float maxV = 0, maxSt = 0; double fineMs = 0, coarseMs = 0;
        for (int f = 0; f < 540; f++)
        {
            wind.Step(1 / 60f, Vector3.Zero); body.Advance(1 / 60f, "run");
            bool onCoarse = f >= 180 && f < 360;
            if (f == 180) coarse.TakeCoarseFrom(fine);
            if (f == 360) fine.InterpolateFrom(coarse, takeFrame: true);
            var s = onCoarse ? coarse : fine;
            body.Apply(s); s.Step(1 / 60f);
            if (onCoarse) { coarseMs += s.Stats.Ms; fine.InterpolateFrom(coarse, false); } else if (f > 30) fineMs += s.Stats.Ms;
            if (f == 180 || f == 181 || f == 360 || f == 361) { maxV = MathF.Max(maxV, s.Stats.MaxSpeed); maxSt = MathF.Max(maxSt, Wear.MaxStretch(fine)); }
        }
        Gate.Info($"lod         : {coarseA}; step cost fine {fineMs / 330 * 1000:F1} µs vs coarse {coarseMs / 180 * 1000:F1} µs; around the hand-overs max speed {maxV:F1} m/s, stretch ×{maxSt:F2}");
        Gate.Check("hand-over full ↔ half resolution without a jolt (a running wearer)", maxV < 20f && maxSt < 2.5f, $"speed {maxV:F1}, stretch ×{maxSt:F2}");
        Gate.Check("the half-resolution cape costs ≤ 55 % of the full one", coarseMs / 180 < 0.55 * fineMs / 330, $"{coarseMs / 180 * 1000:F1} vs {fineMs / 330 * 1000:F1} µs");
    }
}

// ─────────────────────────────── cost ───────────────────────────────
if (Section("cost"))
{
    var wind = new WindField { Direction = 4.7f, Strength = 0.55f, GustRate = 3 }; wind.Reset();
    var sailA = Wear.Sail(assets, haveExport);
    var sims = new List<ClothSim>(); var bodies = new List<Wear.Body?>();
    for (int i = 0; i < 10; i++) { sims.Add(new ClothSim(cape, new ClothParams(), wind)); bodies.Add(new Wear.Body(i * 0.31f) { Offset = new Vector3(i * 3, 0, 0) }); }
    for (int i = 0; i < 2; i++) { sims.Add(new ClothSim(sailA, new ClothParams { AreaDensity = 0.45f, Drag = 0.6f, LinearDrag = 0.15f, Lift = 0.25f, Flutter = 0.25f, BendCompliance = 4e-4f, Damping = 0.6f }, wind)); bodies.Add(null); }
    var arr = sims.ToArray(); int n = arr.Length;
    float dt = 1 / 60f;
    Action<int, int> body = (a, b) => { for (int k = a / 64; k < (b + 63) / 64 && k < n; k++) arr[k].Step(dt); };
    var wall = new List<double>(1300); var sum = new List<double>(1300);
    long alloc0 = 0, allocAll0 = 0;
    for (int f = 0; f < 1500; f++)
    {
        if (f == 300) { alloc0 = GC.GetAllocatedBytesForCurrentThread(); allocAll0 = GC.GetTotalAllocatedBytes(true); }
        wind.Step(dt, Vector3.Zero);
        for (int i = 0; i < n; i++)
        {
            if (bodies[i] is { } bd) { bd.Advance(dt, "run"); bd.Apply(arr[i]); }
            else { var m = Matrix4x4.CreateRotationY(0.3f) * Matrix4x4.CreateTranslation(4.5f * f * dt, 7 + 0.3f * MathF.Sin(f * 0.05f), 20 * i); arr[i].SetAnchor(0, m); arr[i].SetAnchor(1, m); }
        }
        long t0 = Stopwatch.GetTimestamp();
        Jobs.For(n * 64, 64, body);
        double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        if (f >= 300) { wall.Add(ms); double s = 0; foreach (var c in arr) s += c.Stats.Ms; sum.Add(s); }
    }
    long alloc = GC.GetAllocatedBytesForCurrentThread() - alloc0, allocAll = GC.GetTotalAllocatedBytes(true) - allocAll0;
    wall.Sort(); sum.Sort();
    double P(List<double> l, double q) => l[(int)(l.Count * q)];
    var serial = new List<double>();
    for (int f = 0; f < 300; f++) { long t0 = Stopwatch.GetTimestamp(); body(0, n * 64); serial.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds); }
    serial.Sort();
    int particles = arr.Sum(s => s.Asset.ParticleCount);
    Gate.Info($"cost        : 10 capes ({cape.ParticleCount} p) + 2 sails ({sailA.ParticleCount} p) = {particles} particles, {arr[0].Stats.Substeps} substeps/frame at 60 Hz");
    Gate.Info($"cost        : main thread (job workers) p50 {P(wall, 0.5):F3} / p90 {P(wall, 0.9):F3} ms · CPU summed over threads p50 {P(sum, 0.5):F3} / p90 {P(sum, 0.9):F3} ms · serial on one core p50 {P(serial, 0.5):F3} ms");
    Gate.Info($"cost        : allocated over 1200 frames: caller {alloc} B, process {allocAll} B (Jobs workers included)");
    Gate.Check("10 caped players + 2 ships ≤ 0.3 ms on the main thread (p50, job workers)", P(wall, 0.5) <= 0.3, $"{P(wall, 0.5):F3} ms");
    Gate.Check("…and ≤ 1.0 ms of CPU summed over every thread (p50; Chrome: 9 capes 1.57 ms on its one thread)", P(sum, 0.5) <= 1.0, $"{P(sum, 0.5):F3} ms");
    Gate.Check("0 B allocated per frame (steady state)", alloc == 0, $"{alloc} B");
}

if (cpuOnly) return Gate.Report("CLOTH PASS (cpu)", "CLOTH FAIL (cpu)");

// ─────────────────────────────── the sketch: both backends ───────────────────────────────
if (!haveExport) { Gate.Check("exported assets present for the sketch section", false, assets + " (copy from " + portAssets + ")"); return Gate.Report("CLOTH PASS", "CLOTH FAIL"); }
var dll = Environment.GetEnvironmentVariable("CLOTH_GATE_DLL") ?? Build("sketches/cloth_test.cs");
string shots = Path.Combine(Gate.Root, "shots", "cloth", "gate"); Directory.CreateDirectory(shots);
var num = CultureInfo.InvariantCulture;
foreach (var be in new[] { "webgpu", "gl" })
{
    // one run per backend: the "all" scene (sketches/cloth_test.cs) — 9 capes walking into the wind, 5 caped runners circling,
    // roll / swim / jump / a faster run, the banner wall in gusts, the karve sailing on the ocean — with a shot per group
    if (Section("sketch") || Section(be))
    {
        string png = Path.Combine(shots, $"all_{be}.png");
        string views = "capes_back;capes_side;run;clips;robes;banners;sail";
        // WebGPU: Auto devices (27 cloths: capes and banners go to the GPU batch, the sail stays on the CPU); GL: all CPU
        // (--timeoff 150: the GPU timer queries — diagnostics — allocate in the RHI; the allocation check reads frames ≥ 180)
        var o = RunOut(dll, png, "1280x720", "--scene", "all", "--stats", "--windcheck", "--timeoff", "150", "--frames", "302", "--views", views, "--viewsat", "300", "--viewsout", Path.Combine(shots, be), "--" + be);
        if (be == "webgpu")
        {
            var wt = Regex.Match(o, @"\[cloth\] wind twin maxErr=([\d.]+) m/s gustErr=([\d.]+) \(mean wind ([\d.]+) m/s, (\d+) fronts");
            Gate.Info($"wind        : GPU twin (WindShader.KernelGlsl) vs WindField.Sample at 4096 points: {(wt.Success ? $"max {wt.Groups[1].Value} m/s, gust {wt.Groups[2].Value} (mean {wt.Groups[3].Value} m/s, {wt.Groups[4].Value} fronts)" : "no line")}");
            Gate.Check("the GPU samples the same wind as the CPU (≤ 0.02 m/s, gust ≤ 1e-3)", wt.Success && float.Parse(wt.Groups[1].Value, num) <= 0.02f && float.Parse(wt.Groups[2].Value, num) <= 1e-3f && int.Parse(wt.Groups[4].Value) > 0, wt.Success ? wt.Value : "missing");
        }
        // the CPU path measured on this backend too (penetration of the heroes' proxies: CPU stats)
        var om = RunOut(dll, Path.Combine(shots, $"all_{be}_cpu.png"), "960x540", "--scene", "all", "--stats", "--measure-all", "--frames", "302", "--" + be);
        var lines = Regex.Matches(o, @"\[cloth\] frame=(\d+) cloth: (\d+) \((\d+) cpu, (\d+) gpu, (\d+) frozen, (\d+) asleep\), (\d+) particles, main ([\d.]+) ms, solve ([\d.]+) ms, gpu ([\d.]+) ms, alloc (\d+) B \(gpu batch \d+ B\) maxPen=([\d.]+)mm aero0=([\d.]+)N");
        bool err = o.Contains("Exception") || o.Contains("[cloth] GPU kernel unavailable");
        float pen = 0, main = 0, gpuMs = 0, aero = 0; int sims = 0, total = 0, gpuN = 0; long alloc = 0;
        foreach (Match m in Regex.Matches(om, @"maxPen=([\d.]+)mm")) pen = MathF.Max(pen, float.Parse(m.Groups[1].Value, num));
        foreach (Match m in lines)
        {
            main = MathF.Max(main, float.Parse(m.Groups[8].Value, num)); gpuN = Math.Max(gpuN, int.Parse(m.Groups[4].Value));
            sims = Math.Max(sims, int.Parse(m.Groups[3].Value) + int.Parse(m.Groups[4].Value)); total = int.Parse(m.Groups[2].Value);
            aero = MathF.Max(aero, float.Parse(m.Groups[13].Value, num)); gpuMs = MathF.Max(gpuMs, float.Parse(m.Groups[10].Value, num));
            if (int.Parse(m.Groups[1].Value) >= 180) alloc = Math.Max(alloc, long.Parse(m.Groups[11].Value));
        }
        int shotsOk = views.Split(';').Count(v => File.Exists(Path.Combine(shots, $"{be}_{v}.png")));
        Gate.Info($"sketch {be,-6}: {lines.Count} stat lines, {total} cloths ({sims} simulated, {gpuN} on the GPU batch), max penetration (all on the CPU) {pen:F2} mm, cloth main ≤ {main:F3} ms, gpu ≤ {gpuMs:F3} ms, sail pull {aero:F0} N, {shotsOk} views → {shots}");
        if (be == "webgpu") Gate.Check("webgpu: Auto puts the many cloths on the GPU batch (the sail, whose pull is read, stays on the CPU)", gpuN >= 20, $"{gpuN} on the GPU");
        Gate.Check($"{be}: the scene runs, every cloth simulated, shots saved", lines.Count >= 3 && sims >= total - 2 && total >= 27 && File.Exists(png) && shotsOk == views.Split(';').Length && !err, o.Length > 800 ? o[^800..] : o);
        Gate.Check($"{be}: no penetration of the heroes' proxies (≤ 2 mm, animated clips)", pen <= 2.0f, $"{pen:F2} mm");
        Gate.Check($"{be}: the karve's sail pulls in the apparent wind (broad reach, 4.5 m/s)", aero > 20, $"{aero:F0} N");
        Gate.Check($"{be}: the cloth frame allocates nothing on the main thread (steady state, GPU timer queries off)", alloc == 0, $"{alloc} B");
    }
    if (be == "webgpu" && (Section("sketch") || Section("gpu")))
    {
        string png = Path.Combine(shots, "gpu_parity_webgpu.png");
        var o = RunOut(dll, png, "1280x720", "--scene", "banners", "--gpu", "--parity", "--stats", "--frames", "240", "--webgpu");
        var pm = Regex.Match(o, @"\[cloth\] parity maxErr=([\d.]+)mm gpu=(\d+)");
        Gate.Info($"gpu         : {(pm.Success ? $"GPU batch vs CPU, same banner, calm air: max {pm.Groups[1].Value} mm apart ({pm.Groups[2].Value} GPU cloths)" : "no parity line")}");
        Gate.Check("WebGPU: the GPU batch runs and hangs a banner where the CPU does (≤ 15 mm)", pm.Success && int.Parse(pm.Groups[2].Value) > 0 && float.Parse(pm.Groups[1].Value, num) <= 15f, o.Length > 800 ? o[^800..] : o);
    }
}
return Gate.Report("CLOTH PASS", "CLOTH FAIL");

static string Build(string sketch)
{
    var psi = new ProcessStartInfo("dotnet") { WorkingDirectory = Gate.Root, RedirectStandardOutput = true, RedirectStandardError = true };
    psi.ArgumentList.Add("build"); psi.ArgumentList.Add(sketch); psi.ArgumentList.Add("-c"); psi.ArgumentList.Add("Release");
    using var p = Process.Start(psi)!;
    var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
    p.WaitForExit();
    var m = Regex.Match(o.Result, @"-> (.+\.dll)\s*$", RegexOptions.Multiline | RegexOptions.RightToLeft);
    if (p.ExitCode != 0 || !m.Success) { Console.Error.WriteLine($"  gate: building {sketch} failed:\n{o.Result}{e.Result}"); Environment.Exit(1); }
    return m.Groups[1].Value.Trim();
}

static string RunOut(string dll, string png, string size, params string[] args)
{
    if (File.Exists(png)) File.Delete(png);
    var psi = new ProcessStartInfo("dotnet") { WorkingDirectory = Gate.Root, RedirectStandardOutput = true, RedirectStandardError = true };
    psi.Environment["BDV_FIXED_DT"] = "0.016667";
    psi.Environment["BDV_HIDDEN"] = "1";
    psi.Environment.Remove("BDV_BACKEND");
    psi.ArgumentList.Add(dll);
    foreach (var a in args) psi.ArgumentList.Add(a);
    foreach (var a in new[] { "--shot", png, "--size", size, "--nostats", "--offscreen", "--dpr", "1" }) psi.ArgumentList.Add(a);
    using var p = Process.Start(psi)!;
    var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
    if (!p.WaitForExit(Gate.TimeoutSeconds * 1000)) { try { p.Kill(true); } catch { } return "timeout"; }
    return o.Result + e.Result;
}

/// <summary>The synthetic wearer and the exported assets (in-process: no renderer, no GlbLoader).</summary>
static class Wear
{
    public static Func<float, float, Vector3> CapeLayout => (u, v) =>
    {
        float s = u * 2 - 1, wd = 0.42f + (0.7f - 0.42f) * v, curve = 1 - s * s;
        float z = -0.17f * (0.55f + 0.45f * curve) * (1 - v * 0.2f) + (1 - curve) * 0.1f * (1 - v) - v * 0.04f;
        return new Vector3(s * wd * 0.5f, 1.5f - v * 1.08f, z);
    };

    /// <summary>WYRDMARK's exported cape_wolf (body 0): its constraint list and the grid's triangles (cloth.ts winding).</summary>
    public static ClothAsset LoadCape(string dir, bool export)
    {
        if (!export) return ClothAsset.Grid("cape_grid", 7, 10, CapeLayout);
        var root = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "capes.json"))).RootElement;
        var c = root.GetProperty("capes").GetProperty("cape_wolf_b0_v0"); var d = c.GetProperty("data");
        int n = d.GetProperty("n").GetInt32(), cols = c.GetProperty("cols").GetInt32(), rows = c.GetProperty("rows").GetInt32();
        float[] F(string k) => d.GetProperty(k).EnumerateArray().Select(e => e.GetSingle()).ToArray();
        int[] I(string k) => d.GetProperty(k).EnumerateArray().Select(e => e.GetInt32()).ToArray();
        var rf = F("rest"); var rest = Enumerable.Range(0, n).Select(i => new Vector3(rf[i * 3], rf[i * 3 + 1], rf[i * 3 + 2])).ToArray();
        var tris = new List<int>();
        for (int j = 0; j < rows - 1; j++) for (int i = 0; i < cols - 1; i++) { int a = j * cols + i, b = a + 1, cc = a + cols + 1, dd = a + cols; tris.AddRange(new[] { a, dd, b, b, dd, cc }); }
        return ClothAsset.FromConstraints("cape_wolf", rest, I("pinned").Select(x => (byte)x).ToArray(), I("cons"), I("kind").Select(x => (byte)x).ToArray(), F("len"), tris.ToArray(), F("lra"), cols, rows);
    }

    /// <summary>The karve's sail: the exported sail mesh (karve.glb node mesh4: 13 × 11) — top row on the yard, clews on the hull.</summary>
    public static ClothAsset Sail(string dir, bool export)
    {
        string glb = Path.Combine(dir, "karve.glb");
        Vector3[] pos; int[] tris;
        if (export && File.Exists(glb)) (pos, tris) = MiniGlb.Mesh(glb, "mesh4");
        else
        {
            pos = new Vector3[13 * 11]; var t = new List<int>();
            for (int j = 0; j <= 10; j++) for (int i = 0; i <= 12; i++) { float u = i / 12f, v = j / 10f; pos[j * 13 + i] = new Vector3((u - 0.5f) * 5.2f, -v * 4.3f, 0.4f * MathF.Sin(MathF.PI * u) * v); }
            for (int j = 0; j < 10; j++) for (int i = 0; i < 12; i++) { int a = j * 13 + i, b = a + 1, c = a + 13, e = c + 1; t.AddRange(new[] { a, c, b, b, c, e }); }
            tris = t.ToArray();
        }
        int last = pos.Length / 13 - 1;
        return ClothAsset.FromMesh("karve_sail", pos, tris, (v, p) => (byte)(v < 13 ? 1 : v == last * 13 || v == last * 13 + 12 ? 2 : 0));
    }

    public static readonly (string Bone, Vector3 A, Vector3 B, float R)[] Capsules =
    {
        ("chest", new(0, 1.26f, 0), new(0, 1.44f, 0), 0.158f), ("chest", new(-0.16f, 1.43f, -0.01f), new(0.16f, 1.43f, -0.01f), 0.115f),
        ("spine", new(0, 1.04f, 0), new(0, 1.24f, 0), 0.145f), ("hips", new(-0.09f, 0.95f, 0), new(0.09f, 0.95f, 0), 0.145f),
        ("thighL", new(0.1f, 0.9f, 0), new(0.1f, 0.55f, 0), 0.105f), ("thighR", new(-0.1f, 0.9f, 0), new(-0.1f, 0.55f, 0), 0.105f),
        ("shinL", new(0.1f, 0.5f, 0), new(0.1f, 0.12f, -0.01f), 0.085f), ("shinR", new(-0.1f, 0.5f, 0), new(-0.1f, 0.12f, -0.01f), 0.085f),
        ("armL", new(0.235f, 1.44f, 0), new(0.242f, 1.18f, 0), 0.085f), ("armR", new(-0.235f, 1.44f, 0), new(-0.242f, 1.18f, 0), 0.085f),
    };

    /// <summary>A synthetic wearer: a rigid torso (root path + bob + yaw, a roll about the hips, a swimmer's pitch) with legs
    /// and arms swinging about their joints; colliders = WYRDMARK's BODY_CAPSULES (model space) on those segments.</summary>
    public sealed class Body
    {
        public float T; public Vector3 Offset; float _phase; Vector3 _pos; float _yaw;
        Matrix4x4 _root = Matrix4x4.Identity, _chest; float _legL, _legR, _armL, _armR;
        readonly ClothCollider[] _cols = new ClothCollider[11];
        public Body(float phase) { _phase = phase; Advance(0, "idle"); }
        public void Advance(float dt, string motion)
        {
            T += dt; float t = T + _phase;
            float speed = motion switch { "run" => 4.2f, "sprint" => 7.5f, "roll" => 5f, "swim" => 1.6f, _ => 0 };
            float r = 4.2f, a = speed > 0 ? t * speed / r : 0;
            _pos = new Vector3(MathF.Cos(a) * r, motion == "swim" ? -0.6f : 0, MathF.Sin(a) * r);
            _yaw = speed > 0 ? -a : 0;
            float cyc = speed > 0 ? MathF.Sin(t * (motion == "sprint" ? 9.5f : 7.5f)) : MathF.Sin(t * 1.2f) * 0.05f;
            _legL = cyc * (motion == "sprint" ? 0.9f : 0.6f); _legR = -_legL; _armL = -_legL * 0.8f; _armR = -_armL;
            float bob = speed > 0 ? 0.04f * MathF.Abs(cyc) : 0;
            var basis = Matrix4x4.CreateRotationY(_yaw) * Matrix4x4.CreateTranslation(_pos + new Vector3(0, bob, 0) + Offset);
            var pivot = new Vector3(0, 0.9f, 0);
            Matrix4x4 torso = Matrix4x4.Identity;
            if (motion == "roll") { float ph = (t % 1.2f) / 0.6f; float ang = ph < 1 ? ph * MathF.Tau : 0; torso = Matrix4x4.CreateTranslation(-pivot) * Matrix4x4.CreateRotationX(ang) * Matrix4x4.CreateTranslation(pivot); }   // (a full forward turn about the hips, clear of the floor)
            if (motion == "swim") { torso = Matrix4x4.CreateTranslation(-pivot) * Matrix4x4.CreateRotationX(1.35f + 0.08f * cyc) * Matrix4x4.CreateTranslation(pivot); _legL *= 0.4f; _legR *= 0.4f; _armL = MathF.Sin(t * 3) * 1.4f; _armR = -_armL; }
            _root = torso * basis;
            _chest = Matrix4x4.CreateTranslation(0, 1.32f, 0) * _root;
        }
        Matrix4x4 Seg(Vector3 joint, float ang) => Matrix4x4.CreateTranslation(-joint) * Matrix4x4.CreateRotationX(ang) * Matrix4x4.CreateTranslation(joint) * _root;
        public void Apply(ClothSim s)
        {
            s.SetAnchor(0, _chest);
            for (int i = 0; i < Capsules.Length; i++)
            {
                var c = Capsules[i];
                var m = c.Bone switch
                {
                    "thighL" => Seg(new Vector3(0.1f, 0.94f, 0), _legL), "thighR" => Seg(new Vector3(-0.1f, 0.94f, 0), _legR),
                    "shinL" => Matrix4x4.CreateTranslation(-new Vector3(0.1f, 0.52f, 0)) * Matrix4x4.CreateRotationX(MathF.Max(0, -_legL) * 1.2f) * Matrix4x4.CreateTranslation(new Vector3(0.1f, 0.52f, 0)) * Seg(new Vector3(0.1f, 0.94f, 0), _legL),
                    "shinR" => Matrix4x4.CreateTranslation(-new Vector3(-0.1f, 0.52f, 0)) * Matrix4x4.CreateRotationX(MathF.Max(0, -_legR) * 1.2f) * Matrix4x4.CreateTranslation(new Vector3(-0.1f, 0.52f, 0)) * Seg(new Vector3(-0.1f, 0.94f, 0), _legR),
                    "armL" => Seg(new Vector3(0.22f, 1.45f, 0), _armL), "armR" => Seg(new Vector3(-0.22f, 1.45f, 0), _armR),
                    _ => _root,
                };
                _cols[i] = ClothCollider.Capsule(Vector3.Transform(c.A, m), Vector3.Transform(c.B, m), c.R);
            }
            _cols[10] = ClothCollider.Ground(_pos.Y + Offset.Y + 0.03f);   // (the floor under the wearer, not the rolled root)
            s.SetColliders(_cols);
            // WYRDMARK's fit: rest − REST.chest (sx = sy = 1 on the kernel rig)
            if (!_pinned) { for (int k = 0; k < s.Asset.ParticleCount; k++) s.SetPinLocal(k, s.Asset.Rest[k] - new Vector3(0, 1.32f, 0)); _pinned = true; }
        }
        bool _pinned;
    }

    public record struct RunResult(bool Bad, float MaxSpeed, float MaxStretch, float MaxReach, float MaxPen, float CapeLength)
    {
        public float MeanStretch, P99Stretch;
    }

    public static float MaxStretch(ClothSim s)
    {
        float m = 0; var a = s.Asset;
        for (int q = 0; q < a.ConstraintCount; q++) if (a.ConKind[q] == ClothConstraintKind.Stretch) m = MathF.Max(m, Vector3.Distance(s.X[a.ConA[q]], s.X[a.ConB[q]]) / a.ConRest[q]);
        return m;
    }

    public static RunResult Run(ClothAsset asset, WindField wind, string motion, int hz, float seconds, bool measure)
    {
        wind.Reset();
        var s = new ClothSim(asset, new ClothParams(), wind) { Measure = measure };
        var b = new Wear.Body(0.13f);
        float dt = 1f / hz; int frames = (int)(seconds * hz);
        float len = 0; foreach (var l in asset.TetherLength) len = MathF.Max(len, l);
        var res = new RunResult(false, 0, 0, 0, 0, len);
        var samples = new List<float>(); double sumS = 0; long nS = 0;
        for (int f = 0; f < frames; f++)
        {
            wind.Step(dt, Vector3.Zero);
            b.Advance(dt, motion); b.Apply(s); s.Step(dt);
            res.MaxSpeed = MathF.Max(res.MaxSpeed, s.Stats.MaxSpeed);
            if (measure && f > hz / 2) res.MaxPen = MathF.Max(res.MaxPen, s.Stats.MaxPenetration);
            if (f % 4 == 0)
            {
                res.MaxStretch = MathF.Max(res.MaxStretch, MaxStretch(s));
                if (f > hz / 2)
                    for (int q = 0; q < asset.ConstraintCount; q++)
                        if (asset.ConKind[q] == ClothConstraintKind.Stretch) { float r = Vector3.Distance(s.X[asset.ConA[q]], s.X[asset.ConB[q]]) / asset.ConRest[q]; samples.Add(r); sumS += r; nS++; }
                var anchor = s.Anchor(0).Translation;
                for (int i = 0; i < asset.ParticleCount; i++)
                {
                    var p = s.WorldPosition(i);
                    if (!float.IsFinite(p.X + p.Y + p.Z)) { res.Bad = true; return res; }
                    res.MaxReach = MathF.Max(res.MaxReach, Vector3.Distance(p, anchor));
                }
            }
        }
        samples.Sort();
        res.MeanStretch = (float)(sumS / Math.Max(1, nS)); res.P99Stretch = samples.Count > 0 ? samples[(int)(samples.Count * 0.99)] : 0;
        return res;
    }
}

/// <summary>Reads one mesh's positions + indices from a .glb (no renderer: the in-process half links BdvEngine.Core only).</summary>
static class MiniGlb
{
    public static (Vector3[] Pos, int[] Tris) Mesh(string path, string node)
    {
        var bytes = File.ReadAllBytes(path);
        int jl = BitConverter.ToInt32(bytes, 12);
        var j = JsonDocument.Parse(bytes.AsMemory(20, jl)).RootElement;
        int binAt = 20 + jl + 8;
        var nodes = j.GetProperty("nodes").EnumerateArray().ToArray();
        var nd = nodes.First(x => x.TryGetProperty("name", out var nm) && nm.GetString() == node);
        var prim = j.GetProperty("meshes")[nd.GetProperty("mesh").GetInt32()].GetProperty("primitives")[0];
        var acc = j.GetProperty("accessors"); var bvs = j.GetProperty("bufferViews");
        (int Off, int Count, int Comp, int Stride) View(int a)
        {
            var ac = acc[a]; var bv = bvs[ac.GetProperty("bufferView").GetInt32()];
            int off = binAt + (bv.TryGetProperty("byteOffset", out var o) ? o.GetInt32() : 0) + (ac.TryGetProperty("byteOffset", out var o2) ? o2.GetInt32() : 0);
            return (off, ac.GetProperty("count").GetInt32(), ac.GetProperty("componentType").GetInt32(), bv.TryGetProperty("byteStride", out var s) ? s.GetInt32() : 0);
        }
        var pv = View(prim.GetProperty("attributes").GetProperty("POSITION").GetInt32());
        var pos = new Vector3[pv.Count]; int ps = pv.Stride == 0 ? 12 : pv.Stride;
        for (int i = 0; i < pv.Count; i++) pos[i] = new Vector3(BitConverter.ToSingle(bytes, pv.Off + i * ps), BitConverter.ToSingle(bytes, pv.Off + i * ps + 4), BitConverter.ToSingle(bytes, pv.Off + i * ps + 8));
        var iv = View(prim.GetProperty("indices").GetInt32());
        var tris = new int[iv.Count];
        for (int i = 0; i < iv.Count; i++) tris[i] = iv.Comp == 5125 ? (int)BitConverter.ToUInt32(bytes, iv.Off + i * 4) : iv.Comp == 5123 ? BitConverter.ToUInt16(bytes, iv.Off + i * 2) : bytes[iv.Off + i];
        return (pos, tris);
    }
}
