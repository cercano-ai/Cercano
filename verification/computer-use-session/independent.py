#!/usr/bin/env python3
"""Default: compile + synthetic only. One explicit --approved-run PREPARED_DIR.
Never treats open's PID as ownership of the native app. No app PID signals.
"""
import hashlib
import json
import os
from pathlib import Path
import plistlib
import shutil
import stat
import subprocess
import sys
import tempfile
import time
import uuid

ROOT = Path(__file__).resolve().parent

def command(argv, timeout):
    print('command=' + json.dumps(argv), flush=True)
    p = subprocess.run(argv, capture_output=True, text=True, timeout=timeout)
    print(p.stdout, end='', flush=True)
    print(p.stderr, end='', flush=True)
    print('exit=' + str(p.returncode), flush=True)
    p.check_returncode()
    return p.stdout.strip()

def digest(p):
    return hashlib.sha256(p.read_bytes()).hexdigest()

def prepare():
    d = Path(tempfile.mkdtemp(prefix='cua-independent-', dir='/private/tmp'))
    os.chmod(d, 0o700)
    app = d / 'Observation.app'
    mac = app / 'Contents/MacOS'
    mac.mkdir(parents=True)
    source = d / 'independent.m'
    prefix = (ROOT / 'probe.c').read_text().split('int main(int argc, char **argv) {')[0]
    source.write_text(prefix + (ROOT / 'independent-protocol.h').read_text() +
                      (ROOT / 'independent-main.inc').read_text())
    bundle = 'local.cua.observation.' + uuid.uuid4().hex
    info = app / 'Contents/Info.plist'
    info.write_bytes(plistlib.dumps(dict(CFBundleIdentifier=bundle,
        CFBundleExecutable='independent', CFBundleName='DisposableObservation',
        CFBundlePackageType='APPL', CFBundleVersion='1', LSUIElement=True,
        NSPrincipalClass='NSApplication')))
    sdk = command(['/usr/bin/xcrun', '--show-sdk-path'], 10)
    clang = command(['/usr/bin/xcrun', '--find', 'clang'], 10)
    binary = mac / 'independent'
    command([clang, '-x', 'objective-c', '-std=c11', '-Wall', '-Wextra', '-Werror',
        '-isysroot', sdk, str(source), '-o', str(binary), '-framework', 'AppKit',
        '-framework', 'Security', '-framework', 'CoreGraphics', '-framework',
        'CoreFoundation', '-lbsm'], 30)
    command([str(binary), '--synthetic'], 5)
    files = [source, binary, info]
    (d / 'manifest.json').write_text(json.dumps({str(p.relative_to(d)): digest(p) for p in files}))
    print('prepared=' + str(d))
    print('compile_only=PASS; no AppKit/socket operations or app launch; inspect before approved run')

def classify(*, launched, children_waited, open_rc, server_rc, server_text, client_text):
    """Observation validity is independent of permission to remove owned artifacts."""
    observation_ok = (open_rc == 0 and server_rc == 0 and
                      'native_completion=PASS (observation only)' in server_text.splitlines() and
                      'native_completion=PASS (observation only)' in client_text.splitlines())
    native_exited = 'client.native_exit_observed=1' in server_text.splitlines()
    cleanup_ok = children_waited and (not launched or native_exited)
    return observation_ok, cleanup_ok

def run(d):
    if d.parent != Path('/private/tmp') or not d.name.startswith('cua-independent-'):
        raise RuntimeError('not a prepared private path')
    s = d.lstat()
    if not stat.S_ISDIR(s.st_mode) or s.st_uid != os.geteuid() or stat.S_IMODE(s.st_mode) != 0o700:
        raise RuntimeError('private directory ownership/mode mismatch')
    manifest = json.loads((d / 'manifest.json').read_text())
    if any(digest(d / name) != value for name, value in manifest.items()):
        raise RuntimeError('prepared build changed')
    # Atomic one-attempt latch: never retry a failed launch.
    latch = os.open(d / 'attempted', os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
    os.close(latch)
    print('predictions: same UID likely; IDs may match despite independent launch; GUI dictionary may be present or absent; NEVER authorization.', flush=True)
    app = d / 'Observation.app'
    binary = app / 'Contents/MacOS/independent'
    sock = d / 'peer.sock'
    logs = {name: d / (name + '.log') for name in ['server', 'client-out', 'client-err', 'open-out', 'open-err']}
    for p in logs.values():
        fd = os.open(p, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600)
        os.close(fd)
    server_cmd = [str(binary), 'server', str(sock)]
    open_cmd = ['/usr/bin/open', '-n', '-g', '-W', '-a', str(app), '--stdout',
                str(logs['client-out']), '--stderr', str(logs['client-err']), '--args', 'client', str(sock)]
    print('command=' + json.dumps(server_cmd), flush=True)
    server = None
    opener = None
    launched = False
    clean = False
    try:
        with logs['server'].open('w') as out:
            server = subprocess.Popen(server_cmd, stdout=out, stderr=subprocess.STDOUT)
        until = time.monotonic() + 4
        while 'server=READY' not in logs['server'].read_text():
            if server.poll() is not None or time.monotonic() > until:
                raise RuntimeError('server readiness failed; no app launch')
            time.sleep(.05)
        s = sock.lstat()
        if not stat.S_ISSOCK(s.st_mode) or stat.S_IMODE(s.st_mode) != 0o600 or s.st_uid != os.geteuid():
            raise RuntimeError('socket ownership/mode mismatch')
        print('socket.owner=' + str(s.st_uid) + ' mode=0600; temp.mode=0700', flush=True)
        print('command=' + json.dumps(open_cmd), flush=True)
        with logs['open-out'].open('w') as out, logs['open-err'].open('w') as err:
            opener = subprocess.Popen(open_cmd, stdout=out, stderr=err)
        launched = True
        open_rc = opener.wait(timeout=25)
        server_rc = server.wait(timeout=20)
        print(f'open.wait_exit={open_rc} server.wait_exit={server_rc}', flush=True)
        server_text = logs['server'].read_text()
        client_text = logs['client-out'].read_text()
        observation_ok, clean = classify(launched=launched, children_waited=True,
            open_rc=open_rc, server_rc=server_rc, server_text=server_text, client_text=client_text)
        print('observation=' + ('PASS' if observation_ok else 'FAILED'), flush=True)
        if not observation_ok or not clean:
            raise RuntimeError('observation failed or native exit evidence insufficient')
    finally:
        # Reap only direct children created here; never signal the app PID.
        # If open timed out, its death does NOT imply app death.
        for child in (server, opener):
            if child is not None:
                try:
                    child.wait(timeout=20 if child is server else 1)
                except subprocess.TimeoutExpired:
                    child.kill()
                    child.wait(timeout=5)
        # Reclassify even after timeouts/errors; launcher termination alone never
        # proves native app exit. Return codes do not gate lifecycle cleanup.
        _, clean = classify(launched=launched, children_waited=True,
            open_rc=opener.returncode if opener else None,
            server_rc=server.returncode if server else None,
            server_text=logs['server'].read_text(), client_text=logs['client-out'].read_text())
        for name, path in logs.items():
            print('--- ' + name + ' ---\n' + path.read_text(), flush=True)
        if clean:
            shutil.rmtree(d)
            evidence = 'native client NOTE_EXIT observed; open -W reaped' if launched else 'no app launched'
            print('cleanup=owned temporary directory removed; direct children waited; ' + evidence + '; no app PID signalled', flush=True)
        else:
            print('cleanup=INDETERMINATE' if launched else 'cleanup=no app launched', flush=True)
            print('retained_private_directory=' + str(d), flush=True)

def main():
    if sys.platform != 'darwin':
        sys.exit('BLOCKED: macOS required')
    if len(sys.argv) == 1:
        prepare()
    elif len(sys.argv) == 3 and sys.argv[1] == '--approved-run':
        run(Path(sys.argv[2]))
    else:
        sys.exit('usage: independent.py [--approved-run /private/tmp/cua-independent-...]')

if __name__ == '__main__':
    main()
