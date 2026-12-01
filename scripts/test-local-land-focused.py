"""Drive the focused gate with a real diff and a recording Go tool."""
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest


class FocusedTest(unittest.TestCase):
    def test_build_then_only_changed_packages(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            def git(*args):
                return subprocess.check_output(['git', *args], cwd=root).strip().decode()
            git('init', '-q')
            git('config', 'user.name', 'tester')
            git('config', 'user.email', 't@example.org')
            for module in ('source/server', 'source/clients/cli'):
                for package in ('changed', 'untouched'):
                    path = root / module / package / 'pkg.go'
                    path.parent.mkdir(parents=True)
                    path.write_text('package pkg\n')
            git('add', '.')
            git('commit', '-qm', 'base')
            base = git('rev-parse', 'HEAD')
            (root / 'source/server/changed/pkg.go').unlink()
            (root / 'source/server/changed/replacement.go').write_text('package pkg\n')
            git('add', '.')
            git('commit', '-qm', 'change')
            script = Path('scripts/local-land-focused.py')
            (root / 'scripts').mkdir()
            shutil.copy(Path(__file__).with_name(script.name), root / script)
            go = root / 'go'
            go.write_text('''#!/bin/sh
echo "$PWD $*" >> "$LOG"
case "$1" in
build) exit "$BUILD_RC";;
list) printf '%s\\n' "$PWD/changed" "$PWD/untouched";;
test) exit "$TEST_RC";;
esac
''')
            go.chmod(0o755)
            for build, test in [(0, 0), (1, 0), (0, 1)]:
                log = root / 'log'
                log.write_text('')
                env = dict(os.environ, LOG=str(log), PATH=tmp + ':' + os.environ['PATH'],
                           CERCANO_LAND_BASE=base, BUILD_RC=str(build), TEST_RC=str(test))
                result = subprocess.run([sys.executable, script], cwd=root, env=env, capture_output=True)
                self.assertEqual(result.returncode == 0, not (build or test), result.stderr)
                lines = log.read_text().splitlines()
                self.assertIn('/source/server build -o ', lines[0])
                self.assertEqual(len(lines), 1 if build else 3)
                if not build:
                    self.assertTrue(lines[-1].endswith(' test -count=1 -timeout=20m ./changed'), lines)


if __name__ == '__main__':
    unittest.main()
