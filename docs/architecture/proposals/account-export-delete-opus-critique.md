# account.v1 freeze check (senior-engineer-opus)

**Date 2026-11-29, main 6e28b23 plus the uncommitted contract.** Read `docs/API_CONTRACTS_ACCOUNT.md` and
`account-export-delete-fable.md`, checked against code. No build or test was run. Only blocking issues below.

**Rulings:** I agree with every Lead ruling. Checked and true in code: check order Origin, rate, session (`src/api/src/Tether.Host/Program.cs:262,267-268`);
a new sign-in revokes the carried session and runs the observers (`Identity/Tether.Identity/Endpoints/IdentityEndpoints.cs:110-112`);
lectures are only ever inserted as Active and resumed from Paused (`Lectures/Tether.Lectures/Application/SessionService.cs:119,189`), so the
user-row lock plus a re-check closes the start race; every after-commit hook named is in memory only (`Transcript/.../Application/Observer.cs:23-44`,
`Ai/Tether.Ai/Summary/SummaryEngine.cs:105-109`); no append-only or SET NULL trigger sits on any cascaded table (only the five evidence tables).

## B1. Section 3 client rule can tell a student "nothing was deleted" after it was deleted (unsafe)

- **Problem.** The rule "no answer, then `GET /me`: 200 means nothing was deleted" holds only if the server's transaction has finished by
  the time of the probe. Nothing bounds it. No `lock_timeout` or `statement_timeout` is set anywhere (grep of `src/api/src`, `infra`: none),
  so the "lock timeout" retry trigger in step 5 cannot occur, and a lock wait runs to Npgsql's default 30 s command timeout, times 5 attempts.
  The browser goes through the Next rewrite proxy, which after 30 s of silence answers **500 "Internal Server Error"** (plain text, not
  ProblemDetails) and destroys the upstream request (`src/web/node_modules/next/dist/server/lib/router-utils/proxy-request.js:37,51,77-86`).
  The contract's rule covers only "no answer", not a 5xx, and a probe at that moment sees the user row (the delete has not committed) and gets 200.
  A 5xx can also come from a dropped connection during COMMIT, whose outcome is unknown.
- **Fix.** Server: `SET LOCAL lock_timeout = '2s'` on each attempt and one deadline of 20 s for all attempts together (well under the 30 s proxy
  limit), then `409 concurrency_conflict`; run the transaction on `RequestAborted` so a dropped request rolls back before COMMIT. Client: treat a
  network error, a timeout and any 5xx the same way, and probe `GET /me` only once 20 s have passed since sending. If the probe fails too, show
  the existing "could not confirm" line (`src/web/src/components/deleteFlow.ts:22-28`), never "nothing was deleted".

## B2. Section 6 "existing codes with their existing details" has no single answer for 413 and 415, and the host emits other codes

- **Problem.** `too_large` and `unsupported_type` exist only as module codes, each with different text: Docs "The request was too large."
  (`Docs/Tether.Docs/Application/DocsProblem.cs:26`), Syllabus "The request is over the size, page or character limit." and its own 415 text
  (`Syllabus/Tether.Syllabus/Application/SyllabusProblems.cs:36-39`). The host's own codes for the same statuses are `payload_too_large` and
  `unsupported_media_type` (`src/api/src/Tether.SharedKernel/Http/ApiProblem.cs:66-67`). They are what `[FromBody]` binding and Kestrel's
  64 KB body cap (`Program.cs:26`, mapped at `Program.cs:227-228`) produce, and the closed `account-problem` enum would reject them.
- **Fix.** Write the exact `detail` for `too_large`, `unsupported_type` and `reauth_required` into section 6. Require the routes to read the body
  with the counted reader (`JsonBody`, internal to Docs at `DocsSupport.cs:79-117`; move it to SharedKernel) so the framework codes never
  reach these routes. Its `TimedOut` result maps to `400 validation_failed`, as Docs does (`DocsEndpoints.cs:107`).

## B3. Evidence guard migration fails at start-up on a database with orphan evidence (must adopt Fable D2's cost line)

- **Problem.** Section 3 adds a plain `FOREIGN KEY ... DEFERRABLE INITIALLY DEFERRED`. Adding it checks every existing row. Migrations run at
  start-up (`Program.cs:284-291`), so any database holding evidence for a user that was removed by raw SQL refuses to start. The append-only
  triggers (`M006_LecturesIntegrity.cs:60-75`, `S002_SyllabusIntegrity.cs:65-73`) stop a plain cleanup, and seven tests delete users by raw
  SQL (grep `delete from identity.users` in `src/api/tests`: 7 hits).
- **Fix.** Add the five constraints `NOT VALID` (new rows and later user deletes are still checked, no data is touched). Then
  `VALIDATE CONSTRAINT` in a later migration, after a purge of orphans under the purge switch. Prove with a test: (i) a migration on a seeded
  orphan row succeeds; (ii) a user delete without the purge fails at commit with the constraint `NOT VALID` [A: confirm on Postgres 16].
  The seven tests run delete plus purge in one transaction.

## B4. "Nothing about the account is left" (section 3, Afterwards) has no test that can prove it (must adopt Fable 1.1 and slice 2b)

- **Problem.** The sweep only accepts needles matching `^[a-z0-9-]+$`
  (`src/api/tests/Tether.IntegrationTests/DeletionAndExportSweepTests.cs:634`), so it can never search for the email, the display name or
  `google:{sub}`. The contract then states a claim its own test cannot check.
- **Fix.** Make the acceptance check for erasure name an exact-match sweep for the email, display name and subject, using parameters and not
  the regex, through the endpoint, with `docs` added to the schema list and a Demo Doc in the fixture.

Nothing else blocking. Everything else I raised in my proposal is either adopted or overruled on grounds I accept.
