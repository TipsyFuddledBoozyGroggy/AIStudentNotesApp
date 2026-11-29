using Npgsql;
using Tether.IntegrationTests.Infrastructure;
using Tether.Lectures.Persistence;
using Tether.SharedKernel;
using Tether.Syllabus.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Tether.IntegrationTests;

/// <summary>Its own database: the test rolls two modules back and forward.</summary>
public sealed class EvidenceGuardMigrationFactory : ApiFactory;

/// <summary>
/// account.v1 section 3 "Evidence guard" (Lectures M011, Syllabus S004): migrations run at start-up, so they must succeed on a database that
/// already holds evidence rows whose user was removed by an earlier raw-SQL delete, remove exactly those rows, keep everyone else's, and leave
/// the five keys validated, deferrable, initially deferred and without a cascade.
/// </summary>
public class EvidenceGuardMigrationTests(EvidenceGuardMigrationFactory f) : IClassFixture<EvidenceGuardMigrationFactory>
{
    private const string LecturesBefore = "20261031190000_M009_NotesRequestedEvidence";
    private const string SyllabusBefore = "20261102120000_S003_ItemsFlagsForceCheckAllStatuses";
    private static readonly string[] Keys =
        ["fk_audit_events_user_id", "fk_consent_events_user_id", "fk_consent_records_user_id", "fk_creation_counters_user_id", "fk_decision_audit_user_id"];
    private static readonly string[] Tables =
        ["lectures.audit_events", "lectures.consent_events", "lectures.consent_records", "syllabus.decision_audit", "syllabus.creation_counters"];

    /// <summary>The test host's own workers (the syllabus worker polls every 40 ms) can make a migration the deadlock victim; it is rolled back whole, so retry (as PersistenceTests does).</summary>
    private static async Task MigrateAsync(DbContext ctx, string? target)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { await ctx.GetService<IMigrator>().MigrateAsync(target); return; }
            catch (Exception ex) when (attempt < 5 && ex is PostgresException { SqlState: PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure }
                                                       || attempt < 5 && ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.DeadlockDetected })
            {
                await Task.Delay(Random.Shared.Next(50, 250));
            }
        }
    }

    private Task<long> KeyCountAsync() =>
        f.ScalarAsync("select count(*) from pg_constraint where conname in (" + string.Join(",", Keys.Select(k => $"'{k}'")) + ")");

    private async Task SeedEvidenceAsync(Guid user)
    {
        var record = Ids.New();
        await f.ExecAsync($"insert into lectures.consent_records (id, user_id, course_id, session_id, kind, text_version, course_attested, acknowledged_at) values ('{record}', '{user}', '{Ids.New()}', '{Ids.New()}', 'mic_recording', 'draft-1', true, now())");
        await f.ExecAsync($"insert into lectures.consent_events (id, user_id, consent_record_id, session_id, kind, text_version, occurred_at) values ('{Ids.New()}', '{user}', '{record}', '{Ids.New()}', 'Start', 'draft-1', now())");
        await f.ExecAsync($"insert into lectures.audit_events (id, user_id, session_id, action, occurred_at) values ('{Ids.New()}', '{user}', null, 'session.delete', now())");
        await f.ExecAsync($"insert into syllabus.decision_audit (id, user_id, syllabus_id, action, occurred_at) values ('{Ids.New()}', '{user}', '{Ids.New()}', 'syllabus_deleted', now())");
        await f.ExecAsync($"insert into syllabus.creation_counters (user_id, day, created) values ('{user}', current_date, 1)");
    }

    [Fact]
    public async Task The_evidence_guard_migrations_remove_orphan_evidence_keep_the_rest_and_add_validated_deferred_keys_without_cascade()
    {
        _ = f.CreateClient(); // the host migrated everything at start-up
        Assert.Equal(5, await KeyCountAsync());
        using var scope = f.Services.CreateScope();
        var lectures = scope.ServiceProvider.GetRequiredService<LecturesDbContext>();
        var syllabus = scope.ServiceProvider.GetRequiredService<SyllabusDbContext>();
        await MigrateAsync(syllabus, SyllabusBefore);
        await MigrateAsync(lectures, LecturesBefore);
        Assert.Equal(0, await KeyCountAsync());

        // a database as it looked before the guard: one live user with evidence, and evidence of a user an earlier raw delete removed
        var kept = Ids.New();
        await f.ExecAsync($"insert into identity.users (id, external_subject, email, display_name, created_at) values ('{kept}', 'test:{kept}', '{kept:N}@test.invalid', 'T', now())");
        var orphan = Ids.New();
        await SeedEvidenceAsync(kept);
        await SeedEvidenceAsync(orphan);
        foreach (var t in Tables) Assert.Equal(1, await f.ScalarAsync($"select count(*) from {t} where user_id = '{orphan}'"));

        await MigrateAsync(lectures, null);
        await MigrateAsync(syllabus, null);
        Assert.Empty(await lectures.Database.GetPendingMigrationsAsync());
        Assert.Empty(await syllabus.Database.GetPendingMigrationsAsync());

        foreach (var t in Tables)
        {
            Assert.Equal(0, await f.ScalarAsync($"select count(*) from {t} where user_id = '{orphan}'"));
            Assert.Equal(1, await f.ScalarAsync($"select count(*) from {t} where user_id = '{kept}'"));
        }
        await using var conn = new NpgsqlConnection(f.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "select conname, convalidated, condeferrable, condeferred, confdeltype::text, confrelid::regclass::text from pg_constraint where conname = any(@k) order by conname", conn);
        cmd.Parameters.AddWithValue("k", Keys);
        var found = new List<string>();
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync())
                found.Add($"{r.GetString(0)} validated={r.GetBoolean(1)} deferrable={r.GetBoolean(2)} deferred={r.GetBoolean(3)} ondelete={r.GetString(4)} ref={r.GetString(5)}");
        Assert.Equal(Keys.Select(k => $"{k} validated=True deferrable=True deferred=True ondelete=a ref=identity.users"), found);
        // AER-08: no extra index; the commit-time check of a user delete uses the existing indexes that lead with user_id
        Assert.Equal(0, await f.ScalarAsync("select count(*) from pg_indexes where indexname = 'ix_consent_records_user_id'"));
        Assert.Equal(1, await f.ScalarAsync("select count(*) from pg_indexes where indexname = 'ix_consent_records_user_course'"));
        // and the guard works on the migrated database: the kept user cannot be deleted without the purge, only with it
        await Assert.ThrowsAsync<PostgresException>(() => f.ExecAsync($"delete from identity.users where id = '{kept}'"));
        await f.EraseUserBySqlAsync(kept);
        foreach (var t in Tables) Assert.Equal(0, await f.ScalarAsync($"select count(*) from {t} where user_id = '{kept}'"));
    }
}
