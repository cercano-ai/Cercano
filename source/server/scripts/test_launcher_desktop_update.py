#!/usr/bin/env python3
"""Desktop Restart with Update launcher mode: mocked, bounded, no live launch.

All state lives in private temp directories. Publisher and development-launch
are mocked at progress_check_output; os.execve, provisioning and upgrade are
patched to fail loudly so desktop mode can never reach them.
"""
import contextlib
import hashlib
import importlib.util
import io
import json
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

SCRIPT = Path(__file__).with_name('cercano-launcher.py')
spec = importlib.util.spec_from_file_location('launcher_desktop', SCRIPT)
launcher = importlib.util.module_from_spec(spec)
spec.loader.exec_module(launcher)

GEN = 'a' * 64
OTHER = 'b' * 64


class Forbidden(AssertionError):
    pass


def forbidden(name):
    def fail(*args, **kwargs):
        raise Forbidden(name + ' must not be reached in desktop mode')
    return fail


class DesktopUpdate(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        root = Path(self.tmp.name).resolve()
        self.root = root
        self.repo = root / 'repo'
        self.repo.mkdir()
        self.state = root / 'state'
        self.runtime = Path(tempfile.mkdtemp(prefix='cd-', dir='/tmp')).resolve()
        self.addCleanup(os.rmdir, self.runtime)
        self.calls = []
        self.selection_overrides = {}
        self.selection_path_override = None

    def prepare_state(self, compatible=True):
        state = self.state
        state.mkdir(mode=0o700)
        for name in ('selections', 'launch-operations'):
            (state / name).mkdir(mode=0o700)
        (state / 'config.yaml').write_text('{}')
        (state / 'config.yaml').chmod(0o600)
        with contextlib.closing(sqlite3.connect(state / 'conversations.db')) as db, db:
            if compatible:
                db.execute('create table coexistence_metadata(singleton, contract, schema_version)')
                db.execute("insert into coexistence_metadata values (1, 'cercano-development-owned-v2', 2)")
                db.execute('pragma user_version=2')
            else:
                db.execute('create table conversations(id, title, project_dir, model, started_at, last_turn_at)')
                db.execute('create table turns(id, conversation_id, role, content, created_at)')
        (state / 'conversations.db').chmod(0o600)

    def make_generation(self, name):
        gen = self.state / 'generations' / name
        gen.mkdir(parents=True, exist_ok=True)
        binaries = {}
        for binary in ('cercano', 'cercano-cli'):
            path = gen / binary
            path.write_text('#!/bin/sh\nexit 99\n')
            path.chmod(0o755)
            binaries[binary] = {'sha256': hashlib.sha256(path.read_bytes()).hexdigest(), 'size': path.stat().st_size}
        (gen / 'manifest.json').write_text(json.dumps({'schema': 1, 'generation': name, 'build_id': 'fake', 'binaries': binaries}))
        return gen

    def fake_check_output(self, argv, **kwargs):
        self.calls.append(list(argv))
        if argv[1:2] and argv[1].endswith('publish-dev-generation.py'):
            assert argv[2] == 'publish-current'
            assert kwargs['env']['CERCANO_DISABLE_CREDENTIALS'] == '1'
            self.make_generation(OTHER)
            return str(self.make_generation(GEN)) + '\n'
        assert argv[1] == 'development-launch', argv
        operation = 'op1'
        selection = {
            'LaunchOperation': operation,
            'OperationFile': str(self.state / 'launch-operations' / (operation + '.json')),
            'ConfigAuthority': str(self.state / 'config.yaml'),
            'Endpoint': '127.0.0.1:1', 'TokenFile': '/nonexistent', 'Identity': {},
            'Conversation': 'c1', 'Epoch': 'e1',
            'Generation': str(self.state / 'generations' / GEN),
        }
        selection.update(self.selection_overrides)
        selection = {k: v for k, v in selection.items() if v is not None}
        path = self.selection_path_override or self.state / 'selections' / 'c1.json'
        path.write_text(json.dumps(selection))
        path.chmod(0o600)
        return str(path) + '\n'

    def run_launcher(self, argv, extra_env=None, allow_prepare=False):
        env = {
            'HOME': str(self.root), 'TMPDIR': str(self.root),
            'CERCANO_DEVELOPMENT_STATE': str(self.state),
            'CERCANO_RUNTIME_ROOT': str(self.runtime),
            'PATH': os.environ.get('PATH', ''),
        }
        env.update(extra_env or {})
        stdout, stderr = io.StringIO(), io.StringIO()
        error = None
        with patch.dict(os.environ, env, clear=True), \
                patch.object(sys, 'argv', [str(SCRIPT), *argv]), \
                patch.object(launcher, 'progress_check_output', side_effect=self.fake_check_output), \
                patch.object(launcher.os, 'execve', side_effect=forbidden('os.execve')) as execve, \
                patch.object(launcher, 'prepare_if_absent', side_effect=(lambda *a: None) if allow_prepare else forbidden('prepare_if_absent')) as prepare, \
                patch.object(launcher, 'confirmed_upgrade', side_effect=forbidden('confirmed_upgrade')), \
                patch.object(launcher.subprocess, 'run', side_effect=forbidden('subprocess.run')), \
                contextlib.redirect_stdout(stdout), contextlib.redirect_stderr(stderr):
            try:
                launcher.main()
            except (OSError, ValueError, KeyError, Forbidden) as caught:
                error = caught
        self.execve = execve
        self.prepare = prepare
        return stdout.getvalue(), stderr.getvalue(), error

    def desktop(self, **kwargs):
        return self.run_launcher(['--repo', str(self.repo), '--desktop-update'], **kwargs)

    def assert_refused(self, stdout, error, fragment):
        self.assertIsNotNone(error, 'expected refusal')
        self.assertNotIsInstance(error, Forbidden)
        self.assertIn(fragment, str(error))
        self.assertEqual(stdout, '')

    def test_success_outputs_only_absolute_selection_and_never_execs(self):
        self.prepare_state()
        stdout, stderr, error = self.desktop()
        self.assertIsNone(error, error)
        expected = self.state / 'selections' / 'c1.json'
        self.assertEqual(stdout, str(expected) + '\n')
        self.assertTrue(Path(stdout.strip()).is_absolute())
        self.execve.assert_not_called()
        self.assertIn('[cercano] ', stderr)
        publish, launch = self.calls
        self.assertEqual(publish[2:], ['publish-current', '--repo', str(self.repo), '--sign', '--root', str(self.state / 'generations')])
        self.assertEqual(launch[0], str(self.state / 'generations' / GEN / 'cercano'))
        self.assertEqual(launch[1:], ['development-launch', '--state', str(self.state),
                                      '--generation', str(self.state / 'generations' / GEN),
                                      '--runtime-root', str(self.runtime),
                                      '--config-authority', str(self.state / 'config.yaml')])
        self.assertNotIn('--launch-handoff', launch)

    def test_absent_state_refused_without_provisioning_or_build(self):
        stdout, _, error = self.desktop()
        self.assert_refused(stdout, error, 'prepared state')
        self.assertFalse(self.state.exists())
        self.assertEqual(self.calls, [])

    def test_absent_state_refused_with_explicit_authority(self):
        stdout, _, error = self.desktop(extra_env={'CERCANO_DEVELOPMENT_CONFIG_AUTHORITY': str(self.state / 'config.yaml')})
        self.assert_refused(stdout, error, 'prepared state')
        self.assertEqual(self.calls, [])

    def test_incompatible_store_refused_without_upgrade_or_build(self):
        self.prepare_state(compatible=False)
        stdout, _, error = self.desktop()
        self.assert_refused(stdout, error, 'compatible store')
        self.assertEqual(self.calls, [])

    def test_fixture_selection_refused(self):
        self.prepare_state()
        self.selection_overrides = {'Fixture': True}
        stdout, _, error = self.desktop()
        self.assert_refused(stdout, error, 'fixture')

    def test_nonboolean_fixture_refused(self):
        self.prepare_state()
        self.selection_overrides = {'Fixture': 'false'}
        stdout, _, error = self.desktop()
        self.assert_refused(stdout, error, 'fixture')

    def test_authority_mismatch_refused(self):
        self.prepare_state()
        self.selection_overrides = {'ConfigAuthority': str(self.root / 'other.yaml')}
        stdout, _, error = self.desktop()
        self.assert_refused(stdout, error, 'authority')

    def test_other_generation_refused(self):
        self.prepare_state()
        self.selection_overrides = {'Generation': str(self.state / 'generations' / OTHER)}
        stdout, _, error = self.desktop()
        self.assert_refused(stdout, error, 'generation')

    def test_missing_generation_refused(self):
        self.prepare_state()
        self.selection_overrides = {'Generation': None}
        stdout, _, error = self.desktop()
        self.assert_refused(stdout, error, 'generation')

    def test_inexact_operation_refused(self):
        self.prepare_state()
        self.selection_overrides = {'OperationFile': str(self.state / 'launch-operations' / 'other.json')}
        stdout, _, error = self.desktop()
        self.assert_refused(stdout, error, 'launch operation')

    def test_selection_outside_selections_refused(self):
        self.prepare_state()
        self.selection_path_override = self.state / 'c1.json'
        stdout, _, error = self.desktop()
        self.assert_refused(stdout, error, 'selection')

    def test_post_delivery_refusal_never_aborts(self):
        # Delivery is already claimed by Go; subprocess.run (abort) is forbidden.
        self.prepare_state()
        self.selection_overrides = {'Fixture': True}
        _, _, error = self.desktop()
        self.assertNotIsInstance(error, Forbidden)
        self.assertIn('do not abort', str(error))

    def test_desktop_must_be_sole_argument(self):
        self.prepare_state()
        for argv in (['--repo', str(self.repo), '--desktop-update', '-r'],
                     ['--repo', str(self.repo), '-r', '--desktop-update'],
                     ['--repo', str(self.repo), '--desktop-update', '--dev-host', 'x'],
                     ['--repo', str(self.repo), '--desktop-update=1'],
                     ['--desktop-update', '--repo', str(self.repo)]):
            stdout, _, error = self.run_launcher(argv)
            self.assertIsNotNone(error, argv)
            self.assertNotIsInstance(error, Forbidden, argv)
            self.assertEqual(stdout, '', argv)
        self.assertEqual(self.calls, [])

    def test_normal_path_unchanged_uses_handoff_and_exec(self):
        self.prepare_state()
        stdout, _, error = self.run_launcher(['--repo', str(self.repo)], allow_prepare=True)
        # Normal path reaches CLI exec (forbidden here => recorded and refused),
        # then attempts receipt abort via subprocess.run.
        self.assertIsInstance(error, Forbidden)
        self.assertEqual(stdout, '')
        self.prepare.assert_called_once()
        launch = self.calls[-1]
        self.assertIn('--launch-handoff', launch)
        self.execve.assert_called_once()
        cli, argv, _ = self.execve.call_args.args
        self.assertEqual(cli, str(self.state / 'generations' / GEN / 'cercano-cli'))
        self.assertEqual(argv[1:], ['--dev-host', str(self.state / 'selections' / 'c1.json')])


class DesktopUpdateProcess(unittest.TestCase):
    def test_absent_state_exit_code_and_streams(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp).resolve()
            state = root / 'state'
            env = {'HOME': str(root), 'TMPDIR': str(root), 'PATH': os.environ.get('PATH', ''),
                   'CERCANO_DEVELOPMENT_STATE': str(state)}
            result = subprocess.run([sys.executable, str(SCRIPT), '--repo', str(root), '--desktop-update'],
                                    env=env, capture_output=True, text=True, timeout=30)
            self.assertEqual(result.returncode, 78)
            self.assertEqual(result.stdout, '')
            self.assertIn('launch refused', result.stderr)
            self.assertIn('desktop', result.stderr)
            self.assertFalse(state.exists())


if __name__ == '__main__':
    unittest.main()
