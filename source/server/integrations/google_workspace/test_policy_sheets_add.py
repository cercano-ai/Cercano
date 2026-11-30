"""Offline tests with an optional pinned validator and read-only source fixture."""
import ast
import asyncio
from copy import deepcopy
from dataclasses import FrozenInstanceError
from importlib.metadata import PackageNotFoundError, version
import json
from pathlib import Path
import re
import sys
from types import ModuleType, SimpleNamespace
import unittest

# Load the pure policy modules without application/package startup.
PACKAGE = '_isolated_sheets_add_policy'
pkg = ModuleType(PACKAGE)
pkg.__path__ = [str(Path(__file__).resolve().parent)]
sys.modules[PACKAGE] = pkg
p = __import__(PACKAGE + '.policy_sheets_add', fromlist=['preflight'])

UPSTREAM = Path(__file__).resolve().parents[4] / 'scratch/google-upstream-runtime/upstream'
SCOPE = 'https://www.googleapis.com/auth/spreadsheets'
OP = 'sheets.spreadsheets.batchUpdate'
ARGS = {'spreadsheet_id': 'grid_123-A', 'sheet_name': '  Q2 – 東京 📊  '}
BODY = {'requests': [{'addSheet': {'properties': {'title': ARGS['sheet_name']}}}]}
KWARGS = {'spreadsheetId': ARGS['spreadsheet_id'], 'body': BODY}
BASE = 'https://sheets.googleapis.com/v4/spreadsheets/grid_123-A:batchUpdate'
URL = BASE + '?alt=json'


def select(args=ARGS, granted=(SCOPE,), approved=(SCOPE,)):
    return p.preflight(args, granted, approved)


def string_cases():
    yield from (('spreadsheet_id', value, True) for value in ('_', 'a' * 255, 'a' * 256))
    yield from (('spreadsheet_id', value, False) for value in (
        '', 'a' * 257, None, True, 1, 'a/b', '..', 'a%2Fb', 'a?alt=json', ' x', 'é',
        'a\n', 'a\r\n', 'a\u2028', 'a\u2029', 'a' * 256 + '\n'))
    yield from (('sheet_name', value, True) for value in (
        'x', ARGS['sheet_name'], '界' * 99, '界' * 100, '📊' * 100,
        ' \u00a0e\u0301📊\u2028\u2029\u3000 ', '\ufeff', '\u200b', '\u00a0x\u00a0',
        '\ud7ff\ue000\U00010000\U0010ffff'))
    yield from (('sheet_name', value, False) for value in (
        '', '界' * 101, '📊' * 101, None, True, [], '\u00a0\u2003\u3000',
        'a\n', 'a\r\n', '界' * 100 + '\n', 'a\x00', 'a\x1f', 'a\x7f', 'a\x85', 'a\x9f',
        'a\ud800', '\udfff', '\ud83d\udcca'))
    # Derive blank cases from Python itself, independently of the schema spelling.
    for char in filter(str.isspace, map(chr, range(sys.maxunicode + 1))):
        yield 'sheet_name', char, False
        if '\x20' <= char < '\x7f' or char >= '\xa0':
            yield 'sheet_name', char + 'x' + char, True


class SheetsAddPolicyTests(unittest.TestCase):
    def test_schema_and_immutable_selection(self):
        schema = p.public_schema()
        self.assertEqual(set(schema['required']), set(ARGS))
        self.assertEqual(set(schema['properties']), set(ARGS))
        self.assertFalse(schema['additionalProperties'])
        self.assertEqual(schema['properties']['sheet_name']['maxLength'], 100)
        schema['properties'].clear()
        self.assertEqual(set(p.public_schema()['properties']), set(ARGS))
        args = dict(ARGS)
        selected = select(args)
        args['sheet_name'] = 'other'
        self.assertEqual(json.loads(selected.arguments_json), ARGS)
        self.assertEqual(selected.operations, (OP,))
        with self.assertRaises(FrozenInstanceError):
            selected.arguments_json = '{}'
        call = p.expected(selected, OP)
        self.assertEqual(call, KWARGS)
        call['body']['requests'].clear()
        self.assertEqual(p.expected(selected, OP), KWARGS)

    def test_requires_exactly_the_two_public_arguments(self):
        for args in (None, [], {}, {'spreadsheet_id': ARGS['spreadsheet_id']},
                     {'sheet_name': ARGS['sheet_name']}, {'sheet_name': 'a', 0: 'b'}):
            with self.subTest(args=args), self.assertRaises(p.Rejected):
                select(args)
        extras = {'source_sheet_name': ('Source', None),
                  'destination_spreadsheet_id': ('other', ARGS['spreadsheet_id'], None),
                  'insert_sheet_index': (0, 1, None), 'index': (0, None),
                  'service': (None,), 'user_google_email': ('owner@example.com',),
                  'body': (BODY,), 'requests': (BODY['requests'],), 'action': ('add',)}
        for key, values in extras.items():
            for value in values:
                with self.subTest(key=key, value=value), self.assertRaises(p.Rejected):
                    select({**ARGS, key: value})

    def _check_schema_parity(self, schema_accepts):
        for key, value, allowed in string_cases():
            with self.subTest(key=key, value=ascii(value)):
                args = {**ARGS, key: value}
                self.assertEqual(schema_accepts(args, key), allowed)
                if allowed:
                    selected = select(args)
                    self.assertEqual(json.loads(selected.arguments_json), args)
                    self.assertEqual(p.expected(selected, OP), {
                        'spreadsheetId': args['spreadsheet_id'],
                        'body': {'requests': [{'addSheet': {'properties': {
                            'title': args['sheet_name']}}}]},
                    })
                else:
                    with self.assertRaises(p.Rejected):
                        select(args)

    def test_schema_preflight_parity_stdlib(self):
        fields = p.public_schema()['properties']

        def schema_accepts(args, key):
            # Evaluate just the string constraints with JSON Schema search semantics.
            field = fields[key]
            value = args[key]
            self.assertEqual(field['type'], 'string')
            return (type(value) is str and field['minLength'] <= len(value) <= field['maxLength']
                    and re.search(field['not']['pattern'], value) is None
                    and ('pattern' not in field or re.search(field['pattern'], value) is not None))

        self._check_schema_parity(schema_accepts)

    def test_schema_preflight_parity_pinned_validator(self):
        try:
            installed = version('jsonschema')
        except PackageNotFoundError:
            self.skipTest('optional jsonschema 4.26.0 is not installed')
        if installed != '4.26.0':
            self.skipTest(f'expected pinned jsonschema 4.26.0, found {installed}')
        from jsonschema import Draft202012Validator

        schema = p.public_schema()
        Draft202012Validator.check_schema(schema)
        validator = Draft202012Validator(schema)
        self._check_schema_parity(lambda args, _: validator.is_valid(args))

    def test_literal_scope_in_both_grants_and_approval(self):
        self.assertEqual(p.SCOPES, frozenset({SCOPE}))
        for replacement in ((), ('sheets_write',), ('spreadsheets',), (SCOPE + '.readonly',),
                            ('https://www.googleapis.com/auth/drive',),
                            ('https://www.googleapis.com/auth/drive.file',)):
            with self.subTest(replacement=replacement):
                with self.assertRaises(p.Rejected):
                    select(granted=replacement)
                with self.assertRaises(p.Rejected):
                    select(approved=replacement)
        select(granted=(SCOPE, 'unrelated'), approved=(SCOPE, 'other'))

    def test_exact_discovery_binding_and_kwargs(self):
        selected = select()
        self.assertTrue(p.validate_call(selected, OP, KWARGS, service='sheets', version='v4'))
        for op, service, version in ((OP, 'drive', 'v4'), (OP, 'sheets', 'v3'),
                                     ('sheets.spreadsheets.get', 'sheets', 'v4'),
                                     ('sheets.spreadsheets.sheets.copyTo', 'sheets', 'v4')):
            with self.subTest(operation=op, service=service, version=version):
                with self.assertRaises(p.Rejected):
                    p.validate_call(selected, op, KWARGS, service=service, version=version)
        for kwargs in ({}, {'body': BODY}, {'spreadsheetId': ARGS['spreadsheet_id']},
                       {**KWARGS, 'spreadsheetId': 'other'}, {**KWARGS, 'alt': 'json'},
                       {**KWARGS, 'fields': '*'}, {**KWARGS, 'body': json.dumps(BODY)}):
            with self.subTest(kwargs=kwargs), self.assertRaises(p.Rejected):
                p.validate_call(selected, OP, kwargs, service='sheets', version='v4')

    def test_exact_wire_target_method_and_query(self):
        selected = select()
        self.assertTrue(p.validate_http(selected, OP, 'POST', URL, BODY))
        for method in ('GET', 'PATCH', 'post'):
            with self.subTest(method=method), self.assertRaises(p.Rejected):
                p.validate_http(selected, OP, method, URL, BODY)
        for url in (BASE, BASE + '?', BASE + '?alt=JSON', BASE + '?alt=%6ason', URL + '#',
                    URL + '&alt=json', URL + '&', URL + '&fields=*', URL + '&key=synthetic',
                    URL.replace('https:', 'http:'), URL.replace('sheets.', 'www.'),
                    URL.replace('.com/', '.com:443/'), URL.replace('://', '://user@'),
                    URL.replace('grid_123-A', 'other'), URL.replace('grid_123-A', '%67rid_123-A'),
                    URL.replace(':batchUpdate', '/batchUpdate'), URL + '\n'):
            with self.subTest(url=url), self.assertRaises(p.Rejected):
                p.validate_http(selected, OP, 'POST', url, BODY)
        with self.assertRaises(p.Rejected):
            p.validate_http(selected, 'sheets.spreadsheets.get', 'POST', URL, BODY)

    def test_exact_json_body_at_both_boundaries(self):
        selected = select()
        cases = [None, json.dumps(BODY), {}, {'requests': []},
                 {'requests': tuple(BODY['requests'])}, {'requests': BODY['requests'] * 2},
                 {**BODY, 'includeSpreadsheetInResponse': False},
                 {'requests': [{'duplicateSheet': {'sourceSheetId': 1}}]},
                 {'requests': [{'addSheet': {'properties': {}}}]}]
        for extra in ({'index': 0}, {'sheetId': 1}, {'title': ARGS['sheet_name'].strip()}, {'title': True}):
            body = deepcopy(BODY)
            body['requests'][0]['addSheet']['properties'].update(extra)
            cases.append(body)
        for body in cases:
            with self.subTest(body=body):
                with self.assertRaises(p.Rejected):
                    p.validate_call(selected, OP, {**KWARGS, 'body': body}, service='sheets', version='v4')
                with self.assertRaises(p.Rejected):
                    p.validate_http(selected, OP, 'POST', URL, body)

    def test_pinned_add_branch_emits_one_request_and_preserves_output(self):
        # Execute only the real function body, not upstream imports/decorators.
        path = UPSTREAM / 'gsheets/sheets_tools.py'
        node = next(n for n in ast.parse(path.read_text(encoding='utf-8')).body
                    if isinstance(n, ast.AsyncFunctionDef) and n.name == 'create_sheet')
        decorator = next(d for d in node.decorator_list if isinstance(d, ast.Call)
                         and isinstance(d.func, ast.Name) and d.func.id == 'require_google_service')
        self.assertEqual([ast.literal_eval(a) for a in decorator.args], ['sheets', 'sheets_write'])
        self.assertEqual((p.SERVICE, p.VERSION, p.DECORATOR_SCOPE), ('sheets', 'v4', 'sheets_write'))
        self.assertEqual([a.arg for a in node.args.args], [
            'service', 'user_google_email', 'spreadsheet_id', 'sheet_name',
            'source_sheet_name', 'insert_sheet_index', 'destination_spreadsheet_id'])
        self.assertEqual([ast.literal_eval(d) for d in node.args.defaults], [None] * 4)
        node.decorator_list = []
        tree = ast.Module(body=[ast.ImportFrom(module='__future__',
                          names=[ast.alias(name='annotations')], level=0), node], type_ignores=[])
        ns = {'asyncio': asyncio, 'logger': SimpleNamespace(info=lambda *_: None)}
        exec(compile(ast.fix_missing_locations(tree), str(path), 'exec'), ns)
        selected = select()
        trace = []

        def execute():
            trace.append('execute')
            return {'replies': [{'addSheet': {'properties': {'sheetId': 42, 'title': ARGS['sheet_name']}}}]}

        def batch_update(**kwargs):
            trace.append(('batchUpdate', kwargs))
            p.validate_call(selected, OP, kwargs, service='sheets', version='v4')
            return SimpleNamespace(execute=execute)

        def spreadsheets():
            trace.append('spreadsheets')
            return SimpleNamespace(batchUpdate=batch_update)  # No get/duplicate/copy facade.

        result = asyncio.run(ns['create_sheet'](SimpleNamespace(spreadsheets=spreadsheets),
                                                'owner@example.com', **ARGS))
        self.assertEqual(trace, ['spreadsheets', ('batchUpdate', KWARGS), 'execute'])
        self.assertEqual(result, f"Successfully created sheet '{ARGS['sheet_name']}' (ID: 42) "
                                 f"in spreadsheet {ARGS['spreadsheet_id']} for owner@example.com.")


if __name__ == '__main__':
    unittest.main()
