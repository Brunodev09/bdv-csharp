namespace HexStrategyGameApp;

/// <summary>
/// Short evocative biome descriptions for the tile-info panel. One short sentence
/// per <see cref="Tile"/>. Falls back to the enum name if a tile isn't covered.
/// Modder note: this is a candidate for JSON externalization (assets/data/tiles.json)
/// — the current inline switch is a stopgap that ships strings without a separate file.
/// </summary>
public static class TileInfo
{
    public static string Description(Tile t) => t switch
    {
        Tile.Grass               => "Soft pasture and wildflowers; gentle ground for grazing herds.",
        Tile.GrassFlowers        => "A meadow in bloom — bees, beekeepers, and the occasional poet.",
        Tile.Plains              => "Wide open plains; the breadbasket of any realm that claims them.",
        Tile.PlainsCliff         => "Plains broken by a sharp drop in the land — a natural border.",
        Tile.PlainsCliff2        => "Eroded scarp lining the prairie. Travellers detour around it.",
        Tile.PlainsCliff3        => "Steep escarpment carved by an ancient river.",
        Tile.PlainsValley        => "A valley running through the plains — sheltered, fertile.",
        Tile.PlainsPlateau       => "Elevated grassland — defensible, with broad views.",
        Tile.Hills               => "Rolling hills, good for sheep and watchtowers alike.",
        Tile.SparseHills         => "Low rises dotted with stone — neither plain nor mountain.",
        Tile.Clearing            => "A gap in the canopy; sunlight and old hunters' fires.",
        Tile.SparseForest        => "Light woodland — a few trees, plenty of shade, easy passage.",
        Tile.Forest              => "Mixed deciduous forest. Game runs thick under the boughs.",
        Tile.DenseForest         => "Old-growth forest, dim and tangled. Outsiders get lost here.",
        Tile.DenseForestClearing => "A small clearing deep within ancient trees — sacred to some.",
        Tile.TropicalDenseForest => "Steaming jungle, alive with bird-call and unseen things.",
        Tile.SparsePine          => "Scattered pines on cool ground.",
        Tile.PineForest          => "Pine forest — needles underfoot, woodsmoke on the wind.",
        Tile.SmallMountains      => "Low peaks. The mining is good, the climb is fair.",
        Tile.Mountains           => "Stark grey mountains; rich in ore, hostile to crops.",
        Tile.SnowyMountains      => "Snow-capped ranges that bury careless travellers.",
        Tile.DenseSnowyMountains => "A wall of ice and stone — the realm of eagles and demons.",
        Tile.AridMountains       => "Sun-bleached stone fangs above the desert.",
        Tile.LavaMountain        => "Volcanic ridges that bleed magma; the very air burns.",
        Tile.SnowSmallMountains  => "Snow-dusted hills; the cold gets in your bones.",
        Tile.SnowLargeMountains  => "Frozen titans of stone; only dwarves cross them willingly.",
        Tile.SnowStones          => "Boulder field under perpetual snow.",
        Tile.SnowBushes          => "Hardy shrubs poking through the drifts.",
        Tile.SparseSnowForest    => "Thin pine cover at the edge of the tundra.",
        Tile.SnowForest          => "Boreal forest — silent, white, watchful.",
        Tile.Desert              => "Dunes and sun. Water is gold here.",
        Tile.CactusDesert        => "Desert with sentinel cacti and brittle scrub.",
        Tile.DenseCactusDesert   => "A forest of thorns instead of trees.",
        Tile.DesertDunes         => "Pure sand seas, restless under the wind.",
        Tile.DesertRocks         => "Wind-cut rock spires standing over the sand.",
        Tile.DesertOasis         => "A green jewel in the wasteland — water, palms, refuge.",
        Tile.ShallowWaters       => "Shallow coastal water — fishable, fordable in summer.",
        Tile.Water               => "Open lake or coastal sea. Fish and trade flow here.",
        Tile.DeepWaters          => "Deep ocean. Few sail it, fewer return.",
        Tile.DeepWatersStones    => "Deep water broken by jagged rocks — graveyard of ships.",
        Tile.DeepWaterIsland     => "A lonely island in deep ocean. Whose flag flies there?",
        _                        => t.ToString(),
    };

    /// <summary>True if the tile is impassable for movement (water/lava). Mirrors
    /// the App's WaterMask/LavaMask logic but operates on the enum value alone.</summary>
    public static bool IsImpassable(Tile t) => t switch
    {
        Tile.ShallowWaters or Tile.Water or Tile.DeepWaters
        or Tile.DeepWatersStones or Tile.DeepWaterIsland => true,
        Tile.LavaMountain                                => true,
        _                                                => false,
    };
}
