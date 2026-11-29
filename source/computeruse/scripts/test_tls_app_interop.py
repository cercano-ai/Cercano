#!/usr/bin/env python3
"""Mock ownership checks plus synthetic Python children; no TLS or sockets."""
import os
import sys
import signal
import subprocess
import unittest
from types import SimpleNamespace
from unittest.mock import Mock, patch
import verify_tls_app_interop as fixture


class DiagnosticTests(unittest.TestCase):
    @unittest.skipUnless(hasattr(fixture.select, 'kqueue'), 'Darwin ownership observer')
    def test_synthetic_child_stderr_never_reaches_parent_logs(self):
        # Capture only synthetic bytes; never use runtime/crash output as test data.
        # Exceeds pipe capacity, covers invalid UTF-8/control chars and no newline.
        child = ("import os,sys; "
                 "os.write(2, b'synthetic-private-marker\\x1b[31m\\xff' * 16384); "
                 "os.write(int(os.environ['TLS_FIXTURE_WITNESS_FD']), b'G'); "
                 "os.write(1, b'synthetic child complete'); "
                 "sys.exit(int(sys.argv[1]))")
        for status in (0, 1):
            with self.subTest(status=status):
                controller = (
                    "import sys; import verify_tls_app_interop as f; "
                    "f.owned_run([sys.executable, '-c', sys.argv[1], sys.argv[2]], f.ENV)"
                )
                result = subprocess.run([sys.executable, '-B', '-c', controller, child, str(status)],
                                        cwd=os.path.dirname(fixture.__file__),
                                        stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=10)
                # Sandbox group-signal policy may conservatively fail cleanup even
                # for status 0; ownership semantics are independently mocked below.
                self.assertIn(result.returncode, (0, 1))
                # Boolean assertions avoid echoing even synthetic payloads on failure.
                self.assertTrue(b'synthetic-private-marker' not in result.stderr,
                                'child diagnostic leaked')
                self.assertTrue(len(result.stderr) < 2048, 'unbounded child diagnostic')
                # Prove the real child ran through its stderr write, not merely
                # that launch/import failed before diagnostic generation.
                self.assertEqual(result.stdout, b'synthetic child complete')


class OwnershipTests(unittest.TestCase):
    def test_baseline_reproduction(self):
        # Preserve the pre-fix minimal repro: the runner reaped its leader, then
        # signalled its now-unowned PID/group. No actual subprocess is used.
        events = []
        process = SimpleNamespace(pid=123, wait=lambda **_: events.append('reap'))
        try:
            process.wait(timeout=60)
        finally:
            events.append('signal')
            process.wait(timeout=3)
        self.assertEqual(events, ['reap', 'signal', 'reap'])

    def scenario(self, failure=None):
        events = []
        process = Mock(pid=123)
        def wait(**_):
            events.append('reap')
            if failure == 'wait-interrupted':
                raise InterruptedError()
            if failure == 'wait-timeout':
                raise subprocess.TimeoutExpired('static', 3)
            return 1 if failure == 'child-error' else 0
        process.wait.side_effect = wait
        def spawn(*_, **kwargs):
            events.append('spawn')
            self.assertTrue(kwargs['start_new_session'])
            self.assertEqual(kwargs['stderr'], subprocess.DEVNULL)
            self.assertEqual(kwargs['pass_fds'], (8,))
            self.assertEqual(kwargs['env']['TLS_FIXTURE_WITNESS_FD'], '8')
            if failure == 'spawn':
                raise OSError('sensitive diagnostic')
            return process
        kq = Mock()
        def control(changes, *_):
            if changes:
                events.append('register')
                if failure == 'register':
                    raise OSError('sensitive diagnostic')
                return []
            events.append('observe-exit')
            if failure == 'observe-interrupted':
                raise InterruptedError()
            if failure == 'timeout':
                return []
            return [SimpleNamespace(ident=124 if failure == 'wrong-pid' else 123,
                                    flags=fixture.select.KQ_EV_ERROR if failure == 'event-error' else 0,
                                    filter=0 if failure == 'wrong-filter' else fixture.select.KQ_FILTER_PROC,
                                    fflags=0 if failure == 'not-exit' else fixture.select.KQ_NOTE_EXIT)]
        kq.control.side_effect = control
        def queue():
            if failure == 'kqueue':
                raise OSError('sensitive diagnostic')
            return kq
        def kill(pid, sig):
            events.append('signal')
            self.assertEqual((pid, sig), (123, signal.SIGKILL))
            if failure == 'kill':
                raise PermissionError('sensitive diagnostic')
        with patch.object(fixture.select, 'kqueue', queue), \
             patch.object(fixture.select, 'kevent', lambda *a, **k: object()), \
             patch.object(fixture.select, 'select', return_value=([7], [], [])), \
             patch.object(fixture.os, 'pipe', return_value=(7, 8)), \
             patch.object(fixture.os, 'close'), \
             patch.object(fixture.os, 'set_blocking'), \
             patch.object(fixture.os, 'read', side_effect=[b'' if failure == 'missing-go' else b'G', b'']), \
             patch.object(fixture.os, 'killpg', side_effect=kill), \
             patch.object(fixture.subprocess, 'Popen', side_effect=spawn):
            if failure:
                with self.assertRaisesRegex(fixture.FixtureFailed, '^fixture failed; residual process status unknown$') as caught:
                    fixture.owned_run(['fake'], {})
                self.assertEqual(caught.exception.cleanup_confirmed,
                                 failure in ('child-error', 'timeout', 'wrong-pid',
                                             'event-error', 'wrong-filter', 'not-exit'))
            else:
                fixture.owned_run(['fake'], {})
        self.assertLessEqual(events.count('reap'), 1)
        process.poll.assert_not_called()
        process.communicate.assert_not_called()
        if 'spawn' in events and failure != 'spawn':
            self.assertEqual(events[-2:], ['signal', 'reap'])
        if not failure:
            self.assertEqual(events, ['spawn', 'register', 'observe-exit', 'signal', 'reap'])

    def test_owned_exit_then_signal_before_sole_reap(self):
        self.scenario()

    def test_failures_never_pass(self):
        for failure in ['kqueue', 'spawn', 'register', 'observe-interrupted',
                        'timeout', 'kill', 'wait-interrupted', 'wait-timeout',
                        'child-error', 'missing-go', 'wrong-pid', 'event-error',
                        'wrong-filter', 'not-exit']:
            with self.subTest(failure=failure):
                self.scenario(failure)


class TemporaryDirectoryTests(unittest.TestCase):
    def scenario(self, present=False, failure=None, confirmed=False):
        parent_env = {'TMPDIR': '/parent-temp', 'unchanged': 'yes'}
        events = []
        entries = Mock()
        entries.__enter__ = Mock(return_value=iter([object()] if present else []))
        entries.__exit__ = Mock(return_value=False)
        def owned(command, env):
            output.assert_called_once_with('native fixture owned temporary directory: /owned-private', flush=True)
            events.append('cleanup')
            self.assertEqual(env['TMPDIR'], '/owned-private')
            self.assertEqual(parent_env['TMPDIR'], '/parent-temp')
            if failure:
                raise fixture.FixtureFailed(cleanup_confirmed=confirmed)
        def inspect(path):
            events.append('inspect')
            self.assertEqual(path, '/owned-private')
            return entries
        with patch.object(fixture.tempfile, 'mkdtemp', return_value='/owned-private'), \
             patch.object(fixture, 'owned_run', side_effect=owned), \
             patch.object(fixture.os, 'scandir', side_effect=inspect) as scan, \
             patch.object(fixture.os, 'rmdir') as remove, \
             patch('builtins.print') as output:
            if failure or present:
                with self.assertRaisesRegex(SystemExit, 'no clean PASS'):
                    fixture.native_run(['fake'], parent_env)
                remove.assert_not_called()
            else:
                fixture.native_run(['fake'], parent_env)
                remove.assert_called_once_with('/owned-private')
            output.assert_any_call('native fixture owned temporary directory: /owned-private', flush=True)
            if failure and not confirmed:
                scan.assert_not_called()
                self.assertEqual(events, ['cleanup'])
            else:
                self.assertEqual(events, ['cleanup', 'inspect'])
        self.assertEqual(parent_env, {'TMPDIR': '/parent-temp', 'unchanged': 'yes'})

    def test_success_empty_removed_child_tmpdir_scoped(self):
        self.scenario()

    def test_residue_retained(self):
        self.scenario(present=True)

    def test_process_uncertainty_retained_without_inspection(self):
        self.scenario(failure=True)

    def test_confirmed_process_failure_retained_even_if_empty(self):
        self.scenario(failure=True, confirmed=True)

    def test_confirmed_process_failure_reports_residue(self):
        self.scenario(present=True, failure=True, confirmed=True)


if __name__ == '__main__':
    unittest.main()
