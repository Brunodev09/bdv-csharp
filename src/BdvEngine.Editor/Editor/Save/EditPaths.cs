// [editor-save] Member paths of inspector edits, relative to their node.
using System.Runtime.CompilerServices;

namespace BdvEngine.Editor;

/// <summary>
/// Where an edited value lives, as a member path from its node (<c>Transform.Position</c>, <c>MeshComponent.Material.Color</c>,
/// <c>LightComponent.Intensity</c>, <c>Enemy#1.Speed</c>): the form <c>/editor/set</c> takes and saved overrides store. Found by
/// walking from the node's transform, scripts and components through plain reference members (three levels deep).
/// </summary>
internal static class EditPaths
{
    private sealed class Box
    {
        public string? Path;
    }
    private static readonly ConditionalWeakTable<SimObject, ConditionalWeakTable<object, Box>> _cache = new();

    /// <summary>The path of <paramref name="target"/> under <paramref name="node"/> ("" = the node itself), or null.</summary>
    public static string? PathTo(EditorShell s, SimObject node, object target)
    {
        if (ReferenceEquals(target, node))
            return "";
        if (ReferenceEquals(target, node.Transform))
            return "Transform";
        var per = _cache.GetOrCreateValue(node);
        if (per.TryGetValue(target, out var box) && box.Path != null && Check(s, node, box.Path, target))
            return box.Path;
        var path = Search(s, node, target);
        per.AddOrUpdate(target, new Box { Path = path });
        return path;
    }

    private static bool Check(EditorShell s, SimObject node, string path, object target)
    {
        try
        {
            return ReferenceEquals(MemberPath.Resolve(s, node, path).Get(), target);
        }
        catch { return false; }
    }

    private static string? Search(EditorShell s, SimObject node, object target)
    {
        var roots = new List<(object O, string Path)>();
        var counts = new Dictionary<string, int>();
        foreach (var sc in s.Model.Scripts(node))
        {
            var tn = sc.Instance.GetType().Name;
            counts.TryGetValue(tn, out var k);
            counts[tn] = k + 1;
            var p = k == 0 ? tn : $"{tn}#{k}";
            if (ReferenceEquals(sc.Instance, target))
                return p;
            roots.Add((sc.Instance, p));
        }
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance) { node, node.Transform };
        var frontier = roots;
        for (int depth = 0; depth < 3 && frontier.Count > 0; depth++)
        {
            var next = new List<(object, string)>();
            foreach (var (o, p) in frontier)
            {
                if (!seen.Add(o))
                    continue;
                foreach (var m in MemberCache.For(o.GetType()))
                {
                    // (computed getters are skipped — they may do work — except a component's material, which is what they hold)
                    if ((!m.IsPlain && !typeof(Material).IsAssignableFrom(m.Type)) || m.IsStatic || m.Type.IsValueType || m.Type == typeof(string) || typeof(Delegate).IsAssignableFrom(m.Type)
                        || typeof(SimObject).IsAssignableFrom(m.Type) || typeof(System.Collections.IEnumerable).IsAssignableFrom(m.Type))
                        continue;
                    object? v;
                    try
                    {
                        v = m.Get(o);
                    }
                    catch { continue; }
                    if (v == null)
                        continue;
                    if (ReferenceEquals(v, target))
                        return $"{p}.{m.Name}";
                    if (!v.GetType().IsValueType)
                        next.Add((v, $"{p}.{m.Name}"));
                }
            }
            frontier = next;
        }
        return null;
    }

    /// <summary>The canonical path of a member of <paramref name="target"/> (or of a path typed by hand), plus its accessor.
    /// A member of a struct (<c>Transform.Position.Y</c>) becomes the struct (<c>Transform.Position</c>): saved values are whole.</summary>
    public static (string Path, MemberPath.Accessor Accessor)? Canonical(EditorShell s, SimObject node, object? target, string member, string? typedPath)
    {
        string? path = null;
        if (target != null && !target.GetType().IsValueType && member.Length > 0 && PathTo(s, node, target) is { } owner)
            path = owner.Length == 0 ? member : $"{owner}.{member}";
        else if (typedPath != null)
        {
            path = typedPath;
            try
            {
                var acc = MemberPath.Resolve(s, node, path);
                // "material.Color" → "MeshComponent.Material.Color": rebuild from the owning object when it is a reference
                if (acc.Key is ITuple { Length: 2 } k && k[0] is { } o && k[1] is string m)
                {
                    if (!o.GetType().IsValueType && PathTo(s, node, o) is { } op)
                        path = op.Length == 0 ? m : $"{op}.{m}";
                    else if (o.GetType().IsValueType && path.LastIndexOf('.') is var dot and > 0)
                        return Canonical(s, node, null, "", path[..dot]);
                }
            }
            catch { }
        }
        if (path == null)
            return null;
        try
        {
            return (path, MemberPath.Resolve(s, node, path));
        }
        catch { return null; }
    }
}
