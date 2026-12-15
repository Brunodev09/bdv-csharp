using System.Numerics;

namespace BdvEngine.Gui;

/// <summary>
/// World-anchored floating text: damage numbers, heals, "+25 gold", "Immune". Entries project
/// through the world camera every frame (so they stick to a moving target), rise, pop in and fade.
/// One layer holds them all, pooled — spawning allocates only the string.
/// <code>
/// var fx = ui.Add(new FloatingNumbers());              // fills the screen, click-through
/// fx.Damage(enemyPos + Vector3.UnitY * 2, 37);
/// fx.Damage(enemyPos, 112, crit: true);
/// fx.Spawn(playerPos, "+15", UiTheme.Ok);
/// </code>
/// </summary>
public class FloatingNumbers : Box
{
    private struct Entry
    {
        public Vector3 World;
        public bool HasWorld;
        public float X, Y, Drift, Age, Life, Size;
        public string Text;
        public Color Color;
        public bool Crit;
    }

    private Entry[] _e = new Entry[128];
    private int _n;
    private uint _rng = 0x9E3779B9;

    /// <summary>Pixels the text rises over its life.</summary>
    public float Rise = 46;
    public float Life = 1.1f;
    public float Size = 22;
    public Color DamageColor = new(255, 236, 214);
    public Color CritColor = new(255, 168, 40);
    public Color HealColor = new(120, 240, 120);

    public FloatingNumbers()
    {
        AnchorTo(Anchor.StretchAll);
        Style.PointerEvents = false;
    }

    public int Count => _n;

    public void Spawn(Vector3 world, string text, Color color, float size = 0, bool crit = false, float life = 0)
        => Add(new Entry { World = world, HasWorld = true, Text = text, Color = color, Size = size > 0 ? size : Size, Crit = crit, Life = life > 0 ? life : Life });

    /// <summary>Screen-space variant (logical px).</summary>
    public void SpawnAt(float x, float y, string text, Color color, float size = 0, bool crit = false, float life = 0)
        => Add(new Entry { X = x, Y = y, Text = text, Color = color, Size = size > 0 ? size : Size, Crit = crit, Life = life > 0 ? life : Life });

    public void Damage(Vector3 world, int amount, bool crit = false)
        => Spawn(world, crit ? amount.ToString() + "!" : amount.ToString(), crit ? CritColor : DamageColor, crit ? Size * 1.45f : Size, crit, crit ? Life * 1.3f : Life);

    public void Heal(Vector3 world, int amount) => Spawn(world, "+" + amount, HealColor, Size * 0.9f);

    private void Add(Entry e)
    {
        _rng ^= _rng << 13;
        _rng ^= _rng >> 17;
        _rng ^= _rng << 5;
        e.Drift = ((_rng & 0xFFFF) / 65535f - 0.5f) * 36f;
        if (_n == _e.Length)
        {
            Array.Copy(_e, 1, _e, 0, _n - 1);
            _n--;
        }   // drop the oldest
        _e[_n++] = e;
    }

    /// <summary>Advance an entry's age manually (for deterministic screenshots).</summary>
    public void AgeAll(float seconds)
    {
        for (int i = 0; i < _n; i++)
            _e[i].Age += seconds;
    }

    protected override void OnUpdate(Context ctx)
    {
        int w = 0;
        for (int i = 0; i < _n; i++)
        {
            _e[i].Age += ctx.Dt;
            if (_e[i].Age < _e[i].Life)
                _e[w++] = _e[i];
        }
        for (int i = w; i < _n; i++)
            _e[i].Text = null!;
        _n = w;
    }

    protected override void DrawContent(Context ctx, in UiRect rect, float alpha)
    {
        var font = Fonts.Get(UiTheme.BodyFont, 800);
        for (int i = 0; i < _n; i++)
        {
            ref var e = ref _e[i];
            float x = e.X, y = e.Y;
            if (e.HasWorld)
            {
                if (!ctx.WorldToUi(e.World, out var p))
                    continue;
                x = p.X;
                y = p.Y;
            }
            float t = e.Age / e.Life;
            float rise = Easing.Apply(Ease.OutCubic, t) * Rise * (e.Crit ? 1.2f : 1f);
            float pop = t < 0.12f ? 1f + (1f - t / 0.12f) * (e.Crit ? 0.9f : 0.5f) : 1f;
            float a = t > 0.65f ? 1f - (t - 0.65f) / 0.35f : 1f;
            float size = e.Size * pop;
            var st = new TextStyle
            {
                Font = font,
                Size = size,
                Weight = 800,
                Color = e.Color,
                Align = TextAlign.Center,
                VAlign = TextVAlign.Middle,
                OutlineWidth = e.Crit ? 2.6f : 2.2f,
                OutlineColor = new Color(20, 6, 2, 235),
                Shadow = new Shadow(0, 2, 3, new Color(0, 0, 0, 160)),
                Glow = e.Crit ? Shadow.Glow(new Color(255, 120, 20, 150), 10) : default,
            };
            float jitter = e.Crit && t < 0.2f ? MathF.Sin(e.Age * 90f) * 2f : 0;
            UiText.DrawIn(e.Text, new UiRect(x + e.Drift * t - 100 + jitter, y - rise - 30, 200, 60), st, alpha * a);
        }
    }
}

public enum ToastKind : byte
{
    Info, Success, Warning, Error, Loot
}

/// <summary>
/// Stacked notifications: slide in, wait, fade and collapse. Shows up to <see cref="MaxVisible"/>
/// at once; extras queue.
/// <code>
/// var toasts = ui.Add(new ToastQueue()).At(Anchor.TopRight, -20, 80);
/// toasts.Show("Quest updated", "Speak with the Warden", ToastKind.Info);
/// toasts.Show("Legendary!", "Ashbringer", ToastKind.Loot, icon: swordTex, accent: UiTheme.Legendary);
/// </code>
/// </summary>
public class ToastQueue : Box
{
    public int MaxVisible = 4;
    public float Duration = 4.5f;
    public float ToastWidth = 300;
    /// <summary>Horizontal offset toasts slide in from (negative for a left-docked queue).</summary>
    public float SlideFromX = 50;
    private readonly Queue<Box> _waiting = new();

    public ToastQueue()
    {
        Style.Layout = UiLayout.Column;
        Style.Gap = 8;
        Style.AlignItems = FlexAlign.End;
        Style.PointerEvents = false;
    }

    public static Color AccentOf(ToastKind k) => k switch
    {
        ToastKind.Success => UiTheme.Ok,
        ToastKind.Warning => new Color(240, 160, 60),
        ToastKind.Error => UiTheme.Bad,
        ToastKind.Loot => UiTheme.Legendary,
        _ => UiTheme.Gold,
    };

    /// <summary>Show a toast; returns its box (style it further if you like).</summary>
    public Box Show(string title, string? message = null, ToastKind kind = ToastKind.Info, Texture? icon = null,
                    float duration = 0, Color? accent = null)
    {
        var col = accent ?? AccentOf(kind);
        var t = new Box().Row(10).Align(FlexAlign.Center).W(ToastWidth).Pad(10, 14, 10, 12)
            .Css("border-radius: 4px; background: linear-gradient(90deg, rgba(34,27,20,.96), rgba(16,13,10,.94));" +
                 "box-shadow: 0 6px 18px rgba(0,0,0,.6); overflow: hidden")
            .Border(1, UiColor.WithAlpha(col, 140))
            .InnerGlow(UiColor.WithAlpha(col, 40), 16);
        t.Add(new Box().W(3).Bg(Paint.Vertical(col, UiColor.Shade(col, -0.5f))).Radius(2).AlignSelf(FlexAlign.Stretch));
        if (icon != null)
            t.Add(new ItemIcon(icon, 1, kind == ToastKind.Loot ? ItemRarity.Legendary : ItemRarity.Common).Size(38, 38));
        var text = t.Add(new Box().Column(2).Grow());
        text.Add(new Box(title).Font(UiTheme.DisplayFont, 16, 700).TextColor(UiColor.Shade(col, 0.25f)).TextShadow(0, 1, 2, new Color(0, 0, 0, 200)));
        if (!string.IsNullOrEmpty(message))
            text.Add(new Box(message).Font(UiTheme.BodyFont, 13).TextColor(UiTheme.Text).Rich());
        t.Tick = Lifetime(duration > 0 ? duration : Duration);
        if (VisibleCount() >= MaxVisible)
            _waiting.Enqueue(t);
        else
            Present(t);
        return t;
    }

    private int VisibleCount()
    {
        int n = 0;
        foreach (var c in Children)
        if (c.Visible)
            n++;
        return n;
    }

    private void Present(Box t)
    {
        Add(t);
        Tweens.SlideIn(t, fromX: SlideFromX, fromY: 0, duration: 0.35f);
    }

    private Action<Box, float> Lifetime(float duration)
    {
        float age = 0;
        bool leaving = false;
        // Keep this per-frame body free of captured parameters: a parameter captured by a nested
        // lambda makes the compiler allocate a closure on EVERY call. Expiry work lives in Expire.
        return (b, dt) =>
        {
            age += dt;
            if (leaving || age < duration)
                return;
            leaving = true;
            Expire(b);
        };
    }

    private void Expire(Box b)
    {
        float h = b.Height;
        b.Style.Overflow = Overflow.Hidden;
        Tweens.To(b, TweenProp.Alpha, 0, 0.3f, Ease.InQuad);
        Tweens.Value(h, 0, 0.3f, v => { b.Style.MaxHeight = v; b.Style.MinHeight = 0; }, Ease.InOutQuad, 0.15f)
            .Then(() =>
            {
                b.RemoveFromParent();
                if (_waiting.Count > 0)
                    Present(_waiting.Dequeue());
            });
    }
}

/// <summary>
/// "Killer ⚔ Victim" feed: newest at the bottom, entries fade after <see cref="Duration"/>,
/// at most <see cref="MaxEntries"/>.
/// <code>
/// var feed = ui.Add(new KillFeed()).At(Anchor.TopRight, -20, 220);
/// feed.Add("Aldric", "Bone Warden", weaponTex);
/// </code>
/// </summary>
public class KillFeed : Box
{
    public int MaxEntries = 5;
    public float Duration = 7f;
    public Color KillerColor = new(130, 190, 255);
    public Color VictimColor = new(240, 110, 90);

    public KillFeed()
    {
        Style.Layout = UiLayout.Column;
        Style.Gap = 4;
        Style.AlignItems = FlexAlign.End;
        Style.PointerEvents = false;
    }

    public Box Add(string killer, string victim, Texture? weapon = null, Color? killerColor = null, Color? victimColor = null, bool headshot = false)
    {
        while (Children.Count >= MaxEntries)
            Children[0].RemoveFromParent();
        var row = new Box().Row(8).Align(FlexAlign.Center).Pad(4, 10)
            .Css("border-radius: 3px; background: linear-gradient(90deg, rgba(0,0,0,0), rgba(12,9,7,.78) 25%, rgba(12,9,7,.85))");
        var ts = "font-size: 14px; text-shadow: 0 1px 2px rgba(0,0,0,.9)";
        row.Add(new Box(killer).Css(ts).Font(UiTheme.BodyFont, 14, 700).TextColor(killerColor ?? KillerColor));
        bool gl = Gfx.Ctx != null;   // placeholder art needs a GL context (headless tests have none)
        var icon = weapon ?? (gl ? PlaceholderIcons.Get(IconKind.Sword) : null);
        if (icon != null)
            row.Add(new Box().Size(22, 22).Image(icon, ImageFit.Contain));
        else
            row.Add(new Box("\u00BB").Css(ts).TextColor(UiTheme.TextMuted));
        if (headshot && gl)
            row.Add(new Box().Size(18, 18).Image(PlaceholderIcons.Get(IconKind.Skull), ImageFit.Contain));
        row.Add(new Box(victim).Css(ts).Font(UiTheme.BodyFont, 14, 700).TextColor(victimColor ?? VictimColor));
        float age = 0;
        row.Tick = (b, dt) =>
        {
            age += dt;
            if (age > Duration && b.Alpha >= 1f)
                Tweens.FadeOut(b, 0.6f, remove: true);
        };
        base.Add(row);
        Tweens.SlideIn(row, fromX: 30, fromY: 0, duration: 0.25f);
        return row;
    }
}
