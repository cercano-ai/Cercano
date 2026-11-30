"""Non-executing exact-input audit. No installer/resolver/network or artifact imports.
Host dependency: preinstalled pip vendored packaging; never uses wheel packaging.
Outputs are inventories, not approval. Export is a separate explicit operation.
"""
import argparse
import base64
import csv
import email.policy
from email.parser import BytesParser
import hashlib
import io
import json
from pathlib import Path
import posixpath
import stat
import tarfile
import zipfile

MANIFEST_SHA = 'f2d2c41ecb32c57bbd4da0598e0e51df10a77fddddea0639902519db61cc3b3f'
MAX_FILE = 128 * 1024 * 1024
MAX_TOTAL = 1024 * 1024 * 1024
MAX_MEMBERS = 50000
# Explicit supported Core Metadata revisions; never infer support for future
# versions from numeric ordering (or silently accept a new major revision).
SUPPORTED_METADATA_VERSIONS = frozenset(('1.0', '1.1', '1.2', '2.1', '2.2', '2.3', '2.4', '2.5'))


def sha(b):
    return hashlib.sha256(b).hexdigest()


def require(ok, message):
    if not ok:
        raise ValueError(message)


def safe(name):
    require(isinstance(name, str) and name and '\\' not in name and ':' not in name
            and not any(ord(c) < 32 or ord(c) == 127 for c in name)
            and all(p not in ('', '.', '..') for p in name.split('/')), 'unsafe path: ' + repr(name))
    return name


class Paths:
    def __init__(self):
        self.names = set()
        self.spelling = {}
        self.files = set()

    def add(self, name, directory=False):
        safe(name)
        require(name.casefold() not in self.names, 'duplicate/case collision: ' + name)
        self.names.add(name.casefold())
        parts = name.split('/')
        for n in range(1, len(parts) + 1):
            prefix = '/'.join(parts[:n])
            key = prefix.casefold()
            require(self.spelling.get(key, prefix) == prefix, 'case prefix collision: ' + name)
            self.spelling[key] = prefix
            if n < len(parts) or directory:
                require(prefix not in self.files, 'file/dir collision: ' + name)
        if not directory:
            require(not any(p.startswith(name + '/') for p in self.spelling), 'file/dir collision: ' + name)
            self.files.add(name)


def limits(sizes):
    require(len(sizes) <= MAX_MEMBERS and all(0 <= n <= MAX_FILE for n in sizes)
            and sum(sizes) <= MAX_TOTAL, 'resource limit')


def read_original(path, entry):
    require(path.is_file() and not path.is_symlink(), 'nonregular input')
    b = path.read_bytes()
    require(len(b) == entry['size'] and sha(b) == entry['sha256'], 'original integrity: ' + path.name)
    return b


def wheel_files(data):
    result = {}
    paths = Paths()
    with zipfile.ZipFile(io.BytesIO(data)) as z:
        members = z.infolist()
        limits([m.file_size for m in members])
        for m in members:
            directory = m.is_dir()
            name = m.filename[:-1] if directory else m.filename
            paths.add(name, directory)
            mode = m.external_attr >> 16
            require(not m.flag_bits & 1 and m.compress_type in (zipfile.ZIP_STORED, zipfile.ZIP_DEFLATED), 'unsupported ZIP encoding')
            require(not mode & 0o7000 and stat.S_IFMT(mode) in (0, stat.S_IFREG, stat.S_IFDIR), 'ZIP link/special/mode')
            require(m.file_size <= max(1, m.compress_size) * 2000, 'ZIP expansion ratio')
            if not directory:
                b = z.read(m)  # also checks CRC
                require(len(b) == m.file_size, 'ZIP size')
                result[name] = (b, 0o755 if mode & 0o111 else 0o644)
    return result


def record_check(files, record):
    rows = list(csv.reader(io.StringIO(files[record][0].decode('utf-8'), newline='')))
    seen = set()
    for row in rows:
        require(len(row) == 3, 'RECORD columns')
        name, digest, size = row
        safe(name)
        require(name not in seen and name in files, 'RECORD duplicate/missing: ' + name)
        seen.add(name)
        if name == record:
            require(not digest and not size, 'RECORD self hash')
            continue
        require(digest.startswith('sha256=') and size.isdecimal(), 'unsupported RECORD digest/size: ' + name)
        b = files[name][0]
        expected = base64.urlsafe_b64encode(hashlib.sha256(b).digest()).rstrip(b'=').decode()
        require(digest == 'sha256=' + expected and int(size) == len(b), 'RECORD integrity: ' + name)
    require(seen == set(files), 'RECORD incomplete coverage')


def metadata(b):
    msg = BytesParser(policy=email.policy.default).parsebytes(b)
    require(not msg.defects, 'metadata parse defects')
    for key in ('Name', 'Version', 'Metadata-Version'):
        require(len(msg.get_all(key, [])) == 1, 'metadata identity multiplicity')
    require(msg['Metadata-Version'] in SUPPORTED_METADATA_VERSIONS, 'unsupported Metadata-Version')
    require(len(msg.get_all('Requires-Python', [])) <= 1, 'Requires-Python multiplicity')
    return msg


def forbidden(name):
    return any(p in ('__pycache__', 'pyvenv.cfg', '.git') or p.endswith(('.pyc', '.pyo', '.pth'))
               or p.split('.')[0] in ('sitecustomize', 'usercustomize') for p in name.casefold().split('/'))


def licensed(name):
    return any(p.startswith(('license', 'licence', 'copying', 'notice', 'authors')) for p in name.casefold().split('/'))


def inventory(files):
    return {n: {'sha256': sha(b), 'size': len(b), 'mode': mode} for n, (b, mode) in sorted(files.items())}


def runtime_files(data):
    files, links, members = {}, {}, []
    paths = Paths()
    with tarfile.open(fileobj=io.BytesIO(data), mode='r:gz') as t:
        items = t.getmembers()
        limits([x.size for x in items])
        for x in items:
            name = x.name[:-1] if x.name.endswith('/') else x.name
            paths.add(name, x.isdir())
            require(name.startswith('python/') and not x.mode & 0o7000, 'runtime root/mode')
            require(x.isfile() or x.isdir() or x.issym(), 'unsupported runtime member')
            require(not x.pax_headers, 'unsupported PAX runtime metadata')
            n = name.removeprefix('python/')
            if x.isfile():
                b = t.extractfile(x).read()
                require(len(b) == x.size, 'runtime member size')
                files[n] = (b, 0o755 if x.mode & 0o111 else 0o644)
            elif x.issym():
                safe(x.linkname)  # observed links are same-directory relative names
                links[n] = posixpath.join(posixpath.dirname(n), x.linkname)
            members.append({'name': name, 'type': x.type.decode(), 'size': x.size, 'link': x.linkname})
    # Only direct regular-file links supported: no chains/directory links/escape.
    for n, target in links.items():
        require(target in files, 'unsupported runtime link target: ' + n)
    # Apply the identical name policy to regular files AND alias destinations.
    excluded = {n: 'startup/bytecode' if forbidden(n) else 'bundled installer/site-packages'
                for n in files.keys() | links.keys() if forbidden(n) or n.startswith('lib/python3.13/site-packages/')
                or Path(n).name.startswith('pip') and n.startswith('bin/')}
    exported = {n: v for n, v in files.items() if n not in excluded}
    # Explicitly materialize retained safe aliases; never create filesystem
    # symlinks. Excluded aliases remain visible in members/excluded, not in
    # links_materialized. Target validation above still applies to every link.
    materialized = {}
    for n, target in links.items():
        if n in excluded:
            continue
        require(target in exported, 'link to excluded runtime member')
        exported[n] = files[target]
        materialized[n] = target
    return exported, {'members': members, 'original_files': inventory(files), 'links_materialized': materialized, 'excluded': excluded}


def audit(manifest_path, originals):
    from pip._vendor.packaging.requirements import Requirement
    from pip._vendor.packaging.specifiers import SpecifierSet
    from pip._vendor.packaging.utils import canonicalize_name, parse_wheel_filename
    from pip._vendor.packaging.tags import cpython_tags, compatible_tags, mac_platforms
    raw = manifest_path.read_bytes()
    require(sha(raw) == MANIFEST_SHA, 'manifest pin')
    m = json.loads(raw)
    require(len(m['wheels']) == 89, 'wheel count')
    env = m['target']['marker_environment']
    selected = {w['name']: w for w in m['wheels']}
    require(len(selected) == 89, 'duplicate distribution')
    platforms = list(mac_platforms((26, 5), 'arm64'))
    tags = set(cpython_tags((3, 13), abis=['cp313'], platforms=platforms)) | set(compatible_tags((3, 13), interpreter='cp313', platforms=platforms))
    deps, reports, edges, extras = {}, [], {}, {}
    export_paths = Paths()
    for w in m['wheels']:
        files = wheel_files(read_original(originals / w['filename'], w))
        dist, version, _, wt = parse_wheel_filename(w['filename'])
        require(dist == w['name'] and str(version) == w['version'] and bool(tags & wt), 'wheel identity/tags')
        roots = {n.split('/')[0] for n in files if n.split('/')[0].endswith('.dist-info')}
        require(len(roots) == 1, 'dist-info roots')
        root = roots.pop()
        dist_name, dist_version = root.removesuffix('.dist-info').rsplit('-', 1)
        require(canonicalize_name(dist_name) == w['name'] and dist_version == w['version'], 'dist-info identity')
        record_check(files, root + '/RECORD')
        msg = metadata(files[root + '/METADATA'][0])
        require(canonicalize_name(msg['Name']) == w['name'] and msg['Version'] == w['version'], 'METADATA identity')
        require(SpecifierSet(msg.get('Requires-Python', '')).contains('3.13.9'), 'Requires-Python')
        wm = BytesParser(policy=email.policy.default).parsebytes(files[root + '/WHEEL'][0])
        from pip._vendor.packaging.tags import parse_tag
        declared = set().union(*(parse_tag(t) for t in wm.get_all('Tag', [])))
        require(declared == wt and wm['Wheel-Version'] == '1.0', 'WHEEL tags/version')
        active, inactive = [], []
        for text in msg.get_all('Requires-Dist', []):
            r = Requirement(text)
            contexts = [e for e in [''] + w['selected_extras'] if r.marker is None or r.marker.evaluate(dict(env, extra=e))]
            if not contexts:
                inactive.append(text)
                continue
            name = canonicalize_name(r.name)
            require(r.url is None and name in selected and r.specifier.contains(selected[name]['version'])
                    and set(r.extras) <= set(selected[name]['selected_extras']), 'unsatisfied wheel dependency: ' + w['name'] + ': ' + text)
            edges.setdefault(w['name'], set()).add(name)
            extras.setdefault(name, set()).update(r.extras)
            active.append({'requirement': text, 'contexts': contexts})
        locked = {e['edge']['name'] for e in m['edges'] if e['parent'] == w['name']}
        require(edges.get(w['name'], set()) == locked, 'wheel/lock edge mismatch: ' + w['name'])
        licenses = [n for n in files if licensed(n)]
        for n in msg.get_all('License-File', []):
            require(root + '/licenses/' + safe(n) in files or root + '/' + n in files, 'missing declared license')
        require(not any(forbidden(n) for n in files), 'unsupported wheel startup/bytecode')
        require(not any(n.split('/')[0].endswith('.data') for n in files), 'unsupported wheel .data scheme')
        for n, value in files.items():
            export_paths.add(n)
            deps[n] = value
        reports.append({'name': w['name'], 'version': w['version'], 'filename': w['filename'], 'sha256': w['sha256'],
                        'selected_extras': w['selected_extras'], 'requires_python': msg.get('Requires-Python'),
                        'active': active, 'inactive': inactive, 'license_expression': msg.get('License-Expression'),
                        'license_header': msg.get('License'), 'licenses': licenses, 'files': inventory(files)})
    roots = set()
    for text in m['root']['direct_requirements']:
        r = Requirement(text)
        n = canonicalize_name(r.name)
        require(n in selected and r.specifier.contains(selected[n]['version']), 'root requirement')
        roots.add(n)
        extras.setdefault(n, set()).update(r.extras)
    reached = set(roots)
    while True:
        new = reached | set().union(*(edges.get(n, set()) for n in reached))
        if new == reached:
            break
        reached = new
    require(reached == set(selected), 'unreachable/missing wheels')
    require(all(set(w['selected_extras']) == extras.get(w['name'], set()) for w in m['wheels']), 'extra closure mismatch')
    for c in m['constraints']:
        require(SpecifierSet(c['specifier']).contains(selected[c['name']]['version']), 'constraint failure')
    runtime, rt_report = runtime_files(read_original(originals / m['interpreter']['filename'], m['interpreter']))
    return runtime, deps, {'manifest_sha256': sha(raw), 'root': m['root'], 'wheels': reports,
                           'runtime': rt_report, 'runtime_export': inventory(runtime), 'dependency_export': inventory(deps),
                           'status': 'PASS_STATIC_ARCHIVE_RECORD_METADATA_CLOSURE_ONLY'}


def export(files, destination):
    destination.mkdir(parents=True, exist_ok=False)
    for n, (b, mode) in sorted(files.items()):
        p = destination / safe(n)
        p.parent.mkdir(parents=True, exist_ok=True)
        with p.open('xb') as f:
            f.write(b)
        p.chmod(mode)


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('--manifest', type=Path, required=True)
    p.add_argument('--originals', type=Path, required=True)
    p.add_argument('--output', type=Path, required=True, help='new owned evidence directory')
    p.add_argument('--export', action='store_true', help='export only after ALL static checks pass')
    args = p.parse_args()
    args.output.mkdir(parents=True, exist_ok=False)
    try:
        runtime, deps, report = audit(args.manifest, args.originals)
        (args.output / 'inspection.json').write_text(json.dumps(report, indent=2, sort_keys=True) + '\n')
        if args.export:
            export(runtime, args.output / 'runtime')
            export(deps, args.output / 'dependencies')
    except Exception as exc:
        (args.output / 'failure.json').write_text(json.dumps({'status': 'STOP', 'error': str(exc)}, indent=2) + '\n')
        raise


if __name__ == '__main__':
    main()
