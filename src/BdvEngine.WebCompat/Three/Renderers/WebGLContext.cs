namespace BdvEngine.Three;

/// <summary>three's <c>renderer.getContextAttributes()</c>.</summary>
public sealed class WebGLContextAttributes
{
    public bool alpha, antialias, depth = true, stencil, premultipliedAlpha = true, preserveDrawingBuffer, failIfMajorPerformanceCaveat, desynchronized, xrCompatible;
    public string powerPreference = "default";
}

/// <summary>three's <c>renderer.extensions</c> (WebGLExtensions): <c>has(name)</c> / <c>get(name)</c> over the extensions the
/// renderer's context reports (<see cref="WebGLRenderingContext.getSupportedExtensions"/>: Chrome's WebGL 2 set on an Apple
/// GPU — <c>OES_texture_float_linear</c>, <c>EXT_color_buffer_float</c>, …); <c>get</c> of a missing one warns once and
/// returns null, like three.</summary>
public sealed class WebGLExtensions
{
    private readonly WebGLRenderer _r;
    private readonly HashSet<string> _warned = new();
    internal WebGLExtensions(WebGLRenderer r)
    {
        _r = r;
    }
    public bool has(string name) => _r.getContext().getExtension(name) != null;
    public object? get(string name)
    {
        var e = _r.getContext().getExtension(name);
        if (e == null && _warned.Add(name))
            System.Console.Error.WriteLine("THREE.WebGLRenderer: " + name + " extension not supported.");
        return e;
    }
    public void init()
    {
    }
}

/// <summary>
/// What <see cref="WebGLRenderer.getContext"/> returns: the parts of a WebGL2 context games use next to three —
/// <c>readPixels</c> from the drawing buffer (the current render target, else the renderer's canvas / window buffer;
/// rows bottom-up like WebGL), <c>drawingBufferWidth/Height</c>, <c>getExtension</c> / <c>getSupportedExtensions</c>,
/// <c>getParameter</c> for the usual limits, <c>isContextLost</c>, and the GL enum constants. Draw calls are not exposed.
/// </summary>
public sealed class WebGLRenderingContext
{
    private readonly WebGLRenderer _r;
    internal WebGLRenderingContext(WebGLRenderer r)
    {
        _r = r;
    }

    public dynamic canvas => _r.domElement;
    public int drawingBufferWidth => _r.DrawingBufferSize().w;
    public int drawingBufferHeight => _r.DrawingBufferSize().h;
    public string drawingBufferColorSpace = "srgb", unpackColorSpace = "srgb";

    public void readPixels(double x, double y, double width, double height, double format, double type, TypedArray? pixels, double dstOffset = 0)
        => _r.ReadPixels((int)x, (int)y, (int)width, (int)height, (int)format, (int)type, pixels, (int)dstOffset);

    public bool isContextLost() => false;
    public WebGLContextAttributes getContextAttributes() => _r.getContextAttributes();
    public void flush()
    {
        Gfx.Ctx.Flush();
    }
    public void finish()
    {
        Gfx.Ctx.Finish();
    }
    public void pixelStorei(double pname, double param)
    {
    }

    private static readonly string[] Extensions =
    {
        "EXT_color_buffer_float", "EXT_color_buffer_half_float", "EXT_float_blend", "EXT_texture_filter_anisotropic", "OES_texture_float_linear",
        "WEBGL_lose_context", "WEBGL_debug_renderer_info", "KHR_parallel_shader_compile",
    };
    public string[] getSupportedExtensions() => (string[])Extensions.Clone();
    /// <summary>A supported extension's object (its constants / <c>loseContext()</c> no-ops), null for others.</summary>
    public object? getExtension(string name) => Array.IndexOf(Extensions, name) < 0 ? null : name switch
    {
        "WEBGL_lose_context" => new LoseContext(),
        "WEBGL_debug_renderer_info" => new DebugRendererInfo(),
        "EXT_texture_filter_anisotropic" => new AnisotropicExt(),
        _ => new object(),
    };
    public sealed class LoseContext
    {
        public void loseContext()
        {
        }
        public void restoreContext()
        {
        }
    }
    public sealed class DebugRendererInfo
    {
        public const int UNMASKED_VENDOR_WEBGL = 0x9245, UNMASKED_RENDERER_WEBGL = 0x9246;
    }
    public sealed class AnisotropicExt
    {
        public const int TEXTURE_MAX_ANISOTROPY_EXT = 0x84FE, MAX_TEXTURE_MAX_ANISOTROPY_EXT = 0x84FF;
    }

    /// <summary>The usual limits / strings (WebGL 2 values of a desktop GPU).</summary>
    public object? getParameter(double pname) => (int)pname switch
    {
        GL.MAX_TEXTURE_SIZE => 16384,
        GL.MAX_RENDERBUFFER_SIZE => 16384,
        GL.MAX_SAMPLES => 4,
        GL.MAX_TEXTURE_IMAGE_UNITS => 16,
        GL.MAX_VERTEX_TEXTURE_IMAGE_UNITS => 16,
        GL.MAX_COMBINED_TEXTURE_IMAGE_UNITS => 32,
        GL.MAX_VERTEX_ATTRIBS => 16,
        GL.MAX_VARYING_VECTORS => 30,
        GL.MAX_VERTEX_UNIFORM_VECTORS => 1024,
        GL.MAX_FRAGMENT_UNIFORM_VECTORS => 1024,
        GL.MAX_3D_TEXTURE_SIZE => 2048,
        GL.MAX_ARRAY_TEXTURE_LAYERS => 2048,
        GL.MAX_CUBE_MAP_TEXTURE_SIZE => 16384,
        0x84FF => 16.0,
        GL.VERSION => "WebGL 2.0",
        GL.SHADING_LANGUAGE_VERSION => "WebGL GLSL ES 3.00",
        GL.VENDOR => "WebKit",
        GL.RENDERER => "WebKit WebGL",
        0x9245 => Gfx.Ctx.GetStringS(Silk.NET.OpenGL.StringName.Vendor),
        0x9246 => Gfx.Ctx.GetStringS(Silk.NET.OpenGL.StringName.Renderer),
        _ => null,
    };

    /// <summary>The WebGL 2 enum values (also instance properties: <c>gl.RGBA</c>).</summary>
    public static class GL
    {
        public const int DEPTH_BUFFER_BIT = 0x0100, STENCIL_BUFFER_BIT = 0x0400, COLOR_BUFFER_BIT = 0x4000, POINTS = 0, LINES = 1, LINE_LOOP = 2;
        public const int LINE_STRIP = 3, TRIANGLES = 4, TRIANGLE_STRIP = 5, TRIANGLE_FAN = 6, BYTE = 0x1400, UNSIGNED_BYTE = 0x1401;
        public const int SHORT = 0x1402, UNSIGNED_SHORT = 0x1403, INT = 0x1404, UNSIGNED_INT = 0x1405, FLOAT = 0x1406, HALF_FLOAT = 0x140B;
        public const int DEPTH_COMPONENT = 0x1902, ALPHA = 0x1906, RGB = 0x1907, RGBA = 0x1908, LUMINANCE = 0x1909, LUMINANCE_ALPHA = 0x190A;
        public const int RED = 0x1903, RG = 0x8227, RGBA8 = 0x8058, RGBA16F = 0x881A, RGBA32F = 0x8814, SRGB8_ALPHA8 = 0x8C43;
        public const int TEXTURE_2D = 0x0DE1, TEXTURE_2D_ARRAY = 0x8C1A, TEXTURE_3D = 0x806F, TEXTURE_CUBE_MAP = 0x8513, NEAREST = 0x2600, LINEAR = 0x2601;
        public const int CLAMP_TO_EDGE = 0x812F, REPEAT = 0x2901, MIRRORED_REPEAT = 0x8370, FRAMEBUFFER = 0x8D40, READ_FRAMEBUFFER = 0x8CA8, DRAW_FRAMEBUFFER = 0x8CA9;
        public const int RENDERBUFFER = 0x8D41, MAX_TEXTURE_SIZE = 0x0D33, MAX_RENDERBUFFER_SIZE = 0x84E8, MAX_SAMPLES = 0x8D57, MAX_TEXTURE_IMAGE_UNITS = 0x8872, MAX_VERTEX_TEXTURE_IMAGE_UNITS = 0x8B4C;
        public const int MAX_COMBINED_TEXTURE_IMAGE_UNITS = 0x8B4D, MAX_VERTEX_ATTRIBS = 0x8869, MAX_VARYING_VECTORS = 0x8DFC, MAX_VERTEX_UNIFORM_VECTORS = 0x8DFB, MAX_FRAGMENT_UNIFORM_VECTORS = 0x8DFD, MAX_3D_TEXTURE_SIZE = 0x8073;
        public const int MAX_ARRAY_TEXTURE_LAYERS = 0x88FF, MAX_CUBE_MAP_TEXTURE_SIZE = 0x851C, VENDOR = 0x1F00, RENDERER = 0x1F01, VERSION = 0x1F02, SHADING_LANGUAGE_VERSION = 0x8B8C;
        public const int NO_ERROR = 0;
    }

    // ── constants as instance members (JS: gl.RGBA) ──
    public int DEPTH_BUFFER_BIT => GL.DEPTH_BUFFER_BIT;
    public int STENCIL_BUFFER_BIT => GL.STENCIL_BUFFER_BIT;
    public int COLOR_BUFFER_BIT => GL.COLOR_BUFFER_BIT;
    public int POINTS => GL.POINTS;
    public int LINES => GL.LINES;
    public int LINE_LOOP => GL.LINE_LOOP;
    public int LINE_STRIP => GL.LINE_STRIP;
    public int TRIANGLES => GL.TRIANGLES;
    public int TRIANGLE_STRIP => GL.TRIANGLE_STRIP;
    public int TRIANGLE_FAN => GL.TRIANGLE_FAN;
    public int BYTE => GL.BYTE;
    public int UNSIGNED_BYTE => GL.UNSIGNED_BYTE;
    public int SHORT => GL.SHORT;
    public int UNSIGNED_SHORT => GL.UNSIGNED_SHORT;
    public int INT => GL.INT;
    public int UNSIGNED_INT => GL.UNSIGNED_INT;
    public int FLOAT => GL.FLOAT;
    public int HALF_FLOAT => GL.HALF_FLOAT;
    public int DEPTH_COMPONENT => GL.DEPTH_COMPONENT;
    public int ALPHA => GL.ALPHA;
    public int RGB => GL.RGB;
    public int RGBA => GL.RGBA;
    public int LUMINANCE => GL.LUMINANCE;
    public int LUMINANCE_ALPHA => GL.LUMINANCE_ALPHA;
    public int RED => GL.RED;
    public int RG => GL.RG;
    public int RGBA8 => GL.RGBA8;
    public int RGBA16F => GL.RGBA16F;
    public int RGBA32F => GL.RGBA32F;
    public int SRGB8_ALPHA8 => GL.SRGB8_ALPHA8;
    public int TEXTURE_2D => GL.TEXTURE_2D;
    public int TEXTURE_2D_ARRAY => GL.TEXTURE_2D_ARRAY;
    public int TEXTURE_3D => GL.TEXTURE_3D;
    public int TEXTURE_CUBE_MAP => GL.TEXTURE_CUBE_MAP;
    public int NEAREST => GL.NEAREST;
    public int LINEAR => GL.LINEAR;
    public int CLAMP_TO_EDGE => GL.CLAMP_TO_EDGE;
    public int REPEAT => GL.REPEAT;
    public int MIRRORED_REPEAT => GL.MIRRORED_REPEAT;
    public int FRAMEBUFFER => GL.FRAMEBUFFER;
    public int READ_FRAMEBUFFER => GL.READ_FRAMEBUFFER;
    public int DRAW_FRAMEBUFFER => GL.DRAW_FRAMEBUFFER;
    public int RENDERBUFFER => GL.RENDERBUFFER;
    public int MAX_TEXTURE_SIZE => GL.MAX_TEXTURE_SIZE;
    public int MAX_RENDERBUFFER_SIZE => GL.MAX_RENDERBUFFER_SIZE;
    public int MAX_SAMPLES => GL.MAX_SAMPLES;
    public int MAX_TEXTURE_IMAGE_UNITS => GL.MAX_TEXTURE_IMAGE_UNITS;
    public int MAX_VERTEX_TEXTURE_IMAGE_UNITS => GL.MAX_VERTEX_TEXTURE_IMAGE_UNITS;
    public int MAX_COMBINED_TEXTURE_IMAGE_UNITS => GL.MAX_COMBINED_TEXTURE_IMAGE_UNITS;
    public int MAX_VERTEX_ATTRIBS => GL.MAX_VERTEX_ATTRIBS;
    public int MAX_VARYING_VECTORS => GL.MAX_VARYING_VECTORS;
    public int MAX_VERTEX_UNIFORM_VECTORS => GL.MAX_VERTEX_UNIFORM_VECTORS;
    public int MAX_FRAGMENT_UNIFORM_VECTORS => GL.MAX_FRAGMENT_UNIFORM_VECTORS;
    public int MAX_3D_TEXTURE_SIZE => GL.MAX_3D_TEXTURE_SIZE;
    public int MAX_ARRAY_TEXTURE_LAYERS => GL.MAX_ARRAY_TEXTURE_LAYERS;
    public int MAX_CUBE_MAP_TEXTURE_SIZE => GL.MAX_CUBE_MAP_TEXTURE_SIZE;
    public int VENDOR => GL.VENDOR;
    public int RENDERER => GL.RENDERER;
    public int VERSION => GL.VERSION;
    public int SHADING_LANGUAGE_VERSION => GL.SHADING_LANGUAGE_VERSION;
    public int NO_ERROR => GL.NO_ERROR;
    public int getError() => GL.NO_ERROR;
}
