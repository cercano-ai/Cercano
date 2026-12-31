"""Offline tests for check.py --recovery logic. Launches nothing."""
import importlib.util
import os
import queue
import unittest
from pathlib import Path
from unittest import mock

_spec = importlib.util.spec_from_file_location('cef_check', Path(__file__).with_name('check.py'))
check = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(check)

FAST = {marker: 1 for marker in check.RECOVERY_MARKERS}
GOOD_OUTPUT = '\n'.join([
    'Dedicated in-memory browser context',
    'Pane child attached',
    'Fixture loaded',
    'Renderer terminated: 2',
    'Recovery: ready',
    'Recovery: terminated',
    'Recovery: restored',
])


class FakeProbe:
    """Emits scripted stderr lines in response to stdin commands."""

    def __init__(self, script):
        self.lines = queue.Queue()
        self.script = script
        self.sent = []

    def send(self, command):
        self.sent.append(command)
        for line in self.script.get(command, ()):
            self.lines.put(line)


def run(probe, original=frozenset({'101', '102'}), replacement=({'102', '201'}, {'201'}), timeouts=FAST):
    for line in probe.script.get('<start>', ()):
        probe.lines.put(line)
    return check.run_recovery_sequence(
        probe.send, check.RecoveryMonitor(probe.lines),
        lambda: set(original), lambda _orig: replacement, timeouts)


HAPPY = {
    '<start>': ['Fixture loaded', 'Recovery: ready'],
    'interrupt': ['Renderer terminated: 2', 'Recovery: terminated'],
    'retry': ['Recovery: restored'],
}


class SequenceTests(unittest.TestCase):
    def test_happy_path_sends_commands_in_order(self):
        probe = FakeProbe(HAPPY)
        original, replacement = run(probe)
        self.assertEqual(probe.sent, ['interrupt', 'retry', 'finish'])
        self.assertEqual(original, {'101', '102'})
        self.assertEqual(replacement, {'102', '201'})

    def test_out_of_order_marker_rejected(self):
        probe = FakeProbe({'<start>': ['Recovery: terminated']})
        with self.assertRaisesRegex(RuntimeError, 'Unexpected recovery marker'):
            run(probe)
        self.assertEqual(probe.sent, [])

    def test_inexact_marker_rejected(self):
        probe = FakeProbe({'<start>': ['Recovery: ready ']})
        with self.assertRaisesRegex(RuntimeError, 'Unexpected recovery marker'):
            run(probe)

    def test_stream_end_before_marker(self):
        probe = FakeProbe({**HAPPY, 'retry': [None]})
        with self.assertRaisesRegex(RuntimeError, 'stderr closed'):
            run(probe)
        self.assertNotIn('finish', probe.sent)

    def test_monitor_rejects_wait_out_of_sequence(self):
        monitor = check.RecoveryMonitor(queue.Queue())
        with self.assertRaisesRegex(RuntimeError, 'Out-of-order wait'):
            monitor.wait('Recovery: restored', 1)


class TimeoutTests(unittest.TestCase):
    def test_missing_ready_times_out(self):
        probe = FakeProbe({'<start>': ['Fixture loaded']})
        timeouts = {marker: 0.05 for marker in check.RECOVERY_MARKERS}
        with self.assertRaises(check.RecoveryTimeout):
            run(probe, timeouts=timeouts)
        self.assertEqual(probe.sent, [])

    def test_missing_restored_times_out_without_finish(self):
        probe = FakeProbe({**HAPPY, 'retry': []})
        timeouts = {marker: 0.05 for marker in check.RECOVERY_MARKERS}
        with self.assertRaises(check.RecoveryTimeout):
            run(probe, timeouts=timeouts)
        self.assertEqual(probe.sent, ['interrupt', 'retry'])

    def test_waits_are_bounded(self):
        self.assertEqual(set(check.RECOVERY_TIMEOUTS), set(check.RECOVERY_MARKERS))
        self.assertTrue(all(0 < t <= 60 for t in check.RECOVERY_TIMEOUTS.values()))
        self.assertTrue(0 < check.RECOVERY_EXIT_TIMEOUT <= 60)


class PidTests(unittest.TestCase):
    def test_new_renderers_requires_fresh_pid(self):
        roles = {'101': 'renderer', '102': 'gpu-process'}
        self.assertEqual(check.new_renderers(roles, {'101', '102'}), [])
        roles = {'201': 'renderer', '102': 'gpu-process'}
        self.assertEqual(check.new_renderers(roles, {'101', '102'}), ['201'])

    def test_new_renderers_rejects_lingering_original_renderer(self):
        roles = {'101': 'renderer', '201': 'renderer'}
        self.assertEqual(check.new_renderers(roles, {'101'}), [])

    def test_sequence_rejects_reused_renderer_pid(self):
        probe = FakeProbe(HAPPY)
        with self.assertRaisesRegex(RuntimeError, 'overlap original'):
            run(probe, replacement=({'101', '102'}, {'101'}))
        self.assertNotIn('finish', probe.sent)

    def test_sequence_rejects_missing_renderer(self):
        probe = FakeProbe(HAPPY)
        with self.assertRaisesRegex(RuntimeError, 'overlap original'):
            run(probe, replacement=({'102'}, set()))


class OutputTests(unittest.TestCase):
    def test_good_output_passes(self):
        check.verify_recovery_output(GOOD_OUTPUT, 0)

    def test_requires_exactly_one_termination(self):
        with self.assertRaisesRegex(RuntimeError, 'exactly one'):
            check.verify_recovery_output(GOOD_OUTPUT.replace('Renderer terminated: 2\n', ''), 0)
        with self.assertRaisesRegex(RuntimeError, 'exactly one'):
            check.verify_recovery_output(GOOD_OUTPUT + '\nRenderer terminated: 2', 0)

    def test_requires_ordered_markers(self):
        swapped = GOOD_OUTPUT.replace('Recovery: terminated\nRecovery: restored',
                                      'Recovery: restored\nRecovery: terminated')
        with self.assertRaisesRegex(RuntimeError, 'recovery markers'):
            check.verify_recovery_output(swapped, 0)
        with self.assertRaisesRegex(RuntimeError, 'recovery markers'):
            check.verify_recovery_output(GOOD_OUTPUT + '\nRecovery: restored', 0)

    def test_requires_normal_exit(self):
        with self.assertRaisesRegex(RuntimeError, 'unexpected exit'):
            check.verify_recovery_output(GOOD_OUTPUT, 3)

    def test_storage_diagnostic_rejected(self):
        with self.assertRaisesRegex(RuntimeError, 'Storage diagnostic'):
            check.verify_recovery_output(GOOD_OUTPUT + '\nos_crypt warning', 0)


class EnvTests(unittest.TestCase):
    def test_ordinary_modes_strip_inherited_recovery(self):
        with mock.patch.dict(os.environ, {'PROBE_RECOVERY': '1', 'HOME': '/tmp'}):
            for kwargs in ({}, {'port': 4433}, {'manual': True}):
                self.assertNotIn('PROBE_RECOVERY', check.probe_env(**kwargs))

    def test_recovery_mode_sets_flag_only(self):
        env = check.probe_env(recovery=True)
        self.assertEqual(env['PROBE_RECOVERY'], '1')
        self.assertNotIn('PROBE_INPUT', env)
        self.assertNotIn('PROBE_TLS_PORT', env)


if __name__ == '__main__':
    unittest.main()
