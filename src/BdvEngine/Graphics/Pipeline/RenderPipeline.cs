using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using Silk.NET.OpenGL;

namespace BdvEngine;

/// <summary>
/// The frame pipeline of a world (<c>w.Environment.Pipeline</c>): how a frame is rendered when <see cref="Enabled"/> —
/// a frame graph of declared passes over transient, aliased targets (docs/native/pipeline.md).
/// <code>
/// var rp = w.Environment.Pipeline;
/// rp.Enabled = true;
/// rp.Msaa = 4;                                                    // multisampled HDR scene, resolved colour + depth
/// rp.AddPass(new CameraPass("fx", layers: 1u &lt;&lt; 2) { ReadsScene = true });          // soft particles, refraction
/// rp.AddPass(new CameraPass("viewmodel", layers: 1u &lt;&lt; 1) { FieldOfView = 58, Near = 0.01f, Far = 8, ClearDepth = true });
/// rp.Post.Add(new BloomEffect { Strength = 0.32f, Radius = 0.6f, Threshold = 0.92f });
/// rp.Post.Add(new ShaderEffect("dread", EffectStage.Color, glsl)).Set("vignette", 0.55f);
/// rp.Post.Add(new ToneMapEffect { Curve = TonemapMode.AgX });
/// rp.Post.Add(new FxaaEffect());                                  // (with Msaa 0)
/// </code>
/// A frame: planar reflections (sharing the frame's shadow maps) → the world pass (camera <see cref="Camera.LayerMask"/>,
/// MSAA, the opaque grab for transmission) → the scene grab (when a pass, an effect or a material reads it) → the camera
/// passes in order (sharing the world pass's lights and shadow maps) → resolve → the post chain, fused into as few
/// full-screen passes as its effects allow, the last one writing the window. Off (default): the classic path renders.
/// </summary>
public sealed class RenderPipelineSettings
{
    /// <summary>Render frames through the pipeline (else the classic single pass + <see cref="PostFxSettings"/>).</summary>
    public bool Enabled;
    /// <summary>MSAA samples of the scene target: 0/1 = off, 2, 4, 8 — rounded down to what the device offers
    /// (<see cref="MaxMsaa"/>). The resolved colour and depth feed the post chain and <see cref="SceneTextures"/>.</summary>
    [Range(0, 8)] public int Msaa;
    /// <summary>Scene resolution relative to the framebuffer (dynamic resolution); the post chain's last pass upscales.</summary>
    [Range(0.25f, 2f)] public float RenderScale = 1f;
    /// <summary>Grab the opaque world (colour + depth into <see cref="SceneTextures"/>) before the world's transparent lane,
    /// for refractive / transmissive materials drawn in it.</summary>
    public bool OpaqueGrab;
    /// <summary>[wyrdmark-ocean] With <see cref="Msaa"/>: resolve the multisampled opaque world before the transparent lane and
    /// draw the transparent lane (water, glass, particles, sprites) single-sampled into the resolved image, over the opaque
    /// world's resolved depth. The opaque grab then copies single-sampled images instead of ending, storing and reloading the
    /// multisampled pass, after-opaque effects (GTAO) composite onto the resolved colour (the same result: their factor is
    /// per pixel), and the transparent lane's wide, heavy surfaces (an ocean) shade and blend once per pixel — the ocean
    /// costs ~30–40 % less on a tile GPU. Transparent edges are not multisampled. Ignored while camera passes are enabled
    /// (they draw into the multisampled image).</summary>
    public bool TransparentAfterResolve;
    /// <summary>The clear colour of the scene target (null = the environment's <see cref="WorldEnvironment.Sky"/>, alpha 1).</summary>
    public Vector4? ClearColor;
    /// <summary>Camera passes drawn after the world pass, in order (an FX layer, a first-person view model…).</summary>
    public List<CameraPass> Passes { get; } = new();
    /// <summary>The post effects (empty = the environment's PostFx tone mapping only).</summary>
    public PostChain Post { get; } = new();
    /// <summary>Last frame's numbers: passes, CPU / GPU ms per pass, target memory.</summary>
    public PipelineStats Stats { get; } = new();
    /// <summary>[wyrdmark-post] Froxel volumetric fog (docs/native/postfx2.md): filled after the shadow passes, applied by every
    /// surface shader's fog.</summary>
    public VolumetricFogSettings VolumetricFog { get; } = new();
    /// <summary>[bounce] Lit surfaces light the ones around them (docs/native/postfx2.md §9; WebGPU).</summary>
    public BouncedLightSettings BouncedLight { get; } = new();

    public CameraPass AddPass(CameraPass pass)
    {
        Passes.Add(pass);
        return pass;
    }
    public bool RemovePass(CameraPass pass) => Passes.Remove(pass);

    /// <summary>The most MSAA samples the running backend renders (1 when none).</summary>
    public static int MaxMsaa => FramePipeline.MaxSamples();
}

/// <summary>
/// A camera pass of the frame pipeline: draws the objects on <see cref="Layers"/> over the world pass's image with its own
/// camera (or the world camera with its own projection), lit by the world pass's lights and shadow maps (nothing is
/// collected or rendered twice: subtrees without the pass's layers are skipped in its scene walk).
/// </summary>
public sealed class CameraPass
{
    public CameraPass(string name, uint layers)
    {
        Name = name;
        Layers = layers;
    }
    public string Name;
    public bool Enabled = true;
    /// <summary>The object layers this pass draws (bit i = layer i).</summary>
    public uint Layers;
    /// <summary>The pass's camera; null = the world camera (with <see cref="FieldOfView"/> / <see cref="Near"/> / <see cref="Far"/>).</summary>
    public Camera? Camera;
    /// <summary>Vertical field of view in degrees replacing the world camera's (0 = keep). Ignored with an explicit <see cref="Camera"/>.</summary>
    public float FieldOfView;
    /// <summary>Near / far planes replacing the world camera's (0 = keep).</summary>
    public float Near, Far;
    /// <summary>Clear depth first: the pass's objects draw over the world, never into it (a view model).</summary>
    public bool ClearDepth;
    /// <summary>Its materials sample <see cref="SceneTextures"/> (soft particles, refraction): the world pass is grabbed first.</summary>
    public bool ReadsScene;

    internal readonly Camera Derived = new();
}

/// <summary>Per-frame numbers of a <see cref="RenderPipelineSettings"/> (allocation-free; read them any time).</summary>
public sealed class PipelineStats
{
    public struct Pass
    {
        public string Name; public RgPassKind Kind; public double CpuMs, GpuMs;
    }
    /// <summary>Time every pass on the GPU too (one timer query per pass; WebGPU: pass timestamps).</summary>
    public bool GpuTiming;
    /// <summary>Time the whole pipeline frame on the GPU with one timer (ignored while <see cref="GpuTiming"/> is on):
    /// <see cref="FrameGpuMs"/>.</summary>
    public bool FrameGpuTiming;
    /// <summary>GPU ms of the whole pipeline frame (with <see cref="FrameGpuTiming"/>; a few frames late).</summary>
    public double FrameGpuMs;
    public Pass[] Passes = new Pass[64];
    public int PassCount, Declared;
    /// <summary>Bytes of the graph's physical targets, and what the same transients would take unaliased.</summary>
    public long TargetBytes, UnaliasedBytes;
    public int Msaa, Width, Height, FusedPasses;
    /// <summary>Sum of the passes' CPU / GPU ms; <see cref="FrameCpuMs"/> = the whole pipeline frame on the CPU (declare,
    /// cull, allocate, record — the scene renders included).</summary>
    public double CpuMs, GpuMs, FrameCpuMs;
    /// <summary>Bytes held outside the graph's pool: the scene grab (<see cref="SceneTextures"/>) and planar reflections.</summary>
    public long GrabBytes, ReflectionBytes;
    /// <summary>Every GPU byte the pipeline holds for targets.</summary>
    public long TotalBytes => TargetBytes + GrabBytes + ReflectionBytes;

    public override string ToString()
    {
        var sb = new StringBuilder();
        sb.Append($"{{\"w\":{Width},\"h\":{Height},\"msaa\":{Msaa},\"declared\":{Declared},\"executed\":{PassCount},\"fused\":{FusedPasses},\"targetMB\":{TargetBytes / 1048576.0:F2},\"unaliasedMB\":{UnaliasedBytes / 1048576.0:F2},\"grabMB\":{GrabBytes / 1048576.0:F2},\"reflMB\":{ReflectionBytes / 1048576.0:F2},\"totalMB\":{TotalBytes / 1048576.0:F2},\"frameCpuMs\":{FrameCpuMs:F3},\"frameGpuMs\":{FrameGpuMs:F3},\"cpuMs\":{CpuMs:F3},\"gpuMs\":{GpuMs:F3},\"passes\":[");
        for (int i = 0; i < PassCount; i++)
            sb.Append(i > 0 ? "," : "").Append($"{{\"name\":\"{Passes[i].Name}\",\"kind\":\"{Passes[i].Kind}\",\"cpu\":{Passes[i].CpuMs:F3},\"gpu\":{Passes[i].GpuMs:F3}}}");
        return sb.Append("]}").ToString();
    }
}

/// <summary>The engine side of <see cref="RenderPipelineSettings"/>: declares a frame's graph and runs it.</summary>
internal sealed class FramePipeline : IDisposable
{
    private readonly RenderGraph _graph = new();
    private MeshRenderer? _viewRenderer;
    private readonly RgLambdaPass _worldPass, _grabPass, _resolvePass;
    private readonly List<ViewPass> _viewPasses = new();
    private readonly PostRunner _post = new();
    private FroxelFog? _fog;   // [wyrdmark-post]
    private readonly Action _afterOpaque, _beforeDraw, _beforeTransparent, _beforeShadows;   // [wyrdmark-perf-render] + _beforeShadows
    private bool _fogEarly;   // [wyrdmark-perf-render] this frame's froxel fog ran before the shadow passes
    private uint _grabFbo;
    private (int, int) _grabFor;
    private int _stamp;
    private GpuTimer? _frameTimer;

    // this frame
    private MeshRenderer _world = null!;
    private Scene _scene = null!;
    private Camera _cam = null!;
    private WorldEnvironment _env = null!;
    private RenderPipelineSettings _s = null!;
    private int _vw, _vh, _w, _h, _samples;
    private RgTexture _color, _depth, _sceneHdr, _grabC, _grabD, _depth1, _ovD;   // [overlay] _ovD: the overlay passes' depth
    private bool _grab;
    private bool _tar;   // [wyrdmark-ocean] TransparentAfterResolve this frame
    private bool _resolvedThisFrame;
    private RgContext? _ctx;

    /// <summary>A camera pass's graph pass.</summary>
    private sealed class ViewPass : RgPass
    {
        private readonly FramePipeline _p;
        public CameraPass Camera = null!;
        public ViewPass(FramePipeline p) : base("view") { _p = p; }
        protected internal override void Setup(RgBuilder b) => _p.SetupView(Camera, b);
        protected internal override void Execute(RgContext c) => _p.ExecView(Camera, c);
    }

    private static Texture? _black;
    internal static Texture BlackTexture => _black ??= Texture.Create("__pipeline_black", 1, 1, new byte[] { 0, 0, 0, 255 }, TextureOptions.DataTexture, register: false);

    // [bounce] BDV_BOUNCE=1 / 0 switches it on or off in any game that draws through the pipeline
    private static readonly string? BounceEnv = Environment.GetEnvironmentVariable("BDV_BOUNCE");
    private BounceVolume? _bounce;
    private bool _bouncing;

    private bool PlanBounce(BouncedLightSettings settings)
    {
        bool wanted = BounceEnv != "0" && (settings.Enabled || BounceEnv == "1") && BounceVolume.Supported;
        if (wanted)
            BdvEngine.BouncedLight.EnableShaderSupport();
        else if (settings.Running)
        {
            BdvEngine.BouncedLight.Off();
            _bounce?.Dispose();
            _bounce = null;
        }
        settings.Running = wanted;
        return wanted;
    }

    private void GatherBounce()
    {
        var projection = _world.ProjectionOverride ?? _cam.ProjectionOverride ?? _cam.ProjectionMatrix(_vw, _vh);
        var view = _cam.ViewOverride ?? _cam.ViewMatrix;
        if (Rhi.RhiGl.PassLabels)
            Gfx.Rhi?.SetPassLabel("world: bounced light");
        _bounce ??= new BounceVolume();
        if (!_bounce.Run(_s.BouncedLight, _cam, view * projection, _w, _h, (float)Time.Delta))
            BdvEngine.BouncedLight.Off();
    }

    private RgLambdaPass? _motionPass;
    private RgTexture _motion;

    private void SetupMotion(RgBuilder builder)
    {
        builder.Read(_grabD);
        _motion = builder.Create("scene.motion", new RgTextureDesc(_w, _h, RgFormat.Rgba16f));
        builder.SideEffect();
    }

    private void ExecMotion(RgContext context)
    {
        context.BindTarget(_motion);
        var gl = Gfx.Ctx;
        gl.ColorMask(true, true, true, true);
        gl.ClearColor(0f, 0f, 0f, 0f);
        gl.Clear(ClearBufferMask.ColorBufferBit);
        var taa = _taa!;
        if (taa.HavePrev && _viewJitter is { } jitter)
            _world.DrawMotion(taa.VP, taa.PrevVP, taa.VP * jitter);
    }

    /// <summary>[upscale] This frame's sub-pixel offset for the camera passes too (null: they are drawn
    /// unjittered).</summary>
    private Matrix4x4? _viewJitter;

    public FramePipeline()
    {
        _worldPass = new RgLambdaPass("world") { OnSetup = SetupWorld, OnExecute = ExecWorld };
        _grabPass = new RgLambdaPass("grab", RgPassKind.Transfer) { OnSetup = SetupGrab, OnExecute = ExecGrab };
        _resolvePass = new RgLambdaPass("resolve", RgPassKind.Transfer) { OnSetup = SetupResolve, OnExecute = ExecResolve };
        _overlayPass = new RgLambdaPass("overlay-grab", RgPassKind.Transfer) { OnSetup = SetupOverlay, OnExecute = ExecOverlay };   // [overlay]
        _afterOpaque = AfterOpaque;
        _beforeDraw = BeforeDraw;
        _beforeTransparent = BeforeTransparent;
        _beforeShadows = BeforeShadows;
    }

    private static int _maxSamples = -1;
    internal static int MaxSamples()
    {
        if (_maxSamples >= 0)
            return _maxSamples;
        if (!Gfx.HasGpu)
            return 1;
        if (Gfx.IsRhi)
        {
            int m = 1;
            foreach (var c in Gfx.Rhi!.Device.Caps.MultisampleCounts)
                m = Math.Max(m, c);
            _maxSamples = m;
        }
        else
        {
            Gfx.Gl.GetInteger(GLEnum.MaxSamples, out int m);
            _maxSamples = Math.Max(1, m);
        }
        return _maxSamples;
    }

    /// <summary>The sample count a request becomes: the largest power of two ≤ the request the device renders.</summary>
    internal static int EffectiveSamples(int requested)
    {
        if (requested <= 1)
            return 1;
        int max = MaxSamples();
        int s = 1;
        while (s * 2 <= requested && s * 2 <= max)
            s *= 2;
        if (Gfx.IsRhi)
        {
            var counts = Gfx.Rhi!.Device.Caps.MultisampleCounts;
            while (s > 1 && Array.IndexOf(counts, s) < 0)
                s /= 2;
        }
        return s;
    }

    public void Render(MeshRenderer world, Scene scene, Camera cam, WorldEnvironment env, int vw, int vh, int fbW, int fbH)
    {
        if (fbW <= 0 || fbH <= 0)
            return;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        var s = env.Pipeline;
        _world = world;
        _scene = scene;
        _cam = cam;
        _env = env;
        _s = s;
        _vw = vw;
        _vh = vh;
        _w = Math.Max(1, (int)MathF.Round(fbW * Math.Clamp(s.RenderScale, 0.25f, 2f)));
        _h = Math.Max(1, (int)MathF.Round(fbH * Math.Clamp(s.RenderScale, 0.25f, 2f)));
        _samples = EffectiveSamples(s.Msaa);
        _stamp++;
        if (_stamp == 0)
            _stamp = 1;

        var g = _graph;
        Engine.AllocProbe(null);   // [wyrdmark-perf-render] BDV_ALLOC_PHASES
        if (PipeStatsEvery > 0)
            s.Stats.GpuTiming = true;   // [malleus-perf] BDV_PIPESTATS=N
        g.GpuTiming = s.Stats.GpuTiming;
        bool frameTimer = s.Stats.FrameGpuTiming && !s.Stats.GpuTiming;
        if (frameTimer)
            (_frameTimer ??= new GpuTimer(30)).Begin();
        g.Begin();
        var backbuffer = g.ImportBackbuffer(fbW, fbH);

        // what reads the world's colour / depth before post?
        _post.Prepare(s.Post, env);
        bool viewsRead = false;
        int views = 0;
        foreach (var p in s.Passes)
            if (p.Enabled)
            {
                views++;
                viewsRead |= p.ReadsScene;
            }
        _grab = viewsRead || _post.NeedsDepth;
        // [wyrdmark-post] effects inside the world pass after the opaque lanes (GTAO) read the opaque grab
        _afterOpaqueFx.Clear();
        _opaqueReaders = false;
        foreach (var e in s.Post.Effects)
        {
            if (!e.Enabled)
                continue;
            if (e.Phase == EffectPhase.AfterOpaque && e is GtaoEffect gt)
                _afterOpaqueFx.Add(gt);
            if (e.WantsOpaqueGrab)
                _opaqueReaders = true;
        }
        _bouncing = PlanBounce(s.BouncedLight);
        _opaqueReaders |= _bouncing;
        _needOpaque = s.OpaqueGrab || _afterOpaqueFx.Count > 0 || _opaqueReaders;
        // the post chain's "opaque" colour survives the frame when no camera pass needs the whole world's colour grabbed
        _grabColor = viewsRead;
        _taa = null;
        foreach (var e in s.Post.Effects)
        {
            if (e is DepthOfFieldEffect dof)
                dof._opaqueValid = _opaqueReaders && !viewsRead;
            if (e is TaaEffect t && t.Enabled && t.Weight > 0)
            {
                _taa = t;
                t.OpaqueValid = _opaqueReaders && !viewsRead;
                t.PlanUpscale(_w, _h, fbW, fbH);   // [upscale]
            }
            if (e is SunShaftsEffect ss && ss.Enabled)
                ss.Frame(cam, env, vw, vh);
            if (e is MotionBlurEffect mb && mb.Enabled)
                mb.Frame(cam, vw, vh);
            if (e is GtaoEffect go && go.Enabled && !go.BeforeTransparents)
                go.Frame(cam, vw, vh);
        }
        if (_needOpaque || _grab || viewsRead)
            SceneTextures.Allocate(_w, _h);
        _grabC = _grabD = RgTexture.None;
        if (_needOpaque || _grab)
        {
            var gd = new RgTextureDesc(_w, _h, RgFormat.Rgba16f);
            _grabC = g.Import("scene.color", SceneTextures.ColorName, gd);
            _grabD = g.Import("scene.depth", SceneTextures.DepthName, new RgTextureDesc(_w, _h, RgFormat.Depth32f));
        }

        _tar = s.TransparentAfterResolve && _samples > 1 && views == 0;   // [wyrdmark-ocean]
        g.Add(_worldPass);
        if (_grab)
            g.Add(_grabPass);
        int vi = 0;
        foreach (var p in s.Passes)
        {
            if (!p.Enabled)
                continue;
            if (vi == _viewPasses.Count)
                _viewPasses.Add(new ViewPass(this));
            var vp = _viewPasses[vi++];
            vp.Name = p.Name;
            vp.Camera = p;
            g.Add(vp);
        }
        // [overlay] a camera pass that clears depth (a first-person viewmodel) draws over the world AFTER the grab, so the post
        // chain's depth there is the world behind it: an effect that reads depth (AO) would print the world onto a held staff
        // or scroll. When the chain asks (bdvOverlay), the depth those passes left — theirs alone, cleared to far — is grabbed
        // once after them.
        _ovD = RgTexture.None;
        bool upscaling = _taa is { Upscaling: true };   // [upscale] it reprojects first-person layers on their own
        if (_grab && (_post.NeedsOverlay || upscaling) && SceneTextures.OverlayMask)
        {
            bool overlay = false;
            foreach (var cp in s.Passes)
                if (cp.Enabled && cp.ClearDepth)
                {
                    overlay = true;
                    break;
                }
            if (overlay)
            {
                _ovD = g.Import("scene.overlay", SceneTextures.OverlayDepthName, new RgTextureDesc(_w, _h, RgFormat.Depth32f));
                g.Add(_overlayPass);
            }
        }
        if (_taa != null)
            _taa.OverlayValid = _ovD.IsValid;   // [upscale]
        if (_tar)
        {
        }   // [wyrdmark-ocean] (the world pass resolved before its transparent lane: _sceneHdr is its output)
        else if (_samples > 1)
            g.Add(_resolvePass);
        else
            _sceneHdr = _color;

        if (_taa is { Upscaling: true })   // [upscale] what moved on its own since the last frame
        {
            world.TrackMotion = _taa.ObjectMotion;
            _motionPass ??= new RgLambdaPass("motion") { OnSetup = SetupMotion, OnExecute = ExecMotion };
            g.Add(_motionPass);
            _taa.Motion = _motion;
        }
        else
            world.TrackMotion = false;

        var depthForPost = _grab ? _grabD : RgTexture.None;
        _post.Declare(g, this, _sceneHdr, depthForPost, _ovD, backbuffer, _w, _h, fbW, fbH);

        SceneTextures.Info = new Vector4(1f / _w, 1f / _h, _grab || _needOpaque ? 1f : 0f, MathF.Log2(_w));   // [wyrdmark-post] _needOpaque   // [integration] .w = log2 width (transmission's lod scale)
        SceneTextures.DepthProj = SceneTextures.ProjTerms(cam.ProjectionOverride ?? cam.ProjectionMatrix(vw, vh));
        // [wyrdmark-post] TAA: the world pass renders with this frame's sub-pixel jitter (the fog grid and TAA's reprojection
        // use the unjittered camera)
        Matrix4x4? prevProjOverride = world.ProjectionOverride;
        _viewJitter = null;
        if (_taa != null && cam.Mode == ProjectionMode.Perspective)
        {
            var baseProj = cam.ProjectionOverride ?? cam.ProjectionMatrix(vw, vh);
            var j = _taa.NextJitter(_w, _h);
            var jt = Matrix4x4.Identity;
            jt.M41 = j.X;
            jt.M42 = j.Y;
            world.ProjectionOverride = baseProj * jt;
            _viewJitter = _taa.Upscaling ? jt : null;   // [upscale]
            var vpNow = (cam.ViewOverride ?? cam.ViewMatrix) * baseProj;
            if (_taa.VP != default)
            {
                _taa.PrevVP = _taa.VP;
                _taa.HavePrev = true;
            }
            _taa.VP = vpNow;
        }
        Engine.AllocProbe("alloc.pipe.declare");   // [wyrdmark-perf-render]
        Gfx.Rhi?.BeginDeferrable();   // [malleus-perf] the frame's passes may skip draws whose pipeline is still being created
        try
        {
            g.Execute();
        }
        finally { Gfx.Rhi?.EndDeferrable(); VolumetricFog.Active = false; world.ProjectionOverride = prevProjOverride; }   // [wyrdmark-post]
        Engine.AllocProbe("alloc.pipe.execute");   // [wyrdmark-perf-render]
        if (Rhi.RhiGl.PassLabels)
            Gfx.Rhi?.SetPassLabel("after the frame graph (HUD, 2D, present)");   // [malleus-perf2] BDV_GPU_PASSES
        _ctx = null;
        if (frameTimer)
        {
            _frameTimer!.End();
            s.Stats.FrameGpuMs = _frameTimer.Ms;
        }

        // the frame's state for the next passes of the engine (immediate mode, HUD)
        var gl = Gfx.Ctx;
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, Gfx.DefaultFramebuffer);
        gl.Viewport(0, 0, (uint)fbW, (uint)fbH);
        gl.Enable(EnableCap.DepthTest);
        gl.Enable(EnableCap.CullFace);
        gl.Enable(EnableCap.Blend);
        gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        SceneTextures.Info = SceneTextures.Info with
        {
            Z = 0f
        };   // outside the pipeline's passes the grab is last frame's
        CollectStats(fbW, fbH);
        s.Stats.GrabBytes = SceneTextures.Bytes;
        long rb = 0;
        foreach (var r in PlanarReflection.Active)
            rb += r.TargetBytes;
        s.Stats.ReflectionBytes = rb;
        s.Stats.FrameCpuMs = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        if (PipeStatsEvery > 0 && ++_pipeStatsN % PipeStatsEvery == 0)
            Console.WriteLine("[pipestats] " + s.Stats);   // [malleus-perf]
    }

    /// <summary>[malleus-perf] <c>BDV_PIPESTATS=N</c>: time every frame-graph pass on the GPU (pass timestamps / timer queries)
    /// and print the pipeline's stats (CPU + GPU ms per pass, target memory) every N frames. A measurement aid: the
    /// per-pass timers make WebGPU submit the timed encoders synchronously.</summary>
    internal static readonly int PipeStatsEvery = int.TryParse(Environment.GetEnvironmentVariable("BDV_PIPESTATS"), out var pse) ? pse : 0;
    private int _pipeStatsN;

    // ── world ──
    private void SetupWorld(RgBuilder b)
    {
        _color = b.Create(_samples > 1 ? "scene.hdr.msaa" : "scene.hdr", new RgTextureDesc(_w, _h, RgFormat.Rgba16f, _samples));
        _depth = b.Create(_samples > 1 ? "scene.depth.msaa" : "scene.depth", new RgTextureDesc(_w, _h, RgFormat.Depth32f, _samples));
        if (_needOpaque)
        {
            b.Write(_grabC);
            b.Write(_grabD);
        }   // [wyrdmark-post] (was OpaqueGrab)
        if (_tar)
        {
            // [wyrdmark-ocean] the resolved image the transparent lane continues in, and its single-sampled depth
            _sceneHdr = b.Create("scene.resolved", new RgTextureDesc(_w, _h, RgFormat.Rgba16f));
            _depth1 = b.Create("scene.depth.resolved", new RgTextureDesc(_w, _h, RgFormat.Depth32f));
        }
        else
            _depth1 = RgTexture.None;
        b.SideEffect();   // reflections / grabs it renders are observed by materials
    }

    private void ExecWorld(RgContext c)
    {
        _ctx = c;
        // bound (the shadow passes restore it) but cleared only in BeforeDraw, after the shadow and reflection passes: the
        // world's colour and depth are cleared by the load op of the pass that draws them — no clear-only pass, no reload
        c.BindTarget(_color, _depth);
        var gl = Gfx.Ctx;
        gl.Disable(EnableCap.ScissorTest);
        if (EarlyClear)
            ClearWorld(gl);
        SceneState(gl);
        var w = _world;
        w.ForceHdr = true;
        w.TargetSamples = _samples;
        w.AfterOpaque = _needOpaque ? _afterOpaque : null;   // [wyrdmark-post] (was OpaqueGrab)
        w.AfterOpaqueAlways = _afterOpaqueFx.Count > 0 || _opaqueReaders;
        // [integration] one opaque capture: with the pipeline's grab on, transmissive materials refract it (no second grab)
        var prevScene = w.ExternalSceneColor;
        if (_s.OpaqueGrab)
            w.ExternalSceneColor = SceneTextures.Opaque;
        w.BeforeDraw = _beforeDraw;
        w.BeforeShadows = _beforeShadows;   // [wyrdmark-perf-render]
        w.ShadowReceiverCull = _viewPasses.Count == 0 || !AnyViewPass();   // [wyrdmark-perf-render] every sun-shadow receiver is in this camera's view
        _fogEarly = false;
        _opaqueDepthGrabbed = false;
        w.BeforeTransparent = _tar ? _beforeTransparent : null;   // [wyrdmark-ocean]
        w.RecordStamp = _stamp;
        _resolvedThisFrame = false;
        // [wyrdmark-gpuprof] TransparentAfterResolve: the opaque lanes' passes resolve as they store (RhiGl.AutoResolve.cs) —
        // the resolve blit then finds the image done instead of re-loading every sample (scene.resolved lives in this pass)
        if (_tar && Gfx.Rhi is { } arRhi)
            arRhi.SetAutoResolve(arRhi.RenderbufferOf(c.Gl(_color)), c.GpuTexture(_sceneHdr));   // (multisampled targets are renderbuffers)
        Engine.AllocProbe("alloc.pipe.prework");   // [wyrdmark-perf-render]
        try
        {
            w.Render(_scene, _cam, _env, _vw, _vh);
        }
        finally { Engine.AllocProbe("alloc.pipe.world"); w.ForceHdr = false; w.AfterOpaque = null; w.AfterOpaqueAlways = false; w.BeforeDraw = null; w.BeforeShadows = null; w.ShadowReceiverCull = false; w.BeforeTransparent = null; w.RecordStamp = 0; w.ExternalSceneColor = prevScene; }
        if (_tar && !_resolvedThisFrame)
            ResolveWorld(c);   // [wyrdmark-ocean] (a render that drew no lanes still leaves the resolved image)
        if (w.CensusPending)
            w.CensusFinish(c.GpuTexture(_depth));   // [malleus-perf2] BDV_CENSUS: the census frame's depth (diagnostics)
        if (Graphics.OverdrawCount.Armed)
            Graphics.OverdrawCount.AfterWorld(c.GpuTexture(_color));   // [malleus-perf2] BDV_OVERDRAW (measurement only)
    }

    private static void SceneState(GfxContext gl)
    {
        gl.ColorMask(true, true, true, true);   // [malleus-glue2] a pass starts writing colour, whatever the last draw masked (#70)
        gl.DepthMask(true);
        gl.Enable(EnableCap.DepthTest);
        gl.DepthFunc(DepthFunction.Lequal);
        gl.Enable(EnableCap.CullFace);
        gl.CullFace(TriangleFace.Back);
        gl.Enable(EnableCap.Blend);
        gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
    }

    /// <summary>Inside the world pass, between its opaque and transparent lanes: the opaque world into the grab textures.</summary>
    private void AfterOpaque()
    {
        if (_ctx == null)
            return;
        // [wyrdmark-ocean] TransparentAfterResolve: resolve first, so the grab is two plain copies of the single-sampled images
        // and GTAO composites onto the resolved colour (its factor is per pixel: the same as compositing every sample)
        if (_tar && !_resolvedThisFrame)
            ResolveWorld(_ctx);
        GrabNow(_ctx);
        // [wyrdmark-perf-render] the resolved depth as it was copied (ExecGrab compares)
        if (_tar && _resolvedThisFrame && _ctx.GpuTexture(_depth1) is { } d1)
        {
            _opaqueDepthGrabbed = true;
            _opaqueDepthWrites = d1.DepthWrites;
        }
        if (_bouncing)
            GatherBounce();
        // [wyrdmark-post] GTAO: from the opaque depth, composited onto the opaque colour before the transparent lane
        foreach (var fx in _afterOpaqueFx)
            fx.AfterOpaque(_w, _h, _cam, _vw, _vh, 0, _rebindWorld);
        BindWorld(_ctx);
    }

    /// <summary>[wyrdmark-ocean] The world pass's current target: the multisampled images, or after TransparentAfterResolve's
    /// resolve the single-sampled ones.</summary>
    private void BindWorld(RgContext c)
    {
        if (_tar && _resolvedThisFrame)
            c.BindTarget(_sceneHdr, _depth1);
        else
            c.BindTarget(_color, _depth);
    }

    /// <summary>[wyrdmark-ocean] TransparentAfterResolve: right before the transparent lane (after the opaque grab and the
    /// after-opaque effects) — the resolve, when the grab did not already do it; the transparent lane continues single-sampled.</summary>
    private void BeforeTransparent()
    {
        if (_ctx != null && !_resolvedThisFrame)
            ResolveWorld(_ctx);
    }

    /// <summary>[wyrdmark-ocean] The multisampled world resolved (colour) and its depth reduced to single-sampled (sample 0).</summary>
    private void ResolveWorld(RgContext c)
    {
        var gl = Gfx.Ctx;
        uint src = _graph.FramebufferOf(_color, _depth);
        uint dst = _graph.FramebufferOf(_sceneHdr, _depth1);
        gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, src);
        gl.BindFramebuffer(FramebufferTarget.DrawFramebuffer, dst);
        gl.Disable(EnableCap.ScissorTest);
        gl.BlitFramebuffer(0, 0, _w, _h, 0, 0, _w, _h, ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit, BlitFramebufferFilter.Nearest);
        _resolvedThisFrame = true;
        c.BindTarget(_sceneHdr, _depth1);
        FullscreenPass.ForgetBindings();
        SceneState(gl);
    }
    private readonly List<GtaoEffect> _afterOpaqueFx = new();   // [wyrdmark-post]
    private bool _needOpaque, _opaqueReaders, _grabColor = true;
    private TaaEffect? _taa;
    private Action? _rebindWorldA;
    private Action _rebindWorld => _rebindWorldA ??= () => { BindWorld(_ctx!); SceneState(Gfx.Ctx); };   // [wyrdmark-ocean] BindWorld

    private bool AnyViewPass()
    {
        foreach (var p in _s.Passes)
            if (p.Enabled)
                return true;
        return false;
    }

    /// <summary>[wyrdmark-perf-render] Inside the world pass, before its shadow passes: the froxel fog when it reads no shadow map
    /// (<see cref="FroxelFog.CanRunEarly"/>) — recorded ahead of the depth passes, which then run alongside it on the GPU.</summary>
    private void BeforeShadows()
    {
        if (_ctx == null || !_s.VolumetricFog.Enabled || _cam.Mode != ProjectionMode.Perspective || !FroxelFog.CanRunEarly(_s, _s.VolumetricFog))
            return;
        if (Rhi.RhiGl.PassLabels)
            Gfx.Rhi?.SetPassLabel("world: volumetric fog");
        (_fog ??= new FroxelFog()).Run(_s, _s.VolumetricFog, _world, _cam, _env, _vw, _vh, _w, _h, early: true);
        _fogEarly = true;
    }

    /// <summary>Inside the world pass, after its shadow passes: the visible planar reflections, then the world target's clear.</summary>
    private void BeforeDraw()
    {
        if (_ctx == null)
            return;
        // [wyrdmark-post] the froxel fog: after this frame's shadow passes (it reads the cascades), before anything shades
        // ([wyrdmark-perf-render] unless it ran before them: then only the march's copy of the cascades is filled in)
        if (_s.VolumetricFog.Enabled && _cam.Mode == ProjectionMode.Perspective)
        {
            if (_fogEarly && _fog != null)
                _fog.AfterShadows(_s.VolumetricFog, _world);
            else
            {
                if (Rhi.RhiGl.PassLabels)
                    Gfx.Rhi?.SetPassLabel("world: volumetric fog");
                (_fog ??= new FroxelFog()).Run(_s, _s.VolumetricFog, _world, _cam, _env, _vw, _vh, _w, _h);
            }
        }
        VolumetricFog.Active = false;   // reflections see the classic fog only (another camera)
        if (PlanarReflection.Active.Count > 0)
            PlanarReflection.RenderAll(this, _world, _scene, _cam, _env, _vw, _vh);
        VolumetricFog.Active = _s.VolumetricFog.Enabled && _fog?.Integrated != null && _cam.Mode == ProjectionMode.Perspective && !NoApplyDiag;
        _ctx.BindTarget(_color, _depth);
        var gl = Gfx.Ctx;
        gl.Disable(EnableCap.ScissorTest);
        if (!EarlyClear)
            ClearWorld(gl);
        SceneState(gl);
    }

    internal static readonly bool EarlyClear = Environment.GetEnvironmentVariable("BDV_PIPE_EARLYCLEAR") == "1";   // A/B of the deferred clear
    internal static readonly bool NoApplyDiag = Environment.GetEnvironmentVariable("BDV_VOLFOG_NOAPPLY") == "1";   // [wyrdmark-bgpu] fog cost A/B: computed, applied nowhere

    private void ClearWorld(GfxContext gl)
    {
        var cc = _s.ClearColor ?? new Vector4(_env.Sky, 1f);
        gl.ColorMask(true, true, true, true);
        gl.DepthMask(true);
        gl.ClearColor(cc.X, cc.Y, cc.Z, cc.W);
        gl.ClearDepth(1.0);
        gl.Clear((uint)(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit));
    }

    // ── grab ──
    private void SetupGrab(RgBuilder b)
    {
        if (_tar)
        {
            b.Read(_sceneHdr);
            b.Read(_depth1);
        }
        else
        {
            b.Read(_color);
            b.Read(_depth);
        }   // [wyrdmark-ocean]
        b.Write(_grabC);
        b.Write(_grabD);
    }
    private void ExecGrab(RgContext c)
    {
        // [perf] if the grab was only requested for CameraPasses (not post depth), skip it when no reading pass has any node on its layers
        if (!_post.NeedsDepth && _scene.Root._layerStamp == _stamp)
        {
            bool anyReader = false;
            foreach (var p in _s.Passes)
                if (p.Enabled && p.ReadsScene && (_scene.Root._subtreeLayers & p.Layers) != 0)
                {
                    anyReader = true;
                    break;
                }
            if (!anyReader)
            {
                SkippedRegrabs++;
                return;
            }
        }
        // [wyrdmark-perf-render] depth only, after the transparent lane: when nothing wrote the resolved depth since the opaque
        // grab copied it (no transparent draw writes depth: motes, fx, glass — the water does), the grab already holds exactly
        // that depth: no copy (BDV_REGRAB=1 / RegrabAB keeps it)
        if (!_grabColor && _tar && _resolvedThisFrame && _opaqueDepthGrabbed && !RegrabEnv && !RegrabAB && c.GpuTexture(_depth1) is { } d1 && d1.DepthWrites == _opaqueDepthWrites)
        {
            SkippedRegrabs++;
            return;
        }
        GrabNow(c, _grabColor);
    }
    private bool _opaqueDepthGrabbed;
    private long _opaqueDepthWrites;
    internal static readonly bool RegrabEnv = Environment.GetEnvironmentVariable("BDV_REGRAB") == "1";
    internal static bool RegrabAB;
    /// <summary>[wyrdmark-perf-render] Post-chain depth grabs skipped because the opaque grab's depth was still current.</summary>
    public static long SkippedRegrabs;

    private void GrabNow(RgContext c, bool color = true)   // [wyrdmark-post] color: false = depth only (keeps the opaque colour)
    {
        var gl = Gfx.Ctx;
        // [wyrdmark-ocean] TransparentAfterResolve: grab the single-sampled images (plain copies) once they exist
        uint src = _tar && _resolvedThisFrame ? _graph.FramebufferOf(_sceneHdr, _depth1) : _graph.FramebufferOf(_color, _depth);
        if (_grabFbo == 0)
            _grabFbo = gl.GenFramebuffer();
        if (_grabFor != (SceneTextures.Width, SceneTextures.Height))
        {
            // (re)attach only when the grab textures were reallocated: re-attaching every frame re-resolves the framebuffer
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, _grabFbo);
            gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, SceneTextures.ColorName, 0);
            gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment, TextureTarget.Texture2D, SceneTextures.DepthName, 0);
            _grabFor = (SceneTextures.Width, SceneTextures.Height);
        }
        gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, src);
        gl.BindFramebuffer(FramebufferTarget.DrawFramebuffer, _grabFbo);
        gl.Disable(EnableCap.ScissorTest);
        gl.BlitFramebuffer(0, 0, _w, _h, 0, 0, _w, _h, color ? ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit : ClearBufferMask.DepthBufferBit, BlitFramebufferFilter.Nearest);
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, src);
        FullscreenPass.ForgetBindings();
    }

    // ── [overlay] the overlay passes' depth (after the camera passes) ──
    private readonly RgLambdaPass _overlayPass;
    private uint _ovFbo;
    private (int, int) _ovFor;
    private void SetupOverlay(RgBuilder b)
    {
        b.Read(_depth);
        b.Write(_ovD);
    }
    private void ExecOverlay(RgContext c)
    {
        var gl = Gfx.Ctx;
        uint src = _graph.FramebufferOf(_color, _depth);
        if (_ovFbo == 0)
            _ovFbo = gl.GenFramebuffer();
        if (_ovFor != (SceneTextures.Width, SceneTextures.Height))
        {
            // (as the grab: re-attach only when the textures were reallocated; the colour is attached for completeness, never written)
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, _ovFbo);
            gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, SceneTextures.ColorName, 0);
            gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment, TextureTarget.Texture2D, SceneTextures.OverlayDepthName, 0);
            _ovFor = (SceneTextures.Width, SceneTextures.Height);
        }
        gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, src);
        gl.BindFramebuffer(FramebufferTarget.DrawFramebuffer, _ovFbo);
        gl.Disable(EnableCap.ScissorTest);
        gl.BlitFramebuffer(0, 0, _w, _h, 0, 0, _w, _h, ClearBufferMask.DepthBufferBit, BlitFramebufferFilter.Nearest);
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, src);
        FullscreenPass.ForgetBindings();
    }

    // ── camera passes ──
    private void SetupView(CameraPass p, RgBuilder b)
    {
        if (p.ReadsScene && _grab)
        {
            b.Read(_grabC);
            b.Read(_grabD);
        }
        b.ReadWrite(_color);
        b.ReadWrite(_depth);
    }

    private void ExecView(CameraPass p, RgContext c)
    {
        // [perf] skip binding the world target and walking the scene when no node in the scene matches this view's layers
        if (!p.ClearDepth && _scene.Root._layerStamp == _stamp && (_scene.Root._subtreeLayers & p.Layers) == 0)
            return;
        _ctx = c;
        c.BindTarget(_color, _depth);
        var gl = Gfx.Ctx;
        if (p.ClearDepth)
        {
            gl.DepthMask(true);
            gl.ClearDepth(1.0);
            gl.Clear((uint)ClearBufferMask.DepthBufferBit);
        }
        SceneState(gl);
        var cam = ViewCamera(p);
        var r = _viewRenderer ??= new MeshRenderer();
        r.SharedFrame = _world;
        r.NoGpuScene = true;
        r.NoSky = true;
        r.ForceHdr = true;
        r.LayerMaskOverride = p.Layers;
        r.PruneStamp = _stamp;
        // [upscale] the camera passes gather detail over frames like the world does
        r.ProjectionOverride = _viewJitter is { } jitter ? cam.ProjectionMatrix(_vw, _vh) * jitter : null;
        bool readsNow = p.ReadsScene && _grab;
        var info = SceneTextures.Info;
        SceneTextures.Info = info with
        {
            Z = readsNow ? 1f : 0f
        };
        VolumetricFog.Active = _s.VolumetricFog.Enabled && _fog?.Integrated != null && p.Camera == null;   // [wyrdmark-post]
        try
        {
            r.RenderRoot(_scene.Root, null, cam, _env, _vw, _vh);
        }
        finally { r.SharedFrame = null; r.PruneStamp = 0; SceneTextures.Info = info; }
    }

    private Camera ViewCamera(CameraPass p)
    {
        if (p.Camera != null)
            return p.Camera;
        var d = p.Derived;
        var w = _cam;
        d.Mode = w.Mode;
        d.Position = w.Position;
        d.Target = w.Target;
        d.Up = w.Up;
        d.FieldOfView = p.FieldOfView > 0 ? p.FieldOfView * MathF.PI / 180f : w.FieldOfView;
        d.Near = p.Near > 0 ? p.Near : w.Near;
        d.Far = p.Far > 0 ? p.Far : w.Far;
        d.OrthoLeft = w.OrthoLeft;
        d.OrthoRight = w.OrthoRight;
        d.OrthoBottom = w.OrthoBottom;
        d.OrthoTop = w.OrthoTop;
        d.ViewOverride = w.ViewOverride;
        d.ProjectionOverride = p.FieldOfView > 0 || p.Near > 0 || p.Far > 0 ? null : w.ProjectionOverride;
        d.X = w.X;
        d.Y = w.Y;
        d.Zoom = w.Zoom;
        d.LayerMask = p.Layers;
        return d;
    }

    // ── resolve ──
    private void SetupResolve(RgBuilder b)
    {
        b.Read(_color);
        _sceneHdr = b.Create("scene.resolved", new RgTextureDesc(_w, _h, RgFormat.Rgba16f));
    }

    private void ExecResolve(RgContext c)
    {
        var gl = Gfx.Ctx;
        uint src = _graph.FramebufferOf(_color, RgTexture.None);
        uint dst = _graph.FramebufferOf(_sceneHdr, RgTexture.None);
        gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, src);
        gl.BindFramebuffer(FramebufferTarget.DrawFramebuffer, dst);
        gl.Disable(EnableCap.ScissorTest);
        gl.BlitFramebuffer(0, 0, _w, _h, 0, 0, _w, _h, ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Nearest);
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, dst);
    }

    private void CollectStats(int fbW, int fbH)
    {
        var st = _s.Stats;
        st.Width = fbW;
        st.Height = fbH;
        st.Msaa = _samples;
        st.TargetBytes = _graph.PoolBytes;
        st.UnaliasedBytes = _graph.UnaliasedBytes;
        st.Declared = _graph.DeclaredPasses;
        st.FusedPasses = _post.FusedPassCount;
        int n = 0;
        double cpu = 0, gpu = 0;
        _statsSink ??= (pass, live) =>
        {
            if (!live)
                return;
            var stt = _s.Stats;
            if (_statN == stt.Passes.Length)
                Array.Resize(ref stt.Passes, stt.Passes.Length * 2);
            double gms = pass.Timer?.Ms ?? 0;
            stt.Passes[_statN++] = new PipelineStats.Pass { Name = pass.Name, Kind = pass.Kind, CpuMs = pass.CpuMs, GpuMs = gms };
            _statCpu += pass.CpuMs;
            _statGpu += gms;
        };
        _statN = 0;
        _statCpu = 0;
        _statGpu = 0;
        _graph.ForEachPass(_statsSink);
        n = _statN;
        cpu = _statCpu;
        gpu = _statGpu;
        st.PassCount = n;
        st.CpuMs = cpu;
        st.GpuMs = gpu;
        if (Gfx.IsRhi && st.GpuTiming)
            AttributeEndToEnd(st);   // [malleus-perf] (only with per-pass timers)
    }

    /// <summary>[malleus-perf] WebGPU per-pass GPU time, end to end. On a tile GPU consecutive render passes overlap (the next
    /// pass's vertex work starts under this one's fragments) and a pass's begin timestamp can be taken long before its work
    /// runs, so each pass's own begin→end span over-counts (MALLEUS: FXAA "7–16 ms", the passes summing to 38 ms in a 17 ms
    /// frame). The queue finishes passes in order, so a pass is charged from the previous pass's end (or its own begin, when
    /// the GPU was idle in between) to its own end: the charges sum to the union of the passes' intervals — the frame's
    /// GPU busy time (RhiGl.GpuFrameMs). Uses the newest sample of each pass timer (one frame).</summary>
    private void AttributeEndToEnd(PipelineStats st)
    {
        int n = 0;
        if (_e2e.Length < st.PassCount)
        {
            _e2e = new (int, ulong, ulong)[st.PassCount * 2];
        }
        int k = 0;
        _graph.ForEachPass(_e2eSink ??= (pass, live) =>
        {
            if (!live)
                return;
            int i = _e2eIdx++;
            var t = pass.Timer;
            if (t != null && t.LastEndNs > 0)
                _e2e[_e2eN++] = (i, t.LastBeginNs, t.LastEndNs);
        });
        n = _e2eN;
        _e2eN = 0;
        _e2eIdx = 0;
        if (n == 0)
            return;
        // insertion sort by end (tens of passes)
        for (int i = 1; i < n; i++)
        {
            var x = _e2e[i];
            int j = i - 1;
            while (j >= 0 && _e2e[j].e > x.e)
            {
                _e2e[j + 1] = _e2e[j];
                j--;
            }
            _e2e[j + 1] = x;
        }
        ulong prevEnd = 0;
        double sum = 0;
        for (k = 0; k < n; k++)
        {
            var (idx, b, e) = _e2e[k];
            ulong start = Math.Max(b, prevEnd);
            double ms = e > start ? (e - start) / 1e6 : 0;
            if (idx < st.PassCount)
                st.Passes[idx].GpuMs = ms;
            sum += ms;
            prevEnd = Math.Max(prevEnd, e);
        }
        st.GpuMs = sum;
    }
    private (int i, ulong b, ulong e)[] _e2e = new (int, ulong, ulong)[64];
    private int _e2eN, _e2eIdx;
    private Action<RgPass, bool>? _e2eSink;
    private Action<RgPass, bool>? _statsSink;
    private int _statN; private double _statCpu, _statGpu;

    public void Dispose()
    {
        _graph.Dispose();
        _post.Dispose();
        _fog?.Dispose();   // [wyrdmark-post]
        _bounce?.Dispose();
        _viewRenderer?.Dispose();
        if (_grabFbo != 0)
            Gfx.Ctx.DeleteFramebuffer(_grabFbo);
        if (_ovFbo != 0)
            Gfx.Ctx.DeleteFramebuffer(_ovFbo);   // [overlay]
    }
}

/// <summary>Turns a <see cref="PostChain"/> into fused passes (cached per structure) and declares them.</summary>
internal sealed class PostRunner : IDisposable
{
    private sealed class Step
    {
        public PostEffect[] Producers = Array.Empty<PostEffect>();
        public PostEffect[] Effects = Array.Empty<PostEffect>();
        public FusedProgram Program = null!;
        public bool Display;
        public RgLambdaPass Pass = null!;
        public RgTexture Input, Output, Depth, Scene, Overlay;
        public bool Last;
        public bool WriteBackbuffer;
        public int OutW, OutH;
    }

    private const string UpscaleFragGlsl = @"#version 410 core
in vec2 v_uv;
out vec4 fragColor;
uniform sampler2D u_input;
void main() {
    fragColor = vec4(texture(u_input, v_uv).rgb, 1.0);
}
";

    private readonly List<PostEffect> _active = new();
    private readonly List<PostEffect> _planFor = new();
    private readonly List<Step> _steps = new();
    private readonly Dictionary<string, FusedProgram> _programs = new();
    private readonly ToneMapEffect _defaultTone = new();
    private readonly EffectBinder _binder = new();
    private readonly PostContext _pctx = new();
    private RgLambdaPass? _upscalePass;
    private FullscreenShader? _upscaleShader;
    private Shader.Location _upscaleInputLoc;
    private RgTexture _upscaleInput;
    private RgTexture _upscaleOutput;
    public bool NeedsDepth
    {
        get; private set;
    }
    /// <summary>[overlay] An effect of the chain calls bdvOverlay (the pipeline grabs the overlay passes' depth for it).</summary>
    public bool NeedsOverlay
    {
        get; private set;
    }
    public int FusedPassCount => _steps.Count;
    private Vector4 _depthProj;

    public void Prepare(PostChain chain, WorldEnvironment env)
    {
        _active.Clear();
        foreach (var e in chain.Effects)
            if (e.Enabled && e.Phase == EffectPhase.Post)
                _active.Add(e);   // [wyrdmark-post] AfterOpaque effects run in the world pass
        if (_active.Count == 0)
        {
            var pf = env.PostFx;
            _defaultTone.Curve = pf.Enabled ? pf.Tonemap : TonemapMode.None;
            _defaultTone.Exposure = pf.Enabled ? pf.Exposure : 1f;
            _defaultTone.Srgb = pf.SrgbOutput;
            _defaultTone.Gamma = pf.SrgbOutput ? 2.2f : pf.Gamma;
            _active.Add(_defaultTone);
        }
        if (!SamePlan())
            Plan();
        NeedsDepth = false;
        NeedsOverlay = false;
        foreach (var s in _steps)
        {
            NeedsDepth |= s.Program.NeedsDepth;
            NeedsOverlay |= s.Program.NeedsOverlay;
        }
    }

    private readonly List<int> _planVariants = new();
    private bool _planFastFxaa;

    private bool SamePlan()
    {
        if (_planFastFxaa != FxaaEffect.FastLumaActive)
            return false;
        if (_planFor.Count != _active.Count)
            return false;
        for (int i = 0; i < _active.Count; i++)
            if (!ReferenceEquals(_planFor[i], _active[i]) || _planVariants[i] != _active[i].Variant)
                return false;
        return true;
    }

    private void Plan()
    {
        _planFastFxaa = FxaaEffect.FastLumaActive;
        _planFor.Clear();
        _planFor.AddRange(_active);
        _planVariants.Clear();
        foreach (var e in _active)
            _planVariants.Add(e.Variant);
        _steps.Clear();
        var rawSteps = new List<(PostEffect[] Effects, PostEffect[] Producers, bool Display)>();
        var cur = new List<PostEffect>();
        List<PostEffect>? producers = null;
        bool hasGather = false, hasColor = false;
        void Close()
        {
            if (cur.Count == 0)
                return;
            var effects = cur.ToArray();
            rawSteps.Add((effects, producers?.ToArray() ?? Array.Empty<PostEffect>(), effects.Any(e => e.OutputsDisplay)));
            cur.Clear();
            producers = null;
            hasGather = hasColor = false;
        }
        foreach (var e in _active)
        {
            // a pass is  Distort* Gather? (Color | Distort)*  — a new one starts where an effect must read the previous one's
            // output around the pixel; producers reading the scene need no break
            if (e.IsProducer && !e.ReadsScene && cur.Count > 0)
                Close();
            if (e.Stage == EffectStage.Gather && (hasGather || hasColor))
                Close();
            if (e.IsProducer)
                (producers ??= new()).Add(e);
            cur.Add(e);
            if (e.Stage == EffectStage.Gather)
                hasGather = true;
            if (e.Stage == EffectStage.Color)
                hasColor = true;
        }
        Close();
        for (int i = 0; i < rawSteps.Count; i++)
        {
            var (effects, prods, display) = rawSteps[i];
            // [perf] when a Display step feeds directly into a leading FxaaEffect step, pack FXAA luma into .a so FXAA
            // can use textureGather(..., 3) and scalar .a edge-search taps instead of 15–21 RGB fetches + dot products
            bool writeLuma = _planFastFxaa && display && i + 1 < rawSteps.Count && rawSteps[i + 1].Effects.Length > 0 && rawSteps[i + 1].Effects[0] is FxaaEffect;
            bool readLuma = _planFastFxaa && i > 0 && rawSteps[i - 1].Display && effects.Length > 0 && effects[0] is FxaaEffect;
            var key = new StringBuilder();
            foreach (var e in effects)
                key.Append(e.GetType().FullName).Append(':').Append(e.Variant).Append(':').Append(e.Stage).Append('|');
            if (writeLuma)
                key.Append("LA_W|");
            if (readLuma)
                key.Append("LA_R|");
            string k = key.ToString();
            if (!_programs.TryGetValue(k, out var prog))
            {
                prog = FusedProgram.Build("p" + _programs.Count, effects, writeLuma, readLuma);
                _programs[k] = prog;
            }
            var step = new Step { Producers = prods, Effects = effects, Program = prog, Display = display };
            var self = step;
            step.Pass = new RgLambdaPass("post." + string.Join("+", effects.Select(e => e.Name)))
            {
                OnSetup = b => SetupStep(self, b),
                OnExecute = c => ExecStep(self, c),
            };
            _steps.Add(step);
        }
    }

    public void Declare(RenderGraph g, FramePipeline pipe, RgTexture scene, RgTexture depth, RgTexture overlay, RgTexture backbuffer, int w, int h, int fbW, int fbH)
    {
        _pctx.Graph = g;
        _pctx.Pipeline = pipe;
        _pctx.OutputWidth = fbW;
        _pctx.OutputHeight = fbH;
        _depthProj = SceneTextures.DepthProj;
        var input = scene;
        // the chain's current size: the rendered one, the window's from a temporal upscale on
        int inputW = w, inputH = h;
        for (int i = 0; i < _steps.Count; i++)
        {
            var s = _steps[i];
            s.Last = i == _steps.Count - 1;
            bool upscales = Array.Exists(s.Effects, static e => e is TaaEffect { Upscaling: true, Enabled: true });
            int stepW = upscales ? fbW : inputW, stepH = upscales ? fbH : inputH;
            // When RenderScale < 1 and the final pass is standalone FXAA, run FXAA at scene resolution (1:1 texels so
            // textureGather luma-in-alpha stays active and FXAA shades 1/scale² fewer pixels), then bilinear-upscale.
            bool upscaleAfter = s.Last
                && s.Effects.Length == 1
                && s.Effects[0] is FxaaEffect
                && (stepW < fbW || stepH < fbH);
            s.WriteBackbuffer = s.Last && !upscaleAfter;
            s.Input = input;
            s.Depth = depth;
            s.Overlay = overlay;   // [overlay] None: the 1×1 far texture is bound
            s.Scene = scene;
            s.OutW = s.WriteBackbuffer ? fbW : stepW;
            s.OutH = s.WriteBackbuffer ? fbH : stepH;
            foreach (var pr in s.Producers)
            {
                _pctx.Width = pr.ReadsScene ? w : inputW;
                _pctx.Height = pr.ReadsScene ? h : inputH;
                pr.Produce(_pctx, pr.ReadsScene ? scene : input);
            }
            s.Output = s.WriteBackbuffer ? backbuffer : RgTexture.None;
            g.Add(s.Pass);
            input = s.Output;
            inputW = stepW;
            inputH = stepH;
            if (upscaleAfter)
            {
                _upscaleInput = input;
                _upscaleOutput = backbuffer;
                _upscalePass ??= new RgLambdaPass("post.upscale")
                {
                    OnSetup = SetupUpscale,
                    OnExecute = ExecUpscale,
                };
                g.Add(_upscalePass);
            }
        }
    }

    private void SetupUpscale(RgBuilder b)
    {
        b.Read(_upscaleInput);
        b.Write(_upscaleOutput);
    }

    private void ExecUpscale(RgContext c)
    {
        if (_upscaleShader == null)
        {
            _upscaleShader = new FullscreenShader("post_upscale", UpscaleFragGlsl);
            _upscaleInputLoc = _upscaleShader.UniformIfPresent("u_input");
        }
        var gl = Gfx.Ctx;
        c.BindTarget(_upscaleOutput);
        gl.Disable(EnableCap.DepthTest);
        gl.Disable(EnableCap.CullFace);
        gl.Disable(EnableCap.Blend);
        gl.Disable(EnableCap.ScissorTest);
        gl.DepthMask(false);
        gl.ColorMask(true, true, true, true);
        gl.Clear(ClearBufferMask.ColorBufferBit);
        _upscaleShader.Use();
        gl.ActiveTexture(TextureUnit.Texture0);
        gl.BindTexture(TextureTarget.Texture2D, c.Gl(_upscaleInput));
        _upscaleShader.SetUniform(_upscaleInputLoc, 0);
        BloomFrag.Draw();
        gl.DepthMask(true);
    }

    private void SetupStep(Step s, RgBuilder b)
    {
        b.Read(s.Input);
        if (s.Program.NeedsDepth)
            b.Read(s.Depth);
        if (s.Program.NeedsScene)
            b.Read(s.Scene);
        if (s.Program.NeedsOverlay && s.Overlay.IsValid)
            b.Read(s.Overlay);   // [overlay]
        foreach (var e in s.Effects)
            if (e.IsProducer)
                e.DeclareReads(b);
        if (s.WriteBackbuffer)
            b.Write(s.Output);
        else
            s.Output = b.Create("post.out", new RgTextureDesc(s.OutW, s.OutH, s.Display ? RgFormat.Rgba8 : RgFormat.Rgba16f));
    }

    internal static readonly bool Prof = Environment.GetEnvironmentVariable("BDV_PIPE_PROF") == "1";
    private void ExecStep(Step s, RgContext c)
    {
        var gl = Gfx.Ctx;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        c.BindTarget(s.Output);
        long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
        gl.Disable(EnableCap.DepthTest);
        gl.Disable(EnableCap.CullFace);
        gl.Disable(EnableCap.Blend);
        gl.Disable(EnableCap.ScissorTest);
        gl.DepthMask(false);
        gl.ColorMask(true, true, true, true);
        gl.Clear(ClearBufferMask.ColorBufferBit);
        var p = s.Program;
        var sh = p.Shader;
        sh.Use();
        gl.ActiveTexture(TextureUnit.Texture0);
        gl.BindTexture(TextureTarget.Texture2D, c.Gl(s.Input));
        sh.SetUniform(p.LInput, 0);
        if (p.NeedsDepth)
        {
            gl.ActiveTexture(TextureUnit.Texture1);
            gl.BindTexture(TextureTarget.Texture2D, s.Depth.IsValid ? c.Gl(s.Depth) : SceneTextures.DepthName);
            sh.SetUniform(p.LDepth, 1);
            if (Shader.IsPresent(p.LDepthProj))
                sh.SetUniform(p.LDepthProj, _depthProj);
        }
        if (p.NeedsScene)
        {
            gl.ActiveTexture(TextureUnit.Texture2);
            gl.BindTexture(TextureTarget.Texture2D, c.Gl(s.Scene));
            sh.SetUniform(p.LScene, 2);
        }
        var id = c.Desc(s.Input);
        if (Shader.IsPresent(p.LRes))
            sh.SetUniform(p.LRes, new Vector2(s.OutW, s.OutH));
        if (Shader.IsPresent(p.LTexel))
            sh.SetUniform(p.LTexel, new Vector2(1f / id.Width, 1f / id.Height));
        if (Shader.IsPresent(p.LTime))
            sh.SetUniform(p.LTime, GlslMeshShader.Time);
        if (Shader.IsPresent(p.LAspect))
            sh.SetUniform(p.LAspect, s.OutW / (float)Math.Max(1, s.OutH));
        if (p.NeedsOverlay)
        {
            gl.ActiveTexture(TextureUnit.Texture3);
            gl.BindTexture(TextureTarget.Texture2D, s.Overlay.IsValid ? c.Gl(s.Overlay) : SceneTextures.FarDepthName);   // [overlay]
            sh.SetUniform(p.LOverlay, 3);
        }
        _binder.NextUnit = p.NeedsOverlay ? 4 : 3;
        for (int i = 0; i < s.Effects.Length; i++)
        {
            var e = s.Effects[i];
            _binder.Begin(p, i, p.Caches[i], c);
            e.Bind(_binder);
            if (Shader.IsPresent(p.Weights[i]))
                sh.SetUniform(p.Weights[i], Math.Clamp(e.Weight, 0f, 1f));
        }
        gl.ActiveTexture(TextureUnit.Texture0);
        long t2 = System.Diagnostics.Stopwatch.GetTimestamp();
        BloomFrag.Draw();
        gl.DepthMask(true);
        long t3 = System.Diagnostics.Stopwatch.GetTimestamp();
        if (Prof)
            Console.WriteLine($"[prof] {s.Pass.Name}: bind {System.Diagnostics.Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds:F3} setup {System.Diagnostics.Stopwatch.GetElapsedTime(t1, t2).TotalMilliseconds:F3} draw {System.Diagnostics.Stopwatch.GetElapsedTime(t2, t3).TotalMilliseconds:F3}");
    }

    public void Dispose()
    {
        foreach (var p in _programs.Values)
            p.Dispose();
        _programs.Clear();
        _upscaleShader?.Dispose();
        _upscaleShader = null;
    }
}
