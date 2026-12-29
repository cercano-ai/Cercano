# Transcript and previews

## Current beta

- Tool activity stays in chronological order. Consecutive calls can be folded inline; prose breaks a group. Expand with the caret, or choose **Examine in preview** for the ordered calls in the right pane without changing inline expansion. Expand call details to load them; raw output is available separately when present.
- Supported Markdown tables render headers and cells. Long cells wrap and wide tables scroll horizontally within the row. **Cmd/Ctrl+F** searches the loaded transcript of the visible chat or task, not every saved conversation.
- Click a supported reply image thumbnail to open it in the same right pane as tool previews. Switch between preview tabs without replacing the transcript. **Fit**, **100%** and zoom are available for images; external opening is a separate action.
- Auto-open applies to eligible local image references presented by a completed live assistant reply, with files written around the turn or later. It does not scan the workspace or pull images from tool output or replay of saved history. It respects a hidden pane and a preview tab selected during that turn. Missing or disallowed paths may not resolve.

See the [internal beta guide](../README.md) for navigation, queue and troubleshooting. Implementation and window cases include `ToolPreview.cs`, `ReplyImageAutoOpen.cs`, `ToolPreviewWindowTests`, `MarkdownTableWindowTests` and `ReplyImageAutoOpenWindowTests`.

## Historical layout studies

The study combined A’s chronological order, B’s inline disclosure, and C’s optional inspection pane. These mockups show proposed interactions, not distinct modes of the live client. Review-era reports of literal table pipes and missing reply-image previews describe the study, not the current beta.

- [A · Inline activity](A.png)
- [B · Compact activity](B.png) and [expanded view](B-open.png)
- [C · Activity in the right pane](C.png)
- [Typography study](chat-fonts.png)
- [Sidebar baseline from the study](sidebar-current.png) and [sidebar options](sidebar-options.png)
