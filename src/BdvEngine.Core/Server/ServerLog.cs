using System.Text;

namespace BdvEngine.Server;

/// <summary>
/// The server's log (docs/SERVER.md): every line the process writes — the engine's, the game's, the server's own — goes to the
/// console window with the time in front, and to the log file (<see cref="ServerConfig.LogFile"/> in the data folder; the last
/// run's kept as server.1.log). Standard error the same, marked. A server has no other screen: this is it.
/// </summary>
public static class ServerLog
{
    private static TextWriter? _out, _err;
    private static StreamWriter? _file;
    private static readonly object _lock = new();
    /// <summary>Lines written since the start (tests).</summary>
    public static long Lines
    {
        get; private set;
    }
    /// <summary>The log file's path (null: none).</summary>
    public static string? FilePath
    {
        get; private set;
    }

    /// <summary>Take over the console's output (once).</summary>
    public static void Install(string? file)
    {
        if (_out != null)
            return;
        _out = Console.Out;
        _err = Console.Error;
        if (!string.IsNullOrEmpty(file))
        {
            try
            {
                if (File.Exists(file))
                    File.Copy(file, System.IO.Path.ChangeExtension(file, null) + ".1.log", overwrite: true);
                _file = new StreamWriter(new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
                FilePath = System.IO.Path.GetFullPath(file);
            }
            catch (Exception e) { _out.WriteLine($"[server] log file {file}: {e.Message}"); }
        }
        Console.SetOut(new Stamp(_out, false));
        Console.SetError(new Stamp(_err, true));
    }

    /// <summary>Give the console back and close the file.</summary>
    public static void Uninstall()
    {
        if (_out == null)
            return;
        Console.Out.Flush();
        Console.Error.Flush();
        Console.SetOut(_out);
        Console.SetError(_err!);
        lock (_lock)
        {
            _file?.Dispose();
            _file = null;
        }
        _out = _err = null;
    }

    public static void Info(string text) => Console.WriteLine(text);
    public static void Warn(string text) => Console.WriteLine("[warn] " + text);
    public static void Error(string text, Exception? e = null) => Console.Error.WriteLine(text + (e != null ? $": {e.GetType().Name}: {e.Message}\n{e.StackTrace}" : ""));

    private static void Emit(TextWriter to, string line, bool err)
    {
        string stamped = $"[{DateTime.Now:HH:mm:ss}] {(err ? "! " : "")}{line}";
        lock (_lock)
        {
            Lines++;
            bool colour = !Console.IsOutputRedirected && (err || line.StartsWith("[warn]", StringComparison.Ordinal));
            if (colour)
                to.Write(err ? "\u001b[31m" : "\u001b[33m");
            to.Write(stamped);
            if (colour)
                to.Write("\u001b[0m");
            to.Write('\n');
            to.Flush();
            _file?.WriteLine(stamped);
        }
    }

    /// <summary>A writer that stamps each whole line (a partial line waits for its end).</summary>
    private sealed class Stamp : TextWriter
    {
        private readonly TextWriter _to; private readonly bool _err; private readonly StringBuilder _line = new();
        public Stamp(TextWriter to, bool err)
        {
            _to = to;
            _err = err;
        }
        public override Encoding Encoding => _to.Encoding;
        public override void Write(char value)
        {
            lock (_line)
            {
                if (value == '\n')
                {
                    var l = _line.ToString();
                    _line.Clear();
                    Emit(_to, l.TrimEnd('\r'), _err);
                }
                else
                    _line.Append(value);
            }
        }
        public override void Write(string? value)
        {
            if (value == null)
                return;
            foreach (var ch in value)
                Write(ch);
        }
        public override void WriteLine(string? value)
        {
            Write(value);
            Write('\n');
        }
        public override void Flush()
        {
            lock (_line)
            {
                if (_line.Length > 0)
                {
                    var l = _line.ToString();
                    _line.Clear();
                    Emit(_to, l, _err);
                }
            }
        }
    }
}
