using System.Numerics;
using System.Runtime.CompilerServices;
using BdvEngine.Rhi.Shaders;
using Silk.NET.OpenGL;

namespace BdvEngine.Rhi;

// [webgpu] Phase B: the engine's GL 4.1 programming model on the RHI. The engine's renderer (MeshRenderer, Texture, Mesh,
// Framebuffer, ShadowMap, Snapshot, PostProcess, …) talks to a GL-shaped context (GfxContext, Gfx.Ctx); on the GL backend it
// forwards to OpenGL unchanged, on WebGPU it lands here. RhiGl keeps GL's objects and state — texture / buffer / vertex-array /
// framebuffer / renderbuffer names, the bound units, blend / depth / cull / mask / viewport / scissor state, clears — and turns
// draws into RHI render passes, pipelines (from the state at draw time, cached per program) and bind groups:
//
//  * Render passes open lazily at the first draw into a target and close when the target changes, on a readback or at the end
//    of the frame. glClear before the first draw becomes the pass's load op; a clear after draws ends the pass.
//  * Programs are Shader objects: Shader.Use() → UseProgram; their uniforms live in GpuGlslProgram's CPU blocks.
//  * Buffers follow GL's orphaning: BufferData on a buffer the open encoder already uses gets fresh storage; a BufferSubData /
//    TexSubImage on a resource the open encoder uses submits the encoder first (GL: earlier draws see the old data).
//  * Textures are GpuTextures (all GL formats the engine uses; RGB is stored as RGBA, float data into half-float formats is
//    converted); glGenerateMipmap grows the mip chain and fills it with a blit chain (RhiMipmaps). Sampler state lives on the
//    texture object, as in GL, and maps to a cached GpuSampler.
//  * Image orientation is GL's (row 0 = bottom) on both backends (docs/WEBGPU.md §2), so uploads, render targets, viewports
//    and glReadPixels need no flips.
// Everything here talks to the RHI interface only (no backend-specific calls). See docs/WEBGPU.md, "Phase B".
public sealed partial class RhiGl : IDisposable
{
    public GpuDevice Device
    {
        get;
    }
    /// <summary>Per-submission uniform memory for every GpuGlslProgram drawn through this context.</summary>
    public UniformRing Ring
    {
        get;
    }
    /// <summary>GL's texture units (what each program's sampler uniforms read).</summary>
    public GpuTextureUnits Units { get; } = new();
    /// <summary>Bumped at every submit: "used by the open encoder" means UsedSerial == Serial.</summary>
    public long Serial { get; private set; } = 1;
    /// <summary>Draws issued (all passes) since creation, and submits.</summary>
    public long DrawCount
    {
        get; private set;
    }
    public long SubmitCount
    {
        get; private set;
    }
    /// <summary>[wave 3 perf] Passes recorded (render passes through the context + passes counted by EncoderForPass).</summary>
    public long PassCount
    {
        get; private set;
    }
    /// <summary>Encoder submits forced by an update of a resource the open encoder still reads (GL ordering).</summary>
    public long HazardFlushes
    {
        get; private set;
    }

    private long _ringFrame;
    /// <summary>The uniform ring's frame stamp (GpuGlslProgram.Bind re-sends blocks when it changes).</summary>
    internal long RingFrame => _ringFrame;
    internal bool Float32Filterable => Device.Caps.Float32Filterable;
    private GpuCommandEncoder? _enc;
    private GpuRenderPass? _pass;
    private int _passDraws;
    private readonly List<IDisposable> _graveyard = new();

    public RhiGl(GpuDevice device)
    {
        Device = device;
        Ring = new UniformRing(device, 8 << 20);
        _transient = new TransientVertexRing(device);
        _textures[0] = null;
        _vaos[0] = _defaultVao = new GlVao(0);
        _fbos[0] = null;
        _mips = new RhiMipmaps(this);
    }

    // ── frame / submission ──────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>The encoder draws are recorded into (created on demand). Ends the open render pass: callers record their
    /// own passes / copies (ImGui, presenters) and the next GL draw reopens the target with Load.</summary>
    public GpuCommandEncoder Encoder
    {
        get
        {
            ResolvePendingClears();
            EndPass();
            return _enc ??= Device.CreateCommandEncoder("gl");
        }
    }

    private GpuCommandEncoder Enc => _enc ??= Device.CreateCommandEncoder("gl");

    /// <summary>Set the default framebuffer (name 0): the engine's back buffer for this frame.</summary>
    public void SetDefaultFramebuffer(GpuTexture color, GpuTexture? depth)
    {
        if (ReferenceEquals(_defaultColor, color) && ReferenceEquals(_defaultDepth, depth))
            return;
        if (_drawFbo == 0)
        {
            ResolvePendingClears();
            EndPass();
        }
        _defaultColor = color;
        _defaultDepth = depth;
        _defaultColorView = color.View;
        _defaultDepthView = depth?.View;
        _targetVersion++;
    }

    /// <summary>Submit everything recorded so far (clears that never met a draw included).</summary>
    public void Flush()
    {
        ResolvePendingClears();
        EndPass();
        Submit();
    }

    /// <summary>[wave 3] <see cref="Flush"/>, with the Finish + Submit of the open encoder handed to the submission thread when
    /// async submission is available (RhiGl.Async.cs): the end of a frame, overlapping the surface acquire / frame pacing.
    /// The next submit, readback or <see cref="FinishPending"/> waits for it, so ordering is unchanged; code that talks to
    /// the device directly afterwards (a readback through <see cref="GpuDevice"/>) must call <see cref="FinishPending"/>.</summary>
    public void FlushAsync()
    {
        ResolvePendingClears();
        EndPass();
        Submit(async: true);
    }

    /// <summary>[wave 3] Wait until the encoders handed to the submission thread are submitted.</summary>
    public void FinishPending() => WaitPending();

    /// <summary>Passes recorded into the open encoder. wgpu 0.19 on Metal opens one MTLCommandBuffer per pass and Metal blocks
    /// creating more than 64 uncommitted ones (a deadlock: a game generating mips for hundreds of textures at load) — so the
    /// encoder is submitted after <see cref="MaxPassesPerEncoder"/> passes.</summary>
    private int _encPasses;
    internal const int MaxPassesPerEncoder = 24;

    /// <summary>Count a pass about to be recorded outside <see cref="EnsurePass"/> (mips, blits, copies); submits first when
    /// the encoder is full. Returns the encoder to record into. Call with no GL pass open.</summary>
    internal GpuCommandEncoder EncoderForPass()
    {
        if (_encPasses >= MaxPassesPerEncoder && _pass == null)
            Submit(async: true);
        _encPasses++;
        PassCount++;
        _encCost += 8;
        return Enc;
    }

    /// <summary>Submit the open encoder. [wave 3 perf] <paramref name="async"/>: Finish + Submit on the submission thread
    /// (RhiGl.Async.cs) — only at a pass boundary inside a frame; every other submit is synchronous and first waits for it.</summary>
    private void Submit(bool async = false)
    {
        CheckThread();   // [malleus-perf]
        // [malleus-perf] never submit an encoder while a pass recorded outside the context (a compute pass, a mip / blit
        // pass, ImGui, a presenter) is still open on it: wgpu rejects the Finish, and the Submit of the rejected buffer
        // aborts the process ("Encoder is locked by a previously created render/compute pass" — the intermittent MALLEUS
        // crash: an asynchronous split happened inside such a pass whenever the submission thread was idle at that moment).
        // A split is only an optimisation: skip it. A synchronous submit there is a caller bug: name it.
        if (_enc != null && _enc.PassOpen)
        {
            if (async)
            {
                ReportSplitInPass();
                return;
            }
            ReportSubmitInPass();
        }
        // [wave 3 perf] submissions in order; nothing lands under an encoder in flight: a synchronous submit waits for every
        // job, an asynchronous one only when the worker can't take another (RhiGl.Async.cs)
        if (!async || !PendingIdle())
            WaitPending();
        if (_enc == null)
        {
            SubmitUploads();
            return;
        }   // [wave 3 perf] arena uploads with no encoder
        _encPasses = 0;
        _encCost = 0;
        if (_transientBufs.Count > 0)
            RecordTransientCopies(_enc);
        // [wyrdmark-perf-render] with the upload belt the uniform ring and the multi-draw args are arena uploads (no queue write
        // of their own); the same bytes, landing in the same place: before the encoder's commands
        if (BeltOn)
        {
            Upload(Ring.Buffer, 0, Ring.PendingBytes);
            if (_indirect != null)
                Upload(_indirect.Buffer, 0, _indirect.PendingBytes);
        }
        else
        {
            Ring.Flush();
            _indirect?.Flush();
        }
        // [wave 3 perf] a timestamp resolve goes out synchronously (its readback is mapped right after the submit; encoders
        // that only write timestamps may go async); a ring about to be replaced must not be under an encoder in flight
        bool askedAsync = async;   // [mal1211-verse impostor-mips] diagnostics
        async &= !TimestampsBlockAsync && AsyncAvailable && !Ring.Overflowed && !(_indirect?.Overflowed ?? false);
        bool forced = false;   // [mal1211-verse impostor-mips] BDV_GPU_TALLY_FORCESYNC=N (tally runs only, a test of the rule below): every Nth async split made while an encoder is in flight goes out synchronously — the downgrade above, on demand
        if (ForceSyncEvery > 0 && async && _pendingActive && JobsInFlight > 0 && ++_forceSyncN % ForceSyncEvery == 0)
            async = !(forced = true);
        if (askedAsync && !async && _pendingActive && BdvEngine.Rhi.WebGpu.GpuTally.On)   // [mal1211-verse impostor-mips] (BDV_GPU_TALLY) a split asked as async goes out synchronously while encoders are in flight
            Console.Error.WriteLine($"[gpu-tally] ASYNC->SYNC submit with {JobsInFlight} encoder(s) still in flight ({(forced ? "forced, " : "")}timestamps {TimestampsBlockAsync}, ring {Ring.Overflowed}, indirect {_indirect?.Overflowed ?? false}; graveyard {_graveyard.Count}): waiting for them first");
        if (!async) WaitPending();   // [mal1211-verse impostor-mips] a split downgraded to sync after the wait was skipped: never submit ahead of a queued encoder (it would also free what that encoder uses)
        ResolveTimestamps(_enc);   // [wave 3] GPU timer queries of this encoder (RhiGl.Wave3.cs)
        // [wave 3 perf] the upload arena's copies go in their own command buffer, ahead of the encoder's
        if (async)
            StartAsync(_enc, TakeUploadJob());
        else if (TakeUploads() is { } up)
        {
            _submitPair[0] = up;
            _submitPair[1] = _enc.Finish();
            Device.Submit(_submitPair);
            _submitPair[0] = _submitPair[1] = null!;
            RecallTaken();
        }
        else
            Device.Submit(_enc.Finish());
        _enc = null;
        SubmitCount++;
        ReadTimestamps();          // [wave 3]
        Ring.NextFrame();
        _ringFrame++;
        Serial++;
        PromoteTransientBuffers();
        _transient.Reset();
        _indirect?.Reset();
        DrainGraveyard();
    }

    // [malleus-witches] The graveyard is drained by swapping it out: a disposal may bury more (re-entrancy) and Bury may be
    // called from another thread — iterating the live list threw "Collection was modified" (a whole run crashed while a
    // witch's hex models and deed props were dropped). Items buried during the drain are disposed in the same drain.
    private readonly List<IDisposable> _graveDrain = new();
    private static readonly int ForceSyncEvery = BdvEngine.Rhi.WebGpu.GpuTally.On && int.TryParse(Environment.GetEnvironmentVariable("BDV_GPU_TALLY_FORCESYNC"), out var fs) ? fs : 0;   // [mal1211-verse impostor-mips] (see Submit)
    private int _forceSyncN;   // [mal1211-verse impostor-mips]
    private void DrainGraveyard()
    {
        while (true)
        {
            lock (_graveyard)
            {
                if (_graveyard.Count == 0)
                    return;
                _graveDrain.AddRange(_graveyard);
                _graveyard.Clear();
            }
            foreach (var g in _graveDrain)
                g.Dispose();
            _graveDrain.Clear();
        }
    }

    private readonly GpuCommandBuffer[] _submitPair = new GpuCommandBuffer[2];   // [wave 3 perf]

    // ── [malleus-perf] asynchronous pipeline creation (loading screens) ──
    /// <summary>[malleus-perf] Create missing pipelines on worker threads, in parallel, and skip the draws that need them until
    /// they exist — for frames nobody sees (a loading screen over the world): a cold Metal shader cache compiles a few
    /// hundred pipelines one after the other on the main thread otherwise (9–98 s on a busy machine). Applies inside
    /// <see cref="BeginDeferrable"/> scopes only (the frame graph's passes) and never inside <see cref="BeginSync"/> ones
    /// (one-shot bakes: render targets, probes, full-screen passes into textures). Off by default.</summary>
    public bool AsyncPipelines
    {
        get; set;
    }
    /// <summary>[malleus-perf] Draws skipped because their pipeline was still being created.</summary>
    public long DeferredDraws
    {
        get; private set;
    }
    /// <summary>[malleus-perf] Pipelines being created on worker threads.</summary>
    public static int PendingPipelines => Shaders.GpuGlslProgram.PendingPipelines;
    private int _deferrableDepth, _syncDepth;
    /// <summary>[malleus-perf] Draws until <see cref="EndDeferrable"/> may be skipped while their pipeline is created
    /// (<see cref="AsyncPipelines"/>).</summary>
    public void BeginDeferrable() => _deferrableDepth++;
    public void EndDeferrable() => _deferrableDepth = Math.Max(0, _deferrableDepth - 1);
    /// <summary>[malleus-perf] Draws until <see cref="EndSync"/> always draw (their pipelines are created at once).</summary>
    public void BeginSync() => _syncDepth++;
    public void EndSync() => _syncDepth = Math.Max(0, _syncDepth - 1);

    // ── [malleus-perf] recording guards ──
    private readonly int _ownerThread = Environment.CurrentManagedThreadId;
    private int _offThreadReports, _inPassReports;
    /// <summary>[malleus-perf] The GL-model context records ONE command stream and is not thread-safe: every call must come
    /// from the thread that created it (the engine's main thread). A call from another thread can submit the encoder in the
    /// middle of the main thread's pass. Reported with the stack (the first few times); one thread-id compare.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void CheckThread()
    {
        if (Environment.CurrentManagedThreadId != _ownerThread)
            ReportOffThread();
    }
    /// <summary>[malleus-treebug] GL-model calls made off the main thread since start (every one, not only the reported first
    /// five): tests assert it stays 0 — an off-thread texture create raced the main thread for a recycled texture name.</summary>
    public static int OffThreadCalls => s_offThreadCalls;
    private static int s_offThreadCalls;
    private void ReportOffThread()
    {
        Interlocked.Increment(ref s_offThreadCalls);
        if (Interlocked.Increment(ref _offThreadReports) <= 5)
            Console.Error.WriteLine($"[webgpu] the GL-model context is used off its thread (thread {Environment.CurrentManagedThreadId} '{Thread.CurrentThread.Name}'): engine GPU objects must be created and updated on the main thread\n{Environment.StackTrace}");
    }
    private int _drawInPassReports;
    private void ReportDrawInPass()
    {
        if (++_drawInPassReports <= 3)
            Console.Error.WriteLine($"[webgpu] a GL-model draw / clear inside a pass recorded outside the context (skipped):\n{Environment.StackTrace}");
    }
    private int _splitInPassReports;
    /// <summary>[malleus-perf] An asynchronous split was due while a pass recorded outside the context was open (skipped:
    /// before this guard the encoder went to the submission thread with the pass open, and wgpu aborted the process).
    /// Reported once with the stack under BDV_WEBGPU_WARN_STACK=1 (the situation is now harmless).</summary>
    private void ReportSplitInPass()
    {
        if (++_splitInPassReports == 1)
            Console.WriteLine("[webgpu] asynchronous split skipped: a pass recorded outside the context is open on the encoder" + (WarnStack ? "\n" + Environment.StackTrace : ""));
    }
    private void ReportSubmitInPass()
    {
        if (++_inPassReports <= 3)
            Console.Error.WriteLine($"[webgpu] submit requested while a pass recorded outside the context is open on the encoder (a GL call inside a compute / blit pass):\n{Environment.StackTrace}");
    }

    /// <summary>End of a frame: submit, then bound the frames in flight.</summary>
    public void EndFrame(int maxInFlight = 2)
    {
        Flush();
        MarkFrameEnd();   // [wave 3] frame GPU timer
        Device.EndFrame(maxInFlight);
    }

    /// <summary>Dispose <paramref name="o"/> once the work recorded so far has been submitted.</summary>
    internal void Bury(IDisposable? o)
    {
        if (o != null)
        lock (_graveyard)
            _graveyard.Add(o);
    }   // [malleus-witches] lock (see DrainGraveyard)

    // ── state ───────────────────────────────────────────────────────────────────────────────────────────────────────

    private struct Raster
    {
        public bool Blend, DepthTest, DepthWrite, Cull, PolyOffset, Scissor;
        public BlendingFactor SrcRgb, DstRgb, SrcA, DstA;
        public BlendEquationModeEXT EqRgb, EqA;
        public DepthFunction DepthFunc;
        public TriangleFace CullFace;
        public FrontFaceDirection Front;
        public int ColorMask;
        public float PolyFactor, PolyUnits;
        public bool Wire;   // [wave 3] glPolygonMode(GL_LINE)
        public bool AlphaToCoverage;   // GL_SAMPLE_ALPHA_TO_COVERAGE (multisampled targets)
    }

    private Raster _s = new()
    {
        SrcRgb = BlendingFactor.One,
        DstRgb = BlendingFactor.Zero,
        SrcA = BlendingFactor.One,
        DstA = BlendingFactor.Zero,
        EqRgb = BlendEquationModeEXT.FuncAdd,
        EqA = BlendEquationModeEXT.FuncAdd,
        DepthFunc = DepthFunction.Less,
        DepthWrite = true,
        CullFace = TriangleFace.Back,
        Front = FrontFaceDirection.Ccw,
        ColorMask = 0xF,
    };
    private int _stateVersion = 1;
    private Vector4 _clearColor;
    private float _clearDepth = 1f;
    private (int x, int y, int w, int h) _viewport, _scissorBox;
    private Vector4 _blendColor;
    private bool _viewportSet;

    private void Changed() => _stateVersion++;
    /// <summary>[malleus-perf2] Forget the memoised pipeline (a measurement mode changed how pipelines are made).</summary>
    internal void InvalidatePipelineMemo() => _stateVersion++;

    public void Enable(EnableCap cap) => SetCap(cap, true);
    public void Disable(EnableCap cap) => SetCap(cap, false);

    private void SetCap(EnableCap cap, bool on)
    {
        switch (cap)
        {
            case EnableCap.Blend:
                if (_s.Blend != on)
                {
                    _s.Blend = on;
                    Changed();
                }
                break;
            case EnableCap.DepthTest:
                if (_s.DepthTest != on)
                {
                    _s.DepthTest = on;
                    Changed();
                }
                break;
            case EnableCap.CullFace:
                if (_s.Cull != on)
                {
                    _s.Cull = on;
                    Changed();
                }
                break;
            case EnableCap.PolygonOffsetFill:
                if (_s.PolyOffset != on)
                {
                    _s.PolyOffset = on;
                    Changed();
                }
                break;
            case EnableCap.ScissorTest:
                if (_s.Scissor != on)
                {
                    _s.Scissor = on;
                    ApplyScissor();
                }
                break;
            case EnableCap.StencilTest:
                SetStencilTest(on);
                break;
            case EnableCap.SampleAlphaToCoverage:
                if (_s.AlphaToCoverage != on)
                {
                    _s.AlphaToCoverage = on;
                    Changed();
                }
                break;
            default:
                break;   // multisample, line smooth, program point size, sRGB … : nothing to do (or unsupported)
        }
    }

    public bool IsEnabled(EnableCap cap) => cap switch
    {
        EnableCap.Blend => _s.Blend,
        EnableCap.DepthTest => _s.DepthTest,
        EnableCap.CullFace => _s.Cull,
        EnableCap.PolygonOffsetFill => _s.PolyOffset,
        EnableCap.ScissorTest => _s.Scissor,
        EnableCap.StencilTest => _stencilTest,
        EnableCap.SampleAlphaToCoverage => _s.AlphaToCoverage,
        _ => false,
    };

    public void CullFace(TriangleFace f)
    {
        if (_s.CullFace != f)
        {
            _s.CullFace = f;
            Changed();
        }
    }
    public void FrontFace(FrontFaceDirection f)
    {
        if (_s.Front != f)
        {
            _s.Front = f;
            Changed();
        }
    }
    public void DepthMask(bool on)
    {
        if (_s.DepthWrite != on)
        {
            _s.DepthWrite = on;
            Changed();
        }
    }
    public void DepthFunc(DepthFunction f)
    {
        if (_s.DepthFunc != f)
        {
            _s.DepthFunc = f;
            Changed();
        }
    }

    public void BlendFunc(BlendingFactor src, BlendingFactor dst) => BlendFuncSeparate(src, dst, src, dst);
    public void BlendFuncSeparate(BlendingFactor srcRgb, BlendingFactor dstRgb, BlendingFactor srcA, BlendingFactor dstA)
    {
        if (_s.SrcRgb == srcRgb && _s.DstRgb == dstRgb && _s.SrcA == srcA && _s.DstA == dstA)
            return;
        _s.SrcRgb = srcRgb;
        _s.DstRgb = dstRgb;
        _s.SrcA = srcA;
        _s.DstA = dstA;
        Changed();
    }
    public void BlendEquation(BlendEquationModeEXT e) => BlendEquationSeparate(e, e);
    public void BlendEquationSeparate(BlendEquationModeEXT rgb, BlendEquationModeEXT a)
    {
        if (_s.EqRgb == rgb && _s.EqA == a)
            return;
        _s.EqRgb = rgb;
        _s.EqA = a;
        Changed();
    }
    public void BlendColor(float r, float g, float b, float a)
    {
        _blendColor = new Vector4(r, g, b, a);
        _pass?.SetBlendConstant(_blendColor);
    }

    public void ColorMask(bool r, bool g, bool b, bool a)
    {
        int m = (r ? 1 : 0) | (g ? 2 : 0) | (b ? 4 : 0) | (a ? 8 : 0);
        if (_s.ColorMask != m)
        {
            _s.ColorMask = m;
            Changed();
        }
    }

    public void PolygonOffset(float factor, float units)
    {
        if (_s.PolyFactor == factor && _s.PolyUnits == units)
            return;
        _s.PolyFactor = factor;
        _s.PolyUnits = units;
        Changed();
    }

    public void ClearColor(float r, float g, float b, float a) => _clearColor = new Vector4(r, g, b, a);
    public void ClearDepth(float d) => _clearDepth = d;

    public void Viewport(int x, int y, int w, int h)
    {
        _viewport = (x, y, w, h);
        _viewportSet = true;
        if (_pass != null)
            ApplyViewport();
    }

    public void Scissor(int x, int y, int w, int h)
    {
        _scissorBox = (x, y, w, h);
        if (_pass != null)
            ApplyScissor();
    }

    public (int x, int y, int w, int h) CurrentViewport => _viewport;
    public (int x, int y, int w, int h) CurrentScissor => _scissorBox;

    // ── programs ────────────────────────────────────────────────────────────────────────────────────────────────────

    private Shader? _program;
    /// <summary>The program bound by the last <see cref="Shader.Use"/>.</summary>
    public Shader? Program => _program;
    public void UseProgram(Shader? s) => _program = s;

    // ── clears ──────────────────────────────────────────────────────────────────────────────────────────────────────

    private bool _pendingColor, _pendingDepth;
    private Vector4 _pendingColorValue;
    private float _pendingDepthValue;
    private long _pendingTarget = -1;

    public void Clear(ClearBufferMask mask)
    {
        bool color = (mask & ClearBufferMask.ColorBufferBit) != 0 && _s.ColorMask != 0;
        bool depth = (mask & ClearBufferMask.DepthBufferBit) != 0 && _s.DepthWrite;
        var t = DrawTarget();
        // [wave 3] stencil clears: the pass's stencil load op (RhiGl.Wave3.cs)
        if ((mask & ClearBufferMask.StencilBufferBit) != 0 && t.DepthFormat == GpuFormat.Depth24PlusStencil8 && (_stencilMask & 0xFF) != 0)
            ClearStencilAspect(t, color || depth);
        if (!color && !depth)
            return;
        if (t.ColorCount == 0)
            color = false;
        if (t.Depth == null)
            depth = false;
        if (!color && !depth)
            return;
        // a scissored clear, or [wave 2] a colour clear under a partial colour mask (a load op clears every channel): a quad
        if ((_s.Scissor && !ScissorCoversTarget(t)) || (color && _s.ColorMask != 0xF))
        {
            ClearRect(t, color, depth);
            return;
        }
        if (_pass != null)
        {
            // [dom-gpu] a whole-target colour clear of the target the open pass draws into, after draws: a clear quad inside
            // the pass, as GL drivers and ANGLE do, not a new pass with a clear load op (RhiGl.PassMerge.cs)
            if (MergeClearIntoPass(t, color, depth))
            {
                ClearRect(t, true, false);
                MergedClears++;
                return;
            }
            EndPass();
        }
        if (_pendingTarget != _drawFbo)
        {
            _pendingColor = _pendingDepth = false;
        }
        _pendingTarget = _drawFbo;
        if (color)
        {
            _pendingColor = true;
            _pendingColorValue = _clearColor;
        }
        if (depth)
        {
            _pendingDepth = true;
            _pendingDepthValue = _clearDepth;
        }
    }

    /// <summary>Clears issued on the current target that no draw consumed yet: run them as an empty pass.</summary>
    private void ResolvePendingClears()
    {
        if (!_pendingColor && !_pendingDepth && !_pendingStencil)
            return;   // [wave 3] + stencil
        if (_pass == null && _pendingTarget == _drawFbo)
        {
            EnsurePass();
        }
        EndPass();
        _pendingColor = _pendingDepth = false;
    }

    // ── render passes ───────────────────────────────────────────────────────────────────────────────────────────────

    private int _targetVersion = 1;
    /// <summary>[wave 2] Depth textures / renderbuffers not rendered into yet (cleared to 1.0 by their first pass).</summary>
    private readonly HashSet<GpuTexture> _freshDepth = new(ReferenceEqualityComparer.Instance);

    private readonly GpuTexture?[] _attachScratch = new GpuTexture?[9];
    /// <summary>The pass's attachments for the programs' feedback guard (GpuGlslProgram.SetPassAttachments).</summary>
    private void SetFeedbackGuard(Target t)
    {
        int n = 0;
        for (int i = 0; i < t.ColorCount && n < 8; i++)
        if (t.Color[i] is { } c)
            _attachScratch[n++] = c.Texture;
        if (t.Depth is { } d)
            _attachScratch[n++] = d.Texture;
        GpuGlslProgram.SetPassAttachments(_attachScratch.AsSpan(0, n));
    }

    private GpuRenderPass? EnsurePass()
    {
        if (_pass != null)
        {
            if (!_passDetached)
                return _pass;
            EndPass();   // [dom-gpu] the pass kept open across a framebuffer switch: something is drawn into another target now
        }
        CheckThread();   // [malleus-perf]
        // [malleus-perf] a GL draw / clear while a pass recorded outside the context (compute, mip, blit) is still open on the
        // encoder: WebGPU can't begin a render pass on a locked encoder (and a Finish of it aborts the process). Skip, name it.
        if (_enc != null && _enc.PassOpen)
        {
            ReportDrawInPass();
            return null;
        }
        var t = DrawTarget();
        if (t.ColorCount == 0 && t.Depth == null)
            return null;
        bool clears = _pendingTarget == _drawFbo;
        // [pipeline] the descriptor, its attachment array and its label are reused: a frame of many passes (the frame graph's
        // world, camera and post passes) allocates nothing here
        // (only on WebGPU, which reads the descriptor at once; the GL RHI records it for a later replay)
        bool reuse = Device.Backend == GraphicsBackend.WebGpu;
        var colors = reuse && t.ColorCount < _colorScratch.Length ? (_colorScratch[t.ColorCount] ??= new ColorAttachment[t.ColorCount]) : new ColorAttachment[t.ColorCount];
        for (int i = 0; i < t.ColorCount; i++)
            colors[i] = new ColorAttachment(t.Color[i]!, clears && _pendingColor ? LoadAction.Clear : LoadAction.Load, _pendingColorValue);
        DepthAttachment? da = t.Depth is { } dv ? new DepthAttachment(dv, clears && _pendingDepth ? LoadAction.Clear : LoadAction.Load, _pendingDepthValue) : null;
        // [wave 2] WebGPU zero-initialises new depth textures; GL drivers (and WebGL) hand them out at the far plane, so
        // the first pass into one that loads its depth clears it to 1.0 instead (three targets rendered with autoClear off)
        if (da is { Load: LoadAction.Load } d0 && _freshDepth.Count > 0 && _freshDepth.Remove(d0.View.Texture))
            da = new DepthAttachment(d0.View, LoadAction.Clear, 1f);
        else if (da is { } d1 && _freshDepth.Count > 0)
            _freshDepth.Remove(d1.View.Texture);
        if (da is { Load: LoadAction.Clear } dcl)
            dcl.View.Texture.DepthWrites++;   // [wyrdmark-perf-render]
        if (clears)
        {
            _pendingColor = _pendingDepth = false;
            _pendingTarget = -1;
        }
        if (da is { } dsa && t.DepthFormat == GpuFormat.Depth24PlusStencil8)
            da = StencilAttachment(dsa);   // [wave 3] stencil load / clear
        AutoResolveAttach(t, colors);   // [wyrdmark-gpuprof] resolve-in-pass (RhiGl.AutoResolve.cs)
        if (_encPasses >= MaxPassesPerEncoder)
            Submit(async: true);   // (no pass is open here)
        else if (_enc != null && _encCost >= AsyncSplitCost && AsyncAvailable && PendingIdle())
            Submit(async: true);   // [wave 3 perf] hand the stretch so far to the worker
        _encPasses++;
        PassCount++;
        _encCost += 8;
        var rpd = reuse ? _rpdScratch : new RenderPassDesc();
        rpd.Color = colors;
        rpd.Depth = da;
        rpd.Label = PassLabel(_drawFbo, t.Width, t.Height);
        rpd.Timestamps = null;
        rpd.TimestampBegin = rpd.TimestampEnd = -1;
        TimestampPass(rpd);   // [wave 3] GPU timer queries: begin / end timestamps of the pass (RhiGl.Wave3.cs)
        _pass = Enc.BeginRenderPass(rpd);
        _passFbo = _drawFbo;
        _passDetached = false;   // [dom-gpu]
        _passStencilRef = 0;   // [wave 3] a new pass starts with reference 0 (WebGPU)
        foreach (var tx in t.Textures)
        if (tx != null)
            tx.UsedSerial = Serial;   // rendered into by this encoder
        _passDraws = 0;
        _passTarget = t;
        SetFeedbackGuard(t);
        _lastPipe = null;
        _bindEpoch++;
        _lastBindProg = null;   // a new pass has nothing bound
        _slots.Reset();                        // [wave 3 perf] nor vertex / index buffers
        ApplyViewport();
        ApplyScissor();
        if (_blendColor != Vector4.Zero)
            _pass.SetBlendConstant(_blendColor);
        return _pass;
    }

    private Target? _passTarget;
    private readonly ColorAttachment[]?[] _colorScratch = new ColorAttachment[]?[9];   // [pipeline] per attachment count
    private readonly RenderPassDesc _rpdScratch = new();
    private readonly Dictionary<(uint, int, int), string> _passLabels = new();
    /// <summary>The render pass's label: "default" or "fbo&lt;n&gt;", with the target's size while the GPU pass diagnostics
    /// (BDV_GPU_PASSES / BDV_MTL_TIMELINE) name passes by it ("fbo13 3200x1800": which DOM layer, which scratch). [perf-gpu]</summary>
    private string PassLabel(uint fbo, int w, int h)
    {
        bool sized = PassLabels || WebGpu.MetalTimeline.Enabled;
        if (!sized)
        {
            w = h = 0;
        }
        if (!_passLabels.TryGetValue((fbo, w, h), out var l))
        {
            if (_passLabels.Count > 4096)
                _passLabels.Clear();
            _passLabels[(fbo, w, h)] = l = (fbo == 0 ? "default" : "fbo" + fbo) + (sized ? $" {w}x{h}" : "");
        }
        return l;
    }

    private void EndPass()
    {
        if (_pass == null)
            return;
        _pass.End();
        _pass = null;
        _passTarget = null;
        _passDetached = false;   // [dom-gpu]
        // the feedback guard is the open pass's: a blit / mip pass afterwards (which samples what this pass drew) or another
        // renderer's pass must not see these attachments (the editor's model thumbnails were blitted from the fallback: white)
        GpuGlslProgram.SetPassAttachments(ReadOnlySpan<GpuTexture?>.Empty);
    }

    private void ApplyViewport()
    {
        if (_pass == null || _passTarget == null || _passDetached)
            return;
        var t = _passTarget;
        var (x, y, w, h) = _viewportSet ? _viewport : (0, 0, t.Width, t.Height);
        // WebGPU wants the viewport inside the attachment; GL allows any rectangle (the excess is clipped).
        int x0 = Math.Clamp(x, 0, t.Width), y0 = Math.Clamp(y, 0, t.Height);
        int x1 = Math.Clamp(x + w, 0, t.Width), y1 = Math.Clamp(y + h, 0, t.Height);
        _viewportClamped = false;
        if (x0 != x || y0 != y || x1 != x + w || y1 != y + h)
        {
            if (x1 - x0 <= 0 || y1 - y0 <= 0)
            {
                x0 = 0;
                y0 = 0;
                x1 = 1;
                y1 = 1;
            }
            // [malleus-perf] GL allows any viewport while nothing draws (code that restores the screen's viewport before it
            // rebinds the screen's framebuffer: PassState.Restore after a pass into a small target): report it only when a
            // draw is actually clipped by it (Draw → WarnClampedViewport), not at the state change
            _viewportClamped = true;
            _clampedVp = (x, y, w, h, t.Width, t.Height);
        }
        _pass.SetViewport(x0, y0, x1 - x0, y1 - y0);
    }

    private bool _viewportClamped;
    private (int x, int y, int w, int h, int tw, int th) _clampedVp;
    /// <summary>[malleus-perf] A draw under a viewport larger than its target (GL clips it; WebGPU needs it inside: clamped,
    /// so the projection no longer matches) — a real mismatch, reported once.</summary>
    private void WarnClampedViewport()
    {
        var (x, y, w, h, tw, th) = _clampedVp;
        WarnOnce("viewport", $"a draw with the viewport ({x},{y} {w}x{h}) exceeds the {tw}x{th} target: clamped (the projection is not adjusted)");
    }

    private void ApplyScissor()
    {
        if (_pass == null || _passTarget == null || _passDetached)
            return;
        var t = _passTarget;
        if (!_s.Scissor)
        {
            _pass.SetScissor(0, 0, t.Width, t.Height);
            return;
        }
        var (x, y, w, h) = _scissorBox;
        int x0 = Math.Clamp(x, 0, t.Width), y0 = Math.Clamp(y, 0, t.Height);
        int x1 = Math.Clamp(x + w, 0, t.Width), y1 = Math.Clamp(y + h, 0, t.Height);
        _pass.SetScissor(x0, y0, Math.Max(0, x1 - x0), Math.Max(0, y1 - y0));
    }

    private bool ScissorCoversTarget(Target t)
    {
        var (x, y, w, h) = _scissorBox;
        return x <= 0 && y <= 0 && x + w >= t.Width && y + h >= t.Height;
    }

    // ── draws ───────────────────────────────────────────────────────────────────────────────────────────────────────

    private GpuRenderPipeline? _lastPipe;
    private readonly Shaders.VertexSlotCache _slots = new();   // [wave 3 perf] vertex / index buffers bound in the open pass
    private long _bindEpoch;
    private GpuGlslProgram? _lastBindProg;
    private GpuGlslProgram? _memoProg;
    private int _memoState = -1, _memoTarget = -1;
    private VaoLayout? _memoLayout;
    private PrimitiveTopology _memoTopo;
    private IndexFormat? _memoStrip;
    private GpuRenderPipeline? _memoPipe;
    private static readonly GpuFormat[] NoColors = Array.Empty<GpuFormat>();

    /// <summary>One draw with the current program, vertex array, state and target. <paramref name="indexed"/>: from the
    /// vertex array's element buffer (<paramref name="indexType"/>, byte offset <paramref name="indexOffset"/>).</summary>
    private void Draw(PrimitiveType mode, int first, int count, int instances, bool indexed, DrawElementsType indexType, long indexOffset, int baseVertex = 0,
                      int mdiCount = 0, ulong mdiOffset = 0, int baseInstance = 0)
    {
        if (!AllocDraws)
        {
            DrawCore(mode, first, count, instances, indexed, indexType, indexOffset, baseVertex, mdiCount, mdiOffset, baseInstance);
            return;
        }
        // [wyrdmark-perf-render] BDV_ALLOC_DRAWS=1 (diagnostics): the main thread's bytes allocated inside each draw and since the one before
        long a0 = GC.GetAllocatedBytesForCurrentThread();
        string name = _program?.RhiProgram?.Name ?? "(no program)";
        DrawCore(mode, first, count, instances, indexed, indexType, indexOffset, baseVertex, mdiCount, mdiOffset, baseInstance);
        long a1 = GC.GetAllocatedBytesForCurrentThread();
        _allocByProg.TryGetValue(name, out var e);
        e.InDraw += a1 - a0;
        e.Before += _allocLastDraw == 0 ? 0 : a0 - _allocLastDraw;
        e.N++;
        _allocByProg[name] = e;
        _allocLastDraw = GC.GetAllocatedBytesForCurrentThread();
    }
    internal static readonly bool AllocDraws = Environment.GetEnvironmentVariable("BDV_ALLOC_DRAWS") == "1";
    private static readonly Dictionary<string, (long InDraw, long Before, long N)> _allocByProg = new();
    private long _allocLastDraw;
    /// <summary>[wyrdmark-perf-render] BDV_ALLOC_DRAWS report: per program, KB / frame allocated inside its draws and before them.</summary>
    internal static void AllocDrawsReset()
    {
        if (AllocDraws)
        {
            _allocByProg.Clear();
            _dPass = _dBind = 0;
            Shaders.GpuGlslProgram.DiagBlocks = Shaders.GpuGlslProgram.DiagMat = 0;
        }
    }
    private static long _dPass, _dBind;
    internal static void AllocDrawsReport(int frames)
    {
        if (!AllocDraws || frames <= 0)
            return;
        Console.WriteLine($"[alloc-draws] of it in EnsurePass {_dPass / 1024.0 / frames:F3} KB/f, in Bind {_dBind / 1024.0 / frames:F3} KB/f (frame blocks {Shaders.GpuGlslProgram.DiagBlocks / 1024.0 / frames:F3}, material group {Shaders.GpuGlslProgram.DiagMat / 1024.0 / frames:F3})");
        foreach (var (k, v) in _allocByProg.OrderByDescending(kv => kv.Value.InDraw + kv.Value.Before).Take(20))
            Console.WriteLine($"[alloc-draws] {k,-48} in {v.InDraw / 1024.0 / frames,7:F3} KB/f  before {v.Before / 1024.0 / frames,7:F3} KB/f  draws {v.N / (double)frames,6:F1}/f");
    }

    private void DrawCore(PrimitiveType mode, int first, int count, int instances, bool indexed, DrawElementsType indexType, long indexOffset, int baseVertex,
                          int mdiCount, ulong mdiOffset, int baseInstance)
    {
        if (count <= 0 || instances <= 0)
            return;
        if (_s.Cull && _s.CullFace == TriangleFace.FrontAndBack && mode is PrimitiveType.Triangles or PrimitiveType.TriangleStrip or PrimitiveType.TriangleFan)
            return;
        var shader = _program;
        var prog = shader?.RhiProgram;
        if (prog == null)
        {
            SkippedDraws++;
            return;
        }
        var topo = Topology(mode);
        if (topo == null)
        {
            WarnOnce("prim-" + mode, $"primitive {mode} has no WebGPU equivalent: skipped");
            SkippedDraws++;
            return;
        }
        var vao = _vao;
        var layout = vao.Layout(this);
        if (layout == null)
        {
            SkippedDraws++;
            return;
        }
        layout = layout.For(prog.InputMask);   // [wave 3 perf] only what the program reads
        long da0 = AllocDraws ? GC.GetAllocatedBytesForCurrentThread() : 0;   // [wyrdmark-perf-render] BDV_ALLOC_DRAWS
        var pass = EnsurePass();
        if (AllocDraws)
            _dPass += GC.GetAllocatedBytesForCurrentThread() - da0;
        if (pass == null)
            return;
        if (_viewportClamped)
            WarnClampedViewport();   // [malleus-perf]
        var t = _passTarget!;
        // [wave 2] point sprites: a program writing gl_PointSize draws GL_POINTS as instanced quads (GlslTranslator.PointSprites)
        bool sprite = false;
        if (prog.PointSprites)
        {
            sprite = mode == PrimitiveType.Points && !indexed && instances == 1 && mdiCount == 0;
            if (mode == PrimitiveType.Points && !sprite)
                WarnOnce("sprite-indexed", "indexed / instanced GL_POINTS with gl_PointSize are drawn 1 px on WebGPU");
            var (_, _, vw, vh) = _viewportSet ? _viewport : (0, 0, t.Width, t.Height);
            prog.SetUniform(prog.Handle("bdv_pointViewport"), sprite ? new Vector2(Math.Max(1, vw), Math.Max(1, vh)) : Vector2.Zero);
            if (sprite)
            {
                topo = PrimitiveTopology.TriangleList;
                layout = layout.Sprite;
            }
        }

        // [wave 2] an indexed strip names its index format in the pipeline (WebGPU)
        IndexFormat? stripFmt = indexed && topo.Value is PrimitiveTopology.TriangleStrip or PrimitiveTopology.LineStrip
            ? (indexType == DrawElementsType.UnsignedInt ? IndexFormat.Uint32 : IndexFormat.Uint16) : null;
        // pipeline: memoised while program, state, vertex layout and target formats stay the same
        GpuRenderPipeline? pipe;
        if (ReferenceEquals(prog, _memoProg) && _memoState == _stateVersion && ReferenceEquals(layout, _memoLayout) && _memoTarget == t.FormatKey && _memoTopo == topo.Value && _memoStrip == stripFmt)
            pipe = _memoPipe!;
        else
        {
            var st = new GpuGlslProgram.PipelineState
            {
                Buffers = layout.Buffers,
                BuffersKey = layout.Key,
                ColorFormats = t.ColorFormats,
                DepthFormat = t.DepthFormat,
                Blend = _s.Blend ? BlendState() : null,
                Cull = !_s.Cull || sprite ? CullMode.None : _s.CullFace == TriangleFace.Front ? CullMode.Front : CullMode.Back,
                FrontFace = _s.Front == FrontFaceDirection.CW ? Rhi.FrontFace.Cw : Rhi.FrontFace.Ccw,
                DepthWrite = _s.DepthTest && _s.DepthWrite,
                DepthCompare = _s.DepthTest ? Compare(_s.DepthFunc) : CompareFunction.Always,
                Topology = topo.Value,
                StripIndexFormat = stripFmt,
                DepthBias = _s.PolyOffset ? (int)MathF.Round(_s.PolyUnits) : 0,
                DepthBiasSlope = _s.PolyOffset ? _s.PolyFactor : 0f,
                WriteMask = _s.ColorMask == 0 ? 0x10 : _s.ColorMask,
                SampleCount = t.SampleCount,                                         // [wave 3] MSAA targets
                AlphaToCoverage = _s.AlphaToCoverage && t.SampleCount > 1,
                PolygonMode = _s.Wire && !sprite ? Rhi.GpuPolygonMode.Line : Rhi.GpuPolygonMode.Fill,   // [wave 3] wireframe
            };
            if (BdvEngine.Graphics.OverdrawCount.Active)
            {
                st.Blend = BdvEngine.Graphics.OverdrawCount.Blend(_s.Blend);
                if (st.WriteMask == 0x10)
                    st.WriteMask = 0xF;
            }   // [malleus-perf2] BDV_OVERDRAW (measurement only)
            ApplyStencilState(ref st, t);   // [wave 3] the stencil test (RhiGl.Wave3.cs)
            // [malleus-perf] while loading (AsyncPipelines, inside the frame graph): a missing pipeline is created on a worker
            // thread, in parallel with the others, and this draw is skipped (the loading screen hides the frame)
            pipe = AsyncPipelines && _deferrableDepth > 0 && _syncDepth == 0 ? prog.TryPipeline(st) : prog.Pipeline(st);
            if (pipe == null)
            {
                DeferredDraws++;
                return;
            }
            _memoProg = prog;
            _memoState = _stateVersion;
            _memoLayout = layout;
            _memoTarget = t.FormatKey;
            _memoTopo = topo.Value;
            _memoStrip = stripFmt;
            _memoPipe = pipe;
        }
        if (!ReferenceEquals(pipe, _lastPipe))
        {
            pass.SetPipeline(pipe);
            _lastPipe = pipe;
        }
        if (_s.DepthTest && _s.DepthWrite && t.Depth is { } dwv)
            dwv.Texture.DepthWrites++;   // [wyrdmark-perf-render] (GpuTexture.DepthWrites)
        if (_stencilTest && t.DepthFormat == GpuFormat.Depth24PlusStencil8)
            StencilDraw(pass, t);   // [wave 3] reference + written contents
        for (int i = 0; i < layout.Buffers.Length; i++)
        {
            var b = layout.Sources[i];
            var gb = b.Gpu;
            if (gb == null)
            {
                SkippedDraws++;
                return;
            }
            b.UsedSerial = Serial;
            // [wave 3 perf] the offset from the buffer's CURRENT base: EnsurePass above may have submitted, which moves
            // orphaned buffers back into owned storage (base 0) — layout.Offsets was computed before that
            _slots.SetVertex(pass, i, gb, (ulong)((long)b.Base + layout.RelOffsets[i]));   // skipped when already bound
        }
        MarkUnitsUsed(prog.UnitMask);   // [wave 3 perf] only the units the program reads
        // groups stay bound across draws of one program in one pass: Bind re-binds only those whose contents changed
        if (!ReferenceEquals(prog, _lastBindProg))
        {
            _bindEpoch++;
            _lastBindProg = prog;
        }
        long db0 = AllocDraws ? GC.GetAllocatedBytesForCurrentThread() : 0;
        prog.Bind(pass, pipe, Ring, Units, layout.Buffers.Length, _ringFrame, _bindEpoch, _slots);
        if (AllocDraws)
            _dBind += GC.GetAllocatedBytesForCurrentThread() - db0;
        if (indexed)
        {
            var eb = vao.Element;
            if (eb?.Gpu == null)
            {
                SkippedDraws++;
                return;
            }
            eb.UsedSerial = Serial;
            if (indexType == DrawElementsType.UnsignedByte)
            {
                WarnOnce("u8-index", "8-bit indices are not supported on WebGPU: skipped");
                SkippedDraws++;
                return;
            }
            var fmt = indexType == DrawElementsType.UnsignedInt ? IndexFormat.Uint32 : IndexFormat.Uint16;
            int isz = fmt == IndexFormat.Uint32 ? 4 : 2;
            _slots.SetIndex(pass, eb.Gpu, fmt, eb.Base);   // an orphaned element buffer lives in the transient ring at Base ([wave 3 perf] cached)
            if (mdiCount > 0)
                pass.MultiDrawIndexedIndirect(_indirect!.Buffer, mdiOffset, mdiCount);   // [wave 2] glMultiDrawElements
            else if (mdiCount < 0 && _extIndirectCount > 1)
                pass.MultiDrawIndexedIndirect(_extIndirect!, mdiOffset, _extIndirectCount);   // [wyrdmark-gpuinst] GPU-written argument arrays
            else if (mdiCount < 0)
                pass.DrawIndexedIndirect(_extIndirect!, mdiOffset);   // [wave 3 perf] GPU-scene args (RhiGl.Perf.cs)
            else
                pass.DrawIndexed(count, instances, (int)(indexOffset / isz), baseVertex, baseInstance);   // [wave 3] base instance
        }
        else if (sprite)
            pass.Draw(6, count, 0, first);   // [wave 2] point sprites: 6 corners × one instance per point
        else
            pass.Draw(count, instances, first, baseInstance);
        _passDraws++;
        DrawCount++;
        _encCost++;   // [wave 3 perf]
        if (DrawLog.Recording)
            DiagLogDraw(prog, layout, indexed ? vao.Element?.Name ?? 0 : 0, count, indexed ? indexOffset : first, baseVertex, instances, mdiCount, t);   // [malleus-perf3]
        // [wave 2] GLStats is NOT fed here: engine code counts its draws itself (Mesh.Draw, the batches, the 2D lane …) exactly
        // as on GL, so GLStats.DrawCalls means the same on both backends (counting here too doubled every draw on WebGPU).
        // DrawCount is the number of WebGPU draw calls actually recorded (multi-draws merged / split).
    }

    /// <summary>[malleus-perf3] One draw into <see cref="DrawLog"/> (diagnostics, BDV_DRAWLOG=1).</summary>
    private void DiagLogDraw(Shaders.GpuGlslProgram prog, VaoLayout layout, uint ibuf, int count, long offset, int baseVertex, int instances, int mdi, Target t)
    {
        Span<uint> vb = stackalloc uint[layout.Sources.Length];
        for (int i = 0; i < vb.Length; i++)
            vb[i] = layout.Sources[i].Name;
        DrawLog.Record(PassCount, prog.Name, vb, ibuf, count, offset, baseVertex, instances, mdi, prog.DiagMaterialGroup, prog.DiagUniformHash(), t);
    }

    /// <summary>Draws skipped because a program did not translate, a buffer was missing or the primitive is unsupported.</summary>
    public long SkippedDraws
    {
        get; private set;
    }

    public void DrawArrays(PrimitiveType mode, int first, int count) => Draw(mode, first, count, 1, false, default, 0);
    public void DrawArraysInstanced(PrimitiveType mode, int first, int count, int instances) => Draw(mode, first, count, instances, false, default, 0);
    public void DrawElements(PrimitiveType mode, int count, DrawElementsType type, long offset) => Draw(mode, 0, count, 1, true, type, offset);
    public void DrawElementsInstanced(PrimitiveType mode, int count, DrawElementsType type, long offset, int instances) => Draw(mode, 0, count, instances, true, type, offset);
    public void DrawElementsBaseVertex(PrimitiveType mode, int count, DrawElementsType type, long offset, int baseVertex) => Draw(mode, 0, count, 1, true, type, offset, baseVertex);

    private GpuBlendState BlendState() => new()
    {
        Color = Component(_s.SrcRgb, _s.DstRgb, _s.EqRgb),
        Alpha = Component(_s.SrcA, _s.DstA, _s.EqA),
    };
    /// <summary>[wyrdmark-fp-look] GL ignores the blend factors of MIN / MAX (three's MinEquation / MaxEquation keep the material's
    /// blendSrc / blendDst); WebGPU requires them to be One — any other factor made the pipeline invalid (a validation exception:
    /// the frame lost). tools/check_customblend.cs.</summary>
    private static GpuBlendComponent Component(BlendingFactor src, BlendingFactor dst, BlendEquationModeEXT eq)
        => eq is BlendEquationModeEXT.Min or BlendEquationModeEXT.Max
            ? new GpuBlendComponent(GpuBlendFactor.One, GpuBlendFactor.One, Equation(eq))
            : new GpuBlendComponent(Factor(src), Factor(dst), Equation(eq));

    private static GpuBlendFactor Factor(BlendingFactor f) => f switch
    {
        BlendingFactor.Zero => GpuBlendFactor.Zero,
        BlendingFactor.One => GpuBlendFactor.One,
        BlendingFactor.SrcColor => GpuBlendFactor.Src,
        BlendingFactor.OneMinusSrcColor => GpuBlendFactor.OneMinusSrc,
        BlendingFactor.SrcAlpha => GpuBlendFactor.SrcAlpha,
        BlendingFactor.OneMinusSrcAlpha => GpuBlendFactor.OneMinusSrcAlpha,
        BlendingFactor.DstColor => GpuBlendFactor.Dst,
        BlendingFactor.OneMinusDstColor => GpuBlendFactor.OneMinusDst,
        BlendingFactor.DstAlpha => GpuBlendFactor.DstAlpha,
        BlendingFactor.OneMinusDstAlpha => GpuBlendFactor.OneMinusDstAlpha,
        BlendingFactor.SrcAlphaSaturate => GpuBlendFactor.SrcAlphaSaturated,
        BlendingFactor.ConstantColor or BlendingFactor.ConstantAlpha => GpuBlendFactor.Constant,   // WebGPU: one RGBA constant
        BlendingFactor.OneMinusConstantColor or BlendingFactor.OneMinusConstantAlpha => GpuBlendFactor.OneMinusConstant,
        _ => GpuBlendFactor.One,
    };

    private static BlendOperation Equation(BlendEquationModeEXT e) => e switch
    {
        BlendEquationModeEXT.FuncSubtract => BlendOperation.Subtract,
        BlendEquationModeEXT.FuncReverseSubtract => BlendOperation.ReverseSubtract,
        BlendEquationModeEXT.Min => BlendOperation.Min,
        BlendEquationModeEXT.Max => BlendOperation.Max,
        _ => BlendOperation.Add,
    };

    internal static CompareFunction Compare(DepthFunction f) => f switch
    {
        DepthFunction.Never => CompareFunction.Never,
        DepthFunction.Less => CompareFunction.Less,
        DepthFunction.Equal => CompareFunction.Equal,
        DepthFunction.Lequal => CompareFunction.LessEqual,
        DepthFunction.Greater => CompareFunction.Greater,
        DepthFunction.Notequal => CompareFunction.NotEqual,
        DepthFunction.Gequal => CompareFunction.GreaterEqual,
        _ => CompareFunction.Always,
    };

    private static PrimitiveTopology? Topology(PrimitiveType m) => m switch
    {
        PrimitiveType.Triangles => PrimitiveTopology.TriangleList,
        PrimitiveType.TriangleStrip => PrimitiveTopology.TriangleStrip,
        PrimitiveType.Lines => PrimitiveTopology.LineList,
        PrimitiveType.LineStrip => PrimitiveTopology.LineStrip,
        PrimitiveType.Points => PrimitiveTopology.PointList,
        _ => null,
    };

    // ── readback ────────────────────────────────────────────────────────────────────────────────────────────────────

    private int _packAlignment = 4, _packRowLength, _unpackAlignment = 4, _unpackRowLength;

    public void PixelStore(PixelStoreParameter p, int v)
    {
        switch (p)
        {
            case PixelStoreParameter.PackAlignment:
                _packAlignment = Math.Max(1, v);
                break;
            case PixelStoreParameter.PackRowLength:
                _packRowLength = Math.Max(0, v);
                break;
            case PixelStoreParameter.UnpackAlignment:
                _unpackAlignment = Math.Max(1, v);
                break;
            case PixelStoreParameter.UnpackRowLength:
                _unpackRowLength = Math.Max(0, v);
                break;
        }
    }

    /// <summary>glReadPixels from the read framebuffer's colour attachment 0 (RGBA/RGB/RG/R/BGRA × UnsignedByte/Float/HalfFloat;
    /// <c>PACK_ALIGNMENT</c> / <c>PACK_ROW_LENGTH</c> honoured).</summary>
    public unsafe void ReadPixels(int x, int y, int w, int h, PixelFormat format, PixelType type, void* dst)
    {
        if (w <= 0 || h <= 0 || dst == null)
            return;
        var t = ResolveTarget(_readFbo);
        var view = ReadColorView(t);   // [mrt] glReadBuffer's attachment
        if (format == PixelFormat.DepthComponent)
        {
            // [wave 2] depth readback: only Depth32Float can be copied out on WebGPU (depth24plus has no defined bytes)
            view = t.Depth;
            if (view != null && view.Texture.Format != GpuFormat.Depth32Float)
            {
                WarnOnce("read-depth", $"glReadPixels of a {view.Texture.Format} depth buffer is not possible on WebGPU (only Depth32Float): zeros");
                view = null;
            }
        }
        Flush();
        if (view == null)
            return;
        var tex = view.Texture;
        var raw = Device.ReadTexture(tex, view.BaseMip, view.BaseLayer);
        WritePixels(raw, tex.Format, view.Width, view.Height, x, y, w, h, format, type, dst, _packRowLength);
    }

    private static void ReadTexel(byte[] raw, GpuFormat f, int i, Span<float> o)
    {
        o[0] = o[1] = o[2] = 0;
        o[3] = 1;
        switch (f)
        {
            case GpuFormat.Rgba8Unorm or GpuFormat.Rgba8UnormSrgb:
                for (int c = 0; c < 4; c++)
                    o[c] = raw[i * 4 + c] / 255f;
                break;
            case GpuFormat.Bgra8Unorm or GpuFormat.Bgra8UnormSrgb:
                o[0] = raw[i * 4 + 2] / 255f;
                o[1] = raw[i * 4 + 1] / 255f;
                o[2] = raw[i * 4] / 255f;
                o[3] = raw[i * 4 + 3] / 255f;
                break;
            case GpuFormat.R8Unorm:
                o[0] = raw[i] / 255f;
                break;
            case GpuFormat.RG8Unorm:
                o[0] = raw[i * 2] / 255f;
                o[1] = raw[i * 2 + 1] / 255f;
                break;
            case GpuFormat.Rgba16Float:
                for (int c = 0; c < 4; c++)
                    o[c] = (float)BitConverter.ToHalf(raw, i * 8 + c * 2);
                break;
            case GpuFormat.RG16Float:
                o[0] = (float)BitConverter.ToHalf(raw, i * 4);
                o[1] = (float)BitConverter.ToHalf(raw, i * 4 + 2);
                break;
            case GpuFormat.R16Float:
                o[0] = (float)BitConverter.ToHalf(raw, i * 2);
                break;
            case GpuFormat.Rgba32Float:
                for (int c = 0; c < 4; c++)
                    o[c] = BitConverter.ToSingle(raw, i * 16 + c * 4);
                break;
            case GpuFormat.RG32Float:
                o[0] = BitConverter.ToSingle(raw, i * 8);
                o[1] = BitConverter.ToSingle(raw, i * 8 + 4);
                break;
            case GpuFormat.R32Float or GpuFormat.Depth32Float:
                o[0] = BitConverter.ToSingle(raw, i * 4);
                break;
            default:
                break;
        }
    }

    /// <summary>Read back a whole texture object level (row 0 = bottom), e.g. for a GL-free texture download.</summary>
    public byte[] ReadTextureLevel(uint texture, int level = 0, int layer = 0)
    {
        var t = Tex(texture);
        if (t?.Gpu == null)
            return Array.Empty<byte>();
        Flush();
        return Device.ReadTexture(t.Gpu, level, layer);
    }

    // ── diagnostics ─────────────────────────────────────────────────────────────────────────────────────────────────

    private readonly HashSet<string> _warned = new();
    internal void WarnOnce(string key, string message)
    {
        if (!_warned.Add(key))
            return;
        Console.WriteLine("[webgpu] " + message);
        // [malleus-perf] BDV_WEBGPU_WARN_STACK=1: where each first warning comes from
        if (WarnStack)
            Console.WriteLine(Environment.StackTrace);
    }
    private static readonly bool WarnStack = Environment.GetEnvironmentVariable("BDV_WEBGPU_WARN_STACK") == "1";

    public void Dispose()
    {
        try
        {
            Flush();
        }
        catch { /* device lost on shutdown */ }
        StopAsync();   // [wave 3 perf]
        foreach (var t in _textures.Values)
            t?.Free();
        foreach (var b in _buffers.Values)
            b?.Free();
        foreach (var r in _renderbuffers.Values)
            r?.Free();
        foreach (var s in _samplers.Values)
            s.Dispose();
        _mips.Dispose();
        DisposeWave3();   // [wave 3] timestamp set, resolve buffers
        _transient.Dispose();
        _indirect?.Dispose();
        foreach (var st in _upStages)
            st?.Dispose();   // [wave 3 perf]
        DisposeBelt();   // [wyrdmark-perf-render]
        Ring.Dispose();
    }
}
