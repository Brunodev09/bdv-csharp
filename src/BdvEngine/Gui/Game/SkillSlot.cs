using System.Numerics;

namespace BdvEngine.Gui;

/// <summary>
/// An action-bar button: icon, key hint, radial cooldown wedge with countdown, charges, an
/// "unusable" tint (not enough mana) and a flash when the cooldown completes. With
/// <see cref="Small"/> it doubles as a buff/debuff status icon (duration wedge + stacks).
/// <code>
/// var fireball = bar.Add(new SkillSlot(fireTex, "1"));
/// fireball.OnClick(() => { if (fireball.Ready) { Cast(); fireball.Trigger(6f); } });
/// var poison = buffs.Add(new SkillSlot(poisonTex) { Small = true, Debuff = true }); poison.Trigger(12f);
/// </code>
/// </summary>
public class SkillSlot : Box
{
    public Texture? Icon;
    /// <summary>Key hint drawn top-left ("1", "Q", "RMB").</summary>
    public string? Key;
    /// <summary>Seconds remaining / total of the current cooldown.</summary>
    public float Cooldown, CooldownTotal;
    /// <summary>Charges shown bottom-right (-1 = hidden).</summary>
    public int Charges = -1;
    /// <summary>Greys the icon blue (not enough resource / out of range).</summary>
    public bool Unusable;
    /// <summary>Gold pulse (toggled / channelling / proc).</summary>
    public bool Highlight;
    /// <summary>Status-icon mode: compact, duration wedge, red frame when <see cref="Debuff"/>.</summary>
    public bool Small;
    public bool Debuff;
    public Action<SkillSlot>? OnReady;

    private float _readyFlash;

    public SkillSlot(Texture? icon = null, string? key = null, float size = 56)
    {
        Icon = icon;
        Key = key;
        Style.Width = size;
        Style.Height = size;
        Focusable = false;
    }

    public bool Ready => Cooldown <= 0;

    /// <summary>Start a cooldown (or a status duration in Small mode).</summary>
    public void Trigger(float seconds)
    {
        Cooldown = CooldownTotal = MathF.Max(0, seconds);
    }

    protected override UiStyle? DefaultStyle => _default;
    private static readonly UiStyle _default = UiStyle.Css(
        "border-radius: 5px; background: #0d0b09; border: 1px solid #6e5634;" +
        "box-shadow: 0 3px 8px rgba(0,0,0,.75), inset 0 0 0 1px rgba(0,0,0,.8); transition: .1s").Merge(
        new UiStyle { Hover = UiStyle.Css("border-color: #e0c27a; box-shadow: 0 3px 8px rgba(0,0,0,.75), 0 0 12px rgba(224,194,122,.45)") });

    protected override void OnUpdate(Context ctx)
    {
        if (Cooldown > 0)
        {
            Cooldown -= ctx.Dt;
            if (Cooldown <= 0)
            {
                Cooldown = 0;
                _readyFlash = Small ? 0 : 1f;
                OnReady?.Invoke(this);
            }
        }
        _readyFlash = MathF.Max(0, _readyFlash - ctx.Dt * 2.5f);
    }

    protected override Vector2 MeasureContent(Context ctx, float innerW, float innerH, bool autoWidth) => new(48, 48);

    protected override void DrawContent(Context ctx, in UiRect rect, float alpha)
    {
        var c = Computed;
        float rad = MathF.Max(0, c.Radius.TopLeft - 1);
        var inner = rect.Inset(Small ? 1.5f : 2.5f);
        if (Icon != null)
            UiDraw.Image(Icon, inner, UvRect.Full, Unusable ? new Color(120, 140, 210, (byte)(255 * alpha)) : UiColor.MulAlpha(Color.White, alpha),
                rad, Unusable || c.Grayscale);
        // inner bevel
        UiDraw.InsetShadow(inner, rad, 0, 0, inner.W * 0.18f, 0, new Color(0, 0, 0, (byte)(140 * alpha)));

        if (Cooldown > 0 && CooldownTotal > 0)
        {
            float frac = Math.Clamp(Cooldown / CooldownTotal, 0, 1);
            float start = 360f * (1f - frac);
            if (Small)
                UiDraw.Sector(inner, rad, start, 360f * frac, new Color(0, 0, 0, (byte)(120 * alpha)));
            else
            {
                UiDraw.Sector(inner, rad, start, 360f * frac, new Color(0, 0, 0, (byte)(170 * alpha)));
                // bright sweeping edge
                float a = start * MathF.PI / 180f;
                float rr = MathF.Max(inner.W, inner.H) * 0.75f;
                var cx = inner.CenterX;
                var cy = inner.CenterY;
                UiDraw.PushClip(inner);
                UiDraw.Line(cx, cy, cx + MathF.Sin(a) * rr, cy - MathF.Cos(a) * rr, 1.5f, new Color(255, 225, 150, (byte)(150 * alpha)));
                UiDraw.PopClip();
            }
            var st = new TextStyle
            {
                Font = Fonts.Get(UiTheme.BodyFont, 700),
                Size = Small ? MathF.Max(10, rect.H * 0.36f) : rect.H * 0.32f,
                Weight = 700,
                Color = Small ? new Color(255, 255, 255) : new Color(255, 236, 190),
                Align = Small ? TextAlign.Right : TextAlign.Center,
                VAlign = Small ? TextVAlign.Bottom : TextVAlign.Middle,
                OutlineWidth = 2.2f,
                OutlineColor = new Color(0, 0, 0, 230),
            };
            UiText.DrawNumberIn(Cooldown < 10 && !Small ? MathF.Ceiling(Cooldown * 10) / 10 : MathF.Ceiling(Cooldown), Cooldown < 10 && !Small ? 1 : 0,
                Small ? rect.Inset(1, 1, 2, 0) : rect, st, alpha, Small && Cooldown >= 60 ? "m" : default);
        }

        if (Highlight || _readyFlash > 0)
        {
            float p = Highlight ? 0.6f + 0.4f * MathF.Sin(Time.TotalF * 6f) : _readyFlash;
            UiDraw.Shadow(rect, c.Radius, 0, 0, 14, 1, new Color(255, 210, 120, (byte)(170 * p * alpha)));
            UiDraw.Box(inner, Paint.Solid(new Color(255, 245, 220, (byte)(90 * _readyFlash * alpha))), rad, 1.5f,
                new Color(255, 220, 140, (byte)(220 * p * alpha)));
        }
        if (Small)
            UiDraw.Box(rect, Paint.None, c.Radius, 1.5f, Debuff ? new Color(200, 50, 40, (byte)(230 * alpha)) : new Color(90, 190, 90, (byte)(200 * alpha)));

        if (!string.IsNullOrEmpty(Key))
        {
            var ks = new TextStyle
            {
                Font = Fonts.Get(UiTheme.BodyFont, 700),
                Size = MathF.Max(10, rect.H * 0.2f),
                Weight = 700,
                Color = new Color(240, 226, 196, 220),
                OutlineWidth = 2f,
                OutlineColor = new Color(0, 0, 0, 230),
            };
            UiText.Draw(Key, rect.X + 4, rect.Y + 2, ks, alpha);
        }
        if (Charges >= 0)
        {
            var st = ItemVisuals.CountStyle;
            st.Font ??= Fonts.Get(UiTheme.BodyFont, 700);
            st.Size = MathF.Max(10, rect.H * 0.24f);
            UiText.DrawNumberIn(Charges, 0, rect.Inset(2, 2, 4, 2), st, alpha);
        }
    }
}
