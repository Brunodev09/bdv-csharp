using System.Numerics;
using BdvEngine;

namespace __NS__;

/// <summary>Walks with the move_* actions, jumps with "jump"; gravity and collision come from the
/// CharacterController (world layer).</summary>
public sealed class Player : NodeScript
{
    [Export(Min = 1, Max = 20)] public float Speed = 6f;
    [Export(Min = 1, Max = 20)] public float JumpSpeed = 8f;
    [Export(Min = 1, Max = 30)] public float TurnSpeed = 12f;

    public readonly Signal Jumped = new();

    private CharacterController _cc = null!;

    public override void Ready()
    {
        var capsule = GetComponent<CapsuleCollider>() ?? throw new InvalidOperationException("Player needs a capsule collider");
        _cc = new CharacterController(capsule) { CollisionMask = Project.LayerMask("world") };
        Node.AddComponent(_cc);
    }

    public override void Process(float dt)
    {
        var input = Input.GetVector("move_left", "move_right", "move_up", "move_down");
        var move = new Vector3(input.X, 0, input.Y);
        if (Input.IsActionJustPressed("jump") && _cc.IsGrounded) { _cc.Jump(JumpSpeed); Jumped.Emit(); }
        _cc.Move(move * Speed, dt);
        if (move.LengthSquared() > 0.01f)
            Rotation = new Vector3(0, MathX.DampAngle(Rotation.Y, MathF.Atan2(move.X, move.Z), TurnSpeed, dt), 0);
        if (Position.Y < -10) Position = new Vector3(0, 1, 4);   // fell off: back to the start
    }
}
