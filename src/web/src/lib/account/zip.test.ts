import { storedZip } from "@/mocks/zip";
import { hasZipEndRecord } from "./zip";

// account.v1 section 4, client rule: complete only if the last 22 bytes of the Blob start with 50 4B 05 06.

const archive = () =>
  storedZip([
    { name: "README.txt", text: "synthetic" },
    { name: "manifest.json", text: JSON.stringify({ complete: true }) },
  ]);
const blob = (bytes: Uint8Array) => new Blob([bytes as BlobPart], { type: "application/zip" });

describe("hasZipEndRecord", () => {
  it("a complete archive ends with the end record", async () => {
    const bytes = archive();
    expect(Array.from(bytes.slice(-22, -18))).toEqual([0x50, 0x4b, 0x05, 0x06]);
    expect(await hasZipEndRecord(blob(bytes))).toBe(true);
  });

  it.each([1, 21, 22, 23, 60])("an archive cut %i bytes short is not complete", async (cut) => {
    const bytes = archive();
    expect(await hasZipEndRecord(blob(bytes.slice(0, bytes.length - cut)))).toBe(false);
  });

  it("an empty or tiny body is not complete", async () => {
    expect(await hasZipEndRecord(blob(new Uint8Array(0)))).toBe(false);
    expect(await hasZipEndRecord(blob(new Uint8Array([0x50, 0x4b, 0x05, 0x06])))).toBe(false);
  });

  it("the signature anywhere but 22 bytes from the end does not count (a trailing byte, or an archive comment)", async () => {
    const bytes = archive();
    const longer = new Uint8Array(bytes.length + 1);
    longer.set(bytes);
    expect(await hasZipEndRecord(blob(longer))).toBe(false);
  });

  it("a body that is not a ZIP (a plain-text answer from a proxy, a JSON problem) is not complete", async () => {
    expect(await hasZipEndRecord(new Blob(["Internal Server Error, with enough text to be longer than twenty-two bytes"]))).toBe(false);
    expect(await hasZipEndRecord(new Blob([JSON.stringify({ status: 500, code: "http_error", title: "x".repeat(40) })]))).toBe(false);
  });

  it("never throws: a Blob that cannot be read is not complete", async () => {
    const broken = { size: 100, slice: () => ({ arrayBuffer: () => Promise.reject(new Error("read failed")) }) } as unknown as Blob;
    expect(await hasZipEndRecord(broken)).toBe(false);
  });
});
