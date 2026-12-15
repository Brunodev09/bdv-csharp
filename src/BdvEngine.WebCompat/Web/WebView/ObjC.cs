using System.Runtime.InteropServices;

namespace BdvEngine.Web;

// [web-view] The Objective-C runtime from C#, for the macOS web view (MacWebView.cs): typed objc_msgSend calls, classes
// defined at run time (delegates, the host view), Blocks (completion handlers), NSString / NSURL, CoreGraphics. Main
// thread only, like AppKit itself. Everything here is P/Invoke into libobjc / libSystem / CoreGraphics — no compiled
// helper library (the engine ships no native code of its own on macOS).

[StructLayout(LayoutKind.Sequential)]
internal struct CGPoint
{
    public double X, Y; public CGPoint(double x, double y)
    {
        X = x;
        Y = y;
    }
}
[StructLayout(LayoutKind.Sequential)]
internal struct CGSize
{
    public double W, H;
}
[StructLayout(LayoutKind.Sequential)]
internal struct CGRect
{
    public double X, Y, W, H;
    public CGRect(double x, double y, double w, double h)
    {
        X = x;
        Y = y;
        W = w;
        H = h;
    }
    public override string ToString() => $"({X:0.#},{Y:0.#} {W:0.#}x{H:0.#})";
}

internal static unsafe class ObjCRt
{
    private const string Lib = "/usr/lib/libobjc.A.dylib";
    private const string LibSystem = "/usr/lib/libSystem.B.dylib";
    private const string CG = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

    [DllImport(Lib)] internal static extern nint objc_getClass(string name);
    [DllImport(Lib)] internal static extern nint sel_registerName(string name);
    [DllImport(Lib)] internal static extern nint objc_allocateClassPair(nint superclass, string name, nint extraBytes);
    [DllImport(Lib)] internal static extern void objc_registerClassPair(nint cls);
    [DllImport(Lib)] internal static extern nint class_replaceMethod(nint cls, nint sel, nint imp, string types);
    [DllImport(Lib)] internal static extern nint class_getSuperclass(nint cls);
    [DllImport(Lib)] internal static extern nint objc_getProtocol(string name);
    [DllImport(Lib)][return: MarshalAs(UnmanagedType.I1)] internal static extern bool class_addProtocol(nint cls, nint protocol);
    [DllImport(Lib)] internal static extern nint objc_autoreleasePoolPush();
    [DllImport(Lib)] internal static extern void objc_autoreleasePoolPop(nint ctx);
    [DllImport(Lib)] internal static extern nint objc_retain(nint obj);
    [DllImport(Lib)] internal static extern void objc_release(nint obj);
    [DllImport(Lib)] internal static extern nint objc_autorelease(nint obj);
    [DllImport(LibSystem)] internal static extern nint _Block_copy(nint block);
    [DllImport(LibSystem)] internal static extern void _Block_release(nint block);

    // CoreGraphics (snapshots, mask paths)
    [DllImport(CG)] internal static extern nuint CGImageGetWidth(nint image);
    [DllImport(CG)] internal static extern nuint CGImageGetHeight(nint image);
    [DllImport(CG)] internal static extern nint CGColorSpaceCreateWithName(nint name);
    [DllImport(CG)] internal static extern void CGColorSpaceRelease(nint cs);
    [DllImport(CG)] internal static extern nint CGBitmapContextCreate(void* data, nuint width, nuint height, nuint bitsPerComponent, nuint bytesPerRow, nint space, uint bitmapInfo);
    [DllImport(CG)] internal static extern void CGContextDrawImage(nint ctx, CGRect rect, nint image);
    [DllImport(CG)] internal static extern void CGContextRelease(nint ctx);
    [DllImport(CG)] internal static extern nint CGWindowListCreateImage(CGRect bounds, uint listOption, uint windowId, uint imageOption);
    [DllImport(CG)] internal static extern void CGImageRelease(nint image);
    [DllImport(CG)] internal static extern nint CGPathCreateMutable();
    [DllImport(CG)] internal static extern void CGPathAddRect(nint path, nint transform, CGRect rect);
    [DllImport(CG)] internal static extern void CGPathRelease(nint path);

    private static nint _lib, _send, _sendSuper;
    private static nint Send0 => _send != 0 ? _send : (_send = NativeLibrary.GetExport(LibHandle, "objc_msgSend"));
    private static nint SendSuper0 => _sendSuper != 0 ? _sendSuper : (_sendSuper = NativeLibrary.GetExport(LibHandle, "objc_msgSendSuper"));
    private static nint LibHandle => _lib != 0 ? _lib : (_lib = NativeLibrary.Load(Lib));

    private static readonly Dictionary<string, nint> _sels = new(), _classes = new();
    /// <summary>A selector (cached).</summary>
    internal static nint Sel(string name)
    {
        if (!_sels.TryGetValue(name, out var s))
            _sels[name] = s = sel_registerName(name);
        return s;
    }
    /// <summary>A class by name (cached; 0 when the class does not exist).</summary>
    internal static nint Cls(string name)
    {
        if (_classes.TryGetValue(name, out var c) && c != 0)
            return c;
        c = objc_getClass(name);
        if (c != 0)
            _classes[name] = c;
        return c;
    }

    /// <summary>An autorelease pool for a stretch of native calls (getters return autoreleased objects; nothing drains them
    /// between GLFW's event polls otherwise).</summary>
    internal readonly struct Pool : IDisposable
    {
        private readonly nint _ctx;
        private Pool(nint c)
        {
            _ctx = c;
        }
        public static Pool Push() => new(objc_autoreleasePoolPush());
        public void Dispose()
        {
            if (_ctx != 0)
                objc_autoreleasePoolPop(_ctx);
        }
    }

    // ── typed objc_msgSend ──────────────────────────────────────────────────────────
    internal static nint Id(nint o, string sel) => ((delegate* unmanaged<nint, nint, nint>)Send0)(o, Sel(sel));
    internal static nint Id(nint o, string sel, nint a) => ((delegate* unmanaged<nint, nint, nint, nint>)Send0)(o, Sel(sel), a);
    internal static nint Id(nint o, string sel, nint a, nint b) => ((delegate* unmanaged<nint, nint, nint, nint, nint>)Send0)(o, Sel(sel), a, b);
    internal static nint Id(nint o, string sel, nint a, nint b, nint c) => ((delegate* unmanaged<nint, nint, nint, nint, nint, nint>)Send0)(o, Sel(sel), a, b, c);
    internal static nint IdLong(nint o, string sel, long a) => ((delegate* unmanaged<nint, nint, long, nint>)Send0)(o, Sel(sel), a);
    internal static nint IdPtrLong(nint o, string sel, nint a, long b) => ((delegate* unmanaged<nint, nint, nint, long, nint>)Send0)(o, Sel(sel), a, b);
    internal static nint IdPtrLongLong(nint o, string sel, nint a, long b, long c) => ((delegate* unmanaged<nint, nint, nint, long, long, nint>)Send0)(o, Sel(sel), a, b, c);
    internal static nint IdBytes(nint o, string sel, void* bytes, long len, long enc) => ((delegate* unmanaged<nint, nint, void*, long, long, nint>)Send0)(o, Sel(sel), bytes, len, enc);
    internal static nint IdRect(nint o, string sel, CGRect r) => ((delegate* unmanaged<nint, nint, CGRect, nint>)Send0)(o, Sel(sel), r);
    internal static nint IdRectPtr(nint o, string sel, CGRect r, nint a) => ((delegate* unmanaged<nint, nint, CGRect, nint, nint>)Send0)(o, Sel(sel), r, a);
    internal static nint IdPoint(nint o, string sel, CGPoint p) => ((delegate* unmanaged<nint, nint, CGPoint, nint>)Send0)(o, Sel(sel), p);
    internal static nint IdPointPtr(nint o, string sel, CGPoint p, nint a) => ((delegate* unmanaged<nint, nint, CGPoint, nint, nint>)Send0)(o, Sel(sel), p, a);
    internal static nint IdPtrPtrPtr(nint o, string sel, nint a, nint b, nint c) => Id(o, sel, a, b, c);
    internal static void V(nint o, string sel) => ((delegate* unmanaged<nint, nint, void>)Send0)(o, Sel(sel));
    internal static void V(nint o, string sel, nint a) => ((delegate* unmanaged<nint, nint, nint, void>)Send0)(o, Sel(sel), a);
    internal static void V(nint o, string sel, nint a, nint b) => ((delegate* unmanaged<nint, nint, nint, nint, void>)Send0)(o, Sel(sel), a, b);
    internal static void V(nint o, string sel, nint a, nint b, nint c) => ((delegate* unmanaged<nint, nint, nint, nint, nint, void>)Send0)(o, Sel(sel), a, b, c);
    internal static void VBool(nint o, string sel, bool v) => ((delegate* unmanaged<nint, nint, byte, void>)Send0)(o, Sel(sel), v ? (byte)1 : (byte)0);
    internal static void VLong(nint o, string sel, long v) => ((delegate* unmanaged<nint, nint, long, void>)Send0)(o, Sel(sel), v);
    internal static void VDouble(nint o, string sel, double v) => ((delegate* unmanaged<nint, nint, double, void>)Send0)(o, Sel(sel), v);
    internal static void VRect(nint o, string sel, CGRect r) => ((delegate* unmanaged<nint, nint, CGRect, void>)Send0)(o, Sel(sel), r);
    internal static void VPtrBool(nint o, string sel, nint a, bool v) => ((delegate* unmanaged<nint, nint, nint, byte, void>)Send0)(o, Sel(sel), a, v ? (byte)1 : (byte)0);
    internal static bool Bool(nint o, string sel) => ((delegate* unmanaged<nint, nint, byte>)Send0)(o, Sel(sel)) != 0;
    internal static bool Bool(nint o, string sel, nint a) => ((delegate* unmanaged<nint, nint, nint, byte>)Send0)(o, Sel(sel), a) != 0;
    internal static double Double(nint o, string sel) => ((delegate* unmanaged<nint, nint, double>)Send0)(o, Sel(sel));
    internal static long Long(nint o, string sel) => ((delegate* unmanaged<nint, nint, long>)Send0)(o, Sel(sel));
    internal static ulong ULong(nint o, string sel) => ((delegate* unmanaged<nint, nint, ulong>)Send0)(o, Sel(sel));
    internal static ushort UShort(nint o, string sel) => ((delegate* unmanaged<nint, nint, ushort>)Send0)(o, Sel(sel));
    /// <summary>A method returning an NSPoint / CGPoint (two doubles: registers on arm64 and x86-64 alike).</summary>
    internal static CGPoint Point(nint o, string sel) => ((delegate* unmanaged<nint, nint, CGPoint>)Send0)(o, Sel(sel));

    /// <summary>A method taking and returning an NSPoint (<c>convertPointToLayer:</c>).</summary>
    internal static CGPoint PointPoint(nint o, string sel, CGPoint p) => ((delegate* unmanaged<nint, nint, CGPoint, CGPoint>)Send0)(o, Sel(sel), p);
    /// <summary><c>convertPoint:fromView:</c>.</summary>
    internal static CGPoint PointPointPtr(nint o, string sel, CGPoint p, nint a) => ((delegate* unmanaged<nint, nint, CGPoint, nint, CGPoint>)Send0)(o, Sel(sel), p, a);
    internal static nint IdLong2Ptr(nint o, string sel, long a, nint b) => ((delegate* unmanaged<nint, nint, long, nint, nint>)Send0)(o, Sel(sel), a, b);
    internal static long Long2(nint o, string sel, nint a, nint b) => ((delegate* unmanaged<nint, nint, nint, nint, long>)Send0)(o, Sel(sel), a, b);
    internal static void VPtr(nint o, string sel, nint a) => V(o, sel, a);
    internal static double DoubleOf(nint o, string sel) => o == 0 ? 0 : Double(o, sel);

    [StructLayout(LayoutKind.Sequential)]
    private struct Super
    {
        public nint Receiver, Class;
    }
    /// <summary><c>[super sel:p]</c> from a method of a class defined here (super = <paramref name="superclass"/>).</summary>
    internal static nint SuperIdPoint(nint self, nint superclass, string sel, CGPoint p)
    {
        var s = new Super { Receiver = self, Class = superclass };
        return ((delegate* unmanaged<Super*, nint, CGPoint, nint>)SendSuper0)(&s, Sel(sel), p);
    }

    /// <summary><c>[obj respondsToSelector:sel]</c>.</summary>
    internal static bool Responds(nint o, string sel) => o != 0 && Bool(o, "respondsToSelector:", Sel(sel));
    /// <summary><c>[obj isKindOfClass:cls]</c>.</summary>
    internal static bool IsKind(nint o, string cls) => o != 0 && Cls(cls) is var c && c != 0 && Bool(o, "isKindOfClass:", c);
    /// <summary><c>[[cls alloc] init]</c> (+1).</summary>
    internal static nint New(string cls) => Id(Id(Cls(cls), "alloc"), "init");

    // ── strings, URLs ───────────────────────────────────────────────────────────────
    /// <summary>An autoreleased NSString (inside a <see cref="Pool"/>).</summary>
    internal static nint NSStr(string s)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(s);
        fixed (byte* p = bytes)
        {
            nint o = IdBytes(Id(Cls("NSString"), "alloc"), "initWithBytes:length:encoding:", p, bytes.Length, 4 /* NSUTF8StringEncoding */);
            return o == 0 ? 0 : objc_autorelease(o);
        }
    }
    /// <summary>The C# string of an NSString (null for nil).</summary>
    internal static string? Str(nint nsString)
    {
        if (nsString == 0)
            return null;
        nint u = Id(nsString, "UTF8String");
        return u == 0 ? null : Marshal.PtrToStringUTF8(u);
    }
    /// <summary><c>[NSURL URLWithString:]</c> (autoreleased; 0 when the string is not a URL).</summary>
    internal static nint NSUrl(string s) => Id(Cls("NSURL"), "URLWithString:", NSStr(s));
    /// <summary><c>[NSURL fileURLWithPath:isDirectory:YES]</c> (autoreleased).</summary>
    internal static nint NSFileUrl(string path) => ((delegate* unmanaged<nint, nint, nint, byte, nint>)Send0)(Cls("NSURL"), Sel("fileURLWithPath:isDirectory:"), NSStr(path), 1);
    /// <summary>A URL's absoluteString (null for nil).</summary>
    internal static string? UrlString(nint nsUrl) => nsUrl == 0 ? null : Str(Id(nsUrl, "absoluteString"));

    // ── classes defined at run time ─────────────────────────────────────────────────
    /// <summary>The class <paramref name="name"/> (a subclass of <paramref name="superclass"/>), created on first use; then
    /// <paramref name="methods"/> are (re)installed. A hot-reloaded run (tools/Live: every run is a new copy of the engine
    /// code) finds the class already registered and re-points its methods at its own code — nothing may message an instance
    /// in between (every instance is released at the run's end).</summary>
    internal static nint DefineClass(string name, string superclass, (string Sel, nint Imp, string Types)[] methods, params string[] protocols)
    {
        nint cls = objc_getClass(name);
        bool fresh = cls == 0;
        if (fresh)
        {
            cls = objc_allocateClassPair(Cls(superclass), name, 0);
            if (cls == 0)
                throw new InvalidOperationException("objc: cannot create class " + name);
            foreach (var p in protocols)
            {
                nint proto = objc_getProtocol(p);
                if (proto != 0)
                    class_addProtocol(cls, proto);
            }
        }
        foreach (var (sel, imp, types) in methods)
            class_replaceMethod(cls, Sel(sel), imp, types);
        if (fresh)
            objc_registerClassPair(cls);
        _classes[name] = cls;
        return cls;
    }

    // ── Blocks (completion handlers we hand to AppKit / WebKit) ────────────────────
    [StructLayout(LayoutKind.Sequential)]
    internal struct BlockLiteral
    {
        public nint Isa; public int Flags; public int Reserved; public nint Invoke; public BlockDescriptor* Descriptor; public nint Context;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct BlockDescriptor
    {
        public nuint Reserved; public nuint Size; public nint Signature;
    }

    private static nint _globalBlockIsa;
    private static readonly Dictionary<string, nint> _descriptors = new();
    private const int BlockIsGlobal = 1 << 28, BlockHasSignature = 1 << 30;

    /// <summary>A block calling <paramref name="invoke"/> (an <c>[UnmanagedCallersOnly]</c> function whose first argument is
    /// the block itself) with <paramref name="context"/> readable through <see cref="BlockContext"/>. It is a "global" block:
    /// Block_copy returns it as is and Block_release does nothing, so its memory is ours — free it with
    /// <see cref="FreeBlockLater"/> once it can no longer be called (never from inside its own invoke: the caller may still
    /// look at it while releasing it).</summary>
    internal static nint NewBlock(nint invoke, string signature, nint context)
    {
        if (_globalBlockIsa == 0)
            _globalBlockIsa = NativeLibrary.GetExport(NativeLibrary.Load(LibSystem), "_NSConcreteGlobalBlock");
        if (!_descriptors.TryGetValue(signature, out var d))
        {
            var desc = (BlockDescriptor*)NativeMemory.AllocZeroed((nuint)sizeof(BlockDescriptor));   // (kept for the process: a handful)
            desc->Size = (nuint)sizeof(BlockLiteral);
            desc->Signature = Marshal.StringToHGlobalAnsi(signature);
            _descriptors[signature] = d = (nint)desc;
        }
        var b = (BlockLiteral*)NativeMemory.AllocZeroed((nuint)sizeof(BlockLiteral));
        b->Isa = _globalBlockIsa;
        b->Flags = BlockIsGlobal | BlockHasSignature;
        b->Invoke = invoke;
        b->Descriptor = (BlockDescriptor*)d;
        b->Context = context;
        return (nint)b;
    }
    internal static nint BlockContext(nint block) => ((BlockLiteral*)block)->Context;

    private static readonly List<(nint Block, long Due)> _toFree = new();
    /// <summary>Free a block of ours a few seconds from now (whoever called it is done with it by then).</summary>
    internal static void FreeBlockLater(nint block)
    {
        if (block == 0)
            return;
        ((BlockLiteral*)block)->Context = 0;
        _toFree.Add((block, Environment.TickCount64 + 5000));
    }
    /// <summary>Free the blocks whose time came (all of them with <paramref name="all"/>: the run's teardown).</summary>
    internal static void FreeDueBlocks(bool all = false)
    {
        if (_toFree.Count == 0)
            return;
        long now = Environment.TickCount64;
        for (int i = _toFree.Count - 1; i >= 0; i--)
            if (all || _toFree[i].Due <= now)
            {
                NativeMemory.Free((void*)_toFree[i].Block);
                _toFree.RemoveAt(i);
            }
    }

    /// <summary>Call a block WebKit / AppKit handed us: <c>void (^)(NSInteger)</c>.</summary>
    internal static void CallBlockLong(nint block, long v) => ((delegate* unmanaged<nint, long, void>)((BlockLiteral*)block)->Invoke)(block, v);
    /// <summary><c>void (^)(BOOL)</c>.</summary>
    internal static void CallBlockBool(nint block, bool v) => ((delegate* unmanaged<nint, byte, void>)((BlockLiteral*)block)->Invoke)(block, v ? (byte)1 : (byte)0);
    /// <summary><c>void (^)(id)</c> / <c>void (^)(void)</c>.</summary>
    internal static void CallBlockId(nint block, nint v) => ((delegate* unmanaged<nint, nint, void>)((BlockLiteral*)block)->Invoke)(block, v);
    internal static void CallBlock(nint block) => ((delegate* unmanaged<nint, void>)((BlockLiteral*)block)->Invoke)(block);

    // ── CoreGraphics helpers ─────────────────────────────────────────────────────────
    private static nint _srgb;
    /// <summary>The sRGB colour space (kept).</summary>
    internal static nint SrgbSpace()
    {
        if (_srgb != 0)
            return _srgb;
        nint name = *(nint*)NativeLibrary.GetExport(NativeLibrary.Load(CG), "kCGColorSpaceSRGB");
        return _srgb = CGColorSpaceCreateWithName(name);
    }

    /// <summary>A CGImage's pixels as RGBA8 (premultiplied, row 0 = the top, sRGB) into <paramref name="buf"/> (grown when
    /// needed). Returns false for an empty image.</summary>
    internal static bool ImagePixels(nint cgImage, ref byte[]? buf, out int w, out int h)
    {
        w = (int)CGImageGetWidth(cgImage);
        h = (int)CGImageGetHeight(cgImage);
        if (w <= 0 || h <= 0)
            return false;
        int need = w * h * 4;
        if (buf == null || buf.Length < need)
            buf = GC.AllocateUninitializedArray<byte>(need, pinned: true);
        fixed (byte* p = buf)
        {
            // kCGImageAlphaPremultipliedLast (1) | kCGBitmapByteOrder32Big (4 << 12): bytes R, G, B, A
            nint ctx = CGBitmapContextCreate(p, (nuint)w, (nuint)h, 8, (nuint)(w * 4), SrgbSpace(), 1u | (4u << 12));
            if (ctx == 0)
                return false;
            CGContextDrawImage(ctx, new CGRect(0, 0, w, h), cgImage);
            CGContextRelease(ctx);
        }
        return true;
    }
}
