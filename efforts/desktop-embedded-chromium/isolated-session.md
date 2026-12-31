# Isolated Mac session — blocked before launch

Do not use the old shared shortcut. It runs an older package. No user switch is needed now.

## Compatibility finding

`otool -arch arm64 -ov` shows two definitions of `ExtensionDropdownHandler` in `__objc_classlist`. [Avalonia 12.2.2](https://github.com/AvaloniaUI/Avalonia/blob/12.2.2/native/Avalonia.Native/src/OSX/StorageProvider.mm) uses `fileTypeLists:` and `fileUTTypeLists:` (32-byte instances); the embedded Chromium library uses `fileExtensionLists:` (24 bytes). File dialogs can select an incompatible class. Symbol listings alone miss the stripped framework. No supported update or flag was found. Prefer an upstream class prefix and a verified package update. A custom native dependency or a separate browser process requires review. Do not suppress the warning or patch signed binaries.

## Build and inspect without running

From `source/clients/desktop.nativecheck/cef`, run `bash build.sh /absolute/path/to/verified-archive.tar.xz`. The archive is for isolated testing only. Use the printed executable path to locate the enclosing `cefsimple.app`. Run `python3 -I class_check.py /absolute/path/to/cefsimple.app`. The 2026-12-30 local assembly passed bundle checks but this compatibility check rejected it. Stop here until both pass. Never run the executable directly.

## Future session, only after clearance

1. Recheck engine support and obtain approval for the isolated test. Stage the matching signed test bundle, `check.py` and `class_check.py` together for the standard test account only. Do not grant access to personal credentials. The revised probe can create a test-specific Keychain item.
2. On the dedicated desktop, from that directory run `python3 -I check.py ./cefsimple.app/Contents/MacOS/cefsimple --input`. Deny any unexpected prompt, interrupt the test and record the item name without secrets. Absence of diagnostics does not prove encryption.
3. Check first and repeat startup, local rendering and rejection of the loopback self-signed certificate. Record sandbox, listener and before/after process counts. Record interactive results separately: use synthetic text, composition, Tab, clicks, scroll, resize across 600 points, focus return and display scaling. Close within 90 seconds. Never enter credentials.
4. This test does not clear the production pane. Actual tab switching, overlays, renderer recovery, network enforcement, clearing, broker and release checks remain separate.
