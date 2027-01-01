"""Isolated tests for cercano-d.sh and install-cercano-d.sh: synthetic checkout,
temporary HOME/state and a mocked `open` on PATH. Nothing real is launched."""
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

HERE = Path(__file__).resolve().parent


class CercanoDLauncherTest(unittest.TestCase):
    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp()).resolve()
        self.addCleanup(shutil.rmtree, str(self.tmp))
        self.repo = self.tmp / "check out's $(touch pwned)"
        self.desktop = self.repo / 'source/clients/desktop'
        (self.desktop / 'bin/Cercano.app').mkdir(parents=True)
        for name in ('cercano-d.sh', 'install-cercano-d.sh'):
            shutil.copy(str(HERE / name), str(self.desktop / name))
        tools = self.tmp / 'tools'
        tools.mkdir()
        self.log = self.tmp / 'open.log'
        mock = tools / 'open'
        mock.write_text('#!/bin/sh\nfor a in "$@"; do printf \'%s\\n\' "$a"; done > "$FAKE_OPEN_LOG"\n')
        mock.chmod(0o755)
        self.state = self.tmp / 'state'
        self.state.mkdir()
        self.env = {k: v for k, v in os.environ.items() if not k.startswith('CERCANO_')}
        self.env.update(PATH=str(tools) + ':' + os.environ['PATH'], HOME=str(self.tmp / 'home'),
                        FAKE_OPEN_LOG=str(self.log), CERCANO_DEVELOPMENT_STATE=str(self.state),
                        CERCANO_REPO='/inherited/main')

    def launch(self, script, *args):
        r = subprocess.run([str(script), *args], cwd='/', env=self.env, stdout=subprocess.PIPE,
                           stderr=subprocess.PIPE, universal_newlines=True, timeout=30)
        self.assertEqual(r.returncode, 0, r.stderr)
        return self.log.read_text().splitlines()

    def assert_trusted(self, argv, *args):
        app = str(self.desktop / 'bin/Cercano.app')
        self.assertEqual(argv, ['-n', '--env', 'CERCANO_REPO=' + str(self.repo), app, '--args', *args])
        self.assertFalse((Path('/') / 'pwned').exists())

    def test_template_passes_own_checkout_not_inherited(self):
        self.assert_trusted(self.launch(self.desktop / 'cercano-d.sh'))

    def test_generated_launcher_passes_stamped_checkout(self):
        dest = self.tmp / 'cercano_d'
        r = subprocess.run(['bash', str(self.desktop / 'install-cercano-d.sh'), '--destination', str(dest)],
                           env=self.env, stdout=subprocess.PIPE, stderr=subprocess.PIPE, universal_newlines=True)
        self.assertEqual(r.returncode, 0, r.stderr)
        self.assert_trusted(self.launch(dest))

    def test_explicit_and_ordinary_arguments_are_unchanged(self):
        self.assert_trusted(self.launch(self.desktop / 'cercano-d.sh', '--dev-host', '/x/s.json'),
                            '--dev-host', '/x/s.json')
        self.assert_trusted(self.launch(self.desktop / 'cercano-d.sh', '--daylight'), '--daylight')
        (self.state / 'current-target.json').write_text('{}')
        self.assert_trusted(self.launch(self.desktop / 'cercano-d.sh', '--daylight'), '--daylight', '--dev-host')


if __name__ == '__main__':
    unittest.main()
