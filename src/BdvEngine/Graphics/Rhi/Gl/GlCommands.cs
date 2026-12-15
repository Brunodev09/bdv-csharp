using System.Numerics;
using Silk.NET.OpenGL;

namespace BdvEngine.Rhi.Gl;

internal enum GlOp : byte
{
    BeginPass, EndPass, SetPipeline, SetBindGroup, SetVertexBuffer, SetIndexBuffer,
    Draw, DrawIndexed, DrawIndirect, DrawIndexedIndirect, MultiDrawIndexedIndirect,
    SetViewport, SetScissor, SetBlendConstant, ExecuteBundle,
    CopyBufferToBuffer, ClearBuffer, CopyTextureToTexture, BlitToDefault,
}

/// <summary>One recorded GL command. Fat but blittable-ish: recording a draw is an append, no allocation.</summary>
internal struct GlCmd
{
    public GlOp Op;
    public int I0, I1, I2, I3, I4, DCount;
    public long L0, L1, L2;
    public float F0, F1, F2, F3, F4, F5;
    public uint D0, D1, D2, D3;
    public object? O0, O1;
}

internal sealed class GlCommandList
{
    public GlCmd[] Items = new GlCmd[64];
    public int Count;
    public ref GlCmd Add(GlOp op)
    {
        if (Count == Items.Length)
            Array.Resize(ref Items, Items.Length * 2);
        ref var c = ref Items[Count++];
        c = default;
        c.Op = op;
        return ref c;
    }
}

/// <summary>Records draw commands (shared by passes and bundles).</summary>
internal static class GlRecord
{
    public static void SetBindGroup(GlCommandList l, int index, GpuBindGroup group, ReadOnlySpan<uint> offs)
    {
        if (offs.Length > 4)
            throw new NotSupportedException("GL backend: at most 4 dynamic offsets per bind group");
        ref var c = ref l.Add(GlOp.SetBindGroup);
        c.I0 = index;
        c.O0 = group;
        c.DCount = offs.Length;
        if (offs.Length > 0)
            c.D0 = offs[0];
        if (offs.Length > 1)
            c.D1 = offs[1];
        if (offs.Length > 2)
            c.D2 = offs[2];
        if (offs.Length > 3)
            c.D3 = offs[3];
    }
}

public sealed class GlCommandBuffer : GpuCommandBuffer
{
    internal readonly GlCommandList List;
    internal GlCommandBuffer(GlCommandList l)
    {
        List = l;
    }
    protected override void Release()
    {
    }
}

public sealed class GlCommandEncoder : GpuCommandEncoder
{
    private readonly GlDevice _d;
    private readonly GlCommandList _list = new();
    internal GlCommandEncoder(GlDevice d)
    {
        _d = d;
    }

    public override GpuRenderPass BeginRenderPass(RenderPassDesc desc)
    {
        ref var c = ref _list.Add(GlOp.BeginPass);
        c.O0 = desc;
        return new GlRenderPass(_list);
    }

    public override GpuComputePass BeginComputePass(string? label = null) => throw new NotSupportedException("OpenGL 4.1 has no compute shaders");

    public override void CopyBufferToBuffer(GpuBuffer src, ulong srcOffset, GpuBuffer dst, ulong dstOffset, ulong size)
    {
        ref var c = ref _list.Add(GlOp.CopyBufferToBuffer);
        c.O0 = src;
        c.O1 = dst;
        c.L0 = (long)srcOffset;
        c.L1 = (long)dstOffset;
        c.L2 = (long)size;
    }

    public override void ClearBuffer(GpuBuffer buffer, ulong offset = 0, ulong size = ulong.MaxValue)
    {
        ref var c = ref _list.Add(GlOp.ClearBuffer);
        c.O0 = buffer;
        c.L0 = (long)offset;
        c.L1 = (long)(size == ulong.MaxValue ? buffer.Size - offset : size);
    }

    public override void CopyTextureToTexture(GpuTexture src, GpuTexture dst, int width, int height, int srcMip = 0, int dstMip = 0, int srcLayer = 0, int dstLayer = 0)
    {
        ref var c = ref _list.Add(GlOp.CopyTextureToTexture);
        c.O0 = src;
        c.O1 = dst;
        c.I0 = width;
        c.I1 = height;
        c.I2 = srcMip;
        c.I3 = dstMip;
        c.I4 = srcLayer;
        c.DCount = dstLayer;
    }

    /// <summary>Blit a texture into the window's default framebuffer, scaled to (w, h) — the GL present path.</summary>
    public void BlitToDefault(GpuTexture src, int dstW, int dstH)
    {
        ref var c = ref _list.Add(GlOp.BlitToDefault);
        c.O0 = src;
        c.I0 = dstW;
        c.I1 = dstH;
    }

    public override GpuCommandBuffer Finish() => new GlCommandBuffer(_list);
}

public sealed class GlRenderPass : GpuRenderPass
{
    private readonly GlCommandList _l;
    internal GlRenderPass(GlCommandList l)
    {
        _l = l;
    }

    public override void SetPipeline(GpuRenderPipeline pipeline)
    {
        ref var c = ref _l.Add(GlOp.SetPipeline);
        c.O0 = pipeline;
    }
    public override void SetBindGroup(int index, GpuBindGroup group, ReadOnlySpan<uint> dynamicOffsets) => GlRecord.SetBindGroup(_l, index, group, dynamicOffsets);
    public override void SetVertexBuffer(int slot, GpuBuffer buffer, ulong offset = 0, ulong size = ulong.MaxValue)
    {
        ref var c = ref _l.Add(GlOp.SetVertexBuffer);
        c.I0 = slot;
        c.O0 = buffer;
        c.L0 = (long)offset;
    }
    public override void SetIndexBuffer(GpuBuffer buffer, IndexFormat format, ulong offset = 0, ulong size = ulong.MaxValue)
    {
        ref var c = ref _l.Add(GlOp.SetIndexBuffer);
        c.O0 = buffer;
        c.I0 = (int)format;
        c.L0 = (long)offset;
    }
    public override void Draw(int vertexCount, int instanceCount = 1, int firstVertex = 0, int firstInstance = 0)
    {
        ref var c = ref _l.Add(GlOp.Draw);
        c.I0 = vertexCount;
        c.I1 = instanceCount;
        c.I2 = firstVertex;
        c.I3 = firstInstance;
    }
    public override void DrawIndexed(int indexCount, int instanceCount = 1, int firstIndex = 0, int baseVertex = 0, int firstInstance = 0)
    {
        ref var c = ref _l.Add(GlOp.DrawIndexed);
        c.I0 = indexCount;
        c.I1 = instanceCount;
        c.I2 = firstIndex;
        c.I3 = baseVertex;
        c.I4 = firstInstance;
    }
    public override void DrawIndirect(GpuBuffer args, ulong offset)
    {
        ref var c = ref _l.Add(GlOp.DrawIndirect);
        c.O0 = args;
        c.L0 = (long)offset;
    }
    public override void DrawIndexedIndirect(GpuBuffer args, ulong offset)
    {
        ref var c = ref _l.Add(GlOp.DrawIndexedIndirect);
        c.O0 = args;
        c.L0 = (long)offset;
    }
    public override void MultiDrawIndexedIndirect(GpuBuffer args, ulong offset, int count)
    {
        ref var c = ref _l.Add(GlOp.MultiDrawIndexedIndirect);
        c.O0 = args;
        c.L0 = (long)offset;
        c.I0 = count;
    }
    public override void SetViewport(float x, float y, float w, float h, float minDepth = 0, float maxDepth = 1)
    {
        ref var c = ref _l.Add(GlOp.SetViewport);
        c.F0 = x;
        c.F1 = y;
        c.F2 = w;
        c.F3 = h;
        c.F4 = minDepth;
        c.F5 = maxDepth;
    }
    public override void SetScissor(int x, int y, int w, int h)
    {
        ref var c = ref _l.Add(GlOp.SetScissor);
        c.I0 = x;
        c.I1 = y;
        c.I2 = w;
        c.I3 = h;
    }
    public override void SetBlendConstant(Vector4 v)
    {
        ref var c = ref _l.Add(GlOp.SetBlendConstant);
        c.F0 = v.X;
        c.F1 = v.Y;
        c.F2 = v.Z;
        c.F3 = v.W;
    }
    public override void ExecuteBundles(ReadOnlySpan<GpuRenderBundle> bundles)
    {
        foreach (var b in bundles)
        {
            ref var c = ref _l.Add(GlOp.ExecuteBundle);
            c.O0 = ((GlRenderBundle)b).List;
        }
    }
    public override void End() => _l.Add(GlOp.EndPass);
}

public sealed class GlRenderBundle : GpuRenderBundle
{
    internal readonly GlCommandList List;
    internal GlRenderBundle(GlCommandList l)
    {
        List = l;
    }
    protected override void Release()
    {
    }
}

/// <summary>GL render bundles are recorded command lists replayed inline — recordable on any thread.</summary>
public sealed class GlRenderBundleEncoder : GpuRenderBundleEncoder
{
    private readonly GlCommandList _l = new();
    public override void SetPipeline(GpuRenderPipeline pipeline)
    {
        ref var c = ref _l.Add(GlOp.SetPipeline);
        c.O0 = pipeline;
    }
    public override void SetBindGroup(int index, GpuBindGroup group, ReadOnlySpan<uint> dynamicOffsets) => GlRecord.SetBindGroup(_l, index, group, dynamicOffsets);
    public override void SetVertexBuffer(int slot, GpuBuffer buffer, ulong offset = 0, ulong size = ulong.MaxValue)
    {
        ref var c = ref _l.Add(GlOp.SetVertexBuffer);
        c.I0 = slot;
        c.O0 = buffer;
        c.L0 = (long)offset;
    }
    public override void SetIndexBuffer(GpuBuffer buffer, IndexFormat format, ulong offset = 0, ulong size = ulong.MaxValue)
    {
        ref var c = ref _l.Add(GlOp.SetIndexBuffer);
        c.O0 = buffer;
        c.I0 = (int)format;
        c.L0 = (long)offset;
    }
    public override void Draw(int vertexCount, int instanceCount = 1, int firstVertex = 0, int firstInstance = 0)
    {
        ref var c = ref _l.Add(GlOp.Draw);
        c.I0 = vertexCount;
        c.I1 = instanceCount;
        c.I2 = firstVertex;
        c.I3 = firstInstance;
    }
    public override void DrawIndexed(int indexCount, int instanceCount = 1, int firstIndex = 0, int baseVertex = 0, int firstInstance = 0)
    {
        ref var c = ref _l.Add(GlOp.DrawIndexed);
        c.I0 = indexCount;
        c.I1 = instanceCount;
        c.I2 = firstIndex;
        c.I3 = baseVertex;
        c.I4 = firstInstance;
    }
    public override void DrawIndirect(GpuBuffer args, ulong offset)
    {
        ref var c = ref _l.Add(GlOp.DrawIndirect);
        c.O0 = args;
        c.L0 = (long)offset;
    }
    public override void DrawIndexedIndirect(GpuBuffer args, ulong offset)
    {
        ref var c = ref _l.Add(GlOp.DrawIndexedIndirect);
        c.O0 = args;
        c.L0 = (long)offset;
    }
    public override GpuRenderBundle Finish() => new GlRenderBundle(_l);
}

/// <summary>Replays command lists on the GL thread, skipping redundant state changes.</summary>
internal sealed unsafe class GlExecutor
{
    private readonly GlDevice _d;
    private readonly GL _gl;

    // pass
    private int _passW, _passH;
    private readonly Dictionary<string, uint> _fbos = new();
    private uint _boundFbo = uint.MaxValue;
    // pipeline + state cache
    private GlRenderPipeline? _pipe;
    private uint _program = uint.MaxValue, _vao = uint.MaxValue;
    private int _depthTest = -1, _depthWrite = -1, _cull = -1, _blend = -1, _scissor = -1, _polyOffset = -1;
    private DepthFunction _depthFunc;
    private TriangleFace _cullFace;
    private FrontFaceDirection _frontFace;
    private (BlendingFactor, BlendingFactor, BlendingFactor, BlendingFactor) _blendFunc;
    private (BlendEquationModeEXT, BlendEquationModeEXT) _blendEq;
    private int _colorMask = -1, _alphaToCoverage = -1;
    private (float, float) _polyOffsetVals;
    // bindings
    private readonly GlBindGroup?[] _groups = new GlBindGroup?[4];
    private readonly uint[][] _groupOffs = { new uint[4], new uint[4], new uint[4], new uint[4] };
    private int _groupDirty;
    private readonly (uint buf, long off, long size)[] _ubo = new (uint, long, long)[64];
    private readonly uint[] _unitTex = new uint[32];
    private readonly uint[] _unitSampler = new uint[32];
    private int _activeUnit = -1;
    // vertex input
    private readonly (GlBuffer? buf, long off)[] _vb = new (GlBuffer?, long)[16];
    private bool _vbDirty;
    private GlBuffer? _ib;
    private long _ibOff;
    private DrawElementsType _ibType;
    private uint _vaoIb = uint.MaxValue;
    private int _lastFirstInstance;

    public GlExecutor(GlDevice d)
    {
        _d = d;
        _gl = d.Gl;
    }

    public void InvalidateTextureUnit(int unit)
    {
        if (unit < _unitTex.Length)
            _unitTex[unit] = uint.MaxValue;
        _activeUnit = -1;
    }
    public void InvalidateFramebuffer() => _boundFbo = uint.MaxValue;
    public void InvalidateVao()
    {
        _vao = uint.MaxValue;
        _vaoIb = uint.MaxValue;
    }

    /// <summary>Forget all cached state (call after foreign GL code ran: the engine's own renderer, ImGui).</summary>
    public void InvalidateAll()
    {
        _boundFbo = uint.MaxValue;
        _program = uint.MaxValue;
        _vao = uint.MaxValue;
        _vaoIb = uint.MaxValue;
        _pipe = null;
        _depthTest = _depthWrite = _cull = _blend = _scissor = _polyOffset = _colorMask = _alphaToCoverage = -1;
        Array.Fill(_ubo, (uint.MaxValue, -1, -1));
        Array.Fill(_unitTex, uint.MaxValue);
        Array.Fill(_unitSampler, uint.MaxValue);
        _activeUnit = -1;
    }

    public void Run(GlCommandList list)
    {
        var items = list.Items;
        for (int i = 0; i < list.Count; i++)
        {
            ref var c = ref items[i];
            switch (c.Op)
            {
                case GlOp.BeginPass:
                    BeginPass((RenderPassDesc)c.O0!);
                    break;
                case GlOp.EndPass:
                    break;
                case GlOp.SetPipeline:
                    SetPipeline((GlRenderPipeline)c.O0!);
                    break;
                case GlOp.SetBindGroup:
                    {
                        _groups[c.I0] = (GlBindGroup)c.O0!;
                        var o = _groupOffs[c.I0];
                        o[0] = c.D0;
                        o[1] = c.D1;
                        o[2] = c.D2;
                        o[3] = c.D3;
                        _groupDirty |= 1 << c.I0;
                        break;
                    }
                case GlOp.SetVertexBuffer:
                    _vb[c.I0] = ((GlBuffer)c.O0!, c.L0);
                    _vbDirty = true;
                    break;
                case GlOp.SetIndexBuffer:
                    _ib = (GlBuffer)c.O0!;
                    _ibOff = c.L0;
                    _ibType = c.I0 == (int)IndexFormat.Uint16 ? DrawElementsType.UnsignedShort : DrawElementsType.UnsignedInt;
                    break;
                case GlOp.Draw:
                    PreDraw(c.I3);
                    if (c.I1 == 1)
                        _gl.DrawArrays(_pipe!.Mode, c.I2, (uint)c.I0);
                    else
                        _gl.DrawArraysInstanced(_pipe!.Mode, c.I2, (uint)c.I0, (uint)c.I1);
                    break;
                case GlOp.DrawIndexed:
                    {
                        PreDraw(c.I4);
                        BindIndexBuffer();
                        int isz = _ibType == DrawElementsType.UnsignedShort ? 2 : 4;
                        void* off = (void*)(_ibOff + (long)c.I2 * isz);
                        if (c.I1 == 1 && c.I3 == 0)
                            _gl.DrawElements(_pipe!.Mode, (uint)c.I0, _ibType, off);
                        else
                            _gl.DrawElementsInstancedBaseVertex(_pipe!.Mode, (uint)c.I0, _ibType, off, (uint)c.I1, c.I3);
                        break;
                    }
                case GlOp.DrawIndirect:
                    PreDraw(0);
                    _gl.BindBuffer(BufferTargetARB.DrawIndirectBuffer, ((GlBuffer)c.O0!).Id);
                    _gl.DrawArraysIndirect(_pipe!.Mode, (void*)c.L0);
                    break;
                case GlOp.DrawIndexedIndirect:
                    PreDraw(0);
                    BindIndexBuffer();
                    _gl.BindBuffer(BufferTargetARB.DrawIndirectBuffer, ((GlBuffer)c.O0!).Id);
                    _gl.DrawElementsIndirect(_pipe!.Mode, _ibType, (void*)c.L0);
                    break;
                case GlOp.MultiDrawIndexedIndirect:
                    PreDraw(0);
                    BindIndexBuffer();
                    _gl.BindBuffer(BufferTargetARB.DrawIndirectBuffer, ((GlBuffer)c.O0!).Id);
                    for (int k = 0; k < c.I0; k++)
                        _gl.DrawElementsIndirect(_pipe!.Mode, _ibType, (void*)(c.L0 + k * 20));
                    break;
                case GlOp.SetViewport:
                    _gl.Viewport((int)c.F0, (int)c.F1, (uint)c.F2, (uint)c.F3);
                    _gl.DepthRange(c.F4, c.F5);
                    break;
                case GlOp.SetScissor:
                    if (_scissor != 1)
                    {
                        _gl.Enable(EnableCap.ScissorTest);
                        _scissor = 1;
                    }
                    _gl.Scissor(c.I0, c.I1, (uint)c.I2, (uint)c.I3);
                    break;
                case GlOp.SetBlendConstant:
                    _gl.BlendColor(c.F0, c.F1, c.F2, c.F3);
                    break;
                case GlOp.ExecuteBundle:
                    Run((GlCommandList)c.O0!);
                    break;
                case GlOp.CopyBufferToBuffer:
                    _gl.BindBuffer(BufferTargetARB.CopyReadBuffer, ((GlBuffer)c.O0!).Id);
                    _gl.BindBuffer(BufferTargetARB.CopyWriteBuffer, ((GlBuffer)c.O1!).Id);
                    _gl.CopyBufferSubData(CopyBufferSubDataTarget.CopyReadBuffer, CopyBufferSubDataTarget.CopyWriteBuffer, (nint)c.L0, (nint)c.L1, (nuint)c.L2);
                    break;
                case GlOp.ClearBuffer:
                    {
                        var zeros = new byte[c.L1];
                        _gl.BindBuffer(BufferTargetARB.CopyWriteBuffer, ((GlBuffer)c.O0!).Id);
                        fixed (byte* p = zeros)
                            _gl.BufferSubData(BufferTargetARB.CopyWriteBuffer, (nint)c.L0, (nuint)c.L1, p);
                        break;
                    }
                case GlOp.CopyTextureToTexture:
                    CopyTexture((GlTexture)c.O0!, (GlTexture)c.O1!, c.I0, c.I1, c.I2, c.I3, c.I4, c.DCount);
                    break;
                case GlOp.BlitToDefault:
                    BlitToDefault((GlTexture)c.O0!, c.I0, c.I1);
                    break;
            }
        }
    }

    // ── passes ──

    private void BeginPass(RenderPassDesc desc)
    {
        uint fbo = 0;
        var first = desc.Color.Length > 0 ? (GlTextureView)desc.Color[0].View : desc.Depth is { } dd ? (GlTextureView)dd.View : null;
        if (first == null)
            return;
        if (!first.Tex.IsDefaultFramebuffer)
            fbo = Fbo(desc);
        if (_boundFbo != fbo)
        {
            _gl.BindFramebuffer(FramebufferTarget.Framebuffer, fbo);
            _boundFbo = fbo;
        }
        _passW = first.Width;
        _passH = first.Height;
        _gl.Viewport(0, 0, (uint)_passW, (uint)_passH);
        _gl.DepthRange(0, 1);
        if (_scissor != 0)
        {
            _gl.Disable(EnableCap.ScissorTest);
            _scissor = 0;
        }
        // Clears ignore nothing but masks: open them.
        bool anyClear = false;
        for (int i = 0; i < desc.Color.Length; i++)
        {
            var c = desc.Color[i];
            if (c.Load != LoadAction.Clear)
                continue;
            if (!anyClear)
            {
                _gl.ColorMask(true, true, true, true);
                _colorMask = 0xF;
                anyClear = true;
            }
            var v = c.ClearColor;
            float* col = stackalloc float[4] { v.X, v.Y, v.Z, v.W };
            if (fbo == 0)
            {
                _gl.ClearColor(v.X, v.Y, v.Z, v.W);
                _gl.Clear(ClearBufferMask.ColorBufferBit);
            }
            else
                _gl.ClearBuffer(BufferKind.Color, i, col);
        }
        if (desc.Depth is { Load: LoadAction.Clear } d)
        {
            if (_depthWrite != 1)
            {
                _gl.DepthMask(true);
                _depthWrite = 1;
            }
            float depth = d.ClearDepth;
            if (fbo == 0)
            {
                _gl.ClearDepth(depth);
                _gl.Clear(ClearBufferMask.DepthBufferBit);
            }
            else if (d.View.Texture.Format == GpuFormat.Depth24PlusStencil8)
                _gl.ClearBuffer((GLEnum)0x84F9, 0, depth, 0);   // GL_DEPTH_STENCIL
            else
                _gl.ClearBuffer(BufferKind.Depth, 0, &depth);
        }
        // WebGPU semantics: nothing is bound at the start of a pass.
        _pipe = null;
        Array.Clear(_groups);
        _groupDirty = 0;
        Array.Clear(_vb);
        _ib = null;
    }

    private uint Fbo(RenderPassDesc desc)
    {
        var key = new System.Text.StringBuilder();
        foreach (var c in desc.Color)
        {
            var v = (GlTextureView)c.View;
            key.Append(v.Tex.Id).Append(':').Append(v.BaseMip).Append(':').Append(v.BaseLayer).Append(',');
        }
        if (desc.Depth is { } d)
        {
            var v = (GlTextureView)d.View;
            key.Append('d').Append(v.Tex.Id).Append(':').Append(v.BaseMip).Append(':').Append(v.BaseLayer);
        }
        string k = key.ToString();
        if (_fbos.TryGetValue(k, out var fbo))
            return fbo;
        fbo = _gl.GenFramebuffer();
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, fbo);
        _boundFbo = fbo;
        var bufs = stackalloc GLEnum[Math.Max(1, desc.Color.Length)];
        for (int i = 0; i < desc.Color.Length; i++)
        {
            Attach((GlTextureView)desc.Color[i].View, FramebufferAttachment.ColorAttachment0 + i);
            bufs[i] = GLEnum.ColorAttachment0 + i;
        }
        if (desc.Color.Length == 0)
        {
            _gl.DrawBuffer(DrawBufferMode.None);
            _gl.ReadBuffer(ReadBufferMode.None);
        }
        else
            _gl.DrawBuffers((uint)desc.Color.Length, bufs);
        if (desc.Depth is { } dd)
        {
            var v = (GlTextureView)dd.View;
            Attach(v, v.Texture.Format == GpuFormat.Depth24PlusStencil8 ? FramebufferAttachment.DepthStencilAttachment : FramebufferAttachment.DepthAttachment);
        }
        var status = _gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        if (status != GLEnum.FramebufferComplete)
            Console.Error.WriteLine($"[rhi-gl] framebuffer incomplete: {status}");
        _fbos[k] = fbo;
        return fbo;
    }

    private void Attach(GlTextureView v, FramebufferAttachment att)
    {
        var t = v.Tex;
        if (t.Target == TextureTarget.Texture2D)
            _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, att, TextureTarget.Texture2D, t.Id, v.BaseMip);
        else if (t.Target == TextureTarget.TextureCubeMap)
            _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, att, TextureTarget.TextureCubeMapPositiveX + v.BaseLayer, t.Id, v.BaseMip);
        else
            _gl.FramebufferTextureLayer(FramebufferTarget.Framebuffer, att, t.Id, v.BaseMip, v.BaseLayer);
    }

    // ── pipeline state ──

    internal static GLEnum Cmp(CompareFunction c) => c switch
    {
        CompareFunction.Never => GLEnum.Never,
        CompareFunction.Less => GLEnum.Less,
        CompareFunction.Equal => GLEnum.Equal,
        CompareFunction.LessEqual => GLEnum.Lequal,
        CompareFunction.Greater => GLEnum.Greater,
        CompareFunction.NotEqual => GLEnum.Notequal,
        CompareFunction.GreaterEqual => GLEnum.Gequal,
        _ => GLEnum.Always,
    };

    private static BlendingFactor Bf(GpuBlendFactor f) => f switch
    {
        GpuBlendFactor.Zero => BlendingFactor.Zero,
        GpuBlendFactor.One => BlendingFactor.One,
        GpuBlendFactor.Src => BlendingFactor.SrcColor,
        GpuBlendFactor.OneMinusSrc => BlendingFactor.OneMinusSrcColor,
        GpuBlendFactor.SrcAlpha => BlendingFactor.SrcAlpha,
        GpuBlendFactor.OneMinusSrcAlpha => BlendingFactor.OneMinusSrcAlpha,
        GpuBlendFactor.Dst => BlendingFactor.DstColor,
        GpuBlendFactor.OneMinusDst => BlendingFactor.OneMinusDstColor,
        GpuBlendFactor.DstAlpha => BlendingFactor.DstAlpha,
        GpuBlendFactor.OneMinusDstAlpha => BlendingFactor.OneMinusDstAlpha,
        GpuBlendFactor.SrcAlphaSaturated => BlendingFactor.SrcAlphaSaturate,
        GpuBlendFactor.Constant => BlendingFactor.ConstantColor,
        _ => BlendingFactor.OneMinusConstantColor,
    };

    private static BlendEquationModeEXT Be(BlendOperation o) => o switch
    {
        BlendOperation.Subtract => BlendEquationModeEXT.FuncSubtract,
        BlendOperation.ReverseSubtract => BlendEquationModeEXT.FuncReverseSubtract,
        BlendOperation.Min => BlendEquationModeEXT.Min,
        BlendOperation.Max => BlendEquationModeEXT.Max,
        _ => BlendEquationModeEXT.FuncAdd,
    };

    private void SetPipeline(GlRenderPipeline p)
    {
        if (!ReferenceEquals(_pipe, p))
        {
            _groupDirty = 0xF;
            _vbDirty = true;
        }
        _pipe = p;
        if (_program != p.Program)
        {
            _gl.UseProgram(p.Program);
            _program = p.Program;
        }
        if (_vao != p.Vao)
        {
            _gl.BindVertexArray(p.Vao);
            _vao = p.Vao;
            _vaoIb = uint.MaxValue;
            _vbDirty = true;
        }
        var d = p.Desc;
        var ds = d.DepthStencil;
        int test = ds != null ? 1 : 0;
        if (_depthTest != test)
        {
            if (test == 1)
                _gl.Enable(EnableCap.DepthTest);
            else
                _gl.Disable(EnableCap.DepthTest);
            _depthTest = test;
        }
        if (ds is { } s)
        {
            var f = (DepthFunction)Cmp(s.DepthCompare);
            if (_depthFunc != f)
            {
                _gl.DepthFunc(f);
                _depthFunc = f;
            }
            int w = s.DepthWrite ? 1 : 0;
            if (_depthWrite != w)
            {
                _gl.DepthMask(s.DepthWrite);
                _depthWrite = w;
            }
            int po = s.DepthBias != 0 || s.DepthBiasSlopeScale != 0 ? 1 : 0;
            if (_polyOffset != po)
            {
                if (po == 1)
                    _gl.Enable(EnableCap.PolygonOffsetFill);
                else
                    _gl.Disable(EnableCap.PolygonOffsetFill);
                _polyOffset = po;
            }
            if (po == 1 && _polyOffsetVals != (s.DepthBiasSlopeScale, s.DepthBias))
            {
                _gl.PolygonOffset(s.DepthBiasSlopeScale, s.DepthBias);
                _polyOffsetVals = (s.DepthBiasSlopeScale, s.DepthBias);
            }
        }
        int cull = d.Cull == CullMode.None ? 0 : 1;
        if (_cull != cull)
        {
            if (cull == 1)
                _gl.Enable(EnableCap.CullFace);
            else
                _gl.Disable(EnableCap.CullFace);
            _cull = cull;
        }
        if (cull == 1)
        {
            var face = d.Cull == CullMode.Front ? TriangleFace.Front : TriangleFace.Back;
            if (_cullFace != face)
            {
                _gl.CullFace(face);
                _cullFace = face;
            }
        }
        var ff = d.FrontFace == FrontFace.Ccw ? FrontFaceDirection.Ccw : FrontFaceDirection.CW;
        if (_frontFace != ff)
        {
            _gl.FrontFace(ff);
            _frontFace = ff;
        }
        var blend = d.ColorTargets.Length > 0 ? d.ColorTargets[0].Blend : null;
        int be = blend != null ? 1 : 0;
        if (_blend != be)
        {
            if (be == 1)
                _gl.Enable(EnableCap.Blend);
            else
                _gl.Disable(EnableCap.Blend);
            _blend = be;
        }
        if (blend is { } b)
        {
            var fn = (Bf(b.Color.Src), Bf(b.Color.Dst), Bf(b.Alpha.Src), Bf(b.Alpha.Dst));
            if (_blendFunc != fn)
            {
                _gl.BlendFuncSeparate(fn.Item1, fn.Item2, fn.Item3, fn.Item4);
                _blendFunc = fn;
            }
            var eq = (Be(b.Color.Op), Be(b.Alpha.Op));
            if (_blendEq != eq)
            {
                _gl.BlendEquationSeparate(eq.Item1, eq.Item2);
                _blendEq = eq;
            }
        }
        int a2c = d.AlphaToCoverage && d.SampleCount > 1 ? 1 : 0;
        if (_alphaToCoverage != a2c)
        {
            if (a2c == 1)
                _gl.Enable(EnableCap.SampleAlphaToCoverage);
            else
                _gl.Disable(EnableCap.SampleAlphaToCoverage);
            _alphaToCoverage = a2c;
        }
        int mask = d.ColorTargets.Length > 0 ? (d.ColorTargets[0].WriteMask == 0 ? 0xF : d.ColorTargets[0].WriteMask & 0xF) : 0;
        if (_colorMask != mask)
        {
            _gl.ColorMask((mask & 1) != 0, (mask & 2) != 0, (mask & 4) != 0, (mask & 8) != 0);
            _colorMask = mask;
        }
    }

    // ── draws ──

    private void PreDraw(int firstInstance)
    {
        var p = _pipe!;
        if (_groupDirty != 0)
            ApplyGroups(p);
        if (_vbDirty || firstInstance != _lastFirstInstance)
            ApplyVertexBuffers(p, firstInstance);
    }

    private void ApplyGroups(GlRenderPipeline p)
    {
        var pl = (GlPipelineLayout)p.Layout;
        for (int g = 0; g < pl.Groups.Length && g < 4; g++)
        {
            if ((_groupDirty & (1 << g)) == 0)
                continue;
            var grp = _groups[g];
            if (grp == null)
                continue;
            var es = pl.Groups[g].Entries;
            var slots = pl.Slots[g];
            var offs = _groupOffs[g];
            int dyn = 0;
            for (int i = 0; i < es.Length; i++)
            {
                var le = es[i];
                // The group's entries are matched by binding number.
                BindGroupEntry be = default;
                bool found = false;
                foreach (var x in grp.Entries)
                if (x.Binding == le.Binding)
                {
                    be = x;
                    found = true;
                    break;
                }
                uint dynOff = le.HasDynamicOffset ? offs[dyn++] : 0;
                if (!found)
                    continue;
                int slot = slots[i];
                switch (le.Kind)
                {
                    case BindingKind.UniformBuffer:
                        {
                            var buf = (GlBuffer)be.Buffer!;
                            long off = (long)be.Offset + dynOff, size = (long)(be.Size == 0 ? buf.Size - be.Offset : be.Size);
                            if (_ubo[slot] != (buf.Id, off, size))
                            {
                                _gl.BindBufferRange(BufferTargetARB.UniformBuffer, (uint)slot, buf.Id, (nint)off, (nuint)size);
                                _ubo[slot] = (buf.Id, off, size);
                            }
                            break;
                        }
                    case BindingKind.Texture:
                        {
                            var t = ((GlTextureView)be.View!).Tex;
                            if (_unitTex[slot] != t.Id)
                            {
                                if (_activeUnit != slot)
                                {
                                    _gl.ActiveTexture(TextureUnit.Texture0 + slot);
                                    _activeUnit = slot;
                                }
                                _gl.BindTexture(t.Target, t.Id);
                                _unitTex[slot] = t.Id;
                            }
                            break;
                        }
                    case BindingKind.ReadOnlyStorageBuffer when le.GlTexels != GlTexelBuffer.None:
                        {
                            // a buffer texture over the whole buffer (GL 4.1 has no storage buffers, no glTexBufferRange);
                            // the unit is made active first: creating the buffer texture (first use) binds it there
                            if (_activeUnit != slot)
                            {
                                _gl.ActiveTexture(TextureUnit.Texture0 + slot);
                                _activeUnit = slot;
                            }
                            uint tex = ((GlBuffer)be.Buffer!).TexelTexture(le.GlTexels);
                            if (_unitTex[slot] != tex)
                            {
                                _gl.BindTexture(TextureTarget.TextureBuffer, tex);
                                _unitTex[slot] = tex;
                            }
                            break;
                        }
                    case BindingKind.Sampler:
                        {
                            if (slot < 0)
                                break;
                            var s = (GlSampler)be.Sampler!;
                            if (_unitSampler[slot] != s.Id)
                            {
                                _gl.BindSampler((uint)slot, s.Id);
                                _unitSampler[slot] = s.Id;
                            }
                            break;
                        }
                }
            }
        }
        _groupDirty = 0;
    }

    private void ApplyVertexBuffers(GlRenderPipeline p, int firstInstance)
    {
        var layouts = p.Desc.VertexBuffers;
        for (int s = 0; s < layouts.Length; s++)
        {
            var (buf, off) = _vb[s];
            if (buf == null)
                continue;
            var l = layouts[s];
            long baseOff = off + (l.StepMode == VertexStepMode.Instance && l.Stride > 0 ? (long)firstInstance * l.Stride : 0);
            if (p.Pointed[s] == (buf.Id, baseOff))
                continue;
            p.Pointed[s] = (buf.Id, baseOff);
            _gl.BindBuffer(BufferTargetARB.ArrayBuffer, buf.Id);
            foreach (var a in l.Attributes)
            {
                var (size, type, integer, norm) = AttribFormat(a.Format);
                void* ptr = (void*)(baseOff + a.Offset);
                if (integer)
                    _gl.VertexAttribIPointer((uint)a.Location, size, (VertexAttribIType)type, (uint)l.Stride, ptr);
                else
                    _gl.VertexAttribPointer((uint)a.Location, size, (VertexAttribPointerType)type, norm, (uint)l.Stride, ptr);
            }
        }
        _vbDirty = false;
        _lastFirstInstance = firstInstance;
    }

    private static (int size, GLEnum type, bool integer, bool norm) AttribFormat(VertexFormat f) => f switch
    {
        VertexFormat.Float32 => (1, GLEnum.Float, false, false),
        VertexFormat.Float32x2 => (2, GLEnum.Float, false, false),
        VertexFormat.Float32x3 => (3, GLEnum.Float, false, false),
        VertexFormat.Float32x4 => (4, GLEnum.Float, false, false),
        VertexFormat.Uint32 => (1, GLEnum.UnsignedInt, true, false),
        VertexFormat.Uint32x2 => (2, GLEnum.UnsignedInt, true, false),
        VertexFormat.Uint32x3 => (3, GLEnum.UnsignedInt, true, false),
        VertexFormat.Uint32x4 => (4, GLEnum.UnsignedInt, true, false),
        VertexFormat.Sint32 => (1, GLEnum.Int, true, false),
        VertexFormat.Sint32x2 => (2, GLEnum.Int, true, false),
        VertexFormat.Sint32x3 => (3, GLEnum.Int, true, false),
        VertexFormat.Sint32x4 => (4, GLEnum.Int, true, false),
        VertexFormat.Unorm8x4 => (4, GLEnum.UnsignedByte, false, true),
        // [malleus-perf] compact vertex formats (normalized integers / half floats)
        VertexFormat.Snorm8x4 => (4, GLEnum.Byte, false, true),
        VertexFormat.Unorm16x2 => (2, GLEnum.UnsignedShort, false, true),
        VertexFormat.Unorm16x4 => (4, GLEnum.UnsignedShort, false, true),
        VertexFormat.Snorm16x2 => (2, GLEnum.Short, false, true),
        VertexFormat.Snorm16x4 => (4, GLEnum.Short, false, true),
        VertexFormat.Float16x2 => (2, GLEnum.HalfFloat, false, false),
        VertexFormat.Float16x4 => (4, GLEnum.HalfFloat, false, false),
        _ => (4, GLEnum.UnsignedByte, true, false),
    };

    private void BindIndexBuffer()
    {
        if (_ib == null)
            return;
        if (_vaoIb != _ib.Id)
        {
            _gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, _ib.Id);
            _vaoIb = _ib.Id;
        }
    }

    // ── copies ──

    private void CopyTexture(GlTexture src, GlTexture dst, int w, int h, int srcMip, int dstMip, int srcLayer, int dstLayer)
    {
        uint read = _gl.GenFramebuffer(), draw = _gl.GenFramebuffer();
        bool depth = FormatInfo.IsDepth(src.Format);
        var att = depth ? FramebufferAttachment.DepthAttachment : FramebufferAttachment.ColorAttachment0;
        _gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, read);
        AttachTo(FramebufferTarget.ReadFramebuffer, att, src, srcMip, srcLayer);
        _gl.BindFramebuffer(FramebufferTarget.DrawFramebuffer, draw);
        AttachTo(FramebufferTarget.DrawFramebuffer, att, dst, dstMip, dstLayer);
        if (_scissor != 0)
        {
            _gl.Disable(EnableCap.ScissorTest);
            _scissor = 0;
        }
        _gl.BlitFramebuffer(0, 0, w, h, 0, 0, w, h, depth ? ClearBufferMask.DepthBufferBit : ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Nearest);
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
        _gl.DeleteFramebuffer(read);
        _gl.DeleteFramebuffer(draw);
        _boundFbo = uint.MaxValue;
    }

    private void AttachTo(FramebufferTarget target, FramebufferAttachment att, GlTexture t, int mip, int layer)
    {
        if (t.Target == TextureTarget.Texture2D)
            _gl.FramebufferTexture2D(target, att, TextureTarget.Texture2D, t.Id, mip);
        else
            _gl.FramebufferTextureLayer(target, att, t.Id, mip, layer);
    }

    private void BlitToDefault(GlTexture src, int dw, int dh)
    {
        uint read = _gl.GenFramebuffer();
        _gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, read);
        _gl.FramebufferTexture2D(FramebufferTarget.ReadFramebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, src.Id, 0);
        _gl.BindFramebuffer(FramebufferTarget.DrawFramebuffer, 0);
        if (_scissor != 0)
        {
            _gl.Disable(EnableCap.ScissorTest);
            _scissor = 0;
        }
        _gl.BlitFramebuffer(0, 0, src.Width, src.Height, 0, 0, dw, dh, ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Linear);
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
        _gl.DeleteFramebuffer(read);
        _boundFbo = uint.MaxValue;
    }
}
