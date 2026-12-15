using System.Runtime.CompilerServices;

namespace BdvEngine.Js;

/// <summary>Core JS semantics used by compiled code: truthiness, equality, typeof, ToNumber/ToString, ToInt32, bit ops.</summary>
public static class Js
{
    // ── truthiness ─────────────────────────────────────────────────────────────────────────────
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static bool Truthy(bool b) => b;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static bool Truthy(double d) => d != 0 && !double.IsNaN(d);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static bool Truthy(double? d) => d is double v && v != 0 && !double.IsNaN(v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static bool Truthy(bool? b) => b == true;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static bool Truthy(string? s) => !string.IsNullOrEmpty(s);
    public static bool Truthy(object? o) => o switch
    {
        null => false,
        JsNull => false,
        bool b => b,
        double d => d != 0 && !double.IsNaN(d),
        string s => s.Length != 0,
        int i => i != 0,
        float f => f != 0 && !float.IsNaN(f),
        long l => l != 0,
        _ => true,
    };

    // ── equality ───────────────────────────────────────────────────────────────────────────────
    /// <summary>JS <c>===</c> on dynamic values.</summary>
    public static bool StrictEquals(object? a, object? b)
    {
        if (a is null || b is null)
            return a is null && b is null;
        if (a is JsNull || b is JsNull)
            return a is JsNull && b is JsNull;
        if (a is double da)
            return b is double db ? da == db : b is int ib && da == ib;
        if (a is string sa)
            return b is string sb && string.Equals(sa, sb, StringComparison.Ordinal);
        if (a is bool ba)
            return b is bool bb && ba == bb;
        if (a is int ia)
            return b is double db2 ? ia == db2 : b is int ib2 && ia == ib2;
        if (ReferenceEquals(a, b))
            return true;
        // a live view of an object (`bag as Shape`) is that object (JS's `x as T` is x)
        if (a is IJsView av)
            a = av.Backing;
        if (b is IJsView bv)
            b = bv.Backing;
        return ReferenceEquals(a, b) || (a.GetType().IsValueType && a.Equals(b));
    }
    /// <summary>JS <c>==</c> (abstract equality).</summary>
    public static bool LooseEquals(object? a, object? b)
    {
        if (a is JsNull)
            a = null;
        if (b is JsNull)
            b = null;
        if (a is null || b is null)
            return a is null && b is null;
        if (a is int ia)
            a = (double)ia;
        if (b is int ib)
            b = (double)ib;
        if (a.GetType() == b.GetType() || (IsObj(a) && IsObj(b)))
            return StrictEquals(a, b);
        if (a is double && b is string sb)
            return (double)a == JsNumber.StringToNumber(sb);
        if (a is string sa && b is double db)
            return JsNumber.StringToNumber(sa) == db;
        if (a is bool ba)
            return LooseEquals(ba ? 1.0 : 0.0, b);
        if (b is bool bb)
            return LooseEquals(a, bb ? 1.0 : 0.0);
        if ((a is double || a is string) && IsObj(b))
            return LooseEquals(a, LoosePrim(b));
        if (IsObj(a) && (b is double || b is string))
            return LooseEquals(LoosePrim(a), b);
        return false;
    }
    private static bool IsObj(object o) => o is not (double or string or bool or int);
    private static object LoosePrim(object o) => JsSymbol.TryToPrimitive(o, "default", out var p) ? p ?? "undefined" : o is IJsValueOf v ? v.__valueOf() ?? "undefined" : o is IJsArray a ? ToStr(a) : o is JsDate d ? d.valueOf() : ToStr(o);

    /// <summary>SameValueZero (Map keys, <c>includes</c>): NaN equals NaN, +0 equals −0.</summary>
    public static bool SameValueZero<T>(T a, T b)
    {
        if (typeof(T) == typeof(double))
        {
            double x = (double)(object)a!, y = (double)(object)b!;
            return x == y || (double.IsNaN(x) && double.IsNaN(y));
        }
        if (typeof(T) == typeof(object))
        {
            if (a is double x && b is double y)
                return x == y || (double.IsNaN(x) && double.IsNaN(y));
            return StrictEquals(a, b);
        }
        return EqualityComparer<T>.Default.Equals(a, b);
    }
    /// <summary><c>Object.is</c>.</summary>
    public static bool SameValue(object? a, object? b)
    {
        if (a is double x && b is double y)
            return x.Equals(y) && (x != 0 || (1 / x) == (1 / y));
        return StrictEquals(a, b);
    }
    public static bool SameValue(double x, double y) => x.Equals(y) && (x != 0 || (1 / x) == (1 / y));

    // ── typeof ────────────────────────────────────────────────────────────────────────────────
    /// <summary>JS <c>typeof</c> on a dynamic value (C# null reads as "undefined" — tsnet does not keep null and undefined apart).</summary>
    public static string TypeOf(object? o) => o switch
    {
        null => "undefined",
        JsNull => "object",
        double or int or float or long => "number",
        string => "string",
        bool => "boolean",
        Delegate => "function",
        Type => "function",   // a class as a value (an engine constructor: `typeof window.AudioContext`)
        JsClassValue => "function",   // a class created at run time / a built-in constructor value
        JsSymbol => "symbol",
        _ => "object",
    };

    // ── conversions ───────────────────────────────────────────────────────────────────────────
    /// <summary>JS <c>String(x)</c> for a number.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static string ToStr(double d) => JsNumber.ToString(d);
    public static string ToStr(bool b) => b ? "true" : "false";
    public static string ToStr(string? s) => s ?? "undefined";
    public static string ToStr(double? d) => d is double v ? JsNumber.ToString(v) : "undefined";
    public static string ToStr(bool? b) => b is bool v ? (v ? "true" : "false") : "undefined";
    /// <summary>JS <c>String(x)</c> for any value (null → "undefined"; use <see cref="ToStrNull"/> where the TS type says null).</summary>
    public static string ToStr(object? o) => o switch
    {
        null => "undefined",
        JsNull => "null",
        string s => s,
        double d => JsNumber.ToString(d),
        bool b => b ? "true" : "false",
        int i => JsNumber.ToString(i),
        float f => JsNumber.ToString(f),
        long l => JsNumber.ToString(l),
        IJsArray a => ArrayToString(a),
        JsError e => e.ToString(),
        Delegate => "function () { [native code] }",
        IJsObject j when JsSymbol.TryToPrimitive(j, "string", out var p) => ToStr(p),
        IJsToString t => t.toString(),
        IJsObject j => JsSymbol.TagOf(j) is { } tag ? "[object " + tag + "]" : "[object Object]",
        _ => o.ToString() ?? "",
    };
    public static string ToStrNull(object? o) => o is null ? "null" : ToStr(o);
    private static string ArrayToString(IJsArray a)
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < a.Count; i++)
        {
            if (i > 0)
                sb.Append(',');
            var v = a.GetBoxed(i);
            if (v != null && v is not JsNull)
                sb.Append(ToStr(v));
        }
        return sb.ToString();
    }

    /// <summary>JS <c>Number(x)</c> / unary <c>+x</c> on a dynamic value.</summary>
    public static double ToNumber(object? o) => o switch
    {
        null => double.NaN,
        JsNull => 0,
        double d => d,
        int i => i,
        bool b => b ? 1 : 0,
        string s => JsNumber.StringToNumber(s),
        float f => f,
        long l => l,
        JsDate dt => dt.valueOf(),
        IJsArray a => a.Count == 0 ? 0 : a.Count == 1 ? ToNumber(ToStr(a.GetBoxed(0))) : double.NaN,
        IJsObject j when JsSymbol.TryToPrimitive(j, "number", out var p) => ToNumber(p),
        IJsValueOf v => ToNumber(v.__valueOf()),
        IJsToString t => ToNumber(t.toString()),
        _ => double.NaN,
    };
    /// <summary>ToPrimitive (hint default): valueOf() when the object declares one, else the object (its string form).</summary>
    public static object? ToPrimitive(object? o) => o is IJsObject j && JsSymbol.TryToPrimitive(j, "default", out var p) ? p : o is IJsValueOf v ? v.__valueOf() : o;
    public static double ToNumber(string s) => JsNumber.StringToNumber(s);
    public static double ToNumber(bool b) => b ? 1 : 0;
    public static double ToNumber(double d) => d;
    public static double ToNumber(double? d) => d ?? double.NaN;

    // ── 32-bit integer ops ────────────────────────────────────────────────────────────────────
    /// <summary>ECMAScript ToInt32: truncate toward zero, wrap modulo 2^32; NaN/±Infinity → 0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int ToInt32(double d)
    {
        if (d >= int.MinValue && d <= int.MaxValue)
            return (int)d;   // also false for NaN
        return ToInt32Slow(d);
    }
    private static int ToInt32Slow(double d)
    {
        // |d| < 2^63: the truncation fits a long, whose low 32 bits are ToInt32 (truncate, then modulo 2^32)
        if (d > -9.2233720368547758E18 && d < 9.2233720368547758E18)
            return unchecked((int)(long)d);
        if (double.IsNaN(d) || double.IsInfinity(d))
            return 0;
        double t = Math.Truncate(d) % 4294967296.0;     // exact (fmod)
        return unchecked((int)(long)t);
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint ToUint32(double d) => unchecked((uint)ToInt32(d));

    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static double BitOr(double a, double b) => ToInt32(a) | ToInt32(b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static double BitAnd(double a, double b) => ToInt32(a) & ToInt32(b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static double BitXor(double a, double b) => ToInt32(a) ^ ToInt32(b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static double BitNot(double a) => ~ToInt32(a);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static double Shl(double a, double b) => ToInt32(a) << (int)(ToUint32(b) & 31);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static double Shr(double a, double b) => ToInt32(a) >> (int)(ToUint32(b) & 31);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static double Ushr(double a, double b) => ToUint32(a) >> (int)(ToUint32(b) & 31);

    /// <summary>Speculation guard (tsnet integer versions): <paramref name="v"/> is an integer in [lo, hi], not −0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsIntIn(double v, int lo, int hi)
    {
        int i = (int)v;
        return i == v && i >= lo && i <= hi && (i != 0 || BitConverter.DoubleToInt64Bits(v) == 0);
    }

    /// <summary>Write-through of a number field cached in an int local (tsnet integer versions of leaf methods).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Store(ref double field, int v)
    {
        field = v;
        return v;
    }

    /// <summary>JS <c>%</c> on numbers (C# <c>%</c> on doubles is IEEE fmod, same as JS). Positive integral operands
    /// (the common <c>i % w</c>) take an integer division instead of the fmod call; everything else (negative or zero
    /// dividends — the −0 cases —, fractions, NaN, ±Infinity, values outside int32) goes through fmod.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Mod(double a, double b)
    {
        int ia = (int)a, ib = (int)b;
        if (ia > 0 && ib > 0 && ia == a && ib == b)
            return ia % ib;
        return a % b;
    }

    // ── strings ───────────────────────────────────────────────────────────────────────────────
    /// <summary>JS <c>&lt;</c> on strings: UTF-16 code unit order.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Cmp(string a, string b) => string.CompareOrdinal(a, b);

    /// <summary>Evaluate <paramref name="a"/> for effect, return <paramref name="b"/> (the comma operator).</summary>
    public static T Comma<T>(object? a, T b) => b;
    /// <summary>Run a void call inside an expression (comma operator / <c>void f()</c>); yields undefined.</summary>
    public static object? VoidCall(Action a)
    {
        a();
        return null;
    }
    /// <summary>Run a void call, then yield <paramref name="v"/>.</summary>
    public static T VoidThen<T>(Action a, T v)
    {
        a();
        return v;
    }
    /// <summary>Throw as an expression (<c>x ?? throw</c> style lowering).</summary>
    public static T Throw<T>(object? err) => throw JsError.FromThrown(err);
    /// <summary>Unwrap a caught .NET exception into the JS value that was thrown.</summary>
    public static object? Caught(Exception e)
    {
        if (DebugCaught && e is not JsError && e is not JsThrown)
            Console.Error.WriteLine("[tsnet] caught .NET exception: " + e);
        return JsError.ToJsValue(e);
    }
    /// <summary>Print the .NET stack of runtime exceptions that TS catch blocks swallow (env TSNET_DEBUG_CATCH=1).</summary>
    public static bool DebugCaught = Environment.GetEnvironmentVariable("TSNET_DEBUG_CATCH") == "1";
}

/// <summary>Number arrays of any storage (JsArray&lt;double&gt;, typed arrays) — the C# form of a TS type parameter
/// constrained to <c>{ length: number; [i: number]: number }</c>.</summary>
public interface IJsNumArray
{
    double length
    {
        get;
    }
    double this[double index] { get; set; }
}

/// <summary>Objects with a JS <c>toString()</c> (template literals call it).</summary>
public interface IJsToString
{
    string toString();
}
/// <summary>An object with a <c>valueOf()</c> method (ToPrimitive with hint number / default calls it first).</summary>
public interface IJsValueOf
{
    object? __valueOf();
}

/// <summary>Debug aid (tsnet --trace-calls): a ring buffer of the last function entries, readable from a watchdog
/// thread while the program runs (finding hangs / infinite loops by TS location).</summary>
public static class JsTrace
{
    private static readonly string[] _ring = new string[256];
    private static long _n;
    public static void Enter(string where)
    {
        _ring[_n & 255] = where;
        _n++;
    }
    public static long Count => _n;
    public static string[] Last(int k)
    {
        long n = _n;
        var r = new List<string>();
        for (long i = Math.Max(0, n - k); i < n; i++)
            r.Add(_ring[i & 255] ?? "?");
        return r.ToArray();
    }
}

/// <summary>Debug aid (tsnet --profile): per-function call counts and inclusive / exclusive time.</summary>
public static class JsProf
{
    private static readonly List<string> _names = new();
    private static long[] _incl = new long[1024], _excl = new long[1024], _calls = new long[1024];
    private static readonly int[] _stack = new int[4096];
    private static readonly long[] _start = new long[4096], _child = new long[4096];
    private static int _sp;
    public static int Id(string name)
    {
        lock (_names)
        {
            if (_names.Count == 0)
                BdvEngine.Dev.LiveHosting.AtExit(() => Console.Error.WriteLine("[profile] top functions by exclusive time\n" + Report(60)));   /* [malleus-glue] (#51) */
            _names.Add(name);
            int id = _names.Count - 1;
            if (id >= _incl.Length)
            {
                Array.Resize(ref _incl, id * 2);
                Array.Resize(ref _excl, id * 2);
                Array.Resize(ref _calls, id * 2);
            }
            return id;
        }
    }
    // (the page's thread only: Web Workers run compiled code on their own threads)
    private static int _thread = -1;
    public static void Enter(int id)
    {
        if (_thread != Environment.CurrentManagedThreadId)
        {
            if (_thread != -1)
                return;
            _thread = Environment.CurrentManagedThreadId;
        }
        if (_sp >= _stack.Length)
        {
            _sp++;
            return;
        }
        _stack[_sp] = id;
        _start[_sp] = System.Diagnostics.Stopwatch.GetTimestamp();
        _child[_sp] = 0;
        _sp++;
    }
    public static void Exit()
    {
        if (_thread != Environment.CurrentManagedThreadId)
            return;
        if (_sp <= 0)
            return;
        _sp--;
        if (_sp >= _stack.Length)
            return;
        long dt = System.Diagnostics.Stopwatch.GetTimestamp() - _start[_sp];
        int id = _stack[_sp];
        _calls[id]++;
        _incl[id] += dt;
        _excl[id] += dt - _child[_sp];
        if (_sp > 0)
            _child[_sp - 1] += dt;
    }
    public static string Report(int top = 40)
    {
        double f = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        var rows = Enumerable.Range(0, _names.Count).OrderByDescending(i => _excl[i]).Take(top)
            .Select(i => $"{_excl[i] * f,9:F1} ms excl {_incl[i] * f,9:F1} ms incl {_calls[i],10} calls  {_names[i]}");
        return string.Join("\n", rows);
    }
}

/// <summary>A mutable cell (a named function expression that calls itself holds its delegate here).</summary>
public sealed class JsBox<T>
{
    public T v = default!;
}

/// <summary>Module bookkeeping for generated <c>__init</c> methods.</summary>
public static class JsModules
{
    /// <summary>Every module init that ran, in order (diagnostics).</summary>
    public static readonly List<string> Order = new();
}
