import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { test } from "node:test";

// A hardened realm freezes globalThis, so the carrier cannot add its property. Capture must still not
// throw. Its own process, because freezing the global would break the test runner here.
test("capture works when globalThis is frozen", () => {
  const index = new URL("../src/index.ts", import.meta.url).href;
  const script = `
    Object.freeze(globalThis);
    const m = await import(${JSON.stringify(index)});
    m.init({ dsn: "http://pub@relay.test/7", fetch: async () => ({ status: 202, headers: { get: () => null } }) });
    m.setUser({ id: "u-1" });
    console.log(JSON.stringify(await m.captureMessage("frozen")));`;
  const output = execFileSync(
    process.execPath,
    ["--experimental-strip-types", "--no-warnings", "--input-type=module", "-e", script],
    { encoding: "utf8" },
  );
  assert.deepEqual(JSON.parse(output), { ok: true, attempts: 1, status: 202 });
});
