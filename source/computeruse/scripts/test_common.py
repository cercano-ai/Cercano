"""Offline executable-override regression tests; only local stub tools execute."""
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

SCRIPTS = Path(__file__).resolve().parent
VARIABLES = ('GO', 'DOTNET', 'PROTOC')


class ExecutableOverridesTest(unittest.TestCase):
    def probe(self, mode):
        # Each import starts in a different directory, with no inherited overrides.
        with tempfile.TemporaryDirectory(prefix='computeruse overrides ') as tmp:
            invocation = Path(tmp).resolve()
            tools = invocation / 'tools with spaces'
            tools.mkdir()
            env = os.environ.copy()
            for name in VARIABLES:
                env.pop('COMPUTERUSE_' + name, None)
            env['COMPUTERUSE_CACHE'] = str(invocation / 'cache')
            expected = {}
            for name in VARIABLES:
                tool = tools / name.lower()
                tool.write_text('#!/bin/sh\nprintf "%s\\n" "' + name + ' stub"\n')
                tool.chmod(0o755)
                if mode == 'relative':
                    value = str(tool.relative_to(invocation))
                elif mode == 'dot-relative':
                    tool = invocation / name.lower()
                    tool.write_text('#!/bin/sh\nprintf "%s\\n" "' + name + ' stub"\n')
                    tool.chmod(0o755)
                    value = './' + name.lower()
                elif mode == 'absolute':
                    value = str(tool)
                elif mode == 'bare':
                    value = name.lower()
                else:
                    expected[name] = '/opt/homebrew/bin/' + name.lower()
                    continue
                env['COMPUTERUSE_' + name] = value
                expected[name] = value if mode == 'bare' else str(tool)
            env['PATH'] = str(tools) + os.pathsep + env.get('PATH', '')
            code = '''
import json, sys
sys.path.insert(0, sys.argv[1])
import common
names = ('GO', 'DOTNET', 'PROTOC')
values = {name: getattr(common, name) for name in names}
assert str(common.INVOCATION_CWD) == sys.argv[2]
assert str(common.ROOT) != sys.argv[2]
if sys.argv[3] != 'default':
    for name, value in values.items():
        # Exercise both working directories used by production validation/builds.
        for cwd in (common.ROOT, common.ROOT / 'dotnet'):
            assert common.run([value, 'argument with spaces'], cwd=cwd, capture=True) == name + ' stub\\n'
print(json.dumps(values))
'''
            result = subprocess.run(
                [sys.executable, '-B', '-c', code, str(SCRIPTS), str(invocation), mode],
                cwd=invocation, env=env, text=True, capture_output=True)
            self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
            self.assertEqual(json.loads(result.stdout), expected)

    def test_relative_paths_with_spaces(self):
        self.probe('relative')

    def test_explicit_dot_relative_paths(self):
        self.probe('dot-relative')

    def test_absolute_paths_with_spaces(self):
        self.probe('absolute')

    def test_bare_names_use_path(self):
        self.probe('bare')

    def test_defaults_remain_unchanged(self):
        # Inspect defaults without executing installed/native toolchains.
        self.probe('default')


if __name__ == '__main__':
    unittest.main()
