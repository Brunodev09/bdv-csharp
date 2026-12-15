using System.Numerics;
using BdvEngine;

namespace __NS__;

/// <summary>Moves in the XY plane (the 2D camera looks down -Z), kept inside the arena.</summary>
public sealed class Player : NodeScript
{
    [Export(Min = 1, Max = 30)] public float Speed = 9f;
    [Export] public Vector2 Bounds = new(14, 7.5f);

    public override void Process(float dt)
    {
        var input = Input.GetVector("move_left", "move_right", "move_up", "move_down");
        var p = Position + new Vector3(input.X, -input.Y, 0) * Speed * dt;   // screen up is +Y
        Position = new Vector3(Math.Clamp(p.X, -Bounds.X, Bounds.X), Math.Clamp(p.Y, -Bounds.Y, Bounds.Y), 0);
    }
}
