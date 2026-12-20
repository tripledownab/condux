import type { ProjectRecord, ProjectSummary } from "@/src/api/generated/model";
import { SortDirection } from "@/src/components/sortable-table-head";

// How the projects table orders its rows: the sortable columns, the direction a column starts in, and
// the pure sort over projects plus their summaries.

export enum ProjectSort {
  Name = "name",
  Platform = "platform",
  Unresolved = "unresolved",
  LastSeen = "lastSeen",
  Created = "created",
}

interface ProjectOrder {
  sort: ProjectSort;
  direction: SortDirection;
}

export const DEFAULT_ORDER: ProjectOrder = { sort: ProjectSort.Name, direction: SortDirection.Asc };

// Text starts A to Z; counts and times start with the most or the newest first.
const FIRST_DIRECTION: Record<ProjectSort, SortDirection> = {
  [ProjectSort.Name]: SortDirection.Asc,
  [ProjectSort.Platform]: SortDirection.Asc,
  [ProjectSort.Unresolved]: SortDirection.Desc,
  [ProjectSort.LastSeen]: SortDirection.Desc,
  [ProjectSort.Created]: SortDirection.Desc,
};

// A click on the sorted column reverses it; a click on another column starts that one fresh.
export function toNextOrder(order: ProjectOrder, sort: ProjectSort): ProjectOrder {
  if (order.sort !== sort) {
    return { sort, direction: FIRST_DIRECTION[sort] };
  }
  const direction = order.direction === SortDirection.Asc ? SortDirection.Desc : SortDirection.Asc;
  return { sort, direction };
}

type SortKey = string | number | null;

// A null key (no figures yet or no events) sorts last in both directions; ties fall back to the name.
export function sortProjects(
  projects: ProjectRecord[],
  summaries: Map<number, ProjectSummary>,
  platformLabel: (platform: string) => string,
  order: ProjectOrder,
): ProjectRecord[] {
  const keyOf: Record<ProjectSort, (p: ProjectRecord) => SortKey> = {
    [ProjectSort.Name]: (p) => p.name,
    [ProjectSort.Platform]: (p) => platformLabel(p.platform),
    [ProjectSort.Unresolved]: (p) => summaries.get(p.id)?.unresolvedIssues ?? null,
    [ProjectSort.LastSeen]: (p) => toTime(summaries.get(p.id)?.lastSeen),
    [ProjectSort.Created]: (p) => toTime(p.createdAt),
  };
  const key = keyOf[order.sort];
  const sign = order.direction === SortDirection.Asc ? 1 : -1;
  const byName = (a: ProjectRecord, b: ProjectRecord) => a.name.localeCompare(b.name);
  return [...projects].sort((a, b) => {
    const left = key(a);
    const right = key(b);
    if (left === null || right === null) {
      return left === right ? byName(a, b) : left === null ? 1 : -1;
    }
    return sign * compareKeys(left, right) || byName(a, b);
  });
}

function toTime(iso: string | null | undefined): number | null {
  return iso ? new Date(iso).getTime() : null;
}

function compareKeys(left: string | number, right: string | number): number {
  return typeof left === "number" && typeof right === "number"
    ? left - right
    : String(left).localeCompare(String(right));
}
