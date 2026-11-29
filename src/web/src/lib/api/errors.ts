import type { ProblemDetails } from "./types";

export class ApiError extends Error {
  readonly status: number;
  readonly code: string;
  readonly fieldErrors: Record<string, string[]>;
  readonly traceId?: string;
  /** `Retry-After` in whole seconds when the answer carried a usable one (429 `rate_limited`), else null. */
  readonly retryAfterSeconds: number | null;

  constructor(status: number, code: string, message: string, problem?: ProblemDetails, retryAfterSeconds: number | null = null) {
    super(message);
    this.name = "ApiError";
    this.status = status;
    this.code = code;
    this.fieldErrors = problem?.errors ?? {};
    this.traceId = problem?.traceId;
    this.retryAfterSeconds = retryAfterSeconds;
  }

  get isUnauthenticated(): boolean {
    return this.status === 401;
  }
  get isNotFound(): boolean {
    return this.status === 404;
  }
  /** Fetch itself failed (offline, DNS, server down). */
  get isNetwork(): boolean {
    return this.status === 0;
  }
}
