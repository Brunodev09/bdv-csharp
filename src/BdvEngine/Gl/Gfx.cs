using Silk.NET.OpenGL;

namespace BdvEngine;

public static class Gfx
{
    private static GL _gl = null!;
    private static GfxContext? _ctx;

    /// <summary>The OpenGL API — on the GL backend only. [wave 4] On WebGPU it is null: there is no GL context (waves 1–3 kept a
    /// hidden one for unported subsystems; everything is ported). Engine and game code go through <see cref="Ctx"/>; to ask
    /// "is there a GPU context yet?" use <see cref="HasGpu"/>, not <c>Gl != null</c>.</summary>
    public static GL Gl
    {
        get => _gl;
        internal set
        {
            _gl = value;
            if (_ctx == null || !_ctx.IsRhi)
                _ctx = value == null ? null : new GfxContext(value);
        }
    }

    /// <summary>[webgpu] The engine's backend-neutral GL-shaped context: forwards to <see cref="Gl"/> on OpenGL, runs on the
    /// RHI (<see cref="global::BdvEngine.Rhi.RhiGl"/>) on WebGPU. Engine code that renders uses this rather than <see cref="Gl"/>.</summary>
    public static GfxContext Ctx
    {
        get => _ctx!; internal set => _ctx = value;
    }

    /// <summary>[webgpu] The RHI context when rendering on WebGPU, else null.</summary>
    public static global::BdvEngine.Rhi.RhiGl? Rhi => _ctx?.Rhi;

    /// <summary>[wave 4] A GPU context exists (either backend): resources (textures, meshes, shaders) can be created.</summary>
    public static bool HasGpu => _ctx != null;

    /// <summary>[webgpu] True when the engine renders through the RHI (WebGPU).</summary>
    public static bool IsRhi => _ctx?.IsRhi == true;
    /// <summary>Physical framebuffer pixels (retina-scaled). Updated each frame by the engine.</summary>
    public static int FramebufferWidth
    {
        get; internal set;
    }
    public static int FramebufferHeight
    {
        get; internal set;
    }
    /// <summary>Logical window pixels (matches what Game.ViewportWidth/Height reports).</summary>
    public static int WindowWidth
    {
        get; internal set;
    }
    public static int WindowHeight
    {
        get; internal set;
    }
    /// <summary>The framebuffer that stands for "the screen" this frame: 0 normally, the offscreen
    /// capture target in offscreen mode (<see cref="EngineConfig.Offscreen"/>). Passes that finish by
    /// returning to the screen should bind this rather than 0.</summary>
    public static uint DefaultFramebuffer
    {
        get; internal set;
    }
    /// <summary>True while the engine renders to an offscreen target of the requested size; the
    /// Window/Framebuffer sizes above then report that target, not the OS window.</summary>
    public static bool IsOffscreen
    {
        get; internal set;
    }
    /// <summary>Physical pixels per logical pixel (framebuffer / window); before the first frame, the ratio it will have.</summary>
    public static float PixelRatio => WindowWidth > 0 && FramebufferWidth > 0 ? FramebufferWidth / (float)WindowWidth : StartPixelRatio;
    /// <summary>The pixel ratio the frames will have, set by the engine before the game's Init (the window / offscreen target
    /// sizes are known from the first frame on).</summary>
    internal static float StartPixelRatio { get; set; } = 1f;
}
