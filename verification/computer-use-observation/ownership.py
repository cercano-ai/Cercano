"""Synthetic-only Darwin ownership scaffold, not wired to any live trial.

The parent is the sole reaper. NOTE_EXIT observation does not release a PID.
The inherited witness covers cooperating fixtures, not arbitrary descendants.
"""
import os
import select
import signal
import time


class CleanupFailed(Exception):
    def __init__(self):
        super().__init__('owned_cleanup_failed')


class Owned:
    def __init__(self, action):
        self.pid = None
        self.reaped = False
        self.result = None
        self.status = None
        self.exited = False
        self.failed = False
        self.kq = None
        self.witness = None
        fds = []
        released = False

        def drop(fd):
            # Never retry close on a potentially recycled descriptor.
            fds.remove(fd)
            os.close(fd)

        try:
            self.kq = select.kqueue()
            gate_r, gate_w = os.pipe()
            fds.extend((gate_r, gate_w))
            self.witness, witness_w = os.pipe()
            fds.extend((self.witness, witness_w))
            pid = os.fork()
            if pid == 0:
                try:
                    self.kq.close()
                    os.close(gate_w)
                    os.close(self.witness)
                    os.setsid()
                    os.write(witness_w, b'R')
                    if os.read(gate_r, 1) != b'1':
                        os._exit(127)
                    os.close(gate_r)
                    action(witness_w)  # trusted synthetic code only
                    os._exit(0)
                except BaseException:
                    os._exit(1)
            self.pid = pid
            drop(gate_r)
            drop(witness_w)
            if not select.select([self.witness], [], [], 1)[0] or os.read(self.witness, 1) != b'R':
                raise CleanupFailed()
            self.kq.control([select.kevent(pid, filter=select.KQ_FILTER_PROC,
                flags=select.KQ_EV_ADD | select.KQ_EV_ONESHOT,
                fflags=select.KQ_NOTE_EXIT)], 0, 0)
            released = True
            os.write(gate_w, b'1')
            drop(gate_w)
        except BaseException:
            # No reaping before the final signals. Before release, only the
            # gated direct child exists; afterwards its owned group may exist.
            try:
                if self.pid is not None:
                    if released:
                        try:
                            os.killpg(self.pid, signal.SIGKILL)
                        except OSError:
                            pass
                    try:
                        os.kill(self.pid, signal.SIGKILL)
                    except OSError:
                        pass
                    self._reap(time.monotonic() + 0.6)
            finally:
                for fd in fds:
                    try:
                        os.close(fd)
                    except OSError:
                        pass
                if self.kq is not None:
                    try:
                        self.kq.close()
                    except OSError:
                        pass
                self.result = False
            raise CleanupFailed() from None

    def _reap(self, deadline):
        """Bounded sole reaping path; callers must never signal afterwards."""
        while not self.reaped:
            try:
                pid, status = os.waitpid(self.pid, os.WNOHANG)
            except OSError:
                self.failed = True
                return
            if pid == self.pid:
                self.status = status
                self.reaped = True
                return
            if time.monotonic() >= deadline:
                return
            time.sleep(0.005)

    def observe(self, timeout):
        if self.result is False or self.failed:
            raise CleanupFailed()
        try:
            if not self.exited:
                self.exited = bool(self.kq.control(None, 1, timeout))
        except OSError:
            self.failed = True
            raise CleanupFailed() from None
        return self.exited

    def close(self, timeout=0.6):
        if self.result is not None:
            if not self.result:
                raise CleanupFailed()
            return
        deadline = time.monotonic() + timeout
        eof = False
        # Set terminal state before any fallible operation. Always release both
        # resources; operational errors must not skip the independent owner.
        self.result = False
        try:
            if not self.reaped:
                try:
                    os.killpg(self.pid, signal.SIGKILL)
                except (ProcessLookupError, PermissionError):
                    # Darwin can return EPERM for an already-exited group.
                    # These alone confirm nothing: require exit, EOF and reap.
                    pass
                except OSError:
                    self.failed = True
            while time.monotonic() < deadline:
                try:
                    # Use the primitive here: an earlier observe failure stays
                    # sticky, but must not prevent best-effort cleanup.
                    if not self.exited:
                        self.exited = bool(self.kq.control(None, 1, 0))
                    if not eof and select.select([self.witness], [], [], 0)[0]:
                        eof = os.read(self.witness, 1) == b''
                except OSError:
                    self.failed = True
                    break
                if self.exited and eof:
                    break
                time.sleep(0.005)
            # Even observation failure must not skip a safe reap attempt.
            self._reap(deadline)
        finally:
            try:
                os.close(self.witness)
            except OSError:
                self.failed = True
            try:
                self.kq.close()
            except OSError:
                self.failed = True
        self.result = not self.failed and self.exited and self.reaped and eof
        if not self.result:
            raise CleanupFailed() from None


def finish(worker, transport, validated):
    """Validation alone never passes; attempt both independent owners."""
    clean = True
    try:
        try:
            worker.close()
        except (CleanupFailed, OSError):
            clean = False
    finally:
        # Even an unexpected interruption of the first owner must not skip the
        # second independent cleanup attempt.
        try:
            transport.close()
        except (CleanupFailed, OSError):
            clean = False
    return bool(validated and clean and worker.status == 0)
