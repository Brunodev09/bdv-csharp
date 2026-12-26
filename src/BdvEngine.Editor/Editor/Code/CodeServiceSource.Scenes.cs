namespace BdvEngine.Editor;

// The code service's reader of Phaser-style games: every GameScene class of the project, what its code does through the
// scene helpers (Scenes, Events, Timers, Load, Add, Input), and where a new line goes in one of its methods.
// docs/EDITOR.md "Game scenes".
internal static partial class CodeServiceSource
{
    public const string ScenesText = """"
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

// scenes {}                      every scene class: {scenes: [{name, qualified, file, line, methods[], calls[]}]}
//   methods  {name, file, line, override}
//   calls    {kind: scene|listen|send|load|add|timer|key, call, target, detail, method, file, line}
// addline {scene, method, code}  the edit that puts <code> at the end of the method (made when the class lacks it):
//                                {file, start, oldText, newText, line}
internal sealed partial class CodeWorkspace
{
    private const string SceneBase = "BdvEngine.GameScene";

    private static readonly Dictionary<string, string> SceneHelpers = new()
    {
        ["SceneControl"] = "scene", ["SceneManager"] = "scene", ["SceneEvents"] = "events", ["AssetLoader"] = "load",
        ["ObjectFactory"] = "add", ["SceneTimers"] = "timer", ["SceneInput"] = "key",
    };

    private static readonly HashSet<string> SceneVerbs = new()
    {
        "Start", "Launch", "Switch", "Stop", "Pause", "Resume", "Sleep", "Wake",
    };

    public JsonObject Scenes()
    {
        var scenes = new JsonArray();
        foreach (var scene in SceneClasses())
            scenes.Add(DescribeScene(scene));
        return new JsonObject { ["scenes"] = scenes, ["count"] = scenes.Count };
    }

    private IEnumerable<INamedTypeSymbol> SceneClasses()
        => _project.GetSymbolsWithName(_ => true, SymbolFilter.Type)
            .OfType<INamedTypeSymbol>()
            .Where(type => type.TypeKind == TypeKind.Class && !type.IsAbstract && IsScene(type))
            .OrderBy(type => type.Name, StringComparer.Ordinal);

    private static bool IsScene(INamedTypeSymbol type)
    {
        for (var parent = type.BaseType; parent != null; parent = parent.BaseType)
        {
            if (parent.ToDisplayString() == SceneBase)
                return true;
        }
        return false;
    }

    private JsonObject DescribeScene(INamedTypeSymbol scene)
    {
        var methods = new JsonArray();
        var calls = new JsonArray();
        foreach (var part in PartsOf(scene))
        {
            var model = _project.GetSemanticModel(part.SyntaxTree);
            foreach (var method in part.Members.OfType<MethodDeclarationSyntax>())
            {
                methods.Add(new JsonObject
                {
                    ["name"] = method.Identifier.ValueText,
                    ["file"] = part.SyntaxTree.FilePath,
                    ["line"] = LineOf(method.Identifier.GetLocation()),
                    ["override"] = method.Modifiers.Any(SyntaxKind.OverrideKeyword),
                });
            }
            foreach (var call in part.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (DescribeCall(call, model) is { } described)
                    calls.Add(described);
            }
        }
        var declared = scene.Locations.FirstOrDefault(place => place.IsInSource);
        return new JsonObject
        {
            ["name"] = scene.Name,
            ["qualified"] = scene.ToDisplayString(),
            ["file"] = declared?.SourceTree?.FilePath,
            ["line"] = declared != null ? LineOf(declared) : 1,
            ["methods"] = methods,
            ["calls"] = calls,
        };
    }

    private static IEnumerable<ClassDeclarationSyntax> PartsOf(INamedTypeSymbol scene)
        => scene.DeclaringSyntaxReferences.Select(reference => reference.GetSyntax()).OfType<ClassDeclarationSyntax>();

    private static int LineOf(Location place) => place.GetLineSpan().StartLinePosition.Line + 1;

    /// <summary>A call on one of the scene helpers, or null for any other call.</summary>
    private static JsonObject? DescribeCall(InvocationExpressionSyntax call, SemanticModel model)
    {
        if (call.Expression is not MemberAccessExpressionSyntax)
            return null;
        if (model.GetSymbolInfo(call).Symbol is not IMethodSymbol method)
            return null;
        if (method.ContainingType is not { } owner || !SceneHelpers.TryGetValue(owner.Name, out var kind))
            return null;
        if (owner.ContainingNamespace?.ToDisplayString() != "BdvEngine")
            return null;
        string? target = null;
        string? detail = null;
        var arguments = call.ArgumentList.Arguments;
        switch (kind)
        {
            case "scene":
                if (!SceneVerbs.Contains(method.Name))
                    return null;
                target = method.TypeArguments.FirstOrDefault()?.Name
                    ?? TypeOfArgument(call, model)
                    ?? TextOf(call, method, "key", model)
                    ?? (arguments.Count == 0 ? "(itself)" : arguments[0].ToString());
                break;
            case "events":
                if (method.Name is not ("On" or "Once" or "Emit" or "Post"))
                    return null;
                kind = method.Name is "On" or "Once" ? "listen" : "send";
                target = TextOf(call, method, "name", model) ?? method.TypeArguments.FirstOrDefault()?.Name;
                detail = method.TypeArguments.FirstOrDefault()?.Name;
                break;
            case "load":
                if (method.ReturnsVoid == false)
                    return null;
                target = TextOf(call, method, "key", model);
                detail = TextOf(call, method, "path", model);
                break;
            case "add":
                target = TextOf(call, method, "name", model) ?? TextOf(call, method, "assetKey", model);
                break;
            case "timer":
                if (method.Name is not ("After" or "Every" or "EveryFrame"))
                    return null;
                target = Shorten(ArgumentOf(call, method, "callback")?.ToString());
                detail = ArgumentOf(call, method, "seconds")?.ToString();
                break;
            case "key":
                if (method.Name is not ("WasPressed" or "IsDown"))
                    return null;
                target = arguments.FirstOrDefault()?.ToString();
                break;
        }
        return new JsonObject
        {
            ["kind"] = kind, ["call"] = method.Name, ["target"] = target, ["detail"] = detail,
            ["method"] = MethodAround(call), ["file"] = call.SyntaxTree.FilePath, ["line"] = LineOf(call.GetLocation()),
        };
    }

    /// <summary><c>Start(typeof(CombatScene))</c> → <c>CombatScene</c>.</summary>
    private static string? TypeOfArgument(InvocationExpressionSyntax call, SemanticModel model)
        => call.ArgumentList.Arguments.FirstOrDefault()?.Expression is TypeOfExpressionSyntax typeOf
            ? model.GetTypeInfo(typeOf.Type).Type?.Name
            : null;

    private static ExpressionSyntax? ArgumentOf(InvocationExpressionSyntax call, IMethodSymbol method, string parameter)
        => method.Parameters.FirstOrDefault(p => p.Name == parameter) is { } wanted
            ? ArgOf(call.ArgumentList, method, wanted)
            : null;

    /// <summary>The text given for a string parameter: its constant value, else the code itself.</summary>
    private static string? TextOf(
        InvocationExpressionSyntax call, IMethodSymbol method, string parameter, SemanticModel model)
    {
        if (ArgumentOf(call, method, parameter) is not { } argument)
            return null;
        if (model.GetTypeInfo(argument).Type?.SpecialType != SpecialType.System_String)
            return null;
        return model.GetConstantValue(argument) is { HasValue: true, Value: string text }
            ? text
            : Shorten(argument.ToString());
    }

    private static string? Shorten(string? code)
    {
        if (code == null)
            return null;
        var line = string.Join(" ", code.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length > 60 ? line[..59] + "…" : line;
    }

    private static string MethodAround(SyntaxNode node)
        => node.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText
            ?? node.Ancestors().OfType<PropertyDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText
            ?? "";

    // ── a new line in a scene ────────────────────────────────────────────

    public JsonObject AddLine(JsonObject request)
    {
        string sceneName = BdvCodeService.S(request, "scene") ?? throw new ArgumentException("scene is required");
        string methodName = BdvCodeService.S(request, "method") ?? "Create";
        string code = BdvCodeService.S(request, "code") ?? throw new ArgumentException("code is required");
        var scene = SceneClasses().FirstOrDefault(type => type.Name == sceneName || type.ToDisplayString() == sceneName)
            ?? throw new ArgumentException($"no scene class named {sceneName} in the project's code");
        var parts = PartsOf(scene).ToList();
        var method = parts.SelectMany(part => part.Members.OfType<MethodDeclarationSyntax>())
            .FirstOrDefault(m => m.Identifier.ValueText == methodName);
        if (method?.Body != null)
            return AddToBody(method, code);
        if (method?.ExpressionBody != null)
            return OpenBody(method, code);
        return AddMethod(parts[0], methodName, code);
    }

    private static JsonObject AddToBody(MethodDeclarationSyntax method, string code)
    {
        var text = method.SyntaxTree.GetText();
        var brace = method.Body!.CloseBraceToken;
        var braceLine = text.Lines.GetLineFromPosition(brace.SpanStart);
        string before = text.ToString(TextSpan.FromBounds(braceLine.Start, brace.SpanStart));
        bool ownLine = string.IsNullOrWhiteSpace(before);
        if (!ownLine)
            return EditAt(method.SyntaxTree, new TextSpan(brace.SpanStart, 0), $" {code} ");
        string indent = method.Body.Statements.LastOrDefault() is { } last
            ? IndentOf(text, last.SpanStart)
            : before + "    ";
        return EditAt(method.SyntaxTree, new TextSpan(braceLine.Start, 0), indent + code + NewLine(text));
    }

    /// <summary><c>void Create() => Build();</c> becomes a block with the new line in it.</summary>
    private static JsonObject OpenBody(MethodDeclarationSyntax method, string code)
    {
        var text = method.SyntaxTree.GetText();
        string indent = IndentOf(text, method.SpanStart);
        string end = NewLine(text);
        string inside = $"{end}{indent}    ";
        string body = $"{end}{indent}{{{inside}{method.ExpressionBody!.Expression};{inside}{code}{end}{indent}}}";
        int from = method.ParameterList.Span.End;
        return EditAt(method.SyntaxTree, TextSpan.FromBounds(from, method.SemicolonToken.Span.End), body);
    }

    private static JsonObject AddMethod(ClassDeclarationSyntax scene, string methodName, string code)
    {
        var text = scene.SyntaxTree.GetText();
        var line = text.Lines.GetLineFromPosition(scene.CloseBraceToken.SpanStart);
        string indent = IndentOf(text, scene.CloseBraceToken.SpanStart) + "    ";
        string end = NewLine(text);
        string gap = scene.Members.Count > 0 ? end : "";
        string head = $"{gap}{indent}public override void {methodName}(){end}";
        string method = $"{head}{indent}{{{end}{indent}    {code}{end}{indent}}}{end}";
        return EditAt(scene.SyntaxTree, new TextSpan(line.Start, 0), method);
    }

    private static JsonObject EditAt(SyntaxTree tree, TextSpan span, string newText)
    {
        var text = tree.GetText();
        int lead = newText.TakeWhile(char.IsWhiteSpace).Count(letter => letter == '\n');
        return new JsonObject
        {
            ["file"] = tree.FilePath, ["start"] = span.Start, ["oldText"] = text.ToString(span), ["newText"] = newText,
            ["line"] = text.Lines.GetLinePosition(span.Start).Line + 1 + lead,
        };
    }

    private static string IndentOf(SourceText text, int position)
    {
        string line = text.Lines.GetLineFromPosition(position).ToString();
        return line[..(line.Length - line.TrimStart().Length)];
    }

    private static string NewLine(SourceText text)
    {
        var first = text.Lines[0];
        return first.EndIncludingLineBreak - first.End == 2 ? "\r\n" : "\n";
    }
}
"""";
}
