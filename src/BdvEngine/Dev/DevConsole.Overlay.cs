using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using BdvEngine.Js;
using ImGuiNET;

namespace BdvEngine.Dev;

// The overlay console's window: a DevTools-style drawer along the bottom of the game window (ImGui, drawn last in the
// engine's ImGui pass). Hidden it submits nothing at all, so frames and screenshots are exactly what they were.
public static partial class DevConsole
{
    // ── look (the editor's palette; the console never changes ImGui's global style) ──
    private static readonly Vector4 CGap = new(0.74f, 0.58f, 1.00f, 1f), CErr = new(1.00f, 0.45f, 0.42f, 1f), CWarn = new(0.98f, 0.78f, 0.35f, 1f);
    private static readonly Vector4 CText = new(0.88f, 0.90f, 0.93f, 1f), CDim = new(0.55f, 0.58f, 0.63f, 1f), CLink = new(0.50f, 0.75f, 1.00f, 1f);
    private static readonly Vector4 CAccent = new(0.36f, 0.62f, 0.98f, 1f);
    private static readonly Vector4 CBg = new(0.118f, 0.129f, 0.149f, 1f), CBar = new(0.090f, 0.100f, 0.118f, 1f);

    // ── state ──
    private static float _frac = 0.38f;                 // the drawer's share of the window height (drag its top edge)
    private static int _level;                          // 0 all, 1 gaps, 2 errors, 3 warnings
    private static string _text = "";
    private static int _seen = int.MinValue;            // JsDiag.Version of _all
    private static List<JsDiagEntry> _all = new(), _rows = new();
    private static bool _rowsDirty = true;
    private static string _rowsText = "";
    private static int _rowsLevel = -1;
    private static int _nGap, _nErr, _nWarn, _compiled, _dropped;
    private static readonly HashSet<JsDiagEntry> _open = new(ReferenceEqualityComparer.Instance);
    private static readonly Dictionary<JsDiagEntry, string> _locs = new(ReferenceEqualityComparer.Instance);
    private static bool _stick = true, _scrollToEnd = true, _envChecked;
    private static string? _toast;
    private static long _toastUntil;
    private static bool _failed;

    // ── fonts: the editor's when they are loaded, else the console's own (built at the pixel ratio on first open) ──
    private static ImFontPtr _mono, _ui;
    private static float _fontScale = 1f;
    private static bool _fontWanted;
    private static IntPtr _ranges;
    private static readonly string[] MonoFiles =
    {
        "/System/Library/Fonts/SFNSMono.ttf", "/System/Library/Fonts/Menlo.ttc", "/usr/share/fonts/truetype/dejavu/DejaVuSansMono.ttf",
        "C:/Windows/Fonts/consola.ttf",
    };
    private static readonly string[] UiFiles =
    {
        "/System/Library/Fonts/SFNS.ttf", "/System/Library/Fonts/Supplemental/Arial.ttf", "/System/Library/Fonts/Helvetica.ttc",
        "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf", "C:/Windows/Fonts/segoeui.ttf",
    };

    /// <summary>The console wants its fonts in the ImGui atlas (it was opened in a run without the editor's fonts). The engine
    /// calls <see cref="AddFonts"/> between frames, then rebuilds the font texture.</summary>
    internal static bool FontsWanted => _fontWanted && !EditorFontsLoaded;

    /// <summary>The docked editor's fonts (the BdvEngine.Editor plugin), once in the ImGui atlas.</summary>
    private static (ImFontPtr mono, ImFontPtr small)? EditorFonts => EditorHooks.EditorFonts?.Invoke();
    private static bool EditorFontsLoaded => EditorFonts != null;

    /// <summary>Add the console's fonts to the atlas at <paramref name="dpr"/>× (crisp on a retina display). False when nothing
    /// was added (no font file, already there, or the atlas texture can't be rebuilt): then no rebuild is needed.</summary>
    internal static unsafe bool AddFonts(float dpr, bool canRebuild = true)
    {
        _fontWanted = false;
        if (!canRebuild || EditorFontsLoaded || _mono.NativePtr != null)
            return false;
        dpr = Math.Clamp(float.IsFinite(dpr) ? dpr : 1f, 1f, 3f);
        if (_ranges == IntPtr.Zero)
        {
            int[] pairs = { 0x0020, 0x00FF, 0x0100, 0x017F, 0x2000, 0x206F, 0x2190, 0x21FF, 0x2200, 0x22FF, 0x25A0, 0x25FF, 0 };
            _ranges = Marshal.AllocHGlobal(pairs.Length * sizeof(ushort));   // lives for the process: the atlas keeps the pointer
            for (int i = 0; i < pairs.Length; i++)
                Marshal.WriteInt16(_ranges, i * 2, (short)(ushort)pairs[i]);
        }
        var fonts = ImGui.GetIO().Fonts;
        var mono = AddFont(fonts, MonoFiles, 13f * dpr);
        if (mono.NativePtr == null)
            return false;
        _mono = mono;
        _ui = AddFont(fonts, UiFiles, 13.5f * dpr);
        _fontScale = 1f / dpr;
        return true;
    }

    private static unsafe ImFontPtr AddFont(ImFontAtlasPtr fonts, string[] files, float px)
    {
        foreach (var path in files)
        {
            if (!File.Exists(path))
                continue;
            var cfg = ImGuiNative.ImFontConfig_ImFontConfig();
            cfg->OversampleH = 2;
            cfg->OversampleV = 1;
            cfg->PixelSnapH = 1;
            var f = fonts.AddFontFromFileTTF(path, px, cfg, _ranges);
            ImGuiNative.ImFontConfig_destroy(cfg);
            if (f.NativePtr != null)
                return f;
        }
        return default;
    }

    private static unsafe bool OwnFonts => !EditorFontsLoaded && _mono.NativePtr != null;
    // → … ▸ (else the default font: ASCII)
    private static unsafe bool NiceGlyphs => EditorFontsLoaded || _mono.NativePtr != null;

    /// <summary>Push a console font at its display size. Never nested: <c>PopFont</c> recomputes the previous font's size
    /// from <c>io.FontGlobalScale</c>, which is only scaled for the push itself.</summary>
    private static unsafe void PushFont(bool mono)
    {
        ImFontPtr f;
        float scale = 1f;
        if (EditorFonts is { } editorFonts)
            f = mono ? editorFonts.mono : editorFonts.small;   // io.FontGlobalScale is already 1/dpr
        else if (_mono.NativePtr != null)
        {
            f = mono || _ui.NativePtr == null ? _mono : _ui;
            scale = _fontScale;
        }
        else
            f = ImGui.GetFont();
        if (f.NativePtr == null)
            f = ImGui.GetFont();
        var io = ImGui.GetIO();
        float g = io.FontGlobalScale;
        io.FontGlobalScale = g * scale;
        ImGui.PushFont(f);
        io.FontGlobalScale = g;
    }

    private static bool _expandAll;

    /// <summary>Open at start: <c>BDV_CONSOLE=1</c> or <c>--console</c>. <c>BDV_CONSOLE</c> may also name the category shown
    /// and ask for every entry expanded (screenshots): <c>BDV_CONSOLE=gaps</c>, <c>errors</c>, <c>warnings</c>, <c>gaps,expand</c>.</summary>
    private static bool OpenAtStart()
    {
        var v = Environment.GetEnvironmentVariable("BDV_CONSOLE")?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(v) && v is not ("0" or "false" or "off"))
        {
            foreach (var t in v.Split(',', '+', ' ', ';'))
                switch (t)
                {
                    case "all":
                        _level = 0;
                        break;
                    case "gaps" or "gap":
                        _level = 1;
                        break;
                    case "errors" or "error":
                        _level = 2;
                        break;
                    case "warnings" or "warning" or "warn":
                        _level = 3;
                        break;
                    case "expand" or "expanded":
                        _expandAll = true;
                        break;
                }
            return true;
        }
        try
        {
            return Environment.GetCommandLineArgs().Contains("--console") || LiveHosting.CommandLineArgs().Contains("--console");
        }
        catch { return false; }
    }

    private static void Opened()
    {
        // like opening DevTools: a locked pointer is released (the page sees pointerlockchange, as after Esc)
        if (InputManager.CursorLocked)
            InputManager.CursorLocked = false;
        _fontWanted = !NiceGlyphs;
        _scrollToEnd = true;
        if (ReplAvailable)
        {
            _focusPrompt = true;
            _replScrollToEnd = true;
        }   // [console] like DevTools: the prompt has the keyboard
        _seen = int.MinValue;
    }

    private static void Closed()
    {
        _textFocus = false;
        PromptFocused = false;
        _popupOpen = false;
        _winMin = _winMax = default;
    }

    /// <summary>Called by the engine inside its ImGui pass every frame (not while the docked editor is open).</summary>
    internal static void DrawOverlay(int width, int height)
    {
        if (!_envChecked)
        {
            _envChecked = true;
            if (OpenAtStart())
                Visible = true;
        }
        if (!_visible || _failed)
            return;
        try
        {
            Draw();
        }
        catch (Exception e)
        {
            // ImGui's stacks are balanced by Draw's finally blocks; a bug here must not take the game down (and a console that
            // can't draw takes no input)
            _failed = true;
            Visible = false;
            Console.Error.WriteLine($"[console] overlay failed: {e.GetType().Name}: {e.Message}");
        }
    }

    private static void Draw()
    {
        var io = ImGui.GetIO();
        var ds = io.DisplaySize;
        if (ds.X < 64 || ds.Y < 64)
            return;
        Refresh();
        float h = MathF.Round(Math.Clamp(_frac, 0.15f, 0.9f) * ds.Y);
        h = MathF.Min(ds.Y, MathF.Max(h, 120));
        var pos = new Vector2(0, ds.Y - h);
        ImGui.SetNextWindowPos(pos);
        ImGui.SetNextWindowSize(new Vector2(ds.X, h));
        const ImGuiWindowFlags flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoCollapse
            | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoNav
            | ImGuiWindowFlags.NoDocking | ImGuiWindowFlags.NoFocusOnAppearing;
        int colors = PushColors();
        PushVars();
        bool popupOpen = false, textFocus = false;
        try
        {
            if (ImGui.Begin("##bdv-console", flags))
            {
                var dl = ImGui.GetWindowDrawList();
                float barH = Toolbar(ds, pos, ref textFocus);
                // the top edge: drag to resize
                ImGui.SetCursorScreenPos(pos);
                ImGui.InvisibleButton("##grip", new Vector2(ds.X, 5));
                bool grip = ImGui.IsItemHovered() || ImGui.IsItemActive();
                if (ImGui.IsItemActive())
                    _frac = Math.Clamp((ds.Y - io.MousePos.Y) / ds.Y, 0.15f, 0.9f);
                if (grip)
                    ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeNS);
                dl.AddLine(pos, pos + new Vector2(ds.X, 0), U(grip ? CAccent : new Vector4(0.30f, 0.33f, 0.38f, 1f)), grip ? 2f : 1f);

                ImGui.SetCursorScreenPos(pos + new Vector2(0, barH));
                float promptH = PromptHeight;   // [console] the C# prompt along the bottom (DevConsole.Repl.cs)
                PushFont(mono: true);
                try
                {
                    Rows(new Vector2(ds.X, h - barH - promptH), ref popupOpen);
                }
                finally { ImGui.PopFont(); }
                if (promptH > 0)
                    Prompt(new Vector2(pos.X, pos.Y + h - promptH), ds.X, ref textFocus);
            }
            ImGui.End();
        }
        finally
        {
            ImGui.PopStyleVar(VarCount);
            ImGui.PopStyleColor(colors);
        }
        _winMin = pos;
        _winMax = pos + new Vector2(ds.X, h);
        _popupOpen = popupOpen;
        _textFocus = textFocus;
    }

    // ── toolbar: Console · All / Gaps / Errors / Warnings · filter · Copy · Clear · (counts) · × ──
    private static float Toolbar(Vector2 ds, Vector2 pos, ref bool textFocus)
    {
        PushFont(mono: false);
        try
        {
            float fh = ImGui.GetFrameHeight();
            float barH = MathF.Round(fh + 10);
            var dl = ImGui.GetWindowDrawList();
            dl.AddRectFilled(pos, pos + new Vector2(ds.X, barH), U(CBar));
            dl.AddLine(pos + new Vector2(0, barH - 1), pos + new Vector2(ds.X, barH - 1), U(new Vector4(0, 0, 0, 0.6f)));
            ImGui.SetCursorScreenPos(pos + new Vector2(10, MathF.Round((barH - fh) / 2)));
            ImGui.AlignTextToFramePadding();
            ImGui.PushStyleColor(ImGuiCol.Text, CText);
            ImGui.TextUnformatted("Console");
            ImGui.PopStyleColor();
            ImGui.SameLine(0, 14);
            LevelButton("All", _all.Count, 0, CText);
            LevelButton("Gaps", _nGap, 1, CGap);
            LevelButton("Errors", _nErr, 2, CErr);
            LevelButton("Warnings", _nWarn, 3, CWarn);
            if (ReplAvailable)
                LevelButton("C#", _transcript.Count, 4, CAccent);   // [console] the prompt's transcript
            ImGui.SameLine(0, 12);
            ImGui.SetNextItemWidth(Math.Clamp(ds.X * 0.2f, 120f, 280f));
            ImGui.InputTextWithHint("##filter", "Filter", ref _text, 256);
            textFocus = ImGui.IsItemActive();
            if (!PageUsesBackquote && _text.Contains('`'))
                _text = _text.Replace("`", "");   // the toggle key's character
            ImGui.SameLine(0, 8);
            if (ImGui.Button("Copy"))
                Copy();
            Tip("Copy the entries shown (as text)");
            ImGui.SameLine(0, 4);
            if (ImGui.Button("Clear"))
            {
                JsDiag.Clear();
                _open.Clear();
                _locs.Clear();
                _seen = int.MinValue;
                Refresh();
            }
            Tip("Clear the console (gap sites are logged again the next time they run)");

            // right side: the close button, then the totals (or a toast) right-aligned before it
            float closeW = fh;
            float right = pos.X + ds.X - 8;
            string info;
            if (_toast != null && Stopwatch.GetTimestamp() < _toastUntil)
                info = _toast;
            else
            {
                _toast = null;
                int hits = 0;
                foreach (var e in _all)
                if (e.Level == JsDiagLevel.Gap)
                    hits += e.Count;
                var sb = new StringBuilder();
                if (_nGap > 0 || _compiled > 0)
                    sb.Append(hits).Append(hits == 1 ? " gap hit" : " gap hits");
                if (_compiled > 0)
                    sb.Append(" · ").Append(_nGap).Append('/').Append(_compiled).Append(" gap sites ran");
                if (_dropped > 0)
                    sb.Append(" · ").Append(_dropped).Append(" not kept");
                sb.Append(sb.Length > 0 ? " · " : "").Append(PageUsesBackquote ? "F12" : "F12 / `");
                info = sb.ToString();
            }
            ImGui.SameLine(0, 0);
            float afterButtons = ImGui.GetCursorScreenPos().X;
            float iw = ImGui.CalcTextSize(info).X;
            float ix = right - closeW - 12 - iw;
            if (ix > afterButtons + 16)
            {
                ImGui.SetCursorScreenPos(new Vector2(ix, ImGui.GetCursorScreenPos().Y));
                ImGui.AlignTextToFramePadding();
                ImGui.PushStyleColor(ImGuiCol.Text, _toast != null ? CAccent : CDim);
                ImGui.TextUnformatted(info);
                ImGui.PopStyleColor();
                ImGui.SameLine(0, 0);
            }
            ImGui.SetCursorScreenPos(new Vector2(right - closeW, ImGui.GetCursorScreenPos().Y));
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0, 0, 0, 0));
            if (ImGui.Button("×##close", new Vector2(closeW, fh)))
                Visible = false;
            ImGui.PopStyleColor();
            Tip(PageUsesBackquote ? "Close (F12)" : "Close (F12 or `)");
            return barH;
        }
        finally { ImGui.PopFont(); }
    }

    private static void LevelButton(string label, int count, int level, Vector4 color)
    {
        bool sel = _level == level;
        ImGui.PushStyleColor(ImGuiCol.Button, sel ? new Vector4(0.24f, 0.42f, 0.70f, 0.55f) : new Vector4(0, 0, 0, 0));
        ImGui.PushStyleColor(ImGuiCol.Text, count > 0 || level == 0 ? color : CDim);
        if (ImGui.Button($"{label} {count}##lv{level}"))
            _level = level;
        ImGui.PopStyleColor(2);
        ImGui.SameLine(0, 2);
    }

    // ── the entries ──
    private static void Rows(Vector2 size, ref bool popupOpen)
    {
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, Vector2.Zero);
        try
        {
            if (!ImGui.BeginChild("##rows", size, ImGuiChildFlags.None, ImGuiWindowFlags.NoNav))
            {
                ImGui.EndChild();
                return;
            }
            try
            {
                if (_level == 4)
                    ReplRows(MathF.Max(1, ImGui.GetContentRegionAvail().X));
                else
                    RowList(ref popupOpen);
            }
            finally { ImGui.EndChild(); }
        }
        finally { ImGui.PopStyleVar(); }
    }

    private static void RowList(ref bool popupOpen)
    {
        float lh = ImGui.GetTextLineHeight();
        float cw = MathF.Max(1, ImGui.CalcTextSize("0").X);
        float rowH = MathF.Round(lh + 8), detH = MathF.Round(lh + 3);
        float w = MathF.Max(1, ImGui.GetContentRegionAvail().X);
        if (_rows.Count == 0)
        {
            string msg = _all.Count == 0 ? "No gaps, errors or warnings so far." : "Nothing matches the filter.";
            var avail = ImGui.GetContentRegionAvail();
            var ts = ImGui.CalcTextSize(msg);
            ImGui.SetCursorPos(new Vector2(MathF.Max(8, (avail.X - ts.X) / 2), MathF.Max(8, avail.Y * 0.35f)));
            ImGui.PushStyleColor(ImGuiCol.Text, CDim);
            ImGui.TextUnformatted(msg);
            ImGui.PopStyleColor();
            _stick = true;
            return;
        }
        float scrollY = ImGui.GetScrollY(), viewH = ImGui.GetWindowHeight();
        float y = 0, skipped = 0;
        int textChars = Math.Max(8, (int)((w - 24) / cw) - 12);
        for (int i = 0; i < _rows.Count; i++)
        {
            var e = _rows[i];
            List<(string Text, Vector4 Color)>? det = _open.Contains(e) ? Details(e, textChars) : null;
            float hgt = rowH + (det != null ? det.Count * detH + 6 : 0);
            if (y + hgt < scrollY - rowH || y > scrollY + viewH + rowH)
            {
                skipped += hgt;
                y += hgt;
                continue;
            }   // off screen: one spacer
            if (skipped > 0)
            {
                ImGui.Dummy(new Vector2(1, skipped));
                skipped = 0;
            }
            Row(e, w, hgt, rowH, detH, lh, cw, det, ref popupOpen);
            y += hgt;
        }
        if (skipped > 0)
            ImGui.Dummy(new Vector2(1, skipped));
        if (_scrollToEnd)
        {
            ImGui.SetScrollHereY(1f);
            _scrollToEnd = false;
        }
        _stick = ImGui.GetScrollY() >= ImGui.GetScrollMaxY() - 2;
    }

    private static void Row(JsDiagEntry e, float w, float hgt, float rowH, float detH, float lh, float cw, List<(string Text, Vector4 Color)>? det, ref bool popupOpen)
    {
        var p = ImGui.GetCursorScreenPos();
        ImGui.PushID(e.Id);
        ImGui.InvisibleButton("##row", new Vector2(w, hgt));
        bool hov = ImGui.IsItemHovered();
        if (ImGui.IsItemClicked(ImGuiMouseButton.Left))
        {
            if (!_open.Remove(e))
                _open.Add(e);
        }
        if (hov && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
            OpenInCodeEditor(e);
        if (ImGui.BeginPopupContextItem("##ctx"))
        {
            popupOpen = true;
            if (ImGui.MenuItem("Copy entry"))
                SetClipboard(EntryText(e, withStack: true), "copied the entry");
            if (e.File != null && ImGui.MenuItem("Copy location"))
                SetClipboard(e.Where, "copied " + Loc(e));
            if (e.File != null && ImGui.MenuItem("Open in code editor"))
                OpenInCodeEditor(e);
            ImGui.EndPopup();
        }
        ImGui.PopID();

        var dl = ImGui.GetWindowDrawList();
        var lc = LevelColor(e.Level);
        var tint = e.Level switch
        {
            JsDiagLevel.Gap => new Vector4(0.30f, 0.20f, 0.48f, 0.20f),
            JsDiagLevel.Error => new Vector4(0.45f, 0.10f, 0.10f, 0.26f),
            _ => new Vector4(0.42f, 0.32f, 0.05f, 0.22f),
        };
        dl.AddRectFilled(p, p + new Vector2(w, hgt), U(tint));
        if (hov)
            dl.AddRectFilled(p, p + new Vector2(w, hgt), U(new Vector4(1, 1, 1, 0.045f)));
        dl.AddRectFilled(p, p + new Vector2(3, hgt), U(lc));
        dl.AddLine(p + new Vector2(0, hgt - 0.5f), p + new Vector2(w, hgt - 0.5f), U(new Vector4(1, 1, 1, 0.06f)));

        float ty = p.Y + MathF.Round((rowH - lh) / 2);
        float x = p.X + 10;
        dl.AddText(new Vector2(x, ty), U(CDim), det != null ? (NiceGlyphs ? "▾" : "v") : (NiceGlyphs ? "▸" : ">"));
        x += cw * 2;
        string badge = e.Level switch
        {
            JsDiagLevel.Gap => "gap",
            JsDiagLevel.Error => "error",
            _ => "warn"
        };
        float pillW = cw * 5 + 10;
        dl.AddRectFilled(new Vector2(x, p.Y + 4), new Vector2(x + pillW, p.Y + rowH - 4), U(WithA(lc, 0.16f)), 3);
        dl.AddText(new Vector2(x + MathF.Round((pillW - cw * badge.Length) / 2), ty), U(lc), badge);
        x += pillW + 10;
        float textX = x;

        // right: location, then the count bubble before it
        float right = p.X + w - 10;
        if (e.File != null)
        {
            string loc = Loc(e);
            int maxLoc = Math.Max(10, (int)(w * 0.36f / cw));
            if (loc.Length > maxLoc)
                loc = (NiceGlyphs ? "…" : "...") + loc[^(maxLoc - 1)..];
            float lw = cw * loc.Length;
            var lp = new Vector2(right - lw, ty);
            bool overLoc = hov && ImGui.GetMousePos().X >= lp.X && ImGui.GetMousePos().Y < p.Y + rowH;
            dl.AddText(lp, U(overLoc ? CLink : WithA(CLink, 0.85f)), loc);
            if (overLoc)
            {
                dl.AddLine(new Vector2(lp.X, ty + lh), new Vector2(right, ty + lh), U(WithA(CLink, 0.6f)));
                TipNow($"{e.Where}\ndouble-click: open in your code editor · right-click: copy");
            }
            right -= lw + 12;
        }
        if (e.Level == JsDiagLevel.Gap || e.Count > 1)
        {
            string cnt = "×" + e.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
            float bw = cw * cnt.Length + 12;
            dl.AddRectFilled(new Vector2(right - bw, p.Y + 4), new Vector2(right, p.Y + rowH - 4), U(WithA(lc, 0.22f)), (rowH - 8) / 2);
            dl.AddText(new Vector2(right - bw + 6, ty), U(lc), cnt);
            right -= bw + 10;
        }

        // the message (first line), then the note in its own colour, cut to the room left
        int room = Math.Max(4, (int)((right - textX) / cw));
        string msg = FirstLine(e.Message);
        string? note = e.Note == null ? null : e.Level == JsDiagLevel.Gap ? (NiceGlyphs ? "→ " : "-> ") + e.Note : "· " + e.Note;
        string shown = Fit(msg, room);
        dl.AddText(new Vector2(textX, ty), U(CText), shown);
        if (note != null && shown.Length + 2 < room)
            dl.AddText(new Vector2(textX + cw * (shown.Length + 2), ty), U(e.Level == JsDiagLevel.Gap && e.Note!.Contains("Error") ? WithA(CErr, 0.9f) : CDim), Fit(note, room - shown.Length - 2));

        if (det != null)
        {
            float dy = p.Y + rowH + 2;
            foreach (var (t, c) in det)
            {
                dl.AddText(new Vector2(textX, dy), U(c), t);
                dy += detH;
            }
        }
    }

    /// <summary>The expanded part of an entry: the whole message, the outcome / where it was caught, the gap's kind and
    /// member, the absolute location, when it first happened, the stack.</summary>
    private static List<(string, Vector4)> Details(JsDiagEntry e, int chars)
    {
        var l = new List<(string, Vector4)>();
        // the message: its other lines, or all of it when the row had to cut its first line
        var lines = e.Message.Split('\n');
        bool cut = lines[0].Length > chars * 2 / 3;
        foreach (var m in lines.Skip(cut ? 0 : 1).Take(12))
        foreach (var part in Wrap(m.TrimEnd('\r'), chars))
            l.Add((part, CText));
        if (e.Level == JsDiagLevel.Gap)
        {
            l.Add(($"{e.Kind ?? "gap"} gap · {e.Member}", CGap));
            if (e.Note != null)
            foreach (var part in Wrap((NiceGlyphs ? "→ " : "-> ") + e.Note, chars))
                l.Add((part, e.Note.Contains("Error") ? CErr : CText));
            else
                l.Add(("ran with JavaScript semantics (docs/TSNET.md §12 \"Graceful gaps\")", CDim));
        }
        else if (e.Note != null)
            l.Add(("in " + e.Note, CDim));
        if (e.File != null)
            l.Add((Fit(e.Where, chars), CLink));
        l.Add(($"first at frame {e.FirstFrame} ({e.FirstMs / 1000:0.0} s)" + (e.Level == JsDiagLevel.Gap ? "" : " · " + e.Source)
               + (e.Count > 1 ? $" · {e.Count} times" : ""), CDim));
        if (e.Stack != null)
            foreach (var s in StackLines(e.Stack).Take(16))
                l.Add((Fit("  " + s, chars), CDim));
        return l;
    }

    private static readonly System.Text.RegularExpressions.Regex FrameRx = new(@"^at (?<fn>.+?)(?: in (?<file>.+?):line (?<line>\d+))?$");
    private static readonly System.Text.RegularExpressions.Regex FnRx = new(@"<(?<n>[A-Za-z_$][\w$]*)>");

    /// <summary>A .NET stack as DevTools shows a JS one: the frames in TypeScript files, <c>at step (src/main.ts:9)</c>
    /// (the host's own frames — event loop, engine — left out); the raw frames when none is in a .ts file.</summary>
    private static List<string> StackLines(string stack)
    {
        var frames = stack.Split('\n').Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        var ts = new List<string>();
        foreach (var f in frames)
        {
            var m = FrameRx.Match(f);
            if (!m.Success || !m.Groups["file"].Success)
                continue;
            var file = m.Groups["file"].Value;
            if (!(file.EndsWith(".ts", StringComparison.Ordinal) || file.EndsWith(".tsx", StringComparison.Ordinal) || file.EndsWith(".mts", StringComparison.Ordinal)))
                continue;
            ts.Add($"at {FnName(m.Groups["fn"].Value)} ({Rel(file)}:{m.Groups["line"].Value})");
        }
        return ts.Count > 0 ? ts : frames.Take(8).ToList();
    }

    /// <summary><c>page.main.__Module.&lt;&gt;c.&lt;step&gt;b__2_0()</c> → <c>step</c>; <c>Game.Update(Single dt)</c> → <c>Game.Update</c>.</summary>
    private static string FnName(string fn)
    {
        var ms = FnRx.Matches(fn);
        if (ms.Count > 0)
            return ms[^1].Groups["n"].Value;
        int paren = fn.IndexOf('(');
        var name = paren > 0 ? fn[..paren] : fn;
        var parts = name.Split('.');
        return parts.Length >= 2 ? parts[^2].Replace("__Module", "<module>") + "." + parts[^1] : name;
    }

    // ── data ──
    private static void Refresh()
    {
        int v = JsDiag.Version;
        if (v != _seen)
        {
            int before = _all.Count;
            _seen = v;
            _all = JsDiag.Snapshot();
            _nGap = _nErr = _nWarn = 0;
            foreach (var e in _all)
                switch (e.Level)
                {
                    case JsDiagLevel.Gap:
                        _nGap++;
                        break;
                    case JsDiagLevel.Error:
                        _nErr++;
                        break;
                    default:
                        _nWarn++;
                        break;
                }
            _compiled = JsDiag.CompiledSites.Count;
            _dropped = JsDiag.Dropped;
            if (_all.Count < before)
            {
                _open.Clear();
                _locs.Clear();
            }   // cleared
            else if (_all.Count > before && _stick)
                _scrollToEnd = true;
            if (_expandAll && _all.Count != before)
            for (int i = before < _all.Count ? before : 0; i < _all.Count; i++)
                _open.Add(_all[i]);
            _rowsDirty = true;
        }
        if (!_rowsDirty && _text == _rowsText && _level == _rowsLevel)
            return;
        _rowsDirty = false;
        _rowsText = _text;
        _rowsLevel = _level;
        _rows = new List<JsDiagEntry>(_all.Count);
        string f = _text.Trim();
        foreach (var e in _all)
        {
            if (_level == 1 && e.Level != JsDiagLevel.Gap || _level == 2 && e.Level != JsDiagLevel.Error || _level == 3 && e.Level != JsDiagLevel.Warn)
                continue;
            if (f.Length > 0 && !Matches(e, f))
                continue;
            _rows.Add(e);
        }
    }

    private static bool Matches(JsDiagEntry e, string f)
    {
        static bool Has(string? s, string f) => s != null && s.Contains(f, StringComparison.OrdinalIgnoreCase);
        return Has(e.Message, f) || Has(e.Note, f) || Has(e.Member, f) || Has(e.Kind, f) || Has(e.Source, f) || (e.File != null && Has(Loc(e), f));
    }

    /// <summary><c>file:line:col</c> relative to <see cref="JsDiag.RelativeTo"/> (a web page's folder), the project, or the
    /// working directory.</summary>
    private static string Loc(JsDiagEntry e)
    {
        if (_locs.TryGetValue(e, out var s))
            return s;
        s = Rel(e.File ?? "") + ":" + e.Line + (e.Col > 0 ? ":" + e.Col : "");
        _locs[e] = s;
        return s;
    }

    private static string Rel(string file)
    {
        string root = JsDiag.RelativeTo is { Length: > 0 } rt ? rt
            : WebHooks.PageProjectDir?.Invoke() is { Length: > 0 } pd ? pd : global::BdvEngine.Project.Root ?? Directory.GetCurrentDirectory();
        try
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (!rel.StartsWith("../../", StringComparison.Ordinal))
                return rel;
        }
        catch { }
        return file;
    }

    private static string EntryText(JsDiagEntry e, bool withStack)
    {
        var sb = new StringBuilder();
        sb.Append('[').Append(e.Level switch
        {
            JsDiagLevel.Gap => "gap",
            JsDiagLevel.Error => "error",
            _ => "warn"
        }).Append("] ");
        if (e.File != null)
            sb.Append(Loc(e)).Append("  ");
        sb.Append(e.Message.Replace("\n", "\n    "));
        if (e.Level == JsDiagLevel.Gap || e.Count > 1)
            sb.Append("  ×").Append(e.Count);
        if (e.Note != null)
            sb.Append(e.Level == JsDiagLevel.Gap ? "  → " + e.Note : "  (" + e.Note + ")");
        if (withStack && e.Stack != null)
            foreach (var s in StackLines(e.Stack))
                sb.Append("\n    ").Append(s);
        return sb.ToString();
    }

    private static void Copy()
    {
        var sb = new StringBuilder();
        foreach (var e in _rows)
            sb.Append(EntryText(e, withStack: _open.Contains(e))).Append('\n');
        int n = _rows.Count;
        SetClipboard(sb.ToString(), $"copied {n} entr{(n == 1 ? "y" : "ies")}");
    }

    /// <summary>ImGui's clipboard (a field in the console pastes it) and the system's (pbcopy & co., off the frame).</summary>
    private static void SetClipboard(string text, string toast)
    {
        ImGui.SetClipboardText(text);
        Task.Run(() => BdvEngine.Gui.Clipboard.SetText(text));
        _toast = toast;
        _toastUntil = Stopwatch.GetTimestamp() + 2 * Stopwatch.Frequency;
    }

    private static void OpenInCodeEditor(JsDiagEntry e)
    {
        if (e.File == null || !File.Exists(e.File))
            return;
        string? err = null;
        try
        {
            err = EditorHooks.OpenInCodeEditor is { } open
                ? open(e.File, e.Line, Math.Max(1, e.Col))
                : "no code editor settings (the BdvEngine.Editor plugin is not in this game)";
        }
        catch (Exception x) { err = x.Message; }
        _toast = err == null ? "opened " + Loc(e) : "could not open the code editor: " + err;
        _toastUntil = Stopwatch.GetTimestamp() + 3 * Stopwatch.Frequency;
    }

    // ── helpers ──
    private static Vector4 LevelColor(JsDiagLevel l) => l switch { JsDiagLevel.Gap => CGap, JsDiagLevel.Error => CErr, _ => CWarn };
    private static uint U(Vector4 c) => ImGui.ColorConvertFloat4ToU32(c);
    private static Vector4 WithA(Vector4 c, float a) => new(c.X, c.Y, c.Z, a);
    private static string FirstLine(string s)
    {
        int i = s.IndexOf('\n');
        return (i < 0 ? s : s[..i]).TrimEnd('\r');
    }
    private static string Fit(string s, int chars)
    {
        if (chars <= 1)
            return "";
        return s.Length <= chars ? s : s[..(chars - 1)] + (NiceGlyphs ? "…" : "~");
    }
    private static IEnumerable<string> Wrap(string s, int chars)
    {
        chars = Math.Max(8, chars);
        for (int i = 0; i < s.Length; i += chars)
            yield return s.Substring(i, Math.Min(chars, s.Length - i));
        if (s.Length == 0)
            yield return "";
    }
    /// <summary>A tooltip for the last item, after a short hover.</summary>
    private static void Tip(string text)
    {
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.DelayShort))
            TipNow(text);
    }
    private static void TipNow(string text)
    {
        ImGui.BeginTooltip();
        ImGui.TextUnformatted(text);
        ImGui.EndTooltip();
    }

    private const int VarCount = 9;
    private static void PushVars()
    {
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.ChildBorderSize, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(7, 3));
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 3f);
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(6, 4));
        ImGui.PushStyleVar(ImGuiStyleVar.ScrollbarSize, 11f);
        ImGui.PushStyleVar(ImGuiStyleVar.PopupRounding, 4f);
    }

    private static int PushColors()
    {
        void C(ImGuiCol c, Vector4 v) => ImGui.PushStyleColor(c, v);
        Vector4 V(float r, float g, float b, float a = 1f) => new(r, g, b, a);
        C(ImGuiCol.WindowBg, CBg);
        C(ImGuiCol.ChildBg, V(0, 0, 0, 0));
        C(ImGuiCol.PopupBg, V(0.12f, 0.133f, 0.153f, 0.98f));
        C(ImGuiCol.Border, V(0.06f, 0.07f, 0.08f));
        C(ImGuiCol.Text, CText);
        C(ImGuiCol.TextDisabled, CDim);
        C(ImGuiCol.FrameBg, V(0.17f, 0.185f, 0.21f));
        C(ImGuiCol.FrameBgHovered, V(0.22f, 0.24f, 0.27f));
        C(ImGuiCol.FrameBgActive, V(0.25f, 0.28f, 0.32f));
        C(ImGuiCol.Button, V(0.205f, 0.225f, 0.255f));
        C(ImGuiCol.ButtonHovered, V(0.27f, 0.30f, 0.345f));
        C(ImGuiCol.ButtonActive, V(0.24f, 0.42f, 0.70f));
        C(ImGuiCol.Header, V(0.215f, 0.238f, 0.27f));
        C(ImGuiCol.HeaderHovered, V(0.26f, 0.29f, 0.335f));
        C(ImGuiCol.HeaderActive, V(0.24f, 0.42f, 0.70f, 0.85f));
        C(ImGuiCol.ScrollbarBg, V(0, 0, 0, 0.12f));
        C(ImGuiCol.ScrollbarGrab, V(0.30f, 0.33f, 0.38f));
        C(ImGuiCol.ScrollbarGrabHovered, V(0.38f, 0.42f, 0.48f));
        C(ImGuiCol.ScrollbarGrabActive, V(0.45f, 0.50f, 0.57f));
        C(ImGuiCol.TextSelectedBg, V(0.36f, 0.62f, 0.98f, 0.35f));
        C(ImGuiCol.NavCursor, CAccent);
        return 21;
    }
}
