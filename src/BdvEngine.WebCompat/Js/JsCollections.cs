using BdvEngine.Three;

namespace BdvEngine.Js;

/// <summary>
/// JS <c>Map</c> / <c>Set</c> members on top of <see cref="JsMap{K,V}"/> / <see cref="JsSet{T}"/> (BdvEngine.Three:
/// insertion-ordered, JS-exact iteration while mutating) — the shapes tsnet emits (<c>getN</c> for value-type values,
/// JS-number <c>size</c>, iterators, entries as JS tuples).
/// </summary>
public static class JsCollections
{
    // ── Map ────────────────────────────────────────────────────────────────────────────────────
    /// <summary><c>map.get(k)</c> for a value-type V, keeping "missing" (undefined) apart from 0 / false.</summary>
    public static object? getAny<K, V>(this JsMap<K, V> m, K key) where K : notnull => m.TryGetValue(key, out var v) ? v : null;
    /// <summary><c>map.get(k)</c> for values that may be null: JsNull when stored as null, null (undefined) when absent.</summary>
    public static object? getNull<K, V>(this JsMap<K, V> m, K key) where K : notnull => m.TryGetValue(key, out var v) ? (object?)v ?? JsNull.Value : null;
    public static V? getN<K, V>(this JsMap<K, V> m, K key) where K : notnull where V : struct => m.TryGetValue(key, out var v) ? v : null;
    /// <summary><c>map.get(k)</c> for a reference-type V (null when missing).</summary>
    public static V getR<K, V>(this JsMap<K, V> m, K key) where K : notnull => m.TryGetValue(key, out var v) ? v : default!;
    public static double sizeOf<K, V>(this JsMap<K, V> m) where K : notnull => m.size;
    public static JsIterator<K> keysIt<K, V>(this JsMap<K, V> m) where K : notnull => JsIterator.From(m.keys());
    public static JsIterator<V> valuesIt<K, V>(this JsMap<K, V> m) where K : notnull => JsIterator.From(m.values());
    /// <summary><c>map.entries()</c> as JS tuples with C# element type U.</summary>
    public static JsIterator<JsArray<U>> entriesIt<K, V, U>(this JsMap<K, V> m) where K : notnull => JsIterator.From(Entries<K, V, U>(m));
    private static IEnumerable<JsArray<U>> Entries<K, V, U>(JsMap<K, V> m) where K : notnull
    {
        foreach (var kv in m)
            yield return JsArray<U>.Of((U)(object)kv.Key!, (U)(object?)kv.Value!);
    }
    public static void forEachJs<K, V>(this JsMap<K, V> m, Action<V, K, JsMap<K, V>> f) where K : notnull
    {
        foreach (var kv in m)
            f(kv.Value, kv.Key, m);
    }
    public static JsMap<K, V> NewMap<K, V>(IEnumerable<JsArray<object?>>? entries) where K : notnull
    {
        var m = new JsMap<K, V>();
        if (entries != null)
        foreach (var e in entries)
            m.set(JsDyn.Coerce<K>(e[0]), JsDyn.Coerce<V>(e[1]));
        return m;
    }
    /// <summary><c>new Map(entries)</c> from homogeneous tuples.</summary>
    public static JsMap<K, K> NewMapH<K>(IEnumerable<JsArray<K>>? entries) where K : notnull
    {
        var m = new JsMap<K, K>();
        if (entries != null)
        foreach (var e in entries)
            m.set(e[0], e[1]);
        return m;
    }
    /// <summary><c>new Map(otherMap)</c>.</summary>
    public static JsMap<K, V> CopyMap<K, V>(JsMap<K, V> src) where K : notnull
    {
        var m = new JsMap<K, V>();
        foreach (var kv in src)
            m.set(kv.Key, kv.Value);
        return m;
    }

    // ── Set ────────────────────────────────────────────────────────────────────────────────────
    public static double sizeOf<T>(this JsSet<T> s) where T : notnull => s.size;
    public static JsIterator<T> valuesIt<T>(this JsSet<T> s) where T : notnull => JsIterator.From(s.values());
    public static JsIterator<JsArray<T>> entriesIt<T>(this JsSet<T> s) where T : notnull => JsIterator.From(s.values().Select(x => JsArray<T>.Of(x, x)));
    public static void forEachJs<T>(this JsSet<T> s, Action<T, T, JsSet<T>> f) where T : notnull
    {
        foreach (var x in s)
            f(x, x, s);
    }
    public static JsSet<T> NewSet<T>(IEnumerable<T>? items) where T : notnull => items == null ? new JsSet<T>() : new JsSet<T>(items);
}

/// <summary>Per-call-site pools for temporary collections that never escape their function (tsnet: a local
/// <c>const seen = new Set()</c> / <c>const stack: T[] = []</c> only used through its own methods): the instance is
/// cleared and kept for the next call instead of becoming garbage. A re-entrant call (recursion) finds the pool empty and
/// allocates; compiled TS is single-threaded like JS.</summary>
public sealed class JsArrayPool<T>
{
    private JsArray<T>? _free;
    // (atomic: a module a Worker script imports runs on several threads — two takers never share the free one)
    public JsArray<T> Take() => System.Threading.Interlocked.Exchange(ref _free, null) ?? new JsArray<T>();
    public void Release(JsArray<T> x)
    {
        x.Clear();
        System.Threading.Volatile.Write(ref _free, x);
    }
}
/// <summary>See <see cref="JsArrayPool{T}"/>.</summary>
public sealed class JsSetPool<T> where T : notnull
{
    private JsSet<T>? _free;
    // (atomic: a module a Worker script imports runs on several threads — two takers never share the free one)
    public JsSet<T> Take() => System.Threading.Interlocked.Exchange(ref _free, null) ?? new JsSet<T>();
    public void Release(JsSet<T> x)
    {
        x.clear();
        System.Threading.Volatile.Write(ref _free, x);
    }
}
/// <summary>See <see cref="JsArrayPool{T}"/>.</summary>
public sealed class JsMapPool<K, V> where K : notnull
{
    private JsMap<K, V>? _free;
    // (atomic: a module a Worker script imports runs on several threads — two takers never share the free one)
    public JsMap<K, V> Take() => System.Threading.Interlocked.Exchange(ref _free, null) ?? new JsMap<K, V>();
    public void Release(JsMap<K, V> x)
    {
        x.clear();
        System.Threading.Volatile.Write(ref _free, x);
    }
}
