using System.Diagnostics;
using System.Text.Json.Nodes;

namespace BdvEngine.Js;

/// <summary>
/// The run-time side of graceful engine gaps (see <see cref="JsGapSite"/>): what the compiled code at a gap site calls. Each
/// helper counts the hit, then does what JavaScript would do with what is really there (an expando property, a method found
/// by reflection, an implicit conversion) or throws JS's own error when nothing fits.
/// </summary>
public static class JsGaps
{
    /// <summary>Count a hit and pass <paramref name="v"/> through (the receiver of a dynamic read / write / call).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static T At<T>(JsGapSite s, T v)
    {
        s.Hit();
        return v;
    }

    /// <summary>Count a hit; the value is undefined (a missing global, namespace or export read as a value).</summary>
    public static object? Undefined(JsGapSite s)
    {
        s.Hit();
        return null;
    }

    /// <summary><c>o.name(…args)</c> where the engine has no such method (or no overload taking these arguments): a method
    /// found at run time (reflection, an expando function, a delegate member), else <c>TypeError: o.name is not a
    /// function</c> — thrown only now, when the call runs, like a browser.</summary>
    public static object? CallMethod(JsGapSite s, object? o, string name, params object?[] args)
    {
        s.Hit();
        if (o is null or JsNull)
            throw Fail(s, new JsError.TypeError($"Cannot read properties of {(o is JsNull ? "null" : "undefined")} (reading '{name}')"));
        var r = JsDyn.CallMethodCore(o, name, args, out bool missing);
        if (!missing)
            return r;
        // JS ignores extra arguments: an engine method of that name taking fewer (`window.open(url, '_blank')`)
        if (args.Length > 0 && HasMethodNamed(o, name))
            for (int n = args.Length - 1; n >= 0 && missing; n--)
                r = JsDyn.CallMethodCore(o, name, args[..n], out missing);
        if (!missing)
        {
            s.Outcome ??= $"called {JsDyn.Describe(o)}.{name} without its extra arguments";
            return r;
        }
        // an engine list (List<T>, T[]) with a JS array method the binding lacks: the method of a JS copy (writes are lost)
        if (o is System.Collections.IList list and not IJsArray)
        {
            var copy = new JsArray<object?>();
            foreach (var x in list)
                copy.push(JsDyn.Box(x));
            r = JsDyn.CallMethodCore(copy, name, args, out missing);
            if (!missing)
            {
                s.Outcome ??= $"ran on a JS copy of the engine list {JsDyn.Describe(o)}";
                return r;
            }
        }
        throw Fail(s, new JsError.TypeError($"{s.Text} is not a function"));
    }
    private static bool HasMethodNamed(object o, string name)
    {
        foreach (var m in (o as Type ?? o.GetType()).GetMethods())
        if (m.Name == name)
            return true;
        return false;
    }

    /// <summary><c>o.name?.(…args)</c> at a gap site: undefined when the object has no such member (no call, no error).</summary>
    public static object? CallMethodOpt(JsGapSite s, object? o, string name, params object?[] args)
    {
        s.Hit();
        if (o is null or JsNull)
            throw Fail(s, new JsError.TypeError($"Cannot read properties of {(o is JsNull ? "null" : "undefined")} (reading '{name}')"));
        if (JsDyn.Get(o, name) is null or JsNull)
            return null;
        var r = JsDyn.CallMethodCore(o, name, args, out bool missing);
        if (missing)
            throw Fail(s, new JsError.TypeError($"{s.Text} is not a function"));
        return r;
    }

    /// <summary><c>f(…args)</c> of a value tsnet cannot call statically: <c>TypeError: f is not a function</c> when it is not one.</summary>
    public static object? Call(JsGapSite s, object? f, params object?[] args)
    {
        s.Hit();
        return CallValue(s, f, args);
    }
    /// <summary><see cref="Call"/> of a value whose read already counted the hit (a missing global / export called).</summary>
    public static object? CallValue(JsGapSite s, object? f, params object?[] args)
    {
        if (f is not Delegate)
            throw Fail(s, new JsError.TypeError($"{s.Text} is not a function"));
        return JsDyn.Call(f, args);
    }

    /// <summary><c>new X(…args)</c> of an engine type that is missing, abstract, or has no constructor taking the arguments:
    /// a constructor found at run time, else <c>TypeError: X is not a constructor</c>.</summary>
    public static object Construct(JsGapSite s, object? ctor, params object?[] args)
    {
        s.Hit();
        if (ctor is not Type and not JsClassValue)
            throw Fail(s, new JsError.TypeError($"{s.Text} is not a constructor"));
        try
        {
            return JsDyn.Construct(ctor, args);
        }
        catch (JsError.TypeError e) { throw Fail(s, e); }
    }

    /// <summary>A value converted to <typeparamref name="T"/> at run time (a conversion tsnet cannot make statically: a number
    /// for a <c>CanvasStyle</c>, a TS object for an engine class): implicit operators, materialised views, delegates; a
    /// <c>TypeError</c> when it really cannot be one.</summary>
    public static T Coerce<T>(JsGapSite s, object? v)
    {
        s.Hit();
        try
        {
            return JsDyn.Coerce<T>(v);
        }
        catch (Exception e) when (e is JsError or InvalidCastException)
        {
            throw Fail(s, new JsError.TypeError($"{JsDyn.Describe(v)} cannot be used as {JsDyn.Pretty(typeof(T))} ({s.Member})"));
        }
    }

    /// <summary>A key the engine type lacks in an object literal given to the engine (<c>new X({ …, extra: 1 })</c>): set as
    /// an expando property of the created object, which is returned.</summary>
    public static T Put<T>(JsGapSite s, T o, string key, object? value)
    {
        s.Hit();
        if (o != null)
            JsDyn.Set(o, key, value);
        return o;
    }

    /// <summary><c>{ ...src }</c> in an object literal given to the engine: src's own enumerable keys set on the created
    /// object (declared members through it, the rest as expandos), which is returned.</summary>
    public static T Spread<T>(JsGapSite s, T o, object? src)
    {
        s.Hit();
        if (o == null || src is null or JsNull)
            return o;
        foreach (var k in JsObj.Keys(src))
            JsDyn.Set(o, k, JsDyn.Get(src, k));
        return o;
    }

    /// <summary>A write the engine refuses (a member read-only in the engine): the value is evaluated and dropped, like a
    /// write to a non-writable property in sloppy-mode JavaScript; the site says so.</summary>
    public static T IgnoredWrite<T>(JsGapSite s, T value)
    {
        s.Hit();
        s.Outcome ??= "write ignored: " + s.Member + " is read-only in the engine";
        return value;
    }

    /// <summary>Count a hit and throw (a construct only run time can refuse: an unresolvable worker module …).</summary>
    public static T Throw<T>(JsGapSite s, string message)
    {
        s.Hit();
        throw Fail(s, new JsError.TypeError(message));
    }

    /// <summary>An engine method used as a function value where tsnet could not type it: a function calling it by name.</summary>
    public static Func<JsArray<object?>, object?> Method(JsGapSite s, object? recv, string name)
    {
        s.Hit();
        return ([JsRest] JsArray<object?> a) => CallMethod(s, recv, name, a.ToArray());
    }

    /// <summary><c>console.name(…)</c> the runtime does not implement (table, group, time, count, assert, dir …): an
    /// approximation (dir / table / group print their arguments, time / count print Node-style lines, assert prints on failure).</summary>
    public static void Console(JsGapSite s, string name, params object?[] args)
    {
        s.Hit();
        string label = args.Length > 0 && args[0] != null ? Js.ToStr(args[0]) : "default";
        switch (name)
        {
            case "table":
            case "dir":
            case "dirxml":
            case "group":
            case "groupCollapsed":
                if (args.Length > 0)
                    JsConsole.log(args);
                break;
            case "assert":
                if (args.Length == 0 || !Js.Truthy(args[0]))
                    JsConsole.error(args.Length > 1 ? ["Assertion failed:", .. args[1..]] : ["Assertion failed"]);
                break;
            case "count":
                lock (_counts)
                {
                    _counts[label] = _counts.GetValueOrDefault(label) + 1;
                    JsConsole.log($"{label}: {_counts[label]}");
                }
                break;
            case "countReset":
                lock (_counts)
                    _counts.Remove(label);
                break;
            case "time":
                lock (_timers)
                    _timers[label] = JsDate.performanceNow();
                break;
            case "timeLog":
            case "timeEnd":
                double t0;
                lock (_timers)
                {
                    if (!_timers.TryGetValue(label, out t0))
                        break;
                    if (name == "timeEnd")
                        _timers.Remove(label);
                }
                JsConsole.log($"{label}: {JsNumber.ToString(Math.Round((JsDate.performanceNow() - t0) * 1000) / 1000)}ms");
                break;
            default:
                s.Outcome ??= $"console.{name} ignored";
                break;
        }
    }
    private static readonly Dictionary<string, int> _counts = new();
    private static readonly Dictionary<string, double> _timers = new();

    private static Exception Fail(JsGapSite s, JsError e)
    {
        s.Outcome = $"{e.name}: {e.message}";
        JsDiag.GapOutcome(s);
        return e;
    }
}
