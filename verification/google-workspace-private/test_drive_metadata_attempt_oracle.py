"""Exercise the actual synthetic HTTPS seam, with no prepared runtime imports.

These are journal-oracle tests, not evidence of host permission or replay behavior.
"""
import ast
import http.client
import json
import os
from pathlib import Path
import tempfile
from types import SimpleNamespace
import unittest
from urllib.parse import parse_qsl, urlencode


SOURCE = Path(__file__).with_name('seven_app_acceptance_fixture.py')
DEFINITIONS = {'append_event', 'SyntheticResponse', 'SyntheticConnection',
               'DriveResponse', 'DriveConnection'}
CONSTANTS = {'DRIVE_TOOL', 'DRIVE_SCOPE', 'DRIVE_PATH', 'DRIVE_FIELDS', 'DRIVE_PATCH'}
PATH = '/drive/v3/files/offline-shortcut'
TOOL = 'gdrive.drive_tools.update_drive_file'
SCOPE = 'https://www.googleapis.com/auth/drive.file'
FIELDS = ('name, description, mimeType, parents, starred, trashed, webViewLink, '
          'writersCanShare, copyRequiresWriterPermission, properties')
PATCH = {'name': 'Renamed shortcut', 'description': 'Synthetic shortcut description'}


def compile_seam():
    nodes = []
    for node in ast.parse(SOURCE.read_text()).body:
        if isinstance(node, (ast.FunctionDef, ast.ClassDef)) and node.name in DEFINITIONS:
            nodes.append(node)
        elif isinstance(node, ast.Assign) and any(isinstance(t, ast.Name) and t.id in CONSTANTS
                                                  for t in node.targets):
            nodes.append(node)
    return compile(ast.Module(body=nodes, type_ignores=[]), str(SOURCE), 'exec')


class DriveMetadataOracleTest(unittest.TestCase):
    def connection(self, mode):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        root = Path(temp.name)
        self.events, self.attempts = root / 'events', root / 'attempts'
        for path in (self.events, self.attempts):
            path.touch(mode=0o600)
        current = SimpleNamespace(email='fake@example.test', subject='subject',
                                  granted_scopes={SCOPE, 'openid', 'email'})
        ns = dict(os=os, json=json, http=http, parse_qsl=parse_qsl, calls=set(),
                  EVENTS=self.events, ATTEMPTS=self.attempts, DRIVE_MODE=mode,
                  a=SimpleNamespace(current_admission=lambda: current),
                  s=SimpleNamespace(check_destination=lambda *args: None))
        exec(compile_seam(), ns)
        return ns['DriveConnection']('www.googleapis.com')

    @staticmethod
    def query(method):
        prefix = ('id, mimeType, parents, shortcutDetails(targetId, targetMimeType), '
                  if method == 'GET' else 'id, ')
        return {'supportsAllDrives': 'true', 'alt': 'json', 'fields': prefix + FIELDS}

    def send(self, conn, method, path=PATH, patch=PATCH):
        conn.request(method, path + '?' + urlencode(self.query(method)),
                     None if method == 'GET' else json.dumps(patch),
                     {'authorization': 'Bearer ACCESS_SENTINEL'})

    def assert_journals(self, attempts, actions):
        self.assertEqual([json.loads(line) for line in self.attempts.read_text().splitlines()],
                         [{'event': 'resource_attempt', 'method': method} for method in attempts])
        self.assertEqual([json.loads(line) for line in self.events.read_text().splitlines()],
                         [{'tool': TOOL, 'method': method, 'origin': 'https://www.googleapis.com',
                           'path': PATH, 'query': self.query(method),
                           'body': PATCH if method == 'PATCH' else None} for method in actions])

    def test_shortcut_local_success_and_rejected_target_or_body(self):
        conn = self.connection('drive-success')
        self.assert_journals([], [])
        self.send(conn, 'GET')
        response = conn.getresponse()
        self.assertEqual(response.status, 200)
        shortcut = json.loads(response.read())
        self.assertEqual(shortcut['id'], 'offline-shortcut')
        self.assertEqual(shortcut['mimeType'], 'application/vnd.google-apps.shortcut')
        self.assertEqual(shortcut['shortcutDetails']['targetId'], 'offline-other-target')
        with self.assertRaises(AssertionError):
            self.send(conn, 'PATCH', path='/drive/v3/files/offline-other-target')
        with self.assertRaises(AssertionError):
            self.send(conn, 'PATCH', patch={**PATCH, 'trashed': True})
        self.assert_journals(['GET', 'PATCH', 'PATCH'], ['GET'])
        self.send(conn, 'PATCH')
        response = conn.getresponse()
        self.assertEqual(response.status, 200)
        self.assertEqual(json.loads(response.read()), {'id': 'offline-shortcut', **PATCH})
        self.assert_journals(['GET', 'PATCH', 'PATCH', 'PATCH'], ['GET', 'PATCH'])

    def test_unexpected_method_is_counted_without_leaking_request_data(self):
        conn = self.connection('drive-success')
        with self.assertRaises(AssertionError):
            conn.request('METHOD_SENTINEL', PATH + '?URI_SENTINEL', 'BODY_SENTINEL',
                         {'authorization': 'Bearer ACCESS_SENTINEL'})
        self.assert_journals(['OTHER'], [])

    def test_get_failure_rejects_patch_but_records_attempt(self):
        conn = self.connection('drive-get-failure')
        self.send(conn, 'GET')
        self.assertEqual(conn.getresponse().status, 403)
        self.assert_journals(['GET'], ['GET'])
        with self.assertRaises(AssertionError):
            self.send(conn, 'PATCH')
        self.assert_journals(['GET', 'PATCH'], ['GET'])

    def test_ambiguous_patch_records_duplicate_attempt_separately(self):
        conn = self.connection('drive-ambiguous-patch')
        self.send(conn, 'GET')
        self.assertEqual(conn.getresponse().status, 200)
        self.send(conn, 'PATCH')
        with self.assertRaises(http.client.BadStatusLine):
            conn.getresponse()
        self.assert_journals(['GET', 'PATCH'], ['GET', 'PATCH'])
        with self.assertRaises(AssertionError):
            self.send(conn, 'PATCH')
        self.assert_journals(['GET', 'PATCH', 'PATCH'], ['GET', 'PATCH'])


if __name__ == '__main__':
    unittest.main()
