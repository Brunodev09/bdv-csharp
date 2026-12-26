namespace BdvEngine.Editor;

// [editor-save] Inspector write-back: trace an edited value to the one literal in the code that sets it, and the rewrite of that
// literal (same notation, formatting and comments kept). docs/EDITOR.md "Saving inspector edits".
internal static partial class CodeServiceSource
{
    public const string TraceText = """"
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

// trace {frames:[{file,line,method}], owner, member, aliases[], kind, old, new, declaringType?, field?}
//   frames   the creation call stack of the object that owns the member (innermost first)
//   member   the member path relative to that object ("ColorLinear", "Intensity", "Transform.Position")
//   kind     float | double | int | long | bool | string | enum | vector2 | vector3 | vector4 | color
//   old/new  the game's value and the edited one (color: {srgb:[r,g,b,a], linear:[r,g,b,a]})
// → {found, file, line, col, start, length, oldText, newText, how, steps[], constant?, uses?} or {found:false, why, steps[]}
internal sealed partial class CodeWorkspace
{
    private sealed record Frame(string File, int Line, string Method);

    private sealed class TraceReq
    {
        public List<Frame> Frames = new();
        public string Owner = "";
        public string[] Parts = Array.Empty<string>();
        public HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase);
        public string Kind = "";
        public JsonNode? Old, New;
        public List<string> Steps = new();
    }

    private sealed record Edit(SyntaxTree Tree, TextSpan Span, string NewText, string How);

    public JsonObject Trace(JsonObject r)
    {
        var q = new TraceReq
        {
            Owner = BdvCodeService.S(r, "owner") ?? "",
            Kind = BdvCodeService.S(r, "kind") ?? "",
            Old = r["old"]?.DeepClone(), New = r["new"]?.DeepClone(),
        };
        var member = BdvCodeService.S(r, "member") ?? throw new ArgumentException("member is required");
        q.Parts = member.Split('.', StringSplitOptions.RemoveEmptyEntries);
        q.Names.Add(q.Parts[^1]);
        foreach (var a in (r["aliases"] as JsonArray ?? new JsonArray())) if (a?.ToString() is { Length: > 0 } s) q.Names.Add(s);
        foreach (var f in (r["frames"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            if (f["file"]?.ToString() is { Length: > 0 } file && f["line"] is JsonValue lv && lv.TryGetValue<int>(out var line))
                q.Frames.Add(new Frame(Path.GetFullPath(file), line, f["method"]?.ToString() ?? ""));
        Edit? edit = null;
        string? why = null;
        try { edit = TraceFrames(q, out why); }
        catch (Exception e) { why = "the trace failed: " + e.Message; }
        if (edit == null && BdvCodeService.S(r, "declaringType") is { } dt && BdvCodeService.S(r, "field") is { } fld)
            edit = TraceDeclaration(q, dt, fld, ref why);
        if (edit == null) return new JsonObject { ["found"] = false, ["why"] = why ?? "no line of code sets it", ["steps"] = Steps(q) };
        var text = edit.Tree.GetText();
        var lp = text.Lines.GetLinePosition(edit.Span.Start);
        return new JsonObject
        {
            ["found"] = true, ["file"] = edit.Tree.FilePath, ["line"] = lp.Line + 1, ["col"] = lp.Character + 1,
            ["start"] = edit.Span.Start, ["length"] = edit.Span.Length, ["oldText"] = text.ToString(edit.Span), ["newText"] = edit.NewText,
            ["how"] = edit.How, ["steps"] = Steps(q), ["overlay"] = _overlay.ContainsKey(edit.Tree.FilePath),
            ["lineText"] = text.Lines[lp.Line].ToString(),
        };
    }

    private static JsonArray Steps(TraceReq q) => new JsonArray(q.Steps.Select(s => (JsonNode)s).ToArray());

    private string Where(SyntaxNode n)
    {
        var lp = n.GetLocation().GetLineSpan();
        return $"{Rel(lp.Path)}:{lp.StartLinePosition.Line + 1}";
    }

    private string Rel(string file)
    {
        var root = ProjectDir.TrimEnd('/') + "/";
        if (file.StartsWith(root, StringComparison.Ordinal)) return file[root.Length..];
        // the engine and its plugins (src/BdvEngine.WebCompat/Three/… was src/BdvEngine/Three/… before the 2026-12-14
        // split)
        foreach (var folder in new[] { "/src/BdvEngine/", "/src/BdvEngine.WebCompat/", "/src/BdvEngine.Editor/" })
        {
            int e = file.IndexOf(folder, StringComparison.Ordinal);
            if (e >= 0) return "BdvEngine/" + file[(e + folder.Length)..];
        }
        return Path.GetFileName(file);
    }

    // ═════════════════════════════════════════════════════════════════════
    //  frames → the write
    // ═════════════════════════════════════════════════════════════════════

    private Edit? TraceFrames(TraceReq q, out string? why)
    {
        why = null;
        if (q.Frames.Count == 0) { why = "no creation site was recorded for it"; return null; }
        for (int fi = 0; fi < q.Frames.Count && fi < 6; fi++)
        {
            var f = q.Frames[fi];
            if (TreeOf(f.File) is not { } t) { why = $"{Rel(f.File)} is not part of the project's index"; return null; }
            var text = t.Tree.GetText();
            if (f.Line < 1 || f.Line > text.Lines.Count) { why = $"{Rel(f.File)}:{f.Line} is past the end of the file (edited since?)"; return null; }
            var lineSpan = text.Lines[f.Line - 1].Span;
            var model = t.Comp.GetSemanticModel(t.Tree);
            var root = t.Tree.GetRoot();
            var holders = fi == 0 ? CreationsOnLine(root, model, lineSpan, q.Owner) : CallsOnLine(root, model, lineSpan, q.Frames[fi - 1].Method, q.Owner);
            if (holders.Count == 0 && fi == 0) holders = CreationsInStatement(root, model, lineSpan, q.Owner);
            if (holders.Count == 0 && fi == 0) holders = FactoriesOnLine(root, model, lineSpan, q);
            if (holders.Count == 0)
            {
                why = fi == 0 ? $"no {q.Owner} is made on {Rel(f.File)}:{f.Line}" : $"{Rel(f.File)}:{f.Line} does not call {q.Frames[fi - 1].Method} where the object comes back";
                return null;
            }
            var found = new List<(ExpressionSyntax Value, string How)>();
            bool returned = false;
            foreach (var h in holders)
            {
                var w = FindWrite(h, model, q, out var ret, out var amb);
                if (amb != null) { why = amb; return null; }
                returned |= ret;
                if (w != null) found.Add(w.Value);
            }
            if (found.Count > 1 && found.Select(x => x.Value.Span).Distinct().Count() > 1)
            {
                why = $"{Rel(f.File)}:{f.Line} builds several of them, each set differently";
                return null;
            }
            if (found.Count == 0)
            {
                q.Steps.Add($"{Rel(f.File)}:{f.Line} ({f.Method}) makes it without setting {string.Join('.', q.Parts)}");
                if (returned) continue;   // handed back to the caller: maybe the caller sets it
                if (holders.Count == 1 && AddPlacement(holders[0], q) is { } added)
                {
                    q.Steps.Add($"{added.How} at {Rel(f.File)}:{f.Line}");
                    return added;
                }
                why = $"{string.Join('.', q.Parts)} is not set where the {q.Owner} is made ({Rel(f.File)}:{f.Line}): it keeps its default or is set elsewhere at run time";
                return null;
            }
            q.Steps.Add($"{found[0].How} at {Where(found[0].Value)}");
            return ResolveValue(found[0].Value, model, q, fi, out why);
        }
        why ??= "the call stack ends before anything sets it";
        return null;
    }

    private static bool IsOwner(ITypeSymbol? t, string owner)
    {
        for (var x = t; x != null; x = x.BaseType)
            if (x.Name == owner || x.ToDisplayString() == owner) return true;
        return false;
    }

    /// <summary>Expressions on the line that create (or return) the owner object.</summary>
    private static List<ExpressionSyntax> CreationsOnLine(SyntaxNode root, SemanticModel model, TextSpan line, string owner)
    {
        var list = new List<ExpressionSyntax>();
        foreach (var n in root.DescendantNodes(line).OfType<ExpressionSyntax>())
        {
            if (!line.Contains(n.SpanStart)) continue;
            if (n is BaseObjectCreationExpressionSyntax oc && IsOwner(model.GetTypeInfo(oc).Type, owner)) list.Add(oc);
        }
        if (list.Count > 0) return list;
        // a factory call: Materials.New(…) — the innermost invocation that returns the owner type
        foreach (var inv in root.DescendantNodes(line).OfType<InvocationExpressionSyntax>())
        {
            if (!line.Contains(inv.SpanStart)) continue;
            if (model.GetSymbolInfo(inv).Symbol is IMethodSymbol m && IsOwner(m.ReturnType, owner) && !(inv.Expression is MemberAccessExpressionSyntax ma && model.GetTypeInfo(ma.Expression).Type is { } rt && IsOwner(rt, owner)))
                list.Add(inv);
        }
        return list;
    }

    /// <summary>Calls on the line to the inner frame's method (whose result is the owner object).</summary>
    private static List<ExpressionSyntax> CallsOnLine(SyntaxNode root, SemanticModel model, TextSpan line, string innerMethod, string owner)
    {
        var name = innerMethod.Replace(" λ", "").Trim();
        if (name.StartsWith("new ", StringComparison.Ordinal)) name = name[4..];
        name = name[(name.LastIndexOf('.') + 1)..];
        var list = new List<ExpressionSyntax>();
        foreach (var n in root.DescendantNodes(line).OfType<ExpressionSyntax>())
        {
            if (!line.Contains(n.SpanStart)) continue;
            if (n is InvocationExpressionSyntax inv && model.GetSymbolInfo(inv).Symbol is IMethodSymbol m && (m.Name == name || m.ReducedFrom?.Name == name) && IsOwner(m.ReturnType, owner)) list.Add(inv);
            else if (n is BaseObjectCreationExpressionSyntax oc && model.GetTypeInfo(oc).Type?.Name == name && IsOwner(model.GetTypeInfo(oc).Type, owner)) list.Add(oc);
        }
        return list;
    }

    /// <summary>The expression that sets the member on the object <paramref name="h"/> evaluates to: a constructor argument,
    /// an object-initializer assignment, a fluent call on it (<c>.WithColor(…)</c>), or a later statement on the variable it
    /// went into (<c>m.Color = …</c>, <c>o.Transform.Position = …</c>). The last one in execution order wins.</summary>
    private (ExpressionSyntax Value, string How)? FindWrite(ExpressionSyntax h, SemanticModel model, TraceReq q, out bool returned, out string? ambiguous)
    {
        returned = false; ambiguous = null;
        (ExpressionSyntax, string)? best = null;
        var leaf = q.Parts[^1];
        bool single = q.Parts.Length == 1;

        // constructor arguments and the object initializer
        if (h is BaseObjectCreationExpressionSyntax oc)
        {
            if (single && model.GetSymbolInfo(oc).Symbol is IMethodSymbol ctor && ArgFor(oc.ArgumentList, ctor, q.Names) is { } a) best = (a, $"constructor argument '{a}'");
            if (oc.Initializer != null)
                foreach (var e in oc.Initializer.Expressions)
                    if (e is AssignmentExpressionSyntax asg && asg.Left is IdentifierNameSyntax id)
                    {
                        if (single && q.Names.Contains(id.Identifier.ValueText)) best = (asg.Right, $"object initializer {id.Identifier.ValueText} = …");
                        else if (!single && id.Identifier.ValueText == q.Parts[0] && asg.Right is InitializerExpressionSyntax nested)
                            foreach (var ne in nested.Expressions)
                                if (ne is AssignmentExpressionSyntax na && na.Left is IdentifierNameSyntax nid && q.Parts.Length == 2 && q.Names.Contains(nid.Identifier.ValueText))
                                    best = (na.Right, $"object initializer {q.Parts[0]} = {{ {nid.Identifier.ValueText} = … }}");
                    }
        }
        // a factory's own argument named like the member: Materials.New("rock", new Color(110, 90, 70)) → Color
        if (h is InvocationExpressionSyntax hinv && single && model.GetSymbolInfo(hinv).Symbol is IMethodSymbol fm && ArgFor(hinv.ArgumentList, fm, q.Names) is { } fa)
            best = (fa, $"argument '{fm.Parameters.First(x => q.Names.Contains(x.Name)).Name}' of {fm.Name}(…)");
        // the fluent chain on it
        ExpressionSyntax cur = h;
        while (cur.Parent is MemberAccessExpressionSyntax ma && ma.Expression == cur && ma.Parent is InvocationExpressionSyntax inv)
        {
            if (IsPlacement(inv, model, q)) best = (inv, $"fluent .{PlacementName(q)}(…)");
            if (model.GetSymbolInfo(inv).Symbol is IMethodSymbol m && IsOwner(m.ReturnType, q.Owner) && single)
            {
                var mn = m.Name;
                if ((q.Names.Contains(mn) || mn.Equals("With" + leaf, StringComparison.OrdinalIgnoreCase) || mn.Equals("Set" + leaf, StringComparison.OrdinalIgnoreCase)) && inv.ArgumentList.Arguments.Count > 0)
                    best = (inv.ArgumentList.Arguments[0].Expression, $"fluent .{mn}(…)");
                else if (ArgFor(inv.ArgumentList, m, q.Names) is { } a) best = (a, $"fluent .{mn}(…, {leaf}: …)");
            }
            cur = inv;
        }
        // where the object goes: a variable, a field, a property — later statements on it
        var top = cur;
        while (top.Parent is ParenthesizedExpressionSyntax or CastExpressionSyntax) top = (ExpressionSyntax)top.Parent;
        ISymbol? holder = null; string? receiver = null;
        switch (top.Parent)
        {
            case EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax vd }: holder = model.GetDeclaredSymbol(vd); break;
            case AssignmentExpressionSyntax asg when asg.Right == top:
                holder = model.GetSymbolInfo(asg.Left).Symbol;
                if (asg.Left is MemberAccessExpressionSyntax lm) receiver = lm.Expression.ToString();
                break;
            case ReturnStatementSyntax or ArrowExpressionClauseSyntax: returned = true; break;
        }
        if (holder != null)
        {
            var body = BodyOf(top);
            if (body != null)
            {
                foreach (var node in body.DescendantNodes())
                {
                    if (node.SpanStart <= top.Span.End)
                        continue;

                    ExpressionSyntax? value = null;
                    string how = "";

                    if (node is AssignmentExpressionSyntax assignment
                        && assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                        && Chain(assignment.Left, model, holder, receiver) is { } assignedNames
                        && Same(assignedNames, q))
                    {
                        value = assignment.Right;
                        how = $"{assignment.Left} = …";
                    }
                    else if (single
                        && node is InvocationExpressionSyntax invocation
                        && invocation.Expression is MemberAccessExpressionSyntax memberAccess
                        && Chain(memberAccess.Expression, model, holder, receiver) is { Count: 0 }
                        && invocation.ArgumentList.Arguments.Count > 0)
                    {
                        var methodName = memberAccess.Name.Identifier.ValueText;
                        bool matchesSetter = q.Names.Contains(methodName)
                            || methodName.Equals("With" + leaf, StringComparison.OrdinalIgnoreCase)
                            || methodName.Equals("Set" + leaf, StringComparison.OrdinalIgnoreCase);
                        if (matchesSetter)
                        {
                            value = invocation.ArgumentList.Arguments[0].Expression;
                            how = $"{memberAccess}(…)";
                        }
                    }
                    else if (node is InvocationExpressionSyntax placing
                        && IsPlacement(placing, model, q)
                        && Chain(ChainStart(placing, model), model, holder, receiver) is { Count: 0 })
                    {
                        value = placing;
                        how = $"{Short(placing.Expression)}(…)";
                    }
                    else if (node is ReturnStatementSyntax returnStmt
                        && returnStmt.Expression != null
                        && model.GetSymbolInfo(returnStmt.Expression).Symbol is { } returnSymbol
                        && SymbolEqualityComparer.Default.Equals(returnSymbol, holder))
                    {
                        returned = true;
                    }

                    if (value == null)
                        continue;

                    if (Conditional(node, top, body) is { } condition)
                    {
                        ambiguous = $"{string.Join('.', q.Parts)} is set under a condition at {Where(node)} ({condition}): which value the game uses depends on the run";
                        return null;
                    }

                    best = (value, how);
                }
            }
        }
        return best;
    }

    private static bool Same(List<string> names, TraceReq request)
    {
        if (names.Count != request.Parts.Length)
            return false;
        for (int i = 0; i < names.Count - 1; i++)
        {
            if (!string.Equals(names[i], request.Parts[i], StringComparison.Ordinal))
                return false;
        }
        return request.Names.Contains(names[^1]);
    }

    /// <summary>For <c>holder.A.B</c>: ["A","B"] when the root is the holder (same symbol, same receiver text); else null.</summary>
    private static List<string>? Chain(ExpressionSyntax expression, SemanticModel model, ISymbol holder, string? receiver)
    {
        var names = new List<string>();
        var current = expression;
        while (true)
        {
            if (current is MemberAccessExpressionSyntax memberAccess)
            {
                var symbol = model.GetSymbolInfo(memberAccess).Symbol;
                bool matchesHolder = symbol != null
                    && SymbolEqualityComparer.Default.Equals(symbol, holder)
                    && (receiver == null || memberAccess.Expression.ToString() == receiver);
                if (matchesHolder)
                {
                    names.Reverse();
                    return names;
                }
                names.Add(memberAccess.Name.Identifier.ValueText);
                current = memberAccess.Expression;
                continue;
            }
            if (current is IdentifierNameSyntax identifier)
            {
                if (receiver != null)
                    return null;
                var symbol = model.GetSymbolInfo(identifier).Symbol;
                if (symbol != null && SymbolEqualityComparer.Default.Equals(symbol, holder))
                {
                    names.Reverse();
                    return names;
                }
                return null;
            }
            if (current is ParenthesizedExpressionSyntax parenthesized)
            {
                current = parenthesized.Expression;
                continue;
            }
            return null;
        }
    }

    private static SyntaxNode? BodyOf(SyntaxNode n)
    {
        for (var p = n.Parent; p != null; p = p.Parent)
            switch (p)
            {
                case BaseMethodDeclarationSyntax m: return (SyntaxNode?)m.Body ?? m.ExpressionBody;
                case AccessorDeclarationSyntax a: return (SyntaxNode?)a.Body ?? a.ExpressionBody;
                case LocalFunctionStatementSyntax lf: return (SyntaxNode?)lf.Body ?? lf.ExpressionBody;
                case AnonymousFunctionExpressionSyntax af: return af.Body;
                case CompilationUnitSyntax cu: return cu;
            }
        return null;
    }

    /// <summary>A branch, loop or handler around <paramref name="n"/> that does not also hold <paramref name="top"/>: the write
    /// may or may not run.</summary>
    private static string? Conditional(SyntaxNode n, SyntaxNode top, SyntaxNode body)
    {
        for (var p = n.Parent; p != null && p != body; p = p.Parent)
        {
            if (p.Span.Contains(top.Span)) return null;
            switch (p)
            {
                case IfStatementSyntax: case ElseClauseSyntax: return "an if";
                case SwitchSectionSyntax: case SwitchExpressionArmSyntax: return "a switch";
                case ConditionalExpressionSyntax: return "a ?: expression";
                case ForStatementSyntax: case ForEachStatementSyntax: case WhileStatementSyntax: case DoStatementSyntax: return "a loop";
                case CatchClauseSyntax: return "a catch";
                case AnonymousFunctionExpressionSyntax: case LocalFunctionStatementSyntax: return "a lambda";
            }
        }
        return null;
    }

    /// <summary>The argument bound to a parameter named like the member (or one of its aliases).</summary>
    private static ExpressionSyntax? ArgFor(BaseArgumentListSyntax? list, IMethodSymbol m, HashSet<string> names)
    {
        if (list == null) return null;
        var p = m.Parameters.FirstOrDefault(x => names.Contains(x.Name));
        if (p == null) return null;
        return ArgOf(list, m, p);
    }

    private static ExpressionSyntax? ArgOf(BaseArgumentListSyntax list, IMethodSymbol m, IParameterSymbol p)
    {
        foreach (var a in list.Arguments) if (a.NameColon?.Name.Identifier.ValueText == p.Name) return a.Expression;
        int i = 0;
        foreach (var a in list.Arguments)
        {
            if (a.NameColon != null) break;
            if (i == p.Ordinal) return a.Expression;
            i++;
        }
        return null;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  the value: a literal, or a constant / local / parameter that holds one
    // ═════════════════════════════════════════════════════════════════════

    private Edit? ResolveValue(ExpressionSyntax e, SemanticModel model, TraceReq q, int fi, out string? why)
    {
        why = null;
        var seen = new HashSet<SyntaxNode>();
        for (int hop = 0; hop < 12; hop++)
        {
            var x = Strip(e);
            if (!seen.Add(x)) break;
            if (x is InvocationExpressionSyntax placed && IsPlacement(placed, model, q))
            {
                bool oneVector = placed.ArgumentList.Arguments.Count == 1
                    && model.GetTypeInfo(placed.ArgumentList.Arguments[0].Expression).Type?.Name == "Vector3";
                if (!oneVector) return EncodePlacement(placed, model, q, out why);
                e = placed.ArgumentList.Arguments[0].Expression;
                continue;
            }
            if (Encode(x, model, q, out var newText, out var how, out var mismatch))
                return new Edit(x.SyntaxTree, x.Span, newText!, how!);
            if (mismatch != null) { why = mismatch; return null; }
            // a colour through a conversion call (Hex.LinearColor(hex, opacity), Col.Linear(c)): follow its one colour-typed argument
            if (q.Kind == "color" && x is InvocationExpressionSyntax conv && conv.ArgumentList.Arguments.Count > 0)
            {
                var colourArgs = conv.ArgumentList.Arguments.Select(a => Strip(a.Expression))
                    .Where(a => model.GetTypeInfo(a).Type is { } at && (at.SpecialType is SpecialType.System_UInt32 or SpecialType.System_Int32 or SpecialType.System_String || at.Name is "Color" or "Vector3" or "Vector4"))
                    .ToList();
                if (colourArgs.Count == 1 && colourArgs[0] is not LiteralExpressionSyntax)
                {
                    q.Steps.Add($"through {conv.Expression}(…) at {Where(conv)}");
                    e = colourArgs[0];
                    continue;
                }
            }
            var sym = x is IdentifierNameSyntax or MemberAccessExpressionSyntax ? model.GetSymbolInfo(x).Symbol : null;
            switch (sym)
            {
                case ILocalSymbol loc:
                {
                    var decl = loc.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() as VariableDeclaratorSyntax;
                    if (decl?.Initializer == null) { why = $"the local '{loc.Name}' gets its value later ({Where(x)})"; return null; }
                    var body = BodyOf(decl);
                    if (body != null && body.DescendantNodes().OfType<AssignmentExpressionSyntax>().Any(a => model.GetSymbolInfo(a.Left).Symbol is ILocalSymbol l2 && SymbolEqualityComparer.Default.Equals(l2, loc)))
                    { why = $"the local '{loc.Name}' is assigned more than once ({Where(decl)})"; return null; }
                    q.Steps.Add($"the local '{loc.Name}' at {Where(decl)}");
                    e = decl.Initializer.Value;
                    continue;
                }
                case IFieldSymbol f when f.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax { Initializer: { } init } fd:
                {
                    var uses = CountUses(f);
                    q.Steps.Add($"{(f.IsConst ? "the constant" : f.IsStatic ? "the static field" : "the field")} {f.ContainingType.Name}.{f.Name} at {Where(fd)}{(uses > 1 ? $", read in {uses} places" : "")}");
                    var ft = TreeOf(fd.SyntaxTree.FilePath);
                    if (ft == null) { why = "the constant is outside the project"; return null; }
                    model = ft.Value.Comp.GetSemanticModel(fd.SyntaxTree);
                    e = init.Value;
                    continue;
                }
                case IParameterSymbol p:
                {
                    if (p.ContainingSymbol is not IMethodSymbol pm || pm.MethodKind is MethodKind.AnonymousFunction or MethodKind.LocalFunction)
                    { why = $"the value comes from the parameter '{p.Name}' of a lambda ({Where(x)}): one line of code feeds many calls"; return null; }
                    if (fi + 1 >= q.Frames.Count) { why = $"the value is the parameter '{p.Name}' of {pm.Name}, and its caller was not recorded"; return null; }
                    var cf = q.Frames[fi + 1];
                    var ct = TreeOf(cf.File);
                    if (ct == null) { why = $"{Rel(cf.File)} is not indexed"; return null; }
                    var ctext = ct.Value.Tree.GetText();
                    if (cf.Line < 1 || cf.Line > ctext.Lines.Count) { why = "the caller's line is past the end of its file"; return null; }
                    var cmodel = ct.Value.Comp.GetSemanticModel(ct.Value.Tree);
                    var span = ctext.Lines[cf.Line - 1].Span;
                    ExpressionSyntax? arg = null; BaseArgumentListSyntax? callArgs = null;
                    foreach (var n in ct.Value.Tree.GetRoot().DescendantNodes(span))
                    {
                        if (!span.Contains(n.SpanStart)) continue;
                        IMethodSymbol? called = n switch
                        {
                            InvocationExpressionSyntax inv => cmodel.GetSymbolInfo(inv).Symbol as IMethodSymbol,
                            BaseObjectCreationExpressionSyntax oc => cmodel.GetSymbolInfo(oc).Symbol as IMethodSymbol,
                            _ => null,
                        };
                        if (called == null || !SymbolEqualityComparer.Default.Equals(called.OriginalDefinition, pm.OriginalDefinition)) continue;
                        callArgs = n switch { InvocationExpressionSyntax inv => inv.ArgumentList, BaseObjectCreationExpressionSyntax oc => oc.ArgumentList, _ => null };
                        if (callArgs != null) arg = ArgOf(callArgs, called, called.Parameters[p.Ordinal]);
                        break;
                    }
                    if (callArgs == null) { why = $"{Rel(cf.File)}:{cf.Line} does not call {pm.Name}"; return null; }
                    if (arg == null)
                    {
                        // the caller left it at its default: add the argument there (the default stays for the other callers)
                        if (callArgs is ArgumentListSyntax al && p.HasExplicitDefaultValue && Fresh(q, p.Type, out var lit))
                        {
                            var insertAt = al.CloseParenToken.SpanStart;
                            var sep = al.Arguments.Count > 0 ? ", " : "";
                            q.Steps.Add($"{pm.Name}(…) at {Rel(cf.File)}:{cf.Line} leaves '{p.Name}' at its default");
                            return new Edit(ct.Value.Tree, new TextSpan(insertAt, 0), $"{sep}{p.Name}: {lit}", $"adds the argument {p.Name}: {lit} to the call of {pm.Name}");
                        }
                        why = $"the caller leaves '{p.Name}' at its default"; return null;
                    }
                    q.Steps.Add($"the argument '{p.Name}' of {pm.Name}(…) at {Rel(cf.File)}:{cf.Line}");
                    e = arg; model = cmodel; fi++;
                    continue;
                }
            }
            why = sym switch
            {
                IFieldSymbol or IPropertySymbol => $"the value is read from {sym.ContainingType?.Name}.{sym.Name} at {Where(x)} (set at run time)",
                _ => $"the value is computed: {Short(x)} at {Where(x)}",
            };
            return null;
        }
        why ??= "the value goes through too many steps";
        return null;
    }

    private static string Short(SyntaxNode x) { var s = x.ToString().Replace("\n", " "); return s.Length > 70 ? s[..70] + "…" : s; }

    private static ExpressionSyntax Strip(ExpressionSyntax e)
    {
        while (true)
        {
            switch (e)
            {
                case ParenthesizedExpressionSyntax p: e = p.Expression; continue;
                case CastExpressionSyntax c when c.Type is PredefinedTypeSyntax: e = c.Expression; continue;
                case CheckedExpressionSyntax ce: e = ce.Expression; continue;
                case PostfixUnaryExpressionSyntax pu when pu.IsKind(SyntaxKind.SuppressNullableWarningExpression): e = pu.Operand; continue;
            }
            return e;
        }
    }

    private int CountUses(ISymbol s)
    {
        int n = 0;
        foreach (var (_, v) in _trees)
        {
            if (v.IsEngine) continue;
            var text = v.Tree.GetText().ToString();
            if (!text.Contains(s.Name, StringComparison.Ordinal)) continue;
            var comp = CompilationOf(v.Tree);
            if (comp == null) continue;
            var model = comp.GetSemanticModel(v.Tree);
            foreach (var id in v.Tree.GetRoot().DescendantNodes().OfType<IdentifierNameSyntax>())
                if (id.Identifier.ValueText == s.Name && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(id).Symbol, s)) n++;
            if (n > 50) break;
        }
        return n;
    }

    /// <summary>A field's or property's declaration initializer (a script's [Export] default): every instance starts with it.</summary>
    private Edit? TraceDeclaration(TraceReq q, string typeName, string field, ref string? why)
    {
        foreach (var comp in new[] { _project })
            foreach (var s in comp.GetSymbolsWithName(n => n == field, SymbolFilter.Member))
            {
                if (s.ContainingType?.ToDisplayString() != typeName && s.ContainingType?.Name != typeName) continue;
                var node = s.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax();
                ExpressionSyntax? init = node switch { VariableDeclaratorSyntax vd => vd.Initializer?.Value, PropertyDeclarationSyntax pd => pd.Initializer?.Value, _ => null };
                if (init == null) continue;
                var model = comp.GetSemanticModel(node!.SyntaxTree);
                q.Steps.Add($"the declaration of {s.ContainingType!.Name}.{field} at {Where(node)}: every {s.ContainingType.Name} starts with it");
                string? w2;
                var ed = ResolveValue(init, model, q, int.MaxValue - 1, out w2);
                if (ed != null) return ed with { How = ed.How + " (the declared default)" };
                why = w2;
            }
        return null;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  literals: read the old value, write the new one in the same notation
    // ═════════════════════════════════════════════════════════════════════

    private static double? Num(JsonNode? n) => n is JsonValue v && v.TryGetValue<double>(out var d) ? d : n is JsonValue s && double.TryParse(s.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d2) ? d2 : null;
    private static double[]? Arr(JsonNode? n) => n is JsonArray a ? a.Select(x => Num(x) ?? double.NaN).ToArray() : null;

    private static bool Close(double a, double b, double tol) => Math.Abs(a - b) <= tol * Math.Max(1, Math.Max(Math.Abs(a), Math.Abs(b)));

    /// <summary>A numeric literal (with an optional minus): its value and the node to replace.</summary>
    private static bool NumLit(ExpressionSyntax e, out double v, out LiteralExpressionSyntax lit)
    {
        v = 0; lit = null!;
        bool neg = false;
        if (e is PrefixUnaryExpressionSyntax pu && (pu.IsKind(SyntaxKind.UnaryMinusExpression) || pu.IsKind(SyntaxKind.UnaryPlusExpression))) { neg = pu.IsKind(SyntaxKind.UnaryMinusExpression); e = pu.Operand; }
        if (e is not LiteralExpressionSyntax l || !l.IsKind(SyntaxKind.NumericLiteralExpression)) return false;
        lit = l;
        v = Convert.ToDouble(l.Token.Value, CultureInfo.InvariantCulture) * (neg ? -1 : 1);
        return true;
    }

    /// <summary><paramref name="v"/> written like <paramref name="like"/>: its suffix, hex or decimal, integral when it was.</summary>
    private static string FormatLike(double v, LiteralExpressionSyntax? like, bool isFloat, bool isDouble = false)
    {
        var t = like?.Token.Text ?? (isFloat ? "0f" : "0");
        string suffix = "";
        var lower = t.ToLowerInvariant();
        if (!lower.StartsWith("0x") && !lower.StartsWith("0b"))
            foreach (var s in new[] { "ul", "lu", "f", "d", "m", "u", "l" })
                if (lower.EndsWith(s)) { suffix = t[^s.Length..]; break; }
        if (lower.StartsWith("0x")) return (v < 0 ? "-" : "") + "0x" + ((long)Math.Round(Math.Abs(v))).ToString(t.Length > 2 && t.Skip(2).Any(char.IsUpper) ? "X" : "x", CultureInfo.InvariantCulture);
        bool floatLike = suffix is "f" or "F" or "d" or "D" or "m" or "M" || t.Contains('.') || t.Contains('e') || t.Contains('E') || isFloat;
        string body;
        if (!floatLike || (Math.Abs(v - Math.Round(v)) < 1e-9 && !t.Contains('.'))) body = Math.Round(v).ToString(CultureInfo.InvariantCulture);
        else if (suffix is "f" or "F" || (isFloat && suffix == "")) body = ((float)v).ToString("R", CultureInfo.InvariantCulture);
        else body = v.ToString("R", CultureInfo.InvariantCulture);
        if (body.Contains('E') && !t.Contains('E') && !t.Contains('e')) body = ((decimal)v).ToString(CultureInfo.InvariantCulture);
        // a whole number where a float goes (new Vector3(0, 1, 0)) becomes 2.25f: 2.25 is a double, and would not
        // compile
        bool wasWhole = suffix == "" && !t.Contains('.') && !t.Contains('e') && !t.Contains('E');
        if (isFloat && !isDouble && wasWhole && body.Contains('.')) suffix = "f";
        return body + suffix;
    }

    /// <summary>Is <paramref name="x"/> the literal that holds the old value? Then <paramref name="newText"/> is its rewrite.
    /// <paramref name="mismatch"/>: it IS a literal, but of another value (something between it and the member changes it).</summary>
    private bool Encode(ExpressionSyntax x, SemanticModel model, TraceReq q, out string? newText, out string? how, out string? mismatch)
    {
        newText = null; how = null; mismatch = null;
        var kind = q.Kind;
        switch (kind)
        {
            case "float" or "double" or "int" or "long" or "byte" or "short" or "uint":
            {
                if (!NumLit(x, out var v, out var lit)) return false;
                double old = Num(q.Old) ?? double.NaN, nv = Num(q.New) ?? double.NaN;
                if (!Close(v, old, 1e-4)) { mismatch = $"{x} at {Where(x)} is {v.ToString(CultureInfo.InvariantCulture)}, but the game had {old.ToString(CultureInfo.InvariantCulture)}: something changes it on the way"; return false; }
                newText = FormatLike(nv, lit, kind is "float" or "double", kind == "double");
                if (x is PrefixUnaryExpressionSyntax && nv >= 0) { }
                else if (x is PrefixUnaryExpressionSyntax pu && pu.IsKind(SyntaxKind.UnaryMinusExpression))
                    newText = FormatLike(nv, lit, kind is "float" or "double", kind == "double");
                how = $"{x} → {newText}";
                return true;
            }
            case "bool":
            {
                if (x is not LiteralExpressionSyntax l || !(l.IsKind(SyntaxKind.TrueLiteralExpression) || l.IsKind(SyntaxKind.FalseLiteralExpression))) return false;
                newText = q.New?.GetValue<bool>() == true ? "true" : "false";
                how = $"{x} → {newText}";
                return true;
            }
            case "string":
            {
                if (x is not LiteralExpressionSyntax l || !l.IsKind(SyntaxKind.StringLiteralExpression)) return false;
                if (l.Token.ValueText != q.Old?.ToString()) { mismatch = $"the string at {Where(x)} is not the game's value"; return false; }
                newText = SymbolDisplay.FormatLiteral(q.New?.ToString() ?? "", quote: true);
                how = $"{x} → {newText}";
                return true;
            }
            case "enum":
            {
                if (x is not MemberAccessExpressionSyntax ma || model.GetSymbolInfo(ma).Symbol is not IFieldSymbol { ContainingType.TypeKind: TypeKind.Enum }) return false;
                if (ma.Name.Identifier.ValueText != q.Old?.ToString()) { mismatch = $"{x} is not the game's value {q.Old}"; return false; }
                newText = $"{ma.Expression}.{q.New}";
                how = $"{x} → {newText}";
                return true;
            }
            case "vector2" or "vector3" or "vector4":
                return EncodeVector(x, model, q, out newText, out how, out mismatch);
            case "color":
                return EncodeColor(x, model, q, out newText, out how, out mismatch);
        }
        return false;
    }

    private bool EncodeVector(ExpressionSyntax x, SemanticModel model, TraceReq q, out string? newText, out string? how, out string? mismatch)
    {
        newText = null; how = null; mismatch = null;
        var old = Arr(q.Old); var nv = Arr(q.New);
        if (old == null || nv == null) return false;
        int n = old.Length;
        string Comp(double v) => ((float)v).ToString("R", CultureInfo.InvariantCulture) is var s && s.Contains('.') ? s + "f" : s;
        // Vector3.Zero / One / UnitX…: written as new Vector3(…)
        if (x is MemberAccessExpressionSyntax sm && model.GetSymbolInfo(sm).Symbol is IFieldSymbol or IPropertySymbol && sm.Name.Identifier.ValueText is "Zero" or "One" or "UnitX" or "UnitY" or "UnitZ" or "UnitW"
            && model.GetTypeInfo(sm).Type?.Name is "Vector2" or "Vector3" or "Vector4")
        {
            var tn = model.GetTypeInfo(sm).Type!.Name;
            newText = $"new {tn}({string.Join(", ", nv.Select(Comp))})";
            how = $"{x} → {newText}";
            return true;
        }
        if (x is not BaseObjectCreationExpressionSyntax oc || oc.ArgumentList == null || model.GetTypeInfo(oc).Type?.Name is not ("Vector2" or "Vector3" or "Vector4")) return false;
        var args = oc.ArgumentList.Arguments;
        if (args.Count == 1 && NumLit(args[0].Expression, out var sv, out var slit))
        {
            if (!old.All(o => Close(o, sv, 1e-4))) { mismatch = $"{x} at {Where(x)} is not the game's value"; return false; }
            if (nv.All(v => Close(v, nv[0], 1e-6))) { newText = oc.ToString().Replace(args[0].Expression.ToString(), FormatLike(nv[0], slit, true)); how = $"{x} → {newText}"; return true; }
            newText = $"{oc.ToString()[..(oc.ArgumentList.SpanStart - oc.SpanStart)]}({string.Join(", ", nv.Select((v, i) => FormatLike(v, slit, true)))})";
            how = $"{x} → {newText}";
            return true;
        }
        if (args.Count != n) return false;
        var sb = new StringBuilder(oc.ToString());
        var repl = new List<(int Start, int Len, string Text)>();
        for (int i = 0; i < n; i++)
        {
            var a = args[i].Expression;
            bool changed = !Close(old[i], nv[i], 1e-6);
            if (NumLit(Strip(a), out var v, out var lit))
            {
                if (!Close(v, old[i], 1e-4)) { mismatch = $"component {i} of {x} at {Where(x)} is {v.ToString(CultureInfo.InvariantCulture)}, the game had {old[i].ToString(CultureInfo.InvariantCulture)}"; return false; }
                if (changed) repl.Add((Strip(a).SpanStart - oc.SpanStart, Strip(a).Span.Length, FormatLike(nv[i], lit, true)));
            }
            else if (changed) { mismatch = $"component {i} of {x} at {Where(x)} is computed ({Short(a)}): it can't take a new number"; return false; }
        }
        foreach (var (s, l, t) in repl.OrderByDescending(r => r.Start)) { sb.Remove(s, l); sb.Insert(s, t); }
        newText = sb.ToString();
        how = $"{x} → {newText}";
        return true;
    }

    // colours: q.Old / q.New = {srgb:[r,g,b,a], linear:[r,g,b,a]} (0..1)
    private bool EncodeColor(ExpressionSyntax x, SemanticModel model, TraceReq q, out string? newText, out string? how, out string? mismatch)
    {
        newText = null; how = null; mismatch = null;
        var oS = Arr(q.Old?["srgb"]); var oL = Arr(q.Old?["linear"]); var nS = Arr(q.New?["srgb"]); var nL = Arr(q.New?["linear"]);
        if (oS == null || oL == null || nS == null || nL == null) return false;
        const double Byte = 1.6 / 255;
        bool Near(double[] a, double[] b, int n, double tol) { for (int i = 0; i < n; i++) if (Math.Abs(a[i] - b[i]) > tol * Math.Max(1, Math.Abs(b[i]))) return false; return true; }
        string Hex(double[] c, int digits, bool upper) { var f = upper ? "X2" : "x2"; var s = string.Concat(c.Take(digits / 2).Select(v => ((int)Math.Round(Math.Clamp(v, 0, 1) * 255)).ToString(f, CultureInfo.InvariantCulture))); return s; }

        // 1. one hex literal inside (0x6a6a6a, Kit.Linear(0x6a6a6a), new Vector4(Col.Linear(0xcdc5b0), 1)) — sRGB, or linear
        var hexes = (x is LiteralExpressionSyntax ? new[] { (LiteralExpressionSyntax)x } : x.DescendantNodes().OfType<LiteralExpressionSyntax>().ToArray())
            .Where(l => l.IsKind(SyntaxKind.NumericLiteralExpression) && l.Token.Text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)).ToList();
        if (hexes.Count == 1)
        {
            var l = hexes[0];
            var digits = l.Token.Text[2..].TrimEnd('u', 'U', 'l', 'L');
            if (digits.Length is 6 or 8)
            {
                ulong v = Convert.ToUInt64(l.Token.Value, CultureInfo.InvariantCulture);
                int n = digits.Length / 2;
                var c = new double[4];
                for (int i = 0; i < n; i++) c[i] = ((v >> (8 * (n - 1 - i))) & 0xff) / 255.0;
                bool upper = digits.Any(char.IsUpper);
                int cmp = Math.Min(3, n);
                // the literal is sRGB and the member holds it as is, or both are linear, or the literal is sRGB and the member
                // holds its linearisation (Hex.LinearColor(hex) into a Color): the new literal goes back through the same rule
                static double Lin(double v) => v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
                static double Srgb(double v) { v = Math.Clamp(v, 0, 1); return v <= 0.0031308 ? v * 12.92 : 1.055 * Math.Pow(v, 1 / 2.4) - 0.055; }
                var cLin = c.Select((v, i) => i < 3 ? Lin(v) : v).ToArray();
                double[]? target = Near(c, oS, cmp, Byte) ? nS : Near(c, oL, cmp, Byte) ? nL
                                 : Near(cLin, oS, cmp, 2.5 / 255) ? nS.Select((v, i) => i < 3 ? Srgb(v) : v).ToArray() : null;
                if (target == null)
                {
                    mismatch = $"{l.Token.Text} at {Where(l)} is not the game's colour (#{Hex(oS, 6, true)}): something between the literal and the material changes it";
                    return false;
                }
                var lit = "0x" + Hex(target, digits.Length, upper) + l.Token.Text[(2 + digits.Length)..];
                newText = x.ToString().Remove(l.SpanStart - x.SpanStart, l.Span.Length).Insert(l.SpanStart - x.SpanStart, lit);
                how = $"{l.Token.Text} → {lit}" + (ReferenceEquals(target, nL) ? " (linear)" : ReferenceEquals(target, nS) ? "" : " (sRGB, stored linear)")
                      + (n < 4 && Math.Abs(oS[3] - nS[3]) > 1.5 / 255 ? "; the alpha is not in this literal and stays as the code sets it" : "");
                return true;
            }
        }
        // 2. "#RRGGBB" string
        if (x.DescendantNodesAndSelf().OfType<LiteralExpressionSyntax>().Where(l => l.IsKind(SyntaxKind.StringLiteralExpression) && l.Token.ValueText.StartsWith('#')).ToList() is { Count: 1 } strs)
        {
            var l = strs[0];
            var h = l.Token.ValueText[1..];
            if (h.Length is 6 or 8 && ulong.TryParse(h, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v))
            {
                int n = h.Length / 2;
                var c = new double[4];
                for (int i = 0; i < n; i++) c[i] = ((v >> (8 * (n - 1 - i))) & 0xff) / 255.0;
                if (!Near(c, oS, 3, Byte)) { mismatch = $"{l} at {Where(l)} is not the game's colour"; return false; }
                var lit = "\"#" + Hex(nS, h.Length, h.Any(char.IsUpper)) + "\"";
                newText = x.ToString().Remove(l.SpanStart - x.SpanStart, l.Span.Length).Insert(l.SpanStart - x.SpanStart, lit);
                how = $"{l} → {lit}";
                return true;
            }
        }
        // 3. new Color(r, g, b[, a]) / Color.FromFloats(…): bytes or 0..1 floats, sRGB · new Vector3/4(…): linear floats
        ArgumentListSyntax? al = null; bool linear = false; string? typeName = null;
        if (x is BaseObjectCreationExpressionSyntax oc && oc.ArgumentList != null) { al = oc.ArgumentList; typeName = model.GetTypeInfo(oc).Type?.Name; }
        else if (x is InvocationExpressionSyntax inv && model.GetSymbolInfo(inv).Symbol is IMethodSymbol { IsStatic: true } fm && fm.ContainingType.Name == "Color" && fm.Name.StartsWith("From")) { al = inv.ArgumentList; typeName = "Color"; }
        if (al == null || typeName is not ("Color" or "Vector3" or "Vector4")) return false;
        linear = typeName != "Color";
        var lits = new List<(LiteralExpressionSyntax Lit, ExpressionSyntax Arg, double V)>();
        foreach (var a in al.Arguments) { if (!NumLit(Strip(a.Expression), out var v, out var lit)) return false; lits.Add((lit, Strip(a.Expression), v)); }
        if (lits.Count is < 3 or > 4) return false;
        bool bytes = !linear && lits.Any(t => t.V > 1.0001) || (!linear && lits.All(t => !t.Lit.Token.Text.Contains('.') && !t.Lit.Token.Text.EndsWith("f", StringComparison.OrdinalIgnoreCase)) && lits.Any(t => t.V > 1));
        var have = lits.Select(t => bytes ? t.V / 255 : t.V).ToArray();
        var want = linear ? oL : oS;
        if (!Near(have, want, 3, linear ? 2e-3 : Byte)) { mismatch = $"{Short(x)} at {Where(x)} is not the game's colour"; return false; }
        var next = linear ? nL : nS;
        var text = new StringBuilder(x.ToString());
        foreach (var (lit, arg, v) in lits.Select((t, i) => (t, i)).OrderByDescending(p => p.t.Arg.SpanStart).Select(p => (p.t.Lit, p.t.Arg, next[p.i])))
        {
            var s = bytes ? ((int)Math.Round(Math.Clamp(v, 0, 1) * 255)).ToString(CultureInfo.InvariantCulture) : FormatLike(Math.Round(v, 4), lit, true);
            text.Remove(arg.SpanStart - x.SpanStart, arg.Span.Length).Insert(arg.SpanStart - x.SpanStart, s);
        }
        newText = text.ToString();
        how = $"{Short(x)} → {newText}";
        return true;
    }

    /// <summary>A literal for the new value when the code has none to rewrite (an argument left at its default).</summary>
    private static bool Fresh(TraceReq q, ITypeSymbol t, out string lit)
    {
        lit = "";
        switch (q.Kind)
        {
            case "float" or "double": lit = FormatLike(Num(q.New) ?? 0, null, true); if (q.Kind == "double" || t.SpecialType == SpecialType.System_Double) lit = lit.TrimEnd('f'); return true;
            case "int" or "long": lit = Math.Round(Num(q.New) ?? 0).ToString(CultureInfo.InvariantCulture); return true;
            case "bool": lit = q.New?.GetValue<bool>() == true ? "true" : "false"; return true;
            case "string": lit = SymbolDisplay.FormatLiteral(q.New?.ToString() ?? "", true); return true;
            case "color" when t.SpecialType is SpecialType.System_UInt32 or SpecialType.System_Int32:
                var s = Arr(q.New?["srgb"]);
                if (s == null) return false;
                lit = "0x" + string.Concat(s.Take(3).Select(v => ((int)Math.Round(Math.Clamp(v, 0, 1) * 255)).ToString("x2", CultureInfo.InvariantCulture)));
                return true;
        }
        return false;
    }
}
"""";
}
