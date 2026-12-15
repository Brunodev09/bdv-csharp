using System.Runtime.CompilerServices;
using BdvEngine.Rhi;
using Silk.NET.OpenGL;

namespace BdvEngine;

/// <summary>
/// [webgpu] The engine's backend-neutral immediate context (<see cref="Gfx.Ctx"/>): the subset of OpenGL 4.1 the renderer
/// uses — state, texture / buffer / vertex-array / framebuffer objects, clears, draws, readback — with Silk.NET's GL
/// signatures, so engine code ports by changing the type of its <c>GL</c> field. On the GL backend every call forwards to
/// OpenGL unchanged (one branch); on WebGPU it runs on <see cref="RhiGl"/>, which keeps GL's objects and state over the RHI
/// and turns draws into render passes, pipelines and bind groups. Programs are <see cref="Shader"/>s (Use / SetUniform).
/// docs/WEBGPU.md, "Phase B".
/// </summary>
public sealed unsafe class GfxContext
{
    private readonly GL? _gl;
    private readonly RhiGl? _rhi;

    public GfxContext(GL gl)
    {
        _gl = gl;
        _glThread = Environment.CurrentManagedThreadId;
    }

    // ── [malleus-glue2] GPU objects deleted from another thread ────────────────────────────────────────────────────────
    // The context lives on ONE thread: a GL context is current there, and the WebGPU RHI's GL-model state (its name tables,
    // bindings, the command stream) is not thread-safe either (RhiGl.CheckThread). Resources are often released from worker
    // threads (a streamed cache that rebuilds an entry in its Prepare on the thread pool and disposes the old meshes there —
    // MALLEUS's village renderer): on GL a glDelete* off the context's thread dereferences no current context and segfaults
    // the process (REQUESTS #84: the `--gl` dbtest / demons-a-play exit 139 the moment a village's look changed at night);
    // on WebGPU the RHI's dictionaries were mutated while the main thread drew (IndexOutOfRange in BindVertexArray, abort).
    // On both backends such releases wait in a queue for the context's thread, which drains it at the start of every frame
    // (DrainDeferredDeletes). Gate: tools/check_gcstress.cs "meshes disposed from worker threads while frames render"
    // (sketches/workerdispose_gate.cs), GL and WebGPU.
    private readonly int _glThread;
    private readonly System.Collections.Concurrent.ConcurrentQueue<(byte Kind, uint Name)> _deferred = new();
    /// <summary>True when the caller is not the context's thread (the thread that created it: the engine's main thread).</summary>
    public bool OffGlThread => Environment.CurrentManagedThreadId != _glThread;
    /// <summary>GPU objects released off the context's thread and not deleted yet.</summary>
    public int DeferredDeletes => _deferred.Count;
    /// <summary>Delete the GPU objects released from other threads (the context's thread, once a frame; no allocation when
    /// empty).</summary>
    public void DrainDeferredDeletes()
    {
        if (_deferred.IsEmpty || OffGlThread)
            return;
        while (_deferred.TryDequeue(out var d))
        {
            if (_rhi != null)
                switch (d.Kind)
                {
                    case 0:
                        _rhi.DeleteBuffer(d.Name);
                        break;
                    case 1:
                        _rhi.DeleteVertexArray(d.Name);
                        break;
                    case 2:
                        _rhi.DeleteTexture(d.Name);
                        break;
                    case 3:
                        _rhi.DeleteFramebuffer(d.Name);
                        break;
                    case 4:
                        _rhi.DeleteRenderbuffer(d.Name);
                        break;
                }
            else
                switch (d.Kind)
                {
                    case 0:
                        _gl!.DeleteBuffer(d.Name);
                        break;
                    case 1:
                        _gl!.DeleteVertexArray(d.Name);
                        break;
                    case 2:
                        _gl!.DeleteTexture(d.Name);
                        break;
                    case 3:
                        _gl!.DeleteFramebuffer(d.Name);
                        break;
                    case 4:
                        _gl!.DeleteRenderbuffer(d.Name);
                        break;
                }
        }
    }
    public GfxContext(RhiGl rhi)
    {
        _rhi = rhi;
        _glThread = Environment.CurrentManagedThreadId;
    }   // [malleus-glue2] (its thread)

    /// <summary>True when this context renders through the RHI (WebGPU), false on OpenGL.</summary>
    public bool IsRhi => _rhi != null;
    /// <summary>The OpenGL API on the GL backend (null on WebGPU). For GL-only code paths.</summary>
    public GL? Gl => _gl;
    /// <summary>The RHI emulation on WebGPU (null on GL).</summary>
    public RhiGl? Rhi => _rhi;

    // ── state ──
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Enable(EnableCap cap)
    {
        if (_rhi != null)
            _rhi.Enable(cap);
        else
            _gl!.Enable(cap);
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Disable(EnableCap cap)
    {
        if (_rhi != null)
            _rhi.Disable(cap);
        else
            _gl!.Disable(cap);
    }
    public bool IsEnabled(EnableCap cap) => _rhi != null ? _rhi.IsEnabled(cap) : _gl!.IsEnabled(cap);
    public void CullFace(TriangleFace mode)
    {
        if (_rhi != null)
            _rhi.CullFace(mode);
        else
            _gl!.CullFace(mode);
    }
    public void FrontFace(FrontFaceDirection mode)
    {
        if (_rhi != null)
            _rhi.FrontFace(mode);
        else
            _gl!.FrontFace(mode);
    }
    public void DepthMask(bool flag)
    {
        if (_rhi != null)
            _rhi.DepthMask(flag);
        else
            _gl!.DepthMask(flag);
    }
    public void DepthFunc(DepthFunction func)
    {
        if (_rhi != null)
            _rhi.DepthFunc(func);
        else
            _gl!.DepthFunc(func);
    }
    public void BlendFunc(BlendingFactor s, BlendingFactor d)
    {
        if (_rhi != null)
            _rhi.BlendFunc(s, d);
        else
            _gl!.BlendFunc(s, d);
    }
    public void BlendFuncSeparate(BlendingFactor sRgb, BlendingFactor dRgb, BlendingFactor sA, BlendingFactor dA)
    {
        if (_rhi != null)
            _rhi.BlendFuncSeparate(sRgb, dRgb, sA, dA);
        else
            _gl!.BlendFuncSeparate(sRgb, dRgb, sA, dA);
    }
    public void BlendEquation(BlendEquationModeEXT mode)
    {
        if (_rhi != null)
            _rhi.BlendEquation(mode);
        else
            _gl!.BlendEquation(mode);
    }
    public void BlendEquationSeparate(BlendEquationModeEXT rgb, BlendEquationModeEXT a)
    {
        if (_rhi != null)
            _rhi.BlendEquationSeparate(rgb, a);
        else
            _gl!.BlendEquationSeparate(rgb, a);
    }
    public void BlendColor(float r, float g, float b, float a)
    {
        if (_rhi != null)
            _rhi.BlendColor(r, g, b, a);
        else
            _gl!.BlendColor(r, g, b, a);
    }
    public void ColorMask(bool r, bool g, bool b, bool a)
    {
        if (_rhi != null)
            _rhi.ColorMask(r, g, b, a);
        else
            _gl!.ColorMask(r, g, b, a);
    }
    public void PolygonOffset(float factor, float units)
    {
        if (_rhi != null)
            _rhi.PolygonOffset(factor, units);
        else
            _gl!.PolygonOffset(factor, units);
    }
    public void ClearColor(float r, float g, float b, float a)
    {
        if (_rhi != null)
            _rhi.ClearColor(r, g, b, a);
        else
            _gl!.ClearColor(r, g, b, a);
    }
    public void ClearDepth(double d)
    {
        if (_rhi != null)
            _rhi.ClearDepth((float)d);
        else
            _gl!.ClearDepth(d);
    }
    public void Clear(ClearBufferMask mask)
    {
        if (_rhi != null)
            _rhi.Clear(mask);
        else
            _gl!.Clear(mask);
    }
    public void Clear(uint mask)
    {
        if (_rhi != null)
            _rhi.Clear((ClearBufferMask)mask);
        else
            _gl!.Clear(mask);
    }
    public void Viewport(int x, int y, uint w, uint h)
    {
        if (_rhi != null)
            _rhi.Viewport(x, y, (int)w, (int)h);
        else
            _gl!.Viewport(x, y, w, h);
    }
    public void Scissor(int x, int y, uint w, uint h)
    {
        if (_rhi != null)
            _rhi.Scissor(x, y, (int)w, (int)h);
        else
            _gl!.Scissor(x, y, w, h);
    }
    public void PixelStore(PixelStoreParameter p, int v)
    {
        if (_rhi != null)
            _rhi.PixelStore(p, v);
        else
            _gl!.PixelStore(p, v);
    }
    // [webgpu] wave 2: stencil state (no engine pass tests stencil; on WebGPU it is kept as state, stencil clears are no-ops
    // and an enabled stencil test is reported once), line width / hints (WebGPU: 1-px lines, no hints)
    public void StencilMask(uint mask)
    {
        if (_rhi != null)
            _rhi.StencilMask(mask);
        else
            _gl!.StencilMask(mask);
    }
    public void ClearStencil(int s)
    {
        if (_rhi != null)
            _rhi.ClearStencil(s);
        else
            _gl!.ClearStencil(s);
    }
    public void StencilFunc(StencilFunction func, int reference, uint mask)
    {
        if (_rhi != null)
            _rhi.StencilFunc(func, reference, mask);
        else
            _gl!.StencilFunc(func, reference, mask);
    }
    public void StencilOp(StencilOp sfail, StencilOp dpfail, StencilOp dppass)
    {
        if (_rhi != null)
            _rhi.StencilOp(sfail, dpfail, dppass);
        else
            _gl!.StencilOp(sfail, dpfail, dppass);
    }
    public void LineWidth(float w)
    {
        if (_rhi == null)
            _gl!.LineWidth(w);
    }
    public void Hint(HintTarget target, HintMode mode)
    {
        if (_rhi == null)
            _gl!.Hint(target, mode);
    }
    /// <summary>glFlush: on WebGPU submits the recorded work.</summary>
    public void Flush()
    {
        if (_rhi != null)
            _rhi.Flush();
        else
            _gl!.Flush();
    }
    /// <summary>glFinish: on WebGPU submits and waits for the GPU.</summary>
    public void Finish()
    {
        if (_rhi != null)
        {
            _rhi.Flush();
            _rhi.Device.WaitIdle();
        }
        else
            _gl!.Finish();
    }

    // ── [webgpu] query objects (timer queries for profiling). [wave 3] WebGPU: GL_TIME_ELAPSED = GPU timestamps at the start /
    // end of the render passes recorded while the query is active (RhiGl.Wave3.cs); other targets read 0. ──
    public uint GenQuery() => _rhi != null ? _rhi.GenQuery() : _gl!.GenQuery();
    public void DeleteQuery(uint q)
    {
        if (_rhi == null)
            _gl!.DeleteQuery(q);
    }
    public void BeginQuery(QueryTarget target, uint q)
    {
        if (_rhi != null)
            _rhi.BeginQuery(target, q);
        else
            _gl!.BeginQuery(target, q);
    }
    public void EndQuery(QueryTarget target)
    {
        if (_rhi != null)
            _rhi.EndQuery(target);
        else
            _gl!.EndQuery(target);
    }
    public void GetQueryObject(uint q, QueryObjectParameterName p, out ulong v)
    {
        if (_rhi != null)
            v = _rhi.GetQueryObject(q, p);
        else
            _gl!.GetQueryObject(q, p, out v);
    }
    public void GetQueryObject(uint q, QueryObjectParameterName p, out int v)
    {
        if (_rhi != null)
            v = (int)Math.Min(int.MaxValue, _rhi.GetQueryObject(q, p));
        else
            _gl!.GetQueryObject(q, p, out v);
    }

    // ── [wave 3] wireframe, multisampled renderbuffers, base-instance draws ──
    /// <summary>glPolygonMode. WebGPU: GL_LINE = wireframe pipelines (wgpu-native PolygonModeLine), GL_POINT draws filled.</summary>
    public void PolygonMode(TriangleFace face, Silk.NET.OpenGL.PolygonMode mode)
    {
        if (_rhi != null)
            _rhi.PolygonMode(face, mode);
        else
            _gl!.PolygonMode(face, mode);
    }
    /// <summary>glRenderbufferStorageMultisample. WebGPU: 4× (the only count besides 1), resolved by <see cref="BlitFramebuffer"/>.</summary>
    public void RenderbufferStorageMultisample(RenderbufferTarget target, uint samples, InternalFormat fmt, uint w, uint h)
    {
        if (_rhi != null)
            _rhi.RenderbufferStorageMultisample((int)samples, fmt, w, h);
        else
            _gl!.RenderbufferStorageMultisample(target, samples, fmt, w, h);
    }
    /// <summary>Base-instance draws exist on this context (WebGPU's firstInstance). GL 4.1 (macOS) has none: callers keep their
    /// GL path (re-pointing instance attributes) when false.</summary>
    public bool SupportsBaseInstance => _rhi != null;
    /// <summary>glDrawArraysInstancedBaseInstance (GL 4.2; WebGPU only here — check <see cref="SupportsBaseInstance"/>).</summary>
    public void DrawArraysInstancedBaseInstance(PrimitiveType mode, int first, uint count, uint instances, uint baseInstance)
    {
        if (_rhi == null)
            throw new NotSupportedException("glDrawArraysInstancedBaseInstance needs GL 4.2 (macOS has 4.1): check SupportsBaseInstance");
        _rhi.DrawArraysInstancedBaseInstance(mode, first, (int)count, (int)instances, (int)baseInstance);
    }
    /// <summary>glDrawElementsInstancedBaseVertexBaseInstance (GL 4.2; WebGPU only here — check <see cref="SupportsBaseInstance"/>).</summary>
    public void DrawElementsInstancedBaseVertexBaseInstance(PrimitiveType mode, uint count, DrawElementsType type, void* indices, uint instances, int baseVertex, uint baseInstance)
    {
        if (_rhi == null)
            throw new NotSupportedException("glDrawElementsInstancedBaseVertexBaseInstance needs GL 4.2 (macOS has 4.1): check SupportsBaseInstance");
        _rhi.DrawElementsInstancedBaseVertexBaseInstance(mode, (int)count, type, (long)indices, (int)instances, baseVertex, (int)baseInstance);
    }

    // ── queries ──
    public void GetInteger(GetPName p, out int v)
    {
        if (_rhi != null)
        {
            Span<int> s = stackalloc int[4];
            _rhi.GetInteger((GLEnum)p, s);
            v = s[0];
        }
        else
            _gl!.GetInteger(p, out v);
    }
    public void GetInteger(GLEnum p, out int v)
    {
        if (_rhi != null)
        {
            Span<int> s = stackalloc int[4];
            _rhi.GetInteger(p, s);
            v = s[0];
        }
        else
            _gl!.GetInteger(p, out v);
    }
    public void GetInteger(GetPName p, Span<int> v)
    {
        if (_rhi != null)
            _rhi.GetInteger((GLEnum)p, v);
        else
            _gl!.GetInteger(p, v);
    }
    public void GetInteger(GLEnum p, Span<int> v)
    {
        if (_rhi != null)
            _rhi.GetInteger(p, v);
        else
            _gl!.GetInteger(p, v);
    }
    public void GetInteger(GetPName p, int* v)
    {
        if (_rhi != null)
            _rhi.GetInteger((GLEnum)p, new Span<int>(v, 4));
        else
            _gl!.GetInteger(p, v);
    }
    public void GetFloat(GLEnum p, out float v)
    {
        if (_rhi != null)
            v = _rhi.GetFloat(p);
        else
            _gl!.GetFloat(p, out v);
    }
    public string GetStringS(StringName name) => _rhi != null ? (name == StringName.Renderer ? _rhi.Device.Caps.Adapter : _rhi.Device.Caps.Backend) : _gl!.GetStringS(name);

    // ── textures ──
    public uint GenTexture()
    {
        uint t = _rhi != null ? _rhi.GenTexture() : _gl!.GenTexture();
        if (BdvEngine.Rhi.WebGpu.GpuTally.On)
            BdvEngine.Rhi.WebGpu.GpuNames.NoteCaller("gltex" + t);
        return t;
    }   // [malleus-memdiet] (BDV_GPU_TALLY: who made it)
    public void DeleteTexture(uint t)
    {
        if (OffGlThread)
            _deferred.Enqueue((2, t));
        else if (_rhi != null)
            _rhi.DeleteTexture(t);
        else
            _gl!.DeleteTexture(t);
    }
    public void ActiveTexture(TextureUnit unit)
    {
        if (_rhi != null)
            _rhi.ActiveTexture(unit);
        else
            _gl!.ActiveTexture(unit);
    }
    public void BindTexture(TextureTarget target, uint t)
    {
        if (_rhi != null)
            _rhi.BindTexture(target, t);
        else
            _gl!.BindTexture(target, t);
    }
    public void TexImage2D(TextureTarget target, int level, InternalFormat ifmt, uint w, uint h, int border, PixelFormat fmt, PixelType type, void* pixels)
    {
        if (_rhi != null)
        {
            _rhi.TexImage2D(target, level, ifmt, w, h, border, fmt, type, pixels);
            return;
        }
        long t0 = SlowTex ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        _gl!.TexImage2D(target, level, ifmt, w, h, border, fmt, type, pixels);
        if (SlowTex && System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds > 2 && _slowTexReports++ < 40)
            Console.WriteLine($"[gl] TexImage2D {w}x{h} took {System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds:F1} ms (waiting for the GPU): "
                + string.Join(" < ", Environment.StackTrace.Split('\n').Skip(2).Take(5).Select(l => l.Trim().Split(" in ")[0].Replace("at ", ""))));
    }
    public void TexImage3D(TextureTarget target, int level, InternalFormat ifmt, uint w, uint h, uint d, int border, PixelFormat fmt, PixelType type, void* pixels)
    {
        if (_rhi != null)
            _rhi.TexImage3D(target, level, ifmt, w, h, d, border, fmt, type, pixels);
        else
            _gl!.TexImage3D(target, level, ifmt, w, h, d, border, fmt, type, pixels);
    }
    public void TexSubImage2D(TextureTarget target, int level, int x, int y, uint w, uint h, PixelFormat fmt, PixelType type, void* pixels)
    {
        if (_rhi != null)
        {
            _rhi.TexSubImage2D(target, level, x, y, w, h, fmt, type, pixels);
            return;
        }
        long t0 = SlowTex ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        _gl!.TexSubImage2D(target, level, x, y, w, h, fmt, type, pixels);
        if (SlowTex && System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds > 2 && _slowTexReports++ < 40)
            Console.WriteLine($"[gl] TexSubImage2D {w}x{h} took {System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds:F1} ms (waiting for the GPU): "
                + string.Join(" < ", Environment.StackTrace.Split('\n').Skip(2).Take(4).Select(l => l.Trim().Split(" in ")[0].Replace("at ", ""))));
    }
    private static readonly bool SlowTex = Environment.GetEnvironmentVariable("BDV_GL_SLOWTEX") == "1";

    /// <summary>glTexSubImage2D of <paramref name="bytes"/> client bytes (rows of <paramref name="rowLength"/> texels, 0 = w)
    /// into the bound texture without making the CPU wait. GL: through a pixel-unpack buffer orphaned per upload, so the copy
    /// runs on the GPU timeline — Apple's GL makes a client-memory upload into a texture that queued or in-flight work samples
    /// wait for that work (MALLEUS: 18–30 ms of main-thread waiting a frame for a canvas texture redrawn every frame, CPU and
    /// GPU then running one after the other; a glyph-atlas upload: a 15–30 ms hitch). WebGPU: a queue write (never waits).</summary>
    public void TexSubImage2DStreamed(TextureTarget target, int level, int x, int y, uint w, uint h, PixelFormat fmt, PixelType type, void* pixels, long bytes, int rowLength = 0)
    {
        if (_rhi != null)
        {
            if (rowLength != 0 && rowLength != (int)w)
                PixelStore(PixelStoreParameter.UnpackRowLength, rowLength);
            _rhi.TexSubImage2D(target, level, x, y, w, h, fmt, type, pixels);
            if (rowLength != 0 && rowLength != (int)w)
                PixelStore(PixelStoreParameter.UnpackRowLength, 0);
            return;
        }
        var gl = _gl!;
        if (!StreamedUploads || bytes < StreamMinBytes)
        {
            if (rowLength != 0 && rowLength != (int)w)
                gl.PixelStore(PixelStoreParameter.UnpackRowLength, rowLength);
            gl.TexSubImage2D(target, level, x, y, w, h, fmt, type, pixels);
            if (rowLength != 0 && rowLength != (int)w)
                gl.PixelStore(PixelStoreParameter.UnpackRowLength, 0);
            return;
        }
        if (_streamPbo == 0)
            _streamPbo = gl.GenBuffer();
        gl.BindBuffer(BufferTargetARB.PixelUnpackBuffer, _streamPbo);
        gl.BufferData(BufferTargetARB.PixelUnpackBuffer, (nuint)bytes, null, BufferUsageARB.StreamDraw);   // orphan
        gl.BufferSubData(BufferTargetARB.PixelUnpackBuffer, 0, (nuint)bytes, pixels);
        if (rowLength != 0 && rowLength != (int)w)
            gl.PixelStore(PixelStoreParameter.UnpackRowLength, rowLength);
        gl.TexSubImage2D(target, level, x, y, w, h, fmt, type, null);
        if (rowLength != 0 && rowLength != (int)w)
            gl.PixelStore(PixelStoreParameter.UnpackRowLength, 0);
        gl.BindBuffer(BufferTargetARB.PixelUnpackBuffer, 0);
    }
    private uint _streamPbo;
    private static readonly bool StreamedUploads = Environment.GetEnvironmentVariable("BDV_GL_STREAMED_UPLOADS") != "0";
    /// <summary>Smaller uploads go straight from client memory: a pixel-buffer upload costs a blit of its own in Apple's GL,
    /// and a page of new text uploads hundreds of glyphs at once (BDV_GL_STREAM_MIN, bytes).</summary>
    private static readonly long StreamMinBytes = long.TryParse(Environment.GetEnvironmentVariable("BDV_GL_STREAM_MIN"), out var m) ? m : 16 * 1024;
    private int _slowTexReports;
    public void TexSubImage3D(TextureTarget target, int level, int x, int y, int z, uint w, uint h, uint d, PixelFormat fmt, PixelType type, void* pixels)
    {
        if (_rhi != null)
            _rhi.TexSubImage3D(target, level, x, y, z, w, h, d, fmt, type, pixels);
        else
            _gl!.TexSubImage3D(target, level, x, y, z, w, h, d, fmt, type, pixels);
    }

    /// <summary>[wyrdmark-ocean] glTexSubImage3D of <paramref name="bytes"/> client bytes into the bound 3D / array texture
    /// without making the CPU wait (<see cref="TexSubImage2DStreamed"/> for layers: per-frame simulation fields — the ocean's
    /// CPU wave field on GL was 10–16 ms of main-thread waiting a frame on Apple's GL). WebGPU: a queue write.</summary>
    public void TexSubImage3DStreamed(TextureTarget target, int level, int x, int y, int z, uint w, uint h, uint d, PixelFormat fmt, PixelType type, void* pixels, long bytes)
    {
        if (_rhi != null)
        {
            _rhi.TexSubImage3D(target, level, x, y, z, w, h, d, fmt, type, pixels);
            return;
        }
        var gl = _gl!;
        if (!StreamedUploads || bytes < StreamMinBytes)
        {
            gl.TexSubImage3D(target, level, x, y, z, w, h, d, fmt, type, pixels);
            return;
        }
        if (_streamPbo == 0)
            _streamPbo = gl.GenBuffer();
        gl.BindBuffer(BufferTargetARB.PixelUnpackBuffer, _streamPbo);
        gl.BufferData(BufferTargetARB.PixelUnpackBuffer, (nuint)bytes, null, BufferUsageARB.StreamDraw);   // orphan
        gl.BufferSubData(BufferTargetARB.PixelUnpackBuffer, 0, (nuint)bytes, pixels);
        gl.TexSubImage3D(target, level, x, y, z, w, h, d, fmt, type, null);
        gl.BindBuffer(BufferTargetARB.PixelUnpackBuffer, 0);
    }
    public void TexParameter(TextureTarget target, TextureParameterName p, int v)
    {
        if (_rhi != null)
            _rhi.TexParameter(target, p, v);
        else
            _gl!.TexParameter(target, p, v);
    }
    public void TexParameter(TextureTarget target, TextureParameterName p, float v)
    {
        if (_rhi != null)
            _rhi.TexParameter(target, p, v);
        else
            _gl!.TexParameter(target, p, v);
    }
    public void TexParameter(TextureTarget target, TextureParameterName p, float* v)
    {
        if (_rhi != null)
            _rhi.TexParameter(target, p, v);
        else
            _gl!.TexParameter(target, p, v);
    }
    public void TexParameter(TextureTarget target, GLEnum p, float v)
    {
        if (_rhi != null)
            _rhi.TexParameter(target, p, v);
        else
            _gl!.TexParameter(target, p, v);
    }
    public void GenerateMipmap(TextureTarget target)
    {
        if (_rhi != null)
            _rhi.GenerateMipmap(target);
        else
            _gl!.GenerateMipmap(target);
    }
    public void TexBuffer(TextureTarget target, SizedInternalFormat fmt, uint buffer)
    {
        if (_rhi != null)
            _rhi.TexBuffer(target, buffer);
        else
            _gl!.TexBuffer(target, fmt, buffer);
    }

    // ── buffers / vertex arrays ──
    public uint GenBuffer()
    {
        uint b = _rhi != null ? _rhi.GenBuffer() : _gl!.GenBuffer();
        if (BdvEngine.Rhi.WebGpu.GpuTally.On)
            BdvEngine.Rhi.WebGpu.GpuNames.NoteCaller("glbuf" + b);
        return b;
    }   // [malleus-memdiet]
    public void DeleteBuffer(uint b)
    {
        if (OffGlThread)
            _deferred.Enqueue((0, b));
        else if (_rhi != null)
            _rhi.DeleteBuffer(b);
        else
            _gl!.DeleteBuffer(b);
    }
    public void BindBuffer(BufferTargetARB target, uint b)
    {
        if (_rhi != null)
            _rhi.BindBuffer(target, b);
        else
            _gl!.BindBuffer(target, b);
    }
    public void BufferData(BufferTargetARB target, nuint size, void* data, BufferUsageARB usage)
    {
        if (_rhi != null)
            _rhi.BufferData(target, size, data, usage);
        else
            _gl!.BufferData(target, size, data, usage);
    }
    public void BufferSubData(BufferTargetARB target, nint offset, nuint size, void* data)
    {
        if (_rhi != null)
            _rhi.BufferSubData(target, offset, size, data);
        else
            _gl!.BufferSubData(target, offset, size, data);
    }
    /// <summary>[malleus-perf] glGetBufferSubData: read <paramref name="size"/> bytes of the bound buffer back (blocking: it
    /// waits for the GPU on WebGPU). For rare reads of released CPU copies (Mesh.ReleaseCpu), never per frame.</summary>
    public void GetBufferSubData(BufferTargetARB target, nint offset, nuint size, void* data)
    {
        if (_rhi != null)
            _rhi.GetBufferSubData(target, offset, size, data);
        else
            _gl!.GetBufferSubData(target, offset, size, data);
    }
    public uint GenVertexArray() => _rhi != null ? _rhi.GenVertexArray() : _gl!.GenVertexArray();
    public void DeleteVertexArray(uint v)
    {
        if (OffGlThread)
            _deferred.Enqueue((1, v));
        else if (_rhi != null)
            _rhi.DeleteVertexArray(v);
        else
            _gl!.DeleteVertexArray(v);
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void BindVertexArray(uint v)
    {
        if (_rhi != null)
            _rhi.BindVertexArray(v);
        else
            _gl!.BindVertexArray(v);
    }
    public void EnableVertexAttribArray(uint i)
    {
        if (_rhi != null)
            _rhi.EnableVertexAttribArray(i);
        else
            _gl!.EnableVertexAttribArray(i);
    }
    public void DisableVertexAttribArray(uint i)
    {
        if (_rhi != null)
            _rhi.DisableVertexAttribArray(i);
        else
            _gl!.DisableVertexAttribArray(i);
    }
    public void VertexAttribPointer(uint i, int size, VertexAttribPointerType type, bool normalized, uint stride, void* pointer)
    {
        if (_rhi != null)
            _rhi.VertexAttribPointer(i, size, type, normalized, (int)stride, (long)pointer);
        else
            _gl!.VertexAttribPointer(i, size, type, normalized, stride, pointer);
    }
    public void VertexAttribIPointer(uint i, int size, VertexAttribIType type, uint stride, void* pointer)
    {
        if (_rhi != null)
            _rhi.VertexAttribIPointer(i, size, type, (int)stride, (long)pointer);
        else
            _gl!.VertexAttribIPointer(i, size, type, stride, pointer);
    }
    public void VertexAttribDivisor(uint i, uint divisor)
    {
        if (_rhi != null)
            _rhi.VertexAttribDivisor(i, divisor);
        else
            _gl!.VertexAttribDivisor(i, divisor);
    }
    /// <summary>Generic attribute value (GL). On WebGPU an input no buffer feeds reads white (colour inputs) or (0,0,0,1),
    /// which is what the engine sets.</summary>
    public void VertexAttrib4(uint i, float x, float y, float z, float w)
    {
        if (_rhi == null)
            _gl!.VertexAttrib4(i, x, y, z, w);
    }

    // ── draws ──
    public void DrawArrays(PrimitiveType mode, int first, uint count)
    {
        if (_rhi != null)
            _rhi.DrawArrays(mode, first, (int)count);
        else
        {
            bool t = BdvEngine.Graphics.GpuPassTimes.DrawBegin();
            _gl!.DrawArrays(mode, first, count);
            if (t)
                BdvEngine.Graphics.GpuPassTimes.DrawEnd();
        }
    }
    public void DrawArraysInstanced(PrimitiveType mode, int first, uint count, uint instances)
    {
        if (_rhi != null)
            _rhi.DrawArraysInstanced(mode, first, (int)count, (int)instances);
        else
        {
            bool t = BdvEngine.Graphics.GpuPassTimes.DrawBegin();
            _gl!.DrawArraysInstanced(mode, first, count, instances);
            if (t)
                BdvEngine.Graphics.GpuPassTimes.DrawEnd();
        }
    }
    public void DrawElements(PrimitiveType mode, uint count, DrawElementsType type, void* indices)
    {
        if (_rhi != null)
            _rhi.DrawElements(mode, (int)count, type, (long)indices);
        else
        {
            bool t = BdvEngine.Graphics.GpuPassTimes.DrawBegin();
            _gl!.DrawElements(mode, count, type, indices);
            if (t)
                BdvEngine.Graphics.GpuPassTimes.DrawEnd();
        }
    }
    public void DrawElementsInstanced(PrimitiveType mode, uint count, DrawElementsType type, void* indices, uint instances)
    {
        if (_rhi != null)
            _rhi.DrawElementsInstanced(mode, (int)count, type, (long)indices, (int)instances);
        else
        {
            bool t = BdvEngine.Graphics.GpuPassTimes.DrawBegin();
            _gl!.DrawElementsInstanced(mode, count, type, indices, instances);
            if (t)
                BdvEngine.Graphics.GpuPassTimes.DrawEnd();
        }
    }
    /// <summary>glMultiDrawElements. WebGPU: ranges that follow each other in the index buffer merge into one draw (the
    /// automatic batches' ranges mostly do), the rest are separate draws (<see cref="RhiGl.MultiDrawElements"/>).</summary>
    public void MultiDrawElements(PrimitiveType mode, uint* counts, DrawElementsType type, void** indices, uint drawcount)
    {
        if (_rhi == null)
        {
            bool t = BdvEngine.Graphics.GpuPassTimes.DrawBegin();
            _gl!.MultiDrawElements(mode, counts, type, indices, drawcount);
            if (t)
                BdvEngine.Graphics.GpuPassTimes.DrawEnd();
            return;
        }
        _rhi.MultiDrawElements(mode, counts, type, indices, (int)drawcount);
    }
    public void DrawElementsBaseVertex(PrimitiveType mode, uint count, DrawElementsType type, void* indices, int baseVertex)
    {
        if (_rhi != null)
            _rhi.DrawElementsBaseVertex(mode, (int)count, type, (long)indices, baseVertex);
        else
        {
            bool t = BdvEngine.Graphics.GpuPassTimes.DrawBegin();
            _gl!.DrawElementsBaseVertex(mode, count, type, indices, baseVertex);
            if (t)
                BdvEngine.Graphics.GpuPassTimes.DrawEnd();
        }
    }

    // ── framebuffers ──
    public uint GenFramebuffer() => _rhi != null ? _rhi.GenFramebuffer() : _gl!.GenFramebuffer();
    public void DeleteFramebuffer(uint f)
    {
        if (OffGlThread)
            _deferred.Enqueue((3, f));
        else if (_rhi != null)
            _rhi.DeleteFramebuffer(f);
        else
            _gl!.DeleteFramebuffer(f);
    }
    public void BindFramebuffer(FramebufferTarget target, uint f)
    {
        if (_rhi != null)
            _rhi.BindFramebuffer(target, f);
        else
            _gl!.BindFramebuffer(target, f);
    }
    public void FramebufferTexture2D(FramebufferTarget target, FramebufferAttachment att, TextureTarget texTarget, uint tex, int level)
    {
        if (_rhi != null)
            _rhi.FramebufferTexture2D(target, att, texTarget, tex, level);
        else
            _gl!.FramebufferTexture2D(target, att, texTarget, tex, level);
    }
    public void FramebufferTextureLayer(FramebufferTarget target, FramebufferAttachment att, uint tex, int level, int layer)
    {
        if (_rhi != null)
            _rhi.FramebufferTextureLayer(target, att, tex, level, layer);
        else
            _gl!.FramebufferTextureLayer(target, att, tex, level, layer);
    }
    public uint GenRenderbuffer() => _rhi != null ? _rhi.GenRenderbuffer() : _gl!.GenRenderbuffer();
    public void DeleteRenderbuffer(uint r)
    {
        if (OffGlThread)
            _deferred.Enqueue((4, r));
        else if (_rhi != null)
            _rhi.DeleteRenderbuffer(r);
        else
            _gl!.DeleteRenderbuffer(r);
    }
    public void BindRenderbuffer(RenderbufferTarget target, uint r)
    {
        if (_rhi != null)
            _rhi.BindRenderbuffer(r);
        else
            _gl!.BindRenderbuffer(target, r);
    }
    public void RenderbufferStorage(RenderbufferTarget target, InternalFormat fmt, uint w, uint h)
    {
        if (_rhi != null)
            _rhi.RenderbufferStorage(fmt, w, h);
        else
            _gl!.RenderbufferStorage(target, fmt, w, h);
    }
    public void FramebufferRenderbuffer(FramebufferTarget target, FramebufferAttachment att, RenderbufferTarget rbTarget, uint rb)
    {
        if (_rhi != null)
            _rhi.FramebufferRenderbuffer(target, att, rb);
        else
            _gl!.FramebufferRenderbuffer(target, att, rbTarget, rb);
    }
    public GLEnum CheckFramebufferStatus(FramebufferTarget target) => _rhi != null ? _rhi.CheckFramebufferStatus(target) : _gl!.CheckFramebufferStatus(target);
    public void DrawBuffer(DrawBufferMode mode)
    {
        if (_rhi != null)
            _rhi.DrawBuffer(mode == DrawBufferMode.None);
        else
            _gl!.DrawBuffer(mode);
    }
    /// <summary>[mrt] glDrawBuffers(n, { COLOR_ATTACHMENT0 … COLOR_ATTACHMENT0 + n − 1 }) on the bound draw framebuffer
    /// (three's multiple render targets); n = 0 is GL_NONE.</summary>
    public void DrawBuffers(int n)
    {
        if (_rhi != null)
        {
            _rhi.DrawBuffers(n);
            return;
        }
        if (n <= 0)
        {
            _gl!.DrawBuffer(DrawBufferMode.None);
            return;
        }
        var bufs = stackalloc GLEnum[n];
        for (int i = 0; i < n; i++)
            bufs[i] = GLEnum.ColorAttachment0 + i;
        _gl!.DrawBuffers((uint)n, bufs);
    }
    /// <summary>glReadBuffer of the bound read framebuffer. [mrt] On WebGPU a colour attachment selects what
    /// <see cref="ReadPixels"/> and <see cref="BlitFramebuffer"/> read (other modes: attachment 0).</summary>
    public void ReadBuffer(ReadBufferMode mode)
    {
        if (_rhi != null)
        {
            int i = (int)mode - (int)ReadBufferMode.ColorAttachment0;
            _rhi.ReadBuffer(i is >= 0 and < 8 ? i : 0);
        }
        else
            _gl!.ReadBuffer(mode);
    }
    /// <summary>glCopyTexSubImage3D: a (<paramref name="w"/> × <paramref name="h"/>) region of the read framebuffer's colour
    /// into slice <paramref name="zoffset"/> of the bound 3D / array texture. [webgpu] A texture-to-texture copy of the read
    /// attachment (formats must match; offsets 0, the whole attachment).</summary>
    public void CopyTexSubImage3D(TextureTarget target, int level, int xoffset, int yoffset, int zoffset, int x, int y, uint w, uint h)
    {
        if (_rhi != null)
            _rhi.CopyTexSubImage3D(target, level, xoffset, yoffset, zoffset, x, y, (int)w, (int)h);
        else
            _gl!.CopyTexSubImage3D(target, level, xoffset, yoffset, zoffset, x, y, w, h);
    }
    public void BlitFramebuffer(int sx0, int sy0, int sx1, int sy1, int dx0, int dy0, int dx1, int dy1, ClearBufferMask mask, BlitFramebufferFilter filter)
    {
        if (_rhi != null)
            _rhi.BlitFramebuffer(sx0, sy0, sx1, sy1, dx0, dy0, dx1, dy1, mask, filter == BlitFramebufferFilter.Linear);
        else
            _gl!.BlitFramebuffer(sx0, sy0, sx1, sy1, dx0, dy0, dx1, dy1, mask, filter);
    }
    public void ReadPixels(int x, int y, uint w, uint h, PixelFormat fmt, PixelType type, void* pixels)
    {
        Readbacks++;
        if (_rhi != null)
            _rhi.ReadPixels(x, y, (int)w, (int)h, fmt, type, pixels);
        else
            _gl!.ReadPixels(x, y, w, h, fmt, type, pixels);
    }
    /// <summary>[dom-gpu] glReadPixels / glGetTexImage calls made through the context since start, both backends (gates assert
    /// that a path makes none per frame).</summary>
    public static long Readbacks;
    /// <summary>[webgpu] glGetTexImage of the texture bound to <paramref name="target"/> (2D; RGBA / RGB / R × UnsignedByte /
    /// Float / HalfFloat), rows bottom-up as GL.</summary>
    public void GetTexImage(TextureTarget target, int level, PixelFormat fmt, PixelType type, void* pixels)
    {
        Readbacks++;
        if (_rhi != null)
            _rhi.GetTexImage(target, level, fmt, type, pixels);
        else
            _gl!.GetTexImage(target, level, fmt, type, pixels);
    }
}
