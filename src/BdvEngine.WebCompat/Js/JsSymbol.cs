namespace BdvEngine.Js;

/// <summary>
/// A JS symbol (tsnet): <c>Symbol(desc)</c> makes a new one each call, <c>Symbol.for(k)</c> one per registry key.
/// Symbols are compared by reference. As a property key a symbol is its <see cref="Key"/>: a string no JS string key can
/// be (it starts with U+E000), so it lives next to string keys in records / extra-key tables, while Object.keys, for…in
/// and JSON skip it and spread / Object.assign / getOwnPropertySymbols see it.
/// </summary>
public sealed class JsSymbol : IJsToString
{
    public const char Mark = '';
    private static int _next;
    private static readonly Dictionary<string, JsSymbol> _byKey = new();
    private static readonly Dictionary<string, JsSymbol> _registry = new();
    /// <summary><c>sym.description</c> (undefined for <c>Symbol()</c>).</summary>
    public string? description
    {
        get;
    }
    /// <summary>The property key standing for this symbol.</summary>
    public string Key
    {
        get;
    }
    private readonly string? _registryKey;

    private JsSymbol(string? description, string id, string? registryKey = null)
    {
        this.description = description;
        _registryKey = registryKey;
        Key = Mark + id + ":" + description;
        lock (_byKey)
            _byKey[Key] = this;
    }
    private static string NextId() => "@" + System.Threading.Interlocked.Increment(ref _next);

    /// <summary><c>Symbol(desc)</c>.</summary>
    public static JsSymbol Make(object? desc = null) => new(desc is null ? null : Js.ToStr(desc), NextId());
    /// <summary><c>Symbol.for(key)</c>: the registry's symbol for that key (made on first use).</summary>
    public static JsSymbol @for(object? key)
    {
        var k = Js.ToStr(key);
        lock (_registry)
        {
            if (!_registry.TryGetValue(k, out var s))
                _registry[k] = s = new JsSymbol(k, "for:" + k, k);
            return s;
        }
    }
    /// <summary><c>Symbol.keyFor(sym)</c>: its registry key, or undefined.</summary>
    public static string? keyFor(object? sym) => sym is JsSymbol s ? s._registryKey : throw new JsError.TypeError($"{Js.ToStr(sym)} is not a symbol");

    // the well-known symbols (tsnet compiles the members named by them to fixed C# members: __iterator, __toPrimitive …)
    public static readonly JsSymbol iterator = new("Symbol.iterator", "wk");
    public static readonly JsSymbol asyncIterator = new("Symbol.asyncIterator", "wk");
    private static readonly JsSymbol _toPrimitive = new("Symbol.toPrimitive", "wk"), _toStringTag = new("Symbol.toStringTag", "wk");
    /// <summary>Set once a program names Symbol.toPrimitive / Symbol.toStringTag: until then conversions skip the lookup.</summary>
    public static volatile bool ToPrimitiveUsed, ToStringTagUsed;
    public static JsSymbol toPrimitive
    {
        get
        {
            ToPrimitiveUsed = true;
            return _toPrimitive;
        }
    }
    public static readonly JsSymbol hasInstance = new("Symbol.hasInstance", "wk");
    public static JsSymbol toStringTag
    {
        get
        {
            ToStringTagUsed = true;
            return _toStringTag;
        }
    }

    /// <summary>An object's <c>[Symbol.toPrimitive](hint)</c> result, when it has that method.</summary>
    public static bool TryToPrimitive(object o, string hint, out object? result)
    {
        result = null;
        if (!ToPrimitiveUsed || o is not IJsObject j || !j.__tryGet(_toPrimitive.Key, out var f) || f is null or JsNull)
            return false;
        if (f is not Delegate)
            throw new JsError.TypeError("Symbol.toPrimitive is not a function");
        result = JsDyn.Call(f, hint);
        if (result is IJsObject)
            throw new JsError.TypeError("Cannot convert object to primitive value");
        return true;
    }
    /// <summary>An object's <c>[Symbol.toStringTag]</c> when it is a string, else null.</summary>
    public static string? TagOf(object o) => ToStringTagUsed && o is IJsObject j && j.__tryGet(_toStringTag.Key, out var t) && t is string s ? s : null;

    public string toString() => "Symbol(" + description + ")";
    public override string ToString() => toString();

    /// <summary>A property key of any key value (ToPropertyKey): a symbol's <see cref="Key"/>, else the string.</summary>
    public static string KeyOf(object? k) => k is JsSymbol s ? s.Key : JsKeys.Key(k);
    public static bool IsKey(string k) => k.Length > 0 && k[0] == Mark;
    /// <summary>The symbol a symbol key stands for.</summary>
    public static JsSymbol? FromKey(string k)
    {
        lock (_byKey)
            return _byKey.TryGetValue(k, out var s) ? s : null;
    }
}

public static class JsSymbols
{
    private static readonly Dictionary<Type, List<string>> _fields = new();
    /// <summary>A compiled class's fields named by symbols (`[KEY] = v`): own symbol keys of its instances.</summary>
    public static void DeclareFields(Type t, params string[] keys)
    {
        lock (_fields)
            _fields[t] = keys.ToList();
    }
    /// <summary><c>Object.getOwnPropertySymbols(o)</c>: the symbols of its own symbol-keyed properties, in insertion order.</summary>
    public static JsArray<object?> OwnSymbols(object? o)
    {
        var keys = new List<string>();
        OwnSymbolKeys(o, keys);
        var r = new JsArray<object?>();
        foreach (var k in keys)
        if (JsSymbol.FromKey(k) is { } s)
            r.push(s);
        return r;
    }
    /// <summary>The symbol keys (<see cref="JsSymbol.Key"/>) of an object's own properties.</summary>
    public static void OwnSymbolKeys(object? o, List<string> into)
    {
        if (o is IJsView v)
            o = v.Backing;
        if (o is JsRecord<object?> r)
        {
            r.SymbolKeys(into);
            return;
        }
        if (o is IJsSymbolKeys sk)
            sk.__symbolKeys(into);
        if (o != null && _fields.Count > 0)
            for (var t = o.GetType(); t != null && t != typeof(object); t = t.BaseType)
            {
                List<string>? fs;
                lock (_fields)
                    _fields.TryGetValue(t.IsGenericType ? t.GetGenericTypeDefinition() : t, out fs);
                if (fs != null)
                foreach (var k in fs)
                if (!into.Contains(k))
                    into.Add(k);
            }
        if (o is IJsAbsent ab && ab.__extBag is { } eb)
            eb.SymbolKeys(into);
        if (o != null && JsExpando.TryBag(o, out var bag))
            bag.SymbolKeys(into);
    }
    /// <summary>Copy <paramref name="src"/>'s own symbol-keyed properties to <paramref name="target"/> (spread / Object.assign).</summary>
    public static void CopySymbols(object target, object? src)
    {
        if (src is null)
            return;
        var keys = new List<string>();
        OwnSymbolKeys(src, keys);
        foreach (var k in keys)
            JsDyn.Set(target, k, JsDyn.Get(src, k));
    }
}

/// <summary>An object that keeps symbol-keyed properties outside its declared members (a literal's extra-key table).</summary>
public interface IJsSymbolKeys
{
    void __symbolKeys(List<string> into);
}
