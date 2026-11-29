"""Fault probes use virtual PIDs/FDs only: no real child can be abandoned."""
import unittest
from contextlib import ExitStack
from unittest.mock import Mock, patch
import ownership


class FailureTests(unittest.TestCase):
    def owner(self):
        p = ownership.Owned.__new__(ownership.Owned)
        p.pid, p.witness = 123, 456
        p.reaped, p.exited, p.result, p.status = False, False, None, None
        p.failed = False
        p.kq = Mock()
        p.kq.control.return_value = [object()]
        return p

    def test_close_operational_faults_are_static_sticky_and_finish_both(self):
        for operation in ('observe', 'select', 'read', 'waitpid', 'fd_close', 'kq_close', 'kill'):
            with self.subTest(operation=operation), ExitStack() as s:
                p = self.owner()
                other = Mock(status=0)
                kill = s.enter_context(patch.object(ownership.os, 'killpg'))
                fdclose = s.enter_context(patch.object(ownership.os, 'close'))
                sel = s.enter_context(patch.object(ownership.select, 'select', return_value=([456], [], [])))
                read = s.enter_context(patch.object(ownership.os, 'read', return_value=b''))
                wait = s.enter_context(patch.object(ownership.os, 'waitpid', return_value=(123, 0)))
                target = {'observe': p.kq.control, 'select': sel, 'read': read,
                          'waitpid': wait, 'fd_close': fdclose, 'kq_close': p.kq.close, 'kill': kill}[operation]
                target.side_effect = OSError('private detail')
                self.assertFalse(ownership.finish(p, other, True))
                other.close.assert_called_once()
                fdclose.assert_called_once_with(456)
                p.kq.close.assert_called_once()
                with self.assertRaisesRegex(ownership.CleanupFailed, '^owned_cleanup_failed$'):
                    p.close()
                kill.assert_called_once()

    def test_observe_fault_is_static_and_sticky(self):
        p = self.owner()
        p.kq.control.side_effect = OSError('private detail')
        with self.assertRaisesRegex(ownership.CleanupFailed, '^owned_cleanup_failed$'):
            p.observe(0)
        with patch.object(ownership.os, 'killpg'), patch.object(ownership.os, 'close'), \
                patch.object(ownership.os, 'waitpid', return_value=(123, 0)), \
                patch.object(ownership.select, 'select', return_value=([456], [], [])), \
                patch.object(ownership.os, 'read', return_value=b''):
            p.kq.control.side_effect = None
            with self.assertRaises(ownership.CleanupFailed):
                p.close()

    def test_staged_acquisition_and_rollback_faults(self):
        for fault in ('kqueue', 'pipe1', 'pipe2', 'fork', 'registration', 'select', 'read', 'write', 'kill', 'wait', 'close', 'kq_close'):
            with self.subTest(fault=fault), ExitStack() as s:
                kq = Mock()
                kq.control.side_effect = OSError('registration')
                make = s.enter_context(patch.object(ownership.select, 'kqueue', return_value=kq))
                pipe = s.enter_context(patch.object(ownership.os, 'pipe', side_effect=[(10, 11), (12, 13)]))
                fork = s.enter_context(patch.object(ownership.os, 'fork', return_value=123))
                close = s.enter_context(patch.object(ownership.os, 'close'))
                kill = s.enter_context(patch.object(ownership.os, 'kill'))
                wait = s.enter_context(patch.object(ownership.os, 'waitpid', return_value=(123, 0)))
                sel = s.enter_context(patch.object(ownership.select, 'select', return_value=([12], [], [])))
                read = s.enter_context(patch.object(ownership.os, 'read', return_value=b'R'))
                write = s.enter_context(patch.object(ownership.os, 'write', return_value=1))
                group = s.enter_context(patch.object(ownership.os, 'killpg'))
                if fault == 'kqueue': make.side_effect = OSError('private')
                if fault == 'pipe1': pipe.side_effect = OSError('private')
                if fault == 'pipe2': pipe.side_effect = [(10, 11), OSError('private')]
                if fault == 'fork': fork.side_effect = OSError('private')
                if fault == 'kill': kill.side_effect = OSError('private')
                if fault == 'wait': wait.side_effect = OSError('private')
                if fault == 'close': close.side_effect = OSError('private')
                if fault == 'kq_close': kq.close.side_effect = OSError('private')
                if fault == 'select': sel.side_effect = OSError('private')
                if fault == 'read': read.side_effect = OSError('private')
                if fault == 'write':
                    kq.control.side_effect = None
                    write.side_effect = OSError('private')
                with self.assertRaisesRegex(ownership.CleanupFailed, '^owned_cleanup_failed$'):
                    ownership.Owned(lambda _: None)
                expected = [] if fault in ('kqueue', 'pipe1') else [10, 11]
                if fault not in ('kqueue', 'pipe1', 'pipe2'): expected += [12, 13]
                self.assertCountEqual([c.args[0] for c in close.call_args_list], expected)
                if fault != 'kqueue': kq.close.assert_called_once()
                if fault not in ('kqueue', 'pipe1', 'pipe2', 'fork'):
                    kill.assert_called_once()
                    wait.assert_called()
                if fault == 'write': group.assert_called_once()
                else: group.assert_not_called()

    def test_finish_defensively_attempts_second_owner_on_oserror(self):
        first, second = Mock(status=0), Mock()
        first.close.side_effect = OSError('private')
        self.assertFalse(ownership.finish(first, second, True))
        second.close.assert_called_once()

    def test_finish_attempts_second_owner_on_unexpected_interruption(self):
        first, second = Mock(status=0), Mock()
        first.close.side_effect = RuntimeError('unexpected')
        with self.assertRaises(RuntimeError):
            ownership.finish(first, second, True)
        second.close.assert_called_once()

    def test_rollback_nonexiting_child_is_bounded_and_releases_resources(self):
        # Virtual child cannot exit; no real process is created or signalled.
        with ExitStack() as s:
            kq = Mock()
            kq.control.side_effect = OSError('registration')
            s.enter_context(patch.object(ownership.select, 'kqueue', return_value=kq))
            s.enter_context(patch.object(ownership.os, 'pipe', side_effect=[(10, 11), (12, 13)]))
            s.enter_context(patch.object(ownership.os, 'fork', return_value=123))
            close = s.enter_context(patch.object(ownership.os, 'close'))
            kill = s.enter_context(patch.object(ownership.os, 'kill'))
            wait = s.enter_context(patch.object(ownership.os, 'waitpid', return_value=(0, 0)))
            s.enter_context(patch.object(ownership.select, 'select', return_value=([12], [], [])))
            s.enter_context(patch.object(ownership.os, 'read', return_value=b'R'))
            s.enter_context(patch.object(ownership.time, 'monotonic', side_effect=[0, .1, .2, .7]))
            s.enter_context(patch.object(ownership.time, 'sleep'))
            with self.assertRaises(ownership.CleanupFailed):
                ownership.Owned(lambda _: None)
            kill.assert_called_once()
            self.assertEqual(wait.call_count, 3)
            self.assertCountEqual([c.args[0] for c in close.call_args_list], [10, 11, 12, 13])
            kq.close.assert_called_once()


if __name__ == '__main__':
    unittest.main()
