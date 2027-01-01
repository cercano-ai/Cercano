// Native CEF beta adapter. All functions must be called on the main (UI)
// thread. Events are delivered synchronously on the main thread from
// beta_pump()/beta_shutdown() (CEF UI thread == main thread, no external pump).
#pragma once

#ifdef __cplusplus
extern "C" {
#endif

// Event kinds passed to the create callback.
enum {
  BETA_EVENT_LOADING = 0,
  BETA_EVENT_READY = 1,
  BETA_EVENT_FAILED = 2,
  BETA_EVENT_CRASHED = 3,
  BETA_EVENT_COMMITTED = 4, // url = committed main-frame URL
  BETA_EVENT_CLOSED = 5,    // final event for this id; no further callbacks
};

// Command actions for beta_command.
enum { BETA_BACK = 1, BETA_FORWARD = 2, BETA_RELOAD = 3 };

typedef void (*beta_event_fn)(int id, int kind, const char* url);

// Installs the CefAppProtocol NSApplication. Call before Avalonia creates NSApp.
int beta_prepare(void);
// One-time process init. tempProfile: existing absolute disposable directory.
int beta_init(const char* tempProfile);
// Creates a tab hosted in parentNSView (non-null). url must be https://.
// The callback must stay valid until BETA_EVENT_CLOSED for this id.
int beta_create(int id, void* parentNSView, const char* url, beta_event_fn event);
// Creates an offline single-page tab rendering `length` bytes of UTF-8 `html`
// (copied before return; html may be NULL only when length == 0). `url` is
// optional source metadata: NULL/empty or an https:// URL; it is never loaded
// or emitted. The page is served from memory at a generated, unguessable
// https://<32hex>.cercano-preview.invalid/index.html in a dedicated isolated
// request context. Local previews run JavaScript: inline <script> blocks,
// inline event handlers (e.g. onclick) and external scripts loaded from
// https:// URLs all execute. Local previews do not load other local files:
// only the single in-memory page is served, so relative/sibling resources
// (other .html/.js/.css/images next to the source file) and file:// URLs are
// never resolved or read from disk. Top-level navigation away from the
// preview page is canceled.
// Manual smoke test: fixtures/scripts.html (inline JS, button onclick, and an
// external HTTPS script, each showing a visible PASS/FAIL).
// Events never carry a URL (no BETA_EVENT_COMMITTED). BETA_BACK/FORWARD are
// ignored; BETA_RELOAD re-serves the same in-memory page.
int beta_create_html(int id, void* parentNSView, const char* url, const char* html, int length,
                     beta_event_fn event);
// Reparents the tab's view; NULL detaches (view kept alive, browser keeps running).
void beta_attach(int id, void* parentNSView);
void beta_close(int id);
void beta_command(int id, int action);
void beta_pump(void);
// Closes all tabs. 0 = still pending (pump/call again), 1 = shutdown complete.
int beta_shutdown(void);

#ifdef __cplusplus
}
#endif
