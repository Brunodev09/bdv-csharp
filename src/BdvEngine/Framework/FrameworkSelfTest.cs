using System.Numerics;

namespace BdvEngine;

/// <summary>
/// <c>--selftest framework</c> (any <see cref="BdvGame.Run"/> game; the gate tools/check_framework.cs): the scene
/// framework's own checks. Part one runs headless on a bare <see cref="World"/>: lifecycle order, Start / Launch /
/// Stop / Pause / Resume / Switch, the cleanup a stop does, events, timers, tweens, the fluent <see cref="SimObject"/>
/// API and behaviours ticking. Part two (FrameworkSelfTest.Live.cs) runs real frames in a window. Prints one PASS or
/// FAIL line per check and returns the exit code (0 when all pass).
/// </summary>
internal static partial class FrameworkSelfTest
{
    private static int _passed;
    private static int _failed;

    internal static bool Requested(string[] args)
    {
        int at = Array.IndexOf(args, "--selftest");
        return at >= 0 && at + 1 < args.Length && args[at + 1] == "framework";
    }

    internal static int Run()
    {
        _passed = 0;
        _failed = 0;
        RunHeadless();
        bool headlessOnly = LiveHostingArgs().Contains("--headless");
        if (!headlessOnly)
            RunLive();
        Console.WriteLine($"framework selftest: {_passed}/{_passed + _failed} passed");
        return _failed == 0 ? 0 : 1;
    }

    private static string[] LiveHostingArgs() => Dev.LiveHosting.CommandLineArgs();

    private static void Check(string name, bool ok, string detail = "")
    {
        if (ok)
            _passed++;
        else
            _failed++;
        string suffix = ok || detail.Length == 0 ? "" : ": " + detail;
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}{suffix}");
    }

    private static void RunHeadless()
    {
        var world = new World();
        var scenes = new SceneManager(world);
        Probe.Log.Clear();

        scenes.Start<ProbeScene>("hello");
        var probe = scenes.Get<ProbeScene>();
        Check("lifecycle order", Probe.Log.SequenceEqual(new[] { "init:hello", "preload", "create" }),
            string.Join(",", Probe.Log));
        Check("started scene is active", probe.State == SceneState.Active && probe.SceneKey == nameof(ProbeScene));
        Check("scene root is under the world root", probe.Root.Parent == world.Scene.Root);
        scenes.SetViewport(1280, 720);
        bool seesViewport = probe.ViewportWidth == 1280 && probe.ViewportHeight == 720;
        Check("a scene sees the viewport size", seesViewport, $"{probe.ViewportWidth}x{probe.ViewportHeight}");

        CheckFluentApi(probe);
        CheckBehaviourTicks(world, scenes, probe);
        CheckTimersAndTweens(world, scenes, probe);
        CheckEvents(scenes);
        CheckStacking(world, scenes);
        CheckSelfStopInUpdate(world, scenes);
        CheckShutdownHygiene(world, scenes);
    }

    private static void CheckFluentApi(ProbeScene probe)
    {
        var pivot = probe.Add.Container("pivot").At(1, 2, 3).Rotate(0, 1, 0).Scale(2).OnLayer(4);
        var lamp = probe.Add.Light(LightType.Point, Color.Orange, intensity: 3f, range: 9f)
            .Named("lamp").AttachTo(pivot).At(0, 2.5f, -1.8f).SetVisible(false);
        bool placed = pivot.Transform.Position == new Vector3(1, 2, 3)
            && pivot.Transform.Rotation == new Vector3(0, 1, 0)
            && pivot.Transform.Scale == new Vector3(2)
            && pivot.Layers == 4;
        Check("fluent At / Rotate / Scale / OnLayer", placed);
        var light = lamp.GetComponent<LightComponent>();
        bool lampOk = lamp.Parent == pivot && lamp.Name == "lamp" && !lamp.Visible
            && light is { Type: LightType.Point, Intensity: 3f, Range: 9f };
        Check("Add.Light + AttachTo / Named / SetVisible", lampOk);
        Check("Add.* puts objects under the scene root", pivot.Parent == probe.Root);
        var tagged = probe.Add.Container().WithComponent(new ParticleComponent(new ParticleConfig()));
        Check("WithComponent", tagged.GetComponent<ParticleComponent>() != null);
    }

    private static void CheckBehaviourTicks(World world, SceneManager scenes, ProbeScene probe)
    {
        var counter = new CountingBehavior();
        probe.Add.Container("ticker").WithBehavior(counter);
        Step(world, scenes, frames: 3);
        Check("behaviours tick with the scene graph", counter.Ticks == 3, $"ticks={counter.Ticks}");
        Check("scene Update runs every frame", probe.Updates == 3, $"updates={probe.Updates}");

        scenes.Pause<ProbeScene>();
        Step(world, scenes, frames: 2);
        bool frozen = probe.State == SceneState.Paused && counter.Ticks == 3 && probe.Updates == 3;
        Check("pause freezes Update and object ticks", frozen, $"ticks={counter.Ticks} updates={probe.Updates}");
        scenes.Resume<ProbeScene>();
        Step(world, scenes, frames: 1);
        Check("resume runs them again", counter.Ticks == 4 && probe.Updates == 4 && probe.Resumed == 1);
    }

    private static void CheckTimersAndTweens(World world, SceneManager scenes, ProbeScene probe)
    {
        int once = 0;
        int thrice = 0;
        int frames = 0;
        probe.Timers.After(0.25f, () => once++);
        probe.Timers.Every(0.1f, () => thrice++, count: 3);
        var perFrame = probe.Timers.EveryFrame(_ => frames++);
        var box = probe.Add.Container("tweened");
        probe.Tweens.MoveTo(box, new Vector3(10, 0, 0), 0.5f);
        Step(world, scenes, frames: 10, dt: 0.1f);
        Check("Timers.After fires once", once == 1, $"once={once}");
        Check("Timers.Every fires count times", thrice == 3, $"thrice={thrice}");
        Check("Timers.EveryFrame runs each frame", frames == 10, $"frames={frames}");
        Check("Tweens.MoveTo arrives", Vector3.Distance(box.Transform.Position, new Vector3(10, 0, 0)) < 1e-4f,
            box.Transform.Position.ToString());

        scenes.Pause<ProbeScene>();
        Step(world, scenes, frames: 5, dt: 0.1f);
        Check("timers wait while paused", frames == 10, $"frames={frames}");
        scenes.Resume<ProbeScene>();
        perFrame.Cancel();

        var punched = probe.Add.Container("punched").Scale(2);
        probe.Tweens.PunchScale(punched, 1.5f, 0.2f);
        Step(world, scenes, frames: 1, dt: 0.1f);
        probe.Tweens.PunchScale(punched, 1.5f, 0.2f);
        Step(world, scenes, frames: 4, dt: 0.1f);
        Check("PunchScale returns to the scale at rest", punched.Transform.Scale == new Vector3(2),
            punched.Transform.Scale.ToString());
    }

    private static void CheckEvents(SceneManager scenes)
    {
        scenes.Launch<OverlayScene>();
        var probe = scenes.Get<ProbeScene>();
        var overlay = scenes.Get<OverlayScene>();
        var heard = new List<string>();
        overlay.Events.On<string>("chat", text => heard.Add("on:" + text));
        overlay.Events.Once<string>("chat", text => heard.Add("once:" + text));
        overlay.Events.On<Vector3>(hit => heard.Add("typed:" + hit.X));
        probe.Events.Emit("chat", "a");
        probe.Events.Emit("chat", "b");
        probe.Events.Emit(new Vector3(7, 0, 0));
        probe.Events.Emit("chat", 42);
        var expected = new[] { "on:a", "once:a", "on:b", "typed:7" };
        Check("events: On, Once, typed, payload type filter", heard.SequenceEqual(expected), string.Join(",", heard));
    }

    private static void CheckStacking(World world, SceneManager scenes)
    {
        var order = string.Join(",", scenes.Running.Select(scene => scene.SceneKey));
        Check("Launch stacks on top", order == "ProbeScene,OverlayScene", order);

        var overlay = scenes.Get<OverlayScene>();
        overlay.CapturesInput = true;
        Step(world, scenes, frames: 1);
        var probe = scenes.Get<ProbeScene>();
        bool onlyBelowBlocked = probe.Input.KeyboardBlocked && !overlay.Input.KeyboardBlocked;
        Check("a capturing scene blocks the input below", onlyBelowBlocked);
        overlay.CapturesInput = false;

        Probe.Log.Clear();
        scenes.Switch<SideScene>();
        var side = scenes.Get<SideScene>();
        bool switched = overlay.State == SceneState.Sleeping && !overlay.Root.Visible
            && side.State == SceneState.Active;
        Check("Switch sleeps the caller and starts the target", switched, $"{overlay.State} {side.State}");
        scenes.Switch<OverlayScene>();
        bool woke = overlay.State == SceneState.Active && overlay.Root.Visible && side.State == SceneState.Sleeping
            && overlay.Creates == 1;
        Check("Switch back wakes it without Create", woke, $"{overlay.State} creates={overlay.Creates}");
        CheckSceneControl(scenes, probe, overlay, side);
        scenes.Stop<SideScene>();
        scenes.Stop<OverlayScene>();
    }

    // A DOM button's click handler runs outside every scene callback: a scene's own Scenes must still act for it.
    private static void CheckSceneControl(SceneManager scenes, ProbeScene probe, OverlayScene overlay, SideScene side)
    {
        probe.Scenes.Switch<SideScene>("from probe");
        bool boundToCaller = probe.State == SceneState.Sleeping && overlay.State == SceneState.Active
            && side.State == SceneState.Active;
        Check("a scene's Scenes acts for it outside its callbacks", boundToCaller,
            $"probe {probe.State}, overlay {overlay.State}, side {side.State}");
        Check("Switch hands its data to the woken scene's OnWake", Equals(side.WokenWith, "from probe"),
            $"{side.WokenWith}");

        side.Scenes.Switch<ProbeScene>("back");
        bool switchedBack = probe.State == SceneState.Active && side.State == SceneState.Sleeping
            && Equals(probe.WokenWith, "back");
        Check("and back, with its own data", switchedBack, $"probe {probe.State} {probe.WokenWith}");

        int sleepsBefore = overlay.Sleeps;
        int wakesBefore = overlay.Wakes;
        scenes.Sleep<OverlayScene>();
        bool asleep = overlay.State == SceneState.Sleeping && !overlay.Root.Visible
            && overlay.Sleeps == sleepsBefore + 1;
        scenes.Wake<OverlayScene>();
        bool awake = overlay.State == SceneState.Active && overlay.Root.Visible && overlay.Wakes == wakesBefore + 1;
        Check("Sleep and Wake by type (OnSleep, OnWake)", asleep && awake,
            $"{overlay.State} sleeps={overlay.Sleeps - sleepsBefore} wakes={overlay.Wakes - wakesBefore}");
    }

    private static void CheckSelfStopInUpdate(World world, SceneManager scenes)
    {
        scenes.Launch<SelfStoppingScene>();
        var stopper = scenes.Get<SelfStoppingScene>();
        Step(world, scenes, frames: 1);
        Check("a scene stopping itself finishes its Update first", stopper.FinishedUpdate,
            "the code after Scenes.Stop did not run");
        Check("then it is stopped", stopper.State == SceneState.Stopped && !scenes.Running.Contains(stopper));
    }

    private static void CheckShutdownHygiene(World world, SceneManager scenes)
    {
        var probe = scenes.Get<ProbeScene>();
        var root = probe.Root;
        var cleanups = new List<int>();
        probe.AddCleanup(() => cleanups.Add(1));
        probe.AddCleanup(() => cleanups.Add(2));
        probe.Timers.Every(1f, () => { });
        probe.Tweens.Value(0, 1, 5f, _ => { });
        probe.Events.On("ping", () => probe.Pings++);
        scenes.Stop<ProbeScene>();
        Step(world, scenes, frames: 1);
        probe.Events.Emit("ping");
        bool released = probe.Timers.Count == 0 && probe.Tweens.ActiveCount == 0 && probe.Events.Count == 0
            && probe.Pings == 0;
        Check("stop releases listeners, timers and tweens", released,
            $"timers={probe.Timers.Count} tweens={probe.Tweens.ActiveCount} events={probe.Events.Count}");
        bool cleanedInOrder = probe.ShutDown && cleanups.SequenceEqual(new[] { 2, 1 });
        Check("stop runs Shutdown, then cleanups newest first", cleanedInOrder);
        Check("stop frees the scene's objects", root.IsFreed && root.Parent == null);

        scenes.Start<ProbeScene>("again");
        Check("starting again runs Init with new data and a new root", probe.Root != root && probe.Data == "again");
        scenes.StopAll(immediate: true);
        Check("StopAll leaves nothing running", scenes.Running.Count == 0);
    }

    /// <summary>What the engine does each frame, without the engine: the scene manager, then the scene graph.</summary>
    private static void Step(World world, SceneManager scenes, int frames, float dt = 1f / 60f)
    {
        for (int i = 0; i < frames; i++)
        {
            scenes.Update(dt);
            world.Scene.Update(dt);
        }
    }
}
