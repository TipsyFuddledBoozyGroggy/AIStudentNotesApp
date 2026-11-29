# account.v1 (download a copy of your data, delete everything)

JSON Schema (draft 2020-12) for `docs/API_CONTRACTS_ACCOUNT.md` (ADR-021 as amended by LD-2026-11-29). **Frozen.** Changes inside v1
are additive only and change the document first. Where this folder and the document disagree, the document wins and this is a bug.

```
account-common.schema.json           $defs: uuid, instant (a byte-identical copy of auth.v1 timestamp), count
account-problem.schema.json          the closed code set of contract section 6, each code pinned to its status, title and detail
account-data-controls.schema.json    GET  /api/v1/me/data-controls (200)
account-export-request.schema.json  POST /api/v1/me/export (body)
account-erasure-request.schema.json  POST /api/v1/me/erasure (body)
account-erasure-response.schema.json POST /api/v1/me/erasure (200)
fixtures/valid/  fixtures/invalid/   {schema}--{case}.json
```

To come with the export slice (contract section 7; not in this folder yet, and the contract test lists them as missing on purpose):
`export-manifest`, `export-account`, `export-courses`, `export-lecture`, `export-syllabus`, `export-records`, and the maximal export
fixtures (one file per schema).

Every object has `additionalProperties: false`. No schema carries an email, a display name, a Google subject, a title, a user id or a
login-session id. Tests: `src/api/tests/Tether.ContractTests/AccountContractTests.cs` (schemas and fixtures, the document's tables) and
`src/api/tests/Tether.IntegrationTests/AccountErasureTests.cs` (real responses validated against these schemas).

Until the export slice, `POST /me/export` answers `501` with code `not_implemented` after every check of contract section 1; that
placeholder is not part of the contract and is not in `account-problem`.
