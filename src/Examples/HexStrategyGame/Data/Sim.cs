using System.Text.Json;
using BdvEngine;

namespace HexStrategyGameApp;

/// <summary>
/// Top-level simulation state — owns loaded race definitions and the active civilizations.
/// Drives the turn loop, dominion computation, and the always-spawned evil civilization.
/// </summary>
public sealed class Sim
{
    public int Turn { get; private set; } = 1;
    public List<RaceDef> Races { get; } = new();
    public EvilCivConfig? EvilConfig { get; private set; }
    /// <summary>Per-(raceA, raceB) starting diplomatic state from races.json. Looked
    /// up by name (case-insensitive) when seeding the diplomacy matrix.</summary>
    public List<RaceRelationDef> RaceRelations { get; } = new();
    public List<Civilization> Civs { get; } = new();
    public List<Entity> Entities { get; } = new();
    /// <summary>Pairwise diplomatic states between every pair of civs. Keyed by
    /// unordered civ-index pair so (A,B) and (B,A) map to the same record.</summary>
    public DiplomacyMatrix Diplomacy { get; } = new();
    /// <summary>Place names ("Westmarch", "Stormhold") already taken by an
    /// existing realm — fed into <see cref="NameLibrary.RealmName"/> so two
    /// realms can't share a name. Reset on each <see cref="BuildFromCivMap"/>.</summary>
    private readonly HashSet<string> _usedRealmPlaces = new();
    /// <summary>Active trade connections between civs. Each route owns a long-lived
    /// <see cref="EntityType.TradeCaravan"/> entity that ferries between its
    /// endpoints; routes survive until either side breaks them or relations
    /// drop to Hostile/War (voluntary only — forceful routes ignore stance).</summary>
    public List<TradeRoute> TradeRoutes { get; } = new();
    public Action<string>? OnLog;
    /// <summary>Map size — set by BuildFromCivMap; needed by spawn helpers.</summary>
    public int MapW { get; private set; }
    public int MapH { get; private set; }
    /// <summary>Default action queue depth maintained by AI (refilled when shorter).</summary>
    public int DefaultQueueDepth = 3;
    /// <summary>Per-turn chance any civ spawns a new wandering Hero (capped at MaxHeroesPerCiv).</summary>
    public float HeroSpawnRate = 0.04f;
    public int MaxHeroesPerCiv = 2;

    public float CityCardSpawnRate = 0.10f;
    public float CivCardSpawnRate = 0.04f;
    public int MaxCardsPerCity = 3;
    public int MaxCardsPerCiv = 2;
    public float DarknessDriftRate = 0.02f;

    /// <summary>Per-turn chance a normal civ tries to dispatch a settler caravan
    /// (subject to having an eligible origin city + the gold/pop budget).</summary>
    public float ExpansionRate = 0.18f;
    /// <summary>Evil civ multiplier on expansion rate + scan radius. >1 = the
    /// shadow grows faster and reaches further than mortal kingdoms.</summary>
    public float EvilExpansionMultiplier = 2.5f;
    /// <summary>How many people a caravan must carry (excluding the envoy). User
    /// requirement: at least 50 settlers in a caravan.</summary>
    public int CaravanMinPassengers = 50;
    /// <summary>Gold cost the dispatching civ pays when sending a caravan. Stops
    /// poor civs from spamming settlers.</summary>
    public float CaravanGoldCost = 30f;
    /// <summary>How many hexes from any owned city the AI scouts when looking for
    /// an expansion target. Evil civ multiplies this by EvilExpansionMultiplier.</summary>
    public int ExpansionScanRadius = 8;

    /// <summary>Optional map callbacks the App wires once after Sim construction.
    /// Used by expansion AI to pick passable, racial-affinity tiles. Without these
    /// the AI silently skips dispatch (e.g., during unit tests with no map).</summary>
    public Func<int, int, string>? TileNameAt;
    public Func<int, int, bool>?  IsPassable;

    /// <summary>Last computed surface dominion map (kept by reference). Border-tension
    /// AI reads this to count shared border tiles between civ pairs. Updated as
    /// a side effect of <see cref="ComputeDominion"/>.</summary>
    public sbyte[]? DomMap;
    /// <summary>Last computed underworld dominion map. Refreshed by ComputeDominion
    /// when called with WorldLayer.Underworld.</summary>
    public sbyte[]? UnderDomMap;

    /// <summary>Per-tile resource type (parallel to the App's tile array). Indexed
    /// as row * MapW + col. Null until <see cref="SeedResources"/> is called.</summary>
    public ResourceType[]? TileResource;
    /// <summary>Remaining amount of the per-tile resource. Decrements as cities
    /// harvest; once 0 the tile yields nothing forever (resources are finite).</summary>
    public int[]? TileResourceAmount;

    /// <summary>Sparsity of cave overlays placed on top of biome resources at
    /// gen time. ~2.5% of passable hexes get a cave; cave type is weighted
    /// (Coal common, Diamond rare).</summary>
    public float CaveDensity = 0.025f;

    /// <summary>How much Food (or Gold) the civ pays per new citizen. Food is
    /// preferred; if exhausted, growth falls back to Gold at 2× cost.</summary>
    public float GrowthFoodCost = 1.0f;
    public float GrowthGoldCost = 2.0f;

    /// <summary>Per-turn growth attempt = max(1, pop * GrowthBaseRate * civ.GrowthRate).
    /// Each attempt either adds a Person (if resources/gold permit) or fizzles.
    /// Cap each city's growth at GrowthMaxPercent of its current pop.</summary>
    public float GrowthBaseRate   = 0.012f;
    public float GrowthMaxPercent = 0.05f;

    /// <summary>Slave-labor harvest bonus — multiplier applied to a city's per-tile
    /// harvest yield when the city has <see cref="City.UseSlaveLabor"/> on. 1.5 = 50%
    /// more yield. Trade-off: slaves don't count toward citizenry growth and the
    /// realm pays a small ongoing diplomatic-opinion penalty with non-evil neighbors.</summary>
    public float SlaveHarvestMultiplier = 1.5f;

    // ── Vampires & infestations ────────────────────────────────────────────
    /// <summary>Per-turn chance any non-evil city without an existing infestation
    /// rolls a fresh one. Higher Darkness raises this proportionally.</summary>
    public float InfestationSpawnChance = 0.010f;
    /// <summary>Per-turn severity growth for an unchecked vampire nest.</summary>
    public int   VampireSeverityGrowth  = 3;
    /// <summary>Persons converted to vampires per tick when a nest is active,
    /// scaled by current severity / 100.</summary>
    public int   VampireConvertsBase    = 3;
    /// <summary>Per-turn severity growth for an unchecked orc undercity.</summary>
    public int   OrcUndercityGrowth     = 2;
    /// <summary>Darkness added to the host civ each turn while an orc undercity is active.</summary>
    public float OrcUndercityDarknessTick = 0.3f;
    /// <summary>How much gold a single Cleanse action costs (multiplied by current
    /// severity / 20). Severity drops by 25 on a successful cleanse.</summary>
    public float CleanseGoldCostPerStep = 6f;
    /// <summary>How many vampire hordes spawn at world build, plus a per-turn
    /// chance to spawn a new one in the wilds.</summary>
    public int   InitialVampireHordes      = 1;
    public float VampireHordeSpawnChance   = 0.008f;
    public int   VampireHordeStartStrength = 40;
    /// <summary>Master switch — when false, NO vampire horde spawns (initial,
    /// per-turn, or from a consumed city) and existing hordes don't move.
    /// Set false to halt the whole vampire-horde system; flip back to re-enable.</summary>
    public bool  VampireHordesEnabled       = false;
    /// <summary>Cap on the strength of a horde rising from a consumed city.
    /// Without this, large cities → giant hordes → exponential cascade.</summary>
    public int   VampireRisenHordeMaxStrength = 90;

    // ── War tunables ───────────────────────────────────────────────────────
    // ── Evil titles ────────────────────────────────────────────────────────────
    /// <summary>Pool of gender-neutral creative titles for capital rulers of evil
    /// civs. One is rolled per evil civ at creation. Avoids "King/Queen" and
    /// "Dark Lord" per the user spec — picks something with menace and flavor.</summary>
    private static readonly string[] EvilCapitalTitles =
    {
        "Dread Tyrant", "Voidcrown", "Black Sovereign", "Necrotyrant",
        "Pale Despot", "Ash Sovereign", "Shadowsworn", "Ironcrown",
        "Wraith-Empyrean", "Hollow Tyrant",
    };

    /// <summary>Per-collapse-turn debuffs once a civ is in <see cref="Civilization.Collapsing"/>
    /// state. Population bleed is ratio-based; gold drain is flat. After
    /// CollapseGracePeriod turns the civ is wiped from the world.</summary>
    public float CollapsePopBleedRatio = 0.08f;
    public float CollapseGoldDrain     = 50f;
    public int   CollapseGracePeriod   = 12;

    /// <summary>Per-shared-border-tile opinion drift each turn. With a typical
    /// 10-tile shared border, a pair drifts -1.0 opinion/turn → ~80 turns from
    /// neutral to War threshold (-80). Multiplied by EvilCivBorderHostility for
    /// pairs involving the evil civ (already locked at War, doesn't matter).</summary>
    public float BorderTensionPerTile = 0.10f;
    /// <summary>Per-turn chance each city of a civ at war auto-recruits a
    /// defending army (in addition to player-driven recruitment).</summary>
    public float WartimeRecruitChance = 0.18f;
    /// <summary>How much each conscripted soldier costs the city in population
    /// when wartime auto-recruit fires. Value is a min-max — actual size jitters.</summary>
    public int WartimeArmyMinSize = 30;
    public int WartimeArmyMaxSize = 70;
    /// <summary>Turns an army must hold an enemy city before it captures it.</summary>
    public int SiegeTurnsToCapture = 4;
    /// <summary>Combat damage absorbed by the *winner* of a same-hex battle.
    /// Loser is annihilated; winner loses this fraction of their strength.</summary>
    public float WinnerCasualtyFraction = 0.35f;
    /// <summary>Casualties (relative to civ's total population) that triggers
    /// peace-proposal AI. 0.10 = once you've lost 10% of your population.</summary>
    public float PeaceCasualtyThreshold = 0.10f;

    /// <summary>How much gold each TradeCaravan delivers per arrival (split between
    /// both endpoints for voluntary; given entirely to evil civ for forceful).</summary>
    public float TradeGoldPerDelivery = 8f;
    /// <summary>How much resource (any one type the source city has) ferries per
    /// trade arrival. Forceful routes ferry 3× as much (extracted, not exchanged).</summary>
    public float TradeResourcePerDelivery = 12f;
    /// <summary>How many Persons evil-civ tribute caravans drag back as slaves
    /// per arrival at the victim's city.</summary>
    public int   TributeSlavesPerArrival = 5;
    /// <summary>Per-turn chance a peace+ pair of civs negotiates a fresh route
    /// (both sides willing). Evil civ uses the forceful variant on its own roll.</summary>
    public float TradeRouteChance = 0.12f;

    private SeededRng _rng = new(0);
    /// <summary>High-frequency noise field used only for the evil civ — drives the
    /// cancerous, irregular dominion shape (per-tile radius multiplier + tendril patches
    /// far from the city body). Recreated on world build so the same seed produces the
    /// same blight pattern.</summary>
    private Noise _evilNoise = new(0);

    public void LoadRaces(string jsonPath)
    {
        if (!File.Exists(jsonPath))
        {
            OnLog?.Invoke($"Sim: races file not found at {jsonPath}");
            return;
        }
        try
        {
            var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var file = JsonSerializer.Deserialize<RacesFile>(File.ReadAllText(jsonPath), opts);
            Races.Clear();
            RaceRelations.Clear();
            if (file?.Races != null) Races.AddRange(file.Races);
            if (file?.RaceRelations != null) RaceRelations.AddRange(file.RaceRelations);
            EvilConfig = file?.EvilCivilization;
            OnLog?.Invoke($"Sim: loaded {Races.Count} race(s), {RaceRelations.Count} race relation(s)" +
                          (EvilConfig != null ? " + evil civ config" : ""));
        }
        catch (Exception ex)
        {
            OnLog?.Invoke($"Sim: failed to load races: {ex.Message}");
        }
    }

    public RaceDef? FindRace(string name)
    {
        foreach (var r in Races)
            if (string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase)) return r;
        return null;
    }

    // ── Multi-realm support ────────────────────────────────────────────────────

    /// <summary>Total realms to spawn at world build = sum of every race's
    /// <see cref="RaceDef.StartingRealms"/>. Drives how many capitals the App
    /// carves on the map. Includes corrupted mortal races (CorruptedHuman/Elf/
    /// Dwarf) if the JSON sets their StartingRealms > 0 — so an "evil dwarf
    /// realm" can spawn from turn 1 with IsEvil + dread title baked in.
    /// Excludes the always-spawned main evil civ (added separately).</summary>
    public int TotalStartingRealms
    {
        get
        {
            int sum = 0;
            foreach (var r in Races) sum += Math.Max(0, r.StartingRealms);
            return sum;
        }
    }

    /// <summary>Map a nation index (as stored in the App's civ map byte) to the
    /// race that owns it. Built from cumulative <see cref="RaceDef.StartingRealms"/>
    /// in load order — e.g., Human=2, Dwarf=2, Elf=1 → 0,1=Human; 2,3=Dwarf; 4=Elf.
    /// Corrupted races participate too (no longer skipped) so a JSON entry with
    /// startingRealms > 0 actually claims slots and spawns realms.</summary>
    public RaceDef? RaceForNation(int nationIdx)
    {
        int idx = nationIdx;
        foreach (var r in Races)
        {
            int n = Math.Max(0, r.StartingRealms);
            if (n <= 0) continue;
            if (idx < n) return r;
            idx -= n;
        }
        return null;
    }

    /// <summary>Initial diplomatic state lookup from JSON. Symmetric. Returns
    /// (Peace, 0) defaults if the pair isn't listed.</summary>
    public (Stance Stance, int Opinion) DefaultRelation(string raceA, string raceB)
    {
        foreach (var rel in RaceRelations)
        {
            bool match = (string.Equals(rel.RaceA, raceA, StringComparison.OrdinalIgnoreCase)
                       && string.Equals(rel.RaceB, raceB, StringComparison.OrdinalIgnoreCase))
                      || (string.Equals(rel.RaceA, raceB, StringComparison.OrdinalIgnoreCase)
                       && string.Equals(rel.RaceB, raceA, StringComparison.OrdinalIgnoreCase));
            if (!match) continue;
            if (!Enum.TryParse<Stance>(rel.Stance, ignoreCase: true, out var st)) st = Stance.Peace;
            return (st, rel.Opinion);
        }
        return (Stance.Peace, 0);
    }

    /// <summary>Initialize/refresh the diplomacy matrix to reflect current civs.
    /// Called at the end of <see cref="BuildFromCivMap"/> and after the evil civ
    /// is spawned. Evil-civ pairs are locked at War / -100. Same-race pairs
    /// (e.g., two human realms) inherit the (raceA == raceB) JSON entry.</summary>
    public void InitializeDiplomacy()
    {
        // No pair starts at War — wars must be EARNED through gameplay (border
        // tension, broken trade, conquest). The starting stances reflect "how
        // they feel about each other" but everyone gets a chance to coexist
        // until tension actually pushes things over the edge.
        //
        // Main evil civ is special: it starts Hostile (deeply unfriendly) but
        // not War, and not Locked — opinion *can* drift (e.g. via forceful
        // trade transfers raising it slightly), so the player can theoretically
        // soften it. Other evil-aligned realms start Hostile too, also unlocked.
        for (int i = 0; i < Civs.Count; i++)
        for (int j = i + 1; j < Civs.Count; j++)
        {
            var a = Civs[i];
            var b = Civs[j];
            var rel = Diplomacy.GetOrCreate(a, b);
            // Mixed alignment (one evil, one not): start Hostile, no war yet.
            if (a.IsEvil != b.IsEvil)
            {
                rel.Stance  = Stance.Hostile;
                rel.Opinion = -55;
                rel.Locked  = false;
            }
            // Both evil: shadow siblings — start Friendly (bilateral trade ok).
            else if (a.IsEvil && b.IsEvil)
            {
                rel.Stance  = Stance.Friendly;
                rel.Opinion = 30;
                rel.Locked  = false;
            }
            // Both mortal: race-pair JSON defaults — but if the JSON happens to
            // declare War, we clamp it up to Tense so the rule "no starting war"
            // is enforced at the data layer too.
            else
            {
                var (st, op) = DefaultRelation(a.Race.Name, b.Race.Name);
                if (st == Stance.War)
                {
                    st = Stance.Tense;
                    op = Math.Max(op, -40);
                }
                rel.Stance  = st;
                rel.Opinion = op;
                rel.Locked  = false;
            }
        }
    }

    /// <summary>Build civilizations from the world's existing _civMap bytes. Each non-zero
    /// cell decodes to (nation, rank) — one Civilization per nation, one City per cell.
    /// Skips corrupted races (those are reserved for the evil civ).</summary>
    public void BuildFromCivMap(byte[] civMap, int mapW, int mapH, int seed,
        Func<int, int, string>? cityNameFn = null,
        byte[]? underCivMap = null)
    {
        _rng = new SeededRng(seed);
        _evilNoise = new Noise(seed ^ 0x5EEDB1A6);
        MapW = mapW; MapH = mapH;
        Civs.Clear();
        Entities.Clear();
        _usedRealmPlaces.Clear(); // fresh world → fresh name registry
        if (Races.Count == 0)
        {
            OnLog?.Invoke("Sim: no races loaded — call LoadRaces first.");
            return;
        }

        // Filter to "good" (non-corrupted) races. Multi-realm support uses
        // RaceForNation to map each nation byte → race based on cumulative
        // StartingRealms (e.g. Human=2, Dwarf=2, Elf=1 → 0,1=Human; 2,3=Dwarf; 4=Elf).
        // Per-race realm count tracks how many realms of a given race have been
        // built so we can name them "Human Realm 1", "Human Realm 2", etc.
        var realmCountByRace = new Dictionary<RaceDef, int>();
        var civsByIndex = new Dictionary<int, Civilization>();
        for (int row = 0; row < mapH; row++)
        for (int col = 0; col < mapW; col++)
        {
            byte v = civMap[row * mapW + col];
            if (v == 0) continue;
            int packed = v - 1;
            int nationIdx = packed / 4;
            int rank = packed % 4;

            if (!civsByIndex.TryGetValue(nationIdx, out var civ))
            {
                var race = RaceForNation(nationIdx);
                if (race == null) continue; // out of allotted realms — skip
                realmCountByRace.TryGetValue(race, out int rc);
                realmCountByRace[race] = rc + 1;
                // Slight color shift per same-race realm so the player can tell two
                // human realms apart on the civilization filter without breaking
                // overall race identity. ±18 jitter on the channel sums.
                int[] color = race.Color;
                if (rc > 0)
                {
                    int shift = (rc % 2 == 0 ? 1 : -1) * (10 + 8 * (rc / 2));
                    color = new[] {
                        Math.Clamp(race.Color[0] + shift,         0, 255),
                        Math.Clamp(race.Color[1] - shift / 2,     0, 255),
                        Math.Clamp(race.Color[2] + (shift / 3),   0, 255),
                    };
                }
                // Corrupted-race realms (CorruptedHuman/Elf/Dwarf with
                // startingRealms > 0) spawn pre-corrupted: IsEvil + Darkness
                // locked at 100 + a dread title rolled from the evil pool.
                // Their citizens still exist as real Persons (the race uses
                // mortal-race name pools, prefixed by the corruption marker).
                bool startsEvil = race.IsCorrupted;
                string titleM = startsEvil
                    ? EvilCapitalTitles[_rng.NextInt(0, EvilCapitalTitles.Length - 1)]
                    : "King";
                string titleF = startsEvil ? titleM : "Queen";
                civ = new Civilization
                {
                    Index = nationIdx,
                    Race = race,
                    Color = color,
                    Name = $"{race.Name} Realm {realmCountByRace[race]}",
                    Darkness = startsEvil ? 100f : race.BaselineDarkness,
                    GrowthRate = race.BaseGrowthRate,
                    IsEvil = startsEvil,
                    CapitalTitleM = titleM,
                    CapitalTitleF = titleF,
                };
                civ.Economy.Gold = 50f;
                civ.Economy.GoldPerTurn = race.BaseGoldPerTurn;
                civsByIndex[nationIdx] = civ;
            }

            int seedPop = civ.Race.StartingPopulation + rank * 50;
            var city = new City
            {
                Col = col, Row = row, Tier = rank, Owner = civ,
                Race = civ.Race,
                Layer = WorldLayer.Surface,
                IsCapital = rank == 3,
                Name = cityNameFn?.Invoke(col, row) ?? $"{civ.Race.Name}-{civ.Cities.Count + 1}",
                // Evil-aligned realms (corrupted human/elf/dwarf) run on slave
                // labor from turn 1 — same rule as the main evil civ.
                UseSlaveLabor = civ.IsEvil,
            };
            // Every soul is a real Person — even evil-aligned mortal realms keep
            // real Inhabitants (so they can later be enslaved by tribute caravans).
            SeedRealCitizens(city, seedPop);
            civ.Cities.Add(city);
        }

        // Underworld pass — attach deep-cavern settlements to the same civs.
        // Same packing scheme (nation*4 + rank + 1). Capitals never spawn in
        // the underworld via worldgen (a realm's capital is always its
        // surface mountain hold); ranks here go 0=village, 1=city, 2=castle.
        if (underCivMap != null)
        {
            for (int row = 0; row < mapH; row++)
            for (int col = 0; col < mapW; col++)
            {
                byte v = underCivMap[row * mapW + col];
                if (v == 0) continue;
                int packed = v - 1;
                int nationIdx = packed / 4;
                int rank = packed % 4;
                if (!civsByIndex.TryGetValue(nationIdx, out var civ)) continue;

                int seedPop = civ.Race.StartingPopulation + rank * 35;
                var city = new City
                {
                    Col = col, Row = row, Tier = rank, Owner = civ,
                    Race = civ.Race,
                    Layer = WorldLayer.Underworld,
                    // Cavern colonies are never the realm capital. The
                    // monarch always sits in the surface mountain seat.
                    IsCapital = false,
                    Name = cityNameFn?.Invoke(col, row) ?? $"{civ.Race.Name}-Deep-{civ.Cities.Count + 1}",
                    UseSlaveLabor = civ.IsEvil,
                };
                SeedRealCitizens(city, seedPop);
                civ.Cities.Add(city);
            }
        }

        Civs.AddRange(civsByIndex.Values.OrderBy(c => c.Index));

        // Phase E: spawn one Lord/Lady per city — every settlement has a ruler.
        foreach (var civ in Civs)
            foreach (var city in civ.Cities)
                SpawnRulerFor(city);

        // Now that monarchs exist, name each realm by race + monarch gender:
        // "Kingdom of <Place>" / "Queendom of <Place>" / "Elves of <Place>".
        // Corrupted-mortal-race realms still get a place-name realm title (the
        // realm's evil status is shown by IsEvil + the dread monarch title,
        // not by the realm name itself).
        foreach (var civ in Civs)
            ApplyRealmName(civ);

        // F-B: every civ starts with one Hero so they're visible from turn 1
        // (otherwise the random-spawn rate takes ~10 turns to put one on the map).
        foreach (var civ in Civs) SpawnHeroFor(civ);

        // Seed pairwise diplomacy from race-relation defaults in races.json. Evil
        // civ (added later via SpawnEvilCiv) re-runs InitializeDiplomacy to lock
        // its War rows in place.
        InitializeDiplomacy();

        OnLog?.Invoke($"Sim: built {Civs.Count} civ(s), {Civs.Sum(c => c.Cities.Count)} city total, " +
                      $"{Entities.Count} entity(ies)");
    }

    /// <summary>Always spawn the evil civilization. Picks a hex far from existing capitals
    /// in evil-affinity terrain (lava / arid mountains / desert rocks) for the capital,
    /// then scatters villages in a small radius. Each city's race is sampled from the
    /// evil pool (Goblin/Orc/Demon weighted) so the civ holds mixed populations.</summary>
    public void SpawnEvilCiv(byte[] civMap, int mapW, int mapH,
        Func<int, int, string> tileNameAt,
        Func<int, int, bool> isPassable)
    {
        if (EvilConfig == null) { OnLog?.Invoke("Sim: no evilCivilization in races.json"); return; }
        var leader = FindRace(EvilConfig.LeaderRace);
        if (leader == null) { OnLog?.Invoke($"Sim: evil leader race '{EvilConfig.LeaderRace}' not found"); return; }

        // Resolve race pool to actual RaceDefs (entries listed multiple times = weighted).
        var pool = new List<RaceDef>();
        foreach (var name in EvilConfig.RacePool)
        {
            var r = FindRace(name);
            if (r != null) pool.Add(r);
        }
        if (pool.Count == 0) pool.Add(leader);

        // Find a candidate capital tile: prefer LavaMountain / AridMountains / DesertRocks,
        // far from existing capitals.
        var preferredTiles = new HashSet<string> { "LavaMountain", "AridMountains", "DesertRocks", "DenseSnowyMountains" };
        var existingCapitalPositions = Civs.SelectMany(c => c.Capitals).Select(c => (c.Col, c.Row)).ToList();

        int bestCol = -1, bestRow = -1;
        float bestScore = -1;
        for (int attempt = 0; attempt < 4000; attempt++)
        {
            int c = _rng.NextInt(8, mapW - 8);
            int r = _rng.NextInt(8, mapH - 8);
            if (!isPassable(c, r)) continue;
            string tname = tileNameAt(c, r);
            float score = preferredTiles.Contains(tname) ? 2.0f : 0.5f;
            // Prefer far from other capitals.
            float minDist = float.MaxValue;
            foreach (var (cc, cr) in existingCapitalPositions)
            {
                float d = MathF.Sqrt((cc - c) * (cc - c) + (cr - r) * (cr - r));
                if (d < minDist) minDist = d;
            }
            score += MathF.Min(minDist, 40f);
            if (score > bestScore) { bestScore = score; bestCol = c; bestRow = r; }
        }
        if (bestCol < 0) { OnLog?.Invoke("Sim: couldn't find evil capital location"); return; }

        int evilIdx = Civs.Count == 0 ? 0 : Civs.Max(c => c.Index) + 1;
        // Pick a creative gender-neutral title for the evil civ's capital ruler.
        string evilTitle = EvilCapitalTitles[_rng.NextInt(0, EvilCapitalTitles.Length - 1)];
        var evilCiv = new Civilization
        {
            Index = evilIdx,
            Race = leader,
            Color = EvilConfig.Color,
            Name = EvilConfig.Name,
            Darkness = 100f,
            GrowthRate = leader.BaseGrowthRate,
            IsEvil = true,
            IsMainEvil = true,
            CapitalTitleM = evilTitle,
            CapitalTitleF = evilTitle, // gender-neutral for evil
        };
        evilCiv.Economy.Gold = 100f;
        evilCiv.Economy.GoldPerTurn = leader.BaseGoldPerTurn;

        // Capital city. Evil civ uses the abstract counter — no real citizens.
        // Slavery is the evil civ's labor model — every city has it on by default.
        var capRace = leader;
        var evilCapital = new City
        {
            Col = bestCol, Row = bestRow, Tier = 3,
            Owner = evilCiv, Race = capRace, IsCapital = true,
            Name = $"{evilCiv.Name} — {capRace.Name} Throne",
            UseSlaveLabor = true,
        };
        evilCapital.SetAbstractPopulation(capRace.StartingPopulation + 150);
        evilCiv.Cities.Add(evilCapital);

        // Surrounding villages with mixed races.
        int spread = Math.Max(2, EvilConfig.VillageSpread);
        int villagesPlaced = 0;
        for (int attempt = 0; attempt < EvilConfig.VillageCount * 30 && villagesPlaced < EvilConfig.VillageCount; attempt++)
        {
            int dc = _rng.NextInt(-spread, spread);
            int dr = _rng.NextInt(-spread, spread);
            int c = bestCol + dc, r = bestRow + dr;
            if (c < 1 || r < 1 || c >= mapW - 1 || r >= mapH - 1) continue;
            if (!isPassable(c, r)) continue;
            // Avoid overlap with existing cities (any civ, including evil).
            if (CityAt(c, r) != null) continue;

            var race = pool[_rng.NextInt(0, pool.Count - 1)];
            var camp = new City
            {
                Col = c, Row = r, Tier = 0,
                Owner = evilCiv, Race = race, IsCapital = false,
                Name = $"{race.Name} Camp",
                UseSlaveLabor = true,
            };
            camp.SetAbstractPopulation(race.StartingPopulation);
            evilCiv.Cities.Add(camp);
            villagesPlaced++;
        }

        Civs.Add(evilCiv);
        foreach (var city in evilCiv.Cities) SpawnRulerFor(city);
        SpawnHeroFor(evilCiv);
        // Re-seed the diplomacy matrix so the new evil civ gets its War-locked
        // rows against every other civ.
        InitializeDiplomacy();
        // Phase C: seed the world with a couple of free-roaming vampire hordes
        // so the wilds feel dangerous from turn 1.
        for (int i = 0; i < InitialVampireHordes; i++) SpawnVampireHorde();
        OnLog?.Invoke($"Sim: spawned {evilCiv.Name} ({evilCiv.Cities.Count} settlement(s))");
    }

    /// <summary>Create a Lord/Lady for a city (called on world build + on new-city events).
    /// Uses the city's race for naming + LordRatio for gender, anchored at the city tile.</summary>
    public Entity SpawnRulerFor(City city)
    {
        var race = city.Race ?? city.Owner.Race;
        bool isMale = (float)_rng.Next() < race.LordRatio;
        var gender = isMale ? Gender.Male : Gender.Female;
        var (fn, sn) = NameLibrary.PickName(_rng, race, gender);
        var e = new Entity
        {
            Type = isMale ? EntityType.Lord : EntityType.Lady,
            Gender = gender,
            FirstName = fn, Surname = sn,
            Race = race, Owner = city.Owner,
            Col = city.Col, Row = city.Row,
            // Rulers live on their city's layer — surface lord for a surface
            // city, underworld lord for a deep-cavern hold.
            Layer = city.Layer,
            AnchorCity = city,
            Strength = 1,
            TurnSpawned = Turn,
        };
        e.Traits.AddRange(TraitInfo.RollSet(_rng));
        // Award an immediate trait-derived epithet (no deed needed for some).
        EpithetLibrary.Award(e, Turn);
        TopUpQueue(e);
        Entities.Add(e);
        return e;
    }

    /// <summary>Roll a wandering Hero for the civ. Hero spawns at a random city tile
    /// (its starting city), moves around the map via its action queue. Capped per civ.</summary>
    public Entity? SpawnHeroFor(Civilization civ)
    {
        if (civ.Cities.Count == 0) return null;
        int currentHeroes = Entities.Count(e => e.Owner == civ && e.Type == EntityType.Hero);
        if (currentHeroes >= MaxHeroesPerCiv) return null;

        // Step 1: try to PROMOTE an adult citizen from the civ's population.
        // Heroes don't appear from thin air anymore — a real Person picks up
        // arms, leaves the city's Inhabitants list, and becomes the hero.
        // Skips children, the enslaved, and the vampiric.
        City? recruitCity = null;
        Person? recruit = null;
        // Iterate cities largest-first so a 200-pop capital gets tapped before
        // a 50-pop village.
        var citiesBig = civ.Cities.OrderByDescending(c => c.Population).ToList();
        foreach (var city in citiesBig)
        {
            if (city.Inhabitants == null) continue;
            int adultAge = Demographics.AdultAge(city.Race ?? civ.Race);
            for (int i = 0; i < city.Inhabitants.Count; i++)
            {
                var p = city.Inhabitants[i];
                if (p.Age < adultAge) continue;
                if (p.IsVampire || p.IsSlave) continue;
                recruit = p; recruitCity = city;
                break;
            }
            if (recruit != null) break;
        }

        // Pick spawn city + name + identity. Promoted hero keeps their full
        // identity (name, race, gender). Abstract (main-evil) civ falls back
        // to a freshly-rolled name from the race pool.
        City origin;
        Gender gender;
        string fn, sn;
        RaceDef race;
        string promoteLog;
        if (recruit != null && recruitCity != null)
        {
            origin = recruitCity;
            gender = recruit.Gender;
            fn = recruit.FirstName;
            sn = recruit.Surname;
            race = recruit.Race;
            promoteLog = $"T{Turn}: ⚔ {recruit.Race.Name} {recruit.Occupation} {recruit.FullName} (age {recruit.Age}) takes up arms — Hero of {civ.Name}";
            // Pull them out of the citizenry — they're a hero now, not a citizen.
            recruitCity.Inhabitants!.Remove(recruit);
        }
        else
        {
            // Abstract fallback (main evil civ). Pick race from city pool, roll a name.
            race = civ.Race;
            if (civ.IsEvil)
            {
                var pool = civ.Cities.Select(c => c.Race ?? civ.Race).ToList();
                race = pool[_rng.NextInt(0, pool.Count - 1)];
            }
            bool isMale = (float)_rng.Next() < race.LordRatio;
            gender = isMale ? Gender.Male : Gender.Female;
            (fn, sn) = NameLibrary.PickName(_rng, race, gender);
            origin = civ.Capitals.FirstOrDefault() ?? civ.Cities[0];
            promoteLog = $"T{Turn}: ⚔ {race.Name} {(gender == Gender.Male ? "warrior" : "warrior")} {fn} {sn} answers the call — Hero of {civ.Name}";
        }

        // Spawn one hex adjacent to the origin city so the hero icon isn't
        // hidden under the larger white settlement marker.
        int[][] dc = { new[] { 1, -1, 0, -1, 0, -1 }, new[] { 1, -1, 1, 0, 1, 0 } };
        int[]   dr = { 0, 0, -1, -1, 1, 1 };
        int spawnCol = origin.Col, spawnRow = origin.Row;
        for (int tries = 0; tries < 12; tries++)
        {
            int k = _rng.NextInt(0, 5);
            int nc = origin.Col + dc[origin.Row & 1][k];
            int nr = origin.Row + dr[k];
            if ((uint)nc < MapW && (uint)nr < MapH) { spawnCol = nc; spawnRow = nr; break; }
        }
        var e = new Entity
        {
            Type = EntityType.Hero,
            Gender = gender,
            FirstName = fn, Surname = sn,
            Race = race, Owner = civ,
            Col = spawnCol, Row = spawnRow,
            AnchorCity = null,
            Strength = 1,
            TurnSpawned = Turn,
        };
        e.Traits.AddRange(TraitInfo.RollSet(_rng));
        EpithetLibrary.Award(e, Turn);
        TopUpQueue(e);
        Entities.Add(e);
        OnLog?.Invoke(promoteLog);
        return e;
    }

    /// <summary>Refill an entity's action queue up to <see cref="DefaultQueueDepth"/>.</summary>
    public void TopUpQueue(Entity e)
    {
        while (e.ActionQueue.Count < DefaultQueueDepth)
            e.ActionQueue.Add(ActionLibrary.Roll(_rng, e.Type));
    }

    /// <summary>Recruit an Army from a city's population. Drains the city by `strength`
    /// pop and spawns an Army entity at the city tile, owned by the city's civ.
    /// Returns null if the city doesn't have enough pop. Cap strength at 50% of pop
    /// so cities can't suicide.</summary>
    public Entity? RecruitArmy(City city, int requestedStrength)
    {
        int max = city.Population / 2;
        int strength = Math.Min(requestedStrength, max);
        if (strength <= 0) return null;
        // Drain real citizens (preferring adults) for non-evil cities; evil civs
        // just decrement the abstract counter.
        AdjustCityPopulation(city, -strength, "Conscripted");
        var race = city.Race ?? city.Owner.Race;
        bool isMale = (float)_rng.Next() < race.LordRatio;
        var gender = isMale ? Gender.Male : Gender.Female;
        var (fn, sn) = NameLibrary.PickName(_rng, race, gender);
        var e = new Entity
        {
            Type = EntityType.Army,
            Gender = gender,
            FirstName = $"{(isMale ? "Captain" : "Captain")} {fn}",
            Surname = sn,
            Race = race, Owner = city.Owner,
            Col = city.Col, Row = city.Row,
            AnchorCity = null,
            Strength = strength,
        };
        TopUpQueue(e);
        Entities.Add(e);
        OnLog?.Invoke($"T{Turn} {city.Name}: recruited {e.TypeLabel} {e.FullName} ({strength} strong)");
        return e;
    }

    // ── Vampire hordes & infestations ──────────────────────────────────────────

    /// <summary>Spawn a wandering Vampire Horde at a random passable hex far
    /// from existing cities. Ownerless undead — hostile to all civs equally.
    /// Uses <see cref="EntityType.VampireHorde"/> with no civ; uses the first
    /// loaded race purely as a name-pool source.</summary>
    public Entity? SpawnVampireHorde()
    {
        if (!VampireHordesEnabled) return null;
        if (TileNameAt == null || IsPassable == null) return null;
        int col = -1, row = -1;
        for (int tries = 0; tries < 200; tries++)
        {
            int c = _rng.NextInt(2, MapW - 3);
            int r = _rng.NextInt(2, MapH - 3);
            if (!IsPassable(c, r)) continue;
            // Far from any city.
            float minD = float.MaxValue;
            foreach (var civ in Civs)
                foreach (var city in civ.Cities)
                {
                    float d = HexDistance(c, r, city.Col, city.Row);
                    if (d < minD) minD = d;
                }
            if (minD < 4) continue;
            col = c; row = r; break;
        }
        if (col < 0) return null;

        var nameRace = Races.FirstOrDefault(r => !r.IsCorrupted) ?? Races.FirstOrDefault();
        string baseName = nameRace != null
            ? NameLibrary.PickName(_rng, nameRace, Gender.Male).FirstName
            : "Strigoi";

        var horde = new Entity
        {
            Type = EntityType.VampireHorde,
            Gender = Gender.Male,
            FirstName = baseName,
            Surname = "the Strigoi",
            // No civ owner — vampire hordes are wilds. We attach a placeholder
            // owner (the main evil civ) so legacy code paths that read .Owner
            // don't NRE; the AI gates on Type == VampireHorde to know they're
            // independent. Falls back to first civ if no evil exists yet.
            Owner = Civs.FirstOrDefault(c => c.IsMainEvil) ?? Civs.FirstOrDefault()!,
            Race = nameRace ?? Races[0],
            Col = col, Row = row,
            Strength = VampireHordeStartStrength,
            TurnSpawned = Turn,
        };
        Entities.Add(horde);
        OnLog?.Invoke($"T{Turn}: 🦇 A Vampire Horde rises in the wilds at ({col},{row})");
        return horde;
    }

    /// <summary>Move every Vampire Horde one hex toward the nearest non-evil
    /// city. On arrival, drains population + plants/escalates a VampireNest
    /// infestation. Engaged armies fight back via the normal battle resolver
    /// (vampires count as Hostile to all civs through a special-case rule).</summary>
    private void MoveVampireHordesTick()
    {
        if (!VampireHordesEnabled) return;
        for (int i = Entities.Count - 1; i >= 0; i--)
        {
            var e = Entities[i];
            if (e.Type != EntityType.VampireHorde) continue;

            // Find nearest non-evil city.
            City? target = null;
            float bestD = float.MaxValue;
            foreach (var civ in Civs)
            {
                if (civ.IsEvil) continue; // hordes ignore evil civs (allied chaos)
                foreach (var city in civ.Cities)
                {
                    float d = HexDistance(e.Col, e.Row, city.Col, city.Row);
                    if (d < bestD) { bestD = d; target = city; }
                }
            }
            if (target == null) continue;

            if (e.Col == target.Col && e.Row == target.Row)
            {
                // Drain pop + escalate vampire infestation, then move ONE hex
                // away (random direction) so the horde doesn't squat on the
                // city draining it every turn — that was extinction-level.
                int drain = Math.Min(8, target.Population / 12);
                if (drain > 0) AdjustCityPopulation(target, -drain, "Vampire raid");
                EscalateInfestation(target, InfestationType.VampireNest, 8);
                OnLog?.Invoke($"T{Turn}: 🦇 {e.FullName} ravages {target.Name} (-{drain}, vampire nest grows)");
                e.Strength = Math.Min(300, e.Strength + drain);
                // Wander one hex out so they have to walk back to attack again.
                int[][] wdc = { new[] { 1, -1, 0, -1, 0, -1 }, new[] { 1, -1, 1, 0, 1, 0 } };
                int[]   wdr = { 0, 0, -1, -1, 1, 1 };
                for (int tries = 0; tries < 6; tries++)
                {
                    int k = _rng.NextInt(0, 5);
                    int nc = e.Col + wdc[e.Row & 1][k];
                    int nr = e.Row + wdr[k];
                    if ((uint)nc < MapW && (uint)nr < MapH
                        && (IsPassable == null || IsPassable(nc, nr)))
                    { e.Col = nc; e.Row = nr; break; }
                }
                continue;
            }

            // Greedy step toward target.
            int[][] dc = { new[] { 1, -1, 0, -1, 0, -1 }, new[] { 1, -1, 1, 0, 1, 0 } };
            int[]   dr = { 0, 0, -1, -1, 1, 1 };
            int bestC = e.Col, bestR = e.Row;
            float bestStepD = HexDistance(e.Col, e.Row, target.Col, target.Row);
            for (int k = 0; k < 6; k++)
            {
                int nc = e.Col + dc[e.Row & 1][k];
                int nr = e.Row + dr[k];
                if ((uint)nc >= MapW || (uint)nr >= MapH) continue;
                if (IsPassable != null && !IsPassable(nc, nr)) continue;
                float d = HexDistance(nc, nr, target.Col, target.Row);
                if (d < bestStepD) { bestStepD = d; bestC = nc; bestR = nr; }
            }
            e.Col = bestC; e.Row = bestR;
        }
    }

    /// <summary>Combat resolution patch for vampire hordes: any army on the
    /// same hex as a horde fights it (hordes are Hostile to all). Run before
    /// the regular battle pass so a horde caught with an army resolves like
    /// a normal battle (winner takes casualties, loser destroyed).</summary>
    private void ResolveVampireBattlesTick()
    {
        for (int i = Entities.Count - 1; i >= 0; i--)
        {
            var horde = Entities[i];
            if (horde.Type != EntityType.VampireHorde) continue;
            // Find any army on the same hex.
            Entity? defender = null;
            foreach (var e in Entities)
            {
                if (e == horde) continue;
                if (e.Type != EntityType.Army) continue;
                if (e.Col != horde.Col || e.Row != horde.Row) continue;
                defender = e; break;
            }
            if (defender == null) continue;
            ResolveBattle(horde, defender);
        }
        Entities.RemoveAll(e =>
            (e.Type == EntityType.VampireHorde || e.Type == EntityType.Army) && e.Strength <= 0);
    }

    /// <summary>Add to or create an infestation of the given type on this city.
    /// Severity climbs by <paramref name="amount"/>, capped at 100.</summary>
    public void EscalateInfestation(City city, InfestationType type, int amount)
    {
        var existing = city.Infestations.FirstOrDefault(x => x.Type == type);
        if (existing == null)
        {
            existing = new Infestation { Type = type, Severity = 0, TurnAppeared = Turn };
            city.Infestations.Add(existing);
            OnLog?.Invoke($"T{Turn}: 🩸 {InfestationInfo.DisplayName(type)} appears in {city.Name}");
        }
        existing.Severity = Math.Min(100, existing.Severity + amount);
    }

    /// <summary>Player/AI cleanse action — pay gold proportional to severity to
    /// knock 25 points off. Returns true if successful.</summary>
    public bool CleanseInfestation(City city, Infestation inf)
    {
        var civ = city.Owner;
        float cost = CleanseGoldCostPerStep * (inf.Severity / 20f + 1f);
        if (civ.Economy.Gold < cost) return false;
        civ.Economy.Gold -= cost;
        inf.Severity = Math.Max(0, inf.Severity - 25);
        OnLog?.Invoke($"T{Turn}: 🛡 {city.Name} cleanses {InfestationInfo.DisplayName(inf.Type)} (-25 sev, -{cost:F0}g)");
        if (inf.Severity <= 0) city.Infestations.Remove(inf);
        return true;
    }

    /// <summary>Per-turn pass: roll for new infestations on non-evil cities;
    /// grow existing ones; apply per-type effects (vampire conversion, undercity
    /// darkness tick, eruptions, city-consumption); roll for fresh wandering
    /// vampire hordes in the wilds.</summary>
    private void InfestationTick()
    {
        // Spawn new infestations.
        foreach (var civ in Civs)
        {
            if (civ.IsEvil) continue;
            foreach (var city in civ.Cities)
            {
                if (city.Infestations.Count > 0) continue;
                float chance = InfestationSpawnChance * (1f + civ.Darkness / 100f);
                if (_rng.Next() > chance) continue;
                // 50/50 between vampire nest and orc undercity — but when
                // vampire hordes are disabled, never seed a VampireNest (it
                // would otherwise grow to 100 and birth a horde anyway).
                var type = !VampireHordesEnabled
                    ? InfestationType.OrcUndercity
                    : (_rng.Next() < 0.5 ? InfestationType.VampireNest
                                         : InfestationType.OrcUndercity);
                EscalateInfestation(city, type, 12);
            }
        }

        // Grow + apply effects. ApplyInfestationEffects can mutate the city's
        // infestation list (vampire-consumed branch calls Clear) and even remove
        // the city from its civ — so we (a) snapshot via Remove(inf) by reference
        // instead of RemoveAt(i), and (b) bail out early once the city is gone.
        foreach (var civ in Civs.ToList())
        foreach (var city in civ.Cities.ToList())
        {
            for (int i = city.Infestations.Count - 1; i >= 0; i--)
            {
                var inf = city.Infestations[i];
                inf.Severity = Math.Min(100, inf.Severity + GrowthFor(inf.Type));
                ApplyInfestationEffects(city, inf);
                // Vampire consumption removes the city outright — stop iterating
                // its infestations because the list (and the city) are gone.
                if (!civ.Cities.Contains(city)) break;
                if (inf.Severity <= 0) city.Infestations.Remove(inf);
            }
        }

        // Spawn new wandering vampire hordes occasionally.
        if (_rng.Next() < VampireHordeSpawnChance) SpawnVampireHorde();
    }

    private int GrowthFor(InfestationType t) => t switch
    {
        InfestationType.VampireNest  => VampireSeverityGrowth,
        InfestationType.OrcUndercity => OrcUndercityGrowth,
        _                            => 0,
    };

    private void ApplyInfestationEffects(City city, Infestation inf)
    {
        var civ = city.Owner;
        switch (inf.Type)
        {
            case InfestationType.VampireNest:
                // Master kill-switch: with vampire hordes disabled, a nest
                // does nothing and is cleaned up (covers any pre-existing or
                // save-loaded nests so no horde can ever rise).
                if (!VampireHordesEnabled) { inf.Severity = 0; break; }
                // Convert N citizens → vampires, scaling with severity.
                if (city.Inhabitants != null)
                {
                    int converts = Math.Max(1, (int)(VampireConvertsBase * (inf.Severity / 50f)));
                    int turned = 0;
                    for (int i = city.Inhabitants.Count - 1; i >= 0 && turned < converts; i--)
                    {
                        var p = city.Inhabitants[i];
                        if (p.IsVampire) continue;
                        p.IsVampire = true;
                        p.TurnedTurn = Turn;
                        turned++;
                    }
                }
                // City consumed at max severity → spawn a fresh vampire horde.
                // Strength is capped by VampireRisenHordeMaxStrength so a big
                // city doesn't birth an extinction-tier horde.
                if (inf.Severity >= 100)
                {
                    OnLog?.Invoke($"T{Turn}: 🦇 {city.Name} CONSUMED — its dead rise as a vampire horde");
                    int risenStrength = Math.Min(VampireRisenHordeMaxStrength,
                                                 Math.Max(40, city.Population));
                    var horde = new Entity
                    {
                        Type = EntityType.VampireHorde,
                        Gender = Gender.Male,
                        FirstName = city.Name,
                        Surname = "the Risen",
                        Owner = Civs.FirstOrDefault(c => c.IsMainEvil) ?? civ,
                        Race = city.Race ?? civ.Race,
                        Col = city.Col, Row = city.Row,
                        Strength = risenStrength,
                        TurnSpawned = Turn,
                    };
                    Entities.Add(horde);
                    // Wipe the city.
                    civ.Cities.Remove(city);
                    Entities.RemoveAll(e => e.AnchorCity == city);
                    city.Infestations.Clear();
                    inf.Severity = 0;
                }
                break;

            case InfestationType.OrcUndercity:
                // Tick civ darkness up — the undercity festers below.
                if (!civ.IsEvil) civ.Darkness = MathF.Max(0f, civ.Darkness + OrcUndercityDarknessTick);
                // At max severity the undercity erupts: orc army on the surface,
                // infestation dies (it's been "used").
                if (inf.Severity >= 100)
                {
                    OnLog?.Invoke($"T{Turn}: 🪓 ORC ERUPTION at {city.Name} — undercity bursts to the surface");
                    var orcRace = FindRace("Orc") ?? city.Race ?? civ.Race;
                    var horde = new Entity
                    {
                        Type = EntityType.Army,
                        Gender = Gender.Male,
                        FirstName = "Captain Skartooth", Surname = "of the Underdark",
                        Owner = Civs.FirstOrDefault(c => c.IsMainEvil) ?? civ,
                        Race = orcRace,
                        Col = city.Col, Row = city.Row,
                        Strength = 80 + _rng.NextInt(0, 40),
                        TurnSpawned = Turn,
                    };
                    Entities.Add(horde);
                    inf.Severity = 0;
                }
                break;
        }
    }

    // ── War system ─────────────────────────────────────────────────────────────

    /// <summary>Per-turn border-tension drift. For each pair of civs that share at
    /// least one adjacent dom-map border, opinion drifts down proportional to
    /// the shared border length. Big shared borders + already-cool relations
    /// → quick slide into Hostile/War. No-op for evil-civ pairs (already locked).</summary>
    private void BorderTensionTick()
    {
        if (DomMap == null) return;
        // Count shared border tiles per (civA.Index, civB.Index) unordered pair.
        var counts = new Dictionary<(int, int), int>();
        for (int row = 0; row < MapH; row++)
        for (int col = 0; col < MapW; col++)
        {
            sbyte a = DomMap[row * MapW + col];
            if (a < 0) continue;
            // Right neighbor + down neighbor (covers each pair once on the grid).
            int[][] dc = { new[] { 1, 0, -1 }, new[] { 1, 1, 0 } };
            int[]   dr = { 0, 1, 1 };
            for (int k = 0; k < 3; k++)
            {
                int nc = col + dc[row & 1][k], nr = row + dr[k];
                if ((uint)nc >= MapW || (uint)nr >= MapH) continue;
                sbyte b = DomMap[nr * MapW + nc];
                if (b < 0 || b == a) continue;
                var key = a < b ? (a, (int)b) : (b, (int)a);
                counts.TryGetValue(key, out int cur);
                counts[key] = cur + 1;
            }
        }
        foreach (var kv in counts)
        {
            var (i, j) = kv.Key;
            if (i >= Civs.Count || j >= Civs.Count) continue;
            var a = Civs[i]; var b = Civs[j];
            var rel = Diplomacy.GetOrCreate(a, b);
            if (rel.Locked) continue; // evil pairs already at war
            // Negative drift; round to ints. Larger border = faster decay.
            int drop = (int)MathF.Ceiling(kv.Value * BorderTensionPerTile);
            rel.Adjust(-drop);
        }

        // After drift, promote any pair that hit -80 to active War (sets
        // TurnWarStarted so casualty/peace logic anchors to a turn).
        foreach (var kv in Diplomacy.All)
        {
            var rel = kv.Value;
            if (rel.Stance == Stance.War && rel.TurnWarStarted < 0)
            {
                rel.TurnWarStarted = Turn;
                if (kv.Key.Item1 < Civs.Count && kv.Key.Item2 < Civs.Count)
                    OnLog?.Invoke($"T{Turn}: ⚔ WAR — {Civs[kv.Key.Item1].Name} vs {Civs[kv.Key.Item2].Name}");
            }
        }
    }

    /// <summary>Wartime auto-recruit: each city of a civ at war with anyone has
    /// a per-turn chance to spawn a defending army. Boosts the world's combat
    /// activity once relations break down.</summary>
    private void WartimeRecruitTick()
    {
        foreach (var civ in Civs)
        {
            bool atWarSomewhere = false;
            foreach (var other in Civs)
            {
                if (other == civ) continue;
                var rel = Diplomacy.Get(civ, other);
                if (rel != null && rel.Stance == Stance.War) { atWarSomewhere = true; break; }
            }
            if (!atWarSomewhere) continue;
            // Guarantee every realm at war visibly mobilizes: if it has no
            // army yet, muster one immediately from its largest city (the
            // Shadow looks busier only because it has many cities + orc
            // eruptions — this makes mortal realms answer the call too).
            bool hasArmy = false;
            foreach (var e in Entities)
                if (e.Owner == civ && e.Type == EntityType.Army) { hasArmy = true; break; }
            if (!hasArmy)
            {
                City? big = null; int bestPop = 0;
                foreach (var c in civ.Cities)
                    if (c.Population > bestPop && c.Population >= WartimeArmyMinSize + 50)
                    { bestPop = c.Population; big = c; }
                if (big != null)
                    RecruitArmy(big, _rng.NextInt(WartimeArmyMinSize, WartimeArmyMaxSize));
            }
            foreach (var city in civ.Cities)
            {
                if (city.Population < WartimeArmyMinSize + 50) continue;
                if (_rng.Next() > WartimeRecruitChance) continue;
                int size = _rng.NextInt(WartimeArmyMinSize, WartimeArmyMaxSize);
                RecruitArmy(city, size);
            }
        }
    }

    /// <summary>Effective combat strength of an army on a hex = its base Strength
    /// + sum of friendly Hero strengths on the same hex (per the user's spec:
    /// heroes join the war and add their strength to armies). Heroes have low
    /// flat Strength of 1 by default; this is a scaffold for richer hero stats.</summary>
    private int EffectiveStrength(Entity army)
    {
        int s = army.Strength;
        foreach (var e in Entities)
        {
            if (e == army) continue;
            if (e.Owner != army.Owner) continue;
            if (e.Type != EntityType.Hero) continue;
            if (e.Col != army.Col || e.Row != army.Row) continue;
            // Heroes contribute a flat boost (placeholder — can be tied to stats later)
            s += 25;
        }
        return s;
    }

    /// <summary>Resolve combat for every hex that contains armies of opposing
    /// (at-war) civs. Higher effective strength wins; loser is annihilated;
    /// winner takes <see cref="WinnerCasualtyFraction"/> casualties. Updates
    /// <see cref="RelationState.CasualtiesA"/>/B for the war's peace AI.</summary>
    private void ResolveBattlesTick()
    {
        // Group armies by hex.
        var byHex = new Dictionary<(int, int), List<Entity>>();
        foreach (var e in Entities)
        {
            if (e.Type != EntityType.Army) continue;
            var k = (e.Col, e.Row);
            if (!byHex.TryGetValue(k, out var list)) { list = new(); byHex[k] = list; }
            list.Add(e);
        }
        foreach (var kv in byHex)
        {
            var armies = kv.Value;
            if (armies.Count < 2) continue;
            // Find any pair of opposing-civ armies; resolve until cell has at
            // most one civ's armies.
            bool changed = true;
            while (changed)
            {
                changed = false;
                Entity? a = null, b = null;
                for (int i = 0; i < armies.Count && b == null; i++)
                {
                    if (armies[i].Strength <= 0) continue;
                    for (int j = i + 1; j < armies.Count; j++)
                    {
                        if (armies[j].Strength <= 0) continue;
                        if (armies[i].Owner == armies[j].Owner) continue;
                        var rel = Diplomacy.Get(armies[i].Owner, armies[j].Owner);
                        if (rel == null) continue;
                        // Battle on Hostile or War (not Tense — armies just stare).
                        if (rel.Stance > Stance.Hostile) continue;
                        a = armies[i]; b = armies[j]; break;
                    }
                }
                if (a == null || b == null) break;
                ResolveBattle(a, b);
                changed = true;
                armies.RemoveAll(x => x.Strength <= 0);
            }
        }
        // Sweep dead armies out of Entities.
        Entities.RemoveAll(e => e.Type == EntityType.Army && e.Strength <= 0);
    }

    private void ResolveBattle(Entity a, Entity b)
    {
        RecentBattles.Add((a.Col, a.Row, a.Layer));
        int sa = EffectiveStrength(a);
        int sb = EffectiveStrength(b);
        Entity winner, loser;
        int winnerS, loserS;
        if (sa >= sb) { winner = a; loser = b; winnerS = sa; loserS = sb; }
        else          { winner = b; loser = a; winnerS = sb; loserS = sa; }
        int winnerCasualties = (int)MathF.Ceiling(winner.Strength * WinnerCasualtyFraction
                                * (loserS / (float)Math.Max(1, winnerS)));
        winner.Strength = Math.Max(0, winner.Strength - winnerCasualties);
        int loserCasualties = loser.Strength;
        loser.Strength = 0;

        // Deed credit: armies win battles, but the heroes participating share
        // the glory (epithets like "the Bold" require BattlesWon).
        winner.BattlesWon++;
        EpithetLibrary.Award(winner, Turn);
        foreach (var hero in Entities)
            if (hero.Type == EntityType.Hero && hero.Owner == winner.Owner
                && hero.Col == winner.Col && hero.Row == winner.Row)
            { hero.BattlesWon++; EpithetLibrary.Award(hero, Turn); }

        // Account casualties to the diplomacy record so peace AI can react.
        var rel = Diplomacy.Get(winner.Owner, loser.Owner);
        if (rel != null)
        {
            int wIdx = winner.Owner.Index, lIdx = loser.Owner.Index;
            // CasualtiesA/B are keyed on lower-index civ.
            if (wIdx < lIdx) { rel.CasualtiesA += winnerCasualties; rel.CasualtiesB += loserCasualties; }
            else             { rel.CasualtiesB += winnerCasualties; rel.CasualtiesA += loserCasualties; }
        }
        OnLog?.Invoke($"T{Turn}: ⚔ {winner.Owner.Name} routs {loser.Owner.Name} at ({a.Col},{a.Row}) — " +
                      $"{loserCasualties} dead vs {winnerCasualties} lost");
    }

    /// <summary>Siege progression: any army parked on an enemy city's hex with
    /// no defending army of the city's owner present advances the siege counter.
    /// At <see cref="SiegeTurnsToCapture"/> turns the city flips ownership.
    /// Capital captures are handled by phase B; for now they just transfer.</summary>
    private void SiegeTick()
    {
        foreach (var civ in Civs)
        foreach (var city in civ.Cities.ToList()) // ToList: capture may mutate during iteration
        {
            // Find an enemy army on this hex (war stance with the city's owner).
            Entity? besieger = null;
            bool defended = false;
            foreach (var e in Entities)
            {
                if (e.Col != city.Col || e.Row != city.Row) continue;
                if (e.Type != EntityType.Army) continue;
                if (e.Owner == civ) { defended = true; continue; }
                var rel = Diplomacy.Get(e.Owner, civ);
                if (rel == null) continue;
                if (rel.Stance > Stance.Hostile) continue; // not at war/hostile
                besieger ??= e;
            }
            if (besieger == null || defended)
            {
                city.SiegeBy = null;
                city.SiegeTurns = 0;
                continue;
            }
            if (city.SiegeBy != besieger.Owner)
            {
                city.SiegeBy = besieger.Owner;
                city.SiegeTurns = 0;
            }
            city.SiegeTurns++;
            OnLog?.Invoke($"T{Turn}: {besieger.Owner.Name} besieges {city.Name} ({city.SiegeTurns}/{SiegeTurnsToCapture})");
            if (city.SiegeTurns >= SiegeTurnsToCapture)
                ConquerCity(city, besieger.Owner);
        }
    }

    /// <summary>Transfer a city to a new owning civ. Updates the diplomacy
    /// record's CitiesLost counter for peace AI. The old owner's other cities
    /// are unaffected; this is a strictly per-city flip (per the user spec —
    /// only the realms that started the war are involved). For phase A,
    /// capitals just transfer like any other city — phase B will re-elect a
    /// new capital from the old owner's remaining cities.</summary>
    private void ConquerCity(City city, Civilization conqueror)
    {
        var oldOwner = city.Owner;
        bool wasCapital = city.IsCapital;
        oldOwner.Cities.Remove(city);
        // Drop any anchored entities (Lord/Lady/Monarch) — their city is gone from them.
        Entities.RemoveAll(e => e.AnchorCity == city);

        city.Owner = conqueror;
        city.IsCapital = false;
        city.SiegeBy = null;
        city.SiegeTurns = 0;
        // Slave-labor flag transfers based on the new owner's nature: evil-civ
        // city always uses slaves; non-evil civ city resets it off.
        city.UseSlaveLabor = conqueror.IsEvil;
        conqueror.Cities.Add(city);
        // The conqueror's race spawns a new ruler over the conquered city.
        SpawnRulerFor(city);

        var rel = Diplomacy.Get(oldOwner, conqueror);
        if (rel != null)
        {
            if (oldOwner.Index < conqueror.Index) rel.CitiesLostA++;
            else                                  rel.CitiesLostB++;
        }
        OnLog?.Invoke($"T{Turn}: ★ {conqueror.Name} CONQUERED {city.Name} from {oldOwner.Name}");

        // Deed credit: every army + hero of the conqueror on this hex earns a
        // city-conquest tick. Drives the "Conqueror" / "Devourer" / "World-Eater"
        // epithet ladder.
        foreach (var ent in Entities)
            if (ent.Owner == conqueror && ent.Col == city.Col && ent.Row == city.Row
                && (ent.Type == EntityType.Army || ent.Type == EntityType.Hero))
            { ent.CitiesConquered++; EpithetLibrary.Award(ent, Turn); }

        // Capital re-election. Three branches:
        //  1. Main evil civ capital fell  → world-collapse cascade (Collapsing flag).
        //  2. Non-main civ capital fell + still has cities → re-elect new capital.
        //  3. Civ has no cities left → it's gone (caller leaves the empty husk).
        if (wasCapital)
        {
            if (oldOwner.IsMainEvil)
            {
                CollapseCiv(oldOwner);
            }
            else if (oldOwner.Cities.Count > 0)
            {
                ReelectCapital(oldOwner);
            }
            else
            {
                EliminateRealm(oldOwner);
            }
        }
    }

    /// <summary>Wipe every entity belonging to a defeated realm — heroes, armies,
    /// caravans, trade caravans. Called when a civ's last city is lost (per the
    /// user spec: "if the realm of a hero is defeated it must die"). Logs the
    /// final count for player feedback. The civ stays in Civs as a husk so the
    /// diplomacy matrix and history references stay valid.</summary>
    private void EliminateRealm(Civilization civ)
    {
        int heroes  = Entities.Count(e => e.Owner == civ && e.Type == EntityType.Hero);
        int armies  = Entities.Count(e => e.Owner == civ && e.Type == EntityType.Army);
        int others  = Entities.Count(e => e.Owner == civ
                          && e.Type != EntityType.Hero && e.Type != EntityType.Army);
        Entities.RemoveAll(e => e.Owner == civ);
        // Cancel any trade routes this realm was part of — its endpoints are gone.
        for (int i = TradeRoutes.Count - 1; i >= 0; i--)
            if (TradeRoutes[i].Involves(civ))
                EndTradeRoute(TradeRoutes[i], "realm eliminated");
        OnLog?.Invoke($"T{Turn}: ☠ {civ.Name} ELIMINATED — {heroes} hero(s), {armies} army(s), {others} other entity(s) lost with the realm");
    }

    /// <summary>Per-turn safety sweep: any civ that ended up with zero cities
    /// without going through ConquerCity's elimination path (e.g. a corner case
    /// where every city was lost via a non-capital path) gets its entities
    /// wiped here too. No-op for the always-present main evil civ — its
    /// Collapsing flag handles its own dissolution.</summary>
    private void SweepDefeatedRealms()
    {
        foreach (var civ in Civs)
        {
            if (civ.Cities.Count > 0) continue;
            if (civ.Collapsing) continue;          // own decay path
            if (civ.IsMainEvil) continue;          // collapse handles it
            // Only act if entities still exist (otherwise repeat-log spam).
            if (!Entities.Any(e => e.Owner == civ)) continue;
            EliminateRealm(civ);
        }
    }

    /// <summary>Re-elect a capital from the realm's remaining cities. Picks the
    /// largest-population city; promotes it to capital; spawns a new monarch.
    /// Called when the previous capital was conquered and the realm survives.
    /// The realm's name updates too if the new monarch's gender differs (e.g.
    /// "Kingdom of Westmarch" → "Queendom of Westmarch" when a queen takes the
    /// throne after a king's city falls).</summary>
    private void ReelectCapital(Civilization civ)
    {
        if (civ.Cities.Count == 0) return;
        City best = civ.Cities[0];
        foreach (var c in civ.Cities)
            if (c.Population > best.Population) best = c;
        best.IsCapital = true;
        Entities.RemoveAll(e => e.AnchorCity == best);
        SpawnRulerFor(best);
        ApplyRealmName(civ);
        OnLog?.Invoke($"T{Turn}: 👑 {civ.Name} elects {best.Name} as new capital");
    }

    /// <summary>Set <paramref name="civ"/>.Name from its capital's monarch +
    /// race. Skips the always-spawned main evil civ (keeps "The Shadow"). For
    /// every other civ, generates a "Kingdom of <Place>" / "Queendom of <Place>"
    /// / "Elves of <Place>" string via NameLibrary.RealmName.</summary>
    private void ApplyRealmName(Civilization civ)
    {
        if (civ.IsMainEvil) return; // keep "The Shadow"
        var capital = civ.Capitals.FirstOrDefault();
        if (capital == null) return;
        var ruler = Entities.FirstOrDefault(e => e.AnchorCity == capital);
        if (ruler == null) return;
        civ.Name = NameLibrary.RealmName(_rng, civ.Race, ruler.Gender, _usedRealmPlaces);
    }

    /// <summary>Mark a civ as Collapsing — terminal decay state. Used exclusively
    /// when the *main* evil civ's capital is captured (per the user spec — only
    /// the main evil civ collapses on capital fall; corrupted civs just re-elect
    /// like any normal civ). The per-turn collapse tick drains them out of
    /// existence over <see cref="CollapseGracePeriod"/> turns.</summary>
    private void CollapseCiv(Civilization civ)
    {
        if (civ.Collapsing) return;
        civ.Collapsing  = true;
        civ.CollapseTurn = Turn;
        OnLog?.Invoke($"T{Turn}: 💀 THE {civ.Name.ToUpper()} HAS BEGUN TO COLLAPSE — its dread crown shattered");
    }

    /// <summary>Per-turn collapse pass: every Collapsing civ bleeds population +
    /// gold + armies, and once enough turns have passed, all its remaining
    /// cities flip to a special "ruin" state (currently just removed entirely).</summary>
    private void CollapseTick()
    {
        for (int ci = Civs.Count - 1; ci >= 0; ci--)
        {
            var civ = Civs[ci];
            if (!civ.Collapsing) continue;
            // Drain gold each turn.
            civ.Economy.Gold = MathF.Max(0f, civ.Economy.Gold - CollapseGoldDrain);
            // Bleed each city's population.
            foreach (var city in civ.Cities)
            {
                int loss = (int)MathF.Ceiling(city.Population * CollapsePopBleedRatio);
                if (loss > 0) AdjustCityPopulation(city, -loss, "Collapse");
            }
            // Disband one army per turn (random pick).
            var armies = Entities.Where(e => e.Owner == civ && e.Type == EntityType.Army).ToList();
            if (armies.Count > 0)
                Entities.Remove(armies[_rng.NextInt(0, armies.Count - 1)]);
            // Terminal: after grace period, dissolve every remaining city + all
            // its entities. The civ stays in Civs but with no cities — UI shows
            // it as "fallen".
            if (Turn - civ.CollapseTurn >= CollapseGracePeriod)
            {
                foreach (var city in civ.Cities.ToList())
                    Entities.RemoveAll(e => e.AnchorCity == city);
                civ.Cities.Clear();
                civ.Collapsing = false;
                OnLog?.Invoke($"T{Turn}: ☠ {civ.Name} has fully dissolved — only ruins remain");
            }
        }
    }

    /// <summary>Convert a non-evil civ to evil — triggered when its Darkness
    /// crosses 100. The civ keeps its cities/race but flips alignment: tiles
    /// tint dark, slavery activates, capital title becomes a creative dread
    /// title, color shifts darker, and diplomacy is re-seeded so all old
    /// peace/friendly relations break (re-locked to War with non-evil, fresh
    /// peace with other evils). Leaves IsMainEvil false — corrupted civs don't
    /// trigger world-collapse on capital fall, they just re-elect.</summary>
    private void CorruptCiv(Civilization civ)
    {
        if (civ.IsEvil) return;
        civ.IsEvil = true;
        civ.Darkness = 100f;
        civ.GrowthRate *= 0.7f;          // corruption blights productivity
        civ.Economy.GoldPerTurn *= 0.6f; // and fiscal capacity
        // Color shifts darker — multiply each channel by 0.55 so the new evil
        // realm visually distinguishes from its former pristine self.
        civ.Color = new[]
        {
            Math.Max(20, (int)(civ.Color[0] * 0.55f)),
            Math.Max(15, (int)(civ.Color[1] * 0.55f)),
            Math.Max(40, (int)(civ.Color[2] * 0.55f)),
        };
        // Pick a dread title; both genders use the same.
        string title = EvilCapitalTitles[_rng.NextInt(0, EvilCapitalTitles.Length - 1)];
        civ.CapitalTitleM = title;
        civ.CapitalTitleF = title;
        // Slavery: every existing city gains slave labor.
        foreach (var c in civ.Cities) c.UseSlaveLabor = true;
        // Re-seed diplomacy so the matrix reflects the new alignment (War with
        // non-evil, fresh Peace at +0 with other evil civs).
        InitializeDiplomacy();
        OnLog?.Invoke($"T{Turn}: 🕯 {civ.Name} HAS FALLEN TO DARKNESS — now ruled by {title}");
    }

    /// <summary>Per-turn check: any non-evil civ whose Darkness exceeds 100 flips
    /// to evil. Run after card application + drift so cards that push Darkness
    /// over the line take effect immediately.</summary>
    private void DarknessCorruptionTick()
    {
        foreach (var civ in Civs)
            if (!civ.IsEvil && civ.Darkness > 100f)
                CorruptCiv(civ);
    }

    /// <summary>Per-turn demobilization sweep: any civ that has zero active wars
    /// pours its idle armies back into the nearest friendly city as population.
    /// Skips armies that are *serving a specific purpose* — currently defined as
    /// "actively besieging an enemy city" (city.SiegeBy == this civ). Future
    /// expansion: armies on player-issued patrol/escort orders should also be
    /// exempt by reading their action queue.</summary>
    private void DemobilizeIdleArmiesTick()
    {
        foreach (var civ in Civs)
        {
            // Civ has any active war? → keep armies in the field.
            bool atWar = false;
            foreach (var other in Civs)
            {
                if (other == civ) continue;
                var rel = Diplomacy.Get(civ, other);
                if (rel != null && rel.Stance == Stance.War) { atWar = true; break; }
            }
            if (atWar) continue;
            if (civ.Cities.Count == 0) continue; // dead realms handled elsewhere

            // Keep ONE army as a standing garrison so a realm at peace still
            // fields a visible patrol (it's the strongest non-besieging one);
            // demobilize the rest.
            var idle = new List<Entity>();
            foreach (var e in Entities)
            {
                if (e.Owner != civ || e.Type != EntityType.Army) continue;
                var hc = CityAt(e.Col, e.Row);
                bool besieging = hc != null && hc.Owner != civ && hc.SiegeBy == civ;
                if (besieging) continue;          // siege armies always stay
                idle.Add(e);
            }
            if (idle.Count <= 1) continue;        // 0 or 1 → keep the garrison
            idle.Sort((a, b) => b.Strength - a.Strength);
            for (int j = 1; j < idle.Count; j++)  // j=0 is the kept garrison
            {
                var e = idle[j];
                City? home = null;
                float bestD = float.MaxValue;
                foreach (var c in civ.Cities)
                {
                    float d = HexDistance(e.Col, e.Row, c.Col, c.Row);
                    if (d < bestD) { bestD = d; home = c; }
                }
                if (home != null)
                {
                    AdjustCityPopulation(home, e.Strength, "Demobilized");
                    OnLog?.Invoke($"T{Turn}: 🏛 {e.TypeLabel} {e.FullName} ({e.Strength}) demobilizes into {home.Name}");
                }
                Entities.Remove(e);
            }
        }
    }

    /// <summary>Peacetime garrisons: any realm (evil or not) with no army and
    /// a city big enough musters one defending patrol now and then, so other
    /// civs' troops are actually seen on the map even when not at war.</summary>
    private void MaintainGarrisonsTick()
    {
        foreach (var civ in Civs)
        {
            if (civ.Cities.Count == 0) continue;
            bool hasArmy = false;
            foreach (var e in Entities)
                if (e.Owner == civ && e.Type == EntityType.Army) { hasArmy = true; break; }
            if (hasArmy) continue;
            if (_rng.Next() > 0.20) continue;     // ~1-in-5 turns
            City? from = null; int bestPop = 0;
            foreach (var c in civ.Cities)
                if (c.Population > bestPop && c.Population >= WartimeArmyMinSize + 60)
                { bestPop = c.Population; from = c; }
            if (from == null) continue;
            RecruitArmy(from, _rng.NextInt(WartimeArmyMinSize, WartimeArmyMaxSize));
        }
    }

    /// <summary>Peace-proposal AI: every active war, check whether either side
    /// has crossed casualty/cities-lost thresholds. If yes, end the war —
    /// Stance becomes Tense at -50 opinion, war counters reset, RecentlySettled
    /// flag is set so the UI can flash it. Both sides' armies stay; they just
    /// stop attacking each other.</summary>
    private void PeaceAITick()
    {
        foreach (var kv in Diplomacy.All.ToList())
        {
            var rel = kv.Value;
            if (rel.Locked) continue;
            if (rel.Stance != Stance.War) continue;
            var a = Civs[kv.Key.Item1];
            var b = Civs[kv.Key.Item2];
            int popA = Math.Max(1, a.TotalPopulation);
            int popB = Math.Max(1, b.TotalPopulation);
            float ratioA = rel.CasualtiesA / (float)popA;
            float ratioB = rel.CasualtiesB / (float)popB;
            bool surrender = ratioA >= PeaceCasualtyThreshold
                          || ratioB >= PeaceCasualtyThreshold
                          || rel.CitiesLostA >= 2 || rel.CitiesLostB >= 2
                          || (Turn - rel.TurnWarStarted) > 50; // no longer than 50 turns
            if (!surrender) continue;
            rel.Stance = Stance.Tense;
            rel.Opinion = -50;
            rel.RecentlySettled = true;
            OnLog?.Invoke($"T{Turn}: 🕊 PEACE — {a.Name} & {b.Name} sign armistice " +
                          $"(losses {rel.CasualtiesA}/{rel.CasualtiesB}, cities {rel.CitiesLostA}/{rel.CitiesLostB})");
            rel.ResetWarCounters();
        }
    }

    // ── Trade routes & slavery ─────────────────────────────────────────────────

    /// <summary>Establish a trade route between two cities of two different civs.
    /// Voluntary (forceful=false) requires both sides at Peace+ stance — the call
    /// returns null if not. Forceful (forceful=true) is evil-civ exclusive and
    /// ignores stance. Spawns the route's persistent TradeCaravan immediately.</summary>
    public TradeRoute? EstablishTradeRoute(City fromCity, City toCity, bool forceful)
    {
        if (fromCity.Owner == toCity.Owner) return null;
        var civA = fromCity.Owner;
        var civB = toCity.Owner;
        // Don't double up — at most one route per pair (per direction-agnostic).
        foreach (var r in TradeRoutes)
            if (r.Involves(civA) && r.Involves(civB)) return null;

        if (forceful)
        {
            if (!civA.IsEvil && !civB.IsEvil) return null;
        }
        else
        {
            var rel = Diplomacy.Get(civA, civB);
            if (rel == null || rel.Stance < Stance.Peace) return null;
        }

        // Route must have a land path around water/lava. No path → no deal.
        var path = FindLandPath(fromCity.Col, fromCity.Row, toCity.Col, toCity.Row);
        if (path == null)
        {
            OnLog?.Invoke($"T{Turn}: trade {civA.Name} ⇄ {civB.Name} aborted — no land route");
            return null;
        }

        var route = new TradeRoute
        {
            CivA = civA, CivB = civB,
            From = fromCity, To = toCity,
            IsForceful = forceful,
            TurnEstablished = Turn,
            Path = path,
        };
        TradeRoutes.Add(route);
        SpawnTradeCaravanFor(route, fromCity, toCity);
        OnLog?.Invoke($"T{Turn}: {(forceful ? "TRIBUTE route" : "trade route")} {civA.Name} ⇄ {civB.Name}");
        return route;
    }

    /// <summary>Breadth-first land path between two hexes over passable tiles
    /// (the same IsPassable used everywhere — excludes water/ocean/lava).
    /// Returns the inclusive path start→goal, or null if the two are not
    /// connected by land. 6-neighbour hex adjacency. Run once per route at
    /// establishment, never per-frame.</summary>
    private List<(int Col, int Row)>? FindLandPath(int sc, int sr, int tc, int tr)
    {
        if (IsPassable == null) return null;
        if (sc == tc && sr == tr) return new() { (sc, sr) };

        var came = new Dictionary<(int, int), (int, int)>();
        var q = new Queue<(int, int)>();
        var start = (sc, sr);
        q.Enqueue(start);
        came[start] = start;
        bool found = false;
        while (q.Count > 0)
        {
            var (cc, cr) = q.Dequeue();
            if (cc == tc && cr == tr) { found = true; break; }
            for (int k = 0; k < 6; k++)
            {
                var (nc, nr) = HexLayout.Neighbor(cc, cr, k);
                if ((uint)nc >= MapW || (uint)nr >= MapH) continue;
                var key = (nc, nr);
                if (came.ContainsKey(key)) continue;
                // Endpoints (the two cities) are always allowed even if the
                // exact tile reads impassable; everything between must be land.
                bool endpoint = (nc == tc && nr == tr);
                if (!endpoint && !IsPassable(nc, nr)) continue;
                came[key] = (cc, cr);
                q.Enqueue(key);
            }
        }
        if (!found) return null;

        var path = new List<(int, int)>();
        var cur = (tc, tr);
        while (cur != start) { path.Add(cur); cur = came[cur]; }
        path.Add(start);
        path.Reverse();
        return path;
    }

    /// <summary>Cancel a trade route — kills its associated caravan and removes
    /// the record. Used when relations sour (voluntary only) or a player/AI
    /// explicitly breaks the deal.</summary>
    public void EndTradeRoute(TradeRoute route, string reason)
    {
        TradeRoutes.Remove(route);
        for (int i = Entities.Count - 1; i >= 0; i--)
            if (Entities[i].Type == EntityType.TradeCaravan && Entities[i].Route == route)
                Entities.RemoveAt(i);
        OnLog?.Invoke($"T{Turn}: trade route {route.CivA.Name} ⇄ {route.CivB.Name} ended ({reason})");
    }

    private void SpawnTradeCaravanFor(TradeRoute route, City origin, City target)
    {
        // Use the route's CivA race for the envoy name (consistent flavor).
        var race = origin.Race ?? origin.Owner.Race;
        bool male = _rng.Next() < race.LordRatio;
        var (fn, sn) = NameLibrary.PickName(_rng, race, male ? Gender.Male : Gender.Female);
        var caravan = new Entity
        {
            Type = EntityType.TradeCaravan,
            Gender = male ? Gender.Male : Gender.Female,
            FirstName = (route.IsForceful ? "Tribute-master " : "Trader ") + fn,
            Surname = sn,
            Race = race,
            Owner = origin.Owner,
            OriginCiv = origin.Owner,
            Col = origin.Col, Row = origin.Row,
            TargetCol = target.Col, TargetRow = target.Row,
            Route = route,
            Strength = 1,
        };
        caravan.ActionQueue.Add(new EntityAction
        {
            Description = (route.IsForceful ? "Tribute run → " : "Trade run → ") + target.Name,
            TurnsRemaining = 99, InitialDuration = 99,
            TargetCol = target.Col, TargetRow = target.Row,
        });
        Entities.Add(caravan);
    }

    /// <summary>Apply a single trade-caravan delivery: gold + resource exchange
    /// (voluntary) or pure extraction + enslavement (forceful). Called from the
    /// EndTurn entity loop when a TradeCaravan reaches its current target.</summary>
    private void ApplyTradeDelivery(Entity car)
    {
        var route = car.Route;
        if (route == null) return;
        // Identify which end the caravan is *at* (the arrival side) vs the other.
        bool arrivedAtA = (car.Col == route.From.Col && car.Row == route.From.Row && car.Owner == route.CivA)
                       || (car.Col == route.To.Col   && car.Row == route.To.Row   && car.Owner != route.CivA);
        // Simpler determination: just compare current pos to From/To.
        bool atFrom = (car.Col == route.From.Col && car.Row == route.From.Row);
        var sourceCiv = atFrom ? route.CivA : route.CivB;
        var destCiv   = atFrom ? route.CivB : route.CivA;
        var sourceCity = atFrom ? route.From : route.To;
        var destCity   = atFrom ? route.To   : route.From;

        if (route.IsForceful)
        {
            // Tribute: source (the *non-evil* side) hemorrhages. Caravan comes from
            // the evil destination, so the "source" here is the victim being plundered.
            // Gold drain: take from the victim and deposit in the evil civ.
            var victim = sourceCiv.IsEvil ? destCiv : sourceCiv;
            var taker  = sourceCiv.IsEvil ? sourceCiv : destCiv;
            float goldTaken = MathF.Min(victim.Economy.Gold, TradeGoldPerDelivery * 1.5f);
            victim.Economy.Gold -= goldTaken;
            taker.Economy.Gold  += goldTaken;
            route.LifetimeGold  += goldTaken;

            // Resource drain: pick the largest stockpile entry from the victim
            // and transfer 3× normal amount to the taker.
            ResourceType? best = null;
            float bestN = 0;
            foreach (var kv in victim.Stockpile)
                if (kv.Value > bestN) { bestN = kv.Value; best = kv.Key; }
            if (best.HasValue)
            {
                float take = MathF.Min(bestN, TradeResourcePerDelivery * 3f);
                victim.AddStock(best.Value, -take);
                taker.AddStock(best.Value, +take);
            }

            // Enslavement: pull live Persons (preferring adults) from the victim
            // city. Tag IsSlave + provenance, transfer to the taker city's Slaves
            // list. Skip evil cities (no real Inhabitants).
            var victimCity = victim == route.CivA ? route.From : route.To;
            var takerCity  = taker  == route.CivA ? route.From : route.To;
            if (takerCity.Slaves == null) takerCity.Slaves = new List<Person>();
            if (victimCity.Inhabitants != null)
            {
                int adult = Demographics.AdultAge(victimCity.Race ?? victim.Race);
                int taken = 0;
                for (int pass = 0; pass < 2 && taken < TributeSlavesPerArrival; pass++)
                {
                    for (int i = victimCity.Inhabitants.Count - 1;
                         i >= 0 && taken < TributeSlavesPerArrival; i--)
                    {
                        var p = victimCity.Inhabitants[i];
                        if (pass == 0 && p.Age < adult) continue;
                        p.IsSlave = true;
                        p.EnslavedFrom = victim.Name + " — " + victimCity.Name;
                        p.EnslavedTurn = Turn;
                        takerCity.Slaves.Add(p);
                        victimCity.Inhabitants.RemoveAt(i);
                        taken++;
                    }
                }
                route.LifetimeSlaves += taken;
                if (taken > 0)
                {
                    OnLog?.Invoke($"T{Turn}: {taker.Name} dragged {taken} souls from {victimCity.Name}");
                    // Deed credit: the tribute caravan's owner gets enslavement
                    // credit so an evil envoy can earn "the Slaver" / "the Sadist".
                    car.PeopleEnslaved += taken;
                    EpithetLibrary.Award(car, Turn);
                }
            }
        }
        else
        {
            // Voluntary: both ends gain a small gold bonus + a token resource swap
            // (sourceCity's largest resource → destCity, capped).
            sourceCiv.Economy.Gold += TradeGoldPerDelivery * 0.5f;
            destCiv.Economy.Gold   += TradeGoldPerDelivery * 0.5f;
            route.LifetimeGold     += TradeGoldPerDelivery;

            ResourceType? best = null;
            float bestN = 0;
            foreach (var kv in sourceCiv.Stockpile)
                if (kv.Value > bestN) { bestN = kv.Value; best = kv.Key; }
            if (best.HasValue)
            {
                float take = MathF.Min(bestN, TradeResourcePerDelivery);
                sourceCiv.AddStock(best.Value, -take);
                destCiv.AddStock(best.Value, +take);
            }

            // Voluntary trade slowly improves opinion between the two civs.
            var rel = Diplomacy.Get(route.CivA, route.CivB);
            rel?.Adjust(+1);
        }

        // Swap target → next leg of the loop.
        var nextTargetCol = atFrom ? route.To.Col   : route.From.Col;
        var nextTargetRow = atFrom ? route.To.Row   : route.From.Row;
        car.TargetCol = nextTargetCol;
        car.TargetRow = nextTargetRow;
        if (car.ActionQueue.Count > 0)
            car.ActionQueue[0].Description =
                (route.IsForceful ? "Tribute run → " : "Trade run → ")
                + (atFrom ? route.To.Name : route.From.Name);
    }

    /// <summary>Per-turn cleanup: cancel voluntary trade routes whose civs have
    /// dropped to Hostile or worse. Forceful routes are immune. Routes whose
    /// endpoint city no longer exists (rare) are also removed.</summary>
    private void EnforceTradeRouteValidity()
    {
        for (int i = TradeRoutes.Count - 1; i >= 0; i--)
        {
            var r = TradeRoutes[i];
            if (!r.CivA.Cities.Contains(r.From) || !r.CivB.Cities.Contains(r.To))
            { EndTradeRoute(r, "endpoint lost"); continue; }
            if (r.IsForceful) continue;
            var rel = Diplomacy.Get(r.CivA, r.CivB);
            if (rel == null || rel.Stance < Stance.Peace)
                EndTradeRoute(r, "relations soured");
        }
    }

    /// <summary>AI: each civ may roll once per turn to establish a fresh route.
    /// Voluntary route requires Peace+; evil civ rolls forceful tribute against
    /// any non-evil neighbor regardless of stance. Picks the closest pair of
    /// cities for endpoints to minimize travel time.</summary>
    private void TryNegotiateTrade(Civilization civ)
    {
        if (civ.Cities.Count == 0) return;
        if (_rng.Next() > TradeRouteChance) return;

        // Find the best partner.
        // Evil civs roll *forceful* tribute against non-evil neighbors AND
        // *voluntary* bilateral trade with other evil civs. Coin-flip per turn
        // determines which mode they prefer when both sides exist.
        Civilization? partner = null;
        bool forceful = false;
        float bestScore = -1;
        bool isEvilCiv = civ.IsEvil;
        // Evil civ: pick mode. Try forceful against non-evil first; if no good
        // victim, try voluntary with another evil civ.
        for (int mode = 0; mode < 2; mode++)
        {
            bool tryForceful = isEvilCiv && mode == 0;
            foreach (var other in Civs)
            {
                if (other == civ) continue;
                if (other.Collapsing) continue;
                if (tryForceful)
                {
                    if (other.IsEvil) continue;
                    float s = other.TotalPopulation + other.Economy.Gold * 0.5f;
                    if (s > bestScore) { bestScore = s; partner = other; forceful = true; }
                }
                else
                {
                    // Voluntary: works for non-evil↔non-evil AND evil↔evil. Skip
                    // mismatched alignment (those go through forceful).
                    if (isEvilCiv != other.IsEvil) continue;
                    var rel = Diplomacy.Get(civ, other);
                    if (rel == null || rel.Stance < Stance.Peace) continue;
                    bool exists = false;
                    foreach (var r in TradeRoutes)
                        if (r.Involves(civ) && r.Involves(other)) { exists = true; break; }
                    if (exists) continue;
                    float s = (int)rel.Stance * 10 + rel.Opinion;
                    if (s > bestScore) { bestScore = s; partner = other; forceful = false; }
                }
            }
            if (partner != null) break;
            if (!isEvilCiv) break; // non-evil only does voluntary
        }
        if (partner == null) return;

        // Pick closest city-pair endpoints.
        City? bestA = null, bestB = null;
        float bestD = float.MaxValue;
        foreach (var a in civ.Cities)
        foreach (var b in partner.Cities)
        {
            float d = HexDistance(a.Col, a.Row, b.Col, b.Row);
            if (d < bestD) { bestD = d; bestA = a; bestB = b; }
        }
        if (bestA == null || bestB == null) return;

        EstablishTradeRoute(bestA, bestB, forceful);
    }

    // ── Resource map ───────────────────────────────────────────────────────────

    /// <summary>Build the tile resource map from biomes, then sprinkle cave
    /// overlays. Call once after world generation (and again after a regen).
    /// Requires <see cref="TileNameAt"/> + <see cref="IsPassable"/> to be set.</summary>
    public void SeedResources(int seed)
    {
        if (TileNameAt == null || IsPassable == null) return;
        int n = MapW * MapH;
        TileResource = new ResourceType[n];
        TileResourceAmount = new int[n];

        var rng = new SeededRng(seed ^ 0x7E50A1BD);

        // Biome-derived primary resource per passable tile.
        for (int row = 0; row < MapH; row++)
        for (int col = 0; col < MapW; col++)
        {
            int idx = row * MapW + col;
            if (!IsPassable(col, row)) { TileResource[idx] = ResourceType.None; continue; }
            var t = ResourceInfo.FromBiome(TileNameAt(col, row));
            TileResource[idx] = t;
            TileResourceAmount[idx] = ResourceInfo.InitialAmount(t);
        }

        // Cave overlays: any passable tile, sparse, weighted toward common ores.
        // Caves *replace* the biome resource (you trade wheat/wood for ore).
        for (int row = 0; row < MapH; row++)
        for (int col = 0; col < MapW; col++)
        {
            int idx = row * MapW + col;
            if (!IsPassable(col, row)) continue;
            if (rng.Next() > CaveDensity) continue;

            double r = rng.Next();
            ResourceType cave =
                r < 0.42 ? ResourceType.Coal :
                r < 0.72 ? ResourceType.Iron :
                r < 0.92 ? ResourceType.Copper :
                           ResourceType.Diamond;
            TileResource[idx] = cave;
            TileResourceAmount[idx] = ResourceInfo.InitialAmount(cave);
        }
    }

    /// <summary>True if this tile holds a cave overlay (mineral resource), as
    /// opposed to a biome resource (Food/Wood) or nothing. Used by the App's
    /// renderer to draw a small cave mouth icon on the map.</summary>
    public bool HasCave(int col, int row)
    {
        if (TileResource == null) return false;
        if ((uint)col >= MapW || (uint)row >= MapH) return false;
        var t = TileResource[row * MapW + col];
        return t == ResourceType.Coal || t == ResourceType.Iron
            || t == ResourceType.Copper || t == ResourceType.Diamond;
    }

    /// <summary>Iterate every tile within hex-distance <paramref name="radius"/>
    /// of (cx, cy). Used by city harvest. Yields (col, row, idx) tuples.</summary>
    private IEnumerable<(int Col, int Row, int Idx)> TilesWithin(int cx, int cy, int radius)
    {
        int rMin = Math.Max(0, cy - radius);
        int rMax = Math.Min(MapH - 1, cy + radius);
        int cMin = Math.Max(0, cx - radius);
        int cMax = Math.Min(MapW - 1, cx + radius);
        for (int r = rMin; r <= rMax; r++)
        for (int c = cMin; c <= cMax; c++)
            if (HexDistance(cx, cy, c, r) <= radius)
                yield return (c, r, r * MapW + c);
    }

    /// <summary>Per-turn harvest: every city pulls resource from each passable
    /// tile within its <see cref="City.DominionRadius"/>, depleting the tile and
    /// stocking the civ's pile. Called once per turn from <see cref="EndTurn"/>.</summary>
    private void HarvestTurn()
    {
        if (TileResource == null || TileResourceAmount == null) return;
        foreach (var civ in Civs)
        foreach (var city in civ.Cities)
        {
            int rad = city.DominionRadius;
            float yieldMult = city.UseSlaveLabor ? SlaveHarvestMultiplier : 1.0f;
            foreach (var (c, r, idx) in TilesWithin(city.Col, city.Row, rad))
            {
                var t = TileResource[idx];
                if (t == ResourceType.None) continue;
                int rem = TileResourceAmount[idx];
                if (rem <= 0) continue;
                int baseTake = ResourceInfo.HarvestPerTurn(t);
                int take = Math.Min(rem, (int)MathF.Ceiling(baseTake * yieldMult));
                TileResourceAmount[idx] = rem - take;
                civ.AddStock(t, take);
            }
        }
    }

    /// <summary>Per-turn natural growth pass. Each city tries to add new citizens
    /// proportional to its current pop and the civ's growth rate. Each new
    /// citizen costs Food (preferred) or Gold (fallback at 2×). If neither is
    /// available the growth attempt fizzles — population stagnates exactly as
    /// the user specified ("can only grow with gold or resources").</summary>
    private void GrowTurn()
    {
        foreach (var civ in Civs)
        foreach (var city in civ.Cities)
        {
            int target = (int)MathF.Floor(MathF.Max(1f, city.Population * GrowthBaseRate * civ.GrowthRate));
            int cap = (int)MathF.Floor(city.Population * GrowthMaxPercent);
            target = Math.Min(target, Math.Max(1, cap));
            int added = 0;
            for (int i = 0; i < target; i++)
            {
                bool paid = false;
                if (civ.GetStock(ResourceType.Food) >= GrowthFoodCost)
                {
                    civ.AddStock(ResourceType.Food, -GrowthFoodCost);
                    paid = true;
                }
                else if (civ.Economy.Gold >= GrowthGoldCost)
                {
                    civ.Economy.Gold -= GrowthGoldCost;
                    paid = true;
                }
                if (!paid) break;
                AdjustCityPopulation(city, +1, "Growth");
                added++;
            }
            // No log spam — growth is the default state, only worth surfacing
            // when something *interrupts* it (handled by cards / status messages).
            _ = added;
        }
    }

    // ── Expansion / Caravan system ─────────────────────────────────────────────

    /// <summary>Dispatch a settler caravan from <paramref name="origin"/> toward
    /// (<paramref name="targetCol"/>, <paramref name="targetRow"/>). Drains
    /// <see cref="CaravanMinPassengers"/> Persons + 1 envoy from the city, charges
    /// <see cref="CaravanGoldCost"/> from the civ. Returns the caravan entity, or
    /// null if the city/civ can't afford it.
    ///
    /// Real-citizen origins: Persons are physically removed from Inhabitants and
    /// transferred to Caravan.Passengers (so they exist on the caravan, then on
    /// the new village). Abstract (evil) origins: passengers are abstract too —
    /// just decrement the abstract counter, no real Persons attached.</summary>
    public Entity? DispatchCaravan(City origin, int targetCol, int targetRow)
    {
        var civ = origin.Owner;
        int needed = CaravanMinPassengers + 1; // +1 for envoy
        if (origin.Population < needed + 30) return null;        // keep at least a small remnant
        if (civ.Economy.Gold < CaravanGoldCost) return null;
        if (TileNameAt == null || IsPassable == null) return null;
        if (!IsPassable(targetCol, targetRow)) return null;

        civ.Economy.Gold -= CaravanGoldCost;
        var race = origin.Race ?? civ.Race;

        // Pick the envoy: a fresh named character (rolled like a Lord but mobile).
        bool male = _rng.Next() < race.LordRatio;
        var gender = male ? Gender.Male : Gender.Female;
        var (fn, sn) = NameLibrary.PickName(_rng, race, gender);

        var caravan = new Entity
        {
            Type = EntityType.Caravan,
            Gender = gender,
            FirstName = "Envoy " + fn,
            Surname = sn,
            Race = race,
            Owner = civ,
            OriginCiv = civ,
            Col = origin.Col, Row = origin.Row,
            AnchorCity = null,
            Strength = CaravanMinPassengers,
            TargetCol = targetCol, TargetRow = targetRow,
        };

        // Real-citizen origins: physically transfer Persons. Abstract origins:
        // just drain the counter (passengers stay null on the caravan).
        if (origin.Inhabitants != null)
        {
            caravan.Passengers = new List<Person>(CaravanMinPassengers);
            // Pick adults preferentially — they're the ones who travel.
            int adult = Demographics.AdultAge(race);
            int taken = 0;
            // Two-pass: try adults first, fall back to anyone if not enough.
            for (int pass = 0; pass < 2 && taken < CaravanMinPassengers; pass++)
            {
                for (int i = origin.Inhabitants.Count - 1; i >= 0 && taken < CaravanMinPassengers; i--)
                {
                    var p = origin.Inhabitants[i];
                    if (pass == 0 && p.Age < adult) continue;
                    caravan.Passengers.Add(p);
                    origin.Inhabitants.RemoveAt(i);
                    taken++;
                }
            }
        }
        else
        {
            origin.SetAbstractPopulation(origin.Population - CaravanMinPassengers);
        }

        // Action queue describes the journey for UI flavor.
        int dist = (int)HexDistance(origin.Col, origin.Row, targetCol, targetRow);
        caravan.ActionQueue.Add(new EntityAction
        {
            Description = $"Settle at ({targetCol},{targetRow})",
            TurnsRemaining = Math.Max(1, dist),
            InitialDuration = Math.Max(1, dist),
            TargetCol = targetCol, TargetRow = targetRow,
        });

        Entities.Add(caravan);
        OnLog?.Invoke($"T{Turn} {origin.Name}: dispatched {caravan.FullName} → ({targetCol},{targetRow})");
        return caravan;
    }

    /// <summary>Greedy hex-distance step toward the caravan's target. One hex per
    /// turn. Returns true if the caravan reached the target this step.</summary>
    private bool MoveCaravanTowardTarget(Entity e)
    {
        if (e.TargetCol == null || e.TargetRow == null) return false;
        int tc = e.TargetCol.Value, tr = e.TargetRow.Value;
        if (e.Col == tc && e.Row == tr) return true;

        // Trade caravans walk their route's precomputed land path (around
        // water), not a greedy line. Find the caravan's nearest node on the
        // path, then step one node toward the endpoint it's heading to.
        if (e.Route != null && e.Route.Path.Count >= 2)
        {
            var p = e.Route.Path;                       // From → To order
            bool toEnd = (tc == e.Route.To.Col && tr == e.Route.To.Row);
            int idx = 0; float bestPD = float.MaxValue;
            for (int i = 0; i < p.Count; i++)
            {
                float d = HexDistance(e.Col, e.Row, p[i].Col, p[i].Row);
                if (d < bestPD) { bestPD = d; idx = i; }
            }
            int nextIdx = Math.Clamp(idx + (toEnd ? 1 : -1), 0, p.Count - 1);
            e.Col = p[nextIdx].Col; e.Row = p[nextIdx].Row;
            return e.Col == tc && e.Row == tr;
        }

        // Six odd-r neighbors; pick the one with smallest hex distance to target.
        int[][] dc = { new[] { 1, -1, 0, -1, 0, -1 }, new[] { 1, -1, 1, 0, 1, 0 } };
        int[]   dr = { 0, 0, -1, -1, 1, 1 };
        int bestC = e.Col, bestR = e.Row;
        float bestD = HexDistance(e.Col, e.Row, tc, tr);
        for (int k = 0; k < 6; k++)
        {
            int nc = e.Col + dc[e.Row & 1][k];
            int nr = e.Row + dr[k];
            if ((uint)nc >= MapW || (uint)nr >= MapH) continue;
            if (IsPassable != null && !IsPassable(nc, nr)) continue;
            float d = HexDistance(nc, nr, tc, tr);
            if (d < bestD) { bestD = d; bestC = nc; bestR = nr; }
        }
        e.Col = bestC; e.Row = bestR;
        return e.Col == tc && e.Row == tr;
    }

    /// <summary>Caravan reached its target — spawn a new village city, transfer
    /// passengers, and remove the caravan from the world. Caller (EndTurn) handles
    /// the entity removal; this just sets up the city.</summary>
    private void SettleCaravan(Entity caravan)
    {
        var civ = caravan.OriginCiv ?? caravan.Owner;
        var race = caravan.Race;
        // Don't stomp an existing city if one was founded on this hex meanwhile
        // (e.g. two caravans converging) — pick the nearest empty neighbor instead.
        int sc = caravan.Col, sr = caravan.Row;
        if (CityAt(sc, sr) != null)
        {
            int[][] dc = { new[] { 1, -1, 0, -1, 0, -1 }, new[] { 1, -1, 1, 0, 1, 0 } };
            int[]   dr = { 0, 0, -1, -1, 1, 1 };
            bool found = false;
            for (int k = 0; k < 6 && !found; k++)
            {
                int nc = sc + dc[sr & 1][k];
                int nr = sr + dr[k];
                if ((uint)nc < MapW && (uint)nr < MapH && CityAt(nc, nr) == null
                    && (IsPassable == null || IsPassable(nc, nr)))
                { sc = nc; sr = nr; found = true; }
            }
            if (!found) { OnLog?.Invoke($"T{Turn} {caravan.FullName}: settle failed (no free hex)"); return; }
        }

        int villageNum = civ.Cities.Count + 1;
        var village = new City
        {
            Col = sc, Row = sr, Tier = 0,
            Owner = civ, Race = race, IsCapital = false,
            Name = $"{race.Name} Village {villageNum}",
        };

        if (caravan.Passengers != null && !civ.IsEvil)
        {
            // Real-citizen civ: install passengers as the new village's inhabitants.
            village.Inhabitants = new List<Person>(caravan.Passengers);
            village.Deceased   = new List<Person>();
        }
        else
        {
            // Evil civ or no passenger list → seed an abstract population.
            village.SetAbstractPopulation(Math.Max(CaravanMinPassengers, caravan.Strength));
        }

        civ.Cities.Add(village);
        SpawnRulerFor(village);
        OnLog?.Invoke($"T{Turn} {civ.Name}: founded {village.Name} at ({sc},{sr})");
    }

    /// <summary>Per-civ expansion AI. Rolls dispatch chance, scans for an
    /// affinity-weighted target tile, and sends a caravan from the best origin
    /// city. Evil civ uses inflated rate + scan radius and is willing to settle
    /// closer to other civs (push them off rather than coexist).</summary>
    private void TryExpand(Civilization civ)
    {
        if (civ.Cities.Count == 0) return;
        if (TileNameAt == null || IsPassable == null) return;

        float rate = civ.IsEvil ? ExpansionRate * EvilExpansionMultiplier : ExpansionRate;
        if (_rng.Next() > rate) return;

        // Find an origin city with enough headroom. Prefer the largest.
        City? origin = null;
        int bestPop = 0;
        foreach (var c in civ.Cities)
        {
            if (c.Population < CaravanMinPassengers + 60) continue;
            if (c.Population > bestPop) { bestPop = c.Population; origin = c; }
        }
        if (origin == null) return;
        if (civ.Economy.Gold < CaravanGoldCost) return;

        int radius = civ.IsEvil
            ? (int)(ExpansionScanRadius * EvilExpansionMultiplier)
            : ExpansionScanRadius;
        var race = origin.Race ?? civ.Race;
        var affinity = new HashSet<string>(race.TerrainAffinity ?? Array.Empty<string>());

        int bestC = -1, bestR = -1;
        double bestScore = -1;
        // Sample candidate hexes around the origin; weight by affinity, distance,
        // and absence of nearby foreign cities. Sampling (vs full scan) keeps it
        // cheap for big maps.
        int samples = 80;
        for (int s = 0; s < samples; s++)
        {
            int c = origin.Col + _rng.NextInt(-radius, radius);
            int r = origin.Row + _rng.NextInt(-radius, radius);
            if ((uint)c >= MapW || (uint)r >= MapH) continue;
            if (!IsPassable(c, r)) continue;
            if (CityAt(c, r) != null) continue;

            double score = 1.0;
            string tname = TileNameAt(c, r);
            // HARD terrain lock: strict races (dwarves/elves) refuse to
            // expand off their biome — no village is founded there at all.
            if (race.StrictTerrain && affinity.Count > 0 && !affinity.Contains(tname))
                continue;
            if (affinity.Contains(tname)) score += 2.0;

            // Distance: prefer mid-range — too close = no expansion, too far = vulnerable.
            float d = HexDistance(origin.Col, origin.Row, c, r);
            score += (d > 2 && d < radius - 1) ? 0.6 : -0.5;

            // Penalize proximity to *other* civs' cities — but evil civ flips this:
            // it actively *seeks* foreign borders to crowd them out.
            float minForeign = float.MaxValue;
            foreach (var other in Civs)
            {
                if (other == civ) continue;
                foreach (var oc in other.Cities)
                {
                    float od = HexDistance(c, r, oc.Col, oc.Row);
                    if (od < minForeign) minForeign = od;
                }
            }
            if (minForeign != float.MaxValue)
            {
                score += civ.IsEvil ? (minForeign < 6 ? 1.5 : -0.2)
                                    : (minForeign < 4 ? -2.0 : 0.4);
            }

            score += _rng.Next() * 0.2; // jitter
            if (score > bestScore) { bestScore = score; bestC = c; bestR = r; }
        }

        if (bestC < 0) return;
        DispatchCaravan(origin, bestC, bestR);
    }

    /// <summary>Advance the simulation by one turn.</summary>
    /// <summary>Hexes where a battle was resolved during the most recent
    /// <see cref="EndTurn"/>. Cleared at the start of each turn; the renderer
    /// flashes a battle badge on these until the next turn.</summary>
    public readonly HashSet<(int Col, int Row, WorldLayer Layer)> RecentBattles = new();

    public void EndTurn()
    {
        RecentBattles.Clear();
        Turn++;
        foreach (var civ in Civs)
        {
            civ.Economy.Tick();

            // Civ-scope cards.
            for (int i = civ.Cards.Count - 1; i >= 0; i--)
            {
                ApplyCard(civ, null, civ.Cards[i]);
                civ.Cards[i].TurnsRemaining--;
                if (civ.Cards[i].TurnsRemaining <= 0) civ.Cards.RemoveAt(i);
            }
            if (civ.Cards.Count < MaxCardsPerCiv && (float)_rng.Next() < CivCardSpawnRate)
            {
                // Civ-scope cards: blend traits across every capital ruler so the
                // realm's character (cruel? wise?) shapes its national events.
                var civTraits = new List<Trait>();
                foreach (var capCity in civ.Capitals)
                {
                    var ruler = Entities.FirstOrDefault(e => e.AnchorCity == capCity);
                    if (ruler != null) civTraits.AddRange(ruler.Traits);
                }
                var spawned = CardLibrary.RollCiv(_rng, civ, civ.Cards, civTraits);
                if (spawned != null)
                {
                    civ.Cards.Add(spawned);
                    LogCardSpawn(civ, null, spawned);
                }
            }

            // City-scope cards.
            foreach (var city in civ.Cities)
            {
                for (int i = city.Cards.Count - 1; i >= 0; i--)
                {
                    ApplyCard(civ, city, city.Cards[i]);
                    city.Cards[i].TurnsRemaining--;
                    if (city.Cards[i].TurnsRemaining <= 0) city.Cards.RemoveAt(i);
                }
                if (city.Cards.Count < MaxCardsPerCity && (float)_rng.Next() < CityCardSpawnRate)
                {
                    // City-scope: this city's ruling Lord/Lady's traits drive bias.
                    var ruler = Entities.FirstOrDefault(e => e.AnchorCity == city);
                    var spawned = CardLibrary.RollCity(_rng, civ, city.Cards, ruler?.Traits);
                    if (spawned != null)
                    {
                        city.Cards.Add(spawned);
                        LogCardSpawn(civ, city, spawned);
                    }
                }
            }

            // Darkness drift toward race baseline — but the evil civ stays at 100
            // (locked). Non-evil civs are NOT clamped at 100 anymore: cards or
            // sustained pressure can push Darkness above 100, which triggers
            // CorruptCiv via DarknessCorruptionTick at end of turn.
            if (!civ.IsEvil)
            {
                float baseline = civ.Race.BaselineDarkness;
                civ.Darkness += (baseline - civ.Darkness) * DarknessDriftRate;
                if (civ.Darkness < 0f) civ.Darkness = 0f;
                // Upper bound only applied if not over the threshold — once over,
                // we let CorruptCiv take over.
            }
            else
            {
                civ.Darkness = 100f;
            }

            // Phase E: roll a new Hero for this civ?
            if ((float)_rng.Next() < HeroSpawnRate) SpawnHeroFor(civ);

            // Expansion AI: every civ rolls each turn to scout for an expansion
            // target and dispatch a settler caravan. Evil civ rolls more often
            // and reaches further (see EvilExpansionMultiplier).
            TryExpand(civ);
            // Diplomacy: each civ rolls to negotiate a fresh trade route. Evil
            // civ rolls *forceful* tribute against any non-evil neighbor.
            TryNegotiateTrade(civ);
        }

        // Cancel any voluntary trade routes whose civs have soured to Hostile/War.
        EnforceTradeRouteValidity();

        // War system: border tension drift → auto-war declaration → wartime
        // recruitment → battle resolution → siege/conquest → peace AI. Order
        // matters: tension first sets the stage, recruitment fields fresh
        // armies, then those armies battle/siege, then we evaluate peace.
        BorderTensionTick();
        WartimeRecruitTick();
        MaintainGarrisonsTick();
        ResolveBattlesTick();
        SiegeTick();
        PeaceAITick();
        DemobilizeIdleArmiesTick();

        // Phase B: Darkness corruption — any civ over 100 flips evil. Then
        // collapse tick drains any Collapsing civs out of existence. Finally a
        // safety sweep wipes orphaned entities of any cityless realm.
        DarknessCorruptionTick();
        CollapseTick();
        SweepDefeatedRealms();

        // Phase C: vampire hordes wander + attack, then infestations grow + apply.
        // Order: hordes move (and may plant nests on contact); battles resolve
        // any horde that meets an army; then the world-wide infestation pass
        // ticks growth/conversion/eruption.
        MoveVampireHordesTick();
        ResolveVampireBattlesTick();
        InfestationTick();

        // Resource pass: harvest finite tile yields into civ stockpiles, then
        // attempt natural growth (gated on Food / Gold availability — cities
        // *can only grow with gold or resources*, otherwise stagnate).
        HarvestTurn();
        GrowTurn();

        // Real-citizen lifecycle: age every Person by 1 year and roll natural
        // mortality against their race lifespan (modulated by civ darkness for
        // mortal races; elves are unaffected). Card-driven deaths already moved
        // their victims to Deceased via AdjustCityPopulation above.
        AgeAndCullCitizens();

        // Tick every entity's action queue. Settler caravans move toward their
        // target and die on arrival (founding a village). Trade caravans bounce
        // forever — on each arrival apply a delivery transfer + swap target.
        // Heroes/Armies wander; Lord/Lady stay put.
        for (int i = Entities.Count - 1; i >= 0; i--)
        {
            var e = Entities[i];
            if (e.Type == EntityType.Caravan)
            {
                bool arrived = MoveCaravanTowardTarget(e);
                if (e.ActionQueue.Count > 0) e.ActionQueue[0].TurnsRemaining--;
                if (arrived)
                {
                    SettleCaravan(e);
                    Entities.RemoveAt(i);
                }
                continue;
            }
            if (e.Type == EntityType.TradeCaravan)
            {
                // If the route was canceled, this caravan should already have
                // been removed in EndTradeRoute — defensive: also drop here.
                if (e.Route == null || !TradeRoutes.Contains(e.Route))
                { Entities.RemoveAt(i); continue; }
                bool arrived = MoveCaravanTowardTarget(e);
                if (arrived) ApplyTradeDelivery(e);
                continue;
            }
            if (e.ActionQueue.Count == 0) { TopUpQueue(e); continue; }
            var head = e.ActionQueue[0];
            head.TurnsRemaining--;
            if (e.Type == EntityType.Hero || e.Type == EntityType.Army) NudgeHero(e);
            if (head.TurnsRemaining <= 0)
            {
                e.ActionQueue.RemoveAt(0);
                TopUpQueue(e);
            }
        }
    }

    /// <summary>Populate a freshly-built city with N real citizens (every soul a
    /// named, aged, occupied Person). Called from world build for non-evil cities.
    /// Evil-civ cities use <see cref="City.SetAbstractPopulation"/> instead.</summary>
    public void SeedRealCitizens(City city, int count)
    {
        var race = city.Race ?? city.Owner.Race;
        city.Inhabitants = new List<Person>(count);
        city.Deceased   = new List<Person>();
        for (int i = 0; i < count; i++)
        {
            int age = Demographics.RandomSettledAge(_rng, race);
            city.Inhabitants.Add(NewPerson(race, age));
        }
    }

    private Person NewPerson(RaceDef race, int age)
    {
        bool male = _rng.Next() < race.LordRatio;
        var gender = male ? Gender.Male : Gender.Female;
        var (fn, sn) = NameLibrary.PickName(_rng, race, gender);
        return new Person
        {
            FirstName = fn, Surname = sn,
            Race = race, Gender = gender,
            Age = age,
            Occupation = OccupationLibrary.Roll(_rng, race, age),
        };
    }

    /// <summary>Central population mutator. For real-citizen cities: spawns Persons
    /// (delta &gt; 0) or kills the oldest first then random (delta &lt; 0). For
    /// abstract evil cities: just adjusts the integer counter.</summary>
    public void AdjustCityPopulation(City city, int delta, string cause)
    {
        if (delta == 0) return;
        if (city.Inhabitants == null)
        {
            city.SetAbstractPopulation(city.Population + delta);
            return;
        }
        var race = city.Race ?? city.Owner.Race;
        if (delta > 0)
        {
            for (int i = 0; i < delta; i++)
            {
                int age = Demographics.NewcomerAge(_rng, race);
                city.Inhabitants.Add(NewPerson(race, age));
            }
        }
        else
        {
            int toKill = Math.Min(-delta, city.Inhabitants.Count);
            // Card-driven losses (Plague, Famine, etc.) bias toward the elderly and
            // the very young — historically accurate, and keeps the demographic
            // pyramid plausible. Conscription (Army) prefers prime adults.
            bool conscription = cause == "Conscripted";
            for (int i = 0; i < toKill; i++)
            {
                int idx = PickVictimIndex(city.Inhabitants, race, conscription);
                if (idx < 0) break;
                var victim = city.Inhabitants[idx];
                victim.IsAlive    = false;
                victim.DeathTurn  = Turn;
                victim.CauseOfDeath = cause;
                city.Inhabitants.RemoveAt(idx);
                city.Deceased!.Add(victim);
            }
        }
    }

    private int PickVictimIndex(List<Person> pool, RaceDef race, bool conscription)
    {
        if (pool.Count == 0) return -1;
        int adult = Demographics.AdultAge(race);
        // Up to 16 weighted samples — pick the one with the highest victim-score.
        int bestIdx = _rng.NextInt(0, pool.Count - 1);
        double bestScore = -1;
        int samples = Math.Min(16, pool.Count);
        for (int s = 0; s < samples; s++)
        {
            int i = _rng.NextInt(0, pool.Count - 1);
            var p = pool[i];
            double score;
            if (conscription)
            {
                // Prime fighting-age adults get conscripted first.
                int peak = adult * 2;
                score = 1.0 / (1 + Math.Abs(p.Age - peak));
            }
            else
            {
                // Disasters take the very old and the very young hardest.
                double t = p.Age / (double)Math.Max(1, Demographics.ExpectedLifespan(race));
                score = (p.Age < adult ? 0.6 : 0.2) + t * 1.2;
            }
            score += _rng.Next() * 0.05; // tiny jitter
            if (score > bestScore) { bestScore = score; bestIdx = i; }
        }
        return bestIdx;
    }

    /// <summary>Per-turn aging + natural-cause mortality pass over every real-citizen
    /// city. Ages every Person by 1, then rolls for natural death (skipped entirely
    /// for immortal races). Civ darkness shortens effective lifespan.</summary>
    private void AgeAndCullCitizens()
    {
        foreach (var civ in Civs)
        {
            if (civ.IsEvil) continue;
            float darkness = civ.Darkness;
            foreach (var city in civ.Cities)
            {
                if (city.Inhabitants == null) continue;
                var inhabs = city.Inhabitants;
                for (int i = inhabs.Count - 1; i >= 0; i--)
                {
                    var p = inhabs[i];
                    p.Age++;
                    // Promote children into a real role once they reach adult age.
                    int adult = Demographics.AdultAge(p.Race);
                    if (p.Occupation == "Child" && p.Age >= adult)
                        p.Occupation = OccupationLibrary.Roll(_rng, p.Race, p.Age);

                    double pDie = Demographics.NaturalDeathChance(p.Age, p.Race, darkness);
                    if (pDie > 0 && _rng.Next() < pDie)
                    {
                        p.IsAlive = false;
                        p.DeathTurn = Turn;
                        p.CauseOfDeath = "Old age";
                        inhabs.RemoveAt(i);
                        city.Deceased!.Add(p);
                    }
                }
            }
        }
    }

    private void NudgeHero(Entity e)
    {
        // Six odd-r neighbors; pick one that's in bounds.
        int[][] dc = { new[] { 1, -1, 0, -1, 0, -1 }, new[] { 1, -1, 1, 0, 1, 0 } };
        int[]   dr = { 0, 0, -1, -1, 1, 1 };
        for (int tries = 0; tries < 8; tries++)
        {
            int k = _rng.NextInt(0, 5);
            int nc = e.Col + dc[e.Row & 1][k];
            int nr = e.Row + dr[k];
            if ((uint)nc < MapW && (uint)nr < MapH) { e.Col = nc; e.Row = nr; return; }
        }
    }

    public List<Entity> EntitiesAt(int col, int row)
    {
        var list = new List<Entity>();
        foreach (var e in Entities) if (e.Col == col && e.Row == row) list.Add(e);
        return list;
    }

    /// <summary>Apply a card's per-turn deltas, sign-flipping Negatives for evil civs.</summary>
    private void ApplyCard(Civilization civ, City? city, StatusCard card)
    {
        int popDelta = card.PopDelta;
        float goldDelta = card.GoldDelta;
        float darkDelta = card.DarkDelta;
        if (civ.IsEvil && card.Kind == CardKind.Negative)
        {
            popDelta = -popDelta;
            goldDelta = -goldDelta;
            darkDelta = 0f; // evil darkness is locked, no drift either way
        }
        if (city != null && popDelta != 0)
            AdjustCityPopulation(city, popDelta, card.Type.ToString());
        civ.Economy.Gold = Math.Max(0f, civ.Economy.Gold + goldDelta);
        if (!civ.IsEvil)
            civ.Darkness = Math.Clamp(civ.Darkness + darkDelta, 0f, 100f);
    }

    private void LogCardSpawn(Civilization civ, City? city, StatusCard card)
    {
        string flipTag = (civ.IsEvil && card.Kind == CardKind.Negative) ? " [BOOM]" : "";
        string target = city?.Name ?? civ.Name;
        OnLog?.Invoke($"T{Turn} {target}: {card.Type} ({card.TurnsRemaining}t){flipTag}");
    }

    public City? CityAt(int col, int row)
    {
        foreach (var civ in Civs)
            foreach (var c in civ.Cities)
                if (c.Col == col && c.Row == row) return c;
        return null;
    }

    /// <summary>Recompute the per-tile dominance map from current city positions and dominion
    /// radii, with optional terrain-affinity weighting (asymmetric kingdom shapes).
    /// Pass <paramref name="layer"/> to filter which cities contribute — surface cities
    /// project into the surface dom map, underworld cities into the underworld dom map.
    /// Cities on the other layer are skipped entirely so the two dominion maps are
    /// independent.
    /// Pass <paramref name="isWater"/> so water tiles (rivers, lakes, ocean — surface
    /// or underground) stay permanently unowned regardless of how close a city sits.
    /// Civs cannot project influence over the sea.</summary>
    public void ComputeDominion(sbyte[] domMap, int w, int h, Func<int, int, string>? tileNameAt = null,
        WorldLayer layer = WorldLayer.Surface,
        Func<int, int, bool>? isWater = null)
    {
        // Cache the array so border-tension AI / UI can read it without a callback.
        // Different layer → different cache slot.
        if (layer == WorldLayer.Underworld) UnderDomMap = domMap;
        else                                DomMap      = domMap;

        var best = new float[w * h];
        Array.Fill(best, float.MaxValue);
        Array.Fill(domMap, (sbyte)-1);

        var affinityByRace = new Dictionary<RaceDef, HashSet<string>>();
        foreach (var r in Races) affinityByRace[r] = new HashSet<string>(r.TerrainAffinity);

        foreach (var civ in Civs)
        {
            // Evil civ uses a "cancerous" dominion: per-tile noise warps the effective
            // radius and a separate tendril noise lets favored cells claim far outside
            // the nominal disk, producing irregular blotches and disconnected patches.
            bool cancer = civ.IsEvil;
            // Search rect must be big enough to include tendril-extended cells too.
            float maxStretch = cancer ? 2.6f : 1f;

            foreach (var city in civ.Cities)
            {
                if (city.Layer != layer) continue;
                var race = city.Race ?? civ.Race;
                var affinity = affinityByRace.TryGetValue(race, out var set) ? set : new HashSet<string>();
                // HARD terrain lock: strict races (dwarves → mountains,
                // elves → forests) can only hold SURFACE dominion on their
                // affinity biomes. The underworld is exempt — dwarven cavern
                // holds expand there over cave tiles (which aren't named
                // "Mountains"), so the strict gate must not block them.
                bool strict = race.StrictTerrain && tileNameAt != null
                              && affinity.Count > 0 && layer == WorldLayer.Surface;
                float bonus = MathF.Max(0.1f, race.AffinityRadiusBonus);
                float penalty = MathF.Max(0.1f, race.HostileRadiusPenalty);
                int baseRad = city.DominionRadius;
                int searchRad = (int)MathF.Ceiling(baseRad * MathF.Max(bonus, penalty) * maxStretch);
                int rMin = Math.Max(0, city.Row - searchRad);
                int rMax = Math.Min(h - 1, city.Row + searchRad);
                int cMin = Math.Max(0, city.Col - searchRad);
                int cMax = Math.Min(w - 1, city.Col + searchRad);
                for (int rr = rMin; rr <= rMax; rr++)
                for (int cc = cMin; cc <= cMax; cc++)
                {
                    // Hard rule: civs cannot hold water tiles. Skip before
                    // doing any distance/affinity work — saves cycles too.
                    if (isWater != null && isWater(cc, rr)) continue;
                    float d = HexDistance(city.Col, city.Row, cc, rr);
                    float effectiveRad = baseRad;
                    if (tileNameAt != null)
                    {
                        string tname = tileNameAt(cc, rr);
                        // Strict races never claim off-affinity terrain — the
                        // domain is confined to their biome entirely.
                        if (strict && !affinity.Contains(tname)) continue;
                        effectiveRad *= affinity.Contains(tname) ? bonus : penalty;
                    }

                    bool claim = false;
                    if (cancer)
                    {
                        // Lumpy boundary: per-tile noise multiplier in [0.4, 2.0].
                        float n = _evilNoise.Fbm(cc * 0.18f, rr * 0.18f, 3);
                        float lumpy = effectiveRad * (0.4f + 1.6f * n);
                        if (d <= lumpy) claim = true;
                        // Tendril patches: a separate, sparser noise lets a few "growths"
                        // claim cells well past the normal boundary.
                        if (!claim && d <= effectiveRad * 2.5f)
                        {
                            float tn = _evilNoise.Fbm(cc * 0.07f + 53.7f, rr * 0.07f + 91.3f, 2);
                            if (tn > 0.78f) claim = true;
                        }
                    }
                    else
                    {
                        if (d <= effectiveRad) claim = true;
                    }
                    if (!claim) continue;

                    int ni = rr * w + cc;
                    if (d < best[ni])
                    {
                        best[ni] = d;
                        domMap[ni] = (sbyte)civ.Index;
                    }
                }
            }
        }
    }

    private static float HexDistance(int c1, int r1, int c2, int r2)
    {
        int q1 = c1 - (r1 - (r1 & 1)) / 2; int s1 = -q1 - r1;
        int q2 = c2 - (r2 - (r2 & 1)) / 2; int s2 = -q2 - r2;
        return (Math.Abs(q1 - q2) + Math.Abs(r1 - r2) + Math.Abs(s1 - s2)) / 2f;
    }
}
