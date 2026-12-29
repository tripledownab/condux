# Condux SDK for Go

Report errors from a Go app to a Condux relay. Emits the Sentry "store" wire shape, so the relay
normalizes it exactly like an official Sentry SDK — point it at a project DSN and it works.

Delivery is resilient (429 / 5xx / network failures retry with backoff, honoring `Retry-After`) and
**never panics** — a failed send returns a `SendResult`, it does not crash the caller.

## Install

```bash
go get github.com/tripledownab/condux/sdks/go
```

## Usage

```go
package main

import "github.com/tripledownab/condux/sdks/go"

func main() {
	client, err := condux.New(condux.Options{
		DSN:         "https://<key>@ingest.condux.ai/<projectID>",
		Environment: "production",
		Release:     "1.4.2",
	})
	if err != nil {
		panic(err) // a malformed DSN is a startup config error
	}

	if err := doWork(); err != nil {
		client.CaptureException(err) // captures the current goroutine's stack
	}

	client.CaptureMessage("cache miss storm", condux.LevelWarning)
}
```

Hold one `*Client` for the process lifetime; it is safe for concurrent use. Capture on a nil `*Client`
warns once and drops the event rather than panicking, so a missed `New` error cannot crash the app in the
path where it is already handling a failure.

Go errors carry no stack of their own, so `CaptureException` records the goroutine's stack **at capture
time** — call it close to the failure.

## Handled and unhandled

`CaptureException` reports a handled error. Use `CaptureUnhandled` for one that already escaped — a
recovered panic, or an error that reached your HTTP error path — so the issue gets the unhandled badge:

```go
defer func() {
	if recovered := recover(); recovered != nil {
		client.CaptureUnhandled(fmt.Errorf("panic: %v", recovered))
		panic(recovered) // report, then let it continue unwinding
	}
}()
```

## Verify your setup

Silence is what a broken error monitor and a healthy app look like from the outside, so prove the
pipeline once:

```bash
CONDUX_DSN="https://<key>@ingest.condux.ai/<projectID>" \
  go run github.com/tripledownab/condux/sdks/go/cmd/condux-test-event
```

Exit code 0 means delivered (the message appears as an info-level issue), 1 means delivery failed and
prints why, 2 means the DSN was missing or malformed.

## Enrichment

Attach the ambient facts triage always needs. Every subsequent event carries them, so nothing has to be
threaded through capture calls:

```go
condux.SetUser(&condux.User{ID: "1042", Email: "dev@example.com"}) // nil clears it (sign-out)
condux.SetTag("plan", "team")                                      // condux.RemoveTag drops it
condux.SetContext("job", map[string]any{"queue": "billing"})       // nil removes the context
condux.AddBreadcrumb(condux.Breadcrumb{Message: "charge.started", Category: "billing"})
```

The trail keeps the most recent `condux.MaxBreadcrumbs` (30) entries. `condux.ClearScope()` resets
everything. The scope is safe for concurrent use.

### In a server, one scope per request

The functions above write the **package scope**, which is right for facts about the deployment and wrong
for facts about one request: a Go server handles requests on many goroutines at once, so a
`condux.SetUser` in a handler attaches that user to whichever event is captured next, which may belong to
a different request. That is worse than reporting no user, because it is confidently wrong.

Give each request its own scope, carried on its `context.Context`. `client.Middleware` opens one per
request and reports a panic in it as unhandled, with the request, then panics again so your own recovery
still runs. Put it **inside** your recovery middleware, which would otherwise answer the panic before
Condux sees it. A middleware that recovers and panics again from inside `client.Middleware` would be
reported as the crash site, so keep that outside too:

```go
http.ListenAndServe(":8080", recoverer(client.Middleware(mux)))

func handler(w http.ResponseWriter, r *http.Request) {
    condux.ScopeFrom(r.Context()).SetUser(&condux.User{ID: userID(r)}) // this request only
    if err := checkout(r.Context()); err != nil {
        client.CaptureExceptionContext(r.Context(), err) // carries this request's user
    }
}
```

The request scope layers over the package scope: it keeps the deployment's tags and overrides what it sets,
and `SetUser(nil)` or `RemoveTag` inside it hides the package value for that request. Goroutines handed the
context share the scope, but a panic in a goroutine you start is outside the request: recover and report it
there. Outside a server, `condux.WithScope(ctx)` opens one, for example per job of a
queue consumer.

A goroutine started with the request's context keeps its scope and the request's user after the
request, which is right for the request's own follow up work. `client.Middleware` marks the scope ended
when the handler returns, so that goroutine's events carry a `condux_scope` context with how long ago the
request ended (`ended_ms_ago`) and an id for the scope (`scope_id`), shown on the issue page. Mark a job's
scope the same way with `defer condux.ScopeFrom(ctx).End()`. A long lived loop that must not carry a
request's user belongs outside the request: start it with `context.Background()` and give it a
`condux.WithScope` of its own.

`ScopeFrom` returns nil for a context with no scope. Its methods then write the **package** scope. That
never panics, but it is the leak above: middleware of yours that sets the user outside `client.Middleware`
puts that user on other requests. Open the scope there instead, with
`r = r.WithContext(condux.WithScope(r.Context()))`; `client.Middleware` keeps a scope the request already
carries and still reports a panic once, as long as each handler passes the request's context down.

Detail belonging to one event can also go at the capture call: `CaptureUnhandledWith` and
`CaptureExceptionWith` take a `CaptureContext` with the request. Its `Tags` merge over the ambient ones for
that event only. `RequestFrom` reads the path, method and query string; headers are on the
request and deliberately not read, since they carry cookies and authorization and not sending
credentials is a stronger guarantee than scrubbing them later.

## Develop

```bash
gofmt -l .    # must print nothing
go vet ./...
go test ./...
```

Zero external dependencies (standard library only). The HTTP transport, sleep, and clock are injectable
(`Options.Transport` / `Sleep` / `Now`), so the tests exercise the retry/backoff with no real network or
timers.
