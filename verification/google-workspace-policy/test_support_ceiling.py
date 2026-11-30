"""Static support-ledger drift checks: AST/data only, no upstream/prepare imports."""
import ast
from collections import Counter
from copy import deepcopy
import hashlib
import json
import subprocess
from pathlib import Path
import unittest

ROOT = Path(__file__).resolve().parents[2]
HERE = Path(__file__).resolve().parent
BASE = Path('source/server/integrations/google_workspace')
PREFIX = 'https://www.googleapis.com/auth/'
RUNTIME_COMMIT = '5b50eaccb8c2fa16ef03988cd2e07899d258f9e6'
UPSTREAM_PIN = '6df4ad5a9fd1209f1e946c12cdffa64226b5f694'
HOST_COMMIT = 'd19011d92c40033d817a950fc65eb9a6e91adef7'
HOST_EVIDENCE = 'bounded offline host independently reviewed at ' + HOST_COMMIT + '; package/live pending'
REPLACEMENT = 'gdocs.docs_tools.find_and_replace_doc'
DOCS_EVIDENCE = 'source runtime independently reviewed at ' + RUNTIME_COMMIT + '; host/package/live pending'


def host_evidence(row):
    if row['tool_id'] == REPLACEMENT:
        return DOCS_EVIDENCE
    return HOST_EVIDENCE if row['disposition'] == 'implemented-offline-only' else 'pending/not selected'


def document_host_evidence(row):
    return ('Source runtime reviewed; host/package/live pending' if row['tool_id'] == REPLACEMENT
            else 'Reviewed offline host; package/live pending')


COUNTS = dict(inventory=118, target_seven_app=84, implemented=16,
              deferred_seven_app=68, deferred_wider_service=33, excluded=1)
PARTITION = {'implemented-offline-only': 16, 'deferred-seven-app': 68,
             'deferred-wider-service': 33, 'excluded-auth-admin-impersonation': 1}



def assignment(path, name):
    tree = ast.parse((ROOT / path).read_text())
    return next(n.value for n in tree.body if isinstance(n, ast.Assign)
                and any(isinstance(t, ast.Name) and t.id == name for t in n.targets))


def ceiling():
    """Read literal ceiling + descriptor arguments without executing Python."""
    old = ast.literal_eval(assignment(BASE / 'upstream_strict.py', '_RUNTIME'))
    result = []
    for tool, (service, version, alias, scope, branch, operation) in old.items():
        result.append(dict(tool_id=tool, service=service, version=version,
                           branch=branch, operation=operation, scopes=[PREFIX + scope]))
    for call in assignment(BASE / 'policy_single_operation.py', '_entries').elts:
        assert isinstance(call, ast.Call) and isinstance(call.func, ast.Name)
        assert call.func.id == 'descriptor'
        tool, service, version = [ast.literal_eval(a) for a in call.args[:3]]
        scopes = [PREFIX + s for s in ast.literal_eval(call.args[4])]
        branch, operation = [ast.literal_eval(a) for a in call.args[5:7]]
        result.append(dict(tool_id=tool, service=service, version=version,
                           branch=branch, operation=operation, scopes=scopes))
    return result


def cases():
    tools = [r['tool_id'] for r in ceiling()[:5]]
    result = {}
    for filename in ('upstream_test_toolset.py', 'upstream_test_seven_app.py'):
        for row in assignment(BASE / filename, 'CASES').elts:
            key = row.elts[0]
            tool = tools[ast.literal_eval(key.slice)] if isinstance(key, ast.Subscript) else ast.literal_eval(key)
            args, method, path = [ast.literal_eval(a) for a in row.elts[1:]]
            result[tool] = dict(arguments=args, method=method, path=path,
                                evidence=str(BASE / filename) + ':test_actual')
    return result


class SupportCeiling(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.ledger = json.loads((HERE / 'support-ledger.json').read_text())

    def test_exact_ceiling_and_cases(self):
        rows = [r for r in self.ledger['tools'] if r['disposition'] == 'implemented-offline-only']
        fields = ('tool_id', 'service', 'version', 'branch', 'operation', 'scopes')
        actual = [{k: r[k] for k in fields} for r in rows]
        self.assertEqual(sorted(actual, key=lambda r:r['tool_id']), sorted(ceiling(), key=lambda r:r['tool_id']))
        self.assertEqual(len(rows), 16)
        expected_cases = cases()
        self.assertEqual({r['tool_id'] for r in rows}, set(expected_cases))
        for row in rows:
            self.assertEqual(row['case'], expected_cases[row['tool_id']])
            self.assertEqual(row['host_package_evidence'], host_evidence(row))

    def test_complete_inventory_dispositions(self):
        self.check_dispositions(self.ledger)

    def check_dispositions(self, ledger):
        self.assertEqual(ledger['schema_version'], 1)
        self.assertEqual(ledger['runtime_commit'], RUNTIME_COMMIT)
        self.assertEqual(ledger['upstream_pin'], UPSTREAM_PIN)
        self.assertEqual(ledger['host_review_commit'], HOST_COMMIT)
        self.assertEqual(ledger['counts'], COUNTS)
        inv = json.loads((ROOT / 'verification/google-workspace-inventory/inventory.json').read_text())
        candidate = json.loads((HERE / 'candidate-policy.json').read_text())
        rows = ledger['tools']
        self.assertEqual(Counter(r['disposition'] for r in rows), PARTITION)
        self.assertEqual(len(rows), 118)
        self.assertEqual(len({r['tool_id'] for r in rows}), 118)
        self.assertEqual({r['tool_id'] for r in rows}, {r['module']+'.'+r['name'] for r in inv['tools']})
        self.assertEqual(sum(r['target_seven_app'] for r in rows), 84)
        self.assertEqual({r['tool_id'] for r in rows if r['target_seven_app']}, {r['tool_id'] for r in candidate['tools']})
        expected_cases = cases()
        for row in rows:
            if row['disposition'] == 'implemented-offline-only':
                runtime = expected_cases[row['tool_id']]['evidence'].split('/')[-1]
                unit = ('test_policy_tasks_calendar.py' if 'toolset' in runtime
                        else 'test_policy_single_operation.py')
                self.assertEqual(row['unit_runtime_evidence'], unit + ' + ' + runtime)
            else:
                self.assertEqual(row['unit_runtime_evidence'],
                                 'none for strict execution; candidate static evidence only')
            self.assertIn(row['disposition'], ('implemented-offline-only', 'deferred-seven-app', 'deferred-wider-service', 'excluded-auth-admin-impersonation'))
            self.assertIs(row['target_seven_app'], row['disposition'] in
                          ('implemented-offline-only', 'deferred-seven-app'))
            if row['disposition'] == 'excluded-auth-admin-impersonation':
                self.assertEqual(row['tool_id'], 'core.server.start_google_auth')
            self.assertEqual(row['host_package_evidence'], host_evidence(row))
            self.assertTrue(row['reason'])
            self.assertFalse(row['live_approved'])
            self.assertFalse(row['candidate_metadata_is_authority'])

    def test_source_and_historical_artifact_drift(self):
        for path, digest in self.ledger['source_sha256'].items():
            self.assertEqual(hashlib.sha256((ROOT/path).read_bytes()).hexdigest(), digest, path)
            committed = subprocess.check_output(['git', 'show', RUNTIME_COMMIT + ':' + path], cwd=ROOT)
            self.assertEqual(hashlib.sha256(committed).hexdigest(), digest, path)

    def test_document_exact_rows(self):
        self.check_document((ROOT / 'docs/google-workspace-strict-support.md').read_text())

    def check_document(self, doc):
        tables = {}
        for line in doc.splitlines():
            if not line.startswith('| `'):
                continue
            cells = [c.strip() for c in line.strip('|').split('|')]
            tool = cells[0].strip('`')
            tables.setdefault(tool, []).append(cells[1:])
        self.assertEqual(set(tables), {r['tool_id'] for r in self.ledger['tools']})
        labels = {'deferred-seven-app': 'Deferred',
                  'deferred-wider-service': 'Deferred wider service',
                  'excluded-auth-admin-impersonation': 'Excluded'}
        for row in self.ledger['tools']:
            entries = tables[row['tool_id']]
            if row['disposition'] != 'implemented-offline-only':
                self.assertEqual(entries, [[labels[row['disposition']], row['reason']]])
                continue
            self.assertEqual(len(entries), 2)
            implementation, positive = entries
            self.assertEqual(implementation[:4], [row['service'] + '/' + row['version'],
                             row['branch'], '`' + row['operation'] + '`',
                             ' AND '.join('`' + s + '`' for s in row['scopes'])])
            self.assertEqual(implementation[4], ('TC; RT5:test_actual' if 'toolset' in row['case']['evidence']
                                                 else 'SP; RT10:test_actual'))
            self.assertEqual(implementation[5], document_host_evidence(row))
            self.assertEqual(json.loads(positive[0].strip('`')), row['case']['arguments'])
            self.assertEqual(positive[1], '`' + row['case']['method'] + ' ' + row['case']['path'] + '`')
            self.assertEqual(positive[2], row['known_unsupported_branches'])

    def test_ledger_mutation_fixtures(self):
        def changed(field, value):
            data = deepcopy(self.ledger)
            data[field] = value
            return data
        fixtures = [changed('counts', dict(COUNTS, implemented=999)),
                    changed('runtime_commit', 'not-a-commit'),
                    changed('upstream_pin', '0' * 40),
                    changed('host_review_commit', RUNTIME_COMMIT)]
        data = deepcopy(self.ledger)
        next(r for r in data['tools'] if r['disposition'] == 'deferred-seven-app')['disposition'] = 'excluded-auth-admin-impersonation'
        fixtures.append(data)
        # Preserve totals but violate target/disposition membership.
        data = deepcopy(self.ledger)
        a = next(r for r in data['tools'] if r['disposition'] == 'deferred-seven-app')
        b = next(r for r in data['tools'] if r['disposition'] == 'deferred-wider-service')
        a['disposition'], b['disposition'] = b['disposition'], a['disposition']
        fixtures.append(data)
        for field in ('host_package_evidence', 'unit_runtime_evidence'):
            data = deepcopy(self.ledger)
            data['tools'][0][field] = 'approved'
            fixtures.append(data)
        # A new source-only tuple must not inherit the historical 15-tuple host label.
        for tool, label in ((REPLACEMENT, HOST_EVIDENCE),
                            ('gdocs.docs_tools.create_doc', DOCS_EVIDENCE)):
            data = deepcopy(self.ledger)
            next(r for r in data['tools'] if r['tool_id'] == tool)['host_package_evidence'] = label
            fixtures.append(data)
        for i, data in enumerate(fixtures):
            with self.subTest(fixture=i), self.assertRaises(AssertionError):
                self.check_dispositions(data)

    def test_document_mutation_fixtures(self):
        doc = (ROOT / 'docs/google-workspace-strict-support.md').read_text()
        lines = doc.splitlines()
        # Swap row-local fields while preserving every token in the document.
        for column in (2, 3, 4, 5):
            mutated = lines[:]
            indexes = [i for i, line in enumerate(lines) if line.startswith('| `gtasks.tasks_tools.')][:2]
            a, b = [lines[i].split('|') for i in indexes]
            if a[column] == b[column]:
                indexes[1] = next(i for i, line in enumerate(lines) if line.startswith('| `gdrive.drive_tools.search_drive_files`'))
                b = lines[indexes[1]].split('|')
            a[column], b[column] = b[column], a[column]
            for i, cells in zip(indexes, (a, b)):
                mutated[i] = '|'.join(cells)
            with self.subTest(column=column), self.assertRaises(AssertionError):
                self.check_document('\n'.join(mutated))
        for old, new in (('| Deferred |', '| Excluded |'),
                         ('Deferred: event, attendee', 'Supported: event, attendee'),
                         ('no events, freebusy or ACL operations.', 'events supported.'),
                         ('Source runtime reviewed; host/package/live pending', 'Reviewed offline host; package/live pending'),
                         ('SP; RT10:test_actual', 'SP; RT5:test_actual'),
                         ('Explicit EDIT only;', 'SUGGEST supported;')):
            self.assertIn(old, doc)
            with self.subTest(text=old), self.assertRaises(AssertionError):
                self.check_document(doc.replace(old, new, 1))


if __name__ == '__main__':
    unittest.main()
