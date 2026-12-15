namespace BdvEngine.Gui;

// [wyrdmark-ui] Rounded overflow clipping (CSS: `overflow: hidden` + `border-radius` clips the children to the rounded padding
// box). The Gui's clip is a per-instance rectangle test, so a box with UiStyleSheet.CssRoundClip on, a non-visible overflow and a
// radius draws its children into an offscreen layer (UiCompositor) composited through an alpha mask of its rounded rect — the
// WYRDMARK health medallion's liquid inside its round well. The mask is rasterised once per size / radii (anti-aliased, elliptic
// corners and percentages as ClampTo resolves them) and cached; the box's own background and border are not masked (they draw
// their own radius). Opt-in (`@ui round-clip;`): a layer per such box costs a render-target pass.

public partial class Box
{
    private readonly record struct RoundKey(int W, int H, int A, int B, int C, int D, int E, int F, int G, int I);
    private static readonly Dictionary<RoundKey, UiMask> _roundMasks = new();

    /// <summary>The children's rounded clip mask for <paramref name="r"/> (null: no radius left after clamping).</summary>
    private static UiMask? RoundClipMask(in UiRect r, CornerRadii radii)
    {
        int w = Math.Max(1, (int)MathF.Round(r.W)), h = Math.Max(1, (int)MathF.Round(r.H));
        var c = radii.ClampTo(w, h);
        if (c.IsZero)
            return null;
        static int Q(float v) => (int)MathF.Round(v * 4);
        float ty(float x, float y) => y > 0 ? y : x;   // (ClampTo leaves vertical radii 0 for circular corners)
        var key = new RoundKey(w, h, Q(c.TopLeft), Q(c.TopRight), Q(c.BottomRight), Q(c.BottomLeft),
                               Q(ty(c.TopLeft, c.TopLeftY)), Q(ty(c.TopRight, c.TopRightY)), Q(ty(c.BottomRight, c.BottomRightY)), Q(ty(c.BottomLeft, c.BottomLeftY)));
        if (_roundMasks.TryGetValue(key, out var m))
            return m;
        if (Gfx.Ctx == null)
            return null;
        // rasterise at 2× (the composite samples it bilinearly over the box)
        int sw = Math.Min(2048, w * 2), sh = Math.Min(2048, h * 2);
        float k = sw / (float)w, kh = sh / (float)h;
        var px = new byte[sw * sh * 4];
        (float rx, float ry)[] cr =
        {
            (c.TopLeft * k, ty(c.TopLeft, c.TopLeftY) * kh), (c.TopRight * k, ty(c.TopRight, c.TopRightY) * kh),
            (c.BottomRight * k, ty(c.BottomRight, c.BottomRightY) * kh), (c.BottomLeft * k, ty(c.BottomLeft, c.BottomLeftY) * kh),
        };
        for (int y = 0; y < sh; y++)
            for (int x = 0; x < sw; x++)
            {
                float fx = x + 0.5f, fy = y + 0.5f, a = 1;
                int q = fx < sw * 0.5f ? (fy < sh * 0.5f ? 0 : 3) : (fy < sh * 0.5f ? 1 : 2);
                var (rx, ry) = cr[q];
                if (rx > 0 && ry > 0)
                {
                    float cx = q is 0 or 3 ? rx : sw - rx, cy = q is 0 or 1 ? ry : sh - ry;
                    bool inCorner = (q is 0 or 3 ? fx < cx : fx > cx) && (q is 0 or 1 ? fy < cy : fy > cy);
                    if (inCorner)
                    {
                        float dx = (fx - cx) / rx, dy = (fy - cy) / ry;
                        float d = (MathF.Sqrt(dx * dx + dy * dy) - 1) * MathF.Min(rx, ry);   // ≈ signed distance in px
                        a = Math.Clamp(0.5f - d, 0, 1);
                    }
                }
                int i = (y * sw + x) * 4;
                px[i] = 255;
                px[i + 1] = 255;
                px[i + 2] = 255;
                px[i + 3] = (byte)(a * 255 + 0.5f);
            }
        var tex = Texture.Create("ui.mask.round." + _roundMasks.Count, sw, sh, px, new TextureOptions { Srgb = false, Wrap = TextureWrap.Clamp, Mipmaps = false }, register: false);
        m = new UiMask { Tex = tex, SizeX = 100, SizeY = 100, SizePctX = true, SizePctY = true, PosX = 0, PosY = 0, RepeatX = false, RepeatY = false };
        _roundMasks[key] = m;
        return m;
    }
}
