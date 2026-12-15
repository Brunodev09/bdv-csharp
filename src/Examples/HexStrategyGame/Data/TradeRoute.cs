namespace HexStrategyGameApp;

/// <summary>
/// A persistent trade connection between two cities owned by two different civs.
/// While the route is active, a <see cref="EntityType.TradeCaravan"/> entity
/// continuously bounces between <see cref="From"/> and <see cref="To"/>; each
/// arrival applies a transfer and swaps the caravan's target back to the other
/// endpoint.
///
/// Two flavors:
///   • <see cref="IsForceful"/> = false → voluntary. Both ends gain gold + share
///     a small resource transfer. Requires Peace+ stance to establish; auto-cancels
///     if relations drop to Hostile/War.
///   • <see cref="IsForceful"/> = true → tribute. Evil-civ exclusive. Victim
///     ("From" side) hemorrhages resources, gold, and *people* (Persons get
///     marked <see cref="Person.IsSlave"/> and transferred to the evil city).
///     Survives any stance — it's not consensual.
/// </summary>
public sealed class TradeRoute
{
    public Civilization CivA = null!;
    public Civilization CivB = null!;
    public City From = null!;   // origin endpoint of the *first* leg
    public City To   = null!;   // target endpoint of the *first* leg
    public bool IsForceful;
    public int TurnEstablished;

    /// <summary>The land path From→To (inclusive), computed once at
    /// establishment by a passable-hex BFS. Roads are laid along it and
    /// caravans walk it, so a route routes *around* water/lava. A route is
    /// never established if no land path connects the two cities.</summary>
    public List<(int Col, int Row)> Path = new();

    /// <summary>Total gold transferred across the lifetime of this route. Surfaced
    /// in the diplomacy panel so the player can see a route's cumulative value.</summary>
    public float LifetimeGold;
    /// <summary>How many people have been enslaved over this route's lifetime
    /// (always 0 for voluntary routes; positive for forceful tribute routes).</summary>
    public int LifetimeSlaves;

    public bool Involves(Civilization c) => CivA == c || CivB == c;
    public Civilization Other(Civilization c) => c == CivA ? CivB : CivA;
}
