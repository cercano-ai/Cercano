"""Pure fixture phase model. No native adapter, subprocesses, persistence or secrets.

A record is synthetic test evidence, NEVER a cleanup capability. In particular it
must not be serialized and later accepted as proof of ownership by a native owner.
"""
from dataclasses import dataclass, replace
from enum import Enum
import re


class Phase(Enum):
    CREATE = 'owner-create'
    EXIT = 'owner-exit'
    RESTART = 'restart-read'
    REPLACEMENT = 'replacement-read'
    CLEANUP = 'cleanup'


class Outcome(Enum):
    SUCCESS = 'success'
    FAILED = 'failed'
    UNKNOWN = 'indeterminate'


class Cleanup(Enum):
    UNOWNED = 'not-authorized'
    PENDING = 'pending'
    CONFIRMED = 'confirmed'
    RESIDUAL = 'residual-or-indeterminate'
    BLOCKED = 'blocked-unconfirmed-process-exit'


@dataclass(frozen=True)
class Selectors:
    service: str
    account: str

    def __post_init__(self):
        suffix = r'[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}'
        for kind, value in (('service', self.service), ('account', self.account)):
            if not re.fullmatch(r'cercano\.computeruse-interop\.' + kind + r'\.' + suffix, value):
                raise ValueError('fixture-only exact selectors required')


@dataclass(frozen=True)
class Result:
    outcome: Outcome
    # Independently observed termination, not a PID or a claimed process name.
    stopped: bool = False

    def __post_init__(self):
        if not isinstance(self.outcome, Outcome) or type(self.stopped) is not bool:
            raise ValueError('invalid synthetic result')


@dataclass(frozen=True)
class Record:
    selectors: Selectors
    next_phase: Phase | None = Phase.CREATE
    owned: bool = False
    cleanup: Cleanup = Cleanup.UNOWNED
    events: tuple[tuple[Phase, Result], ...] = ()
    failed: bool = False

    @property
    def passed(self):
        return self.next_phase is None and not self.failed and self.cleanup is Cleanup.CONFIRMED

    def advance(self, phase: Phase, result: Result):
        """At most five events; no retries, reordering, replay, or inferred ownership.

        CREATE success means exact presence-only absence + successful Add, not
        merely a successful read. Each read success includes exact byte comparison,
        no-UI gating/restoration and process exit. CLEANUP success includes one
        exact delete, missing-after, no-UI restoration and cleanup-process exit.
        These are fake assertions only; no native transport validates them here.
        """
        if phase is not self.next_phase or self.next_phase is None:
            raise ValueError('out-of-order or terminal phase')
        if not isinstance(result, Result):
            raise ValueError('invalid synthetic result')
        ok = result.outcome is Outcome.SUCCESS
        record = replace(self, events=self.events + ((phase, result),))
        if phase is Phase.CREATE:
            if not ok:
                return replace(record, next_phase=None, failed=True)
            return replace(record, owned=True, cleanup=Cleanup.PENDING, next_phase=Phase.EXIT)
        # Never start another process (including cleanup) until previous exit is proven.
        if not result.stopped:
            return replace(record, next_phase=None, failed=True, cleanup=Cleanup.BLOCKED)
        if phase is Phase.CLEANUP:
            return replace(record, next_phase=None, failed=self.failed or not ok,
                           cleanup=Cleanup.CONFIRMED if ok else Cleanup.RESIDUAL)
        if not ok:
            return replace(record, next_phase=Phase.CLEANUP, failed=True)
        following = {Phase.EXIT: Phase.RESTART, Phase.RESTART: Phase.REPLACEMENT,
                     Phase.REPLACEMENT: Phase.CLEANUP}
        return replace(record, next_phase=following[phase])


def simulate(selectors: Selectors, perform):
    """Bounded fake orchestration; callback receives public selectors/phase only.

    Callback exceptions are indeterminate, never logged, retried or interpreted as
    absence. Production/native consumers must not be connected to this function.
    Replacement is an explicitly planned alternative owner build reading the SAME
    value, not credential replacement, regrant, or a response to a failed read.
    """
    record = Record(selectors)
    while record.next_phase is not None:
        phase = record.next_phase
        try:
            result = perform(phase, selectors)
            if not isinstance(result, Result):
                result = Result(Outcome.UNKNOWN)
        except Exception:
            result = Result(Outcome.UNKNOWN)
        record = record.advance(phase, result)
    return record
