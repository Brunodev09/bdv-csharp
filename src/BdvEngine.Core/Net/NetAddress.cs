// [net] NetAddress: a value-type endpoint (IPv4, IPv6, an in-process loopback id, or an opaque 64-bit id for transports that
// address peers by id). Hashable and comparable without allocation, so connection maps keyed by it stay garbage-free.
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace BdvEngine.Net;

public enum NetAddressKind : byte
{
    None, IPv4, IPv6, Loopback, Id
}

public readonly struct NetAddress : IEquatable<NetAddress>
{
    /// <summary>IPv6: the 16 address bytes big-endian (Hi = bytes 0..7). IPv4: Lo = the address as a big-endian uint.
    /// Loopback / Id: Lo = the id.</summary>
    public readonly ulong Hi, Lo;
    /// <summary>IPv6 scope id (link-local addresses).</summary>
    public readonly uint Scope;
    public readonly ushort Port;
    public readonly NetAddressKind Kind;

    private NetAddress(NetAddressKind kind, ulong hi, ulong lo, ushort port, uint scope)
    {
        Kind = kind;
        Hi = hi;
        Lo = lo;
        Port = port;
        Scope = scope;
    }

    public bool IsValid => Kind != NetAddressKind.None;
    public static NetAddress None => default;

    /// <summary>An IPv4 address given as its big-endian value (127.0.0.1 = 0x7F000001).</summary>
    public static NetAddress IPv4(uint address, int port) => new(NetAddressKind.IPv4, 0, address, (ushort)port, 0);
    public static NetAddress IPv6(ulong hi, ulong lo, int port, uint scope = 0) => new(NetAddressKind.IPv6, hi, lo, (ushort)port, scope);
    /// <summary>An in-process endpoint (<see cref="LoopbackNetwork"/>).</summary>
    public static NetAddress Loopback(int id) => new(NetAddressKind.Loopback, 0, (ulong)id, 0, 0);
    /// <summary>An opaque peer id, for transports that address peers by id rather than by IP (a platform's user id, a relay
    /// handle). <paramref name="port"/> can carry a virtual port / channel.</summary>
    public static NetAddress FromId(ulong id, int port = 0) => new(NetAddressKind.Id, 0, id, (ushort)port, 0);

    public static NetAddress FromEndPoint(IPEndPoint ep) => FromIP(ep.Address, ep.Port);

    public static NetAddress FromIP(IPAddress ip, int port)
    {
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();
        Span<byte> b = stackalloc byte[16];
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            ip.TryWriteBytes(b, out _);
            return IPv4(BinaryPrimitives.ReadUInt32BigEndian(b), port);
        }
        ip.TryWriteBytes(b, out _);
        return IPv6(BinaryPrimitives.ReadUInt64BigEndian(b), BinaryPrimitives.ReadUInt64BigEndian(b[8..]), port, (uint)ip.ScopeId);
    }

    /// <summary>"127.0.0.1:7777", "[::1]:7777", "localhost:7777" (resolved, IPv4 preferred), "loop:3", "id:12345".</summary>
    public static NetAddress Parse(string text)
        => TryParse(text, out var a) ? a : throw new FormatException($"not an address: '{text}'");

    public static bool TryParse(string text, out NetAddress address)
    {
        address = default;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        text = text.Trim();
        if (text.StartsWith("loop:", StringComparison.Ordinal) && int.TryParse(text.AsSpan(5), out int lid))
        {
            address = Loopback(lid);
            return true;
        }
        if (text.StartsWith("id:", StringComparison.Ordinal) && ulong.TryParse(text.AsSpan(3), out ulong id))
        {
            address = FromId(id);
            return true;
        }
        if (IPEndPoint.TryParse(text, out var ep) && (text.Contains('.') || text.Contains('[') || text.Count(c => c == ':') > 1))
        {
            address = FromEndPoint(ep);
            return true;
        }
        int colon = text.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(text.AsSpan(colon + 1), out int port))
            return false;
        try
        {
            var addrs = Dns.GetHostAddresses(text[..colon]);
            var pick = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addrs.FirstOrDefault();
            if (pick == null)
                return false;
            address = FromIP(pick, port);
            return true;
        }
        catch (SocketException) { return false; }
    }

    public IPAddress ToIPAddress()
    {
        Span<byte> b = stackalloc byte[16];
        switch (Kind)
        {
            case NetAddressKind.IPv4:
                BinaryPrimitives.WriteUInt32BigEndian(b, (uint)Lo);
                return new IPAddress(b[..4]);
            case NetAddressKind.IPv6:
                BinaryPrimitives.WriteUInt64BigEndian(b, Hi);
                BinaryPrimitives.WriteUInt64BigEndian(b[8..], Lo);
                return new IPAddress(b, Scope);
            default:
                throw new InvalidOperationException($"{Kind} address has no IP");
        }
    }

    public IPEndPoint ToEndPoint() => new(ToIPAddress(), Port);

    public NetAddress WithPort(int port) => new(Kind, Hi, Lo, (ushort)port, Scope);

    public bool IsIP => Kind is NetAddressKind.IPv4 or NetAddressKind.IPv6;

    /// <summary>[net] Parses a socket address filled by <c>Socket.ReceiveFrom(Span, SocketFlags, SocketAddress)</c> without
    /// allocating. The port sits at bytes 2..3 and the IPv4 address at 4..7 (IPv6: 8..23, scope 24..27) on every platform
    /// (Windows/Linux: a 16-bit family first; BSD/macOS: a length byte then a family byte); the family comes from
    /// <see cref="SocketAddress.Family"/>, which decodes the platform's layout.</summary>
    internal static NetAddress FromSocketAddress(SocketAddress sa)
    {
        var b = sa.Buffer.Span;
        if (sa.Size < 8)
            return default;
        ushort port = BinaryPrimitives.ReadUInt16BigEndian(b[2..]);
        var family = sa.Family;
        if (family == AddressFamily.InterNetwork)
            return IPv4(BinaryPrimitives.ReadUInt32BigEndian(b[4..]), port);
        if (family == AddressFamily.InterNetworkV6 && sa.Size >= 24)
        {
            ulong hi = BinaryPrimitives.ReadUInt64BigEndian(b[8..]);
            ulong lo = BinaryPrimitives.ReadUInt64BigEndian(b[16..]);
            if (hi == 0 && (lo >> 32) == 0xFFFF)
                return IPv4((uint)lo, port);   // IPv4-mapped (dual-mode socket)
            uint scope = sa.Size >= 28 ? BinaryPrimitives.ReadUInt32LittleEndian(b[24..]) : 0;
            return IPv6(hi, lo, port, scope);
        }
        return default;
    }

    public bool Equals(NetAddress o) => Kind == o.Kind && Lo == o.Lo && Hi == o.Hi && Port == o.Port && Scope == o.Scope;
    public override bool Equals(object? obj) => obj is NetAddress o && Equals(o);
    public override int GetHashCode() => HashCode.Combine(Kind, Hi, Lo, Port, Scope);
    public static bool operator ==(NetAddress a, NetAddress b) => a.Equals(b);
    public static bool operator !=(NetAddress a, NetAddress b) => !a.Equals(b);

    public override string ToString() => Kind switch
    {
        NetAddressKind.IPv4 => $"{ToIPAddress()}:{Port}",
        NetAddressKind.IPv6 => $"[{ToIPAddress()}]:{Port}",
        NetAddressKind.Loopback => $"loop:{Lo}",
        NetAddressKind.Id => Port == 0 ? $"id:{Lo}" : $"id:{Lo}/{Port}",
        _ => "none",
    };
}
