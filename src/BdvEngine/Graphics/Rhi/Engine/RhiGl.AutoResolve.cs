namespace BdvEngine.Rhi;

/// <summary>
/// [wyrdmark-gpuprof] Resolve-in-pass for a multisampled colour target that a frame graph will resolve with a whole-image
/// glBlitFramebuffer. GL resolves in a separate blit; on a tile GPU that blit is a render pass that LOADS every sample of the
/// target from memory and stores them back (1600×900 RGBA16F ×4: 46 MB in, 46 MB out, + the 11.5 MB resolve) — measured
/// 0.4–1 ms of the WYRDMARK board frame. With <see cref="SetAutoResolve"/> every pass that renders into the multisampled
/// texture also writes its resolve attachment (Metal: StoreAndMultisampleResolve — the resolve comes out of tile memory), so
/// when the blit arrives and nothing else wrote the destination since, there is nothing left to do: no pass.
///
/// Exact: the destination holds the resolve of the target as of its last pass, which is what the blit would compute (GL's
/// blit resolve and a resolve attachment are the same box filter on WebGPU). The hint lives until the frame ends;
/// <c>BDV_AUTO_RESOLVE=0</c> turns it off (A/B).
/// </summary>
public sealed partial class RhiGl
{
    public static bool AutoResolveEnabled = Environment.GetEnvironmentVariable("BDV_AUTO_RESOLVE") != "0";
    private GpuTexture? _arSrc, _arDst;
    private bool _arValid;
    /// <summary>[wyrdmark-gpuprof] Resolves skipped because the passes had already written them (stats / gates).</summary>
    public long AutoResolvedBlits
    {
        get; private set;
    }

    /// <summary>Passes into <paramref name="msaa"/> also resolve into <paramref name="single"/> (same size and format, one
    /// sample) until the frame ends; a later whole-image blit resolve msaa → single is then skipped. Null clears it.</summary>
    public void SetAutoResolve(GpuTexture? msaa, GpuTexture? single)
    {
        if (!AutoResolveEnabled || msaa == null || single == null || msaa.SampleCount <= 1 || single.SampleCount != 1
            || msaa.Width != single.Width || msaa.Height != single.Height || msaa.Format != single.Format)
        {
            msaa = single = null;
        }
        if (_pass != null && (msaa != _arSrc))
        {
            ResolvePendingClears();
            EndPass();
        }   // (a pass already open keeps its descriptor)
        _arSrc = msaa;
        _arDst = single;
        _arValid = false;
    }

    /// <summary>EnsurePass: give colour attachment 0 the resolve target when it is the auto-resolved texture; any other pass
    /// writing the destination invalidates it.</summary>
    private void AutoResolveAttach(Target t, ColorAttachment[] colors)
    {
        if (_arSrc == null)
            return;
        for (int i = 0; i < t.ColorCount; i++)
        {
            var tex = t.Color[i]!.Texture;
            if (i == 0 && ReferenceEquals(tex, _arSrc))
            {
                colors[0].Resolve = _arDst!.View;
                _arValid = true;
            }
            else if (ReferenceEquals(tex, _arDst) || ReferenceEquals(tex, _arSrc))
                _arValid = false;   // (written unresolved)
        }
    }

    /// <summary>A copy / compute / upload touched <paramref name="tex"/>: when it is the destination, its resolve is stale.</summary>
    private void AutoResolveTouched(GpuTexture? tex)
    {
        if (_arDst != null && ReferenceEquals(tex, _arDst))
            _arValid = false;
    }

    /// <summary>The blit resolve msaa → single is already done by the passes.</summary>
    private bool AutoResolveDone(GpuTextureView src, GpuTextureView dst)
    {
        if (!_arValid || !ReferenceEquals(src.Texture, _arSrc) || !ReferenceEquals(dst.Texture, _arDst) || dst.BaseMip != 0 || dst.BaseLayer != 0)
            return false;
        if (AutoResolvedBlits++ == 0)
            Console.WriteLine($"[webgpu] resolve in the pass: {src.Texture.Label}'s blit resolve was done by its passes (RhiGl.SetAutoResolve)");
        return true;
    }

    /// <summary>The GPU texture of renderbuffer <paramref name="name"/> (null when it has no storage).</summary>
    public GpuTexture? RenderbufferOf(uint name) => _renderbuffers.TryGetValue(name, out var r) ? r?.Gpu : null;

    private void AutoResolveFrameEnd()
    {
        _arSrc = _arDst = null;
        _arValid = false;
    }
}
