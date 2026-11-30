"""Offline serializer evidence only, not host admission or Google acceptance.

From the repository root, using the existing checkout and venv:
    scratch/google-upstream-runtime/venv/bin/python -IB source/server/integrations/google_workspace/test_sheets_add_discovery_serialization.py
"""
from __future__ import annotations

import ast
import asyncio
import hashlib
from importlib import import_module
from importlib.metadata import version
import json
from pathlib import Path
import subprocess
import sys
from types import ModuleType, SimpleNamespace
import unittest
from unittest.mock import Mock

from google.auth.credentials import AnonymousCredentials
from google_auth_httplib2 import AuthorizedHttp
from googleapiclient import discovery
from httplib2 import Response

# Import only the pure policy, without starting the application or upstream.
HERE = Path(__file__).resolve().parent
PACKAGE = '_isolated_sheets_add_serialization_policy'
pkg = ModuleType(PACKAGE)
pkg.__path__ = [str(HERE)]
sys.modules[PACKAGE] = pkg
policy = import_module(PACKAGE + '.policy_sheets_add')

UPSTREAM = HERE.parents[3] / 'scratch/google-upstream-runtime/upstream'
PIN = '6df4ad5a9fd1209f1e946c12cdffa64226b5f694'
SOURCE = 'gsheets/sheets_tools.py'
CLIENT_VERSION = '2.201.0'
# Full bundled discovery document (not the reduced policy schema).
DISCOVERY_SHA256 = '8b0f38455eba2a0fb9e731b499dcfd59e0f5fe7fa1ef16423d2e4c049f89e45d'
SCOPE = 'https://www.googleapis.com/auth/spreadsheets'
OPERATION = 'sheets.spreadsheets.batchUpdate'
EMAIL = 'fixture@example.invalid'
ARGS = {'spreadsheet_id': 'grid_123-A', 'sheet_name': '  Q2 – 東京 📊  '}
URL = 'https://sheets.googleapis.com/v4/spreadsheets/grid_123-A:batchUpdate?alt=json'


class RecordingHttp:
    def __init__(self):
        self.calls = []

    def request(self, uri, method='GET', body=None, headers=None, **kwargs):
        self.calls.append((method, uri, body, dict(headers or {})))
        reply = {'replies': [{'addSheet': {'properties': {
            'sheetId': 42, 'title': ARGS['sheet_name'],
        }}}]}
        return Response({'status': '200', 'content-type': 'application/json'}), json.dumps(reply).encode('utf-8')


class SheetsAddDiscoverySerializationTests(unittest.TestCase):
    def _pinned_create_sheet(self):
        self.assertEqual(policy.PIN, PIN)
        path = UPSTREAM / SOURCE
        source = path.read_bytes()
        committed = subprocess.check_output([
            'git', '--no-lazy-fetch', '--no-replace-objects', '-C', str(UPSTREAM),
            'cat-file', 'blob', f'{PIN}:{SOURCE}',
        ])
        self.assertTrue(source == committed, f'{path} differs from the pinned Git blob')
        node = next(n for n in ast.parse(source, filename=str(path)).body
                    if isinstance(n, ast.AsyncFunctionDef) and n.name == 'create_sheet')
        # Compile just the verified function; do not import its module or run decorators.
        node.decorator_list = []
        namespace = {'asyncio': asyncio, 'logger': SimpleNamespace(info=lambda *_: None)}
        exec(compile(ast.Module(body=[node], type_ignores=[]), str(path), 'exec'), namespace)
        return namespace['create_sheet']

    def _invoke(self, arguments, service_for):
        # This is a test seam, not the host. Treat scope inputs as synthetic grants.
        selected = policy.preflight(arguments, (SCOPE,), (SCOPE,))
        self.assertEqual(selected.operations, (OPERATION,))
        create_sheet = self._pinned_create_sheet()
        return asyncio.run(create_sheet(service_for(selected), EMAIL,
                                        **json.loads(selected.arguments_json)))

    def test_add_branch_serializes_exactly_one_post(self):
        self.assertEqual(version('google-api-python-client'), CLIENT_VERSION)
        document = (Path(discovery.__file__).parent / 'discovery_cache/documents/sheets.v4.json').read_bytes()
        self.assertEqual(hashlib.sha256(document).hexdigest(), DISCOVERY_SHA256)
        transport = RecordingHttp()
        expected_body = {'requests': [{'addSheet': {'properties': {'title': ARGS['sheet_name']}}}]}
        expected_kwargs = {'spreadsheetId': ARGS['spreadsheet_id'], 'body': expected_body}

        def service_for(selected):
            self.assertEqual(policy.expected(selected, OPERATION), expected_kwargs)
            # Supplying http skips ADC/mTLS initialization; anonymous auth has no token.
            http = AuthorizedHttp(AnonymousCredentials(), http=transport, max_refresh_attempts=0)
            service = discovery.build_from_document(
                document, http=http, client_options={'universe_domain': 'googleapis.com'},
            )
            real_batch_update = service.spreadsheets().batchUpdate

            def batch_update(**kwargs):
                self.assertEqual(kwargs, expected_kwargs)
                policy.validate_call(selected, OPERATION, kwargs, service='sheets', version='v4')
                # The wire request and JSON encoding come from the real discovery client.
                return real_batch_update(**kwargs)

            return SimpleNamespace(spreadsheets=lambda: SimpleNamespace(batchUpdate=batch_update))

        result = self._invoke(ARGS, service_for)
        self.assertEqual(len(transport.calls), 1)
        method, uri, body, headers = transport.calls[0]
        self.assertEqual((method, uri), ('POST', URL))
        parsed_body = json.loads(body)
        self.assertEqual(parsed_body, expected_body)
        self.assertNotIn('authorization', {name.lower() for name in headers})
        self.assertEqual(result, f"Successfully created sheet '{ARGS['sheet_name']}' (ID: 42) "
                                 f"in spreadsheet {ARGS['spreadsheet_id']} for {EMAIL}.")

    def test_excluded_arguments_never_reach_service(self):
        service_for = Mock(side_effect=AssertionError('excluded input reached service dispatch'))
        extras = {
            'source_sheet_name': ('Existing', None),
            'destination_spreadsheet_id': ('other_grid', ARGS['spreadsheet_id'], None),
            'insert_sheet_index': (0, None),
            'user_google_email': (EMAIL,),
            'body': ({'requests': []},),
        }
        for key, values in extras.items():
            for value in values:
                with self.subTest(key=key, value=value):
                    with self.assertRaises(policy.Rejected):
                        self._invoke({**ARGS, key: value}, service_for)
                    service_for.assert_not_called()


if __name__ == '__main__':
    unittest.main()
