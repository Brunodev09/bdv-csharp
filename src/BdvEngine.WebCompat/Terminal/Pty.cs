using System.Runtime.InteropServices;
using System.Text;
using static BdvEngine.Terminal.PtyNative;

namespace BdvEngine.Terminal;

// [lx-term] A program under a pseudo-terminal — node-pty / forkpty for BdvEngine.
//
//   var pty = Pty.Spawn(new PtyOptions { File = "zsh", Args = ["-f"], Cols = 100, Rows = 30, Cwd = home });
//   pty.Data += bytes => term.Feed(bytes);           // on the DOM / event-loop thread, batched per frame
//   pty.Exited += code => …;                         // after the last output
//   pty.Write("ls\r"); pty.Resize(120, 40);          // the child gets SIGWINCH
//   pty.Dispose();                                   // SIGHUP to its process group (SIGKILL after 1 s), fds closed, reaped
//
// Threads: a reader (poll + read on the master), a writer (writes never block the caller) and a waiter (waitpid) per pty;
// output and the exit are handed to the engine's event loop (JsEventLoop.Post: the DOM tick runs them before timers and
// animation frames), or kept for Pump() with PtyDelivery.Manual. Docs: docs/native/terminal.md.

/// <summary>Receives a pty's output (valid only during the call).</summary>
public delegate void PtyDataHandler(ReadOnlySpan<byte> data);

/// <summary>How a <see cref="Pty"/> hands its output and exit to the program.</summary>
public enum PtyDelivery
{
    /// <summary>Posted to the engine's event loop (<c>JsEventLoop.Post</c>): the DOM tick delivers them on the main thread,
    /// every frame's output in one batch. The default.</summary>
    EventLoop,
    /// <summary>Kept until <see cref="Pty.Pump"/> is called (tests, consoles, non-DOM hosts).</summary>
    Manual,
}

/// <summary>What to run under a <see cref="Pty"/>.</summary>
public sealed class PtyOptions
{
    /// <summary>The program: an absolute path, or a name looked up on PATH (the child's PATH when <see cref="Env"/> sets one).</summary>
    public string File { get; set; } = "";
    /// <summary>Arguments after argv[0].</summary>
    public IReadOnlyList<string>? Args
    {
        get; set;
    }
    /// <summary>argv[0] (default: the program's file name). <c>"-zsh"</c> makes a login shell.</summary>
    public string? ArgV0
    {
        get; set;
    }
    /// <summary>Working directory of the child (default: the current directory).</summary>
    public string? Cwd
    {
        get; set;
    }
    /// <summary>Variables set over the inherited environment; a null value removes one.</summary>
    public IReadOnlyDictionary<string, string?>? Env
    {
        get; set;
    }
    /// <summary>Start from this process's environment (default true); false = only <see cref="Env"/> (+ the terminal variables).</summary>
    public bool InheritEnv { get; set; } = true;
    /// <summary>Terminal variables (default true): <c>TERM=xterm-256color</c>, <c>COLORTERM=truecolor</c>,
    /// <c>TERM_PROGRAM=BdvTerminal</c>, a UTF-8 <c>LANG</c> when no locale is set, and the variables that name another
    /// terminal (iTerm, kitty, WezTerm, VTE, tmux, screen, Windows Terminal, COLUMNS / LINES) removed — so the program
    /// talks to this emulator, not to the one the game was started from. <see cref="Env"/> is applied after.</summary>
    public bool TerminalEnv { get; set; } = true;
    public int Cols { get; set; } = 80;
    public int Rows { get; set; } = 24;
    /// <summary>The window's size in pixels (TIOCSWINSZ ws_xpixel / ws_ypixel; 0 = unknown).</summary>
    public int PixelWidth
    {
        get; set;
    }
    public int PixelHeight
    {
        get; set;
    }
    public PtyDelivery Delivery { get; set; } = PtyDelivery.EventLoop;
}

/// <summary>A child process on a pseudo-terminal (macOS, Linux; Windows: ConPTY). See the file header.</summary>
public sealed unsafe class Pty : IDisposable
{
    /// <summary>True where pseudo-terminals work (macOS, Linux, Windows 10 1809+).</summary>
    public static bool Supported => IsMac || IsLinux || (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763) && PtyWindows.Available);

    /// <summary>Output kept between deliveries before the reader stops reading (the child then blocks on its writes).</summary>
    public static int MaxPendingBytes = 4 << 20;
    /// <summary>Most output handed over in one delivery (a flood is spread over frames instead of stalling one).</summary>
    public static int MaxDeliverBytes = 1 << 20;
    /// <summary>After the child exits, how long to wait for the rest of its output (a grandchild may hold the tty open)
    /// before <see cref="Exited"/> fires anyway.</summary>
    public static int ExitGraceMs = 150;

    public int Pid
    {
        get; private set;
    }
    /// <summary>The resolved program path.</summary>
    public string Program { get; private set; } = "";
    /// <summary>The slave device (<c>/dev/ttys012</c>).</summary>
    public string TtyName { get; private set; } = "";
    public int Cols
    {
        get; private set;
    }
    public int Rows
    {
        get; private set;
    }
    public PtyDelivery Delivery
    {
        get;
    }

    /// <summary>The child is still running (not reaped yet).</summary>
    public bool Running => !_exited;
    /// <summary><see cref="Exited"/> has fired (all output delivered first).</summary>
    public bool HasExited => _exitDelivered;
    /// <summary>The exit status (0–255), or 128 + the signal number when a signal killed it (what shells report); null while running.</summary>
    public int? ExitCode => _exited ? _exitCode : null;
    /// <summary>The signal that killed the child, or null.</summary>
    public int? ExitSignal => _exited && _exitSignal > 0 ? _exitSignal : null;

    /// <summary>Output, on the delivery thread (see <see cref="PtyDelivery"/>).</summary>
    public event PtyDataHandler? Data;
    /// <summary>The child exited and its output has been delivered: the exit code (128 + signal when killed).</summary>
    public event Action<int>? Exited;

    /// <summary>Ptys created and not disposed yet (leak checks).</summary>
    public static int LiveCount => _live.Count;

    // ── state ──
    private int _master = -1, _wakeR = -1, _wakeW = -1;
    private PtyWindows? _win;
    private Thread? _reader, _writer, _waiter;
    private readonly object _lock = new();
    private byte[] _pending = new byte[16384], _spare = new byte[16384];
    private int _pendingCount;
    private volatile bool _eof, _exited, _disposed, _exitDelivered;
    private int _exitCode, _exitSignal;
    private long _exitTicks;
    private int _scheduled;
    private readonly Queue<byte[]> _writes = new();
    private readonly SemaphoreSlim _writeSignal = new(0);
    private int _fdsClosed, _readerDone;
    private static readonly List<Pty> _live = new();
    private static readonly List<Pty> _dying = new();   // disposed, SIGHUP sent, not reaped yet (the exit hook waits for them too)
    private static bool _exitHooked;

    private Pty(PtyDelivery delivery)
    {
        Delivery = delivery;
    }

    /// <summary>Start <paramref name="file"/> with <paramref name="args"/> (80×24, inherited environment + terminal variables).</summary>
    public static Pty Spawn(string file, params string[] args) => Spawn(new PtyOptions { File = file, Args = args });

    /// <summary>Start a program on a new pseudo-terminal. Throws <see cref="FileNotFoundException"/> when the program is not
    /// found, <see cref="PlatformNotSupportedException"/> where ptys don't exist, <see cref="IOException"/> on a system error.</summary>
    public static Pty Spawn(PtyOptions o)
    {
        if (string.IsNullOrEmpty(o.File))
            throw new ArgumentException("PtyOptions.File is empty");
        var env = BuildEnv(o);
        env.TryGetValue("PATH", out var childPath);
        string? path = FindOnPath(o.File, childPath);
        if (path == null)
            throw new FileNotFoundException($"Pty: '{o.File}' not found" + (o.File.Contains('/') ? "" : " on PATH"), o.File);
        var p = new Pty(o.Delivery) { Program = path, Cols = Math.Max(1, o.Cols), Rows = Math.Max(1, o.Rows) };
        if (OperatingSystem.IsWindows())
        {
            if (!Supported)
                throw new PlatformNotSupportedException("Pty: Windows needs ConPTY (Windows 10 1809 or later)");
            p._win = PtyWindows.Start(p, path, o, env);
            p.Pid = p._win.Pid;
        }
        else if (IsMac || IsLinux)
            p.StartUnix(path, o, env);
        else
            throw new PlatformNotSupportedException("Pty: pseudo-terminals are supported on macOS, Linux and Windows only");
        lock (_live)
        {
            _live.Add(p);
            if (!_exitHooked)
            {
                _exitHooked = true;
                AppDomain.CurrentDomain.ProcessExit += (_, _) => KillAllOnExit();
            }
        }
        p.StartThreads();
        return p;
    }

    /// <summary>The full path of an executable: <paramref name="name"/> itself when it holds a '/', else the first match on
    /// <paramref name="pathVar"/> (default: this process's PATH), then in <paramref name="extraDirs"/> (e.g. <c>~/.local/bin</c>).
    /// Null when nothing executable is found.</summary>
    public static string? FindOnPath(string name, string? pathVar = null, params string[] extraDirs)
    {
        if (string.IsNullOrEmpty(name))
            return null;
        bool win = OperatingSystem.IsWindows();
        if (name.Contains('/') || (win && (name.Contains('\\') || name.Contains(':'))))
        {
            var full = Path.GetFullPath(ExpandHome(name));
            return IsExecutable(full) ? full : null;
        }
        pathVar ??= Environment.GetEnvironmentVariable("PATH") ?? (win ? "" : "/usr/local/bin:/usr/bin:/bin");
        var exts = win ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries) : [""];
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Concat(extraDirs.Select(ExpandHome)))
            foreach (var ext in win && Path.HasExtension(name) ? [""] : exts)
            {
                var cand = Path.Combine(dir, name + ext);
                if (IsExecutable(cand))
                    return cand;
            }
        return null;
    }

    private static string ExpandHome(string p) => p == "~" || p.StartsWith("~/")
        ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + p[1..] : p;

    private static bool IsExecutable(string p)
    {
        try
        {
            if (!System.IO.File.Exists(p))
                return false;
            if (OperatingSystem.IsWindows())
                return true;
            var m = System.IO.File.GetUnixFileMode(p);
            return (m & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
        }
        catch { return false; }
    }

    private static readonly string[] _foreignTerminalVars =
    [
        "TERM_PROGRAM", "TERM_PROGRAM_VERSION", "TERM_SESSION_ID", "ITERM_SESSION_ID", "ITERM_PROFILE", "LC_TERMINAL",
        "LC_TERMINAL_VERSION", "KITTY_WINDOW_ID", "KITTY_PID", "KITTY_INSTALLATION_DIR", "KITTY_PUBLIC_KEY", "WEZTERM_EXECUTABLE",
        "WEZTERM_PANE", "WEZTERM_UNIX_SOCKET", "WEZTERM_CONFIG_DIR", "WEZTERM_CONFIG_FILE", "WEZTERM_EXECUTABLE_DIR",
        "VTE_VERSION", "TMUX", "TMUX_PANE", "STY", "WINDOW", "WT_SESSION", "WT_PROFILE_ID", "ALACRITTY_LOG", "ALACRITTY_SOCKET",
        "ALACRITTY_WINDOW_ID", "GHOSTTY_RESOURCES_DIR", "GHOSTTY_BIN_DIR", "TERMINAL_EMULATOR", "KONSOLE_VERSION",
        "KONSOLE_DBUS_SESSION", "COLUMNS", "LINES", "TERMINFO", "VSCODE_INJECTION", "VSCODE_GIT_IPC_HANDLE",
    ];

    /// <summary>The environment a child gets for these options (ordinal keys).</summary>
    public static Dictionary<string, string> BuildEnv(PtyOptions o)
    {
        var env = new Dictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (o.InheritEnv)
            foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
                if (e.Key is string k && e.Value is string v)
                    env[k] = v;
        if (o.TerminalEnv)
        {
            foreach (var k in _foreignTerminalVars)
                env.Remove(k);
            env["TERM"] = "xterm-256color";
            env["COLORTERM"] = "truecolor";
            env["TERM_PROGRAM"] = "BdvTerminal";
            env["TERM_PROGRAM_VERSION"] = TerminalEmulator.Version;
            bool utf8 = (env.GetValueOrDefault("LC_ALL") ?? env.GetValueOrDefault("LC_CTYPE") ?? env.GetValueOrDefault("LANG") ?? "")
                .Contains("UTF-8", StringComparison.OrdinalIgnoreCase);
            if (!utf8)
            {
                env["LANG"] = "en_US.UTF-8";
                if (env.ContainsKey("LC_ALL"))
                    env["LC_ALL"] = "en_US.UTF-8";
            }
        }
        if (!env.ContainsKey("PATH"))
            env["PATH"] = Environment.GetEnvironmentVariable("PATH") ?? "/usr/local/bin:/usr/bin:/bin";
        if (o.Env != null)
            foreach (var (k, v) in o.Env)
                if (v == null)
                    env.Remove(k);
                else
                    env[k] = v;
        return env;
    }

    // ── Unix start ──────────────────────────────────────────────────────────────

    private void StartUnix(string path, PtyOptions o, Dictionary<string, string> env)
    {
        int master = posix_openpt(O_RDWR | O_NOCTTY | (IsLinux ? O_CLOEXEC : 0));
        if (master < 0)
            throw new IOException("Pty: posix_openpt failed: " + ErrText(Errno));
        int slave = -1;
        byte* slavePath = null, cpath = null, ccwd = null;
        byte** argv = null, envp = null;
        int argc = 0, envc = 0;
        var fa = NativeMemory.AllocZeroed(512);
        var attr = NativeMemory.AllocZeroed(512);
        byte* sigdef = stackalloc byte[256], sigmask = stackalloc byte[256];
        bool faInit = false, attrInit = false;
        try
        {
            if (IsMac)
                Fcntl(master, F_SETFD, FD_CLOEXEC);
            if (grantpt(master) != 0)
                throw new IOException("Pty: grantpt failed: " + ErrText(Errno));
            if (unlockpt(master) != 0)
                throw new IOException("Pty: unlockpt failed: " + ErrText(Errno));
            var nameBuf = stackalloc byte[256];
            if (ptsname_r(master, nameBuf, 256) != 0)
                throw new IOException("Pty: ptsname_r failed: " + ErrText(Errno));
            TtyName = Marshal.PtrToStringUTF8((nint)nameBuf) ?? "";
            slavePath = Utf8z(TtyName);
            // the parent holds the slave open until the child has it: XNU zeroes the window size on the first open of a
            // tty, so the size is set while it is open, and survives the child's open
            slave = open2(slavePath, O_RDWR | O_NOCTTY | O_CLOEXEC);
            if (slave < 0)
                throw new IOException($"Pty: open {TtyName} failed: " + ErrText(Errno));
            SetWinSize(master, Cols, Rows, o.PixelWidth, o.PixelHeight);

            if (posix_spawn_file_actions_init(fa) != 0)
                throw new IOException("Pty: posix_spawn_file_actions_init failed");
            faInit = true;
            if (o.Cwd != null)
            {
                if (!Directory.Exists(o.Cwd))
                    throw new DirectoryNotFoundException($"Pty: working directory '{o.Cwd}' does not exist");
                ccwd = Utf8z(o.Cwd);
                if (posix_spawn_file_actions_addchdir_np(fa, ccwd) != 0)
                    throw new IOException("Pty: posix_spawn_file_actions_addchdir_np failed");
            }
            if (posix_spawn_file_actions_addopen(fa, 0, slavePath, O_RDWR, 0) != 0)
                throw new IOException("Pty: addopen failed");
            posix_spawn_file_actions_adddup2(fa, 0, 1);
            posix_spawn_file_actions_adddup2(fa, 0, 2);

            if (posix_spawnattr_init(attr) != 0)
                throw new IOException("Pty: posix_spawnattr_init failed");
            attrInit = true;
            // a new session (the slave becomes its controlling tty), every signal back to its default (.NET ignores SIGPIPE:
            // ignored dispositions survive exec), nothing blocked; macOS: no other descriptor of ours leaks into the child
            short flags = (short)(POSIX_SPAWN_SETSID | POSIX_SPAWN_SETSIGDEF | POSIX_SPAWN_SETSIGMASK | (IsMac ? POSIX_SPAWN_CLOEXEC_DEFAULT_MAC : 0));
            posix_spawnattr_setflags(attr, flags);
            new Span<byte>(sigdef, 256).Clear();
            new Span<byte>(sigmask, 256).Clear();
            SigFill(sigdef);
            SigDel(sigdef, SIGKILL);
            SigDel(sigdef, IsMac ? 17 : 19);   // (SIGKILL / SIGSTOP can't be set)
            SigEmpty(sigmask);
            posix_spawnattr_setsigdefault(attr, sigdef);
            posix_spawnattr_setsigmask(attr, sigmask);

            string spawnPath = path;
            var args = new List<string>();
            if (IsMac)
            {
                // XNU runs posix_spawn's file actions BEFORE POSIX_SPAWN_SETSID, so the slave opened by them never becomes the
                // controlling terminal (no job control, Ctrl+C can't reach a foreground job, no SIGWINCH to the job). node-pty
                // ships a spawn-helper for this; /bin/sh does the same job: as the new session's leader it opens the tty again
                // (that open makes it the controlling tty), then execs the program in place (same pid, same process group).
                spawnPath = "/bin/sh";
                args.Add("sh");
                args.Add("-c");
                args.Add(o.ArgV0 != null ? "exec 0<>\"$1\" 1>&0 2>&0 || exit 127; shift; a0=\"$1\"; shift; exec -a \"$a0\" \"$@\""
                                         : "exec 0<>\"$1\" 1>&0 2>&0 || exit 127; shift; exec \"$@\"");
                args.Add("bdv-pty");
                args.Add(TtyName);
                if (o.ArgV0 != null)
                    args.Add(o.ArgV0);
                args.Add(path);
            }
            else
                args.Add(o.ArgV0 ?? Path.GetFileName(path));
            if (o.Args != null)
                args.AddRange(o.Args);
            argc = args.Count;
            argv = (byte**)NativeMemory.AllocZeroed((nuint)(argc + 1) * (nuint)sizeof(nint));
            for (int i = 0; i < argc; i++)
                argv[i] = Utf8z(args[i]);
            envc = env.Count;
            envp = (byte**)NativeMemory.AllocZeroed((nuint)(envc + 1) * (nuint)sizeof(nint));
            int ei = 0;
            foreach (var (k, v) in env)
                envp[ei++] = Utf8z(k + "=" + v);
            cpath = Utf8z(spawnPath);

            int pid;
            int rc = posix_spawn(&pid, cpath, fa, attr, argv, envp);
            if (rc != 0)
                throw new IOException($"Pty: posix_spawn '{spawnPath}' failed: " + ErrText(rc));
            Pid = pid;
            _master = master;
            master = -1;
            int* pfd = stackalloc int[2];
            if (pipe(pfd) != 0)
                throw new IOException("Pty: pipe failed: " + ErrText(Errno));
            _wakeR = pfd[0];
            _wakeW = pfd[1];
            Fcntl(_wakeR, F_SETFD, FD_CLOEXEC);
            Fcntl(_wakeW, F_SETFD, FD_CLOEXEC);
        }
        finally
        {
            if (slave >= 0)
                close(slave);
            if (master >= 0)
                close(master);
            if (faInit)
                posix_spawn_file_actions_destroy(fa);
            if (attrInit)
                posix_spawnattr_destroy(attr);
            NativeMemory.Free(fa);
            NativeMemory.Free(attr);
            Free(slavePath);
            Free(cpath);
            Free(ccwd);
            if (argv != null)
            {
                for (int i = 0; i < argc; i++)
                    Free(argv[i]);
                NativeMemory.Free(argv);
            }
            if (envp != null)
            {
                for (int i = 0; i < envc; i++)
                    Free(envp[i]);
                NativeMemory.Free(envp);
            }
        }
    }

    private static void SetWinSize(int fd, int cols, int rows, int pxW, int pxH)
    {
        var ws = new WinSize { ws_col = (ushort)Math.Clamp(cols, 1, 65535), ws_row = (ushort)Math.Clamp(rows, 1, 65535), ws_xpixel = (ushort)Math.Clamp(pxW, 0, 65535), ws_ypixel = (ushort)Math.Clamp(pxH, 0, 65535) };
        Ioctl(fd, TIOCSWINSZ, &ws);
    }

    private void StartThreads()
    {
        if (_win != null)
        {
            _reader = new Thread(_win.ReadLoop) { IsBackground = true, Name = $"bdv-pty-read {Pid}" };
            _writer = new Thread(WriteLoop) { IsBackground = true, Name = $"bdv-pty-write {Pid}" };
            _waiter = new Thread(_win.WaitLoop) { IsBackground = true, Name = $"bdv-pty-wait {Pid}" };
        }
        else
        {
            _reader = new Thread(ReadLoop) { IsBackground = true, Name = $"bdv-pty-read {Pid}" };
            _writer = new Thread(WriteLoop) { IsBackground = true, Name = $"bdv-pty-write {Pid}" };
            _waiter = new Thread(WaitLoop) { IsBackground = true, Name = $"bdv-pty-wait {Pid}" };
        }
        _reader.Start();
        _writer.Start();
        _waiter.Start();
    }

    // ── threads ─────────────────────────────────────────────────────────────────

    private void ReadLoop()
    {
        var buf = new byte[65536];
        var fds = stackalloc PollFd[2];
        try
        {
            while (!_disposed)
            {
                fds[0] = new PollFd { fd = _master, events = POLLIN };
                fds[1] = new PollFd { fd = _wakeR, events = POLLIN };
                int r = poll(fds, 2, -1);
                if (r < 0)
                {
                    if (Errno == EINTR)
                        continue;
                    break;
                }
                if (fds[1].revents != 0)
                    break;                      // Dispose
                if ((fds[0].revents & POLLNVAL) != 0)
                    break;
                if ((fds[0].revents & (POLLIN | POLLHUP | POLLERR)) == 0)
                    continue;
                nint n;
                fixed (byte* p = buf)
                    n = read(_master, p, (nuint)buf.Length);
                if (n > 0)
                {
                    Append(buf.AsSpan(0, (int)n));
                    continue;
                }
                if (n < 0)
                {
                    int e = Errno;
                    if (e == EINTR || IsAgain(e))
                        continue;
                }
                break;                                               // EOF / EIO: every slave descriptor is closed
            }
        }
        catch (Exception e) { Console.Error.WriteLine("[pty] reader: " + e.Message); }
        ReaderFinished();
    }

    /// <summary>(reader threads, both platforms) Queue output for delivery; blocks while too much is waiting.</summary>
    internal void Append(ReadOnlySpan<byte> data)
    {
        lock (_lock)
        {
            while (_pendingCount > MaxPendingBytes && !_disposed)
                Monitor.Wait(_lock, 100);
            if (_pendingCount + data.Length > _pending.Length)
                Array.Resize(ref _pending, Math.Max(_pending.Length * 2, _pendingCount + data.Length));
            data.CopyTo(_pending.AsSpan(_pendingCount));
            _pendingCount += data.Length;
        }
        Schedule();
    }

    internal void ReaderFinished()
    {
        _eof = true;
        Interlocked.Exchange(ref _readerDone, 1);
        Schedule();
        if (_disposed)
            CloseHandles();
    }

    private void WriteLoop()
    {
        try
        {
            while (true)
            {
                _writeSignal.Wait();
                byte[]? chunk;
                lock (_writes)
                    chunk = _writes.Count > 0 ? _writes.Dequeue() : null;
                if (chunk == null)
                {
                    if (_disposed)
                        break;
                    continue;
                }
                if (_win != null)
                {
                    if (!_win.Write(chunk))
                        break;
                    continue;
                }
                int off = 0;
                while (off < chunk.Length && !_disposed)
                {
                    nint n;
                    fixed (byte* p = &chunk[off])
                        n = write(_master, p, (nuint)(chunk.Length - off));
                    if (n > 0)
                    {
                        off += (int)n;
                        continue;
                    }
                    int e = Errno;
                    if (n < 0 && (e == EINTR))
                        continue;
                    if (n < 0 && IsAgain(e))
                    {
                        Thread.Sleep(1);
                        continue;
                    }
                    return;                                          // EIO: the child is gone
                }
            }
        }
        catch (Exception e) { Console.Error.WriteLine("[pty] writer: " + e.Message); }
    }

    private void WaitLoop()
    {
        int status = 0, r;
        do
            r = waitpid(Pid, &status, 0);
        while (r < 0 && Errno == EINTR);
        int code, sig = 0;
        if (r < 0)
            code = -1;                                        // (reaped elsewhere: no status)
        else if ((status & 0x7f) == 0)
            code = (status >> 8) & 0xff;  // WIFEXITED → WEXITSTATUS
        else
        {
            sig = status & 0x7f;
            code = 128 + sig;
        }              // WIFSIGNALED → 128 + WTERMSIG
        SetExited(code, sig);
    }

    internal void SetExited(int code, int sig)
    {
        _exitCode = code;
        _exitSignal = sig;
        _exitTicks = Environment.TickCount64;
        _exited = true;
        lock (_live)
            _dying.Remove(this);
        Schedule();
        // the reader normally sees EOF at once; if a grandchild keeps the tty open, deliver the exit after the grace period
        _ = Task.Delay(ExitGraceMs + 5).ContinueWith(_ => Schedule());
    }

    // ── delivery ────────────────────────────────────────────────────────────────

    private void Schedule()
    {
        if (Delivery != PtyDelivery.EventLoop)
            return;
        if (Interlocked.Exchange(ref _scheduled, 1) == 0)
            BdvEngine.Js.JsEventLoop.Post(DeliverTask);
    }

    private void DeliverTask()
    {
        Interlocked.Exchange(ref _scheduled, 0);
        if (Deliver(MaxDeliverBytes) >= MaxDeliverBytes)
            Schedule();   // more waiting: next task (next frame's tick)
    }

    /// <summary>Deliver waiting output (up to <paramref name="maxBytes"/>) and the exit on the calling thread — for
    /// <see cref="PtyDelivery.Manual"/>; harmless with the event loop. Returns the bytes delivered.</summary>
    public int Pump(int maxBytes = int.MaxValue) => Deliver(maxBytes);

    private int Deliver(int maxBytes)
    {
        byte[] buf;
        int n, rest;
        lock (_lock)
        {
            n = Math.Min(_pendingCount, maxBytes);
            if (n == _pendingCount)
            {
                (buf, _pending, _spare) = (_pending, _spare, _pending);
                _pendingCount = 0;
                rest = 0;
            }
            else
            {
                // a partial delivery keeps the rest in place (copy out what goes now)
                if (_spare.Length < n)
                    _spare = new byte[Math.Max(n, _spare.Length * 2)];
                _pending.AsSpan(0, n).CopyTo(_spare);
                buf = _spare;
                rest = _pendingCount - n;
                Buffer.BlockCopy(_pending, n, _pending, 0, rest);
                _pendingCount = rest;
            }
            Monitor.PulseAll(_lock);
        }
        if (n > 0)
        {
            try
            {
                Data?.Invoke(buf.AsSpan(0, n));
            }
            catch (Exception e) { Console.Error.WriteLine("[pty] Data handler: " + e); }
        }
        if (rest == 0 && _exited && !_exitDelivered && (_eof || Environment.TickCount64 - _exitTicks >= ExitGraceMs))
        {
            _exitDelivered = true;
            try
            {
                Exited?.Invoke(_exitCode);
            }
            catch (Exception e) { Console.Error.WriteLine("[pty] Exited handler: " + e); }
        }
        return n;
    }

    // ── control ─────────────────────────────────────────────────────────────────

    /// <summary>Send bytes to the program (its stdin, through the line discipline). Never blocks.</summary>
    public void Write(ReadOnlySpan<byte> data)
    {
        if (_disposed || data.IsEmpty)
            return;
        lock (_writes)
            _writes.Enqueue(data.ToArray());
        _writeSignal.Release();
    }

    /// <summary>Send text (UTF-8).</summary>
    public void Write(string text) => Write(Encoding.UTF8.GetBytes(text));

    /// <summary>Set the terminal size; the program gets SIGWINCH (when it changed).</summary>
    public void Resize(int cols, int rows, int pixelWidth = 0, int pixelHeight = 0)
    {
        cols = Math.Max(1, cols);
        rows = Math.Max(1, rows);
        if (_disposed)
            return;
        if (cols == Cols && rows == Rows && pixelWidth == 0 && pixelHeight == 0)
            return;
        Cols = cols;
        Rows = rows;
        if (_win != null)
        {
            _win.Resize(cols, rows);
            return;
        }
        if (_master >= 0)
            SetWinSize(_master, cols, rows, pixelWidth, pixelHeight);
    }

    /// <summary>Signal the child's process group (and the child): default SIGHUP — what closing a terminal window sends.
    /// Windows: terminates the process.</summary>
    public void Kill(int signal = SIGHUP)
    {
        if (_exited)
            return;
        if (_win != null)
        {
            _win.Kill();
            return;
        }
        kill(-Pid, signal);
        kill(Pid, signal);
    }

    /// <summary>Wait (blocking) for the child to exit; true when it has. Does not deliver anything.</summary>
    public bool WaitForExit(int timeoutMs)
    {
        long end = Environment.TickCount64 + timeoutMs;
        while (!_exited)
        {
            if (Environment.TickCount64 >= end)
                return false;
            Thread.Sleep(2);
        }
        return true;
    }

    /// <summary>Stop the child (SIGHUP to its process group, SIGKILL after 1 s if it is still there), close every descriptor,
    /// and reap it (no zombie). Output not delivered yet is dropped; <see cref="Exited"/> does not fire after this.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        lock (_live)
        {
            _live.Remove(this);
            if (!_exited)
                _dying.Add(this);
        }
        lock (_lock)
            Monitor.PulseAll(_lock);
        _writeSignal.Release();
        if (!_exited)
        {
            Kill(SIGHUP);
            if (_win == null)
                kill(-Pid, SIGCONT);
            _ = Task.Delay(1000).ContinueWith(_ => { if (!_exited) { if (_win != null) _win.Kill(); else { kill(-Pid, SIGKILL); kill(Pid, SIGKILL); } } });
        }
        if (_win != null)
            _win.Shutdown();
        else if (_wakeW >= 0)
        {
            byte b = 1;
            write(_wakeW, &b, 1);
        }
        if (Volatile.Read(ref _readerDone) == 1)
            CloseHandles();
    }

    private void CloseHandles()
    {
        if (Interlocked.Exchange(ref _fdsClosed, 1) == 1)
            return;
        // the writer may still be in write(): give it a moment (the child got SIGHUP; a dead child makes write fail at once)
        if (_writer != null && _writer != Thread.CurrentThread)
            _writer.Join(500);
        if (_win != null)
        {
            _win.Close();
            return;
        }
        if (_master >= 0)
        {
            close(_master);
            _master = -1;
        }
        if (_wakeR >= 0)
        {
            close(_wakeR);
            _wakeR = -1;
        }
        if (_wakeW >= 0)
        {
            close(_wakeW);
            _wakeW = -1;
        }
    }

    private static void KillAllOnExit()
    {
        Pty[] all;
        lock (_live)
            all = _live.Concat(_dying).Where(p => !p._exited).ToArray();
        if (all.Length == 0)
            return;
        foreach (var p in all)
        if (!p._exited)
            p.Kill(SIGHUP);
        long end = Environment.TickCount64 + 300;
        while (Environment.TickCount64 < end && all.Any(p => !p._exited))
            Thread.Sleep(5);
        foreach (var p in all)
        if (!p._exited)
        {
            if (p._win != null)
                p._win.Kill();
            else
            {
                kill(-p.Pid, SIGKILL);
                kill(p.Pid, SIGKILL);
            }
        }
    }

    public override string ToString() => $"Pty({Pid} {Program} {Cols}x{Rows}{(_exited ? $" exited {_exitCode}" : "")})";
}
