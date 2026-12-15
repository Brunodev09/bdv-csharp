namespace BdvEngine;

/// <summary>
/// <c>--validate</c>: load the project the way the game would — settings, input map, autoload scripts, every
/// scene (instanced, nothing started) and every resource — and report every problem the loaders print (unknown
/// script types or exports, missing nodes in connections, bad bindings, malformed files). Exit code 0 when clean.
/// The fast check an agent runs after editing data files.
/// </summary>
public static class ProjectValidator
{
    public static int Run(World world)
    {
        var problems = new List<string>();
        var realErr = Console.Error;
        var capture = new StringWriter();
        Console.SetError(new TeeWriter(realErr, capture));
        int scenes = 0, resources = 0;
        try
        {
            var s = Project.Settings;
            if (s.MainScene == null)
                problems.Add("project.json: no \"mainScene\"");
            else if (!Resources.Exists(s.MainScene))
                problems.Add($"project.json: mainScene {s.MainScene} does not exist");
            if (s.Environment != null && !Resources.Exists(s.Environment))
                problems.Add($"project.json: render.environment {s.Environment} does not exist");
            Input.LoadMap(s.Input);
            foreach (var al in s.Autoloads)
            {
                if (al.Script == null && al.Scene == null)
                    problems.Add($"autoload '{al.Name}': needs \"script\" or \"scene\"");
                if (al.Script != null && Try(() => (object?)ClassDB.FindType(al.Script, typeof(NodeScript))) == null)
                    problems.Add($"autoload '{al.Name}': unknown script type '{al.Script}'");
                if (al.Scene != null && !Resources.Exists(al.Scene))
                    problems.Add($"autoload '{al.Name}': scene {al.Scene} does not exist");
            }

            foreach (var file in Directory.EnumerateFiles(Project.Root!, "*.json", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal))
            {
                var rel = Path.GetRelativePath(Project.Root!, file).Replace('\\', '/');
                if (rel.StartsWith("bin/") || rel.StartsWith("obj/") || rel.Contains("/bin/") || rel.Contains("/obj/") || rel == "project.json")
                    continue;
                var res = "res://" + rel;
                try
                {
                    if (rel.EndsWith(".scene.json") || rel.EndsWith(".prefab.json"))
                    {
                        var ps = PackedScene.Load(res);
                        var probe = ps.Instantiate(world);
                        // save → load → save must be stable (what an editor save would write, twice)
                        var first = SceneFiles.ToJson(probe);
                        using (var doc = System.Text.Json.JsonDocument.Parse(first))
                        {
                            var again = SceneSerializer.BuildSceneRoot(doc.RootElement, probe.Name, res, world.NextId, isInstance: false);
                            var second = SceneFiles.ToJson(again);
                            if (second != first)
                                problems.Add($"{res}: save → load → save is not stable ({FirstDiff(first, second)})");
                            again.Free();
                        }
                        probe.Free();
                        scenes++;
                    }
                    else if (rel.EndsWith(".res.json") || rel.EndsWith(".env.json") || rel.EndsWith(".material.json"))
                    {
                        Resources.Load(res);
                        resources++;
                    }
                }
                catch (Exception e) { problems.Add($"{res}: {e.Message}"); }
            }
        }
        finally { Console.SetError(realErr); }

        foreach (var line in capture.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries))
            if (line.StartsWith('['))
                problems.Add(line.Trim());

        if (problems.Count == 0)
        {
            Console.WriteLine($"VALIDATE PASS — {Project.Settings.Name}: {scenes} scene(s) (save-stable), {resources} resource(s), " +
                              $"{Project.Settings.Autoloads.Count} autoload(s), {Input.Actions.Count} input action(s)");
            return 0;
        }
        Console.WriteLine($"VALIDATE FAIL — {problems.Count} problem(s):");
        foreach (var p in problems)
            Console.WriteLine("  " + p);
        return 1;
    }

    /// <summary><c>--resave</c> (<c>tools/bdv fmt</c>): rewrite every scene file in the canonical form a save
    /// produces (layout, key order, defaults dropped, instances as overrides). Files already canonical are left alone.
    /// Returns the number of files rewritten (or -1 on errors).</summary>
    public static int Resave(World world)
    {
        int changed = 0;
        foreach (var file in Directory.EnumerateFiles(Project.Root!, "*.scene.json", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal))
        {
            var rel = Path.GetRelativePath(Project.Root!, file).Replace('\\', '/');
            if (rel.StartsWith("bin/") || rel.StartsWith("obj/"))
                continue;
            var res = "res://" + rel;
            try
            {
                var root = PackedScene.Load(res).Instantiate(world);
                var text = SceneFiles.ToJson(root);
                root.Free();
                if (text == File.ReadAllText(file))
                    continue;
                Resources.WriteText(res, text);
                Console.WriteLine($"  rewrote {res}");
                changed++;
            }
            catch (Exception e) { Console.Error.WriteLine($"[fmt] {res}: {e.Message}"); return -1; }
        }
        Console.WriteLine($"FMT {changed} file(s) rewritten");
        return changed;
    }

    private static string FirstDiff(string a, string b)
    {
        var la = a.Split('\n');
        var lb = b.Split('\n');
        for (int i = 0; i < Math.Min(la.Length, lb.Length); i++)
            if (la[i] != lb[i])
                return $"line {i + 1}: {la[i].Trim()} | {lb[i].Trim()}";
        return $"{la.Length} vs {lb.Length} lines";
    }

    private static T? Try<T>(Func<T?> f) where T : class
    {
        try
        {
            return f();
        }
        catch { return null; }
    }

    private sealed class TeeWriter : TextWriter
    {
        private readonly TextWriter _a, _b;
        public TeeWriter(TextWriter a, TextWriter b)
        {
            _a = a;
            _b = b;
        }
        public override System.Text.Encoding Encoding => _a.Encoding;
        public override void Write(char value)
        {
            _a.Write(value);
            _b.Write(value);
        }
        public override void Write(string? value)
        {
            _a.Write(value);
            _b.Write(value);
        }
        public override void WriteLine(string? value)
        {
            _a.WriteLine(value);
            _b.WriteLine(value);
        }
    }
}
