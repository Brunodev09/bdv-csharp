using System.Numerics;
using BdvEngine.Lit2D;

namespace BdvEngine;

/// <summary>
/// <c>--selftest lit2d</c> (any <see cref="BdvGame.Run"/> game; the gate tools/check_framework.cs): Lit2D inside a
/// <see cref="GameScene"/>, in a window for a few dozen frames. <c>UseLit2D</c> draws every frame with
/// <c>Cameras.Main</c>'s centre and zoom and follows a followed object; <c>Add.LitSprite</c>, lights and occluders
/// reach the world; a paused scene stays drawn with its particles frozen; a steady frame allocates nothing in the lit
/// layer; stopping the scene frees the world and its assets. One PASS / FAIL line per check; exit code 0 when all pass.
/// </summary>
internal static class Lit2DSceneSelfTest
{
    private const int Frames = 70;
    private const int PauseAt = 24;
    private const int PausedFrames = 6;
    private const int AllocFrom = 40;
    private const int AllocTo = 55;
    private const int StopAt = 62;
    private const int FollowCheckAt = 45;
    private static int _passed;
    private static int _failed;

    internal static bool Requested(string[] args)
    {
        int at = Array.IndexOf(args, "--selftest");
        return at >= 0 && at + 1 < args.Length && args[at + 1] == "lit2d";
    }

    internal static int Run()
    {
        _passed = 0;
        _failed = 0;
        Probe.Reset();
        var config = new GameConfig
        {
            Title = "lit2d selftest",
            Width = 960,
            Height = 540,
            StartScene = typeof(LitProbeScene),
            ShowStats = false,
            Editor = false,
        };
        var engineConfig = BdvGame.EngineConfigFor(config, Dev.LiveHosting.CommandLineArgs());
        if (engineConfig.CapturePath == null)
            engineConfig.ExitAfterFrames = Frames;
        new Engine(new SceneHostGame(config), engineConfig).Run();

        Check("lit2d: the lit world drew every frame the scene was drawn", Probe.DrawnFrames >= StopAt - 3,
            $"drawn={Probe.DrawnFrames}");
        Check("lit2d: its camera is Cameras.Main (centre, zoom × framebuffer scale)", Probe.CameraMismatches == 0,
            Probe.CameraDetail);
        Check("lit2d: Follow moved the lit camera with the object", Probe.FollowOk, Probe.FollowDetail);
        Check("lit2d: LitSprite (moving + static), LitLight and LitOccluder reached the world", Probe.SubmitOk,
            Probe.SubmitDetail);
        Check("lit2d: particles ran while the scene was active", Probe.ParticlesBeforePause > 0,
            $"particles={Probe.ParticlesBeforePause}");
        Check("lit2d: a paused scene stays drawn, particles frozen", Probe.PausedDrawn >= PausedFrames - 1
            && Probe.PausedChanges == 0, $"drawn={Probe.PausedDrawn} changes={Probe.PausedChanges}");
        Check("lit2d: paused frames keep their sprites and lights (components + draw callback)",
            Probe.PausedSpritesMin >= 3 && Probe.PausedSpritesMin != int.MaxValue && Probe.PausedLightsMin >= 1,
            $"sprites>={Probe.PausedSpritesMin} lights>={Probe.PausedLightsMin}");
        Check("lit2d: the lit layer allocates nothing in a steady frame", Probe.AllocFrames > 0
            && Probe.AllocBytes == 0, $"{Probe.AllocBytes} bytes over {Probe.AllocFrames} frames");
        Check("lit2d: stopping the scene freed the world's atlas and terrain", Probe.Freed, Probe.FreedDetail);
        Console.WriteLine($"lit2d selftest: {_passed}/{_passed + _failed} passed");
        Console.WriteLine(_failed == 0 ? "LIT2D SELFTEST PASS" : "LIT2D SELFTEST FAIL");
        return _failed == 0 ? 0 : 1;
    }

    private static void Check(string name, bool ok, string detail = "")
    {
        if (ok)
            _passed++;
        else
            _failed++;
        string verdict = ok ? "  ok  " : "  FAIL";
        Console.WriteLine($"{verdict} {name}{(detail.Length > 0 ? "  (" + detail + ")" : "")}");
    }

    private static class Probe
    {
        public static int Renders;
        public static int DrawnFrames;
        public static int CameraMismatches;
        public static string CameraDetail = "";
        public static bool FollowOk;
        public static string FollowDetail = "the follow was never checked";
        public static bool SubmitOk;
        public static string SubmitDetail = "nothing was drawn";
        public static int ParticlesBeforePause;
        public static int PausedDrawn;
        public static int PausedChanges;
        public static int ParticlesAtPause = -1;
        public static int PausedSpritesMin = int.MaxValue;
        public static int PausedLightsMin = int.MaxValue;
        public static long AllocBytes;
        public static int AllocFrames;
        public static bool Freed;
        public static string FreedDetail = "the scene was never stopped";

        public static void Reset()
        {
            Renders = 0;
            DrawnFrames = 0;
            CameraMismatches = 0;
            CameraDetail = "";
            FollowOk = false;
            FollowDetail = "the follow was never checked";
            SubmitOk = false;
            SubmitDetail = "nothing was drawn";
            ParticlesBeforePause = 0;
            PausedDrawn = 0;
            PausedChanges = 0;
            ParticlesAtPause = -1;
            PausedSpritesMin = int.MaxValue;
            PausedLightsMin = int.MaxValue;
            AllocBytes = 0;
            AllocFrames = 0;
            Freed = false;
            FreedDetail = "the scene was never stopped";
        }
    }

    private sealed class LitProbeScene : GameScene
    {
        private Lit2DWorld _lit = null!;
        private SimObject _hero = null!;
        private SpriteAtlas2D _atlas = null!;
        private Terrain2D _terrain = null!;
        private long _layerStart;

        public override void Create()
        {
            _atlas = new SpriteAtlas2D();
            Particles2D.AddDefaultSprites(_atlas);
            AddBlock(_atlas, "hero", 12, 30, 0xd8, 0x5a, 0x3c);
            AddBlock(_atlas, "tree", 28, 56, 0x3c, 0x7a, 0x3a);
            _atlas.Upload();
            _terrain = FlatTerrain(30, 20);
            var occluders = new Occluders2D(30, 20, 32f, res: 8);
            occluders.AddBox(500, 180, 620, 260, 70);
            AddWorldLayer(() => _layerStart = GC.GetAllocatedBytesForCurrentThread());
            int crowd = _atlas.IndexOf("hero");
            _lit = this.UseLit2D(_atlas, _terrain, occluders,
                draw: lit => lit.Draw(Sprite2D.Standing(crowd, 300, 340)));
            AddWorldLayer(MeasureLayer);
            _lit.Env.DayCycle(19.5f, new Weather2D(), 0f);
            Cameras.Main.Use2D(zoom: 2f).CenterOn(400, 300);
            _hero = Add.LitSprite(_lit, "hero").At(400, 300)
                .WithComponent(new LitLightComponent(_lit, 140f, Color.Orange, intensity: 2.5f))
                .WithComponent(new LitOccluderComponent(_lit));
            Add.LitSprite(_lit, "tree", isStatic: true).At(340, 260);
            _lit.Particles.Emitters.Add(new Emitter2D { Kind = Particle2DKind.Smoke, X = 460, Y = 300, Rate = 40f });
            Cameras.Main.Follow(_hero);
            Tweens.MoveTo(_hero, new Vector3(450, 330, 0), 0.25f);
        }

        private void MeasureLayer()
        {
            long bytes = GC.GetAllocatedBytesForCurrentThread() - _layerStart;
            if (Probe.Renders < AllocFrom || Probe.Renders >= AllocTo || State != SceneState.Active)
                return;
            Probe.AllocBytes += bytes;
            Probe.AllocFrames++;
        }

        public override void Update(float dt)
        {
            if (Probe.Renders == PauseAt)
                Scenes.Launch<LitPauseScene>();
            if (Probe.Renders == StopAt)
                Scenes.Stop<LitProbeScene>();
        }

        // runs after the world layers: what the lit world got this frame
        public override void Render2D()
        {
            Probe.Renders++;
            Probe.DrawnFrames++;
            CheckCamera();
            var stats = _lit.Stats;
            bool submitted = stats.Sprites >= 3 && stats.Lights >= 1 && stats.Discs >= 1;
            if (Probe.Renders == 10)
            {
                Probe.SubmitOk = submitted;
                Probe.SubmitDetail = $"sprites={stats.Sprites} lights={stats.Lights} discs={stats.Discs}";
            }
            if (State == SceneState.Paused)
            {
                Probe.PausedDrawn++;
                Probe.PausedSpritesMin = Math.Min(Probe.PausedSpritesMin, stats.Sprites);
                Probe.PausedLightsMin = Math.Min(Probe.PausedLightsMin, stats.Lights);
                if (Probe.ParticlesAtPause < 0)
                    Probe.ParticlesAtPause = _lit.Particles.Count;
                else if (_lit.Particles.Count != Probe.ParticlesAtPause)
                    Probe.PausedChanges++;
            }
            else if (Probe.ParticlesAtPause < 0)
            {
                Probe.ParticlesBeforePause = _lit.Particles.Count;
            }
        }

        private void CheckCamera()
        {
            var camera = Cameras.Main.Camera;
            float scale = Gfx.FramebufferWidth > 0 && ViewportWidth > 0 ? Gfx.FramebufferWidth / (float)ViewportWidth
                : 1f;
            var lit = _lit.Camera;
            bool same = MathF.Abs(lit.Center.X - camera.X) < 1e-3f && MathF.Abs(lit.Center.Y - camera.Y) < 1e-3f
                && MathF.Abs(lit.Zoom - camera.Zoom * scale) < 1e-4f;
            if (!same)
            {
                Probe.CameraMismatches++;
                Probe.CameraDetail = $"lit {lit.Center} ×{lit.Zoom}, camera ({camera.X}, {camera.Y}) ×{camera.Zoom}";
            }
            if (Probe.Renders == FollowCheckAt)
            {
                var hero = _hero.Transform.Position;
                Probe.FollowOk = MathF.Abs(lit.Center.X - hero.X) < 0.5f && MathF.Abs(lit.Center.Y - hero.Y) < 0.5f
                    && Vector2.Distance(lit.Center, new Vector2(450, 330)) < 0.5f;
                Probe.FollowDetail = $"lit centre {lit.Center}, hero ({hero.X}, {hero.Y})";
            }
        }

        public override void Shutdown()
        {
            // the cleanups run right after Shutdown: check on the next frame
            var atlas = _atlas;
            var terrain = _terrain;
            Scenes.Get<LitAfterScene>().Check = () =>
            {
                Probe.Freed = atlas.Color == null && terrain.MaterialArray == null;
                Probe.FreedDetail = $"atlas colour {(atlas.Color == null ? "freed" : "held")}, terrain materials "
                    + (terrain.MaterialArray == null ? "freed" : "held");
            };
            Scenes.Launch<LitAfterScene>();
        }

        private static void AddBlock(SpriteAtlas2D atlas, string key, int w, int h, byte r, byte g, byte b)
        {
            var rgba = new byte[w * h * 4];
            for (int i = 0; i < w * h; i++)
            {
                rgba[i * 4] = r;
                rgba[i * 4 + 1] = g;
                rgba[i * 4 + 2] = b;
                rgba[i * 4 + 3] = 255;
            }
            atlas.Add(key, rgba, w, h, w, h, w / 2f, h);
        }

        private static Terrain2D FlatTerrain(int tilesW, int tilesH)
        {
            var terrain = new Terrain2D(tilesW, tilesH, 32f, wearRes: 1);
            const int size = 16;
            var materials = new List<byte[]>();
            for (int m = 0; m < Terrain2D.Materials; m++)
            {
                var rgba = new byte[size * size * 4];
                for (int i = 0; i < size * size; i++)
                {
                    rgba[i * 4] = (byte)(70 + m * 10);
                    rgba[i * 4 + 1] = 110;
                    rgba[i * 4 + 2] = 60;
                    rgba[i * 4 + 3] = 255;
                }
                materials.Add(rgba);
            }
            terrain.SetMaterials(materials, size);
            terrain.Upload();
            return terrain;
        }
    }

    private sealed class LitPauseScene : GameScene
    {
        private int _frames;

        public override void Create()
        {
            _frames = 0;
            Scenes.Pause<LitProbeScene>();
        }

        public override void Update(float dt)
        {
            _frames++;
            if (_frames < PausedFrames)
                return;
            Scenes.Resume<LitProbeScene>();
            Scenes.Stop<LitPauseScene>();
        }
    }

    private sealed class LitAfterScene : GameScene
    {
        public Action? Check;

        public override void Update(float dt)
        {
            Check?.Invoke();
            Check = null;
        }
    }
}
