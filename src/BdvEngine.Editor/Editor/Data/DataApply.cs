using System.Collections;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BdvEngine.Editor;

/// <summary>
/// Puts a data edit into the running game without a restart:
/// <list type="bullet">
/// <item><b>Resources</b> (<c>.res.json</c>): the cached instance is updated in place
/// (<see cref="ResourceJson.ReloadInto"/> + <c>Changed</c>), like a hot reload from disk.</item>
/// <item><b>Game data tables</b> (a code-first game's <c>GameData</c>): the edited value is written into the live
/// object the game loaded it into — file key → the static member of the loader class holding it (by name or by the
/// key in PascalCase) → list index / dictionary key / <c>id</c> → property. Every reference the game holds sees it.</item>
/// <item>Structural edits (rows added or removed), or values with no live counterpart: the loader is run again
/// (its static <c>*loaded*</c> flag reset, then <c>Load()</c>) — the generic "reload data" request.</item>
/// </list>
/// </summary>
internal static class DataApply
{
    private static readonly JsonSerializerOptions Opts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString,
    };

    public sealed record Result(string Mode, string? Note, JsonNode? Live);

    /// <summary>[wyrdmark-editor] The JSON options values are read with: the game data source's (its converters), else the editor's.</summary>
    private static JsonSerializerOptions OptsOf(DataFile f)
    {
        try
        {
            return f.Source?.JsonOptions ?? Opts;
        }
        catch { return Opts; }
    }

    /// <summary>Apply the value now at <paramref name="path"/> (or the whole file when <paramref name="structural"/>).</summary>
    public static Result Apply(DataFile f, IReadOnlyList<JSeg>? path, bool structural)
    {
        try
        {
            if (f.ResourceType != null)
                return ApplyResource(f);
            if (f.ClrType == null && f.Source == null || f.Doc == null)
                return new Result("none", "no C# class of the game reads this file — saved only", null);
            if (!structural && path is { Count: > 0 } && f.Doc.Resolve(path) is { } node)
            {
                if (TrySetLive(f, path, node, out var live, out var why))
                    return new Result("in-place", null, live);
                var r = Reload(f);
                return r with
                {
                    Note = $"{why}; {r.Note}"
                };
            }
            return Reload(f);
        }
        catch (Exception e)
        {
            var inner = e is TargetInvocationException { InnerException: { } ie } ? ie : e;
            return new Result("failed", $"{inner.GetType().Name}: {inner.Message}", null);
        }
    }

    private static Result ApplyResource(DataFile f)
    {
        var key = f.ResKey;
        if ((Resources.GetCached(key) ?? Resources.GetCached(ProjectPaths.Canonical(f.Path))) is not Resource r)
            return new Result("none", "this resource is not loaded by the running game", null);
        if (JsonNode.Parse(f.Text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) is not JsonObject o)
            return new Result("failed", "not a JSON object", null);
        ResourceJson.ReloadInto(r, o);
        r.OnLoaded();
        r.EmitChanged();
        return new Result("resource", $"{r.GetType().Name} at {key} updated in place", null);
    }

    // ── live objects ──

    /// <summary>The static class that owns the file's data (Netherreign: <c>GameData</c> for <c>GameData.PowersFile</c>).</summary>
    public static Type? Owner(Type fileType)
    {
        for (var t = fileType.DeclaringType; t != null; t = t.DeclaringType)
            if (t.IsAbstract && t.IsSealed)
                return t;
        return null;
    }

    /// <summary>The live object the game keeps for top-level key <paramref name="key"/> of the file, or null.</summary>
    public static object? LiveRoot(DataFile f, string key, out string? where)
    {
        where = null;
        // [wyrdmark-editor] the game's data source knows where the table lives (WYRDMARK: the registry the file loaded into)
        if (f.Source != null)
        {
            object? live = null;
            try
            {
                live = f.Source.LiveRoot(f.Path, key);
            }
            catch { }
            if (live != null)
            {
                where = $"{f.Source.Name} › {key}";
                return live;
            }
        }
        if (f.ClrType == null || Owner(f.ClrType) is not { } owner)
            return null;
        var fileMember = DataSchemas.Members(f.ClrType).FirstOrDefault(m => string.Equals(m.Json, key, StringComparison.OrdinalIgnoreCase));
        if (fileMember.Member == null)
            return null;
        var names = new[] { fileMember.Member.Name, Pascal(key) }.Distinct();
        const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        foreach (var n in names)
        {
            var fi = owner.GetField(n, F);
            var pi = fi == null ? owner.GetProperty(n, F) : null;
            var t = fi?.FieldType ?? pi?.PropertyType;
            if (t == null || !t.IsAssignableFrom(fileMember.Type) && !fileMember.Type.IsAssignableFrom(t))
                continue;
            where = $"{owner.Name}.{n}";
            return fi != null ? fi.GetValue(null) : pi!.GetValue(null);
        }
        return null;
    }

    private static string Pascal(string key)
    {
        var parts = key.Split('_', StringSplitOptions.RemoveEmptyEntries);
        return string.Concat(parts.Select(p => char.ToUpperInvariant(p[0]) + p[1..].ToLowerInvariant()));
    }

    /// <summary>Read the live value at a path (for /editor/data/get and verification), or null when unreachable.</summary>
    public static JsonNode? ReadLive(DataFile f, IReadOnlyList<JSeg> path, out bool found)
    {
        found = false;
        if (path.Count == 0 || path[0].Key == null)
            return null;
        if (f.ResourceType != null)
        {
            // a loaded resource: the export behind the key, as its file form
            if (path.Count != 1 || (Resources.GetCached(f.ResKey) ?? Resources.GetCached(ProjectPaths.Canonical(f.Path))) is not Resource r)
                return null;
            var e = ClassDB.ExportsOf(r.GetType()).FirstOrDefault(x => string.Equals(x.Key, path[0].Key, StringComparison.OrdinalIgnoreCase));
            if (e == null)
                return null;
            found = true;
            return e.GetJson(r);
        }
        var obj = LiveRoot(f, path[0].Key!, out _);
        if (obj == null)
            return null;
        for (int i = 1; i < path.Count; i++)
        {
            obj = Step(obj, path[i], out _);
            if (obj == null)
                return null;
        }
        found = true;
        try
        {
            return JsonSerializer.SerializeToNode(obj, obj.GetType(), Opts);
        }
        catch { return JsonValue.Create(obj.ToString()); }
    }

    private static bool TrySetLive(DataFile f, IReadOnlyList<JSeg> path, JNode node, out JsonNode? live, out string why)
    {
        live = null;
        why = "";
        if (path[0].Key == null)
        {
            why = "top-level arrays have no live counterpart";
            return false;
        }
        var obj = LiveRoot(f, path[0].Key!, out var where);
        if (obj == null)
        {
            why = $"the game keeps no static member for '{path[0].Key}'";
            return false;
        }
        if (path.Count == 1)
        {
            why = "a whole table changed";
            return false;
        }
        for (int i = 1; i < path.Count - 1; i++)
        {
            obj = Step(obj, path[i], out _);
            if (obj == null)
            {
                why = $"{where}: nothing at {JsonDoc.FormatPath(path.Take(i + 1))} in the running game";
                return false;
            }
        }
        var last = path[^1];
        var json = f.Doc!.ItemText(node);
        switch (obj)
        {
            case IDictionary dict when last.Key != null || last.Id != null:
                {
                    var k = last.Key ?? last.Id!;
                    var vt = dict.GetType().IsGenericType ? dict.GetType().GetGenericArguments()[^1] : typeof(object);
                    dict[k] = JsonSerializer.Deserialize(json, vt, OptsOf(f));
                    live = Ser(dict[k]);
                    return true;
                }
            case IList list when last.Key == null:
                {
                    int idx = last.Id != null ? IndexById(list, last.Id) : last.Index;
                    if (idx < 0 || idx >= list.Count)
                    {
                        why = "index out of range in the running game";
                        return false;
                    }
                    var et = DataSchemas.ElementType(list.GetType()) ?? typeof(object);
                    var v = JsonSerializer.Deserialize(json, et, OptsOf(f));
                    if (!et.IsValueType && et != typeof(string) && list[idx] is { } existing && v != null)
                        CopyInto(existing, v);   // keep the live object (others hold it)
                    else
                        list[idx] = v;
                    live = Ser(list[idx]);
                    return true;
                }
            default:
                {
                    if (last.Key == null)
                    {
                        why = "an index into a non-list";
                        return false;
                    }
                    var m = MemberFor(obj.GetType(), last.Key);
                    if (m == null)
                    {
                        why = $"{obj.GetType().Name} has no member for '{last.Key}'";
                        return false;
                    }
                    var mt = m is PropertyInfo p ? p.PropertyType : ((FieldInfo)m).FieldType;
                    var v = JsonSerializer.Deserialize(json, mt, OptsOf(f));
                    var cur = Get(m, obj);
                    if (!mt.IsValueType && mt != typeof(string) && cur != null && v != null && cur is not IEnumerable)
                        CopyInto(cur, v);
                    else
                        Set(m, obj, v);
                    live = Ser(Get(m, obj));
                    return true;
                }
        }
    }

    private static JsonNode? Ser(object? o)
    {
        if (o == null)
            return null;
        try
        {
            return JsonSerializer.SerializeToNode(o, o.GetType(), Opts);
        }
        catch { return JsonValue.Create(o.ToString()); }
    }

    /// <summary>Overwrite an object's members with another instance's (the live object stays the same reference).</summary>
    private static void CopyInto(object target, object source)
    {
        foreach (var (_, m, _) in DataSchemas.Members(target.GetType()))
        {
            try
            {
                Set(m, target, Get(m, source));
            }
            catch { }
        }
    }

    private static object? Step(object obj, JSeg s, out MemberInfo? member)
    {
        member = null;
        if (obj is IDictionary d)
        {
            var k = s.Key ?? s.Id;
            return k != null && d.Contains(k) ? d[k] : null;
        }
        if (obj is IList l && s.Key == null)
        {
            int i = s.Id != null ? IndexById(l, s.Id) : s.Index;
            return i >= 0 && i < l.Count ? l[i] : null;
        }
        if (s.Key == null)
            return null;
        member = MemberFor(obj.GetType(), s.Key);
        return member != null ? Get(member, obj) : null;
    }

    private static int IndexById(IList l, string id)
    {
        for (int i = 0; i < l.Count; i++)
        {
            var o = l[i];
            if (o == null)
                continue;
            var m = MemberFor(o.GetType(), "id");
            if (m != null && Get(m, o)?.ToString() == id)
                return i;
        }
        return -1;
    }

    private static MemberInfo? MemberFor(Type t, string jsonKey)
        => DataSchemas.Members(t).Where(m => string.Equals(m.Json, jsonKey, StringComparison.OrdinalIgnoreCase) || string.Equals(m.Member.Name, jsonKey, StringComparison.OrdinalIgnoreCase))
            .Select(m => m.Member).FirstOrDefault();

    private static object? Get(MemberInfo m, object o) => m is PropertyInfo p ? p.GetValue(o) : ((FieldInfo)m).GetValue(o);

    private static void Set(MemberInfo m, object o, object? v)
    {
        if (m is PropertyInfo p)
        {
            if (p.CanWrite)
                p.SetValue(o, v);
        }
        else if (m is FieldInfo fi && !fi.IsInitOnly)
            fi.SetValue(o, v);
    }

    /// <summary>Run the game's loader again: reset its static "loaded" flags, call <c>Load()</c> (or <c>Reload()</c>).</summary>
    private static Result Reload(DataFile f)
    {
        // [wyrdmark-editor] the game's data source reloads its own tables
        if (f.Source != null)
        {
            var note = f.Source.Reload(f.Path);
            if (note != null)
                return new Result("reload", note, null);
        }
        var owner = f.ClrType != null ? Owner(f.ClrType) : null;
        if (owner == null)
            return new Result("none", "no loader class found — saved only (restart the game to see it)", null);
        const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        var reload = owner.GetMethod("Reload", F, Type.EmptyTypes) ?? owner.GetMethod("ReloadData", F, Type.EmptyTypes);
        if (reload != null)
        {
            reload.Invoke(null, null);
            return new Result("reload", $"{owner.Name}.{reload.Name}()", null);
        }
        var load = owner.GetMethod("Load", F, Type.EmptyTypes);
        if (load == null)
            return new Result("none", $"{owner.Name} has no Load() / Reload()", null);
        var flags = owner.GetFields(F).Where(x => x.FieldType == typeof(bool) && x.Name.Contains("loaded", StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var fl in flags)
            fl.SetValue(null, false);
        try
        {
            load.Invoke(null, null);
        }
        catch { foreach (var fl in flags) fl.SetValue(null, true); throw; }
        return new Result("reload", $"{owner.Name}.Load() ran again{(flags.Count > 0 ? $" ({string.Join(", ", flags.Select(x => x.Name))} reset)" : "")} — objects the game already holds keep their old values", null);
    }
}
