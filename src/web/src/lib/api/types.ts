// Mirrors docs/architecture/backend-foundation.md section 6 (Milestone 1).
// ASSUMPTIONS (not yet in the written contract; confirm with backend-engineer):
//  - GET /courses returns an envelope { items, nextCursor }.
//  - Course includes id, createdAt, updatedAt and optional lastSessionAt.
//  - GET /me returns { id, email, displayName }.

export interface UserProfile {
  id: string;
  email: string;
  displayName: string;
}

/** auth.v1 GET /auth/methods: which sign-in controls the server offers. devLogin is true only in local Development. */
export interface AuthMethods {
  google: boolean;
  devLogin: boolean;
}

/** auth.v1 POST /auth/google/signin/start (200). The browser navigates to authorizationUrl; the server set the binder cookie. */
export interface GoogleSignInStart {
  purpose: "signin";
  authorizationUrl: string;
  expiresAt: string;
}

/**
 * account.v1 GET /me/data-controls (docs/API_CONTRACTS_ACCOUNT.md section 2). The client counts down from `secondsLeft`;
 * it never turns it into a clock time to compare with the server's.
 */
export interface AccountDataControls {
  recentSignIn: { fresh: boolean; secondsLeft: number; windowSeconds: number };
  /** The caller's lecture in state Active or Paused, if any. Its page is `/lectures/{sessionId}`. */
  liveLecture: { sessionId: string } | null;
  /** The constant false until a real Google export ships; it drives the conditional "What stays" line. */
  googleCopiesPossible: boolean;
}

/** account.v1 POST /me/export (200): the archive as this browser received it. The caller checks that it is complete. */
export interface AccountExportFile {
  blob: Blob;
  /** The server's `tether-data-YYYY-MM-DD.zip` when the header has exactly that shape, else `tether-data.zip`. */
  fileName: string;
}

export interface Course {
  id: string;
  name: string;
  code?: string;
  term?: string;
  instructor?: string;
  color?: string;
  createdAt: string;
  updatedAt: string;
  /** ISO timestamp of the most recent lecture session, if any. */
  lastSessionAt?: string;
}

export interface CreateCourseInput {
  name: string;
  code?: string;
  term?: string;
  instructor?: string;
  color?: string;
}

export interface CourseList {
  items: Course[];
  nextCursor: string | null;
}

/** RFC 9457 ProblemDetails with the contract extensions. */
export interface ProblemDetails {
  type?: string;
  title?: string;
  status: number;
  detail?: string;
  code?: string;
  traceId?: string;
  errors?: Record<string, string[]>;
}

/** Mirrors src/shared/contracts/lecture.v1/session.schema.json. `lastSeq` is a decimal string. */
export interface LectureSessionDto {
  id: string;
  courseId: string;
  title: string | null;
  state: "Active" | "Paused" | "Stopped" | "Failed";
  startedAt: string;
  stoppedAt?: string | null;
  lastSeq: string;
  consent: { textVersion: string; acknowledgedAt: string };
  etag: string;
  /** True while the replay/mock speech source is active (API_CONTRACTS section 12.2). */
  demoSource?: boolean;
}

/** `GET /courses/{id}/sessions` (SessionListResponse). */
export interface SessionList {
  items: LectureSessionDto[];
  nextCursor: string | null;
}

export interface CreateSessionInput {
  courseId: string;
  title?: string;
  consent: { acknowledged: true; textVersion: string };
  /** Sent as Idempotency-Key so a retried start never creates a second session. */
  idempotencyKey: string;
}

export interface AudioTicket {
  ticket: string;
  expiresAt: string;
}
