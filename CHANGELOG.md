# Changelog

Written for the people who run Condux, not for us. Each `## <version>` section becomes the commit
message and the release notes on the public mirror verbatim, so write it as something a stranger reads
with no other context, and keep production specifics, internal reasoning and commercial detail out of it.

Because this file is tracked, the text is reviewed in a pull request like any other change rather than
being typed into a release box at the moment everyone wants the release out.

## 0.8.0
**Five things want your attention before you upgrade.** The backend images no longer contain a shell,
so anything that runs a command inside them stops working. Every third party image in the Compose files
is now pinned to a digest, so the first `up` after upgrading can pull and restart Postgres, ClickHouse,
Redpanda, Valkey and the edge even though their versions are unchanged: it does wherever the host holds
an older build of the same release. OpenTelemetry 1.21 changed how the .NET thread pool queue length
is exported, so a Prometheus pipeline that showed `dotnet_thread_pool_queue_length_total` now shows
`dotnet_thread_pool_queue_length`: move any dashboard or alert on the old name. An event an SDK sends
twice within an hour is now stored and counted once, so event counts for mobile apps can drop. And two
ClickHouse migrations and one Postgres migration run on upgrade.

### Release health

Sentry SDKs send session updates in their envelopes by default. The relay used to drop them. It now
reads up to 100 session items per envelope and rolls them up per project, release, environment and
hour, so Condux can say whether a release started and what share of its sessions crashed. Sessions are
never charged to your monthly event allowance.

Each project's Releases tab shows a table per release and environment over a window of 7 to 90 days:
sessions, crash free sessions and users, crashed, abnormal and errored sessions and the last session.
A rate that cannot be computed reads as no sessions or no user ids, never as 100%. The same figures come
from `GET /api/projects/<id>/release-health` (1 to 90 days, 14 by default, optionally one release) and
the read only MCP tool `list_release_health`.

A crashed session counts once even when the SDK sends it again. sentry-android sends a crash as the
process dies and again from its cache on the next launch. Both copies used to count. A session's
crashed, abnormal and unhandled outcomes are now counted by its session id. A crash stored before you
upgrade and sent again after it can still count twice.

### Android stack traces deobfuscated from R8 mappings

Upload a build's `mapping.txt`, plain or gzipped, to `POST /api/proguard-mappings` with a release token,
naming the `release` its events carry and, where you have them, its `dist` or the mapping's ProGuard
UUID. Java frames are retraced by R8's own rules wherever events are read (the issue page, the events
table, MCP and both fix paths) and in the consumer before grouping, so an issue survives R8 renaming
classes between builds. The stored
event stays as sent. Mappings need object storage, count against your organisation's upload quota and
expire with your other uploads. The Developer guide's Flutter entry has the CI step.

### An event sent twice is stored once

Sentry SDKs deliver at least once. A crash cached on a device is sent again on the next launch, while a
send whose answer was lost is retried under the same id. The consumer now remembers each project's event
ids for an hour and files a repeat nowhere, so it raises no alert, starts no fix and adds nothing to the
counts. The memory is per process and bounded, so a restart or a full cache lets a repeat through as
before. It never drops a new event. An event id that is not a UUID is replaced with a new one, as
Sentry does.

### More of each event on the issue page

Every Sentry context an event carries is now kept, including an app's own contexts and Sentry's app
context. The issue page and MCP show them. Android permissions show as a list of names with a dot
for granted or denied. The device facet reads the model rather than the device name, which sentry-dart
sets to the host name, so a Flutter app's Android devices no longer all read as `localhost`. The device
name is no longer stored.

### Projects overview

The Projects page is a table you can sort by any column: name, platform, unresolved issues, last event
and created. A click anywhere on a row opens the project. The figures come from
`GET /api/orgs/<id>/projects/summaries`.

### Ingest keeps going through store trouble

A row ClickHouse cannot read is skipped and counted instead of failing its batch, which used to stall
every later event write until the consumer restarted. While ClickHouse cannot take a batch at all, the
consumer pauses and retries every 5 seconds instead of buffering in memory, so the backlog waits on the
broker and nothing is lost to a restart. It keeps polling the broker meanwhile, so it stays in its
consumer group however long the outage lasts.

The production overlay passes `CONDUX_CONSUMER_HEARTBEAT_URL` from `.env.prod` to the consumer. Set it to
a push monitor's URL and the consumer pings it at most once a minute while it drains. A stopped drain, a
hold or a dead process stops the pings, which a relay or control plane probe cannot see.

### The fix agent's own traces

Set `CONDUX_AGENT_TRACES_DSN` to a project's DSN and the conductor exports its own agent run, model call
and tool spans there, named by the OpenTelemetry GenAI conventions. A span carries the operation,
provider, model, tool name and on failure an error type, never a prompt, a file, a tool result or an
exception message. Off by default.

### Security and images

- The .NET runtime is 10.0.16, which fixes a denial of service in `System.Text.Json` (CVE-2026-128145).
  The relay parses every ingest payload with it, so upgrade soon if your relay takes events from the
  internet.
- The relay, control plane, consumer, conductor and runner images are Microsoft's chiseled images. They
  contain no shell, package manager or OS tools such as `login`, so a vulnerability in one of those does
  not reach them. Read a container's environment with `docker inspect` rather than `docker exec`.
- Every third party image in the Compose files names its release and a digest. A host keeps the copy of a
  tag it pulled first, so an upstream rebuild of the same release to ship a security fix never reached a
  running deployment. With the digest in the file, a rebuild arrives as a change to it.
- The web image and the symbolizer take their distribution's security updates at build time.
- Production overlay only: the edge requests P-384 certificate keys and uses Let's Encrypt alone, with
  no fallback issuer.
- Dependency updates include Next.js 16.4.5, DOMPurify 3.5.0, OpenTelemetry 1.21 and RustFS 1.0.3.

## 0.7.0
**Five things want your attention before you upgrade.** If you run the production Compose overlay, its
network now has IPv6 and an existing network cannot gain it in place. If a proxy sits in front of the
relay, set `CONDUX_TRUSTED_PROXIES`. The suggested mappings endpoint returns an object instead of an
array. Postgres migrations are now applied from a ledger. And the overlay caps Redpanda at a memory
budget inside a 7 GB container limit.

### AI agent failures from OpenTelemetry traces

The relay accepts OTLP traces at `POST /api/<project>/v1/traces`, in both OTLP/HTTP encodings and with the
same key, limits and error format as the logs endpoint. A span that ended in an error becomes an issue; a
span that did not is answered and dropped without touching your monthly event allowance. A failure sets
the error status on its own span and on the agent span above it, so when both arrive in one export only
the deepest failed span is reported, once.

Issues are keyed on the error type, the operation and the tool, model or agent, never on the error text.
A failed model call is filed as a warning and any other failed span as an error, so a rate limit at your
provider does not start an automatic fix. Of a span's attributes only a fixed list that names the
operation becomes tags (model, provider, agent, tool, error type and the like). Prompts, completions,
system instructions and tool arguments are dropped on arrival, and the error message is scrubbed like
any other. The issue page shows an agent block with what failed, and the Developer guide has an
OpenTelemetry entry. We ran the OpenAI Agents SDK, the OpenAI client and the MCP Python SDK with their
OpenTelemetry instrumentations and test against what they sent.

The agent is named from the nearest agent run above a failure in the same export, failed or not. The
OpenTelemetry contrib OpenAI Agents instrumentation puts a placeholder agent name on every tool and model
span, so a run that arrives in a later export leaves the placeholder on the failure. A failed agent run is keyed on its agent
and not on the model it asked for. Traces are not stored and nothing is kept between exports.

### Automatic fixes need something to start from

With auto fix on, a new or regressed error starts a run only when one of its in app frames resolves to a
repository relative path. A failed agent span usually has none, a library's frames are not the app's and
an absolute build path needs a code mapping, so such an error gets an issue and no run, and the
reserved allowance is handed back. Suggest fix by hand is unchanged. The check runs after
symbolication, which can turn a bundled frame into a source path.

### The relay reads bodies within a shared budget

Both ingest endpoints read each body under a budget of bytes held at once, divided between organisations
and, within one, between client addresses. A sender over its share gets `429` with `Retry-After`, and a
body that stops arriving is cut off. Source map and native debug file uploads read under a similar budget
and a minimum data rate. The `condux-sourcemaps` command retries a `429` or a `5xx`.

**If a proxy sits in front of the relay, set `CONDUX_TRUSTED_PROXIES` to the proxy's address range.** The
client address is the last `X-Forwarded-For` entry, and only from a peer in that list, which is empty by
default and so trusts no one. Without it every client counts as the proxy, and one organisation's share
is the whole of what its clients get. The production overlay trusts Docker's default address pools and
the Helm chart exposes `relay.trustedProxies`.

A body that is not the encoding it says it is, JSON that parses but cannot be read, and OTLP bodies the
decoder cannot read now answer `400` where they answered `500`. A body past the size cap is answered in
each endpoint's own format. The relay no longer decodes `Content-Encoding: br`: such a body is left
undecoded and refused, and `gzip` and `deflate` are unchanged.

### A NUL character no longer fails a write

Postgres refuses `U+0000` in text and in `jsonb`, and it is valid JSON, so an event carrying one could
slow the consumer's drain. An event is now kept with the character replaced by `U+FFFD`, and so is the text
a fix run or a runner report writes. A control plane request carrying one is refused with
`400 text_not_storable`, including on `/api/mcp`.

### Postgres migrations apply from a ledger

Every migration used to run on every deploy, so each had to be safe to repeat and each paid for it. The
runner now records each file it applies with a hash of its SQL in `condux_migrations`, and an unchanged
database runs nothing. New files that sort after every recorded one run alone. Anything else, such as an
edited file or a new one sorting between recorded ones, replays every file from the first, as before, and
a replay that fails part way is replayed again by the next run. **The first run after you upgrade finds no
ledger and replays everything once.** Deploys also build, pull and migrate before they swap any service,
so a failed migration leaves the previous release serving.

If you use the Helm chart, the migrations job now accepts `GSS Encryption Mode` in your connection string
(`Disable`, `Prefer` or `Require`) and hands it to `psql`. It used to fail on it. It still fails on a
security setting it cannot translate, such as `SSL Negotiation` or `Require Auth`, instead of dropping it
and connecting with `sslmode=prefer`.

### Linear tickets

**Opt in.** Set `CONDUX_LINEAR_CLIENT_ID`, `CONDUX_LINEAR_CLIENT_SECRET` and
`CONDUX_LINEAR_OAUTH_REDIRECT_URI` (and `CONDUX_SECRET_KEY`, which seals the grant) and a project can open
Linear issues from its Condux issues, by hand or when a new error arrives, with labels. Unset, the
routes answer `404` and the dashboard shows nothing. The callback points at the API, not the dashboard.
**Setting only some of the three stops the control plane at startup**, and so does setting them without
`CONDUX_SECRET_KEY`. With Helm, use `linear.enabled`, `linear.clientId`, `linear.clientSecret` and
`linear.oauthRedirectUri`.

### Alerts for new dependency advisories

A dependency advisory GitHub raises on a linked repository fires the project's alert rules that subscribe
to the new advisory event, once for each repository, advisory, package and day. **Subscribe the GitHub App
to the Dependabot alert event**, which needs its Dependabot alerts permission. The CVE findings list also
says why it could not be read: no GitHub connection, alerts switched off for the repository, or a missing
permission.

### Flutter on Apple platforms, and obfuscated class names

Upload the DWARF file inside an app's dSYM to `POST /api/debug-files` and an iOS crash resolves to Dart
source. A universal file is stored one architecture per build. The Flutter entry in the Developer guide has
the CI step.

`POST /api/dart-symbol-maps?debugId=` takes the JSON `--save-obfuscation-map` wrote, with the same release
token. A read then restores obfuscated exception types and the names in `Instance of '…'`. Grouping and
the stored title stay obfuscated, so the issue list does too. A map is stored one row per name under the
newest debug file of its debug id and counts toward the organisation's upload quota.

### Source maps and symbolication

A source map is read token by token and not as a JSON document, so a map padded with values it does not
use costs what it weighs. A map's `ignoreList` marks lines that are not the app's. The consumer's automatic fix waits
at most two seconds for symbols, so ingest is never held for long. Symbolication failures and timings are
exported as metrics when you export telemetry.

### Times, and counts that depend on them

An envelope's `sent_at` corrects an event's time by the sender's clock drift, as Sentry does. An issue's
lifecycle is timed by Condux's clock rather than the event's: the new issues badge, "new" and "regressed"
in the weekly summary and an issue's `activated_at` no longer move when an event arrives late. The
weekly summary's volume and top issues count by when Condux received an event. ClickHouse migration `0006`
adds the table and backfills 15 days from the hourly counts once.

### Suggest from errors, frame links and releases

**`GET .../repos/{repoId}/suggested-mappings` returns `{suggestions, outcome}` instead of an array**, and
the outcome says why a list is empty: nothing connected, no frames, no match, ambiguous, already mapped,
conflicting, or unavailable. A frame that already names a repository file proposes the identity rule, a
rule that would send a sampled frame to the wrong file is split down to what the sample supports, and a
frame with two equally good matches proposes nothing.

The links from stack frames to GitHub are now built by the server (`frameLinks` on the issue detail), from
every linked repository's code mappings, and name the commit the event's release was recorded at when
that is a valid commit id. Recording a release, by token or from the dashboard, now trims the version and
commit, refuses a blank version and requires a commit of 7 to 64 hexadecimal digits.

### Smaller changes

- Every `401` carries a `WWW-Authenticate` challenge, naming what was refused.
- The OpenAPI document's only server is the relative `/`, so a client generated from it does not send
  credentials to an `http` address.
- A deployed build reports the product version, not an SDK tag.
- The Conductor's sandbox image, if you set `CONDUX_SANDBOX_IMAGE`, should name a release tag: the daemon
  pulls it once and never again.

### Operations

**Network.** The production overlay sets `enable_ipv6` on its network, so an IPv6 client reaches the edge
with its own address and not the Docker gateway's. An existing network cannot gain IPv6 in place and a
deploy cannot recreate one while the other services hold it, so take the stack down once (never with `-v`)
before the deploy that carries it.

**Memory.** Redpanda is capped at a memory budget inside a container limit with no swap, because it
otherwise budgets every byte it can see. The base file uses 1 GB inside 1280 MB; the production overlay
uses 5600 MB inside 7 GB, so **lower the overlay's `--memory` and limit if your host has less than 8 GB**.
`deploy/check-redpanda-budget.py` refuses a render where the two files differ by anything but that value.

**Object storage.** Optionally give the consumer its own read only key with `CONDUX_S3_READ_ACCESS_KEY`
and `CONDUX_S3_READ_SECRET_KEY`. It is then handed that key instead of the shared one, which can write and
delete. Restrict the key at your provider to `s3:GetObject` and `s3:ListBucket` first. Set both or neither.
With Helm, set `objectStore.readOnlyKey`, `objectStore.readAccessKey` and `objectStore.readSecretKey`.

**Helm ingress.** The ingress now also routes `/openapi` to the control plane, beside `/api` and
`/.well-known/mcp`, so the OpenAPI document is served from the dashboard host. If you use your own ingress
or proxy, route it too.

**Images.** Every third party image is pinned to a release, because a host never resolves a floating tag
again after its first pull, and Dependabot proposes the bumps. The backend images are on .NET 10.0.14 and
the dashboard on Node 22.23.4, each carrying a fix for a Brotli decoder flaw, and the dashboard on Next.js
16.4.1 past its published advisories. Npgsql moved to 10, which tries GSSAPI unless the connection string
says `GSS Encryption Mode=Disable`; the bundled files say it.

### Migrations

Postgres migrations `0065` to `0069` run on upgrade. `0065` adds the lifecycle columns, `0066` the
obfuscation map table, `0067` and `0068` the Linear tables and `0069` the advisory notices. ClickHouse
migration `0006` runs too.

## 0.6.0
**Four things want your attention before you upgrade.** There is a new service, `symbolizer`, and it
needs Docker Engine 28.0 or later under Compose and a new image under Helm. The monthly event allowance
and the new upload quota are counted per organisation, not per project. If you run the base Compose file
on its own, two environment variables were renamed and the old names stop the control plane from
starting. And if you set `CONDUX_S3_*`, the consumer now reads it too, and its credentials now need to
list and delete objects.

### SSO refuses platform administrator addresses

An organisation's identity provider can no longer sign in, or create, an account whose address is on
`CONDUX_PLATFORM_ADMIN_EMAILS`. That list grants the cross tenant admin console, and SSO
speaks only for an organisation. A platform administrator signs in another way. An address on the list
that is not a member of the organisation gets the same answer as any address the organisation has not
invited, so the response says nothing about who is on the list.

Keep the list to the people who need it, and before adding an address, check who holds it.

### Native crashes from Flutter on Android resolve to Dart source

Upload the `.symbols` files from `flutter build --obfuscate --split-debug-info` and Condux shows native
frames as Dart function, file and line, on the issue page, in the events list, in Suggest from errors and
in what the Conductor reads. Inlined calls are expanded and marked. The Developer guide has a Flutter
(Android) entry with a CI step that uploads them.

`POST /api/debug-files` takes one ELF debug file as the raw body, with the same release token that
uploads source maps. The build is read from the file itself, never named by the caller. A file with no
debug information (the stripped `libapp.so` that ships) is refused with `400`, a body over 64 MiB with
`413` and a third upload while two are still being received with `429` and `Retry-After`. It needs object storage
configured, and iOS is not supported yet.

Resolution runs in the new `symbolizer` service. It parses files that anyone holding a release token can
upload, so it holds no credential, opens no connection and sits on a network of its own.

**Compose:** the service is built from `backend/Dockerfile` with the rest. Its network needs **Docker
Engine 28.0 or later**: an older engine refuses to create it, and the stack will not start.

**Helm:** build `backend/Dockerfile --target symbolizer` and push it as `symbolizer` beside your other
images, or that pod will not pull. See the `symbolizer.*` values. Its NetworkPolicy is enforced only
where your network plugin implements it.

Address only native frames, as an obfuscated Flutter build sends them, used to group as `?:?`, merging
unrelated crashes of one exception type. They now group on their offset inside the image they belong to.
**Issues stored before this will not match new events**, so expect new issues for existing native
crashes, and expect an obfuscated crash to open a new issue in a release that shifts its code. The stack
trace shows such a frame by its address rather than `?`.

### JavaScript source maps

Index source maps, the kind with `sections` that Turbopack writes for its runtime and server chunks, now
symbolicate. Suggest from errors derives code mappings from deminified frames, and no longer pairs a
frame that already names a repository file with a different file of the same name.

Server side errors from a Next.js app are deminified too once you use `@condux/nextjs` 0.3.0, which
stamps and uploads the server chunks' maps alongside the client ones. `serverMaps: false` opts out.

### Monthly events and uploads are counted per organisation

The monthly event allowance was counted per project, so an organisation with several projects got that
many allowances. It is now one allowance per organisation, across both ingest paths, and
`X-Condux-Quota-Remaining` reports what the organisation has left. The ingest rate limit stays per
project. **Counting starts from zero in the month you upgrade.**

The Team and Business event allowances are now 500,000 and 5,000,000 a month. Free and Enterprise are
unchanged. The default Conductor compute ceilings changed too, and Settings shows yours.

Source maps and native debug files now share an upload quota per organisation: 1 GiB on Free, 10 GiB on
Team, 50 GiB on Business and no limit on Enterprise. Past it, the oldest uploads across all of the
organisation's projects are removed to make room, so a CI upload never fails on space. Uploads also
expire after the plan's event retention, counted from their last upload, so **an old release stops
being deminified once its maps expire**. Deleting a project now deletes its uploaded objects.

### Object storage changes

**Only affects you if you set `CONDUX_S3_*`.**

The consumer now reads the same `CONDUX_S3_*` settings as the control plane, so an auto fix sees
deminified frames. A partial set of those settings now stops the consumer as well as the control plane.

The control plane now lists and deletes objects in the bucket: to evict, expire and clean up after a
deleted project, and once a day to remove objects under the upload prefixes that no database row names,
once they are older than the longest retention plus 14 days. **Give its credentials list and delete
permission on the bucket, and never point a scratch or restore environment at your live bucket**, since
that sweep cannot tell a database that lost track of an object from one that never knew it.

### Base Compose file: renamed variables and a new dashboard port

**Only affects you if you run `deploy/docker-compose.yml` without the production overlay.**

The bundled object store is now RustFS rather than MinIO. Rename `MINIO_ROOT_USER` and
`MINIO_ROOT_PASSWORD` in `deploy/.env` to `DEV_S3_ACCESS_KEY` and `DEV_S3_SECRET_KEY`, or the control
plane and the consumer refuse to start. Objects stored in `./.data/minio` are not carried over, so upload
your source maps again.

The dashboard's host port moved from 3000 to 3200 in the base file. The bundled edge proxy is
unaffected. If you proxy to the host port yourself, point it at 3200.

### Events with no level are errors, and some payloads are no longer issues

An event that names no level is stored as an error, as the Sentry protocol defines. Some stock SDKs send
none on a captured exception, and those events used to be stored at a level no alert rule or auto fix
could match. **Alert rules and auto fix now fire for them.** The aliases `log` and `critical` and Python
logging numbers are understood, and a transaction defaults to info. The upgrade rewrites issues and alert
rules stored at the old level to error, and the alert rule API now refuses that level with `400`.

A payload whose type is `transaction`, `feedback` or `csp` is accepted and no longer stored as an issue,
and it no longer counts against your allowance.

OpenTelemetry log records now fill in the affected user from `enduser.id`, `user.id` and their siblings,
scrubbed exactly as on the Sentry path, so Users affected is no longer always zero for an OTLP project.

### Event times are bounded

An event was filed under whatever time its sender claimed. A time more than a minute ahead of receipt,
older than your retention, or missing is now filed at receipt. **A device whose clock runs fast, or an
event held offline for longer than retention, now lands at the time Condux received it.**

If you bring your own ClickHouse and it is not set to UTC, stored times were shifted by its offset. New
times are correct whatever its timezone. Times already stored stay shifted.

### A slow Valkey no longer fails ingest

The rate limiter and the monthly quota meter both let ingest through when Valkey is unreachable. A
timeout was not treated as unreachable, so a slow Valkey made ingest fail. And a relay that started while
Valkey was down never came up at all. Both now let ingest through, and the relay starts and reconnects
once Valkey returns.

### The Conductor

**A failed run says why.** Fix runs and dependency bumps carry a `failureReason`, and the dashboard
explains it with a next step. The error text itself is still never returned. Suggest fix is offered
again after a failed or cancelled run.

**One run per issue at a time.** A second request for an issue with a run in progress answers `409
fix_in_progress`, and a second bump for an advisory `409 cve_fix_in_progress`, with the allowance handed
back. The upgrade cancels all but one in progress run per issue, under a brief write lock on that table.

**An administrator can cancel a run nothing is working on**, from the fix detail or beside a bump.
`POST .../fixes/{fixId}/cancel` and `POST .../cve-fixes/{runId}/cancel` answer `409 fix_not_cancellable`
for a run that is executing.

**Runs a restart left in progress are concluded** and their allowance refunded, unless GitHub shows the
run did open its draft pull request, in which case it is recorded as a success. A model or network
timeout now fails the run it belongs to instead of stopping the worker.

**A fix never overwrites a file the run did not read in full.** A file larger than GitHub will return,
or not valid UTF-8, is treated as unreadable.

**The Conductor reads deminified frames**, so a fix for a bundled JavaScript app is scoped to its source
file, often with no code mapping. A code mapping written against a raw bundler path such as
`webpack://_N_E/` stops matching and needs rewriting against the source path.

**Java, Kotlin and Scala frames reach code mappings.** A frame is stored under its package path, so one
mapping adding your source root works, and Suggest from errors proposes it. Before this the Conductor got
no source files for those projects. Grouping is unchanged.

If you run a **customer hosted runner**, update its image: it now stops its work before its lease can
lapse.

### The MCP endpoint checks Origin and publishes a server card

**If you run your own edge proxy instead of the bundled Caddy or the Helm ingress, route
`/.well-known/mcp/*` to the control plane.** `GET /.well-known/mcp/server-card.json` answers without a
token and lists the server and its tools, for the directories that scan MCP servers.

A request to `/api/mcp` whose `Origin` header is not an address this deployment serves the dashboard
from (`CONDUX_APP_BASE_URL` or a `CONDUX_CORS_ORIGINS` entry) is refused with `403`, as the MCP transport
specification requires. An agent running outside a browser sends no `Origin`, so it is unaffected.

A missing or unrecognised token still answers `401`, which now carries the `WWW-Authenticate: Bearer`
challenge HTTP requires, with `error="invalid_token"` when a token was sent and not recognised.

### Dependency findings and bumps

`GET .../repos/{repoId}/cve-findings` now reads every page of Dependabot alerts and **returns
`{findings, truncated}` instead of a bare array**. `truncated` is true whenever the read stopped early,
including a scan that failed outright, which used to read as no alerts. The list is now a searchable,
sortable table.

For npm packages a finding can now read **Exposed** (a new exposure value, `2`), meaning a version in the
vulnerable range was seen running. Nothing ever says a package is safe.

After a bump's draft pull request merges, Condux watches what your app reports running and concludes
**Held**, **Still exposed** or **Cannot verify**, for npm, PyPI and Maven. This needs an SDK that sends
the dependency inventory. A bump requested before the upgrade concludes Cannot verify.

### Managed Agents

**Only affects you if `CONDUX_CONDUCTOR_PROVIDER=managed-agents`.**

`CONDUX_CONDUCTOR_POLL_SECONDS`, `CONDUX_CONDUCTOR_MAX_POLLS`, `CONDUX_CMA_MAX_SESSION_USD`,
`CONDUX_CMA_AGENT_ID` and `CONDUX_CMA_ENVIRONMENT_ID` were never passed to the conductor by Compose, so
setting them did nothing. **They take effect now.** Helm gains matching `conductor.*` values.

The sandbox now has no network access and the agent only the tools a fix needs. Condux sets that up for
the environment and agent it creates. **If you pin your own environment, give it limited networking with
no allowed hosts, or sessions will not start. If you pin your own agent, turn `read`, `web_fetch` and
`web_search` off on it**: Condux uses a pinned agent as configured. Leftover sessions are now cleaned up, which removes the repository copy they hold. That assumes
one Managed Agents key per deployment.

### Operations

If you export the services' own telemetry, `OTEL_EXPORTER_OTLP_ENDPOINT` must be your collector's gRPC
port (4317 by convention). The example file said 4318, where nothing is exported and nothing logs an
error.

The production overlay gives the edge proxy a memory limit. Compose gives the control plane a 20 second
stop grace period, so fix jobs still queued at shutdown are sent.

The dashboard image moves to Next.js 16.3.8 and sharp 0.35.5, and pins source-map-js 1.2.2, each past a
published advisory.

### Migrations

Postgres migrations `0055` to `0064` run on upgrade. `0059` cancels duplicate in progress fix runs and
`0063` rewrites issues and alert rules at the old empty level to error. There are no ClickHouse
migrations.

## 0.5.0
**Three things want your attention before you upgrade.** Enterprise SSO now needs a DNS proof of the
email domain it routes on, and a configuration that works today can stop routing a week after you
deploy. If you install with Helm, the migrations Job was discarding `SSL Mode` from the connection
string it was given, so your database credentials may have crossed your network unencrypted. And if
your `.env.prod` began as a copy of the example file, check `CONDUX_PLATFORM_ADMIN_EMAILS` before
anything else: the example shipped an address filled in.

### Your SSO email domain must now be proved by DNS

**Only affects organisations with enterprise SSO configured.**

An SSO configuration claims an email domain, and nothing checked that the organisation owned it. A
claim now routes nothing until you prove it: publish a TXT record carrying
`condux-domain-verification=<token>`, shown in Settings, then click Verify. `_condux-challenge.<domain>`
works too. Verifying is an owner action, as writing the configuration now is.

The domain goes to whoever proves it rather than whoever saved first, and signing in never waits on a
DNS lookup. Proofs are re-checked about daily. If the record stops resolving you get a notice through
your organisation's notification channels and seven days before it stops routing, and restoring it
inside that window clears itself. **After it lapses, republishing is not enough: an owner must click
Verify again**, and until they do, anyone who only ever signed in through the provider cannot get in.

**Before you upgrade.** Existing configurations are marked verified so nothing breaks on deploy, but
they were never actually proved, so publish the record now or they lapse in a week. If you run Condux
on an internal domain, set `CONDUX_SSO_SKIP_DOMAIN_VERIFICATION=1` instead.

Over the API, `POST /api/orgs/{orgId}/sso-config/verify` runs the check, and the SSO configuration
gains `verificationRecordName`, `verificationRecordValue`, `verifiedAt`, `verificationLostAt` and
`verificationLapsesAt`.

### Writing an SSO configuration is now an owner action

It was open to an administrator. Whoever writes that row names the identity provider whose assertion
becomes a session for any member, including an owner, with no password and no second factor. Granting a
role that high was already owner-only, so this closes a second route to it. Deleting moved with it.
Reading stays open to any member. If your administrators managed SSO, an owner has to make the next
change.

### A notification channel's target is checked, and error text cannot format a Slack message

**Two of these change answers you may be reading from the API.**

**A target is checked against its transport when you save it.** Slack, Discord and webhook channels take
an absolute `http://` or `https://` URL; email takes an address. Any non-blank text used to be accepted,
so a typo saved cleanly and then never delivered. Saving one that does not fit its channel answers
`400`. Existing channels are untouched, but **Send test** now says `Target not usable` for one that was
never valid.

**Send test no longer reports the underlying error.** Its `error` field is `null` on success and
otherwise one of `channel_not_configured`, `invalid_target` or `delivery_failed`, rather than whatever
the send threw. The reply otherwise described what happened when Condux connected to an address someone
typed. The detail goes to the server log. If you read that field directly, match on those three values.

**Error text in a Slack alert is escaped.** An issue title comes from whatever sent the event, and Slack
reads `&`, `<` and `>` as formatting, so a title spelling a link or a channel broadcast arrived as the
real thing. Those three characters are now sent as entities in the values Condux substitutes. **Your own
message template is untouched.**

**A Discord org notice can no longer mention anyone.** Alerts already suppressed mentions; organisation
notices went out through a different path that did not.

### One OpenTelemetry export is now one quota check

Condux counted an OTLP export against your monthly allowance one record at a time, so a single request
cost as much counting as the sender asked for. An export is now counted once for the whole batch, and
large exports should be noticeably quicker to accept. What gets stored is unchanged, and a batch that
reaches your limit part way through still stores what fits.

An export now carries at most 20,000 storable records, adjustable with `CONDUX_MAX_OTLP_RECORDS`. The
body size limit bounds bytes, not records, so a 20MiB body could otherwise ask Condux to store close to
a million events. Rejected records never count against your allowance.

The message beside `partialSuccess.rejectedLogRecords` is now English prose saying which limit was hit,
where it used to be the token `quota_exceeded`. If you match on that token, match on the count instead.

### The Helm migrations Job now keeps the connection settings you gave it

**Only Kubernetes installs are affected.** Docker Compose applies migrations a different way.

The Job runs `psql` and `clickhouse-client`, which do not read connection settings in the form the
services use, so it rewrites them. That rewrite matched five keys and discarded the rest, `SSL Mode`
among them, falling back to libpq's default of `prefer`, which tries an encrypted connection and then
continues without one. **If your Postgres accepts unencrypted connections, treat the credentials in that
Secret as having been exposed to whatever network sits between the Job and your database, and rotate
them.**

`SSL Mode` is now carried across in all six values, as are `Root Certificate`, `SSL Certificate`, `SSL
Key`, `SSL Password`, `Channel Binding` and `Kerberos Service Name`, plus `Passfile` and `Search Path`.
Settings that only shape a long-lived pooled client are still ignored.

**A setting the Job cannot translate now fails the install instead of being dropped**, which is the one
change here that can interrupt an upgrade. Your connection string is affected only if it carries `Check
Certificate Revocation`, an `Options` value, a quoted value such as `Password="a;b"`, or an `SSL Mode`
or `Channel Binding` value that is not one of the documented ones. `Trust Server Certificate` is not
one of these: Npgsql ignores it, so the Job does too.

If the hook stops, it stops **before applying anything**, so a refusal cannot leave one store migrated
and the other not. The failed Job is kept, so `kubectl logs job/<release>-migrations` names the setting.

The ClickHouse half had the same gap: the scheme was thrown away, so an `https://` URL was applied over
the plaintext port. The scheme is honoured now and selects the port with it. A URL with no scheme is
refused. A Job that finds no migration files now fails rather than exiting successfully.

### Running a second environment on one host

**Additive. A deployment that owns its host renders exactly as it did.**

The production overlay named its published ports and its ingest scheme and host as literals, and Compose
can only add a published port across files, never remove one. Each is a variable now, defaulting to what
it replaced. The ingest pair matters most: both are baked into every minted DSN, so a second environment
built from the old literals handed out DSNs naming the production relay.

`deploy/docker-compose.staging.yml` and `deploy/caddy-staging/` are a worked example, layered on top of
the production overlay, with `deploy/.env.staging.example` listing what it needs. Every value there is
required with no default, because a second environment falling back to a production default is the
problem it exists to prevent.

### Wrong passwords are now counted

Nothing counted a failed sign-in. Five wrong passwords against one account now start a 15 minute
cooldown, during which even the correct password is refused. Attempts during it are not counted, so it
cannot be extended by guessing, and counting restarts afterwards rather than resuming at the limit.

**Somebody locked out is not told why**, and that is deliberate: naming the cooldown would confirm the
address is real. The cost is worth knowing before the support ticket, since a user who mistypes five
times is told their password is wrong for a quarter of an hour. An emailed reset clears it at once.

The count is shared by every surface that checks a password, so mistyping it five times while enrolling
a second factor also cools down your sign-in. Two-factor codes were already counted, with a limit of ten
per account; that counter under-counted simultaneous attempts, and both now count under a row lock.

### A platform-admin address is reserved at signup

**Only affects deployments that set `CONDUX_PLATFORM_ADMIN_EMAILS`.**

The console it opens is cross-tenant, and the claim is stamped from that list on every request, while
signup proves nothing about the address it hands out. An allowlisted address nobody had registered went
to whoever registered it first.

Signup now refuses one with `409 platform_admin_reserved`. An address already registered still answers
`409 email_taken`, so a listed address someone holds reveals nothing new. **If your platform-admin
account exists, do nothing.** To make a new one, use `CONDUX_SEED_ADMIN_EMAIL` and
`CONDUX_SEED_ADMIN_PASSWORD`, which mint it at startup. Signing in through Google or your IdP is
unaffected, because both prove the address before creating anything.

One thing this cannot change: **adding an address to the list gives the console to whoever holds that
account already.** That is how you promote someone, so check whether an address is registered first.

### Check `CONDUX_PLATFORM_ADMIN_EMAILS` in your own `.env.prod`

**Only affects a self-hosted deployment whose `.env.prod` began as a copy of
`deploy/.env.prod.example`.**

That file shipped `CONDUX_PLATFORM_ADMIN_EMAILS` with an address filled in, at a domain anyone can
register. An operator who copied it and left that line alone granted the cross-tenant console to whoever
controls mail there. **Open your own `.env.prod` and read that variable.** If it carries an address you
did not choose, clear it and restart the control-plane.

**Separately, a `?next=` redirect could leave the site.** The check for an internal path tested the raw
value, but a browser's URL parser strips tab, line feed and carriage return before resolving, so a value
carrying a tab passed and then pointed at another origin. Control characters are rejected first now.

### A double-clicked sign-up no longer produces a 500

Sign-up looked the address up and then inserted it, and the gap between was reachable. The insert now
settles it, so racing sign-ups get `409 email_taken`. "Sign in with Google" uses the same insert.

### The pseudonym behind "users affected" is now keyed per project

Condux counts how many distinct people an error reached without storing who they are, by deriving a key
from the strongest identifier an SDK sent and then redacting the email and dropping the IP.

That key was a plain SHA-256, which does not survive its inputs: an email comes from a list, and an IPv4
address from a space small enough to work through end to end. So the keys could be reversed, and
dropping the IP had not dropped it. They were not only in the database either: they ride the stored
event payload the dashboard reads.

The key is now an HMAC keyed on a salt belonging to the project, created with it and served nowhere.

**One visible consequence, and it passes on its own.** Events stored before you upgrade keep their old
keys and cannot be recalculated, so a person appearing on both sides counts as two while both rows
exist. Your retention window ends it: 30 days on Free, 90 on the paid plans. Nothing to do.

### A health gate you can run after your own deploy

New file, `deploy/health-gate.sh`. Point it at every public host and it tells you whether the deployment
is actually serving:

```
bash deploy/health-gate.sh "dashboard=https://app.example.com/api/readyz" \
                           "ingest=https://ingest.example.com/readyz"
```

It exits non-zero unless every URL answered with the readiness token, and prints what it got when one
did not. Two details are worth copying even if you write your own. **It reads the body, not the status
code**, because an edge misconfigured to answer from the wrong handler returns `200` while the service
behind it is unreachable. **And it wants every public host**, because a dashboard that answers says
nothing about an ingest endpoint on a different name.

### A warning if you write your own Caddy config

**Nothing to do if you run a tagged release.** This was introduced and fixed between 0.4.0 and this
release, so no published version carried it.

A bare `metrics` directive inside a site block reads like "record this site" and does not. It serves the
Prometheus endpoint, matches every path when given no matcher, and Caddy orders it ahead of
`reverse_proxy`, so the site answers metrics to everything and the proxy behind it is unreachable. It
answers `200` doing so, which SDKs read as delivered. A site built from `handle` blocks does not show
the problem, but that is luck rather than protection.

What records requests is the global `metrics { per_host }` block, with a separate `:2020` site serving
them. Neither needs a directive inside the sites that proxy.

### Work a sender can ask Condux to do is bounded by what it sent

Five places let a request's contents decide how much work Condux did for it. The two worth reading are
both about source maps.

**A source map whose `mappings` string is unusually large is refused at upload** with `400`, rather than
stored and then skipped whenever a frame needs it. The limits are 100,000 generated lines and 500,000
segments, and a real build sits well inside both. Note the reply is the same one a malformed map gets
and does not yet say size was the reason.

**De-minification reads an event's maps in at most two queries**, covering at most 32 distinct debug ids
and 32 file names, where it used to make one round trip per stack frame. A stack touching more than 32
built files leaves the oldest of them minified.

Also: an event whose timestamp falls outside the storable range is stored with the time it arrived,
where it used to be dropped; the relay's DSN authentication cache is bounded; and `conduxTunnelRoute`
counts bytes as it reads instead of buffering the whole body first, which ships in the `@condux/nextjs`
SDK.

## 0.4.0

**Three things want your attention before you upgrade.** Two configuration values if you have connected
Condux to GitHub, one more if something else terminates TLS in front of Condux, and an SDK upgrade that
will stop some events you currently receive. Each has its own section below. Everything after them is
additive.

### Connecting a GitHub installation now proves it is yours

Condux links a GitHub App installation to an organisation so the fix engine can read your repositories
and open draft pull requests on them. The step that wrote that link was a URL anyone could request, and
it took the installation's id from the query string.

An address bar is not evidence. Anyone with an ordinary account could name any installation id and
attach it to their own organisation, taking it from the organisation that was using it, and from there
the product would mint a repository token for it in the normal way. If you run Condux for more than one
organisation, or let people sign themselves up, assume that was reachable.

Linking now happens only after asking GitHub which installations the person in front of it can actually
reach, whether Condux picks the single one it finds or you choose from several. The redirect back from
GitHub writes nothing at all, and separately, an installation another organisation already holds can no
longer be taken by any route: freeing one is still a disconnect.


**What you need to do.** `CONDUX_GITHUB_CLIENT_SECRET` and `CONDUX_GITHUB_OAUTH_REDIRECT_URI` were
optional and are now required whenever the GitHub App is configured. If either is missing the
control-plane refuses to start and names them, rather than falling back to the behaviour above. Set the
redirect URI to your API's `/api/github/oauth/callback`, matching a Callback URL on the app, and make
sure the app has "Request user authorization (OAuth) during installation" checked.

Helm users set `github.clientSecret` and `github.oauthRedirectUri`. A chart install with
`github.enabled` will not render without the redirect URI. It cannot check the client secret when you
bring your own Secret through `secret.existingSecret`, so add `CONDUX_GITHUB_CLIENT_SECRET` to it, as
listed in `values.yaml` beside the other keys that Secret must carry.

Managed cloud already had both, so nothing there changes.

### Session cookies were missing `Secure` when something else terminates TLS

Condux decided whether to mark its cookies `Secure` by asking whether the request it was handling
arrived over HTTPS. Behind a reverse proxy that terminates TLS, which is the ordinary way to run this,
the answer is no: the proxy speaks HTTPS to the browser and plain HTTP to Condux. So the session cookie,
the impersonation cookie and the sign-in state cookies were all issued without the attribute that stops
a browser ever sending them over an unencrypted connection.

The deployment's own address decides it now, not the request's. Condux reads `CONDUX_APP_BASE_URL`,
falling back to the first entry in `CONDUX_CORS_ORIGINS`, and applies one answer to every cookie it
writes, so a cookie added later inherits it rather than repeating the decision.

**What you need to do.** Set `CONDUX_APP_BASE_URL` to the address your users type, including the scheme.
If you serve Condux over HTTPS and leave it unset, cookies keep their previous behaviour and the problem
above is unchanged. Helm users set `config.appBaseUrl`; a chart install with `ingress.tls` set will not
render without it, because a silent wrong answer here looks exactly like a healthy deployment.

Existing sessions are unaffected and no one is signed out.

### Your identity provider can no longer sign in an account it did not create

If your organisation uses OIDC or SAML, its provider could sign in any account whose email address
matched the organisation's domain, including an account somebody had created for themselves earlier and
that the organisation had never invited.

Nothing verifies that an organisation owns the domain it claims, and the organisation supplies the
provider doing the asserting, so those two facts together were the whole of what stood between a claimed
domain and other people's accounts. A provider may now sign in an address nobody holds, or one held by a
member the organisation already has, and nothing else. Anything else answers `sso_invite_required`.

**What this changes for you.** An existing Condux user joining your organisation now arrives by
invitation, which is the path that carries evidence you asked for that address. Users your provider
creates are unaffected, and so is everyone already in your organisation.

### Errors your callers caused are no longer filed as your defects

An error monitor should tell you what your application got wrong. Several of our framework integrations
were also reporting what the person making the request got wrong: a 404 on a path nobody implemented, a
malformed request body, a value that failed to bind. Anyone can send those at will, so they buried real
errors underneath noise nobody could act on.

Four integrations change: **Spring**, **ASP.NET Core**, **Express** and **Rack**. Each now asks its own
framework which exceptions that framework already answers with a 4xx, rather than matching a list of
ours, so an application that has customised its own error handling stays consistent with itself. Flask,
Django, Laravel and FastAPI needed no change and behave as before.

**The consequence: events you currently receive will stop arriving once you upgrade the SDK.** That is
the point of the change, but it will read as a drop in volume, so it is worth doing deliberately. There
is no setting to turn it off, because the frameworks that publish this classification already let you
change it, and the one that does not is bare Rack with no framework above it, which keeps reporting
everything as before.

### Answer whether a vulnerable dependency is actually running

A security advisory tells you a package version is affected. A manifest tells you what you asked for.
Neither tells you what is running in production right now, which is the question you actually have.

Server-side SDKs now report the package versions their runtime actually resolved, and a dependency alert
in Condux shows the versions seen running, with the environment, release and when each was last seen.
The answer often differs from the manifest, and where it is missing Condux says nothing at all rather
than implying you are unaffected.

The inventory is sorted and capped at 1000 entries, and rides one event in fifteen minutes rather than
every event. Turn it off with `sendModules: false`, `send_modules=False` or `SendModules = false`
depending on the SDK, or `DisableModules: true` in Go. The browser and edge SDKs send nothing, because
there is no package tree in a browser to read, and the JVM SDK sends nothing because too few jars carry
the metadata to make the answer trustworthy.

### Changing and recovering a password

Until now there was neither, and the two gaps compounded: a password mistyped at signup could not be
changed, could not be reset, and the address could not be reused. Signup now asks you to confirm the
password, which is the only one of the three that prevents the problem rather than recovering from it.

Signed in, change it from Settings. Signed out, ask for a reset link from the sign-in page. Three rules
are worth knowing. Asking for a link always answers the same way, whether or not the address has an
account, so the form cannot be used to find out who your users are. An account that signs in through
Google or through your identity provider gets no link, because setting a password behind that provider's
back would create a second way in that nobody approved. And completing a reset sends you to the sign-in
page rather than signing you in, so an account with two-factor authentication is still challenged.

Requests are limited to three per account per hour.

### An AI agent can now triage, not only read

MCP tokens let an agent read a project's issues and events. A token may now be minted with a **triage**
capability instead, which additionally lets the agent resolve or ignore an issue and leave a note on it.
Resolving this way fires the same alert rules as resolving in the dashboard, and a note left by an agent
is attributed to the token that wrote it rather than appearing to come from nobody.

The capability is chosen when the token is minted and cannot be edited afterwards, so what a token can do
is answerable from the token itself. Tokens minted before this release read, as they always did. No
capability lets an agent request a fix or spend your fix allowance.

### Also in this release

- Reading an OpenTelemetry exception stack trace is now bounded work. A deliberately malformed one could
  previously cost an ingest thread far more than its size suggested.
- A stored model provider key is now only ever sent to the destination stored beside it. Listing
  available models previously took the provider and base URL from the request, so a key held encrypted
  and deliberately absent from every read could be pointed at a host of the caller's choosing.
- A fix run's audit trail no longer returns its internal detail column to members of the organisation.
  Six places write that column with no shared rule about what belongs in it, and a provider error body
  had reached it that way.
- File paths taken from a stack frame or from a model's proposed fix are checked in one place before they
  reach a repository host, so a crafted path cannot address a resource other than the file it names.
- Creating an organisation now derives its identifier on the server from the name you give. It was being
  computed in the browser and stored under a uniqueness constraint the browser could not see, so two
  organisations chosen independently could collide, and some names produced an empty identifier that the
  first organisation took and every later one collided with. Both cases answered `500`. A blank name now
  answers `400 invalid_name`.
- The event consumer flushes buffered events when it shuts down instead of dropping them. Message offsets
  advance whether or not the buffer was written, so a restart during normal operation could lose the
  events it was holding rather than delay them.
- Members can opt out of the weekly summary email individually, from Settings, without an administrator
  turning the digest off for the whole organisation. Each issue in the digest now links to itself.
- The Helm chart requires `config.ingestHost`. Installing without it previously minted DSNs pointing at
  localhost while every pod reported healthy, so no event could reach the relay.
- The dashboard's dependencies move past published advisories, including two in Next.js that did not
  require authentication to reach.

## 0.3.0

**If you use the JVM, .NET or Go SDK, this release regroups your existing issues.** Read the first
section before upgrading. Everything else here is additive.

### Your stack traces were mostly not your code

Each SDK marks a frame as belonging to your application or to something underneath it. That flag is not
cosmetic. It decides how events group into issues, which frame is named as the culprit, and which files
the fix engine is allowed to read. Three of our SDKs got it wrong.

Measured against a real Spring application, the JVM SDK reported 53 frames and called 48 of them yours.
One of them actually was. The .NET SDK counted its own reporting middleware as your code, so it rode
along in every report. The Go SDK excluded only the standard library, which left every dependency, and
the SDK itself, looking like your application.

All three now exclude their ecosystem's dependency locations and their own frames.

**The consequence: because grouping is computed from those frames, events arriving after you upgrade
will not match issues created before it.** Expect existing JVM, .NET and Go issues to stop receiving
events, and new issues to appear in their place. Nothing is lost and no action is required, but it will
look like a spike of new issues on the day you upgrade, so it is worth doing deliberately rather than
being surprised by it.

The JVM has no file path to work from, so it decides by package prefix. If your application lives inside
a framework's namespace, tell the SDK explicitly:

```java
ConduxClient condux = ConduxClient.builder(dsn)
    .inAppPackages("com.acme.")
    .build();
```

Keep the trailing dot. Prefixes are matched with `startsWith`, so `com.acme` without it would also
claim `com.acmecorp`. Setting this replaces the built in guess rather than adding to it: what you list
is your application and everything else is not.

### Two-factor authentication

Available to every account on every plan. Charging for account security is not something we intend to
do.

Enrol from Settings. You scan a QR code with any authenticator app and confirm one code, and you are
issued **10 single use recovery codes** at the same time. Store them somewhere other than the device
holding your authenticator, because they are the only way back into an account whose second factor is
lost. Each one works once.

Signing in with a password or with Google now asks for a code. **Signing in through your organisation's
own identity provider does not**, because that provider already decides how you authenticate and how
strongly, and asking twice for the same login is not more secure.

Self-hosting: this needs `CONDUX_SECRET_KEY` to be set, since the shared secret behind each account's
codes is encrypted with it rather than hashed. Without it, enrolling answers `404` with the body
`secret_key_not_configured`, so if enrolment appears to be missing entirely, read the response body
before concluding the build lacks the feature.

### OpenTelemetry exporters that send protobuf now work

The logs endpoint previously accepted only the JSON encoding. It now accepts protobuf as well, which is
what most OpenTelemetry exporters send by default, so pointing one at Condux no longer requires
reconfiguring it.

Failures are also reported properly now. Every error response carries a `google.rpc.Status` in the same
encoding the request arrived in, rather than an empty body or a shape of our own invention, so your
exporter can tell you what went wrong instead of only that something did.

### Installing the JVM SDK no longer needs a token

`ai.condux:condux` is published to Maven Central. Maven and Gradle both resolve it anonymously with no
repository declaration and no credentials, so the snippet in the JVM SDK's README now works as written.

### Also in this release

- Removing someone from an organisation asks for confirmation first, and the role selector no longer
  breaks out of its row on a narrow screen.
- The published source tree explains itself without pointing at documents it does not ship.

## 0.2.1

**If you report errors from a Flask or Django app, upgrade the Python SDK.** Those two integrations
never worked. Both frameworks catch an exception raised in a view, turn it into a 500 and return it, so
nothing escapes the application, and the middleware we shipped wrapped the application from the outside.
It saw nothing and reported nothing, silently, with no error to suggest it was not working. Anyone who
followed our own instructions had an application that looked instrumented and sent no errors at all.

They now hook the signal each framework actually fires:

```python
from condux.integrations.flask import ConduxFlask
ConduxFlask(app)

# Django, in settings.py
MIDDLEWARE = ["condux.integrations.django.ConduxMiddleware", ...]
```

Each reports the URL, the method and the matched route as a tag, using the parameterised form so every
instance of a route groups together, and keeps enrichment isolated to its own request. The old WSGI
middleware is still correct for a bare WSGI application, and it says so now rather than naming two
frameworks it could not serve.

**Spring MVC reported every error under one type.** A servlet container rethrows what a handler threw
wrapped in a `ServletException`, and since issues group on the exception type, every failure in an
application collapsed into a single issue with the real error buried in a message. The filter now
unwraps it. Spring apps with a global `@ExceptionHandler` also reported nothing at all, because the
exception is resolved before a filter can see it, so there is a new `ConduxExceptionResolver` to
register alongside the filter; it never claims an exception, so your own error handling is unchanged.

**The Laravel package would not install on Laravel 13.** The constraint now includes it.

**Where an integration sits decides whether it reports anything**, and two of our own instructions had
it backwards. On ASP.NET Core, register `UseConduxExceptionReporting()` **after** `UseExceptionHandler`,
inside it: middleware only sees an exception as it unwinds, so anything outside a configured handler
never sees one. On Rails, use `config.middleware.use` and nothing else, because it appends and that is
what places the middleware inside `ActionDispatch::ShowExceptions`.

All of this was found by running a real application of each framework and checking what actually arrived
at a relay. Our own tests could not catch any of it: they drove the middleware with a stand-in
application that raises, which assumes the exception escapes, the exact thing that was false. The Python
SDK now tests against real Flask, Django and Starlette, and its build fails if those tests are skipped.

## 0.2.0

**Security fix, upgrade from 0.1.0.** A privilege escalation in organisation creation let an account
put itself on a paid plan, taking that plan's higher ingest and Conductor limits. Organisations are
now always created on the Free plan, and billing is the only thing that sets a tier. Anyone running
0.1.0 should upgrade. To check your own data, look for a paid tier with no matching subscription
behind it.

**Run fixes on your own infrastructure.** A Condux runner is a small process you deploy inside your
own network. It leases fix work over a single authenticated outbound HTTPS call, runs it with your
model key and your own source host token, and reports the result, so neither credential reaches
Condux and your repository is only ever cloned inside your network. It opens no inbound port, no
database connection and no broker connection. Point an organisation at runner execution and its fix
requests queue for the runner instead of the hosted engine. Dependency bump runs route the same way.

**The Conductor explores the repository now.** A fix run reads what it needs, runs commands in a
sandboxed workspace and iterates, rather than proposing a patch from a fixed handful of files in one
shot, and it is asked for a test that fails without the fix. Runs go through Anthropic or through any
OpenAI compatible endpoint. The result is still only ever a draft pull request, and the model is
still never given a credential that can write to your repository.

**Source maps end to end.** Wrap a Next.js config with `withConduxConfig` and a production build
stamps every client chunk with a debug id, uploads the matching source map with a scoped release
token, and leaves nothing publicly deployed. Minified frames then resolve back to real files, lines
and functions in the issue view. The same wrapper can route events through a same origin path of your
app, so an ad blocker does not quietly drop your browser errors.

**Dependency fixes reach monorepos.** Scanning is no longer tied to a single forge: an OSV backed
scanner covers repositories with no native advisory feed. One advisory affecting several workspace
members is now bumped across all of them in a single draft pull request, following each alert to the
manifest it actually belongs to.

**SAML single sign on**, beside the existing OIDC, on the same per organisation registry. Sign in is
email first, so a user types their address and lands at their own identity provider. Responses are
validated against a certificate you pin and bound to the browser that began the flow, so only sign
ins that start at Condux are accepted.

**SDKs across every language.** Capture never throws. An uninitialised SDK warns once and returns a
failure value instead of raising, which matters because the framework adapters capture inside an
exception handler before re raising, and raising there replaced the application's own exception with
ours. Every SDK gained an enrichment scope, so a user, tags, contexts and breadcrumbs you set once
ride every later event, and a command that sends one test event and exits with a documented code, so
an install is verifiable without opening a browser. A malformed DSN is rejected at init instead of
accepting events and reporting them nowhere.

**Operations.** The relay and the control plane answer a readiness probe that names the build
answering it and reports its datastores, so a deploy can be gated on it rather than on a port opening.
The dashboard serves its own brand fonts rather than fetching them from a third party at build time.
Plan limits are published from the same catalog that enforces them, so a client cannot drift from the
server.

## 0.1.0

First public release.

Condux is a source-available error monitoring platform with an AI fix engine. SDKs report errors to a
stateless ingest relay, which authenticates, rate-limits and scrubs PII before buffering through
Redpanda; a consumer fingerprints and groups events into issues and writes time series to ClickHouse,
while issues, orgs, projects, alerts and audit records live in PostgreSQL.

**The Conductor** turns an error into a human-reviewed **draft pull request**. It assembles a scoped,
scrubbed context from the stack trace and your code mappings, sends it to Claude or your own model, and
opens the fix on a branch as a draft PR. It never auto-merges. After a fix merges, a verification loop
watches the issue against its real event stats and resolves it with evidence once it stays quiet.

**Ingestion is Sentry-envelope compatible**, so an existing Sentry SDK works by changing the DSN, and
native OTLP logs are accepted so an OpenTelemetry app can report with no SDK at all. First-party SDKs
ship for JavaScript/Node, browser, edge, Next.js, Python, Go, Ruby, PHP, JVM and .NET.

**Self-hosting** is a single Docker Compose stack, or a Helm chart against your own managed stores.

Source is available under the Functional Source License; every release converts to Apache-2.0 two years
after it ships.
