# API contract account.v1: download a copy of your data, delete everything

**Status: FROZEN 2026-11-29 (Lead, LD-2026-11-29).** Source: ADR-021 (`docs/architecture/account-export-delete.md`) as accepted with
the PO's answers PO-20cl, revised by both seniors' independent checks (`docs/architecture/proposals/account-export-delete-opus.md`,
`account-export-delete-fable.md`), then corrected after their blocking checks of this text (`account-export-delete-opus-critique.md`,
`account-export-delete-fable-critique.md`). Where this document and ADR-021 disagree, this document wins. Schemas and fixtures:
`src/shared/contracts/account.v1/`; where a schema and this document disagree, the schema is the bug. Changes inside v1 are additive
only. Mock providers only: nothing here authorises real data, a deployment or a gate change. Every student-facing string is DRAFT
(PO-20by, PO-20cl).

## 1. Conventions

- Base path `/api/v1`. Session cookie (ADR-016). Errors are the existing ProblemDetails with a stable `code` and the fixed `detail` for
  that code (`docs/API_CONTRACTS_P2.md` section 2, `docs/API_CONTRACTS_AUTH.md` section 1).
- No route takes a user id. The account is always the one behind the session cookie, and every query filters on that id.
- **Check order** (the host pipeline, `src/api/src/Tether.Host/Program.cs`, then the route; a test pins it):
  1. unsafe methods: allow-listed `Origin`, else `403 csrf_failed`;
  2. rate buckets (section 5), else `429 rate_limited` with `Retry-After` in seconds;
  3. a valid session, else `401 unauthenticated`;
  4. `POST /me/export` only: `Sec-Fetch-Site`, when present, appears once and is `same-origin` or `none`, else `403 csrf_failed`
     (the syllabus export rule);
  5. `Content-Type: application/json`, else `415 unsupported_media_type`;
  6. body at most 1 KB, else `413 payload_too_large` (the same code when Kestrel's 64 KB request cap answers first);
  7. strict body (unknown or duplicate members, wrong types), else `400 validation_failed`;
  8. the route's own checks, in the order given in sections 3 and 4.
- Both POST routes read their body themselves with the counted JSON reader (Docs' `JsonBody`, moved to SharedKernel), never by
  framework binding, so only the codes of section 6 can come back. A read that times out is `400 validation_failed`.
- Every response carries the API's standard headers (`Cache-Control: no-store`, `X-Content-Type-Options: nosniff`,
  `Referrer-Policy: no-referrer`).
- No response body, header or log line of these routes carries an email address, a display name, a Google subject, a course or
  lecture title, any student or AI text, or a user id, except inside the ZIP body itself.

## 2. Routes

| Method | Path | Request | Buckets | Success | Errors |
|---|---|---|---|---|---|
| GET | `/me/data-controls` | none | general read | 200 `account-data-controls` | 401, 429 |
| POST | `/me/export` | `account-export-request` | `account-export` | 200 `application/zip`, streamed (section 4) | 400, 401, 403 `csrf_failed`, 413 `payload_too_large`, 413 `export_too_large`, 415, 429 |
| POST | `/me/erasure` | `account-erasure-request` | `account-erasure` | 200 `account-erasure-response`; the session cookie is expired in the response | 400, 401, 403 `csrf_failed`, 403 `reauth_required`, 409 `invalid_state`, 409 `concurrency_conflict`, 413 `payload_too_large`, 415, 429 |

Another method on `/me/export` or `/me/erasure` is `405 method_not_allowed` for a signed-in caller with an allowed Origin. An
anonymous caller gets `401` (the fallback policy, auth.v1), and an unsafe method with a foreign Origin gets `403 csrf_failed` first.

```
account-data-controls:
  { "recentSignIn": { "fresh": boolean, "secondsLeft": integer 0..600, "windowSeconds": 600 },
    "liveLecture": { "sessionId": uuid } | null,
    "googleCopiesPossible": false }
account-export-request:   { }                                             (no members)
account-erasure-request:  { "confirm": { "deleteEverything": true } }     (const true; anything else is 400)
account-erasure-response: { "state": "deleted" }
```

- `recentSignIn.fresh` is true when the login session behind the request was created at most 600 seconds ago by the server clock
  (`identity.sessions.created_at`, which the sliding refresh never changes; auth.v1 section 6). `secondsLeft` is 600 minus that age,
  floored at 0; it is 0 when `fresh` is false. The client counts down from `secondsLeft` and never compares clocks.
- `liveLecture` is the caller's lecture in state Active or Paused, if any (the lecture page is `/lectures/{sessionId}`).
- `googleCopiesPossible` is the constant `false` until a real Google export ships. It drives the conditional "What stays" line.

## 3. Erasure: `POST /me/erasure`

**Route checks, in this order, nothing written on failure:** (a) a lecture of the user is Active or Paused: `409 invalid_state`
(the web says "Stop the lecture first"); (b) the login session is older than 600 seconds: `403 reauth_required`. The live check comes
first because a new sign-in revokes the current login session, which closes that login's audio socket and would cut a recording.

**One transaction, in the request,** at `READ COMMITTED` (so each purge statement sees every evidence row committed before it), with
`SET LOCAL lock_timeout = '2s'` on each attempt and one deadline of 15 seconds for all attempts together, commit included. The
transaction also ends when the request is aborted. So the server has committed or abandoned the delete within 15 seconds of the request.
1. `SELECT ... FROM identity.users WHERE id = @u FOR UPDATE`. No row (a second tab lost the race): answer `200` and expire the cookie.
2. Each erasure participant's prepare step, under that lock: Lectures re-checks (a) and rolls back with `409 invalid_state` if it now
   fails; Lectures and Syllabus read the lecture and syllabus ids they will need after commit; Identity reads the login-session ids.
3. `DELETE FROM identity.users WHERE id = @u`. The cascade removes login sessions, courses, lectures and every child, transcript, AI
   revisions, recaps, notes, `ai.ai_usage`, syllabi and every child, Demo Docs, export attempts and the docs audit.
4. Each participant's purge step: `lectures.purge_evidence(@u)`, then `syllabus.purge_evidence(@u)`.
5. Commit. On deadlock, serialization failure or lock timeout: roll back and retry, at most 4 retries with jitter and within the
   deadline, then `409 concurrency_conflict`. Nothing was deleted, the session is still valid, and a retry is safe. A foreign-key
   failure at commit is not expected at `READ COMMITTED`: it is logged as a content-free error, answered `409 concurrency_conflict`
   (nothing was deleted) and not retried. If COMMIT gets no answer, the server reads the user row back: gone means `200`, present
   means `409 concurrency_conflict`; if it still cannot tell, it answers the host's `500 internal_error`, which the web treats as no
   answer (section 3, client rules). (Recorded 2026-11-29 at build.)

**Evidence guard.** The five content-free evidence tables (`lectures.consent_records`, `consent_events`, `audit_events`;
`syllabus.decision_audit`, `creation_counters`) get `FOREIGN KEY (user_id) REFERENCES identity.users (id) DEFERRABLE INITIALLY
DEFERRED` with no cascade. Evidence still survives a lecture or course delete (PO-20aw), because the user row stays. An evidence row
written for an erased user fails at its commit; a user delete that skips the purge fails at commit, so erasure is all or nothing. Each
module's migration first deletes, under the purge switch, evidence rows whose user no longer exists (left by earlier raw-SQL user
deletes; PO-20aw says they go with the account), then adds the constraint validated. Migrations run at start-up, so this is tested on
a database seeded with such orphan rows. Tests that delete a user by raw SQL run the delete and both purges in one transaction.

**After commit, best effort, never throws, and writes nothing to the database:** the revocation observers for every collected
login-session id (hub and audio connections on every device close with 4401); AI scope cut-offs for the user's lectures and syllabi;
syllabus job cancellation; abort of an export of this user in flight; one content-free log line `account.erasure.completed` with
counts, duration and `subjectHmac` (HMAC-SHA256 under the derived key `erasure-ledger.v1` of the old user id, never the id itself;
the label is versioned like every other derived-key label; the input is the id as lower-case hyphenated text in UTF-8 and the
output lower-case hex; corrected 2026-11-29 at build). It can be recomputed only with the same `Security:RootSecret`; the restore step
that uses it is written with the operator script of PO-20cl (4). The
`subjectHmac` serves only to re-erase an account after a database restore; it plays no part in sign-in.

**Afterwards:** nothing about the account is left in Tether's database. Rows may remain only in `ai.global_spend` (the monthly total,
no user in it), `identity.oauth_states` (sign-ins in flight, no user link) and `identity.data_protection_keys` (the cookie key ring,
shared, never touched). A later Google sign-in with the same account creates a new, empty account with a new id (PO-20cl 2). Nothing in
the student's Google account is touched and no outbound request is made (PO-15c).

**Not removed by this route, and no text may say otherwise:** the invite-list entry (configuration; the PO removes it by hand, and
must do so only after the student has deleted, or the student can no longer sign in to delete); database backups for up to 7 days;
application logs for up to 30 days (content-free); files the student downloaded; browser storage on other devices.

**Client rules (normative for the web):**
- The page decides what to show from `GET /me/data-controls`, never from the URL.
- While `liveLecture` is not null, the Delete button is replaced by "Stop your lecture first." with a link, and no sign-in is started.
- "Sign in with Google again to continue" (PO-20cl 1) is the ordinary auth.v1 sign-in, purpose `signin`; auth.v1 does not change.
  Before leaving, the web stores the return path `/settings?step=confirm` (auth.v1 section 4) and the current user id. On return it
  opens the confirm step only if `GET /me` gives the same user id and `recentSignIn.fresh` is true; otherwise it shows step 1. Where
  `GET /auth/methods` reports Google off and dev login on (Development only), the same button calls dev login for the current account.
- After `200`: clear every Tether key in `localStorage` and `sessionStorage` (the `tether.*` prefix and the older key
  `cc.courseDraft.v1`, the course-form draft; `cc.mockdb.*` is the mock layer's store, not product data), then show the public
  deleted page. (Corrected 2026-11-29 during the web build and its review: the first text named only `tether.*`.)
- A network error, a timeout and any 5xx (the web proxy answers a plain-text 500 after 30 seconds of upstream silence) all count as
  "no answer". After no answer, wait until 20 seconds have passed since the request was sent, then call `GET /me` once: `401` means the
  account was deleted (show the deleted page); `200` means nothing was deleted. If that call also gets no answer, show a "could not
  confirm" line (a new DRAFT line; corrected 2026-11-29: the first text pointed at a line in `deleteFlow.ts` that does not exist),
  never "nothing was deleted". A `401` to the erasure request itself
  on a first attempt, with no unanswered attempt before it, means signed out, never deleted.

## 4. Export: `POST /me/export`

- **Before the first byte:** the per-user limits (section 5), then a size pre-check inside the snapshot: more than 100 MiB
  (104,857,600 bytes) of stored text in total, or a lecture with more than 20,000 transcript rows, is `413 export_too_large` and nothing
  is streamed. The pre-check answers within 10 seconds, and the first byte follows within 10 seconds of it. (MiB recorded 2026-11-29.)
- **Memory:** an export at the caps runs inside the API's memory limit (512 MiB today) next to live lectures. No file is built as
  one string; JSON and HTML are written into the entry as they are produced, and long lists are read in pages. The pre-check also
  counts the rows that no cap above covers (audit, consent and usage records) and refuses with `413 export_too_large` above a limit
  the build sets and tests. (Added 2026-11-29 after the export review, AXR-01.) The build sets 50,000 records rows and 2,000
  lectures plus syllabi; config may only lower them. Measured at all caps in a 512 MiB / 0.25 CPU container: peak working set
  279 MiB, about 55 s, ZIP 172 MiB (`AccountExportCapsTests`, opt-in).
- **Headers:** `200`, `Content-Type: application/zip`, `Content-Disposition: attachment; filename="tether-data-YYYY-MM-DD.zip"` (UTC
  date, no other variable part), no `Content-Length`.
- **Body:** a ZIP built on the fly from one `REPEATABLE READ, READ ONLY` snapshot. Nothing is written to disk or to any store. The
  server flushes after every entry and never leaves more than 10 seconds between flushes (the web proxy drops an upstream that is
  silent for 30 seconds).
- **After the first byte the status cannot change.** On any failure, or after 120 seconds, the server aborts the connection without
  writing the ZIP end record. A complete archive has `manifest.json` (format `tether.export.v1`, `generatedAt`, counts per kind, path,
  size and SHA-256 per file, `"complete": true`) as its last entry, then the central directory, and no archive comment.
- **Client rule:** the download is complete only if the fetch resolved **and** the last 22 bytes of the Blob start with
  `50 4B 05 06`. Otherwise the web says "The download did not finish. Nothing was changed. Try again."
- **Layout** (`tether.export.v1`): `README.txt`; `index.html`; `courses/cNN-<slug>/lNNN-<date>-<slug>.html`;
  `courses/cNN-<slug>/syllabus-N.html`; `records.html`; `data/account.json`; `data/courses.json`; `data/lectures/<sessionId>.json`;
  `data/syllabi/<syllabusId>.json`; `data/records.json`; `manifest.json`. Every name is generated; a slug matches `[a-z0-9-]{0,40}`
  and is never a raw title.
- **HTML:** every string HTML-encoded on the server, with control and bidi format characters removed; the first element of `<head>`
  is `<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'">`; no script, no external
  resource, no generated link except relative links between pages; URLs inside text stay plain text. Every AI-made item is labelled
  "made by AI from your transcript". (Corrected 2026-11-29 after the export review, AXR-02.)
  - The label applies only to items an AI provider made: a Quick recap of kind `Extractive` is transcript lines copied without AI,
    and says so instead.
  - Each syllabus item carries its own origin line: found by the AI in the syllabus; found by the Demo extractor (a stand-in, not
    a language model); entered by you; or found, then edited by you.
  - Mock output on lecture pages is described the same way as on syllabus pages.
  - All these lines are DRAFT.
- **Included:** as ADR-021 section 3.1, plus `account.json` carries the sign-in provider and `schoolOrWorkAccount` (the stored
  `hosted_domain_present` flag). AI usage leaves out rows with `outcome = 'reserved'`. `records.json` also carries the syllabus
  decision audit, and every consent record and event, including those of lectures and syllabi already deleted (the evidence PO-20aw
  keeps). (Recorded 2026-11-29 at build.)
- **Before the first byte** a failure, a pre-check over 10 seconds included, answers `500 internal_error`; only after the first
  byte is the connection cut. (Lead ruling 2026-11-29 at build.)
- **Excluded,** listed in plain words in `README.txt`: as ADR-021 section 3.1, plus `identity.oauth_states`,
  `identity.data_protection_keys`, and drafts or settings kept only in a browser. The ZIP never contains a login-session id, ticket hash,
  idempotency hash, cookie, key-ring entry or another user's id. An architecture test fails unless every table is either exported or
  excluded with a reason.
- An erasure of the same user aborts an export in flight.

## 5. Limits

Defaults, configurable under `RateLimiting:`. Each bucket is separate from the general read, write and consent-reversal buckets, so
neither route can use up a lecture's Pause or Stop (ADR-019b).

| Bucket | Route | Default |
|---|---|---|
| general read | `GET /me/data-controls` | the existing per-user read bucket |
| `account-export` | `POST /me/export` | 2 per minute per user (`AccountExportPermitPerMinute`); in-process, reset on restart: 1 in flight per user, 2 in flight in total (`AccountExportInFlightTotal`), 5 per rolling hour per user (`AccountExportPerHour`) |
| `account-erasure` | `POST /me/erasure` | 3 per minute per user (`AccountErasurePermitPerMinute`) |

## 6. Problem codes

The closed set for these routes. The existing codes are the host's own (`src/api/src/Tether.SharedKernel/Http/ApiProblem.cs`), with
their texts as written there today; the two new codes are marked.

| code | HTTP | detail |
|---|---|---|
| `validation_failed` | 400 | "The request was invalid." |
| `unauthenticated` | 401 | "Please sign in." |
| `csrf_failed` | 403 | "Request origin was not accepted." |
| `reauth_required` (new) | 403 | "Sign in again to continue." |
| `method_not_allowed` | 405 | "Method not allowed." |
| `invalid_state` | 409 | the host's existing `InvalidStateText` |
| `concurrency_conflict` | 409 | "The resource was changed by another request." |
| `payload_too_large` | 413 | "The request body is too large." |
| `export_too_large` (new) | 413 | "Your data is too large to download in one file." |
| `unsupported_media_type` | 415 | "Unsupported media type." |
| `rate_limited` | 429 | "Too many requests. Please slow down." (with `Retry-After`) |
| `internal_error` | 500 | the host's existing text; erasure, when the outcome of COMMIT cannot be read back (section 3); export, a failure before the first byte (section 4) |

Between build slices only, `POST /me/export` answers `501 not_implemented` (outside this set). That state is never deployed: the
account pages ship only together with the export (LD-2026-11-29 (13); review finding AER-06).

## 7. Schemas: `src/shared/contracts/account.v1/`

Draft 2020-12, `$id` `https://schemas.tether.invalid/account.v1/{name}.schema.json`, `additionalProperties: false` on every object.

```
README.md
account-common.schema.json          $defs: uuid, instant, count
account-problem.schema.json         closed code enum of section 6
account-data-controls.schema.json   GET  /me/data-controls (200)
account-export-request.schema.json  POST /me/export (body)
account-erasure-request.schema.json POST /me/erasure (body)
account-erasure-response.schema.json POST /me/erasure (200)
export-manifest.schema.json         manifest.json
export-account.schema.json          data/account.json
export-courses.schema.json          data/courses.json
export-lecture.schema.json          data/lectures/<id>.json: one member per module (lecture, consent, transcript, ai, docs)
export-syllabus.schema.json         data/syllabi/<id>.json: $ref syllabus.v1 syllabus-export, plus canonicalText | canonicalTextRemovedAt, audit
export-records.schema.json          data/records.json: lecture audit, AI usage, docs audit
fixtures/valid/  fixtures/invalid/  {schema}--{case}.json
```

Fixtures include a maximal export (one file per schema), and erasure bodies with `deleteEverything: false`, `"true"` as a string, an
extra member and an empty object. Tests: `src/api/tests/Tether.ContractTests/AccountContractTests.cs`. A maximal seeded export must
validate file by file, and its manifest hashes must match.

## 8. Tests that gate this contract

The full lists are in the build plan (ADR-021 section 8, the two senior proposals, section 5). These cannot be weakened to pass:
- **Erasure sweep through the endpoint, not raw SQL.** It discovers every table in every schema (with `docs`), on a fixture with a
  Demo Doc. It finds nothing that mentions the user: by id and canaries as today, AND by an exact, parameterised match on the email,
  the display name and the external subject (the regex-only needles cannot carry them). Rows may remain only in the three tables named
  in section 3, and none mentions the user. The other user's rows are identical before and after.
- **Races:** a lecture start during erasure ends in 409 with nothing deleted. A late evidence write after commit fails and leaves no
  row. A user delete without the purge fails at commit. A forced deadlock retries and ends in 200 or 409, never half done. A lock held
  past the deadline ends in 409 within 15 seconds.
- **Migration:** succeeds on a database with orphan evidence rows and removes them.
- **Export classification:** every table is exported or excluded with a reason. The ZIP streams on the test server with synchronous
  IO refused.
