// three.js r186 API for BdvEngine — constants (src/constants.js), same names and numeric values.
//
//   using BdvEngine.Three;
//   using static BdvEngine.Three.THREE;     // DoubleSide, SRGBColorSpace, ... unqualified (THREE.DoubleSide also works)
//   using Math = BdvEngine.Three.JsMath;    // Math.sin / Math.PI / Math.random() exactly as in JS
namespace BdvEngine.Three;

/// <summary>three.js's exported constants (and a few browser globals TS code leans on: <c>window</c>,
/// <c>document</c>, <c>performance</c>, <c>console</c>, <c>requestAnimationFrame</c>). Import with
/// <c>using static BdvEngine.Three.THREE;</c> so ported code can keep writing <c>DoubleSide</c> /
/// <c>THREE.DoubleSide</c>.</summary>
public static partial class THREE
{
    public const string REVISION = "186";

    public static class MOUSE
    {
        public const int LEFT = 0, MIDDLE = 1, RIGHT = 2, ROTATE = 0, DOLLY = 1, PAN = 2;
    }
    public static class TOUCH
    {
        public const int ROTATE = 0, PAN = 1, DOLLY_PAN = 2, DOLLY_ROTATE = 3;
    }

    public const int CullFaceNone = 0, CullFaceBack = 1, CullFaceFront = 2, CullFaceFrontBack = 3;
    public const int BasicShadowMap = 0, PCFShadowMap = 1, PCFSoftShadowMap = 2, VSMShadowMap = 3;
    public const int FrontSide = 0, BackSide = 1, DoubleSide = 2;
    public const int NoBlending = 0, NormalBlending = 1, AdditiveBlending = 2, SubtractiveBlending = 3, MultiplyBlending = 4, CustomBlending = 5, MaterialBlending = 6;
    public const int AddEquation = 100, SubtractEquation = 101, ReverseSubtractEquation = 102, MinEquation = 103, MaxEquation = 104;
    public const int ZeroFactor = 200, OneFactor = 201, SrcColorFactor = 202, OneMinusSrcColorFactor = 203, SrcAlphaFactor = 204,
        OneMinusSrcAlphaFactor = 205, DstAlphaFactor = 206, OneMinusDstAlphaFactor = 207, DstColorFactor = 208, OneMinusDstColorFactor = 209,
        SrcAlphaSaturateFactor = 210, ConstantColorFactor = 211, OneMinusConstantColorFactor = 212, ConstantAlphaFactor = 213, OneMinusConstantAlphaFactor = 214;
    public const int NeverDepth = 0, AlwaysDepth = 1, LessDepth = 2, LessEqualDepth = 3, EqualDepth = 4, GreaterEqualDepth = 5, GreaterDepth = 6, NotEqualDepth = 7;
    public const int MultiplyOperation = 0, MixOperation = 1, AddOperation = 2;
    public const int NoToneMapping = 0, LinearToneMapping = 1, ReinhardToneMapping = 2, CineonToneMapping = 3, ACESFilmicToneMapping = 4,
        CustomToneMapping = 5, AgXToneMapping = 6, NeutralToneMapping = 7;
    public const string AttachedBindMode = "attached", DetachedBindMode = "detached";
    public const int UVMapping = 300, CubeReflectionMapping = 301, CubeRefractionMapping = 302, EquirectangularReflectionMapping = 303,
        EquirectangularRefractionMapping = 304, CubeUVReflectionMapping = 306;
    public const int RepeatWrapping = 1000, ClampToEdgeWrapping = 1001, MirroredRepeatWrapping = 1002;
    public const int NearestFilter = 1003, NearestMipmapNearestFilter = 1004, NearestMipMapNearestFilter = 1004, NearestMipmapLinearFilter = 1005,
        NearestMipMapLinearFilter = 1005, LinearFilter = 1006, LinearMipmapNearestFilter = 1007, LinearMipMapNearestFilter = 1007,
        LinearMipmapLinearFilter = 1008, LinearMipMapLinearFilter = 1008;
    public const int UnsignedByteType = 1009, ByteType = 1010, ShortType = 1011, UnsignedShortType = 1012, IntType = 1013, UnsignedIntType = 1014,
        FloatType = 1015, HalfFloatType = 1016, UnsignedShort4444Type = 1017, UnsignedShort5551Type = 1018, UnsignedInt248Type = 1020;
    public const int AlphaFormat = 1021, RGBFormat = 1022, RGBAFormat = 1023, DepthFormat = 1026, DepthStencilFormat = 1027, RedFormat = 1028,
        RedIntegerFormat = 1029, RGFormat = 1030, RGIntegerFormat = 1031, RGBIntegerFormat = 1032, RGBAIntegerFormat = 1033;
    public const int LoopOnce = 2200, LoopRepeat = 2201, LoopPingPong = 2202;
    public const int InterpolateDiscrete = 2300, InterpolateLinear = 2301, InterpolateSmooth = 2302, InterpolateBezier = 2303;
    public const int ZeroCurvatureEnding = 2400, ZeroSlopeEnding = 2401, WrapAroundEnding = 2402;
    public const int NormalAnimationBlendMode = 2500, AdditiveAnimationBlendMode = 2501;
    public const int TrianglesDrawMode = 0, TriangleStripDrawMode = 1, TriangleFanDrawMode = 2;
    public const int BasicDepthPacking = 3200, RGBADepthPacking = 3201, RGBDepthPacking = 3202, RGDepthPacking = 3203;
    public const int TangentSpaceNormalMap = 0, ObjectSpaceNormalMap = 1;
    public const string NoColorSpace = "", SRGBColorSpace = "srgb", LinearSRGBColorSpace = "srgb-linear";
    public const string LinearTransfer = "linear", SRGBTransfer = "srgb";
    public const int ZeroStencilOp = 0, KeepStencilOp = 7680, ReplaceStencilOp = 7681, IncrementStencilOp = 7682, DecrementStencilOp = 7683,
        IncrementWrapStencilOp = 34055, DecrementWrapStencilOp = 34056, InvertStencilOp = 5386;
    public const int NeverStencilFunc = 512, LessStencilFunc = 513, EqualStencilFunc = 514, LessEqualStencilFunc = 515, GreaterStencilFunc = 516,
        NotEqualStencilFunc = 517, GreaterEqualStencilFunc = 518, AlwaysStencilFunc = 519;
    public const int NeverCompare = 512, LessCompare = 513, EqualCompare = 514, LessEqualCompare = 515, GreaterCompare = 516,
        NotEqualCompare = 517, GreaterEqualCompare = 518, AlwaysCompare = 519;
    public const int StaticDrawUsage = 35044, DynamicDrawUsage = 35048, StreamDrawUsage = 35040, StaticReadUsage = 35045,
        DynamicReadUsage = 35049, StreamReadUsage = 35041, StaticCopyUsage = 35046, DynamicCopyUsage = 35050, StreamCopyUsage = 35042;
    public const string GLSL1 = "100", GLSL3 = "300 es";
    public const int WebGLCoordinateSystem = 2000, WebGPUCoordinateSystem = 2001;

    // ── browser globals ported TS code uses ─────────────────────────────────────────────────

    /// <summary>The browser window — the HTML DOM's (<c>BdvEngine.Dom</c>): <c>innerWidth / innerHeight / devicePixelRatio</c>
    /// (the engine viewport, logical pixels), events, timers, <c>getComputedStyle</c>, <c>localStorage</c>.</summary>
    public static readonly JsWindow window = new();
    /// <summary>The HTML document (<c>BdvEngine.Dom</c>): <c>document.createElement('div')</c>, <c>document.body.appendChild(el)</c>
    /// … drawn over the 3D view in the HUD pass. <c>document.body.appendChild(renderer.domElement)</c> is accepted and ignored.</summary>
    public static readonly JsDocument document = new();
    /// <summary>three's <c>THREE.ShaderChunk</c>: the GLSL chunk sources, mutable. Patch them before materials compile
    /// (e.g. global cel shading: <c>ShaderChunk["lights_pars_begin"] = "#define X 1\n" + ShaderChunk["lights_pars_begin"]</c>);
    /// programs compiled afterwards use the patched text.</summary>
    public static ShaderChunkLibrary ShaderChunk => BdvEngine.Three.Renderers.ShaderChunkSource.Chunks;
    /// <summary><c>performance.now()</c> in milliseconds since startup.</summary>
    public static readonly JsPerformance performance = new();
    /// <summary><c>console.log/warn/error</c> → stdout.</summary>
    public static readonly JsConsole console = new();

    /// <summary>Queue <paramref name="callback"/> for the next frame (three.js examples' <c>function animate() {
    /// requestAnimationFrame(animate); ... }</c>). The callback receives the frame time in milliseconds.</summary>
    public static int requestAnimationFrame(Action<double> callback) => ThreeApp.RequestFrame(callback);
    public static int requestAnimationFrame(Action callback) => ThreeApp.RequestFrame(_ => callback());
    public static void cancelAnimationFrame(int id) => ThreeApp.CancelFrame(id);

    // ── [dom] more browser globals (BdvEngine.Dom): timers on the engine clock, storage, computed style ──
    public static int setTimeout(Action handler, double timeout = 0) => BdvEngine.Dom.DOM.setTimeout(handler, timeout);
    public static void clearTimeout(int? id) => BdvEngine.Dom.DOM.clearTimeout(id);
    public static int setInterval(Action handler, double timeout = 0) => BdvEngine.Dom.DOM.setInterval(handler, timeout);
    public static void clearInterval(int? id) => BdvEngine.Dom.DOM.clearInterval(id);
    public static void queueMicrotask(Action callback) => BdvEngine.Dom.DOM.queueMicrotask(callback);
    /// <summary><c>localStorage</c>: string storage persisted to a JSON file (<see cref="BdvEngine.Dom.Storage.FilePath"/>).</summary>
    public static BdvEngine.Dom.Storage localStorage => BdvEngine.Dom.Storage.Local;
    public static BdvEngine.Dom.Storage sessionStorage => BdvEngine.Dom.Storage.Session;
    /// <summary><c>indexedDB</c> (<see cref="BdvEngine.Dom.IDBFactory"/>).</summary>
    public static BdvEngine.Dom.IDBFactory indexedDB => BdvEngine.Dom.IDBFactory.Instance;
    /// <summary><c>location</c> (its <c>search</c> holds the command line's <c>--key value</c> arguments).</summary>
    public static BdvEngine.Dom.Location location => window.location;
    public static string atob(string data) => BdvEngine.Dom.WebEncoding.atob(data);
    public static string btoa(string data) => BdvEngine.Dom.WebEncoding.btoa(data);
    public static BdvEngine.Dom.Css.CSSStyleDeclaration getComputedStyle(BdvEngine.Dom.Element element, string? pseudoElt = null) => window.getComputedStyle(element, pseudoElt);
    /// <summary>Bare <c>innerWidth</c> / <c>innerHeight</c> (TS globals).</summary>
    public static double innerWidth => window.innerWidth;
    public static double innerHeight => window.innerHeight;
    public static double devicePixelRatio => window.devicePixelRatio;
    // ── [dom] end ──

    // ── [dom] window / document ARE the HTML DOM (BdvEngine.Dom): createElement, body, events, timers … ──
    /// <summary>The DOM window (<see cref="BdvEngine.Dom.Window"/>): <c>innerWidth</c>, <c>addEventListener</c>
    /// (resize, keydown, pointermove …), timers, <c>getComputedStyle</c>, <c>localStorage</c>.</summary>
    public sealed class JsWindow : BdvEngine.Dom.Window
    {
    }

    public sealed class JsElement
    {
        public readonly Dictionary<string, object?> style = new();
        public object appendChild(object child) => child;
        public object removeChild(object child) => child;
        public void addEventListener(string type, Delegate listener, object? options = null)
        {
        }
        public void removeEventListener(string type, Delegate listener)
        {
        }
        public double clientWidth => THREE.window.innerWidth;
        public double clientHeight => THREE.window.innerHeight;
    }

    /// <summary>The DOM document (<see cref="BdvEngine.Dom.Document"/>): <c>createElement</c>, <c>body</c>,
    /// <c>getElementById</c>, <c>querySelector</c>, events. <c>body.appendChild(renderer.domElement)</c> is still accepted
    /// and ignored.</summary>
    public sealed class JsDocument : BdvEngine.Dom.Document
    {
    }
    // ── [dom] end ──

    public sealed class JsPerformance
    {
        private static readonly System.Diagnostics.Stopwatch _sw = System.Diagnostics.Stopwatch.StartNew();
        /// <summary>Replaces the clock (a web host makes <c>performance.now()</c> follow the engine frame clock).</summary>
        public static Func<double>? Clock;
        public double now() => Clock?.Invoke() ?? _sw.Elapsed.TotalMilliseconds;
    }

    public sealed class JsConsole
    {
        public void log(params object?[] args) => System.Console.WriteLine(string.Join(" ", args.Select(Fmt)));
        public void warn(params object?[] args) => System.Console.WriteLine("[warn] " + string.Join(" ", args.Select(Fmt)));
        public void error(params object?[] args) => System.Console.Error.WriteLine("[error] " + string.Join(" ", args.Select(Fmt)));
        public void info(params object?[] args) => log(args);
        private static string Fmt(object? o) => o switch
        {
            null => "null",
            double d => JsMath.NumberToString(d),
            float f => JsMath.NumberToString(f),
            _ => o.ToString() ?? "",
        };
    }
}
