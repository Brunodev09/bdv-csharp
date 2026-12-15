namespace HexStrategyGameApp;

/// <summary>
/// Hex grid layout constants + pure-function math. <b>Flat-top, odd-q</b>
/// (point at left/right, flat edge top/bottom; odd columns pushed down half a
/// hex). Matches the Zeshio "Pixel Hex Tileset" art: 96×96 source cells whose
/// inscribed flat-top hex is 96 wide (point-to-point) × 84 tall (flat-to-flat,
/// side = 48 px), with ~12 px of transparent headroom at the top of each cell
/// for art that overhangs upward (towering mountains, etc.).
///
/// The sprite is drawn at the full square cell so the overhang shows; the grid
/// steps by the hex footprint so tiles interlock perfectly. These are kept as
/// separate concepts: <see cref="TILE_W"/>/<see cref="TILE_H"/> is the drawn
/// sprite, <see cref="HEX_W"/>/<see cref="HEX_H"/> is the logical hex.
///
/// Centralized here so renderer / world-gen / click-detection share one source
/// of truth — neighbor adjacency goes through <see cref="Neighbor"/>.
/// </summary>
public static class HexLayout
{
    /// <summary>Source spritesheet grid: 960×11616 px ÷ 96 = 10 across × 121 down.</summary>
    public const int SHEET_COLS = 10, SHEET_ROWS = 121;

    /// <summary>Native source: 96×96 cell, flat-top hex side 48 →
    /// point-to-point width 96, flat-to-flat height 84, 12 px top overhang.
    /// We scale the whole thing up by this factor so tiles read big without
    /// zooming (the camera default zoom compensates).</summary>
    private const float SRC_CELL   = 96f;
    private const float SRC_HEX_W  = 96f;  // flat-top point-to-point
    private const float SRC_HEX_H  = 84f;  // flat-to-flat (instructions' pixel-perfect value)
    private const float SRC_OVERHANG_TOP = SRC_CELL - SRC_HEX_H; // 12 px headroom

    /// <summary>World units per source pixel. 3.125 → a hex spans 300 world
    /// units point-to-point, comparable to the previous big-tile setup.</summary>
    public const float SCALE = 3.125f;

    /// <summary>Drawn sprite size — the full square 96² cell, scaled. Bigger
    /// than the hex footprint by design (the extra is the upward overhang).</summary>
    public const float TILE_W = SRC_CELL * SCALE; // 300
    public const float TILE_H = SRC_CELL * SCALE; // 300 (square cell)

    /// <summary>Logical flat-top hex: width = point-to-point (horizontal),
    /// height = flat-to-flat (vertical).</summary>
    public static readonly float HEX_W = SRC_HEX_W * SCALE; // 300
    public static readonly float HEX_H = SRC_HEX_H * SCALE; // 262.5

    /// <summary>Flat-top column step = 3/4 of the point-to-point width.</summary>
    public static readonly float COL_STEP = HEX_W * 0.75f;          // 225
    /// <summary>Flat-top row step = full flat-to-flat height.</summary>
    public static readonly float ROW_STEP = HEX_H;                  // 262.5
    /// <summary>Odd columns are shifted DOWN by half a hex (odd-q).</summary>
    public static readonly float ODD_COL_Y = HEX_H * 0.5f;          // 131.25

    /// <summary>How far above the hex-footprint center the sprite's own center
    /// sits, in world units — because the 96² cell has its hex in the bottom
    /// 84 px with 12 px of overhang on top. The renderer subtracts this so
    /// tall art spills upward into the previous row instead of pushing the
    /// hex floor off-grid.</summary>
    public static readonly float SPRITE_Y_OFFSET = (SRC_OVERHANG_TOP * 0.5f) * SCALE; // 18.75

    // ── Flat-top odd-q neighbor offsets ────────────────────────────────────
    // Indexed by COLUMN parity (col & 1). Six neighbors as (dCol, dRow).
    // odd columns are the shifted-down ones (odd-q). Order is arbitrary but
    // consistent between DC and DR.
    /// <summary>Per-column-parity neighbor column deltas. [0]=even col, [1]=odd col.</summary>
    public static readonly int[][] HEX_DC = new int[][]
    {
        new[] { +1, +1,  0, -1, -1,  0 },  // even columns
        new[] { +1, +1,  0, -1, -1,  0 },  // odd columns
    };
    /// <summary>Per-column-parity neighbor row deltas. [0]=even col, [1]=odd col.</summary>
    public static readonly int[][] HEX_DR = new int[][]
    {
        new[] {  0, -1, -1, -1,  0, +1 },  // even columns
        new[] { +1,  0, -1,  0, +1, +1 },  // odd columns
    };

    /// <summary>The k-th neighbor (0..5) of (col,row) in flat-top odd-q.
    /// Use this everywhere instead of indexing HEX_DC/HEX_DR by hand so the
    /// column-parity rule is applied consistently.</summary>
    public static (int Col, int Row) Neighbor(int col, int row, int k)
    {
        int p = col & 1;
        return (col + HEX_DC[p][k], row + HEX_DR[p][k]);
    }

    /// <summary>Pixel center of a hex by (col, row). Flat-top odd-q: x steps by
    /// COL_STEP, y steps by ROW_STEP with odd columns nudged down.</summary>
    public static (float X, float Y) HexCenter(int col, int row)
    {
        float x = col * COL_STEP + HEX_W * 0.5f;
        float y = row * ROW_STEP + (col & 1) * ODD_COL_Y + HEX_H * 0.5f;
        return (x, y);
    }

    /// <summary>Top-left of the drawn SPRITE rect (96² cell, TILE_W×TILE_H).
    /// Accounts for the upward overhang so the hex footprint lands on grid.</summary>
    public static void GetCellRect(int col, int row, out float x, out float y)
    {
        var (cx, cy) = HexCenter(col, row);
        x = cx - TILE_W * 0.5f;
        y = cy - TILE_H * 0.5f - SPRITE_Y_OFFSET;
    }

    /// <summary>Convert world-space pixels back to (col, row). Approximates the
    /// column from the horizontal step, then sweeps a small neighborhood to
    /// find the actual closest hex center (robust against the odd-q Y shift).</summary>
    public static (int Col, int Row) PixelToHex(float worldX, float worldY)
    {
        int approxCol = (int)System.MathF.Round((worldX - HEX_W * 0.5f) / COL_STEP);
        float colY = worldY - (approxCol & 1) * ODD_COL_Y - HEX_H * 0.5f;
        int approxRow = (int)System.MathF.Round(colY / ROW_STEP);
        int bestCol = approxCol, bestRow = approxRow;
        float bestD2 = float.MaxValue;
        for (int dc = -1; dc <= 1; dc++)
        for (int dr = -1; dr <= 1; dr++)
        {
            int c = approxCol + dc, r = approxRow + dr;
            var (cx, cy) = HexCenter(c, r);
            float dx = cx - worldX, dy = cy - worldY;
            float d2 = dx * dx + dy * dy;
            if (d2 < bestD2) { bestD2 = d2; bestCol = c; bestRow = r; }
        }
        return (bestCol, bestRow);
    }

    /// <summary>Cube-coord hex distance between two offset (col,row) hexes,
    /// using the flat-top odd-q → cube conversion.</summary>
    public static float HexDistance(int c1, int r1, int c2, int r2)
    {
        var (x1, y1, z1) = OddQToCube(c1, r1);
        var (x2, y2, z2) = OddQToCube(c2, r2);
        return (System.Math.Abs(x1 - x2) + System.Math.Abs(y1 - y2)
              + System.Math.Abs(z1 - z2)) / 2f;
    }

    private static (int x, int y, int z) OddQToCube(int col, int row)
    {
        int x = col;
        int z = row - (col - (col & 1)) / 2;
        int y = -x - z;
        return (x, y, z);
    }
}
