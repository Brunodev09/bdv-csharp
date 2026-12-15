using System.Diagnostics;
using System.Text.Json.Nodes;

namespace BdvLive;

/// <summary>~/.bdv-live/&lt;port&gt;.json — one file per running host, so the shot CLI finds the host serving a
/// target (several agents → several hosts on different ports).</summary>
static class Registry
{
    public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".bdv-live");

    public static void Write(int port, string target, string kind, bool offscreen)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var j = new JsonObject
            {
                ["pid"] = Environment.ProcessId, ["port"] = port, ["target"] = target, ["kind"] = kind,
                ["offscreen"] = offscreen, ["started"] = DateTime.UtcNow.ToString("o"),
            };
            File.WriteAllText(Path.Combine(Dir, $"{port}.json"), j.ToJsonString());
        }
        catch { /* best effort */ }
    }

    public static void Remove(int port)
    {
        try
        {
            var f = Path.Combine(Dir, $"{port}.json");
            if (File.Exists(f) && JsonNode.Parse(File.ReadAllText(f))?["pid"]?.GetValue<int>() == Environment.ProcessId) File.Delete(f);
        }
        catch { }
    }

    public sealed record Entry(int Pid, int Port, string Target, string Kind);

    public static List<Entry> Live()
    {
        var list = new List<Entry>();
        if (!Directory.Exists(Dir)) return list;
        foreach (var f in Directory.GetFiles(Dir, "*.json"))
        {
            try
            {
                var j = JsonNode.Parse(File.ReadAllText(f))!;
                var e = new Entry(j["pid"]!.GetValue<int>(), j["port"]!.GetValue<int>(), j["target"]!.GetValue<string>(), j["kind"]!.GetValue<string>());
                if (Alive(e.Pid)) list.Add(e);
                else File.Delete(f);
            }
            catch { }
        }
        return list;
    }

    private static bool Alive(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return !p.HasExited; }
        catch { return false; }
    }
}
