namespace HexStrategyGameApp;

/// <summary>
/// One settlement. Pinned to a hex (Col, Row) — matches the existing _civMap entry
/// at that index. Tier mirrors the existing rank system (0 village → 3 fortress).
/// Status cards apply per-turn effects to population/economy/etc.
///
/// Population model: every non-evil city carries a real <see cref="Inhabitants"/>
/// list (one Person per soul). The integer <see cref="Population"/> is then *derived*
/// from that list. The evil civ keeps the abstract counter (UseRealCitizens=false,
/// _abstractPopulation field) — we don't model individual goblins/orcs/demons.
/// </summary>
public sealed class City
{
    public string Name { get; set; } = "";
    public int Col;
    public int Row;
    /// <summary>Which world layer this city lives on. Surface = normal map;
    /// Underworld = the cavern network. Defaults to Surface so existing code
    /// that never sets Layer keeps behaving exactly as before.</summary>
    public WorldLayer Layer = WorldLayer.Surface;
    /// <summary>0=Village, 1=City, 2=Castle, 3=Fortress.</summary>
    public int Tier;
    public bool IsCapital;
    public Civilization Owner = null!;
    /// <summary>The race that *populates* this city. For normal civs always equals
    /// Owner.Race; for the evil civ it's drawn from the evil race pool, so a single
    /// civ can host Goblin / Orc / Demon / Corrupted-Human / Corrupted-Elf / etc.
    /// cities side-by-side. Drives dominion math (uses this race's affinity).</summary>
    public RaceDef Race { get; set; } = null!;
    public List<CityAddon> Addons { get; } = new();
    public List<StatusCard> Cards { get; } = new();

    /// <summary>Living citizens. Null for evil-civ cities (which use <see cref="_abstractPopulation"/>).</summary>
    public List<Person>? Inhabitants;
    /// <summary>Persons who have died here (old age, plague, war, etc.). Kept for
    /// historical lookup — UI can show the cemetery. Null for evil-civ cities.</summary>
    public List<Person>? Deceased;
    /// <summary>People held in bondage at this city. Tracked separately from
    /// <see cref="Inhabitants"/> so the citizenry count doesn't include slaves.
    /// Populated by forceful trade routes (evil civ) — Persons keep their full
    /// identity (name, race, age, occupation) so the player can see who the
    /// shadow has dragged off.</summary>
    public List<Person>? Slaves;
    /// <summary>True = this city employs slave labor, gaining a harvest bonus.
    /// Humans can opt-in per-city (race must allow); evil civ defaults all
    /// cities to true. Other races' cities cannot enable it (see
    /// <see cref="RaceDef.CanUseSlaves"/>).</summary>
    public bool UseSlaveLabor;

    /// <summary>Civ currently besieging this city, or null. Set when an enemy
    /// army parks on this city's hex with no defending army present. Cleared
    /// when the besieging army leaves, dies, or finishes the siege (capture).</summary>
    public Civilization? SiegeBy;
    /// <summary>Turns the current siege has been in progress. Resets to 0 when
    /// the besieger leaves. When it reaches <see cref="Sim.SiegeTurnsToCapture"/>
    /// the city flips ownership to <see cref="SiegeBy"/>.</summary>
    public int SiegeTurns;

    /// <summary>Active infestations corrupting this city from within (vampire
    /// nests, orc undercities, …). Each ticks per turn and can be cleansed
    /// by spending gold from the city panel.</summary>
    public List<Infestation> Infestations { get; } = new();

    /// <summary>True for cities that model individual citizens (i.e. <see cref="Inhabitants"/>
    /// is non-null). False = abstract integer counter only (evil civ).</summary>
    public bool UseRealCitizens => Inhabitants != null;

    private int _abstractPopulation;

    /// <summary>Total living population. Reads from <see cref="Inhabitants"/> if real
    /// citizens are modeled, otherwise from the abstract integer field. Setter is
    /// only valid for abstract cities — for real-citizen cities, pop is mutated by
    /// adding/removing Person instances via <see cref="Sim.AdjustCityPopulation"/>.</summary>
    public int Population
    {
        get => Inhabitants?.Count ?? _abstractPopulation;
        set
        {
            if (Inhabitants != null)
                throw new System.InvalidOperationException(
                    $"City '{Name}' uses real citizens — call Sim.AdjustCityPopulation instead of setting Population directly.");
            _abstractPopulation = System.Math.Max(0, value);
        }
    }

    /// <summary>Set the initial population for an abstract (evil-civ) city. No-op
    /// (and asserts) if real citizens are in use.</summary>
    public void SetAbstractPopulation(int n)
    {
        if (Inhabitants != null)
            throw new System.InvalidOperationException(
                $"City '{Name}' uses real citizens — cannot set abstract population.");
        _abstractPopulation = System.Math.Max(0, n);
    }

    public string TierName => Tier switch
    {
        0 => "Village",
        1 => "City",
        2 => "Castle",
        3 => "Fortress",
        _ => "?",
    };

    /// <summary>How far this city's dominion reaches, in hex distance. Base value comes
    /// from the owning race's <see cref="RaceDef.DominionRadiusByTier"/> array (defaults
    /// 2/3/5/8 for village/city/castle/fortress). Population modulates [-50%, +0%] so
    /// a Plague-gutted city visibly shrinks its borders next turn. Civ-level dominion
    /// is the union of every city's disk with closest-claim winning overlaps.</summary>
    public int DominionRadius
    {
        get
        {
            var src = Race ?? Owner?.Race;
            var tiers = src?.DominionRadiusByTier;
            int baseRadius = (tiers != null && Tier >= 0 && Tier < tiers.Length) ? tiers[Tier] : 2;
            int starting = src?.StartingPopulation ?? 100;
            float popFactor = MathF.Max(0.5f, MathF.Min(1f, Population / (float)starting));
            return Math.Max(1, (int)MathF.Round(baseRadius * popFactor));
        }
    }
}
