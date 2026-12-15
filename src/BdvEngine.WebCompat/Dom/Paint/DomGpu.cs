using System.Runtime.InteropServices;
using Silk.NET.OpenGL;
using BdvEngine.Dom.Css;

namespace BdvEngine.Dom.Paint;

/// <summary>
/// The DOM's GPU renderer: one instanced signed-distance-field quad shader drawing, in painter's order, rounded boxes
/// (elliptical radii) filled with a colour, a multi-stop gradient (linear / radial / conic, repeating, via a LUT texture) or
/// an image tile; per-side borders (diagonal corner joins, dashes); blurred outer / inset shadows; glyphs from the glyph
/// atlas. Every instance carries a 2×3 transform (device = M · local), a device clip rect, an alpha and a colour-matrix
/// filter index. Coordinates are device pixels.
/// </summary>
internal static partial class DomGpu
{
    internal const int KFill = 0, KBorder = 1, KShadow = 2, KInset = 3, KGlyph = 4;
    // flags (bits)
    internal const int FPaintMask = 7, FSolid = 0, FLinear = 1, FRadial = 2, FConic = 3, FImage = 4;
    internal const int FRepeatX = 8, FRepeatY = 16, FNearest = 32, FGradRepeat = 64, FDashed = 128, FDotted = 256, FNoAA = 512, FCutout = 1024;
    /// <summary>[dom-filter] An outline (not part of an element's visual overflow: a filter's reference box leaves it out). The
    /// shaders ignore the bit.</summary>
    internal const int FOutline = 2048;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct Inst
    {
        public float RX, RY, RW, RH;                 // local rect
        public float M00, M01, MTx, Kind;            // device.x = M00·x + M01·y + MTx
        public float M10, M11, MTy, Flags;           // device.y = M10·x + M11·y + MTy
        public float Rx0, Rx1, Rx2, Rx3;             // corner radii x (tl, tr, br, bl)
        public float Ry0, Ry1, Ry2, Ry3;             // corner radii y
        public float P0, P1, P2, P3;                 // border widths t r b l | tile origin+size | shadow (blur σ, spread, -, -) | glyph uv
        public float Q0, Q1, Q2, Q3;                 // gradient geometry | image uv rect | shadow cutout rect
        public float S0, S1, S2, S3;                 // gradient lut row, t0, t1, - | dash length
        public float K0, K1, K2, K3;                 // device clip x0 y0 x1 y1
        public float Alpha, Filter, Tex, Extra;
        public uint C0, C1, C2, C3;
    }
    private const int InstSize = 176;

    private static DomShader? _shader;   // the full program (every feature)
    // program variants by feature mask (DomShader.Frag): what a batch's instances use
    internal const int VSolid = 1, VGrad = 2, VImage = 4, VBorder = 8, VShadow = 16, VInset = 32, VGlyph = 64, VGlyphGrad = 128,
        VFilter = 256, VRClip = 512, VAll = 1023;
    private static readonly Dictionary<int, DomShader> _variants = new();
    private static DomShader? _curProg;
    private static int _targetVer;
    private static float _tw = 1, _th = 1, _tox, _toy;
    /// <summary>Env BDV_DOM_EXACT=1: the exact path — every instance drawn directly each frame (no quad clamping to clip
    /// rects, no retained rasters of static runs / transform-animated layers); for A/B comparisons.</summary>
    internal static readonly bool Exact = Environment.GetEnvironmentVariable("BDV_DOM_EXACT") == "1";
    /// <summary>Env BDV_DOM_UBERSHADER=1: every batch uses the full program (comparisons).</summary>
    private static readonly bool _uberOnly = Environment.GetEnvironmentVariable("BDV_DOM_UBERSHADER") == "1";
    private static uint _vao, _vbo;
    private static int _vboCapacity;
    private static bool _ready;
    internal static int DrawCalls, Instances, Uploads, UploadedInstances;
    private static int _uploadedCount;
    private static readonly Texture?[] _bound = new Texture?[6];
    private static int _pointedAt;   // the instance the VAO's attribute pointers start at

    /// <summary>A draw batch of the uploaded display list: a run of instances sharing ≤ 6 image textures and ≤ 15 colour
    /// matrices.</summary>
    private sealed class Batch
    {
        public int Start, Count;
        public readonly Texture?[] Slots = new Texture?[6];
        public int SlotCount;
        public readonly System.Numerics.Matrix4x4[] FilterM = new System.Numerics.Matrix4x4[16];
        public readonly System.Numerics.Vector4[] FilterO = new System.Numerics.Vector4[16];
        public readonly float[]?[] FilterKeys = new float[]?[16];
        public int FilterCount = 1;
        /// <summary>Features (V*) its instances use: picks the program variant.</summary>
        public int Mask;
        /// <summary>Rough device-px area its instances cover (what a heavier program would cost on the GPU).</summary>
        public float Area;
        public void Reset(int start)
        {
            Start = start;
            Count = 0;
            SlotCount = 0;
            FilterCount = 1;
            Mask = 0;
            Area = 0;
            Array.Clear(Slots);
            Array.Clear(FilterKeys);
        }
    }
    private static readonly List<Batch> _batches = new();
    private static int _batchCount;
    private static DisplayList? _planned;
    private static int _plannedVersion = -1;

    /// <summary>Draw a display list into the current framebuffer (<paramref name="fbW"/>×<paramref name="fbH"/> device
    /// px). Batches are planned and the instances uploaded only when the list changed since the last submit.</summary>
    // ── ops: draws and layers ─────────────────────────────────────────────────────

    internal const int KLayerBegin = 100, KLayerEnd = 101;
    /// <summary>[backdrop] backdrop-filter command (P = device rect, Q0 = corner radius, Aux = <see cref="BackdropEffect"/>).</summary>
    internal const int KBackdrop = 102;
    private enum OpKind : byte
    {
        Draw, Begin, End, Group, Backdrop, NodeRun
    }
    private readonly struct Op
    {
        public readonly OpKind Kind; public readonly int Arg;   // batch index / instance index / group index / [scroll] node run index
        public readonly int From, To;                           // Draw: the instance range of the batch drawn
        public Op(OpKind k, int a)
        {
            Kind = k;
            Arg = a;
            From = -1;
            To = -1;
        }
        public Op(OpKind k, int a, int from, int to)
        {
            Kind = k;
            Arg = a;
            From = from;
            To = to;
        }
    }
    private static readonly List<Op> _ops = new();    // the plan: batches and layer commands
    private static readonly List<Op> _fops = new();   // what is drawn: the plan minus covered content, static runs grouped

    /// <summary>Draw a display list into the current framebuffer (<paramref name="fbW"/>×<paramref name="fbH"/> device
    /// px). Batches are planned and the instances uploaded only when the list changed since the last submit; layers
    /// (group opacity, blur / drop-shadow filters, clip-path) render to offscreen targets and are composited.</summary>
    public static unsafe void Submit(DisplayList dl, int fbW, int fbH)
    {
        DrawCalls = 0;
        Instances = dl.Count;
        LayersReused = 0;
        var gl = Gfx.Ctx;
        if (gl == null || dl.Count == 0)
            return;
        EnsureGl();
        if (_gpuTime)
            GpuTimeBegin(gl);
        try
        {
            SubmitCore(dl, fbW, fbH, gl);
        }
        finally { if (_gpuTime) gl.EndQuery(QueryTarget.TimeElapsed); }
    }

    /// <summary>Env BDV_DOM_GPUTIME=1: the GPU time of the DOM pass (GL timer query, read 8 frames later), printed as a mean
    /// every 120 frames.</summary>
    private static readonly bool _gpuTime = Environment.GetEnvironmentVariable("BDV_DOM_GPUTIME") == "1";
    private static readonly uint[] _gpuQ = new uint[8];
    private static int _gpuQN, _gpuQCount;
    private static double _gpuQSum;

    private static void GpuTimeBegin(GfxContext gl)
    {
        int slot = _gpuQN++ % _gpuQ.Length;
        if (_gpuQ[slot] == 0)
            _gpuQ[slot] = gl.GenQuery();
        else
        {
            gl.GetQueryObject(_gpuQ[slot], QueryObjectParameterName.Result, out ulong ns);
            _gpuQSum += ns / 1e6;
            if (++_gpuQCount == 120)
            {
                Console.WriteLine($"[dom gpu] {_gpuQSum / _gpuQCount:0.000} ms a frame on the GPU (DOM pass)");
                _gpuQSum = 0;
                _gpuQCount = 0;
            }
        }
        gl.BeginQuery(QueryTarget.TimeElapsed, _gpuQ[slot]);
    }

    // diagnostics: BDV_DOM_FRAMELOG=1 — one line per submit (mode, damage, what was rendered, CPU ms of the submit)
    private static readonly bool _frameLog = Environment.GetEnvironmentVariable("BDV_DOM_FRAMELOG") == "1";
    private static readonly int[] _fl = new int[5];
    private static long _flT0;
    private static string _flBig = "";

    private static unsafe void SubmitCore(DisplayList dl, int fbW, int fbH, GfxContext gl)
    {
        if (_frameLog)
            _flT0 = System.Diagnostics.Stopwatch.GetTimestamp();
        long up = Prof.T();
        if (!ReferenceEquals(_planned, dl) || _plannedVersion != dl.Version)
        {
            // the GPU buffer holds the previous list: upload only what differs from it at the same index
            bool whole = _plannedVersion < 0 || dl.Count > _vboCapacity || _uploadedCount == 0 || !dl.Incremental || dl.BaseVersion != _plannedVersion;
            ValidateLayerCache(dl, chained: dl.Incremental && dl.BaseVersion == _plannedVersion && _plannedVersion >= 0);
            // [perf-dom] a copy of the planned list with layer composite alphas patched (Painter.PatchBuild): same instances at
            // the same indices, texture slots / atlas composites already assigned — the plan, ops and atlas stand as they are
            if (!(dl.PatchOnly && !whole && dl.Count == _uploadedCount))
            {
                Plan(dl);
                _coverFor = -1;
                _atlasDirty = true;   // [perf-dom] (the pre-pass renders only jobs whose place / content changed, AtlasPrePass)
            }
            else
                Prof.Count("gpu.planReused");
            gl.BindBuffer(BufferTargetARB.ArrayBuffer, _vbo);
            fixed (Inst* p = dl.Items)
            {
                if (dl.Count > _vboCapacity)
                {
                    _vboCapacity = Math.Max(dl.Count, _vboCapacity * 2);
                    gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(_vboCapacity * InstSize), null, BufferUsageARB.DynamicDraw);
                }
                if (whole)
                {
                    gl.BufferSubData(BufferTargetARB.ArrayBuffer, 0, (nuint)(dl.Count * InstSize), p);
                    UploadedInstances = dl.Count;
                }
                else if (dl.Changed.Count > 0)
                {
                    // one span covering the changes (each BufferSubData has a fixed driver cost)
                    int a = dl.Changed[0].start, e = Math.Min(dl.Changed[^1].end, dl.Count);
                    if (e > a)
                        gl.BufferSubData(BufferTargetARB.ArrayBuffer, a * InstSize, (nuint)((e - a) * InstSize), p + a);
                    UploadedInstances = Math.Max(0, e - a);
                }
                else
                    UploadedInstances = 0;
            }
            _uploadedCount = dl.Count;
            _planned = dl;
            _plannedVersion = dl.Version;
            Uploads++;
        }
        Prof.Add("gpu.planUpload", up);
        bool listChanged = !ReferenceEquals(_drawnList, dl) || _drawnVersion != dl.Version;
        _drawnList = dl;
        _drawnVersion = dl.Version;
        long pt = Prof.T();
        BdvEngine.Gui.UiDraw.Flush();   // anything the engine UI queued draws first
        var sh = _shader!;
        _curProg = null;
        // the target we were given (default framebuffer or the engine's offscreen one) and its viewport
        gl.GetInteger(GetPName.DrawFramebufferBinding, out int rootFbo);
        Span<int> vp = stackalloc int[4];
        gl.GetInteger(GetPName.Viewport, vp);
        int rvx = vp[0], rvy = vp[1], rvw = vp[2], rvh = vp[3];
        int realFbo = rootFbo, realVx = rvx, realVy = rvy, realVw = rvw, realVh = rvh;
        SetTarget(sh, fbW, fbH, 0, 0);
        GlyphAtlas.Bind(0);
        GradientLut.Bind(1);
        GlyphAtlas.BindGamma(10);
        bool depth = gl.IsEnabled(EnableCap.DepthTest), cull = gl.IsEnabled(EnableCap.CullFace), srgb = gl.IsEnabled(EnableCap.FramebufferSrgb);
        bool scissor = gl.IsEnabled(EnableCap.ScissorTest);
        if (depth)
            gl.Disable(EnableCap.DepthTest);
        if (cull)
            gl.Disable(EnableCap.CullFace);
        if (srgb)
            gl.Disable(EnableCap.FramebufferSrgb);
        if (scissor)
            gl.Disable(EnableCap.ScissorTest);
        gl.Enable(EnableCap.Blend);
        gl.BlendFuncSeparate(BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha, BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha);
        gl.BindVertexArray(_vao);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, _vbo);
        Prof.Add("gpu.state", pt);
        pt = Prof.T();
        // unused image units hold the gradient table (a sampler without a texture makes some drivers validate every draw)
        for (int s2 = 0; s2 < 6; s2++)
        {
            _bound[s2] = null;
            GradientLut.Bind(2 + s2);
        }
        Lbl("dom: root");
        _layers.Clear();
        _cacheFrame++;
        bool opsRebuilt = false;
        if (_coverFor != fbW * 65536 + fbH)
        {
            _coverFrom = OpaqueCover(dl, fbW, fbH);
            FinalizeOps(dl, fbW, fbH);
            MatchOps();
            _coverFor = fbW * 65536 + fbH;
            opsRebuilt = true;
        }
        // [perf-dom] also without a new list: a job's content can change in place (an opacity folded into one of its
        // primitives patched, a canvas / SVG texture re-rastered)
        if ((_atlasDirty || listChanged || _atlasHasTex) && AtlasSigs(dl))
        {
            // the layer atlas holds the contents of the leaf opacity layers of the planned list ([perf-dom] the ones the opaque
            // cover leaves visible, rendered again only where a job's place or content changed)
            Lbl("dom: atlas");
            AtlasPrePass(gl, sh);
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)rootFbo);
            gl.Viewport(rvx, rvy, (uint)rvw, (uint)rvh);
            SetTarget(sh, fbW, fbH, 0, 0);
            Lbl("dom: root");
        }
        _atlasDirty = false;
        // [perf-dom] what changed since the shown frame; a small change redraws only that into the retained root raster
        long dt0 = Prof.T();
        ComputeDamage(dl, fbW, fbH, listChanged, opsRebuilt);
        ChooseMode(gl, fbW, fbH, rvx, rvy, rvw, rvh);
        Prof.Add("gpu.damage", dt0);
        if (_dmgMode)
        {
            rootFbo = (int)_rootRt!.Fbo;
            rvx = 0;
            rvy = 0;
            rvw = fbW;
            rvh = fbH;
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)rootFbo);
            gl.Viewport(0, 0, (uint)fbW, (uint)fbH);
            SetTarget(sh, fbW, fbH, 0, 0);
            Prof.Count(_dmgPartial ? "gpu.damageFrames" : "gpu.damageFullFrames");
        }
        else
            Prof.Count("gpu.directFrames");
        var ops = _fops;
        int cutOp = _cutMode ? _cutOp : -1;
        for (int oi = 0; oi < ops.Count; oi++)
        {
            var op = ops[oi];
            if (oi == cutOp)
            {
                // [perf-pace] the base is drawn: its raster onto the target, then the overlays straight over it
                ScissorOff(gl);
                Lbl("dom: root copy");
                Layers.Present(gl, _rootRt!, 0, 0, _compositeEnd, null, (uint)realFbo, fbW, fbH, 0, 0, realVx, realVy, realVw, realVh, fetch: true);
                _rootValid = true;
                rootFbo = realFbo;
                rvx = realVx;
                rvy = realVy;
                rvw = realVw;
                rvh = realVh;
                gl.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)rootFbo);
                gl.Viewport(rvx, rvy, (uint)rvw, (uint)rvh);
                SetTarget(sh, fbW, fbH, 0, 0);
                _dmgMode = false;
                _dmgPartial = false;
                _curProg = null;
                gl.BindVertexArray(_vao);
                gl.BindBuffer(BufferTargetARB.ArrayBuffer, _vbo);
                gl.BlendFuncSeparate(BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha, BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha);
                Lbl("dom: overlays");
            }
            if (op.Kind == OpKind.Begin)
            {
                ref var bi0 = ref dl.Items[op.Arg];
                int lx = (int)bi0.RX, ly = (int)bi0.RY, lw = Math.Max(1, (int)bi0.RW), lh = Math.Max(1, (int)bi0.RH);
                int eo = _opMatch[oi];
                if (eo > oi && ResampleOk(dl, op.Arg, ops[eo].Arg, out var rp))
                {
                    DrawResampled(gl, sh, dl, oi, eo, rp, rootFbo, fbW, fbH, rvx, rvy, rvw, rvh);
                    oi = eo;
                    continue;
                }
                if (!_noLayerCache && eo > oi && FindCached(_layerCache, dl, op.Arg, ops[eo].Arg, lx, ly, lw, lh, true) is { } cl)
                {
                    // unchanged since it was rendered: put the kept (filtered) result back and skip its content
                    int ei = ops[eo].Arg;
                    Keep(_layerCache, cl, op.Arg);
                    // [dom-filter] a filter-graph layer keeps its source: only the chain re-runs when its parameters changed
                    if (cl.Src != null && dl.Aux[ei] is LayerEffect { Chain: { } fch })
                    {
                        fch.Refresh();
                        long key = fch.ParamKey();
                        if (key != cl.FxKey)
                        {
                            var rerun = FilterExec.Run(gl, cl.Src, lx, ly, fch);
                            if (cl.Rt != cl.Src)
                                Layers.Release(cl.Rt);
                            cl.Rt = rerun;
                            cl.FxKey = key;
                            Prof.Count("gpu.filterReruns");
                            _fl[2]++;
                        }
                    }
                    Present(gl, sh, cl.Rt, lx, ly, dl, ei, rootFbo, fbW, fbH, rvx, rvy, rvw, rvh);
                    LayersReused++;
                    Prof.Count("gpu.layersReused");
                    oi = eo;
                    continue;
                }
                var rt = Layers.Acquire(lw, lh);
                Lbl("dom: layer");
                _layers.Push((rt, lx, ly, op.Arg));
                gl.BindFramebuffer(FramebufferTarget.Framebuffer, rt.Fbo);
                gl.Viewport(0, 0, (uint)lw, (uint)lh);
                gl.ClearColor(0, 0, 0, 0);
                gl.Clear(ClearBufferMask.ColorBufferBit);
                SetTarget(sh, lw, lh, lx, ly);
                continue;
            }
            if (op.Kind == OpKind.End)
            {
                var (rt, lx, ly, begin) = _layers.Pop();
                var fx = dl.Aux[op.Arg] as LayerEffect;
                if (fx != null && (fx.Steps.Count > 0 || fx.Chain != null))
                    Lbl("dom: layer filter");
                var res = Layers.Filter(gl, rt, lx, ly, fx);
                Lbl(_layers.Count > 0 ? "dom: layer" : "dom: root");
                bool graph = fx?.Chain != null && res != rt;   // [dom-filter] its source is kept with the result
                if (res != rt && !graph)
                    Layers.Release(rt);
                Prof.Count("gpu.layersRendered");
                _fl[0]++;
                // keep the result for the next frames (re-rendered only when what it shows changes)
                bool keep = !_noLayerCache && Cacheable(dl, begin, op.Arg);
                if (keep)
                {
                    var snap = Snapshot(dl, begin, op.Arg, res, lx, ly, fx, CacheKind.Layer);
                    if (graph)
                    {
                        snap.Src = rt;
                        snap.FxKey = fx!.Chain!.ParamKey();
                    }
                    _fresh.Add(snap);
                }
                Present(gl, sh, res, lx, ly, dl, op.Arg, rootFbo, fbW, fbH, rvx, rvy, rvw, rvh);
                if (!keep)
                {
                    Layers.Release(res);
                    if (graph)
                        Layers.Release(rt);
                }
                continue;
            }
            if (op.Kind == OpKind.Group)
            {
                DrawGroup(gl, sh, dl, _groups[op.Arg], rootFbo, fbW, fbH, rvx, rvy, rvw, rvh);
                continue;
            }
            if (op.Kind == OpKind.NodeRun)
            {
                long nt = Prof.T();
                DrawNodeRun(gl, sh, dl, _nodeRuns[op.Arg], rootFbo, fbW, fbH, rvx, rvy, rvw, rvh);   // [scroll]
                Prof.Add("gpu.nodeRunDraw", nt);
                continue;
            }
            if (op.Kind == OpKind.Backdrop)
            {
                if (_dmgMode && _layers.Count == 0)
                {
                    var bb = Damage.BoundsOf(in dl.Items[op.Arg]);
                    foreach (var r in _dmg.Rects)
                    if (r.Intersects(bb))
                    {
                        ScissorOn(gl, r);
                        DrawBackdrop(gl, sh, dl, op.Arg, rootFbo, fbW, fbH, rvx, rvy);
                    }
                    ScissorOff(gl);
                }
                else
                    DrawBackdrop(gl, sh, dl, op.Arg, rootFbo, fbW, fbH, rvx, rvy);
                continue;
            }
            if (_dmgMode && _layers.Count == 0)
            {
                var ob = _fopBox[oi];
                foreach (var r in _dmg.Rects)
                if (r.Intersects(ob))
                {
                    ScissorOn(gl, r);
                    DrawBatch(gl, _batches[op.Arg], op.From, op.To);
                }
                ScissorOff(gl);
            }
            else
                DrawBatch(gl, _batches[op.Arg], op.From, op.To);
        }
        while (_layers.Count > 0)
            Layers.Release(_layers.Pop().rt);   // unbalanced list: never expected
        if (_layerLog && ++_layerLogN % 120 == 0)
            Console.WriteLine($"[dom layers] submit {_layerLogN}: {LayersReused} reused, {_fresh.Count} rendered (kept), {_layerCache.Count} kept before; groups {_groupCount} ({_freshGroups.Count} rastered, {_groupCache.Count} kept before); resampled: {_freshRasters.Count} rastered, {_rasterCache.Count} kept before");
        EndCacheFrame();
        if (_dmgMode)
        {
            // [perf-dom] the retained root raster (now this frame's image) onto the target: one exact 1:1 copy
            // (a texel-exact composite: the raster is opaque — the cover — so source-over writes it unchanged; it joins the
            // target's render pass instead of a separate copy)
            ScissorOff(gl);
            Lbl("dom: root copy");
            Layers.Present(gl, _rootRt!, 0, 0, _compositeEnd, null, (uint)realFbo, fbW, fbH, 0, 0, realVx, realVy, realVw, realVh, fetch: true);
            _rootValid = true;
            if (PaintFlash && _dmgPartial)
            {
                // diagnostics (Chrome's paint flashing): the damage rects outlined on the target (not in the kept raster)
                gl.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)realFbo);
                gl.Viewport(realVx, realVy, (uint)realVw, (uint)realVh);
                gl.ClearColor(1, 0, 1, 1);
                foreach (var r in _dmg.Rects)
                {
                    int t = 3, w = r.X1 - r.X0, h = r.Y1 - r.Y0, gy = fbH - r.Y1;
                    ScissorRaw(gl, realVx + r.X0, realVy + gy + h - t, w, t);
                    gl.Clear(ClearBufferMask.ColorBufferBit);
                    ScissorRaw(gl, realVx + r.X0, realVy + gy, w, t);
                    gl.Clear(ClearBufferMask.ColorBufferBit);
                    ScissorRaw(gl, realVx + r.X0, realVy + gy, t, h);
                    gl.Clear(ClearBufferMask.ColorBufferBit);
                    ScissorRaw(gl, realVx + r.X1 - t, realVy + gy, t, h);
                    gl.Clear(ClearBufferMask.ColorBufferBit);
                }
                ScissorOff(gl);
                gl.ClearColor(0, 0, 0, 0);
            }
            rootFbo = realFbo;
            rvx = realVx;
            rvy = realVy;
            rvw = realVw;
            rvh = realVh;
        }
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)rootFbo);
        gl.Viewport(rvx, rvy, (uint)rvw, (uint)rvh);
        BdvEngine.Graphics.GpuPassTimes.LaneEnd();
        Prof.Add("gpu.draw", pt);
        if (_frameLog)
        {
            double now = System.Diagnostics.Stopwatch.GetTimestamp() * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            Console.WriteLine($"[framelog] t {now:0.0} f {DOM.Frame} {(_cutMode ? "cut" : _dmgMode ? (_dmgPartial ? "partial" : "whole") : "direct")} area {(_dmg.Full ? 100 : 100.0 * _dmg.Area / Math.Max(1L, (long)fbW * fbH)):0} layers {_fl[0]} groups {_fl[1]} reruns {_fl[2]} patched {_fl[3]} atlas {_fl[4]} cut {_cutInst}/{_cutOp}/{dl.Count} cover {_coverFrom} hot {_tailHot} cpu {(System.Diagnostics.Stopwatch.GetTimestamp() - _flT0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency:0.00} tiles {_tilesRastered}/{_tilesPatched}/{_tilesShown} up {UploadedInstances} big {_flBig}");
            Array.Clear(_fl);
            _tilesRastered = _tilesPatched = _tilesShown = 0;
        }
        gl.ActiveTexture(TextureUnit.Texture0);
        gl.BindVertexArray(0);
        gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        if (depth)
            gl.Enable(EnableCap.DepthTest);
        if (cull)
            gl.Enable(EnableCap.CullFace);
        if (srgb)
            gl.Enable(EnableCap.FramebufferSrgb);
        if (scissor)
            gl.Enable(EnableCap.ScissorTest);
        Layers.Trim();
        Lbl("(after dom)");
    }

    private static readonly Stack<(Layers.Rt rt, int x, int y, int begin)> _layers = new();

    /// <summary>[perf-dom] BDV_GPU_PASSES=1: label the passes that follow (GPU ms per DOM pass kind in the bench report).</summary>
    internal static void Lbl(string label)
    {
        if (Rhi.RhiGl.PassLabels)
            Gfx.Rhi?.SetPassLabel(label);
        if (BdvEngine.Graphics.GpuPassTimes.Lanes)
            BdvEngine.Graphics.GpuPassTimes.Lane(label);   // [scroll] BDV_GPUTIME=3: the DOM's passes timed one after the other
    }

    // ── [perf-dom] the retained root raster and damage rects (Chrome's partial raster + damage-limited redraw) ──
    //
    // When the page paints an opaque full-target fill at root level (the opaque cover: MOTHLIGHT's desktop, any page with
    // an opaque background), its image is kept in an RGBA8 root raster the size of the target. Each frame the damage
    // (Damage.cs: what differs from the shown frame) is redrawn into it — every root-level draw / composite under a scissor
    // per damage rect, draws that touch no rect skipped — and the raster is copied 1:1 onto the target. Pixels are those
    // of drawing everything directly (each pixel is a function of the instances covering it, drawn in the same order; the
    // cover makes the raster opaque, so the copy is exact). Damage over half the target, no cover, a viewport that is not
    // the whole target, BDV_DOM_EXACT / BDV_DOM_FULLPAINT / BDV_DOM_NORETAIN=1: everything is drawn directly as before
    // (the raster is then stale and the next retained frame redraws it whole). A static-run raster changed only inside the
    // damage is patched in place (Clear + redraw under the scissor) instead of re-rastered.

    private static Layers.Rt? _rootRt;
    private static bool _rootValid, _dmgMode, _dmgPartial;
    private static int _dmgFbH, _directRun, _bigRun, _bigLogs;
    private static DisplayList? _drawnList;
    private static int _drawnVersion = -1;
    private static Damage.RectSet _dmg = new();
    // [perf-pace] the overlay cut (Damage.CutOf): the damage below it, whether anything at / above it changed, the first op
    // drawn over the base raster, and how the root raster was last drawn (everything, or the base below a cut)
    private static Damage.RectSet _dmgBase = new();
    private static int _cutHint = int.MaxValue;
    private static bool _tailChanged, _cutMode, _rootIsCut;
    private static int _cutInst = int.MaxValue, _cutOp = -1, _shownCutInst = int.MaxValue, _rootCutIdx = -1, _tailHot;
    /// <summary>[perf-pace] Env BDV_DOM_NOCUT=1: full-screen overlays are not drawn over a base raster (A/B).</summary>
    private static readonly bool _noCut = Environment.GetEnvironmentVariable("BDV_DOM_NOCUT") == "1";

    /// <summary>[perf-pace] Damage found at submit for instance <paramref name="i"/> of the list being drawn.</summary>
    private static void Dyn(int i, in Damage.Box r)
    {
        _dmg.Add(r);
        if (i < _cutInst)
            _dmgBase.Add(r);
        else
            _tailChanged = true;
    }
    private static readonly List<Damage.Box> _fopBox = new();
    private static readonly List<(Damage.Box box, int first, int last)> _curGroups = new();
    private static List<(Damage.Box box, int first, int last)> _shownGroups = new(), _spareGroups = new();
    private static Dictionary<Texture, long> _shownStamps = new(), _nextStamps = new();
    private static Dictionary<Canvas2D, int> _shownMasks = new(), _nextMasks = new();
    private static Dictionary<FilterChain, long> _shownChains = new(), _nextChains = new();
    private static int _shownGlyph = -1, _shownLut = -1, _shownW, _shownH;
    private static Dictionary<ulong, (int ax, int ay, int aw, int ah)> _shownAtlas = new(), _nextAtlas = new();
    // per planned list: textured instances, layer ends with a mask / an SVG filter graph, backdrop-filters
    private static readonly List<int> _texIdx = new(), _fxIdx = new(), _bdIdx = new();
    private static bool _scOn;
    private static Damage.Box _scBox;
    /// <summary>Env BDV_DOM_PAINTFLASH=1: outline each frame's damage rects on screen (diagnostics, like Chrome's paint flashing).</summary>
    internal static readonly bool PaintFlash = Environment.GetEnvironmentVariable("BDV_DOM_PAINTFLASH") == "1";
    /// <summary>Env BDV_DOM_NORETAIN=1: no retained root raster (A/B).</summary>
    internal static readonly bool NoRetain = Environment.GetEnvironmentVariable("BDV_DOM_NORETAIN") == "1";
    private static int _dmgLogN;
    private static long _dmgLogArea, _dmgLogFrames, _dmgLogPartial, _dmgLogRects;

    /// <summary>Scissor to a damage rect (device px; GL's bottom-left origin in the root target).</summary>
    private static void ScissorOn(GfxContext gl, in Damage.Box r)
    {
        _scOn = true;
        _scBox = r;
        gl.Enable(EnableCap.ScissorTest);
        gl.Scissor(r.X0, _dmgFbH - r.Y1, (uint)(r.X1 - r.X0), (uint)(r.Y1 - r.Y0));
    }

    /// <summary>Scissor in a target's own GL pixels (not restored by <see cref="ScissorRestore"/>).</summary>
    private static void ScissorRaw(GfxContext gl, int x, int y, int w, int h)
    {
        _scOn = false;
        gl.Enable(EnableCap.ScissorTest);
        gl.Scissor(x, y, (uint)w, (uint)h);
    }

    private static void ScissorOff(GfxContext gl)
    {
        _scOn = false;
        gl.Disable(EnableCap.ScissorTest);
    }

    /// <summary>A composite that blits / filters on the way (blend backdrop, backdrop-filter) turned the scissor off: on
    /// again before it draws into the root target.</summary>
    internal static void ScissorRestore(GfxContext gl)
    {
        if (!_scOn)
            return;
        gl.Enable(EnableCap.ScissorTest);
        gl.Scissor(_scBox.X0, _dmgFbH - _scBox.Y1, (uint)(_scBox.X1 - _scBox.X0), (uint)(_scBox.Y1 - _scBox.Y0));
    }

    /// <summary>The kept raster of the same static run in the shown frame — same rect, its first and last instance at the
    /// positions this run's start from (so every unchanged instance is in it as before) — not used yet this frame.</summary>
    private static CachedLayer? FindSameGroup(Group g)
    {
        int s0 = Damage.ShownIndexOf(g.Start), s1 = Damage.ShownIndexOf(g.End - 1);
        if (s0 < 0 || s1 < 0)
            return null;
        foreach (var c in _groupCache.Values)
            if (c.Seen != _cacheFrame && c.Key + 1 == s0 && c.Key + c.N == s1 && c.X == g.X && c.Y == g.Y && c.W == g.W && c.H == g.H && c.Rt != null && c.Rt.Hdr == _groupHdr)
                return c;
        return null;
    }

    /// <summary>Is the root-level run <paramref name="g"/> of this list the run <paramref name="s"/> of the shown one?</summary>
    private static bool SameRun((Damage.Box box, int first, int last) g, (Damage.Box box, int first, int last) s)
        => g.box.X0 == s.box.X0 && g.box.Y0 == s.box.Y0 && g.box.X1 == s.box.X1 && g.box.Y1 == s.box.Y1
        && Damage.ShownIndexOf(g.first) == s.first && Damage.ShownIndexOf(g.last) == s.last;

    /// <summary>The damage of this submit against the shown frame: the painter's (pending since the last submit) + what
    /// changed without a new list (texture stamps, masks, SVG filter parameters, static-run structure) + backdrop reach.</summary>
    private static void ComputeDamage(DisplayList dl, int fbW, int fbH, bool listChanged, bool opsRebuilt)
    {
        _dmg.Reset(fbW, fbH);
        _dmgBase.Reset(fbW, fbH);
        var pend = Damage.Pending;
        if (pend.Full || Damage.ChainVersion != dl.Version || GlyphAtlas.Generation != _shownGlyph || GradientLut.Generation != _shownLut
            || fbW != _shownW || fbH != _shownH || Painter.DebugFullRepaint)
        {
            _dmg.Full = true;
            _dmgBase.Full = true;
            _tailChanged = true;
            if (!pend.Full)
                Damage.Why(Damage.ChainVersion != dl.Version ? "submit chain" : "tables / size at submit");
        }
        else
        {
            foreach (var r in pend.Rects)
                _dmg.Add(r);
            if (Damage.PendingBase.Full)
                _dmgBase.Full = true;
            else
            foreach (var r in Damage.PendingBase.Rects)
                _dmgBase.Add(r);
            _tailChanged = Damage.PendingTail;
        }
        Damage.Submitted(dl, fbW, fbH);
        _shownGlyph = GlyphAtlas.Generation;
        _shownLut = GradientLut.Generation;
        _shownW = fbW;
        _shownH = fbH;
        // textures whose pixels changed (canvas uploads, GPU canvases' content stamps; no stamp: every frame)
        _nextStamps.Clear();
        _nextRuns.Clear();
        bool hotFlip = false;
        foreach (int i in _texIdx)
        {
            var t = dl.Tex[i];
            if (t == null || ReferenceEquals(t, _atlasTex))
                continue;
            long st = TextureCache.StampOf(t);
            bool same = st >= 0 && _shownStamps.TryGetValue(t, out long o) && o == st;
            if (_nextStamps.TryAdd(t, st))
            {
                int run = _texRuns.TryGetValue(t, out int r0) ? r0 : 0, nr = same ? 0 : Math.Min(run + 1, 1000);
                _nextRuns[t] = nr;
                if ((run >= HotFrames) != (nr >= HotFrames))
                    hotFlip = true;
            }
            if (!same)
            {
                {
                    var tr = Damage.RectOf(dl, i);
                    if (Damage.Log)
                        Damage.Note(tr, dl, i, "texture");
                    Dyn(i, tr);
                }
                // a kept layer / static-run raster valid "at its index" was checked against the list only: one that shows
                // this texture must compare its content (texture stamps) again — the pixels changed without a new list
                // (a canvas / an <svg> re-rastered in place, a GPU canvas)
                Unindex(_layerCache, i);
                Unindex(_groupCache, i);
            }
        }
        (_shownStamps, _nextStamps) = (_nextStamps, _shownStamps);
        (_texRuns, _nextRuns) = (_nextRuns, _texRuns);
        if (hotFlip && _hotCanvas && !Exact)
            _coverFor = -1;   // the static runs are split differently from the next submit on
        // layers whose mask raster / SVG filter parameters changed (no new instances)
        _nextMasks.Clear();
        _nextChains.Clear();
        foreach (int i in _fxIdx)
        {
            if (dl.Aux[i] is not LayerEffect fe)
                continue;
            bool same = true;
            if (fe.Mask is { } m)
            {
                int v = m.ContentVersion;
                same &= _shownMasks.TryGetValue(m, out int ov) && ov == v;
                _nextMasks[m] = v;
            }
            if (fe.Chain is { } ch)
            {
                ch.Refresh();
                long k = ch.ParamKey();
                same &= _shownChains.TryGetValue(ch, out long ok) && ok == k;
                _nextChains[ch] = k;
            }
            if (!same)
            {
                var er = Damage.RectOf(dl, i);
                if (Damage.Log)
                    Damage.Note(er, dl, i, "effect");
                Dyn(i, er);
            }
        }
        (_shownMasks, _nextMasks) = (_nextMasks, _shownMasks);
        (_shownChains, _nextChains) = (_nextChains, _shownChains);
        // static runs whose structure changed: their pixels move between a raster and direct drawing (±1 level); leaf
        // opacity layers packed elsewhere in the layer atlas: the gradient dither follows the atlas pixel grid (±1 level)
        if (listChanged || opsRebuilt)
        {
            _nextAtlas.Clear();
            foreach (var job in _jobs)
            {
                ulong key = dl.Hash[job.Begin] * 0x9E3779B97F4A7C15UL ^ dl.Hash[job.End];
                var place = (job.AX, job.AY, _atlasW, _atlasH);
                _nextAtlas[key] = place;
                if (!(_shownAtlas.TryGetValue(key, out var old) && old == place))
                    Dyn(job.End, Damage.RectOf(dl, job.End));
            }
            (_shownAtlas, _nextAtlas) = (_nextAtlas, _shownAtlas);
            {
                foreach (var g in _curGroups)
                {
                    bool found = false;
                    foreach (var sg in _shownGroups)
                    if (SameRun(g, sg))
                    {
                        found = true;
                        break;
                    }
                    if (!found)
                        Dyn(g.first, g.box);
                }
                foreach (var sg in _shownGroups)
                {
                    bool found = false;
                    foreach (var g in _curGroups)
                    if (SameRun(g, sg))
                    {
                        found = true;
                        break;
                    }
                    if (!found)
                    {
                        _dmg.Add(sg.box);
                        if (sg.first < _shownCutInst)
                            _dmgBase.Add(sg.box);
                        else
                            _tailChanged = true;
                    }
                }
            }
            _spareGroups.Clear();
            _spareGroups.AddRange(_curGroups);
            (_shownGroups, _spareGroups) = (_spareGroups, _shownGroups);
        }
        Spread(_dmg);
        Spread(_dmgBase);
        _shownCutInst = _cutInst;
    }

    private static void Spread(Damage.RectSet set)
    {
        var dl = _drawnList!;
        // backdrop-filters read what is under them (+ the blur's reach): all of it is redrawn when any of it is
        for (int pass = 0; pass < 4 && !set.Full && _bdIdx.Count > 0; pass++)
        {
            bool grew = false;
            foreach (int i in _bdIdx)
            {
                if (dl.Aux[i] is not BackdropEffect bf)
                    continue;
                var bb = Damage.BoundsOf(in dl.Items[i]);
                int m = (int)MathF.Ceiling(bf.Sigma * 3) + 2;
                var read = new Damage.Box(bb.X0 - m, bb.Y0 - m, bb.X1 + m, bb.Y1 + m).Intersect(set.Clip);
                if (read.Empty || !set.Intersects(read))
                    continue;
                bool inside = false;
                foreach (var r in set.Rects)
                if (r.Contains(read))
                {
                    inside = true;
                    break;
                }
                if (inside)
                    continue;
                set.Add(read);
                grew = true;
            }
            if (!grew)
                break;
            if (pass == 3)
                set.Full = true;
        }
    }

    /// <summary>[perf-dom] Env BDV_DOM_NOGROUPPATCH=1: a static run changed inside the damage is re-rastered whole (A/B).</summary>
    private static readonly bool _noGroupPatch = Environment.GetEnvironmentVariable("BDV_DOM_NOGROUPPATCH") == "1";

    private static void Unindex(Dictionary<int, CachedLayer> cache, int i)
    {
        foreach (var (k, cl) in cache)
        if (cl.IndexValid && i > k && i <= k + cl.N)
            cl.IndexValid = false;
    }

    /// <summary>Big damage this many submits in a row: drawn directly (debug: settable at run time).</summary>
    internal static int DirectAfter = 30;

    /// <summary>Retained (damage) or direct drawing for this submit.</summary>
    private static void ChooseMode(GfxContext gl, int fbW, int fbH, int rvx, int rvy, int rvw, int rvh)
    {
        long fbArea = (long)fbW * fbH;
        bool eligible = !Exact && !NoRetain && !Painter.DebugFullRepaint && _coverFrom >= 0 && rvx == 0 && rvy == 0 && rvw == fbW && rvh == fbH && fbW > 0 && fbH > 0;
        // [perf-pace] full-screen overlays at the end of the list that keep changing (film grain, flicker): the root raster
        // holds what is under them (damaged only by changes there) and they are drawn over its copy every frame — Chrome's
        // composited overlay layers. Otherwise every overlay change redraws the whole page in one burst (paced frames
        // then miss the vsync while the GPU idles between bursts).
        if (_tailChanged)
            _tailHot = 120;
        else if (_tailHot > 0)
            _tailHot--;
        bool useCut = eligible && _cutOp > 0 && _tailHot > 0;
        if (useCut)
            (_dmg, _dmgBase) = (_dmgBase, _dmg);
        long area = _dmg.Full ? fbArea : _dmg.Area;
        bool small = area * 2 < fbArea;
        if (eligible && !_dmg.Full && !small)
        {
            Damage.Why("area > 50%");
            if (Damage.Log && _bigLogs++ < 12)
                Console.WriteLine($"[dom damage] big: {string.Join(" ", _dmg.Rects)}; largest: {Damage.BigWhat}");
        }
        _flBig = Damage.BigWhat;
        Damage.BigArea = 0;
        Damage.BigWhat = "";
        // a big change now and then is drawn whole into the raster (it stays valid: the next small change is cheap again);
        // big changes frame after frame (a full-screen animated canvas, a scrolling page) are drawn directly
        _bigRun = small ? 0 : _bigRun + 1;
        _dmgMode = eligible && (small || _bigRun < DirectAfter);
        _dmgPartial = false;
        if (_dmgMode)
        {
            if (!small)
                _rootValid = false;   // (drawn whole)
            if (_rootRt == null || _rootRt.W != fbW || _rootRt.H != fbH)
            {
                if (_rootRt != null)
                    Layers.Release(_rootRt);
                _rootRt = Layers.Acquire(fbW, fbH);
                _rootValid = false;
            }
            _dmgFbH = fbH;
            _directRun = 0;
            if (useCut != _rootIsCut || (useCut && Damage.ShownIndexOf(_cutInst) != _rootCutIdx))
                _rootValid = false;   // the raster holds the other image
            _cutMode = useCut;
            _rootIsCut = useCut;
            _rootCutIdx = _cutInst;
            if (!_rootValid)
            {
                _dmg.Reset(fbW, fbH);
                _dmg.Rects.Add(_dmg.Clip);
            }   // the raster is stale: draw it whole once
            else
                _dmgPartial = true;
        }
        else
        {
            _rootValid = false;
            _cutMode = false;
            // a page drawn directly for a while gives its raster back
            if (_rootRt != null && ++_directRun > 300)
            {
                Layers.Release(_rootRt);
                _rootRt = null;
            }
        }
        if (Damage.Log)
        {
            _dmgLogFrames++;
            if (_dmgPartial)
            {
                _dmgLogPartial++;
                _dmgLogArea += _dmg.Area;
                _dmgLogRects += _dmg.Rects.Count;
            }
            if (++_dmgLogN % 120 == 0)
            {
                Console.WriteLine($"[dom damage] {_dmgLogN}: partial {_dmgLogPartial}/{_dmgLogFrames} frames, mean {(_dmgLogPartial > 0 ? 100.0 * _dmgLogArea / _dmgLogPartial / fbArea : 0):0.0}% of the target in {(_dmgLogPartial > 0 ? (double)_dmgLogRects / _dmgLogPartial : 0):0.0} rects; now {(_dmgMode ? (_dmgPartial ? "partial" : "whole") : "direct")} {(_dmg.Full ? "full" : string.Join(" ", _dmg.Rects))} (cover {_coverFrom})");
                if (Damage.FullReasons.Count > 0)
                    Console.WriteLine("[dom damage] whole-target damage: " + string.Join(", ", Damage.FullReasons.Select(kv => $"{kv.Key} ×{kv.Value}")));
                Damage.FullReasons.Clear();
                _dmgLogArea = _dmgLogFrames = _dmgLogPartial = _dmgLogRects = 0;
            }
        }
    }

    /// <summary>[backdrop] A backdrop-filter command: read the current target (or, for a box that is its own layer root, the
    /// target under its layer), filter, draw into the current target; then restore the instanced pipeline.</summary>
    private static void DrawBackdrop(GfxContext gl, Shader sh, DisplayList dl, int i, int rootFbo, int fbW, int fbH, int rvx, int rvy)
    {
        if (dl.Aux[i] is not BackdropEffect fx)
            return;
        (uint fbo, int w, int h, int ox, int oy, int vx, int vy) Target(int depth)
        {
            // depth 0 = the current target (top of the layer stack, else the root), 1 = the one under it, …
            int k = 0;
            foreach (var (rt, lx, ly, _) in _layers)
            {
                if (k++ == depth)
                    return (rt.Fbo, rt.W, rt.H, lx, ly, 0, 0);
            }
            return ((uint)rootFbo, fbW, fbH, 0, 0, rvx, rvy);
        }
        var dst = Target(0);
        var src = fx.ReadParent && _layers.Count > 0 ? Target(1) : dst;
        Layers.Backdrop(gl, dl.Items[i], fx, dst.fbo, dst.w, dst.h, dst.ox, dst.oy, dst.vx, dst.vy, src.fbo, src.w, src.h, src.ox, src.oy, src.vx, src.vy);
        SetTarget(sh, dst.w, dst.h, dst.ox, dst.oy);
        _curProg = null;
        gl.BindVertexArray(_vao);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, _vbo);
        gl.BlendFuncSeparate(BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha, BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha);
        DrawCalls++;
        Prof.Count("gpu.backdrops");
    }

    // ── layer result cache: a layer's filtered offscreen result is kept while what it shows is unchanged ──
    //
    // A layer's offscreen result (its content with its blur / drop-shadow steps applied — what Layers.Filter returns;
    // opacity, clip-path and the clip are applied when it is composited, so they are not part of it) is a function of:
    // the instances strictly inside its begin..end commands (device-space geometry, colours, glyph / gradient / image
    // coordinates, nested layers' commands), the textures they sample (and their pixels), nested layers' effects, the
    // layer's device rect, its filter steps, the glyph atlas and gradient table generations. A kept result is reused
    // when all of these are what they were when it was rendered:
    //  · fast path — the display list was built incrementally from the one the result is known valid for and none of
    //    the layer's instances changed there (no Changed range touches begin..end);
    //  · content path — otherwise the instances, texture upload stamps, colour matrices, nested effects and steps are
    //    compared with a snapshot taken at render time (the list changes every frame while anything on the page
    //    animates; a title re-emitted with the same glyphs every frame must not be re-blurred).
    // Layers sampling a texture whose pixels can change without a repaint (a WebGL canvas' drawing buffer) are never kept.

    private sealed class CachedLayer
    {
        public Layers.Rt Rt = null!;
        public int X, Y, W, H, Seen;
        /// <summary>Begin index in the list the result is known valid for (the dictionary key), and in the list being
        /// drawn once seen there.</summary>
        public int Key, NewKey;
        /// <summary>Valid at <see cref="Key"/> of the current list without a content comparison.</summary>
        public bool IndexValid;
        // snapshot of begin + 1 .. end − 1 when rendered
        public int N;
        public Inst[] Items = Array.Empty<Inst>();
        public Texture?[] Tex = Array.Empty<Texture?>();
        public long[] TexStamp = Array.Empty<long>();
        public float[]?[] Filt = Array.Empty<float[]?>();
        public object?[] Aux = Array.Empty<object?>();
        public int[] AuxVer = Array.Empty<int>();
        public (float dx, float dy, float sigma, uint color, bool shadow)[] Steps = Array.Empty<(float, float, float, uint, bool)>();
        public int GlyphGen, LutGen, AtlasW, AtlasH;
        // [dom-filter] a filter-graph layer: its unfiltered content (the chain re-runs on it when only its parameters change),
        // the parameter key of the result, and the chains of nested filter-graph layers with their keys at render time
        public Layers.Rt? Src;
        public long FxKey;
        public List<(FilterChain chain, long key)>? Nested;
        // resampled layers: the raster scale and each instance's matrix in raster space
        public float RScale;
        public float[] Mr = Array.Empty<float>();
    }
    private static readonly Dictionary<int, CachedLayer> _layerCache = new();   // by the begin instance index
    private static readonly Dictionary<int, CachedLayer> _groupCache = new();   // static-run rasters, by the run's first index − 1
    private static readonly Dictionary<int, CachedLayer> _rasterCache = new();  // resampled layers' rasters, by the begin index
    private static readonly List<CachedLayer> _freshRasters = new();
    private static readonly List<CachedLayer> _fresh = new(), _freshGroups = new(), _keptScratch = new(), _spare = new();
    private enum CacheKind
    {
        Layer, Group
    }
    private static int _cacheFrame;
    private static int[] _opMatch = new int[64];
    private static readonly Stack<int> _opStack = new();
    /// <summary>Layers composited from the cache in the last submit (diagnostics).</summary>
    public static int LayersReused;

    private static readonly bool _noLayerCache = Environment.GetEnvironmentVariable("BDV_DOM_NOLAYERCACHE") == "1";
    /// <summary>BDV_DOM_LAYERLOG=1: every 120th submit prints how many layers came from the cache / were rendered.</summary>
    private static readonly bool _layerLog = Environment.GetEnvironmentVariable("BDV_DOM_LAYERLOG") == "1";
    private static int _layerLogN;

    /// <summary>A new list is about to be drawn: which kept layers are still valid at their index without a comparison
    /// (the list was built from the one they are valid for, and nothing in their begin..end range changed).</summary>
    private static void ValidateLayerCache(DisplayList dl, bool chained)
    {
        foreach (var (k, cl) in _groupCache)
        {
            // a run raster is valid at its index when nothing in its range changed
            bool ok = chained && k + cl.N < dl.Count;
            if (ok)
            foreach (var (a, b) in dl.Changed)
            if (a <= k + cl.N && b > k + 1)
            {
                ok = false;
                break;
            }
            cl.IndexValid = ok;
        }
        if (_layerCache.Count == 0)
            return;
        foreach (var (k, cl) in _layerCache)
        {
            bool ok = chained && k < dl.Count && dl.Items[k].Kind == KLayerBegin;
            if (ok)
            {
                int e = k + (int)dl.Items[k].Extra;
                ok = e == k + cl.N + 1 && e < dl.Count && dl.Items[e].Kind == KLayerEnd;
                if (ok)
                foreach (var (a, b) in dl.Changed)
                if (a <= e && b > k)
                {
                    ok = false;
                    break;
                }
            }
            cl.IndexValid = ok;
        }
    }

    /// <summary>A kept result for the layer begin..end of <paramref name="dl"/> at device rect (x, y, w, h), or null.</summary>
    private static CachedLayer? FindCached(Dictionary<int, CachedLayer> cache, DisplayList dl, int begin, int end, int x, int y, int w, int h, bool steps)
    {
        if (cache.Count == 0)
            return null;
        int n = end - begin - 1;
        if (cache.TryGetValue(begin, out var cl) && cl.Seen != _cacheFrame && cl.W == w && cl.H == h && cl.N == n)
        {
            if (cl.X == x && cl.Y == y)
            {
                if (cl.IndexValid && NestedCurrent(cl))
                    return cl;
                if (SameContent(cl, dl, begin, end, steps))
                {
                    Prof.Count("gpu.layersContentHits");
                    return cl;
                }
            }
            else if (Moved(cl, dl, begin, end, x, y, steps))
                return cl;
        }
        // the layer may have moved in the list (instances added / removed before it)
        foreach (var c in cache.Values)
        {
            if (c == cl || c.Seen == _cacheFrame || c.W != w || c.H != h || c.N != n)
                continue;
            if (c.X == x && c.Y == y ? SameContent(c, dl, begin, end, steps) : Moved(c, dl, begin, end, x, y, steps))
            {
                Prof.Count("gpu.layersContentHits");
                return c;
            }
        }
        return null;
    }

    // ── [perf-dom] translated reuse: a kept raster whose content only moved by whole device pixels ──
    //
    // A page that scrolls (or a box that slides by an integer offset) moves every instance of its layers and static runs
    // by the same device offset; the offscreen result of a layer is drawn relative to its integer device rect, so content
    // moved by exactly the rect's offset renders the same pixels there (filters included: blur / drop-shadow steps are
    // relative). Such a layer is composited from its kept result at the new position instead of being re-rendered — the
    // drop-shadowed symbols of a slot machine no longer re-blur on every scroll frame. An instance matches when it equals
    // the kept one moved by the offset: its device-space fields (the rect origin and the paint origins of its kind —
    // image tile / gradient area origin, shadow cutout, gradient-text tile — or, under a transform, the matrix translation)
    // moved by it and everything else equal; its clip moved too, or cuts nothing of the layer in either frame (the
    // viewport clip of a scroller the layer sits inside). Anything else falls back to rendering the layer.

    /// <summary>Env BDV_DOM_NOSHIFTREUSE=1: kept layers / static runs are reused only at the same device position (A/B;
    /// settable at run time for in-process comparisons).</summary>
    internal static bool NoShiftReuse = Environment.GetEnvironmentVariable("BDV_DOM_NOSHIFTREUSE") == "1";

    /// <summary>Does begin..end show what <paramref name="c"/> was rendered from, moved to device (x, y)? Then the kept
    /// snapshot is moved there too (the next frame compares against this one).</summary>
    private static bool Moved(CachedLayer c, DisplayList dl, int begin, int end, int x, int y, bool steps)
    {
        if (NoShiftReuse || Exact)
            return false;
        int n = end - begin - 1;
        if (c.N != n || c.GlyphGen != GlyphAtlas.Generation || c.LutGen != GradientLut.Generation || c.AtlasW != _atlasW || c.AtlasH != _atlasH)
            return false;
        if (steps && !SameSteps(c.Steps, dl.Aux[end] as LayerEffect))
            return false;
        float dx = x - c.X, dy = y - c.Y;
        var oldBox = new Damage.Box(c.X, c.Y, c.X + c.W, c.Y + c.H);
        var newBox = new Damage.Box(x, y, x + c.W, y + c.H);
        var items = dl.Items;
        for (int i = 0; i < n; i++)
        {
            int j = begin + 1 + i;
            // atlas-packed leaf layers sample the layer atlas at their own place: only identical instances match there
            var t = dl.Tex[j];
            if (!ReferenceEquals(t, c.Tex[i]) || ReferenceEquals(t, _atlasTex))
                return false;
            if (t != null && TextureCache.StampOf(t) != c.TexStamp[i])
                return false;
            if (!MovedInst(in items[j], in c.Items[i], dx, dy, in oldBox, in newBox))
                return false;
            var f = dl.Filt[j];
            if (f != null || c.Filt[i] != null)
            {
                if (f == null || c.Filt[i] == null || !f.AsSpan().SequenceEqual(c.Filt[i]))
                    return false;
            }
            // nested effects: the same objects (a mask / filter graph sits in device space: re-rendered when moved)
            var a = dl.Aux[j];
            if (!ReferenceEquals(a, c.Aux[i]))
                return false;
            if (a is LayerEffect fe && (fe.Mask != null || fe.Chain != null || EffectVersion(fe) != c.AuxVer[i]))
                return false;
        }
        Array.Copy(dl.Items, begin + 1, c.Items, 0, n);
        c.X = x;
        c.Y = y;
        Prof.Count("gpu.layersMovedHits");
        return true;
    }

    private static bool MovedInst(in Inst cur, in Inst kept, float dx, float dy, in Damage.Box oldBox, in Damage.Box newBox)
    {
        var a = cur;
        var b = kept;
        a.Tex = b.Tex = 0;
        a.Filter = b.Filter = 0;
        int kind = (int)b.Kind, flags = (int)b.Flags;
        if (kind == KLayerBegin)
        {
            // a nested layer's begin: its device rect (the rest is bookkeeping: its end's offset)
            if (!Back(ref a.RX, b.RX, dx) || !Back(ref a.RY, b.RY, dy))
                return false;
            if (!(a.K0 == b.K0 && a.K1 == b.K1 && a.K2 == b.K2 && a.K3 == b.K3) && !Clip(ref a, in b, in oldBox, in newBox, dx, dy, false))
                return false;
            return Same(ref a, ref b);
        }
        if (kind == KLayerEnd)
        {
            // a nested layer's end: its device rect and the clip it is composited through (one radius: Extra)
            if (!Back(ref a.RX, b.RX, dx) || !Back(ref a.RY, b.RY, dy))
                return false;
            if (!Clip(ref a, in b, in oldBox, in newBox, dx, dy, true))
                return false;
            return Same(ref a, ref b);
        }
        if (!Clip(ref a, in b, in oldBox, in newBox, dx, dy, true))
            return false;
        if (Off(a.MTx, b.MTx, dx) && Off(a.MTy, b.MTy, dy) && (a.MTx != b.MTx || a.MTy != b.MTy))
        {
            // moved by its matrix (a transformed box): the local geometry is unchanged
            a.MTx = b.MTx;
            a.MTy = b.MTy;
        }
        else
        {
            // moved in its local (= device: axis-aligned unit matrix) coordinates
            if (b.M00 != 1 || b.M01 != 0 || b.M10 != 0 || b.M11 != 1)
                return false;
            if (!Back(ref a.RX, b.RX, dx) || !Back(ref a.RY, b.RY, dy))
                return false;
            switch (kind)
            {
                case KFill when (flags & FPaintMask) != FSolid:   // image tile / gradient area origin
                    if (!Back(ref a.P0, b.P0, dx) || !Back(ref a.P1, b.P1, dy))
                        return false;
                    break;
                case KShadow or KInset:                           // the box the shadow is cut out of / cast from
                    if (!Back(ref a.Q0, b.Q0, dx) || !Back(ref a.Q1, b.Q1, dy))
                        return false;
                    break;
                case KGlyph when (flags & 8) != 0:                // gradient text: the gradient's tile origin
                    if (!Back(ref a.Rx0, b.Rx0, dx) || !Back(ref a.Rx1, b.Rx1, dy))
                        return false;
                    break;
            }
        }
        return Same(ref a, ref b);

        static bool Same(ref Inst a, ref Inst b) =>
            MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref a, 1)).SequenceEqual(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref b, 1)));
        // a device coordinate moved by d (float sums of layout and scroll offsets: within a thousandth of a pixel)
        static bool Off(float cur, float kept, float d) => MathF.Abs(cur - (kept + d)) <= 1e-3f;
        static bool Back(ref float cur, float kept, float d)
        {
            if (!Off(cur, kept, d))
                return false;
            cur = kept;
            return true;
        }
        // the clip moved with the content, or cuts nothing of the layer in either frame (then a's clip is set to b's)
        static bool Clip(ref Inst a, in Inst b, in Damage.Box oldBox, in Damage.Box newBox, float dx, float dy, bool radius)
        {
            bool ok = Off(a.K0, b.K0, dx) && Off(a.K1, b.K1, dy) && Off(a.K2, b.K2, dx) && Off(a.K3, b.K3, dy)
                || Covers(in b, in oldBox, radius) && Covers(in a, in newBox, radius) && a.Extra == b.Extra;
            if (ok)
            {
                a.K0 = b.K0;
                a.K1 = b.K1;
                a.K2 = b.K2;
                a.K3 = b.K3;
            }
            return ok;
        }
        // the (rounded: Extra = its radius) clip contains the layer's rect: it cuts nothing there
        static bool Covers(in Inst it, in Damage.Box r, bool radius)
        {
            float rr = radius ? ClipRadii.Max(it.Extra) : 0;   // (packed corner radii: the largest)
            return it.K0 + rr <= r.X0 && it.K1 + rr <= r.Y0 && it.K2 - rr >= r.X1 && it.K3 - rr >= r.Y1;
        }
    }

    /// <summary>The kept layer <paramref name="cl"/> is drawn at <paramref name="begin"/> this frame; the layers nested in it
    /// (skipped with its content) stay kept at the same offset from it.</summary>
    private static void Keep(Dictionary<int, CachedLayer> cache, CachedLayer cl, int begin)
    {
        int delta = begin - cl.Key;
        cl.Seen = _cacheFrame;
        cl.NewKey = begin;
        if (cache != _layerCache)
            return;   // (a run holds no layers)
        foreach (var c in cache.Values)
            if (c != cl && c.Seen != _cacheFrame && c.Key > cl.Key && c.Key <= cl.Key + cl.N)
            {
                c.Seen = _cacheFrame;
                c.NewKey = c.Key + delta;
            }
        // [dom-filter] and the static runs rastered inside it (filter-graph layers)
        foreach (var c in _groupCache.Values)
            if (c.Seen != _cacheFrame && c.Key > cl.Key && c.Key <= cl.Key + cl.N)
            {
                c.Seen = _cacheFrame;
                c.NewKey = c.Key + delta;
            }
    }

    /// <summary>Can the result of begin..end be kept: every texture inside has a known upload stamp (or is the layer
    /// atlas, whose content there comes from instances inside the range).</summary>
    private static bool Cacheable(DisplayList dl, int begin, int end)
    {
        for (int i = begin + 1; i < end; i++)
        {
            if (dl.Items[i].Kind == KBackdrop)
                return false;   // [backdrop] reads what is under it: never kept
            var t = dl.Tex[i];
            if (t != null && !ReferenceEquals(t, _atlasTex) && TextureCache.StampOf(t) < 0)
                return false;
        }
        return true;
    }

    private static CachedLayer Snapshot(DisplayList dl, int begin, int end, Layers.Rt res, int x, int y, LayerEffect? fx, CacheKind kind)
    {
        CachedLayer c;
        if (_spare.Count > 0)
        {
            c = _spare[^1];
            _spare.RemoveAt(_spare.Count - 1);
        }
        else
            c = new CachedLayer();
        Fill(c, dl, begin, end, res, x, y, fx);
        return c;
    }

    /// <summary>(Re)take a kept result's snapshot of begin..end (its raster <paramref name="res"/>).</summary>
    private static void Fill(CachedLayer c, DisplayList dl, int begin, int end, Layers.Rt res, int x, int y, LayerEffect? fx)
    {
        int n = end - begin - 1;
        c.Rt = res;
        c.X = x;
        c.Y = y;
        c.W = res.W;
        c.H = res.H;
        c.N = n;
        c.Seen = _cacheFrame;
        c.Key = c.NewKey = begin;
        c.IndexValid = false;
        c.Src = null;
        c.FxKey = 0;
        c.Nested?.Clear();
        if (c.Items.Length < n)
        {
            int cap = Math.Max(n, 8);
            c.Items = new Inst[cap];
            c.Tex = new Texture?[cap];
            c.TexStamp = new long[cap];
            c.Filt = new float[]?[cap];
            c.Aux = new object?[cap];
            c.AuxVer = new int[cap];
        }
        Array.Copy(dl.Items, begin + 1, c.Items, 0, n);
        Array.Copy(dl.Tex, begin + 1, c.Tex, 0, n);
        for (int i = 0; i < n; i++)
        {
            var t = c.Tex[i];
            c.TexStamp[i] = t == null || ReferenceEquals(t, _atlasTex) ? 0 : TextureCache.StampOf(t);
            var f = dl.Filt[begin + 1 + i];
            c.Filt[i] = f == null ? null : (float[])f.Clone();
            var a = dl.Aux[begin + 1 + i];
            c.Aux[i] = a;
            c.AuxVer[i] = a is LayerEffect fe ? EffectVersion(fe) : 0;
            if (a is LayerEffect { Chain: { } ch })
                (c.Nested ??= new()).Add((ch, ch.ParamKey()));   // [dom-filter]
        }
        Array.Clear(c.Tex, n, c.Tex.Length - n);
        Array.Clear(c.Filt, n, c.Filt.Length - n);
        Array.Clear(c.Aux, n, c.Aux.Length - n);
        c.Steps = fx == null || fx.Steps.Count == 0 ? Array.Empty<(float, float, float, uint, bool)>() : fx.Steps.ToArray();
        c.GlyphGen = GlyphAtlas.Generation;
        c.LutGen = GradientLut.Generation;
        c.AtlasW = _atlasW;
        c.AtlasH = _atlasH;
    }

    /// <summary>Does begin..end of <paramref name="dl"/> show what <paramref name="c"/> was rendered from?</summary>
    private static bool SameContent(CachedLayer c, DisplayList dl, int begin, int end, bool steps)
    {
        int n = end - begin - 1;
        if (c.N != n || c.GlyphGen != GlyphAtlas.Generation || c.LutGen != GradientLut.Generation || c.AtlasW != _atlasW || c.AtlasH != _atlasH)
            return false;
        if (steps && !SameSteps(c.Steps, dl.Aux[end] as LayerEffect))
            return false;
        var items = dl.Items;
        for (int i = 0; i < n; i++)
        {
            int j = begin + 1 + i;
            if (!SameInst(in items[j], in c.Items[i]))
                return false;
            var t = dl.Tex[j];
            if (!ReferenceEquals(t, c.Tex[i]))
                return false;
            if (t != null && !ReferenceEquals(t, _atlasTex) && TextureCache.StampOf(t) != c.TexStamp[i])
                return false;
            var f = dl.Filt[j];
            if (f != null || c.Filt[i] != null)
            {
                if (f == null || c.Filt[i] == null || !f.AsSpan().SequenceEqual(c.Filt[i]))
                    return false;
            }
            var a = dl.Aux[j];
            if (!ReferenceEquals(a, c.Aux[i]))
            {
                if (a is not LayerEffect fa || c.Aux[i] is not LayerEffect fb)
                    return false;
                if (!ReferenceEquals(fa.Mask, fb.Mask) || fa.MaskX != fb.MaskX || fa.MaskY != fb.MaskY || fa.Steps.Count != fb.Steps.Count || fa.Blend != fb.Blend
                    || !ReferenceEquals(fa.Chain, fb.Chain))
                    return false;
                for (int k = 0; k < fa.Steps.Count; k++)
                if (fa.Steps[k] != fb.Steps[k])
                    return false;
            }
            if (a is LayerEffect fe && EffectVersion(fe) != c.AuxVer[i])
                return false;
        }
        return true;
    }

    /// <summary>[dom-filter] A nested effect's version: its clip-path / mask raster and its filter chain's parameters (an SVG
    /// filter animated by attributes changes what the enclosing layer shows without changing the display list).</summary>
    private static int EffectVersion(LayerEffect fe)
    {
        int v = fe.Mask?.ContentVersion ?? 0;
        if (fe.Chain is { } ch)
        {
            ch.Refresh();
            long k = ch.ParamKey();
            v = unchecked(v * 31 + (int)k + (int)(k >> 32) * 17);
        }
        return v;
    }

    /// <summary>[dom-filter] Are the nested filter-graph layers of a kept result unchanged (their parameters too)?</summary>
    private static bool NestedCurrent(CachedLayer cl)
    {
        if (cl.Nested is not { Count: > 0 } list)
            return true;
        foreach (var (ch, key) in list)
        {
            ch.Refresh();
            if (ch.ParamKey() != key)
                return false;
        }
        return true;
    }

    private static bool SameSteps((float dx, float dy, float sigma, uint color, bool shadow)[] kept, LayerEffect? fx)
    {
        int count = fx?.Steps.Count ?? 0;
        if (count != kept.Length)
            return false;
        for (int i = 0; i < count; i++)
        if (fx!.Steps[i] != kept[i])
            return false;
        return true;
    }

    /// <summary>Instances equal except for the batch-assigned texture slot / colour-matrix index.</summary>
    private static bool SameInst(in Inst a, in Inst b)
    {
        var x = a;
        var y = b;
        x.Tex = y.Tex = 0;
        x.Filter = y.Filter = 0;
        return MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref x, 1)).SequenceEqual(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref y, 1)));
    }

    /// <summary>End of a submit: the kept layers seen this frame (and the ones rendered) are re-keyed by their begin index
    /// in the list just drawn; the others are released.</summary>
    private static void EndCacheFrame()
    {
        EndTileFrame();   // [scroll]
        EndCacheFrame(_layerCache, _fresh);
        EndCacheFrame(_groupCache, _freshGroups);
        EndCacheFrame(_rasterCache, _freshRasters);
    }

    private static void EndCacheFrame(Dictionary<int, CachedLayer> cache, List<CachedLayer> fresh)
    {
        _keptScratch.Clear();
        foreach (var c in cache.Values)
        {
            if (c.Seen == _cacheFrame)
                _keptScratch.Add(c);
            else
                Drop(c);
        }
        cache.Clear();
        foreach (var c in _keptScratch)
            Put(cache, c);
        foreach (var c in fresh)
            Put(cache, c);
        fresh.Clear();
        _keptScratch.Clear();

        static void Put(Dictionary<int, CachedLayer> cache, CachedLayer c)
        {
            if (cache.TryGetValue(c.NewKey, out var other) && other != c)
                Drop(other);
            c.Key = c.NewKey;
            c.IndexValid = true;   // valid for the list just drawn, at this index
            cache[c.Key] = c;
        }
        static void Drop(CachedLayer c)
        {
            Layers.Release(c.Rt);
            if (c.Src != null && c.Src != c.Rt)
                Layers.Release(c.Src);   // [dom-filter]
            c.Src = null;
            c.Nested?.Clear();
            c.Rt = null!;
            Array.Clear(c.Tex);
            Array.Clear(c.Filt);
            Array.Clear(c.Aux);   // let textures / effects go
            if (_spare.Count < 32 && c.Items.Length <= 1024)
                _spare.Add(c);   // [perf-mem] a big layer's arrays (176 B an instance) are not pooled: 32 spares kept 16–21 MB
        }
    }

    /// <summary>For each begin op, the index of its end op.</summary>
    private static void MatchOps()
    {
        var ops = _fops;
        if (_opMatch.Length < ops.Count)
            _opMatch = new int[Math.Max(ops.Count, _opMatch.Length * 2)];
        var stack = _opStack;
        stack.Clear();
        for (int i = 0; i < ops.Count; i++)
        {
            _opMatch[i] = -1;
            if (ops[i].Kind == OpKind.Begin)
                stack.Push(i);
            else if (ops[i].Kind == OpKind.End && stack.Count > 0)
                _opMatch[stack.Pop()] = i;
        }
    }

    /// <summary>Composite a layer result into the current parent target (the enclosing layer, else the root) and restore
    /// the instanced pipeline.</summary>
    private static void Present(GfxContext gl, Shader sh, Layers.Rt res, int lx, int ly, DisplayList dl, int endIdx, int rootFbo, int fbW, int fbH, int rvx, int rvy, int rvw, int rvh)
    {
        if (_layers.Count > 0)
        {
            var (prt, px, py, _) = _layers.Peek();
            Layers.Present(gl, res, lx, ly, dl.Items[endIdx], dl.Aux[endIdx] as LayerEffect, prt.Fbo, prt.W, prt.H, px, py, 0, 0, prt.W, prt.H);
            SetTarget(sh, prt.W, prt.H, px, py);
        }
        else if (_dmgMode)
        {
            var lb = new Damage.Box(lx, ly, lx + res.W, ly + res.H);
            foreach (var r in _dmg.Rects)
                if (r.Intersects(lb))
                {
                    ScissorOn(gl, r);
                    Layers.Present(gl, res, lx, ly, dl.Items[endIdx], dl.Aux[endIdx] as LayerEffect, (uint)rootFbo, fbW, fbH, 0, 0, rvx, rvy, rvw, rvh);
                }
            ScissorOff(gl);
            SetTarget(sh, fbW, fbH, 0, 0);
        }
        else
        {
            Layers.Present(gl, res, lx, ly, dl.Items[endIdx], dl.Aux[endIdx] as LayerEffect, (uint)rootFbo, fbW, fbH, 0, 0, rvx, rvy, rvw, rvh);
            SetTarget(sh, fbW, fbH, 0, 0);
        }
        _curProg = null;   // the composite program is bound now
        gl.BindVertexArray(_vao);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, _vbo);
        gl.BlendFuncSeparate(BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha, BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha);
        DrawCalls++;
    }
    private static bool _atlasDirty;
    // ── retained rasters of static runs (Chrome's compositing model) ──
    //
    // A maximal run of root-level instances between the volatile ones (a texture whose pixels change without a repaint:
    // a WebGL canvas' drawing buffer, the layer atlas) and layers is drawn into its own transparent raster when drawing it
    // directly costs much more than one copy of its bounds (big gradients, shadows, stacked backgrounds), then composited
    // 1:1 — like Chrome's tiles over a canvas layer. The raster is kept while the run's content is unchanged (the layer
    // cache's rules), so a static backdrop above an animated 3D canvas costs one texture copy a frame. The decision is a
    // function of the display list only (identical for full and incremental repaints). Rounding: the run is blended into
    // transparent 8-bit pixels first, then over the backdrop (±1 level against drawing it directly, as in Chrome).
    // Off with BDV_DOM_EXACT=1.

    private sealed class Group
    {
        public int Start, End, X, Y, W, H;
        public readonly List<(int batch, int from, int to)> Parts = new();
    }
    private static readonly List<Group> _groups = new();
    /// <summary>Env BDV_DOM_GROUP16F=1: static-run rasters in RGBA16F (one 8-bit rounding at the composite) instead of RGBA8
    /// like Chrome's tiles — closer to drawing directly, farther from Chrome on Netherreign's / Delvehold's menus.</summary>
    private static readonly bool _groupHdr = Environment.GetEnvironmentVariable("BDV_DOM_GROUP16F") == "1";
    private static int _groupCount;
    private static readonly List<(int batch, int from, int to)> _run = new();
    private static readonly DomGpu.Inst _compositeEnd = new() { Alpha = 1, K0 = -1e9f, K1 = -1e9f, K2 = 1e9f, K3 = 1e9f };

    /// <summary>The ops drawn this frame: the plan without what the opaque cover hides, root-level static runs that pay
    /// to raster as <see cref="OpKind.Group"/> ops.</summary>
    private static void FinalizeOps(DisplayList dl, int fbW, int fbH)
    {
        _curGroups.Clear();
        // [lx-damage] static runs stop at the overlay cut, and the overlays (drawn every frame over the base raster while
        // they change) are not grouped: a run across the cut left no cut at all (the whole run re-rastered at every grain step)
        _cutHint = _noCut || Exact ? int.MaxValue : Damage.CutOf(dl, fbW, fbH);
        long ft = Prof.T();
        FinalizeOpsCore(dl, fbW, fbH);
        Prof.Add("gpu.finalize", ft);
        if (_opsDump == DOM.Frame)
            Console.WriteLine($"[opsdump] frame {DOM.Frame}\n" + DescribeOps(dl));   // [scroll] debug
        if (_runLog && _nodeRunCount != _lastRunCount)
        {
            Console.WriteLine($"[runlog] frame {DOM.Frame}: {_lastRunCount} → {_nodeRunCount} runs\n" + DescribeOps(dl));
            _lastRunCount = _nodeRunCount;
        }
        // [perf-dom] each draw op's device bounds (a damaged frame skips the draws that touch no damage rect)
        _fopBox.Clear();
        foreach (var op in _fops)
        {
            var b = default(Damage.Box);
            if (op.Kind == OpKind.Draw)
            {
                var bt = _batches[op.Arg];
                int from = Math.Max(bt.Start, op.From), to = op.To < 0 ? bt.Start + bt.Count : Math.Min(op.To, bt.Start + bt.Count);
                for (int i = from; i < to; i++)
                    b = b.Union(dl.Bounds[i]);
            }
            else if (op.Kind == OpKind.NodeRun)
                b = NodeRunBox(dl, _nodeRuns[op.Arg]);   // [scroll]
            _fopBox.Add(b);
        }
        FindCut(dl, fbW, fbH);
    }

    /// <summary>[perf-pace] The first root-level op at / after the overlay cut (a draw straddling it is split); −1: none.</summary>
    private static void FindCut(DisplayList dl, int fbW, int fbH)
    {
        _cutOp = -1;
        _cutInst = _noCut || Exact ? dl.Count : Damage.CutOf(dl, fbW, fbH);
        if (_cutInst >= dl.Count || _cutInst <= _coverFrom)
        {
            _cutInst = dl.Count;
            return;
        }
        int depth = 0;
        for (int oi = 0; oi < _fops.Count; oi++)
        {
            var op = _fops[oi];
            int a, b;
            switch (op.Kind)
            {
                case OpKind.Begin:
                    if (depth++ > 0)
                        continue;
                    a = op.Arg;
                    b = op.Arg + (int)dl.Items[op.Arg].Extra + 1;
                    break;
                case OpKind.End:
                    depth--;
                    continue;
                case OpKind.Group:
                    if (depth > 0)
                        continue;
                    a = _groups[op.Arg].Start;
                    b = _groups[op.Arg].End;
                    break;
                case OpKind.NodeRun:
                    if (depth > 0)
                        continue;
                    a = _nodeRuns[op.Arg].Start;
                    b = _nodeRuns[op.Arg].End;
                    break;   // [scroll]
                case OpKind.Backdrop:
                    if (depth > 0)
                        continue;
                    a = op.Arg;
                    b = op.Arg + 1;
                    break;
                default:
                    {
                        if (depth > 0)
                            continue;
                        var bt = _batches[op.Arg];
                        a = op.From >= 0 ? op.From : bt.Start;
                        b = op.To >= 0 ? op.To : bt.Start + bt.Count;
                        break;
                    }
            }
            if (a >= _cutInst)
            {
                _cutOp = oi;
                break;
            }
            if (b <= _cutInst)
                continue;
            if (op.Kind != OpKind.Draw)
                break;   // a run / layer across the cut: no cut
            // a draw across the cut: two draws
            _fops[oi] = new Op(OpKind.Draw, op.Arg, a, _cutInst);
            _fops.Insert(oi + 1, new Op(OpKind.Draw, op.Arg, _cutInst, b));
            var b0 = default(Damage.Box);
            var b1 = default(Damage.Box);
            for (int i = a; i < _cutInst; i++)
                b0 = b0.Union(dl.Bounds[i]);
            for (int i = _cutInst; i < b; i++)
                b1 = b1.Union(dl.Bounds[i]);
            _fopBox[oi] = b0;
            _fopBox.Insert(oi + 1, b1);
            _cutOp = oi + 1;
            break;
        }
        if (_cutOp <= 0)
        {
            _cutOp = -1;
            _cutInst = dl.Count;
        }
    }

    private static void FinalizeOpsCore(DisplayList dl, int fbW, int fbH)
    {
        _fops.Clear();
        _groupCount = 0;
        _run.Clear();
        _finStack.Clear();
        ResetNodeRuns();   // [scroll]
        int depth = 0, cover = _coverFrom;
        for (int oi = 0; oi < _ops.Count; oi++)
        {
            var op = _ops[oi];
            if (op.Kind == OpKind.Begin)
            {
                if (depth > 0)
                    FlushRunIn(dl, fbW, fbH);
                if (depth == 0)
                {
                    FlushRun(dl, fbW, fbH);
                    int end = op.Arg + (int)dl.Items[op.Arg].Extra;
                    if (end < cover)
                    {
                        // painted over by the opaque cover: skip the layer and everything in it
                        int d = 0;
                        for (; oi < _ops.Count; oi++)
                        {
                            if (_ops[oi].Kind == OpKind.Begin)
                                d++;
                            else if (_ops[oi].Kind == OpKind.End && --d == 0)
                                break;
                        }
                        continue;
                    }
                }
                if (depth == 0)
                {
                    // [scroll] the layer is drawn after the open node runs: its device rect (a resampled one: anywhere)
                    ref var bi = ref dl.Items[op.Arg];
                    int le = op.Arg + (int)bi.Extra;
                    if (dl.Aux[le] is LayerEffect { Resample: true })
                        CloseNodeRuns();
                    else
                        DrawnAfterRuns(new Damage.Box((int)MathF.Floor(bi.RX), (int)MathF.Floor(bi.RY), (int)MathF.Ceiling(bi.RX + bi.RW), (int)MathF.Ceiling(bi.RY + bi.RH)).Union(dl.Bounds[le]));
                }
                depth++;
                _fops.Add(op);
                // [dom-filter] a filter-graph layer re-renders its content whenever anything in it changes (a nested animated
                // filter, a caret): its static runs get retained rasters like the root's (MOTHLIGHT's CRT scanlines + vignette
                // over the screen: one copy instead of a full-screen gradient + inset shadow every frame)
                ref var lb = ref dl.Items[op.Arg];
                bool graph = !Exact && dl.Aux[op.Arg + (int)lb.Extra] is LayerEffect { Chain: not null };
                _finStack.Add((graph, (int)lb.RX, (int)lb.RY, Math.Max(1, (int)lb.RW), Math.Max(1, (int)lb.RH)));
                continue;
            }
            if (op.Kind == OpKind.End)
            {
                if (depth > 0)
                {
                    FlushRunIn(dl, fbW, fbH);
                    _finStack.RemoveAt(_finStack.Count - 1);
                }
                depth--;
                _fops.Add(op);
                continue;
            }
            if (op.Kind == OpKind.Backdrop)
            {
                // [backdrop] breaks the static runs (it reads what was drawn before it); hidden under the opaque cover: dropped
                if (depth == 0)
                {
                    if (op.Arg < cover)
                        continue;
                    CloseNodeRuns();
                    FlushRun(dl, fbW, fbH);
                }
                else
                    FlushRunIn(dl, fbW, fbH);
                _fops.Add(op);
                continue;
            }
            var b = _batches[op.Arg];
            if (depth > 0 && !_finStack[^1].groups)
            {
                _fops.Add(op);
                continue;
            }
            int from = depth == 0 ? Math.Max(b.Start, cover) : b.Start, to = b.Start + b.Count;
            for (int i = from; i < to;)
            {
                int j = i;
                if (depth == 0 && Tileable(dl, i))
                {
                    // [scroll] a composited scroller's / sticky box's content: its node's tiles
                    while (j < to && Tileable(dl, j))
                        j++;
                    AddNodeInstances(dl, op.Arg, i, j, fbW, fbH);
                    i = j;
                    continue;
                }
                bool tail = depth == 0 && i >= _cutHint;
                int lim = depth == 0 && i < _cutHint && _cutHint < to ? _cutHint : to;
                if (tail || Volatile(dl, i))
                {
                    while (j < lim && (tail || Volatile(dl, j)) && !(depth == 0 && Tileable(dl, j)))
                        j++;
                    if (depth == 0)
                        FlushRun(dl, fbW, fbH);
                    else
                        FlushRunIn(dl, fbW, fbH);
                    AddDraw(op.Arg, i, j);
                }
                else
                {
                    while (j < lim && !Volatile(dl, j) && !(depth == 0 && Tileable(dl, j)))
                        j++;
                    _run.Add((op.Arg, i, j));
                }
                if (depth == 0 && _openRuns.Count > 0)
                for (int k = i; k < j; k++)
                    DrawnAfterRuns(dl, k);   // [scroll]
                i = j;
            }
        }
        FlushRun(dl, fbW, fbH);
    }

    private static bool Volatile(DisplayList dl, int i)
    {
        var t = dl.Tex[i];
        if (t != null && (ReferenceEquals(t, _atlasTex) || TextureCache.StampOf(t) < 0 || IsHot(t)))
            return true;
        // [casino] an instance of an animating element (DisplayList.Anim: a running CSS animation / transition on it, an
        // ancestor or its ::before / ::after) stays out of the static runs like an every-frame canvas: the runs around it
        // keep their rasters instead of being re-rastered under its damage every frame (Chrome's composited layer)
        return dl.Anim[i] != 0 && !NoHotRuns && !Exact;
    }

    /// <summary>[casino] Env BDV_DOM_NOHOTRUNS=1: animating instances stay in the static runs (A/B; settable in-process, the
    /// runs are split again at the next submit).</summary>
    internal static bool NoHotRuns
    {
        get => _noHotRuns;
        set
        {
            if (_noHotRuns != value)
            {
                _noHotRuns = value;
                _coverFor = -1;
            }
        }
    }
    private static bool _noHotRuns = Environment.GetEnvironmentVariable("BDV_DOM_NOHOTRUNS") == "1";

    // [perf-dom] layer promotion of canvases that change every frame (Chrome composites a canvas on its own layer): a texture
    // re-uploaded at each of the last HotFrames submits splits the static runs like a WebGL canvas does, so what is painted
    // over / under it keeps retained rasters instead of being drawn again around it every frame
    private const int HotFrames = 4;
    private static Dictionary<Texture, int> _texRuns = new(), _nextRuns = new();
    private static bool IsHot(Texture t) => _hotCanvas && _texRuns.TryGetValue(t, out int n) && n >= HotFrames;
    /// <summary>Env BDV_DOM_HOTCANVAS=1: promote every-frame canvases (off by default: it moves pixels between static-run
    /// rasters and direct drawing, ±1 level, in pages that have such canvases).</summary>
    private static readonly bool _hotCanvas = Environment.GetEnvironmentVariable("BDV_DOM_HOTCANVAS") == "1";

    /// <summary>A Draw op of batch instances [from, to), merged with the previous op when it continues it.</summary>
    private static void AddDraw(int batch, int from, int to)
    {
        if (_fops.Count > 0 && _fops[^1] is { Kind: OpKind.Draw } last && last.Arg == batch && last.To == from)
        {
            _fops[^1] = new Op(OpKind.Draw, batch, last.From, to);
            return;
        }
        _fops.Add(new Op(OpKind.Draw, batch, from, to));
    }

    /// <summary>[dom-filter] The layers open while finalizing: whether their static runs are grouped, their device rects.</summary>
    private static readonly List<(bool groups, int x, int y, int w, int h)> _finStack = new();

    /// <summary>[dom-filter] Close the pending run inside the innermost open layer (in its rect and pixel grid).</summary>
    private static void FlushRunIn(DisplayList dl, int fbW, int fbH)
    {
        if (_run.Count == 0)
            return;
        var t = _finStack[^1];
        FlushRun(dl, fbW, fbH, t.x, t.y, t.w, t.h);
    }

    /// <summary>Close the pending static run: a group op when rastering it pays, else its draws. The target: the root
    /// (0, 0, <paramref name="fbW"/>, <paramref name="fbH"/>) or a layer's device rect.</summary>
    private static void FlushRun(DisplayList dl, int fbW, int fbH, int tx = 0, int ty = 0, int tw = -1, int th = -1)
    {
        if (_run.Count == 0)
            return;
        bool atRoot = tw < 0;
        if (tw < 0)
        {
            tw = fbW;
            th = fbH;
        }
        float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
        double cost = 0;
        if (!Exact)
            foreach (var (_, from, to) in _run)
                for (int i = from; i < to; i++)
                {
                    ref var it = ref dl.Items[i];
                    if (it.Alpha <= 0)
                        continue;
                    int k = (int)it.Kind;
                    float pad = k == KShadow ? it.P0 * 3 + 2 : 2;
                    float rx0 = it.RX - pad, ry0 = it.RY - pad, rx1 = it.RX + it.RW + pad, ry1 = it.RY + it.RH + pad;
                    float ax = it.M00 * rx0 + it.M01 * ry0 + it.MTx, ay = it.M10 * rx0 + it.M11 * ry0 + it.MTy;
                    float bx = it.M00 * rx1 + it.M01 * ry0 + it.MTx, by = it.M10 * rx1 + it.M11 * ry0 + it.MTy;
                    float cx = it.M00 * rx0 + it.M01 * ry1 + it.MTx, cy = it.M10 * rx0 + it.M11 * ry1 + it.MTy;
                    float dx = it.M00 * rx1 + it.M01 * ry1 + it.MTx, dy = it.M10 * rx1 + it.M11 * ry1 + it.MTy;
                    float ix0 = MathF.Max(MathF.Max(MathF.Min(MathF.Min(ax, bx), MathF.Min(cx, dx)), it.K0), tx);
                    float iy0 = MathF.Max(MathF.Max(MathF.Min(MathF.Min(ay, by), MathF.Min(cy, dy)), it.K1), ty);
                    float ix1 = MathF.Min(MathF.Min(MathF.Max(MathF.Max(ax, bx), MathF.Max(cx, dx)), it.K2), tx + tw);
                    float iy1 = MathF.Min(MathF.Min(MathF.Max(MathF.Max(ay, by), MathF.Max(cy, dy)), it.K3), ty + th);
                    if (ix1 <= ix0 || iy1 <= iy0)
                        continue;
                    int pt = (int)it.Flags & FPaintMask;
                    float w = k switch
                    {
                        KFill => pt == FSolid ? 1f : pt == FImage ? 1.5f : 3f,
                        KBorder => 1.5f,
                        KShadow or KInset => 3f,
                        _ => 1f,
                    };
                    cost += (double)(ix1 - ix0) * (iy1 - iy0) * w;
                    x0 = MathF.Min(x0, ix0);
                    y0 = MathF.Min(y0, iy0);
                    x1 = MathF.Max(x1, ix1);
                    y1 = MathF.Max(y1, iy1);
                }
        double area = x1 > x0 && y1 > y0 ? (double)(x1 - x0) * (y1 - y0) : 0;
        // worth a raster: its draws cost ≥ 2.5 copies of its bounds and save ≥ 2 Mpx of fill a frame (a full-screen layered
        // backdrop; small UI runs stay direct — a raster costs a target switch and a composite)
        if (Exact || area < 16384 || cost < 2.5 * area || cost - area < 2_000_000)
        {
            foreach (var (batch, from, to) in _run)
                AddDraw(batch, from, to);
            _run.Clear();
            return;
        }
        // the raster: whole pixels, its left edge and bottom edge on the target's 8-px grid (the gradient dither pattern
        // stays where direct drawing puts it)
        int gx = Math.Max(tx, tx + (((int)MathF.Floor(x0) - tx) & ~7)), gy = Math.Max(ty, (int)MathF.Floor(y0));
        int gr = Math.Min(tx + tw, (int)MathF.Ceiling(x1)), gb = Math.Min(ty + th, (int)MathF.Ceiling(y1));
        gb = Math.Min(ty + th, ty + th - (ty + th - gb) / 8 * 8);
        if (_groupCount == _groups.Count)
            _groups.Add(new Group());
        var g = _groups[_groupCount];
        g.Parts.Clear();
        g.Parts.AddRange(_run);
        g.Start = _run[0].from;
        g.End = _run[^1].to;
        g.X = gx;
        g.Y = gy;
        g.W = Math.Max(1, gr - gx);
        g.H = Math.Max(1, gb - gy);
        if (atRoot)
            _curGroups.Add((new Damage.Box(g.X, g.Y, g.X + g.W, g.Y + g.H), g.Start, g.End - 1));   // root-level runs
        _fops.Add(new Op(OpKind.Group, _groupCount++));
        _run.Clear();
        Prof.Count("gpu.groups");
    }

    /// <summary>Draw a static run: its kept raster, else rastered now (and kept).</summary>
    private static void DrawGroup(GfxContext gl, Shader sh, DisplayList dl, Group g, int rootFbo, int fbW, int fbH, int rvx, int rvy, int rvw, int rvh)
    {
        int begin = g.Start - 1, end = g.End;
        var cl = _noLayerCache ? null : FindCached(_groupCache, dl, begin, end, g.X, g.Y, g.W, g.H, false);
        Layers.Rt rt;
        if (cl != null)
        {
            Keep(_groupCache, cl, begin);
            rt = cl.Rt;
            Prof.Count("gpu.groupsReused");
        }
        else if (_dmgPartial && _layers.Count == 0 && !_noLayerCache && !_noGroupPatch && FindSameGroup(g) is { } pg)
        {
            // [perf-dom] the same run as in the shown frame, changed only inside the damage: re-raster just those rects of
            // its kept raster (cleared, then the run drawn under the scissor) — the pixels a full re-raster would give
            rt = pg.Rt;
            Lbl("dom: group raster (damage)");
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, rt.Fbo);
            gl.Viewport(0, 0, (uint)g.W, (uint)g.H);
            SetTarget(sh, g.W, g.H, g.X, g.Y);
            gl.ClearColor(0, 0, 0, 0);
            var gb = new Damage.Box(g.X, g.Y, g.X + g.W, g.Y + g.H);
            foreach (var r in _dmg.Rects)
            {
                var ri = r.Intersect(gb);
                if (ri.Empty)
                    continue;
                ScissorRaw(gl, ri.X0 - g.X, g.H - (ri.Y1 - g.Y), ri.X1 - ri.X0, ri.Y1 - ri.Y0);
                gl.Clear(ClearBufferMask.ColorBufferBit);
                foreach (var (batch, from, to) in g.Parts)
                    DrawBatch(gl, _batches[batch], from, to);
            }
            ScissorOff(gl);
            Fill(pg, dl, begin, end, rt, g.X, g.Y, null);
            cl = pg;
            Prof.Count("gpu.groupsPatched");
            _fl[3]++;
            Lbl("dom: root");
        }
        else
        {
            rt = Layers.Acquire(g.W, g.H, hdr: _groupHdr);
            Lbl("dom: group raster");
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, rt.Fbo);
            gl.Viewport(0, 0, (uint)g.W, (uint)g.H);
            gl.ClearColor(0, 0, 0, 0);
            gl.Clear(ClearBufferMask.ColorBufferBit);
            SetTarget(sh, g.W, g.H, g.X, g.Y);
            foreach (var (batch, from, to) in g.Parts)
                DrawBatch(gl, _batches[batch], from, to);
            if (!_noLayerCache)
                _freshGroups.Add(Snapshot(dl, begin, end, rt, g.X, g.Y, null, CacheKind.Group));
            Prof.Count("gpu.groupsRendered");
            _fl[1]++;
            Lbl(_layers.Count > 0 ? "dom: layer" : "dom: root");
        }
        if (_layers.Count > 0)
        {
            // [dom-filter] a run inside a filter-graph layer: into that layer's target
            var (prt, px, py, _) = _layers.Peek();
            Layers.Present(gl, rt, g.X, g.Y, _compositeEnd, null, prt.Fbo, prt.W, prt.H, px, py, 0, 0, prt.W, prt.H, fetch: true);
            if (cl == null && _noLayerCache)
                Layers.Release(rt);
            SetTarget(sh, prt.W, prt.H, px, py);
        }
        else
        {
            if (_dmgMode)
            {
                var gb = new Damage.Box(g.X, g.Y, g.X + g.W, g.Y + g.H);
                foreach (var r in _dmg.Rects)
                    if (r.Intersects(gb))
                    {
                        ScissorOn(gl, r);
                        Layers.Present(gl, rt, g.X, g.Y, _compositeEnd, null, (uint)rootFbo, fbW, fbH, 0, 0, rvx, rvy, rvw, rvh, fetch: true);
                    }
                ScissorOff(gl);
            }
            else
                Layers.Present(gl, rt, g.X, g.Y, _compositeEnd, null, (uint)rootFbo, fbW, fbH, 0, 0, rvx, rvy, rvw, rvh, fetch: true);
            if (cl == null && _noLayerCache)
                Layers.Release(rt);
            SetTarget(sh, fbW, fbH, 0, 0);
        }
        _curProg = null;
        gl.BindVertexArray(_vao);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, _vbo);
        gl.BlendFuncSeparate(BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha, BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha);
        DrawCalls++;
    }

    // ── resampled layers: a layer whose transform animates is rastered once in its own space and drawn through its
    //    transform every frame (Chrome's compositor), instead of re-drawing its content at every new position ──
    //
    // Qualifies (deterministic, from the display list): the end command's effect says Resample (the painter saw a transform
    // animation or will-change: transform), no filter / clip-path, a leaf (no nested layer), every instance inside clipped
    // exactly like the layer itself (the clip is applied when compositing) with no rounded clip and no volatile texture,
    // and a raster between 256² px and 4096×4096. Raster scale: the transform's scale rounded to a power of two (an
    // animation between 1× and 1.06× rasters at 1× and never re-rasters for its scale). The raster is kept while the
    // content in raster space is unchanged (matrices within 1e-3 raster px); a new scale or content re-rasters.

    private struct RasterParams
    {
        public Css.Affine2 Pre; public float Scale; public int X, Y, W, H;
    }

    private static bool ResampleOk(DisplayList dl, int begin, int end, out RasterParams rp)
    {
        rp = default;
        if (Exact || dl.Aux[end] is not LayerEffect { Resample: true } fx || fx.Steps.Count > 0 || fx.Mask != null || fx.Blend != 0 || fx.Chain != null)
            return false;
        for (int k = begin + 1; k < end; k++)
        if (dl.Items[k].Kind == KBackdrop)
            return false;   // [backdrop]
        var xf = fx.Xf;
        float det = xf.Det;
        if (!(MathF.Abs(det) > 1e-6f))
            return false;
        float s = Math.Clamp(MathF.Pow(2, MathF.Round(MathF.Log2(MathF.Sqrt(MathF.Abs(det))))), 0.125f, 4f);
        var pre = Css.Affine2.Scaling(s) * xf.Invert();
        ref var e = ref dl.Items[end];
        float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
        for (int k = begin + 1; k < end; k++)
        {
            ref var it = ref dl.Items[k];
            if (it.Kind >= KLayerBegin || it.Extra != 0 || it.K0 != e.K0 || it.K1 != e.K1 || it.K2 != e.K2 || it.K3 != e.K3)
                return false;
            if (dl.Tex[k] is { } t && (ReferenceEquals(t, _atlasTex) || TextureCache.StampOf(t) < 0))
                return false;
            if (it.Alpha <= 0)
                continue;
            float pad = it.Kind == KShadow ? it.P0 * 3 + 2 : 2;
            for (int c = 0; c < 4; c++)
            {
                float lx = (c & 1) == 0 ? it.RX - pad : it.RX + it.RW + pad, ly = (c & 2) == 0 ? it.RY - pad : it.RY + it.RH + pad;
                float dx = it.M00 * lx + it.M01 * ly + it.MTx, dy = it.M10 * lx + it.M11 * ly + it.MTy;
                var (rx, ry) = pre.Map(dx, dy);
                x0 = MathF.Min(x0, rx);
                y0 = MathF.Min(y0, ry);
                x1 = MathF.Max(x1, rx);
                y1 = MathF.Max(y1, ry);
            }
        }
        if (!(x1 > x0 && y1 > y0))
            return false;
        int X = (int)MathF.Floor(x0) - 1, Y = (int)MathF.Floor(y0) - 1;
        int W = (int)MathF.Ceiling(x1) + 1 - X, H = (int)MathF.Ceiling(y1) + 1 - Y;
        if (W > 4096 || H > 4096 || (long)W * H < 65536)
            return false;
        rp = new RasterParams { Pre = pre, Scale = s, X = X, Y = Y, W = W, H = H };
        return true;
    }

    /// <summary>Draw the resampled layer of ops beginOp..endOp: its kept raster, else rastered now, through its transform.</summary>
    private static void DrawResampled(GfxContext gl, Shader sh, DisplayList dl, int beginOp, int endOp, in RasterParams rp, int rootFbo, int fbW, int fbH,
                                      int rvx, int rvy, int rvw, int rvh)
    {
        var ops = _fops;
        int begin = ops[beginOp].Arg, end = ops[endOp].Arg;
        var fx = (LayerEffect)dl.Aux[end]!;
        CachedLayer? cl = null;
        if (!_noLayerCache)
        {
            if (_rasterCache.TryGetValue(begin, out var c0) && c0.Seen != _cacheFrame && RasterMatches(c0, dl, begin, end, rp))
                cl = c0;
            else
            foreach (var c in _rasterCache.Values)
            if (c != c0 && c.Seen != _cacheFrame && RasterMatches(c, dl, begin, end, rp))
            {
                cl = c;
                break;
            }
        }
        Layers.Rt rt;
        int X, Y;
        if (cl != null)
        {
            cl.Seen = _cacheFrame;
            cl.NewKey = begin;
            rt = cl.Rt;
            X = cl.X;
            Y = cl.Y;
            Prof.Count("gpu.rastersReused");
        }
        else
        {
            X = rp.X;
            Y = rp.Y;
            rt = Layers.Acquire(rp.W, rp.H);
            Lbl("dom: resample raster");
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, rt.Fbo);
            gl.Viewport(0, 0, (uint)rp.W, (uint)rp.H);
            gl.ClearColor(0, 0, 0, 0);
            gl.Clear(ClearBufferMask.ColorBufferBit);
            SetTarget(sh, rp.W, rp.H, 0, 0);
            _rasterMode = true;
            _pre = Css.Affine2.Translation(-X, -Y) * rp.Pre;
            for (int oi = beginOp + 1; oi < endOp; oi++)
                if (ops[oi].Kind == OpKind.Draw)
                    DrawBatch(gl, _batches[ops[oi].Arg], ops[oi].From, ops[oi].To);
            if (!_noLayerCache)
            {
                var snap = Snapshot(dl, begin, end, rt, X, Y, null, CacheKind.Layer);
                snap.RScale = rp.Scale;
                int n = end - begin - 1;
                if (snap.Mr.Length < n * 6)
                    snap.Mr = new float[Math.Max(n, 8) * 6];
                for (int k = 0; k < n; k++)
                    StoreMr(snap.Mr, k, in dl.Items[begin + 1 + k], rp.Pre);
                _freshRasters.Add(snap);
            }
            Prof.Count("gpu.rastersRendered");
            Lbl(_layers.Count > 0 ? "dom: layer" : "dom: root");
        }
        // raster px → device: the layer's current transform after the raster scale and origin
        var d = fx.Xf * Css.Affine2.Scaling(1 / rp.Scale) * Css.Affine2.Translation(X, Y);
        ref var e = ref dl.Items[end];
        if (_layers.Count > 0)
        {
            var (prt, px, py, _) = _layers.Peek();
            Layers.PresentXf(gl, rt, d, e.Alpha, e.K0, e.K1, e.K2, e.K3, e.Extra, prt.Fbo, prt.W, prt.H, px, py, 0, 0, prt.W, prt.H);
            SetTarget(sh, prt.W, prt.H, px, py);
        }
        else if (_dmgMode)
        {
            var lb = Damage.BoundsOf(in dl.Items[begin]);
            foreach (var r in _dmg.Rects)
                if (r.Intersects(lb))
                {
                    ScissorOn(gl, r);
                    Layers.PresentXf(gl, rt, d, e.Alpha, e.K0, e.K1, e.K2, e.K3, e.Extra, (uint)rootFbo, fbW, fbH, 0, 0, rvx, rvy, rvw, rvh);
                }
            ScissorOff(gl);
            SetTarget(sh, fbW, fbH, 0, 0);
        }
        else
        {
            Layers.PresentXf(gl, rt, d, e.Alpha, e.K0, e.K1, e.K2, e.K3, e.Extra, (uint)rootFbo, fbW, fbH, 0, 0, rvx, rvy, rvw, rvh);
            SetTarget(sh, fbW, fbH, 0, 0);
        }
        if (cl == null && _noLayerCache)
            Layers.Release(rt);
        _curProg = null;
        gl.BindVertexArray(_vao);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, _vbo);
        gl.BlendFuncSeparate(BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha, BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha);
        DrawCalls++;
    }

    private static void StoreMr(float[] mr, int k, in Inst it, in Css.Affine2 pre)
    {
        var m = pre * new Css.Affine2(it.M00, it.M10, it.M01, it.M11, it.MTx, it.MTy);
        mr[k * 6] = m.A;
        mr[k * 6 + 1] = m.B;
        mr[k * 6 + 2] = m.C;
        mr[k * 6 + 3] = m.D;
        mr[k * 6 + 4] = m.E;
        mr[k * 6 + 5] = m.F;
    }

    /// <summary>Does the kept raster <paramref name="c"/> show begin..end in raster space (same scale, same instances with
    /// their matrices within 1e-3 raster px, same textures / colour matrices)?</summary>
    private static bool RasterMatches(CachedLayer c, DisplayList dl, int begin, int end, in RasterParams rp)
    {
        int n = end - begin - 1;
        if (c.N != n || c.RScale != rp.Scale || c.Mr.Length < n * 6 || Math.Abs(c.X - rp.X) > 1 || Math.Abs(c.Y - rp.Y) > 1
            || Math.Abs(c.X + c.W - rp.X - rp.W) > 1 || Math.Abs(c.Y + c.H - rp.Y - rp.H) > 1)
            return false;
        if (c.GlyphGen != GlyphAtlas.Generation || c.LutGen != GradientLut.Generation)
            return false;
        Span<float> mr = stackalloc float[6];
        for (int i = 0; i < n; i++)
        {
            int j = begin + 1 + i;
            ref var it = ref dl.Items[j];
            var x = it;
            var y = c.Items[i];
            x.Tex = y.Tex = 0;
            x.Filter = y.Filter = 0;
            x.M00 = x.M01 = x.MTx = x.M10 = x.M11 = x.MTy = 0;
            y.M00 = y.M01 = y.MTx = y.M10 = y.M11 = y.MTy = 0;
            if (!MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref x, 1)).SequenceEqual(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref y, 1))))
                return false;
            var m = rp.Pre * new Css.Affine2(it.M00, it.M10, it.M01, it.M11, it.MTx, it.MTy);
            int o = i * 6;
            if (MathF.Abs(m.A - c.Mr[o]) > 1e-5f || MathF.Abs(m.B - c.Mr[o + 1]) > 1e-5f || MathF.Abs(m.C - c.Mr[o + 2]) > 1e-5f
                || MathF.Abs(m.D - c.Mr[o + 3]) > 1e-5f || MathF.Abs(m.E - c.Mr[o + 4]) > 1e-3f || MathF.Abs(m.F - c.Mr[o + 5]) > 1e-3f)
                return false;
            var t = dl.Tex[j];
            if (!ReferenceEquals(t, c.Tex[i]))
                return false;
            if (t != null && TextureCache.StampOf(t) != c.TexStamp[i])
                return false;
            var f = dl.Filt[j];
            if (f != null || c.Filt[i] != null)
                if (f == null || c.Filt[i] == null || !f.AsSpan().SequenceEqual(c.Filt[i]))
                    return false;
        }
        return true;
    }

    // ── occlusion: an opaque solid fill covering the whole root target hides everything painted before it ──

    private static int _coverFrom = -1, _coverFor = -1;

    /// <summary>The last root-level instance that paints the whole <paramref name="fbW"/>×<paramref name="fbH"/> target with
    /// an opaque colour (coverage 1 at every pixel centre, alpha 255, no colour matrix / rounded clip / radius / rotation),
    /// or −1. Root-level draws and layers before it are skipped: source-over with an opaque source writes the source
    /// exactly (html / body / app-root backgrounds under a full-screen opaque one, like Chrome's occlusion culling).</summary>
    private static int OpaqueCover(DisplayList dl, int fbW, int fbH)
    {
        int depth = 0, found = -1;
        foreach (var op in _ops)
        {
            if (op.Kind == OpKind.Begin)
            {
                depth++;
                continue;
            }
            if (op.Kind == OpKind.End)
            {
                depth--;
                continue;
            }
            if (depth != 0 || op.Kind == OpKind.Backdrop)
                continue;
            var b = _batches[op.Arg];
            for (int i = b.Start + b.Count - 1; i >= b.Start && i > found; i--)
                if (CoversTarget(dl, i, fbW, fbH))
                {
                    found = i;
                    break;
                }
        }
        return found;
    }

    private static bool CoversTarget(DisplayList dl, int i, int fbW, int fbH)
    {
        if (Tileable(dl, i))
            return false;   // [scroll] (its clip is the node's, applied to its tiles)
        ref var it = ref dl.Items[i];
        if (it.Kind != KFill || ((int)it.Flags & FPaintMask) != FSolid || dl.Filt[i] != null || it.Alpha != 1 || it.Extra != 0 || (it.C0 >> 24) != 255)
            return false;
        if (it.Rx0 != 0 || it.Rx1 != 0 || it.Rx2 != 0 || it.Rx3 != 0 || it.Ry0 != 0 || it.Ry1 != 0 || it.Ry2 != 0 || it.Ry3 != 0)
            return false;
        if (it.M01 != 0 || it.M10 != 0 || it.M00 <= 0 || it.M11 <= 0)
            return false;
        float x0 = it.M00 * it.RX + it.MTx, x1 = it.M00 * (it.RX + it.RW) + it.MTx;
        float y0 = it.M11 * it.RY + it.MTy, y1 = it.M11 * (it.RY + it.RH) + it.MTy;
        return x0 <= 0 && y0 <= 0 && x1 >= fbW && y1 >= fbH && it.K0 <= 0 && it.K1 <= 0 && it.K2 >= fbW && it.K3 >= fbH;
    }

    /// <summary>The target the next batches draw into (size, device origin); programs pick it up when they draw.</summary>
    private static bool _rasterMode;
    private static Css.Affine2 _pre;

    private static void SetTarget(Shader sh, float w, float h, float ox, float oy)
    {
        _tw = Math.Max(1, w);
        _th = Math.Max(1, h);
        _tox = ox;
        _toy = oy;
        _rasterMode = false;
        _targetVer++;
    }

    /// <summary>The features instance <paramref name="it"/> needs from the fragment program.</summary>
    private static int Features(in Inst it, bool colourMatrix)
    {
        int k = (int)it.Kind, fl = (int)it.Flags, m;
        if (k == KFill)
        {
            int pt = fl & FPaintMask;
            m = pt == FSolid ? VSolid : pt == FImage ? VImage : VGrad;
        }
        else if (k == KBorder)
            m = VBorder;
        else if (k == KShadow)
            m = VShadow;
        else if (k == KInset)
            m = VInset;
        else
            m = VGlyph | ((fl & 8) != 0 ? VGlyphGrad : 0);
        if (colourMatrix)
            m |= VFilter;
        if (it.Extra != 0)
            m |= VRClip;
        return m;
    }

    private const float SmallBatchArea = 256 * 256;

    private static DomShader Variant(int mask)
    {
        if (_uberOnly || mask == 0)
            mask = VAll;
        if (_variants.TryGetValue(mask, out var v))
            return v;
        v = mask == VAll && _shader != null ? _shader : new DomShader(mask);
        _variants[mask] = v;
        _curProg = null;   // creating it bound it
        return v;
    }

    /// <summary>Split the list into ops: instanced draws (≤ 6 image textures, ≤ 15 colour matrices each) and layer
    /// begin / end commands; write each instance's texture slot / filter index. Layers composited at opacity 0 are
    /// skipped entirely.</summary>
    // ── layer atlas: opacity-only leaf layers render into one shared texture in a pre-pass ──

    private sealed class AtlasJob
    {
        public int Begin, End, X, Y, W, H, AX, AY; public int FirstBatch, BatchCount; public ulong Sig;
    }
    private static readonly List<AtlasJob> _jobs = new();
    private static Texture? _atlasTex;
    private static uint _atlasFbo;
    private static int _atlasW, _atlasH;
    private const int AtlasMaxW = 2048, AtlasMaxH = 4096;

    /// <summary>Is the layer [begin, end] a leaf (no nested layer) composited with opacity only?</summary>
    private static readonly bool _noAtlas = Environment.GetEnvironmentVariable("BDV_DOM_NOATLAS") == "1";
    /// <summary>[perf-dom] Env BDV_DOM_ATLASREDRAW=1: render the layer atlas again whenever the list changes (A/B).</summary>
    private static readonly bool _noAtlasKeep = Environment.GetEnvironmentVariable("BDV_DOM_ATLASREDRAW") == "1";
    // [perf-dom] what the atlas holds: job signature by place (x, y, w, h), for the atlas size it was rendered at
    private static readonly Dictionary<(int ax, int ay, int w, int h), ulong> _held = new();
    private static readonly List<(int ax, int ay, int w, int h)> _heldGone = new();
    private static int _heldW, _heldH;

    private static bool AtlasCandidate(DisplayList dl, int begin, int end)
    {
        if (_noAtlas)
            return false;
        if (dl.Aux[end] is LayerEffect fx && (fx.Steps.Count > 0 || fx.Mask != null || fx.Blend != 0 || fx.Chain != null))
            return false;
        if (ResampleOk(dl, begin, end, out _))
            return false;
        var items = dl.Items;
        for (int k = begin + 1; k < end; k++)
        if (items[k].Kind >= KLayerBegin)
            return false;
        return items[begin].RW <= AtlasMaxW && items[begin].RH <= AtlasMaxH;
    }

    /// <summary>Split the list into ops: instanced draws (≤ 6 image textures, ≤ 15 colour matrices each) and layer
    /// begin / end commands; write each instance's texture slot / filter index. Leaf opacity layers are packed into the
    /// layer atlas (their contents become pre-pass jobs, their end command an ordinary textured instance); layers
    /// composited at opacity 0 are skipped entirely.</summary>
    private static void Plan(DisplayList dl)
    {
        _batchCount = 0;
        _ops.Clear();
        _jobs.Clear();
        var items = dl.Items;
        // pack the atlas jobs (shelves)
        int shelfX = 0, shelfY = 0, shelfH = 0, usedW = 0;
        for (int i = 0; i < dl.Count; i++)
        {
            if (items[i].Kind != KLayerBegin)
                continue;
            int end = i + (int)items[i].Extra;
            if (end <= i || end >= dl.Count)
                continue;
            if (items[end].Alpha <= 0 || !AtlasCandidate(dl, i, end))
                continue;
            int w = Math.Max(1, (int)items[i].RW), h = Math.Max(1, (int)items[i].RH);
            if (shelfX + w > AtlasMaxW)
            {
                shelfY += shelfH + 1;
                shelfX = 0;
                shelfH = 0;
            }
            if (shelfY + h > AtlasMaxH)
                continue;   // full: this one takes the offscreen path
            _jobs.Add(new AtlasJob { Begin = i, End = end, X = (int)items[i].RX, Y = (int)items[i].RY, W = w, H = h, AX = shelfX, AY = shelfY });
            shelfX += w + 1;
            shelfH = Math.Max(shelfH, h);
            usedW = Math.Max(usedW, shelfX);
        }
        int needW = 1, needH = 1;
        if (_jobs.Count > 0)
        {
            needW = Math.Min(AtlasMaxW, NextPow2(usedW));
            needH = Math.Min(AtlasMaxH, NextPow2(shelfY + shelfH));
            EnsureAtlas(Math.Max(needW, _atlasW), Math.Max(needH, _atlasH));
        }
        int jobIdx = 0;
        Batch? cur = null;
        Batch Open(int start, bool main)
        {
            if (_batchCount == _batches.Count)
                _batches.Add(new Batch());
            var b = _batches[_batchCount];
            b.Reset(start);
            if (main)
                _ops.Add(new Op(OpKind.Draw, _batchCount));
            _batchCount++;
            return b;
        }
        // job contents first (their batches are drawn in the pre-pass)
        foreach (var job in _jobs)
        {
            job.FirstBatch = _batchCount;
            Batch? jb = null;
            for (int k = job.Begin + 1; k < job.End; k++)
                AssignSlots(dl, k, ref jb, start => Open(start, false));
            job.BatchCount = _batchCount - job.FirstBatch;
        }
        for (int i = 0; i < dl.Count; i++)
        {
            float kind = items[i].Kind;
            if (jobIdx < _jobs.Count && _jobs[jobIdx].Begin == i)
            {
                // the layer's content is in the atlas: its end command becomes a textured quad sampling it
                var job = _jobs[jobIdx++];
                ref var e = ref items[job.End];
                e.Kind = KFill;
                e.Flags = FImage;
                e.M00 = 1;
                e.M01 = 0;
                e.MTx = 0;
                e.M10 = 0;
                e.M11 = 1;
                e.MTy = 0;
                e.RX = job.X;
                e.RY = job.Y;
                e.RW = job.W;
                e.RH = job.H;
                e.Rx0 = e.Rx1 = e.Rx2 = e.Rx3 = e.Ry0 = e.Ry1 = e.Ry2 = e.Ry3 = 0;
                e.P0 = job.X;
                e.P1 = job.Y;
                e.P2 = job.W;
                e.P3 = job.H;
                e.Q0 = job.AX / (float)_atlasW;
                e.Q1 = 1 - job.AY / (float)_atlasH;
                e.Q2 = (job.AX + job.W) / (float)_atlasW;
                e.Q3 = 1 - (job.AY + job.H) / (float)_atlasH;
                dl.Tex[job.End] = _atlasTex;
                dl.Filt[job.End] = null;
                dl.MarkSlotChanged(job.End);
                i = job.End;
                cur = null;   // batches are contiguous ranges: the skipped content must not fall inside one
                AssignSlots(dl, i, ref cur, start => Open(start, true));
                continue;
            }
            if (kind == KBackdrop)
            {
                cur = null;
                _ops.Add(new Op(OpKind.Backdrop, i));
                continue;
            }   // [backdrop]
            if (kind >= KLayerBegin)
            {
                cur = null;
                if (kind == KLayerBegin)
                {
                    int end = (int)items[i].Extra;   // index of the matching end (patched by the painter, relative)
                    end += i;
                    if (end > i && end < dl.Count && items[end].Alpha <= 0)
                    {
                        i = end;
                        continue;
                    }   // invisible group
                    _ops.Add(new Op(OpKind.Begin, i));
                }
                else
                    _ops.Add(new Op(OpKind.End, i));
                continue;
            }
            if (dl.Tex[i] == _atlasTex && _atlasTex != null && kind == KFill && IsStaleComposite(dl, i))
            {
                // an end command converted by an earlier plan that now takes the offscreen path: restore it
                items[i].Kind = KLayerEnd;
                dl.Tex[i] = null;
                dl.MarkSlotChanged(i);
                cur = null;
                _ops.Add(new Op(OpKind.End, i));
                continue;
            }
            AssignSlots(dl, i, ref cur, start => Open(start, true));
        }
        // [perf-dom] what the damage checks every frame
        _texIdx.Clear();
        _fxIdx.Clear();
        _bdIdx.Clear();
        for (int i = 0; i < dl.Count; i++)
        {
            float kind = items[i].Kind;
            if (dl.Tex[i] != null && !ReferenceEquals(dl.Tex[i], _atlasTex))
                _texIdx.Add(i);
            if (kind == KLayerEnd && dl.Aux[i] is LayerEffect { } fe && (fe.Mask != null || fe.Chain != null))
                _fxIdx.Add(i);
            else if (kind == KBackdrop)
                _bdIdx.Add(i);
        }
    }

    /// <summary>A KFill instance with the atlas texture that is the end of a layer which is not an atlas job this plan.</summary>
    private static bool IsStaleComposite(DisplayList dl, int i)
    {
        foreach (var j in _jobs)
        if (j.End == i)
            return false;
        return true;
    }

    private static int NextPow2(int v)
    {
        int p = 256;
        while (p < v)
            p <<= 1;
        return p;
    }

    private static unsafe void EnsureAtlas(int w, int h)
    {
        if (_atlasTex != null && _atlasW >= w && _atlasH >= h)
            return;
        var gl = Gfx.Ctx;
        if (gl == null)
        {
            _atlasW = w;
            _atlasH = h;
            return;
        }
        _atlasTex ??= Texture.CreateBlank("dom:layer-atlas", 1, 1);
        gl.ActiveTexture(TextureUnit.Texture15);   // scratch unit: never disturb the units a draw has bound
        gl.BindTexture(TextureTarget.Texture2D, _atlasTex.GlHandle);
        gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba8, (uint)w, (uint)h, 0, PixelFormat.Rgba, PixelType.UnsignedByte, null);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        if (_atlasFbo == 0)
            _atlasFbo = gl.GenFramebuffer();
        gl.GetInteger(GetPName.DrawFramebufferBinding, out int prev);
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, _atlasFbo);
        gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, _atlasTex.GlHandle, 0);
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)prev);
        _atlasW = w;
        _atlasH = h;
    }

    /// <summary>Texture slot / filter index of instance <paramref name="i"/> in the current batch (opening batches as needed).</summary>
    private static void AssignSlots(DisplayList dl, int i, ref Batch? cur, Func<int, Batch> open)
    {
        var items = dl.Items;
        cur ??= open(i);
        var tex = dl.Tex[i];
        var filt = dl.Filt[i];
        int slot = 0, fi = 0;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            bool fits = true;
            if (tex != null)
            {
                slot = -1;
                for (int k = 0; k < cur.SlotCount; k++)
                if (ReferenceEquals(cur.Slots[k], tex))
                {
                    slot = k + 2;
                    break;
                }
                if (slot < 0)
                {
                    if (cur.SlotCount < 6)
                    {
                        cur.Slots[cur.SlotCount] = tex;
                        slot = 2 + cur.SlotCount++;
                    }
                    else
                        fits = false;
                }
            }
            if (fits && filt != null)
            {
                fi = -1;
                for (int k = 1; k < cur.FilterCount; k++)
                if (ReferenceEquals(cur.FilterKeys[k], filt))
                {
                    fi = k;
                    break;
                }
                if (fi < 0)
                {
                    if (cur.FilterCount < 16)
                    {
                        fi = cur.FilterCount++;
                        cur.FilterKeys[fi] = filt;
                        var m = filt;
                        // GLSL mat4 column-major: column j = (m[0*5+j], m[1*5+j], m[2*5+j], m[3*5+j])
                        cur.FilterM[fi] = new System.Numerics.Matrix4x4(
                            m[0], m[5], m[10], m[15],
                            m[1], m[6], m[11], m[16],
                            m[2], m[7], m[12], m[17],
                            m[3], m[8], m[13], m[18]);
                        cur.FilterO[fi] = new System.Numerics.Vector4(m[4], m[9], m[14], m[19]);
                    }
                    else
                        fits = false;
                }
            }
            if (fits)
                break;
            cur = open(i);   // start a new batch at this instance and retry
        }
        cur.Mask |= Features(in items[i], filt != null);
        ref var it = ref items[i];
        cur.Area += MathF.Abs(it.RW * it.RH * (it.M00 * it.M11 - it.M01 * it.M10));
        if (items[i].Tex != slot || items[i].Filter != fi)
        {
            items[i].Tex = slot;
            items[i].Filter = fi;
            dl.MarkSlotChanged(i);
        }
        cur.Count = i + 1 - cur.Start;
    }

    /// <summary>[perf-dom] What each atlas job renders: its place and content (painter hashes; texture stamps; the atlas size,
    /// the glyph / gradient tables). A job whose signature the atlas already holds at its place is not rendered again; one
    /// showing a texture without a content stamp is rendered at every submit. True when some visible job must be rendered.</summary>
    private static bool AtlasSigs(DisplayList dl)
    {
        _atlasHasTex = false;
        if (_jobs.Count == 0 || _atlasFbo == 0)
            return false;
        bool keep = !_noAtlasKeep && !Painter.DebugFullRepaint && _heldW == _atlasW && _heldH == _atlasH;
        bool any = !keep;
        ulong tables = 0x84222325CBF29CE4UL ^ (ulong)(uint)_atlasW << 32 ^ (uint)_atlasH;
        tables = tables * 0x9E3779B97F4A7C15UL ^ (ulong)(uint)GlyphAtlas.Generation << 32 ^ (uint)GradientLut.Generation;
        foreach (var job in _jobs)
        {
            ulong js = tables;
            js = (js ^ (ulong)(uint)job.AX << 32 ^ (uint)job.AY) * 0x9E3779B97F4A7C15UL;
            js = (js ^ (ulong)(uint)job.X << 32 ^ (uint)job.Y) * 0x9E3779B97F4A7C15UL;
            js = (js ^ (ulong)(uint)job.W << 32 ^ (uint)job.H) * 0x9E3779B97F4A7C15UL;
            bool live = false;
            for (int k = job.Begin + 1; k < job.End; k++)
            {
                js = (js ^ dl.Hash[k]) * 0xC2B2AE3D27D4EB4FUL;
                if (dl.Tex[k] is { } jt && !ReferenceEquals(jt, _atlasTex))
                {
                    _atlasHasTex = true;
                    long st = TextureCache.StampOf(jt);
                    if (st < 0)
                        live = true;
                    js = (js ^ (ulong)st) * 0xC2B2AE3D27D4EB4FUL;
                }
            }
            job.Sig = live ? ++_atlasNonce | 1UL << 63 : (js ^ js >> 31) | 1;
            if (!any && job.End >= _coverFrom && !(_held.TryGetValue((job.AX, job.AY, job.W, job.H), out ulong hs) && hs == job.Sig))
                any = true;
        }
        return any;
    }

    private static bool _atlasHasTex;
    private static ulong _atlasNonce;

    /// <summary>Render the atlas jobs (layer contents) into the layer atlas.</summary>
    private static unsafe void AtlasPrePass(GfxContext gl, Shader sh)
    {
        if (_jobs.Count == 0 || _atlasFbo == 0)
            return;
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, _atlasFbo);
        gl.Viewport(0, 0, (uint)_atlasW, (uint)_atlasH);
        gl.ClearColor(0, 0, 0, 0);
        // [perf-dom] what each atlas place holds is kept: a job is rendered again only when its place, size, device position or
        // content changed (its rect cleared and drawn under a scissor), and not at all while the opaque cover hides it
        bool keep = !_noAtlasKeep && !Painter.DebugFullRepaint && _heldW == _atlasW && _heldH == _atlasH;
        if (!keep)
        {
            gl.Clear(ClearBufferMask.ColorBufferBit);
            _held.Clear();
            _heldW = _atlasW;
            _heldH = _atlasH;
        }
        int rendered = 0;
        foreach (var job in _jobs)
        {
            if (job.End < _coverFrom)
            {
                Prof.Count("gpu.atlasJobsCovered");
                continue;
            }
            var place = (job.AX, job.AY, job.W, job.H);
            if (_held.TryGetValue(place, out ulong hs) && hs == job.Sig)
            {
                Prof.Count("gpu.atlasJobsKept");
                continue;
            }
            // another job's pixels under this rect are gone
            if (_held.Count > 0)
            {
                _heldGone.Clear();
                foreach (var (hp, _) in _held)
                    if (hp.ax < job.AX + job.W && job.AX < hp.ax + hp.w && hp.ay < job.AY + job.H && job.AY < hp.ay + hp.h)
                        _heldGone.Add(hp);
                foreach (var hp in _heldGone)
                    _held.Remove(hp);
            }
            ScissorRaw(gl, job.AX, _atlasH - job.AY - job.H, job.W, job.H);
            if (keep)
                gl.Clear(ClearBufferMask.ColorBufferBit);
            // atlas pixel = device − layer origin + atlas position
            SetTarget(sh, _atlasW, _atlasH, job.X - job.AX, job.Y - job.AY);
            for (int bi = job.FirstBatch; bi < job.FirstBatch + job.BatchCount; bi++)
                DrawBatch(gl, _batches[bi]);
            _held[place] = job.Sig;
            rendered++;
        }
        ScissorOff(gl);
        Prof.Count("gpu.atlasJobsRendered", rendered);
        _fl[4] += rendered;
        if (_atlasDump is { } dump)
        {
            var px = new byte[_atlasW * _atlasH * 4];
            fixed (byte* pp = px)
                gl.ReadPixels(0, 0, (uint)_atlasW, (uint)_atlasH, PixelFormat.Rgba, PixelType.UnsignedByte, pp);
            using var fs = File.Create(dump);
            new StbImageWriteSharp.ImageWriter().WritePng(px, _atlasW, _atlasH, StbImageWriteSharp.ColorComponents.RedGreenBlueAlpha, fs);
            Console.WriteLine($"[atlas] jobs {_jobs.Count} " + string.Join(" ", _jobs.Select(j => $"({j.X},{j.Y} {j.W}x{j.H} @{j.AX},{j.AY} batches {j.FirstBatch}+{j.BatchCount} items {j.Begin}..{j.End})")));
        }
    }

    private static readonly string? _atlasDump = Environment.GetEnvironmentVariable("BDV_DOM_ATLASDUMP");

    private static unsafe void DrawBatch(GfxContext gl, Batch b, int from = -1, int to = -1)
    {
        if (b.Count == 0)
            return;
        int start = Math.Max(b.Start, from), count = (to < 0 ? b.Start + b.Count : Math.Min(to, b.Start + b.Count)) - start;
        if (count <= 0)
            return;
        // a small batch keeps the bound program when it has every feature the batch needs (a program switch costs the CPU
        // more than the heavier program costs the GPU on a few thousand pixels)
        var v = _curProg != null && (_curProg.Mask & b.Mask) == b.Mask && b.Area < SmallBatchArea ? _curProg : Variant(b.Mask);
        if (!ReferenceEquals(_curProg, v))
        {
            v.Use();
            _curProg = v;
            Prof.Count("gpu.programSwitches");
        }
        if (v.TargetVer != _targetVer)
        {
            v.SetUniform(v.Vp, new System.Numerics.Vector2(_tw, _th));
            v.SetUniform(v.Or, new System.Numerics.Vector2(_tox, _toy));
            v.SetUniform(v.Raster, _rasterMode ? 1 : 0);
            if (_rasterMode)
            {
                v.SetUniform(v.PreA, new System.Numerics.Vector4(_pre.A, _pre.B, _pre.C, _pre.D));
                v.SetUniform(v.PreT, new System.Numerics.Vector2(_pre.E, _pre.F));
            }
            v.TargetVer = _targetVer;
        }
        for (int s2 = 0; s2 < b.SlotCount; s2++)
            if (!ReferenceEquals(_bound[s2], b.Slots[s2]))
            {
                b.Slots[s2]!.Activate(2 + s2);
                _bound[s2] = b.Slots[s2];
            }
        // [webgpu] texture LOD bias (WebGPU samplers have none): the image slots' 2^bias scale the sampling gradients
        if (v.LodScaled && (b.Mask & VImage) != 0)
        {
            float k2 = Slot(b, 0), k3 = Slot(b, 1), k4 = Slot(b, 2), k5 = Slot(b, 3), k6 = Slot(b, 4), k7 = Slot(b, 5);
            v.SetUniform(v.Lod0, new System.Numerics.Vector4(1, 1, k2, k3));
            v.SetUniform(v.Lod1, new System.Numerics.Vector4(k4, k5, k6, k7));
            static float Slot(Batch b, int s) => s < b.SlotCount ? LodScale(b.Slots[s]) : 1;
        }
        if (b.FilterCount > 1)
        {
            fixed (System.Numerics.Matrix4x4* pm = b.FilterM)
                v.SetUniformMatrices(v.Cm, (float*)pm, 4, b.FilterCount);
            fixed (System.Numerics.Vector4* po = b.FilterO)
                v.SetUniformFloats(v.Co, (float*)po, 4, b.FilterCount);
        }
        // [wave 3] WebGPU: the batch's first instance is the draw's base instance (the vertex array stays pointed at instance 0,
        // so its layout and pipeline stay cached); GL 4.1 has no base-instance draws: the attribute pointers move instead
        if (gl.SupportsBaseInstance && !_noBaseInstance)
            gl.DrawArraysInstancedBaseInstance(PrimitiveType.TriangleStrip, 0, 4, (uint)count, (uint)start);
        else
        {
            if (_pointedAt != start)
            {
                PointAttributes(gl, start);
                _pointedAt = start;
            }
            gl.DrawArraysInstanced(PrimitiveType.TriangleStrip, 0, 4, (uint)count);
        }
        GLStats.IncDrawCalls(count * 4);
        DrawCalls++;
    }

    /// <summary>[webgpu] Env BDV_DOM_NOLODSCALE=1: no LOD-bias emulation on WebGPU (A/B comparisons).</summary>
    private static readonly bool _noLodScale = Environment.GetEnvironmentVariable("BDV_DOM_NOLODSCALE") == "1";

    /// <summary>[webgpu] 2^(LOD bias) of a texture the image path samples (on GL the sampler applies the bias).</summary>
    private static float LodScale(Texture? t)
    {
        if (_noLodScale)
            return 1;
        float bias = t == null ? 0 : TextureCache.LodBiasOf(t);
        return bias == 0 ? 1 : MathF.Pow(2, bias);
    }

    /// <summary>[wave 3] Env BDV_DOM_NOBASEINSTANCE=1: re-point the attributes per batch on WebGPU too (A/B; it makes RhiGl
    /// rebuild the vertex layout and look the pipeline up at every batch — wave 2 kept one vertex array per batch start for that,
    /// which base-instance draws replace).</summary>
    private static readonly bool _noBaseInstance = Environment.GetEnvironmentVariable("BDV_DOM_NOBASEINSTANCE") == "1";

    private static unsafe void PointAttributes(GfxContext gl, int firstInstance)
    {
        int off = firstInstance * InstSize;
        for (uint loc = 0; loc < 14; loc++)
        {
            if (loc >= 10)
            {
                gl.VertexAttribPointer(loc, 4, VertexAttribPointerType.UnsignedByte, true, InstSize, (void*)off);
                off += 4;
            }
            else
            {
                gl.VertexAttribPointer(loc, 4, VertexAttribPointerType.Float, false, InstSize, (void*)off);
                off += 16;
            }
        }
    }

    private static unsafe void EnsureGl()
    {
        if (_ready)
            return;
        _ready = true;
        var gl = Gfx.Ctx;
        _shader = new DomShader(VAll);
        _variants[VAll] = _shader;
        _vao = gl.GenVertexArray();
        _vbo = gl.GenBuffer();
        gl.BindVertexArray(_vao);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, _vbo);
        for (uint loc = 0; loc < 14; loc++)
        {
            gl.EnableVertexAttribArray(loc);
            gl.VertexAttribDivisor(loc, 1);
        }
        PointAttributes(gl, 0);
        gl.BindVertexArray(0);
    }

    internal static uint Pack(CColor c, float alpha = 1)
    {
        int a = (int)MathF.Round(Math.Clamp(c.A * alpha, 0, 1) * 255);
        return (uint)(c.R | (c.G << 8) | (c.B << 16) | (a << 24));
    }

    private sealed class DomShader : Shader
    {
        public readonly int Mask;
        public Location Vp, Or, Cm, Co, Raster, PreA, PreT, Lod0, Lod1;
        public int TargetVer = -1;
        /// <summary>[webgpu] The image path scales its sampling gradients by the slots' 2^(LOD bias) (V_LODSCALE): WebGPU
        /// samplers have no LOD bias. Off on GL, whose samplers apply it (the GL program is unchanged).</summary>
        public readonly bool LodScaled;
        public DomShader(int mask) : base("dom" + (mask == VAll ? "" : ":" + mask))
        {
            Mask = mask;
            LenientUniforms = true;   // a variant without a feature has no uniforms for it
            var defs = new System.Text.StringBuilder();
            string[] names = { "V_SOLID", "V_GRAD", "V_IMAGE", "V_BORDER", "V_SHADOW", "V_INSET", "V_GLYPH", "V_GLYPHGRAD", "V_FILTER", "V_RCLIP" };
            for (int b = 0; b < names.Length; b++)
            if ((mask & (1 << b)) != 0)
                defs.Append("#define ").Append(names[b]).Append('\n');
            LodScaled = Gfx.IsRhi && (mask & VImage) != 0;
            if (LodScaled)
                defs.Append("#define V_LODSCALE\n");
            Load(Vert, Frag.Replace("//FEATURES", defs.ToString()));
            Vp = Uniform("u_viewport");
            Or = Uniform("u_origin");
            Cm = Uniform("u_cm[0]");
            Co = Uniform("u_co[0]");
            Raster = Uniform("u_raster");
            PreA = Uniform("u_preA");
            PreT = Uniform("u_preT");
            if (LodScaled)
            {
                Lod0 = Uniform("u_lod0");
                Lod1 = Uniform("u_lod1");
            }
            Use();
            SetUniform("u_clampQuads", Exact ? 0 : 1);
            for (int s = 0; s < 8; s++)
                SetUniform("u_t" + s, s);
            SetUniform("u_gamma", 10);
        }

        private const string Vert = @"#version 410 core
layout(location=0) in vec4 a_rect;
layout(location=1) in vec4 a_m0;
layout(location=2) in vec4 a_m1;
layout(location=3) in vec4 a_rx;
layout(location=4) in vec4 a_ry;
layout(location=5) in vec4 a_p;
layout(location=6) in vec4 a_q;
layout(location=7) in vec4 a_s;
layout(location=8) in vec4 a_clip;
layout(location=9) in vec4 a_misc;
layout(location=10) in vec4 a_c0;
layout(location=11) in vec4 a_c1;
layout(location=12) in vec4 a_c2;
layout(location=13) in vec4 a_c3;
uniform vec2 u_viewport;
uniform vec2 u_origin;
uniform bool u_clampQuads;
uniform bool u_raster;      // drawing a resampled layer's raster: device → raster px through u_preA / u_preT, no clips
uniform vec4 u_preA;
uniform vec2 u_preT;
out vec2 v_local;
out vec2 v_dev;
flat out vec4 v_rect; flat out vec4 v_rx; flat out vec4 v_ry; flat out vec4 v_p; flat out vec4 v_q; flat out vec4 v_s;
flat out vec4 v_clip; flat out vec4 v_misc; flat out vec4 v_c0; flat out vec4 v_c1; flat out vec4 v_c2; flat out vec4 v_c3;
flat out vec2 v_kf;
flat out float v_whole;
void main(){
    // alpha 0 (an opacity-0 element folded into its primitive): it draws nothing (o = col · 0 blends to the same pixel), so
    // its quad is dropped before rasterisation — a full-screen invisible overlay costs no fragments
    if (a_misc.x <= 0.0) { gl_Position = vec4(2.0, 2.0, 2.0, 1.0); return; }
    vec2 corner = vec2(float(gl_VertexID & 1), float((gl_VertexID >> 1) & 1));
    float kind = a_m0.w;
    // AA padding in local units (~1.5 device px); shadows get their blur reach
    float sx = length(vec2(a_m0.x, a_m1.x)), sy = length(vec2(a_m0.y, a_m1.y));
    float pad = 1.5 / max(min(sx, sy), 1e-4);
    if (kind == 2.0) pad += a_p.x * 3.0 + 2.0;
    if (kind == 4.0) pad = 0.0;
    // a square-cornered fill whose device rect lies on whole pixels under a unit-scale translation covers every pixel
    // centre inside it fully (coverage is exactly 1 there and 0 outside): no anti-aliasing fringe, no coverage maths
    float x0d = a_rect.x + a_m0.z, y0d = a_rect.y + a_m1.z;
    bool whole = u_clampQuads && !u_raster && kind == 0.0 && a_m0.x == 1.0 && a_m1.y == 1.0 && a_m0.y == 0.0 && a_m1.x == 0.0
        && a_rx == vec4(0.0) && a_ry == vec4(0.0) && fract(x0d) == 0.0 && fract(y0d) == 0.0
        && fract(x0d + a_rect.z) == 0.0 && fract(y0d + a_rect.w) == 0.0;
    if (whole) pad = 0.0;
    vec2 local = a_rect.xy - pad + corner * (a_rect.zw + 2.0 * pad);
    vec2 dev = vec2(a_m0.x * local.x + a_m0.y * local.y + a_m0.z, a_m1.x * local.x + a_m1.y * local.y + a_m1.z);
    // an axis-aligned quad is cut to its clip rect, widened to whole pixels (fragments whose centre is outside the clip
    // are discarded anyway): an off-screen / overflow-clipped part costs nothing. Corners inside keep their exact values.
    if (u_clampQuads && !u_raster && a_m0.y == 0.0 && a_m1.x == 0.0 && a_m0.x != 0.0 && a_m1.y != 0.0) {
        vec2 c = clamp(dev, floor(a_clip.xy), ceil(a_clip.zw));
        if (c.x != dev.x) { dev.x = c.x; local.x = (c.x - a_m0.z) / a_m0.x; }
        if (c.y != dev.y) { dev.y = c.y; local.y = (c.y - a_m1.z) / a_m1.y; }
    }
    if (u_raster) dev = vec2(u_preA.x * dev.x + u_preA.z * dev.y + u_preT.x, u_preA.y * dev.x + u_preA.w * dev.y + u_preT.y);
    vec2 dp = dev - u_origin;
    gl_Position = vec4(dp.x / u_viewport.x * 2.0 - 1.0, 1.0 - dp.y / u_viewport.y * 2.0, 0.0, 1.0);
    v_local = local; v_dev = dev;
    v_rect = a_rect; v_rx = a_rx; v_ry = a_ry; v_p = a_p; v_q = a_q; v_s = a_s; v_clip = a_clip; v_misc = a_misc;
    v_c0 = a_c0; v_c1 = a_c1; v_c2 = a_c2; v_c3 = a_c3;
    v_kf = vec2(kind, a_m1.w);
    v_whole = whole ? 1.0 : 0.0;
}";

        // The fragment program, specialised per batch: //FEATURES becomes the #defines of the features the batch's
        // instances use (see Features), so a run of solid fills does not pay for gradients, images, borders, shadows,
        // glyphs and colour matrices (the full program's register / varying load made a 1600×900 solid fill cost ~7× a
        // trivial one on Apple GPUs). Every feature block is the full program's code, unchanged.
        internal const string Frag = @"#version 410 core
//FEATURES
#if defined(V_SOLID) || defined(V_GRAD) || defined(V_IMAGE)
#define V_FILL
#endif
in vec2 v_local;
in vec2 v_dev;
flat in vec4 v_rect; flat in vec4 v_rx; flat in vec4 v_ry; flat in vec4 v_p; flat in vec4 v_q; flat in vec4 v_s;
flat in vec4 v_clip; flat in vec4 v_misc; flat in vec4 v_c0; flat in vec4 v_c1; flat in vec4 v_c2; flat in vec4 v_c3;
flat in vec2 v_kf;
flat in float v_whole;
uniform sampler2D u_t0; uniform sampler2D u_t1; uniform sampler2D u_t2; uniform sampler2D u_t3;
uniform sampler2D u_t4; uniform sampler2D u_t5; uniform sampler2D u_t6; uniform sampler2D u_t7;
uniform mat4 u_cm[16];
uniform vec4 u_co[16];
uniform sampler2D u_gamma;
uniform bool u_raster;
out vec4 o;

#ifdef V_IMAGE
vec4 tex(int s, vec2 uv){
    if (s == 2) return texture(u_t2, uv);
    if (s == 3) return texture(u_t3, uv);
    if (s == 4) return texture(u_t4, uv);
    if (s == 5) return texture(u_t5, uv);
    if (s == 6) return texture(u_t6, uv);
    if (s == 7) return texture(u_t7, uv);
    if (s == 1) return texture(u_t1, uv);
    return texture(u_t0, uv);
}
#ifdef V_LODSCALE
uniform vec4 u_lod0;
uniform vec4 u_lod1;
#endif
vec4 texG(int s, vec2 uv, vec2 gx, vec2 gy){
#ifdef V_LODSCALE
    // [webgpu] the texture's LOD bias (GL: a sampler parameter; WebGPU samplers have none): λ + bias = log2(2^bias · ρ)
    float k = s == 2 ? u_lod0.z : s == 3 ? u_lod0.w : s == 4 ? u_lod1.x : s == 5 ? u_lod1.y : s == 6 ? u_lod1.z : s == 7 ? u_lod1.w : 1.0;
    gx *= k; gy *= k;
#endif
    if (s == 2) return textureGrad(u_t2, uv, gx, gy);
    if (s == 3) return textureGrad(u_t3, uv, gx, gy);
    if (s == 4) return textureGrad(u_t4, uv, gx, gy);
    if (s == 5) return textureGrad(u_t5, uv, gx, gy);
    if (s == 6) return textureGrad(u_t6, uv, gx, gy);
    if (s == 7) return textureGrad(u_t7, uv, gx, gy);
    if (s == 1) return textureGrad(u_t1, uv, gx, gy);
    return textureGrad(u_t0, uv, gx, gy);
}
vec4 texF(int s, ivec2 p){
    if (s == 2) return texelFetch(u_t2, p, 0);
    if (s == 3) return texelFetch(u_t3, p, 0);
    if (s == 4) return texelFetch(u_t4, p, 0);
    if (s == 5) return texelFetch(u_t5, p, 0);
    if (s == 6) return texelFetch(u_t6, p, 0);
    if (s == 7) return texelFetch(u_t7, p, 0);
    if (s == 1) return texelFetch(u_t1, p, 0);
    return texelFetch(u_t0, p, 0);
}
ivec2 texSize(int s){
    if (s == 2) return textureSize(u_t2, 0);
    if (s == 3) return textureSize(u_t3, 0);
    if (s == 4) return textureSize(u_t4, 0);
    if (s == 5) return textureSize(u_t5, 0);
    if (s == 6) return textureSize(u_t6, 0);
    if (s == 7) return textureSize(u_t7, 0);
    if (s == 1) return textureSize(u_t1, 0);
    return textureSize(u_t0, 0);
}
#endif
// premultiplied colours are 8-bit in Chrome (Skia lowp): quantize like it, or a 35 % overlay lands one level off
vec4 pm(vec4 c){ return vec4(floor(c.rgb * c.a * 255.0 + 0.5) / 255.0, c.a); }

// rounded rect with elliptical corners; p relative to the centre, b = half size
// [radii] ClipRadii.Pack: r >= 0 → every corner r; else −(code + 1), code = tl | tr << 5 | br << 10 | bl << 15 | e << 20
// (5-bit radii in units of 2^e device px)
vec4 clipRadii(float e){
    if (e >= 0.0) return vec4(e);
    float c = -e - 1.0;
    float ex = floor(c / 1048576.0);
    float rest = c - ex * 1048576.0;
    vec4 q = vec4(mod(rest, 32.0), mod(floor(rest / 32.0), 32.0), mod(floor(rest / 1024.0), 32.0), floor(rest / 32768.0));
    return q * exp2(ex);
}
float sdRRect(vec2 p, vec2 b, vec4 rx, vec4 ry){
    vec2 r = p.x < 0.0 ? (p.y < 0.0 ? vec2(rx.x, ry.x) : vec2(rx.w, ry.w)) : (p.y < 0.0 ? vec2(rx.y, ry.y) : vec2(rx.z, ry.z));
    vec2 q = abs(p) - b + r;
    if (q.x > 0.0 && q.y > 0.0) {
        if (r.x <= 0.0 || r.y <= 0.0) return length(q);
        vec2 qr = q / r;
        float k0 = length(qr);
        float k1 = length(q / (r * r));
        return k0 * (k0 - 1.0) / max(k1, 1e-6);
    }
    return max(abs(p.x) - b.x, abs(p.y) - b.y);
}
float cov(float d){ float w = max(length(vec2(dFdx(d), dFdy(d))), 1e-4); return clamp(0.5 - d / w, 0.0, 1.0); }
#if defined(V_SHADOW) || defined(V_INSET)
float erfa(float x){ float s = sign(x), a = abs(x); float t = 1.0 + (0.278393 + (0.230389 + 0.078108 * (a * a)) * a) * a; t *= t; return s - s / (t * t); }
#endif
#ifdef V_GRAD
float dither(){
    uint X = uint(gl_FragCoord.x), Y = uint(gl_FragCoord.y) ^ X;
    uint M = (Y & 1u) << 5 | (X & 1u) << 4 | (Y & 2u) << 2 | (X & 2u) << 1 | (Y & 4u) >> 1 | (X & 4u) >> 2;
    return (float(M) * (2.0 / 128.0) - 63.0 / 128.0) * (1.0 / 255.0);
}
#endif

#if defined(V_GRAD) || defined(V_GLYPHGRAD)
vec4 lut(float f, float row){
    f = clamp(f, 0.0, 1.0) * 1023.0;
    float i0 = floor(f);
    float i1 = min(i0 + 1.0, 1023.0);
    vec4 a = texelFetch(u_t1, ivec2(int(i0), int(row)), 0);
    vec4 b = texelFetch(u_t1, ivec2(int(i1), int(row)), 0);
    return mix(a, b, f - i0);
}
#endif

#ifdef V_GLYPHGRAD
// a gradient over a tile (x, y, w, h) — glyphs filled by an ancestor's background-clip: text gradient (kind 1 linear,
// 2 radial, 3 conic; geometry in v_q, LUT row / t0 / t1 in v_s)
vec4 gradAt(vec2 p, int gk, bool rep, vec4 tile){
    vec2 tl = p - tile.xy;
    float t;
    if (gk == 1) t = (tl.x - v_q.x) * v_q.z + (tl.y - v_q.y) * v_q.w;
    else if (gk == 2) t = length((tl - v_q.xy) * v_q.zw);
    else {
        vec2 d = tl - v_q.xy;
        float a = atan(d.x, -d.y);
        t = fract((a - v_q.z) / 6.28318530718);
    }
    float f = (t - v_s.y) / max(v_s.z - v_s.y, 1e-6);
    if (rep) f = fract(f);
    return lut(f, v_s.x);
}
#endif

#ifdef V_FILL
// gdx / gdy: screen derivatives of the local position, taken in uniform control flow at the top of main() (texture LOD
// from implicit derivatives is undefined after the tile / clip branches and would pick a wrong mip at tile edges)
vec4 paint(vec2 p, int flags, vec2 gdx, vec2 gdy){
    int pt = flags & 7;
    if (pt == 0) return pm(v_c0);
#if defined(V_IMAGE) || defined(V_GRAD)
    // images: the anti-aliasing fringe outside the drawn rect samples the edge texels (Skia's drawImageRect src subset)
    if (pt == 4) p = clamp(p, v_rect.xy, v_rect.xy + max(v_rect.zw - 1e-3, vec2(0.0)));
    vec2 tp = p - v_p.xy;
    vec2 ts = max(v_p.zw, vec2(1e-5));
    vec2 u = tp / ts;
    // outside a non-repeating tile: transparent, except in the anti-aliasing fringe of an edge the tile shares with the
    // instance rect (pixel centres just outside a fractional edge): that edge's coverage comes from the rect, the colour
    // from the edge texel
    if ((flags & 8) != 0) u.x = fract(u.x);
    else if (u.x < 0.0 || u.x > 1.0) {
        bool share = u.x < 0.0 ? abs(v_p.x - v_rect.x) < 1e-3 : abs(v_p.x + v_p.z - v_rect.x - v_rect.z) < 1e-3;
        if (!share) return vec4(0.0);
        u.x = clamp(u.x, 0.0, 1.0);
    }
    if ((flags & 16) != 0) u.y = fract(u.y);
    else if (u.y < 0.0 || u.y > 1.0) {
        bool share = u.y < 0.0 ? abs(v_p.y - v_rect.y) < 1e-3 : abs(v_p.y + v_p.w - v_rect.y - v_rect.w) < 1e-3;
        if (!share) return vec4(0.0);
        u.y = clamp(u.y, 0.0, 1.0);
    }
    vec2 tl = u * ts;
#ifdef V_IMAGE
    if (pt == 4) {
        vec2 uv = mix(v_q.xy, v_q.zw, u);
        int s = int(v_misc.z + 0.5);
        if ((flags & 32) != 0) {
            ivec2 sz = texSize(s);
            vec2 px = clamp(floor(uv * vec2(sz)), vec2(0.0), vec2(sz) - 1.0);
            return texF(s, ivec2(px));
        }
        vec2 k = (v_q.zw - v_q.xy) / ts;
        return texG(s, uv, gdx * k, gdy * k);
    }
#endif
#ifdef V_GRAD
    float t;
    if (pt == 1) t = (tl.x - v_q.x) * v_q.z + (tl.y - v_q.y) * v_q.w;
    else if (pt == 2) t = length((tl - v_q.xy) * v_q.zw);
    else {
        vec2 d = tl - v_q.xy;
        float a = atan(d.x, -d.y);
        t = fract((a - v_q.z) / 6.28318530718);
    }
    float f = (t - v_s.y) / max(v_s.z - v_s.y, 1e-6);
    if ((flags & 64) != 0) f = fract(f);
    vec4 c = lut(f, v_s.x);
    c.rgb += dither() * c.a;
    return c;
#endif
#endif
    return vec4(0.0);
}
#endif

void main(){
    vec2 gdx = dFdx(v_local), gdy = dFdy(v_local);
    if (!u_raster && (v_dev.x < v_clip.x || v_dev.y < v_clip.y || v_dev.x >= v_clip.z || v_dev.y >= v_clip.w)) discard;
    int kind = int(v_kf.x + 0.5);
    int flags = int(v_kf.y + 0.5);
    vec2 half_ = v_rect.zw * 0.5;
    vec2 c = v_local - (v_rect.xy + half_);
    vec4 col = vec4(0.0);
#ifdef V_FILL
    if (kind == 0) {
        if (v_whole > 0.5) col = paint(v_local, flags, gdx, gdy);
        else {
            float d = sdRRect(c, half_, v_rx, v_ry);
            float a = (flags & 512) != 0 ? (d <= 0.0 ? 1.0 : 0.0) : cov(d);
            if (a <= 0.0) discard;
            col = paint(v_local, flags, gdx, gdy) * a;
        }
    }
#endif
#ifdef V_BORDER
    if (kind == 1) {
        float t = v_p.x, r = v_p.y, b = v_p.z, l = v_p.w;
        float dO = sdRRect(c, half_, v_rx, v_ry);
        vec2 ih = half_ - vec2(l + r, t + b) * 0.5;
        vec2 ic = c - vec2(l - r, t - b) * 0.5;
        float inner = 0.0;
        if (ih.x > 0.0 && ih.y > 0.0) {
            vec4 irx = max(v_rx - vec4(l, r, r, l), 0.0);
            vec4 iry = max(v_ry - vec4(t, t, b, b), 0.0);
            inner = cov(sdRRect(ic, ih, irx, iry));
        }
        // ring coverage = outer − inner (an edge the two share, a zero-width side, cancels exactly even when rotated)
        float a = clamp(cov(dO) - inner, 0.0, 1.0);
        if (a <= 0.0) discard;
        // which side: smallest distance normalised by that side's width (the outer→inner corner diagonals)
        vec2 bp = v_local - v_rect.xy;
        float dt = t > 0.0 ? bp.y / t : 1e9, dr = r > 0.0 ? (v_rect.z - bp.x) / r : 1e9;
        float db = b > 0.0 ? (v_rect.w - bp.y) / b : 1e9, dl = l > 0.0 ? bp.x / l : 1e9;
        vec4 sc = v_c0; float m = dt; float along = bp.x; float w = t; float len = v_rect.z;
        if (dr < m) { m = dr; sc = v_c1; along = bp.y; w = r; len = v_rect.w; }
        if (db < m) { m = db; sc = v_c2; along = bp.x; w = b; len = v_rect.z; }
        if (dl < m) { m = dl; sc = v_c3; along = bp.y; w = l; len = v_rect.w; }
        if ((flags & 384) != 0 && w > 0.0 && v_s.z > 0.5) {
            // [dom-fixes] a rounded box: Blink strokes the border's centre-line rounded rect with one dash pattern (dash v_s.x,
            // period v_s.y — the gap fitted to the whole path), starting where the top edge leaves the top-left corner and
            // running clockwise through the corner arcs; dash ends are anti-aliased along the path
            float X0 = l * 0.5, Y0 = t * 0.5, X1 = v_rect.z - r * 0.5, Y1 = v_rect.w - b * 0.5;
            vec4 crx = max(v_rx - vec4(l, r, r, l) * 0.5, 0.0);
            vec4 cry = max(v_ry - vec4(t, t, b, b) * 0.5, 0.0);
            float topL = (X1 - crx.y) - (X0 + crx.x), rightL = (Y1 - cry.z) - (Y0 + cry.y);
            float botL = (X1 - crx.z) - (X0 + crx.w), leftL = (Y1 - cry.w) - (Y0 + cry.x);
            vec4 arc = 0.78539816 * (3.0 * (crx + cry) - sqrt(max((3.0 * crx + cry) * (crx + 3.0 * cry), 0.0)));   // quarter ellipse (Ramanujan)
            float s0 = topL, s1 = s0 + arc.y, s2 = s1 + rightL, s3 = s2 + arc.z, s4 = s3 + botL, s5 = s4 + arc.w, s6 = s5 + leftL;
            float s;
            vec2 q;
            if (bp.x > X1 - crx.y && bp.y < Y0 + cry.y && crx.y > 0.0) { q = (bp - vec2(X1 - crx.y, Y0 + cry.y)) / max(vec2(crx.y, cry.y), 1e-4); s = s0 + arc.y * clamp(atan(q.x, -q.y) / 1.5707963, 0.0, 1.0); }
            else if (bp.x > X1 - crx.z && bp.y > Y1 - cry.z && crx.z > 0.0) { q = (bp - vec2(X1 - crx.z, Y1 - cry.z)) / max(vec2(crx.z, cry.z), 1e-4); s = s2 + arc.z * clamp(atan(q.y, q.x) / 1.5707963, 0.0, 1.0); }
            else if (bp.x < X0 + crx.w && bp.y > Y1 - cry.w && crx.w > 0.0) { q = (bp - vec2(X0 + crx.w, Y1 - cry.w)) / max(vec2(crx.w, cry.w), 1e-4); s = s4 + arc.w * clamp(atan(-q.x, q.y) / 1.5707963, 0.0, 1.0); }
            else if (bp.x < X0 + crx.x && bp.y < Y0 + cry.x && crx.x > 0.0) { q = (bp - vec2(X0 + crx.x, Y0 + cry.x)) / max(vec2(crx.x, cry.x), 1e-4); s = s6 + arc.x * clamp(atan(-q.y, -q.x) / 1.5707963, 0.0, 1.0); }
            else if (m == dt) s = bp.x - (X0 + crx.x);
            else if (m == dr) s = s1 + (bp.y - (Y0 + cry.y));
            else if (m == db) s = s3 + ((X1 - crx.z) - bp.x);
            else s = s5 + ((Y1 - cry.w) - bp.y);
            float dash = v_s.x, period = v_s.y;
            float ph = mod(s, period);
            float sd = ph < dash ? min(ph, dash - ph) : -min(ph - dash, period - ph);
            a *= clamp(0.5 + sd, 0.0, 1.0);
            if (a <= 0.0) discard;
        }
        else if ((flags & 384) != 0 && w > 0.0) {
            // dashes: Chrome-like 3·width dashes (dotted: width) with gaps fitted to the side length
            float dash = (flags & 256) != 0 ? w : max(3.0 * w, 1.0);
            float n = max(1.0, floor((len + dash) / (2.0 * dash)));
            float period = len / (n * 2.0 - 1.0);
            float ph = mod(along, period * 2.0);
            if (ph > period) discard;
        }
        col = pm(sc) * a;
    }
#endif
#ifdef V_SHADOW
    if (kind == 2) {
        // outer shadow: blurred rounded rect (Gaussian σ = blur / 2), cut out under the element
        float sigma = v_p.x;
        float d = sdRRect(c, half_, v_rx, v_ry);
        float a = sigma < 0.25 ? cov(d) : 0.5 - 0.5 * erfa(d / (sigma * 1.41421356));
        if ((flags & 1024) != 0) {
            vec2 eh = v_q.zw * 0.5;
            vec2 ec = v_local - (v_q.xy + eh);
            float de = sdRRect(ec, eh, max(v_rx - v_p.y, 0.0), max(v_ry - v_p.y, 0.0));
            a *= 1.0 - cov(de);
        }
        if (a <= 0.001) discard;
        col = pm(v_c0) * a;
    }
#endif
#ifdef V_INSET
    if (kind == 3) {
        // inset shadow: inside the padding box (rect, radii), 1 − blurred hole (q = hole rect)
        float d = sdRRect(c, half_, v_rx, v_ry);
        float clipA = cov(d);
        if (clipA <= 0.0) discard;
        float sigma = v_p.x;
        vec2 hh = v_q.zw * 0.5;
        vec2 hc = v_local - (v_q.xy + hh);
        float dh = sdRRect(hc, max(hh, vec2(0.0)), max(v_rx - v_p.y, 0.0), max(v_ry - v_p.y, 0.0));
        float hole = (v_q.z <= 0.0 || v_q.w <= 0.0) ? 0.0 : (sigma < 0.25 ? cov(dh) : 0.5 - 0.5 * erfa(dh / (sigma * 1.41421356)));
        float a = (1.0 - hole) * clipA;
        if (a <= 0.001) discard;
        col = pm(v_c0) * a;
    }
#endif
#ifdef V_GLYPH
    if (kind == 4) {
        // glyph: coverage atlas (slot 0)
        vec2 u = (v_local - v_rect.xy) / max(v_rect.zw, vec2(1e-5));
        vec2 uv = mix(v_p.xy, v_p.zw, u);
        float a = texture(u_t0, uv).r;
        if (a <= 0.0) discard;
        // Chrome's text contrast: coverage through the table of the text colour's luminance level (flags 0..3)
        a = texelFetch(u_gamma, ivec2(int(a * 255.0 + 0.5), flags & 3), 0).r;
#ifdef V_GLYPHGRAD
        // flag 8: the glyph shows a gradient (background-clip: text) over the tile in v_rx
        col = (flags & 8) != 0 ? gradAt(v_local, (flags >> 4) & 3, (flags & 64) != 0, v_rx) * a : pm(v_c0) * a;
#else
        col = pm(v_c0) * a;
#endif
    }
#endif
#ifdef V_FILTER
    int fi = int(v_misc.y + 0.5);
    if (fi > 0) {
        // CSS filter colour matrices act on straight-alpha colour
        vec4 sc = vec4(col.a > 0.0 ? col.rgb / col.a : vec3(0.0), col.a);
        vec4 r = clamp(u_cm[fi] * sc + u_co[fi], 0.0, 1.0);
        col = vec4(r.rgb * r.a, r.a);
    }
#endif
#ifdef V_RCLIP
    if (v_misc.w != 0.0 && !u_raster) {
        // rounded overflow clip (device px): the clip rect with its corner radii (one value, or ClipRadii's packed four)
        vec2 ch = (v_clip.zw - v_clip.xy) * 0.5;
        vec4 cr = clipRadii(v_misc.w);
        float d = sdRRect(v_dev - (v_clip.xy + ch), ch, cr, cr);
        col *= clamp(0.5 - d, 0.0, 1.0);
    }
#endif
    o = col * v_misc.x;
}";
    }
}

/// <summary>
/// A frame's paint output: instances in paint order (with the texture / colour-matrix each one needs) and the hit-test
/// records. The painter keeps two and swaps them each build, copying unchanged paint units from the previous one.
/// </summary>
internal sealed class DisplayList
{
    public DomGpu.Inst[] Items = new DomGpu.Inst[4096];
    public Texture?[] Tex = new Texture?[4096];
    public float[]?[] Filt = new float[]?[4096];
    /// <summary>Command payloads (a layer's <see cref="LayerEffect"/>).</summary>
    public object?[] Aux = new object?[4096];
    /// <summary>[perf-dom] Damage metadata, per instance, computed when the list is built (<see cref="FinalizeMeta"/>) and
    /// carried by copies: a content hash of what the painter emitted (texture slot / colour-matrix indices excluded) and the
    /// device-pixel rect the instance can write (quad + anti-aliasing / shadow reach, cut to its clip; whole pixels).</summary>
    public ulong[] Hash = new ulong[4096];
    public Damage.Box[] Bounds = new Damage.Box[4096];
    /// <summary>[casino] Per instance: 1 when its box was painted animating (<see cref="LayoutBox.PAnim"/>), carried by
    /// copies; DomGpu keeps such instances out of the static-run rasters.</summary>
    public byte[] Anim = new byte[4096];
    /// <summary>[scroll] Per instance: the translation node it was painted in (<see cref="Nodes"/>; 0: device space), whether its
    /// device clip includes the node's clip (<see cref="NClipped"/>: drawn directly — animating, a texture without upload
    /// stamps — instead of from the node's tiles), its node-space translation and clip (<see cref="NodeInst"/>) and its node-space
    /// bounds; carried by copies. Items hold the device-space instance (node space + the node's offset).</summary>
    public ushort[] Node = new ushort[4096];
    public byte[] NFlag = new byte[4096];
    public NodeInst[] NInfo = new NodeInst[4096];
    public Damage.Box[] NBounds = new Damage.Box[4096];
    internal const byte NClipped = 1;
    /// <summary>[scroll] The translation nodes this list was built with (index = node id; [0] unused): offset and clip, device px.</summary>
    public ScrollNode[] Nodes = new ScrollNode[16];
    public int NodeCount;
    /// <summary>[perf-dom] Built as a copy of the previous list with only patched layer alphas (no new instances).</summary>
    public bool PatchOnly;
    /// <summary>[perf-dom] Ranges copied from the previous list: (index here, index there, count), in order.</summary>
    public readonly List<(int dst, int src, int n)> Copies = new();
    private readonly List<(int a, int b)> _emitted = new();
    public int Count;
    public HitTester.Hit[] Hits = new HitTester.Hit[1024];
    public int HitCount;
    /// <summary>Bumped whenever the content changes (the GPU re-uploads).</summary>
    public int Version;
    /// <summary>Instance ranges whose content may differ from the same index of the previous list (the GPU buffer holds
    /// the previous list): emitted instances and copies that moved.</summary>
    public readonly List<(int start, int end)> Changed = new();

    /// <summary>Built from the previous list by copying (else the whole buffer is re-uploaded).</summary>
    public bool Incremental;
    /// <summary>The Version of the list this one was built from (Changed is relative to it).</summary>
    public int BaseVersion = -1;
    private static int _versions;

    internal void MarkSlotChanged(int i)
    {
        // Plan runs in index order: extend / append keeping Changed sorted
        for (int k = Changed.Count - 1; k >= 0; k--)
        {
            var (a, b) = Changed[k];
            if (i >= a && i < b)
                return;
            if (i >= b)
            {
                if (i <= b + 32)
                    Changed[k] = (a, i + 1);
                else
                    Changed.Insert(k + 1, (i, i + 1));
                return;
            }
        }
        Changed.Insert(0, (i, i + 1));
    }

    private void MarkChanged(int start, int end)
    {
        if (end <= start)
            return;
        if (Changed.Count > 0)
        {
            var (a, b) = Changed[^1];
            if (start <= b + 32)
            {
                Changed[^1] = (a, Math.Max(b, end));
                return;
            }
        }
        Changed.Add((start, end));
    }

    public void Clear()
    {
        Array.Clear(Tex, 0, Count);
        Array.Clear(Filt, 0, Count);
        Array.Clear(Aux, 0, Count);
        Array.Clear(Hits, 0, HitCount);
        Count = 0;
        HitCount = 0;
        _pendSrc = null;
        _pendN = _pendHN = 0;
        Changed.Clear();
        Copies.Clear();
        _emitted.Clear();
        PatchOnly = false;
        Version = ++_versions;
    }

    /// <summary>[perf-dom] The list is changed in place from here on (composite alphas of layers patched): a new version built
    /// from the previous one, with only <see cref="Repatched"/> instances changed.</summary>
    public void NewVersionInPlace()
    {
        BaseVersion = Version;
        Version = ++_versions;
        Incremental = true;
        PatchOnly = true;
        Changed.Clear();
    }

    /// <summary>[perf-dom] Instance <paramref name="i"/> was changed in place: its metadata is recomputed, the GPU buffer takes it.</summary>
    public void Repatched(int i)
    {
        Meta(i);
        MarkSlotChanged(i);
    }

    /// <summary>[scroll] Instances [a, b) were changed in place (Changed stays sorted: the GPU uploads one span covering it).</summary>
    internal void MarkRangeChanged(int a, int b)
    {
        if (b <= a)
            return;
        int k = 0;
        while (k < Changed.Count && Changed[k].end < a)
            k++;
        int s = a, e = b;
        while (k < Changed.Count && Changed[k].start <= e)
        {
            s = Math.Min(s, Changed[k].start);
            e = Math.Max(e, Changed[k].end);
            Changed.RemoveAt(k);
        }
        Changed.Insert(k, (s, e));
    }

    /// <summary>[perf-dom] Hash + bounds of the instances emitted (not copied) since <see cref="Clear"/>.</summary>
    public void FinalizeMeta()
    {
        foreach (var (a, b) in _emitted)
            for (int i = a, e = Math.Min(b, Count); i < e; i++)
                Meta(i);
        _emitted.Clear();
    }

    /// <summary>[perf-dom] Damage metadata of instance <paramref name="i"/>. [scroll] A node instance hashes its node-space form
    /// (a scroll / sticky move changes no hash: the node's clip is damaged instead) and keeps its node-space bounds.</summary>
    internal void Meta(int i)
    {
        if (Node[i] == 0)
        {
            Hash[i] = Damage.HashOf(this, i);
            Bounds[i] = Damage.BoundsOf(in Items[i]);
            return;
        }
        var ns = NodeSpace(i);
        Hash[i] = Damage.HashOf(this, i, in ns) ^ ((ulong)Node[i] << 48 | (ulong)NFlag[i] << 40);
        NBounds[i] = Damage.BoundsOf(in ns);
        Bounds[i] = DeviceBounds(i);
    }

    /// <summary>[scroll] Instance <paramref name="i"/> in its node's space (translation and clip without the node's offset).</summary>
    internal DomGpu.Inst NodeSpace(int i)
    {
        var it = Items[i];
        ref var n = ref NInfo[i];
        it.MTx = n.Tx;
        it.MTy = n.Ty;
        it.K0 = n.K0;
        it.K1 = n.K1;
        it.K2 = n.K2;
        it.K3 = n.K3;
        it.Extra = n.R;
        return it;
    }

    /// <summary>[scroll] The device pixels a node instance can write: its node-space bounds moved by the node's offset, within
    /// the node's clip (an instance drawn directly is clipped by its device clip already).</summary>
    internal Damage.Box DeviceBounds(int i)
    {
        if ((NFlag[i] & NClipped) != 0)
            return Damage.BoundsOf(in Items[i]);
        ref var nd = ref Nodes[Node[i]];
        var b = NBounds[i];
        if (b.Empty)
            return default;
        int ox = (int)nd.OffX, oy = (int)nd.OffY;
        return new Damage.Box(b.X0 + ox, b.Y0 + oy, b.X1 + ox, b.Y1 + oy).Intersect(nd.ClipBox);
    }

    /// <summary>[scroll] The device form of node instance <paramref name="i"/> for this list's node table (offset, clip).</summary>
    internal void ToDevice(int i)
    {
        ref var it = ref Items[i];
        ref var n = ref NInfo[i];
        ref var nd = ref Nodes[Node[i]];
        it.MTx = n.Tx + nd.OffX;
        it.MTy = n.Ty + nd.OffY;
        if ((NFlag[i] & NClipped) != 0)
            nd.Clip(n.K0, n.K1, n.K2, n.K3, n.R, out it.K0, out it.K1, out it.K2, out it.K3, out it.Extra);
        else
        {
            it.K0 = n.K0 + nd.OffX;
            it.K1 = n.K1 + nd.OffY;
            it.K2 = n.K2 + nd.OffX;
            it.K3 = n.K3 + nd.OffY;
            it.Extra = n.R;
        }
        Bounds[i] = DeviceBounds(i);   // (the draw ops' boxes, lifting: where it is now)
    }

    /// <summary>[scroll] Drop the instances from <paramref name="count"/> and the hits from <paramref name="hitCount"/> (added
    /// only to be copied elsewhere in the list): the emitted / changed ranges forget them.</summary>
    internal void Truncate(int count, int hitCount)
    {
        if (_pendSrc != null)
            FlushCopies();
        Count = count;
        HitCount = hitCount;
        for (int k = _emitted.Count - 1; k >= 0 && _emitted[k].b > count; k--)
            if (_emitted[k].a >= count)
                _emitted.RemoveAt(k);
            else
                _emitted[k] = (_emitted[k].a, count);
        for (int k = Changed.Count - 1; k >= 0 && Changed[k].end > count; k--)
            if (Changed[k].start >= count)
                Changed.RemoveAt(k);
            else
                Changed[k] = (Changed[k].start, count);
    }

    /// <summary>[scroll] Take the node table (a copy: the painter's keeps changing).</summary>
    internal void SetNodes(ScrollNode[] src, int count)
    {
        if (Nodes.Length < count)
            Nodes = new ScrollNode[Math.Max(count, Nodes.Length * 2)];
        Array.Copy(src, Nodes, count);
        if (NodeCount > count)
            Array.Clear(Nodes, count, NodeCount - count);
        NodeCount = count;
    }

    // queued copies from the previous list, merged while they are contiguous there (most of an unchanged page is one copy)
    private DisplayList? _pendSrc;
    private int _pendStart, _pendN, _pendHStart, _pendHN;

    /// <summary>Instances / hits so far, counting queued copies.</summary>
    public int Length => Count + _pendN;
    public int HitLength => HitCount + _pendHN;

    public void QueueCopy(DisplayList src, int start, int n, int hitStart, int hitN)
    {
        if (n == 0 && hitN == 0)
            return;
        if (_pendSrc == src && start == _pendStart + _pendN && hitStart == _pendHStart + _pendHN)
        {
            _pendN += n;
            _pendHN += hitN;
            return;
        }
        FlushCopies();
        _pendSrc = src;
        _pendStart = start;
        _pendN = n;
        _pendHStart = hitStart;
        _pendHN = hitN;
    }

    public void FlushCopies()
    {
        if (_pendSrc == null)
            return;
        var src = _pendSrc;
        _pendSrc = null;
        CopyFrom(src, _pendStart, _pendN, _pendHStart, _pendHN);
        _pendN = _pendHN = 0;
    }

    private void Grow(int need)
    {
        if (need <= Items.Length)
            return;
        int n = Math.Max(need, Items.Length * 2);
        Array.Resize(ref Items, n);
        Array.Resize(ref Tex, n);
        Array.Resize(ref Filt, n);
        Array.Resize(ref Aux, n);
        Array.Resize(ref Hash, n);
        Array.Resize(ref Bounds, n);
        Array.Resize(ref Anim, n);
        Array.Resize(ref Node, n);
        Array.Resize(ref NFlag, n);
        Array.Resize(ref NInfo, n);
        Array.Resize(ref NBounds, n);
    }

    public ref DomGpu.Inst Add(Texture? tex, float[]? filt)
    {
        if (_pendSrc != null)
            FlushCopies();
        Grow(Count + 1);
        MarkChanged(Count, Count + 1);
        if (_emitted.Count > 0 && _emitted[^1].b == Count)
            _emitted[^1] = (_emitted[^1].a, Count + 1);
        else
            _emitted.Add((Count, Count + 1));
        Tex[Count] = tex;
        Filt[Count] = filt;
        Aux[Count] = null;
        Anim[Count] = 0;
        Node[Count] = 0;
        NFlag[Count] = 0;
        ref var i = ref Items[Count++];
        i = default;
        return ref i;
    }

    public ref HitTester.Hit AddHit()
    {
        if (_pendSrc != null)
            FlushCopies();
        if (HitCount == Hits.Length)
            Array.Resize(ref Hits, Hits.Length * 2);
        return ref Hits[HitCount++];
    }

    /// <summary>Append instances [start, start + n) and hits [hitStart, hitStart + hitN) of <paramref name="src"/>.</summary>
    public void CopyFrom(DisplayList src, int start, int n, int hitStart, int hitN)
    {
        if (n > 0)
        {
            Grow(Count + n);
            if (start != Count)
                MarkChanged(Count, Count + n);
            Array.Copy(src.Items, start, Items, Count, n);
            Array.Copy(src.Tex, start, Tex, Count, n);
            Array.Copy(src.Filt, start, Filt, Count, n);
            Array.Copy(src.Aux, start, Aux, Count, n);
            Array.Copy(src.Hash, start, Hash, Count, n);
            Array.Copy(src.Bounds, start, Bounds, Count, n);
            Array.Copy(src.Anim, start, Anim, Count, n);
            Array.Copy(src.Node, start, Node, Count, n);
            Array.Copy(src.NFlag, start, NFlag, Count, n);
            Array.Copy(src.NInfo, start, NInfo, Count, n);
            Array.Copy(src.NBounds, start, NBounds, Count, n);
            Copies.Add((Count, start, n));
            Count += n;
        }
        if (hitN > 0)
        {
            if (HitCount + hitN > Hits.Length)
                Array.Resize(ref Hits, Math.Max(HitCount + hitN, Hits.Length * 2));
            Array.Copy(src.Hits, hitStart, Hits, HitCount, hitN);
            HitCount += hitN;
        }
    }
}

/// <summary>[scroll] A node instance's node-space translation (its matrix's) and clip (+ ClipRadii code).</summary>
internal struct NodeInst
{
    public float Tx, Ty, K0, K1, K2, K3, R;
}

/// <summary>
/// [scroll] A translation node of the display list (Chrome's property-tree transform node for a scroll offset / sticky
/// position): the content of a composited scroller (or a sticky box's subtree) is painted in the node's space — device px
/// with the node's offset left out — so scrolling it changes only the offset. Device = node space + (OffX, OffY), whole
/// device px; the content is clipped by the node's clip (device px, ClipRadii code: the scroller's padding box).
/// </summary>
internal struct ScrollNode
{
    public int Parent;
    public bool Sticky, Live;
    public float OffX, OffY;
    public float C0, C1, C2, C3, CR;
    public Damage.Box ClipBox;

    public readonly bool SameAs(in ScrollNode o) => Live == o.Live && OffX == o.OffX && OffY == o.OffY && C0 == o.C0 && C1 == o.C1 && C2 == o.C2 && C3 == o.C3 && CR == o.CR;

    /// <summary>A node-space clip (+ radius code) as a device clip within this node's clip: the rect moved by the offset and cut
    /// to the node's; the corners of both that still bite (the painter's overflow-clip rule, <see cref="ClipRadii.Meet"/>).</summary>
    public readonly void Clip(float k0, float k1, float k2, float k3, float r, out float o0, out float o1, out float o2, out float o3, out float or)
    {
        float x0 = k0 + OffX, y0 = k1 + OffY, x1 = k2 + OffX, y1 = k3 + OffY;
        or = ClipRadii.Meet(C0, C1, C2, C3, CR, x0, y0, x1, y1, r);
        o0 = MathF.Max(x0, C0);
        o1 = MathF.Max(y0, C1);
        o2 = MathF.Min(x1, C2);
        o3 = MathF.Min(y1, C3);
    }
}
