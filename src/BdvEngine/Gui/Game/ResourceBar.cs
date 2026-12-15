using System.Numerics;

namespace BdvEngine.Gui;

public enum BarText : byte
{
    None, Center, Right, Percent
}

/// <summary>
/// Health / mana / XP / cast bar. Damage snaps the fill and leaves a lagging "ghost" chunk that
/// drains after <see cref="GhostDelay"/>; heals show a leading preview and ease the fill up; any
/// hit flashes the bar. Gloss, segment ticks and an outlined value label come built in.
/// <code>
/// var hp = ui.Add(new ResourceBar(240, 22) { Max = 200, Value = 200 }).At(Anchor.BottomLeft, 24, -60);
/// hp.Value -= 35;                              // ghost + flash
/// var mana = new ResourceBar(240, 14) { Fill = Paint.Vertical(UiColor.Parse("#4a8cff"), UiColor.Parse("#1d3f9a")) };
/// var cast = ResourceBar.Cast("Fireball", 1.5f);  // channel bar: label left, time right
/// </code>
/// </summary>
public class ResourceBar : Box
{
    public float Max = 100;
    private float _value = 100;
    /// <summary>Current value. Setting it animates (ghost on loss, preview on gain).</summary>
    public float Value
    {
        get => _value; set => Set(value);
    }
    /// <summary>Fill currently drawn (eases toward Value on gains).</summary>
    public float Displayed { get; private set; } = 100;
    /// <summary>Lagging damage chunk.</summary>
    public float Ghost { get; private set; } = 100;

    public Paint Fill = Paint.Vertical(new Color(222, 58, 44), new Color(120, 16, 12));
    public Color GhostColor = new(255, 214, 140, 210);
    public Color HealColor = new(140, 235, 130, 170);
    public float GhostDelay = 0.45f;
    /// <summary>Ghost drain rate (fraction of the gap per second, exponential).</summary>
    public float GhostDrain = 4.5f;
    public float FillEase = 10f;
    public bool ShowGhost = true;
    public BarText TextMode = BarText.Center;
    /// <summary>Text drawn on the left inside the bar (cast name, "HP").</summary>
    public string? Label;
    /// <summary>Tick marks every Max/Segments (0 = none).</summary>
    public int Segments;
    /// <summary>Decimal places in the value text.</summary>
    public int Decimals;
    public float TextSize = 13;

    private float _flash, _ghostHold;

    public ResourceBar(float w = 220, float h = 20)
    {
        Style.Width = w;
        Style.Height = h;
    }

    protected override UiStyle? DefaultStyle => _default;
    private static readonly UiStyle _default = UiStyle.Css(
        "border-radius: 3px; padding: 2px; background: linear-gradient(180deg, #0b0908, #1d1712);" +
        "border: 1px solid #5a4630; box-shadow: 0 2px 6px rgba(0,0,0,.7), inset 0 1px 3px rgba(0,0,0,.9)");

    /// <summary>A cast / channel bar: label left, remaining time right, gold fill.</summary>
    public static ResourceBar Cast(string label, float seconds, float w = 260, float h = 18)
        => new(w, h)
        {
            Max = seconds,
            _value = 0,
            Displayed = 0,
            Ghost = 0,
            Label = label,
            ShowGhost = false,
            TextMode = BarText.Right,
            Decimals = 1,
            Fill = Paint.Vertical(new Color(240, 200, 110), new Color(150, 98, 30)),
            FillEase = 1000,
        };

    /// <summary>Set the value. <paramref name="instant"/> skips the ghost/ease (respawn, init).</summary>
    public void Set(float v, bool instant = false)
    {
        v = Math.Clamp(v, 0, Max);
        if (instant)
        {
            _value = Displayed = Ghost = v;
            return;
        }
        if (v < _value)
        {
            if (ShowGhost)
            {
                Ghost = MathF.Max(Ghost, Displayed);
                _ghostHold = GhostDelay;
            }
            Displayed = MathF.Min(Displayed, v);
            _flash = 1f;
        }
        _value = v;
    }

    protected override void OnUpdate(Context ctx)
    {
        float dt = ctx.Dt;
        if (Displayed < _value)
            Displayed = MathF.Min(_value, Displayed + (_value - Displayed) * MathF.Min(1, FillEase * dt) + Max * 0.002f);
        if (Displayed > _value)
            Displayed = _value;
        if (!ShowGhost)
            Ghost = Displayed;
        else if (_ghostHold > 0)
            _ghostHold -= dt;
        else if (Ghost > Displayed)
            Ghost = MathF.Max(Displayed, Ghost - MathF.Max((Ghost - Displayed) * GhostDrain * dt, Max * 0.05f * dt));
        if (Ghost < Displayed)
            Ghost = Displayed;
        _flash = MathF.Max(0, _flash - dt * 5f);
    }

    protected override Vector2 MeasureContent(Context ctx, float innerW, float innerH, bool autoWidth) => new(200, 16);

    protected override void DrawContent(Context ctx, in UiRect rect, float alpha)
    {
        var c = Computed;
        var inner = rect.Inset(c.Padding);
        if (inner.W <= 0 || inner.H <= 0)
            return;
        var radii = c.Radius.Grow(-c.Padding.Left);
        float k = Max > 0 ? 1f / Max : 0;
        float wFill = inner.W * Math.Clamp(Displayed * k, 0, 1);
        float wGhost = inner.W * Math.Clamp(Ghost * k, 0, 1);
        float wValue = inner.W * Math.Clamp(_value * k, 0, 1);
        var mod = EffectiveModulate;

        if (ShowGhost && wGhost > wFill + 0.5f)
            UiDraw.Box(new UiRect(inner.X, inner.Y, wGhost, inner.H), Paint.Solid(Col(GhostColor, alpha, mod)), radii, 0, default);
        if (wValue > wFill + 0.5f)
            UiDraw.Box(new UiRect(inner.X, inner.Y, wValue, inner.H), Paint.Solid(Col(HealColor, alpha, mod)), radii, 0, default);
        if (wFill > 0.5f)
        {
            var fr = new UiRect(inner.X, inner.Y, wFill, inner.H);
            UiDraw.Box(fr, Fill.Modulate(mod).MulAlpha(alpha), radii, 0, default);
            // gloss on the upper half
            UiDraw.Box(new UiRect(fr.X, fr.Y, fr.W, fr.H * 0.5f), Paint.Vertical(new Color(255, 255, 255, (byte)(34 * alpha)), new Color(255, 255, 255, 0)),
                new CornerRadii(radii.TopLeft, radii.TopRight, 0, 0), 0, default);
            // bright leading edge
            if (wFill < inner.W - 1)
                UiDraw.Rect(fr.Right - 1, fr.Y, 1, fr.H, new Color(255, 240, 210, (byte)(110 * alpha)));
            if (_flash > 0)
                UiDraw.Box(fr, Paint.Solid(new Color(255, 255, 255, (byte)(130 * _flash * _flash * alpha))), radii, 0, default);
        }
        if (Segments > 1)
        {
            float step = inner.W / Segments;
            for (int i = 1; i < Segments; i++)
                UiDraw.Rect(UiDraw.Snap(inner.X + step * i), inner.Y, 1, inner.H, new Color(0, 0, 0, (byte)(130 * alpha)));
        }

        var st = new TextStyle
        {
            Font = Fonts.Get(UiTheme.BodyFont, 700),
            Size = MathF.Min(TextSize, inner.H + 2),
            Weight = 700,
            Color = new Color(255, 246, 228),
            OutlineWidth = 1.5f,
            OutlineColor = new Color(0, 0, 0, 200),
            Shadow = new Shadow(0, 1, 1, new Color(0, 0, 0, 160)),
            VAlign = TextVAlign.Middle,
        };
        var textBox = new UiRect(inner.X + 6, inner.Y - 2, inner.W - 12, inner.H + 4);
        if (!string.IsNullOrEmpty(Label))
        {
            st.Align = TextAlign.Left;
            UiText.DrawIn(Label, textBox, st, alpha);
        }
        if (TextMode == BarText.None)
            return;
        st.Align = TextMode is BarText.Center or BarText.Percent && string.IsNullOrEmpty(Label) ? TextAlign.Center : TextAlign.Right;
        Span<char> buf = stackalloc char[48];
        int n;
        if (TextMode == BarText.Percent)
            n = UiText.Format(Max > 0 ? _value / Max * 100f : 0, 0, buf, "%");
        else if (TextMode == BarText.Right && !string.IsNullOrEmpty(Label) && Decimals > 0)
            n = UiText.Format(MathF.Max(0, Max - _value), Decimals, buf, "s");   // cast bars count down
        else
        {
            n = UiText.Format(_value, Decimals, buf, default);
            " / ".AsSpan().CopyTo(buf[n..]);
            n += 3;
            n += UiText.Format(Max, Decimals, buf[n..], default);
        }
        UiText.DrawIn(buf[..n], textBox, st, alpha);
    }
}
