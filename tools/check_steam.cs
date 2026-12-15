#:project ../src/BdvEngine.Steam/BdvEngine.Steam.csproj
// Steam smoke (docs/native/net.md): needs the Steam client running and logged in (one user per machine).
//
//   dotnet run -c Release tools/check_steam.cs
//
// Checks: Steam starts for AppID 480 (Spacewar, development) · the local player's id and name · a friends-only lobby is
// created and entered, its data ("game") reads back, it lists its one member (us) · leaving · shutdown.
using BdvEngine.Steam;

int fails = 0;
void Check(bool ok, string what) { if (!ok) fails++; Console.WriteLine((ok ? "ok   " : "FAIL ") + what); }

bool up = SteamHost.Init(480);
Check(up, $"Steam starts (app 480){(up ? "" : " — " + SteamHost.Error)}");
if (up)
{
    Check(SteamHost.Me != 0 && SteamHost.Name != "", $"the player: {SteamHost.Name} ({SteamHost.Me})");
    using var lobby = new SteamLobby(); ulong got = 0; string? err = null; bool done = false;
    lobby.Entered += (id, e) => { got = id; err = e; done = true; };
    lobby.Create(4, "malleus/check", friendsOnly: true);
    var t0 = DateTime.UtcNow; while (!done && (DateTime.UtcNow - t0).TotalSeconds < 15) { SteamHost.Pump(); Thread.Sleep(20); }
    Check(got != 0, $"a lobby is created and entered ({(got != 0 ? got.ToString() : err ?? "timed out")})");
    if (got != 0)
    {
        for (int i = 0; i < 10; i++) { SteamHost.Pump(); Thread.Sleep(20); }
        Check(lobby.Get("game") == "malleus/check", $"its data reads back: game = '{lobby.Get("game")}'");
        Check(lobby.IsOwner && lobby.Members().Count == 1, $"we own it, its members: {lobby.Members().Count}");
        lobby.Leave(); Check(!lobby.InLobby, "left it");
    }
    // the transport: a host's P2P listen socket opens on the relay (a full session needs a second machine / Steam account)
    try
    {
        using var t = new SteamTransport(host: true);
        for (int i = 0; i < 50; i++) { SteamHost.Pump(); t.TryPollEvent(out _, out _); t.Flush(); Thread.Sleep(20); }
        Check(t.LocalAddress.Kind == BdvEngine.Net.NetAddressKind.Id && t.LocalAddress.Lo == SteamHost.Me, $"the Steam transport listens as {t.LocalAddress}");
    }
    catch (Exception e) { Check(false, "the Steam transport: " + e.Message); }
    SteamHost.Shutdown();
}
Console.WriteLine(fails == 0 ? "PASS" : $"FAIL ({fails})");
return fails == 0 ? 0 : 1;
