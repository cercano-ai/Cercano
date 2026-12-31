"""Run the signed Mac probe's early-close tests. No interactive or network input."""
import os
from pathlib import Path
import shutil
import subprocess as sp
import sys
import tempfile
import time


def occupied(app, group=None):
    rows = sp.check_output(['/bin/ps', '-axww', '-o', 'pgid=,comm='], text=True)
    if not rows.strip():
        raise RuntimeError('Process list unavailable')
    for row in rows.splitlines():
        pgid, command = row.split(None, 1)
        if int(pgid) == group or command.startswith(str(app) + '/'):
            return True
    return False


def cleanup(root, app, group, limit=5):
    deadline = time.monotonic() + limit
    while occupied(app, group):
        if time.monotonic() >= deadline:
            raise RuntimeError(f'Process still active; retained {root}')
        time.sleep(.1)
    profiles = len(list(root.glob('cef-check-*')))
    shutil.rmtree(root)
    return profiles


def check(binary, stage):
    app = binary.parents[2]
    if occupied(app) or os.stat('/dev/console').st_uid != os.getuid():
        raise RuntimeError('Need the active desktop and no existing probe')
    print(stage, 'processes before launch: 0', flush=True)
    root = Path(tempfile.mkdtemp(prefix='close-test-'))
    env = {k: os.environ[k] for k in ('USER', 'HOME', 'LANG') if k in os.environ}
    env.update(PATH='/usr/bin:/bin:/usr/sbin:/sbin', TMPDIR=str(root)+'/', PROBE_CLOSE_STAGE=stage)
    with tempfile.TemporaryFile() as log:
        with sp.Popen([binary], env=env, start_new_session=True, stdout=log, stderr=sp.STDOUT) as proc:
            try:
                proc.wait(timeout=35)
            except BaseException:
                proc.kill()
                proc.wait()
                cleanup(root, app, proc.pid)
                raise
        log.seek(0)
        output = log.read().decode(errors='replace')
        print(output)
    profiles = cleanup(root, app, proc.pid)
    print('Exit:', proc.returncode, 'profiles recovered:', profiles, 'processes after: 0')
    timeout = stage == 'timeout'
    if (proc.returncode != (3 if timeout else 0) or profiles != int(timeout)
            or output.count('OnBeforeClose') != 1
            or (not timeout and 'Early close verified' not in output)):
        raise RuntimeError(f'{stage} failed')


if __name__ == '__main__':
    executable = Path(sys.argv[1]).resolve(strict=True)
    sp.run(['codesign', '--verify', '--deep', '--strict', executable.parents[2]], check=True)
    for mode in ('creating', 'loading', 'timeout'):
        check(executable, mode)
