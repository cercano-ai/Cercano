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

namespace {
CefScopedLibraryLoader loader;
CefRefPtr<CefBrowser> browser;
int state = 0;
void (*notifyClosed)();
class Client final : public CefClient, public CefLifeSpanHandler, public CefLoadHandler, public CefRequestHandler {
  const std::string target;
 public:
  explicit Client(const std::string& page) : target(page) {}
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
    browser = b;
    auto actual = b->GetHost()->GetRequestContext();
    auto global = CefRequestContext::GetGlobalContext();
    if (!actual || !global || actual->IsGlobal() || actual->IsSharingWith(global) ||
        !actual->GetCachePath().empty()) {
      fprintf(stderr, "Unexpected browser storage context\n");
      b->GetHost()->CloseBrowser(true);
      return;
    }
    fprintf(stderr, "Dedicated in-memory browser context\n");
  }
  void OnRenderProcessTerminated(CefRefPtr<CefBrowser>, TerminationStatus status,
                                 int, const CefString&) override {
    fprintf(stderr, "Renderer terminated: %d\n", static_cast<int>(status));
  }
  void OnLoadEnd(CefRefPtr<CefBrowser>, CefRefPtr<CefFrame> frame, int) override {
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
  void OnBeforeClose(CefRefPtr<CefBrowser>) override { fprintf(stderr,"OnBeforeClose\n"); browser = nullptr; state = 2; notifyClosed(); }
  IMPLEMENT_REFCOUNTING(Client);
};
}

extern "C" void probe_prepare() { [ProbeApplication sharedApplication]; }
extern "C" int probe_start(NSWindow* window, const char* profile, void (*closed)()) {
  notifyClosed = closed;
  if (!loader.LoadInMain()) return 0;
  char name[] = "cefsimple";
  char offline[] = "--disable-background-networking";
  char* argv[] = {name, offline, nullptr};
  CefSettings settings;
  // OSCrypt's defaults are shared with Chromium regardless of profile path.
  // Never reuse these probe names for a distributed app or existing data.
  constexpr char service[] = "ai.cercano.desktop.cefcheck.SafeStorage";
  constexpr char account[] = "Cercano CEF Check";
  CefString(&settings.keychain_service_name) = service;
  CefString(&settings.keychain_account_name) = account;
  if (CefString(&settings.keychain_service_name) != service ||
      CefString(&settings.keychain_account_name) != account) return 0;
  CefString(&settings.root_cache_path) = profile;
  if (!CefInitialize(CefMainArgs(2, argv), settings, nullptr, nullptr)) return 0;
  NSView* parent = window.contentView;
  CefWindowInfo info;
  info.SetAsChild((__bridge void*)parent, CefRect(0, 0, parent.bounds.size.width, parent.bounds.size.height));
  const char* fixture = "data:text/html,<meta http-equiv='Content-Security-Policy' content=\"default-src 'none'\"><h1>Local check</h1><input><div style='height:2000px'></div>";
  std::string page = fixture;
  if (const char* testPort = getenv("PROBE_TLS_PORT")) {
    std::string port(testPort);
    if (port.empty() || port.size() > 5 || port.find_first_not_of("0123456789") != std::string::npos) return 0;
    page = "https://127.0.0.1:" + port + "/";
  }
  // No cache_path: keep this browser's site data in memory. The process
  // still has its disposable root_cache_path for installation-level files.
  auto context = CefRequestContext::CreateContext(CefRequestContextSettings(), nullptr);
  if (!context) return 0;
  return CefBrowserHost::CreateBrowser(info, new Client(page), page, CefBrowserSettings(), nullptr, context);
}
extern "C" int probe_pump(int close) {
  static bool closing = false;
  if (close && browser && !closing) {
    closing = true;
    fprintf(stderr, "CEF close requested\n");
    browser->GetHost()->CloseBrowser(true);
  }
  CefDoMessageLoopWork();
  return state;
}
extern "C" void probe_shutdown() { CefShutdown(); }
extern "C" int probe_can_close() {
  return browser && browser->GetHost()->TryCloseBrowser();
}
