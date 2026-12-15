using Silk.NET.OpenGL;

namespace BdvEngine.Rhi;

// [wave 3 perf] RhiGl entry points of the WebGPU performance architecture (docs/WEBGPU.md, package 11): indirect draws whose
// arguments a compute pass wrote (the GPU scene, Graphics/Rhi/Engine/RhiGpuScene.cs), compute passes recorded between the
// context's render passes, raw GPU buffers behind GL buffer names, and depth-texture copies for the static shadow cache.
public sealed partial class RhiGl
{
    private GpuBuffer? _extIndirect;

    /// <summary>One indexed draw of the current program / vertex array / state whose arguments (DrawIndexedIndirect:
    /// indexCount, instanceCount, firstIndex, baseVertex, firstInstance) are read from <paramref name="args"/> at byte
    /// <paramref name="offset"/> (written on the GPU, e.g. by a culling compute pass).</summary>
    internal void DrawElementsIndirect(PrimitiveType mode, DrawElementsType type, GpuBuffer args, ulong offset)
    {
        _extIndirect = args;
        try
        {
            Draw(mode, 0, 1, 1, true, type, 0, mdiCount: -1, mdiOffset: offset);
        }
        finally { _extIndirect = null; }
    }

    // [wyrdmark-gpuinst] GPU-written argument ARRAYS (InstancePool: one draw per material group and view)
    private int _extIndirectCount;
    /// <summary>[wyrdmark-gpuinst] Calls of <see cref="MultiDrawElementsIndirect"/> that went out as one MultiDrawIndexedIndirect.</summary>
    public long GpuMultiDrawCalls
    {
        get; private set;
    }

    /// <summary>[wyrdmark-gpuinst] <paramref name="count"/> indexed draws of the current program / vertex array / state whose
    /// arguments (DrawIndexedIndirect, 20 bytes each) a compute pass wrote into <paramref name="args"/> from
    /// <paramref name="offset"/>: ONE <c>MultiDrawIndexedIndirect</c> (separate indirect draws with <c>BDV_WEBGPU_MDI=0</c> or
    /// without the device feature).</summary>
    internal void MultiDrawElementsIndirect(PrimitiveType mode, DrawElementsType type, GpuBuffer args, ulong offset, int count)
    {
        if (count <= 0)
            return;
        _extIndirect = args;
        try
        {
            if (count > 1 && UseMultiDrawIndirect && Device.Caps.MultiDrawIndirect)
            {
                _extIndirectCount = count;
                Draw(mode, 0, 1, 1, true, type, 0, mdiCount: -1, mdiOffset: offset);
                GpuMultiDrawCalls++;
            }
            else
            for (int i = 0; i < count; i++)
                Draw(mode, 0, 1, 1, true, type, 0, mdiCount: -1, mdiOffset: offset + (ulong)(i * 20));
        }
        finally { _extIndirect = null; _extIndirectCount = 0; }
    }

    /// <summary>The encoder to record a compute pass (or copies) into, between the context's render passes: ends the open
    /// render pass (pending clears stay pending: the target's next pass still clears), counts a pass.</summary>
    internal GpuCommandEncoder ComputeEncoder()
    {
        EndPass();
        if (_encPasses >= MaxPassesPerEncoder)
            Submit(async: true);
        _encPasses++;
        PassCount++;
        _encCost += 8;
        return Enc;
    }

    /// <summary>The GPU buffer currently holding a GL buffer's data (null when it has none). Call
    /// <see cref="MarkBufferUsed"/> when the open encoder will read or write it outside a draw.</summary>
    internal GpuBuffer? GpuBufferOf(uint name) => Buf(name)?.Gpu;
    internal void MarkBufferUsed(uint name)
    {
        if (Buf(name) is { } b)
            b.UsedSerial = Serial;
    }

    /// <summary>The GPU texture behind a GL texture name (null when it has no storage yet).</summary>
    internal GpuTexture? GpuTextureOf(uint name) => Tex(name)?.Gpu;

    /// <summary>[materials] Give a texture storage usage (compute writes), re-creating its GPU texture (content dropped)
    /// when it was allocated without; later reallocations keep it.</summary>
    internal GpuTexture? EnableStorage(uint name)
    {
        var t = Tex(name);
        if (t?.Gpu == null)
            return null;
        if (t.Storage && (t.Gpu.Usage & TextureUsage.Storage) != 0)
            return t.Gpu;
        t.Storage = true;
        BreakPass();
        var old = t.Gpu;
        var tex = Device.CreateTexture(new TextureDesc
        {
            Width = t.Width,
            Height = t.Height,
            DepthOrLayers = old.DepthOrLayers,
            MipLevels = old.MipLevels,
            Format = t.Format,
            Dimension = old.Dimension,
            SampleCount = 1,
            Usage = old.Usage | TextureUsage.Storage,
            Label = "gltex" + t.Name,
        });
        t.Replace(this, tex);
        return tex;
    }

    /// <summary>[materials] [pipeline] The open encoder reads / writes this texture outside a draw (a compute pass, a copy):
    /// keeps it alive until then.</summary>
    internal void MarkTextureUsed(uint name)
    {
        if (Tex(name) is { } t)
        {
            t.UsedSerial = Serial;
            AutoResolveTouched(t.Gpu);
        }
    }   // [wyrdmark-gpuprof] (a compute pass may write it)

    /// <summary>Drop the clears issued on the draw framebuffer that no draw consumed yet (their target is about to be
    /// overwritten whole, e.g. by a texture copy).</summary>
    internal void DiscardPendingClears()
    {
        if (_pendingTarget == _drawFbo)
        {
            _pendingColor = _pendingDepth = false;
            _pendingTarget = -1;
        }
    }

    /// <summary>Copy mip 0 of texture <paramref name="src"/> into <paramref name="dst"/> (same size and format, whole
    /// subresource: depth formats allow nothing else), ordered after every command recorded so far.</summary>
    internal bool CopyTexture(GpuTexture src, GpuTexture dst)
    {
        if (src.Width != dst.Width || src.Height != dst.Height || src.Format != dst.Format)
            return false;
        if ((dst.Usage & TextureUsage.CopyDst) == 0 || (src.Usage & TextureUsage.CopySrc) == 0)
            return false;
        var enc = ComputeEncoder();
        enc.CopyTextureToTexture(src, dst, src.Width, src.Height);
        return true;
    }

    /// <summary>Run the draw framebuffer's pending clears now (as a pass of their own when nothing drew yet) and end the pass.</summary>
    internal void ResolveClears() => ResolvePendingClears();

    /// <summary>True while the open encoder (not yet submitted) holds commands.</summary>
    internal bool EncoderOpen => _enc != null;
}
