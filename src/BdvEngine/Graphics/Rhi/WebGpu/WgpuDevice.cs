using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Silk.NET.Windowing;
using BdvEngine.Rhi.WebGpu.Native;

namespace BdvEngine.Rhi.WebGpu;

/// <summary>[webgpu] The WebGPU backend: wgpu-native v29 (Metal on macOS) through the engine's own bindings
/// (<see cref="Wgpu"/>, generated from webgpu.yml; library chosen by <see cref="WgpuLibrary"/>). Created headless
/// (<see cref="CreateHeadless"/>: offscreen targets + readback) or for a window (<see cref="Create"/>: plus a
/// <see cref="GpuSurface"/>). All calls go straight to wgpu; recording objects (encoders, passes, bundles) are thin
/// wrappers over the native encoders and may live on worker threads (one encoder per thread). Asynchronous WebGPU
/// operations (adapter/device requests, buffer mapping, error scopes) are waited for synchronously.</summary>
public sealed unsafe class WgpuDevice : GpuDevice
{
    internal WGPUInstance Instance;
    internal WGPUAdapter Adapter;
    internal WGPUDevice Device;
    internal WGPUQueue Queue;
    private readonly GpuCapabilities _caps = new();
    private GCHandle _self;
    private readonly Queue<ulong> _inFlight = new();
    private ulong _lastSubmission;
    /// <summary>[wave 4] The index of the last queue submission (for <see cref="WaitForSubmission"/>).</summary>
    internal ulong LastSubmission
    {
        get
        {
            lock (_queueLock)
                return _lastSubmission;
        }
    }
    /// <summary>[wave 4] Block until submission <paramref name="index"/> has finished on the GPU (returns at once when it has).</summary>
    internal void WaitForSubmission(ulong index)
    {
        if (index != 0)
            Wgpu.DevicePoll(Device, true, &index);
    }
    private readonly object _queueLock = new();
    /// <summary>Labels cost a UTF-8 copy per object; per-frame objects (encoders, passes) only get them with the debug library.</summary>
    internal readonly bool LabelTransient;

    public override GraphicsBackend Backend => GraphicsBackend.WebGpu;
    public override GpuCapabilities Caps => _caps;
    /// <summary>Print validation errors as they happen (default on). Gates count them through ErrorCount instead.</summary>
    public bool LogErrors { get; set; } = true;
    /// <summary>The window surface, when created with one.</summary>
    public WgpuSurface? Surface
    {
        get; private set;
    }
    /// <summary>The adapter's features this device enabled (webgpu.h + wgpu-native ones), for probes and docs.</summary>
    public IReadOnlyList<string> EnabledFeatures { get; private set; } = Array.Empty<string>();
    /// <summary>The device's limits (= the adapter's: everything it offers is requested).</summary>
    public WGPULimits Limits
    {
        get; private set;
    }

    /// <summary>WGSL helper for hand-written vertex shaders: GL clip space → the backend's GL-in-memory convention
    /// (flip y, z from [-w, w] to [0, w]). <c>out.pos = bdv_clip(proj * view * world);</c></summary>
    public const string WgslClip = "fn bdv_clip(p: vec4<f32>) -> vec4<f32> { return vec4<f32>(p.x, -p.y, (p.z + p.w) * 0.5, p.w); }\n";

    private static int _debugNoticePrinted;

    private WgpuDevice()
    {
        WgpuLibrary.EnsureLoaded();
        LabelTransient = WgpuLibrary.IsDebug;
    }

    public static WgpuDevice CreateHeadless(bool highPerformance = true) => CreateCore(null, highPerformance, null);

    /// <summary>A device plus a surface for <paramref name="window"/> (created with <c>GraphicsAPI.None</c>).</summary>
    public static WgpuDevice Create(IWindow window, bool highPerformance = true) => CreateCore(window, highPerformance, null);

    /// <summary>[wave 4] The engine's start-up device (<see cref="WebGpuProbe"/>): headless, created in stages that each
    /// fail with a <see cref="WebGpuUnavailableException"/> naming the stage (adapter, limits, device, surface), honouring
    /// <c>BDV_WEBGPU_FORCE_FAIL</c>. With <paramref name="probeSurface"/> (macOS) it also creates and configures a surface
    /// on a detached CAMetalLayer, so a window's surface is known to work before the window exists. Everything created
    /// is released on failure. A window surface is added later with <see cref="AttachSurface"/>.</summary>
    internal static WgpuDevice CreateProbed(bool probeSurface, bool highPerformance = true)
        => CreateCore(null, highPerformance, new ProbeOptions(probeSurface, WebGpuProbe.ForcedFailure));

    internal sealed record ProbeOptions(bool Surface, string? Force);

    private static WgpuDevice CreateCore(IWindow? window, bool highPerformance, ProbeOptions? probe)
    {
        var d = new WgpuDevice();
        WGPUSurface surface = default;
        try
        {
            return d.Init(window, highPerformance, probe, ref surface);
        }
        catch
        {
            // [wave 4] release whatever was created (a failed start must not leave a device / instance behind)
            if (!surface.IsNull && d.Surface == null)
            {
                try
                {
                    Wgpu.SurfaceRelease(surface);
                }
                catch { }
            }
            try
            {
                d.Dispose();
            }
            catch { }
            throw;
        }
    }

    private static WebGpuUnavailableException Fail(string stage, string reason) => new(stage, reason);

    private WgpuDevice Init(IWindow? window, bool highPerformance, ProbeOptions? probe, ref WGPUSurface surface)
    {
        var d = this;
        d._self = GCHandle.Alloc(d);
        if (WgpuLibrary.IsDebug && Interlocked.Exchange(ref _debugNoticePrinted, 1) == 0)
            // "[webgpu]", not "[wgpu]": tools count "[wgpu]" lines as wgpu errors (check_backends)
            Console.WriteLine("[webgpu] wgpu-native DEBUG build (validation, readable errors; unoptimised: ~10-65x the per-draw CPU). Measure with -c Release or BDV_WGPU_DEBUG=0.");
        var idesc = new WGPUInstanceDescriptor();
        d.Instance = Wgpu.CreateInstance(&idesc);
        if (d.Instance.IsNull)
            throw Fail("instance", "wgpu: CreateInstance failed");

        nint metalWindow = 0, metalLayer = 0;
        if (window != null)
        {
            surface = WgpuSurface.CreateNative(d.Instance, window, out metalWindow, out metalLayer);
            if (surface.IsNull)
                throw Fail("surface", "wgpu: could not create a surface for the window");
        }

        // adapter
        var opts = new WGPURequestAdapterOptions
        {
            FeatureLevel = WGPUFeatureLevel.Core,
            PowerPreference = highPerformance ? WGPUPowerPreference.HighPerformance : WGPUPowerPreference.LowPower,
            CompatibleSurface = surface,
        };
        var slot = AsyncSlot.Alloc();
        var acb = new WGPURequestAdapterCallbackInfo { Mode = WGPUCallbackMode.AllowSpontaneous, Callback = &OnAdapter, Userdata1 = slot };
        Wgpu.InstanceRequestAdapter(d.Instance, &opts, acb);
        d.Wait(slot, "adapter request");
        d.Adapter = new WGPUAdapter(slot->Handle);
        bool ok = slot->Status == (int)WGPURequestAdapterStatus.Success;
        AsyncSlot.Free(slot);
        if (!ok || d.Adapter.IsNull)
            throw Fail("adapter", "wgpu: no adapter" + (LastRequestMessage is { Length: > 0 } am ? $" ({am})" : ""));
        if (probe?.Force == "adapter")
            throw Fail("adapter", "forced (BDV_WEBGPU_FORCE_FAIL=adapter)");

        WGPUAdapterInfo info = default;
        Wgpu.AdapterGetInfo(d.Adapter, &info);
        d._caps.Adapter = info.Device.Read() is { Length: > 0 } dn ? dn : info.Description.Read() ?? "?";
        d._caps.Backend = $"WebGPU (wgpu-native {WgpuLibrary.Version}{(WgpuLibrary.IsDebug ? " debug" : "")}, {info.BackendType})";
        Wgpu.AdapterInfoFreeMembers(info);

        // features: everything the RHI can use that the adapter offers
        var want = new List<WGPUFeatureName>();
        var names = new List<string>();
        void Want(WGPUFeatureName f, string name)
        {
            if (Wgpu.AdapterHasFeature(d.Adapter, f))
            {
                want.Add(f);
                names.Add(name);
            }
        }
        Want(WGPUFeatureName.IndirectFirstInstance, "IndirectFirstInstance");
        Want(WGPUFeatureName.Float32Filterable, "Float32Filterable");
        Want(WGPUFeatureName.RG11B10UfloatRenderable, "RG11B10UfloatRenderable");
        Want(WGPUFeatureName.Depth32FloatStencil8, "Depth32FloatStencil8");
        Want(WGPUFeatureName.TimestampQuery, "TimestampQuery");
        Want(WGPUFeatureName.ClipDistances, "ClipDistances");
        Want((WGPUFeatureName)WGPUNativeFeature.VertexWritableStorage, "VertexWritableStorage");
        Want((WGPUFeatureName)WGPUNativeFeature.MultiDrawIndirectCount, "MultiDrawIndirectCount");
        Want((WGPUFeatureName)WGPUNativeFeature.Immediates, "Immediates");
        Want((WGPUFeatureName)WGPUNativeFeature.AddressModeClampToBorder, "AddressModeClampToBorder");
        Want((WGPUFeatureName)WGPUNativeFeature.PolygonModeLine, "PolygonModeLine");   // [wave 3] wireframe pipelines
        // the adapter's own sample counts (Metal: 2× besides WebGPU's guaranteed 4×) — three's `samples: 2` targets (MALLEUS at
        // 'medium', as Chrome renders them) instead of 4×, half the multisampled bandwidth
        Want((WGPUFeatureName)WGPUNativeFeature.TextureAdapterSpecificFormatFeatures, "TextureAdapterSpecificFormatFeatures");
        d.EnabledFeatures = names;

        WGPULimits sup = default;
        if (Wgpu.AdapterGetLimits(d.Adapter, &sup) != WGPUStatus.Success)
            throw Fail("limits", "wgpu: the adapter's limits could not be read");
        var required = sup;
        required.NextInChain = null;
        d.Limits = sup;
        // [wave 4] what the engine relies on (WebGPU core defaults): an adapter below them can't run the engine's frame
        if (probe != null && (WebGpuProbe.MissingLimits(sup) is { } lack))
            throw Fail("limits", lack);
        if (probe?.Force == "limits")
            throw Fail("limits", "forced (BDV_WEBGPU_FORCE_FAIL=limits)");

        var featArr = want.ToArray();
        slot = AsyncSlot.Alloc();
        using (var s = new Utf8Scratch())
            fixed (WGPUFeatureName* fp = featArr)
            {
                var dd = new WGPUDeviceDescriptor
                {
                    Label = s.View("bdv"),
                    RequiredFeatureCount = (nuint)featArr.Length,
                    RequiredFeatures = fp,
                    RequiredLimits = &required,
                    DefaultQueue = new WGPUQueueDescriptor { Label = WGPUStringView.Null },
                    DeviceLostCallbackInfo = new WGPUDeviceLostCallbackInfo { Mode = WGPUCallbackMode.AllowSpontaneous, Callback = &OnDeviceLost },
                    UncapturedErrorCallbackInfo = new WGPUUncapturedErrorCallbackInfo { Callback = &OnUncapturedError, Userdata1 = (void*)GCHandle.ToIntPtr(d._self) },
                };
                var dcb = new WGPURequestDeviceCallbackInfo { Mode = WGPUCallbackMode.AllowSpontaneous, Callback = &OnDevice, Userdata1 = slot };
                Wgpu.AdapterRequestDevice(d.Adapter, &dd, dcb);
                d.Wait(slot, "device request");
            }
        d.Device = new WGPUDevice(slot->Handle);
        ok = slot->Status == (int)WGPURequestDeviceStatus.Success;
        AsyncSlot.Free(slot);
        if (!ok || d.Device.IsNull)
            throw Fail("device", "wgpu: device request failed" + (LastRequestMessage is { Length: > 0 } dm ? $" ({dm})" : ""));
        d.Queue = Wgpu.DeviceGetQueue(d.Device);
        if (probe?.Force == "device")
            throw Fail("device", "forced (BDV_WEBGPU_FORCE_FAIL=device)");

        var l = sup;
        d._caps.Compute = true;
        d._caps.IndirectFirstInstance = want.Contains(WGPUFeatureName.IndirectFirstInstance);
        d._caps.MultiDrawIndirect = Wgpu.RenderPassEncoderMultiDrawIndexedIndirect != null;   // wgpu ≥ 25: always available (looped by wgpu-hal where the API has none)
        d._caps.FirstInstance = true;
        d._caps.Float32Filterable = want.Contains(WGPUFeatureName.Float32Filterable);
        d._caps.ParallelEncoding = true;
        d._caps.TimestampQuery = want.Contains(WGPUFeatureName.TimestampQuery);                       // [wave 3]
        d._caps.PolygonModeLine = want.Contains((WGPUFeatureName)WGPUNativeFeature.PolygonModeLine);   // [wave 3]
        d._caps.MinUniformBufferOffsetAlignment = (int)l.MinUniformBufferOffsetAlignment;
        d._caps.MinStorageBufferOffsetAlignment = (int)l.MinStorageBufferOffsetAlignment;
        d._caps.MaxUniformBufferBindingSize = (long)Math.Min(l.MaxUniformBufferBindingSize, int.MaxValue);
        d._caps.MaxVertexBuffers = (int)Math.Min(l.MaxVertexBuffers, 32u);
        if (names.Contains("TextureAdapterSpecificFormatFeatures") && info.BackendType == WGPUBackendType.Metal
            && Environment.GetEnvironmentVariable("BDV_WEBGPU_MSAA2") != "0")
            d._caps.MultisampleCounts = new[] { 2, 4 };
        if (names.Contains("TextureAdapterSpecificFormatFeatures") && d.ProbeSampleCount(8))
            d._caps.MultisampleCounts = d._caps.MultisampleCounts.Append(8).ToArray();   // [pipeline] 8× where the adapter renders it
        d._caps.MaxTextureSize = (int)l.MaxTextureDimension2D;
        d._caps.MaxColorAttachments = (int)l.MaxColorAttachments;
        // [integration] the adapter's per-stage texture / sampler limits (requested in full above: `required = sup`)
        d._caps.MaxSampledTexturesPerStage = (int)Math.Min(l.MaxSampledTexturesPerShaderStage, 1024u);
        d._caps.MaxSamplersPerStage = (int)Math.Min(l.MaxSamplersPerShaderStage, 1024u);
        d._caps.MaxBindGroups = (int)l.MaxBindGroups;

        if (!surface.IsNull)
            d.Surface = new WgpuSurface(d, surface) { MetalWindow = metalWindow, MetalLayer = metalLayer };
        if (probe is { Surface: true })
            d.ProbeDetachedSurface(probe.Force);
        return d;
    }

    /// <summary>[wave 4] Add the window's surface to a device made by <see cref="CreateProbed"/> (main thread; the window is
    /// created with <c>GraphicsAPI.None</c>). Throws <see cref="WebGpuUnavailableException"/> (stage "surface") when the
    /// window has no usable surface; nothing is left attached then.</summary>
    internal void AttachSurface(IWindow window)
    {
        if (Surface != null)
            throw new InvalidOperationException("wgpu: the device already has a surface");
        if (WebGpuProbe.ForcedFailure == "window")
            throw Fail("surface", "forced (BDV_WEBGPU_FORCE_FAIL=window)");
        WGPUSurface s = default;
        try
        {
            s = WgpuSurface.CreateNative(Instance, window, out var metalWindow, out var metalLayer);
            if (s.IsNull)
                throw Fail("surface", "wgpu: could not create a surface for the window");
            WGPUSurfaceCapabilities caps = default;
            var st = Wgpu.SurfaceGetCapabilities(s, Adapter, &caps);
            bool usable = st == WGPUStatus.Success && caps.FormatCount > 0 && (caps.Usages & WGPUTextureUsage.RenderAttachment) != 0;
            if (st == WGPUStatus.Success)
                Wgpu.SurfaceCapabilitiesFreeMembers(caps);
            if (!usable)
                throw Fail("surface", "wgpu: the window's surface offers no renderable format");
            Surface = new WgpuSurface(this, s) { MetalWindow = metalWindow, MetalLayer = metalLayer };
        }
        catch
        {
            if (!s.IsNull && Surface == null)
            {
                try
                {
                    Wgpu.SurfaceRelease(s);
                }
                catch { }
            }
            throw;
        }
    }

    /// <summary>[wave 4] macOS start-up probe: a surface on a detached CAMetalLayer, its capabilities, and a 16×16 configure
    /// with values the capabilities list (wgpu-native treats a bad configure as fatal: a panic, so nothing unlisted is
    /// passed), then everything is released. Proves the device can drive a window surface before any window exists.</summary>
    private void ProbeDetachedSurface(string? force)
    {
        if (!OperatingSystem.IsMacOS())
            return;   // other platforms: no window-less surface (AttachSurface checks the real one)
        nint layer = ObjC.NewMetalLayer();
        if (layer == 0)
            throw Fail("surface", "could not create a CAMetalLayer");
        WGPUSurface s = default;
        bool configured = false;
        try
        {
            var src = new WGPUSurfaceSourceMetalLayer { Chain = new WGPUChainedStruct { SType = WGPUSType.SurfaceSourceMetalLayer }, Layer = (void*)layer };
            var desc = new WGPUSurfaceDescriptor { Label = WGPUStringView.Null, NextInChain = &src.Chain };
            s = Wgpu.InstanceCreateSurface(Instance, &desc);
            if (s.IsNull)
                throw Fail("surface", "wgpu: could not create a Metal surface");
            WGPUSurfaceCapabilities caps = default;
            if (Wgpu.SurfaceGetCapabilities(s, Adapter, &caps) != WGPUStatus.Success)
                throw Fail("surface", "wgpu: no surface capabilities");
            WGPUTextureFormat fmt = default;
            bool fifo = false;
            for (nuint i = 0; i < caps.FormatCount && fmt == default; i++)
                if (caps.Formats[i] is WGPUTextureFormat.BGRA8Unorm or WGPUTextureFormat.RGBA8Unorm or WGPUTextureFormat.BGRA8UnormSrgb or WGPUTextureFormat.RGBA8UnormSrgb)
                    fmt = caps.Formats[i];
            for (nuint i = 0; i < caps.PresentModeCount; i++)
            if (caps.PresentModes[i] == WGPUPresentMode.Fifo)
                fifo = true;
            bool renderable = (caps.Usages & WGPUTextureUsage.RenderAttachment) != 0;
            Wgpu.SurfaceCapabilitiesFreeMembers(caps);
            if (fmt == default)
                throw Fail("surface", "wgpu: the surface offers no 8-bit RGBA / BGRA format");
            if (!fifo || !renderable)
                throw Fail("surface", "wgpu: the surface can't be presented (no FIFO present mode / render usage)");
            if (force == "surface")
                throw Fail("surface", "forced (BDV_WEBGPU_FORCE_FAIL=surface)");
            var cfg = new WGPUSurfaceConfiguration
            {
                Device = Device,
                Format = fmt,
                Usage = WGPUTextureUsage.RenderAttachment,
                AlphaMode = WGPUCompositeAlphaMode.Auto,
                Width = 16,
                Height = 16,
                PresentMode = WGPUPresentMode.Fifo,
            };
            Wgpu.SurfaceConfigure(s, &cfg);
            configured = true;
        }
        finally
        {
            if (!s.IsNull)
            {
                if (configured)
                    Wgpu.SurfaceUnconfigure(s);
                Wgpu.SurfaceRelease(s);
            }
            ObjC.Release(layer);
        }
    }

    // ── async plumbing: callbacks write into a native slot; the caller polls until it is filled ──

    [StructLayout(LayoutKind.Sequential)]
    internal struct AsyncSlot
    {
        public int Done, Status;
        public nint Handle;
        public static AsyncSlot* Alloc() => (AsyncSlot*)NativeMemory.AllocZeroed((nuint)sizeof(AsyncSlot));
        public static void Free(AsyncSlot* s) => NativeMemory.Free(s);
    }

    /// <summary>Drive wgpu until the callback filled <paramref name="s"/> (AllowSpontaneous callbacks usually fire
    /// inside the call already). On timeout the slot is leaked on purpose: a late callback must not write into freed memory.</summary>
    internal void Wait(AsyncSlot* s, string what, int timeoutMs = 20000)
    {
        if (Volatile.Read(ref s->Done) != 0)
            return;
        var sw = Stopwatch.StartNew();
        // [dom-gpu] a blocking readback waits like EndFrame's precise wait: non-blocking polls (callbacks fire in them), spinning
        // for the first 1 ms (the caller is stalled on purpose), then 50 µs naps. wgpu-hal's blocking Metal wait sleeps in 1 ms
        // steps (~10 ms when a busy machine coalesces them), and every ReadPixels paid it: a 1-pixel readback took 1.45 ms
        // against GL's 0.64.
        if (PreciseFrameWait && !Device.IsNull)
        {
            long spin = Stopwatch.Frequency / 1000;
            while (Volatile.Read(ref s->Done) == 0)
            {
                Wgpu.DevicePoll(Device, false, null);
                if (Volatile.Read(ref s->Done) != 0)
                    return;
                if (sw.ElapsedTicks < spin)
                    Thread.SpinWait(32);
                else if (sw.ElapsedMilliseconds > 2000)
                    break;   // the blocking wait below
                else
                    usleep(50);
            }
        }
        while (Volatile.Read(ref s->Done) == 0)
        {
            if (!Device.IsNull)
                Wgpu.DevicePoll(Device, true, null);
            if (Volatile.Read(ref s->Done) != 0)
                break;
            Wgpu.InstanceProcessEvents(Instance);
            if (sw.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException($"wgpu: {what} did not complete in {timeoutMs} ms");
            if (Volatile.Read(ref s->Done) == 0)
                Thread.Yield();
        }
    }

    /// <summary>[wave 4] wgpu's message for the last failed adapter / device request (start-up failures quote it).</summary>
    internal static string? LastRequestMessage;

    private static void RequestFailed(string message)
    {
        try
        {
            LastRequestMessage = message;
            // an automatic start (WebGpuProbe.Quiet) reports it in its one "[webgpu] unavailable" line instead
            if (!WebGpuProbe.Quiet)
                Console.Error.WriteLine($"[wgpu] {message}");
        }
        catch { /* never throw into native code */ }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnAdapter(WGPURequestAdapterStatus st, WGPUAdapter a, WGPUStringView msg, void* ud1, void* ud2)
    {
        var s = (AsyncSlot*)ud1;
        s->Handle = a.Handle;
        s->Status = (int)st;
        if (st != WGPURequestAdapterStatus.Success)
            RequestFailed($"adapter: {st} {msg.Read()}");
        Volatile.Write(ref s->Done, 1);
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnDevice(WGPURequestDeviceStatus st, WGPUDevice dev, WGPUStringView msg, void* ud1, void* ud2)
    {
        var s = (AsyncSlot*)ud1;
        s->Handle = dev.Handle;
        s->Status = (int)st;
        if (st != WGPURequestDeviceStatus.Success)
            RequestFailed($"device: {st} {msg.Read()}");
        Volatile.Write(ref s->Done, 1);
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnDeviceLost(WGPUDevice* dev, WGPUDeviceLostReason r, WGPUStringView msg, void* ud1, void* ud2)
    {
        if (r is not (WGPUDeviceLostReason.Destroyed or WGPUDeviceLostReason.CallbackCancelled))
            Console.Error.WriteLine($"[wgpu] device lost: {r} {msg.Read()}");
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnUncapturedError(WGPUDevice* dev, WGPUErrorType t, WGPUStringView msg, void* ud1, void* ud2)
    {
        try
        {
            if (ud1 != null && GCHandle.FromIntPtr((nint)ud1).Target is WgpuDevice d)
                d.ReportError($"{t}: {msg.Read()}");
        }
        catch { /* never throw into native code */ }
    }

    // ── error plumbing ──

    private int _lockedFinishReports;
    /// <summary>[malleus-perf] An encoder was finished with a pass still open on it (a recording bug: the caller submitted
    /// in the middle of someone else's pass). Logged with the stack, the first few times.</summary>
    internal void ReportLockedFinish()
    {
        if (Interlocked.Increment(ref _lockedFinishReports) <= 3)
            Console.Error.WriteLine($"[webgpu] an encoder is finished with a render/compute pass still open (thread {Environment.CurrentManagedThreadId} '{Thread.CurrentThread.Name}'):\n{Environment.StackTrace}");
    }

    internal void ReportError(string message)
    {
        lock (_queueLock)
        {
            ErrorCount++;
            LastError = message;
        }
        if (LogErrors)
            Console.Error.WriteLine($"[wgpu] {message}");
    }

    /// <summary>[pipeline] Can HDR colour (Rgba16Float) and depth (Depth32Float) render targets have <paramref name="samples"/>
    /// samples on this adapter? (Creates and drops two 4×4 textures inside a validation scope.)</summary>
    private bool ProbeSampleCount(int samples)
    {
        try
        {
            foreach (var f in new[] { GpuFormat.Rgba16Float, GpuFormat.Depth32Float, GpuFormat.Bgra8Unorm })
            {
                var desc = TextureDesc.D2(4, 4, f, TextureUsage.RenderTarget, label: "msaa-probe");
                desc.SampleCount = samples;
                Checked("msaa probe", () => CreateTexture(desc)).Dispose();
            }
            return true;
        }
        catch (GpuValidationException e) { lock (_queueLock) ErrorCount = Math.Max(0, ErrorCount - 1); if (Environment.GetEnvironmentVariable("BDV_MSAA_PROBE_LOG") == "1") Console.WriteLine("[webgpu] " + samples + "x MSAA: " + e.Message); return false; }
        catch (Exception) { return false; }
    }

    private sealed class ScopeResult
    {
        public volatile bool Done; public string? Error;
    }

    /// <summary>Run <paramref name="create"/> inside a validation error scope (thread-local in wgpu ≥ 25); throw with
    /// wgpu's message if it failed.</summary>
    internal T Checked<T>(string what, Func<T> create)
    {
        // [malleus-glue] a released device (teardown) is a managed error, never a call into wgpu with a null device: wgpu panics
        // in a function that cannot unwind and the whole process aborts (a background creator outliving its run; REQUESTS #50)
        if (Device.IsNull)
            throw new ObjectDisposedException(nameof(WgpuDevice), $"{what}: the device was released");
        Wgpu.DevicePushErrorScope(Device, WGPUErrorFilter.Validation);
        T r;
        string? error;
        try
        {
            r = create();
        }
        finally { error = PopScope(); }   // popped even when create throws (keeps the scope stack balanced)
        if (error != null)
        {
            lock (_queueLock)
            {
                ErrorCount++;
                LastError = error;
            }
            throw new GpuValidationException($"{what}: {error}");
        }
        return r;
    }

    /// <summary>Pop the current error scope and wait for its result (null = no error).</summary>
    private string? PopScope()
    {
        if (Device.IsNull)
            return "the device was released while the object was being created";   // [malleus-glue] see Checked
        var res = new ScopeResult();
        var h = GCHandle.Alloc(res);
        try
        {
            var cb = new WGPUPopErrorScopeCallbackInfo { Mode = WGPUCallbackMode.AllowSpontaneous, Callback = &OnScopeError, Userdata1 = (void*)GCHandle.ToIntPtr(h) };
            Wgpu.DevicePopErrorScope(Device, cb);
            // normally delivered inside the call; otherwise let wgpu run its callbacks until it is
            for (int i = 0; i < 10000 && !res.Done; i++)
            {
                Wgpu.InstanceProcessEvents(Instance);
                if (!res.Done)
                    Thread.Yield();
            }
        }
        finally
        {
            if (res.Done)
                h.Free();   // a callback that never came keeps its handle (it may still fire)
        }
        return res.Error;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnScopeError(WGPUPopErrorScopeStatus st, WGPUErrorType t, WGPUStringView msg, void* ud1, void* ud2)
    {
        try
        {
            if (GCHandle.FromIntPtr((nint)ud1).Target is not ScopeResult res)
                return;
            if (st == WGPUPopErrorScopeStatus.Success && t != WGPUErrorType.NoError)
                res.Error = $"{t}: {msg.Read()}";
            else if (st != WGPUPopErrorScopeStatus.Success)
                res.Error = $"pop error scope: {st} {msg.Read()}";
            res.Done = true;
        }
        catch { /* never throw into native code */ }
    }

    // ── resources ──

    public override GpuBuffer CreateBuffer(in BufferDesc desc) => Track(new WgpuBuffer(this, desc));
    public override GpuTexture CreateTexture(in TextureDesc desc) => Track(new WgpuTexture(this, desc));
    public override GpuSampler CreateSampler(in SamplerDesc desc) => Track(new WgpuSampler(this, desc));
    public override GpuShaderModule CreateShaderModule(ShaderModuleDesc desc) => Track(new WgpuShaderModule(this, desc));
    public override GpuBindGroupLayout CreateBindGroupLayout(BindGroupLayoutDesc desc) => Track(new WgpuBindGroupLayout(this, desc));
    public override GpuBindGroup CreateBindGroup(BindGroupDesc desc) => Track(new WgpuBindGroup(this, desc));
    public override GpuPipelineLayout CreatePipelineLayout(params GpuBindGroupLayout[] groups) => Track(new WgpuPipelineLayout(this, groups));
    public override GpuRenderPipeline CreateRenderPipeline(RenderPipelineDesc desc) => Track(new WgpuRenderPipeline(this, desc));
    public override GpuComputePipeline CreateComputePipeline(ComputePipelineDesc desc) => Track(new WgpuComputePipeline(this, desc));

    // ── [wave 4] object tracking (hosted runs): a hot reload must free everything the run made ──

    /// <summary>[wave 4] Keep every object this device creates (buffers, textures, views, samplers, shader modules, layouts,
    /// bind groups, pipelines, query sets, render bundles) until <see cref="ReleaseTracked"/>. For hosted runs (tools/Live):
    /// games never dispose most of their GPU objects (a process exit frees them), but a hosted run is torn down and replaced
    /// in the same process on every hot reload. wgpuDeviceDestroy frees buffers and textures, but every pipeline, bind group,
    /// layout, sampler and shader module still alive holds the device (and its Metal state) alive: ~6 MB of GPU memory per
    /// reload (Netherreign). Off by default (no cost for a normal run); set before creating anything.</summary>
    public bool TrackObjects
    {
        get; set;
    }
    private readonly List<GpuObject> _tracked = new();
    private int _trackedSweepAt = 1024;

    internal T Track<T>(T o) where T : GpuObject
    {
        if (!TrackObjects)
            return o;
        lock (_tracked)
        {
            _tracked.Add(o);
            if (_tracked.Count >= _trackedSweepAt)
            {
                // objects the engine disposed itself drop out here (amortised: the list at most doubles between sweeps)
                _tracked.RemoveAll(t => t.IsDisposed);
                _trackedSweepAt = Math.Max(1024, _tracked.Count * 2);
            }
        }
        return o;
    }

    /// <summary>[wave 4] Release every tracked object still alive (newest first); returns how many. See <see cref="TrackObjects"/>.</summary>
    public int ReleaseTracked()
    {
        GpuObject[] all;
        lock (_tracked)
        {
            all = _tracked.ToArray();
            _tracked.Clear();
        }
        int n = 0;
        for (int i = all.Length - 1; i >= 0; i--)
        {
            if (all[i].IsDisposed)
                continue;
            try
            {
                all[i].Dispose();
                n++;
            }
            catch { /* keep releasing the rest */ }
        }
        return n;
    }
    public override GpuCommandEncoder CreateCommandEncoder(string? label = null) => WgpuCommandEncoder.Take(this, label);   // [wyrdmark-ocean] pooled
    public override GpuRenderBundleEncoder CreateRenderBundleEncoder(RenderBundleEncoderDesc desc) => new WgpuRenderBundleEncoder(this, desc);

    /// <summary>Backend-specific: a module from GLSL 450 (Vulkan rules) through naga's own GLSL front end instead of
    /// shaderc + SPIR-V (wgpu.h's WGPUShaderSourceGLSL). Used by the naga probes (webgpu_test --mode naga); the engine's
    /// path stays SPIR-V (glslang accepts the whole corpus, naga's GLSL front end does not).</summary>
    public GpuShaderModule CreateShaderModuleGlsl(ShaderStage stage, string glsl450, string? label = null)
        => Track(new WgpuShaderModule(this, stage, glsl450, label));

    /// <summary>Backend-specific: a pipeline layout with <paramref name="immediateSize"/> bytes of immediates (push
    /// constants: WGSL <c>var&lt;immediate&gt;</c>, set per draw with <see cref="WgpuRenderPass.SetImmediates"/>). Needs
    /// <see cref="SupportsImmediates"/> (wgpu-native's Immediates feature; Metal: yes, up to Limits.MaxImmediateSize).</summary>
    public GpuPipelineLayout CreatePipelineLayout(int immediateSize, params GpuBindGroupLayout[] groups) => Track(new WgpuPipelineLayout(this, groups, immediateSize));

    /// <summary>[wave 3] naga runtime checks for every shader module this device creates (<c>BDV_WGPU_SHADER_CHECKS</c> =
    /// <c>bounds</c> (default) | <c>full</c> (bounds checks + forced loop bounding: wgpu's own default) | <c>none</c>).
    /// Loop bounding adds a counter to every loop, which keeps Metal from unrolling / optimising them: NovaRoma's terrain
    /// pass cost ~2.5 ms more GPU than on GL (frames 5.0 → 2.8 ms with <c>bounds</c>; <c>none</c> measured the same as
    /// <c>bounds</c>). GL has no loop bounding either — these are the shaders GL runs; bounds checks (memory safety) stay.</summary>
    public ulong ShaderRuntimeChecks
    {
        get; set;
    } = (Environment.GetEnvironmentVariable("BDV_WGPU_SHADER_CHECKS") ?? "bounds").Trim().ToLowerInvariant() switch
    {
        "none" or "0" => WGPUShaderRuntimeChecks.None,
        "full" => WGPUShaderRuntimeChecks.BoundsChecks | WGPUShaderRuntimeChecks.ForceLoopBounding,
        "loops" => WGPUShaderRuntimeChecks.ForceLoopBounding,
        _ => WGPUShaderRuntimeChecks.BoundsChecks,
    };

    /// <summary>Immediates (push constants) are enabled on this device.</summary>
    public bool SupportsImmediates => EnabledFeatures.Contains("Immediates");

    /// <summary>Escape hatches for code that needs the raw wgpu-native objects (probes, interop).</summary>
    public WGPUDevice NativeDevice => Device;
    public WGPUQueue NativeQueue => Queue;
    public WGPUInstance NativeInstance => Instance;

    // ── queue ──

    /// <summary>[malleus-perf2] Bytes handed to queue.writeBuffer / writeTexture (each is staged by wgpu until its submission
    /// completes): the memory trace prints the rate.</summary>
    public static long WrittenBytes, Writes;

    public override void WriteBuffer(GpuBuffer buffer, ulong offset, ReadOnlySpan<byte> data)
    {
        if (data.Length == 0)
            return;
        Interlocked.Add(ref WrittenBytes, data.Length);
        Interlocked.Increment(ref Writes);   // [malleus-perf2]
        var b = (WgpuBuffer)buffer;
        int n = data.Length;
        if ((n & 3) == 0)
        {
            fixed (byte* p = data)
                Wgpu.QueueWriteBuffer(Queue, b.Handle, offset, p, (nuint)n);
            return;
        }
        // WebGPU needs 4-byte multiples: pad the tail.
        int padded = (n + 3) & ~3;
        byte[] tmp = System.Buffers.ArrayPool<byte>.Shared.Rent(padded);
        data.CopyTo(tmp);
        Array.Clear(tmp, n, padded - n);
        fixed (byte* p = tmp)
            Wgpu.QueueWriteBuffer(Queue, b.Handle, offset, p, (nuint)padded);
        System.Buffers.ArrayPool<byte>.Shared.Return(tmp);
    }

    public override void WriteTexture(GpuTexture texture, ReadOnlySpan<byte> data, int bytesPerRow, int x, int y, int width, int height, int mip = 0, int layer = 0)
    {
        Interlocked.Add(ref WrittenBytes, data.Length);
        Interlocked.Increment(ref Writes);   // [malleus-perf2]
        var t = (WgpuTexture)texture;
        var dst = new WGPUTexelCopyTextureInfo
        {
            Texture = t.Handle,
            MipLevel = (uint)mip,
            Origin = new WGPUOrigin3D { X = (uint)x, Y = (uint)y, Z = (uint)layer },
            Aspect = WGPUTextureAspect.All,
        };
        var layout = new WGPUTexelCopyBufferLayout { Offset = 0, BytesPerRow = (uint)bytesPerRow, RowsPerImage = (uint)height };
        var size = new WGPUExtent3D { Width = (uint)width, Height = (uint)height, DepthOrArrayLayers = 1 };
        fixed (byte* p = data)
            Wgpu.QueueWriteTexture(Queue, &dst, p, (nuint)data.Length, &layout, &size);
    }

    // [wyrdmark-assets] many layers in one queue.writeTexture: wgpu stages each call on its own until the submission is done
    public override void WriteTextureLayers(GpuTexture texture, ReadOnlySpan<byte> data, int bytesPerRow, int x, int y, int width, int height, int mip, int layer, int layers)
    {
        if (layers <= 1)
        {
            WriteTexture(texture, data, bytesPerRow, x, y, width, height, mip, layer);
            return;
        }
        Interlocked.Add(ref WrittenBytes, data.Length);
        Interlocked.Increment(ref Writes);
        var t = (WgpuTexture)texture;
        var dst = new WGPUTexelCopyTextureInfo
        {
            Texture = t.Handle,
            MipLevel = (uint)mip,
            Origin = new WGPUOrigin3D { X = (uint)x, Y = (uint)y, Z = (uint)layer },
            Aspect = WGPUTextureAspect.All,
        };
        var layout = new WGPUTexelCopyBufferLayout { Offset = 0, BytesPerRow = (uint)bytesPerRow, RowsPerImage = (uint)height };
        var size = new WGPUExtent3D { Width = (uint)width, Height = (uint)height, DepthOrArrayLayers = (uint)layers };
        fixed (byte* p = data)
            Wgpu.QueueWriteTexture(Queue, &dst, p, (nuint)data.Length, &layout, &size);
    }

    /// <summary>[wyrdmark-assets] Block until the last submission is done (its queue-write staging is freed).</summary>
    public override void WaitLastSubmission()
    {
        ulong idx;
        lock (_queueLock)
            idx = _lastSubmission;
        WaitForSubmission(idx);
    }

    public override void Submit(ReadOnlySpan<GpuCommandBuffer> commands)
    {
        if (commands.Length == 0)
            return;
        var ptrs = stackalloc WGPUCommandBuffer[commands.Length];
        for (int i = 0; i < commands.Length; i++)
            ptrs[i] = ((WgpuCommandBuffer)commands[i]).Take();
        lock (_queueLock)
            _lastSubmission = Wgpu.QueueSubmitForIndex(Queue, (nuint)commands.Length, ptrs);
        for (int i = 0; i < commands.Length; i++)
            Wgpu.CommandBufferRelease(ptrs[i]);
        for (int i = 0; i < commands.Length; i++)
            ((WgpuCommandBuffer)commands[i]).Recycle();   // [wyrdmark-perf-render]
    }

    public override void EndFrame(int maxInFlight = 2)
    {
        if (!PreciseFrameWait || Wgpu.QueueOnSubmittedWorkDone == null)
        {
            _inFlight.Enqueue(_lastSubmission);
            while (_inFlight.Count > Math.Max(1, maxInFlight))
            {
                ulong idx = _inFlight.Dequeue();
                Wgpu.DevicePoll(Device, true, &idx);
            }
            Wgpu.DevicePoll(Device, false, null);   // run completed callbacks, free finished resources
            return;
        }
        // [malleus-perf] frame pacing without wgpu's blocking poll: wgpu-hal's Metal wait polls the command buffer with
        // thread::sleep(1 ms), and a busy machine coalesces each such sleep to ~10 ms — a GPU-bound frame's wait was quantised
        // to 10 ms steps (people crowd, church nave: 10.0–10.4 ms waits). Each frame end registers a work-done callback;
        // the wait polls without blocking (callbacks fire in the poll), spinning for the first 0.3 ms, then in 100 µs naps.
        long frame = ++_frameSerial;
        _inFlightFrames.Enqueue(_lastSubmission);
        var info = new WGPUQueueWorkDoneCallbackInfo { Mode = WGPUCallbackMode.AllowProcessEvents, Callback = &OnFrameWorkDone, Userdata1 = (void*)GCHandle.ToIntPtr(_self), Userdata2 = (void*)frame };
        Wgpu.QueueOnSubmittedWorkDone(Queue, info);
        long target = frame - Math.Max(1, maxInFlight);
        if (target > 0 && Volatile.Read(ref _framesDone) < target)
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            long spinUntil = t0 + System.Diagnostics.Stopwatch.Frequency * 3 / 10000;   // 0.3 ms
            long giveUp = t0 + System.Diagnostics.Stopwatch.Frequency * 2;               // 2 s: fall back to the blocking wait
            while (Volatile.Read(ref _framesDone) < target)
            {
                Wgpu.DevicePoll(Device, false, null);
                if (Volatile.Read(ref _framesDone) >= target)
                    break;
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                if (now < spinUntil)
                    Thread.SpinWait(32);
                else if (now > giveUp)
                {
                    ulong idx = _inFlightFrames.Peek();
                    Wgpu.DevicePoll(Device, true, &idx);
                    break;
                }
                else
                    usleep(100);
            }
        }
        while (_inFlightFrames.Count > Math.Max(1, maxInFlight))
            _inFlightFrames.Dequeue();
        Wgpu.DevicePoll(Device, false, null);   // run completed callbacks, free finished resources
    }

    /// <summary>[malleus-perf] <see cref="EndFrame"/> waits with work-done callbacks + non-blocking polls (default) instead of
    /// wgpu's blocking poll (<c>BDV_WEBGPU_PRECISE_WAIT=0</c>: the old wait, A/B).</summary>
    public static bool PreciseFrameWait = Environment.GetEnvironmentVariable("BDV_WEBGPU_PRECISE_WAIT") != "0";
    private long _frameSerial, _framesDone;
    private readonly Queue<ulong> _inFlightFrames = new();

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnFrameWorkDone(WGPUQueueWorkDoneStatus status, WGPUStringView message, void* ud1, void* ud2)
    {
        try
        {
            if (ud1 != null && GCHandle.FromIntPtr((nint)ud1).Target is WgpuDevice d)
            {
                long f = (long)ud2;
                long cur;
                do
                {
                    cur = Volatile.Read(ref d._framesDone);
                    if (f <= cur)
                        break;
                } while (Interlocked.CompareExchange(ref d._framesDone, f, cur) != cur);
            }
        }
        catch { /* never throw into native code */ }
    }

    [DllImport("libc")] private static extern int usleep(uint microseconds);

    public override void WaitIdle()
    {
        Wgpu.DevicePoll(Device, true, null);
        _inFlight.Clear();
    }

    public override byte[] ReadBuffer(GpuBuffer buffer, ulong offset, ulong size)
    {
        ulong sz = (size + 3) & ~3UL;
        using var staging = (WgpuBuffer)CreateBuffer(new BufferDesc(sz, BufferUsage.MapRead | BufferUsage.CopyDst, "readback"));
        var enc = CreateCommandEncoder("readback");
        enc.CopyBufferToBuffer(buffer, offset, staging, 0, sz);
        Submit(enc.Finish());
        var bytes = MapRead(staging, sz);
        return size == sz ? bytes : bytes.AsSpan(0, (int)size).ToArray();
    }

    public override byte[] ReadTexture(GpuTexture texture, int mip = 0, int layer = 0)
    {
        var t = (WgpuTexture)texture;
        int w = Math.Max(1, t.Width >> mip), h = Math.Max(1, t.Height >> mip);
        int bpp = FormatInfo.BytesPerPixel(t.Format);
        int row = w * bpp, padded = (row + 255) & ~255;
        using var staging = (WgpuBuffer)CreateBuffer(new BufferDesc((ulong)(padded * h), BufferUsage.MapRead | BufferUsage.CopyDst, "readback"));
        var enc = (WgpuCommandEncoder)CreateCommandEncoder("readback");
        var src = new WGPUTexelCopyTextureInfo
        {
            Texture = t.Handle,
            MipLevel = (uint)mip,
            Origin = new WGPUOrigin3D { Z = (uint)layer },
            Aspect = FormatInfo.IsDepth(t.Format) ? WGPUTextureAspect.DepthOnly : WGPUTextureAspect.All,
        };
        var dst = new WGPUTexelCopyBufferInfo
        {
            Buffer = staging.Handle,
            Layout = new WGPUTexelCopyBufferLayout { Offset = 0, BytesPerRow = (uint)padded, RowsPerImage = (uint)h },
        };
        var ext = new WGPUExtent3D { Width = (uint)w, Height = (uint)h, DepthOrArrayLayers = 1 };
        Wgpu.CommandEncoderCopyTextureToBuffer(enc.Handle, &src, &dst, &ext);
        Submit(enc.Finish());
        var raw = MapRead(staging, (ulong)(padded * h));
        if (padded == row)
            return raw;
        var outp = new byte[row * h];
        for (int y = 0; y < h; y++)
            System.Buffer.BlockCopy(raw, y * padded, outp, y * row, row);
        return outp;
    }

    // ── [wave 3] timestamp queries and non-blocking readback ──

    public override GpuQuerySet? CreateTimestampQuerySet(int count, string? label = null)
        => _caps.TimestampQuery && count > 0 ? Track(new WgpuQuerySet(this, count, label)) : null;

    private double _tsPeriod = -1;
    /// <summary>wgpu's ns per tick (wgpu-native converts Metal's GPU timestamps to ns: 1.0 on Apple GPUs).</summary>
    public override double TimestampPeriodNs
    {
        get
        {
            if (_tsPeriod < 0)
                _tsPeriod = Wgpu.QueueGetTimestampPeriod != null && !Queue.IsNull ? Math.Max(1e-6, Wgpu.QueueGetTimestampPeriod(Queue)) : 1.0;
            return _tsPeriod;
        }
    }

    public override GpuPendingRead? ReadBufferAsync(GpuBuffer buffer, ulong offset, ulong size) => new WgpuPendingRead(this, (WgpuBuffer)buffer, offset, size);

    public override GpuReadback? CreateReadback(ulong capacity, string? label = null) => new WgpuReadback(this, capacity, label);
    /// <summary>[wyrdmark-perf-render] (RhiGl's upload belt, docs/native/perfrender.md)</summary>
    public override GpuUploadChunk? CreateUploadChunk(ulong capacity, string? label = null) => new WgpuUploadChunk(this, capacity, label);

    /// <summary>[wyrdmark-perf-render] A MapWrite | CopySrc buffer created mapped; <see cref="Recall"/> = mapAsync(Write) right after
    /// the submit that reads it (wgpu completes the map once that submission is done; the callback only sets a flag, on any
    /// thread). Main thread only, except the callback.</summary>
    private sealed class WgpuUploadChunk : GpuUploadChunk
    {
        private readonly WgpuBuffer _buf;
        private AsyncSlot* _slot;
        private byte* _ptr;
        private int _state;   // 0 mapped (writable), 1 sealed (unmapped: the GPU may read it), 2 mapping, 3 failed

        public WgpuUploadChunk(WgpuDevice d, ulong capacity, string? label)
        {
            Capacity = (capacity + 3) & ~3UL;
            Label = label;
            _buf = new WgpuBuffer(d, new BufferDesc(Capacity, BufferUsage.MapWrite | BufferUsage.CopySrc, label ?? "upload-chunk"), mappedAtCreation: true);
            _ptr = (byte*)Wgpu.BufferGetMappedRange(_buf.Handle, 0, (nuint)Capacity);
            if (_ptr == null)
                _state = 3;
            _slot = AsyncSlot.Alloc();
        }

        public override GpuBuffer Buffer => _buf;

        public override bool Ready
        {
            get
            {
                if (_state == 2 && Volatile.Read(ref _slot->Done) != 0)
                {
                    if ((WGPUMapAsyncStatus)_slot->Status == WGPUMapAsyncStatus.Success
                        && (_ptr = (byte*)Wgpu.BufferGetMappedRange(_buf.Handle, 0, (nuint)Capacity)) != null)
                        _state = 0;
                    else
                        _state = 3;   // (never handed out again)
                }
                return _state == 0;
            }
        }

        public override Span<byte> Bytes => _state == 0 ? new Span<byte>(_ptr, (int)Capacity) : throw new InvalidOperationException("upload chunk not mapped");

        public override void Seal()
        {
            if (_state != 0)
                return;
            Wgpu.BufferUnmap(_buf.Handle);
            _ptr = null;
            _state = 1;
        }

        public override void Recall()
        {
            if (_state != 1)
                return;
            _slot->Done = 0;
            _slot->Status = 0;
            var cb = new WGPUBufferMapCallbackInfo { Mode = WGPUCallbackMode.AllowSpontaneous, Callback = &OnChunkMapped, Userdata1 = _slot };
            _state = 2;
            Wgpu.BufferMapAsync(_buf.Handle, WGPUMapMode.Write, 0, (nuint)Capacity, cb);
        }

        protected override void Release()
        {
            // a map in flight keeps its slot (its callback fires later, aborted); otherwise it is freed
            if (_state != 2 && _slot != null)
            {
                AsyncSlot.Free(_slot);
                _slot = null;
            }
            _buf.Dispose();
        }
    }

    private sealed class WgpuReadback : GpuReadback
    {
        private readonly WgpuDevice _d;
        private readonly WgpuBuffer _staging;
        private readonly byte[] _data;
        private AsyncSlot* _slot;
        private int _length;
        private bool _mapped;

        public WgpuReadback(WgpuDevice d, ulong capacity, string? label)
        {
            _d = d;
            Capacity = (capacity + 3) & ~3UL;
            Label = label;
            _staging = (WgpuBuffer)d.CreateBuffer(new BufferDesc(Capacity, BufferUsage.MapRead | BufferUsage.CopyDst, label ?? "readback-reusable"));
            _data = new byte[Capacity];
            _slot = AsyncSlot.Alloc();
        }

        public override GpuBuffer Staging => _staging;
        public override ReadOnlySpan<byte> Data => _data.AsSpan(0, _length);

        public override void BeginMap(ulong size)
        {
            if (Busy)
                throw new InvalidOperationException("GpuReadback: a map is already in flight");
            ulong padded = Math.Min(Capacity, (size + 3) & ~3UL);
            _length = (int)Math.Min(size, padded);
            _slot->Done = 0;
            _slot->Status = 0;
            var cb = new WGPUBufferMapCallbackInfo { Mode = WGPUCallbackMode.AllowSpontaneous, Callback = &OnMapped, Userdata1 = _slot };
            Wgpu.BufferMapAsync(_staging.Handle, WGPUMapMode.Read, 0, (nuint)padded, cb);
            _mapped = false;
            Busy = true;
        }

        public override bool Poll()
        {
            if (!Busy)
                return true;
            if (Volatile.Read(ref _slot->Done) == 0)
                Wgpu.DevicePoll(_d.Device, false, null);
            if (Volatile.Read(ref _slot->Done) == 0)
                return false;
            if ((WGPUMapAsyncStatus)_slot->Status == WGPUMapAsyncStatus.Success)
            {
                var p = (byte*)Wgpu.BufferGetConstMappedRange(_staging.Handle, 0, (nuint)((_length + 3) & ~3));
                new ReadOnlySpan<byte>(p, _length).CopyTo(_data);
                Wgpu.BufferUnmap(_staging.Handle);
                _mapped = true;
            }
            else
                _length = 0;
            Busy = false;
            return true;
        }

        protected override void Release()
        {
            // a map still in flight keeps its slot (the callback may fire later); a finished one frees it
            if (!Busy && _slot != null)
            {
                AsyncSlot.Free(_slot);
                _slot = null;
            }
            _staging.Dispose();
            _ = _mapped;
        }
    }

    private sealed class WgpuPendingRead : GpuPendingRead
    {
        private readonly WgpuDevice _d;
        private WgpuBuffer? _staging;
        private AsyncSlot* _slot;
        private readonly ulong _size, _padded;

        public WgpuPendingRead(WgpuDevice d, WgpuBuffer src, ulong offset, ulong size)
        {
            _d = d;
            _size = size;
            _padded = (size + 3) & ~3UL;
            _staging = (WgpuBuffer)d.CreateBuffer(new BufferDesc(_padded, BufferUsage.MapRead | BufferUsage.CopyDst, "readback-async"));
            var enc = d.CreateCommandEncoder("readback-async");
            enc.CopyBufferToBuffer(src, offset, _staging, 0, _padded);
            d.Submit(enc.Finish());
            _slot = AsyncSlot.Alloc();
            var cb = new WGPUBufferMapCallbackInfo { Mode = WGPUCallbackMode.AllowSpontaneous, Callback = &OnMapped, Userdata1 = _slot };
            Wgpu.BufferMapAsync(_staging.Handle, WGPUMapMode.Read, 0, (nuint)_padded, cb);
        }

        public override bool Poll()
        {
            if (Data != null || Failed)
                return true;
            if (Volatile.Read(ref _slot->Done) == 0)
                Wgpu.DevicePoll(_d.Device, false, null);
            if (Volatile.Read(ref _slot->Done) == 0)
                return false;
            var status = (WGPUMapAsyncStatus)_slot->Status;
            AsyncSlot.Free(_slot);
            _slot = null;
            if (status == WGPUMapAsyncStatus.Success)
            {
                var p = (byte*)Wgpu.BufferGetConstMappedRange(_staging!.Handle, 0, (nuint)_padded);
                var r = new byte[_size];
                new ReadOnlySpan<byte>(p, (int)_size).CopyTo(r);
                Wgpu.BufferUnmap(_staging.Handle);
                Data = r;
            }
            else
                Failed = true;
            _staging!.Dispose();
            _staging = null;
            return true;
        }
    }

    private WgpuBuffer? _readStaging;   // [wave 3] kept for per-frame readbacks (ReadTexture into a span)

    public override void ReadTexture(GpuTexture texture, Span<byte> destination, int mip = 0, int layer = 0)
    {
        var t = (WgpuTexture)texture;
        int w = Math.Max(1, t.Width >> mip), h = Math.Max(1, t.Height >> mip);
        int bpp = FormatInfo.BytesPerPixel(t.Format);
        int row = w * bpp, padded = (row + 255) & ~255;
        ulong size = (ulong)(padded * h);
        if (destination.Length < row * h)
            throw new ArgumentException($"ReadTexture: destination holds {destination.Length} bytes, {row * h} needed");
        if (_readStaging == null || _readStaging.Size < size)
        {
            _readStaging?.Dispose();
            _readStaging = (WgpuBuffer)CreateBuffer(new BufferDesc(size, BufferUsage.MapRead | BufferUsage.CopyDst, "readback-persistent"));
        }
        var enc = (WgpuCommandEncoder)CreateCommandEncoder("readback");
        var src = new WGPUTexelCopyTextureInfo
        {
            Texture = t.Handle,
            MipLevel = (uint)mip,
            Origin = new WGPUOrigin3D { Z = (uint)layer },
            Aspect = FormatInfo.IsDepth(t.Format) ? WGPUTextureAspect.DepthOnly : WGPUTextureAspect.All,
        };
        var dst = new WGPUTexelCopyBufferInfo
        {
            Buffer = _readStaging.Handle,
            Layout = new WGPUTexelCopyBufferLayout { Offset = 0, BytesPerRow = (uint)padded, RowsPerImage = (uint)h },
        };
        var ext = new WGPUExtent3D { Width = (uint)w, Height = (uint)h, DepthOrArrayLayers = 1 };
        Wgpu.CommandEncoderCopyTextureToBuffer(enc.Handle, &src, &dst, &ext);
        Submit(enc.Finish());
        var slot = AsyncSlot.Alloc();
        var cb = new WGPUBufferMapCallbackInfo { Mode = WGPUCallbackMode.AllowSpontaneous, Callback = &OnMapped, Userdata1 = slot };
        Wgpu.BufferMapAsync(_readStaging.Handle, WGPUMapMode.Read, 0, (nuint)size, cb);
        Wait(slot, "buffer map");
        var status = (WGPUMapAsyncStatus)slot->Status;
        AsyncSlot.Free(slot);
        if (status != WGPUMapAsyncStatus.Success)
            throw new InvalidOperationException($"wgpu: map failed ({status})");
        var p = (byte*)Wgpu.BufferGetConstMappedRange(_readStaging.Handle, 0, (nuint)size);
        if (padded == row)
            new ReadOnlySpan<byte>(p, row * h).CopyTo(destination);
        else
        for (int y = 0; y < h; y++)
            new ReadOnlySpan<byte>(p + y * padded, row).CopyTo(destination.Slice(y * row, row));
        Wgpu.BufferUnmap(_readStaging.Handle);
    }

    private byte[] MapRead(WgpuBuffer staging, ulong size)
    {
        var slot = AsyncSlot.Alloc();
        var cb = new WGPUBufferMapCallbackInfo { Mode = WGPUCallbackMode.AllowSpontaneous, Callback = &OnMapped, Userdata1 = slot };
        Wgpu.BufferMapAsync(staging.Handle, WGPUMapMode.Read, 0, (nuint)size, cb);
        Wait(slot, "buffer map");
        var status = (WGPUMapAsyncStatus)slot->Status;
        AsyncSlot.Free(slot);
        if (status != WGPUMapAsyncStatus.Success)
            throw new InvalidOperationException($"wgpu: map failed ({status})");
        var p = (byte*)Wgpu.BufferGetConstMappedRange(staging.Handle, 0, (nuint)size);
        var result = new byte[size];
        new ReadOnlySpan<byte>(p, (int)size).CopyTo(result);
        Wgpu.BufferUnmap(staging.Handle);
        return result;
    }

    /// <summary>[wyrdmark-perf-render] An upload chunk's map finished (a chunk disposed while mapping ends Aborted: silent).</summary>
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnChunkMapped(WGPUMapAsyncStatus st, WGPUStringView msg, void* ud1, void* ud2)
    {
        var s = (AsyncSlot*)ud1;
        s->Status = (int)st;
        Volatile.Write(ref s->Done, 1);
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnMapped(WGPUMapAsyncStatus st, WGPUStringView msg, void* ud1, void* ud2)
    {
        var s = (AsyncSlot*)ud1;
        s->Status = (int)st;
        if (st != WGPUMapAsyncStatus.Success)
            Console.Error.WriteLine($"[wgpu] map: {st} {msg.Read()}");
        Volatile.Write(ref s->Done, 1);
    }

    public override void Dispose()
    {
        _readStaging?.Dispose();
        _readStaging = null;   // [wave 3]
        Surface?.Dispose();
        Surface = null;
        if (!Queue.IsNull)
        {
            Wgpu.QueueRelease(Queue);
            Queue = default;
        }
        if (!Device.IsNull)
        {
            Wgpu.DeviceRelease(Device);
            Device = default;
        }
        if (!Adapter.IsNull)
        {
            Wgpu.AdapterRelease(Adapter);
            Adapter = default;
        }
        if (!Instance.IsNull)
        {
            Wgpu.InstanceRelease(Instance);
            Instance = default;
        }
        if (_self.IsAllocated)
            _self.Free();
    }

    // ── enum mapping ──

    internal static WGPUTextureFormat Fmt(GpuFormat f) => f switch
    {
        GpuFormat.R8Unorm => WGPUTextureFormat.R8Unorm,
        GpuFormat.RG8Unorm => WGPUTextureFormat.RG8Unorm,
        GpuFormat.Rgba8Unorm => WGPUTextureFormat.RGBA8Unorm,
        GpuFormat.Rgba8UnormSrgb => WGPUTextureFormat.RGBA8UnormSrgb,
        GpuFormat.Bgra8Unorm => WGPUTextureFormat.BGRA8Unorm,
        GpuFormat.Bgra8UnormSrgb => WGPUTextureFormat.BGRA8UnormSrgb,
        GpuFormat.R16Float => WGPUTextureFormat.R16Float,
        GpuFormat.RG16Float => WGPUTextureFormat.RG16Float,
        GpuFormat.Rgba16Float => WGPUTextureFormat.RGBA16Float,
        GpuFormat.R32Float => WGPUTextureFormat.R32Float,
        GpuFormat.RG32Float => WGPUTextureFormat.RG32Float,
        GpuFormat.Rgba32Float => WGPUTextureFormat.RGBA32Float,
        GpuFormat.R32Uint => WGPUTextureFormat.R32Uint,
        GpuFormat.R32Sint => WGPUTextureFormat.R32Sint,
        GpuFormat.Rgba32Uint => WGPUTextureFormat.RGBA32Uint,
        GpuFormat.Rgb10A2Unorm => WGPUTextureFormat.RGB10A2Unorm,
        GpuFormat.RG11B10Ufloat => WGPUTextureFormat.RG11B10Ufloat,
        GpuFormat.Depth16Unorm => WGPUTextureFormat.Depth16Unorm,
        GpuFormat.Depth24Plus => WGPUTextureFormat.Depth24Plus,
        GpuFormat.Depth24PlusStencil8 => WGPUTextureFormat.Depth24PlusStencil8,
        GpuFormat.Depth32Float => WGPUTextureFormat.Depth32Float,
        _ => WGPUTextureFormat.Undefined,
    };

    internal static GpuFormat FromFmt(WGPUTextureFormat f) => f switch
    {
        WGPUTextureFormat.BGRA8Unorm => GpuFormat.Bgra8Unorm,
        WGPUTextureFormat.BGRA8UnormSrgb => GpuFormat.Bgra8UnormSrgb,
        WGPUTextureFormat.RGBA8Unorm => GpuFormat.Rgba8Unorm,
        WGPUTextureFormat.RGBA8UnormSrgb => GpuFormat.Rgba8UnormSrgb,
        WGPUTextureFormat.RGBA16Float => GpuFormat.Rgba16Float,
        WGPUTextureFormat.RGB10A2Unorm => GpuFormat.Rgb10A2Unorm,
        _ => GpuFormat.Undefined,
    };

    internal static WGPUTextureViewDimension ViewDim(TextureDimension d) => d switch
    {
        TextureDimension.D2Array => WGPUTextureViewDimension._2DArray,
        TextureDimension.Cube => WGPUTextureViewDimension.Cube,
        TextureDimension.D3 => WGPUTextureViewDimension._3D,
        TextureDimension.CubeArray => WGPUTextureViewDimension.CubeArray,   // [shadows]
        _ => WGPUTextureViewDimension._2D,
    };

    internal static WGPUCompareFunction Cmp(CompareFunction c) => c switch
    {
        CompareFunction.Never => WGPUCompareFunction.Never,
        CompareFunction.Less => WGPUCompareFunction.Less,
        CompareFunction.Equal => WGPUCompareFunction.Equal,
        CompareFunction.LessEqual => WGPUCompareFunction.LessEqual,
        CompareFunction.Greater => WGPUCompareFunction.Greater,
        CompareFunction.NotEqual => WGPUCompareFunction.NotEqual,
        CompareFunction.GreaterEqual => WGPUCompareFunction.GreaterEqual,
        _ => WGPUCompareFunction.Always,
    };

    /// <summary>[wave 3] RHI stencil operation → wgpu.</summary>
    internal static WGPUStencilOperation StencilOp(GpuStencilOperation o) => o switch
    {
        GpuStencilOperation.Zero => WGPUStencilOperation.Zero,
        GpuStencilOperation.Replace => WGPUStencilOperation.Replace,
        GpuStencilOperation.Invert => WGPUStencilOperation.Invert,
        GpuStencilOperation.IncrementClamp => WGPUStencilOperation.IncrementClamp,
        GpuStencilOperation.DecrementClamp => WGPUStencilOperation.DecrementClamp,
        GpuStencilOperation.IncrementWrap => WGPUStencilOperation.IncrementWrap,
        GpuStencilOperation.DecrementWrap => WGPUStencilOperation.DecrementWrap,
        _ => WGPUStencilOperation.Keep,
    };

    internal static WGPUStencilFaceState Face(in StencilFaceState f)
        => new()
        {
            Compare = Cmp(f.Compare),
            FailOp = StencilOp(f.FailOp),
            DepthFailOp = StencilOp(f.DepthFailOp),
            PassOp = StencilOp(f.PassOp)
        };

    internal static WGPUShaderStage Stages(ShaderStage s)
    {
        WGPUShaderStage r = WGPUShaderStage.None;
        if ((s & ShaderStage.Vertex) != 0)
            r |= WGPUShaderStage.Vertex;
        if ((s & ShaderStage.Fragment) != 0)
            r |= WGPUShaderStage.Fragment;
        if ((s & ShaderStage.Compute) != 0)
            r |= WGPUShaderStage.Compute;
        return r;
    }

    internal static WGPUBufferUsage BufUsage(BufferUsage u)
    {
        WGPUBufferUsage r = WGPUBufferUsage.None;
        if ((u & BufferUsage.Vertex) != 0)
            r |= WGPUBufferUsage.Vertex;
        if ((u & BufferUsage.Index) != 0)
            r |= WGPUBufferUsage.Index;
        if ((u & BufferUsage.Uniform) != 0)
            r |= WGPUBufferUsage.Uniform;
        if ((u & BufferUsage.Storage) != 0)
            r |= WGPUBufferUsage.Storage;
        if ((u & BufferUsage.Indirect) != 0)
            r |= WGPUBufferUsage.Indirect;
        if ((u & BufferUsage.CopySrc) != 0)
            r |= WGPUBufferUsage.CopySrc;
        if ((u & BufferUsage.CopyDst) != 0)
            r |= WGPUBufferUsage.CopyDst;
        if ((u & BufferUsage.MapRead) != 0)
            r |= WGPUBufferUsage.MapRead;
        if ((u & BufferUsage.MapWrite) != 0)
            r |= WGPUBufferUsage.MapWrite;
        if ((u & BufferUsage.QueryResolve) != 0)
            r |= WGPUBufferUsage.QueryResolve;   // [wave 3]
        return r;
    }

    internal static WGPUTextureUsage TexUsage(TextureUsage u)
    {
        WGPUTextureUsage r = WGPUTextureUsage.None;
        if ((u & TextureUsage.Sampled) != 0)
            r |= WGPUTextureUsage.TextureBinding;
        if ((u & TextureUsage.RenderTarget) != 0)
            r |= WGPUTextureUsage.RenderAttachment;
        if ((u & TextureUsage.Storage) != 0)
            r |= WGPUTextureUsage.StorageBinding;
        if ((u & TextureUsage.CopySrc) != 0)
            r |= WGPUTextureUsage.CopySrc;
        if ((u & TextureUsage.CopyDst) != 0)
            r |= WGPUTextureUsage.CopyDst;
        return r;
    }

    internal static WGPUVertexFormat VFmt(VertexFormat f) => f switch
    {
        VertexFormat.Float32 => WGPUVertexFormat.Float32,
        VertexFormat.Float32x2 => WGPUVertexFormat.Float32x2,
        VertexFormat.Float32x3 => WGPUVertexFormat.Float32x3,
        VertexFormat.Float32x4 => WGPUVertexFormat.Float32x4,
        VertexFormat.Uint32 => WGPUVertexFormat.Uint32,
        VertexFormat.Uint32x2 => WGPUVertexFormat.Uint32x2,
        VertexFormat.Uint32x3 => WGPUVertexFormat.Uint32x3,
        VertexFormat.Uint32x4 => WGPUVertexFormat.Uint32x4,
        VertexFormat.Sint32 => WGPUVertexFormat.Sint32,
        VertexFormat.Sint32x2 => WGPUVertexFormat.Sint32x2,
        VertexFormat.Sint32x3 => WGPUVertexFormat.Sint32x3,
        VertexFormat.Sint32x4 => WGPUVertexFormat.Sint32x4,
        VertexFormat.Unorm8x4 => WGPUVertexFormat.Unorm8x4,
        VertexFormat.Uint8x4 => WGPUVertexFormat.Uint8x4,
        // [malleus-perf] compact vertex formats
        VertexFormat.Snorm8x4 => WGPUVertexFormat.Snorm8x4,
        VertexFormat.Unorm16x2 => WGPUVertexFormat.Unorm16x2,
        VertexFormat.Unorm16x4 => WGPUVertexFormat.Unorm16x4,
        VertexFormat.Snorm16x2 => WGPUVertexFormat.Snorm16x2,
        VertexFormat.Snorm16x4 => WGPUVertexFormat.Snorm16x4,
        VertexFormat.Float16x2 => WGPUVertexFormat.Float16x2,
        VertexFormat.Float16x4 => WGPUVertexFormat.Float16x4,
        _ => throw new ArgumentOutOfRangeException(nameof(f), f, "vertex format"),
    };

    internal static WGPUBlendFactor Bf(GpuBlendFactor f) => f switch
    {
        GpuBlendFactor.Zero => WGPUBlendFactor.Zero,
        GpuBlendFactor.One => WGPUBlendFactor.One,
        GpuBlendFactor.Src => WGPUBlendFactor.Src,
        GpuBlendFactor.OneMinusSrc => WGPUBlendFactor.OneMinusSrc,
        GpuBlendFactor.SrcAlpha => WGPUBlendFactor.SrcAlpha,
        GpuBlendFactor.OneMinusSrcAlpha => WGPUBlendFactor.OneMinusSrcAlpha,
        GpuBlendFactor.Dst => WGPUBlendFactor.Dst,
        GpuBlendFactor.OneMinusDst => WGPUBlendFactor.OneMinusDst,
        GpuBlendFactor.DstAlpha => WGPUBlendFactor.DstAlpha,
        GpuBlendFactor.OneMinusDstAlpha => WGPUBlendFactor.OneMinusDstAlpha,
        GpuBlendFactor.SrcAlphaSaturated => WGPUBlendFactor.SrcAlphaSaturated,
        GpuBlendFactor.Constant => WGPUBlendFactor.Constant,
        GpuBlendFactor.OneMinusConstant => WGPUBlendFactor.OneMinusConstant,
        _ => throw new ArgumentOutOfRangeException(nameof(f), f, "blend factor"),
    };

    internal static WGPUBlendOperation Bo(BlendOperation o) => o switch
    {
        BlendOperation.Add => WGPUBlendOperation.Add,
        BlendOperation.Subtract => WGPUBlendOperation.Subtract,
        BlendOperation.ReverseSubtract => WGPUBlendOperation.ReverseSubtract,
        BlendOperation.Min => WGPUBlendOperation.Min,
        BlendOperation.Max => WGPUBlendOperation.Max,
        _ => throw new ArgumentOutOfRangeException(nameof(o), o, "blend operation"),
    };
}

public sealed class GpuValidationException : Exception
{
    public GpuValidationException(string message) : base(message) { }
}

/// <summary>A wgpu swap chain on a window. Acquire → render → Present each frame; Configure on resize.</summary>
public sealed unsafe class WgpuSurface : GpuSurface
{
    private readonly WgpuDevice _d;
    internal WGPUSurface Handle;
    private WGPUTexture _current;
    private WgpuTextureView? _view;
    private WgpuTexture? _tex;          // the acquired image, kept until Present (present capture reads it)
    private bool _vsync = true;
    private bool _capture, _configured;
    private readonly bool _hasImmediate, _hasMailbox;

    internal WgpuSurface(WgpuDevice d, WGPUSurface s)
    {
        _d = d;
        Handle = s;
        WGPUSurfaceCapabilities caps = default;
        Wgpu.SurfaceGetCapabilities(s, d.Adapter, &caps);
        var f = caps.FormatCount > 0 ? caps.Formats[0] : WGPUTextureFormat.BGRA8Unorm;
        for (nuint i = 0; i < caps.PresentModeCount; i++)
        {
            if (caps.PresentModes[i] == WGPUPresentMode.Immediate)
                _hasImmediate = true;
            if (caps.PresentModes[i] == WGPUPresentMode.Mailbox)
                _hasMailbox = true;
        }
        Wgpu.SurfaceCapabilitiesFreeMembers(caps);
        // Keep the swap chain non-sRGB (the engine encodes gamma itself, like its GL default framebuffer).
        Format = f switch
        {
            WGPUTextureFormat.BGRA8UnormSrgb => GpuFormat.Bgra8Unorm,
            WGPUTextureFormat.RGBA8UnormSrgb => GpuFormat.Rgba8Unorm,
            _ => WgpuDevice.FromFmt(f)
        };
        if (Format == GpuFormat.Undefined)
            Format = GpuFormat.Bgra8Unorm;
    }

    /// <summary>A wgpu surface for a Silk window: a CAMetalLayer installed on the NSWindow's content view (macOS),
    /// the HWND (Windows), or the X11 / Wayland window.</summary>
    internal static WGPUSurface CreateNative(WGPUInstance instance, IWindow window, out nint metalWindow, out nint metalLayer)
    {
        metalWindow = metalLayer = 0;
        var native = window.Native ?? throw new InvalidOperationException("the window has no native handles");
        var desc = new WGPUSurfaceDescriptor { Label = WGPUStringView.Null };
        if (native.Cocoa is { } nsWindow && nsWindow != 0)
        {
            metalWindow = nsWindow;
            metalLayer = ObjC.InstallMetalLayer(nsWindow);
            var src = new WGPUSurfaceSourceMetalLayer { Chain = new WGPUChainedStruct { SType = WGPUSType.SurfaceSourceMetalLayer }, Layer = (void*)metalLayer };
            desc.NextInChain = &src.Chain;
            return Wgpu.InstanceCreateSurface(instance, &desc);
        }
        if (native.Win32 is { } w32)
        {
            var src = new WGPUSurfaceSourceWindowsHWND { Chain = new WGPUChainedStruct { SType = WGPUSType.SurfaceSourceWindowsHWND }, Hwnd = (void*)w32.Hwnd, Hinstance = (void*)w32.HInstance };
            desc.NextInChain = &src.Chain;
            return Wgpu.InstanceCreateSurface(instance, &desc);
        }
        if (native.Wayland is { } wl)
        {
            var src = new WGPUSurfaceSourceWaylandSurface { Chain = new WGPUChainedStruct { SType = WGPUSType.SurfaceSourceWaylandSurface }, Display = (void*)wl.Display, Surface = (void*)wl.Surface };
            desc.NextInChain = &src.Chain;
            return Wgpu.InstanceCreateSurface(instance, &desc);
        }
        if (native.X11 is { } x11)
        {
            var src = new WGPUSurfaceSourceXlibWindow { Chain = new WGPUChainedStruct { SType = WGPUSType.SurfaceSourceXlibWindow }, Display = (void*)x11.Display, Window = (ulong)x11.Window };
            desc.NextInChain = &src.Chain;
            return Wgpu.InstanceCreateSurface(instance, &desc);
        }
        throw new PlatformNotSupportedException("wgpu: no supported native window handle (Cocoa, Win32, Wayland, X11)");
    }

    /// <summary>[wave 2] macOS: the NSWindow and the CAMetalLayer the surface draws into (0 elsewhere).</summary>
    internal nint MetalWindow, MetalLayer;

    /// <summary>The layer's <c>contentsScale</c> after the last (re)configure (macOS; 0 elsewhere).</summary>
    public double ContentsScale
    {
        get; private set;
    }

    /// <summary>Frames the swap chain may queue ahead of the display (wgpu's desired_maximum_frame_latency; Metal:
    /// maximumDrawableCount = this + 1). Starts at 1 — a frame shows on the next vsync, a frame less of input lag than
    /// wgpu's default 2 (the engine raises it to 2 when frames keep missing vsync: FrameLatencyPacer);
    /// <c>BDV_WGPU_FRAME_LATENCY=1|2|3</c> fixes it.</summary>
    public static int FrameLatency = FrameLatencyFixed ?? 1;
    public static readonly int? FrameLatencyFixed = int.TryParse(Environment.GetEnvironmentVariable("BDV_WGPU_FRAME_LATENCY"), out var fl) && fl is >= 1 and <= 3 ? fl : null;

    public override void Configure(int width, int height, bool vsync)
    {
        // [wave 2] the layer's scale follows the window's display: it was set once at creation, so a window moved between a
        // 1x and a 2x display kept a stale contentsScale (the compositor then resamples the image: blurred text). GL gets
        // this from its NSOpenGLView. Configure runs on resize / framebuffer-size changes, i.e. on every display change.
        if (MetalLayer != 0 && MetalWindow != 0)
            ContentsScale = ObjC.SyncContentsScale(MetalWindow, MetalLayer);
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);
        _vsync = vsync;
        var cfg = new WGPUSurfaceConfiguration
        {
            Device = _d.Device,
            Format = WgpuDevice.Fmt(Format),
            Usage = WGPUTextureUsage.RenderAttachment | (_capture ? WGPUTextureUsage.CopySrc : 0),   // [phase B] present capture
            AlphaMode = WGPUCompositeAlphaMode.Auto,
            Width = (uint)Width,
            Height = (uint)Height,
            PresentMode = vsync ? WGPUPresentMode.Fifo : _hasImmediate ? WGPUPresentMode.Immediate : _hasMailbox ? WGPUPresentMode.Mailbox : WGPUPresentMode.Fifo,
        };
        // frames the presentation engine may queue (Metal: CAMetalLayer.maximumDrawableCount = latency + 1)
        var extras = new WGPUSurfaceConfigurationExtras { Chain = new WGPUChainedStruct { SType = WGPUNativeSType.SurfaceConfigurationExtras }, DesiredMaximumFrameLatency = (uint)FrameLatency };
        cfg.NextInChain = (WGPUChainedStruct*)&extras;
        Wgpu.SurfaceConfigure(Handle, &cfg);
        _configured = true;
    }

    public override bool EnableCapture()
    {
        if (_capture)
            return true;
        _capture = true;
        if (_configured)
            Configure(Width, Height, _vsync);
        return true;
    }

    public override byte[]? CapturePresent()
    {
        if (!_capture || _tex == null)
            return null;
        var raw = _d.ReadTexture(_tex);   // the swap-chain image: rows top first, as the compositor shows them
        if (Format is GpuFormat.Bgra8Unorm or GpuFormat.Bgra8UnormSrgb)
            for (int i = 0; i + 3 < raw.Length; i += 4)
                (raw[i], raw[i + 2]) = (raw[i + 2], raw[i]);
        return raw;
    }

    /// <summary>[wave 2] Status of the last <see cref="Acquire"/> (wgpu's <c>SurfaceGetCurrentTextureStatus</c>).</summary>
    public override string? LastAcquireStatus => _lastStatus;
    private string? _lastStatus;

    public override GpuTextureView? Acquire()
    {
        WGPUSurfaceTexture st = default;
        Wgpu.SurfaceGetCurrentTexture(Handle, &st);
        if (st.Status is WGPUSurfaceGetCurrentTextureStatus.Outdated or WGPUSurfaceGetCurrentTextureStatus.Lost or WGPUSurfaceGetCurrentTextureStatus.Timeout)
        {
            if (!st.Texture.IsNull)
                Wgpu.TextureRelease(st.Texture);
            Configure(Width, Height, _vsync);
            st = default;
            Wgpu.SurfaceGetCurrentTexture(Handle, &st);
        }
        _lastStatus = (st.Status == WGPUNativeSurfaceStatus.Occluded ? "Occluded (the window is not visible yet / covered)" : st.Status.ToString())
                      + (st.Texture.IsNull ? ", no texture" : "");
        if (st.Status is not (WGPUSurfaceGetCurrentTextureStatus.SuccessOptimal or WGPUSurfaceGetCurrentTextureStatus.SuccessSuboptimal) || st.Texture.IsNull)
        {
            if (!st.Texture.IsNull)
                Wgpu.TextureRelease(st.Texture);   // Occluded (wgpu-native) / Error: skip the frame
            return null;
        }
        _current = st.Texture;
        var tex = WgpuTexture.Wrap(_d, st.Texture, Width, Height, Format);
        _tex = tex;
        _view = (WgpuTextureView)tex.View;
        return _view;
    }

    public override void Present()
    {
        if (_current.IsNull)
            return;
        Wgpu.SurfacePresent(Handle);
        _view?.Dispose();
        _view = null;
        _tex = null;
        Wgpu.TextureRelease(_current);
        _current = default;
    }

    protected override void Release()
    {
        if (!Handle.IsNull)
        {
            Wgpu.SurfaceRelease(Handle);
            Handle = default;
        }
    }
}

/// <summary>The few Objective-C runtime calls needed to give a GLFW (Cocoa) window a CAMetalLayer.</summary>
internal static class ObjC
{
    private const string Lib = "/usr/lib/libobjc.A.dylib";
    [DllImport(Lib, EntryPoint = "objc_getClass")] private static extern nint GetClass(string name);
    [DllImport(Lib, EntryPoint = "sel_registerName")] private static extern nint Sel(string name);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] private static extern nint Send(nint receiver, nint selector);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] private static extern void SendPtr(nint receiver, nint selector, nint arg);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] private static extern void SendBool(nint receiver, nint selector, byte arg);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] private static extern double SendDouble(nint receiver, nint selector);
    [DllImport(Lib, EntryPoint = "objc_msgSend")] private static extern void SendSetDouble(nint receiver, nint selector, double arg);

    /// <summary><c>view = [nsWindow contentView]; view.wantsLayer = YES; view.layer = [CAMetalLayer layer];
    /// layer.contentsScale = nsWindow.backingScaleFactor</c> (main thread). Returns the CAMetalLayer.</summary>
    public static nint InstallMetalLayer(nint nsWindow)
    {
        nint view = Send(nsWindow, Sel("contentView"));
        nint layer = Send(GetClass("CAMetalLayer"), Sel("layer"));
        if (view == 0 || layer == 0)
            throw new InvalidOperationException("wgpu: could not create a CAMetalLayer for the window");
        SendBool(view, Sel("setWantsLayer:"), 1);
        SendPtr(view, Sel("setLayer:"), layer);
        double scale = SendDouble(nsWindow, Sel("backingScaleFactor"));
        if (scale > 0)
            SendSetDouble(layer, Sel("setContentsScale:"), scale);
        return layer;
    }

    /// <summary>[wave 4] <c>[[CAMetalLayer alloc] init]</c>: a detached layer the caller owns (<see cref="Release"/>), 0 when
    /// QuartzCore has no CAMetalLayer.</summary>
    public static nint NewMetalLayer()
    {
        // AppKit must be loaded before the first CALayer exists: AppKit adds the CALayer methods its views call
        // (NS_setView: …), and a layer class initialised without them breaks the first window's title bar
        // ("-[NSTextLayer NS_setView:]: unrecognized selector", an uncaught NSException)
        NativeLibrary.TryLoad("/System/Library/Frameworks/AppKit.framework/AppKit", out _);
        nint cls = GetClass("CAMetalLayer");
        if (cls == 0)
            return 0;
        nint obj = Send(cls, Sel("alloc"));
        return obj == 0 ? 0 : Send(obj, Sel("init"));
    }

    /// <summary><c>[obj release]</c> (no-op for 0).</summary>
    public static void Release(nint obj)
    {
        if (obj != 0)
            Send(obj, Sel("release"));
    }

    /// <summary>[wave 2] <c>layer.contentsScale = nsWindow.backingScaleFactor</c> when they differ (main thread); returns the
    /// scale now in effect.</summary>
    public static double SyncContentsScale(nint nsWindow, nint layer)
    {
        double want = SendDouble(nsWindow, Sel("backingScaleFactor"));
        double have = SendDouble(layer, Sel("contentsScale"));
        if (want > 0 && want != have)
        {
            SendSetDouble(layer, Sel("setContentsScale:"), want);
            return want;
        }
        return have;
    }
}
