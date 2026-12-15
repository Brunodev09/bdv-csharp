using System.Text.Json;
using BdvEngine;

namespace HexStrategyGameApp;

/// <summary>
/// Catalog of all status-card archetypes — *fully data-driven* from
/// <c>assets/data/cards.json</c>. Add or tweak cards by editing the JSON; no
/// recompile needed. Modders can drop in new cards (e.g. "Locust Swarm",
/// "Royal Wedding") with their own pop/gold/darkness deltas + scope + weight,
/// and trait biases pick them up automatically as long as the trait's
/// Loved/Hated lists reference the new card type.
///
/// <see cref="RollCity"/> / <see cref="RollCiv"/> pick weighted by darkness:
/// high-darkness civs prefer Negatives (which evil civs flip into booms),
/// low-darkness civs prefer Positives. Active types are excluded so the same
/// card never stacks on a single city/civ.
/// </summary>
public static class CardLibrary
{
    public sealed record CardDef(
        string Type,
        string Description,
        CardKind Kind,
        CardScope Scope,
        int MinDuration,
        int MaxDuration,
        float BaseWeight,
        int PopDelta = 0,
        float GoldDelta = 0,
        float DarkDelta = 0);

    /// <summary>The loaded card catalog. Empty until <see cref="LoadFromJson"/> runs;
    /// callers should treat an empty catalog as "no cards configured" (Roll returns null).</summary>
    public static readonly List<CardDef> Defs = new();

    /// <summary>Load every card definition from a JSON file. Replaces the in-memory
    /// catalog wholesale — repeated calls re-load. Returns the count loaded
    /// (0 if file missing/empty/malformed).</summary>
    public static int LoadFromJson(string jsonPath, Action<string>? log = null)
    {
        Defs.Clear();
        if (!File.Exists(jsonPath))
        {
            log?.Invoke($"CardLibrary: cards file not found at {jsonPath}");
            return 0;
        }
        try
        {
            var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var file = JsonSerializer.Deserialize<CardsFile>(File.ReadAllText(jsonPath), opts);
            if (file?.Cards == null) return 0;
            foreach (var raw in file.Cards)
            {
                if (!Enum.TryParse<CardKind>(raw.Kind, ignoreCase: true, out var kind)) kind = CardKind.Negative;
                if (!Enum.TryParse<CardScope>(raw.Scope, ignoreCase: true, out var scope)) scope = CardScope.City;
                Defs.Add(new CardDef(
                    Type: raw.Type ?? "Unknown",
                    Description: raw.Description ?? "",
                    Kind: kind,
                    Scope: scope,
                    MinDuration: raw.MinDuration,
                    MaxDuration: raw.MaxDuration,
                    BaseWeight: raw.BaseWeight,
                    PopDelta: raw.PopDelta,
                    GoldDelta: raw.GoldDelta,
                    DarkDelta: raw.DarkDelta));
            }
            log?.Invoke($"CardLibrary: loaded {Defs.Count} card definition(s)");
            return Defs.Count;
        }
        catch (Exception ex)
        {
            log?.Invoke($"CardLibrary: failed to load cards: {ex.Message}");
            return 0;
        }
    }

    /// <summary>Roll a city-scope card for this civ, biased by Darkness AND by
    /// the ruling Lord/Lady/Monarch's traits.</summary>
    public static StatusCard? RollCity(SeededRng rng, Civilization civ, IEnumerable<StatusCard> existing,
                                       IEnumerable<Trait>? rulerTraits = null)
        => Roll(rng, civ, CardScope.City, existing, rulerTraits);

    /// <summary>Roll a civ-scope card, biased by Darkness + traits.</summary>
    public static StatusCard? RollCiv(SeededRng rng, Civilization civ, IEnumerable<StatusCard> existing,
                                      IEnumerable<Trait>? rulerTraits = null)
        => Roll(rng, civ, CardScope.Civilization, existing, rulerTraits);

    private static StatusCard? Roll(SeededRng rng, Civilization civ, CardScope scope,
        IEnumerable<StatusCard> existing, IEnumerable<Trait>? rulerTraits)
    {
        if (Defs.Count == 0) return null;
        // Linear bias: darkness 100 → almost-only Negative cards (which evil civs flip into booms).
        float d = Math.Clamp(civ.Darkness / 100f, 0f, 1f);
        float negMult = 0.3f + 1.4f * d;
        float posMult = 1.7f - 1.4f * d;

        var existingTypes = new HashSet<string>();
        foreach (var c in existing) existingTypes.Add(c.Type);
        var traitList = rulerTraits as IList<Trait> ?? rulerTraits?.ToList();

        float total = 0;
        foreach (var def in Defs)
        {
            if (def.Scope != scope) continue;
            if (existingTypes.Contains(def.Type)) continue;
            total += WeightOf(def, negMult, posMult, traitList);
        }
        if (total <= 0) return null;

        float roll = (float)rng.Next() * total;
        float cum = 0;
        foreach (var def in Defs)
        {
            if (def.Scope != scope) continue;
            if (existingTypes.Contains(def.Type)) continue;
            cum += WeightOf(def, negMult, posMult, traitList);
            if (roll <= cum)
            {
                int dur = rng.NextInt(def.MinDuration, def.MaxDuration);
                return new StatusCard
                {
                    Type = def.Type,
                    Description = def.Description,
                    Kind = def.Kind,
                    Scope = def.Scope,
                    TurnsRemaining = dur,
                    PopDelta = def.PopDelta,
                    GoldDelta = def.GoldDelta,
                    DarkDelta = def.DarkDelta,
                };
            }
        }
        return null;
    }

    private static float WeightOf(CardDef def, float negMult, float posMult, IList<Trait>? traits)
    {
        float baseW = def.Kind switch
        {
            CardKind.Negative => def.BaseWeight * negMult,
            CardKind.Positive => def.BaseWeight * posMult,
            _                 => def.BaseWeight,
        };
        if (traits != null && traits.Count > 0)
            baseW *= TraitInfo.CombinedMultiplier(traits, def.Type);
        return baseW;
    }

    // JSON DTO — System.Text.Json populates this directly from cards.json.
    private sealed class CardsFile { public RawCard[]? Cards { get; set; } }
    private sealed class RawCard
    {
        public string?  Type        { get; set; }
        public string?  Description { get; set; }
        public string   Kind        { get; set; } = "Negative";
        public string   Scope       { get; set; } = "City";
        public int      MinDuration { get; set; } = 1;
        public int      MaxDuration { get; set; } = 1;
        public float    BaseWeight  { get; set; } = 1.0f;
        public int      PopDelta    { get; set; }
        public float    GoldDelta   { get; set; }
        public float    DarkDelta   { get; set; }
    }
}
