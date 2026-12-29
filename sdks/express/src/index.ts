/**
 * Condux SDK for Express — report errors to a Condux relay.
 *
 * A thin adapter over `@condux/node`: a request middleware that gives each request its own enrichment
 * scope plus an error-handling middleware that reports every error reaching Express's error pipeline (as
 * unhandled, since it escaped the route) and passes it on, so your own error handling still runs.
 * Configure delivery with the core `init`, register `conduxRequestHandler()` first and
 * `conduxErrorHandler()` last. Single-file on purpose: the tests run the `.ts` source under Node's
 * type-stripping, which the plain `tsc` build also emits. Neither tolerates a relative `.ts` import.
 */

export * from "@condux/node";

import { captureException, endRequestScope, getRequestScope, withRequestScope } from "@condux/node";

/** Express's `next` callback: forwards to the next (error) middleware, or the default handler. */
type Next = (err?: unknown) => void;

/**
 * Express middleware that gives each request its own enrichment scope. Register it **before your
 * routes**, so a `setUser` or `setTag` inside a route attaches to that request's errors alone:
 *
 * ```ts
 * app.use(conduxRequestHandler());
 * // ...routes...
 * app.use(conduxErrorHandler());
 * ```
 *
 * Without it those calls write the process-wide scope. A server handles requests concurrently, so one
 * request's user attaches to another request's error.
 *
 * When the response closes the scope is marked ended (`endRequestScope`), so the events of a timer or
 * promise chain the route left running say how long ago the request ended. They keep its user.
 */
export function conduxRequestHandler(): (req: unknown, res: unknown, next: Next) => void {
  // Everything Express runs from `next()` here runs inside the scope, along with everything those
  // handlers await and the error middleware. A router that registers it again joins the app's scope, and
  // leaves ending it to the registration that opened it.
  return (_req, res, next) => {
    if (getRequestScope()) {
      next();
      return;
    }
    withRequestScope(() => {
      const scope = getRequestScope();
      if (scope) {
        (res as ClosingResponse).once?.("close", () => endRequestScope(scope));
      }
      next();
    });
  };
}

/** The slice of an Express response this reads: Node's `close`, emitted once the response is done, finished
 * or aborted alike. */
interface ClosingResponse {
  once?(event: "close", listener: () => void): unknown;
}

/** The slice of an Express request this reads. Narrowed rather than typed as Express's own Request, so
 * the package keeps no dependency on express itself. */
interface ExpressRequest {
  originalUrl?: string;
  url?: string;
  method?: string;
}

/**
 * The request, in the Sentry store shape the relay parses.
 *
 * `originalUrl` rather than `url`, because a router mounted with `app.use("/api", router)` rewrites
 * `url` to the path within the router and only `originalUrl` still names the endpoint the client
 * actually called. The query string is split off, matching the wire shape.
 *
 * Headers are on the request and deliberately not read: they carry cookies and authorization, and while
 * the relay scrubs sensitive keys at ingest, not sending credentials is the stronger guarantee.
 */
function describe(req: unknown): { url?: string; method?: string; query_string?: string } {
  const request = (req ?? {}) as ExpressRequest;
  const target = request.originalUrl ?? request.url;
  const [path, queryString] = (target ?? "").split("?", 2);
  return {
    ...(path ? { url: path } : {}),
    ...(request.method ? { method: request.method } : {}),
    ...(queryString ? { query_string: queryString } : {}),
  };
}

/**
 * True when the error describes what the CALLER did wrong rather than what the application did.
 *
 * A 4xx on `status`/`statusCode` is the `http-errors` contract that Express's own `finalhandler` already
 * reads to pick the response status, so this asks the ecosystem's own question instead of matching a
 * list of type names that would need extending forever. Measured against a real app: body-parser's
 * malformed-JSON `SyntaxError` carries 400 and its `PayloadTooLargeError` carries 413, while a genuine
 * route failure carries no status at all. An app wanting a different answer throws an error carrying the
 * status it means, which also decides what its own response will be.
 */
function isCallerCaused(error: unknown): boolean {
  const carrier = error as { status?: unknown; statusCode?: unknown } | null | undefined;
  const status = carrier?.status ?? carrier?.statusCode;
  return typeof status === "number" && status >= 400 && status < 500;
}

/**
 * Express error-handling middleware. Register it **after your routes**, so it catches anything they throw
 * or pass to `next(err)`:
 *
 * ```ts
 * app.use(conduxErrorHandler());
 * ```
 *
 * The returned function declares four parameters, which is how Express recognizes error middleware.
 *
 * A caller-caused failure is passed on but not reported: filing what a client got wrong as an
 * application defect lets anyone with network access bury the real ones. See ADR-0044.
 */
export function conduxErrorHandler(): (err: unknown, req: unknown, res: unknown, next: Next) => void {
  return (err, req, _res, next) => {
    if (!isCallerCaused(err)) {
      // The request rides along per event rather than through setTag, so it is right even in an app that
      // has not registered conduxRequestHandler and so shares one scope across concurrent requests.
      const request = describe(req);
      void captureException(err, false, Object.keys(request).length > 0 ? { request } : {});
    }
    // Always forwarded, reported or not. Installing Condux must not change what the app returns.
    next(err);
  };
}
