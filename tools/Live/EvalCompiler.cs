using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;

namespace BdvLive;

/// <summary>
/// The C# console's compiler (docs/native/console.md): turns one snippet into one Roslyn <b>script</b> compilation, so the
/// last expression is the result and top-level <c>await</c> works, with the REPL state of the evals before it (variables,
/// properties, methods, types, usings) in scope.
///
/// <para>REPL state does not use Roslyn's submission chain (a chained submission retains O(n) — 500 evals ≈ 1 GB): every eval is
/// an independent script compilation, and what earlier evals declared (variables, properties, methods, types, usings) reaches it
/// through forwarding members in its prelude that point at the archived submission objects (see <see cref="Session"/>).</para>
///
/// <para>Hosts that have Roslyn (tools/Live — the live host and the editor host — and tools/tsnet/runner) call
/// <see cref="Register"/>; the engine (BdvEngine.Dev.EvalService) finds the delegate under <see cref="Key"/> and calls it from
/// a worker thread. Only BCL types cross: the request names the run's assemblies (System.Reflection.Assembly objects — read,
/// never kept), the reply carries the PE/PDB bytes and an opaque session object the engine hands back next time (it lives in
/// the run's statics, so it dies with the run).</para>
///
/// <para>Access: the game's and the engine's metadata are referenced <b>publicized</b> (a patched copy of their metadata tables
/// with every type, method and field public), so a snippet may use internal and private members with full static typing; the
/// emitted submission gets <c>[assembly: IgnoresAccessChecksTo(...)]</c> for each of them (scripts cannot declare assembly
/// attributes: the attribute is declared on a marker class and moved onto the assembly in the PE), which makes the runtime
/// skip its access checks.</para>
/// </summary>
static class EvalCompiler
{
    /// <summary><see cref="AppContext"/> data key of the compile delegate (BdvEngine.Dev.EvalService.CompilerKey).</summary>
    public const string Key = "BdvEngine.Eval.Compiler";

    public static void Register() => AppContext.SetData(Key, (Func<IDictionary<string, object?>, IDictionary<string, object?>>)Compile);

    /// <summary>Warm Roslyn up off the main thread (the first eval of a fresh host then takes ~0.1 s instead of ~1 s).</summary>
    public static void WarmUpInBackground() => ThreadPool.QueueUserWorkItem(_ =>
    {
        try
        {
            var refs = FrameworkRefs.Value;
            var tree = CSharpSyntaxTree.ParseText("var a = 1; System.Linq.Enumerable.Range(0, a).Sum()", ScriptParse);
            var comp = CSharpCompilation.CreateScriptCompilation("bdv-eval-warmup", tree, refs, BaseOptions.WithUsings("System", "System.Linq"));
            using var ms = new MemoryStream();
            comp.Emit(ms);
        }
        catch { /* best effort */ }
    });

    /// <summary>The REPL state of a run (handed back by the engine on every request; dies with the run). Not a Roslyn
    /// submission chain: a chained submission retains O(n) per submission (500 evals ≈ 1 GB). Each eval is an independent script
    /// compilation; what earlier evals declared reaches it through forwarding members generated into its prelude, which point
    /// at the archived submission objects (<c>EvalService.Instance(k)</c>) through the earlier submissions' metadata.</summary>
    sealed class Session
    {
        public List<MetadataReference> Refs = new();   // framework + the run's assemblies
        public HashSet<string> RefNames = new(StringComparer.Ordinal);
        public string[] Access = Array.Empty<string>();
        public CSharpCompilationOptions Options = BaseOptions;
        public string UsingsKey = "";
        /// <summary>Visible REPL declarations by name (the latest wins), with the forwarding source a later eval compiles.</summary>
        public Dictionary<string, Decl> Decls = new(StringComparer.Ordinal);
        /// <summary>using directives typed in earlier evals (replayed, in order).</summary>
        public List<string> Usings = new();
        /// <summary>Earlier submissions that still declare something visible: eval id → their (publicized) metadata.</summary>
        public Dictionary<int, (string Name, MetadataReference Ref)> Evals = new();
        public Session Clone() => new()
        {
            Refs = Refs, RefNames = RefNames, Access = Access, Options = Options, UsingsKey = UsingsKey,
            Decls = new(Decls, StringComparer.Ordinal), Usings = new(Usings), Evals = new(Evals),
        };
    }

    /// <summary>One REPL declaration: <see cref="Member"/> goes among the prelude's members, <see cref="Using"/> among its
    /// using directives (type aliases).</summary>
    sealed record Decl(string Name, int Eval, string? Member, string? Using, string What);

    private static readonly CSharpParseOptions ScriptParse = new(LanguageVersion.Preview, DocumentationMode.None, SourceCodeKind.Script);
    private static readonly CSharpCompilationOptions BaseOptions = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
            optimizationLevel: OptimizationLevel.Debug, allowUnsafe: true, nullableContextOptions: NullableContextOptions.Disable, concurrentBuild: false)
        .WithSpecificDiagnosticOptions(new Dictionary<string, ReportDiagnostic>
        {
            // REPL noise: unused variables / results, async without await, obsolete engine members, hiding a previous submission's name
            ["CS0168"] = ReportDiagnostic.Suppress, ["CS0219"] = ReportDiagnostic.Suppress, ["CS1998"] = ReportDiagnostic.Suppress,
            ["CS4014"] = ReportDiagnostic.Suppress, ["CS0612"] = ReportDiagnostic.Suppress, ["CS0618"] = ReportDiagnostic.Suppress,
            ["CS0108"] = ReportDiagnostic.Suppress, ["CS8019"] = ReportDiagnostic.Suppress, ["CS0105"] = ReportDiagnostic.Suppress,
            ["CS1701"] = ReportDiagnostic.Suppress, ["CS1702"] = ReportDiagnostic.Suppress, ["CS0436"] = ReportDiagnostic.Suppress,
        });

    public static IDictionary<string, object?> Compile(IDictionary<string, object?> req)
    {
        var sw = Stopwatch.StartNew();
        var res = new Dictionary<string, object?>();
        try
        {
            string mode = req.TryGetValue("mode", out var m) && m is string ms ? ms : "compile";
            string code = (string)req["code"]!;
            string file = req.TryGetValue("file", out var f) && f is string fs ? fs : "eval";
            int evalId = req.TryGetValue("eval", out var ev) && ev is int ei ? ei : 0;
            var session = PrepareSession(req.TryGetValue("session", out var so) && so is Session s0 ? s0 : null, req);
            res["refsMs"] = sw.Elapsed.TotalMilliseconds;

            // ── the snippet as the user wrote it ──
            var userTree = CSharpSyntaxTree.ParseText(code, ScriptParse, path: file);
            if (EndsWithMissingSemicolon(userTree, code))
            {
                var fixedTree = CSharpSyntaxTree.ParseText(code + ";", ScriptParse, path: file);
                if (!fixedTree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error)) { code += ";"; userTree = fixedTree; }
            }
            var userRoot = (CompilationUnitSyntax)userTree.GetRoot();
            int usingsEnd = userRoot.Usings.Count > 0 ? userRoot.Usings.Last().FullSpan.End : 0;
            if (userRoot.Externs.Count > 0) usingsEnd = Math.Max(usingsEnd, userRoot.Externs.Last().FullSpan.End);
            var restPos = userTree.GetText().Lines.GetLinePosition(usingsEnd);
            string? prelude = req.TryGetValue("prelude", out var pre) && pre is string ps && ps.Length > 0 ? ps : null;
            string scriptClass = $"__Eval{evalId}";
            string name = req.TryGetValue("name", out var nm) && nm is string ns ? ns : $"bdv-eval-{evalId}";
            var options = session.Options.WithScriptClassName(scriptClass);

            // earlier declarations: forwards, minus the ones this snippet redeclares or that do not compile (dropped below)
            var forwards = session.Decls.Values.Where(d => d.Eval != evalId).ToList();
            CSharpCompilation comp = null!;
            SyntaxTree tree = null!;
            int delta = 0;
            List<Diagnostic> diags = new();
            var dropped = new List<string>();
            string? guard = req.TryGetValue("guard", out var g) && g is string gs && gs.Length > 0 && HasLoops(userTree) ? gs : null;
            var peStream = new MemoryStream();
            var pdbStream = new MemoryStream();
            var emitOptions = new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb, pdbFilePath: name + ".pdb");
            bool emitted = false;
            var tEmit = new Stopwatch();
            for (int round = 0; round < 4; round++)
            {
                var (text, d, memberLines) = Assemble(code, usingsEnd, restPos, file, session, forwards, prelude);
                delta = d;
                tree = CSharpSyntaxTree.ParseText(SourceText.From(text, Encoding.UTF8), ScriptParse, path: file);
                var refs = session.Evals.Count == 0 ? session.Refs
                    : session.Refs.Concat(session.Evals.Where(e => forwards.Any(fw => fw.Eval == e.Key)).Select(e => e.Value.Ref)).ToList();
                comp = CSharpCompilation.CreateScriptCompilation(name, tree, refs, options);
                if (mode == "complete") break;
                if (guard == null)
                {
                    // no loops to guard: emit straight away (binding once), its diagnostics are the user's
                    peStream.SetLength(0); pdbStream.SetLength(0);
                    tEmit.Restart();
                    var er = comp.Emit(peStream, pdbStream, options: emitOptions);
                    tEmit.Stop();
                    emitted = er.Success;
                    diags = er.Diagnostics.Where(x => x.Severity >= DiagnosticSeverity.Warning).ToList();
                }
                else diags = comp.GetDiagnostics().Where(x => x.Severity >= DiagnosticSeverity.Warning).ToList();
                var errs = diags.Where(x => x.Severity == DiagnosticSeverity.Error).ToList();
                if (errs.Count == 0 || forwards.Count == 0) break;
                // an error in a forward (it no longer compiles), or the snippet redeclaring a forwarded name: drop that forward
                var bad = new HashSet<string>(StringComparer.Ordinal);
                foreach (var e in errs)
                {
                    var span = e.Location.GetMappedLineSpan();
                    if (span.Path == file + "-prelude" && memberLines.TryGetValue(span.StartLinePosition.Line, out var who)) bad.Add(who);
                    if (e.Id is "CS0102" or "CS0111" or "CS0128" or "CS0101" or "CS0576" && Quoted(e) is { } q && forwards.Any(fw => fw.Name == q)) bad.Add(q);
                }
                if (bad.Count == 0) break;
                forwards.RemoveAll(fw => bad.Contains(fw.Name));
                dropped.AddRange(bad);
            }
            if (dropped.Count > 0) res["dropped"] = string.Join(", ", dropped.Distinct());

            if (mode == "complete")
            {
                int pos = req.TryGetValue("position", out var p) && p is int pi ? Math.Clamp(pi, 0, code.Length) : code.Length;
                Complete(res, comp, tree, pos >= usingsEnd ? pos + delta : pos, pos >= usingsEnd ? delta : 0);
                res["ok"] = true;
                res["ms"] = sw.Elapsed.TotalMilliseconds;
                return res;
            }

            res["diagMs"] = sw.Elapsed.TotalMilliseconds - (double)res["refsMs"]! - tEmit.Elapsed.TotalMilliseconds;
            res["diagnostics"] = DiagnosticsJson(diags, file);
            if (diags.Any(d => d.Severity == DiagnosticSeverity.Error)) { res["ok"] = false; res["ms"] = sw.Elapsed.TotalMilliseconds; return res; }

            var (hasValue, valueType) = LastExpression(comp, tree);
            res["hasValue"] = hasValue;
            res["valueType"] = valueType;

            var emitComp = comp;
            if (!emitted)
            {
                // loops: the guard goes into the tree that is emitted (diagnostics above came from the user's own text)
                var guarded = new LoopGuard(guard ?? "").Visit(tree.GetRoot());
                emitComp = comp.ReplaceSyntaxTree(tree, tree.WithRootAndOptions(guarded, tree.Options));
                peStream.SetLength(0); pdbStream.SetLength(0);
                tEmit.Restart();
                var emit = emitComp.Emit(peStream, pdbStream, options: emitOptions);
                tEmit.Stop();
                if (!emit.Success)
                {
                    res["ok"] = false;
                    res["diagnostics"] = DiagnosticsJson(emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList(), file);
                    res["ms"] = sw.Elapsed.TotalMilliseconds;
                    return res;
                }
            }
            res["emitMs"] = tEmit.Elapsed.TotalMilliseconds;
            var pe = peStream.ToArray();
            MoveAccessAttributesToAssembly(pe);
            var entry = emitComp.GetEntryPoint(default) ?? throw new InvalidOperationException("the submission has no entry point");
            res["pe"] = pe;
            res["pdb"] = pdbStream.ToArray();
            res["type"] = entry.ContainingType.MetadataName;
            res["method"] = entry.MetadataName;
            res["slot"] = 1;

            // ── the next REPL state (the engine commits it once the submission's object exists) ──
            var next = session.Clone();
            foreach (var fw in session.Decls.Values) if (!forwards.Contains(fw)) next.Decls.Remove(fw.Name);   // dropped: shadowed or broken
            var mine = Declarations(comp, tree, scriptClass, evalId, file);
            foreach (var d in mine) next.Decls[d.Name] = d;
            foreach (var u in userRoot.Usings) { var t = u.ToString().Trim(); if (!next.Usings.Contains(t)) next.Usings.Add(t); }
            if (mine.Count > 0) next.Evals[evalId] = (name, EvalMetadata(pe, name));
            // forget earlier submissions nothing points at any more (their objects can go too)
            var live = new HashSet<int>(next.Decls.Values.Select(d => d.Eval));
            foreach (var k in next.Evals.Keys.ToList()) if (!live.Contains(k)) next.Evals.Remove(k);
            res["live"] = live.ToArray();
            res["declared"] = string.Join(", ", mine.Select(d => d.What));
            res["session"] = next;
            res["ok"] = true;
        }
        catch (Exception e)
        {
            res["ok"] = false;
            res["error"] = "compiler: " + e.GetType().Name + ": " + e.Message;
        }
        res["ms"] = sw.Elapsed.TotalMilliseconds;
        return res;
    }

    private static string? Quoted(Diagnostic d)
    {
        var mm = System.Text.RegularExpressions.Regex.Match(d.GetMessage(System.Globalization.CultureInfo.InvariantCulture), @"definition for '([^']+)'|named '([^']+)'|member called '([^']+)'|'([^']+)' is already");
        if (!mm.Success) return null;
        for (int i = 1; i < mm.Groups.Count; i++) if (mm.Groups[i].Success) return mm.Groups[i].Value.Split('.').Last();
        return null;
    }

    /// <summary>The compiled text: the user's usings, earlier evals' usings and type aliases, the prelude (access marker, the dbg
    /// view, one line per forward) mapped to "eval-prelude", then the user's code at its own lines and columns. Returns the text,
    /// the user-offset delta and prelude line → forward name.</summary>
    private static (string Text, int Delta, Dictionary<int, string> MemberLines) Assemble(string code, int usingsEnd, LinePosition restPos, string file,
        Session session, List<Decl> forwards, string? prelude)
    {
        var gen = new StringBuilder();
        var lines = new Dictionary<int, string>();
        if (usingsEnd > 0 && !code[..usingsEnd].EndsWith('\n')) gen.Append('\n');
        gen.Append("#line 1 \"").Append(file).Append("-prelude\"\n");
        int line = 0;   // 0-based line in the prelude mapping
        foreach (var u in session.Usings) { gen.Append(u).Append('\n'); line++; }
        foreach (var fw in forwards) if (fw.Using != null) { lines[line] = fw.Name; gen.Append(fw.Using).Append('\n'); line++; }
        var access = session.Access.Concat(forwards.Select(fw => session.Evals.TryGetValue(fw.Eval, out var e) ? e.Name : null).Where(n => n != null).Distinct()).ToList();
        foreach (var a in access) gen.Append("[global::System.Runtime.CompilerServices.IgnoresAccessChecksTo(\"").Append(a).Append("\")]");
        gen.Append(" sealed class __BdvAccess { }\n"); line++;
        if (prelude != null) { gen.Append(prelude).Append('\n'); line += prelude.Count(c => c == '\n') + 1; }
        foreach (var fw in forwards) if (fw.Member != null) { lines[line] = fw.Name; gen.Append(fw.Member).Append('\n'); line++; }
        gen.Append("#line ").Append(restPos.Line + 1).Append(" \"").Append(file).Append("\"\n");
        gen.Append(' ', restPos.Character);
        return (code[..usingsEnd] + gen + code[usingsEnd..], gen.Length, lines);
    }

    /// <summary>What a compiled snippet declares at the top level (its script class's own members), as forwards for later evals:
    /// variables → <c>ref</c> properties (assignable), properties → get/set, methods → calls, types → aliases.</summary>
    private static List<Decl> Declarations(CSharpCompilation comp, SyntaxTree tree, string scriptClass, int evalId, string file)
    {
        var list = new List<Decl>();
        var cls = comp.ScriptClass;
        if (cls == null) return list;
        string target = $"((global::{scriptClass})global::BdvEngine.Dev.EvalService.Instance({evalId}))";
        string stat = $"global::{scriptClass}";
        foreach (var s in cls.GetMembers())
        {
            if (s.IsImplicitlyDeclared || s.Name.StartsWith("<", StringComparison.Ordinal) || s.Name.StartsWith("__", StringComparison.Ordinal)) continue;
            // only what the user wrote (not the prelude's forwards and view)
            var loc = s.Locations.FirstOrDefault();
            if (loc == null || !loc.IsInSource || loc.GetMappedLineSpan().Path != file) continue;
            switch (s)
            {
                case IFieldSymbol fld when !fld.IsConst:
                {
                    string? t = Nameable(fld.Type);
                    string via = fld.IsStatic ? stat : target;
                    list.Add(new Decl(fld.Name, evalId, t != null
                        ? $"public ref {(fld.IsReadOnly ? "readonly " : "")}{t} {fld.Name} => ref {via}.{fld.Name};"
                        : $"public dynamic {fld.Name} => global::BdvEngine.Dev.EvalDynamic.Wrap({via}.{fld.Name});", null, $"{fld.Name}"));
                    break;
                }
                case IFieldSymbol cst:
                {
                    string? t = Nameable(cst.Type);
                    if (t != null) list.Add(new Decl(cst.Name, evalId, $"public {t} {cst.Name} => {stat}.{cst.Name};", null, cst.Name));
                    break;
                }
                case IPropertySymbol prop when !prop.IsIndexer:
                {
                    string? t = Nameable(prop.Type);
                    string via = prop.IsStatic ? stat : target;
                    if (t == null) { list.Add(new Decl(prop.Name, evalId, $"public dynamic {prop.Name} => global::BdvEngine.Dev.EvalDynamic.Wrap({via}.{prop.Name});", null, prop.Name)); break; }
                    if (prop.ReturnsByRef) { list.Add(new Decl(prop.Name, evalId, $"public ref {t} {prop.Name} => ref {via}.{prop.Name};", null, prop.Name)); break; }
                    var acc = (prop.GetMethod != null ? $"get => {via}.{prop.Name}; " : "") + (prop.SetMethod is { IsInitOnly: false } ? $"set => {via}.{prop.Name} = value; " : "");
                    list.Add(new Decl(prop.Name, evalId, $"public {t} {prop.Name} {{ {acc}}}", null, prop.Name));
                    break;
                }
                case IMethodSymbol meth when meth.MethodKind == MethodKind.Ordinary:
                {
                    // one forward per name: the overloads of the latest eval that declares it (a later name hides earlier ones)
                    var text = MethodForward(meth, meth.IsStatic ? stat : target);
                    if (text == null) continue;
                    var prev = list.FirstOrDefault(d => d.Name == meth.Name && d.Member != null);
                    if (prev != null) { list.Remove(prev); list.Add(prev with { Member = prev.Member + " " + text }); }
                    else list.Add(new Decl(meth.Name, evalId, text, null, meth.Name + "()"));
                    break;
                }
                case INamedTypeSymbol type when type.Arity == 0:
                    list.Add(new Decl(type.Name, evalId, null, $"using {type.Name} = global::{scriptClass}.{type.Name};", type.Name));
                    break;
            }
        }
        return list;
    }

    private static string? MethodForward(IMethodSymbol m, string via)
    {
        var ps = new List<string>();
        var args = new List<string>();
        foreach (var p in m.Parameters)
        {
            string? t = Nameable(p.Type);
            if (t == null) return null;
            string mod = p.RefKind switch { RefKind.Ref => "ref ", RefKind.Out => "out ", RefKind.In => "in ", _ => "" };
            string def = "";
            if (p.HasExplicitDefaultValue && p.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is ParameterSyntax { Default: { } dv }) def = " " + dv.ToString();
            ps.Add($"{(p.IsParams ? "params " : "")}{mod}{t} {p.Name}{def}");
            args.Add($"{mod}{p.Name}");
        }
        string? ret = m.ReturnsVoid ? "void" : Nameable(m.ReturnType);
        if (ret == null) return null;
        string tps = m.TypeParameters.Length > 0 ? "<" + string.Join(", ", m.TypeParameters.Select(t => t.Name)) + ">" : "";
        var where = new StringBuilder();
        foreach (var tp in m.TypeParameters)
        {
            var c = new List<string>();
            if (tp.HasUnmanagedTypeConstraint) c.Add("unmanaged");
            else if (tp.HasValueTypeConstraint) c.Add("struct");
            else if (tp.HasReferenceTypeConstraint) c.Add("class");
            else if (tp.HasNotNullConstraint) c.Add("notnull");
            foreach (var ct in tp.ConstraintTypes) { var n = Nameable(ct); if (n == null) return null; c.Add(n); }
            if (tp.HasConstructorConstraint && !tp.HasValueTypeConstraint && !tp.HasUnmanagedTypeConstraint) c.Add("new()");
            if (c.Count > 0) where.Append(" where ").Append(tp.Name).Append(" : ").Append(string.Join(", ", c));
        }
        string rf = m.ReturnsByRef ? "ref " : m.ReturnsByRefReadonly ? "ref readonly " : "";
        string call = $"{via}.{m.Name}{tps}({string.Join(", ", args)})";
        return $"public {(m.IsAsync ? "" : "")}{rf}{ret} {m.Name}{tps}({string.Join(", ", ps)}){where} => {(rf.Length > 0 ? "ref " : "")}{call};";
    }

    /// <summary>A type as C# source a later eval can compile (global::-qualified), or null (anonymous types and what contains them).</summary>
    private static string? Nameable(ITypeSymbol t)
    {
        if (t.IsAnonymousType || t is IErrorTypeSymbol || t is IPointerTypeSymbol or IFunctionPointerTypeSymbol) return null;
        if (t is INamedTypeSymbol nt && nt.TypeArguments.Any(a => Nameable(a) == null)) return null;
        if (t is IArrayTypeSymbol at && Nameable(at.ElementType) == null) return null;
        return t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
    }

    /// <summary>A compiled submission's metadata, publicized (its nested types and members are reachable from later evals).</summary>
    private static unsafe MetadataReference EvalMetadata(byte[] pe, string name)
    {
        using var per = new PEReader(ImmutableArray.Create(pe));
        var md = per.GetMetadata();
        var copy = GC.AllocateUninitializedArray<byte>(md.Length, pinned: true);
        md.GetContent().CopyTo(copy);
        fixed (byte* pc = copy) Publicize(pc, copy.Length);
        var mod = ModuleMetadata.CreateFromMetadata((IntPtr)Unsafe.AsPointer(ref copy[0]), copy.Length);
        Pins.Add(mod, copy);
        return AssemblyMetadata.Create(mod).GetReference(display: name);
    }

    // ═════════════════════════════════════════════════════════════════════
    //  session + references
    // ═════════════════════════════════════════════════════════════════════

    private static Session PrepareSession(Session? s, IDictionary<string, object?> req)
    {
        s = s?.Clone() ?? new Session();
        var asms = req.TryGetValue("assemblies", out var a) && a is Assembly[] aa ? aa : Array.Empty<Assembly>();
        var pub = req.TryGetValue("publicize", out var p) && p is string[] pp ? new HashSet<string>(pp, StringComparer.Ordinal) : new HashSet<string>();
        var usings = req.TryGetValue("usings", out var u) && u is string[] uu ? uu : Array.Empty<string>();
        bool fresh = s.Refs.Count == 0;
        if (fresh)
        {
            // the framework: the SDK's reference pack (what games compile against), or — when one of the run's assemblies was
            // compiled against the runtime's implementation assemblies (tsnet's pages reference System.Private.CoreLib) — those
            bool impl = asms.Any(x => { try { return x.GetReferencedAssemblies().Any(n => n.Name == "System.Private.CoreLib"); } catch { return false; } });
            s.Refs = new List<MetadataReference>(impl ? RuntimeRefs.Value : FrameworkRefs.Value);
            s.RefNames = new HashSet<string>(impl ? RuntimeNames.Value : FrameworkNames.Value, StringComparer.Ordinal);
        }
        List<MetadataReference>? added = null;
        var access = new List<string>(s.Access);
        foreach (var asm in asms)
        {
            var an = asm.GetName().Name;
            if (an == null || s.RefNames.Contains(an)) continue;   // already referenced (or part of the framework)
            if (!string.IsNullOrEmpty(asm.Location) && asm.Location.StartsWith(RuntimeEnvironment.GetRuntimeDirectory(), StringComparison.Ordinal)) continue;
            MetadataReference? r = null;
            try { r = ReferenceOf(asm, pub.Contains(an)); }
            catch (Exception e) { Console.Error.WriteLine($"[eval] cannot reference {an}: {e.Message}"); }
            if (r == null) continue;
            (added ??= new List<MetadataReference>(s.Refs)).Add(r);
            s.RefNames = new HashSet<string>(s.RefNames, StringComparer.Ordinal) { an };
            if (pub.Contains(an)) access.Add(an);
        }
        if (added != null) s.Refs = added;
        s.Access = access.ToArray();
        string key = string.Join(";", usings);
        if (fresh || key != s.UsingsKey)
        {
            // a script's usings: namespaces, and types as `using static` (Roslyn binds a type name in Usings as a static import)
            s.Options = BaseOptions.WithUsings(usings);
            s.UsingsKey = key;
        }
        return s;
    }

    private static MetadataReference? ReferenceOf(Assembly asm, bool publicize)
    {
        if (!publicize && !string.IsNullOrEmpty(asm.Location) && File.Exists(asm.Location))
        {
            var path = asm.Location;
            var stamp = File.GetLastWriteTimeUtc(path).Ticks;
            lock (FileRefs)
            {
                if (FileRefs.TryGetValue(path, out var c) && c.Stamp == stamp) return c.Ref;
                var r = MetadataReference.CreateFromFile(path);
                FileRefs[path] = (stamp, r);
                return r;
            }
        }
        return MetadataOf(asm, publicize);
    }

    private static readonly Dictionary<string, (long Stamp, MetadataReference Ref)> FileRefs = new(StringComparer.Ordinal);

    // ── in-memory assemblies (the live host loads the game and its engine copy from bytes): their metadata, copied ──
    // Cached by MVID: the same engine build is the same metadata across runs, so Roslyn's symbols for it (AssemblyMetadata keeps
    // them) are reused by the next run's first eval. A pinned copy of the metadata blob backs each ModuleMetadata; the
    // ConditionalWeakTable keeps the bytes alive exactly as long as the ModuleMetadata that reads them.
    private static readonly LinkedList<(Guid Mvid, bool Pub, MetadataReference Ref)> MetaCache = new();
    private static readonly ConditionalWeakTable<ModuleMetadata, byte[]> Pins = new();
    private const int MetaCacheSize = 8;

    private static unsafe MetadataReference? MetadataOf(Assembly asm, bool publicize)
    {
        if (!asm.TryGetRawMetadata(out byte* blob, out int len)) return null;
        var mvid = asm.ManifestModule.ModuleVersionId;
        lock (MetaCache)
        {
            for (var n = MetaCache.First; n != null; n = n.Next)
                if (n.Value.Mvid == mvid && n.Value.Pub == publicize) { MetaCache.Remove(n); MetaCache.AddFirst(n); return n.Value.Ref; }
            var copy = GC.AllocateUninitializedArray<byte>(len, pinned: true);
            new ReadOnlySpan<byte>(blob, len).CopyTo(copy);
            fixed (byte* pc = copy) if (publicize) Publicize(pc, len);
            var mod = ModuleMetadata.CreateFromMetadata((IntPtr)Unsafe.AsPointer(ref copy[0]), len);
            Pins.Add(mod, copy);
            var r = AssemblyMetadata.Create(mod).GetReference(display: asm.GetName().Name + (publicize ? " (publicized)" : ""));
            MetaCache.AddFirst((mvid, publicize, r));
            while (MetaCache.Count > MetaCacheSize) MetaCache.RemoveLast();
            return r;
        }
    }

    /// <summary>Make every type, method and field of a metadata blob public, in place (compile-time view only: the runtime still
    /// sees the real assembly; <c>IgnoresAccessChecksTo</c> makes it allow the access). Leaves alone: <c>&lt;Module&gt;</c>,
    /// explicit interface implementations (their names contain a dot) and the backing fields of field-like events (same name as
    /// the event: a public field would make the event ambiguous).</summary>
    private static unsafe void Publicize(byte* p, int len)
    {
        var md = new MetadataReader(p, len);
        int tOff = md.GetTableMetadataOffset(TableIndex.TypeDef), tSize = md.GetTableRowSize(TableIndex.TypeDef);
        int fOff = md.GetTableMetadataOffset(TableIndex.Field), fSize = md.GetTableRowSize(TableIndex.Field);
        int mOff = md.GetTableMetadataOffset(TableIndex.MethodDef), mSize = md.GetTableRowSize(TableIndex.MethodDef);
        var eventNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var th in md.TypeDefinitions)
        {
            int row = MetadataTokens.GetRowNumber(th);
            var td = md.GetTypeDefinition(th);
            if (row > 1)
            {
                uint* flags = (uint*)(p + tOff + (row - 1) * tSize);
                uint vis = *flags & 7u;
                if (vis == 0) *flags = (*flags & ~7u) | 1u;          // NotPublic → Public
                else if (vis >= 3) *flags = (*flags & ~7u) | 2u;     // Nested* → NestedPublic
            }
            eventNames.Clear();
            foreach (var eh in td.GetEvents()) eventNames.Add(md.GetString(md.GetEventDefinition(eh).Name));
            foreach (var fh in td.GetFields())
            {
                if (eventNames.Count > 0 && eventNames.Contains(md.GetString(md.GetFieldDefinition(fh).Name))) continue;
                ushort* ff = (ushort*)(p + fOff + (MetadataTokens.GetRowNumber(fh) - 1) * fSize);
                if ((*ff & 7) != 0) *ff = (ushort)((*ff & ~7) | 6);   // → Public
            }
            foreach (var mh in td.GetMethods())
            {
                var name = md.GetString(md.GetMethodDefinition(mh).Name);
                if (name.IndexOf('.') > 0) continue;   // explicit interface implementation (I.M); .ctor / .cctor start with the dot
                ushort* mf = (ushort*)(p + mOff + (MetadataTokens.GetRowNumber(mh) - 1) * mSize + 6);   // RVA (4), ImplFlags (2), Flags
                if ((*mf & 7) != 0) *mf = (ushort)((*mf & ~7) | 6);
            }
        }
    }

    /// <summary>The <c>IgnoresAccessChecksTo</c> attributes on the marker class <c>__BdvAccess</c> → onto the assembly (a script
    /// may not declare assembly attributes): their CustomAttribute rows get Parent = Assembly(1), and the table is re-sorted by
    /// Parent as ECMA-335 requires (nothing points at CustomAttribute rows, so reordering them is safe).</summary>
    private static unsafe void MoveAccessAttributesToAssembly(byte[] pe)
    {
        using var per = new PEReader(ImmutableArray.Create(pe));
        var md = per.GetMetadataReader();
        int mdStart = per.PEHeaders.MetadataStartOffset;
        int tOff = md.GetTableMetadataOffset(TableIndex.CustomAttribute), rs = md.GetTableRowSize(TableIndex.CustomAttribute);
        int n = md.GetTableRowCount(TableIndex.CustomAttribute);
        TableIndex[] hasCa =
        {
            TableIndex.MethodDef, TableIndex.Field, TableIndex.TypeRef, TableIndex.TypeDef, TableIndex.Param, TableIndex.InterfaceImpl,
            TableIndex.MemberRef, TableIndex.Module, TableIndex.DeclSecurity, TableIndex.Property, TableIndex.Event, TableIndex.StandAloneSig,
            TableIndex.ModuleRef, TableIndex.TypeSpec, TableIndex.Assembly, TableIndex.AssemblyRef, TableIndex.File, TableIndex.ExportedType,
            TableIndex.ManifestResource, TableIndex.GenericParam, TableIndex.GenericParamConstraint, TableIndex.MethodSpec,
        };
        int parentSize = hasCa.Max(t => md.GetTableRowCount(t)) < (1 << 11) ? 2 : 4;   // 5 tag bits
        const uint AssemblyParent = (1u << 5) | 14u;   // HasCustomAttribute: Assembly tag 14, row 1
        int moved = 0;
        fixed (byte* basePtr = pe)
        {
            byte* table = basePtr + mdStart + tOff;
            foreach (var h in md.CustomAttributes)
            {
                var ca = md.GetCustomAttribute(h);
                if (ca.Parent.Kind != HandleKind.TypeDefinition) continue;
                if (md.GetString(md.GetTypeDefinition((TypeDefinitionHandle)ca.Parent).Name) != "__BdvAccess") continue;
                byte* row = table + (MetadataTokens.GetRowNumber(h) - 1) * rs;
                if (parentSize == 2) *(ushort*)row = (ushort)AssemblyParent; else *(uint*)row = AssemblyParent;
                moved++;
            }
            if (moved == 0) return;
            var rows = new (uint Key, int Index, byte[] Data)[n];
            for (int i = 0; i < n; i++)
            {
                byte* row = table + i * rs;
                rows[i] = (parentSize == 2 ? *(ushort*)row : *(uint*)row, i, new ReadOnlySpan<byte>(row, rs).ToArray());
            }
            Array.Sort(rows, (a, b) => a.Key != b.Key ? a.Key.CompareTo(b.Key) : a.Index.CompareTo(b.Index));
            for (int i = 0; i < n; i++) rows[i].Data.CopyTo(new Span<byte>(table + i * rs, rs));
        }
    }

    // ── framework references: the SDK's reference pack for the running major version (what the game compiled against) ──
    private static string? RefPackDir()
    {
        var root = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        var packs = Path.Combine(root, "packs", "Microsoft.NETCore.App.Ref");
        if (!Directory.Exists(packs)) return null;
        int major = Environment.Version.Major;
        var best = Directory.GetDirectories(packs)
            .Select(d => (d, v: Version.TryParse(Path.GetFileName(d).Split('-')[0], out var ver) ? ver : null))
            .Where(x => x.v != null && x.v.Major == major).OrderByDescending(x => x.v).FirstOrDefault();
        return best.d;
    }

    private static readonly Lazy<string[]> FrameworkFiles = new(() =>
    {
        var pack = RefPackDir();
        var dir = pack != null ? Path.Combine(pack, "ref", $"net{Environment.Version.Major}.0") : null;
        if (dir == null || !Directory.Exists(dir)) dir = RuntimeEnvironment.GetRuntimeDirectory();
        return Directory.GetFiles(dir, "*.dll");
    });
    private static readonly Lazy<List<MetadataReference>> FrameworkRefs = new(() =>
        FrameworkFiles.Value.Select(f => (MetadataReference)MetadataReference.CreateFromFile(f)).ToList());
    private static readonly Lazy<string[]> FrameworkNames = new(() => FrameworkFiles.Value.Select(Path.GetFileNameWithoutExtension).ToArray()!);

    // ── the runtime's implementation assemblies (for runs whose code was compiled against them) ──
    private static readonly Lazy<string[]> RuntimeFiles = new(() => Directory.GetFiles(RuntimeEnvironment.GetRuntimeDirectory(), "*.dll").Where(IsManaged).ToArray());
    private static readonly Lazy<List<MetadataReference>> RuntimeRefs = new(() =>
        RuntimeFiles.Value.Select(f => (MetadataReference)MetadataReference.CreateFromFile(f)).ToList());
    private static readonly Lazy<string[]> RuntimeNames = new(() => RuntimeFiles.Value.Select(Path.GetFileNameWithoutExtension).ToArray()!);
    private static bool IsManaged(string file)
    {
        try { using var fs = File.OpenRead(file); using var pe = new PEReader(fs); return pe.HasMetadata; }
        catch { return false; }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  analysis
    // ═════════════════════════════════════════════════════════════════════

    /// <summary><c>throw new X()</c> / <c>return</c>-less statements typed without the final semicolon: the parser's only error
    /// is "; expected" at the very end.</summary>
    private static bool EndsWithMissingSemicolon(SyntaxTree tree, string code)
    {
        int end = code.TrimEnd().Length;
        var errs = tree.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        return errs.Count > 0 && errs.All(d => d.Id == "CS1002" && d.Location.SourceSpan.Start >= end);
    }

    /// <summary>Does the submission end with an expression (no semicolon) that has a value? And its static type.</summary>
    private static (bool, string?) LastExpression(CSharpCompilation comp, SyntaxTree tree)
    {
        var root = (CompilationUnitSyntax)tree.GetRoot();
        if (root.Members.LastOrDefault() is not GlobalStatementSyntax { Statement: ExpressionStatementSyntax es } || !es.SemicolonToken.IsMissing)
            return (false, null);
        var t = comp.GetSemanticModel(tree).GetTypeInfo(es.Expression).Type;
        if (t == null || t.SpecialType == SpecialType.System_Void) return (false, null);
        return (true, t.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat));
    }

    private static string DiagnosticsJson(IEnumerable<Diagnostic> diags, string file)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartArray();
            foreach (var d in diags.OrderByDescending(d => d.Severity).Take(40))
            {
                var span = d.Location.GetMappedLineSpan();
                string path = span.Path ?? "";
                bool prelude = path.EndsWith("-prelude", StringComparison.Ordinal);
                // the generated view class is `dbg` to the user
                string msg = d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Replace("__DbgView", "dbg");
                w.WriteStartObject();
                w.WriteString("severity", d.Severity == DiagnosticSeverity.Error ? "error" : "warning");
                w.WriteString("id", d.Id);
                w.WriteString("message", msg);
                if (d.Location.IsInSource)
                {
                    w.WriteNumber("line", span.StartLinePosition.Line + 1);
                    w.WriteNumber("col", span.StartLinePosition.Character + 1);
                    w.WriteNumber("endLine", span.EndLinePosition.Line + 1);
                    w.WriteNumber("endCol", span.EndLinePosition.Character + 1);
                    if (prelude) w.WriteString("in", "the generated prelude (dbg view / usings)");
                }
                w.WriteString("text", d.Location.IsInSource
                    ? $"{(prelude ? "prelude" : "<" + file + ">")}({span.StartLinePosition.Line + 1},{span.StartLinePosition.Character + 1}): {(d.Severity == DiagnosticSeverity.Error ? "error" : "warning")} {d.Id}: {msg}"
                    : $"{(d.Severity == DiagnosticSeverity.Error ? "error" : "warning")} {d.Id}: {msg}");
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static bool HasLoops(SyntaxTree tree)
        => tree.GetRoot().DescendantNodes().Any(n => n is WhileStatementSyntax or DoStatementSyntax or ForStatementSyntax or ForEachStatementSyntax or ForEachVariableStatementSyntax);

    /// <summary>A guard call at the top of every loop body of the snippet: <c>while (true) { }</c> throws once the eval's timeout
    /// passes instead of hanging the main thread (and the host) forever. Same lines as written (stack traces stay right).</summary>
    private sealed class LoopGuard : CSharpSyntaxRewriter
    {
        private readonly StatementSyntax _guard;
        public LoopGuard(string guard) => _guard = SyntaxFactory.ParseStatement(guard + " ");
        private StatementSyntax Wrap(StatementSyntax body)
            => body is BlockSyntax b ? b.WithStatements(b.Statements.Insert(0, _guard)) : SyntaxFactory.Block(_guard, body).WithTriviaFrom(body);
        public override SyntaxNode? VisitWhileStatement(WhileStatementSyntax node) { var n = (WhileStatementSyntax)base.VisitWhileStatement(node)!; return n.WithStatement(Wrap(n.Statement)); }
        public override SyntaxNode? VisitDoStatement(DoStatementSyntax node) { var n = (DoStatementSyntax)base.VisitDoStatement(node)!; return n.WithStatement(Wrap(n.Statement)); }
        public override SyntaxNode? VisitForStatement(ForStatementSyntax node) { var n = (ForStatementSyntax)base.VisitForStatement(node)!; return n.WithStatement(Wrap(n.Statement)); }
        public override SyntaxNode? VisitForEachStatement(ForEachStatementSyntax node) { var n = (ForEachStatementSyntax)base.VisitForEachStatement(node)!; return n.WithStatement(Wrap(n.Statement)); }
        public override SyntaxNode? VisitForEachVariableStatement(ForEachVariableStatementSyntax node) { var n = (ForEachVariableStatementSyntax)base.VisitForEachVariableStatement(node)!; return n.WithStatement(Wrap(n.Statement)); }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  completions
    // ═════════════════════════════════════════════════════════════════════

    private static void Complete(Dictionary<string, object?> res, CSharpCompilation comp, SyntaxTree tree, int pos, int delta)
    {
        var model = comp.GetSemanticModel(tree);
        var root = tree.GetRoot();
        string prefix = "";
        int replaceStart = pos;
        ExpressionSyntax? left = null;
        var tok = pos > 0 ? root.FindToken(pos - 1) : default;
        if (tok.IsKind(SyntaxKind.IdentifierToken) && tok.Span.End == pos)
        {
            prefix = tok.ValueText;
            replaceStart = tok.SpanStart;
            if (tok.Parent is SimpleNameSyntax sn && sn.Parent is MemberAccessExpressionSyntax ma && ma.Name == sn) left = ma.Expression;
            else if (tok.Parent is SimpleNameSyntax sn2 && sn2.Parent is QualifiedNameSyntax qn && qn.Right == sn2) left = qn.Left;
            else if (tok.Parent is SimpleNameSyntax sn3 && sn3.Parent is MemberBindingExpressionSyntax mb && mb.Parent?.Parent is ConditionalAccessExpressionSyntax cae) left = cae.Expression;
        }
        else if (tok.IsKind(SyntaxKind.DotToken) && tok.Span.End == pos)
        {
            if (tok.Parent is MemberAccessExpressionSyntax ma) left = ma.Expression;
            else if (tok.Parent is QualifiedNameSyntax qn) left = qn.Left;
        }

        ImmutableArray<ISymbol> syms;
        string? container = null;
        if (left != null)
        {
            var si = model.GetSymbolInfo(left).Symbol;
            if (si is INamespaceSymbol nsym)
            {
                syms = model.LookupNamespacesAndTypes(pos, nsym);
                container = nsym.ToDisplayString();
            }
            else if (si is ITypeSymbol tsym)   // a type name: its static members and nested types
            {
                syms = model.LookupStaticMembers(pos, tsym);
                container = tsym.ToDisplayString();
            }
            else if (model.GetTypeInfo(left).Type is { TypeKind: not TypeKind.Error } t)   // an instance: its instance members + extensions
            {
                syms = model.LookupSymbols(pos, t, includeReducedExtensionMethods: true).Where(s => !s.IsStatic || s is IMethodSymbol { MethodKind: MethodKind.ReducedExtension }).ToImmutableArray();
                container = t.ToDisplayString();
            }
            else syms = ImmutableArray<ISymbol>.Empty;
        }
        else syms = model.LookupSymbols(pos);

        var items = syms
            .Where(s => s.CanBeReferencedByName || s is IMethodSymbol { MethodKind: MethodKind.Ordinary or MethodKind.ReducedExtension })
            .Where(s => !s.Name.StartsWith("__", StringComparison.Ordinal) && !s.Name.Contains('<') && s.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Where(s => !s.IsImplicitlyDeclared || s is IMethodSymbol { MethodKind: MethodKind.ReducedExtension })
            .GroupBy(s => s.Name)
            .Select(g => (Name: g.Key, First: g.First(), Count: g.Count()))
            .OrderBy(x => x.Name.StartsWith(prefix, StringComparison.Ordinal) ? 0 : 1)
            .ThenBy(x => KindRank(x.First))
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .Take(150).ToList();
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartArray();
            foreach (var (n, s, count) in items)
            {
                w.WriteStartObject();
                w.WriteString("label", n);
                w.WriteString("kind", KindName(s));
                w.WriteString("detail", s.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat).Replace("__DbgView.", "dbg.") + (count > 1 ? $" (+{count - 1} overload{(count > 2 ? "s" : "")})" : ""));
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }
        res["items"] = Encoding.UTF8.GetString(ms.ToArray());
        res["prefix"] = prefix;
        res["replaceStart"] = Math.Max(0, replaceStart - delta);
        res["container"] = container;
    }

    private static int KindRank(ISymbol s) => s switch
    {
        ILocalSymbol or IParameterSymbol => 0,
        IFieldSymbol or IPropertySymbol => 1,
        IMethodSymbol => 2,
        IEventSymbol => 3,
        ITypeSymbol => 4,
        _ => 5,
    };

    private static string KindName(ISymbol s) => s switch
    {
        ILocalSymbol => "local",
        IParameterSymbol => "parameter",
        IFieldSymbol f => f.IsConst ? "constant" : "field",
        IPropertySymbol => "property",
        IMethodSymbol => "method",
        IEventSymbol => "event",
        INamedTypeSymbol t => t.TypeKind switch { TypeKind.Interface => "interface", TypeKind.Enum => "enum", TypeKind.Struct => "struct", TypeKind.Delegate => "delegate", _ => "class" },
        INamespaceSymbol => "namespace",
        _ => s.Kind.ToString().ToLowerInvariant(),
    };
}
