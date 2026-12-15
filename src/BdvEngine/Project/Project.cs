using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;

namespace BdvEngine;

/// <summary>
/// <c>project.json</c> — Godot's <c>project.godot</c>: one small file at the project root that says what the game
/// is and how to boot it. Every key is optional except <c>mainScene</c>.
/// <code>
/// {
///   "name": "Starter",
///   "version": "0.1.0",
///   "mainScene": "res://scenes/main.scene.json",
///   "window":  { "title": "Starter", "width": 1600, "height": 900, "showStats": false },
///   "render":  { "environment": "res://resources/look.env.json" },
///   "physics": { "tickRate": 60, "layers": ["world", "player", "enemies", "pickups"] },
///   "autoload": [ { "name": "Game", "script": "GameManager" },
///                 { "name": "Hud",  "scene": "res://scenes/hud.scene.json" } ],
///   "input": { "move_left": ["A", "Left", "Pad:LeftX-"], "attack": ["Space", "Mouse:Left", "Pad:A"] },
///   "scripts": { "project": "Starter.csproj" }
/// }
/// </code>
/// </summary>
public sealed class ProjectSettings
{
    public string Name { get; set; } = "Game";
    public string Version { get; set; } = "0.1.0";
    public string? MainScene
    {
        get; set;
    }
    public string Title { get; set; } = "Game";
    public int Width { get; set; } = 1600;
    public int Height { get; set; } = 900;
    public bool ShowStats
    {
        get; set;
    }
    /// <summary>Host the in-game editor (F1). Default true.</summary>
    public bool Editor { get; set; } = true;
    /// <summary>The look preset applied before the main scene (<c>render.environment</c>).</summary>
    public string? Environment
    {
        get; set;
    }
    /// <summary>Other <c>render</c> keys: applied onto <see cref="WorldEnvironment"/> after the preset (same keys as a preset).</summary>
    public JsonObject? RenderOverrides
    {
        get; set;
    }
    public int PhysicsTickRate { get; set; } = 60;
    /// <summary>Physics layer names; layer i (0-based) is collider bit <c>1 &lt;&lt; i</c> (Godot's layer i+1).</summary>
    public List<string> Layers { get; } = new();
    public List<AutoloadEntry> Autoloads { get; } = new();
    public JsonObject? Input
    {
        get; set;
    }
    /// <summary>When <c>"input"</c> is a path instead of an object: the file holding the map (same shape).</summary>
    public string? InputFile
    {
        get; set;
    }
    /// <summary>The C# project holding the game's scripts (relative to the project root).</summary>
    public string? ScriptsProject
    {
        get; set;
    }
    /// <summary>The whole file, for game-specific keys (<c>Project.Settings.Raw["myGame"]</c>).</summary>
    public JsonObject Raw { get; private set; } = new();

    public sealed class AutoloadEntry
    {
        public required string Name
        {
            get; init;
        }
        public string? Script
        {
            get; init;
        }
        public string? Scene
        {
            get; init;
        }
    }

    public static ProjectSettings Parse(JsonObject j)
    {
        var s = new ProjectSettings { Raw = j };
        s.Name = JsonNum.Str(j["name"]) ?? s.Name;
        s.Version = JsonNum.Str(j["version"]) ?? s.Version;
        s.MainScene = JsonNum.Str(j["mainScene"]);
        s.Title = s.Name;
        if (j["window"] is JsonObject w)
        {
            s.Title = JsonNum.Str(w["title"]) ?? s.Title;
            if (w["width"] is { } ww)
                s.Width = (int)JsonNum.D(ww);
            if (w["height"] is { } wh)
                s.Height = (int)JsonNum.D(wh);
            if (w["showStats"] is { } st)
                s.ShowStats = JsonNum.Bool(st);
            if (w["editor"] is { } ed)
                s.Editor = JsonNum.Bool(ed);
        }
        if (j["render"] is JsonObject r)
        {
            s.Environment = JsonNum.Str(r["environment"]);
            var rest = (JsonObject)r.DeepClone();
            rest.Remove("environment");
            if (rest.Count > 0)
                s.RenderOverrides = rest;
        }
        if (j["physics"] is JsonObject p)
        {
            if (p["tickRate"] is { } tr)
                s.PhysicsTickRate = (int)JsonNum.D(tr);
            if (p["layers"] is JsonArray la)
            foreach (var l in la)
                s.Layers.Add(JsonNum.Str(l) ?? "");
        }
        if (j["autoload"] is JsonArray al)
            foreach (var a in al)
                if (a is JsonObject ao && JsonNum.Str(ao["name"]) is { } an)
                    s.Autoloads.Add(new AutoloadEntry { Name = an, Script = JsonNum.Str(ao["script"]), Scene = JsonNum.Str(ao["scene"]) });
        s.Input = j["input"] as JsonObject;
        s.InputFile = JsonNum.Str(j["input"]);   // "input": "res://input.json" — the map in its own file
        if (j["scripts"] is JsonObject sc)
            s.ScriptsProject = JsonNum.Str(sc["project"]);
        return s;
    }
}

/// <summary>
/// The loaded project: root folder, settings, command line, <c>user://</c> folder. Set up by
/// <see cref="ProjectRunner.Run"/>; <see cref="Root"/> stays null for code-first games (paths then resolve as before).
/// </summary>
public static class Project
{
    /// <summary>The folder holding <c>project.json</c> (absolute) — what <c>res://</c> means.</summary>
    public static string? Root
    {
        get; private set;
    }
    public static ProjectSettings Settings { get; private set; } = new();
    public static ProjectArgs Args { get; internal set; } = new(Array.Empty<string>());
    public static bool IsLoaded => Root != null;

    private static string? _userDir;
    /// <summary>Writable per-project folder (<c>user://</c>): saves, settings, logs.</summary>
    public static string UserDir
    {
        get
        {
            if (_userDir != null)
                return _userDir;
            var over = Args.Get("user-dir") ?? System.Environment.GetEnvironmentVariable("BDV_USER_DIR");
            var dir = over ?? Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData), "BdvEngine", Sanitize(Settings.Name));
            Directory.CreateDirectory(dir);
            return _userDir = dir;
        }
    }

    private static string Sanitize(string s) => string.Concat(s.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));

    /// <summary>Load <c>project.json</c> from <paramref name="dir"/> (a folder or the file itself).</summary>
    public static ProjectSettings Load(string dir)
    {
        var file = File.Exists(dir) ? dir : Path.Combine(dir, "project.json");
        if (!File.Exists(file))
            throw new FileNotFoundException($"no project.json in {dir}");
        Root = Path.GetDirectoryName(Path.GetFullPath(file))!;
        _userDir = null;
        Settings = ProjectSettings.Parse(Resources.ParseObject(file));
        if (Settings.InputFile != null)
            Settings.Input = Resources.ParseObject(ProjectPaths.ToFilePath(Settings.InputFile));
        return Settings;
    }

    /// <summary>Find the folder with <c>project.json</c>, walking up from <paramref name="start"/>.</summary>
    public static string? Find(string start)
    {
        for (var d = new DirectoryInfo(Path.GetFullPath(start)); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "project.json")))
                return d.FullName;
        return null;
    }

    /// <summary>The collider bit for a named physics layer (<c>physics.layers</c>): <c>Layer("enemies")</c> → 4.</summary>
    public static int Layer(string name)
    {
        int i = Settings.Layers.IndexOf(name);
        if (i < 0)
            throw new ArgumentException($"unknown physics layer '{name}' (project.json physics.layers: {string.Join(", ", Settings.Layers)})");
        return 1 << i;
    }

    /// <summary>A mask of several named layers: <c>LayerMask("world", "enemies")</c>.</summary>
    public static int LayerMask(params string[] names) => names.Aggregate(0, (m, n) => m | Layer(n));
}

/// <summary>Command-line access for games (the shared replacement for each game's own arg parser):
/// <c>Project.Args.Has("autoplay")</c>, <c>Project.Args.Get("seed")</c>, <c>Project.Args.Int("frames", 30)</c>.
/// Flags may be written with or without leading dashes.</summary>
public sealed class ProjectArgs
{
    private readonly string[] _args;
    public ProjectArgs(string[] args) => _args = args;
    public IReadOnlyList<string> All => _args;
    private static string Flag(string name) => name.StartsWith("--") ? name : "--" + name;
    public bool Has(string name) => _args.Contains(Flag(name));
    public string? Get(string name)
    {
        var f = Flag(name);
        for (int i = 0; i < _args.Length - 1; i++)
        if (_args[i] == f)
            return _args[i + 1];
        return null;
    }
    public int Int(string name, int fallback) => int.TryParse(Get(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;
    public float Float(string name, float fallback) => float.TryParse(Get(name), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;
    public Vector2? Size(string name = "size")
    {
        var s = Get(name);
        if (s == null)
            return null;
        var p = s.ToLowerInvariant().Split('x');
        return p.Length == 2 && int.TryParse(p[0], out var w) && int.TryParse(p[1], out var h) ? new Vector2(w, h) : null;
    }
}
