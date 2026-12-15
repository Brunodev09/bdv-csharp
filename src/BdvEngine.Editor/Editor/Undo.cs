using System.Numerics;

namespace BdvEngine.Editor;

/// <summary>One undoable editor edit. <see cref="Do"/> is (re)applying it, <see cref="Undo"/> reverting it.</summary>
public interface IEditorCommand
{
    string Label
    {
        get;
    }
    void Do();
    void Undo();
    /// <summary>Fold <paramref name="next"/> into this command (a drag that continues the same edit). Default: no.</summary>
    bool TryMerge(IEditorCommand next) => false;
    /// <summary>The node the edit touched (its scene is marked dirty), if any.</summary>
    SimObject? Node => null;
    /// <summary>The edited object when it is a file-backed resource (material, data resource): saved with Save All.</summary>
    object? Target => null;
}

/// <summary>[editor-save] One value an edit changed: the node it belongs to, the object that owns the member and the member's
/// name (or a member path relative to the node), and the values before and after. The save ledger (Editor/Save) reads these
/// to know what Ctrl+S has to save in a code-first game.</summary>
public readonly record struct ValueChange(SimObject? Node, object? Target, string Member, object? Before, object? After, string? Path = null);

/// <summary>[editor-save] An edit that can list the values it changed (<see cref="ValueChange"/>).</summary>
public interface IValueEdit
{
    IEnumerable<ValueChange> Changes
    {
        get;
    }
}

/// <summary>The editor's undo/redo history. Every edit the editor makes — inspector fields, gizmo drags,
/// visibility, rename, duplicate, delete, reparent, HTTP <c>/editor/set</c> — goes through <see cref="Push"/>.</summary>
public sealed class UndoStack
{
    private readonly List<IEditorCommand> _done = new();
    private readonly List<IEditorCommand> _undone = new();
    public const int Limit = 500;

    /// <summary>Bumped on every change — "dirty since last save" compares against it.</summary>
    public int Version
    {
        get; private set;
    }
    public IReadOnlyList<IEditorCommand> History => _done;
    public IReadOnlyList<IEditorCommand> RedoList => _undone;
    public bool CanUndo => _done.Count > 0;
    public bool CanRedo => _undone.Count > 0;
    public event Action<IEditorCommand, string>? Changed;   // (command, "do" | "undo" | "redo")

    /// <summary>Record <paramref name="cmd"/>; with <paramref name="execute"/> it is applied now, otherwise it
    /// was already applied (a widget that edited live) and is only recorded.</summary>
    public void Push(IEditorCommand cmd, bool execute = true)
    {
        if (execute)
            cmd.Do();
        _undone.Clear();
        if (_done.Count > 0 && _done[^1].TryMerge(cmd))
        {
            Version++;
            Changed?.Invoke(cmd, "do");
            return;
        }
        _done.Add(cmd);
        if (_done.Count > Limit)
            _done.RemoveAt(0);
        Version++;
        Changed?.Invoke(cmd, "do");
    }

    public IEditorCommand? Undo()
    {
        if (_done.Count == 0)
            return null;
        var c = _done[^1];
        _done.RemoveAt(_done.Count - 1);
        try
        {
            c.Undo();
        }
        catch (Exception e) { Console.Error.WriteLine($"[editor] undo '{c.Label}' failed: {e.Message}"); }
        _undone.Add(c);
        Version++;
        Changed?.Invoke(c, "undo");
        return c;
    }

    public IEditorCommand? Redo()
    {
        if (_undone.Count == 0)
            return null;
        var c = _undone[^1];
        _undone.RemoveAt(_undone.Count - 1);
        try
        {
            c.Do();
        }
        catch (Exception e) { Console.Error.WriteLine($"[editor] redo '{c.Label}' failed: {e.Message}"); }
        _done.Add(c);
        Version++;
        Changed?.Invoke(c, "redo");
        return c;
    }

    public void Clear()
    {
        _done.Clear();
        _undone.Clear();
        Version++;
    }

    /// <summary>[editor-save] Put a command on the redo list (an undone save brought back after the reload it caused).</summary>
    internal void PushUndone(IEditorCommand cmd)
    {
        _undone.Add(cmd);
        Version++;
    }
}

/// <summary>Set a value through a getter/setter pair (any field, property, struct member chain).</summary>
public sealed class SetValueCommand : IEditorCommand, IValueEdit
{
    /// <summary>[editor-save] The member path relative to <see cref="Node"/> when the edit came in as one (<c>/editor/set</c>).</summary>
    public string? Path
    {
        get; init;
    }
    public IEnumerable<ValueChange> Changes
    {
        get
        {
            if (Path != null)
                yield return new ValueChange(Node, null, "", Old, New, Path);   // (a path relative to the node wins)
            else if (Key is System.Runtime.CompilerServices.ITuple { Length: 2 } k && k[0] is { } target && k[1] is string member)
                yield return new ValueChange(Node, target, member, Old, New, Path);
        }
    }

    private readonly Action<object?> _set;
    public object? Old
    {
        get;
    }
    public object? New
    {
        get; private set;
    }
    public string Label
    {
        get;
    }
    /// <summary>Identifies the edited slot so consecutive edits of one field merge into one undo step.</summary>
    public object? Key
    {
        get; init;
    }
    public SimObject? Node
    {
        get; init;
    }
    public object? Target
    {
        get; init;
    }

    public SetValueCommand(string label, Action<object?> set, object? oldValue, object? newValue)
    {
        Label = label;
        _set = set;
        Old = oldValue;
        New = newValue;
    }

    public void Do() => _set(New);
    public void Undo() => _set(Old);

    private long _stamp = System.Diagnostics.Stopwatch.GetTimestamp();

    /// <summary>Edits of the same slot within a second of each other (a drag, typing) are one undo step.</summary>
    public bool TryMerge(IEditorCommand next)
    {
        if (Key == null || next is not SetValueCommand s || !Equals(s.Key, Key))
            return false;
        if (System.Diagnostics.Stopwatch.GetElapsedTime(_stamp).TotalSeconds > 1.0)
            return false;
        New = s.New;
        _stamp = System.Diagnostics.Stopwatch.GetTimestamp();
        return true;
    }
}

/// <summary>A node's local transform before/after (gizmo drags, transform fields).</summary>
public readonly record struct TransformState(Vector3 Position, Vector3 Rotation, Vector3 Scale, Quaternion Orientation, bool UseOrientation)
{
    public static TransformState Of(Transform t) => new(t.Position, t.Rotation, t.Scale, t.Orientation, t.UseOrientation);
    public void ApplyTo(Transform t)
    {
        t.Position = Position;
        t.Rotation = Rotation;
        t.Scale = Scale;
        t.Orientation = Orientation;
        t.UseOrientation = UseOrientation;
    }

    /// <summary>[editor-save] The transform members that differ between two states.</summary>
    public static IEnumerable<ValueChange> Diff(SimObject node, TransformState a, TransformState b)
    {
        var t = node.Transform;
        if (a.Position != b.Position)
            yield return new ValueChange(node, t, "Position", a.Position, b.Position);
        if (a.UseOrientation != b.UseOrientation)
            yield return new ValueChange(node, t, "UseOrientation", a.UseOrientation, b.UseOrientation);
        if (b.UseOrientation ? a.Orientation != b.Orientation : a.Rotation != b.Rotation)
            yield return b.UseOrientation ? new ValueChange(node, t, "Orientation", a.Orientation, b.Orientation) : new ValueChange(node, t, "Rotation", a.Rotation, b.Rotation);
        if (a.Scale != b.Scale)
            yield return new ValueChange(node, t, "Scale", a.Scale, b.Scale);
    }
}

public sealed class TransformCommand : IEditorCommand, IValueEdit
{
    private readonly SimObject _node;
    private readonly TransformState _before, _after;
    public IEnumerable<ValueChange> Changes => TransformState.Diff(_node, _before, _after);
    public string Label
    {
        get;
    }
    public TransformCommand(SimObject node, TransformState before, TransformState after, string label = "Transform")
    {
        _node = node;
        _before = before;
        _after = after;
        Label = $"{label} {node.Name}";
    }
    public SimObject? Node => _node;
    public void Do() => _after.ApplyTo(_node.Transform);
    public void Undo() => _before.ApplyTo(_node.Transform);
}

/// <summary>Detach a node (undo re-attaches it at the same index). The node's components stay loaded while the
/// command is in the history, so undo brings it back exactly as it was.</summary>
public sealed class DeleteNodeCommand : IEditorCommand
{
    private readonly SimObject _node, _parent;
    private int _index;
    public string Label
    {
        get;
    }
    public SimObject? Node => _parent;
    public DeleteNodeCommand(SimObject node)
    {
        _node = node;
        _parent = node.Parent ?? throw new InvalidOperationException("cannot delete a root");
        Label = $"Delete {node.Name}";
    }
    public void Do()
    {
        _index = IndexOf(_parent, _node);
        _parent.RemoveChild(_node);
    }
    public void Undo() => InsertAt(_parent, _node, _index);

    internal static int IndexOf(SimObject parent, SimObject child)
    {
        var ch = parent.Children;
        for (int i = 0; i < ch.Count; i++)
        if (ReferenceEquals(ch[i], child))
            return i;
        return -1;
    }

    /// <summary>Re-insert at an index: SimObject only appends, so move the later siblings behind it.</summary>
    internal static void InsertAt(SimObject parent, SimObject child, int index)
    {
        if (index < 0 || index >= parent.ChildCount)
            parent.AddChild(child);
        else
            parent.AddChildAt(child, index);
    }
}

/// <summary>A node added by the editor (duplicate, new node, instanced scene). Undo detaches it.</summary>
public sealed class AddNodeCommand : IEditorCommand
{
    private readonly SimObject _node, _parent;
    private readonly int _index;
    public string Label
    {
        get;
    }
    public SimObject Added => _node;
    SimObject? IEditorCommand.Node => _parent;
    /// <summary>How the node joins its parent (default: a plain AddChild; the shell passes the model's ownership-aware add).</summary>
    public Action<SimObject, SimObject>? Attach
    {
        get; init;
    }
    public AddNodeCommand(SimObject node, SimObject parent, string label, int index = -1)
    {
        _node = node;
        _parent = parent;
        _index = index;
        Label = label;
    }
    public void Do()
    {
        if (_node.Parent != null)
            return;
        if (Attach != null)
        {
            Attach(_parent, _node);
            if (_index >= 0)
            {
                _parent.MoveChild(_node, Math.Min(_index, _parent.ChildCount - 1));
            }
        }
        else
            DeleteNodeCommand.InsertAt(_parent, _node, _index);
        if (!_node.IsLoaded && _parent.IsLoaded && Gfx.Ctx != null)
            _node.Load();
    }
    public void Undo() => _parent.RemoveChild(_node);
}

public sealed class ReparentCommand : IEditorCommand
{
    private readonly SimObject _node, _from, _to;
    private readonly int _fromIndex;
    private readonly TransformState _before, _after;
    public string Label
    {
        get;
    }

    /// <summary>Move <paramref name="node"/> under <paramref name="to"/>, keeping its world transform.</summary>
    public ReparentCommand(SimObject node, SimObject to)
    {
        _node = node;
        _from = node.Parent!;
        _to = to;
        _fromIndex = DeleteNodeCommand.IndexOf(_from, node);
        _before = TransformState.Of(node.Transform);
        var world = node.WorldMatrix;
        var t = new Transform();
        t.CopyFrom(node.Transform);
        if (Matrix4x4.Invert(to.WorldMatrix, out var inv) && Matrix4x4.Decompose(world * inv, out var s, out var q, out var p))
        {
            t.Position = p;
            t.Scale = s;
            if (t.UseOrientation)
                t.Orientation = q;
            else
                t.Rotation = EulerMath.EngineEulerFromQuaternion(q);
        }
        _after = TransformState.Of(t);
        Label = $"Move {node.Name} under {to.Name}";
    }
    public SimObject? Node => _to;

    public void Do()
    {
        _from.RemoveChild(_node);
        _to.AddChild(_node);
        _after.ApplyTo(_node.Transform);
    }

    public void Undo()
    {
        _to.RemoveChild(_node);
        DeleteNodeCommand.InsertAt(_from, _node, _fromIndex);
        _before.ApplyTo(_node.Transform);
    }
}

public sealed class CompositeCommand : IEditorCommand, IValueEdit
{
    private readonly List<IEditorCommand> _items;
    public IReadOnlyList<IEditorCommand> Items => _items;
    public IEnumerable<ValueChange> Changes => _items.OfType<IValueEdit>().SelectMany(i => i.Changes);
    public string Label
    {
        get;
    }
    public CompositeCommand(string label, IEnumerable<IEditorCommand> items)
    {
        Label = label;
        _items = items.ToList();
    }
    public SimObject? Node => _items.Select(i => i.Node).FirstOrDefault(n => n != null);
    public void Do()
    {
        foreach (var c in _items)
            c.Do();
    }
    public void Undo()
    {
        for (int i = _items.Count - 1; i >= 0; i--)
            _items[i].Undo();
    }
}

/// <summary>Material colour edits: <c>Color</c> and <c>ColorLinear</c> share one value (setting Color clears the linear
/// override), so an undo restores both.</summary>
public sealed class MaterialColorCommand : IEditorCommand, IValueEdit
{
    private readonly Material _m;
    private readonly (Color C, Vector4? L) _before;
    private (Color C, Vector4? L) _after;
    public IEnumerable<ValueChange> Changes
    {
        get
        {
            if (_after.L is { } l)
                yield return new ValueChange(Node, _m, "ColorLinear", _before.L ?? _before.C.ToVector4(), l);
            else
                yield return new ValueChange(Node, _m, "Color", _before.C, _after.C);
        }
    }
    private long _stamp = System.Diagnostics.Stopwatch.GetTimestamp();
    public string Label
    {
        get;
    }

    public static (Color, Vector4?) Capture(Material m) => (m.Color, m.HasColorLinear ? m.ColorLinear : null);

    public object? Target => _m;
    public SimObject? Node
    {
        get; init;
    }
    public MaterialColorCommand(Material m, (Color, Vector4?) before, (Color, Vector4?) after)
    {
        _m = m;
        _before = before;
        _after = after;
        Label = $"Colour of {m.Name}";
    }

    private void Apply((Color C, Vector4? L) s)
    {
        _m.Color = s.C;
        if (s.L is { } l)
            _m.ColorLinear = l;
    }
    public void Do() => Apply(_after);
    public void Undo() => Apply(_before);
    public bool TryMerge(IEditorCommand next)
    {
        if (next is not MaterialColorCommand c || !ReferenceEquals(c._m, _m))
            return false;
        if (System.Diagnostics.Stopwatch.GetElapsedTime(_stamp).TotalSeconds > 1.0)
            return false;
        _after = c._after;
        _stamp = System.Diagnostics.Stopwatch.GetTimestamp();
        return true;
    }
}
