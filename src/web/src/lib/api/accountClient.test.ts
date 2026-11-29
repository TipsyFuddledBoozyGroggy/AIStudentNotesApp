import { http, HttpResponse } from "msw";
import { hasZipEndRecord } from "@/lib/account/zip";
import * as db from "@/mocks/db";
import { server } from "@/mocks/server";
import { seedSyllabus, listForCourse } from "@/mocks/syllabusDb";
import { exportFileName, parseDataControls } from "./client";
import { ApiError } from "./errors";
import { api } from "./index";

// account.v1 (docs/API_CONTRACTS_ACCOUNT.md) through the real client and the MSW mock: what is sent, and how each
// answer is read. The backend routes are built separately; these pin the web side of the frozen contract.

const P = "*/api/v1";
const SESSION = "0b7e8a52-3c1d-4f6a-9b2e-5d4c3b2a1f00";
const controls = (over: Record<string, unknown> = {}) => ({
  recentSignIn: { fresh: true, secondsLeft: 540, windowSeconds: 600 },
  liveLecture: null,
  googleCopiesPossible: false,
  ...over,
});
const problem = (status: number, code: string, detail: string, headers: Record<string, string> = {}) =>
  HttpResponse.json({ type: `https://errors.tether.invalid/${code}`, title: detail, status, code, detail }, { status, headers: { "Content-Type": "application/problem+json", ...headers } });
const caught = async (p: Promise<unknown>) => {
  try {
    await p;
  } catch (e) {
    return e as ApiError;
  }
  throw new Error("expected a rejection");
};

describe("GET /me/data-controls", () => {
  it("reads the contract shape, and ignores members a later additive change may add", () => {
    expect(parseDataControls(controls())).toEqual(controls());
    expect(parseDataControls(controls({ liveLecture: { sessionId: SESSION } }))?.liveLecture).toEqual({ sessionId: SESSION });
    expect(parseDataControls({ ...controls(), somethingNew: 1 })).toEqual(controls());
  });

  it("not fresh always means nothing left to count down", () => {
    expect(parseDataControls(controls({ recentSignIn: { fresh: false, secondsLeft: 30, windowSeconds: 600 } }))?.recentSignIn).toEqual({ fresh: false, secondsLeft: 0, windowSeconds: 600 });
  });

  it.each([
    ["not an object", "nope"],
    ["no recentSignIn", { liveLecture: null, googleCopiesPossible: false }],
    ["fresh is not a boolean", controls({ recentSignIn: { fresh: "true", secondsLeft: 10, windowSeconds: 600 } })],
    ["secondsLeft above the window", controls({ recentSignIn: { fresh: true, secondsLeft: 601, windowSeconds: 600 } })],
    ["secondsLeft is not a whole number", controls({ recentSignIn: { fresh: true, secondsLeft: 1.5, windowSeconds: 600 } })],
    ["secondsLeft is negative", controls({ recentSignIn: { fresh: true, secondsLeft: -1, windowSeconds: 600 } })],
    ["liveLecture is absent", { recentSignIn: controls().recentSignIn, googleCopiesPossible: false }],
    ["a session id that is not a uuid (it becomes part of a link)", controls({ liveLecture: { sessionId: "../../signin" } })],
    ["a session id with a scheme", controls({ liveLecture: { sessionId: "javascript:alert(1)" } })],
    ["googleCopiesPossible is not a boolean", controls({ googleCopiesPossible: "false" })],
  ])("refuses %s", (_name, raw) => {
    expect(parseDataControls(raw)).toBeNull();
  });

  it("a 200 that does not match is refused like no answer (status 0), never half used", async () => {
    server.use(http.get(`${P}/me/data-controls`, () => HttpResponse.json({ recentSignIn: { fresh: true } })));
    const e = await caught(api.getDataControls());
    expect(e).toBeInstanceOf(ApiError);
    expect([e.status, e.code, e.isNetwork]).toEqual([0, "malformed_response", true]);
  });

  it("the mock: a new sign-in is fresh and counts down; an old one is not; signed out is 401", async () => {
    expect((await caught(api.getDataControls())).status).toBe(401);
    db.signIn("student@example.invalid");
    const fresh = await api.getDataControls();
    expect(fresh.recentSignIn.fresh).toBe(true);
    expect(fresh.recentSignIn.secondsLeft).toBeGreaterThan(590);
    expect(fresh).toMatchObject({ liveLecture: null, googleCopiesPossible: false });
    db.ageSession(601);
    expect((await api.getDataControls()).recentSignIn).toEqual({ fresh: false, secondsLeft: 0, windowSeconds: 600 });
  });
});

describe("POST /me/export", () => {
  it("sends POST with the JSON body {} and receives a complete archive with the contract's file name", async () => {
    db.signIn("student@example.invalid");
    let seen: { method: string; type: string | null; body: string } | null = null;
    server.events.on("request:start", async ({ request }) => {
      if (new URL(request.url).pathname.endsWith("/me/export")) seen = { method: request.method, type: request.headers.get("Content-Type"), body: await request.clone().text() };
    });
    const { blob, fileName } = await api.exportAccountData();
    server.events.removeAllListeners();
    expect(seen).toEqual({ method: "POST", type: "application/json", body: "{}" });
    expect(fileName).toMatch(/^tether-data-\d{4}-\d{2}-\d{2}\.zip$/);
    expect(await hasZipEndRecord(blob)).toBe(true);
  });

  it("the file name is taken from the header only in the exact contract shape", () => {
    expect(exportFileName('attachment; filename="tether-data-2026-11-29.zip"')).toBe("tether-data-2026-11-29.zip");
    for (const bad of [null, "", "attachment", 'attachment; filename="notes.exe"', 'attachment; filename="../tether-data-2026-11-29.zip"', 'attachment; filename="tether-data-2026-11-29.zip.html"', "attachment; filename=tether-data-2026-11-29.zip"]) {
      expect([bad, exportFileName(bad)]).toEqual([bad, "tether-data.zip"]);
    }
  });

  it("413 export_too_large and 429 with Retry-After keep their code and seconds", async () => {
    db.signIn("student@example.invalid");
    server.use(http.post(`${P}/me/export`, () => problem(413, "export_too_large", "Your data is too large to download in one file.")));
    const big = await caught(api.exportAccountData());
    expect([big.status, big.code]).toEqual([413, "export_too_large"]);
    server.use(http.post(`${P}/me/export`, () => problem(429, "rate_limited", "Too many requests. Please slow down.", { "Retry-After": "1800" })));
    const limited = await caught(api.exportAccountData());
    expect([limited.status, limited.code, limited.retryAfterSeconds]).toEqual([429, "rate_limited", 1800]);
    server.use(http.post(`${P}/me/export`, () => problem(429, "rate_limited", "Too many requests. Please slow down.", { "Retry-After": "Wed, 21 Oct 2026 07:28:00 GMT" })));
    expect((await caught(api.exportAccountData())).retryAfterSeconds).toBeNull();
  });

  it("the mock refuses a body with members, and an anonymous caller", async () => {
    expect((await caught(api.exportAccountData())).status).toBe(401);
    db.signIn("student@example.invalid");
    const res = await fetch("http://localhost/api/v1/me/export", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ all: true }) });
    expect(res.status).toBe(400);
  });
});

describe("POST /me/erasure", () => {
  it("sends exactly {\"confirm\":{\"deleteEverything\":true}}; the mock deletes the account's data and ends the session", async () => {
    db.signIn("student@example.invalid");
    const course = db.addCourse({ name: "Synthetic course" });
    seedSyllabus("student@example.invalid", course.id, "ready");
    expect(listForCourse("student@example.invalid", course.id)).toHaveLength(1);
    let body: string | null = null;
    server.events.on("request:start", async ({ request }) => {
      if (new URL(request.url).pathname.endsWith("/me/erasure")) body = await request.clone().text();
    });
    await expect(api.eraseAccount()).resolves.toBeUndefined();
    server.events.removeAllListeners();
    expect(body).toBe('{"confirm":{"deleteEverything":true}}');
    expect((await caught(api.getMe())).status).toBe(401);
    db.signIn("student@example.invalid"); // signing in again: a new, empty account (PO-20cl 2)
    expect(db.listCourses()).toEqual([]);
    expect(listForCourse("student@example.invalid", course.id)).toEqual([]);
  });

  it.each([
    ["deleteEverything false", { confirm: { deleteEverything: false } }],
    ["true as a string", { confirm: { deleteEverything: "true" } }],
    ["an extra member", { confirm: { deleteEverything: true }, also: 1 }],
    ["an extra member inside confirm", { confirm: { deleteEverything: true, also: 1 } }],
    ["an empty object", {}],
  ])("the mock refuses %s with 400 and deletes nothing", async (_name, body) => {
    db.signIn("student@example.invalid");
    db.addCourse({ name: "Synthetic course" });
    const res = await fetch("http://localhost/api/v1/me/erasure", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) });
    expect(res.status).toBe(400);
    expect(db.listCourses()).toHaveLength(1);
  });

  it("the mock refuses an old sign-in with 403 reauth_required and deletes nothing", async () => {
    db.signIn("student@example.invalid");
    db.addCourse({ name: "Synthetic course" });
    db.ageSession(601);
    const e = await caught(api.eraseAccount());
    expect([e.status, e.code]).toEqual([403, "reauth_required"]);
    expect(db.listCourses()).toHaveLength(1);
  });

  it.each([
    ["an empty 200", () => new HttpResponse(null, { status: 200 })],
    ["a 200 web page", () => new HttpResponse("<html>Sign in to the network</html>", { status: 200, headers: { "Content-Type": "text/html" } })],
    ["a 200 with another state", () => HttpResponse.json({ state: "deleting" })],
  ])("%s is not a delete: it rejects as no answer", async (_name, answer) => {
    db.signIn("student@example.invalid");
    server.use(http.post(`${P}/me/erasure`, answer));
    const e = await caught(api.eraseAccount());
    expect([e.status, e.code]).toEqual([0, "malformed_response"]);
  });

  it("an aborted request rejects as a network error, and a 409 keeps its code", async () => {
    db.signIn("student@example.invalid");
    const ctl = new AbortController();
    ctl.abort();
    expect((await caught(api.eraseAccount({ signal: ctl.signal }))).isNetwork).toBe(true);
    server.use(http.post(`${P}/me/erasure`, () => problem(409, "invalid_state", "x")));
    expect([(await caught(api.eraseAccount())).status, (await caught(api.eraseAccount())).code]).toEqual([409, "invalid_state"]);
  });
});
