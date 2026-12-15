# Dedicated servers (BdvEngine.Server)

A dedicated server runs a game's world with nobody playing on it: no window, no GPU, no sound. It simulates and decides; the
clients draw what it tells them. It is a console program: started, it opens a console window with its log (every line
timestamped, also written to a file) and reads commands typed there.

```csharp
static int Main(string[] args) => DedicatedServer.Run(new MyServerGame(), ServerConfig.Load(args, "My game server"));

sealed class MyServerGame : IServerGame
{
    public string Name => "My game";
    public void Start(ServerContext ctx)            // build the world, load the save, open the session, add commands
    {
        var s = new NetSession(new UdpTransport(new IPEndPoint(IPAddress.Any, ctx.Config.Port)), Messages(),
                               new NetConfig { GameId = "mygame", MaxPlayers = ctx.Config.MaxPlayers, SessionName = ctx.Config.Name });
        ctx.Session = s;
        s.StartServer(ctx.Config.Name);             // player 0 is the server itself, not a person
        ctx.Commands.Register("weather", "weather <kind>", "set the weather", a => …);
    }
    public void Tick(double dt) { … }               // one simulation step (the session's messages were just received)
    public void Save(string why) { … }              // "autosave" | "command" | "shutdown"
    public void Stop() { … }
    public string Status() => "…";                  // a line for `status`
}
```

**The runtime** (`DedicatedServer.Run`):
- runs `Tick` at `TickRate` on its main thread. The session's messages come in before each tick and go out after it;
- advances the engine's clock (`Time`);
- runs `await` continuations on its own thread;
- saves every `AutosaveMinutes`;
- on `stop` or Ctrl-C, saves, calls `Stop`, closes the session and returns exit code 0 (1 if the game failed to start or the last save failed).

**The engine's frame.** A server's tick is the engine's frame: the loop raises `Engine.FrameBegin` and `Engine.FrameEnd` around `Tick`, with no window behind them. A session or a `NetReplication` attached to the engine (`AttachToEngine`) runs exactly as in a game with a window. A session that isn't attached is received and sent by the loop.

**Settings** (`ServerConfig`): the data folder holds `server.json`, written with the defaults on the first run, plus the log and the saves. The command line goes over the file:
- `--data DIR`, `--config FILE`;
- `--name`, `--port` (27050), `--max-players`, `--password`;
- `--tick-rate` (30), `--autosave MIN` (5; 0 turns it off), `--no-lan`, `--log FILE`.

Any other `--key value` belongs to the game (`config.Get("key")`).

**The session:** `NetSession.StartServer(name)` hosts with no one playing locally.
- **Player 0** is the server's own identity (`NetPlayer.IsServer`). Every client still sends to it (`SendToHost`), but it is never in `PlayerJoined`. Games give it no avatar.
- **Counting:** `People` and `PeopleCount` leave it out, `MaxPlayers` counts clients only, and the LAN list shows the people.
- **On the client:** `session.Dedicated` says the host is a server, from the Welcome. The engine wire version is 2.

**Console commands:**
- `help`, `status`, `players`;
- `kick <name|#id> [reason]`;
- `save`, `stop` (also `quit` and `exit`);
- `tick` (the timing), `config`.

A game adds its own with `ctx.Commands.Register(name, usage, help, args => "printed line")`. Commands run on the server thread between ticks. Tests feed `ctx.Commands.Enqueue(line)`, or call `Execute` on the server thread.

**Gate:** `dotnet run tools/check_server.cs` runs a chat game as a server with real UDP clients. It checks the settings, the dedicated handshake, capacity, messages, the tick rate, the engine clock, awaits, autosave, every console command, a stop that saves first, and the timestamped log file.

## A game's server as its own program (the sim / view split)

`BdvEngine.Server` lives in `BdvEngine.Core`, which has no renderer, window, audio or UI. A game gets a dedicated server
that cannot draw anything by splitting itself the same way (MALLEUS, 2026-11-18):

```
BdvEngine.Core ← GameName.Sim      the world and its rules, saves, the network session and the host side of replication
               ← GameName.Server   Exe: DedicatedServer.Run(new MyServerGame(), cfg) — references the Sim only
BdvEngine      ← GameName          the game: views, input, the client side; references the Sim (and builds the Server beside it)
```

- The sim never reads "the player". It asks ports it declares and the game fills: a presenter for what one player sees and
  hears, a registry of the players' positions, a prompts port, one `IView` per module for what it draws. On the server they
  are empty and every call is a no-op.
- Objects the network replicates are made from a Core `World` the sim holds (the game passes its render world; the server
  makes its own and adds a plain group to its scene).
- The game can offer `--server` by starting the server program beside it with the same arguments (MALLEUS:
  `Malleus/Game/ServerForward.cs`), so no game code ever runs in the server process.

See `src/Examples/Malleus.Server/README.md` for the MALLEUS server and its console.
