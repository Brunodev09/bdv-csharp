#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [lx-term] Terminal gate — Pty + TerminalEmulator + TerminalView (docs/native/terminal.md).
//
//   dotnet run tools/check_terminal.cs [-- --no-claude] [-- --no-view] [-- --shots <dir>]
//
// Part 1 (in-process): the xterm model against expected screens — cursor addressing, relative moves, pending wrap, DECAWM,
//   scroll regions + IND / RI, IL / DL / ICH / DCH / ECH, ED / EL, tabs, wide characters (line-end wrap, half overwrite), VS16,
//   combining marks, ZWJ, DEC graphics, origin mode, alt screen 1049 (cursor + content restored), SGR (attributes, 16 / 256 /
//   truecolor in ';' and ':' forms, underline styles + colour), OSC 2 / 8, split UTF-8, scrollback, reflow, RIS; replies (DA1,
//   DA2, DSR, CPR, DECXCPR, DECRQM, kitty query = none, XTVERSION, OSC 10 / 11 BEL / ST, XTWINOPS 18); synchronized output;
//   the key table, mouse encodings, bracketed paste, focus; parser throughput.
// Part 2 (in-process): real ptys — echo, stty size = the size set, SIGWINCH seen by sh's trap after Resize, printf colours
//   through the model, exit codes (status, 128 + signal), controlling tty + job control (zsh: Ctrl+C stops a foreground job),
//   vim and less draw on the alternate screen and quit, Dispose kills a SIGHUP-ignoring child, no zombies, no fd leak.
// Part 3: the user's real claude — `claude --version`, then the TerminalView sketch launches `claude --model haiku` in a new
//   folder, renders its first screen (trust / welcome), Esc makes it exit by itself; no claude process left.
// Part 4: the TerminalView sketch (WebGPU): zsh with colours in a window (pixels checked), idle cost (renders per second
//   with only the cursor blinking), a claude-like 60 fps stream (sync output + spinner) — frame rate and render cost.
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using BdvEngine.Terminal;
using GateKit;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var argv = Environment.GetCommandLineArgs();
bool doClaude = !argv.Contains("--no-claude"), doView = !argv.Contains("--no-view");
string? shotsDir = argv.SkipWhile(a => a != "--shots").Skip(1).FirstOrDefault();
Gate.TimeoutSeconds = 600;
var parts = argv.SkipWhile(a => a != "--parts").Skip(1).FirstOrDefault()?.Split(',').Select(int.Parse).ToHashSet() ?? [1, 2, 3, 4];
bool Part(int n) => parts.Contains(n);

Console.WriteLine("Terminal gate — part 1: the model");

static TerminalEmulator T(int cols, int rows, string feed, int scrollback = 100)
{
    var t = new TerminalEmulator(cols, rows, scrollback);
    t.Feed(feed);
    return t;
}
static string Rows(TerminalEmulator t) => string.Join("|", Enumerable.Range(0, t.Rows).Select(y => t.RowText(y)));
void Screen(string name, TerminalEmulator t, string expected)
{
    string got = Rows(t);
    Gate.Check(name, got == expected, got == expected ? $"'{got}'" : $"got '{got}' want '{expected}'");
}
string Replies(TerminalEmulator t, string feed)
{
    var sb = new StringBuilder();
    PtyDataHandler h = d => sb.Append(Encoding.UTF8.GetString(d));
    t.Data += h; t.Feed(feed); t.Data -= h;
    return sb.ToString();
}
static string Esc(string s) => s.Replace("\x1b", "\\e").Replace("\x07", "\\a").Replace("\r", "\\r").Replace("\n", "\\n");
if (Part(1)) {

// cursor addressing / moves
Screen("CUP", T(10, 3, "\x1b[2;3HX\x1b[1;1HY\x1b[3;10HZ"), "Y|  X|         Z");
Screen("CUU/CUD/CUB/CUF", T(10, 3, "\x1b[2;2H\x1b[AA\x1b[2BB\x1b[3DC\x1b[5CD"), " A||C B   D");
Screen("CHA/VPA/HPA/CNL", T(8, 3, "\x1b[5GA\x1b[3dB\x1b[1`C\x1b[1FD"), "    A|D|C    B");
{
    var t = T(5, 2, "abcde");
    Gate.Check("pending wrap: cursor stays on the last column", t.CursorX == 4 && t.PendingWrap && t.CursorY == 0, $"x {t.CursorX} wrap {t.PendingWrap}");
    t.Feed("f");
    Screen("pending wrap: next char wraps", t, "abcde|f");
    Gate.Check("soft wrap flagged", t.Buffer[0].Wrapped, "");
    Screen("CR cancels the pending wrap", T(5, 2, "abcde\rX"), "Xbcde|");
}
Screen("DECAWM off: last column overwritten", T(5, 2, "\x1b[?7labcdefg"), "abcdg|");
// scroll regions
{
    var t = T(10, 5, "1\r\n2\r\n3\r\n4\r\n5\x1b[2;4r\x1b[4;1H\n");
    Screen("DECSTBM + LF at region bottom", t, "1|3|4||5");
    t.Feed("\x1b[2;1H\x1bM");
    Screen("RI at region top", t, "1||3|4|5");
    Gate.Check("region scroll keeps scrollback empty", t.Buffer.ScrollbackCount == 0, $"{t.Buffer.ScrollbackCount}");
}
{
    var t = T(10, 4, "a\r\nb\r\nc\r\nd\x1b[2;1H\x1b[L");
    Screen("IL", t, "a||b|c");
    t.Feed("\x1b[M");
    Screen("DL", t, "a|b|c|");
}
{
    var t = T(10, 1, "abcdef\x1b[1;3H\x1b[2@");
    Screen("ICH", t, "ab  cdef");
    t.Feed("\x1b[2P"); Screen("DCH", t, "abcdef");
    t.Feed("\x1b[1;2H\x1b[3X"); Screen("ECH", t, "a   ef");
}
{
    var t = T(5, 3, "aaaaa\r\nbbbbb\r\nccccc\x1b[2;3H\x1b[K");
    Screen("EL 0", t, "aaaaa|bb|ccccc");
    t.Feed("\x1b[1K"); Screen("EL 1", t, "aaaaa||ccccc");
    t.Feed("\x1b[J"); Screen("ED 0", t, "aaaaa||");
    t.Feed("\x1b[2J"); Screen("ED 2", t, "||");
}
{
    var t = T(20, 1, "a\tb");
    Gate.Check("HT to the next tab stop", t.CellAt(8, 0).Ch == 'b', Rows(t));
    t.Feed("\x1b[3g\r\tc");
    Gate.Check("TBC 3 clears every stop", t.CellAt(19, 0).Ch == 'c', Rows(t));
}
// wide characters & clusters
{
    var t = T(6, 1, "中文ab");
    Gate.Check("wide chars take 2 cells", Rows(t) == "中文ab" && t.CellAt(0, 0).IsWide && t.CellAt(1, 0).IsWideCont && t.CellAt(4, 0).Ch == 'a', Rows(t));
    Screen("wide char at the line end wraps", T(5, 2, "abcd中"), "abcd|中");
    var h = T(6, 1, "中\x1b[1;2Hx");
    Gate.Check("overwriting half a wide char blanks it", h.CellAt(0, 0).Ch == 0 && h.CellAt(1, 0).Ch == 'x' && !h.CellAt(0, 0).IsWide, Rows(h));
    var v = T(10, 1, "❤️|");
    Gate.Check("VS16 widens a narrow emoji (string-width)", v.CellAt(0, 0).IsWide && v.CellAt(2, 0).Ch == '|' && v.CursorX == 3, $"x {v.CursorX} '{Rows(v)}'");
    var c = T(10, 1, "e\u0301x");
    Gate.Check("combining mark joins its base", c.CellText(c.CellAt(0, 0)) == "e\u0301" && c.CellAt(1, 0).Ch == 'x', Rows(c));
    var z = T(10, 1, "👩‍💻|");
    Gate.Check("ZWJ sequence = one 2-cell cluster", z.CellAt(0, 0).IsWide && z.CellAt(2, 0).Ch == '|', $"x {z.CursorX} '{Rows(z)}'");
    var f = T(10, 1, "🇧🇷|");
    Gate.Check("flag pair = one 2-cell cluster", f.CellAt(2, 0).Ch == '|', $"x {f.CursorX}");
    Screen("DEC special graphics", T(5, 1, "\x1b(0lqk\x1b(Bq"), "┌─┐q");
}
{
    var t = new TerminalEmulator(10, 1);
    var b = Encoding.UTF8.GetBytes("é€😀");
    for (int i = 0; i < b.Length; i++) t.Feed(b.AsSpan(i, 1));
    Gate.Check("UTF-8 split across feeds", Rows(t) == "é€😀", Rows(t));
}
// origin mode
{
    var t = T(10, 5, "\x1b[2;4r\x1b[?6h\x1b[1;1HO");
    Gate.Check("DECOM: home = region top", t.CellAt(0, 1).Ch == 'O', Rows(t));
    Gate.Check("DECOM: CPR relative to the region", Replies(t, "\x1b[6n") == "\x1b[1;2R", Esc(Replies(t, "\x1b[6n")));
}
// alt screen
{
    var t = T(10, 2, "main\x1b[?1049h");
    Gate.Check("1049: alt screen, cleared", t.IsAltScreen && Rows(t) == "|", Rows(t));
    t.Feed("alt\x1b[H\x1b[2Bz");
    t.Feed("\x1b[?1049l");
    Gate.Check("1049 off: main screen + cursor restored", !t.IsAltScreen && Rows(t) == "main|" && t.CursorX == 4 && t.CursorY == 0, $"{Rows(t)} @{t.CursorX},{t.CursorY}");
}
// SGR
{
    var t = T(10, 1, "\x1b[1;3;4:3;38;2;10;20;30;48;5;200mX\x1b[0;7;9;53;58:2::1:2:3mY\x1b[0;38:5:9;21mZ\x1b[0;2;4:4;95;104mW\x1b[mV");
    var x = t.CellAt(0, 0); var y = t.CellAt(1, 0); var z = t.CellAt(2, 0); var w = t.CellAt(3, 0); var v = t.CellAt(4, 0);
    Gate.Check("SGR bold italic curly truecolor fg / 256 bg", x.Attr.HasFlag(CellAttr.Bold) && x.Attr.HasFlag(CellAttr.Italic) && x.Underline == UnderlineStyle.Curly
        && x.Fg == TermColor.FromRgb(10, 20, 30) && x.Bg == TermColor.Indexed(200), $"{x.Attr} {x.Underline} fg {x.Fg:x} bg {x.Bg:x}");
    Gate.Check("SGR inverse strike overline, 58 underline colour", y.Attr.HasFlag(CellAttr.Inverse) && y.Attr.HasFlag(CellAttr.Strike) && y.Attr.HasFlag(CellAttr.Overline)
        && !y.Attr.HasFlag(CellAttr.Bold) && y.Ul == TermColor.FromRgb(1, 2, 3), $"{y.Attr} ul {y.Ul:x}");
    Gate.Check("SGR 38:5:n, 21 = double underline", z.Fg == TermColor.Indexed(9) && z.Underline == UnderlineStyle.Double, $"fg {z.Fg:x} {z.Underline}");
    Gate.Check("SGR dim, dotted, bright 95 / 104", w.Attr.HasFlag(CellAttr.Dim) && w.Underline == UnderlineStyle.Dotted && w.Fg == TermColor.Indexed(13) && w.Bg == TermColor.Indexed(12), $"{w.Attr} {w.Underline} {w.Fg:x} {w.Bg:x}");
    Gate.Check("SGR 0 resets", v.Fg == 0 && v.Bg == 0 && v.Attr == CellAttr.Written, $"{v.Attr}");
    var e = T(5, 1, "\x1b[44mab\x1b[1;1H\x1b[K");
    Gate.Check("erase uses the current background (BCE)", e.CellAt(3, 0).Bg == TermColor.Indexed(4), $"{e.CellAt(3, 0).Bg:x}");
}
{
    var t = T(10, 1, "\x1b]2;my title\x07\x1b]8;;https://example.com\x1b\\L\x1b]8;;\x1b\\N");
    Gate.Check("OSC 2 title", t.Title == "my title", t.Title);
    Gate.Check("OSC 8 hyperlink on its cells only", t.LinkUri(t.CellAt(0, 0).LinkId) == "https://example.com" && t.CellAt(1, 0).LinkId == 0, "");
}
// scrollback & reflow
{
    var t = new TerminalEmulator(10, 3, 100);
    for (int i = 0; i < 10; i++) t.Feed($"line {i}" + (i < 9 ? "\r\n" : ""));
    Gate.Check("scrollback keeps lines off the top", t.Buffer.ScrollbackCount == 7 && t.AllText().StartsWith("line 0\nline 1"), $"{t.Buffer.ScrollbackCount}");
    var r = T(10, 3, "0123456789abcde");
    r.Resize(20, 3);
    Screen("reflow wider joins soft-wrapped lines", r, "0123456789abcde||");
    r.Resize(5, 3);
    Screen("reflow narrower re-wraps", r, "01234|56789|abcde");
    Gate.Check("reflow: the cursor follows its text", r.CursorY == 2 || r.CursorY == 3 - 1, $"@{r.CursorX},{r.CursorY}");
    var small = new TerminalEmulator(10, 2, 3);
    for (int i = 0; i < 50; i++) small.Feed($"{i}\r\n");
    Gate.Check("scrollback limit (ring)", small.Buffer.ScrollbackCount == 3 && small.Buffer.Trimmed == 46, $"sb {small.Buffer.ScrollbackCount} trimmed {small.Buffer.Trimmed}");
}
{
    var t = T(10, 3, "ab\x1b[?1049h\x1b[?25l\x1b[?1000h\x1b[?1006h\x1b[?2004h\x1b[?1h\x1b[2;3r\x1b[31mzz");
    t.ResetInputModes();
    Gate.Check("ResetInputModes", !t.IsAltScreen && t.CursorVisible && t.MouseTracking == MouseTracking.None && !t.BracketedPaste
        && !t.ApplicationCursorKeys && t.RowText(0) == "ab", Rows(t));
}
{
    var t = T(10, 2, "\x1b[?1049h\x1b[1mx\x1b]2;t\x07\u001bc");
    Gate.Check("RIS", !t.IsAltScreen && Rows(t) == "|" && t.Title == "" && t.CursorX == 0, Rows(t));
}
// replies
{
    var t = new TerminalEmulator(80, 24);
    (string q, string want)[] rq =
    [
        ("\x1b[c", "\x1b[?62;22c"), ("\x1b[>c", "\x1b[>0;276;0c"), ("\x1b[5n", "\x1b[0n"), ("\x1b[3;5H\x1b[6n", "\x1b[3;5R"),
        ("\x1b[?6n", "\x1b[?3;5;1R"), ("\x1b[?2026$p", "\x1b[?2026;2$y"), ("\x1b[?2004h\x1b[?2004$p", "\x1b[?2004;1$y"),
        ("\x1b[?9999$p", "\x1b[?9999;0$y"), ("\x1b[?u", ""), ("\x1b]11;?\x07", "\x1b]11;rgb:1010/1111/1414\x07"),
        ("\x1b]10;?\x1b\\", "\x1b]10;rgb:e6e6/e6e6/e6e6\x1b\\"), ("\x1b[18t", "\x1b[8;24;80t"), ("\x1bP$qm\x1b\\", "\x1bP1$r0m\x1b\\"),
    ];
    foreach (var (q, want) in rq)
    {
        string got = Replies(t, q);
        Gate.Check("reply " + Esc(q), got == want, got == want ? Esc(got) : $"got '{Esc(got)}' want '{Esc(want)}'");
    }
    string xv = Replies(t, "\x1b[>q");
    Gate.Check("XTVERSION names the terminal", xv.StartsWith("\x1bP>|BdvTerminal("), Esc(xv));
    t.Feed("\x1b[?2026h");
    Gate.Check("synchronized output on", t.SynchronizedOutput, "");
    t.Feed("\x1b[?2026l");
    Gate.Check("synchronized output off", !t.SynchronizedOutput, "");
}
// input encoding
{
    var t = new TerminalEmulator(80, 24);
    (string key, string code, bool s, bool c, bool a, bool m, int loc, string? want)[] keys =
    [
        ("ArrowUp", "ArrowUp", false, false, false, false, 0, "\x1b[A"), ("ArrowLeft", "ArrowLeft", true, false, false, false, 0, "\x1b[1;2D"),
        ("ArrowRight", "ArrowRight", false, true, false, false, 0, "\x1b[1;5C"), ("Home", "Home", false, false, false, false, 0, "\x1b[H"),
        ("End", "End", false, false, true, false, 0, "\x1b[1;3F"), ("PageUp", "PageUp", false, false, false, false, 0, "\x1b[5~"),
        ("Delete", "Delete", false, true, false, false, 0, "\x1b[3;5~"), ("Insert", "Insert", false, false, false, false, 0, "\x1b[2~"),
        ("F1", "F1", false, false, false, false, 0, "\x1bOP"), ("F4", "F4", true, false, false, false, 0, "\x1b[1;2S"),
        ("F5", "F5", false, false, false, false, 0, "\x1b[15~"), ("F12", "F12", false, true, false, false, 0, "\x1b[24;5~"),
        ("Enter", "Enter", false, false, false, false, 0, "\r"), ("Enter", "Enter", false, false, true, false, 0, "\x1b\r"),
        ("Backspace", "Backspace", false, false, false, false, 0, "\x7f"), ("Backspace", "Backspace", false, true, false, false, 0, "\x08"),
        ("Backspace", "Backspace", false, false, true, false, 0, "\x1b\x7f"), ("Tab", "Tab", false, false, false, false, 0, "\t"),
        ("Tab", "Tab", true, false, false, false, 0, "\x1b[Z"), ("Escape", "Escape", false, false, false, false, 0, "\x1b"),
        ("c", "KeyC", false, true, false, false, 0, "\x03"), ("C", "KeyC", true, true, false, false, 0, "\x03"),
        (" ", "Space", false, true, false, false, 0, "\0"), ("[", "BracketLeft", false, true, false, false, 0, "\x1b"),
        ("\\", "Backslash", false, true, false, false, 0, "\x1c"), ("/", "Slash", false, true, false, false, 0, "\x1f"),
        ("b", "KeyB", false, false, true, false, 0, "\u001bb"), ("x", "KeyX", false, true, true, false, 0, "\x1b\x18"),
        ("a", "KeyA", false, false, false, false, 0, null), ("A", "KeyA", true, false, false, false, 0, null),
        ("v", "KeyV", false, false, false, true, 0, null), ("Shift", "ShiftLeft", true, false, false, false, 1, null),
    ];
    foreach (var k in keys)
    {
        var got = t.EncodeKey(k.key, k.code, k.s, k.c, k.a, k.m, k.loc);
        string mods = (k.s ? "S-" : "") + (k.c ? "C-" : "") + (k.a ? "A-" : "") + (k.m ? "M-" : "");
        Gate.Check($"key {mods}{(k.key == " " ? "Space" : k.key)}", got == k.want, got == k.want ? Esc(got ?? "null") : $"got {Esc(got ?? "null")} want {Esc(k.want ?? "null")}");
    }
    t.Feed("\x1b[?1h");
    Gate.Check("key ArrowUp in DECCKM = SS3", t.EncodeKey("ArrowUp", "ArrowUp", false, false, false, false) == "\x1bOA", "");
    t.Feed("\x1b=");
    Gate.Check("keypad 5 in DECKPAM = SS3 u", t.EncodeKey("5", "Numpad5", false, false, false, false, 3) == "\x1bOu", "");
    string paste = Replies(t, ""); var sb = new StringBuilder();
    PtyDataHandler h = d => sb.Append(Encoding.UTF8.GetString(d));
    t.Data += h;
    t.Paste("a\nb"); string p1 = sb.ToString(); sb.Clear();
    t.Feed("\x1b[?2004h"); t.Paste("x\r\ny\x1b[201~z"); string p2 = sb.ToString(); sb.Clear();
    t.Feed("\x1b[?1000h\x1b[?1006h"); t.MouseReport(MouseAction.Press, 0, 4, 2); t.MouseReport(MouseAction.Release, 0, 4, 2); t.MouseReport(MouseAction.WheelUp, 0, 4, 2, ctrl: true);
    string m1 = sb.ToString(); sb.Clear();
    t.Feed("\x1b[?1006l"); t.MouseReport(MouseAction.Press, 2, 0, 0); string m2 = sb.ToString(); sb.Clear();
    bool moveIgnored = !t.MouseReport(MouseAction.Move, 0, 1, 1);
    t.Feed("\x1b[?1004h"); t.FocusChanged(true); t.FocusChanged(false); string fo = sb.ToString(); sb.Clear();
    t.Data -= h;
    Gate.Check("paste: newlines → CR", p1 == "a\rb", Esc(p1));
    Gate.Check("bracketed paste (end marker stripped)", p2 == "\x1b[200~x\ryz\x1b[201~", Esc(p2));
    Gate.Check("mouse SGR press / release / ctrl+wheel", m1 == "\x1b[<0;5;3M\x1b[<0;5;3m\x1b[<80;5;3M", Esc(m1));
    Gate.Check("mouse X10 bytes, right button", m2 == "\x1b[M\x22\x21\x21", Esc(m2));
    Gate.Check("mode 1000 ignores motion", moveIgnored, "");
    Gate.Check("focus events 1004", fo == "\x1b[I\x1b[O", Esc(fo));
}
// throughput
{
    var big = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 200000).Select(i => $"\x1b[3{i % 8}mThe quick brown fox {i} jumps 中文\x1b[m\r\n")));
    var t = new TerminalEmulator(120, 40, 5000);
    t.Feed(big.AsSpan(0, 100000));
    var sw = Stopwatch.StartNew();
    t.Feed(big);
    double mbs = big.Length / 1e6 / sw.Elapsed.TotalSeconds;
    Gate.Check("parser throughput ≥ 50 MB/s (SGR + wide chars)", mbs >= 50, $"{big.Length / 1e6:F1} MB in {sw.ElapsedMilliseconds} ms = {mbs:F0} MB/s");
}

}
// ── part 2: ptys ──────────────────────────────────────────────────────────────
int fdBefore = 0;
if (Part(2)) {
Console.WriteLine();
Console.WriteLine("Terminal gate — part 2: real ptys");
Gate.Check("Pty.Supported", Pty.Supported, Environment.OSVersion.ToString());

// spawn, feed a model, act, wait for exit (or timeout), return (exit code, model)
(int code, TerminalEmulator term, Pty pty) Run(string file, string[] args, int cols = 80, int rows = 24, Action<Pty, TerminalEmulator, Func<string, int, bool>>? act = null, int timeoutMs = 5000, bool keep = false)
{
    var term = new TerminalEmulator(cols, rows);
    var p = Pty.Spawn(new PtyOptions { File = file, Args = args, Cols = cols, Rows = rows, Delivery = PtyDelivery.Manual });
    int code = int.MinValue;
    p.Data += d => term.Feed(d);
    term.Data += d => p.Write(d);
    p.Exited += c => code = c;
    bool WaitFor(string text, int ms)
    {
        long end = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < end) { p.Pump(); if (term.ScreenText().Contains(text) || term.AllText().Contains(text)) return true; Thread.Sleep(5); }
        return false;
    }
    act?.Invoke(p, term, WaitFor);
    long until = Environment.TickCount64 + timeoutMs;
    while (!p.HasExited && Environment.TickCount64 < until) { p.Pump(); Thread.Sleep(5); }
    p.Pump();
    if (!keep) p.Dispose();
    return (code, term, p);
}
fdBefore = Directory.GetFiles("/dev/fd").Length;
{
    var (c, t, _) = Run("/bin/echo", ["hello", "pty"]);
    Gate.Check("echo through a pty", c == 0 && t.RowText(0) == "hello pty", $"exit {c} '{t.RowText(0)}'");
    (c, t, _) = Run("stty", ["size"], 123, 45);
    Gate.Check("stty size = the size set", t.RowText(0) == "45 123", $"'{t.RowText(0)}'");
    (c, t, _) = Run("/bin/sh", ["-c", "trap 'echo WINCH $(stty size)' WINCH; echo ready; sleep 1; sleep 1"], 80, 24,
        (p, term, wait) => { wait("ready", 3000); p.Resize(120, 40); });
    Gate.Check("Resize → SIGWINCH seen by the child", t.AllText().Contains("WINCH 40 120"), Esc(t.AllText().Replace("\n", "|")));
    (c, t, _) = Run("/usr/bin/printf", ["\\033[31mRED\\033[0m \\033[1;38;5;208mORANGE\\033[0m"]);
    Gate.Check("printf colours land in the cells", t.CellAt(0, 0).Fg == TermColor.Indexed(1) && t.CellAt(4, 0).Fg == TermColor.Indexed(208) && t.CellAt(4, 0).Attr.HasFlag(CellAttr.Bold), Rows(t).Split('|')[0]);
    (c, _, _) = Run("/bin/sh", ["-c", "exit 7"]);
    Gate.Check("exit status", c == 7, $"{c}");
    (c, _, _) = Run("/bin/sh", ["-c", "kill -9 $$"]);
    Gate.Check("killed by a signal → 128 + n", c == 137, $"{c}");
    (c, t, _) = Run("/bin/sh", ["-c", "read x; echo got:$x"], 80, 24, (p, term, wait) => { Thread.Sleep(100); p.Write("abc\r"); });
    Gate.Check("Write reaches the child's stdin", t.AllText().Contains("got:abc"), "");
    (c, t, _) = Run("/bin/sh", ["-c", "echo $TERM $COLORTERM; pwd"]);
    Gate.Check("TERM / COLORTERM", t.RowText(0) == "xterm-256color truecolor", t.RowText(0));
    // job control: zsh owns the tty, Ctrl+C stops a foreground job, the shell comes back
    if (File.Exists("/bin/zsh"))
    {
        long stopAt = 0, backAt = 0;
        (c, t, _) = Run("/bin/zsh", ["-f"], 100, 24, (p, term, wait) =>
        {
            wait("%", 3000);
            p.Write("[[ -o monitor ]] && echo JOB-CONTROL-ON; ps -o tty= -p $$\r");
            wait("JOB-CONTROL-ON", 3000);
            p.Write("sleep 30; echo SLEEP-DONE\r");
            Thread.Sleep(300);
            stopAt = Environment.TickCount64;
            term.Input(term.EncodeKey("c", "KeyC", false, true, false, false)!);   // Ctrl+C through the key encoder
            p.Write("echo BACK-$((40+2))\r");
            if (wait("BACK-42", 3000)) backAt = Environment.TickCount64;
            p.Write("exit\r");
        });
        string all = t.AllText();
        Gate.Check("zsh: controlling tty + job control", all.Contains("JOB-CONTROL-ON") && Regex.IsMatch(all, @"\bttys?\d+|pts/\d+"), Esc(all.Split('\n').FirstOrDefault(l => l.Contains("tty")) ?? "no tty line"));
        Gate.Check("Ctrl+C stops the foreground job", backAt > 0 && !all.Split('\n').Any(l => l.Trim() == "SLEEP-DONE"), backAt > 0 ? $"shell back after {backAt - stopAt} ms" : "no prompt");
        Gate.Check("exit → Exited(0)", c == 0, $"{c}");
    }
    // full-screen programs on the alternate screen
    if (File.Exists("/usr/bin/vim"))
    {
        bool alt = false, tilde = false;
        (c, t, _) = Run("/usr/bin/vim", ["-u", "NONE", "-N", "-i", "NONE", "--noplugin"], 80, 24, (p, term, wait) =>
        {
            wait("~", 5000);
            Thread.Sleep(300); p.Pump();
            alt = term.IsAltScreen;
            tilde = Enumerable.Range(1, 10).Count(y => term.RowText(y).StartsWith('~')) >= 8;
            p.Write("ihello vim\x1b");
            Thread.Sleep(200); p.Pump();
            tilde &= term.RowText(0).StartsWith("hello vim");
            p.Write(":q!\r");
        });
        Gate.Check("vim draws on the alternate screen", alt && tilde, $"alt {alt} tildes+text {tilde}");
        Gate.Check("vim quits: exit 0, main screen back", c == 0 && !t.IsAltScreen, $"exit {c} alt {t.IsAltScreen}");
    }
    var lessFile = Gate.TempFile("less.txt");
    File.WriteAllLines(lessFile, Enumerable.Range(1, 200).Select(i => $"less line {i}"));
    if (Pty.FindOnPath("less") is { } less)
    {
        bool alt = false; string top = "";
        (c, t, _) = Run(less, [lessFile], 80, 24, (p, term, wait) =>
        {
            wait("less line 20", 5000);
            alt = term.IsAltScreen; top = term.RowText(0);
            p.Write(" ");                       // next page
            wait("less line 30", 3000);
            p.Write("q");
        });
        Gate.Check("less pages on the alternate screen", alt && top == "less line 1", $"alt {alt} '{top}'");
        Gate.Check("less quits (q): exit 0, main screen back", c == 0 && !t.IsAltScreen, $"exit {c}");
    }
    // Dispose: a child ignoring SIGHUP gets SIGKILL after 1 s; reaped
    var stubborn = Pty.Spawn(new PtyOptions { File = "/bin/sh", Args = ["-c", "trap '' HUP; sleep 30"], Delivery = PtyDelivery.Manual });
    int spid = stubborn.Pid;
    Thread.Sleep(200);
    stubborn.Dispose();
    Thread.Sleep(1600);
    bool gone = !Alive(spid);
    Gate.Check("Dispose: SIGHUP-ignoring child killed + reaped", gone, $"pid {spid} {(gone ? "gone" : "STILL THERE: " + PsLine(spid))}");
    Run("/bin/echo", ["warm-up"]);
    Thread.Sleep(200);
    fdBefore = Directory.GetFiles("/dev/fd").Length;
    for (int i = 0; i < 20; i++) Run("/bin/echo", ["x"]);
    Thread.Sleep(200);
    int fdAfter = Directory.GetFiles("/dev/fd").Length;
    Gate.Check("no fd leak (20 more ptys)", fdAfter <= fdBefore, $"/dev/fd {fdBefore} → {fdAfter}");
    Gate.Check("no live Pty left", Pty.LiveCount == 0, $"{Pty.LiveCount}");
    string zombies = Ps($"-o pid=,stat= -g {Environment.ProcessId}");
    Gate.Check("no zombie children", !Regex.IsMatch(zombies, @"\bZ"), zombies.Trim().Replace('\n', ' '));
}

}
static bool Alive(int pid) => Ps($"-o pid= -p {pid}").Trim().Length > 0;
static string PsLine(int pid) => Ps($"-o pid=,stat=,command= -p {pid}").Trim();
static string Ps(string args)
{
    var psi = new ProcessStartInfo("ps") { RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (var a in args.Split(' ')) psi.ArgumentList.Add(a);
    using var p = Process.Start(psi)!;
    string o = p.StandardOutput.ReadToEnd(); p.WaitForExit();
    return o;
}

// the hosting agent's variables never reach the claude under test (the game's player has none of them)
static Dictionary<string, string?> CleanEnv()
{
    var env = new Dictionary<string, string?>();
    foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
        if (e.Key is string k && (k.StartsWith("CLAUDE", StringComparison.Ordinal) || k.StartsWith("ANTHROPIC_", StringComparison.Ordinal) || k.StartsWith("MCP_", StringComparison.Ordinal) || k == "AI_AGENT"))
            env[k] = null;
    return env;
}

// ── part 3: the user's claude ─────────────────────────────────────────────────
string? claude = Pty.FindOnPath("claude", null, "~/.local/bin");
if (doClaude && claude != null && Part(3))
{
    Console.WriteLine();
    Console.WriteLine("Terminal gate — part 3: the user's claude (" + claude + ")");
    var term = new TerminalEmulator(100, 30);
    var p = Pty.Spawn(new PtyOptions { File = claude, Args = ["--version"], Env = CleanEnv(), Cols = 100, Rows = 30, Delivery = PtyDelivery.Manual });
    p.Data += d => term.Feed(d);
    int code = int.MinValue; p.Exited += c => code = c;
    long end = Environment.TickCount64 + 20000;
    while (!p.HasExited && Environment.TickCount64 < end) { p.Pump(); Thread.Sleep(10); }
    p.Dispose();
    string ver = term.ScreenText().Trim();
    Gate.Check("claude --version", code == 0 && Regex.IsMatch(ver, @"\d+\.\d+\.\d+ \(Claude Code\)"), Esc(ver));

    if (doView)
    {
        string dir = Path.Combine(Gate.RunDir, "claude-new-folder");
        Directory.CreateDirectory(dir);
        string png = Gate.TempFile("claude_first_screen.png");
        // Esc at frame 330 answers the trust prompt's "Esc to cancel" (claude exits by itself); a welcome screen gets /exit
        var run = Gate.TryRunSketchOn(Gate.WebGpu, "sketches/terminal.cs", ["--cmd", "claude --model haiku", "--cwd", dir, "--shot", png,
            "--frames", "300", "--hidden", "--nostats", "--dump", "--clean-env"], 300);
        string o = run.Output;
        var screens = Regex.Matches(o, @"TERMINAL screen frame \d+\n([\s\S]*?)(?=\n\[|\nTERMINAL|$)");
        string screen = screens.Count > 0 ? screens[^1].Groups[1].Value : "";
        bool first = screen.Contains("trust") || screen.Contains("Welcome") || screen.Contains("Claude Code");
        Gate.Check("claude's first screen in a TerminalView", first && File.Exists(png), Esc(string.Join(" / ", screen.Split('\n').Where(l => l.Trim().Length > 0).Take(3))));
        if (File.Exists(png)) SaveShot(png, "gate-claude-first-screen");
        // a second run that answers it: Esc (trust prompt: cancel) — claude must exit by itself
        var run2 = Gate.TryRunSketchOn(Gate.WebGpu, "sketches/terminal.cs", ["--cmd", "claude --model haiku", "--cwd", dir, "--shot", Gate.TempFile("claude_exit.png"),
            "--frames", "420", "--hidden", "--nostats", "--clean-env", "--keys", "300:<Esc>|340:/exit<Enter>"], 300);
        var ex = Regex.Match(run2.Output, @"TERMINAL exit (-?\d+)");
        Gate.Check("claude exits cleanly from the view (Esc / /exit)", ex.Success, ex.Success ? $"exit {ex.Groups[1].Value}" : "no exit seen");
        Thread.Sleep(500);
        string left = Ps("-axo pid=,command=");
        bool none = !left.Split('\n').Any(l => l.Contains("claude --model haiku"));
        Gate.Check("no claude process left running", none, none ? "" : string.Join(" ; ", left.Split('\n').Where(l => l.Contains("claude --model haiku"))));
    }
}
else Gate.Info(doClaude ? "claude not found on PATH / ~/.local/bin: part 3 skipped" : "part 3 skipped (--no-claude)");

// ── part 4: the view ──────────────────────────────────────────────────────────
if (doView && Part(4))
{
    Console.WriteLine();
    Console.WriteLine("Terminal gate — part 4: TerminalView (WebGPU)");
    string png = Gate.TempFile("zsh_colours.png");
    var r = Gate.TryRunSketchOn(Gate.WebGpu, "sketches/terminal.cs", ["--cmd", "/bin/zsh -f", "--shot", png, "--frames", "330", "--hidden", "--nostats", "--size", "1200x760",
        "--keys", "40:printf '\\e[41m    \\e[0m \\e[1;32mGREEN\\e[0m ╭──╮ ▐▛███▜▌ 中文 ✻'<Enter>", "--window", "90-330", "--dump"], 300);
    string o = r.Output;
    var w = Regex.Match(o, @"TERMINAL window 90-330: frames (\d+) frame avg ([\d.]+) p95 ([\d.]+) max ([\d.]+) ms fps ([\d.]+) \| renders (\d+) render avg ([\d.]+) max ([\d.]+) ms \| rows (\d+) \| cpu/frame avg ([\d.]+)");
    bool shot = File.Exists(png);
    Gate.Check("zsh in a TerminalView", shot && o.Contains("GREEN"), shot ? "" : o[^Math.Min(400, o.Length)..]);
    if (shot)
    {
        var im = GateImage.Load(png);
        int red = 0, green = 0;
        for (int y = 0; y < im.Height; y++)
            for (int x = 0; x < im.Width; x++)
            {
                var px = im[x, y];
                if (px.R > 180 && px.G < 60 && px.B < 60) red++;
                if (px.G > 150 && px.R < 140 && px.B < 140) green++;
            }
        Gate.Check("colours drawn (41m background, 1;32m text)", red > 200 && green > 50, $"red px {red}, green px {green}");
        SaveShot(png, "gate-zsh");
    }
    if (w.Success)
    {
        double F(int g) => double.Parse(w.Groups[g].Value, CultureInfo.InvariantCulture);
        int renders = int.Parse(w.Groups[6].Value);
        double seconds = F(1) * F(2) / 1000;
        Gate.Check("idle: only the cursor blink draws (≤ 2.5 renders/s)", renders / seconds <= 2.5, $"{renders} renders in {seconds:F1} s, render avg {F(7):F3} ms, frame avg {F(2):F2} ms, cpu/frame {F(10):F2} ms");
    }
    else Gate.Check("idle window measured", false, o[^Math.Min(400, o.Length)..]);

    // selection, wheel scrollback, mouse reports — real DOM mouse events (SimulatedInput)
    var m = Gate.TryRunSketchOn(Gate.WebGpu, "sketches/terminal.cs", ["--cmd", "/bin/zsh -f", "--shot", Gate.TempFile("mouse.png"), "--frames", "330", "--hidden", "--nostats", "--dump",
        "--keys", "30:clear; printf 'alpha beta-gamma delta\\nsecond line here\\n'<Enter>|140:seq 1 300<Enter>|200:x|230:<BS>printf '\\e[?1000h\\e[?1006h'; cat -v<Enter>|290:<C-c>",
        "--mouse", "80:down 0 0|82:move 10 0|84:up 10 0|100:dbl 8 0|120:triple 3 1|170:wheel-5 3 3|205:move 3 3|260:click 4 2"], 300);
    string Sel(int frame) => Regex.Match(m.Output, $@"TERMINAL selection '(.*?)' viewport (\d+) frame {frame}\b").Groups[1].Value;
    int Vp(int frame) => int.TryParse(Regex.Match(m.Output, $@"TERMINAL selection '.*?' viewport (\d+) frame {frame}\b").Groups[1].Value, out var v) ? v : -1;
    Gate.Check("drag selects (cells, trailing blanks trimmed)", Sel(86) == "alpha beta", $"'{Sel(86)}'");
    Gate.Check("double-click selects a word", Sel(102) == "beta-gamma", $"'{Sel(102)}'");
    Gate.Check("triple-click selects the line", Sel(122) == "second line here", $"'{Sel(122)}'");
    Gate.Check("wheel scrolls back 3 lines a notch", Vp(172) == 15, $"viewport {Vp(172)}");
    Gate.Check("typing returns to the bottom", Vp(207) == 0, $"viewport {Vp(207)}");
    Gate.Check("mouse reports when the program asks (1000 + 1006)", m.Output.Contains("^[[<0;5;3M") && m.Output.Contains("^[[<0;5;3m"), m.Output.Contains("^[[<0;5;3M") ? "" : m.Output[^Math.Min(500, m.Output.Length)..]);

    // [lx-term2] incremental rendering == a full redraw, and the page shows exactly the canvas: a game shell's menu completion
    // (reverse-video items moving between rows under an ED + CUU redraw, lx-shell's exact bytes) and updates that change rows in
    // every way the model can (inverse → normal, EL / DCH / ECH on inverse runs, scroll regions, RI / IL / DL, alt screen,
    // reverse video, OSC 4 / 11 colours, a full-screen scroll, wide characters overwritten), at dpr 1 and 2
    const string P = @"\e[0;34m┌──(\e[1;34mm0th㉿lumen\e[0;34m)-[\e[0;1m~\e[0;34m]\e[0m\r\n\e[0;34m└─\e[1;34m$\e[0m ";
    const string B = @"\e[?25l\r\e[4C\e[J\e[32mls\e[0m \e[32m-l\e[0m ";
    string lines = string.Concat(Enumerable.Range(0, 40).Select(i => $@"\e[7m {i} \e[0m line {i}\r\n"));
    string feed = string.Join("|",
        $"20:{P}", $@"30:{B}~/\e[?25h",
        $@"40:{B}~/\r\nCompleting file\r\n\e[1;34mDesktop/\e[0m    \e[1;34mDocuments/\e[0m  \e[1;34mDownloads/\e[0m\e[2A\r\e[12C\e[?25h",
        $@"60:{B}~/Desktop/\r\nCompleting file\r\n\e[7mDesktop/  \e[0m  \e[1;34mDocuments/\e[0m  \e[1;34mDownloads/\e[0m\e[2A\r\e[20C\e[?25h",
        $@"80:{B}~/Documents/\r\nCompleting file\r\n\e[1;34mDesktop/  \e[0m  \e[7mDocuments/\e[0m  \e[1;34mDownloads/\e[0m\e[2A\r\e[22C\e[?25h",
        $@"100:\e[H\e[2J\e[7mINVERSE ROW 0\e[0m\r\n\e[7mINV1\e[0m normal\r\n\e[41;37mred bg\e[0m\r\nfour\r\nfive\r\nsix",
        $@"110:\e[1;1H\e[K\e[2;3H\e[2P\e[3;1H\e[7mXX\e[27m\e[3;5H\e[3X",
        $@"130:\e[2;4r\e[4;1H\n\n\e[r\e[1;1H\eM\e[3;1H\e[2L\e[1M",
        $@"150:\e[?1049h\e[7mALT\e[0m\e[?1049l\e[?5h",
        $@"170:\e[?5l\e]4;1;#00ff00\a\e[31mgreen\e[0m\e]11;#202040\a",
        $@"190:\e[H\e[2J{lines}中文\e[1D\e[2Dx");
    foreach (var dpr in new[] { "1", "2" })
    {
        string shotV = Gate.TempFile($"verify_{dpr}.png"), canvasV = Gate.TempFile($"verify_canvas_{dpr}.png");
        var v = Gate.TryRunSketchOn(Gate.WebGpu, "sketches/terminal.cs", ["--nopty", "--noblink", "--offscreen", "--dpr", dpr, "--size", "900x300",
            "--feed", feed, "--verify", "50,70,90,120,140,160,180,200", "--verify-canvas", canvasV, "--shot", shotV, "--frames", "210", "--hidden", "--nostats"], 300);
        var ms = Regex.Matches(v.Output, @"TERMINAL verify (\d+): (\d+) px differ \(max (\d+)\)");
        int bad = ms.Count(mm => mm.Groups[2].Value != "0");
        Gate.Check($"dpr {dpr}: incremental render == full redraw (8 states)", ms.Count == 8 && bad == 0,
            ms.Count == 8 ? string.Join(" ", ms.Select(mm => $"f{mm.Groups[1].Value}:{mm.Groups[2].Value}")) : v.Output[^Math.Min(500, v.Output.Length)..]);
        var cm = Regex.Match(v.Output, @"TERMINAL canvas ([\d.]+) ([\d.]+) ([\d.]+) ([\d.]+)");
        if (cm.Success && File.Exists(shotV) && File.Exists(canvasV))
        {
            var shotImg = GateImage.Load(shotV); var cv = GateImage.Load(canvasV);
            int ox = (int)Math.Round(double.Parse(cm.Groups[1].Value, CultureInfo.InvariantCulture)), oy = (int)Math.Round(double.Parse(cm.Groups[2].Value, CultureInfo.InvariantCulture));
            int n = 0, max = 0;
            for (int y = 0; y < cv.Height && oy + y < shotImg.Height; y++)
                for (int x = 0; x < cv.Width && ox + x < shotImg.Width; x++)
                {
                    var a = shotImg[ox + x, oy + y]; var b = cv[x, y];
                    int d = Math.Max(Math.Abs(a.R - b.R), Math.Max(Math.Abs(a.G - b.G), Math.Abs(a.B - b.B)));
                    if (d > 1) n++; max = Math.Max(max, d);
                }
            Gate.Check($"dpr {dpr}: the page shows the canvas 1:1", n == 0, $"{cv.Width}x{cv.Height} at {ox},{oy}: {n} px differ by > 1 (max {max})");
            if (dpr == "1") SaveShot(shotV, "gate-verify-dpr1");
        }
        else Gate.Check($"dpr {dpr}: canvas read back", false, v.Output[^Math.Min(500, v.Output.Length)..]);
    }

    string png2 = Gate.TempFile("stream.png");
    var s = Gate.TryRunSketchOn(Gate.WebGpu, "sketches/terminal.cs", ["--stream", "400", "--shot", png2, "--frames", "400", "--hidden", "--nostats", "--size", "1600x900", "--window", "60-390"], 300);
    var sw = Regex.Match(s.Output, @"TERMINAL window 60-390: frames (\d+) frame avg ([\d.]+) p95 ([\d.]+) max ([\d.]+) ms fps ([\d.]+) \| renders (\d+) render avg ([\d.]+) max ([\d.]+) ms \| rows (\d+) \| cpu/frame avg ([\d.]+) ms \| glyphs (\d+) cols (\d+) rows (\d+)");
    if (sw.Success)
    {
        double F(int g) => double.Parse(sw.Groups[g].Value, CultureInfo.InvariantCulture);
        Gate.Check("stream: a render every frame", int.Parse(sw.Groups[6].Value) >= int.Parse(sw.Groups[1].Value) * 0.9, $"{sw.Groups[6].Value} renders / {sw.Groups[1].Value} frames ({sw.Groups[12].Value}x{sw.Groups[13].Value} cells)");
        Gate.Check("stream holds 60 fps (avg frame ≤ 17.5 ms)", F(2) <= 17.5, $"avg {F(2):F2} p95 {F(3):F2} max {F(4):F2} ms, {F(5):F1} fps; render avg {F(7):F3} max {F(8):F3} ms; cpu/frame {F(10):F2} ms; rows {sw.Groups[9].Value}");
        if (File.Exists(png2)) SaveShot(png2, "gate-stream");
    }
    else Gate.Check("stream window measured", false, s.Output[^Math.Min(600, s.Output.Length)..]);
}

void SaveShot(string png, string name)
{
    if (shotsDir == null) return;
    Directory.CreateDirectory(shotsDir);
    var jpg = Path.Combine(shotsDir, name + ".jpg");
    Gate.Exec("sips", ["-s", "format", "jpeg", "-s", "formatOptions", "85", png, "--out", jpg]);
    Gate.Info("shot " + jpg);
}

return Gate.Report("TERMINAL GATE PASSED", "TERMINAL GATE FAILED");
