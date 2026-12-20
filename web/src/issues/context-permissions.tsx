"use client";

// The permissions an app context carries (sentry-android sends each as a permissions.<name> member, granted
// or not_granted), shown as one list of names with a granted or denied dot rather than as key/value rows.

import { useTranslations } from "next-intl";
import { lookUpCodeKey } from "@/src/lib/api-errors";

const PREFIX = "permissions.";

type Permission = { key: string; name: string; value: string };

/** A context's members split into its permissions, each named by the part after its last dot, and the rest. */
export function toPermissions(members: Record<string, string>): {
  permissions: Permission[];
  rest: Record<string, string>;
} {
  const permissions: Permission[] = [];
  const rest: Record<string, string> = {};
  for (const [key, value] of Object.entries(members)) {
    if (key.startsWith(PREFIX) && key.length > PREFIX.length) {
      permissions.push({ key, name: key.slice(key.lastIndexOf(".") + 1) || key, value });
    } else {
      rest[key] = value;
    }
  }
  return { permissions, rest };
}

const DOTS: Record<string, string> = { granted: "bg-success", not_granted: "bg-error" };

export function ContextPermissions({ permissions }: { permissions: Permission[] }) {
  const translate = useTranslations("issues.event");
  return (
    <div className="mt-2">
      <div className="mb-1 text-muted-foreground">{translate("permissions")}</div>
      <ul className="grid gap-x-4 gap-y-0.5 sm:grid-cols-2 lg:grid-cols-3">
        {permissions.map(({ key, name, value }) => {
          // An own key only: the value is the app's, and a name such as toString must not find Object's.
          const dot = lookUpCodeKey(DOTS, value);
          return (
            <li key={key} className="flex min-w-0 items-center gap-1.5" title={`${key}: ${value}`}>
              <span
                aria-hidden="true"
                className={`size-2 shrink-0 rounded-full ${dot ?? "bg-muted-foreground"}`}
              />
              <span className="font-mono text-foreground [overflow-wrap:anywhere]">{name}</span>
              {dot ? (
                <span className="sr-only">
                  {translate(value === "granted" ? "permissionGranted" : "permissionDenied")}
                </span>
              ) : (
                <span className="text-muted-foreground">{value}</span>
              )}
            </li>
          );
        })}
      </ul>
    </div>
  );
}
