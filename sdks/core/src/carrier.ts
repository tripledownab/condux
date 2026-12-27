/**
 * The SDK's state, held once per JavaScript realm however many copies of this code a bundler made.
 *
 * Next.js with Turbopack bundles @condux/nextjs (with this core under it) into the instrumentation hook
 * and again into each route. With the state in module variables each copy had its own: `register`
 * initialised the instrumentation copy, while a route handler's `setUser` wrote the route copy, which
 * the error report never read (measured on a Next 16 production build, where the two load different
 * chunks). So every piece of state lives on one object under a registered symbol on globalThis, which
 * each copy finds. The symbol carries a version, so two releases that disagree on the shape keep apart
 * rather than misreading each other.
 */

import type { RequestScopeStore, ScopeState } from "./scope.ts";
import type { ConduxOptions } from "./types.ts";

export interface SdkState {
  /** What `init` stored; undefined until it runs. */
  options?: ConduxOptions;
  warnedUninitialized: boolean;
  /** The declared runtime dependency inventory plus when an event last carried it. */
  modules?: Record<string, string>;
  modulesAttachedAt?: number;
  /** The scope layer set outside any request. */
  processState: ScopeState;
  /** Where request scopes live, once a runtime package installs one. */
  requestStore?: RequestScopeStore;
}

const KEY = Symbol.for("condux.sdk.state.v1");

// Only for a realm whose global refuses new properties (a hardened, frozen globalThis). There each copy
// keeps its own state, which is the old behaviour, because capture must never throw.
let unsharedState: SdkState | undefined;

/** The one state object in this realm, created by whichever copy of the SDK asks first. */
export function sdkState(): SdkState {
  const holder = globalThis as { [KEY]?: SdkState };
  const shared = holder[KEY];
  if (shared) {
    return shared;
  }
  const created: SdkState = {
    warnedUninitialized: false,
    processState: { tags: {}, contexts: {}, breadcrumbs: [] },
  };
  try {
    holder[KEY] = created;
  } catch {
    // Strict code throws on a frozen global; sloppy code ignores the write, which the check below catches.
  }
  if (holder[KEY] === created) {
    return created;
  }
  unsharedState ??= created;
  return unsharedState;
}
