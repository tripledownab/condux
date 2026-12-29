import assert from "node:assert/strict";
import { AsyncLocalStorage } from "node:async_hooks";
import { test } from "node:test";
import {
  type FetchLike,
  captureException,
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

// A handler that starts a timer and returns: the timer keeps the request's user. Once the handler has
// settled its events say the request ended.
test("once a wrapped handler settles, a timer it started says the request ended", async () => {
  const { fetch, all } = recordingFetch();
  register({ dsn: "http://pub123@relay.test/7", fetch });

  let leftover!: Promise<void>;
  let release!: () => void;
  const settled = new Promise<void>((resolve) => {
    release = resolve;
  });
  await withConduxScope(async () => {
    setUser({ id: "alice" });
    await captureException(new Error("during"));
    leftover = new Promise<void>((done) =>
      setTimeout(async () => {
        await settled;
        await captureException(new Error("later"));
        done();
      }, 0),
    );
  })();
  release();
  await leftover;

  const [during, later] = all();
  assert.equal(during.contexts, undefined);
  assert.equal(later.user.id, "alice");
  assert.match(later.contexts.condux_scope.scope_id, /^[0-9a-f]{16}$/);
});

// A thrown error is reported after the handler settles, inside its scope: the report reads as during the
// request. Only work after the report says the request ended.
test("a thrown error's report reads as during the request and work after it says the request ended", async () => {
  const { fetch, all } = recordingFetch();
  register({ dsn: "http://pub123@relay.test/7", fetch });

  let leftover!: Promise<void>;
  let release!: () => void;
  const reported = new Promise<void>((resolve) => {
    release = resolve;
  });
  const handler = withConduxScope(async () => {
    setUser({ id: "alice" });
    leftover = new Promise<void>((done) =>
      setTimeout(async () => {
        await reported;
        await captureException(new Error("later"));
        done();
      }, 0),
    );
    throw new Error("in the handler");
  });
  const error = await handler().catch((thrown: unknown) => thrown);
  await captureRequestError(error, { path: "/orders", method: "GET" });
  release();
  await leftover;

  const [report, after] = all();
  assert.equal(report.user.id, "alice");
  assert.equal(report.contexts, undefined);
  assert.equal(after.user.id, "alice");
  assert.ok(after.contexts.condux_scope.ended_ms_ago >= 0);
});

// A wrapped helper joins the handler's scope; its settling does not end the handler's scope.
test("a wrapped helper settling does not end the handler's scope", async () => {
  const { fetch, all } = recordingFetch();
  register({ dsn: "http://pub123@relay.test/7", fetch });

  const helper = withConduxScope(async () => {
    await tick(1);
  });
  await withConduxScope(async () => {
    await helper();
    await captureException(new Error("after the helper"));
  })();

  assert.equal(all()[0].contexts, undefined);
});

// Next answers redirect() and notFound() itself and never calls onRequestError. A thrown non-object
// records no scope. The handler's scope is marked ended all the same.
test("a handler that throws something never reported still ends its scope", async () => {
  const { fetch, all } = recordingFetch();
  register({ dsn: "http://pub123@relay.test/7", fetch });

  for (const thrown of [Object.assign(new Error("NEXT_REDIRECT"), { digest: "NEXT_REDIRECT;push;/;307;" }), "a string"]) {
    let leftover!: Promise<void>;
    let release!: () => void;
    const settled = new Promise<void>((resolve) => {
      release = resolve;
    });
    const handler = withConduxScope(async () => {
      setUser({ id: "alice" });
      leftover = new Promise<void>((done) =>
        setTimeout(async () => {
          await settled;
          await captureException(new Error("later"));
          done();
        }, 0),
      );
      throw thrown;
    });
    await handler().catch(() => undefined);
    release();
    await leftover;
  }

  for (const event of all()) {
    assert.equal(event.user.id, "alice");
    assert.ok(event.contexts.condux_scope.ended_ms_ago >= 0);
  }
});
