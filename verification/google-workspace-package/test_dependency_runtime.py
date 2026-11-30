"""Host-only tests: never execute the downloaded runtime or dependency payload."""
import ast
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

HERE = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location('dependency_runtime', HERE / 'dependency_runtime.py')
runner = importlib.util.module_from_spec(spec)
spec.loader.exec_module(runner)


class RuntimeTests(unittest.TestCase):
    def test_policy_is_reviewed_policy_plus_owned_dependency_root_only(self):
        spec = importlib.util.spec_from_file_location('prior', HERE.parents[1] / 'scratch/google-package-real-input-runtime-probe.py')
        prior = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(prior)
        base = Path('/owned/example')
        extra = '(subpath ' + json.dumps(str(base / 'dependencies')) + ') '
        self.assertEqual(runner.profile(base).replace(extra, '', 1), prior.profile(base))
        self.assertIn('(literal "/")', runner.profile(base))
        self.assertNotIn('(subpath "/")', runner.profile(base))

    def test_launch_contract_and_control_order(self):
        tree = ast.parse((HERE / 'dependency_runtime.py').read_text())
        main = next(n for n in tree.body if isinstance(n, ast.FunctionDef) and n.name == 'main')
        invoke = next(n for n in main.body if isinstance(n, ast.FunctionDef) and n.name == 'invoke')
        scope = dict(vars(runner), profile=runner.profile, result={'runs': []}, save=lambda: None)
        exec(compile(ast.Module(body=[invoke], type_ignores=[]), '<test>', 'exec'), scope)
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            (base / 'dependencies').mkdir()
            with patch.object(runner.subprocess, 'run') as call:
                call.return_value.returncode = 0
                call.return_value.stdout = ''
                call.return_value.stderr = ''
                scope['invoke']('test', base, ['python', '-I', '-S', '-B'], 'runs')
                args, kwargs = call.call_args
                self.assertEqual(set(kwargs['env']), {'HOME', 'TMPDIR', 'PATH', 'LC_ALL'})
                self.assertEqual(kwargs['cwd'], base / 'dependencies')
                self.assertEqual(args[0][0], '/usr/bin/sandbox-exec')
                call.return_value.returncode = 1
                with self.assertRaises(AssertionError):
                    scope['invoke']('test', base, ['false'], 'runs')
        statements = [ast.unparse(n) for n in main.body]
        targets = [i for i, text in enumerate(statements) if text.startswith('invoke(')]
        self.assertEqual(len(targets), 2)
        for i in targets:
            self.assertTrue(statements[i - 1].startswith('controls('))
            self.assertIn("'-I', '-S', '-B'", statements[i])

    def test_inventory_rejects_mutations(self):
        for mutation in ['bytes', 'mode', 'extra', 'missing', 'symlink']:
            with self.subTest(mutation=mutation), tempfile.TemporaryDirectory() as tmp:
                base = Path(tmp)
                (base / 'runtime').mkdir()
                file = base / 'runtime/member'
                file.write_bytes(b'accepted')
                file.chmod(0o644)
                inventory = {'member': {'size': 8, 'sha256': hashlib.sha256(b'accepted').hexdigest(), 'mode': 0o644}}
                runner.verify(base, inventory)
                if mutation == 'bytes':
                    file.write_bytes(b'altered!')
                elif mutation == 'mode':
                    file.chmod(0o755)
                elif mutation == 'extra':
                    (base / 'runtime/extra').write_bytes(b'')
                elif mutation == 'missing':
                    file.unlink()
                else:
                    file.unlink()
                    file.symlink_to('/dev/null')
                with self.assertRaises((AssertionError, KeyError)):
                    runner.verify(base, inventory)



if __name__ == '__main__':
    unittest.main()
