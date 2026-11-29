using Tether.Courses.Domain;
using Tether.Courses.Persistence;
using Tether.IntegrationTests.Infrastructure;
using Tether.Identity.Persistence;
using Tether.Lectures.Persistence;
using Tether.SharedKernel;
using Tether.SharedKernel.Persistence;
using Tether.Syllabus.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Tether.IntegrationTests;

public class PersistenceTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private sealed class FakeUser(Guid? id) : ICurrentUser { public Guid? UserId { get; } = id; }

    /// <summary>
    /// Rolls a module's migrations to <paramref name="target"/> (null = latest), retrying a deadlock or serialization failure. Reason
    /// (2026-10-31, seen in a full-suite run as 40P01 at the Syllabus rollback): the test host keeps its own background workers running
    /// (the syllabus worker polls extraction_jobs every 40 ms in tests), and a Down migration's DROP TABLE takes exclusive locks on several
    /// tables in its own order, so PostgreSQL can pick the migration as the deadlock victim. Each migration runs in its own transaction
    /// and is rolled back whole, so a retry is safe. Production never rolls back migrations under a running app; this is a harness race,
    /// not a product path, and nothing else is retried.
    /// </summary>
    private static async Task MigrateWithRetryAsync(DbContext ctx, string? target)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { await ctx.GetService<IMigrator>().MigrateAsync(target); return; }
            catch (Exception ex) when (attempt < 5 && IsDeadlockOrSerialization(ex)) { await Task.Delay(Random.Shared.Next(50, 250)); }
        }
    }

    private static bool IsDeadlockOrSerialization(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
            if (e is PostgresException { SqlState: PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure }) return true;
        return false;
    }

    private CoursesDbContext Ctx(Guid? user)
    {
        var fake = new FakeUser(user);
        var options = new DbContextOptionsBuilder<CoursesDbContext>()
            .UseNpgsql(factory.ConnectionString, n => n.MigrationsHistoryTable("__ef_migrations_history", CoursesDbContext.Schema))
            .AddInterceptors(new OwnershipSaveChangesInterceptor(fake)).Options;
        return new CoursesDbContext(options, fake);
    }

    /// <summary>ADR-014: courses.user_id has a database FK, so owners must exist as identity.users rows.</summary>
    private async Task<Guid> UserAsync()
    {
        var id = Ids.New();
        await factory.ExecAsync($"insert into identity.users (id, external_subject, email, display_name, created_at) values ('{id}', 'test:{id}', '{id:N}@test.local', 'T', now())");
        return id;
    }

    private static Course NewCourse(string name, Guid? owner = null) => new()
    {
        Id = Ids.New(), Name = name, UserId = owner ?? Guid.Empty,
        CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
    };

    [Fact]
    public async Task Migrations_have_been_applied_to_the_throwaway_database()
    {
        factory.AssertUsesTestDatabase();
        _ = factory.CreateClient(); // boots host, which migrates in Development
        await using var ctx = Ctx(Guid.NewGuid());
        Assert.Empty(await ctx.Database.GetPendingMigrationsAsync());
    }

    [Fact]
    public async Task Interceptor_stamps_owner_on_insert()
    {
        _ = factory.CreateClient();
        var alice = await UserAsync();
        var course = NewCourse("stamped");
        await using (var ctx = Ctx(alice)) { ctx.Courses.Add(course); await ctx.SaveChangesAsync(); }
        await using (var ctx = Ctx(alice)) Assert.Equal(alice, (await ctx.Courses.SingleAsync(c => c.Id == course.Id)).UserId);
    }

    [Fact]
    public async Task Interceptor_rejects_insert_for_another_user_and_anonymous_writes()
    {
        _ = factory.CreateClient();
        await using (var ctx = Ctx(Guid.NewGuid()))
        {
            ctx.Courses.Add(NewCourse("forged", owner: Guid.NewGuid()));
            await Assert.ThrowsAsync<OwnershipViolationException>(() => ctx.SaveChangesAsync());
        }
        await using (var ctx = Ctx(null))
        {
            ctx.Courses.Add(NewCourse("anon"));
            await Assert.ThrowsAsync<OwnershipViolationException>(() => ctx.SaveChangesAsync());
        }
    }

    [Fact]
    public async Task Interceptor_rejects_reassigning_ownership()
    {
        _ = factory.CreateClient();
        var alice = await UserAsync();
        var course = NewCourse("mine");
        await using (var ctx = Ctx(alice)) { ctx.Courses.Add(course); await ctx.SaveChangesAsync(); }
        await using (var ctx = Ctx(alice))
        {
            var c = await ctx.Courses.SingleAsync(x => x.Id == course.Id);
            c.UserId = Guid.NewGuid();
            await Assert.ThrowsAsync<OwnershipViolationException>(() => ctx.SaveChangesAsync());
        }
    }

    [Fact]
    public async Task Query_filter_scopes_every_query_to_the_current_user_and_anonymous_sees_nothing()
    {
        _ = factory.CreateClient();
        var alice = await UserAsync(); var bob = await UserAsync();
        var a = NewCourse("a-only"); var b = NewCourse("b-only");
        await using (var ctx = Ctx(alice)) { ctx.Courses.Add(a); await ctx.SaveChangesAsync(); }
        await using (var ctx = Ctx(bob)) { ctx.Courses.Add(b); await ctx.SaveChangesAsync(); }

        await using (var ctx = Ctx(alice))
        {
            Assert.Equal([a.Id], await ctx.Courses.Select(c => c.Id).ToListAsync());
            Assert.Null(await ctx.Courses.FirstOrDefaultAsync(c => c.Id == b.Id));
            Assert.Equal(0, await ctx.Courses.CountAsync(c => c.Id == b.Id));
        }
        await using (var ctx = Ctx(null)) Assert.Empty(await ctx.Courses.ToListAsync());
    }

    [Fact]
    public void Every_user_owned_entity_has_a_global_query_filter()
    {
        _ = factory.CreateClient();
        using var ctx = Ctx(Guid.NewGuid());
        var owned = ctx.Model.GetEntityTypes().Where(t => typeof(IUserOwned).IsAssignableFrom(t.ClrType)).ToList();
        Assert.NotEmpty(owned);
        foreach (var t in owned) Assert.NotEmpty(t.GetDeclaredQueryFilters());
    }

    [Fact]
    public async Task Courses_table_exposes_unique_id_user_id_for_composite_fks_in_later_milestones()
    {
        _ = factory.CreateClient();
        await using var conn = new NpgsqlConnection(factory.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "select count(*) from pg_indexes where schemaname='courses' and indexname='ux_courses_id_user_id'", conn);
        Assert.Equal(1L, (long)(await cmd.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Migrations_apply_roll_back_and_reapply_cleanly()
    {
        _ = factory.CreateClient();
        var sp = factory.Services;
        using var scope = sp.CreateScope();
        var courses = scope.ServiceProvider.GetRequiredService<CoursesDbContext>();
        var identity = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var lectures = scope.ServiceProvider.GetRequiredService<LecturesDbContext>();
        var transcript = scope.ServiceProvider.GetRequiredService<Tether.Transcript.Persistence.TranscriptDbContext>();

        var ai = scope.ServiceProvider.GetRequiredService<Tether.Ai.Persistence.AiDbContext>();
        var syllabus = scope.ServiceProvider.GetRequiredService<SyllabusDbContext>();
        var docs = scope.ServiceProvider.GetRequiredService<Tether.Docs.Persistence.DocsDbContext>();
        await MigrateWithRetryAsync(docs, "0"); // Docs references Lectures and Identity: it goes first on the way down
        Assert.Empty(await docs.Database.GetAppliedMigrationsAsync());
        await MigrateWithRetryAsync(syllabus, "0"); // Syllabus references Courses and Identity: it goes first on the way down
        Assert.Empty(await syllabus.Database.GetAppliedMigrationsAsync());
        await MigrateWithRetryAsync(ai, "0");
        await MigrateWithRetryAsync(transcript, "0");
        await MigrateWithRetryAsync(lectures, "0");
        await MigrateWithRetryAsync(courses, "0");
        await MigrateWithRetryAsync(identity, "0");
        Assert.Empty(await lectures.Database.GetAppliedMigrationsAsync());
        Assert.Empty(await courses.Database.GetAppliedMigrationsAsync());
        Assert.Empty(await identity.Database.GetAppliedMigrationsAsync());

        await MigrateWithRetryAsync(identity, null);
        await MigrateWithRetryAsync(courses, null);
        await MigrateWithRetryAsync(lectures, null);
        Assert.Empty(await lectures.Database.GetPendingMigrationsAsync());
        await MigrateWithRetryAsync(transcript, null);
        Assert.Empty(await transcript.Database.GetPendingMigrationsAsync());
        await MigrateWithRetryAsync(ai, null);
        Assert.Empty(await ai.Database.GetPendingMigrationsAsync());
        await MigrateWithRetryAsync(syllabus, null);
        Assert.Empty(await syllabus.Database.GetPendingMigrationsAsync());
        await MigrateWithRetryAsync(docs, null);
        Assert.Empty(await docs.Database.GetPendingMigrationsAsync());
        Assert.Empty(await courses.Database.GetPendingMigrationsAsync());
        Assert.Empty(await identity.Database.GetPendingMigrationsAsync());
    }

    // ---- ADR-014: the one allow-listed cross-schema FK ----

    [Fact]
    public async Task Cross_schema_foreign_keys_are_exactly_the_allow_listed_set()
    {
        _ = factory.CreateClient();
        await using var conn = new NpgsqlConnection(factory.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            select con.conname, ns.nspname, rns.nspname, con.confdeltype::text
            from pg_constraint con
            join pg_class c on c.oid = con.conrelid join pg_namespace ns on ns.oid = c.relnamespace
            join pg_class rc on rc.oid = con.confrelid join pg_namespace rns on rns.oid = rc.relnamespace
            where con.contype = 'f' and ns.nspname <> rns.nspname
            """, conn);
        var found = new List<(string, string, string, string)>();
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync()) found.Add((r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3)));
        // The database collation decides the order of ORDER BY conname, so compare in ordinal order.
        found = [.. found.OrderBy(x => x.Item1, StringComparer.Ordinal)];

        // Allow-list (docs/architecture/backend-foundation.md): ADR-014 courses.user_id -> identity.users, and ADR-019
        // lecture_sessions.user_id -> identity.users / lecture_sessions.course_id -> courses.courses, all ON DELETE CASCADE ('c').
        // P2-B1 (docs/data/schema-syllabus-p2.md section 9): four Syllabus entries, all composite or user FKs, all CASCADE: syllabi and
        // calendar_events to courses, idempotency_keys to courses and (so content-free tombstones die with the account) to identity.users.
        Assert.Equal(
        [
            ("fk_ai_usage_user_id", "ai", "identity", "c"),
            ("fk_audio_progress_session_user", "transcript", "lectures", "c"),
            ("fk_audit_events_user_id", "lectures", "identity", "a"), // account.v1 evidence guard (M011): DEFERRABLE INITIALLY DEFERRED, NO ACTION, never a cascade
            ("fk_calendar_events_course_user", "syllabus", "courses", "c"),
            ("fk_catch_ups_session_user", "ai", "lectures", "c"),
            ("fk_consent_events_user_id", "lectures", "identity", "a"), // evidence guard (M011)
            ("fk_consent_records_user_id", "lectures", "identity", "a"), // evidence guard (M011)
            ("fk_courses_user_id", "courses", "identity", "c"),
            ("fk_creation_counters_user_id", "syllabus", "identity", "a"), // evidence guard (S004)
            ("fk_decision_audit_user_id", "syllabus", "identity", "a"), // evidence guard (S004)
            ("fk_demo_docs_session_user", "docs", "lectures", "c"), // item 3 (D001): the Demo Doc export, composite (session_id, user_id), cascade with the lecture
            ("fk_doc_exports_session_user", "docs", "lectures", "c"),
            ("fk_doc_targets_session_user", "docs", "lectures", "c"),
            ("fk_docs_audit_events_user", "docs", "identity", "c"), // content-free audit, removed by account erasure (PO-20aw)
            ("fk_idempotency_keys_course_user", "syllabus", "courses", "c"),
            ("fk_idempotency_keys_user", "syllabus", "identity", "c"),
            ("fk_lecture_notes_session_user", "ai", "lectures", "c"), // PO-18d (A005): notes after Stop, composite, cascade with the session
            ("fk_lecture_sessions_course_id", "lectures", "courses", "c"),
            ("fk_lecture_sessions_user_id", "lectures", "identity", "c"),
            ("fk_summary_revisions_session_user", "ai", "lectures", "c"),
            ("fk_syllabi_course_user", "syllabus", "courses", "c"),
            ("fk_transcript_events_session_user", "transcript", "lectures", "c"),
        ], found);
    }

    /// <summary>
    /// Tables with a <c>user_id</c> that may have no foreign key path to identity.users, each with its reason. Empty on purpose: since the
    /// account.v1 evidence guard (M011, S004) every such table has one, so account erasure can neither miss its rows nor leave them behind.
    /// </summary>
    private static readonly Dictionary<string, string> UserIdWithoutKeyPath = new();

    [Fact]
    public async Task Every_table_with_a_user_id_has_a_foreign_key_path_on_that_column_to_identity_users_or_is_allow_listed()
    {
        // AER-11: a new table with a bare user_id (how the five evidence tables started) fails here even when no fixture fills it.
        _ = factory.CreateClient();
        await using var conn = new NpgsqlConnection(factory.ConnectionString);
        await conn.OpenAsync();
        var withUserId = new List<string>();
        await using (var cmd = new NpgsqlCommand("""
            select c.table_schema || '.' || c.table_name from information_schema.columns c
            join information_schema.tables t on t.table_schema = c.table_schema and t.table_name = c.table_name and t.table_type = 'BASE TABLE'
            where c.column_name = 'user_id' and c.table_schema not in ('pg_catalog', 'information_schema') order by 1
            """, conn))
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync()) withUserId.Add(r.GetString(0));
        // every foreign key whose local columns include user_id, with the referenced table and the column user_id maps to there
        var edges = new List<(string From, string To, string ToColumn)>();
        await using (var cmd = new NpgsqlCommand("""
            select ns.nspname || '.' || cl.relname, rns.nspname || '.' || rc.relname, ra.attname
            from pg_constraint con
            join pg_class cl on cl.oid = con.conrelid join pg_namespace ns on ns.oid = cl.relnamespace
            join pg_class rc on rc.oid = con.confrelid join pg_namespace rns on rns.oid = rc.relnamespace
            cross join lateral unnest(con.conkey, con.confkey) as k(l, r)
            join pg_attribute la on la.attrelid = con.conrelid and la.attnum = k.l
            join pg_attribute ra on ra.attrelid = con.confrelid and ra.attnum = k.r
            where con.contype = 'f' and la.attname = 'user_id'
            """, conn))
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync()) edges.Add((r.GetString(0), r.GetString(1), r.GetString(2)));

        // reaches(t): a key maps t.user_id to identity.users.id, or to the user_id of a table that reaches (a composite (id, user_id) key)
        var reaches = new HashSet<string>(edges.Where(e => e.To == "identity.users" && e.ToColumn == "id").Select(e => e.From));
        for (var grew = true; grew;)
        {
            grew = false;
            foreach (var e in edges.Where(e => e.ToColumn == "user_id" && reaches.Contains(e.To)))
                grew |= reaches.Add(e.From);
        }
        Assert.True(withUserId.Count >= 30, $"only {withUserId.Count} tables with user_id were found; the check would be vacuous");
        var missing = withUserId.Where(t => !reaches.Contains(t) && !UserIdWithoutKeyPath.ContainsKey(t)).ToList();
        Assert.True(missing.Count == 0, "tables whose user_id has no foreign key path to identity.users (add a key, or allow-list with a reason): " + string.Join(", ", missing));
        Assert.All(UserIdWithoutKeyPath.Keys, t => Assert.Contains(t, withUserId)); // no stale allow-list entry
        // control: the five evidence tables reach identity.users directly (account.v1 evidence guard)
        foreach (var t in new[] { "lectures.audit_events", "lectures.consent_events", "lectures.consent_records", "syllabus.decision_audit", "syllabus.creation_counters" })
            Assert.Contains(edges, e => e.From == t && e.To == "identity.users" && e.ToColumn == "id");
    }

    [Fact]
    public async Task Database_rejects_a_course_for_an_unknown_user()
    {
        _ = factory.CreateClient();
        await Assert.ThrowsAsync<PostgresException>(() => factory.ExecAsync(
            $"insert into courses.courses (id, user_id, name, created_at, updated_at) values ('{Ids.New()}', '{Ids.New()}', 'orphan', now(), now())"));
    }

    [Fact]
    public async Task Hard_deleting_a_user_cascades_to_their_courses_and_only_theirs()
    {
        _ = factory.CreateClient();
        var gone = await UserAsync(); var kept = await UserAsync();
        await using (var ctx = Ctx(gone)) { ctx.Courses.Add(NewCourse("g1")); ctx.Courses.Add(NewCourse("g2")); await ctx.SaveChangesAsync(); }
        await using (var ctx = Ctx(kept)) { ctx.Courses.Add(NewCourse("k1")); await ctx.SaveChangesAsync(); }
        await factory.EraseUserBySqlAsync(gone); // the cascade plus both evidence purges in one transaction (account.v1 section 3)
        Assert.Equal(0, await factory.ScalarAsync($"select count(*) from courses.courses where user_id = '{gone}'"));
        Assert.Equal(1, await factory.ScalarAsync($"select count(*) from courses.courses where user_id = '{kept}'"));
    }

    // ---- item 9: full rollback is complete. The schemas themselves cannot be dropped by Down: each schema hosts its
    // own __ef_migrations_history table, which EF still needs after Down runs (DROP SCHEMA fails with 2BP01, verified). ----

    [Fact]
    public async Task Rolling_back_every_migration_leaves_no_module_tables_behind()
    {
        _ = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var courses = scope.ServiceProvider.GetRequiredService<CoursesDbContext>();
        var identity = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var lectures = scope.ServiceProvider.GetRequiredService<LecturesDbContext>();
        var transcript = scope.ServiceProvider.GetRequiredService<Tether.Transcript.Persistence.TranscriptDbContext>();
        var ai2 = scope.ServiceProvider.GetRequiredService<Tether.Ai.Persistence.AiDbContext>();
        var syllabus2 = scope.ServiceProvider.GetRequiredService<SyllabusDbContext>();
        var docs2 = scope.ServiceProvider.GetRequiredService<Tether.Docs.Persistence.DocsDbContext>();
        try
        {
            await MigrateWithRetryAsync(docs2, "0");   // first: its FKs reference lectures.lecture_sessions and identity.users
            await MigrateWithRetryAsync(syllabus2, "0");
            await MigrateWithRetryAsync(ai2, "0");
            await MigrateWithRetryAsync(transcript, "0");
            await MigrateWithRetryAsync(lectures, "0");
            await MigrateWithRetryAsync(courses, "0");
            await MigrateWithRetryAsync(identity, "0");
            Assert.Equal(0, await factory.ScalarAsync(
                "select count(*) from pg_tables where schemaname in ('identity','courses','lectures','transcript','ai','syllabus','docs') and tablename <> '__ef_migrations_history'"));
        }
        finally
        {
            await MigrateWithRetryAsync(identity, null);
            await MigrateWithRetryAsync(courses, null);
            await MigrateWithRetryAsync(lectures, null);
            await MigrateWithRetryAsync(transcript, null);
            await MigrateWithRetryAsync(ai2, null);
            await MigrateWithRetryAsync(syllabus2, null);
            await MigrateWithRetryAsync(docs2, null);
        }
    }
}
