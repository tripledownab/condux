import assert from "node:assert/strict";
import { AsyncLocalStorage } from "node:async_hooks";
import { cpSync, mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { after, test } from "node:test";
import { pathToFileURL } from "node:url";
import { recordingFetch } from "./helpers.ts";
import * as first from "../src/index.ts";

// A bundler can include the SDK twice (Turbopack puts one copy in Next's instrumentation hook and another
// in each route). Loading the same source from a second directory gives Node a separate instance of every
// module, which is the same situation: if any state lived in a module variable, this copy would not see
// the first's.
const copyDir = mkdtempSync(join(tmpdir(), "condux-core-copy-"));
cpSync(new URL("../src", import.meta.url), copyDir, { recursive: true });
const second: typeof first = await import(pathToFileURL(join(copyDir, "index.ts")).href);
after(() => rmSync(copyDir, { recursive: true, force: true }));

test("a second copy of the SDK is a separate module instance", async () => {
  const firstClient = await import("../src/client.ts");
  const secondClient = await import(pathToFileURL(join(copyDir, "client.ts")).href);
  assert.notEqual(secondClient.init, firstClient.init);
});

test("init, the request store and the scope set in one copy are used by the other", async () => {
  const { fetch, all } = recordingFetch();
  // Each piece is written by one copy and read by the other, so a piece kept per copy goes missing.
  second.init({ dsn: "http://pub123@relay.test/7", fetch });
  second.setRequestScopeStore(new AsyncLocalStorage<first.ScopeState>());
  second.setTag("deployment", "blue");
  second.setModules({ react: "19.0.0" });

  await first.withRequestScope(async () => {
    second.setUser({ id: "u-1" });
    await first.captureMessage("from the first copy");
  });
  // Outside the request the user is gone, which holds only if both copies used the one store.
  await first.captureMessage("after the request");

  const [event, later] = all();
  assert.deepEqual(event.user, { id: "u-1" });
  assert.equal(event.tags.deployment, "blue");
  assert.deepEqual(event.modules, { react: "19.0.0" });
  assert.equal(later.user, undefined);
});
