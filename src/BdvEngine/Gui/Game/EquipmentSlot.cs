using System.Numerics;

namespace BdvEngine.Gui;

/// <summary>
/// A single-item container (helm, weapon, ring...). Takes any item that passes
/// <see cref="Accepts"/> (or whose <see cref="InventoryItem.Kind"/> equals <see cref="SlotKind"/>),
/// whatever its footprint; dropping onto an occupied slot swaps. While an item that fits is being
/// dragged anywhere, the slot glows to show it can take it.
/// <code>
/// var helm = new EquipmentSlot("helm", 96, 96) { Placeholder = "Helm" };
/// helm.ItemChanged = (slot, item) => RecalcStats();
/// </code>
/// </summary>
public class EquipmentSlot : Box, IItemContainer
{
    public InventoryItem? Item
    {
        get; private set;
    }
    /// <summary>Item kind this slot takes ("" = anything); ignored when <see cref="ItemFilter"/> is set.</summary>
    public string SlotKind;
    public Func<InventoryItem, bool>? ItemFilter;
    /// <summary>Faint label shown when empty.</summary>
    public string? Placeholder;
    /// <summary>Faint silhouette icon shown when empty.</summary>
    public Texture? PlaceholderIcon;
    public Action<EquipmentSlot, InventoryItem?>? ItemChanged;
    public Func<InventoryItem, Element?>? ItemTooltip;
    public Action<InventoryItem, PointerEvent>? ItemRightClicked;

    private ItemDropAction _pvAction;
    private int _pvFrame = -1;
    private bool _dragOut;

    public EquipmentSlot(string kind = "", float w = 64, float h = 64)
    {
        SlotKind = kind;
        Style.Width = w;
        Style.Height = h;
        RightClick = e => { if (Item != null) ItemRightClicked?.Invoke(Item, e); };
    }

    protected override UiStyle? DefaultStyle => _default;
    private static readonly UiStyle _default = UiStyle.Css(
        "border-radius: 4px; background: radial-gradient(rgba(40,33,25,.95), rgba(10,8,7,.95));" +
        "border: 1px solid #4a3c2a; box-shadow: inset 0 0 14px rgba(0,0,0,.9), 0 1px 0 rgba(255,220,150,.06)");

    protected override bool WantsPointer => true;

    // ── container ──
    public bool Accepts(InventoryItem item) => ItemFilter != null ? ItemFilter(item) : (SlotKind.Length == 0 || item.Kind == SlotKind);

    public bool Fits(InventoryItem item, int x, int y, InventoryItem? ignore = null, InventoryItem? block = null, int bx = 0, int by = 0)
        => Accepts(item) && (Item == null || Item == ignore || Item == item) && block == null;

    public int Overlaps(InventoryItem item, int x, int y, out InventoryItem? first)
    {
        first = Item != item ? Item : null;
        if (!Accepts(item))
            return -1;
        return first != null ? 1 : 0;
    }

    public void Put(InventoryItem item, int x, int y)
    {
        if (item.Container != null && !ReferenceEquals(item.Container, this))
            item.Container.Take(item);
        Item = item;
        item.Container = this;
        item.X = 0;
        item.Y = 0;
    }

    public void Take(InventoryItem item)
    {
        if (Item != item)
            return;
        Item = null;
        item.Container = null;
    }

    public void NotifyChanged() => ItemChanged?.Invoke(this, Item);

    /// <summary>Equip directly (returns false if the slot refuses it or is occupied).</summary>
    public bool TryEquip(InventoryItem item)
    {
        if (!Fits(item, 0, 0))
            return false;
        Put(item, 0, 0);
        NotifyChanged();
        return true;
    }

    public InventoryItem? Unequip()
    {
        var it = Item;
        if (it == null)
            return null;
        Take(it);
        NotifyChanged();
        return it;
    }

    // ── drag ──
    protected override bool CanStartDrag => Item != null && Enabled;

    public override DragPayload? BeginDrag(float x, float y, bool shift, bool ctrl, bool alt)
    {
        if (Item == null)
            return null;
        var (rx, ry, rw, rh) = AbsoluteRect();
        var d = ItemDrag.Lift(this, Item, split: shift);
        // ghost keeps the item's natural footprint proportions at roughly cell scale
        float cell = MathF.Min(rw / d.Item.W, rh / d.Item.H);
        float gw = d.Item.W * cell, gh = d.Item.H * cell;
        _dragOut = d.SplitFrom == null;
        var p = ItemDrag.MakePayload(d, gw, gh, gw * 0.5f, gh * 0.5f);
        var cancel = p.OnCancel;
        p.OnCancel = pl => { _dragOut = false; cancel?.Invoke(pl); };
        p.OnDropped = (_, _) => _dragOut = false;
        return p;
    }

    public override DropResult DragOver(DragPayload p)
    {
        if (p.Data is not ItemDragData d)
            return base.DragOver(p);
        _pvAction = ItemDrag.Evaluate(this, 0, 0, d, out _);
        _pvFrame = FindRoot()?.Frame ?? 0;
        return _pvAction == ItemDropAction.None ? DropResult.Reject : DropResult.Accept;
    }

    public override bool Drop(DragPayload p)
    {
        if (p.Data is not ItemDragData d)
            return base.Drop(p);
        var action = ItemDrag.Evaluate(this, 0, 0, d, out var other);
        return ItemDrag.Execute(this, 0, 0, d, action, other);
    }

    public override object? GetTooltipKey(Context ctx) => Item ?? base.GetTooltipKey(ctx);

    public override Element? BuildTooltip(object key)
    {
        if (key is InventoryItem it)
            return ItemTooltip?.Invoke(it) ?? InventoryGrid.DefaultItemTooltip(it);
        return base.BuildTooltip(key);
    }

    protected override void DrawContent(Context ctx, in UiRect rect, float alpha)
    {
        var root = ctx.Root;
        var drag = root?.Drag.Current;
        bool canTake = drag?.Data is ItemDragData dd && Accepts(dd.Item);
        if (Item == null)
        {
            if (PlaceholderIcon != null)
            {
                var a = rect.Inset(MathF.Min(rect.W, rect.H) * 0.18f);
                float k = MathF.Min(a.W / PlaceholderIcon.Width, a.H / PlaceholderIcon.Height);
                float w = PlaceholderIcon.Width * k, h = PlaceholderIcon.Height * k;
                UiDraw.Image(PlaceholderIcon, new UiRect(a.CenterX - w / 2, a.CenterY - h / 2, w, h), UvRect.Full,
                    new Color(150, 130, 100, (byte)(60 * alpha)), default, true);
            }
            if (!string.IsNullOrEmpty(Placeholder))
            {
                var st = new TextStyle
                {
                    Font = Fonts.Get(UiTheme.BodyFont, 600),
                    Size = 10,
                    Weight = 600,
                    LetterSpacing = 1.2f,
                    Transform = TextTransform.Uppercase,
                    Color = new Color(130, 112, 86, (byte)(170 * alpha)),
                    Align = TextAlign.Center,
                    VAlign = PlaceholderIcon != null ? TextVAlign.Bottom : TextVAlign.Middle,
                };
                UiText.DrawIn(Placeholder, rect.Inset(4, 4, 4, 5), st);
            }
        }
        else if (!_dragOut)
        {
            ItemVisuals.Draw(rect.Inset(2), Item, alpha, hovered: HoverStamp == ctx.Frame && drag == null, frame: true);
        }
        if (canTake && root != null && _pvFrame != root.Frame)
        {
            float pulse = 0.55f + 0.45f * MathF.Sin(Time.TotalF * 5f);
            UiDraw.Shadow(rect, Computed.Radius, 0, 0, 10, 0, new Color(214, 178, 106, (byte)(90 * pulse * alpha)));
            UiDraw.Box(rect, Paint.None, Computed.Radius, 1, new Color(214, 178, 106, (byte)(150 * pulse * alpha)));
        }
    }

    protected override void DrawOverlay(Context ctx, in UiRect rect, float alpha)
    {
        if (ctx.Root == null || _pvFrame != ctx.Root.Frame)
            return;
        var col = _pvAction != ItemDropAction.None ? UiTheme.Ok : UiTheme.Bad;
        UiDraw.Box(rect, Paint.Solid(UiColor.WithAlpha(col, (byte)(50 * alpha))), Computed.Radius, 2, UiColor.WithAlpha(col, (byte)(230 * alpha)));
    }
}

/// <summary>
/// An item (or any texture) as a self-contained icon: rarity backdrop, icon, frame and stack
/// count. Used as the drag ghost, in merchant lists, loot popups and reward rows.
/// <code>
/// row.Add(new ItemIcon(potion).Size(48, 48));
/// row.Add(new ItemIcon(goldTex, count: 250));
/// </code>
/// </summary>
public class ItemIcon : Box
{
    public InventoryItem? Item;
    public Texture? Icon;
    public int Count;
    public ItemRarity Rarity = ItemRarity.Common;
    public bool ShowRarityFrame = true;
    public bool ShowCount = true;

    public ItemIcon(InventoryItem item)
    {
        Item = item;
    }
    public ItemIcon(Texture icon, int count = 1, ItemRarity rarity = ItemRarity.Common)
    {
        Icon = icon;
        Count = count;
        Rarity = rarity;
    }

    private InventoryItem? _proxy;

    protected override Vector2 MeasureContent(Context ctx, float innerW, float innerH, bool autoWidth) => new(48, 48);

    protected override void DrawContent(Context ctx, in UiRect rect, float alpha)
    {
        var it = Item;
        if (it == null)
        {
            _proxy ??= new InventoryItem("", Icon);
            _proxy.Icon = Icon;
            _proxy.Count = Count;
            _proxy.Rarity = Rarity;
            it = _proxy;
        }
        ItemVisuals.Draw(rect, it, alpha, hovered: HoverStamp == ctx.Frame && Click != null, frame: ShowRarityFrame,
            showCount: ShowCount, grayscale: Computed.Grayscale);
    }
}
