using SilkMouseButton = Silk.NET.Input.MouseButton;

namespace BdvEngine;

/// <summary>Engine-facing mouse button enum. Values mirror Silk's so the engine casts at the window boundary without a
/// lookup table (as <see cref="Key"/> does); game code never needs to reference Silk.NET.Input.</summary>
public enum MouseButton
{
    Unknown = SilkMouseButton.Unknown,
    Left = SilkMouseButton.Left,
    Right = SilkMouseButton.Right,
    Middle = SilkMouseButton.Middle,
    Button4 = SilkMouseButton.Button4,
    Button5 = SilkMouseButton.Button5,
    Button6 = SilkMouseButton.Button6,
    Button7 = SilkMouseButton.Button7,
    Button8 = SilkMouseButton.Button8,
    Button9 = SilkMouseButton.Button9,
    Button10 = SilkMouseButton.Button10,
    Button11 = SilkMouseButton.Button11,
    Button12 = SilkMouseButton.Button12,
}
