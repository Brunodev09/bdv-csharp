// Numerical proof of the animation port: replays the scenarios of anim_ref.mjs (run on three.js r186) on the C# rig
// and compares every recorded value after every update (1e-6), the event lists and strings (exact) and the mixer
// stats (exact). Plus a few C#-only API smoke checks.
using System.Runtime.CompilerServices;
using System.Text.Json;
using BdvEngine.Three;

public static class AnimationTests
{
    private const double DT = 1.0 / 30;
    private const double TOL = 1e-6;
    private static readonly double[] Q45Y = { 0, 0.38268343236, 0, 0.92387953251 };

    [ModuleInitializer]
    internal static void Register()
    {
        foreach (var name in ScenarioNames) KitTests.All.Add(("anim:" + name, () => CheckScenario(name)));
        KitTests.All.Add(("anim:misc-parse", CheckParse));
        KitTests.All.Add(("anim:misc-tracks", CheckTracks));
        KitTests.All.Add(("anim:misc-clips", CheckClips));
        KitTests.All.Add(("anim:misc-interpolants", CheckInterpolants));
        KitTests.All.Add(("anim:api", CheckApi));
    }

    // ── reference ───────────────────────────────────────────────────────────────────────────────

    private static string Here([CallerFilePath] string p = "") => System.IO.Path.GetDirectoryName(p)!;
    private static JsonElement? _ref;
    private static JsonElement Ref => _ref ??= JsonDocument.Parse(File.ReadAllText(System.IO.Path.Combine(Here(), "ref", "anim_reference.json"))).RootElement;

    private static void Fail(string msg) => throw new Exception(msg);

    private static double _maxDiff;
    private static int _compared;

    private static void Near(double a, double b, string what)
    {
        _compared++;
        if (a == b) return;
        if (!double.IsNaN(a) && !double.IsNaN(b)) _maxDiff = System.Math.Max(_maxDiff, System.Math.Abs(a - b));
        if (double.IsNaN(a) || double.IsNaN(b) || System.Math.Abs(a - b) > TOL) Fail($"{what}: C# {a:R} vs three {b:R} (diff {System.Math.Abs(a - b):E2})");
    }

    private static void NearArr(IList<double> a, JsonElement b, string what)
    {
        if (a.Count != b.GetArrayLength()) Fail($"{what}: length C# {a.Count} vs three {b.GetArrayLength()} [{string.Join(",", a)}] vs {b}");
        int i = 0;
        foreach (var e in b.EnumerateArray()) { Near(a[i], e.GetDouble(), $"{what}[{i}]"); i++; }
    }

    private static double[] Nums(JsonElement e) => e.EnumerateArray().Select(x => x.GetDouble()).ToArray();
    private static double[] Arr(TypedArray t) => t.ToDoubleArray();

    // ── rig ─────────────────────────────────────────────────────────────────────────────────────

    private sealed class Rig
    {
        public Group root = null!;
        public Object3D body = null!, arm = null!;
        public Mesh face = null!;
        public Material mat = null!;
    }

    private static Rig MakeRig()
    {
        var root = new Group { name = "root" };
        var body = new Object3D { name = "body" };
        var arm = new Object3D { name = "arm" };
        body.add(arm); root.add(body);
        var geo = new BufferGeometry();
        geo.setAttribute("position", new Float32BufferAttribute(new double[] { 0, 0, 0, 1, 0, 0, 0, 1, 0 }, 3));
        var m1 = new Float32BufferAttribute(new double[] { 0, 0, 0, 0, 0.1, 0, 0, 0, 0 }, 3) { name = "smile" };
        var m2 = new Float32BufferAttribute(new double[] { 0, 0, 0, 0, 0, 0, 0.2, 0, 0 }, 3) { name = "frown" };
        geo.morphAttributes["position"] = new List<BufferAttribute> { m1, m2 };
        var mat = new MeshStandardMaterial();
        mat.color.r = 0.2; mat.color.g = 0.4; mat.color.b = 0.6;
        mat.roughness = 0.5; mat.opacity = 1;
        var face = new Mesh(geo, mat) { name = "face" };
        root.add(face);
        body.position.set(0.5, -0.25, 1);
        body.quaternion.set(0, 0, 0.2588190451, 0.9659258263);
        arm.position.set(0, 1, 0);
        arm.scale.set(1, 2, 1);
        face.morphTargetInfluences![0] = 0.25;
        return new Rig { root = root, body = body, arm = arm, face = face, mat = mat };
    }

    private static List<double> Snapshot(Rig r)
    {
        var v = new List<double>();
        void V3(Vector3 p) { v.Add(p.x); v.Add(p.y); v.Add(p.z); }
        void Q(Quaternion q) { v.Add(q.x); v.Add(q.y); v.Add(q.z); v.Add(q.w); }
        V3(r.root.position);
        V3(r.body.position); Q(r.body.quaternion); V3(r.body.scale);
        V3(r.arm.position); Q(r.arm.quaternion); V3(r.arm.scale);
        v.AddRange(r.face.morphTargetInfluences!);
        v.Add(r.mat.opacity); v.Add(r.mat.color.r); v.Add(r.mat.color.g); v.Add(r.mat.color.b); v.Add(r.mat.roughness);
        v.Add(r.root.visible ? 1 : 0); v.Add(r.body.visible ? 1 : 0); v.Add(r.face.position.x);
        return v;
    }

    private static List<double> ActionState(AnimationMixer mixer, List<AnimationAction> actions)
    {
        var v = new List<double> { mixer.time };
        foreach (var a in actions)
        {
            v.Add(a.time); v.Add(a.getEffectiveWeight()); v.Add(a.getEffectiveTimeScale()); v.Add(a.timeScale);
            v.Add(a.isRunning() ? 1 : 0); v.Add(a.enabled ? 1 : 0); v.Add(a.paused ? 1 : 0); v.Add(a.isScheduled() ? 1 : 0);
        }
        return v;
    }

    private static int[] Stats(AnimationMixer m) => new[]
    {
        m.stats.actions.total, m.stats.actions.inUse, m.stats.bindings.total, m.stats.bindings.inUse,
        m.stats.controlInterpolants.total, m.stats.controlInterpolants.inUse,
    };

    private sealed class Ctx
    {
        public List<AnimationAction> actions = new();
        public Action<int>? before;
        public Func<int, double>? dt;
    }

    private sealed class Record
    {
        public List<List<double>> frames = new(), states = new();
        public List<string> events = new(), strings = new();
        public List<int[]> stats = new();
    }

    private static Record Run(int steps, Func<Rig, AnimationMixer, Ctx> setup)
    {
        var r = MakeRig();
        var mixer = new AnimationMixer(r.root);
        var rec = new Record();
        int frame = 0;
        void OnEvent(Event e) => rec.events.Add($"{frame}:{e.type}:{e.action!.getClip().name}:{JsMath.NumberToString(e.type == "loop" ? e.loopDelta : e.direction)}");
        mixer.addEventListener("loop", OnEvent);
        mixer.addEventListener("finished", OnEvent);
        var ctx = setup(r, mixer);
        for (frame = 0; frame < steps; frame++)
        {
            ctx.before?.Invoke(frame);
            mixer.update(ctx.dt != null ? ctx.dt(frame) : DT);
            rec.frames.Add(Snapshot(r));
            rec.states.Add(ActionState(mixer, ctx.actions));
            rec.strings.Add(r.mat.name + "|" + r.face.name);
            rec.stats.Add(Stats(mixer));
        }
        return rec;
    }

    // ── scenarios (mirror anim_ref.mjs one to one) ──────────────────────────────────────────────

    private static readonly string[] ScenarioNames =
    {
        "linear_vector", "quaternion_slerp", "discrete_smooth", "loop_once", "pingpong", "blend_weights", "crossfade_warp",
        "fade_halt", "additive", "reverse_settime", "morph_material", "subclip_morphseq", "events_bigsteps",
    };

    private static Record RunScenario(string name) => name switch
    {
        "linear_vector" => Run(75, (r, mixer) =>
        {
            var clip = new AnimationClip("lin", -1, new KeyframeTrack[]
            {
                new VectorKeyframeTrack("body.position", new double[] { 0, 0.5, 1.2, 2 }, new double[] { 0, 0, 0, 1, 2, 3, -1, 0.5, 2, 0, 0, 0 }),
                new VectorKeyframeTrack("arm.scale", new double[] { 0, 1, 2 }, new double[] { 1, 1, 1, 2, 0.5, 1.5, 1, 1, 1 }),
                new VectorKeyframeTrack(".position", new double[] { 0, 1.7 }, new double[] { 0, 0, 0, 0.3, 0.2, 0.1 }),
            });
            return new Ctx { actions = { mixer.clipAction(clip).play() } };
        }),

        "quaternion_slerp" => Run(80, (r, mixer) =>
        {
            var clip = new AnimationClip("quat", -1, new KeyframeTrack[]
            {
                new QuaternionKeyframeTrack("arm.quaternion", new double[] { 0, 0.6, 1.2, 1.5, 2.4 },
                    new double[] { 0, 0, 0, 1, 0, 0.38268343236, 0, 0.92387953251, 0.5, 0.5, 0.5, 0.5, -0.5, -0.5, -0.5, -0.5, 0.1, 0.2, 0.3, 0.927361849 }),
                new QuaternionKeyframeTrack("body.quaternion", new double[] { 0, 1, 2 },
                    new double[] { 0, 0, 0, 1, 0, 0, 0.0001, 0.999999995, 0.7071068, 0, 0, -0.7071068 }),
            });
            return new Ctx { actions = { mixer.clipAction(clip).play() } };
        }),

        "discrete_smooth" => Run(90, (r, mixer) =>
        {
            var clipA = new AnimationClip("ds", -1, new KeyframeTrack[]
            {
                new NumberKeyframeTrack("face.morphTargetInfluences[smile]", new double[] { 0, 0.3, 0.9, 1.5 }, new double[] { 0, 1, 0.25, 0.75 }, THREE.InterpolateDiscrete),
                new VectorKeyframeTrack("body.position", new double[] { 0, 0.4, 1.0, 1.7, 2.2 }, new double[] { 0, 0, 0, 1, 2, 0, 2, -1, 1, 0.5, 0.5, 3, 0, 0, 0 }, THREE.InterpolateSmooth),
            });
            var clipB = new AnimationClip("cub", -1, new KeyframeTrack[]
            {
                new VectorKeyframeTrack("arm.position", new double[] { 0, 0.5, 0.8, 1.3 }, new double[] { 0, 0, 0, 1, 1, 1, 0, 2, -1, 3, 0, 0 }, THREE.InterpolateSmooth),
                new NumberKeyframeTrack("face.material.roughness", new double[] { 0, 0.5, 1.3 }, new double[] { 0.2, 0.9, 0.1 }, THREE.InterpolateSmooth),
            });
            var a = mixer.clipAction(clipA).play();
            var b = mixer.clipAction(clipB);
            b.zeroSlopeAtStart = false; b.zeroSlopeAtEnd = false;
            b.setLoop(THREE.LoopRepeat, 2); b.clampWhenFinished = true;
            b.play();
            return new Ctx { actions = { a, b } };
        }),

        "loop_once" => Run(60, (r, mixer) =>
        {
            var c1 = new AnimationClip("once_clamp", -1, new KeyframeTrack[]
            {
                new VectorKeyframeTrack("body.position", new double[] { 0, 0.75, 1.5 }, new double[] { 0, 0, 0, 2, 1, 0, 4, 4, 4 }),
                new NumberKeyframeTrack("face.material.opacity", new double[] { 0, 1.5 }, new double[] { 1, 0.2 }),
            });
            var c2 = new AnimationClip("once_free", -1, new KeyframeTrack[]
            {
                new VectorKeyframeTrack("arm.position", new double[] { 0, 1.0 }, new double[] { 0, 0, 0, -3, 1, 2 }),
                new QuaternionKeyframeTrack("arm.quaternion", new double[] { 0, 1 }, new double[] { 0, 0, 0, 1, 0, 0.7071068, 0, 0.7071068 }),
            });
            var a = mixer.clipAction(c1).setLoop(THREE.LoopOnce); a.clampWhenFinished = true; a.play();
            var b = mixer.clipAction(c2).setLoop(THREE.LoopOnce); b.play();
            return new Ctx { actions = { a, b } };
        }),

        "pingpong" => Run(110, (r, mixer) =>
        {
            var clip = new AnimationClip("pp", -1, new KeyframeTrack[]
            {
                new VectorKeyframeTrack("body.position", new double[] { 0, 0.4, 1 }, new double[] { 0, 0, 0, 1, 3, 0, 2, 0, 1 }),
                new NumberKeyframeTrack("face.morphTargetInfluences[frown]", new double[] { 0, 0.5, 1 }, new double[] { 0, 1, 0.3 }, THREE.InterpolateSmooth),
                new QuaternionKeyframeTrack("body.quaternion", new double[] { 0, 1 }, new double[] { 0, 0, 0, 1, 0, 0, 0.38268343236, 0.92387953251 }),
            });
            var a = mixer.clipAction(clip).setLoop(THREE.LoopPingPong, 3); a.play();
            return new Ctx { actions = { a } };
        }),

        "blend_weights" => Run(65, (r, mixer) =>
        {
            var c1 = new AnimationClip("w1", -1, new KeyframeTrack[]
            {
                new VectorKeyframeTrack("body.position", new double[] { 0, 1, 2 }, new double[] { 0, 0, 0, 4, 0, 0, 0, 0, 0 }),
                new QuaternionKeyframeTrack("body.quaternion", new double[] { 0, 2 }, new double[] { 0, 0, 0, 1, 0, 0.7071068, 0, 0.7071068 }),
                new VectorKeyframeTrack("arm.scale", new double[] { 0, 2 }, new double[] { 1, 1, 1, 3, 3, 3 }),
            });
            var c2 = new AnimationClip("w2", -1, new KeyframeTrack[]
            {
                new VectorKeyframeTrack("body.position", new double[] { 0, 1.5 }, new double[] { 0, 2, 0, 0, -2, 1 }),
                new QuaternionKeyframeTrack("body.quaternion", new double[] { 0, 1.5 }, new double[] { 0, 0, 0, 1, 0.7071068, 0, 0, 0.7071068 }),
                new ColorKeyframeTrack("face.material.color", new double[] { 0, 1.5 }, new double[] { 1, 0, 0, 0, 0, 1 }),
            });
            var a = mixer.clipAction(c1); a.setEffectiveWeight(0.3); a.play();
            var b = mixer.clipAction(c2); b.setEffectiveWeight(0.7); b.play();
            return new Ctx
            {
                actions = { a, b },
                before = f =>
                {
                    if (f == 40) b.setEffectiveWeight(0.2);
                    if (f == 50) a.paused = true;
                },
            };
        }),

        "crossfade_warp" => Run(80, (r, mixer) =>
        {
            var cA = new AnimationClip("walk", -1, new KeyframeTrack[]
            {
                new VectorKeyframeTrack("body.position", new double[] { 0, 0.5, 1 }, new double[] { 0, 0, 0, 0, 1, 0, 0, 0, 0 }),
                new QuaternionKeyframeTrack("arm.quaternion", new double[] { 0, 1 }, new double[] { 0, 0, 0, 1, 0, 0, 0.7071068, 0.7071068 }),
            });
            var cB = new AnimationClip("run", -1, new KeyframeTrack[]
            {
                new VectorKeyframeTrack("body.position", new double[] { 0, 0.8, 1.6 }, new double[] { 0, 0, 0, 2, 2, 0, 0, 0, 0 }),
                new QuaternionKeyframeTrack("arm.quaternion", new double[] { 0, 1.6 }, new double[] { 0, 0, 0, 1, 0.7071068, 0, 0, 0.7071068 }),
                new NumberKeyframeTrack("face.material.opacity", new double[] { 0, 1.6 }, new double[] { 1, 0.4 }),
            });
            var a = mixer.clipAction(cA).play();
            var b = mixer.clipAction(cB);
            return new Ctx
            {
                actions = { a, b },
                before = f =>
                {
                    if (f == 20)
                    {
                        b.enabled = true; b.setEffectiveTimeScale(1); b.setEffectiveWeight(1); b.time = 0; b.play();
                        a.crossFadeTo(b, 0.5, true);
                    }
                },
            };
        }),

        "fade_halt" => Run(85, (r, mixer) =>
        {
            var cA = new AnimationClip("fadey", -1, new KeyframeTrack[]
            {
                new VectorKeyframeTrack("body.position", new double[] { 0, 1, 2 }, new double[] { 0, 0, 0, 1, 1, 1, 0, 0, 0 }),
                new NumberKeyframeTrack("face.morphTargetInfluences[smile]", new double[] { 0, 2 }, new double[] { 0, 1 }),
            });
            var cB = new AnimationClip("halty", -1, new KeyframeTrack[]
            {
                new VectorKeyframeTrack("arm.position", new double[] { 0, 3 }, new double[] { 0, 0, 0, 3, 0, 0 }),
                new VectorKeyframeTrack("arm.scale", new double[] { 0, 1.5, 3 }, new double[] { 1, 1, 1, 2, 2, 2, 1, 1, 1 }),
            });
            var a = mixer.clipAction(cA).play();
            var b = mixer.clipAction(cB).play();
            return new Ctx
            {
                actions = { a, b },
                before = f =>
                {
                    if (f == 10) a.fadeOut(0.6);
                    if (f == 15) b.halt(0.5);
                    if (f == 45) a.reset().fadeIn(0.3);
                    if (f == 50) { b.paused = false; b.warp(0.5, 2, 0.4); }
                    if (f == 70) a.stop();
                },
            };
        }),

        "additive" => Run(70, (r, mixer) =>
        {
            var (bse, add, add2) = AdditiveClips();
            var a = mixer.clipAction(bse).play();
            var b = mixer.clipAction(add); b.setEffectiveWeight(0.6); b.play();
            var c = mixer.clipAction(add2).play();
            return new Ctx { actions = { a, b, c } };
        }),

        "reverse_settime" => Run(70, (r, mixer) =>
        {
            var cR = new AnimationClip("rev", -1, new KeyframeTrack[] { new VectorKeyframeTrack("body.position", new double[] { 0, 0.5, 1.5 }, new double[] { 0, 0, 0, 1, 2, 3, 3, 0, -1 }) });
            var cO = new AnimationClip("revonce", -1, new KeyframeTrack[] { new VectorKeyframeTrack("arm.position", new double[] { 0, 1 }, new double[] { 0, 0, 0, 5, 5, 5 }) });
            var cS = new AnimationClip("sched", -1, new KeyframeTrack[] { new NumberKeyframeTrack("face.material.opacity", new double[] { 0, 1 }, new double[] { 1, 0 }) });
            var a = mixer.clipAction(cR); a.timeScale = -1; a.play();
            var b = mixer.clipAction(cO); b.setLoop(THREE.LoopOnce, 1); b.timeScale = -1; b.clampWhenFinished = true;
            var c = mixer.clipAction(cS); c.startAt(0.5); c.play();
            return new Ctx
            {
                actions = { a, b, c },
                before = f =>
                {
                    if (f == 0) mixer.setTime(1.3);
                    if (f == 5) { b.time = 1; b.play(); }
                    if (f == 30) mixer.timeScale = 0.5;
                    if (f == 45) mixer.timeScale = -1;
                },
            };
        }),

        "morph_material" => Run(70, (r, mixer) =>
        {
            var clip = new AnimationClip("mm", -1, new KeyframeTrack[]
            {
                new NumberKeyframeTrack("face.morphTargetInfluences[smile]", new double[] { 0, 1, 2 }, new double[] { 0, 1, 0 }),
                new NumberKeyframeTrack("face.morphTargetInfluences[1]", new double[] { 0, 2 }, new double[] { 1, 0 }),
                new NumberKeyframeTrack("face.material.opacity", new double[] { 0, 0.5, 2 }, new double[] { 1, 0.3, 0.9 }),
                new ColorKeyframeTrack("face.material.color", new double[] { 0, 1, 2 }, new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1 }),
                new BooleanKeyframeTrack(".visible", new double[] { 0, 0.7, 1.4 }, new[] { true, false, true }),
                new BooleanKeyframeTrack("body.visible", new double[] { 0, 1 }, new[] { false, true }),
                new StringKeyframeTrack("face.material.name", new double[] { 0, 0.5, 1.5 }, new[] { "a", "b", "c" }),
                new NumberKeyframeTrack("face.position[x]", new double[] { 0, 2 }, new double[] { 0, 4 }),
                new NumberKeyframeTrack("arm.quaternion[y]", new double[] { 0, 2 }, new double[] { 0, 0.5 }),
                new NumberKeyframeTrack("nobody.position[x]", new double[] { 0, 1 }, new double[] { 0, 1 }), // unresolvable: warned & skipped
            });
            return new Ctx { actions = { mixer.clipAction(clip).play() } };
        }),

        "subclip_morphseq" => Run(70, (r, mixer) =>
        {
            var sub = AnimationUtils.subclip(BigClip(), "sub", 10, 40, 30);
            var seq = AnimationClip.CreateFromMorphTargetSequence("seq", new[] { "smile", "frown" }, 10, false);
            var a = mixer.clipAction(sub).play();
            var b = mixer.clipAction(seq, r.face).play();
            return new Ctx { actions = { a, b } };
        }),

        "events_bigsteps" => Run(26, (r, mixer) =>
        {
            var clip = new AnimationClip("ev", 0.5, new KeyframeTrack[]
            {
                new VectorKeyframeTrack("body.position", new double[] { 0, 0.5 }, new double[] { 0, 0, 0, 1, 1, 1 }),
                new NumberKeyframeTrack("face.morphTargetInfluences", new double[] { 0, 0.5 }, new double[] { 0, 1, 1, 0 }),
            });
            var clip2 = new AnimationClip("ev2", -1, new KeyframeTrack[] { new VectorKeyframeTrack("arm.position", new double[] { 0, 0.4 }, new double[] { 0, 0, 0, 0, 2, 0 }) });
            var ctx = new Ctx { dt = f => 0.37 + (f % 3) * 0.21 };
            var a = mixer.clipAction(clip).setLoop(THREE.LoopRepeat, 5); a.play(); ctx.actions.Add(a);
            var b = mixer.clipAction(clip2).setLoop(THREE.LoopPingPong, 4); b.play(); ctx.actions.Add(b);
            ctx.before = f =>
            {
                if (f == 6) a.timeScale = -1;
                if (f == 12) mixer.stopAllAction();
                if (f == 14) mixer.uncacheClip(clip);
                if (f == 15)
                {
                    var c = mixer.clipAction(clip).setLoop(THREE.LoopPingPong, 3); c.play(); ctx.actions.Add(c);
                    b.play();
                }
                if (f == 20) mixer.uncacheRoot(r.root);
                if (f == 21) { var d = mixer.clipAction(clip2); d.play(); ctx.actions.Add(d); }
            };
            return ctx;
        }),

        _ => throw new Exception("unknown scenario " + name),
    };

    private static (AnimationClip bse, AnimationClip add, AnimationClip add2) AdditiveClips()
    {
        var bse = new AnimationClip("base", -1, new KeyframeTrack[]
        {
            new VectorKeyframeTrack("body.position", new double[] { 0, 1, 2 }, new double[] { 0, 0, 0, 1, 0, 0, 0, 0, 0 }),
            new QuaternionKeyframeTrack("body.quaternion", new double[] { 0, 2 }, new double[] { 0, 0, 0, 1, Q45Y[0], Q45Y[1], Q45Y[2], Q45Y[3] }),
            new VectorKeyframeTrack("arm.scale", new double[] { 0, 2 }, new double[] { 1, 1, 1, 1.5, 1.5, 1.5 }),
        });
        var add = new AnimationClip("add", -1, new KeyframeTrack[]
        {
            new VectorKeyframeTrack("body.position", new double[] { 0, 0.25, 0.5, 1 }, new double[] { 0, 0, 0, 0, 1, 0, 0, 0.5, 0.5, 0, 0, 0 }),
            new QuaternionKeyframeTrack("body.quaternion", new double[] { 0, 0.5, 1 }, new double[] { 0, 0, 0, 1, 0.25881905, 0, 0, 0.96592583, 0, 0, 0, 1 }),
            new NumberKeyframeTrack("face.morphTargetInfluences[frown]", new double[] { 0, 0.5, 1 }, new double[] { 0.1, 0.8, 0.1 }),
            new BooleanKeyframeTrack("body.visible", new double[] { 0, 0.5 }, new[] { true, false }),
        });
        AnimationUtils.makeClipAdditive(add, 5);
        var add2 = AnimationUtils.makeClipAdditive(new AnimationClip("add2", -1, new KeyframeTrack[]
        {
            new VectorKeyframeTrack("arm.scale", new double[] { 0, 1 }, new double[] { 1, 1, 1, 2, 1, 1 }),
        }), 0, bse);
        return (bse, add, add2);
    }

    private static AnimationClip BigClip()
    {
        var times = new List<double>();
        var vals = new List<double>();
        for (int i = 0; i < 60; i++)
        {
            times.Add(i / 30.0);
            vals.Add((i % 7) * 0.25); vals.Add(i * 0.05); vals.Add(((i * 13) % 11) / 10.0);
        }
        return new AnimationClip("big", -1, new KeyframeTrack[]
        {
            new VectorKeyframeTrack("body.position", times, vals),
            new NumberKeyframeTrack("arm.position[y]", new double[] { 0, 0.2, 1.9 }, new double[] { 0, 3, -1 }),
        });
    }

    private static void CheckScenario(string name)
    {
        _maxDiff = 0; _compared = 0;
        var rec = RunScenario(name);
        var exp = Ref.GetProperty("scenarios").GetProperty(name);
        var frames = exp.GetProperty("frames");
        if (frames.GetArrayLength() != rec.frames.Count) Fail($"frame count {rec.frames.Count} vs {frames.GetArrayLength()}");
        int f = 0;
        foreach (var fr in frames.EnumerateArray()) { NearArr(rec.frames[f], fr, $"{name} frame {f} value"); f++; }
        f = 0;
        foreach (var st in exp.GetProperty("states").EnumerateArray()) { NearArr(rec.states[f], st, $"{name} frame {f} action-state"); f++; }
        f = 0;
        foreach (var s in exp.GetProperty("strings").EnumerateArray()) { if (s.GetString() != rec.strings[f]) Fail($"{name} frame {f} strings '{rec.strings[f]}' vs '{s.GetString()}'"); f++; }
        f = 0;
        foreach (var s in exp.GetProperty("stats").EnumerateArray())
        {
            var e = s.EnumerateArray().Select(x => x.GetInt32()).ToArray();
            if (!e.SequenceEqual(rec.stats[f])) Fail($"{name} frame {f} stats [{string.Join(",", rec.stats[f])}] vs [{string.Join(",", e)}]");
            f++;
        }
        var evs = exp.GetProperty("events").EnumerateArray().Select(x => x.GetString()!).ToList();
        if (!evs.SequenceEqual(rec.events)) Fail($"{name} events\n  C#:    {string.Join(" ", rec.events)}\n  three: {string.Join(" ", evs)}");
        Console.WriteLine($"     {name}: {rec.frames.Count} frames, {_compared} values within 1e-6 (max diff {_maxDiff:E1}), {rec.events.Count} events exact");
    }

    // ── misc ────────────────────────────────────────────────────────────────────────────────────

    private static readonly string[] TrackNames =
    {
        "body.position", ".position", "face.morphTargetInfluences[smile]", "face.material.opacity", "face.materials[1].opacity",
        "mesh.bones[hand].quaternion", ".position[x]", "dir/sub:node.position", "Armature.Bone.001.quaternion", "uuid-1234.scale",
        "a.map.offset", "face.material[0].color", ".morphTargetInfluences[0]",
    };

    private static void CheckParse()
    {
        var exp = Ref.GetProperty("misc").GetProperty("parse").EnumerateArray().ToList();
        for (int i = 0; i < TrackNames.Length; i++)
        {
            var p = PropertyBinding.parseTrackName(TrackNames[i]);
            var got = new[] { p.nodeName, p.objectName, p.objectIndex, p.propertyName, p.propertyIndex };
            var e = exp[i].EnumerateArray().Select(x => x.ValueKind == JsonValueKind.Null ? null : x.GetString()).ToArray();
            if (!got.SequenceEqual(e)) Fail($"parse '{TrackNames[i]}': [{string.Join(",", got)}] vs [{string.Join(",", e)}]");
        }
        var san = PropertyBinding.sanitizeNodeName("my node.name[0]:x/y");
        if (san != Ref.GetProperty("misc").GetProperty("sanitize").GetString()) Fail("sanitizeNodeName: " + san);
    }

    private static void CheckTracks()
    {
        var exp = Ref.GetProperty("misc").GetProperty("tracks");
        var t = new NumberKeyframeTrack("x", new double[] { 0, 1, 2, 3, 4, 5, 6 }, new double[] { 0, 0, 0, 1, 1, 1, 1 });
        t.optimize();
        var t2 = new VectorKeyframeTrack("v", new double[] { 0, 1, 2, 3, 4 }, new double[] { 0, 0, 0, 1, 1, 1, 2, 2, 2, 3, 3, 3, 4, 4, 4 }).trim(1.5, 3.5);
        var t3 = new NumberKeyframeTrack("bad", new double[] { 0, 2, 1 }, new double[] { 0, 1, 2 });
        var t4 = new BooleanKeyframeTrack("b", new double[] { 0, 1, 2, 3 }, new[] { true, true, false, false }).optimize();
        var t5 = new NumberKeyframeTrack("s", new double[] { 0, 1, 1, 2, 3 }, new double[] { 0, 1, 1, 1, 0 }, THREE.InterpolateSmooth).optimize();
        var t6 = new NumberKeyframeTrack("sh", new double[] { 0, 1, 2 }, new double[] { 5, 6, 7 }).shift(0.25).scale(2);

        NearArr(Arr(t.times), exp.GetProperty("optimize")[0], "optimize.times");
        NearArr(Arr(t.values), exp.GetProperty("optimize")[1], "optimize.values");
        NearArr(Arr(t2.times), exp.GetProperty("trim")[0], "trim.times");
        NearArr(Arr(t2.values), exp.GetProperty("trim")[1], "trim.values");
        if (t3.validate() != exp.GetProperty("validateBad").GetBoolean()) Fail("validate(bad)");
        if (t.validate() != exp.GetProperty("validateGood").GetBoolean()) Fail("validate(good)");
        NearArr(Arr(t4.times), exp.GetProperty("optimizeBool")[0], "optimizeBool.times");
        NearArr(((JsArray)t4.values).items.Select(b => (bool)b! ? 1.0 : 0.0).ToList(), exp.GetProperty("optimizeBool")[1], "optimizeBool.values");
        NearArr(Arr(t5.times), exp.GetProperty("optimizeSmooth")[0], "optimizeSmooth.times");
        NearArr(Arr(t5.values), exp.GetProperty("optimizeSmooth")[1], "optimizeSmooth.values");
        NearArr(Arr(t6.times), exp.GetProperty("shiftScale")[0], "shiftScale");
        var interp = new double[]
        {
            t.getInterpolation()!.Value, t4.getInterpolation()!.Value, t5.getInterpolation()!.Value,
            new BooleanKeyframeTrack("b2", new double[] { 0 }, new[] { true }).setInterpolation(THREE.InterpolateLinear).getInterpolation()!.Value,
            new QuaternionKeyframeTrack("q", new double[] { 0 }, new double[] { 0, 0, 0, 1 }, THREE.InterpolateSmooth).getInterpolation()!.Value,
        };
        NearArr(interp, exp.GetProperty("interp"), "getInterpolation");

        var order = AnimationUtils.getKeyframeOrder(new List<double> { 3, 1, 2, 1, 0 });
        NearArr(order.Select(i => (double)i).ToList(), Ref.GetProperty("misc").GetProperty("order"), "getKeyframeOrder");
        var sorted = AnimationUtils.sortedArray(new double[] { 30, 31, 10, 11, 20, 21, 12, 13, 0, 1 }, 2, order);
        NearArr(sorted, Ref.GetProperty("misc").GetProperty("sorted"), "sortedArray");
    }

    private static void CheckClips()
    {
        var misc = Ref.GetProperty("misc");
        var clips = AnimationClip.CreateClipsFromMorphTargetSequences(new[] { "walk_001", "walk_002", "run1", "run2", "idle", "7", "walk_003" }, 12, false);
        var exp = misc.GetProperty("morphClips").EnumerateArray().ToList();
        if (clips.Count != exp.Count) Fail($"CreateClipsFromMorphTargetSequences: {clips.Count} clips vs {exp.Count}");
        for (int i = 0; i < clips.Count; i++)
        {
            var c = clips[i];
            if (c.name != exp[i][0].GetString()) Fail($"morph clip {i} name '{c.name}' vs '{exp[i][0].GetString()}'");
            Near(c.duration, exp[i][1].GetDouble(), $"morph clip {c.name} duration");
            string desc = string.Join(";", c.tracks.Select(tr => tr.name + ":" + string.Join(",", Arr(tr.times).Select(JsMath.NumberToString)) + ":" + string.Join(",", Arr(tr.values).Select(JsMath.NumberToString))));
            if (desc != exp[i][2].GetString()) Fail($"morph clip {c.name} tracks\n  C#:    {desc}\n  three: {exp[i][2].GetString()}");
        }

        var (_, add, add2) = AdditiveClips();
        var ea = misc.GetProperty("additive").EnumerateArray().ToList();
        for (int i = 0; i < 3; i++) NearArr(Arr(add.tracks[i].values), ea[i], $"makeClipAdditive track {add.tracks[i].name}");
        NearArr(Arr(add2.tracks[0].values), ea[3], "makeClipAdditive(referenceClip)");
        NearArr(new double[] { add.blendMode, add2.blendMode }, ea[4], "additive blendMode");

        var sub = AnimationUtils.subclip(BigClip(), "sub", 10, 40, 30);
        var es = misc.GetProperty("subclip").EnumerateArray().ToList();
        Near(sub.duration, es[0].GetDouble(), "subclip duration");
        if (sub.tracks.Count != es.Count - 1) Fail($"subclip tracks {sub.tracks.Count} vs {es.Count - 1}");
        for (int i = 0; i < sub.tracks.Count; i++) NearArr(Arr(sub.tracks[i].times).Concat(Arr(sub.tracks[i].values)).ToList(), es[i + 1], $"subclip track {i}");

        var seq = AnimationClip.CreateFromMorphTargetSequence("seq", new[] { "smile", "frown", "x" }, 10, true);
        var eq = misc.GetProperty("seq").EnumerateArray().ToList();
        Near(seq.duration, eq[0].GetDouble(), "seq duration");
        for (int i = 0; i < seq.tracks.Count; i++) NearArr(Arr(seq.tracks[i].times).Concat(Arr(seq.tracks[i].values)).ToList(), eq[i + 1], $"seq track {i}");
    }

    private static void CheckInterpolants()
    {
        var exp = Ref.GetProperty("misc").GetProperty("interpolants");
        double[] ts = { -1, 0, 0.5, 3.2, 3.3, 6.9, 7, 8, 2.5, 0.1, -0.5, 4.4, 4.4, 1, 5.99, 0, 7.5, 3, 6.2, 1.1, 0.95, 5 };
        var times = new Float32Array(new double[] { 0, 1, 2, 3, 4, 5, 6, 7 });
        var vals = new Float32Array(new double[] { 0, 1, 4, 9, 16, 25, 36, 49 });
        var vals2 = new Float32Array(new double[] { 0, 1, 1, 0, 2, -1, 3, 3, 1, 0.5, 0, 0, -2, 1, 4, 4 });
        List<double> EvalAll(Interpolant ip) => ts.SelectMany(t => Arr(ip.evaluate(t))).ToList();

        NearArr(EvalAll(new LinearInterpolant(times, vals, 1)), exp.GetProperty("linear"), "LinearInterpolant");
        NearArr(EvalAll(new DiscreteInterpolant(times, vals2, 2)), exp.GetProperty("discrete"), "DiscreteInterpolant");
        int[] endings = { THREE.ZeroCurvatureEnding, THREE.ZeroSlopeEnding, THREE.WrapAroundEnding };
        var cubic = exp.GetProperty("cubic").EnumerateArray().ToList();
        int k = 0;
        foreach (var s in endings)
            foreach (var e in endings)
            {
                var c = new CubicInterpolant(times, vals2, 2) { settings = new InterpolantSettings { endingStart = s, endingEnd = e } };
                NearArr(EvalAll(c), cubic[k], $"CubicInterpolant({s},{e})");
                k++;
            }
        var qv = new Float32Array(new double[] { 0, 0, 0, 1, 0, 0.38268343236, 0, 0.92387953251, 0.5, 0.5, 0.5, 0.5, -0.5, -0.5, -0.5, -0.5, 0, 0, 0, 1, 0.7071068, 0, 0, 0.7071068, 0, 1, 0, 0, 0, 0, 0, 1 });
        NearArr(EvalAll(new QuaternionLinearInterpolant(times, qv, 4)), exp.GetProperty("quat"), "QuaternionLinearInterpolant");

        var bt = new NumberKeyframeTrack("bz", new double[] { 0, 1, 2 }, new double[] { 0, 1, 0 });
        bt.settings = new KeyframeTrackSettings
        {
            inTangents = new Float32Array(new double[] { -0.3, 0, 0.7, 1.2, 1.6, 0.4 }),
            outTangents = new Float32Array(new double[] { 0.3, 0.5, 1.4, 0.8, 2.3, 0 }),
        };
        bt.setInterpolation(THREE.InterpolateBezier);
        double[] bts = { 0, 0.1, 0.25, 0.5, 0.75, 0.9, 1, 1.2, 1.5, 1.8, 2, 2.5 };
        var bi = bt.createInterpolant();
        NearArr(bts.SelectMany(t => Arr(bi.evaluate(t))).ToList(), exp.GetProperty("bezier"), "BezierInterpolant");
        var bi2 = new NumberKeyframeTrack("bz2", new double[] { 0, 1, 2 }, new double[] { 0, 1, 0 }, THREE.InterpolateBezier).createInterpolant();
        NearArr(bts.SelectMany(t => Arr(bi2.evaluate(t))).ToList(), exp.GetProperty("bezierNoTangents"), "BezierInterpolant (no tangents)");
    }

    // ── C#-only API smoke checks ────────────────────────────────────────────────────────────────

    private static void CheckApi()
    {
        var r = MakeRig();
        // constructor argument shapes
        var tA = new VectorKeyframeTrack(".position", [0, 1], [0, 0, 0, 1, 1, 1]);
        var tB = new NumberKeyframeTrack(".x", new float[] { 0, 1 }, new List<double> { 2, 3 });
        var tC = new NumberKeyframeTrack(".y", Enumerable.Range(0, 3).Select(i => i * 0.5), Enumerable.Repeat(1.0, 3));
        var tD = new NumberKeyframeTrack(".z", new Float32Array(new double[] { 0, 1 }), new int[] { 4, 5 });
        var tE = new StringKeyframeTrack(".name", new double[] { 0 }, new object?[] { "n" });
        if (tA.getValueSize() != 3 || tB.values[1] != 3 || tC.times.length != 3 || tD.values[0] != 4 || ((JsArray)tE.values).items[0] as string != "n") Fail("ctor shapes");
        var f32 = new Float32Array(new double[] { 0, 1 });
        if (!ReferenceEquals(new NumberKeyframeTrack(".w", f32, f32).times, f32)) Fail("convertArray must not copy an array of the right type");

        // clip lookup / action caching
        var clip = new AnimationClip("named", -1, new KeyframeTrack[] { new VectorKeyframeTrack("body.position", new double[] { 0, 1 }, new double[] { 0, 0, 0, 1, 1, 1 }) });
        r.root.animations.Add(clip);
        var mixer = new AnimationMixer(r.root);
        var a1 = mixer.clipAction("named")!;
        if (!ReferenceEquals(a1, mixer.clipAction(clip)) || !ReferenceEquals(a1, mixer.existingAction("named"))) Fail("clipAction caching");
        if (mixer.clipAction("missing") != null) Fail("clipAction(unknown name) must be null");
        var aAdd = mixer.clipAction(clip, null, THREE.AdditiveAnimationBlendMode);
        if (ReferenceEquals(a1, aAdd) || aAdd.blendMode != THREE.AdditiveAnimationBlendMode) Fail("clipAction(blendMode) must create a new action");
        if (!ReferenceEquals(AnimationClip.findByName(r.root, "named"), clip)) Fail("findByName");
        if (a1.getRoot() != r.root || a1.getMixer() != mixer || a1.getClip() != clip) Fail("accessors");
        a1.play();
        mixer.update(0.5);
        Near(r.body.position.x, 0.5, "played value");
        if (!r.body.matrixWorldNeedsUpdate) Fail("Object3D binding must set matrixWorldNeedsUpdate");
        a1.stop();
        Near(r.body.position.x, 0.5, "stop restores the original state (body.position.x = 0.5)");
        Near(r.body.position.z, 1, "stop restores the original state (body.position.z = 1)");
        mixer.uncacheClip(clip);
        if (mixer.stats.actions.total != 0 || mixer.stats.bindings.total != 0) Fail($"uncacheClip leaves {mixer.stats.actions.total} actions / {mixer.stats.bindings.total} bindings");

        // findNode by uuid, root aliases, material version bump, unresolvable bindings
        if (PropertyBinding.findNode(r.root, r.arm.uuid) != r.arm || PropertyBinding.findNode(r.root, ".") != r.root || PropertyBinding.findNode(r.root, "root") != r.root) Fail("findNode");
        int v0 = r.mat.version;
        var pb = new PropertyBinding(r.root, "face.material.emissiveIntensity");
        var buf = new Float64Array(new double[] { 3 });
        pb.setValue(buf, 0);
        Near(r.mat.emissiveIntensity, 3, "material scalar binding");
        if (r.mat.version == v0) Fail("material binding must set needsUpdate");
        var pe = new PropertyBinding(r.root, "body.rotation");
        pe.setValue(new Float64Array(new double[] { 0, 0, System.Math.PI / 2 }), 0);
        Near(r.body.quaternion.z, System.Math.Sqrt(0.5), "Euler binding updates the quaternion");
        var pm = new PropertyBinding(r.root, "face.material.emissive");
        pm.setValue(new Float64Array(new double[] { 0.1, 0.2, 0.3 }), 0);
        Near(r.mat.emissive.g, 0.2, "material Color binding");
        var pr = new PropertyBinding(r.root, "face.material.metalness"); // reflection-free fast path
        pr.setValue(new Float64Array(new double[] { 0.75 }), 0);
        Near(r.mat.metalness, 0.75, "metalness");
        var pf = new PropertyBinding(r.root, "face.material.envMapIntensity"); // reflection fallback
        pf.setValue(new Float64Array(new double[] { 2.5 }), 0);
        Near(r.mat.envMapIntensity, 2.5, "reflection fallback");
        var pw = new PropertyBinding(r.root, "face.material.wireframe"); // bool via reflection
        pw.setValue(new JsArray(new object?[] { true }), 0);
        if (!r.mat.wireframe) Fail("bool reflection binding");
        foreach (var bad in new[] { "ghost.position", "face.nonexistent", "body.bones[x].position", "face.morphTargetInfluences[nope]", "face.geometry.boundingSphere" })
        {
            var b = new PropertyBinding(r.root, bad);
            var tmp = new Float64Array(16);
            b.getValue(tmp, 0); b.setValue(tmp, 0); // must not throw
        }

        // skeleton bones (findNode via root.skeleton, 'bones[name]' object binding), multi-material 'material[i]'
        var hand = new Bone { name = "hand" };
        var hip = new Bone { name = "hip" };
        hip.add(hand);
        var skinned = new SkinnedMesh(new BufferGeometry(), new Material[] { new MeshBasicMaterial(), new MeshBasicMaterial() }[0]) { name = "skin" };
        skinned.skeleton = new Skeleton(new[] { hip, hand });
        if (PropertyBinding.findNode(skinned, "hand") != hand) Fail("findNode via skeleton");
        new PropertyBinding(skinned, ".bones[hand].position").setValue(new Float64Array(new double[] { 1, 2, 3 }), 0);
        new PropertyBinding(skinned, "hand.quaternion").setValue(new Float64Array(new double[] { 0, 1, 0, 0 }), 0);
        if (hand.position.y != 2 || hand.quaternion.y != 1 || !hand.matrixWorldNeedsUpdate) Fail("bone bindings");
        var multi = new Mesh(new BufferGeometry(), new Material[] { new MeshBasicMaterial(), new MeshBasicMaterial() }) { name = "multi" };
        var grp = new Group(); grp.add(multi);
        new PropertyBinding(grp, "multi.material[1].opacity").setValue(new Float64Array(new double[] { 0.25 }), 0);
        new PropertyBinding(grp, "multi.materials[0].opacity").setValue(new Float64Array(new double[] { 0.5 }), 0);
        if (multi.materials![1].opacity != 0.25 || multi.materials[0].opacity != 0.5) Fail("multi-material bindings");

        // clip-level utilities
        var oc = new AnimationClip("o", 1, new KeyframeTrack[] { new NumberKeyframeTrack(".x", new double[] { -1, 0, 0.5, 1, 2 }, new double[] { 0, 0, 0, 1, 1 }) });
        if (!oc.validate()) Fail("clip.validate");
        oc.trim().optimize();
        if (string.Join(",", Arr(oc.tracks[0].times)) != "0,0.5,1" || oc.resetDuration().duration != 1) Fail("clip trim/optimize: " + string.Join(",", Arr(oc.tracks[0].times)));

        // clone independence
        var c2 = clip.clone();
        c2.tracks[0].values[0] = 42;
        if (clip.tracks[0].values[0] == 42 || c2.uuid == clip.uuid) Fail("clone must copy the tracks / get a new uuid");
        if (c2.tracks[0].createInterpolant().sampleValues != c2.tracks[0].values) Fail("cloned factory must sample the clone");
    }
}
