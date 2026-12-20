import { screen } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { ReleaseHealthRow } from "@/src/api/generated/model";
import { renderWithIntl } from "@/src/test-utils/render-with-intl";

const useListReleaseHealthMock = vi.fn();
vi.mock("@/src/api/generated/condux", () => ({
  useListReleaseHealth: (projectId: number, params: { days: number }) =>
    useListReleaseHealthMock(projectId, params),
}));

import { ReleaseHealth } from "./release-health";

const row = (overrides: Partial<ReleaseHealthRow>): ReleaseHealthRow => ({
  release: "shop@2.0",
  environment: "production",
  sessions: 4,
  crashed: 1,
  abnormal: 0,
  unhandled: 0,
  erroredOnly: 1,
  users: 3,
  crashedUsers: 1,
  crashFreeSessions: 0.75,
  crashFreeUsers: 2 / 3,
  lastSeen: "2026-12-09T12:00:00Z",
  ...overrides,
});

const answer = (releases: ReleaseHealthRow[], truncated = false) => ({
  isPending: false,
  isError: false,
  data: { status: 200, data: { releases, days: 14, truncated } },
});

beforeEach(() => useListReleaseHealthMock.mockReturnValue(answer([])));
afterEach(() => vi.clearAllMocks());

describe("ReleaseHealth", () => {
  it("asks for the default 14-day window of the project", () => {
    renderWithIntl(<ReleaseHealth projectId={7} />);

    expect(useListReleaseHealthMock).toHaveBeenCalledWith(7, { days: 14 });
  });

  it("shows each release's counters and crash-free rates in their columns", () => {
    useListReleaseHealthMock.mockReturnValue(
      answer([row({ sessions: 40, crashed: 5, abnormal: 6, unhandled: 8, erroredOnly: 7 })]),
    );

    renderWithIntl(<ReleaseHealth projectId={7} />);

    const headers = screen.getAllByRole("columnheader").map((cell) => cell.textContent);
    const cells = screen.getAllByRole("cell").map((cell) => cell.textContent);
    const at = (header: string) => cells[headers.indexOf(header)];
    expect(at("Release")).toBe("shop@2.0");
    expect(at("Environment")).toBe("production");
    expect(at("Sessions")).toBe("40");
    expect(at("Crash-free sessions")).toBe("75%");
    expect(at("Crash-free users")).toBe("66.67%");
    expect(at("Crashed")).toBe("5");
    expect(at("Abnormal")).toBe("6");
    expect(at("Errored")).toBe("7");
    expect(at("Last session")).toMatch(/Dec 9/);
    expect(screen.queryByText("Only the most recent releases are shown.")).toBeNull();
  });

  // Every session crashed: a real rate of zero, not a missing one.
  it("shows a zero rate as 0%", () => {
    useListReleaseHealthMock.mockReturnValue(
      answer([row({ crashed: 4, crashFreeSessions: 0, crashFreeUsers: 0 })]),
    );

    renderWithIntl(<ReleaseHealth projectId={7} />);

    expect(screen.getAllByText("0%")).toHaveLength(2);
  });

  // Users are counted only from sessions that carry a user id, so sessions alone leave the user rate unknown.
  it("says no user ids were sent when sessions were counted without them", () => {
    useListReleaseHealthMock.mockReturnValue(
      answer([row({ users: 0, crashedUsers: 0, crashFreeUsers: null })]),
    );

    renderWithIntl(<ReleaseHealth projectId={7} />);

    expect(screen.getByText("75%")).toBeInTheDocument();
    expect(screen.getByText("No user ids")).toBeInTheDocument();
    expect(screen.queryByText("No sessions")).toBeNull();
  });

  it("holds the place while the read is in flight", () => {
    useListReleaseHealthMock.mockReturnValue({ isPending: true, isError: false, data: undefined });

    renderWithIntl(<ReleaseHealth projectId={7} />);

    expect(screen.queryByText(/could not be loaded/)).toBeNull();
    expect(screen.queryByRole("table")).toBeNull();
  });

  // A session sent with no environment is counted under an empty one.
  it("names an empty environment instead of leaving the cell blank", () => {
    useListReleaseHealthMock.mockReturnValue(answer([row({ environment: "" })]));

    renderWithIntl(<ReleaseHealth projectId={7} />);

    expect(screen.getByText("(none)")).toBeInTheDocument();
  });

  // A rate with nothing to divide by comes back null and must not read as 100%.
  it("says there were no sessions rather than showing a perfect rate", () => {
    useListReleaseHealthMock.mockReturnValue(
      answer([row({ sessions: 0, users: 0, crashFreeSessions: null, crashFreeUsers: null })]),
    );

    renderWithIntl(<ReleaseHealth projectId={7} />);

    expect(screen.getByText("No sessions")).toBeInTheDocument();
    expect(screen.getByText("No user ids")).toBeInTheDocument();
    expect(screen.queryByText("100%")).toBeNull();
  });

  it("explains an empty window and says when the list was cut", () => {
    renderWithIntl(<ReleaseHealth projectId={7} />);
    expect(screen.getByText(/No sessions in the last 14 days/)).toBeInTheDocument();

    useListReleaseHealthMock.mockReturnValue(answer([row({})], true));
    renderWithIntl(<ReleaseHealth projectId={7} />);
    expect(screen.getByText("Only the most recent releases are shown.")).toBeInTheDocument();
  });

  it("reports a failed read instead of an empty one", () => {
    useListReleaseHealthMock.mockReturnValue({ isPending: false, isError: true, data: undefined });

    renderWithIntl(<ReleaseHealth projectId={7} />);

    expect(screen.getByText(/could not be loaded/)).toBeInTheDocument();
    expect(screen.queryByText(/No sessions in the last/)).toBeNull();
  });

  // A failed refetch keeps the previous answer in data; it must not be shown as current.
  it("reports a failed refetch instead of the previous answer", () => {
    useListReleaseHealthMock.mockReturnValue({ ...answer([row({})]), isError: true });

    renderWithIntl(<ReleaseHealth projectId={7} />);

    expect(screen.getByText(/could not be loaded/)).toBeInTheDocument();
    expect(screen.queryByText("shop@2.0")).toBeNull();
  });
});
