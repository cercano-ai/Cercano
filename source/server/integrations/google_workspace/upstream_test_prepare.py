"""Offline preparation regressions; run with Python AND Python -O. No git writes."""
import hashlib
import io
from pathlib import Path
import subprocess
import tarfile
import tempfile
import unittest
from unittest.mock import patch

import upstream_prepare as p


class PreparationTests(unittest.TestCase):
    def manifest(self):
        return {'sha': p.SHA, 'files': {}}

    def test_fake_source_rejected_before_destination_changes(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            original = root / 'upstream'
            original.mkdir()
            (original / 'injected.py').write_text('raise RuntimeError("injected import")')
            target = root / 'strict-copy'
            target.mkdir()
            (target / 'sentinel').write_text('preserve')
            with patch.object(p, 'ROOT', root), self.assertRaises((RuntimeError, subprocess.CalledProcessError)):
                p.main()
            self.assertEqual((target / 'sentinel').read_text(), 'preserve')
            self.assertFalse((target / 'injected.py').exists())

    def test_prepares_suites_preserving_runner_guard(self):
        suites = ('upstream_test_strict.py', 'upstream_test_invocation_core.py',
                  'upstream_test_tasks_create.py', 'upstream_test_tasks_create_mcp.py',
                  'upstream_test_toolset.py', 'upstream_test_seven_app.py',
                  'upstream_test_drive_metadata.py', 'upstream_test_sheets_add.py',
                  'upstream_test_get_task.py', 'upstream_test_gmail_draft.py',
                  'upstream_test_get_events.py', 'upstream_test_sheets_read.py',
                  'upstream_test_list_tasks.py', 'upstream_test_tasks_item.py')
        runner = (p.ROOT / 'offline_runner.py').read_text()
        expected = runner.replace('ROOT / "upstream"', 'ROOT / "strict-copy"').replace(
            '"tests/auth/test_external_oauth_provider.py"',
            ', '.join(f'"{name}"' for name in suites))
        self.assertNotEqual(expected, runner)
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            (root / 'offline_runner.py').write_text(runner)
            result = subprocess.CompletedProcess([], 0, '', '')
            with patch.object(p, 'ROOT', root), \
                    patch.object(p, 'pinned_source', return_value={}), \
                    patch.object(p.subprocess, 'run', return_value=result) as apply:
                p.main()
            self.assertEqual([Path(call.args[0][-1]).name for call in apply.call_args_list],
                             ['upstream_strict.patch', 'gmail_draft.patch', 'calendar_events.patch', 'sheets_read.patch',
                              'tasks_page.patch'])
            for name in suites:
                self.assertEqual((root / 'strict-copy' / name).read_bytes(),
                                 (p.BASE / name).read_bytes())
            self.assertEqual((root / 'strict-copy/cercano_google_strict/policy_tasks_calendar.py').read_bytes(),
                             (p.BASE / 'policy_tasks_calendar.py').read_bytes())
            self.assertEqual((root / 'strict-copy/cercano_google_strict/policy_single_operation.py').read_bytes(),
                             (p.BASE / 'policy_single_operation.py').read_bytes())
            self.assertEqual((root / 'strict-copy/cercano_google_strict/policy_sheets_add.py').read_bytes(),
                             (p.BASE / 'policy_sheets_add.py').read_bytes())
            self.assertEqual((root / 'strict-copy/cercano_google_strict/policy_gmail_draft.py').read_bytes(),
                             (p.BASE / 'policy_gmail_draft.py').read_bytes())
            self.assertEqual((root / 'strict-copy/cercano_google_strict/policy_calendar_events.py').read_bytes(),
                             (p.BASE / 'policy_calendar_events.py').read_bytes())
            self.assertEqual((root / 'strict-copy/cercano_google_strict/policy_sheets_read.py').read_bytes(),
                             (p.BASE / 'policy_sheets_read.py').read_bytes())
            self.assertEqual((root / 'strict-copy/cercano_google_strict/policy_tasks_page.py').read_bytes(),
                             (p.BASE / 'policy_tasks_page.py').read_bytes())
            self.assertEqual((root / 'upstream_strict_runner.py').read_text(), expected)

    def test_offline_runner_pin_before_destination_changes(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            (root / 'offline_runner.py').write_text('modified audit guard')
            target = root / 'strict-copy'
            target.mkdir()
            (target / 'sentinel').touch()
            with patch.object(p, 'ROOT', root), patch.object(p, 'pinned_source', return_value={}):
                with self.assertRaisesRegex(RuntimeError, 'audit runner pin mismatch'):
                    p.main()
            self.assertTrue((target / 'sentinel').is_file())

    def test_manifest_guard(self):
        with self.assertRaises(RuntimeError):
            p.pinned_source(Path('absent'), {'sha': 'wrong'})

    def fake_git(self, *, head=None, dirty=False, extra=False, ignored=False,
                 injected=False, mode='100644'):
        data = b'pinned source\n'
        digest = hashlib.sha1(b'blob ' + str(len(data)).encode() + b'\0' + data).hexdigest()
        buffer = io.BytesIO()
        with tarfile.open(fileobj=buffer, mode='w') as archive:
            content = b'import injected\n' if injected else data
            info = tarfile.TarInfo('sample.py')
            info.size = len(content)
            archive.addfile(info, io.BytesIO(content))
        def run(command, **kwargs):
            args = command[3:]
            if args[0] == 'rev-parse':
                output = (head or p.SHA).encode() + b'\n'
            elif args[0] == 'diff':
                if dirty:
                    raise subprocess.CalledProcessError(1, command)
                output = b''
            elif args[0] == 'ls-files':
                output = b'injected.py\0' if (ignored if '--ignored' in args else extra) else b''
            elif args[0] == 'ls-tree':
                output = f'{mode} blob {digest}\tsample.py'.encode() + b'\0'
            elif args[0] == 'archive':
                output = buffer.getvalue()
            else:
                raise AssertionError(command)
            return subprocess.CompletedProcess(command, 0, output, b'')
        return run

    def test_complete_export_and_rejections(self):
        for options in ({}, {'head': 'wrong'}, {'dirty': True}, {'extra': True},
                        {'ignored': True}, {'injected': True}, {'mode': '120000'}):
            with self.subTest(options=options), patch.object(p.subprocess, 'run', self.fake_git(**options)):
                if options:
                    with self.assertRaises((RuntimeError, subprocess.CalledProcessError)):
                        p.pinned_source(Path('fake-source'), self.manifest())
                else:
                    self.assertEqual(p.pinned_source(Path('fake-source'), self.manifest()),
                                     {'sample.py': b'pinned source\n'})

    def test_target_digest_guard(self):
        manifest = self.manifest()
        manifest['files'] = {'sample.py': 'wrong'}
        with patch.object(p.subprocess, 'run', self.fake_git()), self.assertRaises(RuntimeError):
            p.pinned_source(Path('fake-source'), manifest)


if __name__ == '__main__':
    unittest.main()
