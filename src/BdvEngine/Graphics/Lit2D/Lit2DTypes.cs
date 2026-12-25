// [rr-lit2d] Lit2D: the engine's lit 2D world renderer (top-down 3/4 view, RYE & RUIN). Plain data types of the API.
using System.Numerics;

namespace BdvEngine.Lit2D;

/// <summary>How a <see cref="Sprite2D"/> stands in the world.</summary>
[Flags]
public enum Sprite2DFlags
{
    /// <summary>Standing sprite on flat ground (y-sorted, lit at its foot).</summary>
    None = 0,
    /// <summary>Lift by the terrain height under its anchor (hills raise everything on them).</summary>
    Lift = 1,
    /// <summary>Lies flat on the ground (floors, decals, rugs): drawn under the standing sprites, lit per
    /// texel.</summary>
    Flat = 2,
    /// <summary>Not lit (UI-like world marks): full brightness.</summary>
    Unlit = 4,
    /// <summary>Flat on water: lies on the water surface instead of the riverbed. [rr-lit2d] With
    /// <see cref="Lift"/>: stands on the water surface (a boat, reeds) instead of sinking to the bed.</summary>
    Water = 8,
    /// <summary>Four free corners (<see cref="Sprite2D.CornersAB"/>, <see cref="Sprite2D.CornersCD"/>) instead of the
    /// sprite's box: lines, skewed and squashed quads, sub-rectangles of a sprite. [rr-lit2d]</summary>
    Quad = 16,
    /// <summary>With <see cref="Flat"/>: lies on the floor (lit per texel) but takes its place in the painter's sort
    /// (Y + <see cref="Sprite2D.SortOffset"/>) among the standing sprites — a floor or decal a game draws on its
    /// y-sorted layer. [rr-lit2d]</summary>
    Sorted = 32,
}

/// <summary>
/// One sprite instance: an atlas sprite at a floor position (x, y in world px; z = px above the ground). Standing
/// sprites
/// are drawn at (x, y − z − terrain) and sorted by y + <see cref="SortOffset"/>; flat ones lie on the floor under them.
/// A zero <see cref="Tint"/> counts as white; build with <see cref="Standing"/> / <see cref="Floor"/> and adjust.
/// </summary>
public struct Sprite2D
{
    /// <summary>Sprite index in the <see cref="SpriteAtlas2D"/>.</summary>
    public int Sprite;
    public float X;
    public float Y;
    public float Z;
    public Sprite2DFlags Flags;
    /// <summary>Wind sway amount (0 = rigid; trees 1).</summary>
    public float Sway;
    /// <summary>Sun-shadow caster strength (0 none, 1 full silhouette). Walls / roofed buildings cast through the
    /// static
    /// <see cref="Occluders2D"/> height map instead (set 0 for them).</summary>
    public float Caster;
    /// <summary>
    /// Rotation in radians (clockwise on screen) about the pivot: the atlas anchor, or (<see cref="OriginX"/>,
    /// <see cref="OriginY"/>) with <see cref="HasOrigin"/>. Flat sprites turn on the floor; standing ones turn in the
    /// picture plane (a felled tree lies down sideways about its foot, a thrown arrow spins about its middle) and their
    /// sun shadow and lit floor point follow the turned shape.
    /// </summary>
    public float Rotation;
    /// <summary>Use (<see cref="OriginX"/>, <see cref="OriginY"/>) as the pivot instead of the atlas anchor.</summary>
    public bool HasOrigin;
    /// <summary>Pivot inside the sprite in sprite px from its top-left (unscaled, unflipped), when
    /// <see cref="HasOrigin"/>: (X, Y, Z) places this point and <see cref="Rotation"/> turns about it.</summary>
    public float OriginX;
    /// <summary>See <see cref="OriginX"/>.</summary>
    public float OriginY;
    /// <summary>Multiplied colour (linear) and alpha.</summary>
    public Vector4 Tint;
    /// <summary>Hit flash 0..1 and its colour (0 red … 1 white).</summary>
    public float Flash;
    public float FlashWhite;
    /// <summary>Self-lit amount (adds albedo × this).</summary>
    public float Emissive;
    /// <summary>[rr-lit2d] 0..1: how much of <see cref="Lit2DEnv.Moonlight"/> a standing sprite gets as its least
    /// light at night (figures and trees 1, so they read in the dark; roofs and facades 0, so towns stay dark). Flat
    /// sprites and the terrain never get it.</summary>
    public float Moonlit;
    /// <summary>Size multiplier (0 counts as 1).</summary>
    public float Scale;
    public bool FlipX;
    /// <summary>Added to <see cref="Y"/> for the painter's sort (a floor that must stay under its walls:
    /// negative).</summary>
    public float SortOffset;
    /// <summary>Width multiplier on top of <see cref="Scale"/> (0 counts as 1): non-uniform scale. [rr-lit2d]</summary>
    public float ScaleX;
    /// <summary>Height multiplier on top of <see cref="Scale"/> (0 counts as 1). [rr-lit2d]</summary>
    public float ScaleY;
    /// <summary>Part of the sprite to draw as fractions of its region (u0, v0, u1, v1); zero = all of it (a wall
    /// slice, a floor patch, a build-progress crop). [rr-lit2d]</summary>
    public Vector4 Uv;
    /// <summary>With <see cref="Sprite2DFlags.Quad"/>: corners a (x, y) and b (z, w) in world px from the pivot's
    /// point (standing: its screen point (X, Y − Z); flat: the floor point (X, Y)), y down. a gets (u0, v0),
    /// b (u0, v1), c (u1, v1), d (u1, v0) — the same mapping as SpriteBatcher.DrawTextureQuad. [rr-lit2d]</summary>
    public Vector4 CornersAB;
    /// <summary>Corners c (x, y) and d (z, w); see <see cref="CornersAB"/>.</summary>
    public Vector4 CornersCD;

    /// <summary>The effective width / height multipliers (<see cref="Scale"/> × <see cref="ScaleX"/> /
    /// <see cref="ScaleY"/>).</summary>
    public readonly Vector2 Scales()
    {
        float scale = Scale == 0f ? 1f : Scale;
        return new Vector2(scale * (ScaleX == 0f ? 1f : ScaleX), scale * (ScaleY == 0f ? 1f : ScaleY));
    }

    /// <summary>
    /// How far the drawn shape reaches from the pivot's point before any rotation (world px, y down): left, right,
    /// up and down — the scaled box, or the bounds of the four corners of a <see cref="Sprite2DFlags.Quad"/>.
    /// </summary>
    public readonly Vector4 Reach(in SpriteInfo info)
    {
        if ((Flags & Sprite2DFlags.Quad) != 0)
        {
            float minX = MathF.Min(MathF.Min(CornersAB.X, CornersAB.Z), MathF.Min(CornersCD.X, CornersCD.Z));
            float maxX = MathF.Max(MathF.Max(CornersAB.X, CornersAB.Z), MathF.Max(CornersCD.X, CornersCD.Z));
            float minY = MathF.Min(MathF.Min(CornersAB.Y, CornersAB.W), MathF.Min(CornersCD.Y, CornersCD.W));
            float maxY = MathF.Max(MathF.Max(CornersAB.Y, CornersAB.W), MathF.Max(CornersCD.Y, CornersCD.W));
            return new Vector4(MathF.Max(-minX, 0f), MathF.Max(maxX, 0f), MathF.Max(-minY, 0f), MathF.Max(maxY, 0f));
        }
        var scales = Scales();
        var pivot = PivotIn(info);
        return new Vector4(pivot.X * scales.X, (info.W - pivot.X) * scales.X, pivot.Y * scales.Y,
            (info.H - pivot.Y) * scales.Y);
    }

    /// <summary>A standing sprite (lifted by the terrain, full sun caster).</summary>
    public static Sprite2D Standing(int sprite, float x, float y, float caster = 1f)
    {
        return new Sprite2D
        {
            Sprite = sprite,
            X = x,
            Y = y,
            Flags = Sprite2DFlags.Lift,
            Caster = caster,
            Tint = Vector4.One,
            Scale = 1f,
        };
    }

    /// <summary>
    /// A standing sprite turned by <paramref name="radians"/> about a pivot at floor point (x, y), <paramref name="z"/>
    /// px
    /// up; (originX, originY) is where that pivot sits inside the sprite (px from its top-left) — the same contract as
    /// SpriteBatcher.DrawTextureRotated. A falling tree: the trunk's foot, z 0; a flying arrow: its middle, z &gt; 0.
    /// Not lifted by the terrain unless <see cref="Sprite2DFlags.Lift"/> is added.
    /// </summary>
    public static Sprite2D Rotated(int sprite, float x, float y, float z, float radians, float originX, float originY,
        float caster = 1f)
    {
        return new Sprite2D
        {
            Sprite = sprite,
            X = x,
            Y = y,
            Z = z,
            Caster = caster,
            Rotation = radians,
            HasOrigin = true,
            OriginX = originX,
            OriginY = originY,
            Tint = Vector4.One,
            Scale = 1f,
        };
    }

    /// <summary>The pivot in sprite px from the drawn image's top-left (the origin when set, else the atlas anchor),
    /// mirrored with <see cref="FlipX"/> so a flipped sprite turns about the same point (like the 2D
    /// batcher).</summary>
    public readonly Vector2 PivotIn(in SpriteInfo info)
    {
        float x = HasOrigin ? OriginX : info.AnchorX;
        float y = HasOrigin ? OriginY : info.AnchorY;
        return new Vector2(FlipX ? info.W - x : x, y);
    }

    /// <summary>Farthest corner from the pivot (px, scaled): the reach of the sprite under any rotation.</summary>
    public readonly float Radius(in SpriteInfo info)
    {
        var reach = Reach(info);
        float dx = MathF.Max(reach.X, reach.Y);
        float dy = MathF.Max(reach.Z, reach.W);
        return MathF.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>A flat sprite (floor, rug, decal) anchored at its top-left corner unless the atlas anchor says
    /// otherwise.</summary>
    public static Sprite2D Floor(int sprite, float x, float y)
    {
        return new Sprite2D
        {
            Sprite = sprite,
            X = x,
            Y = y,
            Flags = Sprite2DFlags.Flat,
            Tint = Vector4.One,
            Scale = 1f,
        };
    }
}

/// <summary>A point light on the floor plane: (x, y) world px, z = height above the ground, radius px, colour ×
/// intensity
/// (linear), source size px (penumbra width).</summary>
public struct Light2D
{
    public float X;
    public float Y;
    public float Z;
    public float Radius;
    public Vector3 Color;
    public float Size;

    public Light2D(float x, float y, float z, float radius, Vector3 color, float size = 6f)
    {
        X = x;
        Y = y;
        Z = z;
        Radius = radius;
        Color = color;
        Size = size;
    }
}

/// <summary>The view: centre in screen-world px (floor x, floor y − height) and zoom (screen px per world
/// px).</summary>
public struct Camera2D
{
    public Vector2 Center;
    public float Zoom;

    public Camera2D(float x, float y, float zoom)
    {
        Center = new Vector2(x, y);
        Zoom = zoom;
    }
}

/// <summary>Weather knobs (0..1 each).</summary>
public struct Weather2D
{
    public float Rain;
    public float Snow;
    public float Fog;
    public float Blizzard;
    public float Dust;
    public float Clouds;
    /// <summary>Settled snow on the ground and on up-facing art.</summary>
    public float SnowCover;
    /// <summary>Wet ground + puddles.</summary>
    public float Wet;
    /// <summary>What colour the rain is (multiplies the ordinary one). Zero = plain water.</summary>
    public Vector3 RainTint;

    public static Weather2D Clear(float clouds = 0.35f) => new() { Clouds = clouds };
}

/// <summary>What one <see cref="Lit2DWorld.Render"/> did (for perf readouts and gates).</summary>
public sealed class Lit2DStats
{
    public int Sprites;
    public int GroundSprites;
    public int Lights;
    public int Discs;
    public int Casters;
    public int Particles;
    /// <summary>CPU time of the last Render call (ms): culling, sorting, uploads, command recording.</summary>
    public double CpuMs;
    /// <summary>Approximate GPU memory held by Lit2D (textures + buffers), bytes.</summary>
    public long GpuBytes;
}
