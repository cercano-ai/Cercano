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
