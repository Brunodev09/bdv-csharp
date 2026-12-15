namespace HexStrategyGameApp;

/// <summary>
/// Hidden corruptions inside a city. Two flavors right now:
///
///   • <see cref="InfestationType.VampireNest"/> — a vampire coven hidden in
///     the population. Each turn it converts more citizens to vampires (real
///     <see cref="Person"/>s with <see cref="Person.IsVampire"/> flagged).
///     Infected vampires spread the bite further next turn. If Severity hits
///     100 the city is consumed — population dies, a Vampire Horde rises in
///     its place.
///
///   • <see cref="InfestationType.OrcUndercity"/> — a Skaven-flavored undercity
///     dug beneath the surface city. Ticks the civ's Darkness up each turn;
///     at max Severity it erupts, spawning a hostile Orc Army on the hex.
///
/// Players cleanse infestations from the city panel — pay gold ∝ severity to
/// reduce it. Repeatable until severity reaches 0 (clean).
/// </summary>
public enum InfestationType : byte
{
    None         = 0,
    VampireNest  = 1,
    OrcUndercity = 2,
}

public sealed class Infestation
{
    public InfestationType Type;
    /// <summary>0..100. 0 = absent (auto-removed); 100 = catastrophic (vampire
    /// nest = city consumed, undercity = erupts).</summary>
    public int Severity;
    /// <summary>Turn this infestation first appeared in the city — used by the
    /// UI for "infected since turn N" flavor lines.</summary>
    public int TurnAppeared;
}

public static class InfestationInfo
{
    public static string DisplayName(InfestationType t) => t switch
    {
        InfestationType.VampireNest  => "Vampire Nest",
        InfestationType.OrcUndercity => "Orc Undercity",
        _                            => "Infestation",
    };

    public static (byte R, byte G, byte B) Color(InfestationType t) => t switch
    {
        InfestationType.VampireNest  => (185,  60, 110),  // crimson-pink
        InfestationType.OrcUndercity => (110,  90,  50),  // muddy ochre
        _                            => (160, 160, 160),
    };
}
