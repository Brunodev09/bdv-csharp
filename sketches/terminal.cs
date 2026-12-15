#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [lx-term] A real terminal in a window: a TerminalView running a program on a Pty (dev tool, docs/native/terminal.md).
//
//   dotnet run sketches/terminal.cs                                   # /bin/zsh -f in a window
//   dotnet run sketches/terminal.cs -- --cmd "claude --model haiku"   # any program (args split on spaces)
//   dotnet run sketches/terminal.cs -- --cmd "vim -u NONE" --script "90:ihello\e|150::q!\r" --shot out.png --frames 200
//
// --script "frame:text|frame:text": typed into the terminal at those frames (\r \n \e \t \xNN escapes) — the bytes go
// through TerminalEmulator.Input like keys. --keys "frame:Key[+Mods]|…" presses real DOM keys (SimulatedInput) instead.
// --font-size 13, --font "Menlo", --scale 1.0 (CSS transform on the page, like MOTHLIGHT's screen), --theme light,
// --size 1200x760, --cwd DIR, --clean-env (drop CLAUDE* / ANTHROPIC_* / MCP_* variables of a hosting agent; on by default
// for claude), --perf (prints render / frame stats every second), --stream N (a built-in colour stream for N frames).
using BdvEngine;
using BdvEngine.Dom;
using BdvEngine.Dom.Components;
using BdvEngine.Terminal;
using System.Globalization;
using System.Text;
using static BdvEngine.Dom.DOM;
using static BdvEngine.Dom.Components.Html;

var argv = Environment.GetCommandLineArgs();
string? Arg(string name) { int i = Array.IndexOf(argv, name); return i >= 0 && i + 1 < argv.Length ? argv[i + 1] : null; }
bool Flag(string name) => Array.IndexOf(argv, name) >= 0;
string cmd = Arg("--cmd") ?? "/bin/zsh -f";
double fontSize = double.Parse(Arg("--font-size") ?? "13", CultureInfo.InvariantCulture);
string font = Arg("--font") ?? "Menlo, 'DejaVu Sans Mono', monospace";
double scale = double.Parse(Arg("--scale") ?? "1", CultureInfo.InvariantCulture);
string? cwd = Arg("--cwd");
bool perf = Flag("--perf");
int stream = int.Parse(Arg("--stream") ?? "0");
var parts = cmd.Split(' ', StringSplitOptions.RemoveEmptyEntries);
bool cleanEnv = Flag("--clean-env") || Path.GetFileName(parts[0]) == "claude";

static string Unescape(string s)
{
    var sb = new StringBuilder();
    for (int i = 0; i < s.Length; i++)
    {
        if (s[i] != '\\' || i + 1 >= s.Length) { sb.Append(s[i]); continue; }
        char c = s[++i];
        switch (c)
        {
            case 'r': sb.Append('\r'); break;
            case 'n': sb.Append('\n'); break;
            case 'e': sb.Append('\x1b'); break;
            case 't': sb.Append('\t'); break;
            case 'x': sb.Append((char)Convert.ToInt32(s.Substring(i + 1, 2), 16)); i += 2; break;
            default: sb.Append(c); break;
        }
    }
    return sb.ToString();
}
var script = new List<(int Frame, string Text)>();
if (Arg("--script") is { } sc)
    foreach (var item in sc.Split('|'))
    {
        int c = item.IndexOf(':');
        script.Add((int.Parse(item[..c]), Unescape(item[(c + 1)..])));
    }

// --keys "60:echo hi<Enter>|90:<C-c>": real DOM key events (SimulatedInput): text = character events, <Name> = a key press
// (Enter Tab Esc BS Del Up Down Left Right Home End PgUp PgDn F1…F12 or a letter) with C- / A- / S- / M- modifier prefixes
var keys = new List<(int Frame, string Seq)>();
if (Arg("--keys") is { } ks)
    foreach (var item in ks.Split('|')) { int c = item.IndexOf(':'); keys.Add((int.Parse(item[..c]), item[(c + 1)..])); }
// a character as a real key press: keydown (+ Shift), the character event, keyup — the order GLFW delivers them
static void TypeChars(string text)
{
    const string shifted = ")!@#$%^&*(";
    foreach (char c in text)
    {
        Key? k = null; bool shift = false;
        if (c >= 'a' && c <= 'z') k = Key.A + (c - 'a');
        else if (c >= 'A' && c <= 'Z') { k = Key.A + (c - 'A'); shift = true; }
        else if (c >= '0' && c <= '9') k = Key.Number0 + (c - '0');
        else if (shifted.IndexOf(c) >= 0) { k = Key.Number0 + shifted.IndexOf(c); shift = true; }
        else
        {
            (k, shift) = c switch
            {
                ' ' => (Key.Space, false), '-' => (Key.Minus, false), '_' => (Key.Minus, true), '=' => (Key.Equal, false), '+' => (Key.Equal, true),
                '[' => (Key.LeftBracket, false), '{' => (Key.LeftBracket, true), ']' => (Key.RightBracket, false), '}' => (Key.RightBracket, true),
                ';' => (Key.Semicolon, false), ':' => (Key.Semicolon, true), '\'' => (Key.Apostrophe, false), '"' => (Key.Apostrophe, true),
                ',' => (Key.Comma, false), '<' => (Key.Comma, true), '.' => (Key.Period, false), '>' => (Key.Period, true),
                '/' => (Key.Slash, false), '?' => (Key.Slash, true), '\\' => (Key.Backslash, false), '|' => (Key.Backslash, true),
                '`' => (Key.GraveAccent, false), '~' => (Key.GraveAccent, true), _ => ((Key?)null, false),
            };
        }
        if (shift) SimulatedInput.keyDown(Key.ShiftLeft);
        if (k is Key kk) SimulatedInput.keyDown(kk);
        SimulatedInput.type(c.ToString());
        if (k is Key ku) SimulatedInput.keyUp(ku);
        if (shift) SimulatedInput.keyUp(Key.ShiftLeft);
    }
}
static void PressKeys(string seq)
{
    int i = 0;
    while (i < seq.Length)
    {
        int lt = seq.IndexOf('<', i);
        if (lt < 0) { TypeChars(seq[i..]); break; }
        if (lt > i) TypeChars(seq[i..lt]);
        int gt = seq.IndexOf('>', lt);
        string tok = seq[(lt + 1)..gt];
        i = gt + 1;
        var mods = new List<Key>();
        while (tok.Length > 2 && tok[1] == '-')
        {
            mods.Add(tok[0] switch { 'C' => Key.ControlLeft, 'A' => Key.AltLeft, 'S' => Key.ShiftLeft, _ => Key.SuperLeft });
            tok = tok[2..];
        }
        Key k = tok switch
        {
            "Enter" => Key.Enter, "Tab" => Key.Tab, "Esc" => Key.Escape, "BS" => Key.Backspace, "Del" => Key.Delete, "Up" => Key.Up,
            "Down" => Key.Down, "Left" => Key.Left, "Right" => Key.Right, "Home" => Key.Home, "End" => Key.End, "PgUp" => Key.PageUp,
            "PgDn" => Key.PageDown, "Space" => Key.Space,
            _ when tok.StartsWith('F') && tok.Length > 1 && char.IsDigit(tok[1]) => Key.F1 + (int.Parse(tok[1..]) - 1),
            _ => Key.A + (char.ToLowerInvariant(tok[0]) - 'a'),
        };
        foreach (var m in mods) SimulatedInput.keyDown(m);
        SimulatedInput.press(k);
        for (int m = mods.Count - 1; m >= 0; m--) SimulatedInput.keyUp(mods[m]);
    }
}

// --mouse "frame:act col row|…": act = down, up, move, click, dbl, triple, middle, wheel±N (notches; + = down / back in time
// is wheel-N), at the centre of cell (col, row); prints "TERMINAL selection '…' viewport N" at the end of the frame
var mouse = new List<(int Frame, string Act, int Col, int Row)>();
if (Arg("--mouse") is { } ms)
    foreach (var item in ms.Split('|'))
    {
        int c = item.IndexOf(':');
        var w = item[(c + 1)..].Split(' ');
        mouse.Add((int.Parse(item[..c]), w[0], int.Parse(w[1]), int.Parse(w[2])));
    }

// --nopty: no program (a game shell's situation); --feed "frame:text|…": text fed to the model as program output (escapes as
// in --script); --verify "f1,f2,…": at frame f the GPU canvas is read back, the renderer is forced to redraw everything, and
// at f+3 it is read back again — "TERMINAL verify f: N px differ" (incremental rendering must equal a full redraw);
// --noblink: a steady cursor (so the two read-backs can't straddle a blink)
var feeds = new List<(int Frame, string Text)>();
if (Arg("--feed") is { } fs)
    foreach (var item in fs.Split('|')) { int c = item.IndexOf(':'); feeds.Add((int.Parse(item[..c]), Unescape(item[(c + 1)..]))); }
var verify = (Arg("--verify") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToHashSet();
var verifyA = new Dictionary<int, byte[]>();
bool noPty = Flag("--nopty") || stream > 0;

var term = new TerminalEmulator(80, 24, 5000);
Pty? pty = null;
var theme = Arg("--theme") == "light" ? TerminalTheme.Light : new TerminalTheme
{
    Background = 0x1A1B22, Foreground = 0xE6E6E6, Cursor = 0xE6E6E6, SelectionBackground = 0x367BF0,
};
var handle = new Ref<TerminalViewHandle>();
int frame = 0, exitCode = -1;
var frameMs = new List<double>();
// --window A-B: frame times, renders and render cost between frames A and B, printed at B ("TERMINAL window …")
int winA = -1, winB = -1;
if (Arg("--window") is { } wv) { var ab = wv.Split('-'); winA = int.Parse(ab[0]); winB = int.Parse(ab[1]); }
int rendersAtA = 0; long rowsAtA = 0; double renderMsSum = 0, renderMsMax = 0; int lastRenders = 0;
var winFrames = new List<double>();
var winCpu = new List<double>();
var sw = System.Diagnostics.Stopwatch.StartNew();
double lastT = 0;

VNode App()
{
    return Div(new() { Class = "page", Style = new() { Transform = scale != 1 ? $"scale({scale.ToString(CultureInfo.InvariantCulture)})" : null } },
        Div(new() { Class = "bar" }, Span(new() { Id = "title" }, "terminal — " + cmd)),
        C(TerminalView, new TerminalViewProps { Terminal = term, Class = "term", FontFamily = font, FontSize = fontSize, Theme = theme, AutoFocus = true, Handle = handle, CursorBlink = !Flag("--noblink") }));
}

Sketch.Run(setup: w =>
{
    DOM.paintCanvasBackground = true;
    var css = document.createElement("style");
    css.textContent = $$"""
        html, body { margin: 0; height: 100%; background: #0d0e12; }
        .page { position: absolute; left: 0; top: 0; width: {{(100 / scale).ToString(CultureInfo.InvariantCulture)}}%; height: {{(100 / scale).ToString(CultureInfo.InvariantCulture)}}%; display: flex; flex-direction: column; transform-origin: 0 0; }
        .bar { height: 26px; flex: none; background: #2b2e39; color: #d0d4dc; font: 13px Helvetica; display: flex; align-items: center; padding: 0 10px; border-bottom: 1px solid #14151b; }
        .term { flex: 1; }
        """;
    document.head.appendChild(css);
    Render(C(App), document.body);
    if (noPty) return;
    var env = new Dictionary<string, string?>();
    if (cleanEnv)
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
            if (e.Key is string k && (k.StartsWith("CLAUDE", StringComparison.Ordinal) || k.StartsWith("ANTHROPIC_", StringComparison.Ordinal) || k.StartsWith("MCP_", StringComparison.Ordinal) || k == "AI_AGENT"))
                env[k] = null;
    pty = Pty.Spawn(new PtyOptions
    {
        File = parts[0], Args = parts[1..], Cwd = cwd, Env = env, Cols = term.Cols, Rows = term.Rows,
    });
    pty.Data += d => term.Feed(d);
    pty.Exited += code => { exitCode = code; Console.WriteLine($"TERMINAL exit {code}"); };
    term.Data += d => pty.Write(d);
    term.Resized += (c, r) => { pty.Resize(c, r); Console.WriteLine($"TERMINAL size {c}x{r}"); };
    term.TitleChanged += t => { var el = document.getElementById("title"); if (el != null) el.textContent = t; };
    Console.WriteLine($"TERMINAL spawned {pty.Program} pid {pty.Pid}");
},
update: (w, dt) =>
{
    frame++;
    double now = sw.Elapsed.TotalMilliseconds;
    if (frame > 1) frameMs.Add(now - lastT);
    lastT = now;
    foreach (var (f, text) in script) if (f == frame) term.Input(text);
    foreach (var (f, text) in feeds) if (f == frame) term.Feed(text);
    if (handle.Current is { } vh && (verify.Contains(frame) || verify.Contains(frame - 3)))
    {
        var gpu = ((HTMLCanvasElement)vh.Element.querySelector("canvas")!).gpuContext;
        if (gpu != null)
        {
            var px = gpu.snapshot().GetPixels();
            if (verify.Contains(frame)) { verifyA[frame] = px; vh.Refresh(); }
            else
            {
                var a = verifyA[frame - 3];
                int n = 0, max = 0;
                for (int i = 0; i < Math.Min(a.Length, px.Length); i += 4)
                {
                    int d = Math.Max(Math.Abs(a[i] - px[i]), Math.Max(Math.Abs(a[i + 1] - px[i + 1]), Math.Abs(a[i + 2] - px[i + 2])));
                    if (d > 0) { n++; max = Math.Max(max, d); }
                }
                Console.WriteLine($"TERMINAL verify {frame - 3}: {n} px differ (max {max}) of {a.Length / 4}{(a.Length != px.Length ? " SIZE CHANGED" : "")}");
                if (Arg("--verify-canvas") is { } vc && frame - 3 == verify.Max())
                {
                    // the canvas' own pixels + where the page shows them (device px): a gate compares them with the window shot
                    gpu.snapshot().SavePng(vc);
                    var cr = vh.Element.querySelector("canvas")!.getBoundingClientRect();
                    double dpr = DOM.devicePixelRatio;
                    Console.WriteLine(FormattableString.Invariant($"TERMINAL canvas {cr.left * dpr:F2} {cr.top * dpr:F2} {cr.width * dpr:F2} {cr.height * dpr:F2}"));
                }
            }
        }
    }
    foreach (var (f, seq) in keys) if (f == frame) PressKeys(seq);
    foreach (var (f, act, mc, mr) in mouse)
    {
        if (f != frame || handle.Current is not { } mh) continue;
        var rect = mh.Element.getBoundingClientRect();
        double k = rect.width / Math.Max(1, mh.Element.clientWidth) / mh.Scale;   // device px of the buffer → client px
        double cx = rect.left + (mh.Renderer.PadX + (mc + 0.5) * mh.Renderer.CellWidth) * k;
        double cy = rect.top + (mh.Renderer.PadY + (mr + 0.5) * mh.Renderer.CellHeight) * k;
        SimulatedInput.mouseMove(cx, cy);
        switch (act)
        {
            case "down": SimulatedInput.mouseDown(); break;
            case "up": SimulatedInput.mouseUp(); break;
            case "click": SimulatedInput.mouseDown(); SimulatedInput.mouseUp(); break;
            case "dbl": for (int i = 0; i < 2; i++) { SimulatedInput.mouseDown(); SimulatedInput.mouseUp(); } break;
            case "triple": for (int i = 0; i < 3; i++) { SimulatedInput.mouseDown(); SimulatedInput.mouseUp(); } break;
            case "middle": SimulatedInput.mouseDown(1); SimulatedInput.mouseUp(1); break;
            case var wa when wa.StartsWith("wheel"): SimulatedInput.wheel(double.Parse(wa[5..], CultureInfo.InvariantCulture)); break;
        }
    }
    if (mouse.Any(m => m.Frame + 2 == frame) && handle.Current is { } sh)
        Console.WriteLine($"TERMINAL selection '{sh.SelectionText.Replace("\n", "\\n")}' viewport {sh.Terminal.ViewportOffset} frame {frame}");
    if (stream > 0 && frame > 5 && frame <= 5 + stream)
    {
        // ~claude-like streaming: a few coloured lines a frame + a spinner line redrawn in place
        var sb = new StringBuilder("\x1b[?2026h");
        for (int i = 0; i < 3; i++) sb.Append($"\x1b[38;2;{(frame * 7) % 255};{120 + i * 30};200m⏺ streamed line {frame}.{i}\x1b[m — the quick brown fox jumps over the lazy dog {new string('·', frame % 40)}\r\n");
        sb.Append($"\x1b[2K\x1b[38;5;208m{"✻✳✶✢·"[frame % 5]} Thinking… ({frame} tokens)\x1b[m\r\x1b[?2026l");
        term.Feed(sb.ToString());
    }
    if (handle.Current is { } hr)
    {
        var r = hr.Renderer;
        if (frame == winA) { rendersAtA = r.Renders; rowsAtA = r.RowsEncoded; lastRenders = r.Renders; }
        if (frame > winA && frame <= winB)
        {
            winFrames.Add(frameMs[^1]);
            winCpu.Add(Engine.LastFrameWorkMs);
            if (r.Renders != lastRenders) { renderMsSum += r.LastRenderMs; renderMsMax = Math.Max(renderMsMax, r.LastRenderMs); lastRenders = r.Renders; }
        }
        if (frame == winB && winFrames.Count > 0)
        {
            var f = winFrames.OrderBy(x => x).ToArray();
            int n = r.Renders - rendersAtA;
            Console.WriteLine(FormattableString.Invariant($"TERMINAL window {winA}-{winB}: frames {f.Length} frame avg {f.Average():F2} p95 {f[(int)(f.Length * 0.95)]:F2} max {f[^1]:F2} ms fps {1000 / f.Average():F1} | renders {n} render avg {(n > 0 ? renderMsSum / n : 0):F3} max {renderMsMax:F3} ms | rows {r.RowsEncoded - rowsAtA} | cpu/frame avg {winCpu.Average():F2} ms | glyphs {r.GlyphsRasterized} cols {term.Cols} rows {term.Rows}"));
        }
    }
    if (perf && frame % 60 == 0 && frameMs.Count > 0)
    {
        var last = frameMs.TakeLast(60).ToArray();
        var r = handle.Current?.Renderer;
        Console.WriteLine($"TERMINAL perf frame {frame}: frame avg {last.Average():F2} ms max {last.Max():F2} | renders {r?.Renders} last {r?.LastRenderMs:F3} ms rows {r?.RowsEncoded} glyphs {r?.GlyphsRasterized} | dom {DOM.lastFrameMs:F2} ms");
    }
    if (Arg("--atlas") is { } ap && frame == int.Parse(Arg("--frames") ?? "30") - 1) handle.Current?.Renderer.SaveAtlas(ap);
    if (handle.Current is { } h && frame % 30 == 0 && Flag("--dump"))
        Console.WriteLine("TERMINAL screen frame " + frame + "\n" + h.Terminal.ScreenText());
},
hud: w => document.render(), title: "BdvEngine terminal", width: 1200, height: 760);

if (pty != null) { pty.Dispose(); pty.WaitForExit(2000); }   // (Dispose: SIGHUP; give the program its moment to exit)
