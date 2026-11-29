"use client";

import Link from "next/link";
import { useRouter } from "next/navigation";
import { useCallback, useEffect, useId, useRef, useState, type ReactNode } from "react";
import { api as defaultApi, ApiError, type AccountDataControls, type ApiClient, type AuthMethods, type UserProfile } from "@/lib/api";
import { rememberReauthUser, takeReauthUser, takeReturnPath, useRequireUser } from "../AuthProvider";
import { AnnouncerProvider, useAnnouncer } from "../lecture/Announcer";
import { signInStartProblemText } from "../SignInView";
import { startGoogleSignIn } from "../signInStart";
import { ConfirmDialog } from "../syllabus/ConfirmDialog";
import { clearDeviceData, markErased, runErasure, runExport, whoIsSignedIn } from "./accountFlow";
import { ERASE_COPY as E, EXPORT_ALL_COPY as X, SETTINGS_COPY as S } from "./copy";

/** Where a second sign-in comes back to (account.v1 section 3). The page never decides anything from this query. */
export const REAUTH_RETURN_PATH = "/settings?step=confirm";
export const DELETED_PATH = "/deleted";

export type AccountApi = Pick<ApiClient, "getMe" | "getDataControls" | "exportAccountData" | "eraseAccount" | "getAuthMethods" | "startGoogleSignIn" | "devLogin">;

export interface SettingsPageProps {
  api?: AccountApi;
  /** Leaves for Google's sign-in page. */
  leave?: (url: string) => void;
  /**
   * Shows the public deleted page after a confirmed delete. A full page load that replaces this entry: nothing of the
   * deleted account stays in memory (the signed-in shell, the look, drafts), and Back does not return here.
   */
  showDeleted?: () => void;
}

/**
 * Settings (ADR-021 section 7; docs/ux/delete-wording-draft.md 5.4): the signed-in name and the "Your data" section with
 * "Download a copy of your data" and "Delete everything". Every result line is said through the existing announcer
 * (its two regions; no new live region) and is also on the page as text.
 */
export function SettingsPage({
  api = defaultApi,
  leave = (url) => window.location.assign(url),
  showDeleted = () => window.location.replace(DELETED_PATH),
}: SettingsPageProps = {}) {
  const { status, user, refresh } = useRequireUser();
  if (status !== "authenticated" || !user)
    return (
      <p role="status" className="text-muted">
        {S.loading}
      </p>
    );
  return (
    <AnnouncerProvider>
      <YourAccount user={user} api={api} leave={leave} showDeleted={showDeleted} refreshAuth={refresh} />
    </AnnouncerProvider>
  );
}

type Controls = { s: "checking" } | { s: "unknown" } | { s: "ready"; c: AccountDataControls };
/** `arriving`: back from a second sign-in, while the two checks run. `sheet`: step 1. */
type View = "settings" | "arriving" | "sheet";
type FocusTarget = "h1" | "opener" | "keep" | "blocked" | "note";

/** How long "Deleting..." stays alone before the "Still working" line joins it. */
export const STILL_WORKING_AFTER_MS = 5000;

const isFresh = (c: AccountDataControls) => c.recentSignIn.fresh && c.recentSignIn.secondsLeft > 0;
const lecturePath = (sessionId: string) => `/lectures/${encodeURIComponent(sessionId)}`;

interface YourAccountProps {
  user: UserProfile;
  api: AccountApi;
  leave(url: string): void;
  showDeleted(): void;
  refreshAuth(): Promise<void>;
}

function YourAccount({ user, api, leave, showDeleted, refreshAuth }: YourAccountProps) {
  const router = useRouter();
  // The arrival effect runs once: a router, client or refresh whose identity changes between renders must not re-run it.
  const routerRef = useRef(router);
  routerRef.current = router;
  const apiRef = useRef(api);
  apiRef.current = api;
  const refreshRef = useRef(refreshAuth);
  refreshRef.current = refreshAuth;
  const announcer = useAnnouncer();

  const [view, setView] = useState<View>("settings");
  const [controls, setControls] = useState<Controls>({ s: "checking" });
  // The sign-in is recent until this moment on THIS device's clock, counted from when the answer arrived
  // (`secondsLeft` seconds later). It is never compared with a server time; the server decides again at each step.
  const [freshUntil, setFreshUntil] = useState<number | null>(null);
  const [downloading, setDownloading] = useState(false);
  const [downloadLine, setDownloadLine] = useState<{ ok: boolean; text: string } | null>(null);
  const [opening, setOpening] = useState(false);
  const [outside, setOutside] = useState<string | null>(null);
  const [continuing, setContinuing] = useState(false);
  const [sheetNote, setSheetNote] = useState<string | null>(null);
  /** A delete was refused because a lecture is live: the blocked line then also says nothing was deleted. */
  const [refused, setRefused] = useState(false);
  const [dialogOpen, setDialogOpen] = useState(false);
  const [busy, setBusy] = useState(false);
  const [dialogProblem, setDialogProblem] = useState<string | null>(null);
  /** Back from a second sign-in as ANOTHER account: said once on step 1, before anything can be pressed (AWR-02). */
  const [otherAccount, setOtherAccount] = useState(false);
  /** "Deleting..." has been up for about five seconds (AWR-09). */
  const [stillWorking, setStillWorking] = useState(false);
  const ids = useId();
  /** An earlier press got no answer and neither did its one check: a 401 after that means the account was deleted. */
  const unanswered = useRef(false);
  /** The dialog opened by itself on return from a sign-in, so there is no opener for the focus to go back to. */
  const autoOpened = useRef(false);
  /** One number per Continue press. Keep my account, or leaving the page, makes a press that is still running stale. */
  const flow = useRef(0);
  useEffect(
    () => () => {
      flow.current++;
    },
    [],
  );

  const h1Ref = useRef<HTMLHeadingElement>(null);
  const openerRef = useRef<HTMLButtonElement>(null);
  const keepRef = useRef<HTMLButtonElement>(null);
  const blockedRef = useRef<HTMLAnchorElement>(null);
  const noteRef = useRef<HTMLParagraphElement>(null);
  const want = useRef<FocusTarget | null>("h1"); // arriving on the page: the heading

  // Focus follows what just changed. Runs after every render and waits until the wanted element exists.
  useEffect(() => {
    const target = want.current;
    if (target === null || dialogOpen) return; // never from under an open dialog
    const el =
      target === "h1"
        ? h1Ref.current
        : target === "opener"
          ? (openerRef.current ?? blockedRef.current)
          : target === "keep"
            ? keepRef.current
            : target === "blocked"
              ? (blockedRef.current ?? noteRef.current)
              : noteRef.current;
    if (!el) return;
    want.current = null;
    el.focus();
  });

  const fresh = freshUntil !== null;
  useEffect(() => {
    if (freshUntil === null) return;
    const timer = setTimeout(() => setFreshUntil(null), Math.max(0, freshUntil - Date.now()));
    return () => clearTimeout(timer);
  }, [freshUntil]);

  /** Reads the state from the server. null when it could not be read (a 401 sends the student to sign in). */
  const loadControls = useCallback(async (): Promise<AccountDataControls | null> => {
    try {
      const c = await apiRef.current.getDataControls();
      setControls({ s: "ready", c });
      setFreshUntil(isFresh(c) ? Date.now() + c.recentSignIn.secondsLeft * 1000 : null);
      return c;
    } catch (e) {
      if (e instanceof ApiError && e.isUnauthenticated) void refreshRef.current();
      setControls((prev) => (prev.s === "checking" ? { s: "unknown" } : prev));
      return null;
    }
  }, []);

  // Arrival. Read once, and kept in a ref across StrictMode's simulated remount (the marker is removed by the first read).
  const arrival = useRef<{ returning: boolean; leftAs: string | null } | null>(null);
  useEffect(() => {
    if (arrival.current === null) {
      const returning = new URLSearchParams(window.location.search).get("step") === "confirm";
      arrival.current = { returning, leftAs: takeReauthUser() };
      if (returning) routerRef.current.replace("/settings"); // the query is spent: a reload starts from the plain page
    }
    const { returning, leftAs } = arrival.current;
    let cancelled = false;
    if (returning) setView("arriving");
    void (async () => {
      const c = await loadControls();
      if (cancelled || !returning) return;
      // Step 2 opens only when ALL of this holds: this tab left for a second sign-in as some user, the server says the
      // sign-in is recent and no lecture is live, and GET /me is that same user (the chooser offers other accounts).
      // The URL alone opens nothing but step 1; a cancelled sign-in and another account end at step 1 too.
      let confirmNow = false;
      let different = false;
      if (leftAs !== null) {
        const who = await whoIsSignedIn(apiRef.current);
        if (cancelled) return;
        different = who.kind === "signedIn" && who.userId !== leftAs;
        confirmNow = who.kind === "signedIn" && who.userId === leftAs && c !== null && !c.liveLecture && isFresh(c);
      }
      arrival.current = { returning: false, leftAs: null };
      setView("sheet");
      if (confirmNow) {
        autoOpened.current = true;
        setDialogOpen(true); // the dialog takes the focus
      } else {
        // Step 1. For another account the note is part of what the focused button is described by, so it is heard once,
        // with the focus, and is not sent through the announcer as well.
        setOtherAccount(different);
        want.current = "keep";
      }
    })();
    return () => {
      cancelled = true;
    };
  }, [loadControls]);

  // Back from Google's page can restore this one from the back-forward cache with Continue still busy and the return
  // markers still set: make the button usable again and forget that start (as the sign-in page does, O8).
  useEffect(() => {
    const onPageShow = (e: PageTransitionEvent) => {
      if (!e.persisted) return;
      setContinuing(false);
      takeReauthUser();
      takeReturnPath();
    };
    window.addEventListener("pageshow", onPageShow);
    return () => window.removeEventListener("pageshow", onPageShow);
  }, []);

  const live = controls.s === "ready" ? controls.c.liveLecture : null;

  // "Stop your lecture first." has no button to press again, so the state is read again when the student comes back to
  // this tab (they may have stopped the lecture in another one).
  useEffect(() => {
    if (live === null) return;
    const onVisible = () => {
      if (document.visibilityState === "visible") void loadControls();
    };
    document.addEventListener("visibilitychange", onVisible);
    return () => document.removeEventListener("visibilitychange", onVisible);
  }, [live, loadControls]);

  // Another account in this tab (see confirm): start again from the plain page.
  const shownFor = useRef(user.id);
  useEffect(() => {
    if (shownFor.current === user.id) return;
    shownFor.current = user.id;
    unanswered.current = false;
    setDialogOpen(false);
    setBusy(false);
    setView("settings");
    void loadControls();
  }, [user.id, loadControls]);

  async function download() {
    if (downloading) return;
    setDownloading(true);
    setDownloadLine(null);
    announcer.status(X.busy);
    const r = await runExport(api);
    setDownloading(false);
    if (r.kind === "signedOut") {
      void refreshAuth(); // the page then goes to sign-in and comes back here
      return;
    }
    const line = r.kind === "done" ? { ok: true, text: X.done } : { ok: false, text: r.text };
    setDownloadLine(line);
    announcer.status(line.text);
  }

  // One announcement per change (draft 6.2; review AWR-07). Where the focus moves to the new line, the focus is the
  // announcement and nothing goes through the announcer. Where the focus stays on a button, `say` announces the line.

  /** The live lecture replaces the button; the focus goes to the link that took its place. */
  function showBlocked() {
    want.current = "blocked";
  }

  /** A line under a button that keeps the focus: shown and announced. */
  function say(set: (text: string) => void, text: string) {
    set(text);
    announcer.status(text);
  }

  /** A line that takes the focus: shown, and heard through the focus alone. */
  function showAndFocus(set: (text: string) => void, text: string) {
    want.current = "note";
    set(text);
  }

  // After about five seconds of "Deleting...", one calm line joins it in the dialog. The focus stays on the busy button,
  // so the line is also announced, once. No number is shown.
  useEffect(() => {
    if (!busy) {
      setStillWorking(false);
      return;
    }
    const timer = setTimeout(() => {
      setStillWorking(true);
      announcer.status(E.dialog.stillWorking);
    }, STILL_WORKING_AFTER_MS);
    return () => clearTimeout(timer);
  }, [busy, announcer]);

  async function openSheet() {
    if (opening) return;
    setOpening(true);
    setOutside(null);
    const c = await loadControls();
    setOpening(false);
    if (c === null) return say(setOutside, E.problems.network);
    if (c.liveLecture) return showBlocked();
    setSheetNote(null);
    setRefused(false);
    setDownloadLine(null);
    want.current = "keep";
    setView("sheet");
  }

  function keepAccount() {
    flow.current++; // a Continue still on its way must not open step 2 or leave for a sign-in after this
    setContinuing(false);
    setSheetNote(null);
    setOtherAccount(false);
    setRefused(false);
    setDownloadLine(null);
    want.current = "opener";
    setView("settings");
  }

  function openDialog() {
    setDialogProblem(null);
    setDialogOpen(true);
  }

  /** Continue, under either label. The server is asked again first; nothing here trusts what the page showed. */
  async function onContinue() {
    if (continuing) return;
    const run = ++flow.current;
    const stale = () => flow.current !== run;
    const offeredSignIn = !fresh;
    setContinuing(true);
    setSheetNote(null);
    setOtherAccount(false);
    setRefused(false);
    const c = await loadControls();
    if (stale()) return;
    if (c === null) {
      setContinuing(false);
      return say(setSheetNote, E.problems.network);
    }
    // First, always: a new sign-in ends the current login, which would cut a recording (contract section 3).
    if (c.liveLecture) {
      setContinuing(false);
      return showBlocked();
    }
    if (isFresh(c)) {
      setContinuing(false);
      return openDialog();
    }
    if (!offeredSignIn) {
      // The button said "Continue" but the sign-in is no longer recent. It now offers the sign-in; nothing leaves the
      // page until the student presses that.
      setContinuing(false);
      return say(setSheetNote, E.problems.reauthNeeded);
    }
    await signInAgain(stale);
  }

  /** The ordinary sign-in (auth.v1, purpose `signin`), or dev login for this account where the server offers only that. */
  async function signInAgain(stale: () => boolean) {
    const stop = (text: string) => {
      setContinuing(false);
      say(setSheetNote, text);
    };
    const startProblem = (e: unknown) => signInStartProblemText(e instanceof ApiError && e.isNetwork ? "network" : e instanceof ApiError && e.status === 429 ? "rate_limited" : "unavailable");
    let methods: AuthMethods;
    try {
      methods = await api.getAuthMethods();
    } catch (e) {
      return stale() ? undefined : stop(startProblem(e));
    }
    if (stale()) return;
    if (methods.google) {
      rememberReauthUser(user.id);
      const problem = await startGoogleSignIn({
        api,
        returnPath: REAUTH_RETURN_PATH,
        // Keep my account pressed while the start was on its way: stay.
        navigate: (url) => {
          if (!stale()) leave(url);
        },
      });
      if (stale()) {
        takeReauthUser();
        takeReturnPath();
        return;
      }
      if (problem === null) return; // leaving for Google: the button stays busy
      takeReauthUser();
      return stop(signInStartProblemText(problem));
    }
    if (!methods.devLogin) return stop(signInStartProblemText("unavailable"));
    // Development only (Google off, dev login on): the same button signs this account in again, without leaving.
    try {
      await api.devLogin(user.email);
    } catch (e) {
      return stale() ? undefined : stop(startProblem(e));
    }
    const c = await loadControls();
    const who = c === null ? null : await whoIsSignedIn(api);
    if (stale()) return;
    setContinuing(false);
    if (c === null || who === null || who.kind === "noAnswer") return say(setSheetNote, E.problems.network);
    if (who.kind === "signedOut" || who.userId !== user.id) return void refreshAuth();
    if (c.liveLecture) return showBlocked();
    if (isFresh(c)) return openDialog();
    say(setSheetNote, E.problems.reauthNeeded);
  }

  function finishDeleted() {
    clearDeviceData();
    markErased(); // after the clear: the one-shot proof that lets the deleted page say so; that page removes it
    showDeleted(); // stays busy: the page is about to be replaced
  }

  async function confirm() {
    if (busy) return;
    setBusy(true);
    setDialogProblem(null);
    const stay = (text: string) => {
      setBusy(false);
      say(setDialogProblem, text);
    };
    // The delete removes whichever account the cookie holds. Another tab can have signed in as someone else since this
    // page loaded, so ask who is signed in now. The same answer settles an earlier press that got no answer.
    const who = await whoIsSignedIn(api);
    if (who.kind === "signedOut") return unanswered.current ? finishDeleted() : stay(E.problems.signedOut);
    if (who.kind === "noAnswer") return stay(unanswered.current ? E.problems.unconfirmed : E.problems.network);
    if (who.userId !== user.id) {
      // Another account answering proves nothing about this one: after an unanswered press the page still cannot say
      // that nothing was deleted (AWR-03).
      const text = unanswered.current ? E.problems.unconfirmed : E.problems.conflict;
      setBusy(false);
      setDialogOpen(false);
      setView("settings");
      showAndFocus(setOutside, text);
      void refreshAuth();
      return;
    }
    unanswered.current = false; // this same account is there, so no earlier press deleted it
    const r = await runErasure({ api, userId: user.id, unansweredBefore: unanswered.current });
    switch (r.kind) {
      case "deleted":
        return finishDeleted();
      case "live": {
        // The line with the link needs the lecture's id, so the state is read again.
        const c = await loadControls();
        setBusy(false);
        setDialogOpen(false);
        if (c?.liveLecture) {
          setRefused(true); // the link then carries "Nothing was deleted." as its description
          want.current = "blocked";
        } else {
          // Read again and no lecture is live: it stopped in between, so something changed. Not read: say what the server said.
          showAndFocus(setSheetNote, c === null ? E.problems.live : E.problems.conflict);
        }
        return;
      }
      case "reauth":
        setFreshUntil(null); // Continue now offers the sign-in
        setBusy(false);
        setDialogOpen(false);
        return showAndFocus(setSheetNote, E.problems.reauth);
      case "conflict":
        return stay(E.problems.conflict);
      case "rate":
        return stay(E.problems.rate);
      case "signedOut":
        return stay(E.problems.signedOut);
      case "notDeleted":
        return stay(E.problems.network);
      case "unconfirmed":
        unanswered.current = true;
        return stay(E.problems.unconfirmed);
      default:
        return stay(E.problems.generic);
    }
  }

  const downloadResult = downloadLine ? (
    downloadLine.ok ? (
      <p data-download-line className="mt-3 max-w-prose">
        {downloadLine.text}
      </p>
    ) : (
      <div data-download-line className="note note-notice mt-3 max-w-prose">
        <p className="font-semibold">{downloadLine.text}</p>
      </div>
    )
  ) : null;

  const refusedId = `${ids}-refused`;
  const blockedLink = live ? (
    <Link ref={blockedRef} href={lecturePath(live.sessionId)} aria-describedby={refused && view === "sheet" ? refusedId : undefined} className="link inline-flex min-h-[44px] items-center">
      {E.blocked}
    </Link>
  ) : null;

  let page: ReactNode;
  if (view === "arriving") {
    // Plain text, no live region: it is on screen for the two requests of the return check only.
    page = <p className="text-muted">{S.loading}</p>;
  } else if (view === "settings") {
    page = (
      <div>
        <h1 ref={h1Ref} tabIndex={-1} className="display text-display">
          {S.title}
        </h1>

        <section aria-labelledby="settings-account-heading" className="desk-section mt-12">
          <h2 id="settings-account-heading" className="label desk-label">
            {S.account}
          </h2>
          <div className="desk-body">
            <p className="max-w-prose break-words">{S.signedInAs(user.displayName)}</p>
          </div>
        </section>

        <section aria-labelledby="your-data-heading" className="desk-section mt-12">
          <h2 id="your-data-heading" className="label desk-label">
            {S.section}
          </h2>
          <div className="desk-body">
            <div>
              <button type="button" className="btn-secondary" aria-disabled={downloading ? true : undefined} aria-busy={downloading ? true : undefined} onClick={() => void download()}>
                {downloading ? X.busy : X.button}
              </button>
              {downloadResult}
            </div>
            <div className="mt-6">
              {controls.s === "checking" ? null : live ? (
                <p>{blockedLink}</p>
              ) : (
                // Destructive: bordered, never filled (globals.css .btn-danger).
                <button ref={openerRef} type="button" className="btn-danger" aria-disabled={opening ? true : undefined} aria-busy={opening ? true : undefined} onClick={() => void openSheet()}>
                  {E.button}
                </button>
              )}
              {outside ? (
                <div className="note note-notice mt-3 max-w-prose">
                  <p ref={noteRef} tabIndex={-1} className="font-semibold">
                    {outside}
                  </p>
                </div>
              ) : null}
            </div>
          </div>
        </section>
      </div>
    );
  } else {
    // Step 1 (draft 5.4): a sheet, not a dialog, because it has to be read. The safe choice is the filled button and has
    // the focus; Continue is never filled.
    page = (
      <div className="max-w-sheet">
        <h1 id={`${ids}-h1`} className="display text-3xl">
          {E.sheet.h1}
        </h1>
        {/* Which account this is about: after a second sign-in it can be a different one than the student expects. */}
        <p className="mt-1 break-words text-muted">{S.signedInAs(user.displayName)}</p>
        <div className="sheet sheet-page mt-6 space-y-4">
          <p id={`${ids}-body`}>{E.sheet.body}</p>
          <ul className="list-disc space-y-1 pl-5 marker:text-muted">
            {E.sheet.list.map((t) => (
              <li key={t}>{t}</li>
            ))}
          </ul>
          <p id={`${ids}-cannot`} className="font-semibold">
            {E.sheet.cannot}
          </p>
          <h2 className="pt-2 text-lg font-semibold">{E.sheet.staysHeading}</h2>
          <ul className="list-disc space-y-1 pl-5 marker:text-muted">
            {controls.s === "ready" && controls.c.googleCopiesPossible ? <li>{E.sheet.staysGoogle}</li> : null}
            <li>{E.sheet.staysDevice}</li>
          </ul>
          <div>
            <p>
              {E.sheet.copyFirstLead}{" "}
              <button type="button" className="link" aria-disabled={downloading ? true : undefined} aria-busy={downloading ? true : undefined} onClick={() => void download()}>
                {downloading ? X.busy : E.sheet.copyFirstAction}
              </button>
              {downloading ? null : "."}
            </p>
            {downloadResult}
          </div>
          {sheetNote ? (
            <div className="note note-notice max-w-prose">
              <p ref={noteRef} tabIndex={-1} className="font-semibold">
                {sheetNote}
              </p>
            </div>
          ) : null}
          {otherAccount ? (
            <div className="note note-notice max-w-prose">
              <p id={`${ids}-other`} className="font-semibold">
                {E.problems.otherAccount}
              </p>
            </div>
          ) : null}
          <div className="flex flex-wrap items-center gap-3 pt-2">
            {/* The focus lands here (draft 5.4), below everything that has to be read. So the button is described by the
                heading, the first sentence and "It can't be undone." (and first by the other-account note when there is
                one): a screen reader says them with the button, not only "Keep my account, button" (review AWR-01). */}
            <button
              ref={keepRef}
              type="button"
              className="btn-primary"
              aria-describedby={`${otherAccount ? `${ids}-other ` : ""}${ids}-h1 ${ids}-body ${ids}-cannot`}
              onClick={keepAccount}
            >
              {E.sheet.back}
            </button>
            {live ? (
              // No Continue and no sign-in while a lecture is live.
              <p>
                {blockedLink}
                {refused ? <span id={refusedId}> {E.problems.nothingDeleted}</span> : null}
              </p>
            ) : (
              <button type="button" className="btn-secondary" aria-disabled={continuing ? true : undefined} aria-busy={continuing ? true : undefined} onClick={() => void onContinue()}>
                {fresh ? E.sheet.next : E.sheet.reauth}
              </button>
            )}
          </div>
        </div>
      </div>
    );
  }

  return (
    <>
      {page}
      {/* Step 2 (draft 5.4, 6.1): the shared destructive dialog. Focus starts on the keep button, Escape keeps, and both
          buttons ignore presses while the request is out (a cancelled request could still have deleted). */}
      <ConfirmDialog
        open={dialogOpen}
        heading={E.dialog.heading}
        confirmLabel={E.dialog.confirm}
        cancelLabel={E.dialog.keep}
        busy={busy}
        busyLabel={E.dialog.busy}
        onConfirm={() => void confirm()}
        onCancel={() => {
          setDialogOpen(false);
          if (autoOpened.current) {
            autoOpened.current = false;
            want.current = "keep";
          }
        }}
      >
        <p>{E.dialog.body}</p>
        {busy && stillWorking ? <p data-still-working>{E.dialog.stillWorking}</p> : null}
        {dialogProblem ? (
          <p data-delete-problem className="font-semibold text-ink">
            {dialogProblem}
          </p>
        ) : null}
      </ConfirmDialog>
    </>
  );
}
