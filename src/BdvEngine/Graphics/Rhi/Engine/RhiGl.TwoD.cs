namespace BdvEngine.Rhi;

// [webgpu] Phase B wave 2, package 6 (the 2D lane and the game UI): what the immediate 2D / UI renderers need from RhiGl.
public sealed partial class RhiGl
{
    /// <summary>True when the open encoder already reads buffer <paramref name="name"/>: a <c>glBufferData</c> on it now would
    /// be orphaned into the per-submission ring (a CPU copy kept for promotion and a second upload after the submit). The 2D
    /// lane's streaming renderers (<see cref="StreamSlots{T}"/>) take another buffer of their pool instead.</summary>
    public bool BufferBusy(uint name) => _enc != null && Buf(name) is { } b && b.UsedSerial == Serial;
}
