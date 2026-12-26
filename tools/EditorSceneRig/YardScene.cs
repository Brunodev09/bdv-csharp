using System.Numerics;
using BdvEngine;
using BdvEngine.Gui;

namespace EditorSceneRig;

/// <summary>A crate landed in the yard: what the HUD counts.</summary>
public sealed record CrateDropped(int Total);

/// <summary>The 3D scene: a pillar, a row of posts and a crate dropped every 1.5 s.</summary>
public sealed class YardScene : GameScene
{
    private SimObject _pillar = null!;
    private string _stone = "";
    private int _crates;

    public override void Create()
    {
        Cameras.Main.Use3D(fovDegrees: 55).LookAt(pos: (7, 6, 10), target: (0, 1, 0));
        var ground = Materials.Standard("yard_ground", new Color(78, 84, 74));
        _stone = Materials.Standard("yard_stone", new Color(150, 146, 138));
        Add.Plane(24, 24, ground, "ground");
        _pillar = Add.Box(1.2f, 3f, 1.2f, _stone, "pillar").At(0, 1.5f, 0);
        Add.Box(0.5f, 0.5f, 0.5f, _stone, "cap").At(0, 3.6f, 0);
        for (int i = 0; i < 3; i++)
            Add.Box(0.3f, 1f, 0.3f, _stone, "post").At(i * 2 - 2, 0.5f, -4);

        var sunlight = new Vector3(-0.5f, -1f, -0.35f);
        Add.Light(LightType.Directional, new Color(255, 244, 228), intensity: 1.4f, direction: sunlight, name: "sun");
        Add.Light(LightType.Point, Color.Orange, intensity: 5f, range: 9f, name: "lamp").AttachTo(_pillar).At(0, 2.2f,
            1.2f);

        _crates = 0;
        Timers.Every(1.5f, DropCrate);
        Scenes.Launch<HudScene>();
    }

    public override void Update(float dt)
    {
        if (Input.WasPressed(Key.P))
            Scenes.Launch<PauseScene>();
        if (Input.WasPressed(Key.R))
            Scenes.Start<YardScene>();
    }

    private void DropCrate()
    {
        float place = _crates % 7 - 3;
        var crate = Add.Box(0.8f, 0.8f, 0.8f, _stone, "crate").At(place, 6, 3);
        Tweens.MoveTo(crate, new Vector3(place, 0.4f, 3), 0.7f, Ease.OutBack);
        _crates++;
        Events.Emit(new CrateDropped(_crates));
    }
}
