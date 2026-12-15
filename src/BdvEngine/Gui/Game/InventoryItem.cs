namespace BdvEngine.Gui;

public enum ItemRarity : byte
{
    None, Common, Uncommon, Rare, Epic, Legendary, Unique
}

/// <summary>
/// An item that lives in an <see cref="InventoryGrid"/> or <see cref="EquipmentSlot"/>. Pure data
/// plus where it currently sits; attach your own game data through <see cref="Data"/>.
/// <code>
/// var sword = new InventoryItem("Rusted Blade", iconTex) { W = 1, H = 3, Rarity = ItemRarity.Rare, Kind = "weapon" };
/// var potions = new InventoryItem("Healing Draught", potionTex) { Count = 7, MaxStack = 20, StackKey = "potion_hp" };
/// </code>
/// </summary>
public sealed class InventoryItem
{
    public string Name;
    public Texture? Icon;
    /// <summary>Footprint in cells.</summary>
    public int W = 1, H = 1;
    public int Count = 1;
    /// <summary>Stack limit (1 = not stackable).</summary>
    public int MaxStack = 1;
    /// <summary>Items with equal non-null keys merge into stacks. Defaults to the name for stackables.</summary>
    public string? StackKey;
    public ItemRarity Rarity = ItemRarity.Common;
    /// <summary>Free-form type tag ("weapon", "helm", "ring") for slot filters.</summary>
    public string Kind = "";
    /// <summary>Your game object (stats, ids...).</summary>
    public object? Data;
    /// <summary>Overrides the rarity tint (e.g. quest items).</summary>
    public Color? TintOverride;

    /// <summary>Where the item is: its container and top-left cell.</summary>
    public IItemContainer? Container
    {
        get; internal set;
    }
    public int X
    {
        get; internal set;
    }
    public int Y
    {
        get; internal set;
    }

    public InventoryItem(string name, Texture? icon = null)
    {
        Name = name;
        Icon = icon;
    }

    public bool Stackable => MaxStack > 1;
    public string? EffectiveStackKey => StackKey ?? (MaxStack > 1 ? Name : null);
    public Color RarityColor => TintOverride ?? UiTheme.RarityColor(Rarity);

    /// <summary>True when <paramref name="o"/> can merge into this stack.</summary>
    public bool CanStackWith(InventoryItem o)
        => o != this && Stackable && o.EffectiveStackKey != null && o.EffectiveStackKey == EffectiveStackKey;

    /// <summary>A copy with a different count (stack splits).</summary>
    public InventoryItem CloneWithCount(int count) => new(Name, Icon)
    {
        W = W,
        H = H,
        Count = count,
        MaxStack = MaxStack,
        StackKey = StackKey,
        Rarity = Rarity,
        Kind = Kind,
        Data = Data,
        TintOverride = TintOverride,
    };

    public override string ToString() => Count > 1 ? $"{Name} x{Count}" : Name;
}

/// <summary>
/// Something items can be moved into and out of (grids, equipment slots, your own containers).
/// The drag protocol only needs these four operations, so items move freely between any two
/// containers — including swapping with an occupant.
/// </summary>
public interface IItemContainer
{
    /// <summary>Could <paramref name="item"/> sit at cell (x, y), pretending <paramref name="ignore"/>
    /// is absent and that <paramref name="block"/> (if any) occupies its footprint at
    /// (<paramref name="bx"/>, <paramref name="by"/>)?</summary>
    bool Fits(InventoryItem item, int x, int y, InventoryItem? ignore = null, InventoryItem? block = null, int bx = 0, int by = 0);
    /// <summary>How many distinct items overlap <paramref name="item"/>'s footprint at (x, y)
    /// (the item itself excluded), with the first one in <paramref name="first"/>; -1 when the
    /// position is out of bounds or the container refuses the item.</summary>
    int Overlaps(InventoryItem item, int x, int y, out InventoryItem? first);
    /// <summary>Type filter (an equipment slot that only takes rings...).</summary>
    bool Accepts(InventoryItem item);
    /// <summary>Place an item (caller checked <see cref="Fits"/>).</summary>
    void Put(InventoryItem item, int x, int y);
    /// <summary>Remove an item.</summary>
    void Take(InventoryItem item);
    /// <summary>Called after any change (placement, removal, count change).</summary>
    void NotifyChanged();
}
