import { act, render, screen } from "@testing-library/react";
import { useFormatter, useTimeZone } from "next-intl";
import { hydrateRoot } from "react-dom/client";
import { renderToString } from "react-dom/server";
import { afterEach, describe, expect, it, vi } from "vitest";
import { ViewerIntlProvider } from "./viewer-intl-provider";

// 23:30 UTC on 31 December is already 1 January in Stockholm, so the date reads differently in the
// two zones, which is exactly the case a server and a browser in different zones disagreed on.
const LATE_NEW_YEARS_EVE = new Date("2026-12-31T23:30:00Z");

function ZoneAndDate() {
  const format = useFormatter();
  return (
    <p data-testid="out">
      {useTimeZone()}{" "}
      {format.dateTime(LATE_NEW_YEARS_EVE, { year: "numeric", month: "short", day: "numeric" })}
    </p>
  );
}

function app() {
  return (
    <ViewerIntlProvider locale="en" messages={{}}>
      <ZoneAndDate />
    </ViewerIntlProvider>
  );
}

function browserZoneIs(zone: string) {
  const real = Intl.DateTimeFormat.prototype.resolvedOptions;
  vi.spyOn(Intl.DateTimeFormat.prototype, "resolvedOptions").mockImplementation(function (
    this: Intl.DateTimeFormat,
  ) {
    return { ...real.call(this), timeZone: zone };
  });
}

afterEach(() => vi.restoreAllMocks());

describe("ViewerIntlProvider", () => {
  it("renders client components in the viewer's own zone", () => {
    browserZoneIs("Europe/Stockholm");
    render(app());
    expect(screen.getByTestId("out")).toHaveTextContent("Europe/Stockholm Jan 1, 2027");
  });

  it("renders the server's markup in UTC", () => {
    browserZoneIs("Europe/Stockholm");
    expect(renderToString(app())).toContain("UTC<!-- --> <!-- -->Dec 31, 2026");
  });

  it("hydrates the server's markup without a mismatch, then shows the viewer's zone", async () => {
    browserZoneIs("Europe/Stockholm");
    const container = document.createElement("div");
    container.innerHTML = renderToString(app());
    document.body.appendChild(container);
    const recoverable = vi.fn();

    await act(async () => {
      hydrateRoot(container, app(), { onRecoverableError: recoverable });
    });

    expect(recoverable).not.toHaveBeenCalled();
    expect(container.textContent).toBe("Europe/Stockholm Jan 1, 2027");
    container.remove();
  });
});
