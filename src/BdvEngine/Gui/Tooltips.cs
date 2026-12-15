namespace BdvEngine.Gui;

/// <summary>
/// Cursor-following tooltips, one per <see cref="Root"/> (<c>root.Tooltips</c>). Any element can
/// provide one: a styled <see cref="Box"/> via <c>.Tooltip("text")</c> (rich text allowed) or
/// <c>.Tooltip(() =&gt; element)</c> for arbitrary content; widgets like <see cref="InventoryGrid"/>
/// override <see cref="Element.GetTooltipKey"/> to describe what's under the cursor.
///
/// <para>Shows after <see cref="Delay"/>, sits <see cref="OffsetX"/>/<see cref="OffsetY"/> from the
/// cursor, and flips to the left / above when it would leave the screen (then clamps). Hidden
/// while a button is held or a drag is in flight. Rendered above every layer.</para>
/// </summary>
public sealed class TooltipManager
{
    public float Delay = 0.3f;
    public float OffsetX = 18f, OffsetY = 22f;
    /// <summary>Distance kept from the screen edges.</summary>
    public float Margin = 8f;
    public float MaxWidth = 340f;
    public float FadeTime = 0.12f;
    /// <summary>When false the tooltip stays where it first appeared instead of following.</summary>
    public bool FollowCursor = true;

    private object? _key;
    private Element? _provider;
    private float _timer;
    private Element? _content;
    private float _alpha;
    private float _x, _y;

    public bool IsVisible => _content != null && _alpha > 0;
    /// <summary>The tooltip element currently shown (null when hidden).</summary>
    public Element? Content => _content;
    /// <summary>Where the tooltip was placed last frame (logical px).</summary>
    public UiRect Rect
    {
        get; private set;
    }
    public bool FlippedX
    {
        get; private set;
    }
    public bool FlippedY
    {
        get; private set;
    }

    /// <summary>Hide immediately (e.g. when opening a menu).</summary>
    public void Hide()
    {
        _content = null;
        _key = null;
        _provider = null;
        _alpha = 0;
        _timer = 0;
    }

    /// <summary>Force the content to be rebuilt next frame (data under it changed).</summary>
    public void Refresh()
    {
        _content = null;
    }

    /// <summary>Pure placement: where a w×h tooltip goes for a cursor at (mx, my) on a vw×vh screen.</summary>
    public static UiRect Place(float mx, float my, float w, float h, float vw, float vh,
                               float offX, float offY, float margin, out bool flippedX, out bool flippedY)
    {
        float x = mx + offX, y = my + offY;
        flippedX = flippedY = false;
        if (x + w > vw - margin)
        {
            x = mx - offX - w;
            flippedX = true;
        }
        if (y + h > vh - margin)
        {
            y = my - offY * 0.5f - h;
            flippedY = true;
        }
        x = Math.Clamp(x, margin, MathF.Max(margin, vw - margin - w));
        y = Math.Clamp(y, margin, MathF.Max(margin, vh - margin - h));
        return new UiRect(x, y, w, h);
    }

    internal void Update(Context ctx, bool suppressed)
    {
        // find the provider: nearest hovered ancestor with a key
        object? key = null;
        Element? provider = null;
        if (!suppressed)
            for (var e = ctx.Hovered; e != null; e = e.Parent)
            {
                key = e.GetTooltipKey(ctx);
                if (key != null)
                {
                    provider = e;
                    break;
                }
            }

        if (key == null || !Equals(key, _key) || provider != _provider)
        {
            bool wasShowing = _content != null;
            _key = key;
            _provider = provider;
            _content = null;
            // moving between providers while one is showing: no second delay
            _timer = wasShowing && key != null ? Delay : 0;
            if (key == null)
                _alpha = 0;
        }
        if (key == null || provider == null)
            return;

        _timer += ctx.Dt;
        if (_timer < Delay)
            return;
        if (_content == null)
        {
            _content = provider.BuildTooltip(key);
            if (_content == null)
                return;
            if (_alpha <= 0)
                _alpha = 0.001f;
            _x = ctx.MouseX;
            _y = ctx.MouseY;
        }
        _alpha = MathF.Min(1f, _alpha + ctx.Dt / MathF.Max(0.001f, FadeTime));
        if (FollowCursor)
        {
            _x = ctx.MouseX;
            _y = ctx.MouseY;
        }

        // size the content (auto size, capped at MaxWidth)
        var c = _content;
        c.Parent = null;
        c.AnchorMin = c.AnchorMax = c.Pivot = System.Numerics.Vector2.Zero;
        float w = c.Width, h = c.Height;
        if (c is Box b)
        {
            var size = b.MeasureSelf(ctx, MaxWidth, ctx.LogicalH);
            w = size.X;
            h = size.Y;
        }
        Rect = Place(_x, _y, w, h, ctx.LogicalW, ctx.LogicalH, OffsetX, OffsetY, Margin, out var fx, out var fy);
        FlippedX = fx;
        FlippedY = fy;
        c.X = Rect.X;
        c.Y = Rect.Y;
        c.Width = w;
        c.Height = h;
        if (c is Box bb)
            bb.LayoutStamp = ctx.LayoutPass;
        c.Update(ctx);
    }

    internal void Render(Context ctx)
    {
        var c = _content;
        if (c == null || _alpha <= 0)
            return;
        float a = c.Alpha;
        c.Alpha = a * Easing.Apply(Ease.OutQuad, _alpha);
        if (!c.IsNativeUi)
            UiDraw.BeforeLegacy();
        c.Render(ctx);
        c.Alpha = a;
    }
}
