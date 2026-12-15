using System.Numerics;
using BdvEngine;

namespace __NS__;

/// <summary>TODO: what this node does.</summary>
public sealed class __CLASS__ : NodeScript
{
    /// <summary>Tunable from the scene file and the inspector.</summary>
    [Export(Min = 0, Max = 10)] public float Speed = 1f;

    /// <summary>Tell others something happened: connect in a scene's "connections" or with .Connect(...).</summary>
    public readonly Signal Triggered = new();

    public override void Ready()
    {
        // resolve nodes here: var body = GetNode("Body");
    }

    public override void Process(float dt)
    {
    }
}
