using System.Numerics;

namespace BdvEngine.Gui;

/// <summary>A point of interest on a <see cref="CompassStrip"/>.</summary>
public sealed class CompassMarker
{
    public string Label = "";
    public Color Color = new(214, 178, 106);
    /// <summary>Fixed bearing in degrees (0 = north) — used when <see cref="World"/> is null.</summary>
    public float Bearing;
    /// <summary>World position: bearing (and distance) are recomputed from the camera each frame.</summary>
    public Vector3? World;
    /// <summary>Distance shown under the label when known (world units, rounded).</summary>
    public bool ShowDistance = true;
    internal float Distance;
}

/// <summary>
/// Skyrim-style horizontal compass. Ticks every 5°, numbers every 15°, cardinal letters, and
/// diamond markers for points of interest; edges fade out, off-screen markers pin to the edge.
/// <code>
/// var compass = ui.Add(new CompassStrip(520, 34)).At(Anchor.TopCenter, 0, 14);
/// compass.AddMarker("Crypt", new Vector3(30, 0, -12), UiColor.Parse("#e0b25a"));
/// // each frame (or let FollowCamera do it):
/// compass.FollowCamera = true;      // heading from the world camera; north = -Z
/// </code>
/// </summary>
public class CompassStrip : Box
{
    /// <summary>Degrees, 0 = north, 90 = east (clockwise).</summary>
    public float Heading;
    /// <summary>Degrees of horizon visible across the strip.</summary>
    public float Fov = 160;
    /// <summary>Derive <see cref="Heading"/> from the world camera every update.</summary>
    public bool FollowCamera = true;
    public readonly List<CompassMarker> Markers = new();
    private readonly List<CompassMarker> _order = new();
    private Comparison<CompassMarker>? _byCentre;

    public CompassStrip(float w = 520, float h = 36)
    {
        Style.Width = w;
        Style.Height = h;
    }

    protected override UiStyle? DefaultStyle => _default;
    private static readonly UiStyle _default = UiStyle.Css(
        "background: linear-gradient(90deg, rgba(10,8,6,0), rgba(10,8,6,.82) 50%, rgba(10,8,6,0));" +
        "pointer-events: none");

    public CompassMarker AddMarker(string label, Vector3 world, Color color)
    {
        var m = new CompassMarker { Label = label, World = world, Color = color };
        Markers.Add(m);
        return m;
    }

    public CompassMarker AddMarker(string label, float bearing, Color color)
    {
        var m = new CompassMarker { Label = label, Bearing = bearing, Color = color, ShowDistance = false };
        Markers.Add(m);
        return m;
    }

    /// <summary>Heading of a camera looking from <paramref name="from"/> to <paramref name="to"/> (north = -Z).</summary>
    public static float HeadingOf(Vector3 from, Vector3 to)
    {
        var d = to - from;
        return Wrap360(MathF.Atan2(d.X, -d.Z) * 180f / MathF.PI);
    }

    private static float Wrap360(float a) => ((a % 360f) + 360f) % 360f;
    private static float Wrap180(float a)
    {
        a = Wrap360(a);
        return a > 180 ? a - 360 : a;
    }

    protected override void OnUpdate(Context ctx)
    {
        var cam = ctx.WorldCamera;
        if (cam == null)
            return;
        if (FollowCamera && cam.Mode == ProjectionMode.Perspective)
            Heading = HeadingOf(cam.Position, cam.Target);
        foreach (var m in Markers)
        {
            if (m.World is not Vector3 w)
                continue;
            m.Bearing = HeadingOf(cam.Position, w);
            var d = w - cam.Position;
            d.Y = 0;
            m.Distance = d.Length();
        }
    }

    protected override Vector2 MeasureContent(Context ctx, float innerW, float innerH, bool autoWidth) => new(400, 34);

    protected override void DrawContent(Context ctx, in UiRect r, float alpha)
    {
        float cx = r.CenterX;
        float half = r.W * 0.5f;
        float pxPerDeg = r.W / Fov;
        var font = Fonts.Get(UiTheme.BodyFont, 700);
        var lab = new TextStyle { Font = font, Size = 11, Weight = 600, Color = UiTheme.TextMuted, Align = TextAlign.Center, OutlineWidth = 1.5f, OutlineColor = new Color(0, 0, 0, 200) };
        var card = new TextStyle { Font = font, Size = 16, Weight = 700, Color = UiTheme.Text, Align = TextAlign.Center, OutlineWidth = 2f, OutlineColor = new Color(0, 0, 0, 220) };
        float baseY = r.Bottom - 6;

        // thin rail
        UiDraw.Box(new UiRect(r.X, baseY, r.W, 1), Paint.Linear(90, new Color(214, 178, 106, 0), new Color(214, 178, 106, (byte)(140 * alpha)), new Color(214, 178, 106, 0)), 0, 0, default);

        float first = MathF.Floor((Heading - Fov * 0.5f) / 5f) * 5f;
        for (float deg = first; deg <= Heading + Fov * 0.5f + 0.01f; deg += 5f)
        {
            float x = cx + Wrap180(deg - Heading) * pxPerDeg;
            float t = MathF.Abs(x - cx) / half;
            if (t > 1)
                continue;
            float fade = alpha * (1f - t * t);
            int d = (int)MathF.Round(Wrap360(deg));
            bool major = d % 45 == 0, mid = d % 15 == 0;
            float th = major ? 10 : mid ? 7 : 4;
            UiDraw.Rect(UiDraw.Snap(x - 0.5f), baseY - th, 1, th, new Color(230, 210, 170, (byte)((major ? 220 : mid ? 160 : 90) * fade)));
            if (major)
            {
                string s = d switch
                {
                    0 => "N",
                    45 => "NE",
                    90 => "E",
                    135 => "SE",
                    180 => "S",
                    225 => "SW",
                    270 => "W",
                    _ => "NW"
                };
                var st = card;
                if (d == 0)
                {
                    st.Color = UiTheme.GoldBright;
                    st.Glow = Shadow.Glow(new Color(255, 190, 90, 150), 8);
                }
                if (d % 90 != 0)
                {
                    st.Size = 12;
                    st.Color = UiTheme.TextMuted;
                }
                UiText.DrawIn(s, new UiRect(x - 30, r.Y + 2, 60, baseY - th - r.Y - 2), WithV(st, TextVAlign.Bottom), fade);
            }
            else if (mid)
                UiText.DrawNumberIn(d, 0, new UiRect(x - 20, r.Y + 2, 40, baseY - th - r.Y - 1), WithV(lab, TextVAlign.Bottom), fade * 0.8f);
        }

        // markers — labels drawn nearest-to-centre first; a label that would overlap one already
        // placed is skipped (the diamond still shows)
        Span<char> buf = stackalloc char[64];
        Span<float> placedL = stackalloc float[16];
        Span<float> placedR = stackalloc float[16];
        int placed = 0;
        _order.Clear();
        foreach (var mk in Markers)
            _order.Add(mk);
        _byCentre ??= (a, b) => MathF.Abs(Wrap180(a.Bearing - Heading)).CompareTo(MathF.Abs(Wrap180(b.Bearing - Heading)));
        _order.Sort(_byCentre);
        foreach (var m in _order)
        {
            float rel = Wrap180(m.Bearing - Heading);
            float x = cx + rel * pxPerDeg;
            bool pinned = MathF.Abs(rel) > Fov * 0.5f - 4;
            if (pinned)
                x = cx + MathF.Sign(rel) * (half - 10);
            float my = baseY - 15;
            float a = alpha * (pinned ? 0.7f : 1f);
            UiDraw.Shadow(new UiRect(x - 6, my - 6, 12, 12), 6, 0, 0, 8, 0, UiColor.MulAlpha(UiColor.WithAlpha(m.Color, 120), a));
            UiDraw.Diamond(x, my, 13, UiColor.MulAlpha(m.Color, a), 1.5f, new Color(20, 14, 8, (byte)(230 * a)));
            if (!pinned && MathF.Abs(rel) < Fov * 0.3f)
            {
                var ls = lab;
                ls.Color = UiColor.Shade(m.Color, 0.3f);
                ls.Size = 11;
                float lw = UiText.Measure(m.Label, ls).W + (m.ShowDistance && m.World != null ? 30 : 0);
                float l0 = x - lw * 0.5f - 6, l1 = x + lw * 0.5f + 6;
                bool clash = false;
                for (int q = 0; q < placed; q++)
                if (l0 < placedR[q] && l1 > placedL[q])
                {
                    clash = true;
                    break;
                }
                if (clash)
                    continue;
                if (placed < placedL.Length)
                {
                    placedL[placed] = l0;
                    placedR[placed] = l1;
                    placed++;
                }
                if (m.ShowDistance && m.World != null)
                {
                    int n = Math.Min(m.Label.Length, 40);
                    m.Label.AsSpan(0, n).CopyTo(buf);
                    buf[n++] = ' ';
                    n += UiText.Format(m.Distance, 0, buf[n..], "m");
                    UiText.DrawIn(buf[..n], new UiRect(x - 80, baseY + 2, 160, 14), ls, a);
                }
                else
                    UiText.DrawIn(m.Label, new UiRect(x - 80, baseY + 2, 160, 14), ls, a);
            }
        }

        // centre caret
        UiDraw.Diamond(cx, r.Y + 1, 9, UiColor.MulAlpha(UiTheme.GoldBright, alpha));
        UiDraw.Rect(UiDraw.Snap(cx - 0.5f), r.Y + 3, 1, baseY - r.Y - 3, new Color(255, 225, 160, (byte)(70 * alpha)));
    }

    private static TextStyle WithV(TextStyle s, TextVAlign v)
    {
        s.VAlign = v;
        return s;
    }
}
