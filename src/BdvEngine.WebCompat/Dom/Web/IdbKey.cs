using System.Collections;
using System.Text.Json;
using BdvEngine.Js;
using BdvEngine.Three;

namespace BdvEngine.Dom;

/// <summary>An IndexedDB key (number, Date, string, binary, array), ordered like the spec: array &gt; binary &gt; string &gt;
/// date &gt; number; numbers numerically, strings by UTF-16 code units, binaries bytewise, arrays element-wise.</summary>
internal sealed class IdbKey : IComparable<IdbKey>, IEquatable<IdbKey>
{
    public enum Kind : byte
    {
        Number = 1, Date = 2, String = 3, Binary = 4, Array = 5
    }
    public readonly Kind Type;
    public readonly double Num;
    public readonly string? Str;
    public readonly byte[]? Bin;
    public readonly IdbKey[]? Arr;

    private IdbKey(Kind k, double n = 0, string? s = null, byte[]? b = null, IdbKey[]? a = null)
    {
        Type = k;
        Num = n;
        Str = s;
        Bin = b;
        Arr = a;
    }
    public static IdbKey Number(double d) => new(Kind.Number, d == 0 ? 0 : d);
    public static IdbKey String(string s) => new(Kind.String, s: s);

    public int CompareTo(IdbKey? o)
    {
        if (o == null)
            return 1;
        if (Type != o.Type)
            return Type > o.Type ? 1 : -1;
        switch (Type)
        {
            case Kind.Number:
            case Kind.Date:
                return Num.CompareTo(o.Num);
            case Kind.String:
                return Math.Sign(string.CompareOrdinal(Str, o.Str));
            case Kind.Binary:
                {
                    int n = Math.Min(Bin!.Length, o.Bin!.Length);
                    for (int i = 0; i < n; i++)
                    if (Bin[i] != o.Bin[i])
                        return Bin[i] < o.Bin[i] ? -1 : 1;
                    return Bin.Length.CompareTo(o.Bin.Length);
                }
            default:
                {
                    int n = Math.Min(Arr!.Length, o.Arr!.Length);
                    for (int i = 0; i < n; i++)
                    {
                        int c = Arr[i].CompareTo(o.Arr[i]);
                        if (c != 0)
                            return c;
                    }
                    return Arr.Length.CompareTo(o.Arr.Length);
                }
        }
    }
    public bool Equals(IdbKey? o) => o != null && CompareTo(o) == 0;
    public override bool Equals(object? obj) => obj is IdbKey k && Equals(k);
    public override int GetHashCode() => Type switch
    {
        Kind.Number or Kind.Date => HashCode.Combine(Type, Num),
        Kind.String => HashCode.Combine(Type, Str),
        Kind.Binary => HashCode.Combine(Type, Bin!.Length, Bin.Length > 0 ? Bin[0] : 0),
        _ => HashCode.Combine(Type, Arr!.Length),
    };
    public static bool operator <(IdbKey a, IdbKey b) => a.CompareTo(b) < 0;
    public static bool operator >(IdbKey a, IdbKey b) => a.CompareTo(b) > 0;
    public static bool operator <=(IdbKey a, IdbKey b) => a.CompareTo(b) <= 0;
    public static bool operator >=(IdbKey a, IdbKey b) => a.CompareTo(b) >= 0;

    /// <summary>"convert a value to a key": null when <paramref name="v"/> is not a valid key.</summary>
    public static IdbKey? TryFrom(object? v) => TryFrom(v, null);
    private static IdbKey? TryFrom(object? v, HashSet<object>? seen)
    {
        switch (v)
        {
            case null:
            case JsNull:
                return null;
            case double d:
                return double.IsNaN(d) ? null : Number(d);
            case int i:
                return Number(i);
            case float f:
                return float.IsNaN(f) ? null : Number(f);
            case long l:
                return Number(l);
            case uint ui:
                return Number(ui);
            case short sh:
                return Number(sh);
            case ushort us:
                return Number(us);
            case byte by:
                return Number(by);
            case decimal m:
                return Number((double)m);
            case string s:
                return String(s);
            case JsDate dt:
                return double.IsNaN(dt.getTime()) ? null : new IdbKey(Kind.Date, dt.getTime());
            case DateTime dtm:
                return new IdbKey(Kind.Date, (dtm.ToUniversalTime() - DateTime.UnixEpoch).TotalMilliseconds);
            case byte[] b:
                return new IdbKey(Kind.Binary, b: (byte[])b.Clone());
            case TypedArray ta:
                return new IdbKey(Kind.Binary, b: TypedToBytes(ta));
            case BdvEngine.Uint8ClampedArray ca:
                return new IdbKey(Kind.Binary, b: (byte[])ca.Bytes.Clone());
            case StructuredClone.DateNode dn:
                return double.IsNaN(dn.Ms) ? null : new IdbKey(Kind.Date, dn.Ms);
            case StructuredClone.BytesNode bn:
                return new IdbKey(Kind.Binary, b: bn.Bytes);
            case StructuredClone.TypedNode tn:
                return new IdbKey(Kind.Binary, b: tn.Bytes);
            case StructuredClone.ArrNode an:
                {
                    seen ??= new HashSet<object>(ReferenceEqualityComparer.Instance);
                    if (!seen.Add(an))
                        return null;
                    var keys = new IdbKey[an.Items.Count];
                    for (int i = 0; i < keys.Length; i++)
                    {
                        var k = TryFrom(an.Items[i], seen);
                        if (k == null)
                            return null;
                        keys[i] = k;
                    }
                    seen.Remove(an);
                    return new IdbKey(Kind.Array, a: keys);
                }
            case IJsArray ja:
                {
                    seen ??= new HashSet<object>(ReferenceEqualityComparer.Instance);
                    if (!seen.Add(ja))
                        return null;
                    var keys = new IdbKey[ja.Count];
                    for (int i = 0; i < keys.Length; i++)
                    {
                        var k = TryFrom(ja.GetBoxed(i), seen);
                        if (k == null)
                            return null;
                        keys[i] = k;
                    }
                    seen.Remove(ja);
                    return new IdbKey(Kind.Array, a: keys);
                }
            case IList list when v is not string:
                {
                    seen ??= new HashSet<object>(ReferenceEqualityComparer.Instance);
                    if (!seen.Add(list))
                        return null;
                    var keys = new IdbKey[list.Count];
                    for (int i = 0; i < keys.Length; i++)
                    {
                        var k = TryFrom(list[i], seen);
                        if (k == null)
                            return null;
                        keys[i] = k;
                    }
                    seen.Remove(list);
                    return new IdbKey(Kind.Array, a: keys);
                }
        }
        return null;
    }

    private static byte[] TypedToBytes(TypedArray ta)
    {
        var tree = (StructuredClone.TypedNode)StructuredClone.ToTree(ta)!;
        return tree.Bytes;
    }

    /// <summary>Like <see cref="TryFrom(object?)"/>, throwing DataError for invalid keys.</summary>
    public static IdbKey From(object? v, string what = "The parameter is not a valid key.")
        => TryFrom(v) ?? throw new DOMException(what, "DataError");

    /// <summary>The key as a JS value (number, Date, string, byte[] as the ArrayBuffer, array).</summary>
    public object ToJs() => Type switch
    {
        Kind.Number => Num,
        Kind.Date => new JsDate(Num),
        Kind.String => Str!,
        Kind.Binary => (byte[])Bin!.Clone(),
        _ => new JsArray<object?>(Arr!.Select(a => (object?)a.ToJs())),
    };

    /// <summary>The key as a clone-tree value (to inject into a stored value / to persist).</summary>
    public object ToTree() => Type switch
    {
        Kind.Number => Num,
        Kind.Date => new StructuredClone.DateNode { Ms = Num },
        Kind.String => Str!,
        Kind.Binary => new StructuredClone.BytesNode { Bytes = Bin! },
        _ => ArrTree(),
    };
    private StructuredClone.ArrNode ArrTree()
    {
        var n = new StructuredClone.ArrNode();
        foreach (var a in Arr!)
            n.Items.Add(a.ToTree());
        return n;
    }

    public void Write(Utf8JsonWriter w) => StructuredClone.WriteNode(w, ToTree(), new Dictionary<object, int>(ReferenceEqualityComparer.Instance));
    public static IdbKey Read(JsonElement e) => TryFrom(StructuredClone.ReadElement(e, new List<object>())) ?? throw new InvalidDataException("bad IndexedDB key on disk");

    public override string ToString() => Type switch
    {
        Kind.Number => JsNumber.ToString(Num),
        Kind.Date => "Date(" + JsNumber.ToString(Num) + ")",
        Kind.String => "\"" + Str + "\"",
        Kind.Binary => "Binary(" + Bin!.Length + ")",
        _ => "[" + string.Join(",", Arr!.Select(a => a.ToString())) + "]",
    };
}

/// <summary>IndexedDB <c>IDBKeyRange</c>: <c>only</c>, <c>lowerBound</c>, <c>upperBound</c>, <c>bound</c>, <c>includes</c>.</summary>
public sealed class IDBKeyRange
{
    internal readonly IdbKey? Lower, Upper;
    public bool lowerOpen
    {
        get;
    }
    public bool upperOpen
    {
        get;
    }
    internal IDBKeyRange(IdbKey? lower, IdbKey? upper, bool lowerOpen, bool upperOpen)
    {
        Lower = lower;
        Upper = upper;
        this.lowerOpen = lowerOpen;
        this.upperOpen = upperOpen;
    }

    public object? lower => Lower?.ToJs();
    public object? upper => Upper?.ToJs();

    public static IDBKeyRange only(object? value)
    {
        var k = IdbKey.From(value);
        return new IDBKeyRange(k, k, false, false);
    }
    public static IDBKeyRange lowerBound(object? lower, bool open = false) => new(IdbKey.From(lower), null, open, true);
    public static IDBKeyRange upperBound(object? upper, bool open = false) => new(null, IdbKey.From(upper), true, open);
    public static IDBKeyRange bound(object? lower, object? upper, bool lowerOpen = false, bool upperOpen = false)
    {
        var lo = IdbKey.From(lower);
        var hi = IdbKey.From(upper);
        int c = lo.CompareTo(hi);
        if (c > 0 || (c == 0 && (lowerOpen || upperOpen)))
            throw new DOMException("The lower key is greater than the upper key.", "DataError");
        return new IDBKeyRange(lo, hi, lowerOpen, upperOpen);
    }
    public bool includes(object? key) => Contains(IdbKey.From(key));

    internal bool Contains(IdbKey k)
    {
        if (Lower != null)
        {
            int c = k.CompareTo(Lower);
            if (c < 0 || (c == 0 && lowerOpen))
                return false;
        }
        if (Upper != null)
        {
            int c = k.CompareTo(Upper);
            if (c > 0 || (c == 0 && upperOpen))
                return false;
        }
        return true;
    }

    /// <summary>A query argument (key, key range, or null/undefined = everything).</summary>
    internal static IDBKeyRange? FromQuery(object? query, bool nullAllowed = true)
    {
        if (query is IDBKeyRange r)
            return r;
        if (query == null || query is JsNull)
        {
            if (!nullAllowed)
                throw new DOMException("No key or key range specified.", "DataError");
            return null;
        }
        var k = IdbKey.From(query);
        return new IDBKeyRange(k, k, false, false);
    }
}
