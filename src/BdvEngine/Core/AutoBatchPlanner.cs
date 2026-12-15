using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BdvEngine;

/// <summary>
/// [batching] Automatic batching (<see cref="WorldEnvironment.AutoBatch"/>), the backend-neutral half: which draws group
/// into which batch, which candidates are unchanged members of a built batch, when a batch is (re)built, what its merged
/// geometry (<see cref="BatchMeshData"/>) and per-item data (<see cref="Batch.ItemData"/>) contain, and which index ranges a
/// run of members draws. Nothing here talks to a graphics API: a backend uploads the geometry and the item data and issues
/// the ranges. The OpenGL backend is <c>MeshRenderer.Batching.cs</c> (vertex array + buffer texture + (multi-)draws).
///
/// <para><b>What merges.</b> In the three.js-ordered opaque pass, draws that share a program and material state
/// (<see cref="Material.DrawBatchKey"/>), the object kind (plain objects / instances of InstancedMeshComponents / BatchedMesh
/// instances) and the vertex format; in the shadow pass, the casters of one material drawn by the built-in depth program
/// (same cull mode, cutout texture and front face). Objects whose program has no batched variant, skinned meshes,
/// per-instance custom attributes, InstancedBufferGeometry, mirrored and receive-shadow-override objects, and everything
/// transparent draw one by one as before.</para>
///
/// <para><b>How.</b> A batch's members are copied once into one vertex buffer — one copy per object, per instance for
/// instanced members — each vertex tagged with its item index; the index buffer lists the members in the order the colour
/// pass drew them when the batch was built. Per render, only the item data (each item's matrices: exactly the values the
/// one-by-one program would bind as uniforms / instance attributes) is rewritten, and the visible, unchanged members are drawn
/// as index ranges of that buffer in the current draw order: consecutive members merge into one range when the program reads
/// no screen-space derivatives (<see cref="IBatchProgram.MergeSafeFor"/>), else each member is its own range (sub-draw).
/// A member that changed (geometry data, draw range, instance count) or a new candidate draws one by one, at its place in
/// the order, until the candidate set has been stable for <see cref="StableFrames"/> renders; then the batch is rebuilt — at
/// most <see cref="BuildBudget"/> vertices of rebuilds per render.</para>
/// </summary>
internal sealed class AutoBatchPlanner
{
    /// <summary>Renders a batch's candidate set must stay unchanged before it is (re)built.</summary>
    internal static int StableFrames = 3;
    /// <summary>Fewest candidates a batch is built for.</summary>
    internal static int MinItems = 2;
    /// <summary>Most vertices one batch copies (bigger candidate sets draw one by one).</summary>
    internal static int MaxVertices = 4_000_000;
    /// <summary>Vertices of batch (re)builds per render (at least one build always runs): spreads a scene's first builds and
    /// later churn over several frames instead of one long frame.</summary>
    internal static int BuildBudget = 600_000;
    /// <summary><c>BDV_AUTOBATCH=0</c>: never batch (A/B against the one-by-one path).</summary>
    internal static readonly bool Disabled = Environment.GetEnvironmentVariable("BDV_AUTOBATCH") == "0";
    /// <summary><c>BDV_BATCH_DEBUG=1</c>: log every batch (re)build.</summary>
    internal static readonly bool Debug = Environment.GetEnvironmentVariable("BDV_BATCH_DEBUG") == "1";
    /// <summary><c>BDV_BATCH_NOMERGE=1</c> (debugging): every member is its own sub-draw, even for merge-safe programs.</summary>
    internal static readonly bool NoMerge = Environment.GetEnvironmentVariable("BDV_BATCH_NOMERGE") == "1";
    /// <summary><c>BDV_AUTOBATCH_KINDS</c> (debugging / bisecting): bit 1 objects, 2 InstancedMesh instances, 4 BatchedMesh
    /// instances, 8 shadow casters. Default all.</summary>
    internal static readonly int Kinds = int.TryParse(Environment.GetEnvironmentVariable("BDV_AUTOBATCH_KINDS"), out var k) ? k : 15;
    /// <summary>[stats] Batch builds so far (all renderers) and the vertices they copied.</summary>
    internal static long Builds, BuildVertices;

    private static int s_renderStamp;
    /// <summary>This render's stamp (unique across planners): members drawn from a batch this render carry it.</summary>
    public int RenderStamp
    {
        get; private set;
    }
    /// <summary>The batches that got candidates this render, in first-touch order.</summary>
    public readonly List<Batch> Touched = new();
    private readonly Dictionary<BatchKey, Batch> _batches = new();
    private readonly List<Batch> _dead = new();
    private long _buildVerts;
    private readonly Action<Batch> _freeGpu;

    /// <param name="freeGpu">Releases a batch's backend resources (<see cref="Batch.Gpu"/>) — when it is evicted, fails to
    /// build or the planner is cleared.</param>
    public AutoBatchPlanner(Action<Batch> freeGpu) => _freeGpu = freeGpu;

    // ── per render ──

    /// <summary>Start a render (<paramref name="frame"/>: the renderer's frame counter): new stamp, empty touched list, build
    /// budget reset; every 256 frames, batches unused for 600 frames release their resources.</summary>
    public void BeginRender(int frame)
    {
        RenderStamp = ++s_renderStamp;
        _buildVerts = 0;
        Touched.Clear();
        if ((frame & 255) == 0 && _batches.Count > 0)
        {
            _dead.Clear();
            foreach (var b in _batches.Values)
            if (frame - b.LastUsed > 600)
                _dead.Add(b);
            foreach (var b in _dead)
            {
                Unbuild(b);
                _batches.Remove(b.Key);
            }
        }
    }

    /// <summary>The batch of <paramref name="key"/>, its candidate list cleared on its first touch this render.</summary>
    public Batch Touch(in BatchKey key, int frame)
    {
        if (!_batches.TryGetValue(key, out var b))
        {
            b = new Batch { Key = key };
            _batches[key] = b;
        }
        if (b.CandStamp != RenderStamp)
        {
            b.CandStamp = RenderStamp;
            b.Cands.Clear();
            Touched.Add(b);
        }
        b.LastUsed = frame;
        return b;
    }

    /// <summary>After every candidate of the batches touched since <paramref name="from"/> was registered: the candidate-set
    /// signatures (a change restarts the stability count) and which candidates are unchanged members of the built batch.</summary>
    public void Validate(int from)
    {
        for (int bi = from; bi < Touched.Count; bi++)
        {
            var b = Touched[bi];
            var cands = CollectionsMarshal.AsSpan(b.Cands);
            if (b.CandMember.Length < cands.Length)
                b.CandMember = new int[Math.Max(cands.Length, b.CandMember.Length * 2)];
            long h = (long)b.Key.Kind * 1_000_003L;
            int valid = 0;
            bool attrs = b.Key.Kind != BatchKind.Shadow;
            for (int ci = 0; ci < cands.Length; ci++)
            {
                ref readonly var c = ref cands[ci];
                var (first, count) = c.Mesh.DrawnRange;
                int copies = c.Imc?.Count ?? 1;
                long asig = attrs && c.Mesh.CustomAttributes.Count > 0 ? AttrSig(c.Mesh) : 0;
                h = Mix(h, RuntimeHelpers.GetHashCode(c.Src));
                h = Mix(h, RuntimeHelpers.GetHashCode(c.Mesh));
                h = Mix(h, c.Mesh.DataVersion);
                h = Mix(h, ((long)first << 32) ^ (uint)count);
                h = Mix(Mix(h, copies), asig);
                int m = -1;
                if (b.Built && b.MemberOf.TryGetValue(c.Src, out int mm))
                {
                    ref readonly var sn = ref b.Snap[mm];
                    if (ReferenceEquals(sn.Mesh, c.Mesh) && sn.DataVersion == c.Mesh.DataVersion && sn.First == first && sn.Count == count
                        && sn.Copies == copies && sn.AttrSig == asig)
                        m = mm;
                }
                b.CandMember[ci] = m;
                if (m >= 0)
                {
                    b.MemberValid[m] = RenderStamp;
                    valid++;
                }
            }
            b.ValidCount = valid;
            if (h != b.Sig || cands.Length != b.SigCount)
            {
                b.Sig = h;
                b.SigCount = cands.Length;
                b.StableSince = RenderStamp;
            }
        }
    }

    /// <summary>A batch with candidates outside its built member set is rebuilt once the set is stable (and has a program,
    /// for colour batches).</summary>
    public bool WantsBuild(Batch b)
        => b.Dirty && b.Cands.Count >= MinItems && b.FailedSig != b.Sig && RenderStamp - b.StableSince >= StableFrames
           && (b.Key.Kind == BatchKind.Shadow || b.Program != null);

    /// <summary>The render's build budget allows another build (the first build of a render always runs).</summary>
    public bool BudgetAllows => _buildVerts == 0 || _buildVerts < BuildBudget;

    /// <summary>True when <paramref name="src"/> draws from <paramref name="b"/> this render (an unchanged member of a built batch).</summary>
    public bool IsDrawnMember(Batch? b, object? src)
        => b != null && b.Built && src != null && b.MemberOf.TryGetValue(src, out int m) && b.MemberValid[m] == RenderStamp;

    private static long AttrSig(Mesh mesh)
    {
        long h = 0;
        var list = mesh.CustomAttributes;
        for (int i = 0; i < list.Count; i++)
        {
            var a = list[i];
            h = Mix(Mix(h, RuntimeHelpers.GetHashCode(a)), ((long)a.Version << 32) ^ (uint)(a.Buffer?.Version ?? 0));
        }
        return h;
    }

    private static long Mix(long h, long v)
    {
        unchecked
        {
            h ^= v + (long)0x9E3779B97F4A7C15UL + (h << 6) + (h >> 2);
            return h * 0x100000001B3L;
        }
    }

    // ── draw ranges ──

    /// <summary>Append member <paramref name="src"/>'s index range to the <paramref name="nr"/> ranges so far, merged into the
    /// last one when <paramref name="merge"/> and contiguous; returns the new range count.</summary>
    public static int AppendRange(Batch b, object src, bool merge, int nr, ref int[] first, ref int[] count)
    {
        int m = b.MemberOf[src];
        return AppendMemberRange(b, m, merge, nr, ref first, ref count);
    }

    private static int AppendMemberRange(Batch b, int m, bool merge, int nr, ref int[] first, ref int[] count)
    {
        int f = b.MemberIdx[m], c = b.MemberIdxCount[m];
        if (nr > 0 && merge && first[nr - 1] + count[nr - 1] == f)
        {
            count[nr - 1] += c;
            return nr;
        }
        if (nr == first.Length)
        {
            Array.Resize(ref first, Math.Max(4, nr * 2));
            Array.Resize(ref count, first.Length);
        }
        first[nr] = f;
        count[nr] = c;
        return nr + 1;
    }

    /// <summary>A shadow batch's members drawn this render, in buffer order (depth is order-independent), as index ranges —
    /// merged when contiguous unless the batch is a cutout (each member samples its texture over its own draw boundary).</summary>
    public int ShadowRanges(Batch b, ref int[] first, ref int[] count)
    {
        bool merge = b.Key.Cutoff <= 0f && !NoMerge;
        int nr = 0;
        for (int m = 0; m < b.Members; m++)
            if (b.MemberValid[m] == RenderStamp)
                nr = AppendMemberRange(b, m, merge, nr, ref first, ref count);
        return nr;
    }

    // ── per-item data ──

    /// <summary>The colour batch's item data for this render (written once per render, however many runs draw it): per
    /// BatchedMesh instance the batching matrix, batch id and RGBA colour; per InstancedMesh instance the instance matrix
    /// and colour; per object what <see cref="IBatchProgram.WriteObject"/> writes (model, model-view, normal matrices).</summary>
    public void WriteColorItems(Batch b, in Matrix4x4 view)
    {
        if (b.ItemsStamp == RenderStamp)
            return;
        b.ItemsStamp = RenderStamp;
        int F = b.ItemFloats;
        var data = b.ItemData;
        var prog = b.Program!;
        var cands = CollectionsMarshal.AsSpan(b.Cands);
        for (int ci = 0; ci < cands.Length; ci++)
        {
            int mm = b.CandMember[ci];
            if (mm < 0)
                continue;
            ref readonly var c = ref cands[ci];
            int item = b.MemberItem[mm];
            if (c.Imc is { } bimc && prog.BatchIds)
            {
                // BatchedMesh instance: batching matrix, batch id, RGBA colour (white without colours)
                var st = bimc.Staging;
                var col = bimc.ColorData;
                int cs = bimc.ColorStride;
                var ids = bimc.FindInstanceAttribute("engineBatchIdIn")?.Data;
                for (int i = 0, n = bimc.Count; i < n; i++)
                {
                    var d = data.AsSpan((item + i) * F, F);
                    st.AsSpan(i * Mesh.FloatsPerInstance, 16).CopyTo(d);
                    d[16] = ids != null && i < ids.Length ? ids[i] : 0f;
                    d[17] = 0;
                    d[18] = 0;
                    d[19] = 0;
                    if (col != null && (i + 1) * cs <= col.Length)
                    {
                        d[20] = col[i * cs];
                        d[21] = col[i * cs + 1];
                        d[22] = col[i * cs + 2];
                        d[23] = cs >= 4 ? col[i * cs + 3] : 1f;
                    }
                    else
                    {
                        d[20] = 1f;
                        d[21] = 1f;
                        d[22] = 1f;
                        d[23] = 1f;
                    }
                }
            }
            else if (c.Imc is { } imc)
            {
                // InstancedMesh instance: instance matrix (the uploaded world matrix) and colour (white without colours)
                var st = imc.Staging;
                var col = imc.ColorData;
                int cs = imc.ColorStride;
                for (int i = 0, n = imc.Count; i < n; i++)
                {
                    var d = data.AsSpan((item + i) * F, F);
                    st.AsSpan(i * Mesh.FloatsPerInstance, 16).CopyTo(d);
                    if (col != null && (i + 1) * cs <= col.Length)
                    {
                        d[16] = col[i * cs];
                        d[17] = col[i * cs + 1];
                        d[18] = col[i * cs + 2];
                    }
                    else
                    {
                        d[16] = 1f;
                        d[17] = 1f;
                        d[18] = 1f;
                    }
                    d[19] = 1f;
                }
            }
            else
                prog.WriteObject(data.AsSpan(item * F, F), c.World, view, c.Tag);
        }
    }

    /// <summary>The shadow batch's item data: one world matrix per item (16 floats).</summary>
    public void WriteShadowItems(Batch b)
    {
        var data = b.ItemData;
        var cands = CollectionsMarshal.AsSpan(b.Cands);
        for (int ci = 0; ci < cands.Length; ci++)
        {
            int mm = b.CandMember[ci];
            if (mm < 0)
                continue;
            ref readonly var c = ref cands[ci];
            int item = b.MemberItem[mm];
            if (c.Imc is { } imc)
            {
                var st = imc.Staging;
                for (int i = 0, n = imc.Count; i < n; i++)
                    st.AsSpan(i * Mesh.FloatsPerInstance, 16).CopyTo(data.AsSpan((item + i) * 16, 16));
            }
            else
                MemoryMarshal.Write(MemoryMarshal.AsBytes(data.AsSpan(item * 16, 16)), in c.World);
        }
    }

    // ── building ──

    private int[] _buildOrder = Array.Empty<int>();
    private readonly Dictionary<object, int> _candIndexScratch = new(ReferenceEqualityComparer.Instance);

    /// <summary>(Re)build a batch from its current candidates: membership, member snapshots, index ranges, item slots, and
    /// the merged geometry in <paramref name="data"/> (pooled arrays: the backend uploads them, then calls
    /// <see cref="BatchMeshData.Release"/>). <paramref name="order"/>: the colour pass's drawn order of the batch's sources,
    /// used as the buffer order (null: candidate order); candidates not drawn now follow. False (nothing to upload, the
    /// batch's resources released) when it is too big or its custom attributes disagree in size; the same candidate set is
    /// not tried again.</summary>
    public bool TryBuild(Batch b, List<object?>? order, out BatchMeshData data)
    {
        data = default;
        var cands = b.Cands;
        int n = cands.Count;
        if (_buildOrder.Length < n)
            _buildOrder = new int[Math.Max(n, _buildOrder.Length * 2)];
        var seen = _candIndexScratch;
        seen.Clear();
        int mcount = 0;
        if (order != null)
        {
            for (int i = 0; i < n; i++)
                seen[cands[i].Src] = i;
            foreach (var s in order)
                if (s != null && seen.TryGetValue(s, out int ci) && ci >= 0)
                {
                    _buildOrder[mcount++] = ci;
                    seen[s] = -1;
                }
            for (int i = 0; i < n; i++)
            if (seen[cands[i].Src] >= 0)
            {
                _buildOrder[mcount++] = i;
                seen[cands[i].Src] = -1;
            }
        }
        else
            for (int i = 0; i < n; i++)
            if (seen.TryAdd(cands[i].Src, -1))
                _buildOrder[mcount++] = i;

        bool shadow = b.Key.Kind == BatchKind.Shadow;
        bool cutout = shadow && b.Key.Stride == 1;
        int dstStride = shadow ? (cutout ? 5 : 3) : b.Key.Stride;
        long verts = 0, idx = 0;
        int items = 0;
        for (int mi = 0; mi < mcount; mi++)
        {
            var c = cands[_buildOrder[mi]];
            int copies = c.Imc?.Count ?? 1;
            var (_, cnt) = c.Mesh.DrawnRange;
            verts += (long)(c.Mesh.Indexed ? c.Mesh.VertexCount : cnt) * copies;
            idx += (long)cnt * copies;
            items += copies;
        }
        _buildVerts += Math.Max(1, verts);
        if (verts > MaxVertices || verts == 0)
        {
            b.FailedSig = b.Sig;
            Unbuild(b);
            return false;
        }
        // custom attributes must have one item size across the members (the batch holds one stream per attribute)
        var layout = shadow ? null : b.Program!.Attributes;
        if (layout != null)
            foreach (var en in layout.Entries)
            {
                int size0 = cands[_buildOrder[0]].Mesh.GetAttribute(en.Name)?.ItemSize ?? -1;
                for (int mi = 1; mi < mcount; mi++)
                    if (cands[_buildOrder[mi]].Mesh.GetAttribute(en.Name)?.ItemSize != size0)
                    {
                        b.FailedSig = b.Sig;
                        Unbuild(b);
                        return false;
                    }
                // [malleus-perf2] a member whose attribute stream went to the GPU only (ReleaseCpuAfterUpload) can't be merged
                for (int mi = 0; mi < mcount; mi++)
                    if (cands[_buildOrder[mi]].Mesh.GetAttribute(en.Name) is { CpuReleased: true })
                    {
                        b.FailedSig = b.Sig;
                        Unbuild(b);
                        return false;
                    }
            }

        if (b.MemberItem.Length < mcount)
        {
            int cap = Math.Max(mcount, 4);
            b.MemberItem = new int[cap];
            b.MemberIdx = new int[cap];
            b.MemberIdxCount = new int[cap];
            b.MemberValid = new int[cap];
            b.Snap = new MemberSnap[cap];
        }
        b.MemberOf.Clear();
        b.Layout = layout;
        var vtx = ArrayPool<float>.Shared.Rent((int)verts * dstStride);
        var itemOf = ArrayPool<float>.Shared.Rent((int)verts);
        var ind = ArrayPool<uint>.Shared.Rent((int)idx);
        var extra = layout == null ? null : new (int loc, int size, float[] data)[layout.Entries.Length];
        if (extra != null)
            for (int a = 0; a < extra.Length; a++)
            {
                int size = cands[_buildOrder[0]].Mesh.GetAttribute(layout!.Entries[a].Name)!.ItemSize;
                extra[a] = (layout.Entries[a].Location, size, ArrayPool<float>.Shared.Rent((int)verts * size));
            }
        int vbase = 0, ibase = 0, item = 0;
        for (int mi = 0; mi < mcount; mi++)
        {
            var c = cands[_buildOrder[mi]];
            var mesh = c.Mesh;
            var src = mesh.VertexArray;
            int ms = mesh.Stride;
            int copies = c.Imc?.Count ?? 1;
            var (first, cnt) = mesh.DrawnRange;
            bool indexed = mesh.Indexed;
            int v0 = indexed ? 0 : first, vn = indexed ? mesh.VertexCount : cnt;
            b.MemberOf[c.Src] = mi;
            b.Snap[mi] = new MemberSnap
            {
                Src = c.Src,
                Mesh = mesh,
                DataVersion = mesh.DataVersion,
                First = first,
                Count = cnt,
                Copies = copies,
                AttrSig = !shadow && mesh.CustomAttributes.Count > 0 ? AttrSig(mesh) : 0
            };
            b.MemberItem[mi] = item;
            b.MemberIdx[mi] = ibase;
            b.MemberIdxCount[mi] = cnt * copies;
            b.MemberValid[mi] = -1;
            for (int copy = 0; copy < copies; copy++, item++)
            {
                if (!shadow)
                    Array.Copy(src, v0 * ms, vtx, vbase * dstStride, vn * ms);
                else
                    for (int v = 0; v < vn; v++)
                    {
                        int s = (v0 + v) * ms, d = (vbase + v) * dstStride;
                        vtx[d] = src[s];
                        vtx[d + 1] = src[s + 1];
                        vtx[d + 2] = src[s + 2];
                        if (cutout)
                        {
                            vtx[d + 3] = src[s + 6];
                            vtx[d + 4] = src[s + 7];
                        }
                    }
                itemOf.AsSpan(vbase, vn).Fill(item);
                if (extra != null)
                    for (int a = 0; a < extra.Length; a++)
                    {
                        var attr = mesh.GetAttribute(layout!.Entries[a].Name)!;
                        int size = extra[a].size, astride = attr.Buffer?.Stride ?? attr.ItemSize, aoff = attr.Offset, isz = Math.Min(size, attr.ItemSize);
                        var asrc = attr.Data;
                        var adst = extra[a].data;
                        for (int v = 0; v < vn; v++)
                        {
                            int so = (v0 + v) * astride + aoff, d = (vbase + v) * size;
                            for (int q = 0; q < size; q++)
                                adst[d + q] = q < isz && so + q < asrc.Length ? asrc[so + q] : 0f;
                        }
                    }
                if (indexed)
                for (int i = 0; i < cnt; i++)
                    ind[ibase + i] = (uint)vbase + mesh.IndexAt(first + i);
                else
                for (int i = 0; i < cnt; i++)
                    ind[ibase + i] = (uint)(vbase + i);
                vbase += vn;
                ibase += cnt;
            }
        }
        data = new BatchMeshData
        {
            Vertices = vtx,
            VertexCount = vbase,
            Stride = dstStride,
            Layout = shadow ? (cutout ? BatchVertexLayout.DepthUv : BatchVertexLayout.Depth) : BatchVertexLayout.Mesh,
            Colors = !shadow && b.Key.Colors,
            ItemIndex = itemOf,
            Indices = ind,
            IndexCount = ibase,
            Extra = extra,
        };
        b.Built = true;
        b.BuildId++;
        b.Members = mcount;
        b.Items = items;
        b.ItemFloats = shadow ? 16 : b.Program!.ItemFloats;
        int floats = items * b.ItemFloats;
        if (b.ItemData.Length < floats)
            b.ItemData = new float[floats];
        b.ItemsStamp = -1;
        // every candidate is now an unchanged member
        for (int ci = 0; ci < n; ci++)
        {
            int m = b.MemberOf[cands[ci].Src];
            b.CandMember[ci] = m;
            b.MemberValid[m] = RenderStamp;
        }
        b.ValidCount = n;
        Builds++;
        BuildVertices += verts;
        if (Debug)
            Console.WriteLine($"[batch] build #{Builds} r{RenderStamp} {b.Key.Kind} mat={cands[0].Mat.Name} members={mcount} items={items} verts={verts} (stable since r{b.StableSince})");
        return true;
    }

    /// <summary>Forget a batch's build (and release its backend resources).</summary>
    private void Unbuild(Batch b)
    {
        b.Built = false;
        b.Members = 0;
        b.MemberOf.Clear();
        _freeGpu(b);
    }

    /// <summary>Release every batch.</summary>
    public void Clear()
    {
        foreach (var b in _batches.Values)
            Unbuild(b);
        _batches.Clear();
        Touched.Clear();
    }

    /// <summary>[stats] Batches touched this render, how many are built, candidates, and candidates drawn batched.</summary>
    public (int batches, int built, int cands, int valid) Census()
    {
        int n = 0, built = 0, c = 0, v = 0;
        foreach (var b in Touched)
        {
            n++;
            if (b.Built)
                built++;
            c += b.Cands.Count;
            v += b.ValidCount;
        }
        return (n, built, c, v);
    }
}

internal enum BatchKind
{
    Objects, Instances, Shadow
}

/// <summary>What must be equal for draws to share a batch: the render root, the material's state key, the kind, the vertex
/// format (shadow: 1 = cutout), vertex colours, the front face, and for shadows the cutout texture / cutoff / cull faces.</summary>
internal readonly record struct BatchKey(object Root, object? MatKey, BatchKind Kind, int Stride, bool Colors, bool FrontCW,
                                         object? Cutout, float Cutoff, int Faces);

/// <summary>One draw offered to a batch this render.</summary>
internal struct BatchCand
{
    public object Src;                    // the drawing component (MeshComponent / InstancedMeshComponent): member identity
    public Mesh Mesh;
    public Material Mat;
    public Matrix4x4 World;
    public InstancedMeshComponent? Imc;
    public object? Tag;
}

/// <summary>What a member was built from; a candidate still matching it is drawn from the batch.</summary>
internal struct MemberSnap
{
    public object Src; public Mesh Mesh; public int DataVersion, First, Count, Copies; public long AttrSig;
}

/// <summary>The per-item data layout of a backend's batched program (OpenGL: <see cref="BatchedMeshShader"/>).</summary>
internal interface IBatchProgram
{
    /// <summary>Floats (a multiple of 4) per item.</summary>
    int ItemFloats
    {
        get;
    }
    /// <summary>Items are instances of InstancedMeshComponents (false: whole objects).</summary>
    bool Instanced
    {
        get;
    }
    /// <summary>Instanced items also carry a three.js BatchedMesh batch id and RGBA colour.</summary>
    bool BatchIds
    {
        get;
    }
    /// <summary>The custom per-vertex attributes the program reads (copied into the batch).</summary>
    AttributeLayout? Attributes
    {
        get;
    }
    /// <summary>Consecutive members may merge into one draw with <paramref name="material"/> (no screen-space derivatives).</summary>
    bool MergeSafeFor(Material material);
    /// <summary>One object's item data: exactly the values the one-by-one program binds for it as uniforms.</summary>
    void WriteObject(Span<float> dst, in Matrix4x4 world, in Matrix4x4 view, object? tag);
}

/// <summary>One batch: its candidates this render, its built members and per-item data. <see cref="Gpu"/> holds the
/// backend's resources (geometry, item buffer).</summary>
internal sealed class Batch
{
    public BatchKey Key;
    public readonly List<BatchCand> Cands = new();
    public int[] CandMember = Array.Empty<int>();   // per candidate: its valid member, or -1 (draws one by one)
    public int CandStamp = -1, LastUsed, ValidCount;
    // candidate-set signature and since when it holds
    public long Sig = long.MinValue; public int SigCount = -1, StableSince;
    public long FailedSig = long.MinValue;
    // built state
    public bool Built;
    /// <summary>Bumped by every build: a backend's uploaded geometry / item data from an older build is stale.</summary>
    public int BuildId;
    public readonly Dictionary<object, int> MemberOf = new(ReferenceEqualityComparer.Instance);
    public int Members, Items;
    public MemberSnap[] Snap = Array.Empty<MemberSnap>();
    public int[] MemberItem = Array.Empty<int>(), MemberIdx = Array.Empty<int>(), MemberIdxCount = Array.Empty<int>(), MemberValid = Array.Empty<int>();
    public IBatchProgram? Program;
    public AttributeLayout? Layout;   // the program's custom attributes (copied into the batch)
    // per-item data (rewritten every render)
    public float[] ItemData = Array.Empty<float>();
    public int ItemFloats;
    public int ItemsStamp = -1;
    /// <summary>The backend's resources for this batch.</summary>
    public object? Gpu;
    public bool Dirty => ValidCount < Cands.Count;
}

internal enum BatchVertexLayout
{
    Mesh, Depth, DepthUv
}

/// <summary>A batch's merged geometry from one build: interleaved vertices (the members' own layout, or position [+ uv] for
/// depth), a per-vertex item index, custom attribute streams (location, size, data), 32-bit indices. Pooled arrays.</summary>
internal struct BatchMeshData
{
    public float[] Vertices; public int VertexCount, Stride; public BatchVertexLayout Layout; public bool Colors;
    public float[] ItemIndex;
    public uint[] Indices; public int IndexCount;
    public (int loc, int size, float[] data)[]? Extra;

    public void Release()
    {
        if (Vertices != null)
            ArrayPool<float>.Shared.Return(Vertices);
        if (ItemIndex != null)
            ArrayPool<float>.Shared.Return(ItemIndex);
        if (Indices != null)
            ArrayPool<uint>.Shared.Return(Indices);
        if (Extra != null)
        foreach (var x in Extra)
            ArrayPool<float>.Shared.Return(x.data);
        this = default;
    }
}
