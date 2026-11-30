"""Verify installed19 with hash-guarded extensions of the installed17 harness.

Render only into fresh scratch; never rewrite an installed17 input or evidence.
"""
import argparse
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import tarfile

sys.path.insert(0, str(Path(__file__).resolve().parent))
from nineteen_bundle import ANCHOR, HERE, REPO, SOURCE19, compare, previous, verify_helpers, verify_installed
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
    bootstrap = bootstrap.replace("'seventeen_host_payload.py'", "'nineteen_host_payload.py'")
    (work / 'bootstrap.py').write_text(bootstrap)

    payload = sources['seventeen_host_payload.py']
    start = payload.index('DRIVE_PATH =')
    end = payload.index('def read_admission', start)
    payload = payload[:start] + '''TASK_TARGET = '/tasks/v1/lists/offline-list_1/tasks/offline-task_2?alt=json'
SCRIPT = ('get-task', 'barrier', 'get-task-reset', 'barrier')
DATA = {'id': 'offline-task_2', 'title': 'Installed synthetic task',
        'selfLink': 'https://never-follow.invalid/self',
        'webViewLink': 'https://never-follow.invalid/view',
        'nextPageToken': 'not-authority'}


''' + payload[end:]
    start = payload.index('            assert method == label.split')
    end = payload.index('\n\nclass Hook', start)
    payload = payload[:start] + '''            # Exact final HTTPS request, including the two distinct IDs and query bytes.
            assert (method, host, uri, body) == ('GET', 'tasks.googleapis.com', TASK_TARGET, None)
            assert headers['accept-encoding'] == 'identity'
            assert 'https://www.googleapis.com/auth/tasks.readonly' in current.granted_scopes
            self._attempts[-1] = label
            if label == 'get-task-reset':
                raise ConnectionResetError('SYNTHETIC_GET_TASK_RESET')
            return 200, DATA
''' + payload[end:]
    (work / 'nineteen_host_payload.py').write_text(payload)

    go = sources['seventeen_host_overlay_test.go'].replace('Seventeen', 'Nineteen')
    go = replace(go, '"without-drive-file"', '"without-tasks-readonly"')
    go = replace(go, 'scopes[driveFile] = true', '''scopes[driveFile] = true
	const readonly = "https://www.googleapis.com/auth/tasks.readonly"
	if !scopes[readonly] || !scopes["https://www.googleapis.com/auth/tasks"] {
		t.Fatal("need both literal Tasks scopes to test non-substitution")
	}''')
    go = replace(go, 'scope != driveFile', 'scope != readonly')
    go = replace(go, 'len(tools.Tools) != 17', 'len(tools.Tools) != 19')
    go = replace(go, 'delete(names, driveTool)', '''delete(names, driveTool)
	for _, name := range []string{"create_sheet", "get_task"} {
		if !names[name] { t.Fatal("missing catalog name", name) }
		delete(names, name)
	}''')
    start = go.index('	args := map[string]any{"file_id"')
    end = go.index('\n	if err := owned.Close()', start)
    go = go[:start] + r'''	const taskTool = "get_task"
	args := map[string]any{"task_list_id": "offline-list_1", "task_id": "offline-task_2"}
	if mode == "direct" {
		bad := map[string]any{"task_list_id": "offline-list_1", "task_id": "offline-task_2", "extra": true}
		if r, e := invoke(taskTool, bad); e != nil || r == nil || !r.IsError {
			t.Fatalf("extra argument not rejected: %v %v", e, r)
		}
		for i, journal := range []string{"get-task,barrier", "get-task,barrier,get-task-reset,barrier"} {
			r, e := invoke(taskTool, args)
			if e != nil || r == nil || r.IsError != (i == 1) {
				t.Fatalf("get_task case %d: %v %v", i, e, r)
			}
			if i == 0 {
				for _, want := range []string{"Installed synthetic task", "https://never-follow.invalid/self", "https://never-follow.invalid/view"} {
					if !strings.Contains(text(r), want) { t.Fatalf("missing %q in %s", want, text(r)) }
				}
			}
			b, e := call()
			want := "- attempts-" + journal + " (ID: synthetic)"
			if e != nil || b == nil || b.IsError || !strings.Contains("\n"+text(b)+"\n", "\n"+want+"\n") {
				t.Fatalf("case %d attempt journal: want %s, got %v %v", i, want, e, b)
			}
			t.Log(want)
		}
	} else {
		t.Log("shell launch: exact 19-tool catalog; no tool dispatch")
	}''' + go[end:]
    go = replace(go, 'Name: driveTool, Arguments: args', 'Name: taskTool, Arguments: args')
    (work / 'overlay_test.go').write_text(go)


def main():
    assert not sys.flags.optimize and Path.cwd() == REPO
    verify_helpers('audit.py', 'private_socket_controls.py', 'controls.py',
                   'descriptor_controls.py', 'network_probe.py',
                   'real_bundle.py', 'bundle.py', 'dependency_runtime.py', 'reviewed_snapshots.py')
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument('evidence', type=Path)
    parser.add_argument('output', type=Path)
    parser.add_argument('--race', action='store_true')
    args = parser.parse_args()
    evidence, output = args.evidence.resolve(), args.output.resolve()
    scratch = REPO / 'scratch'
    assert all(p.is_relative_to(scratch) for p in (evidence, output))
    e = json.loads(evidence.read_text())
    delta = json.loads(evidence.with_name('installed19-delta.json').read_text())
    compare(previous(), e)
    assert e['manifest_sha256'] == delta['manifest_sha256'] == ANCHOR
    assert delta['assembler_extension_sha256'] == bundle.digest((HERE / 'nineteen_bundle.py').read_bytes())
    assert (e['snapshot'], e['checkpoint']) == (SOURCE19.name, SOURCE19.commit)
    assert evidence.parent == Path(e['work']) and not (evidence.parent / 'assembled').exists()
    root = Path(e['relocated'])

    def verify():
        verify_installed(root, e)

    verify()
    assert output.name.startswith('installed19-') and output.is_dir()
    work = Path(tempfile.mkdtemp(prefix='race-' if args.race else 'normal-', dir=output))
    print(work, flush=True)
    render(work)
    checkout = work / 'go-source'
    checkout.mkdir()
    # Use the committed Go host and its local module replacements, not the worktree.
    with subprocess.Popen(['/usr/bin/git', 'archive', SOURCE19.commit, 'source/server',
                           'source/enterpriseapi'], cwd=REPO, stdout=subprocess.PIPE) as archive:
        with tarfile.open(fileobj=archive.stdout, mode='r|') as stream:
            stream.extractall(checkout, filter='data')
        assert archive.wait() == 0
    server = checkout / 'source/server'
    virtual = server / 'internal/googleworkspace/installed_nineteen_bundle_test.go'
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
               '-timeout=90s', '-run', '^TestInstalledNineteenBundle$', '-count=1', '-v']
        try:
            with (work / (mode + '.log')).open('w') as log:
                p = subprocess.run(cmd, cwd=server, env=env, stdout=log,
                                   stderr=subprocess.STDOUT, timeout=420)
            text = (work / (mode + '.log')).read_text()
            print(mode, text, flush=True)
            assert p.returncode == 0
            for name in ('full-grants', 'without-tasks-readonly'):
                assert f'--- PASS: TestInstalledNineteenBundle/{name} (' in text
        finally:
            verify()


if __name__ == '__main__':
    main()
