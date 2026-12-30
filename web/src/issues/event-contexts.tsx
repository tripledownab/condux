"use client";

// The contexts and extra data of one sampled event, as the SDK sent them: Sentry's own contexts (app,
// device, os) and any the app named, each a list of its members, then the event's extra. A scope context
// in the shape the SDKs send is a line of its own instead (scope-context.tsx).

import { useTranslations } from "next-intl";
import type { ReactNode } from "react";
import { ContextPermissions, toPermissions } from "./context-permissions";
import type { ParsedEvent } from "./event-payload";
import { SCOPE_CONTEXT, ScopeContextLine, toScopeEnd } from "./scope-context";

export function EventContexts({ event }: { event: ParsedEvent }) {
  const translate = useTranslations("issues.event");
  const scopeEnd = toScopeEnd(event.contextDetails);
  const contexts = Object.entries(event.contextDetails).filter(
    ([name]) => !(scopeEnd && name === SCOPE_CONTEXT),
  );
  const extra = Object.entries(event.extra);
  if (!scopeEnd && contexts.length === 0 && extra.length === 0) {
    return null;
  }

  return (
    <div className="flex flex-col gap-3">
      {scopeEnd ? <ScopeContextLine end={scopeEnd} /> : null}
      {contexts.length > 0 ? (
        <section>
          <h4 className="text-xs font-medium uppercase text-muted-foreground">
            {translate("contexts")}
          </h4>
          <div className="mt-2 grid gap-3 sm:grid-cols-2">
            {contexts.map(([name, members]) => (
              <Context key={name} name={name} members={members} />
            ))}
          </div>
        </section>
      ) : null}
      {extra.length > 0 ? (
        <section>
          <h4 className="text-xs font-medium uppercase text-muted-foreground">
            {translate("extra")}
          </h4>
          <div className="mt-2">
            <Members members={event.extra} />
          </div>
        </section>
      ) : null}
    </div>
  );
}

// A context with permissions takes the panel's full width, so its list of them can run in columns.
function Context({ name, members }: { name: string; members: Record<string, string> }) {
  const { permissions, rest } = toPermissions(members);
  return (
    <Members title={name} members={rest} wide={permissions.length > 0}>
      {permissions.length > 0 ? <ContextPermissions permissions={permissions} /> : null}
    </Members>
  );
}

function Members({
  title,
  members,
  wide = false,
  children,
}: {
  title?: string;
  members: Record<string, string>;
  wide?: boolean;
  children?: ReactNode;
}) {
  return (
    <div
      className={`min-w-0 rounded border border-border p-2 text-xs ${wide ? "sm:col-span-2" : ""}`}
    >
      {title ? <div className="mb-1 font-medium text-foreground">{title}</div> : null}
      {/* The value keeps at least 8rem (or half the card), so a long key wraps beside it rather than
          squeezing it to a sliver, and each breaks only where a word does not fit its line. */}
      <dl className="grid grid-cols-[minmax(0,auto)_minmax(min(8rem,50%),1fr)] gap-x-3 gap-y-0.5">
        {Object.entries(members).map(([key, value]) => (
          <div key={key} className="contents">
            <dt className="text-muted-foreground [overflow-wrap:anywhere]">{key}</dt>
            <dd className="font-mono text-foreground [overflow-wrap:anywhere]">{value}</dd>
          </div>
        ))}
      </dl>
      {children}
    </div>
  );
}
