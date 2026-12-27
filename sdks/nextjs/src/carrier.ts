/**
 * This package's own state, held once per JavaScript realm for the reason @condux/core keeps its state
 * on a carrier: Turbopack bundles this code into the instrumentation hook and again into each route, so
 * a module variable would give `register` and a route handler a copy each. The symbol carries a version
 * so two releases that disagree on the shape keep apart.
 */

import type { ScopeState } from "@condux/core";

export interface NextjsState {
  /** Set once `register` initialised server reporting. */
  serverInitialized: boolean;
  /** The request scope a wrapped handler was in when it threw, by the error it threw; null when
   * several requests threw the same error. */
  scopes: WeakMap<object, ScopeState | null>;
}

const KEY = Symbol.for("condux.nextjs.state.v1");

/** The one state object in this realm, created by whichever copy of the package asks first. */
export function nextjsState(): NextjsState {
  const holder = globalThis as { [KEY]?: NextjsState };
  const shared = holder[KEY];
  if (shared) {
    return shared;
  }
  const created: NextjsState = { serverInitialized: false, scopes: new WeakMap() };
  try {
    holder[KEY] = created;
  } catch {
    // A frozen global refuses the property; fall back to this copy's own state, as @condux/core does.
  }
  if (holder[KEY] === created) {
    return created;
  }
  unsharedState ??= created;
  return unsharedState;
}

// Only for a realm whose global refuses new properties; see @condux/core's carrier.
let unsharedState: NextjsState | undefined;
