using Silk.NET.OpenGL;

namespace BdvEngine.Rhi;

/// <summary>
/// [pipeline] What the frame graph (Graphics/Pipeline) needs from the GL-shaped context on WebGPU beyond GL itself:
/// storage usage on graph textures written by compute passes, compute passes inside the GL timer queries, and
/// usage marks for textures compute passes touch.
/// </summary>
public sealed partial class RhiGl
{
    /// <summary>Give GL texture <paramref name="name"/> storage usage (compute passes write it). Its image is re-created with
    /// the same size / format / layers / mips (contents are lost: call it right after allocation). Formats WebGPU can't store
    /// to are left alone and reported once.</summary>
    internal void AddStorageUsage(uint name)
    {
        var t = Tex(name);
        if (t?.Gpu == null || (t.Gpu.Usage & TextureUsage.Storage) != 0)
            return;
        if (!StorageCapable(t.Format))
        {
            WarnOnce("storage-" + t.Format, $"{t.Format} textures can't be written by compute passes on WebGPU");
            return;
        }
        BreakPass();
        var old = t.Gpu;
        var tex = Device.CreateTexture(new TextureDesc
        {
            Width = old.Width,
            Height = old.Height,
            DepthOrLayers = old.DepthOrLayers,
            MipLevels = old.MipLevels,
            Format = old.Format,
            Dimension = old.Dimension,
            SampleCount = 1,
            Usage = UsageFor(old.Format) | TextureUsage.Storage,
            Label = "gltex" + t.Name + ".storage",
        });
        t.Replace(this, tex);
    }

    private static bool StorageCapable(GpuFormat f) => f is GpuFormat.Rgba8Unorm or GpuFormat.Rgba16Float or GpuFormat.Rgba32Float or GpuFormat.R32Float;

    // MarkTextureUsed (the open encoder touches a texture outside a draw) is declared in RhiGl.Perf.cs.

    /// <summary>A compute pass on the frame's encoder (any open render pass is ended first), with begin / end timestamps
    /// while GL_TIME_ELAPSED queries are active — so a <see cref="GpuTimer"/> around compute work measures it.</summary>
    internal GpuComputePass BeginComputePass(string label)
    {
        ResolvePendingClears();
        var enc = ComputeEncoder();
        // [malleus-perf] compute passes count toward the frame's GPU time too (FrameTiming)
        if (FrameTiming && _frameTimer == null && Device.Caps.TimestampQuery)
        {
            _frameTimer = _frameTimerPool.Count > 0 ? _frameTimerPool.Pop() : new TimerQuery();
            _frameTimer.Reset();
            _frameTimer.Active = true;
            _frameTimer.Frame = true;
        }
        if ((_activeTimers.Count > 0 || _frameTimer != null) && EnsureTimestampSet() && _tsUsed + 2 <= TimestampSlots)
        {
            int b = _tsUsed, e = _tsUsed + 1;
            _tsUsed += 2;
            if (_frameTimer != null)
                AddSlot(_frameTimer, b, e);
            foreach (var q in _activeTimers)
                AddSlot(q, b, e);
            if (_tsUsed > TimestampSlots * 3 / 4)
                _tsResolveNow = true;
            return enc.BeginComputePass(label, _tsSet, b, e);
        }
        return enc.BeginComputePass(label);
    }
}
