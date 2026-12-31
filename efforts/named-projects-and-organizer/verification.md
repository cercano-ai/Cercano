# Named projects and organizer verification

All data was synthetic. The end-to-end test used the desktop window, a temporary Go agent on loopback, a temporary database and a fake model. No live account or personal history was needed.

## Verified

- Migration and reopening, unchanged working folders, project ownership checks, rollback and retry. The installed-agent transport test passed twice with the race detector. A separate test checks that the temporary filing permission ends on commit and rollback.
- Compatibility tests used old and new clients, simultaneous clients, lost replies and a clean restart. These are not process-crash simulations.
- The organizer, conversation and server packages passed focused Go race tests. An isolated copy of the staged server changes passed `go vet` and 22 organizer tests. The separate desktop build passed 19 organizer unit tests and 25 organizer/help window tests.
- The final focused runs passed 87 desktop unit tests and 52 project and organizer window tests. Nine editing tests cover keyboard focus, scope reset, group display, renamed menu entries, exact preview counts, Back, conflicts, retries and double submission. It skipped the opt-in screenshot test, run separately. `OrganizerEndToEndWindowTests` used the real count, analysis and reviewed Apply calls. Opening did not call the model. Of 32 chats, 30 went to three projects. Undo reversed the second manual move, then the first, then the batch. After reapplying and adding four terminal chats, the next analysis excluded the filed 30 and reused existing projects. All chat directories were unchanged.
- The six sidebar captures cover light and dark, normal and narrow widths, and increased zoom. Headless pointer and keyboard checks include drag and drop, context menus, editor Undo and workspace switches.

## Limits

- Native operating-system drag and drop, a keyboard-only review on a physical desktop, and native editor Undo were not manually verified. The automated window tests use Avalonia headless input. No live provider was tested. The end-to-end fixture was exercised on macOS, not Windows.
- Two intermittent desktop unit failures in broader runs did not reproduce when rerun individually. The focused results above are not a claim that all suites pass on every platform.
- Unrelated work remains in this shared checkout. Mixed files were staged by scoped changes and tested in separate copies. No push or merge was requested.
