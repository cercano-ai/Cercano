// Disposable observation fixture, NOT an authentication/authorization adapter.
#include <CoreGraphics/CGSession.h>
#include <Security/AuthSession.h>
#include <bsm/audit.h>
#include <bsm/libbsm.h>
#include <errno.h>
#include <signal.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/un.h>
#include <sys/wait.h>
#include <unistd.h>

static bool exact_token(int rc, socklen_t requested, socklen_t returned) {
    return rc == 0 && requested == sizeof(audit_token_t) && returned == sizeof(audit_token_t);
}
static void gui_number(CFDictionaryRef d, CFStringRef key, const char *name) {
    CFTypeRef v = CFDictionaryGetValue(d, key);
    int64_t n;
    if (v && CFGetTypeID(v) == CFNumberGetTypeID() &&
        CFNumberGetValue(v, kCFNumberSInt64Type, &n))
        printf(" gui.%s=%lld\n", name, (long long)n);
    else printf(" gui.%s=absent-or-wrong-type\n", name);
}
static void gui_bool(CFDictionaryRef d, CFStringRef key, const char *name) {
    CFTypeRef v = CFDictionaryGetValue(d, key);
    if (v && CFGetTypeID(v) == CFBooleanGetTypeID())
        printf(" gui.%s=%d\n", name, CFBooleanGetValue((CFBooleanRef)v));
    else printf(" gui.%s=absent-or-wrong-type\n", name);
}
static bool observe(int fd, const char *role) {
    printf("[%s]\n", role);
    auditinfo_addr_t own = {0};
    errno = 0;
    int ar = getaudit_addr(&own, (int)sizeof(own));
    int ae = ar == -1 ? errno : 0;
    printf(" own.euid=%u audit.rc=%d errno=%d", (unsigned)geteuid(), ar, ae);
    if (ar == 0) printf(" audit.asid=%u audit.flags=0x%llx", (unsigned)own.ai_asid,
                        (unsigned long long)(own.ai_flags &
                        (AU_SESSION_FLAG_IS_INITIAL | AU_SESSION_FLAG_HAS_GRAPHIC_ACCESS |
                         AU_SESSION_FLAG_HAS_TTY | AU_SESSION_FLAG_IS_REMOTE |
                         AU_SESSION_FLAG_HAS_CONSOLE_ACCESS | AU_SESSION_FLAG_HAS_AUTHENTICATED)));
    puts("");
    SecuritySessionId sid = 0;
    SessionAttributeBits flags = 0;
    OSStatus sr = SessionGetInfo(callerSecuritySession, &sid, &flags);
    printf(" security.status=%d", (int)sr);
    if (sr == errSessionSuccess)
        printf(" security.id=%u security.flags=0x%x", (unsigned)sid,
               (unsigned)(flags & (sessionIsRoot | sessionHasGraphicAccess | sessionHasTTY | sessionIsRemote)));
    puts("");
    CFDictionaryRef d = CGSessionCopyCurrentDictionary();
    printf(" gui.dictionary=%s\n", d ? "present" : "NULL");
    if (d) {
        gui_number(d, kCGSessionUserIDKey, "uid");
        gui_number(d, kCGSessionConsoleSetKey, "console_set");
        gui_bool(d, kCGSessionOnConsoleKey, "on_console");
        gui_bool(d, kCGSessionLoginDoneKey, "login_done");
        CFRelease(d);
    }
    audit_token_t token = {0};
    socklen_t size = sizeof(token);
    errno = 0;
    int r = getsockopt(fd, SOL_LOCAL, LOCAL_PEERTOKEN, &token, &size);
    int e = r == -1 ? errno : 0;
    bool valid = exact_token(r, sizeof(token), size);
    printf(" peer.rc=%d errno=%d requested=%zu returned=%u exact=%d\n", r, e, sizeof(token), (unsigned)size, valid);
    if (valid) {
        // Use SDK converters only after exact size checks. Equality is an observation,
        // NEVER proof of GUI authorization, readiness, consent, or session equivalence.
        uid_t uid = audit_token_to_euid(token);
        au_asid_t asid = audit_token_to_asid(token);
        printf(" peer.euid=%u peer.asid=%u euid_equal=%d audit_asid_equal=", (unsigned)uid,
               (unsigned)asid, uid == geteuid());
        if (ar == 0) printf("%d\n", asid == own.ai_asid); else puts("unknown");
    }
    const socklen_t lengths[] = {0, sizeof(token)-1, sizeof(token)+1};
    for (size_t i = 0; i < sizeof(lengths)/sizeof(lengths[0]); ++i) {
        unsigned char storage[sizeof(audit_token_t)+1] = {0};
        size = lengths[i]; errno = 0;
        r = getsockopt(fd, SOL_LOCAL, LOCAL_PEERTOKEN, storage, &size);
        e = r == -1 ? errno : 0;
        printf(" malformed.requested=%u rc=%d errno=%d returned=%u decode_allowed=%d\n",
               (unsigned)lengths[i], r, e, (unsigned)size, exact_token(r, lengths[i], size));
        // Intentionally never decode malformed-request output, even on OS success.
    }
    size = sizeof(token); errno = 0;
    r = getsockopt(fd, SOL_LOCAL, 0x7fffffff, &token, &size);
    e = r == -1 ? errno : 0;
    printf(" unknown_option.rc=%d errno=%d returned=%u (never decoded)\n", r, e, (unsigned)size);
    puts(" gui_authorization=NOT_ESTABLISHED");
    return valid;
}
int main(int argc, char **argv) {
    if (argc != 2) return 64;
    // Synthetic size-validator tests: not represented as kernel observations.
    const socklen_t n = sizeof(audit_token_t);
    if (!exact_token(0,n,n) || exact_token(-1,n,n) || exact_token(0,n,n-1) ||
        exact_token(0,n,n+1) || exact_token(0,n-1,n) || exact_token(0,0,0)) return 65;
    setvbuf(stdout, NULL, _IONBF, 0);
    puts("synthetic_size_gate=PASS (not OS results)");
    struct sockaddr_un addr = {0};
    addr.sun_family = AF_UNIX;
    if (strlen(argv[1]) >= sizeof(addr.sun_path)) return 66;
    strcpy(addr.sun_path, argv[1]);
    addr.sun_len = (unsigned char)SUN_LEN(&addr);
    umask(0077);
    int listener = socket(AF_UNIX, SOCK_STREAM, 0);
    if (listener < 0) { perror("socket"); return 1; }
    // Negative API-context observation: no fabricated unsupported-platform branch.
    audit_token_t t = {0}; socklen_t size = sizeof(t); errno = 0;
    int r = getsockopt(listener, SOL_LOCAL, LOCAL_PEERTOKEN, &t, &size);
    printf("unconnected.rc=%d errno=%d returned=%u (never decoded)\n", r, r == -1 ? errno : 0, (unsigned)size);
    if (bind(listener, (struct sockaddr *)&addr, addr.sun_len) || chmod(argv[1],0600) || listen(listener,1)) {
        perror("listen setup"); close(listener); return 1;
    }
    pid_t child = fork();
    if (child == -1) { perror("fork"); close(listener); return 1; }
    if (child == 0) {
        close(listener);
        int fd = socket(AF_UNIX, SOCK_STREAM, 0);
        if (fd < 0 || connect(fd, (struct sockaddr *)&addr, addr.sun_len)) { perror("connect"); _exit(1); }
        char byte;
        if (read(fd, &byte, 1) != 1) _exit(1);
        bool ok = observe(fd, "client");
        if (write(fd, "x", 1) != 1) ok = false;
        close(fd); _exit(ok ? 0 : 2);
    }
    int fd = accept(listener, NULL, NULL);
    close(listener);
    bool ok = false;
    if (fd >= 0) {
        ok = observe(fd, "server");
        char byte;
        if (write(fd,"x",1) != 1 || read(fd,&byte,1) != 1) ok = false;
        close(fd);
    } else perror("accept");
    int status = 0;
    if (waitpid(child,&status,0) != child || !WIFEXITED(status) || WEXITSTATUS(status) != 0) ok = false;
    // Runner owns temporary directory and bounded process-group cleanup.
    puts(ok ? "probe=PASS (observation only)" : "probe=BLOCKED");
    return ok ? 0 : 2;
}
