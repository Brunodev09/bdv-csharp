using System.Reflection;
using System.Text.Json.Nodes;

namespace BdvEngine.Editor;

/// <summary>
/// One data file open in the Data Tables editor: its format-preserving document (the text is the model), the schema
/// (from the game's C# classes or the resource class, else inferred), the id lists of its sibling tables, and how an
/// edit reaches the running game (<see cref="DataApply"/>).
/// </summary>
internal sealed class DataFile
{
    public readonly string Path;
    public readonly string Rel;
    public JsonDoc? Doc
    {
        get; private set;
    }
    public string SavedText { get; private set; } = "";
    public string? Error
    {
        get; private set;
    }
    public FieldSchema Schema { get; private set; } = new() { Name = "(root)" };
    public Type? ClrType
    {
        get; private set;
    }
    public double MatchScore
    {
        get; private set;
    }
    public Type? ResourceType
    {
        get; private set;
    }
    /// <summary>[wyrdmark-editor] The game's <see cref="IDataTableSource"/> that owns this file (its type, live objects, reload,
    /// JSON options, reference copy), or null.</summary>
    public IDataTableSource? Source
    {
        get; private set;
    }
    public DateTime DiskStamp
    {
        get; private set;
    }
    public int Version
    {
        get; private set;
    }
    /// <summary>Known ids per table stem ("archetype" → { ravager, … }) from this file and its siblings.</summary>
    public Dictionary<string, (string Table, HashSet<string> Ids)> IdSets { get; } = new();

    public bool Dirty => Doc != null && Doc.Text != SavedText;
    /// <summary>The file's res:// key (relative to the editor's project root; robust to /var vs /private/var).</summary>
    public string ResKey => !System.IO.Path.IsPathRooted(Rel) && !Rel.StartsWith("..", StringComparison.Ordinal) ? "res://" + Rel : ProjectPaths.Canonical(Path);
    public string Text => Doc?.Text ?? SavedText;

    public DataFile(string path, string projectRoot)
    {
        Path = System.IO.Path.GetFullPath(path);
        Rel = CreationSites.Relative(Path, projectRoot);
    }

    public void Load(EditorShell s)
    {
        SavedText = File.ReadAllText(Path);
        DiskStamp = File.GetLastWriteTimeUtc(Path);
        SetText(SavedText);
        BuildSchema(s);
        BuildIdSets();
    }

    /// <summary>Replace the in-memory text (an edit, an undo); the schema keeps its declared part.</summary>
    public void SetText(string text)
    {
        _idCols.Clear();
        try
        {
            Doc = JsonDoc.Parse(text);
            Error = null;
        }
        catch (Exception e) { Error = e.Message; Doc = null; SavedText = text; }
        Version++;
    }

    public void Save()
    {
        if (Doc == null)
            return;
        var tmp = Path + ".tmp";
        File.WriteAllText(tmp, Doc.Text);
        File.Move(tmp, Path, overwrite: true);
        SavedText = Doc.Text;
        DiskStamp = File.GetLastWriteTimeUtc(Path);
        try
        {
            Resources.Stamp(ResKey);
        }
        catch { }   // our own write: the resource watcher doesn't reload it again
    }

    /// <summary>Did the file change on disk behind our back (another editor, git)?</summary>
    public bool ChangedOnDisk()
    {
        try
        {
            return File.GetLastWriteTimeUtc(Path) != DiskStamp;
        }
        catch { return false; }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  schema
    // ═════════════════════════════════════════════════════════════════════

    private void BuildSchema(EditorShell s)
    {
        ClrType = null;
        ResourceType = null;
        MatchScore = 0;
        Source = null;
        var root = Doc?.Root;
        if (root == null)
        {
            Schema = new FieldSchema { Name = "(root)" };
            return;
        }
        FieldSchema? declared = null;
        // [wyrdmark-editor] a game data source that knows the file: its declared C# type wins over the key-matching guess
        Type? sourceType = null;
        foreach (var src in s.WorldTools.DataSources)
        {
            Type? t = null;
            try
            {
                t = src.FileType(Path);
            }
            catch { }
            bool inFolder = false;
            try
            {
                inFolder = src.Folders.Any(d => Path.StartsWith(System.IO.Path.GetFullPath(d).TrimEnd('/') + "/", StringComparison.Ordinal));
            }
            catch { }
            if (t != null || inFolder)
            {
                Source = src;
                sourceType = t;
                break;
            }
        }
        // a standard project's resource: { "type": "EnemyStats", … }
        if (root.Kind == JKind.Object && root.Get("type") is { Kind: JKind.String } tn && ClassDB.FindType(tn.Str!, typeof(Resource)) is { } rt)
        {
            ResourceType = rt;
            declared = new FieldSchema { Name = "(root)", Kind = "object", Clr = rt, Props = new(StringComparer.OrdinalIgnoreCase), Order = new() };
            declared.Props["type"] = new FieldSchema { Name = "type", Kind = "string", Tooltip = "The Resource class (ClassDB name)" };
            declared.Order.Add("type");
            foreach (var e in ClassDB.ExportsOf(rt))
            {
                var f = DataSchemas.FromType(e.Key, e.Type, e.Member);
                if (e.Min is { } mn)
                    f.Min = mn;
                if (e.Max is { } mx)
                    f.Max = mx;
                if (e.Step > 0)
                    f.Step = e.Step;
                if (e.EnumNames != null)
                {
                    f.Kind = "enum";
                    f.Choices = e.EnumNames;
                    f.ChoicesExclusive = true;
                    f.ChoicesFrom = $"enum {e.Type.Name}";
                }
                if (e.Kind == ExportKind.Resource)
                {
                    f.Kind = "string";
                    f.Tooltip = (e.Tooltip ?? "") + " (res:// path)";
                }
                f.Tooltip ??= e.Tooltip;
                if (e.Default != null)
                    f.Tooltip = (f.Tooltip != null ? f.Tooltip + "\n" : "") + $"default: {ExportJsonDefault(e)}";
                declared.Props[e.Key] = f;
                declared.Order.Add(e.Key);
            }
        }
        else if (sourceType != null)
        {
            ClrType = sourceType;
            MatchScore = 1;
            var t = DataSchemas.FromType("(root)", sourceType);
            declared = root.Kind == JKind.Array ? new FieldSchema { Name = "(root)", Kind = "array", Element = t } : t;
        }
        else if (GameTypes(s) is { Count: > 0 } types)
        {
            IReadOnlyCollection<string> keys = root.Kind == JKind.Object ? root.Props!.Select(p => p.Key).ToList()
                : root.Kind == JKind.Array ? root.Items!.Where(i => i.Kind == JKind.Object).SelectMany(i => i.Props!.Select(p => p.Key)).Distinct().ToList()
                : Array.Empty<string>();
            if (DataSchemas.MatchType(types, keys) is { } m)
            {
                ClrType = m.Type;
                MatchScore = m.Score;
                var t = DataSchemas.FromType("(root)", m.Type);
                declared = root.Kind == JKind.Array ? new FieldSchema { Name = "(root)", Kind = "array", Element = t } : t;
            }
        }
        Schema = DataSchemas.Infer("(root)", root, declared);
        Columns(root, Schema);
    }

    private static string ExportJsonDefault(ExportInfo e) => e.Default switch
    {
        null => "null",
        float f => f.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
        double d => d.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
        _ => e.Default.ToString() ?? "",
    };

    /// <summary>Suggested choices for string columns of every table under <paramref name="n"/>.</summary>
    private static void Columns(JNode n, FieldSchema f, int depth = 0)
    {
        if (depth > 8)
            return;
        IEnumerable<JNode>? rows = n.Kind == JKind.Array ? n.Items : n.Kind == JKind.Object && f.Kind == "map" ? n.Props!.Select(p => p.Value) : null;
        if (rows != null && f.Element != null)
        {
            var list = rows.ToList();
            if (f.Element.Props != null)
                foreach (var (key, col) in f.Element.Props)
                    DataSchemas.ColumnChoices(col, list.Select(r => r.Kind == JKind.Object ? r.Get(key) : null));
            foreach (var r in list.Take(50))
                Columns(r, f.Element, depth + 1);
        }
        else if (n.Kind == JKind.Object && f.Props != null)
            foreach (var p in n.Props!)
            if (f.Props.TryGetValue(p.Key, out var pf))
                Columns(p.Value, pf, depth + 1);
    }

    private static List<Type>? _gameTypes;
    private static Assembly? _gameAsm;
    private static List<Type> GameTypes(EditorShell s)
    {
        Assembly asm;
        try
        {
            asm = s.Game.GameAssembly;
        }
        catch { return new List<Type>(); }
        // [wyrdmark-editor] every game assembly (a split game's *.Sim library holds its data classes; a sketch's own assembly)
        var asms = s.WorldTools.GameAssemblies;
        if (asms.Count == 0)
            return new List<Type>();
        asm = asms[0];
        if (_gameTypes != null && _gameAsm == asm)
            return _gameTypes;
        var all = new List<Type>();
        foreach (var a in asms)
        {
            try
            {
                all.AddRange(a.GetTypes());
            }
            catch (ReflectionTypeLoadException e) { all.AddRange(e.Types.Where(t => t != null)!); }
            catch { }
        }
        var types = all.ToArray();
        _gameAsm = asm;
        _gameTypes = types.Where(t => t.IsClass && !t.IsAbstract && !t.Name.StartsWith('<') && !t.IsGenericTypeDefinition
                                       && !typeof(Delegate).IsAssignableFrom(t) && !typeof(Exception).IsAssignableFrom(t)).ToList();
        return _gameTypes;
    }

    /// <summary>The schema at a path (array/map element schemas for indices).</summary>
    public FieldSchema? SchemaAt(IReadOnlyList<JSeg> path)
    {
        FieldSchema? f = Schema;
        foreach (var seg in path)
        {
            if (f == null)
                return null;
            if (f.Kind is "array" or "map")
                f = f.Element;
            else if (seg.Key != null && f.Props != null && f.Props.TryGetValue(seg.Key, out var p))
                f = p;
            else if (seg.Id != null && f.Props != null && f.Props.TryGetValue(seg.Id, out var p2))
                f = p2;
            else
                return null;
        }
        return f;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  ids of sibling tables (choices for matching columns)
    // ═════════════════════════════════════════════════════════════════════

    private void BuildIdSets()
    {
        IdSets.Clear();
        var dir = System.IO.Path.GetDirectoryName(Path)!;
        IEnumerable<string> files;
        try
        {
            files = Directory.GetFiles(dir, "*.json").Take(40);
        }
        catch { files = new[] { Path }; }
        foreach (var f in files)
        {
            JsonDoc? d = null;
            try
            {
                d = f == Path ? Doc : new FileInfo(f).Length < 2_000_000 ? JsonDoc.Parse(File.ReadAllText(f)) : null;
            }
            catch { }
            if (d?.Root is not { Kind: JKind.Object } root)
                continue;
            foreach (var p in root.Props!)
            {
                HashSet<string>? ids = null;
                var v = p.Value;
                if (v.Kind == JKind.Array && v.Items!.Count > 0 && v.Items.All(i => i.Kind == JKind.Object) && v.Items.All(i => i.Id != null))
                    ids = v.Items.Select(i => i.Id!).ToHashSet();
                else if (v.Kind == JKind.Array && v.Items!.Count > 1 && v.Items.All(i => i.Kind == JKind.String))
                    ids = v.Items.Select(i => i.Str!).ToHashSet();
                else if (v.Kind == JKind.Object && v.Props!.Count > 1 && v.Props.All(x => x.Value.Kind == JKind.Object))
                    ids = v.Props.Select(x => x.Key).ToHashSet();
                if (ids == null || ids.Count == 0)
                    continue;
                var stem = Stem(p.Key);
                if (stem.Length < 3 || IdSets.ContainsKey(stem))
                    continue;
                IdSets[stem] = ($"{System.IO.Path.GetFileName(f)} › {p.Key}", ids);
            }
        }
    }

    /// <summary>"ARCHETYPE_LIST" / "CLASS_DEFS" / "SPELL_IDS" / "TALENTS" → "archetype" / "class" / "spell" / "talent".</summary>
    public static string Stem(string key)
    {
        var k = key.ToLowerInvariant();
        foreach (var suf in new[] { "_list", "_defs", "_def", "_ids", "_names", "_kinds", "list", "defs" })
            if (k.EndsWith(suf, StringComparison.Ordinal) && k.Length > suf.Length + 2)
            {
                k = k[..^suf.Length];
                break;
            }
        if (k.EndsWith("ies", StringComparison.Ordinal))
            k = k[..^3] + "y";
        else if (k.EndsWith('s') && !k.EndsWith("ss", StringComparison.Ordinal))
            k = k[..^1];
        return k;
    }

    /// <summary>Known ids for a column name ("archetype", "requires", "classId", "talent"), or null. Only when the
    /// column agrees with the id list (70 % of its values are ids of it): a "class" column of weapon classes is not
    /// a list of character classes.</summary>
    public (string Table, HashSet<string> Ids)? IdsFor(string column)
    {
        if (_idCols.TryGetValue(column, out var cached))
            return cached;
        var c = column.ToLowerInvariant();
        foreach (var suf in new[] { "_id", "id", "ids", "_ids" })
        if (c.EndsWith(suf, StringComparison.Ordinal) && c.Length > suf.Length + 2)
        {
            c = c[..^suf.Length];
            break;
        }
        c = Stem(c);
        (string, HashSet<string>)? r = null;
        if (IdSets.TryGetValue(c, out var v) && Doc != null)
        {
            int n = 0, hit = 0;
            void Walk(JNode x, int depth)
            {
                if (depth > 12 || n > 2000)
                    return;
                if (x.Kind == JKind.Object)
                    foreach (var p in x.Props!)
                    {
                        if (p.Key == column && p.Value.Kind == JKind.String)
                        {
                            n++;
                            if (v.Ids.Contains(p.Value.Str!))
                                hit++;
                        }
                        else if (p.Key == column && p.Value.Kind == JKind.Array)
                        foreach (var i in p.Value.Items!)
                        if (i.Kind == JKind.String)
                        {
                            n++;
                            if (v.Ids.Contains(i.Str!))
                                hit++;
                        }
                        Walk(p.Value, depth + 1);
                    }
                else if (x.Kind == JKind.Array)
                foreach (var i in x.Items!)
                    Walk(i, depth + 1);
            }
            Walk(Doc.Root, 0);
            if (n > 0 && hit >= n * 0.7)
                r = v;
        }
        _idCols[column] = r;
        return r;
    }
    private readonly Dictionary<string, (string Table, HashSet<string> Ids)?> _idCols = new();
}
