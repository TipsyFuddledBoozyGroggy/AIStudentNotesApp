import { ApiError, type ApiClient } from "@/lib/api";
import { rememberReturnPath, stampReturnPath, takeReturnPath } from "./AuthProvider";

/** The only address a sign-in may leave for (auth.v1 section 3: host and path are fixed). */
export const GOOGLE_AUTHORIZE = "https://accounts.google.com/o/oauth2/v2/auth?";

/** Why a start did not leave for Google. The caller picks the words (SignInView's `signInStartProblemText`). */
export type SignInStartProblem = "rate_limited" | "network" | "unavailable";

export interface SignInStartOptions {
  api: Pick<ApiClient, "startGoogleSignIn">;
  navigate(url: string): void;
  /**
   * Where to come back to after `signed_in` (auth.v1 section 4: the path stays in this tab's sessionStorage and is checked
   * on return). Omitted on the sign-in page itself, which keeps the path a protected page remembered.
   */
  returnPath?: string;
}

/**
 * Starts the ordinary Google sign-in (auth.v1, purpose `signin`): dates the return path, asks the server for the
 * authorization URL, refuses any address but Google's, then navigates. One implementation for the sign-in page and for
 * "Sign in with Google again to continue" (account.v1 section 3), so the address check cannot differ between them.
 * Resolves null when the browser is leaving, else the reason it is not. Never throws.
 */
export async function startGoogleSignIn({ api, navigate, returnPath }: SignInStartOptions): Promise<SignInStartProblem | null> {
  try {
    if (returnPath !== undefined) rememberReturnPath(returnPath);
    stampReturnPath();
    const { authorizationUrl } = await api.startGoogleSignIn();
    if (!authorizationUrl.startsWith(GOOGLE_AUTHORIZE)) throw new Error("unexpected sign-in address");
    navigate(authorizationUrl);
    return null;
  } catch (err) {
    // A path stored for this start only must not steer a later, unrelated sign-in.
    if (returnPath !== undefined) takeReturnPath();
    if (err instanceof ApiError && err.status === 429) return "rate_limited";
    if (err instanceof ApiError && err.isNetwork) return "network";
    return "unavailable";
  }
}
