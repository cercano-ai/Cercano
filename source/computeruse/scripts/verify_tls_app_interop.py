#!/usr/bin/env python3
"""Default OFFLINE build/fake checks only. Native run requires explicit bounded-trial opt-in."""
import argparse
import os
import select
import signal
import subprocess
import sys
import time
import tempfile
from common import ROOT, CACHE, GO, DOTNET, ENV, validate


# Wire v1: three bytes (stage ID, mode+1, event ID). Never decode child text.
STAGES = ('arguments', 'runtime-and-temp', 'identity', 'server-start',
          'server-ready', 'mode-start', 'handshake-callback', 'held-observation',
          'released-observation', 'result', 'mode-drain-failed', 'server-exit',
          'mode-verified', 'complete')
DIAGNOSTIC_LIMIT = 384  # 128 records; below POSIX minimum pipe capacity (512)


def diagnostic_summary(data):
    status = 'oversized' if len(data) > DIAGNOSTIC_LIMIT else 'valid'
    last = None
    bounded = data[:DIAGNOSTIC_LIMIT]
    for offset in range(0, len(bounded), 3):
        record = bounded[offset:offset + 3]
        if (len(record) != 3 or not 1 <= record[0] <= len(STAGES)
                or record[1] > 4 or record[2] not in (1, 2)):
            if status != 'oversized':
                status = 'malformed'
            break
        last = (STAGES[record[0] - 1], record[1] - 1,
                'progress' if record[2] == 1 else 'failure')
    if not data:
        status = 'missing'
    detail = 'last=unknown' if last is None else f'last={last[0]} mode={last[1]} event={last[2]}'
    return f'diagnostic={status} {detail}'


def read_diagnostic(reader):
    data = b''
    try:
        while len(data) <= DIAGNOSTIC_LIMIT:
            try:
                part = os.read(reader, DIAGNOSTIC_LIMIT + 1 - len(data))
            except BlockingIOError:
                break
            if not part:
                break
            data += part
        return diagnostic_summary(data)
    except OSError:
        # Keep any valid prefix even if a later read fails; never exception text.
        detail = diagnostic_summary(data).split(' ', 1)[1]
        return 'diagnostic=io-error ' + detail


# Parent-owned diagnostic fields are independent of child progress and acceptance.
PARENT_FIELDS = {
    'failure_phase': ('none', 'setup', 'spawn', 'resource-close', 'registration',
                      'observation', 'signal', 'wait', 'witness', 'witness-select', 'witness-read'),
    'event': ('not-observed', 'exit', 'invalid', 'timeout', 'error'),
    'signal': ('not-attempted', 'sent', 'absent', 'error'),
    'wait': ('not-attempted', 'zero', 'nonzero', 'error'),
    'witness': ('not-observed', 'complete', 'marker-mismatch', 'no-eof',
                'select-error', 'read-error', 'error'),
    'resource_close': ('ok', 'error'),
}


def parent_summary(parent):
    """Fixed shape/vocabulary; no exception, process identifier or witness data."""
    return 'parent ' + ' '.join(
        f'{key}={parent.get(key) if parent.get(key) in values else "unknown"}'
        for key, values in PARENT_FIELDS.items())


class FixtureFailed(Exception):
    def __init__(self, cleanup_confirmed=False, diagnostic="diagnostic=missing last=unknown",
                 parent=None):
        self.cleanup_confirmed = cleanup_confirmed
        self.diagnostic = diagnostic
        self.parent = parent or {}
        super().__init__('fixture failed; residual process status unknown')


def owned_run(command, env, observe_timeout=60):
    """Darwin only. NOTE_EXIT does not reap; final group signal precedes sole wait.

    The inherited pipe witnesses cooperating .NET AND Go children (Go writes G).
    EOF after the final signal covers nested Go without process enumeration.
    Failures are sticky; never turn unknown residual state into PASS.
    """
    process = None
    kq = None
    reader = writer = None
    diagnostic_reader = diagnostic_writer = None
    diagnostic = "diagnostic=missing last=unknown"
    clean = False
    status = None
    valid = False
    failed = False
    # Fixed keys and fixed vocabulary only; never retain exception or witness bytes.
    parent = dict(failure_phase='none', event='not-observed', signal='not-attempted',
                  wait='not-attempted', witness='not-observed', resource_close='ok')
    phase = 'setup'
    def note_failure(where):
        if parent['failure_phase'] == 'none':
            parent['failure_phase'] = where
    try:
        kq = select.kqueue()  # setup failure before spawn owns no process
        reader, writer = os.pipe()
        diagnostic_reader, diagnostic_writer = os.pipe()
        os.set_blocking(diagnostic_reader, False)
        child_env = env.copy()
        child_env['TLS_FIXTURE_WITNESS_FD'] = str(writer)
        child_env['TLS_FIXTURE_DIAGNOSTIC_FD'] = str(diagnostic_writer)
        phase = 'spawn'
        process = subprocess.Popen([str(x) for x in command], env=child_env,
                                   start_new_session=True, pass_fds=(writer, diagnostic_writer),
                                   stdout=subprocess.DEVNULL,
                                   # Runtime fatal diagnostics bypass managed catch.
                                   # Discard at the OS boundary: zero retained bytes,
                                   # no pipe backpressure, threads or raw log files.
                                   # Only fixed owner text and allowlisted records
                                   # from the separate advisory pipe are reported.
                                   stderr=subprocess.DEVNULL)
        phase = 'resource-close'
        os.close(writer)
        writer = None
        os.close(diagnostic_writer)
        diagnostic_writer = None
        phase = 'setup'
        os.set_blocking(reader, False)
        phase = 'registration'
        kq.control([select.kevent(process.pid, filter=select.KQ_FILTER_PROC,
                    flags=select.KQ_EV_ADD | select.KQ_EV_ONESHOT,
                    fflags=select.KQ_NOTE_EXIT)], 0, 0)
        # No poll/wait/communicate here: keep PID reserved until final signals.
        phase = 'observation'
        events = kq.control(None, 1, observe_timeout)
        valid = (bool(events) and events[0].ident == process.pid
                 and events[0].filter == select.KQ_FILTER_PROC
                 and bool(events[0].fflags & select.KQ_NOTE_EXIT)
                 and not (events[0].flags & select.KQ_EV_ERROR))
        parent['event'] = 'exit' if valid else ('invalid' if events else 'timeout')
        if not valid:
            note_failure('observation')
    except BaseException:
        failed = True
        note_failure(phase)
        if phase in ('registration', 'observation'):
            parent['event'] = 'error'
        if phase == 'resource-close':
            parent['resource_close'] = 'error'
    finally:
        if writer is not None:
            try:
                os.close(writer)
            except OSError:
                failed = True
                parent['resource_close'] = 'error'
                note_failure('resource-close')
        if process is not None:
            # Even failed registration / interruption must attempt cleanup.
            try:
                os.killpg(process.pid, signal.SIGKILL)
                parent['signal'] = 'sent'
            except ProcessLookupError:
                parent['signal'] = 'absent'
            except BaseException:
                failed = True
                parent['signal'] = 'error'
                note_failure('signal')
            try:
                # Sole reaping operation. NEVER signal this PID after this call,
                # even when wait raises or is interrupted.
                phase = 'wait'
                status = process.wait(timeout=3)
                parent['wait'] = 'zero' if status == 0 else 'nonzero'
                if status != 0:
                    note_failure('wait')
                phase = 'witness'
                parent['witness'] = 'no-eof'
                deadline = time.monotonic() + 1
                witness = b''
                eof = False
                while time.monotonic() < deadline:
                    phase = 'witness-select'
                    if select.select([reader], [], [], 0.05)[0]:
                        phase = 'witness-read'
                        data = os.read(reader, 64)
                        if not data:
                            eof = True
                            break
                        witness += data
                        if len(witness) > 16:
                            break
                clean = eof and witness == b'G'
                parent['witness'] = ('complete' if clean else
                                     'marker-mismatch' if eof else 'no-eof')
                if not clean:
                    note_failure('witness')
            except BaseException:
                failed = True
                note_failure(phase)
                if phase == 'wait':
                    parent['wait'] = 'error'
                else:
                    parent['witness'] = ('select-error' if phase == 'witness-select'
                                         else 'read-error' if phase == 'witness-read'
                                         else 'error')
        # Independent bounded advisory channel, never cleanup evidence. Read only
        # after final signaling/wait; a missing EOF does not change witness rules.
        if diagnostic_writer is not None:
            try:
                os.close(diagnostic_writer)
            except OSError:
                pass
        if diagnostic_reader is not None:
            diagnostic = read_diagnostic(diagnostic_reader)
            try:
                os.close(diagnostic_reader)
            except OSError:
                pass
        if reader is not None:
            try:
                os.close(reader)
            except OSError:
                failed = True
                parent['resource_close'] = 'error'
                note_failure('resource-close')
        if kq is not None:
            try:
                kq.close()
            except OSError:
                failed = True
                parent['resource_close'] = 'error'
                note_failure('resource-close')
    if failed or not valid or not clean or status != 0:
        raise FixtureFailed(cleanup_confirmed=clean and not failed, diagnostic=diagnostic,
                            parent=parent) from None
    return diagnostic  # advisory only; never part of the PASS predicate


def native_run(command, env):
    """Own only this private directory; never remove residual entries."""
    directory = tempfile.mkdtemp(prefix='cu-tls-')
    # mkdtemp creates mode 0700, independent of a permissive umask.
    print(f'native fixture owned temporary directory: {directory}', flush=True)
    child_env = env.copy()
    child_env['TMPDIR'] = directory
    try:
        owned_run(command, child_env)
    except FixtureFailed as failure:
        print(failure.diagnostic, flush=True)
        print(parent_summary(failure.parent), flush=True)
        if failure.cleanup_confirmed:
            report_presence(directory)
        else:
            print(f'process cleanup uncertain; directory retained without inspection: {directory}', flush=True)
        raise SystemExit('native fixture failed; no clean PASS; owned directory retained') from None
    # Inspection is permitted only after the group/witness cleanup barrier.
    if report_presence(directory):
        raise SystemExit('native fixture residue; no clean PASS; owned directory retained')
    try:
        os.rmdir(directory)  # nonrecursive; a late entry also fails closed
    except OSError:
        raise SystemExit(f'owned directory removal failed; no clean PASS: {directory}') from None


def report_presence(directory):
    try:
        with os.scandir(directory) as entries:
            present = next(entries, None) is not None
    except OSError:
        raise SystemExit(f'owned directory inspection failed; no clean PASS: {directory}') from None
    print(f'owned directory entries_present={present}: {directory}', flush=True)
    return present


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--native-approved', action='store_true', help='explicit user-approved synthetic macOS TLS execution')
    parser.add_argument("--accepted-close-barrier", action="store_true", help="fixture experiment; requires --native-approved")
    args = parser.parse_args()
    if args.accepted_close_barrier and not args.native_approved:
        parser.error("--accepted-close-barrier requires --native-approved")
    # Child-only inherited core limit; no stores, TLS, or runtime switch involved.
    import resource
    resource.setrlimit(resource.RLIMIT_CORE, (0, 0))
    validate()  # common.py absolute tool pins and existing offline cache
    # Disable diagnostic attachment/dumps locally, never change common.ENV.
    env = ENV.copy()
    env.update({'DOTNET_EnableDiagnostics': '0', 'DOTNET_DbgEnableMiniDump': '0',
                'COMPlus_DbgEnableMiniDump': '0', 'GOTRACEBACK': 'none'})
    def run(command, cwd=ROOT):
        return subprocess.run([str(x) for x in command], cwd=cwd, env=env, check=True)
    run([GO, 'test', '-mod=readonly', './cmd/tlsappfixture', '-count=1', '-timeout=15s'])
    (CACHE / 'bin').mkdir(exist_ok=True)
    server = CACHE / 'bin/tlsappfixture'
    run([GO, 'build', '-mod=readonly', '-o', server, './cmd/tlsappfixture'])
    project = ROOT / 'dotnet/TlsAppInterop/TlsAppInterop.csproj'
    run([DOTNET, 'restore', project, '--locked-mode', '--configfile', ROOT / 'dotnet/NuGet.Config', '-p:NuGetAudit=false'], cwd=ROOT / 'dotnet')
    run([DOTNET, 'build', project, '--no-restore', '-c', 'Release', '-warnaserror'], cwd=ROOT / 'dotnet')
    assembly = ROOT / 'dotnet/TlsAppInterop/bin/Release/net10.0/TlsAppInterop.dll'
    subprocess.run([str(DOTNET), str(assembly), '--self-test'], cwd=ROOT, env=env, check=True)
    run([sys.executable, '-B', ROOT / 'scripts/test_tls_app_interop.py'])
    if args.native_approved:
        if os.uname().sysname != 'Darwin':
            raise SystemExit('macOS required')
        env['DOTNET_SYSTEM_NET_SECURITY_USENETWORKFRAMEWORK'] = '1'
        import resource
        # Inherited by both cooperating children. No core files even on abort.
        resource.setrlimit(resource.RLIMIT_CORE, (0, 0))
        command = [DOTNET, assembly, '--native-approved', server]
        if args.accepted_close_barrier:
            command.append('--accepted-close-barrier')
        native_run(command, env)
        print('synthetic bounded HTTP/2 preface observation PASS (not RPC acceptance)')
    else:
        print('offline TLS fixture preparation PASS; native TLS NOT executed')


if __name__ == '__main__':
    main()
