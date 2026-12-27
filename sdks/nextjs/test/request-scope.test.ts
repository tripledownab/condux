import assert from "node:assert/strict";
import { AsyncLocalStorage } from "node:async_hooks";
import { test } from "node:test";
import {
  type FetchLike,
  captureRequestError,
  register,
  setUser,
  withConduxScope,
} from "../src/index.ts";

// Next provides AsyncLocalStorage as a global on its server runtimes; register installs the store from it.
(globalThis as { AsyncLocalStorage?: unknown }).AsyncLocalStorage = AsyncLocalStorage;

const tick = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms));

function recordingFetch() {
  const sent: string[] = [];
  const fetch: FetchLike = async (_url, init) => {
    sent.push(init.body);
    return { status: 202, headers: { get: () => null } };
  };
  return { fetch, all: () => sent.map((body) => JSON.parse(body)) };
}

// Next's sequence: the handler sets its user after an await and throws, Next catches it in its own code
// and calls onRequestError from there, outside the handler. Six requests at once, finishing in the
// reverse of the order they started, so a shared scope would hand every error the last writer's user.
test("withConduxScope keeps each concurrent request's user on its own error", async () => {
  const { fetch, all } = recordingFetch();
  register({ dsn: "http://pub123@relay.test/7", fetch });

  const users = ["u-1", "u-2", "u-3", "u-4", "u-5", "u-6"];
  const failures = await Promise.all(
    users.map(async (id, index) => {
      const handler = withConduxScope(async () => {
        await tick(1);
        setUser({ id });
        await tick(30 - index * 5);
        throw new Error(`failure for ${id}`);
      });
      try {
        await handler();
        return undefined;
      } catch (error) {
        return { id, error };
      }
    }),
  );
  await Promise.all(
    failures.map((failure) =>
      captureRequestError(failure?.error, { path: `/orders/${failure?.id}`, method: "GET" }),
    ),
  );

  const events = all();
  assert.equal(events.length, users.length);
  for (const event of events) {
    assert.equal(event.user.id, event.exception.values[0].value.replace("failure for ", ""));
  }
});

test("withConduxScope passes the handler's result and its error through unchanged", async () => {
  const thrown = new TypeError("not found");
  const ok = withConduxScope(async (value: number) => value * 2);
  const failing = withConduxScope(async () => {
    throw thrown;
  });

  assert.equal(await ok(21), 42);
  await assert.rejects(failing(), (error) => error === thrown);
});

// Every request awaiting one cached promise that rejected throws the same error object. Its report can
// belong to none of them, so it carries no request's user, rather than the last writer's.
test("an error thrown by several requests is reported with none of their users", async () => {
  const { fetch, all } = recordingFetch();
  register({ dsn: "http://pub123@relay.test/7", fetch });

  const shared = new Error("upstream unavailable");
  const cached = (async () => {
    await tick(20);
    throw shared;
  })();
  cached.catch(() => {});
  const users = ["alice", "bob", "carol"];
  await Promise.all(
    users.map((id) =>
      withConduxScope(async () => {
        setUser({ id });
        await cached;
      })().catch(() => {}),
    ),
  );
  for (const id of users) {
    await captureRequestError(shared, { path: `/orders/${id}`, method: "GET" });
  }

  const events = all();
  assert.equal(events.length, users.length);
  for (const event of events) {
    assert.equal(event.user, undefined);
  }
});

// A module constant thrown by one request and reported, then thrown again later by a route that is not
// wrapped, must not carry the first request's user.
test("a recorded scope is used for one report only", async () => {
  const { fetch, all } = recordingFetch();
  register({ dsn: "http://pub123@relay.test/7", fetch });

  const forbidden = new Error("forbidden");
  await withConduxScope(async () => {
    setUser({ id: "alice" });
    throw forbidden;
  })().catch(() => {});
  await captureRequestError(forbidden, { path: "/a", method: "GET" });
  await captureRequestError(forbidden, { path: "/later", method: "GET" });

  const [first, later] = all();
  assert.deepEqual(first.user, { id: "alice" });
  assert.equal(later.user, undefined);
});

test("a wrapped helper called from a wrapped handler joins the handler's scope", async () => {
  const { fetch, all } = recordingFetch();
  register({ dsn: "http://pub123@relay.test/7", fetch });

  const helper = withConduxScope(async () => {
    throw new Error("helper failed");
  });
  let thrown: unknown;
  await withConduxScope(async () => {
    setUser({ id: "outer" });
    await helper();
  })().catch((error) => {
    thrown = error;
  });
  await captureRequestError(thrown, { path: "/nested", method: "GET" });

  assert.deepEqual(all()[0].user, { id: "outer" });
});

// An error Next reports that is not worth an event still uses up its record, so the same object thrown
// later by a route that is not wrapped cannot carry the first request's user.
test("a recorded scope is used up even when the error is not reported", async () => {
  const { fetch, all } = recordingFetch();
  register({ dsn: "http://pub123@relay.test/7", fetch });

  const invariant = new Error("Invariant: Expected RSC response, got text/plain. This is a bug in Next.js.");
  await withConduxScope(async () => {
    setUser({ id: "alice" });
    throw invariant;
  })().catch(() => {});
  await captureRequestError(invariant, { path: "/x", method: "POST" }, { routePath: "/_not-found" } as never);
  await captureRequestError(invariant, { path: "/later", method: "GET" }, { routePath: "/app/later" } as never);

  const events = all();
  assert.equal(events.length, 1);
  assert.equal(events[0].user, undefined);
});
