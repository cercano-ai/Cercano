// Native CEF beta adapter: multiple concurrent tabs, each with its own
// in-memory request context, hosted in adapter-owned container views that the
// host can reparent between NSViews. Follows probe.mm patterns. No page-to-
// native bridge, no debugging, no persisted site data, all prompts denied.
#import <Cocoa/Cocoa.h>
#include "include/cef_app.h"
#include "include/cef_application_mac.h"
#include "include/cef_client.h"
#include "include/cef_parser.h"
#include "include/cef_request_context_handler.h"
#include "include/wrapper/cef_library_loader.h"
#include "beta.h"

#include <stdlib.h>
#include <string.h>

#include <algorithm>
#include <map>
#include <memory>
#include <string>

@interface BetaApplication : NSApplication<CefAppProtocol>
@property(nonatomic, getter=isHandlingSendEvent) BOOL handlingSendEvent;
@end
@implementation BetaApplication
- (void)sendEvent:(NSEvent*)event {
  CefScopedSendingEvent sending;
  [super sendEvent:event];
}
@end

namespace {
CefScopedLibraryLoader loader;
enum class Init { None, Ready, Failed, Shutdown };
Init initState = Init::None;
bool shuttingDown = false;
bool pumping = false;

// Per-tab state. Owned by `tabs` from beta_create until OnBeforeClose (or
// immediate creation refusal). Only touched on the main/UI thread.
struct Tab {
  int id = 0;
  beta_event_fn event = nullptr;
  CefRefPtr<CefRequestContext> context;
  CefRefPtr<CefBrowser> browser;
  // Adapter-owned container. CEF's view is parented here, never directly to a
  // host view, so the host may destroy or swap its views at any time. Strongly
  // held until teardown after DoClose/OnBeforeClose.
  NSView* holder = nil;
  __weak NSView* parent = nil; // Never extends the host view's lifetime.
  ::id frameObserver = nil;
  bool createPending = false;
  bool closePending = false; // close requested before OnAfterCreated
  bool closeRequested = false;
  bool teardownPending = false; // DoClose ran; drop views from beta_pump
  bool unsafe = false;          // context preference hardening failed
  bool crashed = false;
  bool offline = false;         // beta_create_html tab: no URLs in events
};
std::map<int, std::unique_ptr<Tab>> tabs;

Tab* Find(int id) {
  auto it = tabs.find(id);
  return it == tabs.end() ? nullptr : it->second.get();
}
// Calls the host. The tab may be gone (or closing) when this returns.
void Emit(int id, int kind, const std::string& url = std::string()) {
  Tab* t = Find(id);
  if (!t || !t->event) return;
  auto fn = t->event;
  fn(id, kind, url.empty() ? nullptr : url.c_str());
}

bool IsHttpsUrl(const std::string& url) {
  CefURLParts parts;
  if (url.empty() || !CefParseURL(url, parts)) return false;
  return CefString(&parts.scheme).ToString() == "https" && !CefString(&parts.host).empty() &&
         CefString(&parts.username).empty() && CefString(&parts.password).empty();
}
bool IsSafeSubresource(const std::string& url) {
  if (IsHttpsUrl(url)) return true;
  CefURLParts parts;
  if (!CefParseURL(url, parts)) return false;
  const std::string scheme = CefString(&parts.scheme).ToString();
  if (scheme == "wss") return CefString(&parts.username).empty() && CefString(&parts.password).empty();
  return scheme == "data" || scheme == "blob";
}

void StopObserving(Tab* t) {
  if (t->frameObserver) [[NSNotificationCenter defaultCenter] removeObserver:t->frameObserver];
  t->frameObserver = nil;
}
// Moves the holder into `view` (nil detaches; the holder and browser stay alive).
void Reparent(Tab* t, NSView* view) {
  if (!t->holder) return;
  StopObserving(t);
  if (t->holder.superview) [t->holder removeFromSuperview];
  t->parent = view;
  if (!view) { t->holder.hidden = YES; return; }
  t->holder.frame = view.bounds;
  t->holder.autoresizingMask = NSViewWidthSizable | NSViewHeightSizable;
  t->holder.hidden = NO;
  [view addSubview:t->holder];
  view.postsFrameChangedNotifications = YES;
  __weak NSView* weakParent = view;
  __weak NSView* weakHolder = t->holder;
  t->frameObserver = [[NSNotificationCenter defaultCenter]
      addObserverForName:NSViewFrameDidChangeNotification object:view queue:nil
              usingBlock:^(NSNotification*) {
                NSView* p = weakParent;
                NSView* h = weakHolder;
                if (p && h && h.superview == p) h.frame = p.bounds;
              }];
}
// Releases every native view reference so CEF's view deallocates, which
// completes a close CEF is waiting on. Call only outside CEF callbacks
// (beta_pump) or from OnBeforeClose when the browser is already gone.
void Teardown(Tab* t) {
  @autoreleasepool {
    StopObserving(t);
    if (t->holder) {
      for (NSView* child in [t->holder.subviews copy]) [child removeFromSuperview];
      [t->holder removeFromSuperview];
    }
    t->holder = nil;
    t->parent = nil;
  }
  t->teardownPending = false;
}
void RequestClose(Tab* t) {
  if (!t->browser) {
    if (t->createPending) t->closePending = true;
    return;
  }
  if (t->closeRequested) return;
  t->closeRequested = true;
  // Forced: unload handlers and beforeunload dialogs are not honored.
  t->browser->GetHost()->CloseBrowser(true);
}

// --- Offline (beta_create_html) -------------------------------------------
// Response CSP. `sandbox` with no tokens: no scripts, forms, popups, plugins,
// top-level/off-page navigation by the document, and an opaque origin.
// Everything else is denied except inline styles and data: images.
constexpr char kOfflineCsp[] =
    "sandbox; default-src 'none'; script-src 'none'; object-src 'none'; style-src 'unsafe-inline'; "
    "img-src data:; font-src 'none'; media-src 'none'; connect-src 'none'; frame-src 'none'; "
    "child-src 'none'; worker-src 'none'; manifest-src 'none'; form-action 'none'; base-uri 'none'; "
    "frame-ancestors 'none'";
constexpr char kOfflineHostSuffix[] = ".cercano-preview.invalid";

// https://<32 lowercase hex>.cercano-preview.invalid/index.html, 128 random bits.
std::string MakeOfflineUrl() {
  unsigned char bytes[16];
  arc4random_buf(bytes, sizeof bytes);
  static const char hex[] = "0123456789abcdef";
  std::string url = "https://";
  for (unsigned char b : bytes) { url += hex[b >> 4]; url += hex[b & 15]; }
  url += kOfflineHostSuffix;
  url += "/index.html";
  return url;
}

// Serves the immutable in-memory page. One instance per request (IO thread).
class OfflinePage final : public CefResourceHandler {
  const std::shared_ptr<const std::string> body;
  size_t offset = 0;
 public:
  explicit OfflinePage(std::shared_ptr<const std::string> html) : body(std::move(html)) {}
  bool Open(CefRefPtr<CefRequest>, bool& handle_request, CefRefPtr<CefCallback>) override {
    handle_request = true;
    return true;
  }
  void GetResponseHeaders(CefRefPtr<CefResponse> response, int64_t& response_length, CefString& redirectUrl) override {
    redirectUrl.clear(); // Never redirect.
    response->SetStatus(200);
    response->SetStatusText("OK");
    response->SetMimeType("text/html");
    response->SetCharset("utf-8");
    CefResponse::HeaderMap headers;
    headers.emplace("Content-Type", "text/html; charset=utf-8");
    headers.emplace("Content-Security-Policy", kOfflineCsp);
    headers.emplace("Cache-Control", "no-store");
    headers.emplace("X-Content-Type-Options", "nosniff");
    headers.emplace("Referrer-Policy", "no-referrer");
    headers.emplace("Cross-Origin-Opener-Policy", "same-origin");
    headers.emplace("Cross-Origin-Resource-Policy", "same-origin");
    response->SetHeaderMap(headers);
    response_length = static_cast<int64_t>(body->size());
  }
  bool Read(void* data_out, int bytes_to_read, int& bytes_read, CefRefPtr<CefResourceReadCallback>) override {
    bytes_read = 0;
    if (offset >= body->size() || bytes_to_read <= 0) return false; // Complete.
    const size_t n = std::min(body->size() - offset, static_cast<size_t>(bytes_to_read));
    memcpy(data_out, body->data() + offset, n);
    offset += n;
    bytes_read = static_cast<int>(n);
    return true;
  }
  void Cancel() override {}
  IMPLEMENT_REFCOUNTING(OfflinePage);
};

// Rejects every cookie in either direction.
class NoCookies final : public CefCookieAccessFilter {
 public:
  bool CanSendCookie(CefRefPtr<CefBrowser>, CefRefPtr<CefFrame>, CefRefPtr<CefRequest>, const CefCookie&) override {
    return false;
  }
  bool CanSaveCookie(CefRefPtr<CefBrowser>, CefRefPtr<CefFrame>, CefRefPtr<CefRequest>, CefRefPtr<CefResponse>,
                     const CefCookie&) override { return false; }
  IMPLEMENT_REFCOUNTING(NoCookies);
};

// IO-thread policy for an offline tab. Used with disable_default_handling, so
// a request without a resource handler fails instead of reaching the network.
// Only a GET main-frame request for the exact page URL is served.
class OfflinePolicy final : public CefResourceRequestHandler {
  const std::string url;
  const std::shared_ptr<const std::string> body;
  CefRefPtr<NoCookies> cookies = new NoCookies();
  bool Allowed(CefRefPtr<CefRequest> request) const {
    return request && request->GetURL().ToString() == url && request->GetMethod().ToString() == "GET" &&
           request->GetResourceType() == RT_MAIN_FRAME;
  }
 public:
  OfflinePolicy(std::string pageUrl, std::string html)
      : url(std::move(pageUrl)), body(std::make_shared<const std::string>(std::move(html))) {}
  const std::string& Url() const { return url; }
  CefRefPtr<CefCookieAccessFilter> GetCookieAccessFilter(CefRefPtr<CefBrowser>, CefRefPtr<CefFrame>,
                                                         CefRefPtr<CefRequest>) override { return cookies; }
  ReturnValue OnBeforeResourceLoad(CefRefPtr<CefBrowser>, CefRefPtr<CefFrame>, CefRefPtr<CefRequest> request,
                                   CefRefPtr<CefCallback>) override {
    return Allowed(request) ? RV_CONTINUE : RV_CANCEL;
  }
  CefRefPtr<CefResourceHandler> GetResourceHandler(CefRefPtr<CefBrowser>, CefRefPtr<CefFrame>,
                                                   CefRefPtr<CefRequest> request) override {
    return Allowed(request) ? new OfflinePage(body) : nullptr;
  }
  void OnResourceRedirect(CefRefPtr<CefBrowser>, CefRefPtr<CefFrame>, CefRefPtr<CefRequest>,
                          CefRefPtr<CefResponse>, CefString& new_url) override {
    new_url = "https://blocked.invalid/"; // Unreachable: the page never redirects.
  }
  bool OnResourceResponse(CefRefPtr<CefBrowser>, CefRefPtr<CefFrame>, CefRefPtr<CefRequest>,
                          CefRefPtr<CefResponse>) override {
    return false; // No retry/redirect rewriting.
  }
  void OnProtocolExecution(CefRefPtr<CefBrowser>, CefRefPtr<CefFrame>, CefRefPtr<CefRequest>,
                           bool& allow_os_execution) override { allow_os_execution = false; }
  IMPLEMENT_REFCOUNTING(OfflinePolicy);
};

// Context hardening: never save passwords or autofill data. Preferences absent
// in this runtime style are skipped; a present preference that cannot be set
// marks the tab unsafe and it is closed on creation.
class ContextHandler final : public CefRequestContextHandler {
  const int id;
  const CefRefPtr<OfflinePolicy> offline; // Null for normal browsing tabs.
 public:
  explicit ContextHandler(int tabId, CefRefPtr<OfflinePolicy> offlinePolicy = nullptr)
      : id(tabId), offline(offlinePolicy) {}
  // Offline contexts also cover requests not routed through the browser's
  // request handler (e.g. workers): served only by the offline policy, never
  // by default network handling. Normal tabs keep the CEF default (nullptr).
  CefRefPtr<CefResourceRequestHandler> GetResourceRequestHandler(CefRefPtr<CefBrowser>, CefRefPtr<CefFrame>,
                                                                 CefRefPtr<CefRequest>, bool, bool,
                                                                 const CefString&,
                                                                 bool& disable_default_handling) override {
    if (!offline) return nullptr;
    disable_default_handling = true;
    return offline;
  }
  void OnRequestContextInitialized(CefRefPtr<CefRequestContext> context) override {
    static const char* const kOff[] = {
        "credentials_enable_service", "credentials_enable_autosignin", "profile.password_manager_enabled",
        "autofill.profile_enabled", "autofill.credit_card_enabled", "autofill.enabled"};
    bool ok = true;
    for (const char* name : kOff) {
      if (!context->HasPreference(name)) continue;
      CefRefPtr<CefValue> value = CefValue::Create();
      value->SetBool(false);
      CefString error;
      if (!context->CanSetPreference(name) || !context->SetPreference(name, value, error)) ok = false;
    }
    if (Tab* t = Find(id); t && !ok) {
      t->unsafe = true;
      // If the browser already exists, OnAfterCreated's check has passed.
      if (t->browser && !t->closeRequested) {
        Emit(id, BETA_EVENT_FAILED);
        if ((t = Find(id))) RequestClose(t);
      }
    }
  }
  IMPLEMENT_REFCOUNTING(ContextHandler);
};

// IO-thread request policy. Holds no tab state.
class RequestPolicy final : public CefResourceRequestHandler {
 public:
  ReturnValue OnBeforeResourceLoad(CefRefPtr<CefBrowser>, CefRefPtr<CefFrame>, CefRefPtr<CefRequest> request,
                                   CefRefPtr<CefCallback>) override {
    const std::string url = request->GetURL().ToString();
    const auto type = request->GetResourceType();
    const bool frame = type == RT_MAIN_FRAME || type == RT_SUB_FRAME;
    return (frame ? IsHttpsUrl(url) : IsSafeSubresource(url)) ? RV_CONTINUE : RV_CANCEL;
  }
  void OnResourceRedirect(CefRefPtr<CefBrowser>, CefRefPtr<CefFrame>, CefRefPtr<CefRequest>,
                          CefRefPtr<CefResponse>, CefString& new_url) override {
    // Frame redirects are also denied in OnBeforeBrowse. For other requests an
    // unsafe target is replaced by a reserved, never-resolving name (RFC 6761).
    if (!IsHttpsUrl(new_url.ToString())) new_url = "https://blocked.invalid/";
  }
  void OnProtocolExecution(CefRefPtr<CefBrowser>, CefRefPtr<CefFrame>, CefRefPtr<CefRequest>,
                           bool& allow_os_execution) override {
    allow_os_execution = false; // Never hand external schemes to the OS.
  }
  IMPLEMENT_REFCOUNTING(RequestPolicy);
};
// Cancels download-typed requests before they start.
class DenyAll final : public CefResourceRequestHandler {
 public:
  ReturnValue OnBeforeResourceLoad(CefRefPtr<CefBrowser>, CefRefPtr<CefFrame>, CefRefPtr<CefRequest>,
                                   CefRefPtr<CefCallback>) override { return RV_CANCEL; }
  void OnProtocolExecution(CefRefPtr<CefBrowser>, CefRefPtr<CefFrame>, CefRefPtr<CefRequest>,
                           bool& allow_os_execution) override { allow_os_execution = false; }
  IMPLEMENT_REFCOUNTING(DenyAll);
};

class Client final : public CefClient, public CefLifeSpanHandler, public CefLoadHandler, public CefRequestHandler,
                     public CefJSDialogHandler, public CefDialogHandler, public CefPermissionHandler,
                     public CefDownloadHandler, public CefContextMenuHandler, public CefDisplayHandler,
                     public CefDragHandler {
  const int id;
  CefRefPtr<RequestPolicy> policy = new RequestPolicy();
  CefRefPtr<DenyAll> deny = new DenyAll();
  const CefRefPtr<OfflinePolicy> offline; // Non-null only for beta_create_html tabs.
 public:
  explicit Client(int tabId, CefRefPtr<OfflinePolicy> offlinePolicy = nullptr)
      : id(tabId), offline(offlinePolicy) {}
  CefRefPtr<CefLifeSpanHandler> GetLifeSpanHandler() override { return this; }
  CefRefPtr<CefLoadHandler> GetLoadHandler() override { return this; }
  CefRefPtr<CefRequestHandler> GetRequestHandler() override { return this; }
  CefRefPtr<CefJSDialogHandler> GetJSDialogHandler() override { return this; }
  CefRefPtr<CefDialogHandler> GetDialogHandler() override { return this; }
  CefRefPtr<CefPermissionHandler> GetPermissionHandler() override { return this; }
  CefRefPtr<CefDownloadHandler> GetDownloadHandler() override { return this; }
  CefRefPtr<CefContextMenuHandler> GetContextMenuHandler() override { return this; }
  CefRefPtr<CefDisplayHandler> GetDisplayHandler() override { return this; }
  CefRefPtr<CefDragHandler> GetDragHandler() override { return this; }
  // No OnProcessMessageReceived override: renderer messages are ignored.

  // --- Life span -----------------------------------------------------------
  bool OnBeforePopup(CefRefPtr<CefBrowser>, CefRefPtr<CefFrame>, int, const CefString&, const CefString&,
                     WindowOpenDisposition, bool, const CefPopupFeatures&, CefWindowInfo&,
                     CefRefPtr<CefClient>&, CefBrowserSettings&, CefRefPtr<CefDictionaryValue>&,
                     bool*) override {
    return true; // Block every popup.
  }
  void OnAfterCreated(CefRefPtr<CefBrowser> b) override {
    Tab* t = Find(id);
    if (!t) { b->GetHost()->CloseBrowser(true); return; }
    t->browser = b;
    t->createPending = false;
    auto actual = b->GetHost()->GetRequestContext();
    auto global = CefRequestContext::GetGlobalContext();
    bool isolated = actual && global && t->context && actual->IsSame(t->context) && !actual->IsGlobal() &&
                    !actual->IsSharingWith(global) && actual->GetCachePath().empty();
    for (auto& [otherId, other] : tabs)
      if (isolated && otherId != id && other->context && actual->IsSharingWith(other->context)) isolated = false;
    if (!isolated || t->unsafe || t->closePending || shuttingDown) {
      if (!isolated || t->unsafe) Emit(id, BETA_EVENT_FAILED);
      if ((t = Find(id))) RequestClose(t);
      return;
    }
    NSView* view = (__bridge NSView*)b->GetHost()->GetWindowHandle();
    if (view && t->holder && view.superview == t->holder) {
      view.frame = t->holder.bounds;
      view.autoresizingMask = NSViewWidthSizable | NSViewHeightSizable;
    } else {
      Emit(id, BETA_EVENT_FAILED);
      if ((t = Find(id))) RequestClose(t);
    }
  }
  bool DoClose(CefRefPtr<CefBrowser>) override {
    // Never let CEF send performClose: to the host's window. Complete the
    // close by tearing down our container from the next beta_pump.
    if (Tab* t = Find(id)) { t->closeRequested = true; t->teardownPending = true; }
    return true;
  }
  void OnBeforeClose(CefRefPtr<CefBrowser>) override {
    auto it = tabs.find(id);
    if (it == tabs.end()) return;
    std::unique_ptr<Tab> t = std::move(it->second);
    tabs.erase(it);
    t->browser = nullptr;
    Teardown(t.get());
    t->context = nullptr;
    if (auto fn = t->event) fn(id, BETA_EVENT_CLOSED, nullptr);
  }

  // --- Load ----------------------------------------------------------------
  void OnLoadingStateChange(CefRefPtr<CefBrowser>, bool isLoading, bool, bool) override {
    Tab* t = Find(id);
    if (t && isLoading && !t->closeRequested) Emit(id, BETA_EVENT_LOADING);
  }
  void OnLoadStart(CefRefPtr<CefBrowser>, CefRefPtr<CefFrame> frame, TransitionType) override {
    Tab* t = Find(id);
    if (!t || t->closeRequested || !frame->IsMain()) return;
    t->crashed = false;
    if (offline) return; // Offline pages never report a committed URL.
    Emit(id, BETA_EVENT_COMMITTED, frame->GetURL().ToString());
  }
  void OnLoadEnd(CefRefPtr<CefBrowser>, CefRefPtr<CefFrame> frame, int) override {
    Tab* t = Find(id);
    if (t && !t->closeRequested && frame->IsMain())
      Emit(id, BETA_EVENT_READY, offline ? std::string() : frame->GetURL().ToString());
  }
  void OnLoadError(CefRefPtr<CefBrowser>, CefRefPtr<CefFrame> frame, ErrorCode code, const CefString&,
                   const CefString& url) override {
    Tab* t = Find(id);
    // ERR_ABORTED: superseded or stopped navigation, not a page failure.
    if (t && !t->closeRequested && frame->IsMain() && code != ERR_ABORTED)
      Emit(id, BETA_EVENT_FAILED, offline ? std::string() : url.ToString());
  }

  // --- Requests ------------------------------------------------------------
  bool OnBeforeBrowse(CefRefPtr<CefBrowser>, CefRefPtr<CefFrame> frame, CefRefPtr<CefRequest> request, bool,
                      bool is_redirect) override {
    // Offline: only the main frame may load, only the exact page URL, never via
    // a redirect. Every off-page navigation (links, drops, history) is canceled.
    if (offline)
      return is_redirect || !frame || !frame->IsMain() || request->GetURL().ToString() != offline->Url();
    return !IsHttpsUrl(request->GetURL().ToString()); // Includes redirects.
  }
  bool OnOpenURLFromTab(CefRefPtr<CefBrowser>, CefRefPtr<CefFrame>, const CefString&,
                        WindowOpenDisposition disposition, bool) override {
    if (offline) return true; // Offline: no navigation in any disposition.
    return disposition != CEF_WOD_CURRENT_TAB; // No new tabs/windows.
  }
  CefRefPtr<CefResourceRequestHandler> GetResourceRequestHandler(CefRefPtr<CefBrowser>, CefRefPtr<CefFrame>,
                                                                  CefRefPtr<CefRequest>, bool, bool is_download,
                                                                  const CefString&,
                                                                  bool& disable_default_handling) override {
    if (offline) {
      // Never fall back to network/default handling: unserved requests fail.
      disable_default_handling = true;
      if (is_download) return deny;
      return offline;
    }
    if (is_download) return deny;
    return policy;
  }
  bool GetAuthCredentials(CefRefPtr<CefBrowser>, const CefString&, bool, const CefString&, int,
                          const CefString&, const CefString&, CefRefPtr<CefAuthCallback>) override {
    return false; // Cancel; never supply credentials.
  }
  bool OnCertificateError(CefRefPtr<CefBrowser>, cef_errorcode_t, const CefString&, CefRefPtr<CefSSLInfo>,
                          CefRefPtr<CefCallback>) override {
    return false; // Cancel immediately. Never continue a certificate error.
  }
  bool OnSelectClientCertificate(CefRefPtr<CefBrowser>, bool, const CefString&, int, const X509CertificateList&,
                                 CefRefPtr<CefSelectClientCertificateCallback> callback) override {
    callback->Select(nullptr); // Continue without any client certificate.
    return true;
  }
  void OnRenderProcessTerminated(CefRefPtr<CefBrowser>, TerminationStatus, int, const CefString&) override {
    Tab* t = Find(id);
    if (!t || t->closeRequested || t->crashed) return;
    t->crashed = true;
    Emit(id, BETA_EVENT_CRASHED); // beta_command(id, BETA_RELOAD) recovers.
  }

  // --- Dialogs, permissions, downloads -------------------------------------
  bool OnJSDialog(CefRefPtr<CefBrowser>, const CefString&, JSDialogType, const CefString&, const CefString&,
                  CefRefPtr<CefJSDialogCallback> callback, bool&) override {
    callback->Continue(false, CefString());
    return true;
  }
  bool OnBeforeUnloadDialog(CefRefPtr<CefBrowser>, const CefString&, bool,
                            CefRefPtr<CefJSDialogCallback> callback) override {
    callback->Continue(true, CefString()); // No prompt; leaving is allowed.
    return true;
  }
  bool OnFileDialog(CefRefPtr<CefBrowser>, FileDialogMode, const CefString&, const CefString&,
                    const std::vector<CefString>&, const std::vector<CefString>&, const std::vector<CefString>&,
                    CefRefPtr<CefFileDialogCallback> callback) override {
    callback->Cancel();
    return true;
  }
  bool OnRequestMediaAccessPermission(CefRefPtr<CefBrowser>, CefRefPtr<CefFrame>, const CefString&, uint32_t,
                                      CefRefPtr<CefMediaAccessCallback> callback) override {
    callback->Cancel();
    return true;
  }
  bool OnShowPermissionPrompt(CefRefPtr<CefBrowser>, uint64_t, const CefString&, uint32_t,
                              CefRefPtr<CefPermissionPromptCallback> callback) override {
    callback->Continue(CEF_PERMISSION_RESULT_DENY);
    return true;
  }
  bool CanDownload(CefRefPtr<CefBrowser>, const CefString&, const CefString&) override { return false; }
  bool OnBeforeDownload(CefRefPtr<CefBrowser>, CefRefPtr<CefDownloadItem>, const CefString&,
                        CefRefPtr<CefBeforeDownloadCallback>) override {
    return true; // Callback dropped unexecuted: the download is canceled.
  }
  void OnDownloadUpdated(CefRefPtr<CefBrowser>, CefRefPtr<CefDownloadItem>,
                         CefRefPtr<CefDownloadItemCallback> callback) override {
    callback->Cancel();
  }
  // No context menu: removes view-source, print, inspect, save-as entries.
  void OnBeforeContextMenu(CefRefPtr<CefBrowser>, CefRefPtr<CefFrame>, CefRefPtr<CefContextMenuParams>,
                           CefRefPtr<CefMenuModel> model) override {
    model->Clear();
  }
  // Suppress console output (no page logging).
  bool OnConsoleMessage(CefRefPtr<CefBrowser>, cef_log_severity_t, const CefString&, const CefString&,
                        int) override { return true; }
  // Refuse drops of files into the page.
  bool OnDragEnter(CefRefPtr<CefBrowser>, CefRefPtr<CefDragData> data, DragOperationsMask) override {
    if (offline) return true; // Offline: refuse every drop (no link/text navigation).
    return data && data->IsFile();
  }
  IMPLEMENT_REFCOUNTING(Client);
};
}  // namespace

extern "C" int beta_prepare() {
  NSApplication* app = [BetaApplication sharedApplication];
  return [app conformsToProtocol:@protocol(CefAppProtocol)] ? 1 : 0;
}

extern "C" int beta_init(const char* tempProfile) {
  if (initState != Init::None) return initState == Init::Ready ? 1 : 0;
  initState = Init::Failed;
  if (![NSThread isMainThread] || ![NSApp conformsToProtocol:@protocol(CefAppProtocol)]) return 0;
  if (!tempProfile || tempProfile[0] != '/') return 0;
  BOOL isDir = NO;
  if (![[NSFileManager defaultManager] fileExistsAtPath:@(tempProfile) isDirectory:&isDir] || !isDir) return 0;
  if (!loader.LoadInMain()) return 0;
  // Fixed argv: host process arguments never reach Chromium.
  char name[] = "cercano-beta";
  char offline[] = "--disable-background-networking";
  char* argv[] = {name, offline, nullptr};
  CefSettings settings;
  NSString* helper = [[[NSBundle mainBundle] privateFrameworksPath]
      stringByAppendingPathComponent:@"Cercano.Desktop Helper.app/Contents/MacOS/Cercano.Desktop Helper"];
  if (!helper || ![[NSFileManager defaultManager] isExecutableFileAtPath:helper]) return 0;
  CefString(&settings.browser_subprocess_path) = [helper UTF8String];
  settings.no_sandbox = false;           // Sandboxed helper processes.
  settings.remote_debugging_port = 0;    // No DevTools endpoint.
  settings.log_severity = LOGSEVERITY_DISABLE;
  settings.persist_session_cookies = false;
  // Dedicated OSCrypt names: never shared with probe/check or other apps.
  constexpr char service[] = "ai.cercano.desktop.beta.SafeStorage";
  constexpr char account[] = "Cercano Beta";
  CefString(&settings.keychain_service_name) = service;
  CefString(&settings.keychain_account_name) = account;
  if (CefString(&settings.keychain_service_name) != service ||
      CefString(&settings.keychain_account_name) != account) return 0;
  // Disposable installation-level root; no cache_path, so no persistent profile.
  CefString(&settings.root_cache_path) = tempProfile;
  if (!CefInitialize(CefMainArgs(2, argv), settings, nullptr, nullptr)) return 0;
  initState = Init::Ready;
  return 1;
}

namespace {
// Shared creation. `offline` non-null: dedicated offline tab serving `page`
// from memory with JavaScript disabled.
int CreateTab(int id, void* parentNSView, const std::string& page, beta_event_fn event,
              CefRefPtr<OfflinePolicy> offline) {
  NSView* parent = (__bridge NSView*)parentNSView;
  auto owned = std::make_unique<Tab>();
  Tab* t = owned.get();
  t->id = id;
  t->event = event;
  t->offline = offline != nullptr;
  NSRect bounds = parent && !NSIsEmptyRect(parent.bounds) ? parent.bounds : NSMakeRect(0, 0, 800, 600);
  t->holder = [[NSView alloc] initWithFrame:bounds];
  t->holder.autoresizesSubviews = YES;
  tabs[id] = std::move(owned); // Before CreateContext: its init callback looks the tab up.
  Reparent(t, parent);
  // Empty settings: no cache_path, so this tab's site data is memory-only and
  // not shared with the global context or any other tab.
  // Offline tabs additionally route every context request through the offline
  // policy with default handling disabled.
  t->context = CefRequestContext::CreateContext(CefRequestContextSettings(), new ContextHandler(id, offline));
  if (!t->context) { Teardown(t); tabs.erase(id); return 0; }
  CefWindowInfo info;
  info.SetAsChild((__bridge void*)t->holder, CefRect(0, 0, bounds.size.width, bounds.size.height));
  info.runtime_style = CEF_RUNTIME_STYLE_ALLOY;
  CefBrowserSettings browserSettings;
  if (offline) {
    // Per-browser: no script, storage, WebGL, clipboard or remote fonts.
    browserSettings.javascript = STATE_DISABLED;
    browserSettings.javascript_close_windows = STATE_DISABLED;
    browserSettings.javascript_access_clipboard = STATE_DISABLED;
    browserSettings.javascript_dom_paste = STATE_DISABLED;
    browserSettings.local_storage = STATE_DISABLED;
    browserSettings.webgl = STATE_DISABLED;
    browserSettings.remote_fonts = STATE_DISABLED;
  }
  t->createPending = true; // Set before the call; OnAfterCreated clears it.
  if (!CefBrowserHost::CreateBrowser(info, new Client(id, offline), page, browserSettings, nullptr, t->context)) {
    t = Find(id);
    if (t) { Teardown(t); tabs.erase(id); }
    return 0;
  }
  return 1;
}
bool CanCreate(int id, beta_event_fn event) {
  return initState == Init::Ready && !shuttingDown && !pumping && event && !Find(id);
}
}  // namespace

extern "C" int beta_create(int id, void* parentNSView, const char* url, beta_event_fn event) {
  if (!CanCreate(id, event) || !url) return 0;
  const std::string page(url);
  if (!IsHttpsUrl(page)) return 0;
  return CreateTab(id, parentNSView, page, event, nullptr);
}

extern "C" int beta_create_html(int id, void* parentNSView, const char* url, const char* html, int length,
                                beta_event_fn event) {
  if (!CanCreate(id, event) || length < 0 || (length > 0 && !html)) return 0;
  // `url` is caller metadata only: validated, never loaded, stored or emitted.
  if (url && url[0] && !IsHttpsUrl(url)) return 0;
  // Synchronous copy: the caller's buffer is not referenced after return.
  std::string body = length > 0 ? std::string(html, static_cast<size_t>(length)) : std::string();
  CefRefPtr<OfflinePolicy> offline = new OfflinePolicy(MakeOfflineUrl(), std::move(body));
  return CreateTab(id, parentNSView, offline->Url(), event, offline);
}

extern "C" void beta_attach(int id, void* parentNSView) {
  Tab* t = Find(id);
  if (!t || t->closeRequested || t->closePending || t->teardownPending) return;
  NSView* view = (__bridge NSView*)parentNSView;
  if (view == t->parent && t->holder.superview == view) return;
  Reparent(t, view);
}

extern "C" void beta_close(int id) {
  if (Tab* t = Find(id)) {
    StopObserving(t);
    RequestClose(t);
  }
}

extern "C" void beta_command(int id, int action) {
  Tab* t = Find(id);
  if (!t || !t->browser || t->closeRequested) return;
  if (t->offline && action != BETA_RELOAD) return; // Single page: no history.
  switch (action) {
    case BETA_BACK: if (t->browser->CanGoBack()) t->browser->GoBack(); break;
    case BETA_FORWARD: if (t->browser->CanGoForward()) t->browser->GoForward(); break;
    case BETA_RELOAD: t->browser->Reload(); break;
    default: break;
  }
}

extern "C" void beta_pump() {
  if (initState != Init::Ready || pumping) return;
  pumping = true;
  CefDoMessageLoopWork();
  pumping = false;
  // Finish closes outside CEF callbacks. Collect ids first: teardown may let
  // OnBeforeClose run (and erase tabs) during later CEF work.
  std::vector<int> ready;
  for (auto& [tabId, tab] : tabs)
    if (tab->teardownPending) ready.push_back(tabId);
  for (int tabId : ready)
    if (Tab* t = Find(tabId)) Teardown(t);
}

extern "C" int beta_shutdown() {
  if (initState == Init::Shutdown || initState == Init::None) return 1;
  if (initState != Init::Ready) { initState = Init::Shutdown; return 1; }
  if (pumping) return 0;
  shuttingDown = true;
  std::vector<int> ids;
  for (auto& [tabId, tab] : tabs) ids.push_back(tabId);
  for (int tabId : ids)
    if (Tab* t = Find(tabId)) { StopObserving(t); RequestClose(t); }
  beta_pump();
  if (!tabs.empty()) return 0;
  CefShutdown();
  initState = Init::Shutdown; // CEF cannot be re-initialized in this process.
  return 1;
}
