// account.v1 section 4, client rule: "the download is complete only if the fetch resolved and the last 22 bytes of the
// Blob start with 50 4B 05 06". The server never writes the ZIP end record on a failure and writes no archive comment,
// so a complete archive ends with exactly that 22-byte record. A stream cut on the way (the web proxy can end a cut
// upstream as a normal response) leaves a Blob without it.

const END_RECORD_BYTES = 22;
const END_RECORD_SIGNATURE = [0x50, 0x4b, 0x05, 0x06] as const;

/** True when the Blob ends with a ZIP end-of-central-directory record that has no comment. Never throws. */
export async function hasZipEndRecord(blob: Blob): Promise<boolean> {
  try {
    if (blob.size < END_RECORD_BYTES) return false;
    const tail = new Uint8Array(await readBytes(blob.slice(blob.size - END_RECORD_BYTES)));
    return tail.length === END_RECORD_BYTES && END_RECORD_SIGNATURE.every((b, i) => tail[i] === b);
  } catch {
    return false;
  }
}

function readBytes(blob: Blob): Promise<ArrayBuffer> {
  if (typeof blob.arrayBuffer === "function") return blob.arrayBuffer();
  // Older engines (and jsdom's Blob): the same read through FileReader.
  return new Promise((resolve, reject) => {
    const r = new FileReader();
    r.onload = () => resolve(r.result as ArrayBuffer);
    r.onerror = () => reject(r.error ?? new Error("read failed"));
    r.readAsArrayBuffer(blob);
  });
}
