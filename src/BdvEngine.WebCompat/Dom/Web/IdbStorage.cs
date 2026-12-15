using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BdvEngine.Js;

namespace BdvEngine.Dom;

/// <summary>One stored record: its key and the structured-clone JSON of its value (loaded lazily from its file).</summary>
internal sealed class IdbRecord
{
    public IdbKey Key = null!;
    public byte[]? Bytes;
    /// <summary>File name inside the database folder, null while the value is not on disk yet.</summary>
    public string? File;
}

internal sealed class IdbIndexData
{
    public string Name = "";
    public object KeyPath = "";        // string or string[]
    public bool Unique, MultiEntry;
    /// <summary>(index key, primary key), sorted by index key then primary key.</summary>
    public readonly List<(IdbKey ik, IdbKey pk)> Entries = new();
    public bool Deleted;

    public int Find(IdbKey ik, IdbKey pk)
    {
        int lo = 0, hi = Entries.Count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            int c = Entries[mid].ik.CompareTo(ik);
            if (c == 0)
                c = Entries[mid].pk.CompareTo(pk);
            if (c == 0)
                return mid;
            if (c < 0)
                lo = mid + 1;
            else
                hi = mid - 1;
        }
        return ~lo;
    }
    public void Add(IdbKey ik, IdbKey pk)
    {
        int i = Find(ik, pk);
        if (i < 0)
            Entries.Insert(~i, (ik, pk));
    }
    public void Remove(IdbKey ik, IdbKey pk)
    {
        int i = Find(ik, pk);
        if (i >= 0)
            Entries.RemoveAt(i);
    }
    public bool HasKey(IdbKey ik)
    {
        int i = FirstAtOrAfter(ik);
        return i < Entries.Count && Entries[i].ik.Equals(ik);
    }
    /// <summary>First entry whose index key is ≥ <paramref name="ik"/>.</summary>
    public int FirstAtOrAfter(IdbKey ik)
    {
        int lo = 0, hi = Entries.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (Entries[mid].ik.CompareTo(ik) < 0)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }
}

internal sealed class IdbStoreData
{
    public string Name = "";
    public object? KeyPath;            // null, string or string[]
    public bool AutoIncrement;
    public double KeyGen = 1;
    /// <summary>Sorted by key.</summary>
    public readonly List<IdbRecord> Records = new();
    public readonly List<IdbIndexData> Indexes = new();
    public bool Deleted;

    public int Find(IdbKey k)
    {
        int lo = 0, hi = Records.Count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            int c = Records[mid].Key.CompareTo(k);
            if (c == 0)
                return mid;
            if (c < 0)
                lo = mid + 1;
            else
                hi = mid - 1;
        }
        return ~lo;
    }
    public IdbIndexData? Index(string name) => Indexes.FirstOrDefault(i => i.Name == name);
}

/// <summary>An IndexedDB database's data (shared by all its connections) and its folder on disk:
/// <c>meta.json</c> (version, stores, key generators, record keys → files, index entries) + one file per record value.</summary>
internal sealed class IdbDatabaseData
{
    public string Name = "";
    public double Version;
    /// <summary>False until the first successful open (a version-0 database does not exist).</summary>
    public bool Exists;
    public readonly List<IdbStoreData> Stores = new();
    public string? Dir;
    public int NextFile = 1;
    public readonly List<IDBDatabase> Connections = new();
    public readonly List<IDBTransaction> Transactions = new();     // created, not finished, in creation order
    public readonly List<string> Orphans = new();                   // files to delete after the next metadata write
    public bool Dirty;
    // open / delete requests on this name run one after the other
    public readonly Queue<Action> Ops = new();
    public bool OpRunning;
    public Action? WaitingForClose;

    public IdbStoreData? Store(string name) => Stores.FirstOrDefault(s => s.Name == name && !s.Deleted);
}

/// <summary>Where and how IndexedDB keeps its databases.</summary>
internal static class IdbStorage
{
    private static readonly Dictionary<string, IdbDatabaseData> _dbs = new(StringComparer.Ordinal);

    public static string Root => IDBFactory.directory ?? DefaultRoot();

    internal static string DefaultRoot()
    {
        var env = Environment.GetEnvironmentVariable("BDV_INDEXEDDB_DIR");
        if (!string.IsNullOrEmpty(env))
            return env;
        string project = Project.IsLoaded && !string.IsNullOrWhiteSpace(Project.Settings.Name) ? Project.Settings.Name
            : System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name ?? "default";
        project = string.Concat(project.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_'));
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".bdv-data", project, "indexeddb");
    }

    /// <summary>Folder name of a database: the name made filename-safe plus a hash of the exact name (case-insensitive file
    /// systems keep "Saves" and "saves" apart).</summary>
    public static string DirName(string name)
    {
        var sb = new StringBuilder();
        foreach (char c in name)
        {
            if (sb.Length >= 48)
                break;
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? char.ToLowerInvariant(c) : '_');
        }
        var hash = SHA1.HashData(Encoding.UTF8.GetBytes(name));
        return sb + "-" + Convert.ToHexString(hash, 0, 4).ToLowerInvariant();
    }

    public static IdbDatabaseData Get(string name)
    {
        lock (_dbs)
            return GetLocked(name);
    }
    private static IdbDatabaseData GetLocked(string name)
    {
        if (_dbs.TryGetValue(name, out var db))
            return db;
        db = new IdbDatabaseData { Name = name };
        if (IDBFactory.persistent)
        {
            db.Dir = Path.Combine(Root, DirName(name));
            MigrateLegacy(name, db.Dir);
            try
            {
                Load(db);
            }
            catch (Exception e) { System.Console.Error.WriteLine($"[indexeddb] could not read '{name}' ({db.Dir}): {e.Message}"); }
        }
        _dbs[name] = db;
        return db;
    }

    public static void Forget(string name)
    {
        lock (_dbs)
            _dbs.Remove(name);
    }

    /// <summary>Where an older build kept this page's databases (the web host's pages shared one folder, the runner's
    /// <c>~/.bdv-data/TsnetRunner/indexeddb</c>; now each origin has its own). A database the new folder lacks is copied
    /// from there the first time it is opened, so saves made before survive.</summary>
    internal static string? LegacyRoot;
    private static void MigrateLegacy(string name, string dir)
    {
        if (LegacyRoot == null || Directory.Exists(dir))
            return;
        var old = Path.Combine(LegacyRoot, DirName(name));
        if (Path.GetFullPath(old) == Path.GetFullPath(dir) || !File.Exists(Path.Combine(old, "meta.json")))
            return;
        try
        {
            foreach (var f in Directory.GetFiles(old, "*", SearchOption.AllDirectories))
            {
                var to = Path.Combine(dir, Path.GetRelativePath(old, f));
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(f, to, false);
            }
        }
        catch (Exception e) { System.Console.Error.WriteLine($"[indexeddb] could not copy '{name}' from {old}: {e.Message}"); }
    }

    /// <summary>Drop every cached database (tests: re-read from disk / switch the directory).</summary>
    public static void Reset()
    {
        lock (_dbs)
            _dbs.Clear();
    }

    public static IEnumerable<(string name, double version)> List()
    {
        var seen = new HashSet<string>();
        foreach (var db in _dbs.Values)
        if (db.Exists)
        {
            seen.Add(db.Name);
            yield return (db.Name, db.Version);
        }
        if (!IDBFactory.persistent || !Directory.Exists(Root))
            yield break;
        foreach (var dir in Directory.GetDirectories(Root))
        {
            var meta = Path.Combine(dir, "meta.json");
            if (!File.Exists(meta))
                continue;
            string? n = null;
            double v = 0;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(meta));
                n = doc.RootElement.GetProperty("name").GetString();
                v = doc.RootElement.GetProperty("version").GetDouble();
            }
            catch { continue; }
            if (n != null && seen.Add(n))
                yield return (n, v);
        }
    }

    // ── load ──────────────────────────────────────────────────────────────────────────────────

    private static void Load(IdbDatabaseData db)
    {
        var meta = Path.Combine(db.Dir!, "meta.json");
        if (!File.Exists(meta))
            return;
        using var doc = JsonDocument.Parse(File.ReadAllBytes(meta), new JsonDocumentOptions { MaxDepth = 1024 });
        var r = doc.RootElement;
        db.Version = r.GetProperty("version").GetDouble();
        db.Exists = db.Version > 0;
        db.NextFile = r.TryGetProperty("nextFile", out var nf) ? nf.GetInt32() : 1;
        foreach (var se in r.GetProperty("stores").EnumerateArray())
        {
            var s = new IdbStoreData
            {
                Name = se.GetProperty("name").GetString()!,
                KeyPath = ReadKeyPath(se.GetProperty("keyPath")),
                AutoIncrement = se.GetProperty("autoIncrement").GetBoolean(),
                KeyGen = se.GetProperty("keyGen").GetDouble(),
            };
            foreach (var re in se.GetProperty("records").EnumerateArray())
                s.Records.Add(new IdbRecord { Key = IdbKey.Read(re[0]), File = re[1].GetString() });
            s.Records.Sort((a, b) => a.Key.CompareTo(b.Key));
            if (se.TryGetProperty("indexes", out var ixs))
                foreach (var ie in ixs.EnumerateArray())
                {
                    var ix = new IdbIndexData
                    {
                        Name = ie.GetProperty("name").GetString()!,
                        KeyPath = ReadKeyPath(ie.GetProperty("keyPath"))!,
                        Unique = ie.GetProperty("unique").GetBoolean(),
                        MultiEntry = ie.GetProperty("multiEntry").GetBoolean(),
                    };
                    foreach (var en in ie.GetProperty("entries").EnumerateArray())
                        ix.Entries.Add((IdbKey.Read(en[0]), IdbKey.Read(en[1])));
                    ix.Entries.Sort((a, b) => { int c = a.ik.CompareTo(b.ik); return c != 0 ? c : a.pk.CompareTo(b.pk); });
                    s.Indexes.Add(ix);
                }
            db.Stores.Add(s);
        }
    }

    private static object? ReadKeyPath(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString(),
        JsonValueKind.Array => e.EnumerateArray().Select(x => x.GetString()!).ToArray(),
        _ => null,
    };

    public static byte[] ValueBytes(IdbDatabaseData db, IdbRecord r)
    {
        if (r.Bytes != null)
            return r.Bytes;
        if (r.File == null || db.Dir == null)
            throw new DOMException("The record's value is missing.", "UnknownError");
        try
        {
            return r.Bytes = File.ReadAllBytes(Path.Combine(db.Dir, r.File));
        }
        catch (Exception e) { throw new DOMException("Could not read the record's value: " + e.Message, "UnknownError"); }
    }

    // ── save ──────────────────────────────────────────────────────────────────────────────────

    /// <summary>Write what a committed transaction changed: new record files first, then the metadata (atomically), then
    /// delete the files no record refers to any more.</summary>
    public static void Save(IdbDatabaseData db)
    {
        if (!db.Dirty)
            return;
        db.Dirty = false;
        if (!IDBFactory.persistent || db.Dir == null)
        {
            db.Orphans.Clear();
            return;
        }
        Directory.CreateDirectory(db.Dir);
        foreach (var s in db.Stores)
            foreach (var r in s.Records)
                if (r.File == null && r.Bytes != null)
                {
                    r.File = "r" + db.NextFile++ + ".json";
                    File.WriteAllBytes(Path.Combine(db.Dir, r.File), r.Bytes);
                }
        var buf = new System.Buffers.ArrayBufferWriter<byte>(4096);
        using (var w = new Utf8JsonWriter(buf, new JsonWriterOptions { Indented = false }))
        {
            w.WriteStartObject();
            w.WriteNumber("format", 1);
            w.WriteString("name", db.Name);
            w.WriteNumber("version", db.Version);
            w.WriteNumber("nextFile", db.NextFile);
            w.WriteStartArray("stores");
            foreach (var s in db.Stores)
            {
                w.WriteStartObject();
                w.WriteString("name", s.Name);
                w.WritePropertyName("keyPath");
                WriteKeyPath(w, s.KeyPath);
                w.WriteBoolean("autoIncrement", s.AutoIncrement);
                w.WriteNumber("keyGen", s.KeyGen);
                w.WriteStartArray("records");
                foreach (var r in s.Records)
                {
                    w.WriteStartArray();
                    r.Key.Write(w);
                    w.WriteStringValue(r.File);
                    w.WriteEndArray();
                }
                w.WriteEndArray();
                w.WriteStartArray("indexes");
                foreach (var ix in s.Indexes)
                {
                    w.WriteStartObject();
                    w.WriteString("name", ix.Name);
                    w.WritePropertyName("keyPath");
                    WriteKeyPath(w, ix.KeyPath);
                    w.WriteBoolean("unique", ix.Unique);
                    w.WriteBoolean("multiEntry", ix.MultiEntry);
                    w.WriteStartArray("entries");
                    foreach (var (ik, pk) in ix.Entries)
                    {
                        w.WriteStartArray();
                        ik.Write(w);
                        pk.Write(w);
                        w.WriteEndArray();
                    }
                    w.WriteEndArray();
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        var meta = Path.Combine(db.Dir, "meta.json");
        var tmp = meta + ".tmp";
        File.WriteAllBytes(tmp, buf.WrittenSpan.ToArray());
        File.Move(tmp, meta, overwrite: true);
        foreach (var f in db.Orphans)
        {
            try
            {
                File.Delete(Path.Combine(db.Dir, f));
            }
            catch { }
        }
        db.Orphans.Clear();
    }

    private static void WriteKeyPath(Utf8JsonWriter w, object? kp)
    {
        switch (kp)
        {
            case string s:
                w.WriteStringValue(s);
                break;
            case string[] a:
                w.WriteStartArray();
                foreach (var x in a)
                    w.WriteStringValue(x);
                w.WriteEndArray();
                break;
            default:
                w.WriteNullValue();
                break;
        }
    }

    public static void DeleteFromDisk(IdbDatabaseData db)
    {
        if (db.Dir != null && Directory.Exists(db.Dir))
        {
            try
            {
                Directory.Delete(db.Dir, recursive: true);
            }
            catch (Exception e) { System.Console.Error.WriteLine($"[indexeddb] could not delete {db.Dir}: {e.Message}"); }
        }
    }

    // ── key paths ─────────────────────────────────────────────────────────────────────────────

    /// <summary>A valid key path: "" or identifiers joined by dots, or a non-empty array of those.</summary>
    public static bool ValidKeyPath(object? kp) => kp switch
    {
        string s => ValidPathString(s),
        string[] a => a.Length > 0 && a.All(ValidPathString),
        _ => false,
    };
    private static bool ValidPathString(string s)
    {
        if (s.Length == 0)
            return true;
        foreach (var part in s.Split('.'))
        {
            if (part.Length == 0 || !(char.IsLetter(part[0]) || part[0] is '_' or '$'))
                return false;
            foreach (char c in part)
            if (!(char.IsLetterOrDigit(c) || c is '_' or '$'))
                return false;
        }
        return true;
    }

    /// <summary>A key path argument as given by the caller (string, string[] / JS array of strings) → string or string[].</summary>
    public static object? NormalizeKeyPath(object? kp) => kp switch
    {
        null or JsNull => null,
        string s => s,
        string[] a => a,
        IEnumerable<string> e => e.ToArray(),
        Js.IJsArray ja => Enumerable.Range(0, ja.Count).Select(i => Js.Js.ToStr(ja.GetBoxed(i))).ToArray(),
        _ => Js.Js.ToStr(kp),
    };

    /// <summary>"evaluate a key path on a value" over a clone tree or JS values; <c>found=false</c> when a step is missing.</summary>
    public static object? Evaluate(object? value, object keyPath, out bool found)
    {
        if (keyPath is string[] arr)
        {
            var n = new StructuredClone.ArrNode();
            foreach (var p in arr)
            {
                var v = Evaluate(value, p, out found);
                if (!found)
                    return null;
                n.Items.Add(v);
            }
            found = true;
            return n;
        }
        string path = (string)keyPath;
        found = true;
        if (path.Length == 0)
            return value;
        object? cur = value;
        foreach (var id in path.Split('.'))
        {
            switch (cur)
            {
                case string s when id == "length":
                    cur = (double)s.Length;
                    continue;
                case StructuredClone.ArrNode an when id == "length":
                    cur = (double)an.Items.Count;
                    continue;
                case Js.IJsArray ja when id == "length":
                    cur = (double)ja.Count;
                    continue;
                case StructuredClone.ObjNode on:
                    {
                        bool hit = false;
                        foreach (var kv in on.Props)
                        if (kv.Key == id)
                        {
                            cur = kv.Value;
                            hit = true;
                            break;
                        }
                        if (!hit || cur is StructuredClone.Undefined)
                        {
                            found = false;
                            return null;
                        }
                        continue;
                    }
                case Js.IJsObject jo when cur is not Js.IJsArray:
                    if (!jo.__tryGet(id, out cur) || cur == null)
                    {
                        found = false;
                        return null;
                    }
                    continue;
            }
            found = false;
            return null;
        }
        return cur;
    }

    /// <summary>Set the key at a string key path in a clone tree (creating intermediate objects); false when a step is not
    /// an object.</summary>
    public static bool Inject(object? tree, string path, object keyTree)
    {
        var ids = path.Split('.');
        object? cur = tree;
        for (int i = 0; i < ids.Length; i++)
        {
            if (cur is not StructuredClone.ObjNode on)
                return false;
            int at = on.Props.FindIndex(kv => kv.Key == ids[i]);
            if (i == ids.Length - 1)
            {
                if (at >= 0)
                    on.Props[at] = new(ids[i], keyTree);
                else
                    on.Props.Add(new(ids[i], keyTree));
                return true;
            }
            if (at < 0 || on.Props[at].Value is StructuredClone.Undefined)
            {
                var nn = new StructuredClone.ObjNode();
                if (at >= 0)
                    on.Props[at] = new(ids[i], nn);
                else
                    on.Props.Add(new(ids[i], nn));
                cur = nn;
            }
            else
                cur = on.Props[at].Value;
        }
        return false;
    }

    /// <summary>Could a key be injected at <paramref name="path"/> (every existing step is an object)?</summary>
    public static bool CanInject(object? tree, string path)
    {
        var ids = path.Split('.');
        object? cur = tree;
        for (int i = 0; i < ids.Length - 1; i++)
        {
            if (cur is not StructuredClone.ObjNode on)
                return false;
            int at = on.Props.FindIndex(kv => kv.Key == ids[i]);
            if (at < 0 || on.Props[at].Value is StructuredClone.Undefined)
                return true;
            cur = on.Props[at].Value;
        }
        return cur is StructuredClone.ObjNode;
    }

    /// <summary>Index keys of a value (multiEntry arrays give one per distinct valid element).</summary>
    public static List<IdbKey> IndexKeys(IdbIndexData ix, object? value)
    {
        var r = new List<IdbKey>();
        var v = Evaluate(value, ix.KeyPath, out bool found);
        if (!found)
            return r;
        if (ix.MultiEntry && ix.KeyPath is string && (v is StructuredClone.ArrNode || v is Js.IJsArray))
        {
            IEnumerable<object?> items = v is StructuredClone.ArrNode an ? an.Items : Enumerable.Range(0, ((Js.IJsArray)v).Count).Select(i => ((Js.IJsArray)v).GetBoxed(i));
            foreach (var x in items)
            {
                var k = IdbKey.TryFrom(x);
                if (k != null && !r.Contains(k))
                    r.Add(k);
            }
            return r;
        }
        var key = IdbKey.TryFrom(v);
        if (key != null)
            r.Add(key);
        return r;
    }
}
