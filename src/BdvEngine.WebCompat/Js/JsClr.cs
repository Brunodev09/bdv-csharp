using System.Collections;

namespace BdvEngine.Js;

/// <summary>
/// Helpers tsnet's engine binding emits where TypeScript sees a web / three.js API and the engine's C# member differs in
/// representation: engine collections (<c>List&lt;T&gt;</c>, <c>T[]</c>, <c>IList&lt;T&gt;</c>) used as JS arrays, string-keyed
/// engine dictionaries (<c>geometry.attributes</c>, <c>uniforms</c>, <c>userData</c>) read with JS "missing key =
/// undefined" semantics, and casts of dynamic values to engine types.
/// </summary>
public static class JsClr
{
    // ── engine lists as JS arrays ───────────────────────────────────────────────────────────────

    /// <summary>One JS value given to a <c>params T[]</c> engine parameter (a dynamic argument): a one-element array, or the
    /// array itself when the value already is one.</summary>
    public static T[] ParamsOne<T>(object? v) => v is T[] a ? a : new[] { JsDyn.Coerce<T>(v) };
    public static int Count<T>(List<T> l) => l.Count;
    public static int Count<T>(T[] a) => a.Length;
    public static int Count<T>(IList<T> l) => l.Count;
    public static int Count<T>(IReadOnlyList<T> l) => l.Count;
    public static int Count<T>(IEnumerable<T> e) => e is ICollection<T> c ? c.Count : e is IReadOnlyCollection<T> r ? r.Count : e.Count();
    /// <summary><c>list.length = n</c> on an engine list (<c>lod.levels.length = 0</c>): truncates, or extends with
    /// undefined (default) elements, like a JS array; a fixed-size array (T[]) ignores it (a TypeError in strict JS is not
    /// what pages rely on). Returns the assigned value.</summary>
    public static object? SetCount(object list, object? n)
    {
        double d = JsDyn.ToNumber(n);
        if (d < 0 || d != Math.Floor(d) || d > int.MaxValue)
            throw new JsError.RangeError("Invalid array length");
        int k = (int)d;
        if (list is System.Collections.IList l && !l.IsFixedSize)
        {
            while (l.Count > k)
                l.RemoveAt(l.Count - 1);
            if (l.Count < k)
            {
                var et = list.GetType().IsGenericType ? list.GetType().GetGenericArguments()[0] : typeof(object);
                object? def = et.IsValueType ? Activator.CreateInstance(et) : null;
                while (l.Count < k)
                    l.Add(def);
            }
        }
        return n;
    }

    /// <summary><c>list[i]</c> with JS semantics: out of range / non-integral → undefined (default, NaN for double).</summary>
    public static T At<T>(List<T> l, double i)
    {
        int k = (int)i;
        return (uint)k < (uint)l.Count && k == i ? l[k] : JsArray<T>.Missing;
    }
    public static T At<T>(T[] l, double i)
    {
        int k = (int)i;
        return (uint)k < (uint)l.Length && k == i ? l[k] : JsArray<T>.Missing;
    }
    public static T At<T>(IList<T> l, double i)
    {
        int k = (int)i;
        return (uint)k < (uint)l.Count && k == i ? l[k] : JsArray<T>.Missing;
    }
    public static T At<T>(IReadOnlyList<T> l, double i)
    {
        int k = (int)i;
        return (uint)k < (uint)l.Count && k == i ? l[k] : JsArray<T>.Missing;
    }

    /// <summary>Iteration by index, re-reading the count every step (elements pushed during a <c>for…of</c> are
    /// visited, removals do not throw) — JS array iteration over an engine list.</summary>
    public static IEnumerable<T> Live<T>(List<T> l)
    {
        for (int i = 0; i < l.Count; i++)
            yield return l[i];
    }
    public static IEnumerable<T> Live<T>(T[] a)
    {
        for (int i = 0; i < a.Length; i++)
            yield return a[i];
    }
    public static IEnumerable<T> Live<T>(IList<T> l)
    {
        for (int i = 0; i < l.Count; i++)
            yield return l[i];
    }
    public static IEnumerable<T> Live<T>(IReadOnlyList<T> l)
    {
        for (int i = 0; i < l.Count; i++)
            yield return l[i];
    }

    /// <summary>A JS array copy of an engine list (JS array methods that do not mutate).</summary>
    public static JsArray<T> ToJs<T>(IEnumerable<T>? e) => e == null ? null! : new JsArray<T>(e);
    public static JsArray<TO> ToJs<TI, TO>(IEnumerable<TI>? e, Func<TI, TO> f)
    {
        if (e == null)
            return null!;
        var a = new JsArray<TO>();
        foreach (var x in e)
            a.push(f(x));
        return a;
    }
    public static T[] ToArray<T>(IEnumerable<T>? e) => e == null ? null! : e is JsArray<T> ja ? ja.ToArray() : e.ToArray();
    /// <summary>A params array built from spreads and single arguments (<c>el.append(...nodes, last)</c>): the parts in order.</summary>
    public static T[] Params<T>(params T[][] parts)
    {
        int n = 0;
        foreach (var p in parts)
            n += p.Length;
        var r = new T[n];
        int i = 0;
        foreach (var p in parts)
        {
            p.CopyTo(r, i);
            i += p.Length;
        }
        return r;
    }
    public static TO[] ToArray<TI, TO>(IEnumerable<TI>? e, Func<TI, TO> f) => e == null ? null! : e.Select(f).ToArray();
    public static List<T> ToList<T>(IEnumerable<T>? e) => e == null ? null! : new List<T>(e);
    public static List<TO> ToList<TI, TO>(IEnumerable<TI>? e, Func<TI, TO> f) => e == null ? null! : e.Select(f).ToList();

    /// <summary>A mutating JS array method on an engine list: run it on a JS copy, then write the result back (JS
    /// semantics exactly, e.g. V8's sort order).</summary>
    public static void Mutate<T>(IList<T> l, Action<JsArray<T>> f)
    {
        var a = new JsArray<T>(l);
        f(a);
        WriteBack(l, a);
    }
    public static R Mutate<T, R>(IList<T> l, Func<JsArray<T>, R> f)
    {
        var a = new JsArray<T>(l);
        var r = f(a);
        WriteBack(l, a);
        return r;
    }
    private static void WriteBack<T>(IList<T> l, JsArray<T> a)
    {
        if (l is T[] arr)
        {
            if (a.Count != arr.Length)
                throw new JsError.TypeError($"tsnet: cannot change the length of a fixed-size engine array ({arr.Length} → {a.Count})");
            for (int i = 0; i < arr.Length; i++)
                arr[i] = a[i];
            return;
        }
        if (l is List<T> list)
        {
            list.Clear();
            list.AddRange(a);
            return;
        }
        l.Clear();
        foreach (var x in a)
            l.Add(x);
    }

    // ── engine dictionaries as JS objects ───────────────────────────────────────────────────────

    /// <summary><c>dict.key</c> with JS semantics: a missing key reads undefined.</summary>
    public static V DictGet<V>(IDictionary<string, V> d, string k) => d.TryGetValue(k, out var v) ? v : JsArray<V>.Missing;
    public static V DictGet<V>(Dictionary<string, V> d, string k) => d.TryGetValue(k, out var v) ? v : JsArray<V>.Missing;
    public static V DictGet<V>(IReadOnlyDictionary<string, V> d, string k) => d.TryGetValue(k, out var v) ? v : JsArray<V>.Missing;
    public static BdvEngine.Three.Uniform UniformGet(BdvEngine.Three.Uniforms u, string k) => u.TryGetValue(k, out var v) ? v : null!;
    /// <summary><c>{ ...src }</c> into an engine dictionary: copy <paramref name="src"/>'s entries (an engine dictionary's, a JS
    /// object's own enumerable properties; null / undefined: none) and return <paramref name="d"/>.</summary>
    public static IDictionary<string, V> DictMerge<V>(IDictionary<string, V> d, object? src)
    {
        switch (src)
        {
            case null:
            case JsNull:
                return d;
            case System.Collections.IDictionary sd:
                foreach (System.Collections.DictionaryEntry kv in sd)
                if (kv.Key is string k)
                    d[k] = JsDyn.Coerce<V>(kv.Value);
                return d;
            case IJsObject o:
                {
                    var keys = new List<string>();
                    JsKeys.Own(o, keys);
                    foreach (var k in keys)
                    {
                        o.__tryGet(k, out var v);
                        d[k] = JsDyn.Coerce<V>(v);
                    }
                    return d;
                }
            case IEnumerable<KeyValuePair<string, object?>> e:
                foreach (var kv in e)
                    d[kv.Key] = JsDyn.Coerce<V>(kv.Value);
                return d;
        }
        foreach (var k in JsObj.Keys(src))
            d[k] = JsDyn.Coerce<V>(JsDyn.Get(src, k));
        return d;
    }
    /// <summary><c>{ …, k: v }</c> into an engine dictionary: set and return <paramref name="d"/>.</summary>
    public static IDictionary<string, V> DictPut<V>(IDictionary<string, V> d, string k, V v)
    {
        d[k] = v;
        return d;
    }
    public static JsRecord<TO> ToRecord<TI, TO>(IEnumerable<KeyValuePair<string, TI>> d, Func<TI, TO> f)
    {
        var r = new JsRecord<TO>();
        foreach (var kv in d)
            r[kv.Key] = f(kv.Value);
        return r;
    }

    // ── three.js members whose JS type the engine splits ─────────────────────────────────────────

    /// <summary>three's <c>mesh.material</c> (<c>Material | Material[]</c>): the engine keeps a multi-material array in
    /// <c>materials</c>.</summary>
    public static object? MaterialOf(BdvEngine.Three.Mesh m) => m.materials != null ? new JsArray<BdvEngine.Three.Material>(m.materials) : m.material;
    public static object? SetMaterial(BdvEngine.Three.Mesh m, object? v)
    {
        if (v is IEnumerable<BdvEngine.Three.Material> list)
        {
            var a = list.ToArray();
            m.material = a.Length > 0 ? a[0] : null!;
            m.materials = a;
        }
        else
            m.material = (BdvEngine.Three.Material)v!;
        return v;
    }

    // ── engine tasks as promises ────────────────────────────────────────────────────────────────

    /// <summary>An engine <see cref="Task{T}"/> as a JS promise: settles on the JS event loop (a completed task at once,
    /// one microtask later like an already-resolved promise; others when they finish, posted to the loop's thread).</summary>
    public static JsPromise<T> FromTask<T>(Task<T>? t)
    {
        if (t == null)
            return JsPromise.Resolve<T>(default(T)!);
        var p = new JsPromise<T>();
        void Settle(Task<T> x)
        {
            if (x.IsFaulted)
                p.Reject(JsError.ToJsValue(x.Exception!.InnerException ?? x.Exception));
            else if (x.IsCanceled)
                p.Reject(new JsError("AbortError"));
            else
                p.Resolve(x.Result);
        }
        if (t.IsCompleted)
            Settle(t);
        else
            t.ContinueWith(x => JsEventLoop.Post(() => Settle(x)), TaskScheduler.Default);
        return p;
    }
    public static JsPromise<object?> FromTask(Task? t)
    {
        if (t == null)
            return JsPromise.Resolve<object?>(null);
        var p = new JsPromise<object?>();
        void Settle(Task x)
        {
            if (x.IsFaulted)
                p.Reject(JsError.ToJsValue(x.Exception!.InnerException ?? x.Exception));
            else if (x.IsCanceled)
                p.Reject(new JsError("AbortError"));
            else
                p.Resolve(null);
        }
        if (t.IsCompleted)
            Settle(t);
        else
            t.ContinueWith(x => JsEventLoop.Post(() => Settle(x)), TaskScheduler.Default);
        return p;
    }

    // ── casts ───────────────────────────────────────────────────────────────────────────────────

    /// <summary>A dynamic value as engine type <typeparamref name="T"/> (null / undefined → null).</summary>
    public static T As<T>(object? v)
    {
        if (v is T t)
            return t;
        if (v == null || v is JsNull)
            return default!;
        return JsDyn.Coerce<T>(v);
    }

    /// <summary>A value of a TS object type back as the engine object it views (<see cref="IJsClrView"/>: an engine
    /// object seen through a TS interface, e.g. a <c>CanvasTexture</c> as <c>{ premultiplyAlpha: boolean }</c> and
    /// written back to a <c>texture</c> member); null stays null.</summary>
    public static T Unview<T>(object? v)
    {
        if (v is IJsClrView cv)
            v = cv.__clrTarget;
        // (a typed view of another object — one `{ value }` shape seen as another — is that object)
        if (v is not T && v is IJsView jv)
            v = jv.Backing;
        if (v is T t)
            return t;
        if (v == null || v is JsNull)
            return default!;
        throw new JsError.TypeError($"tsnet: a {JsDyn.Describe(v)} is not a {typeof(T).Name}");
    }
}

/// <summary>A tsnet-generated view of an engine object as a TS interface (members forward to the engine object).</summary>
public interface IJsClrView
{
    object __clrTarget
    {
        get;
    }
}

/// <summary>An engine string-keyed bag (three's <c>userData</c> ExpandoObject) seen as a JS object: a live adapter, so a
/// TS interface view of it (<c>obj.userData as { update?: … }</c>) reads and writes the engine's bag.</summary>
public sealed class JsDictObject : IJsObject
{
    public readonly IDictionary<string, object?> Bag;
    public JsDictObject(IDictionary<string, object?> bag) => Bag = bag;
    public string? __className => null;
    public void __keys(List<string> into)
    {
        foreach (var k in Bag.Keys)
            into.Add(k);
    }
    public bool __tryGet(string key, out object? value) => Bag.TryGetValue(key, out value);
    public bool __trySet(string key, object? value)
    {
        Bag[key] = value;
        return true;
    }
}

/// <summary>The object under construction, for functions in a derived constructor's <c>super(…)</c> arguments that use
/// <c>this</c> once they run (C# base-call arguments cannot reference <c>this</c>; tsnet passes this box instead).</summary>
public sealed class JsSelf
{
    public object? V;
}
