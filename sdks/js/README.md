# @condux/node

Report errors from a Node.js app to a Condux relay. A thin re-export of
[`@condux/core`](https://www.npmjs.com/package/@condux/core) under the Node package name: emits the
Sentry "store" wire shape, so the relay normalizes it exactly like an official Sentry SDK — point it at a
project DSN and it works.

Delivery is resilient (429 / 5xx / network failures retry with backoff, honoring `Retry-After`) and
**never throws** — a failed send resolves to a `SendResult`, it does not crash the host app.

## Install

```bash
npm install @condux/node
# or: pnpm add @condux/node
```

## Usage

```ts
import { init, captureException, captureMessage, Level } from "@condux/node";

init({
  dsn: "https://<key>@ingest.condux.ai/<projectId>",
  environment: "production",
  release: "app@1.0.0",
});

try {
  doWork();
} catch (error) {
  captureException(error);
  throw error;
}

// or a bare message
captureMessage("cache miss storm", Level.Warning);
```

For Express, add [`@condux/express`](https://www.npmjs.com/package/@condux/express). See the
[Condux SDK docs](https://github.com/tripledownab/condux/tree/main/sdks/js#readme).

## Verify your setup

An error monitor's failure mode is silence, and silence looks like health. Prove the pipeline before
waiting for a real error:

```bash
CONDUX_DSN=https://<key>@ingest.condux.ai/<projectId> npx --package=@condux/node condux test-event
```

Naming the package matters: `condux` on npm is an unrelated package, so a bare `npx condux` fetches
that one instead unless `@condux/node` is already installed locally.

Delivers one info-level test message through the real client and transport and prints the outcome
(nonzero exit on failure, so it can gate CI).

## Users, tags, contexts and breadcrumbs

```js
import { addBreadcrumb, setContext, setTag, setUser } from "@condux/node";

setUser({ id: "u-1", email: "person@example.com" }); // setUser(null) on sign-out
setTag("plan", "business");
setContext("subscription", { seats: 12 });
addBreadcrumb({ message: "job started", category: "worker" });
```

Everything set here rides every subsequent event; the relay scrubs it at ingest and derives the
pseudonymous users-affected count from the user fields.

### On a server, one scope per request

A server handles requests concurrently in one process, so a `setUser` written for one request would
attach that user to whichever request fails next. Run each request in its own scope with
`withRequestScope`: what is set inside stays with that request across every `await`. What you set at
startup, outside any request, still rides every event, unless the request clears it: `setUser(null)` or
a tag set to `null` inside the scope hides the process value for that request.

```js
import http from "node:http";
import { captureException, setUser, withRequestScope } from "@condux/node";

http.createServer((req, res) =>
  withRequestScope(async () => {
    setUser({ id: await userIdFor(req) });
    try {
      await handle(req, res);
    } catch (error) {
      await captureException(error, false);
      res.statusCode = 500;
      res.end();
    }
  }),
);
```

The scope follows promises and `await`. A library that queues callbacks and runs them later without
binding them to the caller's context (see Node's notes on context loss for `AsyncLocalStorage`) can
lose it. A `setUser` made there falls back to the process state.

The same applies to a queue consumer: one `withRequestScope` per job. Express apps register
`conduxRequestHandler()` from `@condux/express` instead. Next.js route handlers use
`withConduxScope` from `@condux/nextjs`.

A timer, an interval or a promise chain started inside the scope keeps it and the request's user after
the request is over, which is right for the request's own follow up work. Mark the scope ended when the
request or job is done. That work's events then carry a `condux_scope` context with how long ago it
ended (`ended_ms_ago`) and an id for the scope (`scope_id`), shown on the issue page:

```js
withRequestScope(async () => {
  const scope = getRequestScope();
  try {
    await handleJob(job);
  } finally {
    endRequestScope(scope);
  }
});
```

`withRequestScope` does not do this itself, because its function can return while the request goes on.
`@condux/express` marks the scopes it opens when the response closes; `@condux/nextjs` marks them when
the wrapped handler settles. A long lived loop that must not carry a request's user belongs outside the
request: start it from code that runs outside any request scope and give it a `withRequestScope` of
its own.
