namespace HexStrategyGameApp;

public enum CardKind { Positive, Negative, Neutral }
public enum CardScope { City, Civilization }

/// <summary>
/// A timed effect attached to a City or Civilization. Refactored to data-driven deltas
/// (instead of opaque lambdas) so the simulation can modify them — most importantly:
/// the always-evil civ inverts the *sign* of every Negative card, turning Plague into
/// growth and Famine into gold.
/// </summary>
public sealed class StatusCard
{
    public string Type { get; init; } = "";
    public string Description { get; init; } = "";
    public CardKind Kind { get; init; } = CardKind.Neutral;
    public CardScope Scope { get; init; } = CardScope.City;
    public int TurnsRemaining;
    /// <summary>Per-turn population delta applied to the city (or 0 for civ-scope).</summary>
    public int PopDelta;
    /// <summary>Per-turn gold delta applied to the civ's economy.</summary>
    public float GoldDelta;
    /// <summary>Per-turn change to the civ's Darkness meter (0..100).</summary>
    public float DarkDelta;
}
