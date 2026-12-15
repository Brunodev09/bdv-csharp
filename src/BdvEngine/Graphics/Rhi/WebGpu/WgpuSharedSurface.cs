using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BdvEngine.Rhi.WebGpu.Native;

namespace BdvEngine.Rhi.WebGpu;

/// <summary>[wave 4] Zero-readback present for hosted WebGPU runs (the editor host / a visible live host, macOS): frames reach
/// the host's shared IOSurface on the GPU, and the host's GL window shows it without a copy (tools/Live/SharedSurface.cs) —
/// the path GL runs have always used, without the 58 MB readback + upload per 4800×3040 frame.
///
/// <para>wgpu can't render into an IOSurface (wgpu-native v29 has no texture import) and doesn't expose its Metal command
/// queue (<c>wgpuQueueGetNativeMetalCommandQueue</c> logs "not available in current wgpu-hal version"), but it does expose
/// its <c>MTLDevice</c> and each texture's <c>MTLTexture</c>. So, with nothing on the main thread that waits for the GPU:</para>
/// <list type="number">
/// <item>at the end of each frame a wgpu pass copies the GL-oriented RGBA back buffer texel for texel (textureLoad: no flip,
/// no filtering) into a free BGRA staging texture of a ring of four (the IOSurface's byte order, which GL reads as
/// <c>GL_BGRA</c> / <c>UNSIGNED_INT_8_8_8_8_REV</c>, rows bottom-up like the back buffer); after the submit,
/// <c>wgpuQueueOnSubmittedWorkDone</c> marks that slot when the frame has finished on the GPU;</item>
/// <item>each frame, the newest finished slot is blitted into an <c>MTLTexture</c> made on the IOSurface
/// (<c>newTextureWithDescriptor:iosurface:plane:</c>) on the engine's own Metal queue, then <c>waitUntilScheduled</c>
/// (queued on the GPU before the host's GL context samples the IOSurface; cross-API IOSurface access is then ordered by
/// the driver, as for GL runs, whose context renders into the surface and only flushes). Two queues share no hazard
/// tracking, so the order between wgpu's frame and the blit is that completion mark, and a slot is reused only once its
/// blit's command buffer reports completion (checked, never waited for);</item>
/// <item>the host is told the surface is bound only after the first blit (no uninitialised frame on screen).</item>
/// </list>
/// <para>The window shows the newest frame the GPU has finished: the previous one, or the one before when the frame is
/// GPU-bound (one or two frames of latency). Four slots, because with three a GPU-bound editor (Starter at 4800×3040)
/// found no free slot every other frame and the window showed half the frames; with four it skips none. A frame is
/// skipped, never waited for, when the GPU is further behind still. Memory: 4 × width × height × 4 bytes (76 MB at
/// 2940×1616, 233 MB at 4800×3040). <c>BDV_HOSTED_SURFACE_WAIT=completed</c> waits for each blit to complete instead of
/// scheduling (A/B). <c>BDV_EDITOR_SURFACE=0</c> (host) turns shared surfaces off.</para></summary>
public sealed unsafe class WgpuSharedSurface : IDisposable
{
    private const int Slots = 4;
    private enum SlotState
    {
        Free, Encoded, InFlight, Blitting
    }

    private readonly WgpuDevice _d;
    private readonly nint _mtlDevice;
    private nint _queue;                                   // our MTLCommandQueue (owned)
    private nint _ioTex;                                   // id<MTLTexture> on the IOSurface (owned; it retains the surface)
    private readonly WgpuTexture?[] _bgra = new WgpuTexture?[Slots];
    private readonly nint[] _bgraMtl = new nint[Slots];    // borrowed id<MTLTexture> of each staging texture
    private readonly SlotState[] _state = new SlotState[Slots];
    private readonly long[] _seq = new long[Slots];        // frame sequence written into each slot
    private readonly nint[] _blitCb = new nint[Slots];     // retained id<MTLCommandBuffer> of the blit reading the slot
    private long* _done;                                   // native: per slot, the sequence the GPU has finished (callbacks write it)
    private int _outstanding;                              // work-done callbacks not delivered yet
    private long _frameSeq;
    private int _encoded = -1;
    private GpuShaderModule? _vs, _fs;
    private GpuBindGroupLayout? _bgl;
    private GpuPipelineLayout? _pl;
    private GpuRenderPipeline? _pipe;
    private GpuTextureView? _srcView;
    private GpuBindGroup? _group;
    private GCHandle _self;
    private static readonly bool WaitCompleted = Environment.GetEnvironmentVariable("BDV_HOSTED_SURFACE_WAIT") == "completed";

    /// <summary>The IOSurface frames land in (zero when none is bound).</summary>
    public IntPtr Surface
    {
        get; private set;
    }
    public int Width
    {
        get; private set;
    }
    public int Height
    {
        get; private set;
    }
    /// <summary>The IOSurface holds a frame (the host may show it).</summary>
    public bool HasFrame
    {
        get; private set;
    }
    /// <summary>Main-thread milliseconds of the last <see cref="Publish"/> (the blit's commit + schedule wait).</summary>
    public double LastPublishMs
    {
        get; private set;
    }
    internal string DebugState()
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < Slots; i++)
            sb.Append($"[{_state[i]} seq={_seq[i]} done={(_done != null ? _done[i] : -1)} cb={(_blitCb[i] != 0 ? (long)Mtl.Send(_blitCb[i], "status") : -1)}]");
        sb.Append($" outstanding={_outstanding}");
        return sb.ToString();
    }
    /// <summary>Frames not shown because no staging slot was free (the GPU was more than two frames behind).</summary>
    public long SkippedFrames
    {
        get; private set;
    }

    private const string Wgsl = @"
@group(0) @binding(0) var src: texture_2d<f32>;
@vertex fn vs(@builtin(vertex_index) i: u32) -> @builtin(position) vec4<f32> {
    let p = vec2<f32>(f32((i << 1u) & 2u), f32(i & 2u));
    return vec4<f32>(p * 2.0 - 1.0, 0.0, 1.0);
}
// texel (x, y) of the target = texel (x, y) of the source: an exact copy in memory order (no flip, no filtering)
@fragment fn fs(@builtin(position) p: vec4<f32>) -> @location(0) vec4<f32> { return textureLoad(src, vec2<i32>(p.xy), 0); }
";

    private WgpuSharedSurface(WgpuDevice d, nint device, nint queue)
    {
        _d = d;
        _mtlDevice = device;
        _queue = queue;
        _done = (long*)NativeMemory.AllocZeroed((nuint)(Slots * sizeof(long)));
        _self = GCHandle.Alloc(this, GCHandleType.Weak);   // weak: a late callback must never keep a hosted run's engine copy alive
    }

    /// <summary>A shared-surface presenter for <paramref name="d"/>, or null when this isn't macOS / Metal or wgpu-native
    /// lacks the Metal accessors.</summary>
    public static WgpuSharedSurface? TryCreate(WgpuDevice d)
    {
        if (!OperatingSystem.IsMacOS() || Environment.GetEnvironmentVariable("BDV_EDITOR_SURFACE") == "0")
            return null;
        if (Wgpu.DeviceGetNativeMetalDevice == null || Wgpu.TextureGetNativeMetalTexture == null)
            return null;
        nint dev = (nint)Wgpu.DeviceGetNativeMetalDevice(d.Device);
        if (dev == 0)
            return null;
        nint queue = Mtl.Send(dev, "newCommandQueue");
        return queue == 0 ? null : new WgpuSharedSurface(d, dev, queue);
    }

    /// <summary>Make <paramref name="surface"/> (a BGRA IOSurface of <paramref name="w"/>×<paramref name="h"/>) the target.
    /// False when Metal refuses it (the caller presents by readback then). Zero unbinds.</summary>
    public bool Bind(IntPtr surface, int w, int h)
    {
        if (surface == Surface && w == Width && h == Height && (surface == 0 || _ioTex != 0))
            return surface != 0;
        Unbind();
        if (surface == 0 || w <= 0 || h <= 0)
            return false;
        nint pool = Mtl.PoolPush();
        try
        {
            // MTLPixelFormatBGRA8Unorm (80), usage ShaderRead | RenderTarget, storage Shared (IOSurface textures are linear)
            nint desc = Mtl.Desc2D(80, (nuint)w, (nuint)h);
            if (desc == 0)
                return false;
            Mtl.SetNUInt(desc, "setUsage:", 1 | 4);
            Mtl.SetNUInt(desc, "setStorageMode:", 0);
            _ioTex = Mtl.NewTextureOnSurface(_mtlDevice, desc, surface);
            if (_ioTex == 0)
            {
                Mtl.SetNUInt(desc, "setStorageMode:", 1);   // Managed (Intel Macs)
                _ioTex = Mtl.NewTextureOnSurface(_mtlDevice, desc, surface);
            }
        }
        finally { Mtl.PoolPop(pool); }
        if (_ioTex == 0)
        {
            Console.Error.WriteLine("[webgpu] shared surface: Metal could not wrap the host's IOSurface — presenting by readback");
            return false;
        }
        for (int i = 0; i < Slots; i++)
        {
            _bgra[i] = (WgpuTexture)_d.CreateTexture(TextureDesc.D2(w, h, GpuFormat.Bgra8Unorm, TextureUsage.RenderTarget | TextureUsage.CopySrc, label: "hosted.surface.bgra"));
            _bgraMtl[i] = (nint)Wgpu.TextureGetNativeMetalTexture(_bgra[i]!.Handle);
            if (_bgraMtl[i] == 0)
            {
                Unbind();
                return false;
            }
        }
        Surface = surface;
        Width = w;
        Height = h;
        return true;
    }

    /// <summary>Record this frame's copy of <paramref name="source"/> (the GL-oriented RGBA back buffer, same size) into a free
    /// staging slot. False (nothing recorded) when nothing is bound, the sizes differ or every slot is busy.</summary>
    public bool Encode(GpuCommandEncoder enc, GpuTexture source)
    {
        _encoded = -1;
        if (_ioTex == 0 || source.Width != Width || source.Height != Height)
            return false;
        RetireBlits();
        int slot = Array.IndexOf(_state, SlotState.Free);
        if (slot < 0 || _bgra[slot] is not { } target)
        {
            SkippedFrames++;
            return false;
        }
        if (_pipe == null)
        {
            _vs = _d.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Vertex, Wgsl = Wgsl, EntryPoint = "vs", Label = "hosted.surface.vs" });
            _fs = _d.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Fragment, Wgsl = Wgsl, EntryPoint = "fs", Label = "hosted.surface.fs" });
            _bgl = _d.CreateBindGroupLayout(new BindGroupLayoutDesc { Entries = new[] { BindGroupLayoutEntry.Texture(0, ShaderStage.Fragment, TextureSampleType.UnfilterableFloat) } });
            _pl = _d.CreatePipelineLayout(_bgl);
            _pipe = _d.CreateRenderPipeline(new RenderPipelineDesc
            {
                Layout = _pl,
                Vertex = _vs,
                Fragment = _fs,
                Cull = CullMode.None,
                ColorTargets = new[] { new ColorTargetState(GpuFormat.Bgra8Unorm) },
                Label = "hosted.surface",
            });
        }
        if (_group == null || !ReferenceEquals(_srcView, source.View))
        {
            _group?.Dispose();
            _srcView = source.View;
            _group = _d.CreateBindGroup(new BindGroupDesc { Layout = _bgl!, Entries = new[] { BindGroupEntry.Tex(0, source.View) } });
        }
        var pass = enc.BeginRenderPass(new RenderPassDesc { Color = new[] { new ColorAttachment(target.View, LoadAction.Clear) } });
        pass.SetPipeline(_pipe);
        pass.SetBindGroup(0, _group);
        pass.Draw(3);
        pass.End();
        _state[slot] = SlotState.Encoded;
        _encoded = slot;
        return true;
    }

    /// <summary>After the frame's submit: mark its slot in flight (the GPU reports when it is done) and blit the newest
    /// finished frame into the IOSurface. Never waits for the GPU. True when the IOSurface received a frame.</summary>
    public bool Publish()
    {
        if (_ioTex == 0)
            return false;
        long t0 = Stopwatch.GetTimestamp();
        if (_encoded >= 0)
        {
            int slot = _encoded;
            _encoded = -1;
            _seq[slot] = ++_frameSeq;
            _state[slot] = SlotState.InFlight;
            Interlocked.Increment(ref _outstanding);
            var cb = new WGPUQueueWorkDoneCallbackInfo
            {
                Mode = WGPUCallbackMode.AllowSpontaneous,
                Callback = &OnWorkDone,
                Userdata1 = (void*)GCHandle.ToIntPtr(_self),
                Userdata2 = (void*)(((long)slot << 48) | _frameSeq),
            };
            Wgpu.QueueOnSubmittedWorkDone(_d.Queue, cb);
        }
        // the newest frame the GPU has finished (older finished ones are superseded: their slots go back to the ring);
        // a non-blocking poll first delivers the completions that came in since the last frame
        Wgpu.DevicePoll(_d.Device, false, null);
        int best = -1;
        for (int i = 0; i < Slots; i++)
            if (_state[i] == SlotState.InFlight && Volatile.Read(ref _done[i]) >= _seq[i] && (best < 0 || _seq[i] > _seq[best]))
                best = i;
        bool published = false;
        if (best >= 0)
        {
            for (int i = 0; i < Slots; i++)
                if (i != best && _state[i] == SlotState.InFlight && Volatile.Read(ref _done[i]) >= _seq[i] && _seq[i] < _seq[best])
                    _state[i] = SlotState.Free;
            nint pool = Mtl.PoolPush();
            try
            {
                nint cmd = Mtl.Send(_queue, "commandBuffer");
                nint blit = cmd == 0 ? 0 : Mtl.Send(cmd, "blitCommandEncoder");
                if (blit != 0)
                {
                    Mtl.Copy(blit, _bgraMtl[best], _ioTex);
                    Mtl.Send(blit, "endEncoding");
                    Mtl.Send(cmd, "commit");
                    Mtl.Send(cmd, WaitCompleted ? "waitUntilCompleted" : "waitUntilScheduled");
                    _blitCb[best] = Mtl.Send(cmd, "retain");
                    _state[best] = SlotState.Blitting;
                    published = HasFrame = true;
                }
                else
                    _state[best] = SlotState.Free;
            }
            finally { Mtl.PoolPop(pool); }
        }
        LastPublishMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        return published;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnWorkDone(WGPUQueueWorkDoneStatus status, WGPUStringView message, void* ud1, void* ud2)
    {
        try
        {
            if (GCHandle.FromIntPtr((nint)ud1).Target is not WgpuSharedSurface s)
                return;
            long v = (long)ud2;
            int slot = (int)(v >> 48);
            long seq = v & 0xFFFF_FFFF_FFFFL;
            if (s._done != null && slot is >= 0 and < Slots)
                Volatile.Write(ref s._done[slot], seq);   // also on CallbackCancelled: nothing waits on it then
            Interlocked.Decrement(ref s._outstanding);
        }
        catch { /* never throw into native code */ }
    }

    /// <summary>Slots whose blit has completed go back to the ring (a status check: never a wait).</summary>
    private void RetireBlits(bool wait = false)
    {
        for (int i = 0; i < Slots; i++)
        {
            if (_state[i] != SlotState.Blitting || _blitCb[i] == 0)
                continue;
            if (wait)
                Mtl.Send(_blitCb[i], "waitUntilCompleted");
            else if ((long)Mtl.Send(_blitCb[i], "status") < 4)
                continue;   // MTLCommandBufferStatusCompleted = 4 (Error = 5)
            Mtl.Release(_blitCb[i]);
            _blitCb[i] = 0;
            _state[i] = SlotState.Free;
        }
    }

    private void Unbind()
    {
        RetireBlits(wait: true);
        if (_ioTex != 0)
        {
            Mtl.Release(_ioTex);
            _ioTex = 0;
        }
        _group?.Dispose();
        _group = null;
        _srcView = null;
        for (int i = 0; i < Slots; i++)
        {
            // a slot still in flight keeps its wgpu texture alive through wgpu's own tracking; its callback only writes _done
            _bgra[i]?.Dispose();
            _bgra[i] = null;
            _bgraMtl[i] = 0;
            _state[i] = SlotState.Free;
            _seq[i] = 0;
            if (_done != null)
                _done[i] = 0;
        }
        Surface = 0;
        Width = Height = 0;
        _encoded = -1;
        HasFrame = false;
    }

    public void Dispose()
    {
        Unbind();
        _pipe?.Dispose();
        _pl?.Dispose();
        _bgl?.Dispose();
        _vs?.Dispose();
        _fs?.Dispose();
        _pipe = null;
        _pl = null;
        _bgl = null;
        _vs = _fs = null;
        if (_queue != 0)
        {
            Mtl.Release(_queue);
            _queue = 0;
        }
        // a work-done callback still to come would write into _done: keep it (and the handle) then — 24 bytes
        if (Volatile.Read(ref _outstanding) == 0)
        {
            if (_done != null)
            {
                NativeMemory.Free(_done);
                _done = null;
            }
            if (_self.IsAllocated)
                _self.Free();
        }
    }

    /// <summary>The Objective-C messages the shared surface sends (Metal + an autorelease pool around each use: command
    /// buffers and encoders are autoreleased, and the engine's thread has no pool of its own).</summary>
    private static class Mtl
    {
        private const string Lib = "/usr/lib/libobjc.A.dylib";
        [DllImport(Lib, EntryPoint = "objc_getClass")] private static extern nint GetClass(string name);
        [DllImport(Lib, EntryPoint = "sel_registerName")] private static extern nint Sel(string name);
        [DllImport(Lib, EntryPoint = "objc_msgSend")] private static extern nint Msg(nint receiver, nint selector);
        [DllImport(Lib, EntryPoint = "objc_msgSend")] private static extern void MsgNUInt(nint receiver, nint selector, nuint a);
        [DllImport(Lib, EntryPoint = "objc_msgSend")] private static extern void MsgPtrPtr(nint receiver, nint selector, nint a, nint b);
        [DllImport(Lib, EntryPoint = "objc_msgSend")] private static extern nint MsgDesc(nint receiver, nint selector, nuint format, nuint w, nuint h, byte mipmapped);
        [DllImport(Lib, EntryPoint = "objc_msgSend")] private static extern nint MsgSurface(nint receiver, nint selector, nint desc, nint surface, nuint plane);
        [DllImport(Lib, EntryPoint = "objc_autoreleasePoolPush")] public static extern nint PoolPush();
        [DllImport(Lib, EntryPoint = "objc_autoreleasePoolPop")] public static extern void PoolPop(nint pool);

        private static readonly Dictionary<string, nint> Sels = new();
        private static nint S(string name)
        {
            lock (Sels)
            {
                if (!Sels.TryGetValue(name, out var s))
                    Sels[name] = s = Sel(name);
                return s;
            }
        }

        public static nint Send(nint obj, string sel) => Msg(obj, S(sel));
        public static void SetNUInt(nint obj, string sel, nuint v) => MsgNUInt(obj, S(sel), v);
        public static void Release(nint obj)
        {
            if (obj != 0)
                Msg(obj, S("release"));
        }
        public static nint Desc2D(nuint format, nuint w, nuint h)
        {
            nint cls = GetClass("MTLTextureDescriptor");
            return cls == 0 ? 0 : MsgDesc(cls, S("texture2DDescriptorWithPixelFormat:width:height:mipmapped:"), format, w, h, 0);
        }
        public static nint NewTextureOnSurface(nint device, nint desc, nint surface)
            => MsgSurface(device, S("newTextureWithDescriptor:iosurface:plane:"), desc, surface, 0);
        public static void Copy(nint blit, nint src, nint dst) => MsgPtrPtr(blit, S("copyFromTexture:toTexture:"), src, dst);
    }
}
