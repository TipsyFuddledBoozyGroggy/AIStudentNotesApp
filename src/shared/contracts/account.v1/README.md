# account.v1 (download a copy of your data, delete everything)

JSON Schema (draft 2020-12) for `docs/API_CONTRACTS_ACCOUNT.md` (ADR-021 as amended by LD-2026-11-29). **Frozen.** Changes inside v1
are additive only and change the document first. Where this folder and the document disagree, the document wins and this is a bug.

```
account-common.schema.json           $defs: uuid, instant (a byte-identical copy of auth.v1 timestamp), count
account-problem.schema.json          the closed code set of contract section 6, each code pinned to its status, title and detail
account-data-controls.schema.json    GET  /api/v1/me/data-controls (200)
account-export-request.schema.json   POST /api/v1/me/export (body)
account-erasure-request.schema.json  POST /api/v1/me/erasure (body)
account-erasure-response.schema.json POST /api/v1/me/erasure (200)
export-manifest.schema.json          manifest.json, the last entry of the ZIP: format, generatedAt, counts, path, size and SHA-256 per file, complete
export-account.schema.json           data/account.json
export-courses.schema.json           data/courses.json
export-lecture.schema.json           data/lectures/<sessionId>.json: one member per module part (lecture, consent, transcript, ai, docs)
export-syllabus.schema.json          data/syllabi/<syllabusId>.json: syllabus.v1 syllabus-export, plus canonicalText | canonicalTextRemovedAt, audit
export-records.schema.json           data/records.json: lecture audit and consent evidence, AI usage, docs audit, syllabus decision audit
fixtures/valid/  fixtures/invalid/   {schema}--{case}.json; each export file schema has a maximal valid fixture ({schema}--maximal.json)
```

Every object has `additionalProperties: false`. The API schemas (`account-*`) carry no email, display name, Google subject, title, user
id or login-session id. The export file schemas (`export-*`) describe files that exist only inside the ZIP body (contract section 1), so
they carry the student's own names, titles and text, and never a user id, login-session id, audio ticket, idempotency key or hash,
cookie or key-ring entry. The export schemas reference `lecture.v1` (citations, catch-up, notes sections), `syllabus.v1` (the syllabus
export, ids) and `docs.export.v1` (Demo Doc blocks, ids) by their `$id`; a validator must load those folders too.

Build state: the export core writes `data/account.json`, `data/courses.json` and `manifest.json` (run 1). `export-lecture`,
`export-syllabus` and `export-records` were written with the core, before their exporters (run 2); the archive leaves out a file no
module has written to, so an archive from run 1 contains no lecture, syllabus or records file.

Tests: `src/api/tests/Tether.ContractTests/AccountContractTests.cs` (schemas and fixtures, the document's tables),
`src/api/tests/Tether.IntegrationTests/AccountErasureTests.cs` and `AccountExportTests.cs` (real responses and real archive entries
validated against these schemas).
