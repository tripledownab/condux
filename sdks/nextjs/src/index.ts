/**
 * Condux SDK for Next.js (App Router) — wire Condux into a Next app across all three runtimes with a few
 * lines. Thin glue over the SDKs it depends on: `@condux/core` (server + edge; the core is isomorphic, so
 * one init serves both the nodejs and edge runtimes) and `@condux/browser` (client, with global handlers).
 *
 * ```ts
 * // instrumentation.ts
 * export { register } from "@condux/nextjs";
 * export { captureRequestError as onRequestError } from "@condux/nextjs";
 *
 * // instrumentation-client.ts
 * import { initClient } from "@condux/nextjs";
 * initClient();
 * ```
 */

import {
  type ConduxOptions,
  type ConduxRequest,
  captureException,
  init as initServer,
} from "@condux/core";
import { type BrowserOptions, init as initBrowser } from "@condux/browser";
import { nextjsState } from "./carrier.ts";
import { collectServerModules } from "./modules.ts";
import { inScopeOf, installNextScopeStore } from "./request-scope.ts";

export { withConduxScope } from "./request-scope.ts";
export { conduxTunnelRoute } from "./tunnel.ts";
export {
  addBreadcrumb,
  captureException,
  captureMessage,
  clearScope,
  setContext,
  setTag,
  setUser,
  Level,
  normalizeFramePath,
} from "@condux/core";
export type {
  Breadcrumb,
  CaptureContext,
  ConduxOptions,
  ConduxRequest,
  ConduxUser,
  FetchLike,
  FetchResponse,
  SendResult,
} from "@condux/core";

/**
 * Initialize server-side reporting. Call from `register()` in instrumentation.ts (Next runs it on the
 * Node and Edge runtimes). Reads the DSN from options or `CONDUX_DSN`; stays inert if neither is set, so
 * it never crashes a build that has not been configured yet.
 */
export function register(options: Partial<ConduxOptions> = {}): void {
  const dsn = options.dsn ?? process.env.CONDUX_DSN;
  if (!dsn) {
    return;
  }
  initServer({
    ...options,
    dsn,
    environment: options.environment ?? process.env.NODE_ENV,
    release: options.release ?? process.env.CONDUX_RELEASE,
  });
  nextjsState().serverInitialized = true;
  installNextScopeStore();
  collectServerModules();
}

/** The `request` Next passes to onRequestError. Headers are deliberately not read (see below). */
interface NextRequest {
  path?: string;
  method?: string;
}

/** The `context` Next passes to onRequestError, narrowed to the fields worth reporting. */
interface NextErrorContext {
  routerKind?: string;
  routePath?: string;
  routeType?: string;
}

/**
 * Next's `onRequestError` hook: reports every uncaught server error (Server Components, route handlers,
 * server actions, middleware) as **unhandled**. Wire it up with
 * `export const onRequestError = captureRequestError`.
 *
 * The request and context Next supplies ride along, so a server event says which URL and route failed
 * instead of only what threw. They are passed per event rather than through setTag / setContext, so
 * they belong to this error whatever scope it is reported in. A handler wrapped in `withConduxScope`
 * contributes its own user, tags and breadcrumbs.
 *
 * `request.headers` is available here and deliberately ignored. It carries cookies and authorization,
 * and while the relay scrubs sensitive keys at ingest, not sending them at all is the stronger
 * guarantee. `routePath` is the parameterised form (/app/blog/[dynamic]), which is what makes it worth
 * a tag: it groups every dynamic instance of a route together.
 */
export async function captureRequestError(
  error: unknown,
  request?: NextRequest,
  context?: NextErrorContext,
): Promise<void> {
  // In the failing request's own scope when withConduxScope recorded one, so its user is the one reported.
  // The record is taken even when nothing is reported, so a reused error cannot carry it to a later one.
  await inScopeOf(error, async () => {
    // Next fires onRequestError regardless of configuration; stay silent (never throw) until register ran.
    if (!nextjsState().serverInitialized || isCallerCaused(error, context)) {
      return;
    }
    await captureException(error, false, { ...requestFields(request), ...routeTags(context) });
  });
}

/**
 * Next 16.4.1 throws an InvariantError ("Invariant: Expected RSC response, got ...") rendering its not-found
 * page for a POST that asks for an RSC payload (the RSC header, or a `.rsc` path) and that Next takes for a
 * possible Server Action: a Next-Action header, or a form body. Its own client never sends that, and
 * anyone else can, so reporting it would let a stranger fill the app's issue list.
 *
 * It is matched by Next's own message, because the request does not separate it from the app's defects: a
 * real client's action on a custom not-found page arrives with the same route, and its failures (a page
 * module that cannot load, say) must still report. The message is Next's, never the app's ("This is a bug
 * in Next.js"), and a release that rewords it makes the skip stop matching, so the events report again.
 */
function isCallerCaused(error: unknown, context?: NextErrorContext): boolean {
  return (
    error instanceof Error
    && error.message.startsWith("Invariant: Expected RSC response")
    && (context?.routePath?.startsWith("/_not-found") ?? false)
  );
}

/**
 * Next's `path` is a resource path that may carry the query string ("/blog?name=foo"), while the wire
 * shape keeps the two apart, so split rather than reporting a URL with a query glued on.
 */
function requestFields(request?: NextRequest): { request?: ConduxRequest } {
  if (request?.path === undefined && request?.method === undefined) {
    return {};
  }
  const [url, queryString] = (request.path ?? "").split("?", 2);
  return {
    request: {
      ...(url ? { url } : {}),
      ...(request.method !== undefined ? { method: request.method } : {}),
      ...(queryString ? { query_string: queryString } : {}),
    },
  };
}

/** Route detail as tags, so the dashboard can facet errors by route rather than only display them. */
function routeTags(context?: NextErrorContext): { tags?: Record<string, string> } {
  const tags = {
    ...(context?.routePath !== undefined ? { route: context.routePath } : {}),
    ...(context?.routeType !== undefined ? { route_type: context.routeType } : {}),
    ...(context?.routerKind !== undefined ? { router: context.routerKind } : {}),
  };
  return Object.keys(tags).length > 0 ? { tags } : {};
}

/**
 * Initialize client-side reporting and the global browser handlers (uncaught errors + unhandled
 * rejections). Call from instrumentation-client.ts, passing the DSN EXPLICITLY:
 * `initClient({ dsn: process.env.NEXT_PUBLIC_CONDUX_DSN })` — Next inlines NEXT_PUBLIC_* only where
 * application code references the variable, so this package's own env fallback resolves only when the
 * app names it. Warns and stays inert when no DSN resolves. Global handlers cover uncaught errors and
 * rejections; React RENDER errors go to error boundaries instead, so wrap the app in the re-exported
 * ConduxErrorBoundary to cover them.
 */
export function initClient(options: Partial<BrowserOptions> = {}): void {
  const dsn = options.dsn ?? process.env.NEXT_PUBLIC_CONDUX_DSN;
  if (!dsn) {
    // Loud, not silent: the env fallback CANNOT work unless the app itself references
    // NEXT_PUBLIC_CONDUX_DSN (Next inlines NEXT_PUBLIC_* only where application code names the
    // variable — inside this compiled package it stays undefined). Silent here made a misconfigured
    // app indistinguishable from a healthy one with no errors.
    console.warn(
      "Condux: initClient has no DSN, client reporting is OFF. Pass { dsn: process.env.NEXT_PUBLIC_CONDUX_DSN } "
        + "explicitly from instrumentation-client.ts so Next inlines the variable into your bundle.",
    );
    return;
  }
  initBrowser({
    ...options,
    dsn,
    environment: options.environment ?? process.env.NODE_ENV,
    release: options.release ?? process.env.NEXT_PUBLIC_CONDUX_RELEASE,
  });
}
