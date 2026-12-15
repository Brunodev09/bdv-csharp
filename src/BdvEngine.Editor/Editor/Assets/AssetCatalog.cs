using System.Diagnostics;

namespace BdvEngine.Editor;

/// <summary>One asset file of the project.</summary>
internal sealed class AssetEntry
{
    public required string Path;       // absolute
    public required string Rel;        // relative to the project root, forward slashes
    public required string Name;       // file name without the asset extension ("nat_oak_v1", "brute")
    public required string FileName;   // with the extension
    public required string Ext;        // ".glb", ".res.json", …
    public required string Kind;       // model texture material audio scene prefab resource data ui font style
    public required string Dir;        // relative folder ("assets/models")
    public long Size;
    public DateTime Mtime;
    public string Search = "";         // lower-case rel path
    public string ResPath => "res://" + Rel;
}

/// <summary>A folder of the catalog with its asset count (subfolders included).</summary>
internal sealed class AssetFolder
{
    public required string Rel;
    public required string Name;
    public int Count;
    public readonly List<AssetFolder> Children = new();
}

/// <summary>
/// The project's assets: every model, texture, material, sound, scene, prefab, resource and data file under the
/// project folder (following a symlinked <c>assets/</c>), scanned on a background thread. Netherreign's ~3 000 files
/// scan in well under 100 ms; filtering is a linear pass over pre-lowered paths (10k files: &lt;1 ms).
/// </summary>
internal sealed class AssetCatalog
{
    public readonly string Root;
    public IReadOnlyList<AssetEntry> All { get; private set; } = Array.Empty<AssetEntry>();
    public Dictionary<string, int> CountByKind { get; private set; } = new();
    public AssetFolder Tree { get; private set; } = new() { Rel = "", Name = "(project)" };
    public bool Scanning => _scan is { IsCompleted: false };
    public double ScanMs
    {
        get; private set;
    }
    public int Version
    {
        get; private set;
    }
    private Task<(List<AssetEntry>, double)>? _scan;
    private Dictionary<string, AssetEntry> _byPath = new(StringComparer.Ordinal);

    public static readonly string[] Kinds = { "model", "texture", "material", "audio", "scene", "prefab", "resource", "data", "ui", "font", "style" };

    public AssetCatalog(string root)
    {
        Root = System.IO.Path.GetFullPath(root).TrimEnd('/');
    }

    public void Rescan()
    {
        if (Scanning)
            return;
        _scan = Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            var list = Scan(Root);
            return (list, sw.Elapsed.TotalMilliseconds);
        });
    }

    /// <summary>Pick up a finished scan (main thread, once per frame).</summary>
    public bool Poll()
    {
        if (_scan is not { IsCompleted: true } t)
            return false;
        _scan = null;
        if (t.IsFaulted)
        {
            Console.Error.WriteLine($"[editor] asset scan failed: {t.Exception?.InnerException?.Message}");
            return false;
        }
        var (list, ms) = t.Result;
        All = list;
        ScanMs = ms;
        _byPath = list.ToDictionary(e => e.Path, StringComparer.Ordinal);
        CountByKind = list.GroupBy(e => e.Kind).ToDictionary(g => g.Key, g => g.Count());
        Tree = BuildTree(list);
        Version++;
        return true;
    }

    /// <summary>Scan synchronously (HTTP before the first background scan landed).</summary>
    public void EnsureScanned()
    {
        if (Version > 0)
            return;
        if (_scan != null)
        {
            _scan.Wait(30_000);
            Poll();
            return;
        }
        var sw = Stopwatch.StartNew();
        _scan = Task.FromResult((Scan(Root), sw.Elapsed.TotalMilliseconds));
        Poll();
    }

    public AssetEntry? Find(string pathOrRel)
    {
        if (string.IsNullOrEmpty(pathOrRel))
            return null;
        var p = pathOrRel.StartsWith("res://", StringComparison.Ordinal) ? System.IO.Path.Combine(Root, pathOrRel[6..]) : pathOrRel;
        if (!System.IO.Path.IsPathRooted(p))
            p = System.IO.Path.Combine(Root, p);
        p = System.IO.Path.GetFullPath(p);
        return _byPath.TryGetValue(p, out var e) ? e : null;
    }

    /// <summary>Entries matching a free-text filter ("oak", "models/nat_", "t:model oak", "k:texture"), kinds and a folder.</summary>
    public List<AssetEntry> Filter(string text, ICollection<string>? kinds, string? folder)
    {
        var words = new List<string>();
        var kindSet = kinds is { Count: > 0 } ? new HashSet<string>(kinds) : null;
        foreach (var w in (text ?? "").Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if ((w.StartsWith("t:") || w.StartsWith("k:")) && w.Length > 2)
            {
                kindSet ??= new HashSet<string>();
                kindSet.Add(NormalizeKind(w[2..]));
            }
            else
                words.Add(w);
        }
        string? prefix = string.IsNullOrEmpty(folder) ? null : folder.TrimEnd('/') + "/";
        var res = new List<AssetEntry>();
        foreach (var e in All)
        {
            if (kindSet != null && !kindSet.Contains(e.Kind))
                continue;
            if (prefix != null && !e.Rel.StartsWith(prefix, StringComparison.Ordinal))
                continue;
            bool ok = true;
            foreach (var w in words)
            if (!e.Search.Contains(w, StringComparison.Ordinal))
            {
                ok = false;
                break;
            }
            if (ok)
                res.Add(e);
        }
        return res;
    }

    private static string NormalizeKind(string k) => k switch
    {
        "models" or "mesh" or "glb" => "model",
        "textures" or "tex" or "png" or "image" => "texture",
        "materials" or "mat" => "material",
        "sound" or "sounds" or "wav" or "audio" => "audio",
        "scenes" => "scene",
        "prefabs" => "prefab",
        "res" or "resources" => "resource",
        "json" => "data",
        _ => k,
    };

    // ═════════════════════════════════════════════════════════════════════

    private static readonly (string Ext, string Kind)[] ByExt =
    {
        (".scene.json", "scene"), (".prefab.json", "prefab"), (".material.json", "material"), (".res.json", "resource"),
        (".tres.json", "resource"), (".env.json", "resource"), (".ui.json", "ui"), (".glb", "model"), (".gltf", "model"),
        (".png", "texture"), (".jpg", "texture"), (".jpeg", "texture"), (".bmp", "texture"), (".tga", "texture"),
        (".wav", "audio"), (".ogg", "audio"), (".mp3", "audio"), (".ttf", "font"), (".otf", "font"), (".fnt", "font"),
        (".css", "style"), (".json", "data"),
    };

    /// <summary>(kind, extension) of an asset file, or null when the browser doesn't list it.</summary>
    public static (string Kind, string Ext)? Classify(string path)
    {
        var lower = path.ToLowerInvariant();
        foreach (var (ext, kind) in ByExt)
        {
            if (!lower.EndsWith(ext, StringComparison.Ordinal))
                continue;
            // exported material descriptions (TS MatDesc): materials/<id>.json
            if (kind == "data" && System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(lower)) == "materials")
                return ("material", ext);
            if (kind == "data" && (lower.EndsWith("/project.json") || lower.EndsWith(".deps.json") || lower.EndsWith(".runtimeconfig.json") || lower.EndsWith("launchsettings.json")))
                return null;
            return (kind, ext);
        }
        return null;
    }

    private static List<AssetEntry> Scan(string root)
    {
        var list = new List<AssetEntry>(4096);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var d = stack.Pop();
            string real;
            try
            {
                real = new DirectoryInfo(d).ResolveLinkTarget(true)?.FullName ?? d;
            }
            catch { real = d; }
            if (!visited.Add(real))
                continue;   // symlink cycles
            IEnumerable<FileInfo> files;
            DirectoryInfo[] dirs;
            try
            {
                var di = new DirectoryInfo(d);
                files = di.EnumerateFiles();
                dirs = di.GetDirectories();
            }
            catch { continue; }
            try
            {
                foreach (var fi in files)
                {
                    if (fi.Name.StartsWith('.'))
                        continue;
                    var full = System.IO.Path.Combine(d, fi.Name);
                    var rel = System.IO.Path.GetRelativePath(root, full).Replace('\\', '/');
                    var cls = Classify(rel);
                    if (cls == null)
                        continue;
                    var (kind, ext) = cls.Value;
                    var dirRel = System.IO.Path.GetDirectoryName(rel)?.Replace('\\', '/') ?? "";
                    long size = 0;
                    DateTime mt = default;
                    try
                    {
                        size = fi.Length;
                        mt = fi.LastWriteTimeUtc;
                    }
                    catch { }
                    list.Add(new AssetEntry
                    {
                        Path = full,
                        Rel = rel,
                        Name = fi.Name[..^ext.Length],
                        FileName = fi.Name,
                        Ext = ext,
                        Kind = kind,
                        Dir = dirRel,
                        Size = size,
                        Mtime = mt,
                        Search = rel.ToLowerInvariant(),
                    });
                }
            }
            catch { }
            foreach (var sub in dirs.OrderByDescending(x => x.Name, StringComparer.Ordinal))
            {
                var n = sub.Name;
                if (n.StartsWith('.') || n is "bin" or "obj" or "node_modules" or "shots" or "TestResults")
                    continue;
                stack.Push(System.IO.Path.Combine(d, n));
            }
        }
        list.Sort((a, b) => string.CompareOrdinal(a.Rel, b.Rel));
        return list;
    }

    private static AssetFolder BuildTree(List<AssetEntry> list)
    {
        var root = new AssetFolder { Rel = "", Name = "(project)" };
        var map = new Dictionary<string, AssetFolder>(StringComparer.Ordinal) { [""] = root };
        AssetFolder Get(string rel)
        {
            if (map.TryGetValue(rel, out var f))
                return f;
            int slash = rel.LastIndexOf('/');
            var parent = Get(slash < 0 ? "" : rel[..slash]);
            f = new AssetFolder { Rel = rel, Name = slash < 0 ? rel : rel[(slash + 1)..] };
            parent.Children.Add(f);
            map[rel] = f;
            return f;
        }
        foreach (var e in list)
        {
            var f = Get(e.Dir);
            for (var x = f; ;)
            {
                x.Count++;
                if (x.Rel.Length == 0)
                    break;
                int slash = x.Rel.LastIndexOf('/');
                x = map[slash < 0 ? "" : x.Rel[..slash]];
            }
        }
        void Sort(AssetFolder f)
        {
            f.Children.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
            foreach (var c in f.Children)
                Sort(c);
        }
        Sort(root);
        return root;
    }
}
