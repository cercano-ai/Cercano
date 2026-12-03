#!/usr/bin/env python3
"""Offline native qualification of the committed feature source (see native-qualification.md)."""
import argparse
import datetime
import json
import os
from pathlib import Path
import platform
import shlex
import shutil
import signal
import socket
import subprocess as sp
import tempfile

BRANCH = 'feat/ownership-lifecycle-outcomes'
SERVER = 'source/server'
CLI = 'source/clients/cli'
SB = '/usr/bin/sandbox-exec'
PATH = '/usr/bin:/bin:/usr/sbin:/sbin'
FIXED_PORTS = {53, 443, 2375, 2376, 5000, 5353, 7000, 7679, 8372, 8765, 11434}

# Only connect to sentinels owned by this runner; never probe an installed host.
PROBE = r'''
require 'socket'
outside, sock, port, pid = ARGV

def denied
  begin
    yield
  rescue Errno::EPERM, Errno::EACCES
    return
  end
  abort 'expected sandbox denial'
end

denied { File.read(outside) }
denied { File.open(outside, 'a') {} }
denied { UNIXSocket.new(sock) }
denied { TCPSocket.new('127.0.0.1', port.to_i) }
denied { Process.kill('TERM', pid.to_i) }
child = spawn('/bin/sleep', '60')
Process.kill('TERM', child)
Process.wait(child)
abort 'fixture child was not signaled' unless $?.signaled?
File.write(ENV.fetch('HOME') + '/control', 'private')
UNIXServer.open(ENV.fetch('TMPDIR') + '/control.sock') { |s| UNIXSocket.new(s.path).close }
TCPServer.open('127.0.0.1', 0) { |s| TCPSocket.new('127.0.0.1', s.addr[1]).close }
puts 'file, socket and signal controls passed'
'''


def output(*argv, **kw):
    return sp.check_output(argv, text=True, stdin=sp.DEVNULL, **kw).strip()


def now():
    return datetime.datetime.now(datetime.timezone.utc).isoformat(timespec='seconds')


def ports(raw, proto):
    if 'Local Address' not in raw:
        raise RuntimeError(f'unrecognized netstat {proto} output')
    for line in raw.splitlines():
        cols = line.split()
        if cols and cols[0].startswith(proto) and (proto == 'udp' or cols[-1] == 'LISTEN'):
            port = cols[3].rsplit('.', 1)[-1]
            if port != '*':
                yield int(port)


def path_rule(operation, *paths, filter_name='subpath'):
    return '(' + operation + ''.join(f' ({filter_name} {json.dumps(str(p), ensure_ascii=False)})' for p in paths) + ')\n'


class Runner:
    def __init__(self, root, go, goroot, modcache, xcode, clang, sdk):
        self.root, self.go, self.modcache = root, go, modcache
        self.xcode, self.clang, self.sdk = xcode, clang, sdk
        self.goroot = goroot
        self.cache, self.bin, self.source, self.logs = (root / d for d in ('cache', 'bin', 'src', 'logs'))
        for path in (self.cache, self.bin, self.source, self.logs):
            path.mkdir()
        # Keep the aliases outside any sandbox-writable tree. Only expose named
        # tools from the developer directory already readable by the profile.
        self.tools = root / 'tools'
        self.tools.mkdir()
        targets = []
        for name, installed in (('git', xcode / 'usr/bin/git'),
                                ('cc', clang), ('clang', clang),
                                ('python3', xcode / 'usr/bin/python3')):
            target = installed.resolve()
            if xcode not in target.parents or not target.is_file() or not os.access(target, os.X_OK):
                raise RuntimeError(f'{name}: expected an executable inside {xcode}, got {target}')
            (self.tools / name).symlink_to(target)
            targets.append(f'{name}\t{target}\n')
        (self.logs / 'tool-paths.tsv').write_text(''.join(targets))
        self.denied = set(FIXED_PORTS)
        self.failed = False
        self.phase_number = 0
        self.results = self.logs / 'results.tsv'
        self.results.write_text('step\tcommand_exit\tresult\tstarted_utc\tended_utc\n')

    def record(self, name, code, result, started):
        with self.results.open('a') as f:
            print(name, code, result, started, now(), sep='\t', file=f)
        print(f'{name}: {result} (command exit {code})', flush=True)
        self.failed |= result != 'pass'

    def profile(self, name, phase, build):
        for proto in ('tcp', 'udp'):
            raw = output('/usr/sbin/netstat', '-an', '-p', proto)
            (self.logs / f'{name}.{proto}').write_text(raw + '\n')
            self.denied.update(ports(raw, proto))
        profile = self.logs / f'{name}.sb'
        rules = '''(version 1)
(allow default)
(deny file-read-data file-map-executable file-write*)
(deny network*)
(deny mach-lookup)
(deny signal)
(allow signal (target same-sandbox))
'''
        rules += path_rule('allow file-read-data file-map-executable', '/System', '/usr/bin', '/usr/sbin', '/usr/lib', '/usr/libexec', '/bin', '/sbin', self.xcode, self.goroot, self.modcache, self.source, self.cache, self.bin, phase)
        rules += path_rule('allow file-read-data', '/', '/private/etc/hosts', '/private/etc/services', '/private/etc/protocols', '/private/etc/localtime', '/dev/null', '/dev/urandom', '/dev/random', filter_name='literal')
        rules += path_rule('allow file-write*', phase, self.cache, *([self.bin] if build else []))
        rules += path_rule('allow file-write-data', '/dev/null', '/dev/tty', filter_name='literal')
        if not build:
            rules += f'''(allow network-bind (local ip "localhost:*"))
(allow network-inbound network-outbound (local ip "localhost:*") (remote ip "localhost:*"))
(allow network-bind network-inbound network-outbound (local unix-socket (subpath "{phase}")) (remote unix-socket (subpath "{phase}")))
'''
            rules += ''.join(f'(deny network-outbound (remote ip "localhost:{port}"))\n' for port in sorted(self.denied))
        profile.write_text(rules)
        return profile

    def run(self, name, module, args, *, bridge=None, build=False, tests=None, timeout=1200):
        # The fixture needs room below its 38-byte worker resource root budget.
        self.phase_number += 1
        phase = self.root / str(self.phase_number)
        phase.mkdir()
        dirs = {'HOME': 'h', 'TMPDIR': 't', 'XDG_CONFIG_HOME': 'c', 'XDG_DATA_HOME': 'd',
                'XDG_CACHE_HOME': 'x', 'XDG_STATE_HOME': 's', 'XDG_RUNTIME_DIR': 'r',
                'CERCANO_CLOSE_PROBE_WORKER_BASE': 'w'}
        env = {k: str(phase / d) for k, d in dirs.items()}
        for path in env.values():
            Path(path).mkdir()
        env['CERCANO_WORKER_TEST_FIXTURE_BASE'] = env['CERCANO_CLOSE_PROBE_WORKER_BASE']
        env.update(PATH=f'{self.goroot}/bin:{self.tools}:{PATH}', CC=str(self.clang), SDKROOT=str(self.sdk),
                   DEVELOPER_DIR=str(self.xcode), CGO_ENABLED='1', CERCANO_DISABLE_CREDENTIALS='1',
                   GOENV='off', GOWORK='off', GOTOOLCHAIN='local', GOPROXY='off', GOSUMDB='off',
                   GOVCS='*:off', GOTELEMETRY='off', GOFLAGS='-mod=readonly -buildvcs=false',
                   GOMODCACHE=str(self.modcache), GOCACHE=str(self.cache),
                   GIT_CONFIG_NOSYSTEM='1', GIT_CONFIG_GLOBAL='/dev/null', GIT_TERMINAL_PROMPT='0')
        if bridge:
            env['CERCANO_RESUME_PROBE_BINARY'] = str(bridge)
        profile = self.profile(name, phase, build)
        if not build:
            # Profile generation refreshes the accumulated deny set first.
            env['CERCANO_TEST_DENIED_LOOPBACK_PORTS'] = ','.join(map(str, sorted(self.denied)))
        argv = [SB, '-f', str(profile), *map(str, args)]
        cwd = self.source / module
        prefix = self.logs / name
        prefix.with_suffix('.command').write_text(
            'cd ' + shlex.quote(str(cwd)) + '\n' + shlex.join(['/usr/bin/env', '-i',
                *(f'{k}={v}' for k, v in env.items()), *argv]) + '\n')
        started = now()
        print(f'{name}: running', flush=True)
        stdout = prefix.with_suffix('.jsonl' if tests is not None else '.stdout')
        with stdout.open('w') as out, prefix.with_suffix('.stderr').open('w') as err:
            with sp.Popen(argv, cwd=cwd, env=env, stdin=sp.DEVNULL, stdout=out, stderr=err,
                          start_new_session=True) as child:
                try:
                    code = child.wait(timeout=timeout)
                except (sp.TimeoutExpired, KeyboardInterrupt) as exc:
                    # Only signal the new session's group, while its leader is unreaped.
                    try:
                        os.killpg(child.pid, signal.SIGKILL)
                    except ProcessLookupError:
                        pass
                    code = child.wait()
                    prefix.with_suffix('.exit').write_text(f'{code}\n')
                    interrupted = isinstance(exc, KeyboardInterrupt)
                    self.record(name, code, 'interrupted' if interrupted else 'watchdog-timeout', started)
                    if interrupted:
                        raise
                    return False
        prefix.with_suffix('.exit').write_text(f'{code}\n')
        result = 'fail' if code else 'pass'
        if tests is not None:
            events = {'pass': [], 'fail': [], 'skip': []}
            invalid = 0
            for line in stdout.read_text(errors='replace').splitlines():
                try:
                    event = json.loads(line)
                except ValueError:
                    invalid += 1
                    continue
                if event.get('Action') in events:
                    events[event['Action']].append((event.get('Package', ''), event.get('Test', '')))
            for action in ('fail', 'skip'):
                prefix.with_suffix(f'.{action}.tsv').write_text(''.join(f'{p}\t{t}\n' for p, t in events[action]))
            print(f'  {len(events["fail"])} fail events, {len(events["skip"])} skip events', flush=True)
            if not code:
                passed = {t for _, t in events['pass']}
                if invalid or events['fail'] or not any(not t for _, t in events['pass']):
                    result = 'incomplete-json-results'
                elif tests and (events['skip'] or not set(tests) <= passed):
                    result = 'required-tests-missing-or-skipped'
        leftover = list(Path(env['CERCANO_CLOSE_PROBE_WORKER_BASE']).iterdir())
        prefix.with_suffix('.worker-base').write_text(''.join(f'{p}\n' for p in leftover))
        if leftover and result == 'pass':
            result = 'worker-paths-left-behind'
        self.record(name, code, result, started)
        return result == 'pass'

    def preflight(self):
        sentinel = self.logs / 'sentinel'
        sentinel.write_text('not live data')
        sock = str(self.logs / 'outside.sock')
        # These processes and sockets belong to the runner, not a host under test.
        with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as tcp, socket.socket(socket.AF_UNIX) as unix:
            tcp.bind(('127.0.0.1', 0))
            tcp.listen()
            unix.bind(sock)
            unix.listen()
            try:
                with sp.Popen(['/bin/sleep', '90'], start_new_session=True, stdin=sp.DEVNULL) as child:
                    try:
                        return self.run('preflight', '', ['/usr/bin/ruby', '--disable-gems', '-e', PROBE, '--',
                                        sentinel, sock, tcp.getsockname()[1], child.pid], timeout=30)
                    finally:
                        if child.poll() is None:
                            child.terminate()
            finally:
                Path(sock).unlink()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--full', action='store_true', help='also run server then CLI full suites')
    parser.add_argument('--go', default='go', help='installed Go executable (default: go on PATH)')
    parser.add_argument('--modcache', type=Path, help='pre-populated, read-only Go module cache')
    args = parser.parse_args()
    if platform.system() != 'Darwin' or os.geteuid() == 0 or not os.access(SB, os.X_OK):
        parser.error('requires non-root macOS with sandbox-exec')
    repo = Path(output('/usr/bin/git', 'rev-parse', '--show-toplevel'))
    branch = output('/usr/bin/git', 'branch', '--show-current')
    if branch != BRANCH or not (repo / '.git').is_file():
        parser.error(f'run only in the existing linked worktree for {BRANCH}')
    if output('/usr/bin/git', 'status', '--porcelain', '--untracked-files=no', cwd=repo):
        parser.error('tracked source must be clean; the runner uses only committed HEAD')
    sha = output('/usr/bin/git', 'rev-parse', 'HEAD', cwd=repo)
    go = shutil.which(args.go)
    if not go:
        parser.error('missing installed Go executable')
    go = Path(go).resolve(strict=True)
    goenv = {'PATH': PATH, 'HOME': os.environ['HOME'], 'GOENV': 'off', 'GOTOOLCHAIN': 'local', 'GOWORK': 'off'}
    goroot = Path(output(go, 'env', 'GOROOT', env=goenv)).resolve(strict=True)
    modcache = (args.modcache or Path(output(go, 'env', 'GOMODCACHE', env=goenv))).resolve(strict=True)
    xcode = Path(output('/usr/bin/xcode-select', '-p')).resolve(strict=True)
    clang = Path(output('/usr/bin/xcrun', '--find', 'clang')).resolve(strict=True)
    sdk = Path(output('/usr/bin/xcrun', '--show-sdk-path')).resolve(strict=True)
    os.umask(0o077)
    root = Path(tempfile.mkdtemp(prefix='oq.', dir='/private/tmp'))
    print(f'{branch} {sha}\nEvidence: {root}/logs', flush=True)
    r = Runner(root, go, goroot, modcache, xcode, clang, sdk)
    (r.logs / 'revision').write_text(f'{branch}\n{sha}\n{repo}\n{output(go, "version", env=goenv)}\n'
                                      f'{output("/usr/bin/sw_vers")}\nfull={args.full}\n')
    archive = root / 'head.tar'
    sp.run(['/usr/bin/git', 'archive', '--format=tar', '-o', archive, sha], cwd=repo, check=True)
    (r.logs / 'archive.sha256').write_text(output('/usr/bin/shasum', '-a', '256', archive) + '\n')
    sp.run(['/usr/bin/tar', '-xf', archive, '-C', r.source], check=True)
    if not r.preflight():
        print('Sandbox preflight failed; refusing all builds/tests.', flush=True)
        return 1
    for name, module, package in [('server-build', SERVER, './cmd/cercano'), ('cli-build', CLI, '.')]:
        r.run(name, module, [go, 'build', '-trimpath', '-ldflags', f'-X main.version={sha[:12]}',
                             '-o', r.bin / name, package], build=True)
    ordinary = ['TestOrdinaryCloseJourney']
    pending = ['TestReopenTerminalCloseDeadline']
    server_pending = ['TestCutoverFixtureListener', 'TestResumeTerminalCloseOverlap', 'TestResumeCloseObservationPolicy',
                      'TestResumePreAuthTimeoutMatrix', 'TestObserveTerminalClose',
                      'TestObserveTerminalCloseSelection', 'TestObserveTerminalCloseEviction',
                      'TestObserveTerminalClosePreservesReceipt', 'TestObserveTerminalCloseLiveEviction']
    for suffix, flags in [('', []), ('-race', ['-race'])]:
        bridge = r.bin / ('bridge' + suffix)
        built = r.run('bridge-build' + suffix, SERVER, [go, 'test', *flags, '-c', '-o', bridge, './cmd/cercano'], build=True)
        for name, cases in [('ordinary', ordinary), ('pending', pending)]:
            if built:
                r.run(name + suffix, CLI, [go, 'test', *flags, '-json', './internal/ui', '-run',
                      '^(' + '|'.join(cases) + ')$', '-count=1', '-timeout=120s'], bridge=bridge, tests=cases)
            else:
                r.record(name + suffix, '-', 'blocked-by-bridge-build', now())
        r.run('server-pending' + suffix, SERVER, [go, 'test', *flags, '-json', './internal/server', '-run',
              '^(' + '|'.join(server_pending) + ')$', '-count=1', '-timeout=120s'], tests=server_pending)
    if args.full:
        for name, module in [('server-full', SERVER), ('cli-full', CLI)]:
            r.run(name, module, [go, 'test', '-json', './...', '-count=1', '-timeout=10m'], tests=[])
    processes = output('/bin/ps', '-axo', 'pid=,command=')
    residual = [line for line in processes.splitlines() if f'{root}/' in line]
    (r.logs / 'process.postcheck').write_text('\n'.join(residual))
    if residual:
        r.record('process-postcheck', '-', 'possible-test-processes-left-behind', now())
    print(f'Results: {r.results}', flush=True)
    return int(r.failed)


if __name__ == '__main__':
    # Set before launching children; interpret TERM like an interrupt so the
    # active test group gets the same bounded cleanup as on Ctrl-C.
    def interrupt(_sig, _frame):
        raise KeyboardInterrupt

    signal.signal(signal.SIGTERM, interrupt)
    raise SystemExit(main())
