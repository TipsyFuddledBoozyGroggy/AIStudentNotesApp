import { ApiError, type ApiClient } from "@/lib/api";
import { hasZipEndRecord } from "@/lib/account/zip";
import { downloadBlob } from "@/lib/download";
import { DRAFT_KEY as COURSE_DRAFT_KEY } from "../CourseForm";
import { EXPORT_ALL_COPY as X } from "./copy";

// The rules of account.v1 that have no screen in them (docs/API_CONTRACTS_ACCOUNT.md sections 3 and 4, "client rules"),
// kept apart from the components so each rule has one place and one direct test (accountFlow.test.ts).

// ---------------------------------------------------------------------------------------------------------------------
// Download a copy of your data
// ---------------------------------------------------------------------------------------------------------------------

export type ExportOutcome = { kind: "done" } | { kind: "signedOut" } | { kind: "problem"; text: string };

/** A Retry-After above this is not "about a minute" (the hourly export limit), so the line must not say so. */
const ABOUT_A_MINUTE_SECONDS = 90;
/** How long the saved file's local Blob URL stays valid after the click: an archive can be up to 100 MB. */
const EXPORT_URL_LIFETIME_MS = 60_000;

/**
 * One export press. The download counts as complete only if the fetch resolved AND the Blob ends with the ZIP end
 * record (contract section 4): the server never writes that record after a failure, and a stream cut on the way can
 * still arrive as a normal response. Nothing is saved to the device unless the check passes.
 */
export async function runExport(
  api: Pick<ApiClient, "exportAccountData">,
  save: (blob: Blob, name: string) => boolean = (blob, name) => downloadBlob(blob, name, EXPORT_URL_LIFETIME_MS),
): Promise<ExportOutcome> {
  try {
    const { blob, fileName } = await api.exportAccountData();
    if (!(await hasZipEndRecord(blob))) return { kind: "problem", text: X.incomplete };
    return save(blob, fileName) ? { kind: "done" } : { kind: "problem", text: X.incomplete };
  } catch (e) {
    if (e instanceof ApiError) {
      if (e.isUnauthenticated) return { kind: "signedOut" };
      if (e.status === 413 && e.code === "export_too_large") return { kind: "problem", text: X.tooLarge };
      if (e.status === 429) return { kind: "problem", text: (e.retryAfterSeconds ?? 0) > ABOUT_A_MINUTE_SECONDS ? X.rateLater : X.rate };
    }
    return { kind: "problem", text: X.incomplete };
  }
}

// ---------------------------------------------------------------------------------------------------------------------
// Delete everything
// ---------------------------------------------------------------------------------------------------------------------

/**
 * What one Delete press came to.
 * - `deleted`: a 200, or a 401 that follows an unanswered attempt (this press's own, through the check, or an earlier one).
 * - `signedOut`: a 401 to a first attempt. Signed out, never deleted.
 * - `notDeleted`: no answer, then `GET /me` answered 200 for the SAME user id: the server had finished and nothing was deleted.
 * - `unconfirmed`: no answer, and the check got none either. Whether the account exists is NOT known.
 */
export type EraseOutcome =
  | { kind: "deleted" }
  | { kind: "live" }
  | { kind: "reauth" }
  | { kind: "conflict" }
  | { kind: "rate" }
  | { kind: "signedOut" }
  | { kind: "notDeleted" }
  | { kind: "unconfirmed" }
  | { kind: "generic" };

/**
 * The server has committed or abandoned the delete within 15 seconds of the request (contract section 3), and the web
 * proxy answers a plain 500 after 30 seconds of silence. So 20 seconds after sending, `GET /me` tells the truth.
 */
export const NO_ANSWER_WAIT_MS = 20_000;
/** The one check after no answer must not hang either. */
export const PROBE_TIMEOUT_MS = 10_000;

export interface EraseDeps {
  api: Pick<ApiClient, "eraseAccount" | "getMe">;
  /** True when an earlier press on this page ended `unconfirmed`: a 401 now means that press deleted the account. */
  unansweredBefore: boolean;
  /** The account this press is about (the id `GET /me` gave just before sending). */
  userId: string;
  now?: () => number;
  wait?: (ms: number) => Promise<void>;
}

const sleep = (ms: number) => new Promise<void>((resolve) => setTimeout(resolve, ms));

/** Runs `call` with an AbortSignal that fires after `ms`. The timer is always cleared. */
async function withTimeout<T>(ms: number, call: (signal: AbortSignal) => Promise<T>): Promise<T> {
  const ctl = new AbortController();
  const timer = setTimeout(() => ctl.abort(), ms);
  try {
    return await call(ctl.signal);
  } finally {
    clearTimeout(timer);
  }
}

/** A network error, a timeout, any 5xx and a 2xx that is not the contract's body all count as "no answer". */
const noAnswer = (e: unknown) => !(e instanceof ApiError) || e.isNetwork || e.status >= 500;

/**
 * One Delete press, by the contract's no-answer rule. The request is given up after 20 seconds (the server is done by
 * then). After no answer it waits until 20 seconds have passed since the request was SENT, then calls `GET /me` once:
 * 401 means the account was deleted, a 200 with a user means nothing was deleted, anything else is `unconfirmed`.
 * It never reports "nothing was deleted" without that 200.
 */
export async function runErasure({ api, userId, unansweredBefore, now = Date.now, wait = sleep }: EraseDeps): Promise<EraseOutcome> {
  const sentAt = now();
  try {
    await withTimeout(NO_ANSWER_WAIT_MS, (signal) => api.eraseAccount({ signal }));
    return { kind: "deleted" };
  } catch (e) {
    if (noAnswer(e)) {
      const left = NO_ANSWER_WAIT_MS - (now() - sentAt);
      if (left > 0) await wait(left);
      const who = await whoIsSignedIn(api);
      if (who.kind === "signedOut") return { kind: "deleted" };
      // Only the SAME account still being there proves nothing was deleted. Another account answering (another tab
      // finished a sign-in meanwhile) says nothing about this one (review AWR-03).
      return { kind: who.kind === "signedIn" && who.userId === userId ? "notDeleted" : "unconfirmed" };
    }
    const err = e as ApiError;
    if (err.isUnauthenticated) return { kind: unansweredBefore ? "deleted" : "signedOut" };
    if (err.status === 409) return { kind: err.code === "invalid_state" ? "live" : "conflict" };
    if (err.status === 403 && err.code === "reauth_required") return { kind: "reauth" };
    if (err.status === 429) return { kind: "rate" };
    return { kind: "generic" };
  }
}

export type WhoIsSignedIn = { kind: "signedIn"; userId: string } | { kind: "signedOut" } | { kind: "noAnswer" };

/**
 * `GET /me` once, bounded to 10 seconds. `signedIn` needs a real profile with an id (a 200 that is some other page proves
 * nothing); `signedOut` is a 401; everything else is `noAnswer`. Used for the check after an unanswered delete, for the
 * same-account check on return from a second sign-in, and just before a delete is sent.
 */
export async function whoIsSignedIn(api: Pick<ApiClient, "getMe">): Promise<WhoIsSignedIn> {
  try {
    const me: unknown = await withTimeout(PROBE_TIMEOUT_MS, (signal) => api.getMe({ signal }));
    const id = typeof me === "object" && me !== null ? (me as { id?: unknown }).id : undefined;
    return typeof id === "string" && id.length > 0 ? { kind: "signedIn", userId: id } : { kind: "noAnswer" };
  } catch (e) {
    return e instanceof ApiError && e.isUnauthenticated ? { kind: "signedOut" } : { kind: "noAnswer" };
  }
}

/**
 * After a confirmed delete: every `tether.*` key in localStorage and sessionStorage goes (contract section 3: settings,
 * drafts, the per-user lecture keys that carry the user id, the sign-in return markers). The course form's draft is
 * student text under an older key name (`cc.courseDraft.v1`), so it goes too. `cc.mockdb.*` is deliberately KEPT: it is
 * the MSW mock layer's stand-in database (dev mock mode only), not product data; the mock's erasure handler removes the
 * account from it. Never throws: a browser with storage blocked kept nothing.
 */
export function clearDeviceData(): void {
  for (const pick of [() => window.localStorage, () => window.sessionStorage]) {
    try {
      const store = pick();
      const keys: string[] = [];
      for (let i = 0; i < store.length; i++) {
        const k = store.key(i);
        if (k !== null && (k.startsWith("tether.") || k === COURSE_DRAFT_KEY)) keys.push(k);
      }
      for (const k of keys) store.removeItem(k);
    } catch {
      /* storage unavailable */
    }
  }
}

// One-shot marker for the public deleted page (review AWR-10). Written by the settings page AFTER the clear above and
// removed by the deleted page on its first read, so the sentence "Your Tether data was deleted." is shown only to the
// browser tab that just had a confirmed delete, never to someone who merely opens the address. It holds no data.
const ERASED_KEY = "tether.erased.v1";

export function markErased(): void {
  try {
    window.sessionStorage.setItem(ERASED_KEY, "1");
  } catch {
    /* storage unavailable: the deleted page then makes no claim, which is the safe side */
  }
}

/** Read once: true when this tab just finished a confirmed delete. Always removes the marker. */
export function takeErased(): boolean {
  try {
    const found = window.sessionStorage.getItem(ERASED_KEY) !== null;
    window.sessionStorage.removeItem(ERASED_KEY);
    return found;
  } catch {
    return false;
  }
}
