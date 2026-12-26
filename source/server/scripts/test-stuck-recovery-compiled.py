#!/usr/bin/env python3
"""Offline compiled acceptance: stuck close -> relaunch consent -> fresh host of
the same build -> separate stop consent, declined then retried and declined again
-> another conversation stuck on the same host, with its own reuse and stop
consents -> recovery of both with durable history.

The real launcher publishes and starts the real compiled server and CLI; the CLI
is driven over a PTY. Only inference is synthetic (developmentfixture build tag).
All state, HOME, config and processes live under one private temporary root.
Darwin only: contained recovery needs Darwin process attribution.
"""
import argparse
import fcntl
import hashlib
import importlib.util
import json
import os
import re
import shutil
import sqlite3
import struct
import subprocess
import sys
import tempfile
import termios
import time
from pathlib import Path

REPO = Path(__file__).resolve().parents[3]
HARNESS = REPO / 'efforts/dev-host-generations'
RELAUNCH = 'Relaunch a fresh host and force-recover this conversation?'
REUSE = 'Use the running fresh host to force-recover this conversation?'
STOP = 'Terminate the old host and recover this conversation?'
# Tall enough that every prompt of the journey stays on screen.
ROWS, COLS = 240, 140
HISTORY = 'FIXTURE_STUCK_HISTORY'
OTHER_HISTORY = 'FIXTURE_OTHER_STUCK_CHAT'
RESUMED = 'FIXTURE_AFTER_RECOVERY'
CONFIG = '''open_runtime: llama_server
locus_mode: open_only
task_assignments:
  dispatch: {destination: local, quality: standard}
  review: {destination: local, quality: standard}
llama_server:
  enabled: true
  default_model: offline-fixture
models:
  open:
    overrides:
      llama_server:
        everyday: offline-fixture
        most_capable: offline-fixture
        fast_light: offline-fixture
        fast_light_text: offline-fixture
        embedding: offline-fixture
'''


def load_harness():
    spec = importlib.util.spec_from_file_location('compiled_harness', HARNESS / 'everyday-launcher-compiled.py')
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def require_read_only_wal():
    """The launcher admits a store read-only. Apple's SQLite build cannot open a
    cleanly closed WAL database that way, so the launcher refuses it there."""
    with tempfile.TemporaryDirectory() as d:
        db = Path(d).resolve() / 'probe.db'
        conn = sqlite3.connect(db)
        conn.execute('pragma journal_mode=wal')
        conn.execute('create table t(x)')
        conn.commit()
        conn.execute('pragma wal_checkpoint(truncate)')
        conn.close()
        for suffix in ('-wal', '-shm'):
            Path(str(db) + suffix).unlink(missing_ok=True)
        try:
            conn = sqlite3.connect(db.as_uri() + '?mode=ro', uri=True)
            conn.execute('select * from t').fetchall()
            conn.close()
        except sqlite3.OperationalError as error:
            sys.exit(f'{sys.executable} (SQLite {sqlite3.sqlite_version}) cannot open a closed WAL '
                     f'database read-only, so the launcher refuses the store: {error}. '
                     'Run this test with another python3, for example Homebrew.')


def private(path, text, mode=0o600):
    path.write_text(text)
    path.chmod(mode)


def screen(data):
    """Terminal bytes without styling or layout, so wrapping cannot hide text."""
    text = data.decode(errors='replace')
    text = re.sub(r'\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)', '', text)
    text = re.sub(r'\x1b\[[0-?]*[ -/]*[@-~]', '', text)
    return re.sub(r'[\s\u2500-\u259f]+', '', text)


def display(data, rows=ROWS, cols=COLS):
    """The lines a terminal shows after these bytes. Repaints overwrite cells, so
    old transcript drawn again is not mistaken for new output."""
    grid = [[' '] * cols for _ in range(rows)]
    y = x = top = 0
    bottom = rows - 1

    def scroll(first, last, n):
        for _ in range(min(abs(n), last - first + 1)):
            grid.pop(first if n > 0 else last)
            grid.insert(last if n > 0 else first, [' '] * cols)

    tokens = re.compile(r'\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)|\x1b\[([0-?]*)([ -/]*)([@-~])|\x1b([^\[\]])|([^\x1b])', re.S)
    for match in tokens.finditer(data.decode(errors='replace')):
        params, middle, final, escape, char = match.groups()
        if char:
            if char == '\r':
                x = 0
            elif char == '\b':
                x = max(0, min(x, cols - 1) - 1)
            elif char == '\n' or (char >= ' ' and x == cols):
                if y == bottom:
                    scroll(top, bottom, 1)
                else:
                    y = min(y + 1, rows - 1)
                if char != '\n':
                    x = 0
            if char >= ' ':
                grid[y][x] = char
                x += 1
        elif escape == 'M':
            if y == top:
                scroll(top, bottom, -1)
            else:
                y = max(0, y - 1)
        elif final and not middle and not params.startswith(('?', '>', '=', '<')) and final != 'm':
            values = [int(v or 0) for v in params.split(';')]
            n, col = max(1, values[0]), min(x, cols - 1)
            if final in 'Hf':
                y, x = min(n, rows) - 1, min(max(1, (values + [1])[1]), cols) - 1
            elif final == 'd':
                y = min(n, rows) - 1
            elif final == 'G':
                x = min(n, cols) - 1
            elif final in 'AB':
                y = max(0, min(rows - 1, y + (n if final == 'B' else -n)))
            elif final in 'CD':
                x = max(0, min(cols - 1, col + (n if final == 'C' else -n)))
            elif final in 'KJ':
                before, after = values[0] in (1, 2), values[0] in (0, 2)
                if before:
                    grid[y][:col + 1] = [' '] * (col + 1)
                if after:
                    grid[y][col:] = [' '] * (cols - col)
                if final == 'J':
                    for i in range(rows):
                        if (before and i < y) or (after and i > y):
                            grid[i] = [' '] * cols
            elif final == 'X':
                end = min(cols, col + n)
                grid[y][col:end] = [' '] * (end - col)
            elif final in 'P@':
                n = min(n, cols - col)
                line = grid[y]
                grid[y] = (line[:col] + line[col + n:] + [' '] * n if final == 'P'
                           else (line[:col] + [' '] * n + line[col:])[:cols])
            elif final in 'ST':
                scroll(top, bottom, n if final == 'S' else -n)
            elif final in 'LM':
                if top <= y <= bottom:
                    scroll(y, bottom, n if final == 'M' else -n)
            elif final == 'r':
                top, bottom = n - 1, min((values + [0])[1] or rows, rows) - 1
                y = x = 0
            else:
                raise AssertionError(f'unsupported terminal sequence {match.group()!r}')
    return [''.join(line).rstrip() for line in grid]


def prompts(data, **size):
    """Every consent prompt on screen, oldest first; answered ones stay in the
    transcript, so only the last can be active."""
    return [title for line in display(data, **size) for title in (RELAUNCH, REUSE, STOP) if '▸ ' + title in line]


class Journey:
    def __init__(self, harness, root, evidence):
        self.h, self.root, self.evidence = harness, root, evidence
        self.state, self.runtime = root / 'state', root / 'r'
        self.barrier, self.home = root / 'barrier', root / 'home'
        self.copy, self.tools = root / 'repo', root / 'tools'
        self.script = root / 'bin/cercano'
        self.owned = harness.OwnedProcesses(root)
        self.terminals, self.steps = [], []

    def record(self, step, **detail):
        self.steps.append(dict(step=step, **detail))
        print('PASS', step, flush=True)

    def call(self, args, cwd=None, timeout=300):
        p = subprocess.run(list(map(str, args)), cwd=cwd, env=self.env, stdout=subprocess.PIPE,
                           stderr=subprocess.STDOUT, text=True, timeout=timeout)
        assert p.returncode == 0, p.stdout
        return p.stdout

    def setup(self):
        for d in (self.runtime, self.barrier, self.home, self.tools, self.script.parent):
            d.mkdir(mode=0o700)
        shutil.copytree(REPO / 'source', self.copy / 'source',
                        ignore=shutil.ignore_patterns('bin', '__pycache__', '.routing-check*'))
        go = shutil.which('go')
        assert go, 'go toolchain required'
        paths = {k: subprocess.check_output([go, 'env', k], text=True).strip() for k in ('GOPATH', 'GOCACHE')}
        (self.tools / 'python3').symlink_to(sys.executable)
        # Delegates every command to Go; only adds the offline fixture tags.
        private(self.tools / 'go', '#!' + sys.executable + '\nimport os,sys\na=sys.argv[1:]\n'
                'if a and a[0]=="build": a.insert(1,"-tags=developmentfixture,cercano_development_acceptance")\n'
                f'os.execv({go!r},[{go!r},*a])\n', 0o700)
        # Allowlist: no ambient credentials, agent sockets or Cercano settings.
        self.env = {k: os.environ[k] for k in ('USER', 'LOGNAME', 'LANG') if k in os.environ}
        # cgo as in normal launcher builds: without it, process attribution is a
        # stub and recovery correctly refuses. The dead Ollama URL keeps the host
        # from probing a real local runtime.
        self.env.update(
            paths, OLLAMA_URL='http://127.0.0.1:1', HOME=str(self.home), XDG_CONFIG_HOME=str(self.home / 'config'),
            XDG_DATA_HOME=str(self.home / 'data'), XDG_CACHE_HOME=str(self.home / 'cache'),
            TMPDIR=str(self.runtime), PATH=f"{self.tools}:{os.environ['PATH']}", TERM='xterm-256color',
            GOPROXY='off', GOSUMDB='off', CGO_ENABLED='1', VERSION='compiled-acceptance',
            CERCANO_DISABLE_CREDENTIALS='1', CERCANO_REPO=str(self.copy),
            CERCANO_DEVELOPMENT_STATE=str(self.state), CERCANO_RUNTIME_ROOT=str(self.runtime),
            CERCANO_FIXTURE_BARRIER=str(self.barrier))
        self.call(['bash', self.copy / 'source/server/scripts/install-launcher.sh', '--destination', self.script])
        # The publisher fingerprints a checkout; this repository is the temp copy.
        self.call(['git', 'init', '-q', self.copy])
        self.call(['git', 'add', 'source'], self.copy)
        self.call(['git', '-c', 'user.name=Offline Fixture', '-c', 'user.email=fixture@invalid',
                   'commit', '-qm', 'fixture snapshot'], self.copy)
        bootstrap = self.root / 'bootstrap'
        self.call([self.tools / 'go', 'build', '-o', bootstrap, './cmd/cercano/'], self.copy / 'source/server')
        source_config = self.home / '.config/cercano/config.yaml'
        source_config.parent.mkdir(parents=True, mode=0o700)
        private(source_config, CONFIG)
        self.call([bootstrap, 'prepare-development', '--new-state', self.state])
        private(self.state / 'config.yaml', CONFIG)
        private(self.state / 'permissions.yaml', 'mode: strict\n')
        mcp = self.barrier / 'mcp-fixture'
        private(mcp, '#!' + sys.executable + '\n'
                + (HARNESS / 'compiled-mcp-fixture.py').read_text().split('\n', 1)[1], 0o700)
        private(self.state / 'mcp.json', json.dumps({'mcpServers': {'fixture': {
            'command': str(mcp), 'env': {'CERCANO_DISABLE_CREDENTIALS': '1'}}}}))
        self.env['CERCANO_DEVELOPMENT_CONFIG_AUTHORITY'] = str(self.state / 'config.yaml')
        # The independent task ignores cancellation, so its owner cannot drain.
        (self.barrier / 'child.uncancellable').touch(mode=0o600)

    def rows(self, sql, *args):
        db = sqlite3.connect(f"file:{self.state / 'conversations.db'}?mode=rw", uri=True)
        try:
            return db.execute(sql, args).fetchall()
        finally:
            db.close()

    def events(self, kind):
        path = self.barrier / 'provider.jsonl'
        lines = path.read_text().splitlines(keepends=True) if path.exists() else []
        return [e for e in (json.loads(x) for x in lines if x.endswith('\n')) if e['event'] == kind]

    def hosts(self):
        found = {}
        for path in (self.state / 'hosts').glob('*.json'):
            record = json.loads(path.read_text())
            found[record['Identity']['host']] = record
        return found

    def owner(self, conversation):
        return self.rows('select owner,epoch,state from conversation_ownership where conversation_id=?', conversation)[0]

    def wait(self, predicate, label, timeout=40):
        end = time.monotonic() + timeout
        while time.monotonic() < end:
            for t in self.terminals:
                t.pump()
            if predicate():
                return
            self.owned.collect(self.barrier, self.state)
            for t in self.terminals:
                assert t.p.poll() is None, f'{label}: CLI exited: ' + t.data.decode(errors='replace')
            time.sleep(.1)
        tail = '\n'.join(screen(t.data)[-1500:] for t in self.terminals)
        raise AssertionError(f'timeout: {label}\n{tail}')

    def launch(self, label):
        folder = self.state / 'selections'
        before = set(folder.glob('*.json'))
        t = self.h.Terminal(['bash', str(self.script)], self.env, self.evidence / f'{label}.pty')
        fcntl.ioctl(t.fd, termios.TIOCSWINSZ, struct.pack('HHHH', ROWS, COLS, 0, 0))
        self.terminals.append(t)
        self.wait(lambda: len(set(folder.glob('*.json')) - before) == 1, f'{label} selection', 300)
        selection = json.loads((set(folder.glob('*.json')) - before).pop().read_text())
        self.wait(lambda: b'\x1b[?1049h' in t.data, f'{label} TUI')
        time.sleep(2)
        t.pump()
        return t, selection

    def quit(self, t):
        t.send('/quit\r')
        end = time.monotonic() + 30
        while t.p.poll() is None and time.monotonic() < end:
            t.pump()
            time.sleep(.05)
        t.pump()
        assert t.p.poll() == 0, t.data.decode(errors='replace')
        t.stop()
        self.terminals.remove(t)

    def prompt(self, t, before, title, label, timeout=40):
        """Wait for exactly one new prompt, with this title, below the earlier ones."""
        try:
            self.wait(lambda: prompts(t.data) == before + [title], label, timeout)
        except AssertionError as error:
            raise AssertionError(f'{label}: wanted {before + [title]}, shown {prompts(t.data)}') from error

    def occupy(self, t, conversation, text, children):
        """Give a conversation durable history and work that will not finish."""
        t.send(text + '\r')
        self.wait(lambda: self.rows("select 1 from turns where conversation_id=? and role='assistant'", conversation),
                  'first answer durable')
        t.send('FIXTURE_DISPATCH\r')
        self.wait(lambda: len(self.events('child-entered')) == children, 'independent task running')
        self.wait(lambda: self.rows("select count(*) from turns where conversation_id=? and role='assistant' "
                                    "and content like '%FIXTURE_OK%'", conversation)[0][0] >= 2,
                  'dispatch turn durable')
        return self.turns(conversation)

    def turns(self, conversation):
        return self.rows('select id,role,content from turns where conversation_id=? order by rowid', conversation)

    def run(self):
        # 1. Two conversations on one host, each with history and unfinished work.
        first, A = self.launch('first')
        conversation, stuck = A['Conversation'], A['Identity']['host']
        history = self.occupy(first, conversation, HISTORY, 1)
        second, O = self.launch('other')
        other = O['Conversation']
        assert O['Identity'] == A['Identity'] and other != conversation
        other_history = self.occupy(second, other, OTHER_HISTORY, 2)
        stuck_pid = self.events('child-entered')[0]['pid']
        assert self.events('child-entered')[1]['pid'] == stuck_pid
        stuck_owner, other_owner = self.owner(conversation), self.owner(other)
        self.quit(first)
        self.quit(second)
        assert (self.owner(conversation), self.owner(other)) == (stuck_owner, other_owner), 'close completed; it was not stuck'
        assert stuck_owner[0] == other_owner[0] == stuck
        self.record('close is stuck on retained work in two conversations', owners=[stuck_owner, other_owner])

        # 2. Reopen on the same host. The first consent must launch, never stop.
        cli, B = self.launch('second')
        assert B['Identity'] == A['Identity'], 'second CLI must select the same host'
        cli.send(f'/resume {conversation}\r')
        self.prompt(cli, [], RELAUNCH, 'relaunch consent')
        assert set(self.hosts()) == {stuck}, 'host launched before consent'
        stuck_identity = self.owned.identity(stuck_pid)
        assert stuck_identity, 'stuck host is not an owned fixture process'
        cli.send('y')
        self.prompt(cli, [RELAUNCH], STOP, 'separate stop consent', 90)

        # 3. A second host of the same build runs; nothing was stopped or moved.
        hosts = self.hosts()
        assert len(hosts) == 2 and stuck in hosts, sorted(hosts)
        fresh = next(h for h in hosts if h != stuck)
        assert {**hosts[fresh]['Identity'], 'host': stuck} == A['Identity'], 'fresh host differs beyond its instance'
        assert self.owned.identity(stuck_pid) == stuck_identity, 'first consent stopped the stuck host'
        assert self.owner(conversation) == stuck_owner, 'ownership moved before stop consent'
        self.record('first consent started a fresh same-build host only', stuck=stuck, fresh=fresh,
                    build=A['Identity']['build'])

        # 4. Declining stops nothing. A retry from the same CLI reuses the fresh
        # host and asks for stop consent again.
        cli.send('n')
        time.sleep(1)
        cli.send(f'/resume {conversation}\r')
        # A second RELAUNCH here would be a request to launch another host.
        self.prompt(cli, [RELAUNCH, STOP], STOP, 'stop consent after decline')
        assert self.hosts() == hosts, 'retry changed the running hosts'
        assert len(list((self.state / 'hosts').glob('*.starting'))) == 2, 'retry started another host'
        assert self.owned.identity(stuck_pid) == stuck_identity, 'decline stopped the stuck host'
        assert self.owner(conversation) == stuck_owner, 'decline moved ownership'
        self.record('declined stop consent was retried on the same fresh host', fresh=fresh)

        # 5. Another conversation on the stuck host. Its first prompt must be a new
        # consent to use the running fresh host: neither a launch nor a stop.
        def untouched(label):
            assert self.hosts() == hosts, f'{label}: running hosts changed'
            assert len(list((self.state / 'hosts').glob('*.starting'))) == 2, f'{label}: another host started'
            assert self.owned.identity(stuck_pid) == stuck_identity, f'{label}: stuck host stopped'
            assert (self.owner(conversation), self.owner(other)) == (stuck_owner, other_owner), f'{label}: ownership moved'

        shown = [RELAUNCH, STOP, STOP]
        for _ in range(2):  # decline the stop, then decline the first reuse offer
            cli.send('n')
            time.sleep(1)
            cli.send(f'/resume {other}\r')
            self.prompt(cli, shown, REUSE, 'consent for the other conversation')
            untouched('before reuse consent')
            shown.append(REUSE)
        cli.send('y')
        self.prompt(cli, shown, STOP, 'stop consent for the other conversation')
        untouched('after reuse consent')
        self.record('other conversation got its own consent on the same fresh host', conversation=other, fresh=fresh)

        # 6. Its stop consent stops the stuck host and recovers that conversation.
        offset = len(cli.data)
        cli.send('y')
        self.wait(lambda: self.owner(other)[0] == fresh, 'recovered ownership', 60)
        owner = self.owner(other)
        assert owner[2] == 'owned' and owner[1] != other_owner[1], owner
        assert self.owned.identity(stuck_pid) is None, 'recovery left the stuck host running'
        self.wait(lambda: OTHER_HISTORY in screen(cli.data[offset:]), 'other history on screen')
        assert self.turns(other)[:len(other_history)] == other_history, 'committed history changed'
        self.record('stop consent recovered the other conversation', owner=owner)

        # 7. The first conversation then reopens on the same fresh host.
        offset = len(cli.data)
        cli.send(f'/resume {conversation}\r')
        self.wait(lambda: self.owner(conversation)[0] == fresh, 'first conversation recovered', 60)
        self.wait(lambda: HISTORY in screen(cli.data[offset:]), 'history on screen')
        assert self.turns(conversation)[:len(history)] == history, 'committed history changed'
        assert len(list((self.state / 'hosts').glob('*.starting'))) == 2, 'recovery started another host'
        self.record('first conversation recovered on the same fresh host', owner=self.owner(conversation))

        # 8. The same CLI continues on the fresh host with that history.
        cli.send(RESUMED + '\r')
        self.wait(lambda: self.rows(
            "select 1 from turns where conversation_id=? and role='assistant' and rowid > "
            "(select rowid from turns where role='user' and content=?)", conversation, RESUMED), 'resumed answer durable')
        calls = [e for e in self.events('call') if RESUMED in json.dumps(e['request'].get('Messages'))]
        assert calls and all(e['pid'] != stuck_pid for e in calls)
        assert any(HISTORY in json.dumps(e['request']['Messages']) for e in calls), 'model request lost history'
        fresh_identity = self.owned.identity(calls[0]['pid'])
        assert fresh_identity and 'development-host' in fresh_identity['command'], fresh_identity
        assert len(self.events('child-entered')) == 2, 'interrupted task was replayed'
        self.quit(cli)

        # 9. Reopen from a new CLI process: the result is durable, not a cached view.
        again, C = self.launch('third')
        offset = len(again.data)
        again.send(f'/resume {conversation}\r')
        self.wait(lambda: all(x in screen(again.data[offset:]) for x in (HISTORY, RESUMED)), 'durable history reopened')
        self.quit(again)
        self.record('resumed turn and old history persist across a new CLI', host=C['Identity']['host'])

    def finish(self):
        for t in list(self.terminals):
            # Drain while it exits: a full PTY buffer blocks process exit.
            if t.p.poll() is None:
                t.p.terminate()
            end = time.monotonic() + 10
            while t.p.poll() is None and time.monotonic() < end:
                t.pump()
            try:
                t.stop()
            except subprocess.TimeoutExpired as error:
                print('CLI did not exit:', error, flush=True)
        cleanup = self.owned.cleanup(self.barrier, self.state)
        cleanup['remaining'] += [t.p.pid for t in self.terminals if t.p.poll() is None]
        for path in (self.state / 'hosts').glob('*.log'):
            shutil.copyfile(path, self.evidence / path.name)
        if (self.barrier / 'provider.jsonl').exists():
            shutil.copyfile(self.barrier / 'provider.jsonl', self.evidence / 'provider.jsonl')
        return cleanup


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--evidence', type=Path, help='directory for PTY and host logs (default: discarded on success)')
    parser.add_argument('--keep', action='store_true', help='keep the temporary root')
    args = parser.parse_args()
    if sys.platform != 'darwin':
        print('SKIP: contained recovery requires Darwin process attribution')
        return
    require_read_only_wal()
    # Short path: the runtime root holds Unix sockets.
    root = Path(tempfile.mkdtemp(prefix='cs-', dir='/tmp')).resolve()
    evidence = (args.evidence or root / 'evidence').resolve()
    evidence.mkdir(parents=True, exist_ok=True)
    journey, passed, cleanup = Journey(load_harness(), root, evidence), False, None
    try:
        journey.setup()
        journey.run()
        passed = True
    finally:
        try:
            cleanup = journey.finish()
            passed = passed and not cleanup['remaining']
        finally:
            (evidence / 'result.json').write_text(json.dumps(
                {'passed': passed, 'steps': journey.steps, 'cleanup': cleanup}, indent=2) + '\n')
            if args.keep or not passed:
                print('kept', root, 'evidence', evidence, flush=True)
            else:
                # Published generations are read-only by design.
                for d in (root / 'state/generations').glob('*'):
                    d.chmod(0o700)
                shutil.rmtree(root)
    assert passed, cleanup
    print('PASS compiled stuck-close recovery')


if __name__ == '__main__':
    main()
