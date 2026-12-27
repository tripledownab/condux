/**
 * Condux SDK for Node.js: report errors to a Condux relay.
 *
 * Almost a re-export of the isomorphic @condux/core engine under the Node package name. The core is
 * fetch / crypto / URL only (no Node built-ins), so it runs unchanged here; this package exists so a
 * Node developer installs the runtime-named SDK. Emits the Sentry "store" wire shape, so swapping the
 * DSN into a stock Sentry SDK setup works too.
 *
 * It adds two things a Node process can do and a browser cannot. It reads the installed package tree
 * for the runtime dependency inventory (ADR-0041). And it keeps request scopes in AsyncLocalStorage, so
 * a `setUser` inside `withRequestScope` stays with that request across every `await`, where a server
 * handling requests concurrently would otherwise attach one request's user to another's error.
 */

import { AsyncLocalStorage } from "node:async_hooks";
import {
  type ConduxOptions,
  init as initCore,
  installRequestScopeStore,
  type ScopeState,
  setModules,
} from "@condux/core";
import { collectModules } from "./modules.ts";

export * from "@condux/core";
export { collectModules } from "./modules.ts";

// On import rather than in init, so a scope opened before init (a framework adapter wiring itself up
// early) is already isolated.
installRequestScopeStore(() => new AsyncLocalStorage<ScopeState>());

export interface NodeOptions extends ConduxOptions {
  /**
   * Report the installed package versions with each event, so a security advisory can be answered
   * with the version actually running rather than the one a lockfile declares. On by default.
   *
   * <p>Turn it off if the payload cost matters more than the answer. The inventory is collected once
   * at init and then repeated on every event, which is what makes it survive a dropped or
   * rate-limited event, and also what makes it cost bytes on all of them.</p>
   */
  sendModules?: boolean;
}

/**
 * Initialize reporting. Calls the core's `init`, then reads the installed package tree once, unless
 * `sendModules` is false. The two lines below are the whole of the difference.
 *
 * <p>Collection happens here rather than on first capture so the cost lands during startup, where an
 * application expects work, instead of inside the handling of its first error.</p>
 */
export function init(options: NodeOptions): void {
  initCore(options);
  if (options.sendModules !== false) {
    setModules(collectModules());
  }
}
