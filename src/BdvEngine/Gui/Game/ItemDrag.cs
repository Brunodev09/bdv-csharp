namespace BdvEngine.Gui;

/// <summary>What a drop of an item onto a container would do.</summary>
public enum ItemDropAction : byte
{
    None, Place, Merge, Swap
}

/// <summary>Payload data of an item drag (in <see cref="DragPayload.Data"/>).</summary>
public sealed class ItemDragData
{
    public InventoryItem Item = null!;
    /// <summary>Container the item was lifted from (null for items spawned into the hand).</summary>
    public IItemContainer? From;
    public int FromX, FromY;
    /// <summary>Set for shift-drag splits: the stack the dragged part came out of.</summary>
    public InventoryItem? SplitFrom;
}

/// <summary>
/// The item-move rules shared by every container (grid ↔ grid, grid ↔ slot, slot ↔ slot):
/// place into free space, merge into a matching stack, or swap with exactly one occupant — the
/// occupant goes back to where the dragged item came from.
/// </summary>
public static class ItemDrag
{
    /// <summary>Decide what dropping <paramref name="d"/> at (x, y) of <paramref name="target"/> does.</summary>
    public static ItemDropAction Evaluate(IItemContainer target, int x, int y, ItemDragData d, out InventoryItem? other)
    {
        other = null;
        var item = d.Item;
        int n = target.Overlaps(item, x, y, out var first);
        if (n < 0)
            return ItemDropAction.None;                    // out of bounds / filtered
        if (n == 0)
            return target.Fits(item, x, y) ? ItemDropAction.Place : ItemDropAction.None;
        if (n > 1 || first == null)
            return ItemDropAction.None;
        other = first;
        if (first.CanStackWith(item) && first.Count < first.MaxStack)
            return ItemDropAction.Merge;
        // swap: the occupant must fit where the dragged item came from
        if (d.From == null || d.SplitFrom != null)
            return ItemDropAction.None;
        if (!target.Fits(item, x, y, ignore: first))
            return ItemDropAction.None;
        bool same = ReferenceEquals(d.From, target);
        if (!d.From.Accepts(first))
            return ItemDropAction.None;
        if (!d.From.Fits(first, d.FromX, d.FromY, ignore: same ? first : null, block: same ? item : null, bx: x, by: y))
            return ItemDropAction.None;
        return ItemDropAction.Swap;
    }

    /// <summary>Carry out a drop already approved by <see cref="Evaluate"/>.</summary>
    public static bool Execute(IItemContainer target, int x, int y, ItemDragData d, ItemDropAction action, InventoryItem? other)
    {
        var item = d.Item;
        switch (action)
        {
            case ItemDropAction.Place:
                target.Put(item, x, y);
                break;
            case ItemDropAction.Merge:
                {
                    int move = Math.Min(item.Count, other!.MaxStack - other.Count);
                    other.Count += move;
                    item.Count -= move;
                    if (item.Count > 0)
                        ReturnToOrigin(d);
                    other.Container?.NotifyChanged();
                    break;
                }
            case ItemDropAction.Swap:
                target.Take(other!);
                target.Put(item, x, y);
                d.From!.Put(other!, d.FromX, d.FromY);
                break;
            default:
                return false;
        }
        target.NotifyChanged();
        if (d.From != null && !ReferenceEquals(d.From, target))
            d.From.NotifyChanged();
        return true;
    }

    /// <summary>Put a dragged item back (cancel / remainder after a partial merge).</summary>
    public static void ReturnToOrigin(ItemDragData d)
    {
        var item = d.Item;
        if (item.Count <= 0)
            return;
        if (d.SplitFrom != null && d.SplitFrom.Container != null)
        {
            d.SplitFrom.Count += item.Count;
            item.Count = 0;
            d.SplitFrom.Container.NotifyChanged();
            return;
        }
        if (d.From != null && d.From.Fits(item, d.FromX, d.FromY))
        {
            d.From.Put(item, d.FromX, d.FromY);
            d.From.NotifyChanged();
            return;
        }
        if (d.From is InventoryGrid g && g.TryAdd(item))
            return;
        Console.Error.WriteLine($"[ui] item '{item.Name}' could not be returned to its container");
    }

    /// <summary>Lift an item out of a container to start dragging it (shift = split a stack).</summary>
    public static ItemDragData Lift(IItemContainer from, InventoryItem item, bool split)
    {
        if (split && item.Stackable && item.Count > 1)
        {
            int half = item.Count / 2;
            item.Count -= half;
            from.NotifyChanged();
            return new ItemDragData { Item = item.CloneWithCount(half), From = from, FromX = item.X, FromY = item.Y, SplitFrom = item };
        }
        var d = new ItemDragData { Item = item, From = from, FromX = item.X, FromY = item.Y };
        from.Take(item);
        from.NotifyChanged();
        return d;
    }

    /// <summary>Payload for dragging an item, with an <see cref="ItemIcon"/> ghost of its footprint.</summary>
    public static DragPayload MakePayload(ItemDragData d, float ghostW, float ghostH, float grabX, float grabY)
    {
        // icon only: the target's green/red footprint must stay readable under the ghost
        var ghost = new ItemIcon(d.Item) { ShowRarityFrame = false };
        var p = new DragPayload
        {
            Data = d,
            Kind = "item",
            Ghost = ghost,
            GhostWidth = ghostW,
            GhostHeight = ghostH,
            GrabX = grabX,
            GrabY = grabY,
            GhostShadow = false,
        };
        p.OnCancel = _ => ReturnToOrigin(d);
        return p;
    }
}

/// <summary>Shared item drawing so grids, slots, ghosts and merchant lists look identical.</summary>
public static class ItemVisuals
{
    /// <summary>Count badge text style (bold, outlined). Change to restyle every stack count.</summary>
    public static TextStyle CountStyle = new()
    {
        Size = 13,
        Weight = 700,
        Color = new Color(250, 244, 230),
        Align = TextAlign.Right,
        VAlign = TextVAlign.Bottom,
        OutlineWidth = 2.2f,
        OutlineColor = new Color(0, 0, 0, 230),
    };

    /// <summary>Draw an item: rarity-tinted backdrop, icon (contain), frame, count badge.</summary>
    public static void Draw(in UiRect r, InventoryItem item, float alpha, bool hovered = false, bool frame = true,
                            bool showCount = true, bool grayscale = false, float radius = 3)
    {
        var rc = item.RarityColor;
        bool rarity = rc.A > 0 && item.Rarity != ItemRarity.Common;
        if (frame)
        {
            var inner = rarity ? UiColor.WithAlpha(rc, (byte)(hovered ? 110 : 70)) : new Color(70, 62, 50, (byte)(hovered ? 90 : 50));
            var outer = rarity ? UiColor.WithAlpha(UiColor.Shade(rc, -0.6f), 40) : new Color(20, 17, 14, 30);
            UiDraw.Box(r, Paint.Radial(UiColor.MulAlpha(inner, alpha), UiColor.MulAlpha(outer, alpha), 0.5f, 0.55f, 0.75f, 0.75f),
                radius, 0, default);
            if (rarity)
                UiDraw.InsetShadow(r, radius, 0, 0, MathF.Min(r.W, r.H) * 0.22f, 0, UiColor.MulAlpha(UiColor.WithAlpha(rc, 70), alpha));
        }
        if (item.Icon != null)
        {
            float pad = MathF.Max(3, MathF.Min(r.W, r.H) * 0.08f);
            var area = r.Inset(pad);
            float tw = item.Icon.Width, th = item.Icon.Height;
            float k = MathF.Min(area.W / tw, area.H / th);
            float w = tw * k, h = th * k;
            var dst = new UiRect(area.X + (area.W - w) * 0.5f, area.Y + (area.H - h) * 0.5f, w, h);
            UiDraw.Image(item.Icon, dst.Offset(1.5f, 2f), UvRect.Full, new Color(0, 0, 0, (byte)(120 * alpha)));
            UiDraw.Image(item.Icon, dst, UvRect.Full, UiColor.MulAlpha(Color.White, alpha), default, grayscale,
                hovered ? new Color(255, 240, 210, 26) : default);
        }
        if (frame)
        {
            var border = rarity ? UiColor.WithAlpha(rc, (byte)(hovered ? 255 : 170)) : new Color(110, 96, 72, (byte)(hovered ? 220 : 120));
            UiDraw.Box(r, Paint.None, radius, 1, UiColor.MulAlpha(border, alpha));
            if (hovered)
                UiDraw.Shadow(r, radius, 0, 0, 10, 0, UiColor.MulAlpha(UiColor.WithAlpha(rarity ? rc : UiTheme.Gold, 90), alpha));
        }
        if (showCount && item.Count > 1)
        {
            var st = CountStyle;
            st.Font ??= Fonts.Get(UiTheme.BodyFont, 700);
            st.Size = MathF.Max(11, MathF.Min(15, MathF.Min(r.W, r.H) * 0.27f));
            UiText.DrawNumberIn(item.Count, 0, r.Inset(3, 1, 4, 2), st, alpha);
        }
    }
}
