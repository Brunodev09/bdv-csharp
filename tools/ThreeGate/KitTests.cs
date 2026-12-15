// Registry of the in-process parity checks (each test registers itself from a [ModuleInitializer]).
public static class KitTests
{
    public static readonly List<(string name, Action run)> All = new();
    /// <summary>Run every test (optionally filtered); returns (name, ok, error) per test.</summary>
    public static List<(string name, bool ok, string error)> Run(string? filter = null)
    {
        var r = new List<(string, bool, string)>();
        foreach (var (name, run) in All)
        {
            if (filter != null && !name.Contains(filter)) continue;
            try { run(); r.Add((name, true, "")); }
            catch (Exception e) { r.Add((name, false, Environment.GetEnvironmentVariable("THREEGATE_STACK") != null ? e.ToString() : e.Message)); }
        }
        return r;
    }
}
