"use client";

import { RiArrowDownSLine, RiArrowUpSLine, RiExpandUpDownLine } from "@remixicon/react";
import type { ReactNode } from "react";
import { TableHead } from "@/src/components/ui/table";
import { cn } from "@/src/lib/utils";

// A table column header that sorts its table: a button carrying the label and an arrow for the current
// direction, with aria-sort on the header cell so a screen reader announces the order. The table owns
// the order; this only shows it and reports clicks.

export enum SortDirection {
  Asc = "asc",
  Desc = "desc",
}

export function SortableTableHead({
  children,
  direction,
  onSort,
  className,
}: {
  children: ReactNode;
  // The column's direction when the table is sorted by it, else null.
  direction: SortDirection | null;
  onSort: () => void;
  className?: string;
}) {
  const ariaSort =
    direction === null ? "none" : direction === SortDirection.Asc ? "ascending" : "descending";
  const Icon =
    direction === null
      ? RiExpandUpDownLine
      : direction === SortDirection.Asc
        ? RiArrowUpSLine
        : RiArrowDownSLine;
  return (
    <TableHead aria-sort={ariaSort} className={className}>
      <button
        type="button"
        onClick={onSort}
        className={cn(
          "inline-flex items-center gap-1 hover:text-foreground",
          direction === null ? "text-muted-foreground" : "text-foreground",
        )}
      >
        {children}
        <Icon aria-hidden className="size-3.5" />
      </button>
    </TableHead>
  );
}
