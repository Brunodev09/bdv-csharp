using BdvEngine;

namespace __NS__;

/// <summary>Spins; when the player touches its Area (connection in coin.scene.json) it adds to the score.</summary>
public sealed class Coin : NodeScript
{
    [Export(Min = 1, Max = 100)] public int Value = 1;
    [Export(Min = 0, Max = 10)] public float SpinSpeed = 3f;

    public readonly Signal<int> Collected = new();

    public override void Process(float dt)
    {
        var gem = GetNode("Gem");
        gem.Transform.Rotation = gem.Transform.Rotation with { Y = gem.Transform.Rotation.Y + SpinSpeed * dt };
    }

    public void OnBodyEntered(SimObject body)
    {
        Tree.Autoload<GameState>().AddScore(Value);
        Collected.Emit(Value);
        QueueFree();
    }
}
