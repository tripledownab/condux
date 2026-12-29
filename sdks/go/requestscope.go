package condux

import (
	"context"
	"sync"
	"time"
)

// The request scope: one request's enrichment, carried on its context.Context and layered over the package
// scope (SetUser, SetTag and the rest), which stays for facts set at startup. A Go server runs each request
// on its own goroutine, so a package-scope SetUser in a handler attaches that user to whichever request is
// captured next; Go has no goroutine-local storage, so the context is the carrier.
//
//	ctx = condux.WithScope(ctx)              // or let client.Middleware open one per request
//	condux.ScopeFrom(ctx).SetUser(&condux.User{ID: userID})
//	client.CaptureExceptionContext(ctx, err) // carries this request's user, over the package scope
//
// Every goroutine handed the context shares the scope, so its methods lock.

// Scope is one request's enrichment. Get it with ScopeFrom. Its methods on a nil *Scope write the package
// scope, so ScopeFrom(ctx).SetUser is safe to call whether or not the context carries a scope.
type Scope struct {
	mu sync.Mutex
	// A nil user (with userSet), tag or context here is an explicit clear, kept so that it hides the
	// package value for this request: otherwise a user set outside any request (middleware registered in
	// the wrong order) would ride every request that tried to clear it.
	userSet     bool
	user        *User
	tags        map[string]*string
	contexts    map[string]map[string]any
	breadcrumbs []Breadcrumb
	// Which scope this is and when its request ended (scopelifetime.go); Clear keeps both.
	id      string
	endedAt time.Time
}

type scopeKey struct{}

// WithScope returns a context carrying a new, empty request scope. Wrap each request of a server in one,
// and each job of a queue consumer, which has the same problem of many in flight at once.
func WithScope(ctx context.Context) context.Context {
	return context.WithValue(ctx, scopeKey{}, &Scope{id: newScopeID()})
}

// ScopeFrom returns the request scope ctx carries; nil when it carries none (a nil ctx included).
func ScopeFrom(ctx context.Context) *Scope {
	if ctx == nil {
		return nil
	}
	scope, _ := ctx.Value(scopeKey{}).(*Scope)
	return scope
}

// SetUser attaches the signed-in user to this request's events; nil clears it for this request, hiding a
// user set on the package scope.
func (s *Scope) SetUser(user *User) {
	if s == nil {
		SetUser(user)
		return
	}
	var copied *User
	if user != nil {
		value := *user
		copied = &value
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	s.user, s.userSet = copied, true
}

// SetTag attaches a tag to this request's events.
func (s *Scope) SetTag(key, value string) {
	if s == nil {
		SetTag(key, value)
		return
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.tags == nil {
		s.tags = map[string]*string{}
	}
	s.tags[key] = &value
}

// RemoveTag drops a tag for this request, hiding one set on the package scope.
func (s *Scope) RemoveTag(key string) {
	if s == nil {
		RemoveTag(key)
		return
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.tags == nil {
		s.tags = map[string]*string{}
	}
	s.tags[key] = nil
}

// SetContext attaches a named context object to this request's events; nil removes it for this request,
// hiding one set on the package scope.
func (s *Scope) SetContext(name string, context map[string]any) {
	if s == nil {
		SetContext(name, context)
		return
	}
	var copied map[string]any
	if context != nil {
		copied = make(map[string]any, len(context))
		for key, value := range context {
			copied[key] = value
		}
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.contexts == nil {
		s.contexts = map[string]map[string]any{}
	}
	s.contexts[name] = copied
}

// AddBreadcrumb records a breadcrumb on this request; it follows the package scope's trail on its events.
func (s *Scope) AddBreadcrumb(crumb Breadcrumb) {
	if s == nil {
		AddBreadcrumb(crumb)
		return
	}
	if crumb.Timestamp == 0 {
		crumb.Timestamp = float64(time.Now().UnixNano()) / float64(time.Second)
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	s.breadcrumbs = append(s.breadcrumbs, crumb)
	if len(s.breadcrumbs) > MaxBreadcrumbs {
		s.breadcrumbs = append([]Breadcrumb(nil), s.breadcrumbs[len(s.breadcrumbs)-MaxBreadcrumbs:]...)
	}
}

// Clear resets this request's layer, which then inherits the package scope's values again; to sign a user
// out of one request, call SetUser(nil) instead. On a nil *Scope it clears the package scope.
func (s *Scope) Clear() {
	if s == nil {
		ClearScope()
		return
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	s.userSet, s.user, s.tags, s.contexts, s.breadcrumbs = false, nil, nil, nil, nil
}
