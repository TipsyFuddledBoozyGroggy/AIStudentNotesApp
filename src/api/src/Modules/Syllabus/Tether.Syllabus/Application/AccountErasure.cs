using System.Data.Common;
using Tether.SharedKernel.Account;

namespace Tether.Syllabus.Application;

/// <summary>
/// Syllabus' part of account erasure (account.v1 section 3). Prepare, under Identity's user row lock: read the syllabus ids. Purge, after the
/// user delete (syllabi, items, texts, jobs, runs, mock calendar events and keys go by cascade): <c>syllabus.purge_evidence</c> (decision audit
/// and the creation counters). After the commit: cancel each syllabus' extraction job and its in-flight AI calls (<see cref="JobCancellation"/>,
/// in memory only). Deliberately NOT the course-purge handler: that one writes <c>syllabus_deleted</c> audit rows after its commit.
/// A worker that was mid-write when the account went fails on its foreign key and leaves nothing (Jobs.cs survives a failed write).
/// </summary>
internal sealed class SyllabusErasureParticipant(JobCancellation jobs) : IAccountErasureParticipant
{
    public string Module => "syllabi";
    public int Order => 20;

    public async Task<AccountErasurePreparation> PrepareAsync(DbTransaction transaction, Guid userId, CancellationToken ct)
    {
        var ids = new List<Guid>();
        await using var cmd = Command(transaction, "SELECT id FROM syllabus.syllabi WHERE user_id = @u", userId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) ids.Add(r.GetGuid(0));
        return AccountErasurePreparation.Proceed(ids);
    }

    public async Task PurgeAsync(DbTransaction transaction, Guid userId, CancellationToken ct)
    {
        await using var cmd = Command(transaction, "SELECT syllabus.purge_evidence(@u)", userId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public Task AfterCommitAsync(Guid userId, IReadOnlyList<Guid> preparedIds, CancellationToken ct)
    {
        foreach (var id in preparedIds) jobs.Cancel(id);
        return Task.CompletedTask;
    }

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
