namespace BdvEngine;

/// <summary>
/// [webgpu] Per-flush vertex streams for the immediate 2D / UI renderers (<see cref="SpriteBatcher"/>, <see cref="Draw"/>,
/// <c>Gui.UiDraw</c>, <see cref="Lighting"/>, <see cref="Bloom"/>). Each renderer re-uploads its vertex buffer with
/// <c>glBufferData</c> before every draw, several times a frame. On OpenGL that is cheap (the driver orphans) and the pool
/// is a single slot: GL behaves exactly as before. On WebGPU (<c>RhiGl</c>) a <c>glBufferData</c> on a buffer the open
/// encoder already draws from must be orphaned into a per-submission ring, with a CPU copy kept and uploaded a second time
/// after the submit — so each flush takes the next slot (its own VAO / buffers) whose buffer the open encoder doesn't read
/// yet. The slots are re-used from the first one after every submit, so a frame's n-th flush keeps landing in the n-th slot
/// (each slot's storage settles at that flush's size).
/// </summary>
internal sealed class StreamSlots<T> where T : class
{
    private readonly List<T> _slots = new();
    private readonly Func<T> _create;
    private readonly Func<T, uint> _buffer;
    private int _cursor;
    private long _serial = -1;
    /// <summary>Flushes per submission beyond this orphan (correct, just slower).</summary>
    private const int MaxSlots = 128;

    /// <param name="create">Creates one slot (VAO + buffers), on the GL thread.</param>
    /// <param name="buffer">The buffer whose use by the open encoder makes a slot busy (its vertex buffer).</param>
    public StreamSlots(Func<T> create, Func<T, uint> buffer)
    {
        _create = create;
        _buffer = buffer;
    }

    /// <summary>Every slot created so far (for disposal).</summary>
    public IReadOnlyList<T> All => _slots;

    /// <summary>The slot to upload into and draw from next.</summary>
    public T Next()
    {
        if (_slots.Count == 0)
            _slots.Add(_create());
        var rhi = Gfx.Rhi;
        if (rhi == null)
            return _slots[0];
        if (rhi.Serial != _serial)
        {
            _serial = rhi.Serial;
            _cursor = 0;
        }
        while (_cursor < _slots.Count)
        {
            var s = _slots[_cursor];
            if (!rhi.BufferBusy(_buffer(s)))
                return s;
            _cursor++;
        }
        if (_slots.Count < MaxSlots)
        {
            var s = _create();
            _slots.Add(s);
            return s;
        }
        _cursor = _slots.Count - 1;
        return _slots[_cursor];
    }
}
