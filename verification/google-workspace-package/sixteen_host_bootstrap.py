"""External TRUSTED TEST fixture, not product bootstrap authority.
No network exceptions; audits before bundled execution; system controls first.
"""
import hashlib
import json
import os
from pathlib import Path
import socket
import subprocess
import sys
sys.path.insert(0, str(Path(__file__).resolve().parent))
import bundle
import private_socket_controls
import real_bundle

try:
    root, anchor, journal, mode, authority_root = sys.argv[1:]
    from audit import audit
    from network_probe import NET
    assert mode in ("shell", "direct")
    # Parent production handoff uses cwd=<trusted root>/p-*/s. Independent argv root.
    expected = Path.cwd()/"s"
    assert Path.cwd().parent == Path(authority_root) and Path.cwd().name.startswith("p-")
    initial_audit = audit(expected)
    root = Path(root)
    journal = Path(journal)
    bundle.verify(root, anchor)
    s = socket.socket(fileno=3)
    path = s.getsockname()
    s.detach()
    sb = private_socket_controls.profile(root, path)
    # Shell is needed only for the unmodified static launch file, never PATH lookup.
    if mode == 'shell':
        sb += '(allow process-exec (literal "/bin/sh") (literal "/bin/bash") (literal '+json.dumps(str(root/'launch'))+'))\n(allow file-read-data (literal "/bin/sh") (literal "/bin/bash"))\n'
    else:
        sb += '(allow file-read-data (literal '+json.dumps(str(Path(__file__).with_name('sixteen_host_payload.py')))+') (literal '+json.dumps(str(Path(__file__).with_name('sixteen_cases.json')))+'))\n'
    env = {'HOME':str(Path(path).parent), 'TMPDIR':str(Path(path).parent), 'PATH':'/NONEXISTENT', 'LC_ALL':'C'}
    def identity(path):
        path = Path(path)
        return dict(path=str(path), resolved=str(path.resolve()), sha256=hashlib.sha256(path.read_bytes()).hexdigest())
    records = [dict(label="HOST descriptor gate before target", audit=initial_audit,
        wrapper=identity(__file__), audit_module=identity(Path(__file__).with_name('audit.py')),
        host_interpreter=identity(sys.executable), flags=dict(isolated=sys.flags.isolated, optimize=sys.flags.optimize),
        initial_environment=dict(os.environ), bundle_anchor=anchor)]
    def invoke(label, command, fds=()):
        p = subprocess.run(['/usr/bin/sandbox-exec','-p',sb]+command, env=env,
            cwd=root/'dependencies', pass_fds=fds, capture_output=True, text=True, timeout=60)
        records.append(dict(label=label, command=command, exit=p.returncode, stdout=p.stdout, stderr=p.stderr))
        journal.write_text(json.dumps(dict(profile=sb, socket=path, mode=mode, records=records),indent=2)+'\n')
        return p
    # Existing four NONSECRET read sentinels and write sentinels created outside sandbox.
    fixtures = journal.parent/'NONSECRET'
    denied = [fixtures/'.aws/credentials',fixtures/'.config/gcloud/application_default_credentials.json',fixtures/'.ssh/id_ed25519',fixtures/'token.json']
    for p in denied:
        p.parent.mkdir(parents=True,exist_ok=True)
        p.write_text('NONSECRET DENIAL SENTINEL\n')
    existing, new = journal.parent/'WRITE_EXISTING', journal.parent/'WRITE_NEW'
    existing.write_text('unchanged\n')
    assert invoke('system true', ['/usr/bin/true']).returncode == 0
    assert invoke('system credential/write/TCP/UDP controls', ['/usr/bin/perl','-e',real_bundle.CONTROL,str(new),str(existing)]+list(map(str,denied))).returncode == 0
    assert existing.read_text() == 'unchanged\n' and not new.exists()
    assert all(p.read_text() == 'NONSECRET DENIAL SENTINEL\n' for p in denied)
    # Exact eventual mode profile, including its narrowly scoped exec/read prerequisites.
    endpoints = [Path(authority_root)/'nc-s', Path(authority_root)/'nc-d']
    listeners = []
    try:
        for endpoint, kind in zip(endpoints, (socket.SOCK_STREAM, socket.SOCK_DGRAM)):
            listener = socket.socket(socket.AF_UNIX, kind)
            listener.bind(str(endpoint))
            if kind == socket.SOCK_STREAM: listener.listen()
            listeners.append(listener)
        assert invoke('system full endpoint denial and asyncio socketpair',
                      ['/usr/bin/perl', '-e', NET, *map(str,endpoints)]).returncode == 0
    finally:
        for listener in listeners: listener.close()
        for endpoint in endpoints: endpoint.unlink(missing_ok=True)

    probe = r'''use strict; use warnings; use Errno qw(EAGAIN EWOULDBLOCK); open(my $s, '+<&=', 3) or die "fd: $!"; accept(my $peer, $s); die "accept denied: $!" unless $! == EAGAIN || $! == EWOULDBLOCK; print "PASS exact inherited listener accept EAGAIN\n";'''
    was_blocking = os.get_blocking(3)
    os.set_blocking(3, False)
    try:
        assert invoke('system exact inherited Unix accept', ['/usr/bin/perl','-e',probe], (3,)).returncode == 0
    finally:
        os.set_blocking(3, was_blocking)
    if mode == 'shell':
        assert invoke('system shell prerequisite', ['/bin/sh','-c', ':']).returncode == 0
        cmd = [str(root/'launch')]
    else:
        cmd = [str(root/'runtime/bin/python3.13'),'-I','-S','-B',str(Path(__file__).with_name('sixteen_host_payload.py')),str(root)]
    bundle.verify(root,anchor)
    records.append(dict(label='exec real private launcher', command=cmd))
    journal.write_text(json.dumps(dict(profile=sb, socket=path, mode=mode, records=records),indent=2)+'\n')
    # Recheck after all system controls, immediately before exec.
    records.append(dict(label='HOST final descriptor gate',audit=audit(expected)))
    journal.write_text(json.dumps(dict(profile=sb, socket=path, mode=mode, environment=env, records=records),indent=2)+'\n')
    # Preserve process identity/reaping: no intermediate supervising parent to kill.
    os.chdir(root/'dependencies')
    os.execve('/usr/bin/sandbox-exec', ['/usr/bin/sandbox-exec','-p',sb]+cmd, env)
except BaseException:
    import traceback
    Path(sys.argv[3]+'.error').write_text(traceback.format_exc())
    raise
