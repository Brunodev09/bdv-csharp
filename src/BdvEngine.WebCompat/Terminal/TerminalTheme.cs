namespace BdvEngine.Terminal;

/// <summary>Colours of a terminal: the 16-colour palette (the 256-colour cube and greys are derived), default foreground /
/// background, cursor, selection. All colours 0xRRGGBB; <see cref="BackgroundAlpha"/> lets a window show through.</summary>
public sealed record TerminalTheme
{
    public int Foreground { get; init; } = 0xE6E6E6;
    public int Background { get; init; } = 0x101114;
    /// <summary>Opacity of the default background (1 = opaque). Cells with an explicit background are always opaque.</summary>
    public float BackgroundAlpha { get; init; } = 1f;
    public int Cursor { get; init; } = 0xE6E6E6;
    /// <summary>Text under a block cursor (default: the background).</summary>
    public int? CursorText
    {
        get; init;
    }
    public int SelectionBackground { get; init; } = 0x3A5F9E;
    /// <summary>Text colour of selected cells (null: unchanged).</summary>
    public int? SelectionForeground
    {
        get; init;
    }
    /// <summary>The 16 ANSI colours (black, red, green, yellow, blue, magenta, cyan, white, then the bright ones).</summary>
    public int[] Ansi { get; init; } = Tango;
    /// <summary>Bold text in colours 0–7 uses the bright colour 8–15 (xterm's boldColors; off by default like most modern terminals).</summary>
    public bool BoldIsBright
    {
        get; init;
    }

    /// <summary>GNOME / xfce4-terminal's Tango palette (xterm.js's default).</summary>
    public static readonly int[] Tango =
    [
        0x2E3436, 0xCC0000, 0x4E9A06, 0xC4A000, 0x3465A4, 0x75507B, 0x06989A, 0xD3D7CF,
        0x555753, 0xEF2929, 0x8AE234, 0xFCE94F, 0x729FCF, 0xAD7FA8, 0x34E2E2, 0xEEEEEC,
    ];
    /// <summary>xterm's own defaults.</summary>
    public static readonly int[] XTerm =
    [
        0x000000, 0xCD0000, 0x00CD00, 0xCDCD00, 0x0000EE, 0xCD00CD, 0x00CDCD, 0xE5E5E5,
        0x7F7F7F, 0xFF0000, 0x00FF00, 0xFFFF00, 0x5C5CFF, 0xFF00FF, 0x00FFFF, 0xFFFFFF,
    ];

    public static readonly TerminalTheme Default = new();
    /// <summary>White background, Tango colours (a light desktop theme).</summary>
    public static readonly TerminalTheme Light = new() { Foreground = 0x2E3436, Background = 0xFFFFFF, Cursor = 0x2E3436, SelectionBackground = 0xB5D5FF };

    private int[]? _p256;

    /// <summary>Palette entry 0–255: the theme's 16, the 6×6×6 cube (levels 0, 95, 135, 175, 215, 255) and 24 greys.</summary>
    public int PaletteColor(int i)
    {
        if ((uint)i < 16)
            return Ansi[i];
        _p256 ??= Build256();
        return _p256[i & 255];
    }

    private static int[] Build256()
    {
        var t = new int[256];
        int[] lv = [0, 95, 135, 175, 215, 255];
        for (int i = 16; i < 232; i++)
        {
            int n = i - 16;
            t[i] = lv[n / 36] << 16 | lv[n / 6 % 6] << 8 | lv[n % 6];
        }
        for (int i = 232; i < 256; i++)
        {
            int g = 8 + 10 * (i - 232);
            t[i] = g << 16 | g << 8 | g;
        }
        return t;
    }

    /// <summary>"#rrggbb" of a colour.</summary>
    public static string Css(int c) => $"#{c & 0xFFFFFF:x6}";
    /// <summary>Parse "#rgb" / "#rrggbb".</summary>
    public static int Hex(string s) => TerminalEmulator.ParseColor(s) ?? 0;
}
