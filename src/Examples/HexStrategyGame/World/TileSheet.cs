using System.Text.RegularExpressions;

namespace HexStrategyGameApp;

/// <summary>
/// Maps each <see cref="Tile"/> biome to a cell index in the active
/// spritesheet, driven by <c>assets/Mapping.ini</c> so the art layout can be
/// re-pointed without recompiling. The ini lists <c>[row,col] = human name</c>;
/// we resolve each human name to a <see cref="Tile"/> via <see cref="Phrases"/>,
/// then store <c>row * SHEET_COLS + col</c>.
///
/// Any biome the ini doesn't name (or names with a phrase we don't recognize)
/// falls back to the raw enum value, so a partial / in-progress ini still
/// renders something instead of throwing. Call <see cref="Load"/> once at
/// startup; <see cref="SheetIndex"/> is then a cheap array lookup.
/// </summary>
public static class TileSheet
{
    private static readonly int _count =
        System.Enum.GetValues(typeof(Tile)).Cast<Tile>().Max(t => (int)t) + 1;

    /// <summary>indexed by (int)Tile → spritesheet cell index. Defaults to the
    /// identity map (enum value == cell) until Load overrides matched entries.</summary>
    private static int[] _index = BuildIdentity();

    private static int[] BuildIdentity()
    {
        var a = new int[_count];
        for (int i = 0; i < a.Length; i++) a[i] = i;
        return a;
    }

    /// <summary>The spritesheet cell index for a tile.</summary>
    public static int SheetIndex(Tile t)
    {
        int i = (int)t;
        return (uint)i < (uint)_index.Length ? _index[i] : i;
    }

    /// <summary>Human-readable ini phrase (normalized) → Tile. Covers the
    /// Zeshio Mapping:.ini wording, including its typos ("snow withs tones").
    /// Normalization = lowercase, non-alphanumerics collapsed to single spaces,
    /// trimmed (see <see cref="Norm"/>).</summary>
    private static readonly Dictionary<string, Tile> Phrases = new()
    {
        ["grass"]                        = Tile.Grass,
        ["grass with flowers"]           = Tile.GrassFlowers,
        ["sparse pine forest"]           = Tile.SparsePine,
        ["pine forest"]                  = Tile.PineForest,
        ["sparse hills"]                 = Tile.SparseHills,
        ["hills"]                        = Tile.Hills,
        ["clearing"]                     = Tile.Clearing,
        ["sparse forest"]                = Tile.SparseForest,
        ["forest"]                       = Tile.Forest,
        ["dense forest"]                 = Tile.DenseForest,
        ["dense forest clearing"]        = Tile.DenseForestClearing,
        ["tropical dense forest"]        = Tile.TropicalDenseForest,
        ["small mountains"]              = Tile.SmallMountains,
        ["mountains"]                    = Tile.Mountains,
        ["snowy mountains"]              = Tile.SnowyMountains,
        ["dense snowy mountains"]        = Tile.DenseSnowyMountains,
        ["arid mountains"]               = Tile.AridMountains,
        ["lava mountain"]                = Tile.LavaMountain,
        ["desert"]                       = Tile.Desert,
        ["cactus desert"]                = Tile.CactusDesert,
        ["dense cactus desert"]          = Tile.DenseCactusDesert,
        ["desert dunes"]                 = Tile.DesertDunes,
        ["desert rocks"]                 = Tile.DesertRocks,
        ["desert oasis"]                 = Tile.DesertOasis,
        ["shallow waters"]               = Tile.ShallowWaters,
        ["water"]                        = Tile.Water,
        ["deep waters"]                  = Tile.DeepWaters,
        ["deep waters with stones"]      = Tile.DeepWatersStones,
        ["deep water island"]            = Tile.DeepWaterIsland,
        ["plains"]                       = Tile.Plains,
        ["plains cliff"]                 = Tile.PlainsCliff,
        ["plains plateau"]               = Tile.PlainsPlateau,
        ["plains cliff 2"]               = Tile.PlainsCliff2,
        ["plains cliff 3"]               = Tile.PlainsCliff3,
        ["plains valley"]                = Tile.PlainsValley,
        ["snow with stones"]             = Tile.SnowStones,
        ["snow withs tones"]             = Tile.SnowStones, // ini typo
        ["snow with bushes"]             = Tile.SnowBushes,
        ["sparse snow forest"]           = Tile.SparseSnowForest,
        ["snow forest"]                  = Tile.SnowForest,
        ["snow mountains with snow"]     = Tile.SnowSmallMountains,
        ["large snow mountains with snow"] = Tile.SnowLargeMountains,
        ["blue civilization village"]    = Tile.BlueVillage,
        ["blue civilization city"]       = Tile.BlueCity,
        ["blue civilization castle"]     = Tile.BlueCastle,
        ["blue civilization fortress"]   = Tile.BlueFortress,
        ["red civilization village"]     = Tile.RedVillage,
        ["red civilization city"]        = Tile.RedCity,
        ["red civilization castle"]      = Tile.RedCastle,
        ["red civilization fortress"]    = Tile.RedFortress,
        ["purple civilization village"]  = Tile.PurpleVillage,
        ["purple civilization city"]     = Tile.PurpleCity,
        ["purple civilization castle"]   = Tile.PurpleCastle,
        ["purple civilization fortress"] = Tile.PurpleFortress,
    };

    private static string Norm(string s)
        => Regex.Replace(s.Trim().ToLowerInvariant(), "[^a-z0-9]+", " ").Trim();

    private static readonly Regex LineRx =
        new(@"^\s*\[\s*(\d+)\s*,\s*(\d+)\s*\]\s*=\s*(.+?)\s*$", RegexOptions.Compiled);

    /// <summary>Parse the ini and rebuild the Tile→cell table. Unmatched or
    /// missing biomes keep the identity fallback. Logs a summary so it's
    /// obvious when the ini is incomplete.</summary>
    public static void Load(string iniPath, Action<string>? log = null)
    {
        var map = BuildIdentity();
        if (!File.Exists(iniPath))
        {
            log?.Invoke($"TileSheet: '{iniPath}' not found — using identity map.");
            _index = map;
            return;
        }

        int matched = 0, unknown = 0;
        foreach (var raw in File.ReadAllLines(iniPath))
        {
            var m = LineRx.Match(raw);
            if (!m.Success) continue;
            int r = int.Parse(m.Groups[1].Value);
            int c = int.Parse(m.Groups[2].Value);
            string phrase = Norm(m.Groups[3].Value);
            if (phrase.Contains("dont use") || phrase.Contains("placeholder") || phrase.Contains("placegholder"))
                continue;
            if (Phrases.TryGetValue(phrase, out var tile))
            {
                map[(int)tile] = r * HexLayout.SHEET_COLS + c;
                matched++;
            }
            else unknown++;
        }
        _index = map;
        log?.Invoke($"TileSheet: mapped {matched} biome(s) from ini" +
                    (unknown > 0 ? $", {unknown} unrecognized phrase(s) skipped" : "") + ".");
    }
}
