#!/usr/bin/env python3
"""Offline build/test entry point. --create-locks is a one-time reviewed operation."""
import argparse
import sys
from common import ROOT, CACHE, GO, DOTNET, validate, run

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('--create-locks', action='store_true')
args = parser.parse_args()
validate()
run([sys.executable, '-B', '-m', 'unittest', 'discover', '-s', ROOT / 'scripts', '-p', 'test_common.py', '-v'])
for project in ['Protocol', 'Consumer']:
    lock = ROOT / f'dotnet/{project}/packages.lock.json'
    if args.create_locks:
        if lock.exists():
            raise SystemExit(f'refusing to replace existing lock: {lock}')
    elif not lock.exists():
        raise SystemExit(f'missing {lock}; explicitly use --create-locks once (offline only)')
for project in ['Protocol', 'Consumer']:
    run([DOTNET, 'restore', f'{project}/{project}.csproj',
         '--configfile', ROOT / 'dotnet/NuGet.Config', '-p:NuGetAudit=false',
         '--use-lock-file' if args.create_locks else '--locked-mode'], cwd=ROOT / 'dotnet')
if args.create_locks:
    print('offline locks created; inspect/retain them and run verify.py without --create-locks')
    sys.exit(0)
run([sys.executable, ROOT / 'scripts/generate.py', '--check'])
run([sys.executable, ROOT / 'scripts/generate.py', '--check'])
run([GO, 'test', '-mod=readonly', './...', '-race', '-count=1', '-timeout=30s'])
run([GO, 'vet', '-mod=readonly', './...'])
(CACHE / 'bin').mkdir(exist_ok=True)
consumer = CACHE / 'bin/identitycheck'
run([GO, 'build', '-mod=readonly', '-o', consumer, './cmd/identitycheck'])
run([consumer])
run([DOTNET, 'build', 'Consumer/Consumer.csproj', '--no-restore', '-c', 'Release', '-warnaserror'], cwd=ROOT / 'dotnet')
run([DOTNET, ROOT / 'dotnet/Consumer/bin/Release/net10.0/Consumer.dll'], cwd=CACHE)
print('offline generation/layout verification PASS; no authentication, attachment, listener or desktop acceptance')
