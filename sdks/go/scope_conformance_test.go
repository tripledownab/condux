package condux

import (
	"bufio"
	"context"
	"encoding/json"
	"io"
	"net/http"
	"os"
	"sort"
	"strings"
	"sync"
	"testing"
)

// Drives sdks/conformance/scope-layers.tsv: how a request scope layers over the package scope, in every
// SDK that has one. A symlink inside the module for the reason backoffFixture gives.
const scopeLayersFixture = "testdata/scope-layers.tsv"

const none = "<none>"

// lockedRecorder records every event body; safe for the concurrent requests the request-scope tests send.
type lockedRecorder struct {
	mu     sync.Mutex
	events []map[string]any
}

func (r *lockedRecorder) RoundTrip(req *http.Request) (*http.Response, error) {
	body, _ := io.ReadAll(req.Body)
	var event map[string]any
	_ = json.Unmarshal(body, &event)
	r.mu.Lock()
	r.events = append(r.events, event)
	r.mu.Unlock()
	return &http.Response{StatusCode: 202, Header: http.Header{}, Body: io.NopCloser(strings.NewReader(""))}, nil
}

func (r *lockedRecorder) all() []map[string]any {
	r.mu.Lock()
	defer r.mu.Unlock()
	return append([]map[string]any(nil), r.events...)
}

func newRecordingClient(t *testing.T) (*Client, *lockedRecorder) {
	t.Helper()
	recorder := &lockedRecorder{}
	client, err := New(Options{DSN: testDSN, Transport: recorder, DisableModules: true})
	if err != nil {
		t.Fatalf("New: %v", err)
	}
	return client, recorder
}

func TestScopeLayersConformance(t *testing.T) {
	file, err := os.Open(scopeLayersFixture)
	if err != nil {
		t.Fatalf("open %s: %v", scopeLayersFixture, err)
	}
	defer file.Close()
	var rows [][]string
	scanner := bufio.NewScanner(file)
	for scanner.Scan() {
		if line := scanner.Text(); strings.TrimSpace(line) != "" && !strings.HasPrefix(line, "#") {
			rows = append(rows, strings.Split(line, "\t"))
		}
	}
	// A fixture that failed to load reads exactly like one every case passed, so a floor is asserted.
	if len(rows) < 15 {
		t.Fatalf("%s looks truncated: %d case(s)", scopeLayersFixture, len(rows))
	}
	defer ClearScope()

	for _, row := range rows {
		name, process, request := row[0], row[1], row[2]
		t.Run(name, func(t *testing.T) {
			client, recorder := newRecordingClient(t)
			ClearScope()
			applySteps(nil, process)
			ctx := WithScope(context.Background())
			applySteps(ScopeFrom(ctx), request)
			client.CaptureMessageContext(ctx, "inside", LevelInfo)
			client.CaptureMessage("after", LevelInfo)

			events := recorder.all()
			inside, after := describe(events[0]), describe(events[1])
			if want := [3]string{row[3], row[4], row[5]}; inside != want {
				t.Errorf("inside the request: got %v, want %v", inside, want)
			}
			if want := [3]string{row[6], row[7], row[8]}; after != want {
				t.Errorf("after: got %v, want %v", after, want)
			}
		})
	}
}

// applySteps applies a fixture row's steps to scope, which is nil for the package scope: a nil *Scope's
// methods write the package scope, which is what that row means.
func applySteps(scope *Scope, steps string) {
	if steps == none {
		return
	}
	for _, step := range strings.Split(steps, ",") {
		if step == "clear" {
			scope.Clear()
			continue
		}
		target, value, _ := strings.Cut(step, "=")
		cleared := value == ""
		switch {
		case target == "user" && cleared:
			scope.SetUser(nil)
		case target == "user":
			scope.SetUser(&User{ID: value})
		case strings.HasPrefix(target, "tag:") && cleared:
			scope.RemoveTag(strings.TrimPrefix(target, "tag:"))
		case strings.HasPrefix(target, "tag:"):
			scope.SetTag(strings.TrimPrefix(target, "tag:"), value)
		case strings.HasPrefix(target, "ctx:") && cleared:
			scope.SetContext(strings.TrimPrefix(target, "ctx:"), nil)
		case strings.HasPrefix(target, "ctx:"):
			scope.SetContext(strings.TrimPrefix(target, "ctx:"), map[string]any{"value": value})
		default:
			panic("unknown step " + step)
		}
	}
}

// describe reads an event's user id, tags and context names in the fixture's notation. A user key holding
// null reads as "null", matching no expectation.
func describe(event map[string]any) [3]string {
	result := [3]string{none, none, none}
	if raw, present := event["user"]; present {
		result[0] = "null"
		if user, ok := raw.(map[string]any); ok {
			result[0], _ = user["id"].(string)
		}
	}
	if tags, ok := event["tags"].(map[string]any); ok {
		pairs := make([]string, 0, len(tags))
		for key, value := range tags {
			pairs = append(pairs, key+"="+value.(string))
		}
		sort.Strings(pairs)
		result[1] = strings.Join(pairs, ",")
	}
	if contexts, ok := event["contexts"].(map[string]any); ok {
		names := make([]string, 0, len(contexts))
		for name := range contexts {
			names = append(names, name)
		}
		sort.Strings(names)
		result[2] = strings.Join(names, ",")
	}
	return result
}
