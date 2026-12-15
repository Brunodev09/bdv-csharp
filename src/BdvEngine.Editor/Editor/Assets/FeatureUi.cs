using System.Numerics;
using ImGuiNET;

namespace BdvEngine.Editor;

/// <summary>Small UI pieces shared by the feature panels (Assets, Dev Views, Data Tables, Code), in the shell's look.</summary>
internal static class FeatureUi
{
    /// <summary>A search field with an icon hint and a clear button. Returns true when the text changed.</summary>
    public static bool SearchBox(string id, string hint, ref string text, float width = -1, bool focus = false)
    {
        if (focus)
            ImGui.SetKeyboardFocusHere();
        float clearW = text.Length > 0 ? 22 : 0;
        ImGui.SetNextItemWidth(width < 0 ? ImGui.GetContentRegionAvail().X - clearW + width + 1 : width - clearW);
        bool changed = ImGui.InputTextWithHint(id, $"{Icons.Search} {hint}", ref text, 256);
        if (text.Length > 0)
        {
            ImGui.SameLine(0, 2);
            if (EditorTheme.IconButton($"{Icons.Error}{id}c", "Clear (Esc)"))
            {
                text = "";
                changed = true;
            }
        }
        if (ImGui.IsItemFocused() && ImGui.IsKeyPressed(ImGuiKey.Escape) && text.Length > 0)
        {
            text = "";
            changed = true;
        }
        return changed;
    }

    /// <summary>A rounded label chip (kind badges, counts). Returns true when clicked.</summary>
    public static bool Chip(string text, Vector4 color, bool active = true, string? tip = null)
    {
        var dl = ImGui.GetWindowDrawList();
        var pad = new Vector2(6, 1);
        var sz = ImGui.CalcTextSize(text) + pad * 2;
        var p = ImGui.GetCursorScreenPos();
        bool hit = ImGui.InvisibleButton($"##chip{text}{p.X}{p.Y}", sz);
        bool hov = ImGui.IsItemHovered();
        var bg = EditorTheme.WithAlpha(color, active ? (hov ? 0.42f : 0.30f) : (hov ? 0.16f : 0.08f));
        dl.AddRectFilled(p, p + sz, EditorTheme.U32(bg), sz.Y * 0.5f);
        dl.AddText(p + pad, EditorTheme.U32(active ? EditorTheme.Text : EditorTheme.TextDim), text);
        if (tip != null && hov)
            EditorTheme.TipNow(tip);
        return hit;
    }

    /// <summary>A small coloured kind tag drawn inline (no interaction).</summary>
    public static void Tag(string text, Vector4 color)
    {
        var dl = ImGui.GetWindowDrawList();
        var font = EditorTheme.Or(EditorTheme.SmallFont);
        ImGui.PushFont(font);
        var pad = new Vector2(4, 0);
        var sz = ImGui.CalcTextSize(text) + pad * 2;
        var p = ImGui.GetCursorScreenPos() + new Vector2(0, 1);
        dl.AddRectFilled(p, p + sz, EditorTheme.U32(EditorTheme.WithAlpha(color, 0.22f)), 3);
        dl.AddText(p + pad, EditorTheme.U32(color), text);
        ImGui.Dummy(sz);
        ImGui.PopFont();
    }

    /// <summary>Colour for a symbol / asset kind.</summary>
    public static Vector4 KindColor(string kind) => kind switch
    {
        "class" or "record" or "struct" or "record struct" or "interface" or "enum" or "delegate" => EditorTheme.SynType,
        "method" or "constructor" or "operator" => EditorTheme.SynMethod,
        "property" or "indexer" or "field" or "const" or "enum member" or "event" => EditorTheme.SynNumber,
        "model" => EditorTheme.Warn,
        "texture" => EditorTheme.SynNumber,
        "material" => new Vector4(0.95f, 0.55f, 0.75f, 1f),
        "audio" => new Vector4(0.55f, 0.85f, 0.95f, 1f),
        "scene" or "prefab" => EditorTheme.Link,
        "data" or "resource" => EditorTheme.SynString,
        "font" or "style" or "ui" => EditorTheme.SynKeyword,
        _ => EditorTheme.TextDim,
    };

    /// <summary>A short spinner glyph that turns while something loads.</summary>
    public static string Spinner => "◐◓◑◒"[(int)(ImGui.GetTime() * 8) % 4].ToString();

    /// <summary>Keyboard navigation for a flat list drawn by the caller: ↑/↓/PgUp/PgDn/Home/End move, Enter activates.
    /// Call <see cref="Handle"/> once per frame while the list's window is focused.</summary>
    public sealed class ListNav
    {
        public int Index = -1;
        public bool ScrollTo;
        public bool Handle(int count, bool focused)
        {
            if (!focused || count == 0 || ImGui.GetIO().WantTextInput && !ImGui.IsKeyDown(ImGuiKey.DownArrow) && !ImGui.IsKeyDown(ImGuiKey.UpArrow))
                return false;
            int old = Index;
            if (ImGui.IsKeyPressed(ImGuiKey.DownArrow))
                Index = Math.Min(count - 1, Index + 1);
            if (ImGui.IsKeyPressed(ImGuiKey.UpArrow))
                Index = Math.Max(0, Index - 1);
            if (ImGui.IsKeyPressed(ImGuiKey.PageDown))
                Index = Math.Min(count - 1, Index + 12);
            if (ImGui.IsKeyPressed(ImGuiKey.PageUp))
                Index = Math.Max(0, Index - 12);
            if (ImGui.IsKeyPressed(ImGuiKey.Home) && !ImGui.GetIO().WantTextInput)
                Index = 0;
            if (ImGui.IsKeyPressed(ImGuiKey.End) && !ImGui.GetIO().WantTextInput)
                Index = count - 1;
            if (Index != old)
                ScrollTo = true;
            Index = Math.Clamp(Index, -1, count - 1);
            return Index >= 0 && (ImGui.IsKeyPressed(ImGuiKey.Enter) || ImGui.IsKeyPressed(ImGuiKey.KeypadEnter));
        }
    }

    /// <summary>Draw <paramref name="count"/> rows of height <paramref name="rowH"/> virtualised.</summary>
    public static unsafe void Clipped(int count, float rowH, Action<int> row, ListNav? nav = null)
    {
        if (nav is { ScrollTo: true, Index: >= 0 })
        {
            float y = nav.Index * rowH, top = ImGui.GetScrollY(), h = ImGui.GetWindowHeight();
            if (y < top)
                ImGui.SetScrollY(y);
            else if (y + rowH > top + h - rowH)
                ImGui.SetScrollY(y - h + rowH * 2);
            nav.ScrollTo = false;
        }
        var clipper = new ImGuiListClipperPtr(ImGuiNative.ImGuiListClipper_ImGuiListClipper());
        clipper.Begin(count, rowH);
        while (clipper.Step())
            for (int i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
                row(i);
        clipper.End();
        clipper.Destroy();
    }

    /// <summary>"path/to/File.cs:123" relative to the project (or the engine).</summary>
    public static string Where(EditorShell s, string file, int line)
    {
        var rel = CreationSites.Relative(file, s.ProjectRoot);
        return line > 0 ? $"{rel}:{line}" : rel;
    }

    /// <summary>Right-aligned dim text on the current line.</summary>
    public static void RightDim(string text)
    {
        float w = ImGui.CalcTextSize(text).X;
        ImGui.SameLine();
        float avail = ImGui.GetContentRegionAvail().X;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(8, avail - w));
        EditorTheme.Dim(text);
    }

    /// <summary>ImGui.BeginTabItem with flags but no close button (ImGui.NET only wraps the ref-bool overload).</summary>
    public static unsafe bool BeginTabItem(string label, ImGuiTabItemFlags flags)
    {
        int n = System.Text.Encoding.UTF8.GetByteCount(label);
        byte* buf = stackalloc byte[n + 1];
        fixed (char* c = label)
            System.Text.Encoding.UTF8.GetBytes(c, label.Length, buf, n);
        buf[n] = 0;
        return ImGuiNative.igBeginTabItem(buf, null, flags) != 0;
    }

    public static string Bytes(long n) => n switch
    {
        < 1024 => $"{n} B",
        < 1024 * 1024 => $"{n / 1024.0:0.#} KB",
        _ => $"{n / (1024.0 * 1024):0.#} MB",
    };
}
