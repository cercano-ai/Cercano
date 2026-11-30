"""Opt-in Go overlay acceptance using explicit anchored real_bundle.py evidence."""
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

here = Path(__file__).resolve().parent
evidence = Path(sys.argv[1]).resolve()
assert evidence == (here.parent.parent/'scratch/google-package-real-bundle-source5b50eaccb8c2-xq82twgt/evidence.json').resolve(), 'not allowlisted NEW16 evidence'
e = json.loads(evidence.read_text())
assert e['manifest_sha256'] == 'a8f45e63dc8d20c40ac1ef60c3d5ec344bf6fbdf9deeecfd9bf22ceb19bd3c85'
root = Path(e['relocated'])
anchor = e['manifest_sha256']
bundle.verify(root,anchor)
assert not Path(e['work'],'assembled').exists()
output = Path(sys.argv[2]).resolve()
output.mkdir(exist_ok=True)
repo = here.parent.parent
work = Path(tempfile.mkdtemp(prefix='google-package-private-host-go-',dir=str(output))).resolve()
overlay = work/'overlay.json'
virtual = repo/'source/server/internal/googleworkspace/installed_private_bundle_test.go'
overlay.write_text(json.dumps({'Replace':{str(virtual):str(here/'sixteen_host_overlay_test.go')}}))
# Fail closed before any target if the system-only socket scope regression fails.
preflight = subprocess.run([sys.executable,'-I','-B',str(here/'private_socket_controls.py'),str(evidence),str(work)], capture_output=True,text=True,timeout=60)
(work/'socket-preflight.log').write_text(preflight.stdout+preflight.stderr)
assert preflight.returncode == 0, 'STOP: system-only socket scope control failed; see '+str(work/'socket-preflight.log')
for directory in ('go-cache','go-tmp'):
    (work/directory).mkdir(exist_ok=True)
for mode in ('shell','direct'):
    env = dict(os.environ, CERCANO_SIXTEEN_CASES=str(here/'sixteen_cases.json'), CERCANO_BUNDLE_TEST_HOST_PYTHON=sys.executable,
        CERCANO_BUNDLE_TEST_BOOTSTRAP=str(here/'sixteen_host_bootstrap.py'),
        CERCANO_BUNDLE_TEST_ROOT=str(root), CERCANO_BUNDLE_TEST_ANCHOR=anchor,
        CERCANO_BUNDLE_TEST_JOURNAL=str(work/(mode+'.json')), CERCANO_BUNDLE_TEST_MODE=mode,
        GOMAXPROCS='2', GOPROXY='off', GOSUMDB='off', GOTOOLCHAIN='local',
        GOCACHE=str(work/'go-cache'), GOTMPDIR=str(work/'go-tmp'))
    cmd = ['/opt/homebrew/bin/go','test','-overlay',str(overlay),'./internal/googleworkspace','-p=1','-parallel=1','-timeout=90s','-run','^TestInstalledSixteenBundle$','-count=1','-v']
    if len(sys.argv) == 4:
        assert sys.argv[3] == '--race'
        cmd.insert(2, '-race')
    elif len(sys.argv) != 3:
        raise SystemExit('expected evidence output [--race]')
    p = subprocess.run(cmd,cwd=repo/'source/server',env=env,capture_output=True,text=True,timeout=120)
    (work/(mode+'.log')).write_text(p.stdout+p.stderr)
    print(work,mode,p.returncode,p.stdout,p.stderr,flush=True)
    bundle.verify(root,anchor)
    assert p.returncode == 0
