using System.Numerics;

namespace BdvEngine;

/// <summary>
/// Fluent setup of a <see cref="SimObject"/>, mostly for what <c>Add.*</c> returns:
/// <code>
/// Add.Model("coach").At(0, 0, 0).Rotate(0, MathF.PI, 0).Named("coach").WithBehavior(new Drive(speed: 12f));
/// Add.Sprite("hero").At(400, 300).Scale(4);
/// </code>
/// Each method changes the object and returns it; <see cref="Destroy"/> ends the chain.
/// </summary>
public static class SimObjectExtensions
{
    /// <summary>Set the local position (<paramref name="z"/> defaults to 0 for 2D).</summary>
    public static SimObject At(this SimObject obj, float x, float y, float z = 0f)
    {
        obj.Transform.Position = new Vector3(x, y, z);
        return obj;
    }

    /// <summary>Set the local position.</summary>
    public static SimObject At(this SimObject obj, Vector3 position)
    {
        obj.Transform.Position = position;
        return obj;
    }

    /// <summary>Set the local rotation as Euler angles in radians (pitch about X, yaw about Y, roll about Z).</summary>
    public static SimObject Rotate(this SimObject obj, float pitch, float yaw, float roll)
    {
        obj.Transform.Rotation = new Vector3(pitch, yaw, roll);
        return obj;
    }

    /// <summary>Set a uniform local scale.</summary>
    public static SimObject Scale(this SimObject obj, float scale)
    {
        obj.Transform.Scale = new Vector3(scale);
        return obj;
    }

    /// <summary>Set the local scale per axis (<paramref name="z"/> defaults to 1 for 2D).</summary>
    public static SimObject Scale(this SimObject obj, float x, float y, float z = 1f)
    {
        obj.Transform.Scale = new Vector3(x, y, z);
        return obj;
    }

    /// <summary>Make the object a child of <paramref name="parent"/> (its position becomes relative to the
    /// parent).</summary>
    public static SimObject AttachTo(this SimObject obj, SimObject parent)
    {
        parent.AddChild(obj);
        return obj;
    }

    /// <summary>Add a component (what the object is or shows: a mesh, a sprite, a light, a collider).</summary>
    public static SimObject WithComponent(this SimObject obj, IComponent component)
    {
        obj.AddComponent(component);
        return obj;
    }

    /// <summary>Add a behaviour (what the object does each tick).</summary>
    public static SimObject WithBehavior(this SimObject obj, IBehavior behavior)
    {
        obj.AddBehavior(behavior);
        return obj;
    }

    /// <summary>Set the render layers the object is drawn on (bit i = layer i; cameras draw the layers in their
    /// <see cref="Camera.LayerMask"/>).</summary>
    public static SimObject OnLayer(this SimObject obj, uint layerMask)
    {
        obj.Layers = layerMask;
        return obj;
    }

    /// <summary>Set the object's name (what the editor and <c>GetNode</c> show and find).</summary>
    public static SimObject Named(this SimObject obj, string name)
    {
        obj.Name = name;
        return obj;
    }

    /// <summary>Show or hide the object and its children.</summary>
    public static SimObject SetVisible(this SimObject obj, bool visible)
    {
        obj.Visible = visible;
        return obj;
    }

    /// <summary>Remove the object and its children at the end of the frame: it leaves the tree, its components unload
    /// (colliders leave the physics world, meshes release their materials). Safe inside callbacks.</summary>
    public static void Destroy(this SimObject obj) => obj.QueueFree();
}
