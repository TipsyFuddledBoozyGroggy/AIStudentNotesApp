# ADR-021 check and freeze proposal (senior-engineer-opus)

**Status: PROPOSAL, 2026-11-29.** Written independently of the other senior's file. Checked against `main` at 958bde8 and 6e28b23 (PO-20cl
recorded). Legend: **[V]** read in code at path:line (or run, where stated); **[A]** assumption the builder must confirm. Paths are
shortened: `Id/` = `src/api/src/Modules/Identity/Tether.Identity/`, `Lec/` = `src/api/src/Modules/Lectures/Tether.Lectures/`, `Syl/` =
`src/api/src/Modules/Syllabus/Tether.Syllabus/`, `Ai/` = `src/api/src/Modules/Ai/Tether.Ai/`, `Sweep` =
`src/api/tests/Tether.IntegrationTests/DeletionAndExportSweepTests.cs`, `web/` = `src/web/src/`.

## 1. Facts re-checked

### 1.1 ADR-021 section 1 rows

| ADR row | Now | Evidence |
|---|---|---|
| User row: `deleted_at` set by nothing; unique `email` and `external_subject` | **Changed.** `email` is no longer unique (M010 drops and recreates `IX_users_email` without `unique`); `external_subject` (`google:{sub}` / `dev:{email}`) is still unique. Nothing sets `deleted_at` yet. ADR 4.4's "email index no longer collides" is moot. | [V] `Id/Persistence/Migrations/20261127083314_M010_GoogleSignIn.cs:15-18,62-66`; `M001_Users.cs:42-47`; `Id/Domain/User.cs:184-192` |
| Sessions FK cascade; `SessionPolicy` rejects revoked, expired, soft-deleted | **True**, plus: outside Development a `dev:` user is never valid. | [V] `Id/SessionPolicy.cs:29-35`; `M003_Sessions.cs:28-34` |
| Logout revokes one session then calls `IAuthSessionRevocationObserver`; Transcript aborts hubs, closes sockets 4401 | **True, lines moved.** New: every sign-in also revokes the session the browser carried and runs the observers (N-03). | [V] `Id/Endpoints/IdentityEndpoints.cs:38-45,57-72,108-121`; `Transcript/.../Application/Observer.cs:36-43` |
| User cascade list | **True.** Docs: `demo_docs`, `doc_exports`, `doc_targets` cascade through the composite session FK; `docs.idempotency_keys` through `doc_exports`; `docs.audit_events` FK to users. | [V] `M004_CoursesUserFk.cs:23`; `M006_LecturesIntegrity.cs:28`; `A001_Ai.cs:150-152`; `D001_Docs.cs:38,72,89,102,119`; `S002_SyllabusIntegrity.cs:23-28` |
| Evidence purge functions, no production caller (NEW-01) | **True.** `lectures.purge_evidence` fails while sessions reference `consent_records`, so it must follow the user delete in the same transaction; both use `set_config(..., true)`, so they only work inside a transaction. The syllabus retention job uses the same switch but not the function. | [V] `M006:77-87`; `S002:75-82`; `Syl/Application/Jobs.cs:331-333`; findings register NEW-01 |
| Tables with no user FK by design | **True**, and two tables were added on 2026-11-27 (section 1.3). | [V] `Sweep:28-41`; `A001_Ai.cs:131-136` |
| Session delete | **True.** | [V] `Lec/Application/SessionService.cs:333-370` |
| Course delete must be the path user deletion uses (ADR-020b) | **True, but dangerous to reuse as is**: both course-purge handlers WRITE FK-less evidence after the commit (`session.delete` rows; `syllabus_deleted` rows). | [V] `SessionService.cs:268-276,302-320`; `Syl/Application/CourseLifecycleHandler.cs:61-66` |
| Syllabus retention job | **True** (180/365 days, 7-day debris, 400-day audit proposal). | [V] `Jobs.cs:252,318-333` |
| Exports today | **True.** Syllabus export with the Fetch Metadata rule; client-only notes Markdown. | [V] `Syl/Application/SyllabusEndpoints.cs:59-72`; `web/components/lecture/notesExport.ts` exists |
| Sweep test | **True**: raw `delete from identity.users` then the two purges as separate statements; the schema list omits `docs`; the fixture makes no Demo Doc; probe `GET /me/export` must be 404. | [V] `Sweep:521-547,553,99-105,515` |
| UX DRAFT strings | **True.** Note 3 lines in `delete-wording-draft.md` are now stale: line 100 says no backups exist (PITR exists); 6.3 says "network / 5xx: Nothing was deleted", false for a lost erasure answer. | [V] `docs/ux/delete-wording-draft.md:100,202-247,288-299` |
| Infra: 1 replica, PITR 7 days, logs 30 days | **True, line numbers stale.** Also `apiMinReplicas` may be 0 (scale to zero, default 1). | [V] `infra/main.bicep:163-165,267,312,510` |
| Missing list | **Still true**: no `/me/*` account route, no `/settings` route (app has `courses`, `demo-docs`, `dev`, `lectures`, `signin`), no Google token storage. | [V] grep of `src/api/src` for `me/export`, `me/erasure`: none; `web/app/` listing |

### 1.2 Every [A] in ADR-021, and the items the Lead named

| Item | Verdict | Evidence |
|---|---|---|
| Async ZIP to a non-seekable response in .NET 10 (3.3) | **Partly false.** .NET 10 has `ZipArchive.CreateAsync`, `ZipArchiveEntry.OpenAsync`, `ZipArchive.DisposeAsync`. But disposing an entry stream, even with `await DisposeAsync()`, writes **synchronously** (`WrappedStream` has no async dispose; `DeflateStream.PurgeBuffers` and the data descriptor go through `Stream.Close`). On a stream that forbids sync writes this throws `InvalidOperationException`. The archive's `DisposeAsync` (central directory) writes asynchronously. A small adapter that holds sync writes in memory and drains them with `WriteAsync` after each entry works: about 260 bytes held per entry, ZIP read back intact. | [V, run] scratch program on SDK 10.0.403 / runtime 10.0.14, outside the repo; ref docs `Microsoft.NETCore.App.Ref/10.0.14/.../System.IO.Compression.xml:647,707,763`. [A] Kestrel and TestServer default `AllowSynchronousIO=false` (no override in `src/api`: grep found none) |
| Expected export size 5-15 MB (3.4) | Unverified; no seed measures it. | [A] |
| AI can cancel queued or running jobs for a user (4.1) | **No per-user hook, but enough exists.** `SessionCutoff.OnDeletedAsync` tombstones a lecture scope for 10 min and cancels its leases (covers a queued notes press dequeued later); `IAiScopeCutoff.Cancel(kind, id)` cancels a syllabus scope; Syllabus `JobCancellation.Cancel(syllabusId)` stops extraction. Erasure can enumerate the user's session and syllabus ids and reuse these. No new AI code is needed. | [V] `Ai/Provider/SessionCutoff.cs:16-21,33-45,92-97`; `src/api/src/Tether.SharedKernel/AiScope.cs:31-34`; `Syl/Application/CourseLifecycleHandler.cs:41`; `SessionService.cs:445-452` (`NotifyDeletedAsync` is private) |
| Audio never stored (3.1) | **True** on the server: PCM held in memory until the provider has it, unsent audio discarded; no file writes in any module (only `RootSecret.cs` touches files); partials never persisted (`kind IN ('Final','Correction','Gap')`); only the replay STT provider exists. | [V] `Transcript/.../Relay/RelayConnection.cs:36,166`; `T001_Transcript.cs:62`; `Transcript/.../Stt/` listing |
| 9(1) safe same-origin return path | **Exists, web-only**: `sessionStorage` `{path, at}`, 10-minute age, structural checks. But the sign-in page navigates to the stored path whenever the browser is signed in, whatever the outcome, so a cancelled re-sign-in lands on the confirm step with the old session and the "cancelled" message is lost. | [V] `web/components/AuthProvider.tsx:79-147`; `web/components/SignInView.tsx:80-94,109-127` |
| 9(2) `account_closed` for `deleted_at`, else new user | **True**, including the two-tab race. Copy is "Your account is closed. Tether is finishing the delete." (ADR 4.4 quotes a different line). Dev login answers a soft-deleted user with a 400. | [V] `Id/Google/GoogleSignInEndpoints.cs:224-245`; `SignInView.tsx:35`; `IdentityEndpoints.cs:102` |
| 9(3) no Google tokens stored | **True**: access and ID tokens dropped after validation; only `openid email profile`; sweep forbids token-like columns. | [V] `GoogleSignInEndpoints.cs:43,212-214`; `API_CONTRACTS_AUTH.md` section 4; `Sweep:556-569` |
| 9(4) invite list | Held in config (`Auth:Invite:Emails`), not the database; erasure cannot and need not touch it (PO-20cl 2). | [V] `Id/Google/InviteList.cs:6-13` |
| 9(5) dev login in tests | **True**; tests also have a fake Google driver, so the re-sign-in path can be tested for real; the test clock is injectable. | [V] `IntegrationTests/Infrastructure/ApiFactory.cs:30,106-108,179`; `IntegrationTests/FakeGoogle.cs:154`; `GoogleSignInTests.cs:226` |

### 1.3 Tables added since 2026-11-27

| Table | User column? | Classification |
|---|---|---|
| `identity.oauth_states` (state hash, binder hash, purpose, landing, times) | none | Not user data; 10-minute life, deleted by each start. Export: excluded. Erasure: nothing to do. Its CHECK allows only `purpose in ('signin')`. [V] `M010:42-60`; `GoogleSignInEndpoints.cs:85-94` |
| `identity.data_protection_keys` | none | Server cookie-protection keys. Excluded from export; never erased. [V] `M010:27-40` |

The only other migration since then is M010 itself [V] `git log --diff-filter=A` on `**/Migrations`.

## 2. What ADR-021 now gets wrong or misses

1. **"Sign in again" needs no new `purpose`.** Every Google sign-in already writes a new `sessions` row with a fresh `created_at`, never changed by the sliding refresh, and revokes the old one [V] `SessionPolicy.cs:15-23`, `IdentityEndpoints.cs:108-121`, `API_CONTRACTS_AUTH.md` section 6. The erasure check is `now - currentSession.created_at <= 10 min`. A `reauth` purpose would cost a migration (`ck_oauth_states_purpose`), a callback branch (`GoogleSignInEndpoints.cs:205` refuses any other purpose) and an auth.v1 change, for nothing the server needs. Keep auth.v1 unchanged.
2. **How the web gets back to the confirm step.** Settings calls the same start as the sign-in page after `rememberReturnPath("/settings?step=delete")` and `stampReturnPath()`; on `signed_in` the sign-in page navigates there [V] `SignInView.tsx:93,113`. Because of 1.2 row 9(1), the settings page must **never trust the URL**: it reads `signInFreshForSeconds` from the server and shows the dialog only when it is above 0, else step 1 again with "Sign in with Google again to continue". The start logic (`SignInView.tsx:109-127`, including the `authorizationUrl` prefix check) moves into a shared helper rather than being copied.
3. **Wrong-account risk (missing).** `prompt=select_account` shows Google's chooser [V] `GoogleSignInEndpoints.cs:123`. A student with two invited Google accounts can pick the other one; the return path then opens "Delete everything" for **that** account. Fix (web-only, no new copy): store the current user id next to the return path; after return, if `GET /me` gives another id, drop the step and show the settings page normally.
4. **The "laptop left open" claim (6.3) is too strong.** With Google still signed in, re-sign-in is one click on the chooser. The 10-minute rule defeats a stolen Tether cookie, and a left-open laptop only when the Google session has ended. Say so; forcing a Google password (`max_age=0` / `prompt=login`) would be typing, against PO-20by and PO-20cl's "usually one click". No change proposed.
5. **Reusing the course-purge path would re-create evidence after erasure.** Both course handlers write `session.delete` / `syllabus_deleted` rows after their commit (1.1 row 7). Erasure participants must be **cancel-only after the commit**.
6. **FK-less writers exist today**, so stragglers are real, not theoretical: the "notes requested" audit and the ticket-rejected audit are standalone inserts into `lectures.audit_events` with no FK [V] `Lec/Application/SessionPortsService.cs:79-92`, `AudioTicketService.cs:58-66`. ADR's answer (a second pass from a worker) works but is timed; section 3.1 gives a structural one.
7. **ZIP streaming needs the sync-write adapter** (1.2 row 1), or the first entry throws once headers are sent and the student gets a truncated file.
8. **The web proxy may cut a slow export.** The browser reaches the API through Next.js rewrites [V] `src/web/next.config.mjs:45-55`, which set no `proxyTimeout`. [A] Next's default proxy timeout is 30 s of upstream silence. The pre-count must answer, and entries must flow, well inside that; a test must push a slow export through the proxy.
9. **Export racing erasure.** A REPEATABLE READ export keeps streaming a deleted account from its snapshot. Erasure must abort any in-flight export of that user (the in-flight registry exists anyway for the 1-per-user limit).
10. **Browser copies.** Tether keeps student text in this browser: course form draft, syllabus drafts, per-user lecture settings [V] `web/components/CourseForm.tsx:28-68`, `AuthProvider.tsx:45`, `web/components/lecture/settings.ts:73-84`. After erasure the web clears every Tether key in `localStorage` and `sessionStorage`. The approved "Copies you downloaded to this device" line still holds.
11. **Rate buckets are per minute only.** `WithSeparateRateBucket` takes permits per minute [V] `src/api/src/Tether.SharedKernel/Http/SeparateRateBucket.cs:12-22`. "3 per hour" and "1 in flight" need a small module limiter (the `SignInLimiter` pattern), plus a separate per-minute bucket so these routes never spend the live-lecture write bucket.
12. **Deadlocks with Docs (DXB-02)**: erasure and a running Docs confirm take user and session rows in opposite orders; the erasure caller must retry [V] findings register line 221.
13. **Small corrections**: use the existing `too_large` (413) rather than a new `export_too_large` [V] `API_CONTRACTS_P2.md:233`; a timestamp `signInFreshUntil` breaks on client clock skew, so send seconds left; the sweep's needle regex `^[a-z0-9-]+$` cannot check the email, so add an email check by exact column comparison.

## 3. Disagreements with the ADR design

### 3.1 One transaction, no erasure queue, no worker, no 202 (main disagreement)

**ADR:** step A (lock out, queue row), step B (delete) inline then from a 60 s worker, two passes, `202 deleting`.
**Why change:** a single PostgreSQL transaction is already crash-safe (it commits or nothing happened); the queue and second pass exist only
to catch FK-less stragglers and to keep retrying. Both problems have a structural fix that is smaller, has no timer (the code avoids idle
timers: `GoogleSignInEndpoints.cs:85`, `main.bicep:178`) and no "deleting" state for the student or the operator.
**Alternative:**
1. Migration per module: add `FOREIGN KEY (user_id) REFERENCES identity.users (id) DEFERRABLE INITIALLY DEFERRED` (NO ACTION, added
   `NOT VALID`) on the five FK-less evidence tables: `lectures.consent_records`, `consent_events`, `audit_events`; `syllabus.decision_audit`,
   `creation_counters`. Session and course deletes are unchanged (the user still exists). The check runs at commit, so "delete user, then
   purge evidence" in one transaction passes; an accidental user delete without the purge **fails** (a safety net); and any late evidence
   insert for an erased user fails its FK (it waits on the user row lock while erasure runs, then sees the row gone). Stragglers become
   impossible, for today's writers and future ones.
2. Erasure is one transaction: `SELECT ... FROM identity.users WHERE id=@u FOR UPDATE` (quiesces every FK insert of this user); participants'
   `CheckAsync(tx)` (Lectures: no Active or Paused session, else rollback and `409 invalid_state`, race-free); collect the user's login
   session ids; `DELETE FROM identity.users`; participants' `PurgeAsync(tx)` (the two purge functions); commit. Deadlock or serialization
   failure: retry up to 3 times with jitter, then `409 concurrency_conflict` "Nothing was deleted. Try again." The student is still signed in.
3. Before the transaction, cancel-only notices (AI tombstones, syllabus job cancel, abort in-flight export). After the commit, cancel-only
   notices again plus the revocation observers for every collected session id. No evidence writes after the commit.
4. `deleted_at` stays unused (kept for the later operator script, PO-20cl 4); `account_closed` stays in code. The 202 line is not needed.
**Cost and risk:** two small migrations on append-only tables; existing test code that inserts evidence rows for made-up user ids would fail
[A: run the full suite]; `NOT VALID` FKs are enforced for new rows and referenced-row deletes [A: confirm on Postgres 16 with a test]. If the
architect keeps ADR's queue, adopt points 1 and 3 anyway: they also make pass 2 unnecessary.

### 3.2 Drop `identity.account_events` and `lastExportAt` from v1
Nothing shows them to the student, the erasure row dies in the same transaction, and content-free logs already give the operator trail. One
less table to classify and erase. Add it when a "recent activity" view exists.

### 3.3 Read per unit, never hold a reader across a network write
Exporters load one lecture (bounded by the per-lecture cap) or one syllabus into memory, close the reader, then write the entries. Same
REPEATABLE READ, READ ONLY transaction (raw ADO on the shared `DbTransaction`, the `AllocateAsync` precedent
`Lec/Application/SessionPortsService.cs:45-62`), so the snapshot is still consistent, but a slow client never stalls an open reader.

Everything else in ADR-021 (HTML plus JSON ZIP, generated names, CSP meta, classification test, limits, PITR note with the keyed
`subjectHmac` log line, Google untouched, re-sign-in gives a new id) I agree with.

## 4. Proposed contract text: `docs/API_CONTRACTS_ACCOUNT.md` (account.v1)

> **API contract account.v1: download a copy of your data, delete everything.** Status: PROPOSED (senior-engineer-opus), for the Lead to
> freeze. ADR-021 as accepted by PO-20cl. Schemas and fixtures: `src/shared/contracts/account.v1/`. Where they disagree, this document wins.
>
> **1. Conventions.** Base `/api/v1`. Session cookie (ADR-016). The user id comes only from the session; no route takes any id. Unsafe
> methods need an allow-listed `Origin` (`403 csrf_failed`). `POST /me/export` also needs `Sec-Fetch-Site` absent, `same-origin` or `none`,
> sent at most once (`403 csrf_failed`), as the syllabus export. JSON bodies: `Content-Type: application/json` (else `415 unsupported_type`),
> at most 1 KB (`413 too_large`), strict binding (unknown or duplicate members `400 validation_failed`). Errors are ProblemDetails with a
> stable `code` and the fixed `detail` below (`account-problem`). Every response has `Cache-Control: no-store`. Evaluation order: `401`,
> `403 csrf_failed`, `429`, `415`, `413`, `400`, then the route's own checks in the order listed. No body, header or log carries an
> email, display name, title, transcript text or id other than in the export file itself.
>
> **2. Routes.**
>
> | Method, path | Request | Buckets | Success | Errors |
> |---|---|---|---|---|
> | `GET /me/data-summary` | none | `account-read` | 200 `account-data-summary` | 401, 429 |
> | `POST /me/export` | `account-export-request` (`{}`) | `account-export` | 200 `application/zip`, streamed (section 3) | 400, 401, 403 `csrf_failed`, 413 `too_large`, 415, 429 |
> | `POST /me/erasure` | `account-erasure-request` | `account-erasure` | 200 `account-erasure-response` and the session cookie expired | 400, 401, 403 `csrf_failed`, 403 `reauth_required`, 409 `invalid_state`, 409 `concurrency_conflict`, 413, 415, 429 |
>
> ```
> account-data-summary:    { courses, archivedCourses, lectures, syllabi, demoDocs: int >= 0,
>                            liveLecture: { sessionId: uuid, courseId: uuid } | null,
>                            signInFreshForSeconds: int 0..600,      // 600 minus the age of this login session, floored at 0
>                            googleCopiesPossible: false }           // const false until a real Google provider ships
> account-export-request:  {}                                         // maxProperties 0
> account-erasure-request: { "confirm": { "deleteEverything": true } } // const true; anything else is 400
> account-erasure-response:{ "state": "deleted" }
> ```
>
> **3. Export.** Before any byte: the per-user limits, then a size pre-check in the snapshot (more than 200 MB of stored text, or a lecture
> over 20,000 transcript rows: `413 too_large`, nothing streamed). Then `200` with `Content-Type: application/zip`,
> `Content-Disposition: attachment; filename="tether-data-YYYY-MM-DD.zip"` (UTC date), `X-Content-Type-Options: nosniff`, no
> `Content-Length`. Contents and rules as ADR-021 section 3.2; `manifest.json` (format `tether.export.v1`, counts, SHA-256 and size per
> file, `complete: true`) is the LAST entry. Any failure after the headers aborts the connection; a file without `manifest.json` is
> incomplete by definition. Server budget 120 s. One `REPEATABLE READ, READ ONLY` snapshot. An erasure of the same user aborts it.
>
> **4. Erasure.** Checks in order after section 1: the login session started at most 10 minutes ago, else `403 reauth_required`; no lecture
> of the user is Active or Paused, re-checked inside the transaction under the user row lock, else `409 invalid_state`. Then ONE
> transaction removes the user row, everything that cascades from it, and the content-free evidence (`lectures.purge_evidence`,
> `syllabus.purge_evidence`); retried on deadlock, then `409 concurrency_conflict` with nothing deleted. On `200`: every login session of the
> user is gone, live hub and audio connections on every device are closed (4401), in-flight AI and syllabus work is cancelled. Kept: only
> `ai.global_spend` (no user in it). Nothing in the student's Google account is touched and no Google call is made (PO-15c). A later
> sign-in with the same Google account creates a new, empty account with a new id (PO-20cl 2). A repeated request after success gets
> `401` (no session).
>
> **5. Problem codes** (new in account.v1: `reauth_required`).
>
> | code | HTTP | detail |
> |---|---|---|
> | `reauth_required` | 403 | "Sign in again to continue." |
> | `invalid_state` | 409 | "This action is not available in the session's current state." (existing) |
> | `concurrency_conflict` | 409 | "The resource was changed by another request." (existing) |
> | `too_large` | 413 | "The request or the export is larger than the limit." |
> | `unsupported_type` | 415 | "The content type of the request is not supported." (existing) |
> | `validation_failed`, `unauthenticated`, `csrf_failed`, `rate_limited` | 400, 401, 403, 429 | existing strings; 429 has `Retry-After` in seconds |
>
> **6. Limits** (defaults, configurable under `RateLimiting:`; none spends the live-lecture write or consent-reversal buckets).
>
> | Bucket | Routes | Default |
> |---|---|---|
> | `account-read` | data-summary | 60 per minute per user (`AccountReadPermitPerMinute`) |
> | `account-export` | export | 3 per rolling hour per user (`AccountExportPerHour`); 1 in flight per user; 2 in flight in total (`AccountExportInFlight`) |
> | `account-erasure` | erasure | 3 per 10 minutes per user (`AccountErasurePer10Minutes`) |
>
> **7. Schemas** (`$id` `https://schemas.tether.invalid/account.v1/{name}.schema.json`, draft 2020-12, `additionalProperties: false`
> everywhere): `account-common` (uuid, instant, count), `account-problem` (closed `code` enum of section 5), `account-data-summary`,
> `account-export-request`, `account-erasure-request`, `account-erasure-response`; export files: `export-manifest`, `export-account`,
> `export-courses`, `export-lecture` (session, consent versions and events, transcript finals, corrections and gaps, summary revisions,
> recaps, notes with citations, AI usage), `export-syllabus` (`$ref` to `syllabus.v1/syllabus-export` plus `canonicalText` or
> `canonicalTextRemovedAt`), `export-docs`, `export-records`. Fixtures in `account.v1/fixtures/valid` and `/invalid`, named
> `{schema}--{case}.json`, including a maximal export and an erasure body with `deleteEverything: false`, an extra member, and a string `"true"`.

## 5. Build plan

Slices in order. "Touches" lists every file each slice may edit; no file is in two slices that run at the same time.

| # | Slice | Touches | Acceptance and proving tests |
|---|---|---|---|
| S0 | Contract (Lead) | `docs/API_CONTRACTS_ACCOUNT.md`, `src/shared/contracts/account.v1/**`, `src/api/tests/Tether.ContractTests/AccountContractTests.cs` | Every fixture valid/invalid as named; code enum equals section 5; a test reads the doc's route table. |
| S1 | Erasure backend | SharedKernel `Account/IAccountErasureParticipant.cs`, `Account/IAccountDataExporter.cs` (interfaces only, frozen here), Identity `Account/AccountEndpoints.cs`, `Account/ErasureService.cs`, `Account/AccountLimiter.cs`, `IdentityModule.cs`; Lectures `Persistence/Migrations/M011_EvidenceUserFk.cs`, `Account/LecturesErasureParticipant.cs`, one internal method in `SessionService.cs`, `LecturesModule.cs`; Syllabus `S004_EvidenceUserFk.cs`, `Account/SyllabusErasureParticipant.cs`, `SyllabusModule.cs`; tests `AccountErasureTests.cs`, `Sweep` | `POST /me/erasure` and `GET /me/data-summary` per contract. Tests through the endpoint: sweep finds nothing for the user (only `ai.global_spend`), with `docs` in the schema list, a Demo Doc in the fixture and the email checked; the other user byte-identical; 403 `reauth_required` on a session aged 11 minutes (UPDATE `created_at`, not the shared clock); 200 at 9 minutes; real Google re-sign-in via `SignInDriver` refreshes it; 409 while live and when a lecture starts concurrently (no partial delete); hub and socket on two login sessions close 4401; a late `RecordNotesRequestedAsync` after commit fails and leaves no row; a raw user delete without the purge fails at commit; deadlock retry under concurrent transcript and Docs writes; re-sign-in gives a new empty account; no outbound HTTP; log canary (no id, email, title). |
| S2a | Export: archive and identity part | Identity `Account/Export/*` (endpoint, ZIP adapter, HTML writer, manifest, in-flight registry), `IdentityModule.cs` one line; tests `AccountExportTests.cs`, `Tether.ArchitectureTests/ExportClassificationTests.cs` | ZIP streams under TestServer (sync IO off); `manifest.json` last with matching hashes; 413 before any byte; 429 on the 4th in an hour and on a second concurrent one; 403 cross-site Fetch Metadata; aborted stream leaves no temp file; erasure aborts an in-flight export; every table is in `exported` or `excludedWithReason`. |
| S2b | Export: module exporters | one new `Account/*Exporter.cs` plus one registration line in each of Courses, Lectures, Transcript, Ai, Syllabus, Docs | Each module's JSON validates against its schema; owner scoping with Bob's canaries; HTML encoding, bidi stripping, CSP meta, generated names with the `../../x` and `<script>` canaries. |
| S3 | Web | `web/app/settings/page.tsx`, `web/app/deleted/page.tsx`, `web/components/account/*`, `web/lib/api/account.ts`, `web/lib/signinStart.ts`, `SignInView.tsx` (use the helper), `AuthProvider.tsx` (store user id with return path), `deleteCopy.ts`, `AppShell.tsx`, `web/mocks/*`, vitest files, `src/web/e2e/account.spec.ts` | Step 1 sheet, dialog (focus on Keep, Escape keeps, busy, each failure line), re-sign-in when `signInFreshForSeconds` is 0, wrong-account return drops the step, cancelled re-sign-in shows step 1 again, `401` or lost answer after Delete probes `GET /me` (reuse `runDelete`), deleted page clears Tether storage, download busy and failure lines, missing manifest treated as failed; axe; Playwright on the seed. |
| S4 | QA, review, POC check | test files only, plus the slow-export-through-proxy check | Independent run of all suites; security review by the senior who did not build S1. |

**Parallel:** S1 then S2a and S2b in parallel (S2b touches only module files S1 does not, except the `*Module.cs` registration lines in
Lectures and Syllabus: S1 must merge first). S3 can start after S0 against MSW mocks, in parallel with S1 and S2. S4 last.

**Riskiest points:** (1) erasure completeness over time: the deferred FKs and the endpoint-driven sweep are the control and must not be
weakened; (2) the evidence-FK migrations on existing databases (orphans from earlier raw deletes, tests that invent user ids); (3) the ZIP
sync-write trap and the proxy timeout, both invisible until a real response stream; (4) the wrong-account re-sign-in; (5) HTML built from AI
and student text; (6) a re-sign-in revokes the old login session, which also cuts an audio socket in another tab of the same browser
(safe direction, but the Delete row is hidden while recording, so it should not arise).

**Not done here:** no code or test was run except the scratch ZIP program; no line of the web proxy behaviour was measured; the sizes and
the 30 s proxy default are unverified.
