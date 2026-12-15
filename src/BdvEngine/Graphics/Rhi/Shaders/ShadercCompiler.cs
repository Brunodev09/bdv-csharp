using System.Runtime.InteropServices;
using System.Text;
using Silk.NET.Shaderc;

namespace BdvEngine.Rhi.Shaders;

public enum GlslStage
{
    Vertex, Fragment, Compute
}

/// <summary>
/// [webgpu] Thread-safe wrapper around libshaderc: one process-wide compiler object (shaderc compilers are safe to share
/// between threads), fresh compile options per call. Used by <see cref="GlslTranslator"/> to run the GLSL preprocessor
/// (macros, <c>#ifdef</c> variants) and to compile the Vulkan flavour to SPIR-V 1.0 for wgpu.
/// </summary>
public static unsafe class ShadercCompiler
{
    private static readonly object _gate = new();
    private static Shaderc? _api;
    private static Compiler* _compiler;

    private static Shaderc Api
    {
        get
        {
            if (_api != null)
                return _api;
            lock (_gate)
            {
                if (_api == null)
                {
                    var api = Shaderc.GetApi();
                    _compiler = api.CompilerInitialize();
                    if (_compiler == null)
                        throw new InvalidOperationException("shaderc_compiler_initialize failed");
                    _api = api;
                }
            }
            return _api;
        }
    }

    private static ShaderKind Kind(GlslStage s) => s switch
    {
        GlslStage.Vertex => ShaderKind.VertexShader,
        GlslStage.Fragment => ShaderKind.FragmentShader,
        _ => ShaderKind.ComputeShader,
    };

    /// <summary>Run the preprocessor (no compilation). Returns null and fills <paramref name="log"/> on failure.</summary>
    public static string? Preprocess(string source, GlslStage stage, out string log)
    {
        var api = Api;
        var opts = api.CompileOptionsInitialize();
        try
        {
            api.CompileOptionsSetSourceLanguage(opts, SourceLanguage.Glsl);
            api.CompileOptionsSetSuppressWarnings(opts);
            var res = Run(api, opts, source, stage, preprocessOnly: true, out log);
            return res == null ? null : Encoding.UTF8.GetString(res);
        }
        finally { api.CompileOptionsRelease(opts); }
    }

    /// <summary>Compile Vulkan-flavoured GLSL to SPIR-V (Vulkan 1.0 / SPIR-V 1.0). Returns null + log on failure.
    /// <paramref name="optimize"/> = shaderc Performance (-O), else Zero.</summary>
    public static byte[]? CompileToSpirv(string source, GlslStage stage, out string log, bool optimize = true)
    {
        var api = Api;
        var opts = api.CompileOptionsInitialize();
        try
        {
            api.CompileOptionsSetSourceLanguage(opts, SourceLanguage.Glsl);
            api.CompileOptionsSetTargetEnv(opts, TargetEnv.Vulkan, (uint)EnvVersion.Vulkan10);
            api.CompileOptionsSetTargetSpirv(opts, SpirvVersion.Shaderc10);
            api.CompileOptionsSetOptimizationLevel(opts, optimize ? OptimizationLevel.Performance : OptimizationLevel.Zero);
            api.CompileOptionsSetSuppressWarnings(opts);
            return Run(api, opts, source, stage, preprocessOnly: false, out log);
        }
        finally { api.CompileOptionsRelease(opts); }
    }

    /// <summary>Syntax/semantic check of GL-flavoured GLSL (410 core) with glslang's OpenGL front end (auto-bound samplers,
    /// auto-mapped locations). Not a substitute for the driver, but it catches type errors, redeclarations and
    /// mismatched blocks without a GL context. Returns true when it compiles.</summary>
    public static bool CheckGl(string source, GlslStage stage, out string log)
    {
        var api = Api;
        var opts = api.CompileOptionsInitialize();
        try
        {
            api.CompileOptionsSetSourceLanguage(opts, SourceLanguage.Glsl);
            api.CompileOptionsSetTargetEnv(opts, TargetEnv.Opengl, (uint)EnvVersion.Opengl45);
            api.CompileOptionsSetAutoBindUniforms(opts, true);
            api.CompileOptionsSetAutoMapLocations(opts, true);
            api.CompileOptionsSetOptimizationLevel(opts, OptimizationLevel.Zero);
            api.CompileOptionsSetSuppressWarnings(opts);
            return Run(api, opts, source, stage, preprocessOnly: false, out log) != null;
        }
        finally { api.CompileOptionsRelease(opts); }
    }

    private static byte[]? Run(Shaderc api, CompileOptions* opts, string source, GlslStage stage, bool preprocessOnly, out string log)
    {
        var src = Encoding.UTF8.GetBytes(source);
        var file = Encoding.UTF8.GetBytes(stage == GlslStage.Vertex ? "vert.glsl\0" : stage == GlslStage.Fragment ? "frag.glsl\0" : "comp.glsl\0");
        var entry = "main\0"u8.ToArray();
        CompilationResult* r;
        fixed (byte* sp = src)
        fixed (byte* fp = file)
        fixed (byte* ep = entry)
        {
            r = preprocessOnly
                ? api.CompileIntoPreprocessedText(_compiler, sp, (nuint)src.Length, Kind(stage), fp, ep, opts)
                : api.CompileIntoSpv(_compiler, sp, (nuint)src.Length, Kind(stage), fp, ep, opts);
        }
        try
        {
            var status = api.ResultGetCompilationStatus(r);
            var msg = api.ResultGetErrorMessage(r);
            log = msg == null ? "" : Marshal.PtrToStringUTF8((nint)msg) ?? "";
            if (status != CompilationStatus.Success)
            {
                if (log.Length == 0)
                    log = status.ToString();
                return null;
            }
            var len = (int)api.ResultGetLength(r);
            var bytes = new byte[len];
            Marshal.Copy((nint)api.ResultGetBytes(r), bytes, 0, len);
            return bytes;
        }
        finally { api.ResultRelease(r); }
    }
}
