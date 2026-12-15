using System.Numerics;
using System.Runtime.InteropServices;
using Silk.NET.OpenGL;

namespace BdvEngine.Gui;

/// <summary>[wyrdmark-perf-ui] The retained layer of one box (its filter / mask / blend / transform layer, or its rounded overflow
/// clip): the last recording rendered, the target holding the filtered result, and its version (a parent layer that shows it keys
/// on that). See <c>UiDraw.Record.cs</c> for how a layer decides it can be reused.</summary>
public sealed class UiLayerCache
{
    internal readonly Box? Owner;
    /// <summary>0 = the box's filter / mask / blend / transform layer, 1 = its rounded overflow clip (children only).</summary>
    internal readonly int Kind;
    internal RenderTexture? Draw, Final;
    internal int Rw, Rh, Version, LastUsed;
    internal float Dpr;
    internal UiFilter? Filter;
    internal bool Valid, Open, Listed;
    internal UiDraw.UiRecording Prev = new(), Cur = new();
    // census
    internal int Hits, Misses, VolatileMisses;
    internal UiLayerCache(Box? owner, int kind)
    {
        Owner = owner;
        Kind = kind;
    }

    /// <summary>Can this layer's content be recorded? Only native boxes draw through UiDraw alone: a legacy widget, a backdrop
    /// filter (it reads the target being drawn) or a legacy tooltip behaviour below it keeps the layer immediate.</summary>
    internal bool Recordable() => Owner == null || (!HasLegacyBehaviour(Owner) && Ok(Owner, 0));
    private static bool Ok(Element e, int depth)
    {
        if (depth > 48)
            return false;
        var ch = e.Children;
        for (int i = 0; i < ch.Count; i++)
        {
            var c = ch[i];
            if (!Box.IsDisplayed(c))
                continue;
            if (!c.IsNativeUi)
                return false;
            if (c is Box b && (b.Computed.Fx.Backdrop != null || HasLegacyBehaviour(b)))
                return false;
            if (c.Children.Count > 0 && !Ok(c, depth + 1))
                return false;
        }
        return true;
    }
    private static bool HasLegacyBehaviour(Element e)
    {
        var bs = e.Behaviors;
        for (int i = 0; i < bs.Count; i++)
        if (bs[i] is TooltipBehavior)
            return true;
        return false;
    }

    internal string Describe()
    {
        if (Owner == null)
            return "(anonymous)";
        var o = Owner;
        string s = o.TagName ?? "box";
        if (!string.IsNullOrEmpty(o.Name))
            s += "#" + o.Name;
        if (!string.IsNullOrEmpty(o.Classes))
            s += "." + o.Classes!.Replace(' ', '.');
        return Kind == 1 ? s + " (round clip)" : s;
    }
}

public static partial class UiCompositor
{
    /// <summary>[wyrdmark-perf-ui] Retained layers: a layer whose recording equals the last rendered one is composited from its
    /// cache (no target switch, no filter passes). On by default; <c>BDV_UI_RETAIN=0</c> (or false here) draws every layer every
    /// frame as before — the A/B switch of the gates and benches.</summary>
    public static bool Retain = Environment.GetEnvironmentVariable("BDV_UI_RETAIN") != "0";
    /// <summary>Layers whose content was drawn this frame (recorded layers that changed, plus immediate ones); the others were
    /// composited from their cache (<see cref="CacheHits"/> counts those and the cached filtered images).</summary>
    public static int LayersRendered;
    /// <summary>Retained layers composited in the HUD's own batch this frame (no draw call of their own).</summary>
    public static int LayersInBatch;

    // versions of the compositor's own targets (a retained layer's result, a cached filtered image): a parent recording keys on them
    private static readonly Dictionary<Texture, int> _rtVer = new(ReferenceEqualityComparer.Instance);
    private static int _verSeq;
    internal static bool RtVersion(Texture t, out int v) => _rtVer.TryGetValue(t, out v);

    private static readonly List<UiLayerCache> _entries = new();
    private static readonly List<Layer> _open = new();
    private static readonly int _census = int.TryParse(Environment.GetEnvironmentVariable("BDV_UI_LAYERS"), out var n) ? n : 0;
    /// <summary>The last frame's layer counts (layers, drawn, hits, in batch, render-target passes, shader composites).</summary>
    public static (int Layers, int Drawn, int Hits, int InBatch, int Passes, int Composites) LastFrame => _last;
    private static (int, int, int, int, int, int) _last;
    /// <summary>[wyrdmark-perf-ui] Verification (BDV_UI_RETAIN_VERIFY=1, slow: GPU read-backs): every cache hit also renders its
    /// recording as a miss would and compares the two results texel by texel, and every layer composited in the batch is also
    /// drawn through the compositing shader into a second target and compared — a mismatch is printed ("[ui-retain] MISMATCH").
    /// <see cref="VerifyStats"/> counts them.</summary>
    public static bool Verify = Environment.GetEnvironmentVariable("BDV_UI_RETAIN_VERIFY") == "1";
    public static (int Hits, int HitMismatches, int Batched, int BatchMismatches, float MaxDelta) VerifyStats => (_vHits, _vHitBad, _vBatch, _vBatchBad, _vMax);
    private static int _vHits, _vHitBad, _vBatch, _vBatchBad; private static float _vMax;

    /// <summary>A nested layer's composite inside a parent's recording (masked, colour matrix, blend, rotation…): what
    /// <see cref="Composite"/> needs, captured when the nested layer ended.</summary>
    internal struct CompRec
    {
        public RenderTexture Src;
        public int SrcVer;
        public UiMask? Mask;
        public Texture? MaskTex;
        public int MaskVer;
        public CompVals V;
        public readonly bool Same(in CompRec o)
        {
            if (!ReferenceEquals(Src, o.Src) || SrcVer != o.SrcVer || !ReferenceEquals(Mask, o.Mask) || !ReferenceEquals(MaskTex, o.MaskTex) || MaskVer != o.MaskVer)
                return false;
            var a = V;
            var b = o.V;
            return MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref a, 1)).SequenceEqual(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref b, 1)));
        }
    }
    internal struct CompVals
    {
        public UiRect Screen; public float Dpr;
        public Matrix4x4 Cm; public Vector4 Co; public int Matrix;
        public UiRect MaskBox; public float Opacity; public int Blend;
        public Matrix3x2 Affine; public int HasAffine;
        public UiDraw.State State;
    }

    private static Layer BeginRetained(in UiRect logical, float pad, UiLayerCache cache)
    {
        UiDraw.Flush();   // what came before: into the parent's recording, or drawn
        var scr = UiDraw.ToScreen(logical).Expand(pad);
        float dpr = UiDraw.PixelRatio;
        int pw = Math.Clamp((int)MathF.Ceiling(scr.W * dpr), 1, 8192), ph = Math.Clamp((int)MathF.Ceiling(scr.H * dpr), 1, 8192);
        var L = _freeLayers.Count > 0 ? _freeLayers.Pop() : new Layer();
        L.Screen = scr;
        L.Pw = pw;
        L.Ph = ph;
        L.Dpr = dpr;
        L.Rw = (pw + 63) & ~63;
        L.Rh = (ph + 63) & ~63;   // the pooled target's size (Acquire), so the layer's logical space is the immediate one
        L.UiSaved = UiDraw.Save();
        L.Cache = cache;
        L.ParentRec = UiDraw.Rec;
        cache.Open = true;
        cache.LastUsed = _frame;
        if (!cache.Listed)
        {
            cache.Listed = true;
            _entries.Add(cache);
        }
        cache.Cur.Clear();
        UiDraw.EnterLayer(L.Rw / dpr, L.Rh / dpr, dpr, scr.X, scr.Y);
        UiDraw.Rec = cache.Cur;
        _open.Add(L);
        LayersThisFrame++;
        return L;
    }

    private static void EndRetained(Layer L, UiFilter? filter, UiMask? mask, in UiRect maskBox, float opacity, UiBlend blend, in Matrix3x2 affine, bool hasAffine)
    {
        UiDraw.Flush();   // the rest of the layer → its recording
        var e = L.Cache!;
        var rec = e.Cur;
        UiDraw.Rec = L.ParentRec;
        e.Open = false;
        _open.Remove(L);
        // the colour matrix left after the last blur / shadow step is applied at composite time (as the immediate path does)
        Matrix4x4 cm = Matrix4x4.Identity;
        Vector4 co = Vector4.Zero;
        bool anyMatrix = false;
        if (filter != null)
            foreach (var op in filter.Ops)
            {
                if (op.Kind == 0)
                {
                    if (anyMatrix)
                    {
                        var m = cm * op.M;
                        co = Vector4.Transform(co, op.M) + op.Off;
                        cm = m;
                    }
                    else
                    {
                        cm = op.M;
                        co = op.Off;
                        anyMatrix = true;
                    }
                }
                else
                {
                    anyMatrix = false;
                    cm = Matrix4x4.Identity;
                    co = Vector4.Zero;
                }
            }
        bool hit = e.Valid && !rec.Volatile && e.Final != null && e.Rw == L.Rw && e.Rh == L.Rh && e.Dpr == L.Dpr && SameFilter(e.Filter, filter) && rec.SameAs(e.Prev);
        if (hit)
        {
            CacheHits++;
            e.Hits++;
            if (Verify)
                VerifyHit(e, L, filter);
        }
        else
        {
            RenderRetained(e, L, filter);
            e.Misses++;
            if (rec.Volatile)
                e.VolatileMisses++;
            (e.Prev, e.Cur) = (e.Cur, e.Prev);   // this frame's recording is now the rendered one
            e.Valid = true;
            e.Rw = L.Rw;
            e.Rh = L.Rh;
            e.Dpr = L.Dpr;
            e.Filter = filter;
        }
        UiDraw.Restore(L.UiSaved);
        // composite the result into what this layer interrupted
        var src = e.Final!;
        if (!anyMatrix && mask == null && blend == UiBlend.Normal && opacity == 1f && PlainCorners(L, affine, hasAffine, out var p0, out var p3))
        {
            // in the batch: the composite shader's arithmetic for this case is the premultiplied image's (× 1, the same clip test)
            if (Verify && UiDraw.Rec == null)
                VerifyBatched(src, L, p0, p3, cm, co, affine, hasAffine);
            UiDraw.LayerImage(src.Texture, p0.X, p0.Y, p3.X, p3.Y, L.Screen.W * L.Dpr / src.Width, L.Screen.H * L.Dpr / src.Height);
            LayersInBatch++;
        }
        else if (UiDraw.Rec != null)
        {
            var mt = mask != null ? ResolveMask(mask, maskBox) : null;
            var c = new CompRec
            {
                Src = src,
                SrcVer = e.Version,
                Mask = mask,
                MaskTex = mt,
                MaskVer = mt?.ContentVersion ?? 0,
                V = new CompVals
                {
                    Screen = L.Screen,
                    Dpr = L.Dpr,
                    Cm = cm,
                    Co = co,
                    Matrix = anyMatrix ? 1 : 0,
                    MaskBox = maskBox,
                    Opacity = opacity,
                    Blend = (int)blend,
                    Affine = affine,
                    HasAffine = hasAffine ? 1 : 0,
                    State = UiDraw.Save(),
                },
            };
            ref var op = ref UiDraw.Rec.AddOp();
            op.Kind = 1;
            op.Comp = UiDraw.Rec.AddComp(c);
        }
        else
            Composite(src, L, cm, co, anyMatrix, mask, maskBox, opacity, blend, affine, hasAffine);
        L.Cache = null;
        L.ParentRec = null;
        L.Rt = null!;
        _freeLayers.Push(L);
    }

    private static bool SameFilter(UiFilter? a, UiFilter? b)
        => ReferenceEquals(a, b) || (a != null && b != null && string.Equals(a.Source, b.Source, StringComparison.Ordinal));

    /// <summary>The layer quad's corners when it stays an axis-aligned rect (no transform, or a translate / positive scale): the
    /// corners <see cref="Composite"/> computes, in the space drawn into.</summary>
    private static bool PlainCorners(Layer L, in Matrix3x2 affine, bool hasAffine, out Vector2 p0, out Vector2 p3)
    {
        var r = L.Screen;
        p0 = new(r.X, r.Y);
        p3 = new(r.Right, r.Bottom);
        if (!hasAffine)
            return true;
        var st = UiDraw.Save();
        var A = affine;
        if (st.Xox != 0 || st.Xoy != 0 || st.Xs != 1)
            A = Matrix3x2.CreateTranslation(-st.Xox, -st.Xoy) * Matrix3x2.CreateScale(1 / st.Xs) * affine * Matrix3x2.CreateScale(st.Xs) * Matrix3x2.CreateTranslation(st.Xox, st.Xoy);
        if (A.M12 != 0 || A.M21 != 0 || A.M11 <= 0 || A.M22 <= 0)
            return false;
        p0 = Vector2.Transform(p0, A);
        p3 = Vector2.Transform(p3, A);
        return true;
    }

    /// <summary>Draw a recording into the entry's target and run the filter chain on it — the immediate path's draws and passes.</summary>
    private static void RenderRetained(UiLayerCache e, Layer L, UiFilter? filter)
    {
        // targets: an unfiltered layer's draw target is its result and stays with the entry; a filtered one's is pooled again
        if (e.Final != null && !ReferenceEquals(e.Final, e.Draw))
        {
            ForgetRt(e.Final);
            Release(e.Final);
        }
        e.Final = null;
        if (e.Draw != null && (e.Draw.Width != L.Rw || e.Draw.Height != L.Rh))
        {
            ForgetRt(e.Draw);
            Release(e.Draw);
            e.Draw = null;
        }
        var rt = e.Draw ??= Acquire(L.Pw, L.Ph);
        var src = RenderRecording(e.Cur, rt, L, filter);
        if (!ReferenceEquals(src, rt))
        {
            Release(rt);
            e.Draw = null;
        }   // the result is a pass's target: kept (busy) by the entry
        e.Final = src;
        e.Version = ++_verSeq;
        _rtVer[src.Texture] = e.Version;
        LayersRendered++;
    }

    /// <summary>Replay <paramref name="rec"/> into <paramref name="rt"/> (cleared) and run the filter chain on it; returns the
    /// result (<paramref name="rt"/> itself, or a pooled target the caller owns).</summary>
    private static RenderTexture RenderRecording(UiDraw.UiRecording rec, RenderTexture rt, Layer L, UiFilter? filter)
    {
        var gl = Gfx.Ctx!;
        var saved = PassState.Save(gl);
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, rt.Fbo);
        gl.Viewport(0, 0, (uint)rt.Width, (uint)rt.Height);
        gl.Disable(EnableCap.ScissorTest);
        gl.ClearColor(0, 0, 0, 0);
        gl.Clear((uint)ClearBufferMask.ColorBufferBit);
        UiDraw.Replay(rec);
        saved.Restore(gl);
        PassesThisFrame++;
        // the filter chain, as End runs it (a colour matrix before a blur / shadow is baked; the trailing one is the composite's)
        L.Rt = rt;
        var src = rt;
        RenderTexture? owned = null;
        Matrix4x4 cm = Matrix4x4.Identity;
        Vector4 co = Vector4.Zero;
        bool anyMatrix = false;
        if (filter != null)
            foreach (var op in filter.Ops)
            {
                if (op.Kind == 0)
                {
                    if (anyMatrix)
                    {
                        var m = cm * op.M;
                        co = Vector4.Transform(co, op.M) + op.Off;
                        cm = m;
                    }
                    else
                    {
                        cm = op.M;
                        co = op.Off;
                        anyMatrix = true;
                    }
                    continue;
                }
                if (anyMatrix)
                {
                    var t = ApplyMatrix(src, cm, co, L);
                    Swap(ref src, ref owned, t, L);
                    anyMatrix = false;
                    cm = Matrix4x4.Identity;
                    co = Vector4.Zero;
                }
                if (op.Kind == 1)
                {
                    var t = Blur(src, op.A * L.Dpr, alphaOnly: false);
                    Swap(ref src, ref owned, t, L);
                }
                else if (op.Kind == 2)
                {
                    var t = DropShadow(src, op, L.Dpr);
                    Swap(ref src, ref owned, t, L);
                }
            }
        return src;
    }

    // ── verification (BDV_UI_RETAIN_VERIFY=1) ──
    private static void VerifyHit(UiLayerCache e, Layer L, UiFilter? filter)
    {
        var rt = Acquire(L.Pw, L.Ph);
        var res = RenderRecording(e.Cur, rt, L, filter);
        float d = MaxDelta(e.Final!, res);
        _vHits++;
        _vMax = MathF.Max(_vMax, d);
        if (d > 0)
        {
            _vHitBad++;
            Console.WriteLine($"[ui-retain] MISMATCH hit {e.Describe()} {L.Rw}x{L.Rh}: max |Δ| {d * 255:0.##}/255");
        }
        if (!ReferenceEquals(res, rt))
            Release(res);
        Release(rt);
    }

    /// <summary>Draw the layer both ways (in the batch / through the compositing shader) into two cleared viewport-sized targets
    /// and compare.</summary>
    private static void VerifyBatched(RenderTexture src, Layer L, Vector2 p0, Vector2 p3, in Matrix4x4 cm, in Vector4 co, in Matrix3x2 affine, bool hasAffine)
    {
        var gl = Gfx.Ctx!;
        UiDraw.Flush();   // (what is queued goes to the real target first)
        var saved = PassState.Save(gl);
        int w = Math.Max(1, saved.Vw), h = Math.Max(1, saved.Vh);
        var a = AcquireExact(w, h);
        var b = AcquireExact(w, h);
        foreach (var t in new[] { a, b })
        {
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, t.Fbo);
            gl.Viewport(0, 0, (uint)w, (uint)h);
            gl.Disable(EnableCap.ScissorTest);
            gl.ClearColor(0, 0, 0, 0);
            gl.Clear((uint)ClearBufferMask.ColorBufferBit);
            if (ReferenceEquals(t, a))
            {
                UiDraw.LayerImage(src.Texture, p0.X, p0.Y, p3.X, p3.Y, L.Screen.W * L.Dpr / src.Width, L.Screen.H * L.Dpr / src.Height);
                UiDraw.Flush();
            }
            else
                Composite(src, L, cm, co, false, null, default, 1, UiBlend.Normal, affine, hasAffine);
        }
        saved.Restore(gl);
        float d = MaxDelta(a, b);
        _vBatch++;
        _vMax = MathF.Max(_vMax, d);
        if (d > 0)
        {
            _vBatchBad++;
            Console.WriteLine($"[ui-retain] MISMATCH batched {L.Screen.X:0.#},{L.Screen.Y:0.#} {L.Screen.W:0.#}x{L.Screen.H:0.#}: max |Δ| {d * 255:0.##}/255");
        }
        Release(a);
        Release(b);
    }

    private static float MaxDelta(RenderTexture x, RenderTexture y)
    {
        if (x.Width != y.Width || x.Height != y.Height)
            return 1;
        var fx = x.ReadPixels();
        var fy = y.ReadPixels();
        float m = 0;
        for (int i = 0; i < fx.Length; i++)
        {
            float d = MathF.Abs(fx[i] - fy[i]);
            if (d > m)
                m = d;
        }
        return m;
    }

    private static void ForgetRt(RenderTexture rt) => _rtVer.Remove(rt.Texture);

    /// <summary>Replay one nested composite of a recording (its state as it was when the nested layer ended).</summary>
    internal static void ReplayComposite(ref CompRec c)
    {
        UiDraw.Restore(c.V.State);
        var L = _replayLayer ??= new Layer();
        L.Screen = c.V.Screen;
        L.Dpr = c.V.Dpr;
        Composite(c.Src, L, c.V.Cm, c.V.Co, c.V.Matrix != 0, c.Mask, c.V.MaskBox, c.V.Opacity, (UiBlend)c.V.Blend, c.V.Affine, c.V.HasAffine != 0);
    }
    private static Layer? _replayLayer;

    /// <summary>Per root render: an unfinished recording (a widget threw mid-layer) is dropped; entries not drawn for a while
    /// give their targets back; pooled targets idle for a while are freed; the census line (BDV_UI_LAYERS=frames).</summary>
    private static void RetainedNewFrame()
    {
        if (_open.Count > 0)
        {
            foreach (var L in _open)
            {
                if (L.Cache != null)
                {
                    L.Cache.Open = false;
                    L.Cache.Valid = false;
                }
                L.Cache = null;
                L.ParentRec = null;
                _freeLayers.Push(L);
            }
            _open.Clear();
        }
        UiDraw.Rec = null;
        if (_census > 0 && _frame % _census == 0)
            Census();
        if ((_frame & 63) != 0)
            return;
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            var e = _entries[i];
            if (_frame - e.LastUsed < 240)
                continue;
            if (e.Final != null)
            {
                ForgetRt(e.Final);
                Release(e.Final);
            }
            if (e.Draw != null && !ReferenceEquals(e.Draw, e.Final))
            {
                ForgetRt(e.Draw);
                Release(e.Draw);
            }
            e.Final = e.Draw = null;
            e.Valid = false;
            e.Listed = false;
            e.Prev.Clear();
            e.Cur.Clear();
            _entries.RemoveAt(i);
        }
        for (int i = _pool.Count - 1; i >= 0; i--)
        {
            var (rt, busy, used) = _pool[i];
            if (busy || _frame - used < 600)
                continue;
            ForgetRt(rt);
            rt.Dispose();
            _pool.RemoveAt(i);
        }
    }

    /// <summary>The layers and targets in use (one line each; BDV_UI_LAYERS=frames prints it every that many root renders).</summary>
    public static string CensusText()
    {
        var sb = new System.Text.StringBuilder();
        long bytes = 0;
        int busy = 0;
        foreach (var (rt, b, _) in _pool)
        {
            bytes += (long)rt.Width * rt.Height * 4;
            if (b)
                busy++;
        }
        long img = 0;
        foreach (var e in _imgCache.Values)
            img += (long)e.Rt.Width * e.Rt.Height * 4;
        var (ly, dr, hi, ib, ps, cp) = _last;
        sb.Append($"[ui-layers] frame {_frame}: {_entries.Count} retained, pool {_pool.Count} targets ({busy} busy) {bytes / 1048576.0:0.0} MB, filtered images {_imgCache.Count} {img / 1048576.0:0.0} MB · last frame: layers {ly}, drawn {dr}, hits {hi}, in batch {ib}, passes {ps}, shader composites {cp}");
        if (Verify)
            sb.Append($" · verify: hits {_vHits} ({_vHitBad} mismatched), batched {_vBatch} ({_vBatchBad} mismatched), max |Δ| {_vMax * 255:0.##}/255");
        foreach (var e in _entries)
            sb.Append($"\n[ui-layers]   {e.Describe()} {e.Rw}x{e.Rh} hits {e.Hits} misses {e.Misses} (volatile {e.VolatileMisses}{(e.Prev.VolatileWhy != null ? ": " + e.Prev.VolatileWhy : "")}) last {_frame - e.LastUsed}");
        return sb.ToString();
    }
    private static void Census() => Console.WriteLine(CensusText());
}
