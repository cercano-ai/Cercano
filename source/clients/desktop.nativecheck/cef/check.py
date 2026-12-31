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


def check(port=None):
    env = os.environ.copy()
    env.pop('PROBE_TLS_PORT', None)
    if port:
        env['PROBE_TLS_PORT'] = str(port)
    with sp.Popen([sys.argv[1]], stdout=sp.PIPE, stderr=sp.STDOUT, text=True, env=env) as proc:
        time.sleep(4)
        children = sp.check_output(['pgrep', '-P', str(proc.pid)], text=True).split()
        sandbox = ctypes.CDLL('/usr/lib/libsandbox.dylib').sandbox_check
        renderer = False
        for pid in children:
            args = sp.check_output(['ps', '-p', pid, '-o', 'command='], text=True)
            renderer |= '--type=renderer' in args
            if sandbox(int(pid), None, 0) != 1:
                raise RuntimeError('Unsandboxed child ' + pid)
        if not renderer:
            raise RuntimeError('No renderer')
        sockets = sp.run(['lsof', '-nP', '-a', '-p', ','.join([str(proc.pid)] + children),
                          '-iTCP', '-sTCP:LISTEN'], capture_output=True)
        if sockets.returncode != 1 or sockets.stderr or sockets.stdout:
            raise RuntimeError('Listener check failed: ' + repr(sockets))
        output, _ = proc.communicate(timeout=35)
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
