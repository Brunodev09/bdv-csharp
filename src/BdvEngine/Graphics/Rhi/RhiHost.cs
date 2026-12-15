using System.Diagnostics;
using Silk.NET.Maths;
using Silk.NET.OpenGL;
using Silk.NET.Windowing;
using BdvEngine.Rhi.Gl;
using BdvEngine.Rhi.WebGpu;

namespace BdvEngine.Rhi;

/// <summary>[webgpu] Copies a GL-oriented image onto a surface image (or the GL default framebuffer). The engine and
/// RHI apps render into an offscreen back buffer stored GL-style; presenting is where the orientation changes.</summary>
public sealed class GpuPresenter : IDisposable
{
    private readonly GpuDevice _d;
    private GpuRenderPipeline? _pipe;
    private GpuFormat _pipeFormat;
    private GpuBindGroupLayout? _bgl;
    private GpuPipelineLayout? _pl;
    private GpuShaderModule? _vs, _fs;
    private GpuSampler? _sampler;
    private readonly Dictionary<GpuTextureView, GpuBindGroup> _groups = new();

    private const string Wgsl = @"
@group(0) @binding(0) var src: texture_2d<f32>;
@group(0) @binding(1) var smp: sampler;
struct VO { @builtin(position) pos: vec4<f32>, @location(0) uv: vec2<f32> };
@vertex fn vs(@builtin(vertex_index) i: u32) -> VO {
    let p = vec2<f32>(f32((i << 1u) & 2u), f32(i & 2u));
    var o: VO;
    o.pos = vec4<f32>(p * 2.0 - 1.0, 0.0, 1.0);   // no bdv_clip: the surface is NOT GL-oriented
    o.uv = p;                                       // NDC bottom (-1) reads the source's GL bottom row (v = 0)
    return o;
}
@fragment fn fs(v: VO) -> @location(0) vec4<f32> { return textureSampleLevel(src, smp, v.uv, 0.0); }
";

    public GpuPresenter(GpuDevice d)
    {
        _d = d;
    }

    /// <summary>Record the copy of <paramref name="source"/> onto <paramref name="target"/> (a surface image).</summary>
    public void Present(GpuCommandEncoder enc, GpuTexture source, GpuTextureView target)
    {
        if (_d is GlDevice && enc is GlCommandEncoder gle)
        {
            gle.BlitToDefault(source, target.Width, target.Height);
            return;
        }
        var fmt = target.Texture.Format;
        if (_pipe == null || _pipeFormat != fmt)
        {
            _pipe?.Dispose();
            _vs ??= _d.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Vertex, Wgsl = Wgsl, EntryPoint = "vs", Label = "present.vs" });
            _fs ??= _d.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Fragment, Wgsl = Wgsl, EntryPoint = "fs", Label = "present.fs" });
            _bgl ??= _d.CreateBindGroupLayout(new BindGroupLayoutDesc
            {
                Entries = new[] { BindGroupLayoutEntry.Texture(0, ShaderStage.Fragment), BindGroupLayoutEntry.Sampler(1, ShaderStage.Fragment) },
            });
            _pl ??= _d.CreatePipelineLayout(_bgl);
            _sampler ??= _d.CreateSampler(SamplerDesc.Linear(AddressMode.ClampToEdge, mips: false));
            _pipe = _d.CreateRenderPipeline(new RenderPipelineDesc
            {
                Layout = _pl,
                Vertex = _vs,
                Fragment = _fs,
                Cull = CullMode.None,
                ColorTargets = new[] { new ColorTargetState(fmt) },
                Label = "present",
            });
            _pipeFormat = fmt;
        }
        if (!_groups.TryGetValue(source.View, out var g))
        {
            g = _d.CreateBindGroup(new BindGroupDesc { Layout = _bgl!, Entries = new[] { BindGroupEntry.Tex(0, source.View), BindGroupEntry.Samp(1, _sampler!) } });
            _groups[source.View] = g;
        }
        var pass = enc.BeginRenderPass(new RenderPassDesc { Color = new[] { new ColorAttachment(target, LoadAction.Clear, new(0, 0, 0, 1)) } });
        pass.SetPipeline(_pipe);
        pass.SetBindGroup(0, g);
        pass.Draw(3);
        pass.End();
    }

    /// <summary>Drop cached bind groups (call when the source texture is recreated).</summary>
    public void Forget(GpuTextureView view)
    {
        if (_groups.Remove(view, out var g))
            g.Dispose();
    }

    public void Dispose()
    {
        foreach (var g in _groups.Values)
            g.Dispose();
        _pipe?.Dispose();
        _pl?.Dispose();
        _bgl?.Dispose();
        _vs?.Dispose();
        _fs?.Dispose();
        _sampler?.Dispose();
    }
}

/// <summary>One frame's context for an <see cref="IRhiApp"/>: the device and the GL-oriented back buffer to draw into.</summary>
public sealed class RhiFrame
{
    public GpuDevice Device = null!;
    public GpuTexture Color = null!;
    public GpuTexture Depth = null!;
    public GpuFormat ColorFormat => Color.Format;
    public GpuFormat DepthFormat => Depth.Format;
    public int Width => Color.Width;
    public int Height => Color.Height;
    public int Index;
    public double Time, Dt;
    public string[] Args = Array.Empty<string>();
    /// <summary>Set to stop the host after this frame.</summary>
    public bool Quit;
}

public interface IRhiApp
{
    void Init(RhiFrame f);
    /// <summary>Record and submit the frame into <c>f.Color</c> / <c>f.Depth</c>.</summary>
    void Frame(RhiFrame f);
    void Shutdown()
    {
    }
}

public sealed class RhiHostOptions
{
    public GraphicsBackend Backend = GraphicsBackend.WebGpu;
    public int Width = 1280, Height = 720;
    /// <summary>No visible window (WebGPU: no window at all; GL: a hidden one for the context).</summary>
    public bool Headless;
    public bool VSync = true;
    public string Title = "BdvEngine RHI";
    public string? ShotPath;
    public int ShotFrame = 10;
    public int ExitAfter;
    public int MaxFramesInFlight = 2;
    public GpuFormat ColorFormat = GpuFormat.Rgba8Unorm;
    public string[] Args = Array.Empty<string>();
    /// <summary>WebGPU: also create a hidden GL 4.1 context and make it current (Gfx.Gl), so engine code that creates
    /// GL resources (Texture, Materials) works — the engine's WebGPU mode does the same (RhiTextureBridge).</summary>
    public bool GlResourceHost;

    /// <summary><c>--backend gl|webgpu</c> (or <c>--gl</c> / <c>--webgpu</c>), <c>--size WxH</c>, <c>--headless</c>,
    /// <c>--shot path</c>, <c>--frames n</c>, <c>--exit-after n</c>, <c>--no-vsync</c>.</summary>
    public static RhiHostOptions FromArgs(string[] args, GraphicsBackend fallback = GraphicsBackend.WebGpu)
    {
        var o = new RhiHostOptions { Backend = fallback, Args = args };
        string? Val(string f)
        {
            int i = Array.IndexOf(args, f);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }
        if (Val("--backend") is { } b)
            o.Backend = b.Equals("gl", StringComparison.OrdinalIgnoreCase) ? GraphicsBackend.Gl : GraphicsBackend.WebGpu;
        if (args.Contains("--gl"))
            o.Backend = GraphicsBackend.Gl;
        if (args.Contains("--webgpu"))
            o.Backend = GraphicsBackend.WebGpu;
        if (Val("--size") is { } s && s.Split('x') is [var w, var h])
        {
            o.Width = int.Parse(w);
            o.Height = int.Parse(h);
        }
        o.Headless = args.Contains("--headless");
        o.ShotPath = Val("--shot");
        if (int.TryParse(Val("--frames"), out var fr))
            o.ShotFrame = fr;
        if (int.TryParse(Val("--exit-after"), out var ea))
            o.ExitAfter = ea;
        if (args.Contains("--no-vsync"))
            o.VSync = false;
        return o;
    }
}

/// <summary>[webgpu] A minimal window + frame loop for RHI programs (demos, benchmarks, gates) on either backend.
/// Renders into an offscreen back buffer of exactly the requested size, presents it to the window unless headless,
/// and saves <c>--shot</c> captures from it (so captures never depend on the window).</summary>
public static class RhiHost
{
    private static IWindow? _glHost;

    /// <summary>Create (once) a hidden GL 4.1 context, make it current and publish it as <see cref="Gfx.Gl"/>.</summary>
    public static void EnsureGlResourceHost()
    {
        if (_glHost != null)
        {
            _glHost.MakeCurrent();
            return;
        }
        var go = WindowOptions.Default;
        go.IsVisible = false;
        go.Size = new Vector2D<int>(16, 16);
        go.API = new GraphicsAPI(ContextAPI.OpenGL, ContextProfile.Core, ContextFlags.ForwardCompatible, new APIVersion(4, 1));
        go.ShouldSwapAutomatically = false;
        _glHost = Window.Create(go);
        _glHost.Initialize();
        _glHost.MakeCurrent();
        Gfx.Gl = GL.GetApi(_glHost);
    }

    public static void Run(RhiHostOptions o, IRhiApp app)
    {
        if (o.Backend == GraphicsBackend.WebGpu && o.GlResourceHost)
            EnsureGlResourceHost();
        if (o.Backend == GraphicsBackend.WebGpu && o.Headless)
        {
            RunHeadlessWebGpu(o, app);
            return;
        }
        var wo = WindowOptions.Default;
        wo.Title = o.Title;
        wo.Size = new Vector2D<int>(o.Width, o.Height);
        wo.VSync = o.VSync && !o.Headless;
        wo.IsVisible = !o.Headless;
        wo.FramesPerSecond = 0;
        wo.UpdatesPerSecond = 0;
        wo.ShouldSwapAutomatically = false;
        wo.API = o.Backend == GraphicsBackend.Gl
            ? new GraphicsAPI(ContextAPI.OpenGL, ContextProfile.Core, ContextFlags.ForwardCompatible, new APIVersion(4, 1))
            : GraphicsAPI.None;
        var window = Window.Create(wo);
        GpuDevice? device = null;
        GpuSurface? surface = null;
        GpuPresenter? presenter = null;
        State? st = null;
        window.Load += () =>
        {
            if (o.Backend == GraphicsBackend.Gl)
            {
                var gl = GL.GetApi(window);
                Gfx.Gl = gl;
                device = new GlDevice(gl);
            }
            else
            {
                var wd = WgpuDevice.Create(window);
                device = wd;
                surface = wd.Surface;
                var fb = window.FramebufferSize;
                surface?.Configure(fb.X, fb.Y, o.VSync);
            }
            presenter = new GpuPresenter(device);
            st = new State(o, device, app);
        };
        window.FramebufferResize += s => surface?.Configure(s.X, s.Y, o.VSync);
        window.Render += _ =>
        {
            if (st == null || device == null)
                return;
            if (!st.Step())
            {
                window.Close();
                return;
            }
            if (!o.Headless)
            {
                var fb = window.FramebufferSize;
                var enc = device.CreateCommandEncoder("present");
                if (device is GlDevice gd)
                {
                    presenter!.Present(enc, st.Frame.Color, gd.DefaultFramebuffer(fb.X, fb.Y));
                    device.Submit(enc.Finish());
                    window.SwapBuffers();
                }
                else if (surface?.Acquire() is { } view)
                {
                    presenter!.Present(enc, st.Frame.Color, view);
                    device.Submit(enc.Finish());
                    surface.Present();
                }
            }
            device.EndFrame(o.MaxFramesInFlight);
            if (st.Done)
                window.Close();
        };
        window.Closing += () =>
        {
            device?.WaitIdle();
            app.Shutdown();
            presenter?.Dispose();
            st?.Dispose();
            device?.Dispose();
        };
        window.Run();
        window.Dispose();
    }

    private static void RunHeadlessWebGpu(RhiHostOptions o, IRhiApp app)
    {
        using var device = WgpuDevice.CreateHeadless();
        using var st = new State(o, device, app);
        while (true)
        {
            bool go = st.Step();
            device.EndFrame(o.MaxFramesInFlight);
            if (!go || st.Done)
                break;
        }
        device.WaitIdle();
        app.Shutdown();
    }

    private sealed class State : IDisposable
    {
        private readonly RhiHostOptions _o;
        private readonly IRhiApp _app;
        public readonly RhiFrame Frame;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private double _last;
        public bool Done;

        public State(RhiHostOptions o, GpuDevice d, IRhiApp app)
        {
            _o = o;
            _app = app;
            Frame = new RhiFrame
            {
                Device = d,
                Args = o.Args,
                Color = d.CreateTexture(TextureDesc.D2(o.Width, o.Height, o.ColorFormat, TextureUsage.RenderTarget | TextureUsage.Sampled | TextureUsage.CopySrc, label: "backbuffer")),
                Depth = d.CreateTexture(TextureDesc.D2(o.Width, o.Height, GpuFormat.Depth24Plus, TextureUsage.RenderTarget, label: "backbuffer-depth")),
            };
            Console.WriteLine($"[rhi] {d.Caps.Backend} on {d.Caps.Adapter}; back buffer {o.Width}x{o.Height}");
            app.Init(Frame);
        }

        /// <summary>One frame; false = stop.</summary>
        public bool Step()
        {
            double now = _clock.Elapsed.TotalSeconds;
            Frame.Dt = Frame.Index == 0 ? 0 : now - _last;
            _last = now;
            Frame.Time = now;
            _app.Frame(Frame);
            Frame.Index++;
            if (_o.ShotPath != null && Frame.Index >= _o.ShotFrame)
            {
                SavePng(Frame.Device, Frame.Color, _o.ShotPath);
                Console.WriteLine($"[capture] saved {_o.ShotPath} ({Frame.Width}x{Frame.Height})");
                Done = true;
            }
            if (_o.ExitAfter > 0 && Frame.Index >= _o.ExitAfter)
                Done = true;
            return !Frame.Quit;
        }

        public void Dispose()
        {
            Frame.Color.Dispose();
            Frame.Depth.Dispose();
        }
    }

    /// <summary>Read a GL-oriented RGBA8/BGRA8 texture back and save it as a top-down PNG.</summary>
    public static void SavePng(GpuDevice d, GpuTexture tex, string path)
    {
        var raw = d.ReadTexture(tex);
        int w = tex.Width, h = tex.Height, stride = w * 4;
        var png = new byte[raw.Length];
        bool bgra = tex.Format is GpuFormat.Bgra8Unorm or GpuFormat.Bgra8UnormSrgb && d.Backend == GraphicsBackend.WebGpu;
        for (int y = 0; y < h; y++)
        {
            Array.Copy(raw, (h - 1 - y) * stride, png, y * stride, stride);
            if (bgra)
            for (int x = 0; x < w; x++)
            {
                int i = y * stride + x * 4;
                (png[i], png[i + 2]) = (png[i + 2], png[i]);
            }
        }
        PngWriter.SavePng(path, w, h, PngWriter.Opaque(png));   // [malleus-environment] the window is composited opaque
    }
}
