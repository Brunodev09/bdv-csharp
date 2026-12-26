// [net] The "Net" dev tab: session role and players, per-peer link numbers, replication numbers per client, and the NetSim
// sliders when a NetSim is in the transport chain. Described once through INetDebugSink, so any dev panel can host it (a game's
// own panel through a 6-line adapter; the engine's ImGui UIPanel through CreatePanel).
using System.Text;
using ImGuiNET;

namespace BdvEngine.Net;

/// <summary>[net] Where <see cref="NetDebugTab.Build"/> puts its rows. Live texts are re-evaluated every frame the tab shows.</summary>
public interface INetDebugSink
{
    void Heading(string text);
    void Live(string label, Func<string> text);
    void Slider(string label, float min, float max, Func<float> get, Action<float> set);
    void Button(string label, Action onClick);
}

/// <summary>
/// [net] The Net tab.
/// <code>
/// // a game's dev panel (MALLEUS: DevPanel.Builder), through an adapter:
/// sealed class NetSink(DevPanel.Builder b) : INetDebugSink
/// {
///     public void Heading(string t) => b.H4(t);
///     public void Live(string label, Func&lt;string&gt; text) => b.Row(label, b.Live(text));
///     public void Slider(string l, float min, float max, Func&lt;float&gt; get, Action&lt;float&gt; set) => b.Slider(l, min, max, get, set);
///     public void Button(string l, Action a) => b.Buttons((l, a));
/// }
/// DevPanel.AddTab("Net", b => NetDebugTab.Build(new NetSink(b), () => Net.Session, () => Net.Replication));
///
/// // or the engine's ImGui overlay:
/// var panel = NetDebugTab.CreatePanel(() => session, () => repl);   // panel.Visible toggles it
/// </code>
/// </summary>
public static class NetDebugTab
{
    public static void Build(INetDebugSink sink, Func<NetSession?> session, Func<NetReplication?>? replication = null,
        Func<NetZones?>? zones = null, Func<NetRecords?>? records = null)   // [wyrdmark-netzones] zones, records, security rows
    {
        sink.Heading("Session");
        sink.Live("role", () => Role(session()));
        sink.Live("players", () => Players(session()));
        sink.Heading("Peers");
        sink.Live("links", () => Peers(session()));
        sink.Heading("Replication");
        sink.Live("objects", () => ReplSummary(replication?.Invoke(), session()));
        sink.Live("clients", () => ReplClients(replication?.Invoke()));
        sink.Live("authority", () => Authority(replication?.Invoke()));
        if (zones != null)
        {
            sink.Heading("Zones");
            sink.Live("zones", () => Zones(zones()));
        }
        if (records != null)
        {
            sink.Heading("Records");
            sink.Live("records", () => Records(records(), session()));
        }
        sink.Live("security", () => Security(session()));
        sink.Heading("Link simulator");
        sink.Live("sim", () => FindSim(session()) is { } s
            ? $"{s.Name}: {s.Passed} datagrams, lost {s.Lost}, dup {s.Duplicated}, held {s.Reordered}, in flight {s.InFlight}"
            : "no NetSim in the transport chain");
        sink.Slider("latency ms", 0, 500, () => (float)(FindSim(session())?.LatencyMs ?? 0), v => { if (FindSim(session()) is { } s) s.LatencyMs = v; });
        sink.Slider("jitter ms", 0, 200, () => (float)(FindSim(session())?.JitterMs ?? 0), v => { if (FindSim(session()) is { } s) s.JitterMs = v; });
        sink.Slider("loss", 0, 0.5f, () => (float)(FindSim(session())?.Loss ?? 0), v => { if (FindSim(session()) is { } s) s.Loss = v; });
        sink.Slider("duplicate", 0, 0.2f, () => (float)(FindSim(session())?.Duplicate ?? 0), v => { if (FindSim(session()) is { } s) s.Duplicate = v; });
        sink.Slider("reorder", 0, 0.3f, () => (float)(FindSim(session())?.Reorder ?? 0), v => { if (FindSim(session()) is { } s) s.Reorder = v; });
        sink.Button("clear simulator", () => FindSim(session())?.Set());
    }

    /// <summary>The NetSim in the session's transport chain (directly, or under a SecureTransport), else null.</summary>
    public static NetSim? FindSim(NetSession? s)
    {
        INetTransport? t = s?.Transport;
        for (int i = 0; i < 4 && t != null; i++)
        {
            if (t is NetSim n)
                return n;
            t = t is SecureTransport st ? st.Inner : null;
        }
        return null;
    }

    // [wyrdmark-netzones]
    public static string Authority(NetReplication? r)
    {
        if (r == null)
            return "";
        return r.Session.IsHost
            ? $"hand-overs {r.Handovers} (forced {r.ForcedHandovers}, in progress {r.HandoversInProgress}) · inputs forwarded {r.InputsForwarded}, bounced {r.InputsBounced}, dropped {r.InputsDropped} · smoothing {r.SmoothingCount}"
            : $"inputs delivered {r.InputsDelivered}, dropped {r.InputsDropped} · smoothing {r.SmoothingCount}";
    }

    public static string Zones(NetZones? z)
    {
        if (z == null)
            return "no zones";
        var s = z.Session;
        string mine = s.IsHost ? $"{z.ClientOwnedZoneCount} zones owned by clients (the rest: the host)" : $"{z.LocalSubscribedCount} zones subscribed, owns {z.ClientOwnedZones.Count(o => o.Owner == s.LocalPlayer?.Id)}";
        return $"{z.ZoneSize:F0} m zones · {mine} · owner changes {z.OwnerChanges} · refused subscriptions {z.SubscriptionsRefused}" + (s.IsHost ? $" · pass {z.LastEvaluateMs:F2} ms" : "");
    }

    public static string Records(NetRecords? r, NetSession? s)
    {
        if (r == null)
            return "no records";
        return $"{r.ZoneCount} zones · ops applied {r.OpsApplied}, refused {r.OpsRejected}" + (s?.IsHost == true
            ? $", broadcast {r.OpsBroadcast} · resyncs {r.FullResyncs} full / {r.DeltaResyncs} delta ({r.ResyncBytes / 1024} KB), queued {r.QueuedResyncs}"
            : $" · pending {r.PendingOps} · rebuilds {r.Rebuilds} · resyncs {r.FullResyncs} full / {r.DeltaResyncs} delta, gaps {r.GapResyncs}");
    }

    public static string Security(NetSession? s)
    {
        if ((s?.Sealed ?? s?.Transport as SecureTransport) is not { } t)
            return "not encrypted by the engine";
        return $"AES-256-GCM · {t.EstablishedPeers} peers · handshakes {t.HandshakesCompleted} · cookies {t.CookiesSent} (refused {t.CookiesRejected}) · replays {t.Replays} · auth failures {t.AuthFailures}"
               + (t.Fingerprint != null ? $" · identity {t.Fingerprint[..16]}…" : "");
    }

    public static string Role(NetSession? s)
    {
        if (s == null)
            return "no session";
        var t = s.Transport;
        return $"{s.Role} · {s.State}{(s.State == NetSessionState.Disconnected ? " (" + s.DisconnectReason + ")" : "")} · {t.Name} {t.LocalAddress}"
               + (s.IsClient ? $" · host time {s.HostTime:F2} s{(s.ClockSynced ? "" : " (syncing)")}" : $" · tick {s.HostTick}");
    }

    public static string Players(NetSession? s)
    {
        if (s == null)
            return "";
        var sb = new StringBuilder();
        foreach (var p in s.Players)
        {
            if (sb.Length > 0)
                sb.Append(", ");
            sb.Append(p.Name).Append(" #").Append(p.Id);
            if (p.IsHost)
                sb.Append(" (host)");
            if (p.IsLocal)
                sb.Append(" (you)");
        }
        return $"{s.Players.Count}/{s.Config.MaxPlayers}: {sb}";
    }

    public static string Peers(NetSession? s)
    {
        if (s == null || s.Connections.Count == 0)
            return "no connections";
        var sb = new StringBuilder();
        foreach (var c in s.Connections)
        {
            if (c.State == NetConnectionState.Disconnected)
                continue;
            var st = c.Stats;
            if (sb.Length > 0)
                sb.Append('\n');
            sb.Append(c.Player?.Name ?? c.Address.ToString())
              .Append($"  rtt {st.RttMs:F0}±{st.JitterMs:F0} ms  loss {st.Loss * 100:F0}%  in {st.BytesInPerSec * 8 / 1000:F0} kbps  out {st.BytesOutPerSec * 8 / 1000:F0} kbps  resends {st.Resends}  queued {st.ReliablePendingBytes / 1024} KB");
        }
        return sb.Length == 0 ? "no connections" : sb.ToString();
    }

    public static string ReplSummary(NetReplication? r, NetSession? s)
    {
        if (r == null)
            return "no replication";
        return r.Session.IsHost
            ? $"{r.ObjectCount} objects · {r.TickRate} Hz · build {r.LastBuildMs:F2} ms{(r.LastBuildParallel ? " (parallel)" : "")} · budget {r.BytesPerSecondPerClient / 1024} KB/s per client"
            : $"{r.ObjectCount} objects · {r.PartsReceived} parts ({r.SnapshotBytesReceived / 1024} KB) · applied {r.EntriesApplied} · nacks {r.NacksSent} · extrapolating {r.CountExtrapolating()}";
    }

    public static string ReplClients(NetReplication? r)
    {
        if (r == null || !r.Session.IsHost)
            return "";
        if (r.ClientCount == 0)
            return "no clients";
        var sb = new StringBuilder();
        for (int i = 0; i < r.ClientCount; i++)
        {
            var c = r.GetClientStats(i);
            if (sb.Length > 0)
                sb.Append('\n');
            sb.Append(c.Player.Name).Append($"  relevant {c.Relevant}  sent {c.SentLastTick}/tick  waiting {c.Pending}  snapshots {c.SnapshotBytesPerSec / 1024:F1} KB/s  spawns {c.Spawns} / despawns {c.Despawns}  nacks {c.Nacks}");
        }
        return sb.ToString();
    }

    /// <summary>The tab as an engine ImGui panel (<see cref="UI"/>), for games without a dev panel of their own.</summary>
    public static UIPanel CreatePanel(Func<NetSession?> session, Func<NetReplication?>? replication = null, UIAnchor anchor = UIAnchor.TopRight)
    {
        var p = UI.Panel(anchor, "Net");
        p.Size = new System.Numerics.Vector2(520, 0);
        Build(new PanelSink(p), session, replication);
        return p;
    }

    private sealed class PanelSink : INetDebugSink
    {
        private readonly UIPanel _p;
        public PanelSink(UIPanel p)
        {
            _p = p;
        }
        public void Heading(string text) => UI.Heading(_p, text);
        public void Live(string label, Func<string> text) => UI.TextLive(_p, label.Length == 0 ? text : () => label + ": " + text());
        public void Slider(string label, float min, float max, Func<float> get, Action<float> set) => _p.Widgets.Add(new LiveSlider(label, min, max, get, set));
        public void Button(string label, Action onClick) => UI.Button(_p, label, onClick);
    }

    /// <summary>A slider that follows its value when something else changes it.</summary>
    private sealed class LiveSlider : UIWidget
    {
        private readonly string _label; private readonly float _min, _max; private readonly Func<float> _get; private readonly Action<float> _set;
        public LiveSlider(string label, float min, float max, Func<float> get, Action<float> set)
        {
            _label = label;
            _min = min;
            _max = max;
            _get = get;
            _set = set;
        }
        internal override void Draw()
        {
            float v = _get();
            if (ImGui.SliderFloat(_label, ref v, _min, _max))
                _set(v);
        }
    }
}
