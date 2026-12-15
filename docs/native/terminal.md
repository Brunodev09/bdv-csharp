# Terminal — PTY, xterm emulator, `TerminalView` (`BdvEngine.Terminal`)

A real terminal for any BdvEngine game, editor or tool: run a program on a pseudo-terminal (`Pty`), interpret what it
prints like xterm does (`TerminalEmulator`), and show it in the DOM with keyboard, mouse, selection and clipboard
(`TerminalView`, drawn on the GPU). Full-screen TUIs work as in a real terminal — Claude Code (Ink), vim, less, htop, zsh
with its line editor. A game can also drive the same model with its own fake shell (no process at all).

```csharp
using BdvEngine.Terminal;                           // Pty, PtyOptions, TerminalEmulator, TerminalTheme, TerminalRenderer
using BdvEngine.Dom.Components;                     // TerminalView, TerminalViewProps, TerminalViewHandle
using static BdvEngine.Dom.Components.Html;         // C(TerminalView, …)

var term = new TerminalEmulator(cols: 80, rows: 24, scrollback: 5000);
var pty = Pty.Spawn(new PtyOptions { File = "zsh", Args = ["-f"], Cwd = home, Cols = term.Cols, Rows = term.Rows });
pty.Data += bytes => term.Feed(bytes);              // program output → screen     (main thread, batched per frame)
term.Data += bytes => pty.Write(bytes);             // keys, paste, mouse, replies → program
term.Resized += (cols, rows) => pty.Resize(cols, rows);   // the view fits the grid to its box → SIGWINCH
pty.Exited += code => { /* back to your shell; pty.Dispose() */ };

Render(C(TerminalView, new TerminalViewProps { Terminal = term, Class = "xfce-term", FontSize = 13, AutoFocus = true }), host);
```

Sketch: `dotnet run sketches/terminal.cs` (a window with `/bin/zsh -f`; `-- --cmd "vim -u NONE"`, `--script`, `--shot`).
Gate: `dotnet run tools/check_terminal.cs`.

## API

### `Pty` — a program on a pseudo-terminal

| Member | |
|---|---|
| `Pty.Spawn(PtyOptions o)` / `Pty.Spawn(file, params args)` | start it. Throws `FileNotFoundException` (not on PATH), `PlatformNotSupportedException`, `IOException` (system error, message has errno text) |
| `PtyOptions.File` | absolute path or a name looked up on PATH (the child's PATH when `Env` sets one) |
| `PtyOptions.Args` / `ArgV0` | arguments after argv[0]; argv[0] (default the file name; `"-zsh"` = login shell) |
| `PtyOptions.Cwd` | working directory (must exist) |
| `PtyOptions.Env` | `Dictionary<string,string?>` applied over the inherited environment; `null` value = remove the variable |
| `PtyOptions.InheritEnv` (true) / `TerminalEnv` (true) | start from this process's environment / set `TERM=xterm-256color`, `COLORTERM=truecolor`, `TERM_PROGRAM=BdvTerminal`, a UTF-8 `LANG` if no locale is set, and drop variables that name another terminal (iTerm, kitty, WezTerm, VTE, tmux, screen, Windows Terminal, `COLUMNS`/`LINES`) |
| `PtyOptions.Cols` / `Rows` / `PixelWidth` / `PixelHeight` | initial window size (TIOCSWINSZ) |
| `PtyOptions.Delivery` | `EventLoop` (default: output / exit posted to the engine's event loop = the DOM tick, main thread, one batch per frame) or `Manual` (call `Pump()`) |
| `event PtyDataHandler Data` | `(ReadOnlySpan<byte> data)` — output, valid during the call |
| `event Action<int> Exited` | the child exited and **all its output was delivered first**: exit status, or 128 + signal (what shells print) |
| `Write(ReadOnlySpan<byte>)` / `Write(string)` | to the program's input (UTF-8); never blocks (a writer thread does the writes) |
| `Resize(cols, rows, pxW = 0, pxH = 0)` | new size; the program gets SIGWINCH (only when it changed) |
| `Kill(signal = SIGHUP)` | signal the child's process group (and the child) |
| `Dispose()` | SIGHUP to the process group, SIGKILL after 1 s if still alive, every descriptor closed, the child reaped (no zombie); no `Exited` after it |
| `Pid`, `Program` (resolved path), `TtyName`, `Cols`, `Rows` | |
| `Running`, `HasExited`, `ExitCode`, `ExitSignal`, `WaitForExit(ms)` | `Running` = not reaped; `HasExited` = `Exited` fired |
| `Pump(maxBytes)` | deliver waiting output + exit now on the calling thread (`Manual` delivery, tests) |
| `Pty.FindOnPath(name, pathVar = null, params extraDirs)` | full path of an executable or null — e.g. `Pty.FindOnPath("claude", null, "~/.local/bin")` |
| `Pty.BuildEnv(o)` | the environment a child would get |
| `Pty.Supported`, `Pty.LiveCount` | platform check; undisposed ptys (leak checks) |
| statics `MaxPendingBytes` (4 MB), `MaxDeliverBytes` (1 MB), `ExitGraceMs` (150) | backpressure: the reader stops reading (the child blocks on write) while 4 MB wait; a flood is handed over 1 MB per frame; a grandchild holding the tty open delays `Exited` at most 150 ms |

All ptys still running when the process exits get SIGHUP (then SIGKILL after 300 ms) — a game never leaves a child behind.

### `TerminalEmulator` — the screen model

| Member | |
|---|---|
| `new TerminalEmulator(cols = 80, rows = 24, scrollback = 5000)` | |
| `Feed(ReadOnlySpan<byte>)` / `Feed(string)` | what the program (or your shell) prints: UTF-8 + escape sequences |
| `event PtyDataHandler Data` | bytes **for the program**: encoded keys / paste / mouse / focus from the view, and replies to queries (DA, DSR, CPR, DECRQM, OSC 10/11 …) — wire it to `pty.Write` (a fake shell reads its keystrokes here) |
| `Input(bytes)` / `Input(string)` | send bytes to the program as if typed (raises `Data`) |
| `Resize(cols, rows)` + `event Action<int,int> Resized` | the view calls `Resize`; forward `Resized` to `pty.Resize`. The main screen re-wraps (`Reflow`, default true) |
| `event Action Changed` | something visible changed (≤ once per `Feed`) — the view redraws on it |
| `event TitleChanged(string)`, `Bell()`, `ClipboardWrite(string)` (OSC 52), `Notification(title, body)` (OSC 9 / 777), `WorkingDirectoryChanged(url)` (OSC 7) | |
| `Cols`, `Rows`, `CursorX`, `CursorY`, `PendingWrap`, `CursorVisible`, `CursorShape`, `CursorBlink`, `Title`, `IsAltScreen` | state |
| modes: `ApplicationCursorKeys`, `ApplicationKeypad`, `BracketedPaste`, `FocusEvents`, `MouseTracking`, `MouseEncoding`, `AutoWrap`, `OriginMode`, `InsertMode`, `ReverseVideo`, `SynchronizedOutput` | read-only |
| `Buffer` (shown), `Main`, `Alt` : `ScreenBuffer` | `buf[y]` = screen row `TermLine`; `buf.Line(i)` (0 = oldest scrollback); `ScrollbackCount`, `LineCount`, `Trimmed` |
| `TermLine.Cells` (`Cell[]`), `Wrapped`, `Version` | `Cell` = `Ch` (code point, or a cluster id ≥ `TermColor.ClusterBase`), `Fg` / `Bg` / `Ul` (`TermColor`: 0 default, `Palette \| i`, `Rgb \| 0xRRGGBB`), `Flags` (`CellAttr` + OSC 8 link id) |
| `CellAt(x, y)`, `RowText(y)`, `ScreenText()`, `AllText()`, `LineText(line)`, `CellText(cell)`, `ClusterText(ch)`, `LinkUri(id)` | reading the screen (tests, a shell's own logic, accessibility) |
| `ViewportOffset` | lines scrolled back (0 = live); new output keeps a scrolled-back view on the same lines |
| `Scrollback` (lines kept), `Reflow` | |
| `EncodeKey(key, code, shift, ctrl, alt, meta, location)` → `string?` / `SendKey(…)` | xterm key encoding of a DOM `KeyboardEvent` (null = text that arrives as keypress, or a host shortcut) |
| `AltIsMeta` (true) / `ShiftEnter` ("\r") | Alt+key → ESC + key; what Shift+Enter sends (`"\x1b\r"` makes Shift+Enter a newline in Claude Code's prompt) |
| `Paste(text)` | CR line ends, bracketed when the program enabled it |
| `FocusChanged(bool)` | CSI I / CSI O when the program asked (1004) |
| `EncodeMouse(…)` / `MouseReport(action, button, col, row, shift, alt, ctrl, px, py)` | X10 / normal / button / any-event tracking in default, UTF-8, SGR, urxvt, SGR-pixel encodings |
| `Theme` | colours the model answers OSC 4 / 10 / 11 / 12 queries with (the view sets it from its theme) |
| `PaletteOverrides`, `ForegroundOverride`, `BackgroundOverride`, `CursorColorOverride`, `PaletteColor(i)` | what programs set with OSC 4 / 10 / 11 / 12 |
| `Reset()` | RIS |
| `ResetInputModes()` | after a program that ended without cleaning up: main screen, cursor shown, no mouse / focus / paste / sync modes, normal keys, full scroll region, default pen — content and scrollback kept |
| statics `ProgramName` ("BdvTerminal", XTVERSION), `DeviceAttributes` (DA1), `SecondaryDeviceAttributes` (DA2) | |

### `TerminalView` (component) — `C(TerminalView, new TerminalViewProps { … })`

A focusable `<div class="bdv-term">` (tabindex 0) holding a GPU `<canvas class="bdv-term-canvas">`. **Size it with CSS**
(`width`/`height`, `flex: 1`, grid …): columns and rows follow its box, the font and the ancestors' CSS transforms (the
drawing buffer is the element's size in device pixels, so text stays sharp inside MOTHLIGHT's scaled 1600×900 screen).

| Prop | |
|---|---|
| `Terminal` | the model (required) |
| `Class`, `Style` | on the host div (base CSS: `position: relative; overflow: hidden; outline: none; user-select: none; cursor: text`) |
| `Theme` (`TerminalTheme`) | colours (below); default `TerminalTheme.Default` |
| `FontFamily` ("Menlo, 'DejaVu Sans Mono', 'IBM Plex Mono', monospace"), `FontSize` (13, CSS px), `LineHeight` (1.0), `Padding` (4, CSS px) | |
| `CursorShape` (Block), `CursorBlink` (true) | used until the program sets one (DECSCUSR) |
| `AutoFocus`, `CopyOnSelect`, `AllowClipboardWrite` (OSC 52, true) | |
| `OnResize(cols, rows)`, `OnFocusChange(bool)`, `OnLinkClick(url)` (Cmd/Ctrl-click on an OSC 8 link or a plain URL) | |
| `OnKey(KeyboardEvent) → bool` | first look at every keydown: return true to take it (the terminal ignores it) — game hotkeys |
| `Handle` (`Ref<TerminalViewHandle>`) | `Focus()`, `Blur()`, `Focused`, `Copy()`, `Paste(text?)`, `SelectAll()`, `ClearSelection()`, `Selection`, `SelectionText`, `HasSelection`, `ScrollToBottom()`, `ScrollLines(n)`, `Refresh()`, `Renderer` (stats), `Scale`, `Element` |

Input: keys → `EncodeKey` (arrows / Home / End / PgUp / PgDn / Insert / Delete / F1–F12 with modifiers, Ctrl+letters and
Ctrl+symbols, Alt = ESC prefix, Shift+Tab, Enter, Backspace = DEL, Escape, application cursor keys and keypad), typed
text (keypress, any layout) → UTF-8; Cmd+C / Ctrl+Shift+C copy, Cmd+V / Ctrl+Shift+V / Shift+Insert / middle click
paste, Cmd+A select all, Shift+PageUp / PageDown scroll back; keys the terminal takes are cancelled (`preventDefault` +
`stopPropagation`, as xterm.js does), so a page's own Esc / Tab handlers don't fire while the user types into a program, and a
focused view makes `DOM.wantsKeyboard` true like a text field (game hotkeys stand down; Cmd / Meta shortcuts still pass through); mouse drag selects (double-click word, triple-click line,
Alt-drag block, Shift-click extends) or is reported when the program asked (Shift bypasses); the wheel scrolls the
scrollback, or is reported, or sends arrow keys on the alternate screen (`less`, `man`). Typing scrolls to the bottom.

`TerminalTheme` (record, `with { … }`): `Foreground`, `Background`, `BackgroundAlpha` (window shows through the default
background), `Cursor`, `CursorText`, `SelectionBackground`, `SelectionForeground`, `Ansi` (16 colours; `TerminalTheme.Tango`
default, `TerminalTheme.XTerm`), `BoldIsBright`; the 256-colour cube and greys are derived. Presets `Default`, `Light`.

### A game's own shell in the same view

No process needed: the shell writes into the model and reads the user's keys from `Data`.

```csharp
var term = new TerminalEmulator();
PtyDataHandler shellKeys = bytes => shell.OnKeys(Encoding.UTF8.GetString(bytes));
term.Data += shellKeys;   // "\r" Enter, "\x7f" Backspace, "\x1b[A" Up, "\x03" Ctrl+C,
                                                                       // "\x1b[200~…\x1b[201~" paste (if you enabled 2004) …
shell.Print = s => term.Feed(s);            // "\x1b[1;34m┌──(\x1b[1;34mm0th㉿lumen\x1b[0;34m)-[\x1b[0m~\x1b[34m]\r\n└─\x1b[1;34m$\x1b[0m "
// line editing is the shell's: echo typed text with Feed, "\b \b" erases a character, "\x1b[K" the rest of the line …

// `claude` typed: hand the same model to a real program, then take it back
var pty = Pty.Spawn(new PtyOptions { File = Pty.FindOnPath("claude", null, "~/.local/bin")!, Args = args, Cwd = realDir,
                                     Cols = term.Cols, Rows = term.Rows });
PtyDataHandler toPty = b => pty.Write(b);
Action<int, int> resize = (c, r) => pty.Resize(c, r);
term.Data -= shellKeys; term.Data += toPty; term.Resized += resize;
pty.Data += b => term.Feed(b);
pty.Exited += code => { term.Data -= toPty; term.Resized -= resize; pty.Dispose(); term.Data += shellKeys; shell.Prompt(); };
```

Programs that use the alternate screen (vim, less) restore the shell's screen when they exit; Claude Code draws inline (no
alternate screen) and leaves its last frame in the scrollback, like in a real terminal. If a program dies without resetting
its modes (mouse, bracketed paste, cursor hidden), call `term.ResetInputModes()` before the next prompt (what shells do).
Note: `claude` asks the terminal's background colour (OSC 11) and synchronized-output support (DECRQM 2026) at start;
`term.Theme` answers the first — set it to the view's theme.

### Drawing without the DOM

`TerminalRenderer` draws a model into any `RenderTexture` (a 3D in-world monitor, the editor): `SetFont(family,
sizeInPixels, lineHeight)`, `GridSize(w, h)` → `term.Resize`, then `Render(term, target, new TerminalRenderState { Focused,
CursorOn, DefaultCursorShape, Selection })` whenever `term.ContentVersion` moved (main thread, GPU context).

## How it works

### Pty

- **macOS / Linux**: `posix_openpt` + `grantpt` + `unlockpt` + `ptsname_r`; the window size is set with `TIOCSWINSZ` while the
  parent holds the slave open (XNU zeroes the size on a tty's first open). The child starts with `posix_spawn` —
  `POSIX_SPAWN_SETSID` (a new session), `SETSIGDEF` for every signal (.NET ignores SIGPIPE, and ignored dispositions survive
  `exec`), an empty `SETSIGMASK`, `POSIX_SPAWN_CLOEXEC_DEFAULT` on macOS (none of the game's descriptors leak into the child),
  file actions that open the slave as fd 0 and dup it to 1 / 2, and `addchdir_np` for the working directory. Never `fork()`.
- **The controlling terminal.** glibc runs `setsid` before the file actions, so the slave opened by them becomes the
  session's controlling tty. XNU runs the file actions *first*: the child would have no controlling tty (zsh: no job
  control, Ctrl+C can't reach a foreground job, `ps` shows `??`). node-pty ships a `spawn-helper` binary for this; here the
  child is `/bin/sh -c 'exec 0<>"$tty" 1>&0 2>&0; exec "$@"'` — the session leader opens the tty again (that open makes it the
  controlling tty) and `exec`s the program in place: same pid, same process group, nothing left behind. `argv[0]` is the
  program's path (`ArgV0` uses `exec -a`).
- **Variadic calls** (`ioctl`, `fcntl`): Apple's arm64 ABI passes variadic arguments on the stack; the P/Invokes pad the
  register arguments so the real one lands there (`PtyNative.cs`).
- **Threads**: a reader (`poll` on the master + a wake pipe, 64 KB reads), a writer (a queue; a child that stops reading never
  blocks the game), a waiter (`waitpid`). Output goes into a double buffer handed to the event loop with one
  `JsEventLoop.Post` per batch: the DOM tick feeds a whole frame's output to the model before the view draws. Backpressure:
  4 MB pending stops the reader; at most 1 MB is delivered per tick.
- **Exit**: the waiter reaps the child (exit status, or 128 + signal); `Exited` fires once the reader has seen the end of the
  output (EOF / EIO), or 150 ms after the exit when a grandchild keeps the tty open. `Dispose` sends SIGHUP (+ SIGCONT) to the
  process group, SIGKILL after 1 s, wakes the reader, joins the writer and closes the master, the wake pipe and (already)
  the parent's slave. All live ptys get SIGHUP when the game exits (`AppDomain.ProcessExit`).
- **Windows**: ConPTY (`CreatePseudoConsole`, `PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE`, `ResizePseudoConsole`) behind the same
  API — compiled everywhere, **not exercised yet** (no Windows machine on this job).

### The model

`TerminalEmulator` is the VT500 state machine (Paul Williams', vt100.net) fed with UTF-8: ground / escape / CSI / DCS / OSC /
SOS-PM-APC states, parameters with `:` sub-parameters, private markers and intermediates; ESC / CAN / SUB anywhere; an OSC ends
with BEL or ST (replies use the same terminator); strings are capped at 1 MB. A run of printable ASCII is written straight
into the cells (≈ 150–170 MB/s with SGR changes and wide characters, M4). Lines are `Cell[]` (20 bytes a cell) in a ring
(`ScreenBuffer`): a full-screen scroll is O(1), and once the scrollback is full the oldest line is recycled as the new bottom
row — no allocation per line. A line's `Version` moves on every change, so a renderer redraws only rows whose line object or
version changed.

xterm's rules, as implemented: pending wrap on the last column (CR / cursor moves cancel it); a wide character that doesn't
fit wraps and leaves the last cell blank; writing over half of a wide character blanks the other half; erase uses the current
background (BCE); scroll regions (lines scrolled out of a region that starts at the top of the main screen go to the
scrollback, SU / DL never do); origin mode; the 1049 alternate screen saves / restores the cursor and pen per screen; REP;
DECALN; DEC special graphics (`ESC ( 0`); combining marks, ZWJ sequences, skin tones and regional-indicator flags join one
cell; VS16 widens a narrow emoji to two cells (what `string-width` — Ink, Claude Code — counts). Resizing the main screen
re-wraps soft-wrapped lines (blank rows below the cursor go first when it gets shorter, rows return from the scrollback when
it gets taller, a cursor right after a full line keeps its pending wrap); the alternate screen is cut / padded.

Replies (`Data`): DA1 `ESC[?62;22c`, DA2 `ESC[>0;276;0c` (xterm.js's), DA3, DSR 5 / 6 / `?6` / `?15` / `?25` / `?26` /
`?996` (dark / light scheme), DECRQM for every mode it knows (unknown = 0, so `?2026` reports synchronized output supported),
DECRQSS (`m`, `r`, `SP q`, `"q`, `"p`), XTVERSION `DCS >|BdvTerminal(1.0) ST`, XTGETTCAP (`TN`, `Co`, `RGB`, the rest "not
found"), XTWINOPS 14 / 16 / 18 / 19 / 20 / 21 / 22 / 23, OSC 4 / 10 / 11 / 12 `?` queries. The kitty keyboard query
`CSI ? u` gets **no** answer — the protocol's "not supported" (programs follow it with DA1 and see that answer instead).

### The view

`TerminalRenderer` draws on the GPU like kitty / Alacritty / xterm.js's WebGL renderer: a cell texture (RGBA8, 4 texels a
cell: glyph slot + flags, resolved foreground, background, underline colour) where only rows whose line changed are encoded
and uploaded; a glyph atlas (premultiplied RGBA bytes owned by the renderer, uploaded by the exact rectangle of the glyphs
added) filled on demand by the engine's Canvas2D — Chrome's text raster, CoreText fallback fonts, colour emoji kept in colour
(detected per glyph); and **one** full-screen pass (`FullscreenPass` into the GPU canvas' drawing buffer) that composes
backgrounds, glyphs, the cursor (block / underline / bar, hollow when unfocused), underlines (single, double, curly as an
anti-aliased sine, dotted, dashed, in their own colour), strike-through and overline. Box drawing (U+2500–257F: light,
heavy, double, dashed, rounded arcs, diagonals), block elements and shades (U+2580–259F) and Powerline triangles are drawn
by code to fill the cell exactly, so frames and Claude Code's block logo join with no gaps whatever the line height.
Glyphs wider than their cells (fallback fonts) are squeezed in, never overlap a neighbour.

The view sizes the drawing buffer to the element's content box in device pixels — `getBoundingClientRect` / `offsetWidth`
gives the ancestors' CSS transform scale, times `devicePixelRatio` — so text is rendered at its final pixel size inside
MOTHLIGHT's scaled 1600×900 screen and shown 1:1 (`image-rendering: pixelated`). It redraws in an animation frame only
when something changed: the model's `Changed` event, the cursor blink (every 530 ms while focused), selection, focus,
resize. While the program holds a synchronized update (`CSI ? 2026 h` … `l`, Claude Code wraps every frame in one) the
last complete frame stays on screen (at most `SyncTimeoutMs`, 1 s).

## Performance

Measured by `tools/check_terminal.cs` (M4, WebGPU, `--hidden`, paced 60 Hz, dpr 2; 2026-12-04):

| | |
|---|---|
| idle (zsh prompt, focused, cursor blinking) | 2 renders a second (the blink), 0.09–0.10 ms of CPU each; nothing between them |
| claude-like stream, 199 × 57 cells, 3 coloured lines + a spinner line a frame inside synchronized updates | 60.0 fps (frame avg 16.67 ms, p95 17.5, max 17.9); one render a frame: 0.41 ms avg, 1.1 ms max (every row re-encoded: the screen scrolls each frame; ASCII glyphs through a direct table) |
| parser | 150–170 MB/s of SGR-coloured text with wide characters (in-process) |
| glyph atlas | 1024² RGBA (4 MB) to start, doubles up to 4096² when one frame needs more glyphs; a glyph is rasterised once (Canvas2D, ~0.1–1 ms) and uploaded as its own rectangle |
| memory | 20 B a cell: 5000 lines of scrollback at 200 columns = 20 MB (set `Scrollback` lower for many terminals); the cell texture is 16 B a visible cell |

## Gate

`dotnet run tools/check_terminal.cs [-- --no-claude] [-- --no-view] [-- --shots <dir>]` — part 1, the model against expected
screens, replies and encodings (in-process); part 2, real ptys (echo, `stty size`, SIGWINCH, colours, exit codes, job control +
Ctrl+C, vim and less on the alternate screen, Dispose of a SIGHUP-ignoring child, no zombie, no fd leak); part 3, the user's
`claude --version` and Claude Code's first screen in a TerminalView, exiting by itself (Esc / `/exit`), no process left; part 4,
the view's pixels, idle cost, a 60 fps claude-like stream, and **incremental rendering == a full redraw** (a game shell's
menu-completion redraw with reverse-video items moving between rows, plus inverse → normal, EL / DCH / ECH on inverse runs,
scroll regions, RI / IL / DL, alt screen, reverse video, OSC 4 / 11, a full-screen scroll, wide characters overwritten — read
back from the GPU canvas before and after a forced full redraw, 0 px may differ, dpr 1 and 2) and the page showing the canvas
1:1. `sketches/terminal.cs -- --nopty --feed "frame:bytes|…" --verify f1,f2 --noblink` replays any byte sequence the same way.

## Known gaps

- Windows ConPTY: written, not run.
- No sixel / kitty graphics / iTerm images; no kitty keyboard protocol (programs fall back to legacy keys, as in xterm).
- DECDWL / DECDHL (double-width / -height lines) are kept but drawn single; DECLRMM (left/right margins) and rectangular
  edits (DECCRA, DECFRA …) are not implemented; SL / SR ignored.
- The blink attribute (SGR 5) is drawn steady.
- IME composition: text arrives through keypress only (what the engine's DOM delivers); dead keys follow the engine's input.
- Bidirectional text is not reordered.
