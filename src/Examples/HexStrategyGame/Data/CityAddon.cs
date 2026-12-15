namespace HexStrategyGameApp;

/// <summary>
/// A built/discovered structure attached to a City — Catacombs, Dungeon, Cave, etc.
/// Phase A: just a name + description for display in the city UI. Phase C will give
/// addons their own per-turn modifiers (a Cave might generate +2 gold, a Dungeon
/// might increase Darkness over time, etc.).
/// </summary>
public sealed class CityAddon
{
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
}
