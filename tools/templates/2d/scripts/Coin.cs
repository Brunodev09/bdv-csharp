using BdvEngine;

namespace __NS__;

/// <summary>A collectible: spins; when the player touches its Area (connection in star.scene.json) it scores.</summary>
public sealed class Coin : NodeScript
{
    [Export(Min = 1, Max = 100)] public int Value = 1;
    [Export(Min = 0, Max = 10)] public float SpinSpeed = 2f;

    public readonly Signal<int> Collected = new();

    public override void Process(float dt) => Rotation = Rotation with { Z = Rotation.Z + SpinSpeed * dt };

    public void OnBodyEntered(SimObject body)
    {
        Tree.Autoload<GameState>().AddScore(Value);
        Collected.Emit(Value);
        QueueFree();
    }
}
