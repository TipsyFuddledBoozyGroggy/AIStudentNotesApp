using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.RateLimiting;
using Tether.Ai;
using Tether.Courses;
using Tether.Host;
using Tether.Identity;
using Tether.Lectures;
using Tether.Syllabus;
using Tether.Docs;
using Tether.SharedKernel;
using Tether.SharedKernel.Http;
using Tether.SharedKernel.Persistence;
using Tether.SharedKernel.Security;
using Tether.Transcript;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.WebHost.ConfigureKestrel(o =>
{
    o.Limits.MaxRequestBodySize = 64 * 1024; // SEC-034
    o.AddServerHeader = false;
});

// F-08 / B1-02: framework categories that can carry student data are switched off IN CODE, so an operator raising
// Logging:LogLevel:* (or an environment variable) can never turn them back on. Code filters are added after configuration
// rules and win on equal specificity; the log canary (LogPipelineCanaryTests) forces every category to Trace and proves it.
//  - ExceptionHandlerMiddleware, EF Update: log the exception object (row values, SQL detail inside it) at Error.
//  - EF Database.Command, EF Query, Npgsql.Command: SQL text and, if ever enabled, parameter values / expression constants.
//  - Hosting.Diagnostics: "Request starting ... GET /path?query" carries the full URL, so a token or text in a query string.
//  - Routing / Http logging: Debug records echo the raw request path of unmatched (attacker-chosen) routes.
//  - Npgsql.Exception / Npgsql.Connection: with "Include Error Detail" the PostgresException detail echoes the failing row.
// EF sensitive-data logging and detailed errors must never be switched on (guarded by a source-scan architecture test).
foreach (var category in new[]
{
    "Microsoft.AspNetCore.Diagnostics.ExceptionHandlerMiddleware", "Microsoft.AspNetCore.Hosting.Diagnostics",
    "Microsoft.EntityFrameworkCore.Update", "Microsoft.EntityFrameworkCore.Database.Command", "Microsoft.EntityFrameworkCore.Query",
    "Npgsql.Command", "Npgsql.Exception", "Npgsql.Connection",
})
    builder.Logging.AddFilter(category, LogLevel.None);
builder.Logging.AddFilter("Microsoft.AspNetCore.Routing", LogLevel.Warning);
builder.Logging.AddFilter("Npgsql", LogLevel.Warning);
// ADR-022: the Google sign-in client logs request URIs at Information; its requests carry codes in the body and nothing useful in the
// URI, but no Google traffic detail belongs in the logs at all.
builder.Logging.AddFilter("System.Net.Http.HttpClient.google-oidc", LogLevel.Warning);
builder.Services.AddSharedKernel();
builder.AddRootSecret(); // B1-11: fails startup outside Development without a valid Security:RootSecret; before any module that derives keys
builder.AddIdentityModule(); // fails startup if dev login is enabled outside Development
builder.AddCoursesModule();
builder.AddLecturesModule();
builder.AddTranscriptModule();
builder.AddAiModule(); // mock provider only; refuses to start with anything else
builder.AddSyllabusModule(); // mock extractor and mock calendar only; refuses to start with anything else
builder.AddDocsModule(); // Demo Doc export (mock only); refuses to start with any other provider

var allowedOrigins = builder.Configuration.GetSection("Security:AllowedOrigins").Get<string[]>() ?? [];
builder.Services.AddSingleton(new OriginPolicy(allowedOrigins));

// F-03: X-Forwarded-For is honoured ONLY from explicitly listed proxies. With none configured the middleware is not
// added at all, so a client can never choose its own IP. The scheme is never taken from a header.
// LD-2026-11-28 (GLS-01): in Azure, infra/main.bicep lists the private IPv4 ranges. Azure's public ingress APPENDS the real client address
// as the last X-Forwarded-For entry and keeps whatever the client sent to its left (measured, ADR-022 R6), and the API has internal ingress
// only, so its connecting peer is always inside the environment. ForwardLimit 1 below takes exactly that last entry and nothing to its left.
// Safe only while the API has no public ingress. Two checks, each limited to what it reads: infra/scripts/release-guard.sh refuses, before a
// deploy and in CI, a main.bicep whose text gives a trusting container app anything but a literal internal ingress (its header lists the
// rules); after a deploy, infra/scripts/smoke.sh reads the live API app from Azure and fails the run unless its ingress `external` (and every additional port's) is false.
var trustedProxies = builder.Configuration.GetSection("Security:TrustedProxies").Get<string[]>() ?? [];
var trustedNetworks = builder.Configuration.GetSection("Security:TrustedProxyNetworks").Get<string[]>() ?? [];
var (parsedProxies, parsedNetworks) = EdgeConfig.ParseTrustedProxies(trustedProxies, trustedNetworks); // M1R-N01: refuses 0.0.0.0/0 and friends
var trustedForwarders = new TrustedForwarders(parsedProxies, parsedNetworks);
var useForwardedHeaders = !trustedForwarders.IsEmpty;
EdgeConfig.EnsureAllowedHosts(builder.Configuration["AllowedHosts"], builder.Environment.IsDevelopment()); // M1R-N02
EdgeConfig.EnsureNoFrameworkForwarding(builder.Configuration["FORWARDEDHEADERS_ENABLED"]); // GLS-01 review: the framework switch trusts every peer
if (useForwardedHeaders)
{
    builder.Services.Configure<ForwardedHeadersOptions>(o =>
    {
        // X-Forwarded-For only (LD-2026-11-28 covers that header). X-Forwarded-Proto is not trusted: nothing needs the scheme (cookies are Secure
        // and HSTS is sent outside Development whatever the scheme), so a client-chosen value can change nothing. Pinned by a test.
        o.ForwardedHeaders = ForwardedHeaders.XForwardedFor;
        o.ForwardLimit = 1; // the nearest trusted hop only: the last entry, nothing to its left (pinned by a test that fails with 2)
        o.KnownProxies.Clear();
        o.KnownIPNetworks.Clear(); // drops the implicit loopback trust
        foreach (var p in parsedProxies) o.KnownProxies.Add(p);
        foreach (var n in parsedNetworks) o.KnownIPNetworks.Add(n);
    });
}

// F-03 / SEC-036. Budgets are per minute and configurable (RateLimiting:*).
//  - authenticated callers: per user (ApiPermitPerMinute) plus a stricter bucket for unsafe methods (WritePermitPerMinute)
//  - anonymous callers: per client IP (AnonymousPermitPerMinute). "Client IP" is the connecting peer, or the last X-Forwarded-For entry when
//    the peer is a trusted proxy (see above); without trusted networks in Azure every caller is one address and shares one bucket.
//  - health probes (/health/*): their own per-IP bucket of the same size, so a flood of anonymous traffic from the probe's address can never
//    get the readiness or liveness probe answered 429. The web app's proxy CAN reach /health through dot segments (/api/%2e%2e/health/live,
//    review finding F4), so HealthGate below answers 404 to any health request that carries a forwarded header.
//  - "auth" policy on login: per client IP (AuthPermitPerMinute)
var limits = builder.Configuration.GetSection("RateLimiting");
var authPermits = limits.GetValue("AuthPermitPerMinute", 10);
var apiPermits = limits.GetValue("ApiPermitPerMinute", 120);
var writePermits = limits.GetValue("WritePermitPerMinute", 30);
var anonPermits = limits.GetValue("AnonymousPermitPerMinute", 60);
// N-03: Pause and Stop (consent reversal, ADR-019b) are exempt from the budgets above but not from every limit. They get their own
// generous per-user bucket: far more than a student ever needs, so write/api exhaustion can never lock them out, yet finite.
var reversalPermits = limits.GetValue("ConsentReversalPermitPerMinute", 600);
// N-05: every permit must be positive, and anything above the shipped default outside Development is logged at startup.
(string Key, int Value, int Default)[] permitDefaults =
[
    ("AuthPermitPerMinute", authPermits, 10), ("ApiPermitPerMinute", apiPermits, 120), ("WritePermitPerMinute", writePermits, 30),
    ("AnonymousPermitPerMinute", anonPermits, 60), ("ConsentReversalPermitPerMinute", reversalPermits, 600),
    ("AudioTicketPermitPerMinute", limits.GetValue("AudioTicketPermitPerMinute", 6), 6),
    // ADR-022 sign-in buckets (their own limiter in the Identity module; listed here for the same N-05 warning).
    .. IdentityModule.SignInRateLimitDefaults.Select(d => (d.Key["RateLimiting:".Length..], limits.GetValue(d.Key["RateLimiting:".Length..], d.Default), d.Default)),
    // account.v1 section 5: the erasure and export buckets (their own per-user buckets, never the write or consent-reversal ones).
    .. IdentityModule.AccountRateLimitDefaults.Select(d => (d.Key["RateLimiting:".Length..], limits.GetValue(d.Key["RateLimiting:".Length..], d.Default), d.Default)),
];
foreach (var p in permitDefaults)
    if (p.Value <= 0) throw new InvalidOperationException($"RateLimiting:{p.Key} must be a positive number (was {p.Value}).");
static FixedWindowRateLimiterOptions PerMinute(int permits) =>
    new() { PermitLimit = permits, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 };
// SignalR negotiate is a POST that changes nothing. Reconnect attempts (two per page) must not spend the write budget, or a
// network blip would leave the student's own Pause/Stop/Resume answered 429. It still counts against the general per-user
// bucket, the hub's per-user connection cap and its own Origin and cookie checks.
static bool IsHubNegotiate(HttpContext ctx) =>
    ctx.Request.Path.StartsWithSegments("/hubs") && ctx.Request.Path.Value!.EndsWith("/negotiate", StringComparison.OrdinalIgnoreCase);
// ADR-019b: consent must stay reversible, so a signed-in user's Pause and Stop are never answered 429 by the general or write
// budgets (the E2E flake: a Stop refused with 429 left the lecture "Not recording" but not stopped). The routes carry
// ConsentReversalMetadata (SessionEndpoints); they still need the session cookie and a matching Origin and are counted in the
// separate per-user "rev:" bucket (ConsentReversalPermitPerMinute), so the exemption is wide but not unlimited (N-03).
static bool IsConsentReversal(HttpContext ctx) => ctx.IsConsentReversal();
// ADR-022 R6, GLS-01: the two Google sign-in routes have their own buckets inside the Identity module (SignInLimiter: per client and global for
// starts, global and per binder for valid callbacks, one small bucket for every other callback), sized for sign-in rather than for page traffic.
static bool IsGoogleSignIn(HttpContext ctx) => IdentityModule.IsGoogleSignInRoute(ctx);
static bool IsHealthProbe(HttpContext ctx) => ctx.Request.Path.StartsWithSegments("/health");
static string? UserKey(HttpContext ctx) =>
    ctx.User.Identity?.IsAuthenticated == true ? ctx.User.FindFirstValue(ClaimTypes.NameIdentifier) : null;
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = 429;
    o.GlobalLimiter = PartitionedRateLimiter.CreateChained(
        PartitionedRateLimiter.Create<HttpContext, string>(ctx => IsHealthProbe(ctx)
            ? RateLimitPartition.GetFixedWindowLimiter("h:" + ClientIpKey.For(ctx.Connection.RemoteIpAddress), _ => PerMinute(anonPermits))
            : IsGoogleSignIn(ctx) ? RateLimitPartition.GetNoLimiter("signin") : UserKey(ctx) is { } uid
            ? (ctx.SeparateRateBucket() is { } sep
                // API_CONTRACTS_P2 section 11 (R2-14): syllabus routes have their own per-user buckets, never the shared ones.
                ? RateLimitPartition.GetFixedWindowLimiter("sx:" + sep.Bucket + ":" + uid, _ => PerMinute(sep.PermitsPerMinute))
                : IsConsentReversal(ctx)
                    ? RateLimitPartition.GetFixedWindowLimiter("rev:" + uid, _ => PerMinute(reversalPermits))
                    : RateLimitPartition.GetFixedWindowLimiter("u:" + uid, _ => PerMinute(apiPermits)))
            : RateLimitPartition.GetFixedWindowLimiter("ip:" + ClientIpKey.For(ctx.Connection.RemoteIpAddress),
                _ => PerMinute(anonPermits))),
        PartitionedRateLimiter.Create<HttpContext, string>(ctx => UserKey(ctx) is { } uid && !HttpMethods.IsGet(ctx.Request.Method)
            && !HttpMethods.IsHead(ctx.Request.Method) && !HttpMethods.IsOptions(ctx.Request.Method) && !IsHubNegotiate(ctx) && !IsConsentReversal(ctx) && ctx.SeparateRateBucket() is null && !IsGoogleSignIn(ctx)
            ? RateLimitPartition.GetFixedWindowLimiter("w:" + uid, _ => PerMinute(writePermits))
            : RateLimitPartition.GetNoLimiter("none")));
    o.AddPolicy("auth", ctx => RateLimitPartition.GetFixedWindowLimiter(
        ClientIpKey.For(ctx.Connection.RemoteIpAddress), _ => PerMinute(authPermits)));
    o.OnRejected = async (ctx, ct) =>
    {
        ctx.HttpContext.Response.Headers.RetryAfter = "60";
        await Problems.ForStatus(429).ExecuteAsync(ctx.HttpContext);
    };
});

builder.Services.AddHealthChecks().AddCheck<PostgresReadyCheck>("postgres", tags: ["ready"]);
// ADR-022 R6: the shape of the forwarded-header chain (on by default outside Development; counts, classes and range names only). Since
// LD-2026-11-28 it also says whether the connecting peer was a trusted proxy, which is how a deploy shows the GLS-01 fix took effect.
var forwardedChainLog = builder.Configuration.GetValue(ForwardedChainLog.EnabledKey, !builder.Environment.IsDevelopment());
builder.Services.AddSingleton(trustedForwarders);
builder.Services.AddSingleton<HealthGate>();
if (forwardedChainLog) builder.Services.AddSingleton<ForwardedChainLog>();

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    var raised = permitDefaults.Where(p => p.Value > p.Default).Select(p => $"RateLimiting:{p.Key}={p.Value} (default {p.Default})").ToList();
    if (raised.Count > 0)
        app.Logger.LogWarning("RateLimiting overrides above the shipped defaults outside Development: {Overrides}. The raised values belong in the dev overlay only.", string.Join(", ", raised));
    // GLS-01: not a startup refusal. A host that clients reach directly needs no trusted proxy, and the local Production rehearsal stack
    // (docker-compose.poc-prod.yml) must not trust one, because its TLS front does not append the client address the way Azure's ingress does.
    // Without trusted networks behind a proxy, every caller has the proxy's (internal) address: the anonymous bucket is one shared bucket and
    // the per-client sign-in start budget does not apply (ClientIpKey.ForClientBudget), so sign-in starts fall back to the global budget only.
    if (!useForwardedHeaders)
        app.Logger.LogWarning("No trusted proxy is configured (Security:TrustedProxyNetworks). Behind a proxy every caller then shares the proxy's address: the anonymous per-IP bucket is shared and sign-in starts have no per-client budget (GLS-01).");
}
foreach (var warning in app.Services.GetRequiredService<Tether.SharedKernel.Security.DerivedKeys>().Warnings)
    app.Logger.LogWarning("{Warning}", warning);

// Before the forwarded-headers middleware, so it sees the chain exactly as it arrived.
if (forwardedChainLog)
{
    var chain = app.Services.GetRequiredService<ForwardedChainLog>();
    app.Use((ctx, next) => { chain.Observe(ctx); return next(ctx); });
}
if (useForwardedHeaders) app.UseForwardedHeaders();

// F-06: registered first and applied in OnStarting, so the headers are present on every response, including
// 500 problem responses (the exception handler clears headers when it re-executes) and 429/401 short-circuits.
app.Use((ctx, next) =>
{
    ctx.Response.OnStarting(() =>
    {
        var h = ctx.Response.Headers;
        h.XContentTypeOptions = "nosniff";
        h["Referrer-Policy"] = "no-referrer";
        h["Content-Security-Policy"] = "default-src 'none'; frame-ancestors 'none'";
        h["Permissions-Policy"] = "microphone=(self), camera=(), geolocation=(), payment=()";
        h.CacheControl = "no-store";
        // M1R-N02: not conditional on Request.IsHttps. Behind a TLS terminator the app sees http, and the scheme is only as trustworthy as the
        // forwarded-header config. Browsers ignore HSTS received over plain http, so sending it always is harmless and cannot be switched off by a client.
        if (!app.Environment.IsDevelopment())
            h.StrictTransportSecurity = "max-age=31536000; includeSubDomains";
        return Task.CompletedTask;
    });
    return next();
});

app.UseExceptionHandler(errorApp => errorApp.Run(async ctx =>
{
    var ex = ctx.Features.Get<IExceptionHandlerFeature>()?.Error;
    IResult result;
    switch (ex)
    {
        case BadHttpRequestException b:
            result = b.StatusCode == 413 ? Problems.ForStatus(413) : Problems.ForStatus(400);
            break;
        case JsonException:
            result = Problems.ForStatus(400);
            break;
        case DbUpdateConcurrencyException:
            result = Problems.ConcurrencyConflict();
            break;
        default:
            // F-08: exception type and trace id ONLY. Never pass the exception object: DB exceptions embed row values
            // ("Failing row contains ...") and parse errors can echo request content. Framework loggers that would
            // log the exception themselves are silenced via the filters near the top of this file.
            ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Unhandled")
                .LogError("Unhandled exception of type {ExceptionType} for trace {TraceId}",
                    ex?.GetType().FullName ?? "unknown", ctx.TraceIdentifier);
            result = new ApiProblemResult(500, "internal_error", "Something went wrong on our side.");
            break;
    }
    await result.ExecuteAsync(ctx);
}));
app.UseStatusCodePages(ctx => Problems.ForStatus(ctx.HttpContext.Response.StatusCode).ExecuteAsync(ctx.HttpContext));

// GLS-01 review F4 and R1: /health/* only for requests without X-Forwarded-For or X-Original-For (HealthGate; headers only, any address).
// After the forwarded-headers middleware, which turns a used X-Forwarded-For into X-Original-For; after the status-code pages, so the 404 has
// the same problem body as any unknown route.
var healthGate = app.Services.GetRequiredService<HealthGate>();
app.Use((ctx, next) =>
{
    if (IsHealthProbe(ctx) && !healthGate.Allow(ctx)) { ctx.Response.StatusCode = 404; return Task.CompletedTask; }
    return next(ctx);
});


// SEC-031 / SEC-030: state-changing requests must come from an allow-listed Origin.
app.UseMiddleware<OriginCheckMiddleware>();
app.UseMiddleware<RealtimeOriginMiddleware>(); // F-04: GET upgrades of the hub and audio socket too
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });

app.UseRouting();
app.UseAuthentication(); // before the limiter so it can key on the user
app.UseRateLimiter();
app.UseAuthorization();

app.MapHealthChecks("/health/live", new() { Predicate = _ => false }).AllowAnonymous();
app.MapHealthChecks("/health/ready", new() { Predicate = r => r.Tags.Contains("ready") }).AllowAnonymous();

var api = app.MapGroup("/api/v1");
api.MapIdentityEndpoints(app.Services);
api.MapCoursesEndpoints();
api.MapLecturesEndpoints();
api.MapTranscriptEndpoints();
api.MapAiEndpoints();
api.MapSyllabusEndpoints();
api.MapDocsEndpoints();
app.MapRealtimeEndpoints();

if (app.Environment.IsDevelopment() || app.Configuration.GetValue<bool>("Database:MigrateOnStartup"))
{
    await app.Services.MigrateIdentityAsync();
    await app.Services.MigrateCoursesAsync();
    await app.Services.MigrateLecturesAsync();
    await app.Services.MigrateTranscriptAsync(); // after Lectures: FKs to lectures.lecture_sessions
    await app.Services.MigrateAiAsync(); // after Lectures and Identity: FKs to lectures.lecture_sessions and identity.users
    await app.Services.MigrateSyllabusAsync(); // after Identity and Courses: FKs to courses.courses and identity.users
    await app.Services.MigrateDocsAsync(); // after Identity and Lectures: FKs to lectures.lecture_sessions and identity.users
    await app.Services.SeedDevUsersAsync(); // no-op unless Development and dev login enabled
}
// ADR-022 R3/R8: outside Development, revoke the sessions of dev-login users and of people no longer on the invite list (counts only).
await app.Services.RunIdentityStartupActionsAsync();

app.Run();

public partial class Program;
