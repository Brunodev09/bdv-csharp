namespace BdvEngine.Editor;

// Inspector write-back for the fluent placement calls of scene code: Add.Box(…).At(0, 1.5f, 0).Rotate(…).Scale(2). An
// object moved in the viewport changes the numbers in its .At(…), or gets one when the code never placed it.
internal static partial class CodeServiceSource
{
    public const string PlacementText = """"
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

internal sealed partial class CodeWorkspace
{
    private const string PlacementClass = "SimObjectExtensions";

    /// <summary>The fluent method that sets the traced member (<c>Transform.Position</c> → <c>At</c>), or
    /// null.</summary>
    private static string? PlacementName(TraceReq q)
    {
        bool placement = q.Owner == "SimObject" && q.Parts.Length == 2 && q.Parts[0] == "Transform";
        if (!placement)
            return null;
        return q.Parts[1] switch { "Position" => "At", "Rotation" => "Rotate", "Scale" => "Scale", _ => null };
    }

    private static bool IsPlacement(InvocationExpressionSyntax call, SemanticModel model, TraceReq q)
    {
        if (PlacementName(q) is not { } name || call.Expression is not MemberAccessExpressionSyntax access)
            return false;
        if (access.Name.Identifier.ValueText != name || model.GetSymbolInfo(call).Symbol is not IMethodSymbol method)
            return false;
        return (method.ReducedFrom ?? method).ContainingType?.Name == PlacementClass;
    }

    /// <summary>What a chain of fluent calls acts on: <c>_pillar.At(…).Scale(…)</c> → <c>_pillar</c>.</summary>
    private static ExpressionSyntax ChainStart(ExpressionSyntax expression, SemanticModel model)
    {
        while (expression is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access } call
            && model.GetSymbolInfo(call).Symbol is IMethodSymbol method
            && (method.ReducedFrom ?? method).ContainingType?.Name == PlacementClass)
            expression = access.Expression;
        return expression;
    }

    /// <summary>The rewrite of a placement call's numbers. Null with <paramref name="why"/> when one that changed is
    /// computed. A call that takes one vector is not handled here (its argument is a value like any other).</summary>
    private Edit? EncodePlacement(InvocationExpressionSyntax call, SemanticModel model, TraceReq q, out string? why)
    {
        why = null;
        var method = (IMethodSymbol)model.GetSymbolInfo(call).Symbol!;
        var before = Arr(q.Old);
        var after = Arr(q.New);
        if (before is not { Length: 3 } || after is not { Length: 3 })
        {
            why = "the value is not three numbers";
            return null;
        }
        var arguments = call.ArgumentList;
        string newArguments;
        if (method.Parameters.Length == 1)
        {
            if (UniformScale(arguments.Arguments[0], before, after, out why) is not { } uniform)
                return null;
            newArguments = uniform;
        }
        else
        {
            var text = new List<string>();
            bool named = arguments.Arguments.Any(argument => argument.NameColon != null);
            for (int axis = 0; axis < 3; axis++)
            {
                var parameter = method.Parameters[axis];
                var argument = ArgOf(arguments, method, parameter);
                bool changed = !Close(before[axis], after[axis], 1e-6);
                string label = named ? parameter.Name + ": " : "";
                if (argument == null)
                {
                    if (changed)
                        text.Add(label + Written(after[axis], null));
                    continue;
                }
                if (!changed)
                {
                    text.Add(label + argument);
                    continue;
                }
                if (!NumLit(Strip(argument), out var written, out var literal))
                {
                    string maker = call.Expression.ToString().Split('.')[^1];
                    why = $"{parameter.Name} of {maker}(…) at {Where(call)} is computed ({Short(argument)})";
                    return null;
                }
                if (!Close(written, before[axis], 1e-4))
                {
                    why = $"{parameter.Name} at {Where(call)} is {argument}, but the game had "
                        + $"{before[axis].ToString(CultureInfo.InvariantCulture)}: something changes it later";
                    return null;
                }
                text.Add(label + Written(after[axis], literal));
            }
            newArguments = $"({string.Join(", ", text)})";
        }
        return new Edit(call.SyntaxTree, arguments.Span, newArguments, $"{arguments} → {newArguments}");
    }

    /// <summary><c>.Scale(2)</c>: stays one number while the three are equal, else becomes three.</summary>
    private string? UniformScale(ArgumentSyntax argument, double[] before, double[] after, out string? why)
    {
        why = null;
        if (!NumLit(Strip(argument.Expression), out var written, out var literal))
        {
            why = $"the scale at {Where(argument)} is computed ({Short(argument)})";
            return null;
        }
        if (!before.All(value => Close(value, written, 1e-4)))
        {
            why = $"the scale at {Where(argument)} is {argument}, but the game had another: something changes it later";
            return null;
        }
        bool uniform = after.All(value => Close(value, after[0], 1e-6));
        var numbers = (uniform ? after.Take(1) : after).Select(value => Written(value, literal));
        return $"({string.Join(", ", numbers)})";
    }

    /// <summary>An object the code makes without placing it: the call to add right after the one that makes it. Only
    /// when the game had the default, so nothing else places it.</summary>
    private Edit? AddPlacement(ExpressionSyntax made, TraceReq q)
    {
        if (PlacementName(q) is not { } name || made is not InvocationExpressionSyntax)
            return null;
        double standard = name == "Scale" ? 1 : 0;
        var before = Arr(q.Old);
        var after = Arr(q.New);
        if (before is not { Length: 3 } || after is not { Length: 3 })
            return null;
        if (!before.All(value => Close(value, standard, 1e-6)))
            return null;
        bool uniform = name == "Scale" && after.All(value => Close(value, after[0], 1e-6));
        var numbers = (uniform ? after.Take(1) : after).Select(value => Written(value, null));
        string call = $".{name}({string.Join(", ", numbers)})";
        return new Edit(made.SyntaxTree, new TextSpan(made.Span.End, 0), call, $"adds {call}");
    }

    /// <summary>A number as this code writes them: like the one it replaces, else <c>2</c> or <c>0.5f</c>. Dragged
    /// values carry float noise, and a tenth of a millimetre is as fine as code needs.</summary>
    private static string Written(double value, LiteralExpressionSyntax? like)
    {
        double rounded = Math.Round(value, 4);
        bool whole = rounded == Math.Round(rounded);
        return like == null && whole
            ? rounded.ToString(CultureInfo.InvariantCulture)
            : FormatLike(rounded, like, true);
    }

    /// <summary>Calls on the line that make an object from its settings, for a member of what they make:
    /// <c>Add.Light(…, intensity: 5f)</c> for the light's Intensity, <c>Materials.Standard("stone", new Color(…))</c>
    /// for its Color. Only calls with a parameter named like the member.</summary>
    private static List<ExpressionSyntax> FactoriesOnLine(
        SyntaxNode root, SemanticModel model, TextSpan line, TraceReq q)
    {
        var calls = new List<ExpressionSyntax>();
        foreach (var call in root.DescendantNodes(line).OfType<InvocationExpressionSyntax>())
        {
            if (!line.Contains(call.SpanStart) || model.GetSymbolInfo(call).Symbol is not IMethodSymbol method)
                continue;
            bool factory = method.ContainingType?.Name is "ObjectFactory" or "Materials" or "Materials3D";
            if (factory && ArgFor(call.ArgumentList, method, q.Names) != null)
                calls.Add(call);
        }
        return calls;
    }

    /// <summary>The one expression that makes the owner in the statement starting on the line (a call that spans
    /// several lines is recorded at its first).</summary>
    private static List<ExpressionSyntax> CreationsInStatement(
        SyntaxNode root, SemanticModel model, TextSpan line, string owner)
    {
        var statement = root.DescendantNodes(line).OfType<StatementSyntax>()
            .FirstOrDefault(s => s is not BlockSyntax && line.Contains(s.SpanStart));
        if (statement == null)
            return new List<ExpressionSyntax>();
        var made = CreationsOnLine(statement, model, statement.Span, owner);
        return made.Count == 1 ? made : new List<ExpressionSyntax>();
    }
}
"""";
}
