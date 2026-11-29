# Account export (account.v1, export half): independent security and UX review

**Date:** 2026-11-29. **Reviewer:** senior-engineer-fable (did not build this). **Builder:** senior-engineer-opus.
**Scope:** `git diff 0782b89..76f39b6` on branch `feat/account-export-delete` (commits `f2e2ac1` and `76f39b6`), tree clean. Under
`src/api/`, `src/shared/contracts/account.v1/` and `docs/API_CONTRACTS_ACCOUNT.md`. Not reviewed: `src/web/` (only the removed
`fixme` line was read), Playwright, anything deployed.
**Rules checked against:** `docs/API_CONTRACTS_ACCOUNT.md` (FROZEN, with dated corrections) sections 1, 2, 4, 5, 6, 7, 8; ADR-021
section 3; `docs/DECISIONS.md` LD-2026-11-29; `CLAUDE.md` invariants 1 and 5. Mock providers and synthetic data only. Nothing here
clears a release gate. No product code or test was changed by this review.

## 1. Verdict

**SHIP AFTER FIXES.** No CRITICAL or HIGH finding, so committing and pushing is not blocked. Two MEDIUM must be closed before any
deployment: AXR-01 (the size pre-check does not bound what one export holds in memory on the 0.5 GiB single replica) and AXR-02 (the
pages say "made by AI" or "found by the extractor" about things that were not). Eleven LOW.

I found no query that can return another user's row, no secret in the archive, no way to get markup or a non-generated link into a
page, no synchronous write on the response, and no path that keeps a limiter slot. The archive is correct: the manifest is last, its
hashes match, there is no comment, and a cut export has no end record.

## 2. What was run

| Run | Result |
|---|---|
| Full .NET suite, SDK container, compose Postgres, dev API container stopped, nothing else running (`dotnet test Tether.slnx`, as `docs/DEVELOPMENT.md`) | **3,198 passed, 0 failed, 0 skipped.** Docs 74, Ai 333, DocReader 133, Contract 1,095, Architecture 38, Syllabus 593, Integration 932 (1 m 51 s). Same as the builder's count |
| The same suite a second time (flake check), with `TETHER_EXPORT_SAMPLE` set so the maximal-seed test wrote a fresh archive | **3,198 passed, 0 failed, 0 skipped** (Integration 1 m 52 s) |
| Fresh archive from the committed code, unzipped into a new empty scratch folder, read as text only | 13 entries, `manifest.json` last. All 12 listed files checked with `sha256sum` and `stat`: size and SHA-256 match. End record is the last 22 bytes, comment length 0. `unzip -t`: no errors. Entries use data descriptors, no extra fields |
| The Lead's sample archive, same treatment | Same layout. Its lecture page has two `<dl>` where the committed code gives one, so it was made just before the last edit. Read for wording only |
| Reviewer's scratch harness outside the repo (a console program that loads the built `Tether.Identity.dll` and calls `ExportPages`, `ExportLayout.Slug`, `ExportLayout.Bytes` and `ExportArchive` by reflection) | 36 hostile strings through every block kind, the page title and link text. 35 rendered with 0 markup, attribute or link problems; the 36th (an unpaired surrogate, which PostgreSQL cannot store) threw in `Slug`. One more crash on an extreme offset (both AXR-07). Memory and time per entry: section 8 |
| Catalog queries on the local dev database (read-only) | Column list of all 38 tables checked against the classification and the schema corrections. Index list checked against the pre-check queries (AXR-03) |

Not run: Playwright, the web suites, anything against Azure, the export on the real host under a memory limit (section 8 is the
renderer and archive alone), a slow or stalled client against Kestrel.

## 3. Findings

Severity per `docs/security/severity-policy.md`. Paths are under `src/api/src/` unless they start with `tests/` or `src/shared/`.

| ID | Severity | Where | Problem | Fix |
|---|---|---|---|---|
| AXR-01 | MEDIUM | `Modules/Identity/Tether.Identity/Account/ExportService.cs:62-77, 96-102, 113-130`; `ExportLayout.cs:69`; `Modules/Lectures/Tether.Lectures/Application/AccountExporter.cs:21-25, 94-130`; `Modules/Transcript/.../AccountExporter.cs:34-57`; `infra/main.bicep:423` | The pre-check counts text bytes in total and transcript rows per lecture. It does not bound what one export holds in memory. (a) `records.json` loads every lecture audit row, consent record, consent event, AI usage row, docs audit row and syllabus audit row of the account at once, and none of these rows is counted. Measured 840 bytes held per row before serialising; in a 512 MiB, 0.25 CPU container 150,000 rows peak at 418 MiB and 200,000 rows end in `OutOfMemoryException`. Lecture start is limited only by the write bucket (30 per minute) and Stop is exempt, so one invited account can write about 200,000 such rows in a day inside every rate limit. After that each of its export attempts (5 per hour, and the count resets on restart) drives the single API replica, which also carries everyone's live lecture, to its memory limit. (b) One unit may carry the whole 100 MiB. Each entry is held about five times over (rows, JSON string, string plus newline, bytes, then the same for HTML). Measured: a 20,000-row lecture with 19 MiB of text peaks at 394 MiB; with 38 MiB (well under the cap) it throws `OutOfMemoryException`. Not reachable with the replay source and the 3-hour cap today; reachable once a provider can write long finals. (c) The number of lectures is not bounded, so a large account is cut at 120 s on every attempt and never gets a 413 that says why | Pre-check: each module also reports the rows it will load and its largest unit; answer `413 export_too_large` above limits proven on the hosted size (suggested start: 8 MiB of stored text in one lecture or syllabus, 50,000 records rows, and a lecture count the budget can carry). This widens contract section 4, so it needs a dated Lead correction. Memory: write each JSON node straight into the entry stream with `Utf8JsonWriter` and an incremental hash instead of string, string, bytes; write HTML through a `StreamWriter`; drain the pump inside an entry when it passes about 1 MiB; write the records arrays in keyset pages. Test: one export at each limit under a GC heap hard limit equal to the hosted memory |
| AXR-02 | MEDIUM | `Modules/Syllabus/Tether.Syllabus/Application/AccountExporter.cs:82-84, 88-97`; `Modules/Ai/Tether.Ai/Application/AccountExporter.cs:97-106` | Wrong provenance on the readable pages (contract section 4 "Every AI-made item is labelled"; invariant 5). (a) The syllabus page has one sentence, "AI found these items" or "The Demo extractor found these items", above all items. Items the student added (`origin: student`, in the sample "Mine ...", whose JSON says "Entered by you.") and items the student edited sit under it unmarked. (b) Every Quick recap with text gets "made by AI from your transcript", including rows of kind `Extractive`: these are transcript lines copied by `CatchUpBuilder.Extractive` when AI was pending, unavailable or over budget, not AI output. (c) Lecture pages call mock output "made by AI" while the syllabus page calls the mock "a stand-in, not a language model". The JSON is right in all three cases. Rated MEDIUM rather than LOW because it is a frozen contract rule and a project invariant shown to students, and the builder's deviation 3 needs a ruling anyway | Syllabus: one line per item, "Found by AI in your syllabus", "Found by the Demo extractor in your syllabus" or "Added by you", plus "edited by you" when `edited` is true; reword the top sentence to match. Recaps: the AI label only when `recap.kind` is `Ai`; otherwise "Lines copied from your transcript (not made by AI)". Add the model as a labelled value under each AI label so a Demo result reads as one. Record the syllabus label text as a dated correction in contract section 4. Test each case |
| AXR-03 | LOW | `Modules/Transcript/.../AccountExporter.cs:21-23`; `Modules/Ai/.../AccountExporter.cs:24-27` | The pre-check filters `transcript.transcript_events` (twice), `ai.summary_revisions` and `ai.catch_ups` on `user_id` alone, and none has an index that starts with `user_id` (their keys start with `session_id`; the one `catch_ups` index on `user_id` is partial). Each export therefore scans every user's transcript and summaries. Harmless at POC size. As the tables grow the pre-check passes its 10 s and every export answers 500 | Add `(user_id, session_id)` indexes on the three tables, or measure per listed lecture through the existing `session_id` keys. Do it before open sign-up |
| AXR-04 | LOW | `Account/ExportService.cs:79-82, 91-93` | Listing the items runs after the 10 s pre-check window closes and before the flush-gap watchdog is armed. Only the 120 s budget covers it, so the time to the first byte is not bounded at 10 s, and the web proxy drops an upstream that is silent for 30 s | Keep the pre-check token until the headers are sent, or arm the watchdog before listing |
| AXR-05 | LOW | `Modules/Syllabus/.../AccountExporter.cs:20-23, 47-60, 131-137`; `Modules/Syllabus/.../SyllabusCore.cs:146-165, 180-185` | Deviation 1 is sound (section 4), but two claims are not pinned. The comment says every query has an explicit `user_id` condition; the four queries reused from `SyllabusCore` (`CountsAsync` three, alternatives one) have none and rely on the joined context's query filter plus an id that was already owner-scoped. No test shows that a syllabus read comes from the snapshot, or that the joined context's filter is bound to the exporting user (the two-user canary cannot tell, because the ids are already the caller's) | Test 1: commit a syllabus item from the probe's measure hook and assert it is not in the ZIP. Test 2: a context made by `JoinAsync` for user B returns nothing for user A's syllabus id through `CountsAsync`. Correct the comment |
| AXR-06 | LOW | `tests/Tether.IntegrationTests/AccountExportModuleTests.cs:392` (and `:387-388`) | The hostile-text test builds a hostile syllabus string and never uses it: the syllabus is seeded with the text "plain". No syllabus title, item title, note, snippet, calendar title or canonical text is hostile, so the syllabus page is not covered. The renderer itself is safe (my canaries, section 6); the gap is that a later change in that exporter would not be caught | Seed the syllabus with the hostile text (the API accepts pasted text; set the title, an item note and a calendar title by SQL as the lecture seed does) and assert on `syllabus-1.html` |
| AXR-07 | LOW | `Tether.SharedKernel/Text/ExportText.cs:38`; `Account/ExportLayout.cs:40`; `Modules/Ai/.../AccountExporter.cs:83, 104` | One unexpected stored value ends the whole export after the first byte, on every attempt, and the student only sees "The download did not finish". Found: `ExportText.Offset` throws above about 9.2e14 ms (harness: `long.MaxValue` gives `ArgumentOutOfRangeException`); `Slug` throws on an unpaired surrogate (cannot be stored in PostgreSQL, so not reachable); the AI page code assumes `bullets` is an array and `windowMinutes` an integer in stored jsonb. None is reachable with data the current writers produce | Clamp `Offset`; catch `ArgumentException` in `Slug` and return the empty slug; read AI jsonb with the tolerant helpers already used for `text`. A page that cannot be drawn should not cost the student the JSON |
| AXR-08 | LOW | `tests/Tether.IntegrationTests/AccountExportTests.cs:739-789` | Flake risk on a slow runner (both local runs passed). The timing class lowers the pre-check and the flush gap to 1 s for the real exporters too, cold, and asserts wall time (under 2.8 s, 3.5 to 7.5 s). In the budget test a lecture that takes over 1 s (400 ms probe delay plus about 11 queries) is cut as `flush_gap`, not `budget`, and the test fails | Warm up with one export first; lower only the clock under test (keep the others at contract values); assert the logged cause and a wide upper bound |
| AXR-09 | LOW | `tests/Tether.IntegrationTests/AccountExportTests.cs:673-698`; `AccountExportModuleTests.cs:251-258`; `AccountExportClassificationTests.cs:24-48` | Two test gaps. (a) The log canary runs an export with courses only, so the Lectures, Transcript, AI, Docs and Syllabus exporters (and the new EF path) are never under it. (b) "Exported" in the classification is a hand-kept list. For `lectures.session_events`, `syllabus.unclaimed_dates`, `syllabus.calendar_events`, `syllabus.item_alternatives` and `docs.audit_events` content, the maximal test checks that a row exists in the database, not that its value reaches the ZIP, so an exporter that stopped reading one would still pass | (a) Run the log canary on the maximal seed with per-module canaries. (b) In the maximal test assert one known value per exported table in the archive (state history length, an unclaimed date snippet, the calendar entry, the alternative dates) |
| AXR-10 | LOW | `Account/ExportLayout.cs:87-88` | README: "The folder data holds the same information as JSON files" is not true. The JSON holds more than the pages: every summary revision, key terms, Demo Doc contents, each AI use, model and prompt versions, the account details. The README also does not say that every time on the pages is UTC, not local time | "The folder data holds everything, including details the pages leave out (earlier summary versions, the text of your Demo Docs, each AI use)." Add "Times are in UTC, which may differ from your local time." DRAFT wording, PO approves |
| AXR-11 | LOW | `Account/ExportPages.cs:67-71`; `Modules/Ai/.../AccountExporter.cs:102-104, 128`; `Modules/Syllabus/.../AccountExporter.cs:81, 92-94`; `Modules/Docs/.../AccountExporter.cs:57-58`; `Account/ExportService.cs:197-216` | Page wording and structure (section 7 has the detail): raw values shown to the student (`office_hours`, `undecided`, `ready`, `rate_limited`); "1 time(s), 1500 tokens" with no word on what a token is; the AI label of each Quick recap sits before that recap's heading, so with heading navigation it is read as the end of the previous recap; no space between `[mm:ss]` and the line, so copied or spoken text runs together; nothing says the bracketed times point into the transcript; the account's name and email are on no page; records lines do not say which lecture or syllabus; an item with two possible dates reads "date not known" | Map the values to words as `StateWord` already does; "used 1 time" and "about N words of AI text" or a one-line explanation; put the label after the heading; add a space; one line under Notes ("Times in brackets are places in the transcript below"); a short "Your account" block on the index; group records by day or name the lecture date; show the alternatives |
| AXR-12 | LOW | `Account/ExportArchive.cs:68` | `CompressionLevel.Optimal` on the replica that also serves live lectures. Measured at 0.25 CPU: 1.8 s to deflate 24.5 MiB of JSON, 2.0 s for 19.9 MiB of HTML, all on the request thread pool | `CompressionLevel.Fastest`. The ZIP grows a little; the client holds it in memory either way |
| AXR-13 | LOW | `src/shared/contracts/account.v1/account-problem.schema.json:5`; `docs/API_CONTRACTS_ACCOUNT.md` section 4 | Text left behind. The schema description still says `internal_error` is "for erasure only". The contract says "100 MB" where the code means 104,857,600 bytes (deviation 6). The contract's AI label sentence does not cover syllabus items (deviation 3) | Correct the description; write "100 MiB (104,857,600 bytes)" and the syllabus label rule as dated corrections |

Observations, not findings: the syllabus file carries `etag` and `pollAfterSeconds` because it reuses the syllabus.v1 export shape
(the ETag is a keyed tag the API already gives this user; it is noise, not a secret). Zero-width characters (U+200B to U+200D, U+2060,
U+00AD) are kept, as on the screen; only control and bidi characters are removed, which is what the contract says. An export that
passed sign-in just before an erasure committed finds no account row and is cut after the README; correct, if blunt. The CSP string is
fixed by the contract; `base-uri 'none'; form-action 'none'` would be free hardening if the contract is ever reopened.

## 4. The ten deviations

| # | Deviation | Verdict |
|---|---|---|
| 1 | Syllabus exporter reads through its own EF context joined to the export's connection and snapshot | **Accept, with AXR-05.** It does share the snapshot: `UseNpgsql(tx.Connection)` plus `UseTransactionAsync(tx)` cannot open a second connection, EF neither closes a connection it was handed open nor disposes a transaction it did not start (two syllabi in one export prove the connection survives the first context), and no retrying strategy is configured. Every read is buffered (`ToListAsync`, `SingleAsync`), all `AsNoTracking`, nothing writes (`RepresentAsync` only counts; the route's audit write is not called). Owner filter: six queries carry an explicit `UserId == userId`; four reused queries rely on the context's query filter, which EF evaluates per context instance and which is bound to the exporting user. I could not make any of them return another user's row. The `Take` limits equal caps enforced at write time (300 items, 200 unclaimed dates, 1,000 events), so nothing is cut |
| 2 | Shared read helper `ExportSql` | **Accept.** Small, always binds `@u`, buffers and closes the reader before returning. It cannot force a statement to use `@u`; I read all 30 raw statements and each filters on the user (`id = @u` for the user row, `user_id = @u` everywhere else, child tables with both the item id and the user) |
| 3 | Syllabus items carry a sentence, not the "made by AI from your transcript" label | **Accept the reason, not the result.** The contract label would be false for syllabus items. But one sentence above all items mislabels the student's own items. Fix as AXR-02 and record the wording in the contract |
| 4 | No "exported" audit row for syllabi | **Accept.** The transaction is read-only by contract, LD-2026-11-29 (6) dropped account events, and the export leaves a content-free log line |
| 5 | An export counts towards the hour once it has a slot, even on 413 | **Accept.** It opened a snapshot and ran the pre-check. Known effect: five 413s, 500s or cut downloads lock the student out for up to an hour; the web must show the 429 calmly |
| 6 | 100 MB means MiB | **Accept.** 4.9% looser than decimal. Write it into the contract (AXR-13). See AXR-01 for whether the number itself is safe |
| 7 | Caps can only be lowered by configuration | **Accept.** A raised cap refuses to start; a test pins it. The two in-process rate limits can still be raised (with the existing start-up warning); raising `AccountExportInFlightTotal` multiplies AXR-01 |
| 8 | `records.json` carries the syllabus audit and every consent record and event, including deleted lectures' | **Accept.** It is the student's own evidence, erasure removes it, the contract has the dated line, and the maximal test checks a deleted lecture's rows are there. These are the rows AXR-01 (a) says must be counted |
| 9 | Failure before the first byte answers 500, after it the connection is cut | **Accept.** Ruled and in the contract. Built as written: `Response.Clear()` then the host's problem; the standard headers survive because the host adds them in `OnStarting`; tests cover listing failure and pre-check timeout |
| 10 | Six schema corrections; `syllabus.item_alternatives` moved to exported | **Accept.** Each correction matches the stored column (checked against `information_schema`: `lecture_sessions.title` nullable; `doc_exports.notes_id` and `content_digest`, `consent_records.session_id` and `course_id`, `consent_events.session_id`, `docs.audit_events.session_id`, `block_count`, `attempt` all NOT NULL). The schemas were new in `f2e2ac1` and never shipped, so "additive only" is not broken. The alternatives are in the file (`items[].when.alternatives`, seen on the conflicting item of the sample) |

## 5. Contract section 4, rule by rule

| Rule | Status | Evidence and notes |
|---|---|---|
| Per-user limits first, then the size pre-check in the snapshot; over 100 MB or a lecture over 20,000 rows is 413 and nothing is streamed | MET | `AccountEndpoints.cs:59-65`, `ExportService.cs:62-77`. Tests: exactly at both caps passes, one over is 413 with no ZIP header; real rows against a lowered cap. Gap: AXR-01 (what the pre-check does not count) |
| The pre-check answers within 10 seconds | MET, with AXR-03 and AXR-04 | Its own 10 s token; test with the clock lowered. The listing step after it is not inside the 10 s |
| Headers: 200, `application/zip`, the exact `Content-Disposition`, no `Content-Length` | MET | `ExportService.cs:87-90`; asserted on every successful export in the tests, with the three standard headers |
| One `REPEATABLE READ, READ ONLY` snapshot; nothing written to disk or a store | MET | One connection, one transaction, `SET TRANSACTION READ ONLY` first. Test: a later commit is absent, a write is refused with 25006, isolation and read-only read back. Entries are built in memory only |
| Flush after every entry; never more than 10 s between flushes | MET for server work | Watchdog armed after each flush, paused while the client is taking bytes (then only the 120 s budget applies; Kestrel's minimum data rate also cuts a stalled reader). Test with the gap lowered |
| After the first byte the status cannot change; on failure or after 120 s the connection is aborted with no end record | MET | `catch` at `ExportService.cs:157-179`; only `CompleteAsync` writes the directory. Tests: failure in an account step, in an item, at the budget, on erasure; none has an end record |
| `manifest.json` last with format, `generatedAt`, counts, path, size and SHA-256 per file, `complete: true`; then the central directory; no comment | MET | Checked by the tests on every archive and by me with `sha256sum` on a fresh one (12 of 12). Last 22 bytes are the end record, comment length 0 |
| Client rule (last 22 bytes start `50 4B 05 06`) | NOT IN THIS CHANGE | Web side. The server side makes it hold: no comment is ever set |
| Layout; every name generated; slug `[a-z0-9-]{0,40}`, never a raw title | MET | `ExportPlan`, `ExportLayout.Slug`. Harness: 45 storable titles, all slugs match, none over 40, no leading or trailing hyphen. Syllabus files use the wire id (`syl_...`) |
| HTML: every string encoded, control and bidi characters removed, CSP meta first, no script, no external resource, only relative generated links, URLs stay text | MET | Closed block set; one encoder. Harness: 35 canaries rendered, 0 problems. Test gap AXR-06 |
| Every AI-made item is labelled "made by AI from your transcript" | PARTLY | Notes, summary and recaps are labelled. Not met as written for syllabus items, and the label is also put on non-AI recaps: AXR-02 |
| Included: ADR-021 3.1, plus provider and `schoolOrWorkAccount`; usage without `reserved`; records with syllabus audit and all consent evidence | MET | Maximal-seed test and the sample. No account events (dropped by ruling). Column check: nothing a student would look for is left out of the JSON |
| A failure before the first byte answers `500 internal_error` | MET | Deviation 9 |
| Excluded things listed in plain words in `README.txt`; no login-session id, ticket hash, idempotency hash, cookie, key-ring entry or other user's id in the ZIP | MET | README test; secrets test builds needles from the real rows and both cookies. Wording nit AXR-10 |
| A test fails unless every table is exported or excluded with a reason | MET | Discovery test over all schemas. Every exclusion reason is true (section 6). Gap AXR-09 (b) |
| An erasure of the same user aborts an export in flight | MET | Registered before the snapshot opens, so there is no window where an export of pre-erasure data misses the abort. Test: cut in under 8 s, logged as `erasure`, slot released |

## 6. Review areas

- **Ownership.** All 30 raw statements and the 10 EF queries read. No join widens the scope; no child table is reached without the
  owner (children are filtered on both the item id and `user_id`, and the item ids come from owner-filtered lists). The two-user test
  seeds both users in every module and checks canaries, emails, user ids and the other user's lecture, course and syllabus ids, which
  also covers the account-wide records queries (each record row carries a lecture or syllabus id). It proves "no other user's row
  appears" per module. It cannot prove that each child query carries its own `user_id` filter, because the ids are already scoped; I
  checked that by reading.
- **Snapshot.** One connection, one transaction, one reader at a time (every read buffers and closes), load a unit then write. The
  exporters run strictly in sequence.
- **ZIP.** The pump is the only stream `ZipArchive` sees; the response gets `WriteAsync` and `FlushAsync` only. My harness sink throws
  on any synchronous write or flush and the entry path ran clean; the test server refuses synchronous IO as well. On abort the archive
  object is simply dropped, so nothing can write a directory late.
- **Limits and check order.** Order as contract section 1, tested end to end (401, 403 Origin, 403 Fetch Metadata, 415, 413, 400, 405,
  then the limiter; none of the refusals takes a slot). The limiter is one lock around two maps; I found no interleaving that admits a
  third export or a second for one user. The lease is released by `using` on every path: success, 413, 500, exception, client abort,
  budget, erasure. The hourly count is by the injected clock; the budget and watchdog are real timers.
- **Secrets.** None found in either archive or in the schemas. Not read at all: `identity.sessions`, tickets, every idempotency
  table, `press_id`, `subject_id`, `content_hmac`, the external subject (only its prefix, tested in SQL).
- **HTML.** Canaries tried beyond the fixture: closing `</title>` and `</style>`, attribute breaks with both quote kinds, already
  encoded text (comes out double-encoded, as it should), comments, CDATA, meta refresh, `<base>`, `<link>`, `@import`, NUL and bidi
  inside a tag name, `javascript:` URLs, forms, iframes, SVG, template syntax, percent and UTF-7 forms, full-width brackets, U+2028
  and U+2029, tag characters, CR and LF mixes. Each went through heading, paragraph, list, timed line, label and value, page title and
  link text. Output held only the renderer's own tags and attributes.
- **Completeness.** Exclusion reasons checked against the columns: all true. `docs.doc_targets` really is derivable from the exported
  export attempts; `syllabus.sync_runs` holds the student's sync presses and per-item error codes, which ADR-021 3.1 chose to leave
  out. Audio: no table has a column that could hold it.
- **Logs.** Four export lines, all counts, times, a stage and an exception type name. No id, email, name or title; exception
  messages are never logged. All SQL is parameterised, so statement text carries no value. Test gap AXR-09 (a).

## 7. UX of the readable pages

Good: one `<main>`, one `<h1>` per page, headings in order (h1, h2, h3), a `<nav>` link home on every inner page, `lang="en"`, a
distinct `<title>` per page, one column of 44rem, line height 1.6, near-black on white, nothing shown by colour alone, timestamps as
text, gaps written as "audio unavailable until [00:15]: recording was paused", a lecture still recording says so in a sentence, empty
sections say "No notes were made for this lecture." rather than vanish, the Demo calendar and Demo Docs say plainly that nothing went
to Google, and removed syllabus text gives its date and the rule. The README is short, in plain words, and its not-included list
matches the classification.

To improve (AXR-02, AXR-10, AXR-11): who made what on the syllabus page and on recaps; the README's "same information" line and a
UTC note; raw values and "time(s)", "tokens"; the recap label before its heading; the missing space after `[mm:ss]`; no account block;
records lines that do not say which lecture; "date not known" where two dates were found. Also small: the lecture page shows only the
latest notes and summary without saying earlier versions are in `data/`; the `<nav>` has no label (fine with one nav); no dark colour
scheme. Screen-reader and device checks stay G3 manual items; I read markup, I did not listen to it.

## 8. Measurements

Reviewer's harness, the built renderer, JSON writer and archive pump only (no host, no database read, one export at a time). English-like
text. The hosted API container is 0.25 CPU and 0.5 GiB, single replica (`infra/main.bicep:423, 510`).

| Case | JSON | HTML | Peak working set, no limit | In 512 MiB, 0.25 CPU |
|---|---|---|---|---|
| Lecture 2,160 rows x 110 chars (3 h at one line per 5 s) | 0.8 MiB | 0.3 MiB | 65 MiB | not run |
| Lecture 20,000 rows x 110 chars (2.1 MiB of text) | 7.5 MiB | 2.9 MiB | 184 MiB | 178 MiB; 0.7 s and 0.6 s per entry |
| Lecture 20,000 x 500 (9.5 MiB) | 15.0 MiB | 10.3 MiB | not run | 310 MiB; 1.5 s and 2.2 s |
| Lecture 20,000 x 1,000 (19 MiB) | 24.5 MiB | 19.9 MiB | 497 MiB | 394 MiB; 2.7 s and 3.9 s |
| Lecture 20,000 x 2,000 (38 MiB) | | | not run | `OutOfMemoryException` in `ExportLayout.Bytes` |
| Lecture 20,000 x 4,000 (76 MiB, under the cap) | 81.8 MiB | 77.1 MiB | 1,577 MiB | `OutOfMemoryException` |
| Records, 100,000 audit rows | 19.2 MiB | 5.0 MiB | not run | 331 MiB; 2.6 s |
| Records, 150,000 rows | 29.0 MiB | 7.4 MiB | not run | 418 MiB; 4.3 s |
| Records, 200,000 rows | 38.6 MiB | 9.9 MiB | 629 MiB | `OutOfMemoryException` |

The real host starts from its own baseline, reads the rows from the database first and may run two exports at once, so its limits are
lower than these. A realistic semester is far inside them (the builder's 40 lectures: 28 MB unpacked, 0.8 s locally).

## 9. Not done, not verified

- The export on the real host under the hosted memory and CPU limit (AXR-01 is measured on the renderer and archive alone).
- A stalled or very slow client against Kestrel; an aborted stream through the web proxy; the web client's 22-byte rule.
- The findings register is not updated; that is the Lead's edit.
- Screen-reader, device and human reading checks of the pages (G3, G4).
