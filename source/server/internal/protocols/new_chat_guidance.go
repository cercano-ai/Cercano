package protocols

// newChatAndProjectRootGuidance is shared by planning-mode and executing-plans:
// both describe the approval → execution handoff.
const newChatAndProjectRootGuidance = `
### Project root and paths

For a nested project, one inside the conversation folder (for example a Git
repository in ` + "`app/`" + ` under a non-Git workspace), pass ` + "`project_root`" + ` to
` + "`request_plan_approval`" + `. ` + "`project_root`" + ` is relative to the conversation
folder (omit it, or use ` + "`.`" + `, when the project is the conversation folder itself); it is
never guessed. ` + "`effort`" + `, ` + "`spec_path`" + `, and ` + "`plan_path`" + ` are relative to the
project, not to the conversation folder: use ` + "`efforts/<slug>/plan.md`" + `, not
` + "`app/efforts/<slug>/plan.md`" + `. Use the same project-relative paths with
` + "`request_autonomous_execution`" + `.

### Executing in a new chat

Only when the user explicitly asks to execute the approved plan in a new chat,
call ` + "`request_autonomous_execution`" + ` with ` + "`destination: new_chat`" + ` and the usual
run brief. The prompt then offers only the new chat: it starts in a new worktree
at the approved commit for Git projects, or in the same project folder
otherwise, and runs autonomously there while this chat stays free. Omit
` + "`destination`" + ` for the ordinary choice.

A requested new chat has no fallback. If one cannot be offered (for example this
session cannot start new chats, or the plan files changed since approval), if the
user declines, or if the user answers with an in-place Allow, the request is
refused with the reason and Nothing executes. Report the reason to the user and
ask how to proceed; do not start the plan in this chat, and never substitute
` + "`dispatch`" + ` or manual step-by-step execution for the requested new chat.
`
