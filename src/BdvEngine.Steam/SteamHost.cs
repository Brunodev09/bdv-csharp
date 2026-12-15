using Steamworks;

namespace BdvEngine.Steam;

/// <summary>
/// Steam for an engine game (docs/native/net.md): start-up, the callback pump, who is playing. Call <see cref="Init"/> once
/// at start (false = no Steam: play on without it — LAN / direct IP still work), <see cref="Pump"/> once a frame on the main
/// thread (Steam's callbacks and call results fire there), <see cref="Shutdown"/> on exit.
/// <para>Development: AppID 480 (Valve's Spacewar test app) unless the game gives its own; <c>steam_appid.txt</c> is written
/// next to the executable when it is missing (a build launched from Steam does not need it). Steam must be running and
/// logged in; one Steam user per machine.</para>
/// </summary>
public static class SteamHost
{
    public static bool Ready { get; private set; }
    public static uint AppId { get; private set; }
    /// <summary>The local player's Steam id and name (valid when <see cref="Ready"/>).</summary>
    public static ulong Me => Ready ? SteamUser.GetSteamID().m_SteamID : 0;
    public static string Name => Ready ? SteamFriends.GetPersonaName() : "";
    /// <summary>Why it is not ready (no Steam, not logged in, wrong app) — for the menu.</summary>
    public static string? Error { get; private set; }

    public static bool Init(uint appId = 480)
    {
        if (Ready) return true;
        AppId = appId;
        try
        {
            if (!Packsize.Test()) { Error = "Steamworks.NET: wrong pack size for this platform"; return false; }
            if (!DllCheck.Test()) { Error = "Steamworks.NET: steam_api library version mismatch"; return false; }
            var txt = Path.Combine(AppContext.BaseDirectory, "steam_appid.txt");
            if (!File.Exists(txt)) { try { File.WriteAllText(txt, appId.ToString()); } catch { } }
            if (!SteamAPI.Init()) { Error = "Steam is not running, or not logged in"; return false; }
            SteamNetworkingUtils.InitRelayNetworkAccess();   // (the relay: P2P with no port forwarding — warmed up early)
            Ready = true; Error = null;
            Console.WriteLine($"[steam] ready: app {SteamUtils.GetAppID().m_AppId}, {Name} ({Me})");
            return true;
        }
        catch (DllNotFoundException e) { Error = "steam_api library not found: " + e.Message; return false; }
        catch (Exception e) { Error = e.GetType().Name + ": " + e.Message; return false; }
    }
    /// <summary>Once a frame on the main thread.</summary>
    public static void Pump() { if (Ready) SteamAPI.RunCallbacks(); }
    public static void Shutdown() { if (!Ready) return; Ready = false; try { SteamAPI.Shutdown(); } catch { } }
    /// <summary>A friend's / member's name.</summary>
    public static string NameOf(ulong id) => Ready ? SteamFriends.GetFriendPersonaName(new CSteamID(id)) : "";
}
