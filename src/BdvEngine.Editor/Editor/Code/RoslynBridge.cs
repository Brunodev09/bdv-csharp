using System.Collections;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace BdvEngine.Editor;

/// <summary>
/// Reaches Roslyn without referencing it: finds <c>Microsoft.CodeAnalysis(.CSharp)</c> among the loaded assemblies
/// (the live host compiles the project with them) or loads them from the installed SDK, compiles
/// <see cref="CodeServiceSource"/> against them through a handful of reflective calls, loads the result next to the
/// engine (it unloads with the run) and hands back its JSON entry point. The compiled bytes are kept in the host
/// store, so a hot reload doesn't compile it again.
/// </summary>
internal static class RoslynBridge
{
    private static Func<string, string>? _handle;
    private static Task? _loading;
    private static string? _error;
    private static readonly object _lock = new();
    public static double LoadMs
    {
        get; private set;
    }
    public static string? RoslynVersion
    {
        get; private set;
    }

    public static bool Ready => _handle != null;
    public static string? Error => _error;
    public static bool Loading => _loading is { IsCompleted: false };

    /// <summary>Start loading in the background (idempotent).</summary>
    public static void EnsureLoading(IDictionary<string, string>? store)
    {
        lock (_lock)
        {
            if (_handle != null || _loading != null)
                return;
            _loading = Task.Factory.StartNew(() =>   // [editor-save] its own thread (a busy game can starve the pool)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    _handle = Load(store);
                }
                catch (Exception e) { _error = (e is TargetInvocationException { InnerException: { } ie } ? ie : e).Message; Console.Error.WriteLine($"[editor] code navigation unavailable: {_error}"); }
                LoadMs = sw.Elapsed.TotalMilliseconds;
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
    }

    /// <summary>Wait for the service (blocking; HTTP handlers) and call it.</summary>
    public static JsonObject Call(IDictionary<string, string>? store, JsonObject request, int waitMs = 60_000)
    {
        EnsureLoading(store);
        if (_handle == null && _loading != null && !_loading.Wait(waitMs))
            throw new TimeoutException("the code service is still loading");
        var h = _handle ?? throw new InvalidOperationException($"code navigation unavailable: {_error ?? "Roslyn not found"}");
        return JsonNode.Parse(h(request.ToJsonString())) as JsonObject ?? new JsonObject { ["ok"] = false, ["error"] = "bad response" };
    }

    // ═════════════════════════════════════════════════════════════════════

    private static Func<string, string> Load(IDictionary<string, string>? store)
    {
        var ca = FindOrLoad("Microsoft.CodeAnalysis") ?? throw new FileNotFoundException("Microsoft.CodeAnalysis is not loaded and no SDK copy was found");
        var cs = FindOrLoad("Microsoft.CodeAnalysis.CSharp") ?? throw new FileNotFoundException("Microsoft.CodeAnalysis.CSharp not found");
        RoslynVersion = ca.GetName().Version?.ToString();
        var srcs = CodeServiceSource.Sources;
        var key = "code-service:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n//--\n", srcs) + "|" + RoslynVersion)))[..16];
        // [editor-save] One service per process: it references only the BCL and Roslyn, so it is loaded into the context Roslyn
        // lives in (the host's) and kept there. Its index of the project, the unsaved buffers of the code editor and its
        // compilation survive every hot reload instead of being rebuilt (and leaked until the run unloads) each time.
        if (AppDomain.CurrentDomain.GetData("BdvEngine." + key) is Func<string, string> kept)
            return kept;
        byte[]? pe = null;
        if (store != null && store.TryGetValue(key, out var b64))
        {
            try
            {
                pe = Convert.FromBase64String(b64);
            }
            catch { }
        }
        pe ??= Compile(ca, cs, srcs);
        if (store != null)
            store[key] = Convert.ToBase64String(pe);

        var alc = AssemblyLoadContext.GetLoadContext(ca) ?? AssemblyLoadContext.Default;
        if (alc.IsCollectible)
            alc = AssemblyLoadContext.GetLoadContext(typeof(RoslynBridge).Assembly) ?? AssemblyLoadContext.Default;
        var asm = alc.LoadFromStream(new MemoryStream(pe));
        var m = asm.GetType("BdvCodeService")?.GetMethod("Handle", BindingFlags.Public | BindingFlags.Static)
                ?? throw new MissingMethodException("BdvCodeService.Handle");
        var fn = (Func<string, string>)Delegate.CreateDelegate(typeof(Func<string, string>), m);
        if (!alc.IsCollectible)
            AppDomain.CurrentDomain.SetData("BdvEngine." + key, fn);
        return fn;
    }

    private static Assembly? FindOrLoad(string name)
    {
        foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            if (a.GetName().Name == name)
                return a;
        // not under the live host: the SDK ships Roslyn (<dotnet>/sdk/<ver>/Roslyn/bincore)
        try
        {
            var rt = RuntimeEnvironment.GetRuntimeDirectory();                    // <dotnet>/shared/Microsoft.NETCore.App/<ver>/
            var dotnet = Path.GetFullPath(Path.Combine(rt, "..", "..", ".."));
            var sdks = Path.Combine(dotnet, "sdk");
            if (!Directory.Exists(sdks))
                return null;
            foreach (var d in Directory.GetDirectories(sdks).OrderByDescending(d => Version.TryParse(Path.GetFileName(d).Split('-')[0], out var v) ? v : new Version(0, 0)))
            {
                var f = Path.Combine(d, "Roslyn", "bincore", name + ".dll");
                if (File.Exists(f))
                    return AssemblyLoadContext.Default.LoadFromAssemblyPath(f);
            }
        }
        catch { }
        return null;
    }

    /// <summary>CSharpSyntaxTree.ParseText → CSharpCompilation.Create → Emit, all by reflection.</summary>
    private static byte[] Compile(Assembly ca, Assembly cs, string[] sources)
    {
        var tTree = cs.GetType("Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree", true)!;
        var tSyntaxTree = ca.GetType("Microsoft.CodeAnalysis.SyntaxTree", true)!;
        var tMeta = ca.GetType("Microsoft.CodeAnalysis.MetadataReference", true)!;
        var tComp = cs.GetType("Microsoft.CodeAnalysis.CSharp.CSharpCompilation", true)!;
        var tOpts = cs.GetType("Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions", true)!;
        var tKind = ca.GetType("Microsoft.CodeAnalysis.OutputKind", true)!;
        var tParseOpts = cs.GetType("Microsoft.CodeAnalysis.CSharp.CSharpParseOptions", true)!;
        var tLang = cs.GetType("Microsoft.CodeAnalysis.CSharp.LanguageVersion", true)!;

        // parse options: latest language
        var popts = Construct(tParseOpts, new()
        {
            ["languageVersion"] = Enum.Parse(tLang, "Preview")
        });
        var parse = tTree.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .First(m => m.Name == "ParseText" && m.GetParameters() is { Length: > 2 } ps && ps[0].ParameterType == typeof(string) && ps[1].ParameterType == tParseOpts);
        var trees = Array.CreateInstance(tSyntaxTree, sources.Length);
        for (int i = 0; i < sources.Length; i++)
            trees.SetValue(parse.Invoke(null, Fill(parse, new()
            {
                ["text"] = sources[i],
                ["options"] = popts,
                ["path"] = $"BdvCodeService{i}.cs"
            })), i);

        var create = tMeta.GetMethods(BindingFlags.Public | BindingFlags.Static).First(m => m.Name == "CreateFromFile");
        var refList = new List<object>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var paths = (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).ToList();
        paths.Add(ca.Location);
        paths.Add(cs.Location);
        foreach (var p in paths)
        {
            if (string.IsNullOrEmpty(p) || !File.Exists(p))
                continue;
            var n = Path.GetFileNameWithoutExtension(p);
            if (n is "BdvEngine" or "Live" || !seen.Add(n))
                continue;
            try
            {
                refList.Add(create.Invoke(null, Fill(create, new()
                {
                    ["path"] = p
                }))!);
            }
            catch { }
        }
        var refs = Array.CreateInstance(tMeta, refList.Count);
        for (int i = 0; i < refList.Count; i++)
            refs.SetValue(refList[i], i);

        var opts = Construct(tOpts, new()
        {
            ["outputKind"] = Enum.Parse(tKind, "DynamicallyLinkedLibrary"),
            ["allowUnsafe"] = true,
            ["concurrentBuild"] = true
        });
        var compCreate = tComp.GetMethods(BindingFlags.Public | BindingFlags.Static).First(m => m.Name == "Create" && m.GetParameters().Length == 4);
        var comp = compCreate.Invoke(null, new object?[] { $"BdvCodeService_{Guid.NewGuid():N}", trees, refs, opts })!;

        var emit = comp.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(m => m.Name == "Emit" && m.GetParameters() is { Length: > 0 } ps && ps[0].ParameterType == typeof(Stream))
            .OrderBy(m => m.GetParameters().Length).First();
        using var ms = new MemoryStream();
        var result = emit.Invoke(comp, Fill(emit, new()
        {
            ["peStream"] = ms
        }))!;
        bool ok = (bool)result.GetType().GetProperty("Success")!.GetValue(result)!;
        if (!ok)
        {
            var diags = (IEnumerable)result.GetType().GetProperty("Diagnostics")!.GetValue(result)!;
            var errs = diags.Cast<object>().Select(d => d.ToString()).Where(s => s != null && s.Contains("error", StringComparison.Ordinal)).Take(8);
            throw new InvalidOperationException("the code service failed to compile:\n" + string.Join("\n", errs));
        }
        return ms.ToArray();
    }

    /// <summary>Arguments for a method with optional parameters: named values, everything else its default.</summary>
    private static object?[] Fill(MethodBase m, Dictionary<string, object?> named)
    {
        var ps = m.GetParameters();
        var args = new object?[ps.Length];
        for (int i = 0; i < ps.Length; i++)
        {
            var p = ps[i];
            if (p.Name != null && named.TryGetValue(p.Name, out var v))
                args[i] = v;
            else if (p.HasDefaultValue)
                args[i] = p.DefaultValue is DBNull or null && p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : p.DefaultValue;
            else
                args[i] = p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null;
        }
        return args;
    }

    private static object Construct(Type t, Dictionary<string, object?> named)
    {
        var ctor = t.GetConstructors().OrderByDescending(c => c.GetParameters().Count(p => p.Name != null && named.ContainsKey(p.Name)))
                    .ThenBy(c => c.GetParameters().Length).First();
        return ctor.Invoke(Fill(ctor, named));
    }
}
