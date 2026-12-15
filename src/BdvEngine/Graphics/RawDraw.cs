using Silk.NET.OpenGL;

namespace BdvEngine;

// Raw draws: geometry a game builds and draws itself from a custom shader — instanced particles, fires, trails, ribbons,
// decals, weather. A VertexBuffer holds floats, an IndexBuffer holds 16- or 32-bit indices, a VertexLayout binds float
// attributes of one or more vertex buffers to shader locations (per vertex or per instance) and draws indexed triangles,
// plain or instanced. RenderState sets the few states such a draw changes (blend function, polygon offset).
//
// Everything runs on Gfx.Ctx, so the same code draws on WebGPU (the default) and on OpenGL (--gl), and no Silk.NET type
// crosses the API: games never import Silk.NET. Typical use, from a MeshShader's SetObject (the renderer has bound the
// program and set the pass state; the next material restores its own blend and polygon offset):
//
//   _quad = VertexBuffer.Static(new float[] { -0.5f, -0.5f, 0,  0.5f, -0.5f, 0,  0.5f, 0.5f, 0,  -0.5f, 0.5f, 0 });
//   _inst = VertexBuffer.Dynamic(Capacity * 8);
//   _geo = new VertexLayout()
//       .Attribute(_quad, location: 0, size: 3, strideFloats: 3, offsetFloats: 0)
//       .PerInstance(_inst, location: 3, size: 4, strideFloats: 8, offsetFloats: 0)
//       .PerInstance(_inst, location: 4, size: 4, strideFloats: 8, offsetFloats: 4)
//       .Indices(IndexBuffer.Static(new ushort[] { 0, 1, 2, 0, 2, 3 }));
//   ...
//   _inst.Upload(_data, 0, count * 8);
//   _geo.DrawInstanced(6, count);
//
// The GPU objects live on the engine's main thread: create, upload and draw there. Dispose may be called from any thread
// (the release waits for the main thread, like every engine GPU object).

/// <summary>A GPU buffer of floats: vertex attributes, per-instance data (see <see cref="VertexLayout"/>).</summary>
public sealed unsafe class VertexBuffer : IDisposable
{
    private uint _handle;

    /// <summary>Capacity in floats.</summary>
    public int Floats { get; }

    internal uint Handle => _handle;

    private VertexBuffer(int floats, float* data, BufferUsageARB usage)
    {
        Floats = floats;
        var gl = Gfx.Ctx;
        _handle = gl.GenBuffer();
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, _handle);
        gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(floats * sizeof(float)), data, usage);
    }

    /// <summary>An empty buffer of <paramref name="floats"/> floats, rewritten often with <see cref="Upload(float[], int, int)"/>.</summary>
    public static VertexBuffer Dynamic(int floats) => new(floats, null, BufferUsageARB.DynamicDraw);

    /// <summary>A buffer holding <paramref name="data"/>, written once (a unit quad, seeds).</summary>
    public static VertexBuffer Static(ReadOnlySpan<float> data)
    {
        fixed (float* p = data)
            return new VertexBuffer(data.Length, p, BufferUsageARB.StaticDraw);
    }

    /// <summary>Copy <paramref name="countFloats"/> floats of <paramref name="data"/> from <paramref name="startFloat"/> on
    /// to the same place in the buffer (a ring of instances re-uploads only its dirty span). Nothing for a count of 0.</summary>
    public void Upload(float[] data, int startFloat, int countFloats)
    {
        if (countFloats <= 0)
            return;
        fixed (float* p = &data[startFloat])
            Write(startFloat, countFloats, p);
    }

    /// <summary>Copy <paramref name="data"/> into the buffer at <paramref name="offsetFloats"/>.</summary>
    public void Upload(ReadOnlySpan<float> data, int offsetFloats = 0)
    {
        if (data.IsEmpty)
            return;
        fixed (float* p = data)
            Write(offsetFloats, data.Length, p);
    }

    private void Write(int offsetFloats, int countFloats, float* p)
    {
        if (offsetFloats < 0 || offsetFloats + countFloats > Floats)
            throw new ArgumentOutOfRangeException(nameof(offsetFloats), $"VertexBuffer: floats {offsetFloats}..{offsetFloats + countFloats} beyond its {Floats}");
        var gl = Gfx.Ctx;
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, _handle);
        gl.BufferSubData(BufferTargetARB.ArrayBuffer, (nint)(offsetFloats * sizeof(float)), (nuint)(countFloats * sizeof(float)), p);
    }

    public void Dispose()
    {
        if (_handle == 0)
            return;
        Gfx.Ctx?.DeleteBuffer(_handle);
        _handle = 0;
    }
}

/// <summary>A GPU buffer of triangle indices, 16-bit (<see cref="Static(ReadOnlySpan{ushort})"/>,
/// <see cref="Dynamic(ReadOnlySpan{ushort})"/>) or 32-bit (<see cref="Dynamic32"/>). One index buffer may serve several
/// <see cref="VertexLayout"/>s (trails of one strip shape).</summary>
public sealed unsafe class IndexBuffer : IDisposable
{
    private uint _handle;

    /// <summary>Capacity in indices.</summary>
    public int Count { get; }

    /// <summary>32-bit indices (else 16-bit).</summary>
    public bool Is32 { get; }

    internal uint Handle => _handle;

    private IndexBuffer(int count, bool is32, void* data, BufferUsageARB usage)
    {
        Count = count;
        Is32 = is32;
        var gl = Gfx.Ctx;
        _handle = gl.GenBuffer();
        // the element binding is vertex-array state: bind it with the engine's scratch vertex array, never a game's
        RawDraw.BindScratch(gl);
        gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, _handle);
        gl.BufferData(BufferTargetARB.ElementArrayBuffer, (nuint)(count * (is32 ? 4 : 2)), data, usage);
        gl.BindVertexArray(0);
    }

    /// <summary>16-bit indices written once.</summary>
    public static IndexBuffer Static(ReadOnlySpan<ushort> data)
    {
        fixed (ushort* p = data)
            return new IndexBuffer(data.Length, false, p, BufferUsageARB.StaticDraw);
    }

    /// <summary>16-bit indices starting as <paramref name="data"/> (its length is the capacity), rewritten with
    /// <see cref="Upload(ReadOnlySpan{ushort})"/>.</summary>
    public static IndexBuffer Dynamic(ReadOnlySpan<ushort> data)
    {
        fixed (ushort* p = data)
            return new IndexBuffer(data.Length, false, p, BufferUsageARB.DynamicDraw);
    }

    /// <summary>Room for <paramref name="count"/> 32-bit indices, written with <see cref="Upload(ReadOnlySpan{uint})"/>.</summary>
    public static IndexBuffer Dynamic32(int count) => new(count, true, null, BufferUsageARB.DynamicDraw);

    /// <summary>Overwrite the first <c>data.Length</c> 16-bit indices.</summary>
    public void Upload(ReadOnlySpan<ushort> data)
    {
        if (Is32)
            throw new InvalidOperationException("IndexBuffer: 16-bit upload into a 32-bit index buffer");
        fixed (ushort* p = data)
            Write(data.Length, p);
    }

    /// <summary>Overwrite the first <c>data.Length</c> 32-bit indices.</summary>
    public void Upload(ReadOnlySpan<uint> data)
    {
        if (!Is32)
            throw new InvalidOperationException("IndexBuffer: 32-bit upload into a 16-bit index buffer");
        fixed (uint* p = data)
            Write(data.Length, p);
    }

    private void Write(int count, void* p)
    {
        if (count <= 0)
            return;
        if (count > Count)
            throw new ArgumentOutOfRangeException(nameof(count), $"IndexBuffer: {count} indices beyond its {Count}");
        var gl = Gfx.Ctx;
        RawDraw.BindScratch(gl);
        gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, _handle);
        gl.BufferSubData(BufferTargetARB.ElementArrayBuffer, 0, (nuint)(count * (Is32 ? 4 : 2)), p);
        gl.BindVertexArray(0);
    }

    public void Dispose()
    {
        if (_handle == 0)
            return;
        Gfx.Ctx?.DeleteBuffer(_handle);
        _handle = 0;
    }
}

/// <summary>Which vertex buffers feed which shader locations, plus the index buffer: everything one raw draw needs.
/// Build it once with <see cref="Attribute"/> / <see cref="PerInstance"/> / <see cref="Indices"/>, then draw with
/// <see cref="Draw"/> / <see cref="DrawInstanced"/>, or several draws in a row inside <c>using (var d = layout.Bind())</c>.
/// It does not own its buffers: dispose them yourself.</summary>
public sealed unsafe class VertexLayout : IDisposable
{
    private uint _vao;

    /// <summary>The index buffer the draws read (<see cref="Indices"/>).</summary>
    public IndexBuffer? IndexBuffer { get; private set; }

    public VertexLayout() => _vao = Gfx.Ctx.GenVertexArray();

    /// <summary>Float attribute at <paramref name="location"/>: <paramref name="size"/> floats (1–4) read every
    /// <paramref name="strideFloats"/> floats from <paramref name="offsetFloats"/> on. <paramref name="divisor"/> 0 = one
    /// per vertex, 1 = one per instance (<see cref="PerInstance"/>).</summary>
    public VertexLayout Attribute(VertexBuffer buffer, int location, int size, int strideFloats, int offsetFloats, int divisor = 0)
    {
        var gl = Gfx.Ctx;
        gl.BindVertexArray(_vao);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, buffer.Handle);
        gl.EnableVertexAttribArray((uint)location);
        gl.VertexAttribPointer((uint)location, size, VertexAttribPointerType.Float, false, (uint)(strideFloats * sizeof(float)),
                               (void*)(offsetFloats * sizeof(float)));
        gl.VertexAttribDivisor((uint)location, (uint)divisor);
        gl.BindVertexArray(0);
        return this;
    }

    /// <summary>A per-instance float attribute (<see cref="Attribute"/> with divisor 1).</summary>
    public VertexLayout PerInstance(VertexBuffer buffer, int location, int size, int strideFloats, int offsetFloats)
        => Attribute(buffer, location, size, strideFloats, offsetFloats, 1);

    /// <summary>The index buffer of the draws (may be shared with other layouts).</summary>
    public VertexLayout Indices(IndexBuffer indices)
    {
        var gl = Gfx.Ctx;
        gl.BindVertexArray(_vao);
        gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, indices.Handle);
        gl.BindVertexArray(0);
        IndexBuffer = indices;
        return this;
    }

    /// <summary>Draw <paramref name="indexCount"/> indices as triangles.</summary>
    public void Draw(int indexCount)
    {
        using var d = Bind();
        d.Draw(indexCount);
    }

    /// <summary>Draw <paramref name="indexCount"/> indices as triangles, <paramref name="instances"/> times.</summary>
    public void DrawInstanced(int indexCount, int instances)
    {
        using var d = Bind();
        d.DrawInstanced(indexCount, instances);
    }

    /// <summary>Bind for several draws in a row (uniforms may change between them); the scope's end unbinds.</summary>
    public Bound Bind()
    {
        if (IndexBuffer == null)
            throw new InvalidOperationException("VertexLayout: no index buffer (call Indices first)");
        Gfx.Ctx.BindVertexArray(_vao);
        return new Bound(IndexBuffer.Is32 ? DrawElementsType.UnsignedInt : DrawElementsType.UnsignedShort);
    }

    /// <summary>A bound <see cref="VertexLayout"/> (<see cref="VertexLayout.Bind"/>).</summary>
    public readonly ref struct Bound
    {
        private readonly DrawElementsType _type;

        internal Bound(DrawElementsType type) => _type = type;

        /// <summary>Draw <paramref name="indexCount"/> indices as triangles.</summary>
        public void Draw(int indexCount) => Gfx.Ctx.DrawElements(PrimitiveType.Triangles, (uint)indexCount, _type, null);

        /// <summary>Draw <paramref name="indexCount"/> indices as triangles, <paramref name="instances"/> times.</summary>
        public void DrawInstanced(int indexCount, int instances)
            => Gfx.Ctx.DrawElementsInstanced(PrimitiveType.Triangles, (uint)indexCount, _type, null, (uint)instances);

        public void Dispose() => Gfx.Ctx.BindVertexArray(0);
    }

    public void Dispose()
    {
        if (_vao == 0)
            return;
        Gfx.Ctx?.DeleteVertexArray(_vao);
        _vao = 0;
    }
}

/// <summary>The render states a raw draw sets (from a shader's SetObject, around its draw). The renderer sets its own
/// blend function and turns polygon offset off again for the next material.</summary>
public static class RenderState
{
    /// <summary>Blend function, one pair of factors for colour and alpha.</summary>
    public static void BlendFunc(BlendFactor src, BlendFactor dst)
        => Gfx.Ctx.BlendFunc(MeshRenderer.FactorGl(src), MeshRenderer.FactorGl(dst));

    /// <summary>Blend function with separate alpha factors (premultiplied VFX: One, OneMinusSrcAlpha, One, OneMinusSrcAlpha).</summary>
    public static void BlendFunc(BlendFactor srcRgb, BlendFactor dstRgb, BlendFactor srcAlpha, BlendFactor dstAlpha)
        => Gfx.Ctx.BlendFuncSeparate(MeshRenderer.FactorGl(srcRgb), MeshRenderer.FactorGl(dstRgb),
                                     MeshRenderer.FactorGl(srcAlpha), MeshRenderer.FactorGl(dstAlpha));

    /// <summary>Turn polygon offset on (filled triangles drawn <paramref name="factor"/> × slope + <paramref name="units"/>
    /// nearer, for ground-hugging decals). Turn it off after the draw with <see cref="NoPolygonOffset"/>.</summary>
    public static void PolygonOffset(float factor, float units)
    {
        var gl = Gfx.Ctx;
        gl.Enable(EnableCap.PolygonOffsetFill);
        gl.PolygonOffset(factor, units);
    }

    /// <summary>Turn polygon offset off.</summary>
    public static void NoPolygonOffset() => Gfx.Ctx.Disable(EnableCap.PolygonOffsetFill);
}

internal static class RawDraw
{
    private static GfxContext? _scratchCtx;
    private static uint _scratchVao;

    /// <summary>Bind a vertex array of the engine's own, for index-buffer writes (binding an index buffer changes the
    /// bound vertex array; core GL has no default one).</summary>
    internal static void BindScratch(GfxContext gl)
    {
        if (_scratchCtx != gl)
        {
            _scratchVao = gl.GenVertexArray();
            _scratchCtx = gl;
        }
        gl.BindVertexArray(_scratchVao);
    }
}
