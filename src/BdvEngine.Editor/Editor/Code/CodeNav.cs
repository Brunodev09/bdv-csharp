using System.Text.Json.Nodes;

namespace BdvEngine.Editor;

/// <summary>
/// Code navigation over the project (and the engine's sources when they sit next to it) through the runtime-compiled
/// Roslyn service: <see cref="RoslynBridge"/> + <see cref="CodeServiceSource"/>. Synchronous calls (HTTP) block until
/// the index is ready; panels use <see cref="Async"/>.
/// </summary>
internal static class CodeNav
{
    private static bool _inited;
    private static readonly object _lock = new();

    public static JsonObject InitRequest(EditorShell s)
    {
        var roots = SourceIndex.SourceRoots(s).ToList();
        var refs = new JsonArray(AppContext.BaseDirectory);
        var engLoc = typeof(Engine).Assembly.Location;
        if (!string.IsNullOrEmpty(engLoc) && Path.GetDirectoryName(engLoc) is { } ed && ed != AppContext.BaseDirectory.TrimEnd('/'))
            refs.Add(ed);
        var init = new JsonObject { ["cmd"] = "init", ["project"] = s.ProjectRoot, ["engine"] = roots.Count > 1 ? roots[1] : null, ["refs"] = refs };
        // [editor-save] the host's exact settings (usings, nullable, NoWarn, defines, the file set): live errors match the build's
        if (s.Host?.CompileInfo() is { Count: > 0 } info && !s.Host.IsWeb)
            init["info"] = info;
        return init;
    }

    /// <summary>Start loading Roslyn and indexing in the background (cheap to call every frame).</summary>
    public static void Warm(EditorShell s)
    {
        if (_inited)
            return;
        RoslynBridge.EnsureLoading(s.Host?.Store);
        // [editor-save] own threads, not the pool: a game's job system can keep the pool busy for seconds after a reload
        if (RoslynBridge.Ready)
            _ = Task.Factory.StartNew(() => { try { EnsureInit(s); } catch { } }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private static void EnsureInit(EditorShell s)
    {
        lock (_lock)
        {
            if (_inited)
                return;
            var r = RoslynBridge.Call(s.Host?.Store, InitRequest(s));
            if (r["ok"]?.GetValue<bool>() != true)
                throw new InvalidOperationException(r["error"]?.ToString() ?? "init failed");
            _inited = true;
        }
    }

    public static JsonObject Call(EditorShell s, JsonObject req)
    {
        EnsureInit(s);
        return RoslynBridge.Call(s.Host?.Store, req);
    }

    public static Task<JsonObject> Async(EditorShell s, JsonObject req) => Task.Factory.StartNew(() =>
    {
        try
        {
            return Call(s, req);
        }
        catch (Exception e) { return new JsonObject { ["ok"] = false, ["error"] = e.Message }; }
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);   // [editor-save] (see Warm)

    /// <summary>Status without waiting: loading Roslyn, indexing, ready (+ file counts), or the error.</summary>
    public static JsonObject Status(EditorShell s)
    {
        if (RoslynBridge.Error is { } err)
            return new JsonObject { ["ready"] = false, ["error"] = err };
        if (!RoslynBridge.Ready)
            return new JsonObject { ["ready"] = false, ["state"] = RoslynBridge.Loading ? "loading Roslyn" : "idle" };
        if (!_inited)
            return new JsonObject { ["ready"] = false, ["state"] = "starting" };
        var j = RoslynBridge.Call(s.Host?.Store, new JsonObject { ["cmd"] = "status" });
        j["roslyn"] = RoslynBridge.RoslynVersion;
        j["bridgeMs"] = Math.Round(RoslynBridge.LoadMs);
        return j;
    }

    /// <summary>Types of the selected node's components/scripts, its linked objects, and its creation-site method —
    /// the things "What uses this?" offers to look up.</summary>
    public static List<(string Label, string Symbol, string Kind)> UsesCandidates(EditorShell s, SimObject? n, object? inspected)
    {
        var list = new List<(string, string, string)>();
        var seen = new HashSet<string>();
        void Type(Type t, string why)
        {
            if (t.IsGenericType)
                t = t.GetGenericTypeDefinition();
            var name = (t.FullName ?? t.Name).Replace('+', '.');
            int tick = name.IndexOf('`');
            if (tick > 0)
                name = name[..tick];
            if (seen.Add(name))
                list.Add(($"{why} {t.Name.Split('`')[0]}", name, "type"));
        }
        if (inspected != null)
            Type(inspected.GetType(), "object");
        if (n != null)
        {
            foreach (var sc in s.Model.Scripts(n))
                Type(sc.Instance.GetType(), sc.Kind.ToString().ToLowerInvariant());
            foreach (var kv in s.Model.Links(n))
                Type(kv.Value.GetType(), "linked");
            var site = CreationSites.Of(n);
            for (var a = n.Parent; site == null && a != null; a = a.Parent)
                site = CreationSites.Of(a);
            if (site != null)
                foreach (var f in site.Frames.Take(3))
                {
                    var m = f.Method;   // "Type.Method" / "new Type" / "Type.Method λ" / "Program (top level)"
                    if (m.StartsWith("Program (", StringComparison.Ordinal))
                        continue;
                    if (m.StartsWith("new ", StringComparison.Ordinal))
                        m = m[4..];
                    m = m.Replace(" λ", "").Trim();
                    int p = m.IndexOf('(');
                    if (p > 0)
                        m = m[..p].Trim();
                    if (seen.Add(m))
                        list.Add(($"created in {m}", m, "method"));
                }
        }
        return list;
    }
}
