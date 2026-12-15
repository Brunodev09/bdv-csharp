// [rr-lit2d] The particle sprites (soft, white: tinted per particle) painted natively, so a game's own atlas has
// rain, snow, fire and smoke without exporting the browser reference's pages. Same shapes as ref/lit2d/paint_folk.js
// particleSprites().
namespace BdvEngine.Lit2D;

public sealed partial class Particles2D
{
    /// <summary>
    /// Adds p_dot, p_smoke, p_flame, p_streak, p_flake and p_ring to <paramref name="atlas"/> (those it lacks), at
    /// <paramref name="texelsPerPx"/> texels per world px. Call before the <see cref="Lit2DWorld"/> is built (it binds
    /// the particle sprites at construction).
    /// </summary>
    public static void AddDefaultSprites(SpriteAtlas2D atlas, int texelsPerPx = 2)
    {
        Make(atlas, "p_dot", 16, 16, texelsPerPx, g => Dab(g, 8, 8, 8, 1));
        Make(atlas, "p_smoke", 32, 32, texelsPerPx, g =>
        {
            uint seed = 77;
            for (int i = 0; i < 14; i++)
            {
                float dx = (Next(ref seed) - 0.5f) * 14f;
                float dy = (Next(ref seed) - 0.5f) * 14f;
                Dab(g, 16 + dx, 16 + dy, 6 + Next(ref seed) * 7f, 0.35f);
            }
        });
        Make(atlas, "p_flame", 16, 24, texelsPerPx, g =>
        {
            g.fillStyle = "#ffffff";
            g.beginPath();
            g.moveTo(8, 1);
            g.quadraticCurveTo(15, 14, 8, 23);
            g.quadraticCurveTo(1, 14, 8, 1);
            g.fill();
            Dab(g, 8, 16, 6, 1);
        });
        Make(atlas, "p_streak", 4, 24, texelsPerPx, g =>
        {
            var gradient = g.createLinearGradient(0, 0, 0, 24);
            gradient.addColorStop(0, "rgba(255,255,255,0)");
            gradient.addColorStop(1, "rgba(255,255,255,1)");
            g.fillStyle = gradient;
            g.fillRect(1.2, 0, 1.6, 24);
        });
        Make(atlas, "p_flake", 8, 8, texelsPerPx, g =>
        {
            Dab(g, 4, 4, 4, 1);
            g.fillStyle = "#ffffff";
            g.beginPath();
            g.arc(4, 4, 1.6, 0, Math.PI * 2);
            g.fill();
        });
        Make(atlas, "p_ring", 16, 10, texelsPerPx, g =>
        {
            g.strokeStyle = "#ffffff";
            g.lineWidth = 1.2;
            g.beginPath();
            g.ellipse(8, 5, 6.5, 3.5, 0, 0, Math.PI * 2);
            g.stroke();
        });
        AddAmbientSprites(atlas, texelsPerPx); // [rr-atmos] p_leaf
    }

    private static void Make(SpriteAtlas2D atlas, string key, int w, int h, int texelsPerPx, Action<Canvas2D> paint)
    {
        if (atlas.IndexOf(key) >= 0)
            return;
        var canvas = new Canvas2D(w * texelsPerPx, h * texelsPerPx);
        canvas.scale(texelsPerPx, texelsPerPx);
        paint(canvas);
        atlas.Add(key, canvas.PremultipliedPixels, canvas.Width, canvas.Height, w, h, w / 2f, h / 2f, caster: 0f,
            premultiplied: true);
    }

    /// <summary>A soft round dab: white at the centre fading out at radius <paramref name="r"/>.</summary>
    private static void Dab(Canvas2D g, float x, float y, float r, float alpha)
    {
        var gradient = g.createRadialGradient(x, y, 0, x, y, r);
        gradient.addColorStop(0, "#ffffff");
        gradient.addColorStop(1, "rgba(0,0,0,0)");
        g.globalAlpha = alpha;
        g.fillStyle = gradient;
        g.fillRect(x - r, y - r, r * 2, r * 2);
        g.globalAlpha = 1;
    }

    /// <summary>mulberry32 (the reference's generator), 0..1.</summary>
    private static float Next(ref uint state)
    {
        unchecked
        {
            state += 0x6D2B79F5u;
            uint t = state;
            t = (t ^ (t >> 15)) * (t | 1u);
            t ^= t + (t ^ (t >> 7)) * (t | 61u);
            return (t ^ (t >> 14)) / 4294967296f;
        }
    }
}
