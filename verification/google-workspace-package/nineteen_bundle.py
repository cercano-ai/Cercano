"""Assemble the single installed19 fixture using the historical assembler unchanged."""
import json
from pathlib import Path
import sys
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parent))
import bundle
import real_bundle
from reviewed_snapshots import SOURCE17, Snapshot

HERE = Path(__file__).resolve().parent
REPO = HERE.parent.parent
SOURCE18 = Snapshot(
    'source296248ffe9cf', '296248ffe9cfa1f474800f81d8d122d58b30e05f',
    SOURCE17.policy.removesuffix('))\n').replace('seventeen-tuple', 'eighteen-tuple')
    + "    'gsheets.sheets_tools.create_sheet',\n))\n",
    SOURCE17.adapters + ('policy_sheets_add.py',),
)
SOURCE19 = Snapshot(
    'source39f4d918e1c1', '39f4d918e1c1676b823f6198b7e62373a8e95829',
    SOURCE18.policy.removesuffix('))\n').replace('eighteen-tuple', 'nineteen-tuple')
    + "    'gtasks.tasks_tools.get_task',\n))\n",
    SOURCE18.adapters,
)
PREVIOUS = REPO / 'scratch/google-package-real-bundle-source296248ffe9cf-oj8b6d0d/evidence.json'
PREVIOUS_EVIDENCE = '15e60dbca28afb4456bcc73b7d8752a60b0b3f006251b87a0354754b7c3ddd6e'
PREVIOUS_ANCHOR = '4adf3e83359d9ac97135f04c33423a8ef97054d948eda1882f03644bd62d2912'
ANCHOR = '37de1a9fb18bdd320f1b7e22c7749848fd19c39770cbf4b03b2ae4357a3e11a0'
INSPECTION = '5ccf0ca32a32ee12d02a932158f286ea0268246c04008c865fa89bfb350fb87e'
MEMBER_DELTA = {
    bundle.MANIFEST, 'source/cercano_bundle_policy.py',
    'source/cercano_google_strict/policy_tasks_calendar.py',
    'source/cercano_google_strict/upstream_strict.py',
    'source/cercano_google_strict/workspace_app.py',
}


def previous():
    raw = PREVIOUS.read_bytes()
    assert bundle.digest(raw) == PREVIOUS_EVIDENCE
    old = json.loads(raw)
    assert old['manifest_sha256'] == PREVIOUS_ANCHOR
    assert old['inventory_before'] == old['inventory_after']
    assert old['checkpoint'] == SOURCE18.commit
    assert old['policy']['text'] == SOURCE18.policy
    assert old['status'] == 'PASS_DISCOVERY_ONLY'
    return old


def compare(old, new):
    for key in ('upstream_archive_sha256', 'upstream_committed_files', 'patch_manifest_sha256', 'patch_sha256', 'patched_files',
                'runtime_tar_inventory', 'dependencies_tar_inventory', 'root_versions', 'tool_hashes'):
        assert old[key] == new[key], key
    before, after = old['inventory_after'], new['inventory_after']
    assert set(after) == set(before)
    assert {name for name in before.keys() | after.keys() if before.get(name) != after.get(name)} == MEMBER_DELTA
    assert new['policy']['text'] == SOURCE19.policy
    assert new['inventory_before'] == after
    assert new['status'] == 'PASS_DISCOVERY_ONLY'
    assert new['relocated'] != old['relocated']
    assert (new['snapshot'], new['checkpoint']) == (SOURCE19.name, SOURCE19.commit)
    assert new['manifest_sha256'] == ANCHOR, new['manifest_sha256']


def verify_helpers(*names):
    for name in names:
        pinned = real_bundle.git('show', f'{SOURCE19.commit}:verification/google-workspace-package/{name}', cwd=REPO)
        assert (HERE / name).read_bytes() == pinned, name


def verify_installed(root, evidence):
    bundle.verify(root, ANCHOR)
    assert bundle.scan(root) == evidence['inventory_before'] == evidence['inventory_after']
    assert (root / 'source/cercano_bundle_policy.py').read_bytes() == SOURCE19.policy.encode()
    for name in SOURCE19.adapters:
        pinned = real_bundle.git('show', f'{SOURCE19.commit}:{real_bundle.BASE}{name}', cwd=REPO)
        installed = root / 'source/cercano_google_strict' / name
        assert installed.read_bytes() == pinned, name
        assert evidence['adapters'][name] == bundle.digest(pinned), name


def main():
    assert not sys.flags.optimize and len(sys.argv) == 1 and Path.cwd() == REPO
    old = previous()
    assert bundle.digest(real_bundle.ACCEPTED.read_bytes()) == INSPECTION
    for name, sha in old['tool_hashes'].items():
        assert bundle.digest((HERE / name).read_bytes()) == sha, name
    # An isolated CLI, not a new option or default on the historical entry point.
    # Override only the selector for this one fixed invocation; capture the
    # allocated evidence path without searching or modifying historical scratch.
    make_temp = real_bundle.tempfile.mkdtemp
    work = []

    def allocate(*args, **kwargs):
        location = make_temp(*args, **kwargs)
        if kwargs.get('prefix') == 'google-package-real-bundle-' + SOURCE19.name + '-':
            work.append(Path(location).resolve())
        return location

    def select(name):
        assert name == SOURCE19.name
        return SOURCE19

    with patch.object(real_bundle, 'select', select), patch.object(real_bundle.tempfile, 'mkdtemp', allocate):
        real_bundle.main(['--snapshot', SOURCE19.name])
    [output] = work
    new = json.loads((output / 'evidence.json').read_text())
    compare(old, new)
    verify_installed(Path(new['relocated']), new)
    (output / 'installed19-delta.json').write_text(json.dumps({
        'previous_evidence_sha256': PREVIOUS_EVIDENCE, 'previous_manifest_sha256': PREVIOUS_ANCHOR,
        'manifest_sha256': new['manifest_sha256'], 'changed_members': sorted(MEMBER_DELTA),
        'assembler_extension_sha256': bundle.digest(Path(__file__).read_bytes()),
    }, indent=2) + '\n')
    print('PASS installed19 source and manifest delta')


if __name__ == '__main__':
    main()
