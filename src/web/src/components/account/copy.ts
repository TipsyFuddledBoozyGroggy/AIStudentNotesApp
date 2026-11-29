// "Download a copy of your data" and "Delete everything" (account.v1, docs/API_CONTRACTS_ACCOUNT.md; ADR-021 section 7).
// EVERY string here is DRAFT wording. Where each comes from, so copy.test.ts can pin it to the text the Product Owner read:
//   - docs/ux/delete-wording-draft.md 5.4 and 6.3 (PO-20by: approved as DRAFT only);
//   - the three lines of PO-20cl (3): "your Demo Docs", "Sign in with Google again to continue", and the "finishing the
//     delete" line, which this flow does not use (erasure is one transaction: there is no 202);
//   - lines the frozen contract or ADR-021 section 7 fix word for word;
//   - strings already on other screens, reused unchanged.
// Anything else is marked "DRAFT, new" or "DRAFT, joined" below and is listed in copy.test.ts for the PO.
// Deliberately absent (as in ../deleteCopy.ts): the vendor lines (PO-20bz: deferred, UNVERIFIED) and any backup or
// retention promise (L-07, L-08). The G1 consent text is not touched.

import { DELETE_PROBLEM_COPY } from "../deleteCopy";

/** Draft 6.3 rule 8: a failure line says whether anything changed. */
const NOTHING_DELETED = "Nothing was deleted.";
const NOTHING_CHANGED = "Nothing was changed.";

export const SETTINGS_COPY = {
  /** Draft 5.4: "Where: Settings". */
  title: "Settings",
  /** The existing label and line of Preferences > Account (AppShell). */
  account: "Account",
  signedInAs: (displayName: string) => `Signed in as ${displayName}.`,
  /** Draft 5.4: the section label. */
  section: "Your data",
  /** The existing waiting line of the signed-in pages. */
  loading: "Getting ready.",
} as const;

export const EXPORT_ALL_COPY = {
  /** Draft 5.4. */
  button: "Download a copy of your data",
  /** ADR-021 section 7. */
  busy: "Preparing your copy...",
  done: "Your copy is downloading.",
  /** Contract section 4, client rule. */
  incomplete: "The download did not finish. Nothing was changed. Try again.",
  /** DRAFT, joined: the contract's fixed detail for `export_too_large` plus "Nothing was changed." */
  tooLarge: `Your data is too large to download in one file. ${NOTHING_CHANGED}`,
  /** The existing syllabus line for a 429 (syllabus/copy.ts ACTION_COPY.rateLimited), unchanged. */
  rate: "One moment. Try again in about a minute. Nothing was changed.",
  /** DRAFT, new: a 429 whose Retry-After is well over a minute (the hourly export limit), where "about a minute" is untrue. */
  rateLater: `Try again later. ${NOTHING_CHANGED}`,
} as const;

export const ERASE_COPY = {
  /** Draft 5.4. */
  button: "Delete everything",
  /** Contract section 3, client rules: replaces the Delete button while a lecture is Active or Paused. It is the link. */
  blocked: "Stop your lecture first.",
  sheet: {
    h1: "Delete everything?",
    body: "This deletes your Tether account and everything in it.",
    list: [
      "every course, lecture, transcript, summary, recap and note",
      "every syllabus, its items and your decisions",
      /** PO-20cl (3). */
      "your Demo Docs",
      "your settings and your sign-in",
      "the records of when you recorded and how much AI was used",
    ],
    cannot: "It can't be undone.",
    staysHeading: "What stays",
    /** Rendered only when `googleCopiesPossible` is true (the constant false until a real Google export ships). */
    staysGoogle: "Anything you exported to Google Docs or Google Calendar. It is in your Google account. Only you can delete it there.",
    staysDevice: "Copies you downloaded to this device.",
    /** Draft: "Want a copy first? Download your data." The second sentence is the control. */
    copyFirstLead: "Want a copy first?",
    copyFirstAction: "Download your data",
    next: "Continue",
    /** PO-20cl (1) and (3). */
    reauth: "Sign in with Google again to continue",
    back: "Keep my account",
  },
  dialog: {
    heading: "Delete everything and sign out?",
    body: "Your account and all its data will be deleted. You will be signed out.",
    confirm: "Delete everything",
    keep: "Keep my account",
    busy: "Deleting...",
    /**
     * DRAFT, new (review AWR-09). Added to the dialog after about five seconds of "Deleting...": after no answer the page
     * waits up to half a minute before it can say what happened. No number and no timer is shown.
     */
    stillWorking: "Still working. Keep this page open.",
  },
  deleted: {
    /** Shown only to the tab that just had a confirmed delete (the one-shot marker, review AWR-10). */
    h1: "Your Tether data was deleted.",
    /** With the marker: the line under the heading. Without it: the page's only sentence, as its heading. */
    body: "You are signed out.",
    // The draft's "stays" line for this page names the Google account; it is conditional on a Google copy existing, and
    // none can (googleCopiesPossible is the constant false), so it is not in the code yet.
  },
  problems: {
    /** Draft 6.3, through the shared registry. */
    network: DELETE_PROBLEM_COPY.network,
    conflict: DELETE_PROBLEM_COPY.conflict,
    rate: DELETE_PROBLEM_COPY.rate,
    /**
     * Draft 6.3, the 401 row's first sentence only (review AWR-06). A 401 means signed out, never deleted; but the page
     * cannot know that nothing was deleted either (another tab, or an unanswered press before a reload), so it does not
     * add "Nothing was deleted." here.
     */
    signedOut: "Please sign in again.",
    generic: DELETE_PROBLEM_COPY.generic,
    nothingDeleted: NOTHING_DELETED,
    /** DRAFT, joined: the contract's "Stop your lecture first." plus "Nothing was deleted." (409 `invalid_state`). */
    live: `Stop your lecture first. ${NOTHING_DELETED}`,
    /** The contract's fixed detail for `reauth_required`: said when Continue finds the sign-in is no longer recent. */
    reauthNeeded: "Sign in again to continue.",
    /** DRAFT, joined: that detail plus "Nothing was deleted." (403 `reauth_required` to the delete itself). */
    reauth: `Sign in again to continue. ${NOTHING_DELETED}`,
    /**
     * DRAFT, new. The delete got no answer and the one check after it got none either (contract section 3): whether the
     * account was deleted is not known, so this line must never say "nothing was deleted". Modelled on the Demo Doc
     * "could not confirm" line (docs/copy.ts retry.unknown). A second press is safe: it either deletes or finds out.
     */
    unconfirmed: "We did not get an answer, so we could not confirm whether your data was deleted. Try again when you like.",
    /**
     * DRAFT, new (review AWR-02). Back from a second sign-in as another account than the one that left: step 1 is now
     * about that other account, so the page says so once, before anything can be pressed.
     */
    otherAccount: `You signed in as a different account. ${NOTHING_DELETED}`,
  },
} as const;
