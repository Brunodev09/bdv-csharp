// [net] Engine frame hooks: code that must run once per engine frame around the game's tick(s), whatever the game does —
// networking (NetSession.AttachToEngine: receive before the tick, send after it), and any other per-frame service.
namespace BdvEngine;

public sealed partial class Engine
{
    /// <summary>[net] Raised at the start of every engine update, on the main thread, before the game's tick(s) — also while
    /// the game is paused (<see cref="Time.Paused"/>) or the editor holds it. Handlers must not throw.</summary>
    public static event Action? FrameBegin { add => EngineFrame.Begin += value; remove => EngineFrame.Begin -= value; }   // (BdvEngine.Core: EngineFrame)

    /// <summary>[net] Raised at the end of every engine update, after the game's tick(s) and before the frame renders.</summary>
    public static event Action? FrameEnd { add => EngineFrame.End += value; remove => EngineFrame.End -= value; }

    private static void RaiseFrameBegin() => EngineFrame.RaiseBegin();
    private static void RaiseFrameEnd() => EngineFrame.RaiseEnd();
    /// <summary>2026-11-17 (BdvEngine.Server): a dedicated server's tick is the engine's frame for what runs on the engine's frame
    /// (a session or a replication attached to the engine) — the server loop raises them, with no window behind it.</summary>
    internal static void ServerFrameBegin() => RaiseFrameBegin();
    internal static void ServerFrameEnd() => RaiseFrameEnd();

    /// <summary>2026-11-17 (BdvEngine.Server): this program is a dedicated server — nothing is drawn in it (set by
    /// <see cref="Server.DedicatedServer.Run"/>).</summary>
    public static bool IsDedicatedServer => EngineMode.IsDedicatedServer;   // (BdvEngine.Core: DedicatedServer.Run sets it)
    /// <summary>Something that exists only to be drawn — a mesh, a material, a texture — is being made. On a dedicated server that
    /// is a bug in the game's server part (that code must not run there): refused, with the stack, so it is found the first time
    /// it happens instead of costing memory, time or a puzzling failure further on.</summary>
    internal static void NoDrawing(string what)
    {
        if (IsDedicatedServer)
            throw new InvalidOperationException($"{what} made on a dedicated server — nothing is drawn there: the code that made it must not run on a server");
    }
}
