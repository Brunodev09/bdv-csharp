using System.Runtime.InteropServices;

namespace BdvEngine;

// In core: the engine's HRTF spatial audio and FFT share it with the web plugin's Web Audio nodes.

/// <summary>
/// Apple's Accelerate (vDSP) — what Chrome's WebAudio calls on macOS for vector math (vector_math_mac.h:
/// Conv, Zvmul, Vsma, Vsvesq …) — plus its real FFT (vDSP_fft_zrip, Chrome's former Mac FFTFrame backend;
/// Chrome 154 uses RustFFT instead, which rounds differently by ~1e-7). Calling the same routines makes the
/// direct convolver and spectrum multiply bit-identical to Chrome on a Mac, and the FFT ~10× faster than
/// the managed one. Resolved at runtime; absent off macOS (the managed code paths take over).
/// </summary>
internal static unsafe class Accelerate
{
    [StructLayout(LayoutKind.Sequential)]
    public struct SplitComplex
    {
        public float* realp; public float* imagp;
    }

    public static readonly bool Available;
    /// <summary>Use vDSP when available (tests can switch to the managed paths).</summary>
    public static bool Enabled = true;
    public static bool Use => Available && Enabled;

    private static readonly delegate* unmanaged[Cdecl]<nuint, int, nint> _createSetup;
    private static readonly delegate* unmanaged[Cdecl]<nint, SplitComplex*, nint, nuint, int, void> _fftZrip;
    private static readonly delegate* unmanaged[Cdecl]<float*, nint, SplitComplex*, nint, nuint, void> _ctoz;
    private static readonly delegate* unmanaged[Cdecl]<SplitComplex*, nint, float*, nint, nuint, void> _ztoc;
    private static readonly delegate* unmanaged[Cdecl]<float*, nint, float*, float*, nint, nuint, void> _vsmul;
    private static readonly delegate* unmanaged[Cdecl]<float*, nint, float*, nint, float*, nint, nuint, nuint, void> _conv;
    private static readonly delegate* unmanaged[Cdecl]<SplitComplex*, nint, SplitComplex*, nint, SplitComplex*, nint, nuint, int, void> _zvmul;
    private static readonly delegate* unmanaged[Cdecl]<float*, nint, float*, nuint, void> _svesq;
    private static readonly delegate* unmanaged[Cdecl]<float*, nint, float*, float*, nint, float*, nint, nuint, void> _vsma;
    private static readonly delegate* unmanaged[Cdecl]<float*, nint, float*, nint, float*, nint, nuint, void> _vadd;
    private static readonly delegate* unmanaged[Cdecl]<float*, nint, float*, nuint, void> _maxmgv;

    private static readonly nint[] _setups = new nint[32];

    static Accelerate()
    {
        if (!OperatingSystem.IsMacOS())
            return;
        try
        {
            if (!NativeLibrary.TryLoad("/System/Library/Frameworks/Accelerate.framework/Accelerate", out var lib))
                return;
            nint P(string n) => NativeLibrary.TryGetExport(lib, n, out var p) ? p : 0;
            _createSetup = (delegate* unmanaged[Cdecl]<nuint, int, nint>)P("vDSP_create_fftsetup");
            _fftZrip = (delegate* unmanaged[Cdecl]<nint, SplitComplex*, nint, nuint, int, void>)P("vDSP_fft_zrip");
            _ctoz = (delegate* unmanaged[Cdecl]<float*, nint, SplitComplex*, nint, nuint, void>)P("vDSP_ctoz");
            _ztoc = (delegate* unmanaged[Cdecl]<SplitComplex*, nint, float*, nint, nuint, void>)P("vDSP_ztoc");
            _vsmul = (delegate* unmanaged[Cdecl]<float*, nint, float*, float*, nint, nuint, void>)P("vDSP_vsmul");
            _conv = (delegate* unmanaged[Cdecl]<float*, nint, float*, nint, float*, nint, nuint, nuint, void>)P("vDSP_conv");
            _zvmul = (delegate* unmanaged[Cdecl]<SplitComplex*, nint, SplitComplex*, nint, SplitComplex*, nint, nuint, int, void>)P("vDSP_zvmul");
            _svesq = (delegate* unmanaged[Cdecl]<float*, nint, float*, nuint, void>)P("vDSP_svesq");
            _vsma = (delegate* unmanaged[Cdecl]<float*, nint, float*, float*, nint, float*, nint, nuint, void>)P("vDSP_vsma");
            _vadd = (delegate* unmanaged[Cdecl]<float*, nint, float*, nint, float*, nint, nuint, void>)P("vDSP_vadd");
            _maxmgv = (delegate* unmanaged[Cdecl]<float*, nint, float*, nuint, void>)P("vDSP_maxmgv");
            Available = _createSetup != null && _fftZrip != null && _ctoz != null && _ztoc != null && _vsmul != null &&
                        _conv != null && _zvmul != null && _svesq != null && _vsma != null && _vadd != null && _maxmgv != null;
        }
        catch { Available = false; }
    }

    private static nint Setup(int log2n)
    {
        var s = _setups[log2n];
        if (s != 0)
            return s;
        lock (_setups)
        {
            if (_setups[log2n] == 0)
                _setups[log2n] = _createSetup((nuint)log2n, 0 /* FFT_RADIX2 */);
            return _setups[log2n];
        }
    }

    /// <summary>Chrome's FFTFrame::PlatformDoFFT (mac): ctoz, fft_zrip forward, ×0.5.</summary>
    public static void RealFft(float* data, float* real, float* imag, int n, int log2n)
    {
        var sc = new SplitComplex { realp = real, imagp = imag };
        _ctoz(data, 2, &sc, 1, (nuint)(n / 2));
        _fftZrip(Setup(log2n), &sc, 1, (nuint)log2n, 1);
        float scale = 0.5f;
        _vsmul(real, 1, &scale, real, 1, (nuint)(n / 2));
        _vsmul(imag, 1, &scale, imag, 1, (nuint)(n / 2));
    }

    /// <summary>Chrome's FFTFrame::PlatformDoInverseFFT (mac): fft_zrip inverse, ztoc, ×1/N (modifies real/imag).</summary>
    public static void RealIfft(float* real, float* imag, float* data, int n, int log2n)
    {
        var sc = new SplitComplex { realp = real, imagp = imag };
        _fftZrip(Setup(log2n), &sc, 1, (nuint)log2n, -1);
        _ztoc(&sc, 1, data, 2, (nuint)(n / 2));
        float scale = 1.0f / n;
        _vsmul(data, 1, &scale, data, 1, (nuint)n);
    }

    public static void Zvmul(float* r1, float* i1, float* r2, float* i2, float* rd, float* id, int n)
    {
        var a = new SplitComplex { realp = r1, imagp = i1 };
        var b = new SplitComplex { realp = r2, imagp = i2 };
        var d = new SplitComplex { realp = rd, imagp = id };
        _zvmul(&a, 1, &b, 1, &d, 1, (nuint)n, 1);
    }

    /// <summary>vDSP_conv(source, 1, &filter[last], -1, dest, 1, frames, filterSize).</summary>
    public static void Conv(float* source, float* filterLast, float* dest, int frames, int filterSize)
        => _conv(source, 1, filterLast, -1, dest, 1, (nuint)frames, (nuint)filterSize);

    public static float Svesq(float* a, int n)
    {
        float s;
        _svesq(a, 1, &s, (nuint)n);
        return s;
    }
    public static void Vsmul(float* a, float scale, float* dst, int n) => _vsmul(a, 1, &scale, dst, 1, (nuint)n);
    public static void Vsma(float* a, float scale, float* d, int n) => _vsma(a, 1, &scale, d, 1, d, 1, (nuint)n);
    public static void Vadd(float* a, float* b, float* dst, int n) => _vadd(a, 1, b, 1, dst, 1, (nuint)n);
    public static float Maxmgv(float* a, int n)
    {
        float m;
        _maxmgv(a, 1, &m, (nuint)n);
        return m;
    }
}
