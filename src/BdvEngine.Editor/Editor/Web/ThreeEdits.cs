using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using T3 = BdvEngine.Three;

namespace BdvEngine.Editor;

/// <summary>A three colour's own (working, linear) components — a snapshot that round-trips exactly.</summary>
internal readonly record struct ThreeColor(double R, double G, double B)
{
    public static ThreeColor Of(T3.Color c) => new(c.r, c.g, c.b);
    public void ApplyTo(T3.Color c)
    {
        c.r = R;
        c.g = G;
        c.b = B;
    }
    /// <summary>As display (sRGB) hex, how CSS and three's <c>color.set('#…')</c> spell it.</summary>
    public string Hex
    {
        get
        {
            int C(double v) => (int)Math.Round(Math.Clamp(T3.ColorManagement.LinearToSRGB(Math.Clamp(v, 0, 1)), 0, 1) * 255);
            return $"#{C(R):x2}{C(G):x2}{C(B):x2}";
        }
    }
    /// <summary>The hex spelling gives back these exact components (else code writes setRGB).</summary>
    public bool HexExact
    {
        get
        {
            var c = new T3.Color(Hex);
            return Math.Abs(c.r - R) < 1e-4 && Math.Abs(c.g - G) < 1e-4 && Math.Abs(c.b - B) < 1e-4;
        }
    }
}

/// <summary>
/// Live edits of three.js objects (the bridge's Inspector and <c>/editor/three/set</c>): values by member path, undoable commands,
/// the page's own values kept for Reset, and the TypeScript that would make the same change (edits are never written back to
/// the game's files). Paths: <c>position</c>, <c>position.x</c>, <c>rotation</c> (degrees, the object's Euler order),
/// <c>quaternion</c>, <c>scale</c>, <c>visible</c>, <c>castShadow</c>, <c>renderOrder</c>, <c>layers</c> (the mask),
/// <c>material.color</c> / <c>material[1].roughness</c>, <c>material.uniforms.uTime</c>, <c>intensity</c>, <c>shadow.bias</c>,
/// <c>fov</c>, <c>instance[3].position</c>, <c>count</c>… (any public field or property of the three class by its three name).
/// </summary>
internal sealed class ThreeEdits
{
    private readonly ThreeBridge _b;
    public ThreeEdits(ThreeBridge b) => _b = b;

    // ═════════════════════════════════════════════════════════════════════
    //  the page's own values (Reset)
    // ═════════════════════════════════════════════════════════════════════

    private readonly ConditionalWeakTable<object, Dictionary<string, object?>> _orig = new();

    /// <summary>Remember <paramref name="value"/> as the page's value of <paramref name="path"/> (the first time only).</summary>
    public void NoteOriginal(object root, string path, object? value)
    {
        var d = _orig.GetOrCreateValue(root);
        if (!d.ContainsKey(path))
            d[path] = value;
    }

    public IReadOnlyDictionary<string, object?> Originals(object root) => _orig.TryGetValue(root, out var d) ? d : new Dictionary<string, object?>();

    /// <summary>Put back every value the editor changed on <paramref name="root"/> (one undo step). Returns how many.</summary>
    public int Reset(EditorShell s, object root)
    {
        if (!_orig.TryGetValue(root, out var d) || d.Count == 0)
            return 0;
        var cmds = new List<IEditorCommand>();
        foreach (var (path, orig) in d.ToList())
        {
            if (path == "transform" && root is T3.Object3D o && orig is ThreeXform tx)
                cmds.Add(new ThreeXformCommand(_b, o, -1, ThreeXform.Of(o, -1), tx, "Reset transform"));
            else if (path.StartsWith("instance[", StringComparison.Ordinal) && !path.Contains('.') && root is T3.InstancedMesh im && orig is ThreeXform ix && int.TryParse(path[9..^1], out var i))
                cmds.Add(new ThreeXformCommand(_b, im, i, ThreeXform.Of(im, i), ix, "Reset instance"));
            else
                cmds.Add(new ThreeSetCommand(this, root, path, Get(root, path), orig, "Reset " + path));
        }
        d.Clear();
        s.Undo.Push(new CompositeCommand($"Reset {Describe(root)} to the game's values", cmds));
        return cmds.Count;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  edits
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>Set <paramref name="path"/> now, undoably (HTTP and one-shot widgets). Returns the value before.</summary>
    public object? Set(EditorShell s, object root, string path, object? value)
    {
        var before = Get(root, path);
        NoteOriginal(root, path, before);
        s.Undo.Push(new ThreeSetCommand(this, root, path, before, value, $"Set {path}"));
        return before;
    }

    /// <summary>A widget edited live (the value already applied): record one undo step from <paramref name="before"/>.</summary>
    public void Record(EditorShell s, object root, string path, object? before)
    {
        var after = Get(root, path);
        if (Equal(before, after))
            return;
        NoteOriginal(root, path, before);
        s.Undo.Push(new ThreeSetCommand(this, root, path, before, after, $"Edit {path}"), execute: false);
    }

    /// <summary>Apply a value live (while a widget drags; no undo step yet).</summary>
    public void Apply(object root, string path, object? value)
    {
        Write(root, path, value);
        After(root, path);
    }

    internal void After(object root, string path)
    {
        if (root is T3.Object3D o)
        {
            if (path is "position" or "rotation" or "quaternion" or "scale" || path.StartsWith("position.") || path.StartsWith("rotation.") || path.StartsWith("scale."))
                ThreeBridge.Touched(o);
            if (o is T3.Camera c && path is "fov" or "near" or "far" or "zoom" or "left" or "right" or "top" or "bottom" or "aspect")
                c.updateProjectionMatrix();
        }
        // a change of what the program is (blending, side, transparency, defines…): three recompiles on needsUpdate
        var last = path[(path.LastIndexOf('.') + 1)..];
        if (last is "transparent" or "side" or "wireframe" or "flatShading" or "vertexColors" or "alphaTest" or "fog" or "toneMapped" or "depthTest" or "depthWrite" or "blending" or "dithering"
            && ResolveParent(root, path) is T3.Material m)
            m.needsUpdate = true;
        _b.RedrawIfPaused();
    }

    public static bool Equal(object? a, object? b)
    {
        if (a is double[] x && b is double[] y)
            return x.Length == y.Length && x.Zip(y).All(t => Math.Abs(t.First - t.Second) < 1e-12);
        return Equals(a, b);
    }

    // ═════════════════════════════════════════════════════════════════════
    //  paths
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>A value as a plain snapshot: double / int / bool / string / double[] (vectors; rotation in degrees) / ThreeColor.</summary>
    public static object? Get(object root, string path)
    {
        var (owner, member) = Navigate(root, path);
        return Snapshot(owner, member);
    }

    private static object? Snapshot(object owner, string member)
    {
        if (owner is InstanceRef ir)
            return ir.Get(member);
        if (owner is T3.Uniform u && member == "value")
            return SnapshotValue(u.value, false);
        if (owner is T3.Object3D o)
        {
            switch (member)
            {
                case "rotation":
                    return new[] { o.rotation.x * 180 / Math.PI, o.rotation.y * 180 / Math.PI, o.rotation.z * 180 / Math.PI };
                case "layers":
                    return (double)o.layers.mask;
                case "userData":
                    return null;
            }
        }
        if (owner is T3.Euler eu)
            return member switch
            {
                "x" => eu.x * 180 / Math.PI,
                "y" => eu.y * 180 / Math.PI,
                "z" => eu.z * 180 / Math.PI,
                _ => SnapshotValue(ReadMember(owner, member), false)
            };
        return SnapshotValue(ReadMember(owner, member), false);
    }

    private static object? SnapshotValue(object? v, bool degrees) => v switch
    {
        null => null,
        double or bool or string => v,
        int i => (double)i,
        float f => (double)f,
        uint ui => (double)ui,
        long l => (double)l,
        T3.Color c => ThreeColor.Of(c),
        T3.Vector2 v2 => new[] { v2.x, v2.y },
        T3.Vector3 v3 => new[] { v3.x, v3.y, v3.z },
        T3.Vector4 v4 => new[] { v4.x, v4.y, v4.z, v4.w },
        T3.Quaternion q => new[] { q.x, q.y, q.z, q.w },
        T3.Euler e => new[] { e.x * 180 / Math.PI, e.y * 180 / Math.PI, e.z * 180 / Math.PI },
        _ => v,   // references (textures, objects): identity
    };

    private static void Write(object root, string path, object? value)
    {
        var (owner, member) = Navigate(root, path);
        if (owner is InstanceRef ir)
        {
            ir.Set(member, value);
            return;
        }
        if (owner is T3.Uniform u && member == "value")
        {
            u.value = Assign(u.value, value);
            return;
        }
        if (owner is T3.Object3D o)
        {
            switch (member)
            {
                case "rotation" when value is double[] r && r.Length >= 3:
                    o.rotation.set(r[0] * Math.PI / 180, r[1] * Math.PI / 180, r[2] * Math.PI / 180, o.rotation.order);
                    return;
                case "quaternion" when value is double[] q && q.Length >= 4:
                    o.quaternion.set(q[0], q[1], q[2], q[3]);
                    return;
                case "layers" when value is double d:
                    o.layers.mask = (uint)d;
                    return;
            }
        }
        if (owner is T3.Euler eu && value is double dv && member is "x" or "y" or "z")
        {
            double rad = dv * Math.PI / 180;
            if (member == "x")
                eu.x = rad;
            else if (member == "y")
                eu.y = rad;
            else
                eu.z = rad;
            return;
        }
        var (f, p) = Member(owner.GetType(), member);
        var cur = f != null ? f.GetValue(owner) : p?.GetValue(owner);
        var t = f?.FieldType ?? p?.PropertyType ?? throw new ArgumentException($"{owner.GetType().Name} has no member '{member}'");
        // value types the three objects hold by reference (Vector3, Color…): copied into the existing object
        if (cur is T3.Color or T3.Vector2 or T3.Vector3 or T3.Vector4 or T3.Quaternion or T3.Euler)
        {
            Assign(cur, value);
            return;
        }
        var conv = Convert(value, t);
        if (f != null)
        {
            if (f.IsInitOnly)
                throw new ArgumentException($"{member} is read-only");
            f.SetValue(owner, conv);
        }
        else if (p is { CanWrite: true })
            p.SetValue(owner, conv);
        else
            throw new ArgumentException($"{member} is read-only");
    }

    /// <summary>Write a snapshot into an existing three value object (returns it), or convert a plain value.</summary>
    private static object? Assign(object? cur, object? value)
    {
        switch (cur)
        {
            case T3.Color c:
                (value is ThreeColor tc ? tc : ParseColor(value)).ApplyTo(c);
                return c;
            case T3.Vector2 v2 when Vec(value, 2) is { } a:
                v2.set(a[0], a[1]);
                return v2;
            case T3.Vector3 v3 when Vec(value, 3) is { } a:
                v3.set(a[0], a[1], a[2]);
                return v3;
            case T3.Vector4 v4 when Vec(value, 4) is { } a:
                v4.set(a[0], a[1], a[2], a[3]);
                return v4;
            case T3.Quaternion q when Vec(value, 4) is { } a:
                q.set(a[0], a[1], a[2], a[3]);
                return q;
            case T3.Euler e when Vec(value, 3) is { } a:
                e.set(a[0] * Math.PI / 180, a[1] * Math.PI / 180, a[2] * Math.PI / 180, e.order);
                return e;
            case double:
                return Num(value);
            case int:
                return (int)Num(value);
            case float:
                return (float)Num(value);
            case bool:
                return Bool(value);
            default:
                return value is string s && cur is not string ? (object?)ParseLoose(s) : value;
        }
    }

    private static object? Convert(object? v, Type t)
    {
        var u = Nullable.GetUnderlyingType(t) ?? t;
        if (v == null)
            return null;
        if (u == typeof(double))
            return Num(v);
        if (u == typeof(float))
            return (float)Num(v);
        if (u == typeof(int))
            return (int)Math.Round(Num(v));
        if (u == typeof(uint))
            return (uint)Math.Round(Num(v));
        if (u == typeof(long))
            return (long)Math.Round(Num(v));
        if (u == typeof(bool))
            return Bool(v);
        if (u == typeof(string))
            return v as string ?? System.Convert.ToString(v, CultureInfo.InvariantCulture);
        if (u.IsInstanceOfType(v))
            return v;
        throw new ArgumentException($"can't set a {u.Name} from {v}");
    }

    private static double Num(object? v) => v switch
    {
        double d => d,
        int i => i,
        float f => f,
        long l => l,
        uint ui => ui,
        bool b => b ? 1 : 0,
        string s => double.Parse(s.Trim(), CultureInfo.InvariantCulture),
        double[] { Length: > 0 } a => a[0],
        _ => throw new ArgumentException($"not a number: {v}"),
    };

    private static bool Bool(object? v) => v switch
    {
        bool b => b,
        double d => d != 0,
        int i => i != 0,
        string s => s.Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on",
        _ => throw new ArgumentException($"not a boolean: {v}"),
    };

    private static double[]? Vec(object? v, int n)
    {
        if (v is double[] a && a.Length >= n)
            return a;
        if (v is string s)
        {
            var parts = s.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= n)
                return parts.Take(n).Select(p => double.Parse(p, CultureInfo.InvariantCulture)).ToArray();
        }
        if (v is double d)
            return Enumerable.Repeat(d, n).ToArray();
        return null;
    }

    private static ThreeColor ParseColor(object? v)
    {
        if (v is ThreeColor tc)
            return tc;
        if (v is string s)
        {
            s = s.Trim();
            if (s.StartsWith('#') || char.IsLetter(s[0]))
                return ThreeColor.Of(new T3.Color(s));
            var a = Vec(s, 3)!;
            var c = new T3.Color();
            c.setRGB(a[0], a[1], a[2], T3.THREE.SRGBColorSpace);
            return ThreeColor.Of(c);
        }
        if (v is double[] arr && arr.Length >= 3)
            return new ThreeColor(arr[0], arr[1], arr[2]);
        if (v is double hex)
            return ThreeColor.Of(new T3.Color(hex));
        throw new ArgumentException($"not a colour: {v} (#rrggbb, a CSS name, or r,g,b in 0..1 sRGB)");
    }

    /// <summary>A string from the HTTP API as the value it looks like (number, bool, vector) for a member whose type says nothing.</summary>
    private static object ParseLoose(string s)
    {
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
            return d;
        if (s is "true" or "false")
            return s == "true";
        if (Vec(s, 2) is { } a && s.Contains(','))
            return a;
        return s;
    }

    /// <summary>Parse an HTTP value for <paramref name="path"/> by the type of its current value.</summary>
    public static object? Parse(object root, string path, string text)
    {
        var cur = Get(root, path);
        return cur switch
        {
            ThreeColor => ParseColor(text),
            double[] a => Vec(text, a.Length) ?? throw new ArgumentException($"{path} takes {a.Length} numbers: x,y,z"),
            double => Num(text),
            bool => Bool(text),
            string => text,
            null => ParseLoose(text),
            _ => throw new ArgumentException($"{path} is a {cur.GetType().Name}: not settable from text"),
        };
    }

    // ── navigation ──

    /// <summary>A picked instance of an InstancedMesh as an object with position / rotation / scale / color.</summary>
    private sealed class InstanceRef(T3.InstancedMesh mesh, int index)
    {
        public object? Get(string member)
        {
            var m = new T3.Matrix4();
            mesh.getMatrixAt(index, m);
            var p = new T3.Vector3();
            var q = new T3.Quaternion();
            var s = new T3.Vector3();
            m.decompose(p, q, s);
            return member switch
            {
                "position" => new[] { p.x, p.y, p.z },
                "quaternion" => new[] { q.x, q.y, q.z, q.w },
                "rotation" => SnapshotValue(new T3.Euler().setFromQuaternion(q), true),
                "scale" => new[] { s.x, s.y, s.z },
                "color" => mesh.instanceColor != null ? ThreeColor.Of(mesh.getColorAt(index, new T3.Color())) : null,
                _ => throw new ArgumentException($"an instance has position, rotation, quaternion, scale, color — not '{member}'"),
            };
        }
        public void Set(string member, object? value)
        {
            var m = new T3.Matrix4();
            mesh.getMatrixAt(index, m);
            var p = new T3.Vector3();
            var q = new T3.Quaternion();
            var s = new T3.Vector3();
            m.decompose(p, q, s);
            switch (member)
            {
                case "position":
                    Assign(p, value);
                    break;
                case "quaternion":
                    Assign(q, value);
                    break;
                case "rotation":
                    {
                        var e = new T3.Euler();
                        Assign(e, value);
                        q.setFromEuler(e);
                        break;
                    }
                case "scale":
                    Assign(s, value);
                    break;
                case "color":
                    {
                        var c = new T3.Color();
                        ParseColor(value).ApplyTo(c);
                        mesh.setColorAt(index, c);
                        if (mesh.instanceColor != null)
                            mesh.instanceColor.needsUpdate = true;
                        return;
                    }
                default:
                    throw new ArgumentException($"an instance has position, rotation, quaternion, scale, color — not '{member}'");
            }
            mesh.setMatrixAt(index, m.compose(p, q, s));
            mesh.instanceMatrix.needsUpdate = true;
            mesh.boundingBox = null;
            mesh.boundingSphere = null;
        }
    }

    private static readonly System.Text.RegularExpressions.Regex Seg = new(@"^([A-Za-z_$][\w$]*)(?:\[(\d+)\])?$");

    /// <summary>The object that holds the last member of <paramref name="path"/>, and that member's name.</summary>
    private static (object Owner, string Member) Navigate(object root, string path)
    {
        var segs = path.Split('.');
        object cur = root;
        for (int i = 0; i < segs.Length - 1; i++)
            cur = Step(cur, segs[i]) ?? throw new ArgumentException($"{path}: '{segs[i]}' is null");
        var last = segs[^1];
        var m = Seg.Match(last);
        if (m.Success && m.Groups[2].Success)
            return (Step(cur, last) ?? throw new ArgumentException($"{path}: no {last}"), "");
        return (cur, last);
    }

    internal static object? ResolveParent(object root, string path)
    {
        try
        {
            return Navigate(root, path).Owner;
        }
        catch { return null; }
    }

    private static object? Step(object cur, string seg)
    {
        var m = Seg.Match(seg);
        if (!m.Success)
            throw new ArgumentException($"bad path segment '{seg}'");
        var name = m.Groups[1].Value;
        int? idx = m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : null;
        if (name == "material" && cur is T3.Object3D o)
        {
            var mats = ThreeBridge.MaterialsOf(o);
            int k = idx ?? 0;
            return k < mats.Count ? mats[k] : throw new ArgumentException($"no material[{k}] ({mats.Count} material(s))");
        }
        if (name == "instance" && cur is T3.InstancedMesh im)
        {
            int k = idx ?? throw new ArgumentException("instance[i]");
            if (k < 0 || k >= im.count)
                throw new ArgumentException($"instance {k} out of 0..{im.count - 1}");
            return new InstanceRef(im, k);
        }
        if (name == "uniforms" && cur is T3.ShaderMaterial sm)
            return sm.UniformsObject;
        if (cur is T3.Uniforms us)
            return us.TryGetValue(name, out var u) ? u : throw new ArgumentException($"no uniform '{name}'");
        if (name == "children" && cur is T3.Object3D po && idx is int ci)
            return ci < po.children.Count ? po.children[ci] : null;
        var v = ReadMember(cur, name);
        if (idx is int j)
            v = v switch
            {
                System.Collections.IList l => j < l.Count ? l[j] : null,
                _ => throw new ArgumentException($"{name} is not a list")
            };
        if (v is T3.Uniform un && cur is not T3.Uniforms)
            return un;
        return v;
    }

    private static readonly Dictionary<(Type, string), (FieldInfo?, PropertyInfo?)> _members = new();

    private static (FieldInfo?, PropertyInfo?) Member(Type t, string name)
    {
        if (_members.TryGetValue((t, name), out var r))
            return r;
        const BindingFlags F = BindingFlags.Public | BindingFlags.Instance;
        var f = t.GetField(name, F) ?? t.GetField(name, F | BindingFlags.IgnoreCase);
        PropertyInfo? p = null;
        if (f == null)
        {
            try
            {
                p = t.GetProperty(name, F) ?? t.GetProperty(name, F | BindingFlags.IgnoreCase);
            }
            catch (AmbiguousMatchException) { p = t.GetProperties(F).FirstOrDefault(x => x.Name == name && x.DeclaringType == t) ?? t.GetProperties(F).First(x => x.Name == name); }
            if (p != null && p.GetIndexParameters().Length > 0)
                p = null;
        }
        return _members[(t, name)] = (f, p);
    }

    internal static object? ReadMember(object o, string name)
    {
        var (f, p) = Member(o.GetType(), name);
        if (f != null)
            return f.GetValue(o);
        if (p is { CanRead: true })
            return p.GetValue(o);
        throw new ArgumentException($"{o.GetType().Name} has no member '{name}'");
    }

    // ═════════════════════════════════════════════════════════════════════
    //  JSON and code
    // ═════════════════════════════════════════════════════════════════════

    public static JsonNode? ToJson(object? v) => v switch
    {
        null => null,
        double d => double.IsFinite(d) ? JsonValue.Create(Math.Round(d, 6)) : JsonValue.Create(d.ToString(CultureInfo.InvariantCulture)),
        bool b => JsonValue.Create(b),
        string s => JsonValue.Create(s),
        double[] a => new JsonArray(a.Select(x => (JsonNode?)JsonValue.Create(Math.Round(x, 6))).ToArray()),
        ThreeColor c => JsonValue.Create(c.Hex),
        ThreeXform x => new JsonObject { ["position"] = ToJson(x.P), ["quaternion"] = ToJson(x.Q), ["scale"] = ToJson(x.S) },
        T3.Texture t => JsonValue.Create($"Texture '{t.name}' #{t.id}"),
        T3.Object3D o => JsonValue.Create($"{o.type} '{o.name}'"),
        _ => JsonValue.Create(v.GetType().Name),
    };

    public static string Describe(object o) => o switch
    {
        T3.Object3D x => string.IsNullOrWhiteSpace(x.name) ? x.type : $"{x.name} ({x.type})",
        T3.Material m => string.IsNullOrWhiteSpace(m.name) ? m.type : $"{m.name} ({m.type})",
        _ => o.GetType().Name,
    };

    private static string Js(double d)
    {
        if (!double.IsFinite(d))
            return d.ToString(CultureInfo.InvariantCulture);
        var r = Math.Round(d, 4);
        return r.ToString("0.####", CultureInfo.InvariantCulture);
    }

    /// <summary>TypeScript for one edit (<paramref name="v"/> the current value) on a variable named <paramref name="obj"/>.</summary>
    public static string? CodeLine(object root, string path, object? v, string obj)
    {
        string target = obj;
        string member = path;
        // material[k].x → mat.x with a cast
        var mm = System.Text.RegularExpressions.Regex.Match(path, @"^material(?:\[(\d+)\])?\.(.+)$");
        if (mm.Success && root is T3.Object3D o)
        {
            int k = mm.Groups[1].Success ? int.Parse(mm.Groups[1].Value) : 0;
            var mats = ThreeBridge.MaterialsOf(o);
            var mt = k < mats.Count ? mats[k].type : "Material";
            target = k == 0 && (o is not T3.Mesh { materials.Length: > 1 }) ? $"({obj}.material as THREE.{mt})" : $"(({obj}.material as THREE.Material[])[{k}] as THREE.{mt})";
            member = mm.Groups[2].Value;
            if (member.StartsWith("uniforms.", StringComparison.Ordinal))
                return $"{target}.uniforms.{member[9..]}.value = {Literal(v)};";
        }
        var im = System.Text.RegularExpressions.Regex.Match(path, @"^instance\[(\d+)\]\.(.+)$");
        if (im.Success)
            return $"// instance {im.Groups[1].Value}: {im.Groups[2].Value} = {Literal(v)}  (getMatrixAt / compose / setMatrixAt, then instanceMatrix.needsUpdate = true)";
        if (path.StartsWith("instance[", StringComparison.Ordinal) && v is ThreeXform)
            return $"// instance {path[9..^1]} moved: {obj}.setMatrixAt({path[9..^1]}, matrix); {obj}.instanceMatrix.needsUpdate = true;";
        switch (member)
        {
            case "transform" when v is ThreeXform:
                return null;   // (the transform lines come from the current values)
            case "rotation" when v is double[] r:
                return $"{target}.rotation.set({Js(r[0] * Math.PI / 180)}, {Js(r[1] * Math.PI / 180)}, {Js(r[2] * Math.PI / 180)});   // {Js(r[0])}°, {Js(r[1])}°, {Js(r[2])}°";
            case "layers" when v is double d:
                return $"{target}.layers.mask = {(uint)d};";
        }
        if (v is double[] a)
        {
            var dotted = member.Split('.');
            return $"{target}.{member}.set({string.Join(", ", a.Select(Js))});";
        }
        if (v is ThreeColor c)
            return c.HexExact ? $"{target}.{member}.set('{c.Hex}');" : $"{target}.{member}.setRGB({Js(c.R)}, {Js(c.G)}, {Js(c.B)});   // ≈ {c.Hex}";
        return $"{target}.{member} = {Literal(v)};";
    }

    private static string Literal(object? v) => v switch
    {
        null => "null",
        double d => Js(d),
        bool b => b ? "true" : "false",
        string s => "'" + s.Replace("\\", "\\\\").Replace("'", "\\'") + "'",
        double[] a => $"[{string.Join(", ", a.Select(Js))}]",
        ThreeColor c => $"new THREE.Color('{c.Hex}')",
        _ => $"/* {v.GetType().Name} */ null",
    };

    /// <summary>The TypeScript that reproduces every edit made to <paramref name="o"/> (and its materials) this session.</summary>
    public string Code(T3.Object3D o)
    {
        var sb = new StringBuilder();
        var site = CreationSites.OfObject(o)?.Top;
        sb.Append($"// {Describe(o)}");
        if (site is { } f)
            sb.Append($" — created at {f.Where(EditorShell.Current?.ProjectRoot)}");
        sb.Append('\n');
        string v = o is T3.Mesh ? "mesh" : o is T3.Light ? "light" : o is T3.Camera ? "camera" : "obj";
        if (!string.IsNullOrWhiteSpace(o.name))
            sb.Append($"const {v} = scene.getObjectByName('{o.name.Replace("'", "\\'")}') as THREE.{o.type};\n");
        else
            sb.Append($"// ({v}: the {o.type} built there)\n");
        int n = 0;
        foreach (var (path, _) in Originals(o).OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            if (path == "transform")
            {
                sb.Append($"{v}.position.set({Js(o.position.x)}, {Js(o.position.y)}, {Js(o.position.z)});\n");
                sb.Append($"{v}.quaternion.set({Js(o.quaternion.x)}, {Js(o.quaternion.y)}, {Js(o.quaternion.z)}, {Js(o.quaternion.w)});\n");
                sb.Append($"{v}.scale.set({Js(o.scale.x)}, {Js(o.scale.y)}, {Js(o.scale.z)});\n");
                n += 3;
                continue;
            }
            object? cur;
            try
            {
                cur = Get(o, path);
            }
            catch { continue; }
            if (CodeLine(o, path, path.StartsWith("instance[") && !path.Contains('.') ? ThreeXform.Of(o, int.Parse(path[9..^1])) : cur, v) is { } line)
            {
                sb.Append(line).Append('\n');
                n++;
            }
        }
        if (n == 0)
            sb.Append("// (no edits yet)\n");
        return sb.ToString();
    }
}

/// <summary>Undo of one value set on a three object (or its material, uniform, instance).</summary>
internal sealed class ThreeSetCommand : IEditorCommand
{
    private readonly ThreeEdits _e;
    private readonly object _root;
    private readonly string _path;
    private readonly object? _before, _after;
    public string Label
    {
        get;
    }
    public object? Target => null;
    public ThreeSetCommand(ThreeEdits e, object root, string path, object? before, object? after, string label)
    {
        _e = e;
        _root = root;
        _path = path;
        _before = before;
        _after = after;
        Label = label;
    }
    public void Do() => _e.Apply(_root, _path, _after);
    public void Undo() => _e.Apply(_root, _path, _before);
}
