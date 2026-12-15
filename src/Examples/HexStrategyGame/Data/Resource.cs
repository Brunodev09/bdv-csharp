namespace HexStrategyGameApp;

/// <summary>
/// Tile-yielded resources. Each passable hex carries exactly one resource type
/// plus a finite remaining amount that depletes as cities harvest it. When a
/// tile's count reaches 0 it yields nothing forever — enforces the "resources
/// are finite per tile" requirement.
///
/// Biome derivation (default): Plains/Grass/Hills → Food; Forest/Pine → Wood;
/// everything else (Mountain/Desert/Snow) → None. Caves are an *overlay* placed
/// at world-gen time: when a hex gets a cave its biome resource is replaced by
/// one of the cave types (Coal/Iron/Copper/Diamond) — the trade-off is the
/// player loses the field/wood but gains a strategic mineral.
/// </summary>
public enum ResourceType : byte
{
    None = 0,
    Food, Wood,
    Coal, Iron, Copper, Diamond,
}

public static class ResourceInfo
{
    /// <summary>Starting amount for each resource type. Tunable in one place.</summary>
    public static int InitialAmount(ResourceType t) => t switch
    {
        ResourceType.Food    => 220,
        ResourceType.Wood    => 160,
        ResourceType.Coal    => 90,
        ResourceType.Iron    => 65,
        ResourceType.Copper  => 50,
        ResourceType.Diamond => 22,
        _                    => 0,
    };

    /// <summary>Per-city, per-tile, per-turn harvest rate. Higher = drains faster.
    /// Diamonds are harvested slowly (one per turn) — they're meant to last.</summary>
    public static int HarvestPerTurn(ResourceType t) => t switch
    {
        ResourceType.Food    => 3,
        ResourceType.Wood    => 2,
        ResourceType.Coal    => 2,
        ResourceType.Iron    => 1,
        ResourceType.Copper  => 1,
        ResourceType.Diamond => 1,
        _                    => 0,
    };

    /// <summary>Default biome → resource mapping. Caves later override this.</summary>
    public static ResourceType FromBiome(string tileName) => tileName switch
    {
        // Food-yielding (plains, grass, hills, oases, clearings)
        "Plains" or "PlainsCliff" or "PlainsCliff2" or "PlainsCliff3"
            or "PlainsValley" or "PlainsPlateau"
            or "Grass" or "GrassFlowers"
            or "Hills" or "SparseHills"
            or "Clearing" or "DenseForestClearing"
            or "DesertOasis" => ResourceType.Food,

        // Wood-yielding (any forest type)
        "Forest" or "DenseForest" or "TropicalDenseForest"
            or "SparseForest" or "PineForest" or "SparsePine"
            or "SnowForest" or "SparseSnowForest" => ResourceType.Wood,

        _ => ResourceType.None,
    };

    /// <summary>Color for rendering a resource icon overlay (used by the cave
    /// overlay layer). Returned as RGB triple.</summary>
    public static (byte R, byte G, byte B) Color(ResourceType t) => t switch
    {
        ResourceType.Food    => (130, 200,  90),
        ResourceType.Wood    => (110,  78,  40),
        ResourceType.Coal    => ( 30,  30,  35),
        ResourceType.Iron    => (170, 170, 180),
        ResourceType.Copper  => (200, 110,  60),
        ResourceType.Diamond => (180, 230, 245),
        _                    => (128, 128, 128),
    };
}
