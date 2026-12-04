package desktop

import (
	"context"
	"os"
	"testing"
)

func TestAppNameFromPath(t *testing.T) {
	for in, want := range map[string]string{
		"/System/Applications/Calculator.app/Contents/MacOS/Calculator":                                         "Calculator",
		"/Applications/Google Chrome.app/Contents/Frameworks/Helpers/Google Chrome Helper.app/Contents/MacOS/x": "Google Chrome",
		"/usr/bin/python3": "python3",
	} {
		if got := appNameFromPath(in); got != want {
			t.Errorf("appNameFromPath(%q) = %q, want %q", in, got, want)
		}
	}
}

// The allowlist refuses before any driver is started (driver path is bogus).
func TestRestrictToAppsRefusesOtherApps(t *testing.T) {
	s := NewSession("/nonexistent/cua-driver")
	s.RestrictToApps([]string{"Calculator", "TextEdit.app"})
	ctx := context.Background()
	self := int64(os.Getpid()) // the test binary: not an allowed app
	one := 1
	for name, f := range map[string]func() (Result, error){
		"observe": func() (Result, error) { return s.Observe(ctx, self, 1, 0) },
		"click":   func() (Result, error) { return s.Click(ctx, Target{PID: self, WindowID: 1, Element: &one}, "", false) },
		"type":    func() (Result, error) { return s.TypeText(ctx, Target{PID: self}, "x") },
		"keys":    func() (Result, error) { return s.Keys(ctx, Target{PID: self}, []string{"return"}) },
		"launch":  func() (Result, error) { return s.LaunchApp(ctx, "Messages", "") },
		"launchb": func() (Result, error) { return s.LaunchApp(ctx, "", "com.tinyspeck.slackmacgap") },
	} {
		r, err := f()
		if err != nil || !r.Refused {
			t.Errorf("%s: want refusal, got err=%v result=%+v", name, err, r)
		}
	}
	if s.conn != nil || s.daemon != nil {
		t.Fatal("refusals must not start the driver")
	}
}
