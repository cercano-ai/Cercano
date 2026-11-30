"""Offline, non-executing bundle assembler. Inventories prove bytes, not trust."""
import argparse
import hashlib
import io
import json
import os
from pathlib import Path
import stat
import tarfile
import tempfile

PYTHON = '3.13.9'
UPSTREAM = '6df4ad5a9fd1209f1e946c12cdffa64226b5f694'
MANIFEST = 'bundle-manifest.json'


def digest(data):
    return hashlib.sha256(data).hexdigest()


def safe(name):
    if (not isinstance(name, str) or not name or '\\' in name or ':' in name
            or any(ord(c) < 32 for c in name)
            or any(p in ('', '.', '..') for p in name.split('/'))):
        raise ValueError('unsafe member: ' + repr(name))
    return name


def decode(data):
    def pairs(items):
        result = {}
        for key, value in items:
            if key in result:
                raise ValueError('duplicate JSON key')
            result[key] = value
        return result
    return json.loads(data, object_pairs_hook=pairs)


def regular(path):
    path = Path(path).absolute()
    for part in (path, *path.parents):
        if part.is_symlink():
            raise ValueError('linked input path')
    if not stat.S_ISREG(path.stat().st_mode) or path.stat().st_nlink != 1:
        raise ValueError('input must be an unlinked regular file')
    return path.read_bytes()


def clean_member(name, prefix=''):
    """Conservative path exclusions, not a Python-code trust or import audit."""
    parts = name.casefold().split('/')
    if any(p in ('.git', '__pycache__', 'pyvenv.cfg')
           or p.endswith(('.pyc', '.pyo', '.pth'))
           or p.split('.')[0] in ('sitecustomize', 'usercustomize') for p in parts):
        raise ValueError('dirty/ambient input member')
    # Reserve this import name across every artifact, including native modules,
    # namespace/package directories and case variants. Only the fixed file wins.
    full = prefix + name
    if any(p.split('.')[0] == 'cercano_bundle_policy' for p in parts):
        if full != 'source/cercano_bundle_policy.py':
            raise ValueError('ambiguous/shadowing policy member')


def archive(data, prefix=''):
    """Never extract using tar paths. Reject aliases, links and special members."""
    files, seen, spellings = {}, set(), {}
    with tarfile.open(fileobj=io.BytesIO(data), mode='r:*') as tf:
        for item in tf:
            name = safe(item.name)
            clean_member(name, prefix)
            key = name.casefold()
            if key in seen:
                raise ValueError('duplicate/case-alias member')
            seen.add(key)
            parts = name.split('/')
            for n in range(1, len(parts) + 1):
                path_prefix = '/'.join(parts[:n])
                folded = path_prefix.casefold()
                if folded in spellings and spellings[folded] != path_prefix:
                    raise ValueError('case-alias path prefix')
                spellings[folded] = path_prefix
            if item.mode & 0o7000 or not (item.isdir() or item.isfile()):
                raise ValueError('unsupported archive member')
            if item.isfile():
                files[name] = (tf.extractfile(item).read(), 0o755 if item.mode & 0o111 else 0o644)
    for name in files:
        if any('/'.join(name.split('/')[:n]) in files for n in range(1, len(name.split('/')))):
            raise ValueError('file/directory collision')
    return files


def scan(root):
    root = Path(root)
    if root.is_symlink():
        raise ValueError('linked bundle root')
    result = {}
    for base, dirs, files in os.walk(root, followlinks=False):
        for name in dirs + files:
            path = Path(base) / name
            clean_member(safe(path.relative_to(root).as_posix()))
            mode = path.lstat().st_mode
            if stat.S_ISLNK(mode) or not (stat.S_ISDIR(mode) or stat.S_ISREG(mode)):
                raise ValueError('nonregular bundle member')
            if mode & 0o7000:
                raise ValueError('privileged mode')
            if stat.S_ISREG(mode):
                relative = safe(path.relative_to(root).as_posix())
                if path.stat().st_nlink != 1:
                    raise ValueError('hardlinked bundle member')
                result[relative] = {'sha256': digest(path.read_bytes()), 'mode': stat.S_IMODE(mode)}
    return result


def verify(root, expected=None):
    root = Path(root)
    members = scan(root)
    raw = regular(root / MANIFEST)
    if expected is not None and digest(raw) != expected:
        raise ValueError('manifest digest mismatch')
    manifest = decode(raw)
    if manifest['schema'] != 1 or manifest['python'] != PYTHON or manifest['upstream'] != UPSTREAM:
        raise ValueError('identity mismatch')
    members.pop(MANIFEST)
    if members != manifest['members']:
        raise ValueError('membership/hash/mode mismatch')
    return manifest


def initialize_mime():
    """Cold JSON-only bundle bootstrap, not media/attachment MIME support.

    Pinned POSIX stdlib mappings only; Windows registry semantics are unsupported.
    Refuse a warm registry rather than silently retaining ambient host mappings.
    Must run before importing any application or dependency (especially FastMCP).
    """
    import sys
    if sys.platform not in ('darwin', 'linux'):
        raise RuntimeError('unsupported MIME bootstrap platform')
    import mimetypes
    if mimetypes.inited or mimetypes._db is not None:
        raise RuntimeError('MIME bootstrap requires a cold registry')
    mimetypes.knownfiles = []
    mimetypes.init(files=[])


LAUNCHER = '''#!/bin/sh
# Absolute invocation only; never resolve through PATH or the source checkout.
[ "$#" -eq 0 ] || exit 2
case "$0" in /*) ;; *) echo 'absolute bundle launcher path required' >&2; exit 2;; esac
root=${0%/*}
exec "$root/runtime/bin/python3.13" -I -S -B "$root/entry.py"
'''
ENTRY = '''# Static trusted bootstrap; no arguments, HTTP or environment policy selection.
import sys
from pathlib import Path
root = Path(__file__).resolve().parent
if len(sys.argv) != 1 or sys.version_info[:3] != (3, 13, 9):
    raise SystemExit("invalid pinned bootstrap")
sys.path.insert(0, str(root))
from bundle_verify import verify, initialize_mime
verify(root)
# JSON-only strict bundle: initialize pinned stdlib MIME maps before dependencies.
initialize_mime()
sys.path.pop(0)
sys.path[:0] = [str(root / "source"), str(root / "dependencies")]
from cercano_bundle_policy import POLICY
from cercano_google_strict.workspace_app import run_private_workspace
run_private_workspace(POLICY)
'''


def build(lock_path, output):
    """All inputs explicit tar artifacts; no resolver, installer or code execution."""
    lock_path = Path(lock_path).absolute()
    lock = decode(regular(lock_path))
    if lock['schema'] != 1 or lock['python'] != PYTHON or lock['upstream'] != UPSTREAM:
        raise ValueError('lock identity mismatch')
    if lock['platform'] not in ('darwin-arm64', 'linux-x64', 'linux-arm64'):
        raise ValueError('unsupported platform')
    payload = {}
    if set(lock['artifacts']) != {'runtime', 'dependencies', 'source'}:
        raise ValueError('exactly runtime/dependencies/source artifacts required')
    for role, item in lock['artifacts'].items():
        if not item.get('provenance') or not item.get('version') or not item.get('licenses'):
            raise ValueError('version/provenance/licenses required')
        artifact = Path(item['path'])
        if not artifact.is_absolute():
            artifact = lock_path.parent / artifact
        data = regular(artifact)
        if digest(data) != item['sha256']:
            raise ValueError('artifact digest mismatch: ' + role)
        files = archive(data, role + '/')
        # Independent reviewed inventory rejects dirty/extra/omitted source or dependencies.
        if {p: digest(v[0]) for p, v in files.items()} != item['files']:
            raise ValueError('artifact inventory mismatch: ' + role)
        for license_path in item['licenses']:
            if safe(license_path) not in files:
                raise ValueError('missing license')
        payload.update({role + '/' + p: v for p, v in files.items()})
    if not lock.get('distributions'):
        raise ValueError('dependency distribution inventory required')
    for distribution in lock['distributions']:
        if not distribution.get('name') or not distribution.get('version') or not distribution.get('licenses'):
            raise ValueError('dependency name/version/licenses required')
        for name in distribution['licenses']:
            if 'dependencies/' + safe(name) not in payload:
                raise ValueError('missing dependency license')
    required = ['runtime/bin/python3.13', 'runtime/lib/python3.13/os.py',
                'source/cercano_bundle_policy.py', 'source/core/tool_tiers.yaml']
    required += ['source/cercano_google_strict/' + p + '.py' for p in
                 ('__init__', 'workspace_app', 'private_launcher', 'private_admission', 'upstream_strict')]
    if any(p not in payload for p in required):
        raise ValueError('missing interpreter/strict adapter/static policy/resource')
    if payload['runtime/bin/python3.13'][1] != 0o755:
        raise ValueError('interpreter not executable')
    payload['launch'] = (LAUNCHER.encode(), 0o755)
    payload['entry.py'] = (ENTRY.encode(), 0o644)
    payload['bundle_verify.py'] = (regular(Path(__file__)), 0o644)
    # Preserve provenance and exact input digests, without builder-specific locations.
    metadata = {k: v for k, v in lock.items() if k != 'artifacts'}
    metadata['artifacts'] = {r: {k: v for k, v in i.items() if k != 'path'} for r, i in lock['artifacts'].items()}
    output = Path(output).absolute()
    if output.exists() or output.is_symlink():
        raise ValueError('output must not exist')
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix='.bundle-', dir=output.parent) as temp:
        root = Path(temp) / 'payload'
        root.mkdir()
        for name, (data, mode) in payload.items():
            target = root / safe(name)
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(data)
            target.chmod(mode)
        metadata['members'] = scan(root)
        (root / MANIFEST).write_text(json.dumps(metadata, sort_keys=True, indent=2) + '\n')
        (root / MANIFEST).chmod(0o644)
        verify(root)
        root.rename(output)
    return digest((output / MANIFEST).read_bytes())


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest='action', required=True)
    b = sub.add_parser('build')
    b.add_argument('--lock', required=True)
    b.add_argument('--output', required=True)
    v = sub.add_parser('verify')
    v.add_argument('--root', required=True)
    v.add_argument('--manifest-sha256', required=True)
    args = parser.parse_args()
    if args.action == 'build':
        print(build(args.lock, args.output))
    else:
        verify(args.root, args.manifest_sha256)
        print('byte inventory verified; not authenticity or runtime acceptance')
