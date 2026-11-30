"""Host-only checks; no target imports, installs, network or runtime writes."""
import ast
import importlib.util
from pathlib import Path
import sys
import unittest
from unittest.mock import patch
from dataclasses import FrozenInstanceError
import hashlib

sys.path.insert(0, str(Path(__file__).resolve().parent))
import real_bundle
import reviewed_snapshots as snapshots


class RealBundleTests(unittest.TestCase):
    def test_fixture_only_policy_has_five_static_tools(self):
        tree = ast.parse(real_bundle.POLICY)
        self.assertIn('NOT a default/product/release policy', ast.get_docstring(tree))
        call = tree.body[-1].value
        tools = ast.literal_eval(call.args[0])
        self.assertIsInstance(tools, tuple)
        self.assertEqual(len(set(tools)), 5)
        self.assertEqual(real_bundle.CHECKPOINT, 'fdc908353394')


    def test_snapshot_identity_and_closed_selection(self):
        self.assertIs(snapshots.select(), snapshots.ORIGINAL5)
        self.assertEqual(snapshots.select('source5b50eaccb8c2').commit,
                         '5b50eaccb8c2fa16ef03988cd2e07899d258f9e6')
        for name in ('source', '5b50eaccb8c2', 'e811fce9c1e4', 'HEAD', '', None):
            with self.assertRaises(ValueError):
                snapshots.select(name)
        with patch.object(snapshots, 'SNAPSHOTS', (snapshots.ORIGINAL5,) * 2):
            with self.assertRaises(ValueError):
                snapshots.select()
        with self.assertRaises(FrozenInstanceError):
            snapshots.SOURCE16.commit = 'HEAD'

    def test_drive_snapshot_adds_only_the_test_tool_and_adapter(self):
        with patch.object(Path, 'read_text', side_effect=AssertionError('mutable read')), \
             patch.object(Path, 'read_bytes', side_effect=AssertionError('mutable read')):
            selected = snapshots.select('sourcee811fce9c1e4')
        self.assertIs(selected, snapshots.SOURCE17)
        self.assertEqual(selected.commit, 'e811fce9c1e414858c6961558cede5c6ce738b72')
        tree = ast.parse(selected.policy)
        self.assertIn('NOT a default/product/release policy', ast.get_docstring(tree))
        tools = ast.literal_eval(tree.body[-1].value.args[0])
        old_tools = ast.literal_eval(ast.parse(snapshots.POLICY16).body[-1].value.args[0])
        self.assertEqual(tools, old_tools + ('gdrive.drive_tools.update_drive_file',))
        self.assertEqual(len(set(tools)), 17)
        self.assertEqual(selected.adapters, snapshots.SOURCE16.adapters + ('policy_drive_metadata.py',))
        with self.assertRaises(FrozenInstanceError):
            selected.policy = snapshots.POLICY16

    def test_cli_rejects_unreviewed_or_ambiguous_before_output(self):
        with patch.object(real_bundle.tempfile, 'mkdtemp', side_effect=AssertionError('output allocated')):
            with self.assertRaises(ValueError):
                real_bundle.main(['--snapshot', 'HEAD'])
            for args in (['--snapshot', 'original5', '--snapshot', 'source5b50eaccb8c2'],
                         ['--snap', 'original5'], ['--ref', 'HEAD'], ['--policy', 'anything']):
                with self.assertRaises(SystemExit), patch('sys.stderr'):
                    real_bundle.main(args)

    def test_literal_selection_without_mutable_source_or_environment(self):
        with patch.object(Path, 'read_text', side_effect=AssertionError('mutable read')), \
             patch.object(Path, 'read_bytes', side_effect=AssertionError('mutable read')), \
             patch.dict(real_bundle.os.environ, {'SNAPSHOT': 'HEAD', 'POLICY': 'unreviewed'}):
            selected = snapshots.select('source5b50eaccb8c2')
            tools = ast.literal_eval(ast.parse(selected.policy).body[-1].value.args[0])
            self.assertEqual(len(tools), 16)
            self.assertEqual(len(set(tools)), 16)
            self.assertEqual(len(selected.adapters), 8)
            self.assertIn('policy_single_operation.py', selected.adapters)
        tree = ast.parse(Path(snapshots.__file__).read_text())
        self.assertEqual([n.module for n in ast.walk(tree) if isinstance(n, ast.ImportFrom)], ['dataclasses'])
        self.assertFalse(any(isinstance(n, ast.Import) for n in ast.walk(tree)))

    def test_original_policy_and_blobs_reproducible(self):
        # Compare against immutable pre-change assembler, not a mutable descriptor.
        old = real_bundle.git('show', '5b50eaccb8c2:verification/google-workspace-package/real_bundle.py')
        assignments = {n.targets[0].id: n.value for n in ast.parse(old).body
                       if isinstance(n, ast.Assign) and isinstance(n.targets[0], ast.Name)}
        self.assertEqual(snapshots.ORIGINAL5.policy, ast.literal_eval(assignments['POLICY']))
        self.assertEqual(snapshots.ORIGINAL5.commit[:12], ast.literal_eval(assignments['CHECKPOINT']))
        for snapshot in snapshots.SNAPSHOTS:
            self.assertEqual(real_bundle.git('rev-parse', snapshot.commit+'^{commit}').decode().strip(), snapshot.commit)
            for name in snapshot.adapters + ('patches/upstream_strict.patch', 'patches/upstream_strict.json'):
                ref = snapshot.commit+':'+real_bundle.BASE+name
                data = real_bundle.git('show', ref)
                self.assertEqual(hashlib.sha1(b'blob '+str(len(data)).encode()+b'\0'+data).hexdigest(),
                                 real_bundle.git('rev-parse', ref).decode().strip())

    def test_profile_additions_are_owned_not_checkout(self):
        root = Path('/private/tmp/FIXTURE/bundle')
        profile = real_bundle.profile(root)
        self.assertIn('(literal "/private/tmp/FIXTURE/bundle")', profile)
        self.assertIn('(subpath "/private/tmp/FIXTURE/bundle/source")', profile)
        self.assertNotIn(str(Path.cwd()), profile)
        self.assertNotIn('/etc/apache2', profile)
        self.assertIn('(deny network*)', profile)
        self.assertIn('(deny file-write*)', profile)


if __name__ == '__main__':
    unittest.main()
