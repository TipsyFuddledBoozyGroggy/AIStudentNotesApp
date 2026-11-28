using Tether.SharedKernel.Http;

namespace Tether.Host;

/// <summary>
/// GLS-01 review finding F4: <c>/health/*</c> is for the platform's own probes. The web app's proxy only forwards /api, /hubs and /ingest, but
/// dot segments (<c>/api/%2e%2e/health/live</c>) reached the API as <c>/health/live</c>. The decision rests on the HEADERS ONLY (Lead ruling
/// R1, second-pass review): a health request is answered when it carries neither X-Forwarded-For nor X-Original-For, whatever its address.
/// <list type="bullet">
/// <item>In Azure everything from outside arrives through the public ingress, which always appends an X-Forwarded-For entry, and the web
/// proxy passes it on; once the forwarded-headers middleware has used it, X-Original-For is set instead. So an outside request always
/// carries one of the two.</item>
/// <item>The platform's probes target the container port with only the headers the template configures (Host). Their source address was
/// never measured, and an address test could refuse every probe (the revision would never become ready), so the address is not tested.</item>
/// <item>The local rehearsal's TLS front appends X-Forwarded-For too (infra/local/tls-proxy.mjs), as Azure's ingress does. The built web
/// image does NOT add one when it proxies.</item>
/// </list>
/// A refused request is answered 404, as an unknown route would be, and a warning is logged at most once an hour. The first ALLOWED health
/// request after start logs the range name of its address (<see cref="ClientIpKey.InternalRange"/> or "public"), so the probe source gets
/// measured. Shapes only, never an address.
/// </summary>
internal sealed class HealthGate(TimeProvider clock, ILogger<HealthGate> logger)
{
    public static readonly TimeSpan WarningInterval = TimeSpan.FromHours(1);
    private readonly Lock _gate = new();
    private DateTimeOffset _nextAt = DateTimeOffset.MinValue;
    private int _firstAllowedLogged;

    public static bool IsInside(HttpContext ctx) =>
        !ctx.Request.Headers.ContainsKey("X-Forwarded-For") && !ctx.Request.Headers.ContainsKey("X-Original-For");

    private static string Range(HttpContext ctx) =>
        ctx.Connection.RemoteIpAddress is null ? "none" : ClientIpKey.InternalRange(ctx.Connection.RemoteIpAddress) ?? "public";

    public bool Allow(HttpContext ctx)
    {
        if (IsInside(ctx))
        {
            if (Interlocked.Exchange(ref _firstAllowedLogged, 1) == 0)
                logger.LogInformation("First health request since start answered (probe source measurement, GLS-01): client address range {Range}.", Range(ctx));
            return true;
        }
        bool log;
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            log = now >= _nextAt;
            if (log) _nextAt = now + WarningInterval;
        }
        if (log)
            logger.LogWarning(
                "A /health request was answered 404 because it carried a forwarded header, so it came through a proxy (client address range {Range}, X-Forwarded-For present: {HasForwardedFor}, X-Original-For present: {HasOriginalFor}). The platform's probes send no such header; if they start failing, this is why.",
                Range(ctx), ctx.Request.Headers.ContainsKey("X-Forwarded-For"), ctx.Request.Headers.ContainsKey("X-Original-For"));
        return false;
    }
}
