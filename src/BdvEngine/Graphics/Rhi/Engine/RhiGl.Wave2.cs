using Silk.NET.OpenGL;

namespace BdvEngine.Rhi;

// [webgpu] Phase B wave 2: what the 2D lane, the DOM painters and three's renderer need from the GL model on top of wave 1 —
// multi-draw with merged ranges, stencil state (kept, not tested: no engine pass tests stencil), query objects (always
// available, read 0), glGetTexImage and half-float readback. docs/WEBGPU.md §10.
public sealed partial class RhiGl
{
    // ── multi-draw ──────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Sub-draws <c>glMultiDrawElements</c> asked for, and the WebGPU draw calls they became (after merging; a
    /// multi-draw-indirect counts as one).</summary>
    public long MultiDrawRanges
    {
        get; private set;
    }
    public long MultiDrawDraws
    {
        get; private set;
    }
    /// <summary><c>MultiDrawIndexedIndirect</c> calls issued for multi-draws (each replaces several indexed draws).</summary>
    public long MultiDrawIndirectCalls
    {
        get; private set;
    }
    /// <summary>Use multi-draw-indirect for multi-draws whose ranges don't merge into one (<c>BDV_WEBGPU_MDI=0</c> turns it off).</summary>
    public bool UseMultiDrawIndirect { get; set; } = Environment.GetEnvironmentVariable("BDV_WEBGPU_MDI") != "0";

    private IndirectRing? _indirect;
    private (long off, long count)[] _mdRanges = new (long, long)[64];

    /// <summary><c>glMultiDrawElements</c>: ranges that continue each other in the element buffer (range i+1 starts where i
    /// ends — the automatic batches lay their members out that way) merge into one indexed draw; empty ranges are dropped.
    /// What is left after merging goes out as ONE <c>MultiDrawIndexedIndirect</c> (arguments in a per-submission indirect
    /// ring) when the device has it, else as separate indexed draws. Same primitives in the same order as GL draws them.</summary>
    public unsafe void MultiDrawElements(PrimitiveType mode, uint* counts, DrawElementsType type, void** indices, int drawcount)
    {
        int isz = type == DrawElementsType.UnsignedInt ? 4 : type == DrawElementsType.UnsignedShort ? 2 : 1;
        bool mergeable = mode is PrimitiveType.Triangles or PrimitiveType.Lines or PrimitiveType.Points;   // lists only (strips would join)
        int n = 0;
        long total = 0;
        for (int i = 0; i < drawcount; i++)
        {
            long c = counts[i];
            if (c <= 0)
                continue;
            MultiDrawRanges++;
            total += c;
            long off = (long)indices[i];
            if (n > 0 && mergeable && off == _mdRanges[n - 1].off + _mdRanges[n - 1].count * isz)
            {
                _mdRanges[n - 1].count += c;
                continue;
            }
            if (n == _mdRanges.Length)
                Array.Resize(ref _mdRanges, n * 2);
            _mdRanges[n++] = (off, c);
        }
        if (n == 0)
            return;
        if (n == 1)
        {
            Draw(mode, 0, (int)_mdRanges[0].count, 1, true, type, _mdRanges[0].off);
            MultiDrawDraws++;
            return;
        }
        if (UseMultiDrawIndirect && Device.Caps.MultiDrawIndirect && type != DrawElementsType.UnsignedByte && (_indirect ??= new IndirectRing(Device)).Allocate(n, out var args, out ulong argOff))
        {
            for (int k = 0; k < n; k++)
            {
                args[k * 5 + 0] = (uint)_mdRanges[k].count;   // indexCount
                args[k * 5 + 1] = 1;                          // instanceCount
                args[k * 5 + 2] = (uint)(_mdRanges[k].off / isz);   // firstIndex
                args[k * 5 + 3] = 0;                          // baseVertex
                args[k * 5 + 4] = 0;                          // firstInstance
            }
            Draw(mode, 0, (int)total, 1, true, type, _mdRanges[0].off, 0, n, argOff);
            MultiDrawDraws++;
            MultiDrawIndirectCalls++;
            return;
        }
        for (int k = 0; k < n; k++)
        {
            Draw(mode, 0, (int)_mdRanges[k].count, 1, true, type, _mdRanges[k].off);
            MultiDrawDraws++;
        }
    }

    /// <summary>Per-submission memory for indirect draw arguments: records append to a CPU array, <see cref="Flush"/>
    /// uploads the used range in one WriteBuffer before the submit (WebGPU orders queue writes before the submission that
    /// follows them), <see cref="Reset"/> starts over after it. A submission that runs out of room falls back to plain
    /// draws for the rest and the ring doubles at the next reset.</summary>
    private sealed class IndirectRing : IDisposable
    {
        private readonly GpuDevice _d;
        private uint[] _staging;
        private int _used;   // in uints
        private bool _overflowed;
        public GpuBuffer Buffer
        {
            get; private set;
        }
        /// <summary>[wave 3 perf] Reset will replace (dispose) the buffer: the submit must not be asynchronous.</summary>
        public bool Overflowed => _overflowed;

        public IndirectRing(GpuDevice d, int records = 16384)
        {
            _d = d;
            _staging = new uint[records * 5];
            Buffer = Create();
        }

        private GpuBuffer Create() => _d.CreateBuffer(new BufferDesc((ulong)_staging.Length * 4, BufferUsage.Indirect | BufferUsage.CopyDst, "gl-multidraw-args"));

        /// <summary>Room for <paramref name="records"/> DrawIndexedIndirect records (5 uints each): their span and byte offset.</summary>
        public bool Allocate(int records, out Span<uint> args, out ulong byteOffset)
        {
            int need = records * 5;
            if (_used + need > _staging.Length)
            {
                _overflowed = true;
                args = default;
                byteOffset = 0;
                return false;
            }
            args = _staging.AsSpan(_used, need);
            byteOffset = (ulong)_used * 4;
            _used += need;
            return true;
        }

        public void Flush()
        {
            if (_used > 0)
                _d.WriteBuffer(Buffer, 0, System.Runtime.InteropServices.MemoryMarshal.AsBytes(_staging.AsSpan(0, _used)));
        }
        /// <summary>[wyrdmark-perf-render] The bytes <see cref="Flush"/> would write.</summary>
        public ReadOnlySpan<byte> PendingBytes => System.Runtime.InteropServices.MemoryMarshal.AsBytes(_staging.AsSpan(0, _used));

        public void Reset()
        {
            _used = 0;
            if (!_overflowed)
                return;
            _overflowed = false;
            Buffer.Dispose();   // the submission that used it is queued: wgpu keeps it alive until done
            _staging = new uint[_staging.Length * 2];
            Buffer = Create();
        }

        public void Dispose() => Buffer.Dispose();
    }

    // ── stencil (state only) ────────────────────────────────────────────────────────────────────────────────────────

    private uint _stencilMask = 0xFF;
    private int _clearStencil;
    private StencilFunction _stencilFunc = StencilFunction.Always;
    private int _stencilRef;
    private uint _stencilFuncMask = 0xFF;
    private StencilOp _stencilFail = Silk.NET.OpenGL.StencilOp.Keep, _stencilZFail = Silk.NET.OpenGL.StencilOp.Keep, _stencilZPass = Silk.NET.OpenGL.StencilOp.Keep;
    private bool _stencilTest;

    // [wave 3] the stencil test runs on WebGPU: state → the pipeline's depth-stencil state (RhiGl.Wave3.cs); the reference is
    // dynamic pass state, so changing only the reference doesn't change the pipeline
    public void StencilMask(uint mask)
    {
        if (_stencilMask != mask)
        {
            _stencilMask = mask;
            if (_stencilTest)
                Changed();
        }
    }
    public void ClearStencil(int s) => _clearStencil = s;
    public void StencilFunc(StencilFunction func, int reference, uint mask)
    {
        _stencilRef = reference;
        if (_stencilFunc == func && _stencilFuncMask == mask)
            return;
        _stencilFunc = func;
        _stencilFuncMask = mask;
        if (_stencilTest)
            Changed();
    }
    public void StencilOp(StencilOp sfail, StencilOp dpfail, StencilOp dppass)
    {
        if (_stencilFail == sfail && _stencilZFail == dpfail && _stencilZPass == dppass)
            return;
        _stencilFail = sfail;
        _stencilZFail = dpfail;
        _stencilZPass = dppass;
        if (_stencilTest)
            Changed();
    }

    /// <summary>Stencil test enable (called from <see cref="Enable"/> / <see cref="Disable"/>).</summary>
    private void SetStencilTest(bool on)
    {
        if (_stencilTest == on)
            return;
        _stencilTest = on;
        Changed();
    }

    // ── query objects ───────────────────────────────────────────────────────────────────────────────────────────────

    private uint _nextQuery = 1;
    /// <summary>A query name ([wave 3] GL_TIME_ELAPSED queries are GPU timestamps: RhiGl.Wave3.cs).</summary>
    public uint GenQuery() => _nextQuery++;

    // ── texture readback ────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary><c>glGetTexImage</c> of the texture bound to <paramref name="target"/> on the active unit, level
    /// <paramref name="level"/> (layer 0 / the cube face of the target), converted to <paramref name="format"/> ×
    /// <paramref name="type"/> (UnsignedByte / Float / HalfFloat), honouring <c>PACK_ALIGNMENT</c>; rows bottom-up.</summary>
    public unsafe void GetTexImage(TextureTarget target, int level, PixelFormat format, PixelType type, void* dst)
    {
        var t = BoundTex(IsCubeFace(target) ? TextureTarget.TextureCubeMap : target);
        if (t?.Gpu == null || dst == null)
            return;
        int layer = IsCubeFace(target) ? target - TextureTarget.TextureCubeMapPositiveX : 0;
        Flush();
        var raw = Device.ReadTexture(t.Gpu, level, layer);
        int w = Math.Max(1, t.Width >> level), h = Math.Max(1, t.Height >> level);
        WritePixels(raw, t.Gpu.Format, w, h, 0, 0, w, h, format, type, dst, packRowLength: 0);
    }

    /// <summary>Convert texels of a read-back <paramref name="raw"/> image (<paramref name="tw"/> × <paramref name="th"/>,
    /// <paramref name="fmt"/>) in the rectangle (<paramref name="x"/>, <paramref name="y"/>, <paramref name="w"/>,
    /// <paramref name="h"/>) into GL client memory (outside texels read 0).</summary>
    private unsafe void WritePixels(byte[] raw, GpuFormat fmt, int tw, int th, int x, int y, int w, int h, PixelFormat format, PixelType type, void* dst, int packRowLength)
    {
        int ch = format switch
        {
            PixelFormat.Red or PixelFormat.DepthComponent or PixelFormat.Alpha => 1,
            PixelFormat.RG => 2,
            PixelFormat.Rgb => 3,
            _ => 4
        };
        int dstBpc = type switch
        {
            PixelType.Float => 4,
            PixelType.HalfFloat => 2,
            _ => 1
        };
        int rowBytes = (packRowLength > 0 ? packRowLength : w) * ch * dstBpc;
        rowBytes = (rowBytes + _packAlignment - 1) / _packAlignment * _packAlignment;
        bool bgra = format == PixelFormat.Bgra;
        var dp = (byte*)dst;
        Span<float> px = stackalloc float[4];
        for (int row = 0; row < h; row++)
        {
            int sy = y + row;
            for (int col = 0; col < w; col++)
            {
                int sx = x + col;
                if (sx < 0 || sy < 0 || sx >= tw || sy >= th)
                {
                    px.Clear();
                    px[3] = 0;
                }
                else
                    ReadTexel(raw, fmt, sy * tw + sx, px);
                if (format == PixelFormat.Alpha)
                    px[0] = px[3];
                if (bgra)
                    (px[0], px[2]) = (px[2], px[0]);
                byte* o = dp + row * rowBytes + col * ch * dstBpc;
                for (int c = 0; c < ch; c++)
                {
                    if (dstBpc == 4)
                        ((float*)o)[c] = px[c];
                    else if (dstBpc == 2)
                        ((Half*)o)[c] = (Half)px[c];
                    else
                        o[c] = (byte)Math.Clamp((int)MathF.Round(px[c] * 255f), 0, 255);
                }
            }
        }
    }
}
