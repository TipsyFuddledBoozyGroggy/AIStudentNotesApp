# Account erasure (account.v1, erasure half): independent security review

**Date:** 2026-11-29. **Reviewer:** senior-engineer-fable (did not build this). **Builder:** senior-engineer-opus.
**Scope:** the uncommitted working tree on `main` at `90544c5` under `src/api/`, `src/shared/contracts/account.v1/` and
`docs/data/lock-order-audit.md`. Not reviewed: `src/web/` (another reviewer), `docs/PROGRESS.md`, the export slice (not built).
**Rules checked against:** `docs/API_CONTRACTS_ACCOUNT.md` (FROZEN) sections 1, 2, 3, 5, 6, 8; `docs/DECISIONS.md` LD-2026-11-29, PO-20aw,
PO-20cl; ADR-021 where the contract is silent. Mock providers only. Nothing here clears a release gate.

## 1. Verdict

**SHIP AFTER FIXES.** No CRITICAL or HIGH finding, so committing and pushing is not blocked. One MEDIUM (AER-01, missing tests on the
cancel and commit-unknown branches of a transaction that destroys data) must be closed before any deployment. Eleven LOW.

I found no way to get a half-done delete, no path that leaves a row for an erased user, no log line with an identifying value, and no
cross-user effect. The design points I pushed for in the proposals (one transaction, user row locked first, deferred keys, live-lecture
check before the re-sign-in check) are built as agreed.

## 2. What was run

| Run | Result |
|---|---|
| Full .NET suite, SDK container, compose Postgres, dev API container stopped, nothing else running (`dotnet test Tether.slnx`, as `docs/DEVELOPMENT.md`) | **3092 passed, 0 failed, 0 skipped.** Docs 74, Ai 333, DocReader 133, Contract 1027, Architecture 38, Syllabus 593, Integration 894 (2 m 16 s) |
| `AccountErasure*`, `EvidenceGuardMigration*`, `DeletionAndExportSweep*` repeated 5 times | 29 of 29 passed each time. Timings were steady: lock test 10 s, deadlock test 1 s, lecture-start race 36 to 45 ms, two tabs 31 to 52 ms |
| Reviewer's scratch probes against the real host (a throwaway xunit project outside the repo that references the integration test project; no repo file changed) | 7 cases, all behaved correctly. Results in section 6 |
| Catalog query on the local dev database (read-only) | 34 tables have a `user_id` column: 29 reach `identity.users` by cascade, the other 5 are the evidence tables this change guards. 0 orphan evidence rows in about 6,000 |

Not run: Playwright, anything against Azure, the web suites. Not reproduced: a deadlock against the AI reservation path (the builder's
open note stands), and a PostgreSQL backend killed in the instant between the commit record and its answer (AER-02 is reasoned).

## 3. Findings

Severity per `docs/security/severity-policy.md`.

| ID | Severity | Where | Problem | Fix |
|---|---|---|---|---|
| AER-01 | MEDIUM | `tests/Tether.IntegrationTests/AccountErasureTests.cs:488-508`; code under test `Identity/Account/ErasureService.cs:59-61, 87-109, 152-159, 167-184` | The test named "a lock held past the deadline" never reaches the deadline. One lock wait is 2 s and there are 5 attempts, so it ends at about 10 s through the retry count. No repo test runs (a) the 15 s deadline cancelling a statement, (b) `RequestAborted`, (c) a COMMIT that gets no answer and is read back. Contract section 8 lists the deadline race as a gate. My probes show all three work today (section 6), so this is missing regression cover on the one transaction that deletes an account, not a defect. Rated MEDIUM, not LOW, because the contract names it as a gate | Add three tests (the probe code can be ported as is). Deadline: one holder keeps a course row `FOR UPDATE`; a second holder takes the user row `FOR KEY SHARE` for 1.6 s in a loop, so each attempt lasts about 3.6 s and the fifth is cut at 15 s; assert 409, 14 to 17.5 s, the "15-second deadline" log line, nothing deleted, retry gives 200. Abort: cancel the client request while the erasure waits on the lock; assert the transaction is gone within a second, nothing deleted. Commit unknown: a test-only participant that makes `CommitAsync` fail without a server answer, in both variants (really committed, not committed). Rename the existing test to say "retry budget" |
| AER-02 | LOW | `SharedKernel/Persistence/PgErrors.cs:27-32`; `ErasureService.cs:152-159` | `IsServerError` treats any SQLSTATE answered to COMMIT as "certainly not committed". That is true for an ERROR, not for a FATAL that ends the connection (57P01 and similar). Probe P5: a backend terminated before COMMIT gives an unhandled `PostgresException` and `500 internal_error`, skipping the read-back. Nothing was deleted and the 500 is truthful. In the narrow case where the termination lands after the commit record, the account is deleted, the answer is 500, and the after-commit steps and the `account.erasure.completed` line (the only re-erasure record) are skipped. The student still learns the truth from `GET /me` (401) | Count only a non-fatal `PostgresException` as definitive. Send FATAL and PANIC (and classes 08, 57P0x, XX) to the read-back that already exists: row still there gives 409, row gone runs the after-commit steps and gives 200 |
| AER-03 | LOW | `ErasureService.cs:152-159, 92` | When the request is aborted or the deadline passes just before COMMIT, `CommitAsync` is called with a cancelled token, throws without sending, and the service logs `account.erasure.unknown` at **Error** although nothing was sent (probe P3, first case). The answer (409, nothing deleted) is right; the log is a false alarm | `ct.ThrowIfCancellationRequested()` immediately before `CommitAsync`, so this case takes the ordinary "aborted request" warning path |
| AER-04 | LOW | Section 4 below; `Lectures/Application/SessionService.cs:259-276`, `SessionPortsService.cs:79-93`, `Syllabus/Application/SyllabusEndpoints.cs:311-312`, `ItemService.cs:301-305` and `:211, :290, :316, :491` | A request of the same user that races the erasure can now answer `500 internal_error`: four single-statement audit writers fail their new key, and the syllabus writers that hold a syllabus row can lose a deadlock at COMMIT. No row is left, nothing reaches a provider, and the log is exception type plus trace id only. It affects only the person deleting their own account in another tab | Optional. Catch the key failure in those paths and answer 404 like a missing parent. Add `PgErrors.IsForeignKeyViolation(ex)` on `Exception`, not on `DbUpdateException`: when `SaveChanges` holds more than one statement EF opens a transaction and a deferred-key failure is raised by its COMMIT as a bare `PostgresException` (EF Core's design; not reproduced here) |
| AER-05 | LOW | `Lectures/Application/AudioTicketService.cs:67-76` | The new catch is correct today: the audit insert is the only pending change, so EF sends one statement and the failure arrives as `DbUpdateException` (the 4401 assertion in `Hub_connections_...` runs through it). It breaks silently if a second change is ever added to that `SaveChanges` (see AER-04) | Widen to `catch (Exception ex) when (PgErrors.IsForeignKeyViolation(ex))`, or add a one-line comment saying why the narrow type is enough |
| AER-06 | LOW | `Identity/Account/AccountEndpoints.cs:59` | `POST /me/export` answers `501 not_implemented`, a code outside the closed set of section 6, after spending the export bucket. Fine between slices. Deployed together with a "Your data" page it gives a delete button next to a download that always fails | Do not deploy before the export slice (LD-2026-11-29 (13) already says "all before anyone else is invited"), or have the web hide the download until it exists |
| AER-07 | LOW | `docs/API_CONTRACTS_ACCOUNT.md` sections 3 and 6 against `SharedKernel/Security/RootSecret.cs:28-29`, `Identity/Account/AccountArea.cs:66-70`, `AccountEndpoints.cs:92-94` | Three deviations from the frozen text are not recorded in it: the key label is `erasure-ledger.v1`; the HMAC input is the id as lower-case hyphenated text in UTF-8 and the output is lower-case hex; an unknown commit outcome answers the host's `500 internal_error`. All three are the right choices (section 5). Also, no tool or runbook yet uses `subjectHmac` after a restore, and it can only be recomputed with the same `Security:RootSecret` | Add a dated correction to the contract (as was done for the web lines). Write the restore step into the backup runbook when the operator script of PO-20cl (4) is built |
| AER-08 | LOW | `Lectures/Persistence/Migrations/20261129120000_M011_EvidenceUserGuard.cs:32` | `ix_consent_records_user_id` duplicates `ix_consent_records_user_course (user_id, course_id)` from M005, which already serves the commit-time check. One more index to maintain on every lecture start, and the EF model does not know it | Remove the `CREATE INDEX` and its `DROP` from M011 now, while the migration has been applied only to throwaway test databases (the local dev database does not have it yet; I checked) |
| AER-09 | LOW | `M011_EvidenceUserGuard.cs:24-42`, `Syllabus/Persistence/Migrations/20261129120000_S004_EvidenceUserGuard.cs:21-33` | The migrations set no `lock_timeout`. `ADD FOREIGN KEY` takes SHARE ROW EXCLUSIVE on `identity.users` and the evidence table and scans the table. At today's size that is milliseconds. During a rolling start it can wait behind, or lose a deadlock to, the old revision's writers; start-up then fails, everything rolls back and the old revision keeps serving. The orphan delete cannot be undone by Down (the migration says so) | Acceptable now. Before the tables grow: `SET LOCAL lock_timeout`, and add the constraint `NOT VALID` then `VALIDATE`. Check that a backup exists before the first deployment that runs these |
| AER-10 | LOW | `Transcript/Relay/RelayConnection.cs:144-158, 162-171` (reached from `ErasureService.cs:189-194`) | "After commit writes nothing" holds by a foreign key, not by construction: closing an audio relay tries to save its position to `transcript.audio_progress`. For an erased account the lecture row is gone, the write is refused and logged by type only. A relay can only be registered for an Active lecture, which erasure refuses, so this is nearly unreachable | None needed. Note it in the after-commit rule so nobody later gives that table a looser key |
| AER-11 | LOW | `tests/Tether.IntegrationTests/PersistenceTests.cs:203-249` | Nothing fails when a future table gets a bare `user_id` with no key path to `identity.users` (how the five evidence tables started). The sweep finds such a table only if a fixture fills it | Add a schema test: every table with a `user_id` column has a foreign key that includes it, to `identity.users` or to a table that has one |
| AER-12 | LOW | `AccountErasureTests.cs:390, 394-401, 461-467` | Smaller test weaknesses. The app-path check accepts any exception (`ThrowsAnyAsync<Exception>`). The direct-insert loop covers 4 of the 5 tables (the `consent_events` key is checked only by its catalog properties). Only one order of the lecture-start race is tested (the other order passes in probe P4: 404, no rows). The deadlock test fails hard if the holder, not the erasure, is the victim (a window of milliseconds; never seen in 6 runs) | Assert the 23503 state; insert a consent record and event for a missing user in one transaction and expect the commit to fail; add probe P4; let `closeTheCycle` accept a 40P01 |

## 4. Late evidence writers, path by path

What each writer into the five evidence tables does for an account that has been erased, and in the race window around the commit.
"Type only" means the host's handler line `Unhandled exception of type {ExceptionType} for trace {TraceId}` or the path's own type-only
warning. PostgreSQL's own log is `terse` in every compose file and in `infra/main.bicep:362`, so the key failure's DETAIL (which holds the
id) is not logged there either.

| Writer | Tables | After the erasure | In the race window | Row left | Log |
|---|---|---|---|---|---|
| `SessionService.CreateAsync` (lecture start), `SessionService.cs:80-150` | consent_records, consent_events, audit_events | 401 (no session); with a still-valid principal, 404 at the course check | The lecture row's own key to the user waits behind the erasure's lock, then fails: 404 "Course not found." (probe P4). If the start got the user row first, the erasure waits and answers 409 (repo test) | No | None |
| `SessionService.TransitionAsync` (pause, resume, stop, and the lifecycle job), `:179-230` | consent_events, audit_events | 404 | Needs an Active or Paused lecture, which the erasure refuses under the lock; a transition in flight cannot commit while the erasure holds the user row, so the erasure sees the lecture live and answers 409 | No | None |
| `SessionService.DeleteAsync`, `:333-370` | consent_events, audit_events | 404 | Row gone: concurrency exception, then 404. Deadlock with the cascade: its own catch retries, then 404 | No | None |
| `SessionService.IssueTicketAsync`, `:376-422` | audit_events | 404 | Needs an Active lecture; otherwise 404 through its existing key catch | No | None |
| `SessionService.EndSessionsForCourseAsync` (course purge, before its commit), `:259-276` | audit_events | No lectures, so nothing is written | **500 `internal_error`** on the course delete (key failure, not caught) | No | Type only |
| `SessionService.AuditSessionsCreatedInPurgeGapAsync` (course purge, after its commit), `:302-322` | audit_events | Nothing to write | Swallowed by `NotifyPurgedAsync` | No | "Purge gap audit failed: {ExceptionType}" |
| `AudioTicketService.ConsumeAsync` (rejected ticket), `AudioTicketService.cs:55-78` | audit_events | Swallowed by the new catch; the socket closes 4401 (repo test) | Same | No | None |
| `SessionAuditLog.RecordNotesRequestedAsync` (Make notes press), `SessionPortsService.cs:79-93` | audit_events | 404 before the audit (lecture gone or tombstoned) | **500**: "a failed audit write means no press" (`NotesService.cs:166-170`); nothing queued, nothing sent | No | Type only |
| `SyllabusService` create, `SyllabusService.cs:183-262` | creation_counters, decision_audit | 404 at the course check | The syllabus row's key to the course fails first: 404 through the SB-05 catch | No | None |
| `SyllabusService.DeleteCoreAsync` (also retention and debris), `:335-361` | decision_audit | Not found | Deadlock at commit: its retry loop, then not found | No | None |
| `ItemService` item create, `SyncService` sync | decision_audit | 404 | Deadlock at commit: `RetryOnDeadlockAsync`, then 404 | No | None |
| `ItemService` decide, batch decide, item delete; `SyncService` sync-remove, `ItemService.cs:211, 290, 491`, `SyncService.cs:316` | decision_audit | 404 | Deadlock at commit, if this side is the victim: **500** (the known F-3 residual shape) | No | Type only |
| `ItemService` batch `batch_approved`, `:301-305`; syllabus export `exported`, `SyllabusEndpoints.cs:311-312` | decision_audit | 404 | **500** (key failure, not caught). The export body is not sent | No | Type only |
| `SyllabusCourseLifecycleHandler.OnPurgedAsync`, `CourseLifecycleHandler.cs:46-78` | decision_audit | Nothing to write | Swallowed | No | "Syllabus course purge follow-up failed with {ExceptionType}" |
| `SyllabusMaintenance` retention (`Jobs.cs:310, 332`) | deletes only | No effect | May wait for, or deadlock with, the purge; the job's loop retries on its next tick, the erasure retries | No | Type only |

No path logs content, an id, an email or a title. Every 500 goes to the erased person's own other tab.

## 5. The builder's reported deviations and risks

| Item | Judgement |
|---|---|
| HMAC label `erasure-ledger.v1` | **Accept.** It follows the `.v1` convention of every other label in `DerivedKeys.Labels`. Record it in the contract (AER-07) |
| Export answers `501 not_implemented` | **Accept as a placeholder only** (AER-06). The test asserts the status alone, which is honest |
| COMMIT without an answer: read the user row back; if still unknown, 500 | **Accept; this is the correct design.** A 409 would claim "nothing deleted" and a 200 would claim "deleted". `FOR KEY SHARE` in the read-back waits for a commit still running, so "row there" and "row gone" are both final. Probes P3 confirm both outcomes. Two refinements: AER-02, AER-03 |
| Rejected-ticket audit is best effort | **Accept.** `audit_events` has no other foreign key, so the catch can only mean "the user is gone"; writing the row would break "nothing about the account is left". Shape note: AER-05 |
| Data controls truncates "now" to microseconds | **Accept.** It matches the column's precision; the effect is under a microsecond and it is what makes "exactly 600 s" testable |
| The lecture-start test relies on KEY SHARE not queuing behind a waiting FOR UPDATE | **Sound.** That is documented PostgreSQL row-lock behaviour since 9.3 (a key-share request does not take the tuple queue lock); 5 of 5 runs passed in 36 to 45 ms on 16.15. If the start is slow, the erasure's 2 s lock timeout just retries. The other order is untested in the repo (AER-12, probe P4) |
| The deadlock test relies on the erasure being the victim | **Sound, with a tiny hole.** The erasure started waiting first, so its 1 s deadlock check fires first; if the holder's request arrives later than that, the erasure's 2 s lock timeout still makes it the loser. `deadlock_timeout` is the default 1 s here. Only if both begin waiting within the same instant can the holder be chosen, and then the test throws (AER-12) |
| Late evidence writers not reviewed path by path | **Done, section 4.** Safe everywhere; four paths plus four deadlock victims answer 500 in a race (AER-04) |
| Seven existing tests changed | **None weakened.** `DeletionAndExportSweepTests`: stronger (through the endpoint, Demo Doc fixture, exact email, display name and subject, the other user's rows compared by digest, not by count). `LectureB15Tests` and `SyllabusBatchAndRetentionTests`: the old "evidence stays until the purge" step is now "the delete is refused and changes nothing", then the one-transaction helper; the syllabus test also gained a counters assertion. `PersistenceTests`: the foreign-key allow-list grew by the five keys with delete action `a` (no cascade), and one raw delete uses the helper. `RealtimeTranscriptRestTests`, `SecurityHardeningTests`, `DocsExportPersistenceTests`: the raw delete became the helper, assertions unchanged. `ApiFactory.EraseUserBySqlAsync` runs the delete and both purges in one transaction, as the contract requires of tests |

## 6. Reviewer probes (scratch, not in the repo)

Run against the real host with the integration test fixtures and one extra test-only erasure participant.

| Probe | Result |
|---|---|
| P1 request aborted while waiting for the user lock | The transaction was gone 18 ms after the abort; nothing deleted; warning "the aborted request ended the transaction after 1 attempt(s)"; a retry answered 200 |
| P2 the deadline itself (two holders, about 3.6 s per attempt) | 409 `concurrency_conflict` after 15.01 s; "the 15-second deadline ended the transaction after 5 attempt(s)"; nothing deleted; a retry answered 200 |
| P3a token cancelled just before COMMIT | Read-back found the row; nothing deleted; no completed line; **Error** line `account.erasure.unknown ... still exists` (AER-03) |
| P3b COMMIT applied on the wire, driver not told | Read-back found no row; after-commit steps ran; exactly one `account.erasure.completed` line with counts and `subjectHmac` |
| P4 lecture start queued behind the erasure | Erasure 200, start 404 "Course not found.", zero rows in the five evidence tables, lectures and courses |
| P5 backend terminated before COMMIT | 500 `internal_error`, unhandled `Npgsql.PostgresException`, user and all rows intact, `GET /me` 200 (AER-02) |
| P5b as P5 after a wire-level commit | Not valid: my test participant itself threw. No conclusion drawn from it |

Scratch files: `C:\Users\jamie\AppData\Local\Temp\claude\a346ee69a958e979\98cce56a-9ba4-4bc0-8ac4-4cedb24b2c5d\scratchpad\probe\ProbeTests.cs`
and `C:\Users\jamie\AppData\Local\Temp\claude\a346ee69a958e979\98cce56a-9ba4-4bc0-8ac4-4cedb24b2c5d\scratchpad\probe\ErasureProbe.csproj`
(a temporary folder; copy them if AER-01 is to reuse them).

## 7. Other checks asked for

- **Isolation, lock timeout, retries.** `READ COMMITTED` is set explicitly (`ErasureService.cs:124`); `SET LOCAL lock_timeout = '2s'` is the first statement of every attempt (`:125`); 5 attempts, 50 to 250 ms jitter, retry on 40P01, 40001 and 55P03 only (`:76-84, :120`); every failed attempt is rolled back by `await using`. A key failure is not retried (`:98-103`).
- **Cookie.** `SignOutAsync` on 200 for both "deleted" and "already gone" (`AccountEndpoints.cs:85-87`); the handler does not re-issue a sliding cookie after a sign-out; `OnValidatePrincipal` checks the session row on every request, so every other cookie of the account is 401 at once (tested).
- **409 before 403.** `AccountEndpoints.cs:74-80`, tested with a stale sign-in and a Paused lecture.
- **Deferred keys under races.** The user row `FOR UPDATE` is the serialisation point. A writer's deferred check takes `KEY SHARE` on the user row at its commit: if it gets there first the erasure waits and its purge (a new snapshot per statement) deletes the writer's row; if the erasure is first the writer waits and fails with 23503 at its commit. An uncommitted evidence row is invisible to the purge and to the erasure's commit check, and then fails at its own commit. No new login session, course, lecture, usage row or syllabus can commit while the erasure holds the lock, so the id lists read in the prepare step are complete. No lock of one user's erasure touches another user's rows.
- **Migration at start-up.** It cannot fail on data: orphans are deleted in the same transaction before the constraint is validated (tested on a seeded database, both directions). It can fail on a lock wait or deadlock against the old revision, cleanly (AER-09). Down drops the five keys and the index, and the full rollback test passes.
- **After commit.** The revocation observers, `SessionCutoff`, `SummaryScheduler`, `JobCancellation` and `ExportAbortRegistry` are in-memory only; the one database call is AER-10. Each step is wrapped and logs type only.
- **Log line.** Counts, duration, attempts and `subjectHmac` only. There are no logging scopes in the host, so nothing ambient is attached. The repo's log canary runs at Trace and searches for the id, email, local part, display name, subject, course and lecture ids and a title canary.
- **Rate buckets.** `Program.cs:144-159`: a route with a separate bucket uses `sx:{bucket}:{user}` in place of the general `u:` bucket and is excluded from the write bucket `w:`; consent reversal is `rev:`. Erasure and export can neither spend nor be starved by the write or consent-reversal budgets. Defaults 3 and 2 per minute, positive-only, included in the N-05 warning list.
- **Module boundaries.** 38 of 38 architecture tests pass. Identity sees only the SharedKernel ports; Lectures and Syllabus implement them with internal classes; each participant's SQL touches only its own schema and filters on `user_id`.
- **`JsonBody`.** Identical to the Docs version apart from `public` (compared by diff).

Observations, not findings: the commit and the `account.erasure.completed` line are not atomic (a process crash between them loses the line; LD-2026-11-29 (10) chose a log line knowingly). The dev Postgres holds 30 old `cc_test_*` databases from 2026-10-31 and 2026-11-27, none from these runs. `docs/DEVELOPMENT.md` still says the integration tests share the dev database; they use throwaway databases.

## 8. Rule by rule: contract section 3

| Rule | Status | Evidence |
|---|---|---|
| Route checks in order (a) live lecture 409, (b) stale sign-in 403; nothing written on failure | MET | `AccountEndpoints.cs:74-80`; `Erasure_is_refused_with_409_while_a_lecture_is_Active_and_while_it_is_Paused_even_when_the_sign_in_is_stale`, `Erasure_needs_a_sign_in_within_600_seconds_...` |
| One transaction, in the request, at READ COMMITTED | MET | `ErasureService.cs:122-161` |
| `SET LOCAL lock_timeout = '2s'` on each attempt | MET | `ErasureService.cs:125`; lock test (10 s for 5 attempts) |
| One 15 s deadline for all attempts, commit included | MET in code; repo test missing | `ErasureService.cs:59-61, 154`; probe P2 (15.01 s); AER-01 |
| The transaction ends when the request is aborted | MET in code; repo test missing | `ErasureService.cs:59, 104-109`; probe P1 (18 ms); AER-01 |
| Step 1: user row `FOR UPDATE`; no row answers 200 and expires the cookie | MET | `ErasureService.cs:127-131`; `AccountEndpoints.cs:85-87`; `Two_tabs_erasing_at_once_...` |
| Step 2: Lectures re-checks (a) under the lock and rolls back with 409; lecture, syllabus and login-session ids are read | MET | `Lectures/Application/AccountErasure.cs:26-36`; `Syllabus/Application/AccountErasure.cs:18-25`; `ErasureService.cs:133-147`; `A_lecture_start_that_commits_while_the_erasure_waits_...` |
| Step 3: `DELETE FROM identity.users`; the cascade removes everything listed | MET | `ErasureService.cs:149`; sweep test; empty-database test; catalog query (29 cascade paths) |
| Step 4: `lectures.purge_evidence`, then `syllabus.purge_evidence` | MET | participant `Order` 10 and 20; `ErasureService.cs:150` |
| Step 5: retry on deadlock, serialization failure, lock timeout; at most 4 retries with jitter inside the deadline; then 409, nothing deleted, session still valid | MET | `ErasureService.cs:68-85`; deadlock test (200 with `Attempts=2..5`), lock test |
| A key failure at commit: content-free error log, 409, not retried | MET | `ErasureService.cs:98-103`; `A_table_that_neither_cascades_nor_is_purged_...` |
| Evidence guard: five keys, `DEFERRABLE INITIALLY DEFERRED`, no cascade | MET | M011, S004; `EvidenceGuardMigrationTests`; `PersistenceTests` allow-list |
| Evidence survives a lecture or course delete (PO-20aw) | MET | unchanged session and course sweep tests pass |
| An evidence row for an erased user fails at its commit | MET | `An_evidence_write_that_commits_after_the_erasure_...`; section 4 |
| A user delete that skips the purge fails at commit | MET | `A_user_delete_without_the_purges_fails_at_commit_and_leaves_every_row` (also with one purge only) |
| Migration deletes orphan evidence under the purge switch, then adds the constraint validated; tested on a seeded database | MET | M011 `:26-40`, S004 `:23-32`; `EvidenceGuardMigrationTests` |
| Tests that delete a user by raw SQL use one transaction with both purges | MET | `ApiFactory.EraseUserBySqlAsync` |
| After commit: best effort, never throws, writes nothing | MET (see AER-10) | `ErasureService.cs:187-207`; participants' `AfterCommitAsync` |
| Revocation observers for every login-session id; hub and audio connections close with 4401 | MET | `Hub_connections_on_two_login_sessions_close_by_push_...` |
| AI scope cut-offs for lectures and syllabi; syllabus job cancellation | MET by reading; no erasure-specific test | `SessionCutoff.OnDeletedAsync`, `JobCancellation.Cancel` |
| Abort of an export in flight | PLACEHOLDER | `ExportAbortRegistry`; nothing registers until the export slice |
| One content-free line `account.erasure.completed` with counts, duration, `subjectHmac` | MET | `ErasureService.cs:203-206`; log canary test |
| `subjectHmac` = HMAC-SHA256 under the derived key `erasure-ledger`, never the id | MET, label differs | `erasure-ledger.v1`; AER-07 |
| Afterwards: rows only in `ai.global_spend`, `identity.oauth_states`, `identity.data_protection_keys` | MET | `After_erasing_the_only_account_every_table_is_empty_except_...` |
| A later sign-in with the same Google account creates a new empty account with a new id | MET | `A_stale_Google_sign_in_gets_reauth_required_...`, dev-login twin |
| Nothing in Google is touched; no outbound request | MET | outbound recorder in the canary test; token and JWKS call counts in the Google test |
| "Not removed" list; client rules | NOT IN SCOPE | web review |

## 9. Rule by rule: contract section 8

| Gate | Status | Evidence |
|---|---|---|
| Erasure sweep through the endpoint, not raw SQL | MET | `Erasing_an_account_through_the_endpoint_leaves_nothing_about_the_user_in_any_table_and_leaves_the_other_user_identical` |
| Discovers every table in every schema, with `docs`, on a fixture with a Demo Doc | MET | `DataSweep.TablesAsync`; `The_sweep_covers_every_schema_and_table_...` now requires `docs`; `DemoDocAsync` |
| Finds nothing by id and canaries, and by an exact parameterised match on email, display name and subject | MET | `DataSweep.ExactHitsAsync`, with a negative control before the erasure |
| Rows may remain only in the three named tables, none mentioning the user | MET | empty-database test |
| The other user's rows are identical before and after | MET | `DataSweep.DigestAsync` (count and md5 of the rows) |
| A lecture start during erasure ends in 409 with nothing deleted | MET for the order that can end in 409 | repo test; the other order (erasure wins, start 404) only in probe P4 (AER-12) |
| A late evidence write after commit fails and leaves no row | MET | repo test; section 4 |
| A user delete without the purge fails at commit | MET | repo test |
| A forced deadlock retries and ends in 200 or 409, never half done | MET | repo test, 6 of 6 runs |
| A lock held past the deadline ends in 409 within 15 seconds | **PARTLY**: 409 in 10 s through the retry count; the deadline branch has no repo test | AER-01; probe P2 |
| Migration succeeds on a database with orphan evidence rows and removes them | MET | `EvidenceGuardMigrationTests` |
| Export classification; ZIP streaming with synchronous IO refused | NOT BUILT | export slice |

Sections 1, 2, 5 and 6 are met for the two built routes (check order, strict body, 405 and 401 rules, standard headers, bucket separation,
fixed problem texts validated against the `account-problem` schema), with the two recorded exceptions: the `501` placeholder and the
host's `500` (AER-06, AER-07).

**Done:** review of every file in scope; full suite and repeats run; five probe groups run; this report.
**Not done / unverified:** web; export; Azure; AI reservation deadlock; a backend killed between commit record and answer; AER-04's claim about EF raising a commit-time key failure unwrapped (from EF Core's design, not run).
**Risks:** AER-01 before deployment; AER-06 if the web page ships before the export.
**Files touched:** `docs/security/account-erasure-review.md` only. No product code, test, commit, push or external system.
