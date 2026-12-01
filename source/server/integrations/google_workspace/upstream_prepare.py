"""Reproduce the scratch-only adaptation with read-only git plumbing and no installation.
Run from repository root with the existing scratch venv Python.
"""
from pathlib import Path
import hashlib
import json
import shutil
import subprocess
import io
import tarfile
from pathlib import PurePosixPath

BASE = Path('source/server/integrations/google_workspace')
ROOT = Path('scratch/google-upstream-runtime')
SHA = '6df4ad5a9fd1209f1e946c12cdffa64226b5f694'
RUNNER_SHA256 = '2a2095a83313dd59fa3442ba821cb46bd81f0de3c51c7e6196704b796bc4a649'


def pinned_source(original, manifest):
    """Export only committed regular blobs, never files from the worktree.

    Dirty, untracked AND ignored files reject. Archive additionally makes copy
    provenance independent of worktree races, assume-unchanged and skip-worktree.
    Symlinks and submodules are deliberately not supported.
    """
    if manifest.get('sha') != SHA:
        raise RuntimeError('upstream manifest pin mismatch')
    def git(*args):
        return subprocess.run(['git', '-C', str(original), *args], check=True,
                              stdout=subprocess.PIPE, stderr=subprocess.PIPE).stdout
    if git('rev-parse', 'HEAD').decode().strip() != SHA:
        raise RuntimeError('upstream HEAD pin mismatch')
    git('diff', '--quiet', 'HEAD', '--')
    if (git('ls-files', '--others', '--exclude-standard', '-z') or
            git('ls-files', '--others', '--ignored', '--exclude-standard', '-z')):
        raise RuntimeError('untracked or ignored upstream files')
    entries = git('ls-tree', '-r', '-z', SHA).split(b'\0')
    expected = {}
    for entry in filter(None, entries):
        metadata, name = entry.split(b'\t', 1)
        mode, kind, oid = metadata.split()
        if mode not in (b'100644', b'100755') or kind != b'blob':
            raise RuntimeError('unsupported upstream tree entry')
        expected[name.decode()] = oid.decode()
    files = {}
    with tarfile.open(fileobj=io.BytesIO(git('archive', '--format=tar', SHA))) as archive:
        for item in archive:
            name = item.name
            path = PurePosixPath(name)
            if path.is_absolute() or '..' in path.parts:
                raise RuntimeError('unsafe archive path')
            if item.isdir():
                continue
            if not item.isfile() or name not in expected or name in files:
                raise RuntimeError('unexpected archive entry')
            data = archive.extractfile(item).read()
            blob = b'blob ' + str(len(data)).encode() + b'\0' + data
            if hashlib.sha1(blob).hexdigest() != expected[name]:
                raise RuntimeError('archive blob differs from pinned tree: ' + name)
            files[name] = data
    if set(files) != set(expected):
        raise RuntimeError('incomplete pinned source export')
    for name, digest in manifest['files'].items():
        if hashlib.sha256(files[name]).hexdigest() != digest:
            raise RuntimeError('upstream target hash mismatch: ' + name)
    return files


def main():
    manifest = json.loads((BASE / 'patches/upstream_strict.json').read_text())
    files = pinned_source(ROOT / 'upstream', manifest)
    runner_bytes = (ROOT / 'offline_runner.py').read_bytes()
    if hashlib.sha256(runner_bytes).hexdigest() != RUNNER_SHA256:
        raise RuntimeError('offline audit runner pin mismatch')
    target = ROOT / 'strict-copy'
    if target.exists():
        shutil.rmtree(target)
    target.mkdir()
    for name, data in files.items():
        destination = target / name
        destination.parent.mkdir(parents=True, exist_ok=True)
        destination.write_bytes(data)
    for patch_name in ('upstream_strict.patch', 'gmail_draft.patch', 'calendar_events.patch', 'sheets_read.patch', 'tasks_page.patch'):
        result = subprocess.run(['patch', '--batch', '--fuzz=0', '-p1', '-i',
                                 str((BASE / 'patches' / patch_name).resolve())],
                                cwd=target, check=True, capture_output=True, text=True)
        if 'offset' in result.stdout or 'fuzz' in result.stdout:
            raise RuntimeError('non-exact patch application')
        print(result.stdout, end='')
    package = target / 'cercano_google_strict'
    package.mkdir()
    (package / '__init__.py').write_text('')
    for name in ('private_admission.py', 'private_launcher.py', 'upstream_strict.py', 'workspace_app.py', 'policy_tasks_calendar.py', 'policy_documents.py', 'policy_gmail.py', 'policy_single_operation.py', 'policy_drive_metadata.py', 'policy_sheets_add.py', 'policy_gmail_draft.py', 'policy_calendar_events.py', 'policy_sheets_read.py', 'policy_tasks_page.py', 'policy_tasks_item.py'):
        shutil.copyfile(BASE / name, package / name)
    for name in ('upstream_test_strict.py', 'upstream_test_invocation_core.py', 'upstream_test_tasks_create.py', 'upstream_test_tasks_create_mcp.py', 'upstream_test_toolset.py', 'upstream_test_seven_app.py', 'upstream_test_drive_metadata.py', 'upstream_test_sheets_add.py', 'upstream_test_get_task.py', 'upstream_test_gmail_draft.py', 'upstream_test_get_events.py', 'upstream_test_sheets_read.py', 'upstream_test_list_tasks.py', 'upstream_test_tasks_item.py'):
        shutil.copyfile(BASE / name, target / name)
    # Reuse the existing guard verbatim; change only target and pytest selection.
    runner = runner_bytes.decode('utf-8')
    runner = runner.replace('ROOT / "upstream"', 'ROOT / "strict-copy"')
    runner = runner.replace('"tests/auth/test_external_oauth_provider.py"',
                            '"upstream_test_strict.py", "upstream_test_invocation_core.py", "upstream_test_tasks_create.py", "upstream_test_tasks_create_mcp.py", "upstream_test_toolset.py", "upstream_test_seven_app.py", "upstream_test_drive_metadata.py", "upstream_test_sheets_add.py", "upstream_test_get_task.py", "upstream_test_gmail_draft.py", "upstream_test_get_events.py", "upstream_test_sheets_read.py", "upstream_test_list_tasks.py", "upstream_test_tasks_item.py"')
    (ROOT / 'upstream_strict_runner.py').write_text(runner)


if __name__ == '__main__':
    main()
