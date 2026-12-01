"""Actual prepared-runtime launcher regression (sequential; no behavior mocks).

Run separately with the pinned venv Python after upstream_prepare.py.
"""
from pathlib import Path
import re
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

        # Collect separately under the real offline guard. Pin the suite names
        # independently so dropping a whole suite cannot shrink the oracle.
        expected_suites = {
            'strict', 'invocation_core', 'tasks_create', 'tasks_create_mcp',
            'toolset', 'seven_app', 'drive_metadata', 'sheets_add', 'get_task',
            'gmail_draft', 'get_events', 'sheets_read', 'list_tasks', 'tasks_item',
        }
        node = r'(upstream_test_\w+\.py::[^\n]+?)'
        collection = subprocess.run(
            [str(runtime / 'venv/bin/python'), str(preserved[1]), 'tests'],
            cwd=root, text=True, stdout=subprocess.PIPE,
            stderr=subprocess.STDOUT, timeout=180,
            env={
                'PATH': f'{runtime / "venv/bin"}:/usr/bin:/bin',
                'HOME': str(runtime / 'home'), 'TMPDIR': str(runtime / 'tmp'),
                'XDG_CONFIG_HOME': str(runtime / 'config'),
                'XDG_CACHE_HOME': str(runtime / 'cache'),
                'GOOGLE_APPLICATION_CREDENTIALS': str(runtime / 'home/absent-adc.json'),
                'WORKSPACE_MCP_CREDENTIALS_DIR': str(runtime / 'home/credentials'),
                'FASTMCP_HOME': str(runtime / 'home/fastmcp'),
                'PYTHONTZPATH': str(zoneinfo), 'TZDIR': str(zoneinfo),
                'PYTZ_TZDATADIR': str(zoneinfo), 'TZ': 'UTC',
                'LANG': 'en_US.UTF-8', 'DO_NOT_TRACK': '1', 'OTEL_SDK_DISABLED': 'true',
                'PYTHONNOUSERSITE': '1', 'PYTHONDONTWRITEBYTECODE': '1',
                'PYTEST_DISABLE_PLUGIN_AUTOLOAD': '1',
                'PYTEST_ADDOPTS': '--collect-only -qq',
            })
        self.assertEqual(collection.returncode, 0, collection.stdout)
        self.assertIn('OFFLINE GUARD blocked events: 0', collection.stdout)
        self.assertNotIn('OFFLINE GUARD BLOCKED', collection.stdout)
        expected_nodes = re.findall(rf'^{node}$', collection.stdout, re.MULTILINE)
        self.assertEqual({item.split('::', 1)[0] for item in expected_nodes},
                         {f'upstream_test_{suite}.py' for suite in expected_suites})
        self.assertRegex(collection.stdout, rf'(?m)^{len(expected_nodes)} tests collected\b')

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
                self.assertEqual(result.stdout.count('Ran 6 tests in '), 2)
                passed_nodes = re.findall(rf'^{node} PASSED[ \t]+\[ *\d+%\]$',
                                          result.stdout, re.MULTILINE)
                self.assertCountEqual(passed_nodes, expected_nodes)
                self.assertRegex(result.stdout,
                                 rf'(?m)^=+ {len(expected_nodes)} passed\b')
                self.assertIn('OFFLINE GUARD blocked events: 0', result.stdout)
                self.assertNotIn('OFFLINE GUARD BLOCKED', result.stdout)
                for path, content in before.items():
                    self.assertEqual(path.read_bytes(), content)
                print(f'clean-env inherited_timezone={bool(inherited)}: '
                      f'preparation 6+6; runtime {len(passed_nodes)}/{len(expected_nodes)} passed; '
                      'blocked 0; bytes unchanged')


if __name__ == '__main__':
    unittest.main()
