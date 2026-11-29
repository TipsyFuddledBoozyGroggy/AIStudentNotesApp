using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Text;
using Npgsql;
using Tether.IntegrationTests.Infrastructure;
using Tether.SharedKernel.Account;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tether.IntegrationTests;

/// <summary>What the test-only participant does in its purge step (the last step before COMMIT). Off unless a test switches it on.</summary>
public sealed class ErasureFaultSwitch
{
    public enum Fault { Off, KillBackend, CommitThenKillBackend }
    public volatile Fault Mode = Fault.Off;
    public string SideConnection = "";
}

/// <summary>
/// Test-only erasure participant (Order 99, after Lectures and Syllabus). It can end the erasure's own backend just before Identity sends
/// COMMIT, so the COMMIT gets no answer; optionally it first commits the transaction itself on the wire, behind the driver's back, which is
/// "the commit record was written, the answer was lost". Reads and writes nothing of the user's data.
/// </summary>
internal sealed class FaultParticipant(ErasureFaultSwitch fault) : IAccountErasureParticipant
{
    public string Module => "fault";
    public int Order => 99;

    public Task<AccountErasurePreparation> PrepareAsync(DbTransaction transaction, Guid userId, CancellationToken ct) =>
        Task.FromResult(AccountErasurePreparation.Proceed([]));

    public async Task PurgeAsync(DbTransaction transaction, Guid userId, CancellationToken ct)
    {
        if (fault.Mode == ErasureFaultSwitch.Fault.Off) return;
        int pid;
        await using (var p = transaction.Connection!.CreateCommand())
        {
            p.Transaction = transaction;
            p.CommandText = "SELECT pg_backend_pid()";
            pid = Convert.ToInt32(await p.ExecuteScalarAsync(CancellationToken.None));
        }
        if (fault.Mode == ErasureFaultSwitch.Fault.CommitThenKillBackend)
        {
            await using var commit = transaction.Connection!.CreateCommand();
            commit.Transaction = transaction;
            commit.CommandText = "COMMIT";
            await commit.ExecuteNonQueryAsync(CancellationToken.None);
        }
        await using var side = new NpgsqlConnection(fault.SideConnection);
        await side.OpenAsync(CancellationToken.None);
        await using (var kill = new NpgsqlCommand("select pg_terminate_backend(@p)", side))
        {
            kill.Parameters.AddWithValue("p", pid);
            await kill.ExecuteNonQueryAsync(CancellationToken.None);
        }
        var until = Environment.TickCount64 + 5000;
        while (Environment.TickCount64 < until) // until the backend is really gone, so the COMMIT that follows cannot reach it
        {
            await using var gone = new NpgsqlCommand("select count(*) from pg_stat_activity where pid = @p", side);
            gone.Parameters.AddWithValue("p", pid);
            if (Convert.ToInt64(await gone.ExecuteScalarAsync(CancellationToken.None)) == 0) return;
            await Task.Delay(20, CancellationToken.None);
        }
    }

    public Task AfterCommitAsync(Guid userId, IReadOnlyList<Guid> preparedIds, CancellationToken ct) => Task.CompletedTask;
}

public sealed class AccountErasureFaultFactory : ApiFactory
{
    public LogCanaryTests.CapturingProvider Logs { get; } = new();
    public ErasureFaultSwitch Fault { get; } = new();
    protected override int MaxPoolSize => RacePool.Size;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(s =>
        {
            s.AddSingleton<ILoggerProvider>(Logs);
            s.AddSingleton(Fault);
            s.AddScoped<IAccountErasureParticipant, FaultParticipant>();
        });
    }
}

/// <summary>
/// AER-01 (docs/security/account-erasure-review.md): the branches of the erasure transaction that end it other than by success or the retry
/// count. The 15-second deadline reached for real; the request aborted; a COMMIT that gets no answer, read back both ways. Ported from the
/// reviewer's probes. Mock stack only.
/// </summary>
[Collection(RacePool.Name)]
public class AccountErasureFaultTests(AccountErasureFaultFactory f) : NotesTestBase(f), IClassFixture<AccountErasureFaultFactory>
{
    private const string Api = "/api/v1";
    private AccountErasureFaultFactory Fx => (AccountErasureFaultFactory)F;
    private string Unpooled => new NpgsqlConnectionStringBuilder(F.ConnectionString) { Pooling = false }.ConnectionString;

    private static HttpRequestMessage Erasure() =>
        new(HttpMethod.Post, Api + "/me/erasure") { Content = new StringContent("""{"confirm":{"deleteEverything":true}}""", Encoding.UTF8, "application/json") };

    private Task<long> UserRowsAsync(Guid id) => F.ScalarAsync($"select count(*) from identity.users where id = '{id}'");

    private async Task<long> OwnedRowsAsync(Guid id) =>
        await F.ScalarAsync($"select (select count(*) from identity.users where id = '{id}') + (select count(*) from identity.sessions where user_id = '{id}') + " +
                            $"(select count(*) from courses.courses where user_id = '{id}') + (select count(*) from lectures.lecture_sessions where user_id = '{id}') + " +
                            $"(select count(*) from lectures.consent_records where user_id = '{id}') + (select count(*) from lectures.consent_events where user_id = '{id}') + " +
                            $"(select count(*) from lectures.audit_events where user_id = '{id}') + (select count(*) from transcript.transcript_events where user_id = '{id}')");

    private string[] LinesSince(int mark, string contains) => Fx.Logs.Lines.Skip(mark).Where(l => l.Contains(contains, StringComparison.Ordinal)).ToArray();

    private async Task<long> BusyAsync(string like)
    {
        await using var c = new NpgsqlConnection(Unpooled);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand("select count(*) from pg_stat_activity where datname = current_database() and pid <> pg_backend_pid() and state <> 'idle' and query like @q", c);
        cmd.Parameters.AddWithValue("q", "%" + like + "%");
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private async Task WaitForLockWaitAsync(string like, int timeoutMs = 8000)
    {
        var end = Environment.TickCount64 + timeoutMs;
        await using var c = new NpgsqlConnection(Unpooled);
        await c.OpenAsync();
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

    [Fact]
    public async Task The_15_second_deadline_itself_cancels_the_running_statement_and_answers_409_with_nothing_deleted()
    {
        var (a, _) = await StoppedSessionAsync(finals: 1);
        var course = Guid.Parse((await F.TextAsync($"select id from courses.courses where user_id = '{a.UserId}'"))!);
        var before = await OwnedRowsAsync(a.UserId);
        var mark = Fx.Logs.Lines.Count;
        // H2 holds the course row throughout: every attempt that gets past the user row waits 2 s in the cascade, then fails 55P03.
        await using var h2 = new NpgsqlConnection(Unpooled);
        await h2.OpenAsync();
        var tx2 = await HoldAsync(h2, "select 1 from courses.courses where id = @id for update", course);
        // H1 takes the user row KEY SHARE for 1.6 s at a time and takes it again as soon as an attempt rolled back, so each attempt lasts about
        // 3.6 s: four end at about 14.4 s and the fifth is cut by the deadline, not by the attempt count.
        using var stop = new CancellationTokenSource();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var h1 = Task.Run(async () =>
        {
            await using var c = new NpgsqlConnection(Unpooled);
            await c.OpenAsync();
            while (!stop.IsCancellationRequested)
            {
                await using var t = await HoldAsync(c, "select 1 from identity.users where id = @id for key share", a.UserId);
                first.TrySetResult();
                try { await Task.Delay(1600, stop.Token); } catch (OperationCanceledException) { }
                await t.CommitAsync();
            }
        });
        await first.Task;
        var sw = Stopwatch.StartNew();
        var res = await a.Client.SendAsync(Erasure());
        sw.Stop();
        stop.Cancel();
        await h1;
        await tx2.RollbackAsync();

        await AccountSchemas.AssertProblemAsync(res, HttpStatusCode.Conflict, "concurrency_conflict");
        Assert.InRange(sw.Elapsed.TotalSeconds, 14.0, 17.5);
        var lines = LinesSince(mark, "account.erasure.");
        Assert.Contains(lines, l => l.Contains("15-second deadline", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains("account.erasure.completed", StringComparison.Ordinal) || l.Contains("account.erasure.unknown", StringComparison.Ordinal));
        Assert.Equal(before, await OwnedRowsAsync(a.UserId));
        Assert.Equal(HttpStatusCode.OK, (await a.Client.GetAsync(Api + "/me")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await a.Client.SendAsync(Erasure())).StatusCode); // a retry is safe
        Assert.Equal(0, await OwnedRowsAsync(a.UserId));
    }

    [Fact]
    public async Task An_aborted_request_ends_the_transaction_at_once_and_deletes_nothing()
    {
        var (a, _) = await StoppedSessionAsync(finals: 1);
        var before = await OwnedRowsAsync(a.UserId);
        var mark = Fx.Logs.Lines.Count;
        await using var holder = new NpgsqlConnection(Unpooled);
        await holder.OpenAsync();
        var tx = await HoldAsync(holder, "select 1 from identity.users where id = @id for key share", a.UserId);
        using var cts = new CancellationTokenSource();
        var erasure = a.Client.SendAsync(Erasure(), cts.Token);
        await WaitForLockWaitAsync("FROM identity.users WHERE id = $1 FOR UPDATE");
        var sw = Stopwatch.StartNew();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => erasure);
        // the server lets go well inside the lock timeout: no backend of this database is still in the erasure's statement or transaction
        var gone = false;
        while (sw.ElapsedMilliseconds < 4000 && !gone)
        {
            gone = await BusyAsync("identity.users WHERE id = $1 FOR UPDATE") == 0 && await BusyAsync("lock_timeout") == 0;
            if (!gone) await Task.Delay(25);
        }
        var endedAfterMs = sw.ElapsedMilliseconds;
        await tx.CommitAsync();
        Assert.True(gone, "the erasure transaction was still open 4 s after the request was aborted");
        Assert.True(endedAfterMs < 1500, $"the transaction ended {endedAfterMs} ms after the abort (the 2 s lock timeout would end it anyway)");
        Assert.True(await Rt.WaitAsync(() => Task.FromResult(LinesSince(mark, "aborted request").Length > 0)), "the abort is logged as such");
        Assert.Empty(LinesSince(mark, "account.erasure.completed"));
        Assert.Equal(before, await OwnedRowsAsync(a.UserId));
        Assert.Equal(HttpStatusCode.OK, (await a.Client.GetAsync(Api + "/me")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await a.Client.SendAsync(Erasure())).StatusCode); // a retry is safe
        Assert.Equal(0, await OwnedRowsAsync(a.UserId));
    }

    [Fact]
    public async Task A_commit_whose_connection_is_ended_before_it_is_answered_is_read_back_as_not_deleted_and_answered_409()
    {
        var (a, _) = await StoppedSessionAsync(finals: 1);
        var before = await OwnedRowsAsync(a.UserId);
        var mark = Fx.Logs.Lines.Count;
        Fx.Fault.SideConnection = Unpooled;
        Fx.Fault.Mode = ErasureFaultSwitch.Fault.KillBackend;
        HttpResponseMessage res;
        try { res = await a.Client.SendAsync(Erasure()); }
        finally { Fx.Fault.Mode = ErasureFaultSwitch.Fault.Off; }

        // AER-02: the COMMIT met a dead connection (no answer, or FATAL 57P01): the read-back found the row, so "nothing was deleted" is true
        await AccountSchemas.AssertProblemAsync(res, HttpStatusCode.Conflict, "concurrency_conflict");
        Assert.Equal(before, await OwnedRowsAsync(a.UserId));
        Assert.Single(LinesSince(mark, "account.erasure.unknown"), l => l.Contains("still exists", StringComparison.Ordinal));
        Assert.Empty(LinesSince(mark, "account.erasure.completed"));
        Assert.Empty(LinesSince(mark, "Unhandled exception"));
        Assert.Equal(HttpStatusCode.OK, (await a.Client.GetAsync(Api + "/me")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await a.Client.SendAsync(Erasure())).StatusCode); // a retry is safe
        Assert.Equal(0, await OwnedRowsAsync(a.UserId));
    }

    [Fact]
    public async Task A_commit_that_was_applied_but_never_answered_is_read_back_as_deleted_answered_200_and_runs_the_after_commit_steps()
    {
        var (a, _) = await StoppedSessionAsync(finals: 1);
        var mark = Fx.Logs.Lines.Count;
        Fx.Fault.SideConnection = Unpooled;
        Fx.Fault.Mode = ErasureFaultSwitch.Fault.CommitThenKillBackend;
        HttpResponseMessage res;
        try { res = await a.Client.SendAsync(Erasure()); }
        finally { Fx.Fault.Mode = ErasureFaultSwitch.Fault.Off; }

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        AccountSchemas.AssertValid("account-erasure-response", await res.Content.ReadAsStringAsync());
        Assert.Contains(res.Headers.GetValues("Set-Cookie"), h => ApiFactory.IsSessionCookie(h) && h.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0, await OwnedRowsAsync(a.UserId));
        // the read-back said "gone", so the after-commit steps and the one re-erasure record ran; no false "unknown" alarm
        Assert.Single(LinesSince(mark, "account.erasure.completed"), l => l.Contains("Counts=lectures=1,syllabi=0,fault=0", StringComparison.Ordinal));
        Assert.Empty(LinesSince(mark, "account.erasure.unknown"));
        await (await a.Client.GetAsync(Api + "/me")).AssertProblemAsync(HttpStatusCode.Unauthorized, "unauthenticated");
    }

    [Fact]
    public async Task With_the_fault_switch_off_the_test_participant_changes_nothing()
    {
        var (a, _) = await StoppedSessionAsync(finals: 1);
        var mark = Fx.Logs.Lines.Count;
        Assert.Equal(HttpStatusCode.OK, (await a.Client.SendAsync(Erasure())).StatusCode);
        Assert.Equal(0, await UserRowsAsync(a.UserId));
        Assert.True(await Rt.WaitAsync(() => Task.FromResult(LinesSince(mark, "account.erasure.completed").Length == 1)));
        Assert.Contains("Attempts=1;", LinesSince(mark, "account.erasure.completed").Single());
    }
}
