import { act, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import type { AccountDataControls, UserProfile } from "@/lib/api";
import { ApiError } from "@/lib/api/errors";
import { storedZip } from "@/mocks/zip";
import { axeViolations } from "@/test/axe";
import { NO_ANSWER_WAIT_MS } from "./accountFlow";
import { ERASE_COPY as E, EXPORT_ALL_COPY as X, SETTINGS_COPY as S } from "./copy";

// account.v1 client rules (docs/API_CONTRACTS_ACCOUNT.md sections 3 and 4) and docs/ux/delete-wording-draft.md 5.4 to 6.3,
// on the settings page. The API is a fake object, so each rule is driven directly; accountClient.test.ts covers the wire.

const { router, auth, download } = vi.hoisted(() => ({
  router: { replace: vi.fn(), push: vi.fn() },
  auth: {
    status: "authenticated" as "authenticated" | "loading" | "unauthenticated",
    user: null as { id: string; email: string; displayName: string } | null,
    refresh: vi.fn(() => Promise.resolve()),
    signOut: vi.fn(),
  },
  download: { blob: vi.fn<(...args: unknown[]) => boolean>(() => true) },
}));
vi.mock("next/navigation", () => ({ useRouter: () => router, usePathname: () => "/settings" }));
vi.mock("../AuthProvider", async (original) => ({ ...(await original<typeof import("../AuthProvider")>()), useRequireUser: () => auth, useAuth: () => auth }));
vi.mock("@/lib/download", async (original) => ({ ...(await original<typeof import("@/lib/download")>()), downloadBlob: (...args: unknown[]) => download.blob(...args) }));

import { SettingsPage, STILL_WORKING_AFTER_MS, type AccountApi } from "./SettingsPage";

const ME: UserProfile = { id: "u1", email: "student@example.invalid", displayName: "Sam" };
const LECTURE = "0b7e8a52-3c1d-4f6a-9b2e-5d4c3b2a1f00";
const GOOGLE_URL = "https://accounts.google.com/o/oauth2/v2/auth?client_id=fake&state=S";

const controls = (over: Partial<AccountDataControls> = {}): AccountDataControls => ({
  recentSignIn: { fresh: true, secondsLeft: 540, windowSeconds: 600 },
  liveLecture: null,
  googleCopiesPossible: false,
  ...over,
});
const FRESH = controls();
const OLD = controls({ recentSignIn: { fresh: false, secondsLeft: 0, windowSeconds: 600 } });
const LIVE = controls({ liveLecture: { sessionId: LECTURE } });
const zipFile = (cut = 0) => {
  const bytes = storedZip([{ name: "manifest.json", text: JSON.stringify({ complete: true }) }]);
  return { blob: new Blob([bytes.slice(0, bytes.length - cut) as BlobPart]), fileName: "tether-data-2026-11-29.zip" };
};
const err = (status: number, code = "x", retryAfter: number | null = null) => new ApiError(status, code, "server detail", undefined, retryAfter);
const network = () => new ApiError(0, "network_error", "x");

interface Options {
  /** One answer per GET /me/data-controls; the last one repeats. An Error is thrown. */
  controls?: (AccountDataControls | Error)[];
  me?: (() => Promise<UserProfile>)[];
  erase?: () => Promise<void>;
  exportData?: () => Promise<{ blob: Blob; fileName: string }>;
  methods?: { google: boolean; devLogin: boolean };
  start?: () => Promise<{ purpose: "signin"; authorizationUrl: string; expiresAt: string }>;
  devLogin?: () => Promise<void>;
}

function setup(o: Options = {}) {
  const seq = o.controls ?? [FRESH];
  let nControls = 0;
  const meSeq = o.me ?? [() => Promise.resolve(ME)];
  let nMe = 0;
  const api = {
    getDataControls: vi.fn(() => {
      const next = seq[Math.min(nControls++, seq.length - 1)]!;
      return next instanceof Error ? Promise.reject(next) : Promise.resolve(next);
    }),
    getMe: vi.fn(() => meSeq[Math.min(nMe++, meSeq.length - 1)]!()),
    eraseAccount: vi.fn(o.erase ?? (() => Promise.resolve())),
    exportAccountData: vi.fn(o.exportData ?? (() => Promise.resolve(zipFile()))),
    getAuthMethods: vi.fn(() => Promise.resolve(o.methods ?? { google: true, devLogin: false })),
    startGoogleSignIn: vi.fn(o.start ?? (() => Promise.resolve({ purpose: "signin" as const, authorizationUrl: GOOGLE_URL, expiresAt: "2026-11-29T12:10:00Z" }))),
    devLogin: vi.fn(o.devLogin ?? (() => Promise.resolve())),
  };
  const leave = vi.fn();
  const showDeleted = vi.fn();
  const statusLog: string[] = [];
  const obs = new MutationObserver(() => {
    const t = document.querySelector('[data-region="status"]')?.textContent;
    if (t && statusLog.at(-1) !== t) statusLog.push(t);
  });
  obs.observe(document.body, { childList: true, subtree: true, characterData: true });
  const r = render(<SettingsPage api={api as unknown as AccountApi} leave={leave} showDeleted={showDeleted} />);
  return { ...r, api, leave, showDeleted, statusLog };
}

const yourData = () => screen.getByRole("region", { name: S.section });
/** A line on the page itself (the announcer's hidden region carries the same words). */
const findLine = async (text: string) => (await screen.findAllByText(text)).find((el) => !el.closest("[data-region]"))!;
const openSheet = async () => {
  await userEvent.click(await screen.findByRole("button", { name: E.button }));
  return screen.findByRole("heading", { level: 1, name: E.sheet.h1 });
};
const openDialog = async () => {
  await openSheet();
  await userEvent.click(screen.getByRole("button", { name: E.sheet.next }));
  return screen.findByRole("dialog", { name: E.dialog.heading });
};
const returning = (leftAs: string | null, at = Date.now()) => {
  window.history.replaceState({}, "", "/settings?step=confirm");
  if (leftAs !== null) window.sessionStorage.setItem("tether.signin.reauth", JSON.stringify({ userId: leftAs, at }));
};

beforeEach(() => {
  auth.status = "authenticated";
  auth.user = { ...ME };
  auth.refresh.mockClear();
  router.replace.mockClear();
  download.blob.mockClear();
  download.blob.mockImplementation(() => true);
  window.history.replaceState({}, "", "/settings");
  window.sessionStorage.clear();
});

describe("Settings: the page", () => {
  it("h1 with the focus, the signed-in name, and a 'Your data' section with a secondary Download and a never-filled Delete; no axe violations", async () => {
    const { container } = setup();
    const h1 = screen.getByRole("heading", { level: 1, name: "Settings" });
    await waitFor(() => expect(h1).toHaveFocus());
    expect(within(screen.getByRole("region", { name: "Account" })).getByText("Signed in as Sam.")).toBeInTheDocument();
    const section = yourData();
    const dl = within(section).getByRole("button", { name: "Download a copy of your data" });
    const del = await within(section).findByRole("button", { name: "Delete everything" });
    expect(dl).toHaveClass("btn-secondary");
    expect(del).toHaveClass("btn-danger");
    expect(del).not.toHaveClass("btn-primary");
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(await axeViolations(container)).toEqual([]);
  });

  it("adds no live region of its own: only the existing announcer's two", async () => {
    setup();
    await screen.findByRole("button", { name: E.button });
    const live = Array.from(document.querySelectorAll('[role="status"],[role="alert"],[aria-live]'));
    expect(live.map((e) => e.getAttribute("data-region"))).toEqual(["status", "alert"]);
  });

  it("waits calmly while the sign-in state is unknown, and asks the server for nothing", () => {
    auth.status = "loading";
    auth.user = null;
    const { api } = setup();
    expect(screen.getByText("Getting ready.")).toBeInTheDocument();
    expect(screen.queryByRole("button")).toBeNull();
    expect(api.getDataControls).not.toHaveBeenCalled();
  });

  it("while a lecture is live the Delete button is replaced by 'Stop your lecture first.' with a link to the lecture; Download stays", async () => {
    const { api, container } = setup({ controls: [LIVE] });
    const link = await screen.findByRole("link", { name: "Stop your lecture first." });
    expect(link).toHaveAttribute("href", `/lectures/${LECTURE}`);
    expect(yourData()).toContainElement(link);
    expect(screen.queryByRole("button", { name: E.button })).toBeNull();
    expect(screen.getByRole("button", { name: X.button })).toBeInTheDocument();
    expect(api.getAuthMethods).not.toHaveBeenCalled();
    expect(await axeViolations(container)).toEqual([]);
  });

  it("the state could not be read on load: the button shows, and the press reads it again before anything opens", async () => {
    const { api } = setup({ controls: [network(), network()] });
    await userEvent.click(await screen.findByRole("button", { name: E.button }));
    expect(await within(yourData()).findByText(E.problems.network)).toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: E.sheet.h1 })).toBeNull();
    expect(api.getDataControls).toHaveBeenCalledTimes(2);
  });

  it("a lecture that went live before the press: no sheet; the reason replaces the button and takes the focus, said once", async () => {
    const r = setup({ controls: [FRESH, LIVE] });
    await userEvent.click(await screen.findByRole("button", { name: E.button }));
    const link = await screen.findByRole("link", { name: E.blocked });
    await waitFor(() => expect(link).toHaveFocus());
    expect(screen.queryByRole("heading", { name: E.sheet.h1 })).toBeNull();
    expect(r.statusLog).toEqual([]); // heard once, through the focus: nothing goes through the announcer as well
  });
});

describe("Download a copy of your data", () => {
  it("one POST; the busy label while it runs, double-press safe; then 'Your copy is downloading.' and the file is saved", async () => {
    let resolve!: (f: { blob: Blob; fileName: string }) => void;
    const r = setup({ exportData: () => new Promise((res) => (resolve = res)) });
    const button = screen.getByRole("button", { name: X.button });
    await userEvent.click(button);
    await waitFor(() => expect(button).toHaveAttribute("aria-busy", "true"));
    expect(button).toHaveTextContent("Preparing your copy...");
    await userEvent.click(button);
    expect(r.api.exportAccountData).toHaveBeenCalledTimes(1);
    expect(download.blob).not.toHaveBeenCalled();
    const file = zipFile();
    resolve(file);
    expect(await within(yourData()).findByText("Your copy is downloading.")).toBeInTheDocument();
    expect(button).not.toHaveAttribute("aria-busy");
    expect(button).toHaveTextContent(X.button);
    expect(download.blob).toHaveBeenCalledTimes(1);
    expect(download.blob.mock.calls[0]!.slice(0, 2)).toEqual([file.blob, "tether-data-2026-11-29.zip"]);
    // Both lines go through the announcer (it spaces announcements two seconds apart).
    await waitFor(() => expect(r.statusLog).toEqual([X.busy, X.done]), { timeout: 4000 });
  });

  it("a truncated archive is not saved: 'The download did not finish. Nothing was changed. Try again.'", async () => {
    setup({ exportData: () => Promise.resolve(zipFile(30)) });
    await userEvent.click(screen.getByRole("button", { name: X.button }));
    const line = await within(yourData()).findByText("The download did not finish. Nothing was changed. Try again.");
    expect(line.closest(".note")).not.toBeNull(); // a stripe and words, never colour alone
    expect(download.blob).not.toHaveBeenCalled();
    expect(screen.queryByText(X.done)).toBeNull();
  });

  it.each([
    ["413 export_too_large", err(413, "export_too_large"), "Your data is too large to download in one file. Nothing was changed."],
    ["429", err(429, "rate_limited", 20), "One moment. Try again in about a minute. Nothing was changed."],
    ["a cut stream", network(), X.incomplete],
  ])("%s: one calm line that ends with what did not change; the button works again", async (_name, thrown, text) => {
    const r = setup({ exportData: () => Promise.reject(thrown) });
    const button = screen.getByRole("button", { name: X.button });
    await userEvent.click(button);
    expect(await within(yourData()).findByText(text)).toBeInTheDocument();
    expect(text).toMatch(/Nothing was changed\./);
    expect(screen.queryByText("server detail")).toBeNull();
    expect(button).not.toHaveAttribute("aria-busy");
    expect(download.blob).not.toHaveBeenCalled();
    await userEvent.click(button);
    expect(r.api.exportAccountData).toHaveBeenCalledTimes(2);
  });

  it("401: no line; the sign-in state is read again (the page then goes to sign-in)", async () => {
    setup({ exportData: () => Promise.reject(err(401, "unauthenticated")) });
    await userEvent.click(screen.getByRole("button", { name: X.button }));
    await waitFor(() => expect(auth.refresh).toHaveBeenCalledTimes(1));
    expect(document.querySelector("[data-download-line]")).toBeNull();
  });
});

describe("Delete everything, step 1: the sheet", () => {
  it("the draft's wording as real lists, 'your Demo Docs' included, and the safe button filled and focused; no axe violations", async () => {
    const { container, api } = setup();
    await openSheet();
    const sheet = container.querySelector(".sheet")!;
    const [goes, stays] = within(sheet as HTMLElement).getAllByRole("list");
    expect(within(goes!).getAllByRole("listitem").map((li) => li.textContent)).toEqual([
      "every course, lecture, transcript, summary, recap and note",
      "every syllabus, its items and your decisions",
      "your Demo Docs",
      "your settings and your sign-in",
      "the records of when you recorded and how much AI was used",
    ]);
    expect(screen.getByText("This deletes your Tether account and everything in it.")).toBeInTheDocument();
    expect(screen.getByText("It can't be undone.")).toBeInTheDocument();
    expect(screen.getByRole("heading", { level: 2, name: "What stays" })).toBeInTheDocument();
    expect(within(stays!).getAllByRole("listitem").map((li) => li.textContent)).toEqual(["Copies you downloaded to this device."]);
    expect(sheet.textContent).toContain("Want a copy first? Download your data.");
    expect(screen.getByText("Signed in as Sam.")).toBeInTheDocument(); // which account this is about
    const keep = screen.getByRole("button", { name: "Keep my account" });
    const next = screen.getByRole("button", { name: "Continue" });
    await waitFor(() => expect(keep).toHaveFocus());
    // The focus is below what has to be read, so the focused button carries it: a screen reader says the heading, the
    // first sentence and "It can't be undone." with the button (review AWR-01). No new words.
    expect(keep).toHaveAccessibleDescription("Delete everything? This deletes your Tether account and everything in it. It can't be undone.");
    expect(next).not.toHaveAttribute("aria-describedby");
    expect(keep).toHaveClass("btn-primary");
    expect(next).toHaveClass("btn-secondary");
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(api.eraseAccount).not.toHaveBeenCalled();
    expect(await axeViolations(container)).toEqual([]);
  });

  it("the Google line under 'What stays' shows only when the server says Google copies are possible", async () => {
    const { container } = setup({ controls: [controls({ googleCopiesPossible: true })] });
    await openSheet();
    const stays = within(container.querySelector(".sheet") as HTMLElement).getAllByRole("list")[1]!;
    expect(within(stays).getAllByRole("listitem").map((li) => li.textContent)).toEqual([E.sheet.staysGoogle, E.sheet.staysDevice]);
  });

  it("Keep my account goes back to the page with the focus on the button that opened the sheet; nothing was sent", async () => {
    const { api, leave } = setup();
    await openSheet();
    await userEvent.click(screen.getByRole("button", { name: E.sheet.back }));
    const opener = await screen.findByRole("button", { name: E.button });
    await waitFor(() => expect(opener).toHaveFocus());
    expect(screen.queryByRole("heading", { name: E.sheet.h1 })).toBeNull();
    expect(api.eraseAccount).not.toHaveBeenCalled();
    expect(api.startGoogleSignIn).not.toHaveBeenCalled();
    expect(leave).not.toHaveBeenCalled();
  });

  it("'Download your data' on the sheet downloads in place, with the same lines", async () => {
    const { api, container } = setup();
    await openSheet();
    await userEvent.click(screen.getByRole("button", { name: E.sheet.copyFirstAction }));
    expect(await within(container.querySelector(".sheet") as HTMLElement).findByText(X.done)).toBeInTheDocument();
    expect(api.exportAccountData).toHaveBeenCalledTimes(1);
    expect(download.blob).toHaveBeenCalledTimes(1);
    expect(screen.getByRole("heading", { level: 1, name: E.sheet.h1 })).toBeInTheDocument(); // still on step 1
  });

  it("a recent sign-in: Continue asks the server again, then opens step 2; no sign-in is started", async () => {
    const { api, leave } = setup();
    await openDialog();
    expect(api.getDataControls).toHaveBeenCalledTimes(3); // on load, on the Delete press, on Continue
    expect(api.getAuthMethods).not.toHaveBeenCalled();
    expect(leave).not.toHaveBeenCalled();
  });

  it("the button said Continue but the sign-in is no longer recent: no dialog and no sign-in; one line, and the button now offers the sign-in", async () => {
    const r = setup({ controls: [FRESH, FRESH, OLD] });
    await openSheet();
    await userEvent.click(screen.getByRole("button", { name: E.sheet.next }));
    expect(await findLine("Sign in again to continue.")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Sign in with Google again to continue" })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: E.sheet.next })).toBeNull();
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(r.api.startGoogleSignIn).not.toHaveBeenCalled();
    expect(r.leave).not.toHaveBeenCalled();
  });

  it("the state cannot be read on Continue: the network line, no dialog, no sign-in", async () => {
    const r = setup({ controls: [OLD, OLD, network()] });
    await openSheet();
    await userEvent.click(screen.getByRole("button", { name: E.sheet.reauth }));
    expect(await findLine(E.problems.network)).toBeInTheDocument();
    expect(r.api.getAuthMethods).not.toHaveBeenCalled(); // a live lecture could not be ruled out, so no sign-in
    expect(r.leave).not.toHaveBeenCalled();
    expect(screen.queryByRole("dialog")).toBeNull();
  });
});

describe("Delete everything: Keep my account wins over a Continue that is still on its way", () => {
  it("pressed while the state is being read: step 2 never opens", async () => {
    let answer!: (c: AccountDataControls) => void;
    const r = setup();
    await openSheet();
    r.api.getDataControls.mockImplementationOnce(() => new Promise<AccountDataControls>((res) => (answer = res)));
    await userEvent.click(screen.getByRole("button", { name: E.sheet.next }));
    await userEvent.click(screen.getByRole("button", { name: E.sheet.back }));
    expect(await screen.findByRole("heading", { level: 1, name: S.title })).toBeInTheDocument();
    await act(async () => answer(FRESH));
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(screen.getByRole("heading", { level: 1, name: S.title })).toBeInTheDocument();
    expect(r.api.eraseAccount).not.toHaveBeenCalled();
  });

  it("pressed while the sign-in is being started: the page does not leave for Google, and the return markers are forgotten", async () => {
    let answer!: (v: { purpose: "signin"; authorizationUrl: string; expiresAt: string }) => void;
    const r = setup({ controls: [OLD], start: () => new Promise((res) => (answer = res)) });
    await openSheet();
    await userEvent.click(screen.getByRole("button", { name: E.sheet.reauth }));
    await waitFor(() => expect(r.api.startGoogleSignIn).toHaveBeenCalledTimes(1));
    await userEvent.click(screen.getByRole("button", { name: E.sheet.back }));
    await act(async () => answer({ purpose: "signin", authorizationUrl: GOOGLE_URL, expiresAt: "2026-11-29T12:10:00Z" }));
    expect(r.leave).not.toHaveBeenCalled();
    expect(window.sessionStorage.getItem("tether.signin.reauth")).toBeNull();
    expect(window.sessionStorage.getItem("tether.signin.return")).toBeNull();
    expect(screen.getByRole("heading", { level: 1, name: S.title })).toBeInTheDocument();
  });
});

describe("Delete everything: the recent sign-in is counted down, never compared with a clock", () => {
  beforeEach(() => {
    vi.useFakeTimers();
  });
  afterEach(() => {
    vi.useRealTimers();
  });
  const flush = (ms = 0) => act(async () => void (await vi.advanceTimersByTimeAsync(ms)));

  it("Continue becomes 'Sign in with Google again to continue' exactly when secondsLeft have passed on this device", async () => {
    // The device clock is years away from any server time: only the count of seconds matters.
    vi.setSystemTime(new Date("2031-05-05T05:05:05Z"));
    setup({ controls: [controls({ recentSignIn: { fresh: true, secondsLeft: 5, windowSeconds: 600 } })] });
    await flush();
    fireEvent.click(screen.getByRole("button", { name: E.button }));
    await flush();
    expect(screen.getByRole("button", { name: "Continue" })).toBeInTheDocument();
    await flush(4999);
    expect(screen.getByRole("button", { name: "Continue" })).toBeInTheDocument();
    await flush(1);
    expect(screen.getByRole("button", { name: "Sign in with Google again to continue" })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Continue" })).toBeNull();
    expect(document.body.textContent).not.toMatch(/\d+ (seconds|minutes)/); // no ticking number on the page
  });
});

describe("Delete everything: signing in again", () => {
  it("not recent and no live lecture: the button starts the ordinary sign-in, with the return path and the current user id stored", async () => {
    const r = setup({ controls: [OLD] });
    await openSheet();
    const button = screen.getByRole("button", { name: "Sign in with Google again to continue" });
    expect(screen.queryByRole("button", { name: E.sheet.next })).toBeNull();
    await userEvent.click(button);
    await waitFor(() => expect(r.leave).toHaveBeenCalledWith(GOOGLE_URL));
    expect(r.api.startGoogleSignIn).toHaveBeenCalledTimes(1);
    expect(JSON.parse(window.sessionStorage.getItem("tether.signin.return")!)).toMatchObject({ path: "/settings?step=confirm" });
    expect(JSON.parse(window.sessionStorage.getItem("tether.signin.reauth")!)).toMatchObject({ userId: "u1" });
    expect(button).toHaveAttribute("aria-busy", "true"); // leaving: it stays busy
    expect(r.api.eraseAccount).not.toHaveBeenCalled();
    expect(screen.queryByRole("dialog")).toBeNull();
  });

  it("a lecture went live: no sign-in is started (it would end the login that is recording); the link takes the place of the button", async () => {
    const r = setup({ controls: [OLD, OLD, controls({ ...OLD, liveLecture: { sessionId: LECTURE } })] });
    await openSheet();
    await userEvent.click(screen.getByRole("button", { name: E.sheet.reauth }));
    const link = await screen.findByRole("link", { name: "Stop your lecture first." });
    expect(link).toHaveAttribute("href", `/lectures/${LECTURE}`);
    await waitFor(() => expect(link).toHaveFocus());
    expect(r.api.getAuthMethods).not.toHaveBeenCalled();
    expect(r.api.startGoogleSignIn).not.toHaveBeenCalled();
    expect(r.leave).not.toHaveBeenCalled();
    expect(window.sessionStorage.getItem("tether.signin.reauth")).toBeNull();
    expect(screen.queryByRole("button", { name: E.sheet.reauth })).toBeNull();
    expect(screen.getByRole("button", { name: E.sheet.back })).toBeInTheDocument();
    expect(r.statusLog).toEqual([]); // heard once, through the focus: nothing goes through the announcer as well
  });

  it("an address that is not Google's is refused: the page does not leave, says so calmly, and forgets the return markers", async () => {
    const r = setup({ controls: [OLD], start: () => Promise.resolve({ purpose: "signin", authorizationUrl: "https://accounts.google.com.evil.invalid/o/oauth2/v2/auth?x=1", expiresAt: "2026-11-29T12:10:00Z" }) });
    await openSheet();
    await userEvent.click(screen.getByRole("button", { name: E.sheet.reauth }));
    expect(await findLine("Sign-in did not work this time. Nothing was changed. Try again in a moment.")).toBeInTheDocument();
    expect(r.leave).not.toHaveBeenCalled();
    expect(window.sessionStorage.getItem("tether.signin.return")).toBeNull();
    expect(window.sessionStorage.getItem("tether.signin.reauth")).toBeNull();
    expect(screen.getByRole("button", { name: E.sheet.reauth })).not.toHaveAttribute("aria-busy");
  });

  it("too many sign-in starts: the sign-in page's own line", async () => {
    setup({ controls: [OLD], start: () => Promise.reject(err(429, "rate_limited", 30)) });
    await openSheet();
    await userEvent.click(screen.getByRole("button", { name: E.sheet.reauth }));
    expect(await findLine("There were many sign-in tries in a short time. Wait a minute, then try again.")).toBeInTheDocument();
  });

  it("Development (Google off, dev login on): the same button signs the current account in again and opens step 2 without leaving", async () => {
    const r = setup({ controls: [OLD, OLD, OLD, FRESH], methods: { google: false, devLogin: true } });
    await openSheet();
    await userEvent.click(screen.getByRole("button", { name: E.sheet.reauth }));
    const dialog = await screen.findByRole("dialog", { name: E.dialog.heading });
    expect(r.api.devLogin).toHaveBeenCalledWith("student@example.invalid");
    expect(r.api.startGoogleSignIn).not.toHaveBeenCalled();
    expect(r.leave).not.toHaveBeenCalled();
    expect(within(dialog).getByRole("button", { name: E.dialog.keep })).toHaveFocus();
  });

  it("Development: dev login answered but the session is another account's: no dialog; the sign-in state is read again", async () => {
    const r = setup({ controls: [OLD, OLD, OLD, FRESH], methods: { google: false, devLogin: true }, me: [() => Promise.resolve({ ...ME, id: "u-other" })] });
    await openSheet();
    await userEvent.click(screen.getByRole("button", { name: E.sheet.reauth }));
    await waitFor(() => expect(auth.refresh).toHaveBeenCalled());
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(r.api.eraseAccount).not.toHaveBeenCalled();
  });
});

describe("Delete everything: back from the sign-in (the URL decides nothing)", () => {
  it("same user id from GET /me and a recent sign-in: step 2 opens over step 1, focus on the keep button; the query and the marker are spent", async () => {
    returning("u1");
    const r = setup();
    const dialog = await screen.findByRole("dialog", { name: "Delete everything and sign out?" });
    expect(within(dialog).getByRole("button", { name: "Keep my account" })).toHaveFocus();
    expect(screen.getByRole("heading", { level: 1, name: E.sheet.h1, hidden: true })).toBeInTheDocument();
    expect(r.api.getMe).toHaveBeenCalledTimes(1);
    expect(router.replace).toHaveBeenCalledWith("/settings");
    expect(window.sessionStorage.getItem("tether.signin.reauth")).toBeNull();
    expect(r.api.eraseAccount).not.toHaveBeenCalled();
    // Escape keeps the account; with no opener, focus goes to the keep button of step 1.
    await userEvent.keyboard("{Escape}");
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
    await waitFor(() => expect(screen.getByRole("button", { name: E.sheet.back })).toHaveFocus());
    expect(r.api.eraseAccount).not.toHaveBeenCalled();
  });

  it("another account came back (the chooser offers them): step 1 with one line that says so, heard once with the focus; no dialog", async () => {
    returning("u-someone-else");
    const r = setup();
    expect(await screen.findByRole("heading", { level: 1, name: E.sheet.h1 })).toBeInTheDocument();
    await waitFor(() => expect(r.api.getMe).toHaveBeenCalledTimes(1));
    const keep = screen.getByRole("button", { name: E.sheet.back });
    await waitFor(() => expect(keep).toHaveFocus());
    const note = screen.getByText("You signed in as a different account. Nothing was deleted.");
    expect(note.closest(".note")).not.toBeNull();
    expect(screen.getByText("Signed in as Sam.")).toBeInTheDocument(); // the account step 1 is now about
    // Heard first, with the focused button; and only there: not through the announcer as well.
    expect(keep).toHaveAccessibleDescription(
      "You signed in as a different account. Nothing was deleted. Delete everything? This deletes your Tether account and everything in it. It can't be undone.",
    );
    expect(r.statusLog).toEqual([]);
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(r.api.eraseAccount).not.toHaveBeenCalled();
    // Shown once: the next press takes it away, and step 1 goes on as always.
    await userEvent.click(screen.getByRole("button", { name: E.sheet.next }));
    expect(await screen.findByRole("dialog", { name: E.dialog.heading })).toBeInTheDocument();
    expect(screen.queryByText(E.problems.otherAccount)).toBeNull();
    expect(r.api.eraseAccount).not.toHaveBeenCalled();
  });

  it("another account came back while its lecture is live: the line and the link, no Continue", async () => {
    returning("u-someone-else");
    setup({ controls: [LIVE] });
    expect(await screen.findByRole("link", { name: E.blocked })).toBeInTheDocument();
    expect(screen.getByText(E.problems.otherAccount)).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: E.sheet.next })).toBeNull();
    expect(screen.queryByRole("dialog")).toBeNull();
  });

  it("the sign-in was cancelled (same user, the old session, not recent): step 1 with the sign-in button, no dialog", async () => {
    returning("u1");
    const r = setup({ controls: [OLD] });
    expect(await screen.findByRole("heading", { level: 1, name: E.sheet.h1 })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: E.sheet.reauth })).toBeInTheDocument();
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(screen.queryByText(E.problems.otherAccount)).toBeNull(); // the same account: no such line
    expect(r.api.startGoogleSignIn).not.toHaveBeenCalled(); // nothing starts by itself
    expect(r.leave).not.toHaveBeenCalled();
  });

  it("the query alone (typed, bookmarked, an old tab) never opens step 2, even with a recent sign-in", async () => {
    returning(null);
    const r = setup();
    expect(await screen.findByRole("heading", { level: 1, name: E.sheet.h1 })).toBeInTheDocument();
    await waitFor(() => expect(screen.getByRole("button", { name: E.sheet.back })).toHaveFocus());
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(screen.queryByText(E.problems.otherAccount)).toBeNull();
    expect(r.api.getMe).not.toHaveBeenCalled();
  });

  it("a marker older than 10 minutes does not count", async () => {
    returning("u1", Date.now() - 11 * 60 * 1000);
    setup();
    expect(await screen.findByRole("heading", { level: 1, name: E.sheet.h1 })).toBeInTheDocument();
    await waitFor(() => expect(screen.getByRole("button", { name: E.sheet.back })).toHaveFocus());
    expect(screen.queryByRole("dialog")).toBeNull();
  });

  it("GET /me gives no answer on return: step 1, no dialog", async () => {
    returning("u1");
    setup({ me: [() => Promise.reject(network())] });
    expect(await screen.findByRole("heading", { level: 1, name: E.sheet.h1 })).toBeInTheDocument();
    await waitFor(() => expect(screen.getByRole("button", { name: E.sheet.back })).toHaveFocus());
    expect(screen.queryByRole("dialog")).toBeNull();
  });

  it("a lecture is live on return: step 1 with the link, no dialog and no Continue", async () => {
    returning("u1");
    const r = setup({ controls: [LIVE] });
    expect(await screen.findByRole("link", { name: E.blocked })).toHaveAttribute("href", `/lectures/${LECTURE}`);
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(screen.queryByRole("button", { name: E.sheet.next })).toBeNull();
    expect(screen.queryByText(E.problems.otherAccount)).toBeNull();
    expect(r.api.eraseAccount).not.toHaveBeenCalled();
  });

  it("a marker without the return query is spent and ignored: the plain page", async () => {
    window.sessionStorage.setItem("tether.signin.reauth", JSON.stringify({ userId: "u1", at: Date.now() }));
    setup();
    expect(await screen.findByRole("button", { name: E.button })).toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: E.sheet.h1 })).toBeNull();
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(window.sessionStorage.getItem("tether.signin.reauth")).toBeNull();
  });
});

describe("Delete everything, step 2: the dialog", () => {
  it("'Delete everything and sign out?': focus starts on the keep button, which is the filled one; Escape keeps; no axe violations", async () => {
    const { api } = setup();
    const dialog = await openDialog();
    const keep = within(dialog).getByRole("button", { name: "Keep my account" });
    const confirm = within(dialog).getByRole("button", { name: "Delete everything" });
    expect(keep).toHaveFocus();
    expect(keep).toHaveClass("btn-primary");
    expect(confirm).toHaveClass("btn-secondary");
    expect(dialog).toHaveAccessibleDescription("Your account and all its data will be deleted. You will be signed out.");
    expect(await axeViolations(document.body)).toEqual([]);
    await userEvent.keyboard("{Escape}");
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
    await waitFor(() => expect(screen.getByRole("button", { name: E.sheet.next })).toHaveFocus());
    expect(api.eraseAccount).not.toHaveBeenCalled();
    expect(api.getMe).not.toHaveBeenCalled();
  });

  it("confirm: busy and double-press safe, Keep ignored while the request is out; after 200 every tether.* key is cleared, then the deleted page", async () => {
    window.localStorage.setItem("tether.prefs.v1", JSON.stringify({ theme: "dark" }));
    window.localStorage.setItem("tether.syllabus.u.u1.draft.c1", JSON.stringify("pasted text"));
    window.localStorage.setItem("cc.courseDraft.v1", JSON.stringify({ name: "Draft course" }));
    window.localStorage.setItem("another.site", "keep");
    window.sessionStorage.setItem("tether.deleted.v1", "{}");
    let resolve!: () => void;
    const r = setup({ erase: () => new Promise<void>((res) => (resolve = res)) });
    const leftAtDeletedPage: (string | null)[] = [];
    r.showDeleted.mockImplementation(() => leftAtDeletedPage.push(window.localStorage.getItem("tether.prefs.v1"), window.sessionStorage.getItem("tether.deleted.v1")));
    const dialog = await openDialog();
    const confirm = within(dialog).getByRole("button", { name: E.dialog.confirm });
    await userEvent.click(confirm);
    await waitFor(() => expect(confirm).toHaveAttribute("aria-busy", "true"));
    expect(confirm).toHaveTextContent("Deleting...");
    await waitFor(() => expect(r.api.eraseAccount).toHaveBeenCalledTimes(1));
    await userEvent.click(confirm);
    await userEvent.click(within(dialog).getByRole("button", { name: E.dialog.keep }));
    await userEvent.keyboard("{Escape}");
    expect(screen.getByRole("dialog")).toBeInTheDocument();
    expect(r.showDeleted).not.toHaveBeenCalled();
    expect(window.localStorage.getItem("tether.prefs.v1")).not.toBeNull(); // nothing is cleared before the 200
    resolve();
    await waitFor(() => expect(r.showDeleted).toHaveBeenCalledTimes(1));
    expect(r.api.eraseAccount).toHaveBeenCalledTimes(1);
    expect(leftAtDeletedPage).toEqual([null, null]); // cleared first, then the page
    expect(Object.keys(window.localStorage)).toEqual(["another.site"]);
    // The one thing written after the clear: the one-shot marker that lets the deleted page say so (it removes it).
    expect(Object.keys(window.sessionStorage)).toEqual(["tether.erased.v1"]);
    expect(confirm).toHaveAttribute("aria-busy", "true"); // stays busy: the page is being replaced
  });

  it.each([
    ["409 concurrency_conflict", err(409, "concurrency_conflict"), "Something changed while deleting. Nothing was deleted. Try again."],
    ["429", err(429, "rate_limited", 20), "One moment. Try again in about a minute. Nothing was deleted."],
    ["401 on a first attempt: signed out, never deleted, and no claim that nothing was deleted", err(401, "unauthenticated"), "Please sign in again."],
    ["400", err(400, "validation_failed"), "That did not work. Nothing was deleted."],
    ["403 csrf_failed", err(403, "csrf_failed"), E.problems.generic],
  ])("%s: the dialog stays open with one line, said once; focus stays on the confirm button; nothing is cleared", async (_name, thrown, text) => {
    window.localStorage.setItem("tether.prefs.v1", "{}");
    const r = setup({ erase: () => Promise.reject(thrown) });
    const dialog = await openDialog();
    const confirm = within(dialog).getByRole("button", { name: E.dialog.confirm });
    await userEvent.click(confirm);
    expect(await within(dialog).findByText(text)).toBeInTheDocument();
    expect(screen.queryByText("server detail")).toBeNull();
    expect(confirm).toHaveFocus();
    expect(confirm).not.toHaveAttribute("aria-busy");
    expect(r.statusLog).toEqual([text]); // the focus stays on the button, so the line is announced
    if (text === "Please sign in again.") expect(dialog.textContent).not.toMatch(/nothing was deleted|was deleted/i);
    expect(r.showDeleted).not.toHaveBeenCalled();
    expect(window.localStorage.getItem("tether.prefs.v1")).toBe("{}");
  });

  it("409 invalid_state: the dialog closes; 'Stop your lecture first.' with the link takes the place of Continue, and says nothing was deleted", async () => {
    const r = setup({ controls: [FRESH, FRESH, FRESH, LIVE], erase: () => Promise.reject(err(409, "invalid_state")) });
    const dialog = await openDialog();
    await userEvent.click(within(dialog).getByRole("button", { name: E.dialog.confirm }));
    const link = await screen.findByRole("link", { name: "Stop your lecture first." });
    expect(link).toHaveAttribute("href", `/lectures/${LECTURE}`);
    expect(link.parentElement).toHaveTextContent("Stop your lecture first. Nothing was deleted.");
    await waitFor(() => expect(link).toHaveFocus());
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(screen.queryByRole("button", { name: E.sheet.next })).toBeNull();
    expect(link).toHaveAccessibleDescription("Nothing was deleted."); // said with the link that has the focus
    expect(r.statusLog).toEqual([]); // and so not through the announcer as well
    expect(r.showDeleted).not.toHaveBeenCalled();
  });

  it("403 reauth_required: the dialog closes; one line with the focus, and the button now offers the sign-in", async () => {
    const r = setup({ erase: () => Promise.reject(err(403, "reauth_required")) });
    const dialog = await openDialog();
    await userEvent.click(within(dialog).getByRole("button", { name: E.dialog.confirm }));
    const line = await findLine("Sign in again to continue. Nothing was deleted.");
    await waitFor(() => expect(line).toHaveFocus());
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(screen.getByRole("button", { name: E.sheet.reauth })).toBeInTheDocument();
    expect(r.statusLog).toEqual([]); // the line has the focus: one announcement
    expect(r.api.startGoogleSignIn).not.toHaveBeenCalled();
    expect(r.showDeleted).not.toHaveBeenCalled();
  });

  it("another account is signed in now (another tab): nothing is sent; back on the page with one line; the sign-in state is read again", async () => {
    const r = setup({ me: [() => Promise.resolve({ ...ME, id: "u-other" })] });
    const dialog = await openDialog();
    await userEvent.click(within(dialog).getByRole("button", { name: E.dialog.confirm }));
    const line = await findLine(E.problems.conflict);
    await waitFor(() => expect(line).toHaveFocus());
    expect(r.api.eraseAccount).not.toHaveBeenCalled();
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(screen.getByRole("heading", { level: 1, name: S.title })).toBeInTheDocument();
    expect(auth.refresh).toHaveBeenCalledTimes(1);
    expect(r.statusLog).toEqual([]); // the line has the focus: one announcement
    expect(r.showDeleted).not.toHaveBeenCalled();
  });

  it("signed out before the press: nothing is sent; 'Please sign in again.' and no claim either way", async () => {
    const r = setup({ me: [() => Promise.reject(err(401, "unauthenticated"))] });
    const dialog = await openDialog();
    await userEvent.click(within(dialog).getByRole("button", { name: E.dialog.confirm }));
    expect(await within(dialog).findByText("Please sign in again.")).toBeInTheDocument();
    expect(dialog.textContent).not.toMatch(/was deleted/i);
    expect(r.api.eraseAccount).not.toHaveBeenCalled();
    expect(r.showDeleted).not.toHaveBeenCalled();
  });
});

describe("Delete everything: no answer (network error, timeout, any 5xx)", () => {
  beforeEach(() => {
    vi.useFakeTimers();
  });
  afterEach(() => {
    vi.useRealTimers();
  });
  const flush = (ms = 0) => act(async () => void (await vi.advanceTimersByTimeAsync(ms)));

  /** Opens step 2 with fake timers on (no waiting helpers: each step is flushed by hand). */
  async function toDialog() {
    await flush();
    fireEvent.click(screen.getByRole("button", { name: E.button }));
    await flush();
    fireEvent.click(screen.getByRole("button", { name: E.sheet.next }));
    await flush();
    return screen.getByRole("dialog", { name: E.dialog.heading });
  }
  const press = (dialog: HTMLElement) => fireEvent.click(within(dialog).getByRole("button", { name: /Delete everything|Deleting/ }));
  const signedIn = () => Promise.resolve(ME);
  const signedOut = () => Promise.reject(err(401, "unauthenticated"));
  const silent = () => Promise.reject(network());

  it.each([
    ["a network error", network()],
    ["the plain 500 of the web proxy", err(500, "http_error")],
  ])("%s: still busy, GET /me only 20 seconds after sending; 401 there means deleted: storage cleared, the deleted page", async (_name, thrown) => {
    window.localStorage.setItem("tether.prefs.v1", "{}");
    const r = setup({ erase: () => Promise.reject(thrown), me: [signedIn, signedOut] });
    const dialog = await toDialog();
    press(dialog);
    await flush(NO_ANSWER_WAIT_MS - 1);
    expect(r.api.eraseAccount).toHaveBeenCalledTimes(1);
    expect(r.api.getMe).toHaveBeenCalledTimes(1); // only the check before sending
    expect(within(dialog).getByRole("button", { name: E.dialog.busy })).toHaveAttribute("aria-busy", "true");
    expect(dialog.querySelector("[data-delete-problem]")).toBeNull();
    expect(r.showDeleted).not.toHaveBeenCalled();
    await flush(1);
    expect(r.api.getMe).toHaveBeenCalledTimes(2);
    expect(r.showDeleted).toHaveBeenCalledTimes(1);
    expect(window.localStorage.getItem("tether.prefs.v1")).toBeNull();
  });

  it("no answer, then GET /me 200: only now 'Nothing was deleted.'; nothing is cleared and the dialog can be used again", async () => {
    window.localStorage.setItem("tether.prefs.v1", "{}");
    const r = setup({ erase: silent, me: [signedIn] });
    const dialog = await toDialog();
    press(dialog);
    await flush(NO_ANSWER_WAIT_MS);
    expect(within(dialog).getByText("We could not reach the server. Nothing was deleted. Try again when you like.")).toBeInTheDocument();
    expect(r.api.getMe).toHaveBeenCalledTimes(2);
    expect(r.showDeleted).not.toHaveBeenCalled();
    expect(window.localStorage.getItem("tether.prefs.v1")).toBe("{}");
    expect(within(dialog).getByRole("button", { name: E.dialog.confirm })).not.toHaveAttribute("aria-busy");
  });

  it("no answer, and GET /me gets none either: the could-not-confirm line, never 'nothing was deleted'; a later 401 then means deleted", async () => {
    window.localStorage.setItem("tether.prefs.v1", "{}");
    const r = setup({ erase: silent, me: [signedIn, silent, signedOut] });
    const dialog = await toDialog();
    press(dialog);
    await flush(NO_ANSWER_WAIT_MS);
    const line = dialog.querySelector("[data-delete-problem]")!;
    expect(line).toHaveTextContent("We did not get an answer, so we could not confirm whether your data was deleted. Try again when you like.");
    expect(dialog.textContent).not.toMatch(/nothing was deleted/i);
    expect(r.showDeleted).not.toHaveBeenCalled();
    expect(window.localStorage.getItem("tether.prefs.v1")).toBe("{}");
    // The second press asks who is signed in first: 401 after an unanswered attempt means that attempt deleted the account.
    press(dialog);
    await flush();
    expect(r.api.eraseAccount).toHaveBeenCalledTimes(1); // nothing new is sent
    expect(r.showDeleted).toHaveBeenCalledTimes(1);
    expect(window.localStorage.getItem("tether.prefs.v1")).toBeNull();
  });

  it("after an unconfirmed press, a second press that also gets no answer keeps the could-not-confirm line", async () => {
    const r = setup({ erase: silent, me: [signedIn, silent, silent] });
    const dialog = await toDialog();
    press(dialog);
    await flush(NO_ANSWER_WAIT_MS);
    press(dialog);
    await flush();
    expect(dialog.querySelector("[data-delete-problem]")).toHaveTextContent(E.problems.unconfirmed);
    expect(dialog.textContent).not.toMatch(/nothing was deleted/i);
    expect(r.api.eraseAccount).toHaveBeenCalledTimes(1);
    expect(r.showDeleted).not.toHaveBeenCalled();
  });

  it("after an unconfirmed press, GET /me 200 settles it (nothing was deleted) and the delete is sent again", async () => {
    let n = 0;
    const r = setup({ erase: () => (n++ === 0 ? silent() : Promise.resolve()), me: [signedIn, silent, signedIn] });
    const dialog = await toDialog();
    press(dialog);
    await flush(NO_ANSWER_WAIT_MS);
    expect(dialog.querySelector("[data-delete-problem]")).toHaveTextContent(E.problems.unconfirmed);
    press(dialog);
    await flush();
    expect(r.api.eraseAccount).toHaveBeenCalledTimes(2);
    expect(r.showDeleted).toHaveBeenCalledTimes(1);
  });

  it("no answer, then GET /me 200 for ANOTHER account (another tab signed in meanwhile): could not confirm, never 'nothing was deleted'", async () => {
    window.localStorage.setItem("tether.prefs.v1", "{}");
    const r = setup({ erase: silent, me: [signedIn, () => Promise.resolve({ ...ME, id: "u-other" })] });
    const dialog = await toDialog();
    press(dialog);
    await flush(NO_ANSWER_WAIT_MS);
    expect(r.api.getMe).toHaveBeenCalledTimes(2);
    expect(dialog.querySelector("[data-delete-problem]")).toHaveTextContent(E.problems.unconfirmed);
    expect(dialog.textContent).not.toMatch(/nothing was deleted/i);
    expect(r.showDeleted).not.toHaveBeenCalled();
    expect(window.localStorage.getItem("tether.prefs.v1")).toBe("{}");
  });

  it("after an unconfirmed press, another account answering the next press settles nothing: the could-not-confirm line, and nothing is sent", async () => {
    const r = setup({ erase: silent, me: [signedIn, silent, () => Promise.resolve({ ...ME, id: "u-other" })] });
    const dialog = await toDialog();
    press(dialog);
    await flush(NO_ANSWER_WAIT_MS);
    expect(dialog.querySelector("[data-delete-problem]")).toHaveTextContent(E.problems.unconfirmed);
    press(dialog);
    await flush();
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(screen.getByRole("heading", { level: 1, name: S.title })).toBeInTheDocument();
    const lines = screen.getAllByText(E.problems.unconfirmed).filter((el) => !el.closest("[data-region]"));
    expect(lines).toHaveLength(1);
    expect(lines[0]).toHaveFocus();
    expect(document.querySelector("main, body")!.textContent).not.toMatch(/nothing was deleted/i);
    expect(r.api.eraseAccount).toHaveBeenCalledTimes(1);
    expect(auth.refresh).toHaveBeenCalledTimes(1);
    expect(r.showDeleted).not.toHaveBeenCalled();
  });

  it("about five seconds into 'Deleting...', one line joins it in the dialog, said once, with no number; it goes when the answer is known", async () => {
    const r = setup({ erase: silent, me: [signedIn] });
    const dialog = await toDialog();
    press(dialog);
    await flush(STILL_WORKING_AFTER_MS - 1);
    expect(dialog.querySelector("[data-still-working]")).toBeNull();
    expect(within(dialog).getByRole("button", { name: E.dialog.busy })).toHaveAttribute("aria-busy", "true");
    await flush(1);
    const line = dialog.querySelector("[data-still-working]")!;
    expect(line).toHaveTextContent("Still working. Keep this page open.");
    expect(dialog).toHaveAccessibleDescription("Your account and all its data will be deleted. You will be signed out. Still working. Keep this page open.");
    expect(dialog.textContent).not.toMatch(/[0-9]/); // no countdown, no timer
    expect(r.statusLog).toEqual(["Still working. Keep this page open."]);
    await flush(NO_ANSWER_WAIT_MS - STILL_WORKING_AFTER_MS);
    expect(dialog.querySelector("[data-still-working]")).toBeNull();
    expect(dialog.querySelector("[data-delete-problem]")).toHaveTextContent(E.problems.network);
    expect(r.statusLog.filter((t) => t === E.dialog.stillWorking)).toHaveLength(1);
  });

  it("an answer inside five seconds never shows the still-working line", async () => {
    const r = setup({ erase: () => new Promise<void>((_, reject) => setTimeout(() => reject(err(409, "concurrency_conflict")), 4000)) });
    const dialog = await toDialog();
    press(dialog);
    await flush(4000);
    expect(dialog.querySelector("[data-delete-problem]")).toHaveTextContent(E.problems.conflict);
    await flush(5000);
    expect(dialog.querySelector("[data-still-working]")).toBeNull();
    expect(r.statusLog).toEqual([E.problems.conflict]);
  });

  it("before anything was sent, no answer from GET /me is a plain 'could not reach the server': nothing was deleted", async () => {
    const r = setup({ me: [silent] });
    const dialog = await toDialog();
    press(dialog);
    await flush();
    expect(within(dialog).getByText(E.problems.network)).toBeInTheDocument();
    expect(r.api.eraseAccount).not.toHaveBeenCalled();
  });
});
