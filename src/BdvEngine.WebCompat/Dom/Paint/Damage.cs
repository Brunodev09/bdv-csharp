using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BdvEngine.Dom.Paint;

/// <summary>
/// [perf-dom] Damage tracking — which device pixels of the DOM's image can differ from the frame shown before (Chrome's
/// damage rects / invalidation). The painter's display list carries, per instance, a hash of what was emitted and the
/// device rect it can write (<see cref="DisplayList.FinalizeMeta"/>); copies of unchanged paint units carry theirs. When a
/// list is built from the previous one, the gaps between its copies are compared with the matching gaps of the previous
/// list (common prefix / suffix, then index by index): every instance that differs damages its old and new rects. What
/// changes without a new list is checked at submit (<see cref="DomGpu"/>): texture upload stamps (canvases, GPU canvases;
/// a texture without a stamp is damaged every frame), clip / mask rasters and SVG filter parameters of layers, the
/// static-run rasters' structure, and backdrop-filters, whose read area joins the damage when it touches it. An instance
/// inside a layer whose effect spreads pixels (blur / drop-shadow filters, SVG filter graphs, resampled transform layers)
/// damages that layer's whole rect. The result is a few disjoint whole-pixel rects; <see cref="DomGpu"/> redraws only
/// those into its retained root raster (identical pixels: every pixel is a function of the instances covering it).
/// </summary>
internal static class Damage
{
    /// <summary>A device-pixel rect [X0, X1) × [Y0, Y1); empty when X1 ≤ X0 or Y1 ≤ Y0.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct Box
    {
        public int X0, Y0, X1, Y1;
        public Box(int x0, int y0, int x1, int y1)
        {
            X0 = x0;
            Y0 = y0;
            X1 = x1;
            Y1 = y1;
        }
        public readonly bool Empty => X1 <= X0 || Y1 <= Y0;
        public readonly long Area => Empty ? 0 : (long)(X1 - X0) * (Y1 - Y0);
        public readonly bool Intersects(in Box o) => X0 < o.X1 && o.X0 < X1 && Y0 < o.Y1 && o.Y0 < Y1;
        public readonly bool Contains(in Box o) => o.X0 >= X0 && o.Y0 >= Y0 && o.X1 <= X1 && o.Y1 <= Y1;
        public readonly Box Union(in Box o) => Empty ? o : o.Empty ? this : new Box(Math.Min(X0, o.X0), Math.Min(Y0, o.Y0), Math.Max(X1, o.X1), Math.Max(Y1, o.Y1));
        public readonly Box Intersect(in Box o) => new(Math.Max(X0, o.X0), Math.Max(Y0, o.Y0), Math.Min(X1, o.X1), Math.Min(Y1, o.Y1));
        public override readonly string ToString() => $"{X0},{Y0} {X1 - X0}x{Y1 - Y0}";
    }

    // ── per-instance metadata ───────────────────────────────────────────────────────────────────────────────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Mix(ulong h, ulong v)
    {
        h ^= v;
        h *= 0x9E3779B97F4A7C15UL;
        return h ^ (h >> 29);
    }

    /// <summary>What instance <paramref name="i"/> draws: its fields (minus the batch-assigned texture slot / colour-matrix
    /// index), its texture's identity, its colour matrix, its command payload's content.</summary>
    internal static ulong HashOf(DisplayList dl, int i) => HashOf(dl, i, in dl.Items[i]);

    /// <summary>[scroll] The hash of instance <paramref name="i"/> with the fields of <paramref name="inst"/> (a node instance's
    /// node-space form).</summary>
    internal static ulong HashOf(DisplayList dl, int i, in DomGpu.Inst inst)
    {
        var it = inst;
        it.Tex = 0;
        it.Filter = 0;
        var u = MemoryMarshal.Cast<DomGpu.Inst, ulong>(MemoryMarshal.CreateReadOnlySpan(ref it, 1));
        ulong h = 0xCBF29CE484222325UL;
        for (int k = 0; k < u.Length; k++)
            h = Mix(h, u[k]);
        if (dl.Tex[i] is { } t)
            h = Mix(h, (ulong)RuntimeHelpers.GetHashCode(t) | 1UL << 40);
        if (dl.Filt[i] is { } f)
        foreach (var x in f)
            h = Mix(h, BitConverter.SingleToUInt32Bits(x) | 2UL << 40);
        switch (dl.Aux[i])
        {
            case null:
                break;
            case LayerEffect fe:
                h = Mix(h, 3UL << 40 | (uint)fe.Blend | (fe.Resample ? 1UL << 20 : 0));
                foreach (var st in fe.Steps)
                    h = Mix(Mix(h, BitConverter.SingleToUInt32Bits(st.dx) | (ulong)BitConverter.SingleToUInt32Bits(st.dy) << 32),
                            BitConverter.SingleToUInt32Bits(st.sigma) | (ulong)st.color << 32 ^ (st.shadow ? 1UL : 0));
                if (fe.Mask != null)
                    h = Mix(Mix(h, (ulong)RuntimeHelpers.GetHashCode(fe.Mask)), BitConverter.SingleToUInt32Bits(fe.MaskX) | (ulong)BitConverter.SingleToUInt32Bits(fe.MaskY) << 32);
                if (fe.Chain != null)
                    h = Mix(h, (ulong)RuntimeHelpers.GetHashCode(fe.Chain) | 4UL << 40);
                if (fe.Resample)
                {
                    var m = fe.Xf;
                    h = Mix(Mix(Mix(h, BitConverter.SingleToUInt32Bits(m.A) | (ulong)BitConverter.SingleToUInt32Bits(m.B) << 32),
                        BitConverter.SingleToUInt32Bits(m.C) | (ulong)BitConverter.SingleToUInt32Bits(m.D) << 32), BitConverter.SingleToUInt32Bits(m.E) | (ulong)BitConverter.SingleToUInt32Bits(m.F) << 32);
                }
                break;
            case BackdropEffect be:
                h = Mix(h, BitConverter.SingleToUInt32Bits(be.Sigma) | (be.ReadParent ? 1UL << 32 : 0) | 5UL << 40);
                if (be.Matrix != null)
                foreach (var x in be.Matrix)
                    h = Mix(h, BitConverter.SingleToUInt32Bits(x));
                break;
            default:
                h = Mix(h, (ulong)RuntimeHelpers.GetHashCode(dl.Aux[i]!) | 6UL << 40);
                break;
        }
        if (dl.Anim[i] != 0)
            h = Mix(h, 7UL << 40);   // [casino] (an element that starts / stops animating moves between the static-run rasters and direct drawing: its pixels are redrawn)
        return h;
    }

    /// <summary>The device pixels an instance can write: its quad as the vertex shader pads it (≥ 1.5 device px of
    /// anti-aliasing, a shadow's blur reach), through its matrix, cut to its clip rect; a layer command its device rect.</summary>
    internal static Box BoundsOf(in DomGpu.Inst it)
    {
        int kind = (int)it.Kind;
        float x0, y0, x1, y1;
        if (kind == DomGpu.KLayerBegin)
        {
            x0 = it.RX;
            y0 = it.RY;
            x1 = it.RX + it.RW;
            y1 = it.RY + it.RH;
        }
        else if (kind == DomGpu.KLayerEnd)
        {
            if (it.Alpha <= 0)
                return default;
            x0 = MathF.Max(it.RX, MathF.Floor(it.K0));
            y0 = MathF.Max(it.RY, MathF.Floor(it.K1));
            x1 = MathF.Min(it.RX + it.RW, MathF.Ceiling(it.K2));
            y1 = MathF.Min(it.RY + it.RH, MathF.Ceiling(it.K3));
        }
        else if (kind == DomGpu.KBackdrop)
        {
            x0 = MathF.Max(it.P0, MathF.Floor(it.K0));
            y0 = MathF.Max(it.P1, MathF.Floor(it.K1));
            x1 = MathF.Min(it.P0 + it.P2, MathF.Ceiling(it.K2));
            y1 = MathF.Min(it.P1 + it.P3, MathF.Ceiling(it.K3));
        }
        else
        {
            if (it.Alpha <= 0)
                return default;
            float sx = MathF.Sqrt(it.M00 * it.M00 + it.M10 * it.M10), sy = MathF.Sqrt(it.M01 * it.M01 + it.M11 * it.M11);
            float pad = 2.5f / MathF.Max(MathF.Min(sx, sy), 1e-4f);
            if (kind == DomGpu.KShadow)
                pad += it.P0 * 3 + 2;
            float rx0 = it.RX - pad, ry0 = it.RY - pad, rx1 = it.RX + it.RW + pad, ry1 = it.RY + it.RH + pad;
            float ax = it.M00 * rx0 + it.M01 * ry0 + it.MTx, ay = it.M10 * rx0 + it.M11 * ry0 + it.MTy;
            float bx = it.M00 * rx1 + it.M01 * ry0 + it.MTx, by = it.M10 * rx1 + it.M11 * ry0 + it.MTy;
            float cx = it.M00 * rx0 + it.M01 * ry1 + it.MTx, cy = it.M10 * rx0 + it.M11 * ry1 + it.MTy;
            float dx = it.M00 * rx1 + it.M01 * ry1 + it.MTx, dy = it.M10 * rx1 + it.M11 * ry1 + it.MTy;
            x0 = MathF.Max(MathF.Min(MathF.Min(ax, bx), MathF.Min(cx, dx)), MathF.Floor(it.K0));
            y0 = MathF.Max(MathF.Min(MathF.Min(ay, by), MathF.Min(cy, dy)), MathF.Floor(it.K1));
            x1 = MathF.Min(MathF.Max(MathF.Max(ax, bx), MathF.Max(cx, dx)), MathF.Ceiling(it.K2));
            y1 = MathF.Min(MathF.Max(MathF.Max(ay, by), MathF.Max(cy, dy)), MathF.Ceiling(it.K3));
        }
        if (!(x1 > x0 && y1 > y0))
            return default;
        const float Lim = 1e7f;
        return new Box((int)MathF.Floor(Math.Clamp(x0, -Lim, Lim)), (int)MathF.Floor(Math.Clamp(y0, -Lim, Lim)),
                       (int)MathF.Ceiling(Math.Clamp(x1, -Lim, Lim)), (int)MathF.Ceiling(Math.Clamp(y1, -Lim, Lim)));
    }

    // ── a small set of disjoint rects ──────────────────────────────────────────────────────────────────────────────

    /// <summary>Up to <see cref="Max"/> pairwise disjoint rects; a rect near / overlapping another merges with it.</summary>
    internal sealed class RectSet
    {
        public const int Max = 12;
        public readonly List<Box> Rects = new();
        public bool Full;
        public Box Clip;   // the target (0, 0, w, h)

        public void Reset(int w, int h)
        {
            Rects.Clear();
            Full = false;
            Clip = new Box(0, 0, w, h);
        }
        public long Area
        {
            get
            {
                long a = 0;
                foreach (var r in Rects)
                    a += r.Area;
                return a;
            }
        }

        public void Add(Box b)
        {
            if (Full)
                return;
            b = b.Intersect(Clip);
            if (b.Empty)
                return;
            foreach (var r in Rects)
            if (r.Contains(b))
                return;
            // merge with a rect it overlaps or nearly touches (one GPU draw per rect: fewer, larger rects)
            for (int k = 0; k < Rects.Count; k++)
            {
                var r = Rects[k];
                var u = r.Union(b);
                if (Near(r, b) || u.Area <= r.Area + b.Area + 64 * 64)
                {
                    Rects.RemoveAt(k);
                    Add(u);   // (cascades into other rects the union now touches)
                    return;
                }
            }
            Rects.Add(b);
            if (Rects.Count > Max)
                Collapse();
        }

        private static bool Near(in Box a, in Box b) =>
            a.X0 < b.X1 + 16 && b.X0 < a.X1 + 16 && a.Y0 < b.Y1 + 16 && b.Y0 < a.Y1 + 16;

        /// <summary>Merge the pair whose union adds the least area until at most <see cref="Max"/> remain (disjoint).</summary>
        private void Collapse()
        {
            while (Rects.Count > Max)
            {
                int bi = 0, bj = 1;
                long best = long.MaxValue;
                for (int i = 0; i < Rects.Count; i++)
                    for (int j = i + 1; j < Rects.Count; j++)
                    {
                        long add = Rects[i].Union(Rects[j]).Area - Rects[i].Area - Rects[j].Area;
                        if (add < best)
                        {
                            best = add;
                            bi = i;
                            bj = j;
                        }
                    }
                var u = Rects[bi].Union(Rects[bj]);
                Rects.RemoveAt(bj);
                Rects.RemoveAt(bi);
                Add(u);
            }
        }

        public bool Intersects(in Box b)
        {
            foreach (var r in Rects)
            if (r.Intersects(b))
                return true;
            return false;
        }
    }

    // ── damage between consecutive display lists (accumulated until the next submit) ─────────────────────────────

    internal static readonly RectSet Pending = new();
    /// <summary>[perf-pace] The part of <see cref="Pending"/> below each list's overlay cut (<see cref="CutOf"/>): what the
    /// base raster under the full-screen overlays must redraw; and whether anything at / above a cut changed.</summary>
    internal static readonly RectSet PendingBase = new();
    internal static bool PendingTail;
    private static void SetFull(string why)
    {
        Pending.Full = true;
        PendingBase.Full = true;
        PendingTail = true;
        Why(why);
    }
    private static int _chainVersion = -1;
    private static int _fbW, _fbH;
    /// <summary>The list version the pending damage leads to (its base is the list last submitted).</summary>
    internal static int ChainVersion => _chainVersion;
    /// <summary>Env BDV_DOM_DAMAGELOG=1: every 120th submit prints the damage (diagnostics).</summary>
    internal static readonly bool Log = Environment.GetEnvironmentVariable("BDV_DOM_DAMAGELOG") == "1";

    // where each instance of the newest list was in the list last submitted (−1: new / not matched): copies and matched
    // positions (an instance changed in place keeps its position); composed over the builds between two submits
    private static int[] _map = Array.Empty<int>(), _local = Array.Empty<int>(), _shownMap = Array.Empty<int>(), _mapScratch = Array.Empty<int>();
    private static bool _mapIdentity = true, _shownIdentity = true;
    private static int _mapCount, _shownMapCount;

    /// <summary>Diagnostics (BDV_DOM_DAMAGELOG): why whole-target damage was declared, counted.</summary>
    internal static readonly Dictionary<string, int> FullReasons = new();
    internal static void Why(string reason)
    {
        if (Log)
        {
            FullReasons.TryGetValue(reason, out int n);
            FullReasons[reason] = n + 1;
        }
        if (Prof.On)
            Prof.Count("damage.why " + reason);
    }

    /// <summary>A list was built (<paramref name="cur"/> from <paramref name="prev"/>): add what differs to the pending damage.</summary>
    internal static void OnBuilt(DisplayList prev, DisplayList cur, int fbW, int fbH, bool full, string? fullWhy = null)
    {
        if (fbW != _fbW || fbH != _fbH)
        {
            _fbW = fbW;
            _fbH = fbH;
            Pending.Reset(fbW, fbH);
            PendingBase.Reset(fbW, fbH);
            SetFull("size");
        }
        if (full)
            SetFull(fullWhy ?? "full build");
        else if (prev.Version != _chainVersion)
            SetFull("chain");
        _chainVersion = cur.Version;
        if (Pending.Full)
            return;
        long t0 = Prof.T();
        if (_local.Length < cur.Count)
            _local = new int[Math.Max(cur.Count, _local.Length * 2)];
        Diff(prev, cur);
        if (!Pending.Full)
        {
            // compose: cur → prev (local) → shown
            if (_map.Length < cur.Count)
                _map = new int[Math.Max(cur.Count, _map.Length * 2)];
            if (_mapIdentity)
                Array.Copy(_local, _map, cur.Count);
            else
            {
                // (prev's map is _map itself: read before overwrite — local indices point into prev, written in order;
                //  a copy keeps the old values first)
                if (_mapScratch.Length < _mapCount)
                    _mapScratch = new int[Math.Max(_mapCount, _mapScratch.Length * 2)];
                Array.Copy(_map, _mapScratch, _mapCount);
                for (int j = 0; j < cur.Count; j++)
                {
                    int i = _local[j];
                    _map[j] = i >= 0 && i < _mapCount ? _mapScratch[i] : -1;
                }
            }
            _mapIdentity = false;
            _mapCount = cur.Count;
        }
        Prof.Add("damage.diff", t0);
    }

    /// <summary>[perf-dom] The newest list was changed in place (no instance moved): its new version continues the chain; the
    /// map to the shown list is unchanged.</summary>
    internal static void OnPatchedInPlace(int baseVersion, int version)
    {
        if (baseVersion != _chainVersion)
            SetFull("chain");
        _chainVersion = version;
    }

    /// <summary>The list <paramref name="dl"/> is about to be drawn: start the next accumulation from it. Its map to the
    /// previously shown list stays readable through <see cref="ShownIndexOf"/> for this submit.</summary>
    internal static void Submitted(DisplayList dl, int fbW, int fbH)
    {
        bool known = !Pending.Full && _chainVersion == dl.Version;
        (_shownMap, _map) = (_map, _shownMap);
        _shownIdentity = _mapIdentity;
        _shownMapCount = known ? _mapCount : -1;
        if (known && _shownIdentity)
            _shownMapCount = dl.Count;
        _mapIdentity = true;
        _mapCount = dl.Count;
        _chainVersion = dl.Version;
        _fbW = fbW;
        _fbH = fbH;
        Pending.Reset(fbW, fbH);
        PendingBase.Reset(fbW, fbH);
        PendingTail = false;
    }

    /// <summary>During a submit: where instance <paramref name="i"/> of the list being drawn was in the list shown before
    /// (−1: unknown).</summary>
    internal static int ShownIndexOf(int i)
    {
        if (i < 0 || i >= _shownMapCount)
            return -1;
        return _shownIdentity ? i : _shownMap[i];
    }

    private static void Diff(DisplayList p, DisplayList c)
    {
        int pi = 0, ci = 0;
        foreach (var (dst, src, n) in c.Copies)
        {
            if (src < pi || dst < ci)
            {
                SetFull("reorder");
                return;
            }   // paint order changed (z-order): redraw everything once
            Gap(p, pi, src, c, ci, dst);
            if (Pending.Full)
                return;
            for (int k = 0; k < n; k++)
                _local[dst + k] = src + k;
            pi = src + n;
            ci = dst + n;
        }
        Gap(p, pi, p.Count, c, ci, c.Count);
    }

    /// <summary>Compare a gap of the previous list with the matching gap of the new one.</summary>
    private static void Gap(DisplayList p, int pa, int pb, DisplayList c, int ca, int cb)
    {
        var ph = p.Hash;
        var ch = c.Hash;
        while (pa < pb && ca < cb && ph[pa] == ch[ca])
        {
            _local[ca] = pa;
            pa++;
            ca++;
        }
        while (pb > pa && cb > ca && ph[pb - 1] == ch[cb - 1])
        {
            pb--;
            cb--;
            _local[cb] = pb;
        }
        if (pa == pb && ca == cb)
            return;
        if (pb - pa == cb - ca)
        {
            for (int k = 0; pa + k < pb; k++)
            {
                _local[ca + k] = pa + k;   // (changed in place: same position)
                if (ph[pa + k] != ch[ca + k])
                {
                    Add(p, pa + k);
                    Add(c, ca + k);
                }
            }
        }
        else
            Resync(p, pa, pb, c, ca, cb);
    }

    // [perf-dom] unequal middles (instances added / removed among unchanged ones — a chat line appended, a caret shown, a
    // row inserted): walk the new middle and find each instance's hash further on in the old one; the old instances
    // skipped over are gone, the new ones not found are new. Unchanged instances keep their positions (and the damage stays
    // local instead of covering everything between the first and the last difference).
    private static readonly Dictionary<ulong, int> _head = new();
    private static int[] _next = Array.Empty<int>();

    private static void Resync(DisplayList p, int pa, int pb, DisplayList c, int ca, int cb)
    {
        var ph = p.Hash;
        var ch = c.Hash;
        int n = pb - pa;
        if (_next.Length < n)
            _next = new int[Math.Max(n, _next.Length * 2)];
        _head.Clear();
        for (int k = pb - 1; k >= pa; k--)
        {
            _next[k - pa] = _head.TryGetValue(ph[k], out int h0) ? h0 : -1;
            _head[ph[k]] = k;
        }
        int i = pa;
        for (int j = ca; j < cb; j++)
        {
            int k = -1;
            if (_head.TryGetValue(ch[j], out int at))
            {
                while (at >= 0 && at < i)
                    at = _next[at - pa];   // (matches behind the old cursor are spent)
                if (at >= 0)
                {
                    _head[ch[j]] = at;
                    k = at;
                }
            }
            if (k < 0)
            {
                _local[j] = -1;
                Add(c, j);
                continue;
            }
            for (; i < k; i++)
                Add(p, i);
            _local[j] = k;
            i = k + 1;
        }
        for (; i < pb; i++)
            Add(p, i);
    }

    /// <summary>[scroll] A translation node moved / was re-clipped: its clip as shown before and now (everything in it moved).
    /// <paramref name="tail"/>: some of its content is at / after the overlay cut.</summary>
    internal static void AddMoved(in Box was, in Box now, bool tail)
    {
        if (Log)
        {
            if (was.Area > BigArea)
            {
                BigArea = was.Area;
                BigWhat = $"node moved {was}";
            }
        }
        One(was);
        One(now);
        if (tail)
            PendingTail = true;
        static void One(in Box r)
        {
            if (r.Empty)
                return;
            var c = r.Intersect(new Box(0, 0, _fbW, _fbH));
            if (c.Empty)
                return;
            Pending.Add(c);
            PendingBase.Add(c);
        }
    }

    /// <summary>Damage what instance <paramref name="i"/> of <paramref name="dl"/> paints: its rect, or the rect of the
    /// outermost layer around it whose effect spreads pixels.</summary>
    internal static void Add(DisplayList dl, int i)
    {
        var r = RectOf(dl, i);
        if (Log)
            Note(r, dl, i, "diff");
        Pending.Add(r);
        if (i < CutOf(dl, _fbW, _fbH))
            PendingBase.Add(r);
        else
            PendingTail = true;
    }

    // diagnostics (BDV_DOM_DAMAGELOG): the largest single contribution since the last submit
    internal static long BigArea; internal static string BigWhat = "";
    internal static void Note(in Box r, DisplayList dl, int i, string src)
    {
        if (r.Area <= BigArea)
            return;
        BigArea = r.Area;
        ref var it = ref dl.Items[i];
        int par = Parents(dl)[i];
        BigWhat = $"{src} #{i}/{dl.Count} kind {(int)it.Kind} flags {(int)it.Flags} tex {(dl.Tex[i] != null)} aux {dl.Aux[i]?.GetType().Name ?? "-"} rect {r}" + (par >= 0 ? $" (in layer #{par})" : "");
    }

    internal static Box RectOf(DisplayList dl, int i)
    {
        // the instance's rect, then through every layer around it (innermost first): a layer whose effect spreads pixels
        // widens it by that reach (blur / drop-shadow, a local SVG filter graph); one whose reach is not local (a resampled
        // transform layer, feTile / lighting / convolution) makes it the layer's whole rect; always within the layer's rect
        var r = dl.Bounds[i];
        var par = Parents(dl);
        for (int l = par[i]; l >= 0; l = par[l])
        {
            ref var b = ref dl.Items[l];
            int end = l + (int)b.Extra;
            if (end <= l || end >= dl.Count)
                continue;
            float reach = dl.Aux[end] is LayerEffect fe ? Reach(fe) : 0;
            var lr = BoundsOf(in b);
            ref var e = ref dl.Items[end];
            lr = lr.Intersect(new Box((int)MathF.Floor(e.K0), (int)MathF.Floor(e.K1), (int)MathF.Ceiling(e.K2), (int)MathF.Ceiling(e.K3)));
            if (reach < 0)
                r = lr;
            else if (reach > 0)
            {
                int m = (int)MathF.Ceiling(reach);
                r = new Box(r.X0 - m, r.Y0 - m, r.X1 + m, r.Y1 + m).Intersect(lr);
            }
        }
        return r;
    }

    // [perf-pace] the overlay cut: where the trailing run of root-level items that each cover half the target or more starts
    // (vignettes, film grain, scanlines, a full-screen tint over the page). Chrome composites such overlays as their own
    // layers over the page's raster; DomGpu keeps a raster of everything below the cut and draws the overlays over it.
    private sealed class Cut
    {
        public int Version = -1, W, H, At;
    }
    private static readonly ConditionalWeakTable<DisplayList, Cut> _cuts = new();
    private static readonly List<(int start, long area)> _roots = new();

    /// <summary>The first instance of <paramref name="dl"/>'s trailing full-screen overlays (<c>dl.Count</c>: none).</summary>
    internal static int CutOf(DisplayList dl, int fbW, int fbH)
    {
        var o = _cuts.GetOrCreateValue(dl);
        if (o.Version == dl.Version && o.W == fbW && o.H == fbH)
            return o.At;
        o.Version = dl.Version;
        o.W = fbW;
        o.H = fbH;
        _roots.Clear();
        for (int k = 0; k < dl.Count;)
        {
            ref var it = ref dl.Items[k];
            if (it.Kind == DomGpu.KLayerBegin)
            {
                int end = k + (int)it.Extra;
                if (end > k && end < dl.Count)
                {
                    _roots.Add((k, BoundsOf(in it).Intersect(BoundsOf(in dl.Items[end])).Area));
                    k = end + 1;
                    continue;
                }
            }
            _roots.Add((k, dl.Bounds[k].Area));
            k++;
        }
        long half = (long)fbW * fbH / 2;
        int at = dl.Count;
        for (int r = _roots.Count - 1; r >= 0 && half > 0 && _roots[r].area >= half; r--)
            at = _roots[r].start;
        o.At = at;
        return at;
    }

    /// <summary>[perf-dom] How far a layer's effect moves a pixel (device px), −1 = everywhere in the layer.</summary>
    internal static float Reach(LayerEffect fe)
    {
        if (fe.Resample)
            return -1;
        float r = 0;
        foreach (var st in fe.Steps)
            r += (st.shadow ? MathF.Max(MathF.Abs(st.dx), MathF.Abs(st.dy)) : 0) + 4 * st.sigma + 4;
        if (fe.Chain is { } ch)
        {
            ch.Refresh();
            float cr = ch.Reach();
            if (cr < 0)
                return -1;
            r += cr;
        }
        return r;
    }

    // the innermost layer around each instance (by list version; recomputed when a list changes)
    private sealed class Par
    {
        public int Version = -1; public int[] Of = Array.Empty<int>();
    }
    private static readonly ConditionalWeakTable<DisplayList, Par> _par = new();
    private static readonly List<int> _openEnds = new(), _openBegins = new();

    /// <summary>Per instance: the begin index of the innermost layer containing it, or −1 (a layer's own begin / end commands
    /// belong to its parent: the end is its composite into the parent).</summary>
    private static int[] Parents(DisplayList dl)
    {
        var o = _par.GetOrCreateValue(dl);
        if (o.Version == dl.Version && o.Of.Length >= dl.Count)
            return o.Of;
        if (o.Of.Length < dl.Count)
            o.Of = new int[Math.Max(dl.Count, o.Of.Length * 2)];
        o.Version = dl.Version;
        _openEnds.Clear();
        _openBegins.Clear();
        for (int k = 0; k < dl.Count; k++)
        {
            while (_openEnds.Count > 0 && _openEnds[^1] <= k)
            {
                _openEnds.RemoveAt(_openEnds.Count - 1);
                _openBegins.RemoveAt(_openBegins.Count - 1);
            }
            o.Of[k] = _openBegins.Count > 0 ? _openBegins[^1] : -1;
            ref var it = ref dl.Items[k];
            if (it.Kind != DomGpu.KLayerBegin)
                continue;
            int end = k + (int)it.Extra;
            if (end <= k || end >= dl.Count)
                continue;
            _openEnds.Add(end);
            _openBegins.Add(k);
        }
        return o.Of;
    }
}
