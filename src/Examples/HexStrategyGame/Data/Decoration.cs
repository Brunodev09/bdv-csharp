namespace HexStrategyGameApp;

/// <summary>
/// One free-standing overlay sprite anchored to a hex. Decorations are NOT
/// constrained to tile size — a wheat stalk might be a third of a hex, a tree
/// a full hex, a house several hexes. The sprite is drawn at world position
/// (hex_center + OffsetXY) and sized to AtlasCellSize × Scale × WorldPerSrcPx.
///
/// Decorations are pure render state — they don't affect dominion, pathing,
/// passability, or anything the sim sees. The sim plays out on the underlying
/// tile grid; the decoration layer is just visual dressing on top.
/// </summary>
public readonly struct Decoration
{
    public readonly int Col;
    public readonly int Row;
    public readonly WorldLayer Layer;
    /// <summary>Cell coords within the decoration's atlas (e.g. trees.png).</summary>
    public readonly int AtlasCol;
    public readonly int AtlasRow;
    /// <summary>World-unit offset from the hex center. Lets a decoration sit
    /// off-center inside its anchor hex (jittered placement makes a cluster
    /// look natural).</summary>
    public readonly float OffsetX;
    public readonly float OffsetY;
    /// <summary>Multiplier on the atlas cell's source-pixel size after the
    /// catalog's WorldPerSrcPx scale is applied. 1.0 = catalog default; 1.2
    /// = 20% bigger than default. Lets individual trees vary in size for
    /// organic feel.</summary>
    public readonly float Scale;

    public Decoration(int col, int row, WorldLayer layer,
        int atlasCol, int atlasRow,
        float offsetX, float offsetY, float scale = 1f)
    {
        Col = col; Row = row; Layer = layer;
        AtlasCol = atlasCol; AtlasRow = atlasRow;
        OffsetX = offsetX; OffsetY = offsetY;
        Scale = scale;
    }
}
