using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using Npgsql;
using Tether.Identity.Account;
using Tether.IntegrationTests.Infrastructure;
using Tether.Lectures.Contracts;
using Tether.SharedKernel;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tether.IntegrationTests;

/// <summary>Validates real responses against src/shared/contracts/account.v1 (frozen, docs/API_CONTRACTS_ACCOUNT.md).</summary>
public static class AccountSchemas
{
    private static readonly Lazy<(EvaluationOptions Options, Dictionary<string, JsonSchema> Schemas)> State = new(() =>
    {
        string dir = "";
        if (Environment.GetEnvironmentVariable("TETHER_CONTRACTS_DIR") is { Length: > 0 } env) dir = Path.Combine(env, "account.v1");
        else
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            {
                var c = Path.Combine(d.FullName, "src", "shared", "contracts", "account.v1");
                if (Directory.Exists(c)) { dir = c; break; }
            }
        Assert.True(Directory.Exists(dir), "src/shared/contracts/account.v1 not found");
        var options = new EvaluationOptions { OutputFormat = OutputFormat.List, EvaluateAs = SpecVersion.Draft202012 };
        var schemas = new Dictionary<string, JsonSchema>();
        foreach (var f in Directory.GetFiles(dir, "*.schema.json"))
        {
            var s = JsonSchema.FromText(File.ReadAllText(f));
            schemas[Path.GetFileName(f)[..^".schema.json".Length]] = s;
            options.SchemaRegistry.Register(s);
        }
        // the export file schemas (export-*) reference these folders by $id
        foreach (var folder in new[] { "lecture.v1", "syllabus.v1", "docs.export.v1" })
            foreach (var f in Directory.GetFiles(Path.Combine(Path.GetDirectoryName(dir)!, folder), "*.schema.json"))
                options.SchemaRegistry.Register(JsonSchema.FromText(File.ReadAllText(f)));
        return (options, schemas);
    });

    public static void AssertValid(string schema, string json)
    {
        var (o, s) = State.Value;
        Assert.True(s[schema].Evaluate(JsonNode.Parse(json), o).IsValid, $"{schema}: {json}");
    }

    /// <summary>Status, the host's problem shape, and the account-problem schema (closed code set, fixed texts).</summary>
    public static async Task AssertProblemAsync(HttpResponseMessage r, HttpStatusCode status, string code)
    {
        await r.AssertProblemAsync(status, code);
        AssertValid("account-problem", await r.Content.ReadAsStringAsync());
    }
}

/// <summary>
/// The erasure host: realtime revalidation and relay polling set to an hour (so only the push can close a connection within the test), every
/// log category at Trace through a capturing provider (the canary), a recorder on every outbound HttpClient (PO-15c: no outbound request),
/// and a spy revocation observer next to the real one. Mock providers only.
/// </summary>
public sealed class AccountErasureFactory : RealtimeFactory
{
    public LogCanaryTests.CapturingProvider Logs { get; } = new();
    public ConcurrentQueue<string> Outbound { get; } = new();
    public ConcurrentQueue<(Guid User, Guid Login)> Revoked { get; } = new();
    protected override int MaxPoolSize => RacePool.Size;
    protected override IEnumerable<KeyValuePair<string, string?>> Extra =>
    [
        new("Realtime:RevalidateSeconds", "3600"), new("Realtime:RelayCheckSeconds", "3600"), new("Realtime:MaxConnectionSeconds", "7200"),
        .. LogPipelineCanary.TraceEverything(ConnectionString),
    ];

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(s =>
        {
            s.AddSingleton<ILoggerProvider>(Logs);
            s.AddSingleton<IAuthSessionRevocationObserver>(new SpyRevocations(Revoked));
            s.ConfigureHttpClientDefaults(b => b.AddHttpMessageHandler(() => new RecordingHandler(Outbound)));
        });
    }

    private sealed class SpyRevocations(ConcurrentQueue<(Guid, Guid)> seen) : IAuthSessionRevocationObserver
    {
        public Task OnRevokedAsync(Guid userId, Guid authSessionId, CancellationToken ct) { seen.Enqueue((userId, authSessionId)); return Task.CompletedTask; }
    }

    private sealed class RecordingHandler(ConcurrentQueue<string> seen) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            seen.Enqueue(request.Method + " " + request.RequestUri?.Host);
            return base.SendAsync(request, ct);
        }
    }
}

/// <summary>
/// account.v1 sections 1 to 3, 5, 6 and 8 for <c>GET /me/data-controls</c> and <c>POST /me/erasure</c>, through the real host on the mock stack.
/// The full-table sweep through the endpoint is in <see cref="DeletionAndExportSweepTests"/>; "only three tables may hold rows" is
/// <see cref="AccountErasureEmptyDatabaseTests"/>; the Google re-sign-in is <see cref="AccountErasureGoogleTests"/>.
/// </summary>
[Collection(RacePool.Name)]
public class AccountErasureTests(AccountErasureFactory f) : NotesTestBase(f), IClassFixture<AccountErasureFactory>
{
    private const string Api = "/api/v1";
    private const string DeleteEverything = """{"confirm":{"deleteEverything":true}}""";
    private AccountErasureFactory Fx => (AccountErasureFactory)F;

    private static HttpRequestMessage Erasure(string? body = DeleteEverything, string contentType = "application/json")
    {
        var r = new HttpRequestMessage(HttpMethod.Post, Api + "/me/erasure");
        if (body is not null) r.Content = new StringContent(body, Encoding.UTF8, contentType);
        return r;
    }

    private static Task<HttpResponseMessage> EraseAsync(HttpClient c, string? body = DeleteEverything) => c.SendAsync(Erasure(body));

    private static async Task<JsonElement> DataControlsAsync(HttpClient c)
    {
        var res = await c.GetAsync(Api + "/me/data-controls");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var raw = await res.Content.ReadAsStringAsync();
        AccountSchemas.AssertValid("account-data-controls", raw);
        return JsonDocument.Parse(raw).RootElement.Clone();
    }

    private Task<long> UserRowsAsync(Guid id) => F.ScalarAsync($"select count(*) from identity.users where id = '{id}'");

    /// <summary>Everything the user owns, by user id, in the tables a partial delete would show up in first.</summary>
    private async Task<long> OwnedRowsAsync(Guid id) =>
        await F.ScalarAsync($"select (select count(*) from identity.users where id = '{id}') + (select count(*) from identity.sessions where user_id = '{id}') + " +
                            $"(select count(*) from courses.courses where user_id = '{id}') + (select count(*) from lectures.lecture_sessions where user_id = '{id}') + " +
                            $"(select count(*) from lectures.consent_records where user_id = '{id}') + (select count(*) from lectures.audit_events where user_id = '{id}') + " +
                            $"(select count(*) from transcript.transcript_events where user_id = '{id}')");

    private string Unpooled => new NpgsqlConnectionStringBuilder(F.ConnectionString) { Pooling = false }.ConnectionString;

    /// <summary>Waits until a statement whose text contains <paramref name="like"/> waits on a lock in this test database.</summary>
    private async Task WaitForLockWaitAsync(string like, int timeoutMs = 8000)
    {
        await using var c = new NpgsqlConnection(Unpooled);
        await c.OpenAsync();
        var end = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < end)
        {
            await using var cmd = new NpgsqlCommand("select count(*) from pg_stat_activity where datname = current_database() and wait_event_type = 'Lock' and query like @q", c);
            cmd.Parameters.AddWithValue("q", "%" + like + "%");
            if (Convert.ToInt64(await cmd.ExecuteScalarAsync()) > 0) return;
            await Task.Delay(20);
        }
        Assert.Fail("no statement like '" + like + "' started waiting on a lock");
    }

    private static async Task<NpgsqlTransaction> HoldAsync(NpgsqlConnection c, string sql, Guid id)
    {
        var tx = await c.BeginTransactionAsync();
        await using var cmd = new NpgsqlCommand(sql, c, tx);
        cmd.Parameters.AddWithValue("id", id);
        await cmd.ExecuteNonQueryAsync();
        return tx;
    }

    private static void AssertCookieExpired(HttpResponseMessage res)
    {
        var set = res.Headers.GetValues("Set-Cookie").Where(ApiFactory.IsSessionCookie).ToList();
        Assert.NotEmpty(set);
        Assert.All(set, h =>
        {
            Assert.True(h.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase), "the session cookie must be expired");
            Assert.EndsWith("=", h.Split(';')[0]); // and carry no value
        });
    }

    private int CompletedLines() => Fx.Logs.Lines.Count(l => l.Contains("account.erasure.completed", StringComparison.Ordinal));

    // ================================================================ GET /me/data-controls

    [Fact]
    public async Task Data_controls_report_a_fresh_sign_in_by_the_server_clock_and_the_live_lecture_and_nothing_else()
    {
        var a = await NewActorAsync();
        var dc = await DataControlsAsync(a.Client);
        Assert.True(dc.GetProperty("recentSignIn").GetProperty("fresh").GetBoolean());
        Assert.InRange(dc.GetProperty("recentSignIn").GetProperty("secondsLeft").GetInt32(), 599, 600);
        Assert.Equal(JsonValueKind.Null, dc.GetProperty("liveLecture").ValueKind);
        Assert.False(dc.GetProperty("googleCopiesPossible").GetBoolean());

        var course = await CourseAsync(a.Client);
        var id = (await StartOkAsync(a.Client, course)).GetProperty("id").GetString()!;
        Assert.Equal(id, (await DataControlsAsync(a.Client)).GetProperty("liveLecture").GetProperty("sessionId").GetString());
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(a.Client, $"/sessions/{id}/pause")).StatusCode);
        Assert.Equal(id, (await DataControlsAsync(a.Client)).GetProperty("liveLecture").GetProperty("sessionId").GetString());
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(a.Client, $"/sessions/{id}/stop")).StatusCode);
        Assert.Equal(JsonValueKind.Null, (await DataControlsAsync(a.Client)).GetProperty("liveLecture").ValueKind);

        F.Clock.Advance(TimeSpan.FromSeconds(601));
        var stale = (await DataControlsAsync(a.Client)).GetProperty("recentSignIn");
        Assert.False(stale.GetProperty("fresh").GetBoolean());
        Assert.Equal(0, stale.GetProperty("secondsLeft").GetInt32());
        // no email, name or id in the body (contract section 1)
        var raw = await (await a.Client.GetAsync(Api + "/me/data-controls")).Content.ReadAsStringAsync();
        foreach (var banned in new[] { a.Email, a.UserId.ToString("D"), a.UserId.ToString("N") }) Assert.DoesNotContain(banned, raw, StringComparison.OrdinalIgnoreCase);
        await AccountSchemas.AssertProblemAsync(await F.NewClient().GetAsync(Api + "/me/data-controls"), HttpStatusCode.Unauthorized, "unauthenticated");
    }

    // ================================================================ check order and problem bodies (contract section 1, section 6)

    [Fact]
    public async Task The_check_order_is_origin_then_rate_then_session_then_media_type_then_size_then_body_and_every_problem_is_an_account_problem()
    {
        var a = await NewActorAsync();
        HttpClient Foreign(bool withCookie)
        {
            var c = F.NewClient(withOrigin: false);
            c.DefaultRequestHeaders.Add("Origin", "https://evil.example");
            if (withCookie) c.DefaultRequestHeaders.Add("Cookie", a.Client.DefaultRequestHeaders.GetValues("Cookie").Single());
            return c;
        }
        // 1. a foreign Origin is 403 before the session is looked at (and before 401 for an anonymous caller)
        await AccountSchemas.AssertProblemAsync(await EraseAsync(Foreign(withCookie: false)), HttpStatusCode.Forbidden, "csrf_failed");
        await AccountSchemas.AssertProblemAsync(await EraseAsync(Foreign(withCookie: true)), HttpStatusCode.Forbidden, "csrf_failed");
        await AccountSchemas.AssertProblemAsync(await NoOriginClient(a).SendAsync(Erasure()), HttpStatusCode.Forbidden, "csrf_failed");
        // 3. no session
        await AccountSchemas.AssertProblemAsync(await EraseAsync(F.NewClient()), HttpStatusCode.Unauthorized, "unauthenticated");
        // 5 before 6: a large body of the wrong type is 415; 6 before 7: a large body that is not even JSON is 413
        await AccountSchemas.AssertProblemAsync(await a.Client.SendAsync(Erasure(new string('x', 2048), "text/plain")), HttpStatusCode.UnsupportedMediaType, "unsupported_media_type");
        await AccountSchemas.AssertProblemAsync(await a.Client.SendAsync(Erasure(null)), HttpStatusCode.UnsupportedMediaType, "unsupported_media_type");
        await AccountSchemas.AssertProblemAsync(await a.Client.SendAsync(Erasure("{" + new string(' ', 1100) + "}")), HttpStatusCode.RequestEntityTooLarge, "payload_too_large");
        Assert.Equal(1, await UserRowsAsync(a.UserId));

        // 2. the rate bucket (3 per minute per user) answers before the media type: three 400s, then 429 for a request that would be 415
        var b = await NewActorAsync();
        for (var i = 0; i < 3; i++) await AccountSchemas.AssertProblemAsync(await EraseAsync(b.Client, "{}"), HttpStatusCode.BadRequest, "validation_failed");
        var limited = await b.Client.SendAsync(Erasure("x", "text/plain"));
        await AccountSchemas.AssertProblemAsync(limited, HttpStatusCode.TooManyRequests, "rate_limited");
        Assert.True(int.Parse(limited.Headers.GetValues("Retry-After").Single()) > 0);
        await AccountSchemas.AssertProblemAsync(await EraseAsync(b.Client), HttpStatusCode.TooManyRequests, "rate_limited");
        Assert.Equal(1, await UserRowsAsync(b.UserId)); // the bucket is the erasure's own: other writes of the same user still pass
        Assert.Equal(HttpStatusCode.Created, (await b.Client.PostAsJsonAsync(Api + "/courses", new { name = "Still writable" })).StatusCode);

        // 7. the strict body: the four bad bodies of contract section 7, a duplicate member, not JSON, a JSON array, a wrong nesting
        foreach (var bad in new[]
        {
            """{"confirm":{"deleteEverything":false}}""", """{"confirm":{"deleteEverything":"true"}}""", """{"confirm":{"deleteEverything":true},"x":1}""", "{}",
            """{"confirm":{"deleteEverything":true,"deleteEverything":true}}""", """{"confirm":{"deleteEverything":true}} trailing""", "[]",
            """{"deleteEverything":true}""", """{"confirm":{"deleteEverything":1}}""", """{"confirm":{"deleteEverything":true},}""",
        })
        {
            var c = await NewActorAsync(); // a fresh bucket each time
            await AccountSchemas.AssertProblemAsync(await EraseAsync(c.Client, bad), HttpStatusCode.BadRequest, "validation_failed");
            Assert.Equal(1, await UserRowsAsync(c.UserId));
        }

        // another method: 405 for a signed-in caller with an allowed Origin, 401 anonymous, 403 for an unsafe method with a foreign Origin
        await AccountSchemas.AssertProblemAsync(await a.Client.GetAsync(Api + "/me/erasure"), HttpStatusCode.MethodNotAllowed, "method_not_allowed");
        await AccountSchemas.AssertProblemAsync(await a.Client.PutAsync(Api + "/me/erasure", null), HttpStatusCode.MethodNotAllowed, "method_not_allowed");
        await AccountSchemas.AssertProblemAsync(await F.NewClient().GetAsync(Api + "/me/erasure"), HttpStatusCode.Unauthorized, "unauthenticated");
        await AccountSchemas.AssertProblemAsync(await Foreign(withCookie: true).PutAsync(Api + "/me/erasure", null), HttpStatusCode.Forbidden, "csrf_failed");
        Assert.Equal(1, await UserRowsAsync(a.UserId));
    }

    [Fact]
    public async Task Export_runs_every_check_of_section_1_including_fetch_metadata_after_the_session_with_the_real_per_minute_bucket()
    {
        var a = await NewActorAsync();
        HttpRequestMessage Export(string? body = "{}", string? site = null, string type = "application/json")
        {
            var r = new HttpRequestMessage(HttpMethod.Post, Api + "/me/export");
            if (body is not null) r.Content = new StringContent(body, Encoding.UTF8, type);
            if (site is not null) r.Headers.TryAddWithoutValidation("Sec-Fetch-Site", site);
            return r;
        }
        await AccountSchemas.AssertProblemAsync(await F.NewClient().SendAsync(Export(site: "cross-site")), HttpStatusCode.Unauthorized, "unauthenticated"); // 3 before 4
        // the export bucket is 2 per minute per user and comes before steps 4 to 7, so each pair of requests below uses its own account
        foreach (var site in new[] { "cross-site", "same-site", "Same-Origin", "same-origin, cross-site" })
            await AccountSchemas.AssertProblemAsync(await (await NewActorAsync()).Client.SendAsync(Export(site: site, type: "text/plain")), HttpStatusCode.Forbidden, "csrf_failed"); // 4 before 5
        await AccountSchemas.AssertProblemAsync(await a.Client.SendAsync(Export(new string('x', 2048), type: "text/plain")), HttpStatusCode.UnsupportedMediaType, "unsupported_media_type");
        await AccountSchemas.AssertProblemAsync(await a.Client.SendAsync(Export("{" + new string(' ', 1100) + "}")), HttpStatusCode.RequestEntityTooLarge, "payload_too_large");
        var limited = await a.Client.SendAsync(Export());
        await AccountSchemas.AssertProblemAsync(limited, HttpStatusCode.TooManyRequests, "rate_limited");
        Assert.True(int.Parse(limited.Headers.GetValues("Retry-After").Single()) > 0);
        Assert.Equal(HttpStatusCode.Created, (await a.Client.PostAsJsonAsync(Api + "/courses", new { name = "Still writable" })).StatusCode); // the export's own bucket
        var b = await NewActorAsync();
        await AccountSchemas.AssertProblemAsync(await b.Client.SendAsync(Export("""{"include":"all"}""")), HttpStatusCode.BadRequest, "validation_failed");
        await AccountSchemas.AssertProblemAsync(await b.Client.SendAsync(Export("[]")), HttpStatusCode.BadRequest, "validation_failed");
        var c = await NewActorAsync();
        foreach (var site in new[] { "same-origin", "none" })
        {
            var ok = await c.Client.SendAsync(Export(site: site));
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            Assert.Equal("application/zip", ok.Content.Headers.ContentType?.MediaType);
        }
        // the third export of the minute is the bucket's 429, whatever the body
        await AccountSchemas.AssertProblemAsync(await c.Client.SendAsync(Export(site: "same-origin")), HttpStatusCode.TooManyRequests, "rate_limited");
    }

    // ================================================================ route checks (contract section 3 (a), (b))

    [Fact]
    public async Task Erasure_is_refused_with_409_while_a_lecture_is_Active_and_while_it_is_Paused_even_when_the_sign_in_is_stale()
    {
        var a = await NewActorAsync();
        var id = (await StartOkAsync(a.Client, await CourseAsync(a.Client))).GetProperty("id").GetString()!;
        var before = await OwnedRowsAsync(a.UserId);
        await AccountSchemas.AssertProblemAsync(await EraseAsync(a.Client), HttpStatusCode.Conflict, "invalid_state");
        Assert.Equal(before, await OwnedRowsAsync(a.UserId));
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(a.Client, $"/sessions/{id}/pause")).StatusCode);
        before = await OwnedRowsAsync(a.UserId);
        await AccountSchemas.AssertProblemAsync(await EraseAsync(a.Client), HttpStatusCode.Conflict, "invalid_state");
        // (a) before (b): a stale sign-in still gets "stop the lecture first", never the re-sign-in that would close this login's audio socket
        F.Clock.Advance(TimeSpan.FromSeconds(601));
        await AccountSchemas.AssertProblemAsync(await EraseAsync(a.Client), HttpStatusCode.Conflict, "invalid_state");
        Assert.Equal(before, await OwnedRowsAsync(a.UserId)); // nothing written, nothing deleted
        Assert.Equal("Paused", await F.TextAsync($"select state from lectures.lecture_sessions where id = '{id}'"));
        Assert.Equal(HttpStatusCode.OK, (await a.Client.GetAsync(Api + "/me")).StatusCode);
    }

    [Fact]
    public async Task Erasure_needs_a_sign_in_within_600_seconds_by_the_server_clock_and_a_new_dev_login_refreshes_it()
    {
        var a = await NewActorAsync();
        await CourseAsync(a.Client);
        F.Clock.Advance(TimeSpan.FromSeconds(600));
        var edge = (await DataControlsAsync(a.Client)).GetProperty("recentSignIn");
        Assert.True(edge.GetProperty("fresh").GetBoolean()); // "at most 600 seconds ago"
        Assert.Equal(0, edge.GetProperty("secondsLeft").GetInt32());
        F.Clock.Advance(TimeSpan.FromSeconds(1));
        var before = await OwnedRowsAsync(a.UserId);
        await AccountSchemas.AssertProblemAsync(await EraseAsync(a.Client), HttpStatusCode.Forbidden, "reauth_required");
        Assert.Equal(before, await OwnedRowsAsync(a.UserId));
        Assert.False((await DataControlsAsync(a.Client)).GetProperty("recentSignIn").GetProperty("fresh").GetBoolean());

        // "Sign in again" is the ordinary sign-in (dev login in Development): a new login session with a fresh created_at
        var again = await F.LoginAsync(a.Email);
        Assert.True((await DataControlsAsync(again)).GetProperty("recentSignIn").GetProperty("fresh").GetBoolean());
        var res = await EraseAsync(again);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        AccountSchemas.AssertValid("account-erasure-response", await res.Content.ReadAsStringAsync());
        AssertCookieExpired(res);
        Assert.Equal(0, await OwnedRowsAsync(a.UserId));
        await (await again.GetAsync(Api + "/me")).AssertProblemAsync(HttpStatusCode.Unauthorized, "unauthenticated");
        await (await a.Client.GetAsync(Api + "/me")).AssertProblemAsync(HttpStatusCode.Unauthorized, "unauthenticated");
        // a repeat with the dead cookie is 401: signed out, never "deleted again"
        await AccountSchemas.AssertProblemAsync(await EraseAsync(again), HttpStatusCode.Unauthorized, "unauthenticated");
    }

    // ================================================================ the transaction (contract section 3 steps 1 to 5, section 8 races)

    [Fact]
    public async Task A_lecture_start_that_commits_while_the_erasure_waits_for_the_user_lock_ends_in_409_and_nothing_is_deleted()
    {
        var a = await NewActorAsync();
        var course = await CourseAsync(a.Client);
        await using var holder = new NpgsqlConnection(Unpooled);
        await holder.OpenAsync();
        // a writer of this user holds the user row FOR KEY SHARE (what every insert's foreign-key check takes), so the erasure queues on FOR UPDATE
        var tx = await HoldAsync(holder, "select 1 from identity.users where id = @id for key share", a.UserId);
        var erasure = EraseAsync(a.Client);
        await WaitForLockWaitAsync("FROM identity.users WHERE id = $1 FOR UPDATE");
        // the route's first check has passed (no live lecture then); now a lecture starts and commits (KEY SHARE does not queue behind FOR UPDATE)
        var started = await StartAsync(a.Client, course);
        Assert.Equal(HttpStatusCode.Created, started.StatusCode);
        var id = (await started.BodyAsync()).GetProperty("id").GetString()!;
        await tx.CommitAsync();

        await AccountSchemas.AssertProblemAsync(await erasure, HttpStatusCode.Conflict, "invalid_state"); // the re-check under the lock
        Assert.Equal(1, await UserRowsAsync(a.UserId));
        Assert.Equal("Active", await F.TextAsync($"select state from lectures.lecture_sessions where id = '{id}'"));
        Assert.Equal(1, await F.ScalarAsync($"select count(*) from courses.courses where id = '{course}'"));
        Assert.Equal(HttpStatusCode.OK, (await a.Client.GetAsync(Api + "/me")).StatusCode);
    }

    [Fact]
    public async Task A_lecture_start_that_queues_behind_the_erasure_is_refused_after_the_commit_and_leaves_no_row()
    {
        // AER-12, the other order: the erasure holds the user row and has deleted it when the start arrives
        var (a, _) = await StoppedSessionAsync(finals: 1);
        var course = (await F.TextAsync($"select id from courses.courses where user_id = '{a.UserId}' order by created_at limit 1"))!;
        var held = await CourseAsync(a.Client, "Held");
        await using var holder = new NpgsqlConnection(Unpooled);
        await holder.OpenAsync();
        // a second course row is held, so the erasure sits in its cascade (the user row deleted, not committed) while the start comes in
        var tx = await HoldAsync(holder, "select 1 from courses.courses where id = @id for update", Guid.Parse(held));
        var erasure = EraseAsync(a.Client);
        await WaitForLockWaitAsync("DELETE FROM identity.users WHERE id = $1");
        var start = StartAsync(a.Client, course);
        await WaitForLockWaitAsync("INSERT INTO lectures."); // the lecture row's key to the user waits for the erasure
        await tx.CommitAsync();

        var e = await erasure;
        var s = await start;
        Assert.Equal(HttpStatusCode.OK, e.StatusCode);
        await s.AssertProblemAsync(HttpStatusCode.NotFound, "not_found"); // its key fails once the user is gone: the same answer as a missing course
        Assert.Equal(0, await OwnedRowsAsync(a.UserId));
        foreach (var t in new[] { "lectures.audit_events", "lectures.consent_events", "lectures.consent_records", "lectures.lecture_sessions", "courses.courses" })
            Assert.Equal(0, await F.ScalarAsync($"select count(*) from {t} where user_id = '{a.UserId}'"));
    }

    [Fact]
    public async Task An_evidence_write_that_commits_after_the_erasure_fails_on_its_deferred_key_and_leaves_no_row()
    {
        var (a, id) = await StoppedSessionAsync(finals: 1);
        await using var late = new NpgsqlConnection(Unpooled);
        await late.OpenAsync();
        // a writer that inserted its evidence row before the erasure and commits after it (the deferred key is checked at its commit)
        await using var tx = await late.BeginTransactionAsync();
        await using (var ins = new NpgsqlCommand("insert into lectures.audit_events (id, user_id, session_id, action, occurred_at) values (@id, @u, @s, 'session.stop', now())", late, tx))
        {
            ins.Parameters.AddWithValue("id", Ids.New()); ins.Parameters.AddWithValue("u", a.UserId); ins.Parameters.AddWithValue("s", Guid.Parse(id));
            await ins.ExecuteNonQueryAsync();
        }
        Assert.Equal(HttpStatusCode.OK, (await EraseAsync(a.Client)).StatusCode);
        var failed = await Assert.ThrowsAsync<PostgresException>(() => tx.CommitAsync());
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, failed.SqlState);

        // the app path: the AI module's "Make notes" audit for the erased user, after the commit
        using (var scope = F.Services.GetRequiredService<IServiceScopeFactory>().CreateUserScope(a.UserId))
        {
            var audit = scope.ServiceProvider.GetRequiredService<ISessionAuditLog>();
            // one insert, so EF sends one statement without its own transaction: the deferred key fails at the statement's implicit commit
            var refused = await Assert.ThrowsAsync<DbUpdateException>(() => audit.RecordNotesRequestedAsync(a.UserId, Guid.Parse(id), Guid.NewGuid(), "notes-notice-draft-1"));
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, Assert.IsType<PostgresException>(refused.InnerException).SqlState);
        }
        // and every one of the five evidence tables refuses a row for a user that does not exist
        var ghost = a.UserId;
        foreach (var sql in new[]
        {
            $"insert into lectures.audit_events (id, user_id, session_id, action, occurred_at) values ('{Ids.New()}', '{ghost}', null, 'session.start', now())",
            $"insert into lectures.consent_records (id, user_id, course_id, session_id, kind, text_version, course_attested, acknowledged_at) values ('{Ids.New()}', '{ghost}', '{Ids.New()}', '{Ids.New()}', 'mic_recording', 'draft-1', true, now())",
            $"insert into syllabus.decision_audit (id, user_id, syllabus_id, action, occurred_at) values ('{Ids.New()}', '{ghost}', '{Ids.New()}', 'synced', now())",
            $"insert into syllabus.creation_counters (user_id, day, created) values ('{ghost}', current_date, 1)",
        })
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, (await Assert.ThrowsAsync<PostgresException>(() => F.ExecAsync(sql))).SqlState);
        // consent_events needs its consent record (composite key): both in one transaction, the commit refuses them for the missing user
        await using (var c = new NpgsqlConnection(Unpooled))
        {
            await c.OpenAsync();
            await using var tx2 = await c.BeginTransactionAsync();
            var record = Ids.New();
            await using (var ins = new NpgsqlCommand(
                $"insert into lectures.consent_records (id, user_id, course_id, session_id, kind, text_version, course_attested, acknowledged_at) values ('{record}', '{ghost}', '{Ids.New()}', '{Ids.New()}', 'mic_recording', 'draft-1', true, now()); " +
                $"insert into lectures.consent_events (id, user_id, consent_record_id, session_id, kind, text_version, occurred_at) values ('{Ids.New()}', '{ghost}', '{record}', '{Ids.New()}', 'Start', 'draft-1', now())", c, tx2))
                await ins.ExecuteNonQueryAsync();
            var commit = await Assert.ThrowsAsync<PostgresException>(() => tx2.CommitAsync());
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, commit.SqlState);
        }
        foreach (var t in new[] { "lectures.audit_events", "lectures.consent_events", "lectures.consent_records", "syllabus.decision_audit", "syllabus.creation_counters" })
            Assert.Equal(0, await F.ScalarAsync($"select count(*) from {t} where user_id = '{a.UserId}'"));
    }

    [Fact]
    public async Task A_user_delete_without_the_purges_fails_at_commit_and_leaves_every_row()
    {
        var (a, id) = await StoppedSessionAsync(finals: 2);
        var before = await OwnedRowsAsync(a.UserId);
        var e = await Assert.ThrowsAsync<PostgresException>(() => F.ExecAsync($"delete from identity.users where id = '{a.UserId}'"));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, e.SqlState);
        // one purge is not enough either: the other module's evidence still refers to the user
        await using var c = new NpgsqlConnection(Unpooled);
        await c.OpenAsync();
        await using (var tx = await c.BeginTransactionAsync())
        {
            await using (var del = new NpgsqlCommand($"delete from identity.users where id = '{a.UserId}'; select syllabus.purge_evidence('{a.UserId}')", c, tx)) await del.ExecuteNonQueryAsync();
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, (await Assert.ThrowsAsync<PostgresException>(() => tx.CommitAsync())).SqlState);
        }
        Assert.Equal(before, await OwnedRowsAsync(a.UserId));
        Assert.Equal(HttpStatusCode.OK, (await a.Client.GetAsync($"{Api}/sessions/{id}/transcript")).StatusCode);
    }

    [Fact]
    public async Task A_table_that_neither_cascades_nor_is_purged_makes_the_commit_fail_safe_409_nothing_deleted_and_logged_content_free()
    {
        var (a, _) = await StoppedSessionAsync(finals: 1);
        var before = await OwnedRowsAsync(a.UserId);
        var mark = Fx.Logs.Lines.Count;
        // a future table that forgot its cascade and has no participant: its deferred key refuses the commit (contract section 3 step 5)
        await F.ExecAsync("create table lectures.zz_planted_evidence (user_id uuid not null references identity.users (id) deferrable initially deferred)");
        try
        {
            await F.ExecAsync($"insert into lectures.zz_planted_evidence values ('{a.UserId}')");
            var res = await EraseAsync(a.Client);
            await AccountSchemas.AssertProblemAsync(res, HttpStatusCode.Conflict, "concurrency_conflict");
            Assert.Equal(before, await OwnedRowsAsync(a.UserId));
            Assert.Equal(HttpStatusCode.OK, (await a.Client.GetAsync(Api + "/me")).StatusCode); // the session is still valid; a retry is safe
            var lines = Fx.Logs.Lines.Skip(mark).ToArray();
            var failed = Assert.Single(lines, l => l.Contains("account.erasure.failed", StringComparison.Ordinal));
            Assert.DoesNotContain(a.UserId.ToString("D"), failed);
            Assert.DoesNotContain("zz_planted", failed); // type only, never the constraint or row detail
            Assert.DoesNotContain(lines, l => l.Contains("account.erasure.completed", StringComparison.Ordinal));
        }
        finally { await F.ExecAsync("drop table if exists lectures.zz_planted_evidence"); }
    }

    [Fact]
    public async Task A_forced_deadlock_with_the_cascade_is_retried_and_ends_200_or_409_never_half_done()
    {
        var (a, _) = await StoppedSessionAsync(finals: 2);
        var course = await F.TextAsync($"select id from courses.courses where user_id = '{a.UserId}'");
        var completedBefore = CompletedLines();
        await using var holder = new NpgsqlConnection(Unpooled);
        await holder.OpenAsync();
        // T locks the course row; the erasure's cascade then waits for it while holding the user row; T then asks for the user row: a cycle
        var tx = await HoldAsync(holder, "select 1 from courses.courses where id = @id for update", Guid.Parse(course!));
        var erasure = EraseAsync(a.Client);
        await WaitForLockWaitAsync("DELETE FROM identity.users WHERE id = $1");
        var closeTheCycle = Task.Run(async () =>
        {
            await using var cmd = new NpgsqlCommand("select 1 from identity.users where id = @id for key share", holder, tx);
            cmd.Parameters.AddWithValue("id", a.UserId);
            try
            {
                await cmd.ExecuteNonQueryAsync(); // waits for the erasure until PostgreSQL breaks the cycle
                return true;
            }
            catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.DeadlockDetected)
            {
                return false; // AER-12: both began waiting in the same instant and PostgreSQL chose the holder; the erasure then just proceeds
            }
        });
        // normally the erasure waited longer, so its deadlock check runs first and it is the one rolled back (40P01)
        var erasureWasTheVictim = await closeTheCycle;
        await Task.Delay(300);
        if (erasureWasTheVictim) await tx.CommitAsync(); else await tx.RollbackAsync();

        var res = await erasure;
        Assert.True(res.StatusCode is HttpStatusCode.OK or HttpStatusCode.Conflict, "200 or 409, got " + res.StatusCode);
        if (res.StatusCode == HttpStatusCode.OK)
        {
            Assert.Equal(0, await OwnedRowsAsync(a.UserId));
            Assert.True(await Rt.WaitAsync(() => Task.FromResult(CompletedLines() > completedBefore)));
            var line = Fx.Logs.Lines.Last(l => l.Contains("account.erasure.completed", StringComparison.Ordinal));
            if (erasureWasTheVictim) Assert.Matches("Attempts=[2-5];", line); // the deadlock victim was retried
        }
        else
        {
            await AccountSchemas.AssertProblemAsync(res, HttpStatusCode.Conflict, "concurrency_conflict");
            Assert.Equal(1, await UserRowsAsync(a.UserId));
            Assert.True(await F.ScalarAsync($"select count(*) from lectures.audit_events where user_id = '{a.UserId}'") > 0);
        }
    }

    [Fact]
    public async Task A_user_lock_held_through_every_attempt_uses_up_the_retry_budget_and_ends_in_409_with_nothing_deleted_and_the_session_still_valid()
    {
        var (a, id) = await StoppedSessionAsync(finals: 1);
        var before = await OwnedRowsAsync(a.UserId);
        await using var holder = new NpgsqlConnection(Unpooled);
        await holder.OpenAsync();
        var tx = await HoldAsync(holder, "select 1 from identity.users where id = @id for key share", a.UserId);
        var sw = Stopwatch.StartNew();
        var res = await EraseAsync(a.Client);
        sw.Stop();
        await tx.RollbackAsync();
        await AccountSchemas.AssertProblemAsync(res, HttpStatusCode.Conflict, "concurrency_conflict");
        Assert.InRange(sw.Elapsed.TotalSeconds, 8, 14); // 2 s lock timeout per attempt, five attempts: the retry count ends it, not the deadline (that is AccountErasureFaultTests)
        Assert.Equal(before, await OwnedRowsAsync(a.UserId));
        Assert.Equal(HttpStatusCode.OK, (await a.Client.GetAsync(Api + "/me")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await a.Client.GetAsync($"{Api}/sessions/{id}")).StatusCode);
        // a retry is safe and now succeeds
        Assert.Equal(HttpStatusCode.OK, (await EraseAsync(a.Client)).StatusCode);
        Assert.Equal(0, await OwnedRowsAsync(a.UserId));
    }

    [Fact]
    public async Task Two_tabs_erasing_at_once_both_get_200_and_an_expired_cookie_and_the_account_is_deleted_once()
    {
        var a = await NewActorAsync();
        var tab2 = await F.LoginAsync(a.Email); // a second login session of the same user (another tab or device)
        await CourseAsync(a.Client);
        var completedBefore = CompletedLines();
        await using var holder = new NpgsqlConnection(Unpooled);
        await holder.OpenAsync();
        var tx = await HoldAsync(holder, "select 1 from identity.users where id = @id for key share", a.UserId);
        var first = EraseAsync(a.Client);
        var second = EraseAsync(tab2);
        var until = Environment.TickCount64 + 8000;
        await using (var probe = new NpgsqlConnection(Unpooled))
        {
            await probe.OpenAsync();
            while (Environment.TickCount64 < until)
            {
                await using var cmd = new NpgsqlCommand("select count(*) from pg_stat_activity where datname = current_database() and wait_event_type = 'Lock' and query like '%FROM identity.users WHERE id = $1 FOR UPDATE%'", probe);
                if (Convert.ToInt64(await cmd.ExecuteScalarAsync()) >= 2) break;
                await Task.Delay(20);
            }
        }
        await tx.CommitAsync();
        foreach (var res in await Task.WhenAll(first, second))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            AccountSchemas.AssertValid("account-erasure-response", await res.Content.ReadAsStringAsync());
            AssertCookieExpired(res);
        }
        Assert.Equal(0, await OwnedRowsAsync(a.UserId));
        Assert.True(await Rt.WaitAsync(() => Task.FromResult(CompletedLines() > completedBefore)));
        Assert.Equal(completedBefore + 1, CompletedLines()); // one delete; the other request found no row
    }

    // ================================================================ after the commit (contract section 3)

    [Fact]
    public async Task Hub_connections_on_two_login_sessions_close_by_push_and_an_audio_socket_of_the_account_is_refused_with_4401()
    {
        var a = await NewActorAsync();
        var laptop = a.Client;
        var phone = await F.LoginAsync(a.Email);
        var laptopSid = Guid.Parse((await F.TextAsync($"select id from identity.sessions where user_id = '{a.UserId}' order by created_at, id limit 1"))!);
        var sids = (await F.TextAsync($"select string_agg(id::text, ',') from identity.sessions where user_id = '{a.UserId}' and revoked_at is null"))!.Split(',').Select(Guid.Parse).ToHashSet();
        Assert.Equal(2, sids.Count);
        Assert.Contains(laptopSid, sids);
        var id = (await StartOkAsync(laptop, await CourseAsync(laptop))).GetProperty("id").GetString()!;
        await using var hub1 = await Rt.HubProbe.StartAsync(F, Rt.CookieOf(laptop));
        await using var hub2 = await Rt.HubProbe.StartAsync(F, Rt.CookieOf(phone));
        await hub1.JoinAsync(id);
        await hub2.JoinAsync(id);
        // a ticket bound to the phone's login session, then Stop (erasure is refused while live; Stop invalidates the ticket)
        var ticket = (await (await PostAsync(phone, $"/sessions/{id}/audio-ticket")).BodyAsync()).GetProperty("ticket").GetString()!;
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(laptop, $"/sessions/{id}/stop")).StatusCode);
        await using var audio = await Rt.AudioClient.ConnectAsync(F, Rt.CookieOf(phone), id); // upgraded on the phone's login, hello not sent yet
        Assert.False(hub1.Closed.Task.IsCompleted || hub2.Closed.Task.IsCompleted);

        var sw = Stopwatch.StartNew();
        Assert.Equal(HttpStatusCode.OK, (await EraseAsync(laptop)).StatusCode);
        var closed = await Task.WhenAny(Task.WhenAll(hub1.Closed.Task, hub2.Closed.Task), Task.Delay(3000));
        Assert.True(hub1.Closed.Task.IsCompleted && hub2.Closed.Task.IsCompleted, "both hub connections must be closed by the push");
        Assert.True(sw.ElapsedMilliseconds < 2500, $"hub connections took {sw.ElapsedMilliseconds} ms (revalidation is an hour: only the push can do it)");
        // the revocation observers ran for every collected login session, once each
        Assert.Equal(sids.Order(), Fx.Revoked.Where(r => r.User == a.UserId).Select(r => r.Login).Order());
        // the account's audio socket can carry nothing: its hello is refused with 4401 (ticket and login session are gone)
        await audio.HelloAsync(ticket);
        Assert.Equal(4401, await audio.WaitCloseAsync(3000));
        // and no new upgrade is accepted for either login
        await (await Rt.UpgradeGetAsync(F, $"/ingest/sessions/{id}/audio", ApiFactory.Origin, Rt.CookieOf(phone))).AssertProblemAsync(HttpStatusCode.Unauthorized, "unauthenticated");
    }

    [Fact]
    public async Task Erasure_makes_no_outbound_request_and_its_logs_carry_no_id_email_name_subject_or_title_only_the_keyed_subject_hmac()
    {
        var canary = "CANARYACCT" + Guid.NewGuid().ToString("N")[..10];
        var a = await NewActorAsync();
        var course = await CourseAsync(a.Client, "Course " + canary);
        var s = await StartAsync(a.Client, course, title: "Lecture " + canary);
        var id = (await s.BodyAsync()).GetProperty("id").GetString()!;
        await SeedFinalsAsync(id, a.UserId, 2);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(a.Client, $"/sessions/{id}/stop")).StatusCode);
        var displayName = (await (await a.Client.GetAsync(Api + "/me")).BodyAsync()).GetProperty("displayName").GetString()!;
        var mark = Fx.Logs.Lines.Count;
        var outboundBefore = Fx.Outbound.Count;

        Assert.Equal(HttpStatusCode.OK, (await EraseAsync(a.Client)).StatusCode);
        Assert.True(await Rt.WaitAsync(() => Task.FromResult(Fx.Logs.Lines.Skip(mark).Any(l => l.Contains("account.erasure.completed", StringComparison.Ordinal)))));
        await Task.Delay(200);

        Assert.Equal(outboundBefore, Fx.Outbound.Count); // PO-15c: nothing leaves the host (any IHttpClientFactory client)
        var lines = Fx.Logs.Lines.Skip(mark).ToArray();
        Assert.True(lines.Length > 5, "Trace logging must be on for the canary to mean anything");
        var local = a.Email[..a.Email.IndexOf('@')];
        foreach (var needle in new[] { a.UserId.ToString("D"), a.UserId.ToString("N"), a.Email, local, displayName, "dev:" + a.Email, canary, course, course.Replace("-", ""), id, id.Replace("-", "") })
        {
            var bad = lines.Where(l => l.Contains(needle, StringComparison.OrdinalIgnoreCase)).Select(l => l.Length > 160 ? l[..160] : l).ToArray();
            Assert.True(bad.Length == 0, $"a log record carries an identifying value ({bad.Length}): {bad.FirstOrDefault()}");
        }
        var done = lines.Single(l => l.Contains("account.erasure.completed", StringComparison.Ordinal));
        var expected = F.Services.GetRequiredService<ErasureLedger>().SubjectHmac(a.UserId);
        Assert.Contains("SubjectHmac=" + expected, done);
        Assert.Matches("SubjectHmac=[0-9a-f]{64}", done);
        Assert.Contains("Counts=lectures=1,syllabi=0", done);
    }

    [Fact]
    public async Task After_erasure_the_same_dev_subject_signs_in_to_a_new_empty_account_with_a_new_id()
    {
        var a = await NewActorAsync();
        await CourseAsync(a.Client, "Old course");
        Assert.Equal(HttpStatusCode.OK, (await EraseAsync(a.Client)).StatusCode);
        var again = await F.LoginAsync(a.Email);
        var me = await (await again.GetAsync(Api + "/me")).BodyAsync();
        Assert.NotEqual(a.UserId, Guid.Parse(me.GetProperty("id").GetString()!));
        Assert.Equal(0, (await (await again.GetAsync(Api + "/courses")).BodyAsync()).GetProperty("items").GetArrayLength());
        Assert.Equal(0, await UserRowsAsync(a.UserId));
    }
}

/// <summary>Contract section 3 "Afterwards": in a database that held only this account, only the three named tables may hold rows, and none mentions it.</summary>
public sealed class AccountErasureEmptyDatabaseFactory : ApiFactory;

public class AccountErasureEmptyDatabaseTests(AccountErasureEmptyDatabaseFactory f) : NotesTestBase(f), IClassFixture<AccountErasureEmptyDatabaseFactory>
{
    [Fact]
    public async Task After_erasing_the_only_account_every_table_is_empty_except_spend_sign_ins_in_flight_and_the_key_ring()
    {
        _ = F.CreateClient();
        // the two fixed Development users have no data; removing them leaves a database whose only account is the one under test
        await F.ExecAsync("delete from identity.users where external_subject in ('dev:alice@dev.local', 'dev:bob@dev.local')");
        var (a, id) = await StoppedSessionAsync(finals: 3);
        Assert.Equal(HttpStatusCode.Accepted, (await PressAsync(a.Client, id)).StatusCode);
        Assert.Equal("Ready", (await WaitSettledAsync(a.Client, id)).GetProperty("status").GetString());
        var course = await F.TextAsync($"select id from courses.courses where user_id = '{a.UserId}'");
        var syl = await a.Client.SendAsync(new HttpRequestMessage(HttpMethod.Post, $"/api/v1/courses/{course}/syllabi")
        {
            Content = JsonContent.Create(new Dictionary<string, object?>
            {
                ["title"] = "BIO", ["termStart"] = "2026-08-24", ["termEnd"] = "2026-12-11", ["defaultTimezone"] = "America/New_York", ["allowDuplicate"] = false,
                ["noticeVersion"] = "draft-2026-10", ["attestation"] = new { accepted = true, acceptedAt = DateTimeOffset.UtcNow.ToString("O") },
                ["text"] = "BIO 101 Fall 2026\nMidterm exam: Oct 19, 2026 at 10:00 AM\nQuiz 2 due Oct 21, 2026\n",
            }),
            Headers = { { "Idempotency-Key", "k" + Guid.NewGuid().ToString("N") } },
        });
        Assert.Equal(HttpStatusCode.Accepted, syl.StatusCode);
        var tables = await DataSweep.TablesAsync(F);
        async Task<Dictionary<string, long>> NonEmptyAsync()
        {
            var d = new Dictionary<string, long>();
            foreach (var t in tables)
            {
                var n = await F.ScalarAsync($"select count(*) from \"{t[..t.IndexOf('.')]}\".\"{t[(t.IndexOf('.') + 1)..]}\"");
                if (n > 0) d[t] = n;
            }
            return d;
        }
        var before = await NonEmptyAsync();
        foreach (var t in new[] { "identity.users", "identity.sessions", "courses.courses", "lectures.lecture_sessions", "lectures.consent_records", "lectures.audit_events", "transcript.transcript_events", "ai.lecture_notes", "ai.ai_usage", "syllabus.syllabi", "syllabus.decision_audit", "syllabus.creation_counters" })
            Assert.True(before.ContainsKey(t), "setup did not populate " + t);

        var res = await a.Client.PostAsync("/api/v1/me/erasure", new StringContent("""{"confirm":{"deleteEverything":true}}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        await Task.Delay(300); // let a syllabus worker that was mid-run notice; it may not write anything for the account

        var after = await NonEmptyAsync();
        var unexpected = after.Keys.Where(t => !DeletionAndExportSweepTests.ErasureSurvivorTables.ContainsKey(t)).ToList();
        Assert.True(unexpected.Count == 0, "tables that still hold rows: " + string.Join(", ", unexpected.Select(t => t + " x" + after[t])));
        var mentions = await DataSweep.HitsAsync(F, [a.UserId.ToString("D"), a.UserId.ToString("N")]);
        Assert.Empty(mentions);
        Assert.Empty(await DataSweep.ExactHitsAsync(F, [a.Email]));
    }
}

public sealed class AccountErasureGoogleFactory : GoogleFactory;

/// <summary>The re-sign-in and the new-account rule with the real Google sign-in code path, against the fake Google handler (Production host).</summary>
public class AccountErasureGoogleTests(AccountErasureGoogleFactory f) : IClassFixture<AccountErasureGoogleFactory>
{
    private static string NewSub() => "1" + Random.Shared.NextInt64(100000000000000000, 999999999999999999);

    private async Task<HttpClient> SignInAsync(string sub)
    {
        var (res, _, _) = await f.SignInAsync(sub, ApiFactory.InvitedEmail);
        Assert.Equal("/signin?purpose=signin&outcome=signed_in", SignInDriver.Location(res));
        return f.WithCookie(SignInDriver.SessionCookie(res)!);
    }

    private static Task<HttpResponseMessage> EraseAsync(HttpClient c) =>
        c.PostAsync("/api/v1/me/erasure", new StringContent("""{"confirm":{"deleteEverything":true}}""", Encoding.UTF8, "application/json"));

    [Fact]
    public async Task A_stale_Google_sign_in_gets_reauth_required_a_real_re_sign_in_refreshes_it_and_the_same_subject_then_gets_a_new_empty_account()
    {
        var sub = NewSub();
        var first = await SignInAsync(sub);
        var oldId = Guid.Parse((await (await first.GetAsync("/api/v1/me")).BodyAsync()).GetProperty("id").GetString()!);
        Assert.Equal(HttpStatusCode.Created, (await first.PostAsJsonAsync("/api/v1/courses", new { name = "Old course" })).StatusCode);

        f.Clock.Advance(TimeSpan.FromSeconds(601));
        var stale = await first.GetAsync("/api/v1/me/data-controls");
        AccountSchemas.AssertValid("account-data-controls", await stale.Content.ReadAsStringAsync());
        Assert.False((await stale.BodyAsync()).GetProperty("recentSignIn").GetProperty("fresh").GetBoolean());
        await AccountSchemas.AssertProblemAsync(await EraseAsync(first), HttpStatusCode.Forbidden, "reauth_required");

        // "Sign in with Google again to continue": the ordinary auth.v1 sign-in, a new login session
        var again = await SignInAsync(sub);
        Assert.Equal(oldId, Guid.Parse((await (await again.GetAsync("/api/v1/me")).BodyAsync()).GetProperty("id").GetString()!));
        Assert.True((await (await again.GetAsync("/api/v1/me/data-controls")).BodyAsync()).GetProperty("recentSignIn").GetProperty("fresh").GetBoolean());
        var (tokenCalls, jwksCalls) = (f.Fake.TokenCalls, f.Fake.JwksCalls);
        var res = await EraseAsync(again);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal((tokenCalls, jwksCalls), (f.Fake.TokenCalls, f.Fake.JwksCalls)); // PO-15c: erasure calls nothing at Google
        Assert.Equal(0, await f.ScalarAsync($"select count(*) from identity.users where id = '{oldId}'"));
        await (await first.GetAsync("/api/v1/me")).AssertProblemAsync(HttpStatusCode.Unauthorized, "unauthenticated");

        // PO-20cl 2: the same Google account signs in again to a new, empty account with a new id
        var fresh = await SignInAsync(sub);
        var newId = Guid.Parse((await (await fresh.GetAsync("/api/v1/me")).BodyAsync()).GetProperty("id").GetString()!);
        Assert.NotEqual(oldId, newId);
        Assert.Equal(0, (await (await fresh.GetAsync("/api/v1/courses")).BodyAsync()).GetProperty("items").GetArrayLength());
        Assert.Equal(1, await f.ScalarAsync($"select count(*) from identity.users where external_subject = 'google:{sub}'"));
    }
}
