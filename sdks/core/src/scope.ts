/**
 * Ambient event enrichment: who the user is, which tags and contexts apply, and the breadcrumb trail
 * leading up to an error. Set once (or as the app's state changes) and every subsequent event carries
 * it: the first triage questions ("which customer, which plan, what did they do last") answered
 * without threading anything through capture calls. The relay already scrubs all of these at ingest
 * and derives the pseudonymous users-affected key from the user fields.
 *
 * There are two layers, as in the other server SDKs (Python's ContextVar, .NET's AsyncLocal, the JVM's
 * ThreadLocal):
 *
 * - **Process state**, set at startup and shared by everything. Right for facts about the deployment,
 *   and the only layer a browser needs, since a page has one user.
 * - **A request scope**, active only inside `withRequestScope`. Right for facts about one request.
 *
 * Without the second layer, `setUser` on a server is a cross-request leak: a server handles requests
 * concurrently, so one request's user attaches to another request's error, which is worse than no user
 * because it is confidently wrong. The core cannot keep per-request state itself, because carrying a
 * value across `await` needs the runtime (Node's AsyncLocalStorage) and the core runs in browsers too.
 * So a runtime package installs a store with `installRequestScopeStore`: `@condux/node` does on import.
 */

import { sdkState } from "./carrier.ts";
import type { Level } from "./types.ts";

/** The signed-in user; the relay hashes the strongest identifier and redacts the raw email. */
export interface ConduxUser {
  id?: string;
  email?: string;
  username?: string;
}

/** One step of the trail: a navigation, a click, a request, whatever helps replay the path. */
export interface Breadcrumb {
  message: string;
  category?: string;
  level?: Level;
  type?: string;
  /** Epoch seconds; stamped automatically when omitted. */
  timestamp?: number;
  data?: Record<string, unknown>;
}

/** One layer's enrichment. The process state is one of these and so is each request scope. In a request
 * scope a null is an explicit clear that hides the process value; the process state holds none. */
export interface ScopeState {
  user?: ConduxUser | null;
  tags: Record<string, string | null>;
  contexts: Record<string, Record<string, unknown> | null>;
  breadcrumbs: Breadcrumb[];
  /** A request scope's id and when its request ended (`endRequestScope`); the process state has neither. */
  scopeId?: string;
  endedAt?: number;
}

/** Where request scopes live: the current one for this async context plus a way to run code in a new
 * one. Node's AsyncLocalStorage has exactly this shape. */
export interface RequestScopeStore {
  getStore(): ScopeState | undefined;
  run<T>(state: ScopeState, fn: () => T): T;
}

// Newest trail wins: a long-lived process drops the oldest crumbs rather than growing without bound.
const MAX_BREADCRUMBS = 30;

const newState = (): ScopeState => ({ tags: {}, contexts: {}, breadcrumbs: [] });

// 16 random hex characters naming one request scope, so the server can group its events. It says nothing
// about the request or its user.
const newRequestState = (): ScopeState => ({ ...newState(), scopeId: newScopeId() });

// Opening a scope must never throw, so a runtime without WebCrypto still opens one. This id needs to be
// distinct, not secret.
function newScopeId(): string {
  const uuid = globalThis.crypto?.randomUUID?.();
  if (uuid) {
    return uuid.replace(/-/g, "").slice(0, 16);
  }
  return Array.from({ length: 16 }, () => Math.floor(Math.random() * 16).toString(16)).join("");
}

// The context an event from an ended request scope carries. Work the request started keeps the scope after
// the request, so its events keep the request's user, which is right for the request's own follow up work
// and wrong for a shared loop that happened to start there. The SDK cannot tell them apart; the server can,
// from how long after the end they arrive.
const SCOPE_CONTEXT = "condux_scope";

// Milliseconds from a clock that only moves forward where the runtime has one.
const nowMs = (): number => globalThis.performance?.now() ?? Date.now();

// Both layers live on the shared state (carrier.ts), so every bundled copy of the SDK sees the same ones.
// The request scope active in this async context, if a store is installed and a scope is open.
const current = (): ScopeState | undefined => sdkState().requestStore?.getStore();

/** Replace the store request scopes live in (undefined removes it). Tests use this; a runtime
 * package calls `installRequestScopeStore`. */
export function setRequestScopeStore(store: RequestScopeStore | undefined): void {
  sdkState().requestStore = store;
}

/**
 * Install a store unless one is installed already. A runtime package calls this. Keeping the first is the
 * point: a bundler can load a second copy of the package while requests are in flight (a route chunk
 * on its first request). A store swapped in under them would find none of their open scopes, so
 * their writes would fall through to the process state.
 */
export function installRequestScopeStore(create: () => RequestScopeStore): void {
  sdkState().requestStore ??= create();
}

/**
 * Run `fn` in a request scope of its own: anything set inside is visible only to events captured inside,
 * across every `await` in it. The framework adapters open one per request; call it yourself around each
 * request of a plain Node server. A queue consumer has the same problem, so wrap each job too.
 *
 * Where no store is installed (a browser, a runtime without AsyncLocalStorage) it just calls `fn`. Writes
 * then go to the process state, which in a browser is the right place for them.
 *
 * Passing `scope` re-enters one taken earlier with `getRequestScope`, for an adapter whose framework
 * reports an error after the request's own code has returned (Next's onRequestError).
 */
export function withRequestScope<T>(fn: () => T, scope: ScopeState = newRequestState()): T {
  const store = sdkState().requestStore;
  return store ? store.run(scope, fn) : fn();
}

/** The request scope active in this async context; undefined outside one. */
export function getRequestScope(): ScopeState | undefined {
  return current();
}

/**
 * Run `fn` in the request scope already active; with none active, in a new one. The framework adapters use
 * this because they can run twice in one request (an Express router with its own middleware, a wrapped
 * helper called from a wrapped handler). A second scope would start empty and hide what the first set.
 */
export function joinRequestScope<T>(fn: () => T): T {
  return current() ? fn() : withRequestScope(fn);
}

/** The layer a write goes to: this async context's request scope, else the process state. */
const writable = (): ScopeState => current() ?? sdkState().processState;

/**
 * Set or clear one key of a layer. In a request scope a clear is kept as null, so it hides the process
 * value for that request: otherwise a user set outside any request (middleware registered in the wrong
 * order) would ride every request that tried to clear it. In the process state a clear just deletes.
 */
function write<T>(values: Record<string, T | null>, key: string, value: T | null): void {
  if (value === null && !current()) {
    delete values[key];
  } else {
    values[key] = value;
  }
}

/** Attach the signed-in user to subsequent events; null clears (e.g. on logout). */
export function setUser(next: ConduxUser | null): void {
  const state = writable();
  state.user = next ?? (current() ? null : undefined);
}

// `?? null` because plain JavaScript can pass undefined, which must clear like null rather than be kept.

/** Attach a tag to subsequent events; null removes it. */
export function setTag(key: string, value: string | null): void {
  write(writable().tags, key, value ?? null);
}

/** Attach a named context object to subsequent events; null removes it. */
export function setContext(name: string, context: Record<string, unknown> | null): void {
  write(writable().contexts, name, context ?? null);
}

/** Record a breadcrumb; the trail (newest last, capped) rides every subsequent event. */
export function addBreadcrumb(crumb: Breadcrumb): void {
  const state = writable();
  state.breadcrumbs.push(
    crumb.timestamp === undefined ? { ...crumb, timestamp: Date.now() / 1000 } : crumb,
  );
  if (state.breadcrumbs.length > MAX_BREADCRUMBS) {
    state.breadcrumbs = state.breadcrumbs.slice(-MAX_BREADCRUMBS);
  }
}

/** Reset all ambient state. Inside a request scope it resets only that scope, which then inherits the
 * process values again; to sign a user out of a request, call `setUser(null)` instead. */
export function clearScope(): void {
  const state = current();
  if (state) {
    resetState(state);
    return;
  }
  sdkState().processState = newState();
}

/**
 * Record that a request scope's request is over. Nothing set in it changes: a timer, an interval or a
 * promise chain the request started keeps the scope and its user; its events carry a `condux_scope`
 * context saying how long ago the request ended. `@condux/express` and `@condux/nextjs` call it for the
 * scopes they open. For a request or job you wrap in `withRequestScope`, take the scope inside it with
 * `getRequestScope()` and pass it here when the work is done. Only the first call counts; undefined (no
 * store) is ignored.
 */
export function endRequestScope(scope: ScopeState | undefined): void {
  if (scope && scope.endedAt === undefined) {
    scope.endedAt = nowMs();
  }
}

// Field by field: the store holds this object. A fresh one has no `user` key to copy over. Which scope
// this is and when its request ended stay.
function resetState(state: ScopeState): void {
  state.user = undefined;
  state.tags = {};
  state.contexts = {};
  state.breadcrumbs = [];
}

/** The scope's contribution to an event, holding only the keys that are actually set so an
 * unenriched event keeps its exact wire shape. Breadcrumbs use the Sentry `{values: []}` envelope.
 *
 * The request scope layers over the process state rather than replacing it, so a request keeps the
 * deployment's tags while overriding the ones it sets. The trail is concatenated, not merged: the
 * process crumbs genuinely happened before the request's. A request's clear (a null) hides the process
 * value. */
export function scopeFields(): {
  user?: ConduxUser;
  tags?: Record<string, string>;
  contexts?: Record<string, Record<string, unknown>>;
  breadcrumbs?: { values: Breadcrumb[] };
} {
  const request = current() ?? newState();
  const { processState } = sdkState();
  const user = (request.user === undefined ? processState.user : request.user) ?? undefined;
  const tags = withoutCleared({ ...processState.tags, ...request.tags });
  const contexts = withoutCleared({ ...processState.contexts, ...request.contexts });
  if (request.endedAt !== undefined) {
    const endedMsAgo = Math.max(0, Math.floor(nowMs() - request.endedAt)); // Date.now can step back
    contexts[SCOPE_CONTEXT] = { ended_ms_ago: endedMsAgo, scope_id: request.scopeId };
  }
  const breadcrumbs = [...processState.breadcrumbs, ...request.breadcrumbs].slice(-MAX_BREADCRUMBS);
  return {
    ...(user !== undefined ? { user } : {}),
    ...(Object.keys(tags).length > 0 ? { tags } : {}),
    ...(Object.keys(contexts).length > 0 ? { contexts } : {}),
    ...(breadcrumbs.length > 0 ? { breadcrumbs: { values: breadcrumbs } } : {}),
  };
}

// The keys a merge left set, dropping the ones a request cleared.
function withoutCleared<T>(merged: Record<string, T | null>): Record<string, T> {
  return Object.fromEntries(Object.entries(merged).filter(([, value]) => value !== null)) as Record<string, T>;
}
