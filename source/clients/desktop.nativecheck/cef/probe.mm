#import <Cocoa/Cocoa.h>
#include "include/cef_app.h"
#include "include/cef_application_mac.h"
#include "include/cef_client.h"
#include "include/wrapper/cef_library_loader.h"

@interface ProbeApplication : NSApplication<CefAppProtocol>
@property(nonatomic, getter=isHandlingSendEvent) BOOL handlingSendEvent;
@end
@implementation ProbeApplication
- (void)sendEvent:(NSEvent*)event {
  CefScopedSendingEvent sending;
  [super sendEvent:event];
}
@end

#include <chrono>
#include <poll.h>
#include <unistd.h>

namespace {
void StartupTrace(const char* event) {
  using Clock = std::chrono::steady_clock;
  static const auto start = Clock::now();
  const auto ms = std::chrono::duration_cast<std::chrono::milliseconds>(Clock::now() - start);
  fprintf(stderr, "Probe +%lld ms: %s\n", static_cast<long long>(ms.count()), event);
}
CefScopedLibraryLoader loader;
CefRefPtr<CefBrowser> browser;
int state = 0;
void (*notifyClosed)();
// Test-only manual interaction mode (PROBE_INPUT=1). Never log typed content.
bool interactive = false;
// Supplied host view. Strongly retained (ARC) from start until detach (or
// OnBeforeClose if the browser closes first). probe_detach_view releases it
// unconditionally: holding it after detach blocks OnBeforeClose. After detach
// it is nil and every path guards on parentDetached before using it.
NSView* parentView = nil;
bool started = false;
bool parentDetached = false;
bool closeRequested = false;
bool paneVerified = false;
// Creation accepted by CEF but OnAfterCreated not yet received. While set,
// the supplied view must stay alive and attached (the host defers window
// close) and a detach keeps the native reference until OnAfterCreated.
bool createPending = false;
// A close arrived while creation was pending; honored in OnAfterCreated.
bool closePending = false;
// Test-only close-stage instrumentation (PROBE_CLOSE_STAGE). Phase markers
// are exact "Phase: ..." lines on stderr. Counters are read via probe_stage_counts.
// Main-frame load phase: 0 none, 1 started (not ended), 2 ended.
int loadPhase = 0;
int createdCount = 0, beforeCloseCount = 0, closeCalls = 0, loadStartCount = 0, attachFailures = 0;
void (*notifyLoadStart)() = nullptr;
void Phase(const char* name) { fprintf(stderr, "Phase: %s\n", name); }
id frameObserver = nil;
id keyObserver = nil;
void StopObserving() {
  if (frameObserver) [[NSNotificationCenter defaultCenter] removeObserver:frameObserver];
  if (keyObserver) [[NSNotificationCenter defaultCenter] removeObserver:keyObserver];
  frameObserver = keyObserver = nil;
}
// The browser's view, only while it is still a direct child of the attached
// supplied view. Returns nil after detach or close.
NSView* BrowserView() {
  if (!browser || !parentView || parentDetached) return nil;
  NSView* v = (__bridge NSView*)browser->GetHost()->GetWindowHandle();
  return v && v.superview == parentView ? v : nil;
}
void RequestClose(const char* why) {
  static bool reported = false;
  if (!reported) {
    reported = true;
    StartupTrace(browser ? "close requested with browser" : "close requested before creation");
  }
  if (!browser) {
    // Creation still pending: remember the close and honor it once the
    // browser exists, without attaching to the supplied view.
    if (createPending && !closePending) { closePending = true; Phase("close-pending-creation"); }
    return;
  }
  if (closeRequested) return;
  closeRequested = true;
  fprintf(stderr, "%s\n", why);
  ++closeCalls;
  Phase("close-requested");
  browser->GetHost()->CloseBrowser(true);
}
// Save-dialog cancellation check (PROBE_INPUT=1 only). 0 idle, 1 open,
// 2 canceled, 3 selection rejected. Selected paths are never logged, used,
// written, read or passed to the page.
int dialogState = 0;
class SaveDialogCallback final : public CefRunFileDialogCallback {
 public:
  void OnFileDialogDismissed(const std::vector<CefString>& file_paths) override {
    if (file_paths.empty()) {
      dialogState = 2;
      fprintf(stderr, "Chromium dialog canceled\n");
    } else {
      dialogState = 3;
      fprintf(stderr, "Chromium dialog selection rejected; cancel is required\n");
    }
  }
  IMPLEMENT_REFCOUNTING(SaveDialogCallback);
};
// Confine the child to the supplied view and follow only that view's frame.
void AttachView(CefRefPtr<CefBrowser> b) {
  NSView* view = (__bridge NSView*)b->GetHost()->GetWindowHandle();
  if (!view || !parentView || parentDetached || view.superview != parentView) {
    ++attachFailures;
    fprintf(stderr, "Pane child not inside supplied view\n");
    RequestClose("CEF close requested (pane attach failed)");
    return;
  }
  view.frame = parentView.bounds;
  view.autoresizingMask = NSViewWidthSizable | NSViewHeightSizable;
  parentView.postsFrameChangedNotifications = YES;
  NSNotificationCenter* center = [NSNotificationCenter defaultCenter];
  frameObserver = [center addObserverForName:NSViewFrameDidChangeNotification object:parentView queue:nil
      usingBlock:^(NSNotification*) {
        NSView* v = BrowserView();
        if (!v) return;
        v.frame = parentView.bounds;
        if (interactive) fprintf(stderr, "Resized %.0fx%.0f\n", v.frame.size.width, v.frame.size.height);
      }];
  if (!interactive) return;
  NSWindow* window = parentView.window;
  if (!window) { fprintf(stderr, "Interactive view unavailable\n"); return; }
  __weak NSWindow* weakWindow = window;
  keyObserver = [center addObserverForName:NSWindowDidBecomeKeyNotification object:window queue:nil
      usingBlock:^(NSNotification*) {
        // Focus guard: only refocus a live, visible child of the attached pane
        // in the window that became key.
        NSView* v = BrowserView();
        if (!v || closeRequested || parentView.window != weakWindow || parentView.hiddenOrHasHiddenAncestor) return;
        browser->GetHost()->SetFocus(true);
        fprintf(stderr, "Focus returned to browser\n");
      }];
  b->GetHost()->SetFocus(true);
  fprintf(stderr, "Interactive mode ready\n");
}
// Dedicated desktop only. No arbitrary navigation or debug command input.
enum class Recovery { Off, Loading, Ready, Interrupting, Terminated, Retrying, Restored, Finished, Failed };
Recovery recovery = Recovery::Off;
// Observe destruction without extending either view's lifetime across pumps.
bool recoveryDoClose = false;
__weak NSView* observedHost = nil;
__weak NSView* observedChild = nil;
void TraceRecoveryViews(int tick) {
  @autoreleasepool {
    NSView* host = observedHost;
    NSView* child = observedChild;
    fprintf(stderr, "Shutdown: native tick=%d host=%d child=%d attached=%d inWindow=%d pending=%d\n",
            tick, host != nil, child != nil, child && host && child.superview == host,
            child.window != nil, createPending);
  }
}
constexpr char restoredPage[] = "data:text/html,%3Cmeta%20http-equiv%3D%22Content-Security-Policy%22%20content%3D%22default-src%20%27none%27%22%3ERecovered";
void FailRecovery() {
  recovery = Recovery::Failed;
  RequestClose("Recovery protocol failed");
}
void PumpRecovery() {
  if (recovery == Recovery::Off || closeRequested || parentDetached || !BrowserView()) return;
  static std::string command;
  pollfd input{STDIN_FILENO, POLLIN, 0};
  if (poll(&input, 1, 0) == 0) return;
  char ch;
  if (!(input.revents & POLLIN) || read(STDIN_FILENO, &ch, 1) != 1 || command.size() > 9)
    return FailRecovery();
  if (ch != '\n') { command += ch; return; }
  if (command == "interrupt" && recovery == Recovery::Ready && paneVerified) {
    recovery = Recovery::Interrupting;
    if (!browser->GetHost()->ExecuteDevToolsMethod(0, "Page.crash", nullptr)) return FailRecovery();
  } else if (command == "retry" && recovery == Recovery::Terminated) {
    auto frame = browser->GetMainFrame();
    if (!frame) return FailRecovery();
    recovery = Recovery::Retrying;
    frame->LoadURL(restoredPage);
  } else if (command == "finish" && recovery == Recovery::Restored) {
    observedHost = parentView;
    observedChild = BrowserView();
    TraceRecoveryViews(0);
    recovery = Recovery::Finished;
    RequestClose("CEF close requested");
  } else return FailRecovery();
  command.clear();
}
class Client final : public CefClient, public CefLifeSpanHandler, public CefLoadHandler, public CefRequestHandler,
                     public CefFocusHandler {
  const std::string target;
 public:
  explicit Client(const std::string& page) : target(page) {}
  CefRefPtr<CefFocusHandler> GetFocusHandler() override { return interactive ? this : nullptr; }
  void OnTakeFocus(CefRefPtr<CefBrowser>, bool next) override {
    fprintf(stderr, "Focus left browser (%s)\n", next ? "next" : "previous");
  }
  bool OnSetFocus(CefRefPtr<CefBrowser>, FocusSource source) override {
    fprintf(stderr, "Focus requested (source %d)\n", static_cast<int>(source));
    return parentDetached; // Cancel focus once the pane is gone.
  }
  void OnGotFocus(CefRefPtr<CefBrowser>) override { fprintf(stderr, "Browser got focus\n"); }
  CefRefPtr<CefRequestHandler> GetRequestHandler() override { return this; }
  bool OnCertificateError(CefRefPtr<CefBrowser>, cef_errorcode_t error,
                          const CefString& url, CefRefPtr<CefSSLInfo>,
                          CefRefPtr<CefCallback>) override {
    fprintf(stderr, "Certificate error %d\n", error);
    if (error == ERR_CERT_AUTHORITY_INVALID && url.ToString() == target &&
        target.starts_with("https://127.0.0.1:")) {
      fprintf(stderr, "Rejected untrusted certificate\n");
    }
    return false; // Cancel immediately. Never continue a certificate error.
  }
  CefRefPtr<CefLifeSpanHandler> GetLifeSpanHandler() override { return this; }
  CefRefPtr<CefLoadHandler> GetLoadHandler() override { return this; }
  void OnAfterCreated(CefRefPtr<CefBrowser> b) override {
    StartupTrace("browser created");
    Phase("after-created");
    ++createdCount;
    browser = b;
    createPending = false;
    auto actual = b->GetHost()->GetRequestContext();
    auto global = CefRequestContext::GetGlobalContext();
    if (!actual || !global || actual->IsGlobal() || actual->IsSharingWith(global) ||
        !actual->GetCachePath().empty()) {
      fprintf(stderr, "Unexpected browser storage context\n");
      closeRequested = true;
      ++closeCalls;
      Phase("close-requested");
      b->GetHost()->CloseBrowser(true);
      if (parentDetached) parentView = nil;
      return;
    }
    fprintf(stderr, "Dedicated in-memory browser context\n");
    if (parentDetached) {
      // Detached while creation was pending: the view was kept alive until
      // now. Request close, then release it (holding it blocks OnBeforeClose).
      RequestClose("CEF close requested (pane detached)");
      parentView = nil;
      return;
    }
    if (closePending) { RequestClose("CEF close requested (pending before creation)"); return; }
    AttachView(b);
  }
  void OnRenderProcessTerminated(CefRefPtr<CefBrowser>, TerminationStatus status,
                                 int, const CefString&) override {
    fprintf(stderr, "Renderer terminated: %d\n", static_cast<int>(status));
    if (recovery == Recovery::Off) return;
    if (recovery != Recovery::Interrupting || closeRequested || parentDetached) return FailRecovery();
    recovery = Recovery::Terminated;
    state = 0;
    fprintf(stderr, "Recovery: terminated\n");
  }
  void OnLoadStart(CefRefPtr<CefBrowser>, CefRefPtr<CefFrame> frame, TransitionType) override {
    if (!frame->IsMain()) return;
    ++loadStartCount;
    if (loadPhase == 0) loadPhase = 1;
    Phase("load-start-main");
    // Test-only: the host requests close synchronously, before OnLoadEnd.
    if (notifyLoadStart && loadStartCount == 1) notifyLoadStart();
  }
  void OnLoadEnd(CefRefPtr<CefBrowser>, CefRefPtr<CefFrame> frame, int) override {
    if (recovery != Recovery::Off) {
      if (!frame->IsMain() || parentDetached || closeRequested || !browser) return;
      auto current = browser->GetMainFrame();
      if (!current || !frame->IsValid() || frame->GetIdentifier() != current->GetIdentifier()) return;
      const auto url = frame->GetURL().ToString();
      if (recovery == Recovery::Loading && url.starts_with("data:text/html,")) {
        recovery = Recovery::Ready;
        fprintf(stderr, "Recovery: ready\n");
      } else if (recovery == Recovery::Retrying && url == restoredPage) {
        recovery = Recovery::Restored;
        fprintf(stderr, "Recovery: restored\n");
      } else return; // Late events from the first document never restore the pane.
    }
    if (frame->IsMain()) { loadPhase = 2; Phase("load-end-main"); }
    if (frame->IsMain() && frame->GetURL().ToString().starts_with("data:text/html,")) state = 1;
  }
  void OnLoadError(CefRefPtr<CefBrowser>, CefRefPtr<CefFrame> frame, ErrorCode code,
                   const CefString&, const CefString& url) override {
    fprintf(stderr,"Load error %d %s\n", code, url.ToString().c_str());
    if (frame->IsMain() && url.ToString() == target && target.starts_with("https://127.0.0.1:") &&
        code == ERR_CERT_AUTHORITY_INVALID) {
      fprintf(stderr, "Rejected untrusted certificate\n");
    }
  }
  bool DoClose(CefRefPtr<CefBrowser> b) override {
    if (recovery == Recovery::Finished) {
      recoveryDoClose = true;
      Phase("native-do-close");
    }
    return CefLifeSpanHandler::DoClose(b);
  }
  void OnBeforeClose(CefRefPtr<CefBrowser>) override {
    fprintf(stderr,"OnBeforeClose\n");
    ++beforeCloseCount;
    Phase("before-close");
    StopObserving();
    browser = nullptr;
    parentView = nil; // Release here if the browser closed before any detach.
    state = 2;
    notifyClosed();
  }
  IMPLEMENT_REFCOUNTING(Client);
};
}

extern "C" void probe_prepare() { [ProbeApplication sharedApplication]; }
// Hosts the browser inside the supplied NSView (e.g. an Avalonia
// NativeControlHost child). The view must already be in a window and laid out.
extern "C" int probe_start_view(NSView* view, const char* profile, void (*closed)()) {
  StartupTrace("starting child view");
  if (started || !view || !view.window || NSIsEmptyRect(view.bounds)) return 0;
  if (const char* mode = getenv("PROBE_RECOVERY")) {
    if (strcmp(mode, "1") || getenv("PROBE_INPUT") || getenv("PROBE_TLS_PORT") ||
        getenv("PROBE_CLOSE_STAGE") || isatty(STDIN_FILENO)) return 0;
    recovery = Recovery::Loading;
  }
  started = true;
  notifyClosed = closed;
  if (!loader.LoadInMain()) return 0;
  char name[] = "cefsimple";
  char offline[] = "--disable-background-networking";
  char* argv[] = {name, offline, nullptr};
  CefSettings settings;
  // OSCrypt's defaults are shared with Chromium regardless of profile path.
  // Never reuse these probe names for a distributed app or existing data.
#if CEF_CHECK_SIGNED
  // Certificate-signed host: stable dedicated names, separate from ad hoc runs.
  constexpr char service[] = "ai.cercano.desktop.cefcheck.Signed.SafeStorage";
  constexpr char account[] = "Cercano Signed CEF Check";
  StartupTrace("OSCrypt mode: signed (dedicated names)");
#else
  constexpr char service[] = "ai.cercano.desktop.cefcheck.SafeStorage";
  constexpr char account[] = "Cercano CEF Check";
  StartupTrace("OSCrypt mode: ad hoc (dedicated names)");
#endif
  CefString(&settings.keychain_service_name) = service;
  CefString(&settings.keychain_account_name) = account;
  if (CefString(&settings.keychain_service_name) != service ||
      CefString(&settings.keychain_account_name) != account) return 0;
  CefString(&settings.root_cache_path) = profile;
  StartupTrace("initializing Chromium");
  if (!CefInitialize(CefMainArgs(2, argv), settings, nullptr, nullptr)) return 0;
  StartupTrace("Chromium initialized");
  parentView = view;
  CefWindowInfo info;
  info.SetAsChild((__bridge void*)view, CefRect(0, 0, view.bounds.size.width, view.bounds.size.height));
  const char* fixture = "data:text/html,<meta http-equiv='Content-Security-Policy' content=\"default-src 'none'\"><h1>Local check</h1><input><div style='height:2000px'></div>";
  // Interactive fixture: local data only, CSP blocks all network and script.
  // Feedback is CSS-only (focus, click, press, width); no page-to-native bridge.
  const char* inputFixture = "data:text/html,<meta http-equiv='Content-Security-Policy' "
      "content=\"default-src 'none'; style-src 'unsafe-inline'\">"
      "<style>body{font:16px sans-serif;margin:16px}"
      "textarea{width:90vw;height:30vh;font-size:18px;border:3px solid gray}"
      "textarea:focus{border-color:green;background:honeydew}"
      "label{display:inline-block;padding:8px;border:2px solid gray;margin:8px 0}"
      "input:checked+span{color:white;background:green}"
      "button:active{background:orange}"
      ".bar{height:20px;background:linear-gradient(to right,steelblue,orange)}"
      "@media (max-width:600px){.wide{display:none}}@media (min-width:601px){.narrow{display:none}}"
      "</style><h1>Local input check</h1>"
      "<p>Type and compose text below. Border turns green while focused.</p>"
      "<textarea aria-label='Input check'></textarea><br>"
      "<label><input type='checkbox'><span> Click toggles this label </span></label> "
      "<button>Press shows orange</button>"
      "<p class='wide'>Wide layout (over 600px)</p><p class='narrow'>Narrow layout (600px or less)</p>"
      "<div class='bar'></div><div style='height:2000px'>Scroll down</div><p>End of page</p>";
  const char* inputMode = getenv("PROBE_INPUT");
  if (inputMode && strcmp(inputMode, "1") != 0) return 0;
  interactive = inputMode != nullptr;
  if (interactive && getenv("PROBE_TLS_PORT")) return 0;
  std::string page = interactive ? inputFixture : fixture;
  if (const char* testPort = getenv("PROBE_TLS_PORT")) {
    std::string port(testPort);
    if (port.empty() || port.size() > 5 || port.find_first_not_of("0123456789") != std::string::npos) return 0;
    page = "https://127.0.0.1:" + port + "/";
  }
  // No cache_path: keep this browser's site data in memory. The process
  // still has its disposable root_cache_path for installation-level files.
  StartupTrace("creating memory context");
  auto context = CefRequestContext::CreateContext(CefRequestContextSettings(), nullptr);
  if (!context) return 0;
  StartupTrace("requesting browser");
  // Set before the call: OnAfterCreated clears it and must never race a later set.
  createPending = true;
  const bool accepted = CefBrowserHost::CreateBrowser(info, new Client(page), page, CefBrowserSettings(), nullptr, context);
  if (!accepted) createPending = false;
  StartupTrace(accepted ? "request accepted" : "request refused");
  if (accepted) Phase("creation-accepted");
  return accepted;
}
// Legacy whole-window entry point, kept for compatibility with earlier checks.
extern "C" int probe_start(NSWindow* window, const char* profile, void (*closed)()) {
  return probe_start_view(window.contentView, profile, closed);
}
// Verifies the browser view is a direct child confined inside the supplied
// view and starts at or below headerBottom (window content points, top-left
// origin). Returns 1 verified, -1 not yet, 0 detached/closed.
extern "C" int probe_verify_pane(double headerBottom) {
  if (paneVerified) return 1;
  if (parentDetached || closeRequested || state == 2) return 0;
  NSView* v = BrowserView();
  if (!v) return -1;
  NSWindow* w = parentView.window;
  NSView* content = w.contentView;
  if (!w || !content || parentView.hiddenOrHasHiddenAncestor || v.hiddenOrHasHiddenAncestor) return -1;
  NSRect pb = parentView.bounds, cf = v.frame;
  if (NSIsEmptyRect(pb) || NSIsEmptyRect(cf) || !NSContainsRect(pb, cf)) return -1;
  NSRect pIn = [parentView convertRect:pb toView:content];
  NSRect cIn = [v convertRect:v.bounds toView:content];
  if (!NSContainsRect(NSInsetRect(pIn, -0.5, -0.5), cIn)) return -1;
  double top = content.isFlipped ? NSMinY(cIn) : NSHeight(content.bounds) - NSMaxY(cIn);
  if (headerBottom <= 0 || top + 0.5 < headerBottom) return -1;
  paneVerified = true;
  fprintf(stderr, "Pane child attached\n");
  return 1;
}
// Called before the host view is destroyed. Stops all observation, requests
// browser close, then releases the host view. Releasing it here is required:
// retaining it after detach blocks OnBeforeClose. Nothing uses it afterwards.
extern "C" void probe_detach_view() {
  if (parentDetached) return;
  parentDetached = true;
  StopObserving();
  if (browser) RequestClose("CEF close requested (pane detached)");
  if (createPending) {
    // CEF still holds the supplied view as the pending parent. Keep it
    // alive until OnAfterCreated, which requests close and then releases it.
    Phase("detach-deferred-pending-creation");
    RequestClose("CEF close requested (pane detached)");
    return;
  }
  // A detached Avalonia host can outlive its window. Release its ownership
  // of the verified CEF child only after DoClose, outside the CEF callback.
  if (recoveryDoClose && browser && parentView && parentView == observedHost) {
    NSView* child = observedChild;
    if (child && child.superview == parentView && !child.window) {
      Phase("remove-recovered-child");
      [child removeFromSuperview];
    }
  }
  parentView = nil;
}
// 1 while creation is accepted but OnAfterCreated has not run. The host must
// keep the supplied view attached (defer window close) while this is 1.
extern "C" int probe_create_pending() { return createPending ? 1 : 0; }
// Test-only (PROBE_CLOSE_STAGE=loading): called synchronously from the first
// main-frame OnLoadStart. Register before probe_start_view.
extern "C" void probe_set_load_start(void (*callback)()) { notifyLoadStart = callback; }
// Main-frame load phase: 0 none, 1 started and not ended, 2 ended.
extern "C" int probe_load_phase() { return loadPhase; }
// Test-only counters: created, OnBeforeClose, native close calls, main-frame
// load starts, attach failures, close-pending-before-creation flag.
extern "C" int probe_stage_counts(int* out, int length) {
  const int values[] = {createdCount, beforeCloseCount, closeCalls, loadStartCount, attachFailures, closePending ? 1 : 0};
  const int n = static_cast<int>(sizeof values / sizeof values[0]);
  if (!out || length < n) return 0;
  for (int i = 0; i < n; ++i) out[i] = values[i];
  return n;
}
extern "C" int probe_recovered() { return recovery == Recovery::Finished; }
extern "C" int probe_pump(int close) {
  if (close) RequestClose("CEF close requested");
  static bool firstPump = true;
  static long waitingPumps = 0;
  const bool first = firstPump;
  firstPump = false;
  const bool waiting = started && !browser && state == 0;
  if (first) { StartupTrace("first pump entry"); Phase("first-pump"); }
  CefDoMessageLoopWork();
  PumpRecovery();
  if (recovery == Recovery::Finished && parentDetached) {
    static int detachedTicks = 0;
    ++detachedTicks;
    if (detachedTicks == 1 || detachedTicks == 100 || detachedTicks == 500)
      TraceRecoveryViews(detachedTicks);
  }
  if (first) StartupTrace("first pump return");
  if (waiting && ++waitingPumps % 100 == 0) {
    char line[64];
    snprintf(line, sizeof line, "%ld pumps waiting for browser", waitingPumps);
    StartupTrace(line);
  }
  return state;
}
// Opens a Chromium save dialog from the host (not the page). Interactive only.
extern "C" int probe_run_save_dialog() {
  if (!interactive || !browser || parentDetached || dialogState != 0) return 0;
  dialogState = 1;
  std::vector<CefString> filters = {"Text files|.txt", "PNG images|.png"};
  browser->GetHost()->RunFileDialog(FILE_DIALOG_SAVE, "Cancel this save dialog", CefString(),
                                    filters, new SaveDialogCallback());
  return 1;
}
extern "C" int probe_dialog_state() { return dialogState; }
extern "C" void probe_shutdown() { CefShutdown(); }
extern "C" int probe_can_close() {
  return browser && browser->GetHost()->TryCloseBrowser();
}
