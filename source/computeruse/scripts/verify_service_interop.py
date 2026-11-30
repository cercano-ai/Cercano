#!/usr/bin/env python3
"""Explicit offline, fake-only Darwin Go/.NET service wire lifecycle gate."""
import argparse
import platform
import subprocess
from common import ROOT, NUGET, GO, DOTNET, ENV, validate, require

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('--create-locks', action='store_true')
args = parser.parse_args()
require(platform.system() == 'Darwin', 'unsupported: service interop fixture requires Darwin')
validate()
require((NUGET / 'grpc.net.client/2.76.0/grpc.net.client.nuspec').is_file(),
        'missing cached Grpc.Net.Client 2.76.0; no downloads permitted')
project = ROOT / 'dotnet/ServiceInterop/ServiceInterop.csproj'
lock = project.parent / 'packages.lock.json'
require(not lock.exists() if args.create_locks else lock.exists(),
        'lock must be absent for --create-locks, present otherwise')

def bounded(command, cwd=ROOT):
    subprocess.run([str(x) for x in command], cwd=cwd, env=ENV, check=True, timeout=120)

bounded([DOTNET, 'restore', project, '--configfile', ROOT / 'dotnet/NuGet.Config',
         '-p:NuGetAudit=false', '--use-lock-file' if args.create_locks else '--locked-mode'], ROOT / 'dotnet')
if args.create_locks:
    print('offline lock created; inspect then run locked gate')
else:
    bounded([DOTNET, 'build', project, '--no-restore', '-c', 'Release', '-warnaserror'], ROOT / 'dotnet')
    ENV['COMPUTERUSE_INTEROP_DLL'] = str(project.parent / 'bin/Release/net10.0/ServiceInterop.dll')
    ENV['COMPUTERUSE_INTEROP_DOTNET'] = DOTNET
    bounded([GO, 'test', '-mod=readonly', './internal/service', '-race', '-count=1',
             '-run', '^TestDotNet(ObservationUnixInterop|TwoClientUnixIsolationAndFirstExit)$', '-v', '-timeout=60s'])
