"""Synthetic artifacts only: never execute the fake interpreter or application."""
import io
from itertools import permutations
import json
from pathlib import Path
import shutil
import tarfile
import tempfile
import unittest
import bundle


class BundleTests(unittest.TestCase):
    def setUp(self):
        # Deliberately outside the shared prepared-runtime and inside owned tooling.
        self.temp = tempfile.TemporaryDirectory(prefix='synthetic-', dir=Path(__file__).parent)
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.output = self.root / 'installed'
        self.lock = {'schema': 1, 'python': bundle.PYTHON, 'upstream': bundle.UPSTREAM,
                     'platform': 'darwin-arm64', 'artifacts': {},
                     'distributions': [{'name': 'fake', 'version': '0', 'licenses': ['LICENSE']}]}
        self.artifacts = {
            'runtime': {'bin/python3.13': b'not a real interpreter', 'lib/python3.13/os.py': b'# fake'},
            'source': {'cercano_bundle_policy.py': b'POLICY = None # synthetic, not approved',
                       'core/tool_tiers.yaml': b'{}'},
            'dependencies': {'fake.py': b'# fake dependency'}}
        for name in ('__init__', 'workspace_app', 'private_launcher', 'private_admission', 'upstream_strict'):
            self.artifacts['source']['cercano_google_strict/' + name + '.py'] = b'# fixture'
        for role, files in self.artifacts.items():
            files['LICENSE'] = b'synthetic fixture only'
            path = self.root / (role + '.tar')
            with tarfile.open(path, 'w') as tf:
                for name, data in files.items():
                    info = tarfile.TarInfo(name)
                    info.size = len(data)
                    info.mode = 0o755 if name == 'bin/python3.13' else 0o644
                    tf.addfile(info, io.BytesIO(data))
            self.lock['artifacts'][role] = {'path': path.name, 'sha256': bundle.digest(path.read_bytes()),
                'files': {p: bundle.digest(d) for p, d in files.items()}, 'licenses': ['LICENSE'],
                'version': 'fixture', 'provenance': 'synthetic only'}
        self.lock_path = self.root / 'lock.json'
        self.save()

    def save(self):
        self.lock_path.write_text(json.dumps(self.lock))

    def build(self):
        return bundle.build(self.lock_path, self.output)

    def reorder_reviewed_archive(self, role, names, directories=()):
        """Change only tar order/ordinary directory markers; retain file inventory."""
        path = self.root / (role + '.tar')
        with tarfile.open(path, 'r') as tf:
            members = {item.name: (item, tf.extractfile(item).read() if item.isfile() else None)
                       for item in tf}
        for name in directories:
            info = tarfile.TarInfo(name)
            info.type = tarfile.DIRTYPE
            info.mode = 0o755
            members[name] = (info, None)
        self.assertEqual(set(names), set(members))
        with tarfile.open(path, 'w') as tf:
            for name in names:
                info, data = members[name]
                tf.addfile(info, io.BytesIO(data) if data is not None else None)
        self.lock['artifacts'][role]['sha256'] = bundle.digest(path.read_bytes())
        self.save()

    def test_build_independent_of_archive_member_order(self):
        policy = 'cercano_bundle_policy.py'
        source = list(self.artifacts['source'])
        originals = {role: (self.root / (role + '.tar')).read_bytes()
                     for role in self.artifacts}
        cases = [('license-first', ['LICENSE', policy], ()),
                 ('nested-first', ['core/tool_tiers.yaml', policy], ()),
                 ('directory-first', ['core', policy], ('core',)),
                 ('sorted', [], ()), ('reversed', [], ()), ('rotated', [], ())]
        for label, first, directories in cases:
            with self.subTest(order=label):
                for role, data in originals.items():
                    (self.root / (role + '.tar')).write_bytes(data)
                    self.lock['artifacts'][role]['sha256'] = bundle.digest(data)
                self.save()
                for role, files in self.artifacts.items():
                    names = list(files)
                    if label == 'sorted':
                        names.sort()
                    elif label == 'reversed':
                        names.reverse()
                    elif label == 'rotated':
                        names = names[1:] + names[:1]
                    elif role == 'source':
                        names = first + [name for name in source if name not in first]
                    self.reorder_reviewed_archive(role, names,
                                                  directories if role == 'source' else ())
                expected = self.build()
                bundle.verify(self.output, expected)
                shutil.rmtree(self.output)

    def test_mime_entry_order(self):
        import ast
        tree = ast.parse(bundle.ENTRY)
        calls = [n for n in tree.body if isinstance(n, ast.Expr) and isinstance(n.value, ast.Call)]
        verify_call = next(n.lineno for n in calls if isinstance(n.value.func, ast.Name) and n.value.func.id == 'verify')
        mime_call = next(n.lineno for n in calls if isinstance(n.value.func, ast.Name) and n.value.func.id == 'initialize_mime')
        policy_import = next(n.lineno for n in tree.body if isinstance(n, ast.ImportFrom) and n.module == 'cercano_bundle_policy')
        app_import = next(n.lineno for n in tree.body if isinstance(n, ast.ImportFrom) and n.module == 'cercano_google_strict.workspace_app')
        self.assertLess(verify_call, mime_call)
        self.assertLess(mime_call, policy_import)
        self.assertLess(policy_import, app_import)

    def test_cold_mime_fixture_and_warm_rejection(self):
        import subprocess
        import sys
        fixture = self.root / 'mime.types'
        fixture.write_text('application/x-host-json json\n')
        code = '''import sys, mimetypes
sys.path.insert(0, sys.argv[1])
import bundle
assert not mimetypes.inited and mimetypes._db is None
mimetypes.knownfiles = [sys.argv[2]]
def audit(event, args):
    if event == 'open' and args[0] == sys.argv[2]:
        raise AssertionError('fixture MIME read')
sys.addaudithook(audit)
bundle.initialize_mime()
assert mimetypes.knownfiles == []
assert mimetypes.guess_type('x.json') == ('application/json', None)
mimetypes.add_type('text/markdown', '.md')
assert mimetypes.guess_type('x.md') == ('text/markdown', None)
try:
    bundle.initialize_mime()
except RuntimeError as e:
    assert 'cold registry' in str(e)
else:
    raise AssertionError('warm registry accepted')
'''
        p = subprocess.run([sys.executable, '-I', '-S', '-B', '-c', code,
                            str(Path(bundle.__file__).parent), str(fixture)], capture_output=True, text=True)
        self.assertEqual(p.returncode, 0, p.stderr)

    def test_build_verify_and_relocation(self):
        expected = self.build()
        relocated = self.root / 'space in relocated bundle'
        self.output.rename(relocated)
        # Remove ALL source inputs; verifier cannot rediscover them.
        for artifact in self.root.glob('*.tar'):
            artifact.unlink()
        self.lock_path.unlink()
        manifest = bundle.verify(relocated, expected)
        self.assertEqual(manifest['python'], '3.13.9')
        self.assertNotIn(str(self.root), (relocated / 'launch').read_text())
        self.assertIn('cercano_bundle_policy', (relocated / 'entry.py').read_text())

    def test_corruption_missing_extra_mode(self):
        self.build()
        path = self.output / 'source/core/tool_tiers.yaml'
        original = path.read_bytes()
        for operation in ('corrupt', 'missing', 'extra', 'mode'):
            with self.subTest(operation=operation):
                path.write_bytes(original)
                path.chmod(0o644)
                extra = self.output / 'unexpected'
                if extra.exists(): extra.unlink()
                if operation == 'corrupt': path.write_bytes(b'changed')
                if operation == 'missing': path.unlink()
                if operation == 'extra': extra.write_bytes(b'extra')
                if operation == 'mode': path.chmod(0o755)
                with self.assertRaises(ValueError): bundle.verify(self.output)

    def test_manifest_anchor(self):
        expected = self.build()
        path = self.output / bundle.MANIFEST
        path.write_text(path.read_text() + ' ')
        with self.assertRaises(ValueError): bundle.verify(self.output, expected)

    def test_dirty_input_digest_and_inventory(self):
        self.lock['artifacts']['source']['files']['extra.py'] = '0' * 64
        self.save()
        with self.assertRaises(ValueError): self.build()
        self.assertFalse(self.output.exists())
        self.lock['artifacts']['source']['sha256'] = '0' * 64
        self.save()
        with self.assertRaises(ValueError): self.build()

    def test_missing_input(self):
        (self.root / 'runtime.tar').unlink()
        with self.assertRaises(FileNotFoundError): self.build()
        self.assertFalse(self.output.exists())

    def test_wrong_pin_and_missing_policy(self):
        self.lock['python'] = '3.13.8'
        self.save()
        with self.assertRaises(ValueError): self.build()
        self.lock['python'] = bundle.PYTHON
        del self.lock['artifacts']['source']['files']['cercano_bundle_policy.py']
        self.save()
        with self.assertRaises(ValueError): self.build()

    def test_no_overwrite(self):
        self.build()
        with self.assertRaises(ValueError): self.build()

    def test_links_in_bundle_and_input(self):
        self.build()
        (self.output / 'alias').symlink_to(self.output / 'entry.py')
        with self.assertRaises(ValueError): bundle.verify(self.output)
        alias = self.root / 'alias.tar'
        alias.symlink_to(self.root / 'runtime.tar')
        with self.assertRaises(ValueError): bundle.regular(alias)

    def test_archive_rejections(self):
        for name, kind in [('../escape', tarfile.REGTYPE), ('/absolute', tarfile.REGTYPE),
                           ('a\\b', tarfile.REGTYPE), ('a', tarfile.SYMTYPE),
                           ('a', tarfile.LNKTYPE), ('a', tarfile.FIFOTYPE),
                           ('__pycache__/x.pyc', tarfile.REGTYPE), ('x.pth', tarfile.REGTYPE),
                           ('pyvenv.cfg', tarfile.REGTYPE)]:
            with self.subTest(name=name, kind=kind):
                stream = io.BytesIO()
                with tarfile.open(fileobj=stream, mode='w') as tf:
                    info = tarfile.TarInfo(name)
                    info.type = kind
                    info.linkname = '../escape'
                    tf.addfile(info)
                with self.assertRaises(ValueError): bundle.archive(stream.getvalue())

    def add_reviewed_member(self, role, name, kind=tarfile.REGTYPE):
        """Update archive AND lock: rejection must not just be a stale digest."""
        path = self.root / (role + '.tar')
        data = b'# synthetic, never executed'
        with tarfile.open(path, 'a') as tf:
            info = tarfile.TarInfo(name)
            info.type = kind
            info.size = len(data) if kind == tarfile.REGTYPE else 0
            tf.addfile(info, io.BytesIO(data) if info.size else None)
        item = self.lock['artifacts'][role]
        item['sha256'] = bundle.digest(path.read_bytes())
        if kind == tarfile.REGTYPE:
            item['files'][name] = bundle.digest(data)
        self.save()

    def test_policy_shadowing_rejected_with_reviewed_inventory(self):
        cases = [('source', 'cercano_bundle_policy/__init__.py'),
                 ('source', 'cercano_bundle_policy'),
                 ('source', 'Cercano_Bundle_Policy.py'),
                 ('source', 'cercano_bundle_policy.cpython-313-darwin.so'),
                 ('dependencies', 'cercano_bundle_policy.py'),
                 ('dependencies', 'cercano_bundle_policy/__init__.py'),
                 ('runtime', 'lib/python3.13/cercano_bundle_policy.py')]
        for role, name in cases:
            with self.subTest(role=role, name=name):
                # Restore each archive and lock after each rejected candidate.
                archive_path = self.root / (role + '.tar')
                original = archive_path.read_bytes()
                original_item = dict(self.lock['artifacts'][role])
                original_item['files'] = dict(original_item['files'])
                kind = tarfile.DIRTYPE if name == 'cercano_bundle_policy' else tarfile.REGTYPE
                self.add_reviewed_member(role, name, kind)
                with self.assertRaisesRegex(ValueError, 'ambiguous/shadowing policy'):
                    self.build()
                self.assertFalse(self.output.exists())
                archive_path.write_bytes(original)
                self.lock['artifacts'][role] = original_item
                self.save()

    def test_policy_alternatives_rejected_in_every_member_order(self):
        alternatives = [('cercano_bundle_policy', tarfile.DIRTYPE),
                        ('nested/Cercano_Bundle_Policy', tarfile.DIRTYPE),
                        ('cercano_bundle_policy/__init__.py', tarfile.REGTYPE),
                        ('Cercano_Bundle_Policy.py', tarfile.REGTYPE),
                        ('cercano_bundle_policy.abi3.so', tarfile.REGTYPE),
                        ('nested/cercano_bundle_policy.py', tarfile.REGTYPE)]
        for role in ('source', 'runtime', 'dependencies'):
            candidates = alternatives + ([] if role == 'source' else
                                        [('cercano_bundle_policy.py', tarfile.REGTYPE)])
            for name, kind in candidates:
                for order in permutations([(name, kind), ('LICENSE', tarfile.REGTYPE),
                                           ('ordinary', tarfile.DIRTYPE)]):
                    with self.subTest(role=role, candidate=name, order=order):
                        stream = io.BytesIO()
                        with tarfile.open(fileobj=stream, mode='w') as tf:
                            for member, member_kind in order:
                                info = tarfile.TarInfo(member)
                                info.type = member_kind
                                tf.addfile(info)
                        with self.assertRaisesRegex(ValueError, 'ambiguous/shadowing policy'):
                            bundle.archive(stream.getvalue(), role + '/')

    def test_nested_startup_artifacts_rejected(self):
        names = ['nested/pyvenv.cfg', 'lib/python3.13/pyvenv.cfg',
                 'nested/PYVENV.CFG', 'sitecustomize.py',
                 'nested/usercustomize.py', 'nested/sitecustomize/__init__.py',
                 'nested/usercustomize.abi3.so', 'nested/X.PTH', 'nested/x.pyo']
        for role in ('runtime', 'source', 'dependencies'):
            for name in names:
                with self.subTest(role=role, name=name):
                    path = self.root / (role + '.tar')
                    original = path.read_bytes()
                    item = dict(self.lock['artifacts'][role])
                    item['files'] = dict(item['files'])
                    self.add_reviewed_member(role, name)
                    with self.assertRaisesRegex(ValueError, 'dirty/ambient'):
                        self.build()
                    self.assertFalse(self.output.exists())
                    path.write_bytes(original)
                    self.lock['artifacts'][role] = item
                    self.save()

    def test_installed_semantic_exclusions_even_with_rewritten_manifest(self):
        self.build()
        manifest_path = self.output / bundle.MANIFEST
        original = manifest_path.read_bytes()
        for name in ['source/cercano_bundle_policy/__init__.py',
                     'dependencies/cercano_bundle_policy.py',
                     'runtime/nested/pyvenv.cfg', 'source/sitecustomize.py']:
            with self.subTest(name=name):
                path = self.output / name
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(b'# synthetic')
                path.chmod(0o644)
                manifest = bundle.decode(original)
                manifest['members'][name] = {'sha256': bundle.digest(path.read_bytes()), 'mode': 0o644}
                manifest_path.write_text(json.dumps(manifest))
                with self.assertRaisesRegex(ValueError, 'dirty/ambient|ambiguous/shadowing'):
                    bundle.verify(self.output)
                path.unlink()
                if path.parent.name in ('cercano_bundle_policy', 'nested'):
                    path.parent.rmdir()
                manifest_path.write_bytes(original)
        # Even empty reserved directories are excluded (ordinary ones aren't inventoried).
        for name in ('source/cercano_bundle_policy', 'runtime/nested/pyvenv.cfg',
                     'dependencies/usercustomize'):
            path = self.output / name
            path.mkdir(parents=True)
            with self.assertRaises(ValueError):
                bundle.verify(self.output)
            path.rmdir()

    def test_self_check_is_not_policy_authentication(self):
        expected = self.build()
        policy = self.output / 'source/cercano_bundle_policy.py'
        policy.write_bytes(b'POLICY = "unapproved synthetic replacement"')
        manifest_path = self.output / bundle.MANIFEST
        manifest = bundle.decode(manifest_path.read_bytes())
        manifest['members']['source/cercano_bundle_policy.py']['sha256'] = bundle.digest(policy.read_bytes())
        manifest_path.write_text(json.dumps(manifest))
        # Consistent attacker-rewritten inventories are not a trust root.
        bundle.verify(self.output)
        with self.assertRaisesRegex(ValueError, 'manifest digest mismatch'):
            bundle.verify(self.output, expected)

    def test_fixed_policy_origin_without_execution(self):
        from importlib.machinery import PathFinder
        self.build()
        spec = PathFinder.find_spec('cercano_bundle_policy',
                                    [str(self.output / 'source'), str(self.output / 'dependencies')])
        self.assertEqual(spec.origin, str(self.output / 'source/cercano_bundle_policy.py'))
        self.assertIsNone(spec.submodule_search_locations)

    def test_duplicate_members_and_json_keys(self):
        stream = io.BytesIO()
        with tarfile.open(fileobj=stream, mode='w') as tf:
            tf.addfile(tarfile.TarInfo('a'))
            tf.addfile(tarfile.TarInfo('A'))
        with self.assertRaises(ValueError): bundle.archive(stream.getvalue())
        with self.assertRaises(ValueError): bundle.decode('{"schema":1,"schema":2}')


if __name__ == '__main__':
    unittest.main()
