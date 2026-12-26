import contextlib
import io
import json
import os
import signal
import subprocess
import sys
import textwrap
from pathlib import Path
import tempfile
import types
import unittest
from unittest.mock import patch

import trial

from trial import Budget, Refused, validate_socket, process_scope, spawn, group_exists


class BoundsTests(unittest.TestCase):
    def test_frames_share_byte_budget(self):
        r, w = os.pipe()
        with os.fdopen(r, 'rb', buffering=0) as reader:
            os.write(w, b'one\ntwo\n')
            os.close(w)
            proc = types.SimpleNamespace(pid=123, stdout=reader)
            budget = Budget(1)
            budget.remaining = 8
            self.assertEqual(budget.read_line(proc), b'one')
            self.assertEqual(budget.read_line(proc), b'two')
            self.assertEqual(budget.remaining, 0)
            with self.assertRaises(Refused):
                budget.read_line(proc)

    def test_no_newline_exceeds_cap(self):
        r, w = os.pipe()
        with os.fdopen(r, 'rb', buffering=0) as reader:
            os.write(w, b'12345')
            os.close(w)
            budget = Budget(1)
            budget.remaining = 4
            with self.assertRaises(Refused):
                budget.read_line(types.SimpleNamespace(pid=123, stdout=reader))

    def test_socket_requires_explicit_existing_socket(self):
        with self.assertRaises(Refused):
            validate_socket('relative.sock')
        with tempfile.TemporaryDirectory() as d:
            regular = Path(d) / 'not-socket'
            regular.touch()
            with self.assertRaises(Refused):
                validate_socket(str(regular))
            link = Path(d) / 'link'
            link.symlink_to(regular)
            with self.assertRaises(Refused):
                validate_socket(str(link))

class CleanupTests(unittest.TestCase):
    def test_owned_group_and_unowned_process(self):
        # The parent reaps its synthetic grandchild on TERM; neither is native.
        code = """
import subprocess, sys, signal, time
p = subprocess.Popen([sys.executable, '-c', 'import time; time.sleep(30)'])
def end(*_):
    p.wait(timeout=1)
    sys.exit(0)
signal.signal(signal.SIGTERM, end)
print(p.pid, flush=True)
while True: time.sleep(1)
"""
        sentinel = subprocess.Popen([sys.executable, '-c', 'import time; time.sleep(30)'],
                                    start_new_session=True)
        try:
            with process_scope() as owned:
                child = spawn([sys.executable, '-c', code], owned)
                grandchild = int(Budget(3).read_line(child))
                self.assertEqual(os.getsid(child.pid), child.pid)
                self.assertEqual(os.getpgid(grandchild), child.pid)
            self.assertFalse(group_exists(child.pid))
            self.assertIsNone(sentinel.poll())
        finally:
            sentinel.terminate()
            sentinel.wait(timeout=3)

    def test_kill_escalation_and_exited_child(self):
        with process_scope() as owned:
            child = spawn([sys.executable, '-c',
                           'import signal,time; signal.signal(signal.SIGTERM, signal.SIG_IGN); '
                           'print("ready",flush=True); time.sleep(30)'], owned)
            Budget(3).read_line(child)
            exited = spawn([sys.executable, '-c', 'pass'], owned)
            exited.wait(timeout=3)
        self.assertEqual(child.returncode, -signal.SIGKILL)
        self.assertFalse(group_exists(child.pid))

    def test_signal_denied_during_exit_still_reaps_and_confirms_group(self):
        # Deterministic version of Darwin's Go result/exit EPERM race. A denied
        # signal is not success; the real child must exit and be reaped.
        killpg = os.killpg
        with process_scope() as owned:
            child = spawn([sys.executable, '-c',
                           'import time; print("ready",flush=True); time.sleep(.05)'], owned)
            Budget(3).read_line(child)
            def denied(pgid, sig):
                if sig:
                    raise PermissionError()
                return killpg(pgid, sig)
            with patch.object(trial.os, 'killpg', side_effect=denied):
                trial.stop(child)
        self.assertEqual(child.returncode, 0)
        self.assertFalse(group_exists(child.pid))
        self.assertTrue(child.stdin.closed and child.stdout.closed)

    def test_persistent_signal_denial_fails_closed_and_attempts_kill(self):
        killpg = os.killpg
        signals = []
        with process_scope() as owned:
            child = spawn([sys.executable, '-c',
                           'import time; print("ready",flush=True); time.sleep(30)'], owned)
            Budget(3).read_line(child)
            def denied(pgid, sig):
                if sig:
                    signals.append(sig)
                    raise PermissionError()
                return killpg(pgid, sig)
            with patch.object(trial.os, 'killpg', side_effect=denied):
                with self.assertRaises(Refused):
                    trial.stop(child)
            self.assertEqual(signals, [signal.SIGTERM, signal.SIGKILL])
            self.assertIsNone(child.poll())
            self.assertTrue(group_exists(child.pid))
        self.assertFalse(group_exists(child.pid))

    def run_synthetic_main(self, mode):
        # Replace offline entirely: no compiler, AppKit, driver, socket or capture.
        script = r"""
import os, signal, sys, time
from unittest.mock import patch
import trial
mode = sys.argv[1]
original_stop = trial.stop
seen = []
def fail_stop(p):
    # Inject a group that never reports disappearance, after real signal delivery.
    # The bounded wait must fail closed instead of letting main print PASS.
    with patch.object(trial, 'group_exists', return_value=True):
        original_stop(p)
def offline(_, diagnostics):
    with trial.process_scope(0.15 if mode == 'deadline' else None, diagnostics) as owned:
        p = trial.spawn([sys.executable, '-c',
                         'import time; print("ready",flush=True); time.sleep(30)'], owned)
        seen.append(p)
        trial.Budget(3).read_line(p)
        if mode == 'signal':
            os.kill(os.getpid(), signal.SIGTERM)
        elif mode == 'deadline':
            time.sleep(10)
with patch.object(trial, 'offline', offline), patch.object(trial, 'stop', fail_stop if mode == 'failure' else original_stop):
    sys.argv = ['trial.py']
    status = trial.main()
assert seen and all(p.poll() is not None and not trial.group_exists(p.pid) for p in seen)
sys.exit(status)
"""
        return subprocess.run([sys.executable, '-B', '-c', textwrap.dedent(script), mode],
                              cwd=Path(__file__).resolve().parent, capture_output=True,
                              timeout=5, start_new_session=True)

    def test_cleanup_failure_cannot_pass(self):
        result = self.run_synthetic_main('failure')
        self.assertEqual(result.returncode, 1)
        self.assertEqual(json.loads(result.stdout), dict(trial_passed=False, stage='cleanup',
                                                       capture_attempted=False, cleanup='failed'))
        self.assertEqual(result.stderr, b'')

    def test_sigterm_and_deadline_cleanup_and_fixed_failure(self):
        for mode in ('signal', 'deadline'):
            with self.subTest(mode=mode):
                result = self.run_synthetic_main(mode)
                self.assertEqual(result.returncode, 1)
                self.assertEqual(json.loads(result.stdout), dict(trial_passed=False, stage='offline',
                                                               capture_attempted=False, cleanup='confirmed'))
                self.assertEqual(result.stderr, b'')

class DiagnosticTests(unittest.TestCase):
    secret = 'PRIVATE_EXCEPTION_PATH_ID_RAW_OUTPUT'

    def run_main(self, argv):
        out, err = io.StringIO(), io.StringIO()
        with patch.object(sys, 'argv', ['trial.py'] + argv), \
                contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
            status = trial.main()
        self.assertEqual(err.getvalue(), '')
        self.assertNotIn(self.secret, out.getvalue())
        return status, json.loads(out.getvalue())

    def test_injected_offline_refusal_is_now_diagnostic(self):
        with patch.object(trial, 'offline', side_effect=Refused(self.secret)):
            status, report = self.run_main([])
        self.assertEqual(status, 1)
        self.assertEqual(report, dict(trial_passed=False, stage='offline',
                                      capture_attempted=False, cleanup='not_started'))

    def fake_live(self, failure, cleanup_fails=False):
        # All I/O is in-memory: never run a driver, native helper, or socket.
        writes = []
        class Writer(io.BytesIO):
            def write(inner, data):
                message = json.loads(data)
                writes.append(message['method'])
                if failure == 'write' and message['method'] == 'tools/call':
                    raise Refused(self.secret)
                return super().write(data)
        def spawn(argv, owned, *args, **kwargs):
            proc = types.SimpleNamespace(pid=123, stdin=Writer() if 'mcp' in argv else io.BytesIO(),
                stdout=io.BytesIO(b'cua-driver 0.59.1 --embedded --socket instead of auto-launching'),
                poll=lambda: 0, returncode=0)
            if argv[0].endswith('window'):
                proc.poll = lambda: None
            owned.append(proc)
            return proc
        lines = [b'123 456', b'{"id":1,"result":{}}',
                 b'{"id":3,"result":{}}', b'{"decoded_synthetic_window":true}']
        if failure == 'window':
            lines[0] = b'0 0'
        if failure == 'initialize':
            lines[1] = b'{"id":1,"error":"' + self.secret.encode() + b'"}'
        if failure == 'capture':
            lines[2] = b'{"id":3,"error":"' + self.secret.encode() + b'"}'
        if failure == 'decode':
            lines[3] = b'{"private":"' + self.secret.encode() + b'"}'
        with patch.object(trial, 'offline'), \
                patch.object(trial, 'validate_socket', side_effect=Refused(self.secret)
                             if failure == 'socket' else None, return_value=self.secret), \
                patch.object(trial.shutil, 'which', return_value=None if failure == 'help' else self.secret), \
                patch.object(trial, 'spawn', side_effect=spawn), \
                patch.object(trial.Budget, 'read_line', side_effect=lines), \
                patch.object(trial, 'stop', side_effect=Refused(self.secret) if cleanup_fails else None):
            result = self.run_main(['--run-approved', '--socket', self.secret])
        self.assertLessEqual(writes.count('tools/call'), 1)
        self.assertTrue(all(m in ('initialize', 'notifications/initialized', 'tools/call') for m in writes))
        return result, writes

    def test_fake_failure_stages_and_privacy(self):
        for failure in ('socket', 'help', 'window', 'initialize', 'write', 'capture', 'decode'):
            with self.subTest(failure=failure):
                (status, report), writes = self.fake_live(failure)
                self.assertEqual(status, 1)
                self.assertEqual(report, dict(trial_passed=False,
                    stage='capture' if failure == 'write' else failure,
                    capture_attempted=failure in ('write', 'capture', 'decode'), cleanup='confirmed'))
                self.assertEqual(writes.count('tools/call'), int(report['capture_attempted']))

    def test_cleanup_does_not_override_original_failure(self):
        for failure in ('initialize', 'write', 'capture', 'decode'):
            with self.subTest(failure=failure):
                (status, report), _ = self.fake_live(failure, cleanup_fails=True)
                self.assertEqual(status, 1)
                self.assertEqual(report, dict(trial_passed=False,
                    stage='capture' if failure == 'write' else failure,
                    capture_attempted=failure != 'initialize', cleanup='failed'))

    def test_cleanup_unknown_and_original_exception_preserved(self):
        diagnostics = trial.Diagnostics()
        original = Refused(self.secret)
        with patch.object(trial, 'stop', side_effect=Refused(self.secret)) as stop:
            with self.assertRaises(Refused) as caught:
                with process_scope(diagnostics=diagnostics) as owned:
                    owned.extend([object(), object()])
                    diagnostics.stage = 'capture'
                    raise original
        self.assertIs(caught.exception, original)
        self.assertEqual(stop.call_count, 2)
        self.assertEqual((diagnostics.stage, diagnostics.cleanup), ('capture', 'failed'))
        diagnostics = trial.Diagnostics()
        with patch.object(trial, 'stop', side_effect=KeyboardInterrupt):
            with self.assertRaises(KeyboardInterrupt):
                with process_scope(diagnostics=diagnostics) as owned:
                    owned.append(object())
        self.assertEqual(diagnostics.cleanup, 'unknown')

    def test_cleanup_is_actual_failure_and_success_unchanged(self):
        (status, report), _ = self.fake_live(None, cleanup_fails=True)
        self.assertEqual(status, 1)
        self.assertEqual(report, dict(trial_passed=False, stage='cleanup',
                                      capture_attempted=True, cleanup='failed'))
        (status, report), _ = self.fake_live(None)
        self.assertEqual((status, report), (0, dict(offline_passed=True, live_passed=True)))
        with patch.object(trial, 'offline'):
            self.assertEqual(self.run_main([]), (0, dict(offline_passed=True, live_passed=False)))


if __name__ == '__main__':
    unittest.main()
