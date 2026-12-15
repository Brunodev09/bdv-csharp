using System.Collections;

namespace BdvEngine.Js;

/// <summary>JS property-key helpers.</summary>
public static class JsRecordKeys
{
    /// <summary>Is <paramref name="key"/> a canonical array index ("0", "17" — not "01", "-1", "1.5")?</summary>
    public static bool TryArrayIndex(string key, out int index)
    {
        index = 0;
        int n = key.Length;
        if (n == 0 || n > 10)
            return false;
        if (key[0] == '0')
        {
            if (n == 1)
                return true;
            return false;
        }
        long v = 0;
        for (int i = 0; i < n; i++)
        {
            char c = key[i];
            if (c < '0' || c > '9')
                return false;
            v = v * 10 + (c - '0');
        }
        if (v >= 4294967295L || v > int.MaxValue)
            return false;   // (indices above int.MaxValue are treated as strings; rare)
        index = (int)v;
        return true;
    }
    /// <summary>Is <paramref name="key"/> an array index for property ordering (0 … 2^32-2)?</summary>
    public static bool TryOrderIndex(string key, out long index)
    {
        index = 0;
        int n = key.Length;
        if (n == 0 || n > 10)
            return false;
        if (key[0] == '0')
            return n == 1;
        long v = 0;
        for (int i = 0; i < n; i++)
        {
            char c = key[i];
            if (c < '0' || c > '9')
                return false;
            v = v * 10 + (c - '0');
        }
        if (v >= 4294967295L)
            return false;
        index = v;
        return true;
    }
    /// <summary>A number used as a property key → its JS string form.</summary>
    public static string Key(double d) => JsNumber.ToString(d);
}

/// <summary>
/// A JS object used as a dictionary — the target of TS <c>Record&lt;K, V&gt;</c> and index-signature types
/// (<c>{ [k: string]: V }</c>). Keys enumerate in JS order: array-index keys ("0", "1", …) ascending first, then
/// the other string keys in insertion order. Reading a missing key gives <see cref="Missing"/> (JS undefined).
/// </summary>
public class JsRecord<V> : IJsObject, IEnumerable<KeyValuePair<string, V>>
{
    public static readonly V Missing = JsArray<V>.Missing;

    // small records (most JS objects used as bags) are searched linearly — property keys are mostly interned
    // literals, so the reference check usually hits; past SmallMax slots a dictionary index takes over
    private const int SmallMax = 8;
    private Dictionary<string, int>? _index;
    // slots in insertion order; a deleted slot's key is null. Allocated on the first set (many bags stay empty).
    private string[] _keys = Array.Empty<string>();
    private V[] _vals = Array.Empty<V>();
    private int _end, _count, _intKeys, _iterating;
    // keys standing for symbols (JsSymbol.Key): not enumerable as strings (Object.keys, for…in, JSON), last in key order
    private int _symKeys;
    // accessor properties (object-literal `get x()` / `set x(v)`, Object.defineProperty with get / set) hold a JsAccessor in
    // their slot; reads call the getter, writes the setter. Only records of `object` values (dynamic objects) can have them.
    private bool _acc;
    /// <summary>Some property is (or was) an accessor: a copy of this object would freeze its getters.</summary>
    public bool HasAccessors => _acc;
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private V Val(int i)
    {
        var v = _vals[i];
        return _acc && v is JsAccessor a ? (V)a.Get()! : v;
    }
    // a 64-bit filter of the keys ever set (length + middle char): most lookups of an absent key end here
    private ulong _filter;
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static ulong FilterBit(string key)
    {
        int n = key.Length;
        return 1UL << ((n + (n != 0 ? key[n >> 1] : 0)) & 63);
    }

    public JsRecord()
    {
    }
    public JsRecord(IEnumerable<KeyValuePair<string, V>> src)
    {
        foreach (var kv in src)
            set(kv.Key, kv.Value);
    }

    public int Count => _count;

    /// <summary>Slot of a live key, or -1.</summary>
    private int Find(string key)
    {
        if ((_filter & FilterBit(key)) == 0)
            return -1;
        if (_index != null)
            return _index.TryGetValue(key, out var i) ? i : -1;
        var keys = _keys;
        for (int i = 0; i < _end; i++)
        if (string.Equals(keys[i], key))
            return i;   // deleted slots hold null
        return -1;
    }
    private void BuildIndex()
    {
        _index = new Dictionary<string, int>(_end * 2, StringComparer.Ordinal);
        for (int i = 0; i < _end; i++)
        if (_keys[i] != null)
            _index[_keys[i]] = i;
    }

    public V this[string key]
    {
        get
        {
            int i = Find(key);
            return i >= 0 ? Val(i) : Missing;
        }
        set => set(key, value);
    }
    public V this[double key]
    {
        get => this[JsRecordKeys.Key(key)];
        set => set(JsRecordKeys.Key(key), value);
    }

    public V get(string key)
    {
        int i = Find(key);
        return i >= 0 ? Val(i) : Missing;
    }
    /// <summary><c>rec.key</c> with a per-site inline cache (tsnet): <paramref name="slot"/> remembers where the key was
    /// found last time; a live slot holding the same key instance answers without a search (interned literal keys).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public V GetIC(string key, ref int slot)
    {
        int s = slot;
        var ks = _keys;
        if ((uint)s < (uint)_end && (uint)s < (uint)ks.Length && ReferenceEquals(ks[s], key))
            return _acc ? Val(s) : _vals[s];
        return GetMiss(key, ref slot);
    }
    private V GetMiss(string key, ref int slot)
    {
        int i = Find(key);
        if (i < 0)
            return Missing;
        slot = i;
        return Val(i);
    }
    public bool TryGetValue(string key, out V value)
    {
        int i = Find(key);
        if (i >= 0)
        {
            value = Val(i);
            return true;
        }
        value = Missing;
        return false;
    }
    public bool has(string key) => Find(key) >= 0;
    public bool has(double key) => Find(JsRecordKeys.Key(key)) >= 0;

    public void set(string key, V value)
    {
        int i = Find(key);
        if (i >= 0)
        {
            if (_acc && _vals[i] is JsAccessor a)
            {
                a.Set(value, key);
                return;
            }
            _vals[i] = value;
            return;
        }
        if (_end == _keys.Length)
            Grow();
        _keys[_end] = key;
        _vals[_end] = value;
        _filter |= FilterBit(key);
        if (_index != null)
            _index[key] = _end;
        _end++;
        _count++;
        if (_index == null && _end > SmallMax)
            BuildIndex();
        if (JsRecordKeys.TryOrderIndex(key, out _))
            _intKeys++;
        else if (key.Length > 0 && key[0] == JsSymbol.Mark)
            _symKeys++;
    }

    /// <summary>JS <c>delete obj[key]</c>; always true like JS.</summary>
    public bool delete(string key)
    {
        int i = Find(key);
        if (i < 0)
            return true;
        _index?.Remove(key);
        _keys[i] = null!;
        _vals[i] = default!;
        _count--;
        if (JsRecordKeys.TryOrderIndex(key, out _))
            _intKeys--;
        else if (key.Length > 0 && key[0] == JsSymbol.Mark)
            _symKeys--;
        if (_iterating == 0 && _end > 16 && _count < _end / 2)
            Compact();
        return true;
    }
    public bool delete(double key) => delete(JsRecordKeys.Key(key));

    public void clear()
    {
        _index = null;
        Array.Clear(_keys);
        Array.Clear(_vals);
        _end = _count = _intKeys = _symKeys = 0;
        _filter = 0;
    }

    private void Grow()
    {
        if (_iterating == 0 && _count < _end * 3 / 4)
        {
            Compact();
            if (_end < _keys.Length)
                return;
        }
        int n = _keys.Length == 0 ? 4 : _keys.Length * 2;
        Array.Resize(ref _keys, n);
        Array.Resize(ref _vals, n);
    }
    private void Compact()
    {
        int j = 0;
        _filter = 0;
        for (int i = 0; i < _end; i++)
        {
            if (_keys[i] == null)
                continue;
            _filter |= FilterBit(_keys[i]);
            if (i != j)
            {
                _keys[j] = _keys[i];
                _vals[j] = _vals[i];
                if (_index != null)
                    _index[_keys[j]] = j;
            }
            j++;
        }
        for (int i = j; i < _end; i++)
        {
            _keys[i] = null!;
            _vals[i] = default!;
        }
        _end = j;
    }

    /// <summary>Slot indices in JS key order: integer keys ascending, other string keys, then (with
    /// <paramref name="symbols"/>) symbol keys — each in insertion order.</summary>
    private List<int> OrderedSlots(bool symbols = false)
    {
        if (_symKeys > 0)
        {
            var all = OrderedStringSlots(skipSymbols: true);
            if (symbols)
            for (int i = 0; i < _end; i++)
            if (_keys[i] is { } k && k.Length > 0 && k[0] == JsSymbol.Mark)
                all.Add(i);
            return all;
        }
        return OrderedStringSlots(skipSymbols: false);
    }
    private List<int> OrderedStringSlots(bool skipSymbols)
    {
        var r = new List<int>(_count);
        if (skipSymbols)
        {
            var sorted = OrderedStringSlots(false);
            sorted.RemoveAll(i => _keys[i].Length > 0 && _keys[i][0] == JsSymbol.Mark);
            return sorted;
        }
        if (_intKeys == 0)
        {
            for (int i = 0; i < _end; i++)
            if (_keys[i] != null)
                r.Add(i);
            return r;
        }
        var ints = new List<(long Key, int Slot)>(_intKeys);
        for (int i = 0; i < _end; i++)
            if (_keys[i] != null && JsRecordKeys.TryOrderIndex(_keys[i], out var k))
                ints.Add((k, i));
        ints.Sort((a, b) => a.Key.CompareTo(b.Key));
        foreach (var (_, s) in ints)
            r.Add(s);
        for (int i = 0; i < _end; i++)
            if (_keys[i] != null && !JsRecordKeys.TryOrderIndex(_keys[i], out _))
                r.Add(i);
        return r;
    }

    /// <summary><c>Object.keys(rec)</c>.</summary>
    public JsArray<string> keys()
    {
        var r = new JsArray<string>(_count);
        foreach (var i in OrderedSlots())
            r.push(_keys[i]);
        return r;
    }
    /// <summary><c>Object.values(rec)</c>.</summary>
    public JsArray<V> values()
    {
        var r = new JsArray<V>(_count);
        foreach (var i in OrderedSlots())
            r.push(Val(i));
        return r;
    }
    /// <summary><c>Object.entries(rec)</c> with the tuple's C# element type <typeparamref name="U"/>.</summary>
    public JsArray<JsArray<U>> entries<U>()
    {
        var r = new JsArray<JsArray<U>>(_count);
        foreach (var i in OrderedSlots())
            r.push(JsArray<U>.Of((U)(object)_keys[i], (U)(object?)Val(i)!));
        return r;
    }

    /// <summary><c>for (const k in rec)</c>: a snapshot of the keys; keys deleted before they are reached are skipped.</summary>
    public IEnumerable<string> ForIn()
    {
        var snap = OrderedSlots().Select(i => _keys[i]).ToArray();
        foreach (var k in snap)
        if (Find(k) >= 0)
            yield return k;
    }

    public IEnumerator<KeyValuePair<string, V>> GetEnumerator()
    {
        _iterating++;
        try
        {
            foreach (var i in OrderedSlots(symbols: true))
            if (_keys[i] != null)
                yield return new(_keys[i], Val(i));
        }
        finally { _iterating--; }
    }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    // ── IJsObject ──────────────────────────────────────────────────────────────────────────────
    public virtual string? __className => null;
    public void __keys(List<string> into)
    {
        foreach (var i in OrderedSlots())
            into.Add(_keys[i]);
    }
    public bool __tryGet(string key, out object? value)
    {
        int i = Find(key);
        if (i >= 0)
        {
            value = Val(i);
            return true;
        }
        value = null;
        return false;
    }
    /// <summary>Define an accessor property (<c>get</c> / <c>set</c> functions, either may be null): a literal's
    /// <c>get x()</c> / <c>set x(v)</c>, or Object.defineProperty. An existing accessor keeps the half not given (JS merges
    /// the descriptors); a data property becomes an accessor in its place (key order kept).</summary>
    public JsRecord<V> __defineAccessor(string key, object? getter, object? setter)
    {
        if (typeof(V) != typeof(object))
            throw new JsError.TypeError("tsnet: accessor properties need an object-valued record");
        _acc = true;
        int i = Find(key);
        if (i >= 0 && _vals[i] is JsAccessor old)
        {
            if (getter != null)
                old.get = getter;
            if (setter != null)
                old.set = setter;
            return this;
        }
        var acc = new JsAccessor { get = getter, set = setter };
        if (i >= 0)
        {
            _vals[i] = (V)(object)acc;
            return this;
        }
        set(key, (V)(object)acc);
        return this;
    }
    /// <summary>The accessor (get / set functions) of an own accessor property.</summary>
    public bool TryGetAccessor(string key, out JsAccessor acc)
    {
        int i = Find(key);
        if (i >= 0 && _acc && _vals[i] is JsAccessor a)
        {
            acc = a;
            return true;
        }
        acc = null!;
        return false;
    }
    /// <summary>Object.defineProperty with a value: the slot becomes a data property again.</summary>
    public void __defineValue(string key, V value)
    {
        int i = Find(key);
        if (i >= 0)
        {
            _vals[i] = value;
            return;
        }
        set(key, value);
    }
    public bool __trySet(string key, object? value)
    {
        set(key, JsDyn.Coerce<V>(value));
        return true;
    }

    /// <summary>Shallow copy (<c>{ ...rec }</c>).</summary>
    public JsRecord<V> Clone()
    {
        var r = new JsRecord<V>();
        foreach (var i in OrderedSlots(symbols: true))
            r.set(_keys[i], Val(i));
        return r;
    }
    /// <summary>Its symbol keys (<see cref="JsSymbol.Key"/>s) in insertion order.</summary>
    public void SymbolKeys(List<string> into)
    {
        if (_symKeys > 0)
        for (int i = 0; i < _end; i++)
        if (_keys[i] is { } k && k.Length > 0 && k[0] == JsSymbol.Mark)
            into.Add(k);
    }
    /// <summary>Copy every entry of <paramref name="src"/> into this record (<c>Object.assign</c> / spread).</summary>
    public JsRecord<V> AssignFrom(JsRecord<V>? src)
    {
        if (src != null)
        foreach (var kv in src)
            set(kv.Key, kv.Value);
        return this;
    }
}

/// <summary>An accessor property of a dynamic object: its getter / setter functions (any delegate; called through JsDyn).</summary>
public sealed class JsAccessor
{
    public object? get, set;
    public object? Get() => get == null ? null : JsDyn.Call(get);
    public void Set(object? value, string key)
    {
        if (set == null)
            throw new JsError.TypeError($"Cannot set property {key} of #<Object> which has only a getter");
        JsDyn.Call(set, value);
    }
}

/// <summary>A dynamic JS object (<c>any</c>-typed object literals, <c>JSON.parse</c> results): string keys → any value.</summary>
public sealed class JsObject : JsRecord<object?>
{
    public JsObject()
    {
    }
    /// <summary>Literal: alternating key, value pairs.</summary>
    public static JsObject Of(params object?[] kv)
    {
        var o = new JsObject();
        for (int i = 0; i + 1 < kv.Length; i += 2)
            o.set((string)kv[i]!, kv[i + 1]);
        return o;
    }
}

/// <summary>Own enumerable keys of any object in JS order: integer-like keys (array indices) first, ascending, then
/// the others in insertion order (generated classes list their keys in creation order).</summary>
public static class JsKeys
{
    /// <summary>ToPropertyKey: a computed key's string form.</summary>
    public static string Key(object? k) => k switch { string s => s, double d => JsNumber.ToString(d), JsSymbol sy => sy.Key, _ => Js.ToStr(k) };
    /// <summary>The key order of an object literal built with computed keys / spreads of records: the parts (a key, or the
    /// keys a spread copied) in source order, each key at its first definition (a later write keeps the position).</summary>
    public static string[] Order(params object?[] parts)
    {
        var r = new List<string>();
        var seen = new HashSet<string>();
        foreach (var p in parts)
        {
            // (symbol keys are not part of the string key order: they come after, from the extra-key table)
            if (p is string s)
            {
                if (!JsSymbol.IsKey(s) && seen.Add(s))
                    r.Add(s);
            }
            else if (p is string[] ks)
            foreach (var k in ks)
            if (!JsSymbol.IsKey(k) && seen.Add(k))
                r.Add(k);
        }
        return r.ToArray();
    }
    /// <summary>Own enumerable keys, then own symbol keys (<see cref="JsSymbol.Key"/>): what spread / Object.assign copy.</summary>
    public static void OwnAll(IJsObject o, List<string> into)
    {
        Own(o, into);
        JsSymbols.OwnSymbolKeys(o, into);
    }
    public static void Own(IJsObject o, List<string> into)
    {
        int start = into.Count;
        o.__keys(into);
        // properties added to a class instance beyond its declared members (an index signature, `(x as any).k = v`): own keys
        // after the declared ones, in insertion order
        if (o is not JsRecord<object?> && JsExpando.TryBag(o, out var extra))
            foreach (var k in extra.keys())
            if (into.IndexOf(k, start) < 0)
                into.Add(k);
        JsPropAttrs.FilterEnumerable(o, into, start);   // (Object.defineProperty(…, { enumerable: false }))
        bool any = false;
        for (int i = start; i < into.Count; i++)
        {
            var k = into[i];
            if (k.Length > 0 && k[0] >= '0' && k[0] <= '9' && JsRecordKeys.TryOrderIndex(k, out _))
            {
                any = true;
                break;
            }
        }
        if (!any)
            return;
        var ints = new List<(long, string)>();
        var rest = new List<string>();
        for (int i = start; i < into.Count; i++)
        {
            var k = into[i];
            if (JsRecordKeys.TryOrderIndex(k, out var n))
                ints.Add((n, k));
            else
                rest.Add(k);
        }
        ints.Sort((a, b) => a.Item1.CompareTo(b.Item1));
        into.RemoveRange(start, into.Count - start);
        foreach (var (_, k) in ints)
            into.Add(k);
        into.AddRange(rest);
    }
}
