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


class RecoveryBaselineTests(unittest.TestCase):
    def test_renderer_started_during_load_is_in_interrupt_baseline(self):
        monitor = mock.Mock()
        live = {'spare'}
        commands = []

        def wait(marker, timeout):
            if marker == 'Recovery: ready':
                live.add('page')

        def send(command):
            commands.append(command)
            if command == 'interrupt':
                live.remove('page')
            elif command == 'retry':
                live.add('replacement')

        monitor.wait.side_effect = wait
        original, _ = check.run_recovery_sequence(
            send, monitor, live.copy, lambda original: (live.copy(), live.copy()))
        self.assertEqual({'spare', 'page'}, original)
        self.assertEqual(['interrupt', 'retry', 'finish'], commands)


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


class RecoveredRendererTests(unittest.TestCase):
    """original is the set of renderer IDs only; roles maps every current child to its role."""

    def recovered(self, roles, original):
        return sorted(check.recovered_renderers(roles, set(original)))

    def test_old_name_removed(self):
        self.assertFalse(hasattr(check, 'new_renderers'))

    def test_replacement_alongside_surviving_renderer_allowed(self):
        # {a,b} -> {b,c}: a is gone, b survives, c is new.
        roles = {'b': 'renderer', 'c': 'renderer', 'g': 'gpu-process'}
        self.assertEqual(self.recovered(roles, {'a', 'b'}), ['b', 'c'])

    def test_surviving_subset_allowed(self):
        # {a,b} -> {b}: a is gone, b survives.
        roles = {'b': 'renderer', 'g': 'gpu-process'}
        self.assertEqual(self.recovered(roles, {'a', 'b'}), ['b'])

    def test_unchanged_denied(self):
        roles = {'a': 'renderer', 'b': 'renderer', 'g': 'gpu-process'}
        self.assertEqual(self.recovered(roles, {'a', 'b'}), [])

    def test_superset_denied(self):
        roles = {'a': 'renderer', 'b': 'renderer', 'c': 'renderer'}
        self.assertEqual(self.recovered(roles, {'a', 'b'}), [])

    def test_empty_denied(self):
        self.assertEqual(self.recovered({}, {'a', 'b'}), [])

    def test_no_live_renderer_denied(self):
        # Originals gone but nothing has replaced them.
        roles = {'g': 'gpu-process', 'u': 'utility'}
        self.assertEqual(self.recovered(roles, {'a', 'b'}), [])

    def test_no_original_denied(self):
        roles = {'c': 'renderer', 'g': 'gpu-process'}
        self.assertEqual(self.recovered(roles, set()), [])

    def test_role_change_only_denied(self):
        # a is still a live child, merely no longer reported as a renderer.
        roles = {'a': 'utility', 'b': 'renderer', 'c': 'renderer'}
        self.assertEqual(self.recovered(roles, {'a', 'b'}), [])

    def test_returns_current_renderer_ids_only(self):
        roles = {'c': 'renderer', 'g': 'gpu-process', 'u': 'utility', 'z': 'zygote', 'o': 'other'}
        self.assertEqual(self.recovered(roles, {'a'}), ['c'])


class RecoverySequencePidTests(unittest.TestCase):
    """after_ready returns renderer IDs; after_restored returns (children, live renderers)."""

    def run_with(self, replacement, original=frozenset({'a', 'b'})):
        probe = FakeProbe(HAPPY)
        seen = []

        def after_restored(orig):
            seen.append(set(orig))
            return set(replacement[0]), set(replacement[1])

        for line in probe.script['<start>']:
            probe.lines.put(line)
        result = check.run_recovery_sequence(
            probe.send, check.RecoveryMonitor(probe.lines),
            lambda: set(original), after_restored, FAST)
        return probe, seen, result

    def assert_denied(self, replacement, original=frozenset({'a', 'b'})):
        probe = FakeProbe(HAPPY)
        with self.assertRaises(RuntimeError):
            run(probe, original=original, replacement=replacement)
        self.assertNotIn('finish', probe.sent)

    def test_after_restored_receives_original_renderer_ids(self):
        _probe, seen, (original, replacement) = self.run_with(({'b', 'c', 'g'}, {'b', 'c'}))
        self.assertEqual(seen, [{'a', 'b'}])
        self.assertEqual(original, {'a', 'b'})
        self.assertEqual(replacement, {'b', 'c', 'g'})

    def test_replacement_alongside_surviving_renderer_allowed(self):
        probe, _seen, _result = self.run_with(({'b', 'c', 'g'}, {'b', 'c'}))
        self.assertEqual(probe.sent, ['interrupt', 'retry', 'finish'])

    def test_surviving_subset_allowed(self):
        probe, _seen, _result = self.run_with(({'b', 'g'}, {'b'}))
        self.assertEqual(probe.sent, ['interrupt', 'retry', 'finish'])

    def test_unchanged_denied(self):
        self.assert_denied(({'a', 'b', 'g'}, {'a', 'b'}))

    def test_superset_denied(self):
        self.assert_denied(({'a', 'b', 'c', 'g'}, {'a', 'b', 'c'}))

    def test_empty_renderers_denied(self):
        self.assert_denied(({'g'}, set()))

    def test_no_original_denied(self):
        self.assert_denied(({'c', 'g'}, {'c'}), original=frozenset())

    def test_role_change_only_denied(self):
        # a remains a child (now non-renderer); no original is absent from children.
        self.assert_denied(({'a', 'b', 'c'}, {'b', 'c'}))

    def test_renderers_not_subset_of_children_denied(self):
        self.assert_denied(({'c', 'g'}, {'c', 'd'}))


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
