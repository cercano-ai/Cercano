"""Run the local git_land gate, without reusing unaudited test results."""

import os
from pathlib import Path
import subprocess
import sys

ROOT = Path(__file__).resolve().parents[1]
SERVER = 'source/server'
CLI = 'source/clients/cli'

# Run these exact packages again under the race detector.
RACE = {f'cercano/source/server/internal/{name}' for name in (
    'broker', 'failurelog', 'server', 'compactiongen', 'recap', 'hostsvc/persistence', 'taskrun',
)}


def test_module(module, cache_safe):
    directory = ROOT / module
    try:
        packages = subprocess.check_output(['go', 'list', './...'], cwd=directory, text=True).splitlines()
    except (OSError, subprocess.CalledProcessError):
        print(f'Suite setup: Could not discover Go packages in {module}', file=sys.stderr)
        raise
    if not packages:
        sys.exit(f'No Go packages discovered in {module}')
    if module == SERVER and not RACE.issubset(packages):
        sys.exit(f'Missing required race packages: {sorted(RACE.difference(packages))}')

    groups = {}
    for pkg in packages:
        flags = ('-count=1',)
        if pkg in cache_safe and pkg not in RACE:
            flags = ()
        groups.setdefault(flags, []).append(pkg)
    for flags, batch in groups.items():
        subprocess.run(['go', 'test', '-timeout=20m', *flags, *batch], cwd=directory, check=True)


def main():
    # Exact packages only. Re-audit when their tests or input sources change.
    try:
        cache_safe = {line.partition('#')[0].strip() for line in
                      Path(__file__).with_name('local-land-cache-safe.txt').read_text().splitlines()
                      if line.partition('#')[0].strip()}
    except OSError:
        print('Suite setup: Could not read the test-cache allowlist', file=sys.stderr)
        raise
    for module in (SERVER, CLI):
        test_module(module, cache_safe)
    # The race runtime uses the last value; append without parsing inherited options.
    race_env = os.environ.copy()
    gorace = race_env.get('GORACE')
    race_env['GORACE'] = (f'{gorace} ' if gorace else '') + 'atexit_sleep_ms=0'
    subprocess.run(['go', 'test', '-timeout=20m', '-race', '-count=1', *sorted(RACE)],
                   cwd=ROOT / SERVER, check=True, env=race_env)
    try:
        subprocess.run(['go', 'build', '-o', 'bin/cercano', './cmd/cercano/'], cwd=ROOT / SERVER, check=True)
    except (OSError, subprocess.CalledProcessError):
        print('Suite check: Server build failed', file=sys.stderr)
        raise


if __name__ == '__main__':
    try:
        main()
    except subprocess.CalledProcessError as exc:
        sys.exit(exc.returncode if exc.returncode > 0 else 128 - exc.returncode)
