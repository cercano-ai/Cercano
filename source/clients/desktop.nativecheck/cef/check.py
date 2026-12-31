"""Run only against the isolated executable built by package.sh."""
import ctypes
import os
import socket
import ssl
import subprocess as sp
import sys
import tempfile
import threading
import time


def wait_for_renderer(proc):
    sandbox = ctypes.CDLL('/usr/lib/libsandbox.dylib').sandbox_check
    deadline = time.monotonic() + 12
    while time.monotonic() < deadline:
        if proc.poll() is not None:
            raise RuntimeError(f'app exited with status {proc.returncode} before renderer check')
        result = sp.run(['pgrep', '-P', str(proc.pid)], capture_output=True, text=True)
        if result.returncode not in (0, 1):
            raise RuntimeError('pgrep: ' + result.stderr)
        children = result.stdout.split()
        if children:
            args = sp.check_output(['ps', '-p', ','.join(children), '-o', 'command='], text=True)
            if '--type=renderer' in args:
                for pid in children:
                    if sandbox(int(pid), None, 0) != 1:
                        raise RuntimeError('Unsandboxed child ' + pid)
                return children
        time.sleep(0.25)
    raise RuntimeError('app running but no renderer detected within 12 seconds')


def check(port=None):
    env = os.environ.copy()
    env.pop('PROBE_TLS_PORT', None)
    if port:
        env['PROBE_TLS_PORT'] = str(port)
    with tempfile.TemporaryFile() as log, sp.Popen(
            [sys.argv[1]], stdout=log, stderr=sp.STDOUT, env=env) as proc:
        try:
            children = wait_for_renderer(proc)
        except Exception as error:
            if proc.poll() is None:
                proc.terminate()
                try:
                    proc.wait(timeout=3)
                except sp.TimeoutExpired:
                    proc.kill()
                    proc.wait()
            log.seek(0)
            print(log.read().decode(errors='replace'), flush=True)
            raise SystemExit(f'Browser startup failed: {error}') from None
        sockets = sp.run(['lsof', '-nP', '-a', '-p', ','.join([str(proc.pid)] + children),
                          '-iTCP', '-sTCP:LISTEN'], capture_output=True)
        if sockets.returncode != 1 or sockets.stderr or sockets.stdout:
            raise RuntimeError('Listener check failed: ' + repr(sockets))
        proc.wait(timeout=35)
        log.seek(0)
        output = log.read().decode(errors="replace")
        print(output)
        expected = 'Rejected untrusted certificate' if port else 'Fixture loaded'
        if expected not in output or proc.returncode != (1 if port else 0):
            raise RuntimeError('Unexpected browser result')
        for pid in children:
            if sp.run(['ps', '-p', pid], stdout=sp.DEVNULL).returncode == 0:
                raise RuntimeError('Helper still alive: ' + pid)
        print(f'{len(children)} sandboxed children; no TCP listeners; all exited')


check()
with tempfile.TemporaryDirectory() as tmp, socket.socket() as server:
    sp.run(['openssl', 'req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-days', '1',
            '-subj', '/CN=127.0.0.1', '-addext', 'subjectAltName=IP:127.0.0.1',
            '-keyout', 'key', '-out', 'cert'], cwd=tmp, check=True, stderr=sp.DEVNULL)
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.load_cert_chain(tmp + '/cert', tmp + '/key')
    server.bind(('127.0.0.1', 0))
    server.listen()

    def serve():
        with server.accept()[0] as conn:
            try:
                context.wrap_socket(conn, server_side=True).close()
            except ssl.SSLError:
                pass

    threading.Thread(target=serve, daemon=True).start()
    check(server.getsockname()[1])
