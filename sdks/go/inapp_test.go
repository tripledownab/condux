package condux

import (
	"runtime/debug"
	"strings"
	"testing"
)

// The rule applied to a real stack, with and without -trimpath. CI runs this test on Go 1.26 both ways:
// a test binary records its build information only from Go 1.24, and an older one keeps the path rule.
func TestCaptureStackMarksOnlyApplicationFrames(t *testing.T) {
	// The frames below read the same under either rule, so check which one is in use: a build that names
	// its main module must use the module rule.
	if info, ok := debug.ReadBuildInfo(); ok && info.Main.Path != "" && buildModules() == nil {
		t.Errorf("the build names its main module %q but keeps the path rule", info.Main.Path)
	}
	frames := captureStack(false)
	var sawTest, sawRuntime bool
	for _, f := range frames {
		switch {
		case strings.HasSuffix(f.Filename, "inapp_test.go"):
			sawTest = true
			if !f.InApp {
				t.Errorf("the test's own frame %q is not in-app", f.Filename)
			}
		case strings.HasPrefix(f.Function, "runtime.") || strings.HasPrefix(f.Function, "testing."):
			sawRuntime = sawRuntime || strings.HasPrefix(f.Function, "runtime.")
			if f.InApp {
				t.Errorf("standard library frame %s (%q) is in-app", f.Function, f.Filename)
			}
		}
	}
	if !sawTest || !sawRuntime {
		t.Fatalf("expected the test frame and a runtime frame in %+v", frames)
	}
}

// A build as the toolchain records it: the main module, a versioned dependency, one nested under the
// main module's path, a module of the same go.work (dotless, at (devel)), a replace pointing at a
// directory, a replace pointing at another version, and a dependency whose last path element has a dot.
func recordedBuild() *debug.BuildInfo {
	return &debug.BuildInfo{
		Main: debug.Module{Path: "example.com/app", Version: "(devel)"},
		Deps: []*debug.Module{
			{Path: "golang.org/x/sync", Version: "v0.10.0"},
			{Path: "example.com/app/plugins", Version: "v1.2.0"},
			{Path: "shared", Version: "(devel)"},
			{Path: "example.com/lib", Version: "v0.0.0", Replace: &debug.Module{Path: "../lib", Version: "(devel)"}},
			{Path: "example.com/fork", Version: "v1.0.0", Replace: &debug.Module{Path: "example.com/myfork", Version: "v1.0.1"}},
			{Path: "gopkg.in/yaml.v3", Version: "v3.0.1"},
			nil,
		},
	}
}

func TestModuleRuleReadsFunctionsByModule(t *testing.T) {
	rule := toModuleRule(recordedBuild())
	if rule == nil {
		t.Fatal("a build with a main module has no module rule")
	}
	cases := []struct {
		name     string
		function string
		want     bool
	}{
		{"the main package", "main.main", true},
		{"a main module package", "example.com/app/internal/checkout.(*Order).Place", true},
		{"a main module closure", "example.com/app/internal/h.Run.func1", true},
		{"the main module's root package tested from outside", "example.com/app_test.TestCheckout", true},
		{"a dependency's root package tested from outside", "golang.org/x/sync_test.TestX", false},
		{"a versioned dependency", "golang.org/x/sync/errgroup.(*Group).Go.func1", false},
		{"a dependency nested under the main module's path", "example.com/app/plugins.Load", false},
		{"a dotless module of the same go.work", "shared.S", true},
		{"a replace that points at a directory", "example.com/lib.Call", true},
		{"a replace that points at another version", "example.com/fork/sub.F", false},
		{"cgo glue of a dependency", "golang.org/x/sync._Cfunc_viaC", false},
		{"cgo export glue, which names no package", "_cgoexp_24e98ae839a1_mainCB", false},
		{"the equality function of a main package type", "type:.eq.main.MT", true},
		{"the equality function of a main module type", "type:.eq.example.com/app/internal/checkout.Order", true},
		{"the equality function of a dependency type", "type:.eq.golang.org/x/sync/errgroup.Group", false},
		{"a dependency with a dot in its last element, escaped", "gopkg.in/yaml%2ev3.(*parser).parse", false},
		{"the standard library", "runtime.goexit", false},
		{"a nested standard library package", "net/http.(*conn).serve", false},
		{"a package whose path starts with the main module's", "example.com/application.F", false},
		{"no function", "", false},
	}
	for _, c := range cases {
		if got := rule.isInApp(c.function); got != c.want {
			t.Errorf("%s: isInApp(%q) = %v, want %v", c.name, c.function, got, c.want)
		}
	}
}

// The main module's own path may have a dotted last element too.
func TestModuleRuleMatchesAnEscapedMainModule(t *testing.T) {
	info := recordedBuild()
	info.Main.Path = "example.com/app.v2"
	if !toModuleRule(info).isInApp("example.com/app%2ev2.Run") {
		t.Error("the escaped main module's function is not in-app")
	}
}

// With no main module to anchor on, the path rule stays.
func TestModuleRuleNeedsAMainModule(t *testing.T) {
	noMain := recordedBuild()
	noMain.Main.Path = ""
	if toModuleRule(noMain) != nil {
		t.Error("a build with no main module got a module rule, want the path rule")
	}
}
