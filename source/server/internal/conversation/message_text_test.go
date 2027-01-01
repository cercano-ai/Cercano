package conversation

import "testing"

func TestMessageTextLeavesOutEverythingButMessages(t *testing.T) {
	for name, c := range map[string]struct {
		role, content, blocks, want string
	}{
		"plain":                  {"user", "hello", "", "hello"},
		"split reply":            {"assistant", "", `[{"type":"text","text":"one "},{"type":"tool_use","id":"x","input":{}},{"type":"text","text":"two"}]`, "one two"},
		"user image":             {"user", "", `[{"type":"image","image_data":"x"}]`, "[Image omitted]"},
		"tool image":             {"user", "x", `[{"type":"tool_result","content":"x"},{"type":"image","image_data":"x"}]`, ""},
		"image before result":    {"user", "x", `[{"type":"image","image_data":"x"},{"type":"tool_result","content":"x"}]`, ""},
		"unknown block in input": {"user", "x", `[{"type":"new"},{"type":"text","text":"x"}]`, ""},
		"case variant key":       {"assistant", "x", `[{"type":"text","Text":"x"}]`, ""},
		"no block array":         {"assistant", "x", `null`, ""},
		"system":                 {"system", "x", "", ""},
		"plan run":               {"system", ExecutionMarker + "\nprivate plan", "", ExecutionMarker},
		"unknown role":           {"new", "x", "", ""},
		"child results":          {"user", "", `[{"type":"text","text":"` + ChildOutcomesPrefix + ` x"}]`, ""},
		"summary":                {"user", SummaryPrefix + "Goal: x", "", ""},
	} {
		if got := MessageText(Turn{Role: c.role, Content: c.content, BlocksJSON: c.blocks}); got != c.want {
			t.Errorf("%s: %q, want %q", name, got, c.want)
		}
	}
}
