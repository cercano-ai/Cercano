#!/usr/bin/env python3
"""Default: offline compilation/tests only. Raw child output is never forwarded."""
import argparse
from contextlib import contextmanager
import json
import os
from pathlib import Path
import resource
import selectors
import shutil
import signal
import socket
import stat
import subprocess
import sys
import tempfile
import time
import uuid

HERE = Path(__file__).resolve().parent
CAP = 8 * 1024 * 1024

class Refused(Exception):
    pass

class Diagnostics:
    # Values are internal fixed enums/booleans, never derived from child output.
    def __init__(self):
        self.stage = 'offline'
        self.capture_attempted = False
        self.cleanup = 'not_started'

    def failure(self):
        return dict(trial_passed=False, stage=self.stage,
                    capture_attempted=self.capture_attempted, cleanup=self.cleanup)


class Budget:
    def __init__(self, seconds):
        self.deadline = time.monotonic() + seconds
        self.remaining = CAP
        self.buffers = {}

    def read_line(self, proc):
        data = self.buffers.setdefault(proc.pid, bytearray())
        with selectors.DefaultSelector() as sel:
            sel.register(proc.stdout, selectors.EVENT_READ)
            while True:
                newline = data.find(b'\n')
                if newline >= 0:
                    line = bytes(data[:newline])
                    del data[:newline + 1]
                    return line
                left = self.deadline - time.monotonic()
                if left <= 0 or self.remaining <= 0 or not sel.select(left):
                    raise Refused()
                chunk = os.read(proc.stdout.fileno(), min(65536, self.remaining))
                if not chunk:
                    raise Refused()
                self.remaining -= len(chunk)
                data.extend(chunk)


def group_exists(pgid):
    try:
        os.killpg(pgid, 0)
        return True
    except ProcessLookupError:
        return False
    except PermissionError:
        # Permission denial is not evidence that cleanup succeeded.
        return True


def stop(proc):
    # spawn() creates a fresh session: the recorded PID is our owned PGID,
    # never a window-reported PID or the external socket daemon.
    failed = False
    try:
        for sig in (signal.SIGTERM, signal.SIGKILL):
            try:
                os.killpg(proc.pid, sig)
            except (ProcessLookupError, PermissionError):
                # Darwin can deny a signal while a Go child is exiting, before
                # waitpid can reap it. Neither ESRCH nor EPERM proves cleanup:
                # still require reaping AND group disappearance below. A live
                # denied group gets the same bounded wait/escalation and fails.
                pass
            deadline = time.monotonic() + 0.3
            while True:
                # Both reaping and group disappearance can lag signal delivery.
                exited = proc.poll() is not None
                if not group_exists(proc.pid) and exited:
                    break
                if time.monotonic() >= deadline:
                    break
                time.sleep(0.01)
            if proc.poll() is not None and not group_exists(proc.pid):
                break
        if proc.poll() is None or group_exists(proc.pid):
            failed = True
    finally:
        for stream in (proc.stdin, proc.stdout):
            if stream:
                try:
                    stream.close()
                except Exception:
                    failed = True
    if failed:
        raise Refused()


@contextmanager
def process_scope(seconds=None, diagnostics=None):
    owned = []
    def expired(*_):
        raise Refused()
    previous = {sig: signal.signal(sig, expired)
                for sig in (signal.SIGTERM, signal.SIGALRM)}
    if seconds is not None:
        signal.setitimer(signal.ITIMER_REAL, seconds)
    body_failed = False
    try:
        yield owned
    except BaseException:
        body_failed = True
        raise
    finally:
        signal.setitimer(signal.ITIMER_REAL, 0)
        # Do not let a second termination signal interrupt bounded cleanup.
        signal.signal(signal.SIGTERM, signal.SIG_IGN)
        failed = False
        prior_cleanup = diagnostics.cleanup if diagnostics else 'not_started'
        if diagnostics and prior_cleanup != 'failed':
            diagnostics.cleanup = 'unknown'
        try:
            for proc in reversed(owned):
                try:
                    stop(proc)
                except Exception:
                    failed = True
        except BaseException:
            if diagnostics and not body_failed:
                diagnostics.stage = 'cleanup'
            raise
        finally:
            for sig, handler in previous.items():
                signal.signal(sig, handler)
        if diagnostics:
            diagnostics.cleanup = ('failed' if failed or prior_cleanup == 'failed'
                                   else 'confirmed')
        if failed and not body_failed:
            if diagnostics:
                diagnostics.stage = 'cleanup'
            raise Refused()


def spawn(argv, owned, env=None, cwd=None, quiet=False):
    p = subprocess.Popen(argv, stdin=subprocess.PIPE,
                         stdout=subprocess.DEVNULL if quiet else subprocess.PIPE,
                         stderr=subprocess.DEVNULL, env=env, cwd=cwd, bufsize=0,
                         start_new_session=True)
    owned.append(p)
    return p


def offline(build, diagnostics=None):
    env = dict(os.environ, GOPROXY='off', GOSUMDB='off', GOTOOLCHAIN='local', GOWORK='off')
    commands = [
        [sys.executable, '-B', '-m', 'unittest', 'test_trial', 'test_ownership', 'test_ownership_failures', 'test_pipes'],
        ['swiftc', str(HERE / 'window.swift'), '-o', str(build / 'window')],
        ['go', 'test', '-mod=readonly', '.'],
        ['go', 'build', '-mod=readonly', '-o', str(build / 'decode'), '.'],
    ]
    for cmd in commands:
        # Compile diagnostics are suppressed too. Only synthetic test programs execute; window helper is compiled only.
        with process_scope(diagnostics=diagnostics) as owned:
            p = spawn(cmd, owned, env=env, cwd=HERE, quiet=True)
            if p.wait(timeout=90) != 0:
                raise Refused()


def validate_socket(path):
    # Explicit operator-selected local endpoint only. Never discover a default.
    p = Path(path)
    if not p.is_absolute() or p.is_symlink():
        raise Refused()
    s = p.stat()
    if not stat.S_ISSOCK(s.st_mode) or s.st_uid != os.getuid():
        raise Refused()
    # Only establish reachability, send nothing. No service launch or status tool.
    with socket.socket(socket.AF_UNIX) as conn:
        conn.settimeout(1)
        conn.connect(str(p))
    return str(p)


def live(build, endpoint, diagnostics=None):
    diagnostics = diagnostics if diagnostics is not None else Diagnostics()
    budget = Budget(35)
    response = payload = None
    with process_scope(35, diagnostics) as owned:
        diagnostics.stage = 'socket'
        endpoint = validate_socket(endpoint)
        diagnostics.stage = 'help'
        driver = shutil.which('cua-driver')
        if not driver:
            raise Refused()
        # Revalidate documented no-auto-launch contract without starting MCP.
        for args, required in [(['--help'], [b'cua-driver 0.59.1']),
                               (['mcp', '--help'], [b'--embedded', b'--socket', b'instead of auto-launching'])]:
            p = spawn([driver] + args, owned)
            p.stdin.close()
            lines = bytearray()
            while p.poll() is None:
                # Help is bounded separately by the same global byte/time budget.
                with selectors.DefaultSelector() as sel:
                    sel.register(p.stdout, selectors.EVENT_READ)
                    if sel.select(0.05):
                        chunk = os.read(p.stdout.fileno(), min(65536, budget.remaining))
                        budget.remaining -= len(chunk)
                        lines.extend(chunk)
                        if budget.remaining <= 0:
                            raise Refused()
            # Drain the small remaining help output, bounded, after exit.
            chunk = p.stdout.read(min(65536, budget.remaining))
            budget.remaining -= len(chunk)
            lines.extend(chunk)
            if p.returncode or not all(word in lines for word in required):
                raise Refused()
        diagnostics.stage = 'window'
        window = spawn([str(build / 'window')], owned)
        pid, wid = map(int, budget.read_line(window).split())
        if pid != window.pid or wid <= 0 or window.poll() is not None:
            raise Refused()
        # Whitelist environment: no credentials or Cua launch/config overrides inherited.
        env = {k: os.environ[k] for k in ('HOME', 'PATH', 'TMPDIR') if k in os.environ}
        diagnostics.stage = 'initialize'
        mcp = spawn([driver, 'mcp', '--embedded', '--socket', endpoint], owned, env)
        seq = 0
        def rpc(method, params, notification=False):
            nonlocal seq
            seq += 1
            message = dict(jsonrpc='2.0', method=method, params=params)
            if not notification:
                message['id'] = seq
            if method == 'tools/call':
                # Set before the write: even a partial/failed write is an attempt.
                diagnostics.capture_attempted = True
            mcp.stdin.write(json.dumps(message).encode() + b'\n')
            if notification:
                return None
            while True:
                obj = json.loads(budget.read_line(mcp))
                if obj.get('id') == seq:
                    if 'error' in obj or 'result' not in obj:
                        raise Refused()
                    return obj['result']
                # Notifications tolerated; unsolicited requests are not serviced.
                if 'id' in obj:
                    raise Refused()
        rpc('initialize', dict(protocolVersion='2024-11-05', capabilities={},
                               clientInfo=dict(name='bounded-observation-trial', version='1')))
        rpc('notifications/initialized', {}, notification=True)
        # start_session is documented optional; ordinary call creates this unique label.
        session = 'trial-' + uuid.uuid4().hex
        if window.poll() is not None:
            raise Refused()
        diagnostics.stage = 'capture'
        response = rpc('tools/call', dict(name='get_window_state', arguments=dict(
            pid=pid, window_id=wid, session=session,
            include_screenshot=True, include_accessibility_tree=True,
            screenshot_format='png', tree_format='markdown', max_image_dimension=512,
            max_elements=64, max_depth=8, timeout_ms=2000,
            display_only=False, full_output=False, verbose=False)))
        # Exactly one capture call. No retries, tools/list, end_session or fallback.
        diagnostics.stage = 'decode'
        payload = json.dumps(response, separators=(',', ':')).encode()
        response = None
        if len(payload) > CAP:
            raise Refused()
        decoder = spawn([str(build / 'decode'), str(pid), str(wid)], owned)
        # signal deadline bounds writes too; decoder reads input concurrently.
        view = memoryview(payload)
        while view:
            n = decoder.stdin.write(view)
            if not n:
                raise Refused()
            view = view[n:]
        decoder.stdin.close()
        result = json.loads(budget.read_line(decoder))
        payload = None
        if result != {'decoded_synthetic_window': True}:
            raise Refused()
        return True


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--run-approved', action='store_true')
    parser.add_argument('--socket', help='explicit existing same-user private Unix socket')
    args = parser.parse_args()
    resource.setrlimit(resource.RLIMIT_CORE, (0, 0))
    diagnostics = Diagnostics()
    try:
        with tempfile.TemporaryDirectory(prefix='observation-build-') as tmp:
            offline(Path(tmp), diagnostics)
            if args.run_approved:
                diagnostics.stage = 'socket'
                if not args.socket:
                    raise Refused()
                live(Path(tmp), args.socket, diagnostics)
            diagnostics.stage = 'cleanup'
        print(json.dumps({'offline_passed': True, 'live_passed': bool(args.run_approved)}))
        return 0
    except BaseException:
        # No traceback or exception values: these could contain captured text.
        print(json.dumps(diagnostics.failure(), separators=(',', ':')))
        return 1

if __name__ == '__main__':
    raise SystemExit(main())
