"use client";

import Link from "next/link";
import { useRouter } from "next/navigation";
import { useFormatter, useTranslations } from "next-intl";
import { type MouseEvent, useState } from "react";
import { useListProjectSummaries } from "@/src/api/generated/condux";
import type { ProjectRecord, ProjectSummary } from "@/src/api/generated/model";
import { SortableTableHead } from "@/src/components/sortable-table-head";
import { Skeleton } from "@/src/components/ui/skeleton";
import { Table, TableBody, TableCell, TableHeader, TableRow } from "@/src/components/ui/table";
import { daysSince, formatRelativeTime } from "@/src/lib/time";
import { usePlatformLabel } from "@/src/projects/platforms";
import {
  DEFAULT_ORDER,
  ProjectSort,
  sortProjects,
  toNextOrder,
} from "@/src/projects/projects-sort";
import { projectDetailPath } from "@/src/routes";

// The org's projects as a table, one row per project, with its unresolved issue count and latest event
// from the summaries endpoint. A click anywhere on a row opens the project; the name is also a real
// link, so keyboard focus, middle click and "open in new tab" work as they do on any link. Every column
// sorts in the browser, since the whole org's list is already loaded. The figures poll slowly, since
// the live update stream refreshes only per-project queries and this one is the org's.

const SUMMARY_POLL_MS = 60_000;
const DATE_FORMAT = { month: "short", day: "numeric", year: "numeric" } as const;

type Summaries = ReturnType<typeof useListProjectSummaries>;

// The columns in display order, each with its sort and the message key of its label.
const COLUMNS = [
  { sort: ProjectSort.Name, label: "table.name", className: undefined },
  { sort: ProjectSort.Platform, label: "platform", className: undefined },
  { sort: ProjectSort.Unresolved, label: "table.unresolved", className: "text-right" },
  { sort: ProjectSort.LastSeen, label: "table.lastSeen", className: undefined },
  { sort: ProjectSort.Created, label: "created", className: undefined },
] as const;

export function ProjectsTable({ orgId, projects }: { orgId: number; projects: ProjectRecord[] }) {
  const translate = useTranslations("projects");
  const summaries = useListProjectSummaries(orgId, {
    query: { refetchInterval: SUMMARY_POLL_MS },
  });
  const byId = new Map((summaries.data?.data ?? []).map((s) => [s.projectId, s]));
  const platformLabel = usePlatformLabel();
  const [order, setOrder] = useState(DEFAULT_ORDER);
  const rows = sortProjects(projects, byId, platformLabel, order);

  return (
    <div className="flex flex-col gap-2">
      {/* Only a failed first load: a failed refresh keeps the figures already shown. */}
      {summaries.isLoadingError ? (
        <p className="text-xs text-muted-foreground">{translate("table.statsError")}</p>
      ) : null}
      <div className="rounded-lg border border-border bg-card">
        <Table>
          <TableHeader>
            <TableRow>
              {COLUMNS.map((column) => (
                <SortableTableHead
                  key={column.sort}
                  className={column.className}
                  direction={order.sort === column.sort ? order.direction : null}
                  onSort={() => setOrder(toNextOrder(order, column.sort))}
                >
                  {translate(column.label)}
                </SortableTableHead>
              ))}
            </TableRow>
          </TableHeader>
          <TableBody>
            {rows.map((project) => (
              <ProjectRow
                key={project.id}
                project={project}
                summary={byId.get(project.id)}
                summaries={summaries}
              />
            ))}
          </TableBody>
        </Table>
      </div>
    </div>
  );
}

function ProjectRow({
  project,
  summary,
  summaries,
}: {
  project: ProjectRecord;
  summary: ProjectSummary | undefined;
  summaries: Summaries;
}) {
  const router = useRouter();
  const format = useFormatter();
  const platformLabel = usePlatformLabel();
  const href = projectDetailPath(project.publicId);

  // A click on the name link navigates by itself; only clicks elsewhere on the row are routed here. A
  // click that ends a text selection only selects. A modified click opens a new tab as a link would.
  function openProject(event: MouseEvent<HTMLTableRowElement>) {
    if ((event.target as HTMLElement).closest("a") || window.getSelection()?.toString()) {
      return;
    }
    if (event.metaKey || event.ctrlKey) {
      window.open(href, "_blank", "noopener");
      return;
    }
    router.push(href);
  }

  return (
    <TableRow className="cursor-pointer" onClick={openProject}>
      <TableCell className="font-medium">
        <Link href={href} className="text-foreground hover:underline">
          {project.name}
        </Link>
      </TableCell>
      <TableCell className="text-muted-foreground">{platformLabel(project.platform)}</TableCell>
      <TableCell className="text-right tabular-nums">
        <SummaryValue summaries={summaries} value={summary?.unresolvedIssues.toString()} />
      </TableCell>
      <TableCell className="text-muted-foreground">
        <LastSeen summaries={summaries} summary={summary} />
      </TableCell>
      <TableCell className="text-muted-foreground">
        {format.dateTime(new Date(project.createdAt), DATE_FORMAT)}
      </TableCell>
    </TableRow>
  );
}

// Relative for the last week, then the same locale date the Created column shows.
function LastSeen({
  summaries,
  summary,
}: {
  summaries: Summaries;
  summary: ProjectSummary | undefined;
}) {
  const translate = useTranslations("projects");
  const format = useFormatter();
  if (summary && summary.lastSeen === null) {
    return <>{translate("table.noEvents")}</>;
  }
  const lastSeen = summary?.lastSeen;
  const value = !lastSeen
    ? undefined
    : daysSince(lastSeen) < 7
      ? formatRelativeTime(lastSeen)
      : format.dateTime(new Date(lastSeen), DATE_FORMAT);
  return <SummaryValue summaries={summaries} value={value} />;
}

// A figure from the summaries call: a skeleton while it loads, nothing when it failed (the table says
// so once, above it) or when a project created since the call has no row yet.
function SummaryValue({ summaries, value }: { summaries: Summaries; value: string | undefined }) {
  if (summaries.isPending) {
    return <Skeleton className="inline-block h-4 w-8 align-middle" />;
  }
  return <>{value ?? ""}</>;
}
