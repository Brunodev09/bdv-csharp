// TsnetRunner --api-dump <out.json>: the public API of BdvEngine (types, constructors, fields, properties, methods,
// indexers, with C# types, optional/default/params parameters and `dynamic` markers) as JSON. tsnet binds TypeScript
// declarations of `three` / lib.dom to these members (tools/tsnet/src/clr.ts) — calls compile to direct C# calls.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

static class ApiDump
{
    const BindingFlags Pub = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    /// <summary>Dump the engine's API. <paramref name="engineDll"/>: dump that BdvEngine.dll instead of the runner's own copy
    /// (loaded in its own load context) — script builds bind to the engine the game runs with (the live host's, the
    /// project's build output) without rebuilding the runner when the engine changes.</summary>
    public static int Run(string outFile, string? engineDll = null)
    {
        var asm = engineDll == null ? typeof(BdvEngine.Engine).Assembly : LoadEngine(engineDll);
        var types = Array.Empty<Type>();
        foreach (var part in EngineParts(asm))
        {
            try { types = types.Concat(part.GetExportedTypes()).ToArray(); }
            catch (ReflectionTypeLoadException e) { types = types.Concat(e.Types.Where(t => t != null)!).ToArray()!; }
        }
        // framework types engine scripts use directly (TS script projects, docs/TSNET.md "Script projects"): the math
        // structs of System.Numerics (the engine's vector types) and System.Random
        types = types.Concat(FrameworkTypes).ToArray();
        var root = new Dictionary<string, object?>();
        var tmap = new SortedDictionary<string, object?>(StringComparer.Ordinal);
        foreach (var t in types.OrderBy(t => t.FullName, StringComparer.Ordinal))
        {
            if (t.FullName == null || t.FullName.Contains('<')) continue;
            try { tmap[Name(t, decl: true)] = TypeInfo(t); }
            catch (Exception e) { Console.Error.WriteLine($"api-dump: skipped {t.FullName}: {e.Message}"); }
        }
        ExtensionProperties(types, tmap);
        root["assembly"] = asm.Location;
        root["mtime"] = File.GetLastWriteTimeUtc(asm.Location).ToString("o");
        root["types"] = tmap;
        var json = JsonSerializer.Serialize(root, new JsonSerializerOptions { WriteIndented = false, NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals });
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outFile))!);
        File.WriteAllText(outFile, json, new UTF8Encoding(false));
        Console.Error.WriteLine($"api-dump: {tmap.Count} types → {outFile} ({json.Length >> 10} KB)");
        return 0;
    }

    /// <summary>2026-11-17: C# 14 extension properties (<c>extension(World w) { public WorldEnvironment Environment => … }</c>) are
    /// listed on their receiver type as ordinary properties — a script reads <c>world.Environment</c> and the C# that tsnet writes
    /// says the same, which C# 14 binds to the extension. (Extension METHODS keep their classic form: <c>ext</c> static methods.)
    /// Metadata: the static class holds a grouping type <c>&lt;G&gt;$…</c> whose members carry
    /// <c>[ExtensionMarker("&lt;M&gt;$…")]</c>; the marker type's <c>&lt;Extension&gt;$(Receiver)</c> names the receiver.</summary>
    static void ExtensionProperties(Type[] types, SortedDictionary<string, object?> tmap)
    {
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        foreach (var t in types)
        {
            if (!(t.IsAbstract && t.IsSealed) || t.FullName == null || t.FullName.Contains('<')) continue;
            Type[] groups;
            try { groups = t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic); } catch { continue; }
            foreach (var g in groups)
            {
                if (!g.Name.StartsWith("<G>$", StringComparison.Ordinal)) continue;
                var receivers = new Dictionary<string, Type>(StringComparer.Ordinal);
                foreach (var mk in g.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                {
                    var marker = mk.GetMethod("<Extension>$", All);
                    if (marker?.GetParameters() is [var rp]) receivers[mk.Name] = rp.ParameterType;
                }
                foreach (var p in g.GetProperties(All))
                {
                    var markName = p.CustomAttributes.FirstOrDefault(a => a.AttributeType.Name == "ExtensionMarkerAttribute")?.ConstructorArguments.FirstOrDefault().Value as string;
                    if (markName == null || !receivers.TryGetValue(markName, out var recv) || p.GetIndexParameters().Length > 0) continue;
                    var get = p.GetGetMethod(); var set = p.GetSetMethod();
                    if (get == null && set == null) continue;
                    if (!tmap.TryGetValue(Name(recv, decl: true), out var ro) || ro is not Dictionary<string, object?> rinfo) continue;
                    var m = new Dictionary<string, object?> { ["k"] = "prop", ["t"] = Name(p.PropertyType), ["extOf"] = Name(t) };
                    if (Nul(() => Nulls.Create(p), p.PropertyType)) m["nul"] = true;
                    if ((get ?? set)!.IsStatic) m["st"] = true;
                    if (get == null) m["wo"] = true;
                    if (set == null) m["ro"] = true;
                    if (rinfo.GetValueOrDefault("members") is not SortedDictionary<string, List<object?>> members) rinfo["members"] = members = new(StringComparer.Ordinal);
                    if (!members.TryGetValue(p.Name, out var l)) members[p.Name] = l = new();
                    l.Add(m);
                }
            }
        }
    }

    /// <summary>The engine plugins the dump looks for beside BdvEngine.dll (core Core/EnginePlugins.cs loads the
    /// same ones).</summary>
    static readonly string[] EnginePlugins = { "BdvEngine.WebCompat", "BdvEngine.Editor" };

    /// <summary>
    /// What scripts see as one "bdv" API:
    /// <list type="bullet">
    /// <item>BdvEngine (renderer, audio, UI) and its own BdvEngine.* references: BdvEngine.Core (scene graph,
    /// NodeScript, SimObject, input events, net, server; 2026-11-17);</item>
    /// <item>the engine plugins found beside it (2026-12-14): BdvEngine.WebCompat (DOM, three.js, Web Audio, the JS
    /// runtime) and BdvEngine.Editor. Their code was inside BdvEngine before the split; a build points tsnet at the
    /// copy of the engine beside the plugins it references (BdvTsScripts.targets / BdvWebGame.targets).</item>
    /// </list>
    /// </summary>
    static List<Assembly> EngineParts(Assembly engine)
    {
        var context = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(engine)
            ?? System.Runtime.Loader.AssemblyLoadContext.Default;
        var engineDir = Path.GetDirectoryName(engine.Location) ?? AppContext.BaseDirectory;
        var parts = new List<Assembly> { engine };
        var names = new HashSet<string>(StringComparer.Ordinal) { engine.GetName().Name! };
        void Add(AssemblyName name)
        {
            if (name.Name == null || !names.Add(name.Name))
                return;
            try
            {
                var part = context.LoadFromAssemblyName(name);
                parts.Add(part);
                foreach (var reference in part.GetReferencedAssemblies())
                {
                    if (reference.Name != null && reference.Name.StartsWith("BdvEngine.", StringComparison.Ordinal))
                        Add(reference);
                }
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"api-dump: {name.Name} not loaded: {e.Message}");
            }
        }
        foreach (var reference in engine.GetReferencedAssemblies())
        {
            if (reference.Name != null && reference.Name.StartsWith("BdvEngine.", StringComparison.Ordinal))
                Add(reference);
        }
        foreach (var plugin in EnginePlugins)
        {
            if (File.Exists(Path.Combine(engineDir, plugin + ".dll")))
                Add(new AssemblyName(plugin));
        }
        return parts;
    }

    static Assembly LoadEngine(string dll)
    {
        var full = Path.GetFullPath(dll);
        var dir = Path.GetDirectoryName(full)!;
        var alc = new EngineLoadContext(dir);
        alc.Resolving += (ctx, name) => { var p = Path.Combine(dir, name.Name + ".dll"); return File.Exists(p) ? ctx.LoadFromAssemblyPath(p) : null; };
        return alc.LoadFromAssemblyPath(full);
    }

    /// <summary>
    /// 2026-12-14: the engine's own assemblies (BdvEngine.*) load from the dumped engine's folder, never from the runner's.
    /// The runner's copies are as old as the runner: a newer BdvEngine.dll on an older BdvEngine.Core.dll fails in its
    /// module initializer (a hook field it sets is missing), and every type that touches the module is skipped.
    /// </summary>
    sealed class EngineLoadContext(string engineDir) : System.Runtime.Loader.AssemblyLoadContext("engine-api", isCollectible: false)
    {
        protected override Assembly? Load(AssemblyName name)
        {
            if (name.Name == null || !name.Name.StartsWith("BdvEngine", StringComparison.Ordinal))
                return null;
            var path = Path.Combine(engineDir, name.Name + ".dll");
            return File.Exists(path) ? LoadFromAssemblyPath(path) : null;
        }
    }

    /// <summary>Framework types dumped next to the engine's own (scripts use them as engine types).</summary>
    public static readonly Type[] FrameworkTypes =
    {
        typeof(System.Numerics.Vector2), typeof(System.Numerics.Vector3), typeof(System.Numerics.Vector4),
        typeof(System.Numerics.Quaternion), typeof(System.Numerics.Matrix4x4), typeof(System.Numerics.Matrix3x2), typeof(System.Numerics.Plane),
        typeof(System.Random),
    };

    static readonly NullabilityInfoContext Nulls = new();
    /// <summary>Is a reference-typed member / parameter / return declared nullable (C# <c>T?</c> with nullable reference
    /// types)? The bdv.d.ts generator types those <c>T | null</c>.</summary>
    static bool Nul(Func<NullabilityInfo> f, Type t)
    {
        if (t.IsValueType) return false;
        try { return f().ReadState == NullabilityState.Nullable; } catch { return false; }
    }

    static Dictionary<string, object?> TypeInfo(Type t)
    {
        var d = new Dictionary<string, object?>();
        d["kind"] = t.IsEnum ? "enum" : t.IsInterface ? "interface" : t.IsValueType ? "struct" : typeof(Delegate).IsAssignableFrom(t) ? "delegate" : "class";
        if (t.IsAbstract && t.IsSealed) d["static"] = true;
        else if (t.IsAbstract && !t.IsInterface) d["abstract"] = true;
        if (t.IsSealed && !t.IsValueType && !(t.IsAbstract)) d["sealed"] = true;
        if (t.IsGenericTypeDefinition) d["gen"] = t.GetGenericArguments().Select(a => a.Name).ToArray();
        if (t.BaseType != null && t.BaseType != typeof(object) && t.BaseType != typeof(ValueType) && t.BaseType != typeof(Enum)) d["base"] = Name(t.BaseType);
        var ifs = t.GetInterfaces().Where(i => i.IsPublic || i.IsNestedPublic).Select(i => Name(i)).Distinct().ToArray();
        if (ifs.Length > 0) d["ifaces"] = ifs;
        if (t.IsEnum)
        {
            var vals = new Dictionary<string, object?>();
            foreach (var n in Enum.GetNames(t)) vals[n] = Convert.ToDouble(Enum.Parse(t, n));
            d["values"] = vals;
            d["underlying"] = Name(Enum.GetUnderlyingType(t));
            return d;
        }
        if (typeof(Delegate).IsAssignableFrom(t) && t != typeof(Delegate) && t != typeof(MulticastDelegate))
        {
            var inv = t.GetMethod("Invoke");
            if (inv != null) d["invoke"] = Method(inv);
            return d;
        }
        if (typeof(System.Dynamic.IDynamicMetaObjectProvider).IsAssignableFrom(t)) d["dynamicObject"] = true;
        var ctors = t.GetConstructors(BindingFlags.Public | BindingFlags.Instance).Select(c => (object)new Dictionary<string, object?> { ["ps"] = Params(c.GetParameters()) }).ToList();
        if (ctors.Count > 0 && !t.IsAbstract) d["ctors"] = ctors;
        var members = new SortedDictionary<string, List<object?>>(StringComparer.Ordinal);
        void Add(string name, object? m) { if (!members.TryGetValue(name, out var l)) members[name] = l = new(); l.Add(m); }
        foreach (var f in t.GetFields(Pub))
        {
            if (f.IsSpecialName) continue;
            var m = new Dictionary<string, object?> { ["k"] = "field", ["t"] = Name(f.FieldType, Dyn(f)) };
            if (Nul(() => Nulls.Create(f), f.FieldType)) m["nul"] = true;
            if (f.IsStatic) m["st"] = true;
            if (f.IsInitOnly) m["ro"] = true;
            if (f.IsLiteral) { m["const"] = true; m["ro"] = true; var v = f.GetRawConstantValue(); m["value"] = v is IConvertible && v is not string && v is not bool && v is not char ? Convert.ToDouble(v) : v; }
            Add(f.Name, m);
        }
        foreach (var p in t.GetProperties(Pub))
        {
            var ip = p.GetIndexParameters();
            var get = p.GetGetMethod(); var set = p.GetSetMethod();
            if (get == null && set == null) continue;
            var m = new Dictionary<string, object?> { ["k"] = ip.Length > 0 ? "indexer" : "prop", ["t"] = Name(p.PropertyType, Dyn(p)) };
            if (Nul(() => Nulls.Create(p), p.PropertyType)) m["nul"] = true;
            if ((get ?? set)!.IsStatic) m["st"] = true;
            if (get == null) m["wo"] = true;
            if (set == null) m["ro"] = true;
            if ((get ?? set)!.IsVirtual && !(get ?? set)!.IsFinal) m["virt"] = true;
            if ((get ?? set)!.IsAbstract) m["abs"] = true;
            if (ip.Length > 0) m["ps"] = Params(ip);
            Add(ip.Length > 0 ? "[]" : p.Name, m);
        }
        foreach (var mi in t.GetMethods(Pub))
        {
            if (mi.IsSpecialName && !mi.Name.StartsWith("op_")) continue;
            Add(mi.Name, Method(mi));
        }
        foreach (var e in t.GetEvents(Pub))
            Add(e.Name, new Dictionary<string, object?> { ["k"] = "event", ["t"] = Name(e.EventHandlerType!) });
        if (members.Count > 0) d["members"] = members;
        return d;
    }

    static Dictionary<string, object?> Method(MethodInfo mi)
    {
        var m = new Dictionary<string, object?> { ["k"] = "method", ["ps"] = Params(mi.GetParameters()), ["ret"] = Name(mi.ReturnType, Dyn(mi.ReturnParameter)) };
        if (Nul(() => Nulls.Create(mi.ReturnParameter), mi.ReturnType)) m["rnul"] = true;
        if (mi.IsStatic) m["st"] = true;
        if (mi.IsVirtual && !mi.IsFinal) m["virt"] = true;
        if (mi.IsAbstract) m["abs"] = true;
        if (mi.IsGenericMethodDefinition)
        {
            m["gen"] = mi.GetGenericArguments().Select(a => a.Name).ToArray();
            var cons = mi.GetGenericArguments().Select(a => a.GetGenericParameterConstraints().Select(c => Name(c)).ToArray()).ToArray();
            if (cons.Any(c => c.Length > 0)) m["genCons"] = cons;
        }
        if (mi.IsDefined(typeof(ExtensionAttribute), false)) m["ext"] = true;
        return m;
    }

    static List<object?> Params(ParameterInfo[] ps)
    {
        var l = new List<object?>();
        foreach (var p in ps)
        {
            var d = new Dictionary<string, object?> { ["n"] = p.Name, ["t"] = Name(p.ParameterType, Dyn(p)) };
            if (Nul(() => Nulls.Create(p), p.ParameterType.IsByRef ? p.ParameterType.GetElementType()! : p.ParameterType)) d["nul"] = true;
            if (p.IsOptional || p.HasDefaultValue)
            {
                d["opt"] = true;
                if (p.HasDefaultValue)
                {
                    var v = p.RawDefaultValue;
                    d["def"] = v is null or DBNull ? null : v is string or bool ? v : v is IConvertible && v.GetType().IsPrimitive ? Convert.ToDouble(v) : v.ToString();
                    if (v is not null and not DBNull && v.GetType().IsEnum) d["def"] = Convert.ToDouble(v);
                }
            }
            if (p.IsDefined(typeof(ParamArrayAttribute), false)) d["params"] = true;
            if (p.ParameterType.IsByRef) d[p.IsOut ? "out" : "ref"] = true;
            l.Add(d);
        }
        return l;
    }

    static bool Dyn(ICustomAttributeProvider p) => p.IsDefined(typeof(DynamicAttribute), false);

    /// <summary>C# spelling of a type: keywords, <c>Ns.Outer.Inner</c>, <c>X&lt;A, B&gt;</c>, <c>T[]</c>, <c>T?</c> for
    /// Nullable, <c>dynamic</c>, generic parameters by name.</summary>
    public static string Name(Type t, bool dyn = false, bool decl = false)
    {
        if (t.IsByRef) return Name(t.GetElementType()!, dyn);
        if (t.IsGenericParameter) return t.Name;
        if (t.IsArray) return Name(t.GetElementType()!, false) + "[" + new string(',', t.GetArrayRank() - 1) + "]";
        if (t.IsPointer) return Name(t.GetElementType()!) + "*";
        if (dyn && t == typeof(object)) return "dynamic";
        var u = Nullable.GetUnderlyingType(t);
        if (u != null) return Name(u) + "?";
        var kw = t == typeof(double) ? "double" : t == typeof(float) ? "float" : t == typeof(int) ? "int" : t == typeof(uint) ? "uint" : t == typeof(long) ? "long"
            : t == typeof(ulong) ? "ulong" : t == typeof(short) ? "short" : t == typeof(ushort) ? "ushort" : t == typeof(byte) ? "byte" : t == typeof(sbyte) ? "sbyte"
            : t == typeof(bool) ? "bool" : t == typeof(string) ? "string" : t == typeof(object) ? "object" : t == typeof(void) ? "void" : t == typeof(char) ? "char"
            : t == typeof(decimal) ? "decimal" : null;
        if (kw != null) return kw;
        var sb = new StringBuilder();
        var chain = new List<Type>();
        for (var x = t; x != null; x = x.IsNested ? x.DeclaringType : null) chain.Insert(0, x);
        if (t.Namespace != null) sb.Append(t.Namespace).Append('.');
        var args = t.IsGenericType ? t.GetGenericArguments() : Type.EmptyTypes;
        int used = 0;
        for (int i = 0; i < chain.Count; i++)
        {
            var c = chain[i];
            var nm = c.Name;
            int tick = nm.IndexOf('`');
            int n = tick >= 0 ? int.Parse(nm[(tick + 1)..]) : 0;
            if (tick >= 0) nm = nm[..tick];
            if (i > 0) sb.Append('.');
            sb.Append(nm);
            if (n > 0)
            {
                if (decl) sb.Append('`').Append(n);
                else sb.Append('<').Append(string.Join(", ", args.Skip(used).Take(n).Select(a => Name(a)))).Append('>');
                used += n;
            }
        }
        return sb.ToString();
    }
}
