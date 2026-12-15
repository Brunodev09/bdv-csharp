using System.Runtime.CompilerServices;
using BdvEngine.Three;

namespace BdvEngine.Js;

/// <summary>A generated class some of whose members can become accessor properties (tsnet compiles the members that
/// <c>Object.defineProperty</c> may target as get / set slots + a stored value).</summary>
public interface IJsDefine
{
    /// <summary>Define member <paramref name="key"/>: an accessor (getter / setter functions, either may be null; an existing
    /// accessor keeps the half not given) or, with <paramref name="hasValue"/>, a data property holding <paramref name="value"/>.
    /// False when this class has no such definable member.</summary>
    bool __define(string key, object? getter, object? setter, bool hasValue, object? value);
}

/// <summary><c>Object.*</c> statics and object-shape helpers over <see cref="IJsObject"/>.</summary>
public static class JsObj
{
    /// <summary>JS <c>Object.defineProperty(o, key, descriptor)</c>: <c>get</c> / <c>set</c> make an accessor property,
    /// <c>value</c> a data property (writable / enumerable / configurable are not enforced). Works on dynamic objects and on
    /// the generated classes whose members the compiler saw targeted (IJsDefine); returns <paramref name="o"/>.</summary>
    public static T DefineProperty<T>(T o, object? key, object? descriptor)
    {
        if (o is null || o is string || o is double || o is bool)
            throw new JsError.TypeError("Object.defineProperty called on non-object");
        if (descriptor is not IJsObject d)
            throw new JsError.TypeError("Property description must be an object: " + Js.ToStr(descriptor));
        string k = JsKeys.Key(key);
        object? Field(string name) => d.__tryGet(name, out var v) && v is not null && v is not JsNull ? v : null;
        var getter = Field("get");
        var setter = Field("set");
        bool hasValue = d.__tryGet("value", out var value) && !(d is not JsRecord<object?> && value == null && !HasKey(d, "value"));
        if ((getter != null || setter != null) && hasValue)
            throw new JsError.TypeError("Invalid property descriptor. Cannot both specify accessors and a value or writable attribute");
        if (getter is not null and not Delegate)
            throw new JsError.TypeError("Getter must be a function: " + Js.ToStr(getter));
        if (setter is not null and not Delegate)
            throw new JsError.TypeError("Setter must be a function: " + Js.ToStr(setter));
        object obj = o;
        // its attributes (writable / enumerable / configurable): recorded — missing ones are false for a new property
        // (existence without running getters: a record's key; a typed object's members are taken as existing)
        {
            bool existed = obj is JsRecord<object?> er ? er.has(k) : obj is IJsObject || JsPropAttrs.Defined(obj, k);
            // (an accessor with a setter takes writes — through the setter)
            JsPropAttrs.Define(obj, k, existed, setter != null ? true : Field("writable") ?? (d.__tryGet("writable", out var wv) ? wv : null), d.__tryGet("enumerable", out var ev) ? ev : null,
                d.__tryGet("configurable", out var cv) ? cv : null, getter != null || setter != null);
        }
        if (obj is IJsDefine def && def.__define(k, getter, setter, hasValue, value))
            return o;
        if (obj is JsRecord<object?> rec)
        {
            if (getter != null || setter != null)
                rec.__defineAccessor(k, getter, setter);
            else
                rec.__defineValue(k, hasValue ? value : null);
            return o;
        }
        // a typed view of another object (`spec as unknown as BDef`): the property is the viewed object's
        if (obj is IJsView view)
        {
            DefineProperty(view.Backing, key, descriptor);
            return o;
        }
        if (getter == null && setter == null)
        {
            if (hasValue)
                JsDyn.Set(obj, k, value);
            return o;
        }
        // a key the object's class does not declare (or an engine object's): an accessor among its added properties
        if (!(obj is IJsObject io && io.__tryGet(k, out _)))
        {
            JsExpando.BagOf(obj).__defineAccessor(k, getter, setter);
            return o;
        }
        throw new JsError.TypeError($"tsnet: Object.defineProperty cannot make '{k}' of a {JsDyn.Describe(obj)} an accessor (only members the compiler saw targeted, and dynamic objects)");
    }
    /// <summary>JS <c>Object.defineProperties(o, { key: descriptor, … })</c>.</summary>
    public static T DefineProperties<T>(T o, object? props)
    {
        if (props is not IJsObject p)
            throw new JsError.TypeError("Property description must be an object");
        var keys = new List<string>();
        JsKeys.Own(p, keys);
        foreach (var k in keys)
        {
            p.__tryGet(k, out var d);
            DefineProperty(o, k, d);
        }
        return o;
    }
    private static bool HasKey(IJsObject o, string key)
    {
        var l = new List<string>();
        o.__keys(l);
        return l.Contains(key);
    }

    /// <summary>A getter returning a value captured now (spreading an object with accessors copies their values).</summary>
    public static Func<T> Getter<T>(T v) => () => v;

    public static T Mark<T>(T o, string how)
    {
        if (o is null || o is string || o is double || o is bool)
            return o;
        var level = how == "freeze" ? "frozen" : how == "seal" ? "sealed" : "nonext";
        JsObjMarks.Marks.AddOrUpdate(o, level);
        return o;
    }
    /// <summary>isFrozen / isSealed / isExtensible (primitives are frozen and sealed and not extensible).</summary>
    public static bool IsMarked(object? o, string what)
    {
        if (o is null || o is JsNull || o is string || o is double || o is bool)
            return what != "isExtensible";
        bool has = JsObjMarks.Marks.TryGetValue(o, out var level);
        return what switch
        {
            "isFrozen" => has && level == "frozen",
            "isSealed" => has && (level == "frozen" || level == "sealed"),
            _ => !has,
        };
    }

    private static IJsObject? AsObj(object? o) => o as IJsObject;

    /// <summary>The entries of an engine string-keyed bag (three's <c>defines</c>, <c>uniforms</c>, <c>attributes</c>,
    /// <c>userData</c>) seen as a JS object; null when <paramref name="o"/> is not one.</summary>
    private static List<KeyValuePair<string, object?>>? BagEntries(object? o)
    {
        if (o is IJsObject)
            return null;
        if (o is IDictionary<string, object?> g)
            return g.ToList();
        // a class value: its own static fields (JS static fields are own enumerable properties; methods / accessors are not)
        if (o is Type t)
            return t.GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly)
            .Where(f => !f.Name.StartsWith("__") && !f.IsLiteral).Select(f => new KeyValuePair<string, object?>(f.Name.TrimStart('@'), JsDyn.Box(f.GetValue(null))))
            .Concat(JsStatics.OwnKeys(t).Select(k => { JsStatics.TryGetOwn(t, k, out var v); return new KeyValuePair<string, object?>(k, JsDyn.Box(v)); })).ToList();
        if (o is BdvEngine.Three.Uniforms u)
            return u.Select(kv => new KeyValuePair<string, object?>(kv.Key, kv.Value)).ToList();   // material.uniforms
        if (o is System.Collections.IDictionary d)
        {
            var l = new List<KeyValuePair<string, object?>>();
            foreach (System.Collections.DictionaryEntry kv in d)
            if (kv.Key is string k)
                l.Add(new(k, kv.Value));
            return l;
        }
        return null;
    }

    public static JsArray<string> Keys(object? o)
    {
        var r = new JsArray<string>();
        if (o is string s)
        {
            for (int i = 0; i < s.Length; i++)
                r.push(JsNumber.ToString(i));
            return r;
        }
        if (AsObj(o) is { } j)
        {
            var l = new List<string>();
            JsKeys.Own(j, l);
            foreach (var k in l)
                r.push(k);
        }
        else if (BagEntries(o) is { } b)
        foreach (var kv in b)
            r.push(kv.Key);
        return r;
    }
    public static JsArray<V> Values<V>(object? o)
    {
        var r = new JsArray<V>();
        if (o is string s)
        {
            foreach (var ch in s)
                r.push(JsDyn.Coerce<V>(ch.ToString()));
            return r;
        }
        if (AsObj(o) is { } j)
        {
            var l = new List<string>();
            JsKeys.Own(j, l);
            foreach (var k in l)
            {
                j.__tryGet(k, out var v);
                r.push(JsDyn.Coerce<V>(v));
            }
        }
        else if (BagEntries(o) is { } b)
        foreach (var kv in b)
            r.push(JsDyn.Coerce<V>(kv.Value));
        return r;
    }
    public static JsArray<JsArray<U>> Entries<U>(object? o)
    {
        var r = new JsArray<JsArray<U>>();
        if (o is string s)
        {
            for (int i = 0; i < s.Length; i++)
                r.push(JsArray<U>.Of(JsDyn.Coerce<U>(JsNumber.ToString(i)), JsDyn.Coerce<U>(s[i].ToString())));
            return r;
        }
        if (AsObj(o) is { } j)
        {
            var l = new List<string>();
            JsKeys.Own(j, l);
            foreach (var k in l)
            {
                j.__tryGet(k, out var v);
                r.push(JsArray<U>.Of(JsDyn.Coerce<U>(k), JsDyn.Coerce<U>(v)));
            }
        }
        else if (BagEntries(o) is { } b)
        foreach (var kv in b)
            r.push(JsArray<U>.Of(JsDyn.Coerce<U>(kv.Key), JsDyn.Coerce<U>(kv.Value)));
        return r;
    }
    /// <summary><c>Object.fromEntries(pairs)</c>.</summary>
    public static JsRecord<V> FromEntries<V>(IEnumerable<JsArray<object?>> pairs)
    {
        var r = new JsRecord<V>();
        foreach (var p in pairs)
            r.set(Js.ToStr(p[0]), JsDyn.Coerce<V>(p[1]));
        return r;
    }
    public static JsRecord<V> FromEntries<V>(IEnumerable<JsArray<V>> pairs)
    {
        var r = new JsRecord<V>();
        foreach (var p in pairs)
            r.set(Js.ToStr(p[0]), p[1]);
        return r;
    }
    /// <summary><c>Object.assign(target, ...sources)</c> through IJsObject (generated classes / records / dynamic objects).</summary>
    public static object? Assign(object? target, params object?[] sources)
    {
        if (target == null || target is JsNull)
            throw new JsError.TypeError("Cannot convert undefined or null to object");
        if (AsObj(target) is not { } t)
        {
            // an engine object (an element, three's uniforms, a userData bag): assign key by key through its members
            if (target is BdvEngine.Three.Uniforms un)
            {
                foreach (var s0 in sources)
                if (s0 != null)
                    un.assign(s0);
                return target;
            }
            foreach (var s in sources)
            {
                if (AsObj(s) is not { } so)
                    continue;
                var l = new List<string>();
                JsKeys.OwnAll(so, l);
                foreach (var k in l)
                {
                    so.__tryGet(k, out var v);
                    JsDyn.Set(target, k, v);
                }
            }
            return target;
        }
        foreach (var s in sources)
        {
            if (AsObj(s) is not { } so)
                continue;
            var l = new List<string>();
            JsKeys.OwnAll(so, l);
            foreach (var k in l)
            {
                so.__tryGet(k, out var v);
                if (!t.__trySet(k, v))
                    JsExpando.Set(t, k, v);
            }
        }
        return target;
    }
    /// <summary><c>{ ...src, k: v }</c> for dynamic objects.</summary>
    public static JsObject SpreadInto(object? src, JsObject lit)
    {
        var r = new JsObject();
        if (AsObj(src) is { } so)
        {
            var l = new List<string>();
            JsKeys.OwnAll(so, l);
            foreach (var k in l)
            {
                so.__tryGet(k, out var v);
                r.set(k, v);
            }
        }
        foreach (var kv in lit)
            r.set(kv.Key, kv.Value);
        return r;
    }
    /// <summary><c>{ ...typed }</c>: the source's own keys beyond its type's declared members (<paramref name="declared"/>) —
    /// excess properties of a literal, added properties — written to the literal under construction (JS copies every own
    /// key). Returns the keys, in order, for the literal's key order.</summary>
    public static string[] SpreadExtras(object target, object? src, string[] declared)
    {
        if (AsObj(src) is not { } so)
            return Array.Empty<string>();
        var keys = new List<string>();
        JsKeys.OwnAll(so, keys);
        var copied = new List<string>();
        foreach (var k in keys)
        {
            if (Array.IndexOf(declared, k) >= 0)
                continue;
            so.__tryGet(k, out var v);
            if (v == null && !so.__tryGet(k, out _) && JsExpando.TryGet(so, k, out var xv))
                v = xv;
            JsDyn.Set(target, k, v);
            copied.Add(k);
        }
        return copied.ToArray();
    }
    /// <summary>Is member <paramref name="key"/> of a spread source absent (a materialised copy lacking it)?</summary>
    public static bool Gone(object? src, string key) => src is IJsAbsent a ? a.__gone(key)
        // a live view: the member is absent when its object does not have it
        : src is IJsView v && !v.Backing.__tryGet(key, out _) && !JsExpando.TryGet(v.Backing, key, out _);
    /// <summary><c>{ …, ...src, … }</c> where src's keys are only known at run time (a record, a dynamic object): every own
    /// key of src is written to the literal under construction (declared members typed, the others into its extra-key
    /// bag). Returns the keys, in order, for the literal's key order.</summary>
    public static string[] SpreadInto(object target, object? src)
    {
        if (src is string str)
        {
            // a string spreads its characters (code points) by index
            var ks = new List<string>();
            int n = 0;
            for (int i = 0; i < str.Length; i++)
            {
                var ch = char.IsHighSurrogate(str[i]) && i + 1 < str.Length && char.IsLowSurrogate(str[i + 1]) ? str.Substring(i++, 2) : str[i].ToString();
                var k = JsNumber.ToString(n++);
                ks.Add(k);
                JsDyn.Set(target, k, ch);
            }
            return ks.ToArray();
        }
        if (AsObj(src) is not { } so)
            return Array.Empty<string>();
        var keys = new List<string>();
        JsKeys.OwnAll(so, keys);
        foreach (var k in keys)
        {
            so.__tryGet(k, out var v);
            JsDyn.Set(target, k, v);
        }
        return keys.ToArray();
    }
    /// <summary>Object rest in destructuring (<c>const { a, ...rest } = o</c>).</summary>
    public static JsObject Rest(object? src, string[] used)
    {
        var r = new JsObject();
        if (AsObj(src) is { } so)
        {
            var l = new List<string>();
            JsKeys.OwnAll(so, l);
            foreach (var k in l)
            if (Array.IndexOf(used, k) < 0)
            {
                so.__tryGet(k, out var v);
                r.set(k, v);
            }
        }
        return r;
    }
    public static JsRecord<V> RestRecord<V>(JsRecord<V> src, params string[] used)
    {
        var r = new JsRecord<V>();
        foreach (var kv in src)
        if (Array.IndexOf(used, kv.Key) < 0)
            r.set(kv.Key, kv.Value);
        return r;
    }
    /// <summary><c>for (const k in o)</c> on an object.</summary>
    public static IEnumerable<string> ForIn(object? o)
    {
        if (o is IJsArray a)
        {
            for (int i = 0; i < a.Count; i++)
                yield return JsNumber.ToString(i);
            yield break;
        }
        if (AsObj(o) is { } j)
        {
            var l = new List<string>();
            JsKeys.Own(j, l);
            foreach (var k in l)
                yield return k;
        }
    }
    /// <summary><c>structuredClone(v)</c> (deep copy through JSON-like structure; generated classes re-materialise).</summary>
    public static T StructuredClone<T>(T value) => (T)CloneValue(value, new Dictionary<object, object>(ReferenceEqualityComparer.Instance))!;
    private static object? CloneValue(object? v, Dictionary<object, object> seen)
    {
        switch (v)
        {
            case null:
            case JsNull:
            case string:
            case double:
            case bool:
            case int:
                return v;
            case Delegate:
                throw new JsError("could not be cloned.") { name = "DataCloneError" };
        }
        if (seen.TryGetValue(v, out var done))
            return done;
        var t = v.GetType();
        if (v is JsDate dt)
        {
            var d = new JsDate(dt.getTime());
            seen[v] = d;
            return d;
        }
        if (v is IJsArray a && t.IsGenericType && t.GetGenericTypeDefinition() == typeof(JsArray<>))
        {
            var r = (IJsArray)Activator.CreateInstance(t)!;
            seen[v] = r;
            for (int i = 0; i < a.Count; i++)
                r.AddBoxed(CloneValue(a.GetBoxed(i), seen));
            return r;
        }
        if (t.IsGenericType && (t.GetGenericTypeDefinition() == typeof(BdvEngine.Three.JsMap<,>) || t.GetGenericTypeDefinition() == typeof(BdvEngine.Three.JsSet<>)))
        {
            var r = Activator.CreateInstance(t)!;
            seen[v] = r;
            bool isMap = t.GetGenericTypeDefinition() == typeof(BdvEngine.Three.JsMap<,>);
            var add = isMap ? t.GetMethod("set")! : t.GetMethod("add")!;
            foreach (var item in (System.Collections.IEnumerable)v)
            {
                if (isMap)
                {
                    var it = item.GetType();
                    add.Invoke(r, new[] { CloneValue(it.GetProperty("Key")!.GetValue(item), seen), CloneValue(it.GetProperty("Value")!.GetValue(item), seen) });
                }
                else
                    add.Invoke(r, new[] { CloneValue(item, seen) });
            }
            return r;
        }
        if (v is IJsObject o)
        {
            // plain data objects clone to plain objects (class instances lose their class, like JS)
            var r = new JsObject();
            seen[v] = r;
            var keys = new List<string>();
            JsKeys.Own(o, keys);
            foreach (var k in keys)
            {
                o.__tryGet(k, out var x);
                if (x is Delegate)
                    throw new JsError("could not be cloned.") { name = "DataCloneError" };
                r.set(k, CloneValue(x, seen));
            }
            return v is JsObject ? r : JsMaterialize.TryMaterialize(t, r) ?? r;   // (r is never null)
        }
        return v;
    }
}

/// <summary>Properties added to generated objects that their class does not declare (the rare TS pattern of writing an
/// optional interface member through a class that lacks it).</summary>
public static class JsExpando
{
    private static readonly ConditionalWeakTable<object, JsObject> _t = new();
    // set once the first expando is created: until then a lookup (every miss of a dynamic read on a class instance) is free
    private static volatile bool _used;
    // the page's window is the global object: its added properties are globalThis's (JsGlobal.Props)
    private static bool Find(object o, out JsObject bag)
    {
        if (o is BdvEngine.Dom.Window)
        {
            bag = JsGlobal.Props;
            return true;
        }
        if (!_used)
        {
            bag = null!;
            return false;
        }
        return _t.TryGetValue(o, out bag!);
    }
    public static T Get<T>(object o, string key) => TryGet(o, key, out var v) ? JsDyn.Coerce<T>(v) : default!;
    public static void Set(object o, string key, object? v) => BagOf(o).set(key, v);
    /// <summary>The properties added to <paramref name="o"/>, if any were (not the global object's).</summary>
    public static bool TryBag(object o, out JsObject bag)
    {
        if (!_used || o is BdvEngine.Dom.Window)
        {
            bag = null!;
            return false;
        }
        return _t.TryGetValue(o, out bag!) && bag.Count > 0;
    }
    /// <summary>A property JS code added to <paramref name="o"/>; on the global object (the page's window) also the web API
    /// constructors (<c>window.AudioContext</c>: <see cref="JsGlobal.Ctor"/>) unless a script replaced them.</summary>
    public static bool TryGet(object o, string key, out object? v)
    {
        v = null;
        if (Find(o, out var bag) && bag.TryGetValue(key, out v))
            return true;
        if (o is BdvEngine.Dom.Window && JsGlobal.Ctor(key) is { } t)
        {
            v = t;
            return true;
        }
        return false;
    }
    /// <summary>A function converted to another delegate type keeps the properties set on it (a callable object:
    /// <c>Object.assign(fn, { stats })</c>): the new delegate shares the original's bag.</summary>
    public static T Share<T>(T fresh, object? original) where T : class
    {
        if (_used && fresh != null && original != null && _t.TryGetValue(original, out var bag))
            _t.AddOrUpdate(fresh, bag);
        return fresh!;
    }
    /// <summary>The properties JS code added to an engine object (created on first use).</summary>
    public static JsObject BagOf(object o)
    {
        if (o is BdvEngine.Dom.Window)
            return JsGlobal.Props;
        _used = true;
        return _t.GetOrCreateValue(o);
    }
}

/// <summary>JS <c>new Proxy(target, handler)</c>: property reads, writes, <c>in</c>, <c>delete</c> and key listing run the
/// handler's traps (<c>get(target, key, receiver)</c>, <c>set(target, key, value, receiver)</c>, <c>has</c>,
/// <c>deleteProperty</c>, <c>ownKeys</c>); without a trap the operation goes to the target. A compiled TS type seen over it
/// is a live view (JsMaterialize), so typed reads reach the traps too.</summary>
public sealed class JsProxy : IJsObject
{
    public readonly object? Target;
    private readonly object? _get, _set, _has, _delete, _ownKeys;
    public JsProxy(object? target, object? handler)
    {
        if (target is null or string or double or bool)
            throw new JsError.TypeError("Cannot create proxy with a non-object as target or handler");
        if (handler is not IJsObject h)
            throw new JsError.TypeError("Cannot create proxy with a non-object as target or handler");
        Target = target;
        object? Trap(string n) => h.__tryGet(n, out var f) && f is Delegate ? f : null;
        _get = Trap("get");
        _set = Trap("set");
        _has = Trap("has");
        _delete = Trap("deleteProperty");
        _ownKeys = Trap("ownKeys");
    }
    public string? __className => Target is IJsObject j ? j.__className : null;
    public void __keys(List<string> into)
    {
        if (_ownKeys != null)
        {
            foreach (var k in JsDyn.Iterate(JsDyn.Call(_ownKeys, Target)))
            if (k is string s)
                into.Add(s);
            return;
        }
        if (Target is IJsObject j)
            JsKeys.Own(j, into);
    }
    public bool __tryGet(string key, out object? value)
    {
        if (_get != null)
        {
            value = JsDyn.Call(_get, Target, key, this);
            return true;
        }
        value = Target is IJsObject j ? (j.__tryGet(key, out var v) ? v : null) : JsDyn.Get(Target, key);
        return value != null;
    }
    public bool __trySet(string key, object? value)
    {
        if (_set != null)
        {
            if (!Js.Truthy(JsDyn.Call(_set, Target, key, value, this)))
                throw new JsError.TypeError($"'set' on proxy: trap returned falsish for property '{key}'");
            return true;
        }
        JsDyn.Set(Target, key, value);
        return true;
    }
    /// <summary><c>key in proxy</c>.</summary>
    public bool Has(string key) => _has != null ? Js.Truthy(JsDyn.Call(_has, Target, key)) : JsDyn.Has(Target, key);
    /// <summary><c>delete proxy[key]</c>.</summary>
    public bool Delete(string key) => _delete != null ? Js.Truthy(JsDyn.Call(_delete, Target, key)) : JsDyn.Delete(Target, key);
}

/// <summary>JS <c>DataView</c> over a buffer (tsnet: a typed array stands in for the ArrayBuffer — <c>new ArrayBuffer(n)</c> is a
/// Uint8Array): get/set of 8–64-bit integers and floats at byte offsets, big-endian unless <c>littleEndian</c>; reads and
/// writes go to the buffer's storage (shared with every typed array over it).</summary>
public sealed class JsDataView : IJsObject
{
    private readonly Array _store;
    private readonly int _off;
    public readonly object buffer;
    public readonly double byteOffset, byteLength;
    public JsDataView(object? buffer, double byteOffset = 0, double byteLength = double.NaN)
    {
        if (buffer is not TypedArray ta)
            throw new JsError.TypeError("First argument to DataView constructor must be an ArrayBuffer");
        var (store, baseOff, bytes) = TypedArray.StorageOf(ta);
        int off = double.IsNaN(byteOffset) ? 0 : (int)byteOffset;
        if (off < 0 || off > bytes)
            throw new JsError.RangeError($"Start offset {off} is outside the bounds of the buffer");
        int len = double.IsNaN(byteLength) ? bytes - off : (int)byteLength;
        if (len < 0 || off + len > bytes)
            throw new JsError.RangeError("Invalid DataView length " + len);
        _store = store;
        _off = baseOff + off;
        this.buffer = TypedArray.BufferOf(ta);
        this.byteOffset = off;
        this.byteLength = len;
    }
    private Span<byte> At(double o, int n)
    {
        int i = (int)o;
        if (o < 0 || i != o || i + n > byteLength)
            throw new JsError.RangeError("Offset is outside the bounds of the DataView");
        return System.Runtime.InteropServices.MemoryMarshal.CreateSpan(ref System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(_store), _off + i), n);
    }
    private static Span<byte> Order(Span<byte> s, bool le)
    {
        if (le != BitConverter.IsLittleEndian)
            s.Reverse();
        return s;
    }
    private T Get<T>(double o, bool le) where T : unmanaged
    {
        Span<byte> tmp = stackalloc byte[System.Runtime.CompilerServices.Unsafe.SizeOf<T>()];
        At(o, tmp.Length).CopyTo(tmp);
        return System.Runtime.InteropServices.MemoryMarshal.Read<T>(Order(tmp, le));
    }
    private void Set<T>(double o, T v, bool le) where T : unmanaged
    {
        Span<byte> tmp = stackalloc byte[System.Runtime.CompilerServices.Unsafe.SizeOf<T>()];
        System.Runtime.InteropServices.MemoryMarshal.Write(tmp, in v);
        Order(tmp, le).CopyTo(At(o, tmp.Length));
    }
    public double getInt8(double o) => (sbyte)At(o, 1)[0];
    public double getUint8(double o) => At(o, 1)[0];
    public double getInt16(double o, bool littleEndian = false) => Get<short>(o, littleEndian);
    public double getUint16(double o, bool littleEndian = false) => Get<ushort>(o, littleEndian);
    public double getInt32(double o, bool littleEndian = false) => Get<int>(o, littleEndian);
    public double getUint32(double o, bool littleEndian = false) => Get<uint>(o, littleEndian);
    public double getFloat32(double o, bool littleEndian = false) => Get<float>(o, littleEndian);
    public double getFloat64(double o, bool littleEndian = false) => Get<double>(o, littleEndian);
    public void setInt8(double o, double v) => At(o, 1)[0] = unchecked((byte)Js.ToInt32(v));
    public void setUint8(double o, double v) => At(o, 1)[0] = unchecked((byte)Js.ToInt32(v));
    public void setInt16(double o, double v, bool littleEndian = false) => Set(o, unchecked((short)Js.ToInt32(v)), littleEndian);
    public void setUint16(double o, double v, bool littleEndian = false) => Set(o, unchecked((ushort)Js.ToInt32(v)), littleEndian);
    public void setInt32(double o, double v, bool littleEndian = false) => Set(o, Js.ToInt32(v), littleEndian);
    public void setUint32(double o, double v, bool littleEndian = false) => Set(o, Js.ToUint32(v), littleEndian);
    public void setFloat32(double o, double v, bool littleEndian = false) => Set(o, (float)v, littleEndian);
    public void setFloat64(double o, double v, bool littleEndian = false) => Set(o, v, littleEndian);
    public string? __className => "DataView";
    public void __keys(List<string> into)
    {
    }
    public bool __tryGet(string key, out object? value)
    {
        value = key switch
        {
            "buffer" => buffer,
            "byteOffset" => byteOffset,
            "byteLength" => byteLength,
            _ => null
        };
        return value != null;
    }
    public bool __trySet(string key, object? value) => false;
}

/// <summary>The global object (<c>globalThis</c>; the page's <c>window</c> in a web app): the properties scripts add to it
/// (<c>(window as any).game = g</c>, <c>(globalThis as Record&lt;string, unknown&gt;).dbg = …</c>) live in <see cref="Props"/>,
/// shared by every way of reaching it.</summary>
public static class JsGlobal
{
    public static readonly JsObject Props = new();
    /// <summary>The web API constructors a compiled page can reach as properties of the global object (<c>window.AudioContext</c>,
    /// <c>'ResizeObserver' in window</c>, <c>(window as any).OffscreenCanvas</c>): name → the engine class as a JS value
    /// (its <see cref="Type"/>), null when the engine has none (<c>window.webkitAudioContext</c> is undefined, as in Chrome).
    /// tsnet registers the lib.dom constructors the engine implements (<c>__Program.__GlobalCtor</c>).</summary>
    public static Func<string, Type?>? CtorResolver;
    public static Type? Ctor(string name) => CtorResolver?.Invoke(name);
    /// <summary><c>globalThis</c> outside a web page (tests, workers): the dynamic object over <see cref="Props"/>.</summary>
    public static object This => Props;
}

/// <summary>Argument-list helpers (spreads into console.log / Math.max).</summary>
public static class JsArgs
{
    public static object?[] Build(params object?[][] parts) => parts.SelectMany(p => p).ToArray();
    /// <summary>The receiver of <c>Array.prototype.m.call(x, …)</c>: an array as is, else an array-like (a string, an object
    /// with <c>length</c> and index keys) as a new array.</summary>
    public static object ArrayLike(object? o)
    {
        if (o is IJsArray)
            return o;
        if (o is null or JsNull)
            throw new JsError.TypeError("Array.prototype method called on null or undefined");
        var r = new JsArray<object?>();
        if (o is string s)
        {
            foreach (var ch in s)
                r.push(ch.ToString());
            return r;
        }
        int n = (int)Js.ToNumber(JsDyn.Get(o, "length"));
        for (int i = 0; i < n; i++)
            r.push(JsDyn.Get(o, JsNumber.ToString(i)));
        return r;
    }
    /// <summary>A function's <c>arguments</c> from its parameters as passed (before defaults apply): the required ones, the
    /// optional ones up to the last one given, then a rest parameter's elements (<paramref name="rest"/>: the last value is
    /// the rest array).</summary>
    public static JsArray<object?> Arguments(int required, bool rest, params object?[] ps)
    {
        int nFixed = rest ? ps.Length - 1 : ps.Length;
        var restArr = rest ? ps[^1] as IJsArray : null;
        int count = Math.Min(required, nFixed);
        if (restArr is { Count: > 0 })
            count = nFixed;
        else
        for (int i = required; i < nFixed; i++)
        if (ps[i] != null)
            count = i + 1;
        var r = new JsArray<object?>();
        for (int i = 0; i < count; i++)
            r.push(JsDyn.Box(ps[i]));
        if (restArr != null)
        for (int i = 0; i < restArr.Count; i++)
            r.push(JsDyn.Box(restArr.GetBoxed(i)));
        return r;
    }
    /// <summary>JS-level arguments of a call forwarded from a C# signature whose last parameter is a packed rest array:
    /// the fixed ones, then the rest array's elements (what <c>f(a, ...rest)</c> passes).</summary>
    public static object?[] Spread(object? rest, params object?[] fixedArgs)
    {
        if (rest is not IJsArray r)
            return rest == null ? fixedArgs : [.. fixedArgs, rest];
        var all = new object?[fixedArgs.Length + r.Count];
        fixedArgs.CopyTo(all, 0);
        for (int i = 0; i < r.Count; i++)
            all[fixedArgs.Length + i] = r.GetBoxed(i);
        return all;
    }
    public static IEnumerable<T> Concat<T>(params IEnumerable<T>[] parts) => parts.SelectMany(p => p);
    /// <summary>Evaluate a spread tuple once inside an argument list: <c>f(JsArgs.Bind(t, out var a)[0], a[1])</c>.</summary>
    public static T Bind<T>(T value, out T bound)
    {
        bound = value;
        return value;
    }
}

/// <summary>Typed-array helpers.</summary>
public static class JsTyped
{
    /// <summary><c>ta.set(src, offset)</c> with a source known only at run time (loaded data: a JS array, a typed array or an
    /// array-like object): its elements converted with ToNumber; V8's RangeError when they do not fit.</summary>
    public static void SetFrom(TypedArray target, object? src, double offset = 0)
    {
        double o = double.IsNaN(offset) ? 0 : Math.Truncate(offset);
        if (o < 0)
            throw new JsError.RangeError("offset is out of bounds");
        if (src == null || src is JsNull)
            throw new JsError.TypeError("Cannot convert undefined or null to object");
        int off = (int)Math.Min(o, int.MaxValue);
        if (src is TypedArray ta)
        {
            if ((long)off + ta.length > target.length)
                throw new JsError.RangeError("offset is out of bounds");
            target.set(ta, off);
            return;
        }
        var vals = new List<double>();
        if (src is System.Collections.IEnumerable en && src is not string)
        foreach (var x in en)
            vals.Add(Js.ToNumber(x));
        else if (src is IJsObject ao)
        {
            int n = (int)Math.Max(0, Math.Min(int.MaxValue, Js.ToNumber(JsDyn.Get(ao, "length")) is var l && double.IsNaN(l) ? 0 : Math.Truncate(l)));
            for (int i = 0; i < n; i++)
                vals.Add(Js.ToNumber(JsDyn.Get(ao, (double)i)));
        }
        if ((long)off + vals.Count > target.length)
            throw new JsError.RangeError("offset is out of bounds");
        target.set(vals, off);
    }
    /// <summary>Element read where undefined matters (<c>ta[i] ?? x</c>): null when the index is out of range or not an integer.</summary>
    public static double? getN(TypedArray a, double index)
    {
        int i = (int)index;
        return (uint)i < (uint)a.length && i == index ? a[i] : null;
    }
    public static Float32Array FromFloat32Array(JsArray<double> a) => new(a.ToArray());
    public static Float64Array FromFloat64Array(JsArray<double> a) => new(a.ToArray());
    public static Uint16Array FromUint16Array(JsArray<double> a) => new(a.ToArray());
    public static Float32Array FromFloat32Array(TypedArray a) => new(a);
    public static Float64Array FromFloat64Array(TypedArray a) => new(a.ToDoubleArray());
    public static double indexOf(TypedArray a, double v)
    {
        for (int i = 0; i < a.length; i++)
        if (a[i] == v)
            return i;
        return -1;
    }
    /// <summary>A typed array's elements as a JS number array (a copy; typed-array methods run on it).</summary>
    public static JsArray<double> ToArray(TypedArray a)
    {
        var r = new JsArray<double>(a.length);
        for (int i = 0; i < a.length; i++)
            r.push(a[i]);
        return r;
    }
    /// <summary>A new typed array of the same kind as <paramref name="like"/> holding <paramref name="values"/> (stored with the kind's conversion).</summary>
    public static TypedArray Like(TypedArray like, JsArray<double> values)
    {
        var r = like.CloneEmpty(values.Count);
        for (int i = 0; i < values.Count; i++)
            r[i] = values[i];
        return r;
    }
    /// <summary>In-place results (sort/reverse) copied back into the typed array.</summary>
    /// <summary><c>new T(x)</c> / <c>new T(buffer, byteOffset, length)</c> with an argument known only at run time (a
    /// union / any / a constructor value): a number is a length; a typed array is copied element by element (JS's
    /// typed-array argument — an ArrayBuffer, which tsnet stands in with its owning typed array, is ambiguous here and is
    /// taken as that array, unless an offset or length is given: then the result is a view over it); a JS array, an
    /// iterable or an array-like object is copied with ToNumber; null / undefined give an empty array.</summary>
    public static T New<T>(object? a, object? byteOffset = null, object? length = null) where T : TypedArray
    {
        var empty = (T)Activator.CreateInstance(typeof(T), 0)!;
        a = a is IJsView v ? v.Backing : a;
        switch (a)
        {
            case null:
            case JsNull:
                return empty;
            case double d:
                {
                    if (d < 0 || d != Math.Floor(d) || d > int.MaxValue)
                        throw new JsError.RangeError("Invalid typed array length: " + Js.ToStr(d));
                    return (T)empty.CloneEmpty((int)d);
                }
            case int i:
                return (T)empty.CloneEmpty(i);
            case TypedArray ta:
                if (byteOffset != null || length != null)
                    return TypedArray.FromBuffer<T>(ta, byteOffset == null ? 0 : JsDyn.ToNumber(byteOffset), length == null || length is JsNull ? double.NaN : JsDyn.ToNumber(length));
                {
                    var r = (T)empty.CloneEmpty(ta.length);
                    for (int k = 0; k < ta.length; k++)
                        r[k] = ta[k];
                    return r;
                }
            case string s:
                return (T)empty.CloneEmpty(0);
            case JsDataView dv:
                return TypedArray.FromBuffer<T>(dv.buffer, (byteOffset == null ? 0 : JsDyn.ToNumber(byteOffset)), length == null ? double.NaN : JsDyn.ToNumber(length));
        }
        if (a is IJsArray ja)
        {
            var r = (T)empty.CloneEmpty(ja.Count);
            for (int k = 0; k < ja.Count; k++)
                r[k] = JsDyn.ToNumber(ja.GetBoxed(k));
            return r;
        }
        if (a is System.Collections.IEnumerable en)
        {
            var l = new List<double>();
            foreach (var x in en)
                l.Add(JsDyn.ToNumber(x));
            var r = (T)empty.CloneEmpty(l.Count);
            for (int k = 0; k < l.Count; k++)
                r[k] = l[k];
            return r;
        }
        if (a is IJsObject o && o.__tryGet("length", out var lv))
        {
            int n = (int)Math.Max(0, JsDyn.ToNumber(lv));
            var r = (T)empty.CloneEmpty(n);
            for (int k = 0; k < n; k++)
                r[k] = o.__tryGet(k.ToString(System.Globalization.CultureInfo.InvariantCulture), out var ev) ? JsDyn.ToNumber(ev) : double.NaN;
            return r;
        }
        return empty;
    }
    public static T CopyBack<T>(T target, JsArray<double> values) where T : TypedArray
    {
        for (int i = 0; i < values.Count && i < target.length; i++)
            target[i] = values[i];
        return target;
    }
}

/// <summary>Extra array statics used by compiled code.</summary>
public static partial class JsArrayExt
{
    /// <summary><c>arr.flat(depth)</c> on any (nested, dynamic) array.</summary>
    public static JsArray<T> flatDepth<T>(object? a, double depth)
    {
        var r = new JsArray<T>();
        void Rec(object? x, double d)
        {
            foreach (var e in JsDyn.Iterate(x))
            {
                if (e is IJsArray && d >= 1)
                    Rec(e, d - 1);
                else
                    r.push(JsDyn.Coerce<T>(e));
            }
        }
        Rec(a, double.IsNaN(depth) ? 0 : Math.Truncate(depth));
        return r;
    }
    /// <summary><c>arr.flat()</c> for an array of arrays.</summary>
    public static JsArray<T> flat<T>(JsArray<JsArray<T>> a)
    {
        var r = new JsArray<T>();
        foreach (var x in a)
        if (x != null)
            r.__addAll(x);
        return r;
    }
    /// <summary><c>arr.entries()</c>: [index, value] tuples with C# element type U.</summary>
    public static JsIterator<JsArray<U>> entries<T, U>(JsArray<T> a) => JsIterator.From(EntriesSeq<T, U>(a));
    private static IEnumerable<JsArray<U>> EntriesSeq<T, U>(JsArray<T> a)
    {
        for (int i = 0; i < a.Count; i++)
            yield return JsArray<U>.Of((U)(object)(double)i, (U)(object?)a[i]!);
    }
    public static JsArray<T> flatDyn<T>(object? a)
    {
        var r = new JsArray<T>();
        foreach (var x in JsDyn.Iterate(a))
        {
            if (x is IJsArray)
            foreach (var y in JsDyn.Iterate(x))
                r.push(JsDyn.Coerce<T>(y));
            else
                r.push(JsDyn.Coerce<T>(x));
        }
        return r;
    }
    public static double unshiftAll<T>(this JsArray<T> a, IEnumerable<T> items) => a.unshift(items.ToArray());
}

/// <summary>Object.freeze / seal / preventExtensions bookkeeping (writes are not blocked: documented deviation).</summary>
public static partial class JsObjMarks
{
    internal static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, string> Marks = new();
}
/// <summary>Record helpers emitted by the compiler.</summary>
public static class JsRecordExt
{
    /// <summary><c>rec[k]</c> for a value-type V where "missing" must stay distinguishable (<c>rec[k] ?? d</c>).</summary>
    public static V? getN<V>(this JsRecord<V> r, string key) where V : struct => r.TryGetValue(key, out var v) ? v : null;
    public static V? getN<V>(this JsRecord<V> r, double key) where V : struct => r.TryGetValue(JsRecordKeys.Key(key), out var v) ? v : null;
    public static object? getAny<V>(this JsRecord<V> r, string key) => r.TryGetValue(key, out var v) ? v : null;
    /// <summary>Literal builders: <c>{ a: 1, [k]: 2, ...other }</c> as a record.</summary>
    public static JsRecord<V> __set<V>(this JsRecord<V> r, string key, V value)
    {
        r.set(key, value);
        return r;
    }
    public static JsRecord<V> __assign<V>(this JsRecord<V> r, JsRecord<V>? src) => r.AssignFrom(src);
    public static JsRecord<V> __assignAny<V>(this JsRecord<V> r, object? src)
    {
        if (src is string)
        {
            JsObj.SpreadInto(r, src);
            return r;
        }   // a string spreads its characters by index
        if (src is IJsObject o)
        {
            var l = new List<string>();
            JsKeys.OwnAll(o, l);
            foreach (var k in l)
            {
                o.__tryGet(k, out var v);
                r.set(k, JsDyn.Coerce<V>(v));
            }
        }
        return r;
    }
}

/// <summary>A compiled module (its <c>__Module</c> static class) seen as a JS module namespace object — exports by name,
/// functions as delegates. Reflection-based: the rare soft-link pattern <c>(ns as any)[name]</c>.</summary>
public sealed class JsModuleRef : IJsObject
{
    private static readonly Dictionary<Type, JsModuleRef> _cache = new();
    private readonly Type _t;
    // the compiled export table (tsnet emits __export / __exportNames for modules used as namespace objects:
    // every exported value, re-exports included); reflection over __Module is the fallback
    private readonly Func<string, object?>? _export;
    private readonly string[]? _names;
    private readonly Dictionary<string, object?> _values = new();
    private JsModuleRef(Type t)
    {
        _t = t;
        var em = t.GetMethod("__export", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static, new[] { typeof(string) });
        if (em != null)
            _export = (Func<string, object?>)Delegate.CreateDelegate(typeof(Func<string, object?>), em);
        _names = t.GetField("__exportNames", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)?.GetValue(null) as string[];
    }
    public static JsModuleRef Of(Type t)
    {
        lock (_cache)
        {
            if (!_cache.TryGetValue(t, out var r))
                _cache[t] = r = new JsModuleRef(t);
            return r;
        }
    }
    public string? __className => "[Module: null prototype]";
    public void __keys(List<string> into)
    {
        if (_names != null)
        {
            into.AddRange(_names.OrderBy(n => n, StringComparer.Ordinal));
            return;
        }
        foreach (var f in _t.GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
        if (!f.Name.StartsWith("__"))
            into.Add(f.Name.TrimStart('@'));
        foreach (var m in _t.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly))
        if (!m.Name.StartsWith("__") && !m.IsSpecialName && !into.Contains(m.Name))
            into.Add(m.Name);
        into.Sort(string.CompareOrdinal);
    }
    public bool __tryGet(string key, out object? value)
    {
        if (_export != null)
        {
            if (Array.IndexOf(_names!, key) < 0)
            {
                value = null;
                return false;
            }
            // functions keep one identity (ns.f === ns.f); variables are read live
            if (_values.TryGetValue(key, out value))
                return true;
            value = _export(key);
            if (value is Delegate)
                _values[key] = value;
            return true;
        }
        var f = _t.GetField(key, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
        if (f != null)
        {
            value = JsDyn.Box(f.GetValue(null));
            return true;
        }
        var m = _t.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static).FirstOrDefault(x => x.Name == key && !x.IsGenericMethodDefinition);
        if (m != null)
        {
            var types = m.GetParameters().Select(p => p.ParameterType).Append(m.ReturnType).ToArray();
            value = Delegate.CreateDelegate(System.Linq.Expressions.Expression.GetDelegateType(types), m);
            return true;
        }
        value = null;
        return false;
    }
    public bool __trySet(string key, object? value) => false;
}
