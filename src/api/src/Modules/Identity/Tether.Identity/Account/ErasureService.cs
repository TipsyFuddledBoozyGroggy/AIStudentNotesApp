using System.Data;
using System.Data.Common;
using System.Diagnostics;
using Tether.Identity.Persistence;
using Tether.SharedKernel;
using Tether.SharedKernel.Account;
using Tether.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Tether.Identity.Account;

internal enum ErasureResult
{
    /// <summary>Committed: nothing about the account is left in the database.</summary>
    Deleted,
    /// <summary>The user row was already gone when the lock was taken (a second tab lost the race): answered like <see cref="Deleted"/>.</summary>
    AlreadyGone,
    /// <summary>A participant refused under the lock (a lecture is Active or Paused): nothing was written.</summary>
    LiveLecture,
    /// <summary>Retries used up, the deadline passed, the request was aborted, or a foreign key refused the commit: nothing was deleted.</summary>
    Conflict,
    /// <summary>The COMMIT failed without an answer from the server and the outcome could not be read back: neither "deleted" nor "nothing deleted" is known.</summary>
    Unknown,
}

/// <summary>
/// account.v1 section 3 (LD-2026-11-29 (1), (2), (5) and the critiques' amendments): ONE transaction in the request at READ COMMITTED, so every
/// purge statement sees each evidence row committed before it. Per attempt: <c>SET LOCAL lock_timeout = '2s'</c>; lock the user row
/// <c>FOR UPDATE</c> (every insert that needs this user's row, a lecture start, a course, a usage row, a deferred evidence check, waits behind
/// it); the participants' prepare steps; <c>DELETE FROM identity.users</c> (the cascade); the participants' purge steps; commit. Deadlock,
/// serialization failure and lock timeout roll back and retry, at most 4 times with jitter, all inside one 15-second deadline that also ends
/// when the request is aborted. A foreign-key failure at commit (an evidence table that was not purged) is logged content-free and answered
/// as a conflict, never retried. After the commit, best effort and with no database write: revocation observers for every login session,
/// the participants' cancel-only steps, abort of an export in flight, one content-free log line.
/// </summary>
internal sealed class ErasureService(
    IdentityDbContext db, IEnumerable<IAccountErasureParticipant> participants, IEnumerable<IAuthSessionRevocationObserver> observers,
    ExportAbortRegistry exports, ErasureLedger ledger, ILogger<ErasureService> log)
{
    /// <summary>The first attempt plus at most four retries (contract section 3 step 5).</summary>
    public const int MaxAttempts = 5;
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);
    /// <summary>Per attempt, for every lock wait (contract section 3).</summary>
    public const string LockTimeout = "2s";

    private sealed record Prepared(IReadOnlyList<Guid> LoginSessions, IReadOnlyList<(IAccountErasureParticipant Participant, IReadOnlyList<Guid> Ids)> Parts);

    private sealed class CommitOutcomeUnknownException(Prepared prepared, Exception inner) : Exception("The COMMIT got no answer from the server.", inner)
    {
        public Prepared Prepared { get; } = prepared;
    }

    public async Task<ErasureResult> EraseAsync(Guid userId, CancellationToken requestAborted)
    {
        var ordered = participants.OrderBy(p => p.Order).ToList();
        var started = Stopwatch.GetTimestamp();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        deadline.CancelAfter(Deadline);
        var ct = deadline.Token;
        var conn = db.Database.GetDbConnection();
        var attempts = 0;
        (ErasureResult Result, Prepared? Prepared) outcome;
        try
        {
            await conn.OpenAsync(ct);
            while (true)
            {
                attempts++;
                try
                {
                    outcome = await AttemptAsync(conn, userId, ordered, ct);
                    break;
                }
                catch (Exception ex) when (IsRetryable(ex) && !ct.IsCancellationRequested)
                {
                    if (attempts >= MaxAttempts)
                    {
                        log.LogWarning("account.erasure.conflict: {Attempts} attempts lost a lock race; nothing was deleted", attempts);
                        return ErasureResult.Conflict;
                    }
                    await Task.Delay(Random.Shared.Next(50, 250), ct);
                }
            }
        }
        catch (CommitOutcomeUnknownException unknown)
        {
            // The connection that lost its COMMIT answer may be dead without the driver having noticed; it must never serve another request.
            // ClearPool closes it when it is returned below (and the pool's idle connections now), a small price for a rare event.
            if (conn is NpgsqlConnection npgsql) NpgsqlConnection.ClearPool(npgsql);
            var exists = await UserStillExistsAsync(userId);
            if (exists is not false)
            {
                log.LogError("account.erasure.unknown: the commit got no answer ({ExceptionType}); the account {State}", unknown.InnerException?.GetType().Name,
                    exists is true ? "still exists" : "could not be read back");
                return exists is true ? ErasureResult.Conflict : ErasureResult.Unknown;
            }
            outcome = (ErasureResult.Deleted, unknown.Prepared);
        }
        catch (Exception ex) when (PgErrors.IsForeignKeyViolation(ex))
        {
            // Not expected at READ COMMITTED: a table holding the user's id was neither cascaded nor purged. Content-free: type and state only.
            log.LogError("account.erasure.failed: a foreign key refused the commit ({ExceptionType}); nothing was deleted", ex.GetType().Name);
            return ErasureResult.Conflict;
        }
        catch (Exception ex) when (ct.IsCancellationRequested && (ex is OperationCanceledException || ex is DbException || ex is TimeoutException))
        {
            log.LogWarning("account.erasure.conflict: the {Reason} ended the transaction after {Attempts} attempt(s); nothing was deleted",
                requestAborted.IsCancellationRequested ? "aborted request" : "15-second deadline", attempts);
            return ErasureResult.Conflict;
        }
        finally
        {
            try { await conn.CloseAsync(); } catch (Exception) { /* the pool discards a broken connection */ }
        }

        if (outcome.Result != ErasureResult.Deleted) return outcome.Result;
        await AfterCommitAsync(userId, outcome.Prepared!, attempts, Stopwatch.GetElapsedTime(started));
        return ErasureResult.Deleted;
    }

    private static bool IsRetryable(Exception ex) => PgErrors.IsDeadlockOrSerialization(ex) || PgErrors.IsLockTimeout(ex);

    private static async Task<(ErasureResult, Prepared?)> AttemptAsync(DbConnection conn, Guid userId, List<IAccountErasureParticipant> ordered, CancellationToken ct)
    {
        var tx = await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        try
        {
            return await AttemptInAsync(tx, userId, ordered, ct);
        }
        finally
        {
            // Rolls back an attempt that did not commit. On a connection the server ended (a FATAL answer) disposing can throw; that must not
            // replace the exception that says what happened to the COMMIT, and the server has already ended the transaction anyway.
            try { await tx.DisposeAsync(); } catch (Exception) { /* nothing to roll back on a dead connection */ }
        }
    }

    private static async Task<(ErasureResult, Prepared?)> AttemptInAsync(DbTransaction tx, Guid userId, List<IAccountErasureParticipant> ordered, CancellationToken ct)
    {
        await ExecAsync(tx, $"SET LOCAL lock_timeout = '{LockTimeout}'", userId: null, ct);
        // Step 1: the user row lock. Under READ COMMITTED a row deleted by a transaction that committed while we waited returns no row.
        if (await ScalarAsync(tx, "SELECT 1 FROM identity.users WHERE id = @u FOR UPDATE", userId, ct) is null)
        {
            await tx.RollbackAsync(CancellationToken.None);
            return (ErasureResult.AlreadyGone, null);
        }
        // Step 2: the participants' prepare steps (Lectures re-checks the live lecture), and the login sessions for the revocation observers.
        var sessions = new List<Guid>();
        await using (var cmd = Command(tx, "SELECT id FROM identity.sessions WHERE user_id = @u", userId))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) sessions.Add(r.GetGuid(0));
        var parts = new List<(IAccountErasureParticipant, IReadOnlyList<Guid>)>(ordered.Count);
        foreach (var p in ordered)
        {
            var prepared = await p.PrepareAsync(tx, userId, ct);
            if (prepared.Refusal != AccountErasureRefusal.None)
            {
                await tx.RollbackAsync(CancellationToken.None);
                return (ErasureResult.LiveLecture, null);
            }
            parts.Add((p, prepared.Ids));
        }
        // Step 3: the cascade. Step 4: what it cannot reach. The deferred evidence keys are checked at commit, after the purges.
        await ExecAsync(tx, "DELETE FROM identity.users WHERE id = @u", userId, ct);
        foreach (var p in ordered) await p.PurgeAsync(tx, userId, ct);
        var result = new Prepared(sessions, parts);
        // AER-03: a request aborted or a deadline passed before COMMIT is sent is a plain rollback (nothing was sent), not an unknown outcome
        ct.ThrowIfCancellationRequested();
        try
        {
            await tx.CommitAsync(ct);
        }
        catch (Exception ex) when (!IsDefinitiveRefusal(ex))
        {
            throw new CommitOutcomeUnknownException(result, ex); // the server did not answer the COMMIT: it may or may not have committed
        }
        return (ErasureResult.Deleted, result);
    }

    /// <summary>
    /// AER-02: true only when the server answered the COMMIT with an ordinary ERROR (a deferred key, a deadlock, a cancel), which means the
    /// transaction certainly rolled back. A FATAL or PANIC answer ends the connection (57P01 admin shutdown and the like) and can arrive after
    /// the commit record was written; so can a connection failure (class 08) or an internal error (XX). Those, and an exception with no server
    /// answer at all, go to the read-back.
    /// </summary>
    private static bool IsDefinitiveRefusal(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
            if (e is PostgresException pg)
                return string.Equals(pg.InvariantSeverity, "ERROR", StringComparison.Ordinal)
                       && !pg.SqlState.StartsWith("08", StringComparison.Ordinal) && !pg.SqlState.StartsWith("57P0", StringComparison.Ordinal)
                       && !pg.SqlState.StartsWith("XX", StringComparison.Ordinal);
        return false;
    }

    /// <summary>
    /// After a COMMIT that got no answer: reads, on a new connection, whether the user row is still there. <c>FOR KEY SHARE</c> waits for a
    /// commit that is still running (it holds the row <c>FOR UPDATE</c>), so the answer is the final one. Null when the read itself fails.
    /// </summary>
    private async Task<bool?> UserStillExistsAsync(Guid userId)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using var probe = new NpgsqlConnection(db.Database.GetConnectionString());
            await probe.OpenAsync(cts.Token);
            await using var tx = await probe.BeginTransactionAsync(IsolationLevel.ReadCommitted, cts.Token);
            await ExecAsync(tx, "SET LOCAL lock_timeout = '5s'", userId: null, cts.Token);
            var found = await ScalarAsync(tx, "SELECT 1 FROM identity.users WHERE id = @u FOR KEY SHARE", userId, cts.Token);
            await tx.CommitAsync(cts.Token);
            return found is not null;
        }
        catch (Exception ex) when (ex is DbException or OperationCanceledException or TimeoutException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Best effort, never throws, writes nothing to the database (contract section 3 "After commit").</summary>
    private async Task AfterCommitAsync(Guid userId, Prepared prepared, int attempts, TimeSpan duration)
    {
        foreach (var sid in prepared.LoginSessions)
            foreach (var o in observers)
            {
                try { await o.OnRevokedAsync(userId, sid, CancellationToken.None); }
                catch (Exception ex) { log.LogWarning("account.erasure: a revocation observer failed ({ExceptionType})", ex.GetType().Name); }
            }
        foreach (var (p, ids) in prepared.Parts)
        {
            try { await p.AfterCommitAsync(userId, ids, CancellationToken.None); }
            catch (Exception ex) { log.LogWarning("account.erasure: the {Module} after-commit step failed ({ExceptionType})", p.Module, ex.GetType().Name); }
        }
        var exportsAborted = 0;
        try { exportsAborted = exports.AbortUser(userId); }
        catch (Exception ex) { log.LogWarning("account.erasure: aborting an export failed ({ExceptionType})", ex.GetType().Name); }
        var counts = string.Join(",", prepared.Parts.Select(x => x.Participant.Module + "=" + x.Ids.Count));
        log.LogInformation(
            "account.erasure.completed: {Attempts} attempt(s), {DurationMs} ms, {LoginSessions} login session(s), {Counts}, {ExportsAborted} export(s) aborted, subjectHmac {SubjectHmac}",
            attempts, (long)duration.TotalMilliseconds, prepared.LoginSessions.Count, counts, exportsAborted, ledger.SubjectHmac(userId));
    }

    private static DbCommand Command(DbTransaction tx, string sql, Guid? userId)
    {
        var cmd = tx.Connection!.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        if (userId is { } u)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = "u";
            p.Value = u;
            cmd.Parameters.Add(p);
        }
        return cmd;
    }

    private static async Task ExecAsync(DbTransaction tx, string sql, Guid? userId, CancellationToken ct)
    {
        await using var cmd = Command(tx, sql, userId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<object?> ScalarAsync(DbTransaction tx, string sql, Guid userId, CancellationToken ct)
    {
        await using var cmd = Command(tx, sql, userId);
        return await cmd.ExecuteScalarAsync(ct);
    }
}
