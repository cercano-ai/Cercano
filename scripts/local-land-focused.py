"""Build first, then test changed host packages against the reconciled trunk."""
import os
from pathlib import Path
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[1]
MODULES = ('source/server', 'source/clients/cli', 'source/enterpriseapi',
           'source/server/third_party/keyring')


def main():
    base = os.environ['CERCANO_LAND_BASE']
    changed = subprocess.check_output(['git', 'diff', '--no-renames', '--name-only', '-z',
                                       base, 'HEAD', '--'], cwd=ROOT)
    paths = [ROOT / os.fsdecode(p) for p in changed.split(b'\0') if p]
    with tempfile.TemporaryDirectory() as tmp:
        subprocess.run(['go', 'build', '-o', str(Path(tmp) / 'cercano'), './cmd/cercano/'],
                       cwd=ROOT / MODULES[0], check=True)
    for name in MODULES:
        module = ROOT / name
        files = [p for p in paths if module in p.parents and not any(
            ROOT / nested in p.parents for nested in MODULES if nested.startswith(name + '/'))]
        if not files or not module.is_dir():
            continue
        dirs = subprocess.check_output(['go', 'list', '-f', '{{.Dir}}', './...'],
                                       cwd=module, text=True).splitlines()
        packages = {Path(d) for d in dirs}
        selected = set()
        for file in files:
            if file in (module / 'go.mod', module / 'go.sum'):
                selected.update(packages)
            else:
                owner = next((d for d in file.parents if d in packages), None)
                if owner:
                    selected.add(owner)
        if selected:
            subprocess.run(['go', 'test', '-count=1', '-timeout=20m',
                            *('./' + str(d.relative_to(module)) for d in sorted(selected))],
                           cwd=module, check=True)


if __name__ == '__main__':
    main()
