using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BdvEngine.Dev;

/// <summary>The console's reply JSON (docs/native/console.md "Replies"). Built on the main thread (values are read there).</summary>
internal static class EvalReply
{
    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonWriterOptions WriterOptions = new() { SkipValidation = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string Build(Action<Utf8JsonWriter> body)
    {
        var buf = new ArrayBufferWriter<byte>(512);
        using (var w = new Utf8JsonWriter(buf, WriterOptions))
        {
            w.WriteStartObject();
            body(w);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buf.WrittenSpan);
    }

    private static void Common(Utf8JsonWriter w, EvalJob j)
    {
        w.WriteNumber("id", j.Id);
        w.WriteStartObject("ms");
        w.WriteNumber("queue", Math.Round(j.Queued.Elapsed.TotalMilliseconds, 2));
        if (j.Compile != null)
        {
            w.WriteNumber("compile", Math.Round(j.CompileClock.Elapsed.TotalMilliseconds, 2));
            if (j.Compile.TryGetValue("ms", out var cm) && cm is double cms)
                w.WriteNumber("roslyn", Math.Round(cms, 2));
            if (j.Opt("timings") is "1" or "true")
                foreach (var k in new[] { "refsMs", "diagMs", "emitMs" })
                    if (j.Compile.TryGetValue(k, out var v) && v is double d)
                        w.WriteNumber(k[..^2], Math.Round(d, 2));
        }
        if (j.Started)
            w.WriteNumber("run", Math.Round(j.RunClock.Elapsed.TotalMilliseconds, 2));
        w.WriteNumber("total", Math.Round(j.Total.Elapsed.TotalMilliseconds, 2));
        w.WriteEndObject();
        if (j.Started)
        {
            w.WriteNumber("frames", Engine.FramesRendered - j.FramesAtStart);
            w.WriteNumber("gameTime", Math.Round(Time.Total - j.TimeAtStart, 6));
        }
        if (j.Log is { Count: > 0 } log)
        {
            w.WriteStartArray("log");
            foreach (var l in log)
                w.WriteStringValue(l);
            w.WriteEndArray();
        }
        if (j.Compile != null && j.Compile.TryGetValue("diagnostics", out var dj) && dj is string ds && ds.Length > 2)
        {
            // warnings of a successful compile
            var arr = JsonNode.Parse(ds) as JsonArray;
            if (arr != null && arr.Count > 0 && j.Compile.TryGetValue("ok", out var ok) && ok is true)
            {
                w.WritePropertyName("warnings");
                arr.WriteTo(w);
            }
        }
    }

    public static string Ok(EvalJob j, bool hasValue, object? value) => Build(w =>
    {
        w.WriteBoolean("ok", true);
        if (hasValue)
        {
            w.WritePropertyName("value");
            int depth = int.TryParse(j.Opt("depth"), out var d) ? Math.Clamp(d, 0, 32) : 4;
            int items = int.TryParse(j.Opt("items"), out var it) ? Math.Clamp(it, 1, 100_000) : 100;
            try
            {
                EvalJson.Write(w, value, new EvalJson.Options { Depth = depth, MaxItems = items, Privates = j.Opt("privates") is "1" or "true" });
            }
            catch (Exception e) { w.WriteStringValue($"[could not serialize: {e.GetType().Name}: {e.Message}]"); }
            if (value != null)
            {
                var t = value is EvalDynamic dyn && dyn.Target != null ? dyn.Target.GetType() : value.GetType();
                w.WriteString("type", EvalTypeNames.Display(t));
                string? text = null;
                try
                {
                    // ToString only when the type has its own (not "Namespace.Type")
                    var ts = t.GetMethod("ToString", Type.EmptyTypes);
                    if (ts != null && ts.DeclaringType != typeof(object) && ts.DeclaringType != typeof(ValueType) && value is not string
                        && !t.Name.Contains("AnonymousType", StringComparison.Ordinal) && !t.IsPrimitive)
                        text = value.ToString();
                }
                catch { }
                if (text != null)
                    w.WriteString("text", text.Length > 2000 ? text[..2000] + "…" : text);
            }
            else if (j.Compile?.TryGetValue("valueType", out var vt) == true && vt is string vts)
                w.WriteString("type", vts);
        }
        Common(w, j);
    });

    public static string Error(EvalJob j, string kind, string message) => Build(w =>
    {
        w.WriteBoolean("ok", false);
        w.WriteString("error", kind);
        w.WriteString("message", message);
        Common(w, j);
    });

    public static string CompileError(EvalJob j, IDictionary<string, object?> r) => Build(w =>
    {
        w.WriteBoolean("ok", false);
        w.WriteString("error", "compile");
        if (r.TryGetValue("error", out var ce) && ce is string ces)
        {
            w.WriteString("message", ces);
            Common(w, j);
            return;
        }
        var ds = r.TryGetValue("diagnostics", out var dj) && dj is string s ? s : "[]";
        var arr = JsonNode.Parse(ds) as JsonArray ?? new JsonArray();
        var errs = arr.Where(n => n?["severity"]?.GetValue<string>() == "error").ToList();
        w.WriteString("message", errs.Count == 1 ? errs[0]!["text"]!.GetValue<string>() : $"{errs.Count} errors; the first: {errs.FirstOrDefault()?["text"]?.GetValue<string>()}");
        var hint = Hint(errs);
        if (hint != null)
            w.WriteString("hint", hint);
        w.WritePropertyName("diagnostics");
        arr.WriteTo(w);
        Common(w, j);
    });

    /// <summary>A better word for the commonest REPL mistakes.</summary>
    private static string? Hint(List<JsonNode?> errs)
    {
        foreach (var e in errs)
        {
            var msg = e?["message"]?.GetValue<string>() ?? "";
            var id = e?["id"]?.GetValue<string>();
            if ((id == "CS1061" || id == "CS0117") && msg.Contains("'dbg' does not contain"))
                return "dbg has: " + (Dbg.Names.Count > 0 ? string.Join(", ", Dbg.Names) : "nothing (the game calls Dbg.Expose)") + " — dbg.help() lists them with their members";
            if (id == "CS0103" && msg.Contains("'dbg'"))
                return "dbg is the game's debug surface (Dbg.Expose)";
            if (id is "CS1061" or "CS0117")
            {
                // "'Lunges' does not contain a definition for 'drag'": the member with another case, when there is one
                var m = System.Text.RegularExpressions.Regex.Match(msg, @"'([^']+)' does not contain a definition for '([^']+)'");
                if (m.Success)
                    return $"names are case-sensitive in C#; dbg.help() and /complete list what exists";
            }
            if (id == "CS4032" || id == "CS4033")
                return "await needs a top-level statement (or an async lambda / local function)";
        }
        return null;
    }

    public static string Exception(EvalJob j, Exception e) => Build(w =>
    {
        w.WriteBoolean("ok", false);
        if (e is EvalTimeoutException)
        {
            w.WriteString("error", "timeout");
            w.WriteString("message", $"a loop in the snippet was still running after {j.TimeoutS:0.###} s (stopped by the loop guard)");
        }
        else if (e is OperationCanceledException && j.TimedOut)
        {
            w.WriteString("error", "timeout");
            w.WriteString("message", "the eval timed out");
        }
        else
        {
            w.WriteString("error", "exception");
            w.WriteString("message", $"{e.GetType().Name}: {e.Message}");
        }
        w.WritePropertyName("exception");
        ExceptionJson(w, e, 0);
        Common(w, j);
    });

    private static void ExceptionJson(Utf8JsonWriter w, Exception e, int depth)
    {
        w.WriteStartObject();
        w.WriteString("type", e.GetType().FullName);
        w.WriteString("message", e.Message);
        w.WriteStartArray("stack");
        foreach (var line in StackLines(e))
            w.WriteStringValue(line);
        w.WriteEndArray();
        if (e.InnerException != null && depth < 4)
        {
            w.WritePropertyName("inner");
            ExceptionJson(w, e.InnerException, depth + 1);
        }
        else if (e is AggregateException ag && ag.InnerExceptions.Count > 1 && depth < 4)
        {
            w.WriteStartArray("inners");
            foreach (var ie in ag.InnerExceptions.Take(8))
                ExceptionJson(w, ie, depth + 1);
            w.WriteEndArray();
        }
        w.WriteEndObject();
    }

    /// <summary>The frames that matter: the snippet's (<c>at &lt;eval&gt;:line 3</c>), the game's and the engine's — not the
    /// reflection, async-machinery and console frames around them.</summary>
    internal static List<string> StackLines(Exception e)
    {
        var list = new List<string>();
        var st = new System.Diagnostics.StackTrace(e, fNeedFileInfo: true);
        foreach (var f in st.GetFrames())
        {
            var m = f.GetMethod();
            if (m == null)
                continue;
            var dt = m.DeclaringType;
            string ns = dt?.Namespace ?? "";
            if (ns.StartsWith("System.Runtime.CompilerServices", StringComparison.Ordinal) || ns.StartsWith("System.Reflection", StringComparison.Ordinal)
                || ns == "System.Threading.Tasks" || ns == "System.Runtime.ExceptionServices" || dt == typeof(EvalService) || dt == typeof(EvalSyncContext)
                || dt == typeof(EvalGuard) || dt == typeof(EvalWaits))
                continue;
            string file = f.GetFileName() ?? "";
            int line = f.GetFileLineNumber();
            bool snippet = file == "eval" || (dt?.Assembly.GetName().Name?.StartsWith("bdv-eval-", StringComparison.Ordinal) ?? false);
            string where = snippet ? "<eval>" + (line > 0 ? ":line " + line : "") : file.Length > 0 ? $"{file}:line {line}" : "";
            string name;
            if (snippet)
            {
                // Script.<Initialize> / its state machine <<Initialize>>d__0.MoveNext → "the snippet"; G / <G>d__3 → G;
                // <<Initialize>>b__0_0 (a lambda) → "a lambda in the snippet"
                string raw = m.Name == "MoveNext" && dt != null ? dt.Name : m.Name;
                var inner = System.Text.RegularExpressions.Regex.Matches(raw, @"<([^<>]+)>").Select(x => x.Groups[1].Value).LastOrDefault();
                bool lambda = raw.Contains(">b__", StringComparison.Ordinal);
                name = lambda ? "a lambda in the snippet" : (inner ?? raw) is "Initialize" or "<Initialize>" or "Factory" ? "the snippet" : inner ?? raw;
            }
            else
                name = $"{Clean(dt)}.{m.Name}({string.Join(", ", m.GetParameters().Select(p => EvalTypeNames.Display(p.ParameterType)))})";
            list.Add(where.Length > 0 ? $"at {name} in {where}" : $"at {name}");
            if (list.Count >= 30)
                break;
        }
        return list;
    }

    private static string Clean(Type? t)
    {
        if (t == null)
            return "?";
        var n = EvalTypeNames.Display(t);
        // async state machines / lambdas of game code: Outer+<Method>d__5 → Outer.<Method>
        return n.Replace("+", ".");
    }

    public static string Completions(EvalJob j, IDictionary<string, object?> r) => Build(w =>
    {
        bool ok = r.TryGetValue("ok", out var o) && o is true;
        w.WriteBoolean("ok", ok);
        if (!ok)
        {
            w.WriteString("error", "compiler");
            w.WriteString("message", r.TryGetValue("error", out var e) ? e as string : "completion failed");
            Common(w, j);
            return;
        }
        if (r.TryGetValue("prefix", out var p) && p is string ps)
            w.WriteString("prefix", ps);
        if (r.TryGetValue("replaceStart", out var rs) && rs is int rsi)
            w.WriteNumber("replaceStart", rsi);
        if (r.TryGetValue("container", out var c) && c is string cs)
            w.WriteString("container", cs);
        w.WritePropertyName("items");
        (JsonNode.Parse(r.TryGetValue("items", out var it) && it is string its ? its : "[]") ?? new JsonArray()).WriteTo(w);
        Common(w, j);
    });

    public static string WithShot(string reply, FrameCapture.Result s)
    {
        var n = JsonNode.Parse(reply)!.AsObject();
        n["shot"] = new JsonObject { ["path"] = s.Path, ["width"] = s.Width, ["height"] = s.Height, ["frameWidth"] = s.FrameWidth, ["frameHeight"] = s.FrameHeight, ["frame"] = s.Frame };
        return n.ToJsonString(Relaxed);
    }

    public static string WithShotError(string reply, string error)
    {
        var n = JsonNode.Parse(reply)!.AsObject();
        n["shot"] = new JsonObject { ["error"] = error };
        return n.ToJsonString(Relaxed);
    }
}
