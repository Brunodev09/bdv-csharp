using System.Runtime.InteropServices;

namespace BdvEngine;

/// <summary>
/// Apple Accelerate (vDSP) transforms for the engine's native audio code: the DCT-IV the Vorbis IMDCT is built on, and
/// complex split FFTs for the HRTF / reverb convolvers. Resolved at runtime; off macOS (or with
/// <see cref="Enabled"/> = false) callers take their managed SIMD paths. Setups are created once per size and shared
/// between threads (vDSP setups are read-only during execution).
/// </summary>
internal static unsafe class Vdsp
{
    public static readonly bool Available;
    /// <summary>Use vDSP when available (tests switch to the managed paths to compare).</summary>
    public static bool Enabled = Environment.GetEnvironmentVariable("BDV_NO_VDSP") != "1";
    public static bool Use => Available && Enabled;

    private static readonly delegate* unmanaged[Cdecl]<nint, nuint, int, nint> _dctCreate;
    private static readonly delegate* unmanaged[Cdecl]<nint, float*, float*, void> _dctExecute;
    private static readonly delegate* unmanaged[Cdecl]<nint, nuint, int, nint> _dftCreate;   // vDSP_DFT_zop_CreateSetup
    private static readonly delegate* unmanaged[Cdecl]<nint, float*, float*, float*, float*, void> _dftExecute;
    private static readonly Dictionary<int, nint> _dct4 = new(), _dftF = new(), _dftI = new();

    static Vdsp()
    {
        if (!OperatingSystem.IsMacOS())
            return;
        try
        {
            if (!NativeLibrary.TryLoad("/System/Library/Frameworks/Accelerate.framework/Accelerate", out var lib))
                return;
            nint P(string n) => NativeLibrary.TryGetExport(lib, n, out var p) ? p : 0;
            _dctCreate = (delegate* unmanaged[Cdecl]<nint, nuint, int, nint>)P("vDSP_DCT_CreateSetup");
            _dctExecute = (delegate* unmanaged[Cdecl]<nint, float*, float*, void>)P("vDSP_DCT_Execute");
            _dftCreate = (delegate* unmanaged[Cdecl]<nint, nuint, int, nint>)P("vDSP_DFT_zop_CreateSetup");
            _dftExecute = (delegate* unmanaged[Cdecl]<nint, float*, float*, float*, float*, void>)P("vDSP_DFT_Execute");
            Available = _dctCreate != null && _dctExecute != null && _dftCreate != null && _dftExecute != null;
        }
        catch { Available = false; }
    }

    /// <summary>A DCT-IV setup for <paramref name="n"/> points (n = f·2^k, f ∈ {1,3,5,15}, k ≥ 4), or 0.</summary>
    public static nint Dct4Setup(int n)
    {
        if (!Use)
            return 0;
        lock (_dct4)
        {
            if (!_dct4.TryGetValue(n, out var s))
                _dct4[n] = s = _dctCreate(0, (nuint)n, 4 /* vDSP_DCT_IV */);
            return s;
        }
    }

    /// <summary>out[k] = Σ in[n]·cos(π/N·(n + ½)(k + ½)).</summary>
    public static void Dct4(nint setup, float* input, float* output) => _dctExecute(setup, input, output);

    /// <summary>Complex DFT setup (forward or inverse, unscaled) for <paramref name="n"/> points, or 0.</summary>
    public static nint DftSetup(int n, bool inverse)
    {
        if (!Use)
            return 0;
        var map = inverse ? _dftI : _dftF;
        lock (map)
        {
            if (!map.TryGetValue(n, out var s))
                map[n] = s = _dftCreate(0, (nuint)n, inverse ? -1 : 1);
            return s;
        }
    }

    public static void Dft(nint setup, float* ir, float* ii, float* or, float* oi) => _dftExecute(setup, ir, ii, or, oi);
}
