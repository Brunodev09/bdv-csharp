using BdvEngine;

namespace HexStrategyGameApp;

/// <summary>
/// Race-aware demographic helpers — expected lifespan, starting-age distribution
/// when seeding a city's population, and per-turn natural-death rolls.
///
/// Lifespans are rough fantasy-genre defaults: Humans ~70, Dwarves ~200, Elves
/// ~500, evil races short and brutal (Goblin ~25, Orc ~40, Demon "ageless" → 800).
/// All numbers tunable in one place.
/// </summary>
public static class Demographics
{
    /// <summary>Elves (and corrupted elves — still elves at heart) do not die of old
    /// age in this setting. They can still die from cards (plague, famine, war), but
    /// natural mortality rolls always return 0 for them. Demons are functionally
    /// immortal too — eternal beings, age is meaningless. Everyone else ages out.</summary>
    public static bool IsImmortal(RaceDef race) => race.Name switch
    {
        "Elf" or "CorruptedElf" or "Demon" => true,
        _                                  => false,
    };

    /// <summary>Reference lifespan, used for *distributions* (age ranges at city
    /// seeding, adult-age threshold) — NOT a hard death cutoff. Immortal races still
    /// need a number here so we can bucket them into young/adult/elder, but
    /// <see cref="NaturalDeathChance"/> returns 0 for them regardless.</summary>
    public static int ExpectedLifespan(RaceDef race) => race.Name switch
    {
        "Human"           => 120,
        "Elf"             => 500,   // immortal — value used only for age distribution
        "Dwarf"           => 400,
        "Goblin"          => 25,
        "Orc"             => 40,
        "Demon"           => 800,   // immortal — value used only for age distribution
        "CorruptedHuman"  => 90,
        "CorruptedElf"    => 300,   // immortal at heart — distribution only
        "CorruptedDwarf"  => 250,
        _                 => 120,
    };

    /// <summary>How much a civ's Darkness (0..100) shortens its citizens' effective
    /// lifespans. At Darkness 0 → no penalty; at Darkness 100 → effective lifespan
    /// is halved (so old-age mortality kicks in twice as early). Does not apply to
    /// immortal races — elves are unaffected by shadow's pull on the body.</summary>
    public static double DarknessLifespanMultiplier(RaceDef race, float civDarkness)
    {
        if (IsImmortal(race)) return 1.0;
        double d = System.Math.Clamp(civDarkness, 0f, 100f) / 100.0;
        return 1.0 - 0.5 * d;
    }

    /// <summary>Age at which a citizen is considered an adult productive worker —
    /// shorthand alias for OccupationLibrary.AdultAge to avoid the cycle.</summary>
    public static int AdultAge(RaceDef race) => Math.Max(6, ExpectedLifespan(race) / 6);

    /// <summary>Pick an age for a freshly-spawned citizen seeding an existing city.
    /// Skews toward working-age adults with a long tail of children and elders so
    /// the city looks like a real settlement, not a colony of newborns. Distribution:
    /// 25% children (0..adult), 60% adults (adult..3/4 lifespan), 15% elders (3/4..lifespan).</summary>
    public static int RandomSettledAge(SeededRng rng, RaceDef race)
    {
        int life = ExpectedLifespan(race);
        int adult = AdultAge(race);
        double r = rng.Next();
        if (r < 0.25) return rng.NextInt(0, Math.Max(1, adult - 1));
        if (r < 0.85) return rng.NextInt(adult, (int)(life * 0.75));
        return rng.NextInt((int)(life * 0.75), life);
    }

    /// <summary>Age for a "newcomer" — a child being born or a young immigrant
    /// joining the city via natural growth. Uniform draw over the very young range
    /// so growth visibly refreshes the population pyramid from the bottom.</summary>
    public static int NewcomerAge(SeededRng rng, RaceDef race)
    {
        int adult = AdultAge(race);
        // 70% babies/children, 30% young adult immigrants
        return rng.Next() < 0.70
            ? rng.NextInt(0, Math.Max(1, adult / 2))
            : rng.NextInt(adult, adult * 2);
    }

    /// <summary>Per-turn probability this person dies of natural causes. Below 75% of
    /// effective lifespan: ~0. Beyond that, climbs sharply so most citizens die
    /// within their expected window. Returns 0 unconditionally for immortal races —
    /// elves never die of old age, only from violence or sorrow (cards).
    ///
    /// The realm's <paramref name="civDarkness"/> shortens the effective lifespan
    /// for mortal races (see <see cref="DarknessLifespanMultiplier"/>) so a civ
    /// drowning in shadow visibly burns through its population faster.</summary>
    public static double NaturalDeathChance(int age, RaceDef race, float civDarkness)
    {
        if (IsImmortal(race)) return 0.0;
        int nominalLife = ExpectedLifespan(race);
        if (nominalLife <= 0) return 0;
        double effectiveLife = nominalLife * DarknessLifespanMultiplier(race, civDarkness);
        if (effectiveLife <= 0) return 0;
        double t = age / effectiveLife;
        if (t < 0.75) return 0.001;          // tiny baseline accident rate
        if (t < 1.0)  return 0.02 + (t - 0.75) * 0.20; // climbs to ~7% near lifespan
        // Past expected lifespan: 15% per turn — tail still possible but unlikely.
        return Math.Min(0.40, 0.15 + (t - 1.0) * 0.30);
    }
}
