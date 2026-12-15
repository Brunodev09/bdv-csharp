// Standalone runner: `dotnet run --project tools/ThreeGate [filter]` prints ok/FAIL per in-process check.
public static class Runner
{
    public static int Main(string[] args)
    {
        var r = KitTests.Run(args.Length > 0 ? args[0] : null);
        foreach (var (n, ok, err) in r) Console.WriteLine((ok ? "ok   " : "FAIL ") + n + (ok ? "" : ": " + err));
        int fail = r.Count(x => !x.ok);
        Console.WriteLine(fail == 0 ? $"THREEGATE PASS ({r.Count})" : $"THREEGATE FAIL ({fail}/{r.Count})");
        return fail == 0 ? 0 : 1;
    }
}
