// The public API of a project's own C# classes (engine-api.json's format, from Roslyn symbols): what TypeScript scripts of
// the project see as module 'bdv:csharp' (tsnet script projects, docs/TSNET.md "Script projects"). Shared by TsnetRunner
// (`--project-api <project dir> <out.json> <root namespace>`, used by `dotnet build` through BdvTsScripts.targets) and the
// live host (tools/Live, from the compilation it already holds).
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

public static class ProjectApi
{
    /// <summary>JSON of the public types declared in the trees <paramref name="include"/> accepts (the project's own C#,
    /// not the C# tsnet generated from its TypeScript). Types Roslyn cannot resolve (a TS script class whose C# does not
    /// exist yet) are written as <c>&lt;rootNs&gt;.&lt;Name&gt;</c>, where script classes live.</summary>
    public static string Dump(Compilation comp, Func<SyntaxTree, bool> include, string rootNs)
    {
        var types = new SortedDictionary<string, object?>(StringComparer.Ordinal);
        foreach (var tree in comp.SyntaxTrees)
        {
            if (!include(tree)) continue;
            var model = comp.GetSemanticModel(tree, ignoreAccessibility: false);
            foreach (var decl in tree.GetRoot().DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.BaseTypeDeclarationSyntax>())
            {
                if (model.GetDeclaredSymbol(decl) is not INamedTypeSymbol t) continue;
                if (!IsPublic(t)) continue;
                var key = Name(t, rootNs, decl: true);
                if (types.ContainsKey(key)) continue;   // partial classes: once
                try { types[key] = TypeInfo(t, rootNs); } catch { /* a type Roslyn could not bind */ }
            }
        }
        var root = new Dictionary<string, object?> { ["assembly"] = comp.AssemblyName, ["types"] = types };
        return JsonSerializer.Serialize(root, new JsonSerializerOptions { WriteIndented = false, NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals });
    }

    static bool IsPublic(INamedTypeSymbol t)
    {
        for (var x = t; x != null; x = x.ContainingType) if (x.DeclaredAccessibility != Accessibility.Public) return false;
        return true;
    }

    static Dictionary<string, object?> TypeInfo(INamedTypeSymbol t, string rootNs)
    {
        var d = new Dictionary<string, object?>();
        d["kind"] = t.TypeKind switch { TypeKind.Enum => "enum", TypeKind.Interface => "interface", TypeKind.Struct => "struct", TypeKind.Delegate => "delegate", _ => "class" };
        if (t.IsStatic) d["static"] = true;
        else if (t.IsAbstract && t.TypeKind == TypeKind.Class) d["abstract"] = true;
        if (t.IsSealed && t.TypeKind == TypeKind.Class && !t.IsStatic) d["sealed"] = true;
        if (t.TypeParameters.Length > 0) d["gen"] = t.TypeParameters.Select(p => p.Name).ToArray();
        if (t.BaseType != null && t.BaseType.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType or SpecialType.System_Enum or SpecialType.System_MulticastDelegate))
            d["base"] = Name(t.BaseType, rootNs);
        var ifs = t.AllInterfaces.Where(i => i.DeclaredAccessibility == Accessibility.Public).Select(i => Name(i, rootNs)).Distinct().ToArray();
        if (ifs.Length > 0) d["ifaces"] = ifs;
        if (t.TypeKind == TypeKind.Enum)
        {
            var vals = new Dictionary<string, object?>();
            foreach (var f in t.GetMembers().OfType<IFieldSymbol>()) if (f.HasConstantValue) vals[f.Name] = Convert.ToDouble(f.ConstantValue);
            d["values"] = vals;
            d["underlying"] = t.EnumUnderlyingType != null ? Name(t.EnumUnderlyingType, rootNs) : "int";
            return d;
        }
        if (t.TypeKind == TypeKind.Delegate)
        {
            if (t.DelegateInvokeMethod is { } inv) d["invoke"] = Method(inv, rootNs);
            return d;
        }
        var ctors = t.InstanceConstructors.Where(c => c.DeclaredAccessibility == Accessibility.Public)
            .Select(c => (object)new Dictionary<string, object?> { ["ps"] = Params(c.Parameters, rootNs) }).ToList();
        if (ctors.Count > 0 && !t.IsAbstract) d["ctors"] = ctors;
        var members = new SortedDictionary<string, List<object?>>(StringComparer.Ordinal);
        void Add(string name, object? m) { if (!members.TryGetValue(name, out var l)) members[name] = l = new(); l.Add(m); }
        foreach (var m in t.GetMembers())
        {
            if (m.DeclaredAccessibility != Accessibility.Public || m.IsImplicitlyDeclared) continue;
            switch (m)
            {
                case IFieldSymbol f:
                {
                    var x = new Dictionary<string, object?> { ["k"] = "field", ["t"] = Name(f.Type, rootNs) };
                    if (Nul(f.Type, f.NullableAnnotation)) x["nul"] = true;
                    if (f.IsStatic) x["st"] = true;
                    if (f.IsReadOnly) x["ro"] = true;
                    if (f.IsConst) { x["const"] = true; x["ro"] = true; x["value"] = f.ConstantValue is IConvertible c && f.ConstantValue is not string and not bool and not char ? Convert.ToDouble(c) : f.ConstantValue; }
                    Add(f.Name, x);
                    break;
                }
                case IPropertySymbol p:
                {
                    var x = new Dictionary<string, object?> { ["k"] = p.IsIndexer ? "indexer" : "prop", ["t"] = Name(p.Type, rootNs) };
                    if (Nul(p.Type, p.NullableAnnotation)) x["nul"] = true;
                    if (p.IsStatic) x["st"] = true;
                    bool get = p.GetMethod is { DeclaredAccessibility: Accessibility.Public }, set = p.SetMethod is { DeclaredAccessibility: Accessibility.Public, IsInitOnly: false };
                    if (!get && !set) break;
                    if (!get) x["wo"] = true;
                    if (!set) x["ro"] = true;
                    if (p.IsVirtual || p.IsOverride || p.IsAbstract) x["virt"] = true;
                    if (p.IsAbstract) x["abs"] = true;
                    if (p.IsIndexer) x["ps"] = Params(p.Parameters, rootNs);
                    Add(p.IsIndexer ? "[]" : p.Name, x);
                    break;
                }
                case IMethodSymbol mm when mm.MethodKind is MethodKind.Ordinary or MethodKind.UserDefinedOperator or MethodKind.Conversion:
                    Add(mm.MethodKind == MethodKind.Ordinary ? mm.Name : mm.MetadataName, Method(mm, rootNs));
                    break;
                case IEventSymbol e:
                    Add(e.Name, new Dictionary<string, object?> { ["k"] = "event", ["t"] = Name(e.Type, rootNs) });
                    break;
            }
        }
        if (members.Count > 0) d["members"] = members;
        return d;
    }

    static Dictionary<string, object?> Method(IMethodSymbol mi, string rootNs)
    {
        var m = new Dictionary<string, object?> { ["k"] = "method", ["ps"] = Params(mi.Parameters, rootNs), ["ret"] = mi.ReturnsVoid ? "void" : Name(mi.ReturnType, rootNs) };
        if (!mi.ReturnsVoid && Nul(mi.ReturnType, mi.ReturnNullableAnnotation)) m["rnul"] = true;
        if (mi.IsStatic) m["st"] = true;
        if ((mi.IsVirtual || mi.IsOverride || mi.IsAbstract) && !mi.IsSealed) m["virt"] = true;
        if (mi.IsAbstract) m["abs"] = true;
        if (mi.TypeParameters.Length > 0)
        {
            m["gen"] = mi.TypeParameters.Select(p => p.Name).ToArray();
            var cons = mi.TypeParameters.Select(p => p.ConstraintTypes.Select(c => Name(c, rootNs)).ToArray()).ToArray();
            if (cons.Any(c => c.Length > 0)) m["genCons"] = cons;
        }
        if (mi.IsExtensionMethod) m["ext"] = true;
        return m;
    }

    static List<object?> Params(IEnumerable<IParameterSymbol> ps, string rootNs)
    {
        var l = new List<object?>();
        foreach (var p in ps)
        {
            var d = new Dictionary<string, object?> { ["n"] = p.Name, ["t"] = Name(p.Type, rootNs) };
            if (Nul(p.Type, p.NullableAnnotation)) d["nul"] = true;
            if (p.IsOptional)
            {
                d["opt"] = true;
                if (p.HasExplicitDefaultValue)
                {
                    var v = p.ExplicitDefaultValue;
                    d["def"] = v is null ? null : v is string or bool ? v : v is IConvertible && v.GetType().IsPrimitive ? Convert.ToDouble(v) : v.ToString();
                }
            }
            if (p.IsParams) d["params"] = true;
            if (p.RefKind == RefKind.Out) d["out"] = true;
            else if (p.RefKind is RefKind.Ref or RefKind.In) d["ref"] = true;
            l.Add(d);
        }
        return l;
    }

    static bool Nul(ITypeSymbol t, NullableAnnotation a) => !t.IsValueType && a == NullableAnnotation.Annotated;

    /// <summary>The type's spelling as ApiDump writes it (keywords, <c>Ns.Outer.Inner</c>, <c>X&lt;A, B&gt;</c>, <c>T[]</c>,
    /// <c>T?</c> for Nullable); <paramref name="decl"/>: the declaration key (<c>X`2</c>).</summary>
    public static string Name(ITypeSymbol t, string rootNs, bool decl = false)
    {
        switch (t)
        {
            case IArrayTypeSymbol a: return Name(a.ElementType, rootNs) + "[" + new string(',', a.Rank - 1) + "]";
            case ITypeParameterSymbol tp: return tp.Name;
            case IPointerTypeSymbol p: return Name(p.PointedAtType, rootNs) + "*";
            case IDynamicTypeSymbol: return "dynamic";
        }
        if (t is IErrorTypeSymbol) return rootNs + "." + t.Name;   // not resolvable yet: a script class (they live in the root namespace)
        var kw = t.SpecialType switch
        {
            SpecialType.System_Double => "double", SpecialType.System_Single => "float", SpecialType.System_Int32 => "int", SpecialType.System_UInt32 => "uint",
            SpecialType.System_Int64 => "long", SpecialType.System_UInt64 => "ulong", SpecialType.System_Int16 => "short", SpecialType.System_UInt16 => "ushort",
            SpecialType.System_Byte => "byte", SpecialType.System_SByte => "sbyte", SpecialType.System_Boolean => "bool", SpecialType.System_String => "string",
            SpecialType.System_Object => "object", SpecialType.System_Void => "void", SpecialType.System_Char => "char", SpecialType.System_Decimal => "decimal",
            _ => null,
        };
        if (kw != null) return kw;
        if (t is INamedTypeSymbol nt && nt.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T) return Name(nt.TypeArguments[0], rootNs) + "?";
        var sb = new StringBuilder();
        var chain = new List<INamedTypeSymbol>();
        for (var x = t as INamedTypeSymbol; x != null; x = x.ContainingType) chain.Insert(0, x);
        var ns = t.ContainingNamespace is { IsGlobalNamespace: false } n ? n.ToDisplayString() : null;
        if (ns != null) sb.Append(ns).Append('.');
        for (int i = 0; i < chain.Count; i++)
        {
            var c = chain[i];
            if (i > 0) sb.Append('.');
            sb.Append(c.Name);
            if (c.TypeParameters.Length > 0)
            {
                if (decl) sb.Append('`').Append(c.TypeParameters.Length);
                else sb.Append('<').Append(string.Join(", ", c.TypeArguments.Select(a => Name(a, rootNs)))).Append('>');
            }
        }
        return sb.ToString();
    }

    /// <summary>TsnetRunner --project-api: compile the project's C# (not bin/obj, not tsnet's output) against the engine
    /// just far enough to bind declarations, and write the dump.</summary>
    public static int Run(string projectDir, string outFile, string rootNs)
    {
        var parse = new CSharpParseOptions(LanguageVersion.Preview);
        var trees = new List<SyntaxTree>();
        foreach (var f in EnumerateCs(projectDir))
            trees.Add(CSharpSyntaxTree.ParseText(SourceText.From(File.ReadAllText(f), Encoding.UTF8), parse, f));
        // the previous build's generated C# (TS script classes): referenced types resolve; excluded from the dump
        var gen = Path.Combine(projectDir, "obj", "tsnet");
        var genTrees = new HashSet<SyntaxTree>();
        if (Directory.Exists(gen))
            foreach (var f in Directory.GetFiles(gen, "*.cs"))
            {
                var tr = CSharpSyntaxTree.ParseText(SourceText.From(File.ReadAllText(f), Encoding.UTF8), parse, f);
                trees.Add(tr); genTrees.Add(tr);
            }
        trees.Add(CSharpSyntaxTree.ParseText("global using System; global using System.Collections.Generic; global using System.IO; global using System.Linq; global using System.Threading; global using System.Threading.Tasks;", parse, "__usings.cs"));
        var refs = new List<MetadataReference>();
        var tpa = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        foreach (var p in tpa) if (!p.Contains("Microsoft.CodeAnalysis") && !Path.GetFileName(p).StartsWith("BdvEngine", StringComparison.Ordinal)) refs.Add(MetadataReference.CreateFromFile(p));
        // the engine the project builds against (TSNET_ENGINE_DLL, set by BdvTsScripts.targets), else the runner's copy —
        // with the engine's own assemblies (BdvEngine.Core…) from the same folder, not the runner's (as old as the runner)
        var engine = Environment.GetEnvironmentVariable("TSNET_ENGINE_DLL") is { Length: > 0 } e && File.Exists(e) ? e : Path.Combine(AppContext.BaseDirectory, "BdvEngine.dll");
        foreach (var p in Directory.GetFiles(Path.GetDirectoryName(Path.GetFullPath(engine))!, "BdvEngine*.dll"))
            refs.Add(MetadataReference.CreateFromFile(p));
        var comp = CSharpCompilation.Create("ProjectApi", trees, refs, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        var json = Dump(comp, t => !genTrees.Contains(t) && t.FilePath != "__usings.cs", rootNs);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outFile))!);
        if (!File.Exists(outFile) || File.ReadAllText(outFile) != json) File.WriteAllText(outFile, json, new UTF8Encoding(false));
        return 0;
    }

    /// <summary>A project's own .cs files (bin, obj, hidden and symlinked folders skipped).</summary>
    public static IEnumerable<string> EnumerateCs(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var d = stack.Pop();
            string[] files, dirs;
            try { files = Directory.GetFiles(d, "*.cs"); dirs = Directory.GetDirectories(d); } catch { continue; }
            foreach (var f in files.OrderBy(x => x, StringComparer.Ordinal)) yield return f;
            foreach (var sub in dirs)
            {
                var name = Path.GetFileName(sub);
                if (name.StartsWith('.') || (d == root && name is "bin" or "obj") || name == "node_modules") continue;
                try { if (new DirectoryInfo(sub).LinkTarget != null) continue; } catch { continue; }
                stack.Push(sub);
            }
        }
    }
}
