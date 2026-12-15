using System.Collections;
using System.Globalization;

namespace BdvEngine.Three;

// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────
// JS runtime conveniences for ported TS game code (arrays, Map/Set with JS iteration semantics, Object.*,
// number formatting). Spelled like JS so a TS file ports line by line:
//   list.find(x => x.alive)   list.some(...)   list.sort((a, b) => a.d - b.d)   list.slice(1)   list.join(", ")
//   var m = new JsMap<int, Unit>(); m.set(u.id, u); foreach (var u in m.values()) ...; m.delete(id); m.size
//   JsObject.keys(dict)   JsObject.entries(dict)   JsObject.fromEntries(list.map(x => (x.id, x)))
//   (0.125).toFixed(2) == "0.13"   JsNum.String(1.5) == "1.5"   JsNum.parseInt("12px") == 12
// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────

/// <summary>More JS Array methods on <see cref="List{T}"/> / arrays / sequences (see also <see cref="JsArrayExtensions"/>).</summary>
public static class JsArrayMore
{
    public static T? find<T>(this IEnumerable<T> e, Func<T, bool> f)
    {
        foreach (var x in e)
        if (f(x))
            return x;
        return default;
    }
    public static T? find<T>(this IList<T> e, Func<T, int, bool> f)
    {
        for (int i = 0; i < e.Count; i++)
        if (f(e[i], i))
            return e[i];
        return default;
    }
    public static int findIndex<T>(this IList<T> e, Func<T, bool> f)
    {
        for (int i = 0; i < e.Count; i++)
        if (f(e[i]))
            return i;
        return -1;
    }
    public static int findIndex<T>(this IList<T> e, Func<T, int, bool> f)
    {
        for (int i = 0; i < e.Count; i++)
        if (f(e[i], i))
            return i;
        return -1;
    }
    public static T? findLast<T>(this IList<T> e, Func<T, bool> f)
    {
        for (int i = e.Count - 1; i >= 0; i--)
        if (f(e[i]))
            return e[i];
        return default;
    }
    public static int findLastIndex<T>(this IList<T> e, Func<T, bool> f)
    {
        for (int i = e.Count - 1; i >= 0; i--)
        if (f(e[i]))
            return i;
        return -1;
    }
    public static bool some<T>(this IEnumerable<T> e, Func<T, bool> f)
    {
        foreach (var x in e)
        if (f(x))
            return true;
        return false;
    }
    public static bool some<T>(this IList<T> e, Func<T, int, bool> f)
    {
        for (int i = 0; i < e.Count; i++)
        if (f(e[i], i))
            return true;
        return false;
    }
    public static bool every<T>(this IEnumerable<T> e, Func<T, bool> f)
    {
        foreach (var x in e)
        if (!f(x))
            return false;
        return true;
    }
    public static bool every<T>(this IList<T> e, Func<T, int, bool> f)
    {
        for (int i = 0; i < e.Count; i++)
        if (!f(e[i], i))
            return false;
        return true;
    }
    public static List<TR> map<T, TR>(this IList<T> e, Func<T, int, TR> f)
    {
        var r = new List<TR>(e.Count);
        for (int i = 0; i < e.Count; i++)
            r.Add(f(e[i], i));
        return r;
    }
    public static List<T> filter<T>(this IList<T> e, Func<T, int, bool> f)
    {
        var r = new List<T>();
        for (int i = 0; i < e.Count; i++)
        if (f(e[i], i))
            r.Add(e[i]);
        return r;
    }
    public static List<TR> flatMap<T, TR>(this IEnumerable<T> e, Func<T, IEnumerable<TR>> f)
    {
        var r = new List<TR>();
        foreach (var x in e)
            r.AddRange(f(x));
        return r;
    }
    public static List<T> flat<T>(this IEnumerable<IEnumerable<T>> e)
    {
        var r = new List<T>();
        foreach (var x in e)
            r.AddRange(x);
        return r;
    }
    public static TA reduce<T, TA>(this IEnumerable<T> e, Func<TA, T, TA> f, TA init)
    {
        var a = init;
        foreach (var x in e)
            a = f(a, x);
        return a;
    }
    public static TA reduce<T, TA>(this IList<T> e, Func<TA, T, int, TA> f, TA init)
    {
        var a = init;
        for (int i = 0; i < e.Count; i++)
            a = f(a, e[i], i);
        return a;
    }
    /// <summary>No initial value: the first element starts the fold (throws on an empty list, like JS).</summary>
    public static T reduce<T>(this IList<T> e, Func<T, T, T> f)
    {
        if (e.Count == 0)
            throw new InvalidOperationException("Reduce of empty array with no initial value");
        var a = e[0];
        for (int i = 1; i < e.Count; i++)
            a = f(a, e[i]);
        return a;
    }
    public static int lastIndexOf<T>(this IList<T> e, T item)
    {
        var c = EqualityComparer<T>.Default;
        for (int i = e.Count - 1; i >= 0; i--)
        if (c.Equals(e[i], item))
            return i;
        return -1;
    }
    /// <summary>JS <c>slice(start, end)</c>: negative indices count from the end; a new list.</summary>
    public static List<T> slice<T>(this IList<T> e, int start = 0, int? end = null)
    {
        int n = e.Count, s = start < 0 ? Math.Max(0, n + start) : Math.Min(start, n);
        int en = end is int x ? (x < 0 ? Math.Max(0, n + x) : Math.Min(x, n)) : n;
        var r = new List<T>(Math.Max(0, en - s));
        for (int i = s; i < en; i++)
            r.Add(e[i]);
        return r;
    }
    /// <summary>JS <c>splice(start, deleteCount, ...items)</c>: removes and returns the removed elements.</summary>
    public static List<T> splice<T>(this List<T> list, int start, int? deleteCount = null, params T[] items)
    {
        int n = list.Count, s = start < 0 ? Math.Max(0, n + start) : Math.Min(start, n);
        int dc = deleteCount is int d ? Math.Clamp(d, 0, n - s) : n - s;
        var removed = list.GetRange(s, dc);
        list.RemoveRange(s, dc);
        if (items.Length > 0)
            list.InsertRange(s, items);
        return removed;
    }
    public static T? shift<T>(this List<T> list)
    {
        if (list.Count == 0)
            return default;
        var v = list[0];
        list.RemoveAt(0);
        return v;
    }
    public static int unshift<T>(this List<T> list, params T[] items)
    {
        list.InsertRange(0, items);
        return list.Count;
    }
    public static List<T> concat<T>(this IEnumerable<T> e, params IEnumerable<T>[] more)
    {
        var r = new List<T>(e);
        foreach (var m in more)
            r.AddRange(m);
        return r;
    }
    public static List<T> concat<T>(this IEnumerable<T> e, T item)
    {
        var r = new List<T>(e) { item };
        return r;
    }
    public static string join<T>(this IEnumerable<T> e, string sep = ",") => string.Join(sep, e.Select(x => JsNum.Str(x)));
    /// <summary>In-place reverse that returns the list (JS <c>reverse()</c>).</summary>
    public static List<T> reverse<T>(this List<T> list)
    {
        list.Reverse();
        return list;
    }
    public static List<T> fill<T>(this List<T> list, T v, int start = 0, int? end = null)
    {
        int en = end ?? list.Count;
        for (int i = start; i < en; i++)
            list[i] = v;
        return list;
    }
    public static T[] fill<T>(this T[] arr, T v)
    {
        Array.Fill(arr, v);
        return arr;
    }
    public static T? at<T>(this IList<T> e, int i)
    {
        int k = i < 0 ? e.Count + i : i;
        return k >= 0 && k < e.Count ? e[k] : default;
    }
    public static List<int> keys<T>(this IList<T> e) => Enumerable.Range(0, e.Count).ToList();
    public static IEnumerable<(int, T)> entries<T>(this IList<T> e)
    {
        for (int i = 0; i < e.Count; i++)
            yield return (i, e[i]);
    }

    /// <summary>JS <c>sort(cmp)</c>: STABLE (like V8's TimSort; <see cref="List{T}.Sort()"/> is not), in place, returns the list.
    /// The comparator returns a number like JS (negative / 0 / positive; NaN counts as 0).</summary>
    public static List<T> sort<T>(this List<T> list, Func<T, T, double> cmp)
    {
        if (list.Count < 2)
            return list;
        var a = list.ToArray();
        var tmp = new T[a.Length];
        MergeSort(a, tmp, 0, a.Length, cmp);
        for (int i = 0; i < a.Length; i++)
            list[i] = a[i];
        return list;
    }
    public static T[] sort<T>(this T[] arr, Func<T, T, double> cmp)
    {
        if (arr.Length > 1)
            MergeSort(arr, new T[arr.Length], 0, arr.Length, cmp);
        return arr;
    }
    /// <summary>JS <c>sort()</c> without a comparator: compares the elements' JS string forms (numbers sort as text, like JS).</summary>
    public static List<T> sort<T>(this List<T> list) => list.sort((x, y) => string.CompareOrdinal(JsNum.Str(x), JsNum.Str(y)));
    /// <summary>Non-mutating JS <c>toSorted(cmp)</c>.</summary>
    public static List<T> toSorted<T>(this IEnumerable<T> e, Func<T, T, double> cmp) => new List<T>(e).sort(cmp);

    private static void MergeSort<T>(T[] a, T[] tmp, int lo, int hi, Func<T, T, double> cmp)
    {
        int n = hi - lo;
        if (n < 12)
        {
            for (int i = lo + 1; i < hi; i++)
            {
                var x = a[i];
                int j = i - 1;
                while (j >= lo && Cmp(cmp, a[j], x) > 0)
                {
                    a[j + 1] = a[j];
                    j--;
                }
                a[j + 1] = x;
            }
            return;
        }
        int mid = lo + n / 2;
        MergeSort(a, tmp, lo, mid, cmp);
        MergeSort(a, tmp, mid, hi, cmp);
        if (Cmp(cmp, a[mid - 1], a[mid]) <= 0)
            return;
        Array.Copy(a, lo, tmp, lo, n);
        int p = lo, q = mid, k = lo;
        while (p < mid && q < hi)
            a[k++] = Cmp(cmp, tmp[q], tmp[p]) < 0 ? tmp[q++] : tmp[p++];
        while (p < mid)
            a[k++] = tmp[p++];
        while (q < hi)
            a[k++] = tmp[q++];
    }
    private static double Cmp<T>(Func<T, T, double> cmp, T x, T y)
    {
        double c = cmp(x, y);
        return double.IsNaN(c) ? 0 : c;
    }

    /// <summary>JS <c>Math.max(...arr)</c> / <c>Math.min(...arr)</c> (−∞ / +∞ for an empty list).</summary>
    public static double maxOf(this IEnumerable<double> e)
    {
        double m = double.NegativeInfinity;
        foreach (var d in e)
        {
            if (double.IsNaN(d))
                return d;
            if (d > m)
                m = d;
        }
        return m;
    }
    public static double minOf(this IEnumerable<double> e)
    {
        double m = double.PositiveInfinity;
        foreach (var d in e)
        {
            if (double.IsNaN(d))
                return d;
            if (d < m)
                m = d;
        }
        return m;
    }
}

/// <summary>JS <c>Object.keys / values / entries / fromEntries / assign</c> over dictionaries (insertion order).</summary>
public static class JsObject
{
    public static List<string> keys<V>(IDictionary<string, V> d) => d.Keys.ToList();
    public static List<V> values<K, V>(IDictionary<K, V> d) => d.Values.ToList();
    public static List<(K, V)> entries<K, V>(IDictionary<K, V> d) => d.Select(kv => (kv.Key, kv.Value)).ToList();
    public static Dictionary<K, V> fromEntries<K, V>(IEnumerable<(K, V)> e) where K : notnull
    {
        var d = new Dictionary<K, V>();
        foreach (var (k, v) in e)
            d[k] = v;   // later duplicates win, like JS (and keep the first one's position)
        return d;
    }
    public static Dictionary<K, V> assign<K, V>(Dictionary<K, V> target, params IDictionary<K, V>[] sources) where K : notnull
    {
        foreach (var s in sources)
        foreach (var kv in s)
            target[kv.Key] = kv.Value;
        return target;
    }
}

/// <summary>JS number conversions and formatting.</summary>
public static class JsNum
{
    /// <summary>JS <c>String(x)</c> / template-literal formatting: numbers like JS, bools "true"/"false", null "null".</summary>
    public static string Str(object? o) => o switch
    {
        null => "null",
        string s => s,
        double d => JsMath.NumberToString(d),
        float f => JsMath.NumberToString(f),
        int i => i.ToString(CultureInfo.InvariantCulture),
        long l => l.ToString(CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        IFormattable fm => fm.ToString(null, CultureInfo.InvariantCulture),
        _ => o.ToString() ?? "",
    };
    /// <summary>JS <c>String(x)</c> for numbers (Number::toString): shortest round-trip digits, plain notation for
    /// 1e-6 ≤ |x| &lt; 1e21, exponent form otherwise ("1e-7", "1e+21"), "0" for -0, "NaN", "Infinity".</summary>
    public static string String(double d)
    {
        if (double.IsNaN(d))
            return "NaN";
        if (double.IsInfinity(d))
            return d > 0 ? "Infinity" : "-Infinity";
        if (d == 0)
            return "0";
        bool neg = d < 0;
        if (neg)
            d = -d;
        var r = d.ToString("R", CultureInfo.InvariantCulture);
        int ei = r.IndexOf('E');
        int e10 = 0;
        var m = r;
        if (ei >= 0)
        {
            m = r[..ei];
            e10 = int.Parse(r[(ei + 1)..], CultureInfo.InvariantCulture);
        }
        int dot = m.IndexOf('.');
        string ip = dot < 0 ? m : m[..dot], fp = dot < 0 ? "" : m[(dot + 1)..], all = ip + fp;
        int lz = 0;
        while (lz < all.Length && all[lz] == '0')
            lz++;
        var digits = all[lz..].TrimEnd('0');
        int n = ip.Length + e10 - lz, k = digits.Length;      // value = 0.digits × 10^n
        string s;
        if (k <= n && n <= 21)
            s = digits + new string('0', n - k);
        else if (0 < n && n <= 21)
            s = digits[..n] + "." + digits[n..];
        else if (-6 < n && n <= 0)
            s = "0." + new string('0', -n) + digits;
        else
        {
            int e = n - 1;
            s = (k == 1 ? digits : digits[..1] + "." + digits[1..]) + "e" + (e < 0 ? "-" : "+") + System.Math.Abs(e).ToString(CultureInfo.InvariantCulture);
        }
        return (neg ? "-" : "") + s;
    }

    /// <summary>JS <c>x.toFixed(f)</c>: the exact binary value rounded to f decimals, ties away from zero (V8:
    /// (0.125).toFixed(2) = "0.13", (1.005).toFixed(2) = "1.00", (2.5).toFixed(0) = "3", (-0.5).toFixed(0) = "-1").</summary>
    public static string toFixed(double x, int f)
    {
        if (double.IsNaN(x))
            return "NaN";
        if (System.Math.Abs(x) >= 1e21)
            return String(x);
        bool neg = x < 0;
        if (neg)
            x = -x;
        long bits = BitConverter.DoubleToInt64Bits(x);
        int exp = (int)((bits >> 52) & 0x7FF);
        long mant = bits & 0xFFFFFFFFFFFFFL;
        if (exp == 0)
            exp = 1;
        else
            mant |= 1L << 52;
        exp -= 1075;                                            // x = mant × 2^exp exactly
        var num = new System.Numerics.BigInteger(mant) * System.Numerics.BigInteger.Pow(10, f);
        System.Numerics.BigInteger n;
        if (exp >= 0)
            n = num << exp;
        else
        {
            var den = System.Numerics.BigInteger.One << -exp;
            n = System.Numerics.BigInteger.DivRem(num, den, out var rem);
            if (rem * 2 >= den)
                n += 1;                         // ties → larger magnitude
        }
        var s = n.ToString(CultureInfo.InvariantCulture);
        if (f > 0)
        {
            if (s.Length <= f)
                s = new string('0', f - s.Length + 1) + s;
            s = s[..^f] + "." + s[^f..];
        }
        return (neg && n != 0 ? "-" : neg ? "-" : "") + s;
    }
    /// <summary>JS <c>parseInt(s, 10)</c>: leading whitespace, sign and digits; NaN when none.</summary>
    public static double parseInt(string? s, int radix = 10)
    {
        if (s == null)
            return double.NaN;
        int i = 0;
        while (i < s.Length && char.IsWhiteSpace(s[i]))
            i++;
        bool neg = false;
        if (i < s.Length && (s[i] == '+' || s[i] == '-'))
        {
            neg = s[i] == '-';
            i++;
        }
        if (radix == 16 && i + 1 < s.Length && s[i] == '0' && (s[i + 1] == 'x' || s[i + 1] == 'X'))
            i += 2;
        double v = 0;
        int start = i;
        for (; i < s.Length; i++)
        {
            int dgt = s[i] >= '0' && s[i] <= '9' ? s[i] - '0' : s[i] >= 'a' && s[i] <= 'z' ? s[i] - 'a' + 10 : s[i] >= 'A' && s[i] <= 'Z' ? s[i] - 'A' + 10 : 99;
            if (dgt >= radix)
                break;
            v = v * radix + dgt;
        }
        return i == start ? double.NaN : neg ? -v : v;
    }
    /// <summary>JS <c>parseFloat(s)</c>: the longest numeric prefix; NaN when none.</summary>
    public static double parseFloat(string? s)
    {
        if (s == null)
            return double.NaN;
        var t = s.TrimStart();
        if (t.StartsWith("Infinity") || t.StartsWith("+Infinity"))
            return double.PositiveInfinity;
        if (t.StartsWith("-Infinity"))
            return double.NegativeInfinity;
        int i = 0;
        if (i < t.Length && (t[i] == '+' || t[i] == '-'))
            i++;
        bool digits = false, dot = false;
        for (; i < t.Length; i++)
        {
            if (char.IsAsciiDigit(t[i]))
                digits = true;
            else if (t[i] == '.' && !dot)
                dot = true;
            else if ((t[i] == 'e' || t[i] == 'E') && digits)
            {
                int j = i + 1;
                if (j < t.Length && (t[j] == '+' || t[j] == '-'))
                    j++;
                if (j < t.Length && char.IsAsciiDigit(t[j]))
                {
                    i = j;
                    while (i < t.Length && char.IsAsciiDigit(t[i]))
                        i++;
                }
                break;
            }
            else
                break;
        }
        if (!digits)
            return double.NaN;
        return double.Parse(t[..i], NumberStyles.Float, CultureInfo.InvariantCulture);
    }
    /// <summary>JS unary <c>+s</c> / <c>Number(s)</c> for strings: the whole string must be numeric ("" → 0).</summary>
    public static double Number(string? s)
    {
        if (s == null)
            return 0;
        var t = s.Trim();
        if (t.Length == 0)
            return 0;
        if (t == "Infinity" || t == "+Infinity")
            return double.PositiveInfinity;
        if (t == "-Infinity")
            return double.NegativeInfinity;
        if (t.StartsWith("0x") || t.StartsWith("0X"))
            return long.TryParse(t[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var h) ? h : double.NaN;
        return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.NaN;
    }
    public static bool isFinite(double d) => double.IsFinite(d);
    public static bool isNaN(double d) => double.IsNaN(d);
    public static bool isInteger(double d) => double.IsFinite(d) && System.Math.Floor(d) == d;
}

/// <summary>JS number methods as extensions (<c>x.toFixed(2)</c>, <c>n.toLocaleString()</c>).</summary>
public static class JsNumberExtensions
{
    extension(double d)
    {
        /// <summary>JS <c>toFixed(digits)</c> (exact, see <see cref="JsNum.toFixed"/>).</summary>
        public string toFixed(int digits = 0) => JsNum.toFixed(d, digits);
        /// <summary>JS <c>toLocaleString('en-US')</c>: thousands separators, at most 3 fraction digits.</summary>
        public string toLocaleString()
        {
            if (double.IsNaN(d))
                return "NaN";
            if (double.IsInfinity(d))
                return d > 0 ? "∞" : "-∞";
            return d.ToString("#,##0.###", CultureInfo.InvariantCulture);
        }
        /// <summary>JS <c>String(x)</c>.</summary>
        public string toString() => JsMath.NumberToString(d);
    }
}

/// <summary>
/// JS <c>Map</c>: insertion-ordered, and safe to mutate while iterating with JS semantics — entries deleted before
/// they are reached are skipped, entries added during iteration are visited, a deleted-then-re-added key moves to
/// the end. (A plain <see cref="Dictionary{TKey,TValue}"/> reuses freed slots, so its order drifts after removals,
/// and it throws when modified during a foreach — both differ from JS and break seeded parity.)
/// </summary>
public class JsMap<K, V> : IEnumerable<KeyValuePair<K, V>> where K : notnull
{
    // An ordered hash table like V8's OrderedHashMap: entries live in insertion order in one array of
    // (key, value, hash, next) structs, each bucket heads a chain through Next. Deleted entries stay as holes (Next = -1)
    // until a compaction, which never runs while an iterator is active — so iteration has JS semantics. Hashing is
    // specialised by key type (JS numbers: integral values hash as ints; strings: content; objects: identity).
    // JS-number keys that are small non-negative integers (ids, tile indices — most number-keyed maps in game code)
    // use a direct index instead of buckets: _dense[key] = entry + 1 (one load per lookup, and neighbouring keys are
    // neighbours in memory). The map leaves that mode when a key does not fit and re-enters it when it grows.
    private struct Entry
    {
        public K Key;
        public V Value;
        public int Hash;
        public int Next;   // live: next entry in the chain + 1 (0 = end); deleted: -1
    }
    private Entry[] _e = Array.Empty<Entry>();   // one array: fewer allocations, a lookup touches one cache line
    private int[] _buckets = Array.Empty<int>();   // first entry + 1 (0 = empty bucket); length = power of two
    private int[]? _dense;                         // dense mode (double keys only): key → entry + 1
    private int _shift = 32;                       // 32 - log2(_buckets.Length)
    private int _end, _count;
    // Live iteration (JS semantics without a disposal protocol, like V8's OrderedHashTable iterators): compaction may
    // run while iterators exist; it leaves a record of the removed slots in the current epoch, which links to the next
    // epoch, and an iterator that finds its epoch superseded maps its position through the records. clear() bumps
    // _clears (an iterator then restarts at the first entry added since). Epochs exist once the map is iterated.
    private JsIterEpoch? _epoch;
    private int _clears;
    private bool _hashed = typeof(K) != typeof(double);   // double keys start (and try to stay) dense
    private readonly int _kind = s_kind;   // per instance: shared generic code reads a field, not a generic static
    private const int DenseCap = 1 << 22;

    public JsMap()
    {
    }
    public JsMap(IEnumerable<(K, V)> entries)
    {
        foreach (var (k, v) in entries)
            set(k, v);
    }
    public JsMap(IEnumerable<KeyValuePair<K, V>> entries)
    {
        foreach (var kv in entries)
            set(kv.Key, kv.Value);
    }

    public int size => _count;
    // JS keys: undefined is a valid key (object-keyed maps), -0 is stored as +0
    private static readonly K? s_undefinedKey = typeof(K) == typeof(object) ? (K)(object)new object() : default;
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static K IK(K key)
    {
        // object keys: undefined is a sentinel; other reference keys keep null (JS `null` / `undefined` keys of a
        // `Map<string | null, V>` — one C# null for both, the documented null/undefined deviation)
        if (key is null)
            return typeof(K) == typeof(object) ? s_undefinedKey! : key!;
        return key;
    }
    private static K NormKey(K key) => key is double d && d == 0 && double.IsNegative(d) ? (K)(object)0.0 : key;

    // key kinds: 0 = double (JS number), 1 = string, 2 = reference identity, 3 = object (dynamic), 4 = other (EqualityComparer)
    private static readonly int s_kind =
        typeof(K) == typeof(double) ? 0 : typeof(K) == typeof(string) ? 1 : typeof(K) == typeof(object) ? 3
        : !typeof(K).IsValueType && !typeof(K).IsInterface && !typeof(Delegate).IsAssignableFrom(typeof(K)) && !OverridesEquals(typeof(K)) ? 2 : 4;
    private static bool OverridesEquals(Type t)
    {
        for (var b = t; b != null && b != typeof(object); b = b.BaseType)
            if (b.GetMethod("Equals", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly, null, new[] { typeof(object) }, null) != null)
                return true;
        return false;
    }

    /// <summary>Hash of a JS number: integral values (the common keys — ids, tile indices) hash as themselves.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal static int HashNum(double d)
    {
        int i = (int)d;
        if (i == d)
            return i;                     // ±0 → 0
        if (d != d)
            return 0x7FF80000;            // every NaN is the same key (SameValueZero)
        long b = BitConverter.DoubleToInt64Bits(d);
        return (int)b ^ (int)(b >> 32);
    }
    internal static int HashStr(string s)
    {
        // 4 UTF-16 units per step (multiply-xorshift), then the tail
        ref char c0 = ref System.Runtime.InteropServices.MemoryMarshal.GetReference(s.AsSpan());
        int n = s.Length, i = 0;
        ulong h = (ulong)n * 0x9E3779B97F4A7C15UL;
        for (; i + 4 <= n; i += 4)
        {
            h ^= System.Runtime.CompilerServices.Unsafe.ReadUnaligned<ulong>(ref System.Runtime.CompilerServices.Unsafe.As<char, byte>(ref System.Runtime.CompilerServices.Unsafe.Add(ref c0, i)));
            h *= 0xFF51AFD7ED558CCDUL;
            h ^= h >> 32;
        }
        for (; i < n; i++)
        {
            h ^= System.Runtime.CompilerServices.Unsafe.Add(ref c0, i);
            h *= 0xC4CEB9FE1A85EC53UL;
        }
        h ^= h >> 29;
        return (int)h ^ (int)(h >> 32);
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private int Hash(K key)
    {
        if (typeof(K) == typeof(double))
            return HashNum((double)(object)key);
        if (key is null)
            return 0x5bd1e995;   // a null key (see IK)
        switch (_kind)
        {
            case 1:
                return HashStr((string)(object)key);
            case 2:
                return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(key);
            case 3:
                return key is double d ? HashNum(d) : key is string str ? HashStr(str) : EqualityComparer<K>.Default.GetHashCode(key);
            default:
                return EqualityComparer<K>.Default.GetHashCode(key);
        }
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private bool Eq(K a, K b)
    {
        if (typeof(K) == typeof(double))
        {
            double x = (double)(object)a, y = (double)(object)b;
            return x == y || (x != x && y != y);
        }
        switch (_kind)
        {
            case 1:
                return string.Equals((string)(object)a, (string)(object)b);
            case 2:
                return ReferenceEquals(a, b);
            case 3:
                if (a is double da)
                    return b is double db && (da == db || (da != da && db != db));
                return EqualityComparer<K>.Default.Equals(a ?? s_undefinedKey!, b ?? s_undefinedKey!);   // stored undefined keys are null
            default:
                return EqualityComparer<K>.Default.Equals(a, b);
        }
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private int Bucket(int h) => (int)((uint)(h * -1640531535) >> _shift);   // Fibonacci hashing

    /// <summary>Entry index of <paramref name="key"/> (already IK'd), or -1. (Not inlined: callers stay small to JIT.)</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private int Find(K key)
    {
        if (typeof(K) == typeof(double) && !_hashed)
        {
            // dense mode: every stored key is a small non-negative integer
            var dn = _dense;
            if (dn == null)
                return -1;
            double x = (double)(object)key;
            int k = (int)x;
            return k == x && (uint)k < (uint)dn.Length ? dn[k] - 1 : -1;   // -0 → 0; NaN, fractions, negatives: absent
        }
        if (_count == 0)
            return -1;
        return FindH(key, Hash(key));
    }
    /// <summary>Entry index of <paramref name="key"/> with hash <paramref name="h"/> in hashed mode, or -1.</summary>
    private int FindH(K key, int h)
    {
        int i = _buckets[Bucket(h)] - 1;
        var es = _e;
        while ((uint)i < (uint)es.Length)
        {
            ref Entry en = ref es[i];
            if (en.Hash == h && Eq(en.Key, key))
                return i;
            i = en.Next - 1;
        }
        return -1;
    }

    /// <summary>Entry of a JS-number key in dense mode (-1: absent) — inlined into callers (no call per lookup).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private int DenseIndex(double x)
    {
        var dn = _dense;
        int k = (int)x;
        return dn != null && k == x && (uint)k < (uint)dn.Length ? dn[k] - 1 : -1;
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public bool has(K key)
    {
        if (typeof(K) == typeof(double) && !_hashed)
            return DenseIndex((double)(object)key) >= 0;
        return _count != 0 && Find(IK(key)) >= 0;
    }
    /// <summary>The value, or <c>default</c> (JS <c>undefined</c>) when absent.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public V? get(K key)
    {
        int i;
        if (typeof(K) == typeof(double) && !_hashed)
            i = DenseIndex((double)(object)key);
        else
        {
            if (_count == 0)
                return default;
            i = Find(IK(key));
        }
        return i >= 0 ? _e[i].Value : default;
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public bool TryGetValue(K key, out V value)
    {
        int i;
        if (typeof(K) == typeof(double) && !_hashed)
            i = DenseIndex((double)(object)key);
        else
            i = _count != 0 ? Find(IK(key)) : -1;
        if (i >= 0)
        {
            value = _e[i].Value;
            return true;
        }
        value = default!;
        return false;
    }
    public JsMap<K, V> set(K key, V value)
    {
        SetCore(key, value);
        return this;
    }
    /// <summary>Insert or update with one hash of the key; true when the key was new (tsnet fuses
    /// <c>if (!s.has(x)) { s.add(x); … }</c> into one <see cref="JsSet{T}.addNew"/>).</summary>
    internal bool SetCore(K key, V value)
    {
        var ik = IK(key);
        int h = 0, i;
        bool denseLookup = typeof(K) == typeof(double) && !_hashed;
        if (denseLookup)
            i = DenseIndex((double)(object)ik);
        else
        {
            h = Hash(ik);
            i = _count == 0 ? -1 : FindH(ik, h);
        }
        if (i >= 0)
        {
            _e[i].Value = value;
            return false;
        }
        if (denseLookup)
            h = Hash(ik);
        if (_end == _e.Length)
            Grow();
        int e = _end++;
        ref Entry en = ref _e[e];
        en.Key = NormKey(key);
        en.Value = value;
        en.Hash = h;
        en.Next = 0;
        _count++;
        if (typeof(K) == typeof(double) && !_hashed)
        {
            double x = (double)(object)ik;
            int k = (int)x;
            if (k == x && k >= 0 && DenseFits(k))
            {
                if (_dense == null || k >= _dense.Length)
                    GrowDense(k);
                _dense![k] = e + 1;
            }
            else
                ToHashed();   // links every live entry, this one included
            return true;
        }
        ref int b = ref _buckets[Bucket(h)];
        _e[e].Next = b;
        b = e + 1;
        return true;
    }
    public bool delete(K key)
    {
        var ik = IK(key);
        if (_count == 0)
            return false;
        if (typeof(K) == typeof(double) && !_hashed)
        {
            int e = Find(ik);
            if (e < 0)
                return false;
            _dense![(int)(double)(object)_e[e].Key] = 0;
            Remove(e);
            return true;
        }
        int h = Hash(ik);
        ref int link = ref _buckets[Bucket(h)];
        while (link != 0)
        {
            int i = link - 1;
            ref Entry en = ref _e[i];
            if (en.Hash == h && Eq(en.Key, ik))
            {
                link = en.Next;
                Remove(i);
                return true;
            }
            link = ref en.Next;
        }
        return false;
    }
    private void Remove(int i)
    {
        ref Entry en = ref _e[i];
        en.Next = -1;
        en.Key = default!;
        en.Value = default!;
        _count--;
        if (_end > 32 && _count < _end / 2)
            Compact();
    }
    public void clear()
    {
        // only the slots in use are reset (a cleared and reused map keeps its capacity cheaply)
        if (_dense != null)
        for (int i = 0; i < _end; i++)
        if (_e[i].Next >= 0)
            _dense[(int)(double)(object)_e[i].Key!] = 0;
        for (int i = 0; i < _end; i++)
            _e[i] = new Entry { Next = -1 };
        if (_count > 0)
            Array.Clear(_buckets);   // (an empty map's chains are all unlinked already)
        _count = 0;
        _end = 0;
        _clears++;   // live iterators restart at the first entry added from now on
    }
    public V this[K key] { get { int i = Find(IK(key)); return i >= 0 ? _e[i].Value : throw new KeyNotFoundException(key.ToString()); } set => set(key, value); }

    public IEnumerable<K> keys() => new KeySeq(this);
    public IEnumerable<V> values() => new ValueSeq(this);
    /// <summary><c>map.keys()</c> / <c>map.values()</c>: live sequences; spreading one (<c>[...m.values()]</c>) copies the
    /// entries straight into the array.</summary>
    private sealed class KeySeq : IEnumerable<K>, BdvEngine.Js.IJsBulk<K>
    {
        private readonly JsMap<K, V> _m;
        public KeySeq(JsMap<K, V> m) => _m = m;
        public IEnumerator<K> GetEnumerator()
        {
            foreach (var kv in _m)
                yield return kv.Key;
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        public void AppendTo(BdvEngine.Js.JsArray<K> dst)
        {
            var m = _m;
            dst.EnsureRoom(m._count);
            for (int i = 0; i < m._end; i++)
            if (m._e[i].Next >= 0)
                dst.push(m._e[i].Key);
        }
    }
    private sealed class ValueSeq : IEnumerable<V>, BdvEngine.Js.IJsBulk<V>
    {
        private readonly JsMap<K, V> _m;
        public ValueSeq(JsMap<K, V> m) => _m = m;
        public IEnumerator<V> GetEnumerator()
        {
            foreach (var kv in _m)
                yield return kv.Value;
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        public void AppendTo(BdvEngine.Js.JsArray<V> dst)
        {
            var m = _m;
            dst.EnsureRoom(m._count);
            for (int i = 0; i < m._end; i++)
            if (m._e[i].Next >= 0)
                dst.push(m._e[i].Value);
        }
    }
    public IEnumerable<(K, V)> entries()
    {
        foreach (var kv in this)
            yield return (kv.Key, kv.Value);
    }
    public void forEach(Action<V, K> f)
    {
        foreach (var kv in Live())
            f(kv.Value, kv.Key);
    }
    public void forEach(Action<V> f)
    {
        foreach (var kv in Live())
            f(kv.Value);
    }

    public IEnumerator<KeyValuePair<K, V>> GetEnumerator()
    {
        // live: entries added during the loop are visited, deleted ones skipped (JS semantics)
        foreach (var kv in Live())
            yield return kv;
    }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>Allocation-free iteration with the same JS semantics as <see cref="GetEnumerator"/> (entries added
    /// during the loop are visited, deleted ones skipped): <c>foreach (var kv in map.Live())</c>. Used by compiled TS.</summary>
    public LiveEnumerable Live() => new(this);
    public readonly struct LiveEnumerable
    {
        private readonly JsMap<K, V> _m;
        public LiveEnumerable(JsMap<K, V> m) => _m = m;
        public LiveEnumerator GetEnumerator() => new(_m);
    }
    /// <summary>No disposal (so a <c>foreach</c> needs no try/finally and the enumerator lives in registers): a
    /// compaction or clear() during the loop is detected on the next step (see <see cref="_epoch"/>).</summary>
    public struct LiveEnumerator
    {
        private readonly JsMap<K, V> _m;
        private int _i, _clears;
        private JsIterEpoch _ep;
        public LiveEnumerator(JsMap<K, V> m)
        {
            _m = m;
            _i = -1;
            _clears = m._clears;
            _ep = m._epoch ??= new JsIterEpoch();
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            var m = _m;
            if (_ep.Next != null || _clears != m._clears)
            {
                // compacted or cleared since the last step (rare; a static non-generic call keeps the enumerator in registers)
                var p = JsIterEpoch.Sync(_i, _ep, _clears, m._epoch!, m._clears);
                _i = p.I;
                _ep = p.Ep;
                _clears = p.Clears;
            }
            var es = m._e;
            int end = m._end;
            while (++_i < end)
            if (es[_i].Next >= 0)
                return true;
            return false;
        }
        public KeyValuePair<K, V> Current
        {
            get
            {
                ref Entry en = ref _m._e[_i];
                return new(en.Key, en.Value);
            }
        }
        public K Key => _m._e[_i].Key;
        public V Value => _m._e[_i].Value;
    }

    // ── storage management ───────────────────────────────────────────────────────────────────────
    /// <summary>A direct index stays small next to the entries: keys up to 64 per entry (plus a base of 256).</summary>
    private bool DenseFits(int k) => k < DenseCap && k < 64 * _count + 256;
    private void GrowDense(int k)
    {
        int n = Math.Max(k + 1, _dense == null ? 16 : Math.Min(_dense.Length * 2, DenseCap));
        if (_dense == null)
            _dense = new int[n];
        else
            Array.Resize(ref _dense, n);
    }
    private void Grow()
    {
        if (_count < _end * 3 / 4)
        {
            Compact();
            if (_end < _e.Length)
                return;
        }
        int n = _e.Length == 0 ? 4 : _e.Length * 2;
        Array.Resize(ref _e, n);
        if (typeof(K) == typeof(double) && _hashed && _count > 0 && TryDense())
            return;   // a hashed number map may qualify again
        if (_hashed)
        {
            _buckets = new int[n];
            _shift = 32 - System.Numerics.BitOperations.Log2((uint)n);
            Rehash();
        }
    }
    /// <summary>Switch a number-keyed map to the direct index when every key qualifies (on growth / compaction).</summary>
    private bool TryDense()
    {
        int max = -1;
        for (int i = 0; i < _end; i++)
        {
            if (_e[i].Next < 0)
                continue;
            double x = (double)(object)_e[i].Key!;
            int k = (int)x;
            if (k != x || k < 0 || k >= DenseCap)
                return false;
            if (k > max)
                max = k;
        }
        if (max >= 64 * _count + 256)
            return false;
        _hashed = false;
        _buckets = Array.Empty<int>();
        _shift = 32;
        _dense = new int[max + 1 + (max >> 2)];
        RebuildDense();
        return true;
    }
    private void RebuildDense()
    {
        Array.Clear(_dense!);
        for (int i = 0; i < _end; i++)
        if (_e[i].Next >= 0)
        {
            _e[i].Next = 0;
            _dense![(int)(double)(object)_e[i].Key!] = i + 1;
        }
    }
    /// <summary>Leave dense mode: build hash chains for every live entry.</summary>
    private void ToHashed()
    {
        _hashed = true;
        _dense = null;
        int n = Math.Max(4, _e.Length);
        _buckets = new int[n];
        _shift = 32 - System.Numerics.BitOperations.Log2((uint)n);
        Rehash();
    }
    private void Rehash()
    {
        Array.Clear(_buckets);
        for (int i = 0; i < _end; i++)
        {
            ref Entry en = ref _e[i];
            if (en.Next < 0)
                continue;
            ref int b = ref _buckets[Bucket(en.Hash)];
            en.Next = b;
            b = i + 1;
        }
    }
    private void Compact()
    {
        if (_epoch != null)
        {
            // iterators may be positioned in the old layout: leave them the removed slots, then start a new epoch
            var holes = new int[_end - _count];
            for (int i = 0, h = 0; i < _end; i++)
            if (_e[i].Next < 0)
                holes[h++] = i;
            _epoch.Holes = holes;
            _epoch = _epoch.Next = new JsIterEpoch();
        }
        int j = 0;
        for (int i = 0; i < _end; i++)
        {
            if (_e[i].Next < 0)
                continue;
            if (i != j)
            {
                _e[j] = _e[i];
                _e[j].Next = 0;
            }
            j++;
        }
        for (int i = j; i < _end; i++)
            _e[i] = new Entry { Next = -1 };
        _end = j;
        if (typeof(K) == typeof(double) && !_hashed)
            RebuildDense();
        else if (typeof(K) == typeof(double) && _count > 0 && TryDense())
        {
        }
        else
            Rehash();
    }
}

/// <summary>Iteration epoch of a <see cref="JsMap{K,V}"/> (non-generic, so shared generic code needs no lookups): a
/// compaction records the slots it removed here and links the next epoch.</summary>
public sealed class JsIterEpoch
{
    internal int[]? Holes;
    internal JsIterEpoch? Next;
    internal struct Pos
    {
        public int I, Clears; public JsIterEpoch Ep;
    }
    /// <summary>A live iterator's position after compactions (mapped through each epoch's removed slots) or a clear
    /// (restart before the first entry).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    internal static Pos Sync(int i, JsIterEpoch ep, int clears, JsIterEpoch cur, int curClears)
    {
        if (clears != curClears)
            return new Pos { I = -1, Clears = curClears, Ep = cur };
        while (ep.Next != null)
        {
            if (i >= 0)
                i -= HolesUpTo(ep.Holes!, i);
            ep = ep.Next;
        }
        return new Pos { I = i, Clears = clears, Ep = ep };
    }
    /// <summary>How many of the (ascending) removed slots are ≤ <paramref name="i"/>.</summary>
    private static int HolesUpTo(int[] holes, int i)
    {
        int lo = 0, hi = holes.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (holes[mid] <= i)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }
}

/// <summary>JS <c>Set</c>: insertion-ordered, mutation-safe iteration with JS semantics (see <see cref="JsMap{K,V}"/>).</summary>
public class JsSet<T> : IEnumerable<T> where T : notnull
{
    private readonly JsMap<T, bool> _m = new();
    public JsSet()
    {
    }
    public JsSet(IEnumerable<T> items)
    {
        foreach (var x in items)
            _m.set(x, true);
    }
    public int size => _m.size;
    public bool has(T v) => _m.has(v);
    public JsSet<T> add(T v)
    {
        _m.SetCore(v, true);
        return this;
    }
    /// <summary><c>add</c> that reports whether <paramref name="v"/> was new (one lookup for <c>if (!s.has(v)) s.add(v)</c>).</summary>
    public bool addNew(T v) => _m.SetCore(v, true);
    public bool delete(T v) => _m.delete(v);
    public void clear() => _m.clear();
    public IEnumerable<T> values() => _m.keys();
    public IEnumerable<T> keys() => _m.keys();
    public void forEach(Action<T> f)
    {
        foreach (var x in _m.keys())
            f(x);
    }
    public IEnumerator<T> GetEnumerator() => _m.keys().GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    /// <summary>Allocation-free iteration (JS semantics, see <see cref="JsMap{K,V}.Live"/>): <c>foreach (var x in set.Live())</c>.</summary>
    public LiveEnumerable Live() => new(_m);
    public readonly struct LiveEnumerable
    {
        private readonly JsMap<T, bool> _m;
        public LiveEnumerable(JsMap<T, bool> m) => _m = m;
        public LiveEnumerator GetEnumerator() => new(_m.Live().GetEnumerator());
    }
    public struct LiveEnumerator
    {
        private JsMap<T, bool>.LiveEnumerator _e;
        public LiveEnumerator(JsMap<T, bool>.LiveEnumerator e) => _e = e;
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public bool MoveNext() => _e.MoveNext();
        public T Current => _e.Key;
    }
}

// ── Promise ─────────────────────────────────────────────────────────────────────────────────────────────────
// JS Promises are C# Tasks (`async`/`await` port as-is). This adds the Promise API on top so `.then(...)`,
// `.catch(...)`, `new Promise(r => setTimeout(r, 900))`, `Promise.resolve(x)` and `Promise.all(list)` port verbatim.
// Continuations run synchronously on the thread that completes the task — in a game that is the main thread (timers,
// render loop), so like JS everything stays single-threaded. Shared by every web-API layer (Dom, WebAudio, ports).

/// <summary>JS <c>new Promise(resolve => …)</c> resolving with no value; awaitable, and a <see cref="Task"/> via <see cref="task"/>.</summary>
public sealed class Promise
{
    private readonly TaskCompletionSource _tcs = new(TaskCreationOptions.None);
    public Task task => _tcs.Task;
    /// <summary><c>new Promise((resolve) => …)</c>.</summary>
    public Promise(Action<Action> executor)
    {
        try
        {
            executor(() => _tcs.TrySetResult());
        }
        catch (Exception e) { _tcs.TrySetException(e); }
    }
    /// <summary><c>new Promise((resolve, reject) => …)</c>.</summary>
    public Promise(Action<Action, Action<object?>> executor)
    {
        try
        {
            executor(() => _tcs.TrySetResult(), err => _tcs.TrySetException(JsPromise.ToException(err)));
        }
        catch (Exception e) { _tcs.TrySetException(e); }
    }
    public System.Runtime.CompilerServices.TaskAwaiter GetAwaiter() => _tcs.Task.GetAwaiter();
    public static implicit operator Task(Promise p) => p.task;
    public Task then(Action f) => task.then(f);
    public Task @catch(Action<Exception> f) => task.@catch(f);

    public static Task resolve() => Task.CompletedTask;
    public static Task<T> resolve<T>(T value) => Task.FromResult(value);
    public static Task reject(object? reason) => Task.FromException(JsPromise.ToException(reason));
    public static Task<T> reject<T>(object? reason) => Task.FromException<T>(JsPromise.ToException(reason));
    public static Task<T[]> all<T>(IEnumerable<Task<T>> tasks) => Task.WhenAll(tasks);
    public static Task all(IEnumerable<Task> tasks) => Task.WhenAll(tasks);
    public static Task<T> race<T>(IEnumerable<Task<T>> tasks) => Task.WhenAny(tasks).Unwrap();
}

/// <summary>JS <c>new Promise&lt;T&gt;((resolve, reject) => …)</c>; awaitable, converts to <see cref="Task{T}"/>.</summary>
public sealed class Promise<T>
{
    private readonly TaskCompletionSource<T> _tcs = new(TaskCreationOptions.None);
    public Task<T> task => _tcs.Task;
    public Promise(Action<Action<T>> executor)
    {
        try
        {
            executor(v => _tcs.TrySetResult(v));
        }
        catch (Exception e) { _tcs.TrySetException(e); }
    }
    public Promise(Action<Action<T>, Action<object?>> executor)
    {
        try
        {
            executor(v => _tcs.TrySetResult(v), err => _tcs.TrySetException(JsPromise.ToException(err)));
        }
        catch (Exception e) { _tcs.TrySetException(e); }
    }
    public System.Runtime.CompilerServices.TaskAwaiter<T> GetAwaiter() => _tcs.Task.GetAwaiter();
    public static implicit operator Task<T>(Promise<T> p) => p.task;
    public Task then(Action<T> f) => task.then(f);
    public Task<TR> then<TR>(Func<T, TR> f) => task.then(f);
    public Task<T> @catch(Func<Exception, T> f) => task.@catch(f);
}

/// <summary><c>.then / .catch / .finally</c> on Tasks (JS promise chaining).</summary>
public static class JsPromise
{
    /// <summary>A JS rejection reason as an exception (Error objects pass through; anything else is wrapped).</summary>
    public static Exception ToException(object? reason) => reason as Exception ?? new JsRejection(reason);

    private static Exception Unwrap(Exception e) => e is AggregateException a && a.InnerExceptions.Count == 1 ? a.InnerExceptions[0] : e;
    private const TaskContinuationOptions Sync = TaskContinuationOptions.ExecuteSynchronously;

    public static Task then(this Task t, Action onFulfilled, Action<Exception>? onRejected = null) =>
        t.ContinueWith(p =>
        {
            if (p.IsFaulted || p.IsCanceled)
            {
                var ex = p.IsFaulted ? Unwrap(p.Exception!) : new TaskCanceledException();
                if (onRejected == null)
                    throw ex;
                onRejected(ex);
                return;
            }
            onFulfilled();
        }, CancellationToken.None, Sync, TaskScheduler.Default);
    public static Task then<T>(this Task<T> t, Action<T> onFulfilled, Action<Exception>? onRejected = null) =>
        t.ContinueWith(p =>
        {
            if (p.IsFaulted || p.IsCanceled)
            {
                var ex = p.IsFaulted ? Unwrap(p.Exception!) : new TaskCanceledException();
                if (onRejected == null)
                    throw ex;
                onRejected(ex);
                return;
            }
            onFulfilled(p.Result);
        }, CancellationToken.None, Sync, TaskScheduler.Default);
    public static Task<TR> then<T, TR>(this Task<T> t, Func<T, TR> onFulfilled) =>
        t.ContinueWith(p => p.IsFaulted ? throw Unwrap(p.Exception!) : onFulfilled(p.Result), CancellationToken.None, Sync, TaskScheduler.Default);
    public static Task<TR> then<TR>(this Task t, Func<TR> onFulfilled) =>
        t.ContinueWith(p => p.IsFaulted ? throw Unwrap(p.Exception!) : onFulfilled(), CancellationToken.None, Sync, TaskScheduler.Default);
    /// <summary>JS <c>.catch(e => …)</c>: handles a rejection; a fulfilled task passes through.</summary>
    public static Task @catch(this Task t, Action<Exception> onRejected) =>
        t.ContinueWith(p => { if (p.IsFaulted) onRejected(Unwrap(p.Exception!)); else if (p.IsCanceled) onRejected(new TaskCanceledException()); },
                       CancellationToken.None, Sync, TaskScheduler.Default);
    public static Task<T> @catch<T>(this Task<T> t, Func<Exception, T> onRejected) =>
        t.ContinueWith(p => p.IsFaulted ? onRejected(Unwrap(p.Exception!)) : p.IsCanceled ? onRejected(new TaskCanceledException()) : p.Result,
                       CancellationToken.None, Sync, TaskScheduler.Default);
    public static Task @finally(this Task t, Action f) =>
        t.ContinueWith(p => { f(); if (p.IsFaulted) throw Unwrap(p.Exception!); }, CancellationToken.None, Sync, TaskScheduler.Default);
}

/// <summary>A JS rejection with a non-Error reason (<c>reject('nope')</c>); <see cref="reason"/> is the original value.</summary>
public sealed class JsRejection : Exception
{
    public readonly object? reason;
    public JsRejection(object? reason) : base(reason?.ToString() ?? "undefined") => this.reason = reason;
}
