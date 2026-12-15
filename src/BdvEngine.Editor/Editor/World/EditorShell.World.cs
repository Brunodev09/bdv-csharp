// [wyrdmark-editor] The open-world tools' public surface on the shell (game editor extensions call it: "teleport to biome").
using System.Numerics;

namespace BdvEngine.Editor;

public sealed partial class EditorShell
{
    /// <summary>Teleport the player (when a world map provider moves one) or the editor camera to (x, z) on the ground — what a
    /// click on the World Map does. Returns "player" or "camera".</summary>
    public string WorldTeleport(double x, double z, bool player = false) => WorldTools.Teleport(x, z, player).Who;

    /// <summary>The ground height the world tools use at (x, z): the map provider's, else the terrain's, else <paramref name="fallback"/>.</summary>
    public float WorldGroundY(float x, float z, float fallback = 0f) => WorldTools.GroundY(x, z, fallback);

    /// <summary>Turn a viewport debug overlay on or off by key ("streaming", "terrain", "physics", "nav", "instancing").</summary>
    public bool SetWorldOverlay(string key, bool on)
    {
        if (WorldTools.Overlay(key) is not { } o)
            return false;
        o.On = on;
        return true;
    }

    /// <summary>The editor camera streams the world (a focus of every WorldStreamer, the LOD camera of every terrain) while it is the view.</summary>
    public bool StreamFromEditorCamera
    {
        get => WorldTools.StreamFromEditorCamera; set => WorldTools.StreamFromEditorCamera = value;
    }
}
