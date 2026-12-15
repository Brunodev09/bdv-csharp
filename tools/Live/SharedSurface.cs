using System.Runtime.InteropServices;

namespace BdvLive;

/// <summary>
/// macOS zero-copy frame sharing for the editor host: an IOSurface that the run's GL context renders into (as its
/// framebuffer's colour texture) and the visible window's context reads from — no glReadPixels, no upload, crisp at
/// retina resolution. The run's own GL context is still private (every run's objects die with it); only the surface
/// is shared, and the host owns it. Falls back to the readback path anywhere else, or if anything fails.
/// </summary>
static class SharedSurface
{
    private const string CF = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string IOS = "/System/Library/Frameworks/IOSurface.framework/IOSurface";
    private const string OGL = "/System/Library/Frameworks/OpenGL.framework/OpenGL";

    [DllImport(CF)] private static extern IntPtr CFDictionaryCreateMutable(IntPtr allocator, nint capacity, IntPtr keyCallBacks, IntPtr valueCallBacks);
    [DllImport(CF)] private static extern void CFDictionarySetValue(IntPtr dict, IntPtr key, IntPtr value);
    [DllImport(CF)] private static extern IntPtr CFNumberCreate(IntPtr allocator, nint type, ref int value);
    [DllImport(CF)] public static extern void CFRelease(IntPtr obj);
    [DllImport(IOS)] private static extern IntPtr IOSurfaceCreate(IntPtr properties);
    [DllImport(OGL)] public static extern IntPtr CGLGetCurrentContext();
    [DllImport(OGL)] public static extern int CGLTexImageIOSurface2D(IntPtr ctx, uint target, uint internalFormat, int width, int height, uint format, uint type, IntPtr ioSurface, uint plane);

    public const uint TextureRectangle = 0x84F5, Rgba8 = 0x8058, Bgra = 0x80E1, UInt8888Rev = 0x8367;

    public static bool Supported { get; } = OperatingSystem.IsMacOS() && Environment.GetEnvironmentVariable("BDV_EDITOR_SURFACE") != "0" && Probe();

    private static IntPtr _kW, _kH, _kBpe, _kFmt, _keyCb, _valCb;

    private static bool Probe()
    {
        try
        {
            var cf = NativeLibrary.Load(CF);
            var ios = NativeLibrary.Load(IOS);
            _keyCb = NativeLibrary.GetExport(cf, "kCFTypeDictionaryKeyCallBacks");
            _valCb = NativeLibrary.GetExport(cf, "kCFTypeDictionaryValueCallBacks");
            _kW = Marshal.ReadIntPtr(NativeLibrary.GetExport(ios, "kIOSurfaceWidth"));
            _kH = Marshal.ReadIntPtr(NativeLibrary.GetExport(ios, "kIOSurfaceHeight"));
            _kBpe = Marshal.ReadIntPtr(NativeLibrary.GetExport(ios, "kIOSurfaceBytesPerElement"));
            _kFmt = Marshal.ReadIntPtr(NativeLibrary.GetExport(ios, "kIOSurfacePixelFormat"));
            return _kW != IntPtr.Zero && _kH != IntPtr.Zero;
        }
        catch { return false; }
    }

    /// <summary>A BGRA IOSurface of w×h pixels (CFRelease it when done), or zero.</summary>
    public static IntPtr Create(int w, int h)
    {
        if (!Supported) return IntPtr.Zero;
        var dict = CFDictionaryCreateMutable(IntPtr.Zero, 0, _keyCb, _valCb);
        int bpe = 4, fmt = 0x42475241;   // 'BGRA'
        var nW = CFNumberCreate(IntPtr.Zero, 3, ref w);
        var nH = CFNumberCreate(IntPtr.Zero, 3, ref h);
        var nB = CFNumberCreate(IntPtr.Zero, 3, ref bpe);
        var nF = CFNumberCreate(IntPtr.Zero, 3, ref fmt);
        CFDictionarySetValue(dict, _kW, nW);
        CFDictionarySetValue(dict, _kH, nH);
        CFDictionarySetValue(dict, _kBpe, nB);
        CFDictionarySetValue(dict, _kFmt, nF);
        var surf = IOSurfaceCreate(dict);
        CFRelease(nW); CFRelease(nH); CFRelease(nB); CFRelease(nF); CFRelease(dict);
        return surf;
    }
}
