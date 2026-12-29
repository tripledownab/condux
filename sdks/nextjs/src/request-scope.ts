/**
 * Per-request enrichment for Next.js: `withConduxScope` plus the request scope store it needs.
 *
 * A server handles requests concurrently, so a `setUser` in one route handler must not reach another
 * request's error. Next gives an SDK no hook at the start of a request. It reports an error through
 * `onRequestError` from its own code once the handler has failed, outside the handler's async context,
 * so a scope opened inside the handler is no longer active there. So the handler is wrapped:
 * `withConduxScope` runs it in a request scope and, when it throws, records that scope against the error.
 * `captureRequestError` stays the one place that reports, keeping Next's route detail and exactly one
 * event while reporting inside the recorded scope.
 */

import {
  endRequestScope,
  getRequestScope,
  installRequestScopeStore,
  joinRequestScope,
  type RequestScopeStore,
  type ScopeState,
  withRequestScope,
} from "@condux/core";
import { nextjsState } from "./carrier.ts";

/**
 * Install the request scope store from the AsyncLocalStorage Next provides on its server runtimes
 * (`globalThis.AsyncLocalStorage`, on Node and Edge alike). A static import of `node:async_hooks` would
 * put a Node built-in into the edge build. Where neither exists, request scopes simply do not isolate.
 */
export function installNextScopeStore(): void {
  const AsyncLocalStorage = (globalThis as { AsyncLocalStorage?: new () => RequestScopeStore })
    .AsyncLocalStorage;
  if (AsyncLocalStorage) {
    installRequestScopeStore(() => new AsyncLocalStorage());
  }
}

/**
 * Wrap a route handler or a server action so its `setUser`, `setTag` and breadcrumbs attach to its own
 * errors alone:
 *
 * ```ts
 * export const GET = withConduxScope(async (request: Request) => {
 *   setUser({ id: await currentUserId(request) });
 *   ...
 * });
 * ```
 *
 * The handler's result and errors pass through unchanged, so Next responds exactly as it would without
 * it. Reporting still happens in `captureRequestError`. A wrapped helper called from a wrapped handler
 * joins the handler's scope rather than opening an empty one. Once the handler settles, however it settles,
 * the scope it opened is marked ended (`endRequestScope`), so later events from work it started, a streamed
 * body included, say how long ago. They keep its user. The report of an error it threw reads as during the
 * request.
 */
export function withConduxScope<Args extends unknown[], Result>(
  handler: (...args: Args) => Result | Promise<Result>,
): (...args: Args) => Promise<Result> {
  return (...args) => {
    // Here as well as in register, so a handler that runs before register still gets its own scope.
    installNextScopeStore();
    const opens = getRequestScope() === undefined;
    return joinRequestScope(async () => {
      const scope = getRequestScope();
      try {
        return await handler(...args);
      } catch (error) {
        recordScope(error, scope);
        throw error;
      } finally {
        if (opens) {
          endRequestScope(scope);
        }
      }
    });
  };
}

/**
 * Remember which request threw `error`. One error object can be thrown by several requests: every
 * request awaiting one cached promise that rejected throws the same instance. Its report can then belong
 * to none of them, so it is marked ambiguous (null) and reported with no request scope, which is
 * better than another request's user.
 */
function recordScope(error: unknown, scope: ScopeState | undefined): void {
  if (!scope || typeof error !== "object" || error === null) {
    return;
  }
  const { scopes } = nextjsState();
  scopes.set(error, scopes.has(error) && scopes.get(error) !== scope ? null : scope);
}

/**
 * Run `report` inside the request scope recorded for `error`, as it is when none was. The record is used
 * once: an error object kept and thrown again later (a module constant) must not carry this request.
 */
export function inScopeOf<T>(error: unknown, report: () => T): T {
  if (typeof error !== "object" || error === null) {
    return report();
  }
  const { scopes } = nextjsState();
  const scope = scopes.get(error);
  scopes.delete(error);
  // The handler has settled, so its scope is marked ended; the report of its own error is part of the
  // request, so it runs in a copy that does not say so.
  return scope ? withRequestScope(report, { ...scope, endedAt: undefined }) : report();
}
