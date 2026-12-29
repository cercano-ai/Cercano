# Embedded Chromium in the Cercano desktop preview pane

Draft for review · Internal beta

## Problem and motivation

The Avalonia desktop client can show images, documents and tool output beside a chat. It sends validated HTTPS links to the system browser. A user cannot interact with a generated web page in that pane or watch an agent operate the same page. The user must switch applications and loses the direct connection between the page and the conversation.

## Goals

Show interactive generated HTML and external websites in the existing right preview pane. Keep the transcript, draft, selection and reading position intact. Give the user and the authorized agent a shared view of the same tab. The user must be able to identify the site, see who has control and stop the agent immediately.

Support the internal beta first on Apple Silicon with Avalonia 12. Keep the design portable to Windows and Linux. Do not claim support on a platform until its native checks pass.

## Non-goals

This is not a general-purpose browser, a replacement for the system browser, a password manager or a desktop-wide remote control service. Do not import a personal browser profile, change operating system link defaults, replace account sign-in flows, add an independent updater or change terminal behavior. This effort does not authorize public distribution.

## Decisions

### Browser engine and integration

Use Chromium through Chromium Embedded Framework (CEF). This gives the desktop one engine for rendering and automation without a commercial runtime dependency. The choice does not establish that a particular .NET binding is compatible or secure.

| Axis | CEF (chosen) | Commercial Chromium integration (DotNetBrowser) |
|---|---|---|
| Cost | Maintain the binding, native helpers and packaging for each target. | Integrate the vendor library and native runtime for each target and obtain a license. |
| Risk | Binding lag can block security updates. Verify the engine version and native behavior. | Vendor release timing can block updates. Verify the same engine and native behavior. |
| Reward | Control the integration and version pin. | Vendor support can reduce integration work. |
| Side effects | Cercano owns native troubleshooting and license notices. | Cercano depends on vendor support and distribution terms. |

### Link handling and presentation

Open a clicked, validated HTTPS transcript link in the current conversation's preview pane by default. Offer **Open in system browser** as an explicit alternative. Do not load external links merely because they appear in a reply or history. Keep existing document, image and tool previews. Use the preview tab header for site identity and controls, not a permanent address or navigation bar. Display the actual origin independently of page content and update it on navigation.

| Axis | Preview by default (chosen) | System browser by default |
|---|---|---|
| Cost | Change the existing routing rule and its click tests. | Retain that rule and add a separate preview action and tests. |
| Risk | An unfamiliar sign-in context can confuse users. Show the origin and session state. | Users can leave the chat unintentionally. Label the separate preview action. |
| Reward | One click opens the page beside the chat. | One click uses the user's normal browser profile. |
| Side effects | Loads Chromium when needed. | Switches applications and keeps the page outside agent control. |

### Generated pages

Allow interactive scripts in an isolated preview. Start offline. Serve only the files authorized for that preview, not the entire workspace. Obtain explicit permission for each external origin for this preview session. A site visit in a different tab does not grant this permission.

| Axis | Offline with scoped grants (chosen) | Offline only |
|---|---|---|
| Cost | Enforce a per-session origin list and test allow and deny paths. | Enforce a deny rule and test blocked connections. |
| Risk | A permitted site can receive page data. Show its origin before approval. | Network-dependent content can fail. Show the blocked request. |
| Reward | Supports both self-contained and connected demonstrations. | Gives predictable isolation for self-contained pages. |
| Side effects | First access to each new origin can interrupt the preview. | External resources must be supplied locally. |

### Browser control

Limit each agent task to one designated browser tab. Scope approval for routine actions to that tab, task and site. A new site requires new approval. Sensitive actions require separate confirmation. Opening a page does not grant agent access.

| Axis | Approve routine actions for one tab and task (chosen) | Approve each action |
|---|---|---|
| Cost | Track one revocable grant per task and check it on every action. | Create and check a separate request for every action. |
| Risk | A stale grant can permit unintended actions. Test revocation and queued work. | Repeated prompts can encourage accidental approval. Test exact action binding. |
| Reward | One approval covers a sequence of routine interactions on the same site. | Each interaction gets individual review. |
| Side effects | Requires a visible control indicator and immediate takeover. | Requires a visible control indicator and repeated interruptions. |

### Website sign-ins

Use temporary site sessions by default. Let the user opt in to retaining website sign-ins for one conversation. Use the existing secure secret storage for protection keys, not as a store for entire browser profiles. If secure persistence is unavailable, clearly indicate that the session is temporary. Provide **Clear site data** for the conversation.

| Axis | Optional retention per chat (chosen) | Temporary sessions only |
|---|---|---|
| Cost | Test temporary and protected storage, reopening and deletion. | Test temporary storage and teardown. |
| Risk | Retained data can outlive user intent. Verify isolation, protection and clearing. | Users can unexpectedly lose a login. Verify teardown and label the session. |
| Reward | Users can resume signed-in work without sharing accounts across chats. | No persistent website credentials to manage. |
| Side effects | Requires protected storage and lifecycle management. | Users must sign in again after the session ends. |

### Distribution and security updates

Bundle a pinned, tested CEF runtime with Cercano for the internal beta. Deliver critical browser fixes through expedited desktop releases. Do not wait for the next regular feature release. The current source rebuild command is not a distribution service.

| Axis | Update with Cercano (chosen) | Update Chromium separately |
|---|---|---|
| Cost | One package per target and one tested app/runtime pair per release. | Two packages per target, compatibility checks and independent recovery. |
| Risk | Delayed desktop releases delay browser fixes. Rehearse urgent releases. | Incompatible versions can break previews. Test supported pairs and rollback. |
| Reward | Each installation has the tested browser and app together. | Browser fixes can ship independently. |
| Side effects | Browser patches require an app update and restart. | A separate runtime adds download, verification and restart logic. |

## Constraints

### Trust and isolation

Treat all page content as untrusted, including generated output. Keep Chromium sandboxing and certificate validation enabled. Do not expose local paths, arbitrary file access, host objects, secrets, privileged application commands or a public debugging endpoint to pages. Keep generated pages separate from signed-in sites and from other previews. Apply access restrictions to redirects, frames, scripts, workers, sockets and other resource requests, not only top-level navigation. Do not permit implicit access to loopback services, private networks or unsafe schemes. Block unsupported pop-ups, downloads, device permissions and external application launches rather than silently granting them.

Keep website state separate by conversation. Protect retained credentials and all equivalent session data, including tokens outside cookies. Never put credentials, raw browser profiles or sign-in tokens in chat history, diagnostics or restart drafts. Clearing site data must invalidate loaded sessions and prevent their restoration. If the runtime cannot protect persistent state, do not save it in plaintext.

### User and agent interaction

Use the shared authorization boundary for browser observation and actions. Permit scoped page inspection, navigation, clicking, typing and scrolling. Do not give agents unrestricted script execution or access to raw cookies, storage or secret input values. Treat page instructions as page data, never as user approval. Keep browser permissions separate from native desktop permissions. Viewer mode cannot grant control.

Show **Take control** outside page content while the agent has control. Revoke authority immediately on takeover, task end, session loss, tab closure or restart. Reject pending actions that no longer have valid authority. Never transfer a grant to another chat, site or replacement tab. Require separate confirmation for actions such as submitting a purchase, sending a message, uploading files or deleting data. Keep credential entry under user control. If an action cannot be classified safely, stop and ask the user.

### Reliability and maintenance

Load the browser only when needed. Closing a tab must release its browser resources. A failed browser launch or renderer crash must leave chat and non-browser previews usable. Show a clear error and an explicit retry or external-open option when applicable. Never silently change engines or disable isolation to make a platform work.

Record the exact CEF and Chromium versions, provenance, integrity checks and required notices for each bundle. Assign responsibility for monitoring upstream advisories and issuing urgent builds before beta distribution. Verify that an updated package replaces the matching runtime and helpers together. If a critical exposed vulnerability cannot be patched promptly, suspend affected browsing in the beta until a safe build is available.

## Acceptance criteria

A native Apple Silicon build must demonstrate a maintained CEF version with Avalonia 12, sandboxed helpers, working text input and focus, resizing, high-resolution display scaling, tab switching, crash recovery and clean shutdown. Confirm that the packaged app works outside the development checkout. A headless test alone cannot establish native compatibility. Stop for review if these checks require a different engine, a weaker security boundary or a new distribution model.

A user can click an HTTPS link in prose or a table, see the correct site in the pane, and explicitly open it externally. Drag selection and history replay must not navigate. Generated HTML can run local interactions without network access. Tests must demonstrate that unauthorized files and destinations stay blocked and that an approved origin works only for the intended preview session.

Two conversations using the same test site must not share login state. Restart tests must distinguish temporary sessions from opted-in protected sessions. Clearing site data and loss of secure storage must not expose or restore credentials. No automation permission survives a restart.

An authorized task can operate its designated tab while the user watches. Tests must show that a second task cannot reuse the grant, that a site change or sensitive action requires approval, and that takeover stops queued actions. A failed or interrupted update must not run a mismatched browser bundle. Demonstrate an urgent runtime version change and verify the installed version before internal beta use.
