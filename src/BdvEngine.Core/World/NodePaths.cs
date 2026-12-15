namespace BdvEngine;

/// <summary>Node path resolution (see <see cref="SimObject.GetNode(string)"/>).</summary>
public static class NodePaths
{
    public static SimObject? Resolve(SimObject from, string path)
    {
        if (string.IsNullOrEmpty(path) || path == ".")
            return from;
        SimObject? cur = from;
        var segs = path.Split('/');
        int i = 0;
        if (path[0] == '/')
        {
            // absolute: /root/… (or /overlay/…); "/Main" is accepted as /root/Main
            var top = from;
            while (top.Parent != null)
                top = top.Parent;
            var scene = from.Scene;
            i = 1;
            if (segs.Length > 1 && segs[1] == "overlay" && scene != null)
            {
                cur = scene.Overlay;
                i = 2;
            }
            else
            {
                cur = scene?.Root ?? top;
                if (segs.Length > 1 && segs[1] == "root")
                    i = 2;
            }
        }
        else if (path[0] == '%')
        {
            var name = segs[0][1..];
            cur = FindUnique(from, name);
            if (cur == null)
                return null;
            i = 1;
        }
        for (; i < segs.Length && cur != null; i++)
        {
            var seg = segs[i];
            if (seg.Length == 0 || seg == ".")
                continue;
            if (seg == "..")
            {
                cur = cur.Parent;
                continue;
            }
            cur = Child(cur, seg);
        }
        return cur;
    }

    /// <summary>A child by path segment: exact name first, then <c>name[i]</c> (i-th child with that name).</summary>
    public static SimObject? Child(SimObject parent, string seg)
    {
        foreach (var c in parent.Children)
        if (c.Name == seg)
            return c;
        int lb = seg.LastIndexOf('[');
        if (lb > 0 && seg.EndsWith(']') && int.TryParse(seg[(lb + 1)..^1], out var idx))
        {
            var name = seg[..lb];
            int k = 0;
            foreach (var c in parent.Children)
                if (c.Name == name && k++ == idx)
                    return c;
        }
        return null;
    }

    /// <summary>The node marked <see cref="SimObject.UniqueNameInOwner"/> with this name in <paramref name="from"/>'s scene.</summary>
    public static SimObject? FindUnique(SimObject from, string name)
    {
        // the scene root: a node that is itself a scene root, else its owner
        var root = from.SceneFilePath != null ? from : from.Owner ?? from;
        // A node inside an instance looks in its own scene (the instance); a scene root looks in itself.
        foreach (var n in root.Descendants(includeSelf: false))
            if (n.UniqueNameInOwner && n.Name == name && ReferenceEquals(n.Owner, root))
                return n;
        // looser fallback for code-built trees without owners
        foreach (var n in root.Descendants(includeSelf: false))
            if (n.UniqueNameInOwner && n.Name == name)
                return n;
        return null;
    }

    /// <summary>The error message for a path that didn't resolve: how far it got and what was there.</summary>
    public static string Explain(SimObject from, string path)
    {
        SimObject? cur = from;
        var segs = path.Split('/');
        string reached = from.GetPath();
        string? failed = null;
        if (path.StartsWith('/') || path.StartsWith('%'))
            return $"GetNode(\"{path}\") from {from.GetPath()}: not found.";
        foreach (var seg in segs)
        {
            if (seg.Length == 0 || seg == ".")
                continue;
            var next = seg == ".." ? cur!.Parent : Child(cur!, seg);
            if (next == null)
            {
                failed = seg;
                break;
            }
            cur = next;
            reached = cur.GetPath();
        }
        var kids = cur == null ? "" : string.Join(", ", cur.Children.Take(20).Select(c => c.PathSegment));
        return $"GetNode(\"{path}\") from {from.GetPath()}: no '{failed}' under {reached} (children: {(kids.Length == 0 ? "none" : kids)}).";
    }

    /// <summary>Glob match with <c>*</c> and <c>?</c> (case-sensitive, like node names).</summary>
    public static bool Wildcard(string text, string pattern)
    {
        if (pattern == "*")
            return true;
        if (pattern.IndexOfAny(new[] { '*', '?' }) < 0)
            return text == pattern;
        int t = 0, p = 0, star = -1, mark = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || pattern[p] == text[t]))
            {
                t++;
                p++;
            }
            else if (p < pattern.Length && pattern[p] == '*')
            {
                star = p++;
                mark = t;
            }
            else if (star >= 0)
            {
                p = star + 1;
                t = ++mark;
            }
            else
                return false;
        }
        while (p < pattern.Length && pattern[p] == '*')
            p++;
        return p == pattern.Length;
    }
}
