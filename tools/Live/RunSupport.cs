using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Silk.NET.Maths;
using Silk.NET.OpenGL;
using Silk.NET.Windowing;

namespace BdvLive;

/// <summary>One run's load context: a fresh copy of BdvEngine.dll (so engine statics start clean) plus the
/// compiled program. Collectible — unloaded when the run ends.</summary>
sealed class RunLoadContext : AssemblyLoadContext
{
    private readonly byte[] _pe;
    private readonly byte[]? _pdb;
    /// <summary>[wyrdmark-kernel] The build's referenced sibling libraries (Wyrdmark.Sim, Malleus.Sim …), loaded from memory by name.</summary>
    private readonly IReadOnlyList<LibraryImage> _libs;

    public RunLoadContext(string name, byte[] enginePe, byte[]? enginePdb, IReadOnlyList<LibraryImage>? libraries = null) : base(name, isCollectible: true)
    {
        _pe = enginePe;
        _pdb = enginePdb;
        _libs = libraries ?? Array.Empty<LibraryImage>();
    }

    private LibraryImage? Library(string? name) { foreach (var l in _libs) if (l.Name == name) return l; return null; }

    // NB: never cache the Assembly on this object — after Unload() the runtime holds the context strongly until
    // its loader allocator dies, and a field pointing back into it would keep it loaded forever.
    public Assembly Engine => LoadFromAssemblyName(new AssemblyName("BdvEngine"));

    /// <summary>2026-11-17: an engine layer (BdvEngine.Steam …) built next to the host — its path, or null. A run loads its own
    /// copy so the layer binds to this run's fresh BdvEngine (the default context's copy would bind to another engine).</summary>
    public static string? EngineLayer(string? name)
    {
        if (name == null || !name.StartsWith("BdvEngine.", StringComparison.Ordinal)) return null;
        var p = Path.Combine(AppContext.BaseDirectory, name + ".dll");
        return File.Exists(p) ? p : null;
    }

    protected override Assembly? Load(AssemblyName name) =>
        name.Name == "BdvEngine" ? LoadFromStream(new MemoryStream(_pe), _pdb != null ? new MemoryStream(_pdb) : null)
        : Library(name.Name) is { } lib ? LoadFromStream(new MemoryStream(lib.Pe), lib.Pdb != null ? new MemoryStream(lib.Pdb) : null)   // [wyrdmark-kernel]
        : EngineLayer(name.Name) is { } layer ? LoadFromStream(new MemoryStream(File.ReadAllBytes(layer)), File.Exists(Path.ChangeExtension(layer, ".pdb")) ? new MemoryStream(File.ReadAllBytes(Path.ChangeExtension(layer, ".pdb"))) : null)
        // `dynamic` (the three.js layer's uniforms/userData) caches binder state in Microsoft.CSharp's statics: give each run
        // its own copy so those caches unload with the run (three agent's leaktest finding).
        : name.Name == "Microsoft.CSharp" ? LoadFromAssemblyPath(typeof(Microsoft.CSharp.RuntimeBinder.Binder).Assembly.Location)
        : BesideHost(name.Name) is { } side ? LoadFromAssemblyPath(side)   // [wyrdmark-kernel]
        : null;

    /// <summary>[wyrdmark-kernel] An engine dependency next to the host that a run loads its OWN copy of — its path, or null:
    /// <list type="bullet">
    /// <item>JoltPhysicsSharp, always: the binding keeps Jolt's trace/assert handlers in statics, and they point into the run's
    /// own BdvEngine.Core (which re-initialises Jolt per run) — a per-run copy unloads with the run, as Microsoft.CSharp above;</item>
    /// <item>any other assembly copied next to Live.dll that the default context cannot resolve (not in Live.deps.json).</item>
    /// </list>
    /// 2026-11-26: BdvEngine.Core references JoltPhysicsSharp as a plain HintPath reference, which changes none of the deps
    /// file's inputs (assets file, MSBuildAllProjects): an incremental build of tools/Live kept a Live.deps.json without it, the
    /// default context could not load it, and every run crashed on its first eval (the eval service's namespace scan of
    /// BdvEngine.Core touches a type laid out over a Jolt struct).</summary>
    public static string? BesideHost(string? name)
    {
        if (string.IsNullOrEmpty(name) || (Trusted.Contains(name) && name != "JoltPhysicsSharp")) return null;
        var p = Path.Combine(AppContext.BaseDirectory, name + ".dll");
        return File.Exists(p) ? p : null;
    }

    private static readonly HashSet<string> Trusted = new(
        ((AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string) ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(Path.GetFileNameWithoutExtension).OfType<string>(), StringComparer.OrdinalIgnoreCase);
}

/// <summary>What to launch: a compiled build with arguments, or the idle screen (Build == null).</summary>
sealed class RunSpec
{
    public BuildResult? Build;
    public string[] Args = Array.Empty<string>();
    /// <summary>The project's *.json stamp when launched (0: not tracked — sketches, code-first projects, editor hosts).</summary>
    public int DataStamp;
    /// <summary>An idle run of an editor host that shows the Project Manager (no project open, or one opening).</summary>
    public bool Manager;
    public bool IsIdle => Build == null;
    public string Identity => Build == null ? "idle" : $"{Build.Id}|{Build.EngineStamp}|{DataStamp}|{NormalizeArgs(Args)}";

    /// <summary>The --shot path doesn't make two runs different (the host captures wherever it is asked to).</summary>
    public static string NormalizeArgs(string[] args)
    {
        var a = (string[])args.Clone();
        for (int i = 0; i + 1 < a.Length; i++) if (a[i] == "--shot") a[i + 1] = "*";
        return string.Join('\u001f', a);
    }
}

/// <summary>A live run: the program between its launch and its end.</summary>
sealed class RunState
{
    public int Id;
    public required RunSpec Spec;
    public IWindow? Window;
    public Func<double, int>? Frame;
    public Func<byte[]?, (byte[], int, int)>? Readback;
    public Func<(int, int, int, int, int, int)>? Stats;
    public (string? Path, int Frame) OwnCapture;
    public Func<string, IDictionary<string, string>, string>? EditorRpc;
    /// <summary>[wave 3] The run's graphics backend ("gl" | "webgpu": the engine's ops say so; WebGPU runs present by readback).</summary>
    public string Backend = "gl";
    /// <summary>[wave 4] WebGPU runs: the main-thread ms of the last shared-surface publish (the Metal blit's commit + wait).</summary>
    public Func<double>? PublishMs;
    /// <summary>The run's run-time console as JSON (BdvEngine.Js.JsDiag: graceful gap sites hit, uncaught errors, console.error
    /// / warn) — /status "console".</summary>
    public Func<string>? ConsoleJson;
    /// <summary>[console] The run's C# console (BdvEngine.Dev.EvalService): submit (thread-safe), its state for frame stepping
    /// (0 idle, 1 pump only, 2 frames as fast as possible, 3 frames in real time), and the main-thread pump.</summary>
    public Func<string, IDictionary<string, string>, Action<string>, int>? EvalSubmit;
    public Func<int>? EvalState;
    public Action? EvalPump;
    /// <summary>[console] Evals waiting for this run's reply: failed with "the run ended" when it ends first.</summary>
    public readonly System.Collections.Concurrent.ConcurrentDictionary<int, TaskCompletionSource<string>> PendingEvals = new();
    /// <summary>The shared IOSurface the run renders its frames into (editor host on macOS), or zero.</summary>
    public IntPtr BoundSurface;
    public bool Loaded, StopRequested, Closed, Returned;
    /// <summary>[malleus-glue] Set by the main thread when the run is torn down (before its pending evals are failed): an eval the
    /// HTTP thread submits after that would never be answered (REQUESTS #50).</summary>
    public volatile bool Finished;
    /// <summary>Why the host asked it to stop (a new build, a data change, /run, a shot with other args…): told to a later
    /// --keep shot that finds the program gone.</summary>
    public string? StopReason;
    /// <summary>A --keep shot stepped it: a headless host no longer restarts it on its own after an edit / engine rebuild (the
    /// next shot without --keep, or /run, does), and shots without --keep never reuse it (it is not "frame N after start").</summary>
    public bool Kept;
    public int? ExitCode;
    public Exception? Crash;
    public int Frames;
    public double LoadMs, LastFrameMs;
    public long ConsoleMark;
    public System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
    public bool IsIdle => Spec.IsIdle;
    public bool Ended => Closed || ExitCode != null || Crash != null;
}

/// <summary>The visible window: shows the run's offscreen frames letterboxed (never cropped), and owns the
/// keyboard/mouse the run receives.</summary>
sealed class Presenter : IDisposable
{
    public IWindow Window { get; }
    private readonly GL _gl;
    private uint _tex, _fbo;
    private int _tw, _th;

    public Presenter(string title, int w, int h, bool visible)
    {
        var o = WindowOptions.Default;
        o.Title = title;
        o.Size = new Vector2D<int>(w, h);
        o.IsVisible = visible;
        o.API = new GraphicsAPI(ContextAPI.OpenGL, ContextProfile.Core, ContextFlags.ForwardCompatible, new APIVersion(4, 1));
        o.VSync = true;
        o.ShouldSwapAutomatically = false;
        Window = Silk.NET.Windowing.Window.Create(o);
        Window.Initialize();
        Window.GLContext!.MakeCurrent();
        _gl = GL.GetApi(Window);
        _tex = _gl.GenTexture();
        _fbo = _gl.GenFramebuffer();
    }

    public void MakeCurrent() => Window.GLContext!.MakeCurrent();

    /// <summary>Upload a bottom-up RGBA frame and blit it scaled-to-fit (letterboxed) into the window. <paramref name="dim"/>
    /// darkens it (the editor host shows the last frame dimmed while a new build loads).</summary>
    public double UploadMs, SwapMs;

    public unsafe void Show(byte[] rgba, int w, int h, bool dim = false)
    {
        if (w <= 0 || h <= 0) return;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        MakeCurrent();
        var gl = _gl;
        gl.BindTexture(TextureTarget.Texture2D, _tex);
        gl.PixelStore(PixelStoreParameter.UnpackAlignment, 4);
        fixed (byte* p = rgba)
        {
            if (w != _tw || h != _th)
            {
                gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba8, (uint)w, (uint)h, 0, PixelFormat.Rgba, PixelType.UnsignedByte, p);
                gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
                gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
                _tw = w; _th = h;
                gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, _fbo);
                gl.FramebufferTexture2D(FramebufferTarget.ReadFramebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, _tex, 0);
            }
            else gl.TexSubImage2D(TextureTarget.Texture2D, 0, 0, 0, (uint)w, (uint)h, PixelFormat.Rgba, PixelType.UnsignedByte, p);
        }
        BlitAndSwap(_fbo, w, h, dim, t0);
    }

    private uint _rectTex, _rectFbo;
    private IntPtr _rectSurf;
    private int _rw, _rh;

    /// <summary>Show a frame the run rendered straight into a shared IOSurface (no copy). False if binding failed.</summary>
    public unsafe bool ShowSurface(IntPtr surface, int w, int h, bool dim = false)
    {
        if (surface == IntPtr.Zero || w <= 0 || h <= 0) return false;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        MakeCurrent();
        var gl = _gl;
        if (surface != _rectSurf || w != _rw || h != _rh)
        {
            if (_rectTex == 0) { _rectTex = gl.GenTexture(); _rectFbo = gl.GenFramebuffer(); }
            gl.BindTexture((TextureTarget)SharedSurface.TextureRectangle, _rectTex);
            int err = SharedSurface.CGLTexImageIOSurface2D(SharedSurface.CGLGetCurrentContext(), SharedSurface.TextureRectangle, SharedSurface.Rgba8, w, h,
                SharedSurface.Bgra, SharedSurface.UInt8888Rev, surface, 0);
            gl.BindTexture((TextureTarget)SharedSurface.TextureRectangle, 0);
            if (err != 0) { Console.Error.WriteLine($"[live] IOSurface bind failed (CGL error {err}) — falling back to readback"); _rectSurf = IntPtr.Zero; return false; }
            gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, _rectFbo);
            gl.FramebufferTexture2D(FramebufferTarget.ReadFramebuffer, FramebufferAttachment.ColorAttachment0, (TextureTarget)SharedSurface.TextureRectangle, _rectTex, 0);
            _rectSurf = surface; _rw = w; _rh = h;
        }
        BlitAndSwap(_rectFbo, w, h, dim, t0);
        return true;
    }

    private unsafe void BlitAndSwap(uint readFbo, int w, int h, bool dim, long t0)
    {
        var gl = _gl;
        var fb = Window.FramebufferSize;
        float k = MathF.Min(fb.X / (float)w, fb.Y / (float)h);
        int dw = (int)(w * k), dh = (int)(h * k), dx = (fb.X - dw) / 2, dy = (fb.Y - dh) / 2;
        gl.BindFramebuffer(FramebufferTarget.DrawFramebuffer, 0);
        gl.Viewport(0, 0, (uint)fb.X, (uint)fb.Y);
        gl.Disable(EnableCap.ScissorTest);
        gl.ClearColor(0f, 0f, 0f, 1f);
        gl.Clear(ClearBufferMask.ColorBufferBit);
        gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, readFbo);
        gl.BlitFramebuffer(0, 0, w, h, dx, dy, dx + dw, dy + dh, ClearBufferMask.ColorBufferBit,
            dw == w && dh == h ? BlitFramebufferFilter.Nearest : BlitFramebufferFilter.Linear);
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
        if (dim)
        {
            // the editor host is loading the next build: a pulsing bar along the top edge
            int bar = Math.Max(3, fb.Y / 220);
            gl.Enable(EnableCap.ScissorTest);
            gl.Scissor(dx, dy + dh - bar, (uint)dw, (uint)bar);
            float pulse = 0.5f + 0.5f * MathF.Sin(Environment.TickCount64 % 100000 / 160f);
            gl.ClearColor(0.2f + 0.16f * pulse, 0.3f + 0.32f * pulse, 0.98f, 1f);
            gl.Clear(ClearBufferMask.ColorBufferBit);
            gl.Disable(EnableCap.ScissorTest);
        }
        if (Interlocked.Exchange(ref CapturePath, null) is { } path)
        {
            // What the window shows right now (debugging the presenter: letterboxing, scaling).
            var px = new byte[fb.X * fb.Y * 4];
            fixed (byte* pp = px) gl.ReadPixels(0, 0, (uint)fb.X, (uint)fb.Y, PixelFormat.Rgba, PixelType.UnsignedByte, pp);
            try { Png.SaveBottomUpRgba(path, px, fb.X, fb.Y); } catch { }
            Interlocked.Increment(ref CapturesDone);
        }
        long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
        Window.GLContext!.SwapBuffers();
        UploadMs = UploadMs * 0.9 + System.Diagnostics.Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds * 0.1;
        SwapMs = SwapMs * 0.9 + System.Diagnostics.Stopwatch.GetElapsedTime(t1).TotalMilliseconds * 0.1;
    }

    /// <summary>Set to a .png path to save the next presented window contents (GET /window?out=).</summary>
    public string? CapturePath;
    public int CapturesDone;

    public void Clear(float r, float g, float b)
    {
        MakeCurrent();
        var fb = Window.FramebufferSize;
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
        _gl.Viewport(0, 0, (uint)fb.X, (uint)fb.Y);
        _gl.ClearColor(r, g, b, 1f);
        _gl.Clear(ClearBufferMask.ColorBufferBit);
        Window.GLContext!.SwapBuffers();
    }

    public void Dispose()
    {
        try { MakeCurrent(); _gl.DeleteTexture(_tex); _gl.DeleteFramebuffer(_fbo); } catch { }
        Window.Dispose();
    }
}

static class Proc
{
    private static readonly FieldInfo? ArgsField =
        typeof(Environment).GetField("s_commandLineArgs", BindingFlags.Static | BindingFlags.NonPublic);

    /// <summary>Make <see cref="Environment.GetCommandLineArgs"/> return the run's arguments for code the host
    /// didn't compile (the engine's own flags); hosted sources are rewritten to read them directly.</summary>
    public static bool SetCommandLine(string[] argv)
    {
        try
        {
            ArgsField?.SetValue(null, argv);
            return Environment.GetCommandLineArgs().SequenceEqual(argv);
        }
        catch { return false; }
    }

    public static void SetEntryAssembly(Assembly? asm)
    {
        try { typeof(Assembly).GetMethod("SetEntryAssembly", BindingFlags.Public | BindingFlags.Static)?.Invoke(null, new object?[] { asm }); }
        catch { /* not available */ }
    }

    [DllImport("/usr/lib/libobjc.A.dylib")] private static extern IntPtr objc_getClass(string name);
    [DllImport("/usr/lib/libobjc.A.dylib")] private static extern IntPtr sel_registerName(string name);
    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")] private static extern IntPtr Send(IntPtr r, IntPtr s);
    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")] private static extern byte SendLong(IntPtr r, IntPtr s, long a);

    /// <summary>macOS: no Dock icon / menu bar for a headless host (NSApplicationActivationPolicyAccessory).</summary>
    public static void HideFromDock()
    {
        if (!OperatingSystem.IsMacOS()) return;
        try
        {
            var app = Send(objc_getClass("NSApplication"), sel_registerName("sharedApplication"));
            if (app != IntPtr.Zero) SendLong(app, sel_registerName("setActivationPolicy:"), 1);
        }
        catch { /* cosmetic */ }
    }

    /// <summary>Drop framework caches that hold on to a finished run's types (System.Text.Json's reflection
    /// caches, TypeDescriptor, ...) through the same hooks .NET Hot Reload uses ([MetadataUpdateHandler]
    /// ClearCache) — otherwise a program that deserialized JSON would keep its load context alive.</summary>
    private static readonly HashSet<string> _reported = new();   // [malleus-glue]
    public static double ClearFrameworkCaches()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        foreach (var asm in AssemblyLoadContext.Default.Assemblies.ToArray())
        {
            var n = asm.GetName().Name ?? "";
            if (!n.StartsWith("System.", StringComparison.Ordinal) || n == "System.Private.CoreLib") continue;
            IEnumerable<System.Reflection.Metadata.MetadataUpdateHandlerAttribute> attrs;
            try { attrs = asm.GetCustomAttributes<System.Reflection.Metadata.MetadataUpdateHandlerAttribute>(); } catch { continue; }
            foreach (var a in attrs)
            {
                try { a.HandlerType.GetMethod("ClearCache", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.Invoke(null, new object?[] { null }); }
                catch (Exception e)
                {
                    // [malleus-glue] best effort, but say so: a handler that throws leaves its caches holding the run's types (#51)
                    var ie = e is TargetInvocationException { InnerException: { } x } ? x : e;
                    if (_reported.Add(a.HandlerType.FullName ?? "?")) Console.WriteLine($"[live] {n}: {a.HandlerType.Name}.ClearCache failed: {ie.GetType().Name}: {ie.Message}");
                }
            }
        }
        return sw.Elapsed.TotalMilliseconds;
    }

    public static string[] SplitArgs(string s)
    {
        var list = new List<string>();
        var cur = new System.Text.StringBuilder();
        bool inTok = false; char quote = '\0';
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                else if (c == '\\' && quote == '"' && i + 1 < s.Length) cur.Append(s[++i]);
                else cur.Append(c);
            }
            else if (c is '"' or '\'') { quote = c; inTok = true; }
            else if (char.IsWhiteSpace(c)) { if (inTok) { list.Add(cur.ToString()); cur.Clear(); inTok = false; } }
            else if (c == '\\' && i + 1 < s.Length) { cur.Append(s[++i]); inTok = true; }
            else { cur.Append(c); inTok = true; }
        }
        if (inTok) list.Add(cur.ToString());
        return list.ToArray();
    }

    public static string Quote(string a) => a.Length > 0 && a.All(c => char.IsLetterOrDigit(c) || "-_./=:,+@%".Contains(c)) ? a : "'" + a.Replace("'", "'\\''") + "'";
}

/// <summary>An <see cref="IView"/> that reports the run's offscreen target size to ImGui (whose controller sizes its
/// display from the view) and forwards everything else to the hidden window. Defined here, in the host, so
/// DispatchProxy's type cache never references a run's collectible engine copy.</summary>
public class ViewProxy : System.Reflection.DispatchProxy
{
    private IView _inner = null!;
    private Func<Vector2D<int>> _size = null!, _fb = null!;

    public static IView Create(IView inner, Func<Vector2D<int>> size, Func<Vector2D<int>> framebuffer)
    {
        var proxy = Create<IView, ViewProxy>();
        var p = (ViewProxy)(object)proxy;
        p._inner = inner; p._size = size; p._fb = framebuffer;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        switch (method?.Name)
        {
            case "get_Size": return _size();
            case "get_FramebufferSize": return _fb();
            case "add_Resize": case "remove_Resize":
            case "add_FramebufferResize": case "remove_FramebufferResize":
                return null;
            default:
                try { return method!.Invoke(_inner, args); }
                catch (TargetInvocationException e) when (e.InnerException != null) { throw e.InnerException; }
        }
    }
}
