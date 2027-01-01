// Offline socketpair tests: fake observe only, no AppKit/session/native queries.
#include <assert.h>
#include <errno.h>
#include <poll.h>
#include <signal.h>
#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <sys/wait.h>
#include <unistd.h>

static int report_fd;
static bool server_result, client_result;
static bool observe(int fd, const char *role) {
    if (!strcmp(role, "client")) return client_result;
    // Force the server observation AFTER the client sent completion. The
    // client must still be blocked awaiting the ACK, not reporting/closing.
    char done;
    assert(recv(fd, &done, 1, MSG_PEEK) == 1);
    assert(done == (client_result ? 'd' : 'f'));
    struct pollfd p = {report_fd, POLLIN, 0};
    assert(poll(&p, 1, 50) == 0);
    return server_result;
}
#include "independent-protocol.h"

int main(int argc, char **argv) {
    assert(argc == 2);
    alarm(3);
    signal(SIGPIPE, SIG_IGN);
    int mode = atoi(argv[1]), pair[2], report[2];
    server_result = mode != 1;
    client_result = mode != 2;
    assert(socketpair(AF_UNIX, SOCK_STREAM, 0, pair) == 0);
    assert(pipe(report) == 0);
    pid_t pid = fork();
    assert(pid >= 0);
    if (!pid) {
        close(pair[0]); close(report[0]);
        bool ok = protocol_observe(pair[1], false);
        assert(write(report[1], "x", 1) == 1);
        close(pair[1]); close(report[1]);
        // Server observation failure is not a client observation failure:
        // ACK means finished, not passed.
        _exit(ok == (client_result && mode < 3) ? 0 : 1);
    }
    close(pair[1]); close(report[1]); report_fd = report[0];
    if (mode < 3) {
        bool ok = protocol_observe(pair[0], true);
        assert(ok == (server_result && client_result));
    } else {
        char done;
        assert(read(pair[0], &done, 1) == 1 && done == 'd');
        if (mode == 3) assert(write(pair[0], "!", 1) == 1);
        // Mode 4: EOF without ACK must fail too.
    }
    close(pair[0]);
    int status;
    assert(waitpid(pid, &status, 0) == pid);
    assert(WIFEXITED(status) && WEXITSTATUS(status) == 0);
    close(report[0]);
    puts("protocol_fake_outcome=PASS");
    return 0;
}
