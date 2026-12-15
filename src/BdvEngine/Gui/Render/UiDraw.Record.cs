using System.Runtime.InteropServices;

namespace BdvEngine.Gui;

// [wyrdmark-perf-ui] Retained layers, the recording half (the cache itself is UiCompositor's UiLayerCache).
//
// A box whose CSS needs an offscreen layer (filter: drop-shadow / blur, mask-image, mix-blend-mode, a rotating transform, the
// rounded overflow clip) used to redraw that layer every frame: a render-target switch, a clear, the subtree, two blur passes
// and a shadow pass per drop-shadow, then the composite — 46 of the 66 render passes of a WYRDMARK frame for a HUD that did
// not change. Now, while a retained layer is open, UiDraw does not draw: Flush() appends the queued instances and the textures
// they sample (with each texture's content version) to the layer's recording — the layer's display list, the same data the GPU
// would have been given. At the layer's end the recording is compared with the last one that was rendered: byte-equal
// instances, the same textures at the same versions, the same nested composites → the layer's pixels are the same, so its
// cached result is composited and nothing is redrawn. Otherwise the recording is replayed into the layer's target (exactly the
// draws the immediate path makes) and the filter chain runs once. The comparison is of what is drawn, not of what changed in
// the tree, so nothing has to report changes: a text, a colour, a transition step, a canvas upload, a nested layer — anything
// that would draw a different pixel changes the recording.
public static partial class UiDraw
{
    /// <summary>The retained layer being recorded (null = draw).</summary>
    internal static UiRecording? Rec;

    internal struct RecOp
    {
        /// <summary>0 = a batch of instances, 1 = a nested layer's composite (<see cref="UiCompositor.CompRec"/>).</summary>
        public int Kind;
        public int I0, N, S0, SN, Comp, Blend;
        public float ViewW, ViewH;
    }

    /// <summary>A layer's display list: its batches (instances + slots with content versions) and nested composites.</summary>
    internal sealed class UiRecording
    {
        internal Instance[] Inst = new Instance[64];
        internal int InstCount;
        internal TexRef[] Slots = new TexRef[16];
        internal int[] SlotVer = new int[16];
        internal int SlotCount;
        internal RecOp[] Ops = new RecOp[8];
        internal int OpCount;
        internal UiCompositor.CompRec[] Comps = new UiCompositor.CompRec[2];
        internal int CompCount;
        /// <summary>Something drawn whose pixels the recording cannot vouch for (a render target's texture, a raw GL handle, a
        /// texture not loaded yet): the layer is rendered every frame, as before.</summary>
        internal bool Volatile;
        internal string? VolatileWhy;
        internal float TextGamma;

        internal void Clear()
        {
            Array.Clear(Slots, 0, SlotCount);
            Array.Clear(Comps, 0, CompCount);   // (no references held past a frame)
            InstCount = SlotCount = OpCount = CompCount = 0;
            Volatile = false;
            VolatileWhy = null;
            TextGamma = UiDraw.TextGamma;
        }

        internal ref RecOp AddOp()
        {
            if (OpCount == Ops.Length)
                Array.Resize(ref Ops, Ops.Length * 2);
            ref var o = ref Ops[OpCount++];
            o = default;
            return ref o;
        }

        internal int AddComp(in UiCompositor.CompRec c)
        {
            if (CompCount == Comps.Length)
                Array.Resize(ref Comps, Comps.Length * 2);
            Comps[CompCount] = c;
            return CompCount++;
        }

        /// <summary>Would this recording draw the same pixels as <paramref name="o"/>?</summary>
        internal bool SameAs(UiRecording o)
        {
            if (InstCount != o.InstCount || SlotCount != o.SlotCount || OpCount != o.OpCount || CompCount != o.CompCount || TextGamma != o.TextGamma)
                return false;
            if (!MemoryMarshal.AsBytes(Ops.AsSpan(0, OpCount)).SequenceEqual(MemoryMarshal.AsBytes(o.Ops.AsSpan(0, OpCount))))
                return false;
            for (int s = 0; s < SlotCount; s++)
                if (SlotVer[s] != o.SlotVer[s] || !Slots[s].Same(o.Slots[s]))
                    return false;
            for (int c = 0; c < CompCount; c++)
                if (!Comps[c].Same(o.Comps[c]))
                    return false;
            return MemoryMarshal.AsBytes(Inst.AsSpan(0, InstCount)).SequenceEqual(MemoryMarshal.AsBytes(o.Inst.AsSpan(0, InstCount)));
        }
    }

    /// <summary>Flush() while a retained layer records: append the batch (no GPU work).</summary>
    private static void RecordBatch(UiRecording r)
    {
        ref var op = ref r.AddOp();
        op.Kind = 0;
        op.I0 = r.InstCount;
        op.N = _count;
        op.S0 = r.SlotCount;
        op.SN = _slotCount;
        op.Blend = (int)_blend;
        op.ViewW = _viewW;
        op.ViewH = _viewH;
        if (r.Inst.Length < r.InstCount + _count)
            Array.Resize(ref r.Inst, Math.Max(r.Inst.Length * 2, r.InstCount + _count));
        Array.Copy(_buf, 0, r.Inst, r.InstCount, _count);
        r.InstCount += _count;
        if (r.Slots.Length < r.SlotCount + _slotCount)
        {
            int n = Math.Max(r.Slots.Length * 2, r.SlotCount + _slotCount);
            Array.Resize(ref r.Slots, n);
            Array.Resize(ref r.SlotVer, n);
        }
        for (int s = 0; s < _slotCount; s++)
        {
            r.Slots[r.SlotCount] = _slots[s];
            r.SlotVer[r.SlotCount] = VersionOf(_slots[s], r);
            r.SlotCount++;
        }
        _count = 0;
        _slotCount = 0;
    }

    /// <summary>The content version a recording keys a slot's texture on. Engine atlases (glyph pages, font atlases, the gradient
    /// ramps) are trusted at 0: a draw's own lookup places what it samples there in the same frame. A <see cref="Texture"/> bumps
    /// <see cref="Texture.ContentVersion"/> on every upload; the compositor's own targets have versions of their own
    /// (<see cref="UiCompositor.RtVersion"/>); anything else (a game's render target, a raw handle, a texture that has never been
    /// uploaded) makes the recording volatile.</summary>
    private static int VersionOf(in TexRef t, UiRecording r)
    {
        if (t.Tex != null)
        {
            if (UiCompositor.RtVersion(t.Tex, out int v))
                return v;
            if (ReferenceEquals(t.Tex, UiGradientRamps.Texture))
                return 0;
            int cv = t.Tex.ContentVersion;
            if (cv <= 0 || t.Tex.IsDisposed)
            {
                r.Volatile = true;
                r.VolatileWhy ??= t.Tex.Name;
            }
            return cv;
        }
        if (t.Page != null || t.Font != null || t.Glyphs)
            return 0;
        r.Volatile = true;
        r.VolatileWhy ??= "raw texture handle";
        return 0;
    }

    /// <summary>Draw a recording into the bound target: its batches as the immediate path would have flushed them (same
    /// instances, slots and viewport), its nested composites through <see cref="UiCompositor.ReplayComposite"/>.</summary>
    internal static void Replay(UiRecording r)
    {
        var gl = Gfx.Ctx;
        if (gl == null)
            return;
        var st = Save();
        for (int k = 0; k < r.OpCount; k++)
        {
            ref var op = ref r.Ops[k];
            if (op.Kind == 1)
            {
                UiCompositor.ReplayComposite(ref r.Comps[op.Comp]);
                continue;
            }
            if (_buf.Length < op.N)
                Array.Resize(ref _buf, Math.Max(_buf.Length * 2, op.N));
            Array.Copy(r.Inst, op.I0, _buf, 0, op.N);
            _count = op.N;
            for (int s = 0; s < op.SN; s++)
                _slots[s] = r.Slots[op.S0 + s];
            _slotCount = op.SN;
            _viewW = op.ViewW;
            _viewH = op.ViewH;
            _blend = (UiBlend)op.Blend;
            FlushGpu(gl);
        }
        Restore(st);
    }

    /// <summary>A retained layer's result drawn in the batch: a premultiplied image at screen corners (x0, y0)–(x1, y1) (no
    /// transform: they are already in the space drawn into), the content's uv extent in the bottom-up target, under the current
    /// clip — what the compositing shader draws for a layer without a mask, colour matrix, blend mode or opacity.</summary>
    internal static void LayerImage(Texture tex, float x0, float y0, float x1, float y1, float uMax, float vMax)
    {
        int slot = SlotFor(new TexRef { Tex = tex });
        ref var i = ref Next(KindImage, out var ok);
        if (!ok)
            return;
        i.X = x0;
        i.Y = y0;
        i.W = x1 - x0;
        i.H = y1 - y0;
        i.U0 = 0;
        i.V0 = 1;
        i.U1 = uMax;
        i.V1 = 1 - vMax;
        i.C0 = 0xFFFFFFFFu;   // white, opaque: × 1
        i.P0 = 0;
        i.P1 = 0;
        i.P2 = 0;
        i.Q0 = 1;             // premultiplied source
        i.Tex = slot;
    }

    /// <summary>A legacy (SpriteBatcher) widget drawing while a retained layer records would land outside the layer: retained
    /// layers are only opened over subtrees of native boxes (<see cref="Box.SubtreeRecordable"/>); this is the safety net.</summary>
    private static bool _legacyWarned;
    private static void LegacyWhileRecording()
    {
        if (Rec == null)
            return;
        Rec.Volatile = true;
        Rec.VolatileWhy ??= "legacy widget";
        if (!_legacyWarned)
        {
            _legacyWarned = true;
            Console.Error.WriteLine("[ui] a legacy (SpriteBatcher) widget drew inside a retained layer (UiCompositor): it is drawn outside the layer");
        }
    }
}
