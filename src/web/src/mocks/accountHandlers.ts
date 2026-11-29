import { http, HttpResponse } from "msw";
import * as db from "./db";
import { removeDocsFor } from "./docsDb";
import { removeAllFor as removeSyllabiFor } from "./syllabusDb";
import { storedZip } from "./zip";

// account.v1 (docs/API_CONTRACTS_ACCOUNT.md) for the MSW mock: dev mock mode and tests. Mock only, synthetic data only;
// NOT the real backend. Order of checks as the contract's section 1 where the mock can tell: session (401), strict body
// (400), then the route's own checks. A lecture cannot be live in the mock, so `liveLecture` is always null here; tests
// that need it (or 409, 413, 429, a cut stream) override the handler.

const P = "*/api/v1";
const WINDOW_SECONDS = 600;

function problem(status: number, code: string, detail: string) {
  return HttpResponse.json(
    { type: `https://errors.tether.invalid/${code}`, title: detail, status, code, detail },
    { status, headers: { "Content-Type": "application/problem+json" } },
  );
}
const unauth = () => problem(401, "unauthenticated", "Please sign in.");
const invalid = () => problem(400, "validation_failed", "The request was invalid.");

const isObject = (v: unknown): v is Record<string, unknown> => typeof v === "object" && v !== null && !Array.isArray(v);
const onlyKeys = (o: Record<string, unknown>, keys: string[]) => Object.keys(o).length === keys.length && keys.every((k) => k in o);

/** The mock archive: readable stand-ins and a manifest written last. Not the real layout's content. */
export function mockExportZip(now: Date = new Date()): Uint8Array {
  const courses = db.listCourses();
  const generatedAt = now.toISOString();
  return storedZip([
    { name: "README.txt", text: "Tether mock export. Synthetic stand-in data from the in-browser mock, not the real archive.\n" },
    { name: "data/courses.json", text: JSON.stringify({ courses }, null, 2) },
    { name: "manifest.json", text: JSON.stringify({ format: "tether.export.v1", generatedAt, counts: { courses: courses.length }, complete: true }, null, 2) },
  ]);
}

export const accountHandlers = [
  http.get(`${P}/me/data-controls`, () => {
    if (!db.currentUser()) return unauth();
    const left = Math.max(0, WINDOW_SECONDS - db.sessionAgeSeconds());
    return HttpResponse.json({
      recentSignIn: { fresh: left > 0, secondsLeft: left, windowSeconds: WINDOW_SECONDS },
      liveLecture: null,
      googleCopiesPossible: false,
    });
  }),

  http.post(`${P}/me/export`, async ({ request }) => {
    if (!db.currentUser()) return unauth();
    const body: unknown = await request.json().catch(() => undefined);
    if (!isObject(body) || Object.keys(body).length !== 0) return invalid();
    const now = new Date();
    return new HttpResponse(mockExportZip(now), {
      status: 200,
      headers: {
        "Content-Type": "application/zip",
        "Content-Disposition": `attachment; filename="tether-data-${now.toISOString().slice(0, 10)}.zip"`,
        "Cache-Control": "no-store",
      },
    });
  }),

  http.post(`${P}/me/erasure`, async ({ request }) => {
    if (!db.currentUser()) return unauth();
    const body: unknown = await request.json().catch(() => undefined);
    const ok = isObject(body) && onlyKeys(body, ["confirm"]) && isObject(body.confirm) && onlyKeys(body.confirm, ["deleteEverything"]) && body.confirm.deleteEverything === true;
    if (!ok) return invalid();
    if (db.sessionAgeSeconds() > WINDOW_SECONDS) return problem(403, "reauth_required", "Sign in again to continue.");
    const email = db.eraseCurrentUser();
    if (email !== null) {
      removeSyllabiFor(email);
      removeDocsFor(email);
    }
    return HttpResponse.json({ state: "deleted" });
  }),
];
