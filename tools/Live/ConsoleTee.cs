using System.Text;

namespace BdvLive;

/// <summary>Console.Out / Console.Error replacement: writes straight through (flushed on every write, so
/// output is never held back) and keeps the last few thousand lines for /log and the console tail in
/// shot results.</summary>
sealed class ConsoleTee
{
    private readonly object _lock = new();
    private readonly List<string> _lines = new();
    private readonly StringBuilder _partial = new();
    private long _first;   // global index of _lines[0]
    private const int Max = 4000;

    public TextWriter RealOut { get; }
    public TextWriter RealErr { get; }

    public ConsoleTee()
    {
        RealOut = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        RealErr = new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true };
        Console.SetOut(TextWriter.Synchronized(new Writer(this, RealOut)));
        Console.SetError(TextWriter.Synchronized(new Writer(this, RealErr)));
    }

    /// <summary>Global index of the next line to be written.</summary>
    public long Mark { get { lock (_lock) return _first + _lines.Count; } }

    public List<string> Since(long mark, int maxLines)
    {
        lock (_lock)
        {
            var all = new List<string>();
            long start = Math.Max(mark, _first);
            for (long i = start; i < _first + _lines.Count; i++) all.Add(_lines[(int)(i - _first)]);
            if (_partial.Length > 0) all.Add(_partial.ToString());
            return all.Count > maxLines ? all.GetRange(all.Count - maxLines, maxLines) : all;
        }
    }

    public List<string> Tail(int n) { lock (_lock) return Since(Math.Max(_first, _first + _lines.Count - n), n); }

    private void Append(ReadOnlySpan<char> s)
    {
        lock (_lock)
        {
            foreach (var c in s)
            {
                if (c == '\n')
                {
                    if (_partial.Length > 0 && _partial[^1] == '\r') _partial.Length--;
                    _lines.Add(_partial.ToString());
                    _partial.Clear();
                    if (_lines.Count > Max) { _lines.RemoveRange(0, Max / 4); _first += Max / 4; }
                }
                else if (_partial.Length < 4000) _partial.Append(c);
            }
        }
    }

    private sealed class Writer : TextWriter
    {
        private readonly ConsoleTee _tee;
        private readonly TextWriter _inner;
        public Writer(ConsoleTee tee, TextWriter inner) { _tee = tee; _inner = inner; }
        public override Encoding Encoding => _inner.Encoding;
        public override void Write(char value) { _inner.Write(value); Span<char> one = stackalloc char[1]; one[0] = value; _tee.Append(one); }
        public override void Write(string? value) { if (value == null) return; _inner.Write(value); _tee.Append(value); }
        public override void Write(char[] buffer, int index, int count) { _inner.Write(buffer, index, count); _tee.Append(buffer.AsSpan(index, count)); }
        public override void Write(ReadOnlySpan<char> buffer) { _inner.Write(buffer); _tee.Append(buffer); }
        public override void WriteLine(string? value) { Write((value ?? "") + "\n"); }
        public override void WriteLine() => Write("\n");
        public override void Flush() => _inner.Flush();
    }
}
