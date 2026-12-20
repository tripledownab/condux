import { screen } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import { renderWithIntl } from "@/src/test-utils/render-with-intl";
import { EventEvidence } from "./event-detail";
import { hasEvidence, parseEventPayload } from "./event-payload";

// The contexts and extra an SDK sent, as the issue page shows them under the evidence. The payload is
// the stored form (PascalCase) of a Flutter event with an app-named context.
function renderEvent(payload: Record<string, unknown>) {
  const event = parseEventPayload(JSON.stringify(payload));
  if (event === null) {
    throw new Error("payload should parse");
  }
  renderWithIntl(<EventEvidence event={event} />);
  return event;
}

describe("EventContexts", () => {
  it("shows every context by name with its members, and the extra data", () => {
    renderEvent({
      ContextDetails: {
        api_details: { endpoint: "condux-test/api-error", response_time_ms: "321" },
        app: { app_version: "1.6.1" },
      },
      Extra: { order: "9" },
    });

    expect(screen.getByText("Contexts")).toBeInTheDocument();
    expect(screen.getByText("api_details")).toBeInTheDocument();
    expect(screen.getByText("response_time_ms")).toBeInTheDocument();
    expect(screen.getByText("321")).toBeInTheDocument();
    expect(screen.getByText("1.6.1")).toBeInTheDocument();
    expect(screen.getByText("Additional data")).toBeInTheDocument();
    expect(screen.getByText("order")).toBeInTheDocument();
  });

  // sentry-android sends each permission by its last segment (ContextUtils in sentry-java), so it arrives
  // as a permissions.<name> member, granted or not_granted: they read as one list of names,
  // with whether each was granted, apart from the context's other members.
  it("lists an app context's permissions by name with whether each was granted", () => {
    renderEvent({
      ContextDetails: {
        app: {
          app_version: "1.6.1",
          "permissions.ACCESS_FINE_LOCATION": "not_granted",
          "permissions.CAMERA": "granted",
          "permissions.NFC": "unknown_state",
          "permissions.BLUETOOTH": "toString",
        },
      },
    });

    expect(screen.getByText("Permissions")).toBeInTheDocument();
    const location = screen.getByText("ACCESS_FINE_LOCATION").closest("li");
    expect(location).toHaveTextContent("not granted");
    expect(location).toHaveAttribute("title", "permissions.ACCESS_FINE_LOCATION: not_granted");
    expect(screen.getByText("CAMERA").closest("li")).toHaveTextContent(/granted$/);
    expect(screen.getByText("NFC").closest("li")).toHaveTextContent("unknown_state");
    // A value that names an inherited property is written out like any other unknown one.
    expect(screen.getByText("BLUETOOTH").closest("li")).toHaveTextContent("toString");
    expect(screen.queryByText("permissions.CAMERA")).toBeNull();
    expect(screen.getByText("app_version")).toBeInTheDocument();
  });

  it("renders nothing for an event stored before contexts were kept", () => {
    renderEvent({ Contexts: { os: "Android 13" }, Extra: {} });

    expect(screen.queryByText("Contexts")).toBeNull();
    expect(screen.queryByText("Additional data")).toBeNull();
  });

  // The issue page renders the evidence block only when hasEvidence says so, and an event with no stack
  // and no breadcrumbs (a captured message, an API error) may carry nothing else worth reading.
  it("counts contexts and extra as evidence on their own", () => {
    const parse = (payload: Record<string, unknown>) => {
      const event = parseEventPayload(JSON.stringify(payload));
      if (event === null) {
        throw new Error("payload should parse");
      }
      return event;
    };

    expect(hasEvidence(parse({ ContextDetails: { api_details: { status_code: "422" } } }))).toBe(
      true,
    );
    expect(hasEvidence(parse({ Extra: { order: "9" } }))).toBe(true);
    expect(hasEvidence(parse({ Contexts: { os: "Android 13" } }))).toBe(false);
  });

  it("drops a context that is not an object or has no text member", () => {
    const event = renderEvent({ ContextDetails: { broken: 7, empty: {}, numbers: { a: 1 } } });

    expect(event.contextDetails).toEqual({});
    expect(screen.queryByText("Contexts")).toBeNull();
  });
});
