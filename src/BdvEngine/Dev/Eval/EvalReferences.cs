using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text;

namespace BdvEngine.Dev;

/// <summary>What a snippet compiles against: the engine, the game (every assembly of the engine's load context built on the
/// engine — publicized, so internals are reachable) and their non-framework dependencies (Silk.NET, ImGui.NET, the game's
/// packages). The framework comes from the compiler (the SDK's reference pack). Computed on the main thread, cached until
/// the set of loaded assemblies changes.</summary>
internal static class EvalReferences
{
    private static Assembly[]? s_asms;
    private static string[]? s_pub;
    private static int s_seen = -1;
    private static readonly HashSet<Assembly> s_set = new();

    public static (Assembly[] Assemblies, string[] Publicize) Collect()
    {
        var all = AppDomain.CurrentDomain.GetAssemblies();
        if (s_asms != null && all.Length == s_seen)
            return (s_asms, s_pub!);
        s_seen = all.Length;
        var engine = typeof(EvalReferences).Assembly;
        var alc = AssemblyLoadContext.GetLoadContext(engine) ?? AssemblyLoadContext.Default;
        var list = new List<Assembly> { engine };
        var pub = new List<string> { engine.GetName().Name! };
        foreach (var a in all)
        {
            if (a == engine || a.IsDynamic)
                continue;
            var ctx = AssemblyLoadContext.GetLoadContext(a);
            // the live host: other runs' copies (not unloaded yet) are in other contexts. In-process hosts (tsnet run) may load
            // the page into a context of its own: any non-collectible context is ours then.
            if (ctx != alc && !(alc == AssemblyLoadContext.Default && ctx is { IsCollectible: false }))
                continue;
            var name = a.GetName().Name;
            if (name == null || name.StartsWith("bdv-eval-", StringComparison.Ordinal))
                continue;
            AssemblyName[] refs;
            try
            {
                refs = a.GetReferencedAssemblies();
            }
            catch { continue; }
            if (!refs.Any(r => r.Name == "BdvEngine"))
                continue;
            if (refs.Any(r => r.Name?.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal) == true))
                continue;   // the host itself
            list.Add(a);
            pub.Add(name);
        }
        // dependencies, transitively (the engine's public API exposes Silk.NET types whose bases live in Silk.NET.Core)
        var seen = new HashSet<string>(list.Select(a => a.GetName().Name!), StringComparer.Ordinal);
        for (int i = 0; i < list.Count; i++)
        {
            AssemblyName[] refs;
            try
            {
                refs = list[i].GetReferencedAssemblies();
            }
            catch { continue; }
            foreach (var r in refs)
            {
                if (r.Name == null || IsFramework(r.Name) || !seen.Add(r.Name))
                    continue;
                try
                {
                    var d = (AssemblyLoadContext.GetLoadContext(list[i]) ?? alc).LoadFromAssemblyName(r);
                    if (!d.IsDynamic && !IsRuntimeAssembly(d))
                        list.Add(d);
                }
                catch { /* an optional dependency that is not here */ }
            }
        }
        s_asms = list.ToArray();
        s_pub = pub.ToArray();
        s_set.Clear();
        foreach (var a in s_asms)
            s_set.Add(a);
        s_usings = null;
        return (s_asms, s_pub);
    }

    private static bool IsFramework(string name)
        => name.StartsWith("System", StringComparison.Ordinal) || name is "mscorlib" or "netstandard" || name.StartsWith("Microsoft.CSharp", StringComparison.Ordinal)
           || name.StartsWith("Microsoft.Win32", StringComparison.Ordinal) || name.StartsWith("Microsoft.VisualBasic", StringComparison.Ordinal);

    private static readonly string RuntimeDir = RuntimeEnvironment.GetRuntimeDirectory();
    private static bool IsRuntimeAssembly(Assembly a) => !string.IsNullOrEmpty(a.Location) && a.Location.StartsWith(RuntimeDir, StringComparison.Ordinal);

    /// <summary>Can a snippet name types of this assembly (it is referenced, or part of the framework)?</summary>
    public static bool IsReferenced(Assembly a)
    {
        if (s_asms == null)
            Collect();
        return s_set.Contains(a) || IsRuntimeAssembly(a) || (a.GetName().Name is { } n && IsFramework(n));
    }

    private static string[]? s_usings;
    private static int s_usingsVersion = -1;

    /// <summary><see cref="EvalService.Usings"/> plus the game's root namespaces (where its Game subclass and its entry point
    /// live). Only namespaces that exist: a missing one would fail every eval.</summary>
    public static string[] UsingsFor(Assembly[] asms)
    {
        int v = EvalService.Usings.Count * 31 + string.Join(";", EvalService.Usings).GetHashCode();
        if (s_usings != null && v == s_usingsVersion)
            return s_usings;
        var list = new List<string>(EvalService.Usings);
        var engine = typeof(EvalReferences).Assembly;
        foreach (var a in asms)
        {
            if (a == engine)
                continue;
            Type[] types;
            try
            {
                types = a.GetTypes();
            }
            catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray()!; }
            catch { continue; }
            var spaces = new HashSet<string>(StringComparer.Ordinal);
            var roots = new List<string>();
            try
            {
                if (a.EntryPoint?.DeclaringType?.Namespace is { Length: > 0 } en)
                    roots.Add(en);
            }
            catch { }
            // [wyrdmark-kernel] per type: one type whose dependency cannot load (2026-11-26: JoltPhysicsSharp missing from a stale
            // deps.json) must not fail every eval — it only drops that type's namespace
            foreach (var t in types)
            {
                try
                {
                    if (t.Namespace is not { Length: > 0 } ns)
                        continue;
                    spaces.Add(ns);
                    if (!t.IsNested && typeof(Game).IsAssignableFrom(t))
                        roots.Add(ns);
                    if (t.Name == "__Program")
                        roots.Add(ns);   // a tsnet page's modules
                }
                catch { }
            }
            if (a.GetName().Name is { } an && spaces.Contains(an))
                roots.Add(an);
            foreach (var r in roots)
            if (spaces.Contains(r) && !list.Contains(r))
                list.Add(r);
        }
        s_usings = list.ToArray();
        s_usingsVersion = v;
        return s_usings;
    }
}

/// <summary>C# names for runtime types: <see cref="Nameable"/> (source the console compiles: global::-qualified, or null when
/// C# cannot name it) and <see cref="Display"/> (short, for people).</summary>
public static class EvalTypeNames
{
    public static string? Nameable(Type t)
    {
        if (t.IsByRef || t.IsPointer || t.IsGenericParameter || t.ContainsGenericParameters || t.IsFunctionPointer)
            return null;
        if (t.IsArray)
        {
            var e = Nameable(t.GetElementType()!);
            return e == null ? null : e + "[" + new string(',', t.GetArrayRank() - 1) + "]";
        }
        if (t.Assembly.IsDynamic || !EvalReferences.IsReferenced(t.Assembly))
            return null;
        // a chain of declaring types, each with its own share of the generic arguments
        var chain = new List<Type>();
        for (var c = t; c != null; c = c.DeclaringType)
            chain.Insert(0, c);
        var args = t.IsGenericType ? t.GetGenericArguments() : Type.EmptyTypes;
        var sb = new StringBuilder("global::");
        if (!string.IsNullOrEmpty(chain[0].Namespace))
            sb.Append(chain[0].Namespace).Append('.');
        int used = 0;
        for (int i = 0; i < chain.Count; i++)
        {
            var c = chain[i];
            string n = c.Name;
            if (n.Contains('<') || n.Contains('>') || n.Contains('$') || n.Contains('='))
                return null;   // compiler generated (closures, anonymous types)
            int tick = n.IndexOf('`');
            int own = 0;
            if (tick >= 0)
            {
                own = int.Parse(n[(tick + 1)..]);
                n = n[..tick];
            }
            if (i > 0)
                sb.Append('.');
            sb.Append(n);
            if (own > 0)
            {
                sb.Append('<');
                for (int k = 0; k < own; k++)
                {
                    if (used + k >= args.Length)
                        return null;
                    var an = Nameable(args[used + k]);
                    if (an == null)
                        return null;
                    if (k > 0)
                        sb.Append(", ");
                    sb.Append(an);
                }
                sb.Append('>');
                used += own;
            }
        }
        return sb.ToString();
    }

    public static string Display(Type t)
    {
        if (t == typeof(void))
            return "void";
        if (t.IsByRef)
            return "ref " + Display(t.GetElementType()!);
        if (t.IsArray)
            return Display(t.GetElementType()!) + "[" + new string(',', t.GetArrayRank() - 1) + "]";
        if (Nullable.GetUnderlyingType(t) is { } u)
            return Display(u) + "?";
        var kw = Keyword(t);
        if (kw != null)
            return kw;
        if (t.Name.Contains("AnonymousType", StringComparison.Ordinal))
            return "anonymous";
        string n = t.Name;
        int tick = n.IndexOf('`');
        if (tick >= 0)
            n = n[..tick];
        if (t.IsNested && t.DeclaringType != null && !t.IsGenericParameter)
            n = Display(t.DeclaringType) + "." + n;
        if (t.IsGenericType && !t.IsNested)
            n += "<" + string.Join(", ", t.GetGenericArguments().Select(Display)) + ">";
        else if (t.IsGenericType)
        {
            int outer = t.DeclaringType?.GetGenericArguments().Length ?? 0;
            var own = t.GetGenericArguments().Skip(outer).ToArray();
            if (own.Length > 0)
                n += "<" + string.Join(", ", own.Select(Display)) + ">";
        }
        return n;
    }

    private static string? Keyword(Type t) => t.IsEnum ? null : Type.GetTypeCode(t) switch
    {
        TypeCode.Boolean => "bool",
        TypeCode.Byte => "byte",
        TypeCode.SByte => "sbyte",
        TypeCode.Char => "char",
        TypeCode.Int16 => "short",
        TypeCode.UInt16 => "ushort",
        TypeCode.Int32 => t.IsEnum ? null : "int",
        TypeCode.UInt32 => t.IsEnum ? null : "uint",
        TypeCode.Int64 => t.IsEnum ? null : "long",
        TypeCode.UInt64 => t.IsEnum ? null : "ulong",
        TypeCode.Single => "float",
        TypeCode.Double => "double",
        TypeCode.Decimal => "decimal",
        TypeCode.String => "string",
        _ => t == typeof(object) ? "object" : null,
    };
}
