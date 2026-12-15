// [malleus-physics] 3D rigid-body dynamics: the static world the bodies collide with.
using System.Numerics;

namespace BdvEngine.Dynamics;

public enum StaticKind : byte
{
    Box, Cylinder, Sphere, Capsule
}

/// <summary>
/// One static convex piece of level geometry handed to the solver by an <see cref="IStaticWorld"/>: an oriented box (walls,
/// floors, steps, carts), a vertical cylinder (posts, trunks, wells — a 12-sided prism), a sphere or a capsule.
/// </summary>
public struct StaticShape
{
    public StaticKind Kind;
    public Vector3 Center;
    public Quaternion Rotation;
    /// <summary>Box half extents; cylinder: X = radius, Y = half height; sphere: X = radius; capsule: X = radius, Y = half segment (local Y).</summary>
    public Vector3 Half;
    public float Friction, Restitution;
    /// <summary>Stable id of this piece (warm starting across steps) — the game's collider id.</summary>
    public int Key;
    /// <summary>Free for the owner (a surface tag for impact sounds).</summary>
    public int User;
    public static StaticShape Box(Vector3 center, Vector3 half, Quaternion rot, int key, float friction = 0.7f) => new() { Kind = StaticKind.Box, Center = center, Half = half, Rotation = rot, Key = key, Friction = friction };
    public static StaticShape Cylinder(Vector3 center, float radius, float halfHeight, int key, float friction = 0.7f) => new() { Kind = StaticKind.Cylinder, Center = center, Half = new Vector3(radius, halfHeight, radius), Rotation = Quaternion.Identity, Key = key, Friction = friction };
}

/// <summary>Collects the static pieces a query returns (reused: no allocation per query).</summary>
public sealed class StaticSink
{
    internal StaticShape[] Items = new StaticShape[64];
    public int Count;
    public void Add(in StaticShape s)
    {
        if (Count == Items.Length)
            Array.Resize(ref Items, Items.Length * 2);
        Items[Count++] = s;
    }
    public void Clear() => Count = 0;
    public ref StaticShape this[int i] => ref Items[i];
}

/// <summary>
/// The level a <see cref="DynamicsWorld"/> collides with, owned by the game: static convex pieces near a box, a height field
/// (the terrain) and water. All of it is read on the main thread at the start of each step.
/// </summary>
public interface IStaticWorld
{
    /// <summary>Append every static piece overlapping the world box [min, max] to <paramref name="sink"/>.</summary>
    void Query(Vector3 min, Vector3 max, StaticSink sink);
    /// <summary>The terrain under (x, z): height and unit normal. False = no terrain there.</summary>
    bool Ground(float x, float z, out float height, out Vector3 normal);
    /// <summary>Water surface height at (x, z), or NaN where dry.</summary>
    float Water(float x, float z);
    /// <summary>Friction of the terrain under (x, z) (and a free surface id for sounds).</summary>
    float GroundFriction(float x, float z, out int user)
    {
        user = 0;
        return 0.8f;
    }
}
