"use client";

import { useRouter } from "next/navigation";
import { useEffect, useRef, useState } from "react";
import { useAuth } from "../AuthProvider";
import { takeErased } from "./accountFlow";
import { ERASE_COPY as E, SETTINGS_COPY as S } from "./copy";

/**
 * The public page after "Delete everything" (docs/ux/delete-wording-draft.md 5.4 "After", 6.2): no account to return to,
 * so no sign-in is asked for. Focus goes to the heading; the page itself is the message (no live region).
 *
 * It says only what it knows (review AWR-10):
 * - "Your Tether data was deleted." needs the one-shot marker the settings page writes after a confirmed delete and the
 *   clear. This page removes the marker on its first read, so a reload, a bookmark or a typed address never repeats it.
 * - Without the marker and signed out, the page is the one sentence that is true: "You are signed out."
 * - Without the marker and with the server not answering, nothing is known: the visitor goes to the sign-in page, which
 *   has its own calm "can't reach Tether" state.
 * - Signed in (someone opened the address by hand): home.
 */
export function DeletedPage() {
  const { status } = useAuth();
  const router = useRouter();
  const heading = useRef<HTMLHeadingElement>(null);
  // Read once; the ref keeps the answer across StrictMode's simulated remount, whose second read would find nothing.
  const taken = useRef<boolean | null>(null);
  const [erased, setErased] = useState<boolean | null>(null);
  useEffect(() => {
    if (taken.current === null) taken.current = takeErased();
    setErased(taken.current);
  }, []);

  const signedOut = status === "unauthenticated";
  const show = erased !== null && (signedOut || (erased && status === "error"));
  const elsewhere = status === "authenticated" ? "/" : erased === false && status === "error" ? "/signin" : null;

  useEffect(() => {
    if (elsewhere !== null) router.replace(elsewhere);
  }, [elsewhere, router]);

  useEffect(() => {
    if (show) heading.current?.focus();
  }, [show]);

  if (!show)
    return (
      <p role="status" className="text-muted">
        {S.loading}
      </p>
    );
  return (
    <div className="mx-auto max-w-narrow">
      <h1 ref={heading} tabIndex={-1} className="display text-3xl">
        {erased ? E.deleted.h1 : E.deleted.body}
      </h1>
      {erased ? <p className="mt-2 text-muted">{E.deleted.body}</p> : null}
    </div>
  );
}
