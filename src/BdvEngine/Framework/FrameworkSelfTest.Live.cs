using System.Numerics;

namespace BdvEngine;

// Part two of --selftest framework: a real BdvGame run (window, GPU, engine loop) for a few dozen frames, checked when
// it closes. With --shot PATH it saves the frame instead (the world, the HUD scene's label, the fade done).
internal static partial class FrameworkSelfTest
{
    private const int LiveFrames = 45;
    private const int PressOpen = 12;
    private const int PressClose = 20;

    private static void RunLive()
    {
        Live.Reset();
        var config = new GameConfig
        {
            Title = "framework selftest",
            Width = 800,
            Height = 450,
            StartScene = typeof(LiveWorldScene),
            ShowStats = false,
            Editor = false,
        };
        var engineConfig = BdvGame.EngineConfigFor(config, LiveHostingArgs());
        if (engineConfig.CapturePath == null)
            engineConfig.ExitAfterFrames = LiveFrames;
        new Engine(new SceneHostGame(config), engineConfig).Run();

        int worldFrames = Live.Updates + Live.PausedFrames;
        Check("live: the world scene updated every frame it was not paused", worldFrames >= LiveFrames - 3,
            $"updates={Live.Updates} paused={Live.PausedFrames}");
        Check("live: fixed steps ran", Live.FixedSteps > 0, $"fixed={Live.FixedSteps}");
        Check("live: objects made in Create were loaded", Live.FirstBoxLoaded);
        Check("live: an object added later is live at once", Live.LateBoxLoaded);
        Check("live: the HUD scene drew its UI pass", Live.HudFrames > 0, $"hud={Live.HudFrames}");
        Check("live: the 2D pass reached the scenes", Live.Render2DFrames > 0, $"render2d={Live.Render2DFrames}");
        Check("live: a material's name outlives its last user", Live.NameKept, Live.NameKeptDetail);
        Check("live: the fade finished", Live.FadeDone);
        Check("live: an injected P opened the pause overlay", Live.PauseOpened);
        Check("live: the overlay paused the world", Live.PausedFrames > 0 && Live.WorldUpdatesWhilePaused == 0,
            $"paused frames={Live.PausedFrames} world updates while paused={Live.WorldUpdatesWhilePaused}");
        Check("live: the overlay took the keys from the scenes below", Live.HudSawP == 1, $"hud saw P {Live.HudSawP}x");
        Check("live: P again closed it and the world ran on", Live.PauseClosed && Live.UpdatesAfterResume > 0,
            $"closed={Live.PauseClosed} updates after={Live.UpdatesAfterResume}");
        Check("live: a shake leaves the camera where it was", Live.ShakeRestored, Live.ShakeDetail);
        Check("live: closing stopped every scene", Live.WorldShutDown && Live.HudShutDown);
    }

    private static class Live
    {
        public static int Updates;
        public static int FixedSteps;
        public static int HudFrames;
        public static int Render2DFrames;
        public static bool FirstBoxLoaded;
        public static bool LateBoxLoaded;
        public static bool FadeDone;
        public static bool ShakeRestored;
        public static string ShakeDetail = "the shake never finished";
        public static bool WorldShutDown;
        public static bool HudShutDown;
        public static int HudRenders;
        public static bool PauseUp;
        public static bool PauseOpened;
        public static bool PauseClosed;
        public static int PausedFrames;
        public static int WorldUpdatesWhilePaused;
        public static int UpdatesAfterResume;
        public static int HudSawP;
        public static bool NameKept;
        public static string NameKeptDetail = "";

        public static void Reset()
        {
            NameKept = false;
            NameKeptDetail = "";
            HudRenders = 0;
            PauseUp = false;
            PauseOpened = false;
            PauseClosed = false;
            PausedFrames = 0;
            WorldUpdatesWhilePaused = 0;
            UpdatesAfterResume = 0;
            HudSawP = 0;
            Updates = 0;
            FixedSteps = 0;
            HudFrames = 0;
            Render2DFrames = 0;
            FirstBoxLoaded = false;
            LateBoxLoaded = false;
            FadeDone = false;
            ShakeRestored = false;
            ShakeDetail = "the shake never finished";
            WorldShutDown = false;
            HudShutDown = false;
        }
    }

    private sealed class LiveWorldScene : GameScene
    {
        private SimObject _box = null!;
        private SimObject? _lateBox;
        private Vector3 _cameraBeforeShake;
        private bool _shakeStarted;
        private string _green = "";
        private SimObject _firstGreen = null!;

        public override void Create()
        {
            Cameras.Main.Use3D(fovDegrees: 50).LookAt(pos: (4, 3, 6), target: (0, 0.5f, 0));
            Cameras.Main.FadeIn(0.2f, done: () => Live.FadeDone = true);
            Add.Plane(12, 12, Materials.Standard("selftest_ground", new Color(90, 96, 104)), "ground");
            _box = Add.Box(1, 1, 1, Materials.Standard("selftest_red", new Color(200, 60, 50)), "box").At(0, 0.5f, 0);
            Add.Sphere(0.5f, Materials.New("selftest_blue", new Color(70, 120, 220)), "ball").At(1.6f, 0.5f, 0.4f);
            Add.Light(LightType.Point, Color.Orange, intensity: 6f, range: 10f).At(0, 2.5f, 1.5f);
            Timers.After(0.1f, () =>
            {
                _lateBox = Add.Box(0.5f, 0.5f, 0.5f, "selftest_red", "late").At(-1.5f, 0.25f, 0.5f);
                Live.LateBoxLoaded = _lateBox.IsLoaded;
            });
            _green = Materials.Standard("selftest_green", new Color(80, 170, 90));
            _firstGreen = Add.Box(0.2f, 0.2f, 0.2f, _green, "first").At(2.4f, 0.1f, 1.6f);
            Scenes.Launch<LiveHudScene>();
        }

        // what happens in a restarted scene: the old objects go after Create asked for the material, and the last one
        // takes it along before anything new uses it
        private void CheckMaterialName()
        {
            _firstGreen.Free();
            bool letGo = !MaterialManager.TryPeek(_green, out _);
            try
            {
                var second = Add.Box(0.2f, 0.2f, 0.2f, _green, "second").At(2.4f, 0.1f, 1.6f);
                Live.NameKept = letGo && second.IsLoaded && MaterialManager.TryPeek(_green, out _);
                Live.NameKeptDetail = $"let go {letGo}";
            }
            catch (InvalidOperationException problem)
            {
                Live.NameKeptDetail = problem.Message;
            }
        }

        public override void Update(float dt)
        {
            Live.Updates++;
            if (Live.PauseUp)
                Live.WorldUpdatesWhilePaused++;
            if (Live.PauseClosed)
                Live.UpdatesAfterResume++;
            if (Input.WasPressed(Key.P))
                Scenes.Launch<LivePauseScene>();
            if (Live.Updates == 2)
            {
                Live.FirstBoxLoaded = _box.IsLoaded;
                CheckMaterialName();
            }
            if (Live.Updates == 5)
            {
                _cameraBeforeShake = Cameras.Main.Camera.Position;
                Cameras.Main.Shake(duration: 0.1f, intensity: 0.3f);
                _shakeStarted = true;
            }
            bool shakeOver = _shakeStarted && !Cameras.Main.IsShaking && Live.ShakeDetail.StartsWith("the shake");
            if (shakeOver)
            {
                // the offset of the shake's last frame comes out at the start of the next frame
                _shakeStarted = false;
                Timers.After(0, CheckCameraBack);
            }
            Tweens.PunchScale(_box, 1.02f, 0.05f);
        }

        private void CheckCameraBack()
        {
            var now = Cameras.Main.Camera.Position;
            Live.ShakeRestored = Vector3.Distance(now, _cameraBeforeShake) < 1e-4f;
            Live.ShakeDetail = $"before {_cameraBeforeShake} after {now}";
        }

        public override void FixedUpdate(float fixedDt) => Live.FixedSteps++;

        public override void Render2D() => Live.Render2DFrames++;

        public override void Shutdown() => Live.WorldShutDown = true;
    }

    private sealed class LiveHudScene : GameScene
    {
        public override void Create()
        {
            var panel = Ui.Add(new Gui.Panel(16, 16, 300, 56).WithBackground(new Color(18, 22, 32, 220)));
            panel.Add(new Gui.Label(12, 12, "framework selftest").WithScale(0.34f));
        }

        public override void Update(float dt)
        {
            if (Live.PauseUp)
                Live.PausedFrames++;
            if (Input.WasPressed(Key.P))
                Live.HudSawP++;
        }

        // keys are injected after the engine's end of frame, so the next tick's scenes see them pressed
        public override void RenderHud()
        {
            Live.HudFrames++;
            Live.HudRenders++;
            if (Live.HudRenders == PressOpen || Live.HudRenders == PressClose)
                Dev.VirtualInput.KeyDown(Key.P);
            if (Live.HudRenders == PressOpen + 1 || Live.HudRenders == PressClose + 1)
                Dev.VirtualInput.KeyUp(Key.P);
        }

        public override void Shutdown() => Live.HudShutDown = true;
    }

    private sealed class LivePauseScene : GameScene
    {
        public override void Create()
        {
            CapturesInput = true;
            Scenes.Pause<LiveWorldScene>();
            Live.PauseUp = true;
            Live.PauseOpened = true;
        }

        public override void Update(float dt)
        {
            if (!Input.WasPressed(Key.P))
                return;
            Live.PauseUp = false;
            Live.PauseClosed = true;
            Scenes.Resume<LiveWorldScene>();
            Scenes.Stop<LivePauseScene>();
        }
    }
}

// ── the headless part's scenes ──────────────────────────────────────────────────────────────────────

internal static class Probe
{
    public static readonly List<string> Log = new();
}

internal sealed class ProbeScene : GameScene
{
    public string? Data;
    public int Updates;
    public int Resumed;
    public int Pings;
    public bool ShutDown;
    public object? WokenWith;

    public override void Init(object? data)
    {
        Data = data as string;
        Updates = 0;
        ShutDown = false;
        Probe.Log.Add("init:" + Data);
    }

    public override void Preload() => Probe.Log.Add("preload");

    public override void Create() => Probe.Log.Add("create");

    public override void Update(float dt) => Updates++;

    public override void OnResume() => Resumed++;

    public override void OnWake(object? data) => WokenWith = data;

    public override void Shutdown() => ShutDown = true;
}

internal sealed class OverlayScene : GameScene
{
    public int Creates;
    public int Sleeps;
    public int Wakes;

    public override void Create() => Creates++;

    public override void OnSleep() => Sleeps++;

    public override void OnWake(object? data) => Wakes++;
}

internal sealed class SideScene : GameScene
{
    public object? WokenWith;

    public override void OnWake(object? data) => WokenWith = data;
}

internal sealed class SelfStoppingScene : GameScene
{
    public bool FinishedUpdate;

    public override void Update(float dt)
    {
        Scenes.Stop<SelfStoppingScene>();
        FinishedUpdate = true;
    }
}

internal sealed class CountingBehavior : BaseBehavior
{
    public int Ticks;

    protected override void OnUpdate(float dt) => Ticks++;
}
