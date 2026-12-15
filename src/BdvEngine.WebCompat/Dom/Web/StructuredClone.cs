using System.Buffers;
using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using BdvEngine.Js;
using BdvEngine.Three;

namespace BdvEngine.Dom;

/// <summary>
/// The HTML structured-clone algorithm as a serialisation (what IndexedDB stores): a value is cloned the moment it is
/// handed over (<c>store.put(v)</c>), into a self-describing JSON form that is written to disk as is and re-read as fresh
/// JS objects (<see cref="BdvEngine.Js.JsObject"/>, <c>JsArray&lt;object?&gt;</c>, <c>JsMap</c>, <c>JsSet</c>, <see cref="JsDate"/>, typed
/// arrays) on every read — like the browser, a class instance comes back as a plain object.
/// <para>Supported: undefined / null, booleans, numbers (NaN, ±Infinity, −0 kept), strings, plain objects (every
/// tsnet-generated class, <see cref="BdvEngine.Js.JsObject"/>, <c>JsRecord</c>, dictionaries with string keys, anonymous / POCO objects
/// by their public fields and properties), arrays (<c>JsArray</c>, C# arrays, lists), <c>Map</c>, <c>Set</c>, <c>Date</c>,
/// typed arrays, <c>byte[]</c> (an ArrayBuffer), RegExp, Error objects; shared references and cycles are preserved.
/// Functions throw <c>DataCloneError</c>.</para>
/// </summary>
public static class StructuredClone
{
    /// <summary>Marker key of the tagged forms (a plain object can never collide in practice; one that has it is escaped).</summary>
    internal const string Tag = "\u0000";

    /// <summary>The internal clone tree: double, string, bool, <see cref="JsNull"/>, <see cref="Undefined"/>, and the node
    /// classes below (shared nodes stay shared, so references / cycles survive).</summary>
    internal sealed class Undefined
    {
        public static readonly Undefined Value = new();
    }
    internal sealed class ObjNode
    {
        public readonly List<KeyValuePair<string, object?>> Props = new();
    }
    internal sealed class ArrNode
    {
        public readonly List<object?> Items = new();
    }
    internal sealed class MapNode
    {
        public readonly List<(object? k, object? v)> Entries = new();
    }
    internal sealed class SetNode
    {
        public readonly List<object?> Items = new();
    }
    internal sealed class DateNode
    {
        public double Ms;
    }
    internal sealed class TypedNode
    {
        public string Kind = ""; public byte[] Bytes = Array.Empty<byte>();
    }
    internal sealed class BytesNode
    {
        public byte[] Bytes = Array.Empty<byte>();
    }
    internal sealed class RegExpNode
    {
        public string Source = "", Flags = "";
    }
    internal sealed class ErrorNode
    {
        public string Name = "Error", Message = "";
    }

    // ── value → tree ──────────────────────────────────────────────────────────────────────────

    /// <summary>Clone <paramref name="value"/> into the tree form (throws <c>DataCloneError</c> for functions and other
    /// uncloneable values).</summary>
    internal static object? ToTree(object? value) => ToTree(value, new Dictionary<object, object>(ReferenceEqualityComparer.Instance));

    private static object? ToTree(object? v, Dictionary<object, object> seen)
    {
        switch (v)
        {
            case null:
                return Undefined.Value;
            case JsNull:
                return JsNull.Value;
            case string s:
                return s;
            case double d:
                return d;
            case bool b:
                return b;
            case int i:
                return (double)i;
            case float f:
                return (double)f;
            case long l:
                return (double)l;
            case uint ui:
                return (double)ui;
            case short sh:
                return (double)sh;
            case ushort us:
                return (double)us;
            case byte by:
                return (double)by;
            case sbyte sb:
                return (double)sb;
            case ulong ul:
                return (double)ul;
            case decimal m:
                return (double)m;
            case char c:
                return c.ToString();
            case Enum e:
                return Convert.ToDouble(e, CultureInfo.InvariantCulture);
            case Delegate:
                throw CloneError("function could not be cloned.");
            case Undefined:
                return Undefined.Value;
        }
        if (seen.TryGetValue(v, out var done))
            return done;
        switch (v)
        {
            case JsDate dt:
                {
                    var n = new DateNode { Ms = dt.getTime() };
                    seen[v] = n;
                    return n;
                }
            case DateTime dtm:
                {
                    var n = new DateNode { Ms = (dtm.ToUniversalTime() - DateTime.UnixEpoch).TotalMilliseconds };
                    seen[v] = n;
                    return n;
                }
            case byte[] bytes:
                {
                    var n = new BytesNode { Bytes = (byte[])bytes.Clone() };
                    seen[v] = n;
                    return n;
                }
            case TypedArray ta:
                {
                    var n = new TypedNode { Kind = TypedKind(ta), Bytes = TypedBytes(ta) };
                    seen[v] = n;
                    return n;
                }
            case BdvEngine.Uint8ClampedArray ca:
                {
                    var n = new TypedNode { Kind = "Uint8ClampedArray", Bytes = (byte[])ca.Bytes.Clone() };
                    seen[v] = n;
                    return n;
                }
            case JsRegExp re:
                {
                    var n = new RegExpNode { Source = re.source, Flags = re.flags };
                    seen[v] = n;
                    return n;
                }
            case JsError er:
                {
                    var n = new ErrorNode { Name = er.name, Message = er.message };
                    seen[v] = n;
                    return n;
                }
            case Exception ex:
                {
                    var n = new ErrorNode { Name = "Error", Message = ex.Message };
                    seen[v] = n;
                    return n;
                }
        }
        var t = v.GetType();
        if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(JsMap<,>))
        {
            var n = new MapNode();
            seen[v] = n;
            foreach (var item in (IEnumerable)v)
            {
                var it = item.GetType();
                n.Entries.Add((ToTree(it.GetProperty("Key")!.GetValue(item), seen), ToTree(it.GetProperty("Value")!.GetValue(item), seen)));
            }
            return n;
        }
        if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(JsSet<>))
        {
            var n = new SetNode();
            seen[v] = n;
            foreach (var item in (IEnumerable)v)
                n.Items.Add(ToTree(item, seen));
            return n;
        }
        if (v is IJsArray ja)
        {
            var n = new ArrNode();
            seen[v] = n;
            for (int i = 0; i < ja.Count; i++)
                n.Items.Add(ToTree(ja.GetBoxed(i), seen));
            return n;
        }
        if (v is IJsObject jo)
        {
            var n = new ObjNode();
            seen[v] = n;
            var keys = new List<string>();
            JsKeys.Own(jo, keys);
            foreach (var k in keys)
            {
                jo.__tryGet(k, out var x);
                if (x is Delegate)
                    throw CloneError($"property '{k}' is a function and could not be cloned.");
                n.Props.Add(new(k, ToTree(x, seen)));
            }
            return n;
        }
        if (v is IDictionary dict)
        {
            if (t.IsGenericType && t.GetGenericArguments()[0] != typeof(string) && t.GetGenericArguments()[0] != typeof(object))
            {
                // a C# dictionary keyed by non-strings is a Map
                var mn = new MapNode();
                seen[v] = mn;
                foreach (DictionaryEntry de2 in dict)
                    mn.Entries.Add((ToTree(de2.Key, seen), ToTree(de2.Value, seen)));
                return mn;
            }
            var n = new ObjNode();
            seen[v] = n;
            foreach (DictionaryEntry de2 in dict)
            {
                if (de2.Value is Delegate)
                    throw CloneError($"property '{de2.Key}' is a function and could not be cloned.");
                n.Props.Add(new(Js.Js.ToStr(de2.Key), ToTree(de2.Value, seen)));
            }
            return n;
        }
        if (v is System.Dynamic.ExpandoObject exp)
        {
            var n = new ObjNode();
            seen[v] = n;
            foreach (var kv in (IDictionary<string, object?>)exp)
                n.Props.Add(new(kv.Key, ToTree(kv.Value, seen)));
            return n;
        }
        if (v is IEnumerable en && v is not string)
        {
            var n = new ArrNode();
            seen[v] = n;
            foreach (var x in en)
                n.Items.Add(ToTree(x, seen));
            return n;
        }
        if (t.IsPrimitive || t.IsPointer)
            throw CloneError($"{t.Name} could not be cloned.");
        {
            // a plain C# object (anonymous type, POCO, record): public instance fields and properties
            var n = new ObjNode();
            seen[v] = n;
            foreach (var m in Members(t))
            {
                object? x = m is FieldInfo fi ? fi.GetValue(v) : ((PropertyInfo)m).GetValue(v);
                if (x is Delegate)
                    continue;     // methods / callbacks are not data (the prototype's in JS)
                n.Props.Add(new(m.Name, ToTree(x, seen)));
            }
            return n;
        }
    }

    private static readonly Dictionary<Type, MemberInfo[]> _members = new();
    private static MemberInfo[] Members(Type t)
    {
        lock (_members)
        {
            if (_members.TryGetValue(t, out var ms))
                return ms;
            var list = new List<MemberInfo>();
            foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.Instance))
                list.Add(f);
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                if (p.CanRead && p.GetIndexParameters().Length == 0 && p.GetMethod!.IsPublic)
                    list.Add(p);
            return _members[t] = list.ToArray();
        }
    }

    internal static DOMException CloneError(string msg) => new($"Failed to execute 'structuredClone': {msg}", "DataCloneError");

    private static string TypedKind(TypedArray ta) => ta is TypedArrayView ? TypedKind(ta.Clone()) : ta.GetType().Name;
    private static byte[] TypedBytes(TypedArray ta)
    {
        var raw = ta is TypedArrayView ? ta.Clone().Raw : ta.Raw;
        return raw switch
        {
            float[] f => MemoryMarshal.AsBytes(f.AsSpan()).ToArray(),
            double[] d => MemoryMarshal.AsBytes(d.AsSpan()).ToArray(),
            ushort[] u16 => MemoryMarshal.AsBytes(u16.AsSpan()).ToArray(),
            short[] i16 => MemoryMarshal.AsBytes(i16.AsSpan()).ToArray(),
            uint[] u32 => MemoryMarshal.AsBytes(u32.AsSpan()).ToArray(),
            int[] i32 => MemoryMarshal.AsBytes(i32.AsSpan()).ToArray(),
            byte[] u8 => (byte[])u8.Clone(),
            sbyte[] i8 => MemoryMarshal.AsBytes(i8.AsSpan()).ToArray(),
            _ => throw CloneError(ta.GetType().Name + " could not be cloned."),
        };
    }

    internal static object MakeTyped(string kind, byte[] b) => kind switch
    {
        "Float32Array" => new Float32Array(MemoryMarshal.Cast<byte, float>(b).ToArray()),
        "Float64Array" => new Float64Array(MemoryMarshal.Cast<byte, double>(b).ToArray()),
        "Uint16Array" => new Uint16Array(MemoryMarshal.Cast<byte, ushort>(b).ToArray()),
        "Int16Array" => new Int16Array(MemoryMarshal.Cast<byte, short>(b).ToArray()),
        "Uint32Array" => new Uint32Array(MemoryMarshal.Cast<byte, uint>(b).ToArray()),
        "Int32Array" => new Int32Array(MemoryMarshal.Cast<byte, int>(b).ToArray()),
        "Uint8Array" => new Uint8Array((byte[])b.Clone()),
        "Uint8ClampedArray" => new BdvEngine.Three.Uint8ClampedArray((byte[])b.Clone()),
        "Int8Array" => new Int8Array(MemoryMarshal.Cast<byte, sbyte>(b).ToArray()),
        _ => (byte[])b.Clone(),
    };

    // ── tree → JSON ───────────────────────────────────────────────────────────────────────────

    /// <summary>Serialise a clone tree (UTF-8 JSON, tagged forms for what JSON lacks).</summary>
    internal static byte[] Write(object? tree)
    {
        var buf = new ArrayBufferWriter<byte>(256);
        using (var w = new Utf8JsonWriter(buf, new JsonWriterOptions { SkipValidation = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            WriteNode(w, tree, new Dictionary<object, int>(ReferenceEqualityComparer.Instance));
        return buf.WrittenSpan.ToArray();
    }

    internal static void WriteNode(Utf8JsonWriter w, object? n, Dictionary<object, int> ids)
    {
        switch (n)
        {
            case null:
            case Undefined:
                w.WriteStartObject();
                w.WriteString(Tag, "u");
                w.WriteEndObject();
                return;
            case JsNull:
                w.WriteNullValue();
                return;
            case bool b:
                w.WriteBooleanValue(b);
                return;
            case string s:
                w.WriteStringValue(s);
                return;
            case double d:
                if (double.IsFinite(d) && !(d == 0 && double.IsNegative(d)))
                    w.WriteNumberValue(d);
                else
                {
                    w.WriteStartObject();
                    w.WriteString(Tag, "n");
                    w.WriteString("v", double.IsNaN(d) ? "NaN" : double.IsPositiveInfinity(d) ? "Infinity" : double.IsNegativeInfinity(d) ? "-Infinity" : "-0");
                    w.WriteEndObject();
                }
                return;
        }
        if (ids.TryGetValue(n, out int id))
        {
            w.WriteStartObject();
            w.WriteString(Tag, "r");
            w.WriteNumber("v", id);
            w.WriteEndObject();
            return;
        }
        ids[n] = ids.Count;
        switch (n)
        {
            case ObjNode o:
                {
                    bool escape = false;
                    foreach (var kv in o.Props)
                    if (kv.Key == Tag)
                    {
                        escape = true;
                        break;
                    }
                    w.WriteStartObject();
                    if (escape)
                    {
                        w.WriteString(Tag, "o");
                        w.WritePropertyName("v");
                        w.WriteStartObject();
                    }
                    foreach (var kv in o.Props)
                    {
                        w.WritePropertyName(kv.Key);
                        WriteNode(w, kv.Value, ids);
                    }
                    if (escape)
                        w.WriteEndObject();
                    w.WriteEndObject();
                    return;
                }
            case ArrNode a:
                w.WriteStartArray();
                foreach (var x in a.Items)
                    WriteNode(w, x, ids);
                w.WriteEndArray();
                return;
            case MapNode m:
                w.WriteStartObject();
                w.WriteString(Tag, "m");
                w.WritePropertyName("v");
                w.WriteStartArray();
                foreach (var (k, v) in m.Entries)
                {
                    w.WriteStartArray();
                    WriteNode(w, k, ids);
                    WriteNode(w, v, ids);
                    w.WriteEndArray();
                }
                w.WriteEndArray();
                w.WriteEndObject();
                return;
            case SetNode s2:
                w.WriteStartObject();
                w.WriteString(Tag, "s");
                w.WritePropertyName("v");
                w.WriteStartArray();
                foreach (var x in s2.Items)
                    WriteNode(w, x, ids);
                w.WriteEndArray();
                w.WriteEndObject();
                return;
            case DateNode dn:
                w.WriteStartObject();
                w.WriteString(Tag, "d");
                if (double.IsNaN(dn.Ms))
                    w.WriteString("v", "NaN");
                else
                    w.WriteNumber("v", dn.Ms);
                w.WriteEndObject();
                return;
            case TypedNode tn:
                w.WriteStartObject();
                w.WriteString(Tag, "t");
                w.WriteString("c", tn.Kind);
                w.WriteBase64String("v", tn.Bytes);
                w.WriteEndObject();
                return;
            case BytesNode bn:
                w.WriteStartObject();
                w.WriteString(Tag, "b");
                w.WriteBase64String("v", bn.Bytes);
                w.WriteEndObject();
                return;
            case RegExpNode rn:
                w.WriteStartObject();
                w.WriteString(Tag, "x");
                w.WriteString("s", rn.Source);
                w.WriteString("f", rn.Flags);
                w.WriteEndObject();
                return;
            case ErrorNode en:
                w.WriteStartObject();
                w.WriteString(Tag, "e");
                w.WriteString("name", en.Name);
                w.WriteString("message", en.Message);
                w.WriteEndObject();
                return;
        }
        throw CloneError(n.GetType().Name + " could not be cloned.");
    }

    // ── JSON → JS values ──────────────────────────────────────────────────────────────────────

    /// <summary>Deserialise into fresh JS values (a new object graph on every call).</summary>
    internal static object? Read(byte[] json)
    {
        var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 4096 });
        return ReadElement(doc.RootElement, new List<object>());
    }

    internal static object? ReadElement(JsonElement e, List<object> refs)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Null:
                return JsNull.Value;
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            case JsonValueKind.Number:
                return e.GetDouble();
            case JsonValueKind.String:
                return e.GetString();
            case JsonValueKind.Array:
                {
                    var a = new JsArray<object?>(e.GetArrayLength());
                    refs.Add(a);
                    foreach (var x in e.EnumerateArray())
                        a.push(ReadElement(x, refs));
                    return a;
                }
            case JsonValueKind.Object:
                {
                    if (e.TryGetProperty(Tag, out var tag))
                    {
                        string k = tag.GetString() ?? "";
                        switch (k)
                        {
                            case "u":
                                return null;
                            case "n":
                                return e.GetProperty("v").GetString() switch
                                {
                                    "NaN" => double.NaN,
                                    "Infinity" => double.PositiveInfinity,
                                    "-Infinity" => double.NegativeInfinity,
                                    _ => -0.0
                                };
                            case "r":
                                return refs[e.GetProperty("v").GetInt32()];
                            case "o":
                                {
                                    var o = new BdvEngine.Js.JsObject();
                                    refs.Add(o);
                                    foreach (var p in e.GetProperty("v").EnumerateObject())
                                        o.set(p.Name, ReadElement(p.Value, refs));
                                    return o;
                                }
                            case "m":
                                {
                                    var m = new JsMap<object, object?>();
                                    refs.Add(m);
                                    foreach (var pair in e.GetProperty("v").EnumerateArray())
                                    {
                                        var kk = ReadElement(pair[0], refs) ?? Undefined.Value;
                                        m.set(kk, ReadElement(pair[1], refs));
                                    }
                                    return m;
                                }
                            case "s":
                                {
                                    var s = new JsSet<object>();
                                    refs.Add(s);
                                    foreach (var x in e.GetProperty("v").EnumerateArray())
                                        s.add(ReadElement(x, refs) ?? Undefined.Value);
                                    return s;
                                }
                            case "d":
                                {
                                    var v = e.GetProperty("v");
                                    var d = new JsDate(v.ValueKind == JsonValueKind.String ? double.NaN : v.GetDouble());
                                    refs.Add(d);
                                    return d;
                                }
                            case "t":
                                {
                                    var t = MakeTyped(e.GetProperty("c").GetString()!, e.GetProperty("v").GetBytesFromBase64());
                                    refs.Add(t);
                                    return t;
                                }
                            case "b":
                                {
                                    var b = e.GetProperty("v").GetBytesFromBase64();
                                    refs.Add(b);
                                    return b;
                                }
                            case "x":
                                {
                                    var r = new JsRegExp(e.GetProperty("s").GetString()!, e.GetProperty("f").GetString()!);
                                    refs.Add(r);
                                    return r;
                                }
                            case "e":
                                {
                                    string name = e.GetProperty("name").GetString() ?? "Error", msg = e.GetProperty("message").GetString() ?? "";
                                    JsError err = name switch
                                    {
                                        "TypeError" => new JsError.TypeError(msg),
                                        "RangeError" => new JsError.RangeError(msg),
                                        "SyntaxError" => new JsError.SyntaxError(msg),
                                        "ReferenceError" => new JsError.ReferenceError(msg),
                                        "EvalError" => new JsError.EvalError(msg),
                                        "URIError" => new JsError.URIError(msg),
                                        _ => new JsError(msg) { name = name },
                                    };
                                    refs.Add(err);
                                    return err;
                                }
                        }
                    }
                    var obj = new BdvEngine.Js.JsObject();
                    refs.Add(obj);
                    foreach (var p in e.EnumerateObject())
                        obj.set(p.Name, ReadElement(p.Value, refs));
                    return obj;
                }
        }
        return null;
    }

    /// <summary><c>structuredClone(value)</c> through the serialised form: a deep copy with plain objects, as the browser
    /// returns it (unlike <c>JsObj.StructuredClone</c>, which keeps tsnet's generated classes).</summary>
    public static object? Clone(object? value) => Read(Write(ToTree(value)));
}
