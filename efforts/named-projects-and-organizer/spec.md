# Named projects and conversation organizer

## Problem and motivation

The desktop groups chats by directory. One project can span several repositories and worktrees, while unrelated conversations can start in the same folder. A person who first opens the desktop after using the terminal can have hundreds of chats to file.

## Goals

Give each named project a stable identity independent of its name and paths. Store projects and membership on the agent. Each conversation belongs to at most one project. Show chats without membership in Unfiled, including existing terminal conversations. Do not convert folders into projects automatically. Preserve the working directory and repository information.

Support creation, rename, deletion, drag and drop, and a keyboard-accessible Move to project action, including moving back to Unfiled. Deleting a project returns its chats to Unfiled and never deletes them. Keep empty projects visible. A new chat started inside a project belongs to it and may use an optional default working directory that the user can override. Moving a chat never changes its directory. Keep pins independent, retain membership on archive and restore, and remember expansion locally per agent and project. New groups start closed.

## Organizer experience

Offer Organize projects once on first desktop use with existing unfiled history. Show counts and allow Not now. Do not start analysis on launch. Keep the organizer available from Projects and Unfiled after dismissal or successful use, including when new terminal chats appear. Do not repeat the invitation.

Use a centered, keyboard-accessible review window with three steps. First show the scope and settings for suggesting new projects, matching existing ones, including archived chats (off by default), and using saved recaps (off by default). Analyze only on request. Second, show editable suggestions grouped by existing or new project. Prefer suitable existing projects. Allow rename, merge, reassignment, exclusion of chats or groups, and leaving chats unfiled. Show uncertain matches under Needs review without numerical confidence scores. Third, summarize projects to create, chats to move and chats left unfiled. Only Apply changes writes the approved result. Back retains edits. Cancel, analysis failure and malformed suggestions leave the organization unchanged.

## Constraints and non-goals

The agent must validate access, project and conversation identities, eligibility and current state at apply time. Model output is a proposal, never authority to execute commands or write to the store. Reject stale or invalid changes without partial writes. Do not silently overwrite another client's edits. Repeated submission of the same operation must not duplicate changes. A failed operation adds no Undo step.

Keep manual organization available without a model. Preserve old clients' access to chats and existing directory information. Do not interrupt running work or change files, permissions, model assignments, prompts or conversation content. Project memory, shared documents, automatic filing without review and reorganization of already filed chats are out of scope.

## Decisions

### Information for suggestions

Use titles and folder names by default. Offer saved recaps only by explicit request for that analysis. Never read transcripts or files. Use existing project names and aggregate folder associations to suggest destinations without disclosing unrelated conversation text. Avoid full paths and credentials.

| | Titles and folders only | Optional saved recaps (chosen) |
|---|---|---|
| Cost | Fewer fields | Add a control and test exclusion |
| Risk | Ambiguous titles | More information leaves the agent when enabled |
| Reward | Small requests | Better context when needed |
| Side effects | More manual review | Larger requests when enabled |
| Best reason | Minimum disclosure | User controls additional context |
| Main drawback | No way to clarify vague titles | Recaps may be stale |

### Model routing

Add Project organizer to Routing in desktop and terminal. Match Compaction defaults (Secondary / Light). Copy saved Compaction overrides once on initialization, without replacing an existing organizer choice. Later edits or resets must not relink the routes. Apply global redirects normally. Do not use the foreground chat override or a separate model picker.

| | Local only | Dedicated route (chosen) |
|---|---|---|
| Cost | Require a local model | Add a route and initialize overrides once |
| Risk | Some users cannot analyze | Configured routing can send metadata to a provider |
| Reward | Data stays local | Works with the user's configured providers |
| Side effects | Requires local capacity | Inherits global routing policy |
| Best reason | Strict locality | Consistency with Compaction |
| Main drawback | Excludes hosted-only setups | Not necessarily local |

### Undo follows user actions

Use one chronological project action history, newest first. Applying an approved proposal, including all its project creations and moves, is one action. Each subsequent manual move is a separate action. Project creation, rename and deletion also count as individual actions. Editing a proposal before Apply does not add steps. Label Undo with the next action. Do not intercept normal text editing Undo.

| | Undo only the organizer batch | Undo project actions in reverse order (chosen) |
|---|---|---|
| Cost | Check for later changes per chat | Record reversible actions and batch boundaries |
| Risk | Partial results surprise users | Must distinguish newer external edits from edits already undone |
| Reward | Quick batch reversal | One Undo per user action |
| Side effects | Skips newer manual moves | Later actions are reversed before earlier ones |
| Best reason | Preserve manual edits in one click | Predictable sequence for mixed manual and assisted work |
| Main drawback | No single history for manual moves | More steps to reach an older action |

Acceptance example: apply a proposal that files 30 chats. Move two of those chats manually in two separate actions. The first Undo reverses only the second move. The second reverses only the first move. All 30 are now in their proposed destinations. The third restores all 30 to their original state and removes only projects created by the batch that are safe to remove. It must not reject the batch merely because the two moves changed revision numbers. If an external change makes an inverse unsafe, explain the conflict and leave the action and data intact. Never silently skip a chat or delete another client's work.
