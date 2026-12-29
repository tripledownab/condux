package condux

import (
	"context"
	"errors"
	"math"
	"net/http"
	"net/http/httptest"
	"os"
	"regexp"
	"sort"
	"strings"
	"testing"
	"time"
)

// Goroutines that outlive the request they were started in. They hold the request's context, scope
// included, so they keep the request's user; their events say how long ago the request ended.

func scopeContextOf(t *testing.T, event map[string]any) map[string]any {
	t.Helper()
	contexts, _ := event["contexts"].(map[string]any)
	ended, _ := contexts[scopeContext].(map[string]any)
	return ended
}

func TestAGoroutineStartedInARequestKeepsItsUserAndSaysTheRequestEnded(t *testing.T) {
	client, recorder := newRecordingClient(t)
	gate, done := make(chan struct{}), make(chan struct{})
	handler := client.Middleware(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		ScopeFrom(r.Context()).SetUser(&User{ID: "alice"})
		client.CaptureMessageContext(r.Context(), "during", LevelInfo)
		ctx := r.Context()
		go func() {
			<-gate
			client.CaptureMessageContext(ctx, "after", LevelInfo)
			close(done)
		}()
	}))
	handler.ServeHTTP(httptest.NewRecorder(), httptest.NewRequest("GET", "/", nil))
	time.Sleep(30 * time.Millisecond)
	close(gate)
	<-done

	events := recorder.all()
	if ended := scopeContextOf(t, events[0]); ended != nil {
		t.Errorf("during the request: scope context %v, want none", ended)
	}
	after := events[1]
	if user := describe(after)[0]; user != "alice" {
		t.Errorf("after the request: user %q, want alice", user)
	}
	ended := scopeContextOf(t, after)
	if ago, _ := ended["ended_ms_ago"].(float64); ago < 20 {
		t.Errorf("ended_ms_ago = %v, want at least 20", ended["ended_ms_ago"])
	}
	if id, _ := ended["scope_id"].(string); !regexp.MustCompile(`^[0-9a-f]{16}$`).MatchString(id) {
		t.Errorf("scope_id = %q, want 16 hex characters", id)
	}
}

// A scope the request already carried belongs to whoever opened it: the middleware does not end it.
func TestTheMiddlewareDoesNotEndAScopeItDidNotOpen(t *testing.T) {
	client, recorder := newRecordingClient(t)
	ctx := WithScope(context.Background())
	handler := client.Middleware(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {}))
	handler.ServeHTTP(httptest.NewRecorder(), httptest.NewRequest("GET", "/", nil).WithContext(ctx))
	client.CaptureMessageContext(ctx, "after", LevelInfo)

	if ended := scopeContextOf(t, recorder.all()[0]); ended != nil {
		t.Errorf("scope context %v, want none: the outer scope has not ended", ended)
	}
}

// The scope is marked ended only after a panic is reported, so the report reads as during the request.
func TestAPanicReportIsCapturedBeforeTheScopeEnds(t *testing.T) {
	client, recorder := newRecordingClient(t)
	handler := client.Middleware(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		panic(errors.New("checkout failed"))
	}))
	func() {
		defer func() { _ = recover() }()
		handler.ServeHTTP(httptest.NewRecorder(), httptest.NewRequest("GET", "/", nil))
	}()
	if ended := scopeContextOf(t, recorder.all()[0]); ended != nil {
		t.Errorf("scope context %v, want none", ended)
	}
}

// End counts once; Clear keeps which scope this is and when it ended; a nil scope ignores End.
func TestEndCountsOnceAndClearKeepsTheEnd(t *testing.T) {
	client, recorder := newRecordingClient(t)
	ctx := WithScope(context.Background())
	scope := ScopeFrom(ctx)
	id := scope.id
	scope.End()
	time.Sleep(30 * time.Millisecond)
	scope.End()
	scope.Clear()
	ScopeFrom(context.Background()).End()
	client.CaptureMessageContext(ctx, "after", LevelInfo)

	ended := scopeContextOf(t, recorder.all()[0])
	if ago, _ := ended["ended_ms_ago"].(float64); ago < 30 {
		t.Errorf("ended_ms_ago = %v, want at least 30 (the first End)", ended["ended_ms_ago"])
	}
	if ended["scope_id"] != id {
		t.Errorf("scope_id = %v, want %q, the id from before Clear", ended["scope_id"], id)
	}
}

// The context's name and keys are the fleet's, in sdks/conformance/scope-context.tsv (a testdata symlink, so
// go test rechecks it).
func TestTheScopeContextMatchesTheFleetFixture(t *testing.T) {
	raw, err := os.ReadFile("testdata/scope-context.tsv")
	if err != nil {
		t.Fatal(err)
	}
	var name string
	var keys []string
	rows := 0
	for _, line := range strings.Split(string(raw), "\n") {
		if line == "" || strings.HasPrefix(line, "#") {
			continue
		}
		rows++
		fields := strings.Split(line, "\t")
		switch fields[0] {
		case "context":
			name = fields[1]
		case "key":
			keys = append(keys, fields[1])
		}
	}
	if rows < 3 {
		t.Fatalf("scope-context.tsv looks truncated: %d rows", rows)
	}

	client, recorder := newRecordingClient(t)
	ctx := WithScope(context.Background())
	ScopeFrom(ctx).End()
	client.CaptureMessageContext(ctx, "after", LevelInfo)
	contexts, _ := recorder.all()[0]["contexts"].(map[string]any)
	got, _ := contexts[name].(map[string]any)

	if name != scopeContext {
		t.Errorf("fixture context %q, SDK sends %q", name, scopeContext)
	}
	var sent []string
	for key := range got {
		sent = append(sent, key)
	}
	sort.Strings(keys)
	sort.Strings(sent)
	if strings.Join(sent, ",") != strings.Join(keys, ",") {
		t.Errorf("keys %v, want %v", sent, keys)
	}
	if ago, _ := got["ended_ms_ago"].(float64); ago < 0 || ago != math.Trunc(ago) {
		t.Errorf("ended_ms_ago = %v, want a whole number of 0 or more", got["ended_ms_ago"])
	}
	if id, _ := got["scope_id"].(string); !regexp.MustCompile(`^[0-9a-f]{16}$`).MatchString(id) {
		t.Errorf("scope_id = %q", id)
	}
}

// Run under -race this fails without End's lock: a goroutine the request started captures while the
// middleware ends the scope.
func TestEndingTheScopeWhileCapturingIsSafe(t *testing.T) {
	client, _ := newRecordingClient(t)
	ctx := WithScope(context.Background())
	done := make(chan struct{})
	go func() {
		defer close(done)
		for i := 0; i < 50; i++ {
			client.CaptureMessageContext(ctx, "tick", LevelInfo)
		}
	}()
	ScopeFrom(ctx).End()
	<-done
}
