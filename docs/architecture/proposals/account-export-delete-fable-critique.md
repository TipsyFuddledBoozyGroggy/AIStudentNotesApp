# account.v1 frozen contract: blocking issues (senior-engineer-fable)

**Date 2026-11-29.** `docs/API_CONTRACTS_ACCOUNT.md` (uncommitted) checked against `main` at 6e28b23, after reading the Opus proposal.
Read-only: no build, test or scratch program was run. Six blocking issues. B1 is the only unsafe one; the others cannot be built or
tested as written. Paths: `Host/` = `src/api/src/Tether.Host/`, `Kernel/` = `src/api/src/Tether.SharedKernel/`,
`Id/` = `src/api/src/Modules/Identity/Tether.Identity/`, `Syl/` = `.../Syllabus/Tether.Syllabus/`, `Lec/` = `.../Lectures/Tether.Lectures/`.

## B1. Section 3, step 5 and the client rule "`200` means nothing was deleted": erasure has no time limit
**Problem.** The rule is true only once the server has finished. Nothing bounds the erasure: 5 attempts, each able to wait on a row
lock. A cut request plus an early probe gives `200` (the row is locked, not gone), the web says "nothing was deleted", then the server
commits.
**Evidence.** The web proxy drops an upstream silent for 30 s (`src/web/node_modules/next/dist/server/lib/router-utils/proxy-request.js:37`;
`src/web/next.config.mjs:50-53` sets nothing else). No `lock_timeout`, `statement_timeout` or command timeout exists in `src/api/src`
(grep: none), so a blocked statement waits Npgsql's default 30 s, the same figure. `GET /me` and the session check are plain reads that
do not wait for the lock (`Id/Endpoints/IdentityEndpoints.cs:74-80`, `Id/SessionPolicy.cs:29-35`).
**Fix.** Section 3: each attempt sets `SET LOCAL lock_timeout = '3s'`; all attempts end within 15 s, then `409 concurrency_conflict`.
Client rule: on no answer, or an answer that is neither `200` nor a ProblemDetails (a proxy 5xx), call `GET /me` no sooner than 20 s
after sending.

## B2. Section 3, "One transaction": the isolation level is missing, and it matters
**Problem.** Step 5 retries "serialization failure", which invites REPEATABLE READ. There the purge (step 4) uses the snapshot of
step 1 and misses an evidence row committed while step 1 waited for the lock; the deferred check then fails the commit with 23503,
which is not retried: a 500. Under READ COMMITTED the purge sees the row and the race cannot happen.
**Evidence.** The retry helper knows only 40P01 and 40001 (`Kernel/Persistence/PgErrors.cs:16`). The rest is reasoning from Postgres
snapshot rules, not a run; the slice's race test must prove it.
**Fix.** Add: "The transaction is READ COMMITTED. A foreign-key failure at commit is a bug (a table that was not purged): 500, logged,
never retried."

## B3. Section 1 steps 5 to 7 and section 6: `too_large` and `unsupported_type` have no single "existing detail", and the host does not emit them
**Problem.** Section 6 says "existing details" and section 7 freezes a closed enum, but:
- the host answers a framework 413 or 415 with `payload_too_large` and `unsupported_media_type` (`Kernel/Http/ApiProblem.cs:66-67`,
  `Host/Program.cs:228`); the Google start route in the same module does so today (`Id/Google/GoogleSignInEndpoints.cs:79`);
- `too_large` has two texts (`Syl/Application/SyllabusProblems.cs:39`, `src/api/src/Modules/Docs/Tether.Docs/Application/DocsProblem.cs:26`),
  `unsupported_type` has two (`SyllabusProblems.cs:36,38`), and both classes are internal to their modules.
A builder who binds the body the usual way emits codes outside the enum, and the contract test has no detail to pin.
**Fix.** Section 6 gives title and detail for both codes. For `too_large` take the Opus text, "The request or the export is larger than
the limit." (true for the 1 KB body and the 100 MB export); for 415 the neutral text of `docs/API_CONTRACTS_P2.md:230`. Section 1 adds:
both POST routes check `Content-Length` and parse the body themselves, so the two host codes never appear on them.

## B4. Section 2: "Any other method ... is `405 method_not_allowed`" is wrong for two kinds of caller
**Problem and evidence.** An anonymous caller gets `401`, because the framework's 405 endpoint falls under the fallback policy
(`Id/IdentityModule.cs:119`; the same trap is recorded in `docs/API_CONTRACTS_AUTH.md:26`). `PUT`, `PATCH` or `DELETE` with a missing
or foreign `Origin` gets `403 csrf_failed` first (`Host/HostServices.cs:22-33`, `Host/Program.cs:262`). A test written from the sentence fails.
**Fix.** "For a signed-in caller with an allowed Origin, any other method is `405`; anonymous is `401`." The probe that expects `404`
for `GET /me/export` (`src/api/tests/Tether.IntegrationTests/DeletionAndExportSweepTests.cs:515`) changes in the same slice.

## B5. Section 4: "Excluded" contradicts "Layout" on session ids
**Problem.** "The ZIP never contains a session id" (contract line 130) against `data/lectures/<sessionId>.json` (line 120). A lecture
id is a session id here (`lectures.lecture_sessions`, `/lectures/{sessionId}`), so the "never contains" test cannot be written.
**Evidence.** The id that must stay out is the login session: `identity.sessions.id` and its copy `lectures.audio_tickets.auth_session_id`
(`Lec/Persistence/LecturesDbContext.cs:132`).
**Fix.** Replace "a session id" with "a login-session id (`identity.sessions.id`, `auth_session_id`)".

## B6. Section 3, "Evidence guard": rows whose user is already gone (Opus 3.1 point 1, not adopted)
**Problem.** A plain `ADD CONSTRAINT` validates existing rows and fails on any orphan. Migrations run at start-up
(`Host/Program.cs:284-294`), so the API would not start. The one precedent chose to fail
(`Lec/Persistence/Migrations/20261028000000_M006_LecturesIntegrity.cs:11`).
**Evidence.** No product code deletes a user (grep of `src/api/src`: no `Users.Remove`, no `delete from identity.users`), so the hosted
database should hold no orphans. I could not check it. Any local database that ever had a raw delete holds them.
**Fix.** State one behaviour. Mine: the migration deletes orphan rows under the purge switch, then adds a validated constraint. Opus's
`NOT VALID` also starts cleanly but keeps rows about removed users for good. Either way, a test migrates a database seeded with orphans.

## Checked and not blocking
- Check order Origin, rate, session matches the pipeline (`Host/Program.cs:262-268`; limiter keyed on the user, 137-158; `Retry-After`, 162).
- `GET /me` returns the id the same-user check needs (`IdentityEndpoints.cs:20`); `created_at` is written once per sign-in (`SessionPolicy.cs:19-23`).
- Every writer of the five evidence tables stamps a real signed-in user id, so the new key rejects no current write
  (`Lec/Application/AudioTicketService.cs:26-28,65`, `SessionPortsService.cs:83-89`, `Lec/Persistence/LecturesDbContext.cs:22`).
- After-commit observers touch memory only (`src/api/src/Modules/Transcript/Tether.Transcript/Application/Observer.cs:11,36-43`);
  the syllabus workers survive a failed write (`Syl/Application/Jobs.cs:92-96,381`).
- `/lectures/{sessionId}` exists, so `liveLecture` needs no `courseId`; the `erasure-ledger` key fits `Kernel/Security/RootSecret.cs:16-40`.
- No other unadopted Opus point needs adopting.

**Not verified:** nothing was run. B2 and the deferred key under a race are reasoning until the race tests exist. How the proxy shows a
mid-stream abort to the browser is still unmeasured (QA slice).
