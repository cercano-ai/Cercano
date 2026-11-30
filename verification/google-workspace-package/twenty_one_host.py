"""Opt-in installed21 catalog and synthetic Calendar acceptance on the pinned host."""
import argparse
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tarfile
import tempfile

sys.path.insert(0, str(Path(__file__).resolve().parent))
from twenty_one_bundle import ANCHOR, HERE, HOST, REPO, SCRATCH, SOURCE, TOOL, baseline, verify
from twenty_host import TEMPLATES, preflight, replace
import bundle
from real_bundle import git

HISTORICAL = '388e407e2785ca3d64953da2ca3723e08238e417'
TEST = 'TestInstalledTwentyOneBundle'
MISSING = 'calendar-write-without-literal-readonly'
WRITE = 'https://www.googleapis.com/auth/calendar'
REPLY = {'nextPageToken': 'offline-next_2=', 'items': [{
    'id': 'offline-event_1', 'summary': 'Synthetic planning session',
    'start': {'dateTime': '2030-05-06T10:00:00Z'},
    'end': {'dateTime': '2030-05-06T11:00:00Z'},
    'htmlLink': 'https://www.googleapis.com/calendar/v3/calendars/other/events/other',
    'hangoutLink': 'https://never-follow.invalid/meeting',
}]}


def render(work):
    sources = {}
    for name, sha in TEMPLATES.items():
        raw = (HERE / name).read_bytes()
        assert bundle.digest(raw) == sha, name
        sources[name] = raw.decode()
    for name in ('twenty_host.py', 'controls.py', 'descriptor_controls.py', 'audit.py',
                 'private_socket_controls.py', 'real_bundle.py', 'bundle.py', 'dependency_runtime.py'):
        ref = f'{HISTORICAL}:{(HERE / name).relative_to(REPO)}'
        assert (HERE / name).read_bytes() == git('show', ref, cwd=REPO), name

    # The independent wire expectation and exact rendered text come from the
    # committed source-only host fixture, not the installed app or planner.
    acceptance = git('show', f'{HOST}:source/server/internal/server/google_calendar_events_acceptance_test.go',
                     cwd=REPO).decode()
    case, = json.loads(re.search(r'const calendarEventsCaseJSON = `([^`]+)`', acceptance)[1])
    readonly, = case['scopes']
    assert case['tool'] == TOOL and readonly == WRITE + '.readonly'
    want = re.search(r'wantExactText: `([^`]+)`', acceptance)[1]
    want = replace(want, 'fake@example.test', 'test@example.test')

    bootstrap = sources['seventeen_host_bootstrap.py']
    bootstrap = replace(bootstrap, 'str(Path(__file__).resolve().parent)', repr(str(HERE)))
    bootstrap = replace(bootstrap, "Path(__file__).with_name('audit.py')", f"Path({str(HERE / 'audit.py')!r})")
    assert bootstrap.count("'seventeen_host_payload.py'") == 2
    (work / 'bootstrap.py').write_text(bootstrap.replace("'seventeen_host_payload.py'", "'calendar_payload.py'"))

    payload = sources['seventeen_host_payload.py']
    start, end = payload.index('DRIVE_PATH ='), payload.index('def read_admission')
    payload = payload[:start] + f"CASE = {case!r}\nREPLY = {REPLY!r}\nSCRIPT = ('barrier', 'events', 'barrier')\n\n\n" + payload[end:]
    start = payload.index('            assert method == label.split')
    end = payload.index('\n\nclass Hook', start)
    # Preserve the inherited counter (including invalid attempts), bearer,
    # identity, duplicate-query and final HTTPS connection checks.
    payload = payload[:start] + '''            assert label == 'events'
            assert (method, 'https://' + target.netloc, target.path, body) == (
                CASE['method'], CASE['origin'], CASE['path'], CASE['body'])
            assert dict(pairs) == CASE['query']
            assert set(CASE['scopes']) <= current.granted_scopes
            self._attempts[-1] = label
            return 200, REPLY
''' + payload[end:]
    (work / 'calendar_payload.py').write_text(payload)

    go = sources['seventeen_host_overlay_test.go'].replace('Seventeen', 'TwentyOne')
    go = replace(go, '"without-drive-file"', json.dumps(MISSING))
    go = replace(go, 'scopes[driveFile] = true', f'''scopes[driveFile] = true
	const readonly = {json.dumps(readonly)}
	scopes[readonly] = true
	scopes[{json.dumps(WRITE)}] = true
	scopes["https://www.googleapis.com/auth/gmail.compose"] = true''')
    go = replace(go, 'scope != driveFile', 'scope != readonly')
    go = replace(go, 'len(tools.Tools) != 17', 'len(tools.Tools) != 21')
    go = replace(go, 'delete(names, driveTool)', '''delete(names, driveTool)
	const eventsTool = "get_events"
	for _, name := range []string{"create_sheet", "get_task", "draft_gmail_message", eventsTool} {
		if !names[name] { t.Fatal("missing catalog name", name) }
		delete(names, name)
	}''')
    start = go.index('\targs := map[string]any{"file_id"')
    end = go.index('\n\tif err := owned.Close()', start)
    go = go[:start] + r'''	var args map[string]any
	if err := json.Unmarshal([]byte(`ARGS`), &args); err != nil { t.Fatal(err) }
	if mode == "direct" {
		barrier := func(journal string) {
			t.Helper()
			b, e := call()
			want := "- attempts-" + journal + " (ID: synthetic)"
			if e != nil || b == nil || b.IsError || !strings.Contains("\n"+text(b)+"\n", "\n"+want+"\n") {
				t.Fatalf("attempt journal: want %s, got %v %v", want, e, b)
			}
			t.Log(want)
		}
		barrier("barrier")
		r, err := invoke(eventsTool, args)
		if err != nil || r == nil || r.IsError || len(r.Content) != 1 || text(r) != `EXPECTED` {
			t.Fatalf("unexpected Calendar page: %v %v", err, r)
		}
		barrier("barrier,events,barrier")
	} else {
		t.Log("shell launch: exact 21-tool catalog; no tool dispatch")
	}'''.replace('ARGS', json.dumps(case['args'])).replace('EXPECTED', want) + go[end:]
    go = replace(go, 'Name: driveTool, Arguments: args', 'Name: eventsTool, Arguments: args')
    (work / 'overlay_test.go').write_text(go)


def main():
    assert not sys.flags.optimize and Path.cwd() == REPO
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument('evidence', type=Path)
    parser.add_argument('--race', action='store_true')
    args = parser.parse_args()
    evidence = args.evidence.resolve()
    assert evidence.name == 'installed21.json' and evidence.parent.parent == SCRATCH
    assert evidence.parent.stat().st_mode & 0o777 == 0o700
    e = json.loads(evidence.read_text())
    assert (e['status'], e['source'], e['host'], e['manifest_sha256']) == ( 'ASSEMBLED_FIXTURE_ONLY', SOURCE, HOST, ANCHOR)
    root = (evidence.parent / 'relocated' / 'bundle').resolve()
    assert root.is_relative_to(evidence.parent) and root == Path(e['relocated'])
    _, old = baseline()
    verify(root, old)
    work = Path(tempfile.mkdtemp(prefix='race-' if args.race else 'normal-', dir=evidence.parent))
    print(work, flush=True)
    render(work)
    with subprocess.Popen(['/usr/bin/git', 'archive', HOST, 'source/server', 'source/enterpriseapi'],
                          cwd=REPO, stdout=subprocess.PIPE) as archive:
        with tarfile.open(fileobj=archive.stdout, mode='r|') as stream:
            stream.extractall(work / 'go-source', filter='data')
        assert archive.wait() == 0
    server = work / 'go-source/source/server'
    virtual = server / 'internal/googleworkspace/installed_twenty_one_bundle_test.go'
    assert not virtual.exists()
    overlay = work / 'overlay.json'
    overlay.write_text(json.dumps({'Replace': {str(virtual): str(work / 'overlay_test.go')}}))
    for name in ('go-cache', 'go-tmp'):
        (work / name).mkdir()
    # Authority roots use the canonical per-user temp directory, not an ACL
    # bypass for the scratch checkout. Check that neither mode leaks a root.
    authority_base = Path(tempfile.gettempdir()).resolve()
    before = set(authority_base.glob('gph-*'))
    with tempfile.TemporaryDirectory(prefix='i', dir=SCRATCH) as name:
        short = Path(name)
        preflight(evidence, work, short)
        for mode in ('shell', 'direct'):
            env = dict(os.environ, GOENV='off', GOFLAGS='', GOPROXY='off', GOSUMDB='off', GOVCS='*:off',
                       GOTOOLCHAIN='local', GOTELEMETRY='off', GOMAXPROCS='2', GOCACHE=str(work / 'go-cache'),
                       GOTMPDIR=str(work / 'go-tmp'),
                       CERCANO_BUNDLE_TEST_BOOTSTRAP=str(work / 'bootstrap.py'),
                       CERCANO_BUNDLE_TEST_BASE_CASES=str(HERE / 'sixteen_cases.json'),
                       CERCANO_BUNDLE_TEST_HOST_PYTHON=sys.executable, CERCANO_BUNDLE_TEST_ROOT=str(root),
                       CERCANO_BUNDLE_TEST_ANCHOR=ANCHOR, CERCANO_BUNDLE_TEST_MODE=mode,
                       CERCANO_BUNDLE_TEST_JOURNAL=str(work / mode))
            cmd = ['/opt/homebrew/bin/go', 'test', *(['-race'] if args.race else []), '-mod=readonly',
                   '-overlay', str(overlay), './internal/googleworkspace', '-p=1', '-parallel=1',
                   '-timeout=90s', '-run', f'^{TEST}$', '-count=1', '-v']
            try:
                log = work / f'{mode}.log'
                with log.open('w') as out:
                    p = subprocess.run(cmd, cwd=server, env=env, stdout=out, stderr=subprocess.STDOUT, timeout=420)
                print(log.read_text(), flush=True)
                assert p.returncode == 0, log
                for subtest in ('full-grants', MISSING):
                    assert f'--- PASS: {TEST}/{subtest} (' in log.read_text()
            finally:
                verify(root, old)
                assert not list(short.glob('gph-*'))
                assert set(authority_base.glob('gph-*')) == before, 'private authority root leaked'
                print(f'{mode}: installed inventory unchanged; no private authority roots left', flush=True)


if __name__ == '__main__':
    main()
