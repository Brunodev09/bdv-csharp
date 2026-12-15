#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.WebCompat/BdvEngine.WebCompat.csproj
// The web plugin inside game scenes (tools/check_framework.cs): a road scene with a three.js app (this.UseThree()) next
// to native engine objects, a HUD scene with an HTML/CSS layer (this.UseDom()), then both stopped and the road started
// again. Prints one PASS / FAIL line per check when the run ends.
//
//   dotnet run sketches/framework_web.cs -- --hidden --exit-after 90
//   dotnet run sketches/framework_web.cs -- --hidden --shot out.png --frames 20
using BdvEngine;
using BdvEngine.Dom;
using BdvEngine.Three;
using Color = BdvEngine.Color;          // both namespaces have a Color and a Mesh: the engine's colour,
using Mesh = BdvEngine.Three.Mesh;      // three's mesh

BdvGame.Run(new GameConfig
{
    Title = "framework web",
    Width = 960,
    Height = 540,
    StartScene = typeof(RoadScene),
    ShowStats = false,
    Editor = false,
});
WebChecks.Report();

internal static class WebChecks
{
    public const int StopAt = 30;
    public const int RestartAfter = 8;
    public static int Frames;
    public static readonly List<(string Name, bool Ok, string Detail)> Results = new();

    public static void Check(string name, bool ok, string detail = "") => Results.Add((name, ok, detail));

    public static void Report()
    {
        bool capture = Environment.GetCommandLineArgs().Contains("--shot");
        if (capture)
            return;
        foreach (var (name, ok, detail) in Results)
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}{(ok || detail.Length == 0 ? "" : ": " + detail)}");
        int passed = Results.Count(result => result.Ok);
        Console.WriteLine($"framework web: {passed}/{Results.Count} passed");
        Environment.ExitCode = passed == Results.Count && Results.Count > 0 ? 0 : 1;
    }

    public static bool HasThreePicture(SimObject root) => root.Children.Any(child => child.Name == "Scene");
}

internal sealed class RoadScene : GameScene
{
    private bool _second;
    private int _frames;

    public override void Init(object? data)
    {
        _second = data is "second";
        _frames = 0;
    }

    public override void Create()
    {
        var three = this.UseThree();
        three.scene.add(new HemisphereLight(0xffffff, 0x334455, 1.6));
        var clay = new MeshStandardMaterial { color = 0xd8702a, roughness = 0.5 };
        var box = new Mesh(new BoxGeometry(1.4, 1.4, 1.4), clay);
        box.position.set(0, 0.7, 0);
        three.scene.add(box);
        three.onFrame(dt => box.rotation.y += dt);
        // native engine objects in the same scene, lit by an engine light (three's lights light three's materials)
        Add.Box(6, 0.2f, 6, Materials.Standard("web_road", new Color(110, 118, 130)), "road").At(0, -0.1f, 0);
        var sunlight = new System.Numerics.Vector3(-0.4f, -1f, -0.5f);
        Add.Light(LightType.Directional, Color.White, intensity: 1.5f, direction: sunlight, name: "road_sun");
        if (!_second)
            Scenes.Launch<HudScene>();
    }

    public override void Update(float dt)
    {
        _frames++;
        WebChecks.Frames++;
        if (_second)
        {
            CheckSecondRun();
            return;
        }
        if (_frames == 10)
            CheckFirstRun();
        if (_frames == WebChecks.StopAt)
        {
            Scenes.Stop<HudScene>();
            Scenes.Start<EmptyScene>();
        }
    }

    private void CheckFirstRun()
    {
        WebChecks.Check("UseThree: the three.js picture is in the scene's container", WebChecks.HasThreePicture(Root),
            string.Join(",", Root.Children.Select(child => child.Name)));
        WebChecks.Check("UseThree: native objects share the scene", Root.Children.Any(child => child.Name == "road"));
        WebChecks.Check("UseThree: the app is the current one", ThreeApp.Instance == this.UseThree());
        var bar = DOM.document.querySelector("[data-scene=\"HudScene\"] .hud-bar");
        WebChecks.Check("UseDom: the HTML is in the scene's container", bar?.textContent == "THE FLAME 88 / 100",
            bar?.textContent ?? "no .hud-bar under [data-scene=HudScene]");
        WebChecks.Check("UseDom: the page drew", DOM.lastPaintMs > 0, $"paint {DOM.lastPaintMs:0.###} ms");
    }

    private void CheckSecondRun()
    {
        if (_frames != 10)
            return;
        WebChecks.Check("UseThree again after a restart: a new picture", WebChecks.HasThreePicture(Root));
        WebChecks.Check("UseThree again: a new current app", ThreeApp.Instance != null);
    }
}

internal sealed class HudScene : GameScene
{
    public override void Create()
    {
        var dom = this.UseDom();
        dom.Css(".hud-bar { position: fixed; left: 16px; top: 16px; width: 260px; padding: 10px 14px;"
            + " background: rgb(200, 40, 40); color: #ffd27a; font: 18px sans-serif; }");
        dom.MountHtml("<div class='hud-bar'>THE FLAME 88 / 100</div>");
    }
}

internal sealed class EmptyScene : GameScene
{
    private int _frames;

    public override void Create() => _frames = 0;

    public override void Update(float dt)
    {
        _frames++;
        if (_frames == 2)
            CheckReleased();
        if (_frames == WebChecks.RestartAfter)
            Scenes.Start<RoadScene>("second");
    }

    private void CheckReleased()
    {
        bool pictureGone = !World.Scene.Root.Children.Any(child => child.Name.StartsWith("scene:RoadScene"));
        WebChecks.Check("stopping the scene takes its picture out of the world", pictureGone);
        WebChecks.Check("stopping the scene ends its three.js app", ThreeApp.Instance == null);
        bool containerGone = DOM.document.querySelector("[data-scene=\"HudScene\"]") == null;
        WebChecks.Check("stopping the HUD scene removes its page container", containerGone);
    }
}
