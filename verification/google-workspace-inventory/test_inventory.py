"""Standard-library tests only; no upstream imports or execution."""
import ast
import json
import subprocess
import unittest
from pathlib import Path

from extract import HERE, UPSTREAM, Inventory, evaluate, UNKNOWN, render, PIN


class InventoryTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.scanner = Inventory(UPSTREAM)
        cls.data = cls.scanner.build()
        cls.tools = {t['name']: t for t in cls.data['tools']}

    def test_pin(self):
        self.assertEqual(subprocess.check_output(['git', '-C', str(UPSTREAM), 'rev-parse', 'HEAD'], text=True).strip(), PIN)

    def test_full_snapshot_and_report_drift(self):
        self.assertEqual(self.data, json.loads((HERE / 'inventory.json').read_text()))
        self.assertEqual(render(self.data), (HERE / 'REPORT.md').read_text())

    def test_registration_accounting(self):
        # 112 directly decorated tools + six expansions from three factory calls.
        self.assertEqual(len(self.tools), 118)
        sites = self.data['registration_sites']
        self.assertEqual(len(sites), 115)
        indirect = [s for s in sites if s['source'].startswith(('core/comments.py:', 'core/tool_registry.py:'))]
        self.assertEqual(len(indirect), 3)  # two factory calls + generic unused tier wrapper
        self.assertEqual(sum(len(t['registration']) == 2 for t in self.tools.values()), 6)

    def test_review_cross_service_labels(self):
        families = {'gmail': ('gmail', 14), 'gappsscript': ('script', 11),
                    'gcontacts': ('people', 8), 'gsearch': ('customsearch', 2)}
        for family, (api, count) in families.items():
            tools = [t for t in self.tools.values() if t['service'] == family]
            self.assertEqual(len(tools), count)
            for t in tools:
                with self.subTest(tool=t['name']):
                    self.assertNotIn(api, t['cross_service_dependencies'])
        for name in ('get_script_project', 'manage_script_project'):
            self.assertIn('drive', self.tools[name]['cross_service_dependencies'])
        self.assertEqual(self.tools['get_script_activity']['cross_service_dependencies'], [])
        for app, api in (('document', 'docs'), ('spreadsheet', 'sheets'), ('presentation', 'slides')):
            for name in (f'list_{app}_comments', f'manage_{app}_comment'):
                t = self.tools[name]
                self.assertNotIn(api, t['cross_service_dependencies'])
                self.assertEqual(t['cross_service_dependencies'], ['drive'])

    def test_review_alias_registration_paths(self):
        paths = self.data.get('registration_alias_paths', [])
        calls = {c['source'] for p in paths for c in p['call_sites']}
        self.assertEqual(calls, {'core/server.py:450', 'core/server.py:453',
                                 'core/server.py:463', 'core/server.py:467',
                                 'core/tool_registry.py:129', 'core/tool_registry.py:135'})
        bindings = {b['source'] for p in paths for b in p['bindings']}
        self.assertEqual(bindings, {'core/server.py:448', 'core/tool_registry.py:125',
                                    'core/tool_registry.py:129'})
        self.assertEqual(paths[1]['wrapper_installation']['source'], 'core/tool_registry.py:139')
        self.assertTrue(all(p['named_tool_count_contribution'] == 0 for p in paths))
        self.assertEqual(self.data['counts']['by_disposition'], {
            'candidate-seven-app': 83, 'historical-implemented-sample': 1,
            'deferred-wider-service': 33, 'excluded-auth-admin-impersonation': 1})

    def test_scopes_and_factory_cross_service(self):
        t = self.tools['manage_spreadsheet_comment']
        self.assertEqual(t['service_dependencies'], ['drive', 'sheets'])
        self.assertIn('https://www.googleapis.com/auth/drive', t['resolved_scope_union_lower_bound'])
        self.assertTrue(any('_insert_cell_comment' in s for s in t['helper_closure']))
        self.assertTrue(any('_delete_comment_impl' in s for s in t['helper_closure']))
        self.assertEqual(self.tools['list_task_lists']['resolved_scope_union_lower_bound'], ['https://www.googleapis.com/auth/tasks.readonly'])

    def test_dynamic_action_dispatch_and_body_grants(self):
        for name in ('get_script_project', 'manage_script_project'):
            self.assertTrue(self.tools[name]['dynamic_scopes'])
            self.assertTrue(any(r['action_map'] for r in self.tools[name]['scope_requirements_including_helpers']))
        conditional = [t for t in self.tools.values() if any(r['resolution'] == 'conditional-body-grant-check-not-decorator' for r in t['scope_requirements_including_helpers'])]
        self.assertTrue(conditional)
        self.assertTrue(all(t['dynamic_scopes'] for t in conditional))

    def test_no_implicit_policy_support_or_safe_absence(self):
        for t in self.tools.values():
            self.assertEqual(t['runtime_support'], 'not-established-by-this-inventory')
            self.assertTrue(t['policy'].startswith('deny-until'))
            self.assertEqual(t['scope_classification'], 'unknown-not-verified-against-primary-Google-sources')
            for flag in t['flags'].values():
                self.assertEqual(flag['status'], 'source-call-indicator' if flag['evidence'] else 'unknown')
        self.assertEqual(self.tools['start_google_auth']['disposition'], 'excluded-auth-admin-impersonation')

    def test_no_eval_of_dynamic_expressions(self):
        for text in ('f()', 'a + b', 'x.y', '[x for x in values]'):
            self.assertIs(evaluate(ast.parse(text, mode='eval').body, {}), UNKNOWN)
        self.assertEqual(evaluate(ast.parse("['drive', SCOPE]", mode='eval').body, {'SCOPE': 'literal'}), ['drive', 'literal'])

    def test_hash_manifest_detects_source_drift(self):
        import hashlib
        for rel, digest in self.data['source_hashes'].items():
            self.assertEqual(hashlib.sha256((UPSTREAM / rel).read_bytes()).hexdigest(), digest)
        self.assertIn('auth/service_decorator.py', self.data['source_hashes'])

    def test_source_citations_exist(self):
        for t in self.tools.values():
            for citation in [t['source'], *[r['source'] for r in t['scope_requirements_including_helpers']]]:
                path, line = citation.rsplit(':', 1)
                self.assertLessEqual(int(line), len((UPSTREAM / path).read_text().splitlines()))


if __name__ == '__main__':
    unittest.main()
