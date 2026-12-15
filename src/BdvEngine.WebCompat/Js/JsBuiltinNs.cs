using System.Reflection;

namespace BdvEngine.Js;

/// <summary>
/// A built-in namespace object used as a value (<c>const tools = [Math, JSON]</c>, <c>const c = console</c>, <c>m.max(1, 2)</c>
/// through it): its constants and functions read by name; each function is one delegate (<c>Math.max === Math.max</c>)
/// that calls the runtime's implementation with JS argument semantics. Compiled code calls the functions directly; this is
/// only what a dynamic value of the namespace sees.
/// </summary>
public sealed class JsBuiltinNs : IJsObject, IJsToString
{
    private readonly Type _impl;
    private readonly string _tag;
    private readonly Dictionary<string, object?> _members = new();
    private readonly HashSet<string> _names;
    public static readonly JsBuiltinNs Math = new(typeof(BdvEngine.Three.JsMath), "Math",
        "E LN10 LN2 LOG10E LOG2E PI SQRT1_2 SQRT2 abs acos acosh asin asinh atan atan2 atanh cbrt ceil clz32 cos cosh exp expm1 floor fround hypot imul log log10 log1p log2 max min pow random round sign sin sinh sqrt tan tanh trunc");
    public static readonly JsBuiltinNs JSON = new(typeof(JsJson), "JSON", "parse stringify");
    public static readonly JsBuiltinNs Console = new(typeof(JsConsole), "console", "log info debug error warn trace");
    public static readonly JsBuiltinNs Reflect = new(typeof(JsReflect), "Reflect",
        "has get set deleteProperty defineProperty ownKeys getPrototypeOf setPrototypeOf isExtensible preventExtensions apply construct getOwnPropertyDescriptor");
    private JsBuiltinNs(Type impl, string tag, string names)
    {
        _impl = impl;
        _tag = "Object [" + tag + "]";
        ToStringTag = tag;
        _names = new(names.Split(' '));
    }
    /// <summary>Its <c>Symbol.toStringTag</c>: <c>String(Math)</c> is "[object Math]".</summary>
    public string ToStringTag
    {
        get;
    }
    public string toString() => "[object " + ToStringTag + "]";

    public string? __className => _tag;
    // their own properties are not enumerable; ones a program adds are
    public void __keys(List<string> into)
    {
        lock (_members)
        foreach (var k in _members.Keys)
        if (!_names.Contains(k))
            into.Add(k);
    }
    /// <summary>All member names (its fields, properties and functions).</summary>
    public void AllKeys(List<string> into)
    {
        lock (_members)
        {
            foreach (var n in _names)
                into.Add(n);
            foreach (var k in _members.Keys)
            if (!_names.Contains(k))
                into.Add(k);
        }
    }
    public bool __tryGet(string key, out object? value)
    {
        lock (_members)
        {
            if (_members.TryGetValue(key, out value))
                return true;
            if (!_names.Contains(key))
            {
                value = null;
                return false;
            }
            // console.log & co.: the current function (`console.log = f` replaces it for every caller)
            if (this == Console)
            {
                value = JsConsole.Fn(key);
                return true;
            }
            const BindingFlags F = BindingFlags.Public | BindingFlags.Static;
            if (_impl.GetField(key, F) is { } f)
            {
                value = JsDyn.Box(f.IsLiteral ? f.GetRawConstantValue() : f.GetValue(null));
                _members[key] = value;
                return true;
            }
            if (_impl.GetProperty(key, F) is { } p)
            {
                value = JsDyn.Box(p.GetValue(null));
                return true;
            }
            var ms = _impl.GetMethods(F).Where(m => m.Name == key && !m.IsGenericMethodDefinition && !m.GetParameters().Any(p => p.ParameterType.IsByRefLike)).ToArray();   // (span overloads: compiled calls only)
            if (ms.Length == 0)
            {
                value = null;
                return false;
            }
            Func<JsArray<object?>, object?> fn = ([JsRest] JsArray<object?> a) => Invoke(ms, a);
            _members[key] = value = fn;
            return true;
        }
    }
    public bool __trySet(string key, object? value)
    {
        if (this == Console && _names.Contains(key) && value is Action<JsArray<object?>> f)
        {
            JsConsole.SetFn(key, f);
            return true;
        }
        lock (_members)
            _members[key] = value;
        return true;
    }

    private static object? Invoke(MethodInfo[] ms, JsArray<object?> a)
    {
        var args = new object?[a.Count];
        for (int i = 0; i < args.Length; i++)
            args[i] = a[i];
        // exact arity, then a params array, then fewer / more arguments (defaults / ignored)
        foreach (var pass in new[] { 0, 1, 2 })
            foreach (var m in ms)
            {
                var ps = m.GetParameters();
                bool isParams = ps.Length > 0 && ps[^1].IsDefined(typeof(ParamArrayAttribute), false);
                if (pass == 0 && (ps.Length != args.Length || isParams))
                    continue;
                if (pass == 1 && !isParams)
                    continue;
                var conv = new object?[ps.Length];
                bool ok = true;
                for (int i = 0; i < ps.Length && ok; i++)
                {
                    var pt = ps[i].ParameterType;
                    if (isParams && i == ps.Length - 1)
                    {
                        var el = pt.GetElementType()!;
                        var rest = Array.CreateInstance(el, System.Math.Max(0, args.Length - i));
                        for (int k = i; k < args.Length; k++)
                            rest.SetValue(JsDyn.CoerceTo(el, args[k]), k - i);
                        conv[i] = rest;
                        continue;
                    }
                    if (i >= args.Length)
                    {
                        if (ps[i].HasDefaultValue)
                            conv[i] = ps[i].DefaultValue;
                        else if (!pt.IsValueType || Nullable.GetUnderlyingType(pt) != null)
                            conv[i] = pt == typeof(double) ? double.NaN : null;
                        else if (pt == typeof(double))
                            conv[i] = double.NaN;
                        else
                            ok = false;
                        continue;
                    }
                    try
                    {
                        conv[i] = JsDyn.CoerceTo(pt, args[i] is JsNull ? null : args[i]);
                    }
                    catch (JsError) { ok = false; }
                }
                if (!ok)
                    continue;
                try
                {
                    return JsDyn.Box(m.Invoke(null, conv));
                }
                catch (TargetInvocationException e) when (e.InnerException != null) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw(); }
            }
        throw new JsError.TypeError($"tsnet: no overload of {ms[0].Name} takes these {args.Length} argument(s)");
    }
}

public static class JsObjectTag
{
    /// <summary><c>Object.prototype.toString.call(v)</c>: "[object Tag]" — the value's built-in kind (or Symbol.toStringTag).</summary>
    public static string Of(object? v) => "[object " + Tag(v) + "]";
    private static string Tag(object? v)
    {
        switch (v)
        {
            case null:
                return "Undefined";
            case JsNull:
                return "Null";
            case string:
                return "String";
            case double or int or float or long or uint:
                return "Number";
            case bool:
                return "Boolean";
            case Delegate or Type or JsClassValue:
                return "Function";
            case JsBuiltinNs ns:
                return ns.ToStringTag;
            case JsDate:
                return "Date";
            case JsRegExp:
                return "RegExp";
            case JsError:
                return "Error";
            case IJsPromise:
                return "Promise";
            case BdvEngine.Three.TypedArray ta:
                return ta.GetType().Name is var n && n.EndsWith("Array") ? n : "Object";
            case IJsArray:
                return "Array";
            case IJsGen:
                return "Generator";
            case IJsAsyncIterBoxed:
                return "AsyncGenerator";
        }
        if (JsSymbol.TagOf(v) is { } tag)
            return tag;
        var t = v.GetType();
        if (t.IsGenericType)
        {
            var g = t.GetGenericTypeDefinition();
            if (g == typeof(BdvEngine.Three.JsMap<,>))
                return "Map";
            if (g == typeof(BdvEngine.Three.JsSet<>))
                return "Set";
        }
        if (v is IJsObject { __className: "DataView" })
            return "DataView";
        return "Object";
    }
}
