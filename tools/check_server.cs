#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Dedicated server gate (docs/SERVER.md): BdvEngine.Server — a game run with no window and no GPU, its log in the console.
//
//   dotnet run tools/check_server.cs                    (from the repo root; ~15 s; UDP on 127.0.0.1)
//
// Runs a small chat game as a dedicated server on its own thread (DedicatedServer.Run), and real UDP clients against it:
//   * the settings: server.json written with the defaults on the first run; the command line over it
//   * the session: StartServer — the clients see a dedicated host (Dedicated, HostPlayer.IsServer), no PlayerJoined for it; the
//     server counts only people (PeopleCount, MaxPlayers: a client too many is refused ServerFull)
//   * messages both ways (a client's line → the server → everyone)
//   * the tick loop: its rate, the engine clock advanced (Time.Total), awaits come back to the server's thread
//   * the console: status / players / kick / save / a game command / an unknown one; autosave on its clock; stop → saved, Stop,
//     exit code 0
//   * the log: every line timestamped, copied to the log file
using System.Diagnostics;
using System.Net;
using BdvEngine;
using BdvEngine.Net;
using BdvEngine.Server;

int fails = 0; var results = new List<string>();
void Check(bool ok, string what) { results.Add((ok ? "ok   " : "FAIL ") + what); if (!ok) fails++; }

const ushort CHAT = 16, SAID = 17;
NetMessageRegistry Registry() { var r = new NetMessageRegistry().RegisterRaw(CHAT, "chat").RegisterRaw(SAID, "said"); NetReplication.RegisterMessages(r); return r; }
int port = 27150 + Random.Shared.Next(0, 400);
string data = Path.Combine(Path.GetTempPath(), "bdv_server_gate_" + Environment.ProcessId);
Directory.CreateDirectory(data);

// ── the settings ──
var cfg = ServerConfig.Load(new[] { "--data", data, "--port", port.ToString(), "--max-players", "2", "--autosave", "0.02", "--name", "Gate server", "--world", "w1" }, "Chat");
Check(File.Exists(Path.Combine(data, "server.json")), "config: server.json written with the defaults on the first run");
Check(cfg.Port == port && cfg.MaxPlayers == 2 && cfg.Name == "Gate server" && cfg.Get("world") == "w1", $"config: the command line over the file ({cfg})");

var game = new ChatGame(Registry);
int code = -1; ServerContext? ctx = null; int serverThread = 0;
var server = new Thread(() => { serverThread = Environment.CurrentManagedThreadId; code = DedicatedServer.Run(game, cfg, readConsole: false, started: c => ctx = c); }) { Name = "gate server" };
server.Start();
var sw = Stopwatch.StartNew();
while (ctx == null && sw.Elapsed.TotalSeconds < 10) Thread.Sleep(10);
Check(ctx?.Session is { Dedicated: true }, "server: up, its session dedicated");

// ── clients ──
NetSession Client(string name)
{
    var s = new NetSession(new UdpTransport(new IPEndPoint(IPAddress.Loopback, 0)), Registry(), new NetConfig { GameId = "chat", GameVersion = "1", MaxPlayers = 2 });
    s.Connect(NetAddress.Parse($"127.0.0.1:{port}"), name);
    return s;
}
var heard = new List<string>(); var joinedSeen = new List<string>();
var a = Client("Ann"); var b = Client("Bert");
var ra = new NetReplication(a) { SpawnRoot = new World().Scene.Root };
ra.RegisterKind("lamp", (in NetSpawnInfo i) => ChatGame.Lamp(), alwaysRelevant: true);
SimObject? seenLamp = null; ra.Spawned += id => { if (id.Kind == "lamp") seenLamp = id.Owner; };
foreach (var c in new[] { a, b })
{
    c.OnRaw(SAID, (NetPlayer from, ref NetReader r) => { lock (heard) heard.Add(r.ReadString() ?? ""); });
    c.PlayerJoined += p => { lock (joinedSeen) joinedSeen.Add(p.Name); };
}
bool Pump(Func<bool> until, double secs)
{
    var t = Stopwatch.StartNew();
    while (t.Elapsed.TotalSeconds < secs) { a.Update(); b.Update(); ra.Update(); a.Flush(); b.Flush(); if (until()) return true; Thread.Sleep(5); }
    return false;
}
bool both = Pump(() => a.IsConnected && b.IsConnected && ctx!.Session!.PeopleCount == 2, 10);
Check(both, $"clients: both joined ({ctx?.Session?.PeopleCount} people on the server)");
Check(a.Dedicated && a.HostPlayer is { IsServer: true } && a.People.Count() == 2 && a.Players.Count == 3, $"clients: the host is a dedicated server (Dedicated {a.Dedicated}, host is server {a.HostPlayer?.IsServer}, people {a.People.Count()}, players {a.Players.Count})");
Pump(() => false, 0.3);
lock (joinedSeen) Check(!joinedSeen.Contains("Gate server"), $"clients: no PlayerJoined for the server itself (seen: {string.Join(", ", joinedSeen)})");

// the server's replication runs on its tick (its session attached to the engine): the lamp comes, and moves
bool lampCame = Pump(() => seenLamp != null, 5);
var lp0 = seenLamp?.Transform.Position ?? default; Pump(() => false, 1.0); var lp1 = seenLamp?.Transform.Position ?? default;
Check(lampCame && System.Numerics.Vector3.Distance(lp0, lp1) > 3 && Math.Abs(new System.Numerics.Vector2(lp1.X, lp1.Z).Length() - 10) < 1.5,
    $"replication: the server's lamp came to the client and goes round its circle ({lp0} → {lp1})");

// one too many
var c3 = Client("Cid");
var t3 = Stopwatch.StartNew(); while (c3.State != NetSessionState.Disconnected && t3.Elapsed.TotalSeconds < 6) { c3.Update(); c3.Flush(); a.Update(); b.Update(); Thread.Sleep(5); }
Check(c3.DisconnectReason == NetDisconnectReason.ServerFull, $"capacity: a third client refused ({c3.DisconnectReason}) — MaxPlayers counts people, not the server");
c3.Dispose();

// ── messages ──
var w = NetWriter.Rent(64); w.WriteString("hello"); a.SendRawToHost(CHAT, w.WrittenSpan); w.Dispose();
bool echoed = Pump(() => { lock (heard) return heard.Count(h => h == "Ann: hello") >= 2; }, 5);
Check(echoed, "messages: a client's line reached the server and every client");

// ── the loop ──
long ticks0 = ctx!.Ticks; double time0 = Time.Total; Pump(() => false, 2.0); long ticks1 = ctx.Ticks; double time1 = Time.Total;
double rate = (ticks1 - ticks0) / 2.0;
Check(rate > cfg.TickRate * 0.8 && rate < cfg.TickRate * 1.2, $"loop: {rate:F1} ticks a second at {cfg.TickRate}/s ({ctx.LateTicks} late, {ctx.TickMs:F3} ms a tick)");
Check(time1 - time0 > 1.5, $"loop: the engine clock advanced ({time1 - time0:F2} s in 2 s)");
Check(game.AwaitThread == serverThread && serverThread != 0, $"loop: an await in the game came back to the server's thread ({game.AwaitThread} / {serverThread})");
Check(game.Saves.Contains("autosave"), $"autosave: on its clock ({string.Join(", ", game.Saves)})");

// ── the console ──
string? Run(string line) { string? o = null; var done = new ManualResetEventSlim(); game.Then = () => { o = ctx.Commands.Execute(line); done.Set(); }; done.Wait(5000); Pump(() => false, 0.1); return o; }
var st = Run("status") ?? "";
Check(st.Contains("2/2 players") && st.Contains("chat lines"), $"console: status ({st.Replace("\n", " | ")})");
var pl = Run("players") ?? "";
Check(pl.Contains("Ann") && pl.Contains("Bert") && !pl.Contains("Gate server"), $"console: players lists the people ({pl.Replace("\n", " | ")})");
Run("say \"the bell rings\"");
bool said = Pump(() => { lock (heard) return heard.Count(h => h == "[server] the bell rings") >= 2; }, 5);
Check(said, "console: a game's own command (say) reached the clients");
Check(Run("nonsense") == null, "console: an unknown command answers so and does nothing");
var sv = Run("save") ?? "";
Check(sv.StartsWith("saved") && File.Exists(Path.Combine(data, "world.txt")), $"console: save wrote the world ({sv})");
Run("kick Bert being rude");
bool kicked = Pump(() => b.State == NetSessionState.Disconnected, 5);
Check(kicked && b.DisconnectReason == NetDisconnectReason.Kicked && b.DisconnectMessage == "being rude", $"console: kick ({b.DisconnectReason}: {b.DisconnectMessage})");
Pump(() => ctx.Session!.PeopleCount == 1, 3);

// ── stop ──
ctx.Commands.Enqueue("stop");
var stopT = Stopwatch.StartNew(); while (server.IsAlive && stopT.Elapsed.TotalSeconds < 10) { a.Update(); a.Flush(); Thread.Sleep(5); }
Check(!server.IsAlive && code == 0, $"stop: the server ended (exit code {code})");
Check(game.Saves.LastOrDefault() == "shutdown" && game.Stopped, $"stop: saved first, then stopped ({string.Join(", ", game.Saves)})");
a.Update(); Check(a.State == NetSessionState.Disconnected || Pump(() => a.State == NetSessionState.Disconnected, 3), $"stop: the clients were told ({a.DisconnectReason})");

// ── the log ──
var logPath = Path.Combine(data, "server.log");
var log = File.Exists(logPath) ? File.ReadAllLines(logPath) : Array.Empty<string>();
Check(log.Length > 5 && log.All(l => System.Text.RegularExpressions.Regex.IsMatch(l, @"^\[\d\d:\d\d:\d\d\] ")), $"log: every line timestamped in the file ({log.Length} lines)");
Check(log.Any(l => l.Contains("Ann joined")) && log.Any(l => l.Contains("> status")) && log.Any(l => l.Contains("the chat game ticks")), "log: joins, commands and the game's own lines are in it");

a.Dispose(); b.Dispose();
try { Directory.Delete(data, true); } catch { }
foreach (var r in results) Console.WriteLine(r);
Console.WriteLine($"server gate: {(fails == 0 ? "PASS" : "FAIL")} {results.Count - fails}/{results.Count}");
return fails == 0 ? 0 : 1;

/// <summary>A chat room as a dedicated server: lines from a client go to everyone; the world is the count of lines.</summary>
sealed class ChatGame : IServerGame
{
    private readonly Func<NetMessageRegistry> _reg;
    private ServerContext _ctx = null!;
    private int _lines;
    public ChatGame(Func<NetMessageRegistry> reg) { _reg = reg; }
    public readonly List<string> Saves = new();
    public bool Stopped;
    public int AwaitThread;
    /// <summary>Run on the server thread at the next tick (the gate's console calls).</summary>
    public Action? Then;
    public string Name => "Chat";
    public void Start(ServerContext ctx)
    {
        _ctx = ctx;
        var s = new NetSession(new UdpTransport(new IPEndPoint(IPAddress.Loopback, ctx.Config.Port)), _reg(), new NetConfig { GameId = "chat", GameVersion = "1", MaxPlayers = ctx.Config.MaxPlayers, SessionName = ctx.Config.Name });
        s.OnRaw(16, (NetPlayer from, ref NetReader r) => { _lines++; Say($"{from.Name}: {r.ReadString()}"); });
        ctx.Session = s;
        s.StartServer(ctx.Config.Name);
        // (on the engine's frame, as a game with a window runs it — the server's tick raises it) + a replicated lamp
        R = new NetReplication(s) { SpawnRoot = new World().Scene.Root, TickRate = 20 };
        R.RegisterKind("lamp", (in NetSpawnInfo i) => Lamp(), alwaysRelevant: true);
        R.AttachToEngine();
        _lamp = Lamp(); R.Spawn(_lamp, "lamp");
        ctx.Commands.Register("say", "say <text>", "tell every player", a => { Say("[server] " + string.Join(' ', a)); return null; });
        Console.WriteLine("the chat game ticks");
        _ = AwaitSomething();
    }
    private async Task AwaitSomething() { await Task.Delay(50); AwaitThread = Environment.CurrentManagedThreadId; }
    private void Say(string text) { var w = NetWriter.Rent(128); w.WriteString(text); _ctx.Session!.SendRawToAll(17, w.WrittenSpan); w.Dispose(); }
    public NetReplication R = null!;
    private SimObject _lamp = null!; private double _t;
    public static SimObject Lamp() { var o = new SimObject(0, "lamp"); o.AddComponent(new NetTransformState(range: 100)); return o; }
    public void Tick(double dt)
    {
        var t = Then; if (t != null) { Then = null; t(); }
        _t += dt; _lamp.Transform.Position = new System.Numerics.Vector3((float)(Math.Cos(_t) * 10), 1, (float)(Math.Sin(_t) * 10));   // (round a 10 m circle)
    }
    public void Save(string why) { Saves.Add(why); File.WriteAllText(_ctx.Config.Path("world.txt"), $"{_lines} lines"); }
    public void Stop() => Stopped = true;
    public string Status() => $"{_lines} chat lines";
}
