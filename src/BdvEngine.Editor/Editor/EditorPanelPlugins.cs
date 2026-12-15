namespace BdvEngine.Editor;

/// <summary>Where a panel goes in the default layout (and, the first time it appears, in a saved one).</summary>
public enum DockArea
{
    /// <summary>Left column, top: with Scene.</summary>
    Left,
    /// <summary>With Files (the bottom-left group, next to Assets).</summary>
    LeftBottom,
    /// <summary>Right column: with Inspector.</summary>
    Right,
    /// <summary>Bottom row, left part: with Assets, Files and Dev Views.</summary>
    BottomLeft,
    /// <summary>Bottom row, right part: with Console.</summary>
    Bottom,
    /// <summary>The centre: with Viewport.</summary>
    Center,
}

/// <summary>
/// Marks a <see cref="Panel"/> subclass the editor creates automatically: it needs a constructor taking the
/// <see cref="EditorShell"/>, is drawn every editor frame and is listed under <b>View</b> by <see cref="MenuName"/>.
/// Lets feature panels (asset browser, dev views, data tables, code navigation…) live in their own files without
/// editing the shell. The shell docks it in <see cref="Dock"/>, keeps its open state across reloads and sessions, and
/// finds it by name (<c>/editor/focus?panel=assets</c>).
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
internal sealed class EditorPanelAttribute(string menuName, int order = 100, bool openByDefault = false) : Attribute
{
    public string MenuName { get; } = menuName;
    /// <summary>Position in the View menu among plugin panels (lower first).</summary>
    public int Order { get; } = order;
    /// <summary>Open on first launch (otherwise the user opens it from View).</summary>
    public bool OpenByDefault { get; } = openByDefault;
    /// <summary>Where the default layout docks it (as a tab of that area).</summary>
    public DockArea Dock { get; set; } = DockArea.Bottom;
    /// <summary>The key its state is saved under and <c>FocusPanel</c> accepts (default: the menu name, lower case,
    /// without spaces).</summary>
    public string? Key
    {
        get; set;
    }
}

/// <summary>Discovery of <see cref="EditorPanelAttribute"/> panels (engine assembly).</summary>
internal static class EditorPanelPlugins
{
    public static List<(string Name, Panel Panel, EditorPanelAttribute Info)> Discover(EditorShell shell)
    {
        var list = new List<(string Name, Panel Panel, EditorPanelAttribute Info)>();
        foreach (var t in typeof(Panel).Assembly.GetTypes())
        {
            if (t.IsAbstract || !typeof(Panel).IsAssignableFrom(t))
                continue;
            if (t.GetCustomAttributes(typeof(EditorPanelAttribute), false) is not [EditorPanelAttribute a])
                continue;
            try
            {
                var p = (Panel)Activator.CreateInstance(t, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public |
                                                           System.Reflection.BindingFlags.NonPublic, null, [shell], null)!;
                p.Open = a.OpenByDefault;
                p.DockHint = a.Dock;
                list.Add((a.MenuName, p, a));
            }
            catch (Exception e) { Console.Error.WriteLine($"[editor] panel {t.Name} failed to start: {e.InnerException?.Message ?? e.Message}"); }
        }
        return list.OrderBy(x => x.Info.Order).ThenBy(x => x.Name, StringComparer.Ordinal).ToList();
    }

    /// <summary>The key a plugin panel's state is saved under ("Data Tables" → "datatables").</summary>
    public static string KeyOf(string name, EditorPanelAttribute a)
        => a.Key ?? new string(name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
}
