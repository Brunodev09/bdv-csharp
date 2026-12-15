namespace HexStrategyGameApp;

/// <summary>
/// Biome type for one map hex. Values are the row*COLS + col index into the
/// tile spritesheet, so changing the enum order would break the rendering.
/// New biomes should be appended (next free slot in the sheet).
/// </summary>
public enum Tile : byte
{
    Grass = 0, GrassFlowers = 1, SparsePine = 2, PineForest = 3, SparseHills = 4, Hills = 5,
    Clearing = 6, SparseForest = 7, Forest = 8, DenseForest = 9, DenseForestClearing = 10, TropicalDenseForest = 11,
    SmallMountains = 12, Mountains = 13, SnowyMountains = 14, DenseSnowyMountains = 15, AridMountains = 16, LavaMountain = 17,
    Desert = 18, CactusDesert = 19, DenseCactusDesert = 20, DesertDunes = 21, DesertRocks = 22, DesertOasis = 23,
    ShallowWaters = 25, Water = 26, DeepWaters = 27, DeepWatersStones = 28, DeepWaterIsland = 29,
    Plains = 30, PlainsCliff = 31, PlainsPlateau = 32, PlainsCliff2 = 33, PlainsCliff3 = 34, PlainsValley = 35,
    SnowStones = 36, SnowBushes = 37, SparseSnowForest = 38, SnowForest = 39, SnowSmallMountains = 40, SnowLargeMountains = 41,
    BlueVillage = 42, BlueCity = 43, BlueCastle = 44, BlueFortress = 45,
    RedVillage = 48, RedCity = 49, RedCastle = 50, RedFortress = 51,
    PurpleVillage = 54, PurpleCity = 55, PurpleCastle = 56, PurpleFortress = 57,
    // Appended for the richer biome set. Values are arbitrary now — rendering
    // goes through TileDb.Family(), not the old "value == sheet index" rule.
    Swamp = 58, HotDesert = 59, DeepSwamp = 60,
}
