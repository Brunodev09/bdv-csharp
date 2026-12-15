namespace HexStrategyGameApp;

/// <summary>
/// One real, named civilian. Replaces the abstract integer "population" counter for
/// every non-evil city — every soul that contributes to a city's Population is an
/// instance of this class. The evil civilization keeps the abstract counter (no
/// Inhabitants list) so we don't have to model goblin/orc/demon lives one-by-one.
///
/// Lifecycle: born (Age starts low) → ages 1 year per turn → dies of old age
/// (random roll past their race's expected lifespan) or from card effects (plague,
/// famine, etc.). Dead Persons are not deleted — they move to the city's Deceased
/// list so the player can still see "Khalida Stoneveil — Healer, age 71, died T34".
/// </summary>
public sealed class Person
{
    public string FirstName = "";
    public string Surname = "";
    public RaceDef Race = null!;
    public Gender Gender;
    /// <summary>Years lived. Increments by 1 each turn while alive.</summary>
    public int Age;
    /// <summary>Profession label drawn from <see cref="OccupationLibrary"/>.</summary>
    public string Occupation = "";
    /// <summary>True while drawing breath. False once dead — stays in city's
    /// Deceased list with <see cref="DeathTurn"/> set.</summary>
    public bool IsAlive = true;
    /// <summary>Turn number on which this person died. -1 while alive.</summary>
    public int DeathTurn = -1;
    /// <summary>Why they died — "Old age", "Plague", "Famine", "Battle", etc.</summary>
    public string CauseOfDeath = "";

    /// <summary>True if this person was enslaved by an evil-civ tribute caravan.
    /// Slaves don't count toward citizen growth, age normally, and live in the
    /// destination city's <see cref="City.Slaves"/> list (separate from Inhabitants).
    /// Set on the very Persons that get transferred — their backstory is preserved.</summary>
    public bool IsSlave;
    /// <summary>If this person was enslaved, the realm they originally belonged to.
    /// Lets the UI show "captured from the Human Realm 1 of <prev city>".</summary>
    public string EnslavedFrom = "";
    /// <summary>Turn on which this person was enslaved (for the city's history).</summary>
    public int EnslavedTurn = -1;

    /// <summary>True if this person has been turned by a vampire infestation.
    /// Vampires count toward city population (still alive — undead, not dead),
    /// but they spread the curse further each turn and bias the city toward
    /// being consumed if severity climbs.</summary>
    public bool IsVampire;
    /// <summary>Turn this person was turned (-1 if never).</summary>
    public int TurnedTurn = -1;

    public string FullName => string.IsNullOrEmpty(Surname) ? FirstName : $"{FirstName} {Surname}";
    public string Status => IsAlive
        ? (IsVampire ? "Vampire" : (IsSlave ? "Enslaved" : "Alive"))
        : $"Dead (T{DeathTurn})";
}
