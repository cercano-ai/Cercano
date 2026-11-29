"""Offline data consistency only. Never imports upstream or prepared runtime."""
import hashlib
import json
from pathlib import Path
import unittest

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
def load(name):
    return json.loads((HERE / name).read_text())

class PolicyConsistency(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.p = load('candidate-policy.json')
        cls.ops = load('operations.json')
        cls.inv = json.loads((ROOT/'verification/google-workspace-inventory/inventory.json').read_text())

    def test_exact_84_ids_and_historical_boundary(self):
        expected = {r['module']+'.'+r['name'] for r in self.inv['tools'] if r['disposition'] in ('candidate-seven-app','historical-implemented-sample')}
        rows = self.p['tools']
        self.assertEqual(len(rows), 84)
        self.assertEqual({r['tool_id'] for r in rows}, expected)
        self.assertEqual(sum(r['historical_implemented_sample'] for r in rows), 1)
        self.assertEqual(self.p['pin'], self.inv['pin'])

    def test_evidence_hashes(self):
        self.assertEqual(self.p['inventory_sha256'], hashlib.sha256((ROOT/'verification/google-workspace-inventory/inventory.json').read_bytes()).hexdigest())
        for path, digest in self.p['evidence_hashes'].items():
            self.assertEqual(hashlib.sha256((ROOT/path).read_bytes()).hexdigest(), digest, path)

    def test_finite_operations_and_deferred_gaps(self):
        origins = {'https://www.googleapis.com','https://gmail.googleapis.com','https://docs.googleapis.com','https://sheets.googleapis.com','https://slides.googleapis.com','https://tasks.googleapis.com'}
        for row in self.p['tools']:
            self.assertFalse(row['operation_catalog_is_authority'])
            self.assertTrue(row['scope_preflight'])
            self.assertTrue(row['effects'])
            self.assertTrue(row['operations'] or row['deferred_reason'])
            for gap in row['unresolved_api_calls']:
                self.assertEqual(gap['disposition'], 'deferred-before-effects')
                self.assertTrue(gap['reason'])
            for call in row['operations']:
                op = self.ops[call['operation']]
                self.assertIn(op['origin'], origins)
                self.assertNotIn('*', op['path_template'])
                self.assertIn(op['method'], ('GET','POST','PATCH','PUT','DELETE'))
                rule = call['candidate_rule']
                for key in ('origin','method','path_template'):
                    self.assertEqual(rule[key], op[key])
                self.assertLessEqual(set(rule['query_keys']), set(op['parameters']))
                self.assertEqual(rule['unknown_branch'], 'reject before effects')
                if call['dynamic_kwargs_need_expansion'] or call['unknown_parameter_keys']:
                    self.assertTrue(call['disposition'].startswith('deferred'))
                    self.assertTrue(call['deferred_reason'])

    def test_draft_scopes_and_source_decorators(self):
        self.assertIn('no live OAuth approval', self.p['status'])
        expected = sorted({s for r in self.p['tools'] for s in r['scope_union_draft_lower_bound']})
        self.assertEqual(expected, self.p['scope_union_draft_lower_bound'])
        inventory = {r['module']+'.'+r['name']:r for r in self.inv['tools']}
        for row in self.p['tools']:
            self.assertEqual(row['decorators'], inventory[row['tool_id']]['decorators'])
            self.assertEqual(row['signature_ast'], inventory[row['tool_id']]['signature_ast'])
            self.assertIn('unsupported', row['default_for_unmapped_branch'])

    def test_dynamic_preflight_and_variant_partition(self):
        rows = {r['name']:r for r in self.p['tools']}
        for name in ('create_doc','create_spreadsheet','manage_gmail_filter'):
            self.assertGreater(len(rows[name]['scope_preflight']), 1)
        for service, rules in load('request_variants.json').items():
            schemas = load('schemas/'+service+'.v1.json' if service != 'sheets' else 'schemas/sheets.v4.json')['schemas']
            allowed = set(rules['candidate_variants'])
            denied = set(rules['deferred_variants'])
            self.assertFalse(allowed & denied)
            self.assertEqual(allowed | denied, set(schemas['Request']['properties']))

    def test_review_regressions(self):
        rows = {r['name']: r for r in self.p['tools']}
        f = rows['manage_gmail_filter']
        sites = {o['source']: o for o in f['operations']}
        for line, verb in ((1974, 'get'), (1979, 'create'), (1981, 'delete')):
            self.assertTrue(sites[f'gmail/gmail_helpers.py:{line}']['operation'].endswith('.' + verb))
        update = f['branch_policy']['branches'][0]
        self.assertEqual(update['disposition'], 'deferred-before-io')
        self.assertIn('old.get', update['effective_action_ast'])
        self.assertIn('forward', update['required_before_create_ast'])
        b = rows['batch_modify_gmail_message_labels']
        self.assertTrue(any(x.get('when_ast') == 'verify is not False' and x.get('disposition') == 'deferred-before-io' for x in b['scope_preflight']))
        self.assertTrue(any(x['when_ast'].startswith('verify is False') for x in b['branch_policy']['branches']))
        for r in self.p['tools']:
            self.assertFalse(r['branch_policy']['authorization_complete'])
            self.assertEqual(r['branch_policy']['default'], 'deny-before-io')
            for o in r['operations']:
                self.assertFalse(o['candidate_rule']['authorization_complete'])
                if '**' in o['keyword_bindings_ast'] and not o['dynamic_kwargs_need_expansion']:
                    self.assertFalse(o['dynamic_kwargs_need_expansion'], o['source'])
                    proof = o['finite_kwargs_evidence']
                    self.assertTrue(proof['ordered_events'])
                    self.assertTrue(proof['value_provenance_function_ast'])
                    self.assertEqual(set(proof['keys']), {k for e in proof['ordered_events'] for k in e['values']})
                if 'media_body' in o['unknown_parameter_keys']:
                    self.assertEqual(o['disposition'], 'deferred-media-body')
        historical = next(r for r in self.p['tools'] if r['historical_implemented_sample'])
        self.assertEqual(historical['operations'][0]['finite_kwargs_evidence']['keys'], ['maxResults', 'pageToken'])
        task_events = historical['operations'][0]['finite_kwargs_evidence']['ordered_events']
        self.assertTrue(any(e['values'].get('maxResults') == 'max_results' and e['when'] for e in task_events))

    def test_static_kwargs_fail_closed(self):
        import ast
        from branch_evidence import finite_kwargs
        for source in ('def f():\n p = {}\n alias = p\n alias["unexpected"] = 1\n call(**p)', 'def f():\n p = {}\n mutate(p)\n call(**p)', 'def f():\n p = {}\n del p["key"]\n call(**p)', 'def f():\n p = unknown()\n call(**p)', 'def f():\n p = {}\n p[k] = v\n call(**p)', 'def f():\n p = {}\n p.update(other)\n call(**p)'):
            tree = ast.parse(source)
            self.assertIsNone(finite_kwargs(tree, len(source.splitlines()), 'p'))

class FinalRegressions(unittest.TestCase):
    def test_reviewer_probes_and_unhandled_bindings(self):
        import ast
        from branch_evidence import finite_kwargs
        setups = {
            'chained aliases': 'p = a = {}\na["unexpected"] = 1\ncall(**p)',
            'conditional walrus': 'p = {}\nif flag and (p := other): pass\ncall(**p)',
            'loop rebinding': 'p = {}\nfor p in dictionaries: pass\ncall(**p)',
            'same-line mutation': 'p = {}\np.update(other); call(**p)',
            'unpacking': 'p = {}\np, a = other\ncall(**p)',
            'with binding': 'p = {}\nwith other as p: pass\ncall(**p)',
            'import binding': 'p = {}\nimport other as p\ncall(**p)',
            'conditional initialization': 'if flag: p = {}\ncall(**p)',
            'same-line walrus': 'p = {}\ncall((p := other), **p)',
            'exception binding': 'p = {}\ntry: pass\nexcept Exception as p: pass\ncall(**p)',
            'match binding': 'p = {}\nmatch other:\n case {"x": p}: pass\ncall(**p)',
        }
        for label, setup in setups.items():
            source = 'def f():\n' + ''.join('    ' + x + '\n' for x in setup.splitlines())
            with self.subTest(label=label):
                self.assertIsNone(finite_kwargs(ast.parse(source), len(source.splitlines()), 'p'))

    def test_finite_conditional_and_copy_controls(self):
        import ast
        from branch_evidence import finite_kwargs
        source = 'def f():\n p = {}\n if flag: p["pageToken"] = token\n consume(**p)\n call(**p)'
        proof = finite_kwargs(ast.parse(source), 5, 'p')
        self.assertEqual(proof['keys'], ['pageToken'])
        self.assertTrue(proof['ordered_events'][1]['when'])
        self.assertFalse(proof['authorization_complete'])

    def test_check_nonmutation_and_drift(self):
        import build_policy as b
        import contextlib
        import io
        import tempfile
        from unittest.mock import patch
        # All temporary writes remain within the owned policy area.
        with tempfile.TemporaryDirectory(dir=HERE) as directory:
            out = Path(directory)
            with patch.object(b, 'OUT', out), contextlib.redirect_stdout(io.StringIO()):
                self.assertEqual(b.cli([]), 0)
                def snapshot():
                    return {str(p.relative_to(out)): (p.read_bytes(), p.stat().st_mtime_ns)
                            for p in out.rglob('*') if p.is_file()}
                def check(expected):
                    before = snapshot()
                    with patch.object(Path, 'write_bytes', side_effect=AssertionError('write')), patch.object(Path, 'write_text', side_effect=AssertionError('write')), patch.object(Path, 'mkdir', side_effect=AssertionError('mkdir')):
                        self.assertEqual(b.cli(['--check']), expected)
                    self.assertEqual(snapshot(), before)
                check(0)
                candidate = out / 'candidate-policy.json'
                original = candidate.read_bytes()
                data = json.loads(original)
                proof = next(o['finite_kwargs_evidence'] for r in data['tools'] for o in r['operations'] if o.get('finite_kwargs_evidence'))
                proof['value_provenance_function_ast'] += '\nsemantic_drift = True'
                candidate.write_text(json.dumps(data, indent=2, sort_keys=True) + '\n')
                check(1)
                candidate.write_bytes(original)
                matrix = out / 'matrix.md'
                matrix.write_bytes(matrix.read_bytes() + b'drift')
                check(1)
                matrix.unlink()
                check(1)
                (out / 'schemas' / 'gmail.v1.json').unlink()
                check(1)

    def test_extractor_version_pin(self):
        import build_policy as b
        import contextlib
        import io
        from unittest.mock import patch
        with patch.object(b.sys, 'version_info', (3, 13, 0)), patch.object(b, 'main') as main, contextlib.redirect_stderr(io.StringIO()):
            with self.assertRaises(SystemExit) as result:
                b.cli(['--check'])
            self.assertEqual(result.exception.code, 2)
            main.assert_not_called()

if __name__ == '__main__':
    unittest.main()
