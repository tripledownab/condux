package condux

import (
	"context"
	"errors"
	"fmt"
	"net/http"
	"net/http/httptest"
	"path"
	"strings"
	"sync"
	"testing"
)

// The request scope's edges: where the middleware sits beside other middleware, where a report says the
// crash happened and what a scope copies rather than holds.

func TestNestedMiddlewareReportsAPanicOnce(t *testing.T) {
	client, recorder := newRecordingClient(t)
	panicking := http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		panic(errors.New("checkout failed"))
	})
	handler := client.Middleware(client.Middleware(panicking))
	func() {
		defer func() { _ = recover() }()
		handler.ServeHTTP(httptest.NewRecorder(), httptest.NewRequest("GET", "/", nil))
	}()
	if events := recorder.all(); len(events) != 1 {
		t.Errorf("got %d events, want 1", len(events))
	}
}

// The order the README asks for: the app's own recovery outside, answering the panic Condux reported.
func TestMiddlewareInsideARecovererReportsAndTheRecovererAnswers(t *testing.T) {
	client, recorder := newRecordingClient(t)
	recoverer := func(next http.Handler) http.Handler {
		return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
			defer func() {
				if recover() != nil {
					w.WriteHeader(http.StatusInternalServerError)
				}
			}()
			next.ServeHTTP(w, r)
		})
	}
	handler := recoverer(client.Middleware(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		panic(errors.New("checkout failed"))
	})))
	response := httptest.NewRecorder()
	handler.ServeHTTP(response, httptest.NewRequest("GET", "/", nil))

	if response.Code != http.StatusInternalServerError {
		t.Errorf("status = %d, want the recoverer's 500", response.Code)
	}
	if events := recorder.all(); len(events) != 1 {
		t.Errorf("got %d events, want 1", len(events))
	}
}

func explodeInCheckout() { panic(errors.New("checkout failed")) }

func dereferenceInCheckout() {
	var order *struct{ total int }
	fmt.Println(order.total)
}

// The crashing frame is the code that panicked, not the middleware's recover or the runtime's panic path.
func TestAPanicReportsThePanickingFrameAsTheCrashSite(t *testing.T) {
	for _, crash := range []struct {
		name string
		run  func()
	}{{"explodeInCheckout", explodeInCheckout}, {"dereferenceInCheckout", dereferenceInCheckout}} {
		client, recorder := newRecordingClient(t)
		handler := client.Middleware(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) { crash.run() }))
		func() {
			defer func() { _ = recover() }()
			handler.ServeHTTP(httptest.NewRecorder(), httptest.NewRequest("GET", "/", nil))
		}()
		if last := lastFrame(recorder.all()[0]); !strings.HasSuffix(last, "."+crash.name) {
			t.Errorf("%s: crashing frame = %q", crash.name, last)
		}
	}
}

func TestACaptureContextReportsItsCallerAsTheCrashSite(t *testing.T) {
	client, recorder := newRecordingClient(t)
	client.CaptureExceptionContext(WithScope(context.Background()), errors.New("declined"))
	client.CaptureUnhandledContext(context.Background(), errors.New("declined"))
	for _, event := range recorder.all() {
		last := lastFrame(event)
		if !strings.HasSuffix(last, ".TestACaptureContextReportsItsCallerAsTheCrashSite") {
			t.Errorf("crashing frame = %q", last)
		}
	}
}

func TestARequestTrailFollowsThePackageTrailAndIsCapped(t *testing.T) {
	ClearScope()
	defer ClearScope()
	client, recorder := newRecordingClient(t)
	AddBreadcrumb(Breadcrumb{Message: "boot"})
	scope := ScopeFrom(WithScope(context.Background()))
	scope.AddBreadcrumb(Breadcrumb{Message: "r1"})
	client.dispatchIn(scope, event{Level: LevelInfo, Message: "short"})
	for i := 2; i <= 40; i++ {
		scope.AddBreadcrumb(Breadcrumb{Message: fmt.Sprintf("r%d", i)})
	}
	client.dispatchIn(scope, event{Level: LevelInfo, Message: "long"})

	events := recorder.all()
	if got := trail(events[0]); got != "boot r1" {
		t.Errorf("trail = %q, want the package crumb first", got)
	}
	long := strings.Fields(trail(events[1]))
	if len(long) != MaxBreadcrumbs || long[len(long)-1] != "r40" {
		t.Errorf("trail has %d crumbs ending %q, want %d ending r40", len(long), long[len(long)-1], MaxBreadcrumbs)
	}
}

// A caller changing its user or map after setting it does not change what the scope reports.
func TestAScopeKeepsCopiesOfWhatItIsGiven(t *testing.T) {
	client, recorder := newRecordingClient(t)
	ctx := WithScope(context.Background())
	user := &User{ID: "alice"}
	cart := map[string]any{"items": 2}
	ScopeFrom(ctx).SetUser(user)
	ScopeFrom(ctx).SetContext("cart", cart)
	user.ID, cart["items"] = "mallory", 9
	client.CaptureMessageContext(ctx, "after", LevelInfo)

	event := recorder.all()[0]
	items := event["contexts"].(map[string]any)["cart"].(map[string]any)["items"]
	if user := describe(event)[0]; user != "alice" || items != float64(2) {
		t.Errorf("user %q, cart items %v; want alice and 2", user, items)
	}
}

// Run under -race this fails without SetUser's lock.
func TestSettingTheUserWhileCapturingIsSafe(t *testing.T) {
	client, _ := newRecordingClient(t)
	ctx := WithScope(context.Background())
	var wg sync.WaitGroup
	for i := 0; i < 20; i++ {
		wg.Add(2)
		go func(i int) { defer wg.Done(); ScopeFrom(ctx).SetUser(&User{ID: fmt.Sprint(i)}) }(i)
		go func() { defer wg.Done(); client.CaptureMessageContext(ctx, "tick", LevelInfo) }()
	}
	wg.Wait()
}

// sdkSources names the SDK files a capture under the middleware passes through, listed rather than derived
// from isSDKFrame so the test does not share the rule it checks.
var sdkSources = map[string]bool{
	"requestscope_capture.go": true, "condux.go": true, "event.go": true, "stack.go": true,
}

func lastFrame(event map[string]any) string {
	value := event["exception"].(map[string]any)["values"].([]any)[0].(map[string]any)
	frames := value["stacktrace"].(map[string]any)["frames"].([]any)
	return frames[len(frames)-1].(map[string]any)["function"].(string)
}

func trail(event map[string]any) string {
	var messages []string
	for _, crumb := range event["breadcrumbs"].(map[string]any)["values"].([]any) {
		messages = append(messages, crumb.(map[string]any)["message"].(string))
	}
	return strings.Join(messages, " ")
}

// A scope a server shares across requests (an http.Server BaseContext) must not stop the second request's
// panic being reported: the reported mark is per request.
func TestASharedScopeStillReportsEveryRequestsPanic(t *testing.T) {
	client, recorder := newRecordingClient(t)
	shared := WithScope(context.Background())
	handler := client.Middleware(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		panic(errors.New("checkout failed"))
	}))
	for i := 0; i < 3; i++ {
		func() {
			defer func() { _ = recover() }()
			handler.ServeHTTP(httptest.NewRecorder(), httptest.NewRequest("GET", "/", nil).WithContext(shared))
		}()
	}
	if events := recorder.all(); len(events) != 3 {
		t.Errorf("got %d events for 3 panics", len(events))
	}
}

func TestTwoClientsNestedEachReportThePanic(t *testing.T) {
	first, firstRecorder := newRecordingClient(t)
	second, secondRecorder := newRecordingClient(t)
	handler := first.Middleware(second.Middleware(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		explodeInCheckout()
	})))
	func() {
		defer func() { _ = recover() }()
		handler.ServeHTTP(httptest.NewRecorder(), httptest.NewRequest("GET", "/", nil))
	}()
	if a, b := len(firstRecorder.all()), len(secondRecorder.all()); a != 1 || b != 1 {
		t.Fatalf("events = %d and %d, want 1 each", a, b)
	}
	// The outer client recovers the inner one's panic again; its crash site is still the handler's.
	for _, event := range []map[string]any{firstRecorder.all()[0], secondRecorder.all()[0]} {
		if last := lastFrame(event); !strings.HasSuffix(last, ".explodeInCheckout") {
			t.Errorf("crashing frame = %q", last)
		}
	}
}

// No frame of the SDK's own source rides a report, inlined or not (an inlined closure is named after its
// caller, so only the file tells).
func TestAMiddlewareReportCarriesNoSDKFrame(t *testing.T) {
	client, recorder := newRecordingClient(t)
	handler := client.Middleware(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		client.CaptureExceptionContext(r.Context(), errors.New("declined"))
		explodeInCheckout()
	}))
	func() {
		defer func() { _ = recover() }()
		handler.ServeHTTP(httptest.NewRecorder(), httptest.NewRequest("GET", "/", nil))
	}()
	for _, event := range recorder.all() {
		value := event["exception"].(map[string]any)["values"].([]any)[0].(map[string]any)
		for _, f := range value["stacktrace"].(map[string]any)["frames"].([]any) {
			if file := f.(map[string]any)["filename"].(string); sdkSources[path.Base(file)] {
				t.Errorf("SDK frame %s in %s", f.(map[string]any)["function"], file)
			}
		}
	}
}

func panicAgainWhileDeferring() {
	defer func() { panicInDefer() }()
	panic(errors.New("first"))
}

func panicInDefer() { panic(errors.New("second")) }

func recoverThenPanicAnew() {
	defer func() {
		_ = recover()
		panicAnew()
	}()
	panic(errors.New("first"))
}

func panicAnew() { panic(errors.New("brand new")) }

// The crash site is the panic the middleware recovered, the newest, even when an older one is still on
// the stack.
func TestAPanicDuringAnotherReportsTheNewestPanicsSite(t *testing.T) {
	for _, crash := range []struct {
		name string
		run  func()
	}{{"panicInDefer", panicAgainWhileDeferring}, {"panicAnew", recoverThenPanicAnew}} {
		client, recorder := newRecordingClient(t)
		handler := client.Middleware(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) { crash.run() }))
		func() {
			defer func() { _ = recover() }()
			handler.ServeHTTP(httptest.NewRecorder(), httptest.NewRequest("GET", "/", nil))
		}()
		if last := lastFrame(recorder.all()[0]); !strings.HasSuffix(last, "."+crash.name) {
			t.Errorf("%s: crashing frame = %q", crash.name, last)
		}
	}
}

func closeDuringPanic(client *Client) {
	defer func() { reportCloseError(client) }()
	panic(errors.New("unrelated"))
}

func reportCloseError(client *Client) { client.CaptureException(errors.New("close failed")) }

// A handled capture from a cleanup defer that recovers nothing keeps its own frames.
func TestACaptureDuringAPanicKeepsItsOwnFrames(t *testing.T) {
	client, recorder := newRecordingClient(t)
	func() {
		defer func() { _ = recover() }()
		closeDuringPanic(client)
	}()
	if last := lastFrame(recorder.all()[0]); !strings.HasSuffix(last, ".reportCloseError") {
		t.Errorf("crashing frame = %q", last)
	}
}

type orderError struct{ id string }

func (e *orderError) Error() string { return "order " + e.id }

// An Error method that panics (a nil pointer here) must not lose the report or change what the server
// recovers.
func TestATypedNilErrorPanicIsReportedAndPanicsAgainUnchanged(t *testing.T) {
	client, recorder := newRecordingClient(t)
	var nilOrder *orderError
	handler := client.Middleware(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		panic(nilOrder)
	}))
	var recovered any
	func() {
		defer func() { recovered = recover() }()
		handler.ServeHTTP(httptest.NewRecorder(), httptest.NewRequest("GET", "/", nil))
	}()
	if recovered != any(nilOrder) {
		t.Errorf("server recovered %v (%T), want the typed nil", recovered, recovered)
	}
	events := recorder.all()
	if len(events) != 1 {
		t.Fatalf("got %d events, want 1", len(events))
	}
	value := events[0]["exception"].(map[string]any)["values"].([]any)[0].(map[string]any)
	if value["type"] != "*condux.orderError" {
		t.Errorf("type = %v", value["type"])
	}
}

func indexPastTheEnd() { _ = []int{}[len(fmt.Sprint())+1] }

func writeToANilMap() {
	var totals map[string]int
	totals["order"]++
}

// An index out of range ends at the code that indexed; a nil map write ends in the runtime function it
// called, as toPanicSite says, since only the helpers that raise a panic are dropped.
func TestARuntimePanicsCrashSite(t *testing.T) {
	for _, crash := range []struct {
		run  func()
		want string
	}{{indexPastTheEnd, ".indexPastTheEnd"}, {writeToANilMap, "runtime.mapassign"}} {
		client, recorder := newRecordingClient(t)
		handler := client.Middleware(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) { crash.run() }))
		func() {
			defer func() { _ = recover() }()
			handler.ServeHTTP(httptest.NewRecorder(), httptest.NewRequest("GET", "/", nil))
		}()
		if last := lastFrame(recorder.all()[0]); !strings.Contains(last, crash.want) {
			t.Errorf("crashing frame = %q, want %q", last, crash.want)
		}
	}
}

// The SDK's own files are its frames; a package below it (testevent, the cmd) and its tests are not.
func TestIsSDKFrameIsTheSDKDirectoryAlone(t *testing.T) {
	cases := map[string]bool{
		sdkDir + "/stack.go":                      true,
		sdkDir + "/stack_test.go":                 false,
		sdkDir + "/testevent/testevent.go":        false,
		sdkDir + "/cmd/condux-test-event/main.go": false,
		path.Dir(sdkDir) + "/go-other/app.go":     false,
	}
	for file, want := range cases {
		if got := isSDKFrame(file); got != want {
			t.Errorf("isSDKFrame(%q) = %v, want %v", file, got, want)
		}
	}
}
