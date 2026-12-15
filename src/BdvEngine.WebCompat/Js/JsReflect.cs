namespace BdvEngine.Js;

/// <summary>
/// <c>Reflect.*</c> (tsnet): the object operations as functions, over the same dynamic machinery as property access
/// (<see cref="JsDyn"/>), prototypes (<see cref="JsProtos"/>) and property definitions (<see cref="JsObj"/>).
/// </summary>
public static class JsReflect
{
    private static object Target(object? o, string fn) => o is null or JsNull or string or double or bool
        ? throw new JsError.TypeError($"Reflect.{fn} called on non-object") : o;
    private static string Key(object? k) => JsSymbol.KeyOf(k);

    public static bool has(object? o, object? key) => JsDyn.Has(Target(o, "has"), Key(key));
    public static object? get(object? o, object? key, object? receiver = null) => JsDyn.Get(Target(o, "get"), Key(key));
    public static bool set(object? o, object? key, object? value, object? receiver = null)
    {
        JsDyn.Set(Target(o, "set"), Key(key), value);
        return true;
    }
    public static bool deleteProperty(object? o, object? key) => JsDyn.Delete(Target(o, "deleteProperty"), Key(key));
    public static bool defineProperty(object? o, object? key, object? attributes)
    {
        JsObj.DefineProperty(Target(o, "defineProperty"), key, attributes);
        return true;
    }
    /// <summary>Own keys: strings (JS order), then symbols.</summary>
    public static JsArray<object?> ownKeys(object? o)
    {
        var t = Target(o, "ownKeys");
        var r = new JsArray<object?>();
        foreach (var k in JsObj.Keys(t))
            r.push(k);
        foreach (var s in JsSymbols.OwnSymbols(t))
            r.push(s);
        return r;
    }
    public static object? getPrototypeOf(object? o) => JsProtos.GetPrototypeOf(Target(o, "getPrototypeOf"));
    public static bool setPrototypeOf(object? o, object? proto)
    {
        JsProtos.SetPrototypeOf(Target(o, "setPrototypeOf"), proto);
        return true;
    }
    public static bool isExtensible(object? o) => JsObj.IsMarked(Target(o, "isExtensible"), "isExtensible");
    public static bool preventExtensions(object? o)
    {
        JsObj.Mark(Target(o, "preventExtensions"), "preventExtensions");
        return true;
    }
    /// <summary><c>Reflect.apply(f, thisArg, args)</c> (compiled functions do not read a dynamic <c>this</c>).</summary>
    public static object? apply(object? f, object? thisArg, object? args) => JsDyn.Call(f, JsArgs.Spread(args));
    public static object construct(object? ctor, object? args, object? newTarget = null) => JsDyn.Construct(ctor, JsArgs.Spread(args));
    public static object? getOwnPropertyDescriptor(object? o, object? key) => Descriptor(Target(o, "getOwnPropertyDescriptor"), Key(key));

    /// <summary><c>Object.getOwnPropertyDescriptor(o, k)</c>: <c>{ value, writable, enumerable, configurable }</c>, or
    /// <c>{ get, set, enumerable, configurable }</c> for an accessor; undefined when o has no own property k.</summary>
    public static object? Descriptor(object o, string k)
    {
        // a typed view of another object: that object's property
        if (o is IJsView view)
            return Descriptor(view.Backing, k);
        bool own = JsSymbol.IsKey(k) ? OwnSymbol(o, k) : JsDyn.HasOwn(o, k);
        if (!own)
            return null;
        bool frozen = JsObj.IsMarked(o, "isFrozen"), sealedO = JsObj.IsMarked(o, "isSealed");
        var a = JsPropAttrs.Of(o, k);
        bool en = (a & JsPropAttrs.A.Enumerable) != 0, conf = !sealedO && (a & JsPropAttrs.A.Configurable) != 0;
        if (o is JsRecord<object?> r && r.TryGetAccessor(k, out var acc))
            return JsObject.Of("get", acc.get, "set", acc.set, "enumerable", en, "configurable", conf);
        // (an accessor Object.defineProperty added beside a typed object: JsExpando)
        if (o is not JsRecord<object?> && JsExpando.TryBag(o, out var bag) && bag.TryGetAccessor(k, out var xacc))
            return JsObject.Of("get", xacc.get, "set", xacc.set, "enumerable", en, "configurable", conf);
        return JsObject.Of("value", JsDyn.Get(o, k), "writable", !frozen && (a & JsPropAttrs.A.Writable) != 0, "enumerable", en, "configurable", conf);
    }
    private static bool OwnSymbol(object o, string k)
    {
        var l = new List<string>();
        JsSymbols.OwnSymbolKeys(o, l);
        return l.Contains(k);
    }
}

/// <summary>
/// Property attributes set by <c>Object.defineProperty</c> (tsnet): a non-enumerable property is left out of
/// Object.keys / for…in / JSON / spread; writing a non-writable property through a dynamic write throws (modules are
/// strict); <c>getOwnPropertyDescriptor</c> reports them. Properties never defined this way are writable, enumerable and
/// configurable.
/// </summary>
public static class JsPropAttrs
{
    [Flags]
    public enum A
    {
        None = 0, Writable = 1, Enumerable = 2, Configurable = 4, All = 7
    }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, Dictionary<string, A>> _t = new();
    public static volatile bool Used;
    /// <summary>Was the property defined with attributes other than the defaults (a non-enumerable one is still own)?</summary>
    public static void Forget(object o, string key)
    {
        if (_t.TryGetValue(o, out var d))
            d.Remove(key);
    }
    public static bool Defined(object o, string key) => Used && _t.TryGetValue(o, out var d) && d.ContainsKey(key);
    public static A Of(object o, string key) => Used && _t.TryGetValue(o, out var d) && d.TryGetValue(key, out var a) ? a : A.All;
    public static void Define(object o, string key, bool existed, object? writable, object? enumerable, object? configurable, bool accessor)
    {
        var d = _t.GetOrCreateValue(o);
        var cur = existed ? (d.TryGetValue(key, out var c) ? c : A.All) : A.None;
        A Pick(A flag, object? v) => v is null ? cur & flag : Js.Truthy(v) ? flag : A.None;
        var a = Pick(A.Enumerable, enumerable) | Pick(A.Configurable, configurable) | (accessor && writable is not true ? A.None : Pick(A.Writable, writable));
        if (a == A.All)
        {
            d.Remove(key);
            return;
        }
        d[key] = a;
        Used = true;
    }
    /// <summary>Remove the non-enumerable keys of <paramref name="o"/> from <paramref name="keys"/> (from index <paramref name="start"/>).</summary>
    public static void FilterEnumerable(object o, List<string> keys, int start)
    {
        if (!Used || !_t.TryGetValue(o, out var d) || d.Count == 0)
            return;
        for (int i = keys.Count - 1; i >= start; i--)
        if (d.TryGetValue(keys[i], out var a) && (a & A.Enumerable) == 0)
            keys.RemoveAt(i);
    }
    public static void CheckWrite(object o, string key)
    {
        if (Used && _t.TryGetValue(o, out var d) && d.TryGetValue(key, out var a) && (a & A.Writable) == 0 && !(o is JsRecord<object?> r && r.TryGetAccessor(key, out _)))
            throw new JsError.TypeError($"Cannot assign to read only property '{key}' of object");
    }
}
