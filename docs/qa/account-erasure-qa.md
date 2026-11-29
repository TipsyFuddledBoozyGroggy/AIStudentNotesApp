# account.v1 (erasure half and web): independent QA

**Date:** 2026-11-29. **Tester:** qa-engineer (did not build or review this). **Base:** `main` at `90544c5` plus the uncommitted working tree (61 `git status --short` entries before and after my work; I changed no product file, test or git state).
**Scope:** `GET /me/data-controls`, `POST /me/erasure`, the `/settings` page and the public `/deleted` page. `POST /me/export` is a 501 placeholder by design. Mock providers only, synthetic users only. This clears no release gate.

## 1. Verdict

**PASS WITH ISSUES** for the erasure half and the web.

- All suites green (3101 .NET, 3716 web). Playwright: every account test passes except the download test, which fails only on the expected 501 and shows the honest "did not finish" line.
- No break attempt found a half-done delete, a wrong status, a leaked identifier or a cross-user effect.
- The issues are not product defects in the erasure path: the new Playwright spec is in no CI shard (so CI would reject it), and its download test cannot pass until the export slice exists. Two low observations in section 7.

## 2. Fix verdicts (read from code and tests; the suites in section 3 ran them)

| Finding | Verdict |
|---|---|
| AER-01 | FIXED. `AccountErasureFaultTests` has the 15 s deadline test (holders keep each attempt ~3.6 s, asserts 409, 14 to 17.5 s, "15-second deadline" log, nothing deleted, retry 200), the aborted-request test (transaction gone under 1.5 s), and both commit-unknown variants. All 5 pass. |
| AER-02 | FIXED. `IsDefinitiveRefusal` (`ErasureService.cs:188`) counts only an ERROR-severity answer outside classes 08, 57P0x, XX; everything else goes to the read-back. Test "connection ended before answered" gives 409 with no unhandled exception. |
| AER-03 | FIXED. `ct.ThrowIfCancellationRequested()` before `CommitAsync` (`:170`), so a pre-commit abort takes the warning path. |
| AER-05 | FIXED. `AudioTicketService.cs` catches `Exception ex when PgErrors.IsForeignKeyViolation(ex)` with the comment saying why. |
| AER-08 | FIXED. M011 no longer creates `ix_consent_records_user_id`; comment points at the existing M005 index. |
| AER-11 | FIXED. `Every_table_with_a_user_id_has_a_foreign_key_path_...` walks the catalog (requires 30 or more tables, empty allow-list, control on the five evidence tables). Passes. |
| AER-12 | FIXED. App-path check now asserts `DbUpdateException` with SQLSTATE 23503; direct-insert loop plus a consent record and event commit test cover all 5 tables; the other lecture-start order is a repo test (`A_lecture_start_that_queues_behind_the_erasure_...`); the deadlock test accepts 40P01 for the holder. |
| AWR-01 | FIXED. Keep my account has `aria-describedby` on the sheet h1, body and "can't be undone" paragraphs (`SettingsPage.tsx:607-613`). Real screen reader not run. |
| AWR-02 | FIXED. `otherAccount` note on step 1 ("You signed in as a different account. Nothing was deleted."), included in Keep's description. |
| AWR-03 | FIXED. `runErasure` returns `unconfirmed` unless `GET /me` is the same user id (`accountFlow.ts:119`); `confirm()` resets `unanswered` only after the id matches (`SettingsPage.tsx:432-443`). |
| AWR-05 | FIXED as agreed. Contract text names `cc.courseDraft.v1` and says `cc.mockdb.*` is not product data (`API_CONTRACTS_ACCOUNT.md:116`), with a comment in `clearDeviceData`. |
| AWR-06 | FIXED. `E.problems.signedOut` is now "Please sign in again." with no "Nothing was deleted." |
| AWR-07 | FIXED. `say()` announces only where focus stays; `showAndFocus()` and `showBlocked()` rely on focus alone. Spoken output not verified (needs a screen reader). |
| AWR-09 | FIXED. After 5 s of busy a "Still working. Keep this page open." line shows and is announced once. |
| AWR-10 | FIXED. `markErased()` after the clear; `DeletedPage` reads the one-shot marker via `takeErased()`; without it signed-out shows only the safe line and an API error redirects to /signin. Playwright "claims no delete to someone who only opened the address" passes. |
| AWR-11(a) | FIXED. `CourseDelete.tsx` link text is `SETTINGS_COPY.section` ("Your data"). |

## 3. Suites (exact)

| Command | Result |
|---|---|
| `docker stop aistudentnotesapp-api-1` (it was already stopped; exited 3 weeks ago), then the `docs/DEVELOPMENT.md` SDK-container command: `dotnet test Tether.slnx` | **3101 passed, 0 failed, 0 skipped.** Docs 74, Ai 333, DocReader 133, Contract 1029, Architecture 38, Syllabus 593, Integration 901 (2 m 7 s) |
| `npx tsc --noEmit -p .` (src/web) | exit 0, no output |
| `npx eslint .` | exit 0: 0 errors, 1 warning (`e2e/lecture.spec.ts:65:40 '_label' unused`; the file is unchanged from HEAD) |
| `npx vitest run` | **77 files, 3716 tests passed, 0 failed** |

Before the browser run: `docker compose -f docker-compose.yml -f docker-compose.dev.yml up -d --force-recreate api` (API healthy on :5080 with the new code and migrations M011, S004 applied to the dev database), then `npm run dev:real` in `src/web` (:3000).

## 4. Playwright (real stack, `playwright.reuse.config.ts --workers=1`)

`npx playwright test -c playwright.reuse.config.ts --workers=1 e2e/account.spec.ts`: 3 passed, 1 failed (expected).

| Test | Result |
|---|---|
| Settings reached from Preferences > Account; axe; a copy downloads as a ZIP | **FAILED, EXPECTED.** Times out at line 110 waiting for the download event (60 s). The API answers 501 for `POST /me/export` (I confirmed it by curl) and the page shows "The download did not finish. Nothing was changed. Try again." Steps before the click (navigation, axe) passed. Everything after line 110 (ZIP contents) was NOT run |
| While a lecture is live, Delete everything is replaced by "Stop your lecture first." and no sign-in starts | PASS (2.6 s) |
| Delete everything: Keep keeps; delete clears the device, lands on /deleted; signing in again is a new, empty account | PASS (5.4 s) |
| Signed out: /deleted is public, claims no delete, Settings needs sign-in | PASS (1.4 s) |

`e2e/signin.spec.ts e2e/delete.spec.ts e2e/courses.spec.ts`: **20 passed, 1 skipped, 0 failed** (26.2 s). The skip is `signin.spec.ts:34` "callback through the web proxy ... bogus state", skipped by the spec itself (not investigated; it was skipped before this change as far as I can tell, unverified).

## 5. Break attempts on the local stack (curl and Node `fetch` through `:3000/api/v1`, dev login, synthetic `qa-*@dev.local` users)

The erasure bucket is 3 per minute per user, so I waited 62 s between batches.

| # | Sent | Came back |
|---|---|---|
| 1 | POST /me/erasure, valid body, no Origin | 403 `csrf_failed`, `cache-control: no-store` |
| 2 | Origin `http://evil.example` | 403 `csrf_failed` |
| 3 | Origin `null` | 403 `csrf_failed` |
| 4 | Content-Type `text/plain` | 415 `unsupported_media_type` |
| 5 | 2 KB body (valid member plus padding) | 413 `payload_too_large` |
| 6 | 70 KB body | 413 `payload_too_large` |
| 7 | Bad bodies: `{}`; `deleteEverything:false`; `"true"` as a string; unknown member; duplicate member; `not json`; empty body | each 400 `validation_failed` (7 of 7) |
| 8 | A fourth erasure request inside one minute | 429 `rate_limited`. The account was never touched by 1 to 8 (`GET /me` 200 after) |
| 9 | GET, PUT, DELETE, PATCH on /me/erasure (signed in) | 405 each |
| 10 | Anonymous POST /me/erasure; anonymous GET /me/data-controls | 401; 401 |
| 11 | POST /me/export `{}` | 501 `not_implemented` (expected) |
| 12 | Stale session: set `identity.sessions.created_at` for my own test user to 601 s ago by SQL (no clock change possible in the container) | data-controls `fresh:false, secondsLeft:0`; erasure 403 `reauth_required`; user row still there. At 590 s: `fresh:true, secondsLeft:9`. At 599 s: erasure 200 `{"state":"deleted"}`, user and course gone |
| 13 | Live lecture Active, fresh | data-controls shows `liveLecture`; erasure 409 `invalid_state` |
| 14 | Active, stale (700 s) | 409 `invalid_state` (live check wins over 403) |
| 15 | Paused, stale; then Paused, fresh (after waiting out the bucket) | 409 `invalid_state` both; lecture and user rows intact (count 1 and 1) |
| 16 | Stopped the lecture, opened a second login session, fired two erasures from two curls | 200 `deleted` plus cookie expired; the second got 401 (the first had already deleted the session, a correct pipeline answer). All of the user's rows 0 (users, courses, lectures, audit_events, consent_records, consent_events, sessions); both cookies 401 afterwards |
| 17 | Tighter race: 4 and 4 logins of one user, 4 erasures in one `Promise.all` (Node) | run 1: 200, 200, 429, 401; run 2: 200, 429, 200, 200. Several 200s for one account: as designed (the later ones find no row, answer 200). The 429 is the 3 per minute per-user bucket, not a fault. Both accounts gone |
| 18 | Signed in again with the erased email | New id (`01a22744-...` instead of `01a22742-...`), `courses: []`, the old cookie 401 |
| 19 | Bystander digest: bystander user E (course, stopped lecture), plus the existing alice and bob (160 and 3 courses) before and after steps 12 to 18, md5 of `to_jsonb` rows in users, courses, lecture sessions, consent records and events, audit events, syllabi, decision audit | **identical** (`diff` empty); E's `data-controls` still 200 |
| 20 | API log (`docker logs`, 46 lines, whole container run including the Playwright runs) | Six `account.erasure.completed` lines with attempts, ms, session count, lecture and syllabus counts and `subjectHmac` only. Zero hits for `@dev`, `qa-`, `Qa-`, `alice`, `bob@`, the lecture, course and stale-course titles, and the user id prefixes `01a22742`, `01a22744`, `01a2273f`. No `account.erasure.unknown` or `.failed` lines |

Cleanup: my synthetic users were erased through the endpoint (0 `qa-%` rows left). Alice, bob and the `e2e-*` users were left alone.

## 6. Defects

| ID | Severity | Repro | Expected | Actual |
|---|---|---|---|---|
| QA-AE-01 | LOW (CI) | `grep -n "account.spec" .github/workflows/ci.yml` | Per the playbook, every spec under `e2e/` is named in exactly one shard of the e2e-real job | `e2e/account.spec.ts` is in no shard (AWR-13 still open). Pushed as is, the shard check would fail. Adding it before the export slice puts a test in CI that cannot pass (its download case) |
| QA-AE-02 | LOW (test) | Run `e2e/account.spec.ts` | The download test either passes or is marked as waiting for the export slice | It fails on the 501 with a 60 s timeout, so the spec is red until export is built, and its ZIP assertions (after line 110) have never run anywhere |
| QA-AE-03 | LOW (observation, cause not pinned) | Run `account.spec.ts` against the stack and read `docker logs` | No error-level log noise from an erase | After the first `account.erasure.completed` line the log has one `fail: DefaultHubDispatcher ... HubException: not_found` from `LectureHub.Join` (stack only, no identifier). Likely a lecture page of the erased user's open tab rejoining the hub. Content-free, so privacy is fine, but it is an Error-level line caused by a normal delete |

No CRITICAL, HIGH or MEDIUM defect.

## 7. Done, not done, risks

- **Done:** every listed fix verified; full .NET suite, tsc, eslint, vitest; account, signin, delete and courses Playwright specs; the break list in section 5 apart from the items below.
- **Not done / unverified:** the 10-minute window was tested by editing `created_at` by SQL on synthetic users, not by waiting 10 minutes or changing the clock. Two-tab race: the tight Node runs reached the lock (several 200s) but I did not prove which request held the lock first. A backend killed between the commit record and its answer (repo tests cover it with a fault participant). The export (not built). Real screen reader, phone, real Google sign-in (dev login only). The skipped `signin.spec.ts:34`. The ZIP half of the download test.
- **Risks:** (1) shipping the page before the export gives a delete button next to a download that always fails (AER-06, already in LD-2026-11-29 (13)). (2) Dev stack: I recreated the API container (it was a 3-week-old stopped container) so the dev database now has M011 and S004 applied; `docker compose up` also restarted `cc-postgres-dev` (data volume kept). I stopped the API container and the web server afterwards; Postgres is up, as before. (3) Nothing here clears any release gate.
- **Files touched:** `docs/qa/account-erasure-qa.md` (this file). Scratch files only under the session scratchpad. No product code, test, commit, push, Azure or GitHub action.
