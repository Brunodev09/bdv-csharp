// [wyrdmark-nav] Streamed navigation for open worlds: the public vocabulary — areas, agent types, poly references, links,
// area volumes, path results. Core only: a dedicated server plans and steers exactly what a client does.
using System.Numerics;

namespace BdvEngine.Navigation;

// (the editor matches inspector attributes by NAME: these Core-side twins of BdvEngine's [Range] / [Header] work in it too)
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
internal sealed class RangeAttribute(float min, float max) : Attribute
{
    public readonly float Min = min, Max = max;
}

/// <summary>Area ids (0–63) stamped on the walkable surface. Each <see cref="NavAgentType"/> costs them (<see cref="NavAgentType.AreaCost"/>;
/// +∞ = never enters). 0 is unwalkable; games use 16–63 for their own (paths, farmland, hazards).</summary>
public static class NavArea
{
    public const byte Null = 0, Ground = 1, Shallow = 2, Water = 3, Door = 4, Road = 5, Hazard = 6;
    public const int Count = 64;
    public static string Name(byte a) => a switch { Null => "null", Ground => "ground", Shallow => "shallow", Water => "water", Door => "door", Road => "road", Hazard => "hazard", _ => $"area{a}" };
}

/// <summary>Where an agent type moves: on land (wading up to <see cref="NavAgentType.MaxWadeDepth"/>), only in water (fish, sea
/// serpents: deeper than <see cref="NavAgentType.MinSwimDepth"/>), or both (shore creatures).</summary>
public enum NavMedium : byte
{
    Land, Water, Amphibious
}

/// <summary>Link permission bits (<see cref="NavLinkDesc.Flags"/>, <see cref="NavAgentType.LinkFlags"/>): a link is usable by a type
/// whose flags include all of the link's.</summary>
[Flags]
public enum NavLinkFlags : uint
{
    None = 0, Doors = 1, Ladders = 2, Jumps = 4, Teleports = 8, All = 0xFFFFFFFF
}

/// <summary>What kind of traversal a link is (the agent's animation and movement).</summary>
public enum NavLinkType : byte
{
    Jump, Drop, Climb, Door, Custom
}

/// <summary>
/// An agent class: one navmesh per type (radius and height decide where it fits — a deer through the gap a troll does not;
/// climb and slope where it walks; the medium whether it swims). Plain public fields (the inspector picks them up). Register
/// with <see cref="NavWorld.AddType"/> before tiles are built.
/// </summary>
public sealed class NavAgentType
{
    public string Name = "medium";
    /// <summary>Body radius (m): the walkable surface is eroded by it, so a path never comes closer to a wall or a ledge.</summary>
    [Range(0.05f, 8f)] public float Radius = 0.45f;
    /// <summary>Clearance it needs (m): under roofs, lintels, overhangs.</summary>
    [Range(0.1f, 20f)] public float Height = 2.2f;
    /// <summary>Highest step it walks up (m) — WYRDMARK's character autostep is 0.45.</summary>
    [Range(0f, 3f)] public float MaxClimb = 0.45f;
    /// <summary>Steepest ground it walks on (degrees) — the character's slope limit (WYRDMARK 52°).</summary>
    [Range(0f, 89f)] public float MaxSlope = 52f;
    /// <summary>Horizontal resolution (m). Fine (0.25) resolves 1 m doorways for human-sized bodies; coarse (0.5–1) suits trolls
    /// and bosses and builds 4–16× fewer columns. Types with the same cell size share one rasterisation per tile.</summary>
    [Range(0.1f, 2f)] public float CellSize = 0.25f;
    public NavMedium Medium = NavMedium.Land;
    /// <summary>Land types: water deeper than this is not walkable (TS <c>def.maxDepth</c>, default 1.2); shallower water is
    /// <see cref="NavArea.Shallow"/>.</summary>
    [Range(0f, 50f)] public float MaxWadeDepth = 1.2f;
    /// <summary>Swimmers: the water must be at least this deep (TS swimmers turn back where the ground is above −0.8).</summary>
    [Range(0f, 50f)] public float MinSwimDepth = 0.8f;
    /// <summary>Auto off-mesh links from ledges and gaps (jumps, drops) for this type.</summary>
    public bool AutoLinks = true;
    /// <summary>Widest gap it jumps (m), highest it jumps up onto (m), deepest it drops (m).</summary>
    [Range(0f, 10f)] public float JumpDistance = 2f;
    [Range(0f, 5f)] public float JumpUp = 0.8f;
    [Range(0f, 30f)] public float DropHeight = 3f;
    /// <summary>Cost multipliers of generated links (above 1: walking round is preferred when it is reasonable).</summary>
    public float JumpCost = 2.5f, DropCost = 1.5f;
    /// <summary>Which links it may take (doors need <see cref="NavLinkFlags.Doors"/>: monsters do not open doors, they smash them).</summary>
    public NavLinkFlags LinkFlags = NavLinkFlags.All & ~NavLinkFlags.Doors;
    /// <summary>Cost per metre of each area (+∞ = never). Defaults: ground 1, shallow 2.5, water 1, door 1, road 0.75, hazard 8.</summary>
    public readonly float[] AreaCost = DefaultCosts();
    /// <summary>Picked by <see cref="NavWorld.TypeFor"/> (false: a special class chosen explicitly — villagers with door rights).</summary>
    public bool Selectable = true;

    /// <summary>Index in <see cref="NavWorld.Types"/> (set by <see cref="NavWorld.AddType"/>).</summary>
    public int Index { get; internal set; } = -1;
    /// <summary>Its cell-size group in <see cref="NavWorld.CellGroups"/>.</summary>
    public int Group { get; internal set; } = -1;

    private static float[] DefaultCosts()
    {
        var c = new float[NavArea.Count];
        for (int i = 0; i < c.Length; i++)
            c[i] = 1f;
        c[NavArea.Null] = float.PositiveInfinity;
        c[NavArea.Shallow] = 2.5f;
        c[NavArea.Road] = 0.75f;
        c[NavArea.Hazard] = 8f;
        return c;
    }

    /// <summary>Minimum finite area cost (the A* heuristic's scale: admissible).</summary>
    internal float MinCost()
    {
        float m = float.PositiveInfinity;
        foreach (var c in AreaCost)
        if (c > 0 && c < m)
            m = c;
        return float.IsPositiveInfinity(m) ? 1f : m;
    }

    public override string ToString() => $"{Name} (r {Radius:0.##} h {Height:0.##} cell {CellSize:0.##} {Medium})";
}

/// <summary>A polygon of a tile: (tile x, tile z, poly index, build stamp). A stamp that no longer matches the resident tile means
/// the tile was rebuilt — the reference is stale (re-resolve by position).</summary>
public readonly struct NavPolyRef : IEquatable<NavPolyRef>
{
    public readonly ulong Raw;
    public NavPolyRef(ulong raw)
    {
        Raw = raw;
    }
    public NavPolyRef(int tx, int tz, int poly, int stamp)
    {
        Raw = (ushort)tx | ((ulong)(ushort)tz << 16) | ((ulong)(ushort)poly << 32) | ((ulong)(ushort)stamp << 48);
    }
    public static readonly NavPolyRef None = default;
    public bool IsValid => (Raw >> 48) != 0;
    public int TileX => (short)(Raw & 0xFFFF);
    public int TileZ => (short)((Raw >> 16) & 0xFFFF);
    public int Poly => (int)((Raw >> 32) & 0xFFFF);
    public int Stamp => (int)(Raw >> 48);
    public long TileKey => NavWorld.Key(TileX, TileZ);
    public bool Equals(NavPolyRef o) => Raw == o.Raw;
    public override bool Equals(object? o) => o is NavPolyRef r && r.Raw == Raw;
    public override int GetHashCode() => Raw.GetHashCode();
    public static bool operator ==(NavPolyRef a, NavPolyRef b) => a.Raw == b.Raw;
    public static bool operator !=(NavPolyRef a, NavPolyRef b) => a.Raw != b.Raw;
    public override string ToString() => IsValid ? $"poly({TileX},{TileZ}:{Poly}#{Stamp})" : "poly(none)";
}

/// <summary>A game-declared off-mesh link (door, ladder, teleporter, a scripted jump). Ends snap to the mesh of each agent type
/// when queried; <see cref="NavWorld.SetLinkEnabled"/> opens and closes it without a rebuild.</summary>
public struct NavLinkDesc
{
    public Vector3 Start, End;
    public NavLinkType Type;
    public bool Bidirectional;
    /// <summary>Multiplies the link's length when costing a route.</summary>
    public float CostMultiplier;
    /// <summary>Permission bits an agent type must have (<see cref="NavAgentType.LinkFlags"/>).</summary>
    public NavLinkFlags Flags;
    /// <summary>Agent types that may use it (bit per type index; 0 = all).</summary>
    public ulong TypeMask;
    /// <summary>How far an end may be from the mesh and still snap (m).</summary>
    public float SnapRadius;
    public bool Enabled;
    public ulong UserData;
    public static NavLinkDesc Make(Vector3 start, Vector3 end, NavLinkType type, bool bidirectional = true, NavLinkFlags flags = NavLinkFlags.None)
        => new()
        {
            Start = start,
            End = end,
            Type = type,
            Bidirectional = bidirectional,
            CostMultiplier = 1.5f,
            Flags = flags,
            SnapRadius = 1.5f,
            Enabled = true
        };
}

/// <summary>A game link's handle.</summary>
public readonly record struct NavLinkHandle(int Id)
{
    public bool IsValid => Id > 0;
}

/// <summary>A convex prism stamping an area on the surface inside it: doors (<see cref="NavArea.Door"/>), roads, hazards, or
/// <see cref="NavArea.Null"/> (no-go: eroded around like a wall). XZ polygon (convex, any winding, ≤ 16 points) + a Y range.</summary>
public sealed class NavAreaVolume
{
    public Vector2[] Polygon = Array.Empty<Vector2>();
    public float MinY = float.MinValue, MaxY = float.MaxValue;
    public byte Area = NavArea.Door;
    /// <summary>Agent types it applies to (bit per type index; 0 = all).</summary>
    public ulong TypeMask;

    public static NavAreaVolume Box(Vector3 center, Vector3 half, float yaw, byte area)
    {
        float c = MathF.Cos(yaw), s = MathF.Sin(yaw);
        Vector2 R(float x, float z) => new(center.X + x * c + z * s, center.Z - x * s + z * c);
        return new NavAreaVolume
        {
            Polygon = [R(-half.X, -half.Z), R(half.X, -half.Z), R(half.X, half.Z), R(-half.X, half.Z)],
            MinY = center.Y - half.Y,
            MaxY = center.Y + half.Y,
            Area = area,
        };
    }

    internal (Vector2 Min, Vector2 Max) Bounds()
    {
        var lo = new Vector2(float.MaxValue);
        var hi = new Vector2(float.MinValue);
        foreach (var p in Polygon)
        {
            lo = Vector2.Min(lo, p);
            hi = Vector2.Max(hi, p);
        }
        return (lo, hi);
    }

    internal bool Contains(float x, float z)
    {
        int n = Polygon.Length;
        if (n < 3)
            return false;
        int sign = 0;
        for (int i = 0; i < n; i++)
        {
            var a = Polygon[i];
            var b = Polygon[(i + 1) % n];
            float cr = (b.X - a.X) * (z - a.Y) - (b.Y - a.Y) * (x - a.X);
            int s = cr > 0 ? 1 : cr < 0 ? -1 : 0;
            if (s == 0)
                continue;
            if (sign == 0)
                sign = s;
            else if (s != sign)
                return false;
        }
        return true;
    }
}

/// <summary>A point of a path. <see cref="Link"/> ≥ 0 marks where an off-mesh link begins: the next point is its far end and the
/// agent traverses (<see cref="LinkType"/>) rather than walks to it.</summary>
public readonly struct NavPathPoint
{
    public readonly Vector3 Position;
    public readonly int Link;          // -1 = walk; else an id (auto: tile-local, game: NavLinkHandle.Id) — see LinkType
    public readonly NavLinkType LinkType;
    public readonly bool GameLink;
    public NavPathPoint(Vector3 p, int link = -1, NavLinkType type = NavLinkType.Jump, bool game = false)
    {
        Position = p;
        Link = link;
        LinkType = type;
        GameLink = game;
    }
    public bool IsLinkStart => Link >= 0;
}

public enum NavPathStatus : byte
{
    None, Complete, Partial, Failed
}

/// <summary>A path: corridor polygons (for corridor following / replans) + string-pulled points. Reuse one per agent: queries
/// clear and refill it without allocating once its lists have grown.</summary>
public sealed class NavPathResult
{
    public readonly List<NavPathPoint> Points = new(64);
    public readonly List<NavPolyRef> Corridor = new(256);
    public NavPathStatus Status;
    /// <summary>Nodes the fine search expanded / coarse (tile-component) nodes, for stats.</summary>
    public int Expanded, CoarseExpanded;
    public bool Hierarchical;
    public int Count => Points.Count;
    public NavPathPoint this[int i] => Points[i];
    public void Clear()
    {
        Points.Clear();
        Corridor.Clear();
        Status = NavPathStatus.None;
        Expanded = CoarseExpanded = 0;
        Hierarchical = false;
    }
    public float Length()
    {
        float d = 0;
        for (int i = 1; i < Points.Count; i++)
            d += Vector3.Distance(Points[i - 1].Position, Points[i].Position);
        return d;
    }
    public bool UsesLinks
    {
        get
        {
            foreach (var p in Points)
            if (p.IsLinkStart)
                return true;
            return false;
        }
    }
}

/// <summary>Per-query options (the type's own costs apply; these narrow them).</summary>
public struct NavQueryOptions
{
    /// <summary>Areas excluded for this query (bit per area).</summary>
    public ulong ExcludeAreas;
    /// <summary>Node budget of the fine search (0 = <see cref="NavWorldSettings.MaxSearchNodes"/>). Exhausted → partial path.</summary>
    public int MaxNodes;
    /// <summary>Force (true) or forbid (false) the hierarchical search; null = by distance.</summary>
    public bool? Hierarchical;
    /// <summary>How far start / end may be from the mesh (m).</summary>
    public float SnapRadius;
    /// <summary>Link permissions for this query instead of the type's (one mesh, two rulebooks: a villager opens doors, a
    /// monster of the same size does not).</summary>
    public NavLinkFlags? LinkFlags;
}

/// <summary>Settings of a <see cref="NavWorld"/>.</summary>
public sealed class NavWorldSettings
{
    /// <summary>Tile edge (m): one tile per stream chunk (WYRDMARK: 32 m terrain chunks, 64 m zones = 2 × 2 tiles).</summary>
    public float TileSize = 32f;
    /// <summary>Vertical resolution of the rasterisation (m).</summary>
    public float CellHeight = 0.05f;
    /// <summary>Fine-search node budget per query.</summary>
    public int MaxSearchNodes = 8192;
    /// <summary>Tile distance (Chebyshev) from which path queries go hierarchical (tile components first, then polygons along them).</summary>
    public int HierarchicalTiles = 3;
    /// <summary>Concurrent tile builds (0 = the job graph's workers).</summary>
    public int MaxBuildsInFlight = 0;
    /// <summary>Priority of rebuilds after edits.</summary>
    public BdvEngine.JobPriority RebuildPriority = BdvEngine.JobPriority.Normal;
    /// <summary>Priority of first builds (requested tiles and the stream layer's default). Normal: the job graph runs it at macOS QoS
    /// UserInitiated (performance cores) — creature AI waits on these tiles. Low runs at Utility (efficiency cores, the first
    /// work the OS starves on a busy machine): right for far prefetch, not for the ground creatures stand on.</summary>
    public BdvEngine.JobPriority BuildPriority = BdvEngine.JobPriority.Normal;
    /// <summary>Physics collision groups that block (static bodies). Terrain heightfields are left to <see cref="NavWorld.Terrain"/>.</summary>
    public uint PhysicsMask = BdvEngine.Physics3D.CollisionGroups.Static;
    /// <summary>Segments around curved colliders (trunks, posts) when rasterised.</summary>
    public int CurveSegments = 12;
    /// <summary>Water level at (x, z) (NaN = no water there); null with <see cref="SeaLevel"/> = a flat sea.</summary>
    public Func<float, float, float>? WaterLevel;
    /// <summary>Flat sea level (WYRDMARK: 0); NaN = no water.</summary>
    public float SeaLevel = float.NaN;
}
