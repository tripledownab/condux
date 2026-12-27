import assert from "node:assert/strict";
import { AsyncLocalStorage } from "node:async_hooks";
import { readFileSync } from "node:fs";
import { test } from "node:test";
import { recordingFetch } from "./helpers.ts";
import {
  captureMessage,
  clearScope,
  init,
  type ScopeState,
  setContext,
  setRequestScopeStore,
  setTag,
  setUser,
  withRequestScope,
} from "../src/index.ts";

// Drives sdks/conformance/scope-layers.tsv, how a request scope layers over the process scope in every
// SDK that has one. Through the public capture path, so the event the relay would receive is checked.

const NONE = "<none>";

function readCases(): string[][] {
  const text = readFileSync(new URL("../../conformance/scope-layers.tsv", import.meta.url), "utf8");
  const rows = text
    .split("\n")
    .filter((line) => line.trim() !== "" && !line.startsWith("#"))
    .map((line) => line.split("\t"));
  // A fixture that failed to load reads exactly like one every case passed, so a floor is asserted.
  assert.ok(rows.length >= 15, `scope-layers.tsv looks truncated: ${rows.length} case(s)`);
  return rows;
}

function apply(steps: string): void {
  if (steps === NONE) return;
  for (const step of steps.split(",")) {
    if (step === "clear") {
      clearScope();
      continue;
    }
    const [target, value] = step.split("=", 2);
    const cleared = value === "";
    if (target === "user") {
      setUser(cleared ? null : { id: value });
    } else if (target.startsWith("tag:")) {
      setTag(target.slice(4), cleared ? null : value);
    } else if (target.startsWith("ctx:")) {
      setContext(target.slice(4), cleared ? null : { value });
    } else {
      throw new Error(`unknown step ${step}`);
    }
  }
}

function describe(event: Record<string, unknown>) {
  // A user key holding null is a defect of its own (a clear leaking onto the wire), so it reads as
  // "null" and matches no expectation, rather than as <none>.
  const user = event.user as { id?: string } | null | undefined;
  const tags = event.tags as Record<string, string> | undefined;
  const contexts = event.contexts as Record<string, unknown> | undefined;
  return {
    user: user === null ? "null" : user ? String(user.id) : NONE,
    tags: tags ? Object.keys(tags).sort().map((key) => `${key}=${tags[key]}`).join(",") : NONE,
    contexts: contexts ? Object.keys(contexts).sort().join(",") : NONE,
  };
}

test("every scope-layers.tsv case", async () => {
  setRequestScopeStore(new AsyncLocalStorage<ScopeState>());
  try {
    for (const [name, process, request, user, tags, contexts, afterUser, afterTags, afterContexts] of readCases()) {
      const { fetch, all } = recordingFetch();
      init({ dsn: "http://pub123@relay.test/7", fetch });
      clearScope();
      apply(process);
      await withRequestScope(async () => {
        apply(request);
        await captureMessage("inside");
      });
      await captureMessage("after");

      const [inside, after] = all().map(describe);
      assert.deepEqual(inside, { user, tags, contexts }, `${name}: inside the request`);
      assert.deepEqual(after, { user: afterUser, tags: afterTags, contexts: afterContexts }, `${name}: after`);
    }
  } finally {
    clearScope();
    setRequestScopeStore(undefined);
  }
});
