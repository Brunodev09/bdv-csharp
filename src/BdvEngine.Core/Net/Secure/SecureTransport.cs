// [wyrdmark-netzones] SecureTransport: an encrypting, authenticating ITransport wrapper for the raw-datagram path (UDP, the
// loopback, NetSim) — a stateless anti-spoof cookie, an ephemeral ECDH P-256 key exchange signed by the server's identity key
// (ECDSA P-256, pinnable by fingerprint), AES-256-GCM per datagram with a 64-bit counter nonce and a sliding replay window.
// .NET's built-in System.Security.Cryptography only. Doc: docs/native/netzones.md §5.
using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;

namespace BdvEngine.Net;

/// <summary>[wyrdmark-netzones] Settings of a <see cref="SecureTransport"/>.</summary>
public sealed class NetSecurity
{
    /// <summary>Server: the long-term identity key (ECDSA P-256) that signs every handshake; clients can pin its
    /// <see cref="SecureTransport.Fingerprint"/>. Null: a fresh key per run (clients cannot pin it). <see cref="LoadOrCreateIdentity"/>
    /// keeps one in a file.</summary>
    public ECDsa? Identity
    {
        get; set;
    }
    /// <summary>Client: the server identity fingerprint to accept (hex SHA-256 of its public key, as <see cref="SecureTransport.Fingerprint"/>
    /// prints it). Null: accept any identity and report it (<see cref="SecureTransport.ServerFingerprintOf"/> — trust on first use).</summary>
    public string? ExpectedServerFingerprint
    {
        get; set;
    }
    /// <summary>Server: how long a cookie stays valid (seconds).</summary>
    public double CookieLifetime { get; set; } = 10;
    /// <summary>Client: the first handshake resend after this (seconds), then × 1.5 per attempt (capped at 1 s).</summary>
    public double HandshakeResend { get; set; } = 0.25;
    /// <summary>Client: give up a handshake after this (seconds); the session reports its own handshake timeout.</summary>
    public double HandshakeTimeout { get; set; } = 10;
    /// <summary>A peer with no valid datagram for this long is forgotten (seconds; longer than the session's timeout).</summary>
    public double IdleTimeout { get; set; } = 30;
    /// <summary>Server: most peers with keys at once (handshakes beyond it are refused until one idles out).</summary>
    public int MaxPeers { get; set; } = 256;
    /// <summary>Datagrams a client keeps while its handshake runs (the session's Hello and resends).</summary>
    public int MaxQueued { get; set; } = 64;
    /// <summary>Server: a new handshake from an address whose keys are live replaces them only after this many quiet seconds.</summary>
    public double ReplaceAfter { get; set; } = 2;

    /// <summary>Reads the identity key from <paramref name="path"/> (PKCS#8), or makes one and writes it there.</summary>
    public static ECDsa LoadOrCreateIdentity(string path)
    {
        var k = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        if (File.Exists(path))
        {
            k.ImportPkcs8PrivateKey(File.ReadAllBytes(path), out _);
            return k;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = path + ".tmp";
        using (var file = PrivateFile.Create(tmp))
            file.Write(k.ExportPkcs8PrivateKey());
        File.Move(tmp, path, overwrite: true);
        return k;
    }
}

/// <summary>
/// [wyrdmark-netzones] Encrypts and authenticates every datagram of the session above it. Put it between the session and any
/// <see cref="ITransport"/>:
/// <code>
/// var server = new NetSession(new SecureTransport(UdpTransport.Bind(27060), new NetSecurity { Identity = NetSecurity.LoadOrCreateIdentity("server.key") }, isServer: true), reg, cfg);
/// var client = new NetSession(new SecureTransport(UdpTransport.Bind(), new NetSecurity { ExpectedServerFingerprint = pinned }, isServer: false), reg, cfg);
/// </code>
/// <para><b>Handshake</b> (before the session's own Hello, transparently: the client queues what the session sends meanwhile):</para>
/// <code>
/// client → ClientHello  u8 0xC1 · u8 ver · u32 "BDVS" · 65 B ECDH public · 16 B random · padding to 320 B
/// server → Cookie       u8 0xC2 · u8 ver · 16 B random · u64 time · 16 B HMAC(secret, address · random · public · time)   (no state kept)
/// client → ClientHello  u8 0xC3 · … as 0xC1 … · u64 time · 16 B cookie                                                  (proves the address)
/// server → ServerHello  u8 0xC4 · u8 ver · 16 B random · u32 session · 65 B ECDH public · 91 B identity · 64 B signature
/// data   ↔              u8 0xC5 · u32 session · u64 counter · AES-256-GCM(datagram) · 16 B tag          (AAD: the 13 header bytes)
/// </code>
/// <para>Keys: HKDF-SHA256(ECDH secret, salt = SHA-256 transcript) → one AES-256-GCM key per direction; nonce = 4 zero bytes ·
/// the counter (never reused: a fresh key per handshake). The server signs the transcript with its identity key, so a man in the
/// middle needs that key (clients pin <see cref="Fingerprint"/>). The cookie means a spoofed source address costs the server one
/// HMAC and no memory; every server reply is smaller than the request that caused it (no amplification). Replays are dropped
/// by a 1 024-counter sliding window. Everything is allocation-free per datagram after the handshake.</para>
/// <para>Threading: main thread only, like every <see cref="ITransport"/> user (the session).</para>
/// </summary>
public sealed class SecureTransport : ITransport
{
    private const byte KHello = 0xC1, KCookie = 0xC2, KHello2 = 0xC3, KServerHello = 0xC4, KData = 0xC5;
    private const byte Version = 1;
    private const uint Magic = 0x53564442;   // "BDVS"
    private const int PubLen = 65, RandLen = 16, MacLen = 16, TagLen = 16, SpkiLen = 91, SigLen = 64;
    private const int HelloPad = 320;
    /// <summary>Bytes a data datagram adds: kind, session, counter, tag.</summary>
    public const int Overhead = 1 + 4 + 8 + TagLen;
    private const int ReplayWindow = 1024;

    private readonly ITransport _inner;
    private readonly NetSecurity _opt;
    private readonly bool _server;
    private readonly ECDsa? _identity;
    private readonly byte[] _identitySpki = Array.Empty<byte>();
    private readonly byte[] _cookieSecret = new byte[32];
    private readonly Dictionary<NetAddress, Peer> _peers = new();
    private readonly List<NetAddress> _expired = new();
    private readonly byte[] _out, _in;
    private double _lastSweep;

    private sealed class Peer
    {
        public NetAddress Addr;
        public bool Established;
        public uint Session;
        public AesGcm? Tx, Rx;
        public ulong TxCounter;
        public ulong RxHighest; public bool RxAny;
        public readonly ulong[] RxBits = new ulong[ReplayWindow / 64];
        public double LastValid, Started, NextResend, Backoff;
        public byte[] Random = new byte[RandLen];
        public ECDiffieHellman? Eph;
        public byte[]? Hello2;            // client: the cookie hello being resent
        public byte[]? ServerHello;       // server: the reply to resend on a duplicate hello
        public readonly Queue<byte[]> Queued = new();
        public string? ServerFingerprint;
        public bool Failed;
        public void Dispose()
        {
            Tx?.Dispose();
            Rx?.Dispose();
            Eph?.Dispose();
            Tx = Rx = null;
            Eph = null;
        }
    }

    public SecureTransport(ITransport inner, NetSecurity? security = null, bool isServer = false)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _opt = security ?? new NetSecurity();
        _server = isServer;
        if (inner.MaxDatagramSize < 512 + Overhead)
            throw new ArgumentException("net: the inner transport's datagrams are too small for SecureTransport");
        _out = new byte[inner.MaxDatagramSize];
        _in = new byte[inner.MaxDatagramSize];
        RandomNumberGenerator.Fill(_cookieSecret);
        if (_server)
        {
            _identity = _opt.Identity ?? ECDsa.Create(ECCurve.NamedCurves.nistP256);
            _identitySpki = _identity.ExportSubjectPublicKeyInfo();
            if (_identitySpki.Length != SpkiLen)
                throw new InvalidOperationException("net: the identity key must be ECDSA P-256");
            Fingerprint = FingerprintOf(_identitySpki);
        }
    }

    public ITransport Inner => _inner;
    public string Name => "secure(" + _inner.Name + ")";
    public NetAddress LocalAddress => _inner.LocalAddress;
    public int MaxDatagramSize => _inner.MaxDatagramSize - Overhead;
    public bool IsServer => _server;
    /// <summary>Server: this server's identity fingerprint (hex SHA-256 of its public key) — what clients pin.</summary>
    public string? Fingerprint
    {
        get;
    }
    /// <summary>Seconds (default: a Stopwatch); tests on simulated time set it.</summary>
    public Func<double> Clock { get; set; } = RealClock;

    /// <summary>Peers with keys (server: clients; client: hosts it talks to).</summary>
    public int EstablishedPeers
    {
        get
        {
            int n = 0;
            foreach (var p in _peers.Values)
                if (p.Established)
                    n++;
            return n;
        }
    }
    /// <summary>Peers in the table (established or handshaking).</summary>
    public int PeerCount => _peers.Count;
    public long HandshakesCompleted, CookiesSent, CookiesRejected, Replays, AuthFailures, Unknown, IdentityMismatches, Refused, DatagramsSealed, DatagramsOpened;
    /// <summary>A handshake failed (address, why): identity mismatch, bad signature, timeout.</summary>
    public event Action<NetAddress, string>? HandshakeFailed;

    /// <summary>Client: the identity fingerprint the server at <paramref name="host"/> proved (null before the handshake).</summary>
    public string? ServerFingerprintOf(in NetAddress host) => _peers.TryGetValue(host, out var p) ? p.ServerFingerprint : null;
    public bool IsEstablished(in NetAddress peer) => _peers.TryGetValue(peer, out var p) && p.Established;

    public static string FingerprintOf(ReadOnlySpan<byte> spki) => Convert.ToHexString(SHA256.HashData(spki)).ToLowerInvariant();

    private static readonly double s_tick = 1.0 / Stopwatch.Frequency;
    private static double RealClock() => Stopwatch.GetTimestamp() * s_tick;

    // ───────────────────────────── send ─────────────────────────────

    public void Send(in NetAddress to, ReadOnlySpan<byte> datagram)
    {
        double now = Clock();
        if (!_peers.TryGetValue(to, out var p))
        {
            if (_server)
            {
                Unknown++;
                return;
            }   // a server only answers peers that came to it
            p = StartClient(to, now);
        }
        if (!p.Established)
        {
            if (!_server && !p.Failed && p.Queued.Count < _opt.MaxQueued)
                p.Queued.Enqueue(datagram.ToArray());   // handshake time only
            return;
        }
        Seal(p, datagram);
    }

    private void Seal(Peer p, ReadOnlySpan<byte> pt)
    {
        int n = 13 + pt.Length + TagLen;
        if (n > _out.Length)
            return;   // the session never sends more than MaxDatagramSize
        var o = _out.AsSpan(0, n);
        o[0] = KData;
        BinaryPrimitives.WriteUInt32LittleEndian(o[1..], p.Session);
        ulong ctr = ++p.TxCounter;
        BinaryPrimitives.WriteUInt64LittleEndian(o[5..], ctr);
        Span<byte> nonce = stackalloc byte[12];
        nonce[..4].Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..], ctr);
        p.Tx!.Encrypt(nonce, pt, o.Slice(13, pt.Length), o.Slice(13 + pt.Length, TagLen), o[..13]);
        _inner.Send(p.Addr, o);
        DatagramsSealed++;
    }

    // ───────────────────────────── receive ─────────────────────────────

    public bool TryReceive(out NetAddress from, out ReadOnlySpan<byte> datagram)
    {
        double now = Clock();
        Pump(now);
        while (_inner.TryReceive(out var f, out var d))
        {
            if (d.Length < 1)
            {
                Unknown++;
                continue;
            }
            switch (d[0])
            {
                case KData:
                    if (Open(f, d, now, out var plain))
                    {
                        from = f;
                        datagram = plain;
                        return true;
                    }
                    continue;
                case KHello:
                    if (_server)
                        OnHello(f, d, now);
                    else
                        Unknown++;
                    continue;
                case KHello2:
                    if (_server)
                        OnHello2(f, d, now);
                    else
                        Unknown++;
                    continue;
                case KCookie:
                    if (!_server)
                        OnCookie(f, d, now);
                    else
                        Unknown++;
                    continue;
                case KServerHello:
                    if (!_server)
                        OnServerHello(f, d, now);
                    else
                        Unknown++;
                    continue;
                default:
                    Unknown++;
                    continue;
            }
        }
        from = default;
        datagram = default;
        return false;
    }

    private bool Open(NetAddress f, scoped ReadOnlySpan<byte> d, double now, out ReadOnlySpan<byte> plain)
    {
        plain = default;
        if (d.Length < 13 + TagLen || !_peers.TryGetValue(f, out var p) || !p.Established)
        {
            Unknown++;
            return false;
        }
        uint sess = BinaryPrimitives.ReadUInt32LittleEndian(d[1..]);
        if (sess != p.Session)
        {
            Unknown++;
            return false;
        }
        ulong ctr = BinaryPrimitives.ReadUInt64LittleEndian(d[5..]);
        if (!ReplayOk(p, ctr))
        {
            Replays++;
            return false;
        }
        int len = d.Length - 13 - TagLen;
        Span<byte> nonce = stackalloc byte[12];
        nonce[..4].Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..], ctr);
        try
        {
            p.Rx!.Decrypt(nonce, d.Slice(13, len), d.Slice(13 + len, TagLen), _in.AsSpan(0, len), d[..13]);
        }
        catch (CryptographicException) { AuthFailures++; return false; }
        MarkReplay(p, ctr);
        p.LastValid = now;
        DatagramsOpened++;
        plain = _in.AsSpan(0, len);
        return true;
    }

    private static bool ReplayOk(Peer p, ulong ctr)
    {
        if (ctr == 0)
            return false;
        if (!p.RxAny || ctr > p.RxHighest)
            return true;
        ulong age = p.RxHighest - ctr;
        if (age >= ReplayWindow)
            return false;
        int bit = (int)(ctr % ReplayWindow);
        return (p.RxBits[bit >> 6] & (1UL << (bit & 63))) == 0;
    }

    private static void MarkReplay(Peer p, ulong ctr)
    {
        if (!p.RxAny || ctr > p.RxHighest)
        {
            ulong from = p.RxAny ? p.RxHighest + 1 : ctr;
            if (ctr - from >= ReplayWindow)
                Array.Clear(p.RxBits);
            else
                for (ulong c = from; c < ctr; c++)
                {
                    int b = (int)(c % ReplayWindow);
                    p.RxBits[b >> 6] &= ~(1UL << (b & 63));
                }
            p.RxHighest = ctr;
            p.RxAny = true;
        }
        int bit = (int)(ctr % ReplayWindow);
        p.RxBits[bit >> 6] |= 1UL << (bit & 63);
    }

    // ───────────────────────────── client handshake ─────────────────────────────

    private Peer StartClient(in NetAddress to, double now)
    {
        var p = new Peer { Addr = to, Started = now, LastValid = now, Backoff = _opt.HandshakeResend };
        RandomNumberGenerator.Fill(p.Random);
        p.Eph = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        _peers[to] = p;
        SendHello(p, cookie: false, 0, default);
        p.NextResend = now + p.Backoff;
        return p;
    }

    private void SendHello(Peer p, bool cookie, ulong time, ReadOnlySpan<byte> mac)
    {
        var b = new byte[HelloPad];
        b[0] = cookie ? KHello2 : KHello;
        b[1] = Version;
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(2), Magic);
        WritePublic(p.Eph!, b.AsSpan(6, PubLen));
        p.Random.CopyTo(b, 6 + PubLen);
        if (cookie)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(6 + PubLen + RandLen), time);
            mac.CopyTo(b.AsSpan(6 + PubLen + RandLen + 8));
            p.Hello2 = b;
        }
        _inner.Send(p.Addr, b);
    }

    private void OnCookie(in NetAddress f, ReadOnlySpan<byte> d, double now)
    {
        if (d.Length < 2 + RandLen + 8 + MacLen || d[1] != Version || !_peers.TryGetValue(f, out var p) || p.Established || p.Failed)
        {
            Unknown++;
            return;
        }
        if (!d.Slice(2, RandLen).SequenceEqual(p.Random))
        {
            Unknown++;
            return;
        }
        ulong time = BinaryPrimitives.ReadUInt64LittleEndian(d[(2 + RandLen)..]);
        SendHello(p, cookie: true, time, d.Slice(2 + RandLen + 8, MacLen));
        p.Backoff = _opt.HandshakeResend;
        p.NextResend = now + p.Backoff;
    }

    private void OnServerHello(in NetAddress f, ReadOnlySpan<byte> d, double now)
    {
        const int len = 2 + RandLen + 4 + PubLen + SpkiLen + SigLen;
        if (d.Length < len || d[1] != Version || !_peers.TryGetValue(f, out var p) || p.Established || p.Failed || p.Eph == null)
        {
            Unknown++;
            return;
        }
        if (!d.Slice(2, RandLen).SequenceEqual(p.Random))
        {
            Unknown++;
            return;
        }
        int o = 2 + RandLen;
        uint session = BinaryPrimitives.ReadUInt32LittleEndian(d[o..]);
        o += 4;
        var serverPub = d.Slice(o, PubLen);
        o += PubLen;
        var spki = d.Slice(o, SpkiLen);
        o += SpkiLen;
        var sig = d.Slice(o, SigLen);
        Span<byte> clientPub = stackalloc byte[PubLen];
        WritePublic(p.Eph, clientPub);
        var transcript = Transcript(clientPub, p.Random, serverPub, spki, session);
        string fp = FingerprintOf(spki);
        try
        {
            using var id = ECDsa.Create();
            id.ImportSubjectPublicKeyInfo(spki, out _);
            if (!id.VerifyHash(transcript, sig, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            {
                Fail(p, "bad server signature");
                return;
            }
        }
        catch (CryptographicException) { Fail(p, "bad server identity"); return; }
        if (_opt.ExpectedServerFingerprint != null && !string.Equals(_opt.ExpectedServerFingerprint, fp, StringComparison.OrdinalIgnoreCase))
        {
            IdentityMismatches++;
            Fail(p, "server identity " + fp + " is not the pinned one");
            return;
        }
        byte[] secret;
        try
        {
            secret = Derive(p.Eph, serverPub);
        }
        catch (CryptographicException) { Fail(p, "bad server key"); return; }
        Keys(secret, transcript, out var c2s, out var s2c);
        p.Tx = new AesGcm(c2s, TagLen);
        p.Rx = new AesGcm(s2c, TagLen);
        CryptographicOperations.ZeroMemory(c2s);
        CryptographicOperations.ZeroMemory(s2c);
        CryptographicOperations.ZeroMemory(secret);
        p.Session = session;
        p.Established = true;
        p.LastValid = now;
        p.ServerFingerprint = fp;
        p.Eph.Dispose();
        p.Eph = null;
        p.Hello2 = null;
        HandshakesCompleted++;
        while (p.Queued.Count > 0)
            Seal(p, p.Queued.Dequeue());
    }

    private void Fail(Peer p, string why)
    {
        p.Failed = true;
        AuthFailures++;
        p.Queued.Clear();
        try
        {
            HandshakeFailed?.Invoke(p.Addr, why);
        }
        catch { }
    }

    // ───────────────────────────── server handshake ─────────────────────────────

    private void OnHello(in NetAddress f, ReadOnlySpan<byte> d, double now)
    {
        if (d.Length < HelloPad || d[1] != Version || BinaryPrimitives.ReadUInt32LittleEndian(d[2..]) != Magic)
        {
            Unknown++;
            return;
        }
        var pub = d.Slice(6, PubLen);
        var rnd = d.Slice(6 + PubLen, RandLen);
        ulong time = (ulong)(now * 1000);
        Span<byte> mac = stackalloc byte[MacLen];
        CookieMac(f, rnd, pub, time, mac);
        Span<byte> b = stackalloc byte[2 + RandLen + 8 + MacLen];
        b[0] = KCookie;
        b[1] = Version;
        rnd.CopyTo(b[2..]);
        BinaryPrimitives.WriteUInt64LittleEndian(b[(2 + RandLen)..], time);
        mac.CopyTo(b[(2 + RandLen + 8)..]);
        _inner.Send(f, b);
        CookiesSent++;
    }

    private void OnHello2(in NetAddress f, ReadOnlySpan<byte> d, double now)
    {
        if (d.Length < HelloPad || d[1] != Version || BinaryPrimitives.ReadUInt32LittleEndian(d[2..]) != Magic)
        {
            Unknown++;
            return;
        }
        var pub = d.Slice(6, PubLen);
        var rnd = d.Slice(6 + PubLen, RandLen);
        ulong time = BinaryPrimitives.ReadUInt64LittleEndian(d[(6 + PubLen + RandLen)..]);
        var mac = d.Slice(6 + PubLen + RandLen + 8, MacLen);
        Span<byte> want = stackalloc byte[MacLen];
        CookieMac(f, rnd, pub, time, want);
        double age = now - time / 1000.0;
        if (!CryptographicOperations.FixedTimeEquals(want, mac) || age < -1 || age > _opt.CookieLifetime)
        {
            CookiesRejected++;
            return;
        }
        // the same hello again (our ServerHello was lost): the same answer
        if (_peers.TryGetValue(f, out var old) && old.ServerHello != null && old.Random.AsSpan().SequenceEqual(rnd))
        {
            _inner.Send(f, old.ServerHello);
            return;
        }
        if (old == null && _peers.Count >= _opt.MaxPeers)
        {
            Refused++;
            return;
        }
        // a live peer is replaced only once it has been quiet for a moment (a delayed or replayed old hello must not reset it;
        // a restarted client's handshake goes through once its old keys fell silent)
        if (old != null && old.Established && now - old.LastValid < _opt.ReplaceAfter)
        {
            Refused++;
            return;
        }
        var p = new Peer { Addr = f, Started = now, LastValid = now };
        rnd.CopyTo(p.Random);
        using var eph = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        byte[] secret;
        try
        {
            secret = Derive(eph, pub);
        }
        catch (CryptographicException) { AuthFailures++; return; }
        uint session = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
        Span<byte> serverPub = stackalloc byte[PubLen];
        WritePublic(eph, serverPub);
        var transcript = Transcript(pub, rnd, serverPub, _identitySpki, session);
        var sig = _identity!.SignHash(transcript, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        Keys(secret, transcript, out var c2s, out var s2c);
        p.Rx = new AesGcm(c2s, TagLen);
        p.Tx = new AesGcm(s2c, TagLen);
        CryptographicOperations.ZeroMemory(c2s);
        CryptographicOperations.ZeroMemory(s2c);
        CryptographicOperations.ZeroMemory(secret);
        p.Session = session;
        p.Established = true;
        var reply = new byte[2 + RandLen + 4 + PubLen + SpkiLen + SigLen];
        reply[0] = KServerHello;
        reply[1] = Version;
        int o = 2;
        rnd.CopyTo(reply.AsSpan(o));
        o += RandLen;
        BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(o), session);
        o += 4;
        serverPub.CopyTo(reply.AsSpan(o));
        o += PubLen;
        _identitySpki.CopyTo(reply, o);
        o += SpkiLen;
        sig.CopyTo(reply, o);
        p.ServerHello = reply;
        if (old != null)
            old.Dispose();   // a new handshake from a known address (a restarted client) replaces the old keys
        _peers[f] = p;
        HandshakesCompleted++;
        _inner.Send(f, reply);
    }

    private void CookieMac(in NetAddress a, ReadOnlySpan<byte> rnd, ReadOnlySpan<byte> pub, ulong time, Span<byte> mac)
    {
        Span<byte> msg = stackalloc byte[32 + RandLen + PubLen + 8];
        msg[0] = (byte)a.Kind;
        BinaryPrimitives.WriteUInt64LittleEndian(msg[1..], a.Hi);
        BinaryPrimitives.WriteUInt64LittleEndian(msg[9..], a.Lo);
        BinaryPrimitives.WriteUInt16LittleEndian(msg[17..], a.Port);
        BinaryPrimitives.WriteUInt32LittleEndian(msg[19..], a.Scope);
        rnd.CopyTo(msg[32..]);
        pub.CopyTo(msg[(32 + RandLen)..]);
        BinaryPrimitives.WriteUInt64LittleEndian(msg[(32 + RandLen + PubLen)..], time);
        Span<byte> full = stackalloc byte[32];
        HMACSHA256.HashData(_cookieSecret, msg, full);
        full[..MacLen].CopyTo(mac);
    }

    // ───────────────────────────── crypto helpers ─────────────────────────────

    private static void WritePublic(ECDiffieHellman k, Span<byte> dst)
    {
        var q = k.ExportParameters(false).Q;
        dst[0] = 4;
        q.X!.CopyTo(dst[1..]);
        q.Y!.CopyTo(dst[33..]);
    }

    private static byte[] Derive(ECDiffieHellman mine, ReadOnlySpan<byte> theirs)
    {
        if (theirs.Length != PubLen || theirs[0] != 4)
            throw new CryptographicException("not an uncompressed P-256 point");
        var prm = new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = theirs.Slice(1, 32).ToArray(), Y = theirs.Slice(33, 32).ToArray() } };
        using var other = ECDiffieHellman.Create(prm);   // validates the point is on the curve
        return mine.DeriveRawSecretAgreement(other.PublicKey);
    }

    private static byte[] Transcript(ReadOnlySpan<byte> clientPub, ReadOnlySpan<byte> rnd, ReadOnlySpan<byte> serverPub, ReadOnlySpan<byte> spki, uint session)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        h.AppendData("bdvnet-secure-1"u8);
        h.AppendData(clientPub);
        h.AppendData(rnd);
        h.AppendData(serverPub);
        h.AppendData(spki);
        Span<byte> s = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(s, session);
        h.AppendData(s);
        return h.GetHashAndReset();
    }

    private static void Keys(byte[] secret, byte[] transcript, out byte[] c2s, out byte[] s2c)
    {
        var prk = HKDF.Extract(HashAlgorithmName.SHA256, secret, transcript);
        var okm = HKDF.Expand(HashAlgorithmName.SHA256, prk, 64, "bdvnet c2s|s2c"u8.ToArray());
        c2s = okm[..32];
        s2c = okm[32..];
        CryptographicOperations.ZeroMemory(prk);
        CryptographicOperations.ZeroMemory(okm);
    }

    // ───────────────────────────── timers ─────────────────────────────

    /// <summary>Handshake resends and idle peers (runs inside <see cref="TryReceive"/>; call it when you only send).</summary>
    public void Pump() => Pump(Clock());

    private void Pump(double now)
    {
        if (!_server)
            foreach (var p in _peers.Values)
            {
                if (p.Established || p.Failed || now < p.NextResend)
                    continue;
                if (now - p.Started > _opt.HandshakeTimeout)
                {
                    Fail(p, "handshake timeout");
                    continue;
                }
                if (p.Hello2 != null)
                    _inner.Send(p.Addr, p.Hello2);
                else
                    SendHello(p, false, 0, default);
                p.Backoff = Math.Min(1.0, p.Backoff * 1.5);
                p.NextResend = now + p.Backoff;
            }
        if (now - _lastSweep < 1.0)
            return;
        _lastSweep = now;
        _expired.Clear();
        foreach (var (a, p) in _peers)
            if (now - p.LastValid > _opt.IdleTimeout && (p.Established || p.Failed || _server))
                _expired.Add(a);
        foreach (var a in _expired)
        {
            _peers[a].Dispose();
            _peers.Remove(a);
        }
    }

    /// <summary>Forgets a peer's keys at once (the next datagram to it starts a new handshake on a client).</summary>
    public void Forget(in NetAddress peer)
    {
        if (_peers.Remove(peer, out var p))
            p.Dispose();
    }

    /// <summary>Forgets every peer's keys; the transport underneath stays open (a session that ends does not own
    /// it).</summary>
    public void ForgetAll()
    {
        foreach (var p in _peers.Values)
            p.Dispose();
        _peers.Clear();
    }

    public void Dispose()
    {
        ForgetAll();
        if (_server && _opt.Identity == null)
            _identity?.Dispose();
        _inner.Dispose();
    }

    public override string ToString() => $"SecureTransport {(_server ? "server" : "client")} {LocalAddress} ({EstablishedPeers} peers)";
}
