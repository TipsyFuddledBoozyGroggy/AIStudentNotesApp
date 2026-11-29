import { test, expect, type Page } from "@playwright/test";
import AxeBuilder from "@axe-core/playwright";
import { readFileSync } from "node:fs";
import { inflateRawSync } from "node:zlib";
import { settle } from "../e2e-screens/settle";
import { signInViaUI, uid } from "./helpers";
import { stateFor, USERS } from "./users";

// account.v1 (docs/API_CONTRACTS_ACCOUNT.md; ADR-021): "Download a copy of your data" and "Delete everything" against
// the REAL stack (Next dev on :3000 proxying the API on :5080). Synthetic users and synthetic course names only; lectures
// are started over the API with the draft consent attestation and no audio, microphone or AI. Run serially (--workers=1).
// WRITTEN, NOT YET RUN: the account routes were built in parallel with this spec (2026-11-29). CI needs this file named in
// one shard of .github/workflows/ci.yml, with the users accountData and accountErase.

const ORIGIN = { Origin: "http://localhost:3000" };

async function scan(page: Page, label: string) {
  const r = await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21aa", "wcag22aa", "best-practice"]).analyze();
  expect(r.violations.map((v) => `${label}: ${v.id} (${v.impact}): ${v.nodes.map((n) => n.target.join(" ")).join(" | ")}`)).toEqual([]);
}

async function newCourse(page: Page, name: string) {
  const res = await page.request.post("/api/v1/courses", { headers: ORIGIN, data: { name } });
  expect(res.status()).toBe(201);
  return ((await res.json()) as { id: string }).id;
}

async function newLecture(page: Page, courseId: string, title: string) {
  const res = await page.request.post(`/api/v1/courses/${courseId}/sessions`, {
    headers: { ...ORIGIN, "Idempotency-Key": `acc-${uid()}` },
    data: { title, consent: { acknowledged: true, textVersion: "draft-2" } },
  });
  expect(res.status(), await res.text()).toBe(201);
  return ((await res.json()) as { id: string }).id;
}

const me = async (page: Page) => page.request.get("/api/v1/me");
const tetherKeys = (page: Page) =>
  page.evaluate(() => [...Object.keys(window.localStorage), ...Object.keys(window.sessionStorage)].filter((k) => k.startsWith("tether.") || k === "cc.courseDraft.v1"));

async function openSettings(page: Page) {
  await page.goto("/settings");
  await expect(page.getByRole("heading", { level: 1, name: "Settings" })).toBeVisible();
  await settle(page); // L-HYDRATE: before the first action
}

// ---- A ZIP reader small enough to check here: the central directory, and one entry inflated with node:zlib. ----

interface Entry {
  name: string;
  method: number;
  compressedSize: number;
  localOffset: number;
}

function zipEntries(bytes: Buffer): Entry[] {
  const end = bytes.length - 22;
  expect(bytes.readUInt32LE(end), "the ZIP end record is the last 22 bytes").toBe(0x06054b50);
  const count = bytes.readUInt16LE(end + 10);
  let at = bytes.readUInt32LE(end + 16);
  const out: Entry[] = [];
  for (let i = 0; i < count; i++) {
    expect(bytes.readUInt32LE(at)).toBe(0x02014b50);
    const nameLen = bytes.readUInt16LE(at + 28);
    const extraLen = bytes.readUInt16LE(at + 30);
    const commentLen = bytes.readUInt16LE(at + 32);
    out.push({
      name: bytes.subarray(at + 46, at + 46 + nameLen).toString("utf8"),
      method: bytes.readUInt16LE(at + 10),
      compressedSize: bytes.readUInt32LE(at + 20),
      localOffset: bytes.readUInt32LE(at + 42),
    });
    at += 46 + nameLen + extraLen + commentLen;
  }
  return out;
}

function zipText(bytes: Buffer, e: Entry): string {
  expect(bytes.readUInt32LE(e.localOffset)).toBe(0x04034b50);
  const start = e.localOffset + 30 + bytes.readUInt16LE(e.localOffset + 26) + bytes.readUInt16LE(e.localOffset + 28);
  const data = bytes.subarray(start, start + e.compressedSize);
  expect([0, 8], `compression method of ${e.name}`).toContain(e.method);
  return (e.method === 8 ? inflateRawSync(data) : data).toString("utf8");
}

test.describe("Your data (signed in)", () => {
  test.use({ storageState: stateFor("accountData") });

  test("Settings is reached from Preferences > Account; the page passes axe; a copy downloads as a complete ZIP that opens", async ({ page }) => {
    // The export route answers 501 until the export slice of account.v1 lands (contract section 4); remove this line then.
    test.fixme(true, "POST /me/export is not built yet (account.v1 export slice)");
    const name = `Export course ${uid()}`;
    const courseId = await newCourse(page, name);

    await page.goto("/");
    await settle(page);
    await page.getByRole("button", { name: "Preferences" }).click();
    await page.getByRole("region", { name: "Preferences" }).getByRole("link", { name: "Your data" }).click();
    await expect(page).toHaveURL(/\/settings$/);
    const h1 = page.getByRole("heading", { level: 1, name: "Settings" });
    await expect(h1).toBeVisible();
    await settle(page);
    await expect(h1).toBeFocused();
    const section = page.getByRole("region", { name: "Your data" });
    const button = section.getByRole("button", { name: "Download a copy of your data" });
    const erase = section.getByRole("button", { name: "Delete everything" });
    await expect(erase).toBeVisible();
    for (const b of [button, erase]) expect((await b.boundingBox())!.height).toBeGreaterThanOrEqual(44);
    await scan(page, "settings");

    const request = page.waitForRequest((r) => r.url().endsWith("/api/v1/me/export"));
    const [download] = await Promise.all([page.waitForEvent("download"), button.click()]);
    const sent = await request;
    expect([sent.method(), sent.postData()]).toEqual(["POST", "{}"]);
    await expect(section.getByText("Your copy is downloading.")).toBeVisible();
    await expect(button).not.toHaveAttribute("aria-busy", "true"); // L-BUSY
    expect(download.suggestedFilename()).toMatch(/^tether-data-\d{4}-\d{2}-\d{2}\.zip$/);

    const bytes = readFileSync((await download.path())!);
    const entries = zipEntries(bytes);
    const names = entries.map((e) => e.name);
    console.log(`[account e2e] ${download.suggestedFilename()}: ${bytes.length} bytes, ${names.length} entries`);
    for (const wanted of ["README.txt", "index.html", "records.html", "data/account.json", "data/courses.json", "data/records.json", "manifest.json"]) expect(names).toContain(wanted);
    expect(names.at(-1)).toBe("manifest.json"); // written last
    for (const n of names) expect(n).toMatch(/^[A-Za-z0-9._/-]+$/); // generated names only, never a raw title
    const manifest = JSON.parse(zipText(bytes, entries.at(-1)!)) as { format: string; complete: boolean };
    expect([manifest.format, manifest.complete]).toEqual(["tether.export.v1", true]);
    expect(zipText(bytes, entries.find((e) => e.name === "data/courses.json")!)).toContain(name);

    expect((await page.request.delete(`/api/v1/courses/${courseId}?purge=true`, { headers: ORIGIN })).status()).toBe(204);
  });

  test("while a lecture is live, Delete everything is replaced by 'Stop your lecture first.' and no sign-in is started", async ({ page }) => {
    const courseId = await newCourse(page, `Live block ${uid()}`);
    const sid = await newLecture(page, courseId, `Live ${uid()}`); // Active (no audio is sent; it may auto-pause, which is still live)
    const signIns: string[] = [];
    page.on("request", (r) => {
      if (/\/api\/v1\/(auth\/google\/signin\/start|dev\/login|me\/erasure)$/.test(new URL(r.url()).pathname)) signIns.push(r.url());
    });

    await openSettings(page);
    const section = page.getByRole("region", { name: "Your data" });
    const link = section.getByRole("link", { name: "Stop your lecture first." });
    await expect(link).toBeVisible();
    await expect(link).toHaveAttribute("href", `/lectures/${sid}`);
    await expect(section.getByRole("button", { name: "Delete everything" })).toHaveCount(0);
    await expect(section.getByRole("button", { name: "Download a copy of your data" })).toBeVisible();
    await scan(page, "settings-live");

    // The return address by itself opens step 1 at most, and step 1 offers no Continue while the lecture is live.
    await page.goto("/settings?step=confirm");
    await expect(page.getByRole("heading", { level: 1, name: "Delete everything?" })).toBeVisible();
    await settle(page);
    await expect(page).toHaveURL(/\/settings$/);
    await expect(page.getByRole("dialog")).toHaveCount(0);
    await expect(page.getByRole("link", { name: "Stop your lecture first." })).toBeVisible();
    await expect(page.getByRole("button", { name: /Continue|Sign in with Google again/ })).toHaveCount(0);
    expect(signIns).toEqual([]);

    expect((await page.request.post(`/api/v1/sessions/${sid}/stop`, { headers: ORIGIN })).status()).toBeLessThan(300);
    await openSettings(page);
    await expect(section.getByRole("button", { name: "Delete everything" })).toBeVisible();
    expect((await page.request.delete(`/api/v1/courses/${courseId}?purge=true`, { headers: ORIGIN })).status()).toBe(204);
  });
});

test.describe("Delete everything", () => {
  test.use({ storageState: stateFor("accountErase") });

  test("two steps and a sign-out: Keep keeps; Delete everything deletes, clears this device and lands on the deleted page; signing in again is a new, empty account", async ({ page, request }) => {
    const methods = (await (await request.get("/api/v1/auth/methods")).json()) as { google: boolean; devLogin: boolean };
    test.skip(methods.google || !methods.devLogin, "needs the local stack: dev login on and Google sign-in off (a second sign-in cannot go through Google here)");

    const before = (await (await me(page)).json()) as { id: string };
    const name = `Erase course ${uid()}`;
    await newCourse(page, name);
    let erasures = 0;
    page.on("request", (r) => {
      if (r.method() === "POST" && new URL(r.url()).pathname === "/api/v1/me/erasure") erasures++;
    });

    // A page with the account's data in it first, so Back has somewhere to go after the delete.
    await page.goto("/courses");
    await expect(page.getByText(name)).toBeVisible();
    await openSettings(page);
    await page.evaluate(() => window.localStorage.setItem("tether.dashboard.howItWorks.v1", "closed")); // something of this app on this device
    const opener = page.getByRole("region", { name: "Your data" }).getByRole("button", { name: "Delete everything" });
    await expect(opener).toBeVisible();
    await opener.click();

    // Step 1: the sheet. The safe choice is focused; nothing was sent.
    const h1 = page.getByRole("heading", { level: 1, name: "Delete everything?" });
    await expect(h1).toBeVisible();
    await settle(page);
    const keep = page.getByRole("button", { name: "Keep my account" });
    await expect(keep).toBeFocused();
    await expect(page.getByRole("listitem")).toContainText(["every course, lecture, transcript, summary, recap and note", "your Demo Docs"]);
    await expect(page.getByText("It can't be undone.")).toBeVisible();
    await expect(page.getByRole("heading", { level: 2, name: "What stays" })).toBeVisible();
    await scan(page, "erase-step-1");
    await keep.click();
    await expect(page.getByRole("heading", { level: 1, name: "Settings" })).toBeVisible();
    await expect(opener).toBeFocused();
    expect(erasures).toBe(0);

    // Step 1 again. A session older than 10 minutes offers the sign-in instead of Continue; on the local stack that
    // button signs this account in again (dev login) and opens step 2. Either way the server decided, not the page.
    await opener.click();
    await expect(h1).toBeVisible();
    await settle(page);
    const next = page.getByRole("button", { name: /^(Continue|Sign in with Google again to continue)$/ });
    await expect(next).toBeVisible();
    console.log(`[account e2e] step 1 offers: ${await next.textContent()}`);
    await next.click();
    const dialog = page.getByRole("dialog", { name: "Delete everything and sign out?" });
    await expect(dialog).toBeVisible();
    await expect(dialog.getByRole("button", { name: "Keep my account" })).toBeFocused();
    await expect(dialog).toContainText("Your account and all its data will be deleted. You will be signed out.");
    for (const b of await dialog.getByRole("button").all()) expect((await b.boundingBox())!.height).toBeGreaterThanOrEqual(44);
    await scan(page, "erase-step-2");

    // Escape keeps the account.
    await page.keyboard.press("Escape");
    await expect(dialog).toBeHidden();
    expect(erasures).toBe(0);
    expect((await me(page)).status()).toBe(200);

    // Now for real: the sign-in is recent, so the button reads Continue.
    const again = page.getByRole("button", { name: "Continue" });
    await expect(again).toBeVisible();
    await expect(again).not.toHaveAttribute("aria-busy", "true");
    await again.click();
    await expect(dialog).toBeVisible();
    const confirm = dialog.getByRole("button", { name: "Delete everything" });
    await expect(confirm).not.toHaveAttribute("aria-busy", "true");
    await confirm.click();

    await expect(page).toHaveURL(/\/deleted$/);
    const done = page.getByRole("heading", { level: 1, name: "Your Tether data was deleted." });
    await expect(done).toBeVisible();
    await settle(page);
    await expect(done).toBeFocused();
    await expect(page.getByText("You are signed out.")).toBeVisible();
    await expect(page.getByRole("button", { name: "Sign out" })).toHaveCount(0);
    expect(erasures).toBe(1);
    expect(await tetherKeys(page)).toEqual([]);
    expect((await me(page)).status()).toBe(401);
    await scan(page, "deleted");

    // Back does not bring the account back: the dashboard it returns to asks who is signed in and goes to sign-in.
    await page.goBack();
    await expect(page).toHaveURL(new RegExp("/signin$"));
    await expect(page.getByRole("button", { name: "Sign out" })).toHaveCount(0);
    await expect(page.getByText(name)).toHaveCount(0);

    // Signing in again with the same account: a new id and nothing in it (PO-20cl 2).
    await signInViaUI(page, USERS.accountErase);
    const after = (await (await me(page)).json()) as { id: string };
    expect(after.id).not.toBe(before.id);
    const courses = (await (await page.request.get("/api/v1/courses?includeArchived=true")).json()) as { items: unknown[] };
    expect(courses.items).toEqual([]);
    await expect(page.getByText(name)).toHaveCount(0);
  });
});

test.describe("signed out", () => {
  test.use({ storageState: { cookies: [], origins: [] } });

  test("the deleted page is public, asks for no sign-in, and claims no delete to someone who only opened the address; Settings needs a sign-in", async ({ page }) => {
    await page.goto("/deleted");
    await expect(page.getByRole("heading", { level: 1, name: "You are signed out." })).toBeVisible();
    await expect(page.getByText("Your Tether data was deleted.")).toHaveCount(0); // only with the one-shot marker of a confirmed delete
    await settle(page);
    await expect(page).toHaveURL(/\/deleted$/);
    await scan(page, "deleted-anonymous");

    await page.goto("/settings");
    await expect(page).toHaveURL(/\/signin$/);
    await expect(page.getByRole("button", { name: "Delete everything" })).toHaveCount(0);

    for (const path of ["/api/v1/me/data-controls", "/api/v1/me/export"]) expect([path, (await page.request.get(path)).status()]).toEqual([path, 401]);
    expect((await page.request.post("/api/v1/me/erasure", { headers: ORIGIN, data: { confirm: { deleteEverything: true } } })).status()).toBe(401);
  });
});
