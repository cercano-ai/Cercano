/* Disposable developer-only Keychain probe. No credential output. */
#include <CoreFoundation/CoreFoundation.h>
#include <Security/Security.h>
#include <signal.h>
#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <uuid/uuid.h>

/* Required legacy process-wide no-UI switch and defense-in-depth query flag.
 * Their SDK deprecations are intentional; no other warnings are suppressed. */
#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Wdeprecated-declarations"
static OSStatus get_ui(Boolean *v) { return SecKeychainGetUserInteractionAllowed(v); }
static OSStatus set_ui(Boolean v) { return SecKeychainSetUserInteractionAllowed(v); }
static void no_ui(CFMutableDictionaryRef q) {
    CFDictionarySetValue(q, kSecUseAuthenticationUI, kSecUseAuthenticationUIFail);
}
#pragma clang diagnostic pop

static volatile sig_atomic_t interrupted;
static void stop(int sig) { interrupted = sig; }
static const char *category(OSStatus s) {
    switch (s) {
    case errSecSuccess: return "success";
    case errSecItemNotFound: return "not-found";
    case errSecDuplicateItem: return "duplicate-blocked";
    case errSecInteractionNotAllowed: return "interaction-required-or-locked";
    case errSecAuthFailed: return "authentication-denied";
    case errSecUserCanceled: return "user-canceled";
    case errSecNotAvailable: return "store-unavailable";
    case errSecParam: return "invalid-parameters";
    default: return "other-error-blocked";
    }
}
static bool expect(const char *phase, OSStatus s, OSStatus wanted) {
    printf("phase=%s status=%d category=%s\n", phase, (int)s, category(s));
    return s == wanted;
}
static CFMutableDictionaryRef dictionary(void) {
    CFMutableDictionaryRef q = CFDictionaryCreateMutable(NULL, 0,
        &kCFTypeDictionaryKeyCallBacks, &kCFTypeDictionaryValueCallBacks);
    return q;
}
static CFMutableDictionaryRef selector(CFStringRef service, CFStringRef account) {
    CFMutableDictionaryRef q = dictionary();
    if (!q) return NULL;
    CFDictionarySetValue(q, kSecClass, kSecClassGenericPassword);
    CFDictionarySetValue(q, kSecAttrService, service);
    CFDictionarySetValue(q, kSecAttrAccount, account);
    CFDictionarySetValue(q, kSecAttrSynchronizable, kCFBooleanFalse);
    no_ui(q);
    return q;
}

typedef struct {
    OSStatus (*add)(CFDictionaryRef, CFTypeRef *);
    OSStatus (*read)(CFDictionaryRef, CFTypeRef *);
    OSStatus (*update)(CFDictionaryRef, CFDictionaryRef);
    OSStatus (*remove)(CFDictionaryRef);
} Backend;
static bool read_value(Backend b, CFDictionaryRef base, CFDataRef wanted,
                       const char *phase, bool missing) {
    CFMutableDictionaryRef q = CFDictionaryCreateMutableCopy(NULL, 0, base);
    if (!q) return false;
    CFDictionarySetValue(q, kSecMatchLimit, kSecMatchLimitOne);
    /* Missing checks return no data; never enumerate or read a colliding item. */
    if (!missing) CFDictionarySetValue(q, kSecReturnData, kCFBooleanTrue);
    CFTypeRef result = NULL;
    OSStatus s = b.read(q, missing ? NULL : &result);
    CFRelease(q);
    bool ok = expect(phase, s, missing ? errSecItemNotFound : errSecSuccess);
    if (!missing && ok) {
        ok = result && CFGetTypeID(result) == CFDataGetTypeID() && CFEqual(result, wanted);
        printf("phase=%s exact-data-match=%s\n", phase, ok ? "yes" : "NO");
    }
    if (result) CFRelease(result);
    return ok;
}
/* One exit funnel: delete only after successful Add, including read/update errors.
 * Never retry Add, replace an item, or delete a duplicate/missing-before collision. */
static int exercise(Backend b, CFDictionaryRef base, CFDataRef first, CFDataRef second,
                    bool *residual) {
    bool owned = false;
    int rc = 1;
    *residual = false;
    if (interrupted || !read_value(b, base, NULL, "missing-before", true)) goto done;
    if (interrupted) goto done;
    CFMutableDictionaryRef add = CFDictionaryCreateMutableCopy(NULL, 0, base);
    if (!add) goto done;
    CFDictionarySetValue(add, kSecValueData, first);
    OSStatus s = b.add(add, NULL);
    CFRelease(add);
    owned = s == errSecSuccess;
    if (!expect("create", s, errSecSuccess) || interrupted) goto done;
    if (!read_value(b, base, first, "read-created", false) || interrupted) goto done;
    CFMutableDictionaryRef changes = dictionary();
    if (!changes) goto done;
    CFDictionarySetValue(changes, kSecValueData, second);
    s = b.update(base, changes);
    CFRelease(changes);
    if (!expect("update", s, errSecSuccess) || interrupted) goto done;
    if (!read_value(b, base, second, "read-updated", false) || interrupted) goto done;
    s = b.remove(base);
    if (!expect("delete", s, errSecSuccess)) goto done;
    owned = false;
    if (!read_value(b, base, NULL, "missing-after", true) || interrupted) goto done;
    rc = 0;
done:
    if (owned) {
        s = b.remove(base);
        if (expect("cleanup-owned", s, errSecSuccess) || s == errSecItemNotFound)
            owned = false;
    }
    *residual = owned;
    return rc;
}

/* In-memory backend exercises the same lifecycle without ANY SecItem calls. */
static CFDataRef fake_data;
static int fault, reads, removes;
static OSStatus fake_add(CFDictionaryRef q, CFTypeRef *out) {
    (void)out;
    if (fault == 1) return errSecDuplicateItem;
    fake_data = CFRetain(CFDictionaryGetValue(q, kSecValueData));
    return errSecSuccess;
}
static OSStatus fake_read(CFDictionaryRef q, CFTypeRef *out) {
    (void)q;
    ++reads;
    if (fault == 2 && reads == 2) return errSecAuthFailed;
    if (fault == 5 && reads == 1) return errSecSuccess;
    if (!fake_data) return errSecItemNotFound;
    if (out) *out = CFRetain(fake_data);
    return errSecSuccess;
}
static OSStatus fake_update(CFDictionaryRef q, CFDictionaryRef changes) {
    (void)q;
    if (fault == 3) return errSecInteractionNotAllowed;
    CFRelease(fake_data);
    fake_data = CFRetain(CFDictionaryGetValue(changes, kSecValueData));
    return errSecSuccess;
}
static OSStatus fake_remove(CFDictionaryRef q) {
    (void)q;
    ++removes;
    if (fault == 4) return errSecInteractionNotAllowed;
    if (fake_data) CFRelease(fake_data);
    fake_data = NULL;
    return errSecSuccess;
}
static int self_test(CFDictionaryRef q, CFDataRef a, CFDataRef b) {
    Backend fake = {fake_add, fake_read, fake_update, fake_remove};
    for (fault = 0; fault <= 5; ++fault) {
        reads = removes = 0;
        bool residual = false;
        int rc = exercise(fake, q, a, b, &residual);
        bool ok = (rc == 0) == (fault == 0) && residual == (fault == 4)
            && removes == ((fault == 1 || fault == 5) ? 0 : fault == 4 ? 2 : 1);
        if (fake_data) CFRelease(fake_data);
        fake_data = NULL;
        if (!ok) return 1;
    }
    puts("synthetic-validation=PASS (no Security store or interaction API calls)");
    return 0;
}
int main(int argc, char **argv) {
    bool synthetic = argc == 2 && strcmp(argv[1], "--self-test") == 0;
    if (!synthetic && !(argc == 2 && strcmp(argv[1], "--run-approved") == 0)) {
        fputs("usage: probe --self-test | --run-approved\n", stderr);
        return 2;
    }
    setvbuf(stdout, NULL, _IONBF, 0);
    uuid_t id1, id2;
    uuid_string_t u1, u2;
    uuid_generate_random(id1); uuid_generate_random(id2);
    uuid_unparse_lower(id1, u1); uuid_unparse_lower(id2, u2);
    char service[128], account[128];
    snprintf(service, sizeof(service), "cercano.computeruse-test.service.%s", u1);
    snprintf(account, sizeof(account), "cercano.computeruse-test.account.%s", u2);
    CFStringRef svc = CFStringCreateWithCString(NULL, service, kCFStringEncodingUTF8);
    CFStringRef acct = CFStringCreateWithCString(NULL, account, kCFStringEncodingUTF8);
    if (!svc || !acct) return 1;
    CFMutableDictionaryRef q = selector(svc, acct);
    if (!q) { CFRelease(svc); CFRelease(acct); return 1; }
    unsigned char v1[32], v2[32];
    arc4random_buf(v1, sizeof(v1)); arc4random_buf(v2, sizeof(v2));
    CFDataRef a = CFDataCreate(NULL, v1, sizeof(v1));
    CFDataRef b = CFDataCreate(NULL, v2, sizeof(v2));
    for (size_t i = 0; i < sizeof(v1); ++i) {
        ((volatile unsigned char *)v1)[i] = 0;
        ((volatile unsigned char *)v2)[i] = 0;
    }
    if (!a || !b) return 1;
    int rc = 1;
    if (synthetic) { rc = self_test(q, a, b); goto finish; }
    /* Print public selectors BEFORE any possible creation, including timeout/crash. */
    printf("selectors class=generic-password synchronizable=false service=%s account=%s\n",
           service, account);
    struct sigaction sa = {0};
    sa.sa_handler = stop;
    sigemptyset(&sa.sa_mask);
    if (sigaction(SIGTERM, &sa, NULL) || sigaction(SIGINT, &sa, NULL)) goto finish;
    Boolean previous = true, current = true;
    if (!expect("get-interaction", get_ui(&previous), errSecSuccess)) goto finish;
    /* Even a failed setter is followed by a restoration attempt. */
    bool residual = false;
    if (expect("disable-interaction", set_ui(false), errSecSuccess) &&
        expect("verify-interaction", get_ui(&current), errSecSuccess) && !current) {
        Backend native = {SecItemAdd, SecItemCopyMatching, SecItemUpdate, SecItemDelete};
        rc = exercise(native, q, a, b, &residual);
    } else puts("BLOCKED: cannot establish no-interaction state; no SecItem calls");
    if (residual) {
        printf("RESIDUAL owned item: class=generic-password synchronizable=false service=%s account=%s\n",
               service, account);
        rc = 1;
    }
    if (!expect("restore-interaction", set_ui(previous), errSecSuccess)) rc = 1;
    else {
        current = !previous;
        if (!expect("verify-restored", get_ui(&current), errSecSuccess) || current != previous) rc = 1;
    }
    if (interrupted) rc = 1;
finish:
    /* CFData buffers are released; immutable copies cannot promise zeroization. */
    CFRelease(a); CFRelease(b); CFRelease(q); CFRelease(svc); CFRelease(acct);
    printf("result=%s\n", rc == 0 ? "PASS" : "BLOCKED/FAIL");
    return rc;
}
