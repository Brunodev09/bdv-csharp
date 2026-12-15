using System.Text.Json.Nodes;

namespace BdvEngine.Editor;

/// <summary>
/// What the editor gets from the live host (<c>tools/Live --editor</c>, i.e. <c>tools/bdv-editor</c>) through the
/// <see cref="Dev.LiveHosting"/> entry. Only BCL types cross the boundary (each run has its own copy of the engine):
/// <list type="bullet">
/// <item><c>"editor"</c> <c>bool</c> — this host is an editor host.</item>
/// <item><c>"editorStore"</c> <c>IDictionary&lt;string,string&gt;</c> — host-owned, survives reloads (selection, camera, layout).</item>
/// <item><c>"editorSize"</c> <c>Func&lt;(int W, int H, float Dpr)&gt;</c> — the editor window's size (headless: --size).</item>
/// <item><c>"buildInfo"</c> <c>Func&lt;string&gt;</c> — JSON: id, ok, compiling, ms, errors, warnings.</item>
/// <item><c>"consoleSince"</c> <c>Func&lt;long, int, (long, string[])&gt;</c> — console lines after a mark.</item>
/// <item><c>"rebuild"</c> <c>Action</c> — recompile + restart now.</item>
/// <item><c>"target"</c> <c>string</c> JSON — kind, path, dir, assembly (web projects: gameDir). Kind <c>"none"</c>: no project open, this run
/// shows the Project Manager (<c>launchDir</c>: where the editor was started).</item>
/// <item><c>"currentTarget"</c> <c>Func&lt;string&gt;</c> — the host's target right now ("" = none); differs from
/// <c>"target"</c> while the Project Manager waits for a project to compile.</item>
/// <item><c>"openProject"</c> <c>Action&lt;string, string&gt;</c> / <c>"closeProject"</c> <c>Action</c> — switch project / back to the Project Manager.</item>
/// <item><c>"presentMs"</c> <c>Func&lt;double&gt;</c> — the host's cost of showing a frame (readback + upload).</item>
/// </list>
/// Engine → host: the run's ops dictionary carries <c>"editor"</c> <c>Func&lt;string, IDictionary&lt;string,string&gt;, string&gt;</c>
/// (the /editor/* endpoints, see <see cref="EditorApi"/>).
/// </summary>
public sealed class EditorHostLink : IEditorHostWindow
{
    private readonly IDictionary<string, object?> _host;

    private EditorHostLink(IDictionary<string, object?> host)
    {
        _host = host;
        Store = host.TryGetValue("editorStore", out var s) ? s as IDictionary<string, string> : null;
        if (host.TryGetValue("target", out var t) && t is string tj)
        {
            try
            {
                var j = JsonNode.Parse(tj)!;
                TargetKind = j["kind"]?.ToString();
                TargetPath = j["path"]?.ToString();
                TargetDir = j["dir"]?.ToString();
                AssemblyName = j["assembly"]?.ToString();
                LaunchDir = j["launchDir"]?.ToString();
                WebGameDir = j["gameDir"]?.ToString() is { Length: > 0 } g ? g : null;
            }
            catch { }
        }
    }

    /// <summary>This run is hosted by an editor host.</summary>
    public static bool HostedEditor => Dev.LiveHosting.IsEditorHost;

    /// <summary>The host link, or null when not running under an editor host.</summary>
    public static EditorHostLink? Create() => HostedEditor ? new EditorHostLink(Dev.LiveHosting.Host!) : null;

    public IDictionary<string, string>? Store
    {
        get;
    }
    public string? TargetKind
    {
        get;
    }
    public string? TargetPath
    {
        get;
    }
    public string? TargetDir
    {
        get;
    }
    public string? AssemblyName
    {
        get;
    }
    /// <summary>No project open: this run is the Project Manager.</summary>
    public bool NoProject => TargetKind == "none";
    /// <summary>Project Manager runs: the folder the editor was started from.</summary>
    public string? LaunchDir
    {
        get;
    }
    /// <summary>A web project (<see cref="TargetKind"/> <c>"web"</c>, docs/PROJECTS.md "Web games"): the game's folder, which the
    /// editor treats as the project root (Files, Assets, creation sites, sources); the project folder is <see cref="TargetPath"/>.</summary>
    public string? WebGameDir
    {
        get;
    }
    public bool IsWeb => TargetKind == "web";

    /// <summary>The project the host is on right now (null: none) — while the Project Manager shows, the one opening.</summary>
    public string? CurrentTarget
        => _host.TryGetValue("currentTarget", out var f) && f is Func<string> fn && fn() is { Length: > 0 } t ? t : null;

    public (int W, int H, float Dpr)? WindowSize()
        => _host.TryGetValue("editorSize", out var f) && f is Func<(int, int, float)> fn ? fn() : null;

    public JsonNode? BuildInfo()
    {
        if (!_host.TryGetValue("buildInfo", out var f) || f is not Func<string> fn)
            return null;
        try
        {
            return JsonNode.Parse(fn());
        }
        catch { return null; }
    }

    public (long Next, string[] Lines) ConsoleSince(long mark, int max)
        => _host.TryGetValue("consoleSince", out var f) && f is Func<long, int, (long, string[])> fn ? fn(mark, max) : (mark, Array.Empty<string>());

    public bool Rebuild()
    {
        if (_host.TryGetValue("rebuild", out var f) && f is Action a)
        {
            a();
            return true;
        }
        return false;
    }

    /// <summary>macOS editor host: the shared IOSurface to render the editor window into (zero-copy present), or null.</summary>
    public (IntPtr Surface, int W, int H)? SharedSurface()
        => _host.TryGetValue("sharedSurface", out var f) && f is Func<(IntPtr, int, int)> fn && fn() is var r && r.Item1 != IntPtr.Zero ? r : null;

    /// <summary>Tell the host which surface this run's frames now land in (zero = none: present by readback).</summary>
    public void SurfaceBound(IntPtr surface)
    {
        if (_host.TryGetValue("surfaceBound", out var f) && f is Action<IntPtr> a)
            a(surface);
    }

    /// <summary>Switch the editor host to another project (folder with a .csproj, or a sketch) with these game args.</summary>
    public bool OpenProject(string target, string args)
    {
        if (_host.TryGetValue("openProject", out var f) && f is Action<string, string> a)
        {
            a(target, args);
            return true;
        }
        return false;
    }

    /// <summary>Close the project: the host shows the Project Manager.</summary>
    public bool CloseProject()
    {
        if (_host.TryGetValue("closeProject", out var f) && f is Action a)
        {
            a();
            return true;
        }
        return false;
    }

    public double PresentMs => _host.TryGetValue("presentMs", out var f) && f is Func<double> fn ? fn() : 0;

    /// <summary>[editor-save] The project's compile settings and C# files as the host compiles them (JSON), or null.</summary>
    public JsonObject? CompileInfo()
    {
        if (!_host.TryGetValue("compileInfo", out var f) || f is not Func<string> fn)
            return null;
        try
        {
            return JsonNode.Parse(fn()) as JsonObject;
        }
        catch { return null; }
    }
}
