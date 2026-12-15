using System.Reflection;
using System.Runtime.Loader;

namespace BdvEngine;

/// <summary>
/// Type introspection for scripts and resources — Godot's <c>ClassDB</c>. Finds script/resource types by name
/// (what scene and resource files store), lists a type's exports and signals (what the editor's inspector
/// shows), creates instances, and knows each exported member's default.
///
/// <para>Types are found by name in the game's assemblies: the one that called <see cref="ProjectRunner.Run"/>,
/// anything passed to <see cref="RegisterAssembly"/>, the engine, and every assembly loaded next to the engine
/// (the same load context — under the live host that is the current run only, so a reload re-resolves every
/// script by name against the fresh build). A name is the class name (<c>"Player"</c>); when two classes
/// share it, use the full name (<c>"MyGame.Enemies.Player"</c>).</para>
/// </summary>
public static class ClassDB
{
    private static readonly List<Assembly> _assemblies = new();
    private static Dictionary<string, List<Type>>? _byShort;
    private static Dictionary<string, Type>? _byFull;
    private static readonly Dictionary<Type, ExportInfo[]> _exports = new();
    private static readonly object _lock = new();

    /// <summary>Add a game assembly to search (the runner adds the program's own).</summary>
    public static void RegisterAssembly(Assembly assembly)
    {
        lock (_lock)
        {
            if (_assemblies.Contains(assembly))
                return;
            _assemblies.Add(assembly);
            _byShort = null;
            _byFull = null;
        }
    }

    private static IEnumerable<Assembly> SearchAssemblies()
    {
        var engine = typeof(ClassDB).Assembly;
        var seen = new HashSet<Assembly> { engine };
        yield return engine;
        foreach (var a in _assemblies)
        if (seen.Add(a))
            yield return a;
        var ctx = AssemblyLoadContext.GetLoadContext(engine);
        IEnumerable<Assembly> peers = ctx != null ? ctx.Assemblies : AppDomain.CurrentDomain.GetAssemblies();
        foreach (var a in peers)
        {
            if (a.IsDynamic || !seen.Add(a))
                continue;
            // only assemblies that can contain scripts: those referencing the engine
            if (a.GetReferencedAssemblies().Any(r => r.Name == engine.GetName().Name))
                yield return a;
        }
    }

    private static void EnsureIndex()
    {
        if (_byShort != null)
            return;
        lock (_lock)
        {
            if (_byShort != null)
                return;
            var byShort = new Dictionary<string, List<Type>>(StringComparer.Ordinal);
            var byFull = new Dictionary<string, Type>(StringComparer.Ordinal);
            foreach (var a in SearchAssemblies())
            {
                Type[] types;
                try
                {
                    types = a.GetTypes();
                }
                catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray()!; }
                foreach (var t in types)
                {
                    if (t.IsAbstract || t.IsGenericTypeDefinition)
                        continue;
                    if (!typeof(NodeScript).IsAssignableFrom(t) && !typeof(Resource).IsAssignableFrom(t))
                        continue;
                    var full = t.FullName ?? t.Name;
                    byFull[full] = t;
                    if (!byShort.TryGetValue(t.Name, out var list))
                        byShort[t.Name] = list = new List<Type>();
                    if (!list.Contains(t))
                        list.Add(t);
                }
            }
            _byFull = byFull;
            _byShort = byShort;
        }
    }

    /// <summary>Forget the type index (after loading another assembly at runtime).</summary>
    public static void Refresh()
    {
        lock (_lock)
        {
            _byShort = null;
            _byFull = null;
        }
    }

    /// <summary>All concrete script types (<see cref="NodeScript"/> subclasses) — the editor's "attach script" list.</summary>
    public static IReadOnlyList<Type> ScriptTypes
    {
        get
        {
            EnsureIndex();
            return _byFull!.Values.Where(t => typeof(NodeScript).IsAssignableFrom(t)).OrderBy(t => t.FullName).ToList();
        }
    }

    /// <summary>All concrete data-resource types (<see cref="Resource"/> subclasses) — the editor's "new resource" list.</summary>
    public static IReadOnlyList<Type> ResourceTypes
    {
        get
        {
            EnsureIndex();
            return _byFull!.Values.Where(t => typeof(Resource).IsAssignableFrom(t)).OrderBy(t => t.FullName).ToList();
        }
    }

    /// <summary>Find a script or resource type by class name or full name; null when unknown. Throws when a short
    /// name is ambiguous (names both candidates).</summary>
    public static Type? FindType(string name, Type? mustDeriveFrom = null)
    {
        EnsureIndex();
        Type? t = null;
        if (_byFull!.TryGetValue(name, out var full))
            t = full;
        else if (_byShort!.TryGetValue(name, out var list))
        {
            var cands = mustDeriveFrom == null ? list : list.Where(mustDeriveFrom.IsAssignableFrom).ToList();
            if (cands.Count > 1)
                throw new InvalidOperationException($"type name '{name}' is ambiguous: {string.Join(", ", cands.Select(c => c.FullName))} — use the full name");
            t = cands.FirstOrDefault();
        }
        if (t != null && mustDeriveFrom != null && !mustDeriveFrom.IsAssignableFrom(t))
            return null;
        return t;
    }

    /// <summary>The name a file stores for <paramref name="t"/>: the class name, or the full name when the class
    /// name is shared by another script/resource type.</summary>
    public static string NameOf(Type t)
    {
        EnsureIndex();
        return _byShort!.TryGetValue(t.Name, out var list) && list.Count > 1 ? t.FullName ?? t.Name : t.Name;
    }

    /// <summary>Close matches for an unknown name (error messages: "did you mean …").</summary>
    public static IEnumerable<string> Suggest(string name, Type baseType)
    {
        EnsureIndex();
        return _byShort!.Keys.Where(k => _byShort[k].Any(baseType.IsAssignableFrom))
            .OrderBy(k => Levenshtein(k.ToLowerInvariant(), name.ToLowerInvariant())).Take(3);
    }

    /// <summary>Instantiate a script by type name (public parameterless constructor).</summary>
    public static NodeScript CreateScript(string typeName)
    {
        var t = FindType(typeName, typeof(NodeScript)) ?? throw new InvalidOperationException(
            $"unknown script type '{typeName}' (did you mean: {string.Join(", ", Suggest(typeName, typeof(NodeScript)))}?)");
        return (NodeScript)Activator.CreateInstance(t)!;
    }

    // ── exports ────────────────────────────────────────────────────────────────────────────────

    /// <summary>The <see cref="ExportAttribute"/> members of <paramref name="t"/> (inherited ones included), in
    /// declaration order, each with its <see cref="ExportInfo.Default"/>.</summary>
    public static IReadOnlyList<ExportInfo> ExportsOf(Type t)
    {
        lock (_exports)
        {
            if (_exports.TryGetValue(t, out var cached))
                return cached;
            var list = new List<ExportInfo>();
            // base classes first, so a subclass's inspector reads top-down like its source
            var chain = new List<Type>();
            for (var ty = t; ty != null && ty != typeof(object); ty = ty.BaseType)
                chain.Insert(0, ty);
            foreach (var ty in chain)
            {
                var members = ty.GetMembers(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                    .Where(m => m is FieldInfo or PropertyInfo)
                    .OrderBy(m => m.MetadataToken);
                foreach (var m in members)
                {
                    var attr = m.GetCustomAttribute<ExportAttribute>();
                    if (attr == null)
                        continue;
                    Type type;
                    if (m is FieldInfo f)
                    {
                        if (f.IsInitOnly || f.IsLiteral)
                        {
                            Warn(t, m.Name, "is readonly/const — exports must be settable");
                            continue;
                        }
                        type = f.FieldType;
                    }
                    else
                    {
                        var p = (PropertyInfo)m;
                        if (p.GetMethod == null || p.SetMethod == null || p.GetIndexParameters().Length > 0)
                        {
                            Warn(t, m.Name, "needs a getter and a setter");
                            continue;
                        }
                        type = p.PropertyType;
                    }
                    var kind = ExportJson.KindOf(type, out var el);
                    if (kind == ExportKind.Unsupported)
                    {
                        Warn(t, m.Name, $"has unsupported type {type.Name}");
                        continue;
                    }
                    list.Add(new ExportInfo(m, type, attr, kind, el));
                }
            }
            var arr = list.ToArray();
            // defaults from a fresh instance (scripts and resources have parameterless constructors)
            try
            {
                if (!t.IsAbstract && t.GetConstructor(Type.EmptyTypes) != null)
                {
                    var probe = Activator.CreateInstance(t)!;
                    foreach (var e in arr)
                        e.Default = e.GetValue(probe);
                }
            }
            catch (Exception ex) { Console.Error.WriteLine($"[classdb] {t.Name}: constructor threw while reading defaults: {ex.InnerException?.Message ?? ex.Message}"); }
            _exports[t] = arr;
            return arr;
        }
    }

    /// <summary>Find one export by C# name or file key (case-insensitive).</summary>
    public static ExportInfo? FindExport(Type t, string nameOrKey)
    {
        foreach (var e in ExportsOf(t))
            if (string.Equals(e.Name, nameOrKey, StringComparison.OrdinalIgnoreCase) || e.Key == nameOrKey)
                return e;
        return null;
    }

    private static readonly HashSet<string> _warned = new();
    private static void Warn(Type t, string member, string what)
    {
        if (_warned.Add($"{t.FullName}.{member}"))
            Console.Error.WriteLine($"[classdb] {t.Name}.{member}: [Export] {what}; ignored.");
    }

    // ── signals ────────────────────────────────────────────────────────────────────────────────

    /// <summary>The signals a type declares (BdvEngine.Core: <see cref="Signals.Declared"/>).</summary>
    public static IReadOnlyList<SignalInfo> SignalsOf(Type t) => Signals.Declared(t);

    private static int Levenshtein(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (int i = 0; i <= a.Length; i++)
            d[i, 0] = i;
        for (int j = 0; j <= b.Length; j++)
            d[0, j] = j;
        for (int i = 1; i <= a.Length; i++)
            for (int j = 1; j <= b.Length; j++)
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        return d[a.Length, b.Length];
    }
}
