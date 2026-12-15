using System.Text.Json;

namespace BdvEngine.Dom;

/// <summary>Web Storage (<c>localStorage</c> / <c>sessionStorage</c>). <c>localStorage</c> persists to a JSON file
/// (<see cref="FilePath"/>, default <c>./.bdv/localStorage.json</c> in the working directory), written at the end of the
/// frame after a change and at exit. Values are strings, like the browser.</summary>
public sealed class Storage
{
    private readonly Dictionary<string, string> _map = new();
    private readonly List<string> _order = new();
    private readonly bool _persistent;
    private bool _loaded, _dirty;

    private Storage(bool persistent)
    {
        _persistent = persistent;
    }

    public static readonly Storage Local = new(true), Session = new(false);

    /// <summary>The file <c>localStorage</c> is kept in. Set before first use to relocate it (per game / per save root).</summary>
    public static string FilePath = System.IO.Path.Combine(Directory.GetCurrentDirectory(), ".bdv", "localStorage.json");
    /// <summary>False: <c>localStorage</c> starts empty and is never written (a fresh browser profile — deterministic page
    /// runs, <c>--vt</c>). Set before first use.</summary>
    public static bool Persist = true;

    private void EnsureLoaded()
    {
        if (_loaded)
            return;
        _loaded = true;
        if (!_persistent || !Persist)
            return;
        try
        {
            if (!File.Exists(FilePath))
                return;
            var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(FilePath));
            if (dict == null)
                return;
            foreach (var (k, v) in dict)
            {
                _map[k] = v;
                _order.Add(k);
            }
        }
        catch (Exception e) { System.Console.WriteLine("[dom] localStorage: could not read " + FilePath + ": " + e.Message); }
        // (not in the live host: its runs unload, and a ProcessExit handler would keep this collectible copy of the engine
        // alive — every hot reload would leak a whole engine; the web host flushes when its run ends instead)
        if (!BdvEngine.Dev.LiveHosting.IsHosted)
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Flush();
    }

    public int length
    {
        get
        {
            EnsureLoaded();
            return _order.Count;
        }
    }
    public string? key(int index)
    {
        EnsureLoaded();
        return index >= 0 && index < _order.Count ? _order[index] : null;
    }
    public string? getItem(string key)
    {
        EnsureLoaded();
        return _map.TryGetValue(key, out var v) ? v : null;
    }

    public void setItem(string key, object? value)
    {
        EnsureLoaded();
        string v = value switch
        {
            null => "null",
            string s => s,
            double d => BdvEngine.Three.JsMath.NumberToString(d),
            bool b => b ? "true" : "false",
            _ => value.ToString() ?? ""
        };
        if (_map.TryGetValue(key, out var old) && old == v)
            return;
        if (!_map.ContainsKey(key))
            _order.Add(key);
        _map[key] = v;
        MarkDirty();
    }

    public void removeItem(string key)
    {
        EnsureLoaded();
        if (!_map.Remove(key))
            return;
        _order.Remove(key);
        MarkDirty();
    }

    public void clear()
    {
        EnsureLoaded();
        if (_map.Count == 0)
            return;
        _map.Clear();
        _order.Clear();
        MarkDirty();
    }

    /// <summary><c>localStorage['key']</c>.</summary>
    public string? this[string key] { get => getItem(key); set { if (value == null) removeItem(key); else setItem(key, value); } }

    private void MarkDirty()
    {
        if (!_persistent)
            return;
        _dirty = true;
        DOM.Timers.Queue(Flush);
    }

    /// <summary>Write pending changes now (done automatically after the frame and at exit).</summary>
    public void Flush()
    {
        if (!_persistent || !_dirty || !Persist)
            return;
        _dirty = false;
        try
        {
            var dir = System.IO.Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var ordered = new Dictionary<string, string>();
            foreach (var k in _order)
                ordered[k] = _map[k];
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(ordered));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception e) { System.Console.WriteLine("[dom] localStorage: could not write " + FilePath + ": " + e.Message); }
    }
}
