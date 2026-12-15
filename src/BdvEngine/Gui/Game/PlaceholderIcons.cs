namespace BdvEngine.Gui;

/// <summary>Stock placeholder icons drawn by <see cref="PlaceholderIcons"/>.</summary>
public enum IconKind
{
    // items (natural footprint in cells in brackets)
    Sword,      // 1×3
    Axe,        // 2×3
    Staff,      // 1×3
    Shield,     // 2×2
    Helm,       // 2×2
    Chest,      // 2×3
    Boots,      // 2×2
    Gloves,     // 2×2
    Ring,       // 1×1
    Amulet,     // 1×1
    PotionRed, PotionBlue, PotionGreen,   // 1×1
    Scroll, Gem, Coins, Key, Skull, Bread, // 1×1
    // skills (square, full-bleed)
    Fireball, Frost, Heal, Lightning, Dash, Bash,
    // status effects
    Poison, Bleed, Haste, Regen, Burning,
}

/// <summary>
/// Ready-made placeholder icon textures, drawn in code with <see cref="IconCanvas"/> — so a
/// prototype inventory or action bar looks like a game before any art exists. Cached per kind.
/// <code>
/// var tex = PlaceholderIcons.Get(IconKind.Sword);           // 80×240 (1×3 cells)
/// var (w, h) = PlaceholderIcons.Footprint(IconKind.Sword);  // (1, 3)
/// </code>
/// </summary>
public static class PlaceholderIcons
{
    /// <summary>Texture pixels per inventory cell.</summary>
    public static int PixelsPerCell = 96;
    private static readonly Dictionary<IconKind, Texture> _cache = new();

    public static (int W, int H) Footprint(IconKind k) => k switch
    {
        IconKind.Sword or IconKind.Staff => (1, 3),
        IconKind.Axe or IconKind.Chest => (2, 3),
        IconKind.Shield or IconKind.Helm or IconKind.Boots or IconKind.Gloves => (2, 2),
        _ => (1, 1),
    };

    public static Texture Get(IconKind k)
    {
        if (_cache.TryGetValue(k, out var t))
            return t;
        var (fw, fh) = Footprint(k);
        var c = new IconCanvas(fw * PixelsPerCell, fh * PixelsPerCell, 64 * Math.Min(fw, fh));
        Draw(c, k);
        t = c.ToTexture("__icon_" + k);
        _cache[k] = t;
        return t;
    }

    // ── palette ──
    private static Color H(string hex) => UiColor.Parse(hex);
    private static readonly Color Ink = new(14, 10, 8, 235);
    private static Paint Steel => Paint.Linear(90, H("#6f7782"), H("#e6ecf2"), H("#7d8692"), 0.45f);
    private static Paint SteelV => Paint.Linear(180, H("#e9eef4"), H("#8a939f"), H("#4a525c"), 0.5f);
    private static Paint Gold => Paint.Linear(160, H("#fff0b0"), H("#d9a640"), H("#7a5214"), 0.5f);
    private static Paint Leather => Paint.Linear(90, H("#3d2416"), H("#7a4a2c"), H("#3d2416"), 0.5f);
    private static Paint Wood => Paint.Linear(90, H("#4a2e18"), H("#8f5f34"), H("#4a2e18"), 0.5f);

    private static void Shape(IconCanvas c, Paint fill, float outline, params (float, float)[] pts)
    {
        c.PolygonOutline(outline, Paint.Solid(Ink), pts);
        c.Polygon(fill, pts);
    }

    private static void Draw(IconCanvas c, IconKind k)
    {
        switch (k)
        {
            case IconKind.Sword:
                c.Glow(32, 70, 40, H("#9fc7ff30"));
                Shape(c, Steel, 4, (32, 6), (40, 22), (40, 128), (24, 128), (24, 22));
                c.Line(32, 20, 32, 122, 2.5f, Paint.Solid(H("#55606c")));
                c.Line(35, 24, 35, 120, 1.2f, Paint.Solid(H("#ffffff90")));
                c.Rect(8, 126, 48, 11, Paint.Solid(Ink), 5);
                c.Rect(10, 128, 44, 7, Gold, 3.5f);
                c.Circle(10, 131.5f, 5, Gold);
                c.Circle(54, 131.5f, 5, Gold);
                c.Rect(26, 136, 12, 38, Paint.Solid(Ink), 3);
                c.Rect(28, 137, 8, 36, Leather, 2);
                for (int i = 0; i < 6; i++)
                    c.Line(28, 141 + i * 6, 36, 138 + i * 6, 1.5f, Paint.Solid(H("#2a170c")));
                c.Circle(32, 180, 8, Paint.Solid(Ink));
                c.Circle(32, 180, 6.5f, Gold);
                c.Circle(32, 180, 3, Paint.Radial(H("#ff8a8a"), H("#8a0f0f")));
                break;

            case IconKind.Axe:
                c.Rect(57, 18, 14, 172, Paint.Solid(Ink), 6);
                c.Rect(59, 20, 10, 168, Wood, 5);
                for (int i = 0; i < 5; i++)
                    c.Line(59, 140 + i * 8, 69, 136 + i * 8, 1.5f, Paint.Solid(H("#2a170c")));
                Shape(c, SteelV, 4, (58, 28), (24, 12), (8, 40), (10, 74), (24, 98), (58, 80));
                Shape(c, SteelV, 4, (70, 28), (104, 12), (120, 40), (118, 74), (104, 98), (70, 80));
                c.Line(14, 42, 20, 86, 2, Paint.Solid(H("#ffffffa0")));
                c.Line(114, 42, 108, 86, 2, Paint.Solid(H("#ffffffa0")));
                c.Rect(52, 26, 24, 58, Gold, 4);
                c.Circle(64, 55, 6, Paint.Radial(H("#c6ff9a"), H("#1f6e14")));
                break;

            case IconKind.Staff:
                c.Glow(32, 30, 34, H("#c070ff70"));
                c.Line(32, 50, 30, 186, 9, Paint.Solid(Ink));
                c.Line(32, 50, 30, 186, 6, Wood);
                c.Line(22, 18, 30, 52, 5, Paint.Solid(Ink));
                c.Line(42, 18, 34, 52, 5, Paint.Solid(Ink));
                c.Line(22, 18, 30, 52, 3, Gold);
                c.Line(42, 18, 34, 52, 3, Gold);
                c.Circle(32, 30, 12, Paint.Solid(Ink));
                c.Circle(32, 30, 10.5f, Paint.Radial(H("#ffffff"), H("#c070ff"), H("#3a0a6a"), 0.35f));
                c.Rect(26, 56, 12, 8, Gold, 3);
                break;

            case IconKind.Shield:
                {
                    var pts = new (float, float)[] { (14, 12), (114, 12), (114, 58), (106, 86), (88, 106), (64, 120), (40, 106), (22, 86), (14, 58) };
                    c.PolygonOutline(6, Paint.Solid(Ink), pts);
                    c.Polygon(Gold, pts);
                    var inner = new (float, float)[] { (22, 20), (106, 20), (106, 58), (99, 82), (84, 99), (64, 111), (44, 99), (29, 82), (22, 58) };
                    c.Polygon(Paint.Linear(180, H("#9a1c1c"), H("#4a0808")), inner);
                    c.Polygon(Paint.Linear(180, H("#1e3c8a"), H("#0a1840")), (64, 20), (106, 20), (106, 58), (99, 82), (84, 99), (64, 111));
                    Shape(c, Gold, 3, (64, 34), (78, 60), (64, 88), (50, 60));
                    c.Circle(64, 60, 5, Paint.Radial(H("#ffffff"), H("#d9a640")));
                    break;
                }

            case IconKind.Helm:
                c.Ellipse(64, 62, 44, 48, Paint.Solid(Ink));
                c.Ellipse(64, 62, 41, 45, SteelV);
                c.Rect(20, 60, 88, 52, Paint.Solid(Ink), 12);
                c.Rect(23, 60, 82, 49, SteelV, 10);
                c.Rect(26, 64, 76, 9, Paint.Solid(H("#120c0a")), 3);
                c.Rect(60, 64, 8, 36, Paint.Solid(H("#59616c")), 2);
                c.Rect(61, 18, 6, 44, Gold, 3);
                c.Line(30, 30, 44, 22, 3, Paint.Solid(H("#ffffff80")));
                for (int i = 0; i < 4; i++)
                    c.Circle(32 + i * 21, 102, 2.5f, Gold);
                break;

            case IconKind.Chest:
                {
                    var pts = new (float, float)[] { (36, 28), (92, 28), (112, 50), (104, 100), (96, 170), (32, 170), (24, 100), (16, 50) };
                    c.PolygonOutline(6, Paint.Solid(Ink), pts);
                    c.Polygon(SteelV, pts);
                    c.Circle(26, 46, 18, Paint.Solid(Ink));
                    c.Circle(102, 46, 18, Paint.Solid(Ink));
                    c.Circle(26, 46, 15.5f, Gold);
                    c.Circle(102, 46, 15.5f, Gold);
                    c.Polygon(Paint.Linear(180, H("#7a1414"), H("#3a0606")), (52, 30), (76, 30), (64, 52));
                    c.Line(64, 56, 64, 128, 3, Paint.Solid(H("#59616c")));
                    c.Rect(28, 128, 72, 14, Paint.Solid(Ink), 4);
                    c.Rect(30, 130, 68, 10, Leather, 3);
                    c.Rect(58, 128, 12, 14, Gold, 2);
                    c.Line(40, 64, 50, 110, 2, Paint.Solid(H("#ffffff70")));
                    break;
                }

            case IconKind.Boots:
                Shape(c, Leather, 5, (30, 14), (66, 14), (66, 82), (100, 92), (108, 112), (30, 112));
                c.Rect(26, 12, 44, 14, Gold, 4);
                c.Rect(30, 104, 80, 10, Paint.Solid(H("#1c110a")), 3);
                c.Line(36, 34, 60, 34, 2, Paint.Solid(H("#2a170c")));
                c.Line(36, 46, 60, 46, 2, Paint.Solid(H("#2a170c")));
                break;

            case IconKind.Gloves:
                Shape(c, Leather, 5, (34, 54), (40, 16), (52, 16), (54, 44), (60, 12), (72, 12), (72, 44), (78, 16), (90, 18), (88, 54), (104, 44), (110, 52), (92, 84), (86, 112), (40, 112));
                c.Rect(36, 98, 54, 16, Gold, 4);
                break;

            case IconKind.Ring:
                c.Glow(32, 30, 26, H("#ff606040"));
                c.Ring(32, 38, 15, 9, Paint.Solid(Ink));
                c.Ring(32, 38, 15, 6, Gold);
                c.Circle(32, 20, 10, Paint.Solid(Ink));
                c.Circle(32, 20, 8, Paint.Radial(H("#ffb0b0"), H("#d01818"), H("#500404"), 0.5f, 0.4f, 0.35f));
                c.Circle(29, 17, 2.2f, Paint.Solid(H("#ffffffd0")));
                break;

            case IconKind.Amulet:
                c.Ring(32, 20, 16, 3, Paint.Solid(H("#b08a40")));
                c.Polygon(Paint.Solid(Ink), (32, 26), (48, 42), (32, 62), (16, 42));
                c.Polygon(Gold, (32, 29), (45, 42), (32, 58), (19, 42));
                c.Circle(32, 42, 7, Paint.Radial(H("#b0ffd0"), H("#10a050"), H("#023018"), 0.5f));
                c.Circle(30, 40, 1.8f, Paint.Solid(H("#ffffffd0")));
                break;

            case IconKind.PotionRed:
                Potion(c, H("#ff4a3a"), H("#7a0808"));
                break;
            case IconKind.PotionBlue:
                Potion(c, H("#4aa0ff"), H("#0a2a7a"));
                break;
            case IconKind.PotionGreen:
                Potion(c, H("#7aff5a"), H("#0f5a10"));
                break;

            case IconKind.Scroll:
                c.Rect(12, 14, 40, 36, Paint.Solid(Ink), 3);
                c.Rect(14, 16, 36, 32, Paint.Linear(180, H("#f2e2b8"), H("#c9ab72")), 2);
                c.Rect(8, 10, 48, 9, Paint.Solid(Ink), 4.5f);
                c.Rect(10, 11, 44, 7, Paint.Linear(180, H("#e8d4a0"), H("#9a7a44")), 3.5f);
                c.Rect(8, 45, 48, 9, Paint.Solid(Ink), 4.5f);
                c.Rect(10, 46, 44, 7, Paint.Linear(180, H("#e8d4a0"), H("#9a7a44")), 3.5f);
                for (int i = 0; i < 3; i++)
                    c.Line(20, 25 + i * 6, 44 - i * 5, 25 + i * 6, 1.5f, Paint.Solid(H("#6a4a2a90")));
                c.Circle(44, 44, 6, Paint.Radial(H("#ff6a5a"), H("#7a0a0a")));
                break;

            case IconKind.Gem:
                c.Glow(32, 34, 28, H("#40c0ff50"));
                Shape(c, Paint.Solid(H("#1a6ad0")), 3, (20, 14), (44, 14), (56, 28), (32, 58), (8, 28));
                c.Polygon(Paint.Solid(H("#6ac8ff")), (20, 14), (44, 14), (38, 28), (26, 28));
                c.Polygon(Paint.Solid(H("#2a90f0")), (8, 28), (26, 28), (32, 58));
                c.Polygon(Paint.Solid(H("#0c3e90")), (56, 28), (38, 28), (32, 58));
                c.Polygon(Paint.Solid(H("#3aa8ff")), (26, 28), (38, 28), (32, 58));
                c.Line(22, 18, 30, 18, 2, Paint.Solid(H("#ffffffc0")));
                break;

            case IconKind.Coins:
                for (int i = 0; i < 4; i++)
                {
                    float y = 50 - i * 7;
                    c.Ellipse(26, y, 15, 7, Paint.Solid(Ink));
                    c.Ellipse(26, y, 13.5f, 5.8f, Gold);
                }
                c.Ellipse(42, 46, 15, 15, Paint.Solid(Ink));
                c.Ellipse(42, 46, 13, 13, Gold);
                c.Ellipse(42, 46, 8, 8, Paint.Solid(H("#b88a2a")));
                c.Ellipse(39, 43, 3, 3, Paint.Solid(H("#fff4c0c0")));
                break;

            case IconKind.Key:
                c.Ring(20, 22, 10, 7, Paint.Solid(Ink));
                c.Ring(20, 22, 10, 4.5f, Gold);
                c.Line(27, 29, 52, 54, 7, Paint.Solid(Ink));
                c.Line(27, 29, 52, 54, 4.5f, Gold);
                c.Line(44, 46, 38, 52, 5, Gold);
                c.Line(50, 52, 44, 58, 5, Gold);
                break;

            case IconKind.Skull:
                c.Ellipse(32, 28, 20, 19, Paint.Solid(Ink));
                c.Ellipse(32, 28, 18, 17, Paint.Linear(180, H("#f4ecd8"), H("#a89878")));
                c.Rect(20, 36, 24, 18, Paint.Solid(Ink), 5);
                c.Rect(22, 36, 20, 16, Paint.Linear(180, H("#e6dcc4"), H("#9a8a6a")), 4);
                c.Ellipse(25, 30, 5.5f, 6, Paint.Solid(H("#1a0e08")));
                c.Ellipse(39, 30, 5.5f, 6, Paint.Solid(H("#1a0e08")));
                c.Polygon(Paint.Solid(H("#1a0e08")), (32, 36), (35, 42), (29, 42));
                for (int i = 0; i < 4; i++)
                    c.Line(25 + i * 5, 46, 25 + i * 5, 52, 1.5f, Paint.Solid(H("#3a2a1a")));
                break;

            case IconKind.Bread:
                c.Ellipse(32, 36, 26, 17, Paint.Solid(Ink));
                c.Ellipse(32, 36, 24, 15, Paint.Linear(180, H("#e0a050"), H("#7a4214")));
                for (int i = 0; i < 3; i++)
                    c.Line(20 + i * 10, 28, 26 + i * 10, 42, 2.5f, Paint.Solid(H("#f6d090")));
                break;

            // ── skills ──
            case IconKind.Fireball:
                Bg(c, H("#5a1004"), H("#120302"));
                c.Glow(30, 36, 34, H("#ff7a1890"));
                Drop(c, 30, 38, 16, Paint.Linear(0, H("#ffde6a"), H("#ff5a10"), H("#9a1004"), 0.5f), tilt: 8);
                Drop(c, 30, 40, 8, Paint.Solid(H("#fff8d0")), tilt: 6);
                break;
            case IconKind.Frost:
                Bg(c, H("#0c2a5a"), H("#030a18"));
                c.Glow(32, 32, 30, H("#7ad0ff80"));
                for (int i = 0; i < 3; i++)
                {
                    float a = i * MathF.PI / 3;
                    float dx = MathF.Cos(a) * 22, dy = MathF.Sin(a) * 22;
                    c.Line(32 - dx, 32 - dy, 32 + dx, 32 + dy, 4, Paint.Solid(H("#e8f8ff")));
                    for (int s = -1; s <= 1; s += 2)
                    {
                        float bx = 32 + dx * 0.6f * s, by = 32 + dy * 0.6f * s;
                        float na = a + MathF.PI / 2;
                        c.Line(bx, by, bx + (MathF.Cos(na) - MathF.Cos(a) * s) * 6, by + (MathF.Sin(na) - MathF.Sin(a) * s) * 6, 2.5f, Paint.Solid(H("#bfeaff")));
                        c.Line(bx, by, bx + (-MathF.Cos(na) - MathF.Cos(a) * s) * 6, by + (-MathF.Sin(na) - MathF.Sin(a) * s) * 6, 2.5f, Paint.Solid(H("#bfeaff")));
                    }
                }
                c.Circle(32, 32, 5, Paint.Solid(H("#ffffff")));
                break;
            case IconKind.Heal:
                Bg(c, H("#0e4a1a"), H("#031006"));
                c.Glow(32, 32, 30, H("#7aff8a80"));
                c.Rect(26, 12, 12, 40, Paint.Solid(Ink), 3);
                c.Rect(12, 26, 40, 12, Paint.Solid(Ink), 3);
                c.Rect(27.5f, 13.5f, 9, 37, Paint.Linear(180, H("#e6ffe0"), H("#5ad46a")), 2);
                c.Rect(13.5f, 27.5f, 37, 9, Paint.Linear(180, H("#e6ffe0"), H("#5ad46a")), 2);
                break;
            case IconKind.Lightning:
                Bg(c, H("#2a1a5a"), H("#080414"));
                c.Glow(32, 32, 30, H("#b090ff80"));
                Shape(c, Paint.Linear(180, H("#ffffff"), H("#ffe680"), H("#ffb020"), 0.5f), 3, (38, 6), (18, 36), (30, 36), (24, 58), (46, 26), (34, 26));
                break;
            case IconKind.Dash:
                Bg(c, H("#0a4a4a"), H("#021212"));
                for (int i = 0; i < 3; i++)
                {
                    c.Line(10 + i * 4, 18 + i * 14, 40 + i * 6, 18 + i * 14, 4, Paint.Linear(90, H("#7affff00"), H("#d0ffff")));
                }
                Shape(c, Paint.Solid(H("#e8ffff")), 3, (40, 14), (56, 32), (40, 50), (44, 32));
                break;
            case IconKind.Bash:
                Bg(c, H("#4a2a10"), H("#140a04"));
                for (int i = 0; i < 8; i++)
                {
                    float a = i * MathF.PI / 4;
                    c.Line(32 + MathF.Cos(a) * 18, 32 + MathF.Sin(a) * 18, 32 + MathF.Cos(a) * 28, 32 + MathF.Sin(a) * 28, 3, Paint.Solid(H("#ffd88a")));
                }
                Shape(c, Gold, 3, (18, 18), (46, 18), (46, 34), (32, 50), (18, 34));
                c.Polygon(Paint.Linear(180, H("#9a1c1c"), H("#4a0808")), (22, 22), (42, 22), (42, 33), (32, 44), (22, 33));
                break;

            // ── status ──
            case IconKind.Poison:
                Bg(c, H("#1e4a0a"), H("#061202"));
                Drop(c, 32, 38, 15, Paint.Linear(180, H("#c8ff7a"), H("#3aa010")), tilt: 0);
                c.Circle(20, 18, 4, Paint.Solid(H("#9aff6a")));
                c.Circle(46, 14, 3, Paint.Solid(H("#9aff6a")));
                c.Circle(28, 36, 3, Paint.Solid(H("#ffffffb0")));
                break;
            case IconKind.Bleed:
                Bg(c, H("#4a0606"), H("#120202"));
                Drop(c, 32, 38, 15, Paint.Linear(180, H("#ff6a5a"), H("#8a0606")), tilt: 0);
                c.Circle(28, 36, 3, Paint.Solid(H("#ffffffa0")));
                break;
            case IconKind.Haste:
                Bg(c, H("#4a3a06"), H("#141002"));
                for (int i = 0; i < 2; i++)
                    Shape(c, Paint.Solid(H("#ffe06a")), 3, (14 + i * 18, 14), (30 + i * 18, 32), (14 + i * 18, 50), (20 + i * 18, 32));
                break;
            case IconKind.Regen:
                Bg(c, H("#0a3a2a"), H("#021008"));
                c.Ring(32, 32, 18, 4, Paint.Solid(H("#6affb0")));
                c.Rect(28, 20, 8, 24, Paint.Solid(H("#d0ffe0")), 2);
                c.Rect(20, 28, 24, 8, Paint.Solid(H("#d0ffe0")), 2);
                break;
            case IconKind.Burning:
                Bg(c, H("#4a1404"), H("#140402"));
                Drop(c, 32, 40, 14, Paint.Linear(0, H("#ffe07a"), H("#ff6a10"), H("#9a1004"), 0.5f), tilt: -4);
                break;
        }
    }

    private static void Bg(IconCanvas c, Color inner, Color outer)
        => c.Rect(0, 0, c.DesignW, c.DesignH, Paint.Radial(inner, outer, 0.5f, 0.45f, 0.75f, 0.75f));

    private static void Potion(IconCanvas c, Color liquidTop, Color liquidBottom)
    {
        c.Glow(32, 42, 26, UiColor.WithAlpha(liquidTop, 70));
        c.Rect(25, 8, 14, 10, Paint.Solid(Ink), 3);
        c.Rect(26.5f, 9.5f, 11, 7, Paint.Linear(180, H("#c8945a"), H("#6a4420")), 2);
        c.Rect(26, 16, 12, 14, Paint.Solid(Ink), 2);
        c.Rect(27.5f, 17, 9, 13, Paint.Solid(H("#c8d8e0a0")), 2);
        c.Circle(32, 42, 20, Paint.Solid(Ink));
        c.Circle(32, 42, 18, Paint.Solid(H("#c8d8e050")));
        c.Ellipse(32, 46, 16, 13, Paint.Linear(180, liquidTop, liquidBottom));
        c.Ellipse(32, 35, 15.5f, 3, Paint.Solid(UiColor.Shade(liquidTop, 0.4f)));
        c.Ellipse(24, 36, 3.5f, 6, Paint.Solid(H("#ffffffb0")));
    }

    /// <summary>Teardrop (flame / liquid drop) centred on its round part.</summary>
    private static void Drop(IconCanvas c, float cx, float cy, float r, Paint p, float tilt)
    {
        c.Polygon(Paint.Solid(Ink), (cx - r - 1.5f, cy), (cx + tilt, cy - r * 2.3f), (cx + r + 1.5f, cy));
        c.Circle(cx, cy, r + 1.5f, Paint.Solid(Ink));
        c.Polygon(p, (cx - r, cy), (cx + tilt, cy - r * 2.1f), (cx + r, cy));
        c.Circle(cx, cy, r, p);
    }
}
