import { ApiError } from "@/lib/api/errors";
import { rememberReauthUser, rememberReturnPath, takeReauthUser, takeReturnPath } from "./AuthProvider";
import { GOOGLE_AUTHORIZE, startGoogleSignIn } from "./signInStart";

// The one start of a Google sign-in (auth.v1 section 3 and 4), shared by the sign-in page and "Sign in with Google again
// to continue" (account.v1 section 3). SignInView.test.tsx covers it through the sign-in page.

const GOOGLE_URL = `${GOOGLE_AUTHORIZE}client_id=fake&state=S`;
const ok = (authorizationUrl = GOOGLE_URL) => ({ startGoogleSignIn: vi.fn(() => Promise.resolve({ purpose: "signin" as const, authorizationUrl, expiresAt: "2026-11-29T12:10:00Z" })) });
const failing = (e: unknown) => ({ startGoogleSignIn: vi.fn(() => Promise.reject(e)) });

beforeEach(() => window.sessionStorage.clear());

describe("startGoogleSignIn", () => {
  it("with a return path: stores it dated before asking the server, then leaves for the address the server built", async () => {
    const navigate = vi.fn();
    const api = ok();
    api.startGoogleSignIn.mockImplementation(() => {
      // Already stored when the request goes out, so a fast redirect cannot beat it.
      expect(JSON.parse(window.sessionStorage.getItem("tether.signin.return")!)).toMatchObject({ path: "/settings?step=confirm" });
      return Promise.resolve({ purpose: "signin" as const, authorizationUrl: GOOGLE_URL, expiresAt: "2026-11-29T12:10:00Z" });
    });
    expect(await startGoogleSignIn({ api, navigate, returnPath: "/settings?step=confirm" })).toBeNull();
    expect(navigate).toHaveBeenCalledWith(GOOGLE_URL);
    expect(takeReturnPath()).toBe("/settings?step=confirm"); // what the sign-in page will read on signed_in
  });

  it("without one: keeps the path a protected page remembered (the sign-in page's own start)", async () => {
    rememberReturnPath("/courses/c1");
    expect(await startGoogleSignIn({ api: ok(), navigate: vi.fn() })).toBeNull();
    expect(takeReturnPath()).toBe("/courses/c1");
  });

  it.each([
    "https://accounts.google.com.evil.invalid/o/oauth2/v2/auth?x=1",
    "https://evil.invalid/?u=https://accounts.google.com/o/oauth2/v2/auth?",
    "http://accounts.google.com/o/oauth2/v2/auth?x=1",
    "javascript:alert(1)",
    "/signin",
  ])("refuses to leave for %s", async (url) => {
    const navigate = vi.fn();
    expect(await startGoogleSignIn({ api: ok(url), navigate, returnPath: "/settings?step=confirm" })).toBe("unavailable");
    expect(navigate).not.toHaveBeenCalled();
    expect(window.sessionStorage.getItem("tether.signin.return")).toBeNull(); // the path stored for this start is forgotten
    expect(window.sessionStorage.getItem("tether.signin.next")).toBeNull();
  });

  it.each([
    [new ApiError(429, "rate_limited", "x"), "rate_limited"],
    [new ApiError(0, "network_error", "x"), "network"],
    [new ApiError(404, "not_found", "x"), "unavailable"],
    [new Error("boom"), "unavailable"],
  ])("a start that fails says why and never throws", async (thrown, problem) => {
    const navigate = vi.fn();
    expect(await startGoogleSignIn({ api: failing(thrown), navigate })).toBe(problem);
    expect(navigate).not.toHaveBeenCalled();
  });

  it("a failed start on the sign-in page keeps the remembered path, so a second try still returns there", async () => {
    rememberReturnPath("/courses/c1");
    await startGoogleSignIn({ api: failing(new ApiError(0, "network_error", "x")), navigate: vi.fn() });
    expect(window.sessionStorage.getItem("tether.signin.next")).toBe("/courses/c1");
  });
});

describe("the user id stored before a second sign-in (account.v1 section 3)", () => {
  it("is read once, in the same tab, and only for 10 minutes", () => {
    const t0 = 1_800_000_000_000;
    rememberReauthUser("u1", t0);
    expect(takeReauthUser(t0 + 9 * 60_000)).toBe("u1");
    expect(takeReauthUser(t0 + 9 * 60_000)).toBeNull(); // spent
    rememberReauthUser("u1", t0);
    expect(takeReauthUser(t0 + 10 * 60_000 + 1)).toBeNull(); // too old
    expect(window.sessionStorage.getItem("tether.signin.reauth")).toBeNull(); // and cleared all the same
    rememberReauthUser("u1", t0);
    expect(takeReauthUser(t0 - 1)).toBeNull(); // dated in the future: not trusted
  });

  it.each(["not json", "{}", JSON.stringify({ userId: 7, at: Date.now() }), JSON.stringify({ userId: "", at: Date.now() }), JSON.stringify({ userId: "u1", at: "now" })])("ignores a damaged value: %s", (raw) => {
    window.sessionStorage.setItem("tether.signin.reauth", raw);
    expect(takeReauthUser()).toBeNull();
    expect(window.sessionStorage.getItem("tether.signin.reauth")).toBeNull();
  });
});
