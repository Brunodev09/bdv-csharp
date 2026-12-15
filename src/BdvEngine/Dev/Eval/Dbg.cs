using System.Reflection;
using System.Text;

namespace BdvEngine.Dev;

/// <summary>
/// The game's debug surface for the C# console (docs/native/console.md): named objects, live values and functions an eval
/// reaches as <c>dbg.&lt;name&gt;</c> — <b>statically typed</b>: <c>dbg.lunges</c> has the exposed object's own type, so
/// <c>dbg.lunges.Drag(8)</c> is checked by the compiler (a typo is a compile error naming what exists) and completes in
/// <c>/complete</c>. Internal and private members are reachable too.
/// <code>
/// Dbg.Expose("lunges", lungeDebug, "lunge tuning: Drag(frames), Reach");   // an object
/// Dbg.Expose("dawn", () => session.Dawn(), "skip to dawn");                // a function: dbg.dawn()
/// Dbg.Expose("castWords", (int n) => sacraments.CastWords(n));             // dbg.castWords(3)
/// Dbg.Live("player", () => world.Player);                                  // read on every access: dbg.player.Pos
/// </code>
/// <c>dbg.help()</c> lists every name with its type, its note and its members' signatures. The registry is per run (an engine
/// static): a reload starts empty and the game exposes again in its setup. Thread-safe.
/// </summary>
public static class Dbg
{
    private sealed class Entry
    {
        public required string Name;
        public required Type Type;          // the static type the view gives dbg.<name> (the runtime type…)
        public Type? Declared;              // …or, when that one cannot be named in C# (a closure, an anonymous type), the declared one
        public object? Value;
        public Func<object?>? Getter;       // Live
        public string? Doc;
        public bool IsFunction;
    }

    private static readonly Dictionary<string, Entry> s_entries = new(StringComparer.Ordinal);
    private static readonly List<string> s_order = new();
    private static int s_version;

    /// <summary>Changes every time something is exposed or removed (the console regenerates its typed view then).</summary>
    public static int Version => Volatile.Read(ref s_version);

    /// <summary>Expose an object: <c>dbg.&lt;name&gt;</c> is that object, typed as <typeparamref name="T"/>'s runtime type.</summary>
    public static void Expose<T>(string name, T value, string? doc = null) where T : class
        => Add(name, value is Delegate d ? d.GetType() : value?.GetType() ?? typeof(T), value, null, doc, value is Delegate, typeof(T));

    /// <summary>Expose a function: <c>dbg.&lt;name&gt;(…)</c> calls it (any delegate: <c>() =&gt; …</c>, <c>(int n) =&gt; …</c>).</summary>
    public static void Expose(string name, Delegate function, string? doc = null) => Add(name, function.GetType(), function, null, doc, true);

    /// <summary>Expose a live value: <c>dbg.&lt;name&gt;</c> runs <paramref name="getter"/> on every access (an object the game
    /// replaces — the current player, the current level).</summary>
    public static void Live<T>(string name, Func<T> getter, string? doc = null)
        => Add(name, typeof(T), null, () => getter(), doc, false);

    /// <summary>Forget a name.</summary>
    public static bool Remove(string name)
    {
        lock (s_entries)
        {
            if (!s_entries.Remove(name))
                return false;
            s_order.Remove(name);
            s_version++;
            return true;
        }
    }

    /// <summary>Forget everything.</summary>
    public static void Clear()
    {
        lock (s_entries)
        {
            s_entries.Clear();
            s_order.Clear();
            s_version++;
        }
    }

    /// <summary>The exposed names, in the order they were exposed.</summary>
    public static IReadOnlyList<string> Names
    {
        get
        {
            lock (s_entries)
                return s_order.ToArray();
        }
    }

    /// <summary>The current value of a name (a Live getter runs). Throws with the list of names when it is not exposed.</summary>
    public static object? Value(string name)
    {
        Entry? e;
        lock (s_entries)
            s_entries.TryGetValue(name, out e);
        if (e == null)
            throw new KeyNotFoundException($"dbg.{name} is not exposed (any more); exposed: {string.Join(", ", Names)}");
        return e.Getter != null ? e.Getter() : e.Value;
    }

    private static void Add(string name, Type type, object? value, Func<object?>? getter, string? doc, bool fn, Type? declared = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Dbg: a name is required");
        if (!IsIdentifier(name))
            throw new ArgumentException($"Dbg: '{name}' is not a C# identifier (dbg.{name} could not be written)");
        lock (s_entries)
        {
            if (!s_entries.ContainsKey(name))
                s_order.Add(name);
            s_entries[name] = new Entry { Name = name, Type = type, Declared = declared, Value = value, Getter = getter, Doc = doc, IsFunction = fn };
            s_version++;
        }
    }

    private static bool IsIdentifier(string s)
    {
        if (s.Length == 0 || !(char.IsLetter(s[0]) || s[0] == '_'))
            return false;
        foreach (var c in s)
        if (!(char.IsLetterOrDigit(c) || c == '_'))
            return false;
        return s is not ("help" or "Help" or "ToString" or "GetType" or "Equals" or "GetHashCode");
    }

    // ═════════════════════════════════════════════════════════════════════
    //  the typed view (compiled into the eval that follows a change)
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>C# for the typed <c>dbg</c> of the next submission: a class with one property per name, and the script member
    /// <c>dbg</c> returning it (it shadows <see cref="EvalApi.dbg"/>, the empty view).</summary>
    internal static string ViewSource()
    {
        Entry[] entries;
        lock (s_entries)
            entries = s_order.Select(n => s_entries[n]).ToArray();
        var sb = new StringBuilder();
        sb.Append("public sealed class __DbgView { ");
        foreach (var e in entries)
        {
            string tn = EvalTypeNames.Nameable(e.Type) ?? (e.Declared != null && e.Declared != typeof(object) ? EvalTypeNames.Nameable(e.Declared) : null) ?? "dynamic";
            sb.Append("public ").Append(tn).Append(' ').Append(e.Name).Append(" => ");
            if (tn == "dynamic")
                sb.Append("global::BdvEngine.Dev.EvalDynamic.Wrap(global::BdvEngine.Dev.Dbg.Value(\"").Append(e.Name).Append("\")); ");
            else
                sb.Append('(').Append(tn).Append(")global::BdvEngine.Dev.Dbg.Value(\"").Append(e.Name).Append("\"); ");
        }
        sb.Append("public string help() => global::BdvEngine.Dev.Dbg.Help(); public string Help() => help(); public override string ToString() => help(); } ");
        sb.Append("public __DbgView dbg => new __DbgView();");
        return sb.ToString();
    }

    /// <summary>Every exposed name with its type, note and members (what <c>dbg.help()</c> returns).</summary>
    public static string Help()
    {
        Entry[] entries;
        lock (s_entries)
            entries = s_order.Select(n => s_entries[n]).ToArray();
        var sb = new StringBuilder();
        if (entries.Length == 0)
        {
            sb.Append("dbg: nothing exposed yet. In the game: Dbg.Expose(\"name\", obj), Dbg.Expose(\"fn\", () => …), Dbg.Live(\"name\", () => value).\n");
            sb.Append("Everything else is reachable anyway: the game's types (internal and private members too), world, scene, camera.");
            return sb.ToString();
        }
        sb.Append("dbg — ").Append(entries.Length).Append(entries.Length == 1 ? " name" : " names").Append(" (Dbg.Expose / Dbg.Live)\n");
        foreach (var e in entries)
        {
            if (e.IsFunction && e.Type.GetMethod("Invoke") is { } inv)
            {
                var ps = (e.Value as Delegate)?.Method.GetParameters() is { } mp && mp.Length == inv.GetParameters().Length ? mp : inv.GetParameters();   // the lambda's own names
                sb.Append("  dbg.").Append(e.Name).Append('(').Append(string.Join(", ", ps.Select(p => EvalTypeNames.Display(p.ParameterType) + " " + p.Name)))
                  .Append(") → ").Append(EvalTypeNames.Display(inv.ReturnType));
                if (e.Doc != null)
                    sb.Append("   — ").Append(e.Doc);
                sb.Append('\n');
                continue;
            }
            sb.Append("  dbg.").Append(e.Name).Append(" : ").Append(EvalTypeNames.Display(e.Type)).Append(e.Getter != null ? " (live)" : "");
            if (e.Doc != null)
                sb.Append("   — ").Append(e.Doc);
            sb.Append('\n');
            foreach (var line in MemberLines(e.Type).Take(40))
                sb.Append("      ").Append(line).Append('\n');
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>The members a type declares (not those of <see cref="object"/>), public first: <c>int Drag(int frames)</c>,
    /// <c>float Reach { get; set; }</c>.</summary>
    internal static IEnumerable<string> MemberLines(Type t)
    {
        const BindingFlags F = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        var lines = new List<(int Rank, string Text)>();
        for (var ty = t; ty != null && ty != typeof(object) && ty.Assembly != typeof(object).Assembly; ty = ty.BaseType)
        {
            foreach (var m in ty.GetMembers(F))
            {
                if (m.Name.Contains('<') || m.Name.Contains('.') || m.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false))
                    continue;
                switch (m)
                {
                    case MethodInfo mi when !mi.IsSpecialName:
                        lines.Add((mi.IsPublic ? 0 : 2, $"{Static(mi.IsStatic)}{Vis(mi.IsPublic, mi.IsAssembly, mi.IsFamily)}{EvalTypeNames.Display(mi.ReturnType)} {mi.Name}({string.Join(", ", mi.GetParameters().Select(p => EvalTypeNames.Display(p.ParameterType) + " " + p.Name))})"));
                        break;
                    case PropertyInfo pi when pi.GetIndexParameters().Length == 0:
                        var g = pi.GetMethod;
                        var s = pi.SetMethod;
                        bool pub = g?.IsPublic == true || s?.IsPublic == true;
                        lines.Add((pub ? 0 : 2, $"{Static((g ?? s)?.IsStatic == true)}{Vis(pub, (g ?? s)?.IsAssembly == true, false)}{EvalTypeNames.Display(pi.PropertyType)} {pi.Name} {{ {(g != null ? "get; " : "")}{(s != null ? "set; " : "")}}}"));
                        break;
                    case FieldInfo fi:
                        lines.Add((fi.IsPublic ? 1 : 3, $"{Static(fi.IsStatic)}{Vis(fi.IsPublic, fi.IsAssembly, fi.IsFamily)}{EvalTypeNames.Display(fi.FieldType)} {fi.Name}"));
                        break;
                }
            }
        }
        return lines.OrderBy(l => l.Rank).Select(l => l.Text).Distinct();
        static string Static(bool s) => s ? "static " : "";
        static string Vis(bool pub, bool asm, bool fam) => pub ? "" : asm ? "internal " : fam ? "protected " : "private ";
    }
}
