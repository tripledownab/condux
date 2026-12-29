import assert from "node:assert/strict";
import { AsyncLocalStorage } from "node:async_hooks";
import { readFileSync } from "node:fs";
import { afterEach, beforeEach, test } from "node:test";
import { recordingFetch } from "./helpers.ts";
import {
  captureMessage,
  clearScope,
  endRequestScope,
  getRequestScope,
  init,
  type ScopeState,
  setRequestScopeStore,
  setTag,
  setUser,
  withRequestScope,
} from "../src/index.ts";

// Work that outlives the request it was started in. A timer or promise chain started inside
// AsyncLocalStorage.run keeps the store after run returns, so it keeps the request's user; once the scope is
// ended, its events say how long ago.

const DSN = "http://pub123@relay.test/7";
const tick = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms));

beforeEach(() => {
  setRequestScopeStore(new AsyncLocalStorage<ScopeState>());
  clearScope();
});

afterEach(() => {
  clearScope();
  setRequestScopeStore(undefined);
});

test("a timer a request started keeps its user and says how long ago the request ended", async () => {
  const { fetch, all } = recordingFetch();
  init({ dsn: DSN, fetch, sendModules: false });

  let release!: () => void;
  const ended = new Promise<void>((resolve) => {
    release = resolve;
  });
  let leftover!: Promise<void>;
  await withRequestScope(async () => {
    setUser({ id: "alice" });
    await captureMessage("during");
    leftover = new Promise<void>((done) =>
      setTimeout(async () => {
        await ended;
        await captureMessage("after");
        done();
      }, 0),
    );
    endRequestScope(getRequestScope());
  });
  await tick(30);
  release();
  await leftover;
  await captureMessage("outside");

  const [during, after, outside] = all();
  assert.equal(during.contexts, undefined);
  assert.equal(after.user.id, "alice");
  assert.ok(after.contexts.condux_scope.ended_ms_ago >= 20);
  assert.match(after.contexts.condux_scope.scope_id, /^[0-9a-f]{16}$/);
  assert.equal(outside.contexts, undefined);
});

test("only the first endRequestScope counts; clearScope keeps the scope's id and end", async () => {
  const { fetch, all } = recordingFetch();
  init({ dsn: DSN, fetch, sendModules: false });

  await withRequestScope(async () => {
    const scope = getRequestScope();
    endRequestScope(scope);
    await tick(30);
    endRequestScope(scope);
    const id = scope?.scopeId;
    clearScope();
    setTag("after", "clear");
    await captureMessage("cleared");
    assert.equal(all()[0].contexts.condux_scope.scope_id, id);
  });

  assert.ok(all()[0].contexts.condux_scope.ended_ms_ago >= 20);
});

test("each request scope has its own id", async () => {
  const ids = await Promise.all([0, 1].map(() => withRequestScope(async () => getRequestScope()?.scopeId)));

  assert.notEqual(ids[0], ids[1]);
});

test("endRequestScope ignores an undefined scope, as getRequestScope returns outside one", () => {
  endRequestScope(getRequestScope());
  assert.equal(getRequestScope(), undefined);
});

// The context's name and keys are the fleet's, in sdks/conformance/scope-context.tsv.
test("the scope context matches the fleet fixture", async () => {
  const rows = readFileSync(new URL("../../conformance/scope-context.tsv", import.meta.url), "utf8")
    .split("\n")
    .filter((line) => line !== "" && !line.startsWith("#"))
    .map((line) => line.split("\t"));
  assert.ok(rows.length >= 3, `scope-context.tsv looks truncated: ${rows.length} rows`);
  const name = rows.find((row) => row[0] === "context")?.[1] as string;
  const keys = rows.filter((row) => row[0] === "key").map((row) => row[1]).sort();

  const { fetch, all } = recordingFetch();
  init({ dsn: DSN, fetch, sendModules: false });
  await withRequestScope(async () => {
    endRequestScope(getRequestScope());
    await captureMessage("after");
  });
  const context = all()[0].contexts[name];

  assert.deepEqual(Object.keys(context).sort(), keys);
  assert.ok(Number.isInteger(context.ended_ms_ago) && context.ended_ms_ago >= 0);
  assert.match(context.scope_id, /^[0-9a-f]{16}$/);
});
