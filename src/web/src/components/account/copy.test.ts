import { readFileSync } from "node:fs";
import path from "node:path";
import { collectStrings, FORBIDDEN, FORBIDDEN_SYLLABUS, sentencesOver } from "@/lib/copyLint";
import { DELETE_PROBLEM_COPY } from "../deleteCopy";
import { ACTION_COPY } from "../syllabus/copy";
import * as copy from "./copy";

// Every string of "Download a copy of your data" and "Delete everything" is DRAFT wording (PO-20by, PO-20cl). Each one
// is pinned to the document the Product Owner read, so the registry cannot drift; the few that are in no document are
// listed in one place, so a new one is noticed and goes to the PO.
const doc = (rel: string) => readFileSync(path.resolve(process.cwd(), "../../docs", rel), "utf8");
const draft = doc("ux/delete-wording-draft.md");
const contract = doc("API_CONTRACTS_ACCOUNT.md");
const adr = doc("architecture/account-export-delete.md");
const decisions = doc("DECISIONS.md");

const { SETTINGS_COPY: S, EXPORT_ALL_COPY: X, ERASE_COPY: E } = copy;
const all = collectStrings(copy);

it("has strings to lint", () => {
  expect(all.length).toBeGreaterThan(35);
});

it.each([...FORBIDDEN, ...FORBIDDEN_SYLLABUS])("no %s in the account copy", (_name, re) => {
  expect(all.filter((s) => re.test(s))).toEqual([]);
});

it("sentences stay under 20 words (language guide principle 7)", () => {
  expect(sentencesOver(all, 20)).toEqual([]);
});

it("no promise the code cannot keep: no backup, retention period, vendor claim or 'permanently' (draft section 4, L-07, L-08, PO-20bz)", () => {
  expect(all.filter((s) => /permanent|forever|gone for good|backup|within \d|\bdays\b|outside service|vendor|nothing is lost/i.test(s))).toEqual([]);
});

it("Google is named only by the sign-in button and the conditional 'What stays' line", () => {
  expect(all.filter((s) => /google/i.test(s))).toEqual([E.sheet.staysGoogle, E.sheet.reauth]);
});

it("the line for the 202 answer is not in this flow: erasure is one transaction (LD-2026-11-29)", () => {
  expect(all.filter((s) => /finishing the delete|account is closed/i.test(s))).toEqual([]);
});

const fromDraft: [string, string][] = [
  ["section", S.section],
  ["export button", X.button],
  ["erase button", E.button],
  ["sheet h1", E.sheet.h1],
  ["sheet body", E.sheet.body],
  ["sheet list 1", E.sheet.list[0]],
  ["sheet list 2", E.sheet.list[1]],
  ["sheet list 4", E.sheet.list[3]],
  ["sheet list 5", E.sheet.list[4]],
  ["sheet cannot", E.sheet.cannot],
  ["sheet stays heading", E.sheet.staysHeading],
  ["sheet stays google", E.sheet.staysGoogle],
  ["sheet stays device", E.sheet.staysDevice],
  ["sheet copy first", `${E.sheet.copyFirstLead} ${E.sheet.copyFirstAction}.`],
  ["sheet next", E.sheet.next],
  ["sheet back", E.sheet.back],
  ["dialog heading", E.dialog.heading],
  ["dialog body", E.dialog.body],
  ["dialog confirm", E.dialog.confirm],
  ["dialog keep", E.dialog.keep],
  ["dialog busy", E.dialog.busy],
  ["deleted h1", E.deleted.h1],
  ["deleted body", E.deleted.body],
  ["problem network", E.problems.network],
  ["problem conflict", E.problems.conflict],
  ["problem rate", E.problems.rate],
  ["problem signed out (the 401 row, first sentence only)", E.problems.signedOut],
];

it.each(fromDraft)("%s is in the PO-approved draft word for word", (_key, text) => {
  expect(draft).toContain(`"${text}"`);
});

it("the settings page is named as the draft names it", () => {
  expect(draft).toContain(`Where: ${S.title},`);
});

it("the two PO-20cl lines used here are in the decision word for word; the Demo Docs line sits in the list", () => {
  expect(decisions).toContain(`"${E.sheet.list[2]}"`);
  expect(decisions).toContain(`"${E.sheet.reauth}"`);
  expect(E.sheet.list).toHaveLength(5);
});

it.each([
  ["blocked", E.blocked, contract],
  ["export incomplete", X.incomplete, contract],
  ["reauth detail", E.problems.reauthNeeded, contract],
  ["export busy", X.busy, adr],
  ["export done", X.done, adr],
])("%s is fixed by the contract or ADR-021 word for word", (_key, text, source) => {
  expect(source).toContain(`"${text}"`);
});

it("strings reused from other screens are the same strings", () => {
  expect(X.rate).toBe(ACTION_COPY.rateLimited);
  expect(E.problems.signedOut).toBe(DELETE_PROBLEM_COPY.session.replace(" Nothing was deleted.", ""));
  expect(E.problems.generic).toBe(DELETE_PROBLEM_COPY.generic);
  expect(S.signedInAs("Sam")).toBe("Signed in as Sam.");
});

it("the lines that are in no document are exactly these (DRAFT: each needs the Product Owner)", () => {
  const joined = [X.tooLarge, E.problems.live, E.problems.reauth];
  const added = [X.rateLater, E.problems.unconfirmed, E.problems.otherAccount, E.dialog.stillWorking];
  expect(joined).toEqual([
    "Your data is too large to download in one file. Nothing was changed.",
    "Stop your lecture first. Nothing was deleted.",
    "Sign in again to continue. Nothing was deleted.",
  ]);
  expect(added).toEqual([
    "Try again later. Nothing was changed.",
    "We did not get an answer, so we could not confirm whether your data was deleted. Try again when you like.",
    "You signed in as a different account. Nothing was deleted.",
    "Still working. Keep this page open.",
  ]);
  // Each joined line is a sentence the contract fixes plus the "nothing changed" sentence, and nothing else.
  expect(contract).toContain('"Your data is too large to download in one file."');
  expect(E.problems.live).toBe(`${E.blocked} ${E.problems.nothingDeleted}`);
  expect(E.problems.reauth).toBe(`${E.problems.reauthNeeded} ${E.problems.nothingDeleted}`);
  for (const s of [...joined, ...added]) expect(draft).not.toContain(`"${s}"`);
});

it("every failure line says whether anything changed, except the one that cannot know", () => {
  for (const [k, v] of Object.entries(X)) if (!["button", "busy", "done"].includes(k)) expect([k, /Nothing was changed\./.test(v)]).toEqual([k, true]);
  for (const [k, v] of Object.entries(E.problems)) {
    // reauthNeeded is said before anything was sent. signedOut (a 401) cannot know: the account may already be gone
    // (another tab, or an unanswered press before a reload), so it claims neither "deleted" nor "nothing was deleted".
    if (k === "unconfirmed" || k === "reauthNeeded" || k === "signedOut") continue;
    expect([k, /Nothing was deleted\./.test(v)]).toEqual([k, true]);
  }
  expect(E.problems.unconfirmed).not.toMatch(/nothing was deleted/i);
  expect(E.problems.unconfirmed).toMatch(/could not confirm/);
  expect(E.problems.signedOut).toBe("Please sign in again.");
  expect(E.dialog.stillWorking).not.toMatch(/[0-9]/); // no number, no timer
});
