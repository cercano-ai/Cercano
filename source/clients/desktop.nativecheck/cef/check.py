"""Run only against the isolated executable built by package.sh."""
import ctypes
from pathlib import Path
import os
import queue
import socketserver
import ssl
import subprocess as sp
import sys
import tempfile
import threading
import time

RECOVERY_MARKERS = ('Recovery: ready', 'Recovery: terminated', 'Recovery: restored')
RECOVERY_TIMEOUTS = {'Recovery: ready': 20, 'Recovery: terminated': 15, 'Recovery: restored': 20}
RECOVERY_EXIT_TIMEOUT = 20
app = None


class RecoveryTimeout(RuntimeError):
    pass


def timeout_trace(proc):
    # Only inspect our own still-running probe. Do not retain paths or raw frames.
    if proc.poll() is not None:
        return
    try:
        report = sp.run(['/usr/bin/sample', str(proc.pid), '1', '20', '-file', '/dev/stdout'],
                        stdout=sp.PIPE, stderr=sp.DEVNULL, timeout=15, text=True, errors='replace')
    except (OSError, sp.TimeoutExpired):
        print('Main thread sample unavailable')
        return
    markers = ('libAvaloniaNative', 'Chromium Embedded Framework', 'libprobe',
               'CefDoMessageLoopWork', 'NSApplication', 'NSRunLoop', 'CFRunLoop',
               'dispatch_sync', 'semaphore_wait', 'mach_msg', 'pthread_mutex',
               'pthread_cond', 'libcoreclr', 'libsystem_kernel')
    seen = []
    main = False
    for line in report.stdout.splitlines():
        if 'Thread_' in line:
            if main:
                break
            main = 'com.apple.main-thread' in line
        elif main and not line.strip():
            break
        elif main:
            for marker in markers:
                if marker in line and marker not in seen:
                    seen.append(marker)
    print('Main thread markers:', ', '.join(seen) or 'none available', flush=True)


def recovered_renderers(roles, original):
    # A spare may survive or take over. Require actual loss of an original
    # renderer, not merely a new process or the exit of a utility helper.
    if not set(original).difference(roles):
        return []
    return [pid for pid, role in roles.items() if role == 'renderer']


def wait_for_renderer(proc, original=None, roles_out=None):
    """Sandbox-check all children after startup or renderer turnover."""
    last = None
    sandbox = ctypes.CDLL('/usr/lib/libsandbox.dylib', use_errno=True).sandbox_check
    deadline = time.monotonic() + 12
    while time.monotonic() < deadline:
        if proc.poll() is not None:
            raise RuntimeError(f'app exited with status {proc.returncode} before renderer check')
        result = sp.run(['pgrep', '-P', str(proc.pid)], capture_output=True, text=True)
        if result.returncode not in (0, 1):
            raise RuntimeError('pgrep: ' + result.stderr)
        children = result.stdout.split()
        if children:
            listing = sp.check_output(['ps', '-p', ','.join(children), '-o', 'pid=,command='], text=True)
            roles = {}
            for line in listing.splitlines():
                pid, command = line.split(None, 1)
                role = next((arg[7:] for arg in command.split() if arg.startswith('--type=')), '')
                roles[pid] = role if role in ('renderer', 'utility', 'gpu-process', 'zygote') else 'other'
            if original is not None and roles != last:
                print(f'Recovery sample: original renderers={sorted(original)}, current children={roles}', flush=True)
                last = roles
            ready = ('renderer' in roles.values() if original is None
                     else bool(recovered_renderers(roles, original)))
            if ready:
                for pid in children:
                    ctypes.set_errno(0)
                    result = sandbox(int(pid), None, 0)
                    error = ctypes.get_errno()
                    child = sp.run(['ps', '-p', pid, '-o', 'ppid=,comm='], capture_output=True, text=True)
                    parts = child.stdout.strip().split(None, 1)
                    if child.returncode or len(parts) != 2 or parts[0] != str(proc.pid) or pid not in roles:
                        raise RuntimeError(f'Cannot confirm live child {pid}; sandbox result={result}')
                    label = Path(parts[1]).name
                    print(f'Child {pid}: {label} ({roles[pid]}), sandbox={result}', flush=True)
                    if result == 0:
                        raise RuntimeError(f'Unsandboxed child {pid} ({roles[pid]})')
                    if result != 1:
                        raise RuntimeError(f'Sandbox query failed for {pid}: result={result}, errno={error}')
                if roles_out is not None:
                    roles_out.update(roles)
                return children
        time.sleep(0.25)
    if original is not None:
        raise RuntimeError('no verified renderer turnover within 12 seconds')
    raise RuntimeError('app running but no renderer detected within 12 seconds')


def check_listeners(proc, children):
    sockets = sp.run(['lsof', '-nP', '-a', '-p', ','.join([str(proc.pid)] + list(children)),
                      '-iTCP', '-sTCP:LISTEN'], capture_output=True)
    if sockets.returncode != 1 or sockets.stderr or sockets.stdout:
        raise RuntimeError('Listener check failed: ' + repr(sockets))


def probe_processes(children=()):
    listing = sp.check_output(['/bin/ps', '-U', 'cercanotest', '-o', 'pid=,comm='], text=True)
    prefix = str(app / 'Contents') + '/'
    found = []
    for line in listing.splitlines():
        pid, command = line.split(None, 1)
        if pid in children or command.startswith(prefix):
            found.append(f'{pid}: {Path(command).name}')
    return found


def wait_for_shutdown(children):
    deadline = time.monotonic() + 5
    while True:
        remaining = probe_processes(children)
        if not remaining:
            print('Test processes after shutdown: 0')
            return
        if time.monotonic() >= deadline:
            raise RuntimeError('Still running after 5 seconds: ' + ', '.join(remaining))
        time.sleep(0.2)


def verify_dialogs(output):
    lines = output.splitlines()
    for name in ('Avalonia', 'Chromium'):
        if lines.count(name + ' dialog canceled') != 1:
            raise RuntimeError(f'{name} dialog cancellation not confirmed')


def probe_env(port=None, manual=False, recovery=False):
    env = {k: os.environ[k] for k in ('HOME', 'TMPDIR', 'USER', 'LANG') if k in os.environ}
    env['PATH'] = '/usr/bin:/bin:/usr/sbin:/sbin'
    if manual:
        env['PROBE_INPUT'] = '1'
    if port:
        env['PROBE_TLS_PORT'] = str(port)
    if recovery:
        env['PROBE_RECOVERY'] = '1'
    else:
        env.pop('PROBE_RECOVERY', None)
    return env


def verify_common_output(output):
    if output.splitlines().count('Pane child attached') != 1:
        raise RuntimeError('Expected one Chromium child inside the preview area')
    if 'Dedicated in-memory browser context' not in output:
        raise RuntimeError('Browser context check failed')
    if any(word in output.lower() for word in ('keychain', 'encryption unavailable', 'os_crypt')):
        raise RuntimeError('Storage diagnostic detected; stop and review before another launch')


def verify_recovery_output(output, returncode):
    verify_common_output(output)
    lines = output.splitlines()
    markers = [line for line in lines if line.startswith('Recovery:')]
    if markers != list(RECOVERY_MARKERS):
        raise RuntimeError(f'Unexpected recovery markers: {markers!r}')
    terminated = [line for line in lines if line.startswith('Renderer terminated: ')]
    if len(terminated) != 1 or output.count('Renderer terminated:') != 1:
        raise RuntimeError(f'Expected exactly one renderer termination, found {output.count("Renderer terminated:")}')
    if 'Fixture loaded' not in output or returncode != 0:
        raise RuntimeError(f"Missing 'Fixture loaded' or unexpected exit {returncode}")


class RecoveryMonitor:
    """Waits for exact recovery markers on stderr, in order, with bounded waits."""

    def __init__(self, lines, clock=time.monotonic):
        self.lines = lines  # queue.Queue of stripped lines; None marks end of stream
        self.clock = clock
        self.seen = []

    def wait(self, marker, timeout):
        index = len(self.seen)
        expected = RECOVERY_MARKERS[index] if index < len(RECOVERY_MARKERS) else None
        if marker != expected:
            raise RuntimeError(f'Out-of-order wait for {marker!r}; expected {expected!r}')
        deadline = self.clock() + timeout
        while True:
            remaining = deadline - self.clock()
            if remaining <= 0:
                raise RecoveryTimeout(f'Timed out after {timeout}s waiting for {marker!r}')
            try:
                line = self.lines.get(timeout=remaining)
            except queue.Empty:
                continue
            if line is None:
                raise RuntimeError(f'stderr closed before {marker!r}')
            if line.startswith('Recovery:'):
                if line != marker:
                    raise RuntimeError(f'Unexpected recovery marker {line!r}; expected {marker!r}')
                self.seen.append(line)
                return


def run_recovery_sequence(send, monitor, after_ready, after_restored, timeouts=RECOVERY_TIMEOUTS):
    """Drive interrupt/retry/finish; returns the replacement children."""
    monitor.wait('Recovery: ready', timeouts['Recovery: ready'])
    # A spare renderer can appear before the fixture's renderer starts.
    original = after_ready()
    send('interrupt')
    monitor.wait('Recovery: terminated', timeouts['Recovery: terminated'])
    send('retry')
    monitor.wait('Recovery: restored', timeouts['Recovery: restored'])
    replacement, renderers = after_restored(original)
    if not renderers or not set(renderers).issubset(replacement) or not set(original).difference(replacement):
        raise RuntimeError(f'Invalid renderer turnover: original={sorted(original)}, current={sorted(renderers)}')
    send('finish')
    return original, replacement


def pump(stream, sink, lines):
    try:
        for raw in stream:
            line = raw.rstrip('\r\n')
            sink.append(line)
            lines.put(line)
    finally:
        lines.put(None)


def stop(proc):
    if proc.poll() is None:
        proc.terminate()
        try:
            proc.wait(timeout=3)
        except sp.TimeoutExpired:
            proc.kill()
            proc.wait()


def check_recovery():
    count = len(probe_processes())
    print('Test processes before launch:', count, flush=True)
    if count:
        raise RuntimeError('Another probe is still running')
    env = probe_env(recovery=True)
    stderr_lines = []
    lines = queue.Queue()
    seen_children = set()
    with tempfile.TemporaryFile() as log, sp.Popen(
            [sys.argv[1]], stdin=sp.PIPE, stdout=log, stderr=sp.PIPE, env=env,
            encoding='utf-8', errors='replace') as proc:
        reader = threading.Thread(target=pump, args=(proc.stderr, stderr_lines, lines), daemon=True)
        reader.start()

        def send(command):
            proc.stdin.write(command + '\n')
            proc.stdin.flush()

        def after_ready():
            roles = {}
            children = wait_for_renderer(proc, roles_out=roles)
            check_listeners(proc, children)
            seen_children.update(children)
            return {pid for pid, role in roles.items() if role == 'renderer'}

        def after_restored(original):
            roles = {}
            children = wait_for_renderer(proc, original=original, roles_out=roles)
            check_listeners(proc, children)
            seen_children.update(children)
            return set(children), set(recovered_renderers(roles, original))

        try:
            original, replacement = run_recovery_sequence(send, RecoveryMonitor(lines), after_ready, after_restored)
            proc.wait(timeout=RECOVERY_EXIT_TIMEOUT)
            reader.join(timeout=5)
            if reader.is_alive():
                raise RuntimeError('stderr did not close within 5 seconds of exit')
        except (Exception, KeyboardInterrupt) as error:
            if isinstance(error, RecoveryTimeout) or (
                    isinstance(error, sp.TimeoutExpired) and error.cmd == proc.args):
                timeout_trace(proc)
            stop(proc)
            reader.join(timeout=5)
            log.seek(0)
            print(log.read().decode(errors='replace'), flush=True)
            print('\n'.join(stderr_lines), flush=True)
            raise SystemExit(f'Renderer recovery failed: {error}') from None
        log.seek(0)
        output = log.read().decode(errors='replace') + '\n' + '\n'.join(stderr_lines)
        print(output)
        verify_recovery_output(output, proc.returncode)
        wait_for_shutdown(sorted(seen_children))
        print(f'Recovered: {len(original)} initial renderers and {len(replacement)} sandboxed children after retry; '
              'no TCP listeners; all exited')


def check(port=None, manual=False):
    count = len(probe_processes())
    print('Test processes before launch:', count, flush=True)
    if count:
        raise RuntimeError('Another probe is still running')
    env = probe_env(port=port, manual=manual)
    with tempfile.TemporaryFile() as log, sp.Popen(
            [sys.argv[1]], stdout=log, stderr=sp.STDOUT, env=env) as proc:
        try:
            children = wait_for_renderer(proc)
            check_listeners(proc, children)
            proc.wait(timeout=110 if manual else 35)
        except (Exception, KeyboardInterrupt) as error:
            if isinstance(error, sp.TimeoutExpired) and error.cmd == proc.args:
                timeout_trace(proc)
            stop(proc)
            log.seek(0)
            print(log.read().decode(errors='replace'), flush=True)
            raise SystemExit(f'Browser startup failed: {error}') from None
        log.seek(0)
        output = log.read().decode(errors="replace")
        print(output)
        verify_common_output(output)
        if 'Renderer terminated:' in output or 'Recovery:' in output:
            raise RuntimeError('Browser context or renderer check failed')
        expected = 'Rejected untrusted certificate' if port else 'Fixture loaded'
        if expected not in output or proc.returncode != (1 if port else 0):
            raise RuntimeError(f'Missing {expected!r} or unexpected exit {proc.returncode}')
        if manual:
            verify_dialogs(output)
        wait_for_shutdown(children)
        print(f'{len(children)} sandboxed children; no TCP listeners; all exited')


def main():
    global app
    mode = sys.argv[2:]
    if mode not in ([], ['--input'], ['--recovery']):
        raise SystemExit('Usage: check.py EXECUTABLE [--input | --recovery]')
    app = Path(sys.argv[1]).resolve().parents[2]
    sp.run(['/usr/bin/codesign', '--verify', '--deep', '--strict', str(app)], check=True)
    sp.run([sys.executable, '-I', str(Path(__file__).with_name('class_check.py')), str(app)], check=True)
    if sp.check_output(['/usr/bin/id', '-un'], text=True).strip() != 'cercanotest':
        raise SystemExit('Use only the dedicated test account')
    if mode == ['--recovery']:
        check_recovery()
        print('Recovery checks passed. Record visual observations separately.')
        return
    check()
    with tempfile.TemporaryDirectory() as tmp:
        sp.run(['openssl', 'req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-days', '1',
                '-subj', '/CN=127.0.0.1', '-addext', 'subjectAltName=IP:127.0.0.1',
                '-keyout', 'key', '-out', 'cert'], cwd=tmp, check=True, stderr=sp.DEVNULL)
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        context.load_cert_chain(tmp + '/cert', tmp + '/key')
        accepted = threading.Event()

        class CertificateFixture(socketserver.BaseRequestHandler):
            def handle(self):
                self.request.settimeout(5)
                try:
                    with context.wrap_socket(self.request, server_side=True):
                        accepted.set()
                except OSError as error:
                    print('Local handshake:', error, flush=True)

        with socketserver.ThreadingTCPServer(('127.0.0.1', 0), CertificateFixture) as server:
            threading.Thread(target=server.serve_forever, daemon=True).start()
            try:
                check(server.server_address[1])
            finally:
                server.shutdown()
        if accepted.is_set():
            raise RuntimeError('Unexpected successful handshake with untrusted certificate')

    if mode == ['--input']:
        print('Change the filter in each Save dialog and click Cancel. Do not save. Then test typing, focus, scrolling and resize. Close within 90 seconds.', flush=True)
        check(manual=True)
    print('Automated checks passed. Record visual observations separately.')


if __name__ == '__main__':
    main()
