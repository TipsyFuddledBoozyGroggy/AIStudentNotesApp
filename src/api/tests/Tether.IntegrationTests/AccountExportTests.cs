using System.Data.Common;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Npgsql;
using Tether.Identity.Account;
using Tether.IntegrationTests.Infrastructure;
using Tether.SharedKernel.Account;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tether.IntegrationTests;

/// <summary>
/// A test-only exporter that runs after the real ones (its module name sorts last) and does nothing unless a test sets a hook for one of its
/// users: report a size, list items, add members, wait at a gate, throw, try to write. It is how the export core's failure, timing and snapshot
/// paths are reached before the module exporters of run 2 exist. Never registered outside these fixtures.
/// </summary>
public sealed class ProbeExporter : IAccountDataExporter
{
    public string Module => "zz-probe";
    public HashSet<Guid> Users { get; } = [];
    public Func<DbTransaction, Guid, CancellationToken, Task<ExportMeasure>>? OnMeasure { get; set; }
    public Func<DbTransaction, Guid, CancellationToken, Task<IReadOnlyList<ExportItem>>>? OnList { get; set; }
    public Func<DbTransaction, Guid, ExportItem, IExportWriter, CancellationToken, Task>? OnItem { get; set; }
    public Func<DbTransaction, Guid, IExportWriter, CancellationToken, Task>? OnAccount { get; set; }

    public void Reset()
    {
        lock (Users) Users.Clear();
        OnMeasure = null; OnList = null; OnItem = null; OnAccount = null;
    }

    public void Watch(params Guid[] users) { lock (Users) foreach (var u in users) Users.Add(u); }
    private bool Mine(Guid u) { lock (Users) return Users.Contains(u); }

    public Task<ExportMeasure> MeasureAsync(DbTransaction t, Guid u, IReadOnlyList<ExportItem> items, CancellationToken ct) =>
        Mine(u) && OnMeasure is { } f ? f(t, u, ct) : Task.FromResult(ExportMeasure.None);
    public Task<IReadOnlyList<ExportItem>> ListItemsAsync(DbTransaction t, Guid u, CancellationToken ct) =>
        Mine(u) && OnList is { } f ? f(t, u, ct) : Task.FromResult<IReadOnlyList<ExportItem>>([]);
    public Task WriteItemAsync(DbTransaction t, Guid u, ExportItem item, IExportWriter w, CancellationToken ct) =>
        Mine(u) && OnItem is { } f ? f(t, u, item, w, ct) : Task.CompletedTask;
    public Task WriteAccountAsync(DbTransaction t, Guid u, IExportWriter w, CancellationToken ct) =>
        Mine(u) && OnAccount is { } f ? f(t, u, w, ct) : Task.CompletedTask;
}

/// <summary>
/// The export host: the per-minute export bucket lifted (its 429 is tested in <see cref="AccountErasureTests"/> with the real value), the
/// in-process limits at their contract values, every log category at Trace through a capturing provider (the canary), and the probe exporter.
/// Mock providers only.
/// </summary>
public class AccountExportFactory : ApiFactory
{
    public LogCanaryTests.CapturingProvider Logs { get; } = new();
    public ProbeExporter Probe { get; } = new();
    protected virtual IEnumerable<KeyValuePair<string, string?>> More => [];
    protected override int MaxPoolSize => RacePool.Size;
    protected override IEnumerable<KeyValuePair<string, string?>> Settings =>
    [
        new("RateLimiting:AccountExportPermitPerMinute", "100000"),
        new("RateLimiting:AccountErasurePermitPerMinute", "100000"),
        .. LogPipelineCanary.TraceEverything(ConnectionString),
        .. More,
    ];

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(s =>
        {
            s.AddSingleton<ILoggerProvider>(Logs);
            s.AddSingleton<IAccountDataExporter>(Probe);
        });
    }
}

/// <summary>
/// AXR-08: each timing host lowers ONE clock (they can only be lowered) and keeps the other two at their contract values, so a slow runner
/// cannot turn one cut into another. The tests assert the logged cause and only wide upper bounds.
/// </summary>
public sealed class AccountExportFlushGapFactory : AccountExportFactory
{
    protected override IEnumerable<KeyValuePair<string, string?>> More => [new("Account:Export:FlushGapMilliseconds", "1000")];
}

public sealed class AccountExportBudgetFactory : AccountExportFactory
{
    protected override IEnumerable<KeyValuePair<string, string?>> More => [new("Account:Export:BudgetMilliseconds", "4000")];
}

public sealed class AccountExportPreCheckFactory : AccountExportFactory
{
    protected override IEnumerable<KeyValuePair<string, string?>> More => [new("Account:Export:PreCheckMilliseconds", "1000")];
}

/// <summary>The same host with the stored-text cap lowered to 400 bytes, and the records-row and unit limits to 12 and 3, so real rows reach them.</summary>
public sealed class AccountExportSmallCapFactory : AccountExportFactory
{
    public const int Cap = 400, RecordRows = 12, Units = 3;
    protected override IEnumerable<KeyValuePair<string, string?>> More =>
    [
        new("Account:Export:MaxStoredTextBytes", Cap.ToString()), new("Account:Export:MaxRecordRows", RecordRows.ToString()), new("Account:Export:MaxUnits", Units.ToString()),
    ];
}

/// <summary>Shared helpers: the request, a raw read that survives a cut connection, and the archive checks of contract section 4.</summary>
public abstract class AccountExportTestBase(ApiFactory f) : LectureTestBase(f)
{
    protected const string Api = "/api/v1";
    protected static readonly byte[] EndRecord = [0x50, 0x4B, 0x05, 0x06];

    protected static HttpRequestMessage Export(string? body = "{}", string? site = null, string type = "application/json")
    {
        var r = new HttpRequestMessage(HttpMethod.Post, Api + "/me/export");
        if (body is not null) r.Content = new StringContent(body, Encoding.UTF8, type);
        if (site is not null) r.Headers.TryAddWithoutValidation("Sec-Fetch-Site", site);
        return r;
    }

    protected sealed record Raw(HttpResponseMessage? Response, byte[] Body, bool Cut);

    /// <summary>Sends the export and reads the body as it streams. A cut connection is a result, not an exception.</summary>
    protected static async Task<Raw> ExportRawAsync(HttpClient c, HttpRequestMessage? request = null)
    {
        HttpResponseMessage res;
        try { res = await c.SendAsync(request ?? Export(), HttpCompletionOption.ResponseHeadersRead); }
        catch (Exception) { return new Raw(null, [], true); }
        var ms = new MemoryStream();
        try
        {
            await using var s = await res.Content.ReadAsStreamAsync();
            await s.CopyToAsync(ms);
        }
        catch (Exception) { return new Raw(res, ms.ToArray(), true); }
        return new Raw(res, ms.ToArray(), false);
    }

    /// <summary>A cut export gives its limiter slot back a moment after the client sees the cut (the server logs, aborts, then releases).</summary>
    protected async Task SettleAsync()
    {
        var limiter = F.Services.GetRequiredService<ExportLimiter>();
        for (var i = 0; i < 150 && limiter.InFlight > 0; i++) await Task.Delay(20);
        Assert.Equal(0, limiter.InFlight);
    }

    /// <summary>
    /// <paramref name="count"/> stopped lectures in one course, each with its consent record and <paramref name="finals"/> transcript finals (5 s
    /// apart), written in ONE statement (data-modifying CTEs; the foreign keys are checked at its end). Synthetic text only. Returns the
    /// lecture ids, oldest first.
    /// </summary>
    protected async Task<List<Guid>> SeedLecturesAsync(Guid userId, string courseId, int count, int finals)
    {
        await using var conn = new NpgsqlConnection(F.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            WITH s AS MATERIALIZED (SELECT gen_random_uuid() AS sid, gen_random_uuid() AS cid, g, now() - make_interval(days => @n - g + 1) AS t FROM generate_series(1, @n) g),
            cr AS (INSERT INTO lectures.consent_records (id, user_id, course_id, session_id, kind, text_version, course_attested, acknowledged_at)
                   SELECT cid, @u, @c, sid, 'mic_recording', 'consent-draft-v2', true, t FROM s RETURNING id),
            ls AS (INSERT INTO lectures.lecture_sessions (id, user_id, course_id, title, state, started_at, stopped_at, consent_record_id, demo_source)
                   SELECT sid, @u, @c, 'Seeded lecture ' || g, 'Stopped', t, t + interval '1 hour', cid, true FROM s RETURNING id),
            tr AS (INSERT INTO transcript.transcript_events (session_id, seq, user_id, kind, segment_no, start_ms, end_ms, text, confidence, provider, occurred_at)
                   SELECT sid, k, @u, 'Final', k, (k - 1) * 5000, (k - 1) * 5000 + 4500, 'Seeded sentence ' || k || ' of lecture ' || g || '.', 0.9, 'replay-demo',
                          t + make_interval(secs => k * 5) FROM s, generate_series(1, @f) k RETURNING 1)
            SELECT sid FROM s ORDER BY g
            """, conn);
        cmd.Parameters.AddWithValue("u", userId);
        cmd.Parameters.AddWithValue("c", Guid.Parse(courseId));
        cmd.Parameters.AddWithValue("n", count);
        cmd.Parameters.AddWithValue("f", finals);
        var ids = new List<Guid>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) ids.Add(r.GetGuid(0));
        return ids;
    }

    protected static bool HasEndRecord(byte[] body) =>
        body.Length >= 22 && body.AsSpan(body.Length - 22, 4).SequenceEqual(EndRecord);

    protected static bool ContainsEndRecordAnywhere(byte[] body) => body.AsSpan().IndexOf(EndRecord) >= 0;

    protected sealed record Archive(byte[] Raw, List<(string Path, byte[] Bytes)> Entries, JsonObject Manifest)
    {
        public string Text(string path) => Encoding.UTF8.GetString(Entries.Single(e => e.Path == path).Bytes);
        public JsonElement Json(string path) => JsonDocument.Parse(Text(path)).RootElement.Clone();
        public string AllText => string.Join("\n", Entries.Select(e => Encoding.UTF8.GetString(e.Bytes)));
    }

    /// <summary>A complete export: 200, the contract's headers, a whole archive with manifest.json last and its hashes matching.</summary>
    protected async Task<Archive> ExportOkAsync(HttpClient c)
    {
        var raw = await ExportRawAsync(c);
        Assert.False(raw.Cut, "the export was cut short");
        var res = raw.Response!;
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("application/zip", res.Content.Headers.ContentType?.MediaType);
        Assert.Null(res.Content.Headers.ContentLength);
        // exactly the contract's header: UTC date, no other variable part
        Assert.Equal($"attachment; filename=\"tether-data-{F.Clock.GetUtcNow().UtcDateTime:yyyy-MM-dd}.zip\"", res.Content.Headers.GetValues("Content-Disposition").Single());
        Assert.Contains("no-store", res.Headers.CacheControl!.ToString());
        Assert.Equal("nosniff", res.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("no-referrer", res.Headers.GetValues("Referrer-Policy").Single());
        return Read(raw.Body);
    }

    protected static Archive Read(byte[] body)
    {
        // the end record is exactly the last 22 bytes: no archive comment (its length, the last two bytes, is 0)
        Assert.True(HasEndRecord(body), "no end record in the last 22 bytes");
        Assert.Equal(0, body[^2] | (body[^1] << 8));
        using var zip = new ZipArchive(new MemoryStream(body), ZipArchiveMode.Read);
        Assert.Equal("", zip.Comment);
        var entries = zip.Entries.Select(e =>
        {
            using var s = e.Open();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return (e.FullName, ms.ToArray());
        }).ToList();
        Assert.Equal(entries.Count, entries.Select(e => e.FullName).Distinct().Count());
        Assert.Equal("manifest.json", entries[^1].FullName);
        var manifestText = Encoding.UTF8.GetString(entries[^1].Item2);
        AccountSchemas.AssertValid("export-manifest", manifestText);
        var manifest = JsonNode.Parse(manifestText)!.AsObject();
        var files = manifest["files"]!.AsArray();
        // every other entry, in archive order, with its size and SHA-256
        Assert.Equal(entries.Take(entries.Count - 1).Select(e => e.FullName), files.Select(f => f!["path"]!.GetValue<string>()));
        foreach (var (file, entry) in files.Zip(entries))
        {
            Assert.Equal(entry.Item2.LongLength, file!["bytes"]!.GetValue<long>());
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(entry.Item2)), file["sha256"]!.GetValue<string>());
        }
        Assert.True(manifest["complete"]!.GetValue<bool>());
        return new Archive(body, entries.Select(e => (e.FullName, e.Item2)).ToList(), manifest);
    }

    protected static async Task<string> NamedCourseAsync(HttpClient c, string name, string? code = null, string? term = null, string? instructor = null, string? color = null)
    {
        var res = await c.PostAsJsonAsync(Api + "/courses", new { name, code, term, instructor, color });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        return (await res.BodyAsync()).GetProperty("id").GetString()!;
    }
}

/// <summary>
/// account.v1 section 4 and 5, <c>POST /me/export</c>, run 1 (the JSON core with the Identity and Courses exporters), through the real host on
/// the mock stack. The check order up to the body (with the real per-minute bucket) is in <see cref="AccountErasureTests"/>.
/// </summary>
[Collection(RacePool.Name)]
public class AccountExportTests : AccountExportTestBase, IClassFixture<AccountExportFactory>
{
    private readonly AccountExportFactory _fx;
    public AccountExportTests(AccountExportFactory f) : base(f) { _fx = f; f.Probe.Reset(); }

    private ProbeExporter Probe => _fx.Probe;

    [Fact]
    public void The_test_server_refuses_synchronous_IO_so_the_archive_must_stream_with_async_writes_only()
    {
        Assert.False(_fx.Server.AllowSynchronousIO);
    }

    [Fact]
    public async Task A_complete_export_without_lectures_has_the_account_files_records_and_pages_then_the_manifest_and_every_file_validates()
    {
        var a = await NewActorAsync();
        var plain = await NamedCourseAsync(a.Client, "Biology 101");
        var full = await NamedCourseAsync(a.Client, "Statistik für Anfänger <b>&</b>", "STAT-1", "Fall 2026", "Dr. Example", "#A1B2C3");

        var zip = await ExportOkAsync(a.Client);
        Assert.Equal(["README.txt", "data/account.json", "data/courses.json", "data/records.json", "records.html", "index.html", "manifest.json"],
            zip.Entries.Select(e => e.Path).ToList());
        AccountSchemas.AssertValid("export-records", zip.Text("data/records.json"));
        Assert.Equal(2, zip.Manifest["counts"]!["courses"]!.GetValue<int>());
        Assert.Equal(0, zip.Manifest["counts"]!["lectures"]!.GetValue<int>());
        Assert.Equal(0, zip.Manifest["counts"]!["syllabi"]!.GetValue<int>());
        Assert.Equal("tether.export.v1", zip.Manifest["format"]!.GetValue<string>());

        AccountSchemas.AssertValid("export-account", zip.Text("data/account.json"));
        AccountSchemas.AssertValid("export-courses", zip.Text("data/courses.json"));

        var account = zip.Json("data/account.json");
        Assert.Equal(zip.Manifest["generatedAt"]!.GetValue<string>(), account.GetProperty("exportedAt").GetString());
        var me = account.GetProperty("account");
        Assert.Equal(a.Email, me.GetProperty("email").GetString());
        Assert.Equal(await F.TextAsync($"select display_name from identity.users where id = '{a.UserId}'"), me.GetProperty("displayName").GetString());
        Assert.Equal("dev", me.GetProperty("signInProvider").GetString());
        Assert.Equal(JsonValueKind.Null, me.GetProperty("schoolOrWorkAccount").ValueKind);
        Assert.Equal(DateTimeOffset.Parse(await F.TextAsync($"select to_char(created_at at time zone 'UTC', 'YYYY-MM-DD\"T\"HH24:MI:SS.US\"Z\"') from identity.users where id = '{a.UserId}'") ?? ""),
            me.GetProperty("createdAt").GetDateTimeOffset());

        var courses = zip.Json("data/courses.json").GetProperty("courses").EnumerateArray().ToList();
        Assert.Equal([plain, full], courses.Select(c => c.GetProperty("id").GetString()!).ToList());
        var p = courses[0];
        Assert.Equal("Biology 101", p.GetProperty("name").GetString());
        Assert.All(new[] { "code", "term", "instructor", "color" }, k => Assert.Equal(JsonValueKind.Null, p.GetProperty(k).ValueKind));
        var q = courses[1];
        Assert.Equal("Statistik für Anfänger <b>&</b>", q.GetProperty("name").GetString());
        Assert.Equal("STAT-1", q.GetProperty("code").GetString());
        Assert.Equal("Fall 2026", q.GetProperty("term").GetString());
        Assert.Equal("Dr. Example", q.GetProperty("instructor").GetString());
        Assert.Equal("#A1B2C3", q.GetProperty("color").GetString());
        Assert.Equal(JsonValueKind.Null, q.GetProperty("archivedAt").ValueKind);
        // the raw file never carries markup characters as such (they are escaped), while the letters are written as themselves
        Assert.DoesNotContain("<b>", zip.Text("data/courses.json"));
        Assert.Contains("für Anfänger", zip.Text("data/courses.json"));

        // README.txt: what is and is not included, in plain words (contract section 4)
        var readme = zip.Text("README.txt");
        foreach (var phrase in new[] { "WHAT IS INCLUDED", "WHAT IS NOT INCLUDED", "Audio. Tether never stores lecture audio.", "sign-in sessions", "encryption keys",
                     "Sign-ins that were still in progress", "Drafts and settings kept only in a web browser", "made by AI from your transcript", "manifest.json",
                     "Tether's total AI spending", "Google account" })
            Assert.Contains(phrase, readme);
        Assert.DoesNotContain(a.Email, readme);
        Assert.True(readme.All(ch => ch < 128), "README.txt is plain ASCII");
    }

    [Fact]
    public async Task Archived_courses_are_exported_with_their_archive_time()
    {
        var a = await NewActorAsync();
        var id = await NamedCourseAsync(a.Client, "Hidden course");
        await F.ExecAsync($"update courses.courses set archived_at = now() where id = '{id}'");
        var zip = await ExportOkAsync(a.Client);
        var c = zip.Json("data/courses.json").GetProperty("courses").EnumerateArray().Single();
        Assert.Equal(id, c.GetProperty("id").GetString());
        Assert.Equal(JsonValueKind.String, c.GetProperty("archivedAt").ValueKind);
        AccountSchemas.AssertValid("export-courses", zip.Text("data/courses.json"));
    }

    [Fact]
    public async Task A_google_account_reports_its_provider_and_the_school_or_work_flag_and_never_its_subject()
    {
        foreach (var flag in new bool?[] { true, false })
        {
            var a = await NewActorAsync();
            var subject = "google:" + Guid.NewGuid().ToString("N");
            await F.ExecAsync($"update identity.users set external_subject = '{subject}', hosted_domain_present = {(flag == true ? "true" : "false")} where id = '{a.UserId}'");
            var zip = await ExportOkAsync(a.Client);
            AccountSchemas.AssertValid("export-account", zip.Text("data/account.json"));
            var me = zip.Json("data/account.json").GetProperty("account");
            Assert.Equal("google", me.GetProperty("signInProvider").GetString());
            Assert.Equal(flag, me.GetProperty("schoolOrWorkAccount").GetBoolean());
            Assert.DoesNotContain(subject["google:".Length..], zip.AllText);
            Assert.DoesNotContain("google:", zip.AllText);
        }
    }

    [Fact]
    public async Task The_body_streams_the_client_reads_the_readme_while_the_server_is_still_working()
    {
        var a = await NewActorAsync();
        Probe.Watch(a.UserId);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reachedGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Probe.OnAccount = async (_, _, _, ct) => { reachedGate.TrySetResult(); await gate.Task.WaitAsync(TimeSpan.FromSeconds(8), ct); };

        var res = await a.Client.SendAsync(Export(), HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        await using var s = await res.Content.ReadAsStreamAsync();
        var seen = new MemoryStream();
        var buf = new byte[4096];
        // the first entry (README.txt) arrives while the export waits at the gate: nothing is buffered until the end
        await reachedGate.Task.WaitAsync(TimeSpan.FromSeconds(10));
        while (seen.Length < 30 || !Encoding.ASCII.GetString(seen.ToArray()).Contains("README.txt"))
        {
            var n = await s.ReadAsync(buf).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(n > 0, "the stream ended before README.txt arrived");
            seen.Write(buf, 0, n);
        }
        Assert.False(gate.Task.IsCompleted);
        Assert.Equal(new byte[] { 0x50, 0x4B, 0x03, 0x04 }, seen.ToArray()[..4]); // a local file header, sent before the export finished
        gate.SetResult();
        await s.CopyToAsync(seen);
        Read(seen.ToArray());
    }

    [Fact]
    public async Task The_export_reads_one_read_only_repeatable_read_snapshot_a_later_commit_is_not_in_it_and_a_write_is_refused()
    {
        var a = await NewActorAsync();
        await NamedCourseAsync(a.Client, "Before the snapshot");
        Probe.Watch(a.UserId);
        string? isolation = null, readOnly = null, writeState = null;
        Probe.OnMeasure = async (tx, u, ct) =>
        {
            // the snapshot was taken by the first exporter's statement; this commit lands after it
            await F.ExecAsync($"insert into courses.courses (id, user_id, name, created_at, updated_at) values (gen_random_uuid(), '{u}', 'After the snapshot', now(), now())");
            await using var cmd = tx.Connection!.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "select current_setting('transaction_isolation'), current_setting('transaction_read_only')";
            await using (var r = await cmd.ExecuteReaderAsync(ct)) { await r.ReadAsync(ct); isolation = r.GetString(0); readOnly = r.GetString(1); }
            cmd.CommandText = "savepoint probe";
            await cmd.ExecuteNonQueryAsync(ct);
            cmd.CommandText = $"insert into courses.courses (id, user_id, name, created_at, updated_at) values (gen_random_uuid(), '{u}', 'Written by the export', now(), now())";
            try { await cmd.ExecuteNonQueryAsync(ct); writeState = "written"; }
            catch (PostgresException pg) { writeState = pg.SqlState; }
            cmd.CommandText = "rollback to savepoint probe";
            await cmd.ExecuteNonQueryAsync(ct);
            return ExportMeasure.None;
        };
        var zip = await ExportOkAsync(a.Client);
        Assert.Equal("repeatable read", isolation);
        Assert.Equal("on", readOnly);
        Assert.Equal(PostgresErrorCodes.ReadOnlySqlTransaction, writeState);
        var names = zip.Json("data/courses.json").GetProperty("courses").EnumerateArray().Select(c => c.GetProperty("name").GetString()).ToList();
        Assert.Equal(["Before the snapshot"], names);
        Assert.Equal(1, zip.Manifest["counts"]!["courses"]!.GetValue<int>());
        Assert.Equal(0, await F.ScalarAsync($"select count(*) from courses.courses where user_id = '{a.UserId}' and name = 'Written by the export'"));

        Probe.Reset();
        var next = await ExportOkAsync(a.Client);
        Assert.Equal(2, next.Json("data/courses.json").GetProperty("courses").GetArrayLength());
    }

    [Fact]
    public async Task A_failure_after_the_first_byte_cuts_the_connection_and_the_archive_has_no_end_record_and_no_manifest()
    {
        var a = await NewActorAsync();
        await NamedCourseAsync(a.Client, "Biology 101");
        Probe.Watch(a.UserId);
        Probe.OnAccount = (_, _, _, _) => throw new InvalidOperationException("forced failure with a canary " + a.Email);
        var before = _fx.Logs.Lines.Count;
        var raw = await ExportRawAsync(a.Client);
        Assert.True(raw.Cut, "the connection must be aborted, not ended cleanly");
        Assert.Equal(HttpStatusCode.OK, raw.Response!.StatusCode); // the status was already sent and cannot change
        Assert.True(raw.Body.Length > 0, "README.txt was sent before the failure");
        Assert.False(ContainsEndRecordAnywhere(raw.Body), "a cut-short archive must have no end record");
        Assert.DoesNotContain("manifest.json", Encoding.ASCII.GetString(raw.Body));
        var lines = _fx.Logs.Lines.Skip(before).ToList();
        Assert.Contains(lines, l => l.Contains("account.export.aborted", StringComparison.Ordinal) && l.Contains("InvalidOperationException", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains(a.Email, StringComparison.OrdinalIgnoreCase)); // the exception message is never logged

        // a failure while an item is written: the same
        await SettleAsync();
        Probe.Reset();
        Probe.Watch(a.UserId);
        await SeedLecturesAsync(a.UserId, await NamedCourseAsync(a.Client, "With a lecture"), 1, 3);
        Probe.OnItem = (_, _, item, _, _) => item.Kind == ExportItemKind.Lecture ? throw new TimeoutException() : Task.CompletedTask;
        raw = await ExportRawAsync(a.Client);
        Assert.True(raw.Cut);
        Assert.Contains("data/courses.json", Encoding.ASCII.GetString(raw.Body));
        Assert.False(ContainsEndRecordAnywhere(raw.Body));

        // the limiter slot was given back both times
        await SettleAsync();
        Probe.Reset();
        await ExportOkAsync(a.Client);
    }

    [Fact]
    public async Task A_failure_before_the_first_byte_is_500_internal_error_with_no_zip_headers()
    {
        var a = await NewActorAsync();
        Probe.Watch(a.UserId);
        Probe.OnList = (_, _, _) => throw new InvalidOperationException("listing failed " + a.Email);
        var before = _fx.Logs.Lines.Count;
        var res = await a.Client.SendAsync(Export());
        await AccountSchemas.AssertProblemAsync(res, HttpStatusCode.InternalServerError, "internal_error");
        Assert.Null(res.Content.Headers.ContentDisposition);
        Assert.Equal("no-store", res.Headers.CacheControl!.ToString());
        var lines = _fx.Logs.Lines.Skip(before).ToList();
        Assert.Contains(lines, l => l.Contains("account.export.failed: failure during listing", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains(a.Email, StringComparison.OrdinalIgnoreCase));
        await SettleAsync();
        Probe.Reset();
        await ExportOkAsync(a.Client); // the slot was given back
    }

    [Fact]
    public async Task A_module_that_adds_a_json_member_to_a_course_item_fails_the_export_rather_than_invent_a_file()
    {
        var a = await NewActorAsync();
        await NamedCourseAsync(a.Client, "Biology 101");
        Probe.Watch(a.UserId);
        Probe.OnItem = (_, _, item, w, _) => { if (item.Kind == ExportItemKind.Course) w.Member("probe", null); return Task.CompletedTask; };
        var raw = await ExportRawAsync(a.Client);
        Assert.True(raw.Cut);
        Assert.False(ContainsEndRecordAnywhere(raw.Body));
    }

    [Fact]
    public async Task Too_much_stored_text_or_a_lecture_over_20000_transcript_rows_is_413_export_too_large_before_any_byte()
    {
        var a = await NewActorAsync();
        await NamedCourseAsync(a.Client, "Biology 101");
        Probe.Watch(a.UserId);
        // the real modules' stored text: the identity row and the course row (every module counts towards the one total)
        var real = await F.ScalarAsync($"select (select octet_length(email) + octet_length(display_name) from identity.users where id = '{a.UserId}') + " +
                                       $"(select sum(octet_length(name)) from courses.courses where user_id = '{a.UserId}')");
        Assert.True(real > 0);
        Probe.OnMeasure = (_, _, _) => Task.FromResult(new ExportMeasure(ExportOptions.ContractMaxStoredTextBytes - real, ExportOptions.ContractMaxTranscriptRowsPerLecture));
        await ExportOkAsync(a.Client); // exactly at both caps: allowed ("more than")

        foreach (var m in new[] { new ExportMeasure(ExportOptions.ContractMaxStoredTextBytes - real + 1, 0), new ExportMeasure(0, ExportOptions.ContractMaxTranscriptRowsPerLecture + 1) })
        {
            Probe.OnMeasure = (_, _, _) => Task.FromResult(m);
            var res = await a.Client.SendAsync(Export());
            await AccountSchemas.AssertProblemAsync(res, HttpStatusCode.RequestEntityTooLarge, "export_too_large");
            Assert.Equal(AccountProblems.ExportTooLargeText, (await res.BodyAsync()).GetProperty("detail").GetString());
            Assert.Null(res.Content.Headers.ContentDisposition);
            Assert.Equal("no-store", res.Headers.CacheControl!.ToString());
        }
    }

    [Fact]
    public async Task Each_in_process_limit_answers_429_with_Retry_After_one_in_flight_per_user_two_in_total_five_per_hour()
    {
        var limiter = _fx.Services.GetRequiredService<ExportLimiter>();
        var a = await NewActorAsync();
        var b = await NewActorAsync();
        var c = await NewActorAsync();
        Probe.Watch(a.UserId, b.UserId);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = 0;
        Probe.OnAccount = async (_, _, _, ct) => { Interlocked.Increment(ref waiting); await gate.Task.WaitAsync(TimeSpan.FromSeconds(9), ct); };
        var first = ExportRawAsync(a.Client);
        var second = ExportRawAsync(b.Client);
        try
        {
            for (var i = 0; i < 200 && Volatile.Read(ref waiting) < 2; i++) await Task.Delay(25);
            Assert.Equal(2, Volatile.Read(ref waiting));
            Assert.Equal(2, limiter.InFlight);

            // 1 in flight per user
            var again = await a.Client.SendAsync(Export());
            await AccountSchemas.AssertProblemAsync(again, HttpStatusCode.TooManyRequests, "rate_limited");
            Assert.InRange(int.Parse(again.Headers.GetValues("Retry-After").Single()), 1, ExportOptions.ContractBudgetSeconds);
            // 2 in flight in total
            var third = await c.Client.SendAsync(Export());
            await AccountSchemas.AssertProblemAsync(third, HttpStatusCode.TooManyRequests, "rate_limited");
            Assert.InRange(int.Parse(third.Headers.GetValues("Retry-After").Single()), 1, ExportOptions.ContractBudgetSeconds);
        }
        finally { gate.TrySetResult(); }
        Read((await first).Body);
        Read((await second).Body);
        Assert.Equal(0, limiter.InFlight);
        await ExportOkAsync(c.Client); // the refused attempt did not count and the slots are free again

        // 5 per rolling hour per user (a counts 1 so far, c counts 1): four more for a, then 429 until the oldest leaves the hour
        Probe.Reset();
        for (var i = 0; i < 4; i++) await ExportOkAsync(a.Client);
        var sixth = await a.Client.SendAsync(Export());
        await AccountSchemas.AssertProblemAsync(sixth, HttpStatusCode.TooManyRequests, "rate_limited");
        Assert.InRange(int.Parse(sixth.Headers.GetValues("Retry-After").Single()), 3500, 3600);
        await ExportOkAsync(c.Client); // another user is not affected
        // the refusals were answered after the body checks: a bad body is still 400, not 429
        await AccountSchemas.AssertProblemAsync(await a.Client.SendAsync(Export("""{"x":1}""")), HttpStatusCode.BadRequest, "validation_failed");
        F.Clock.Advance(TimeSpan.FromHours(1));
        var fresh = await F.LoginAsync(a.Email); // the same account, a new login (the old one is still valid, this just keeps the test simple)
        await ExportOkAsync(fresh);
    }

    [Fact]
    public async Task The_checks_of_section_1_401_403_415_413_400_and_405_answer_before_the_export_and_write_nothing()
    {
        var a = await NewActorAsync();
        var limiter = _fx.Services.GetRequiredService<ExportLimiter>();
        await AccountSchemas.AssertProblemAsync(await F.NewClient().SendAsync(Export()), HttpStatusCode.Unauthorized, "unauthenticated");
        var foreign = F.NewClient(withOrigin: false);
        foreign.DefaultRequestHeaders.Add("Origin", "https://evil.example");
        foreign.DefaultRequestHeaders.Add("Cookie", a.Client.DefaultRequestHeaders.GetValues("Cookie").Single());
        await AccountSchemas.AssertProblemAsync(await foreign.SendAsync(Export()), HttpStatusCode.Forbidden, "csrf_failed");
        foreach (var site in new[] { "cross-site", "same-site", "Same-Origin", "same-origin, none" })
            await AccountSchemas.AssertProblemAsync(await a.Client.SendAsync(Export(site: site)), HttpStatusCode.Forbidden, "csrf_failed");
        await AccountSchemas.AssertProblemAsync(await a.Client.SendAsync(Export("{}", type: "text/plain")), HttpStatusCode.UnsupportedMediaType, "unsupported_media_type");
        await AccountSchemas.AssertProblemAsync(await a.Client.SendAsync(Export(null)), HttpStatusCode.UnsupportedMediaType, "unsupported_media_type");
        await AccountSchemas.AssertProblemAsync(await a.Client.SendAsync(Export("{" + new string(' ', 1100) + "}")), HttpStatusCode.RequestEntityTooLarge, "payload_too_large");
        foreach (var bad in new[] { "", "[]", "null", """{"include":"all"}""", """{"a":1,"a":1}""", "{} {}", "{,}", "\"{}\"" })
            await AccountSchemas.AssertProblemAsync(await a.Client.SendAsync(Export(bad)), HttpStatusCode.BadRequest, "validation_failed");
        await AccountSchemas.AssertProblemAsync(await a.Client.GetAsync(Api + "/me/export"), HttpStatusCode.MethodNotAllowed, "method_not_allowed");
        await AccountSchemas.AssertProblemAsync(await a.Client.PutAsync(Api + "/me/export", null), HttpStatusCode.MethodNotAllowed, "method_not_allowed");
        await AccountSchemas.AssertProblemAsync(await F.NewClient().GetAsync(Api + "/me/export"), HttpStatusCode.Unauthorized, "unauthenticated");
        // none of them took a slot or counted towards the hour: five exports still go through
        Assert.Equal(0, limiter.InFlight);
        for (var i = 0; i < 5; i++) await ExportOkAsync(a.Client);
        // both allowed Fetch Metadata values pass
        var b = await NewActorAsync();
        foreach (var site in new[] { "same-origin", "none" })
        {
            var raw = await ExportRawAsync(b.Client, Export(site: site));
            Assert.Equal(HttpStatusCode.OK, raw.Response!.StatusCode);
            Read(raw.Body);
        }
    }

    [Fact]
    public async Task An_erasure_of_the_same_user_aborts_the_export_in_flight_without_an_end_record()
    {
        var a = await NewActorAsync();
        await NamedCourseAsync(a.Client, "Biology 101");
        Probe.Watch(a.UserId);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Probe.OnAccount = async (_, _, _, ct) => { reached.TrySetResult(); await Task.Delay(TimeSpan.FromSeconds(30), ct); };
        var before = _fx.Logs.Lines.Count;
        var export = ExportRawAsync(a.Client);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var erase = new HttpRequestMessage(HttpMethod.Post, Api + "/me/erasure") { Content = new StringContent("""{"confirm":{"deleteEverything":true}}""", Encoding.UTF8, "application/json") };
        Assert.Equal(HttpStatusCode.OK, (await a.Client.SendAsync(erase)).StatusCode);
        var raw = await export.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(8), "the export must end at the erasure, not at its flush gap or its budget");
        Assert.True(raw.Cut);
        Assert.False(ContainsEndRecordAnywhere(raw.Body));
        Assert.Equal(0, await F.ScalarAsync($"select count(*) from identity.users where id = '{a.UserId}'"));
        // the server side ends right after the client sees the cut: its log line names the erasure, and the slot is given back
        var limiter = _fx.Services.GetRequiredService<ExportLimiter>();
        for (var i = 0; i < 100 && (limiter.InFlight > 0 || !_fx.Logs.Lines.Skip(before).Any(l => l.Contains("account.export.aborted: erasure during streaming", StringComparison.Ordinal))); i++)
            await Task.Delay(20);
        Assert.Contains(_fx.Logs.Lines.Skip(before), l => l.Contains("account.export.aborted: erasure during streaming", StringComparison.Ordinal));
        Assert.Equal(0, limiter.InFlight);
    }

    [Fact]
    public async Task Another_users_data_never_appears_and_no_login_session_ticket_hash_idempotency_hash_cookie_or_key_ring_entry_is_in_the_zip()
    {
        var alice = await NewActorAsync();
        var bob = await NewActorAsync();
        var aliceCanary = "AliceCanary" + Guid.NewGuid().ToString("N")[..10];
        var bobCanary = "BobCanary" + Guid.NewGuid().ToString("N")[..10];
        await NamedCourseAsync(alice.Client, aliceCanary + " course", aliceCanary + "c", aliceCanary + "t", aliceCanary + "i");
        var bobCourse = await NamedCourseAsync(bob.Client, bobCanary + " course", bobCanary + "c", bobCanary + "t", bobCanary + "i");
        // secret-bearing rows of Alice: a second login session, a lecture with an idempotency key and an audio ticket
        var aliceCourse = await NamedCourseAsync(alice.Client, "Lectures");
        var second = await F.LoginAsync(alice.Email);
        var session = (await StartOkAsync(alice.Client, aliceCourse, key: Guid.NewGuid().ToString())).GetProperty("id").GetString()!;
        var ticket = await alice.Client.PostAsync($"{Api}/sessions/{session}/audio-ticket", null);
        Assert.True(ticket.IsSuccessStatusCode, "an audio ticket must exist for this check to mean anything"); // the lecture stays live: a recording lecture is exported up to the snapshot

        var zip = await ExportOkAsync(alice.Client);
        var text = zip.AllText;
        var raw = Encoding.Latin1.GetString(zip.Raw);
        Assert.Contains(aliceCanary, text);

        var needles = new List<string> { bobCanary, bob.Email, bob.UserId.ToString("D"), bob.UserId.ToString("N"), bobCourse,
            alice.UserId.ToString("D"), alice.UserId.ToString("N") };
        async Task AddRowsAsync(string sql)
        {
            await using var conn = new NpgsqlConnection(F.ConnectionString);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(sql, conn);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
                for (var i = 0; i < r.FieldCount; i++)
                    if (!r.IsDBNull(i))
                        switch (r.GetValue(i))
                        {
                            case Guid g: needles.Add(g.ToString("D")); needles.Add(g.ToString("N")); break;
                            case byte[] bytes: needles.Add(Convert.ToHexStringLower(bytes)); needles.Add(Convert.ToHexString(bytes)); needles.Add(Convert.ToBase64String(bytes)); break;
                            case string s when s.Length >= 16: needles.Add(s); break;
                        }
        }
        await AddRowsAsync($"select id from identity.sessions where user_id = '{alice.UserId}'");
        await AddRowsAsync($"select id, token_hash, auth_session_id from lectures.audio_tickets where user_id = '{alice.UserId}'");
        await AddRowsAsync($"select key_hash, fingerprint from lectures.idempotency_keys where user_id = '{alice.UserId}'");
        await AddRowsAsync("select state_hash, binder_hash from identity.oauth_states");
        await AddRowsAsync("select friendly_name, substring(xml from '<value>([^<]{16,})</value>'), substring(xml from 'id=\"([^\"]+)\"') from identity.data_protection_keys");
        Assert.True(await F.ScalarAsync($"select count(*) from identity.sessions where user_id = '{alice.UserId}'") >= 2);
        Assert.True(await F.ScalarAsync($"select count(*) from lectures.idempotency_keys where user_id = '{alice.UserId}'") >= 1);
        Assert.True(await F.ScalarAsync("select count(*) from identity.data_protection_keys") >= 1, "the key ring must have a row for this check to mean anything");
        if (ticket.IsSuccessStatusCode)
            Assert.True(await F.ScalarAsync($"select count(*) from lectures.audio_tickets where user_id = '{alice.UserId}'") >= 1);
        foreach (var cookie in alice.Client.DefaultRequestHeaders.GetValues("Cookie").Concat(second.DefaultRequestHeaders.GetValues("Cookie")))
            needles.Add(cookie.Split('=', 2)[1]);
        if (ticket.IsSuccessStatusCode && (await ticket.BodyAsync()).TryGetProperty("ticket", out var t) && t.GetString() is { Length: >= 16 } tv) needles.Add(tv);

        foreach (var n in needles.Distinct())
        {
            Assert.DoesNotContain(n, text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(n, raw, StringComparison.OrdinalIgnoreCase);
        }
        // and Bob's export has none of Alice's
        var bobZip = await ExportOkAsync(bob.Client);
        Assert.DoesNotContain(aliceCanary, bobZip.AllText);
        Assert.DoesNotContain(alice.Email, bobZip.AllText);
        Assert.Contains(bobCanary, bobZip.AllText);
    }

    [Fact]
    public async Task The_log_carries_no_id_email_name_or_title_only_counts_and_times()
    {
        var a = await NewActorAsync();
        var canary = "LogCanary" + Guid.NewGuid().ToString("N")[..12];
        await NamedCourseAsync(a.Client, canary);
        var name = await F.TextAsync($"select display_name from identity.users where id = '{a.UserId}'");
        var before = _fx.Logs.Lines.Count;
        await ExportOkAsync(a.Client);
        Probe.Watch(a.UserId);
        Probe.OnAccount = (_, _, _, _) => throw new InvalidOperationException(canary + " " + a.Email);
        Assert.True((await ExportRawAsync(a.Client)).Cut);
        await SettleAsync();
        Probe.Reset();
        Probe.Watch(a.UserId);
        Probe.OnMeasure = (_, _, _) => Task.FromResult(new ExportMeasure(long.MaxValue / 2, 0));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await a.Client.SendAsync(Export())).StatusCode);

        var lines = _fx.Logs.Lines.Skip(before).ToList();
        Assert.Contains(lines, l => l.Contains("account.export.completed", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("account.export.aborted", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("account.export.too_large", StringComparison.Ordinal));
        foreach (var needle in new[] { a.UserId.ToString("D"), a.UserId.ToString("N"), a.Email, canary, "tether-data-" })
            Assert.DoesNotContain(lines, l => l.Contains(needle, StringComparison.OrdinalIgnoreCase));
        if (name is { Length: >= 4 }) Assert.DoesNotContain(lines, l => l.Contains(name, StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => Regex.IsMatch(l, "[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}") && l.Contains("account.export", StringComparison.Ordinal));
    }

    [Fact]
    public void Slugs_are_ascii_lower_case_at_most_40_characters_and_never_carry_a_path_or_markup()
    {
        var pattern = new Regex("^[a-z0-9-]{0,40}$");
        foreach (var title in new[] { "../../x", "..\\..\\evil", "<script>alert(1)</script>", "CON", "nul.txt", "Statistik für Anfänger", "‮gnp.exe", "javascript:alert(1)",
                     "  --  ", "", new string('a', 300), "ﬁnal ﬁx", "日本語のタイトル", "a/b\\c:d*e?f\"g<h>i|j" })
        {
            var slug = ExportLayout.Slug(title);
            Assert.Matches(pattern, slug);
            Assert.False(slug.StartsWith('-') || slug.EndsWith('-'), slug);
            Assert.DoesNotContain("..", slug);
        }
        Assert.Equal("statistik-fur-anfanger", ExportLayout.Slug("Statistik für Anfänger"));
        Assert.Equal("x", ExportLayout.Slug("../../x"));
        Assert.Equal("script-alert-1-script", ExportLayout.Slug("<script>alert(1)</script>"));
        Assert.Equal("final-fix", ExportLayout.Slug("ﬁnal ﬁx"));
        Assert.Equal(40, ExportLayout.Slug(new string('a', 300)).Length);
        Assert.Equal(new string('a', 39), ExportLayout.Slug(new string('a', 39) + " b")); // a hyphen would take it to 41 (found in run 2)
        Assert.Equal("x-abc-gnp-exe-x-img-src-x-onerror-alert", ExportLayout.Slug("../../x abc‮gnp.exe⁦x⁩ \"><img src=x onerror=alert(1)>"));
    }
}

/// <summary>Shared by the three timing classes: the logged cause of the last cut, and a warm-up export (AXR-08).</summary>
public abstract class AccountExportTimingBase(AccountExportFactory f) : AccountExportTestBase(f)
{
    protected AccountExportFactory Fx { get; } = f;

    /// <summary>"cause/stage" of the last account.export.aborted or .failed line logged since <paramref name="from"/>.</summary>
    protected string? LastCut(int from)
    {
        var line = Fx.Logs.Lines.Skip(from).LastOrDefault(l => l.Contains("account.export.aborted", StringComparison.Ordinal) || l.Contains("account.export.failed", StringComparison.Ordinal));
        if (line is null) return null;
        var m = Regex.Match(line, "(?:aborted|failed): ([a-z_]+) during ([a-z]+)");
        return m.Success ? m.Groups[1].Value + "/" + m.Groups[2].Value : null;
    }

    /// <summary>One full export first, so a cold host (JIT, the first EF model, the pool) never counts against the clock under test.</summary>
    protected async Task<Actor> WarmActorAsync()
    {
        Fx.Probe.Reset();
        var a = await NewActorAsync();
        await ExportOkAsync(a.Client);
        return a;
    }
}

/// <summary>The 10 s flush gap, lowered to 1 s; the budget and the pre-check stay at their contract values.</summary>
[Collection(RacePool.Name)]
public class AccountExportFlushGapTests : AccountExportTimingBase, IClassFixture<AccountExportFlushGapFactory>
{
    public AccountExportFlushGapTests(AccountExportFlushGapFactory f) : base(f) => f.Probe.Reset();

    [Fact]
    public async Task Work_between_two_flushes_longer_than_the_flush_gap_cuts_the_export()
    {
        var a = await WarmActorAsync();
        Fx.Probe.Watch(a.UserId);
        Fx.Probe.OnAccount = (_, _, _, ct) => Task.Delay(TimeSpan.FromSeconds(30), ct);
        var before = Fx.Logs.Lines.Count;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var raw = await ExportRawAsync(a.Client);
        Assert.True(raw.Cut);
        // the probe would wait 30 s; only the 1 s gap can have cut it this early (wide bound: a slow runner may add seconds, never 20)
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20), $"cut after {sw.Elapsed}");
        Assert.False(ContainsEndRecordAnywhere(raw.Body));
        Assert.Contains("README.txt", Encoding.ASCII.GetString(raw.Body));
        Assert.Equal("flush_gap/streaming", LastCut(before));
    }
}

/// <summary>The 120 s budget, lowered to 4 s; the flush gap and the pre-check stay at 10 s.</summary>
[Collection(RacePool.Name)]
public class AccountExportBudgetTests : AccountExportTimingBase, IClassFixture<AccountExportBudgetFactory>
{
    public AccountExportBudgetTests(AccountExportBudgetFactory f) : base(f) => f.Probe.Reset();

    [Fact]
    public async Task An_export_that_keeps_flushing_is_still_cut_at_the_budget_without_an_end_record()
    {
        var a = await WarmActorAsync();
        await SeedLecturesAsync(a.UserId, await NamedCourseAsync(a.Client, "Forty lectures"), 40, 3);
        Fx.Probe.Watch(a.UserId);
        // each lecture's two passes take 0.8 s plus its reads, so the 40 lectures need well over 4 s, and no single gap comes near 10 s
        Fx.Probe.OnItem = async (_, _, item, _, ct) => { if (item.Kind == ExportItemKind.Lecture) await Task.Delay(400, ct); };
        var before = Fx.Logs.Lines.Count;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var raw = await ExportRawAsync(a.Client);
        Assert.True(raw.Cut);
        Assert.True(sw.Elapsed >= TimeSpan.FromSeconds(3.9) && sw.Elapsed < TimeSpan.FromSeconds(30), $"cut after {sw.Elapsed}");
        Assert.False(ContainsEndRecordAnywhere(raw.Body));
        Assert.Contains("data/lectures/", Encoding.ASCII.GetString(raw.Body)); // several items were flushed before the budget ran out
        Assert.Equal("budget/streaming", LastCut(before));
    }
}

/// <summary>The 10 s pre-check, lowered to 1 s; listing counts against it too (AXR-04).</summary>
[Collection(RacePool.Name)]
public class AccountExportPreCheckTests : AccountExportTimingBase, IClassFixture<AccountExportPreCheckFactory>
{
    public AccountExportPreCheckTests(AccountExportPreCheckFactory f) : base(f) => f.Probe.Reset();

    [Theory]
    [InlineData("precheck")]
    [InlineData("listing")]
    public async Task A_pre_check_or_a_listing_that_does_not_answer_within_its_time_is_500_internal_error_and_nothing_is_streamed(string slow)
    {
        var a = await WarmActorAsync();
        Fx.Probe.Watch(a.UserId);
        if (slow == "precheck") Fx.Probe.OnMeasure = async (_, _, ct) => { await Task.Delay(TimeSpan.FromSeconds(30), ct); return ExportMeasure.None; };
        else Fx.Probe.OnList = async (_, _, ct) => { await Task.Delay(TimeSpan.FromSeconds(30), ct); return []; };
        var before = Fx.Logs.Lines.Count;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var res = await a.Client.SendAsync(Export());
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20), $"answered after {sw.Elapsed}"); // only the 1 s window can end a 30 s wait this early
        await AccountSchemas.AssertProblemAsync(res, HttpStatusCode.InternalServerError, "internal_error"); // Lead ruling (run 2): before the first byte, a 500
        Assert.NotEqual("application/zip", res.Content.Headers.ContentType?.MediaType);
        Assert.Null(res.Content.Headers.ContentDisposition);
        Assert.Equal("precheck_time/" + slow, LastCut(before));
        await SettleAsync();
        Fx.Probe.Reset();
        await ExportOkAsync(a.Client); // the limiter slot is free again
    }

    [Fact]
    public void Lowered_values_are_accepted_and_raised_ones_refuse_to_start()
    {
        var o = Fx.Services.GetRequiredService<ExportOptions>();
        Assert.Equal(TimeSpan.FromSeconds(120), o.Budget);
        Assert.Equal(TimeSpan.FromSeconds(1), o.PreCheck);
        Assert.Equal(TimeSpan.FromSeconds(10), o.FlushGap);
        Assert.Equal(2, o.InFlightTotal);
        Assert.Equal(5, o.PerHour);
        Assert.Equal(ExportOptions.BuildMaxRecordRows, o.MaxRecordRows);
        Assert.Equal(ExportOptions.BuildMaxUnits, o.MaxUnits);
        foreach (var (key, value) in new[] { ("Account:Export:BudgetMilliseconds", "120001"), ("Account:Export:FlushGapMilliseconds", "10001"),
                     ("Account:Export:PreCheckMilliseconds", "0"), ("Account:Export:MaxStoredTextBytes", (ExportOptions.ContractMaxStoredTextBytes + 1).ToString()),
                     ("Account:Export:MaxTranscriptRowsPerLecture", "20001"), ("Account:Export:MaxRecordRows", "50001"), ("Account:Export:MaxUnits", "2001"),
                     ("RateLimiting:AccountExportPerHour", "0"), ("RateLimiting:AccountExportInFlightTotal", "-1") })
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection([new(key, value)]).Build();
            var ex = Assert.Throws<InvalidOperationException>(() => ExportOptions.From(config));
            Assert.Contains(key, ex.Message);
        }
    }
}

/// <summary>The stored-text cap lowered through configuration, reached by real rows (contract section 4: 413 before any byte).</summary>
[Collection(RacePool.Name)]
public class AccountExportSizeTests(AccountExportSmallCapFactory f) : AccountExportTestBase(f), IClassFixture<AccountExportSmallCapFactory>
{
    [Fact]
    public async Task Real_rows_over_the_lowered_cap_are_413_export_too_large_and_nothing_is_streamed()
    {
        var a = await NewActorAsync();
        await ExportOkAsync(a.Client); // email and display name alone are under the cap
        await NamedCourseAsync(a.Client, new string('n', 120), new string('c', 32), new string('t', 64), new string('i', 120));
        await NamedCourseAsync(a.Client, new string('m', 120));
        var raw = await ExportRawAsync(a.Client);
        Assert.False(raw.Cut);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, raw.Response!.StatusCode);
        Assert.Equal("application/problem+json", raw.Response.Content.Headers.ContentType?.MediaType);
        Assert.Null(raw.Response.Content.Headers.ContentDisposition);
        var body = Encoding.UTF8.GetString(raw.Body);
        AccountSchemas.AssertValid("account-problem", body);
        Assert.Equal("export_too_large", JsonDocument.Parse(body).RootElement.GetProperty("code").GetString());
        Assert.False(raw.Body.AsSpan().IndexOf("PK"u8) == 0);
    }

    [Fact]
    public async Task Records_rows_over_the_lowered_limit_are_413_before_any_byte_and_at_the_limit_the_export_runs()
    {
        // AXR-01 (a): audit, consent and usage rows have no other cap, so the pre-check counts them (limit lowered to 12 here)
        var a = await NewActorAsync();
        var insert = $"insert into lectures.audit_events (id, user_id, session_id, action, occurred_at) select gen_random_uuid(), '{a.UserId}', null, 'session.start', now() from generate_series(1, @n)";
        await F.ExecAsync(insert.Replace("@n", AccountExportSmallCapFactory.RecordRows.ToString()));
        await ExportOkAsync(a.Client); // exactly at the limit
        await F.ExecAsync($"insert into ai.ai_usage (id, user_id, session_id, workflow, prompt_version, model, input_tokens, cached_tokens, output_tokens, est_cost_micros, latency_ms, outcome, created_at, scope_kind, pool, scope_id) " +
                          $"values (gen_random_uuid(), '{a.UserId}', null, 'SyllabusExtract', 'v1', 'mock', 0, 0, 0, 0, 0, 'ok', now(), 'syllabus', 'syllabus', gen_random_uuid())");
        var res = await a.Client.SendAsync(Export());
        await AccountSchemas.AssertProblemAsync(res, HttpStatusCode.RequestEntityTooLarge, "export_too_large");
        Assert.Null(res.Content.Headers.ContentDisposition);
    }

    [Fact]
    public async Task More_lectures_and_syllabi_than_the_lowered_unit_limit_are_413_before_any_byte()
    {
        // AXR-01 (c): a count the 120 s budget can carry (limit lowered to 3 here)
        var a = await NewActorAsync();
        var course = await NamedCourseAsync(a.Client, "Units");
        await SeedLecturesAsync(a.UserId, course, AccountExportSmallCapFactory.Units, 0);
        await ExportOkAsync(a.Client);
        await SeedLecturesAsync(a.UserId, course, 1, 0);
        await AccountSchemas.AssertProblemAsync(await a.Client.SendAsync(Export()), HttpStatusCode.RequestEntityTooLarge, "export_too_large");
    }
}
