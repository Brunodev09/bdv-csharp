
namespace BdvEngine.Terminal;

// [lx-term] Box drawing (U+2500–257F), block elements (U+2580–259F) and a few Powerline shapes drawn to fill the cell
// exactly — font glyphs leave gaps between rows when the line height is taller than the font's box, and Claude Code's
// rounded frames (╭─╮│╰╯) and its block-element logo (▐▛███▜▌) must join seamlessly, as in kitty / WezTerm / xterm.js.
internal static class BoxDrawing
{
    // (up, right, down, left) weights for U+2500–257F: 0 none, 1 light, 2 heavy, 3 double; '-' = drawn specially
    private const string Arms =
        "0101" + "0202" + "1010" + "2020" + "----" + "----" + "----" + "----" + "----" + "----" + "----" + "----" +   // 2500–250B
        "0110" + "0210" + "0120" + "0220" + "0011" + "0012" + "0021" + "0022" + "1100" + "1200" + "2100" + "2200" +   // 250C–2517
        "1001" + "1002" + "2001" + "2002" + "1110" + "1210" + "2110" + "1120" + "2120" + "2210" + "1220" + "2220" +   // 2518–2523
        "1011" + "1012" + "2011" + "1021" + "2021" + "2012" + "1022" + "2022" + "0111" + "0112" + "0211" + "0212" +   // 2524–252F
        "0121" + "0122" + "0221" + "0222" + "1101" + "1102" + "1201" + "1202" + "2101" + "2102" + "2201" + "2202" +   // 2530–253B
        "1111" + "1112" + "1211" + "1212" + "2111" + "1121" + "2121" + "2112" + "2211" + "1122" + "1221" + "2212" +   // 253C–2547
        "1222" + "2122" + "2221" + "2222" + "----" + "----" + "----" + "----" + "0303" + "3030" + "0310" + "0130" +   // 2548–2553
        "0330" + "0013" + "0031" + "0033" + "1300" + "3100" + "3300" + "1003" + "3001" + "3003" + "1310" + "3130" +   // 2554–255F
        "3330" + "1013" + "3031" + "3033" + "0313" + "0131" + "0333" + "1303" + "3101" + "3303" + "1313" + "3131" +   // 2560–256B
        "3333" + "----" + "----" + "----" + "----" + "----" + "----" + "----" + "0001" + "1000" + "0100" + "0010" +   // 256C–2577
        "0002" + "2000" + "0200" + "0020" + "0201" + "1020" + "0102" + "2010";                                     // 2578–257F

    public static bool Handles(int cp) => (cp >= 0x2500 && cp <= 0x259F) || (cp >= 0xE0B0 && cp <= 0xE0B3);

    /// <summary>Draw <paramref name="cp"/> in white into the cell (x, y, w, h) of <paramref name="ctx"/> (already cleared).</summary>
    public static void Draw(Canvas2D ctx, int cp, double x, double y, double w, double h, double light)
    {
        ctx.fillStyle = "#fff";
        ctx.strokeStyle = "#fff";
        double heavy = Math.Max(light + 1, Math.Round(light * 2));
        if (cp >= 0x2580)
        {
            Blocks(ctx, cp, x, y, w, h);
            return;
        }
        int i = cp - 0x2500;
        string a = Arms.Substring(i * 4, 4);
        if (a[0] != '-')
        {
            Lines(ctx, a[0] - '0', a[1] - '0', a[2] - '0', a[3] - '0', x, y, w, h, light, heavy);
            return;
        }
        switch (cp)
        {
            case 0x2504 or 0x2505:
                Dashes(ctx, true, 3, x, y, w, h, cp == 0x2505 ? heavy : light);
                break;
            case 0x2506 or 0x2507:
                Dashes(ctx, false, 3, x, y, w, h, cp == 0x2507 ? heavy : light);
                break;
            case 0x2508 or 0x2509:
                Dashes(ctx, true, 4, x, y, w, h, cp == 0x2509 ? heavy : light);
                break;
            case 0x250A or 0x250B:
                Dashes(ctx, false, 4, x, y, w, h, cp == 0x250B ? heavy : light);
                break;
            case 0x254C or 0x254D:
                Dashes(ctx, true, 2, x, y, w, h, cp == 0x254D ? heavy : light);
                break;
            case 0x254E or 0x254F:
                Dashes(ctx, false, 2, x, y, w, h, cp == 0x254F ? heavy : light);
                break;
            case >= 0x256D and <= 0x2570:
                Arc(ctx, cp, x, y, w, h, light);
                break;
            case 0x2571 or 0x2572 or 0x2573:
                ctx.lineWidth = light;
                ctx.lineCap = "butt";
                ctx.beginPath();
                if (cp != 0x2572)
                {
                    ctx.moveTo(x + w, y);
                    ctx.lineTo(x, y + h);
                }
                if (cp != 0x2571)
                {
                    ctx.moveTo(x, y);
                    ctx.lineTo(x + w, y + h);
                }
                ctx.stroke();
                break;
        }
    }

    private static double Snap(double center, double t) => Math.Floor(center - t / 2);

    private static void Lines(Canvas2D ctx, int up, int right, int down, int left, double x, double y, double w, double h, double light, double heavy)
    {
        double cx = Math.Floor(w / 2), cy = Math.Floor(h / 2);
        double T(int k) => k == 2 ? heavy : light;
        double gap = light;                                     // double lines: two light lines, a light line apart
        double off = gap;                                       // offset of each double line from the centre line
        // the extent of the perpendicular arms at the centre (so heavy/light joins fill the corner)
        double vT = Math.Max(up > 0 && up < 3 ? T(up) : 0, down > 0 && down < 3 ? T(down) : 0);
        double hT = Math.Max(left > 0 && left < 3 ? T(left) : 0, right > 0 && right < 3 ? T(right) : 0);
        bool anyV = up > 0 || down > 0, anyH = left > 0 || right > 0;
        void Rect(double rx, double ry, double rw, double rh)
        {
            if (rw > 0 && rh > 0)
                ctx.fillRect(x + rx, y + ry, rw, rh);
        }

        // single / heavy arms
        if (right is 1 or 2)
        {
            double t = T(right);
            double from = anyV ? Snap(cx, Math.Max(vT, t)) : cx;
            if (up == 3 || down == 3)
                from = cx - off;
            Rect(from, Snap(cy, t), w - from, t);
        }
        if (left is 1 or 2)
        {
            double t = T(left);
            double to = anyV ? Snap(cx, Math.Max(vT, t)) + Math.Max(vT, t) : cx;
            if (up == 3 || down == 3)
                to = cx + off + light;
            Rect(0, Snap(cy, t), to, t);
        }
        if (down is 1 or 2)
        {
            double t = T(down);
            double from = anyH ? Snap(cy, Math.Max(hT, t)) : cy;
            if (left == 3 || right == 3)
                from = cy - off;
            Rect(Snap(cx, t), from, t, h - from);
        }
        if (up is 1 or 2)
        {
            double t = T(up);
            double to = anyH ? Snap(cy, Math.Max(hT, t)) + Math.Max(hT, t) : cy;
            if (left == 3 || right == 3)
                to = cy + off + light;
            Rect(Snap(cx, t), 0, t, to);
        }

        // double arms: two light lines at ±off; where they meet a perpendicular arm the inner line stops short
        double l = light;
        double yTop = Snap(cy - off, l), yBot = Snap(cy + off, l), xL = Snap(cx - off, l), xR = Snap(cx + off, l);
        if (right == 3)
        {
            double fTop = up > 0 ? (up == 3 ? xR : Snap(cx, T(up)) + T(up)) : (down == 3 ? xL : down > 0 ? Snap(cx, T(down)) : cx);
            double fBot = down > 0 ? (down == 3 ? xR : Snap(cx, T(down)) + T(down)) : (up == 3 ? xL : up > 0 ? Snap(cx, T(up)) : cx);
            if (left == 3 && up == 0)
                fTop = 0;
            if (left == 3 && down == 0)
                fBot = 0;
            Rect(fTop, yTop, w - fTop, l);
            Rect(fBot, yBot, w - fBot, l);
        }
        if (left == 3)
        {
            double tTop = up > 0 ? (up == 3 ? xL + l : Snap(cx, T(up))) : (down == 3 ? xR + l : down > 0 ? Snap(cx, T(down)) + T(down) : cx);
            double tBot = down > 0 ? (down == 3 ? xL + l : Snap(cx, T(down))) : (up == 3 ? xR + l : up > 0 ? Snap(cx, T(up)) + T(up) : cx);
            if (right == 3 && up == 0)
                tTop = w;
            if (right == 3 && down == 0)
                tBot = w;
            Rect(0, yTop, tTop, l);
            Rect(0, yBot, tBot, l);
        }
        if (down == 3)
        {
            double fL = left > 0 ? (left == 3 ? yBot : Snap(cy, T(left)) + T(left)) : (right == 3 ? yTop : right > 0 ? Snap(cy, T(right)) : cy);
            double fR = right > 0 ? (right == 3 ? yBot : Snap(cy, T(right)) + T(right)) : (left == 3 ? yTop : left > 0 ? Snap(cy, T(left)) : cy);
            if (up == 3 && left == 0)
                fL = 0;
            if (up == 3 && right == 0)
                fR = 0;
            Rect(xL, fL, l, h - fL);
            Rect(xR, fR, l, h - fR);
        }
        if (up == 3)
        {
            double tL = left > 0 ? (left == 3 ? yTop + l : Snap(cy, T(left))) : (right == 3 ? yBot + l : right > 0 ? Snap(cy, T(right)) + T(right) : cy);
            double tR = right > 0 ? (right == 3 ? yTop + l : Snap(cy, T(right))) : (left == 3 ? yBot + l : left > 0 ? Snap(cy, T(left)) + T(left) : cy);
            if (down == 3 && left == 0)
                tL = h;
            if (down == 3 && right == 0)
                tR = h;
            Rect(xL, 0, l, tL);
            Rect(xR, 0, l, tR);
        }
    }

    private static void Dashes(Canvas2D ctx, bool horizontal, int n, double x, double y, double w, double h, double t)
    {
        double len = horizontal ? w : h;
        double seg = len / n;
        double dash = Math.Max(1, Math.Round(seg * 0.6));
        for (int k = 0; k < n; k++)
        {
            double s = Math.Round(k * seg + (seg - dash) / 2);
            if (horizontal)
                ctx.fillRect(x + s, y + Snap(Math.Floor(h / 2), t), dash, t);
            else
                ctx.fillRect(x + Snap(Math.Floor(w / 2), t), y + s, t, dash);
        }
    }

    private static void Arc(Canvas2D ctx, int cp, double x, double y, double w, double h, double t)
    {
        // ╭ 256D (down + right), ╮ 256E (down + left), ╯ 256F (up + left), ╰ 2570 (up + right)
        double cx = Snap(Math.Floor(w / 2), t) + t / 2, cy = Snap(Math.Floor(h / 2), t) + t / 2;
        double r = Math.Min(w, h) / 2;
        ctx.lineWidth = t;
        ctx.lineCap = "butt";
        ctx.beginPath();
        switch (cp)
        {
            case 0x256D:
                ctx.moveTo(x + w, y + cy);
                ctx.arcTo(x + cx, y + cy, x + cx, y + h, r);
                ctx.lineTo(x + cx, y + h);
                break;
            case 0x256E:
                ctx.moveTo(x, y + cy);
                ctx.arcTo(x + cx, y + cy, x + cx, y + h, r);
                ctx.lineTo(x + cx, y + h);
                break;
            case 0x256F:
                ctx.moveTo(x, y + cy);
                ctx.arcTo(x + cx, y + cy, x + cx, y, r);
                ctx.lineTo(x + cx, y);
                break;
            case 0x2570:
                ctx.moveTo(x + w, y + cy);
                ctx.arcTo(x + cx, y + cy, x + cx, y, r);
                ctx.lineTo(x + cx, y);
                break;
        }
        ctx.stroke();
    }

    private static void Blocks(Canvas2D ctx, int cp, double x, double y, double w, double h)
    {
        double hw = Math.Round(w / 2), hh = Math.Round(h / 2);
        void R(double rx, double ry, double rw, double rh)
        {
            if (rw > 0 && rh > 0)
                ctx.fillRect(x + rx, y + ry, rw, rh);
        }
        double Eh(int k) => Math.Round(h * k / 8.0);
        double Ew(int k) => Math.Round(w * k / 8.0);
        switch (cp)
        {
            case 0x2580:
                R(0, 0, w, hh);
                break;                                  // ▀
            case >= 0x2581 and <= 0x2588:
                {
                    double t = Eh(cp - 0x2580);
                    R(0, h - t, w, t);
                    break;
                }   // ▁ … █
            case >= 0x2589 and <= 0x258F:
                R(0, 0, Ew(0x2590 - cp), h);
                break;    // ▉ … ▏
            case 0x2590:
                R(hw, 0, w - hw, h);
                break;                             // ▐
            case 0x2591 or 0x2592 or 0x2593:                                     // ░ ▒ ▓
                ctx.globalAlpha = cp == 0x2591 ? 0.25 : cp == 0x2592 ? 0.5 : 0.75;
                R(0, 0, w, h);
                ctx.globalAlpha = 1;
                break;
            case 0x2594:
                R(0, 0, w, Eh(1));
                break;                               // ▔
            case 0x2595:
                {
                    double t = Ew(1);
                    R(w - t, 0, t, h);
                    break;
                }         // ▕
            default:
                {
                    // quadrants ▖▗▘▙▚▛▜▝▞▟: bits UL=1 UR=2 LL=4 LR=8
                    int q = cp switch
                    {
                        0x2596 => 4,
                        0x2597 => 8,
                        0x2598 => 1,
                        0x2599 => 1 | 4 | 8,
                        0x259A => 1 | 8,
                        0x259B => 1 | 2 | 4,
                        0x259C => 1 | 2 | 8,
                        0x259D => 2,
                        0x259E => 2 | 4,
                        0x259F => 2 | 4 | 8,
                        _ => 0
                    };
                    if ((q & 1) != 0)
                        R(0, 0, hw, hh);
                    if ((q & 2) != 0)
                        R(hw, 0, w - hw, hh);
                    if ((q & 4) != 0)
                        R(0, hh, hw, h - hh);
                    if ((q & 8) != 0)
                        R(hw, hh, w - hw, h - hh);
                    if (cp >= 0xE0B0)
                        Powerline(ctx, cp, x, y, w, h);
                    break;
                }
        }
    }

    private static void Powerline(Canvas2D ctx, int cp, double x, double y, double w, double h)
    {
        ctx.beginPath();
        switch (cp)
        {
            case 0xE0B0:
                ctx.moveTo(x, y);
                ctx.lineTo(x + w, y + h / 2);
                ctx.lineTo(x, y + h);
                ctx.closePath();
                ctx.fill();
                break;
            case 0xE0B2:
                ctx.moveTo(x + w, y);
                ctx.lineTo(x, y + h / 2);
                ctx.lineTo(x + w, y + h);
                ctx.closePath();
                ctx.fill();
                break;
            case 0xE0B1:
                ctx.lineWidth = 1;
                ctx.moveTo(x, y);
                ctx.lineTo(x + w, y + h / 2);
                ctx.lineTo(x, y + h);
                ctx.stroke();
                break;
            case 0xE0B3:
                ctx.lineWidth = 1;
                ctx.moveTo(x + w, y);
                ctx.lineTo(x, y + h / 2);
                ctx.lineTo(x + w, y + h);
                ctx.stroke();
                break;
        }
    }
}
