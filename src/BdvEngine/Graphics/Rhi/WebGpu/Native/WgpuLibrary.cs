using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BdvEngine.Rhi.WebGpu.Native;

/// <summary>[webgpu] Opens wgpu-native and fills the <see cref="Wgpu"/> function pointers (once per process).
///
/// Which build: the <b>release</b> library by default, in every engine configuration; the <b>debug</b> library (wgpu's
/// debug assertions, validation layers on by default, better messages; unoptimised Rust, ~10–65× the per-draw CPU) only
/// with <c>BDV_WGPU_DEBUG=1</c>. <c>BDV_WGPU_LIB=/path/lib.dylib</c> overrides both.
///
/// Where: the build copies the configuration's variant next to the app (<c>wgpu-native/{debug|release}/</c>, see
/// BdvEngine.csproj); the other variant is taken from the repository's <c>natives/wgpu-native/&lt;version&gt;/</c> (its
/// path is baked into the assembly at build time), so the override works without a rebuild on the dev machine.
///
/// Logging: wgpu's log goes to stderr as <c>[wgpu:warn] ...</c>; level from <c>BDV_WGPU_LOG=off|error|warn|info|debug|trace</c>
/// (default warn).</summary>
public static unsafe class WgpuLibrary
{
    /// <summary>[wave 4] The wgpu-native major version the bindings (<c>WebGpu.g.cs</c>, <c>Wgpu.Native.cs</c>) were made for: the
    /// start-up probe refuses another one (its structs / entry points may differ: a crash, not an error). Bump with an upgrade.</summary>
    public const int BindingsMajor = 29;

    private static readonly object Gate = new();
    private static bool _loaded;
    private static nint _lib;

    /// <summary>The debug build of wgpu-native is loaded.</summary>
    public static bool IsDebug
    {
        get; private set;
    }
    /// <summary>Full path of the loaded library.</summary>
    public static string Path { get; private set; } = "";
    /// <summary>wgpuGetVersion of the loaded library, e.g. "29.0.1.1".</summary>
    public static string Version { get; private set; } = "";
    /// <summary>webgpu.h / wgpu.h entry points the library does not export (their pointers stay null).</summary>
    public static IReadOnlyList<string> Missing { get; private set; } = Array.Empty<string>();

    /// <summary>[malleus-sweep] Take this engine copy's log callback out of wgpu-native, which is loaded ONCE per process and keeps
    /// its logger globally. Under the live host every run is an engine copy in a collectible load context that unloads after
    /// the run (MALLEUS REQUESTS #101): a callback pointer left in wgpu would point into freed code until the next run sets its
    /// own — a message logged in between (wgpu-hal's Metal completion handlers run on their own threads) would jump there.
    /// Called at the end of a hosted run's teardown, after the device is gone.</summary>
    public static void DetachLog()
    {
        if (!_loaded)
            return;
        try
        {
            if (Wgpu.SetLogLevel != null)
                Wgpu.SetLogLevel(WGPULogLevel.Off);
            if (Wgpu.SetLogCallback != null)
                Wgpu.SetLogCallback(null, null);
        }
        catch { /* the library is gone already */ }
    }

    public static void EnsureLoaded()
    {
        if (_loaded)
            return;
        lock (Gate)
        {
            if (_loaded)
                return;
            Load();
            _loaded = true;
        }
    }

    private static void Load()
    {
        bool debug = WantDebug();
        string path = Resolve(debug, out bool gotDebug);
        _lib = NativeLibrary.Load(path);
        IsDebug = gotDebug;
        Path = path;
        nint Get(string n) => NativeLibrary.TryGetExport(_lib, n, out var p) ? p : 0;
        var missing = Wgpu.LoadCore(Get);
        missing.AddRange(Wgpu.LoadNative(Get));
        Missing = missing;
        if (Wgpu.GetVersion != null)
            Version = Wgpu.VersionString(Wgpu.GetVersion());
        if (Wgpu.SetLogCallback != null)
        {
            Wgpu.SetLogCallback(&OnLog, null);
            Wgpu.SetLogLevel(LogLevel());
        }
        if (debug != gotDebug)
            Console.Error.WriteLine($"[webgpu] the {(debug ? "debug" : "release")} wgpu-native was requested but only {path} was found");
    }

    /// <summary>The debug wgpu-native (validation, readable errors) is opt-in: <c>BDV_WGPU_DEBUG=1</c>. It costs ~10–65× the
    /// per-draw CPU, so a Debug build of a whole game on WebGPU would crawl if it were the default for Debug builds.</summary>
    private static bool WantDebug()
    {
        var e = Environment.GetEnvironmentVariable("BDV_WGPU_DEBUG");
        return e is "1" or "true";
    }

    private static WGPULogLevel LogLevel() => Environment.GetEnvironmentVariable("BDV_WGPU_LOG")?.ToLowerInvariant() switch
    {
        "off" => WGPULogLevel.Off,
        "error" => WGPULogLevel.Error,
        "info" => WGPULogLevel.Info,
        "debug" => WGPULogLevel.Debug,
        "trace" => WGPULogLevel.Trace,
        _ => WGPULogLevel.Warn,
    };

    private static string FileName =>
        OperatingSystem.IsWindows() ? "wgpu_native.dll" : OperatingSystem.IsMacOS() ? "libwgpu_native.dylib" : "libwgpu_native.so";

    /// <summary>The library to open: explicit override, then the build output, then the repository's natives folder.</summary>
    private static string Resolve(bool debug, out bool isDebug)
    {
        isDebug = debug;
        var explicitPath = Environment.GetEnvironmentVariable("BDV_WGPU_LIB");
        if (!string.IsNullOrEmpty(explicitPath))
        {
            if (!File.Exists(explicitPath))
                throw new FileNotFoundException("BDV_WGPU_LIB points at a missing file", explicitPath);
            isDebug = explicitPath.Contains("/debug/", StringComparison.OrdinalIgnoreCase);
            return explicitPath;
        }
        var tried = new List<string>();
        foreach (var variant in debug ? new[] { "debug", "release" } : new[] { "release", "debug" })
        {
            foreach (var p in Candidates(variant))
            {
                tried.Add(p);
                if (File.Exists(p))
                {
                    isDebug = variant == "debug";
                    return p;
                }
            }
        }
        throw new WgpuLibraryNotFoundException($"wgpu-native not found. Looked in:\n  {string.Join("\n  ", tried)}\n" +
                                       "Build the engine (it copies natives/wgpu-native/<version>/ into the output) or set BDV_WGPU_LIB.");
    }

    private static IEnumerable<string> Candidates(string variant)
    {
        string baseDir = AppContext.BaseDirectory;
        yield return System.IO.Path.Combine(baseDir, "wgpu-native", variant, FileName);
        var asm = typeof(WgpuLibrary).Assembly;
        string? dir = asm.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "BdvWgpuNatives")?.Value;
        if (!string.IsNullOrEmpty(dir))
        {
            // (Windows: the release builds per architecture, natives/wgpu-native/<version>/release/lib/win-x64|win-arm64/)
            if (OperatingSystem.IsWindows())
                yield return System.IO.Path.Combine(dir, "release", "lib", System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "win-arm64" : "win-x64", FileName);
            yield return System.IO.Path.Combine(dir, variant, "lib", FileName);
        }
        // engine assembly loaded from somewhere else (live host, tests): next to it
        string? asmDir = string.IsNullOrEmpty(asm.Location) ? null : System.IO.Path.GetDirectoryName(asm.Location);
        if (asmDir != null && asmDir != baseDir.TrimEnd('/'))
            yield return System.IO.Path.Combine(asmDir, "wgpu-native", variant, FileName);
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnLog(WGPULogLevel level, WGPUStringView message, void* userdata)
    {
        try
        {
            string tag = level switch
            {
                WGPULogLevel.Error => "error",
                WGPULogLevel.Warn => "warn",
                WGPULogLevel.Info => "info",
                WGPULogLevel.Debug => "debug",
                _ => "trace"
            };
            Console.Error.WriteLine($"[wgpu:{tag}] {message.Read()}");
        }
        catch { /* never throw into native code */ }
    }
}

/// <summary>[wave 4] No wgpu-native library file exists for this platform (none in the build output or the repository's
/// natives folder, and no <c>BDV_WGPU_LIB</c>): an automatic start takes OpenGL without a word.</summary>
public sealed class WgpuLibraryNotFoundException : DllNotFoundException
{
    public WgpuLibraryNotFoundException(string message) : base(message) { }
}
