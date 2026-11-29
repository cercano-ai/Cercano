#!/usr/bin/env python3
"""Synthetic process/events only: never spawn, signal, or open real sockets."""
import signal
import subprocess
import unittest
from types import SimpleNamespace
from unittest.mock import Mock, patch
import verify_tls_app_interop as fixture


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
                with self.assertRaisesRegex(fixture.FixtureFailed, '^fixture failed; residual process status unknown$'):
                    fixture.owned_run(['fake'], {})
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


if __name__ == '__main__':
    unittest.main()
