namespace BdvEngine.Editor;

// [editor-save] The code editor's half of the Roslyn service: the project's real compile settings (from the live host), unsaved
// buffers (overlays), live diagnostics, completion and signature help. Compiled with CodeServiceSource.Text (same rules).
internal static partial class CodeServiceSource
{
    public const string EditText = """"
#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

internal sealed partial class CodeWorkspace
{
    private JsonObject? _info;
    private readonly ConcurrentDictionary<string, string> _overlay = new(StringComparer.Ordinal);
    private SyntaxTree? _usingsTree;
    private HashSet<string> _noWarn = new(StringComparer.OrdinalIgnoreCase) { "CS1701", "CS1702", "CS8019" };
    private List<Regex>? _removes;
    private HashSet<string>? _fileSet;

    // ═════════════════════════════════════════════════════════════════════
    //  compile settings: the live host's (exact), else a light read of the .csproj
    // ═════════════════════════════════════════════════════════════════════

    public void UpdateInfo(JsonObject info)
    {
        var old = _info?.ToJsonString();
        var fresh = (JsonObject)info.DeepClone();
        // the file list changes with every new file: compare the settings only
        static string Key(JsonObject? o) { if (o == null) return ""; var c = (JsonObject)o.DeepClone(); c.Remove("files"); return c.ToJsonString(); }
        bool settingsChanged = Key(_info) != Key(fresh);
        _info = fresh;
        _fileSet = null; _removes = null;
        if (settingsChanged && old != null) Build();   // nullable, defines, usings… changed: rebuild the compilations
        else _lastRefresh = 0;                          // pick new/removed files up at the next query
    }

    private string? InfoS(string k) => _info?[k] is JsonValue v ? v.ToString() : null;
    private bool InfoB(string k, bool def) => _info?[k] is JsonValue v ? v.ToString() is "true" or "True" or "1" : def;
    private IEnumerable<string> InfoA(string k) => (_info?[k] as JsonArray)?.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0) ?? Enumerable.Empty<string>();

    private string? _csprojText;
    private string CsprojText()
    {
        if (_csprojText != null) return _csprojText;
        try { var f = Directory.GetFiles(ProjectDir, "*.csproj").FirstOrDefault(); _csprojText = f != null ? File.ReadAllText(f) : ""; }
        catch { _csprojText = ""; }
        return _csprojText;
    }

    private string? CsprojProp(string name)
    {
        var m = Regex.Match(CsprojText(), "<" + name + @">\s*([^<]*?)\s*</" + name + ">", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : null;
    }

    private CSharpParseOptions ParseOptionsFromInfo()
    {
        var defines = _info != null ? InfoA("defines").ToList() : (CsprojProp("DefineConstants") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(d => !d.StartsWith("$(")).ToList();
        if (!defines.Contains("DEBUG") && _info == null) defines.Add("DEBUG");
        defines.Add("NET"); defines.Add("NET10_0"); defines.Add("NET10_0_OR_GREATER");
        return new CSharpParseOptions(LanguageVersion.Preview, DocumentationMode.Parse, SourceCodeKind.Regular, defines.Distinct());
    }

    private CSharpCompilationOptions ProjectOptions(CSharpCompilationOptions lib)
    {
        var nullable = (_info != null ? InfoS("nullable") : CsprojProp("Nullable")) ?? "disable";
        bool unsafeOk = _info != null ? InfoB("allowUnsafe", true) : (CsprojProp("AllowUnsafeBlocks") ?? "true").Equals("true", StringComparison.OrdinalIgnoreCase);
        var noWarn = _info != null ? InfoA("noWarn") : (CsprojProp("NoWarn") ?? "").Replace("$(NoWarn)", "").Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var w in noWarn) _noWarn.Add(w.All(char.IsDigit) ? "CS" + w : w);
        var nc = nullable.ToLowerInvariant() switch
        {
            "enable" => NullableContextOptions.Enable, "warnings" => NullableContextOptions.Warnings,
            "annotations" => NullableContextOptions.Annotations, _ => NullableContextOptions.Disable,
        };
        bool exe = _info == null || InfoB("outputExe", true);
        return lib.WithOutputKind(exe ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary)
                  .WithNullableContextOptions(nc).WithAllowUnsafe(unsafeOk)
                  .WithSpecificDiagnosticOptions(_noWarn.Select(id => new KeyValuePair<string, ReportDiagnostic>(id, ReportDiagnostic.Suppress)));
    }

    private string GlobalUsingsText()
    {
        if (_info != null) return InfoS("usings") ?? "";
        var sb = new StringBuilder();
        var seen = new HashSet<string>();
        if ((CsprojProp("ImplicitUsings") ?? "").Equals("enable", StringComparison.OrdinalIgnoreCase))
            foreach (var u in new[] { "System", "System.Collections.Generic", "System.IO", "System.Linq", "System.Net.Http", "System.Threading", "System.Threading.Tasks" })
                if (seen.Add(u)) sb.Append("global using global::").Append(u).Append(";\n");
        foreach (Match m in Regex.Matches(CsprojText(), @"<Using\s+Include=""([^""]+)""([^>]*)/?>", RegexOptions.IgnoreCase))
        {
            var name = m.Groups[1].Value; var rest = m.Groups[2].Value;
            if (!seen.Add(name)) continue;
            if (Regex.IsMatch(rest, @"Static=""true""", RegexOptions.IgnoreCase)) sb.Append("global using static global::").Append(name).Append(";\n");
            else if (Regex.Match(rest, @"Alias=""([^""]+)""") is { Success: true } a) sb.Append("global using ").Append(a.Groups[1].Value).Append(" = global::").Append(name).Append(";\n");
            else sb.Append("global using global::").Append(name).Append(";\n");
        }
        return sb.ToString();
    }

    /// <summary>The project's C# files: the host's list (sketches: just that file), new files found on disk unless the csproj
    /// removes them (<c>&lt;Compile Remove&gt;</c>).</summary>
    private IEnumerable<string> ProjectFiles()
    {
        if (_info != null)
        {
            _fileSet ??= InfoA("files").Select(Path.GetFullPath).ToHashSet(StringComparer.Ordinal);
            if (InfoS("kind") == "sketch") return _fileSet;
            _removes ??= InfoA("removes").Select(r => { try { return new Regex(r, RegexOptions.IgnoreCase); } catch { return null; } }).Where(r => r != null).ToList()!;
            var list = new HashSet<string>(_fileSet, StringComparer.Ordinal);
            foreach (var f in EnumerateCs(ProjectDir))
            {
                var rel = Path.GetRelativePath(ProjectDir, f).Replace('\\', '/');
                if (_removes.Any(r => r.IsMatch(rel))) continue;
                list.Add(f);
            }
            return list;
        }
        return EnumerateCs(ProjectDir);
    }

    // ═════════════════════════════════════════════════════════════════════
    //  unsaved buffers
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>Use <paramref name="text"/> for <paramref name="file"/> instead of what is on disk (null: back to the disk).</summary>
    public JsonObject SetOverlay(string file, string? text)
    {
        file = Path.GetFullPath(file);
        lock (_swap)
        {
            if (text == null)
            {
                if (!_overlay.TryRemove(file, out _)) return new JsonObject { ["file"] = file, ["overlay"] = false };
                if (_trees.TryGetValue(file, out var v)) _trees[file] = (v.Tree, 0, v.IsEngine);   // re-read from disk at the next refresh
                _lastRefresh = 0;
                return new JsonObject { ["file"] = file, ["overlay"] = false };
            }
            if (_overlay.TryGetValue(file, out var cur) && cur == text && _trees.ContainsKey(file)) return new JsonObject { ["file"] = file, ["overlay"] = true, ["same"] = true };
            _overlay[file] = text;
            var nt = CSharpSyntaxTree.ParseText(SourceText.From(text, Encoding.UTF8), _parse, file);
            if (_trees.TryGetValue(file, out var old))
            {
                if (old.IsEngine && _engine != null)
                {
                    _engine = _engine.ReplaceSyntaxTree(old.Tree, nt);
                    var oldRef = _project.References.FirstOrDefault(rf => rf is CompilationReference);
                    if (oldRef != null) _project = _project.ReplaceReference(oldRef, _engine.ToMetadataReference());
                }
                else _project = _project.ReplaceSyntaxTree(old.Tree, nt);
                _trees[file] = (nt, -1, old.IsEngine);
            }
            else if (file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && (file + "/").StartsWith(ProjectDir.TrimEnd('/') + "/", StringComparison.Ordinal))
            {
                _project = _project.AddSyntaxTrees(nt);
                _trees[file] = (nt, -1, false);
            }
            else return new JsonObject { ["file"] = file, ["overlay"] = true, ["indexed"] = false };
            return new JsonObject { ["file"] = file, ["overlay"] = true, ["indexed"] = true };
        }
    }

    private static int Position(SourceText text, int line, int col)
    {
        if (text.Lines.Count == 0) return 0;
        line = Math.Clamp(line, 1, text.Lines.Count);
        var l = text.Lines[line - 1];
        return l.Start + Math.Clamp(col - 1, 0, l.End - l.Start);
    }

    private (SyntaxTree Tree, CSharpCompilation Comp, SemanticModel Model, SourceText Text) Open(JsonObject r)
    {
        var file = BdvCodeService.S(r, "file") ?? throw new ArgumentException("file is required");
        if (BdvCodeService.S(r, "text") is { } text) SetOverlay(file, text);
        var t = TreeOf(file) ?? throw new ArgumentException($"{file} is not part of the project");
        return (t.Tree, t.Comp, t.Comp.GetSemanticModel(t.Tree), t.Tree.GetText());
    }

    // ═════════════════════════════════════════════════════════════════════
    //  diagnostics
    // ═════════════════════════════════════════════════════════════════════

    public JsonObject Diagnostics(JsonObject r)
    {
        var sw = Stopwatch.StartNew();
        var (tree, comp, model, text) = Open(r);
        var arr = new JsonArray();
        int errors = 0, warnings = 0;
        int limit = BdvCodeService.I(r, "limit") ?? 500;
        var seen = new HashSet<(int, int, string)>();
        foreach (var d in model.GetDiagnostics().OrderBy(d => d.Location.SourceSpan.Start))
        {
            if (d.Severity == DiagnosticSeverity.Hidden || _noWarn.Contains(d.Id) || d.IsSuppressed) continue;
            if (d.Severity == DiagnosticSeverity.Warning && d.WarningLevel > 4) continue;
            if (!d.Location.IsInSource || d.Location.SourceTree != tree) continue;
            var span = d.Location.GetLineSpan();
            if (!seen.Add((d.Location.SourceSpan.Start, d.Location.SourceSpan.Length, d.Id))) continue;
            if (d.Severity == DiagnosticSeverity.Error) errors++; else if (d.Severity == DiagnosticSeverity.Warning) warnings++;
            if (arr.Count >= limit) continue;
            arr.Add(new JsonObject
            {
                ["line"] = span.StartLinePosition.Line + 1, ["col"] = span.StartLinePosition.Character + 1,
                ["endLine"] = span.EndLinePosition.Line + 1, ["endCol"] = span.EndLinePosition.Character + 1,
                ["severity"] = d.Severity switch { DiagnosticSeverity.Error => "error", DiagnosticSeverity.Warning => "warning", _ => "info" },
                ["id"] = d.Id, ["message"] = d.GetMessage(System.Globalization.CultureInfo.InvariantCulture),
            });
        }
        return new JsonObject { ["file"] = tree.FilePath, ["diagnostics"] = arr, ["errors"] = errors, ["warnings"] = warnings, ["bindMs"] = Math.Round(sw.Elapsed.TotalMilliseconds, 1) };
    }

    // ═════════════════════════════════════════════════════════════════════
    //  completion
    // ═════════════════════════════════════════════════════════════════════

    private static readonly string[] Keywords =
    {
        "abstract","as","base","bool","break","byte","case","catch","char","checked","class","const","continue","decimal","default","delegate","do",
        "double","else","enum","event","explicit","extern","false","finally","fixed","float","for","foreach","goto","if","implicit","in","int",
        "interface","internal","is","lock","long","namespace","new","null","object","operator","out","override","params","private","protected",
        "public","readonly","record","ref","return","sbyte","sealed","short","sizeof","stackalloc","static","string","struct","switch","this","throw",
        "true","try","typeof","uint","ulong","unchecked","unsafe","ushort","using","var","virtual","void","volatile","while","async","await","yield",
        "nameof","when","where","with","init","required","get","set","value","partial",
    };

    public JsonObject Complete(JsonObject r)
    {
        var (tree, comp, model, text) = Open(r);
        int pos = Position(text, BdvCodeService.I(r, "line") ?? 1, BdvCodeService.I(r, "col") ?? 1);
        int start = pos;
        while (start > 0 && (char.IsLetterOrDigit(text[start - 1]) || text[start - 1] == '_')) start--;
        string prefix = text.ToString(TextSpan.FromBounds(start, pos));
        var root = tree.GetRoot();
        var items = new List<(ISymbol? Sym, string Name, string Kind, string Detail)>();
        bool member = false;
        // in a comment or a string: nothing
        var tokAt = root.FindToken(Math.Max(0, pos - 1), findInsideTrivia: true);
        if (tokAt.IsKind(SyntaxKind.StringLiteralToken) && tokAt.Span.Contains(Math.Max(0, pos - 1)) || root.FindTrivia(Math.Max(0, pos - 1)) is var tr && (tr.IsKind(SyntaxKind.SingleLineCommentTrivia) || tr.IsKind(SyntaxKind.MultiLineCommentTrivia)) && tr.Span.Contains(Math.Max(0, pos - 1)))
            return new JsonObject { ["items"] = new JsonArray(), ["start"] = start, ["prefix"] = prefix, ["member"] = false };
        if (start > 0 && text[start - 1] == '.')
        {
            member = true;
            var dot = root.FindToken(start - 1);
            ExpressionSyntax? recv = dot.Parent switch
            {
                MemberAccessExpressionSyntax ma => ma.Expression,
                QualifiedNameSyntax qn => qn.Left,
                MemberBindingExpressionSyntax mb => (mb.Parent?.Parent as ConditionalAccessExpressionSyntax)?.Expression ?? FindConditional(mb),
                _ => null,
            };
            if (recv != null)
            {
                var si = model.GetSymbolInfo(recv);
                var sym = si.Symbol ?? si.CandidateSymbols.FirstOrDefault();
                IEnumerable<ISymbol> found;
                if (sym is INamespaceSymbol ns) found = model.LookupNamespacesAndTypes(start, ns);
                else if (sym is INamedTypeSymbol nt) found = model.LookupStaticMembers(start, nt);
                else
                {
                    var type = model.GetTypeInfo(recv).Type;
                    if (type is ITypeParameterSymbol tp) type = tp.ConstraintTypes.FirstOrDefault() ?? comp.GetSpecialType(SpecialType.System_Object);
                    found = type != null ? model.LookupSymbols(start, type, includeReducedExtensionMethods: true).Where(s => !s.IsStatic || s is IMethodSymbol { MethodKind: MethodKind.ReducedExtension }) : Enumerable.Empty<ISymbol>();
                }
                foreach (var s in found) Add(s);
            }
        }
        else
        {
            foreach (var s in model.LookupSymbols(start)) Add(s);
            foreach (var k in Keywords) items.Add((null, k, "keyword", ""));
        }
        void Add(ISymbol s)
        {
            if (s.IsImplicitlyDeclared && s is not IMethodSymbol { MethodKind: MethodKind.ReducedExtension }) return;
            if (s is IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor or MethodKind.Destructor or MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.EventAdd or MethodKind.EventRemove or MethodKind.UserDefinedOperator or MethodKind.Conversion }) return;
            if (s.Name.Length == 0 || s.Name.StartsWith('<') || s.Name.Contains('.')) return;
            items.Add((s, s.Name, KindOf(s), s.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
        }
        // group overloads; rank: prefix (case-sensitive) > prefix > camel humps > contains
        var groups = items.GroupBy(i => (i.Name, i.Kind)).Select(g => (g.Key.Name, g.Key.Kind, Detail: g.First().Detail, Count: g.Count(), Sym: g.First().Sym)).ToList();
        int Rank(string name)
        {
            if (prefix.Length == 0) return 1;
            if (name.StartsWith(prefix, StringComparison.Ordinal)) return 4;
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return 3;
            if (Humps(name, prefix)) return 2;
            if (name.Contains(prefix, StringComparison.OrdinalIgnoreCase)) return 1;
            return 0;
        }
        var arr = new JsonArray();
        int limit = BdvCodeService.I(r, "limit") ?? 400;
        foreach (var g in groups.Select(g => (G: g, R: Rank(g.Name))).Where(x => x.R > 0)
                     .OrderByDescending(x => x.R).ThenBy(x => x.G.Kind == "keyword" ? 1 : 0).ThenBy(x => x.G.Name, StringComparer.OrdinalIgnoreCase).Take(limit))
        {
            var o = new JsonObject { ["label"] = g.G.Name, ["kind"] = g.G.Kind, ["detail"] = g.G.Detail + (g.G.Count > 1 ? $"  (+{g.G.Count - 1} overloads)" : "") };
            if (g.G.Sym is { } sym && g.G.Kind is "method" or "extension") o["call"] = true;
            arr.Add(o);
        }
        return new JsonObject { ["items"] = arr, ["start"] = start - text.Lines.GetLineFromPosition(start).Start + 1, ["prefix"] = prefix, ["member"] = member, ["total"] = groups.Count };
    }

    private static ExpressionSyntax? FindConditional(SyntaxNode n)
    {
        for (var p = n.Parent; p != null; p = p.Parent) if (p is ConditionalAccessExpressionSyntax c) return c.Expression;
        return null;
    }

    private static bool Humps(string name, string q)
    {
        int k = 0;
        for (int i = 0; i < name.Length && k < q.Length; i++)
            if ((i == 0 || char.IsUpper(name[i]) || name[i - 1] == '_') && char.ToUpperInvariant(name[i]) == char.ToUpperInvariant(q[k])) k++;
        return k == q.Length && q.Length > 1;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  signature help
    // ═════════════════════════════════════════════════════════════════════

    public JsonObject SignatureHelp(JsonObject r)
    {
        var (tree, comp, model, text) = Open(r);
        int pos = Position(text, BdvCodeService.I(r, "line") ?? 1, BdvCodeService.I(r, "col") ?? 1);
        var root = tree.GetRoot();
        var tok = root.FindToken(Math.Max(0, pos - 1));
        BaseArgumentListSyntax? list = null;
        for (var n = tok.Parent; n != null; n = n.Parent)
        {
            if (n is BaseArgumentListSyntax al)
            {
                var (open, close) = al switch { ArgumentListSyntax a => (a.OpenParenToken, a.CloseParenToken), BracketedArgumentListSyntax b => (b.OpenBracketToken, b.CloseBracketToken), _ => (default, default) };
                if (open.Span.End <= pos && (close.IsMissing || pos <= close.SpanStart)) { list = al; break; }
            }
            if (n is StatementSyntax or MemberDeclarationSyntax) break;
        }
        if (list == null) return new JsonObject { ["found"] = false };
        int param = list.Arguments.GetSeparators().Count(s => s.SpanStart < pos);
        IEnumerable<IMethodSymbol> methods = Enumerable.Empty<IMethodSymbol>();
        ISymbol? bound = null;
        switch (list.Parent)
        {
            case InvocationExpressionSyntax inv:
            {
                methods = model.GetMemberGroup(inv.Expression).OfType<IMethodSymbol>();
                var si = model.GetSymbolInfo(inv);
                bound = si.Symbol;
                if (!methods.Any()) methods = si.CandidateSymbols.OfType<IMethodSymbol>();
                break;
            }
            case BaseObjectCreationExpressionSyntax oc:
            {
                var type = model.GetTypeInfo(oc).Type as INamedTypeSymbol;
                methods = type?.InstanceConstructors.Where(c => !c.IsImplicitlyDeclared || c.Parameters.Length == 0) ?? Enumerable.Empty<IMethodSymbol>();
                bound = model.GetSymbolInfo(oc).Symbol;
                break;
            }
            case ConstructorInitializerSyntax ci:
                methods = model.GetMemberGroup(ci).OfType<IMethodSymbol>(); bound = model.GetSymbolInfo(ci).Symbol; break;
            case ElementAccessExpressionSyntax ea:
                methods = (model.GetTypeInfo(ea.Expression).Type?.GetMembers().OfType<IPropertySymbol>().Where(p => p.IsIndexer).Select(p => p.GetMethod).Where(m => m != null) ?? Enumerable.Empty<IMethodSymbol?>())!;
                break;
        }
        var list2 = methods.Where(m => m.DeclaredAccessibility != Accessibility.Private || m.Locations.Any(l => l.SourceTree == tree)).Distinct<IMethodSymbol>(SymbolEqualityComparer.Default).Take(30).ToList();
        if (list2.Count == 0) return new JsonObject { ["found"] = false };
        int argc = list.Arguments.Count;
        int active = bound != null ? list2.FindIndex(m => SymbolEqualityComparer.Default.Equals(m, bound) || SymbolEqualityComparer.Default.Equals(m, bound.OriginalDefinition)) : -1;
        if (active < 0) active = Math.Max(0, list2.FindIndex(m => m.Parameters.Length > param || m.Parameters.LastOrDefault()?.IsParams == true));
        var sigs = new JsonArray();
        foreach (var m in list2)
        {
            var sb = new StringBuilder();
            var name = m.MethodKind == MethodKind.Constructor ? m.ContainingType.Name : m.Name;
            sb.Append(m.MethodKind == MethodKind.Constructor ? "new " : m.ReturnType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) + " ").Append(name).Append('(');
            var ps = new JsonArray();
            for (int i = 0; i < m.Parameters.Length; i++)
            {
                if (i > 0) sb.Append(", ");
                var p = m.Parameters[i];
                int s0 = sb.Length;
                sb.Append(p.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat.WithParameterOptions(SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeName | SymbolDisplayParameterOptions.IncludeDefaultValue | SymbolDisplayParameterOptions.IncludeParamsRefOut)));
                ps.Add(new JsonObject { ["name"] = p.Name, ["start"] = s0, ["end"] = sb.Length });
            }
            sb.Append(')');
            var o = new JsonObject { ["label"] = sb.ToString(), ["params"] = ps };
            try
            {
                var xml = m.GetDocumentationCommentXml();
                if (!string.IsNullOrWhiteSpace(xml))
                {
                    var sm = Regex.Match(xml, "<summary>(.*?)</summary>", RegexOptions.Singleline);
                    if (sm.Success) o["doc"] = Regex.Replace(Regex.Replace(sm.Groups[1].Value, "<[^>]+cref=\"[A-Z]:([^\"]+)\"[^>]*/>", x => x.Groups[1].Value.Split('.').Last()), @"<[^>]+>|\s+", " ").Trim();
                }
            }
            catch { }
            sigs.Add(o);
        }
        return new JsonObject { ["found"] = true, ["signatures"] = sigs, ["active"] = active, ["param"] = param, ["args"] = argc };
    }
}
"""";
}
