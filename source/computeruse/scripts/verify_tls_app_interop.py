#!/usr/bin/env python3
"""Default OFFLINE build/fake checks only. Native run requires renewed user approval."""
import argparse
import os
import select
import signal
import subprocess
import sys
import time
from common import ROOT, CACHE, GO, DOTNET, ENV, validate


class FixtureFailed(Exception):
    def __init__(self):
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
    clean = False
    valid = False
    failed = False
    try:
        kq = select.kqueue()  # setup failure before spawn owns no process
        reader, writer = os.pipe()
        child_env = env.copy()
        child_env['TLS_FIXTURE_WITNESS_FD'] = str(writer)
        process = subprocess.Popen([str(x) for x in command], env=child_env,
                                   start_new_session=True, pass_fds=(writer,))
        os.close(writer)
        writer = None
        os.set_blocking(reader, False)
        kq.control([select.kevent(process.pid, filter=select.KQ_FILTER_PROC,
                    flags=select.KQ_EV_ADD | select.KQ_EV_ONESHOT,
                    fflags=select.KQ_NOTE_EXIT)], 0, 0)
        # No poll/wait/communicate here: keep PID reserved until final signals.
        events = kq.control(None, 1, observe_timeout)
        valid = (bool(events) and events[0].ident == process.pid
                 and events[0].filter == select.KQ_FILTER_PROC
                 and bool(events[0].fflags & select.KQ_NOTE_EXIT)
                 and not (events[0].flags & select.KQ_EV_ERROR))
    except BaseException:
        failed = True
    finally:
        if writer is not None:
            try:
                os.close(writer)
            except OSError:
                failed = True
        if process is not None:
            # Even failed registration / interruption must attempt cleanup.
            try:
                os.killpg(process.pid, signal.SIGKILL)
            except ProcessLookupError:
                pass
            except BaseException:
                failed = True
            try:
                # Sole reaping operation. NEVER signal this PID after this call,
                # even when wait raises or is interrupted.
                status = process.wait(timeout=3)
                deadline = time.monotonic() + 1
                witness = b''
                eof = False
                while time.monotonic() < deadline:
                    if select.select([reader], [], [], 0.05)[0]:
                        data = os.read(reader, 64)
                        if not data:
                            eof = True
                            break
                        witness += data
                        if len(witness) > 16:
                            break
                clean = eof and witness == b'G' and status == 0
            except BaseException:
                failed = True
        if reader is not None:
            try:
                os.close(reader)
            except OSError:
                failed = True
        if kq is not None:
            try:
                kq.close()
            except OSError:
                failed = True
    if failed or not valid or not clean:
        raise FixtureFailed() from None


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--native-approved', action='store_true', help='explicit user-approved synthetic macOS TLS execution')
    args = parser.parse_args()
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
        try:
            owned_run([DOTNET, assembly, '--native-approved', server], env)
        except FixtureFailed:
            raise SystemExit('fixture failed; residual process status unknown') from None
        print('synthetic bounded HTTP/2 preface observation PASS (not RPC acceptance)')
    else:
        print('offline TLS fixture preparation PASS; native TLS NOT executed')


if __name__ == '__main__':
    main()
