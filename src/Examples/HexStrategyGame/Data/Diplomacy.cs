namespace HexStrategyGameApp;

/// <summary>
/// Pairwise diplomatic stance between two civilizations. Higher entries are warmer,
/// lower are colder; the discrete buckets gate gameplay (trade requires Peace+,
/// alliances reveal scouts, war permits offensive moves). Numeric <see cref="Opinion"/>
/// drifts on a -100..+100 scale and pushes the stance up/down as it crosses thresholds.
/// </summary>
public enum Stance : byte
{
    War      = 0,
    Hostile  = 1,
    Tense    = 2,
    Peace    = 3,
    Friendly = 4,
    Allied   = 5,
}

/// <summary>Per-pair diplomatic state. Symmetric: (A,B) and (B,A) refer to the same
/// instance — <see cref="Sim"/> stores a single record per unordered pair.</summary>
public sealed class RelationState
{
    /// <summary>Current stance bucket. Mutated explicitly by diplomatic actions
    /// (declare war, sign treaty) and implicitly when <see cref="Opinion"/> drifts
    /// past a threshold (e.g., -60 forces Hostile, -90 forces War).</summary>
    public Stance Stance = Stance.Peace;
    /// <summary>Drift score in [-100, +100]. Positive deltas come from trade,
    /// gifts, shared enemies; negative from broken treaties, raids, ideology.</summary>
    public int Opinion = 0;
    /// <summary>Locked = the relation cannot be changed by diplomatic actions
    /// (used for the evil civ's permanent War with everyone). Opinion ignores
    /// drift; Stance can't be downgraded *or* upgraded.</summary>
    public bool Locked = false;

    // ── War metadata ───────────────────────────────────────────────────────
    /// <summary>Turn this pair entered <see cref="Stance.War"/>. -1 if never.</summary>
    public int TurnWarStarted = -1;
    /// <summary>Casualties suffered by CivA (lower-Index of the pair) since
    /// the current war began. Drives the AI peace-proposal threshold.</summary>
    public int CasualtiesA;
    /// <summary>Casualties suffered by CivB (higher-Index of the pair).</summary>
    public int CasualtiesB;
    /// <summary>Cities CivA has had captured by CivB during this war.</summary>
    public int CitiesLostA;
    /// <summary>Cities CivB has had captured by CivA during this war.</summary>
    public int CitiesLostB;
    /// <summary>True for one tick after a peace deal — used by the UI to flag
    /// "armistice signed!" then resets next turn.</summary>
    public bool RecentlySettled;

    public void ResetWarCounters()
    {
        TurnWarStarted  = -1;
        CasualtiesA     = 0;
        CasualtiesB     = 0;
        CitiesLostA     = 0;
        CitiesLostB     = 0;
    }

    /// <summary>Adjust opinion by <paramref name="delta"/>, clamped, and let it
    /// pull stance toward the matching bucket. Locked relations no-op.</summary>
    public void Adjust(int delta)
    {
        if (Locked) return;
        Opinion = System.Math.Clamp(Opinion + delta, -100, 100);
        var implied = StanceFromOpinion(Opinion);
        // Drift only nudges by one step at a time so a single trade doesn't flip
        // war into alliance — explicit diplomatic actions are needed for big jumps.
        if (implied > Stance && (int)implied - (int)Stance >= 1) Stance = (Stance)((int)Stance + 1);
        else if (implied < Stance && (int)Stance - (int)implied >= 1) Stance = (Stance)((int)Stance - 1);
    }

    /// <summary>Map an opinion score to the natural stance bucket it implies.
    /// Used by <see cref="Adjust"/> to pull stance over time.</summary>
    public static Stance StanceFromOpinion(int op)
    {
        if (op <= -80) return Stance.War;
        if (op <= -40) return Stance.Hostile;
        if (op <= -10) return Stance.Tense;
        if (op <   25) return Stance.Peace;
        if (op <   60) return Stance.Friendly;
        return Stance.Allied;
    }

    public static System.Drawing.Color StanceColor(Stance s) => s switch
    {
        Stance.War      => System.Drawing.Color.FromArgb(255, 80,  80),
        Stance.Hostile  => System.Drawing.Color.FromArgb(255, 130, 80),
        Stance.Tense    => System.Drawing.Color.FromArgb(220, 200, 100),
        Stance.Peace    => System.Drawing.Color.FromArgb(200, 210, 230),
        Stance.Friendly => System.Drawing.Color.FromArgb(140, 220, 170),
        Stance.Allied   => System.Drawing.Color.FromArgb(120, 200, 255),
        _               => System.Drawing.Color.White,
    };
}

/// <summary>Storage for the diplomacy matrix on <see cref="Sim"/>. Keys the dict by
/// the unordered pair (lower-Index, higher-Index) so a single lookup hits both
/// (A,B) and (B,A). A self-pair (A,A) is intentionally absent — meaningless.</summary>
public sealed class DiplomacyMatrix
{
    private readonly System.Collections.Generic.Dictionary<(int, int), RelationState> _map = new();

    public RelationState GetOrCreate(Civilization a, Civilization b)
    {
        if (a == b) throw new System.InvalidOperationException("Self-pair has no relation");
        var key = a.Index < b.Index ? (a.Index, b.Index) : (b.Index, a.Index);
        if (!_map.TryGetValue(key, out var rel))
        {
            rel = new RelationState();
            _map[key] = rel;
        }
        return rel;
    }

    public RelationState? Get(Civilization a, Civilization b)
    {
        if (a == b) return null;
        var key = a.Index < b.Index ? (a.Index, b.Index) : (b.Index, a.Index);
        return _map.TryGetValue(key, out var rel) ? rel : null;
    }

    public void Clear() => _map.Clear();
    public System.Collections.Generic.IReadOnlyDictionary<(int, int), RelationState> All => _map;
}
