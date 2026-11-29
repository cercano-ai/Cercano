import os
import signal
import time
import unittest
from unittest.mock import patch
import ownership


def stall(_):
    while True:
        signal.pause()


def early_exit(fd):
    if os.fork() == 0:
        stall(fd)
    # Leader exits; descendant retains witness and owned group.


@unittest.skipUnless(hasattr(ownership.select, 'kqueue'), 'Darwin kqueue required')
class OwnershipTests(unittest.TestCase):
    def test_worker_outcomes_and_sentinel(self):
        sentinel = ownership.Owned(stall)
        try:
            for mode in ('normal', 'crash', 'kill', 'stall', 'init_failed'):
                with self.subTest(mode=mode):
                    transport = ownership.Owned(stall)
                    def worker(_):
                        if mode in ('normal', 'init_failed'):
                            return
                        if mode == 'crash':
                            os._exit(2)
                        if mode == 'kill':
                            os.kill(os.getpid(), signal.SIGKILL)
                        stall(None)
                    w = ownership.Owned(worker)
                    if mode != 'stall':
                        self.assertTrue(w.observe(1))
                        # NOTE_EXIT did not reap the child.
                        self.assertFalse(w.reaped)
                    self.assertEqual(ownership.finish(w, transport, mode == 'normal'), mode == 'normal')
                    self.assertTrue(w.reaped and transport.reaped)
                    with patch.object(ownership.os, 'killpg', side_effect=AssertionError('late signal')):
                        w.close()
                        transport.close()
                    self.assertFalse(sentinel.observe(0))
        finally:
            sentinel.close()

    def test_exited_leader_with_descendant(self):
        p = ownership.Owned(early_exit)
        self.assertTrue(p.observe(1))
        self.assertFalse(p.reaped)
        p.close()
        self.assertTrue(p.result)

    def test_setup_failure_still_cleans_transport(self):
        transport = ownership.Owned(stall)
        try:
            with patch.object(ownership.os, 'fork', side_effect=OSError('private')):
                with self.assertRaises(ownership.CleanupFailed):
                    ownership.Owned(stall)
        finally:
            transport.close()
        self.assertTrue(transport.result)

    def test_bounded_static_failure(self):
        p = ownership.Owned(lambda _: None)
        self.assertTrue(p.observe(1))
        start = time.monotonic()
        with patch.object(ownership.os, 'killpg', side_effect=OSError('private')):
            with self.assertRaisesRegex(ownership.CleanupFailed, '^owned_cleanup_failed$'):
                p.close(.05)
        self.assertLess(time.monotonic() - start, .3)
        self.assertTrue(p.reaped)
        with patch.object(ownership.os, 'killpg', side_effect=AssertionError('late signal')):
            with self.assertRaises(ownership.CleanupFailed):
                p.close()


if __name__ == '__main__':
    unittest.main()
