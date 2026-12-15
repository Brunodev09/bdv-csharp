using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace BdvEngine.Terminal;

// [lx-term] Draws a TerminalEmulator into a RenderTexture on the GPU, the way GPU terminals (kitty, Alacritty, WezTerm,
// xterm.js's WebGL renderer) do: a cell texture (4 RGBA8 texels per cell: glyph slot + flags, foreground, background,
// underline colour) updated only for the rows that changed, a glyph atlas rasterised on demand by the engine's Canvas2D
// (Chrome's text raster; colour emoji kept in colour; box drawing / block elements drawn to fill the cell), and ONE
// full-screen pass that composes everything — cursor, underlines (single / double / curly / dotted / dashed), strike,
// overline included. Idle costs nothing (nothing is drawn); a cursor blink is one pass; a frame of streaming output is
// the changed rows' upload (≤ 16 B a cell) + one pass.

/// <summary>A selection in absolute buffer lines (<see cref="ScreenBuffer.Trimmed"/> + line index): start inclusive,
/// end exclusive at the column level; <see cref="Block"/> = a rectangle (Alt-drag).</summary>
public struct TerminalSelection
{
    public long StartLine, EndLine;
    public int StartCol, EndCol;
    public bool Block;
    public bool IsEmpty => StartLine == EndLine && StartCol == EndCol;

    /// <summary>Start ≤ end.</summary>
    public readonly TerminalSelection Normalized()
    {
        var s = this;
        if (s.StartLine > s.EndLine || (s.StartLine == s.EndLine && s.StartCol > s.EndCol))
            (s.StartLine, s.StartCol, s.EndLine, s.EndCol) = (s.EndLine, s.EndCol, s.StartLine, s.StartCol);
        return s;
    }

    public readonly bool Contains(long line, int col)
    {
        if (Block)
        {
            long l0 = Math.Min(StartLine, EndLine), l1 = Math.Max(StartLine, EndLine);
            int c0 = Math.Min(StartCol, EndCol), c1 = Math.Max(StartCol, EndCol);
            return line >= l0 && line <= l1 && col >= c0 && col < c1;
        }
        if (line < StartLine || line > EndLine)
            return false;
        if (line == StartLine && col < StartCol)
            return false;
        if (line == EndLine && col >= EndCol)
            return false;
        return true;
    }
}

/// <summary>What the view tells the renderer each frame.</summary>
public struct TerminalRenderState
{
    /// <summary>The view has keyboard focus (cursor solid, else a hollow box).</summary>
    public bool Focused;
    /// <summary>The blink phase shows the cursor.</summary>
    public bool CursorOn;
    /// <summary>Shape when the program did not choose one (DECSCUSR).</summary>
    public CursorShape DefaultCursorShape;
    public TerminalSelection? Selection;
}

/// <summary>GPU renderer of a <see cref="TerminalEmulator"/> (see the file header). One per view.</summary>
public sealed class TerminalRenderer : IDisposable
{
    private static int _ids;
    private readonly int _id = Interlocked.Increment(ref _ids);

    // ── font & metrics (device pixels) ──
    public string FontFamily { get; private set; } = "Menlo, monospace";
    public double FontSize { get; private set; } = 13;
    public double LineHeight { get; private set; } = 1;
    public int CellWidth { get; private set; } = 8;
    public int CellHeight { get; private set; } = 16;
    public int Baseline { get; private set; } = 12;
    private int _ulY, _ulThick, _strikeY, _light;
    public TerminalTheme Theme { get; set; } = TerminalTheme.Default;
    /// <summary>Space around the grid (device px).</summary>
    public int PadX { get; set; } = 4;
    public int PadY { get; set; } = 4;

    // ── stats ──
    public double LastRenderMs
    {
        get; private set;
    }
    public int Renders
    {
        get; private set;
    }
    public int RowsEncoded
    {
        get; private set;
    }
    public int GlyphsRasterized
    {
        get; private set;
    }
    public int AtlasResets
    {
        get; private set;
    }

    // ── GPU ──
    private FullscreenPass? _pass;
    private Texture? _cellTex;
    private byte[] _cells = [];
    private int _texCols, _texRows;
    private Canvas2D? _scratch;                // one slot: glyphs are rasterised here, then copied into the atlas
    private byte[]? _atlas;                    // the atlas, premultiplied RGBA (white coverage, or colour for emoji)
    private Texture? _atlasTex;
    private int _atlasW, _atlasH, _slotW, _perRow, _capacity, _nextSlot = 1;
    private int _dirtyX0, _dirtyY0, _dirtyX1, _dirtyY1;   // atlas texels changed since the last upload
    private bool _overflow;
    private bool[] _colored = new bool[4096];
    private readonly Dictionary<long, int> _glyphs = new();
    private readonly int[] _ascii = new int[128 * 8];
    private readonly Dictionary<string, int> _clusterGlyphs = new(StringComparer.Ordinal);

    // ── row cache ──
    private TermLine?[] _rowLine = [];
    private long[] _rowVer = [];
    private int _styleStamp, _drawnStyleStamp = -1;
    private TerminalSelection? _lastSel;
    private object? _lastTheme;
    private int _lastViewport = -1;
    private ScreenBuffer? _lastBuffer;

    public TerminalRenderer()
    {
    }

    /// <summary>Set the font (CSS family list, size in device pixels, line-height multiplier). Clears the glyph cache when it
    /// changes.</summary>
    public void SetFont(string family, double sizeDevPx, double lineHeight = 1)
    {
        sizeDevPx = Math.Max(4, sizeDevPx);
        if (family == FontFamily && Math.Abs(sizeDevPx - FontSize) < 1e-6 && Math.Abs(lineHeight - LineHeight) < 1e-6 && _atlas != null)
            return;
        FontFamily = family;
        FontSize = sizeDevPx;
        LineHeight = lineHeight;
        var probe = new Canvas2D(4, 4);
        probe.font = Font(false, false);
        var m = probe.measureText("M");
        double asc = m.fontBoundingBoxAscent, desc = m.fontBoundingBoxDescent;
        if (asc <= 0)
        {
            asc = sizeDevPx * 0.8;
            desc = sizeDevPx * 0.2;
        }
        CellWidth = Math.Max(1, (int)Math.Round(m.width));
        int charH = (int)Math.Ceiling(asc + desc);
        CellHeight = Math.Max(1, (int)Math.Floor(charH * lineHeight));
        Baseline = (int)Math.Round((CellHeight - charH) / 2.0 + asc);
        _light = Math.Max(1, (int)Math.Round(sizeDevPx / 14));
        _ulThick = _light;
        _ulY = Math.Min(CellHeight - _ulThick, Baseline + Math.Max(1, (int)Math.Round(desc * 0.4)));
        var x = probe.measureText("x");
        double xh = x.actualBoundingBoxAscent > 0 ? x.actualBoundingBoxAscent : sizeDevPx * 0.5;
        _strikeY = Math.Max(0, (int)Math.Round(Baseline - xh / 2 - _ulThick / 2.0));
        ResetAtlas(1024);
    }

    private string Font(bool bold, bool italic) => (italic ? "italic " : "") + (bold ? "bold " : "") + FontSize.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + "px " + FontFamily;

    /// <summary>Columns and rows that fit in <paramref name="widthPx"/> × <paramref name="heightPx"/> device pixels.</summary>
    public (int Cols, int Rows) GridSize(int widthPx, int heightPx)
        => (Math.Max(1, (widthPx - 2 * PadX) / CellWidth), Math.Max(1, (heightPx - 2 * PadY) / CellHeight));

    /// <summary>The cell under a device-pixel point of the target (may be outside the grid).</summary>
    public (int Col, int Row) CellAt(double px, double py) => ((int)Math.Floor((px - PadX) / CellWidth), (int)Math.Floor((py - PadY) / CellHeight));

    /// <summary>Every row is drawn again on the next render (theme / palette changes from outside).</summary>
    public void Invalidate() => _styleStamp++;

    private void ResetAtlas(int size)
    {
        _atlasTex?.Dispose();
        _atlasTex = null;
        _atlasW = _atlasH = size;
        _atlas = new byte[_atlasW * _atlasH * 4];
        _slotW = CellWidth * 2;
        _scratch = new Canvas2D(_slotW, CellHeight);
        _perRow = Math.Max(1, _atlasW / _slotW);
        _capacity = _perRow * Math.Max(1, _atlasH / CellHeight) - 1;
        if (_colored.Length < _capacity + 1)
            _colored = new bool[_capacity + 1];
        else
            Array.Clear(_colored);
        _nextSlot = 1;
        _glyphs.Clear();
        _clusterGlyphs.Clear();
        Array.Clear(_ascii);
        _dirtyX0 = _dirtyY0 = int.MaxValue;
        _dirtyX1 = _dirtyY1 = 0;
        _styleStamp++;
        AtlasResets++;
    }

    // ── glyphs ──────────────────────────────────────────────────────────────────

    private int Glyph(TerminalEmulator t, int ch, bool bold, bool italic, int cells)
    {
        int style = (bold ? 1 : 0) | (italic ? 2 : 0) | (cells == 2 ? 4 : 0);
        if (ch < 128)
        {
            // ASCII: a direct table, no hashing (most cells of most screens)
            int a = _ascii[ch << 3 | style];
            if (a != 0)
                return a;
            a = Raster(((char)ch).ToString(), ch, bold, italic, cells);
            if (a > 0)
                _ascii[ch << 3 | style] = a;
            return a;
        }
        if (ch < TermColor.ClusterBase)
        {
            long key = (long)(uint)ch | ((long)style << 32);
            if (_glyphs.TryGetValue(key, out int s))
                return s;
            s = Raster(char.ConvertFromUtf32(ch), ch, bold, italic, cells);
            if (s > 0)
                _glyphs[key] = s;
            return s;
        }
        string text = t.ClusterText(ch);
        string ckey = text + (char)('0' + style);
        if (_clusterGlyphs.TryGetValue(ckey, out int cs))
            return cs;
        cs = Raster(text, -1, bold, italic, cells);
        if (cs > 0)
            _clusterGlyphs[ckey] = cs;
        return cs;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private int Raster(string text, int cp, bool bold, bool italic, int cells)
    {
        if (_nextSlot > _capacity)
        {
            _overflow = true;
            return 0;
        }
        int slot = _nextSlot++;
        var ctx = _scratch!;
        int sx = slot % _perRow * _slotW, sy = slot / _perRow * CellHeight;
        double avail = CellWidth * cells;
        ctx.clearRect(0, 0, _slotW, CellHeight);
        if (cp >= 0 && BoxDrawing.Handles(cp))
            BoxDrawing.Draw(ctx, cp, 0, 0, avail, CellHeight, _light);
        else
        {
            ctx.font = Font(bold, italic);
            ctx.fillStyle = "#fff";
            ctx.textBaseline = "alphabetic";
            double w = ctx.measureText(text).width;
            if (w > avail + 0.5)
            {
                // a fallback glyph wider than its cells: squeezed in (no overlap into the next cell)
                ctx.save();
                ctx.scale(avail / w, 1);
                ctx.fillText(text, 0, Baseline);
                ctx.restore();
            }
            else
            {
                double dx = Math.Abs(w - avail) > 1 ? Math.Round((avail - w) / 2) : 0;
                ctx.fillText(text, dx, Baseline);
            }
        }
        // copy into the atlas; colour glyphs (emoji) keep their colours, the rest is coverage tinted by the cell's foreground
        var px = ctx.PremultipliedPixels;
        var dst = _atlas!;
        bool colored = false;
        int rowBytes = _slotW * 4;
        for (int y = 0; y < CellHeight; y++)
        {
            int si = y * rowBytes, di = ((sy + y) * _atlasW + sx) * 4;
            Buffer.BlockCopy(px, si, dst, di, rowBytes);
            if (!colored)
                for (int i = si, e = si + rowBytes; i < e; i += 4)
                    if (px[i + 3] > 0 && (Math.Abs(px[i] - px[i + 1]) > 6 || Math.Abs(px[i + 1] - px[i + 2]) > 6))
                    {
                        colored = true;
                        break;
                    }
        }
        _colored[slot] = colored;
        _dirtyX0 = Math.Min(_dirtyX0, sx);
        _dirtyY0 = Math.Min(_dirtyY0, sy);
        _dirtyX1 = Math.Max(_dirtyX1, sx + _slotW);
        _dirtyY1 = Math.Max(_dirtyY1, sy + CellHeight);
        GlyphsRasterized++;
        return slot;
    }

    private void UploadAtlas()
    {
        if (_atlasTex == null)
        {
            _atlasTex = Texture.CreateData($"bdv-term-atlas-{_id}-{AtlasResets}", _atlasW, _atlasH, _atlas, TextureFormat.RGBA, TextureOptions.DataTexture, register: false);
            _dirtyX0 = _dirtyY0 = int.MaxValue;
            _dirtyX1 = _dirtyY1 = 0;
            return;
        }
        if (_dirtyX1 <= _dirtyX0)
            return;
        _atlasTex.UpdateFrom(_dirtyX0, _dirtyY0, _dirtyX1 - _dirtyX0, _dirtyY1 - _dirtyY0, _atlas, _atlasW, regenerateMipmaps: false);
        _dirtyX0 = _dirtyY0 = int.MaxValue;
        _dirtyX1 = _dirtyY1 = 0;
    }

    // ── render ──────────────────────────────────────────────────────────────────

    private const string Frag = """
        uniform sampler2D tCells;
        uniform sampler2D tAtlas;
        uniform vec4 uGrid;       // cellW, cellH, cols, rows
        uniform vec4 uOrigin;     // padX, padY, slotsPerRow, slotW
        uniform vec4 uCursor;     // col, row, shape (0 none, 1 block, 2 underline, 3 bar, 4 hollow), width in cells
        uniform vec4 uCursorCol;  // cursor colour (rgb), thickness
        uniform vec4 uCursorTxt;  // text colour under a block cursor
        uniform vec4 uBg;         // default background rgb, alpha
        uniform vec4 uLines;      // underline y, thickness, strike y, unused
        uniform vec2 u_resolution;
        in vec2 v_uv;
        out vec4 fragColor;

        vec4 over(vec4 dst, vec3 c, float a) { return vec4(c * a, a) + dst * (1.0 - a); }

        void main() {
            vec2 frag = floor(v_uv * u_resolution);
            vec2 p = vec2(frag.x, u_resolution.y - 1.0 - frag.y) - uOrigin.xy;
            float cw = uGrid.x, ch = uGrid.y;
            vec4 outside = vec4(uBg.rgb * uBg.a, uBg.a);
            if (p.x < 0.0 || p.y < 0.0) { fragColor = outside; return; }
            int col = int(floor(p.x / cw)), row = int(floor(p.y / ch));
            if (col >= int(uGrid.z) || row >= int(uGrid.w)) { fragColor = outside; return; }
            vec2 local = p - vec2(float(col) * cw, float(row) * ch);
            ivec2 base = ivec2(col * 4, row);
            vec4 t0 = texelFetch(tCells, base, 0);
            vec4 fg = texelFetch(tCells, base + ivec2(1, 0), 0);
            vec4 bg = texelFetch(tCells, base + ivec2(2, 0), 0);
            vec4 ulc = texelFetch(tCells, base + ivec2(3, 0), 0);
            int slot = int(t0.r * 255.0 + 0.5) + int(t0.g * 255.0 + 0.5) * 256;
            int fa = int(t0.b * 255.0 + 0.5);

            int shape = int(uCursor.z + 0.5);
            int cc = int(uCursor.x + 0.5), cr = int(uCursor.y + 0.5);
            bool atCursor = shape > 0 && row == cr && col >= cc && col < cc + int(uCursor.w + 0.5);
            vec3 fgc = fg.rgb;
            if (atCursor && shape == 1) { bg = vec4(uCursorCol.rgb, 1.0); fgc = uCursorTxt.rgb; }

            vec4 o = vec4(bg.rgb * bg.a, bg.a);
            if (slot > 0) {
                int perRow = int(uOrigin.z + 0.5);
                vec2 so = vec2(float(slot - (slot / perRow) * perRow) * uOrigin.w, float(slot / perRow) * ch);
                float lx = local.x + (((fa & 1) != 0) ? cw : 0.0);
                vec4 g = texelFetch(tAtlas, ivec2(so + vec2(lx, local.y)), 0);   // premultiplied
                if ((fa & 2) != 0) o = g + o * (1.0 - g.a);
                else o = over(o, fgc, g.a);
            }
            int us = (fa >> 4) & 7;
            if (us > 0) {
                vec3 uc = ulc.a > 0.5 ? ulc.rgb : fgc;
                float uy = uLines.x, th = uLines.y;
                float a = 0.0;
                if (us == 1) a = (local.y >= uy && local.y < uy + th) ? 1.0 : 0.0;
                else if (us == 2) {
                    float y2 = min(uy + 2.0 * th, ch - th);
                    float y1 = min(uy, y2 - 2.0 * th);
                    a = ((local.y >= y1 && local.y < y1 + th) || (local.y >= y2 && local.y < y2 + th)) ? 1.0 : 0.0;
                }
                else if (us == 3) {
                    float amp = max(1.0, th);
                    float wy = uy + amp * 0.5 - amp * sin((float(col) * cw + local.x + 0.5) * 6.2831853 / cw);
                    a = clamp(th * 0.85 + 0.5 - abs(local.y + 0.5 - wy), 0.0, 1.0);
                }
                else if (us == 4) a = (local.y >= uy && local.y < uy + th && mod(floor((float(col) * cw + local.x) / (th * 2.0)), 2.0) < 1.0) ? 1.0 : 0.0;
                else if (us == 5) a = (local.y >= uy && local.y < uy + th && mod(floor((float(col) * cw + local.x) / (th * 3.0)), 2.0) < 1.0) ? 1.0 : 0.0;
                o = over(o, uc, a);
            }
            if ((fa & 4) != 0 && local.y >= uLines.z && local.y < uLines.z + uLines.y) o = over(o, fgc, 1.0);
            if ((fa & 8) != 0 && local.y < uLines.y) o = over(o, fgc, 1.0);

            if (atCursor && shape > 1) {
                vec2 cl = local + vec2(float(col - cc) * cw, 0.0);
                float th = uCursorCol.w, bw = uCursor.w * cw;
                bool on = false;
                if (shape == 2) on = local.y >= ch - th;
                else if (shape == 3) on = cl.x < th;
                else on = cl.x < 1.0 || cl.y < 1.0 || cl.x >= bw - 1.0 || local.y >= ch - 1.0;
                if (on) o = vec4(uCursorCol.rgb, 1.0);
            }
            fragColor = o;
        }
        """;

    /// <summary>Draw <paramref name="t"/> into <paramref name="target"/> (its whole area; the grid at the padding). Call on the
    /// main thread with a GPU context (a DOM animation frame, Process / update).</summary>
    public void Render(TerminalEmulator t, RenderTexture target, in TerminalRenderState st)
    {
        long t0 = Stopwatch.GetTimestamp();
        if (_atlas == null)
            SetFont(FontFamily, FontSize, LineHeight);
        _pass ??= new FullscreenPass($"bdv-term-{_id}", Frag);
        int cols = t.Cols, rows = t.Rows;
        if (_cellTex == null || cols != _texCols || rows != _texRows)
        {
            _cellTex?.Dispose();
            _texCols = cols;
            _texRows = rows;
            _cells = new byte[cols * 16 * rows];
            _cellTex = Texture.CreateData($"bdv-term-cells-{_id}", cols * 4, rows, _cells, TextureFormat.RGBA, TextureOptions.DataTexture, register: false);
            _rowLine = new TermLine?[rows];
            _rowVer = new long[rows];
            _styleStamp++;
        }
        var theme = Theme;
        if (!ReferenceEquals(theme, _lastTheme))
        {
            _lastTheme = theme;
            _styleStamp++;
        }
        bool selChanged = !Nullable.Equals(st.Selection, _lastSel);
        _lastSel = st.Selection;
        var buf = t.Buffer;
        if (!ReferenceEquals(buf, _lastBuffer) || t.ViewportOffset != _lastViewport)
        {
            _lastBuffer = buf;
            _lastViewport = t.ViewportOffset;
            _styleStamp++;
        }
        bool all = _styleStamp != _drawnStyleStamp || selChanged;

        // colours resolved once per render
        var pal = Palette(t);
        int fgDef = t.ForegroundOverride ?? theme.Foreground, bgDef = t.BackgroundOverride ?? theme.Background;
        byte bgA = (byte)Math.Round(Math.Clamp(theme.BackgroundAlpha, 0, 1) * 255);
        int top = buf.ScrollbackCount - t.ViewportOffset;
        long absTop = buf.Trimmed + top;
        TerminalSelection? sel = st.Selection is { IsEmpty: false } s0 ? s0.Normalized() : null;

        for (int pass = 0; pass < 2; pass++)
        {
            int dirtyFrom = -1;
            for (int y = 0; y < rows; y++)
            {
                var line = buf.Line(top + y);
                bool dirty = all || !ReferenceEquals(line, _rowLine[y]) || line.Version != _rowVer[y];
                if (dirty)
                {
                    EncodeRow(t, line, y, cols, pal, fgDef, bgDef, bgA, sel, absTop + y, theme);
                    _rowLine[y] = line;
                    _rowVer[y] = line.Version;
                    RowsEncoded++;
                    if (dirtyFrom < 0)
                        dirtyFrom = y;
                }
                if (!dirty && dirtyFrom >= 0)
                {
                    Upload(dirtyFrom, y);
                    dirtyFrom = -1;
                }
            }
            if (dirtyFrom >= 0)
                Upload(dirtyFrom, rows);
            if (!_overflow)
                break;
            // the atlas filled up during this frame: a bigger one (or a fresh one), then every row again
            _overflow = false;
            ResetAtlas(Math.Min(4096, _atlasW * (_nextSlot > _capacity && _atlasW < 4096 ? 2 : 1)));
            all = true;
        }
        _drawnStyleStamp = _styleStamp;
        UploadAtlas();

        // cursor
        int shape = 0, cwid = 1;
        int curRow = t.CursorY + t.ViewportOffset;
        if (t.CursorVisible && curRow < rows && (st.CursorOn || !st.Focused))
        {
            var cs = t.CursorStyleSet ? t.CursorShape : st.DefaultCursorShape;
            shape = !st.Focused ? 4 : cs switch
            {
                CursorShape.Underline => 2,
                CursorShape.Bar => 3,
                _ => 1
            };
            if (buf[t.CursorY].Cells[t.CursorX].IsWide)
                cwid = 2;
        }
        int curCol = t.CursorColorOverride ?? theme.Cursor;
        int curTxt = theme.CursorText ?? bgDef;
        _pass.SetTexture("tCells", _cellTex).SetTexture("tAtlas", _atlasTex)
            .Set("uGrid", CellWidth, CellHeight, cols, rows)
            .Set("uOrigin", PadX, PadY, _perRow, _slotW)
            .Set("uCursor", t.CursorX, curRow, shape, cwid)
            .Set("uCursorCol", R(curCol), G(curCol), B(curCol), Math.Max(1, (int)Math.Round(FontSize / 7)))
            .Set("uCursorTxt", R(curTxt), G(curTxt), B(curTxt), 1)
            .Set("uBg", R(bgDef), G(bgDef), B(bgDef), bgA / 255f)
            .Set("uLines", _ulY, _ulThick, _strikeY, 0);
        _pass.Draw(target);
        Renders++;
        LastRenderMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
    }

    private static float R(int c) => ((c >> 16) & 255) / 255f;
    private static float G(int c) => ((c >> 8) & 255) / 255f;
    private static float B(int c) => (c & 255) / 255f;

    private void Upload(int from, int to)
    {
        int w = _texCols * 4;
        _cellTex!.UpdateFrom(0, from, w, to - from, _cells, w, regenerateMipmaps: false);
    }

    private int[] _pal = new int[256];
    private int[] Palette(TerminalEmulator t)
    {
        for (int i = 0; i < 256; i++)
            _pal[i] = t.PaletteColor(i);
        return _pal;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void EncodeRow(TerminalEmulator t, TermLine line, int y, int cols, int[] pal, int fgDef, int bgDef, byte bgA,
                           TerminalSelection? sel, long absLine, TerminalTheme theme)
    {
        var cells = line.Cells;
        int n = Math.Min(cols, cells.Length);
        int o = y * cols * 16;
        bool reverse = t.ReverseVideo;
        bool rowSelected = sel is { } sr && absLine >= Math.Min(sr.StartLine, sr.EndLine) && absLine <= Math.Max(sr.StartLine, sr.EndLine);
        int prevSlot = 0;
        for (int x = 0; x < cols; x++, o += 16)
        {
            if (x >= n)
            {
                WriteBlank(o, bgDef, bgA, reverse);
                continue;
            }
            ref var c = ref cells[x];
            uint f = c.Flags;
            var attr = (CellAttr)(f & 0xFFFF);
            bool bold = (attr & CellAttr.Bold) != 0;
            // colours
            int fg, bg;
            bool bgDefault = false;
            if (TermColor.IsDefault(c.Fg))
                fg = fgDef;
            else if (TermColor.IsPalette(c.Fg))
            {
                int ix = TermColor.Index(c.Fg);
                if (bold && theme.BoldIsBright && ix < 8)
                    ix += 8;
                fg = pal[ix];
            }
            else
                fg = (int)(c.Fg & 0xFFFFFF);
            if (TermColor.IsDefault(c.Bg))
            {
                bg = bgDef;
                bgDefault = true;
            }
            else if (TermColor.IsPalette(c.Bg))
                bg = pal[TermColor.Index(c.Bg)];
            else
                bg = (int)(c.Bg & 0xFFFFFF);
            if (((attr & CellAttr.Inverse) != 0) ^ reverse)
            {
                (fg, bg) = (bg, fg);
                bgDefault = false;
            }
            if ((attr & CellAttr.Dim) != 0)
                fg = Mix(bg, fg, 0.5);
            byte ba = bgDefault ? bgA : (byte)255;
            if (rowSelected && sel!.Value.Contains(absLine, x))
            {
                bg = theme.SelectionBackground;
                ba = 255;
                if (theme.SelectionForeground is int sf)
                    fg = sf;
            }
            // glyph
            int slot = 0;
            int fa = 0;
            if (c.IsWideCont)
            {
                slot = prevSlot;
                fa |= 1;
            }
            else if (c.Ch > ' ' && (attr & CellAttr.Invisible) == 0)
            {
                slot = Glyph(t, c.Ch, bold, (attr & CellAttr.Italic) != 0, c.IsWide ? 2 : 1);
                prevSlot = slot;
            }
            else
                prevSlot = 0;
            if (slot > 0 && slot < _colored.Length && _colored[slot])
                fa |= 2;
            if ((attr & CellAttr.Strike) != 0)
                fa |= 4;
            if ((attr & CellAttr.Overline) != 0)
                fa |= 8;
            fa |= (int)((f >> 3) & 7) << 4;
            var b = _cells;
            b[o] = (byte)slot;
            b[o + 1] = (byte)(slot >> 8);
            b[o + 2] = (byte)fa;
            b[o + 3] = 0;
            b[o + 4] = (byte)(fg >> 16);
            b[o + 5] = (byte)(fg >> 8);
            b[o + 6] = (byte)fg;
            b[o + 7] = 255;
            b[o + 8] = (byte)(bg >> 16);
            b[o + 9] = (byte)(bg >> 8);
            b[o + 10] = (byte)bg;
            b[o + 11] = ba;
            if (TermColor.IsDefault(c.Ul))
            {
                b[o + 12] = b[o + 13] = b[o + 14] = b[o + 15] = 0;
            }
            else
            {
                int u = TermColor.IsPalette(c.Ul) ? pal[TermColor.Index(c.Ul)] : (int)(c.Ul & 0xFFFFFF);
                b[o + 12] = (byte)(u >> 16);
                b[o + 13] = (byte)(u >> 8);
                b[o + 14] = (byte)u;
                b[o + 15] = 255;
            }
        }
    }

    private void WriteBlank(int o, int bgDef, byte bgA, bool reverse)
    {
        var b = _cells;
        Array.Clear(b, o, 16);
        b[o + 8] = (byte)(bgDef >> 16);
        b[o + 9] = (byte)(bgDef >> 8);
        b[o + 10] = (byte)bgDef;
        b[o + 11] = bgA;
    }

    private static int Mix(int a, int b, double k)
    {
        int r = (int)Math.Round(((a >> 16) & 255) * (1 - k) + ((b >> 16) & 255) * k);
        int g = (int)Math.Round(((a >> 8) & 255) * (1 - k) + ((b >> 8) & 255) * k);
        int bl = (int)Math.Round((a & 255) * (1 - k) + (b & 255) * k);
        return r << 16 | g << 8 | bl;
    }

    /// <summary>Debug: the glyph atlas as a PNG.</summary>
    public void SaveAtlas(string path)
    {
        if (_atlas == null)
            return;
        var c = new Canvas2D(_atlasW, _atlasH);
        var d = c.PremultipliedPixels;
        for (int i = 0; i < d.Length; i += 4)
        {
            d[i] = _atlas[i];
            d[i + 1] = _atlas[i + 1];
            d[i + 2] = _atlas[i + 2];
            d[i + 3] = 255;
        }   // over black
        c.Invalidate();
        c.SavePng(path);
    }

    public void Dispose()
    {
        _cellTex?.Dispose();
        _cellTex = null;
        _atlasTex?.Dispose();
        _atlasTex = null;
        _pass?.Dispose();
        _pass = null;
        _atlas = null;
    }
}
