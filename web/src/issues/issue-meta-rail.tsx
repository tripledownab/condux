"use client";

// The issue page's right-rail meta block: events, users, first and last seen, release and assignee,
// label and value side by side so the block stays short and the triage actions above stay in view.

import { useTranslations } from "next-intl";
import type { IssueSummary } from "@/src/api/generated/model";
import { formatRelativeTime } from "@/src/lib/time";

// The right rail's impact block (layout 30): events, distinct users (from the sampled events, so a
// floor not a total), first and last seen.
export function IssueMetaRail({
  issue,
  users,
  assigneeEmail,
}: {
  issue: IssueSummary;
  users: number;
  assigneeEmail: string | null;
}) {
  const translate = useTranslations("issues.detail");
  // Bare on the rail's own tint; the rail's left border is chrome enough.
  return (
    <section>
      <dl className="grid grid-cols-2 gap-y-2 text-sm">
        <dt className="text-xs uppercase text-muted-foreground">{translate("events")}</dt>
        <dd className="text-right font-medium text-foreground">{issue.eventCount}</dd>
        <dt className="text-xs uppercase text-muted-foreground">{translate("users")}</dt>
        <dd className="text-right font-medium text-foreground">{users}</dd>
        <dt className="text-xs uppercase text-muted-foreground">{translate("firstSeen")}</dt>
        <dd className="text-right text-foreground">{formatRelativeTime(issue.firstSeen)}</dd>
        {issue.firstRelease ? (
          <>
            <dt className="text-xs uppercase text-muted-foreground">{translate("firstRelease")}</dt>
            <dd
              className="min-w-0 truncate text-right font-mono text-foreground"
              title={issue.firstRelease}
            >
              {issue.firstRelease}
            </dd>
          </>
        ) : null}
        <dt className="text-xs uppercase text-muted-foreground">{translate("lastSeen")}</dt>
        <dd className="text-right text-foreground">{formatRelativeTime(issue.lastSeen)}</dd>
        <dt className="text-xs uppercase text-muted-foreground">{translate("assignee")}</dt>
        <dd className="min-w-0 truncate text-right text-foreground">
          {assigneeEmail ?? translate("unassigned")}
        </dd>
      </dl>
    </section>
  );
}
