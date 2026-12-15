using System.Linq.Expressions;

namespace BdvEngine.Js;

/// <summary>
/// The receiver of a call for functions that read a dynamic <c>this</c> (tsnet: a <c>function</c> expression using
/// <c>this</c> outside the forms bound at compile time). The caller that knows the receiver — <c>o.f()</c> on a dynamic
/// object, <c>f.call(x)</c> / <c>apply</c> / <c>bind</c> — sets it just before the call; the function takes it on entry
/// (anything else: undefined, like a plain call in strict mode).
/// </summary>
public static class JsThis
{
    [ThreadStatic] private static object? _current;
    /// <summary>The receiver set for the call being entered (consumed: calls inside see their own).</summary>
    public static object? Take()
    {
        var c = _current;
        _current = null;
        return c;
    }

    /// <summary>Call <paramref name="f"/> (JS arguments) with <paramref name="thisArg"/> as its receiver.</summary>
    public static object? Call(object? f, object? thisArg, params object?[] args)
    {
        var prev = _current;
        _current = thisArg;
        try
        {
            return JsDyn.Call(f, args);
        }
        finally { _current = prev; }
    }
    /// <summary>Run a typed call with a receiver (<c>f.call(x, …)</c> / <c>f.apply(x, …)</c> compiled to a direct call).</summary>
    public static R Run<R>(object? thisArg, Func<R> call)
    {
        var prev = _current;
        _current = thisArg;
        try
        {
            return call();
        }
        finally { _current = prev; }
    }
    public static void Run(object? thisArg, Action call)
    {
        var prev = _current;
        _current = thisArg;
        try
        {
            call();
        }
        finally { _current = prev; }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, Func<Delegate, object?, Delegate>> _binders = new();
    /// <summary><c>f.bind(thisArg)</c>: a function of the same type that calls f with that receiver.</summary>
    public static T Bind<T>(T f, object? thisArg) where T : Delegate
    {
        if (f is null)
            return f!;
        var make = _binders.GetOrAdd(typeof(T), static t =>
        {
            var invoke = t.GetMethod("Invoke")!;
            var dP = Expression.Parameter(typeof(Delegate), "d");
            var thisP = Expression.Parameter(typeof(object), "self");
            var ps = invoke.GetParameters().Select(p => Expression.Parameter(p.ParameterType, p.Name)).ToArray();
            var setPrev = typeof(JsThis).GetMethod(nameof(Enter), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            var restore = typeof(JsThis).GetMethod(nameof(Exit), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            var prev = Expression.Variable(typeof(object), "prev");
            Expression call = Expression.Invoke(Expression.Convert(dP, t), ps);
            var result = invoke.ReturnType == typeof(void) ? null : Expression.Variable(invoke.ReturnType, "r");
            var body = Expression.Block(
                result == null ? new[] { prev } : new[] { prev, result },
                Expression.Assign(prev, Expression.Call(setPrev, thisP)),
                Expression.TryFinally(result == null ? call : Expression.Assign(result, call), Expression.Call(restore, prev)),
                result == null ? Expression.Empty() : result);
            var inner = Expression.Lambda(t, body, ps);
            return Expression.Lambda<Func<Delegate, object?, Delegate>>(inner, dP, thisP).Compile();
        });
        return (T)make(f, thisArg);
    }
    private static object? Enter(object? self)
    {
        var prev = _current;
        _current = self;
        return prev;
    }
    private static void Exit(object? prev) => _current = prev;
}

/// <summary>Replaceable-method slots (tsnet: a class method instances may replace, an optional method set at run time):
/// null = no own property (the prototype's method shows), <see cref="JsSlot{D}.Undefined"/> = an own property holding
/// undefined (`e.update = undefined`: it hides the prototype's method; calling it is JS's TypeError).</summary>
public static class JsSlot
{
    /// <summary>The slot as a JS value: the prototype's method when unset, undefined (null) when set to undefined.</summary>
    public static D? Read<D>(D? slot, D? proto) where D : class => slot == null ? proto : ReferenceEquals(slot, JsSlot<D>.Undefined) ? null : slot;
    /// <summary>The slot value for an assignment: undefined / null → the hiding marker, else the function.</summary>
    public static D Set<D>(object? v) where D : class => v == null || v is JsNull ? JsSlot<D>.Undefined : JsDyn.Coerce<D>(v);
}
/// <summary>See <see cref="JsSlot"/>: one marker delegate per delegate type, which throws JS's TypeError when called.</summary>
public static class JsSlot<D> where D : class
{
    public static readonly D Undefined = Make();
    private static D Make()
    {
        if (!typeof(Delegate).IsAssignableFrom(typeof(D)))
            return null!;
        var inv = typeof(D).GetMethod("Invoke")!;
        var ps = inv.GetParameters().Select(p => System.Linq.Expressions.Expression.Parameter(p.ParameterType, p.Name)).ToArray();
        var ctor = typeof(JsError.TypeError).GetConstructor(new[] { typeof(string) })!;
        var body = System.Linq.Expressions.Expression.Throw(System.Linq.Expressions.Expression.New(ctor, System.Linq.Expressions.Expression.Constant("this method is not a function (it was set to undefined)")), inv.ReturnType);
        return (D)(object)System.Linq.Expressions.Expression.Lambda(typeof(D), body, ps).Compile();
    }
}
