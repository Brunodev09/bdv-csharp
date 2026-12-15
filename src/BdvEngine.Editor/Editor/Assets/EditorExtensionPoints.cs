using System.Text.Json.Nodes;
using ImGuiNET;

namespace BdvEngine.Editor;

// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────
//  Extension points the feature panels (Assets, Dev Views, Data Tables, Code) plug into, so they live in their
//  own folders without editing the shell. Two one-line hooks in shared editor code call into this file:
//    EditorApi.Dispatch  default:  EditorApiRoutes.Dispatch(_s, cmd, q) ?? throw …   (/editor/<prefix>/* routes)
//    ContextExport.Build first:    if (EditorContextHooks.Build(s, n, obj) is { } md) return md;
// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────

/// <summary>HTTP routes added by feature panels: <c>/editor/&lt;prefix&gt;/&lt;cmd&gt;?…</c> (and <c>/editor/&lt;prefix&gt;</c>).
/// Handlers run on the main thread between frames, like every other editor endpoint, and return a JSON object
/// (<c>ok</c> is added when missing). Throw <see cref="ArgumentException"/> for bad requests.</summary>
public static class EditorApiRoutes
{
    public delegate JsonObject Handler(EditorShell shell, string cmd, IDictionary<string, string> query);

    private static readonly List<(string Prefix, Handler Handle, string Help)> _routes = new();

    /// <summary>Register <c>/editor/&lt;prefix&gt;/…</c>. A later registration of the same prefix replaces the earlier one
    /// (a fresh shell after a reload registers again).</summary>
    public static void Register(string prefix, Handler handler, string help)
    {
        prefix = prefix.Trim('/').ToLowerInvariant();
        _routes.RemoveAll(r => r.Prefix == prefix);
        _routes.Add((prefix, handler, help));
    }

    public static IEnumerable<(string Prefix, string Help)> Routes => _routes.Select(r => (r.Prefix, r.Help));

    /// <summary>The response for <paramref name="cmd"/> (e.g. <c>assets/list</c>), or null when no route matches.</summary>
    public static JsonObject? Dispatch(EditorShell shell, string cmd, IDictionary<string, string> query)
    {
        cmd = cmd.Trim('/');
        if (cmd is "routes" or "extensions")
        {
            var o = new JsonObject();
            foreach (var r in _routes)
                o[r.Prefix] = r.Help;
            return new JsonObject { ["routes"] = o };
        }
        foreach (var r in _routes)
        {
            if (cmd == r.Prefix || cmd.StartsWith(r.Prefix + "/", StringComparison.Ordinal))
            {
                var sub = cmd.Length > r.Prefix.Length ? cmd[(r.Prefix.Length + 1)..] : "";
                return r.Handle(shell, sub, query);
            }
        }
        return null;
    }

    // small query helpers shared by the feature panels
    internal static string? Q(IDictionary<string, string> q, string k) => q.TryGetValue(k, out var v) ? v : null;
    internal static int? I(IDictionary<string, string> q, string k) => int.TryParse(Q(q, k), out var v) ? v : null;
    internal static bool B(IDictionary<string, string> q, string k) => Q(q, k) is "1" or "true" or "yes";
}

/// <summary>"Copy context for Claude" beyond nodes: a focused feature panel (an asset, a data row, a symbol) or an
/// inspected object implementing <see cref="IEditorContextSource"/> supplies the markdown.</summary>
public static class EditorContextHooks
{
    /// <summary>Providers asked first, in order; return null to pass. Called with the shell's selection
    /// (<paramref name="node"/>/<paramref name="obj"/>) as handed to the context export.</summary>
    public static readonly List<Func<EditorShell, SimObject?, object?, string?>> Providers = new();

    public static string? Build(EditorShell s, SimObject? node, object? obj)
    {
        foreach (var p in Providers)
        {
            try
            {
                if (p(s, node, obj) is { } md)
                    return md;
            }
            catch (Exception e) { Console.Error.WriteLine($"[editor] context provider failed: {e.Message}"); }
        }
        if (obj is IEditorContextSource src)
            return src.ContextMarkdown(s);
        return null;
    }
}

/// <summary>An inspected plain object that knows how to describe itself for "Copy context for Claude".</summary>
public interface IEditorContextSource
{
    string ContextMarkdown(EditorShell shell);
}

/// <summary>
/// Base of the feature panels (Assets, Dev Views, Data Tables, Code). The shell does the plumbing for every
/// <see cref="EditorPanelAttribute"/> panel: <see cref="Panel.Tick"/> every frame, docking (<see cref="EditorPanelAttribute.Dock"/>),
/// the open state across reloads and sessions, <c>FocusPanel</c> by key.
/// </summary>
internal abstract class FeaturePanel : Panel
{
    protected FeaturePanel(EditorShell s) : base(s) { }

    protected sealed override void DrawContent() => DrawPanel();

    protected abstract void DrawPanel();

    /// <summary>Another feature panel of this shell (to open one from another: "Find usages" → Code, a data file → Data Tables).</summary>
    internal static T? Find<T>(EditorShell s) where T : Panel => s.Plugin<T>();
}
