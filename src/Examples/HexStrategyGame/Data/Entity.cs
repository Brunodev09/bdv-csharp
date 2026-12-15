namespace HexStrategyGameApp;

public enum EntityType { Lord, Lady, Hero, Army, Caravan, TradeCaravan, VampireHorde }
public enum Gender { Male, Female }

/// <summary>
/// One named, moving (or pinned) actor in the simulation. Lord/Lady are bound to
/// a <see cref="AnchorCity"/> and don't move; Hero is a single individual that
/// roams the map; Army is a soldier-pool detachment drawn from a city's population.
///
/// Every entity owns an <see cref="ActionQueue"/> — ordered list of intentions
/// (Fight Bandits, Diplomatic Encounter, Reinforce, …). Each turn the head action's
/// duration ticks down; on completion it pops and the next action takes over. AI
/// fills empty queues with random rolls from <see cref="ActionLibrary"/>.
/// </summary>
public sealed class Entity
{
    public EntityType Type;
    public Gender Gender;
    public string FirstName = "";
    public string Surname = "";
    public RaceDef Race = null!;
    public Civilization Owner = null!;
    public int Col;
    public int Row;
    /// <summary>Which world layer this entity is currently on. Surface by
    /// default; transitions to Underworld only on a PortalMask tile.</summary>
    public WorldLayer Layer = WorldLayer.Surface;
    /// <summary>For Lord/Lady: the city they govern. Null for Hero/Army/Caravan.</summary>
    public City? AnchorCity;
    /// <summary>Soldiers (Army) or 1 (Hero/Lord/Lady). Caravan: passenger count
    /// (mirrors <see cref="Passengers"/>.Count when real citizens are carried).</summary>
    public int Strength = 1;
    public List<EntityAction> ActionQueue { get; } = new();

    /// <summary>For Caravan only: the real Persons being relocated. On settlement
    /// at the target hex these become the new village's <see cref="City.Inhabitants"/>.
    /// Null for every other entity type.</summary>
    public List<Person>? Passengers;
    /// <summary>For Caravan only: target hex to settle at. Caravan moves 1 hex per
    /// turn toward this; on arrival it spawns a village and is removed.</summary>
    public int? TargetCol;
    public int? TargetRow;
    /// <summary>For Caravan only: the civ that dispatched it. Same as Owner for
    /// normal cases — kept explicit so a future "diplomatic envoy" caravan
    /// dispatched by one civ to *another* civ's hex can still be modeled.</summary>
    public Civilization? OriginCiv;

    /// <summary>For TradeCaravan only: the route this caravan ferries. Used to
    /// look up the other endpoint and apply gold/resource/slave transfer on
    /// arrival, then swap target back. Null when the route ends → caravan dies
    /// next turn.</summary>
    public TradeRoute? Route;

    /// <summary>Personality traits, rolled at creation for Lord/Lady/Hero/Monarch
    /// types. Bias which status cards spawn in the city/realm they govern,
    /// influence epithet selection, and (later) shape AI decisions. Other
    /// entity types (Army/Caravan) carry an empty list.</summary>
    public List<Trait> Traits { get; } = new();

    // ── Deeds (drive epithet selection) ─────────────────────────────────
    public int BattlesWon;
    public int CitiesConquered;
    public int CitiesFounded;
    public int PeopleEnslaved;
    public int TurnSpawned;

    /// <summary>Honorific won by deeds — "the Cruel", "the Conqueror", etc.
    /// Empty until the first qualifying deed. Updated by EpithetLibrary
    /// whenever stats change.</summary>
    public string Epithet = "";

    /// <summary>Display name including epithet — "Aldric Stormfall the Conqueror"
    /// when an epithet has been earned, just "Aldric Stormfall" otherwise.</summary>
    public string FullName
    {
        get
        {
            string baseName = string.IsNullOrEmpty(Surname) ? FirstName : $"{FirstName} {Surname}";
            return string.IsNullOrEmpty(Epithet) ? baseName : $"{baseName} {Epithet}";
        }
    }

    public string TypeLabel => Type switch
    {
        // Capital rulers get the civ's CapitalTitle (King/Queen for normal civs,
        // a creative gender-neutral evil title for evil civs); non-capital
        // settlements still use Lord/Lady.
        EntityType.Lord => AnchorCity?.IsCapital == true && Owner != null
                              ? Owner.CapitalTitleM : "Lord",
        EntityType.Lady => AnchorCity?.IsCapital == true && Owner != null
                              ? Owner.CapitalTitleF : "Lady",
        EntityType.Hero         => Gender == Gender.Female ? "Heroine" : "Hero",
        EntityType.Army         => "Army",
        EntityType.Caravan      => "Caravan",
        EntityType.TradeCaravan => Route?.IsForceful == true ? "Tribute Caravan" : "Trade Caravan",
        EntityType.VampireHorde => "Vampire Horde",
        _ => "Entity",
    };
}

public sealed class EntityAction
{
    public string Description = "";
    public int TurnsRemaining;
    public int InitialDuration;
    public int? TargetCol;
    public int? TargetRow;

    public string Display => $"{Description} — {TurnsRemaining}/{InitialDuration} turns";
}
