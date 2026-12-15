namespace HexStrategyGameApp;

/// <summary>
/// Static race configuration loaded from <c>assets/data/races.json</c>. Plain DTO
/// (POCO with init properties) so System.Text.Json deserializes it directly.
/// Edit the JSON to add/tweak races without recompiling.
/// </summary>
public sealed class RaceDef
{
    public string Name { get; init; } = "";
    /// <summary>RGB triple (0..255). Drives the Civilization filter tint and city icon
    /// color when rendered. Stored as <c>int[]</c> because System.Text.Json
    /// deserializes <c>byte[]</c> as base64 — a JSON array <c>[55, 110, 230]</c>
    /// would throw on parse with byte[].</summary>
    public int[] Color { get; init; } = new[] { 200, 200, 200 };
    /// <summary>Maximum number of fortress-tier capital cities a civ of this race can hold.</summary>
    public int MaxCapitals { get; init; } = 1;
    /// <summary>Tile names this race grows fastest on. Matched against <c>Tile</c> enum names.</summary>
    public string[] TerrainAffinity { get; init; } = Array.Empty<string>();
    /// <summary>If true the race is HARD-locked to <see cref="TerrainAffinity"/>:
    /// it can only spawn, expand, and hold dominion on those biomes (dwarves →
    /// mountains, elves → forests). False = affinity is only a soft growth
    /// bias (humans, evil).</summary>
    public bool StrictTerrain { get; init; } = false;
    /// <summary>Starting Darkness value (0..100). Higher = more inclined to negative cards.</summary>
    public float BaselineDarkness { get; init; } = 10f;
    public float BaseGoldPerTurn { get; init; } = 5f;
    public float BaseGrowthRate { get; init; } = 1f;
    public int StartingPopulation { get; init; } = 200;
    public string Description { get; init; } = "";
    /// <summary>How far each tier of city projects this race's dominion, in hex
    /// distance. Index 0 = village, 1 = city, 2 = castle, 3 = fortress. JSON-tunable
    /// — e.g., Dwarves might project further from mountain holds, Elves smaller but
    /// denser groves. Defaults pick a sane progression that keeps the union of all
    /// city disks from drowning the map.</summary>
    public int[] DominionRadiusByTier { get; init; } = new[] { 2, 3, 5, 8 };

    /// <summary>Multiplier on a city's dominion *into a tile of an affinity terrain*.
    /// 1.0 = no change; &gt;1 = kingdom stretches further along preferred biomes.
    /// Pair with <see cref="HostileRadiusPenalty"/> for asymmetric kingdoms.</summary>
    public float AffinityRadiusBonus { get; init; } = 1.4f;

    /// <summary>Multiplier on dominion into terrain *not* in <see cref="TerrainAffinity"/>.
    /// 1.0 = no penalty; &lt;1 = kingdom retracts away from inhospitable biomes.</summary>
    public float HostileRadiusPenalty { get; init; } = 0.7f;

    /// <summary>Tagging flag: this race is a corrupted / evil-aligned race (Goblin, Orc,
    /// Demon, or a corrupted version of a normal race). Used by city panel rendering
    /// (different label color) and by <see cref="EvilCivConfig.RacePool"/> resolution.</summary>
    public bool IsCorrupted { get; init; } = false;

    /// <summary>Probability (0..1) that a city's spawned ruler is male (Lord) instead
    /// of female (Lady). Default 0.8 — adjust per race in JSON for matriarchal/etc.
    /// flavor (Elves might use 0.5, Dwarves 0.85, etc.).</summary>
    public float LordRatio { get; init; } = 0.8f;

    /// <summary>Number of *separate* civilizations of this race that spawn at world
    /// build. Humans/Dwarves up to 3 (each its own realm with its own diplomacy
    /// matrix entry); Elves canonically locked to 1. Corrupted races get 0 — they
    /// only populate via the evil civ. Tunable in races.json.</summary>
    public int StartingRealms { get; init; } = 1;
}

/// <summary>Initial diplomatic state between two races, loaded from races.json.
/// Symmetric — order of (raceA, raceB) doesn't matter for lookup. If a pair
/// isn't listed in the JSON, the default is (Peace, opinion 0).</summary>
public sealed class RaceRelationDef
{
    public string RaceA { get; init; } = "";
    public string RaceB { get; init; } = "";
    /// <summary>-100 (sworn enemies) … +100 (devoted allies). Drifts during play.</summary>
    public int Opinion { get; init; } = 0;
    /// <summary>String form of <see cref="Stance"/> — case-insensitive. Default "Peace".</summary>
    public string Stance { get; init; } = "Peace";
}

/// <summary>Configuration for the always-spawned evil civilization. Read from the
/// "evilCivilization" key in races.json. The race names listed in
/// <see cref="LeaderRace"/>, <see cref="RacePool"/>, and <see cref="CorruptedPool"/>
/// must exist as entries in the main "races" array.</summary>
public sealed class EvilCivConfig
{
    public string Name { get; init; } = "The Shadow";
    public string LeaderRace { get; init; } = "Demon";
    /// <summary>Cities are seeded with races sampled (weighted) from this pool.</summary>
    public string[] RacePool { get; init; } = new[] { "Goblin", "Orc", "Demon" };
    /// <summary>Corrupted races used for cities that spawn near non-evil civs.</summary>
    public string[] CorruptedPool { get; init; } = new[] { "CorruptedHuman", "CorruptedElf", "CorruptedDwarf" };
    /// <summary>RGB triple for the civ's filter tint and city panel highlight.</summary>
    public int[] Color { get; init; } = new[] { 90, 30, 80 };
    public int CapitalCount { get; init; } = 1;
    public int VillageCount { get; init; } = 7;
    public int VillageSpread { get; init; } = 6;
}

internal sealed class RacesFile
{
    public RaceDef[] Races { get; init; } = Array.Empty<RaceDef>();
    public EvilCivConfig? EvilCivilization { get; init; }
    /// <summary>Initial pairwise diplomatic states. Optional — pairs not listed
    /// default to neutral peace.</summary>
    public RaceRelationDef[] RaceRelations { get; init; } = Array.Empty<RaceRelationDef>();
}
