using System.Numerics;
using BdvEngine;

namespace __NS__;

/// <summary>Rotates its node — the smallest useful script: one export, one callback.</summary>
public sealed class Spinner : NodeScript
{
    [Export(Tooltip = "Radians per second around each axis")] public Vector3 Speed = new(0, 1, 0);

    public override void Process(float dt) => Rotation += Speed * dt;
}
