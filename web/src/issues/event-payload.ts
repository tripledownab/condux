// Parses the stored event payload (the backend's normalized Event, PascalCase JSON) into the typed
// shape the detail view renders. Tolerant by design: a missing field stays undefined/empty and an
// unparsable payload returns null, so the card falls back to the raw JSON view instead of breaking.

export type ParsedFrame = {
  filename?: string;
  absPath?: string;
  function?: string;
  instructionAddr?: string;
  lineno: number;
  inApp: boolean;
  // Native symbolication marks a frame the compiler inlined into the one that called it.
  inlined: boolean;
  contextLine?: string;
  contextBefore: string[];
  contextAfter: string[];
  vars: Record<string, string>;
};

export type ParsedException = {
  type?: string;
  value?: string;
  handled?: boolean;
  frames: ParsedFrame[];
};

export type ParsedBreadcrumb = {
  timestampUnixMs: number;
  category?: string;
  message?: string;
  level: number;
  data: Record<string, string>;
};

export type ParsedEvent = {
  exceptions: ParsedException[];
  breadcrumbs: ParsedBreadcrumb[];
  tags: Record<string, string>;
  contexts: Record<string, string>;
  // Every context the SDK sent, by name, each member as text; `contexts` is the facet form of a few.
  contextDetails: Record<string, Record<string, string>>;
  extra: Record<string, string>;
  modules: Record<string, string>;
  user?: { id?: string; username?: string };
  userKey: string;
  request?: { url?: string; method?: string };
  release?: string;
  environment?: string;
  serverName?: string;
  transaction?: string;
  dist?: string;
  traceId?: string;
  sdkName?: string;
  sdkVersion?: string;
};

// The newest exception is the one that crashed (mirrors the backend's primary-exception rule); its
// unhandled flag is the issue's "unhandled" badge.
export function primaryException(event: ParsedEvent): ParsedException | undefined {
  return event.exceptions.at(-1);
}

export function parseEventPayload(payload: string): ParsedEvent | null {
  let raw: unknown;
  try {
    raw = JSON.parse(payload);
  } catch {
    return null;
  }
  if (typeof raw !== "object" || raw === null) {
    return null;
  }

  // biome-ignore lint/suspicious/noExplicitAny: the payload is validated field by field below.
  const root = raw as any;
  return {
    exceptions: asArray(root.Exceptions).map((ex) => ({
      type: asString(ex?.Type),
      value: asString(ex?.Value),
      handled: typeof ex?.Handled === "boolean" ? ex.Handled : undefined,
      frames: asArray(ex?.Stacktrace?.Frames).map((frame) => ({
        filename: asString(frame?.Filename),
        absPath: asString(frame?.AbsPath),
        function: asString(frame?.Function),
        instructionAddr: asString(frame?.InstructionAddr),
        lineno: typeof frame?.Lineno === "number" ? frame.Lineno : 0,
        inApp: frame?.InApp === true,
        inlined: frame?.Inlined === true,
        contextLine: asString(frame?.ContextLine),
        contextBefore: asArray(frame?.ContextBefore).filter(
          (line): line is string => typeof line === "string",
        ),
        contextAfter: asArray(frame?.ContextAfter).filter(
          (line): line is string => typeof line === "string",
        ),
        vars: asStringMap(frame?.Vars),
      })),
    })),
    breadcrumbs: asArray(root.Breadcrumbs).map((crumb) => ({
      timestampUnixMs: asTimestampMs(crumb?.TimestampUnixMs),
      category: asString(crumb?.Category),
      message: asString(crumb?.Message),
      level: typeof crumb?.Level === "number" ? crumb.Level : 0,
      data: asStringMap(crumb?.Data),
    })),
    tags: asStringMap(root.Tags),
    contexts: asStringMap(root.Contexts),
    contextDetails: asContextDetails(root.ContextDetails),
    extra: asStringMap(root.Extra),
    modules: asStringMap(root.Modules),
    user:
      typeof root.User === "object" && root.User !== null
        ? { id: asString(root.User.Id), username: asString(root.User.Username) }
        : undefined,
    userKey: asString(root.UserKey) ?? "",
    request:
      typeof root.Request === "object" && root.Request !== null
        ? { url: asString(root.Request.Url), method: asString(root.Request.Method) }
        : undefined,
    release: asString(root.Release),
    environment: asString(root.Environment),
    serverName: asString(root.ServerName),
    transaction: asString(root.Transaction),
    dist: asString(root.Dist),
    traceId: asString(root.TraceId),
    sdkName: asString(root.SdkName),
    sdkVersion: asString(root.SdkVersion),
  };
}

// What a stack row shows for a frame: the parts it has, with "?" only when it has neither. An
// unsymbolicated native frame (an obfuscated Flutter build, for one) has no function or filename but
// does have the address it was executing, and a frame marking an async gap has just an abs_path. The
// line number rides on the location, since beside a bare function it would read as that function's line.
// The address is shown as the SDK sent it: placing it inside its image is the server's grouping rule, and
// is not restated here.
export function toFrameLabels(frame: ParsedFrame): { name?: string; location?: string } {
  const name = frame.function ?? frame.instructionAddr;
  const place = frame.filename ?? frame.absPath;
  const location = place && frame.lineno > 0 ? `${place}:${frame.lineno}` : place;
  return name === undefined && location === undefined ? { name: "?" } : { name, location };
}

function asString(value: unknown): string | undefined {
  return typeof value === "string" && value.length > 0 ? value : undefined;
}

// A breadcrumb timestamp is written by whoever sent the event and rides inside the payload blob, so
// it reaches here as a raw number. Past the ECMAScript Date range, new Date(ms).toISOString() throws
// a RangeError during render, and this parser's whole contract is that a bad payload degrades to the
// raw JSON view rather than breaking the page. Ingest refuses these now, so this covers the events
// stored before it did. 0 is the value the render already treats as "no timestamp".
const MAX_DATE_MS = 8.64e15;

function asTimestampMs(value: unknown): number {
  // The comparison carries the whole check: NaN and the infinities fail it too, and no explicit test
  // for them would ever run anyway, since JSON has no way to spell either one.
  return typeof value === "number" && Math.abs(value) <= MAX_DATE_MS ? value : 0;
}

// biome-ignore lint/suspicious/noExplicitAny: each element is narrowed field by field at the read site.
function asArray(value: unknown): any[] {
  return Array.isArray(value) ? value : [];
}

function asStringMap(value: unknown): Record<string, string> {
  if (typeof value !== "object" || value === null || Array.isArray(value)) {
    return {};
  }
  const map: Record<string, string> = {};
  for (const [key, entry] of Object.entries(value)) {
    if (typeof entry === "string") {
      map[key] = entry;
    }
  }
  return map;
}

// Events stored before contexts were kept have none, and a context with no text member is dropped.
function asContextDetails(value: unknown): Record<string, Record<string, string>> {
  if (typeof value !== "object" || value === null || Array.isArray(value)) {
    return {};
  }
  const details: Record<string, Record<string, string>> = {};
  for (const [name, members] of Object.entries(value)) {
    const map = asStringMap(members);
    if (Object.keys(map).length > 0) {
      details[name] = map;
    }
  }
  return details;
}

// Whether an event has anything for the evidence block (stack frames, breadcrumbs, contexts or extra);
// callers skip the block entirely when there is nothing, so no empty spacing renders.
export function hasEvidence(event: ParsedEvent): boolean {
  const primary = primaryException(event);
  return (
    (primary?.frames.length ?? 0) > 0 ||
    event.breadcrumbs.length > 0 ||
    Object.keys(event.contextDetails).length > 0 ||
    Object.keys(event.extra).length > 0
  );
}
