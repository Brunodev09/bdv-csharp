using System.Reflection;
using System.Runtime.InteropServices;

namespace BdvEngine.Editor;

/// <summary>Duplicate a node for the editor. Structural first — same meshes and materials (so code-built geometry
/// duplicates too), components and behaviours shallow-copied and re-owned, children recursively; a skinned mesh
/// falls back to a save/load round trip of the subtree (its skeleton must be rebound to the copy's bones).</summary>
public static class NodeCloner
{
    private static readonly MethodInfo MemberwiseCloneMethod = typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!;

    public static SimObject? Clone(SimObject src, World world, out string? note)
    {
        note = null;
        if (HasSkinned(src))
        {
            try
            {
                var copy = SceneSerializer.NodeFromJson(SceneSerializer.NodeToJson(src), world.NextId);
                note = "Skinned meshes duplicate through a save/load round trip: code-built parts may be missing";
                return copy;
            }
            catch (Exception e) { note = e.Message; return null; }
        }
        var skipped = new List<string>();
        var r = Structural(src, world, skipped);
        if (skipped.Count > 0)
            note = $"Not copied: {string.Join(", ", skipped.Distinct().Take(4))}";
        return r;
    }

    private static bool HasSkinned(SimObject o)
    {
        foreach (var c in o.Components)
        if (c is SkinnedMeshComponent or Animator)
            return true;
        foreach (var ch in o.Children)
        if (HasSkinned(ch))
            return true;
        return false;
    }

    private static SimObject Structural(SimObject src, World world, List<string> skipped)
    {
        var n = new SimObject(world.NextId(), src.Name);
        n.Transform.CopyFrom(src.Transform);
        n.Visible = src.Visible;
        n.UpdateWhenHidden = src.UpdateWhenHidden;
        n.Source = src.Source;
        n.SourceKind = src.SourceKind;
        foreach (var c in src.Components)
        {
            IComponent? copy = c switch
            {
                MeshComponent mc => new MeshComponent(mc.Mesh, mc.Material) { CastShadows = mc.CastShadows, ReceiveShadows = mc.ReceiveShadows },
                InstancedMeshComponent imc => CloneInstanced(imc),
                Collider => ShallowComponent(c),
                _ => ShallowComponent(c),
            };
            if (copy == null)
            {
                skipped.Add(c.GetType().Name);
                continue;
            }
            n.AddComponent(copy);
        }
        foreach (var b in src.Behaviors)
        {
            try
            {
                var copy = (IBehavior)MemberwiseCloneMethod.Invoke(b, null)!;
                n.AddBehavior(copy);
            }
            catch { skipped.Add(b.GetType().Name); }
        }
        foreach (var ch in src.Children)
            n.AddChild(Structural(ch, world, skipped));
        return n;
    }

    private static IComponent? ShallowComponent(IComponent c)
    {
        try
        {
            return (IComponent)MemberwiseCloneMethod.Invoke(c, null)!;
        }
        catch { return null; }
    }

    private static IComponent CloneInstanced(InstancedMeshComponent imc)
    {
        var c = new InstancedMeshComponent(imc.Mesh, imc.Material, imc.Capacity);
        c.SetMatrixData((float[])imc.MatrixData.Clone());
        if (imc.ColorData != null)
            c.SetColorData((float[])imc.ColorData.Clone(), imc.ColorStride);
        c.Count = imc.Count;
        c.FrustumCulled = imc.FrustumCulled;
        return c;
    }
}

/// <summary>
/// Who holds a reference to a node? Walks the game's object graph from the <see cref="Game"/> instance and every static
/// field of the project's types (bounded: 400k objects / 1.5 s), recording each object that points at a
/// <see cref="SimObject"/> and the access path to it (<c>Game.App.Views._chars[42].View.Root</c>). This is how a
/// code-first game — which never registered a link — still gets you from a clicked mesh to the entity behind it.
/// Engine types are not entered (except collections); nodes are recorded, never walked.
/// </summary>
public sealed class ReferenceIndex
{
    public readonly record struct Owner(object Holder, string Via, SimObject Target, string Path);
    public readonly record struct BuildResult(int Objects, int NodeRefs, double Ms);

    private readonly Dictionary<SimObject, List<(object Holder, string Via)>> _refs = new(ReferenceEqualityComparer.Instance);
    // dictionary entries by key ("2356" → [(the map, the value)]): entity maps in different systems share ids
    private readonly Dictionary<string, List<(object Map, object Value)>> _byKey = new();
    private readonly Dictionary<object, (object? Parent, string Label)> _parents = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object, string> _rootNames = new(ReferenceEqualityComparer.Instance);
    private DateTime _builtAt;
    public bool Built
    {
        get; private set;
    }
    public double Age => (DateTime.UtcNow - _builtAt).TotalSeconds;

    private static readonly Assembly EngineAsm = typeof(SimObject).Assembly;
    private readonly Dictionary<Type, FieldInfo[]> _fields = new();

    public BuildResult Build(EditorShell s)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _refs.Clear();
        _parents.Clear();
        _rootNames.Clear();
        _byKey.Clear();
        var queue = new Queue<object>();
        var game = s.Game;
        var asm = game.GameAssembly;
        void Root(object? o, string name)
        {
            if (o == null || o is SimObject || _parents.ContainsKey(o))
                return;
            _parents[o] = (null, name);
            _rootNames[o] = name;
            queue.Enqueue(o);
        }
        Root(game, game.GetType().Name);
        Type[] types;
        try
        {
            types = asm.GetTypes();
        }
        catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray()!; }
        foreach (var t in types)
        {
            if (t.IsGenericTypeDefinition)
                continue;
            FieldInfo[] fs;
            try
            {
                fs = t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            }
            catch { continue; }
            foreach (var f in fs)
            {
                if (f.FieldType.IsPrimitive || f.FieldType == typeof(string) || f.IsLiteral)
                    continue;
                object? v;
                try
                {
                    v = f.GetValue(null);
                }
                catch { continue; }
                Root(v, $"{t.Name}.{Clean(f.Name)}");
            }
        }
        int visited = 0, nodeRefs = 0;
        while (queue.Count > 0 && visited < 400_000 && sw.ElapsedMilliseconds < 1500)
        {
            var o = queue.Dequeue();
            visited++;
            switch (o)
            {
                case System.Collections.IDictionary dict:
                    {
                        int i = 0;
                        try
                        {
                            foreach (System.Collections.DictionaryEntry e in dict)
                            {
                                if (i++ > 50_000)
                                    break;
                                RecordKey(o, e.Key, e.Value);
                                Visit(o, $"[{Key(e.Key)}]", e.Value, queue, ref nodeRefs);
                            }
                        }
                        catch { }
                        continue;
                    }
                case Array arr when arr.Rank == 1 && !arr.GetType().GetElementType()!.IsPrimitive:
                    {
                        for (int i = 0; i < arr.Length && i < 100_000; i++)
                            Visit(o, $"[{i}]", arr.GetValue(i), queue, ref nodeRefs);
                        continue;
                    }
                case System.Collections.IList list:
                    {
                        try
                        {
                            for (int i = 0; i < list.Count && i < 100_000; i++)
                                Visit(o, $"[{i}]", list[i], queue, ref nodeRefs);
                        }
                        catch { }
                        continue;
                    }
                case System.Collections.IEnumerable en when o is not string && IsCollection(o.GetType()):
                    {
                        int i = 0;
                        try
                        {
                            foreach (var item in en)
                            {
                                if (i > 100_000)
                                    break;
                                if (item != null && item.GetType() is { IsGenericType: true } gt && gt.GetGenericTypeDefinition() == typeof(KeyValuePair<,>))
                                {
                                    var k = gt.GetProperty("Key")!.GetValue(item);
                                    var v = gt.GetProperty("Value")!.GetValue(item);
                                    RecordKey(o, k, v);
                                    Visit(o, $"[{Key(k)}]", v, queue, ref nodeRefs);
                                }
                                else
                                    Visit(o, $"[{i}]", item, queue, ref nodeRefs);
                                i++;
                            }
                        }
                        catch { }
                        if (!IsProjectType(o.GetType()))
                            continue;
                        break;
                    }
            }
            if (!IsProjectType(o.GetType()) && !IsWalkableBcl(o.GetType()))
                continue;
            foreach (var f in Fields(o.GetType()))
            {
                object? v;
                try
                {
                    v = f.GetValue(o);
                }
                catch { continue; }
                Visit(o, "." + Clean(f.Name), v, queue, ref nodeRefs);
            }
        }
        Built = true;
        _builtAt = DateTime.UtcNow;
        return new BuildResult(visited, nodeRefs, sw.Elapsed.TotalMilliseconds);
    }

    private static string Clean(string fieldName)
    {
        // <Name>k__BackingField → Name
        if (fieldName.StartsWith('<'))
        {
            int e = fieldName.IndexOf('>');
            if (e > 1)
                return fieldName[1..e];
        }
        return fieldName;
    }

    private static string Key(object? k) => k switch { null => "null", string s => $"\"{s}\"", _ => k.ToString() ?? "?" };

    private void Visit(object holder, string label, object? v, Queue<object> queue, ref int nodeRefs)
    {
        if (v == null)
            return;
        var t = v.GetType();
        if (t.IsPrimitive || t.IsEnum || v is string || v is Delegate || v is Type || v is MemberInfo)
            return;
        if (v is SimObject node)
        {
            if (!_refs.TryGetValue(node, out var list))
                _refs[node] = list = new();
            if (list.Count < 32)
                list.Add((holder, label));
            nodeRefs++;
            return;
        }
        if (t.IsValueType && !IsProjectType(t))
            return;
        if (t.IsValueType)
        {
            return;
        }   // boxed project structs: fields reachable only through the holder (rare)
        if (_parents.ContainsKey(v))
            return;
        if (!IsProjectType(t) && !IsCollection(t) && !IsWalkableBcl(t))
            return;
        _parents[v] = (holder, label);
        queue.Enqueue(v);
    }

    private static bool IsProjectType(Type t) => t.Assembly != EngineAsm && !(t.Assembly.GetName().Name ?? "").StartsWith("System", StringComparison.Ordinal)
                                                 && t.Assembly.GetName().Name is not ("mscorlib" or "netstandard");
    private static bool IsCollection(Type t) => typeof(System.Collections.IEnumerable).IsAssignableFrom(t) && t != typeof(string);
    private static bool IsWalkableBcl(Type t) => t.IsGenericType && t.Namespace == "System" && t.Name.StartsWith("Tuple", StringComparison.Ordinal) || t.Name.StartsWith("Lazy", StringComparison.Ordinal);

    private FieldInfo[] Fields(Type t)
    {
        if (_fields.TryGetValue(t, out var f))
            return f;
        var list = new List<FieldInfo>();
        for (var bt = t; bt != null && bt != typeof(object); bt = bt.BaseType)
            foreach (var fi in bt.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                if (!fi.FieldType.IsPrimitive && fi.FieldType != typeof(string) && !fi.FieldType.IsPointer)
                    list.Add(fi);
        return _fields[t] = list.ToArray();
    }

    private void RecordKey(object map, object? key, object? value)
    {
        if (key == null || value == null || value.GetType().IsValueType || value is string || !IsProjectType(value.GetType()))
            return;
        if (key is not (int or long or string or Guid))
            return;
        var k = Key(key);
        if (!_byKey.TryGetValue(k, out var list))
            _byKey[k] = list = new();
        if (list.Count < 16)
            list.Add((map, value));
    }

    /// <summary>Entries of OTHER maps stored under the same key as one of <paramref name="path"/>'s indexers — e.g. a view
    /// owned through <c>Views._chars[2356]</c> finds the <c>Character</c> at <c>World.Chars[2356]</c>. The generic bridge from
    /// a code-first game's view objects to its domain entities.</summary>
    public List<(string Path, object Value)> RelatedByKey(string path, object? exclude = null)
    {
        var result = new List<(string, object)>();
        if (!Built)
            return result;
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(path, @"\[([^\]]+)\]"))
        {
            var key = m.Groups[1].Value;
            if (!_byKey.TryGetValue(key, out var list))
                continue;
            foreach (var (map, value) in list)
            {
                if (ReferenceEquals(value, exclude) || path.StartsWith((PathOf(map) ?? "\0") + $"[{key}]", StringComparison.Ordinal))
                    continue;
                result.Add(($"{PathOf(map) ?? map.GetType().Name}[{key}]", value));
            }
        }
        return result;
    }

    /// <summary>Values stored under <paramref name="key"/> in any indexed map (an entity's Id → its view entry, etc.).</summary>
    public List<(string Path, object Value)> ByKey(string key, object? exclude = null)
    {
        var result = new List<(string, object)>();
        if (!Built || !_byKey.TryGetValue(key, out var list))
            return result;
        foreach (var (map, value) in list)
            if (!ReferenceEquals(value, exclude))
                result.Add(($"{PathOf(map) ?? map.GetType().Name}[{key}]", value));
        return result;
    }

    /// <summary>Objects that hold <paramref name="n"/> or one of its ancestors (nearest first).</summary>
    public List<Owner> OwnersOf(SimObject n)
    {
        var result = new List<Owner>();
        if (!Built)
            return result;
        for (var cur = n; cur != null && result.Count < 16; cur = cur.Parent)
        {
            if (!_refs.TryGetValue(cur, out var list))
                continue;
            foreach (var (holder, via) in list)
            {
                if (holder is System.Collections.ICollection && _parents.TryGetValue(holder, out var pp) && pp.Parent != null)
                    result.Add(new Owner(pp.Parent, pp.Label + via, cur, PathOf(pp.Parent) ?? ""));
                else
                    result.Add(new Owner(holder, via, cur, PathOf(holder) ?? ""));
            }
            if (result.Count > 0)
                break;   // nearest owning level is the interesting one
        }
        return result;
    }

    /// <summary>The access path from a root to <paramref name="o"/> (Game.App.Views._chars[42]), if indexed.</summary>
    public string? PathOf(object o)
    {
        if (!_parents.ContainsKey(o))
            return null;
        var parts = new List<string>();
        var cur = o;
        for (int guard = 0; guard < 64 && cur != null; guard++)
        {
            if (!_parents.TryGetValue(cur, out var p))
                break;
            parts.Add(p.Label);
            cur = p.Parent;
        }
        parts.Reverse();
        return string.Concat(parts);
    }
}
