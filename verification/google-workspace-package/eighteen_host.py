"""Verify installed18 with hash-guarded extensions of the installed17 harness.

Render only into fresh scratch; never rewrite an installed17 input or evidence.
"""
import argparse
from contextlib import redirect_stdout
import json
import os
import runpy
from pathlib import Path
import subprocess
import sys
import tempfile
import tarfile
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parent))
from eighteen_bundle import ANCHOR, HERE, REPO, SOURCE18, compare, previous
import bundle

TEMPLATES = {
    'seventeen_host_bootstrap.py': '4f24f89e8167029e495d9b4627de8c8b6dca4c2d78e7bf1c2059020a0e4d7415',
    'seventeen_host_payload.py': 'bbb4f8a58d0f8d03bd85e15645c3db5283fa228458914ee36bedc2ac1da9e66b',
    'seventeen_host_overlay_test.go': '19643d2164a42df0853bc9bc083911edfdef161418593afe95352d0565b61e98',
    'sixteen_cases.json': '141a4da045fbe72eb55e43bbe2ce9b1224090ad6abdb3b34b7878960399ee22d',
}


def replace(text, old, new):
    assert text.count(old) == 1, old
    return text.replace(old, new)


def render(work):
    sources = {}
    for name, sha in TEMPLATES.items():
        data = (HERE / name).read_bytes()
        assert bundle.digest(data) == sha, name
        sources[name] = data.decode()
    bootstrap = sources['seventeen_host_bootstrap.py']
    for name in ('bundle', 'audit'):
        old = f"str(Path(__file__).resolve().parent)" if name == 'bundle' else "Path(__file__).with_name('audit.py')"
        bootstrap = replace(bootstrap, old, repr(str(HERE)) if name == 'bundle' else f"Path({str(HERE / 'audit.py')!r})")
    (work / 'bootstrap.py').write_text(bootstrap)

    payload = sources['seventeen_host_payload.py']
    payload = replace(payload, "'PATCH-reset', 'barrier')", "'PATCH-reset', 'barrier',\n          'add', 'barrier', 'add-reset', 'barrier')")
    marker = "            assert method == label.split('-')[0]"
    payload = replace(payload, marker, '''            if label in ('add', 'add-reset'):
                assert (method, host, uri) == (
                    'POST', 'sheets.googleapis.com',
                    '/v4/spreadsheets/offline-sheet_1:batchUpdate?alt=json')
                assert 'https://www.googleapis.com/auth/spreadsheets' in current.granted_scopes
                assert json.loads(body, object_pairs_hook=unique_object) == {
                    'requests': [{'addSheet': {'properties': {'title': '  Résumé 📊  '}}}]}
                self._attempts[-1] = label
                if label == 'add-reset':
                    raise ConnectionResetError('SYNTHETIC_AMBIGUOUS_ADD')
                return 200, {'replies': [{'addSheet': {'properties': {'sheetId': 17}}}]}
''' + marker)
    (work / 'seventeen_host_payload.py').write_text(payload)

    go = sources['seventeen_host_overlay_test.go'].replace('Seventeen', 'Eighteen')
    go = replace(go, '"without-drive-file"', '"without-spreadsheets"')
    go = replace(go, 'scopes[driveFile] = true', '''scopes[driveFile] = true
	const sheetsScope = "https://www.googleapis.com/auth/spreadsheets"
	if !scopes[sheetsScope] || !scopes[sheetsScope+".readonly"] {
		t.Fatal("need both literal spreadsheets scopes to test non-substitution")
	}''')
    go = replace(go, 'scope != driveFile', 'scope != sheetsScope')
    go = replace(go, 'len(tools.Tools) != 17', 'len(tools.Tools) != 18')
    go = replace(go, 'delete(names, driveTool)', '''delete(names, driveTool)
	const sheetsTool = "create_sheet"
	if !names[sheetsTool] { t.Fatal("missing Sheets add-only tool") }
	delete(names, sheetsTool)''')
    marker = '\t} else {\n\t\tt.Log("shell launch: exact 17-tool catalog; no tool dispatch")'
    go = replace(go, marker, '''		const title = "  Résumé 📊  "
		sheetsArgs := map[string]any{"spreadsheet_id": "offline-sheet_1", "sheet_name": title}
		bad := map[string]any{"spreadsheet_id": "offline-sheet_1", "sheet_name": title, "insert_sheet_index": 0}
		if r, e := invoke(sheetsTool, bad); e != nil || r == nil || !r.IsError {
			t.Fatalf("non-add-only input not rejected: %v %v", e, r)
		}
		journal := "GET,PATCH,barrier,GET-401,barrier,GET,PATCH-reset,barrier"
		for i, suffix := range []string{",add,barrier", ",add-reset,barrier"} {
			r, e := invoke(sheetsTool, sheetsArgs)
			if e != nil || r == nil || r.IsError != (i == 1) {
				t.Fatalf("Sheets case %d: %v %v", i, e, r)
			}
			if i == 0 && !strings.Contains(text(r), "Successfully created sheet '"+title+"' (ID: 17) in spreadsheet offline-sheet_1") {
				t.Fatal("unexpected Sheets success", text(r))
			}
			journal += suffix
			b, e := call()
			want := "- attempts-" + journal + " (ID: synthetic)"
			if e != nil || b == nil || b.IsError || !strings.Contains("\\n"+text(b)+"\\n", "\\n"+want+"\\n") {
				t.Fatalf("Sheets case %d attempt journal: want %s, got %v %v", i, want, e, b)
			}
			t.Log(want)
		}
	} else {
		t.Log("shell launch: exact 18-tool catalog; no tool dispatch")''')
    (work / 'overlay_test.go').write_text(go)


def main():
    assert not sys.flags.optimize
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument('evidence', type=Path)
    parser.add_argument('output', type=Path)
    parser.add_argument('--race', action='store_true')
    args = parser.parse_args()
    evidence, output = args.evidence.resolve(), args.output.resolve()
    scratch = REPO / 'scratch'
    assert all(p.is_relative_to(scratch) for p in (evidence, output))
    e = json.loads(evidence.read_text())
    delta = json.loads(evidence.with_name('installed18-delta.json').read_text())
    compare(previous(), e)
    assert e['manifest_sha256'] == delta['manifest_sha256'] == ANCHOR
    assert delta['assembler_extension_sha256'] == bundle.digest((HERE / 'eighteen_bundle.py').read_bytes())
    assert (e['snapshot'], e['checkpoint']) == (SOURCE18.name, SOURCE18.commit)
    assert evidence.parent == Path(e['work']) and not (evidence.parent / 'assembled').exists()
    root = Path(e['relocated'])

    def verify():
        bundle.verify(root, ANCHOR)
        assert bundle.scan(root) == e['inventory_before'] == e['inventory_after']

    verify()
    work = Path(tempfile.mkdtemp(prefix='race-' if args.race else 'normal-', dir=output))
    print(work, flush=True)
    render(work)
    checkout = work / 'go-source'
    checkout.mkdir()
    # Use the committed Go host and its local module replacements, not the worktree.
    with subprocess.Popen(['/usr/bin/git', 'archive', SOURCE18.commit, 'source/server',
                           'source/enterpriseapi'], cwd=REPO, stdout=subprocess.PIPE) as archive:
        with tarfile.open(fileobj=archive.stdout, mode='r|') as stream:
            stream.extractall(checkout, filter='data')
        assert archive.wait() == 0
    server = checkout / 'source/server'
    virtual = server / 'internal/googleworkspace/installed_eighteen_bundle_test.go'
    assert not virtual.exists()
    overlay = work / 'overlay.json'
    overlay.write_text(json.dumps({'Replace': {str(virtual): str(work / 'overlay_test.go')}}))
    pre = subprocess.run([sys.executable, '-I', '-B', str(HERE / 'private_socket_controls.py'),
                          str(evidence), str(work)], capture_output=True, text=True, timeout=90)
    (work / 'socket-preflight.log').write_text(pre.stdout + pre.stderr)
    assert pre.returncode == 0, f'STOP: socket preflight failed: {work}'
    for name in ('go-cache', 'go-tmp'):
        (work / name).mkdir()
    for mode in ('shell', 'direct'):
        env = dict(os.environ, GOENV='off', GOFLAGS='', GOPROXY='off', GOSUMDB='off', GOVCS='*:off',
                   GOTOOLCHAIN='local', GOMAXPROCS='2', GOCACHE=str(work / 'go-cache'),
                   GOTMPDIR=str(work / 'go-tmp'), CERCANO_BUNDLE_TEST_BOOTSTRAP=str(work / 'bootstrap.py'),
                   CERCANO_BUNDLE_TEST_BASE_CASES=str(HERE / 'sixteen_cases.json'),
                   CERCANO_BUNDLE_TEST_HOST_PYTHON=sys.executable, CERCANO_BUNDLE_TEST_ROOT=str(root),
                   CERCANO_BUNDLE_TEST_ANCHOR=ANCHOR, CERCANO_BUNDLE_TEST_MODE=mode,
                   CERCANO_BUNDLE_TEST_JOURNAL=str(work / mode))
        cmd = ['/opt/homebrew/bin/go', 'test', *(['-race'] if args.race else []), '-mod=readonly',
               '-overlay', str(overlay), './internal/googleworkspace', '-p=1', '-parallel=1',
               '-timeout=90s', '-run', '^TestInstalledEighteenBundle$', '-count=1', '-v']
        try:
            with (work / (mode + '.log')).open('w') as log:
                p = subprocess.run(cmd, cwd=server, env=env, stdout=log,
                                   stderr=subprocess.STDOUT, timeout=420)
            text = (work / (mode + '.log')).read_text()
            print(mode, text, flush=True)
            assert p.returncode == 0
            for name in ('full-grants', 'without-spreadsheets'):
                assert f'--- PASS: TestInstalledEighteenBundle/{name} (' in text
        finally:
            verify()


if __name__ == '__main__':
    main()
