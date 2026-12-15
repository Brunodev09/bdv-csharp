using System.Buffers;
using System.Collections;
using System.Numerics;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace BdvEngine.Dev;

/// <summary>
/// How the console shows a value as JSON: depth- and size-limited, cycle-safe, engine types readable.
/// <list type="bullet">
/// <item>numbers, strings, bools; enums by name; NaN / ±Infinity as strings; dates, times, GUIDs as strings;</item>
/// <item><c>Vector2/3/4</c>, <c>Quaternion</c> → <c>{"x":…}</c>; <c>Matrix4x4</c> → four rows; <see cref="Color"/> → <c>{"r","g","b","a"}</c>;</item>
/// <item>scene nodes (<see cref="SimObject"/>) → path, name, id, transform, components, children; components → their fields with
/// the owner as a path;</item>
/// <item>lists, arrays, sets → arrays (first <c>items</c>, then <c>{"$more": n}</c>); dictionaries → objects;</item>
/// <item>other objects → <c>{"$type": "Player", …public fields and properties}</c> (private ones too with <c>privates</c>); an
/// object already on the path → <c>{"$cycle": "$.a.b"}</c>; past the depth → <c>{"$type": "…", "$depth": true}</c>; a getter that
/// throws → <c>"[threw InvalidOperationException]"</c>.</item>
/// </list>
/// A game can register its own projection: <c>EvalJson.View&lt;Inventory&gt;(inv =&gt; inv.Items.Select(i =&gt; i.Name))</c>.
/// </summary>
public static class EvalJson
{
    public sealed class Options
    {
        public int Depth = 4;
        public int MaxItems = 100;
        public int MaxMembers = 80;
        public int MaxString = 20_000;
        public bool Privates;
    }

    private static readonly Dictionary<Type, Func<object, object?>> s_views = new();

    /// <summary>Show values of type <typeparamref name="T"/> (and its subclasses) as what <paramref name="view"/> returns.</summary>
    public static void View<T>(Func<T, object?> view)
    {
        lock (s_views)
            s_views[typeof(T)] = o => view((T)o);
    }

    /// <summary>The value as JSON text.</summary>
    public static string Serialize(object? value, int depth = 4, int maxItems = 100, bool privates = false)
    {
        var buf = new ArrayBufferWriter<byte>(256);
        using (var w = new Utf8JsonWriter(buf, new JsonWriterOptions { Indented = false, SkipValidation = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            Write(w, value, new Options { Depth = depth, MaxItems = maxItems, Privates = privates });
        return Encoding.UTF8.GetString(buf.WrittenSpan);
    }

    internal static void Write(Utf8JsonWriter w, object? value, Options o) => new Walker(w, o).Value(value, 0, "$");

    private sealed class Walker
    {
        private readonly Utf8JsonWriter _w;
        private readonly Options _o;
        private readonly List<object> _path = new();
        private readonly List<string> _paths = new();
        public Walker(Utf8JsonWriter w, Options o)
        {
            _w = w;
            _o = o;
        }

        public void Value(object? v, int depth, string at)
        {
            switch (v)
            {
                case null:
                    _w.WriteNullValue();
                    return;
                case string s:
                    _w.WriteStringValue(s.Length > _o.MaxString ? s[.._o.MaxString] + $"… (+{s.Length - _o.MaxString} chars)" : s);
                    return;
                case bool b:
                    _w.WriteBooleanValue(b);
                    return;
                case char c:
                    _w.WriteStringValue(c.ToString());
                    return;
                case int i:
                    _w.WriteNumberValue(i);
                    return;
                case long l:
                    _w.WriteNumberValue(l);
                    return;
                case short sh:
                    _w.WriteNumberValue(sh);
                    return;
                case byte by:
                    _w.WriteNumberValue(by);
                    return;
                case sbyte sb:
                    _w.WriteNumberValue(sb);
                    return;
                case ushort us:
                    _w.WriteNumberValue(us);
                    return;
                case uint ui:
                    _w.WriteNumberValue(ui);
                    return;
                case ulong ul:
                    _w.WriteNumberValue(ul);
                    return;
                case float f:
                    Num(f);
                    return;
                case double d:
                    Num(d);
                    return;
                case Half h:
                    Num((double)h);
                    return;
                case decimal m:
                    _w.WriteNumberValue(m);
                    return;
                case nint ni:
                    _w.WriteNumberValue((long)ni);
                    return;
                case nuint nu:
                    _w.WriteNumberValue((ulong)nu);
                    return;
                case Enum e:
                    _w.WriteStringValue(e.ToString());
                    return;
                case DateTime dt:
                    _w.WriteStringValue(dt.ToString("o"));
                    return;
                case DateTimeOffset dto:
                    _w.WriteStringValue(dto.ToString("o"));
                    return;
                case TimeSpan ts:
                    _w.WriteStringValue(ts.ToString("c"));
                    return;
                case Guid g:
                    _w.WriteStringValue(g.ToString());
                    return;
                case Type t:
                    _w.WriteStringValue("typeof(" + EvalTypeNames.Display(t) + ")");
                    return;
                case Delegate del:
                    _w.WriteStringValue($"{EvalTypeNames.Display(del.GetType())} → {del.Method.DeclaringType?.Name}.{del.Method.Name}");
                    return;
                case Vector2 v2:
                    _w.WriteStartObject();
                    N("x", v2.X);
                    N("y", v2.Y);
                    _w.WriteEndObject();
                    return;
                case Vector3 v3:
                    _w.WriteStartObject();
                    N("x", v3.X);
                    N("y", v3.Y);
                    N("z", v3.Z);
                    _w.WriteEndObject();
                    return;
                case Vector4 v4:
                    _w.WriteStartObject();
                    N("x", v4.X);
                    N("y", v4.Y);
                    N("z", v4.Z);
                    N("w", v4.W);
                    _w.WriteEndObject();
                    return;
                case Quaternion q:
                    _w.WriteStartObject();
                    N("x", q.X);
                    N("y", q.Y);
                    N("z", q.Z);
                    N("w", q.W);
                    _w.WriteEndObject();
                    return;
                case Plane pl:
                    _w.WriteStartObject();
                    _w.WritePropertyName("normal");
                    Value(pl.Normal, depth, at);
                    N("d", pl.D);
                    _w.WriteEndObject();
                    return;
                case Matrix4x4 mx:
                    _w.WriteStartArray();
                    Row(mx.M11, mx.M12, mx.M13, mx.M14);
                    Row(mx.M21, mx.M22, mx.M23, mx.M24);
                    Row(mx.M31, mx.M32, mx.M33, mx.M34);
                    Row(mx.M41, mx.M42, mx.M43, mx.M44);
                    _w.WriteEndArray();
                    return;
                case Color col:
                    _w.WriteStartObject();
                    _w.WriteNumber("r", col.R);
                    _w.WriteNumber("g", col.G);
                    _w.WriteNumber("b", col.B);
                    _w.WriteNumber("a", col.A);
                    _w.WriteEndObject();
                    return;
                case EvalDynamic dyn:
                    Value(dyn.Target, depth, at);
                    return;
                case System.Text.Json.Nodes.JsonNode jn:
                    jn.WriteTo(_w);
                    return;
                case JsonElement je:
                    je.WriteTo(_w);
                    return;
            }
            var type = v.GetType();
            if (View(type) is { } view)
            {
                object? projected;
                try
                {
                    projected = view(v);
                }
                catch (Exception e) { _w.WriteStringValue($"[view threw {e.GetType().Name}: {e.Message}]"); return; }
                if (!ReferenceEquals(projected, v))
                {
                    Value(projected, depth, at);
                    return;
                }
            }
            if (v is Task task)
            {
                TaskValue(task, depth, at);
                return;
            }
            if (v is IntPtr ip)
            {
                _w.WriteNumberValue((long)ip);
                return;
            }
            if (type.IsPointer)
            {
                _w.WriteStringValue("pointer");
                return;
            }

            // a reference already on the path: a cycle
            if (!type.IsValueType)
            {
                for (int k = 0; k < _path.Count; k++)
                    if (ReferenceEquals(_path[k], v))
                    {
                        _w.WriteStartObject();
                        _w.WriteString("$cycle", _paths[k]);
                        _w.WriteEndObject();
                        return;
                    }
            }
            if (depth >= _o.Depth)
            {
                _w.WriteStartObject();
                _w.WriteString("$type", EvalTypeNames.Display(type));
                if (v is ICollection col0)
                    _w.WriteNumber("$count", col0.Count);
                else if (v is SimObject so0)
                    _w.WriteString("$node", Editor.NodePaths.PathOf(so0));
                _w.WriteBoolean("$depth", true);
                _w.WriteEndObject();
                return;
            }
            if (!type.IsValueType)
            {
                _path.Add(v);
                _paths.Add(at);
            }
            try
            {
                if (v is SimObject node)
                    Node(node, depth, at);
                else if (v is IDictionary dict)
                    Dict(dict, depth, at);
                else if (v is IEnumerable en)
                    Seq(en, depth, at);
                else
                    Members(v, type, depth, at);
            }
            finally { if (!type.IsValueType) { _path.RemoveAt(_path.Count - 1); _paths.RemoveAt(_paths.Count - 1); } }
        }

        private void Num(double d)
        {
            if (double.IsFinite(d))
                _w.WriteNumberValue(d);
            else
                _w.WriteStringValue(double.IsNaN(d) ? "NaN" : d > 0 ? "Infinity" : "-Infinity");
        }
        private void Num(float f)
        {
            if (float.IsFinite(f))
                _w.WriteNumberValue(f);
            else
                _w.WriteStringValue(float.IsNaN(f) ? "NaN" : f > 0 ? "Infinity" : "-Infinity");
        }
        private void N(string name, float f)
        {
            _w.WritePropertyName(name);
            Num(f);
        }
        private void Row(float a, float b, float c, float d)
        {
            _w.WriteStartArray();
            Num(a);
            Num(b);
            Num(c);
            Num(d);
            _w.WriteEndArray();
        }

        private static Func<object, object?>? View(Type t)
        {
            lock (s_views)
            {
                if (s_views.Count == 0)
                    return null;
                for (var b = t; b != null; b = b.BaseType)
                if (s_views.TryGetValue(b, out var f))
                    return f;
                foreach (var i in t.GetInterfaces())
                if (s_views.TryGetValue(i, out var f))
                    return f;
            }
            return null;
        }

        private void TaskValue(Task t, int depth, string at)
        {
            _w.WriteStartObject();
            _w.WriteString("$task", t.Status.ToString());
            if (t.IsCompletedSuccessfully && t.GetType().IsGenericType && t.GetType().GetProperty("Result") is { } rp)
            {
                var r = rp.GetValue(t);
                if (r?.GetType().FullName != "System.Threading.Tasks.VoidTaskResult")
                {
                    _w.WritePropertyName("result");
                    Value(r, depth + 1, at + ".result");
                }
            }
            if (t.IsFaulted)
                _w.WriteString("error", t.Exception?.GetBaseException().Message);
            _w.WriteEndObject();
        }

        private void Node(SimObject n, int depth, string at)
        {
            _w.WriteStartObject();
            _w.WriteString("$node", Editor.NodePaths.PathOf(n));
            _w.WriteString("name", n.Name);
            _w.WriteNumber("id", n.Id);
            _w.WriteBoolean("visible", n.Visible);
            _w.WritePropertyName("position");
            Value(n.Transform.Position, depth + 1, at);
            if (n.Transform.UseOrientation)
            {
                _w.WritePropertyName("orientation");
                Value(n.Transform.Orientation, depth + 1, at);
            }
            else
            {
                _w.WritePropertyName("rotation");
                Value(n.Transform.Rotation, depth + 1, at);
            }
            _w.WritePropertyName("scale");
            Value(n.Transform.Scale, depth + 1, at);
            _w.WritePropertyName("worldPosition");
            Value(n.WorldMatrix.Translation, depth + 1, at);
            _w.WriteStartArray("components");
            int k = 0;
            foreach (var c in n.Components)
            {
                if (k++ >= _o.MaxItems)
                    break;
                if (depth + 1 < _o.Depth - 1)
                    Value(c, depth + 2, at + ".components[" + (k - 1) + "]");
                else
                    _w.WriteStringValue(EvalTypeNames.Display(c.GetType()));
            }
            _w.WriteEndArray();
            _w.WriteNumber("childCount", n.Children.Count);
            if (n.Children.Count > 0)
            {
                _w.WriteStartArray("children");
                int i = 0;
                foreach (var ch in n.Children)
                {
                    if (i >= Math.Min(_o.MaxItems, 50))
                    {
                        _w.WriteStartObject();
                        _w.WriteNumber("$more", n.Children.Count - i);
                        _w.WriteEndObject();
                        break;
                    }
                    if (depth + 1 < _o.Depth - 1)
                        Value(ch, depth + 1, at + ".children[" + i + "]");
                    else
                        _w.WriteStringValue(Editor.NodePaths.Segment(ch));
                    i++;
                }
                _w.WriteEndArray();
            }
            _w.WriteEndObject();
        }

        private void Dict(IDictionary d, int depth, string at)
        {
            _w.WriteStartObject();
            int i = 0;
            foreach (DictionaryEntry e in d)
            {
                if (i >= _o.MaxItems)
                {
                    _w.WriteNumber("$more", d.Count - i);
                    break;
                }
                string key = e.Key?.ToString() ?? "null";
                _w.WritePropertyName(key);
                Value(e.Value, depth + 1, at + "[" + key + "]");
                i++;
            }
            _w.WriteEndObject();
        }

        private void Seq(IEnumerable en, int depth, string at)
        {
            _w.WriteStartArray();
            int i = 0;
            var it = en.GetEnumerator();
            try
            {
                while (true)
                {
                    bool more;
                    try
                    {
                        more = it.MoveNext();
                    }
                    catch (Exception e) { _w.WriteStringValue($"[enumeration threw {e.GetType().Name}: {e.Message}]"); break; }
                    if (!more)
                        break;
                    if (i >= _o.MaxItems)
                    {
                        _w.WriteStartObject();
                        if (en is ICollection c)
                            _w.WriteNumber("$more", c.Count - i);
                        else
                            _w.WriteString("$more", "…");
                        _w.WriteEndObject();
                        break;
                    }
                    Value(it.Current, depth + 1, at + "[" + i + "]");
                    i++;
                }
            }
            finally { (it as IDisposable)?.Dispose(); }
            _w.WriteEndArray();
        }

        private void Members(object v, Type type, int depth, string at)
        {
            _w.WriteStartObject();
            if (!type.Name.Contains("AnonymousType", StringComparison.Ordinal))
                _w.WriteString("$type", EvalTypeNames.Display(type));
            var flags = BindingFlags.Instance | BindingFlags.Public | (_o.Privates ? BindingFlags.NonPublic : 0);
            int n = 0;
            var seen = new HashSet<string>(StringComparer.Ordinal) { "$type" };
            foreach (var m in MembersOf(type, flags))
            {
                if (n >= _o.MaxMembers)
                {
                    _w.WriteBoolean("$truncated", true);
                    break;
                }
                if (!seen.Add(m.Name))
                    continue;
                object? mv;
                try
                {
                    mv = m switch
                    {
                        FieldInfo f => f.GetValue(v),
                        PropertyInfo p => p.GetValue(v),
                        _ => null
                    };
                }
                catch (Exception e)
                {
                    _w.WriteString(m.Name, $"[threw {(e is TargetInvocationException { InnerException: { } ie } ? ie.GetType().Name : e.GetType().Name)}]");
                    n++;
                    continue;
                }
                _w.WritePropertyName(m.Name);
                // a component's owner is a node: its path, not the whole node again
                if (mv is SimObject owner && v is IComponent)
                    _w.WriteStringValue(Editor.NodePaths.PathOf(owner));
                else
                    Value(mv, depth + 1, at + "." + m.Name);
                n++;
            }
            _w.WriteEndObject();
        }

        private static readonly Dictionary<(Type, BindingFlags), MemberInfo[]> s_members = new();

        private static MemberInfo[] MembersOf(Type t, BindingFlags flags)
        {
            lock (s_members)
            {
                if (s_members.TryGetValue((t, flags), out var ms))
                    return ms;
                var list = new List<MemberInfo>();
                for (var b = t; b != null && b != typeof(object) && b != typeof(ValueType); b = b.BaseType)
                {
                    foreach (var f in b.GetFields(flags | BindingFlags.DeclaredOnly))
                        if (!f.Name.Contains('<') && !f.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false)
                            && !f.IsDefined(typeof(System.Text.Json.Serialization.JsonIgnoreAttribute), false))
                            list.Add(f);
                    foreach (var p in b.GetProperties(flags | BindingFlags.DeclaredOnly))
                        if (p.GetIndexParameters().Length == 0 && p.GetMethod != null && (p.GetMethod.IsPublic || (flags & BindingFlags.NonPublic) != 0)
                            && !p.IsDefined(typeof(System.Text.Json.Serialization.JsonIgnoreAttribute), false) && !p.PropertyType.IsByRefLike && !p.PropertyType.IsPointer)
                            list.Add(p);
                }
                ms = list.ToArray();
                s_members[(t, flags)] = ms;
                return ms;
            }
        }
    }
}
