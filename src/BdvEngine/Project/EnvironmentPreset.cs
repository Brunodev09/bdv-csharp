using System.Reflection;
using System.Text.Json.Nodes;

namespace BdvEngine;

/// <summary>
/// A look preset — Godot's <c>Environment</c> resource: sky, ambient, sun, shadows, fog, sky gradient,
/// reflections and post-processing in one small <c>.env.json</c>, holding only what differs from the engine
/// defaults (keys are <see cref="WorldEnvironment"/>'s members in camelCase, nested as they are in code):
/// <code>
/// { "type": "EnvironmentPreset",
///   "sky": "#9DB8D8", "ambient": "#5C6070",
///   "sun": { "direction": {"x":-0.4,"y":-1,"z":-0.3}, "color": "#FFF1DC" },
///   "shadows": { "distance": 40, "strength": 0.7 },
///   "fog": { "enabled": true, "density": 0.01 },
///   "postFx": { "enabled": true, "exposure": 1.1, "vignette": 0.25, "bloom": { "intensity": 0.5 } } }
/// </code>
/// Use it from <c>project.json</c> (<c>"render": { "environment": "res://…" }</c>) or a scene file
/// (<c>"environment": "res://…"</c>), or <c>preset.ApplyTo(world.Environment)</c>. Colours may be written
/// <c>"#RRGGBB"</c> or as <c>{x,y,z}</c> floats (above 1 for HDR). Editing the file re-applies it live.
/// </summary>
public sealed class EnvironmentPreset : Resource
{
    /// <summary>The preset's values (non-default <see cref="WorldEnvironment"/> members).</summary>
    public JsonObject Values { get; private set; } = new();

    private readonly List<WeakReference<WorldEnvironment>> _targets = new();

    internal void Read(JsonObject json)
    {
        var copy = (JsonObject)json.DeepClone();
        copy.Remove("type");
        copy.Remove("version");
        Values = copy;
        // re-apply to every environment this preset was applied to (hot reload)
        foreach (var wr in _targets)
            if (wr.TryGetTarget(out var env))
                ApplyTo(env);
    }

    internal JsonObject Write()
    {
        var o = new JsonObject { ["type"] = nameof(EnvironmentPreset) };
        foreach (var (k, v) in Values)
            o[k] = v?.DeepClone();
        return o;
    }

    /// <summary>Reset <paramref name="env"/> to engine defaults, then apply this preset.</summary>
    public void ApplyTo(WorldEnvironment env)
    {
        SettingsJson.CopyInto(new WorldEnvironment(), env);
        SettingsJson.Apply(env, Values, ResourcePath ?? "environment");
        if (!_targets.Any(w => w.TryGetTarget(out var t) && ReferenceEquals(t, env)))
            _targets.Add(new WeakReference<WorldEnvironment>(env));
    }

    /// <summary>Make this preset describe <paramref name="env"/> as it is now (what the editor's "save look" does).</summary>
    public void CaptureFrom(WorldEnvironment env) => Values = SettingsJson.Diff(env, new WorldEnvironment());
}

/// <summary>
/// Reflection JSON for plain settings objects (public fields and properties, nested settings objects) —
/// writes only values that differ from a default instance. Used for <see cref="EnvironmentPreset"/> and the
/// <c>render</c> block of <c>project.json</c>; usable for any settings class.
/// </summary>
public static class SettingsJson
{
    private static IEnumerable<(string Key, MemberInfo M, Type T)> Members(Type t)
    {
        foreach (var m in t.GetMembers(BindingFlags.Instance | BindingFlags.Public).OrderBy(m => m.MetadataToken))
        {
            if (m.IsDefined(typeof(HideInInspectorAttribute)))
                continue;
            switch (m)
            {
                case FieldInfo f when !f.IsInitOnly && !f.IsLiteral:
                    yield return (SceneJson.CamelCase(f.Name), f, f.FieldType);
                    break;
                case FieldInfo f when f.IsInitOnly && IsNested(f.FieldType):
                    yield return (SceneJson.CamelCase(f.Name), f, f.FieldType);
                    break;
                case PropertyInfo p when p.GetIndexParameters().Length == 0 && p.GetMethod?.IsPublic == true
                                         && (p.SetMethod?.IsPublic == true || IsNested(p.PropertyType)):
                    yield return (SceneJson.CamelCase(p.Name), p, p.PropertyType);
                    break;
            }
        }
    }

    private static readonly Dictionary<Type, bool> _plain = new();

    /// <summary>A nested settings object: an engine class made only of values and other settings objects (so a
    /// Texture or a Mesh reference is never walked into).</summary>
    private static bool IsNested(Type t) => IsPlainData(t, 0);

    private static bool IsPlainData(Type t, int depth)
    {
        if (!t.IsClass || t == typeof(string) || t.IsArray || t.IsAbstract || t.IsGenericType || typeof(Delegate).IsAssignableFrom(t)
            || t.Namespace?.StartsWith("BdvEngine") != true || depth > 4)
            return false;
        lock (_plain)
        {
            if (_plain.TryGetValue(t, out var known))
                return known;
            _plain[t] = false;   // cycles count as not plain
        }
        bool ok = true;
        foreach (var m in t.GetMembers(BindingFlags.Instance | BindingFlags.Public))
        {
            Type? mt = m switch
            {
                FieldInfo f => f.FieldType,
                PropertyInfo p when p.GetIndexParameters().Length == 0 => p.PropertyType,
                _ => null,
            };
            if (mt == null)
                continue;
            if (IsValue(mt) || (Nullable.GetUnderlyingType(mt) is { } u && IsValue(u)))
                continue;
            if (m is PropertyInfo { SetMethod: null } && !mt.IsClass)
                continue;   // computed read-only values
            // collections / delegates (e.g. PostFxSettings.Passes) can't be written as settings: skip the member
            // instead of disqualifying the whole object (Apply/Diff ignore members that are neither values nor nested)
            if (mt.IsArray || typeof(Delegate).IsAssignableFrom(mt)
                || (mt.IsGenericType && typeof(System.Collections.IEnumerable).IsAssignableFrom(mt)))
                continue;
            if (IsPlainData(mt, depth + 1))
                continue;
            ok = false;
            break;
        }
        lock (_plain)
            _plain[t] = ok;
        return ok;
    }

    private static bool IsValue(Type t) => ExportJson.KindOf(t, out _) is not (ExportKind.Unsupported or ExportKind.Node or ExportKind.Resource or ExportKind.Array);

    private static object? Get(MemberInfo m, object o)
    {
        try
        {
            return m is FieldInfo f ? f.GetValue(o) : ((PropertyInfo)m).GetValue(o);
        }
        catch { return null; }
    }
    private static bool CanSet(MemberInfo m) => m is FieldInfo { IsInitOnly: false } || m is PropertyInfo { SetMethod.IsPublic: true };
    private static void Set(MemberInfo m, object o, object? v)
    {
        if (m is FieldInfo f)
            f.SetValue(o, v);
        else
            ((PropertyInfo)m).SetValue(o, v);
    }

    /// <summary>Apply a JSON object onto <paramref name="target"/> (unknown keys reported, not fatal).</summary>
    public static void Apply(object target, JsonObject json, string where)
    {
        var members = Members(target.GetType()).ToDictionary(x => x.Key, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, val) in json)
        {
            if (!members.TryGetValue(key, out var mem))
            {
                Console.Error.WriteLine($"[settings] {where}: unknown key '{key}' on {target.GetType().Name}");
                continue;
            }
            try
            {
                if (IsValue(mem.T))
                {
                    if (CanSet(mem.M))
                        Set(mem.M, target, ExportJson.FromJson(val, mem.T, Get(mem.M, target), null));
                }
                else if (IsNested(mem.T) && val is JsonObject sub)
                {
                    var inner = Get(mem.M, target);
                    if (inner == null && CanSet(mem.M) && mem.T.GetConstructor(Type.EmptyTypes) != null)
                    {
                        inner = Activator.CreateInstance(mem.T);
                        Set(mem.M, target, inner);
                    }
                    if (inner != null)
                        Apply(inner, sub, $"{where}.{key}");
                }
                else if (val == null && CanSet(mem.M) && !mem.T.IsValueType)
                    Set(mem.M, target, null);
            }
            catch (Exception e) { Console.Error.WriteLine($"[settings] {where}.{key}: {e.Message}"); }
        }
    }

    /// <summary>The members of <paramref name="value"/> that differ from <paramref name="defaults"/>, as JSON.</summary>
    public static JsonObject Diff(object value, object defaults)
    {
        var o = new JsonObject();
        foreach (var (key, m, t) in Members(value.GetType()))
        {
            var v = Get(m, value);
            var d = Get(m, defaults);
            if (IsValue(t))
            {
                if (!CanSet(m) || ExportJson.ValuesEqual(v, d))
                    continue;
                var j = ExportJson.ToJson(v, t, null);
                if (j != null)
                    o[key] = j;
            }
            else if (IsNested(t) && v != null)
            {
                var sub = d != null ? Diff(v, d) : Diff(v, Activator.CreateInstance(t) ?? v);
                if (sub.Count > 0)
                    o[key] = sub;
            }
        }
        return o;
    }

    /// <summary>Copy every settable value (recursively into nested settings objects) from one object to another.</summary>
    public static void CopyInto(object from, object to)
    {
        foreach (var (_, m, t) in Members(from.GetType()))
        {
            var v = Get(m, from);
            if (IsValue(t))
            {
                if (CanSet(m))
                    Set(m, to, v);
            }
            else if (IsNested(t))
            {
                var dst = Get(m, to);
                if (v == null)
                {
                    if (CanSet(m))
                        Set(m, to, null);
                }
                else if (dst != null && !ReferenceEquals(dst, v))
                    CopyInto(v, dst);
                else if (dst == null && CanSet(m))
                    Set(m, to, v);
            }
        }
    }
}
