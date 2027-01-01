"""Synthetic phase tests, NOT real process or Keychain continuity evidence."""
import hashlib
import unittest
from continuity import Cleanup, Outcome, Phase, Record, Result, Selectors, simulate

S = Selectors('cercano.computeruse-interop.service.12345678-1234-4234-8234-123456789abc',
              'cercano.computeruse-interop.account.abcdefab-1234-4234-8234-123456789abc')
OK = Result(Outcome.SUCCESS, stopped=True)


class FakeOwners:
    """Memory-only store shared by distinct fake owner objects, no IPC or disk."""
    def __init__(self):
        self.store = {}
        self.calls = []
        self.owners = []

    def __call__(self, phase, selectors):
        self.calls.append(phase)
        # Public fixture selectors derive synthetic bytes; never include bytes in assertions.
        value = hashlib.sha256((selectors.service + '\n' + selectors.account + '\nfirst').encode()).digest()
        if phase is Phase.CREATE:
            self.owners.append(object())
            if selectors in self.store:
                return Result(Outcome.FAILED)
            self.store[selectors] = value
            return Result(Outcome.SUCCESS)
        if phase in (Phase.RESTART, Phase.REPLACEMENT):
            self.owners.append(object())
            return Result(Outcome.SUCCESS if self.store.get(selectors) == value else Outcome.FAILED, True)
        if phase is Phase.CLEANUP:
            self.owners.append(object())
            if selectors not in self.store:
                return Result(Outcome.FAILED, True)
            del self.store[selectors]
        return OK


class ContinuityTests(unittest.TestCase):
    def test_success_distinct_fake_owners_same_value(self):
        fake = FakeOwners()
        record = simulate(S, fake)
        self.assertTrue(record.passed)
        self.assertEqual(fake.calls, list(Phase))
        self.assertEqual(len({id(owner) for owner in fake.owners}), 4)
        self.assertFalse(fake.store)
        self.assertEqual(len(record.events), 5)
        # The bounded record contains only selectors, enums and boolean outcomes.
        self.assertNotIn('bytes', repr(record))

    def test_failure_matrix_no_replacement_on_failed_read(self):
        for phase in Phase:
            for outcome in (Outcome.FAILED, Outcome.UNKNOWN):
                for stopped in (False, True):
                    with self.subTest(phase=phase, outcome=outcome, stopped=stopped):
                        calls = []
                        def perform(p, selectors):
                            self.assertEqual(selectors, S)
                            calls.append(p)
                            return Result(outcome, stopped) if p is phase else OK
                        record = simulate(S, perform)
                        self.assertFalse(record.passed)
                        self.assertLessEqual(len(calls), 5)
                        self.assertEqual(len(calls), len(set(calls)))
                        if phase is Phase.CREATE:
                            self.assertFalse(record.owned)
                            self.assertEqual(calls, [Phase.CREATE])
                            self.assertEqual(record.cleanup, Cleanup.UNOWNED)
                        elif not stopped:
                            self.assertEqual(record.cleanup, Cleanup.BLOCKED)
                            self.assertEqual(calls[-1], phase)
                        elif phase is not Phase.CLEANUP:
                            self.assertEqual(calls[-1], Phase.CLEANUP)
                            self.assertEqual(record.cleanup, Cleanup.CONFIRMED)
                        else:
                            self.assertEqual(record.cleanup, Cleanup.RESIDUAL)
                        if phase in (Phase.EXIT, Phase.RESTART):
                            self.assertNotIn(Phase.REPLACEMENT, calls)

    def test_unconfirmed_exit_even_with_success_blocks_next_process(self):
        for phase in (Phase.EXIT, Phase.RESTART, Phase.REPLACEMENT, Phase.CLEANUP):
            record = simulate(S, lambda p, _: Result(Outcome.SUCCESS, p is not phase))
            self.assertFalse(record.passed)
            self.assertEqual(record.cleanup, Cleanup.BLOCKED)
            self.assertEqual(record.events[-1][0], phase)

    def test_exception_or_invalid_reply_never_becomes_ownership_or_retry(self):
        for phase in Phase:
            for throws in (False, True):
                def perform(p, _):
                    if p is phase:
                        if throws:
                            raise RuntimeError('suppressed synthetic diagnostic')
                        return None
                    return OK
                record = simulate(S, perform)
                self.assertFalse(record.passed)
                self.assertEqual(record.events[-1][0], phase)
                self.assertNotIn('diagnostic', repr(record))
                self.assertEqual(record.owned, phase is not Phase.CREATE)

    def test_collision_leaves_existing_fake_item_alone(self):
        fake = FakeOwners()
        fake.store[S] = b'synthetic-existing'
        record = simulate(S, fake)
        self.assertFalse(record.owned)
        self.assertEqual(fake.calls, [Phase.CREATE])
        self.assertTrue(S in fake.store)

    def test_failed_read_never_recreates_or_updates(self):
        fake = FakeOwners()
        def perform(phase, selectors):
            if phase is Phase.RESTART:
                fake.store[selectors] = b'synthetic-corrupt'
            return fake(phase, selectors)
        record = simulate(S, perform)
        self.assertFalse(record.passed)
        self.assertEqual(fake.calls, [Phase.CREATE, Phase.EXIT, Phase.RESTART, Phase.CLEANUP])
        self.assertEqual(record.cleanup, Cleanup.CONFIRMED)

    def test_reorder_replay_terminal_rejected(self):
        record = Record(S)
        for phase in list(Phase)[1:]:
            with self.assertRaises(ValueError):
                record.advance(phase, OK)
        record = record.advance(Phase.CREATE, OK)
        with self.assertRaises(ValueError):
            record.advance(Phase.CREATE, OK)
        terminal = simulate(S, lambda *_: OK)
        for phase in Phase:
            with self.assertRaises(ValueError):
                terminal.advance(phase, OK)

    def test_selector_validation_and_result_types(self):
        for bad in ('', 'production', S.service + '.extra', S.service.upper(),
                    S.service.replace('-4234-', '-1234-'), S.service + '\n'):
            with self.assertRaises(ValueError):
                Selectors(bad, S.account)
        with self.assertRaises(ValueError):
            Selectors(S.service, S.service)
        with self.assertRaises(ValueError):
            Result('success', True)
        with self.assertRaises(ValueError):
            Result(Outcome.SUCCESS, 1)


if __name__ == '__main__':
    unittest.main()
