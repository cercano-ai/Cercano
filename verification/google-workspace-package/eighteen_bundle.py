"""Assemble the single installed18 fixture using the historical assembler unchanged."""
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
PREVIOUS = REPO / 'scratch/google-package-real-bundle-sourcee811fce9c1e4-n1jm4etf/evidence.json'
PREVIOUS_EVIDENCE = '7b0d6225c14eb1429982fdd0074bc02a311ee3a4a85d59ceb633ec29a2bc8908'
PREVIOUS_ANCHOR = '67ab0beefe14413b884e1b83d3f33492aa34edfb19710471dfc6eb2cc62d20d9'
ANCHOR = '4adf3e83359d9ac97135f04c33423a8ef97054d948eda1882f03644bd62d2912'
SOURCE18 = Snapshot(
    'source296248ffe9cf', '296248ffe9cfa1f474800f81d8d122d58b30e05f',
    SOURCE17.policy.removesuffix('))\n').replace('seventeen-tuple', 'eighteen-tuple')
    + "    'gsheets.sheets_tools.create_sheet',\n))\n",
    SOURCE17.adapters + ('policy_sheets_add.py',),
)
MEMBER_DELTA = {
    bundle.MANIFEST, 'source/cercano_bundle_policy.py', 'source/core/utils.py',
    'source/cercano_google_strict/policy_sheets_add.py',
    'source/cercano_google_strict/upstream_strict.py',
    'source/cercano_google_strict/workspace_app.py',
}


def previous():
    raw = PREVIOUS.read_bytes()
    assert bundle.digest(raw) == PREVIOUS_EVIDENCE
    old = json.loads(raw)
    assert old['manifest_sha256'] == PREVIOUS_ANCHOR
    assert old['inventory_before'] == old['inventory_after']
    assert old['checkpoint'] == SOURCE17.commit
    return old


def compare(old, new):
    for key in ('upstream_archive_sha256', 'upstream_committed_files', 'patch_manifest_sha256',
                'runtime_tar_inventory', 'dependencies_tar_inventory', 'root_versions', 'tool_hashes'):
        assert old[key] == new[key], key
    before, after = old['inventory_after'], new['inventory_after']
    assert set(after) - set(before) == {'source/cercano_google_strict/policy_sheets_add.py'}
    assert not set(before) - set(after)
    assert {name for name in before.keys() | after.keys() if before.get(name) != after.get(name)} == MEMBER_DELTA
    assert new['policy']['text'] == SOURCE18.policy
    assert new['inventory_before'] == after
    assert new['status'] == 'PASS_DISCOVERY_ONLY'
    assert new['relocated'] != old['relocated']
    assert (new['snapshot'], new['checkpoint']) == (SOURCE18.name, SOURCE18.commit)
    assert new['manifest_sha256'] == ANCHOR


def main():
    assert not sys.flags.optimize and len(sys.argv) == 1 and Path.cwd() == REPO
    old = previous()
    for name, sha in old['tool_hashes'].items():
        assert bundle.digest((HERE / name).read_bytes()) == sha, name
    # An isolated CLI, not a new option or default on the historical entry point.
    # Override only the selector for this one fixed invocation; capture the
    # allocated evidence path without searching or modifying historical scratch.
    make_temp = real_bundle.tempfile.mkdtemp
    work = []

    def allocate(*args, **kwargs):
        location = make_temp(*args, **kwargs)
        if kwargs.get('prefix') == 'google-package-real-bundle-' + SOURCE18.name + '-':
            work.append(Path(location).resolve())
        return location

    def select(name):
        assert name == SOURCE18.name
        return SOURCE18

    with patch.object(real_bundle, 'select', select), patch.object(real_bundle.tempfile, 'mkdtemp', allocate):
        real_bundle.main(['--snapshot', SOURCE18.name])
    [output] = work
    new = json.loads((output / 'evidence.json').read_text())
    compare(old, new)
    (output / 'installed18-delta.json').write_text(json.dumps({
        'previous_evidence_sha256': PREVIOUS_EVIDENCE, 'previous_manifest_sha256': PREVIOUS_ANCHOR,
        'manifest_sha256': new['manifest_sha256'], 'changed_members': sorted(MEMBER_DELTA),
        'assembler_extension_sha256': bundle.digest(Path(__file__).read_bytes()),
    }, indent=2) + '\n')


if __name__ == '__main__':
    main()
