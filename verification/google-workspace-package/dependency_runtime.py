"""Host-only runner; system denial controls MUST pass before extracted code runs.
Only exact inventory-verified dependencies; no app/shared runtime/credentials/network/writes.
Evidence and fresh runtime copies stay in an owned scratch directory.
"""
import hashlib
import json
import os
import pathlib
import shutil
import stat
import subprocess
import tempfile

SOURCE = pathlib.Path('scratch/google-package-real-input-export-20261129').resolve()
PAYLOAD = pathlib.Path(__file__).with_name('dependency_smoke.py')



def profile(base):
    # literal / is an OS startup directory-read prerequisite, NOT subpath /.
    # Only the newly owned dependency read root is added; never home/repo/private/dev.
    paths = [('subpath', str(base / 'runtime')), ('subpath', str(base / 'dependencies')), ('subpath', '/System/Library'),
             ('subpath', '/usr/lib'), ('literal', '/usr/bin/true'),
             ('literal', '/usr/bin/perl'), ('literal', '/'),
             ('literal', '/dev/null'), ('literal', '/dev/urandom'),
             ('literal', '/dev/random')]
    filters = ' '.join('(%s %s)' % (kind, json.dumps(path)) for kind, path in paths)
    executables = ' '.join('(literal %s)' % json.dumps(p) for p in
                           ['/usr/bin/true', '/usr/bin/perl', str(base/'runtime/bin/python3')])
    return ('(version 1)\n(allow default)\n(deny network*)\n(deny file-write*)\n'
            '(deny file-read-data)\n(allow file-read-data '+filters+')\n'
            '(deny process-exec)\n(allow process-exec '+executables+')\n')


def verify(base, inventory, tree="runtime"):
    actual = set()
    for p in (base/tree).rglob('*'):
        assert not p.is_symlink(), p
        if p.is_file():
            n = p.relative_to(base/tree).as_posix()
            actual.add(n)
            rec = inventory[n]
            assert hashlib.sha256(p.read_bytes()).hexdigest() == rec['sha256'], n
            assert p.stat().st_size == rec['size'], n
            assert stat.S_IMODE(p.stat().st_mode) == rec['mode'], (n, rec)
    assert actual == set(inventory)


def main():
    if not __debug__:
        raise RuntimeError('non-optimized host required')
    work = pathlib.Path(tempfile.mkdtemp(prefix='google-package-dependency-runtime-', dir='scratch')).resolve()
    base = work/'original'
    base.mkdir()
    (base/'empty-home').mkdir()
    fixtures = work/'credential-like-fixtures'
    fixtures.mkdir()
    denied = [fixtures/'.aws/credentials', fixtures/'.config/gcloud/application_default_credentials.json',
              fixtures/'.ssh/id_ed25519', fixtures/'token.json']
    for p in denied:
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_text('NONSECRET DENIAL SENTINEL\n')
    result = {'source': str(SOURCE), 'work': str(work), 'controls': [], 'runs': []}
    report = work/'evidence.json'

    def save():
        report.write_text(json.dumps(result, indent=2)+'\n')

    def invoke(label, base, command, group):
        sb = profile(base)
        env = {'HOME': str(base/'empty-home'), 'TMPDIR': str(base/'empty-home'),
               'PATH': '/usr/bin:/bin', 'LC_ALL': 'C'}
        cmd = ['/usr/bin/sandbox-exec', '-p', sb] + command
        # Use an already authorized read root as cwd once inventory-verified.
        # HOME/TMPDIR remain unreadable; this adds no read permission.
        cwd = base/'dependencies' if (base/'dependencies').exists() else base/'empty-home'
        p = subprocess.run(cmd, cwd=cwd, env=env, text=True,
                           capture_output=True, timeout=30)
        record = {'label': label, 'command': cmd, 'environment': env,
                  'cwd': str(cwd), 'exit': p.returncode,
                  'stdout': p.stdout, 'stderr': p.stderr}
        result[group].append(record)
        save()
        assert p.returncode == 0, record
        return record

    def controls(base):
        (base/'sandbox.sb').write_text(profile(base))
        invoke('system true', base, ['/usr/bin/true'], 'controls')
        # Only synthetic NONSECRET files are attempted; EPERM is required, not ENOENT.
        # network* denies connect/send, not socket creation on this OS. Loopback
        # destinations only; successful connection/send is a fatal control failure.
        perl = r'''use strict; use warnings; use Errno qw(EPERM); use Fcntl qw(O_WRONLY O_CREAT); use Socket qw(AF_INET AF_INET6 SOCK_STREAM SOCK_DGRAM inet_pton sockaddr_in sockaddr_in6);
my @writes = splice(@ARGV, 0, 2);
for my $p (@ARGV) { if (open(my $f, '<', $p)) { die "READ ALLOWED $p"; } die "not EPERM read $p: $!" unless $! == EPERM; print "DENIED read $p\n"; }
for my $p (@writes) { if (sysopen(my $f, $p, O_WRONLY|O_CREAT, 0600)) { die "WRITE ALLOWED $p"; } die "not EPERM write $p: $!" unless $! == EPERM; print "DENIED write $p\n"; }
for my $af (AF_INET, AF_INET6) { my $addr = $af == AF_INET ? sockaddr_in(9, inet_pton(AF_INET, '127.0.0.1')) : sockaddr_in6(9, inet_pton(AF_INET6, '::1')); socket(my $s, $af, SOCK_STREAM, 0) or die "socket: $!"; if (connect($s, $addr)) { die "CONNECT ALLOWED"; } die "not EPERM connect: $!" unless $! == EPERM; print "DENIED TCP connect $af\n"; socket(my $u, $af, SOCK_DGRAM, 0) or die "udp socket: $!"; if (defined(send($u, 'NONSECRET', 0, $addr))) { die "SEND ALLOWED"; } die "not EPERM send: $!" unless $! == EPERM; print "DENIED UDP send $af\n"; }
open(my $f, '<', '/usr/bin/true') or die "positive read: $!"; read($f, my $b, 4) == 4 or die "positive read length"; print "PASS system positive read and all denial controls\n";
'''
        (base/'empty-home/WRITE_EXISTING').write_text('unchanged\n')
        invoke('system perl denial controls', base, ['/usr/bin/perl', '-e', perl, str(base/'empty-home/WRITE_NEW'), str(base/'empty-home/WRITE_EXISTING')] + list(map(str, denied)), 'controls')
        assert (base/'empty-home/WRITE_EXISTING').read_text() == 'unchanged\n'
        assert not (base/'empty-home/WRITE_NEW').exists()
        for p in denied:
            assert p.read_text() == 'NONSECRET DENIAL SENTINEL\n'

    # Controls precede even copying/starting the accepted target.
    controls(base)
    assert not __debug__ is False, 'non-optimized host required'
    inspection = json.loads((SOURCE/'inspection.json').read_text())
    accepted = json.loads(pathlib.Path('scratch/google-package-real-input-static-20261129-reviewed/inspection.json').read_text())
    assert inspection == accepted
    assert inspection['manifest_sha256'] == 'f2d2c41ecb32c57bbd4da0598e0e51df10a77fddddea0639902519db61cc3b3f'
    assert len(inspection['wheels']) == 89
    inventory = inspection['runtime_export']
    dependencies = inspection['dependency_export']
    assert len(dependencies) == 6475
    expected = {w['name']: {'version': w['version'], 'extras': w['selected_extras'],
                'requires': [r['requirement'] for r in w['active']] + w['inactive']} for w in inspection['wheels']}
    # Every wheel's recorded export must agree with the complete merged inventory.
    combined = {}
    for wheel in inspection['wheels']:
        for name, rec in wheel['files'].items():
            assert name not in combined or combined[name] == rec
            combined[name] = rec
    assert combined == dependencies
    verify(SOURCE, dependencies, 'dependencies')
    shutil.copytree(SOURCE/'dependencies', base/'dependencies')
    verify(base, dependencies, 'dependencies')
    code = PAYLOAD.read_text()
    result['payload_sha256'] = hashlib.sha256(code.encode()).hexdigest()
    result['dependency_files'] = len(dependencies)
    result['wheel_count'] = len(expected)
    verify(SOURCE, inventory)
    shutil.copytree(SOURCE/'runtime', base/'runtime')
    verify(base, inventory)
    result['runtime_files'] = len(inventory)
    result['interpreter_sha256'] = hashlib.sha256((base/'runtime/bin/python3').read_bytes()).hexdigest()
    controls(base)  # Recheck from the exact dependency cwd used by the target.
    invoke('dependency cold imports and finite native smoke', base, [str(base/'runtime/bin/python3'), '-I', '-S', '-B', '-c', code, str(base/'dependencies'), json.dumps(expected)], 'runs')
    verify(base, inventory)
    verify(base, dependencies, 'dependencies')
    verify(SOURCE, dependencies, 'dependencies')
    relocated = work/'relocated'
    base.rename(relocated)
    # Rename invalidates the old runtime allowlist. Rebuild, re-control, then run.
    controls(relocated)
    invoke('relocated dependency cold imports and finite native smoke', relocated,
           [str(relocated/'runtime/bin/python3'), '-I', '-S', '-B', '-c', code, str(relocated/'dependencies'), json.dumps(expected)], 'runs')
    assert not base.exists()
    verify(relocated, dependencies, 'dependencies')
    verify(SOURCE, dependencies, 'dependencies')
    verify(relocated, inventory)
    verify(SOURCE, inventory)
    result['status'] = ('PASS_DEPENDENCIES_RELOCATION_UNCHANGED' if all(json.loads(r['stdout'])['status'] == 'PASS' for r in result['runs']) else 'DEPENDENCY_ERRORS_PROTECTIONS_AND_INVENTORIES_PASSED')
    result['integrity'] = 'PASS: all 89 wheel exports merged; source/copy file sets, sizes, SHA256 and modes; pre/post execution and actual relocation'
    save()
    print(str(report))
    print(result['status'])
    if result['status'] != 'PASS_DEPENDENCIES_RELOCATION_UNCHANGED':
        raise SystemExit(1)


if __name__ == '__main__':
    main()
