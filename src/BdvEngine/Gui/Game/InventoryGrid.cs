using System.Numerics;

namespace BdvEngine.Gui;

/// <summary>
/// Tetris-style inventory: <see cref="Columns"/>×<see cref="Rows"/> cells, items with w×h
/// footprints, stacks, rarity tints, and full drag &amp; drop (to/from any other grid or
/// <see cref="EquipmentSlot"/>):
/// <list type="bullet">
/// <item>drag an item: footprint preview turns green (place / merge / swap) or red (invalid)</item>
/// <item>drop onto exactly one other item: merges if they stack, otherwise swaps (the other item
/// goes where the dragged one came from)</item>
/// <item>shift-drag a stack: carries half of it</item>
/// <item>Escape / right-click while dragging: cancels, the item returns</item>
/// <item>right-click an item: <see cref="ItemRightClicked"/> (quick-move, use, sell...)</item>
/// <item>hover: <see cref="ItemTooltip"/> builds the tooltip</item>
/// </list>
/// <code>
/// var bag = new InventoryGrid(10, 6, cellSize: 52);
/// bag.TryAdd(new InventoryItem("Rusted Blade", swordTex) { W = 1, H = 3, Rarity = ItemRarity.Rare });
/// bag.ItemTooltip = item => MyTooltip(item);
/// bag.ItemRightClicked = (item, e) => stash.TryAdd(item.Container == bag ? bag.Remove(item) : item);
/// </code>
/// </summary>
public class InventoryGrid : Box, IItemContainer
{
    public int Columns
    {
        get;
    }
    public int Rows
    {
        get;
    }
    public float CellSize;
    public float CellGap = 2f;
    public readonly List<InventoryItem> Items = new();

    /// <summary>Only items passing this filter may enter (null = all).</summary>
    public Func<InventoryItem, bool>? Filter;
    /// <summary>Builds the tooltip for a hovered item (null → a default name/rarity tooltip).</summary>
    public Func<InventoryItem, Element?>? ItemTooltip;
    public Action<InventoryItem, PointerEvent>? ItemRightClicked;
    public Action<InventoryItem, PointerEvent>? ItemClicked;
    /// <summary>Fired after any change to the contents.</summary>
    public event Action<InventoryGrid>? Changed;

    /// <summary>Cell look (restyle via fields or subclass).</summary>
    public Color CellColor = new(14, 12, 10, 235);
    public Color CellBorder = new(56, 46, 34, 255);
    public Color CellInner = new(0, 0, 0, 150);
    public float CellRadius = 3;

    private readonly InventoryItem?[] _cells;
    private InventoryItem? _hovered;
    private int _hoverCx = -1, _hoverCy = -1;
    // drop preview
    private int _pvFrame = -1, _pvX, _pvY, _pvW, _pvH;
    private ItemDropAction _pvAction;
    private InventoryItem? _pvOther;
    // lifted origin (drawn as a faint outline while dragging out of here)
    private ItemDragData? _lifted;

    public InventoryGrid(int columns, int rows, float cellSize = 48, float gap = 2)
    {
        Columns = columns;
        Rows = rows;
        CellSize = cellSize;
        CellGap = gap;
        _cells = new InventoryItem?[columns * rows];
        RightClick = e => { var it = ItemAtPoint(e.X, e.Y); if (it != null) ItemRightClicked?.Invoke(it, e); };
        Click = e => { var it = ItemAtPoint(e.X, e.Y); if (it != null) ItemClicked?.Invoke(it, e); };
    }

    protected override UiStyle? DefaultStyle => _default;
    private static readonly UiStyle _default = UiStyle.Css("padding: 6px; border-radius: 4px; background: rgba(8,7,6,.85);" +
        "border: 1px solid #3d3225; box-shadow: inset 0 2px 10px rgba(0,0,0,.8)");

    protected override bool WantsPointer => true;

    // ── geometry ─────────────────────────────────────────────────────────────

    public float Pitch => CellSize + CellGap;
    /// <summary>Pixel size of a w×h footprint.</summary>
    public Vector2 FootprintSize(int w, int h) => new(w * CellSize + (w - 1) * CellGap, h * CellSize + (h - 1) * CellGap);

    /// <summary>Top-left of the cell area in logical px.</summary>
    public Vector2 GridOrigin()
    {
        var (x, y, _, _) = AbsoluteRect();
        var p = Computed.Padding;
        return new Vector2(x + p.Left, y + p.Top);
    }

    /// <summary>Logical-px rect of cell (cx, cy) spanning w×h cells.</summary>
    public UiRect CellRect(int cx, int cy, int w = 1, int h = 1)
    {
        var o = GridOrigin();
        var s = FootprintSize(w, h);
        return new UiRect(o.X + cx * Pitch, o.Y + cy * Pitch, s.X, s.Y);
    }

    /// <summary>Cell under a logical point, or false when outside the grid.</summary>
    public bool CellAt(float px, float py, out int cx, out int cy)
    {
        var o = GridOrigin();
        cx = (int)MathF.Floor((px - o.X) / Pitch);
        cy = (int)MathF.Floor((py - o.Y) / Pitch);
        return cx >= 0 && cy >= 0 && cx < Columns && cy < Rows;
    }

    public InventoryItem? ItemAtCell(int cx, int cy)
        => cx >= 0 && cy >= 0 && cx < Columns && cy < Rows ? _cells[cy * Columns + cx] : null;

    public InventoryItem? ItemAtPoint(float px, float py) => CellAt(px, py, out var cx, out var cy) ? ItemAtCell(cx, cy) : null;

    protected override Vector2 MeasureContent(Context ctx, float innerW, float innerH, bool autoWidth)
        => FootprintSize(Columns, Rows);

    // ── container ────────────────────────────────────────────────────────────

    public bool Accepts(InventoryItem item) => Filter == null || Filter(item);

    public bool Fits(InventoryItem item, int x, int y, InventoryItem? ignore = null, InventoryItem? block = null, int bx = 0, int by = 0)
    {
        if (x < 0 || y < 0 || x + item.W > Columns || y + item.H > Rows)
            return false;
        if (!Accepts(item))
            return false;
        for (int j = y; j < y + item.H; j++)
            for (int i = x; i < x + item.W; i++)
            {
                var o = _cells[j * Columns + i];
                if (o != null && o != item && o != ignore)
                    return false;
                if (block != null && i >= bx && i < bx + block.W && j >= by && j < by + block.H)
                    return false;
            }
        return true;
    }

    public int Overlaps(InventoryItem item, int x, int y, out InventoryItem? first)
    {
        first = null;
        if (x < 0 || y < 0 || x + item.W > Columns || y + item.H > Rows || !Accepts(item))
            return -1;
        int n = 0;
        InventoryItem? second = null;
        for (int j = y; j < y + item.H; j++)
            for (int i = x; i < x + item.W; i++)
            {
                var o = _cells[j * Columns + i];
                if (o == null || o == item)
                    continue;
                if (first == null)
                {
                    first = o;
                    n = 1;
                }
                else if (o != first && o != second)
                {
                    second = o;
                    n++;
                }
            }
        return n;
    }

    public void Put(InventoryItem item, int x, int y)
    {
        if (item.Container != null && !ReferenceEquals(item.Container, this))
            item.Container.Take(item);
        else if (ReferenceEquals(item.Container, this))
            ClearCells(item);
        item.Container = this;
        item.X = x;
        item.Y = y;
        if (!Items.Contains(item))
            Items.Add(item);
        for (int j = y; j < y + item.H; j++)
            for (int i = x; i < x + item.W; i++)
                _cells[j * Columns + i] = item;
    }

    public void Take(InventoryItem item)
    {
        if (!ReferenceEquals(item.Container, this))
            return;
        ClearCells(item);
        Items.Remove(item);
        item.Container = null;
    }

    private void ClearCells(InventoryItem item)
    {
        for (int k = 0; k < _cells.Length; k++)
        if (_cells[k] == item)
            _cells[k] = null;
    }

    public void NotifyChanged() => Changed?.Invoke(this);

    /// <summary>Remove and return an item.</summary>
    public InventoryItem Remove(InventoryItem item)
    {
        Take(item);
        NotifyChanged();
        return item;
    }

    public void Clear()
    {
        foreach (var it in Items)
            it.Container = null;
        Items.Clear();
        Array.Clear(_cells);
        NotifyChanged();
    }

    /// <summary>Place at a specific cell if it fits.</summary>
    public bool TryPlace(InventoryItem item, int x, int y)
    {
        if (!Fits(item, x, y))
            return false;
        Put(item, x, y);
        NotifyChanged();
        return true;
    }

    /// <summary>Top-left-most free spot for a w×h footprint (row-major scan).</summary>
    public bool FindFreeSpot(InventoryItem item, out int x, out int y)
    {
        for (y = 0; y <= Rows - item.H; y++)
            for (x = 0; x <= Columns - item.W; x++)
                if (Fits(item, x, y))
                    return true;
        x = y = -1;
        return false;
    }

    /// <summary>Add an item the way a pickup does: top up matching stacks first, then take the
    /// first free spot. Returns false (item unchanged or partly merged) when it doesn't fit.</summary>
    public bool TryAdd(InventoryItem item)
    {
        if (!Accepts(item))
            return false;
        if (item.Stackable)
            foreach (var o in Items)
            {
                if (item.Count <= 0)
                    break;
                if (!o.CanStackWith(item) || o.Count >= o.MaxStack)
                    continue;
                int move = Math.Min(item.Count, o.MaxStack - o.Count);
                o.Count += move;
                item.Count -= move;
            }
        if (item.Count <= 0)
        {
            NotifyChanged();
            return true;
        }
        if (!FindFreeSpot(item, out int x, out int y))
        {
            NotifyChanged();
            return false;
        }
        Put(item, x, y);
        NotifyChanged();
        return true;
    }

    /// <summary>Total count of items with a stack key (e.g. how many potions).</summary>
    public int CountOf(string stackKey)
    {
        int n = 0;
        foreach (var it in Items)
        if (it.EffectiveStackKey == stackKey)
            n += it.Count;
        return n;
    }

    // ── drag source ──────────────────────────────────────────────────────────

    protected override bool CanStartDrag => Enabled;

    public override DragPayload? BeginDrag(float x, float y, bool shift, bool ctrl, bool alt)
    {
        var item = ItemAtPoint(x, y);
        if (item == null)
            return null;
        var r = CellRect(item.X, item.Y, item.W, item.H);
        var d = ItemDrag.Lift(this, item, split: shift);
        var p = ItemDrag.MakePayload(d, r.W, r.H, x - r.X, y - r.Y);
        if (d.SplitFrom == null)
            _lifted = d;
        p.OnDropped = (_, _) => _lifted = null;
        var cancel = p.OnCancel;
        p.OnCancel = pl => { _lifted = null; cancel?.Invoke(pl); };
        return p;
    }

    // ── drop target ──────────────────────────────────────────────────────────

    /// <summary>Cell the dragged item's top-left would snap to.</summary>
    public void TargetCell(DragPayload p, InventoryItem item, out int cx, out int cy)
    {
        var o = GridOrigin();
        cx = (int)MathF.Floor((p.GhostX - o.X) / Pitch + 0.5f);
        cy = (int)MathF.Floor((p.GhostY - o.Y) / Pitch + 0.5f);
    }

    public override DropResult DragOver(DragPayload p)
    {
        if (p.Data is not ItemDragData d)
            return base.DragOver(p);
        TargetCell(p, d.Item, out int cx, out int cy);
        var action = ItemDrag.Evaluate(this, cx, cy, d, out var other);
        _pvFrame = FindRoot()?.Frame ?? 0;
        _pvX = cx;
        _pvY = cy;
        _pvW = d.Item.W;
        _pvH = d.Item.H;
        _pvAction = action;
        _pvOther = other;
        return action == ItemDropAction.None ? DropResult.Reject : DropResult.Accept;
    }

    public override void DragLeave(DragPayload payload) => _pvFrame = -1;

    public override bool Drop(DragPayload p)
    {
        if (p.Data is not ItemDragData d)
            return base.Drop(p);
        TargetCell(p, d.Item, out int cx, out int cy);
        var action = ItemDrag.Evaluate(this, cx, cy, d, out var other);
        _pvFrame = -1;
        return ItemDrag.Execute(this, cx, cy, d, action, other);
    }

    /// <summary>The preview the grid is showing (for tests / custom drawing).</summary>
    public bool TryGetPreview(out int cx, out int cy, out ItemDropAction action)
    {
        cx = _pvX;
        cy = _pvY;
        action = _pvAction;
        var r = FindRoot();
        return r != null && _pvFrame == r.Frame;
    }

    // ── hover & tooltip ──────────────────────────────────────────────────────

    protected override void OnUpdate(Context ctx)
    {
        _hovered = null;
        _hoverCx = _hoverCy = -1;
        if (HoverStamp == ctx.Frame && CellAt(ctx.MouseX, ctx.MouseY, out var cx, out var cy))
        {
            _hoverCx = cx;
            _hoverCy = cy;
            _hovered = ItemAtCell(cx, cy);
        }
        if (ctx.Root != null && !ctx.Root.Drag.IsDragging)
            _lifted = null;
    }

    public InventoryItem? HoveredItem => _hovered;

    public override object? GetTooltipKey(Context ctx) => _hovered ?? base.GetTooltipKey(ctx);

    public override Element? BuildTooltip(object key)
    {
        if (key is InventoryItem it)
            return ItemTooltip?.Invoke(it) ?? DefaultItemTooltip(it);
        return base.BuildTooltip(key);
    }

    /// <summary>Name in rarity colour, rarity line, stack count.</summary>
    public static Box DefaultItemTooltip(InventoryItem it)
    {
        var tip = new TooltipPanel().Column(4);
        tip.Add(new Box(it.Name).Font(UiTheme.DisplayFont, 18).TextColor(it.Rarity == ItemRarity.Common ? UiTheme.Text : it.RarityColor));
        tip.Add(new Box(it.Rarity.ToString()).FontSize(12).Uppercase().LetterSpacing(1).TextColor(UiTheme.TextMuted));
        if (it.Count > 1)
            tip.Add(new Box($"Stack: {it.Count} / {it.MaxStack}").FontSize(13).TextColor(UiTheme.TextMuted));
        return tip;
    }

    // ── drawing ──────────────────────────────────────────────────────────────

    protected override void DrawContent(Context ctx, in UiRect rect, float alpha)
    {
        var o = GridOrigin();
        float cs = CellSize, pitch = Pitch;
        var cellCol = UiColor.MulAlpha(CellColor, alpha);
        var cellBorder = UiColor.MulAlpha(CellBorder, alpha);
        var inner = UiColor.MulAlpha(CellInner, alpha);
        for (int j = 0; j < Rows; j++)
            for (int i = 0; i < Columns; i++)
            {
                var r = new UiRect(o.X + i * pitch, o.Y + j * pitch, cs, cs);
                UiDraw.Box(r, Paint.Solid(cellCol), CellRadius, 1, cellBorder);
                UiDraw.InsetShadow(r, CellRadius, 0, 1, cs * 0.28f, 0, inner);
            }

        // hovered empty cell
        if (_hovered == null && _hoverCx >= 0 && !(ctx.Root?.Drag.IsDragging ?? false))
            UiDraw.Box(CellRect(_hoverCx, _hoverCy), Paint.Solid(new Color(255, 230, 170, (byte)(14 * alpha))), CellRadius, 1,
                new Color(214, 178, 106, (byte)(90 * alpha)));

        // lifted item origin
        if (_lifted != null && ctx.Root != null && ctx.Root.Drag.IsDragging)
        {
            var lr = CellRect(_lifted.FromX, _lifted.FromY, _lifted.Item.W, _lifted.Item.H);
            UiDraw.Box(lr, Paint.Solid(new Color(255, 255, 255, (byte)(8 * alpha))), CellRadius, 1, new Color(214, 178, 106, (byte)(70 * alpha)));
        }

        foreach (var it in Items)
        {
            var r = CellRect(it.X, it.Y, it.W, it.H);
            ItemVisuals.Draw(r, it, alpha, hovered: it == _hovered && !(ctx.Root?.Drag.IsDragging ?? false), grayscale: Computed.Grayscale);
        }
    }

    protected override void DrawOverlay(Context ctx, in UiRect rect, float alpha)
    {
        var root = ctx.Root;
        if (root == null || _pvFrame != root.Frame)
            return;
        bool ok = _pvAction != ItemDropAction.None;
        var col = ok ? UiTheme.Ok : UiTheme.Bad;
        // clip the preview to the grid so an out-of-bounds footprint reads as "doesn't fit here"
        int x0 = Math.Max(0, _pvX), y0 = Math.Max(0, _pvY);
        int x1 = Math.Min(Columns, _pvX + _pvW), y1 = Math.Min(Rows, _pvY + _pvH);
        if (x1 > x0 && y1 > y0)
        {
            var r = CellRect(x0, y0, x1 - x0, y1 - y0);
            UiDraw.Box(r, Paint.Solid(UiColor.MulAlpha(UiColor.WithAlpha(col, 60), alpha)), CellRadius, 2f,
                UiColor.MulAlpha(UiColor.WithAlpha(col, 230), alpha));
            UiDraw.Shadow(r, CellRadius, 0, 0, 12, 0, UiColor.MulAlpha(UiColor.WithAlpha(col, 80), alpha));
        }
        if (ok && _pvOther != null && _pvOther.Container == (IItemContainer)this)
        {
            var orr = CellRect(_pvOther.X, _pvOther.Y, _pvOther.W, _pvOther.H);
            var oc = _pvAction == ItemDropAction.Merge ? UiTheme.Ok : UiTheme.GoldBright;
            UiDraw.Box(orr.Expand(1), Paint.None, CellRadius + 1, 2f, UiColor.MulAlpha(oc, alpha));
        }
    }
}
