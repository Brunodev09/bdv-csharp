namespace HexStrategyGameApp;

/// <summary>
/// Holds every <see cref="Decoration"/> in the world. Backed by a flat list
/// (the render pass walks it linearly) plus a per-tile index for O(1) "what's
/// on this hex" queries — needed when an effect mutates a single tile
/// (planting / harvesting / igniting). Per-layer iteration is also indexed so
/// the renderer only walks the visible layer.
/// </summary>
public sealed class DecorationLayer
{
    private readonly List<Decoration> _all = new();
    private readonly Dictionary<(int Col, int Row, WorldLayer Layer), List<int>> _byTile = new();
    private readonly Dictionary<WorldLayer, List<int>> _byLayer = new();

    /// <summary>Total decoration count across all layers/tiles.</summary>
    public int Count => _all.Count;

    public void Add(Decoration d)
    {
        int idx = _all.Count;
        _all.Add(d);
        if (!_byTile.TryGetValue((d.Col, d.Row, d.Layer), out var tileList))
            _byTile[(d.Col, d.Row, d.Layer)] = tileList = new();
        tileList.Add(idx);
        if (!_byLayer.TryGetValue(d.Layer, out var layerList))
            _byLayer[d.Layer] = layerList = new();
        layerList.Add(idx);
    }

    /// <summary>Drop every decoration. Call on world regen so a rebuild
    /// doesn't accumulate stale tree placements from the previous map.</summary>
    public void Clear()
    {
        _all.Clear();
        _byTile.Clear();
        _byLayer.Clear();
    }

    /// <summary>Every decoration on a given world layer (Surface vs Underworld).
    /// The renderer iterates this for the visible layer once per frame. Order
    /// is insertion order — Y-sorting happens via SpriteLayer.Object in the
    /// batcher, not here.</summary>
    public IEnumerable<Decoration> OnLayer(WorldLayer layer)
    {
        if (!_byLayer.TryGetValue(layer, out var indices)) yield break;
        foreach (int i in indices) yield return _all[i];
    }

    /// <summary>Every decoration anchored to one specific hex. Used by effect
    /// systems that need to know whether a tile already has trees / wheat /
    /// flames before adding more (or to remove them when an effect ends).</summary>
    public IEnumerable<Decoration> At(int col, int row, WorldLayer layer)
    {
        if (!_byTile.TryGetValue((col, row, layer), out var indices)) yield break;
        foreach (int i in indices) yield return _all[i];
    }
}
