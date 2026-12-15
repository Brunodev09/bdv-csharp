using BdvEngine;

namespace HexStrategyGameApp;

/// <summary>
/// Pool of medieval-fantasy occupations every Person draws from at birth. Mostly
/// shared across races; a small per-race lean (Dwarves → miners/smiths, Elves →
/// scholars/bowyers, Humans → balanced farmers/merchants, corrupted/evil races →
/// raiders/cultists) adds flavor without splitting the pool entirely.
///
/// Children below adult age get "Child" until they age into a real role; very old
/// persons keep their last occupation (no forced retirement). Adult age threshold
/// is roughly 1/6 of the race's expected lifespan — Humans ~12, Elves ~80, Dwarves
/// ~25 — so Elven adults stay "students" much longer in narrative terms.
/// </summary>
public static class OccupationLibrary
{
    private static readonly string[] Common =
    {
        "Farmer","Farmer","Farmer","Farmer", // farmers dominate medieval populations
        "Baker","Brewer","Cobbler","Tailor","Weaver","Carpenter","Mason","Tanner",
        "Fisher","Hunter","Herder","Shepherd","Miller","Innkeeper","Merchant",
        "Scribe","Healer","Priest","Guard","Soldier","Blacksmith","Stonecutter",
        "Potter","Charcoal-burner","Cooper","Wheelwright","Beekeeper","Vintner",
        "Cartwright","Roofer","Laborer","Servant","Cook","Midwife","Apothecary",
    };

    private static readonly string[] DwarvenLean =
    {
        "Miner","Miner","Smith","Smith","Stonecutter","Runesmith","Brewer","Brewer",
        "Goldsmith","Gemcutter","Forgemaster","Hold-warden","Vault-keeper","Mason",
    };

    private static readonly string[] ElvenLean =
    {
        "Bowyer","Fletcher","Loremaster","Star-watcher","Songweaver","Healer",
        "Glade-warden","Treesinger","Tapestry-weaver","Glass-shaper","Calligrapher",
    };

    private static readonly string[] HumanLean =
    {
        "Knight","Yeoman","Bailiff","Reeve","Tax-collector","Sailor","Caravaner",
        "Fishmonger","Herbalist","Falconer",
    };

    private static readonly string[] EvilLean =
    {
        "Raider","Cultist","Slaver","Torturer","Bone-knapper","Pit-fighter",
        "Shaman","Brood-tender","Skin-stitcher","Warg-handler",
    };

    /// <summary>Roll an occupation appropriate for this race + age. Children get
    /// "Child"; adults get a weighted draw from Common + the race-leaning pool.</summary>
    public static string Roll(SeededRng rng, RaceDef race, int age)
    {
        int adultAge = AdultAge(race);
        if (age < adultAge) return "Child";
        if (age < adultAge + 4 && rng.Next() < 0.35) return "Apprentice";

        var lean = LeanFor(race);
        // Mix common + lean, with lean ~30% of draws so the flavor reads but most
        // citizens still hold the universal trades.
        bool useLean = lean.Length > 0 && rng.Next() < 0.30;
        var pool = useLean ? lean : Common;
        return pool[rng.NextInt(0, pool.Length - 1)];
    }

    private static string[] LeanFor(RaceDef race)
    {
        if (race.IsCorrupted) return EvilLean;
        return race.Name switch
        {
            "Dwarf"  => DwarvenLean,
            "Elf"    => ElvenLean,
            "Human"  => HumanLean,
            "Goblin" => EvilLean,
            "Orc"    => EvilLean,
            "Demon"  => EvilLean,
            _        => System.Array.Empty<string>(),
        };
    }

    /// <summary>Age (in turns/years) at which a person of this race is considered
    /// adult and gets a real occupation. Roughly 1/6 of expected lifespan so it
    /// scales with race longevity (Humans ~12, Dwarves ~33, Elves ~83).</summary>
    public static int AdultAge(RaceDef race) => Math.Max(6, Demographics.ExpectedLifespan(race) / 6);
}
