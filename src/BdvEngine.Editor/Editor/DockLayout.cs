using System.Numerics;
using System.Runtime.InteropServices;
using ImGuiNET;

namespace BdvEngine.Editor;

/// <summary>The default docked layout, built with Dear ImGui's DockBuilder (imgui_internal; not wrapped by ImGui.NET,
/// so called straight into cimgui). It reads like a sentence: what is in the scene (left), what it looks like (centre),
/// what the selection is (right); underneath, the project's material (assets, files, dev views) and what the running
/// game says (console, source, code, data).
/// <code>
/// ┌──────────┬────────────────────────────────────┬──────────────┐
/// │ Scene    │ Viewport                           │ Inspector ·  │
/// │          │                                    │ Signals ·    │
/// │          │                                    │ Project ·    │
/// ├──────────┴──────────────┬─────────────────────┤ History      │
/// │ Assets · Files ·        │ Console · Source ·  │              │
/// │ Dev Views               │ Code · Data · Game  │              │
/// └─────────────────────────┴─────────────────────┴──────────────┘
/// </code>
/// Plugin panels (<see cref="EditorPanelAttribute.Dock"/>) join their area as tabs.</summary>
internal static class DockLayout
{
    private const string Lib = "cimgui";

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern uint igDockBuilderAddNode(uint nodeId, int flags);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern void igDockBuilderRemoveNode(uint nodeId);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern void igDockBuilderSetNodeSize(uint nodeId, Vector2 size);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern unsafe uint igDockBuilderSplitNode(uint nodeId, int dir, float ratio, uint* outAtDir, uint* outOpposite);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern void igDockBuilderDockWindow([MarshalAs(UnmanagedType.LPUTF8Str)] string windowName, uint nodeId);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern void igDockBuilderFinish(uint nodeId);

    private const int DockSpaceFlag = 1 << 10;   // ImGuiDockNodeFlags_DockSpace (internal)
    private const int Left = 0, Right = 1, Up = 2, Down = 3;

    public const string Scene = "Scene###bdv_scene", Viewport = "Viewport###bdv_viewport", Inspector = "Inspector###bdv_inspector",
        Console = "Console###bdv_console", Files = "Files###bdv_files", Source = "Source###bdv_source", Data = "Objects###bdv_data",
        Stats = "Stats###bdv_stats", Project = "Project###bdv_project", Signals = "Signals & Groups###bdv_signals", History = "History###bdv_history",
        Game = "Game###bdv_game";

    /// <summary>The built-in window that marks an area in any layout (a plugin panel seen for the first time docks next to it).</summary>
    public static string AnchorOf(DockArea a) => a switch
    {
        DockArea.Left => Scene,
        DockArea.LeftBottom or DockArea.BottomLeft => Files,
        DockArea.Right => Inspector,
        DockArea.Center => Viewport,
        _ => Console,
    };

    /// <param name="plugins">plugin panel windows and their areas, docked as tabs after the built-in ones</param>
    public static unsafe void BuildDefault(uint dockspace, Vector2 size, IEnumerable<(string Title, DockArea Area)> plugins)
    {
        try
        {
            igDockBuilderRemoveNode(dockspace);
            igDockBuilderAddNode(dockspace, DockSpaceFlag);
            igDockBuilderSetNodeSize(dockspace, size);
            uint rest, top, left, right, bottom, bottomLeft, bottomRight;
            right = igDockBuilderSplitNode(dockspace, Right, 0.24f, null, &rest);
            bottom = igDockBuilderSplitNode(rest, Down, 0.31f, null, &top);
            left = igDockBuilderSplitNode(top, Left, 0.19f, null, &rest);
            bottomLeft = igDockBuilderSplitNode(bottom, Left, 0.55f, null, &bottomRight);
            var nodes = new Dictionary<DockArea, uint>
            {
                [DockArea.Left] = left,
                [DockArea.LeftBottom] = bottomLeft,
                [DockArea.Right] = right,
                [DockArea.BottomLeft] = bottomLeft,
                [DockArea.Center] = rest,
                [DockArea.Bottom] = bottomRight,
            };
            igDockBuilderDockWindow(Viewport, rest);
            igDockBuilderDockWindow(Scene, left);
            igDockBuilderDockWindow(Inspector, right);
            igDockBuilderDockWindow(Signals, right);
            igDockBuilderDockWindow(Project, right);
            igDockBuilderDockWindow(History, right);
            igDockBuilderDockWindow(Console, bottomRight);
            igDockBuilderDockWindow(Source, bottomRight);
            igDockBuilderDockWindow(Data, bottomRight);
            bool anyBottomLeft = false;
            foreach (var (title, area) in plugins)
            {
                igDockBuilderDockWindow(title, nodes[area]);
                anyBottomLeft |= area is DockArea.BottomLeft or DockArea.LeftBottom;
            }
            igDockBuilderDockWindow(Game, bottomRight);    // the game's own panel and the numbers last
            igDockBuilderDockWindow(Stats, bottomRight);
            // Files after the plugin tabs of its group (Assets first); with no plugin panels it holds the group alone
            igDockBuilderDockWindow(Files, bottomLeft);
            if (!anyBottomLeft)
                igDockBuilderDockWindow(Source, bottomLeft);
            igDockBuilderFinish(dockspace);
        }
        catch (Exception e) { System.Console.Error.WriteLine($"[editor] default layout failed ({e.Message}); panels float"); }
    }

    /// <summary>The DockId of a window in an imgui ini dump (0 = not docked / not found).</summary>
    public static uint DockIdOf(string ini, string windowTitle)
    {
        // windows titled "Name###id" are saved under their "###id" part
        int hash = windowTitle.IndexOf("###", StringComparison.Ordinal);
        var head = $"[Window][{(hash >= 0 ? windowTitle[hash..] : windowTitle)}]";
        int i = ini.IndexOf(head, StringComparison.Ordinal);
        if (i < 0)
            return 0;
        int end = ini.IndexOf("\n[", i + head.Length, StringComparison.Ordinal);
        var block = end < 0 ? ini[i..] : ini[i..end];
        foreach (var line in block.Split('\n'))
        {
            if (!line.StartsWith("DockId=", StringComparison.Ordinal))
                continue;
            var v = line[7..].Split(',')[0].Trim();
            if (v.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                v = v[2..];
            return uint.TryParse(v, System.Globalization.NumberStyles.HexNumber, null, out var id) ? id : 0;
        }
        return 0;
    }

    /// <summary>Does the ini dump know this window at all (it was seen in an earlier session)?</summary>
    public static bool IniHas(string ini, string windowTitle)
    {
        int hash = windowTitle.IndexOf("###", StringComparison.Ordinal);
        return ini.Contains($"[Window][{(hash >= 0 ? windowTitle[hash..] : windowTitle)}]", StringComparison.Ordinal);
    }
}

/// <summary>Base of the editor's dockable panels.</summary>
internal abstract class Panel
{
    protected readonly EditorShell S;
    public bool Open = true;
    public bool Focused
    {
        get; private set;
    }
    public bool Visible
    {
        get; private set;
    }
    /// <summary>[wyrdmark-editor] The last exception its content threw (shown in the panel; tools read it here), and how many
    /// times its content was drawn.</summary>
    internal string? LastError;
    internal long Draws;
    private bool _focusRequest, _lastOpen, _firstShown = true;
    protected abstract string Title
    {
        get;
    }
    /// <summary>The ImGui window title (with its <c>###id</c>).</summary>
    internal string WindowTitle => Title;
    /// <summary>Plugin panels: the area it docks into the first time it appears (see <see cref="EditorPanelAttribute.Dock"/>).</summary>
    internal DockArea? DockHint;
    protected virtual ImGuiWindowFlags Flags => ImGuiWindowFlags.None;
    protected virtual Vector2 Padding => new(-1, -1);

    protected Panel(EditorShell shell)
    {
        S = shell;
        _lastOpen = Open;
    }

    public void Focus()
    {
        Open = true;
        _focusRequest = true;
    }

    private string? _dockWith;
    /// <summary>[editor-save] Dock this panel as a tab of the window titled <paramref name="windowTitle"/> (next frame) and show it.</summary>
    public void DockWith(string windowTitle)
    {
        _dockWith = windowTitle;
        Focus();
    }

    /// <summary>Every editor frame, before the panel's Open check — also while it is closed or a hidden tab. For work that
    /// must go on regardless (finishing an async request, a batch, background thumbnails); check <see cref="Open"/> when
    /// it only matters while the panel shows.</summary>
    protected virtual void Tick()
    {
    }

    public void Draw()
    {
        try
        {
            Tick();
        }
        catch (Exception e) { System.Console.Error.WriteLine($"[editor] {GetType().Name}.Tick: {e.GetType().Name}: {e.Message}"); }
        if (Open != _lastOpen)
        {
            _lastOpen = Open;
            S.SaveStateSoon();
        }   // opened/closed: remembered across sessions
        if (!Open)
        {
            Focused = Visible = false;
            return;
        }
        if (_focusRequest)
        {
            ImGui.SetNextWindowFocus();
            _focusRequest = false;
        }
        if (_firstShown)
        {
            // a plugin panel the saved layout has never seen docks next to its area's anchor (the user's layout wins otherwise)
            _firstShown = false;
            if (DockHint is { } area && S.Frame > 0)
            {
                try
                {
                    var ini = ImGui.SaveIniSettingsToMemory();
                    if (!DockLayout.IniHas(ini, Title) && S.DockIdForArea(area, ini, this) is var id and not 0)
                        ImGui.SetNextWindowDockID(id, ImGuiCond.FirstUseEver);
                }
                catch { }
            }
        }
        if (_dockWith is { } with)   // [editor-save] move this panel into another's dock node (the code editor next to the Viewport)
        {
            _dockWith = null;
            try
            {
                if (DockLayout.DockIdOf(ImGui.SaveIniSettingsToMemory(), with) is var id and not 0)
                    ImGui.SetNextWindowDockID(id, ImGuiCond.Always);
            }
            catch { }
        }
        bool pad = Padding.X >= 0;
        if (pad)
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Padding);
        ImGui.SetNextWindowSize(new Vector2(420, 320), ImGuiCond.FirstUseEver);
        bool open = Open;
        bool vis = ImGui.Begin(Title, ref open, Flags);
        if (pad)
            ImGui.PopStyleVar();
        Open = open;
        Visible = vis;
        Focused = vis && ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows);
        if (vis)
        {
            try
            {
                DrawContent();
                Draws++;
            }
            catch (Exception e)
            {
                LastError = $"{e.GetType().Name}: {e.Message}";   // [wyrdmark-editor]
                EditorTheme.Colored(EditorTheme.Err, $"{GetType().Name}: {e.GetType().Name}: {e.Message}");
                if (ImGui.IsItemHovered())
                    EditorTheme.TipNow(e.ToString());
            }
        }
        ImGui.End();
    }

    protected abstract void DrawContent();
}
