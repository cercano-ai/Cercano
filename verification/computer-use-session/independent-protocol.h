static bool transfer(int fd, void *data, size_t count, bool sending) {
    char *p = data;
    while (count) {
        ssize_t n = sending ? write(fd, p, count) : read(fd, p, count);
        if (n < 0 && errno == EINTR) continue;
        if (n <= 0) return false;
        p += n; count -= (size_t)n;
    }
    return true;
}
// Both endpoints stay connected until server observe() has returned. The ACK
// acknowledges completion, NOT success; failed observations must still exit.
static bool protocol_observe(int fd, bool server) {
    bool ok = observe(fd, server ? "server" : "client");
    char done = ok ? 'd' : 'f', ack = 'a';
    if (server) {
        if (!transfer(fd, &done, 1, false) || done != 'd') ok = false;
        if (!transfer(fd, &ack, 1, true)) ok = false;
    } else {
        if (!transfer(fd, &done, 1, true)) ok = false;
        if (!transfer(fd, &ack, 1, false) || ack != 'a') ok = false;
    }
    return ok;
}
