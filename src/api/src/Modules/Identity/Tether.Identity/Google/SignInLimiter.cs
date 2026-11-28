using System.Threading.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Tether.SharedKernel.Http;

namespace Tether.Identity.Google;

/// <summary>
/// Sign-in budgets (auth.v1 section 8, ADR-022 R6, GLS-01). The two Google routes are exempt from the host's per-IP anonymous bucket and use
/// these instead.
/// <list type="bullet">
/// <item>Start: a per-client bucket (keyed by <see cref="ClientIpKey.ForClientBudget"/>: IPv4 per address, IPv6 per /64), then a global bucket,
/// then a per-binder bucket when the browser already carries a binder cookie. The per-client permit comes FIRST, so a client that has spent its
/// own budget is refused there and cannot drain the global one (GLS-01). A start whose address is internal (no usable forwarded address) is
/// keyed by <see cref="StartClientKey"/>:
/// <list type="bullet">
/// <item>trusted proxies configured (Azure): every such start shares ONE bucket of the per-client size (<see cref="SharedInternalKey"/>), and a
/// warning is logged at most once an hour. In Azure that only happens if the forwarded-header chain changed (no X-Forwarded-For, an
/// unparsable or private last entry), so GLS-01 cannot come back silently as "global only" (review finding F1);</item>
/// <item>no trusted proxies (local stacks, tests): the global bucket only. Every caller has the same internal address there, and a
/// per-client budget would be a small global one.</item>
/// </list></item>
/// <item>Callback, VALID (the state row is live and the binder cookie matches it; only these go on to call Google): a global bucket, then a
/// per-binder bucket. Nothing a caller can forge reaches this budget: a random well-formed cookie with an unknown state is not valid.</item>
/// <item>Callback, INVALID (anything else: unknown, expired or consumed state, missing or mismatched binder): one small bucket of its own,
/// so a flood of forged callbacks can never starve real returns from Google.</item>
/// </list>
/// Partitions keyed by values a caller can choose (binder cookies) are only touched after the global permit, so their number is bounded by the
/// global budget, not by how many random cookie values a caller sends. Per-client partitions are keyed by the client address, which a caller
/// cannot choose: the API trusts only the last X-Forwarded-For entry, which Azure's ingress appends, and only from a private-range peer
/// (LD-2026-11-28, <c>Security:TrustedProxyNetworks</c> in infra/main.bicep).
/// </summary>
internal sealed class SignInLimiter : IDisposable
{
    public const string StartKey = "RateLimiting:AuthStartPermitPerMinute";
    public const string StartPerClientKey = "RateLimiting:AuthStartPerClientPermitPerMinute";
    public const string StartPerBinderKey = "RateLimiting:AuthStartPerBinderPermitPerMinute";
    public const string CallbackKey = "RateLimiting:AuthCallbackPermitPerMinute";
    public const string CallbackPerBinderKey = "RateLimiting:AuthCallbackPerBinderPermitPerMinute";
    public const string CallbackInvalidKey = "RateLimiting:AuthCallbackInvalidPermitPerMinute";

    /// <summary>
    /// The shipped defaults (also read by the host's N-05 "raised above the default" warning). Per client, 20 a minute: 20 people behind one
    /// campus address can all press "Sign in with Google" in the same minute, and the 21st is told to try again in a minute (Retry-After 60), not
    /// locked out. One client can then hold at most 20 x 10 minutes = 200 live state rows (cap 3,000), and using up the global 300 takes 15
    /// client addresses instead of one.
    /// </summary>
    public static readonly (string Key, int Default)[] Defaults =
    [
        (StartKey, 300), (StartPerClientKey, 20), (StartPerBinderKey, 10), (CallbackKey, 300), (CallbackPerBinderKey, 10), (CallbackInvalidKey, 30),
    ];

    /// <summary>The one per-client partition every address-less start shares when trusted proxies are configured. Cannot collide with a
    /// <see cref="ClientIpKey"/> key, which is always an address or an address/64.</summary>
    public const string SharedInternalKey = "internal";
    /// <summary>The "address-less starts" warning is logged at most this often.</summary>
    public static readonly TimeSpan WarningInterval = TimeSpan.FromHours(1);

    private readonly RateLimiter _start, _callback, _invalid;
    private readonly PartitionedRateLimiter<string> _startPerClient, _startPerBinder, _callbackPerBinder;
    private readonly int _startPerClientPermits;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly Lock _warnGate = new();
    private DateTimeOffset _nextWarningAt = DateTimeOffset.MinValue;

    /// <summary>True when <c>Security:TrustedProxies</c> or <c>Security:TrustedProxyNetworks</c> has an entry (the host validates them).</summary>
    public bool TrustsProxies { get; }

    public SignInLimiter(IConfiguration config, TimeProvider clock, ILogger<SignInLimiter> logger)
    {
        _clock = clock;
        _logger = logger;
        TrustsProxies = (config.GetSection("Security:TrustedProxies").Get<string[]>()?.Length ?? 0)
            + (config.GetSection("Security:TrustedProxyNetworks").Get<string[]>()?.Length ?? 0) > 0;
        int Read(string key) => Permits(config, key, Defaults.First(d => d.Key == key).Default);
        _start = Window(Read(StartKey));
        _callback = Window(Read(CallbackKey));
        _invalid = Window(Read(CallbackInvalidKey));
        var startPerClient = _startPerClientPermits = Read(StartPerClientKey);
        var startPer = Read(StartPerBinderKey);
        var callbackPer = Read(CallbackPerBinderKey);
        _startPerClient = PartitionedRateLimiter.Create<string, string>(k => RateLimitPartition.GetFixedWindowLimiter(k, _ => Options(startPerClient)));
        _startPerBinder = PartitionedRateLimiter.Create<string, string>(k => RateLimitPartition.GetFixedWindowLimiter(k, _ => Options(startPer)));
        _callbackPerBinder = PartitionedRateLimiter.Create<string, string>(k => RateLimitPartition.GetFixedWindowLimiter(k, _ => Options(callbackPer)));
    }

    internal static int Permits(IConfiguration config, string key, int dflt)
    {
        var v = config.GetValue(key, dflt);
        if (v <= 0) throw new InvalidOperationException($"{key} must be a positive number (was {v}).");
        return v;
    }

    private static FixedWindowRateLimiterOptions Options(int permits) =>
        new() { PermitLimit = permits, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true };

    private static FixedWindowRateLimiter Window(int permits) => new(Options(permits));

    /// <summary>
    /// The per-client key for a start from <paramref name="address"/> (the address after the forwarded-headers middleware): its
    /// <see cref="ClientIpKey.ForClientBudget"/> key; for an internal address <see cref="SharedInternalKey"/> plus a rate-limited warning when
    /// trusted proxies are configured, else null (global budget only). The warning carries shapes only, never an address.
    /// </summary>
    /// <param name="forwardedForLeft">Whether an X-Forwarded-For header is still on the request after the middleware (it removes what it used).</param>
    public string? StartClientKey(System.Net.IPAddress? address, bool forwardedForLeft)
    {
        var key = ClientIpKey.ForClientBudget(address);
        if (key is not null || !TrustsProxies) return key;
        if (ShouldWarn())
            _logger.LogWarning(
                "A Google sign-in start reached the API with an internal client address although trusted proxies are configured (address range {Range}, X-Forwarded-For left on the request: {ForwardedForLeft}). Such starts share one budget of {Permits} a minute. If this repeats, the forwarded-header chain in front of the API has changed (GLS-01).",
                ClientIpKey.InternalRange(address) ?? "none", forwardedForLeft, _startPerClientPermits);
        return SharedInternalKey;
    }

    private bool ShouldWarn()
    {
        lock (_warnGate)
        {
            var now = _clock.GetUtcNow();
            if (now < _nextWarningAt) return false;
            _nextWarningAt = now + WarningInterval;
            return true;
        }
    }

    /// <param name="clientKey">The caller's <see cref="StartClientKey"/> key, or null for the global budget only.</param>
    /// <param name="binderKey">Hex SHA-256 of a well-formed binder cookie, or null when the request carries none.</param>
    public bool TryStart(string? clientKey, string? binderKey)
    {
        if (clientKey is not null)
        {
            // Before the global permit (GLS-01): a client over its own budget is refused without spending the shared one.
            using var c = _startPerClient.AttemptAcquire(clientKey);
            if (!c.IsAcquired) return false;
        }
        return GlobalThenPerBinder(_start, _startPerBinder, binderKey);
    }

    /// <summary>A callback whose state row is live and whose binder matched it. <paramref name="binderKey"/> is that binder's hash.</summary>
    public bool TryValidCallback(string binderKey) => GlobalThenPerBinder(_callback, _callbackPerBinder, binderKey);

    /// <summary>Every other callback.</summary>
    public bool TryInvalidCallback()
    {
        using var lease = _invalid.AttemptAcquire();
        return lease.IsAcquired;
    }

    private static bool GlobalThenPerBinder(RateLimiter global, PartitionedRateLimiter<string> perBinder, string? binderKey)
    {
        using var g = global.AttemptAcquire();
        if (!g.IsAcquired) return false;
        if (binderKey is null) return true;
        using var p = perBinder.AttemptAcquire(binderKey);
        return p.IsAcquired;
    }

    public void Dispose()
    {
        _start.Dispose(); _callback.Dispose(); _invalid.Dispose(); _startPerClient.Dispose(); _startPerBinder.Dispose(); _callbackPerBinder.Dispose();
    }
}
