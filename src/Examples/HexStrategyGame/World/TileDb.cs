using System.Text.RegularExpressions;

namespace HexStrategyGameApp;

/// <summary>
/// Parsed, categorized tile database built from <c>assets/Mapping.ini</c>.
/// Supersedes <see cref="TileSheet"/> for world rendering — it understands the
/// full Zeshio convention: base biomes (with variation pools), non-directional
/// land-pair transitions, directional water / road / ravine edge-mask tiles,
/// and entity / hero / badge cells.
///
/// Edge directions are encoded as a 6-bit mask, one bit per flat-top hex edge,
/// in the SAME order as <see cref="HexLayout"/>'s odd-q neighbor table k=0..5
/// (see <see cref="DirOfK"/>), so a neighbor scan maps straight onto a mask.
/// </summary>
public static class TileDb
{
    public const int COLS = 10;
    public const int ROWS = 121;

    // ── Authoring row-offset correction ────────────────────────────────────
    // DISABLED — Mapping.ini has been permanently corrected (the missing
    // sheet row 63 was reinserted and rows >=63 renumbered +1), so label
    // row == sheet row again. Kept as a no-op knob in case a future
    // authoring drift needs the same compensation: set OFFSET_DELTA=1 and
    // OFFSET_START to the first drifted label row.
    private const int OFFSET_START = ROWS;   // never triggers
    private const int OFFSET_DELTA = 0;

    private static int CellOf(int labelRow, int col)
    {
        int sheetRow = labelRow + (labelRow >= OFFSET_START ? OFFSET_DELTA : 0);
        if (sheetRow > ROWS - 1) sheetRow = ROWS - 1;   // clamp last rows
        return sheetRow * COLS + col;
    }

    // ── Direction encoding ─────────────────────────────────────────────────
    // Bit index per named edge of a flat-top hex.
    public const int TOP = 0, TOP_RIGHT = 1, BOTTOM_RIGHT = 2,
                     BOTTOM = 3, BOTTOM_LEFT = 4, TOP_LEFT = 5;

    /// <summary>HexLayout neighbor index k (0..5) → direction bit. Derived from
    /// the flat-top odd-q neighbor deltas: k0 bottom-right, k1 top-right,
    /// k2 top, k3 top-left, k4 bottom-left, k5 bottom.</summary>
    public static readonly int[] DirOfK =
        { BOTTOM_RIGHT, TOP_RIGHT, TOP, TOP_LEFT, BOTTOM_LEFT, BOTTOM };

    /// <summary>UPPER_SNAKE edge token → bit (e.g. <c>W|GRASS|T_TL</c>).</summary>
    private static readonly Dictionary<string, int> EdgeBit = new()
    {
        ["T"] = TOP, ["TR"] = TOP_RIGHT, ["BR"] = BOTTOM_RIGHT,
        ["B"] = BOTTOM, ["BL"] = BOTTOM_LEFT, ["TL"] = TOP_LEFT,
    };

    // ── Parsed tables ──────────────────────────────────────────────────────
    /// <summary>family → cell indices (base fill + its variations).</summary>
    private static readonly Dictionary<string, List<int>> _base = new();
    /// <summary>"A|B" → cell indices (non-directional blend variants).</summary>
    private static readonly Dictionary<string, List<int>> _landTrans = new();
    /// <summary>biomeFamily → (6-bit edge mask of edges touching that biome → cell).</summary>
    private static readonly Dictionary<string, Dictionary<int, int>> _waterTrans = new();
    /// <summary>biomeFamily → fallback cells when no exact mask matches.</summary>
    private static readonly Dictionary<string, List<int>> _waterTransAny = new();
    /// <summary>road edge mask → cell.</summary>
    private static readonly Dictionary<int, int> _road = new();
    /// <summary>ravine family → (edge mask → cell). Parsed; used by a later stage.</summary>
    private static readonly Dictionary<string, Dictionary<int, int>> _ravine = new();
    /// <summary>entity name → cell (villages, capitals, farms, heroes, …).</summary>
    private static readonly Dictionary<string, int> _entity = new();

    private static bool _loaded;

    // ── Public lookups ─────────────────────────────────────────────────────

    /// <summary>A stable cell for a base biome at (col,row) — picks a variation
    /// deterministically from the hash so it never shimmers frame to frame.</summary>
    public static int Base(string family, int col, int row)
    {
        if (_base.TryGetValue(family, out var pool) && pool.Count > 0)
            return pool[Hash(col, row, 0) % pool.Count];
        return 0;
    }

    public static bool HasBase(string family) => _base.ContainsKey(family);

    /// <summary>A deterministic land blend variant for family A bordering B,
    /// or -1 if the asset set has no A-with-B transition.</summary>
    public static int LandTransition(string a, string b, int col, int row)
    {
        if (_landTrans.TryGetValue(a + "|" + b, out var pool) && pool.Count > 0)
            return pool[Hash(col, row, 1) % pool.Count];
        return -1;
    }

    /// <summary>The water tile whose biome-touching edges exactly match
    /// <paramref name="mask"/> for biome <paramref name="b"/>; falls back to a
    /// generic water-b blend, then -1.</summary>
    public static int WaterTransition(string b, int mask, int col, int row)
    {
        if (_waterTrans.TryGetValue(b, out var byMask))
        {
            if (byMask.TryGetValue(mask, out int exact)) return exact;
        }
        if (_waterTransAny.TryGetValue(b, out var any) && any.Count > 0)
            return any[Hash(col, row, 2) % any.Count];
        return -1;
    }

    public static int Road(int mask) => _road.TryGetValue(mask, out int c) ? c : -1;

    public static int Entity(string name) => _entity.TryGetValue(name, out int c) ? c : -1;

    /// <summary>Logical world-gen <see cref="Tile"/> → mapping base family.
    /// World gen is unchanged; this routes its ~20 biomes onto the richer art.</summary>
    public static string Family(Tile t) => t switch
    {
        Tile.Grass or Tile.GrassFlowers or Tile.Clearing                       => "GRASS",
        // Forest variety — each distinct world-gen forest biome routes to a
        // different art family so cherry / willow / yellow stop going unused.
        Tile.SparsePine                                                        => "SPARSE_PINE_FOREST",
        Tile.PineForest                                                        => "PINE_FOREST",
        Tile.SparseForest                                                      => "SPARSE_FOREST",
        Tile.Forest                                                            => "FOREST",
        Tile.DenseForest                                                       => "WILLOW_FOREST",
        Tile.DenseForestClearing                                               => "CHERRY_FOREST",
        Tile.TropicalDenseForest                                               => "DENSE_YELLOW_FOREST",
        Tile.SparseHills or Tile.Hills                                         => "HILLS",
        // No bare "MOUNTAINS" base in the ini — route to "ARID_MOUNTAINS"
        // so peaks render as rocky highland.
        Tile.SmallMountains or Tile.Mountains or Tile.LavaMountain             => "ARID_MOUNTAINS",
        Tile.SnowyMountains or Tile.DenseSnowyMountains
            or Tile.SnowSmallMountains or Tile.SnowLargeMountains              => "SNOW_MOUNTAINS",
        Tile.AridMountains                                                     => "ARID_MOUNTAINS",
        Tile.Desert or Tile.CactusDesert or Tile.DenseCactusDesert
            or Tile.DesertDunes or Tile.DesertRocks or Tile.DesertOasis        => "DESERT",
        Tile.ShallowWaters or Tile.Water or Tile.DeepWaters
            or Tile.DeepWatersStones or Tile.DeepWaterIsland                   => "WATER",
        // Dirt is a real biome: the drier, broken plains the noise produces.
        Tile.Plains                                                            => "GRASS",
        Tile.PlainsCliff or Tile.PlainsCliff2 or Tile.PlainsCliff3             => "DIRT",
        Tile.PlainsPlateau                                                     => "DIRT_PLAINS",
        Tile.PlainsValley                                                      => "DIRT_WITH_GRASS",
        Tile.SnowStones                                                        => "SNOW_AND_STONES",
        Tile.SnowBushes                                                        => "SNOW",
        Tile.SparseSnowForest                                                  => "SPARSE_SNOW_PINE_FOREST",
        Tile.SnowForest                                                        => "SNOW_PINE_FOREST",
        Tile.Swamp                                                             => "SWAMP",
        Tile.DeepSwamp                                                          => "DEEP_SWAMP",
        Tile.HotDesert                                                         => "HOT_DESERT",
        _                                                                      => "GRASS",
    };

    /// <summary>True if a family is the water family (special directional rule).</summary>
    public static bool IsWater(string family) => family == "WATER";

    // ── Parse ──────────────────────────────────────────────────────────────

    private static readonly Regex LineRx =
        new(@"^\s*\[\s*(\d+)\s*,\s*(\d+)\s*\]\s*=\s*(.+?)\s*$", RegexOptions.Compiled);

    public static void Load(string iniPath, Action<string>? log = null)
    {
        if (!File.Exists(iniPath)) { log?.Invoke($"TileDb: '{iniPath}' missing."); return; }
        Clear();
        int baseN = 0, landN = 0, waterN = 0, roadN = 0, ravN = 0, entN = 0, skip = 0;

        foreach (var raw in File.ReadAllLines(iniPath))
        {
            var m = LineRx.Match(raw);
            if (!m.Success) continue;
            int cell = CellOf(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value));
            // Terse grammar: split on '|'. p[0] = type tag.
            var p = m.Groups[3].Value.Trim().Split('|');
            // Type tag is case-insensitive (B|… or b|…); names/edges are
            // normalized downstream, so UPPER_SNAKE and lower-hyphen both work.
            switch (p[0].ToLowerInvariant())
            {
                case "_":
                    skip++; break;

                case "b":                                   // b|<family>
                    Add(_base, Fam(p, 1), cell); baseN++; break;

                case "e":                                   // e|<name>
                    _entity[Fam(p, 1)] = cell; entN++; break;

                case "t":                                   // t|<A>|<B>
                    Add(_landTrans, Fam(p, 1) + "|" + Fam(p, 2), cell);
                    landN++; break;

                case "w":                                   // w|<biome>|<edges>
                {
                    string biome = Fam(p, 1);
                    string edges = p.Length > 2 ? p[2] : "";
                    if (edges.Length == 0)
                    {
                        if (!_waterTransAny.TryGetValue(biome, out var any))
                            _waterTransAny[biome] = any = new();
                        any.Add(cell);
                    }
                    else
                    {
                        if (!_waterTrans.TryGetValue(biome, out var bm))
                            _waterTrans[biome] = bm = new();
                        bm[ParseEdges(edges)] = cell;
                    }
                    waterN++; break;
                }

                case "r":                                   // r|<edges>
                    _road[ParseEdges(p.Length > 1 ? p[1] : "")] = cell; roadN++; break;

                case "v":                                   // v|<family>|<edges>
                {
                    string fam = Fam(p, 1);
                    if (!_ravine.TryGetValue(fam, out var rm))
                        _ravine[fam] = rm = new();
                    rm[ParseEdges(p.Length > 2 ? p[2] : "")] = cell; ravN++; break;
                }

                default:
                    skip++; break; // blank scaffold / unknown tag
            }
        }

        _loaded = true;
        log?.Invoke($"TileDb: {baseN} base, {landN} land-trans, {waterN} water-edge, " +
                    $"{roadN} road, {ravN} ravine, {entN} entity, {skip} skipped.");
    }

    /// <summary>Field <paramref name="i"/> of a split terse line — the raw
    /// UPPER_SNAKE token (the ini and all game-side codes use this exact
    /// form, so no normalization is needed).</summary>
    private static string Fam(string[] parts, int i)
        => i < parts.Length ? parts[i].Trim() : "";

    /// <summary>"T_TL_BR" → 6-bit edge mask. Unknown tokens ignored.</summary>
    private static int ParseEdges(string s)
    {
        int mask = 0;
        foreach (var tok in s.Split('_', StringSplitOptions.RemoveEmptyEntries
                                        | StringSplitOptions.TrimEntries))
            if (EdgeBit.TryGetValue(tok, out int bit)) mask |= 1 << bit;
        return mask;
    }

    public static bool Loaded => _loaded;

    // ── helpers ────────────────────────────────────────────────────────────

    private static void Clear()
    {
        _base.Clear(); _landTrans.Clear(); _waterTrans.Clear();
        _waterTransAny.Clear(); _road.Clear(); _ravine.Clear(); _entity.Clear();
    }

    private static void Add(Dictionary<string, List<int>> d, string k, int v)
    {
        if (!d.TryGetValue(k, out var l)) d[k] = l = new();
        l.Add(v);
    }

    /// <summary>Which water-edge biome a land family is drawn against. The art
    /// only has water transitions for a handful of biomes, so every land
    /// family is grouped into the nearest one (greenery → grass, dry → desert,
    /// etc.). Drives the water tile's "water with &lt;X&gt;" lookup.</summary>
    public static string CoastBiome(string landFamily)
    {
        if (landFamily.Contains("SWAMP"))                 return "SWAMP";
        // Snow first — SNOW_MOUNTAINS etc. must not fall through to desert.
        // No directional W|SNOW set in the ini; the resolver substitutes the
        // WATER_WITH_ICE tile for snow coasts (auto-uses a real set if added).
        if (landFamily.Contains("SNOW"))                  return "SNOW";
        if (landFamily.Contains("HOT_DESERT"))            return "HOT_DESERT";
        if (landFamily.Contains("DESERT"))                return "DESERT";
        if (landFamily.Contains("ARID"))                  return "ARID_PLAINS";
        if (landFamily.Contains("DIRT"))                  return "DIRT";
        // grass / forest / hills / mountains / everything else → grass.
        return "GRASS";
    }

    private static int Hash(int col, int row, int salt)
    {
        // Cheap stable spatial hash → non-negative.
        unchecked
        {
            int h = (col * 73856093) ^ (row * 19349663) ^ (salt * 83492791);
            return h & 0x7fffffff;
        }
    }
}
