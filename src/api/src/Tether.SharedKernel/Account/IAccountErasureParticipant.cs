using System.Data.Common;

namespace Tether.SharedKernel.Account;

/// <summary>Why a participant refuses the erasure in its prepare step. Closed set; each value maps to one problem code in Identity.</summary>
public enum AccountErasureRefusal
{
    None = 0,
    /// <summary>A lecture of the user is Active or Paused (account.v1 section 3 check (a), re-checked under the user lock): 409 invalid_state.</summary>
    LiveLecture = 1,
}

/// <summary>
/// What a participant's prepare step found: either a refusal (the transaction is rolled back, nothing is deleted), or the ids of the user's
/// items the participant needs after the commit (to cancel in-memory work for them). Ids are never logged; only their count is.
/// </summary>
public sealed class AccountErasurePreparation
{
    private AccountErasurePreparation(AccountErasureRefusal refusal, IReadOnlyList<Guid> ids) { Refusal = refusal; Ids = ids; }

    public AccountErasureRefusal Refusal { get; }
    public IReadOnlyList<Guid> Ids { get; }

    public static AccountErasurePreparation Proceed(IReadOnlyList<Guid> ids) => new(AccountErasureRefusal.None, ids);

    public static AccountErasurePreparation Refuse(AccountErasureRefusal refusal) =>
        refusal == AccountErasureRefusal.None ? throw new ArgumentOutOfRangeException(nameof(refusal)) : new(refusal, []);
}

/// <summary>
/// A module's part of "Delete everything" (account.v1 section 3, ADR-021 as amended by LD-2026-11-29). Identity owns the one transaction
/// (READ COMMITTED, the user row locked <c>FOR UPDATE</c> first) and calls, per attempt: every participant's <see cref="PrepareAsync"/> in
/// <see cref="Order"/>, then <c>DELETE FROM identity.users</c> (the cascade), then every <see cref="PurgeAsync"/> in <see cref="Order"/>, then
/// commit. After the commit it calls every <see cref="AfterCommitAsync"/> once.
/// <para>Rules: raw SQL on the given transaction only, every statement filtered on <c>user_id</c> (the EF query filters do not see raw SQL);
/// no second connection; prepare and purge may be called again on a retry, so both must be repeatable. The after-commit step only cancels
/// in-memory work: it writes NOTHING to the database (in particular no evidence row, unlike the course-purge path), and never throws.</para>
/// </summary>
public interface IAccountErasureParticipant
{
    /// <summary>Content-free label for the completion log line's counts (for example "lectures", "syllabi"). Lower-case ASCII.</summary>
    string Module { get; }

    /// <summary>Call order for prepare and purge (ascending). Lectures purges before Syllabus (contract section 3 step 4).</summary>
    int Order { get; }

    /// <summary>Inside the transaction, under the user row lock, before the user delete: re-check refusals and read the ids needed after commit.</summary>
    Task<AccountErasurePreparation> PrepareAsync(DbTransaction transaction, Guid userId, CancellationToken ct);

    /// <summary>Inside the transaction, after the user delete: remove the rows the cascade cannot reach (the content-free evidence).</summary>
    Task PurgeAsync(DbTransaction transaction, Guid userId, CancellationToken ct);

    /// <summary>After the commit, best effort: cancel in-memory work for <paramref name="preparedIds"/>. Writes nothing; must not throw.</summary>
    Task AfterCommitAsync(Guid userId, IReadOnlyList<Guid> preparedIds, CancellationToken ct);
}

/// <summary>
/// The caller's lecture in state Active or Paused, if any (account.v1 sections 2 and 3). Implemented by Lectures, read by Identity for
/// <c>GET /me/data-controls</c> and for the erasure route's first check. A plain read: the authoritative re-check is the Lectures participant's
/// prepare step, under the user row lock.
/// </summary>
public interface IAccountLiveLecture
{
    Task<Guid?> FindLiveAsync(Guid userId, CancellationToken ct);
}
