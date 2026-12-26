using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BdvEngine.Server;

/// <summary>
/// A dedicated server's settings (docs/SERVER.md): <c>server.json</c> in the data folder (written with the defaults on the first
/// run, so there is a file to edit), then the command line over it.
/// <code>
/// --data DIR          the server's folder: server.json, saves, logs (default ./server-data)
/// --config FILE       another settings file
/// --name "…"          the name players see (LAN list, the welcome)
/// --port N            UDP port (default 27050)          --max-players N   clients (the server itself not counted)
/// --password PW       a password to join                --tick-rate N     simulation ticks per second (default 30)
/// --autosave MIN      minutes between saves (0: off)    --no-lan          do not answer LAN discovery
/// --log FILE          the log file in the data folder ("" none; default server.log)
/// </code>
/// Any other <c>--key value</c> (or <c>--flag</c>) is the game's: <see cref="Extra"/> (and the file's "extra" object).
/// </summary>
public sealed class ServerConfig
{
    public string Name = "BdvEngine server";
    public int Port = 27050;
    public int MaxPlayers = 8;
    public string? Password;
    public int TickRate = 30;
    public double AutosaveMinutes = 5;
    public bool Lan = true;
    public string DataDir = "server-data";
    public string LogFile = "server.log";
    /// <summary>The game's own settings (its keys, as typed: "save", "seed" …).</summary>
    public Dictionary<string, string> Extra = new(StringComparer.Ordinal);

    public string Path(string file) => System.IO.Path.IsPathRooted(file) ? file : System.IO.Path.Combine(DataDir, file);
    public string? Get(string key) => Extra.TryGetValue(key, out var v) ? v : null;
    public bool Has(string key) => Extra.ContainsKey(key);
    public double Num(string key, double dflt) => Get(key) is { } v && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : dflt;

    /// <summary>The settings for this run: the file (created with the defaults when missing), then <paramref name="args"/> over it.</summary>
    public static ServerConfig Load(string[] args, string? defaultName = null)
    {
        var cli = Parse(args);
        var c = new ServerConfig();
        if (defaultName != null)
            c.Name = defaultName;
        if (cli.TryGetValue("data", out var dd))
            c.DataDir = dd;
        Directory.CreateDirectory(c.DataDir);
        string file = cli.TryGetValue("config", out var cf) ? cf : c.Path("server.json");
        if (File.Exists(file))
            c.Read(file);
        else if (!cli.ContainsKey("config"))
            c.Write(file);
        foreach (var (k, v) in cli)
        {
            switch (k)
            {
                case "data" or "config":
                    break;
                case "name":
                    c.Name = v;
                    break;
                case "port":
                    c.Port = int.Parse(v, CultureInfo.InvariantCulture);
                    break;
                case "max-players":
                    c.MaxPlayers = int.Parse(v, CultureInfo.InvariantCulture);
                    break;
                case "password":
                    c.Password = v.Length > 0 ? v : null;
                    break;
                case "tick-rate":
                    c.TickRate = Math.Clamp(int.Parse(v, CultureInfo.InvariantCulture), 1, 240);
                    break;
                case "autosave":
                    c.AutosaveMinutes = double.Parse(v, CultureInfo.InvariantCulture);
                    break;
                case "no-lan":
                    c.Lan = false;
                    break;
                case "log":
                    c.LogFile = v;
                    break;
                default:
                    c.Extra[k] = v;
                    break;
            }
        }
        return c;
    }

    /// <summary><c>--key value</c> / <c>--flag</c> (value "true") pairs.</summary>
    public static Dictionary<string, string> Parse(string[] args)
    {
        var o = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal))
                continue;
            string k = args[i][2..];
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                o[k] = args[++i];
            else
                o[k] = "true";
        }
        return o;
    }

    private void Read(string file)
    {
        var n = JsonNode.Parse(File.ReadAllText(file)) as JsonObject ?? throw new InvalidDataException($"server: {file} is not a JSON object");
        string? S(string k) => n[k] is JsonValue v && v.TryGetValue(out string? s) ? s : null;
        double? D(string k) => n[k] is JsonValue v && v.TryGetValue(out double d) ? d : null;
        bool? B(string k) => n[k] is JsonValue v && v.TryGetValue(out bool b) ? b : null;
        Name = S("name") ?? Name;
        Port = (int)(D("port") ?? Port);
        MaxPlayers = (int)(D("maxPlayers") ?? MaxPlayers);
        Password = S("password") is { Length: > 0 } pw ? pw : Password;
        TickRate = Math.Clamp((int)(D("tickRate") ?? TickRate), 1, 240);
        AutosaveMinutes = D("autosaveMinutes") ?? AutosaveMinutes;
        Lan = B("lan") ?? Lan;
        LogFile = S("logFile") ?? LogFile;
        if (n["extra"] is JsonObject ex)
            foreach (var (k, v) in ex)
                if (v != null)
                    Extra[k] = v is JsonValue jv && jv.TryGetValue(out string? s) ? s! : v.ToJsonString();
    }

    private void Write(string file)
    {
        var n = new JsonObject
        {
            ["name"] = Name,
            ["port"] = Port,
            ["maxPlayers"] = MaxPlayers,
            ["password"] = Password ?? "",
            ["tickRate"] = TickRate,
            ["autosaveMinutes"] = AutosaveMinutes,
            ["lan"] = Lan,
            ["logFile"] = LogFile,
            ["extra"] = new JsonObject(),
        };
        try
        {
            // (only its owner may read it: the password is in it)
            using var writer = new StreamWriter(PrivateFile.Create(file));
            writer.Write(n.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    public override string ToString() => $"'{Name}' port {Port} · {MaxPlayers} players{(Password != null ? " · password" : "")} · {TickRate} ticks/s · autosave {(AutosaveMinutes > 0 ? AutosaveMinutes + " min" : "off")} · LAN {(Lan ? "on" : "off")} · data {System.IO.Path.GetFullPath(DataDir)}";
}
