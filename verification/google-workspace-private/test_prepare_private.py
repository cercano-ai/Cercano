"""Synthetic, stdlib-only tests; no checkout or runner from the shared runtime."""

import fcntl
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

import prepare_private as wrapper


# Deliberately unusable defaults and entry point: success requires rebinding
# both globals before calling main, not launching the original entry point.
PREPARER = '''
from pathlib import Path
BASE = ROOT = Path('/unused')

def main():
    data = (BASE / 'sample').read_bytes()
    assert (ROOT / 'upstream').is_dir()
    target = ROOT / 'strict-copy'
    target.mkdir()
    (target / 'sample').write_bytes(data)
    (ROOT / 'upstream_strict_runner.py').write_bytes((ROOT / 'offline_runner.py').read_bytes())

if __name__ == '__main__':
    raise RuntimeError('must not execute default entry point')
'''


class PreparePrivateTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()
        self.stage = self.root / 'stage'
        self.runtime = self.stage / 'runtime'
        self.integration = self.root / 'integration'
        self.upstream = self.runtime / 'upstream'
        self.shared = self.root / 'shared'
        for directory in (self.stage, self.runtime, self.integration, self.upstream, self.shared):
            directory.mkdir(mode=0o700)
        self.runner = self.runtime / 'offline_runner.py'
        self.runner.write_text('synthetic runner\n')
        (self.integration / 'sample').write_text('synthetic source\n')
        (self.integration / 'upstream_prepare.py').write_text(PREPARER)
        self.sentinel = self.shared / 'sentinel'
        self.sentinel.write_text('preserve me')
        shared_patch = patch.object(wrapper, 'SHARED', self.shared)
        shared_patch.start()
        self.addCleanup(shared_patch.stop)

    def prepare(self, **changes):
        paths = dict(stage=self.stage, runtime=self.runtime, integration=self.integration,
                     upstream=self.upstream, offline_runner=self.runner)
        wrapper.prepare(**(paths | changes))

    def reject(self, pattern, error=ValueError, **changes):
        with patch.object(wrapper.runpy, 'run_path') as load:
            with self.assertRaisesRegex(error, pattern):
                self.prepare(**changes)
        load.assert_not_called()
        self.assertEqual(self.sentinel.read_text(), 'preserve me')

    def test_fresh_generation_and_repeat_refusal(self):
        self.prepare()
        sample = self.runtime / 'strict-copy/sample'
        output_runner = self.runtime / 'upstream_strict_runner.py'
        self.assertEqual(sample.read_text(), 'synthetic source\n')
        self.assertEqual(output_runner.read_bytes(), self.runner.read_bytes())
        self.reject('output must not already exist')
        self.assertEqual(sample.read_text(), 'synthetic source\n')
        self.assertEqual(output_runner.read_bytes(), self.runner.read_bytes())
        self.assertEqual(list(self.shared.iterdir()), [self.sentinel])

    def test_stage_can_itself_be_the_runtime(self):
        self.prepare(stage=self.runtime)
        self.assertTrue((self.runtime / 'upstream_strict_runner.py').is_file())

    def test_shared_stage_root_ancestor_descendant_and_alias(self):
        child = self.shared / 'child'
        child.mkdir(mode=0o700)
        for stage in (self.shared, self.root, child):
            with self.subTest(stage=stage):
                self.reject('overlaps the shared', stage=stage)
        alias = self.root / 'shared-alias'
        alias.symlink_to(self.shared, target_is_directory=True)
        self.reject('without aliases', stage=alias, runtime=alias)
        with patch.object(wrapper, 'SHARED', alias):
            self.reject('overlaps the shared', stage=self.shared, runtime=self.shared)

    def test_alternate_case_shared_root(self):
        alternate = self.shared.with_name(self.shared.name.upper())
        if not alternate.exists():
            self.skipTest('requires a case-insensitive filesystem')
        self.reject('overlaps the shared', stage=alternate)

    def test_outside_runtime_and_parent_traversal(self):
        sibling = self.stage.with_name('stage-sibling')
        sibling.mkdir(mode=0o700)
        self.reject('must be the stage or', runtime=sibling)
        self.reject('must be the stage or', runtime=self.shared)
        self.reject('without aliases', runtime=self.stage / '..' / sibling.name)
        self.assertEqual(list(sibling.iterdir()), [])

    def test_aliased_runtime_parent(self):
        alias = self.stage / 'alias'
        alias.symlink_to(self.root, target_is_directory=True)
        self.reject('without aliases', runtime=alias / 'shared')

    def test_unprivate_or_relative_root(self):
        self.reject('must be an absolute path', stage=Path('stage'))
        self.stage.chmod(0o755)
        self.reject('mode 0700')
        self.stage.chmod(0o700)
        self.runtime.chmod(0o750)
        self.reject('runtime.*mode 0700')

    def test_inputs_must_be_explicit_runtime_children_and_not_symlinks(self):
        self.reject('named inputs', upstream=self.shared)
        self.reject('named inputs', offline_runner=self.sentinel)
        self.runner.unlink()
        self.runner.symlink_to(self.sentinel)
        self.reject('without aliases')
        self.runner.unlink()
        self.runner.touch()
        self.upstream.rmdir()
        self.upstream.symlink_to(self.shared, target_is_directory=True)
        self.reject('without aliases')

    def test_either_existing_output_refuses_before_generating_anything(self):
        outside = self.root / 'must-not-be-created'
        for name in wrapper.OUTPUTS:
            output = self.runtime / name
            other = next(self.runtime / n for n in wrapper.OUTPUTS if n != name)
            for target in (outside, self.sentinel, self.runner):
                with self.subTest(name=name, symlink=target):
                    output.symlink_to(target)
                    self.reject('output must not already exist')
                    self.assertEqual(output.readlink(), target)
                    self.assertFalse(outside.exists())
                    self.assertFalse(other.exists())
                    output.unlink()
            os.link(self.sentinel, output)
            self.reject('output must not already exist')
            self.assertTrue(output.samefile(self.sentinel))
            self.assertFalse(other.exists())
            output.unlink()
            output.mkdir()
            self.reject('output must not already exist')
            self.assertTrue(output.is_dir())
            self.assertFalse(other.exists())
            output.rmdir()

    def test_runtime_locked_by_cooperating_preparation(self):
        # Use a separate open file description just as a second invocation would.
        fd = os.open(self.runtime, os.O_RDONLY | os.O_DIRECTORY)
        self.addCleanup(os.close, fd)
        fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        self.reject('', BlockingIOError)
        self.assertFalse((self.runtime / 'strict-copy').exists())


if __name__ == '__main__':
    unittest.main()
