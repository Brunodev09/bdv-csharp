using System.Collections;
using System.Text;
using BdvEngine.Three;

namespace BdvEngine.Js;

/// <summary>
/// JS <c>console</c>: <c>log/info/debug</c> → <see cref="Out"/>, <c>error/warn</c> → <see cref="Err"/>. Formatting
/// follows Node's <c>util.format</c> + <c>util.inspect</c> (depth 2, breakLength 80, compact 3, array grouping), so the
/// same program prints byte-identical lines under Node and compiled.
/// </summary>
public static class JsConsole
{
    public static TextWriter Out = Console.Out;
    public static TextWriter Err = Console.Error;
    /// <summary>Per-thread overrides of <see cref="Out"/> / <see cref="Err"/> (test runners capture each program).</summary>
    [ThreadStatic] public static TextWriter? ThreadOut, ThreadErr;
    /// <summary>Optional sink that also receives every line (the engine's log panel).</summary>
    public static Action<string, bool>? Sink;

    public static void log(params object?[] args)
    {
        if (_over != null && _over.TryGetValue("log", out var f))
            f(JsArray<object?>.Of(args));
        else
            Write(ThreadOut ?? Out, args, false);
    }
    public static void info(params object?[] args)
    {
        if (_over != null && _over.TryGetValue("info", out var f))
            f(JsArray<object?>.Of(args));
        else
            Write(ThreadOut ?? Out, args, false);
    }
    public static void debug(params object?[] args)
    {
        if (_over != null && _over.TryGetValue("debug", out var f))
            f(JsArray<object?>.Of(args));
        else
            Write(ThreadOut ?? Out, args, false);
    }
    public static void error(params object?[] args)
    {
        if (_over != null && _over.TryGetValue("error", out var f))
            f(JsArray<object?>.Of(args));
        else
            Write(ThreadErr ?? Err, args, true, 1);
    }
    public static void warn(params object?[] args)
    {
        if (_over != null && _over.TryGetValue("warn", out var f))
            f(JsArray<object?>.Of(args));
        else
            Write(ThreadErr ?? Err, args, true, 2);
    }
    public static void trace(params object?[] args)
    {
        if (_over != null && _over.TryGetValue("trace", out var f))
            f(JsArray<object?>.Of(args));
        else
            Write(ThreadErr ?? Err, args, true);
    }

    // ── console methods as values (`const orig = console.error; console.error = (...a) => { …; orig(...a); }`) ──
    private static Dictionary<string, Action<JsArray<object?>>>? _over;
    private static readonly Dictionary<string, Action<JsArray<object?>>> _builtin = new()
    {
        // ([JsRest]: a dynamic call — `const log: any = console.log; log(a, b)` — packs its arguments)
        ["log"] = ([JsRest] a) => Write(ThreadOut ?? Out, a.ToArray(), false),
        ["info"] = ([JsRest] a) => Write(ThreadOut ?? Out, a.ToArray(), false),
        ["debug"] = ([JsRest] a) => Write(ThreadOut ?? Out, a.ToArray(), false),
        ["error"] = ([JsRest] a) => Write(ThreadErr ?? Err, a.ToArray(), true, 1),
        ["warn"] = ([JsRest] a) => Write(ThreadErr ?? Err, a.ToArray(), true, 2),
        ["trace"] = ([JsRest] a) => Write(ThreadErr ?? Err, a.ToArray(), true),
    };
    /// <summary><c>console.name</c> read as a value: the current function (a replacement, else the built-in one).</summary>
    public static Action<JsArray<object?>> Fn(string name)
        => _over != null && _over.TryGetValue(name, out var f) ? f : _builtin.TryGetValue(name, out var b) ? b : throw new JsError.TypeError($"tsnet: console.{name} is not supported");
    /// <summary><c>console.name = f</c>: later console.name(…) calls run f (assigning the built-in back restores it).</summary>
    public static Action<JsArray<object?>> SetFn(string name, Action<JsArray<object?>> f)
    {
        _over ??= new();
        if (_builtin.TryGetValue(name, out var b) && b == f)
            _over.Remove(name);
        else
            _over[name] = f;
        if (_over.Count == 0)
            _over = null;
        return f;
    }

    /// <summary>env TSNET_CONSOLE_STACKS=1: an Error logged to the console prints its stack (the .NET frames, #line-mapped to
    /// the TS sources) — Chrome's console shows one; off by default (Node's would differ from ours).</summary>
    private static readonly bool _stacks = Environment.GetEnvironmentVariable("TSNET_CONSOLE_STACKS") == "1";
    /// <summary>console.error / console.warn also go to the run-time console (<see cref="JsDiag"/>: the editor's Console, the
    /// overlay console, /status); off in the differential test runner.</summary>
    public static bool LogToDiag = true;
    private static void Write(TextWriter w, object?[] args, bool err, int diag = 0)
    {
        var line = Format(args);
        if (_stacks)
        foreach (var a in args)
        if (a is JsError je)
            line += "\n" + je.stack;
        w.Write(line);
        w.Write('\n');
        Sink?.Invoke(line, err);
        if (diag != 0 && LogToDiag)
            JsDiag.ConsoleMessage(diag == 1, line);
    }

    /// <summary>Node's <c>util.format(...args)</c>.</summary>
    public static string Format(object?[] args)
    {
        if (args.Length == 0)
            return "";
        var sb = new StringBuilder();
        int start = 0;
        if (args[0] is string f && args.Length > 1 && f.Contains('%'))
        {
            int ai = 1;
            for (int i = 0; i < f.Length; i++)
            {
                char c = f[i];
                if (c == '%' && i + 1 < f.Length)
                {
                    char d = f[i + 1];
                    if (d == '%')
                    {
                        sb.Append('%');
                        i++;
                        continue;
                    }
                    if (ai < args.Length && "sdifjoOc".IndexOf(d) >= 0)
                    {
                        var a = args[ai++];
                        switch (d)
                        {
                            case 's':
                                sb.Append(a is string s ? s : a is double or bool or null ? Prim(a) : JsInspect.Inspect(a, depth: 1));
                                break;
                            case 'd':
                            case 'i':
                                {
                                    double n = Js.ToNumber(a);
                                    if (d == 'i')
                                        n = Math.Truncate(n);
                                    sb.Append(JsInspect.Number(n));
                                    break;
                                }
                            case 'f':
                                sb.Append(JsInspect.Number(Js.ToNumber(a)));
                                break;
                            case 'j':
                                sb.Append(JsJson.stringify(a) ?? "undefined");
                                break;
                            case 'o':
                            case 'O':
                                sb.Append(JsInspect.Inspect(a));
                                break;
                            case 'c':
                                break;
                        }
                        i++;
                        continue;
                    }
                }
                sb.Append(c);
            }
            start = ai;
            for (int i = start; i < args.Length; i++)
            {
                sb.Append(' ');
                sb.Append(args[i] is string s ? s : JsInspect.Inspect(args[i]));
            }
            return sb.ToString();
        }
        for (int i = 0; i < args.Length; i++)
        {
            if (i > 0)
                sb.Append(' ');
            sb.Append(args[i] is string s ? s : JsInspect.Inspect(args[i]));
        }
        return sb.ToString();
    }
    private static string Prim(object? a) => a switch { null => "undefined", double d => JsInspect.Number(d), bool b => b ? "true" : "false", _ => Js.ToStr(a) };
}

/// <summary>Marks a value that console.log should print as <c>null</c> (C# null prints as <c>undefined</c> by default;
/// the compiler wraps values whose TS type is null-but-not-undefined).</summary>
public sealed class JsNull
{
    public static readonly JsNull Value = new();
    private JsNull()
    {
    }
    public override string ToString() => "null";
    public static object Of(object? v) => v ?? Value;
}

/// <summary>Node's <c>util.inspect</c> (the subset JS game code prints: primitives, arrays, plain objects, class
/// instances, Map, Set, errors, functions; depth 2, breakLength 80, compact 3).</summary>
public static class JsInspect
{
    private sealed class Ctx
    {
        public int IndentationLvl;
        public int CurrentDepth;
        public int Depth = 2;
        public const int BreakLength = 80, Compact = 3, MaxArrayLength = 100;
        public readonly List<object> Seen = new();
        public Dictionary<object, int>? Circular;
    }

    public static string Inspect(object? v, int depth = 2)
    {
        var ctx = new Ctx { Depth = depth };
        var s = FormatValue(ctx, v, 0, true);
        if (ctx.Circular != null && v != null && ctx.Circular.TryGetValue(v, out var idx))
            s = $"<ref *{idx}> " + s;
        return s;
    }

    public static string Number(double d) => d == 0 && double.IsNegative(d) ? "-0" : JsNumber.ToString(d);

    private static string FormatValue(Ctx ctx, object? v, int recurseTimes, bool typedArray = false)
    {
        switch (v)
        {
            case null:
                return "undefined";
            case JsNull:
                return "null";
            case double d:
                return Number(d);
            case int i:
                return JsNumber.ToString(i);
            case float f:
                return Number(f);
            case long l:
                return JsNumber.ToString(l);
            case bool b:
                return b ? "true" : "false";
            case string s:
                return StrEscape(s);
            case Delegate dl:
                return "[Function (anonymous)]";
        }
        if (ctx.Seen.Contains(v))
        {
            ctx.Circular ??= new(ReferenceEqualityComparer.Instance);
            if (!ctx.Circular.TryGetValue(v, out var idx))
            {
                idx = ctx.Circular.Count + 1;
                ctx.Circular[v] = idx;
            }
            return $"[Circular *{idx}]";
        }
        return FormatRaw(ctx, v, recurseTimes);
    }

    private static readonly System.Text.RegularExpressions.Regex IdentRe = new("^[a-zA-Z_][a-zA-Z_0-9]*$", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static string FormatRaw(Ctx ctx, object v, int recurseTimes)
    {
        string braceOpen, braceClose;
        bool isArray = false;
        var output = new List<string>();
        string? className = null;
        var t = v.GetType();
        bool isMap = t.IsGenericType && (t.GetGenericTypeDefinition() == typeof(JsMap<,>));
        bool isSet = t.IsGenericType && (t.GetGenericTypeDefinition() == typeof(JsSet<>));

        if (v is JsError err)
        {
            return err.stack.Split('\n')[0];
        }

        if (v is IJsArray arr)
        {
            isArray = true;
            braceOpen = "[";
            braceClose = "]";
            if (arr.Count == 0)
                return "[]";
            if (recurseTimes > ctx.Depth)
                return "[Array]";
        }
        else if (isMap || isSet)
        {
            int size = (int)t.GetProperty("size")!.GetValue(v)!;
            var name = isMap ? "Map" : "Set";
            braceOpen = $"{name}({size}) {{";
            braceClose = "}";
            if (size == 0)
                return $"{name}({size}) {{}}";
            if (recurseTimes > ctx.Depth)
                return $"[{name}]";
        }
        else if (v is IJsObject jo)
        {
            className = jo.__className;
            if (className == null && JsProtos.HasNullProto(jo))
                className = "[Object: null prototype]";
            // (like util.inspect: a tag that is an own enumerable property is listed as a property, not in the prefix)
            if (JsSymbol.TagOf(jo) is { } tag && tag != className && tag != "")
            {
                var own = new List<string>();
                JsSymbols.OwnSymbolKeys(jo, own);
                if (!own.Contains(JsSymbol.toStringTag.Key))
                    className = (className ?? "Object") + " [" + tag + "]";
            }
            braceOpen = className != null ? className + " {" : "{";
            braceClose = "}";
            var keys = new List<string>();
            JsKeys.OwnAll(jo, keys);
            if (keys.Count == 0)
                return className != null ? className + " {}" : "{}";
            if (recurseTimes > ctx.Depth)
                return $"[{className ?? "Object"}]";
        }
        else if (v is TypedArray ta)
        {
            braceOpen = $"{t.Name}({ta.length}) [";
            braceClose = "]";
            if (ta.length == 0)
                return $"{t.Name}(0) []";
            if (recurseTimes > ctx.Depth)
                return $"[{t.Name}]";
            isArray = true;
        }
        else
            return v.ToString() ?? "";

        recurseTimes++;
        ctx.Seen.Add(v);
        ctx.CurrentDepth = recurseTimes;
        if (v is IJsArray a2)
        {
            int n = Math.Min(a2.Count, Ctx.MaxArrayLength);
            for (int i = 0; i < n; i++)
                output.Add(FormatProp(ctx, a2.GetBoxed(i), recurseTimes, null));
            if (a2.Count > n)
                output.Add($"... {a2.Count - n} more item{(a2.Count - n > 1 ? "s" : "")}");
        }
        else if (v is TypedArray ta2)
        {
            int n = Math.Min(ta2.length, Ctx.MaxArrayLength);
            for (int i = 0; i < n; i++)
                output.Add(Number(ta2[i]));
            if (ta2.length > n)
                output.Add($"... {ta2.length - n} more item{(ta2.length - n > 1 ? "s" : "")}");
        }
        else if (isMap)
        {
            ctx.IndentationLvl += 2;
            foreach (var kv in (IEnumerable)v)
            {
                var kt = kv.GetType();
                var k = kt.GetProperty("Key")!.GetValue(kv);
                var val = kt.GetProperty("Value")!.GetValue(kv);
                output.Add(FormatValue(ctx, JsDyn.Box(k), recurseTimes) + " => " + FormatValue(ctx, JsDyn.Box(val), recurseTimes));
            }
            ctx.IndentationLvl -= 2;
        }
        else if (isSet)
        {
            ctx.IndentationLvl += 2;
            foreach (var x in (IEnumerable)v)
                output.Add(FormatValue(ctx, JsDyn.Box(x), recurseTimes));
            ctx.IndentationLvl -= 2;
        }
        else if (v is IJsObject jo2)
        {
            var keys = new List<string>();
            JsKeys.OwnAll(jo2, keys);   // (symbol-keyed properties last, like util.inspect)
            foreach (var k in keys)
            {
                jo2.__tryGet(k, out var val);
                output.Add(FormatProp(ctx, val, recurseTimes, k));
            }
        }
        ctx.Seen.RemoveAt(ctx.Seen.Count - 1);
        string res = ReduceToSingleString(ctx, output, "", braceOpen, braceClose, isArray, recurseTimes, v);
        return res;
    }

    private static string FormatProp(Ctx ctx, object? val, int recurseTimes, string? key)
    {
        ctx.IndentationLvl += 2;
        var str = FormatValue(ctx, val, recurseTimes);
        ctx.IndentationLvl -= 2;
        if (key == null)
            return str;
        var name = JsSymbol.IsKey(key) ? (JsSymbol.FromKey(key)?.toString() ?? key) : IdentRe.IsMatch(key) ? key : StrEscape(key);
        return name + ": " + str;
    }

    private static string ReduceToSingleString(Ctx ctx, List<string> output, string @base, string braceOpen, string braceClose, bool isArray, int recurseTimes, object value)
    {
        int entries = output.Count;
        if (isArray && entries > 6)
            output = GroupArrayElements(ctx, output, value);
        if (ctx.CurrentDepth - recurseTimes < Ctx.Compact && entries == output.Count)
        {
            int start = output.Count + ctx.IndentationLvl + braceOpen.Length + @base.Length + 10;
            if (IsBelowBreakLength(ctx, output, start, @base))
            {
                var joined = string.Join(", ", output);
                if (!joined.Contains('\n'))
                    return (@base.Length > 0 ? @base + " " : "") + braceOpen + " " + joined + " " + braceClose;
            }
        }
        var indentation = "\n" + new string(' ', ctx.IndentationLvl);
        return (@base.Length > 0 ? @base + " " : "") + braceOpen + indentation + "  " + string.Join("," + indentation + "  ", output) + indentation + braceClose;
    }

    private static bool IsBelowBreakLength(Ctx ctx, List<string> output, int start, string @base)
    {
        int total = output.Count + start;
        if (total + output.Count > Ctx.BreakLength)
            return false;
        foreach (var s in output)
        {
            total += s.Length;
            if (total > Ctx.BreakLength)
                return false;
        }
        return @base.Length == 0 || !@base.Contains('\n');
    }

    private static List<string> GroupArrayElements(Ctx ctx, List<string> output, object value)
    {
        int totalLength = 0, maxLength = 0;
        int outputLength = output.Count;
        if (value is IJsArray va && va.Count > Ctx.MaxArrayLength)
            outputLength--;
        else if (value is TypedArray vt && vt.length > Ctx.MaxArrayLength)
            outputLength--;
        const int separatorSpace = 2;
        var dataLen = new int[outputLength];
        for (int i = 0; i < outputLength; i++)
        {
            int len = output[i].Length;
            dataLen[i] = len;
            totalLength += len + separatorSpace;
            if (maxLength < len)
                maxLength = len;
        }
        int actualMax = maxLength + separatorSpace;
        if (actualMax * 3 + ctx.IndentationLvl < Ctx.BreakLength && ((double)totalLength / actualMax > 5 || maxLength <= 6))
        {
            const double approxCharHeights = 2.5, averageBias0 = 0;
            double averageBias = Math.Sqrt(actualMax - (double)totalLength / output.Count) + averageBias0;
            double biasedMax = Math.Max(actualMax - 3 - averageBias, 1);
            int columns = (int)Math.Min(Math.Min(
                JsMath.round(Math.Sqrt(approxCharHeights * biasedMax * outputLength) / biasedMax),
                Math.Floor((double)(Ctx.BreakLength - ctx.IndentationLvl) / actualMax)),
                Math.Min(Ctx.Compact * 4, 15));
            if (columns <= 1)
                return output;
            var tmp = new List<string>();
            var maxLineLength = new List<int>();
            for (int i = 0; i < columns; i++)
            {
                int lineLength = 0;
                for (int j = i; j < output.Count; j += columns)
                if (j < outputLength && dataLen[j] > lineLength)
                    lineLength = dataLen[j];
                maxLineLength.Add(lineLength + separatorSpace);
            }
            bool padStart = true;
            if (value is IJsArray av)
            {
                for (int i = 0; i < av.Count && i < output.Count; i++)
                {
                    var e = av.GetBoxed(i);
                    if (e is not (double or int or float or long))
                    {
                        padStart = false;
                        break;
                    }
                }
            }
            for (int i = 0; i < outputLength; i += columns)
            {
                int max = Math.Min(i + columns, outputLength);
                var str = new StringBuilder();
                int j = i;
                for (; j < max - 1; j++)
                {
                    int padding = maxLineLength[j - i];
                    var cell = output[j] + ", ";
                    str.Append(padStart ? cell.PadLeft(padding) : cell.PadRight(padding));
                }
                if (padStart)
                {
                    int padding = maxLineLength[j - i] - separatorSpace;
                    str.Append(output[j].PadLeft(padding));
                }
                else
                    str.Append(output[j]);
                tmp.Add(str.ToString());
            }
            if (outputLength < output.Count)
                tmp.Add(output[outputLength]);
            output = tmp;
        }
        return output;
    }

    /// <summary>Node's strEscape: single quotes unless the string contains them (then double quotes, then backticks).</summary>
    public static string StrEscape(string s)
    {
        char quote = '\'';
        if (s.Contains('\''))
        {
            if (!s.Contains('"'))
                quote = '"';
            else if (!s.Contains('`') && !s.Contains("${"))
                quote = '`';
        }
        var sb = new StringBuilder(s.Length + 2);
        sb.Append(quote);
        foreach (char c in s)
        {
            if (c == quote)
            {
                sb.Append('\\').Append(c);
                continue;
            }
            switch (c)
            {
                case '\n':
                    sb.Append("\\n");
                    break;
                case '\t':
                    sb.Append("\\t");
                    break;
                case '\r':
                    sb.Append("\\r");
                    break;
                case '\b':
                    sb.Append("\\b");
                    break;
                case '\f':
                    sb.Append("\\f");
                    break;
                case (char)11:
                    sb.Append("\\x0B");
                    break;
                case '\\':
                    sb.Append("\\\\");
                    break;
                default:
                    if (c < 0x20 || c == 0x7f)
                        sb.Append("\\x").Append(((int)c).ToString("X2"));
                    else
                        sb.Append(c);
                    break;
            }
        }
        sb.Append(quote);
        return sb.ToString();
    }
}
