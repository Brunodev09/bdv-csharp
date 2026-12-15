using BdvEngine.Rhi.WebGpu.Native;

namespace BdvEngine.Rhi.WebGpu;

/// <summary>[wave 4] WebGPU could not start: <see cref="Stage"/> says where (library, instance, adapter, limits, device,
/// surface). <see cref="Silent"/>: there is no wgpu-native binary for this platform at all, which an automatic start
/// treats as "GL, nothing to report".</summary>
public sealed class WebGpuUnavailableException : InvalidOperationException
{
    public string Stage
    {
        get;
    }
    public string Reason
    {
        get;
    }
    public bool Silent
    {
        get;
    }

    public WebGpuUnavailableException(string stage, string reason, bool silent = false, Exception? inner = null)
        : base($"WebGPU unavailable ({stage}: {reason})", inner)
    {
        Stage = stage;
        Reason = reason;
        Silent = silent;
    }
}

/// <summary>[wave 4] The engine's WebGPU start-up check, run by <c>Engine.Run</c> BEFORE any window exists (docs/WEBGPU.md §14).
///
/// <para>It is the device creation itself, in stages: load wgpu-native (and check it is the version the bindings were made
/// for, with every entry point), create an instance, request an adapter, check the limits the engine relies on, request
/// the device, and on macOS create + configure a surface on a detached CAMetalLayer. The device it returns is the one the
/// engine then runs on (no second device); the window's surface is attached later (<see cref="WgpuDevice.AttachSurface"/>).
/// Each failure is a <see cref="WebGpuUnavailableException"/> naming its stage, with everything created so far released,
/// so an automatic start (<see cref="GraphicsBackend.Auto"/>) can take OpenGL with nothing half-initialised.</para>
///
/// <para><b>Panics.</b> wgpu-native is Rust: a panic inside it ("panic in a function that cannot unwind") aborts the
/// process, and no managed handler can catch it, so no fallback can cover one. The probe only makes calls whose failures
/// come back as statuses or callbacks (library load, instance, adapter / device requests, limits, surface capabilities),
/// and configures its test surface only with a format, present mode and usage the capabilities list (wgpu-native treats a
/// rejected configure as fatal). What it cannot rule out: a broken driver or a wgpu bug that panics on a valid call.</para>
///
/// <para><b>Testing the failure path:</b> <c>BDV_WEBGPU_FORCE_FAIL=library|adapter|limits|device|surface|window</c> makes that
/// stage fail after doing its real work (<c>window</c> = attaching the real window's surface, after the probe passed:
/// the late path); <c>nobinary</c> = a platform without a wgpu-native binary (GL without a word);
/// <c>BDV_WGPU_LIB=/nonexistent</c> is a real library failure. tools/check_fallback.cs covers them all.</para></summary>
public static class WebGpuProbe
{
    /// <summary><c>BDV_WEBGPU_FORCE_FAIL</c>, lower case (null when unset).</summary>
    public static string? ForcedFailure
    {
        get
        {
            var f = Environment.GetEnvironmentVariable("BDV_WEBGPU_FORCE_FAIL")?.Trim().ToLowerInvariant();
            return string.IsNullOrEmpty(f) || f is "0" or "off" or "none" ? null : f;
        }
    }

    /// <summary>While an automatic start probes: wgpu's own adapter / device request messages are not printed (the one
    /// "[webgpu] unavailable" line quotes them).</summary>
    public static volatile bool Quiet;

    /// <summary>Create the engine's WebGPU device, checking every stage (see the class summary). Throws
    /// <see cref="WebGpuUnavailableException"/>. <paramref name="probeSurface"/>: also prove a window surface works (macOS).</summary>
    public static WgpuDevice CreateDevice(bool probeSurface)
    {
        LoadLibrary();
        try
        {
            return WgpuDevice.CreateProbed(probeSurface);
        }
        catch (WebGpuUnavailableException) { throw; }
        catch (Exception e) { throw new WebGpuUnavailableException("device", e.Message, inner: e); }
    }

    /// <summary>Load wgpu-native and check it is usable by these bindings.</summary>
    public static void LoadLibrary()
    {
        if (ForcedFailure == "library")
            throw new WebGpuUnavailableException("library", "forced (BDV_WEBGPU_FORCE_FAIL=library)");
        if (ForcedFailure == "nobinary")
            throw new WebGpuUnavailableException("library", "forced (BDV_WEBGPU_FORCE_FAIL=nobinary)", silent: true);
        try
        {
            WgpuLibrary.EnsureLoaded();
        }
        catch (WgpuLibraryNotFoundException e)
        {
            // no binary for this OS at all (natives/ holds macOS arm64 only): GL, silently — unless BDV_WGPU_LIB asked for one
            throw new WebGpuUnavailableException("library", "no wgpu-native library for this platform", silent: true, inner: e);
        }
        catch (Exception e)
        {
            string msg = FirstLine(e.Message);
            // a binary for another CPU (e.g. the arm64 dylib on an Intel Mac) is "no binary for this platform" too
            bool otherArch = e is BadImageFormatException || msg.Contains("incompatible architecture", StringComparison.OrdinalIgnoreCase);
            throw new WebGpuUnavailableException("library", otherArch ? "no wgpu-native library for this CPU" : msg, silent: otherArch, inner: e);
        }
        if (WgpuLibrary.Missing.Count > 0)
            throw new WebGpuUnavailableException("library", $"{WgpuLibrary.Path} lacks {WgpuLibrary.Missing.Count} entry points ({string.Join(", ", WgpuLibrary.Missing.Take(4))}{(WgpuLibrary.Missing.Count > 4 ? ", …" : "")})");
        int major = int.TryParse(WgpuLibrary.Version.Split('.')[0], out var m) ? m : -1;
        if (major != WgpuLibrary.BindingsMajor)
            throw new WebGpuUnavailableException("library", $"wgpu-native {(WgpuLibrary.Version.Length > 0 ? WgpuLibrary.Version : "of unknown version")} at {WgpuLibrary.Path}; the bindings are for v{WgpuLibrary.BindingsMajor}");
    }

    /// <summary>The limits the engine's frame relies on: WebGPU's core defaults for what it uses (texture size, bind groups,
    /// vertex inputs, bindings per stage, uniform block size, compute). Null when the adapter meets them all.</summary>
    internal static string? MissingLimits(in WGPULimits l)
    {
        var lack = new List<string>();
        void Need(string name, ulong have, ulong want)
        {
            if (have < want)
                lack.Add($"{name} {have} < {want}");
        }
        Need("maxTextureDimension2D", l.MaxTextureDimension2D, 8192);
        Need("maxBindGroups", l.MaxBindGroups, 4);
        Need("maxColorAttachments", l.MaxColorAttachments, 4);
        Need("maxVertexBuffers", l.MaxVertexBuffers, 8);
        Need("maxVertexAttributes", l.MaxVertexAttributes, 16);
        // [integration] WebGPU's defaults (what GL 4.1 also guarantees): the engine's frame variants keep every program within
        // them by design; the device then requests the adapter's real limits (WgpuDevice: `required = sup`, Apple GPUs 128
        // sampled textures per stage) and the frame's textures share two samplers, so WebGPU programs may go past 16 textures
        Need("maxSampledTexturesPerShaderStage", l.MaxSampledTexturesPerShaderStage, 16);
        Need("maxSamplersPerShaderStage", l.MaxSamplersPerShaderStage, 16);
        Need("maxStorageBuffersPerShaderStage", l.MaxStorageBuffersPerShaderStage, 8);
        Need("maxUniformBuffersPerShaderStage", l.MaxUniformBuffersPerShaderStage, 12);
        Need("maxUniformBufferBindingSize", l.MaxUniformBufferBindingSize, 65536);
        Need("maxComputeInvocationsPerWorkgroup", l.MaxComputeInvocationsPerWorkgroup, 256);
        return lack.Count == 0 ? null : "the adapter's limits are below the engine's needs: " + string.Join(", ", lack);
    }

    private static string FirstLine(string s)
    {
        int i = s.IndexOf('\n');
        return (i >= 0 ? s[..i] : s).Trim();
    }
}
