using System.Globalization;
using System.Runtime.CompilerServices;

namespace BdvEngine.Terminal;

/// <summary>Column widths of characters (wcwidth, Unicode 15): 2 for East Asian Wide / Fullwidth and emoji presentation,
/// 0 for combining marks, format characters and the zero-width joiner / variation selectors, 1 otherwise. What
/// <c>string-width</c> (Ink, Claude Code) and the C library's wcwidth agree on, so a program's idea of where the cursor is
/// matches the screen.</summary>
public static class TermUnicode
{
    // East Asian Wide (W) + Fullwidth (F) and Emoji_Presentation=Yes, Unicode 15 (the wcwidth package's WIDE_EASTASIAN table)
    private static readonly int[] Wide =
    [
        0x1100, 0x115F, 0x231A, 0x231B, 0x2329, 0x232A, 0x23E9, 0x23EC, 0x23F0, 0x23F0, 0x23F3, 0x23F3, 0x25FD, 0x25FE,
        0x2614, 0x2615, 0x2648, 0x2653, 0x267F, 0x267F, 0x2693, 0x2693, 0x26A1, 0x26A1, 0x26AA, 0x26AB, 0x26BD, 0x26BE,
        0x26C4, 0x26C5, 0x26CE, 0x26CE, 0x26D4, 0x26D4, 0x26EA, 0x26EA, 0x26F2, 0x26F3, 0x26F5, 0x26F5, 0x26FA, 0x26FA,
        0x26FD, 0x26FD, 0x2705, 0x2705, 0x270A, 0x270B, 0x2728, 0x2728, 0x274C, 0x274C, 0x274E, 0x274E, 0x2753, 0x2755,
        0x2757, 0x2757, 0x2795, 0x2797, 0x27B0, 0x27B0, 0x27BF, 0x27BF, 0x2B1B, 0x2B1C, 0x2B50, 0x2B50, 0x2B55, 0x2B55,
        0x2E80, 0x2E99, 0x2E9B, 0x2EF3, 0x2F00, 0x2FD5, 0x2FF0, 0x2FFB, 0x3000, 0x303E, 0x3041, 0x3096, 0x3099, 0x30FF,
        0x3105, 0x312F, 0x3131, 0x318E, 0x3190, 0x31E3, 0x31F0, 0x321E, 0x3220, 0x3247, 0x3250, 0x4DBF, 0x4E00, 0xA48C,
        0xA490, 0xA4C6, 0xA960, 0xA97C, 0xAC00, 0xD7A3, 0xF900, 0xFAFF, 0xFE10, 0xFE19, 0xFE30, 0xFE52, 0xFE54, 0xFE66,
        0xFE68, 0xFE6B, 0xFF01, 0xFF60, 0xFFE0, 0xFFE6,
        0x16FE0, 0x16FE4, 0x16FF0, 0x16FF1, 0x17000, 0x187F7, 0x18800, 0x18CD5, 0x18D00, 0x18D08, 0x1AFF0, 0x1AFF3,
        0x1AFF5, 0x1AFFB, 0x1AFFD, 0x1AFFE, 0x1B000, 0x1B122, 0x1B132, 0x1B132, 0x1B150, 0x1B152, 0x1B155, 0x1B155,
        0x1B164, 0x1B167, 0x1B170, 0x1B2FB, 0x1F004, 0x1F004, 0x1F0CF, 0x1F0CF, 0x1F18E, 0x1F18E, 0x1F191, 0x1F19A,
        0x1F200, 0x1F202, 0x1F210, 0x1F23B, 0x1F240, 0x1F248, 0x1F250, 0x1F251, 0x1F260, 0x1F265, 0x1F300, 0x1F320,
        0x1F32D, 0x1F335, 0x1F337, 0x1F37C, 0x1F37E, 0x1F393, 0x1F3A0, 0x1F3CA, 0x1F3CF, 0x1F3D3, 0x1F3E0, 0x1F3F0,
        0x1F3F4, 0x1F3F4, 0x1F3F8, 0x1F43E, 0x1F440, 0x1F440, 0x1F442, 0x1F4FC, 0x1F4FF, 0x1F53D, 0x1F54B, 0x1F54E,
        0x1F550, 0x1F567, 0x1F57A, 0x1F57A, 0x1F595, 0x1F596, 0x1F5A4, 0x1F5A4, 0x1F5FB, 0x1F64F, 0x1F680, 0x1F6C5,
        0x1F6CC, 0x1F6CC, 0x1F6D0, 0x1F6D2, 0x1F6D5, 0x1F6D7, 0x1F6DC, 0x1F6DF, 0x1F6EB, 0x1F6EC, 0x1F6F4, 0x1F6FC,
        0x1F7E0, 0x1F7EB, 0x1F7F0, 0x1F7F0, 0x1F90C, 0x1F93A, 0x1F93C, 0x1F945, 0x1F947, 0x1F9FF, 0x1FA70, 0x1FA7C,
        0x1FA80, 0x1FA88, 0x1FA90, 0x1FABD, 0x1FABF, 0x1FAC5, 0x1FACE, 0x1FADB, 0x1FAE0, 0x1FAE8, 0x1FAF0, 0x1FAF8,
        0x20000, 0x2FFFD, 0x30000, 0x3FFFD,
    ];

    private static readonly byte[] _bmp = BuildBmp();

    private static byte[] BuildBmp()
    {
        var t = new byte[0x10000];
        for (int c = 0; c < 0x10000; c++)
            t[c] = (byte)Compute(c);
        return t;
    }

    /// <summary>Columns <paramref name="cp"/> takes: 0, 1 or 2 (controls: 0).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Width(int cp) => (uint)cp < 0x10000 ? _bmp[cp] : Compute(cp);

    private static int Compute(int cp)
    {
        if (cp < 0x20 || (cp >= 0x7F && cp < 0xA0))
            return 0;
        if (cp < 0x300)
            return 1;
        if (cp == 0x200B || cp == 0x200C || cp == 0x200D || cp == 0x2060 || cp == 0xFEFF)
            return 0;   // ZW space / (non-)joiner / word joiner / BOM
        if ((cp >= 0xFE00 && cp <= 0xFE0F) || (cp >= 0xE0100 && cp <= 0xE01EF))
            return 0;               // variation selectors
        if (cp >= 0x1160 && cp <= 0x11FF)
            return 0;                                                       // Hangul medial vowels / final consonants
        if (cp >= 0xD800 && cp <= 0xDFFF)
            return 1;
        var cat = CharUnicodeInfo.GetUnicodeCategory(cp);
        if (cat is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark)
            return 0;
        if (cat == UnicodeCategory.Format && cp != 0x00AD && !(cp >= 0x0600 && cp <= 0x0605) && cp != 0x06DD && cp != 0x070F && cp != 0x08E2 && cp != 0x110BD)
            return 0;
        int lo = 0, hi = Wide.Length / 2 - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            if (cp < Wide[mid * 2])
                hi = mid - 1;
            else if (cp > Wide[mid * 2 + 1])
                lo = mid + 1;
            else
                return 2;
        }
        return 1;
    }

    /// <summary>Skin-tone modifiers (they join the emoji before them).</summary>
    public static bool IsEmojiModifier(int cp) => cp >= 0x1F3FB && cp <= 0x1F3FF;
    /// <summary>Regional indicator letters (two make a flag).</summary>
    public static bool IsRegionalIndicator(int cp) => cp >= 0x1F1E6 && cp <= 0x1F1FF;

    /// <summary>Columns of a whole string as the terminal lays it out (clusters, VS16 widening).</summary>
    public static int StringWidth(string s)
    {
        int w = 0, prev = -1, prevW = 0;
        for (int i = 0; i < s.Length; i++)
        {
            int cp = s[i];
            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
                cp = char.ConvertToUtf32(s[i], s[++i]);
            if (prev == 0x200D)
            {
                prev = cp;
                continue;
            }                     // the joined part of a ZWJ sequence
            if (cp == 0xFE0F && prevW == 1 && prev >= 0)
            {
                w++;
                prevW = 2;
                prev = cp;
                continue;
            }
            if (IsEmojiModifier(cp) && prevW == 2)
            {
                prev = cp;
                continue;
            }
            int cw = Width(cp);
            w += cw;
            if (cw > 0)
                prevW = cw;
            prev = cp;
        }
        return w;
    }
}
