using System.Runtime.CompilerServices;

namespace BdvEngine.Terminal;

/// <summary>Cell attributes (SGR + layout bits) — the low 16 bits of <see cref="Cell.Flags"/>; the high 16 bits hold the
/// OSC 8 hyperlink id.</summary>
[Flags]
public enum CellAttr : uint
{
    None = 0,
    Bold = 1 << 0,
    Dim = 1 << 1,
    Italic = 1 << 2,
    /// <summary>Underline style: 3 bits (<see cref="UnderlineStyle"/>) at bit 3.</summary>
    UnderlineMask = 7 << 3,
    Blink = 1 << 6,
    Inverse = 1 << 7,
    Invisible = 1 << 8,
    Strike = 1 << 9,
    Overline = 1 << 10,
    /// <summary>The first cell of a wide (2-column) character.</summary>
    Wide = 1 << 11,
    /// <summary>The second cell of a wide character (holds no character of its own).</summary>
    WideCont = 1 << 12,
    /// <summary>DECSCA protected (selective erase skips it).</summary>
    Protected = 1 << 13,
    /// <summary>Written by the program (a blank that was never written reads as nothing when copying).</summary>
    Written = 1 << 14,
}

/// <summary>SGR 4 / 4:n underline styles.</summary>
public enum UnderlineStyle
{
    None = 0, Single = 1, Double = 2, Curly = 3, Dotted = 4, Dashed = 5
}

/// <summary>One screen cell (20 bytes): the character, colours and attributes.</summary>
public struct Cell
{
    /// <summary>The Unicode scalar (0 = empty), or <see cref="TermColor.ClusterBase"/> + id of a grapheme cluster
    /// (base + combining marks / ZWJ sequence: <see cref="TerminalEmulator.ClusterText"/>).</summary>
    public int Ch;
    /// <summary>Foreground / background / underline colour (<see cref="TermColor"/> encoding; 0 = default).</summary>
    public uint Fg, Bg, Ul;
    /// <summary><see cref="CellAttr"/> bits (low 16) | hyperlink id &lt;&lt; 16.</summary>
    public uint Flags;

    public readonly CellAttr Attr => (CellAttr)(Flags & 0xFFFF);
    public readonly int LinkId => (int)(Flags >> 16);
    public readonly UnderlineStyle Underline => (UnderlineStyle)((Flags >> 3) & 7);
    public readonly bool IsWide => (Flags & (uint)CellAttr.Wide) != 0;
    public readonly bool IsWideCont => (Flags & (uint)CellAttr.WideCont) != 0;
    public readonly bool IsBlank => Ch == 0 || Ch == ' ';
    public override readonly string ToString() => Ch == 0 ? "·" : Ch >= TermColor.ClusterBase ? "⟨cluster⟩" : char.ConvertFromUtf32(Ch);
}

/// <summary>Colour encoding of <see cref="Cell.Fg"/> / <see cref="Cell.Bg"/> / <see cref="Cell.Ul"/>: 0 = the theme's
/// default, <c>Palette | i</c> = palette entry 0–255, <c>Rgb | 0xRRGGBB</c> = true colour.</summary>
public static class TermColor
{
    public const uint Default = 0;
    public const uint Palette = 1u << 24;
    public const uint Rgb = 2u << 24;
    public const uint KindMask = 3u << 24;
    /// <summary><see cref="Cell.Ch"/> values from here on name grapheme clusters.</summary>
    public const int ClusterBase = 0x200000;

    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static uint Indexed(int i) => Palette | (uint)(i & 0xFF);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static uint FromRgb(int r, int g, int b) => Rgb | (uint)((r & 0xFF) << 16 | (g & 0xFF) << 8 | (b & 0xFF));
    public static bool IsDefault(uint c) => (c & KindMask) == 0;
    public static bool IsPalette(uint c) => (c & KindMask) == Palette;
    public static bool IsRgb(uint c) => (c & KindMask) == Rgb;
    public static int Index(uint c) => (int)(c & 0xFF);
}

/// <summary>A row of cells. <see cref="Wrapped"/>: the line continues on the next one (autowrap), so copying and reflow
/// join them.</summary>
public sealed class TermLine
{
    public Cell[] Cells;
    /// <summary>The text overflowed into the next line (soft wrap).</summary>
    public bool Wrapped;
    /// <summary>DECDWL / DECDHL (0 = single width) — kept, drawn single.</summary>
    public byte LineAttr;
    /// <summary>Stamp of the last change (<see cref="TerminalEmulator"/>'s counter): renderers redraw rows whose stamp moved.</summary>
    public long Version;

    public TermLine(int cols)
    {
        Cells = new Cell[cols];
    }

    public int Length => Cells.Length;

    /// <summary>Clear to blanks with the given background (erase colour).</summary>
    public void Clear(uint bg = 0)
    {
        if (bg == 0)
            Array.Clear(Cells);
        else
        {
            var c = new Cell { Bg = bg };
            Cells.AsSpan().Fill(c);
        }
        Wrapped = false;
        LineAttr = 0;
    }

    /// <summary>Columns up to the last non-blank cell (trailing blanks with the default background don't count).</summary>
    public int TrimmedLength
    {
        get
        {
            for (int i = Cells.Length - 1; i >= 0; i--)
                if (!(Cells[i].Ch == 0 || (Cells[i].Ch == ' ' && Cells[i].Bg == 0)) || Cells[i].IsWideCont)
                    return i + 1;
            return 0;
        }
    }

    /// <summary>Resize keeping the content (blank fill).</summary>
    public void Resize(int cols)
    {
        if (cols == Cells.Length)
            return;
        var old = Cells;
        Cells = new Cell[cols];
        Array.Copy(old, Cells, Math.Min(cols, old.Length));
        // a wide character cut in half at the new edge becomes a blank
        if (cols < old.Length && cols > 0 && Cells[cols - 1].IsWide)
            Cells[cols - 1] = default;
    }
}
