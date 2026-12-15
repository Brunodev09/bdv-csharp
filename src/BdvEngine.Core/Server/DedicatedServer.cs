using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using BdvEngine.Net;

namespace BdvEngine.Server;

/// <summary>
/// A game that runs as a dedicated server (docs/SERVER.md): its world simulated and shared with the clients, nothing drawn —
/// no window, no GPU, no sound. The clients draw what it tells them.
/// </summary>
public interface IServerGame
{
    /// <summary>The game's name (the banner).</summary>
    string Name
    {
        get;
    }
    /// <summary>Build the world, load (or begin) the save, open the session (<see cref="ServerContext.Session"/>) and register the
    /// game's console commands. Throwing ends the server.</summary>
    void Start(ServerContext ctx);
    /// <summary>One simulation tick (<paramref name="dt"/> seconds; the session's messages were just received).</summary>
    void Tick(double dt);
    /// <summary>Write the world (<paramref name="why"/>: "autosave", "command", "shutdown").</summary>
    void Save(string why);
    /// <summary>The server is going down (after the last save): close what the game opened.</summary>
    void Stop();
    /// <summary>One line for <c>status</c>.</summary>
    string Status();
}

/// <summary>What the server gives the game (and the game the server).</summary>
public sealed class ServerContext
{
    internal ServerContext(ServerConfig config, ServerCommands commands)
    {
        Config = config;
        Commands = commands;
    }
    public ServerConfig Config
    {
        get;
    }
    public ServerCommands Commands
    {
        get;
    }
    /// <summary>The game's session (it registers its messages, then <see cref="NetSession.StartServer"/>): the server receives and
    /// sends it each tick, kicks, lists the players.</summary>
    public NetSession? Session
    {
        get; set;
    }
    public bool Stopping
    {
        get; private set;
    }
    public string? StopReason
    {
        get; private set;
    }
    /// <summary>Ask the server to stop after this tick (it saves first).</summary>
    public void RequestStop(string why)
    {
        if (Stopping)
            return;
        Stopping = true;
        StopReason = why;
    }
    public double Uptime
    {
        get; internal set;
    }
    public long Ticks
    {
        get; internal set;
    }
    /// <summary>The game's tick, ms: the average and the worst of the last second.</summary>
    public double TickMs
    {
        get; internal set;
    }
    public double TickMsMax
    {
        get; internal set;
    }
    /// <summary>Ticks that ran late (behind the tick rate by more than a tick).</summary>
    public long LateTicks
    {
        get; internal set;
    }
    public DateTime? LastSave
    {
        get; internal set;
    }
}

/// <summary>
/// The dedicated server runtime (docs/SERVER.md):
/// <code>
/// static int Main(string[] args) => DedicatedServer.Run(new MyServerGame(), ServerConfig.Load(args, "My server"));
/// </code>
/// It takes the console over (<see cref="ServerLog"/>: every line timestamped, copied to the log file), reads commands typed in
/// it (<see cref="ServerCommands"/>), runs the game at <see cref="ServerConfig.TickRate"/> on its main thread — the session's
/// messages in before each tick, out after it; <c>await</c>s come back to this thread — saves every
/// <see cref="ServerConfig.AutosaveMinutes"/>, and on <c>stop</c> / Ctrl-C saves and closes. No window, no GPU: the engine's
/// clock (<see cref="Time"/>) is advanced here.
/// </summary>
public static class DedicatedServer
{
    /// <summary>Run <paramref name="game"/> until it stops → the process exit code (0: a clean stop; 1: the game failed).
    /// <paramref name="readConsole"/> false: no console input thread (tests feed <see cref="ServerCommands.Enqueue"/>).</summary>
    public static int Run(IServerGame game, ServerConfig config, bool readConsole = true, Action<ServerContext>? started = null)
    {
        EngineMode.IsDedicatedServer = true;   // (from here a mesh, a material or a texture is refused: Engine.NoDrawing)
        ServerLog.Install(string.IsNullOrEmpty(config.LogFile) ? null : config.Path(config.LogFile));
        var commands = new ServerCommands();
        var ctx = new ServerContext(config, commands);
        var sync = new ServerSyncContext();
        var prevSync = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(sync);
        using var stopInput = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) => { e.Cancel = true; ctx.RequestStop("Ctrl-C"); };
        Console.CancelKeyPress += onCancel;
        int code = 0;
        try
        {
            Console.WriteLine($"[server] {game.Name} — dedicated server · {config}");
            Console.WriteLine($"[server] log: {ServerLog.FilePath ?? "(console only)"} · type 'help' for the commands");
            Builtins(game, ctx);
            var sw = Stopwatch.StartNew();
            try
            {
                game.Start(ctx);
            }
            catch (Exception e) { ServerLog.Error("[server] the game failed to start", e); return 1; }
            Console.WriteLine($"[server] up in {sw.Elapsed.TotalSeconds:F1} s{(ctx.Session != null ? $" · {ctx.Session.Transport.Name} {ctx.Session.Transport.LocalAddress}" : " · no session")}");
            if (ctx.Session != null)
            {
                ctx.Session.PlayerJoined += p => Console.WriteLine($"[server] {p.Name} joined (#{p.Id}, {p.Connection?.Address}) · {ctx.Session.PeopleCount}/{config.MaxPlayers}");
                ctx.Session.PlayerLeft += (p, r) => Console.WriteLine($"[server] {p.Name} left ({r}) · {ctx.Session.PeopleCount}/{config.MaxPlayers}");
                ctx.Session.JoinRejected += (a, r) => Console.WriteLine($"[server] a join from {a} refused: {r}");
                ctx.Session.HandlerError += (what, e) => ServerLog.Error($"[server] the game's {what} threw", e);
                if (config.Lan && ctx.Session.Transport.LocalAddress.IsIP)
                {
                    try
                    {
                        ctx.Session.AdvertiseOnLan();
                    }
                    catch (Exception e) { ServerLog.Warn($"[server] LAN discovery: {e.Message}"); }
                }
            }
            started?.Invoke(ctx);
            if (readConsole)
                commands.ReadConsole(stopInput.Token);
            Loop(game, ctx, sync);
            Console.WriteLine($"[server] stopping ({ctx.StopReason})");
            try
            {
                game.Save("shutdown");
                ctx.LastSave = DateTime.Now;
            }
            catch (Exception e) { ServerLog.Error("[server] the last save failed", e); code = 1; }
            try
            {
                game.Stop();
            }
            catch (Exception e) { ServerLog.Error("[server] stop", e); }
            try
            {
                ctx.Session?.Dispose();
            }
            catch { }
            Console.WriteLine($"[server] stopped after {TimeSpan.FromSeconds(ctx.Uptime):hh\\:mm\\:ss} ({ctx.Ticks} ticks, {ctx.LateTicks} late)");
        }
        finally
        {
            stopInput.Cancel();
            Console.CancelKeyPress -= onCancel;
            SynchronizationContext.SetSynchronizationContext(prevSync);
            ServerLog.Uninstall();
        }
        return code;
    }

    private static void Loop(IServerGame game, ServerContext ctx, ServerSyncContext sync)
    {
        var cfg = ctx.Config;
        static double clock() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        double step = 1.0 / cfg.TickRate;
        double t0 = clock(), last = t0, next = t0 + step, statT = t0, autosaveAt = t0 + cfg.AutosaveMinutes * 60;
        double sumMs = 0, maxMs = 0;
        int n = 0;
        while (!ctx.Stopping)
        {
            double now = clock();
            double dt = Math.Min(0.25, now - last);
            last = now;
            sync.Drain();
            ctx.Commands.Drain();
            if (ctx.Stopping)
                break;
            Time.Advance(dt);
            long b = Stopwatch.GetTimestamp();
            // (the tick is the engine's frame: what is attached to it — a session, a replication — runs as in a game with a window;
            //  a session not attached is received and sent here)
            bool own = ctx.Session is { AttachedToEngine: false };
            // (each part guarded: a server keeps running through one bad frame — the error is logged with its stack)
            try
            {
                EngineFrame.RaiseBegin();
            }
            catch (Exception e) { ServerLog.Error("[server] frame begin", e); }
            if (own)
                try
                {
                    ctx.Session!.Update();
                }
                catch (Exception e) { ServerLog.Error("[server] session", e); }
            try
            {
                game.Tick(dt);
            }
            catch (Exception e) { ServerLog.Error("[server] tick", e); }
            try
            {
                EngineFrame.RaiseEnd();
            }
            catch (Exception e) { ServerLog.Error("[server] frame end", e); }
            if (own)
                try
                {
                    ctx.Session!.Flush();
                }
                catch (Exception e) { ServerLog.Error("[server] session flush", e); }
            double ms = (Stopwatch.GetTimestamp() - b) * 1000.0 / Stopwatch.Frequency;
            sumMs += ms;
            if (ms > maxMs)
                maxMs = ms;
            n++;
            ctx.Ticks++;
            ctx.Uptime = now - t0;
            if (now - statT >= 1)
            {
                ctx.TickMs = sumMs / Math.Max(1, n);
                ctx.TickMsMax = maxMs;
                sumMs = 0;
                maxMs = 0;
                n = 0;
                statT = now;
            }
            if (cfg.AutosaveMinutes > 0 && now >= autosaveAt)
            {
                autosaveAt = now + cfg.AutosaveMinutes * 60;
                try
                {
                    var s = Stopwatch.StartNew();
                    game.Save("autosave");
                    ctx.LastSave = DateTime.Now;
                    Console.WriteLine($"[server] autosaved in {s.ElapsedMilliseconds} ms");
                }
                catch (Exception e) { ServerLog.Error("[server] autosave", e); }
            }
            // the next tick: on the beat (behind by more than a tick: a late tick counted, the beat starts again from now)
            next += step;
            double wait = next - clock();
            if (wait < -step)
            {
                ctx.LateTicks++;
                next = clock() + step;
                wait = step;
            }
            if (wait > 0.002)
                Thread.Sleep((int)((wait - 0.001) * 1000));
            while (clock() < next)
                Thread.SpinWait(64);
        }
    }

    private static void Builtins(IServerGame game, ServerContext ctx)
    {
        var c = ctx.Commands;
        var cfg = ctx.Config;
        c.Register("help", "help", "these commands", _ => c.Help());
        c.Register("status", "status", "the server, the players, the game", _ =>
            $"{game.Name} '{cfg.Name}' · up {TimeSpan.FromSeconds(ctx.Uptime):hh\\:mm\\:ss} · {ctx.Ticks} ticks at {cfg.TickRate}/s, {ctx.TickMs:F2} ms a tick (worst {ctx.TickMsMax:F1}), {ctx.LateTicks} late"
            + $"\n{(ctx.Session != null ? $"{ctx.Session.PeopleCount}/{cfg.MaxPlayers} players · {ctx.Session.Transport.Name} {ctx.Session.Transport.LocalAddress}" : "no session")} · last save {(ctx.LastSave is { } ls ? ls.ToString("HH:mm:ss", CultureInfo.InvariantCulture) : "never")}"
            + $"\n{game.Status()}");
        c.Register("players", "players", "who is in", _ =>
            ctx.Session == null ? "no session" : ctx.Session.PeopleCount == 0 ? "nobody" :
            string.Join("\n", ctx.Session.People.Select(p => $"#{p.Id} {p.Name} · {p.Connection?.Address} · ping {(p.Connection != null ? p.Connection.Link.RttSeconds * 1000 : 0):F0} ms")));
        c.Register("kick", "kick <name|#id> [reason]", "send a player away", a =>
        {
            if (ctx.Session == null || a.Length == 0)
                return "kick <name|#id> [reason]";
            var p = ctx.Session.People.FirstOrDefault(q => a[0] == "#" + q.Id || string.Equals(q.Name, a[0], StringComparison.OrdinalIgnoreCase));
            if (p == null)
                return $"no player '{a[0]}'";
            ctx.Session.Kick(p, a.Length > 1 ? string.Join(' ', a.Skip(1)) : "kicked by the server");
            return $"{p.Name} kicked";
        });
        c.Register("save", "save", "write the world now", _ => { var s = Stopwatch.StartNew(); game.Save("command"); ctx.LastSave = DateTime.Now; return $"saved in {s.ElapsedMilliseconds} ms"; });
        c.Register("stop", "stop", "save and shut down", _ => { ctx.RequestStop("stop"); return "stopping…"; });
        c.Alias("quit", "stop");
        c.Alias("exit", "stop");
        c.Register("tick", "tick", "the simulation's timing", _ => $"{cfg.TickRate}/s · {ctx.TickMs:F2} ms a tick, worst {ctx.TickMsMax:F1} ms in the last second · {ctx.LateTicks} late of {ctx.Ticks}");
        c.Register("config", "config", "the server's settings", _ => cfg + (cfg.Extra.Count > 0 ? "\n" + string.Join(" · ", cfg.Extra.Select(kv => $"{kv.Key} {kv.Value}")) : ""));
    }

    /// <summary>The server's main thread as a synchronization context: posts queue, the loop runs them each tick.</summary>
    private sealed class ServerSyncContext : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback, object?)> _q = new();
        public override void Post(SendOrPostCallback d, object? state) => _q.Enqueue((d, state));
        public override void Send(SendOrPostCallback d, object? state) => d(state);
        public void Drain()
        {
            int n = _q.Count;   // (what was posted until now: a post made while draining waits for the next tick)
            while (n-- > 0 && _q.TryDequeue(out var w))
            {
                try
                {
                    w.Item1(w.Item2);
                }
                catch (Exception e) { ServerLog.Error("[server] posted work", e); }
            }
        }
    }
}
