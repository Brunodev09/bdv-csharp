namespace BdvEngine.Gui;

/// <summary>What a drop target says about the payload currently hovering it.</summary>
public enum DropResult : byte
{
    None, Accept, Reject
}

/// <summary>
/// Everything in flight during a drag: the user data, where it came from, and the ghost drawn
/// under the cursor. Built by a drag source (<see cref="Box.OnDragStart"/>, or an
/// <see cref="IDragSource"/> like <see cref="InventoryGrid"/>), read by drop targets.
/// </summary>
public sealed class DragPayload
{
    /// <summary>The thing being dragged (an <see cref="InventoryItem"/>, a string id, ...).</summary>
    public object? Data;
    /// <summary>Optional type tag targets can filter on ("item", "skill", "card").</summary>
    public string Kind = "";
    /// <summary>Element the drag started from.</summary>
    public Element? Source;
    /// <summary>Drawn under the cursor; any element (an <see cref="ItemIcon"/>, a styled box). Null = no ghost.</summary>
    public Element? Ghost;
    public float GhostWidth = 48, GhostHeight = 48;
    /// <summary>Cursor position inside the ghost, so the ghost doesn't jump to the cursor's corner.</summary>
    public float GrabX = 24, GrabY = 24;
    public float GhostAlpha = 0.92f;
    /// <summary>Draw a soft rectangular shadow under the ghost (off for icon-only ghosts).</summary>
    public bool GhostShadow = true;
    /// <summary>Modifiers held when the drag started (e.g. Shift = split a stack).</summary>
    public bool StartShift, StartCtrl, StartAlt;
    /// <summary>Modifiers held right now.</summary>
    public bool Shift, Ctrl, Alt;
    /// <summary>Cursor in logical UI px.</summary>
    public float X, Y;
    /// <summary>Drop target under the cursor and its verdict this frame.</summary>
    public Element? Target;
    public DropResult Result;
    /// <summary>Called when the drag ends without a successful drop (released over nothing / a
    /// rejecting target, Escape, right-click). Restore whatever the source lifted.</summary>
    public Action<DragPayload>? OnCancel;
    /// <summary>Called after a target accepted the drop.</summary>
    public Action<DragPayload, Element>? OnDropped;

    /// <summary>Ghost's top-left in logical px.</summary>
    public float GhostX => X - GrabX;
    public float GhostY => Y - GrabY;
}

/// <summary>Elements that can start a drag implement this (Box does, via its delegates).</summary>
public interface IDragSource
{
    /// <summary>False when this element currently has nothing to drag (the search for a drag
    /// source then continues up the tree).</summary>
    bool CanDrag => true;

    /// <summary>Return a payload to start dragging, or null to refuse. (x, y) is where the press
    /// started, in logical px; the modifiers are those held at that moment.</summary>
    DragPayload? BeginDrag(float x, float y, bool shift, bool ctrl, bool alt);
}

/// <summary>Elements that accept drops implement this (Box does, via its delegates).</summary>
public interface IDropTarget
{
    /// <summary>Called every frame while a payload hovers this element. Return Accept / Reject to
    /// drive the highlight (<c>:drop-ok</c> / <c>:drop-bad</c>), or None to be ignored (the search
    /// continues to ancestors).</summary>
    DropResult DragOver(DragPayload payload);
    /// <summary>The payload left (or the drag ended) without dropping here.</summary>
    void DragLeave(DragPayload payload)
    {
    }
    /// <summary>Released over this target after it said Accept. Return true if the drop happened.</summary>
    bool Drop(DragPayload payload);
}

/// <summary>
/// The drag &amp; drop controller, one per <see cref="Root"/> (<c>root.Drag</c>). It starts drags
/// once the pointer moves <see cref="Threshold"/> px from a press on a drag source, runs the
/// target protocol, draws the ghost on top of everything, and cancels on Escape or right-click.
/// <code>
/// var slot = new Box().Size(64, 64);
/// slot.OnDragStart = (x, y, mods) => new DragPayload { Data = "potion", Ghost = new ItemIcon(potionTex), GhostWidth = 56, GhostHeight = 56 };
/// bin.AcceptsDrop = p => p.Data is string;
/// bin.OnDrop = p => Console.WriteLine($"dropped {p.Data}");
/// </code>
/// </summary>
public sealed class DragDrop
{
    /// <summary>Pixels the pointer must travel with the button held before a drag starts.</summary>
    public float Threshold = 5f;
    public bool IsDragging => Current != null;
    public DragPayload? Current
    {
        get; private set;
    }
    /// <summary>Fired when a drag starts / ends (dropped = true when a target took it).</summary>
    public event Action<DragPayload>? Started;
    public event Action<DragPayload, bool>? Ended;

    internal IDragSource? Candidate;
    internal float PressX, PressY;
    internal bool PressShift, PressCtrl, PressAlt;
    /// <summary>True on the frame a drag ended — the release must not also count as a click.</summary>
    internal bool EndedThisFrame;

    /// <summary>Start a drag programmatically (click-to-pick-up interactions).</summary>
    public void Begin(DragPayload payload)
    {
        if (Current != null)
            Cancel();
        Current = payload;
        Candidate = null;
        Started?.Invoke(payload);
    }

    /// <summary>Abort the drag; the source's <see cref="DragPayload.OnCancel"/> restores state.</summary>
    public void Cancel()
    {
        var p = Current;
        if (p == null)
            return;
        Current = null;
        if (p.Target is IDropTarget t)
            t.DragLeave(p);
        p.Target = null;
        p.OnCancel?.Invoke(p);
        EndedThisFrame = true;
        Ended?.Invoke(p, false);
    }

    internal void Press(Element? hovered, float x, float y, Context ctx)
    {
        Candidate = null;
        for (var e = hovered; e != null; e = e.Parent)
            if (e is IDragSource s && s.CanDrag && e.EffectiveInteractable)
            {
                Candidate = s;
                break;
            }
        PressX = x;
        PressY = y;
        PressShift = ctx.Shift;
        PressCtrl = ctx.Ctrl;
        PressAlt = ctx.Alt;
    }

    internal void Update(Root root, Context ctx)
    {
        // start
        if (Current == null && Candidate != null && ctx.MouseDown)
        {
            float dx = ctx.MouseX - PressX, dy = ctx.MouseY - PressY;
            if (dx * dx + dy * dy >= Threshold * Threshold)
            {
                var src = Candidate;
                Candidate = null;
                var p = src.BeginDrag(PressX, PressY, PressShift, PressCtrl, PressAlt);
                if (p != null)
                {
                    p.Source ??= src as Element;
                    p.StartShift = PressShift;
                    p.StartCtrl = PressCtrl;
                    p.StartAlt = PressAlt;
                    Current = p;
                    Started?.Invoke(p);
                }
            }
        }
        if (!ctx.MouseDown && Current == null)
            Candidate = null;

        var cur = Current;
        if (cur == null)
            return;
        cur.X = ctx.MouseX;
        cur.Y = ctx.MouseY;
        cur.Shift = ctx.Shift;
        cur.Ctrl = ctx.Ctrl;
        cur.Alt = ctx.Alt;

        // cancel
        if ((ctx.KeysPressed & UiKeys.Escape) != 0 || ctx.RightClicked)
        {
            Cancel();
            return;
        }

        // find the target: nearest ancestor-or-self of the hovered element that has an opinion
        Element? target = null;
        DropResult result = DropResult.None;
        for (var e = ctx.Hovered; e != null; e = e.Parent)
        {
            if (e is not IDropTarget dt || !e.EffectiveInteractable)
                continue;
            var r = dt.DragOver(cur);
            if (r == DropResult.None)
                continue;
            target = e;
            result = r;
            break;
        }
        if (cur.Target != null && cur.Target != target && cur.Target is IDropTarget old)
            old.DragLeave(cur);
        cur.Target = target;
        cur.Result = result;
        if (target != null)
        {
            target.DropStamp = ctx.Frame;
            target.DropAccepted = result == DropResult.Accept;
        }

        // drop
        if (ctx.MouseReleased)
        {
            Current = null;
            EndedThisFrame = true;
            bool dropped = false;
            if (target is IDropTarget t && result == DropResult.Accept)
            {
                dropped = t.Drop(cur);
                if (!dropped)
                    t.DragLeave(cur);
            }
            else if (target is IDropTarget t2)
                t2.DragLeave(cur);
            if (dropped)
                cur.OnDropped?.Invoke(cur, target!);
            else
                cur.OnCancel?.Invoke(cur);
            Ended?.Invoke(cur, dropped);
        }
    }

    internal void Render(Context ctx)
    {
        var p = Current;
        if (p?.Ghost == null)
            return;
        var g = p.Ghost;
        g.Parent = null;
        g.AnchorMin = g.AnchorMax = g.Pivot = System.Numerics.Vector2.Zero;
        g.X = p.GhostX;
        g.Y = p.GhostY;
        g.Width = p.GhostWidth;
        g.Height = p.GhostHeight;
        if (g is Box b)
            b.LayoutStamp = ctx.LayoutPass;   // size is ours, don't let it self-size
        g.Update(ctx);
        float a = g.Alpha;
        g.Alpha = a * p.GhostAlpha;
        float cx = g.X + g.Width * 0.5f, cy = g.Y + g.Height * 0.5f;
        if (p.GhostShadow)
            UiDraw.Shadow(new UiRect(g.X, g.Y, g.Width, g.Height), 4, 0, 8, 16, 0, new Color(0, 0, 0, 150), cutout: false);
        UiDraw.PushTransform(1.04f, cx, cy);
        if (!g.IsNativeUi)
            UiDraw.BeforeLegacy();
        g.Render(ctx);
        UiDraw.PopTransform();
        g.Alpha = a;
    }
}
