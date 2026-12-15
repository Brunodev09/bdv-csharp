// [wyrdmark-cloth] The GPU cloth batch (WebGPU compute): every GPU cloth sharing a material is ONE merged mesh and ONE dispatch
// — a workgroup per cloth runs the whole frame (every substep, every constraint batch) in workgroup memory, then writes the
// render vertices straight into the vertex buffer the batch draws from (no CPU readback, no upload of positions). The CPU
// keeps only the frame bookkeeping (anchors, pins, colliders, origin: ClothSim.PrepareGpu).
using System.Numerics;
using System.Runtime.InteropServices;

namespace BdvEngine;

/// <summary>
/// [wyrdmark-cloth] GPU cloth (docs/native/cloth.md "GPU"). Cloths with ≤ <see cref="MaxParticles"/> particles run here when
/// compute exists (WebGPU) and either ask for it (<see cref="ClothComponent.Device"/> = Gpu) or are many
/// (Auto: from <see cref="MinCloths"/> loaded cloths). Same solver as the CPU (XPBD small steps, the same constraint batches,
/// pins, tethers, aerodynamics, colliders, the same wind field: <see cref="WindShader.KernelGlsl"/>); not on the GPU:
/// self-collision, sleeping, CPU-side stats (aero force, penetration) — a cloth whose numbers the game reads (a sail's pull)
/// stays on the CPU (Device = Cpu). GL 4.1 has no compute: every cloth runs on the CPU there, same look.
/// </summary>
public static partial class ClothGpu
{
    /// <summary>Use the GPU batch at all.</summary>
    public static bool Enabled = true;
    /// <summary>Largest cloth (particles) the batch takes (workgroup memory: 3 vec4 per particle ≤ 12 KB).</summary>
    public const int MaxParticles = 256;
    /// <summary>Auto cloths go to the GPU once this many cloths are loaded.</summary>
    public static int MinCloths = 12;
    public static bool Available => Enabled && ComputeKernel.Supported;
    internal static bool Accepts(ClothComponent c) => !c.NeedsStats && c.Asset.ParticleCount <= MaxParticles && ClothSystem.All.Count >= MinCloths;

    private const int Group = 64;
    private sealed class AssetSlot
    {
        public int C, B, S, R, Batches, Cons;
    }
    /// <summary>Every GPU cloth with one vertex layout: one merged vertex pool (the rest data + the kernel's stream), one
    /// dispatch per frame; drawn per material by index views over the pool (each material = one draw).</summary>
    private sealed class Batch
    {
        public bool Colors;
        public readonly List<ClothComponent> Items = new();
        public bool Dirty = true;
        public Mesh? Mesh;   // the pool (never drawn itself)
        public readonly List<(Material Mat, Mesh View, MeshComponent Draw, List<ClothComponent> Items)> Draws = new();
        public SimObject? Node;
        public MeshAttributeBuffer? Out; public ComputeKernel? Kernel; public int RenderVerts;
        public int Queued;   // instances queued this frame
        public readonly byte[] Uni = new byte[(WindField.PackedVec4s + 1) * 16];   // (each kernel keeps a reference: its own bytes)
    }
    private static readonly Dictionary<ClothAsset, AssetSlot> _assets = new(ReferenceEqualityComparer.Instance);
    private static readonly List<Vector4> _static = new();
    private static MeshAttributeBuffer? _staticBuf; private static bool _staticDirty;
    private static MeshAttributeBuffer? _state; private static int _stateCap, _stateUsed;
    private static readonly Dictionary<bool, Batch> _batches = new();
    private static readonly List<Batch> _batchList = new();
    private static float[] _frame = new float[4096]; private static int _frameLen;
    private static MeshAttributeBuffer? _frameBuf;
    private static readonly Dictionary<ClothComponent, (Batch B, int Particle)> _where = new(ReferenceEqualityComparer.Instance);
    private static readonly Vector4[] _uni = new Vector4[WindField.PackedVec4s + 1];
    private static readonly List<(ClothComponent C, float Dt)> _queue = new();
    /// <summary>GPU cloths dispatched last frame, batches, dispatches.</summary>
    public static int LastCloths, LastBatches;
    /// <summary>Time the cloth dispatches on the GPU (<see cref="Timer"/>, read into <see cref="ClothSystemStats.GpuMs"/>).</summary>
    public static bool TimeGpu;
    /// <summary>Bytes the last frame's dispatch calls allocated (the RHI's compute passes / uploads / timer queries).</summary>
    public static long LastDispatchAllocBytes;
    public static readonly GpuTimer Timer = new(30);

    internal static void Queue(ClothComponent c, float dt) => _queue.Add((c, dt));

    internal static void Remove(ClothComponent c, bool backToCpu = true)
    {
        if (!_where.TryGetValue(c, out var w))
            return;
        _where.Remove(c);
        w.B.Items.Remove(c);
        w.B.Dirty = true;
        c._gpuSlot = -1;
        c._gpu = false;
        if (!backToCpu)
            return;   // (unloaded: nothing draws it)
        // back on the CPU: its own mesh draws again, restarted at rest around its anchors
        if (c.Owner != null && !c.Owner.Components.Contains(c.MeshComponent))
            c.Owner.AddComponent(c.MeshComponent);
        c.ResetSim();
    }

    /// <summary>Run the queued GPU cloths (main thread, before rendering).</summary>
    internal static void Run(float dt, ref ClothSystemStats st)
    {
        LastCloths = 0;
        LastBatches = 0;
        if (_queue.Count == 0)
        {
            HideIdleBatches();
            return;
        }
        // place new cloths
        foreach (var b in _batchList)
            b.Queued = 0;
        foreach (var (c, _) in _queue)
        {
            if (!_where.ContainsKey(c))
                Add(c);
            _where[c].B.Queued++;
        }
        foreach (var b in _batchList)
        if (b.Dirty)
            Rebuild(b);
        if (_staticDirty)
        {
            _staticBuf = new MeshAttributeBuffer(StaticFloats(), 4);
            _staticDirty = false;
            foreach (var b in _batchList)
                b.Kernel?.Bind(1, _staticBuf);
        }
        // the frame buffer: per batch a table of instance headers, then each instance's header, pins and colliders
        _frameLen = 0;
        var snap = WindField.Default.Current;
        foreach (var b in _batchList)
        {
            if (b.Items.Count == 0 || b.Kernel == null || b.Out == null)
                continue;
            int table = Alloc(b.Items.Count);
            for (int k = 0; k < b.Items.Count; k++)
            {
                var c = b.Items[k];
                bool queued = false;
                float cdt = 0;
                foreach (var q in _queue)
                if (ReferenceEquals(q.C, c))
                {
                    queued = true;
                    cdt = q.Dt;
                    break;
                }
                int hdr = WriteInstance(c, b, k, queued ? cdt : 0, !queued, snap);
                _frame[table * 4 + k * 4] = hdr;
                if (queued)
                {
                    st.Particles += c.Asset.ParticleCount;
                    LastCloths++;
                }
            }
            // each material's draw is culled by its own cloths' bounds (their origins ± the rest extent)
            foreach (var d in b.Draws)
            {
                Vector3 bmn = new(float.MaxValue), bmx = new(float.MinValue);
                foreach (var c in d.Items)
                {
                    var ext = new Vector3(Extent(c.Asset));
                    bmn = Vector3.Min(bmn, c.Sim.Origin - ext);
                    bmx = Vector3.Max(bmx, c.Sim.Origin + ext);
                }
                d.View.SetBounds(bmn, bmx);
            }
            // uniforms: the wind field (every front) + (table, instances)
            WindField.Pack(snap, _uni);
            _uni[WindField.PackedVec4s] = new Vector4(table, b.Items.Count, 0, 0);
            MemoryMarshal.AsBytes(_uni.AsSpan()).CopyTo(b.Uni);
            b.Kernel.SetUniforms(b.Uni);
        }
        if (_frameBuf == null || _frameBuf.Data.Length < _frameLen * 4)
            _frameBuf = new MeshAttributeBuffer(new float[Math.Max(_frameLen * 4, 4096) * 2], 4);
        Array.Copy(_frame, _frameBuf.Data, _frameLen * 4);
        _frameBuf.ClearUpdateRanges();
        _frameBuf.AddUpdateRange(0, _frameLen * 4);
        _frameBuf.MarkDirty();
        long ad = GC.GetAllocatedBytesForCurrentThread();
        if (TimeGpu)
            Timer.Begin();
        foreach (var b in _batchList)
        {
            if (b.Items.Count == 0 || b.Kernel == null)
                continue;
            b.Kernel.Bind(2, _frameBuf);
            b.Kernel.Bind(3, _state!);
            b.Kernel.Bind(1, _staticBuf!);
            if (!b.Kernel.Dispatch(b.Items.Count * Group))
            {
                Console.Error.WriteLine("[cloth] GPU kernel unavailable: cloths go back to the CPU");
                Enabled = false;
            }
            LastBatches++;
        }
        if (TimeGpu)
        {
            Timer.End();
            st.GpuMs = Timer.Ms;
        }
        LastDispatchAllocBytes = GC.GetAllocatedBytesForCurrentThread() - ad;
        st.Gpu = LastCloths;
        _queue.Clear();
    }

    private static void HideIdleBatches()
    {
    }

    private static readonly Dictionary<ClothAsset, float> _extent = new(ReferenceEqualityComparer.Instance);
    private static float Extent(ClothAsset a)
    {
        if (_extent.TryGetValue(a, out var e))
            return e;
        var (mn, mx) = a.RestBounds();
        e = (mx - mn).Length() + 0.5f;
        _extent[a] = e;
        return e;
    }

    private static int Alloc(int vec4s)
    {
        int at = _frameLen;
        _frameLen += vec4s;
        if (_frame.Length < _frameLen * 4)
            Array.Resize(ref _frame, Math.Max(_frameLen * 4, _frame.Length * 2));
        Array.Clear(_frame, at * 4, vec4s * 4);
        return at;
    }
    private static void Put(int at, Vector4 v)
    {
        int o = at * 4;
        _frame[o] = v.X;
        _frame[o + 1] = v.Y;
        _frame[o + 2] = v.Z;
        _frame[o + 3] = v.W;
    }
    private static void Put(int at, Vector3 v, float w) => Put(at, new Vector4(v, w));

    /// <summary>One instance's header (14 vec4), pins (2 per particle) and colliders (8 per collider); returns the header offset.</summary>
    private static int WriteInstance(ClothComponent c, Batch b, int index, float dt, bool idle, WindField.Snapshot snap)
    {
        var sim = c.Sim;
        var a = c.Asset;
        var P = sim.Params;
        var slot = _assets[a];
        var where = _where[c];
        bool carry = idle || c.Lod == 3;
        // far LOD: simulate every other frame with the two frames' time, carried rigidly in between (as on the CPU)
        if (!carry && c.Lod == 2)
        {
            c._dtAcc += dt;
            if ((c._frame & 1) == 1)
                carry = true;
            else
            {
                dt = c._dtAcc;
                c._dtAcc = 0;
            }
        }
        else if (!carry)
            c._dtAcc = 0;
        var fr = sim.PrepareGpu(dt, carryOnly: carry, rateScale: c.Lod == 1 ? 0.5f : 1f);
        int n = a.ParticleCount, nc = sim.ColliderCount;
        int hdr = Alloc(14 + 2 * n + 8 * nc);
        int pinOff = hdr + 14, colOff = pinOff + 2 * n;
        const float halfRho = 0.5f * 1.225f;
        double tw = snap.Time;
        float strength = MathF.Max(0, (snap.MeanSpeed - 0.6f) / 18f), fl = 4 + 5 * MathF.Min(1, strength);
        int flags = (P.Tethers ? 1 : 0) | (VisibleInTree(c.Owner) ? 0 : 2);
        Put(hdr + 0, new Vector4(where.Particle, n, slot.C, slot.Cons));
        Put(hdr + 1, new Vector4(slot.B, slot.Batches, colOff, nc));
        Put(hdr + 2, new Vector4(RenderOffset(b, index), a.RenderVertexCount, slot.R, slot.S));
        Put(hdr + 3, new Vector4(fr.Substeps, fr.H, fr.Keep, -9.81f * P.GravityScale));
        Put(hdr + 4, new Vector4(fr.AlphaStretch, fr.AlphaShear, fr.AlphaBend, MathF.Max(1, P.MaxSpeed)));
        Put(hdr + 5, new Vector4(P.Drag * halfRho, P.LinearDrag, P.TangentialDrag, P.Lift * halfRho));
        Put(hdr + 6, new Vector4(P.Thickness, Math.Clamp(P.Friction, 0, 1), P.Flutter, P.WindScale));
        Put(hdr + 7, new Vector4((float)((tw * fl) % (Math.PI * 2)), (float)((tw * 1.9) % (Math.PI * 2)), (float)((tw * 11) % (Math.PI * 2)), fr.InvDensity));
        Put(hdr + 8, fr.FrameVelocity, flags);
        var m = fr.PreTransform;
        Put(hdr + 9, new Vector4(m.M11, m.M12, m.M13, m.M14));
        Put(hdr + 10, new Vector4(m.M21, m.M22, m.M23, m.M24));
        Put(hdr + 11, new Vector4(m.M31, m.M32, m.M33, m.M34));
        Put(hdr + 12, new Vector4(m.M41, m.M42, m.M43, m.M44));
        Put(hdr + 13, sim.Origin, pinOff);
        var pa = sim.PinStart;
        var pb = sim.PinEnd;
        for (int i = 0; i < n; i++)
        {
            // pin targets (pinned) and, in .w, the colliders the particle ignores (rest overlaps: 24 bits each)
            ulong ex = sim.ExcludedColliders(i);
            float lo = ex & 0xFFFFFF, hi = (ex >> 24) & 0xFFFFFF;
            if (a.Pin[i] != 0)
            {
                Put(pinOff + i * 2, pa[i], lo);
                Put(pinOff + i * 2 + 1, pb[i], hi);
            }
            else if (ex != 0)
            {
                Put(pinOff + i * 2, Vector3.Zero, lo);
                Put(pinOff + i * 2 + 1, Vector3.Zero, hi);
            }
        }
        var c0 = sim.CollidersStart;
        var c1 = sim.CollidersEnd;
        for (int k = 0; k < nc; k++)
        {
            int o = colOff + k * 8;
            var s = c0[k];
            var e = c1[k];
            Put(o + 0, s.A, (int)e.Kind);
            Put(o + 1, s.B, e.RadiusA);
            Put(o + 2, e.A, e.RadiusB);
            Put(o + 3, e.B, 0);
            Put(o + 4, new Vector4(e.Rotation.X, e.Rotation.Y, e.Rotation.Z, e.Rotation.W));
            Put(o + 5, new Vector4(s.Rotation.X, s.Rotation.Y, s.Rotation.Z, s.Rotation.W));
            Put(o + 6, e.Kind == ClothColliderKind.Plane ? e.Normal : e.HalfExtents, 0);
        }
        return hdr;
    }

    private static bool VisibleInTree(SimObject? n)
    {
        for (var p = n; p != null; p = p.Parent)
        if (!p.Visible)
            return false;
        return true;
    }

    private static int RenderOffset(Batch b, int index)
    {
        int o = 0;
        for (int k = 0; k < index; k++)
            o += b.Items[k].Asset.RenderVertexCount;
        return o;
    }

    private static void Add(ClothComponent c)
    {
        var a = c.Asset;
        if (!_assets.ContainsKey(a))
            AddAsset(a);
        var key = c.Mesh.HasColors;
        if (!_batches.TryGetValue(key, out var b))
        {
            b = new Batch { Colors = key };
            _batches[key] = b;
            _batchList.Add(b);
        }
        // particle state slot (2 vec4 per particle), placed at rest around its anchors
        int need = _stateUsed + a.ParticleCount;
        if (_state == null || need > _stateCap)
        {
            // grow: everyone already on the GPU restarts at rest (rare: capacity doubles)
            _stateCap = Math.Max(need * 2, 1024);
            _state = new MeshAttributeBuffer(new float[_stateCap * 8], 4);
            int at = 0;
            foreach (var kv in _where.ToArray())
            {
                _where[kv.Key] = (kv.Value.B, at);
                WriteRest(kv.Key, at);
                at += kv.Key.Asset.ParticleCount;
            }
            _stateUsed = at;
            need = at + a.ParticleCount;
            foreach (var bb in _batchList)
                bb.Kernel?.Bind(3, _state);
        }
        int p = _stateUsed;
        _stateUsed = need;
        _where[c] = (b, p);
        b.Items.Add(c);
        b.Dirty = true;
        c._gpuSlot = p;
        c._gpu = true;
        WriteRest(c, p);
        if (c.Owner != null && c.Owner.Components.Contains(c.MeshComponent))
            c.Owner.RemoveComponent(c.MeshComponent);   // the batch draws it
    }

    private static void WriteRest(ClothComponent c, int p)
    {
        var sim = c.Sim;
        sim.PlaceAtRest();
        var d = _state!.Data;
        for (int i = 0; i < sim.X.Length; i++)
        {
            int o = (p + i) * 8;
            var x = sim.X[i];
            d[o] = x.X;
            d[o + 1] = x.Y;
            d[o + 2] = x.Z;
            d[o + 3] = 0;
            d[o + 4] = 0;
            d[o + 5] = 0;
            d[o + 6] = 0;
            d[o + 7] = 0;
        }
        _state.AddUpdateRange(p * 8, sim.X.Length * 8);
        _state.MarkDirty();
    }

    private static void AddAsset(ClothAsset a)
    {
        var s = new AssetSlot { Cons = a.ConstraintCount, Batches = a.BatchCount };
        s.C = _static.Count;
        for (int q = 0; q < a.ConstraintCount; q++)
            _static.Add(new Vector4(a.ConA[q], a.ConB[q], a.ConRest[q], (int)a.ConKind[q]));
        s.B = _static.Count;
        for (int k = 0; k < a.BatchCount; k++)
            _static.Add(new Vector4(a.BatchStart[k], a.BatchStart[k + 1], 0, 0));
        // triangle adjacency per particle
        var adj = new List<int>[a.ParticleCount];
        for (int i = 0; i < adj.Length; i++)
            adj[i] = new();
        for (int t = 0; t + 2 < a.Tris.Length; t += 3)
        {
            adj[a.Tris[t]].Add(t);
            adj[a.Tris[t + 1]].Add(t);
            adj[a.Tris[t + 2]].Add(t);
        }
        s.S = _static.Count;
        int adjStart = s.S + a.ParticleCount * 2;
        int at = adjStart;
        for (int i = 0; i < a.ParticleCount; i++)
        {
            _static.Add(new Vector4(a.TetherTo[i], a.TetherLength[i], a.Area[i], a.Pin[i]));
            _static.Add(new Vector4(a.FlowDist[i], a.FlowSide[i], at, adj[i].Count));
            at += adj[i].Count;
        }
        for (int i = 0; i < a.ParticleCount; i++)
        foreach (var t in adj[i])
            _static.Add(new Vector4(a.Tris[t], a.Tris[t + 1], a.Tris[t + 2], 0));
        s.R = _static.Count;
        for (int r = 0; r < a.RenderVertexCount; r++)
            _static.Add(new Vector4(a.RenderMap?[r] ?? r, 0, 0, 0));
        _assets[a] = s;
        _staticDirty = true;
    }
    private static float[] StaticFloats()
    {
        var f = new float[Math.Max(4, _static.Count * 4)];
        for (int i = 0; i < _static.Count; i++)
        {
            var v = _static[i];
            f[i * 4] = v.X;
            f[i * 4 + 1] = v.Y;
            f[i * 4 + 2] = v.Z;
            f[i * 4 + 3] = v.W;
        }
        return f;
    }

    /// <summary>The pool's merged vertices (every instance's render template), its GPU-written vertex stream, one index view +
    /// draw per material, and the kernel.</summary>
    private static void Rebuild(Batch b)
    {
        b.Dirty = false;
        if (b.Node != null)
        foreach (var d in b.Draws)
            b.Node.RemoveComponent(d.Draw);
        b.Draws.Clear();
        int verts = 0, idx = 0;
        foreach (var c in b.Items)
        {
            verts += c.Mesh.VertexCount;
            idx += c.Mesh.IndexCount;
        }
        b.RenderVerts = verts;
        if (verts == 0)
            return;
        int stride = b.Items[0].Mesh.Stride;
        var v = new float[verts * stride];
        var all = new uint[idx];
        var perMat = new Dictionary<Material, (List<uint> Idx, List<ClothComponent> Items)>(ReferenceEqualityComparer.Instance);
        int vo = 0, io = 0;
        foreach (var c in b.Items)
        {
            var m = c.Mesh;
            m.VertexData.CopyTo(v.AsSpan(vo * stride));
            var mat = c.MeshComponent.Material;
            if (!perMat.TryGetValue(mat, out var pm))
                perMat[mat] = pm = (new List<uint>(), new List<ClothComponent>());
            pm.Items.Add(c);
            if (!m.Indices32.IsEmpty)
            foreach (var i in m.Indices32)
            {
                all[io++] = (uint)(i + vo);
                pm.Idx.Add((uint)(i + vo));
            }
            else
            foreach (var i in m.Indices16)
            {
                all[io++] = (uint)(i + vo);
                pm.Idx.Add((uint)(i + vo));
            }
            vo += m.VertexCount;
        }
        b.Mesh = new Mesh(v, all, false, b.Colors);
        b.Out = new MeshAttributeBuffer(verts * 8, 8, gpuWritten: true);
        b.Mesh.SetAttribute(new MeshAttribute("aClothP", b.Out, 4, 0));
        b.Mesh.SetAttribute(new MeshAttribute("aClothN", b.Out, 4, 4));
        if (b.Node == null)
        {
            b.Node = new SimObject(-1_000_000 - _batchList.IndexOf(b), "cloth.gpu.pool");
            Engine.Current?.World.Scene.AddObject(b.Node);
        }
        foreach (var (mat, pm) in perMat)
        {
            EnsureHook(mat);
            var view = new Mesh(b.Mesh, pm.Idx.ToArray());
            var draw = new MeshComponent(view, mat);
            b.Draws.Add((mat, view, draw, pm.Items));
            b.Node.AddComponent(draw);
        }
        b.Kernel ??= new ComputeKernel("cloth", KernelSource, Group,
            (0, ComputeBinding.Uniform), (1, ComputeBinding.ReadBuffer), (2, ComputeBinding.ReadBuffer), (3, ComputeBinding.WriteBuffer), (4, ComputeBinding.WriteBuffer));
        b.Kernel.Bind(4, b.Out);
        if (_staticBuf != null)
            b.Kernel.Bind(1, _staticBuf);
    }

    /// <summary>The batch material reads its vertices from the kernel's stream: <c>aClothP.w</c> = 2 marks a written vertex
    /// (a mesh without the stream reads w = 1 and keeps its own: the same material still draws CPU cloths).</summary>
    internal static readonly SurfaceHook Hook = new("bdv_cloth_gpu")
    {
        Attributes = "vec4 aClothP; vec4 aClothN;",
        Vertex = "if (aClothP.w > 1.5) { pos = aClothP.xyz; normal = aClothN.xyz; }",
    };
    private static void EnsureHook(Material m)
    {
        var h = m.SurfaceHook;
        if (h == null)
        {
            m.SurfaceHook = Hook;
            return;
        }
        if (ReferenceEquals(h, Hook) || h.Key.StartsWith("bdv_cloth_gpu+", StringComparison.Ordinal))
            return;
        m.SurfaceHook = SurfaceHook.Compose("bdv_cloth_gpu+" + h.Key, h, Hook);
    }

    /// <summary>Gate / debugging: read a (GPU-written) attribute buffer back to the CPU (blocking; main thread).</summary>
    public static unsafe float[] ReadBack(MeshAttributeBuffer buffer, int floats)
    {
        var r = new float[floats];
        if (Gfx.Ctx is not { } gl)
            return r;
        uint vbo = buffer.Ensure(gl);
        gl.BindBuffer(Silk.NET.OpenGL.BufferTargetARB.ArrayBuffer, vbo);
        fixed (float* p = r)
            gl.GetBufferSubData(Silk.NET.OpenGL.BufferTargetARB.ArrayBuffer, 0, (nuint)(floats * 4), p);
        gl.BindBuffer(Silk.NET.OpenGL.BufferTargetARB.ArrayBuffer, 0);
        return r;
    }

    /// <summary>Gate / debugging: read back the render positions the kernel wrote for <paramref name="c"/> (blocking).</summary>
    public static unsafe bool ReadPositions(ClothComponent c, Span<Vector3> dst)
    {
        if (!_where.TryGetValue(c, out var w) || w.B.Out == null || Gfx.Ctx is not { } gl)
            return false;
        int off = RenderOffset(w.B, w.B.Items.IndexOf(c)), n = Math.Min(dst.Length, c.Asset.RenderVertexCount);
        var buf = new float[n * 8];
        uint vbo = w.B.Out.Vbo;
        if (vbo == 0)
            return false;
        gl.BindBuffer(Silk.NET.OpenGL.BufferTargetARB.ArrayBuffer, vbo);
        fixed (float* p = buf)
            gl.GetBufferSubData(Silk.NET.OpenGL.BufferTargetARB.ArrayBuffer, (nint)(off * 8 * 4), (nuint)(buf.Length * 4), p);
        gl.BindBuffer(Silk.NET.OpenGL.BufferTargetARB.ArrayBuffer, 0);
        for (int i = 0; i < n; i++)
            dst[i] = new Vector3(buf[i * 8], buf[i * 8 + 1], buf[i * 8 + 2]);
        return true;
    }

    private const string KernelSource = @"
layout(std140, set = 0, binding = 0) uniform P { vec4 W[19]; vec4 U; };
layout(std430, set = 0, binding = 1) readonly buffer Sb { vec4 S[]; };
layout(std430, set = 0, binding = 2) readonly buffer Fb { vec4 F[]; };
layout(std430, set = 0, binding = 3) buffer Xb { vec4 X[]; };
layout(std430, set = 0, binding = 4) buffer Ob { vec4 O[]; };
shared vec4 sX[256];
shared vec4 sP[256];
shared vec4 sV[256];
" + WindShader.KernelGlsl + @"
vec3 qrot(vec4 q, vec3 v) { return v + 2.0 * cross(q.xyz, cross(q.xyz, v) + q.w * v); }
float invMass(int sOff, int i, float invDens) { vec4 s0 = S[sOff + i * 2]; return s0.w != 0.0 ? 0.0 : invDens / s0.z; }
void main() {
  int g = int(gl_WorkGroupID.x); int t = int(gl_LocalInvocationID.x);
  if (g >= int(U.y)) return;
  int hb = int(F[int(U.x) + g].x);
  vec4 h0 = F[hb], h1 = F[hb + 1], h2 = F[hb + 2], h3 = F[hb + 3], h4 = F[hb + 4], h5 = F[hb + 5], h6 = F[hb + 6], h7 = F[hb + 7], h8 = F[hb + 8], h13 = F[hb + 13];
  int pOff = int(h0.x), n = int(h0.y), cOff = int(h0.z);
  int bOff = int(h1.x), nB = int(h1.y), colOff = int(h1.z), colN = int(h1.w);
  int rOff = int(h2.x), rN = int(h2.y), rmOff = int(h2.z), sOff = int(h2.w);
  int ns = int(h3.x); float hh = h3.y, keep = h3.z, gy = h3.w;
  float aS = h4.x, aSh = h4.y, aB = h4.z, maxV = h4.w;
  float qd = h5.x, lin = h5.y, tanD = h5.z, lift = h5.w;
  float th = h6.x, fr = h6.y, flut = h6.z, wsc = h6.w;
  float invDens = h7.w; vec3 fvel = h8.xyz; int flags = int(h8.w);
  mat4 M = mat4(F[hb + 9], F[hb + 10], F[hb + 11], F[hb + 12]);
  vec3 origin = h13.xyz; int pinOff = int(h13.w);
  // load, the frame's pre-transform, the wind at each particle (+ flutter) into the .w lanes
  for (int i = t; i < n; i += 64) {
    vec4 x = X[(pOff + i) * 2], v = X[(pOff + i) * 2 + 1];
    vec3 xp = (M * vec4(x.xyz, 1.0)).xyz, vp = (M * vec4(v.xyz, 0.0)).xyz;
    vec4 s1 = S[sOff + i * 2 + 1];
    vec3 w = bdvWindK(origin + xp).xyz * wsc;
    if (flut > 0.0) {
      float d = s1.x, sd = s1.y;
      float f = (0.5 * sin(h7.x - d * 7.5 + sd * 5.0) * sin(h7.y - d * 3.75) + 0.22 * sin(h7.z + d * 11.4 + sd * 21.0)) * flut;
      float sp = length(w); w = w * (1.0 + f) + vec3(0.0, f * sp * 0.25, 0.0);
    }
    sX[i] = vec4(xp, w.x); sP[i] = vec4(xp, w.y); sV[i] = vec4(vp, w.z);
  }
  barrier();
  for (int k = 0; k < ns; k++) {
    float a1 = float(k + 1) / float(ns), a0 = float(k) / float(ns);
    // aerodynamics: each free particle gathers a third of every adjacent triangle's force → acceleration (into sP.xyz)
    vec3 accL[4];
    for (int j = 0; j < 4; j++) {
      int i = t + j * 64; accL[j] = vec3(0.0);
      if (i >= n) continue;
      vec4 s0 = S[sOff + i * 2], s1 = S[sOff + i * 2 + 1];
      vec3 acc = vec3(0.0);
      if (s0.w == 0.0) {
        int as0 = int(s1.z), ac = int(s1.w);
        for (int e = 0; e < ac; e++) {
          vec4 tr = S[as0 + e]; int a = int(tr.x), b = int(tr.y), c = int(tr.z);
          vec3 cr = cross(sX[b].xyz - sX[a].xyz, sX[c].xyz - sX[a].xyz);
          float l2 = dot(cr, cr); if (l2 < 1e-14) continue;
          float inv = inversesqrt(l2); vec3 nrm = cr * inv; float area = 0.5 / inv;
          vec3 wa = vec3(sX[a].w, sP[a].w, sV[a].w), wb = vec3(sX[b].w, sP[b].w, sV[b].w), wc = vec3(sX[c].w, sP[c].w, sV[c].w);
          vec3 vrel = (wa + wb + wc - sV[a].xyz - sV[b].xyz - sV[c].xyz) * (1.0 / 3.0) - fvel;
          float sp = length(vrel); if (sp < 1e-5) continue;
          float vn = dot(vrel, nrm);
          vec3 f = nrm * (vn * (qd * sp + lin) * area) + (vrel - nrm * vn) * (tanD * area);
          if (lift != 0.0) f += (nrm - vrel * (vn / (sp * sp))) * (lift * area * sp * vn);
          acc += f * (1.0 / 3.0);
        }
        acc *= invDens / s0.z;
      }
      accL[j] = acc;
    }
    barrier();   // (every read of the neighbours' state above is done before anyone writes; MaxParticles = 4 × 64)
    for (int j = 0; j < 4; j++) { int i = t + j * 64; if (i < n) sP[i].xyz = accL[j]; }
    barrier();
    // predict: pins follow their targets, free particles integrate
    for (int i = t; i < n; i += 64) {
      vec4 s0 = S[sOff + i * 2];
      if (s0.w != 0.0) {
        vec3 pa = F[pinOff + i * 2].xyz, pb = F[pinOff + i * 2 + 1].xyz;
        sP[i].xyz = sX[i].xyz; sX[i].xyz = mix(pa, pb, a1);
      } else {
        vec3 v = (sV[i].xyz + (sP[i].xyz + vec3(0.0, gy, 0.0)) * hh) * keep;
        float s2 = dot(v, v); if (s2 > maxV * maxV) v *= maxV * inversesqrt(s2);
        sV[i].xyz = v; sP[i].xyz = sX[i].xyz; sX[i].xyz += v * hh;
      }
    }
    barrier();
    // distance constraints, batch by batch (no particle twice in a batch)
    for (int bt = 0; bt < nB; bt++) {
      vec4 br = S[bOff + bt]; int c0 = int(br.x), c1 = int(br.y);
      for (int q = c0 + t; q < c1; q += 64) {
        vec4 cn = S[cOff + q]; int a = int(cn.x), b = int(cn.y);
        float wa = invMass(sOff, a, invDens), wb = invMass(sOff, b, invDens), ws = wa + wb;
        if (ws <= 0.0) continue;
        vec3 d = sX[b].xyz - sX[a].xyz; float l2 = dot(d, d); if (l2 < 1e-16) continue;
        float len = sqrt(l2); int kd = int(cn.w);
        float alpha = kd == 0 ? aS : (kd == 1 ? aSh : aB);
        float dl = (len - cn.z) / ((ws + alpha) * len);
        sX[a].xyz += d * (dl * wa); sX[b].xyz -= d * (dl * wb);
      }
      barrier();
    }
    // long-range attachments
    if ((flags & 1) != 0) {
      for (int i = t; i < n; i += 64) {
        vec4 s0 = S[sOff + i * 2]; int to = int(s0.x);
        if (to < 0 || s0.w != 0.0) continue;
        vec3 d = sX[i].xyz - sX[to].xyz; float l2 = dot(d, d), m = s0.y;
        if (l2 > m * m) sX[i].xyz = sX[to].xyz + d * (m * inversesqrt(l2));
      }
      barrier();
    }
    // colliders (interpolated across the substeps), with friction against the surface's own motion
    for (int i = t; i < n; i += 64) {
      if (S[sOff + i * 2].w != 0.0) continue;
      vec3 x = sX[i].xyz, xp = sP[i].xyz;
      uint exLo = uint(F[pinOff + i * 2].w), exHi = uint(F[pinOff + i * 2 + 1].w);
      for (int ci = 0; ci < colN; ci++) {
        if (ci < 24 ? ((exLo >> uint(ci)) & 1u) != 0u : (ci < 48 && ((exHi >> uint(ci - 24)) & 1u) != 0u)) continue;
        int cb = colOff + ci * 8;
        vec4 k0 = F[cb], k1 = F[cb + 1], k2 = F[cb + 2], k3 = F[cb + 3];
        int kind = int(k0.w);
        vec3 A = mix(k0.xyz, k2.xyz, a1), B = mix(k1.xyz, k3.xyz, a1), oa = mix(k0.xyz, k2.xyz, a0), ob = mix(k1.xyz, k3.xyz, a0);
        if (kind <= 1) {
          vec3 ab = B - A; float abl = dot(ab, ab);
          float tt = abl > 1e-12 ? clamp(dot(x - A, ab) / abl, 0.0, 1.0) : 0.0;
          vec3 cp = A + ab * tt; float r = mix(k1.w, k2.w, tt) + th;
          vec3 d = x - cp; float d2 = dot(d, d);
          if (d2 >= r * r) continue;
          float dist = sqrt(d2); vec3 back = xp - cp; float bl = length(back);
          vec3 nrm = (dist < r * 0.35 && bl > dist + 1e-5) ? back / bl : (dist > 1e-7 ? d / dist : vec3(0.0, 1.0, 0.0));
          vec3 np = cp + nrm * r;
          vec3 surf = mix(A - oa, B - ob, tt);
          vec3 disp = np - xp - surf; vec3 tg = disp - nrm * dot(disp, nrm);
          x = np - tg * fr;
        } else if (kind == 2) {
          vec4 q = normalize(mix(F[cb + 5], F[cb + 4], a1)); vec3 he = F[cb + 6].xyz;
          vec4 qi = vec4(-q.xyz, q.w);
          vec3 w = x - A; float reach = length(he) + th; if (dot(w, w) > reach * reach) continue;
          vec3 l = qrot(qi, w); vec3 cq = clamp(l, -he, he); vec3 ov = l - cq; float o2 = dot(ov, ov);
          vec3 ln, lp;
          if (o2 > 0.0) { if (o2 >= th * th) continue; float o = sqrt(o2); ln = ov / o; lp = cq + ln * th; }
          else {
            vec3 dd = he - abs(l);
            if (dd.x <= dd.y && dd.x <= dd.z) { ln = vec3(l.x < 0.0 ? -1.0 : 1.0, 0.0, 0.0); lp = vec3(ln.x * (he.x + th), l.y, l.z); }
            else if (dd.y <= dd.z) { ln = vec3(0.0, l.y < 0.0 ? -1.0 : 1.0, 0.0); lp = vec3(l.x, ln.y * (he.y + th), l.z); }
            else { ln = vec3(0.0, 0.0, l.z < 0.0 ? -1.0 : 1.0); lp = vec3(l.x, l.y, ln.z * (he.z + th)); }
          }
          vec3 nrm = qrot(q, ln), np = A + qrot(q, lp);
          vec3 disp = np - xp - (A - oa); vec3 tg = disp - nrm * dot(disp, nrm);
          x = np - tg * fr;
        } else {
          vec3 nrm = F[cb + 6].xyz;
          float d = dot(x - A, nrm) - th;
          if (d >= 0.0) continue;
          vec3 np = x - nrm * d; vec3 disp = np - xp - (A - oa); vec3 tg = disp - nrm * dot(disp, nrm);
          x = np - tg * fr;
        }
      }
      sX[i].xyz = x;
    }
    barrier();
    for (int i = t; i < n; i += 64) sV[i].xyz = (sX[i].xyz - sP[i].xyz) / hh;
    barrier();
  }
  for (int i = t; i < n; i += 64) { X[(pOff + i) * 2] = vec4(sX[i].xyz, 0.0); X[(pOff + i) * 2 + 1] = vec4(sV[i].xyz, 0.0); }
  // render vertices: world position (the batch draws at the origin) + the area-weighted normal of the adjacent triangles
  bool hidden = (flags & 2) != 0;
  for (int r = t; r < rN; r += 64) {
    int p = int(S[rmOff + r].x);
    vec4 s1 = S[sOff + p * 2 + 1]; int as0 = int(s1.z), ac = int(s1.w);
    vec3 nn = vec3(0.0);
    for (int e = 0; e < ac; e++) { vec4 tr = S[as0 + e]; int a = int(tr.x), b = int(tr.y), c = int(tr.z); nn += cross(sX[b].xyz - sX[a].xyz, sX[c].xyz - sX[a].xyz); }
    float nl = length(nn); nn = nl > 1e-12 ? nn / nl : vec3(0.0, 1.0, 0.0);
    vec3 pos = hidden ? vec3(0.0, -1.0e5, 0.0) : origin + sX[p].xyz;
    O[(rOff + r) * 2] = vec4(pos, 2.0); O[(rOff + r) * 2 + 1] = vec4(nn, 0.0);
  }
}
";
}
