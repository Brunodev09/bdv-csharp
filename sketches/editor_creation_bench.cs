#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Creation-site tracking cost (the editor's "where did this come from?").
//
//   BDV_EDITOR_TRACK=0 dotnet run -c Release sketches/editor_creation_bench.cs -- --exit-after 2
//   BDV_EDITOR_TRACK=1 dotnet run -c Release sketches/editor_creation_bench.cs -- --exit-after 2
//
// Builds 20 000 nodes from a few distinct call sites at a realistic stack depth (≈25 frames, like a game's
// view sync inside the engine loop) and prints µs per node. Compare the two runs.
using BdvEngine;
using BdvEngine.Editor;
using System.Diagnostics;

Sketch.Run(
    setup: w =>
    {
        const int N = 20_000;
        // warm-up (JIT)
        Factory.Build(w, 200, 0);
        var sw = Stopwatch.StartNew();
        Factory.Build(w, N, 18);
        double ms = sw.Elapsed.TotalMilliseconds;
        var sw2 = Stopwatch.StartNew();
        Factory.Walks(5000, 18);
        Console.WriteLine($"BENCH raw new StackTrace(false) at the same depth: {sw2.Elapsed.TotalMilliseconds * 1000 / 5000:0.00} us");
        Console.WriteLine($"BENCH tracking={(CreationSites.Enabled ? "on" : "off")} nodes={N} total={ms:0.0} ms per-node={ms * 1000 / N:0.00} us " +
                          $"sites={CreationSites.Unique} captured={CreationSites.Captured} trackingMs={CreationSites.TotalMs:0.0}");
    },
    title: "creation bench");

static class Factory
{
    public static void Build(World w, int n, int depth)
    {
        if (depth > 0) { Build(w, n, depth - 1); return; }
        var root = new SimObject(w.NextId(), "bench_root");
        w.Scene.AddObject(root);
        for (int i = 0; i < n; i++)
        {
            switch (i % 4)
            {
                case 0: root.AddChild(Tree(w, i)); break;
                case 1: root.AddChild(Rock(w, i)); break;
                case 2: root.AddChild(Villager(w, i)); break;
                default: root.AddChild(new SimObject(w.NextId(), "plain")); break;
            }
        }
    }
    public static void Walks(int n, int depth)
    {
        if (depth > 0) { Walks(n, depth - 1); return; }
        int frames = 0;
        for (int i = 0; i < n; i++) frames += new StackTrace(1, false).FrameCount;
        Console.WriteLine($"BENCH stack depth {frames / n} frames");
    }
    static SimObject Tree(World w, int i) => new(w.NextId(), $"tree{i}");
    static SimObject Rock(World w, int i) => new(w.NextId(), $"rock{i}");
    static SimObject Villager(World w, int i) => Part(w, "villager");
    static SimObject Part(World w, string name) => new(w.NextId(), name);
}
