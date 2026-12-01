"""Run the pinned Workspace preparer with an explicitly private output root."""

import argparse
import fcntl
import os
from pathlib import Path
import runpy
import stat
import subprocess


SHARED = Path(__file__).resolve().parents[2] / 'scratch/google-upstream-runtime'
OUTPUTS = ('strict-copy', 'upstream_strict_runner.py')


def canonical(path, label, kind):
    if not path.is_absolute() or path.resolve(strict=True) != path:
        raise ValueError(f'{label} must be an absolute path without aliases: {path}')
    info = path.lstat()
    if not kind(info.st_mode):
        raise ValueError(f'{label} has the wrong file type: {path}')
    return info


def private_dir(path, label):
    info = canonical(path, label, stat.S_ISDIR)
    if info.st_uid != os.geteuid() or stat.S_IMODE(info.st_mode) != 0o700:
        raise ValueError(f'{label} must be owned by the caller and mode 0700: {path}')


def identity(path):
    info = path.stat()
    return info.st_dev, info.st_ino


def reject_shared_overlap(path, label):
    message = f'{label} overlaps the shared Workspace runtime'
    if SHARED.is_relative_to(path) or path.is_relative_to(SHARED):
        raise ValueError(message)
    # Also compare filesystem identities (e.g. alternate case on macOS),
    # including when the shared runtime is itself reached through a symlink.
    shared = SHARED.resolve()
    path_id = identity(path)
    for ancestor in (shared, *shared.parents):
        try:
            ancestor_id = identity(ancestor)
        except FileNotFoundError:
            continue
        if ancestor_id == path_id:
            raise ValueError(message)
        if ancestor == shared and ancestor_id in map(identity, path.parents):
            raise ValueError(message)


def prepare(*, stage, runtime, integration, upstream, offline_runner):
    private_dir(stage, 'stage')
    reject_shared_overlap(stage, 'stage')
    if not runtime.is_relative_to(stage):
        raise ValueError('runtime must be the stage or a directory inside it')
    private_dir(runtime, 'runtime')
    reject_shared_overlap(runtime, 'runtime')
    if upstream != runtime / 'upstream' or offline_runner != runtime / 'offline_runner.py':
        raise ValueError('upstream and offline runner must be the named inputs directly in runtime')
    canonical(upstream, 'upstream', stat.S_ISDIR)
    canonical(offline_runner, 'offline runner', stat.S_ISREG)
    canonical(integration, 'integration source', stat.S_ISDIR)
    preparer = integration / 'upstream_prepare.py'
    canonical(preparer, 'pinned preparer', stat.S_ISREG)

    # Serialize cooperating invocations against the same runtime without
    # creating a lock file. The stage must not be modified by other processes.
    fd = os.open(runtime, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
    try:
        fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        for name in OUTPUTS:
            output = runtime / name
            try:
                output.lstat()  # Also detects dangling symlinks and hard links.
            except FileNotFoundError:
                continue
            raise ValueError(f'output must not already exist: {output}')

        # Do not execute the script entry point or use its shared defaults.
        # run_path reads the source without writing an import cache beside it.
        main = runpy.run_path(str(preparer))['main']
        main.__globals__.update(BASE=integration, ROOT=runtime)
        main()
    finally:
        os.close(fd)


def cli():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ('stage', 'runtime', 'integration', 'upstream', 'offline-runner'):
        parser.add_argument(f'--{name}', type=Path, required=True)
    try:
        prepare(**vars(parser.parse_args()))
    except (OSError, ValueError, RuntimeError, subprocess.CalledProcessError) as error:
        parser.exit(1, f'private Workspace preparation failed: {error}\n')


if __name__ == '__main__':
    cli()
