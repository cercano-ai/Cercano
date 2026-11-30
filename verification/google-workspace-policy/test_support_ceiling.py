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
DRIVE_POLICY = BASE / 'policy_drive_metadata.py'
DRIVE_RUNTIME = BASE / 'upstream_test_drive_metadata.py'
DRIVE = 'gdrive.drive_tools.update_drive_file'
DRIVE_COMMIT = 'e811fce9c1e414858c6961558cede5c6ce738b72'
DRIVE_HOST_TEST = Path('source/server/internal/server/google_drive_metadata_acceptance_test.go')
DRIVE_HOST_CASES = ['shortcut-local-success', 'get-failure', 'ambiguous-patch']
DRIVE_EVIDENCE = 'parent actual -race pass (6.874s), not reviewer execution; not in installed16; live disabled'
DRIVE_RUNTIME_LABEL = 'Drive runtime worker report; independent static source review'
DRIVE_HOST_LABEL = 'Parent `-race` pass (6.874s), not reviewer execution; not in installed16; live disabled'
DRIVE_CHECKPOINT_SOURCES = {str(p) for p in (
    DRIVE_POLICY, DRIVE_RUNTIME, DRIVE_HOST_TEST,
    BASE / 'patches/upstream_strict.patch', BASE / 'upstream_prepare.py',
    BASE / 'upstream_strict.py', BASE / 'upstream_test_prepare.py', BASE / 'workspace_app.py',
    DRIVE_HOST_TEST.with_name('google_seven_app_acceptance_test.go'),
    Path('verification/google-workspace-private/seven_app_acceptance_fixture.py'),
    Path('verification/google-workspace-private/test_drive_metadata_attempt_oracle.py'),
)}


def host_evidence(row):
    if row['tool_id'] == DRIVE:
        return DRIVE_EVIDENCE
    if row['tool_id'] == REPLACEMENT:
        return DOCS_EVIDENCE
    return HOST_EVIDENCE if row['disposition'] == 'implemented-offline-only' else 'pending/not selected'


def document_host_evidence(row):
    if row['tool_id'] == DRIVE:
        return DRIVE_HOST_LABEL
    return ('Source runtime reviewed; host/package/live pending' if row['tool_id'] == REPLACEMENT
            else 'Reviewed offline host; package/live pending')


COUNTS = dict(inventory=118, target_seven_app=84, implemented=17,
              deferred_seven_app=67, deferred_wider_service=33, excluded=1)
PARTITION = {'implemented-offline-only': 17, 'deferred-seven-app': 67,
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
    scopes = assignment(DRIVE_POLICY, 'SCOPES')
    assert isinstance(scopes, ast.Call) and ast.unparse(scopes.func) == 'frozenset'
    result.append(dict(tool_id=ast.literal_eval(assignment(DRIVE_POLICY, 'TOOL')),
                       service='drive', version='v3', branch='rename-description',
                       ordered_operations=list(ast.literal_eval(assignment(DRIVE_POLICY, 'OPERATIONS'))),
                       scopes=sorted(ast.literal_eval(scopes.args[0]))))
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
    args = ast.literal_eval(assignment(DRIVE_RUNTIME, 'ARGS'))
    result[DRIVE] = dict(arguments=args, requests=[
        dict(method=method, path='/drive/v3/files/' + args['file_id'])
        for method in ('GET', 'PATCH')],
        evidence=str(DRIVE_RUNTIME) + ':test_pinned_metadata_is_shortcut_local')
    return result


class SupportCeiling(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.ledger = json.loads((HERE / 'support-ledger.json').read_text())

    def test_exact_ceiling_and_cases(self):
        rows = [r for r in self.ledger['tools'] if r['disposition'] == 'implemented-offline-only']
        fields = ('tool_id', 'service', 'version', 'branch', 'scopes')
        actual = [{k: r[k] for k in fields + tuple(
            k for k in ('operation', 'ordered_operations') if k in r)} for r in rows]
        self.assertEqual(sorted(actual, key=lambda r:r['tool_id']), sorted(ceiling(), key=lambda r:r['tool_id']))
        self.assertEqual(len(rows), 17)
        expected_cases = cases()
        self.assertEqual({r['tool_id'] for r in rows}, set(expected_cases))
        for row in rows:
            self.assertEqual(row['case'], expected_cases[row['tool_id']])
            self.assertEqual(row['host_package_evidence'], host_evidence(row))

    def test_drive_is_explicitly_selectable(self):
        tree = ast.parse((ROOT / BASE / 'upstream_strict.py').read_text())
        policy = next(node for node in tree.body if isinstance(node, ast.ClassDef)
                      and node.name == 'ToolSetPolicy')
        init = next(node for node in policy.body if isinstance(node, ast.FunctionDef)
                    and node.name == '__post_init__')
        selections = [ast.unparse(node) for node in ast.walk(init)
                      if isinstance(node, ast.Compare)]
        self.assertIn('t not in (*_RUNTIME, *_SINGLE, drive.TOOL)', selections)

    def test_complete_inventory_dispositions(self):
        self.check_dispositions(self.ledger)

    def check_dispositions(self, ledger):
        self.assertEqual(ledger['schema_version'], 1)
        self.assertEqual(ledger['runtime_commit'], RUNTIME_COMMIT)
        self.assertEqual(ledger['upstream_pin'], UPSTREAM_PIN)
        self.assertEqual(ledger['host_review_commit'], HOST_COMMIT)
        self.assertEqual(ledger['drive_checkpoint'], dict(
            commit=DRIVE_COMMIT,
            review=dict(independent=True, kind='static source and host test wiring', executed_tests=False),
            host_test=dict(path=str(DRIVE_HOST_TEST), entry_point='TestGoogleDriveMetadataHostAcceptance',
                           cases=DRIVE_HOST_CASES),
            host_execution=dict(executor='parent', mode='-race', result='pass', elapsed_seconds=6.874),
            installed_fixture='installed16', included_in_installed_fixture=False,
        ))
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
        values = next(r for r in rows if r['tool_id'] == 'gsheets.sheets_tools.read_sheet_values')
        self.assertEqual(values['disposition'], 'deferred-seven-app')
        expected_cases = cases()
        for row in rows:
            if row['disposition'] == 'implemented-offline-only':
                runtime = expected_cases[row['tool_id']]['evidence'].split('/')[-1]
                if row['tool_id'] == DRIVE:
                    self.assertEqual(row['unit_runtime_evidence'], runtime + ' (runtime worker report; independent static source review)')
                else:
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
        reviewed = self.ledger['drive_checkpoint_sha256']
        self.assertEqual(set(reviewed), DRIVE_CHECKPOINT_SOURCES)
        for path, digest in self.ledger['source_sha256'].items():
            if path not in reviewed:
                self.assertEqual(hashlib.sha256((ROOT/path).read_bytes()).hexdigest(), digest, path)
            committed = subprocess.check_output(['git', 'show', RUNTIME_COMMIT + ':' + path], cwd=ROOT)
            self.assertEqual(hashlib.sha256(committed).hexdigest(), digest, path)
        for path, digest in reviewed.items():
            committed = subprocess.check_output(['git', 'show', DRIVE_COMMIT + ':' + path], cwd=ROOT)
            self.assertEqual(hashlib.sha256(committed).hexdigest(), digest, path)
            self.assertEqual(hashlib.sha256((ROOT/path).read_bytes()).hexdigest(), digest, path)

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
            drive = row['tool_id'] == DRIVE
            operations = row['ordered_operations'] if drive else [row['operation']]
            self.assertEqual(implementation[:4], [row['service'] + '/' + row['version'],
                             row['branch'], ' then '.join('`' + op + '`' for op in operations),
                             ' AND '.join('`' + s + '`' for s in row['scopes'])])
            self.assertEqual(implementation[4], (DRIVE_RUNTIME_LABEL if drive else
                                                 'TC; RT5:test_actual' if 'toolset' in row['case']['evidence']
                                                 else 'SP; RT10:test_actual'))
            self.assertEqual(implementation[5], document_host_evidence(row))
            self.assertEqual(json.loads(positive[0].strip('`')), row['case']['arguments'])
            requests = row['case']['requests'] if drive else [row['case']]
            self.assertEqual(positive[1], ' then '.join(f"`{r['method']} {r['path']}`" for r in requests))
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
        data = deepcopy(self.ledger)
        data['drive_checkpoint']['review']['executed_tests'] = True
        data['drive_checkpoint']['host_execution']['executor'] = 'reviewer'
        fixtures.append(data)
        data = deepcopy(self.ledger)
        data['drive_checkpoint']['included_in_installed_fixture'] = True
        fixtures.append(data)
        # A later tuple must not inherit the historical 15-tuple host label.
        for tool, label in ((DRIVE, HOST_EVIDENCE), (DRIVE, DOCS_EVIDENCE),
                            (REPLACEMENT, HOST_EVIDENCE),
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
                         (DRIVE_HOST_LABEL, 'Reviewed offline host; package/live pending'),
                         ('`drive.files.get` then `drive.files.update`', '`drive.files.update` then `drive.files.get`'),
                         ('SP; RT10:test_actual', 'SP; RT5:test_actual'),
                         ('Explicit EDIT only;', 'SUGGEST supported;')):
            self.assertIn(old, doc)
            with self.subTest(text=old), self.assertRaises(AssertionError):
                self.check_document(doc.replace(old, new, 1))


if __name__ == '__main__':
    unittest.main()
