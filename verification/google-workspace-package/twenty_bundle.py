"""Explicit installed20 assembly; historical entry points and anchors are unchanged."""
import ast
import json
from pathlib import Path
import subprocess
import sys
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parent))
import bundle
import real_bundle
from nineteen_bundle import ANCHOR as ANCHOR19, HERE, REPO, SOURCE19, INSPECTION, compare as compare19, previous, verify_helpers
from reviewed_snapshots import Snapshot

SOURCE20 = Snapshot(
    'sourcec52dea4a5b3f', 'c52dea4a5b3f6c08fc69d1e64e529fe574b66078',
    SOURCE19.policy.removesuffix('))\n').replace('nineteen-tuple', 'twenty-tuple')
    + "    'gmail.gmail_tools.draft_gmail_message',\n))\n",
    SOURCE19.adapters + ('policy_gmail_draft.py',),
)
BASELINE = REPO / 'scratch/google-package-real-bundle-source39f4d918e1c1-19z5u_n5/evidence.json'
BASELINE_SHA = '86e4113bf835e2d9c46e772648eacbf7a8f1c1c5e3493a2d168ec4de69fb15c3'
ANCHOR = 'f3e59082a81f486b2e7fd946ef086837b7b963ed5ad4cebf475f34b6cc746fa3'
PATCH = 'patches/gmail_draft.patch'
PATCH_TARGETS = ('core/utils.py', 'gmail/gmail_tools.py')
ADAPTER = 'source/cercano_google_strict/'
ADDED = {ADAPTER + 'policy_gmail_draft.py'}
CHANGED = {bundle.MANIFEST, 'source/cercano_bundle_policy.py', ADAPTER + 'upstream_strict.py',
           ADAPTER + 'workspace_app.py', *('source/' + n for n in PATCH_TARGETS)}


def pinned(name):
    return real_bundle.git('show', f'{SOURCE20.commit}:{real_bundle.BASE}{name}', cwd=REPO)


def baseline():
    raw = BASELINE.read_bytes()
    assert bundle.digest(raw) == BASELINE_SHA
    e = json.loads(raw)
    compare19(previous(), e)
    assert e['manifest_sha256'] == ANCHOR19
    assert bundle.digest(real_bundle.ACCEPTED.read_bytes()) == INSPECTION
    for name, sha in e['tool_hashes'].items():
        assert bundle.digest((HERE / name).read_bytes()) == sha, name
    verify_helpers('audit.py', 'private_socket_controls.py', 'controls.py', 'descriptor_controls.py',
                   'network_probe.py', 'reviewed_snapshots.py')
    for name in ('nineteen_bundle.py', 'nineteen_host.py'):
        assert (HERE / name).read_bytes() == real_bundle.git(
            'show', f'd5cf2351:verification/google-workspace-package/{name}', cwd=REPO), name
    return e


def tuples(policy):
    return ast.literal_eval(ast.parse(policy).body[-1].value.args[0])


def compare(old, new):
    for key in ('upstream_archive_sha256', 'upstream_committed_files', 'patch_manifest_sha256',
                'patch_sha256', 'patched_files', 'runtime_tar_inventory', 'dependencies_tar_inventory',
                'root_versions'):
        assert old[key] == new[key], key
    before, after = old['inventory_after'], new['inventory_after']
    assert set(after) - set(before) == ADDED and not set(before) - set(after)
    assert {n for n in before if before[n] != after[n]} == CHANGED
    assert all(before[n]['mode'] == after[n]['mode'] for n in CHANGED)
    assert new['policy']['text'] == SOURCE20.policy
    assert tuples(SOURCE20.policy) == (*tuples(SOURCE19.policy), 'gmail.gmail_tools.draft_gmail_message')
    assert new['inventory_before'] == after and new['status'] == 'PASS_DISCOVERY_ONLY'
    assert (new['snapshot'], new['checkpoint']) == (SOURCE20.name, SOURCE20.commit)
    assert new['manifest_sha256'] == ANCHOR, new['manifest_sha256']


def verify_installed(root, e):
    bundle.verify(root, ANCHOR)
    assert bundle.scan(root) == e['inventory_before'] == e['inventory_after']
    assert (root / 'source/cercano_bundle_policy.py').read_bytes() == SOURCE20.policy.encode()
    for name in SOURCE20.adapters:
        raw = pinned(name)
        assert (root / ADAPTER / name).read_bytes() == raw and e['adapters'][name] == bundle.digest(raw), name


def main():
    assert not sys.flags.optimize and len(sys.argv) == 1 and Path.cwd() == REPO
    old = baseline()
    # Execute only the reviewed historical assembler, with two narrowly scoped
    # fixture-only changes: apply the follow-on patch and relocate into scratch.
    text = (HERE / 'real_bundle.py').read_text()
    from nineteen_host import replace
    text = replace(text, "dir='/private/tmp'", "dir=work")
    text = replace(text, 'assert not relocated.is_relative_to(Path.cwd().resolve())',
                   'assert not relocated.is_relative_to(work/\'export\')')
    namespace = dict(vars(real_bundle))
    exec(compile(text, str(HERE / 'real_bundle.py'), 'exec'), namespace)
    work = []
    patch_proof = {}

    def pack(tree, path):
        if tree.name == 'source':
            output = path.parent
            work.append(output)
            # Hash-pin the preimages to installed19, apply the committed patch
            # strictly, and reject any other changed member before packaging.
            before = {n.removeprefix('source/'): r for n, r in bundle.scan(tree.parent).items() }
            for n in PATCH_TARGETS:
                assert before[n] == old['inventory_after']['source/' + n], n
            raw = pinned(PATCH)
            patch_path = output / 'gmail_draft.patch'
            real_bundle.write(patch_path, raw)
            cmd = ['/usr/bin/patch', '--batch', '--forward', '--fuzz=0', '-p1', '-i', str(patch_path)]
            p = subprocess.run(cmd, cwd=tree, capture_output=True, text=True, check=True)
            assert not any(term in (p.stdout + p.stderr).lower() for term in ('offset', 'fuzz', 'reversed'))
            after = {n.removeprefix('source/'): r for n, r in bundle.scan(tree.parent).items()}
            assert set(before) == set(after)
            assert {n for n in before if before[n] != after[n]} == set(PATCH_TARGETS)
            patch_proof.update(git_blob=real_bundle.git('rev-parse', f'{SOURCE20.commit}:{real_bundle.BASE}{PATCH}').decode().strip(),
                               sha256=bundle.digest(raw), command=cmd, stdout=p.stdout, stderr=p.stderr,
                               preimages={n: before[n] for n in PATCH_TARGETS},
                               postimages={n: after[n] for n in PATCH_TARGETS})
        return real_bundle.pack(tree, path)

    def select(name):
        assert name == SOURCE20.name
        return SOURCE20

    with patch.dict(namespace, pack=pack, select=select):
        namespace['main'](['--snapshot', SOURCE20.name])
    [output] = work
    e = json.loads((output / 'evidence.json').read_text())
    compare(old, e)
    verify_installed(Path(e['relocated']), e)
    (output / 'installed20-delta.json').write_text(json.dumps({
        'baseline_evidence_sha256': BASELINE_SHA, 'baseline_manifest_sha256': ANCHOR19,
        'manifest_sha256': ANCHOR, 'added': sorted(ADDED), 'changed': sorted(CHANGED),
        'assembler_sha256': bundle.digest(Path(__file__).read_bytes()), 'draft_patch': patch_proof,
    }, indent=2) + '\n')
    print('PASS installed20 source and manifest delta')


if __name__ == '__main__':
    main()
