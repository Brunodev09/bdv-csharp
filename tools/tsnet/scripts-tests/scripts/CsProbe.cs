using System.Globalization;
using BdvEngine;

namespace ScriptTests;

/// <summary>The C# side of the interop tests: reflection over TS script classes (what the editor sees) and calls both ways.</summary>
public sealed class CsProbe : NodeScript
{
    public int Counter;
    public readonly Signal<int> Ticked = new();
    public static string Last = "";

    /// <summary>Exports of a script as the inspector sees them: name:kind[min..max]{enum}=json.</summary>
    public static string Exports(object script) => string.Join(" ", ClassDB.ExportsOf(script.GetType()).Select(e =>
        $"{e.Name}:{e.Kind}/{e.Type.Name}" + (e.Min.HasValue ? $"[{F(e.Min.Value)}..{F(e.Max!.Value)}]" : "") +
        (e.EnumNames != null ? "{" + string.Join("|", e.EnumNames) + "}" : "") + (e.Group != null ? $"<{e.Group}>" : "") + "=" + (e.GetJson(script)?.ToJsonString() ?? "null")));

    static string F(float v) => v.ToString(CultureInfo.InvariantCulture);

    /// <summary>The C# type of a member (field or property) of a script.</summary>
    public static string TypeOf(object o, string member) =>
        (o.GetType().GetField(member)?.FieldType ?? o.GetType().GetProperty(member)?.PropertyType)?.ToString() ?? "?";

    public static bool IsTool(object script) => script is NodeScript { IsTool: true };
    public static string ClassOf(object o) => $"{o.GetType().FullName} sealed={o.GetType().IsSealed} ctor={o.GetType().GetConstructor(Type.EmptyTypes) != null}";

    public void Bump(int n) { Counter += n; Ticked.Emit(Counter); }

    /// <summary>A C# handler on a TS script's signal (connected by name through the engine, like a scene connection).</summary>
    public static void ListenByName(SimObject from, string signal, SimObject to, string method) => Signals.Connect(from, signal, to, method);

    /// <summary>Overloads by number type (Material.Set / Shader.SetUniform have the same shape): which one a TS number reaches.</summary>
    public static string Pick(string name, int v) => $"{name}:int {v}";
    public static string Pick(string name, float v) => $"{name}:float {F(v)}";
    public static string Clamp(int v, int lo, int hi) => $"int {Math.Clamp(v, lo, hi)}";
    public static string Clamp(float v, float lo, float hi) => $"float {F(Math.Clamp(v, lo, hi))}";

    public void OnInts(int a) => Last = $"cs OnInts {a}";
    public void OnNumber(double d) => Last = $"cs OnNumber {d.ToString(CultureInfo.InvariantCulture)}";
}
