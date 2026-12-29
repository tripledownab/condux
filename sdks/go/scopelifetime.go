package condux

// When a request scope's request ended. Work the request started (a goroutine holding its context) keeps the
// scope afterwards, so its events keep the request's user, which is right for the request's own follow up
// work and wrong for a shared loop that happened to start there. The SDK cannot tell them apart; the
// server can, from how long after the end they arrive, so events from an ended scope say so.

import (
	"crypto/rand"
	"encoding/hex"
	"time"
)

// scopeContext is the context an event from an ended request scope carries.
const scopeContext = "condux_scope"

// newScopeID returns 16 random hex characters naming one request scope, so the server can group the events
// of one scope. It says nothing about the request or its user.
func newScopeID() string {
	var id [8]byte
	_, _ = rand.Read(id[:]) // a failure leaves zeros: an id that groups less well, never a broken event
	return hex.EncodeToString(id[:])
}

// End records that the scope's request is over. Nothing set in it changes. client.Middleware calls it for
// the scope it opens; call it at the end of a job whose scope you opened with WithScope. Only the first call
// counts. On a nil *Scope it does nothing.
func (s *Scope) End() {
	if s == nil {
		return
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.endedAt.IsZero() {
		s.endedAt = time.Now()
	}
}

// toEndedContext returns the scopeContext for an event captured now; nil while the request runs. The
// caller holds s.mu.
func (s *Scope) toEndedContext() map[string]any {
	if s.endedAt.IsZero() {
		return nil
	}
	return map[string]any{"ended_ms_ago": time.Since(s.endedAt).Milliseconds(), "scope_id": s.id}
}
