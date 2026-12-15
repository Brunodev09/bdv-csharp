using System.Runtime.InteropServices;

namespace BdvEngine.WebAudio.Internal;

/// <summary>
/// The C math library's float functions (<c>log2f</c>, <c>exp2f</c>, <c>powf</c>, <c>log10f</c>) — what
/// Chrome calls through <c>std::</c> — resolved from the platform libm, so results round like the
/// browser on the same machine. Falls back to <see cref="MathF"/> when the library can't be loaded.
/// </summary>
internal static unsafe class LibM
{
    private static readonly delegate* unmanaged[Cdecl]<float, float> _log2f, _exp2f, _log10f;
    private static readonly delegate* unmanaged[Cdecl]<float, float, float> _powf;
    private static readonly delegate* unmanaged[Cdecl]<double, double> _exp2;
    private static readonly delegate* unmanaged[Cdecl]<double, double, double> _hypot;

    static LibM()
    {
        try
        {
            nint lib = 0;
            string[] names = OperatingSystem.IsMacOS() ? new[] { "/usr/lib/libSystem.B.dylib", "libSystem.dylib" }
                           : OperatingSystem.IsWindows() ? new[] { "ucrtbase.dll", "msvcrt.dll" }
                           : new[] { "libm.so.6", "libm.so" };
            foreach (var n in names)
            if (NativeLibrary.TryLoad(n, out lib))
                break;
            if (lib == 0)
                return;
            if (NativeLibrary.TryGetExport(lib, "log2f", out var a))
                _log2f = (delegate* unmanaged[Cdecl]<float, float>)a;
            if (NativeLibrary.TryGetExport(lib, "exp2f", out var b))
                _exp2f = (delegate* unmanaged[Cdecl]<float, float>)b;
            if (NativeLibrary.TryGetExport(lib, "log10f", out var c))
                _log10f = (delegate* unmanaged[Cdecl]<float, float>)c;
            if (NativeLibrary.TryGetExport(lib, "powf", out var d))
                _powf = (delegate* unmanaged[Cdecl]<float, float, float>)d;
            if (NativeLibrary.TryGetExport(lib, "exp2", out var e))
                _exp2 = (delegate* unmanaged[Cdecl]<double, double>)e;
            if (NativeLibrary.TryGetExport(lib, "hypot", out var h))
                _hypot = (delegate* unmanaged[Cdecl]<double, double, double>)h;
        }
        catch { /* managed fallbacks */ }
    }

    public static float log2f(float x) => _log2f != null ? _log2f(x) : MathF.Log2(x);
    public static float exp2f(float x) => _exp2f != null ? _exp2f(x) : MathF.Pow(2f, x);
    public static float log10f(float x) => _log10f != null ? _log10f(x) : MathF.Log10(x);
    public static float powf(float x, float y) => _powf != null ? _powf(x, y) : MathF.Pow(x, y);
    public static double exp2(double x) => _exp2 != null ? _exp2(x) : Math.Pow(2, x);
    /// <summary>C <c>hypot</c> (std::abs of a std::complex&lt;double&gt;).</summary>
    public static double hypot(double x, double y) => _hypot != null ? _hypot(x, y) : double.Hypot(x, y);
}
