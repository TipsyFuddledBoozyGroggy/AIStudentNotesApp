using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Npgsql;
using Tether.Identity.Account;
using Tether.IntegrationTests.Infrastructure;
using Tether.SharedKernel.Account;
using Tether.SharedKernel.Text;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace Tether.IntegrationTests;

/// <summary>
/// Seeds for the run-2 export tests: a "rich" lecture touching every exported lecture, transcript, AI and Docs table, and a syllabus through
/// the real API (mock extractor, mock calendar). Values the tests look for are written by SQL where the API would refuse them on input, so
/// the export's OUTPUT encoding is tested even for text no route accepts today. Synthetic data only.
/// </summary>
public abstract class AccountExportSeedBase(ApiFactory f) : AccountExportTestBase(f)
{
    protected static string Contract(params string[] parts)
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            var p = Path.Combine([d.FullName, "src", "shared", "contracts", .. parts]);
            if (File.Exists(p)) return File.ReadAllText(p);
        }
        if (Environment.GetEnvironmentVariable("TETHER_CONTRACTS_DIR") is { Length: > 0 } env) return File.ReadAllText(Path.Combine([env, .. parts]));
        throw new FileNotFoundException(string.Join("/", parts));
    }

    protected async Task ExecAsync(string sql, params (string Name, object? Value)[] ps)
    {
        await using var conn = new NpgsqlConnection(F.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (n, v) in ps)
            cmd.Parameters.Add(v is string s && n.EndsWith("_json", StringComparison.Ordinal)
                ? new NpgsqlParameter(n, NpgsqlTypes.NpgsqlDbType.Jsonb) { Value = s }
                : new NpgsqlParameter(n, v ?? DBNull.Value));
        await cmd.ExecuteNonQueryAsync();
    }

    private static string Cut(string s, int max) => s.Length <= max ? s : s[..max];

    /// <summary>Texts per module part, so a test can tell which module leaked.</summary>
    protected sealed record Texts(string Course, string Lecture, string Transcript, string Ai, string Docs, string Syllabus)
    {
        public static Texts Canaries(string tag) => new($"Crs{tag}", $"Lec{tag}", $"Trn{tag}", $"Ais{tag}", $"Doc{tag}", $"Syl{tag}");
        public IEnumerable<string> All => [Course, Lecture, Transcript, Ai, Docs, Syllabus];
    }

    /// <summary>
    /// A lecture through the API (consent, Start, Pause, Resume, Stop, an idempotency key), then by SQL: three transcript events of each kind,
    /// a Draft and a Final summary, Ready notes (and Pending notes when asked: one per user at most), a Quick recap, a Demo Doc with a
    /// succeeded and a failed export and their audit, and AI usage including a row that only reserved budget.
    /// </summary>
    protected async Task<Guid> SeedRichLectureAsync(Actor a, string courseId, Texts t, bool pendingNotes = false, bool stop = true)
    {
        var started = await StartOkAsync(a.Client, courseId, key: Guid.NewGuid().ToString());
        var id = Guid.Parse(started.GetProperty("id").GetString()!);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(a.Client, $"/sessions/{id}/pause")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(a.Client, $"/sessions/{id}/resume")).StatusCode);
        if (stop) Assert.Equal(HttpStatusCode.OK, (await PostAsync(a.Client, $"/sessions/{id}/stop")).StatusCode);
        var u = a.UserId;
        await ExecAsync("update lectures.lecture_sessions set title = @t where id = @id and user_id = @u", ("t", Cut(t.Lecture, 200)), ("id", id), ("u", u));
        await ExecAsync("""
            insert into transcript.transcript_events (session_id, seq, user_id, kind, segment_no, revision, supersedes, start_ms, end_ms, text, confidence, provider, from_ms, to_ms, gap_reason, occurred_at) values
            (@id, 101, @u, 'Final', 1, null, null, 0, 4500, @t, 0.91, 'replay-demo', null, null, null, now()),
            (@id, 102, @u, 'Final', 2, null, null, 5000, 9500, 'Second line, see https://example.invalid/page?a=1&b=2 for more.', 0.88, 'replay-demo', null, null, null, now()),
            (@id, 103, @u, 'Correction', 2, 2, 1, null, null, 'Second line, corrected.', null, null, null, null, null, now()),
            (@id, 104, @u, 'Gap', null, null, null, null, null, null, null, null, 9500, 15000, 'paused', now())
            """, ("id", id), ("u", u), ("t", Cut(t.Transcript, 4000)));
        var cite = """[{"segmentId":"seg_1","startMs":0}]""";
        var topics = JsonSerializer.Serialize(new[] { new { key = Cut(t.Ai, 60), text = Cut(t.Ai, 300), citations = new[] { new { segmentId = "seg_1", startMs = 0 } } } });
        await ExecAsync("""
            insert into ai.summary_revisions (session_id, revision, user_id, kind, status, based_on_seq, source_from_seq, source_to_seq, covered_from_ms, covered_to_ms,
              tldr, topics, terms, citations, model, prompt_version, created_at) values
            (@id, 1, @u, 'Delta', 'Draft', 101, 101, 101, 0, 4500, @tldr, @topics_json, '["mitosis"]', @cite_json, 'mock-fast', 'rolling-summary.v1', now()),
            (@id, 2, @u, 'Compaction', 'Final', 104, 101, 104, 0, 15000, @tldr, @topics_json, '["mitosis","prophase"]', @cite_json, 'mock-fast', 'rolling-summary.v1', now())
            """, ("id", id), ("u", u), ("tldr", Cut(t.Ai, 600)), ("topics_json", topics), ("cite_json", cite));
        var sections = JsonSerializer.Serialize(new[] { new { heading = Cut(t.Ai, 80), bullets = new[] { new { text = Cut(t.Ai, 300), citations = new[] { new { segmentId = "seg_1", startMs = 0 } } } } } });
        await ExecAsync("""
            insert into ai.lecture_notes (id, session_id, user_id, revision, state, idempotency_key, requested_at, started_at, completed_at, sections, covered_from_ms, covered_to_ms,
              source_from_seq, source_to_seq, truncated, final_summary_revision, model, prompt_version, final_summary_state, notice_version) values
            (@n1, @id, @u, 1, 'Ready', @k1, now(), now(), now(), @sections_json, 0, 15000, 101, 104, false, 2, 'mock-fast', 'notes.v1', 'Ready', 'notes-notice.draft-1')
            """, ("n1", Guid.NewGuid()), ("id", id), ("u", u), ("k1", Guid.NewGuid().ToString("N")), ("sections_json", sections));
        if (pendingNotes)
            await ExecAsync("""
                insert into ai.lecture_notes (id, session_id, user_id, revision, state, idempotency_key, requested_at, sections, truncated, notice_version)
                values (@n2, @id, @u, 2, 'Pending', @k2, now(), '[]', false, 'notes-notice.draft-1')
                """, ("n2", Guid.NewGuid()), ("id", id), ("u", u), ("k2", Guid.NewGuid().ToString("N")));
        var recap = JsonNode.Parse(Contract("fixtures", "valid", "catchup--ai-full.json"))!.AsObject();
        recap["text"] = Cut(t.Ai, 300);
        await ExecAsync("""
            insert into ai.catch_ups (id, session_id, user_id, window_minutes, kind, ai_state, from_ms, to_ms, result, idempotency_key, model, prompt_version, created_at, updated_at)
            values (@c, @id, @u, 5, 'Ai', 'Ready', 0, 300000, @result_json, @k, 'mock-fast', 'catchup.v1', now(), now())
            """, ("c", Guid.NewGuid()), ("id", id), ("u", u), ("result_json", recap.ToJsonString()), ("k", Guid.NewGuid().ToString("N")));
        Guid ok = Guid.NewGuid(), failed = Guid.NewGuid(), doc = Guid.NewGuid(), notes = Guid.NewGuid();
        var blocks = JsonSerializer.Serialize(new object[] { new { kind = "heading", level = 1, text = Cut(t.Docs, 200) }, new { kind = "bullet", text = Cut(t.Docs, 300), citations = new[] { new { startMs = 0 } } } });
        await ExecAsync("""
            insert into docs.doc_exports (id, user_id, session_id, notes_id, provider, mode, status, outcome, content_digest, doc_id, doc_version, attempt, error_code, retryable, retry_after_seconds, created_at, completed_at) values
            (@ok, @u, @id, @notes, 'demo_docs', 'create', 'succeeded', 'created', @d1, @doc, 1, 1, null, null, null, now(), now()),
            (@failed, @u, @id, @notes, 'demo_docs', 'update', 'failed', 'failed', @d2, null, null, 2, 'rate_limited', true, 30, now(), now());
            insert into docs.demo_docs (id, user_id, session_id, title, blocks, version, created_at, updated_at, origin_export_id) values (@doc, @u, @id, @title, @blocks_json, 1, now(), now(), @ok);
            insert into docs.audit_events (id, user_id, session_id, export_id, action, provider, error_code, notes_revision, block_count, attempt, at) values
            (gen_random_uuid(), @u, @id, @ok, 'export_created', 'demo_docs', null, 1, 2, 1, now()),
            (gen_random_uuid(), @u, @id, @failed, 'export_failed', 'demo_docs', 'rate_limited', 1, 2, 2, now());
            insert into ai.ai_usage (id, user_id, session_id, workflow, prompt_version, model, input_tokens, cached_tokens, output_tokens, est_cost_micros, latency_ms, outcome, created_at, scope_kind, pool, scope_id) values
            (gen_random_uuid(), @u, @id, 'QuickRecap', 'catchup.v1', 'mock-fast', 1200, 0, 300, 0, 12, 'ok', now(), 'lecture', 'lecture', @id),
            (gen_random_uuid(), @u, @id, 'RollingSummary', 'rolling-summary.v1', 'mock-fast', 800, 100, 90, 0, 9, 'ok', now(), 'lecture', 'lecture', @id),
            (gen_random_uuid(), @u, @id, 'Notes', 'notes.v1', 'mock-fast', 0, 0, 0, 0, 0, 'reserved', now(), 'lecture', 'lecture', @id)
            """, ("ok", ok), ("failed", failed), ("doc", doc), ("notes", notes), ("u", u), ("id", id), ("title", Cut(t.Docs, 200)), ("blocks_json", blocks),
            ("d1", "cd_" + new string('A', 43)), ("d2", "cd_" + new string('B', 43)));
        return id;
    }

    private static HttpRequestMessage Req(HttpMethod m, string path, object? body = null, string? key = null, string? ifMatch = null)
    {
        var r = new HttpRequestMessage(m, path);
        if (body is not null) r.Content = System.Net.Http.Json.JsonContent.Create(body);
        if (key is not null) r.Headers.TryAddWithoutValidation("Idempotency-Key", key);
        if (ifMatch is not null) r.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        return r;
    }

    /// <summary>A ready syllabus through the API (mock extractor): items, an approved item synced to the mock Demo calendar, a student item, unclaimed dates.</summary>
    protected async Task<Guid> SeedSyllabusAsync(Actor a, string courseId, string text)
    {
        var body = new Dictionary<string, object?>
        {
            ["title"] = "Syllabus " + Cut(text, 60), ["termStart"] = "2026-08-24", ["termEnd"] = "2026-12-11", ["defaultTimezone"] = "America/New_York", ["allowDuplicate"] = true,
            ["noticeVersion"] = "draft-2026-10", ["attestation"] = new { accepted = true, acceptedAt = DateTimeOffset.UtcNow.ToString("O") },
            ["text"] = $"BIO 101 Fall 2026 {text}\nMidterm exam {text}: Oct 19, 2026 at 10:00 AM\nQuiz 2 due Oct 21, 2026, also Nov 3, 2026\nOffice hours Tuesdays 2:00-3:00 PM\nLate work policy: {text}\nQuiz 3 due Fri Sept 14, 2026 at 5:00 PM\nDec 2\n",
        };
        var created = await a.Client.SendAsync(Req(HttpMethod.Post, $"{Api}/courses/{courseId}/syllabi", body, "k" + Guid.NewGuid().ToString("N")));
        Assert.Equal(HttpStatusCode.Accepted, created.StatusCode);
        var sid = (await created.BodyAsync()).GetProperty("id").GetString()!;
        var until = DateTime.UtcNow.AddSeconds(30);
        while ((await (await a.Client.GetAsync($"{Api}/syllabi/{sid}")).BodyAsync()).GetProperty("pollAfterSeconds").ValueKind != JsonValueKind.Null)
        {
            Assert.True(DateTime.UtcNow < until, "extraction did not finish in time");
            await Task.Delay(50);
        }
        var items = (await (await a.Client.GetAsync($"{Api}/syllabi/{sid}/items?limit=200")).BodyAsync()).GetProperty("items").EnumerateArray().ToList();
        var mid = items.First(i => i.GetProperty("title").GetString()!.StartsWith("Midterm", StringComparison.Ordinal));
        var approved = await (await a.Client.SendAsync(Req(HttpMethod.Post, $"{Api}/syllabi/{sid}/items/{mid.GetProperty("id").GetString()}/decision",
            new { decision = "approved" }, ifMatch: mid.GetProperty("etag").GetString()))).BodyAsync();
        Assert.Equal(HttpStatusCode.Created, (await a.Client.SendAsync(Req(HttpMethod.Post, $"{Api}/syllabi/{sid}/items",
            new { kind = "other", title = "Mine " + Cut(text, 60), notes = Cut(text, 200), date = "2026-09-20" }))).StatusCode);
        var sync = await a.Client.SendAsync(Req(HttpMethod.Post, $"{Api}/syllabi/{sid}/calendar-sync", new Dictionary<string, object>
        {
            ["itemRevisions"] = new Dictionary<string, object> { [approved.GetProperty("id").GetString()!] = approved.GetProperty("revision").GetInt32() },
            ["confirm"] = new { provider = "mock", acknowledgedDemo = true },
        }, "k" + Guid.NewGuid().ToString("N")));
        Assert.True(sync.IsSuccessStatusCode, "calendar sync setup: " + sync.StatusCode);
        return Guid.Parse(sid["syl_".Length..]);
    }

    /// <summary>Runs the real retention purge for one syllabus (its purge date moved into the past first).</summary>
    protected async Task PurgeSyllabusTextAsync(Guid syllabusId)
    {
        await ExecAsync("update syllabus.syllabi set canonical_text_purge_at = now() - interval '1 day' where id = @id", ("id", syllabusId));
        var maintenance = F.Services.GetRequiredService<Tether.Syllabus.Application.SyllabusMaintenance>();
        await maintenance.RunOnceAsync(CancellationToken.None);
        Assert.Equal(1, await F.ScalarAsync($"select count(*) from syllabus.syllabi where id = '{syllabusId}' and canonical_text_purged_at is not null"));
    }

    /// <summary>Every JSON file validated against its schema, file by file (contract section 7: "A maximal seeded export must validate file by file").</summary>
    protected static void AssertEveryJsonFileValidates(Archive zip)
    {
        foreach (var (path, bytes) in zip.Entries)
        {
            var schema = path switch
            {
                "data/account.json" => "export-account", "data/courses.json" => "export-courses", "data/records.json" => "export-records",
                "manifest.json" => "export-manifest",
                _ when path.StartsWith("data/lectures/", StringComparison.Ordinal) => "export-lecture",
                _ when path.StartsWith("data/syllabi/", StringComparison.Ordinal) => "export-syllabus",
                _ => null,
            };
            if (schema is null) { Assert.True(path is "README.txt" || path.EndsWith(".html", StringComparison.Ordinal), path); continue; }
            AccountSchemas.AssertValid(schema, Encoding.UTF8.GetString(bytes));
        }
    }

    private static readonly HashSet<string> AllowedTags = ["html", "head", "meta", "title", "style", "body", "nav", "a", "main", "h1", "h2", "h3", "h4", "p", "ul", "li", "dl", "dt", "dd", "span", "strong", "br"];
    private static readonly HashSet<string> AllowedAttributes = ["lang", "http-equiv", "content", "charset", "name", "href", "class"];

    /// <summary>Contract section 4's HTML rules, checked on every page of the archive.</summary>
    protected static void AssertEveryPageIsSafe(Archive zip)
    {
        var paths = zip.Entries.Select(e => e.Path).ToHashSet();
        var pages = zip.Entries.Where(e => e.Path.EndsWith(".html", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(pages);
        foreach (var (path, bytes) in pages)
        {
            var html = Encoding.UTF8.GetString(bytes);
            Assert.StartsWith("<!DOCTYPE html>\n<html lang=\"en\">\n<head>\n<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'\">", html);
            Assert.Single(Regex.Matches(html, "<head>"));
            foreach (Match tag in Regex.Matches(html, "<(/?)([A-Za-z][A-Za-z0-9]*)([^>]*)>"))
            {
                Assert.True(AllowedTags.Contains(tag.Groups[2].Value.ToLowerInvariant()), $"{path}: tag <{tag.Groups[2].Value}>");
                foreach (Match attr in Regex.Matches(Regex.Replace(tag.Groups[3].Value, "\"[^\"]*\"", "\"\""), "([A-Za-z][A-Za-z-]*)\\s*="))
                    Assert.True(AllowedAttributes.Contains(attr.Groups[1].Value.ToLowerInvariant()), $"{path}: attribute {attr.Groups[1].Value}");
            }
            Assert.DoesNotContain("<!--", html);
            Assert.DoesNotMatch("[\u0000-\u0008\u000b\u000c\u000e-\u001f\u007f-\u009f‪-‮⁦-⁩‎‏؜]", html);
            // every link is relative, generated, and points at an entry of this archive
            var dir = path.Contains('/') ? path[..path.LastIndexOf('/')] : "";
            foreach (Match href in Regex.Matches(html, "href=\"([^\"]*)\""))
            {
                var target = href.Groups[1].Value;
                Assert.Matches("^(?:\\.\\./\\.\\./)?(?:index\\.html|records\\.html|courses/c[0-9]{2,}-[a-z0-9-]{0,40}/(?:l[0-9]{3,}-[0-9]{4}-[0-9]{2}-[0-9]{2}-[a-z0-9-]{0,40}|syllabus-[0-9]+)\\.html)$", target);
                var resolved = target.StartsWith("../../", StringComparison.Ordinal) ? target["../../".Length..] : (dir.Length > 0 && !target.StartsWith("courses/", StringComparison.Ordinal) ? dir + "/" + target : target);
                Assert.True(paths.Contains(resolved), $"{path}: link to {target} has no entry");
            }
            Assert.Equal(Regex.Matches(html, "<a ").Count, Regex.Matches(html, "href=\"").Count);
        }
    }
}

/// <summary>account.v1 section 4, run 2: every module's exporter, the pages, owner scoping, the snapshot and the shared text vectors.</summary>
[Collection(RacePool.Name)]
public class AccountExportModuleTests : AccountExportSeedBase, IClassFixture<AccountExportFactory>
{
    private readonly AccountExportFactory _fx;
    public AccountExportModuleTests(AccountExportFactory f) : base(f) { _fx = f; f.Probe.Reset(); }

    [Fact]
    public async Task A_maximal_seed_fills_every_exported_table_and_every_file_validates_file_by_file_with_matching_hashes()
    {
        var a = await NewActorAsync();
        var t = Texts.Canaries(Guid.NewGuid().ToString("N")[..10]);
        var course = await NamedCourseAsync(a.Client, t.Course, "BIO-101", "Fall 2026", "Dr. Example", "#336699");
        var hidden = await NamedCourseAsync(a.Client, "Hidden " + t.Course);
        await ExecAsync("update courses.courses set archived_at = now() where id = @id", ("id", Guid.Parse(hidden)));
        var lecture = await SeedRichLectureAsync(a, course, t, pendingNotes: true);
        var kept = await SeedSyllabusAsync(a, course, t.Syllabus);
        var purged = await SeedSyllabusAsync(a, course, t.Syllabus + "p");
        await PurgeSyllabusTextAsync(purged);
        // evidence of a lecture deleted since: it must still be in records.json
        var gone = await SeedLecturesAsync(a.UserId, course, 1, 1);
        Assert.True((await a.Client.DeleteAsync($"{Api}/sessions/{gone[0]}")).IsSuccessStatusCode);

        // the seed is maximal: every table the classification calls exported holds a row of this user
        foreach (var table in new[] { "identity.users:id", "courses.courses", "lectures.lecture_sessions", "lectures.session_events", "lectures.consent_records", "lectures.consent_events",
                     "lectures.audit_events", "transcript.transcript_events", "ai.summary_revisions", "ai.catch_ups", "ai.lecture_notes", "ai.ai_usage", "syllabus.syllabi",
                     "syllabus.items", "syllabus.unclaimed_dates", "syllabus.calendar_events", "syllabus.canonical_texts", "syllabus.decision_audit", "syllabus.item_alternatives",
                     "docs.demo_docs", "docs.doc_exports", "docs.audit_events" })
        {
            var (name, column) = table.Contains(':') ? (table.Split(':')[0], table.Split(':')[1]) : (table, "user_id");
            Assert.True(await F.ScalarAsync($"select count(*) from {name} where {column} = '{a.UserId}'") > 0, $"the maximal seed has no row in {name}");
        }

        var sw = Stopwatch.StartNew();
        var zip = await ExportOkAsync(a.Client);
        sw.Stop();
        // opt-in, for a reviewer who wants to open the synthetic archive: TETHER_EXPORT_SAMPLE=/some/path.zip
        if (Environment.GetEnvironmentVariable("TETHER_EXPORT_SAMPLE") is { Length: > 0 } sample) await File.WriteAllBytesAsync(sample, zip.Raw);
        AssertEveryJsonFileValidates(zip);
        AssertEveryPageIsSafe(zip);
        var names = zip.Entries.Select(e => e.Path).ToList();
        // the web download test's list (src/web/e2e/account.spec.ts) and the layout
        foreach (var wanted in new[] { "README.txt", "index.html", "records.html", "data/account.json", "data/courses.json", "data/records.json", "manifest.json",
                     $"data/lectures/{lecture:D}.json", $"data/syllabi/syl_{kept:D}.json", $"data/syllabi/syl_{purged:D}.json" })
            Assert.Contains(wanted, names);
        Assert.Equal(2, names.Count(n => Regex.IsMatch(n, "^courses/c01-[a-z0-9-]+/syllabus-[12]\\.html$")));
        Assert.Single(names, n => Regex.IsMatch(n, "^courses/c01-[a-z0-9-]+/l001-[0-9]{4}-[0-9]{2}-[0-9]{2}-[a-z0-9-]*\\.html$"));
        Assert.Equal(1, zip.Manifest["counts"]!["lectures"]!.GetValue<int>());
        Assert.Equal(2, zip.Manifest["counts"]!["syllabi"]!.GetValue<int>());
        Assert.Equal(2, zip.Manifest["counts"]!["courses"]!.GetValue<int>());

        var l = zip.Json($"data/lectures/{lecture:D}.json");
        Assert.Equal("Stopped", l.GetProperty("lecture").GetProperty("state").GetString());
        Assert.Equal(["Start", "Pause", "Resume", "Stop"], l.GetProperty("consent").GetProperty("events").EnumerateArray().Select(e => e.GetProperty("kind").GetString()!).ToList());
        Assert.Equal(["Final", "Final", "Correction", "Gap"], l.GetProperty("transcript").GetProperty("events").EnumerateArray().Select(e => e.GetProperty("kind").GetString()!).ToList());
        Assert.Equal(2, l.GetProperty("ai").GetProperty("summaries").GetArrayLength());
        Assert.Equal(["Ready", "Pending"], l.GetProperty("ai").GetProperty("notes").EnumerateArray().Select(e => e.GetProperty("state").GetString()!).ToList());
        Assert.Equal(1, l.GetProperty("ai").GetProperty("recaps").GetArrayLength());
        Assert.Equal(2, l.GetProperty("docs").GetProperty("exports").GetArrayLength());
        Assert.Single(l.GetProperty("docs").GetProperty("demoDocs").EnumerateArray());

        // purged syllabus text appears as canonicalTextRemovedAt; the kept one carries its text
        var keptFile = zip.Json($"data/syllabi/syl_{kept:D}.json");
        Assert.Contains(t.Syllabus, keptFile.GetProperty("canonicalText").GetProperty("text").GetString());
        Assert.False(keptFile.TryGetProperty("canonicalTextRemovedAt", out _));
        var purgedFile = zip.Json($"data/syllabi/syl_{purged:D}.json");
        Assert.False(purgedFile.TryGetProperty("canonicalText", out _));
        Assert.Equal(JsonValueKind.String, purgedFile.GetProperty("canonicalTextRemovedAt").ValueKind);
        Assert.Contains("by the 180-day rule", zip.AllText);
        Assert.Contains(keptFile.GetProperty("audit").EnumerateArray(), e => e.GetProperty("action").GetString() == "approved");

        // records: no reserved usage row; the deleted lecture's consent evidence is still there
        var records = zip.Json("data/records.json");
        var usage = records.GetProperty("ai").GetProperty("usage").EnumerateArray().ToList();
        Assert.DoesNotContain(usage, x => x.GetProperty("outcome").GetString() == "reserved");
        Assert.Equal(await F.ScalarAsync($"select count(*) from ai.ai_usage where user_id = '{a.UserId}' and outcome <> 'reserved'"), usage.Count);
        Assert.True(await F.ScalarAsync($"select count(*) from ai.ai_usage where user_id = '{a.UserId}' and outcome = 'reserved'") > 0);
        Assert.Contains(records.GetProperty("lectures").GetProperty("consentRecords").EnumerateArray(), c => c.GetProperty("lectureId").GetString() == gone[0].ToString("D"));
        Assert.Contains(records.GetProperty("lectures").GetProperty("audit").EnumerateArray(), c => c.GetProperty("action").GetString() == "session.delete");
        Assert.Equal(2, records.GetProperty("docs").GetProperty("audit").GetArrayLength());
        Assert.NotEmpty(records.GetProperty("syllabus").GetProperty("audit").EnumerateArray());

        // every module's text reached both its JSON and its page
        var pagesText = string.Join("\n", zip.Entries.Where(e => e.Path.EndsWith(".html", StringComparison.Ordinal)).Select(e => Encoding.UTF8.GetString(e.Bytes)));
        foreach (var canary in t.All) { Assert.Contains(canary, zip.AllText); Assert.Contains(canary, pagesText); }
        Assert.Contains(ExportPagesLabel, pagesText);
        Assert.Contains("[00:05]", pagesText); // the second line's offset
        Assert.Contains("Second line, corrected. (corrected)", pagesText);
        Assert.Contains("audio unavailable", pagesText);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(30), $"the maximal export took {sw.Elapsed}");
    }

    private const string ExportPagesLabel = "made by AI from your transcript";

    [Fact]
    public async Task Each_module_exports_only_the_callers_rows_the_other_users_canaries_and_ids_never_appear()
    {
        var alice = await NewActorAsync();
        var bob = await NewActorAsync();
        var ta = Texts.Canaries("A" + Guid.NewGuid().ToString("N")[..10]);
        var tb = Texts.Canaries("B" + Guid.NewGuid().ToString("N")[..10]);
        var ca = await NamedCourseAsync(alice.Client, ta.Course);
        var cb = await NamedCourseAsync(bob.Client, tb.Course);
        var la = await SeedRichLectureAsync(alice, ca, ta);
        var lb = await SeedRichLectureAsync(bob, cb, tb);
        var sa = await SeedSyllabusAsync(alice, ca, ta.Syllabus);
        var sb = await SeedSyllabusAsync(bob, cb, tb.Syllabus);

        var za = await ExportOkAsync(alice.Client);
        var zb = await ExportOkAsync(bob.Client);
        AssertEveryJsonFileValidates(za);
        AssertEveryJsonFileValidates(zb);
        foreach (var (mine, theirs, zip, other) in new[] { (ta, tb, za, bob), (tb, ta, zb, alice) })
        {
            var all = zip.AllText;
            foreach (var c in mine.All) Assert.Contains(c, all);
            foreach (var c in theirs.All) Assert.DoesNotContain(c, all);
            Assert.DoesNotContain(other.Email, all);
            Assert.DoesNotContain(other.UserId.ToString("D"), all);
        }
        foreach (var id in new[] { lb.ToString("D"), cb, sb.ToString("D") }) Assert.DoesNotContain(id, za.AllText);
        foreach (var id in new[] { la.ToString("D"), ca, sa.ToString("D") }) Assert.DoesNotContain(id, zb.AllText);
        Assert.DoesNotContain(za.Entries, e => e.Path.Contains(lb.ToString("D"), StringComparison.Ordinal) || e.Path.Contains(sb.ToString("D"), StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_lecture_that_is_still_recording_is_exported_up_to_the_snapshot()
    {
        var a = await NewActorAsync();
        var course = await NamedCourseAsync(a.Client, "Live course");
        var t = Texts.Canaries(Guid.NewGuid().ToString("N")[..10]);
        var lecture = await SeedRichLectureAsync(a, course, t, stop: false);
        Assert.Equal("Active", await F.TextAsync($"select state from lectures.lecture_sessions where id = '{lecture}'"));
        _fx.Probe.Watch(a.UserId);
        _fx.Probe.OnMeasure = async (_, u, _) =>
        {
            // committed after the snapshot was taken: a new final and the Stop, as a recording would go on
            await ExecAsync("insert into transcript.transcript_events (session_id, seq, user_id, kind, segment_no, start_ms, end_ms, text, confidence, provider, occurred_at) " +
                            "values (@id, 200, @u, 'Final', 9, 20000, 24000, 'After the snapshot', 0.9, 'replay-demo', now())", ("id", lecture), ("u", u));
            return ExportMeasure.None;
        };
        var zip = await ExportOkAsync(a.Client);
        var l = zip.Json($"data/lectures/{lecture:D}.json");
        Assert.Equal("Active", l.GetProperty("lecture").GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, l.GetProperty("lecture").GetProperty("stoppedAt").ValueKind);
        Assert.Equal(4, l.GetProperty("transcript").GetProperty("events").GetArrayLength());
        Assert.DoesNotContain("After the snapshot", zip.AllText);
        Assert.Contains("still recording when this copy was made", zip.AllText);
        Assert.Equal(5, await F.ScalarAsync($"select count(*) from transcript.transcript_events where session_id = '{lecture}'"));
        AssertEveryJsonFileValidates(zip);
    }

    [Fact]
    public async Task Hostile_text_is_encoded_and_stripped_names_are_generated_and_no_page_has_a_script_an_external_resource_or_a_link_that_is_not_relative()
    {
        var a = await NewActorAsync();
        const string Script = "<script>alert(1)</script>";
        const string JsLink = "javascript:alert(document.cookie)";
        const string Bidi = "abc‮gnp.exe⁦x⁩";
        const string Img = "\"><img src=x onerror=alert(1)>";
        var hostile = new Texts(Script + " course", "../../x " + Bidi + " " + Img, "Say " + JsLink + " and https://evil.example/a?b=<c> " + Script,
            "<a href=\"javascript:alert(1)\">notes</a> " + Bidi, Img + " doc", Script + " syllabus " + JsLink);
        var course = await NamedCourseAsync(a.Client, "placeholder");
        await ExecAsync("update courses.courses set name = @n, code = @c where id = @id", ("n", hostile.Course), ("c", "\u0007<b>"), ("id", Guid.Parse(course)));
        var lecture = await SeedRichLectureAsync(a, course, hostile);
        await SeedSyllabusAsync(a, course, "plain");
        var zip = await ExportOkAsync(a.Client);
        AssertEveryJsonFileValidates(zip);
        AssertEveryPageIsSafe(zip);

        var pages = zip.Entries.Where(e => e.Path.EndsWith(".html", StringComparison.Ordinal)).Select(e => (e.Path, Html: Encoding.UTF8.GetString(e.Bytes))).ToList();
        var allHtml = string.Join("\n", pages.Select(p => p.Html));
        Assert.DoesNotContain("<script", allHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<img", allHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("href=\"javascript", allHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("href=\"http", allHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("src=", allHtml.Replace("&lt;img src=x", "", StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt; course", allHtml);           // the course name, encoded, on the index and the lecture page
        Assert.Contains("Say javascript:alert(document.cookie) and https://evil.example/a?b=&lt;c&gt;", allHtml); // URLs stay plain text
        Assert.Contains("abcgnp.exex", allHtml);                                             // bidi controls removed
        Assert.DoesNotContain("\u0007", allHtml, StringComparison.Ordinal); // ordinal: a culture-aware search gives control characters no weight
        // generated names only: the "../../x" title became a slug
        var lecturePage = pages.Single(p => Regex.IsMatch(p.Path, "^courses/c01-script-alert-1-script-course/l001-[0-9-]{10}-x-abc-gnp-exe-x-img-src-x-onerror-alert\\.html$")).Html;
        Assert.Contains(ExportPagesLabel, lecturePage);
        Assert.DoesNotContain(zip.Entries, e => e.Path.Contains("..", StringComparison.Ordinal) || e.Path.Contains('\\') || e.Path.StartsWith('/'));
        // the JSON keeps the student's text exactly as stored (it is data, not markup), with < > & escaped by the writer
        var json = zip.Text($"data/lectures/{lecture:D}.json");
        Assert.DoesNotContain("<script>", json);
        Assert.Equal(hostile.Lecture.Length > 200 ? hostile.Lecture[..200] : hostile.Lecture, zip.Json($"data/lectures/{lecture:D}.json").GetProperty("lecture").GetProperty("title").GetString());
    }

    [Fact]
    public async Task The_index_lists_every_course_with_its_lectures_and_syllabi_and_an_empty_account_still_gets_every_page()
    {
        var empty = await NewActorAsync();
        var z0 = await ExportOkAsync(empty.Client);
        Assert.Equal(["README.txt", "data/account.json", "data/courses.json", "data/records.json", "records.html", "index.html", "manifest.json"], z0.Entries.Select(e => e.Path).ToList());
        AssertEveryJsonFileValidates(z0);
        AssertEveryPageIsSafe(z0);
        Assert.Contains("You have no courses yet.", z0.Text("index.html"));

        var a = await NewActorAsync();
        var c1 = await NamedCourseAsync(a.Client, "First course");
        var c2 = await NamedCourseAsync(a.Client, "Second course", "CS-2");
        var l1 = await SeedLecturesAsync(a.UserId, c1, 2, 2);
        var l2 = await SeedLecturesAsync(a.UserId, c2, 1, 1);
        var zip = await ExportOkAsync(a.Client);
        AssertEveryJsonFileValidates(zip);
        AssertEveryPageIsSafe(zip);
        var index = zip.Text("index.html");
        Assert.Equal(3, Regex.Matches(index, "href=\"courses/").Count);
        Assert.Contains("href=\"records.html\"", index);
        Assert.Matches("courses/c01-first-course/l001-[0-9-]{10}-seeded-lecture-1\\.html", index);
        Assert.Matches("courses/c01-first-course/l002-[0-9-]{10}-seeded-lecture-2\\.html", index);
        Assert.Matches("courses/c02-second-course/l001-[0-9-]{10}-seeded-lecture-1\\.html", index);
        Assert.Contains("<dt>Code</dt><dd>CS-2</dd>", index);
        foreach (var id in l1.Concat(l2)) Assert.Contains($"data/lectures/{id:D}.json", zip.Entries.Select(e => e.Path));
        Assert.Contains("href=\"../../index.html\"", zip.Entries.Where(e => e.Path.StartsWith("courses/", StringComparison.Ordinal)).Select(e => Encoding.UTF8.GetString(e.Bytes)).First());
    }

    [Fact]
    public void The_shared_text_vectors_hold_for_the_encoder_and_the_web_strips_the_same_characters()
    {
        var doc = JsonDocument.Parse(Contract("account.v1", "export-text-vectors.json"));
        var vectors = doc.RootElement.GetProperty("vectors").EnumerateArray().ToList();
        Assert.True(vectors.Count >= 15);
        foreach (var v in vectors)
        {
            var input = v.GetProperty("input").GetString()!;
            Assert.Equal(v.GetProperty("clean").GetString(), ExportText.Clean(input));
            Assert.Equal(v.GetProperty("html").GetString(), ExportText.Html(input));
        }
        // the web's plainText() uses these two classes, character for character (src/web/src/lib/lecture/plainText.ts)
        string web = "";
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null && web.Length == 0; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "src", "web", "src", "lib", "lecture", "plainText.ts")))
                web = File.ReadAllText(Path.Combine(d.FullName, "src", "web", "src", "lib", "lecture", "plainText.ts"));
        Assert.False(web.Length == 0, "src/web/src/lib/lecture/plainText.ts not found: mount the repository root");
        var control = Regex.Match(web, @"const CONTROL = /(\[[^\]]+\])/g;").Groups[1].Value;
        var bidi = Regex.Match(web, "const BIDI = new RegExp\\(\"(\\[[^\\]]+\\])\", \"g\"\\);").Groups[1].Value;
        Assert.Equal(ExportText.ControlClass, Regex.Unescape(control));
        Assert.Equal(ExportText.BidiClass, Regex.Unescape(bidi));
        Assert.Equal("[01:05]", ExportText.Offset(65_000));
        Assert.Equal("[1:00:01]", ExportText.Offset(3_601_000));
    }
}

/// <summary>
/// The size and time of a semester (ADR-021 section 3.4 guessed 5 to 15 MB): 5 courses, 40 one-hour lectures with a final every 5 seconds,
/// 20 corrections and a gap each, a rolling summary every 2 minutes, notes, 3 Quick recaps and a Demo Doc per lecture, AI usage rows, and a
/// syllabus. Seeded by SQL with English-like synthetic text (so compression is realistic), then exported once through the real host. The
/// numbers are printed to the test output and asserted against the contract's limits only.
/// </summary>
[Collection(RacePool.Name)]
public class AccountExportSemesterTests(AccountExportFactory f, ITestOutputHelper output) : AccountExportSeedBase(f), IClassFixture<AccountExportFactory>
{
    private const string Words = "'{cell,division,mitosis,phase,chromosome,the,a,of,and,to,is,in,that,we,this,will,see,next,process,energy,membrane,protein,structure,function,example,because,when,which,during,after,before,important,exam,question,answer,lecture,student,professor,result,experiment,data,model,theory,system,change,growth,form,first,second,third}'::text[]";

    private string Sentence(string seed, int words) =>
        $"(SELECT string_agg(({Words})[1 + ((hashtext({seed} || ':' || i) & 2147483647) % 50)], ' ') FROM generate_series(1, {words}) i)";

    [Fact]
    public async Task A_semester_of_forty_one_hour_lectures_exports_within_the_limits_and_reports_its_size_and_time()
    {
        var a = await NewActorAsync();
        var courses = new List<string>();
        for (var i = 1; i <= 5; i++) courses.Add(await NamedCourseAsync(a.Client, $"Course {i}", $"C-{i}", "Fall 2026", "Dr. Example"));
        var lectures = new List<Guid>();
        foreach (var c in courses) lectures.AddRange(await SeedLecturesAsync(a.UserId, c, 8, 0));
        Assert.Equal(40, lectures.Count);
        var seedWatch = Stopwatch.StartNew();
        await using (var conn = new NpgsqlConnection(F.ConnectionString))
        {
            await conn.OpenAsync();
            async Task Run(string sql)
            {
                await using var cmd = new NpgsqlCommand(sql, conn) { CommandTimeout = 300 };
                cmd.Parameters.AddWithValue("u", a.UserId);
                await cmd.ExecuteNonQueryAsync();
            }
            // 720 finals (one every 5 s, about 20 words), 20 corrections and one gap per lecture
            await Run($"""
                INSERT INTO transcript.transcript_events (session_id, seq, user_id, kind, segment_no, start_ms, end_ms, text, confidence, provider, occurred_at)
                SELECT l.id, k, @u, 'Final', k, (k - 1) * 5000, (k - 1) * 5000 + 4800, {Sentence("l.id::text || k", 20)}, 0.9, 'replay-demo', l.started_at + make_interval(secs => k * 5)
                FROM lectures.lecture_sessions l, generate_series(1, 720) k WHERE l.user_id = @u
                """);
            await Run($"""
                INSERT INTO transcript.transcript_events (session_id, seq, user_id, kind, segment_no, revision, supersedes, text, occurred_at)
                SELECT l.id, 720 + j, @u, 'Correction', j * 30, 2, 1, {Sentence("'c' || l.id::text || j", 20)}, l.started_at + interval '1 hour'
                FROM lectures.lecture_sessions l, generate_series(1, 20) j WHERE l.user_id = @u;
                INSERT INTO transcript.transcript_events (session_id, seq, user_id, kind, from_ms, to_ms, gap_reason, occurred_at)
                SELECT l.id, 741, @u, 'Gap', 1800000, 1830000, 'network', l.started_at + interval '1 hour' FROM lectures.lecture_sessions l WHERE l.user_id = @u
                """);
            // a rolling summary every 2 minutes: 30 Draft deltas and one Final, each with a 600-character TL;DR, 8 topics and 8 terms
            await Run($"""
                INSERT INTO ai.summary_revisions (session_id, revision, user_id, kind, status, based_on_seq, source_from_seq, source_to_seq, covered_from_ms, covered_to_ms,
                  tldr, topics, terms, citations, model, prompt_version, created_at)
                SELECT l.id, r, @u, CASE WHEN r = 31 THEN 'Compaction' ELSE 'Delta' END, CASE WHEN r = 31 THEN 'Final' ELSE 'Draft' END, r * 24, 1, r * 24, 0, r * 120000,
                  left({Sentence("'t' || l.id::text || r", 110)}, 600),
                  (SELECT jsonb_agg(jsonb_build_object('key', left({Sentence("'k' || l.id::text || r || q", 6)}, 60), 'text', left({Sentence("'x' || l.id::text || r || q", 50)}, 300),
                     'citations', jsonb_build_array(jsonb_build_object('segmentId', 'seg_' || (r * 24), 'startMs', r * 120000)))) FROM generate_series(1, 8) q),
                  '["mitosis","prophase","metaphase","anaphase","telophase","chromosome","spindle","centromere"]',
                  jsonb_build_array(jsonb_build_object('segmentId', 'seg_' || (r * 24), 'startMs', r * 120000)), 'mock-fast', 'rolling-summary.v1', l.started_at + make_interval(mins => r * 2)
                FROM lectures.lecture_sessions l, generate_series(1, 31) r WHERE l.user_id = @u
                """);
            // notes: 6 sections of 8 bullets of about 45 words
            await Run($"""
                INSERT INTO ai.lecture_notes (id, session_id, user_id, revision, state, idempotency_key, requested_at, started_at, completed_at, sections, covered_from_ms, covered_to_ms,
                  source_from_seq, source_to_seq, truncated, final_summary_revision, model, prompt_version, final_summary_state, notice_version)
                SELECT gen_random_uuid(), l.id, @u, 1, 'Ready', md5(l.id::text), l.stopped_at, l.stopped_at, l.stopped_at,
                  (SELECT jsonb_agg(jsonb_build_object('heading', left({Sentence("'h' || l.id::text || s", 5)}, 80), 'bullets',
                     (SELECT jsonb_agg(jsonb_build_object('text', left({Sentence("'b' || l.id::text || s || b", 45)}, 300), 'citations', jsonb_build_array(jsonb_build_object('segmentId', 'seg_' || (s * 100 + b), 'startMs', (s * 100 + b) * 5000)))) FROM generate_series(1, 8) b)))
                   FROM generate_series(1, 6) s),
                  0, 3600000, 1, 741, false, 31, 'mock-fast', 'notes.v1', 'Ready', 'notes-notice.draft-1'
                FROM lectures.lecture_sessions l WHERE l.user_id = @u
                """);
            // 3 Quick recaps per lecture, each the full catch-up shape
            var recap = JsonNode.Parse(Contract("fixtures", "valid", "catchup--ai-full.json"))!.AsObject();
            recap.Remove("text");
            await Run($"""
                INSERT INTO ai.catch_ups (id, session_id, user_id, window_minutes, kind, ai_state, from_ms, to_ms, result, idempotency_key, model, prompt_version, created_at, updated_at)
                SELECT gen_random_uuid(), l.id, @u, 5, 'Ai', 'Ready', w * 600000, w * 600000 + 300000,
                  '{recap.ToJsonString().Replace("'", "''")}'::jsonb || jsonb_build_object('text', left({Sentence("'r' || l.id::text || w", 60)}, 900)),
                  md5(l.id::text || w), 'mock-fast', 'catchup.v1', l.started_at + make_interval(mins => w * 10), l.started_at + make_interval(mins => w * 10)
                FROM lectures.lecture_sessions l, generate_series(1, 3) w WHERE l.user_id = @u
                """);
            // a Demo Doc per lecture (the notes as 1 + 6 x 9 blocks), its export and audit, and the AI usage of the summaries, recaps and notes
            await Run($"""
                WITH e AS MATERIALIZED (SELECT l.id AS sid, gen_random_uuid() AS xid, gen_random_uuid() AS did, l.stopped_at AS t FROM lectures.lecture_sessions l WHERE l.user_id = @u),
                x AS (INSERT INTO docs.doc_exports (id, user_id, session_id, notes_id, provider, mode, status, outcome, content_digest, doc_id, doc_version, attempt, created_at, completed_at)
                      SELECT xid, @u, sid, gen_random_uuid(), 'demo_docs', 'create', 'succeeded', 'created', 'cd_' || left(md5(sid::text) || md5(xid::text), 43), did, 1, 1, t, t FROM e RETURNING 1),
                d AS (INSERT INTO docs.demo_docs (id, user_id, session_id, title, blocks, version, created_at, updated_at, origin_export_id)
                      SELECT did, @u, sid, 'Notes', (SELECT jsonb_agg(jsonb_build_object('kind', 'bullet', 'text', left({Sentence("'d' || e.sid::text || n", 45)}, 300), 'citations', jsonb_build_array(jsonb_build_object('startMs', n * 5000)))) FROM generate_series(1, 54) n)
                        || jsonb_build_array(jsonb_build_object('kind', 'heading', 'level', 1, 'text', 'Notes')), 1, t, t, xid FROM e RETURNING 1)
                INSERT INTO docs.audit_events (id, user_id, session_id, export_id, action, provider, notes_revision, block_count, attempt, at)
                SELECT gen_random_uuid(), @u, sid, xid, 'export_created', 'demo_docs', 1, 55, 1, t FROM e;
                INSERT INTO ai.ai_usage (id, user_id, session_id, workflow, prompt_version, model, input_tokens, cached_tokens, output_tokens, est_cost_micros, latency_ms, outcome, created_at, scope_kind, pool, scope_id)
                SELECT gen_random_uuid(), @u, l.id, (ARRAY['RollingSummary','QuickRecap','Notes','FinalSummary'])[1 + (n % 4)], 'v1', 'mock-fast', 2400, 300, 400, 0, 15, 'ok', l.started_at + make_interval(mins => n), 'lecture', 'lecture', l.id
                FROM lectures.lecture_sessions l, generate_series(1, 36) n WHERE l.user_id = @u
                """);
        }
        await SeedSyllabusAsync(a, courses[0], "semester");
        seedWatch.Stop();

        var measured = await F.ScalarAsync($"select (select coalesce(sum(octet_length(text)), 0) from transcript.transcript_events where user_id = '{a.UserId}') " +
                                           $"+ (select coalesce(sum(octet_length(tldr) + octet_length(topics::text)), 0) from ai.summary_revisions where user_id = '{a.UserId}') " +
                                           $"+ (select coalesce(sum(octet_length(sections::text)), 0) from ai.lecture_notes where user_id = '{a.UserId}') " +
                                           $"+ (select coalesce(sum(octet_length(result::text)), 0) from ai.catch_ups where user_id = '{a.UserId}') " +
                                           $"+ (select coalesce(sum(octet_length(blocks::text)), 0) from docs.demo_docs where user_id = '{a.UserId}')");
        var sw = Stopwatch.StartNew();
        var zip = await ExportOkAsync(a.Client);
        sw.Stop();
        AssertEveryJsonFileValidates(zip);
        var uncompressed = zip.Entries.Sum(e => (long)e.Bytes.Length);
        var html = zip.Entries.Where(e => e.Path.EndsWith(".html", StringComparison.Ordinal)).Sum(e => (long)e.Bytes.Length);
        var json = zip.Entries.Where(e => e.Path.EndsWith(".json", StringComparison.Ordinal)).Sum(e => (long)e.Bytes.Length);
        var line = $"[semester] 5 courses, 40 lectures, {await F.ScalarAsync($"select count(*) from transcript.transcript_events where user_id = '{a.UserId}'")} transcript rows; " +
                   $"stored text (pre-check measure) {measured / 1e6:F1} MB; ZIP {zip.Raw.Length / 1e6:F1} MB, uncompressed {uncompressed / 1e6:F1} MB " +
                   $"(JSON {json / 1e6:F1} MB, HTML {html / 1e6:F1} MB), {zip.Entries.Count} entries; export {sw.ElapsedMilliseconds} ms (seed {seedWatch.ElapsedMilliseconds} ms)";
        output.WriteLine(line);
        Console.WriteLine(line);
        Assert.Equal(40, zip.Manifest["counts"]!["lectures"]!.GetValue<int>());
        Assert.True(measured < ExportOptions.ContractMaxStoredTextBytes, "a semester must fit under the 100 MB cap");
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(ExportOptions.ContractBudgetSeconds), $"export took {sw.Elapsed}");
    }
}
