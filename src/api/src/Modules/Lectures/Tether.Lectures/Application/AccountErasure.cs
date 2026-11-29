using System.Data.Common;
using Tether.Lectures.Contracts;
using Tether.Lectures.Domain;
using Tether.Lectures.Persistence;
using Tether.SharedKernel.Account;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Tether.Lectures.Application;

/// <summary>
/// Lectures' part of account erasure (account.v1 section 3). Prepare, under Identity's user row lock: refuse while a lecture is Active or Paused
/// (the race-free re-check of the route's first check; lectures are only ever inserted as Active and resumed from Paused, and both need this
/// user's row, so nothing can go live after this read), and read the lecture ids. Purge, after the user delete: <c>lectures.purge_evidence</c>.
/// After the commit: forget each lecture's activity and tell the lifecycle observers it is deleted (Transcript closes sockets and hub joins,
/// AI tombstones and cancels the scope). Deliberately NOT the course-purge path: that one writes <c>session.delete</c> audit rows after its
/// commit, which would re-create evidence for an erased user (and now fail on the evidence key).
/// </summary>
internal sealed class LecturesErasureParticipant(
    LecturesDbContext db, SessionActivityTracker activity, IEnumerable<ISessionLifecycleObserver> observers, ILogger<LecturesErasureParticipant> log)
    : IAccountErasureParticipant, IAccountLiveLecture
{
    public string Module => "lectures";
    public int Order => 10;

    public async Task<AccountErasurePreparation> PrepareAsync(DbTransaction transaction, Guid userId, CancellationToken ct)
    {
        await using (var live = Command(transaction, "SELECT EXISTS (SELECT 1 FROM lectures.lecture_sessions WHERE user_id = @u AND state IN ('Active', 'Paused'))", userId))
            if (await live.ExecuteScalarAsync(ct) is true) return AccountErasurePreparation.Refuse(AccountErasureRefusal.LiveLecture);
        var ids = new List<Guid>();
        await using var cmd = Command(transaction, "SELECT id FROM lectures.lecture_sessions WHERE user_id = @u", userId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) ids.Add(r.GetGuid(0));
        return AccountErasurePreparation.Proceed(ids);
    }

    public async Task PurgeAsync(DbTransaction transaction, Guid userId, CancellationToken ct)
    {
        await using var cmd = Command(transaction, "SELECT lectures.purge_evidence(@u)", userId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task AfterCommitAsync(Guid userId, IReadOnlyList<Guid> preparedIds, CancellationToken ct)
    {
        foreach (var id in preparedIds)
        {
            activity.Forget(id);
            foreach (var o in observers)
            {
                try { await o.OnDeletedAsync(userId, id, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { log.LogWarning("Lifecycle observer failed: {ExceptionType}", ex.GetType().Name); }
            }
        }
    }

    /// <summary>For data controls and the erasure route's first check: a plain read, the caller's own lecture only.</summary>
    public async Task<Guid?> FindLiveAsync(Guid userId, CancellationToken ct) =>
        await db.Sessions.AsNoTracking()
            .Where(s => s.UserId == userId && (s.State == SessionState.Active || s.State == SessionState.Paused))
            .OrderBy(s => s.Id).Select(s => (Guid?)s.Id).FirstOrDefaultAsync(ct);

    private static DbCommand Command(DbTransaction tx, string sql, Guid userId)
    {
        var cmd = tx.Connection!.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        var p = cmd.CreateParameter();
        p.ParameterName = "u";
        p.Value = userId;
        cmd.Parameters.Add(p);
        return cmd;
    }
}
