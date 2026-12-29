# @condux/nextjs

Condux SDK for Next.js (App Router). Reports errors from all three Next runtimes — **server, edge, and
client** — to a Condux relay, with a few lines and no config beyond a DSN. Thin glue over the SDKs it
builds on: [`@condux/node`](../js) (server + edge; the core is isomorphic, so one init serves both the
`nodejs` and `edge` runtimes) and [`@condux/browser`](../browser) (client, with global error handlers).

## Setup

Server + edge — capture every uncaught server error:

```ts
// instrumentation.ts
export { register } from "@condux/nextjs";
export { captureRequestError as onRequestError } from "@condux/nextjs";
```

Client — capture uncaught errors + unhandled rejections in the browser:

```ts
// instrumentation-client.ts
import { initClient } from "@condux/nextjs";

// Pass the DSN explicitly: Next inlines NEXT_PUBLIC_* only where YOUR code references the variable,
// so a bare initClient() cannot see it from inside this package and client reporting stays off
// (initClient warns when that happens).
initClient({ dsn: process.env.NEXT_PUBLIC_CONDUX_DSN });
```

Configure with env vars (both inert until set, so installing ahead of configuring never breaks a build):

```dotenv
CONDUX_DSN=https://<key>@ingest.condux.ai/<projectId>              # server + edge (kept server-only)
NEXT_PUBLIC_CONDUX_DSN=https://<key>@ingest.condux.ai/<projectId>  # client (exposed to the browser)
```

React **render** errors never reach the global handlers — they go to error boundaries. Wrap your app
(or any subtree) in the re-exported boundary so they are reported too:

```tsx
import { ConduxErrorBoundary } from "@condux/nextjs/react";

<ConduxErrorBoundary fallback={<p>Something went wrong.</p>}>{children}</ConduxErrorBoundary>
```

Server errors reach `onRequestError` and are reported **unhandled**; `captureRequestError` is a safe
no-op until `register` has run. It reports the URL, the method and the route it failed on, so a server
event says where it happened and you can facet by `route`:

```
request  { url: "/checkout", method: "POST", query_string: "step=2" }
tags     { route: "/app/checkout/[id]", route_type: "route", router: "App Router" }
```

`route` is the parameterised path, so every dynamic instance groups under one value. Request headers
are deliberately never sent: they carry cookies and authorization, and not sending them is a stronger
guarantee than scrubbing them later. Browser events carry the page URL automatically.

Capture manually anywhere with the re-exported `captureException` / `captureMessage`, passing anything
request-specific as the third argument:

```ts
import { captureException } from "@condux/nextjs";

await captureException(error, true, { request: { url: "/api/sync" }, tags: { job: "nightly" } });
```

### Attaching the user, tags and breadcrumbs

```ts
import { addBreadcrumb, setContext, setTag, setUser } from "@condux/nextjs";

setUser({ id: user.id, email: user.email }); // null on sign-out
setTag("plan", org.plan);
setContext("subscription", { seats: 12 });
addBreadcrumb({ message: "opened checkout", category: "navigation" });
```

In a browser that is all there is to it: a tab is one user's session. **On the server, wrap the route
handler or server action in `withConduxScope`.** A Next server handles requests concurrently in one
process, so without it a `setUser` in one request can attach that user to a different request's error.
With it, what the handler sets stays with that request's errors, through its promises and `await`s:

```ts
// app/api/orders/[id]/route.ts
import { setUser, withConduxScope } from "@condux/nextjs";

export const GET = withConduxScope(async (request: Request) => {
  setUser({ id: await currentUserId(request) });
  // ...
});
```

The handler's result and errors pass through unchanged. `onRequestError` still does the reporting.
Work the handler leaves running (a timer, a streamed response body) keeps the request's user. Once the
handler settles, however it settles, its events also carry a `condux_scope` context saying how long ago
the request ended. The report of an error the handler threw still reads as during the request. Start a
long lived loop outside the handler.
Throw `Error` objects: from a server action Next rebuilds anything else before reporting it, so that
report carries no request scope. An error object several requests threw (one cached promise that
rejected) is reported with none of their users, since it belongs to no single request.

On the Edge runtime the scope does not reach the report: under `next start` Next reports a copy of the
error made outside the edge sandbox, so the event carries no request's user (never another request's).
The Node.js runtime, which Next now recommends over Edge, keeps it. Route handlers, server actions
(exported wrapped or called from an exported async function) and Pages Router API routes were each
checked with concurrent requests against a production build of Next 16.5.
A Server Component has no handler to wrap: pass anything request specific to `captureException` as
shown above instead, which is per event and cannot leak between requests.

Verify the pipeline end to end before waiting for a real error. `@condux/nextjs` does not ship this
command, so name the package that does, otherwise npx resolves an unrelated `condux` package from the
registry:

```bash
CONDUX_DSN=https://<key>@ingest.condux.ai/<projectId> npx --package=@condux/node condux test-event
```

## Develop

```bash
pnpm install --ignore-workspace
pnpm build   # needs ../js and ../browser built first
pnpm test
```

Zero runtime dependencies beyond the `@condux/node` + `@condux/browser` packages it composes. This SDK is
dogfooded by the Condux dashboard itself (`web/instrumentation.ts`).
