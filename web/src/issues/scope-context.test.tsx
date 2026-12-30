import { readFileSync } from "node:fs";
import { join } from "node:path";
import { screen } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import { renderWithIntl } from "@/src/test-utils/render-with-intl";
import { EventEvidence } from "./event-detail";
import { parseEventPayload } from "./event-payload";
import { SCOPE_CONTEXT, toScopeEnd } from "./scope-context";

// The fixture the SDKs check their events against, found from this file wherever vitest runs from.
function readFixture(): { context: string; keys: string[] } {
  const fixture = join(__dirname, "..", "..", "..", "sdks", "conformance", "scope-context.tsv");
  const rows = readFileSync(fixture, "utf8")
    .split("\n")
    .filter((line) => line !== "" && !line.startsWith("#"))
    .map((line) => line.split("\t"));
  return {
    context: rows.find(([kind]) => kind === "context")?.[1] ?? "",
    keys: rows.filter(([kind]) => kind === "key").map(([, name]) => name),
  };
}

function renderEvent(contexts: Record<string, Record<string, string>>) {
  const event = parseEventPayload(JSON.stringify({ ContextDetails: contexts }));
  if (event === null) {
    throw new Error("payload should parse");
  }
  renderWithIntl(<EventEvidence event={event} />);
}

describe("the scope context", () => {
  it("reads the context name and the keys the SDKs send", () => {
    const fixture = readFixture();
    expect(fixture.context).toBe(SCOPE_CONTEXT);
    expect(fixture.keys.sort()).toEqual(["ended_ms_ago", "scope_id"]);
  });

  it("shows how long after the request the event was captured, in place of the card", () => {
    renderEvent({
      condux_scope: { ended_ms_ago: "10800000", scope_id: "0123456789abcdef" },
      app: { app_version: "1.6.1" },
    });

    expect(
      screen.getByText("Captured 3h after the request that started this work had ended."),
    ).toBeInTheDocument();
    expect(screen.getByText("Scope 0123456789abcdef")).toBeInTheDocument();
    expect(screen.queryByText("condux_scope")).not.toBeInTheDocument();
    expect(screen.getByText("app")).toBeInTheDocument();
  });

  it("shows the line for an event with no other context", () => {
    renderEvent({ condux_scope: { ended_ms_ago: "0", scope_id: "0123456789abcdef" } });

    expect(
      screen.getByText("Captured 0s after the request that started this work had ended."),
    ).toBeInTheDocument();
  });

  // The sender chooses these values, so one that is not the SDKs' shape is shown as it came.
  it.each([
    ["a negative duration", { ended_ms_ago: "-5", scope_id: "0123456789abcdef" }],
    ["a fractional duration", { ended_ms_ago: "1.5", scope_id: "0123456789abcdef" }],
    ["an enormous duration", { ended_ms_ago: "1234567890123456", scope_id: "0123456789abcdef" }],
    ["an upper case scope id", { ended_ms_ago: "5", scope_id: "0123456789ABCDEF" }],
    ["a short scope id", { ended_ms_ago: "5", scope_id: "0123" }],
    ["a long scope id", { ended_ms_ago: "5", scope_id: "0123456789abcdef0" }],
    ["a scope id with a prefix", { ended_ms_ago: "5", scope_id: "x0123456789abcdef" }],
    ["a scope id with a suffix", { ended_ms_ago: "5", scope_id: "0123456789abcdefZZZ" }],
    ["a duration with a suffix", { ended_ms_ago: "5ms", scope_id: "0123456789abcdef" }],
    ["a member besides the two", { ended_ms_ago: "5", scope_id: "0123456789abcdef", note: "x" }],
    ["no scope id", { ended_ms_ago: "5" }],
    ["no duration", { scope_id: "0123456789abcdef" }],
  ])("keeps the raw card for %s", (_, members) => {
    renderEvent({ condux_scope: members });

    expect(screen.getByText("condux_scope")).toBeInTheDocument();
    expect(screen.queryByText(/after the request that started/)).not.toBeInTheDocument();
  });

  it("finds no scope context through an inherited property", () => {
    expect(
      toScopeEnd(
        Object.create({ condux_scope: { ended_ms_ago: "1", scope_id: "0123456789abcdef" } }),
      ),
    ).toBeNull();
  });
});
