namespace HexStrategyGameApp;

/// <summary>
/// A civilization in the simulation. One per nation index in the existing _civMap
/// (currently 3 — Blue/Red/Purple slots). Race comes from data; sprite color slot
/// (used by the Civilization filter / settlement icons) is the Index.
///
/// Cards on civilizations are kingdom-wide (national debt, golden age, etc.).
/// City-scope cards live on individual <see cref="City"/> instances.
/// </summary>
public sealed class Civilization
{
    /// <summary>0/1/2/3… — sprite color slot. Used for tile tinting + UI lookup.</summary>
    public int Index;
    /// <summary>The leadership / "core" race. For non-evil civs every City shares this
    /// race. For the evil civ it's the leader race; individual cities have their own
    /// race from a pool (Goblin/Orc/Demon/corrupted).</summary>
    public RaceDef Race { get; set; } = null!;
    public string Name { get; set; } = "";
    public Economy Economy { get; } = new();
    public List<City> Cities { get; } = new();
    public List<StatusCard> Cards { get; } = new();
    /// <summary>0..100. Higher = more chance of negative cards rolling each turn.</summary>
    public float Darkness;
    public float GrowthRate;

    /// <summary>True for any evil civ — the always-spawned main one *and* any normal
    /// civ that crossed Darkness 100 and got corrupted (see Sim.CorruptCiv).
    /// Effects: Negative card deltas are sign-flipped (Plague → growth, Famine →
    /// gold); Darkness is locked at 100; tiles tinted dark on the map; cities
    /// default to slave labor; relations toward non-evil civs lock at War.</summary>
    public bool IsEvil;

    /// <summary>True only for the *main* evil civ (the always-spawned "Shadow").
    /// Distinguishes it from civs that got corrupted via Darkness — only the main
    /// one triggers a world-collapse cascade if its capital falls.</summary>
    public bool IsMainEvil;

    /// <summary>True after this civ's last capital was conquered and it is in
    /// terminal decay. Each turn it bleeds gold + population, armies disband,
    /// and eventually it disappears entirely. Set by Sim.CollapseCiv.</summary>
    public bool Collapsing;
    /// <summary>Turn this civ entered <see cref="Collapsing"/> state.</summary>
    public int CollapseTurn = -1;

    /// <summary>Title for the ruler of a *capital* city of this civ. Non-evil civs
    /// use "King"/"Queen"; evil civs roll a creative gender-neutral title from a
    /// pool ("Dread Tyrant", "Voidcrown", etc.) at civ creation. Non-capital
    /// cities still use Lord/Lady regardless.</summary>
    public string CapitalTitleM = "King";
    public string CapitalTitleF = "Queen";

    /// <summary>RGB tint used by the Civilization filter and city UI. Defaults to Race.Color
    /// for normal civs; evil civ overrides via JSON.</summary>
    public int[] Color { get; set; } = new[] { 200, 200, 200 };

    public IEnumerable<City> Capitals => Cities.Where(c => c.IsCapital);
    public int TotalPopulation => Cities.Sum(c => c.Population);

    /// <summary>Civ-wide resource stockpile. Cities harvest from their dominion
    /// tiles into this pile each turn; growth ticks then spend Food (or Gold)
    /// from it to add new citizens. One unified pile per civ — there's no
    /// per-city granularity for now (resources are pooled at the realm level).</summary>
    public Dictionary<ResourceType, float> Stockpile { get; } = new();

    public float GetStock(ResourceType t) => Stockpile.TryGetValue(t, out var v) ? v : 0f;
    public void  AddStock(ResourceType t, float n)
    {
        if (n == 0) return;
        Stockpile[t] = MathF.Max(0f, GetStock(t) + n);
    }
}
