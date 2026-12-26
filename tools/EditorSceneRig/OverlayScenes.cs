using BdvEngine;

namespace EditorSceneRig;

/// <summary>Runs over the yard and counts its crates.</summary>
public sealed class HudScene : GameScene
{
    private int _shown;

    public override void Create() => Events.On<CrateDropped>(ShowCount);

    private void ShowCount(CrateDropped drop) => _shown = drop.Total;
}

/// <summary>Freezes the yard while it runs.</summary>
public sealed class PauseScene : GameScene
{
    public override void Create()
    {
        Scenes.Pause<YardScene>();
    }

    public override void Update(float dt)
    {
        if (!Input.WasPressed(Key.P))
            return;
        Scenes.Resume<YardScene>();
        Scenes.Stop<PauseScene>();
    }
}
