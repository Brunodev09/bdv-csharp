using System.Text.Json;
using BdvEngine;

namespace HexStrategyGameApp;

/// <summary>
/// Per-race name pool loaded from <c>assets/data/names.json</c>. Each race has a list
/// of first names and surnames; <see cref="Pick"/> draws a deterministic random pair
/// for a given seeded RNG. Falls back to default placeholder pools if a race isn't
/// listed in the JSON, so adding a new race in races.json doesn't crash naming.
/// </summary>
public sealed class NameRegistry
{
    private sealed class Pool
    {
        public string[] FirstNames { get; init; } = Array.Empty<string>();
        public string[] LastNames  { get; init; } = Array.Empty<string>();
    }

    private readonly Dictionary<string, Pool> _pools = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Pool _fallback = new()
    {
        FirstNames = new[] { "Anon", "Nameless", "Unknown" },
        LastNames  = new[] { "the Unknown" },
    };

    public Action<string>? OnLog;

    public void Load(string jsonPath)
    {
        if (!File.Exists(jsonPath)) { OnLog?.Invoke($"NameRegistry: not found at {jsonPath}"); return; }
        try
        {
            var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var dict = JsonSerializer.Deserialize<Dictionary<string, Pool>>(File.ReadAllText(jsonPath), opts);
            _pools.Clear();
            if (dict != null) foreach (var kv in dict) _pools[kv.Key] = kv.Value;
            OnLog?.Invoke($"NameRegistry: loaded {_pools.Count} pool(s)");
        }
        catch (Exception ex) { OnLog?.Invoke($"NameRegistry: load failed: {ex.Message}"); }
    }

    /// <summary>Pick a random (firstName, surname) for the given race name. Corrupted
    /// races fall back to their base race's pool (CorruptedHuman → Human, etc.) so we
    /// don't need to duplicate name lists.</summary>
    public (string First, string Last) Pick(SeededRng rng, string raceName)
    {
        var pool = ResolvePool(raceName);
        string first = pool.FirstNames.Length > 0
            ? pool.FirstNames[rng.NextInt(0, pool.FirstNames.Length - 1)]
            : "Anon";
        string last = pool.LastNames.Length > 0
            ? pool.LastNames[rng.NextInt(0, pool.LastNames.Length - 1)]
            : "the Unknown";
        return (first, last);
    }

    private Pool ResolvePool(string raceName)
    {
        if (_pools.TryGetValue(raceName, out var p)) return p;
        // Corrupted-X races share names with their base race.
        const string corruptedPrefix = "Corrupted";
        if (raceName.StartsWith(corruptedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            string baseName = raceName.Substring(corruptedPrefix.Length);
            if (_pools.TryGetValue(baseName, out var bp)) return bp;
        }
        return _fallback;
    }
}
