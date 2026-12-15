using System.Collections;
using System.Runtime.CompilerServices;

namespace BdvEngine.Js;

/// <summary>A sequence that can append all its elements to an array in one go (spread fast path).</summary>
public interface IJsBulk<T>
{
    void AppendTo(JsArray<T> dst);
}

/// <summary>Untyped view of any <see cref="JsArray{T}"/> (dynamic code, console.log, JSON).</summary>
/// <summary>Internal: see JsArray._mirror.</summary>
internal interface IJsArrayMirror
{
    IJsArray? Mirror
    {
        set;
    }
}

public interface IJsArray : IEnumerable
{
    int Count
    {
        get;
    }
    object? GetBoxed(int i);
    void SetBoxed(int i, object? v);
    Type ElementType
    {
        get;
    }
    /// <summary>JS <c>undefined</c> holes are not tracked; elements past the end read as <see cref="JsArray{T}.Missing"/>.</summary>
    void AddBoxed(object? v);
    /// <summary>Set the length (JS <c>arr.length = n</c>: truncates, or pads with holes).</summary>
    void SetCount(int n);
}

/// <summary>
/// JS <c>Array</c> with JS semantics, the target of every TS <c>T[]</c> / tuple compiled by tsnet:
/// reading past the end gives <see cref="Missing"/> (JS <c>undefined</c>: <c>default</c>, or NaN for
/// <c>double</c> so arithmetic on it still yields NaN), writing past the end extends the array, <see cref="length"/>
/// can be set, iteration re-reads the length every step (elements pushed during a <c>for…of</c> are visited), and
/// every method follows ECMA-262 (relative indices, <c>sort</c> = V8's TimSort, comparator NaN → 0).
/// Indices are JS numbers (<c>double</c>); a non-integral index reads <c>undefined</c>.
/// </summary>
public class JsArray<T> : IJsArray, IList<T>, IReadOnlyList<T>, IJsObject, IJsNumArray, IJsBulk<T>, IJsArrayMirror
{
    /// <summary>What a missing element reads as: <c>default(T)</c>, except NaN for <c>double</c> (JS <c>undefined</c> → NaN in arithmetic).</summary>
    public static readonly T Missing = typeof(T) == typeof(double) ? (T)(object)double.NaN : default!;

    internal T[] _a;
    internal int _n;

    public JsArray()
    {
        _a = Array.Empty<T>();
    }
    public JsArray(int capacity)
    {
        _a = capacity == 0 ? Array.Empty<T>() : new T[capacity];
    }
    /// <summary>Takes ownership of <paramref name="items"/> (no copy).</summary>
    public JsArray(T[] items, bool own)
    {
        _a = items;
        _n = items.Length;
    }
    /// <summary>The first <paramref name="n"/> elements of an iterable (all when n &lt; 0) — array destructuring of a
    /// non-array iterable; leaving the loop early closes a generator (IteratorClose), like JS.</summary>
    public static JsArray<T> FromIter(IEnumerable<T> e, int n)
    {
        var a = new JsArray<T>();
        if (n == 0)
            return a;
        foreach (var x in e)
        {
            a.push(x);
            if (n > 0 && a.Count >= n)
                break;
        }
        return a;
    }
    public JsArray(IEnumerable<T> items)
    {
        if (items is ICollection<T> c)
        {
            _a = new T[c.Count];
            c.CopyTo(_a, 0);
            _n = _a.Length;
        }
        else
        {
            _a = Array.Empty<T>();
            foreach (var x in items)
                push(x);
        }
    }

    /// <summary>Array literal <c>[a, b, c]</c> (takes ownership of the params array).</summary>
    public static JsArray<T> Of(params T[] items) => new(items, true);
    /// <summary><c>new Array(n)</c>: n holes (read as <see cref="Missing"/>).</summary>
    public static JsArray<T> WithLength(double n)
    {
        if (n < 0 || n != Math.Floor(n) || n > int.MaxValue)
            throw new JsError.RangeError("Invalid array length");
        var a = new JsArray<T>((int)n);
        a._n = (int)n;
        if (!EqualityComparer<T>.Default.Equals(Missing, default!))
            Array.Fill(a._a, Missing, 0, a._n);
        return a;
    }

    public int Count
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _n;
    }
    bool ICollection<T>.IsReadOnly => false;
    Type IJsArray.ElementType => typeof(T);

    /// <summary>JS <c>length</c> (settable: truncates, or extends with holes).</summary>
    public double length
    {
        get => _n;
        set
        {
            if (value < 0 || value != Math.Floor(value) || value > int.MaxValue)
                throw new JsError.RangeError("Invalid array length");
            SetCount((int)value);
        }
    }

    private void SetCount(int n)
    {
        if (_mirror != null)
            _mirror.SetCount(n);
        if (n < _n)
        {
            if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
                Array.Clear(_a, n, _n - n);
            _n = n;
            return;
        }
        if (n > _a.Length)
            Grow(n);
        for (int i = _n; i < n; i++)
            _a[i] = Missing;
        _n = n;
    }

    private void Grow(int min)
    {
        int cap = Math.Max(min, _a.Length < 4 ? 4 : _a.Length * 2);
        Array.Resize(ref _a, cap);
    }

    /// <summary>Element read/write by JS number index. Reads out of range (or non-integral) give <see cref="Missing"/>;
    /// writes past the end extend the array (holes = Missing).</summary>
    public T this[double index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            int i = (int)index;
            if ((uint)i < (uint)_n && i == index)
                return _a[i];
            return Missing;
        }
        set
        {
            int i = (int)index;
            if ((uint)i < (uint)_n && i == index)
            {
                _a[i] = value;
                return;
            }
            SetSlow(index, value);
        }
    }

    public T this[int i]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (uint)i < (uint)_n ? _a[i] : Missing;
        set
        {
            if ((uint)i < (uint)_n)
                _a[i] = value;
            else
                SetSlow(i, value);
        }
    }

    private void SetSlow(double index, T value)
    {
        if (index < 0 || index != Math.Floor(index) || index >= int.MaxValue)
            throw new JsError.RangeError($"tsnet: array index {JsNumber.ToString(index)} is not a valid array index (non-index array properties are not supported)");
        int i = (int)index;
        if (i >= _n)
            SetCount(i + 1);
        _a[i] = value;
    }

    /// <summary>Is <paramref name="index"/> inside the array (JS <c>i in arr</c>).</summary>
    public bool hasIndex(double index) => index >= 0 && index < _n && index == Math.Floor(index);

    // ── mutation ─────────────────────────────────────────────────────────────────────────────

    public double push(T v)
    {
        if (_n == _a.Length)
            Grow(_n + 1);
        _a[_n++] = v;
        if (_mirror != null)
            _mirror.AddBoxed(v);
        return _n;
    }
    /// <summary>The JS array this one is a typed copy of (an <c>any[]</c> member returned as <c>T[]</c>:
    /// <c>return (ext().mobs ??= []) as MobRec[]</c>): JS has one array, so the copy's pushes and reorderings are made on the
    /// original too (element writes by index are not). Null for ordinary arrays.</summary>
    internal IJsArray? _mirror;
    IJsArray? IJsArrayMirror.Mirror
    {
        set => _mirror = value;
    }
    /// <summary>Rewrite the mirrored original from this copy (after an operation other than push).</summary>
    private void SyncMirror()
    {
        var m = _mirror!;
        m.SetCount(0);
        for (int i = 0; i < _n; i++)
            m.AddBoxed(_a[i]);
    }
    public double push(T a, T b)
    {
        push(a);
        return push(b);
    }
    public double push(params T[] items)
    {
        foreach (var x in items)
            push(x);
        return _n;
    }
    /// <summary>Builder used by array literals with spreads: <c>[...a, x]</c>.</summary>
    public JsArray<T> __add(T v)
    {
        push(v);
        return this;
    }
    public JsArray<T> __addAll(IEnumerable<T> items)
    {
        // bulk paths (no user code runs while copying): arrays, and not-yet-started map/set/array iterators
        if (items is JsArray<T> src && !ReferenceEquals(src, this))
        {
            int k = src._n;
            EnsureRoom(k);
            Array.Copy(src._a, 0, _a, _n, k);
            _n += k;
            return this;
        }
        if (items is JsIterator<T> it && it.TryBulk(this))
            return this;
        foreach (var x in items)
            push(x);
        return this;
    }
    /// <summary>Capacity for <paramref name="more"/> further elements.</summary>
    public void EnsureRoom(int more)
    {
        if (_n + more > _a.Length)
            Grow(_n + more);
    }
    /// <summary><c>arr.push(...items)</c>.</summary>
    public double pushAll(IEnumerable<T> items)
    {
        var buf = items is JsArray<T> ja && ReferenceEquals(ja, this) ? new JsArray<T>(ja) : items;
        foreach (var x in buf)
            push(x);
        return _n;
    }

    public T pop()
    {
        if (_n == 0)
            return Missing;
        var v = _a[--_n];
        _a[_n] = default!;
        if (_mirror != null)
            SyncMirror();
        return v;
    }

    public T shift()
    {
        if (_n == 0)
            return Missing;
        var v = _a[0];
        Array.Copy(_a, 1, _a, 0, _n - 1);
        _a[--_n] = default!;
        if (_mirror != null)
            SyncMirror();
        return v;
    }

    public double unshift(T v)
    {
        if (_n == _a.Length)
            Grow(_n + 1);
        Array.Copy(_a, 0, _a, 1, _n);
        _a[0] = v;
        _n++;
        if (_mirror != null)
            SyncMirror();
        return _n;
    }
    public double unshift(params T[] items)
    {
        if (items.Length == 0)
            return _n;
        if (_n + items.Length > _a.Length)
            Grow(_n + items.Length);
        Array.Copy(_a, 0, _a, items.Length, _n);
        Array.Copy(items, 0, _a, 0, items.Length);
        _n += items.Length;
        if (_mirror != null)
            SyncMirror();
        return _n;
    }

    public JsArray<T> splice(double start)
    {
        int s = Rel(start, _n);
        return SpliceCore(s, _n - s, Array.Empty<T>());
    }
    public JsArray<T> splice(double start, double deleteCount, params T[] items)
    {
        int s = Rel(start, _n);
        double dc = ToIntegerOrInfinity(deleteCount);
        int d = (int)Math.Min(Math.Max(dc, 0), _n - s);
        return SpliceCore(s, d, items);
    }
    private JsArray<T> SpliceCore(int s, int d, T[] items)
    {
        var removed = new JsArray<T>(d);
        Array.Copy(_a, s, removed._a, 0, d);
        removed._n = d;
        int delta = items.Length - d;
        if (delta > 0 && _n + delta > _a.Length)
            Grow(_n + delta);
        if (delta != 0)
            Array.Copy(_a, s + d, _a, s + items.Length, _n - s - d);
        Array.Copy(items, 0, _a, s, items.Length);
        int old = _n;
        _n += delta;
        if (delta < 0 && RuntimeHelpers.IsReferenceOrContainsReferences<T>())
            Array.Clear(_a, _n, old - _n);
        if (_mirror != null)
            SyncMirror();
        return removed;
    }

    public JsArray<T> reverse()
    {
        Array.Reverse(_a, 0, _n);
        if (_mirror != null)
            SyncMirror();
        return this;
    }

    public JsArray<T> fill(T v)
    {
        Array.Fill(_a, v, 0, _n);
        return this;
    }
    public JsArray<T> fill(T v, double start, double end = double.PositiveInfinity)
    {
        int s = Rel(start, _n), e = RelEnd(end, _n);
        for (int i = s; i < e; i++)
            _a[i] = v;
        return this;
    }

    public JsArray<T> copyWithin(double target, double start, double end = double.PositiveInfinity)
    {
        int to = Rel(target, _n), from = Rel(start, _n), fin = RelEnd(end, _n);
        int count = Math.Min(fin - from, _n - to);
        if (count > 0)
            Array.Copy(_a, from, _a, to, count);
        return this;
    }

    /// <summary>JS <c>sort(cmp)</c>: V8's sort (binary insertion ≤ 22 elements, TimSort above), same comparator call sequence.</summary>
    public JsArray<T> sort(Func<T, T, double> cmp)
    {
        if (_n > 1)
        {
            int k = CompactUndefined();
            if (k > 1)
                JsSort.Sort(_a, k, cmp);
        }
        if (_mirror != null)
            SyncMirror();
        return this;
    }
    /// <summary>JS <c>sort()</c> without comparator: by JS string form (UTF-16 code units); undefined last.</summary>
    public JsArray<T> sort()
    {
        if (_n > 1)
        {
            int k = CompactUndefined();
            if (k > 1)
                JsSort.Sort(_a, k, (x, y) => string.CompareOrdinal(Js.ToStr(x), Js.ToStr(y)));
        }
        return this;
    }
    /// <summary>SortIndexedProperties: undefined elements are not compared — they move to the end. Returns the count of the rest.</summary>
    private int CompactUndefined()
    {
        if (default(T) != null)
            return _n;   // non-nullable value type: no undefined
        int k = 0;
        for (int i = 0; i < _n; i++)
        if (_a[i] is not null)
            _a[k++] = _a[i];
        for (int i = k; i < _n; i++)
            _a[i] = default!;
        return k;
    }
    public JsArray<T> toSorted(Func<T, T, double> cmp) => new JsArray<T>(this).sort(cmp);
    public JsArray<T> toSorted() => new JsArray<T>(this).sort();
    public JsArray<T> toReversed() => new JsArray<T>(this).reverse();
    public JsArray<T> with(double index, T value)
    {
        double rel = ToIntegerOrInfinity(index);
        double k = rel >= 0 ? rel : _n + rel;
        if (k >= _n || k < 0)
            throw new JsError.RangeError("Invalid index : " + JsNumber.ToString(index));
        var c = new JsArray<T>(this);
        c._a[(int)k] = value;
        return c;
    }
    public JsArray<T> toSpliced(double start, double deleteCount, params T[] items)
    {
        var c = new JsArray<T>(this);
        c.splice(start, deleteCount, items);
        return c;
    }

    // ── access / search ──────────────────────────────────────────────────────────────────────

    public T at(double index)
    {
        double rel = ToIntegerOrInfinity(index);
        double k = rel >= 0 ? rel : _n + rel;
        return k >= 0 && k < _n ? _a[(int)k] : Missing;
    }

    public double indexOf(T v, double from = 0)
    {
        var c = EqualityComparer<T>.Default;
        for (int i = Rel(from, _n); i < _n; i++)
        if (StrictEq(c, _a[i], v))
            return i;
        return -1;
    }
    public double lastIndexOf(T v)
    {
        var c = EqualityComparer<T>.Default;
        for (int i = _n - 1; i >= 0; i--)
        if (StrictEq(c, _a[i], v))
            return i;
        return -1;
    }
    public double lastIndexOf(T v, double from)
    {
        var c = EqualityComparer<T>.Default;
        double rel = ToIntegerOrInfinity(from);
        int start = rel >= 0 ? (int)Math.Min(rel, _n - 1) : (int)(_n + rel);
        for (int i = start; i >= 0; i--)
        if (StrictEq(c, _a[i], v))
            return i;
        return -1;
    }
    /// <summary>SameValueZero (NaN finds NaN).</summary>
    public bool includes(T v, double from = 0)
    {
        var c = EqualityComparer<T>.Default;
        for (int i = Rel(from, _n); i < _n; i++)
        if (c.Equals(_a[i], v) || Js.SameValueZero(_a[i], v))
            return true;
        return false;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool StrictEq(EqualityComparer<T> c, T a, T b)
    {
        if (typeof(T) == typeof(double))
            return (double)(object)a! == (double)(object)b!;   // NaN never equal, -0 == 0
        if (typeof(T) == typeof(object))
            return Js.StrictEquals(a, b);
        if (typeof(T) == typeof(double?))
            return (double?)(object?)a == (double?)(object?)b;
        return c.Equals(a, b);
    }

    public T find(Func<T, bool> f)
    {
        for (int i = 0; i < _n; i++)
        {
            var x = _a[i];
            if (f(x))
                return x;
        }
        return Missing;
    }
    public T find(Func<T, double, bool> f)
    {
        for (int i = 0; i < _n; i++)
        {
            var x = _a[i];
            if (f(x, i))
                return x;
        }
        return Missing;
    }
    public T find(Func<T, double, JsArray<T>, bool> f)
    {
        for (int i = 0; i < _n; i++)
        {
            var x = _a[i];
            if (f(x, i, this))
                return x;
        }
        return Missing;
    }
    public T findLast(Func<T, bool> f)
    {
        for (int i = _n - 1; i >= 0; i--)
        {
            var x = _a[i];
            if (f(x))
                return x;
        }
        return Missing;
    }
    public T findLast(Func<T, double, bool> f)
    {
        for (int i = _n - 1; i >= 0; i--)
        {
            var x = _a[i];
            if (f(x, i))
                return x;
        }
        return Missing;
    }
    public double findIndex(Func<T, bool> f)
    {
        for (int i = 0; i < _n; i++)
        if (f(_a[i]))
            return i;
        return -1;
    }
    public double findIndex(Func<T, double, bool> f)
    {
        for (int i = 0; i < _n; i++)
        if (f(_a[i], i))
            return i;
        return -1;
    }
    public double findLastIndex(Func<T, bool> f)
    {
        for (int i = _n - 1; i >= 0; i--)
        if (f(_a[i]))
            return i;
        return -1;
    }
    public double findLastIndex(Func<T, double, bool> f)
    {
        for (int i = _n - 1; i >= 0; i--)
        if (f(_a[i], i))
            return i;
        return -1;
    }

    public bool some(Func<T, bool> f)
    {
        for (int i = 0; i < _n; i++)
        if (f(_a[i]))
            return true;
        return false;
    }
    public bool some(Func<T, double, bool> f)
    {
        for (int i = 0; i < _n; i++)
        if (f(_a[i], i))
            return true;
        return false;
    }
    public bool some(Func<T, double, JsArray<T>, bool> f)
    {
        for (int i = 0; i < _n; i++)
        if (f(_a[i], i, this))
            return true;
        return false;
    }
    public bool every(Func<T, bool> f)
    {
        for (int i = 0; i < _n; i++)
        if (!f(_a[i]))
            return false;
        return true;
    }
    public bool every(Func<T, double, bool> f)
    {
        for (int i = 0; i < _n; i++)
        if (!f(_a[i], i))
            return false;
        return true;
    }
    public bool every(Func<T, double, JsArray<T>, bool> f)
    {
        for (int i = 0; i < _n; i++)
        if (!f(_a[i], i, this))
            return false;
        return true;
    }

    // JS iteration methods visit indices < the length at call time, reading the live element each step.
    public void forEach(Action<T> f)
    {
        int n = _n;
        for (int i = 0; i < n && i < _n; i++)
            f(_a[i]);
    }
    public void forEach(Action<T, double> f)
    {
        int n = _n;
        for (int i = 0; i < n && i < _n; i++)
            f(_a[i], i);
    }
    public void forEach(Action<T, double, JsArray<T>> f)
    {
        int n = _n;
        for (int i = 0; i < n && i < _n; i++)
            f(_a[i], i, this);
    }

    public JsArray<R> map<R>(Func<T, R> f)
    {
        int n = _n;
        var r = new JsArray<R>(n);
        for (int i = 0; i < n && i < _n; i++)
            r.push(f(_a[i]));
        return r;
    }
    public JsArray<R> map<R>(Func<T, double, R> f)
    {
        int n = _n;
        var r = new JsArray<R>(n);
        for (int i = 0; i < n && i < _n; i++)
            r.push(f(_a[i], i));
        return r;
    }
    public JsArray<R> map<R>(Func<T, double, JsArray<T>, R> f)
    {
        int n = _n;
        var r = new JsArray<R>(n);
        for (int i = 0; i < n && i < _n; i++)
            r.push(f(_a[i], i, this));
        return r;
    }
    /// <summary><c>xs.map(f).filter(Boolean)</c> in one pass (tsnet fuses the pair: the mapped array is never observable,
    /// and the truthiness test has no effects); <paramref name="keep"/> is the typed truthiness test.</summary>
    public JsArray<R> mapKeep<R>(Func<T, R> f, Func<R, bool> keep)
    {
        int n = _n;
        var r = new JsArray<R>(n);
        for (int i = 0; i < n && i < _n; i++)
        {
            var v = f(_a[i]);
            if (keep(v))
                r.push(v);
        }
        return r;
    }
    public JsArray<R> mapKeep<R>(Func<T, double, R> f, Func<R, bool> keep)
    {
        int n = _n;
        var r = new JsArray<R>(n);
        for (int i = 0; i < n && i < _n; i++)
        {
            var v = f(_a[i], i);
            if (keep(v))
                r.push(v);
        }
        return r;
    }
    public JsArray<R> mapKeep<R>(Func<T, double, JsArray<T>, R> f, Func<R, bool> keep)
    {
        int n = _n;
        var r = new JsArray<R>(n);
        for (int i = 0; i < n && i < _n; i++)
        {
            var v = f(_a[i], i, this);
            if (keep(v))
                r.push(v);
        }
        return r;
    }

    public JsArray<T> filter(Func<T, bool> f)
    {
        int n = _n;
        var r = new JsArray<T>();
        for (int i = 0; i < n && i < _n; i++)
        {
            var x = _a[i];
            if (f(x))
                r.push(x);
        }
        return r;
    }
    public JsArray<T> filter(Func<T, double, bool> f)
    {
        int n = _n;
        var r = new JsArray<T>();
        for (int i = 0; i < n && i < _n; i++)
        {
            var x = _a[i];
            if (f(x, i))
                r.push(x);
        }
        return r;
    }
    public JsArray<T> filter(Func<T, double, JsArray<T>, bool> f)
    {
        int n = _n;
        var r = new JsArray<T>();
        for (int i = 0; i < n && i < _n; i++)
        {
            var x = _a[i];
            if (f(x, i, this))
                r.push(x);
        }
        return r;
    }
    /// <summary><c>filter</c> whose predicate is a type guard: the result has the narrowed element type. A guard is never
    /// checked in JS (`(m): m is MemberSummary => !!m` over spread copies `{ ...s, dead }`): an element that is not an
    /// <typeparamref name="R"/> passes through the dynamic conversion instead of a cast that would throw.</summary>
    public JsArray<R> filterAs<R>(Func<T, bool> f)
    {
        var r = new JsArray<R>();
        int n = _n;
        for (int i = 0; i < n && i < _n; i++)
        {
            var x = _a[i];
            if (f(x))
                r.push(x is R rx ? rx : JsDyn.Coerce<R>(x));
        }
        return r;
    }
    public JsArray<R> filterAs<R>(Func<T, double, bool> f)
    {
        var r = new JsArray<R>();
        int n = _n;
        for (int i = 0; i < n && i < _n; i++)
        {
            var x = _a[i];
            if (f(x, i))
                r.push(x is R rx ? rx : JsDyn.Coerce<R>(x));
        }
        return r;
    }

    public A reduce<A>(Func<A, T, A> f, A init)
    {
        var a = init;
        int n = _n;
        for (int i = 0; i < n && i < _n; i++)
            a = f(a, _a[i]);
        return a;
    }
    public A reduce<A>(Func<A, T, double, A> f, A init)
    {
        var a = init;
        int n = _n;
        for (int i = 0; i < n && i < _n; i++)
            a = f(a, _a[i], i);
        return a;
    }
    public A reduce<A>(Func<A, T, double, JsArray<T>, A> f, A init)
    {
        var a = init;
        int n = _n;
        for (int i = 0; i < n && i < _n; i++)
            a = f(a, _a[i], i, this);
        return a;
    }
    public T reduce(Func<T, T, T> f)
    {
        if (_n == 0)
            throw new JsError.TypeError("Reduce of empty array with no initial value");
        var a = _a[0];
        int n = _n;
        for (int i = 1; i < n && i < _n; i++)
            a = f(a, _a[i]);
        return a;
    }
    public T reduce(Func<T, T, double, T> f)
    {
        if (_n == 0)
            throw new JsError.TypeError("Reduce of empty array with no initial value");
        var a = _a[0];
        int n = _n;
        for (int i = 1; i < n && i < _n; i++)
            a = f(a, _a[i], i);
        return a;
    }
    public A reduceRight<A>(Func<A, T, A> f, A init)
    {
        var a = init;
        for (int i = _n - 1; i >= 0; i--)
        if (i < _n)
            a = f(a, _a[i]);
        return a;
    }
    public A reduceRight<A>(Func<A, T, double, A> f, A init)
    {
        var a = init;
        for (int i = _n - 1; i >= 0; i--)
        if (i < _n)
            a = f(a, _a[i], i);
        return a;
    }
    public A reduceRight<A>(Func<A, T, double, JsArray<T>, A> f, A init)
    {
        var a = init;
        for (int i = _n - 1; i >= 0; i--)
        if (i < _n)
            a = f(a, _a[i], i, this);
        return a;
    }
    public T reduce(Func<T, T, double, JsArray<T>, T> f)
    {
        if (_n == 0)
            throw new JsError.TypeError("Reduce of empty array with no initial value");
        var a = _a[0];
        int n = _n;
        for (int i = 1; i < n && i < _n; i++)
            a = f(a, _a[i], i, this);
        return a;
    }
    public T reduceRight(Func<T, T, double, JsArray<T>, T> f)
    {
        if (_n == 0)
            throw new JsError.TypeError("Reduce of empty array with no initial value");
        var a = _a[_n - 1];
        for (int i = _n - 2; i >= 0; i--)
        if (i < _n)
            a = f(a, _a[i], i, this);
        return a;
    }
    public T reduceRight(Func<T, T, T> f)
    {
        if (_n == 0)
            throw new JsError.TypeError("Reduce of empty array with no initial value");
        var a = _a[_n - 1];
        for (int i = _n - 2; i >= 0; i--)
        if (i < _n)
            a = f(a, _a[i]);
        return a;
    }
    public T reduceRight(Func<T, T, double, T> f)
    {
        if (_n == 0)
            throw new JsError.TypeError("Reduce of empty array with no initial value");
        var a = _a[_n - 1];
        for (int i = _n - 2; i >= 0; i--)
        if (i < _n)
            a = f(a, _a[i], i);
        return a;
    }

    public JsArray<R> flatMap<R>(Func<T, JsArray<R>> f)
    {
        var r = new JsArray<R>();
        int n = _n;
        for (int i = 0; i < n && i < _n; i++)
            r.__addAll(f(_a[i]));
        return r;
    }
    public JsArray<R> flatMap<R>(Func<T, double, JsArray<R>> f)
    {
        var r = new JsArray<R>();
        int n = _n;
        for (int i = 0; i < n && i < _n; i++)
            r.__addAll(f(_a[i], i));
        return r;
    }
    public JsArray<R> flatMapAny<R>(Func<T, object?> f) => flatMapAny<R>((x, _) => f(x));
    /// <summary>flatMap whose callback returns either an element or an array of elements.</summary>
    public JsArray<R> flatMapAny<R>(Func<T, double, object?> f)
    {
        var r = new JsArray<R>();
        int n = _n;
        for (int i = 0; i < n && i < _n; i++)
        {
            var x = f(_a[i], i);
            if (x is IJsArray xa)
            {
                for (int k = 0; k < xa.Count; k++)
                    r.push(JsDyn.Coerce<R>(xa.GetBoxed(k)));
            }
            else
                r.push(JsDyn.Coerce<R>(x));
        }
        return r;
    }

    public JsArray<T> slice() => new JsArray<T>(this);
    public JsArray<T> slice(double start, double end = double.PositiveInfinity)
    {
        int s = Rel(start, _n), e = RelEnd(end, _n);
        int len = Math.Max(0, e - s);
        var r = new JsArray<T>(len);
        if (len > 0)
            Array.Copy(_a, s, r._a, 0, len);
        r._n = len;
        return r;
    }

    public JsArray<T> concat() => new JsArray<T>(this);
    public JsArray<T> concat(JsArray<T> other)
    {
        var r = new JsArray<T>(_n + other._n);
        Array.Copy(_a, r._a, _n);
        Array.Copy(other._a, 0, r._a, _n, other._n);
        r._n = _n + other._n;
        return r;
    }
    public JsArray<T> concat(params JsArray<T>[] others)
    {
        var r = new JsArray<T>(this);
        foreach (var o in others)
            r.__addAll(o);
        return r;
    }
    /// <summary><c>concat(x)</c> with a single non-array element.</summary>
    public JsArray<T> concatItem(T item)
    {
        var r = new JsArray<T>(this);
        r.push(item);
        return r;
    }
    /// <summary><c>a.concat(...xs)</c>: each element of the spread is one concat argument — an array's elements are
    /// appended, any other value is appended itself.</summary>
    public JsArray<T> concatSpread(IEnumerable<object?> items)
    {
        var r = new JsArray<T>(this);
        foreach (var it in items)
        {
            if (it is IJsArray ja)
            {
                for (int i = 0; i < ja.Count; i++)
                    r.push(JsDyn.Coerce<T>(ja.GetBoxed(i)));
            }
            else
                r.push(JsDyn.Coerce<T>(it));
        }
        return r;
    }

    public string join() => join(",");
    public string join(string sep)
    {
        if (_n == 0)
            return "";
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < _n; i++)
        {
            if (i > 0)
                sb.Append(sep);
            var x = _a[i];
            if (x is not null && x is not JsNull)
                sb.Append(Js.ToStr(x));
        }
        return sb.ToString();
    }
    /// <summary>JS <c>arr.toString()</c> / <c>String(arr)</c>.</summary>
    public override string ToString() => join(",");

    public JsIterator<double> keys() => JsIterator.From(KeysSeq());
    private IEnumerable<double> KeysSeq()
    {
        for (int i = 0; i < _n; i++)
            yield return i;
    }
    public JsIterator<T> values() => JsIterator.From(this);
    void IJsBulk<T>.AppendTo(JsArray<T> dst) => dst.__addAll(ReferenceEquals(dst, this) ? new JsArray<T>(ToArray(), true) : this);

    // ── iteration (live length, like JS array iterators) ───────────────────────────────────────

    public Enumerator GetEnumerator() => new(this);
    IEnumerator<T> IEnumerable<T>.GetEnumerator() => new Enumerator(this);
    IEnumerator IEnumerable.GetEnumerator() => new Enumerator(this);

    public struct Enumerator : IEnumerator<T>
    {
        private readonly JsArray<T> _arr;
        private int _i;
        public Enumerator(JsArray<T> a)
        {
            _arr = a;
            _i = -1;
        }
        public T Current => _arr._a[_i];
        object? IEnumerator.Current => Current;
        public bool MoveNext() => ++_i < _arr._n;
        public void Reset() => _i = -1;
        public void Dispose()
        {
        }
    }

    // ── IList / IJsArray plumbing ──────────────────────────────────────────────────────────────

    public int IndexOf(T item) => (int)indexOf(item);
    public void Insert(int index, T item) => SpliceCore(index, 0, new[] { item });
    public void RemoveAt(int index) => SpliceCore(index, 1, Array.Empty<T>());
    public void Add(T item) => push(item);
    public void Clear()
    {
        SetCount(0);
    }
    public bool Contains(T item) => includes(item);
    public void CopyTo(T[] array, int arrayIndex) => Array.Copy(_a, 0, array, arrayIndex, _n);
    public bool Remove(T item)
    {
        int i = IndexOf(item);
        if (i < 0)
            return false;
        RemoveAt(i);
        return true;
    }
    public T[] ToArray()
    {
        var r = new T[_n];
        Array.Copy(_a, r, _n);
        return r;
    }
    public Span<T> AsSpan() => _a.AsSpan(0, _n);

    double IJsNumArray.this[double index] { get => JsDyn.ToNumber(this[index]); set => this[index] = JsDyn.Coerce<T>(value); }
    object? IJsArray.GetBoxed(int i) => i < _n ? _a[i] : null;
    void IJsArray.SetBoxed(int i, object? v) => this[i] = JsDyn.Coerce<T>(v);
    void IJsArray.AddBoxed(object? v) => push(JsDyn.Coerce<T>(v));
    void IJsArray.SetCount(int n) => SetCount(n);

    // IJsObject: arrays enumerate their indices
    string? IJsObject.__className => null;
    void IJsObject.__keys(List<string> into)
    {
        for (int i = 0; i < _n; i++)
            into.Add(JsNumber.ToString(i));
    }
    bool IJsObject.__tryGet(string key, out object? value)
    {
        if (key == "length")
        {
            value = (double)_n;
            return true;
        }
        if (JsRecordKeys.TryArrayIndex(key, out var idx) && idx < _n)
        {
            value = _a[idx];
            return true;
        }
        value = null;
        return false;
    }
    bool IJsObject.__trySet(string key, object? value)
    {
        if (key == "length")
        {
            length = JsDyn.ToNumber(value);
            return true;
        }
        if (JsRecordKeys.TryArrayIndex(key, out var idx))
        {
            this[(double)idx] = JsDyn.Coerce<T>(value);
            return true;
        }
        return false;
    }

    // ── helpers ─────────────────────────────────────────────────────────────────────────────

    internal static double ToIntegerOrInfinity(double d) => double.IsNaN(d) ? 0 : Math.Truncate(d);
    /// <summary>Relative start index (negative counts from the end), clamped to [0, n].</summary>
    internal static int Rel(double rel, int n)
    {
        double r = ToIntegerOrInfinity(rel);
        if (r < 0)
            return (int)Math.Max(n + r, 0);
        return (int)Math.Min(r, n);
    }
    internal static int RelEnd(double rel, int n)
    {
        if (double.IsPositiveInfinity(rel))
            return n;
        return Rel(rel, n);
    }
}

/// <summary>Static <c>Array.*</c>.</summary>
public static class JsArrayStatic
{
    public static JsArray<T> from<T>(IEnumerable<T> items) => new(items);
    public static JsArray<R> from<T, R>(IEnumerable<T> items, Func<T, double, R> map)
    {
        var r = new JsArray<R>();
        int i = 0;
        foreach (var x in items)
            r.push(map(x, i++));
        return r;
    }
    public static JsArray<R> from<T, R>(IEnumerable<T> items, Func<T, R> map)
    {
        var r = new JsArray<R>();
        foreach (var x in items)
            r.push(map(x));
        return r;
    }
    /// <summary><c>Array.from({ length: n }, (_, i) => …)</c>.</summary>
    public static JsArray<R> fromLength<R>(double n, Func<object?, double, R> map)
    {
        var r = new JsArray<R>((int)n);
        for (int i = 0; i < n; i++)
            r.push(map(null, i));
        return r;
    }
    public static JsArray<R> fromLength<R>(double n) => JsArray<R>.WithLength(n);
    public static bool isArray(object? o) => o is IJsArray;
}

/// <summary>Conversions between array element types (TS array covariance: a <c>Dog[]</c> passed as <c>Animal[]</c>).
/// These COPY — a deviation the compile report lists, since JS would alias the same array.</summary>
public static class JsArrayConv
{
    public static JsArray<B> Cast<A, B>(JsArray<A>? src, Func<A, B> conv)
    {
        if (src == null)
            return null!;
        var r = new JsArray<B>(src.Count);
        foreach (var x in src)
            r.push(conv(x));
        // (JS has one array: `any[]` seen as `T[]`, `Shape[]` seen as `Kind[]` — the copy's pushes / reorderings reach the original)
        r._mirror = src;
        return r;
    }
}

/// <summary>"Missing-aware" reads for value-type arrays (JS <c>undefined</c> stays apart from 0 / false):
/// TS <c>arr[i] ?? x</c>, <c>arr.pop()</c>, <c>arr.find(…)</c> typed <c>T | undefined</c>.</summary>
public static class JsArrayN
{
    /// <summary>Element read where undefined must survive for any T (boxed; null when missing).</summary>
    public static object? getAny<T>(this JsArray<T> a, double index) => index >= 0 && index < a._n && index == Math.Floor(index) ? a._a[(int)index] : null;
    public static T? getN<T>(this JsArray<T> a, double index) where T : struct => index >= 0 && index < a._n && index == Math.Floor(index) ? a._a[(int)index] : null;
    public static T? popN<T>(this JsArray<T> a) where T : struct => a._n == 0 ? null : a.pop();
    public static T? shiftN<T>(this JsArray<T> a) where T : struct => a._n == 0 ? null : a.shift();
    public static T? atN<T>(this JsArray<T> a, double index) where T : struct
    {
        double rel = JsArray<T>.ToIntegerOrInfinity(index);
        double k = rel >= 0 ? rel : a._n + rel;
        return k >= 0 && k < a._n ? a._a[(int)k] : null;
    }
    public static T? findN<T>(this JsArray<T> a, Func<T, bool> f) where T : struct
    {
        for (int i = 0; i < a._n; i++)
        {
            var x = a._a[i];
            if (f(x))
                return x;
        }
        return null;
    }
    public static T? findN<T>(this JsArray<T> a, Func<T, double, bool> f) where T : struct
    {
        for (int i = 0; i < a._n; i++)
        {
            var x = a._a[i];
            if (f(x, i))
                return x;
        }
        return null;
    }
    public static T? findN<T>(this JsArray<T> a, Func<T, double, JsArray<T>, bool> f) where T : struct
    {
        for (int i = 0; i < a._n; i++)
        {
            var x = a._a[i];
            if (f(x, i, a))
                return x;
        }
        return null;
    }
    public static T? findLastN<T>(this JsArray<T> a, Func<T, bool> f) where T : struct
    {
        for (int i = a._n - 1; i >= 0; i--)
        {
            var x = a._a[i];
            if (f(x))
                return x;
        }
        return null;
    }
    public static T? findLastN<T>(this JsArray<T> a, Func<T, double, bool> f) where T : struct
    {
        for (int i = a._n - 1; i >= 0; i--)
        {
            var x = a._a[i];
            if (f(x, i))
                return x;
        }
        return null;
    }
}
