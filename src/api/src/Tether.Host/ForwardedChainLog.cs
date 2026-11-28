using System.Net;
using System.Net.Sockets;
using Tether.SharedKernel.Http;

namespace Tether.Host;

/// <summary>
/// ADR-022 R6 measurement: what the forwarded-header chain in front of the API LOOKS like. It let the Lead rule on which hop to trust
/// (LD-2026-11-28), and now shows that the ruling holds on each deploy. Logged for the first <see cref="StartupSamples"/> non-health requests
/// after start, then at most once per <see cref="Interval"/>. Only the SHAPE is logged: how many X-Forwarded-For entries there are and, for
/// each, whether it is private or public and IPv4 or IPv6 (or unparsable); the same for the connecting peer, plus the name of the internal
/// range it is in (for example "100.64.0.0/10", or "public") and whether it is a trusted proxy (<see cref="TrustedForwarders"/>); and whether
/// X-Forwarded-Proto and X-Forwarded-Host are present. Never an address, a host name or a header value. On by default outside Development
/// (<c>Diagnostics:ForwardedChainLog:Enabled</c>); it reads headers only and changes nothing about how the request is handled.
/// </summary>
internal sealed class ForwardedChainLog(TimeProvider clock, ILogger<ForwardedChainLog> logger, TrustedForwarders trusted)
{
    public const string EnabledKey = "Diagnostics:ForwardedChainLog:Enabled";
    public const int StartupSamples = 20;
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);
    public const int MaxEntries = 16;

    private readonly Lock _gate = new();
    private int _samples;
    private DateTimeOffset _nextAt = DateTimeOffset.MinValue;

    /// <summary>True for the first 20 calls, then once per hour.</summary>
    public bool ShouldLog()
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            if (_samples < StartupSamples)
            {
                _samples++;
                if (_samples == StartupSamples) _nextAt = now + Interval;
                return true;
            }
            if (now < _nextAt) return false;
            _nextAt = now + Interval;
            return true;
        }
    }

    public void Observe(HttpContext ctx)
    {
        if (ctx.Request.Path.StartsWithSegments("/health") || !ShouldLog()) return;
        var entries = ctx.Request.Headers["X-Forwarded-For"]
            .SelectMany(v => (v ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .ToList();
        var shape = string.Join(",", entries.Take(MaxEntries).Select(Classify)) + (entries.Count > MaxEntries ? ",..." : "");
        var peer = ctx.Connection.RemoteIpAddress;
        logger.LogInformation(
            "Forwarded chain (ADR-022 R6 measurement): {EntryCount} X-Forwarded-For entries [{Shape}]; connecting peer {Peer}, range {PeerRange}, trusted proxy: {PeerTrusted}; X-Forwarded-Proto present: {HasProto}; X-Forwarded-Host present: {HasHost}",
            entries.Count, shape, Classify(peer), peer is null ? "none" : ClientIpKey.InternalRange(peer) ?? "public", trusted.Contains(peer),
            ctx.Request.Headers.ContainsKey("X-Forwarded-Proto"), ctx.Request.Headers.ContainsKey("X-Forwarded-Host"));
    }

    /// <summary>"private-v4", "public-v6", ... or "unparsable". Ports and brackets are accepted ("1.2.3.4:5678", "[2001:db8::1]:443").</summary>
    internal static string Classify(string raw)
    {
        var s = raw.Trim();
        if (IPAddress.TryParse(s, out var ip)) return Classify(ip);
        return IPEndPoint.TryParse(s, out var ep) ? Classify(ep.Address) : "unparsable";
    }

    /// <summary>Private means <see cref="ClientIpKey.InternalRange"/> names a range: the same rule decides who gets a per-client sign-in budget.</summary>
    internal static string Classify(IPAddress? ip)
    {
        if (ip is null) return "none";
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        var family = ip.AddressFamily == AddressFamily.InterNetwork ? "v4" : "v6";
        return (ClientIpKey.InternalRange(ip) is null ? "public-" : "private-") + family;
    }
}
