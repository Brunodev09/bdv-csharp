using BdvEngine.Lit2D;

namespace BdvEngine;

/// <summary><c>Add.LitSprite</c> / <c>Add.LitLight</c>: Lit2D drawing on plain <see cref="SimObject"/>s, so behaviours,
/// tweens, <c>Cameras.Main.Follow</c> and the editor's scene tree work on them. For thousands of sprites a frame, draw
/// straight to the world instead (<see cref="Lit2DWorld.Draw"/>).</summary>
public static class ObjectFactoryLit2DExtensions
{
    /// <summary>An object standing as atlas sprite <paramref name="spriteKey"/>; <paramref name="isStatic"/> for one
    /// that stays put (see <see cref="LitSpriteComponent"/>).</summary>
    public static SimObject LitSprite(this ObjectFactory add, Lit2DWorld world, string spriteKey,
        bool isStatic = false, string? name = null)
    {
        int sprite = world.Atlas.IndexOf(spriteKey);
        if (sprite < 0)
            throw new ArgumentException($"the Lit2D atlas has no sprite '{spriteKey}'", nameof(spriteKey));
        return add.Container(name ?? spriteKey).WithComponent(new LitSpriteComponent(world, sprite, isStatic));
    }

    /// <summary>An object that is a point light of <paramref name="color"/> (sRGB) at <paramref name="intensity"/>,
    /// <paramref name="height"/> px above its position.</summary>
    public static SimObject LitLight(this ObjectFactory add, Lit2DWorld world, float radius, Color color,
        float intensity = 1f, float height = 20f, string? name = null)
    {
        var light = new LitLightComponent(world, radius, color, intensity, height);
        return add.Container(name ?? "light").WithComponent(light);
    }
}
