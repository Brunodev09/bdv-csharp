using System.Collections;
using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;

namespace BdvEngine.Editor;

/// <summary>
/// Addressing a value under a node by text, for <c>/editor/set</c> and <c>/editor/get</c>:
/// <code>
/// Transform.Position            Transform.Position.Y          Visible          Name
/// LightComponent.Intensity      MeshComponent.Material.Color  material.Roughness   (first mesh's material)
/// Animator.Speed                RotationBehavior.Rotation     components[2].Range  behaviors[0].Speed
/// MyScript#1.Speed              (second MyScript on the node)  link.Health / owner.Name   (linked / owning object)
/// Tags[3]   Stats["hp"]         (list index / dictionary key)
/// </code>
/// Names are case-insensitive. Values parse from text: numbers, true/false, enum names, <c>x,y,z</c> vectors,
/// <c>#RRGGBB[AA]</c> or <c>r,g,b[,a]</c> colours, quaternions as three.js XYZ degrees, node paths, material names.
/// </summary>
public static class MemberPath
{
    public sealed class Accessor
    {
        public required Func<object?> Get;
        public Action<object?>? Set;
        public required Type Type;
        public required string Label;
        public object? Key;
    }

    public static Accessor Resolve(EditorShell? s, SimObject node, string path)
    {
        var segs = Split(path);
        if (segs.Count == 0)
            throw new ArgumentException("empty member path");
        Accessor cur = First(s, node, segs[0]);
        for (int i = 1; i < segs.Count; i++)
            cur = Step(cur, segs[i]);
        return cur;
    }

    private static List<string> Split(string path)
    {
        var list = new List<string>();
        var sb = new System.Text.StringBuilder();
        bool inQuote = false;
        foreach (var c in path)
        {
            if (c == '"')
                inQuote = !inQuote;
            if (!inQuote && c == '.')
            {
                if (sb.Length > 0)
                    list.Add(sb.ToString());
                sb.Clear();
                continue;
            }
            if (!inQuote && c == '[' && sb.Length > 0)
            {
                list.Add(sb.ToString());
                sb.Clear();
            }
            sb.Append(c);
        }
        if (sb.Length > 0)
            list.Add(sb.ToString());
        return list;
    }

    private static Accessor Obj(object o, string label) => new() { Get = () => o, Type = o.GetType(), Label = label };

    /// <summary>[editor-save] The model used without an editor (saved overrides applied in a plain run): behaviours and
    /// components, as the reflection model lists them.</summary>
    private static readonly ReflectionEditorModel RuntimeModel = new();
    private static IEditorModel ModelOf(EditorShell? s) => s?.Model ?? RuntimeModel;

    private static Accessor First(EditorShell? s, SimObject node, string seg)
    {
        string name = seg;
        int k = 0;
        int hash = seg.LastIndexOf('#');
        if (hash > 0 && int.TryParse(seg[(hash + 1)..], out var kk))
        {
            k = kk;
            name = seg[..hash];
        }
        var lower = name.ToLowerInvariant();
        if (lower.StartsWith("components[") || lower.StartsWith("behaviors[") || lower.StartsWith("scripts["))
        {
            int idx = int.Parse(name[(name.IndexOf('[') + 1)..name.IndexOf(']')]);
            IList<object> list = lower.StartsWith("components") ? node.Components.Cast<object>().ToList()
                               : lower.StartsWith("behaviors") ? node.Behaviors.Cast<object>().ToList()
                               : ModelOf(s).Scripts(node).Select(x => x.Instance).ToList();
            return Obj(list[idx], name);
        }
        if (lower is "world" or "env" or "environment")
        {
            var world = s?.World ?? throw new ArgumentException($"'{seg}' needs the editor");
            return lower == "world" ? Obj(world, "world") : Obj(world.Environment, "environment");
        }   // env.Fog.Density, world.Camera.FieldOfView
        if (lower == "material")
        {
            foreach (var c in node.Components)
            {
                var m = c switch
                {
                    MeshComponent mc => mc.Material,
                    SkinnedMeshComponent sm => sm.Material,
                    InstancedMeshComponent im => im.Material,
                    BillboardComponent b => b.Material,
                    _ => null
                };
                if (m != null)
                    return Obj(m, "material");
            }
            throw new ArgumentException($"{node.Name} has no mesh material");
        }
        if (lower is "link" or "domain" or "owner")
        {
            if (s == null)   // [editor-save] no editor: the node's linked objects only (Inspectables.Link / EditorLinks)
                return Obj(ModelOf(s).Links(node).Select(x => x.Value).FirstOrDefault() ?? throw new ArgumentException($"no {lower} object for {node.Name}"), lower);
            object? o = lower == "owner" ? s.Refs.OwnersOf(node).Select(x => x.Holder).FirstOrDefault() : s.Model.Links(node).Select(x => x.Value).FirstOrDefault();
            if (o == null && lower != "owner")
            {
                if (!s.Refs.Built)
                    s.Refs.Build(s);
                o = s.Refs.OwnersOf(node).Select(x => x.Holder).FirstOrDefault();
            }
            return Obj(o ?? throw new ArgumentException($"no {lower} object for {node.Name}"), lower);
        }
        // a member of the node itself
        var nm = MemberCache.For(typeof(SimObject)).FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
        if (nm != null)
            return Member(Obj(node, node.Name), nm);
        // a script / component by type name
        int seen = 0;
        foreach (var sc in ModelOf(s).Scripts(node))
        {
            var t = sc.Instance.GetType();
            if (string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase) || (sc.Instance is IComponent ic && string.Equals(ic.Name, name, StringComparison.OrdinalIgnoreCase))
                || (sc.Instance is IBehavior ib && string.Equals(ib.Name, name, StringComparison.OrdinalIgnoreCase)))
                if (seen++ == k)
                    return Obj(sc.Instance, t.Name);
        }
        throw new ArgumentException($"'{seg}' is not a member, component or script of {node.Name} (scripts: {string.Join(", ", ModelOf(s).Scripts(node).Select(x => x.Instance.GetType().Name))})");
    }

    private static Accessor Member(Accessor parent, MemberDesc m)
    {
        var a = new Accessor
        {
            Label = $"{parent.Label}.{m.Name}",
            Type = m.Type,
            Get = () => m.Get(parent.Get()),
            Key = (parent.Get(), m.Name),
        };
        if (m.CanWrite)
        {
            if (parent.Type.IsValueType)
            {
                if (parent.Set != null)
                    a.Set = v => { var box = parent.Get(); m.Set(box, v); parent.Set(box); };
            }
            else
                a.Set = v => m.Set(parent.Get(), v);
        }
        return a;
    }

    private static Accessor Step(Accessor parent, string seg)
    {
        if (seg.StartsWith('['))
        {
            var key = seg[1..^1];
            var container = parent.Get();
            if (ListView.Of(container) is { } list && int.TryParse(key, out var idx))   // arrays, List<T>, a TS script's JsArray<T>
            {
                var et = ListView.ElementTypeOf(list);
                return new Accessor { Label = parent.Label + seg, Type = et, Get = () => list[idx], Set = list.IsReadOnly ? null : v => list[idx] = v, Key = (list, idx) };
            }
            if (container is IDictionary dict)
            {
                var kt = dict.GetType().IsGenericType ? dict.GetType().GetGenericArguments()[0] : typeof(string);
                object k = Parse(key.Trim('"'), kt)!;
                var vt = dict.GetType().IsGenericType ? dict.GetType().GetGenericArguments()[1] : typeof(object);
                return new Accessor { Label = parent.Label + seg, Type = vt, Get = () => dict[k], Set = v => dict[k] = v, Key = (dict, k) };
            }
            throw new ArgumentException($"{parent.Label} is not indexable");
        }
        var val = parent.Get() ?? throw new ArgumentException($"{parent.Label} is null");
        var m = MemberCache.For(val.GetType()).FirstOrDefault(x => string.Equals(x.Name, seg, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"{val.GetType().Name} has no member '{seg}' (has: {string.Join(", ", MemberCache.For(val.GetType()).Take(30).Select(x => x.Name))})");
        var p2 = new Accessor { Label = parent.Label, Type = val.GetType(), Get = parent.Get, Set = parent.Set };
        return Member(p2, m);
    }

    // ── parsing / formatting ──────────────────────────────────────────────

    private static float F(string s) => float.Parse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture);

    private static float[] Floats(string s)
        => s.Trim().Trim('[', ']', '(', ')').Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries).Select(F).ToArray();

    public static object? Parse(string text, Type t, EditorShell? shell = null)
    {
        var u = Nullable.GetUnderlyingType(t);
        if (u != null)
        {
            if (text.Trim() is "null" or "")
                return null;
            t = u;
        }
        text = text.Trim();
        if (t == typeof(string))
            return text.Length >= 2 && text[0] == '"' && text[^1] == '"' ? JsonNode.Parse(text)!.GetValue<string>() : text;
        if (t == typeof(bool))
            return text is "1" || text.Equals("true", StringComparison.OrdinalIgnoreCase) || text.Equals("on", StringComparison.OrdinalIgnoreCase);
        if (t == typeof(float))
            return F(text);
        if (t == typeof(double))
            return double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
        if (t == typeof(int))
            return (int)Math.Round(double.Parse(text, CultureInfo.InvariantCulture));
        if (t.IsPrimitive)
            return Convert.ChangeType(double.Parse(text, CultureInfo.InvariantCulture), t, CultureInfo.InvariantCulture);
        if (t.IsEnum)
            return Enum.Parse(t, text, ignoreCase: true);
        if (t == typeof(Vector2))
        {
            var f = Floats(text);
            return new Vector2(f[0], f.Length > 1 ? f[1] : f[0]);
        }
        if (t == typeof(Vector3))
        {
            var f = Floats(text);
            return f.Length == 1 ? new Vector3(f[0]) : new Vector3(f[0], f[1], f[2]);
        }
        if (t == typeof(Vector4))
        {
            if (text.StartsWith('#'))
            {
                var c = ParseColor(text);
                return new Vector4(c.RFloat, c.GFloat, c.BFloat, c.AFloat);
            }
            var f = Floats(text);
            return new Vector4(f[0], f[1], f[2], f.Length > 3 ? f[3] : 1f);
        }
        if (t == typeof(Quaternion))
        {
            var f = Floats(text);
            return f.Length == 4 ? Quaternion.Normalize(new Quaternion(f[0], f[1], f[2], f[3])) : EulerMath.QuaternionFromThreeXyz(EulerMath.ToRad(new Vector3(f[0], f[1], f[2])));
        }
        if (t == typeof(Color))
            return ParseColor(text);
        if (t == typeof(SimObject) && shell != null)
            return NodePaths.Find(shell.World, text) ?? throw new ArgumentException($"no node at {text}");
        if (typeof(NodeScript).IsAssignableFrom(t) && shell != null)   // a node reference typed with a script class (C# or TS)
        {
            var n = NodePaths.Find(shell.World, text) ?? throw new ArgumentException($"no node at {text}");
            return n.Scripts.FirstOrDefault(t.IsInstanceOfType) ?? throw new ArgumentException($"{n.Name} has no {t.Name} script");
        }
        if (t == typeof(Material) && shell != null)
            return ResourceCatalog.Materials(shell.World).FirstOrDefault(m => m.Name == text) ?? throw new ArgumentException($"no material named {text}");
        // arrays / lists (T[], List<T>, a TS script's JsArray<T>) as JSON: ["a","b"] · [1,2.5]
        if (text.StartsWith('[') && ExportJson.KindOf(t, out _) == ExportKind.Array)
            return ExportJson.Coerce(JsonNode.Parse(text), t);
        // a resource (a TS or C# Resource class, a scene) by its res:// path
        if (ExportJson.KindOf(t, out _) == ExportKind.Resource && text.StartsWith("res://", StringComparison.Ordinal))
            return ExportJson.Coerce(text, t);
        throw new ArgumentException($"can't parse a {t.Name} from text");
    }

    public static Color ParseColor(string text)
    {
        text = text.Trim();
        if (text.StartsWith('#'))
        {
            var h = text[1..];
            byte B(int i) => byte.Parse(h.Substring(i, 2), NumberStyles.HexNumber);
            return new Color(B(0), B(2), B(4), h.Length >= 8 ? B(6) : (byte)255);
        }
        var f = Floats(text);
        bool unit = f.All(x => x <= 1f);
        byte C(float x) => (byte)Math.Clamp(MathF.Round(unit ? x * 255 : x), 0, 255);
        return new Color(C(f[0]), C(f[1]), C(f[2]), f.Length > 3 ? C(f[3]) : (byte)255);
    }

    public static JsonNode? ToJson(object? v, int depth = 0)
    {
        switch (v)
        {
            case null:
                return null;
            case bool b:
                return b;
            case float f:
                return float.IsFinite(f) ? Math.Round(f, 5) : f.ToString(CultureInfo.InvariantCulture);
            case double d:
                return double.IsFinite(d) ? Math.Round(d, 6) : d.ToString(CultureInfo.InvariantCulture);
            case int i:
                return i;
            case long l:
                return l;
            case string s:
                return s;
            case Enum e:
                return e.ToString();
            case Vector2 v2:
                return new JsonArray(R(v2.X), R(v2.Y));
            case Vector3 v3:
                return new JsonArray(R(v3.X), R(v3.Y), R(v3.Z));
            case Vector4 v4:
                return new JsonArray(R(v4.X), R(v4.Y), R(v4.Z), R(v4.W));
            case Quaternion q:
                {
                    var e = EulerMath.ToDeg(EulerMath.ThreeXyzNice(q));
                    return new JsonObject { ["quat"] = new JsonArray(R(q.X), R(q.Y), R(q.Z), R(q.W)), ["threeXyzDeg"] = new JsonArray(R(e.X), R(e.Y), R(e.Z)) };
                }
            case Color c:
                return $"#{c.R:X2}{c.G:X2}{c.B:X2}{c.A:X2}";
            case SimObject n:
                return new JsonObject { ["node"] = NodePaths.PathOf(n) };
            case Material m:
                return new JsonObject { ["material"] = m.Name };
            case Texture t:
                return new JsonObject { ["texture"] = t.Name, ["size"] = $"{t.Width}x{t.Height}" };
            case Mesh me:
                return new JsonObject { ["mesh"] = me.Source ?? "code", ["verts"] = me.VertexCount, ["tris"] = me.IndexCount > 0 ? me.IndexCount / 3 : me.VertexCount / 3 };
            case Delegate del:
                return $"delegate {CreationSites.PrettyMethod(del.Method)}";
            case ICollection col when depth < 1:
                {
                    var arr = new JsonArray();
                    int n = 0;
                    foreach (var item in col)
                    {
                        if (n++ >= 20)
                        {
                            arr.Add("…");
                            break;
                        }
                        arr.Add(ToJson(item, depth + 1));
                    }
                    return new JsonObject { ["count"] = col.Count, ["items"] = arr };
                }
            case ICollection col2:
                return new JsonObject { ["count"] = col2.Count };
            case IEnumerable when ListView.Of(v) is { } gl:   // IList<T> only: a TS script's JsArray<T>
                {
                    if (depth >= 1)
                        return new JsonObject { ["count"] = gl.Count };
                    var arr = new JsonArray();
                    for (int i = 0; i < gl.Count; i++)
                    {
                        if (i >= 20)
                        {
                            arr.Add("…");
                            break;
                        }
                        arr.Add(ToJson(gl[i], depth + 1));
                    }
                    return new JsonObject { ["count"] = gl.Count, ["items"] = arr };
                }
        }
        if (v.GetType().IsPrimitive)
            return Convert.ToDouble(v, CultureInfo.InvariantCulture);
        return new JsonObject { ["type"] = v.GetType().Name, ["text"] = ObjectInspector.Trunc(ObjectInspector.SafeToString(v) ?? "", 160) };

        static double R(float x) => float.IsFinite(x) ? Math.Round(x, 5) : 0;
    }

    /// <summary>The plain members of an object as a JSON object (values one level deep).</summary>
    public static JsonObject Members(EditorShell s, object o, int max = 80)
    {
        var j = new JsonObject();
        int n = 0;
        foreach (var m in s.Model.Members(o.GetType()))
        {
            if (!m.IsPlain)
                continue;
            if (n++ >= max)
                break;
            try
            {
                j[m.Name] = ToJson(m.Get(o));
            }
            catch (Exception e) { j[m.Name] = $"(threw {e.GetType().Name})"; }
        }
        return j;
    }
}
