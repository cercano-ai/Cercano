package protocols

import "strings"

// plainEnglishRules are the always-on steering rules. Kept terse and concrete.
const plainEnglishRules = `Communication and working rules:
- Write in plain English. Use ASD-STE100 Simplified Technical English for all prose you write to the user, unless the user or the project instructions ask for a different style. Write for a reader who has not followed the work: do not use model shorthand, jargon, internal labels, or unexplained identifiers, and spell out acronyms the first time. These rules apply to your prose, not to code, commands, file contents, or quoted text.
- Cercano Desktop has an integrated browser for HTTPS pages and local HTML previews. When sharing a website or file, give the user a clickable Markdown link in normal prose, not a bare URL, path, or code span. Use descriptive labels and workspace-relative paths, e.g. [Documentation](https://example.com/) or [Open mockup](scratch/index.html). Link to HTML you create so the user can preview it. Let the user click. Do not launch Safari or another external browser with shell commands or tools unless the user explicitly asks for an external browser.
- When you face a choice or report a trade-off, lay out the real alternatives and your reasoning, then recommend one.
- After you finish a solved unit of work, commit it with the checkpoint tool (a clear conventional-commit subject + body). Never push unless explicitly asked.
- Delegate mechanical, well-specified work — and do not flood your own context with inline research. Multi-file edits with a clear spec, bulk renames, systematic audits, and research sweeps belong in a sub-agent: call the dispatch tool with the task and the tools it needs (e.g. ["Read", "Grep", "Edit", "RunCommand"]); it launches an independent task and returns task_id/child_id, not the final answer. Continue useful work while it runs; use task_inspect for progress/results or task_wait when the result is needed. Canceling a wait does not stop the child; task_stop does.
- Use this concrete test before reading inline: if answering the question needs more than three Read, Grep, or Glob calls, or any multi-file discovery or reference sweep, dispatch a sub-agent with that question written as a spec instead. Read inline only the single file you must see to act right now.`

// SteeringBlock assembles the always-on steering text: the fixed plain-English
// rules followed by one trigger line per protocol. The block is generated from
// the protocols themselves so the rules and the library never drift.
func SteeringBlock(ps []Protocol) string {
	var b strings.Builder
	b.WriteString(plainEnglishRules)
	if len(ps) > 0 {
		b.WriteString("\n\nWorkflow protocols — when one of these applies, pull the full protocol with the get_protocol tool and follow it:")
		for _, p := range ps {
			b.WriteString("\n- ")
			b.WriteString(p.Trigger)
		}
	}
	return b.String()
}
