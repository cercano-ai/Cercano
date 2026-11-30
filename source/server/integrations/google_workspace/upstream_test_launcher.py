"""Actual prepared-runtime launcher regression (sequential; no behavior mocks).

Run separately with the pinned venv Python after upstream_prepare.py.
"""
from pathlib import Path
import subprocess
import sys
import unittest


class LauncherTests(unittest.TestCase):
    def test_sanitized_timezone_environment(self):
        base = Path(__file__).resolve().parent
        root = base.parents[3]
        runtime = root / 'scratch/google-upstream-runtime'
        zoneinfo = (runtime / 'venv' /
                    f'lib/python{sys.version_info.major}.{sys.version_info.minor}' /
                    'site-packages/tzdata/zoneinfo').resolve(strict=True)
        preserved = (runtime / 'offline_runner.py',
                     runtime / 'upstream_strict_runner.py',
                     base / 'upstream_test_prepare.py')
        before = {path: path.read_bytes() for path in preserved}
        for inherited in ((), ('PYTHONTZPATH=/nonexistent-inherited-timezone',
                               'TZDIR=/nonexistent-inherited-timezone',
                               'PYTZ_TZDATADIR=/nonexistent-inherited-timezone',
                               'TZ=Pacific/Honolulu')):
            with self.subTest(inherited=bool(inherited)):
                result = subprocess.run(
                    ['/usr/bin/env', '-i', 'PATH=/usr/bin:/bin', *inherited,
                     '/bin/sh', '-x', str(base / 'upstream_run_offline.sh')],
                    cwd=root, text=True, stdout=subprocess.PIPE,
                    stderr=subprocess.STDOUT, timeout=180)
                self.assertEqual(result.returncode, 0, result.stdout)
                # Inspect the real shell's exec, not a replacement runner.
                dispatch = next(line for line in result.stdout.splitlines()
                                if line.startswith('+ exec env -i '))
                for key in ('PYTHONTZPATH', 'TZDIR', 'PYTZ_TZDATADIR'):
                    self.assertIn(f' {key}={zoneinfo} ', dispatch)
                self.assertIn(' TZ=UTC ', dispatch)
                self.assertNotIn('nonexistent-inherited-timezone', dispatch)
                self.assertEqual(result.stdout.count('Ran 5 tests in '), 2)
                self.assertIn('403 passed', result.stdout)
                self.assertIn('OFFLINE GUARD blocked events: 0', result.stdout)
                self.assertNotIn('OFFLINE GUARD BLOCKED', result.stdout)
                for path, content in before.items():
                    self.assertEqual(path.read_bytes(), content)
                print(f'clean-env inherited_timezone={bool(inherited)}: '
                      'preparation 5+5; runtime 403; blocked 0; bytes unchanged')


if __name__ == '__main__':
    unittest.main()
