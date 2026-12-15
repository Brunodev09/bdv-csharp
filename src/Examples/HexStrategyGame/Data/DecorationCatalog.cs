using System.Text.Json;

namespace HexStrategyGameApp;

/// <summary>
/// Parsed catalog from assets/data/decorations.json — tree atlas geometry and
/// per-forest-family rules (which tree rows to use, what ground biome to draw
/// underneath, how many trees per hex). Static data, loaded once at startup.
/// </summary>
public sealed class DecorationCatalog
{
    /// <summary>Atlas image filename (relative to assets/), source cell size
    /// in pixels, atlas grid dims, and world-units-per-source-pixel scale.</summary>
    public string TreeAtlasFile { get; private set; } = "trees.png";
    public int TreeCellSize { get; private set; } = 32;
    public int TreeCols { get; private set; } = 8;
    public int TreeRows { get; private set; } = 9;
    public float TreeWorldPerSrcPx { get; private set; } = 3.0f;

    /// <summary>Per-forest-family rules keyed by TileDb family name
    /// (e.g. "PINE_FOREST", "CHERRY_FOREST"). A family absent from the JSON
    /// keeps its baked-in forest sprite and grows no trees.</summary>
    private readonly Dictionary<string, ForestRule> _forests = new();

    public sealed class ForestRule
    {
        public string Family { get; set; } = "";
        /// <summary>Ground biome family to render in place of the forest sprite
        /// (typically "GRASS" for green forests, "SNOW" for pine-snow).</summary>
        public string Ground { get; set; } = "GRASS";
        /// <summary>Atlas rows the tree variants for this biome are sampled
        /// from. Multiple rows = mixed appearance (e.g. autumn = two orange
        /// rows).</summary>
        public int[] TreeRows { get; set; } = System.Array.Empty<int>();
        public int MinTrees { get; set; } = 0;
        public int MaxTrees { get; set; } = 0;
    }

    public bool TryGetForest(string family, out ForestRule rule)
        => _forests.TryGetValue(family, out rule!);

    /// <summary>Every forest family the catalog has rules for. Used by the
    /// world-decoration pass to know which tiles to strip + scatter trees on.</summary>
    public IEnumerable<string> ForestFamilies => _forests.Keys;

    public static DecorationCatalog Load(string jsonPath, System.Action<string>? log = null)
    {
        var cat = new DecorationCatalog();
        if (!File.Exists(jsonPath))
        {
            log?.Invoke($"DecorationCatalog: {jsonPath} not found — no decorations will spawn.");
            return cat;
        }
        var opts = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };
        var raw = JsonSerializer.Deserialize<RawCatalog>(File.ReadAllText(jsonPath), opts);
        if (raw == null) { log?.Invoke("DecorationCatalog: parse returned null."); return cat; }

        if (raw.TreeAtlas != null)
        {
            cat.TreeAtlasFile      = raw.TreeAtlas.File      ?? cat.TreeAtlasFile;
            cat.TreeCellSize       = raw.TreeAtlas.CellSize  > 0 ? raw.TreeAtlas.CellSize  : cat.TreeCellSize;
            cat.TreeCols           = raw.TreeAtlas.Cols      > 0 ? raw.TreeAtlas.Cols      : cat.TreeCols;
            cat.TreeRows           = raw.TreeAtlas.Rows      > 0 ? raw.TreeAtlas.Rows      : cat.TreeRows;
            cat.TreeWorldPerSrcPx  = raw.TreeAtlas.Scale     > 0 ? raw.TreeAtlas.Scale     : cat.TreeWorldPerSrcPx;
        }
        if (raw.Forests != null)
            foreach (var f in raw.Forests)
            {
                if (string.IsNullOrWhiteSpace(f.Family)) continue;
                cat._forests[f.Family] = new ForestRule
                {
                    Family    = f.Family,
                    Ground    = f.Ground ?? "GRASS",
                    TreeRows  = f.TreeRows ?? System.Array.Empty<int>(),
                    MinTrees  = f.MinTrees,
                    MaxTrees  = System.Math.Max(f.MinTrees, f.MaxTrees),
                };
            }
        log?.Invoke($"DecorationCatalog: tree atlas {cat.TreeCols}×{cat.TreeRows} @ {cat.TreeCellSize}px, " +
                    $"{cat._forests.Count} forest rule(s) loaded.");
        return cat;
    }

    // ── JSON shape (matches assets/data/decorations.json) ──────────────────
    private sealed class RawCatalog
    {
        public RawTreeAtlas? TreeAtlas { get; set; }
        public RawForest[]? Forests    { get; set; }
    }
    private sealed class RawTreeAtlas
    {
        public string? File   { get; set; }
        public int     CellSize { get; set; }
        public int     Cols   { get; set; }
        public int     Rows   { get; set; }
        public float   Scale  { get; set; }
    }
    private sealed class RawForest
    {
        public string? Family   { get; set; }
        public string? Ground   { get; set; }
        public int[]?  TreeRows { get; set; }
        public int     MinTrees { get; set; }
        public int     MaxTrees { get; set; }
    }
}
