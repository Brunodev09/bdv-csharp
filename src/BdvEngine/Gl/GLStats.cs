namespace BdvEngine;

public static class GLStats
{
    public static int DrawCalls
    {
        get; private set;
    }
    public static int VerticesDrawn
    {
        get; private set;
    }
    public static int ChunksRendered
    {
        get; private set;
    }

    public static void IncDrawCalls(int verts = 0, int instances = -1)
    {
        DrawCalls++;
        VerticesDrawn += verts;
        if (RenderStats.Enabled)
            RenderStats.Draw(instances);
    }

    public static void IncChunks() => ChunksRendered++;

    /// <summary>[malleus-fonts] Frames rendered (one <see cref="Reset"/> per frame): per-frame budgets key on it.</summary>
    public static long Frames
    {
        get; private set;
    }

    public static void Reset()
    {
        Frames++;   // [malleus-fonts]
        DrawCalls = 0;
        VerticesDrawn = 0;
        ChunksRendered = 0;
    }
}
