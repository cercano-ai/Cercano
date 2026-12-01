"""Exercise full-check reporting without running Go or showing desktop alerts."""
import importlib.util
import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import Mock, call, patch


spec = importlib.util.spec_from_file_location('local_land_queue', Path(__file__).with_name('local-land-queue.py'))
queue = importlib.util.module_from_spec(spec)
spec.loader.exec_module(queue)

FAILED_SHA = 'a' * 40
PASSED_SHA = 'b' * 40


class QueueTest(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.store = Path(tmp.name)
        self.log = self.store / (FAILED_SHA + '.log')

    def run_worker(self, sha, results, notify, pending=None):
        with queue.transaction(self.store) as state:
            state.update(running=sha, pending=pending)
        with (self.store / 'worker.lock').open('a') as owner:
            self.assertTrue(queue.acquire(owner))
            fd = os.dup(owner.fileno())
        with patch.object(queue, 'verify', side_effect=results) as verify:
            queue.worker(self.store, fd, sha, notify=notify)
        expected_shas = [sha, pending] if pending else [sha]
        self.assertEqual(verify.call_args_list, [call(self.store, commit, fd) for commit in expected_shas])
        with (self.store / 'worker.lock').open('a') as owner:
            self.assertTrue(queue.acquire(owner))

    def state(self):
        return json.loads((self.store / 'status.json').read_text())

    def test_failure_is_reported_after_result_is_recorded(self):
        # Record what is visible during notification; assert outside the
        # callback so the worker cannot swallow a test assertion.
        observed = []
        notify = Mock(side_effect=lambda *_: observed.append((
            self.state(), (self.store / (FAILED_SHA + '.result')).read_text())))
        self.run_worker(FAILED_SHA, ['FAILED'], notify)
        notify.assert_called_once_with(FAILED_SHA, self.log)
        [(state, result)] = observed
        self.assertEqual(state['last_result'], dict(sha=FAILED_SHA, result='FAILED'))
        self.assertEqual(state['last_failure'], str(self.log))
        self.assertEqual(result, 'FAILED\n')

    def test_success_is_quiet(self):
        notify = Mock()
        self.run_worker(PASSED_SHA, ['passed'], notify)
        notify.assert_not_called()
        self.assertEqual(self.state()['last_result'], dict(sha=PASSED_SHA, result='passed'))
        self.assertNotIn('last_failure', self.state())

    def test_notification_error_preserves_failure_and_drains_pending(self):
        notify = Mock(side_effect=RuntimeError('notification unavailable'))
        self.run_worker(FAILED_SHA, ['FAILED', 'passed'], notify, pending=PASSED_SHA)
        notify.assert_called_once_with(FAILED_SHA, self.log)
        self.assertEqual((self.store / (FAILED_SHA + '.result')).read_text(), 'FAILED\n')
        self.assertEqual((self.store / (PASSED_SHA + '.result')).read_text(), 'passed\n')
        self.assertEqual(self.state()['last_failure'], str(self.log))
        self.assertEqual(self.state()['last_result'], dict(sha=PASSED_SHA, result='passed'))
        self.assertIsNone(self.state()['running'])


class NotificationTest(unittest.TestCase):
    def test_macos_dispatches_in_background_unless_disabled(self):
        log = Path('/tmp/check.log')
        for platform, setting, enabled in [('darwin', '', True), ('darwin', '0', False), ('linux', '', False)]:
            with self.subTest(platform=platform, setting=setting), patch.object(queue.sys, 'platform', platform), \
                    patch.dict(os.environ, CERCANO_LOCAL_LAND_NOTIFY=setting), patch.object(queue, 'Thread') as thread:
                queue.notify_failure(FAILED_SHA, log)
                if enabled:
                    thread.assert_called_once_with(target=queue.deliver_notification, args=(FAILED_SHA, log))
                    thread.return_value.start.assert_called_once_with()
                else:
                    thread.assert_not_called()

    def test_metadata_is_passed_as_literal_argv_and_delivery_errors_are_ignored(self):
        log = Path('/tmp/worktree with "quotes" and $(echo shell)/test.log')
        argv = ['/usr/bin/osascript', '-e', queue.NOTIFICATION_SCRIPT, '--', FAILED_SHA, str(log)]
        for error in [None, FileNotFoundError(), subprocess.CalledProcessError(1, argv),
                      subprocess.TimeoutExpired(argv, 5)]:
            with self.subTest(error=error), patch.object(queue.subprocess, 'run', side_effect=error) as run:
                queue.deliver_notification(FAILED_SHA, log)
                run.assert_called_once_with(argv, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                                            stderr=subprocess.DEVNULL, check=True, timeout=5)


if __name__ == '__main__':
    unittest.main()
