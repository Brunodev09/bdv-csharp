using System.Numerics;

namespace BdvEngine;

// [upscale] TaaEffect's upscaling side: when it runs, how long its jitter sequence is, and its pass (TemporalUpscaler
// does the work). docs/native/postfx2.md §6b.
public sealed partial class TaaEffect
{
    /// <summary>[upscale] The history's size of the last frame (0 while <see cref="Upscale"/> is off).</summary>
    public int UpscaledWidth => Upscaling && _upscaler != null ? _upscaler.Width : 0;
    /// <summary>[upscale] The history's size of the last frame (0 while <see cref="Upscale"/> is off).</summary>
    public int UpscaledHeight => Upscaling && _upscaler != null ? _upscaler.Height : 0;

    private static readonly string? UpscaleSwitch = Environment.GetEnvironmentVariable("BDV_UPSCALE");

    /// <summary>This frame resolves at the window's resolution (decided by the pipeline once the sizes are
    /// known).</summary>
    internal bool Upscaling;

    /// <summary>Window pixels per rendered pixel, one axis.</summary>
    internal float UpscaleRatio = 1f;

    /// <summary>The first-person layers' depth was grabbed this frame: their pixels move with the camera.</summary>
    internal bool OverlayValid;

    /// <summary>Per pixel: how far a moving object carried it since the last frame (alpha 0: only the camera
    /// moved).</summary>
    internal RgTexture Motion;

    private TemporalUpscaler? _upscaler;
    private RgLambdaPass? _upscalePass;

    /// <summary>A window pixel needs samples from all over its neighbourhood: the lower the resolution, the longer the
    /// sequence (8 positions per window pixel, as at full resolution).</summary>
    private int JitterPhases => Upscaling
        ? Math.Clamp((int)MathF.Round(8f * UpscaleRatio * UpscaleRatio), 8, 64)
        : Math.Clamp(Phases, 2, 32);

    /// <summary>Decides whether this frame upscales. Supersampling (more pixels than the window) keeps the plain
    /// resolve.</summary>
    internal void PlanUpscale(int width, int height, int outputWidth, int outputHeight)
    {
        bool wanted = UpscaleSwitch switch
        {
            "1" => true,
            "0" => false,
            _ => Upscale,
        };
        bool upscaling = wanted && width <= outputWidth && height <= outputHeight;
        if (upscaling != Upscaling)
        {
            _valid = false;
            _upscaler?.Reset();
        }
        Upscaling = upscaling;
        UpscaleRatio = upscaling ? outputHeight / (float)Math.Max(1, height) : 1f;
        SurfaceDetail.Bias = upscaling ? -MathF.Log2(UpscaleRatio) : 0f;
        if (upscaling)
            SurfaceDetail.Enable();
    }

    private void ProduceUpscaled(PostContext ctx, bool compute)
    {
        _upscaler ??= new TemporalUpscaler();
        _w = ctx.Width;
        _h = ctx.Height;
        _upscaler.Allocate(ctx.OutputWidth, ctx.OutputHeight, compute);
        _upscalePass ??= new RgLambdaPass("upscale", RgPassKind.Compute)
        {
            OnSetup = SetupUpscaled,
            OnExecute = ExecuteUpscaled,
        };
        _upscalePass.Kind = compute ? RgPassKind.Compute : RgPassKind.Raster;
        ctx.RenderGraph.Add(_upscalePass);
    }

    private void SetupUpscaled(RgBuilder builder)
    {
        builder.Read(_scene);
        builder.Read(Motion);
        builder.SideEffect();
    }

    private void ExecuteUpscaled(RgContext context)
    {
        var upscaler = _upscaler!;
        Matrix4x4.Invert(VP, out var inverse);
        float feedback = Math.Clamp(Feedback, 0f, 0.98f);
        var parameters = new TemporalUpscaler.Params
        {
            InverseViewProjection = inverse,
            PreviousViewProjection = HavePrev ? PrevVP : VP,
            Input = new Vector4(_w, _h, 1f / _w, 1f / _h),
            Output = new Vector4(upscaler.Width, upscaler.Height, 1f / upscaler.Width, 1f / upscaler.Height),
            Jitter = new Vector4(JitterPx, feedback / (1f - feedback), ClipGamma),
            Flags = new Vector4(Reactive, upscaler.Valid && HavePrev ? 1 : 0, OpaqueValid ? 1 : 0, Debug),
            Extra = new Vector4(AlphaReactive, OverlayValid ? 1 : 0, 0, 0),
            DepthTerms = SceneTextures.DepthProj,
        };
        uint opaque = OpaqueValid ? SceneTextures.ColorName : context.Gl(_scene);
        uint overlay = OverlayValid ? SceneTextures.OverlayDepthName : SceneTextures.DepthName;
        UsedCompute = upscaler.Run(context, _scene, Motion, opaque, overlay, parameters);
    }

    private void BindUpscaled(EffectBinder binder)
    {
        bool ready = _produced && _upscaler is { Valid: true };
        binder.Texture("taa", ready ? _upscaler!.Output : FramePipeline.BlackTexture);
        float texelX = 1f / Math.Max(1, _upscaler?.Width ?? 1);
        float texelY = 1f / Math.Max(1, _upscaler?.Height ?? 1);
        binder.Set("s", new Vector4(Sharpness, texelX, texelY, ready ? 1 : 0));
    }
}
