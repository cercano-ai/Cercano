# Pulse the main chat tab when input is needed

## Problem and goals

A user looking at another tab needs to know when there is a question to answer in the main chat. A question can stay open while the assistant or a delegated task does other work. Neither a stopped spinner nor the last sentence in a message reliably identifies that situation.

## Behavior

All interaction takes place in the main chat. Present the question or decision there, identify the originating task when applicable, and accept the user's answer there. Task tabs remain for observation. Closing or retiring a task tab must not lose a question that still needs an answer.

While the main chat is in the background and owns one or more open requests, its whole tab background continuously brightens and fades. Keep the label readable and its click target stable. Selecting the main chat pauses the pulse without acknowledging any request. Leaving resumes the pulse if a request remains. Do not switch tabs automatically or add a symbol. The existing error marker `!` and working spinner keep their meanings.

## Request lifecycle and constraints

The agent owns each request and gives it a stable identity. Opening a prose request makes its question visible in the main chat without ending the assistant's turn or waiting for the user's answer. Register structured prompts when they become actionable. Each decision retains its existing authority and blocking rules: the attention signal does not grant permission or change what must wait.

A decision closes on a valid response or when its source withdraws or invalidates it. For prose, the assistant identifies which request a human reply answers; it can withdraw a question that no longer applies. An unrelated user message, later assistant output, a host-generated continuation, a task completion, or tab focus does not resolve a question. Closing one request must not clear another.

On attach or reconnect, supply the current open requests and subsequent changes without a gap. Keep all request state only in agent memory. A new process starts empty, including prose; replay never restores actionability. Replayed events, stale subscriptions, duplicate replies, and concurrent clients must not reopen a closed request or resolve a request in a different conversation.

## Decisions

Use an explicit nonblocking `ask_user` operation for prose. Its trigger is a need for information, not an end of work. An optional offer is not an input request. Known decision and permission prompts signal this state directly.

| Consideration | Explicit request (chosen) | Classify finished replies |
|---|---|---|
| Timing | Visible when asked, even mid-turn | Waits for finished text |
| Cost and limitation | No second inference; the assistant must remember to ask explicitly | Adds inference; can catch unmarked text but can flag optional offers |

Use the main chat for all interaction, including requests from delegated tasks. Record the source for context, not as a second place to reply.

| Consideration | Main chat (chosen) | Task tab |
|---|---|---|
| Answer location | One consistent place, independent of task lifetime | Beside task output, but requires a second interaction surface |
| Completed task | Its tab can retire without hiding the question | Must retain or restore the task tab and route replies after completion |

## Acceptance example

With a task tab selected, a delegated task asks which release to target and then continues testing. The question appears once in the main chat and its tab pulses. Another question opens. The tests finish and the task tab can retire; neither question is cleared. In the main chat the user answers only the release question. The other question remains open, including after reconnect, and the pulse resumes when the user switches away. When the last request is handled, the pulse stops on all attached clients.

## Non-goals

No general unread indicator, classifier for arbitrary text, desktop notification, new reply surface, or change to task scheduling or approval policy.
