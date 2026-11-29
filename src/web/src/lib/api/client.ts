import { notesRequestBody } from "@/lib/lecture/aiPayloads";
import { ApiError } from "./errors";
import type { AccountDataControls, AccountExportFile, AudioTicket, AuthMethods, Course, CourseList, CreateCourseInput, CreateSessionInput, GoogleSignInStart, LectureSessionDto, ProblemDetails, SessionList, UserProfile } from "./types";

/**
 * The only module that knows how to talk HTTP to the backend. UI code depends on
 * the ApiClient interface, so MSW (today) and the ASP.NET Core API (later) are
 * interchangeable. TODO(backend): send X-CSRF-TOKEN on unsafe methods once the
 * antiforgery endpoint is specified (backend-foundation.md section 4).
 */
export interface ApiClient {
  /** `signal` lets the erasure flow bound its one check after an unanswered delete (account.v1 section 3). */
  getMe(opts?: { signal?: AbortSignal }): Promise<UserProfile>;
  /**
   * account.v1 `GET /me/data-controls`: what the "Your data" screens may offer. The body is checked against the contract's
   * shape; anything else is refused as `malformed_response`, so no screen acts on a half-read answer. Errors: 401, 429.
   */
  getDataControls(): Promise<AccountDataControls>;
  /**
   * account.v1 `POST /me/export`, body exactly `{}`, same-origin. Resolves with the bytes received; the caller applies the
   * end-record check (contract section 4) before saving. A stream cut while reading rejects like a network failure.
   * Errors: 401, 403 csrf_failed, 413 export_too_large, 429 rate_limited (`retryAfterSeconds`).
   */
  exportAccountData(): Promise<AccountExportFile>;
  /**
   * account.v1 `POST /me/erasure`, body exactly `{"confirm":{"deleteEverything":true}}`. Resolves only for a 200 whose body
   * is `{"state":"deleted"}`; a 200 with any other body rejects as `malformed_response` (status 0: treated as no answer,
   * never as deleted). Errors: 401, 403 reauth_required, 409 invalid_state, 409 concurrency_conflict, 429 rate_limited.
   */
  eraseAccount(opts?: { signal?: AbortSignal }): Promise<void>;
  /** auth.v1: anonymous. Which sign-in controls to show (the server is the only authority on this). */
  getAuthMethods(): Promise<AuthMethods>;
  /**
   * auth.v1: starts Google sign-in. Body exactly {"landing":"home"}; the server builds the URL and sets the binder cookie.
   * Errors: 400 validation_failed, 403 csrf_failed, 429 rate_limited (Retry-After).
   */
  startGoogleSignIn(): Promise<GoogleSignInStart>;
  devLogin(email: string): Promise<void>;
  logout(): Promise<void>;
  listCourses(): Promise<CourseList>;
  createCourse(input: CreateCourseInput): Promise<Course>;
  getCourse(id: string): Promise<Course>;
  /**
   * Deletes the course and everything in it (`DELETE /courses/{id}?purge=true`; the plain form only hides the course and is
   * not offered, PO-20by). The server stops a live lecture first. 204; 404 gone or not yours; 409 lost a race (nothing deleted).
   */
  deleteCourse(id: string): Promise<void>;
  /** Every lecture of a course, all states, following `nextCursor` (server maximum 100 a page). 404 when not yours. */
  listSessions(courseId: string): Promise<LectureSessionDto[]>;
  createSession(input: CreateSessionInput): Promise<LectureSessionDto>;
  getSession(id: string): Promise<LectureSessionDto>;
  /** Pause and stop are never refused by the server. Resume can be 429 `rate_limited`. */
  pauseSession(id: string): Promise<LectureSessionDto>;
  resumeSession(id: string): Promise<LectureSessionDto>;
  stopSession(id: string): Promise<LectureSessionDto>;
  /** C-21 `DELETE /sessions/{id}`: stops a live lecture first, then deletes it. 204; 404 gone; 409 lost a race (nothing deleted). */
  deleteSession(id: string): Promise<void>;
  createAudioTicket(id: string): Promise<AudioTicket>;
  /** Raw page; the caller validates it. */
  getTranscriptPage(id: string, afterSeq: string | null, limit: number): Promise<unknown>;
  /** Latest summary revision (or a specific one). 404 `not_found` means no summary yet. Raw body; the caller parses it. */
  getSummary(id: string, revision?: number): Promise<unknown>;
  /**
   * Quick recap. One Idempotency-Key per press (reused only to retry the same press after a network failure).
   * Errors: 400 validation_failed, 404, 409 invalid_state (not Active/Paused), 429 rate_limited. Raw body.
   */
  postQuickRecap(id: string, windowMinutes: 2 | 5 | 10, idempotencyKey: string): Promise<unknown>;
  /** Poll fallback for catchup.ready. 404 when unknown. Raw body. */
  getCatchUp(id: string, catchUpId: string): Promise<unknown>;
  /**
   * Make notes after Stop (PO-18d, API_CONTRACTS section 17): body exactly `{"noticeVersion": "<id>"}`, Idempotency-Key
   * required (a fresh key per deliberate press; the SAME key only to retry that press after a network failure).
   * 202 + Location for a new attempt, 200 for a press already running or finished (key replay: Idempotency-Replayed).
   * Errors: 400 validation_failed, 401, 403 csrf_failed, 404, 409 invalid_state (not Stopped), 415, 429 rate_limited.
   * Raw body; the caller parses it strictly.
   */
  postNotes(id: string, noticeVersion: string, idempotencyKey: string): Promise<unknown>;
  /** Newest notes attempt. 404 foreign or missing; 409 invalid_state while nothing was pressed yet. Raw body. */
  getNotes(id: string): Promise<unknown>;
}

export interface ApiClientOptions {
  baseUrl: string;
  fetchImpl?: typeof fetch;
}

export function createApiClient({ baseUrl, fetchImpl }: ApiClientOptions): ApiClient {
  const base = baseUrl.replace(/\/$/, "");

  async function request(path: string, init: RequestInit = {}): Promise<Response> {
    const doFetch = fetchImpl ?? fetch;
    let res: Response;
    try {
      res = await doFetch(`${base}${path}`, {
        credentials: "include",
        ...init,
        headers: {
          Accept: "application/json, application/problem+json",
          ...(init.body ? { "Content-Type": "application/json" } : {}),
          ...init.headers,
        },
      });
    } catch {
      throw new ApiError(0, "network_error", "Could not reach the server.");
    }
    if (!res.ok) {
      let problem: ProblemDetails | undefined;
      try {
        problem = (await res.json()) as ProblemDetails;
      } catch {
        problem = undefined;
      }
      throw new ApiError(
        res.status,
        problem?.code ?? "http_error",
        // Never a status code: this text can reach the UI (language guide A26).
        problem?.detail ?? problem?.title ?? "That did not work. Nothing was changed.",
        problem,
        retryAfterSeconds(res),
      );
    }
    return res;
  }

  /** A 2xx whose body is not what the contract says. Status 0, so every caller treats it like no answer. */
  const malformed = () => new ApiError(0, "malformed_response", "That did not work. Nothing was changed.");
  const json = async (res: Response): Promise<unknown> => {
    try {
      return (await res.json()) as unknown;
    } catch {
      throw malformed();
    }
  };

  return {
    async getMe(opts) {
      return (await request("/me", { signal: opts?.signal })).json() as Promise<UserProfile>;
    },
    async getDataControls() {
      const parsed = parseDataControls(await json(await request("/me/data-controls")));
      if (!parsed) throw malformed();
      return parsed;
    },
    async exportAccountData() {
      const res = await request("/me/export", { method: "POST", body: "{}", headers: { Accept: "application/zip, application/problem+json" } });
      let blob: Blob;
      try {
        blob = await res.blob();
      } catch {
        // The stream was cut after the first byte, when the status can no longer change (contract section 4).
        throw new ApiError(0, "network_error", "Could not reach the server.");
      }
      return { blob, fileName: exportFileName(res.headers.get("Content-Disposition")) };
    },
    async eraseAccount(opts) {
      const res = await request("/me/erasure", { method: "POST", body: JSON.stringify({ confirm: { deleteEverything: true } }), signal: opts?.signal });
      const raw = await json(res);
      if (typeof raw !== "object" || raw === null || (raw as { state?: unknown }).state !== "deleted") throw malformed();
    },
    async getAuthMethods() {
      return (await request("/auth/methods")).json() as Promise<AuthMethods>;
    },
    async startGoogleSignIn() {
      const res = await request("/auth/google/signin/start", { method: "POST", body: JSON.stringify({ landing: "home" }) });
      return res.json() as Promise<GoogleSignInStart>;
    },
    async devLogin(email) {
      await request("/dev/login", { method: "POST", body: JSON.stringify({ email }) });
    },
    async logout() {
      await request("/auth/logout", { method: "POST" });
    },
    async listCourses() {
      return (await request("/courses")).json() as Promise<CourseList>;
    },
    async createCourse(input) {
      return (await request("/courses", { method: "POST", body: JSON.stringify(input) })).json() as Promise<Course>;
    },
    async getCourse(id) {
      return (await request(`/courses/${encodeURIComponent(id)}`)).json() as Promise<Course>;
    },
    async deleteCourse(id) {
      await request(`/courses/${encodeURIComponent(id)}?purge=true`, { method: "DELETE" });
    },
    async listSessions(courseId) {
      const out: LectureSessionDto[] = [];
      let cursor: string | null = null;
      // 50 pages of 100 is far beyond one course; the bound only guards against a cursor that never ends.
      for (let i = 0; i < 50; i++) {
        const q = new URLSearchParams({ limit: "100", ...(cursor ? { cursor } : {}) });
        const page = (await (await request(`/courses/${encodeURIComponent(courseId)}/sessions?${q}`)).json()) as SessionList;
        out.push(...page.items);
        cursor = page.nextCursor;
        if (!cursor) break;
      }
      return out;
    },
    async createSession(input) {
      const body = { consent: input.consent, ...(input.title ? { title: input.title } : {}) };
      const res = await request(`/courses/${encodeURIComponent(input.courseId)}/sessions`, {
        method: "POST",
        headers: { "Idempotency-Key": input.idempotencyKey },
        body: JSON.stringify(body),
      });
      return res.json() as Promise<LectureSessionDto>;
    },
    async getSession(id) {
      return (await request(`/sessions/${encodeURIComponent(id)}`)).json() as Promise<LectureSessionDto>;
    },
    async pauseSession(id) {
      return (await request(`/sessions/${encodeURIComponent(id)}/pause`, { method: "POST" })).json() as Promise<LectureSessionDto>;
    },
    async resumeSession(id) {
      return (await request(`/sessions/${encodeURIComponent(id)}/resume`, { method: "POST" })).json() as Promise<LectureSessionDto>;
    },
    async stopSession(id) {
      return (await request(`/sessions/${encodeURIComponent(id)}/stop`, { method: "POST" })).json() as Promise<LectureSessionDto>;
    },
    async deleteSession(id) {
      await request(`/sessions/${encodeURIComponent(id)}`, { method: "DELETE" });
    },
    async createAudioTicket(id) {
      return (await request(`/sessions/${encodeURIComponent(id)}/audio-ticket`, { method: "POST" })).json() as Promise<AudioTicket>;
    },
    async getTranscriptPage(id, afterSeq, limit) {
      const q = new URLSearchParams({ afterSeq: afterSeq ?? "0", limit: String(limit) });
      return (await request(`/sessions/${encodeURIComponent(id)}/transcript?${q}`)).json();
    },
    async getSummary(id, revision) {
      const q = revision === undefined ? "" : `?revision=${revision}`;
      return (await request(`/sessions/${encodeURIComponent(id)}/summary${q}`)).json();
    },
    async postQuickRecap(id, windowMinutes, idempotencyKey) {
      const res = await request(`/sessions/${encodeURIComponent(id)}/quick-recap`, {
        method: "POST",
        headers: { "Idempotency-Key": idempotencyKey },
        body: JSON.stringify({ windowMinutes }),
      });
      return res.json();
    },
    async getCatchUp(id, catchUpId) {
      return (await request(`/sessions/${encodeURIComponent(id)}/catch-ups/${encodeURIComponent(catchUpId)}`)).json();
    },
    async postNotes(id, noticeVersion, idempotencyKey) {
      const res = await request(`/sessions/${encodeURIComponent(id)}/notes`, {
        method: "POST",
        headers: { "Idempotency-Key": idempotencyKey },
        body: JSON.stringify(notesRequestBody(noticeVersion)),
      });
      return res.json();
    },
    async getNotes(id) {
      return (await request(`/sessions/${encodeURIComponent(id)}/notes`)).json();
    },
  };
}

/** `Retry-After` as whole seconds (the API sends seconds, never a date); null when absent or not a plain number. */
function retryAfterSeconds(res: Response): number | null {
  const raw = res.headers.get("Retry-After")?.trim();
  return raw !== undefined && /^\d{1,6}$/.test(raw) ? Number(raw) : null;
}

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const isObject = (v: unknown): v is Record<string, unknown> => typeof v === "object" && v !== null && !Array.isArray(v);

/** account.v1 `account-data-controls`, read strictly: null for anything the contract does not allow. */
export function parseDataControls(raw: unknown): AccountDataControls | null {
  if (!isObject(raw) || !isObject(raw.recentSignIn)) return null;
  const { fresh, secondsLeft, windowSeconds } = raw.recentSignIn;
  if (typeof fresh !== "boolean" || typeof windowSeconds !== "number") return null;
  if (typeof secondsLeft !== "number" || !Number.isInteger(secondsLeft) || secondsLeft < 0 || secondsLeft > 600) return null;
  const live = raw.liveLecture;
  // The id becomes part of a link (`/lectures/{sessionId}`), so only the contract's uuid is accepted.
  if (live !== null && !(isObject(live) && typeof live.sessionId === "string" && UUID.test(live.sessionId))) return null;
  if (typeof raw.googleCopiesPossible !== "boolean") return null;
  return {
    // Not fresh means nothing is left to count down, whatever number came with it.
    recentSignIn: { fresh, secondsLeft: fresh ? secondsLeft : 0, windowSeconds },
    liveLecture: live === null ? null : { sessionId: live.sessionId as string },
    googleCopiesPossible: raw.googleCopiesPossible,
  };
}

/**
 * The download's file name. Only the contract's exact shape is taken from the header (`tether-data-YYYY-MM-DD.zip`, no
 * other variable part); anything else gets the fixed fallback, so no header text can choose a name or a file type.
 */
export function exportFileName(contentDisposition: string | null): string {
  const m = contentDisposition === null ? null : /filename="(tether-data-\d{4}-\d{2}-\d{2}\.zip)"/.exec(contentDisposition);
  return m ? m[1]! : "tether-data.zip";
}
