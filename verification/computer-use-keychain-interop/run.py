#!/usr/bin/env python3
"""Compile only by default; no store/interaction APIs without an explicit approved live mode."""
import argparse
import os
from pathlib import Path
import queue
import resource
import signal
import subprocess
import sys
import tempfile
import threading
import time
import uuid

ROOT = Path(__file__).resolve().parent


def stop(p):
    if p.poll() is None:
        try:
            os.killpg(p.pid, signal.SIGTERM)
        except ProcessLookupError:
            pass
        try:
            p.wait(timeout=5)
        except subprocess.TimeoutExpired:
            try:
                os.killpg(p.pid, signal.SIGKILL)
            except ProcessLookupError:
                pass
            p.wait(timeout=5)


def bounded(argv, env, seconds=60):
    p = subprocess.Popen(argv, cwd=ROOT, env=env, start_new_session=True,
                         stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
    try:
        out, _ = p.communicate(timeout=seconds)
    except BaseException:
        stop(p)
        out, _ = p.communicate(timeout=5)
        print(out, end='', flush=True)
        raise
    print(out, end='', flush=True)
    if p.returncode:
        raise RuntimeError('bounded child failed')


def trial(binary, dll, env):
    service = 'cercano.computeruse-interop.service.' + str(uuid.uuid4())
    account = 'cercano.computeruse-interop.account.' + str(uuid.uuid4())
    print(f'selectors class=generic-password synchronizable=false service={service} account={account}', flush=True)
    creator = worker = None
    completed = False
    lines = queue.Queue()
    def drain(p):
        for line in p.stdout:
            print('creator: ' + line, end='', flush=True)
            lines.put(line.rstrip('\n'))
        lines.put('EOF')
    try:
        creator = subprocess.Popen([str(binary), '--run-approved', service, account],
            cwd=ROOT, env=env, start_new_session=True, stdin=subprocess.PIPE,
            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
        reader = threading.Thread(target=drain, args=(creator,), daemon=True)
        reader.start()
        deadline = time.monotonic() + 10
        while True:
            line = lines.get(timeout=max(0, deadline-time.monotonic()))
            if line == 'READY':
                break
            if line == 'EOF':
                raise RuntimeError('creator did not establish ownership; worker NOT started')
        worker = subprocess.Popen(['dotnet', str(dll), '--run-approved', service, account],
            cwd=ROOT, env=env, start_new_session=True, stdout=subprocess.PIPE,
            stderr=subprocess.STDOUT, text=True)
        output, _ = worker.communicate(timeout=10)
        print(output, end='', flush=True)
        creator.stdin.write('DONE\n' if worker.returncode == 0 else 'FAIL\n')
        creator.stdin.flush()
        creator.stdin.close()
        creator.wait(timeout=10)
        reader.join(timeout=2)
        if worker.returncode or creator.returncode:
            raise RuntimeError('interop blocked/failed; no permissions workaround')
        completed = True
        print('interop=PASS', flush=True)
    finally:
        # Stop peer BEFORE creator cleanup: never race update against delete.
        if worker is not None:
            stop(worker)
        if creator is not None:
            if creator.poll() is None:
                try:
                    creator.stdin.write('FAIL\n'); creator.stdin.flush(); creator.stdin.close()
                except (BrokenPipeError, ValueError):
                    pass
                try:
                    creator.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    stop(creator)
            reader.join(timeout=2)
        if not completed:
            print(f'BLOCKED/INDETERMINATE: retain exact selectors service={service} account={account}; '
                  'review creator delete/missing-after evidence; no retry/delete/ACL change.', flush=True)


def dotnet_trial(dll, env):
    service = 'cercano.computeruse-interop.service.' + str(uuid.uuid4())
    account = 'cercano.computeruse-interop.account.' + str(uuid.uuid4())
    print(f'selectors class=generic-password synchronizable=false service={service} account={account}', flush=True)
    completed = False
    try:
        bounded(['dotnet', str(dll), '--run-dotnet-approved', service, account], env, 10)
        completed = True
    finally:
        if not completed:
            print(f'BLOCKED/INDETERMINATE: retain exact selectors service={service} account={account}; '
                  'review dotnet delete/missing-after and interaction restoration evidence; '
                  'no retry/delete/ACL change.', flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument('--compile-only', action='store_true')
    mode.add_argument('--self-test', action='store_true')
    mode.add_argument('--continuity-self-test', action='store_true',
                      help='pure fake phase tests only; no native continuity runner exists')
    mode.add_argument('--run-approved', action='store_true')
    mode.add_argument('--run-dotnet-approved', action='store_true')
    args = parser.parse_args()
    if args.continuity_self_test:
        bounded([sys.executable, '-B', '-m', 'unittest', '-v', 'test_continuity'],
                dict(os.environ), 10)
        return
    if sys.platform != 'darwin':
        parser.error('macOS installed SDK required')
    resource.setrlimit(resource.RLIMIT_CORE, (0, 0))
    with tempfile.TemporaryDirectory(prefix='.build-', dir=ROOT) as temp:
        build = Path(temp)
        env = dict(os.environ, GOTOOLCHAIN='local', GOPROXY='off', GOSUMDB='off',
                   GOWORK='off', CGO_ENABLED='1', GOCACHE=str(build/'go-cache'),
                   GOMODCACHE=str(build/'go-mod'), GOTMPDIR=str(build/'go-tmp'),
                   DOTNET_CLI_HOME=str(build/'dotnet-home'), DOTNET_CLI_TELEMETRY_OPTOUT='1',
                   DOTNET_SKIP_FIRST_TIME_EXPERIENCE='1', DOTNET_NOLOGO='1',
                   DOTNET_EnableDiagnostics='0', DOTNET_DbgEnableMiniDump='0',
                   NUGET_PACKAGES=str(build/'nuget'))
        (build/'go-tmp').mkdir()
        binary = build/'creator'
        bounded(['go', 'build', '-o', str(binary), '.'], env, 120)
        props = ['-p:BaseIntermediateOutputPath='+str(build/'obj')+'/',
                 '-p:OutputPath='+str(build/'net')+'/', '-p:NuGetAudit=false']
        bounded(['dotnet', 'restore', 'dotnet/Interop.csproj', '--configfile',
                 str(ROOT/'NuGet.Config'), *props], env)
        bounded(['dotnet', 'build', 'dotnet/Interop.csproj', '--no-restore', *props], env)
        dll = build/'net/Interop.dll'
        print('compile=PASS (Go cgo + independent .NET P/Invoke)', flush=True)
        if args.self_test:
            bounded([sys.executable, '-B', '-m', 'unittest', '-v', 'test_continuity'], env, 10)
            bounded(['go', 'test', '-count=1', '-timeout=20s', './...'], env, 120)
            bounded(['dotnet', str(dll), '--self-test'], env, 10)
        elif args.run_dotnet_approved:
            dotnet_trial(dll, env)
        elif args.run_approved:
            trial(binary, dll, env)
        else:
            print('compile-only: consumers NOT executed; no store or interaction calls')


if __name__ == '__main__':
    # SIGTERM follows the same bounded child-termination funnel as Ctrl-C.
    def interrupted(_sig, _frame):
        raise KeyboardInterrupt()
    signal.signal(signal.SIGTERM, interrupted)
    try:
        main()
    except (RuntimeError, subprocess.SubprocessError, queue.Empty, KeyboardInterrupt):
        sys.exit('BLOCKED/FAIL: bounded operation failed/interrupted; retain live selectors if printed')
