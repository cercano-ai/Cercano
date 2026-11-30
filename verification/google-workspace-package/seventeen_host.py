"""Opt-in Go overlay acceptance using explicit anchored real_bundle.py evidence."""
import argparse
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
if sys.flags.optimize:
    raise SystemExit('verification requires assertions enabled; do not use -O')
sys.path.insert(0,str(Path(__file__).resolve().parent))
import bundle

parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
parser.add_argument('evidence', type=Path)
parser.add_argument('output', type=Path)
parser.add_argument('--race', action='store_true')
args = parser.parse_args()
here = Path(__file__).resolve().parent
repo = here.parent.parent
scratch = (repo/'scratch').resolve()
evidence = args.evidence.resolve()
assert evidence == (here.parent.parent/'scratch/google-package-real-bundle-sourcee811fce9c1e4-n1jm4etf/evidence.json').resolve(), 'not allowlisted 17-tool evidence'
e = json.loads(evidence.read_text())
assert (e['snapshot'], e['checkpoint'], e['status']) == (
    'sourcee811fce9c1e4', 'e811fce9c1e414858c6961558cede5c6ce738b72', 'PASS_DISCOVERY_ONLY')
assert e['manifest_sha256'] == '67ab0beefe14413b884e1b83d3f33492aa34edfb19710471dfc6eb2cc62d20d9'
root = Path(e['relocated'])
anchor = e['manifest_sha256']
def verify():
    bundle.verify(root, anchor)
    assert bundle.scan(root) == e['inventory_before'] == e['inventory_after']

verify()
assert Path(e['work']) == evidence.parent
assert not (evidence.parent/'assembled').exists()
output = args.output.resolve()
assert output.is_relative_to(scratch), 'output must be in scratch'
output.mkdir(exist_ok=True)
work = Path(tempfile.mkdtemp(prefix='google-package-seventeen-host-go-',dir=str(output))).resolve()
overlay = work/'overlay.json'
virtual = repo/'source/server/internal/googleworkspace/installed_seventeen_bundle_test.go'
overlay.write_text(json.dumps({'Replace':{str(virtual):str(here/'seventeen_host_overlay_test.go')}}))
# Fail closed before any target if the system-only socket scope regression fails.
preflight = subprocess.run([sys.executable,'-I','-B',str(here/'private_socket_controls.py'),str(evidence),str(work)], capture_output=True,text=True,timeout=60)
(work/'socket-preflight.log').write_text(preflight.stdout+preflight.stderr)
assert preflight.returncode == 0, 'STOP: system-only socket scope control failed; see '+str(work/'socket-preflight.log')
for directory in ('go-cache','go-tmp'):
    (work/directory).mkdir(exist_ok=True)
for mode in ('shell','direct'):
    env = dict(os.environ, GOENV='off', GOFLAGS='', CERCANO_BUNDLE_TEST_BASE_CASES=str(here/'sixteen_cases.json'), CERCANO_BUNDLE_TEST_HOST_PYTHON=sys.executable,
        CERCANO_BUNDLE_TEST_BOOTSTRAP=str(here/'seventeen_host_bootstrap.py'),
        CERCANO_BUNDLE_TEST_ROOT=str(root), CERCANO_BUNDLE_TEST_ANCHOR=anchor,
        CERCANO_BUNDLE_TEST_JOURNAL=str(work/(mode+'.json')), CERCANO_BUNDLE_TEST_MODE=mode,
        GOMAXPROCS='2', GOPROXY='off', GOSUMDB='off', GOTOOLCHAIN='local', GOVCS='*:off',
        GOCACHE=str(work/'go-cache'), GOTMPDIR=str(work/'go-tmp'))
    cmd = ['/opt/homebrew/bin/go','test','-mod=readonly','-overlay',str(overlay),'./internal/googleworkspace','-p=1','-parallel=1','-timeout=90s','-run','^TestInstalledSeventeenBundle$','-count=1','-v']
    if args.race:
        cmd.insert(2, '-race')
    try:
        p = subprocess.run(cmd,cwd=repo/'source/server',env=env,capture_output=True,text=True,timeout=120)
        (work/(mode+'.log')).write_text(p.stdout+p.stderr)
        print(work,mode,p.returncode,p.stdout,p.stderr,flush=True)
        assert p.returncode == 0, f'{mode}: Go acceptance failed'
        for name in ('full-grants', 'without-drive-file'):
            assert f'--- PASS: TestInstalledSeventeenBundle/{name} (' in p.stdout, (
                f'{mode}: required installed subtest did not pass: {name}')
    finally:
        verify()
