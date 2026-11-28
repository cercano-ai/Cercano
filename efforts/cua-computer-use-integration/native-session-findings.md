# Native session findings — 2026-11-27

The user authorized needed tests. The bounded macOS fixture at `verification/computer-use-session` was independently rerun by the parent: exit 0, both directions returned exact 32-byte peer tokens. Zero/short requests returned success but were rejected for decoding. Same-user, inherited audit/session IDs matched. No credential access, screenshots, input, installation or configuration changes occurred. Fixture review prompted narrower cleanup claims and explicit fork-inheritance limitations. Checkpoint: `9a42d9bfbfa9`.

## Subsequent source investigation

Delegated read-only investigation reported these pinned Apple sources; this is source evidence, not proof of the exact implementation shipped in macOS 26.5:

- Security tag `Security-61439.140.12`, tree `69137e520532e175818418ad240a16f56684e8ad`: `OSX/libsecurity_authorization/lib/Authorization.cpp:40–60` implements `SessionGetInfo` using `AuditInfo`; `OSX/libsecurity_utilities/lib/ccaudit.cpp:54–67` uses `getaudit_addr` / `auditon`; `ccaudit.h:86–98` returns `ai_asid` from `sessionId()`.
- Source base: https://github.com/apple-oss-distributions/Security/tree/Security-61439.140.12
- XNU tag `xnu-11417.140.69`: `bsd/security/audit/audit_syscalls.c:427–442`, `audit_session.c:946–970`, and `bsd/bsm/audit.h:335–355` describe audit-session lookup and flags, not an unlocked intended desktop. `bsd/kern/uipc_usrreq.c:900–934` implements peer-token acquisition, not a desktop authority lease.
- Source base: https://github.com/apple-oss-distributions/xnu/tree/xnu-11417.140.69
- https://developer.apple.com/documentation/appkit/nsworkspace/sessiondidresignactivenotification and https://developer.apple.com/documentation/appkit/nsworkspace/sessiondidbecomeactivenotification describe user-session switching notifications through NSWorkspace.notificationCenter. They are not documented lock predicates or atomic dispatch barriers.

These findings explain the observed ID equality. They do not supersede the installed SDK's warning that session concepts are not necessarily congruous, establish current implementation correspondence, or establish peer-to-GUI authorization.

## Remaining architectural gate

No clean positive admission rule has yet been established for peer-to-intended-GUI-session binding and readiness/invalidation across lock and user switching. Same UID/ASID, graphic-access flags, console presence and login completion must not silently substitute for that rule. Native production authorization remains disabled pending a supported design and verification strategy. Additional test permission is not the missing prerequisite. A security-design review is needed before choosing an alternative; this report does not approve weaker semantics.

Native Windows testing also still needs an available Windows environment. Neither local-component acceptance nor integrated conversation-routing acceptance is complete. No push or landing occurred.
