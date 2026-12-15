namespace BdvEngine.Js;

/// <summary>The hidden first parameter of a static method whose <c>this</c> is the class it was called on (tsnet: static
/// <c>this</c> in a class with subclasses — <c>Child.describe()</c> passes <c>typeof(Child)</c>).</summary>
[AttributeUsage(AttributeTargets.Parameter)]
public sealed class JsThisClassAttribute : Attribute
{
}

/// <summary>
/// Static properties a subclass owns because JS code assigned them through it (<c>Sub.n = 1</c>, or <c>++this.n</c> in an
/// inherited static method called as <c>Sub.inc()</c>): JS gives the subclass constructor its own property while the
/// base keeps its value. C# statics are shared, so those values live here, by class; reads through the subclass find them
/// first (walking up to the class that declares the static).
/// </summary>
public static class JsStatics
{
    private static readonly Dictionary<(Type, string), object?> _own = new();

    public static bool TryGetOwn(Type t, string key, out object? v)
    {
        lock (_own)
            return _own.TryGetValue((t, key), out v);
    }
    /// <summary><c>X.key</c> where key is declared on <paramref name="declaring"/> (an ancestor of X): X's own value, an
    /// intermediate class's, else the declaring class's (<paramref name="inherited"/>).</summary>
    public static T Get<T>(Type x, Type declaring, string key, T inherited)
    {
        for (var t = x; t != null && t != declaring; t = t.BaseType)
            if (TryGetOwn(t, key, out var v))
                return JsDyn.Coerce<T>(v);
        return inherited;
    }
    /// <summary><c>X.key = v</c> through a subclass: X's own property from now on.</summary>
    public static T Set<T>(Type x, string key, T v)
    {
        lock (_own)
            _own[(x, key)] = v;
        return v;
    }
    /// <summary>Does class <paramref name="t"/> own a static that JS code gave it (Object.hasOwn / keys)?</summary>
    public static IEnumerable<string> OwnKeys(Type t)
    {
        lock (_own)
            return _own.Keys.Where(k => k.Item1 == t).Select(k => k.Item2).ToList();
    }
}
