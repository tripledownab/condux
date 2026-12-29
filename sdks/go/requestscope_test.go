package condux

import (
	"context"
	"errors"
	"fmt"
	"net/http"
	"net/http/httptest"
	"sync"
	"testing"
	"time"
)

// The request scope against real concurrency: requests served by net/http on their own goroutines, and
// goroutines one request starts. The package scope made a request's error carry whichever user was set
// last, so a sequential test would pass with the bug present.

func TestMiddlewareKeepsEachConcurrentRequestsUserOnItsOwnError(t *testing.T) {
	ClearScope()
	defer ClearScope()
	client, recorder := newRecordingClient(t)
	handler := http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		user := r.URL.Query().Get("user")
		ScopeFrom(r.Context()).SetUser(&User{ID: user})
		time.Sleep(time.Duration(len(user)) * time.Millisecond)
		client.CaptureExceptionContext(r.Context(), fmt.Errorf("failure for %s", user))
	})
	server := httptest.NewServer(client.Middleware(handler))
	defer server.Close()

	var wg sync.WaitGroup
	for i := 1; i <= 8; i++ {
		wg.Add(1)
		go func(i int) {
			defer wg.Done()
			resp, err := http.Get(fmt.Sprintf("%s/?user=u%0*d", server.URL, i*3, i))
			if err == nil {
				resp.Body.Close()
			}
		}(i)
	}
	wg.Wait()

	events := recorder.all()
	if len(events) != 8 {
		t.Fatalf("got %d events, want 8", len(events))
	}
	for _, event := range events {
		user := describe(event)[0]
		if message := toExceptionMessage(event); message != "failure for "+user {
			t.Errorf("%q carried user %q", message, user)
		}
	}
}

func TestMiddlewareReportsAPanicAsUnhandledWithTheRequestAndPanicsAgain(t *testing.T) {
	client, recorder := newRecordingClient(t)
	handler := client.Middleware(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		ScopeFrom(r.Context()).SetUser(&User{ID: "alice"})
		panic(errors.New("checkout failed"))
	}))

	recovered := func() (value any) {
		defer func() { value = recover() }()
		handler.ServeHTTP(httptest.NewRecorder(), httptest.NewRequest("POST", "/checkout?step=2", nil))
		return nil
	}()

	if recovered == nil {
		t.Fatal("the middleware swallowed the panic")
	}
	events := recorder.all()
	if len(events) != 1 {
		t.Fatalf("got %d events, want 1", len(events))
	}
	event := events[0]
	value := event["exception"].(map[string]any)["values"].([]any)[0].(map[string]any)
	if handled := value["mechanism"].(map[string]any)["handled"]; handled != false {
		t.Errorf("handled = %v, want false", handled)
	}
	request := event["request"].(map[string]any)
	if request["url"] != "/checkout" || request["method"] != "POST" {
		t.Errorf("request = %v", request)
	}
	if user := describe(event)[0]; user != "alice" {
		t.Errorf("user = %q, want alice", user)
	}
}

func TestMiddlewareDoesNotReportErrAbortHandler(t *testing.T) {
	client, recorder := newRecordingClient(t)
	handler := client.Middleware(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		panic(http.ErrAbortHandler)
	}))
	func() {
		defer func() { _ = recover() }()
		handler.ServeHTTP(httptest.NewRecorder(), httptest.NewRequest("GET", "/", nil))
	}()
	if events := recorder.all(); len(events) != 0 {
		t.Errorf("got %d events, want none for http.ErrAbortHandler", len(events))
	}
}

// An outer scope (yours, the middleware registered twice) is kept: a second scope would start empty and
// hide the user the outer layer set.
func TestMiddlewareJoinsAScopeTheRequestAlreadyCarries(t *testing.T) {
	client, recorder := newRecordingClient(t)
	inner := client.Middleware(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		client.CaptureMessageContext(r.Context(), "inner", LevelInfo)
	}))
	outer := client.Middleware(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		ScopeFrom(r.Context()).SetUser(&User{ID: "signed-in"})
		inner.ServeHTTP(w, r)
	}))
	outer.ServeHTTP(httptest.NewRecorder(), httptest.NewRequest("GET", "/", nil))

	if user := describe(recorder.all()[0])[0]; user != "signed-in" {
		t.Errorf("user = %q, want the outer scope's signed-in", user)
	}
}

func TestANilScopeWritesThePackageScope(t *testing.T) {
	ClearScope()
	defer ClearScope()
	client, recorder := newRecordingClient(t)
	ScopeFrom(context.Background()).SetTag("service", "billing")
	client.CaptureMessageContext(context.Background(), "no scope", LevelInfo)

	if tags := describe(recorder.all()[0])[1]; tags != "service=billing" {
		t.Errorf("tags = %q, want the package scope's service=billing", tags)
	}
}

// Goroutines a request starts share its scope; run under -race this fails without the scope's lock.
func TestGoroutinesInOneRequestWriteItsScopeSafely(t *testing.T) {
	client, recorder := newRecordingClient(t)
	ctx := WithScope(context.Background())
	var wg sync.WaitGroup
	for i := 0; i < 50; i++ {
		wg.Add(1)
		go func(i int) {
			defer wg.Done()
			ScopeFrom(ctx).SetTag(fmt.Sprintf("t%d", i), "1")
			ScopeFrom(ctx).AddBreadcrumb(Breadcrumb{Message: "step"})
			if i%10 == 0 {
				client.CaptureMessageContext(ctx, "tick", LevelInfo)
			}
		}(i)
	}
	wg.Wait()
	client.CaptureMessageContext(ctx, "final", LevelInfo)

	events := recorder.all()
	final := events[len(events)-1]
	if tags := final["tags"].(map[string]any); len(tags) != 50 {
		t.Errorf("final event has %d tags, want 50", len(tags))
	}
}

func toExceptionMessage(event map[string]any) string {
	values := event["exception"].(map[string]any)["values"].([]any)
	value, _ := values[0].(map[string]any)["value"].(string)
	return value
}
