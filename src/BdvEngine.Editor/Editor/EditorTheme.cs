using System.Numerics;
using System.Runtime.InteropServices;
using ImGuiNET;

namespace BdvEngine.Editor;

/// <summary>Icons: plain Unicode glyphs from the UI font, plus symbols merged in from Apple Symbols.</summary>
public static class Icons
{
    public const string Play = "\u25B6", Pause = "\u2016", Step = "\u21E5", Stop = "\u25A0", Reload = "\u21BB";
    public const string Eye = "\u25C9", EyeOff = "\u25CB", Gear = "\u2699", Target = "\u2316", Grid = "\u229E";
    public const string Move = "\u2295", Rotate = "\u27F2", Scale = "\u2921", Search = "\u2315", Warning = "\u26A0";
    public const string Error = "\u2A2F", Check = "\u2713", Light = "\u2600", Mesh = "\u25C6", Node = "\u25CB", Dot = "\u2022";
    public const string Link = "\u2197", Menu = "\u2630", Star = "\u2605", Snap = "\u2299", World = "\u25CE", Local = "\u25C7";
    public const string Right = "\u25B8", Down = "\u25BE", Arrow = "\u2192", Back = "\u2190", Code = "\u2318", Flag = "\u2691";
    public const string Bone = "\u2194", Box = "\u25A1", Camera = "\u2316", Home = "\u2302", Copy = "\u2398", Script = "\u2261";
    public const string Signal = "\u21AF", Group = "\u25A3", Scene = "\u25F0", Instance = "\u29C9", Folder = "\u25B8", File = "\u25A1";
    public const string Rewind = "\u25C0";
}

/// <summary>The editor's look: a dark theme, crisp fonts at the display's pixel ratio, and the palette panels use.</summary>
public static class EditorTheme
{
    public static readonly Vector3 Background = new(0.105f, 0.118f, 0.137f);

    public static readonly Vector4 Text = new(0.88f, 0.90f, 0.93f, 1f);
    public static readonly Vector4 TextDim = new(0.55f, 0.58f, 0.63f, 1f);
    public static readonly Vector4 Accent = new(0.36f, 0.62f, 0.98f, 1f);
    public static readonly Vector4 AccentSoft = new(0.36f, 0.62f, 0.98f, 0.35f);
    public static readonly Vector4 Ok = new(0.45f, 0.82f, 0.50f, 1f);
    public static readonly Vector4 Warn = new(0.98f, 0.78f, 0.35f, 1f);
    public static readonly Vector4 Err = new(1.00f, 0.42f, 0.40f, 1f);
    /// <summary>Graceful engine gaps (the Console's Gaps category, the F12 overlay console).</summary>
    public static readonly Vector4 Gap = new(0.74f, 0.58f, 1.00f, 1f);
    public static readonly Vector4 Link = new(0.50f, 0.75f, 1.00f, 1f);
    public static readonly Vector4 Override = new(0.98f, 0.70f, 0.30f, 1f);
    public static readonly Vector4 Selection = new(1.00f, 0.62f, 0.15f, 1f);
    public static readonly Vector4 AxisX = new(0.95f, 0.30f, 0.32f, 1f);
    public static readonly Vector4 AxisY = new(0.45f, 0.85f, 0.30f, 1f);
    public static readonly Vector4 AxisZ = new(0.30f, 0.55f, 1.00f, 1f);
    // syntax colours
    public static readonly Vector4 SynKeyword = new(0.80f, 0.55f, 0.95f, 1f);
    public static readonly Vector4 SynType = new(0.40f, 0.82f, 0.80f, 1f);
    public static readonly Vector4 SynString = new(0.85f, 0.72f, 0.50f, 1f);
    public static readonly Vector4 SynComment = new(0.45f, 0.60f, 0.45f, 1f);
    public static readonly Vector4 SynNumber = new(0.70f, 0.85f, 0.55f, 1f);
    public static readonly Vector4 SynMethod = new(0.90f, 0.86f, 0.60f, 1f);
    public static readonly Vector4 SynPre = new(0.60f, 0.60f, 0.70f, 1f);

    public static ImFontPtr UiFont, MonoFont, SmallFont, HeadFont;
    public static bool FontsLoaded
    {
        get; private set;
    }
    public static float FontPixelRatio { get; private set; } = 1f;

    public const float UiSize = 15f, MonoSize = 13.5f, SmallSize = 12.5f, HeadSize = 17f;

    public static float InitialPixelRatio(Engine e)
    {
        try
        {
            if (EditorHostLink.Create()?.WindowSize() is { Dpr: > 0 } ws)
                return ws.Dpr;
            var w = e.EditorWindow;
            if (w.Size.X > 0)
                return Math.Clamp(w.FramebufferSize.X / (float)w.Size.X, 1f, 3f);
        }
        catch { }
        return 1f;
    }

    private static readonly string[] UiCandidates =
    {
        "/System/Library/Fonts/SFNS.ttf", "/System/Library/Fonts/Supplemental/Arial.ttf", "/System/Library/Fonts/Helvetica.ttc",
        "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf", "C:/Windows/Fonts/segoeui.ttf",
    };
    private static readonly string[] MonoCandidates =
    {
        "/System/Library/Fonts/SFNSMono.ttf", "/System/Library/Fonts/Menlo.ttc", "/usr/share/fonts/truetype/dejavu/DejaVuSansMono.ttf",
        "C:/Windows/Fonts/consola.ttf",
    };
    private static readonly string[] SymbolCandidates = { "/System/Library/Fonts/Apple Symbols.ttf", "/System/Library/Fonts/Menlo.ttc" };

    private static IntPtr _ranges, _symRanges;

    /// <summary>Docking, no imgui.ini in the working directory, and the editor fonts (built at
    /// <paramref name="dpr"/>× so text is crisp on a retina display). Call before the font atlas is built, or
    /// between frames followed by a font texture rebuild.</summary>
    public static unsafe void ConfigureIo(float dpr)
    {
        var io = ImGui.GetIO();
        io.ConfigFlags |= ImGuiConfigFlags.DockingEnable;
        io.NativePtr->IniFilename = null;    // the editor persists its layout itself (~/.bdv-editor)
        io.ConfigWindowsMoveFromTitleBarOnly = true;
        if (FontsLoaded)
            return;
        dpr = Math.Clamp(dpr, 1f, 3f);
        FontPixelRatio = dpr;
        if (_ranges == IntPtr.Zero)
        {
            _ranges = Ranges(0x0020, 0x00FF, 0x0100, 0x017F, 0x0370, 0x03FF, 0x2000, 0x206F, 0x2190, 0x21FF, 0x2200, 0x22FF, 0x2300, 0x23FF,
                             0x2500, 0x25FF, 0x2600, 0x26FF, 0x2700, 0x27BF, 0x27F0, 0x27FF, 0x2900, 0x297F, 0x2980, 0x29FF, 0x2A00, 0x2AFF);
            _symRanges = Ranges(0x2190, 0x21FF, 0x2200, 0x22FF, 0x2300, 0x23FF, 0x2500, 0x25FF, 0x2600, 0x26FF, 0x2700, 0x27BF,
                                0x27F0, 0x27FF, 0x2900, 0x297F, 0x2980, 0x29FF, 0x2A00, 0x2AFF);
        }
        var fonts = io.Fonts;
        fonts.Clear();
        UiFont = AddFont(fonts, UiCandidates, UiSize * dpr, merge: false, _ranges);
        AddSymbols(fonts, UiSize * dpr);
        MonoFont = AddFont(fonts, MonoCandidates, MonoSize * dpr, merge: false, _ranges);
        AddSymbols(fonts, MonoSize * dpr);
        SmallFont = AddFont(fonts, UiCandidates, SmallSize * dpr, merge: false, _ranges);
        AddSymbols(fonts, SmallSize * dpr);
        HeadFont = AddFont(fonts, UiCandidates, HeadSize * dpr, merge: false, _ranges);
        AddSymbols(fonts, HeadSize * dpr);   // headers show icons too (⧉ instance, ◆ mesh…)
        io.FontGlobalScale = 1f / dpr;
        io.NativePtr->FontDefault = UiFont.NativePtr;
        FontsLoaded = true;
        ApplyStyle();
    }

    private static unsafe ImFontPtr AddFont(ImFontAtlasPtr fonts, string[] candidates, float px, bool merge, IntPtr ranges)
    {
        foreach (var path in candidates)
        {
            if (!File.Exists(path))
                continue;
            var cfg = ImGuiNative.ImFontConfig_ImFontConfig();
            cfg->MergeMode = (byte)(merge ? 1 : 0);
            cfg->OversampleH = 2;
            cfg->OversampleV = 1;
            cfg->PixelSnapH = 1;
            var f = fonts.AddFontFromFileTTF(path, px, cfg, ranges);
            ImGuiNative.ImFontConfig_destroy(cfg);
            if (f.NativePtr != null)
                return f;
        }
        return fonts.AddFontDefault();
    }

    private static unsafe void AddSymbols(ImFontAtlasPtr fonts, float px)
    {
        foreach (var path in SymbolCandidates)
        {
            if (!File.Exists(path))
                continue;
            var cfg = ImGuiNative.ImFontConfig_ImFontConfig();
            cfg->MergeMode = 1;
            cfg->OversampleH = 2;
            cfg->OversampleV = 1;
            cfg->GlyphOffset = new Vector2(0, px * 0.02f);
            fonts.AddFontFromFileTTF(path, px, cfg, _symRanges);
            ImGuiNative.ImFontConfig_destroy(cfg);
            return;
        }
    }

    private static IntPtr Ranges(params int[] pairs)
    {
        var p = Marshal.AllocHGlobal((pairs.Length + 1) * sizeof(ushort));   // lives for the process: the atlas keeps the pointer
        for (int i = 0; i < pairs.Length; i++)
            Marshal.WriteInt16(p, i * 2, (short)(ushort)pairs[i]);
        Marshal.WriteInt16(p, pairs.Length * 2, 0);
        return p;
    }

    public static void ApplyStyle()
    {
        var s = ImGui.GetStyle();
        s.WindowPadding = new Vector2(8, 8);
        s.FramePadding = new Vector2(6, 3);
        s.CellPadding = new Vector2(6, 3);
        s.ItemSpacing = new Vector2(7, 5);
        s.ItemInnerSpacing = new Vector2(5, 4);
        s.IndentSpacing = 14;
        s.ScrollbarSize = 12;
        s.GrabMinSize = 9;
        s.WindowBorderSize = 1;
        s.ChildBorderSize = 1;
        s.PopupBorderSize = 1;
        s.FrameBorderSize = 0;
        s.TabBorderSize = 0;
        s.WindowRounding = 4;
        s.ChildRounding = 3;
        s.FrameRounding = 3;
        s.PopupRounding = 4;
        s.ScrollbarRounding = 6;
        s.GrabRounding = 3;
        s.TabRounding = 3;
        s.WindowTitleAlign = new Vector2(0f, 0.5f);
        s.WindowMenuButtonPosition = ImGuiDir.None;
        s.DockingSeparatorSize = 2;
        s.SeparatorTextBorderSize = 1;

        var c = s.Colors;
        Vector4 C(float r, float g, float b, float a = 1f) => new(r, g, b, a);
        var bg = C(0.135f, 0.150f, 0.172f);
        var bgDark = C(0.105f, 0.118f, 0.137f);
        var panel = C(0.160f, 0.176f, 0.200f);
        var frame = C(0.205f, 0.225f, 0.255f);
        var frameHi = C(0.255f, 0.280f, 0.320f);
        c[(int)ImGuiCol.Text] = Text;
        c[(int)ImGuiCol.TextDisabled] = TextDim;
        c[(int)ImGuiCol.WindowBg] = bg;
        c[(int)ImGuiCol.ChildBg] = C(0, 0, 0, 0);
        c[(int)ImGuiCol.PopupBg] = C(0.120f, 0.133f, 0.153f, 0.98f);
        c[(int)ImGuiCol.Border] = C(0.06f, 0.07f, 0.08f, 1f);
        c[(int)ImGuiCol.BorderShadow] = C(0, 0, 0, 0);
        c[(int)ImGuiCol.FrameBg] = frame;
        c[(int)ImGuiCol.FrameBgHovered] = frameHi;
        c[(int)ImGuiCol.FrameBgActive] = C(0.29f, 0.32f, 0.37f);
        c[(int)ImGuiCol.TitleBg] = bgDark;
        c[(int)ImGuiCol.TitleBgActive] = bgDark;
        c[(int)ImGuiCol.TitleBgCollapsed] = bgDark;
        c[(int)ImGuiCol.MenuBarBg] = bgDark;
        c[(int)ImGuiCol.ScrollbarBg] = C(0, 0, 0, 0.10f);
        c[(int)ImGuiCol.ScrollbarGrab] = C(0.30f, 0.33f, 0.38f);
        c[(int)ImGuiCol.ScrollbarGrabHovered] = C(0.38f, 0.42f, 0.48f);
        c[(int)ImGuiCol.ScrollbarGrabActive] = C(0.45f, 0.50f, 0.57f);
        c[(int)ImGuiCol.CheckMark] = Accent;
        c[(int)ImGuiCol.SliderGrab] = C(0.36f, 0.62f, 0.98f, 0.80f);
        c[(int)ImGuiCol.SliderGrabActive] = Accent;
        c[(int)ImGuiCol.Button] = C(0.225f, 0.248f, 0.282f);
        c[(int)ImGuiCol.ButtonHovered] = C(0.29f, 0.32f, 0.37f);
        c[(int)ImGuiCol.ButtonActive] = C(0.24f, 0.42f, 0.70f);
        c[(int)ImGuiCol.Header] = C(0.215f, 0.238f, 0.270f);
        c[(int)ImGuiCol.HeaderHovered] = C(0.26f, 0.29f, 0.335f);
        c[(int)ImGuiCol.HeaderActive] = C(0.24f, 0.42f, 0.70f, 0.85f);
        c[(int)ImGuiCol.Separator] = C(0.07f, 0.08f, 0.09f);
        c[(int)ImGuiCol.SeparatorHovered] = AccentSoft;
        c[(int)ImGuiCol.SeparatorActive] = Accent;
        c[(int)ImGuiCol.ResizeGrip] = C(0, 0, 0, 0);
        c[(int)ImGuiCol.ResizeGripHovered] = AccentSoft;
        c[(int)ImGuiCol.ResizeGripActive] = Accent;
        c[(int)ImGuiCol.Tab] = bgDark;
        c[(int)ImGuiCol.TabHovered] = C(0.22f, 0.25f, 0.29f);
        c[(int)ImGuiCol.TabSelected] = bg;
        c[(int)ImGuiCol.TabSelectedOverline] = Accent;
        c[(int)ImGuiCol.TabDimmed] = bgDark;
        c[(int)ImGuiCol.TabDimmedSelected] = bg;
        c[(int)ImGuiCol.TabDimmedSelectedOverline] = C(0, 0, 0, 0);
        c[(int)ImGuiCol.DockingPreview] = AccentSoft;
        c[(int)ImGuiCol.DockingEmptyBg] = bgDark;
        c[(int)ImGuiCol.TableHeaderBg] = panel;
        c[(int)ImGuiCol.TableBorderStrong] = C(0.07f, 0.08f, 0.09f);
        c[(int)ImGuiCol.TableBorderLight] = C(0.10f, 0.11f, 0.13f);
        c[(int)ImGuiCol.TableRowBg] = C(0, 0, 0, 0);
        c[(int)ImGuiCol.TableRowBgAlt] = C(1, 1, 1, 0.025f);
        c[(int)ImGuiCol.TextSelectedBg] = C(0.36f, 0.62f, 0.98f, 0.35f);
        c[(int)ImGuiCol.NavCursor] = Accent;
        c[(int)ImGuiCol.ModalWindowDimBg] = C(0, 0, 0, 0.45f);
        c[(int)ImGuiCol.PlotHistogram] = Accent;
        c[(int)ImGuiCol.PlotLines] = Accent;
    }

    /// <summary><paramref name="f"/> when the editor fonts are loaded, else the current font.</summary>
    public static unsafe ImFontPtr Or(ImFontPtr f) => f.NativePtr != null ? f : ImGui.GetFont();

    public static uint U32(Vector4 c) => ImGui.ColorConvertFloat4ToU32(c);
    public static Vector4 WithAlpha(Vector4 c, float a) => new(c.X, c.Y, c.Z, a);

    // Text helpers that never treat the text as a printf format (a '%' in a name or a line of code stays a '%').
    public static void Dim(string text)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, TextDim);
        ImGui.TextUnformatted(text);
        ImGui.PopStyleColor();
    }
    public static void Colored(Vector4 color, string text)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, color);
        ImGui.TextUnformatted(text);
        ImGui.PopStyleColor();
    }
    public static void Bullet(string text)
    {
        ImGui.Bullet();
        ImGui.SameLine();
        ImGui.TextUnformatted(text);
    }
    public static void Wrapped(string text)
    {
        ImGui.PushTextWrapPos(0);
        ImGui.TextUnformatted(text);
        ImGui.PopTextWrapPos();
    }
    public static void TipNow(string text)
    {
        ImGui.BeginTooltip();
        ImGui.PushTextWrapPos(ImGui.GetFontSize() * 36);
        ImGui.TextUnformatted(text);
        ImGui.PopTextWrapPos();
        ImGui.EndTooltip();
    }

    /// <summary>A small grey label + tooltip, the editor's standard "hint" text.</summary>
    public static void Hint(string text)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, TextDim);
        ImGui.TextUnformatted(text);
        ImGui.PopStyleColor();
    }

    public static void Tooltip(string text)
    {
        if (!ImGui.IsItemHovered(ImGuiHoveredFlags.DelayShort | ImGuiHoveredFlags.AllowWhenDisabled))
            return;
        ImGui.BeginTooltip();
        ImGui.PushTextWrapPos(ImGui.GetFontSize() * 30);
        ImGui.TextUnformatted(text);
        ImGui.PopTextWrapPos();
        ImGui.EndTooltip();
    }

    /// <summary>An icon/text button that renders "on" when <paramref name="active"/>.</summary>
    public static bool Toggle(string label, bool active, string? tip = null, Vector2 size = default)
    {
        if (active)
        {
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.24f, 0.42f, 0.70f, 1f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.29f, 0.49f, 0.80f, 1f));
        }
        bool hit = ImGui.Button(label, size);
        if (active)
            ImGui.PopStyleColor(2);
        if (tip != null)
            Tooltip(tip);
        return hit;
    }

    /// <summary>Small borderless button for toolbars / rows.</summary>
    public static bool IconButton(string label, string? tip = null)
    {
        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0, 0, 0, 0));
        bool hit = ImGui.SmallButton(label);
        ImGui.PopStyleColor();
        if (tip != null)
            Tooltip(tip);
        return hit;
    }

    /// <summary>Text that looks and acts like a hyperlink. Returns true when clicked.</summary>
    public static bool LinkText(string text, string? tip = null)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, Link);
        ImGui.TextUnformatted(text);
        ImGui.PopStyleColor();
        bool hovered = ImGui.IsItemHovered();
        if (hovered)
        {
            var min = ImGui.GetItemRectMin();
            var max = ImGui.GetItemRectMax();
            ImGui.GetWindowDrawList().AddLine(new Vector2(min.X, max.Y), max, U32(Link));
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            if (tip != null)
                Tooltip(tip);
        }
        return hovered && ImGui.IsItemClicked();
    }
}
