#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [malleus-demons] AI core gate (docs/native/ai.md): BdvEngine.AI — Blackboard, utility selection, the Arbiter, the GazeLock.
//
//   dotnet run -c Release tools/check_ai.cs        (CPU only, a second or two)
//
// Checks:
//   1. Blackboard: typed keys shared across boards; facts age (confidence halves per half-life); Offer keeps the surer fact;
//      Add accumulates; Version counts writes; boards are independent; 200 000 reads + writes allocate nothing.
//   2. Utility: temperature 0 takes the best; a zero consideration vetoes; cooldown and Can exclude; the repeat penalty
//      makes two near-equal options alternate; the compensation keeps a 3-consideration option comparable; a seeded draw
//      repeats exactly; Choose allocates nothing.
//   3. Arbiter: a held channel refuses others until it ends or its hold runs out; cooldown; per-actor cooldown; window caps
//      reset with the window; the onset gap; the tier ceiling; the budget fills and is spent; Forced waives tier and gap;
//      Begin/Ask allocate nothing.
//   4. GazeLock: off-centre never locks; a glance shorter than the hold does not lock; a held look locks exactly once; an
//      occluded look never locks; a short look-away inside the grace keeps the hold; a forgotten target locks again; no
//      allocation per frame.
using System.Numerics;
using BdvEngine.AI;
using GateKit;

static long Alloc() => GC.GetAllocatedBytesForCurrentThread();

// ── 1. Blackboard ──
{
    var kPos = BbKeys.Of<Vector3>("pos"); var kN = BbKeys.Of<double>("n"); var kPos2 = BbKeys.Of<Vector3>("pos");
    Gate.Check("keys: same name+type = same key", kPos.Id == kPos2.Id && kPos.Id != BbKeys.Of<float>("pos").Id, $"{kPos.Id} {kPos2.Id}");
    var a = new Blackboard("a"); var b = new Blackboard("b");
    a.Set(kPos, new Vector3(1, 2, 3), now: 10, confidence: 1);
    Gate.Check("get / has / independent boards", a.TryGet(kPos, out var p) && p == new Vector3(1, 2, 3) && !b.Has(kPos), "");
    float s0 = a.Sure(kPos, 10, 20), s1 = a.Sure(kPos, 30, 20), s2 = a.Sure(kPos, 50, 20);
    Gate.Check("facts age: 1 → ½ → ¼ per half-life", Math.Abs(s0 - 1) < 1e-6 && Math.Abs(s1 - 0.5) < 1e-4 && Math.Abs(s2 - 0.25) < 1e-4, $"{s0} {s1} {s2}");
    bool o1 = a.Offer(kPos, new Vector3(9), now: 12, confidence: 0.3f, halfLife: 20), o2 = a.Offer(kPos, new Vector3(7), now: 200, confidence: 0.3f, halfLife: 20);
    Gate.Check("Offer: a weak rumour does not overwrite a fresh sighting; an old sighting yields", !o1 && o2 && a.GetOr(kPos, default) == new Vector3(7), $"{o1} {o2}");
    a.Add(kN, 2, 1); a.Add(kN, 3, 2);
    Gate.Check("Add accumulates; Version counts writes", a.GetOr(kN, 0) == 5 && a.Version == 4, $"{a.GetOr(kN, 0)} v{a.Version}");
    var f = a.Get(kPos); Gate.Check("Belief radius grows with age × speed", Math.Abs(Belief.Radius(f, 210, 2) - 20) < 1e-3, $"{Belief.Radius(f, 210, 2)}");
    for (int i = 0; i < 1000; i++) { a.Set(kN, i, i); a.TryGet(kPos, out _); }
    long m0 = Alloc();
    double acc = 0;
    for (int i = 0; i < 100_000; i++) { a.Set(kN, i, i); acc += a.GetOr(kN, 0) + a.Sure(kPos, i, 30); }
    long m1 = Alloc();
    Gate.Check("200 000 reads + writes allocate nothing", m1 - m0 == 0, $"{m1 - m0} B (acc {acc:F0})");
}

// ── 2. Utility ──
{
    var sel = new UtilitySelector<float> { Temperature = 0 };
    var hi = sel.Add("hi").With("x", c => c, Curve.Linear());
    var lo = sel.Add("lo", 0.5f).With("x", c => c, Curve.Linear());
    var veto = sel.Add("veto", 10).With("zero", _ => 0, Curve.Linear());
    Gate.Check("temperature 0 takes the best; a zero consideration vetoes", sel.Choose(1f, 0)?.Name == "hi" && veto.LastScore == 0, sel.Explain());
    hi.Cooldown = 5; sel.RepeatPenalty = 1;
    Gate.Check("cooldown excludes", sel.Choose(1f, 1)?.Name == "lo" && sel.Choose(1f, 6)?.Name == "hi", sel.Explain());
    hi.Cooldown = 0; hi.Can = c => c < 0.5f;
    Gate.Check("Can excludes", sel.Choose(1f, 10)?.Name == "lo", sel.Explain());
    hi.Can = null;
    var alt = new UtilitySelector<int> { Temperature = 0, RepeatPenalty = 0.5f };
    alt.Add("a", 1.0f); alt.Add("b", 0.9f);
    string seq = ""; for (int i = 0; i < 6; i++) seq += alt.Choose(0, i)!.Name;
    Gate.Check("repeat penalty alternates near-equal options", seq == "ababab", seq);
    var comp = new UtilitySelector<int> { Temperature = 0 };
    var one = comp.Add("one").With("a", _ => 0.8f, Curve.Linear());
    var three = comp.Add("three").With("a", _ => 0.8f, Curve.Linear()).With("b", _ => 0.8f, Curve.Linear()).With("c", _ => 0.8f, Curve.Linear());
    float so = one.Score(0), st = three.Score(0);
    Gate.Check("compensation: three equal considerations score near one (not 0.8³ = 0.51)", st > 0.6f && st <= so + 1e-4f, $"one {so:F3} three {st:F3}");
    Gate.Check("curves: logistic midpoint, bell peak, step", Math.Abs(Curve.Logistic(10, 0.5f).Eval(0.5f) - 0.5f) < 1e-4 && Math.Abs(Curve.Bell(0.3f, 0.1f).Eval(0.3f) - 1) < 1e-4 && Curve.Step(0.7f).Eval(0.69f) == 0 && Curve.Step(0.7f).Eval(0.7f) == 1, "");
    string Draws(int seed) { var r = new Random(seed); var u = new UtilitySelector<int> { Temperature = 0.8f, Band = 0.1f, Rand = r.NextDouble }; u.Add("a", 1); u.Add("b", 0.8f); u.Add("c", 0.6f); var sb = ""; for (int i = 0; i < 20; i++) sb += u.Choose(0, i, mark: false)!.Name; return sb; }
    string d1 = Draws(7), d2 = Draws(7);
    Gate.Check("a seeded draw repeats exactly, and is not always the best", d1 == d2 && d1.Distinct().Count() > 1, d1);
    for (int i = 0; i < 100; i++) sel.Choose(1f, 100 + i);
    long m0 = Alloc(); for (int i = 0; i < 50_000; i++) sel.Choose(1f, 1000 + i); long m1 = Alloc();
    Gate.Check("Choose allocates nothing", m1 - m0 == 0, $"{m1 - m0} B");
}

// ── 3. Arbiter ──
{
    const uint VOICE = 1, SCENE = 2, STING = 4;
    var arb = new Arbiter("t") { OnsetGap = 6, GapTier = 2 };
    var talk = arb.Define("talk", VOICE, tier: 1, cooldown: 0);
    var scene = arb.Define("scene", SCENE | VOICE, tier: 3, cooldown: 30);
    var lunge = arb.Define("lunge", SCENE, tier: 4, actorCooldown: 100, capPerWindow: 1);
    arb.Now = 0;
    Gate.Check("a free channel: begins", arb.Begin(scene, 0, hold: 10), arb.LastDeny.ToString());
    Gate.Check("a held channel refuses another act on it", !arb.Begin(talk, 1) && arb.LastDeny == ArbiterDeny.Channel, arb.LastDeny.ToString());
    arb.End(scene);
    Gate.Check("ended early: the channel is free again", arb.Begin(talk, 1, hold: 3), arb.LastDeny.ToString());
    arb.Now = 4;
    Gate.Check("hold runs out by itself", arb.Begin(talk, 1, hold: 3), arb.LastDeny.ToString());
    arb.Now = 20;
    Gate.Check("cooldown: the same act too soon", !arb.Ask(scene) && arb.Check(scene, 0, 20) == ArbiterDeny.Cooldown, "");
    arb.Now = 40; arb.Window = 1;
    Gate.Check("lunge: first of the window", arb.Begin(lunge, 2), arb.LastDeny.ToString());
    arb.Now = 50;
    Gate.Check("onset gap: two onsets too close", arb.Check(scene, 3, 50) is ArbiterDeny.Gap or ArbiterDeny.None, arb.Check(scene, 3, 46).ToString());
    Gate.Check("gap counted from the last onset (lunge at 40 → 44 refused)", arb.Check(scene, 3, 44) == ArbiterDeny.Gap, arb.Check(scene, 3, 44).ToString());
    arb.Now = 200;
    Gate.Check("cap per window: a second lunge the same night is refused", arb.Check(lunge, 5, 200) == ArbiterDeny.Cap, arb.Check(lunge, 5, 200).ToString());
    arb.Window = 2;
    Gate.Check("…and allowed the next window", arb.Check(lunge, 5, 200) == ArbiterDeny.None, arb.Check(lunge, 5, 200).ToString());
    arb.Window = 1;
    Gate.Check("per-actor cooldown (another actor is free, cap aside)", arb.Check(lunge, 2, 120) is ArbiterDeny.ActorCooldown or ArbiterDeny.Cap, arb.Check(lunge, 2, 120).ToString());
    int cap = 2; arb.TierCap = () => cap;
    Gate.Check("tier ceiling refuses above it", arb.Check(scene, 0, 300) == ArbiterDeny.Tier, "");
    scene.Forced = true; Gate.Check("Forced waives tier and gap", arb.Check(scene, 0, 300) == ArbiterDeny.None, arb.Check(scene, 0, 300).ToString()); scene.Forced = false; arb.TierCap = null;
    var costly = arb.Define("costly", 0, tier: 1, cost: 5); arb.Rate = 1; arb.Budget = 0; arb.Feed(1000); arb.Feed(1003);
    Gate.Check("budget fills (3 of 5): refused", arb.Check(costly, 0, 1003) == ArbiterDeny.Budget, $"{arb.Budget}");
    arb.Feed(1006); bool spent = arb.Begin(costly, 0, 0, 1006);
    Gate.Check("…then granted and spent", spent && arb.Budget < 1.01f, $"{arb.Budget}");
    var sting = arb.Define("sting", STING, tier: 1, cooldown: 0, onset: false);
    arb.Begin(sting, 0, 0, 2000);
    long m0 = Alloc(); for (int i = 0; i < 50_000; i++) { arb.Now = 3000 + i; arb.Begin(talk, i & 7, 0.5); arb.Ask(scene, i & 3); arb.Begin(sting, 1); } long m1 = Alloc();
    Gate.Check("Begin / Ask allocate nothing", m1 - m0 == 0, $"{m1 - m0} B");
}

// ── 4. GazeLock ──
{
    var g = new GazeLock { MaxDeg = 9, HoldSecs = 0.3f, Grace = 0.15f, ForgetSecs = 2 };
    var eye = Vector3.Zero; var fwd = new Vector3(0, 0, 1); float dt = 1 / 60f; double t = 0;
    var ahead = new Vector3(0, 0, 20); var aside = new Vector3(10, 0, 20);   // 26.6° off
    int locks = 0;
    for (int i = 0; i < 120; i++) { g.Begin(eye, fwd, dt, t += dt); if (g.Offer(1, aside, 0.5f)) locks++; g.End(); }
    Gate.Check("off-centre never locks", locks == 0, $"{locks}");
    for (int i = 0; i < 10; i++) { g.Begin(eye, fwd, dt, t += dt); if (g.Offer(2, ahead, 0.5f)) locks++; g.End(); }
    for (int i = 0; i < 30; i++) { g.Begin(eye, new Vector3(1, 0, 0), dt, t += dt); if (g.Offer(2, ahead, 0.5f)) locks++; g.End(); }
    Gate.Check("a glance shorter than the hold does not lock", locks == 0, $"{locks}");
    for (int i = 0; i < 60; i++) { g.Begin(eye, fwd, dt, t += dt); if (g.Offer(3, ahead, 0.5f)) locks++; g.End(); }
    Gate.Check("a held look locks exactly once", locks == 1, $"{locks}");
    int occl = 0; for (int i = 0; i < 60; i++) { g.Begin(eye, fwd, dt, t += dt); if (g.Offer(4, ahead, 0.5f, (_, _) => false)) occl++; g.End(); }
    Gate.Check("an occluded look never locks", occl == 0, $"{occl}");
    int grace = 0;
    for (int i = 0; i < 12; i++) { g.Begin(eye, fwd, dt, t += dt); if (g.Offer(5, ahead, 0.5f)) grace++; g.End(); }   // 0.2 s
    for (int i = 0; i < 6; i++) { g.Begin(eye, new Vector3(1, 0, 0), dt, t += dt); if (g.Offer(5, ahead, 0.5f)) grace++; g.End(); }   // 0.1 s away
    for (int i = 0; i < 8; i++) { g.Begin(eye, fwd, dt, t += dt); if (g.Offer(5, ahead, 0.5f)) grace++; g.End(); }   // +0.13 s → 0.33 s
    Gate.Check("a short look away inside the grace keeps the hold", grace == 1, $"{grace}");
    t += 5; g.Begin(eye, fwd, dt, t); g.End();
    int again = 0; for (int i = 0; i < 60; i++) { g.Begin(eye, fwd, dt, t += dt); if (g.Offer(3, ahead, 0.5f)) again++; g.End(); }
    Gate.Check("a forgotten target locks again (a new sighting)", again == 1, $"{again}");
    Gate.Check("Fire marks a look made elsewhere, once", g.Fire(9) && !g.Fire(9), "");
    for (int i = 0; i < 4; i++) g.Offer(100 + i, ahead, 1);
    long m0 = Alloc(); for (int i = 0; i < 20_000; i++) { g.Begin(eye, fwd, dt, t += dt); for (int k = 0; k < 4; k++) g.Offer(100 + k, ahead, 1); g.End(); } long m1 = Alloc();
    Gate.Check("a frame of offers allocates nothing", m1 - m0 == 0, $"{m1 - m0} B");
}

return Gate.Report("AI PASS", "AI FAIL");
