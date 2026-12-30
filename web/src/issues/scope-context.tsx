"use client";

// The condux_scope context, which an SDK adds to an event captured after the request that started the
// work had ended (sdks/conformance/scope-context.tsv pins its name and keys), shown as one plain line
// rather than a card of raw values.

import { useTranslations } from "next-intl";
import { formatDuration } from "@/src/lib/time";

export const SCOPE_CONTEXT = "condux_scope";

type ScopeEnd = { endedMsAgo: number; scopeId: string };

/**
 * The scope context read from an event's contexts, or null when the event has none or it is not exactly
 * the two members the SDKs send, in their shape. The sender chooses them, and the line shows nothing else,
 * so anything else stays a card of raw values.
 */
export function toScopeEnd(contexts: Record<string, Record<string, string>>): ScopeEnd | null {
  const members = Object.hasOwn(contexts, SCOPE_CONTEXT) ? contexts[SCOPE_CONTEXT] : undefined;
  if (members === undefined || Object.keys(members).length !== 2) {
    return null;
  }
  const ended = members.ended_ms_ago;
  const scopeId = members.scope_id;
  if (ended === undefined || scopeId === undefined || !/^\d{1,15}$/.test(ended)) {
    return null;
  }
  return /^[0-9a-f]{16}$/.test(scopeId) ? { endedMsAgo: Number(ended), scopeId } : null;
}

export function ScopeContextLine({ end }: { end: ScopeEnd }) {
  const translate = useTranslations("issues.event");
  return (
    <p className="text-xs text-muted-foreground">
      {translate("scopeEnded", { duration: formatDuration(end.endedMsAgo) })}{" "}
      <span className="font-mono">{translate("scopeId", { scopeId: end.scopeId })}</span>
    </p>
  );
}
