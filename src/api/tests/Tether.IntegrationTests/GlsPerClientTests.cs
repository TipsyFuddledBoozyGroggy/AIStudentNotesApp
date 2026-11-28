using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tether.Host;
using Tether.Identity.Google;
using Tether.IntegrationTests.Infrastructure;
using Tether.SharedKernel.Http;

namespace Tether.IntegrationTests;

// GLS-01 (LD-2026-11-28): trust exactly one forwarded-header hop from a private-range peer, and give sign-in starts a per-client budget that
// is taken before the global one. Addresses are documentation ranges (192.0.2.0/24, 198.51.100.0/24, 203.0.113.0/24, 2001:db8::/32).

/// <summary>The trusted networks infra/main.bicep gives the API. <see cref="GlsBicepTests"/> keeps this list and the template in step.</summary>
public static class Gls01
{
    public static readonly string[] AzureNetworks = ["10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "100.64.0.0/10"];

    public static KeyValuePair<string, string?>[] TrustAzureNetworks() =>
        [.. AzureNetworks.Select((n, i) => new KeyValuePair<string, string?>($"Security:TrustedProxyNetworks:{i}", n))];

    public static HttpRequestMessage Start(string peer, string? xff)
    {
        var r = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/google/signin/start")
        {
            Content = new StringContent("{\"landing\":\"home\"}", Encoding.UTF8, "application/json"),
        };
        r.Headers.TryAddWithoutValidation("X-Test-Remote-Ip", peer);
        if (xff is not null) r.Headers.TryAddWithoutValidation("X-Forwarded-For", xff);
        return r;
    }

    public static HttpRequestMessage Get(string path, string peer, string? xff)
    {
        var r = new HttpRequestMessage(HttpMethod.Get, path);
        r.Headers.TryAddWithoutValidation("X-Test-Remote-Ip", peer);
        if (xff is not null) r.Headers.TryAddWithoutValidation("X-Forwarded-For", xff);
        return r;
    }
}

public class ClientBudgetKeyTests
{
    [Theory]
    [InlineData("10.1.2.3", "10.0.0.0/8")]
    [InlineData("172.31.255.1", "172.16.0.0/12")]
    [InlineData("192.168.0.1", "192.168.0.0/16")]
    [InlineData("100.100.0.7", "100.64.0.0/10")]
    [InlineData("127.0.0.1", "127.0.0.0/8")]
    [InlineData("169.254.169.254", "169.254.0.0/16")]
    [InlineData("0.1.2.3", "0.0.0.0/8")]
    [InlineData("::ffff:10.1.2.3", "10.0.0.0/8")]
    [InlineData("::1", "::1/128")]
    [InlineData("fe80::1", "fe80::/10")]
    [InlineData("fd12:3456::9", "fc00::/7")]
    public void Internal_addresses_name_their_range_and_get_no_per_client_key(string ip, string range)
    {
        Assert.Equal(range, ClientIpKey.InternalRange(IPAddress.Parse(ip)));
        Assert.Null(ClientIpKey.ForClientBudget(IPAddress.Parse(ip)));
    }

    [Theory]
    [InlineData("203.0.113.7", "203.0.113.7")]
    [InlineData("::ffff:203.0.113.7", "203.0.113.7")]
    [InlineData("172.32.0.1", "172.32.0.1")]   // just outside 172.16.0.0/12
    [InlineData("100.128.0.1", "100.128.0.1")] // just outside 100.64.0.0/10
    [InlineData("2001:db8:1:2:aaaa::1", "2001:db8:1:2::/64")]
    public void Public_addresses_are_keyed_like_the_anonymous_bucket(string ip, string key)
    {
        Assert.Null(ClientIpKey.InternalRange(IPAddress.Parse(ip)));
        Assert.Equal(key, ClientIpKey.ForClientBudget(IPAddress.Parse(ip)));
    }

    [Fact]
    public void A_missing_address_has_no_per_client_key() => Assert.Null(ClientIpKey.ForClientBudget(null));

    [Fact]
    public void Trusted_forwarders_match_ipv4_mapped_peers_like_the_middleware()
    {
        var (proxies, networks) = EdgeConfig.ParseTrustedProxies([], Gls01.AzureNetworks);
        var t = new TrustedForwarders(proxies, networks);
        Assert.True(t.Contains(IPAddress.Parse("100.100.1.2")));
        Assert.True(t.Contains(IPAddress.Parse("::ffff:10.0.0.9")));
        Assert.False(t.Contains(IPAddress.Parse("127.0.0.1")));
        Assert.False(t.Contains(IPAddress.Parse("169.254.1.1")));
        Assert.False(t.Contains(IPAddress.Parse("203.0.113.9")));
        Assert.False(t.Contains(null));
        Assert.True(new TrustedForwarders([], []).IsEmpty);
    }
}

public class SignInLimiterUnitTests
{
    private static SignInLimiter Limiter(params (string Key, string Value)[] settings) => Limiter(null, settings);

    private static SignInLimiter Limiter(ILogger<SignInLimiter>? logger, params (string Key, string Value)[] settings) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value))).Build(),
            Clock, logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<SignInLimiter>.Instance);

    private static readonly TestClock Clock = new();
    private const string Trust = "Security:TrustedProxyNetworks:0";

    [Fact]
    public void The_shipped_per_client_start_budget_is_20_a_minute()
    {
        Assert.Contains((SignInLimiter.StartPerClientKey, 20), SignInLimiter.Defaults);
        using var l = Limiter();
        Assert.Equal(20, Enumerable.Range(0, 30).Count(_ => l.TryStart("203.0.113.1", null)));
        Assert.True(l.TryStart("203.0.113.2", null));
    }

    [Fact]
    public void A_client_over_its_own_budget_does_not_spend_the_global_one()
    {
        using var l = Limiter((SignInLimiter.StartKey, "3"), (SignInLimiter.StartPerClientKey, "1"));
        Assert.True(l.TryStart("a", null));
        for (var i = 0; i < 50; i++) Assert.False(l.TryStart("a", null)); // refused by its own bucket; the global keeps 2
        Assert.True(l.TryStart("b", null));
        Assert.True(l.TryStart(null, null)); // no per-client key: global only
        Assert.False(l.TryStart("c", null)); // the global 3 is now spent, by three different callers
    }

    [Fact]
    public void Without_trusted_proxies_an_internal_address_has_no_per_client_key_and_gets_the_global_budget_only()
    {
        using var l = Limiter((SignInLimiter.StartKey, "5"), (SignInLimiter.StartPerClientKey, "1"));
        Assert.False(l.TrustsProxies);
        Assert.Null(l.StartClientKey(IPAddress.Parse("10.0.0.9"), forwardedForLeft: false));
        Assert.Null(l.StartClientKey(null, forwardedForLeft: false));
        Assert.Equal("203.0.113.9", l.StartClientKey(IPAddress.Parse("203.0.113.9"), forwardedForLeft: false));
        Assert.Equal(5, Enumerable.Range(0, 8).Count(_ => l.TryStart(null, null)));
    }

    [Fact]
    public void With_trusted_proxies_every_internal_address_shares_one_bucket_of_the_per_client_size_and_a_warning_is_logged_once_an_hour()
    {
        var logs = new LogCanaryTests.CapturingProvider();
        using var lf = LoggerFactory.Create(b => b.AddProvider(logs));
        using var l = Limiter(lf.CreateLogger<SignInLimiter>(), (Trust, "10.0.0.0/8"), (SignInLimiter.StartPerClientKey, "2"));
        Assert.True(l.TrustsProxies);
        string?[] keys = [
            l.StartClientKey(IPAddress.Parse("10.0.0.9"), forwardedForLeft: false),
            l.StartClientKey(IPAddress.Parse("100.100.1.1"), forwardedForLeft: true),
            l.StartClientKey(IPAddress.Parse("::1"), forwardedForLeft: false),
            l.StartClientKey(null, forwardedForLeft: false),
        ];
        Assert.All(keys, k => Assert.Equal(SignInLimiter.SharedInternalKey, k));
        Assert.Equal([true, true, false, false], keys.Select(k => l.TryStart(k, null)));
        Assert.Equal("203.0.113.9", l.StartClientKey(IPAddress.Parse("203.0.113.9"), forwardedForLeft: false)); // a real client is unaffected
        Assert.True(l.TryStart("203.0.113.9", null));

        var warning = Assert.Single(logs.Lines, x => x.Contains("internal client address although trusted proxies are configured", StringComparison.Ordinal));
        Assert.Contains("address range 10.0.0.0/8, X-Forwarded-For left on the request: False", warning);
        Assert.DoesNotContain("10.0.0.9", warning);
        Clock.Advance(SignInLimiter.WarningInterval);
        l.StartClientKey(IPAddress.Parse("10.0.0.9"), forwardedForLeft: false);
        Assert.Equal(2, logs.Lines.Count(x => x.Contains("internal client address although trusted proxies are configured", StringComparison.Ordinal)));
    }
}

/// <summary>The forwarded-chain log says whether the peer was trusted and which internal range it is in: the deploy-time evidence for GLS-01.</summary>
public class ForwardedChainTrustLogTests
{
    [Theory]
    [InlineData("100.100.3.4", "connecting peer private-v4, range 100.64.0.0/10, trusted proxy: True")]
    [InlineData("::ffff:10.2.3.4", "connecting peer private-v4, range 10.0.0.0/8, trusted proxy: True")]
    [InlineData("127.0.0.1", "connecting peer private-v4, range 127.0.0.0/8, trusted proxy: False")]
    [InlineData("203.0.113.8", "connecting peer public-v4, range public, trusted proxy: False")]
    public void The_peer_range_and_trust_are_logged_never_the_address(string peer, string expected)
    {
        var logs = new LogCanaryTests.CapturingProvider();
        using var lf = LoggerFactory.Create(b => b.AddProvider(logs));
        var (proxies, networks) = EdgeConfig.ParseTrustedProxies([], Gls01.AzureNetworks);
        var log = new ForwardedChainLog(new TestClock(), lf.CreateLogger<ForwardedChainLog>(), new TrustedForwarders(proxies, networks));
        var ctx = new DefaultHttpContext();
        ctx.Request.Path = "/api/v1/auth/methods";
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        ctx.Request.Headers["X-Forwarded-For"] = "203.0.113.99";
        log.Observe(ctx);
        var line = Assert.Single(logs.Lines);
        Assert.Contains(expected, line);
        var bare = peer.StartsWith("::ffff:", StringComparison.Ordinal) ? peer[7..] : peer;
        Assert.DoesNotContain(bare, line.Replace(expected, ""));
        Assert.DoesNotContain("203.0.113.99", line);
    }
}

/// <summary>Review R1: the health gate decides on headers only, and measures the probe source once per start (range name only).</summary>
public class HealthGateLogTests
{
    private static DefaultHttpContext Ctx(string? peer, string? xff = null)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Path = "/health/live";
        if (peer is not null) ctx.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        if (xff is not null) ctx.Request.Headers["X-Forwarded-For"] = xff;
        return ctx;
    }

    [Fact]
    public void The_first_allowed_request_logs_its_range_once_and_a_refusal_logs_a_warning_without_the_address()
    {
        var logs = new LogCanaryTests.CapturingProvider();
        using var lf = LoggerFactory.Create(b => b.AddProvider(logs));
        var gate = new HealthGate(new TestClock(), lf.CreateLogger<HealthGate>());
        Assert.True(gate.Allow(Ctx("192.0.2.5")));   // outside every internal range: still allowed
        Assert.True(gate.Allow(Ctx("10.1.2.3")));
        Assert.True(gate.Allow(Ctx(null)));
        Assert.False(gate.Allow(Ctx("10.1.2.3", "203.0.113.9")));
        var first = Assert.Single(logs.Lines, l => l.Contains("First health request since start", StringComparison.Ordinal));
        Assert.Contains("client address range public.", first);
        var refused = Assert.Single(logs.Lines, l => l.Contains("A /health request was answered 404", StringComparison.Ordinal));
        Assert.Contains("X-Forwarded-For present: True", refused);
        foreach (var a in new[] { "192.0.2.5", "10.1.2.3", "203.0.113.9" })
            Assert.DoesNotContain(logs.Lines, l => l.Contains(a, StringComparison.Ordinal));
    }
}

/// <summary>The four ranges in infra/main.bicep are what the tests trust, and the API's own validation accepts them (or the API would not start).</summary>
public class GlsBicepTests
{
    private static string MainBicep()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            var f = Path.Combine(d.FullName, "infra", "main.bicep");
            if (File.Exists(f)) return f;
        }
        throw new FileNotFoundException("infra/main.bicep not found above " + AppContext.BaseDirectory);
    }

    [Fact]
    public void The_template_trusts_exactly_the_tested_networks_and_the_api_accepts_them()
    {
        var text = File.ReadAllText(MainBicep());
        var found = Regex.Matches(text, @"\{ name: 'Security__TrustedProxyNetworks__(\d+)', value: '([^']+)' \}")
            .Select(m => (Index: int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), Network: m.Groups[2].Value))
            .OrderBy(x => x.Index).ToList();
        Assert.Equal(Enumerable.Range(0, Gls01.AzureNetworks.Length), found.Select(x => x.Index));
        Assert.Equal(Gls01.AzureNetworks, found.Select(x => x.Network));
        var (_, networks) = EdgeConfig.ParseTrustedProxies([], [.. found.Select(x => x.Network)]);
        Assert.Equal(4, networks.Length);
        Assert.DoesNotContain("Security__TrustedProxies__", text, StringComparison.OrdinalIgnoreCase);
    }
}

// ---------------------------------------------------------------------------------------------
// The host's anonymous bucket and the health probes, with the Azure trust configuration
// ---------------------------------------------------------------------------------------------
public sealed class AzureTrustAnonFactory : ApiFactory
{
    protected override IEnumerable<KeyValuePair<string, string?>> Settings =>
        [.. Gls01.TrustAzureNetworks(), new("RateLimiting:AnonymousPermitPerMinute", "3")];
}

public class AzureTrustAnonymousTests(AzureTrustAnonFactory f) : IClassFixture<AzureTrustAnonFactory>
{
    private async Task<List<HttpStatusCode>> Gets(string path, string peer, Func<int, string?> xff, int n = 4)
    {
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < n; i++) codes.Add((await f.NewClient().SendAsync(Gls01.Get(path, peer, xff(i)))).StatusCode);
        return codes;
    }

    [Fact]
    public async Task A_trusted_peer_is_limited_by_the_last_entry_and_a_fake_entry_to_its_left_changes_nothing()
    {
        // As Azure's ingress delivers it: whatever the client sent, then the real address. The fake differs on every request, and the
        // requests alternate between two proxy instances: only the real address can make them one bucket.
        var real = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++)
            real.Add((await f.NewClient().SendAsync(Gls01.Get("/api/v1/courses", i % 2 == 0 ? "10.20.30.40" : "100.100.0.5", $"198.51.100.{i + 1}, 203.0.113.70"))).StatusCode);
        Assert.Equal([false, false, false, true], real.Select(s => s == HttpStatusCode.TooManyRequests));
        // Two other real clients behind ONE proxy instance, sending the same fake entry, each have their own bucket.
        var b = await Gets("/api/v1/courses", "10.20.30.41", _ => "198.51.100.1, 203.0.113.71", n: 3);
        var c = await Gets("/api/v1/courses", "10.20.30.41", _ => "198.51.100.1, 203.0.113.72", n: 3);
        Assert.DoesNotContain(HttpStatusCode.TooManyRequests, b.Concat(c));
    }

    [Fact]
    public async Task An_untrusted_peer_cannot_choose_its_address_with_x_forwarded_for()
    {
        // A public peer is not a trusted proxy: its X-Forwarded-For is ignored, so new "addresses" do not buy new buckets.
        var r = await Gets("/api/v1/courses", "192.0.2.90", i => $"203.0.113.{100 + i}");
        Assert.Equal(HttpStatusCode.TooManyRequests, r[3]);
        // Loopback is not trusted either (only the four Azure ranges are).
        var lo = await Gets("/api/v1/courses", "127.0.0.1", i => $"203.0.113.{110 + i}");
        Assert.Equal(HttpStatusCode.TooManyRequests, lo[3]);
        // Nor is IPv6 loopback.
        var lo6 = await Gets("/api/v1/courses", "::1", i => $"203.0.113.{120 + i}");
        Assert.Equal(HttpStatusCode.TooManyRequests, lo6[3]);
    }

    [Fact]
    public async Task Exactly_one_hop_is_trusted_even_when_the_last_entry_is_itself_a_trusted_address()
    {
        // Review F2. The last entry is private and inside the trusted networks; with ForwardLimit 2 the middleware would go on to the entry to
        // its left and give each request its own bucket. With ForwardLimit 1 the client is 10.9.9.9 every time.
        var r = await Gets("/api/v1/courses", "10.20.30.60", i => $"203.0.113.{130 + i}, 10.9.9.9");
        Assert.Equal([false, false, false, true], r.Select(s => s == HttpStatusCode.TooManyRequests));
    }

    [Fact]
    public async Task An_ipv4_mapped_trusted_peer_goes_through_the_real_middleware_like_the_plain_address()
    {
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++)
            codes.Add((await f.NewClient().SendAsync(Gls01.Get("/api/v1/courses", i < 3 ? "::ffff:10.20.30.70" : "10.20.30.70", "203.0.113.140"))).StatusCode);
        Assert.Equal([false, false, false, true], codes.Select(s => s == HttpStatusCode.TooManyRequests));
        Assert.NotEqual(HttpStatusCode.TooManyRequests, (await f.NewClient().SendAsync(Gls01.Get("/api/v1/courses", "::ffff:10.20.30.70", "203.0.113.141"))).StatusCode);
    }

    [Fact]
    public async Task With_two_x_forwarded_for_lines_the_last_entry_of_the_last_line_counts()
    {
        for (var i = 0; i < 3; i++)
        {
            var req = Gls01.Get("/api/v1/courses", "10.20.30.80", $"203.0.113.150");
            req.Headers.TryAddWithoutValidation("X-Forwarded-For", $"198.51.100.{i + 1}, 203.0.113.151");
            Assert.NotEqual(HttpStatusCode.TooManyRequests, (await f.NewClient().SendAsync(req)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.TooManyRequests, (await f.NewClient().SendAsync(Gls01.Get("/api/v1/courses", "10.20.30.80", "203.0.113.151"))).StatusCode);
        Assert.NotEqual(HttpStatusCode.TooManyRequests, (await f.NewClient().SendAsync(Gls01.Get("/api/v1/courses", "10.20.30.80", "203.0.113.150"))).StatusCode);
    }

    [Fact]
    public async Task An_unparsable_last_entry_leaves_the_peer_as_the_client()
    {
        // The middleware stops at an entry it cannot parse; whatever is to its left is never reached.
        var r = await Gets("/api/v1/courses", "10.20.30.90", i => $"203.0.113.{160 + i}, not-an-address");
        Assert.Equal(HttpStatusCode.TooManyRequests, r[3]);
        Assert.NotEqual(HttpStatusCode.TooManyRequests, (await f.NewClient().SendAsync(Gls01.Get("/api/v1/courses", "10.20.30.91", "203.0.113.160"))).StatusCode);
    }

    [Fact]
    public async Task X_forwarded_proto_from_a_trusted_peer_does_not_change_the_scheme()
    {
        // Development issues the binder cookie Secure only when the request itself is https, so the cookie shows the scheme the API used.
        var req = Gls01.Start("10.20.30.95", "203.0.113.170");
        req.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
        var res = await f.NewClient().SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var binder = Assert.Single(res.Headers.GetValues("Set-Cookie"), c => c.StartsWith("cc.signin=", StringComparison.Ordinal));
        Assert.DoesNotContain("secure", binder, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("10.20.30.40", "203.0.113.180")]  // through the proxy, trusted: the client address is public
    [InlineData("10.20.30.40", "10.9.9.10")]      // through the proxy with a private last entry: still forwarded
    [InlineData("192.0.2.77", "10.1.1.1")]        // an untrusted peer: its header is ignored, but it was sent
    public async Task Health_is_404_when_a_forwarded_header_is_present(string peer, string? xff)
    {
        foreach (var path in new[] { "/health/live", "/health/ready" })
            await (await f.NewClient().SendAsync(Gls01.Get(path, peer, xff))).AssertProblemAsync(HttpStatusCode.NotFound, "not_found");
    }

    [Fact]
    public async Task Health_is_404_with_an_x_original_for_header_and_200_without_forwarded_headers_from_any_address()
    {
        var withOriginal = Gls01.Get("/health/live", "10.99.0.2", null);
        withOriginal.Headers.TryAddWithoutValidation("X-Original-For", "10.99.0.3:1234");
        Assert.Equal(HttpStatusCode.NotFound, (await f.NewClient().SendAsync(withOriginal)).StatusCode);
        // Review R1: the address is not tested. A probe from an address outside the internal ranges (192.0.2.0/24 is reserved in Azure
        // environments, for example) must still be answered.
        foreach (var peer in new[] { "10.99.0.2", "100.100.0.9", "127.0.0.1", "::1", "192.0.2.77", "203.0.113.250" })
            Assert.Equal(HttpStatusCode.OK, (await f.NewClient().SendAsync(Gls01.Get("/health/live", peer, null))).StatusCode);
    }

    [Fact]
    public async Task Health_probes_are_never_answered_429_because_anonymous_traffic_used_the_bucket()
    {
        // Probes reach the API without X-Forwarded-For, from an address inside the environment. Use that address's anonymous bucket up first.
        var anon = await Gets("/api/v1/courses", "10.99.0.1", _ => null);
        Assert.Equal(HttpStatusCode.TooManyRequests, anon[3]);
        foreach (var path in new[] { "/health/live", "/health/ready", "/health/live" })
            Assert.Equal(HttpStatusCode.OK, (await f.NewClient().SendAsync(Gls01.Get(path, "10.99.0.1", null))).StatusCode);
    }
}

// ---------------------------------------------------------------------------------------------
// Sign-in starts: per client before global
// ---------------------------------------------------------------------------------------------
public sealed class PerClientStartFactory : GoogleFactory
{
    public LogCanaryTests.CapturingProvider Logs { get; } = new();
    protected override IEnumerable<KeyValuePair<string, string?>> ExtraSettings =>
        [.. Gls01.TrustAzureNetworks(), new("RateLimiting:AuthStartPerClientPermitPerMinute", "3"), new("RateLimiting:AuthStartPermitPerMinute", "5")];
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(s => s.AddSingleton<ILoggerProvider>(Logs));
    }
}

public class PerClientStartTests(PerClientStartFactory f) : IClassFixture<PerClientStartFactory>
{
    [Fact]
    public async Task One_client_using_up_its_start_budget_is_refused_while_another_client_can_still_start()
    {
        // Client A: ten starts through the ingress, each with a different fake entry in front of its real address, alternating between two
        // proxy instances (so neither the fake entry nor the peer can be what keys the budget).
        var a = new List<HttpResponseMessage>();
        for (var i = 0; i < 10; i++) a.Add(await f.NewClient().SendAsync(Gls01.Start(i % 2 == 0 ? "10.20.30.40" : "100.100.7.8", $"192.0.2.{i + 1}, 203.0.113.50")));
        Assert.All(a.Take(3), r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        foreach (var r in a.Skip(3))
        {
            await r.AssertProblemAsync(HttpStatusCode.TooManyRequests, "rate_limited");
            Assert.Equal("60", r.Headers.RetryAfter?.ToString());
        }

        // Client B, through the SAME proxy instances as A, still starts: it has its own budget, and A's seven refusals did not spend the
        // global budget of 5.
        for (var i = 0; i < 2; i++)
            Assert.Equal(HttpStatusCode.OK, (await f.NewClient().SendAsync(Gls01.Start(i % 2 == 0 ? "10.20.30.40" : "100.100.7.8", "203.0.113.51"))).StatusCode);

        // The global budget still applies across clients: 3 (A) + 2 (B) = 5, so a third client is refused now.
        await (await f.NewClient().SendAsync(Gls01.Start("10.20.30.40", "203.0.113.52"))).AssertProblemAsync(HttpStatusCode.TooManyRequests, "rate_limited");

        // Only the five accepted starts made state rows: refused starts write nothing.
        Assert.Equal(5L, await f.ScalarAsync("select count(*) from identity.oauth_states"));
    }

    [Fact]
    public void With_trusted_networks_there_is_no_untrusted_proxy_warning()
    {
        _ = f.CreateClient();
        Assert.DoesNotContain(f.Logs.Lines, l => l.Contains("No trusted proxy is configured", StringComparison.Ordinal));
    }
}

public sealed class PerClientFallbackFactory : GoogleFactory
{
    public LogCanaryTests.CapturingProvider Logs { get; } = new();
    protected override IEnumerable<KeyValuePair<string, string?>> ExtraSettings =>
        [.. Gls01.TrustAzureNetworks(), new("RateLimiting:AuthStartPerClientPermitPerMinute", "2")];
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(s => s.AddSingleton<ILoggerProvider>(Logs));
    }
}

/// <summary>
/// Trusted proxies configured, per-client budget 2, global budget the fixture's 100000. Only the first test uses internal addresses (they all
/// share one bucket); the others use public client addresses, each their own.
/// </summary>
public class PerClientStartFallbackTests(PerClientFallbackFactory f) : IClassFixture<PerClientFallbackFactory>
{
    private async Task<List<HttpStatusCode>> Starts(string peer, Func<int, string?> xff, int n)
    {
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < n; i++) codes.Add((await f.NewClient().SendAsync(Gls01.Start(peer, xff(i)))).StatusCode);
        return codes;
    }

    [Fact]
    public async Task Address_less_starts_share_one_bucket_of_the_per_client_size_and_say_so_in_the_log()
    {
        // Review F1. If the chain in front of the API changed, every start would arrive like one of these. They must not get the whole global
        // budget (GLS-01 back, silently): no X-Forwarded-For, a private last entry and an unparsable last entry all land in ONE bucket of 2.
        var r = new List<HttpStatusCode>
        {
            (await f.NewClient().SendAsync(Gls01.Start("10.50.0.1", null))).StatusCode,
            (await f.NewClient().SendAsync(Gls01.Start("100.100.9.9", "203.0.113.200, 10.9.9.9"))).StatusCode,
            (await f.NewClient().SendAsync(Gls01.Start("10.50.0.3", "203.0.113.201, garbage"))).StatusCode,
            (await f.NewClient().SendAsync(Gls01.Start("10.50.0.4", null))).StatusCode,
        };
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.TooManyRequests, HttpStatusCode.TooManyRequests], r);
        // A real client is not affected.
        Assert.Equal(HttpStatusCode.OK, (await f.NewClient().SendAsync(Gls01.Start("10.50.0.1", "203.0.113.202"))).StatusCode);
        // One warning (at most once an hour), shapes only.
        var warning = Assert.Single(f.Logs.Lines, l => l.Contains("internal client address although trusted proxies are configured", StringComparison.Ordinal));
        Assert.Contains("[Warning]", warning);
        Assert.Contains("address range 10.0.0.0/8, X-Forwarded-For left on the request: False", warning);
        foreach (var a in new[] { "10.50.0.1", "100.100.9.9", "10.9.9.9", "203.0.113.20" })
            Assert.DoesNotContain(a, warning);
    }

    [Fact]
    public async Task An_untrusted_public_peer_is_budgeted_by_its_own_address_whatever_it_forwards()
    {
        var r = await Starts("192.0.2.200", i => $"203.0.113.{150 + i}", 3);
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.TooManyRequests], r);
    }

    [Fact]
    public async Task Ipv6_clients_share_a_budget_per_64()
    {
        var same = await Starts("10.50.0.2", i => $"2001:db8:5:6::{i + 1}", 3);
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.TooManyRequests], same);
        Assert.Equal(HttpStatusCode.OK, (await f.NewClient().SendAsync(Gls01.Start("10.50.0.2", "2001:db8:5:7::1"))).StatusCode);
    }
}

public sealed class NoTrustStartFactory : GoogleFactory
{
    public LogCanaryTests.CapturingProvider Logs { get; } = new();
    protected override IEnumerable<KeyValuePair<string, string?>> ExtraSettings => [new("RateLimiting:AuthStartPerClientPermitPerMinute", "2")];
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(s => s.AddSingleton<ILoggerProvider>(Logs));
    }
}

/// <summary>No trusted proxies (local stacks, tests): internal addresses keep the global budget only; a public peer still has its own.</summary>
public class NoTrustStartTests(NoTrustStartFactory f) : IClassFixture<NoTrustStartFactory>
{
    [Fact]
    public async Task Without_trusted_proxies_internal_starts_get_the_global_budget_only_and_no_warning()
    {
        for (var i = 0; i < 6; i++)
            Assert.Equal(HttpStatusCode.OK, (await f.NewClient().SendAsync(Gls01.Start(i % 2 == 0 ? "10.50.0.1" : "127.0.0.1", "203.0.113.210"))).StatusCode);
        Assert.DoesNotContain(f.Logs.Lines, l => l.Contains("internal client address although trusted proxies", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Without_trusted_proxies_a_public_peer_is_budgeted_by_its_own_address()
    {
        var r = new List<HttpStatusCode>();
        for (var i = 0; i < 3; i++) r.Add((await f.NewClient().SendAsync(Gls01.Start("192.0.2.33", $"203.0.113.{220 + i}"))).StatusCode);
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.TooManyRequests], r);
    }
}

// ---------------------------------------------------------------------------------------------
// Configuration: the new key is validated and warned about like the others; untrusted Production warns
// ---------------------------------------------------------------------------------------------
public sealed class StartPerClientPermitFactory(string value) : ApiFactory
{
    protected override IEnumerable<KeyValuePair<string, string?>> Settings => [new("RateLimiting:AuthStartPerClientPermitPerMinute", value)];
}

public sealed class FrameworkForwardingFactory(string value) : ApiFactory
{
    protected override IEnumerable<KeyValuePair<string, string?>> Settings => [new("FORWARDEDHEADERS_ENABLED", value)];
}

public class FrameworkForwardingTests
{
    [Theory]
    [InlineData("true")]
    [InlineData("True")]
    public async Task The_aspnetcore_forwarded_headers_switch_is_a_startup_error(string value)
    {
        await using var f = new FrameworkForwardingFactory(value);
        await ((IAsyncLifetime)f).InitializeAsync();
        try { Assert.Contains("ASPNETCORE_FORWARDEDHEADERS_ENABLED must not be true", Assert.ThrowsAny<Exception>(() => f.CreateClient()).ToString()); }
        finally { await ((IAsyncLifetime)f).DisposeAsync(); }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    [InlineData("")]
    public void Off_or_unset_is_accepted(string? value) => EdgeConfig.EnsureNoFrameworkForwarding(value);
}

public class StartPerClientConfigTests
{
    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    public async Task A_zero_or_negative_per_client_start_budget_is_a_startup_error_naming_the_key(string value)
    {
        await using var f = new StartPerClientPermitFactory(value);
        await ((IAsyncLifetime)f).InitializeAsync();
        try
        {
            var ex = Assert.ThrowsAny<Exception>(() => f.CreateClient());
            Assert.Contains("RateLimiting:AuthStartPerClientPermitPerMinute must be a positive number", ex.ToString());
        }
        finally { await ((IAsyncLifetime)f).DisposeAsync(); }
    }

    public class Production(RaisedLimitsProductionFactory f) : IClassFixture<RaisedLimitsProductionFactory>
    {
        [Fact]
        public void Raising_the_per_client_start_budget_outside_development_is_warned_about()
        {
            _ = f.CreateClient(); // ApiFactory raises every sign-in bucket to 100000
            Assert.Contains(f.Logs.Lines, l => l.Level == LogLevel.Warning && l.Message.Contains("RateLimiting:AuthStartPerClientPermitPerMinute=100000 (default 20)", StringComparison.Ordinal));
        }

        [Fact]
        public void Production_without_trusted_proxies_warns_that_per_client_limits_are_shared()
        {
            _ = f.CreateClient();
            Assert.Contains(f.Logs.Lines, l => l.Level == LogLevel.Warning && l.Message.Contains("No trusted proxy is configured (Security:TrustedProxyNetworks)", StringComparison.Ordinal));
        }
    }

    public class Development(RaisedLimitsDevelopmentFactory f) : IClassFixture<RaisedLimitsDevelopmentFactory>
    {
        [Fact]
        public void Development_does_not_warn_about_trusted_proxies()
        {
            _ = f.CreateClient();
            Assert.DoesNotContain(f.Logs.Lines, l => l.Message.Contains("No trusted proxy", StringComparison.Ordinal));
        }
    }
}
