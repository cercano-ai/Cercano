#!/usr/bin/env python3
"""Offline fake-outcome tests. No native session queries or app launches."""
import importlib.util
from pathlib import Path
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location('independent', ROOT / 'independent.py')
fixture = importlib.util.module_from_spec(spec)
spec.loader.exec_module(fixture)


class IndependentTests(unittest.TestCase):
    def test_protocol_fake_outcomes(self):
        with tempfile.TemporaryDirectory(prefix='cua-protocol-test-') as directory:
            binary = str(Path(directory) / 'test')
            subprocess.run(['/usr/bin/clang', '-std=c11', '-Wall', '-Wextra', '-Werror',
                            str(ROOT / 'test-independent-protocol.c'), '-o', binary],
                           check=True, timeout=30)
            for mode in range(5):
                with self.subTest(mode=mode):
                    subprocess.run([binary, str(mode)], check=True, timeout=5)

    def test_cleanup_classification(self):
        good = 'native_completion=PASS (observation only)\n'
        base = dict(launched=True, children_waited=True, open_rc=0, server_rc=0,
                    server_text=good + 'client.native_exit_observed=1\n', client_text=good)
        cases = [
            ({}, (True, True)),
            # Historical failure: failed observation, proven native exit.
            (dict(server_rc=2, server_text='native_completion=BLOCKED\nclient.native_exit_observed=1\n'), (False, True)),
            (dict(open_rc=1, client_text='native_completion=BLOCKED\n'), (False, True)),
            (dict(open_rc=-9, server_rc=-9), (False, True)),
            (dict(open_rc=-9, server_rc=-9, server_text=''), (False, False)),
            (dict(open_rc=None, server_rc=None, children_waited=False, server_text=''), (False, False)),
            (dict(server_text=good), (True, False)),
            (dict(server_text='client.native_exit_observed=0\n'), (False, False)),
            (dict(children_waited=False), (True, False)),
            (dict(launched=False, open_rc=None, server_rc=None, server_text='', client_text=''), (False, True)),
            (dict(launched=False, children_waited=False), (True, False)),
        ]
        for changes, expected in cases:
            with self.subTest(changes=changes):
                self.assertEqual(fixture.classify(**(base | changes)), expected)


if __name__ == '__main__':
    unittest.main()
