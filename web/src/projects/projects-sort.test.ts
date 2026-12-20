import { describe, expect, it } from "vitest";
import type { ProjectRecord, ProjectSummary } from "@/src/api/generated/model";
import { SortDirection } from "@/src/components/sortable-table-head";
import { DEFAULT_ORDER, ProjectSort, sortProjects, toNextOrder } from "./projects-sort";

function project(id: number, name: string, platform: string, createdAt: string): ProjectRecord {
  return { id, publicId: `uuid-${id}`, orgId: 1, name, platform, createdAt };
}

const projects = [
  project(1, "Checkout", "python", "2026-03-01T00:00:00Z"),
  project(2, "Admin", "go", "2026-01-01T00:00:00Z"),
  project(3, "Billing", "javascript", "2026-02-01T00:00:00Z"),
  project(4, "Docs", "python", "2026-04-01T00:00:00Z"),
];

const summaries = new Map<number, ProjectSummary>([
  [1, { projectId: 1, unresolvedIssues: 9, lastSeen: "2026-05-01T00:00:00Z" }],
  [2, { projectId: 2, unresolvedIssues: 0, lastSeen: null }],
  [3, { projectId: 3, unresolvedIssues: 9, lastSeen: "2026-05-03T00:00:00Z" }],
  // Project 4 has no summary yet, as when it was created after the summaries were read.
]);

const labels: Record<string, string> = { python: "Python", go: "Go", javascript: "JavaScript" };
const platformLabel = (platform: string) => labels[platform] ?? platform;

function namesBy(sort: ProjectSort, direction: SortDirection): string[] {
  return sortProjects(projects, summaries, platformLabel, { sort, direction }).map((p) => p.name);
}

describe("sortProjects", () => {
  it("orders by name by default", () => {
    const names = sortProjects(projects, summaries, platformLabel, DEFAULT_ORDER).map(
      (p) => p.name,
    );
    expect(names).toEqual(["Admin", "Billing", "Checkout", "Docs"]);
  });

  it("orders by the platform's label, ties by name", () => {
    expect(namesBy(ProjectSort.Platform, SortDirection.Asc)).toEqual([
      "Admin",
      "Billing",
      "Checkout",
      "Docs",
    ]);
    expect(namesBy(ProjectSort.Platform, SortDirection.Desc)).toEqual([
      "Checkout",
      "Docs",
      "Billing",
      "Admin",
    ]);
  });

  it("orders by unresolved count, ties by name, a project with no figures last either way", () => {
    expect(namesBy(ProjectSort.Unresolved, SortDirection.Desc)).toEqual([
      "Billing",
      "Checkout",
      "Admin",
      "Docs",
    ]);
    expect(namesBy(ProjectSort.Unresolved, SortDirection.Asc)).toEqual([
      "Admin",
      "Billing",
      "Checkout",
      "Docs",
    ]);
  });

  it("orders by latest event, projects with no event last either way", () => {
    expect(namesBy(ProjectSort.LastSeen, SortDirection.Desc)).toEqual([
      "Billing",
      "Checkout",
      "Admin",
      "Docs",
    ]);
    expect(namesBy(ProjectSort.LastSeen, SortDirection.Asc)).toEqual([
      "Checkout",
      "Billing",
      "Admin",
      "Docs",
    ]);
  });

  it("orders by creation time", () => {
    expect(namesBy(ProjectSort.Created, SortDirection.Desc)).toEqual([
      "Docs",
      "Checkout",
      "Billing",
      "Admin",
    ]);
  });

  it("does not reorder the list it was given", () => {
    const before = projects.map((p) => p.name);
    namesBy(ProjectSort.Created, SortDirection.Desc);
    expect(projects.map((p) => p.name)).toEqual(before);
  });
});

describe("toNextOrder", () => {
  it("reverses the sorted column", () => {
    expect(toNextOrder(DEFAULT_ORDER, ProjectSort.Name)).toEqual({
      sort: ProjectSort.Name,
      direction: SortDirection.Desc,
    });
  });

  it("starts a count or a time with the most first and text from A", () => {
    expect(toNextOrder(DEFAULT_ORDER, ProjectSort.Unresolved).direction).toBe(SortDirection.Desc);
    expect(toNextOrder(DEFAULT_ORDER, ProjectSort.LastSeen).direction).toBe(SortDirection.Desc);
    expect(toNextOrder(DEFAULT_ORDER, ProjectSort.Created).direction).toBe(SortDirection.Desc);
    const byCount = { sort: ProjectSort.Unresolved, direction: SortDirection.Desc };
    expect(toNextOrder(byCount, ProjectSort.Platform).direction).toBe(SortDirection.Asc);
  });
});
