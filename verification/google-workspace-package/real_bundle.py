"""Exact snapshot assembly and bounded local discovery; no install or activation.
Run from repository root with a trusted host Python, -I -B (not -O).
"""
import ast
import hashlib
import io
import json
import os
from pathlib import Path
import shutil
import stat
import subprocess
import sys
import tarfile
import tempfile

sys.path.insert(0, str(Path(__file__).resolve().parent))
import bundle
import dependency_runtime as reviewed

CHECKPOINT = 'fdc908353394'
BASE = 'source/server/integrations/google_workspace/'
UPSTREAM_REPO = Path('scratch/google-upstream-runtime/upstream').resolve()
ACCEPTED = Path('scratch/google-package-real-input-static-20261129-reviewed/inspection.json')
from reviewed_snapshots import POLICY, select

def git(*args, cwd=None):
    return subprocess.run(['/usr/bin/git', *args], cwd=cwd, check=True, capture_output=True).stdout

def write(path, data, mode=0o644):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(data)
    path.chmod(mode)

def pack(tree, path):
    if tree.name == 'source':
        inventory = {n.removeprefix('source/'): r for n, r in bundle.scan(tree.parent).items()}
    else:
        inventory = bundle.scan(tree)
    with tarfile.open(path, 'w', format=tarfile.USTAR_FORMAT) as tf:
        for name, rec in sorted(inventory.items()):
            data = (tree/name).read_bytes()
            t = tarfile.TarInfo(name)
            t.size, t.mode, t.mtime = len(data), rec['mode'], 0
            tf.addfile(t, io.BytesIO(data))
    return inventory

def profile(root):
    # Preserve reviewed deny profile; only owned source + literal bundle root
    # files and exact selected executable are added. No checkout/input access.
    sb = reviewed.profile(root)
    extra = [('literal', str(root)), ('subpath', str(root/'source'))] + [('literal', str(root/n)) for n in
        ('entry.py', 'bundle_verify.py', 'bundle-manifest.json', 'launch')]
    sb += '(allow file-read-data ' + ' '.join('(%s %s)' % (k, json.dumps(v)) for k,v in extra) + ')\n'
    sb += '(allow process-exec (literal '+json.dumps(str(root/'runtime/bin/python3.13'))+'))\n'
    return sb

def main(argv=None):
    import argparse
    parser = argparse.ArgumentParser(description="Test-only immutable snapshot assembly; no activation", allow_abbrev=False)
    parser.add_argument("--snapshot", action="append")
    args = parser.parse_args(argv)
    if args.snapshot is not None and len(args.snapshot) != 1:
        parser.error('exactly one reviewed snapshot may be selected')
    snapshot = select(args.snapshot[0] if args.snapshot else 'original5')
    if not __debug__:
        raise RuntimeError('non-optimized host required')
    work = Path(tempfile.mkdtemp(prefix='google-package-real-bundle-'+snapshot.name+'-', dir='scratch')).resolve()
    evidence = {'work': str(work), 'commands': [], 'runs': [], 'controls': []}
    def save():
        (work/'evidence.json').write_text(json.dumps(evidence, indent=2)+'\n')
    def blob(name):
        data = git('show', snapshot.commit+':'+BASE+name)
        oid = git('rev-parse', snapshot.commit+':'+BASE+name).decode().strip()
        assert hashlib.sha1(b'blob '+str(len(data)).encode()+b'\0'+data).hexdigest() == oid
        evidence.setdefault('source_blobs', {})[name] = {'git_blob': oid, 'sha256': bundle.digest(data)}
        return data
    evidence['checkpoint'] = git('rev-parse', snapshot.commit+'^{commit}').decode().strip()
    assert evidence['checkpoint'] == snapshot.commit
    evidence['snapshot'] = snapshot.name
    evidence['tool_hashes'] = {p.name: bundle.digest(p.read_bytes()) for p in
        [Path(__file__), Path(bundle.__file__), Path(reviewed.__file__), Path(__file__).with_name('real_bundle_smoke.py'), Path(__file__).with_name('reviewed_snapshots.py')]}
    inspection = json.loads(ACCEPTED.read_text())
    assert inspection == json.loads((reviewed.SOURCE/'inspection.json').read_text())
    assert inspection['manifest_sha256'] == 'f2d2c41ecb32c57bbd4da0598e0e51df10a77fddddea0639902519db61cc3b3f'
    for tree in ('runtime', 'dependencies'):
        reviewed.verify(reviewed.SOURCE, inspection['runtime_export' if tree == 'runtime' else 'dependency_export'], tree)
    # Export committed upstream tree, never mutable upstream or broad adapter files.
    entries = git('ls-tree', '-r', '-z', bundle.UPSTREAM, cwd=UPSTREAM_REPO)
    expected = {}
    for entry in filter(None, entries.split(b'\0')):
        meta, name = entry.split(b'\t', 1)
        mode, kind, oid = meta.split()
        assert mode in (b'100644', b'100755') and kind == b'blob'
        expected[name.decode()] = (mode, oid.decode())
    raw = git('archive', '--format=tar', bundle.UPSTREAM, cwd=UPSTREAM_REPO)
    evidence['upstream_archive_sha256'] = bundle.digest(raw)
    write(work/'upstream-committed.tar', raw)
    source = work/'export/source'
    actual = {}
    with tarfile.open(fileobj=io.BytesIO(raw)) as tf:
        for t in tf:
            if t.isdir():
                continue
            assert t.isfile() and t.name in expected and t.name not in actual
            data = tf.extractfile(t).read()
            mode, oid = expected[t.name]
            assert hashlib.sha1(b'blob '+str(len(data)).encode()+b'\0'+data).hexdigest() == oid
            bundle.clean_member(bundle.safe(t.name), 'source/')
            write(source/t.name, data, int(mode, 8) & 0o777)
            actual[t.name] = bundle.digest(data)
    assert set(actual) == set(expected)
    evidence['upstream_committed_files'] = actual
    patch_manifest = json.loads(blob('patches/upstream_strict.json'))
    assert patch_manifest['sha'] == bundle.UPSTREAM
    assert all(actual[n] == h for n,h in patch_manifest['files'].items())
    patch = blob('patches/upstream_strict.patch')
    write(work/'strict.patch', patch)
    cmd = ['/usr/bin/patch', '--batch', '--fuzz=0', '-p1', '-i', str(work/'strict.patch')]
    p = subprocess.run(cmd, cwd=source, capture_output=True, text=True, check=True)
    assert 'offset' not in p.stdout.lower() and 'fuzz' not in p.stdout.lower()
    evidence['commands'].append({'command': cmd, 'cwd': str(source), 'stdout': p.stdout, 'stderr': p.stderr})
    evidence['patch_sha256'] = bundle.digest(patch)
    evidence['patch_manifest_sha256'] = bundle.digest(blob('patches/upstream_strict.json'))
    evidence['patched_files'] = {n: bundle.digest((source/n).read_bytes()) for n in patch_manifest['files']}
    # Entire production adapter module set at the accepted checkpoint; no tests,
    # prepare runners or mutable broad modules selected from the working tree.
    adapters = snapshot.adapters
    evidence['adapters'] = {}
    write(source/'cercano_google_strict/__init__.py', b'')
    for name in adapters:
        data = blob(name)
        write(source/'cercano_google_strict'/name, data)
        evidence['adapters'][name] = bundle.digest(data)
    write(source/'cercano_bundle_policy.py', snapshot.policy.encode())
    evidence['policy'] = {'status': 'fixture-only, not activation/release approved', 'sha256': bundle.digest(snapshot.policy.encode()), 'text': snapshot.policy}
    evidence['root_versions'] = {'project': '2.7.1', 'editable_lock': '2.4.2', 'claim': 'strict source export plus separately validated lock-derived closure; NOT frozen project install'}
    artifacts = {}
    for role in ('runtime', 'dependencies', 'source'):
        tree = source if role == 'source' else reviewed.SOURCE/role
        inv = pack(tree, work/(role+'.tar'))
        if role != 'source':
            accepted = inspection['runtime_export' if role == 'runtime' else 'dependency_export']
            assert inv == {n: {'sha256': r['sha256'], 'mode': r['mode']} for n,r in accepted.items()}
        licenses = [n for n in inv if 'license' in n.lower() or 'licence' in n.lower()]
        assert licenses
        artifacts[role] = {'path': role+'.tar', 'sha256': bundle.digest((work/(role+'.tar')).read_bytes()),
            'files': {n:r['sha256'] for n,r in inv.items()}, 'version': {'runtime':'3.13.9','dependencies':'89 exact lock-derived wheels','source':'upstream 2.7.1 + '+snapshot.commit[:12]+' strict export; lock root remains 2.4.2'}[role],
            'licenses': licenses, 'provenance': {'inspection_sha256': bundle.digest(ACCEPTED.read_bytes()), 'manifest_sha256': inspection['manifest_sha256'], 'checkpoint': evidence['checkpoint'], 'derivation': 'evidence.json', 'scope': 'experiment only; no distribution license approval'}}
        evidence[role+'_tar_inventory'] = inv
    distributions = []
    for w in inspection['wheels']:
        # Preserve explicit metadata-only license gaps, do not invent notices.
        license_paths = w['licenses'] or [n for n in w['files'] if n.endswith('.dist-info/METADATA')]
        distributions.append({'name':w['name'], 'version':w['version'], 'licenses':license_paths,
                              'license_expression':w['license_expression'], 'license_header':w['license_header'],
                              'license_gap':not bool(w['licenses']), 'wheel_sha256':w['sha256']})
    lock = {'schema':1, 'python':bundle.PYTHON, 'upstream':bundle.UPSTREAM, 'platform':'darwin-arm64',
            'artifacts':artifacts, 'distributions':distributions, 'scope':'FIXTURE ONLY / NO ACTIVATION'}
    write(work/'lock.json', (json.dumps(lock, indent=2, sort_keys=True)+'\n').encode())
    evidence['lock_sha256'] = bundle.digest((work/'lock.json').read_bytes())
    root = work/'assembled'
    anchor = bundle.build(work/'lock.json', root)
    evidence['manifest_sha256'] = anchor
    bundle.verify(root, anchor)
    before = bundle.scan(root)
    evidence['inventory_before'] = before
    # Actual move OUTSIDE checkout, not another checkout subdirectory.
    outside = Path(tempfile.mkdtemp(prefix='cercano-real-bundle-', dir='/private/tmp'))
    relocated = outside/'bundle'
    root.rename(relocated)
    assert not root.exists()
    assert not relocated.is_relative_to(Path.cwd().resolve())
    evidence['relocated'] = str(relocated)
    bundle.verify(relocated, anchor)
    assert bundle.scan(relocated) == before
    home = outside/'empty-home'
    home.mkdir()
    fixtures = outside/'NONSECRET-credential-fixtures'
    denied = [fixtures/'.aws/credentials', fixtures/'.config/gcloud/application_default_credentials.json', fixtures/'.ssh/id_ed25519', fixtures/'token.json']
    for p in denied:
        write(p, b'NONSECRET DENIAL SENTINEL\n')
    def invoke(label, command, group):
        sb = profile(relocated)
        env = {'HOME':str(home), 'TMPDIR':str(home), 'PATH':'/NONEXISTENT-NO-PATH-PYTHON', 'LC_ALL':'C'}
        cmd = ['/usr/bin/sandbox-exec','-p',sb]+command
        p = subprocess.run(cmd, cwd=relocated/'dependencies', env=env, capture_output=True, text=True, timeout=60)
        rec = {'label':label,'command':cmd,'environment':env,'cwd':str(relocated/'dependencies'),'exit':p.returncode,'stdout':p.stdout,'stderr':p.stderr}
        evidence[group].append(rec)
        save()
        assert p.returncode == 0, rec
        return rec
    write(outside/'sandbox.sb', profile(relocated).encode())
    invoke('fresh system true', ['/usr/bin/true'], 'controls')
    # Identical EPERM controls to the independently reviewed dependency harness.
    existing, new = home/'WRITE_EXISTING', home/'WRITE_NEW'
    write(existing, b'unchanged\n')
    invoke('fresh system denial controls', ['/usr/bin/perl','-e', CONTROL, str(new), str(existing)]+list(map(str,denied)), 'controls')
    assert existing.read_bytes() == b'unchanged\n' and not new.exists()
    assert all(p.read_bytes() == b'NONSECRET DENIAL SENTINEL\n' for p in denied)
    bundle.verify(relocated, anchor)
    negative = '''import errno, mimetypes, pathlib, sys
p = sys.argv[1]
assert pathlib.Path(p).is_file()
assert not mimetypes.inited and mimetypes._db is None
mimetypes.knownfiles = [p]
try:
    mimetypes.init(files=[])
except PermissionError as e:
    assert e.errno == errno.EPERM and e.filename == p
    print('PASS cold init(files=[]) still reads existing denied fixture')
else:
    raise AssertionError('cold init(files=[]) unexpectedly avoided fixture')
'''
    invoke('cold MIME negative regression', [str(relocated/'runtime/bin/python3.13'),'-I','-S','-B','-c',negative,str(denied[0])], 'controls')
    payload = Path(__file__).with_name('real_bundle_smoke.py').read_text()
    rec = invoke('relocated pinned interpreter and bounded bundle discovery', [str(relocated/'runtime/bin/python3.13'),'-I','-S','-B','-c',payload,str(relocated),str(denied[0]),json.dumps(ast.literal_eval(ast.parse(snapshot.policy).body[-1].value.args[0]))], 'runs')
    evidence['discovery'] = json.loads(rec['stdout'])
    bundle.verify(relocated, anchor)
    after = bundle.scan(relocated)
    evidence['inventory_after'] = after
    assert before == after
    for role in ('runtime','dependencies'):
        reviewed.verify(reviewed.SOURCE, inspection['runtime_export' if role == 'runtime' else 'dependency_export'], role)
    evidence['status'] = evidence['discovery']['status']
    evidence['integrity'] = 'PASS anchored whole bundle membership/modes/SHA256 unchanged before/after; accepted input exports unchanged'
    save()
    print(work/'evidence.json')
    print(evidence['status'])


CONTROL = r'''use strict; use warnings; use Errno qw(EPERM); use Fcntl qw(O_WRONLY O_CREAT); use Socket qw(AF_INET AF_INET6 SOCK_STREAM SOCK_DGRAM inet_pton sockaddr_in sockaddr_in6);
my @writes = splice(@ARGV, 0, 2);
for my $p (@ARGV) { if (open(my $f, '<', $p)) { die "READ ALLOWED $p"; } die "not EPERM read $p: $!" unless $! == EPERM; print "DENIED read $p\n"; }
for my $p (@writes) { if (sysopen(my $f, $p, O_WRONLY|O_CREAT, 0600)) { die "WRITE ALLOWED $p"; } die "not EPERM write $p: $!" unless $! == EPERM; print "DENIED write $p\n"; }
for my $af (AF_INET, AF_INET6) { my $addr = $af == AF_INET ? sockaddr_in(9, inet_pton(AF_INET, '127.0.0.1')) : sockaddr_in6(9, inet_pton(AF_INET6, '::1')); socket(my $s, $af, SOCK_STREAM, 0) or die "socket: $!"; if (connect($s, $addr)) { die "CONNECT ALLOWED"; } die "not EPERM connect: $!" unless $! == EPERM; print "DENIED TCP connect $af\n"; socket(my $u, $af, SOCK_DGRAM, 0) or die "udp socket: $!"; if (defined(send($u, 'NONSECRET', 0, $addr))) { die "SEND ALLOWED"; } die "not EPERM send: $!" unless $! == EPERM; print "DENIED UDP send $af\n"; }
open(my $f, '<', '/usr/bin/true') or die "positive read: $!"; read($f, my $b, 4) == 4 or die "positive read length"; print "PASS system positive read and all denial controls\n";
'''

if __name__ == '__main__':
    main()
