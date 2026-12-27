import assert from "node:assert/strict";
import { AsyncLocalStorage } from "node:async_hooks";
import { afterEach, beforeEach, test } from "node:test";
import { recordingFetch } from "./helpers.ts";
import {
  addBreadcrumb,
  captureMessage,
  clearScope,
  init,
  installRequestScopeStore,
  joinRequestScope,
  type ScopeState,
  setContext,
  setRequestScopeStore,
  setTag,
  setUser,
  withRequestScope,
} from "../src/index.ts";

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

// The defect this layer exists for: every request sets its user, then awaits, then reports. With one
// shared copy all six reported the last writer, measured against the published SDK.
async function sixConcurrentRequests() {
  const { fetch, all } = recordingFetch();
  init({ dsn: DSN, fetch });
  const users = ["u-1", "u-2", "u-3", "u-4", "u-5", "u-6"];
  await Promise.all(
    users.map((id, index) =>
      withRequestScope(async () => {
        setUser({ id });
        setTag("request_user", id);
        await tick(30 - index * 5); // finish in the reverse of the order they started
        await captureMessage(`failure for ${id}`);
      }),
    ),
  );
  return all().map((event) => ({ expected: event.message.replace("failure for ", ""), event }));
}

test("concurrent request scopes each report their own user and tags", async () => {
  const events = await sixConcurrentRequests();
  assert.equal(events.length, 6);
  for (const { expected, event } of events) {
    assert.equal(event.user.id, expected);
    assert.equal(event.tags.request_user, expected);
  }
});

test("a request scope layers over the process state rather than replacing it", async () => {
  const { fetch, all } = recordingFetch();
  init({ dsn: DSN, fetch });
  setUser({ id: "deployment-default" });
  setTag("region", "eu");
  setTag("plan", "free");
  addBreadcrumb({ message: "booted" });

  await withRequestScope(async () => {
    setUser({ id: "u-7" });
    setTag("plan", "business");
    addBreadcrumb({ message: "opened checkout" });
    await captureMessage("inside");
  });
  await captureMessage("outside");

  const [inside, outside] = all();
  assert.deepEqual(inside.user, { id: "u-7" });
  assert.deepEqual(inside.tags, { region: "eu", plan: "business" });
  assert.deepEqual(
    inside.breadcrumbs.values.map((crumb: { message: string }) => crumb.message),
    ["booted", "opened checkout"],
  );
  // Nothing the request set outlives it.
  assert.deepEqual(outside.user, { id: "deployment-default" });
  assert.deepEqual(outside.tags, { region: "eu", plan: "free" });
  assert.equal(outside.breadcrumbs.values.length, 1);
});

test("clearScope inside a request clears only that request", async () => {
  const { fetch, all } = recordingFetch();
  init({ dsn: DSN, fetch });
  setTag("region", "eu");

  await withRequestScope(async () => {
    setTag("plan", "business");
    setUser({ id: "u-1" });
    clearScope();
    await captureMessage("after clear");
  });

  assert.deepEqual(all()[0].tags, { region: "eu" });
  assert.equal(all()[0].user, undefined);
});

test("without a store a request scope still runs and writes reach the process state", async () => {
  setRequestScopeStore(undefined);
  const { fetch, all } = recordingFetch();
  init({ dsn: DSN, fetch });

  const result = await withRequestScope(async () => {
    setUser({ id: "page-user" });
    return "ran";
  });
  await captureMessage("later");

  // A browser has one user per page, so the process state is the right place for it.
  assert.equal(result, "ran");
  assert.deepEqual(all()[0].user, { id: "page-user" });
});

// A bundler can load a second copy of a runtime package while a request is open. Its install must not
// swap the store: the open request's later writes would miss its scope and reach every request.
test("installing a store keeps one already installed, so an open request keeps its scope", async () => {
  const { fetch, all } = recordingFetch();
  init({ dsn: DSN, fetch });

  await withRequestScope(async () => {
    installRequestScopeStore(() => new AsyncLocalStorage<ScopeState>());
    setUser({ id: "u-1" });
    await captureMessage("inside");
  });
  await captureMessage("outside");

  const [inside, outside] = all();
  assert.deepEqual(inside.user, { id: "u-1" });
  assert.equal(outside.user, undefined);
});

// An adapter can run twice in one request (an Express router with its own middleware). Joining keeps the
// outer request's writes; a fresh nested scope would start empty and hide them.
test("joinRequestScope runs in the active scope and opens one when there is none", async () => {
  const { fetch, all } = recordingFetch();
  init({ dsn: DSN, fetch });

  await withRequestScope(async () => {
    setUser({ id: "outer" });
    await joinRequestScope(async () => {
      setTag("inner", "yes");
      await captureMessage("nested");
    });
  });
  await joinRequestScope(async () => {
    setUser({ id: "alone" });
    await captureMessage("own scope");
  });
  await captureMessage("outside");

  const [nested, own, outside] = all();
  assert.deepEqual(nested.user, { id: "outer" });
  assert.equal(nested.tags.inner, "yes");
  assert.deepEqual(own.user, { id: "alone" });
  assert.equal(outside.user, undefined);
  assert.equal(outside.tags, undefined);
});

// Plain JavaScript can pass undefined where the types say null. It must clear like null, not be kept as a
// value that empties the tags field and hides the process tag without saying so.
test("undefined clears a tag or context like null", async () => {
  const { fetch, all } = recordingFetch();
  init({ dsn: DSN, fetch });
  setTag("plan", "free");

  await withRequestScope(async () => {
    setTag("plan", undefined as unknown as null);
    setContext("app", undefined as unknown as null);
    await captureMessage("inside");
  });

  // Kept as a value, undefined vanishes from the JSON but leaves an empty tags and contexts field behind.
  assert.equal(all()[0].tags, undefined);
  assert.equal(all()[0].contexts, undefined);
});
