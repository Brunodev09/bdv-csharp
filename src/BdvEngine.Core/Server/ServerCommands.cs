using System.Collections.Concurrent;

namespace BdvEngine.Server;

/// <summary>
/// The server console's commands (docs/SERVER.md): typed in the console window (or sent by a test), run on the server's main
/// thread between ticks. The server registers its own (help, status, players, kick, save, stop, tick, config); the game adds its
/// (<see cref="Register"/> in <see cref="IServerGame.Start"/>). A handler returns the line to print (null: nothing).
/// </summary>
public sealed class ServerCommands
{
    public sealed record Command(string Name, string Usage, string Help, Func<string[], string?> Run);
    private readonly SortedDictionary<string, Command> _cmds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _alias = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<string> _input = new();

    public IEnumerable<Command> All => _cmds.Values;
    public void Register(string name, string usage, string help, Func<string[], string?> run) => _cmds[name] = new Command(name, usage, help, run);
    public void Alias(string alias, string name) => _alias[alias] = name;

    /// <summary>Queue a line as if typed (thread-safe: the console's reader, tests).</summary>
    public void Enqueue(string line) => _input.Enqueue(line);

    /// <summary>Run what was typed since the last tick (the server's main thread).</summary>
    internal void Drain()
    {
        while (_input.TryDequeue(out var line))
            Execute(line);
    }

    /// <summary>Run one line now → what it printed (null: nothing; unknown commands answer so).</summary>
    public string? Execute(string line)
    {
        var parts = Split(line);
        if (parts.Count == 0)
            return null;
        string name = parts[0];
        if (_alias.TryGetValue(name, out var real))
            name = real;
        Console.WriteLine("> " + line.Trim());
        if (!_cmds.TryGetValue(name, out var c))
        {
            Console.WriteLine($"unknown command '{parts[0]}' — help lists them");
            return null;
        }
        string? o;
        try
        {
            o = c.Run(parts.Skip(1).ToArray());
        }
        catch (Exception e) { o = $"{c.Name}: {e.GetType().Name}: {e.Message}"; }
        if (o != null)
        foreach (var l in o.Split('\n'))
            Console.WriteLine("  " + l);
        return o;
    }

    /// <summary>Words, with "quoted words" kept together.</summary>
    private static List<string> Split(string line)
    {
        var o = new List<string>();
        var sb = new System.Text.StringBuilder();
        bool q = false;
        foreach (var ch in line)
        {
            if (ch == '"')
            {
                q = !q;
                continue;
            }
            if (char.IsWhiteSpace(ch) && !q)
            {
                if (sb.Length > 0)
                {
                    o.Add(sb.ToString());
                    sb.Clear();
                }
                continue;
            }
            sb.Append(ch);
        }
        if (sb.Length > 0)
            o.Add(sb.ToString());
        return o;
    }

    internal string Help()
    {
        var w = _cmds.Values.Max(c => c.Usage.Length);
        return string.Join("\n", _cmds.Values.Select(c => $"{c.Usage.PadRight(w)}  {c.Help}"));
    }

    /// <summary>Read the console window's lines on a background thread into the queue (until the input closes).</summary>
    internal void ReadConsole(CancellationToken stop)
    {
        var t = new Thread(() =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    var line = Console.In.ReadLine();
                    if (line == null)
                        break;   // (input closed: a server run with no console keeps running)
                    if (line.Trim().Length > 0)
                        Enqueue(line);
                }
            }
            catch { }
        })
        {
            IsBackground = true,
            Name = "server console"
        };
        t.Start();
    }
}
