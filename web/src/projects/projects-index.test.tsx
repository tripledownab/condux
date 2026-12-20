import { fireEvent, screen, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { OrgStatus } from "@/src/orgs/current-org";
import { renderWithIntl } from "@/src/test-utils/render-with-intl";

vi.mock("@tanstack/react-query", () => ({
  useQueryClient: () => ({ invalidateQueries: vi.fn() }),
}));

const pushMock = vi.fn();
vi.mock("next/navigation", () => ({ useRouter: () => ({ push: pushMock }) }));

const useListProjectsMock = vi.fn();
const useListProjectSummariesMock = vi.fn();
const useCreateProjectMock = vi.fn();
vi.mock("@/src/api/generated/condux", () => ({
  useListProjects: () => useListProjectsMock(),
  useListProjectSummaries: () => useListProjectSummariesMock(),
  useCreateProject: () => useCreateProjectMock(),
  getListProjectsQueryKey: () => ["projects"],
  getListProjectSummariesQueryKey: () => ["summaries"],
}));

const useCurrentOrgMock = vi.fn();
vi.mock("@/src/orgs/current-org", async (importOriginal) => ({
  ...(await importOriginal<typeof import("@/src/orgs/current-org")>()),
  useCurrentOrg: () => useCurrentOrgMock(),
}));

import { ProjectsIndex } from "./projects-index";

const twoProjects = {
  data: {
    data: [
      {
        id: 7,
        publicId: "uuid-backend",
        orgId: 1,
        name: "Backend",
        platform: "python",
        createdAt: "2026-01-01",
      },
      {
        id: 8,
        publicId: "uuid-web",
        orgId: 1,
        name: "Web",
        platform: "javascript",
        createdAt: "2026-01-01",
      },
    ],
  },
  isPending: false,
  isError: false,
};

const summaries = {
  data: {
    data: [
      { projectId: 7, unresolvedIssues: 12, lastSeen: "2026-01-02T00:00:00Z" },
      { projectId: 8, unresolvedIssues: 0, lastSeen: null },
    ],
  },
  isPending: false,
  isError: false,
};

function rowOf(name: string): HTMLElement {
  const row = screen.getByRole("link", { name }).closest("tr");
  if (!row) {
    throw new Error(`no row for ${name}`);
  }
  return row;
}

function asRole(role: string) {
  useCurrentOrgMock.mockReturnValue({ status: OrgStatus.Ready, org: { id: 1 }, role });
}

beforeEach(() => {
  asRole("admin");
  useListProjectsMock.mockReturnValue(twoProjects);
  useListProjectSummariesMock.mockReturnValue(summaries);
  useCreateProjectMock.mockReturnValue({ mutate: vi.fn(), isPending: false, isError: false });
});

afterEach(() => vi.clearAllMocks());

describe("ProjectsIndex", () => {
  it("lists each project as a link to its detail page", () => {
    renderWithIntl(<ProjectsIndex />);
    const backend = screen.getByRole("link", { name: /Backend/ });
    expect(backend).toHaveAttribute("href", "/projects/uuid-backend");
    expect(screen.getByRole("link", { name: /Web/ })).toHaveAttribute("href", "/projects/uuid-web");
  });

  it("opens the project when its row is clicked outside the name link", () => {
    renderWithIntl(<ProjectsIndex />);
    fireEvent.click(within(rowOf("Web")).getByText("0"));
    expect(pushMock).toHaveBeenCalledWith("/projects/uuid-web");
  });

  it("leaves a click on the name link to the link itself", () => {
    renderWithIntl(<ProjectsIndex />);
    fireEvent.click(screen.getByRole("link", { name: "Backend" }));
    expect(pushMock).not.toHaveBeenCalled();
  });

  it("shows each project's unresolved count and latest event", () => {
    renderWithIntl(<ProjectsIndex />);
    const backend = within(rowOf("Backend"));
    expect(backend.getByText("12")).toBeInTheDocument();
    expect(backend.getByText("Jan 2, 2026")).toBeInTheDocument();
    expect(within(rowOf("Web")).getByText("No events yet")).toBeInTheDocument();
  });

  it("still lists the projects when the counts fail to load and says so", () => {
    useListProjectSummariesMock.mockReturnValue({
      data: undefined,
      isPending: false,
      isError: true,
      isLoadingError: true,
    });
    renderWithIntl(<ProjectsIndex />);
    expect(screen.getByText(/Could not load the issue counts/)).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Backend" })).toBeInTheDocument();
    expect(screen.queryByText("No events yet")).not.toBeInTheDocument();
    expect(document.querySelector('[data-slot="skeleton"]')).toBeNull();
  });

  it("shows a recent last event as a relative time", () => {
    const hourAgo = new Date(Date.now() - 3_600_000).toISOString();
    useListProjectSummariesMock.mockReturnValue({
      ...summaries,
      data: { data: [{ projectId: 7, unresolvedIssues: 1, lastSeen: hourAgo }] },
    });
    renderWithIntl(<ProjectsIndex />);
    expect(within(rowOf("Backend")).getByText("1h")).toBeInTheDocument();
  });

  it("keeps the figures shown when only a refresh fails", () => {
    useListProjectSummariesMock.mockReturnValue({
      ...summaries,
      isError: true,
      isLoadingError: false,
    });
    renderWithIntl(<ProjectsIndex />);
    expect(screen.queryByText(/Could not load/)).not.toBeInTheDocument();
    expect(within(rowOf("Backend")).getByText("12")).toBeInTheDocument();
  });

  it("opens a new tab on a modified click instead of navigating away", () => {
    const openSpy = vi.spyOn(window, "open").mockReturnValue(null);
    renderWithIntl(<ProjectsIndex />);
    fireEvent.click(within(rowOf("Web")).getByText("0"), { ctrlKey: true });
    expect(openSpy).toHaveBeenCalledWith("/projects/uuid-web", "_blank", "noopener");
    expect(pushMock).not.toHaveBeenCalled();
    openSpy.mockRestore();
  });

  it("does not navigate when the click ends a text selection", () => {
    const selection = vi
      .spyOn(window, "getSelection")
      .mockReturnValue({ toString: () => "12" } as Selection);
    renderWithIntl(<ProjectsIndex />);
    fireEvent.click(within(rowOf("Backend")).getByText("12"));
    expect(pushMock).not.toHaveBeenCalled();
    selection.mockRestore();
  });

  it("holds the count cells with skeletons while the counts load", () => {
    useListProjectSummariesMock.mockReturnValue({
      data: undefined,
      isPending: true,
      isError: false,
    });
    renderWithIntl(<ProjectsIndex />);
    expect(
      within(rowOf("Backend")).getAllByText("", { selector: '[data-slot="skeleton"]' }),
    ).toHaveLength(2);
  });

  it("sorts by a column when its header is clicked and reverses on a second click", () => {
    renderWithIntl(<ProjectsIndex />);
    const names = () =>
      screen
        .getAllByRole("link")
        .map((link) => link.textContent)
        .filter((name) => name === "Backend" || name === "Web");
    expect(names()).toEqual(["Backend", "Web"]);
    expect(screen.getByRole("columnheader", { name: /Name/ })).toHaveAttribute(
      "aria-sort",
      "ascending",
    );

    fireEvent.click(screen.getByRole("button", { name: /Name/ }));
    expect(names()).toEqual(["Web", "Backend"]);
    expect(screen.getByRole("columnheader", { name: /Name/ })).toHaveAttribute(
      "aria-sort",
      "descending",
    );

    fireEvent.click(screen.getByRole("button", { name: /Unresolved issues/ }));
    expect(names()).toEqual(["Backend", "Web"]);
    expect(screen.getByRole("columnheader", { name: /Name/ })).toHaveAttribute("aria-sort", "none");
  });

  it("shows the empty state when the org has no projects", () => {
    useListProjectsMock.mockReturnValue({ data: { data: [] }, isPending: false, isError: false });
    renderWithIntl(<ProjectsIndex />);
    expect(screen.getByText(/No projects yet/)).toBeInTheDocument();
  });

  it("shows the create form for an admin", () => {
    renderWithIntl(<ProjectsIndex />);
    expect(screen.getByRole("button", { name: "Create project" })).toBeInTheDocument();
  });

  it("hides the create form from a member", () => {
    asRole("member");
    renderWithIntl(<ProjectsIndex />);
    expect(screen.queryByRole("button", { name: "Create project" })).not.toBeInTheDocument();
  });
});
