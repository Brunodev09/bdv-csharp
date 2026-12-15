namespace BdvEngine.Js;

/// <summary>
/// JS <c>Error</c> (and the built-in subclasses as nested types: <c>JsError.TypeError</c>, <c>RangeError</c>…). A TS
/// <c>class MyError extends Error</c> compiles to a subclass. Thrown non-Error values travel inside
/// <see cref="JsThrown"/>; .NET runtime exceptions caught by TS code are presented as the closest JS error.
/// </summary>
public class JsError : Exception, IJsObject
{
    public string message;
    public string name;
    public object? cause;

    public JsError() : this("") { }
    public JsError(string? message) : base(message ?? "")
    {
        this.message = message ?? "";
        name = "Error";
        if (CaptureStacks)
            _created = new System.Diagnostics.StackTrace(1, true).ToString();
    }
    /// <summary>Record the creation stack of every Error (JS semantics of <c>new Error().stack</c>; costly, off by default:
    /// env TSNET_ERROR_STACKS=1).</summary>
    public static bool CaptureStacks = Environment.GetEnvironmentVariable("TSNET_ERROR_STACKS") == "1";
    private string? _created;
    /// <summary>The JS error for a .NET exception keeps where that exception was thrown (its <c>stack</c>).</summary>
    private static JsError From(JsError je, Exception e)
    {
        je._created ??= e.StackTrace;
        return je;
    }
    public JsError(string? message, object? options) : this(message) { if (options is IJsObject o && o.__tryGet("cause", out var c)) cause = c; }

    public override string Message => message;

    /// <summary>JS <c>err.stack</c>: "Name: message" + the C# frames (#line maps them to the TS sources).</summary>
    public string stack => ToString() + (StackTrace != null ? "\n" + StackTrace : _created != null ? "\n" + _created : "");

    /// <summary>JS <c>String(err)</c> / <c>err.toString()</c>.</summary>
    public override string ToString() => message.Length == 0 ? name : name.Length == 0 ? message : name + ": " + message;
    public string toString() => ToString();

    public sealed class TypeError : JsError
    {
        public TypeError(string? m = "") : base(m) => name = "TypeError";
    }
    public sealed class RangeError : JsError
    {
        public RangeError(string? m = "") : base(m) => name = "RangeError";
    }
    public sealed class SyntaxError : JsError
    {
        public SyntaxError(string? m = "") : base(m) => name = "SyntaxError";
    }
    public sealed class ReferenceError : JsError
    {
        public ReferenceError(string? m = "") : base(m) => name = "ReferenceError";
    }
    public sealed class EvalError : JsError
    {
        public EvalError(string? m = "") : base(m) => name = "EvalError";
    }
    public sealed class AggregateError : JsError
    {
        public JsArray<object?> errors;
        public AggregateError(IEnumerable<object?> errors, string? m = "") : base(m) { name = "AggregateError"; this.errors = new JsArray<object?>(errors); }
    }
    public sealed class URIError : JsError
    {
        public URIError(string? m = "") : base(m) => name = "URIError";
    }

    /// <summary>The exception that carries <c>throw x</c>.</summary>
    public static Exception FromThrown(object? value) => value as Exception ?? new JsThrown(value);

    /// <summary>The JS value a <c>catch (e)</c> binds for a .NET exception.</summary>
    public static object? ToJsValue(Exception e)
    {
        if (Js.DebugCaught && e is not JsError && e is not JsThrown && e is not System.Reflection.TargetInvocationException)
            Console.Error.WriteLine("[tsnet] .NET exception → JS: " + e);
        return ToJsValueCore(e);
    }
    private static object? ToJsValueCore(Exception e) => e switch
    {
        JsThrown t => t.Value,
        JsError => e,
        System.Reflection.TargetInvocationException { InnerException: { } inner } => ToJsValue(inner),
        AggregateException { InnerExceptions.Count: 1 } a => ToJsValue(a.InnerExceptions[0]),
        NullReferenceException => From(new TypeError("Cannot read properties of null or undefined (" + e.Message + ")"), e),
        InvalidCastException => From(new TypeError(e.Message), e),
        IndexOutOfRangeException or ArgumentOutOfRangeException => From(new RangeError(e.Message), e),
        StackOverflowException or InsufficientExecutionStackException => new RangeError("Maximum call stack size exceeded"),
        _ => From(new JsError(e.GetType().Name + ": " + e.Message), e),
    };

    string? IJsObject.__className => name;
    void IJsObject.__keys(List<string> into)
    {
        if (cause != null)
            into.Add("cause");
        if (this is AggregateError)
            into.Add("errors");
    }
    bool IJsObject.__tryGet(string key, out object? value)
    {
        switch (key)
        {
            case "message":
                value = message;
                return true;
            case "name":
                value = name;
                return true;
            case "stack":
                value = stack;
                return true;
            case "cause":
                value = cause;
                return true;
            case "errors" when this is AggregateError ag:
                value = ag.errors;
                return true;
        }
        value = null;
        return false;
    }
    bool IJsObject.__trySet(string key, object? value)
    {
        switch (key)
        {
            case "message":
                message = Js.ToStr(value);
                return true;
            case "name":
                name = Js.ToStr(value);
                return true;
            case "cause":
                cause = value;
                return true;
        }
        return false;
    }
}

/// <summary><c>throw value</c> where value is not an Error (a string, a number, a plain object…).</summary>
public sealed class JsThrown : Exception
{
    public readonly object? Value;
    public JsThrown(object? value) : base("Uncaught " + Js.ToStr(value)) => Value = value;
}
