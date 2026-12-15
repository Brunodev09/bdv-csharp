#pragma warning disable CS1591
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace BdvEngine.Rhi.WebGpu.Native;

// [webgpu] Hand-written half of the wgpu-native bindings: the C basics the generated file (WebGpu.g.cs, from
// webgpu.yml) leaves to code (WGPUBool, WGPUStringView helpers) and the subset of wgpu-native's own extension header
// (include/webgpu/wgpu.h, not covered by webgpu.yml) that the engine uses. Struct layouts checked against clang
// (sizeof/offsetof) for v29.0.1.1. Add more from wgpu.h here when needed.

/// <summary><c>WGPUBool</c>: a 32-bit C boolean.</summary>
public readonly struct WGPUBool
{
    public readonly uint Value;
    public WGPUBool(bool b) => Value = b ? 1u : 0u;
    public static implicit operator bool(WGPUBool b) => b.Value != 0;
    public static implicit operator WGPUBool(bool b) => new(b);
    public override string ToString() => (Value != 0).ToString();
}

public unsafe partial struct WGPUStringView
{
    /// <summary>The null string view ({NULL, WGPU_STRLEN}): "no value" (default label, default entry point).</summary>
    public static WGPUStringView Null => new() { Data = null, Length = nuint.MaxValue };

    public WGPUStringView(byte* data, int length)
    {
        Data = data;
        Length = (nuint)length;
    }

    /// <summary>Decode (null for the null view; WGPU_STRLEN = null-terminated).</summary>
    public override string ToString() => Read() ?? "";

    public string? Read()
    {
        if (Data == null)
            return Length == 0 ? "" : null;
        if (Length == nuint.MaxValue)
            return Marshal.PtrToStringUTF8((nint)Data);
        return Encoding.UTF8.GetString(Data, (int)Length);
    }
}

/// <summary>UTF-8 copies of managed strings for descriptors, freed together (labels, entry points, WGSL source).
/// A class on purpose: a <c>using</c> struct local is read-only, so its mutating calls would run on copies.</summary>
internal sealed unsafe class Utf8Scratch : IDisposable
{
    private List<nint>? _ptrs;

    public WGPUStringView View(string? s)
    {
        if (s == null)
            return WGPUStringView.Null;
        int n = Encoding.UTF8.GetByteCount(s);
        var p = (byte*)NativeMemory.Alloc((nuint)n + 1);
        fixed (char* c = s)
            Encoding.UTF8.GetBytes(c, s.Length, p, n);
        p[n] = 0;
        (_ptrs ??= new()).Add((nint)p);
        return new WGPUStringView(p, n);
    }

    public void Dispose()
    {
        if (_ptrs == null)
            return;
        foreach (var p in _ptrs)
            NativeMemory.Free((void*)p);
        _ptrs = null;
    }

    /// <summary>A label for a per-frame object (encoder, pass, bundle): only with the debug library, where messages
    /// name objects; otherwise the null view and no allocation. Dispose <paramref name="scratch"/> after the call.</summary>
    public static WGPUStringView Transient(bool enabled, string? label, ref Utf8Scratch? scratch)
    {
        if (!enabled || label == null)
            return WGPUStringView.Null;
        scratch ??= new Utf8Scratch();
        return scratch.View(label);
    }
}

// ── wgpu.h: enums ─────────────────────────────────────────────────────────────────────────────────────────────────────

/// <summary><c>WGPUNativeSType</c>: chained-struct tags of wgpu.h's extension structs.</summary>
public static class WGPUNativeSType
{
    public const WGPUSType DeviceExtras = (WGPUSType)0x00030001;
    public const WGPUSType NativeLimits = (WGPUSType)0x00030002;
    public const WGPUSType ShaderSourceGLSL = (WGPUSType)0x00030003;
    public const WGPUSType InstanceExtras = (WGPUSType)0x00030004;
    public const WGPUSType BindGroupEntryExtras = (WGPUSType)0x00030005;
    public const WGPUSType BindGroupLayoutEntryExtras = (WGPUSType)0x00030006;
    public const WGPUSType QuerySetDescriptorExtras = (WGPUSType)0x00030007;
    public const WGPUSType SurfaceConfigurationExtras = (WGPUSType)0x00030008;
    public const WGPUSType SurfaceSourceSwapChainPanel = (WGPUSType)0x00030009;
    public const WGPUSType PrimitiveStateExtras = (WGPUSType)0x0003000A;
    public const WGPUSType SamplerDescriptorExtras = (WGPUSType)0x0003000B;
}

/// <summary><c>WGPUNativeSurfaceGetCurrentTextureStatus</c>.</summary>
public static class WGPUNativeSurfaceStatus
{
    public const WGPUSurfaceGetCurrentTextureStatus Occluded = (WGPUSurfaceGetCurrentTextureStatus)0x00030001;
}

/// <summary>[wave 3] <c>WGPUShaderRuntimeChecks</c> (wgpu.h): naga's runtime checks for <c>wgpuDeviceCreateShaderModuleTrusted</c>.</summary>
public static class WGPUShaderRuntimeChecks
{
    public const ulong None = 0, BoundsChecks = 1, ForceLoopBounding = 2;
}

/// <summary><c>WGPUNativeFeature</c>: wgpu-only features, passed as <see cref="WGPUFeatureName"/> (cast).</summary>
public enum WGPUNativeFeature
{
    Immediates = 0x00030001,
    TextureAdapterSpecificFormatFeatures = 0x00030002,
    MultiDrawIndirectCount = 0x00030004,
    VertexWritableStorage = 0x00030005,
    TextureBindingArray = 0x00030006,
    SampledTextureAndStorageBufferArrayNonUniformIndexing = 0x00030007,
    PipelineStatisticsQuery = 0x00030008,
    StorageResourceBindingArray = 0x00030009,
    PartiallyBoundBindingArray = 0x0003000A,
    TextureFormat16bitNorm = 0x0003000B,
    TextureCompressionAstcHdr = 0x0003000C,
    MappablePrimaryBuffers = 0x0003000E,
    BufferBindingArray = 0x0003000F,
    StorageTextureArrayNonUniformIndexing = 0x00030010,
    AddressModeClampToZero = 0x00030011,
    AddressModeClampToBorder = 0x00030012,
    PolygonModeLine = 0x00030013,
    PolygonModePoint = 0x00030014,
    ConservativeRasterization = 0x00030015,
    ClearTexture = 0x00030016,
    Multiview = 0x00030018,
    VertexAttribute64bit = 0x00030019,
    ShaderF64 = 0x0003001D,
    ShaderI16 = 0x0003001E,
    ShaderEarlyDepthTest = 0x00030020,
    Subgroup = 0x00030021,
    SubgroupVertex = 0x00030022,
    SubgroupBarrier = 0x00030023,
    TimestampQueryInsideEncoders = 0x00030024,
    TimestampQueryInsidePasses = 0x00030025,
    ShaderInt64 = 0x00030026,
    ShaderFloat32Atomic = 0x00030027,
    TextureAtomic = 0x00030028,
    PipelineCache = 0x0003002B,
    ShaderBarycentrics = 0x00030037,
    MultisampleArray = 0x0003003A,
    ShaderDrawIndex = 0x0003003D,
}

public enum WGPULogLevel
{
    Off = 0, Error = 1, Warn = 2, Info = 3, Debug = 4, Trace = 5
}

[Flags]
public enum WGPUInstanceBackend : ulong
{
    All = 0, Vulkan = 1 << 0, GL = 1 << 1, Metal = 1 << 2, DX12 = 1 << 3, BrowserWebGPU = 1 << 5
}

[Flags]
public enum WGPUInstanceFlag : ulong
{
    Empty = 0, Debug = 1 << 0, Validation = 1 << 1, DiscardHalLabels = 1 << 2, AllowUnderlyingNoncompliantAdapter = 1 << 3,
    GPUBasedValidation = 1 << 4, ValidationIndirectCall = 1 << 5, AutomaticTimestampNormalization = 1 << 6,
    /// <summary>wgpu's own default (debug + validation in debug builds of wgpu, none in release).</summary>
    Default = 1 << 24, Debugging = 1 << 25, AdvancedDebugging = 1 << 26,
    /// <summary>Let WGPU_DEBUG / WGPU_VALIDATION / ... environment variables override.</summary>
    WithEnv = 1 << 27,
}

/// <summary><c>WGPUNativeAddressMode</c>: ClampToBorder (needs <see cref="WGPUNativeFeature.AddressModeClampToBorder"/>).</summary>
public static class WGPUNativeAddressMode
{
    public const WGPUAddressMode ClampToBorder = (WGPUAddressMode)0x00000004;
}

public enum WGPUSamplerBorderColor
{
    Undefined = 0, TransparentBlack = 1, OpaqueBlack = 2, OpaqueWhite = 3, Zero = 4
}

// ── wgpu.h: structs ───────────────────────────────────────────────────────────────────────────────────────────────────

/// <summary><c>WGPUNativeDisplayHandle</c> (type + a 16-byte union).</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct WGPUNativeDisplayHandle
{
    public int Type;
    public void* Data0;
    public int Data1;
}

/// <summary><c>WGPUInstanceExtras</c> (chained to WGPUInstanceDescriptor; 112 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct WGPUInstanceExtras
{
    public WGPUChainedStruct Chain;
    public WGPUInstanceBackend Backends;
    public WGPUInstanceFlag Flags;
    public int Dx12ShaderCompiler;
    public int Gles3MinorVersion;
    public int GlFenceBehaviour;
    public WGPUStringView DxcPath;
    public int DxcMaxShaderModel;
    public int Dx12PresentationSystem;
    public byte* BudgetForDeviceCreation;
    public byte* BudgetForDeviceLoss;
    public WGPUNativeDisplayHandle DisplayHandle;
}

/// <summary><c>WGPUSurfaceConfigurationExtras</c>: frames the presentation engine may queue (wgpu default 2).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct WGPUSurfaceConfigurationExtras
{
    public WGPUChainedStruct Chain;
    public uint DesiredMaximumFrameLatency;
}

/// <summary>[wave 3] <c>WGPUPrimitiveStateExtras</c> (chained to WGPUPrimitiveState): polygon mode (0 fill, 1 line, 2 point;
/// line needs the PolygonModeLine native feature) and conservative rasterisation. 24 bytes.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct WGPUPrimitiveStateExtras
{
    public WGPUChainedStruct Chain;
    public int PolygonMode;
    public WGPUBool Conservative;
}

/// <summary><c>WGPUSamplerDescriptorExtras</c>: the border colour of ClampToBorder samplers.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct WGPUSamplerDescriptorExtras
{
    public WGPUChainedStruct Chain;
    public WGPUSamplerBorderColor SamplerBorderColor;
}

[StructLayout(LayoutKind.Sequential)]
public struct WGPUShaderDefine
{
    public WGPUStringView Name;
    public WGPUStringView Value;
}

/// <summary><c>WGPUShaderSourceGLSL</c>: GLSL 450 through naga's GLSL front end (chained to WGPUShaderModuleDescriptor).</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct WGPUShaderSourceGLSL
{
    public WGPUChainedStruct Chain;
    public WGPUShaderStage Stage;
    public WGPUStringView Code;
    public uint DefineCount;
    public WGPUShaderDefine* Defines;
}

// ── wgpu.h: functions ─────────────────────────────────────────────────────────────────────────────────────────────────

public static unsafe partial class Wgpu
{
    /// <summary><c>wgpuQueueSubmitForIndex</c>: submit and return the submission index (for <see cref="DevicePoll"/>).</summary>
    public static delegate* unmanaged[Cdecl]<WGPUQueue, nuint, WGPUCommandBuffer*, ulong> QueueSubmitForIndex;
    public static delegate* unmanaged[Cdecl]<WGPUQueue, float> QueueGetTimestampPeriod;
    /// <summary><c>wgpuDevicePoll(device, wait, submissionIndex*)</c>: run callbacks, free finished resources; with wait,
    /// block until the given submission (or everything, null) completed. Returns true when the queue is empty.</summary>
    public static delegate* unmanaged[Cdecl]<WGPUDevice, WGPUBool, ulong*, WGPUBool> DevicePoll;
    public static delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<WGPULogLevel, WGPUStringView, void*, void>, void*, void> SetLogCallback;
    public static delegate* unmanaged[Cdecl]<WGPULogLevel, void> SetLogLevel;
    public static delegate* unmanaged[Cdecl]<uint> GetVersion;
    public static delegate* unmanaged[Cdecl]<WGPURenderPassEncoder, WGPUBuffer, ulong, uint, void> RenderPassEncoderMultiDrawIndirect;
    public static delegate* unmanaged[Cdecl]<WGPURenderPassEncoder, WGPUBuffer, ulong, uint, void> RenderPassEncoderMultiDrawIndexedIndirect;
    public static delegate* unmanaged[Cdecl]<WGPURenderPassEncoder, WGPUBuffer, ulong, WGPUBuffer, ulong, uint, void> RenderPassEncoderMultiDrawIndirectCount;
    public static delegate* unmanaged[Cdecl]<WGPURenderPassEncoder, WGPUBuffer, ulong, WGPUBuffer, ulong, uint, void> RenderPassEncoderMultiDrawIndexedIndirectCount;
    public static delegate* unmanaged[Cdecl]<WGPUComputePassEncoder, WGPUQuerySet, uint, void> ComputePassEncoderWriteTimestamp;
    public static delegate* unmanaged[Cdecl]<WGPURenderPassEncoder, WGPUQuerySet, uint, void> RenderPassEncoderWriteTimestamp;
    public static delegate* unmanaged[Cdecl]<WGPUDevice, WGPUBool> DeviceStartGraphicsDebuggerCapture;
    public static delegate* unmanaged[Cdecl]<WGPUDevice, void> DeviceStopGraphicsDebuggerCapture;
    /// <summary>[wave 3] <c>wgpuDeviceCreateShaderModuleTrusted(device, descriptor, runtimeChecks)</c>: a module with chosen naga
    /// runtime checks (<see cref="WGPUShaderRuntimeChecks"/>; the plain call = BoundsChecks | ForceLoopBounding).</summary>
    public static delegate* unmanaged[Cdecl]<WGPUDevice, WGPUShaderModuleDescriptor*, ulong, WGPUShaderModule> DeviceCreateShaderModuleTrusted;
    /// <summary>[wave 4] wgpu.h's Metal accessors (borrowed <c>id&lt;MTLDevice&gt;</c> / <c>id&lt;MTLCommandQueue&gt;</c> /
    /// <c>id&lt;MTLTexture&gt;</c>; null when the backend is not Metal). Optional: null pointers when the library lacks them
    /// (they are not counted as missing). Used by the hosted IOSurface present (<see cref="BdvEngine.Rhi.WebGpu.WgpuSharedSurface"/>).</summary>
    public static delegate* unmanaged[Cdecl]<WGPUDevice, void*> DeviceGetNativeMetalDevice;
    public static delegate* unmanaged[Cdecl]<WGPUQueue, void*> QueueGetNativeMetalCommandQueue;
    public static delegate* unmanaged[Cdecl]<WGPUTexture, void*> TextureGetNativeMetalTexture;

    /// <summary>Resolve the wgpu.h entry points above; returns the names the library does not export.</summary>
    public static List<string> LoadNative(Func<string, nint> getExport)
    {
        var missing = new List<string>();
        nint P(string n)
        {
            var p = getExport(n);
            if (p == 0)
                missing.Add(n);
            return p;
        }
        QueueSubmitForIndex = (delegate* unmanaged[Cdecl]<WGPUQueue, nuint, WGPUCommandBuffer*, ulong>)P("wgpuQueueSubmitForIndex");
        QueueGetTimestampPeriod = (delegate* unmanaged[Cdecl]<WGPUQueue, float>)P("wgpuQueueGetTimestampPeriod");
        DevicePoll = (delegate* unmanaged[Cdecl]<WGPUDevice, WGPUBool, ulong*, WGPUBool>)P("wgpuDevicePoll");
        SetLogCallback = (delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<WGPULogLevel, WGPUStringView, void*, void>, void*, void>)P("wgpuSetLogCallback");
        SetLogLevel = (delegate* unmanaged[Cdecl]<WGPULogLevel, void>)P("wgpuSetLogLevel");
        GetVersion = (delegate* unmanaged[Cdecl]<uint>)P("wgpuGetVersion");
        DeviceCreateShaderModuleTrusted = (delegate* unmanaged[Cdecl]<WGPUDevice, WGPUShaderModuleDescriptor*, ulong, WGPUShaderModule>)P("wgpuDeviceCreateShaderModuleTrusted");
        RenderPassEncoderMultiDrawIndirect = (delegate* unmanaged[Cdecl]<WGPURenderPassEncoder, WGPUBuffer, ulong, uint, void>)P("wgpuRenderPassEncoderMultiDrawIndirect");
        RenderPassEncoderMultiDrawIndexedIndirect = (delegate* unmanaged[Cdecl]<WGPURenderPassEncoder, WGPUBuffer, ulong, uint, void>)P("wgpuRenderPassEncoderMultiDrawIndexedIndirect");
        RenderPassEncoderMultiDrawIndirectCount = (delegate* unmanaged[Cdecl]<WGPURenderPassEncoder, WGPUBuffer, ulong, WGPUBuffer, ulong, uint, void>)P("wgpuRenderPassEncoderMultiDrawIndirectCount");
        RenderPassEncoderMultiDrawIndexedIndirectCount = (delegate* unmanaged[Cdecl]<WGPURenderPassEncoder, WGPUBuffer, ulong, WGPUBuffer, ulong, uint, void>)P("wgpuRenderPassEncoderMultiDrawIndexedIndirectCount");
        ComputePassEncoderWriteTimestamp = (delegate* unmanaged[Cdecl]<WGPUComputePassEncoder, WGPUQuerySet, uint, void>)P("wgpuComputePassEncoderWriteTimestamp");
        RenderPassEncoderWriteTimestamp = (delegate* unmanaged[Cdecl]<WGPURenderPassEncoder, WGPUQuerySet, uint, void>)P("wgpuRenderPassEncoderWriteTimestamp");
        DeviceStartGraphicsDebuggerCapture = (delegate* unmanaged[Cdecl]<WGPUDevice, WGPUBool>)P("wgpuDeviceStartGraphicsDebuggerCapture");
        DeviceStopGraphicsDebuggerCapture = (delegate* unmanaged[Cdecl]<WGPUDevice, void>)P("wgpuDeviceStopGraphicsDebuggerCapture");
        DeviceGetNativeMetalDevice = (delegate* unmanaged[Cdecl]<WGPUDevice, void*>)getExport("wgpuDeviceGetNativeMetalDevice");                 // optional
        QueueGetNativeMetalCommandQueue = (delegate* unmanaged[Cdecl]<WGPUQueue, void*>)getExport("wgpuQueueGetNativeMetalCommandQueue");     // optional
        TextureGetNativeMetalTexture = (delegate* unmanaged[Cdecl]<WGPUTexture, void*>)getExport("wgpuTextureGetNativeMetalTexture");         // optional
        return missing;
    }

    /// <summary>"29.0.1.1" from <see cref="GetVersion"/> (0xMMmmppqq).</summary>
    public static string VersionString(uint v) => $"{(v >> 24) & 0xFF}.{(v >> 16) & 0xFF}.{(v >> 8) & 0xFF}.{v & 0xFF}";
}
