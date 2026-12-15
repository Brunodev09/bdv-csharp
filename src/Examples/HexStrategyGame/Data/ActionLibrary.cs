using System.Text.Json;
using BdvEngine;

namespace HexStrategyGameApp;

/// <summary>
/// Pool of intent templates (description + duration range) the AI fills entity
/// action queues with. Now JSON-driven via <c>assets/data/actions.json</c> —
/// modders can add their own actions to the Hero/Army/Lord pools without
/// recompiling. Sub-pool selection in <see cref="Roll"/> chooses by entity type:
/// heroes → adventuring, armies → military, lords/ladies → governance.
///
/// Phase E v1: pure flavor — actions tick down and disappear, no real world
/// effects yet. Future phases may attach effects (move-to, recruit, attack).
/// </summary>
public static class ActionLibrary
{
    public sealed record ActionDef(string Description, int MinDuration, int MaxDuration);

    public static readonly List<ActionDef> HeroActions = new();
    public static readonly List<ActionDef> ArmyActions = new();
    public static readonly List<ActionDef> LordActions = new();

    /// <summary>Replace every pool with the contents of <paramref name="jsonPath"/>.
    /// Returns total action count loaded across all pools (0 if missing/malformed).</summary>
    public static int LoadFromJson(string jsonPath, Action<string>? log = null)
    {
        HeroActions.Clear();
        ArmyActions.Clear();
        LordActions.Clear();
        if (!File.Exists(jsonPath))
        {
            log?.Invoke($"ActionLibrary: actions file not found at {jsonPath}");
            return 0;
        }
        try
        {
            var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var file = JsonSerializer.Deserialize<ActionsFile>(File.ReadAllText(jsonPath), opts);
            if (file == null) return 0;
            Append(file.HeroActions, HeroActions);
            Append(file.ArmyActions, ArmyActions);
            Append(file.LordActions, LordActions);
            int total = HeroActions.Count + ArmyActions.Count + LordActions.Count;
            log?.Invoke($"ActionLibrary: loaded {HeroActions.Count} hero / {ArmyActions.Count} army / {LordActions.Count} lord action(s)");
            return total;
        }
        catch (Exception ex)
        {
            log?.Invoke($"ActionLibrary: failed to load actions: {ex.Message}");
            return 0;
        }
    }

    private static void Append(RawAction[]? src, List<ActionDef> dst)
    {
        if (src == null) return;
        foreach (var a in src) dst.Add(new ActionDef(a.Description ?? "Idle", a.Min, a.Max));
    }

    /// <summary>Pick a random action def for an entity type. Returns an empty
    /// 1-turn idle action if the relevant pool is empty (no JSON loaded).</summary>
    public static EntityAction Roll(SeededRng rng, EntityType type)
    {
        var pool = type switch
        {
            EntityType.Hero => HeroActions,
            EntityType.Army => ArmyActions,
            _               => LordActions, // Lord, Lady use governance pool
        };
        if (pool.Count == 0)
            return new EntityAction { Description = "Idle", TurnsRemaining = 1, InitialDuration = 1 };
        var def = pool[rng.NextInt(0, pool.Count - 1)];
        int dur = rng.NextInt(def.MinDuration, def.MaxDuration);
        return new EntityAction { Description = def.Description, TurnsRemaining = dur, InitialDuration = dur };
    }

    // JSON DTO.
    private sealed class ActionsFile
    {
        public RawAction[]? HeroActions { get; set; }
        public RawAction[]? ArmyActions { get; set; }
        public RawAction[]? LordActions { get; set; }
    }
    private sealed class RawAction
    {
        public string? Description { get; set; }
        public int Min { get; set; } = 1;
        public int Max { get; set; } = 1;
    }
}
