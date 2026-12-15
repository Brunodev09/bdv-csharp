using BdvEngine;

namespace HexStrategyGameApp;

/// <summary>
/// Personality traits carried by Lords/Ladies/Kings/Queens/Heroes. A character
/// rolls 1–3 traits at creation; their traits bias the probability of certain
/// status cards spawning in their city/realm. Cruel rulers see more Massacres,
/// Pious ones more Blessings, Mad ones a chaotic mix, etc.
///
/// Each trait declares which cards it loves (×2.5 weight) and which it hates
/// (×0.3 weight). Multiple traits stack multiplicatively.
/// </summary>
public enum Trait : byte
{
    None      = 0,
    Cruel     = 1,
    Sadistic  = 2,
    Violent   = 3,
    Mad       = 4,
    Tyrant    = 5,
    Merciful  = 6,
    Strategic = 7,
    Wise      = 8,
    Greedy    = 9,
    Brave     = 10,
    Pious     = 11,
    Heretic   = 12,
    Just      = 13,
    Cowardly  = 14,
}

public static class TraitInfo
{
    /// <summary>Loved card types per trait — these get a ×2.5 weight bonus.
    /// Strings match <see cref="CardLibrary.CardDef.Type"/> exactly.</summary>
    private static readonly Dictionary<Trait, string[]> Loved = new()
    {
        [Trait.Cruel]     = new[] { "Massacre",       "Civil Unrest",   "Despotic Edict" },
        [Trait.Sadistic]  = new[] { "Massacre",       "Witch Hunt",     "Heretic Cult"   },
        [Trait.Violent]   = new[] { "Border Raids",   "Mass Conscription", "Massacre"    },
        [Trait.Mad]       = new[] { "Witch Hunt",     "Festival",       "Heretic Cult", "Drought" },
        [Trait.Tyrant]    = new[] { "Despotic Edict", "Civil Unrest",   "National Debt"  },
        [Trait.Merciful]  = new[] { "Blessed",        "Harmony",        "Inspired Leadership" },
        [Trait.Strategic] = new[] { "Trade Boom",     "Treasury Discovery", "Inspired Leadership" },
        [Trait.Wise]      = new[] { "Inspired Leadership", "Wise Counsel", "Harmony" },
        [Trait.Greedy]    = new[] { "Trade Boom",     "Corruption",     "Treasury Discovery" },
        [Trait.Brave]     = new[] { "Tournament",     "Border Raids",   "Mass Conscription" },
        [Trait.Pious]     = new[] { "Blessed",        "Royal Hunt",     "Festival" },
        [Trait.Heretic]   = new[] { "Heretic Cult",   "Witch Hunt",     "Corruption" },
        [Trait.Just]      = new[] { "Inspired Leadership", "Harmony",   "Wise Counsel" },
        [Trait.Cowardly]  = new[] { "National Debt",  "Civil Unrest",   "Drought" },
    };

    /// <summary>Hated card types per trait — these get a ×0.3 weight penalty.</summary>
    private static readonly Dictionary<Trait, string[]> Hated = new()
    {
        [Trait.Cruel]     = new[] { "Blessed",        "Harmony",        "Inspired Leadership" },
        [Trait.Sadistic]  = new[] { "Blessed",        "Harmony" },
        [Trait.Violent]   = new[] { "Harmony",        "Festival" },
        [Trait.Mad]       = new[] { "Inspired Leadership" },
        [Trait.Tyrant]    = new[] { "Harmony",        "Inspired Leadership" },
        [Trait.Merciful]  = new[] { "Massacre",       "Civil Unrest",   "Heretic Cult" },
        [Trait.Strategic] = new[] { "National Debt",  "Civil Unrest",   "Drought" },
        [Trait.Wise]      = new[] { "Heretic Cult",   "Witch Hunt",     "Civil Unrest" },
        [Trait.Greedy]    = new[] { "Blessed" },
        [Trait.Brave]     = new[] { "National Debt",  "Plague" },
        [Trait.Pious]     = new[] { "Heretic Cult",   "Witch Hunt" },
        [Trait.Heretic]   = new[] { "Blessed",        "Inspired Leadership" },
        [Trait.Just]      = new[] { "Massacre",       "Despotic Edict", "Heretic Cult" },
        [Trait.Cowardly]  = new[] { "Tournament",     "Border Raids" },
    };

    public static float Multiplier(Trait t, string cardType)
    {
        if (Loved.TryGetValue(t, out var loved))
            foreach (var c in loved) if (c == cardType) return 2.5f;
        if (Hated.TryGetValue(t, out var hated))
            foreach (var c in hated) if (c == cardType) return 0.3f;
        return 1.0f;
    }

    public static float CombinedMultiplier(IEnumerable<Trait> traits, string cardType)
    {
        float m = 1f;
        foreach (var t in traits)
        {
            if (t == Trait.None) continue;
            m *= Multiplier(t, cardType);
        }
        return m;
    }

    /// <summary>Roll 1–3 traits for a fresh character. Mutually-exclusive pairs
    /// are filtered out (you can't be both Merciful and Cruel; Brave and Cowardly).</summary>
    public static List<Trait> RollSet(SeededRng rng)
    {
        var all = new List<Trait>();
        foreach (Trait t in Enum.GetValues(typeof(Trait)))
            if (t != Trait.None) all.Add(t);

        int count = rng.NextInt(1, 3);
        var result = new List<Trait>(count);
        for (int i = 0; i < count && all.Count > 0; i++)
        {
            int idx = rng.NextInt(0, all.Count - 1);
            var picked = all[idx];
            all.RemoveAt(idx);
            // Drop conflicting traits from the pool.
            for (int j = all.Count - 1; j >= 0; j--)
                if (Conflicts(picked, all[j])) all.RemoveAt(j);
            result.Add(picked);
        }
        return result;
    }

    private static bool Conflicts(Trait a, Trait b)
    {
        bool Pair(Trait x, Trait y) => (a == x && b == y) || (a == y && b == x);
        return Pair(Trait.Cruel,    Trait.Merciful)
            || Pair(Trait.Sadistic, Trait.Merciful)
            || Pair(Trait.Sadistic, Trait.Just)
            || Pair(Trait.Tyrant,   Trait.Just)
            || Pair(Trait.Brave,    Trait.Cowardly)
            || Pair(Trait.Pious,    Trait.Heretic)
            || Pair(Trait.Wise,     Trait.Mad);
    }
}
