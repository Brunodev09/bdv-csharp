using System.Text;

namespace BdvEngine.Editor;

// In core (namespace kept): the C# console's eval (Dev/Eval) names nodes by these paths with or without the editor
// plugin.

/// <summary>
/// Stable, human-readable node paths: <c>views/chars/villager#3/body</c>. A segment is the node's name, plus
/// <c>#k</c> (k-th of that name, 0-based) when siblings share it. Nodes on the camera overlay layer start with
/// <c>@overlay/</c>. <c>#id:123</c> addresses a node by <see cref="SimObject.Id"/>. Paths survive hot reloads as long
/// as the code builds the same tree — that is how the editor keeps your selection across a recompile.
/// </summary>
public static class NodePaths
{
    public const string OverlayPrefix = "@overlay";

    public static string PathOf(SimObject o)
    {
        var segs = new List<string>();
        bool overlay = false;
        for (var n = o; n != null; n = n.Parent)
        {
            if (n.Parent == null)
            {
                if (n.Id == -1 || n.Name == "__overlay__")
                    overlay = true;
                else if (n.Id != 0 && n.Name != "__root__")
                    segs.Add(Segment(n));   // a detached subtree: keep its root
                break;
            }
            segs.Add(Segment(n));
        }
        segs.Reverse();
        var p = string.Join('/', segs);
        return overlay ? OverlayPrefix + "/" + p : p;
    }

    /// <summary>Name (escaped) plus <c>#k</c> when the parent has other children of the same name.</summary>
    public static string Segment(SimObject o)
    {
        var name = Escape(o.Name);
        var parent = o.Parent;
        if (parent == null)
            return name;
        int k = 0, same = 0;
        var ch = parent.Children;
        for (int i = 0; i < ch.Count; i++)
        {
            if (!string.Equals(ch[i].Name, o.Name, StringComparison.Ordinal))
                continue;
            if (ReferenceEquals(ch[i], o))
                k = same;
            same++;
        }
        return same > 1 ? $"{name}#{k}" : name;
    }

    public static SimObject? Find(World w, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        path = path.Trim();
        // the engine's own form: /root/Grove/Player, %Unique, /overlay/…
        if (path.StartsWith("/root/", StringComparison.Ordinal) || path.StartsWith("/overlay/", StringComparison.Ordinal) || path.StartsWith('%'))
            return global::BdvEngine.NodePaths.Resolve(w.Scene.Root, path);
        path = path.Trim('/');
        if (path.StartsWith("#id:", StringComparison.Ordinal) && int.TryParse(path[4..], out var id))
            return FindById(w.Scene.Root, id) ?? FindById(w.Scene.Overlay, id);
        var root = w.Scene.Root;
        if (path.StartsWith(OverlayPrefix, StringComparison.Ordinal))
        {
            root = w.Scene.Overlay;
            path = path[OverlayPrefix.Length..].TrimStart('/');
            if (path.Length == 0)
                return root;
        }
        var cur = root;
        foreach (var raw in path.Split('/'))
        {
            if (raw.Length == 0)
                continue;
            string seg = raw;
            int k = 0;
            int hash = seg.LastIndexOf('#');
            if (hash > 0 && int.TryParse(seg[(hash + 1)..], out var kk))
            {
                k = kk;
                seg = seg[..hash];
            }
            var name = Unescape(seg);
            SimObject? next = null;
            int seen = 0;
            foreach (var c in cur.Children)
            {
                if (!string.Equals(c.Name, name, StringComparison.Ordinal))
                    continue;
                if (seen++ == k)
                {
                    next = c;
                    break;
                }
            }
            if (next == null)
                return null;
            cur = next;
        }
        return ReferenceEquals(cur, root) ? null : cur;
    }

    public static SimObject? FindById(SimObject root, int id)
    {
        if (root.Id == id)
            return root;
        foreach (var c in root.Children)
        {
            var r = FindById(c, id);
            if (r != null)
                return r;
        }
        return null;
    }

    public static bool IsInScene(World w, SimObject o)
    {
        for (var n = o; n != null; n = n.Parent)
            if (ReferenceEquals(n, w.Scene.Root) || ReferenceEquals(n, w.Scene.Overlay))
                return true;
        return false;
    }

    /// <summary>The node and all its ancestors are <see cref="SimObject.Visible"/> (the renderer draws it).</summary>
    public static bool IsShown(SimObject o)
    {
        for (var n = o; n != null; n = n.Parent)
        if (!n.Visible)
            return false;
        return true;
    }

    public static bool IsAncestorOf(SimObject a, SimObject b)
    {
        for (var n = b.Parent; n != null; n = n.Parent)
        if (ReferenceEquals(n, a))
            return true;
        return false;
    }

    private static string Escape(string s)
    {
        if (s.IndexOfAny(['/', '#', '%']) < 0)
            return s;
        var sb = new StringBuilder(s.Length + 8);
        foreach (var c in s)
            sb.Append(c switch
            {
                '/' => "%2F",
                '#' => "%23",
                '%' => "%25",
                _ => c.ToString()
            });
        return sb.ToString();
    }

    private static string Unescape(string s) => s.Contains('%') ? s.Replace("%2F", "/").Replace("%23", "#").Replace("%25", "%") : s;

    public static int Count(SimObject o)
    {
        int n = 1;
        foreach (var c in o.Children)
            n += Count(c);
        return n;
    }
}
