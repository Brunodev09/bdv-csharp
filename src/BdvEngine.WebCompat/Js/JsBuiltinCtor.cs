using BdvEngine.Three;

namespace BdvEngine.Js;

/// <summary>
/// A built-in constructor used as a value (tsnet): <c>x.constructor === Object</c>, <c>[Map, Set]</c>,
/// <c>new (kind === 'map' ? Map : Set)()</c>, <c>x instanceof C</c> with C one of them. Compiled code constructs and tests
/// the built-ins directly; this is what a dynamic value of the constructor does. <see cref="JsDyn.ConstructorOf"/> answers
/// these for built-in objects (object literals → Object, arrays → Array …).
/// </summary>
public sealed class JsBuiltinCtor : JsClassValue
{
    private readonly string _name;
    private readonly Func<object?[], object> _construct;
    private readonly Func<object?, bool> _is;
    private JsBuiltinCtor(string name, Func<object?[], object> construct, Func<object?, bool> isInstance)
    {
        _name = name;
        _construct = construct;
        _is = isInstance;
    }
    public override string name => _name;
    public override object Construct(object?[] args) => _construct(args);
    public override bool IsInstance(object? o) => o is not null and not JsNull && _is(o);
    public override string ToString() => $"function {_name}() {{ [native code] }}";

    private static object? Arg(object?[] a, int i) => i < a.Length ? a[i] : null;

    public static readonly JsBuiltinCtor Object = new("Object",
        a => Arg(a, 0) is { } v && v is not JsNull && JsDyn.IsObjectValue(v) ? v : new JsObject(),
        JsDyn.IsObjectValue);
    public static readonly JsBuiltinCtor Array = new("Array", a =>
    {
        var r = new JsArray<object?>();
        if (a.Length == 1 && a[0] is double n)
        {
            if (n < 0 || n != System.Math.Floor(n) || n > 4294967295)
                throw new JsError.RangeError("Invalid array length");
            r.length = n;
        }
        else
        foreach (var x in a)
            r.push(x);
        return r;
    }, o => JsDyn.IsGeneric(o, typeof(JsArray<>)));
    public static readonly JsBuiltinCtor Map = new("Map", a =>
    {
        var m = new JsMap<object, object?>();
        if (Arg(a, 0) is { } src && src is not JsNull)
            foreach (var e in JsDyn.Iterate(src))
            {
                if (e is not IJsArray kv)
                    throw new JsError.TypeError($"Iterator value {Js.ToStr(e)} is not an entry object");
                m.set(kv.Count > 0 ? kv.GetBoxed(0)! : null!, kv.Count > 1 ? kv.GetBoxed(1) : null);
            }
        return m;
    }, o => JsDyn.IsGeneric(o, typeof(JsMap<,>)));
    public static readonly JsBuiltinCtor Set = new("Set", a =>
    {
        var s = new JsSet<object>();
        if (Arg(a, 0) is { } src && src is not JsNull)
        foreach (var e in JsDyn.Iterate(src))
            s.add(e!);
        return s;
    }, o => JsDyn.IsGeneric(o, typeof(JsSet<>)));
    public static readonly JsBuiltinCtor Date = new("Date", a => JsDyn.Construct(typeof(JsDate), a), o => o is JsDate);
    public static readonly JsBuiltinCtor RegExp = new("RegExp", a => JsDyn.Construct(typeof(JsRegExp), a), o => o is JsRegExp);
    public static readonly JsBuiltinCtor Promise = new("Promise", a => JsDyn.Construct(typeof(JsPromise<object?>), a), o => o is IJsPromise);
    public static readonly JsBuiltinCtor Error = new("Error", a => new JsError(Arg(a, 0) is { } m and not JsNull ? Js.ToStr(m) : "", Arg(a, 1)), o => o is JsError);
    public static readonly JsBuiltinCtor TypeError = new("TypeError", a => new JsError.TypeError(Msg(a)), o => o is JsError.TypeError);
    public static readonly JsBuiltinCtor RangeError = new("RangeError", a => new JsError.RangeError(Msg(a)), o => o is JsError.RangeError);
    public static readonly JsBuiltinCtor SyntaxError = new("SyntaxError", a => new JsError.SyntaxError(Msg(a)), o => o is JsError.SyntaxError);
    public static readonly JsBuiltinCtor ReferenceError = new("ReferenceError", a => new JsError.ReferenceError(Msg(a)), o => o is JsError.ReferenceError);
    private static string Msg(object?[] a) => Arg(a, 0) is { } m and not JsNull ? Js.ToStr(m) : "";

    /// <summary>The built-in constructor of a built-in object (<c>x.constructor</c>), else null.</summary>
    public static JsBuiltinCtor? Of(object o)
    {
        switch (o)
        {
            case JsObject or IJsAbsent:
                return Object;   // (object literals: compiled literal classes implement IJsAbsent)
            case JsDate:
                return Date;
            case JsRegExp:
                return RegExp;
            case IJsPromise:
                return Promise;
            case JsError e:
                var t = e.GetType();
                return t == typeof(JsError) ? Error : t == typeof(JsError.TypeError) ? TypeError : t == typeof(JsError.RangeError) ? RangeError
                    : t == typeof(JsError.SyntaxError) ? SyntaxError : t == typeof(JsError.ReferenceError) ? ReferenceError : null;
        }
        if (JsDyn.IsGeneric(o, typeof(JsArray<>)))
            return Array;
        if (JsDyn.IsGeneric(o, typeof(JsMap<,>)))
            return Map;
        if (JsDyn.IsGeneric(o, typeof(JsSet<>)))
            return Set;
        return null;
    }
}
