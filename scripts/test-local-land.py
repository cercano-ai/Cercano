"""Exercise the configured landing command without building either module."""

import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
SERVER = 'source/server'
CLI = 'source/clients/cli'
RACE = ['internal/' + name for name in (
    'broker', 'failurelog', 'server', 'compactiongen', 'recap', 'hostsvc/persistence', 'taskrun',
)]
INVENTORY = {
    SERVER: ['internal/contextedit', 'internal/new', 'cmd/cercano', *RACE],
    CLI: ['', 'internal/form', 'internal/example_external', 'internal/new'],
}
FAKE_GO = '''#!/usr/bin/env python3
import json, os, sys
from pathlib import Path
module = str(Path.cwd().relative_to(os.environ['ROOT']))
log = Path(os.environ['LOG'])
with log.open('a') as f:
    print(json.dumps([[module, *sys.argv[1:]], os.environ.get('GORACE')]), file=f)
if len(log.read_text().splitlines()) == int(os.environ['FAIL_AT']):
    sys.exit(37)
if sys.argv[1:] == ['list', './...']:
    for pkg in json.loads(os.environ['PACKAGES'])[module]:
        print('/'.join(filter(None, ['cercano', module, pkg])))
'''


class GateTest(unittest.TestCase):
    def run_gate(self, fail_at=0, inventory=INVENTORY, gorace=None):
        with tempfile.TemporaryDirectory() as tmp:
            go = Path(tmp, 'go')
            go.write_text(FAKE_GO)
            go.chmod(0o755)
            log = Path(tmp, 'log')
            command, = [s.split(':', 1)[1].strip() for s in
                        (ROOT / '.cercano/gitflow.yaml').read_text().splitlines()
                        if s.startswith('test_command:')]
            env = {**os.environ, 'PATH': tmp + os.pathsep + os.environ['PATH'],
                   'PACKAGES': json.dumps(inventory), 'FAIL_AT': str(fail_at),
                   'LOG': str(log), 'ROOT': str(ROOT)}
            if gorace is None:
                env.pop('GORACE', None)
            else:
                env['GORACE'] = gorace
            result = subprocess.run(['sh', '-c', command], cwd=ROOT, env=env,
                                    capture_output=True, text=True)
            return result, [json.loads(line) for line in log.read_text().splitlines()]

    def test_partition_build_and_fail_fast(self):
        result, records = self.run_gate()
        self.assertEqual(result.returncode, 0, result.stderr)
        calls = [call for call, _ in records]
        self.assertEqual(calls[-1], [SERVER, 'build', '-o', 'bin/cercano', './cmd/cercano/'])
        self.assertEqual([c for c in calls if c[1] == 'list'],
                         [[m, 'list', './...'] for m in INVENTORY])
        expected = []
        for module, packages in INVENTORY.items():
            for pkg in packages:
                flags = ['-count=1']
                if pkg in ('internal/form', 'internal/contextedit'):
                    flags = []
                if pkg in RACE:
                    expected.append([module, ['-timeout=20m', '-race', '-count=1'], f'cercano/{module}/{pkg}'])
                flags.insert(0, '-timeout=20m')
                expected.append([module, flags, f'cercano/{module}/{pkg}'.rstrip('/')])
        actual = []
        for module, verb, *args in calls:
            if verb == 'test':
                flags = [a for a in args if a.startswith('-')]
                actual.extend([module, flags, a] for a in args if not a.startswith('-'))
        self.assertCountEqual(actual, expected)
        for n in range(1, len(calls) + 1):
            with self.subTest(failure_at=n):
                result, failed = self.run_gate(n)
                self.assertEqual(result.returncode, 37, result.stderr)
                self.assertEqual(failed, records[:n])

    def test_gorace_only_changes_for_race_tests(self):
        custom = "history_size=4:log_path='/tmp/race reports' atexit_sleep_ms=250"
        for inherited, race_value in (
            (None, 'atexit_sleep_ms=0'),
            ('', 'atexit_sleep_ms=0'),
            (custom, custom + ' atexit_sleep_ms=0'),
        ):
            with self.subTest(gorace=inherited):
                result, records = self.run_gate(gorace=inherited)
                self.assertEqual(result.returncode, 0, result.stderr)
                race = []
                for call, value in records:
                    if call[1] == 'test' and '-race' in call[2:]:
                        race.append(value)
                    else:
                        self.assertEqual(value, inherited, call)
                self.assertEqual(race, [race_value])

    def test_discovery_failure_and_empty_inventory_report_distinct_reasons(self):
        result, records = self.run_gate(fail_at=1)
        self.assertEqual(result.returncode, 37)
        self.assertIn('Suite setup: Could not discover Go packages in source/server', result.stderr)
        self.assertEqual(records, [[[SERVER, 'list', './...'], None]])

        result, records = self.run_gate(inventory={SERVER: []})
        self.assertNotEqual(result.returncode, 0)
        self.assertIn('No Go packages discovered in source/server', result.stderr)
        self.assertEqual(records, [[[SERVER, 'list', './...'], None]])

    def test_missing_race_package_is_red(self):
        result, records = self.run_gate(inventory={SERVER: RACE[:-1]})
        self.assertNotEqual(result.returncode, 0)
        self.assertIn('taskrun', result.stderr)
        self.assertEqual(records, [[[SERVER, 'list', './...'], None]])


if __name__ == '__main__':
    unittest.main()
