// [rr-lit2d] Lit2D name tags: unlit labels pinned to world points, drawn in the HUD pass (after the grade) through the
// 2D batcher: a dark plate with a thin gold edge and light text, readable over any lighting.
namespace BdvEngine.Lit2D;

/// <summary>Name tags under people / over buildings. Call from a HUD hook (screen projection, logical px).</summary>
public static class Lit2DTags
{
    private static readonly Color PlateColor = new(26, 30, 35, 209);
    private static readonly Color EdgeColor = new(216, 176, 96, 178);
    private static readonly Color TextColor = new(233, 226, 208, 255);

    /// <summary>
    /// A tag centred under the floor point (x, y) lifted by <paramref name="z"/> px: <paramref name="dropPx"/> view px
    /// below it, text <paramref name="pixelHeight"/> view px tall (view px = the framebuffer px Lit2D renders in).
    /// Returns false when off screen. <paramref name="text"/> is drawn as given (no per-frame string work here).
    /// </summary>
    public static bool Draw(Lit2DWorld world, Font font, string text, float x, float y, float z, float pixelHeight,
        float dropPx)
    {
        int viewW = world.ViewWidth;
        int viewH = world.ViewHeight;
        if (viewW == 0)
            return false;
        var at = world.FloorToScreen(x, y, z, viewW, viewH);
        float sy = at.Y + dropPx;
        if (at.X < -60f || sy < -20f || at.X > viewW + 60f || sy > viewH + 20f)
            return false;
        // view (framebuffer) px → the HUD's logical px
        float toHud = Gfx.WindowWidth > 0 ? Gfx.WindowWidth / (float)viewW : 1f;
        float k = pixelHeight / 10f;
        float scale = pixelHeight / font.PixelHeight;
        float textW = font.Measure(text) * scale;
        float w = textW + 10f * k;
        float h = 14f * k;
        float cx = at.X;
        float left = (cx - w * 0.5f) * toHud;
        float top = (sy - h * 0.5f) * toHud;
        float edge = MathF.Max(1f, k) * toHud;
        SpriteBatcher.DrawSolid(left - edge, top - edge, w * toHud + edge * 2f, h * toHud + edge * 2f, EdgeColor,
            SpriteLayer.UIBack, 0f);
        SpriteBatcher.DrawSolid(left, top, w * toHud, h * toHud, PlateColor, SpriteLayer.UIBack, 1f);
        float baseline = (sy + pixelHeight * 0.36f) * toHud;
        TextRenderer.Draw(font, text, (cx - textW * 0.5f) * toHud, baseline, scale * toHud, TextColor);
        return true;
    }
}
