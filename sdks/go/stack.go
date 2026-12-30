package condux

import (
	"path"
	"runtime"
	"strings"
)

// captureStack records the calling goroutine's stack at capture time (Go errors do not carry their own
// stack), as Sentry frames ordered oldest-first (the crashing frame last) — the order the relay's
// fingerprinter and issue detail expect. This SDK's own frames are dropped; standard-library frames are
// marked out-of-app. For a recovered panic (fromPanic) the recovering code is dropped too (toPanicSite). A
// capture during a panic that recovers nothing (a cleanup defer reporting its own error) passes false and
// keeps its own frames.
func captureStack(fromPanic bool) []frame {
	pcs := make([]uintptr, 64)
	n := runtime.Callers(2, pcs) // skip runtime.Callers + captureStack itself
	if n == 0 {
		return nil
	}
	var raw []runtime.Frame // newest first
	frames := runtime.CallersFrames(pcs[:n])
	for more := true; more; {
		var f runtime.Frame
		f, more = frames.Next()
		raw = append(raw, f)
	}
	if fromPanic {
		raw = toPanicSite(raw)
	}

	goroot := runtime.GOROOT()
	var out []frame
	for i := len(raw) - 1; i >= 0; i-- {
		if f := raw[i]; !isSDKFrame(f.File) {
			out = append(out, frame{
				Filename: f.File,
				Function: f.Function,
				Module:   packageOf(f.Function),
				Lineno:   f.Line,
				InApp:    frameInApp(f, goroot),
			})
		}
	}
	return out
}

// toPanicSite drops the recovering code from a stack (newest first): everything up to the newest
// runtime.gopanic this SDK did not raise (a nested middleware panics again after reporting), then the
// runtime functions that raised the panic on the program's behalf (a nil dereference, an index out of range),
// so the code that panicked is the crashing frame. A nil map write still ends in the runtime function it
// called. A stack with no such panic is returned whole. A recoverer of the application's that panics again
// inside the middleware is the newest panic, so it becomes the crash site: frames cannot tell it from a new
// panic raised while deferring.
func toPanicSite(raw []runtime.Frame) []runtime.Frame {
	for i, f := range raw {
		if f.Function != "runtime.gopanic" || (i+1 < len(raw) && isSDKFrame(raw[i+1].File)) {
			continue
		}
		rest := raw[i+1:]
		for len(rest) > 0 && isPanicHelper(rest[0].Function) {
			rest = rest[1:]
		}
		return rest
	}
	return raw
}

// isInApp reports whether a frame is the application's own code.
//
// Excludes the standard library by GOROOT, and dependencies by the module cache path. The second half
// brings Go into line with the rest of the fleet, which all exclude wherever their ecosystem installs
// dependencies: site-packages, /gems/, /vendor/, node_modules. Without it EVERY dependency counted as
// application code, and so did this SDK, whose own frames therefore entered the customer's grouping
// fingerprint and could be chosen as the culprit.
//
// A vendored build (vendor/ beside the source) is deliberately NOT excluded here: those files are inside
// the user's own tree and a path check cannot tell them from application code without guessing.
//
// A build that names its main module is read by inapp.go instead; this rule is for one that does not.
func isInApp(file string, goroot string) bool {
	if file == "" {
		return false
	}
	if goroot != "" && strings.HasPrefix(file, goroot) {
		return false
	}
	// The module cache where Go keeps it by default ($GOPATH/pkg/mod); a GOMODCACHE elsewhere is not
	// recognised. Matched as a path segment so a user directory merely called "mod" cannot collide.
	return !strings.Contains(file, "/pkg/mod/")
}

// sdkDir is the directory of this SDK's source, as frames name it (compiled paths, trimmed or not alike).
var sdkDir = func() string {
	_, file, _, _ := runtime.Caller(0)
	return path.Dir(file)
}()

// isSDKFrame reports whether a frame is this SDK's own code, which is dropped from the reported stack.
// Matched on the source file, since an inlined closure takes its caller's function name; the SDK's own
// tests are kept.
func isSDKFrame(file string) bool {
	return path.Dir(file) == sdkDir && !strings.HasSuffix(file, "_test.go")
}

// isPanicHelper reports whether fn is a runtime function that raises a panic on the program's behalf.
func isPanicHelper(fn string) bool {
	return strings.HasPrefix(fn, "runtime.panic") || strings.HasPrefix(fn, "runtime.goPanic") ||
		fn == "runtime.sigpanic"
}

// packageOf extracts the package path from a runtime function name like
// "github.com/acme/app/pkg.(*T).Method" → "github.com/acme/app/pkg".
func packageOf(fn string) string {
	slash := strings.LastIndex(fn, "/")
	dot := strings.Index(fn[slash+1:], ".")
	if dot < 0 {
		return fn
	}
	return fn[:slash+1+dot]
}
