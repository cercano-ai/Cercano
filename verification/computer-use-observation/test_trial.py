import os
import signal
import subprocess
import sys
import textwrap
from pathlib import Path
import tempfile
import types
import unittest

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
def offline(_):
    with trial.process_scope(0.15 if mode == 'deadline' else None) as owned:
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
        self.assertEqual(result.stdout, b'{"trial_passed":false}\n')
        self.assertEqual(result.stderr, b'')

    def test_sigterm_and_deadline_cleanup_and_fixed_failure(self):
        for mode in ('signal', 'deadline'):
            with self.subTest(mode=mode):
                result = self.run_synthetic_main(mode)
                self.assertEqual(result.returncode, 1)
                self.assertEqual(result.stdout, b'{"trial_passed":false}\n')
                self.assertEqual(result.stderr, b'')

if __name__ == '__main__':
    unittest.main()
