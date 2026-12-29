package condux

import (
	"context"
	"errors"
	"fmt"
	"net/http"
)

// Capturing in a request scope: the context-taking capture methods, the HTTP middleware that opens a scope
// per request and how a scope lays over the package scope on an event.

// CaptureExceptionContext reports err as a handled error, carrying the request scope ctx holds over the
// package scope. A ctx with no scope reports exactly as CaptureException does.
func (c *Client) CaptureExceptionContext(ctx context.Context, err error) SendResult {
	return c.dispatchIn(ScopeFrom(ctx), event{Level: LevelError, Exception: toException(err, true)})
}

// CaptureUnhandledContext reports err as an unhandled error in ctx's request scope. See CaptureUnhandled.
func (c *Client) CaptureUnhandledContext(ctx context.Context, err error) SendResult {
	return c.dispatchIn(ScopeFrom(ctx), event{Level: LevelError, Exception: toException(err, false)})
}

// CaptureMessageContext reports a bare message event at the given level in ctx's request scope.
func (c *Client) CaptureMessageContext(ctx context.Context, message string, level Level) SendResult {
	return c.dispatchIn(ScopeFrom(ctx), event{Level: level, Message: message})
}

// Middleware gives each request its own scope and reports a panic in it as unhandled, with the request, then
// panics again so the server's own handling still runs. Register it inside any recovery middleware of yours,
// which would otherwise turn the panic into a response before this sees it:
//
//	http.ListenAndServe(":8080", recoverer(client.Middleware(mux)))
//
// A request that already carries a scope (the middleware registered twice, an outer one of yours) keeps
// it, since a second scope would start empty and hide what the first set. A client reports a request's
// panic once however many times its middleware is nested, while the request's context is passed down (a
// handler that swaps in a fresh context loses the scope and the mark alike). http.ErrAbortHandler is not
// reported: net/http uses it to abort a response on purpose. A scope it opens is marked ended (Scope.End)
// when the handler returns, so the events of a goroutine that outlives the handler say so.
func (c *Client) Middleware(next http.Handler) http.Handler {
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		ctx := r.Context()
		if ScopeFrom(ctx) == nil {
			ctx = WithScope(ctx)
			defer ScopeFrom(ctx).End() // deferred first, so it runs after the panic report below
		}
		reported, nested := ctx.Value(panicKey{c}).(*bool)
		if !nested {
			reported = new(bool)
			ctx = context.WithValue(ctx, panicKey{c}, reported)
		}
		r = r.WithContext(ctx)
		defer func() {
			recovered := recover()
			if recovered == nil {
				return
			}
			err, ok := recovered.(error)
			if (!ok || !errors.Is(err, http.ErrAbortHandler)) && !*reported {
				*reported = true
				exception := toExceptionWithStack(toError(recovered), false, captureStack(true))
				c.dispatchIn(ScopeFrom(ctx), applyCaptureContext(event{Level: LevelError, Exception: exception},
					&CaptureContext{Request: RequestFrom(r)}))
			}
			panic(recovered)
		}()
		next.ServeHTTP(w, r)
	})
}

// panicKey marks, per request and per client, that the client's middleware has reported the request's panic.
// It lives on the request's context rather than the scope, which a server can share across requests.
type panicKey struct{ client *Client }

// toError turns a recovered panic value into an error, keeping an error as it is so its type names the
// issue.
func toError(recovered any) error {
	if err, ok := recovered.(error); ok {
		return err
	}
	return fmt.Errorf("%v", recovered)
}

// layOver lays this request's values over the package scope already on e. A cleared user, tag or context
// hides the package value; the trail is concatenated, since the package crumbs happened first.
func (s *Scope) layOver(e *event) {
	if s == nil {
		return
	}
	s.mu.Lock()
	defer s.mu.Unlock()

	if s.userSet {
		e.User = nil
		if s.user != nil {
			copied := *s.user
			e.User = &copied
		}
	}
	if len(s.tags) > 0 {
		merged := make(map[string]string, len(e.Tags)+len(s.tags))
		for key, value := range e.Tags {
			merged[key] = value
		}
		for key, value := range s.tags {
			if value == nil {
				delete(merged, key)
			} else {
				merged[key] = *value
			}
		}
		e.Tags = nil
		if len(merged) > 0 {
			e.Tags = merged
		}
	}
	if len(s.contexts) > 0 {
		merged := make(map[string]map[string]any, len(e.Contexts)+len(s.contexts))
		for name, values := range e.Contexts {
			merged[name] = values
		}
		for name, values := range s.contexts {
			if values == nil {
				delete(merged, name)
			} else {
				merged[name] = values
			}
		}
		e.Contexts = nil
		if len(merged) > 0 {
			e.Contexts = merged
		}
	}
	if len(s.breadcrumbs) > 0 {
		trail := s.breadcrumbs
		if e.Breadcrumbs != nil {
			trail = append(append([]Breadcrumb(nil), e.Breadcrumbs.Values...), s.breadcrumbs...)
		}
		if len(trail) > MaxBreadcrumbs {
			trail = trail[len(trail)-MaxBreadcrumbs:]
		}
		e.Breadcrumbs = &breadcrumbs{Values: append([]Breadcrumb(nil), trail...)}
	}
	if ended := s.toEndedContext(); ended != nil {
		merged := make(map[string]map[string]any, len(e.Contexts)+1)
		for name, values := range e.Contexts {
			merged[name] = values
		}
		merged[scopeContext] = ended
		e.Contexts = merged
	}
}
