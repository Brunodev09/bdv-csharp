using Steamworks;

namespace BdvEngine.Steam;

/// <summary>
/// A Steam lobby — how players find each other (docs/native/net.md): the host <see cref="Create"/>s one (friends-only or
/// public, up to N), its data names the game and the host; friends join from an invite or the Steam overlay ("Join game"),
/// which fires <see cref="JoinRequested"/>; <see cref="Join"/> enters one. The game session itself then runs over the Steam
/// transport to the lobby's owner. All events on the main thread (<see cref="SteamHost.Pump"/>).
/// </summary>
public sealed class SteamLobby : IDisposable
{
    public ulong Id { get; private set; }
    public bool InLobby => Id != 0;
    public ulong Owner => InLobby ? SteamMatchmaking.GetLobbyOwner(new CSteamID(Id)).m_SteamID : 0;
    public bool IsOwner => InLobby && Owner == SteamHost.Me;
    /// <summary>Entered a lobby (created or joined): its id, or 0 on failure (with the reason).</summary>
    public event Action<ulong, string?>? Entered;
    /// <summary>Someone came or went (their id, true = joined).</summary>
    public event Action<ulong, bool>? MemberChanged;
    /// <summary>The player accepted an invite / chose "Join game" in the overlay: the lobby to join.</summary>
    public event Action<ulong>? JoinRequested;
    /// <summary>The lobby list (<see cref="Find"/>).</summary>
    public event Action<List<ulong>>? Found;

    private readonly CallResult<LobbyCreated_t> _created; private readonly CallResult<LobbyEnter_t> _entered; private readonly CallResult<LobbyMatchList_t> _list;
    private readonly Callback<GameLobbyJoinRequested_t> _joinReq; private readonly Callback<LobbyChatUpdate_t> _chat;
    private string _gameKey = "";

    public SteamLobby()
    {
        _created = CallResult<LobbyCreated_t>.Create(OnCreated); _entered = CallResult<LobbyEnter_t>.Create(OnEntered); _list = CallResult<LobbyMatchList_t>.Create(OnList);
        _joinReq = Callback<GameLobbyJoinRequested_t>.Create(r => JoinRequested?.Invoke(r.m_steamIDLobby.m_SteamID));
        _chat = Callback<LobbyChatUpdate_t>.Create(r =>
        {
            if (r.m_ulSteamIDLobby != Id) return;
            bool joined = (r.m_rgfChatMemberStateChange & (uint)EChatMemberStateChange.k_EChatMemberStateChangeEntered) != 0;
            MemberChanged?.Invoke(r.m_ulSteamIDUserChanged, joined);
        });
    }

    /// <summary>Host: a lobby for <paramref name="max"/> players; <paramref name="gameKey"/> (game id + version) is set as
    /// its data so only the same game finds it.</summary>
    public void Create(int max, string gameKey, bool friendsOnly = true)
    {
        if (!SteamHost.Ready) { Entered?.Invoke(0, SteamHost.Error ?? "Steam is not ready"); return; }
        _gameKey = gameKey;
        _created.Set(SteamMatchmaking.CreateLobby(friendsOnly ? ELobbyType.k_ELobbyTypeFriendsOnly : ELobbyType.k_ELobbyTypePublic, max));
    }
    public void Join(ulong lobby) { if (SteamHost.Ready) _entered.Set(SteamMatchmaking.JoinLobby(new CSteamID(lobby))); }
    /// <summary>Public lobbies of this game (friends' lobbies come through invites / the overlay).</summary>
    public void Find(string gameKey)
    {
        if (!SteamHost.Ready) return;
        SteamMatchmaking.AddRequestLobbyListStringFilter("game", gameKey, ELobbyComparison.k_ELobbyComparisonEqual);
        _list.Set(SteamMatchmaking.RequestLobbyList());
    }
    public void Leave() { if (InLobby) { SteamMatchmaking.LeaveLobby(new CSteamID(Id)); Id = 0; } }
    public void Set(string key, string value) { if (IsOwner) SteamMatchmaking.SetLobbyData(new CSteamID(Id), key, value); }
    public string Get(string key) => InLobby ? SteamMatchmaking.GetLobbyData(new CSteamID(Id), key) : "";
    public static string Get(ulong lobby, string key) => SteamHost.Ready ? SteamMatchmaking.GetLobbyData(new CSteamID(lobby), key) : "";
    public List<ulong> Members()
    {
        var o = new List<ulong>(); if (!InLobby) return o; var id = new CSteamID(Id);
        int n = SteamMatchmaking.GetNumLobbyMembers(id); for (int i = 0; i < n; i++) o.Add(SteamMatchmaking.GetLobbyMemberByIndex(id, i).m_SteamID);
        return o;
    }
    /// <summary>Friends playing this game now who sit in a lobby: (their name, the lobby) — "join a friend".</summary>
    public static List<(string Name, ulong Lobby)> FriendsPlaying()
    {
        var o = new List<(string, ulong)>(); if (!SteamHost.Ready) return o;
        var me = SteamUtils.GetAppID();
        int n = SteamFriends.GetFriendCount(EFriendFlags.k_EFriendFlagImmediate);
        for (int i = 0; i < n; i++)
        {
            var f = SteamFriends.GetFriendByIndex(i, EFriendFlags.k_EFriendFlagImmediate);
            if (SteamFriends.GetFriendGamePlayed(f, out var g) && g.m_gameID.AppID() == me && g.m_steamIDLobby.IsValid())
                o.Add((SteamFriends.GetFriendPersonaName(f), g.m_steamIDLobby.m_SteamID));
        }
        return o;
    }
    /// <summary>Open Steam's invite dialog for this lobby.</summary>
    public void InviteDialog() { if (InLobby) SteamFriends.ActivateGameOverlayInviteDialog(new CSteamID(Id)); }

    private void OnCreated(LobbyCreated_t r, bool ioFail)
    {
        if (ioFail || r.m_eResult != EResult.k_EResultOK) { Entered?.Invoke(0, $"could not create the lobby ({r.m_eResult})"); return; }
        Id = r.m_ulSteamIDLobby;
        Set("game", _gameKey); Set("host", SteamHost.Name);
        Entered?.Invoke(Id, null);
    }
    private void OnEntered(LobbyEnter_t r, bool ioFail)
    {
        if (ioFail || r.m_EChatRoomEnterResponse != (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess) { Entered?.Invoke(0, "could not join the lobby"); return; }
        Id = r.m_ulSteamIDLobby; Entered?.Invoke(Id, null);
    }
    private void OnList(LobbyMatchList_t r, bool ioFail)
    {
        var o = new List<ulong>(); if (!ioFail) for (int i = 0; i < r.m_nLobbiesMatching; i++) o.Add(SteamMatchmaking.GetLobbyByIndex(i).m_SteamID);
        Found?.Invoke(o);
    }
    public void Dispose() { Leave(); _created.Dispose(); _entered.Dispose(); _list.Dispose(); _joinReq.Dispose(); _chat.Dispose(); }
}
