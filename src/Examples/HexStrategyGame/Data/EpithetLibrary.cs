namespace HexStrategyGameApp;

/// <summary>
/// Awards earned epithets ("the Cruel", "the Conqueror", "the Wise"...) to entities
/// based on their tracked deeds + traits. <see cref="Award"/> is called whenever a
/// deed counter ticks up; it picks the highest-priority epithet the entity now
/// qualifies for and writes it to <see cref="Entity.Epithet"/>.
///
/// Trait-driven epithets (e.g. "the Cruel" only available to Cruel rulers) are
/// gated so a Merciful king never accidentally becomes "the Cruel". Long-reign
/// epithets only fire on Lord/Lady/Monarch types — Heroes use deed-based ones.
/// </summary>
public static class EpithetLibrary
{
    private sealed record Rule(
        string Epithet,
        int Priority,                              // higher = preferred
        System.Func<Entity, int, bool> Qualifies); // (entity, currentTurn) → eligible?

    private static readonly Rule[] Rules =
    {
        // ── Deeds: cities conquered ──
        new("the World-Eater",  100, (e, _) => e.CitiesConquered >= 10),
        new("the Devourer",      90, (e, _) => e.CitiesConquered >= 5),
        new("the Unstoppable",   80, (e, _) => e.CitiesConquered >= 3),
        new("the Conqueror",     70, (e, _) => e.CitiesConquered >= 1),

        // ── Deeds: battles ──
        new("the Unyielding",    65, (e, _) => e.BattlesWon >= 10),
        new("the Bold",          50, (e, _) => e.BattlesWon >= 3),
        new("the Steel-Handed",  45, (e, _) => e.BattlesWon >= 1 && e.Traits.Contains(Trait.Brave)),

        // ── Trait + behavior ──
        new("the Sadist",        85, (e, _) => e.Traits.Contains(Trait.Sadistic) && e.PeopleEnslaved >= 1),
        new("the Cruel",         75, (e, _) => e.Traits.Contains(Trait.Cruel)),
        new("the Mad",           60, (e, _) => e.Traits.Contains(Trait.Mad)),
        new("the Tyrant",        55, (e, _) => e.Traits.Contains(Trait.Tyrant)),
        new("the Slaver",        58, (e, _) => e.PeopleEnslaved >= 5),

        // ── Long reign / governance (Lord/Lady/Monarch types only) ──
        new("the Patient",       40, (e, t) => IsRuler(e) && (t - e.TurnSpawned) >= 30
                                            && e.BattlesWon == 0 && e.CitiesConquered == 0),
        new("the Wise",          50, (e, t) => IsRuler(e) && e.Traits.Contains(Trait.Wise)
                                            && (t - e.TurnSpawned) >= 10),
        new("the Merciful",      48, (e, _) => IsRuler(e) && e.Traits.Contains(Trait.Merciful)),
        new("the Just",          47, (e, _) => IsRuler(e) && e.Traits.Contains(Trait.Just)),
        new("the Pious",         44, (e, _) => IsRuler(e) && e.Traits.Contains(Trait.Pious)),
        new("the Heretic",       46, (e, _) => IsRuler(e) && e.Traits.Contains(Trait.Heretic)),
        new("the Greedy",        42, (e, _) => IsRuler(e) && e.Traits.Contains(Trait.Greedy)),
        new("the Cunning",       43, (e, _) => IsRuler(e) && e.Traits.Contains(Trait.Strategic)),
        new("the Bold-Hearted",  41, (e, _) => IsRuler(e) && e.Traits.Contains(Trait.Brave)),
        new("the Faint-Hearted", 30, (e, _) => IsRuler(e) && e.Traits.Contains(Trait.Cowardly)),

        // ── Founding ──
        new("the Founder",       55, (e, _) => e.CitiesFounded >= 1),
    };

    private static bool IsRuler(Entity e) =>
        e.Type == EntityType.Lord || e.Type == EntityType.Lady;

    /// <summary>Re-evaluate the entity's epithet against current deeds. Picks the
    /// highest-priority qualifying rule. Idempotent — call freely after any
    /// stat change. Writes to <see cref="Entity.Epithet"/>.</summary>
    public static void Award(Entity ent, int currentTurn)
    {
        Rule? best = null;
        foreach (var r in Rules)
        {
            if (!r.Qualifies(ent, currentTurn)) continue;
            if (best == null || r.Priority > best.Priority) best = r;
        }
        if (best != null) ent.Epithet = best.Epithet;
    }
}
