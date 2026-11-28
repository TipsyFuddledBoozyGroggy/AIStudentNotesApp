using System.Net;
using System.Net.Sockets;

namespace Tether.SharedKernel.Http;

/// <summary>
/// Rate-limit partition key for a client address (N-04). IPv4 is keyed per address; IPv6 per /64, because a single
/// subscriber is typically delegated a whole /64 and could otherwise mint unlimited buckets. Used by the host's anonymous
/// bucket and by the per-client sign-in start budget (GLS-01, auth.v1 section 8). The address is whatever
/// <c>HttpContext.Connection.RemoteIpAddress</c> holds after the forwarded-headers middleware, so it is only as real as the
/// <c>Security:TrustedProxyNetworks</c> configuration (LD-2026-11-28).
/// </summary>
public static class ClientIpKey
{
    public static string For(IPAddress? ip)
    {
        if (ip is null) return "unknown";
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily != AddressFamily.InterNetworkV6) return ip.ToString();
        Span<byte> b = stackalloc byte[16];
        ip.TryWriteBytes(b, out _);
        b[8..].Clear();
        return new IPAddress(b).ToString() + "/64";
    }

    /// <summary>IPv4 ranges that never identify an internet client: they are infrastructure (a proxy, a container network, a probe) or not a source at all.</summary>
    private static readonly IPNetwork[] InternalV4 =
    [
        IPNetwork.Parse("10.0.0.0/8"), IPNetwork.Parse("172.16.0.0/12"), IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("100.64.0.0/10"), // shared address space (carrier-grade NAT), used inside cloud networks
        IPNetwork.Parse("127.0.0.0/8"), IPNetwork.Parse("169.254.0.0/16"), IPNetwork.Parse("0.0.0.0/8"),
    ];

    /// <summary>
    /// The internal range <paramref name="ip"/> falls in, as CIDR text (for example "10.0.0.0/8", or "fc00::/7" for an IPv6 unique local
    /// address), or null for an address that can be an internet client. Range names only: never the address itself.
    /// </summary>
    public static string? InternalRange(IPAddress? ip)
    {
        if (ip is null) return null;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            foreach (var n in InternalV4) if (n.Contains(ip)) return n.ToString();
            return null;
        }
        if (IPAddress.IPv6Loopback.Equals(ip)) return "::1/128";
        if (IPAddress.IPv6None.Equals(ip)) return "::/128";
        if (ip.IsIPv6LinkLocal) return "fe80::/10";
        if (ip.IsIPv6SiteLocal) return "fec0::/10";
        if (ip.IsIPv6UniqueLocal) return "fc00::/7";
        return null;
    }

    /// <summary>
    /// The per-client budget key (GLS-01), or null when the address cannot stand for one client: missing, or internal (<see cref="InternalRange"/>).
    /// An internal address means the request reached the API without a usable forwarded address (no trusted networks configured, a peer outside
    /// them, no X-Forwarded-For, an unparsable or private last entry, a local stack). What such a caller gets is the sign-in limiter's decision
    /// (SignInLimiter.StartClientKey): one shared bucket when proxies are trusted, the global budget only when none are.
    /// </summary>
    public static string? ForClientBudget(IPAddress? ip) => ip is null || InternalRange(ip) is not null ? null : For(ip);
}
