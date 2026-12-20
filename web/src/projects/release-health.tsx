"use client";

// Release health on the project's Releases tab (ADR-0056): each release's sessions and crash-free rates per
// environment, from the Sentry SDKs' session tracking. The numbers and their definitions come from the
// server; this only lays them out.

import { useFormatter, useTranslations } from "next-intl";
import { useState } from "react";
import { useListReleaseHealth } from "@/src/api/generated/condux";
import type { ReleaseHealthRow } from "@/src/api/generated/model";
import { Combobox } from "@/src/components/ui/combobox";
import { Skeleton } from "@/src/components/ui/skeleton";
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
} from "@/src/components/ui/table";

// The windows offered, in days; the server accepts 1 to 90 and defaults to 14.
const WINDOWS = [7, 14, 30, 90] as const;

export function ReleaseHealth({ projectId }: { projectId: number }) {
  const translate = useTranslations("settings.releaseHealth");
  const tCommon = useTranslations("common");
  const [days, setDays] = useState<number>(14);
  const health = useListReleaseHealth(projectId, { days });
  // Only a 200 carries rows. A failed refetch keeps the last answer in data, so a failure is checked
  // first rather than showing that answer as current.
  const result = !health.isError && health.data?.status === 200 ? health.data.data : null;

  return (
    <section>
      <div className="flex flex-wrap items-end justify-between gap-3">
        <div>
          <h2 className="font-heading text-lg font-semibold text-foreground">
            {translate("title")}
          </h2>
          <p className="mt-1 text-sm text-muted-foreground">{translate("description")}</p>
        </div>
        <Combobox
          value={String(days)}
          onValueChange={(value) => setDays(Number(value))}
          options={WINDOWS.map((window) => ({
            value: String(window),
            label: translate("window", { days: window }),
          }))}
          aria-label={translate("windowLabel")}
          className="w-40"
          searchPlaceholder={tCommon("comboboxSearch")}
          emptyText={tCommon("comboboxEmpty")}
        />
      </div>
      <div className="mt-4">
        {health.isPending ? (
          <Skeleton className="h-24 w-full" />
        ) : result === null ? (
          <p className="text-sm text-error">{translate("loadError")}</p>
        ) : result.releases.length === 0 ? (
          <p className="text-xs text-muted-foreground">{translate("empty", { days })}</p>
        ) : (
          <>
            <HealthTable rows={result.releases} />
            {result.truncated ? (
              <p className="mt-2 text-xs text-muted-foreground">{translate("truncated")}</p>
            ) : null}
          </>
        )}
      </div>
    </section>
  );
}

function HealthTable({ rows }: { rows: ReleaseHealthRow[] }) {
  const translate = useTranslations("settings.releaseHealth");
  const format = useFormatter();
  // A rate the server could not compute reads as such, never as 100%. Users are counted only from
  // sessions that carry a user id (the SDK's distinct id), so a release can have sessions and still
  // no user rate.
  const rate = (value: number | null, none: "noRate" | "noUserRate") =>
    value === null
      ? translate(none)
      : format.number(value, { style: "percent", maximumFractionDigits: 2 });
  const count = (value: number) => format.number(value);

  return (
    <Table>
      <TableHeader>
        <TableRow>
          <TableHead>{translate("release")}</TableHead>
          <TableHead>{translate("environment")}</TableHead>
          <TableHead className="text-right">{translate("sessions")}</TableHead>
          <TableHead className="text-right">{translate("crashFreeSessions")}</TableHead>
          <TableHead className="text-right">{translate("crashFreeUsers")}</TableHead>
          <TableHead className="text-right">{translate("crashed")}</TableHead>
          <TableHead className="text-right">{translate("abnormal")}</TableHead>
          <TableHead className="text-right">{translate("errored")}</TableHead>
          <TableHead className="text-right">{translate("lastSeen")}</TableHead>
        </TableRow>
      </TableHeader>
      <TableBody>
        {rows.map((row) => (
          <TableRow key={`${row.release}\u0000${row.environment}`}>
            <TableCell className="font-medium text-foreground">{row.release}</TableCell>
            <TableCell className="text-muted-foreground">
              {row.environment || translate("noEnvironment")}
            </TableCell>
            <TableCell className="text-right tabular-nums">{count(row.sessions)}</TableCell>
            <TableCell className="text-right tabular-nums">
              {rate(row.crashFreeSessions, "noRate")}
            </TableCell>
            <TableCell className="text-right tabular-nums">
              {rate(row.crashFreeUsers, "noUserRate")}
            </TableCell>
            <TableCell className="text-right tabular-nums">{count(row.crashed)}</TableCell>
            <TableCell className="text-right tabular-nums">{count(row.abnormal)}</TableCell>
            <TableCell className="text-right tabular-nums">{count(row.erroredOnly)}</TableCell>
            <TableCell className="text-right text-muted-foreground">
              {format.dateTime(new Date(row.lastSeen), {
                month: "short",
                day: "numeric",
                hour: "2-digit",
                minute: "2-digit",
              })}
            </TableCell>
          </TableRow>
        ))}
      </TableBody>
    </Table>
  );
}
