# Progress

## Iteration 0 — Design round (2026-10-27)
**Completed:** design documents only. No application code, no tests run, no builds.

| Agent | Output |
|---|---|
| product-manager | `PRODUCT_REQUIREMENTS.md` |
| neurodivergent-ux-specialist | `ux/student-experience.md` |
| backend-engineer | `architecture/backend-foundation.md` |
| database-architect | `data/schema-m1-m2.md` |
| ai-agent-engineer | `ai/live-lecture-ai-design.md` |
| speech-engineer | `architecture/speech-pipeline.md` |
| security-engineer | `SECURITY.md` |
| qa-engineer | `qa/test-strategy.md` |
| Lead Architect | `ARCHITECTURE.md`, `DECISIONS.md`, `DEVELOPMENT_ROADMAP.md`, this file |

**Known issues:** no .NET SDK on the dev machine (backend blocked). Specialist docs not yet reconciled field-by-field; vendor/pricing/model facts unverified; latency, token and cost figures are estimates.
**Next:** PO decision on PO-1; scaffold devops + frontend (mock-backed); backend after SDK.

## Iteration 1 — Milestone 1 foundation (2026-10-27)
**Completed (verified by Lead Architect re-running):**
- Web (`src/web`): Next.js dashboard/course creation; 20 unit tests pass; lint, typecheck, build pass; `npm audit` 0 vulnerabilities (scoped postcss override on `next`).
- API (`src/api`, .NET 10 via Docker): Identity + Courses, cookie auth, dev login, Origin CSRF, ownership filters; build 0 warnings; 7 architecture + 60 integration tests pass.
- Real-stack E2E (`src/web/e2e`): 11/11 Playwright tests pass on chromium against the real API and Postgres, including axe with color-contrast (0 violations) and cross-user denial.
- Infra: Postgres compose, dotnet SDK container, `api` service on 127.0.0.1:5080, `npm run dev:real`. CI workflow exists but has never run.

**Agents:** frontend-engineer, devops-engineer, backend-engineer, security-engineer (review), database-architect (review), qa-engineer.

**Known issues / open findings:** security F-01..F-08 (`docs/security/m1-review.md`; F-01, F-02, F-03 block non-dev use); DB review items (`docs/data/m1-review.md`: FK migration, delete-race 500, Down leaves schemas, schema doc drift incl. semesters/quiet_mode/purge_after not in code). Dev login limited to 10/min/IP slows repeat E2E runs. Not covered: Firefox/WebKit, mobile reflow, screen-reader pass.
**Decided:** PO-1 resolved: .NET 10 via Docker. ADR-014..017 in DECISIONS.md.
**Next:** backend fix pass for F-01..F-03, F-05..F-07, ADR-014 migration, delete race, Down cleanup; then API_CONTRACTS.md and Milestone 2 start (mock STT/AI).

## Iteration 2 — M1 security/DB fix pass (2026-10-27)
**Fixed (test-first; verified by Lead Architect re-run):** F-01 server-side sessions (M003), F-02 absolute lifetime, F-03 rate limiting + trusted-proxy forwarded headers, F-05 opaque ETag, F-06 headers on 500/429 + Permissions-Policy + HSTS outside Dev, F-07 `__Host-` cookie + persisted key path, ADR-014 FK (M004), delete-race handling.
**Results:** build 0 warnings; 8 architecture + 90 integration tests pass; Playwright 11/11 on the hardened API.
**Not independently re-reviewed:** security-engineer has not yet re-reviewed these fixes.
**Open:** F-04 and F-08 (M2 gates); SEC-005 lockout; session-row retention job; cookie keys not encrypted at rest and no compose volume for them; deploy needs `Security:ETagKey` and trusted-proxy config; EF history tables prevent dropping schemas in `Down` (decision: shared history schema?); schema doc drift (semesters, quiet_mode, purge_after).
**Next:** security re-review; API_CONTRACTS.md; Milestone 2 against mock STT/AI.

## Iteration 3 — Pre-M2 hardening and contract draft (2026-10-27)
**Done (Lead Architect re-ran the suite):** N-03 (login revokes carried session), N-04 (IPv6 /64 limiter keys), N-09 (ExecuteUpdate/ExecuteDelete ban, regex-based), F-08 (no exception object in logs, three framework loggers silenced, log-canary test shown to fail on the old code). Build 0 warnings; 10 architecture + 99 integration tests pass (run in the SDK container on the compose network with `ConnectionStrings__Default` set).
**Contract:** `API_CONTRACTS.md` draft v1 (ADR-018), NOT frozen. Security review `security/m2-contract-review.md` (C-01..C-32, read-only review, nothing run); High items folded into §8, mediums open.
**Caveats:** silencing EF save-failure loggers reduces diagnosability; N-09 scan is textual. F-04 (WebSocket Origin) still open until the hub exists. Playwright not re-run this iteration. Nothing committed at time of writing.
**Open PO decisions:** server-relayed audio, `speaker` labels in M2, auto-stop timings (C-17), in-flight audio wording (G1).
**Next:** triage mediums, freeze contract, write `src/shared/contracts` schemas, then M2 backend/frontend against mocks.

## Iteration 4 — M2 contract freeze, Lectures B1, first lecture UI (2026-10-27, reconstructed from git history after a session restart)
**Commits since iteration 3** (messages only; not re-reviewed line by line by the Lead in this session): contract v1 frozen with all contract-review findings folded in (`283c5b0`), `lecture.v1`/`speech.v1` JSON schemas + fixtures + contract tests (`660fb08`), M2 UX spec (`cfc35c4`), `lecture.v1` client library with validators, reducer, resume controller and mock source (`e5d2791`), Lectures module B1: sessions, consent registry, REST state machine, audio tickets (`0dbbcca`), B1 security review (`c2d96d7`, no Critical/High; 4 Medium) and fixes (`003c545`: cascade FKs, composite FKs, append-only evidence, safe idempotency), first live-lecture screens + dev harness (`587eaab`).
**Verified by Lead Architect at HEAD 587eaab (re-run after restart):** API build 0 warnings; 12 architecture + 99 contract + 199 integration tests pass; web 250 unit tests pass, lint and typecheck clean, `npm audit` 0 vulnerabilities; production `next build` succeeds.
**Not verified this session:** Playwright E2E not re-run since the M2 UI landed; CI has never been confirmed passing on GitHub (13+ commits unpushed); the B1 fixes were not independently re-reviewed.
**Known issue:** production build includes `/dev/lecture-harness/*` test fixture pages (being gated).
**Still no real capability:** no hub, no audio socket, no transcript persistence, no AI summaries, no real STT. Everything lecture-related is mock-backed or UI-only. All 5 release gates remain unpassed.
**In progress:** B2 (SignalR hub, ticketed audio WebSocket relay, replay STT with "Demo source" flag, transcript persistence, B1 deferrals incl. F-04 WebSocket Origin).
**Next:** B3 AI summaries (TL;DR, Quick recap) on MockAi; frontend wiring to the hub; Opus security review of B2 before the audio socket is treated as done.

## Iteration 5 — B3 AI module verification and review (2026-10-27/28, overnight, uncommitted tree)
**State found:** uncommitted B3 (`src/api/src/Modules/Ai`, `Tether.AiTests`, `Transcript.Contracts`) and frontend realtime wiring, not yet verified.
**Verified by Lead Architect re-run:** API build 0 warnings; 105 contract + 77 AI + 15 architecture + 303 integration tests pass; web 256 unit tests, typecheck and lint pass (1 unused-var lint warning in `e2e/lecture.spec.ts:64`).
**Fixed:** architecture and persistence tests did not know the Ai module or `Transcript.Contracts` (module-ref allow-list, rollback order, cross-schema FK allow-list now include `ai`).
**Playwright (real stack):** 15/16 on the first run. `lecture.spec.ts` "another user cannot read…" intermittently never receives the demo transcript when run after other lecture tests (passes alone and when paired with the denied-mic test). Cause not found; suspect leftover per-user hub/socket limits (`MaxAudioSocketsPerUser=1`) or timing. NOT yet diagnosed.
**Security review of B3:** `docs/security/m2-b3-review.md` (code reading only): 0 Critical, 0 High, 3 Medium, 5 Low. Fixes delegated to backend-engineer (B3-01..05, 07, 08); B3-06 (queued AI work after Pause/Stop/Delete) and B3-12 (PII redaction) need Product Owner decisions before any real adapter.
**Still true:** no real STT or Claude adapter; everything runs on mock/replay. All 5 release gates unpassed. Nothing committed.
**E2E flake lead (not fixed):** after the "pause turns the microphone off" test, "another user cannot read…" took 43s to see its first transcript line (vs ~3s alone), so the next session's audio socket appears to be refused or delayed while the previous socket is still registered. `RelayRegistry.TryAdd` (`Relay/RelayConnection.cs:521`) refuses when the user is at `MaxSocketsPerUser` (1) and the client then backs off. Real-world risk: a reconnect after a network blip may be refused until the old socket is reaped. Needs a backend look (replace-or-cutoff old socket for the same user, or prompt cleanup on client close) plus a regression test.

## Iteration 5b — B3 security fixes (2026-10-28, uncommitted)
**Fixed by backend-engineer, re-run by Lead Architect:** B3-01 sanitizer (fixpoint, format chars, link forms), B3-02 budget reservation/settle (migration A002), B3-03 HTTP route tests (`AiRoutesTests`, `AiBudgetTests`), B3-04 stale Pending catch-ups, B3-07 prompt id escaping, B3-08 `source: mock|model` on the wire (schemas + fixtures updated). B3-05 partial (no-key dedupe and limiter pruning done; per-user limit, 200-per-session cap, key binding on coalesced response deferred).
**Results:** build 0 warnings; 107 contract + 105 AI + 15 architecture + 338 integration tests pass (single run; concurrency tests not repeated).
**Known gaps:** sanitizer turns "ASP.NET" into "[link removed]"; no NFKC normalisation; `catchup.schema.json` does not describe the real catch-up wire; hub Join summary replay untested; fixes not independently re-reviewed.
**Open for Product Owner:** B3-06 (AI work after Pause/Stop/Delete), B3-12 (PII redaction before vendor calls). Open for backend: audio-socket cap/reconnect flake (see Iteration 5).
**Next:** frontend calls to summary / quick-recap / catch-up, socket reaping fix, independent re-review, then commit once the Product Owner agrees.

## Iteration 6 — B3-06 (2026-10-28, PO decision: cancel and re-check)
Pause/Stop/Delete cancel in-flight AI calls (`SessionCutoff`), and the gateway re-checks the session is Active and owned right before each provider call. Verified by Lead re-run: 107 contract + 105 AI + 15 architecture + 353 integration pass.
**Behaviour change:** no provider call after Pause or Stop, so the "Final" summary on Stop is no longer produced (the spec was silent; the DB still allows the value). Quick recap on a Paused session returns the extractive answer only. A final summary after Stop needs a spec and a PO decision.
**Not yet re-reviewed** by security-engineer; tests were written alongside the code, not shown red first.

## Iteration 7 — E2E flake root cause, catch-up schema, UX must-fixes (2026-10-28)
**Flake root cause (supersedes the socket-cap hypothesis in Iteration 5):** per-user rate limits, not `RelayRegistry.TryAdd` (zero refusals logged over ~10 runs). Serial E2E exhausted audio tickets (6/min), writes (30/min; SignalR `negotiate` counted as a write) and the general 120/min bucket, so ticket/negotiate calls got 429 and the clients backed off 10-18s. Real bug found: the student's own Pause/Stop could be answered 429, against ADR-019b. Fixed in `Tether.Host/Program.cs` (own `POST /sessions/{id}/pause|stop` exempt from global limiters; hub negotiate exempt from the write bucket). Production limits otherwise unchanged; `docker-compose.dev.yml` raises dev-only limits for the serial E2E.
**Second, unrelated E2E bug:** `courses.spec.ts` "lost session (401)" shared the `signout` user with the sign-out test, which revokes that server session; gave it its own user.
**Schema:** `catchup.schema.json` now describes the real wire; 9 fixtures added; real-response validation test added.
**Verified by Lead re-run:** 116 contract + 105 AI + 15 architecture + 356 integration pass; web 325 unit tests; Playwright full serial run 19/20 before the courses fix, `courses.spec.ts` 11/11 after it (dev limits raised).
**Caveats:** E2E has not been run at production rate limits; the two new rate-limit regression tests were not shown failing on the old code; the TL;DR E2E takes ~1.6 min (waits for the 90s summary flush); `lecture.spec.ts` `beforeAll` lists all of alice's courses and grows each run.
**UX:** AI specialist review `docs/ux/m2-quick-recap-review.md`; must-fixes M1-M7 implemented (commit cbfb38b). Not human-validated.

## Iteration 8 — B3 re-review fixes (2026-10-28)
Security re-review `docs/security/m2-b3-rereview.md`: 0 Critical/High, 1 Medium (N-03), 4 Low, 5 Info; earlier B3 fixes confirmed (B3-05 partial).
**Fixed:** N-03 own Pause/Stop get a separate per-user bucket (`RateLimiting:ConsentReversalPermitPerMinute`, default 600) via endpoint metadata instead of a path regex; N-01 tombstones stop late summary events re-creating scheduler state; N-02 settle-on-every-exit plus `ReservationReaper` (`Ai:Reaper:IntervalSeconds`, `GraceSeconds`; startup sweep assumes single instance, ADR-020d); N-04 regex timeouts and 1s deadline in sanitizer and redactor (fail closed to "[content removed]"); N-05 startup warning for raised rate limits outside Development, zero permits rejected; N-06 hub `summary.revision`/`catchup.ready` go through strict parsers.
**Verified by Lead re-run:** 116 contract + 113 AI + 15 architecture + 370 integration pass; web 336 unit tests; Playwright full serial run 20/20 against the recreated API (dev-only raised rate limits).
**Not red-first:** N-02 reaper tests (compile error only). **Deferred:** partial index on `ai_usage` for reaper sweeps (needs migration A003, database-architect); N-07 prompt-side Cf/tag characters; N-08 `AiSource.Of`; N-10 B3-05 leftovers. Fixes not independently re-reviewed.
**For G1 consent copy:** a request already sent to a vendor when a student pauses cannot be recalled.

## Iteration 9 — Phase 2 slice 1 on mock data (2026-10-28, end of session)
**Done and committed:** Phase 2 design docs (syllabus stories, extraction design, review UX, practice-test learning design); `syllabus.v1` contract frozen for MOCK-ONLY implementation after three security passes (`docs/security/p2-contract-review.md`, `-rereview.md`, `-delta.md`); data design rev 3; legal brief for counsel (`docs/legal/phase2-uploads-and-vendors.md`); A003 AI scope + per-pool budgets; Syllabus module P2-B1 (paste + plain-text upload, mock extractor, mock calendar, delete/export/purge); delete-vs-writer deadlock fix (SQLSTATE 40P01 retry; regression test fails with a 500 on the old code).
**Verified by Lead re-run at the end:** 91 syllabus + 122 AI + 574 contract + 19 architecture + 454 integration pass, 0 warnings. Web (last run before Phase 2 backend): 336 unit tests, Playwright 20/20 with dev-only raised rate limits.
**Not done / not verified:** no security review of the Syllabus module code yet (contract only); no frontend for syllabus; PDF/DOCX parsing, sandboxed parser, tmpfs, ingest worker (P2-B3) not built; log-canary test through the real log pipeline missing; NFC normalisation is a no-op under `InvariantGlobalization=true` (needs ICU, devops/Lead decision); the custom CSRF header named in the contract is undefined; migration SQL verified only via the integration tests; CI has never run on GitHub.
**Open for the Product Owner:** P2-D1..D14 (esp. D4 retain original, D5 upload notice/attestation, D13 synthetic-only pilot), counsel assignment, PO-7 (age vs region ambiguity), practice-test scope (keyed quizzes first?), final summary after Stop, owner for gate G4, item text surviving the purge, audit HMAC.
**Gates:** all five unchanged (G1 BLOCKED, G2 UNVERIFIED, G3-G5 NOT_RUN/not verified). Real documents, real Claude calls and real Calendar writes remain NO-GO.
**Next:** security review of the Syllabus module; syllabus frontend per `docs/ux/phase2-syllabus-review.md`; ICU decision; P2-B3 parser sandbox with hostile-file fixtures.

## Iteration 10 — Resumed after work in another environment (2026-10-30, reconstructed from git history)
**What landed while this session was away** (commit messages and docs only; not reviewed line by line by the Lead): feature rename "I Lost Track" -> **Quick recap** across API, DB (A004), contracts and UI, with `LanguageGuard` and `docs/ux/language-guide.md` (d9263f2, 16300b0); web redesign "reading room" design system and app shell (7f30b45, `docs/ux/redesign-*.md`); Syllabus security findings B1-01,03,04,05,06,07,13 fixed red-first (c439398, review `docs/security/p2-b1-review.md`); Google Calendar integration design, token/data-residency security design, reminder UX and vendor verification (cd3a49a); DRAFT `calendar.v1` contract (not frozen) with security review and re-review (424a5e1, `docs/API_CONTRACTS_CALENDAR.md`); API hardening batch 1: log canary through the real pipeline, root-secret key derivation, working NFC, fail-closed tzdata, edge config validation (096ba8e, verified in `docs/security/batch1-verification.md`); security findings register and severity policy (PO-12), GR-1 downgraded to MEDIUM by PO-14a, legal register; themes T0 token plumbing for BL-001 (cfb6946, `docs/ux/themes-*.md`); Google Console evidence recorded (T1 partial).
**Verified by Lead re-run at HEAD on Windows (2026-10-30):** 99 syllabus + 241 AI + 830 contract + 22 architecture + 534 integration pass; web 1464 unit tests pass, typecheck clean, lint 0 errors (1 existing warning). One web test (`tokens.test.ts` live-region allow-list) failed only on Windows path separators; fixed (328871e). Playwright and the harness/screens specs were NOT re-run in this pass.
**Findings register state (per `docs/security/findings-register.md`, other environment):** CRITICAL 0, HIGH 0, MEDIUM and LOW many still open; MEDIUMs block production, not push.
**Still open from before:** P2-D1..D14 (D4, D5, D13 unanswered in DECISIONS.md), practice-test scope, final summary after Stop, G4 owner, P2-B3 parser sandbox, syllabus frontend, themes BL-001 T1-T6 (see `docs/ux/themes-progress.md` "NOT done").
**Gates:** unchanged (G1 BLOCKED, G2 UNVERIFIED, G3-G5 NOT_RUN/not verified).
**Picking up:** syllabus frontend (mock-only) per `docs/ux/phase2-syllabus-review.md`.

## Iteration 11 — Syllabus frontend F1+F2 and contract amendments (2026-10-30)
**Built (mock-only, "Demo calendar"):** typed client + strict parsers, ajv `u`-flag validators (R3-07; 5 astral red-team fixtures pass the schema under `u`, so a schema pass is never a TextPolicy pass), MSW mock faithful to the contract, course card + `/courses/{id}/syllabus`, paste and `.txt` upload, polled processing, review with approve/skip/undo/edit/needs-date, batch approve, one-at-a-time, Demo-calendar sync/remove/undo, delete, JSON export, several syllabi per course. Commits 89c009c (F1), af453e9 (F2).
**Found by the real-stack run and decided (Lead):** term dates are sent as a pair (contract amended, row 61, narrowing stated); item PATCH is `application/json` only (row 62); non-upload 415s get a neutral message; `If-Match: *` and lists are rejected (row 63); recurrence line shows the weekday once ("Repeats every Tuesday, Aug 25 to Dec 11.").
**Verified by Lead re-run:** backend 99 syllabus + 241 AI + 835 contract + 22 architecture + 538 integration pass (with the dev API stopped; see DEVELOPMENT.md); web 1726 unit tests, tsc clean, eslint 0 errors, npm audit 0; Playwright `e2e/syllabus.spec.ts` 3/3 against the real API (run by the agent and by the Lead before the final amendments; not re-run after them).
**Not verified:** screen reader, real device/phone, other browsers, human copy review (G4); security review of the upload/delete/export paths; the full Playwright suite was not re-run after Phase 2 UI work. Upload notice is a DRAFT placeholder pending counsel (P2-D5). Please-check approvals always send `acknowledgeCheck` (needs neurodivergent-ux review). Recurrence wording uses full day names (judgement call). Mock checks term fields in a different order than the server (multi-error bodies could differ).
**Gates:** unchanged.
**Full real-stack Playwright after the amendments (API recreated on final code, `--workers=1`, dev-only raised rate limits):** run 1 = 20 passed, 1 failed (a syllabus spec; test name not captured), 2 did not run; runs 2 and 3 = 23/23 passed; the lecture + syllabus specs also passed 12/12 together. Treat run 1 as an unexplained first-run-after-recreate failure (suspect cold start); not reproduced in two reruns.


## Iteration 12 — Redesign, notes after Stop, first GitHub CI, hardening, document-reader stage A (2026-10-31 to 2026-11-02)
**State at the end of this iteration:** everything is on mock or synthetic data. No real recording, AI, Google or Azure call exists. CI on GitHub is green on the sharded pipeline (about 22 minutes, many consecutive green runs; first run was 2026-11-01). Branch protection on `main` requires the aggregate `ci result (all required jobs)` check. Gates: G1 BLOCKED, G2 UNVERIFIED, G3 and G4 NOT_RUN, G5 has green run records but is not passed (no deployment, restore drill or telemetry).

**Product built and verified (Lead re-ran the suites; counts at the last run: syllabus 573, AI 333, document reader 131, architecture 27, contract 870, integration 654, web 3110 unit tests):**
- UI redesign "reading room, second edition" (five themes x light/dark, geometry gate across looks), notes after Stop ("Make notes", PO-18d), redirect after Stop with an informing dialog (PO-19), the syllabus "Dates we noticed" list and dropped-dates note (PO-20b), UTC time-zone fix, phone status bar, fixed site header.
- Real bugs found by the first GitHub runs and fixed at the cause: UTC browsers could not submit a syllabus; a transcript write that lost a deadlock to a session delete closed the audio socket 1011 instead of 4409 (reproduced deterministically; transcript writer, Stop/Pause, course purge, final summary, budget reserve, syllabus sync and item create now retry on deadlock); hydration and font-timing flakes in the screens specs; a test sending frames past an expected close.
- Syllabus server-side defences against a lying extractor, all with deterministic tests: canonical quote re-cut (SBV-01), server-chosen context (SBV-06), server-derived flags, confidence and reason (SBV-10/11/14), date-versus-quote check (SBV-12), date and time matcher fixes (SBV-18, 29, 30, 32, 35, 36, 37), DB check extended to every status (migration S003, SBV-17), DOCX intake sniff (DR-04), end-to-end deletion and export sweep (no leak, no cascade gap).
- Document reader: design written (`docs/architecture/document-reader.md`); stage A (a pure DOCX text extractor, no third-party package, 131 tests, hostile fixtures generated in code) built and NOT wired into the upload pipeline. PDF (PdfPig) and the per-file container sandbox wait for the PO's desk decisions (DR-LICENCE, DR-SANDBOX).

**Security:** findings register at 290+ rows; 0 CRITICAL and 0 HIGH open. Open MEDIUMs are production blockers, not push blockers; the main group is the preconditions for connecting any real extractor (checklist at the top of section 17 of `docs/ai/syllabus-extraction-design.md`). The mock importer's remaining small misreads are recorded as accepted limits of the stand-in (SBV-33, SBV-34b, SBV-36d, SBV-28), with the caveat that the shared date matcher is also the server's check.

**Decisions recorded:** PO-20a..PO-20au in `docs/DECISIONS.md` (Azure for speech, hosting, database and the notes model; no AWS; files stay in Google Docs; Key Vault production only; refuse school-managed Google accounts at connect, detection by the `hd` claim still to be tested; branch protection applied; synthetic documents only).

**Process:** the PO answers items on a local Review Desk (`C:\Dev\ManagerReviewDesk`, outside the public Tether repo, with its own agents and an automatic review run); agent definitions now point at `docs/agents/project-playbook.md`, with a lessons log and a refiner agent. CI lessons are in the playbook (L-STICKY, L-HYDRATE, L-LOCKORDER, L-HELLO and others).

**Waiting on the PO (all on the Review Desk):** PdfPig licence; per-file container sandbox; Word/PDF read scope; what "metadata dropped and counted" means; the Azure account steps (open the account, take screenshots, do not accept any terms); a separate go for the Google sign-in test; "month and year only" lines (T-MONTH-ONLY); export-all and delete-my-account; confirming the content-free audit rows kept on deletion.

**Not verified:** screen reader, real devices, other browsers, human copy review (G4); anything with a real provider; the Trivy and dependency-review jobs have only run on Dependabot pull requests; no deployment, backup/restore drill or telemetry exists.

## Iteration 13 — Cloud POC preparation (2026-11-26, new team; PO-20cf)
**Direction:** new team, priority is a working proof of concept in Azure. Decided in session: Microsoft (Entra) sign-in in front of the web app, deploy on the existing mocks first, Lead sets up GitHub. Gates unchanged.
**Done and committed:** Next 15.5.29 (three new advisories had turned the dependency audit red); bootstrap script fixed (it carried on after a failed `az` step, so a role-assignment replication delay would print DONE with no role; BOM-free temp files); production container images for API and web; POC compose stack; web security headers (HSTS, frame-ancestors, nosniff, Referrer-Policy, Permissions-Policy); Bicep, deploy workflow and the sign-in and secrets scripts (`infra/README.md`). Built by the two seniors on disjoint files, then cross-reviewed; the review fixed a fail-open path in the workflow and an early leak of Azure names into the public log.
**Verified locally (Lead re-ran):** WebSocket upgrades on /hubs and /ingest pass through the Next standalone server; `e2e/lecture.spec.ts` 9/9 against the containers; web tsc, eslint, 3447 vitest, `next build`; `az bicep build`/`lint`, actionlint; preflight gate cases (IP list alone keeps the web internal, half-configured auth and /8 fail).
**Not verified:** anything in Azure. Open questions to settle on the first deploy: whether ACA's documented 240 s request timeout cuts WebSockets (if so, a false "Not connected" banner about every 4 minutes, no audio loss expected); Postgres TLS from the chiseled image (CA bundle checked, handshake not); Easy Auth on WebSocket upgrades; the real monthly cost (estimate USD 21-23, worst case 32 against the USD 25 alert).
**Known POC limits:** dev login behind the gate means anyone signed in can act as any user (synthetic data only); all testers share per-IP rate buckets; an API restart signs everyone out (no persisted key ring); the Entra session lasts 12 hours and a lapse breaks Pause/Stop until reload; the dev-login cookie has no Secure flag in Development (HSTS mitigates).
**Flake seen in CI:** `RealtimeAudioTests.Deleting_a_streaming_session_closes_the_socket...` once closed 1000 instead of 4409 (relay cleanup closes Normal before the delete's cutoff lands). Re-run requested; not fixed.
**First Azure contact (2026-11-26 evening):** the PO ran the bootstrap (resource group, USD 25 budget with alerts, `tether-deployer` with no secret, GitHub trust, Contributor on the group only) and created the GitHub environment `azure-dev` (PO as required reviewer, protected branches only). The Lead stored the three IDs and two generated secrets (never printed) as environment secrets. What went wrong and what changed:
- `az login` needed `--tenant` to prompt for MFA. In cmd, the PowerShell line that points `AZURE_CONFIG_DIR` at the PO's profile does nothing, so the script ran as the agents' read-only identity and stopped at step 1. Both PO scripts now refuse a service-principal sign-in up front. Usage notes cover cmd vs PowerShell and say not to use ISE (it cannot answer the YES prompt).
- `create-signin-app.ps1 -TeamMembers a,b` started through `powershell -File` arrives as one string; it is now split (tested).
- The ghcr.io packages were public from the first push (anonymous pull returned 200), so the make-public step is only a fallback now.
- Deploy run 1 (45924207613), attempt 1: AADSTS700213. The repository has GitHub's immutable OIDC subject on (`repo:Owner@id/Name@id:environment:azure-dev`). The bootstrap now reads the prefix from GitHub and replaced the trust subject on a second run; that run also corrected a typo in the alert address (the budget is updated in place now).
- Attempt 2: sign-in OK, log workspace and Container Apps environment created, then PostgreSQL `SkuNotAvailable` for B1ms in westus3 (not restricted per the capability API; eastus is). The workflow now tries westus3, westus2, centralus for a first server and keeps the region of an existing one. The server name includes the region. Names of refused resources are masked from error text too: attempt 2 printed the refused server's name in the public log, and that name is no longer used.
- Run 45928522029 on 76c55d2 (internal only): GREEN. westus3 refused the database again (`SkuNotAvailable`; its name showed as `***` in the log), westus2 took it. The API is Healthy, and its readiness probe opens a database connection after startup migrations, so Postgres TLS from the chiseled image works (cross-region, westus3 app to westus2 database). The web app is Healthy and an anonymous outside request got 404 (internal). No Failed servers left in the group.
- 240 s idle timeout, read from the code while the run waited: no stream should sit idle that long. The API sets a 30 s WebSocket keep-alive on /ingest (`Program.cs` `UseWebSockets`), the browser invokes hub `Ping` every 30 s (`hubTransport.ts`), and audio frames flow while recording. If ACA's limit is a hard cap on request length rather than idle time, this does not help; a lecture of 10+ minutes in Azure still settles it.
- The PO ran `create-signin-app.ps1` (only the PO assigned so far; others are added with `-TeamMembers` or in Entra). Run 45957101380 on 34a71f4: GREEN. Pass 1 turned sign-in on while internal, pass 2 made the web app public, and the outside check got 401. The Lead re-checked anonymously from outside: browser-style requests to `/`, `/signin` and `/lectures` get 302 to the Microsoft sign-in page for this tenant; `/api/me`, the dev-login POST, the hub negotiate, a WebSocket upgrade on `/ingest` and `/.auth/me` all get 401; plain HTTP gets 301 to HTTPS. **The POC is live behind Entra sign-in.**
- Still not verified: a signed-in person using the app end to end (including the hub and `/ingest` WebSockets through Easy Auth once signed in), a lecture of 10+ minutes, and the real cost. Speech is the replay demo (fixed synthetic script paced by audio timing, `demoSource: true`); AI is the mock.
**Waiting on the PO:** sign in and try the app (course, a 10+ minute lecture, Quick recap, notes); say who else to let in; check the cost in two days.

## Iteration 14 — Go-live: invite-only Google sign-in, API in Production (2026-11-27; PO-20cg, PO-20ch)
**Direction:** the PO asked to make the site "live and working". Decided in session: invite-only first (Google's Testing test users plus Tether's own invite list), then real Azure Speech and Claude right after sign-in (PO-20cg). Later the same day: open findings no longer block the go-live, "try to fix them but move on" (PO-20ch). PO-20ax (export-all and delete-account before any other user) and the gates are unchanged.
**Design:** product-owner stories (`docs/product/go-live-stories.md`); two independent senior proposals, cross-critiques and Lead rulings LD-2026-11-27 (`docs/architecture/proposals/`); converged ADR-022 (`docs/architecture/go-live-signin-adr.md`) and the frozen `auth.v1` contract (`docs/API_CONTRACTS_AUTH.md`). The architect's ADR-021 (export and delete, proposed, about three weeks of work) waits.
**Built (Opus: API and web; Fable: infra, workflow, PO scripts), cross-reviewed, then fixed:** hand-written Google code flow with PKCE and a database state row plus `__Host-` binder cookie; ID token checked with Microsoft.IdentityModel against fixed Google URLs; admission by verified email on the invite list before anything is created; school accounts refused by default (switch, pending PO confirmation); users keyed by `google:` + sub, email index no longer unique; key ring in Postgres with the built-in certificate protection (closes M1-F07); startup refusals for every missing or malformed setting; separate sign-in limits; a content-free forwarded-header measurement for Run A. In Azure the API always runs as Production and dev login cannot start. Workflow access modes `team` (Entra in front), `invited` (Google plus the invite list, public) and `closed` (emergency stop: web ingress internal only, needs no secrets); rollback is `access=team`, never a dev-login release onto a database with Google users; the API moves to a new empty database `tether_live`. PO scripts `set-google-signin.ps1` (hidden prompt; certificate created once) and `set-invites.ps1` (one command; list kept outside the repo).
**Verified locally (agents' and QA's runs, real counts):** API 2,974 tests passed across 7 projects; web tsc clean, eslint 0 errors, vitest 3,484 passed; Playwright `signin.spec.ts` passed; infra case tests 66 preflight and 118 smoke cases passed; az bicep build and lint, actionlint, shellcheck and PowerShell parse clean. QA brought up the local Production stack: all six outside probes passed through the Next proxy; logs held no email, token or secret; 16 startup-refusal cases refused naming only the key. A PFX made by Windows PowerShell 5.1 loads in .NET 10 on Linux (Lead check).
**Not verified:** anything in Azure, GitHub Actions or Google: a real Google sign-in, whether `hd` arrives with sign-in-only scopes, Google's screen for people not on the test list, Easy Auth switching off in place, `az ... @file` for the invite secret, the emergency-stop commands, the new CI job. Screen reader and device checks (G3).
**Open:** GLS-01, one client can use up the shared sign-in start budget (fix after the Run A measurement); export-all and delete-account (PO-20ax) before anyone else; PO questions (school accounts at sign-in, AI budget shared or per person, real speech on prepared audio first, the delete-flow questions in ADR-021 section 11).
**Run A (2026-11-27 to 28):**
- **PO steps done.** In the Google console: the redirect address and a test user. `set-google-signin.ps1` stored the client id, a NEW client secret and the key-ring certificate. `set-invites.ps1` stored one address. The Tether client no longer had a localhost redirect address, so the step 1 wording was fixed (b9a6367).
- **First attempt failed (run 46079398123).** Template validation said "Circular dependency detected". Nothing in Azure changed. The workflow then made the web ingress internal, by design: public ingress had been asked for without a proven gate.
- **Cause.** d4cef87 made the web app wait for the API. After that, an `existing` reference to the web app, used by the optional containerAppOutboundIps firewall mode (off), closed the circle web → api → firewall rules → existing web app.
- **Fix (c6078a1).** That mode now takes its addresses as a parameter. New `infra/scripts/template-cycles.mjs` has case tests and reproduces the circle on the failed template. CI's infra-scripts job now compiles and lints the template and checks it for circles; this passed on the runner.
- **Retry green (run 46083406628, c6078a1).** It took about six minutes. Smoke check, from Azure and from outside:
  - API revision runs Production, healthy, no `Auth__DevLogin__Enabled`, the image this run built.
  - Web app healthy.
  - Entra sign-in on, with the expected registration.
  - An outside request without Microsoft sign-in got 401.
  - The API uses `tether_live`. The trial database `tether` stays on the server, untouched.
- **Verified on 2026-11-28:** the PO's Google sign-in and the forwarded-header measurement. See "Run A checked" below.
- **CI flake, not fixed.** `RealtimeAudioTests.Timecodes_come_from_accepted_sample_counts_not_from_the_client_supplied_offset` failed once on b9a6367, a docs-only commit, with "The remote end closed the connection". The rerun passed.
- **README rewritten** for the app as built (1b39e92). Stale headers turned up in `docs/RELEASE_GATES.md` (2026-10-27), `docs/ARCHITECTURE.md`, `docs/DEVELOPMENT_ROADMAP.md`, `docs/SECURITY.md`, `docs/ops/ci-matrix.md` and the ADR-022 header. A refresh was offered to the PO; gate wording needs the PO.
- **Stale docs refreshed** (the PO said yes):
  - Gate register: G2 to G5 rewritten with current facts. The G1 row is unchanged and carries a note; its wording waits for the PO's OK. No status changed.
  - Architecture index and shape, including the hosted environment.
  - Roadmap, with status per milestone and go-live story.
  - Security: QA read the code and tests and set a status per requirement (18 built and tested, 3 built, 17 partial, 3 not applicable today). Nothing was run, and it is not a sign-off.
  - CI matrix, rebuilt from the workflows and real run timings (a full push run takes 19 to 23 minutes).
  - The dev guide (provider settings, lint commands, flaky tests), the handoff doc, and the ADR-022, `infra/README.md`, `infra/main.bicep` and workflow header lines that still said "not deployed" or "never run".
  - CLAUDE.md: the real repository layout, and the agent names that no longer exist.
- **Found while refreshing:**
  - The Trivy `image-scan` job has failed on every Dependabot PR run read. (Corrected 2026-11-28: the cause was not gosu or the ignore file. See "Trivy fixed" below.)
  - QA noted five issues with no row in the findings register:
    - the default "any Azure service" database firewall rule;
    - the web app's minimal CSP, with no test of the web headers;
    - no test of the Google egress guard;
    - the built app images are never scanned;
    - Container Apps secrets can be read by anyone with Contributor on the group.
  - Four register rows look stale: M2C-08, M2C-29, NEW-03, SBR-03.
- **Trivy fixed (2026-11-28).**
  - **Cause.** The gosu ignores worked. The gate failed on fixable HIGH findings in the upstream image's own `krb5-libs`, `libxml2` and `libxslt`: 19 on 2026-11-15, 26 by 2026-11-27. Yesterday's reading took the 26 for the gosu findings.
  - **No clean tag.** `postgres:16.15-alpine` was built on 2026-11-05 and not rebuilt since. A local scan found no clean 16.15 tag (alpine 26, alpine3.23 26, bookworm 6, trixie 59). gosu was unchanged in all of them, and its ignores expire on 2026-12-01.
  - **Fix.** New `infra/local/postgres-dev.Dockerfile`:
    - starts from the upstream image, pinned by digest;
    - runs `apk upgrade`;
    - runs as the `postgres` user, with gosu removed.
  - **Where it is used.** It is the database of all three compose files, and so of every CI job. `image-scan` builds it with compose and gates on it with no ignore list. `.trivyignore.yaml` is deleted. Dependabot now watches `infra/local`, and stays on Postgres 16.
  - **Checked locally:**
    - Image scan: 0 HIGH or CRITICAL.
    - Config scan: clean. It reads only the four Dockerfiles, so the step name "compose and workflows" was wrong and was corrected.
    - actionlint and the compose configs: clean.
    - A fresh volume initializes, with no process running as root.
    - A volume made by the upstream image opens with its data.
  - **On GitHub:** PR #26 CI run 46166163936 passed every job. The Trivy job was green for the first time: 0 findings in the dev database image, with no ignore list, and 0 in the four Dockerfiles. Merged as 6c7e226.
- **Findings register pass** (QA, reviewed by the Lead):
  - New: SST-01 (the database firewall admits any address inside Azure, MEDIUM), SST-02 (no test of the Google egress guard's refusal, LOW), SST-03 (the deployed images are never scanned, MEDIUM), SST-04 (Container Apps secrets, MEDIUM).
  - M2C-29 now records the web CSP gaps. M2C-08 and SBR-03 are FIXED-VERIFIED. NEW-03 and SBR-01 are corrected.
  - Unresolved: 0 CRITICAL or HIGH, 51 MEDIUM, 95 LOW.
- **PO-20ci.** The PO confirmed that no one else has access to the Azure subscription or the resource group, and accepted Container Apps secrets for the trial. SST-04 is DEFERRED-WITH-REASON until someone else gets Azure access, or production.
- **Actions history cleaned up** (the PO chose option A). Deleted 121 runs that had failed or been cancelled, that no tracked file cites, and that were not deploy runs: 63 CI failures, 40 CI cancellations, 14 CodeQL failures, 1 CodeQL cancellation and 3 Dependabot failures. Kept: all 30 cited runs, all 5 deploy runs and every green run. 253 runs remain. The workflows themselves were all in use, so none was removed.
- **Dependabot fix.** The docker-compose job failed (run 46167965458, kept as the record): after 6c7e226 it looked up `tether-dev-postgres` on Docker Hub, but that image is only built locally. The compose entry now ignores it. The base image is still watched through `infra/local`, which already proposed postgres 16.16 (PR #27).
- **Run A checked by the PO (2026-11-28).**
  - Google first answered `Error 400: redirect_uri_mismatch`. The API sent the address the setup script prints (read from the container app), so the address registered on the Google client was wrong. The PO replaced it, and the sign-in worked.
  - Sign out and sign in again worked. The sign-in page shows only the Google button.
  - The PO deleted the old client secret.
- **Forwarded-header measurement (ADR-022 R6).**
  - The PO's 9 requests (the first 20 samples of API revision 2) all had the same shape: one X-Forwarded-For entry, a public IPv4 address, from a private connecting peer, with X-Forwarded-Proto and X-Forwarded-Host present.
  - After Run B the Lead sent three anonymous requests carrying no fake address, one fake and two fakes (all private). The API saw `[public]`, `[private, public]` and `[private, private, public]`.
  - So Azure's public ingress always adds the real address last and keeps whatever the client sent to its left.
- **GLS-01 ruling (LD-2026-11-28).** Trust exactly one hop: the last X-Forwarded-For entry, and only from a private-range peer. The fix:
  - set `Security:TrustedProxyNetworks` to the private IPv4 ranges (the code already uses ForwardLimit 1);
  - give sign-in starts a per-client budget ahead of the shared one.
  The API has no public ingress, so only Azure's ingress can be that peer. Not built yet; GLS-01 stays OPEN.
- **Run B** (access=invited, gate only).
  - The first dispatch (46172687226) was cancelled before approval. Main was ahead of the live release, so a gate-only run without `release_sha` would have been refused by design (`infra/scripts/live-rules.sh`), after the PO's approval.
  - Run 46173626699, with `release_sha` set to c6078a1 (the live release), was green, and all six outside probes passed.
  - The PO checked in a private window: the sign-in page appears with no Microsoft prompt, and Google sign-in works.
- **Run R** (access=team, gate only, no `release_sha`; the rollback keeps the live images by itself), run 46174964381: green. It took about 6 minutes from approval (18:17:14 UTC) to the end of the checks (18:23:11). The Microsoft gate answered 401 from outside.
- **Run B'** (access=invited, gate only, `release_sha` c6078a1), run 46175617600: green in about 6 minutes, and every probe passed.
- **Result.** The site is public and invite-only since 2026-11-28. Only the PO is on the invite list (PO-20ax).
- Each gate-only run also started a new API revision (revisions 3, 4 and 5), not only a new website revision.
- **Dependabot cleared (PO-20cj).**
  - Merged after green CI: #30 (web test tooling, minor and patch), #31 (.NET patch updates including EF Core 10.0.15 and Npgsql 10.0.4) and #29 (Alpine 3.24 for the rehearsal tools image).
  - Closed as major version updates, to be planned work: #28 (Node 26), #15 (.NET SDK 11), #11 (GitHub Actions, mostly majors), #5 (Tailwind 4), #4 (Next 16) and #3 (ESLint 10).
  - Closed as superseded by #31: #24.
  - #27 (postgres 16.16-alpine for the dev database) is waiting on a CI run. Its first run failed a flaky focus test in `stop-move.spec.ts` (`docs/ops/ci-matrix.md`).
  - None of this is deployed until the next deploy run.
- **G1 wording kept (PO-20cj).** The PO chose to keep the gate's current wording; the proposed text is not applied. G1 stays BLOCKED.
- **GLS-01 fix built** (branch `fix/gls-01-per-client-signin`). Opus built it. Fable reviewed it three times (no finding above LOW; the last pass: ship). QA verified it twice. The changes:
  - **One trusted hop.** The API trusts only the last X-Forwarded-For entry, and only from a private-range peer (10/8, 172.16/12, 192.168/16, 100.64/10): X-Forwarded-For only, ForwardLimit 1. It refuses to start with `ASPNETCORE_FORWARDEDHEADERS_ENABLED`.
  - **Per-client starts.** Each client gets 20 sign-in starts a minute (PO-20ck) before the global 300. With trust on, starts with no usable client address share one bucket of 20 and log a warning, so a change in Azure's header chain shows up instead of reopening GLS-01.
  - **Health checks.** `/health/*` is answered only to requests carrying no forwarded header (Azure's probes go straight to the container). The first allowed probe logs its address range once, so the probe source gets measured.
  - **Internal ingress enforced.** The release guard, a text tripwire, refuses a template where an app that trusts forwarded headers is not literally internal. A new live check after every deploy confirms the API's ingress is internal. The deploy plan step now reads the commit's whole `infra/` folder, so modules are checked too.
  - **Local rehearsal.** Its TLS front now appends the client address the way Azure's ingress does. The rehearsal ran with all six probes passing.
  - **Counts.** API 3,031 passed (base 2,974); infra cases 194 smoke (base 118), 6 tls-proxy, 66 preflight, 6 template-cycles. Mutants for each new rule were killed.
  - **Status.** GLS-01 is FIXED-UNVERIFIED until a deploy and the live checks in its register row, each needing the PO's OK.
  - **Follow-ups, not built:**
    - the invalid-callback bucket is still global;
    - IPv6 starts are keyed per /64;
    - deliberately obfuscated names (ternary or `union` around a split name) still pass the guard;
    - no E2E test runs with trust on;
    - no test pins Next.js passing X-Forwarded-For through unchanged.
- **GLS-01 deployed and verified live.** Merged as 0e55e65 after green CI. Deploy run 46190067815 (access=invited, approved by the PO) passed every check, including the new ones (API ingress internal, no trust setting on the web app, health not reachable from outside). The logs measured both open points: Azure's health probes come from 127.0.0.0/8, and the API's peer is in 100.64.0.0/10 and trusted. Live checks, each with the PO's OK (05:48 to 05:57 UTC):
  - **One client.** A three-minute loop of starts got exactly 20 allowed, then 429, in each of three minutes (386 requests).
  - **A second network.** During the loop the PO's phone on cellular reached Google's account screen three times. One start fell entirely inside a stretch in which the Lead's client was refused. The logs show two `signed_in` and one `not_invited` (another Google account picked: the invite check also held live).
  - **Forged headers.** A fake X-Forwarded-For entry, or two X-Forwarded-For lines: still 20, then refused, and only after the client's own window reset. `Connection: X-Forwarded-For` is refused with 400 by Azure's ingress before it reaches the app: stricter than the bar, recorded on the register row with the Lead's judgement.
  - **Health from outside.** Dot-segment paths got 404, `/api/health/live` 401, with the Connection header 400. Nothing answered 2xx. No shared-bucket warning in the logs.
  - **Status.** GLS-01 is FIXED-VERIFIED. Register: open MEDIUM 50 (with GR-1), unresolved 145. Not tested: HTTP/2 and IPv6 clients.
  - **Follow-ups added:** narrow the trusted networks to the measured 100.64.0.0/10; add the `Connection: X-Forwarded-For` variant (expect 400, no 2xx) to the smoke check's health probe.

**Next (each deploy approved by the PO):**
1. Export-all and delete-account (ADR-021, PO-20ax) before anyone else is invited.
2. Real Azure Speech and Claude after the PO accepts the vendor terms in person.
3. The emergency stop (`closed`) has never run in Azure. Rehearse it when the PO wants.
4. GLS-01 follow-ups (above), none blocking.

## Iteration 15 — Export all and delete everything (2026-11-29; PO-20ax, ADR-021)

**Decided:**
- **PO-20cl.** The PO answered ADR-021's four questions, each with the recommended option: a sign-in within 10 minutes before deleting; a new, empty account after signing in again; the three new lines as DRAFT; no operator delete script until before open sign-up.
- **Design check.** Both seniors checked ADR-021 against the code on their own and agreed on the main changes. Each then checked the merged contract for blocking issues: ten in all, every one fixed in the text.
- **LD-2026-11-29.** ADR-021 is accepted with amendments, and `docs/API_CONTRACTS_ACCOUNT.md` (account.v1) is frozen:
  - erasure is one transaction (READ COMMITTED, 15 s deadline), with no queue, worker or 202;
  - the five evidence tables get a deferred foreign key, so a late evidence row cannot outlive the account;
  - "sign in again" uses the ordinary Google sign-in;
  - the live-lecture refusal comes before the sign-in check;
  - exporters work per item;
  - ZIP streaming goes through an async pump (.NET 10 still writes synchronously when an entry closes; both seniors measured it);
  - a 100 MB cap.
- **Told to the PO.** The 10-minute rule stops a copied cookie, not someone at an unlocked laptop where Google is still signed in. An invite is removed only after the student has deleted.

**Built: erasure half and web (branch `feat/account-export-delete`, not on main and never deployed before the export exists):**
- **Backend (Opus).**
  - The SharedKernel ports for erasure and export; the counted JSON reader moved to SharedKernel.
  - The account.v1 API schemas and 39 fixtures.
  - Migrations M011 and S004: delete orphan evidence, then add deferred foreign keys on the five evidence tables.
  - `GET /me/data-controls` and `POST /me/erasure` as frozen. `POST /me/export` answers 501 until the export slice.
- **Web (Fable).**
  - `/settings` "Your data": the download, the two-step delete, re-sign-in through the ordinary sign-in with a same-account check, and the 20 s no-answer rule.
  - A public `/deleted` page.
  - The Settings link sits in Preferences > Account.
- **Reviews, each by the senior who did not build that part.**
  - Erasure review (Fable): ship after fixes; 1 MEDIUM and 11 LOW.
  - Web review (Opus): ship after fixes; 2 MEDIUM and 11 LOW.
  - All MEDIUM and most LOW were fixed. Eight LOW were accepted with reasons (findings register).
  - Fixing AER-01 found a real defect: a dead connection went back to the pool after an unanswered COMMIT. It is fixed and tested.
- **QA: PASS WITH ISSUES** (`docs/qa/account-erasure-qa.md`). Every reported fix confirmed.
  - .NET 3,101 passed, 0 failed (base 3,031).
  - Web vitest 3,716 passed (base 3,484).
  - Playwright `account.spec.ts` 3 passed, plus the download test failing as expected on 501 (now `test.fixme`). `signin`, `delete` and `courses` specs: 20 passed, 1 skipped by the spec.
  - 20 break attempts, no half-done delete. Bystander users were byte-identical before and after.
- **Register:** 27 rows added, none open above LOW. 360 findings, 155 unresolved.
- **New DRAFT lines for the PO:**
  - "You signed in as a different account. Nothing was deleted."
  - "Still working. Keep this page open."
  - "We did not get an answer, so we could not confirm whether your data was deleted. Try again when you like."
  - "Try again later. Nothing was changed."
- **Not run:** a real screen reader or phone; real Google re-sign-in; the 10-minute window by clock (tested by setting `created_at`).

**Built: the export half (same branch; f2e2ac1, 76f39b6, 252f4ab):**
- **Endpoint.** `POST /me/export` streams a ZIP of JSON plus readable HTML pages from one snapshot, through an async pump, with the manifest last. It has its limits (a bucket, in-flight and per-hour), a size pre-check (`export_too_large`), and an erasure aborts it.
- **Exporters.** One per module, each owner-scoped and measured; every table is exported or excluded with a reason (test).
- **Pages.** Encoded on the server, with the CSP meta tag first, relative links only, and provenance labels: AI only on AI output, one origin line per syllabus item.
- **Review (Fable): ship after fixes.** 2 MEDIUM: memory at the caps, and the provenance labels. 11 LOW. All 13 fixed.
- **Memory at all caps,** in a 512 MiB / 0.25 CPU container: peak working set 273 to 279 MiB, about 60 s, ZIP 172 MiB.
- **Typical size.** A synthetic semester (40 one-hour lectures) is a 4 MB ZIP, made in under a second on the local stack.
- **QA: PASS WITH ISSUES** (`docs/qa/account-export-qa.md`). 4 LOW, below.
  - .NET 3,206 passed, 1 skipped (opt-in caps).
  - Vitest 3,716 passed.
  - Playwright 31 passed, 1 skipped.
  - Break attempts held: Origin and Fetch Metadata, limits, export while recording, erasure during a 100 MB export (the stream dies with no end record), no cross-user data, no identifying log line.
  - 4 real archives checked by hand.
- **CI** is green on 252f4ab, the secret scan included (58990b9 allow-listed made-up fixture values, scoped as before).
- **Register:** 44 account.v1 rows in all, none open above LOW. 377 findings, 157 unresolved.

**Open, all LOW (QA-AX):**
- 01: the abort reason is logged as `client_gone`.
- 02: "Status: read" wording.
- 03: recap bullets shown as one paragraph.
- 04: two at-cap exports at once on the hosted replica are unmeasured.

**Not run:** screen readers and a human read of the pages (G3, G4); real Google re-sign-in; anything in Azure.

**Merged and deployed (2026-11-29, the PO's go):**
- PR #33 merged to main as b911a0e.
- Deploy run 46286481068 on b911a0e, access `invited`, approved by the PO. All three jobs passed.
- Revisions: `tether-api--0000007` and `tether-web--0000008`, both Healthy.
- The smoke check passed in full:
  - Production, internal API;
  - no Entra layer;
  - dev login absent;
  - Google sign-in start and callback;
  - HSTS on the sign-in page.
  
  It does not cover an invited person using the app end to end.
- At start-up, the API log shows M011 and then S004 applied. The log query found 44 lines and none with an exception, `fail:` or `crit:` (read-only query).
**Live check 1: export and delete on a throwaway account (2026-11-29, the PO in person; logs read-only):**
- The PO invited a second Google account of their own, signed in, made a course and a demo lecture, exported, and deleted.
- **Export:** 9 files and 11,247 bytes, holding 1 course and 1 lecture, made in 2.2 s. The PO opened the pages and found them correct.
- **Delete:** finished in one attempt, in 420 ms. It removed 1 lecture and 2 sign-in sessions, and 0 exports were cut off. The PO landed on the deleted page.
- **The 10-minute rule through real Google:** the delete came 44 minutes after the first sign-in, and the log shows a fresh Google sign-in 4 s before the delete went through.
  - That fits the app's own "sign in again" step: 4 s is too short to have signed in by hand and then gone through Settings and both delete steps.
  - It is an inference from the log. Nobody has yet seen the prompt on screen.
- **Errors:** no exception, `fail:`, `crit:` or `warn:` line in either app.
- **Clean-up:**
  - The PO signed in with the throwaway once more, which made a new, empty account as PO-20cl says.
  - The PO then removed the throwaway from the invite list without deleting that account. The API restart signed it out.
  - **The PO chose to leave that empty account in place.** It holds only that account's Google id, address and name.
  - The invite list is back to the PO alone.

**Live check 1, second run (2026-11-30, the PO; logs read-only):**
- **Invite again.** The PO re-invited the throwaway. Before the restart that applied it, Tether refused the account with `not_invited`. After it, the API started with 2 invite entries.
- **Same account.** The throwaway signed in and landed in the empty account left from the first run.
- **Data.** The PO made data, including a Demo Doc export.
- **A second sign-in** came 3.5 minutes later. The PO says they did it themselves, so the app did not ask early.
- **The delete** came 1.4 minutes after that. It finished in one attempt (402 ms) and removed 3 sign-in sessions, the one from the first run included. The leftover account from the first run is gone.
- **Removing the invite:** the API restarted with 1 entry. The throwaway's next sign-in was refused with `not_invited`.
- **Errors:** none in either app.
- **The 10-minute rule was not exercised in this run.** No delete came more than 10 minutes after a sign-in.

**Decided after the checks:**
- **PO-20cm:** the first run's log is enough evidence for the 10-minute rule.
- **PO-20cn:** the AI caps are one shared total, plus a per-person daily limit. The live microphone may feed real speech, for a person's own voice only, after their own consent screen. G1 stays BLOCKED.

**Next:**
1. S5, real Speech and Claude: independent design proposals from both seniors, plus a dated re-check of the vendor facts. No real call is made before the PO accepts the terms in person.
2. The PO's go on inviting others (PO-20ax): export and delete now work live.
3. QA-AX-04, two at-cap exports at once on the hosted replica, if wanted.
