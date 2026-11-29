# QA: account.v1 export half ("Download a copy of your data")

**Date:** 2026-11-29. **Tester:** qa-engineer (independent; did not build or review). **Tree:** branch `feat/account-export-delete` at `252f4ab`, clean before and after (no product code, test or git state changed).
**Rules checked:** `docs/API_CONTRACTS_ACCOUNT.md` sections 4 to 8, ADR-021 section 3, `CLAUDE.md` invariants 1 and 5, the review `docs/security/account-export-review.md` (AXR-01..13).
**Scope:** mock providers and synthetic data on the local stack only. Nothing here clears a release gate (G3 screen-reader/device, G4 human reading, G5 production stay NOT RUN).

## 1. Verdict

**PASS WITH ISSUES.** Everything the criteria ask for held: the suites are green with the builder's exact counts, the memory measurement reproduces, the export behaves on the real local stack (limits, refusals, live lecture, erasure mid-stream, second user), and the archive is correct and valid against the schemas. No CRITICAL, HIGH or MEDIUM defect. Four LOW defects and two observations, below. The one thing I could not close is what two at-cap exports at once do on the hosted CPU (section 8).

## 2. Fix verdicts (AXR-01..13)

| ID | Verdict | Basis |
|---|---|---|
| AXR-01 | **FIXED, with one unmeasured case** | Code: pre-check also counts records rows (50,000) and lectures plus syllabi (2,000) (`ExportOptions.cs`, `ExportService.cs` pre-check); every file is written straight into its entry (`Utf8JsonWriter` on the entry, `PageWriter`), pump drains mid-entry, lists in pages; tests for both new 413s and the paged lecture. Measurement re-run by me, see section 3: it reproduces. Not measured: two at-cap exports at once (section 8) |
| AXR-02 | **FIXED** | Archive: each syllabus item has an Origin line ("Found by the Demo extractor in your syllabus (a stand-in, not a language model)", "..., then edited by you", "Entered by you"), seen on a real export with a student-added and an edited item. Lecture notes, summary and recap carry "made from your transcript by the Demo stand-in, not by a language model" and nothing else carries a label. The `Extractive` wording is pinned by `AccountExportModuleTests.cs:347` (I could not make an Extractive recap through the API) |
| AXR-03 | **FIXED** | Pre-check queries now filter by `session_id = ANY(listed lectures) AND user_id` (existing `session_id` keys); the one remaining user-only filter is `ai.ai_usage`, which has `ix_ai_usage_user_created` (catalog read). No migration was needed |
| AXR-04 | **FIXED** | Listing runs inside the same 10 s pre-check token (`ExportService.cs`, `pre` source); test "pre-check or a listing that does not answer within its time is 500" |
| AXR-05 | **FIXED** | Two new tests (a syllabus change committed after the snapshot is absent; the joined context is user-bound for the reused queries); comment corrected |
| AXR-06 | **FIXED** | The hostile test now seeds a hostile syllabus (pasted text, calendar title by SQL). I also exported a hostile course and lecture title myself (section 6): encoded, no script, no non-relative link |
| AXR-07 | **FIXED** | `ExportText.Offset` clamps to 0..9,999 h; `Slug` catches `ArgumentException`; a page part that cannot be drawn degrades to a sentence pointing at the JSON, logged as `page_degraded`; test "One unexpected stored value costs at most its part of a page" |
| AXR-08 | **FIXED** | `WarmActorAsync` warm-up in the timing classes; the timing tests passed in my full run |
| AXR-09 | **FIXED** | Log canary now runs with every exporter populated (`AccountExportModuleTests.cs:368`); the maximal test asserts one known value per exported table (state history, unclaimed date snippet, calendar entry, alternatives, docs audit) |
| AXR-10 | **FIXED** | README in the real archive: "The folder data holds everything ... including details the pages leave out"; "Times are in UTC ... which may differ from your local time" |
| AXR-11 | **MOSTLY FIXED** | Seen in a real archive: values mapped to words (kind "exam or quiz", "office hours"), "used 1 time, 975 tokens" plus a one-line token explanation, AI label after the heading, space after `[mm:ss]`, a "Times in brackets ..." line, an account block on the index, records name the lecture. Not seen (no data to show it): the alternative-dates sentence ("not settled: the syllabus gives A or B") exists in code only. Left over: QA-AX-02 and QA-AX-03 |
| AXR-12 | **FIXED** | `CompressionLevel.Fastest` (`ExportArchive.cs:60`) |
| AXR-13 | **FIXED** | Schema description now covers the export 500; contract section 4 says 100 MiB (104,857,600 bytes) and records the syllabus label rule |

## 3. Commands and counts

All run by me on 2026-11-29. Stack was found stopped (API container exited, web down, Postgres up); I started it for the browser and break work and put it back (section 9).

| What | Command (short) | Result |
|---|---|---|
| Full .NET suite | `docker run --rm --network aistudentnotesapp_default ... mcr.microsoft.com/dotnet/sdk:10.0 dotnet test Tether.slnx`, dev API stopped, nothing else running | **3,206 passed, 1 skipped, 0 failed.** Docs 74, Ai 333, Contract 1,095, DocReader 133, Architecture 38, Syllabus 593, Integration 940 passed + 1 skipped (the opt-in caps test) of 941 (1 m 49 s). Same as the builder |
| AXR-01 caps measurement | the `docker run --memory=512m --memory-swap=512m --cpus=0.25 ... -e TETHER_EXPORT_CAPS=1 ... dotnet vstest ... --TestCaseFilter:"FullyQualifiedName~AccountExportCapsTests"` of the test file, run on the same dev machine right after the suite | **Passed (1 of 1).** Seeded 100,000,000 bytes of transcript text, 50,000 records rows, 2,000 lectures. `[caps] export 59.6 s; ZIP 171.6 MiB, uncompressed 221.0 MiB; process peak working set 273 MiB, peak GC heap 65 MiB; container memory.peak 427 MiB of limit 536870912`. cgroup `memory.events`: `low 0, high 0, max 0, oom 0, oom_kill 0`. Server line: `account.export.completed: 4007 files ... 2000 lectures, peak buffer 3,519,848 bytes ... in 59602 ms`. The builder's figures (279 MiB, 418 MiB, 54.8 s) reproduce within 8 percent |
| Web type check | `npx.cmd tsc --noEmit -p .` in `src/web` | exit 0, no output |
| Web lint | `npx.cmd eslint .` | exit 0: 0 errors, 1 warning (`e2e/lecture.spec.ts` 65:40 `_label` unused; not part of this change) |
| Web unit | `npx.cmd vitest run` | **77 files, 3,716 tests passed**, 0 failed (23 s) |
| Playwright | `npx.cmd playwright test -c playwright.reuse.config.ts --workers=1 e2e/<spec>.spec.ts`, one spec at a time with a pause for the dev-login limit, against the recreated dev API and `npm run dev:real` | **31 passed, 1 skipped, 0 failed**, section 4 |

The caps test left no residue in the dev database (transcript rows 581 afterwards).

## 4. Playwright per test

| Spec | Test | Result |
|---|---|---|
| `account.spec.ts` | Settings is reached from Preferences > Account; page passes axe; a copy downloads as a complete ZIP that opens (log: `tether-data-2026-11-29.zip: 6061 bytes, 7 entries`) | PASS (2.7 s) |
| | while a lecture is live, Delete everything is replaced by 'Stop your lecture first.' | PASS |
| | Delete everything: two steps and a sign-out; clears the device; deleted page; signing in again is a new, empty account | PASS |
| | signed out: the deleted page is public; Settings needs a sign-in | PASS |
| `signin.spec.ts` | not_invited, access_denied, school_account, state_invalid, bogus-value outcomes (5 tests) | PASS x5 |
| | the page offers exactly what the API says | PASS |
| | callback through the web proxy: a bogus state answers 302 | SKIPPED by the spec ("Google sign-in is not configured on this API"); environment, not a failure |
| | Back after sign-out shows the sign-in page | PASS |
| `delete.spec.ts` | Delete this lecture: Keep keeps; Delete deletes | PASS |
| | Delete this course: hidden while recording; dialog counts what goes | PASS |
| `courses.spec.ts` | 11 tests (sign in form, empty dashboard, persistence, session end, lost session, bob cannot open alice's course, keyboard, 4 axe) | PASS x11 |
| `notes-export.spec.ts` | Export notes and Copy notes: Markdown file, no request, announced, UTC day | PASS (18.9 s) |
| `docs-export.spec.ts` | F19/F20 preview, confirm, open the Demo Doc, second export writes nothing | PASS |
| | Q3 delete the Demo Doc, forced failure, Try again | PASS |
| | M1 save commits but answer lost; Try again replays one key | PASS |
| | F15 Demo Doc page passes axe in five themes, light and dark | PASS |
| | F23 another student cannot open this Demo Doc | PASS |
| | F22 deleting the lecture deletes its Demo Doc | PASS |

## 5. Break attempts on the local stack

Dev API recreated from the tree at 252f4ab. Users were made by dev login (`qa-ax-*@dev.local`), seeded by the seed script's own calls (own course, a replayed lecture, notes, syllabus), plus SQL-inserted transcript rows for three "big" users (19,005 rows, 57 MB of text each, export about 100 MB). All my users were erased through `POST /me/erasure` at the end (19 of 19 answered 200; 0 rows left).

### 5.1 Refusals (what I sent, what came back)

| Sent | Result |
|---|---|
| POST, valid cookie, **no Origin** | 403 `csrf_failed` (no `detail`, host middleware) |
| POST, `Origin: https://evil.example` | 403 `csrf_failed` |
| POST, `Origin: null` | 403 `csrf_failed` |
| POST, good Origin, `Sec-Fetch-Site: cross-site` | 403 `csrf_failed` (with `detail`) |
| `Sec-Fetch-Site: same-site` | 403 `csrf_failed` |
| `Sec-Fetch-Site: same-origin, same-origin` (repeated value) | 403 `csrf_failed` |
| `Sec-Fetch-Site: same-origin` / `none` | 200 `application/zip` (5,835 bytes, a new account) |
| no cookie | 401 `unauthenticated` |
| `Content-Type: text/plain`; no Content-Type | 415 `unsupported_media_type` |
| body `{"a":1}`, `[]`, `null`, `nope`, empty, `{}{}` | 400 `validation_failed` each |
| body of 2 KB of spaces then `{}`; 100 KB member; 1 MB | 413 `payload_too_large` each |
| GET, PUT, DELETE, OPTIONS with cookie and Origin | 405 `method_not_allowed`; GET without cookie 401 |
| 200 response headers | `Content-Type: application/zip`, `Content-Disposition: attachment; filename="tether-data-2026-11-29.zip"`, no `Content-Length`, `Cache-Control: no-store`, `X-Content-Type-Options: nosniff`, `Referrer-Policy: no-referrer` |

Observation (not a defect, contract section 1 order): the per-minute bucket runs before the body checks, so refused requests count. In my first run two 403s from `Sec-Fetch-Site` used the user's two per minute and every later probe for that user was 429 until I used a fresh user per probe. A student cannot trigger this from the web, which sends valid requests.

### 5.2 Limits

| Test | Result |
|---|---|
| One user, 3 requests in a row per round (4 rounds, 62 s apart, small account) | per round: 200, 200, then **429** `rate_limited` `Retry-After: 60`. The "fourth in a minute" is refused the same way as the third |
| Same user, rounds 1 to 3 (5 successes in about 2 minutes) | round 3, request 1 (5th success) 200; request 2 (6th inside the hour) **429, `Retry-After: 3476`**; round 4 (about 3 min in) 429 `Retry-After: 3414`, falling with time as a rolling hour should |
| One user, two exports at the same moment (100 MB account) | one **200** (99,980,111 bytes, 1.66 s), the other **429** after 5 ms |
| Three different users at once (each 100 MB) | two **200** (1.8 s each), one **429** (`Retry-After: 120`) after 6 ms: the in-flight total of 2 holds |
| Client drops the connection after 1 MB, a second export 0.5 s later | first ends (`account.export.aborted: client_gone`, 71 ms); second **200**, full 99,980,112 bytes: the slot is released |

### 5.3 Export while a lecture is recording

A lecture was Active with an open audio socket and a Quick recap asked. `POST /me/export` during it: 200, 23,303 bytes, 13 files (manifest valid, hashes match). The lecture page says "Stopped: not stopped: it was still recording when this copy was made, so it is copied up to that moment" and "State: recording"; the recap shows with its stand-in label. The recording was not disturbed: the socket stayed open (close code null, acks kept coming, 70 in all), the session stayed Active, 25 more frames were accepted, Stop returned 200 `Stopped`, and the transcript grew to 7 events.

### 5.4 Erasure during an export (two runs)

Export of a 100 MB account, read in 3 MB, then `POST /me/erasure` on the same session: erasure answered **200 `{"state":"deleted"}`** at about 0.46 s. The export stream then ended with a socket error (`UND_ERR_SOCKET`) at 9.4 MB of 100 MB; the bytes received contained **no end-record signature (`50 4B 05 06`) anywhere, and no `manifest.json`**. Both runs identical. A new export with the old cookie: 401. Server log, both runs: `account.erasure.completed: ... 1 export(s) aborted` and `account.export.aborted: ... no end record was written`. The cause is logged as `client_gone`, not `erasure`: defect QA-AX-01.

### 5.5 A second user's data

Users A and B were seeded with different canary names (ZEBRAQAA, OTTERQAB), lectures, courses and syllabi. A's ZIPs (two exports) and B's ZIPs (two exports) were scanned for the other's canary, email, user id, lecture id, course id and syllabus id: **none found** in any of the 4 archives; A's own user id appears in no file of its own archive either. The three big users' canary and email (QUOKKA, qa-ax-c/d/e) are absent from A's and B's archives.

### 5.6 API log

All 92 lines of the API container's log for the session, searched for the canary titles, `qa-ax`, `dev.local`, `@`, "Demo replay" (lecture text), "Mine QA" (a student item) and the user ids of all 19 users: **0 hits**. The export lines are counts, byte totals, a cause and an exception type name only (for example `account.export.completed: 11 files, 99980111 bytes, 2 courses, 1 lectures, 1 syllabi, peak buffer 2686380 bytes, 0 page part(s) not drawn, in 1828 ms`).

## 6. The archive

Opened one seeded account's export (A: course, replayed lecture with notes and summary, syllabus with a student-added and an edited item, a Demo Doc export, a live lecture with a Quick recap), unzipped it into new empty folders under `qa-ax/zipA2` in the scratchpad, read the files as text and ran nothing from them. Scripts that read them live outside those folders.

| Check | Result |
|---|---|
| `unzip -t` | no errors; 11 entries (13 with the live lecture), data descriptors |
| Manifest last; hashes | `manifest.json` is the last entry; every listed file's size and SHA-256 recomputed by me: **0 mismatches** in 4 archives (10, 12, 12 and 13 files); `complete: true`, `format: tether.export.v1`, counts match |
| End record | last 22 bytes `504b0506 0000 0000 0b00 0b00 ... 0000 0000`: signature present, comment length 0 |
| Names | `README.txt`, `index.html`, `records.html`, `courses/cNN-<slug>/lNNN-<date>-<slug>.html`, `syllabus-N.html`, `data/lectures/<uuid>.json`, `data/syllabi/syl_<uuid>.json`; slugs only `[a-z0-9-]`. A course and a lecture titled `</title><script>alert(1)</script><img src=x onerror=...> "'><a href="javascript:...">`, a URL, a bidi override and `../../etc/passwd` gave folder `c03-title-script-alert-1-script-img-src-x-on` and an encoded page title and heading |
| Every page | all 5 to 6 HTML pages per archive: the CSP meta is the first element of `<head>` (exact string of the contract), 0 `<script`, 0 `iframe/link/base/form/img/object/embed`, every `href` relative and pointing at a file that exists (0 non-relative, 0 broken). URLs in text (hostile titles) stay plain text, not links. `onerror=` appears only inside encoded text |
| AI labels | Notes, Summary and Quick recap carry the stand-in label; the transcript, consent, syllabus text and records carry none. Syllabus: each item has an Origin line (found by Demo extractor / found, then edited by you / entered by you) |
| README | says what it is, how to open it, UTC, manifest-last, what is included and a nine-line "WHAT IS NOT INCLUDED" (audio, partial words, sign-in security details, in-progress sign-ins, bookkeeping, earlier AI syllabus suggestions, AI spending total, browser-only drafts, anything at Google). Honest and consistent with the classification |
| JSON vs schemas (`export-manifest`, `export-account`, `export-courses`, `export-records`, `export-lecture`, `export-syllabus`) | **all VALID** in all 4 archives (my own Ajv 2020 run from `src/web/node_modules`; the `date-time` format is not asserted by that run, the repository's contract tests do that) |
| Secrets | no cookie, ticket hash, idempotency key, HMAC or user id; the only "ticket" is the audit action name `audio_ticket.issued` |

### As a student would read it

Good: one page per lecture with plain headings, a link home on every page, "No Quick recap was asked for", "These notes were not exported to a Demo Doc", the live-lecture sentence, "(The Demo calendar is inside Tether; nothing was written to a Google calendar.)", times written `[00:06]` with a space and explained. Confusing or raw:
- Syllabus page header says **"Status: read"** for a syllabus that is ready (QA-AX-02).
- A Quick recap's bullet lines show as `- Demo replay segment ...` lines inside one paragraph (a raw hyphen list; QA-AX-03).
- Item titles such as "Quiz 1 on in class" and "Lab report 2 due (tentative" come from the mock extractor's own stored titles; the export is faithful, so not a defect here, but a student will see them.
- "Your decisions" lists only "a syllabus was added"; edits and added items are in the item list, not there (fine, they are not decisions).

## 7. Defects

| ID | Severity | Repro | Expected | Actual |
|---|---|---|---|---|
| QA-AX-01 | LOW | Local stack: dev-login a user with a 57 MB lecture, `POST /me/export`, read 3 MB, then `POST /me/erasure` with the same cookie; read `docker logs aistudentnotesapp-api-1`. Two of two runs | The abort is logged with cause `erasure` (the review's AXR table and `ExportService` intend it; the in-process test asserts it) | `account.export.aborted: client_gone during streaming ... (OperationCanceledException)`. The cancel reaches Kestrel's flush, which aborts the request, so `RequestAborted` is already set when the `catch` ranks causes (`ExportService.cs`, `http.RequestAborted` is tested before `erased`). The stream and slot behaviour are correct; only the operator's evidence is wrong, and the test server cannot show it. Fix idea: test `erased` first, or re-check it when `RequestAborted` is set |
| QA-AX-02 | LOW (UX) | Open `courses/*/syllabus-1.html` of any ready syllabus | A status a student understands ("ready to review", "read") | "Status: read" (`AccountExporter.cs` Syllabus line 228 maps `ready` to `read`). Reads like "read/unread" |
| QA-AX-03 | LOW (UX) | Ask a Quick recap, export, open the lecture page, "Quick recaps" | Bullets shown as a list | The recap's lines are one paragraph with `<br>` and literal "- " prefixes |
| QA-AX-04 | LOW (not-a-bug until measured) | See section 8 | Two exports at the caps at once finish inside 120 s | Not measured; one at the caps takes 59.6 s of the 120 s budget on 0.25 CPU |

Observations, no action required: refused requests count against the per-minute bucket (contract order); the mock extractor's title splitting; `Retry-After` after the hourly limit is about 58 minutes (the web must show it calmly; the web part was not run against the real 429 here); no 413 was provoked by me on the live stack (an over-cap account takes 100 MiB of SQL seed); the suite covers both 413s at the caps and at lowered limits.

## 8. Not done, not verified, risks

- **Two at-cap exports at once** (the in-flight total is 2) on the hosted 0.25 CPU: not run. One takes 59.6 s on this machine's Docker; two would share the quota, so each could approach the 120 s budget and be cut, which the student sees as "The download did not finish". Memory is less of a worry: the GC heap peak was 65 MiB for one. This needs its own measurement on the real replica (the PO's Azure; I did not touch Azure).
- The measurement is in the test process (runner plus in-process API); the real host carries live lectures and sockets too. memory.peak 427 MiB of 512 leaves 85 MiB.
- Not run: a slow or stalled client through Kestrel's minimum data rate, an aborted stream through the Next.js proxy (30 s silence), the web client's 22-byte check against a truncated real download, 413 on the live stack, real screen readers, devices, or a human reading of the pages (G3/G4). The review's own list also stays open.
- Playwright's signin callback test is skipped locally because Google sign-in is not configured here.
- Nothing was committed, pushed or deployed. Nothing outside the local machine was touched.

## 9. State left behind

Dev API container stopped, web dev server I started (PID 38220) stopped, Postgres unchanged (running); all `qa-ax-*` users erased; `git status` clean. The working files are in the session scratchpad under `qa-ax/` (scripts and the unzipped archives `zipA`, `zipA2`, `zipB`, `zipB2`); none are in the repository.
