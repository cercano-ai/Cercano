"""Opt-in installed21 assembly from the immutable installed20 artifacts only."""
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile

sys.path.insert(0, str(Path(__file__).resolve().parent))
import bundle
import real_bundle
import twenty_bundle as previous
from reviewed_snapshots import Snapshot

HERE, REPO = previous.HERE, previous.REPO
SCRATCH = REPO / 'scratch'
SOURCE = 'f92d5f5af871cfa985d5099e02c689b8e929b936'
HOST = 'c4765724e5b0cce39aeb5804f271cbf40f71a36c'
TOOL = 'gcalendar.calendar_tools.get_events'
SNAPSHOT = Snapshot('source' + SOURCE[:12], SOURCE,
                    previous.SOURCE20.policy.removesuffix('))\n').replace('twenty-tuple', 'twenty-one-tuple')
                    + f'    {TOOL!r},\n))\n',
                    previous.SOURCE20.adapters + ('policy_calendar_events.py',))
BASELINE = SCRATCH / 'google-package-real-bundle-sourcec52dea4a5b3f-v93xqe9w'
BASELINE_EVIDENCE = '6de685fb3d1c40fbcbc3933a03da4bcd7f5affcce2d29f053caf399027882885'
ANCHOR = '469a01359fff43cae7945194f559bfbd2f26eaff80ce9e15917d163d17c44fc6'
POLICY = 'source/cercano_bundle_policy.py'
ADAPTERS = ('upstream_strict.py', 'workspace_app.py', 'policy_calendar_events.py')
PATCH = 'patches/calendar_events.patch'
TARGET = 'source/core/utils.py'
ADDED = {previous.ADAPTER + ADAPTERS[-1]}
CHANGED = {bundle.MANIFEST, POLICY, TARGET, *(previous.ADAPTER + n for n in ADAPTERS[:-1])}


def committed(name):
    return real_bundle.git('show', f'{SOURCE}:{real_bundle.BASE}{name}', cwd=REPO)


def baseline():
    raw = (BASELINE / 'evidence.json').read_bytes()
    assert bundle.digest(raw) == BASELINE_EVIDENCE
    old = json.loads(raw)
    assert old['checkpoint'] == previous.SOURCE20.commit and old['status'] == 'PASS_DISCOVERY_ONLY'
    assert old['manifest_sha256'] == previous.ANCHOR and old['policy']['text'] == previous.SOURCE20.policy
    root = Path(old['relocated']).resolve()
    assert root.is_relative_to(BASELINE)
    previous.verify_installed(root, old)
    return root, old


def verify(root, old):
    manifest = bundle.verify(root, ANCHOR)
    before, after = old['inventory_after'], bundle.scan(root)
    assert set(after) - set(before) == ADDED and not set(before) - set(after)
    assert {n for n in before if before[n] != after[n]} == CHANGED
    assert all(before[n]['mode'] == after[n]['mode'] for n in CHANGED)
    assert (root / POLICY).read_bytes() == SNAPSHOT.policy.encode()
    assert previous.tuples(SNAPSHOT.policy) == (*previous.tuples(previous.SOURCE20.policy), TOOL)
    for name in SNAPSHOT.adapters:
        assert (root / previous.ADAPTER / name).read_bytes() == committed(name), name
    assert manifest['artifacts']['source']['provenance']['checkpoint'] == SOURCE
    return after


def assemble(work, baseline_root, old):
    lock_raw = (BASELINE / 'lock.json').read_bytes()
    assert bundle.digest(lock_raw) == old['lock_sha256']
    lock = json.loads(lock_raw)
    for role in ('runtime', 'dependencies'):
        # bundle.build verifies the accepted tar digest, inventory, modes and licenses.
        lock['artifacts'][role]['path'] = str(BASELINE / f'{role}.tar')
    with tempfile.TemporaryDirectory(prefix='stage-', dir=work) as temp:
        stage = Path(temp)
        source = stage / 'source'
        shutil.copytree(baseline_root / 'source', source)
        before_patch = bundle.scan(stage)
        assert before_patch == {n: r for n, r in old['inventory_after'].items() if n.startswith('source/')}
        raw = committed(PATCH)
        patch = work / 'calendar_events.patch'
        real_bundle.write(patch, raw)
        cmd = ['/usr/bin/patch', '--batch', '--forward', '--fuzz=0', '-p1', '-i', str(patch)]
        p = subprocess.run(cmd, cwd=source, check=True, capture_output=True, text=True)
        assert not any(s in (p.stdout + p.stderr).lower() for s in ('offset', 'fuzz', 'reversed'))
        after_patch = bundle.scan(stage)
        assert before_patch.keys() == after_patch.keys()
        assert {n for n in before_patch if before_patch[n] != after_patch[n]} == {TARGET}
        for name in ADAPTERS:
            real_bundle.write(stage / previous.ADAPTER / name, committed(name))
        real_bundle.write(stage / POLICY, SNAPSHOT.policy.encode())
        source_tar = work / 'source.tar'
        files = real_bundle.pack(source, source_tar)
    artifact = lock['artifacts']['source']
    artifact.update(path=source_tar.name, sha256=bundle.digest(source_tar.read_bytes()),
                    files={name: rec['sha256'] for name, rec in files.items()},
                    version=f'upstream 2.7.1 + {SOURCE[:12]} strict export; lock root remains 2.4.2',
                    provenance={'checkpoint': SOURCE, 'installed20_manifest': previous.ANCHOR,
                                'calendar_patch_sha256': bundle.digest(raw), 'scope': 'fixture only'})
    lock_path = work / 'lock.json'
    lock_path.write_text(json.dumps(lock, sort_keys=True, indent=2) + '\n')
    root = work / 'relocated' / 'bundle'
    actual = bundle.build(lock_path, work / 'assembled')
    assert actual == ANCHOR, actual
    root.parent.mkdir(mode=0o700)
    (work / 'assembled').rename(root)
    verify(root, old)
    evidence = work / 'installed21.json'
    evidence.write_text(json.dumps({
        'status': 'ASSEMBLED_FIXTURE_ONLY', 'source': SOURCE, 'host': HOST,
        'baseline_evidence_sha256': BASELINE_EVIDENCE, 'baseline_manifest_sha256': previous.ANCHOR,
        'manifest_sha256': ANCHOR, 'relocated': str(root), 'added': sorted(ADDED), 'changed': sorted(CHANGED),
        'patch': {'git_blob': real_bundle.git('rev-parse', f'{SOURCE}:{real_bundle.BASE}{PATCH}', cwd=REPO).decode().strip(),
                  'sha256': bundle.digest(raw), 'command': cmd, 'stdout': p.stdout, 'stderr': p.stderr,
                  'preimage': before_patch[TARGET], 'postimage': after_patch[TARGET]},
    }, indent=2) + '\n')
    return evidence


def main():
    assert not sys.flags.optimize and len(sys.argv) == 1 and Path.cwd() == REPO
    baseline_root, old = baseline()
    work = Path(tempfile.mkdtemp(prefix='installed21-', dir=SCRATCH))
    print(work, flush=True)
    evidence = assemble(work, baseline_root, old)
    previous.verify_installed(baseline_root, old)
    print(f'PASS exact installed21 inventory delta: {evidence}', flush=True)


if __name__ == '__main__':
    main()
