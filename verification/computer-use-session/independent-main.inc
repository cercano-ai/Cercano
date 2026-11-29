// Appended to the restricted observation helpers from probe.c, before its main.
#import <AppKit/AppKit.h>
#include <sys/event.h>
#include <fcntl.h>

static void expired(int sig) {
    (void)sig;
    static const char msg[] = "native_watchdog=EXPIRED\n";
    (void)write(STDERR_FILENO, msg, sizeof(msg)-1);
    _exit(124);
}
int main(int argc, char **argv) {
    // Installed before ALL AppKit/socket operations; bounds blocking calls too.
    struct sigaction sa = {0};
    sa.sa_handler = expired;
    if (sigaction(SIGALRM, &sa, NULL)) return 70;
    alarm(18);
    if (signal(SIGPIPE, SIG_IGN) == SIG_ERR) return 70;
    setvbuf(stdout, NULL, _IONBF, 0);
    umask(0077);
    const socklen_t n = sizeof(audit_token_t);
    if (!exact_token(0,n,n) || exact_token(-1,n,n) || exact_token(0,n,n-1) ||
        exact_token(0,n,n+1) || exact_token(0,n-1,n) || exact_token(0,0,0)) return 65;
    puts("synthetic_size_gate=PASS (not OS results)");
    if (argc == 2 && !strcmp(argv[1], "--synthetic")) return 0;
    if (argc != 3) return 64;
    bool server = !strcmp(argv[1], "server");
    if (!server && strcmp(argv[1], "client")) return 64;
    if (!server) {
        @autoreleasepool {
            NSApplication *app = [NSApplication sharedApplication];
            if (![app setActivationPolicy:NSApplicationActivationPolicyProhibited]) return 71;
            puts("appkit=initialized activation_policy=prohibited windows_created=0");
        }
    }
    struct sockaddr_un addr = {0};
    addr.sun_family = AF_UNIX;
    if (strlen(argv[2]) >= sizeof(addr.sun_path)) return 66;
    strcpy(addr.sun_path, argv[2]);
    addr.sun_len = (unsigned char)SUN_LEN(&addr);
    int fd = socket(AF_UNIX, SOCK_STREAM, 0);
    if (fd < 0) return 72;
    bool ok = false;
    if (server) {
        if (bind(fd, (struct sockaddr *)&addr, addr.sun_len) ||
            chmod(argv[2], 0600) || listen(fd, 1)) return 73;
        puts("server=READY socket_mode=0600");
        int peer = accept(fd, NULL, NULL);
        close(fd);
        if (peer < 0) return 74;
        pid_t pid = 0;
        if (!transfer(peer, &pid, sizeof(pid), false) || pid <= 1) return 75;
        // PID is supplied by this one private-socket client, not enumerated.
        // Never signal it. Register exit observation BEFORE allowing it to exit.
        int kq = kqueue();
        struct kevent change, event;
        EV_SET(&change, (uintptr_t)pid, EVFILT_PROC, EV_ADD | EV_ENABLE | EV_ONESHOT,
               NOTE_EXIT, 0, NULL);
        if (kq < 0 || kevent(kq, &change, 1, NULL, 0, NULL) < 0) return 76;
        char go = 'g';
        if (!transfer(peer, &go, 1, true)) return 77;
        ok = protocol_observe(peer, true);
        close(peer);
        struct timespec timeout = {12, 0};
        int count = kevent(kq, NULL, 0, &event, 1, &timeout);
        bool exited = count == 1 && event.filter == EVFILT_PROC &&
            event.ident == (uintptr_t)pid && (event.fflags & NOTE_EXIT) && !(event.flags & EV_ERROR);
        printf("client.native_exit_observed=%d\n", exited);
        close(kq);
        if (!exited) ok = false;
        if (unlink(argv[2])) ok = false;
    } else {
        if (connect(fd, (struct sockaddr *)&addr, addr.sun_len)) return 78;
        pid_t pid = getpid(); char go = 0;
        if (!transfer(fd, &pid, sizeof(pid), true) || !transfer(fd, &go, 1, false) || go != 'g') return 79;
        ok = protocol_observe(fd, false);
        close(fd);
    }
    puts(ok ? "native_completion=PASS (observation only)" : "native_completion=BLOCKED");
    return ok ? 0 : 2;
}
