"""Opt-in installed20 shell/catalog and synthetic final HTTPS host acceptance."""
import argparse
import json
import os
from pathlib import Path
import subprocess
import sys
import tarfile
import tempfile

sys.path.insert(0, str(Path(__file__).resolve().parent))
import bundle
from nineteen_host import TEMPLATES, replace
from twenty_bundle import ANCHOR, HERE, REPO, SOURCE20, baseline, compare, verify_installed


def render(work):
    sources = {}
    for name, sha in TEMPLATES.items():
        raw = (HERE / name).read_bytes()
        assert bundle.digest(raw) == sha, name
        sources[name] = raw.decode()

    bootstrap = sources['seventeen_host_bootstrap.py']
    bootstrap = replace(bootstrap, 'str(Path(__file__).resolve().parent)', repr(str(HERE)))
    bootstrap = replace(bootstrap, "Path(__file__).with_name('audit.py')", f"Path({str(HERE / 'audit.py')!r})")
    assert bootstrap.count("'seventeen_host_payload.py'") == 2
    bootstrap = bootstrap.replace("'seventeen_host_payload.py'", "'twenty_host_payload.py'")
    (work / 'bootstrap.py').write_text(bootstrap)

    # Inline the independent oracle, so the sandbox needs only the single
    # payload read allowance from the installed17 direct-mode template.
    payload = sources['seventeen_host_payload.py']
    start = payload.index('DRIVE_PATH =')
    end = payload.index('def read_admission', start)
    payload = payload[:start] + (HERE / 'twenty_draft_oracle.py').read_text() + '\n\n' + payload[end:]
    start = payload.index('            assert method == label.split')
    end = payload.index('\n\nclass Hook', start)
    payload = payload[:start] + '''            check_draft(current, method, host, uri, body)
            self._attempts[-1] = label
            if label == 'draft-lost':
                return None  # Loss is injected when reading the response, after request().
            return 200, {'id': 'offline-draft', 'message': {'id': 'offline-message'}}
''' + payload[end:]
    payload = replace(payload, '                        code, payload = self.reply',
                      '                        if self.reply is None:\n                            response_loss()\n                        code, payload = self.reply')
    (work / 'twenty_host_payload.py').write_text(payload)

    go = sources['seventeen_host_overlay_test.go'].replace('Seventeen', 'Twenty')
    go = replace(go, '"without-drive-file"', '"without-gmail-compose"')
    go = replace(go, 'scopes[driveFile] = true', '''scopes[driveFile] = true
	const compose = "https://www.googleapis.com/auth/gmail.compose"
	scopes[compose] = true
	if !scopes["https://www.googleapis.com/auth/gmail.send"] {
		t.Fatal("need send scope to check non-substitution for compose")
	}''')
    go = replace(go, 'scope != driveFile', 'scope != compose')
    go = replace(go, 'len(tools.Tools) != 17', 'len(tools.Tools) != 20')
    go = replace(go, 'delete(names, driveTool)', '''delete(names, driveTool)
	const draftTool = "draft_gmail_message"
	for _, name := range []string{"create_sheet", "get_task", draftTool} {
		if !names[name] { t.Fatal("missing catalog name", name) }
		delete(names, name)
	}''')
    start = go.index('\targs := map[string]any{"file_id"')
    end = go.index('\n\tif err := owned.Close()', start)
    go = go[:start] + r'''	args := map[string]any{"subject": "Offline draft café", "body": "Hello <world> & café\nAnother line", "include_signature": false}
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
		bad := map[string]any{"subject": args["subject"], "body": args["body"], "include_signature": false, "to": "forbidden@example.test"}
		if r, e := invoke(draftTool, bad); e != nil || r == nil || !r.IsError {
			t.Fatalf("recipient argument not rejected: %v %v", e, r)
		}
		barrier("barrier")
		if r, e := invoke(draftTool, args); e != nil || r == nil || r.IsError || !strings.Contains(text(r), "Draft created! Draft ID: offline-draft") {
			t.Fatalf("draft success: %v %v", e, r)
		}
		barrier("barrier,draft,barrier")
		if r, e := invoke(draftTool, args); e != nil || r == nil || !r.IsError || strings.Contains(text(r), "SYNTHETIC_DRAFT_RESPONSE_LOST") {
			t.Fatalf("draft response loss must fail without leaking transport error: %v %v", e, r)
		}
		barrier("barrier,draft,barrier,draft-lost,barrier")
	} else {
		t.Log("shell launch: exact 20-tool catalog; no tool dispatch")
	}''' + go[end:]
    go = replace(go, 'Name: driveTool, Arguments: args', 'Name: draftTool, Arguments: args')
    (work / 'overlay_test.go').write_text(go)


def preflight(evidence, work, short):
    # Render the same pinned controls with only the temporary directory base
    # changed. Keep sockets short enough for sockaddr_un and inside scratch.
    descriptor = replace((HERE / 'descriptor_controls.py').read_text(), "dir='/private/tmp'", f'dir={str(short)!r}')
    descriptor = replace(descriptor, 'here=Path(__file__).resolve().parent', f'here=Path({str(HERE)!r})')
    # The enclosing TemporaryDirectory is already private and fresh. A
    # second mkdtemp component would exceed Darwin's Unix socket path limit.
    controls = replace((HERE / 'controls.py').read_text(),
                       "Path(tempfile.mkdtemp(prefix='gpc2-',dir='/private/tmp'))",
                       f'Path({str(short)!r})')
    controls = replace(controls, 'import private_socket_controls as psc',
                       f'sys.path.extend([str(Path(__file__).resolve().parent), {str(HERE)!r}])\nimport private_socket_controls as psc')
    for name, text in [('descriptor_controls.py', descriptor), ('controls.py', controls)]:
        (work / name).write_text(text)
    with (work / 'socket-preflight.log').open('w') as log:
        p = subprocess.run([sys.executable, '-I', '-B', str(work / 'controls.py'), str(evidence), str(work)],
                           stdout=log, stderr=subprocess.STDOUT, timeout=90)
    assert p.returncode == 0, f'STOP: socket preflight failed: {work}'


def main():
    assert not sys.flags.optimize and Path.cwd() == REPO
    old = baseline()
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument('evidence', type=Path)
    parser.add_argument('output', type=Path)
    parser.add_argument('--race', action='store_true')
    args = parser.parse_args()
    evidence, output = args.evidence.resolve(), args.output.resolve()
    scratch = REPO / 'scratch'
    assert all(p.is_relative_to(scratch) for p in (evidence, output))
    e = json.loads(evidence.read_text())
    delta = json.loads(evidence.with_name('installed20-delta.json').read_text())
    compare(old, e)
    assert e['manifest_sha256'] == delta['manifest_sha256'] == ANCHOR
    assert delta['assembler_sha256'] == bundle.digest((HERE / 'twenty_bundle.py').read_bytes())
    assert evidence.parent == Path(e['work']) and not (evidence.parent / 'assembled').exists()
    root = Path(e['relocated']).resolve()
    assert root.is_relative_to(evidence.parent)
    verify_installed(root, e)
    assert output.is_dir()
    work = Path(tempfile.mkdtemp(prefix='race-' if args.race else 'normal-', dir=output))
    print(work, flush=True)
    render(work)
    checkout = work / 'go-source'
    checkout.mkdir()
    with subprocess.Popen(['/usr/bin/git', 'archive', SOURCE20.commit, 'source/server',
                           'source/enterpriseapi'], cwd=REPO, stdout=subprocess.PIPE) as archive:
        with tarfile.open(fileobj=archive.stdout, mode='r|') as stream:
            stream.extractall(checkout, filter='data')
        assert archive.wait() == 0
    server = checkout / 'source/server'
    virtual = server / 'internal/googleworkspace/installed_twenty_bundle_test.go'
    assert not virtual.exists()
    overlay = work / 'overlay.json'
    overlay.write_text(json.dumps({'Replace': {str(virtual): str(work / 'overlay_test.go')}}))
    for name in ('go-cache', 'go-tmp'):
        (work / name).mkdir()
    # As in installed19, the Go host test inherits the per-user TMPDIR for its
    # private authority root: the scratch checkout sits beneath an ancestor with
    # an ACL, which production authority correctly rejects (no trust bypass).
    authority_base = Path(os.path.realpath(tempfile.gettempdir()))
    before = set(authority_base.glob('gph-*'))
    with tempfile.TemporaryDirectory(prefix='i', dir=scratch) as name:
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
                   '-timeout=90s', '-run', '^TestInstalledTwentyBundle$', '-count=1', '-v']
            try:
                with (work / (mode + '.log')).open('w') as log:
                    p = subprocess.run(cmd, cwd=server, env=env, stdout=log,
                                       stderr=subprocess.STDOUT, timeout=420)
                text = (work / (mode + '.log')).read_text()
                print(mode, text, flush=True)
                assert p.returncode == 0, f'{mode} host acceptance failed; see {work / (mode + ".log")}'
                for name in ('full-grants', 'without-gmail-compose'):
                    assert f'--- PASS: TestInstalledTwentyBundle/{name} (' in text
            finally:
                verify_installed(root, e)
                assert not list(short.glob('gph-*')), 'private authority root leaked'
                assert set(authority_base.glob('gph-*')) == before, 'private authority root leaked'
                print(f'{mode}: installed inventory unchanged; no private authority roots left', flush=True)


if __name__ == '__main__':
    main()
