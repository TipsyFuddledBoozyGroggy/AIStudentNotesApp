# ADR-021 check and proposal (senior-engineer-fable, independent)

**Date 2026-11-29. HEAD 958bde8.** Read-only check of `docs/architecture/account-export-delete.md` against today's code, plus a contract and build plan the Lead can freeze. Written without reading the other senior's proposal. No repo test was run. One scratch experiment was run outside the repo (section 1.2, ZIP).

Legend: **[V]** read in code or config at the path given; **[V-exp]** observed in a scratch program (SDK 10.0.403, runtime 10.0.14, not in the repo); **[A]** assumption the builders must confirm. Paths are under `src/api/src/Modules/` unless they start with `src/`, `docs/` or `infra/`.

## 1. Facts re-checked

### 1.1 ADR-021 section 1 rows

| ADR row | Now | Evidence |
|---|---|---|
| User row; `deleted_at` that nothing sets; unique indexes on `email` and `external_subject` | **Changed.** `deleted_at` still never set. `external_subject` is unique; **`email` is no longer unique** (M010 dropped and re-created the index as plain). New column `hosted_domain_present`. | [V] `Identity/Tether.Identity/Domain/User.cs:17`, `Persistence/IdentityDbContext.cs:31-33`, `Migrations/20261127083314_M010_GoogleSignIn.cs:15-25,62-66` |
| Login sessions cascade; `SessionPolicy` rejects revoked, expired, soft-deleted | True. It also rejects `dev:` users outside Development. | [V] `IdentityDbContext.cs:45`, `SessionPolicy.cs:29-35` |
| Logout revokes one session, then calls every revocation observer | True, lines moved. **New:** every sign-in also revokes the session the browser carried and notifies the observers (N-03). | [V] `Endpoints/IdentityEndpoints.cs:57-72,108-115`, `Transcript/Tether.Transcript/Application/Observer.cs:36-43` |
| User cascade: courses, lecture_sessions, ai_usage, docs audit, syllabus idempotency keys | True. These five, plus `identity.sessions`, are the only direct FKs to `identity.users`. | [V] `M004_CoursesUserFk.cs:23`, `M006_LecturesIntegrity.cs:28`, `A001_Ai.cs:152`, `D001_Docs.cs:119`, `S002_SyllabusIntegrity.cs:28` |
| Evidence purge functions, no production caller | True. | [V] `M006_LecturesIntegrity.cs:79-87`, `S002_SyllabusIntegrity.cs:76-82`; callers are tests only (grep) |
| Tables with no user FK by design | True for the five evidence tables and `ai.global_spend`. **Two more since 2026-11-27:** `identity.oauth_states`, `identity.data_protection_keys` (1.4). | [V] `A001_Ai.cs:132`, `M010_GoogleSignIn.cs:27-60` |
| Session delete path | True. | [V] `Lectures/Tether.Lectures/Application/SessionService.cs:333-370,445-452` |
| Course delete, lifecycle handlers | True. | [V] `Courses/Tether.Courses/Application/CourseEndpoints.cs:124-210`, `Courses/Tether.Courses.Contracts/ICourseLifecycleHandler.cs` |
| Syllabus hard delete and retention job | True. | [V] `Syllabus/Tether.Syllabus/Application/Jobs.cs:252-360` |
| Exports today | True. The syllabus export guard is reusable. | [V] `Syllabus/Tether.Syllabus/Application/SyllabusEndpoints.cs:57-78`, `src/web/src/components/lecture/notesExport.ts` |
| Sweep test | True, lines moved (allow-lists 28-41, erasure test 522-546, schema list 553, `GET /me/export` probe 515). Still raw SQL, still no `docs` in the schema list. **Its needles are ids and canaries only: it never searches for the email, display name or Google subject.** | [V] `src/api/tests/Tether.IntegrationTests/DeletionAndExportSweepTests.cs` (needle rule at the `DataSweep.HitsAsync` regex) |
| UX draft 5.4 to 6.3, Q-B1 | True. | [V] `docs/ux/delete-wording-draft.md:202-250,288-298` |
| Infra: 1 replica, PITR 7 days, logs 30 days | True, lines moved. | [V] `infra/main.bicep:510,312,267` |
| "Missing" paragraph | True except: there is no `/settings` route, but a Preferences panel with an Account area already exists in the shell. | [V] `src/web/src/app/` (no settings folder), `src/web/src/components/AppShell.tsx:63`, `PreferencesPanel.tsx` |

### 1.2 Every [A] in the ADR

| ADR [A] | Verdict | Evidence |
|---|---|---|
| 3.3: async ZIP writing to a non-seekable stream in .NET 10 | **False as written.** `ZipArchive` in Create mode accepts a non-seekable stream, but it still writes **synchronously** when an entry stream closes, even with `ZipArchive.CreateAsync` + `entry.OpenAsync` + `await using`: the stream returned by `OpenAsync` has no async dispose, so `DeflateStream.PurgeBuffers` and `WriteDataDescriptor` call `Stream.Write`. All five variants I tried threw on a stream that refuses sync writes. Kestrel refuses sync writes by default and the host does not change that. **Workaround that works:** give `ZipArchive` a small in-memory "pump" stream (sync writes go to a buffer), and after each entry `await` a copy of the buffer to the response and flush. Result: valid archive, zero sync writes on the response, peak buffer = one compressed entry. No need to buffer the whole ZIP. | [V-exp]; [V] `src/api/src/Tether.Host/Program.cs:24-28` (no `AllowSynchronousIO`) |
| 3.1: audio never stored | **True.** No file or blob write exists in the API except the dev root-secret file; the transcript schema is two tables, text events and a milliseconds counter. The browser does not store audio either (no IndexedDB use). | [V] grep of `src/api/src` for file writes: only `src/api/src/Tether.SharedKernel/Security/RootSecret.cs:117-120`; `Transcript/Tether.Transcript/Persistence/TranscriptDbContext.cs:22,55`; grep of `src/web/src` |
| 4.1: AI needs a cancel hook for a user | **True: there is no per-user cancel.** Cancellation is per scope: `SessionCutoff.Cancel(AiScope)` plus a 10-minute tombstone, reached through `ISessionLifecycleObserver.OnDeletedAsync(userId, sessionId)` for lectures and `IAiScopeCutoff.Cancel(kind, scopeId)` for syllabi. Queues are in-memory per job. So erasure does not need a new AI hook: Lectures announces each of the user's sessions deleted (the path course purge already uses) and Syllabus cancels each syllabus job. | [V] `Ai/Tether.Ai/Provider/SessionCutoff.cs:13,70-97`, `src/api/src/Tether.SharedKernel/AiScope.cs:31-34`, `Ai/Tether.Ai/AiModule.cs:53-71`, `SessionService.cs:294-299`, `Syllabus/Tether.Syllabus/Application/CourseLifecycleHandler.cs:36-42` |
| 4.1: "late writers already fail on the FKs" | **True only for FK-backed tables.** Three standalone writes into FK-less evidence tables exist and would succeed after the user is gone: the "Make notes" audit row, the course-purge gap audit, the syllabus post-purge audit. | [V] `Lectures/Tether.Lectures/Application/SessionPortsService.cs:77-94`, `SessionService.cs:302-323`, `Syllabus/.../CourseLifecycleHandler.cs:45-76` |
| 3.4: a semester is 5 to 15 MB | Not measured. Still [A]; measure with the seed in the export slice. | none |

### 1.3 Section 9, dependencies on sign-in

| Need | State | Evidence |
|---|---|---|
| (1) Safe same-origin return path | **Exists, client-side.** The server accepts no return URL (`landing` must be `home`). The web keeps `{path, at}` in `sessionStorage`, checks it structurally, 10-minute limit, same tab. `rememberReturnPath`, `stampReturnPath`, `takeReturnPath` are exported and usable from a settings page. `/settings?step=confirm` passes the check. | [V] `src/web/src/components/AuthProvider.tsx:79-147`, `SignInView.tsx:90-94,109-116`, `Identity/Tether.Identity/Google/GoogleSignInEndpoints.cs:82`, `docs/API_CONTRACTS_AUTH.md:68-77` |
| (2) Refuse `deleted_at`, else create a user for an unknown `sub` | **Exists.** Outcome `account_closed`; web copy for it is already the "finishing the delete" line. | [V] `GoogleSignInEndpoints.cs:226-236,243`, `src/web/src/components/SignInView.tsx:35` |
| (3) No Google tokens stored | **True.** Only the ID token is read and validated; nothing is persisted; the sweep's secret-column check would catch a token column. | [V] `Google/GoogleOidcProvider.cs:138-192`, `docs/API_CONTRACTS_AUTH.md:66` |
| (4) Invite list holding emails | **Not a table.** It is configuration (`Auth:Invite:Emails`), read at start-up. Erasure cannot touch it. | [V] `Google/InviteList.cs:6-13`, `IdentityModule.cs:46` |
| (5) Dev login in tests | **Works.** Mapped only in Development with the flag; each call makes a new session row, so `created_at` is fresh. Tests run in Development with a controllable clock, so "11 minutes later" is one clock step. | [V] `IdentityEndpoints.cs:47-50,82-121`, `src/api/tests/Tether.IntegrationTests/Infrastructure/ApiFactory.cs:30,33,106-108` |

### 1.4 Tables added since 2026-11-27

Only M010 (dated 2026-11-27) added tables; no later migration exists [V: migration file list, all seven modules].

| Table | Holds | User link | Erasure | Export |
|---|---|---|---|---|
| `identity.oauth_states` | SHA-256 of state and binder, `purpose`, `landing`, three times. Written before anyone is identified. | None: no user id, email or subject column. | Nothing to do. No cascade and no participant needed. Rows are removed only when someone starts a sign-in (200 per start), so old rows can sit on an idle site; they identify nobody. | Excluded: "sign-in attempts in flight, not tied to an account". |
| `identity.data_protection_keys` | The cookie key ring (wrapped XML). | None. Shared by every user. | **Must never be touched.** | Excluded: secret material. Add an explicit test that the ZIP never contains it. |

[V] `M010_GoogleSignIn.cs:27-60`, `Identity/Tether.Identity/Domain/OAuthState.cs:1-17`, `GoogleSignInEndpoints.cs:86-93`. Also new and user-linked: the column `users.hosted_domain_present` (dies with the row; belongs in the export).

## 2. What ADR-021 now gets wrong or misses

1. **"Sign in again" needs no new `purpose`.** A normal sign-in already gives what the 10-minute rule reads: the callback revokes the carried session and inserts a new row with `created_at = now` [V `IdentityEndpoints.cs:108-115`, `SessionPolicy.cs:19-23`]. `reauth` would need a migration (the check constraint is `purpose in ('signin')`, `M010:59`), an auth.v1 change, a user id on `oauth_states` (which would make that table user-linked) and a new outcome. Flow: the settings page calls `rememberReturnPath("/settings?step=confirm")`, `stampReturnPath()`, `startGoogleSignIn()`, then navigates; on `signed_in` the sign-in page already routes to the stored path. Cancel at Google leaves the old session alive (nothing is revoked until a sign-in succeeds).
2. **Wrong-account risk on return.** The chooser (`prompt=select_account`, `GoogleSignInEndpoints.cs:123`) lets the student pick a different invited Google account. They would land on the confirm step of another account. The web must store the user id it left with and open the confirm step only if `GET /me` returns the same id; otherwise show the page at step 1. No server change.
3. **What the 10-minute rule defends is narrower than the ADR and the PO question say.** With a live Google session in that browser, "sign in again" is one click and no password. It stops a copied cookie used elsewhere and an old session; it does **not** stop someone at an unlocked laptop. Tether sends neither `max_age` nor `prompt=login` (the parameter set is pinned, `docs/API_CONTRACTS_AUTH.md:38-41`), and I do not believe Google honours a forced re-authentication for this flow [A: check Google's current OpenID Connect page before claiming either way]. The PO answer stands; the reason recorded for it should be corrected by the Lead.
4. **Re-authentication kills a recording.** A new sign-in revokes the carried session, and the observer closes that login's audio socket and hub (4401) [V `IdentityEndpoints.cs:110-112`, `Observer.cs:36-43`]. So the live-lecture refusal must come **before** the re-auth prompt, in the UI and in the server's check order. The ADR has them the other way round (4.1).
5. **Check order.** The Origin check runs before authentication for every unsafe method [V `src/api/src/Tether.Host/Program.cs:262-269`, `HostServices.cs:20-37`], so a foreign Origin gets 403 before 401. The ADR lists 401 first.
6. **Rate limits do not fit the existing limiter.** Route buckets are per-minute fixed windows only (`WithSeparateRateBucket(bucket, permitsPerMinute)`) [V `src/api/src/Tether.SharedKernel/Http/SeparateRateBucket.cs:12-21`, `Program.cs:121-122,146-148`]. "3 per hour", "3 per 10 minutes", "1 in flight per user" and "2 in flight globally" all need new code. Section 4 uses per-minute buckets plus one small in-process gate for exports.
7. **The web proxy has a 30-second silence limit.** The browser reaches the API through Next rewrites; Next's proxy sets `proxyTimeout` to 30,000 ms unless configured, and `next.config.mjs` does not configure it [V `src/web/node_modules/next/dist/server/lib/router-utils/proxy-request.js:37`, `src/web/next.config.mjs:50-53`]. It is an idle timer on the upstream socket [A]. So the export must send its first bytes and never pause for 30 s (flush per entry does this), and the 240 s figure in ADR 3.3 is not the binding limit. Whether a server abort mid-stream reaches the browser as a failed fetch through this proxy is [A]; the client must not rely on it (section 4.4).
8. **"Module DbContexts join it" has no precedent.** Each module context opens its own connection; nothing uses a shared connection or REPEATABLE READ today [V grep: no `IsolationLevel`, `SetDbConnection`, `UseTransaction` in `src/api/src`]. The only precedent is raw commands on a passed `DbTransaction` (`SessionPortsService.cs`, `AllocateAsync`). Raw SQL skips the EF owner filters, so every exporter query must carry `user_id = @u` itself. Npgsql allows one open reader per connection, so exporters must run strictly one after another and finish each reader before the next command.
9. **`IAccountDataExporter.WriteAsync(tx, userId, sink)` cannot build a lecture page.** One lecture page needs Lectures (title, times), Transcript, AI (notes, summaries, recaps) and Docs, and no module may reference another's tables [V `src/api/tests/Tether.ArchitectureTests/ModuleBoundaryTests.cs:57-68`]. The port needs a per-item call (section 3, D3).
10. **"Same stripping as the screen (`plainText`)" is not reusable.** `plainText` is TypeScript in the web; the two C# sanitisers are internal to Ai and Syllabus [V `src/web/src/lib/lecture/plainText.ts:16`, `Ai/Tether.Ai/Validation/OutputSanitizer.cs:14`, `Syllabus/Tether.Syllabus/Text/TextPolicy.cs:14`]. The export needs its own small encoder in SharedKernel with shared test vectors.
11. **"Budget reservations" is not a table.** It is `ai.ai_usage` rows with `outcome = 'reserved'` [V `A002_BudgetReservationAndPendingDedupe.cs:31`]. The AI-usage exporter must filter them out.
12. **"Pass 2 uses the old id, so it can never touch the new account" is false in Development.** Seeded dev users are re-created at start-up with the same fixed ids [V `IdentityModule.cs:186-209`]. A late pass or a restore re-erase could hit the new row. Harmless in production (Google users get new ids), but it will bite local and e2e runs.
13. **Browser data.** "Your settings" is in the approved delete list, and settings live in `localStorage`, with pasted syllabus drafts, a course-form draft and a key that contains the user id [V `src/web/src/lib/design/prefs.ts:81,96`, `components/syllabus/storage.ts`, `CourseForm.tsx:28`, `lecture/settings.ts:73-84`]. No cascade reaches them. The web must clear every `tether.*` key on this device after erasure (sign-out already clears drafts, `AuthProvider.tsx:41-50`). Drafts on another device stay until someone signs in there. The export cannot include them; the README must say so.
14. **What survives erasure outside the database.** (a) The student's email stays in the invite configuration until the PO removes it; (b) application logs keep content-free lines for 30 days, at least one with a lecture id [V `Ai/Tether.Ai/Summary/SummaryEngine.cs:287`]; (c) the ADR's `subjectHmac` log line is itself a marker. PO-20cl (2) says "no marker kept": the Lead should rule that a keyed hash in logs for restore re-erasure is acceptable, or drop it and accept that a restore within 7 days brings erased accounts back with no list of whom to re-erase. No copy may say "nothing remains".
15. **Removing an invite strands data.** A person whose invite is removed has their sessions revoked at the next start and cannot sign in, so they can neither export nor delete [V `IdentityModule.cs:150-183`, `GoogleSignInEndpoints.cs:219`]. Until the operator script of PO-20cl (4) exists, the PO's order of work must be: the student deletes first, then the invite is removed.
16. **`account_events` and `lastExportAt`, and the counts in `data-summary`.** The counts need ports into four modules and no approved screen shows them. An `erasure_requested` row dies with the account milliseconds later. Cut all three (section 4).
17. **Deadlock with Docs is already on record** (DXB-02, `docs/security/findings-register.md:221`): the erasure caller must retry. Erasure also needs an entry in `docs/data/lock-order-audit.md`.
18. **Deployed check.** Dev login does not exist outside Development, so the 10-minute rule on the live site can only be checked by hand with a real invited Google account, and that test deletes the account used. It needs the PO's go-ahead; it is not CI.

## 3. Disagreements with the design

**D1. One transaction, not "lock out, then delete, then delete again from a worker".** The ADR's step A commits a state the UX draft says must not exist: the student is locked out, told the delete is finishing, and the data is still there (Q-B1). If a participant has a bug, that state lasts until an operator acts. It also needs a queue table that holds the user id after the delete, a worker, a second pass timed by a guess (10 minutes), a 202 answer, an `account_closed` window and a fault-injection matrix.

Alternative: one transaction, in the request.
1. `SELECT 1 FROM identity.users WHERE id = @u FOR UPDATE`. No row: answer 200 (already deleted). Holding this lock blocks every insert that needs a key-share lock on the user row (new course, lecture start, usage row), so nothing new can start underneath.
2. Each participant's `PrepareAsync(tx, userId)`: Lectures refuses if a session is Active or Paused (re-checked under the lock) and reads the session ids; Syllabus reads its syllabus ids; Identity reads the login-session ids.
3. `DELETE FROM identity.users WHERE id = @u` (the cascade).
4. Each participant's `PurgeAsync(tx, userId)`: the two existing purge functions.
5. Commit. On deadlock, serialization failure or lock timeout: roll back, retry up to 4 times with jitter, then answer `409 concurrency_conflict`: nothing was deleted, the student is still signed in and can retry.
6. After commit, best effort, never throws: revocation observers for each login session (hubs and sockets on every device), each participant's `OnErasedAsync` (announce sessions deleted, cancel syllabus jobs), clear the cookie, one content-free log line.

A crash at any point leaves either everything or nothing. `deleted_at` stays unused and `account_closed` becomes unreachable (leave both). The third DRAFT line of PO-20cl (3) is then not needed by this flow; the Lead should tell the PO it is unused rather than quietly drop it.

**D2. Close the late-writer hole with a constraint, not a timer.** The three standalone evidence writes in 1.2 can land after the purge. Add to the five evidence tables `FOREIGN KEY (user_id) REFERENCES identity.users (id) DEFERRABLE INITIALLY DEFERRED` (no cascade). The erasure transaction deletes the user and purges the evidence before commit, so its deferred check passes; any writer that commits after it fails its own check (it must lock the user row, which is gone). The append-only triggers are untouched; evidence still survives lecture and course deletes (PO-20aw). Costs, stated plainly: two migrations on evidence tables; each must first delete orphan rows under the purge switch or the constraint will not validate on a database that ever lost a user by raw SQL; and up to seven tests that delete a user by raw SQL (those whose user has evidence rows, some of which then assert on the leftover evidence) must run delete and purge in one transaction instead (`DeletionAndExportSweepTests.cs:535`, `LectureB15Tests.cs:73`, `SyllabusBatchAndRetentionTests.cs:278`, `DocsExportPersistenceTests.cs:104`, `PersistenceTests.cs:262`, `RealtimeTranscriptRestTests.cs:112`, `SecurityHardeningTests.cs:74`) [V grep]. Fallback if the Lead wants no change to those tests: a `BEFORE INSERT` trigger on the five tables that locks the user row `FOR KEY SHARE` and raises when it is missing. Same guarantee on the insert side, non-standard, no test churn. Both are [A] until a race test proves them. If the Lead keeps the ADR's worker instead, D1's objections stand and item 12 above must be handled.

**D3. Exporter port: items, not one call.** Replace the single `WriteAsync` with: `ListItemsAsync(tx, userId)` returning `ExportItem(kind: course|lecture|syllabus, id, parentId, sortKey, titleForSlug, date)` (Courses, Lectures and Syllabus each list their own kind); then, for every item in order, every exporter gets `WriteItemAsync(tx, userId, item, IItemWriter)` and adds its own named member to that item's JSON file and its own blocks to that item's page; plus `WriteAccountAsync` for account-wide files. The writer in Identity owns file names, encoding, HTML and the manifest and never sees a table. Blocks are a closed set (heading, paragraph, list, timed line, key-value, "made by AI" label), so no module emits HTML.

**D4. Order the export work so the risky half can slip without blocking invites.** JSON, manifest, README, classification test and limits first (that already is "a copy of your data" and proves completeness). HTML pages second, as their own slice with the hostile-text fixture. Both ship before anyone is invited if time allows; if HTML slips, the Lead has a tested fallback to put to the PO instead of nothing. I am not proposing to cut HTML.

**D5. Smaller points.** (a) Size cap 100 MB of stored text, not 200: the browser holds the whole ZIP in memory as a Blob. (b) Do not treat "401 after pressing Delete" as proof of deletion on a first attempt; see 4.4. (c) Keep `invalid_state` for the live-lecture refusal but check it before `reauth_required` (item 4).

## 4. Proposed contract text: `docs/API_CONTRACTS_ACCOUNT.md` (account.v1)

> **Status: PROPOSED for freeze (ADR-021, PO-20cl).** Schemas and fixtures: `src/shared/contracts/account.v1/`. Where the schemas and this document disagree, this document wins and the schema is a bug. Additive changes only within v1. Mock providers only; nothing here authorises real data, a deployment or a gate change. All student-facing strings are DRAFT (PO-20by, PO-20cl).

### 4.1 Conventions

- Base path `/api/v1`. Session cookie. Errors are the existing ProblemDetails with a stable `code` and the fixed `detail` for that code (`docs/API_CONTRACTS_P2.md` section 2, `docs/API_CONTRACTS_AUTH.md` section 1).
- No route takes a user id. The account is always the one behind the session cookie.
- JSON bodies need `Content-Type: application/json` (`415` otherwise). Unknown or duplicate members are `400 validation_failed`. Body cap 1 KB (`413 payload_too_large`).
- Check order on the two POST routes: (1) allow-listed `Origin`, else `403 csrf_failed`; (2) rate bucket, else `429 rate_limited`; (3) session, else `401 unauthenticated`; (4) `Sec-Fetch-Site`, when present, is exactly `same-origin` or `none` and there is one such header, else `403 csrf_failed`; (5) media type; (6) body; (7) the route's own checks in the order given below.
- Every response carries the API's standard headers (`Cache-Control: no-store`, `X-Content-Type-Options: nosniff`, `Referrer-Policy: no-referrer`).
- No response body, header or log line of these routes carries an email address, a display name, a Google subject, a title or any student text, except the ZIP body itself.

### 4.2 Routes

| Method | Path | Request | Bucket | Success | Errors |
|---|---|---|---|---|---|
| GET | `/me/data-controls` | none | general read | 200 `account-data-controls-response` | 401, 429 |
| POST | `/me/export` | `account-export-request` (`{}`) | `account-export` | 200 `application/zip` (4.4) | 400 `validation_failed`, 401, 403 `csrf_failed`, 413 `export_too_large`, 415, 429 `rate_limited` |
| POST | `/me/erasure` | `account-erasure-request` | `account-erasure` | 200 `account-erasure-response`; the session cookie is expired | 400 `validation_failed`, 401, 403 `csrf_failed`, 403 `reauth_required`, 409 `invalid_state`, 409 `concurrency_conflict`, 415, 429 `rate_limited` |

`GET /me/export` and `GET /me/erasure` are `405 method_not_allowed`.

```
account-data-controls-response:
  { "recentSignIn": { "fresh": bool, "secondsLeft": int 0..600, "windowSeconds": 600 },
    "liveLecture": { "sessionId": id } | null,
    "googleCopiesPossible": false }
account-export-request:   { }
account-erasure-request:  { "confirm": { "deleteEverything": true } }        (const true; anything else is 400)
account-erasure-response: { "state": "deleted" }
```

- `recentSignIn.fresh` is true when the login session behind this request was created at most 600 seconds ago by the server clock (`sessions.created_at`, auth.v1 section 6). `secondsLeft` is 0 when not fresh. The client counts down from `secondsLeft`; it never compares clocks.
- `liveLecture` is the caller's lecture in state Active or Paused, if any (the lecture.v1 id form).
- `googleCopiesPossible` is the constant `false` until a real Google export exists; it drives the conditional "What stays" line.

### 4.3 Erasure

Route checks, in order: (a) a lecture is Active or Paused: `409 invalid_state` ("Stop the lecture first"); (b) the login session is older than 600 seconds: `403 reauth_required`; (c) the delete itself.

- **One transaction.** The user row and every row that mentions the user are removed together, including consent, audit and AI-usage records (PO-20aw). On `200` nothing about the account is left in Tether's database. On any error nothing was deleted and the session is still valid.
- `409 concurrency_conflict`: the delete lost a race five times. Nothing was deleted. Safe to retry.
- **Idempotent.** A request whose user row is already gone (two tabs) answers `200` and expires the cookie.
- After `200`: every login session of the account is gone; open live connections on every device are closed (4401); a later Google sign-in with the same account creates a new, empty account with a new id (PO-20cl 2).
- Nothing in the student's Google account is touched and no outbound request is made (PO-15c).
- Not removed by this route, and no text may say otherwise: the invite-list entry (the PO removes it by hand), database backups for up to 7 days, application logs for up to 30 days (content-free), files the student downloaded, browser storage on other devices.
- New problem code `reauth_required` (403), fixed detail: "Sign in again to continue."

Client rules (normative for the web): after `200`, clear every `tether.*` key in `localStorage` and `sessionStorage`, then show the public deleted page. If the request ends with no answer (network error or timeout), call `GET /me` once: `401` means the account was deleted (show the deleted page); `200` means nothing was deleted. A `401` on the first attempt, with no unanswered attempt before it, is "signed out", never "deleted".

"Sign in again" (PO-20cl 1) uses the ordinary sign-in of auth.v1, purpose `signin`, with no change to that contract. Before leaving, the web stores the return path `/settings?step=confirm` (auth.v1 section 4) and the current user id. On return it opens the confirm step only if `GET /me` gives the same id and `recentSignIn.fresh` is true. It never starts a sign-in while `liveLecture` is not null. Where `GET /auth/methods` says `google: false` and `devLogin: true` (Development), the same button calls dev login for the current account.

### 4.4 Export

- **Body.** A ZIP, streamed, built from one read-only snapshot of the database. Nothing is written to disk or to any store. No `Content-Length`.
- **Headers.** `Content-Type: application/zip`; `Content-Disposition: attachment; filename="tether-data-YYYY-MM-DD.zip"` (UTC date, no other variable part).
- **Before the first byte:** if the account's stored text is over 100 MB, `413 export_too_large` (new code; fixed detail "Your data is too large to download in one file.").
- **After the first byte** the status cannot change. On any failure, or after 120 seconds, the server aborts the connection and does **not** finish the archive. A complete archive ends with the ZIP end-of-central-directory record and contains `manifest.json`, written last, with `"complete": true`.
- Client rule: treat the download as complete only if the fetch resolved **and** the last 22 bytes of the Blob start with `50 4B 05 06` (the server writes no archive comment, so the end record is exactly the last 22 bytes). Otherwise: "The download did not finish. Nothing was changed. Try again."
- **Archive layout** (`tether.export.v1`): as ADR-021 section 3.2. `README.txt`; `index.html`; `courses/cNN-<slug>/lNNN-<date>-<slug>.html`; `courses/cNN-<slug>/syllabus-N.html`; `records.html`; `data/account.json`; `data/courses.json`; `data/lectures/<sessionId>.json`; `data/syllabi/<syllabusId>.json`; `data/records.json`; `manifest.json`. Names are generated; a slug is `[a-z0-9-]{0,40}` and never a raw title.
- **HTML rules:** every string HTML-encoded; control and bidi format characters removed; the first element of `<head>` is `<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'">`; no script, no external resource, no generated link except relative links between pages; URLs in text stay plain text. AI-made text is labelled "made by AI from your transcript".
- **Included and excluded:** as ADR-021 section 3.1, with these changes: `account.json` adds `schoolOrWorkAccount` (the stored flag) and the sign-in provider; AI usage excludes `reserved` rows; excluded adds `identity.oauth_states` and `identity.data_protection_keys`; the README adds "drafts and settings kept only in a browser are not in this file".
- **Limits:** bucket `account-export` 2 per minute per user; in addition 1 export in flight per user, 2 in flight in total, 5 per hour per user (in-process; they reset on restart). Each is `429 rate_limited` with `Retry-After`. Bucket `account-erasure` 3 per minute per user. These buckets are separate from the general, write and consent-reversal buckets, so neither route can use up Pause or Stop.

### 4.5 Schemas: `src/shared/contracts/account.v1/`

```
README.md
account-common.schema.json                  $defs: timestamp, id forms, problem codes
account-data-controls-response.schema.json  GET  /me/data-controls
account-export-request.schema.json          POST /me/export (body: empty object)
account-erasure-request.schema.json         POST /me/erasure (body)
account-erasure-response.schema.json        POST /me/erasure (200)
account-problem.schema.json                 existing codes plus reauth_required, export_too_large
export-manifest.schema.json                 manifest.json: format "tether.export.v1", generatedAt, counts, files[{path, bytes, sha256}], complete
export-account.schema.json                  data/account.json
export-courses.schema.json                  data/courses.json
export-lecture.schema.json                  data/lectures/<id>.json: lecture, consent, transcript, ai, docs (one member per module)
export-syllabus.schema.json                 data/syllabi/<id>.json: $ref syllabus.v1 syllabus-export, plus canonicalText | purgedAt, audit
export-records.schema.json                  data/records.json: lecture audit, AI usage, docs audit
fixtures/valid/  fixtures/invalid/          {schema}--{case}.json
```

Every object has `additionalProperties: false`. Tests: `src/api/tests/Tether.ContractTests/AccountContractTests.cs`. A maximal seeded export must validate file by file and its manifest hashes must match.

## 5. Build plan

Slices in order. "Files" lists what the slice may edit; nothing else.

| # | Slice | Files | Acceptance and the tests that prove it |
|---|---|---|---|
| 0 | **Freeze** (Lead) | `docs/API_CONTRACTS_ACCOUNT.md`, `src/shared/contracts/account.v1/**`, `AccountContractTests.cs` | Lead rules on D1, D2, item 14 (hash log line). Schemas strict; a valid and an invalid fixture per schema. |
| 1 | **Seam** (one small change, first) | SharedKernel: `Account/IAccountErasureParticipant.cs`, `Account/IAccountDataExporter.cs`, `Account/ExportModel.cs`; Identity: `Account/AccountModule.cs` (registration and route mapping, all three routes answering 501 behind it), one line each in `IdentityModule.cs` | Builds; boundary test still green. After this, slices 2 and 4 never edit the same file. |
| 2a | **Evidence guard** (D2) | new migration in Lectures, new migration in Syllabus, the raw-SQL user-delete tests listed in D2 | Race test: a "Make notes" audit insert, a course-purge gap audit and a syllabus post-purge audit, each committed after an erasure commit, fail and leave no row. Evidence still survives a lecture delete and a course purge (existing tests). Migration succeeds on a database seeded with orphan evidence rows. |
| 2b | **Erasure backend** | Identity `Account/ErasureService.cs`, `Account/AccountEndpoints.cs` (erasure and data-controls only); participants in Lectures and Syllabus; `AccountErasureTests.cs`; `DeletionAndExportSweepTests.cs` | Through the endpoint: sweep finds nothing in any table, `docs` in the schema list, a Demo Doc in the fixture, needles extended to the email, display name and subject (parameterised query); only `ai.global_spend`, `oauth_states`, `data_protection_keys` may hold rows and none mentions the user. 409 while Active and while Paused, and it wins over a stale session; 403 `reauth_required` at 601 s on the test clock, 200 after a new dev login; hub and audio socket on two login sessions close with 4401; second tab gets 200; forced deadlock (concurrent transcript writer, concurrent Docs confirm) retries and ends 200 or 409 with nothing deleted, never half; injected failure inside the transaction leaves every row; the other user is identical before and after; same subject signs in again and gets a new id and an empty account; no outbound HTTP; log canary finds no id, email or text. |
| 3 | **Web** (can start after 0, against mocks) | `src/web/src/app/settings/page.tsx`, `app/deleted/page.tsx`, `components/account/**`, `lib/api/client.ts`, `lib/api/types.ts`, `mocks/handlers.ts`, `AppShell.tsx` or `PreferencesPanel.tsx` (link only), `e2e/account.spec.ts` | Vitest: sheet then dialog, focus and Escape keep the account, busy state, each failure line, re-auth button only when not fresh and no live lecture, wrong-account return shows step 1, storage cleared after 200, the "no answer then `GET /me`" rule, EOCD check on a truncated Blob. Playwright on the mock stack with dev login: export downloads and opens; delete ends on the deleted page; signing in again shows an empty account. axe on the three pages. |
| 4a | **Export core** | Identity `Account/ExportService.cs`, `ZipPump.cs`, `ExportHtml.cs` (encoder only), `ExportLimiter.cs`, `AccountEndpoints.cs` (export route only); SharedKernel `Text/ExportText.cs`; Identity and Courses exporters; `AccountExportTests.cs`; table-classification test in IntegrationTests | The ZIP streams on the real test server with sync IO refused; manifest last; hashes match; forced failure mid-stream gives an archive with no end record; 413 before any byte; each 429; 401; 403 for a foreign Origin and for cross-site Fetch Metadata; every discovered table is in exactly one of exported or excluded-with-reason; no key-ring row, session id, ticket hash or idempotency hash in the ZIP. |
| 4b | **Module exporters**, one per module | each module's own `Application/AccountExporter.cs` and its own test file: Lectures, Transcript, Ai, Syllabus, Docs | Per module: two users with overlapping data, the other user's canaries never appear; a recording lecture is exported up to the snapshot; `reserved` usage rows absent; purged syllabus text shown as removed. The maximal seed validates against the schemas. |
| 4c | **HTML pages** | Identity `Account/ExportPages.cs`, hostile-text fixtures | Canaries with `<script>`, `javascript:`, bidi controls and `../../x` titles: encoded, CSP meta first, generated names only, no link that is not relative. |
| 5 | **QA and reviews** | none of the above | `qa-engineer` on the seed; security and UX review by the senior who did not build each part; measured export size and time for the seed recorded (replaces the 5-15 MB guess). |

**Parallel without sharing a file:** after slice 1, {2a, 2b} by one senior, 4a by the other, 3 by whoever is free. 4b's five exporters are disjoint from each other and can be split (Courses and Docs are the simplest; none is junior work without review). 2a must merge before 2b's sweep rewrite. 4a touches `AccountEndpoints.cs` after 2b: either land 2b first or have slice 1 create one endpoint file per route. `DeletionAndExportSweepTests.cs` is edited by 2a, 2b and (the 405 probe) 4a: strictly in that order, one owner at a time.

**Rough size [A]:** seam 0.5 day; 2a 1.5; 2b 3; web 3; 4a 3; 4b 4; 4c 2; QA 3.

**Riskiest points, in order:**
1. The erasure transaction against live writers: lock order (user row first, then the cascade) and retry. DXB-02 says the Docs deadlock is real. Prove with forced races, not reasoning.
2. Slice 2a changes evidence tables that have append-only triggers and up to seven tests that encode today's behaviour. A wrong migration fails at start-up on deploy. Test it against a database with orphan rows before it merges.
3. Completeness over time: every later table must cascade, join a participant, or be allow-listed with a reason. The discovery sweep through the endpoint and the classification test are the controls; neither may be weakened to pass.
4. Streaming through the web proxy: the 30 s silence limit and how an upstream abort looks to the browser are unproven. One Playwright run against the containerised web and API (not the test server) must cover a large seeded export and a forced mid-stream abort.
5. HTML built from student and AI text.
6. One connection for the whole snapshot: an exporter that opens a second reader inside a loop throws at run time. The per-module tests must run on a seed with more than one lecture and syllabus.

**Not verified here:** no repo test or build was run; Google's support for forced re-authentication; the Next proxy's behaviour on an upstream abort; the deferred-FK and trigger designs under race; `SetDbConnection`-style sharing was not tried (the plan uses raw commands on the transaction instead); the database role in Azure (the purge functions need DELETE on the evidence tables; fine while the app connects as the owner, `M006_LecturesIntegrity.cs:16-17` flags a non-owner role as a future item).
