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
    def test_allowlist_partial_malformed_and_oversized(self):
        record = bytes((8, 2, 1))
        expected = 'last=held-observation mode=1 event=progress'
        self.assertEqual(fixture.diagnostic_summary(record), 'diagnostic=valid ' + expected)
        self.assertEqual(fixture.diagnostic_summary(bytes((11, 4, 2))),
                         'diagnostic=valid last=mode-drain-failed mode=3 event=failure')
        self.assertEqual(fixture.diagnostic_summary(b''), 'diagnostic=missing last=unknown')
        for invalid in (b'x', bytes((0, 0, 1)), bytes((255, 0, 1)),
                        bytes((1, 5, 1)), bytes((1, 0, 0)), b'synthetic-private-marker'):
            summary = fixture.diagnostic_summary(record + invalid)
            self.assertEqual(summary, 'diagnostic=malformed ' + expected)
        self.assertEqual(fixture.diagnostic_summary(record * 129), 'diagnostic=oversized ' + expected)
        with patch.object(fixture.os, 'read', return_value=record * 128 + b'x') as read:
            self.assertEqual(fixture.read_diagnostic(7), 'diagnostic=oversized ' + expected)
            read.assert_called_once_with(7, 385)
        with patch.object(fixture.os, 'read', side_effect=BlockingIOError()):
            self.assertEqual(fixture.read_diagnostic(7), 'diagnostic=missing last=unknown')
        with patch.object(fixture.os, 'read', side_effect=OSError('synthetic-private-marker')):
            self.assertEqual(fixture.read_diagnostic(7), 'diagnostic=io-error last=unknown')

    def test_partial_read_preserves_stage_on_io_error(self):
        with patch.object(fixture.os, 'read', side_effect=[bytes((8, 2, 1)), OSError('synthetic-private-marker')]):
            self.assertEqual(fixture.read_diagnostic(7),
                             'diagnostic=io-error last=held-observation mode=1 event=progress')

    def test_managed_self_test_emits_wire_record_without_native_calls(self):
        assembly = fixture.ROOT / 'dotnet/TlsAppInterop/bin/Release/net10.0/TlsAppInterop.dll'
        if not assembly.is_file():
            self.skipTest('build fixture first; offline verifier does this')
        reader, writer = os.pipe()
        try:
            env = fixture.ENV.copy()
            env.update({'TLS_FIXTURE_DIAGNOSTIC_FD': str(writer),
                        'DOTNET_EnableDiagnostics': '0', 'DOTNET_DbgEnableMiniDump': '0',
                        'COMPlus_DbgEnableMiniDump': '0'})
            subprocess.run([fixture.DOTNET, str(assembly), '--self-test'], env=env,
                           pass_fds=(writer,), stdout=subprocess.DEVNULL,
                           stderr=subprocess.DEVNULL, check=True, timeout=15)
            os.close(writer)
            writer = None
            os.set_blocking(reader, False)
            self.assertEqual(fixture.read_diagnostic(reader),
                             'diagnostic=valid last=arguments mode=-1 event=progress')
        finally:
            os.close(reader)
            if writer is not None:
                os.close(writer)

    def test_managed_argument_failure_reports_only_fixed_failure_record(self):
        assembly = fixture.ROOT / 'dotnet/TlsAppInterop/bin/Release/net10.0/TlsAppInterop.dll'
        if not assembly.is_file():
            self.skipTest('build fixture first; offline verifier does this')
        reader, writer = os.pipe()
        try:
            env = fixture.ENV.copy()
            env.update({'TLS_FIXTURE_DIAGNOSTIC_FD': str(writer),
                        'DOTNET_EnableDiagnostics': '0', 'DOTNET_DbgEnableMiniDump': '0',
                        'COMPlus_DbgEnableMiniDump': '0'})
            # Invalid arguments fail before Native: no TLS, identity or store calls.
            result = subprocess.run([fixture.DOTNET, str(assembly), 'synthetic-private-marker'],
                                    env=env, pass_fds=(writer,), stdout=subprocess.PIPE,
                                    stderr=subprocess.PIPE, timeout=15)
            self.assertEqual(result.returncode, 1)
            self.assertTrue(result.stdout == b'' and result.stderr == b'',
                            'argument failure must not relay child text')
            os.close(writer)
            writer = None
            os.set_blocking(reader, False)
            self.assertEqual(fixture.read_diagnostic(reader),
                             'diagnostic=valid last=arguments mode=-1 event=failure')
        finally:
            os.close(reader)
            if writer is not None:
                os.close(writer)

    @unittest.skipUnless(hasattr(fixture.select, 'kqueue'), 'Darwin ownership observer')
    def test_oversized_writer_cannot_block_owner_cleanup(self):
        # Exceed pipe capacity: producer may block, but the owner must still kill,
        # reap and read only its fixed budget, without accepting diagnostic as G.
        child = ("import os; os.write(int(os.environ['TLS_FIXTURE_DIAGNOSTIC_FD']), "
                 "bytes((8,2,1)) * 1048576)")
        with self.assertRaises(fixture.FixtureFailed) as caught:
            fixture.owned_run([sys.executable, '-B', '-c', child], fixture.ENV,
                              observe_timeout=0.2)
        self.assertFalse(caught.exception.cleanup_confirmed)
        self.assertEqual(caught.exception.diagnostic,
                         'diagnostic=oversized last=held-observation mode=1 event=progress')

    @unittest.skipUnless(hasattr(fixture.select, 'kqueue'), 'Darwin ownership observer')
    def test_abrupt_exit_retains_last_stage_without_witness_substitution(self):
        for witness in (False, True):
            for payload, expected in ((bytes((8, 2, 1)), 'valid'),
                                      (bytes((8, 2, 1)) + b'x', 'malformed'),
                                      (bytes((8, 2, 1)) * 129, 'oversized')):
                with self.subTest(witness=witness, diagnostic=expected):
                    child = ("import os; "
                             "os.write(int(os.environ['TLS_FIXTURE_DIAGNOSTIC_FD']), " + repr(payload) + "); "
                             + ("os.write(int(os.environ['TLS_FIXTURE_WITNESS_FD']), b'G'); " if witness else '')
                             + "os.kill(os.getpid(), 9)")  # SIGKILL: no unwind or core dump
                    # A Python subprocess has no native TLS/store/session/desktop calls.
                    with self.assertRaises(fixture.FixtureFailed) as caught:
                        fixture.owned_run([sys.executable, '-B', '-c', child], fixture.ENV)
                    self.assertEqual(caught.exception.diagnostic,
                                     'diagnostic=' + expected + ' last=held-observation mode=1 event=progress')
                    if not witness:
                        self.assertFalse(caught.exception.cleanup_confirmed)

    @unittest.skipUnless(hasattr(fixture.select, 'kqueue'), 'Darwin ownership observer')
    def test_synthetic_child_stderr_never_reaches_parent_logs(self):
        # Capture only synthetic bytes; never use runtime/crash output as test data.
        # Exceeds pipe capacity, covers invalid UTF-8/control chars and no newline.
        child = ("import os,sys; "
                 "os.write(2, b'synthetic-private-marker\\x1b[31m\\xff' * 16384); "
                 "os.write(1, b'synthetic-private-marker\\xff' * 16384); "
                 "os.write(int(os.environ['TLS_FIXTURE_WITNESS_FD']), b'G'); "
                 "os.write(int(os.environ['TLS_FIXTURE_DIAGNOSTIC_FD']), bytes((8,2,1))); "
                 "sys.exit(int(sys.argv[1]))")
        for status in (0, 1):
            with self.subTest(status=status):
                controller = (
                    "import sys; import verify_tls_app_interop as f; "
                    "\ntry: print(f.owned_run([sys.executable, '-c', sys.argv[1], sys.argv[2]], f.ENV))"
                    "\nexcept f.FixtureFailed as e: print(e.diagnostic)"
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
                self.assertIn(b'diagnostic=valid last=held-observation mode=1 event=progress', result.stdout)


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

    def scenario(self, failure=None, diagnostic='diagnostic=missing last=unknown'):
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
            self.assertEqual(kwargs['pass_fds'], (8, 10))
            self.assertEqual(kwargs['stdout'], subprocess.DEVNULL)
            self.assertEqual(kwargs['env']['TLS_FIXTURE_DIAGNOSTIC_FD'], '10')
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
        if failure == 'queue-close':
            kq.close.side_effect = OSError('sensitive diagnostic')
        def queue():
            if failure == 'kqueue':
                raise OSError('sensitive diagnostic')
            return kq
        def kill(pid, sig):
            events.append('signal')
            self.assertEqual((pid, sig), (123, signal.SIGKILL))
            if failure == 'kill':
                raise PermissionError('sensitive diagnostic')
        reads = iter([b'' if failure == 'missing-go' else
                      b'GG' if failure == 'duplicate-go' else b'G', b''])
        def read(*_):
            if failure == 'witness-read':
                raise OSError('sensitive diagnostic')
            if failure == 'no-eof':
                raise BlockingIOError()
            return next(reads)
        def ready(*_):
            if failure == 'witness-select':
                raise OSError('sensitive diagnostic')
            if failure == 'no-eof':
                return ([], [], [])
            return ([7], [], [])
        def close(fd):
            if failure == 'reader-close' and fd == 7:
                raise OSError('sensitive diagnostic')
        ticks = iter(range(100))
        with patch.object(fixture.time, 'monotonic', side_effect=(lambda: next(ticks)) if failure == 'no-eof' else fixture.time.monotonic), \
             patch.object(fixture.select, 'kqueue', queue), \
             patch.object(fixture.select, 'kevent', lambda *a, **k: object()), \
             patch.object(fixture.select, 'select', side_effect=ready), \
             patch.object(fixture.os, 'pipe', side_effect=[(7, 8), (9, 10)]), \
             patch.object(fixture.os, 'close', side_effect=close), \
             patch.object(fixture.os, 'set_blocking'), \
             patch.object(fixture, 'read_diagnostic', return_value=diagnostic), \
             patch.object(fixture.os, 'read', side_effect=read), \
             patch.object(fixture.os, 'killpg', side_effect=kill), \
             patch.object(fixture.subprocess, 'Popen', side_effect=spawn):
            if failure:
                with self.assertRaisesRegex(fixture.FixtureFailed, '^fixture failed; residual process status unknown$') as caught:
                    fixture.owned_run(['fake'], {})
                self.assertEqual(caught.exception.diagnostic, diagnostic)
                summary = fixture.parent_summary(caught.exception.parent)
                self.assertNotIn('sensitive', summary)
                self.assertLess(len(summary), 256)
                self.assertNotEqual(caught.exception.parent['failure_phase'], 'none')
                if failure in ('witness-read', 'witness-select'):
                    self.assertEqual(caught.exception.parent['failure_phase'], failure)
                if failure in ('reader-close', 'queue-close'):
                    self.assertEqual(caught.exception.parent['resource_close'], 'error')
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

    def test_diagnostic_status_never_changes_pass_or_cleanup_predicates(self):
        for diagnostic in ('diagnostic=valid last=complete mode=-1 event=progress',
                           'diagnostic=malformed last=unknown',
                           'diagnostic=oversized last=unknown',
                           'diagnostic=io-error last=unknown'):
            for failure in (None, 'child-error', 'missing-go'):
                with self.subTest(diagnostic=diagnostic, failure=failure):
                    self.scenario(failure, diagnostic)

    def test_parent_summary_rejects_arbitrary_values(self):
        summary = fixture.parent_summary({'failure_phase': 'secret\ntext', 'secret': 'value'})
        self.assertNotIn('secret', summary)
        self.assertEqual(len(summary.split()), 7)
        self.assertIn('failure_phase=unknown', summary)

    def test_failures_never_pass(self):
        for failure in ['kqueue', 'spawn', 'register', 'observe-interrupted',
                        'timeout', 'kill', 'wait-interrupted', 'wait-timeout',
                        'child-error', 'missing-go', 'wrong-pid', 'event-error',
                        'wrong-filter', 'not-exit', 'duplicate-go', 'witness-read',
                        'witness-select', 'reader-close', 'queue-close', 'no-eof']:
            with self.subTest(failure=failure):
                self.scenario(failure, 'diagnostic=valid last=complete mode=3 event=progress'
                              if failure not in ('kqueue', 'spawn') else
                              'diagnostic=missing last=unknown')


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
