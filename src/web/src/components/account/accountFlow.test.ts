import { ApiError } from "@/lib/api/errors";
import { storedZip } from "@/mocks/zip";
import { DRAFT_KEY as COURSE_DRAFT_KEY } from "../CourseForm";
import { clearDeviceData, markErased, NO_ANSWER_WAIT_MS, PROBE_TIMEOUT_MS, runErasure, runExport, takeErased, whoIsSignedIn } from "./accountFlow";
import { EXPORT_ALL_COPY as X } from "./copy";

// The client rules of account.v1 (docs/API_CONTRACTS_ACCOUNT.md sections 3 and 4), one test per rule.

const zip = () =>
  storedZip([
    { name: "README.txt", text: "synthetic" },
    { name: "manifest.json", text: JSON.stringify({ complete: true }) },
  ]);
const file = (bytes: Uint8Array) => ({ blob: new Blob([bytes as BlobPart], { type: "application/zip" }), fileName: "tether-data-2026-11-29.zip" });
const err = (status: number, code = "x", retryAfter: number | null = null) => new ApiError(status, code, "server detail", undefined, retryAfter);
const network = () => new ApiError(0, "network_error", "x");
const me = { id: "u1", email: "student@example.invalid", displayName: "Student" };

describe("runExport (contract section 4, client rule)", () => {
  it("a complete archive is saved under the file name the server gave", async () => {
    const save = vi.fn(() => true);
    const f = file(zip());
    expect(await runExport({ exportAccountData: () => Promise.resolve(f) }, save)).toEqual({ kind: "done" });
    expect(save).toHaveBeenCalledTimes(1);
    expect(save).toHaveBeenCalledWith(f.blob, "tether-data-2026-11-29.zip");
  });

  it("a truncated archive (the fetch resolved, the end record is absent) is NOT saved: the did-not-finish line", async () => {
    const save = vi.fn(() => true);
    const bytes = zip();
    const r = await runExport({ exportAccountData: () => Promise.resolve(file(bytes.slice(0, bytes.length - 30))) }, save);
    expect(r).toEqual({ kind: "problem", text: "The download did not finish. Nothing was changed. Try again." });
    expect(save).not.toHaveBeenCalled();
  });

  it.each([
    ["the fetch failed or the stream was cut", network(), X.incomplete],
    ["a 5xx (the plain 500 of the web proxy)", err(500, "http_error"), X.incomplete],
    ["413 export_too_large", err(413, "export_too_large"), "Your data is too large to download in one file. Nothing was changed."],
    ["413 payload_too_large is not the export being too large", err(413, "payload_too_large"), X.incomplete],
    ["429 with a short Retry-After", err(429, "rate_limited", 30), "One moment. Try again in about a minute. Nothing was changed."],
    ["429 without Retry-After", err(429, "rate_limited"), X.rate],
    ["429 with a long Retry-After (the hourly limit): no promise of about a minute", err(429, "rate_limited", 1800), X.rateLater],
    ["403 csrf_failed", err(403, "csrf_failed"), X.incomplete],
    ["something that is not an ApiError", new Error("boom"), X.incomplete],
  ])("%s", async (_name, thrown, text) => {
    const save = vi.fn(() => true);
    expect(await runExport({ exportAccountData: () => Promise.reject(thrown) }, save)).toEqual({ kind: "problem", text });
    expect(save).not.toHaveBeenCalled();
    expect(text).toMatch(/Nothing was changed\./);
  });

  it("401: signed out (the page sends the student to sign in); nothing is saved", async () => {
    const save = vi.fn(() => true);
    expect(await runExport({ exportAccountData: () => Promise.reject(err(401, "unauthenticated")) }, save)).toEqual({ kind: "signedOut" });
    expect(save).not.toHaveBeenCalled();
  });

  it("a browser that cannot save says the download did not finish instead of claiming a file", async () => {
    expect(await runExport({ exportAccountData: () => Promise.resolve(file(zip())) }, () => false)).toEqual({ kind: "problem", text: X.incomplete });
  });
});

describe("runErasure: answers (contract section 3)", () => {
  const api = (erase: () => Promise<void>, getMe = vi.fn(() => Promise.resolve(me))) => ({ eraseAccount: vi.fn(erase), getMe });

  it("200: deleted, and GET /me is not called", async () => {
    const a = api(() => Promise.resolve());
    expect(await runErasure({ api: a, userId: "u1", unansweredBefore: false })).toEqual({ kind: "deleted" });
    expect(a.getMe).not.toHaveBeenCalled();
  });

  it.each([
    ["409 invalid_state", err(409, "invalid_state"), "live"],
    ["409 concurrency_conflict", err(409, "concurrency_conflict"), "conflict"],
    ["403 reauth_required", err(403, "reauth_required"), "reauth"],
    ["403 csrf_failed", err(403, "csrf_failed"), "generic"],
    ["429 rate_limited", err(429, "rate_limited", 20), "rate"],
    ["400 validation_failed", err(400, "validation_failed"), "generic"],
  ])("%s is an answer: no wait, no GET /me", async (_name, thrown, kind) => {
    const a = api(() => Promise.reject(thrown));
    expect(await runErasure({ api: a, userId: "u1", unansweredBefore: false })).toEqual({ kind });
    expect(a.getMe).not.toHaveBeenCalled();
  });

  it("401 on a first attempt means signed out, never deleted", async () => {
    const a = api(() => Promise.reject(err(401, "unauthenticated")));
    expect(await runErasure({ api: a, userId: "u1", unansweredBefore: false })).toEqual({ kind: "signedOut" });
  });

  it("401 after an unanswered attempt means that attempt deleted the account", async () => {
    const a = api(() => Promise.reject(err(401, "unauthenticated")));
    expect(await runErasure({ api: a, userId: "u1", unansweredBefore: true })).toEqual({ kind: "deleted" });
  });
});

describe("runErasure: the no-answer rule, with the clock", () => {
  beforeEach(() => {
    vi.useFakeTimers();
  });
  afterEach(() => {
    vi.useRealTimers();
  });

  /** Fails `after` ms after it was sent, like a dropped connection or the 500 the proxy sends. */
  const failingAfter = (after: number, thrown: unknown) => () => new Promise<void>((_, reject) => setTimeout(() => reject(thrown), after));

  it.each([
    ["a network error", network()],
    ["a 500", err(500, "http_error")],
    ["a 502", err(502, "http_error")],
    ["a 200 that is not the body the contract fixes", new ApiError(0, "malformed_response", "x")],
  ])("%s counts as no answer: GET /me is called once, and only when 20 seconds have passed since the request was sent", async (_name, thrown) => {
    const getMe = vi.fn(() => Promise.reject(err(401, "unauthenticated")));
    const eraseAccount = vi.fn(failingAfter(3000, thrown));
    const done = vi.fn();
    void runErasure({ api: { eraseAccount, getMe }, userId: "u1", unansweredBefore: false }).then(done);
    await vi.advanceTimersByTimeAsync(3000);
    expect(eraseAccount).toHaveBeenCalledTimes(1);
    await vi.advanceTimersByTimeAsync(NO_ANSWER_WAIT_MS - 3000 - 1);
    expect(getMe).not.toHaveBeenCalled(); // 19.999 s after sending: too early, the server may still be working
    expect(done).not.toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(1);
    expect(getMe).toHaveBeenCalledTimes(1);
    expect(done).toHaveBeenCalledWith({ kind: "deleted" }); // 401 from /me: the account was deleted
  });

  it("no answer, then GET /me 200 with a user: nothing was deleted", async () => {
    const getMe = vi.fn(() => Promise.resolve(me));
    const p = runErasure({ api: { eraseAccount: failingAfter(100, network()), getMe }, userId: "u1", unansweredBefore: false });
    await vi.advanceTimersByTimeAsync(NO_ANSWER_WAIT_MS);
    expect(await p).toEqual({ kind: "notDeleted" });
    expect(getMe).toHaveBeenCalledTimes(1);
  });

  it("no answer, then GET /me 200 for ANOTHER user id: that proves nothing about this account, so unconfirmed (review AWR-03)", async () => {
    const getMe = vi.fn(() => Promise.resolve({ ...me, id: "u-other" }));
    const p = runErasure({ api: { eraseAccount: failingAfter(100, network()), getMe }, userId: "u1", unansweredBefore: false });
    await vi.advanceTimersByTimeAsync(NO_ANSWER_WAIT_MS);
    expect(await p).toEqual({ kind: "unconfirmed" });
    expect(getMe).toHaveBeenCalledTimes(1);
  });

  it.each([
    ["no answer either", () => Promise.reject(network())],
    ["a 500", () => Promise.reject(err(500, "http_error"))],
    ["a 429", () => Promise.reject(err(429, "rate_limited"))],
    ["a 200 that is not a profile", () => Promise.resolve({} as typeof me)],
  ])("no answer, then GET /me gives %s: unconfirmed, never a claim that nothing was deleted", async (_name, answer) => {
    const getMe = vi.fn(answer);
    const p = runErasure({ api: { eraseAccount: failingAfter(100, network()), getMe }, userId: "u1", unansweredBefore: false });
    await vi.advanceTimersByTimeAsync(NO_ANSWER_WAIT_MS);
    expect(await p).toEqual({ kind: "unconfirmed" });
    expect(getMe).toHaveBeenCalledTimes(1); // once: no retry loop
  });

  it("a request that never answers is given up after 20 seconds (its signal aborts), then GET /me is called at once", async () => {
    let signal: AbortSignal | undefined;
    const eraseAccount = vi.fn(
      (opts?: { signal?: AbortSignal }) =>
        new Promise<void>((_, reject) => {
          signal = opts?.signal;
          signal?.addEventListener("abort", () => reject(network())); // as the client does for an aborted fetch
        }),
    );
    const getMe = vi.fn(() => Promise.resolve(me));
    const p = runErasure({ api: { eraseAccount, getMe }, userId: "u1", unansweredBefore: false });
    await vi.advanceTimersByTimeAsync(NO_ANSWER_WAIT_MS - 1);
    expect(signal?.aborted).toBe(false);
    expect(getMe).not.toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(1);
    expect(signal?.aborted).toBe(true);
    expect(await p).toEqual({ kind: "notDeleted" });
    expect(getMe).toHaveBeenCalledTimes(1);
  });

  it("the one check is bounded too: a GET /me that never answers ends unconfirmed after 10 seconds", async () => {
    const getMe = vi.fn((opts?: { signal?: AbortSignal }) => new Promise<typeof me>((_, reject) => opts?.signal?.addEventListener("abort", () => reject(network()))));
    const done = vi.fn();
    void runErasure({ api: { eraseAccount: failingAfter(100, network()), getMe }, userId: "u1", unansweredBefore: false }).then(done);
    await vi.advanceTimersByTimeAsync(NO_ANSWER_WAIT_MS + PROBE_TIMEOUT_MS - 1);
    expect(done).not.toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(1);
    expect(done).toHaveBeenCalledWith({ kind: "unconfirmed" });
  });

  it("an answer that arrives late but inside 20 seconds is used as it is", async () => {
    const getMe = vi.fn(() => Promise.resolve(me));
    const eraseAccount = () => new Promise<void>((resolve) => setTimeout(resolve, 14_000));
    const p = runErasure({ api: { eraseAccount, getMe }, userId: "u1", unansweredBefore: false });
    await vi.advanceTimersByTimeAsync(14_000);
    expect(await p).toEqual({ kind: "deleted" });
    expect(getMe).not.toHaveBeenCalled();
  });
});

describe("whoIsSignedIn", () => {
  it("a profile with an id is signed in; 401 is signed out; anything else is no answer", async () => {
    expect(await whoIsSignedIn({ getMe: () => Promise.resolve(me) })).toEqual({ kind: "signedIn", userId: "u1" });
    expect(await whoIsSignedIn({ getMe: () => Promise.reject(err(401)) })).toEqual({ kind: "signedOut" });
    expect(await whoIsSignedIn({ getMe: () => Promise.reject(network()) })).toEqual({ kind: "noAnswer" });
    expect(await whoIsSignedIn({ getMe: () => Promise.reject(err(503)) })).toEqual({ kind: "noAnswer" });
    expect(await whoIsSignedIn({ getMe: () => Promise.resolve({ id: "" } as typeof me) })).toEqual({ kind: "noAnswer" });
    expect(await whoIsSignedIn({ getMe: () => Promise.resolve(null as unknown as typeof me) })).toEqual({ kind: "noAnswer" });
  });
});

describe("the one-shot marker for the deleted page (review AWR-10)", () => {
  afterEach(() => window.sessionStorage.clear());

  it("is read once: true straight after a confirmed delete, false ever after and for anyone else", () => {
    expect(takeErased()).toBe(false);
    clearDeviceData();
    markErased(); // the order the settings page uses: clear, then mark
    expect(takeErased()).toBe(true);
    expect(takeErased()).toBe(false);
    expect(window.sessionStorage.length).toBe(0); // nothing of this app is left on the device after the read
  });

  it("holds no data, and a later clear sweeps it too", () => {
    markErased();
    expect(Object.entries(window.sessionStorage)).toEqual([["tether.erased.v1", "1"]]);
    clearDeviceData();
    expect(takeErased()).toBe(false);
  });
});

describe("clearDeviceData (contract section 3: after 200)", () => {
  afterEach(() => {
    window.localStorage.clear();
    window.sessionStorage.clear();
  });

  it("removes every tether.* key from localStorage and sessionStorage, and the course form draft; other keys stay", () => {
    const local = [
      "tether.prefs.v1",
      "tether.lecture.settings.v1",
      "tether.lecture.u.u1.stopMove.v1",
      "tether.syllabus.u.u1.draft.c1",
      "tether.syllabus.groupBy",
      "tether.dashboard.howItWorks.v1",
      COURSE_DRAFT_KEY,
    ];
    const session = ["tether.signin.next", "tether.signin.return", "tether.signin.reauth", "tether.deleted.v1", "tether.lecture.arrivedFromStop.v1"];
    for (const k of local) window.localStorage.setItem(k, "x");
    for (const k of session) window.sessionStorage.setItem(k, "x");
    window.localStorage.setItem("other.app", "keep");
    window.localStorage.setItem("tetherish", "keep"); // not under the tether. prefix
    window.localStorage.setItem("cc.mockdb.v1", "keep"); // the mock layer's stand-in database: deliberately kept (review AWR-05)
    window.localStorage.setItem("cc.mockdb.syllabus.v1", "keep");
    window.sessionStorage.setItem("other.session", "keep");

    clearDeviceData();

    for (const k of local) expect([k, window.localStorage.getItem(k)]).toEqual([k, null]);
    for (const k of session) expect([k, window.sessionStorage.getItem(k)]).toEqual([k, null]);
    expect(window.localStorage.getItem("other.app")).toBe("keep");
    expect(window.localStorage.getItem("tetherish")).toBe("keep");
    expect(window.localStorage.getItem("cc.mockdb.v1")).toBe("keep");
    expect(window.localStorage.getItem("cc.mockdb.syllabus.v1")).toBe("keep");
    expect(window.sessionStorage.getItem("other.session")).toBe("keep");
    expect(COURSE_DRAFT_KEY).toBe("cc.courseDraft.v1");
  });

  it("never throws when storage is blocked", () => {
    const spy = vi.spyOn(Storage.prototype, "key").mockImplementation(() => {
      throw new Error("blocked");
    });
    window.localStorage.setItem("tether.prefs.v1", "x");
    expect(() => clearDeviceData()).not.toThrow();
    spy.mockRestore();
  });
});
