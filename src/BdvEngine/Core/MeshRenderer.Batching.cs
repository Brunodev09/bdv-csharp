using System.Numerics;
using Silk.NET.OpenGL;

namespace BdvEngine;

/// <summary>
/// [batching] Automatic batching (<see cref="WorldEnvironment.AutoBatch"/>), the renderer's side. The decisions — grouping
/// keys, which candidates are unchanged members, when to rebuild, the merged geometry, the per-item data and the index
/// ranges to draw — are <see cref="AutoBatchPlanner"/>'s (backend-neutral). Here: which draws are candidates (a program
/// with a batched variant, see <see cref="RegisterColorCandidate"/>), drawing a three.js-ordered segment of the opaque list
/// (batched runs and one-by-one draws interleaved in list order), the shadow pass's batches, and the OpenGL resources: one
/// vertex array per batch (<see cref="BatchGeometry"/>), the item data in an RGBA32F buffer texture on unit
/// <see cref="BatchedMeshShader.ItemUnit"/>, ranges drawn with glDrawElements / glMultiDrawElements.
/// </summary>
internal sealed partial class MeshRenderer
{
    /// <summary>[stats] Batch builds so far (all renderers).</summary>
    internal static long BatchBuilds => AutoBatchPlanner.Builds;

    private AutoBatchPlanner? _planner;
    private AutoBatchPlanner Planner => _planner ??= new AutoBatchPlanner(FreeBatchGpu);
    private bool _autoBatch;
    private SimObject? _batchRoot;
    private BatchedDepthShader? _batchedDepth;
    private Batch?[] _queueShadowBatch = Array.Empty<Batch?>();
    private Batch?[] _compShadowBatch = Array.Empty<Batch?>();
    private bool[] _queueShadowDrawn = Array.Empty<bool>(), _compShadowDrawn = Array.Empty<bool>();
    private int[] _rangeFirst = new int[64], _rangeCount = new int[64];
    private readonly List<object?> _buildOrder = new();
    /// <summary>The view matrix the colour pass binds (three's camera inverse when overridden).</summary>
    private Matrix4x4 _threeViewForItems;

    /// <summary>A batch's OpenGL resources (<see cref="Batch.Gpu"/>).</summary>
    private sealed class BatchGpu
    {
        public BatchGeometry? Geo;
        public uint ItemBuf, ItemTex; public int ItemBufFloats;
        public float[] ItemUploaded = Array.Empty<float>();
        public int UploadedBuild = -1;
    }
    private static BatchGpu GpuOf(Batch b) => (BatchGpu)(b.Gpu ??= new BatchGpu());

    // ── per render ──

    private void BeginBatching(WorldEnvironment env, SimObject root)
    {
        _autoBatch = env.AutoBatch && !AutoBatchPlanner.Disabled && env.Transparency.ThreeOrder;
        _batchRoot = root;
        Planner.BeginRender(_frame);
    }

    // ── colour pass (three.js order) ──

    /// <summary>Register one opaque colour-pass candidate (before culling); returns its batch, or null when it draws one by one.</summary>
    private Batch? RegisterColorCandidate(object? src, Mesh mesh, Material mat, in Matrix4x4 world, InstancedMeshComponent? imc, object? tag)
    {
        if (!_autoBatch || src == null || mat.IsTransparent || mat.TwoPassTransparent)
            return null;
        if (mesh.InstanceCount >= 0 || mesh.IsSkinned || mesh.Primitive != PrimitiveType.Triangles)
            return null;
        BatchedMeshShader? prog;
        if (imc != null)
        {
            if (imc.Count <= 0 || imc.ShadowCount != null)
                return null;   // [malleus-flora] separate shadow range: one by one
            prog = BatchedProgramFor(mat, instances: true);   // [integration] no frame-variant program built during the walk
            // per-instance attributes can't follow into a batch, except a BatchedMesh's batch id (its program reads it per item)
            if (prog != null && imc.HasInstanceAttributes && !(prog.BatchIds && imc.OnlyInstanceAttribute("engineBatchIdIn")))
                return null;
        }
        else
            prog = BatchedProgramFor(mat, instances: false);
        if (prog == null || prog.Instanced != (imc != null))
            return null;
        if ((AutoBatchPlanner.Kinds & (imc == null ? 1 : prog.BatchIds ? 4 : 2)) == 0)
            return null;
        // every custom attribute the program reads must be a per-vertex attribute of the mesh (a missing one would read the
        // generic value of its location, which differs between the one-by-one and the batched layout)
        if (prog.AttributeLayout is { } layout)
            foreach (var en in layout.Entries)
            if (mesh.GetAttribute(en.Name) is not { Divisor: 0 })
                return null;
        var key = new BatchKey(_batchRoot!, mat.DrawBatchKey ?? mat, imc != null ? BatchKind.Instances : BatchKind.Objects, mesh.Stride, mesh.HasColors,
                               Mirrored(world), null, 0f, 0);
        var b = Planner.Touch(key, _frame);
        b.Program = prog;
        b.Cands.Add(new BatchCand { Src = src, Mesh = mesh, Mat = mat, World = world, Imc = imc, Tag = tag });
        return b;
    }

    /// <summary>True when the entry draws from its batch this render (an unchanged member of a built batch).</summary>
    private bool DrawsBatched(in TransparentDraw t) => Planner.IsDrawnMember(t.AB, t.Src);

    /// <summary>Draw entries [<paramref name="k"/>, <paramref name="e"/>) of the sorted opaque list — all of batch
    /// <paramref name="b"/>, in draw order: runs of valid members from the batch (index ranges), the others one by one in
    /// between, so the order is exactly the list's.</summary>
    private void DrawColorSegment(Batch b, List<TransparentDraw> list, int k, int e, in FrameParams frame, ref MeshShader? bound, ref InstancedMeshShader? boundInst)
    {
        // (re)build first, in this segment's order, when the batch wants it and the budget allows
        if (Planner.WantsBuild(b) && Planner.BudgetAllows)
        {
            _buildOrder.Clear();
            for (int i = k; i < e; i++)
                _buildOrder.Add(list[i].Src);
            BuildBatch(b, _buildOrder);
        }
        int i0 = k;
        while (i0 < e)
        {
            if (!DrawsBatched(list[i0]))
            {
                RenderStats.Lane = "opaque.single";
                DrawEntry(list[i0], frame, ref bound, ref boundInst);
                i0++;
                continue;
            }
            int j = i0 + 1;
            while (j < e && DrawsBatched(list[j]))
                j++;
            RenderStats.Lane = "opaque.autobatch";
            DrawColorRun(b, list, i0, j, frame);
            bound = null;
            boundInst = null;
            i0 = j;
        }
    }

    /// <summary>One run of valid members as index ranges (merged when the program allows it) in one (multi-)draw.</summary>
    private void DrawColorRun(Batch b, List<TransparentDraw> list, int i0, int i1, in FrameParams frame)
    {
        var prog = (BatchedMeshShader)b.Program!;
        var mat = list[i0].Mat;
        bool merge = !AutoBatchPlanner.NoMerge && prog.MergeSafeFor(mat);
        int nr = 0;
        for (int i = i0; i < i1; i++)
            nr = AutoBatchPlanner.AppendRange(b, list[i].Src!, merge, nr, ref _rangeFirst, ref _rangeCount);
        Planner.WriteColorItems(b, _threeViewForItems);
        UploadItems(b);
        prog.Use();
        if (prog.FrameStamp != Planner.RenderStamp)
        {
            prog.SetFrame(frame);
            prog.FrameStamp = Planner.RenderStamp;
        }
        ApplyState(mat);
        FrontFaceFor(list[i0].World);
        prog.SetMaterial(mat);
        BindItems(b);
        GpuOf(b).Geo!.Draw(_rangeFirst, _rangeCount, nr);
    }

    // ── shadow pass ──

    /// <summary>Register the shadow pass's candidates (every caster, before light-frustum culling — depth is order- and
    /// cull-independent for the built-in depth program), build what wants building, and mark the casters drawn from batches.</summary>
    private void PrepareShadowBatches()
    {
        int nq = _queue.Count, nc = _instComps.Count;
        if (_queueShadowBatch.Length < nq)
        {
            _queueShadowBatch = new Batch?[Math.Max(nq, _queueShadowBatch.Length * 2)];
            _queueShadowDrawn = new bool[_queueShadowBatch.Length];
        }
        if (_compShadowBatch.Length < nc)
        {
            _compShadowBatch = new Batch?[Math.Max(nc, _compShadowBatch.Length * 2)];
            _compShadowDrawn = new bool[_compShadowBatch.Length];
        }
        var planner = Planner;
        int touched0 = planner.Touched.Count;
        for (int i = 0; i < nq; i++)
        {
            _queueShadowBatch[i] = null;
            _queueShadowDrawn[i] = false;
            var r = _queue[i];
            if (!r.mat.CastShadows)
                continue;
            _queueShadowBatch[i] = RegisterShadowCandidate(_queueComps[i], r.mesh, r.mat, r.world, null);
        }
        for (int i = 0; i < nc; i++)
        {
            _compShadowBatch[i] = null;
            _compShadowDrawn[i] = false;
            var (w, c) = _instComps[i];
            if (!c.Material.CastShadows)
                continue;
            _compShadowBatch[i] = RegisterShadowCandidate(c, c.Mesh, c.Material, w, c);
        }
        planner.Validate(touched0);
        for (int i = touched0; i < planner.Touched.Count; i++)
        {
            var b = planner.Touched[i];
            if (planner.WantsBuild(b) && planner.BudgetAllows)
                BuildBatch(b, null);
        }
        for (int i = 0; i < nq; i++)
            _queueShadowDrawn[i] = planner.IsDrawnMember(_queueShadowBatch[i], _queueComps[i]);
        for (int i = 0; i < nc; i++)
            _compShadowDrawn[i] = planner.IsDrawnMember(_compShadowBatch[i], _instComps[i].imc);
    }

    private Batch? RegisterShadowCandidate(object? src, Mesh mesh, Material mat, in Matrix4x4 world, InstancedMeshComponent? imc)
    {
        if (src == null || mesh.InstanceCount >= 0 || mesh.IsSkinned || mesh.Primitive != PrimitiveType.Triangles)
            return null;
        if (imc != null && (imc.Count <= 0 || imc.ShadowCount != null))
            return null;   // [malleus-flora]
        if ((AutoBatchPlanner.Kinds & 8) == 0)
            return null;
        if (ShadowShaderFor(mat, imc != null ? SurfaceVariant.Instanced : SurfaceVariant.Static) != null)
            return null;
        if (mat.CustomShader != null && mat.CustomShader is not MeshShader)
            return null;
        float cutoff = mat.EffectiveCutoff;
        object? cutTex = cutoff > 0f ? mat.DiffuseTexture : null;
        // one shadow batch per material (bounded rebuilds when a caster changes)
        var key = new BatchKey(_batchRoot!, mat.DrawBatchKey ?? mat, BatchKind.Shadow, cutoff > 0f ? 1 : 0, false, Mirrored(world), cutTex, cutoff, mat.ShadowFaces);
        var b = Planner.Touch(key, _frame);
        b.Cands.Add(new BatchCand { Src = src, Mesh = mesh, Mat = mat, World = world, Imc = imc });
        return b;
    }

    /// <summary>Draw this pass's shadow batches (light view-projection <paramref name="lvp"/>): the valid members as index
    /// ranges (merged when contiguous, except for cutouts, which sample their texture).</summary>
    private void DrawShadowBatches(in Matrix4x4 lvp)
    {
        bool any = false;
        var planner = Planner;
        foreach (var b in planner.Touched)
        {
            if (b.Key.Kind != BatchKind.Shadow || !b.Built || b.ValidCount == 0)
                continue;
            int nr = planner.ShadowRanges(b, ref _rangeFirst, ref _rangeCount);
            if (nr == 0)
                continue;
            if (!any)
            {
                any = true;
                _batchedDepth ??= new BatchedDepthShader();
                _batchedDepth.Use();
                _batchedDepth.SetFrame(lvp);
            }
            planner.WriteShadowItems(b);
            UploadItems(b);
            var mat = b.Cands[0].Mat;
            ShadowCull(mat);
            FrontFaceFor(b.Cands[0].World);
            _batchedDepth!.SetMaterial(mat);
            BindItems(b);
            GpuOf(b).Geo!.Draw(_rangeFirst, _rangeCount, nr);
        }
    }

    // ── OpenGL resources ──

    /// <summary>Build <paramref name="b"/> (<see cref="AutoBatchPlanner.TryBuild"/>) and upload its geometry.</summary>
    private void BuildBatch(Batch b, List<object?>? order)
    {
        if (!Planner.TryBuild(b, order, out var data))
            return;
        try
        {
            var gpu = GpuOf(b);
            gpu.Geo ??= new BatchGeometry();
            gpu.Geo.Upload(data);
            RenderStats.Upload((long)data.VertexCount * (data.Stride + 1) * 4 + (long)data.IndexCount * 4);
        }
        finally { data.Release(); }
    }

    private unsafe void UploadItems(Batch b)
    {
        var gpu = GpuOf(b);
        int floats = b.Items * b.ItemFloats;
        if (gpu.ItemUploaded.Length < floats)
            gpu.ItemUploaded = new float[b.ItemData.Length];
        var cur = b.ItemData.AsSpan(0, floats);
        var prev = gpu.ItemUploaded.AsSpan(0, floats);
        if (gpu.ItemBuf != 0 && gpu.UploadedBuild == b.BuildId && gpu.ItemBufFloats >= floats && cur.SequenceEqual(prev))
            return;
        if (gpu.ItemBuf == 0)
        {
            gpu.ItemBuf = _gl.GenBuffer();
            gpu.ItemTex = _gl.GenTexture();
        }
        _gl.BindBuffer(BufferTargetARB.TextureBuffer, gpu.ItemBuf);
        fixed (float* p = b.ItemData)
        {
            if (gpu.ItemBufFloats < floats || gpu.ItemBufFloats > floats * 2 + 4096)
            {
                _gl.BufferData(BufferTargetARB.TextureBuffer, (nuint)(Math.Max(floats, 4) * sizeof(float)), p, BufferUsageARB.DynamicDraw);
                gpu.ItemBufFloats = Math.Max(floats, 4);
                _gl.BindTexture(TextureTarget.TextureBuffer, gpu.ItemTex);
                _gl.TexBuffer(TextureTarget.TextureBuffer, SizedInternalFormat.Rgba32f, gpu.ItemBuf);
                _gl.BindTexture(TextureTarget.TextureBuffer, 0);
            }
            else
                _gl.BufferSubData(BufferTargetARB.TextureBuffer, 0, (nuint)(floats * sizeof(float)), p);
        }
        _gl.BindBuffer(BufferTargetARB.TextureBuffer, 0);
        RenderStats.Upload(floats * 4L);
        cur.CopyTo(prev);
        gpu.UploadedBuild = b.BuildId;
    }

    private void BindItems(Batch b)
    {
        _gl.ActiveTexture(TextureUnit.Texture0 + BatchedMeshShader.ItemUnit);
        _gl.BindTexture(TextureTarget.TextureBuffer, GpuOf(b).ItemTex);
        _gl.ActiveTexture(TextureUnit.Texture0);
    }

    /// <summary>Release a batch's OpenGL resources (the planner calls it when a batch is evicted or fails to build).</summary>
    private void FreeBatchGpu(Batch b)
    {
        if (b.Gpu is not BatchGpu gpu)
            return;
        gpu.Geo?.Dispose();
        if (gpu.ItemBuf != 0)
        {
            _gl.DeleteBuffer(gpu.ItemBuf);
            _gl.DeleteTexture(gpu.ItemTex);
        }
        b.Gpu = null;
    }

    private void DisposeBatches()
    {
        _planner?.Clear();
        _batchedDepth?.Dispose();
    }

    /// <summary>[stats] Batches touched this render, how many are built, candidates, and candidates drawn batched.</summary>
    internal (int batches, int built, int cands, int valid) BatchCensus() => Planner.Census();

    /// <summary>One batch's GPU geometry: the merged vertices (the members' own interleaved layout, or position [+ uv] for
    /// depth), a per-vertex item index at <see cref="BatchedMeshShader.ItemLocation"/>, custom attribute streams, 32-bit indices.</summary>
    private sealed unsafe class BatchGeometry : IDisposable
    {
        private readonly GfxContext _gl = Gfx.Ctx;
        private uint _vao, _vbo, _itemVbo, _ibo;
        private uint[] _extraVbos = Array.Empty<uint>();
        private int _extraLocMask;
        private int _vboFloats, _itemFloats, _iboCount;
        private static nint[] _offs = new nint[64];
        public int IndexCount
        {
            get; private set;
        }

        public void Upload(in BatchMeshData d)
        {
            float[] vtx = d.Vertices, item = d.ItemIndex;
            uint[] idx = d.Indices;
            int vertexCount = d.VertexCount, stride = d.Stride, indexCount = d.IndexCount;
            var layout = d.Layout;
            bool colors = d.Colors;
            var extra = d.Extra;
            if (_vao == 0)
            {
                _vao = _gl.GenVertexArray();
                _vbo = _gl.GenBuffer();
                _itemVbo = _gl.GenBuffer();
                _ibo = _gl.GenBuffer();
            }
            Mesh.EnsureColorDefault(_gl);
            _gl.BindVertexArray(_vao);
            _gl.BindBuffer(BufferTargetARB.ArrayBuffer, _vbo);
            fixed (float* p = vtx)
                _gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(vertexCount * stride * sizeof(float)), p, BufferUsageARB.StaticDraw);
            uint sb = (uint)(stride * sizeof(float));
            _gl.EnableVertexAttribArray(0);
            _gl.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, sb, (void*)0);
            if (layout == BatchVertexLayout.Mesh)
            {
                _gl.EnableVertexAttribArray(1);
                _gl.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, sb, (void*)(3 * sizeof(float)));
                _gl.EnableVertexAttribArray(2);
                _gl.VertexAttribPointer(2, 2, VertexAttribPointerType.Float, false, sb, (void*)(6 * sizeof(float)));
                if (colors)
                {
                    _gl.EnableVertexAttribArray(Mesh.ColorAttribLocation);
                    _gl.VertexAttribPointer(Mesh.ColorAttribLocation, 4, VertexAttribPointerType.Float, false, sb, (void*)((stride - Mesh.ColorFloats) * sizeof(float)));
                }
                else
                    _gl.DisableVertexAttribArray(Mesh.ColorAttribLocation);
            }
            else if (layout == BatchVertexLayout.DepthUv)
            {
                _gl.EnableVertexAttribArray(2);
                _gl.VertexAttribPointer(2, 2, VertexAttribPointerType.Float, false, sb, (void*)(3 * sizeof(float)));
            }
            _gl.BindBuffer(BufferTargetARB.ArrayBuffer, _itemVbo);
            fixed (float* p = item)
                _gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(vertexCount * sizeof(float)), p, BufferUsageARB.StaticDraw);
            _gl.EnableVertexAttribArray(BatchedMeshShader.ItemLocation);
            _gl.VertexAttribPointer(BatchedMeshShader.ItemLocation, 1, VertexAttribPointerType.Float, false, sizeof(float), (void*)0);
            // custom per-vertex attributes at the program's locations
            int mask = 0;
            if (extra != null)
            {
                if (_extraVbos.Length < extra.Length)
                {
                    var grown = new uint[extra.Length];
                    Array.Copy(_extraVbos, grown, _extraVbos.Length);
                    for (int i = _extraVbos.Length; i < grown.Length; i++)
                        grown[i] = _gl.GenBuffer();
                    _extraVbos = grown;
                }
                for (int i = 0; i < extra.Length; i++)
                {
                    var (loc, size, data) = extra[i];
                    _gl.BindBuffer(BufferTargetARB.ArrayBuffer, _extraVbos[i]);
                    fixed (float* p = data)
                        _gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(vertexCount * size * sizeof(float)), p, BufferUsageARB.StaticDraw);
                    _gl.EnableVertexAttribArray((uint)loc);
                    _gl.VertexAttribPointer((uint)loc, size, VertexAttribPointerType.Float, false, (uint)(size * sizeof(float)), (void*)0);
                    _gl.VertexAttribDivisor((uint)loc, 0);
                    mask |= 1 << loc;
                }
            }
            for (int l = 0; l < 16; l++)
            if ((_extraLocMask & (1 << l)) != 0 && (mask & (1 << l)) == 0)
                _gl.DisableVertexAttribArray((uint)l);
            _extraLocMask = mask;
            _gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, _ibo);
            fixed (uint* p = idx)
                _gl.BufferData(BufferTargetARB.ElementArrayBuffer, (nuint)(indexCount * sizeof(uint)), p, BufferUsageARB.StaticDraw);
            _gl.BindVertexArray(0);
            _gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
            IndexCount = indexCount;
            _vboFloats = vertexCount * stride;
            _itemFloats = vertexCount;
            _iboCount = indexCount;
        }

        /// <summary>Draw <paramref name="n"/> index ranges (one draw call for one range, a multi-draw otherwise).</summary>
        public void Draw(int[] first, int[] count, int n)
        {
            if (n <= 0)
                return;
            _gl.BindVertexArray(_vao);
            RenderStats.Vao();
            int total = 0;
            long dt0 = RenderStats.DrawT0();
            if (n == 1)
            {
                _gl.DrawElements(PrimitiveType.Triangles, (uint)count[0], DrawElementsType.UnsignedInt, (void*)((long)first[0] * sizeof(uint)));
                total = count[0];
                RenderStats.Section("batchDraws1", 1);
            }
            else
            {
                if (_offs.Length < n)
                    _offs = new nint[Math.Max(n, _offs.Length * 2)];
                for (int i = 0; i < n; i++)
                {
                    _offs[i] = (nint)((long)first[i] * sizeof(uint));
                    total += count[i];
                }
                fixed (nint* po = _offs)
                fixed (int* pc = count)
                    _gl.MultiDrawElements(PrimitiveType.Triangles, (uint*)pc, DrawElementsType.UnsignedInt, (void**)po, (uint)n);
                RenderStats.SubDraws += n;
                RenderStats.Section("subDraws", n);
            }
            RenderStats.DrawT1(dt0);
            GLStats.IncDrawCalls(total);
            _gl.BindVertexArray(0);
        }

        public void Dispose()
        {
            if (_vao == 0)
                return;
            _gl.DeleteVertexArray(_vao);
            _gl.DeleteBuffer(_vbo);
            _gl.DeleteBuffer(_itemVbo);
            _gl.DeleteBuffer(_ibo);
            foreach (var v in _extraVbos)
                _gl.DeleteBuffer(v);
            _extraVbos = Array.Empty<uint>();
            _vao = 0;
        }
    }
}
