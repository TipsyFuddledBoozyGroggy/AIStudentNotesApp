using Npgsql;
using Tether.IntegrationTests.Infrastructure;
using Tether.SharedKernel.Account;
using Microsoft.Extensions.DependencyInjection;

namespace Tether.IntegrationTests;

/// <summary>
/// account.v1 sections 4 and 8 ("Export classification: every table is exported or excluded with a reason"; ADR-021 section 3.1): the test
/// DISCOVERS every base table of every schema in a freshly migrated database, so a table added later cannot silently miss the export. Each
/// table is in exactly one of <see cref="Exported"/> (with the module whose exporter writes it) or <see cref="Excluded"/> (with the reason, in
/// the words the README uses).
/// <para>Build state: every module's exporter exists (run 2 flipped the last "exporter in run 2" markers). The marker stays checked: a table
/// marked as waiting is allowed only while its module has NO exporter registered, a table not marked must have one, and the list of modules
/// still waiting (<see cref="ModulesWaitingForRun2"/>) is pinned to empty, the end state.</para>
/// </summary>
public class AccountExportClassificationTests(ApiFactory f) : IClassFixture<ApiFactory>
{

    /// <summary>Modules whose tables are classified as exported but whose exporter was still to come. Empty since run 2: the end state.</summary>
    private static readonly string[] ModulesWaitingForRun2 = [];

    /// <summary>Exported tables: the module that exports each one (its own schema), and whether that exporter is still to come in run 2.</summary>
    private static readonly Dictionary<string, (string Module, bool ExporterInRun2)> Exported = new()
    {
        ["identity.users"] = ("identity", false),                 // data/account.json: name, email, created, provider, school or work flag
        ["courses.courses"] = ("courses", false),                 // data/courses.json, archived ones included
        ["lectures.lecture_sessions"] = ("lectures", false),       // data/lectures/<id>.json lecture
        ["lectures.session_events"] = ("lectures", false),         // lecture.stateHistory (Start, Pause, Resume, Stop and their reasons)
        ["lectures.consent_records"] = ("lectures", false),        // lecture.consent and records.json (versions and times, no text)
        ["lectures.consent_events"] = ("lectures", false),         // the same
        ["lectures.audit_events"] = ("lectures", false),           // records.json lectures.audit
        ["transcript.transcript_events"] = ("transcript", false),  // finals, corrections, gaps in seq order
        ["ai.summary_revisions"] = ("ai", false),                  // every TL;DR revision, Draft and Final
        ["ai.catch_ups"] = ("ai", false),                          // Quick recaps
        ["ai.lecture_notes"] = ("ai", false),                      // notes with citations
        ["ai.ai_usage"] = ("ai", false),                           // records.json ai.usage, without 'reserved' rows
        ["syllabus.syllabi"] = ("syllabus", false),                // data/syllabi/<id>.json (the syllabus.v1 syllabus export)
        ["syllabus.items"] = ("syllabus", false),
        ["syllabus.unclaimed_dates"] = ("syllabus", false),
        ["syllabus.calendar_events"] = ("syllabus", false),        // the mock Demo calendar only
        ["syllabus.canonical_texts"] = ("syllabus", false),        // canonicalText, or canonicalTextRemovedAt once purged
        ["syllabus.decision_audit"] = ("syllabus", false),         // audit (never the content HMAC) and records.json syllabus.audit
        ["syllabus.item_alternatives"] = ("syllabus", false),     // a conflicting item's alternative dates, inside the syllabus export's items[].when
        ["docs.demo_docs"] = ("docs", false),                      // lecture.docs.demoDocs
        ["docs.doc_exports"] = ("docs", false),                    // lecture.docs.exports
        ["docs.audit_events"] = ("docs", false),                   // records.json docs.audit
    };

    /// <summary>Excluded tables and why (contract section 4 and ADR-021 section 3.1; README.txt says each in plain words).</summary>
    private static readonly Dictionary<string, string> Excluded = new()
    {
        ["identity.sessions"] = "login sessions: bearer-secret material that protects the account, not the student's content",
        ["identity.oauth_states"] = "sign-ins in flight: hashed state and binder values, linked to no account",
        ["identity.data_protection_keys"] = "the cookie key ring: shared secret key material, never exported",
        ["lectures.audio_tickets"] = "short-lived audio connection tickets: a token hash and the login session id, secret material",
        ["lectures.idempotency_keys"] = "keyed hashes against repeated requests: internal and keyed, no meaning to the student",
        ["lectures.session_counters"] = "the next sequence number of each lecture: operational state, no meaning to the student",
        ["transcript.audio_progress"] = "how many milliseconds of audio were accepted: operational state; audio itself is never stored",
        ["ai.global_spend"] = "the monthly AI spending total of the whole service: not about any student",
        ["syllabus.item_proposals"] = "the AI's earlier proposals for an item: the current items and the decisions are exported",
        ["syllabus.extraction_jobs"] = "the extraction job queue and its leases: operational state",
        ["syllabus.sync_runs"] = "Demo calendar sync runs: operational bookkeeping; the resulting calendar entries are exported",
        ["syllabus.sync_run_items"] = "per-item results of a Demo calendar sync run: operational bookkeeping",
        ["syllabus.idempotency_keys"] = "keyed hashes against repeated requests: internal and keyed, no meaning to the student",
        ["syllabus.creation_counters"] = "how many syllabi were created per day, for the creation limit: a counter, no content",
        ["docs.doc_targets"] = "which Demo Doc a lecture's notes go to next: a pointer whose facts are in the exported export attempts",
        ["docs.idempotency_keys"] = "keyed hashes against repeated requests: internal and keyed, no meaning to the student",
        ["identity.__ef_migrations_history"] = MigrationHistory, ["courses.__ef_migrations_history"] = MigrationHistory,
        ["lectures.__ef_migrations_history"] = MigrationHistory, ["transcript.__ef_migrations_history"] = MigrationHistory,
        ["ai.__ef_migrations_history"] = MigrationHistory, ["syllabus.__ef_migrations_history"] = MigrationHistory,
        ["docs.__ef_migrations_history"] = MigrationHistory,
    };

    private const string MigrationHistory = "the database's migration history: which schema version is installed, not about anyone";

    private async Task<List<string>> DiscoverTablesAsync()
    {
        _ = f.Server; // boots the host, which migrates every module (Development)
        var tables = new List<string>();
        await using var conn = new NpgsqlConnection(f.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "select table_schema || '.' || table_name from information_schema.tables where table_type = 'BASE TABLE' " +
            "and table_schema not in ('pg_catalog', 'information_schema') order by 1", conn);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) tables.Add(r.GetString(0));
        return tables;
    }

    private HashSet<string> RegisteredExporterModules()
    {
        using var scope = f.Services.CreateScope();
        return scope.ServiceProvider.GetServices<IAccountDataExporter>().Select(e => e.Module).ToHashSet(StringComparer.Ordinal);
    }

    [Fact]
    public async Task Every_discovered_table_is_in_exactly_one_of_exported_or_excluded_with_a_reason_and_nothing_stale_is_listed()
    {
        var tables = await DiscoverTablesAsync();
        Assert.True(tables.Count >= 40, $"only {tables.Count} tables discovered: the database was not migrated");
        var problems = new List<string>();
        foreach (var t in tables)
        {
            var e = Exported.ContainsKey(t);
            var x = Excluded.ContainsKey(t);
            if (!e && !x) problems.Add($"{t} is neither exported nor excluded with a reason: classify it here (and in README.txt if excluded)");
            if (e && x) problems.Add($"{t} is both exported and excluded");
        }
        foreach (var listed in Exported.Keys.Concat(Excluded.Keys))
            if (!tables.Contains(listed)) problems.Add($"{listed} is classified but no longer exists");
        foreach (var (t, reason) in Excluded)
            if (reason.Length < 30 || !reason.Contains(':')) problems.Add($"{t}: the reason must say what the table holds and why it is left out");
        // the schema list itself: a new schema (a new module) fails here until its tables are classified
        Assert.Equal(["ai", "courses", "docs", "identity", "lectures", "syllabus", "transcript"], tables.Select(t => t.Split('.')[0]).Distinct().Order(StringComparer.Ordinal).ToList());
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    public void Each_exported_table_is_exported_by_its_own_module_and_the_run_2_marker_matches_which_exporters_exist()
    {
        var registered = RegisteredExporterModules();
        var problems = new List<string>();
        foreach (var (table, (module, run2)) in Exported)
        {
            if (table.Split('.')[0] != module) problems.Add($"{table} is exported by {module}: a module exports only its own schema (module boundary rule)");
            if (run2 && registered.Contains(module))
                problems.Add($"{table} is marked 'exporter in run 2' but the {module} exporter is registered: flip it and remove {module} from ModulesWaitingForRun2");
            if (!run2 && !registered.Contains(module))
                problems.Add($"{table} is classified as exported by {module}, but no {module} exporter is registered");
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
        Assert.Equal(ModulesWaitingForRun2, Exported.Values.Where(v => v.ExporterInRun2).Select(v => v.Module).Distinct().Order(StringComparer.Ordinal).ToArray());
        // the host registers exactly the exporters of the modules that are not waiting (no test-only or stray exporter in the real host)
        Assert.Equal(Exported.Values.Where(v => !v.ExporterInRun2).Select(v => v.Module).Distinct().Order(StringComparer.Ordinal).ToArray(),
            registered.Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void Every_excluded_reason_kind_is_named_in_plain_words_in_the_readme()
    {
        var readme = System.Text.Encoding.ASCII.GetString(Tether.Identity.Account.ExportLayout.ReadmeText(DateTimeOffset.UnixEpoch));
        // one README line per kind of exclusion; the classification above must not exclude something the README does not mention
        foreach (var phrase in new[] { "sign-in sessions", "Sign-ins that were still in progress", "encryption keys", "tickets for the audio connection",
                     "checks against repeated requests", "counters, job queues", "earlier suggestions the AI made for a syllabus", "total AI spending", "Audio.",
                     "Drafts and settings kept only in a web browser", "Google account" })
            Assert.Contains(phrase, readme);
        // AXR-10: the JSON holds more than the pages, and every time is UTC
        Assert.Contains("holds everything as JSON files", readme);
        Assert.Contains("including details the pages leave out", readme);
        Assert.Contains("Times are in UTC (Coordinated Universal Time), which may differ from your local time.", readme);
        Assert.DoesNotContain("the same information", readme);
    }
}
