using System.Numerics;
using BdvEngine.Lit2D;

namespace BdvEngine;

/// <summary>
/// An object a <see cref="Lit2DWorld"/> draws: one atlas sprite standing at the object's world position (x, y on the
/// floor, z up), scaled by the object's scale. A moving one is drawn each frame (<see cref="Lit2DWorld.Draw"/>). A
/// static one (<see cref="IsStatic"/>: a tree, a wall) joins the world's static set the first frame it is drawn and
/// costs nothing per frame after that; <see cref="Refresh"/> after moving it. Made by <c>Add.LitSprite</c>.
/// </summary>
public sealed class LitSpriteComponent : BaseComponent
{
    private readonly Lit2DWorld _world;
    private int _staticId = -1;

    /// <summary>The atlas sprite (<see cref="SpriteAtlas2D.IndexOf"/>).</summary>
    public int Sprite;

    /// <summary>How much sun shadow it casts: 0 none, 1 full.</summary>
    public float Caster = 1f;

    public Sprite2DFlags Flags = Sprite2DFlags.Lift;
    public Vector4 Tint = Vector4.One;
    public bool FlipX;

    /// <summary>Radians about the sprite's anchor.</summary>
    public float Rotation;

    public LitSpriteComponent(Lit2DWorld world, int sprite, bool isStatic = false, string? name = null)
        : base(name)
    {
        _world = world;
        Sprite = sprite;
        IsStatic = isStatic;
    }

    /// <summary>In the world's static set instead of drawn every frame.</summary>
    public bool IsStatic
    {
        get;
    }

    /// <summary>The sprite as the world gets it, at the object's world position and scale.</summary>
    public Sprite2D ToSprite()
    {
        var matrix = Owner.WorldMatrix;
        var position = matrix.Translation;
        var sprite = Sprite2D.Standing(Sprite, position.X, position.Y, Caster);
        sprite.Z = position.Z;
        sprite.Flags = Flags;
        sprite.Tint = Tint;
        sprite.FlipX = FlipX;
        sprite.Rotation = Rotation;
        sprite.Scale = new Vector3(matrix.M11, matrix.M12, matrix.M13).Length();
        return sprite;
    }

    /// <summary>A static sprite moved, turned or restyled: sends it again.</summary>
    public void Refresh()
    {
        if (_staticId >= 0)
            _world.UpdateStatic(_staticId, ToSprite());
    }

    public override void Render(Shader shader)
    {
        if (!IsStatic)
        {
            _world.Draw(ToSprite());
            return;
        }
        if (_staticId < 0)
            _staticId = _world.AddStatic(ToSprite());
    }

    public override void Unload()
    {
        if (_staticId >= 0)
            _world.RemoveStatic(_staticId);
        _staticId = -1;
        base.Unload();
    }
}

/// <summary>A point light a <see cref="Lit2DWorld"/> draws at the object's world position, <see cref="Height"/> px
/// above it, every frame. Made by <c>Add.LitLight</c> or added to a sprite (a lantern carried).</summary>
public sealed class LitLightComponent : BaseComponent
{
    private readonly Lit2DWorld _world;

    /// <summary>Reach in px.</summary>
    public float Radius;

    /// <summary>Linear colour × intensity.</summary>
    public Vector3 Rgb;

    /// <summary>Px above the object (a torch on a wall: about 24).</summary>
    public float Height;

    /// <summary>Source size in px (the width of the penumbra).</summary>
    public float Size;

    public LitLightComponent(Lit2DWorld world, float radius, Vector3 rgb, float height = 20f, float size = 6f,
        string? name = null)
        : base(name)
    {
        _world = world;
        Radius = radius;
        Rgb = rgb;
        Height = height;
        Size = size;
    }

    /// <summary>A light of an sRGB <paramref name="color"/> at <paramref name="intensity"/>.</summary>
    public LitLightComponent(Lit2DWorld world, float radius, Color color, float intensity = 1f, float height = 20f,
        float size = 6f, string? name = null)
        : this(world, radius, Linear(color) * intensity, height, size, name)
    {
    }

    public override void Render(Shader shader)
    {
        var position = Owner.WorldMatrix.Translation;
        _world.AddLight(new Light2D(position.X, position.Y, position.Z + Height, Radius, Rgb, Size));
    }

    private static Vector3 Linear(Color color) => new(Channel(color.R), Channel(color.G), Channel(color.B));

    private static float Channel(byte value)
    {
        float c = value / 255f;
        return c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
    }
}

/// <summary>A light occluder a <see cref="Lit2DWorld"/> takes every frame: a disc of <see cref="Radius"/> and
/// <see cref="Height"/> px at the object (a person's body ≈ 6 × 36), so lamps cast its shadow.</summary>
public sealed class LitOccluderComponent : BaseComponent
{
    private readonly Lit2DWorld _world;

    public float Radius;
    public float Height;

    public LitOccluderComponent(Lit2DWorld world, float radius = 6f, float height = 36f, string? name = null)
        : base(name)
    {
        _world = world;
        Radius = radius;
        Height = height;
    }

    public override void Render(Shader shader)
    {
        var position = Owner.WorldMatrix.Translation;
        _world.DrawDisc(position.X, position.Y, Radius, Height);
    }
}
