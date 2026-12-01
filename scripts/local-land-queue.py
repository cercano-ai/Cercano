"""Single-consumer local verification queue. State is shared by linked worktrees."""
import argparse
from contextlib import contextmanager
import fcntl
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import traceback


def git(*args):
    return subprocess.check_output(['git', *args], text=True).strip()


@contextmanager
def transaction(store):
    with (store / 'state.lock').open('a') as lock:
        fcntl.flock(lock, fcntl.LOCK_EX)
        file = store / 'status.json'
        state = json.loads(file.read_text()) if file.exists() else {}
        yield state
        tmp = file.with_suffix('.tmp')
        tmp.write_text(json.dumps(state, indent=2) + '\n')
        tmp.replace(file)


def acquire(owner):
    try:
        fcntl.flock(owner, fcntl.LOCK_EX | fcntl.LOCK_NB)
        return True
    except BlockingIOError:
        return False


def enqueue(store, sha):
    with transaction(store) as state, (store / 'worker.lock').open('a') as owner:
        # A caller can be descheduled between fast-forward and enqueue. Do
        # not let that late ancestor replace an already accepted descendant.
        latest = state.get('latest')
        if latest and latest != sha:
            check = subprocess.run(['git', 'merge-base', '--is-ancestor', sha, latest])
            if check.returncode == 0:
                return
            if check.returncode != 1:
                check.check_returncode()
        state['latest'] = sha
        if not acquire(owner):
            if state.get('running') != sha:
                state['pending'] = sha
            return
        if state.get('running'):
            state['interrupted'] = state['running']
        state.update(running=sha, pending=None)
        # Snapshot the worker code: the feature checkout may be removed as
        # soon as enqueue returns. Neither cwd nor open streams point to it.
        with (store / 'worker.log').open('a') as log:
            subprocess.Popen([sys.executable, '-c', Path(__file__).read_text(),
                              '_worker', str(owner.fileno()), sha], cwd=store,
                             stdin=subprocess.DEVNULL, stdout=log, stderr=log,
                             pass_fds=(owner.fileno(),), start_new_session=True)


def verify(store, sha, fd):
    with (store / (sha + '.log')).open('a') as log:
        try:
            with tempfile.TemporaryDirectory(prefix='local-land-') as tmp:
                checkout = Path(tmp) / 'checkout'
                cmd = ['git', '--git-dir', str(store.parent), 'worktree']
                def run(args, cwd=None):
                    subprocess.run(args, check=True, cwd=cwd, stdout=log, stderr=log,
                                   pass_fds=(fd,))
                run([*cmd, 'add', '--detach', str(checkout), sha])
                try:
                    run([sys.executable, 'scripts/local-land.py'], checkout)
                finally:
                    run([*cmd, 'remove', '--force', str(checkout)])
        except Exception:
            traceback.print_exc(file=log)
            return 'FAILED'
    return 'passed'


def worker(store, fd, sha):
    while True:
        result = verify(store, sha, fd)
        with transaction(store) as state:
            (store / (sha + '.result')).write_text(result + '\n')
            state['last_result'] = dict(sha=sha, result=result)
            if result == 'FAILED':
                state['last_failure'] = str(store / (sha + '.log'))
            sha = state.pop('pending', None)
            state['running'] = sha
            if not sha:
                # Release under the state lock; no enqueue can miss our exit.
                os.close(fd)
                return


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('action', choices=['enqueue', 'status'])
    parser.add_argument('revision', nargs='?', default='HEAD', help='revision for status (default: HEAD)')
    args = parser.parse_args()
    store = Path(git('rev-parse', '--git-common-dir')).resolve() / 'local-land'
    store.mkdir(exist_ok=True)
    if args.action == 'enqueue':
        sha = git('rev-parse', '--verify', os.environ['CERCANO_LANDED_SHA'] + '^{commit}')
        enqueue(store, sha)
        return
    with transaction(store) as state, (store / 'worker.lock').open('a') as owner:
        print('Full local suite:', store)
        for key, value in state.items():
            if value:
                print(key + ':', value)
        if state.get('running') and acquire(owner):
            print('INCOMPLETE: worker stopped')
            return 2
        sha = git('rev-parse', '--verify', args.revision + '^{commit}')
        record = store / (sha + '.result')
        if sha in (state.get('running'), state.get('pending')) or not record.exists():
            print(sha, 'Not complete' if sha == state.get('running') else 'Not started')
            return 2
        result = record.read_text().strip()
        print(sha, result, store / (sha + '.log'))
        return int(result != 'passed')


if __name__ == '__main__':
    if sys.argv[1:2] == ['_worker']:
        worker(Path.cwd(), int(sys.argv[2]), sys.argv[3])
    else:
        sys.exit(main())
