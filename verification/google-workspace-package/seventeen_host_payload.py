"""Pin acceptance: synthetic final HTTPS connection, real installed app and discovery."""
import importlib.abc
import importlib.machinery
import json
from pathlib import Path
import runpy
import sys
from threading import Lock
from urllib.parse import parse_qsl, urlsplit


# Literal protocol oracle independent of the installed policy/operation planner.
DRIVE_PATH = '/drive/v3/files/offline-shortcut'
METADATA = ('name, description, mimeType, parents, starred, trashed, webViewLink, '
            'writersCanShare, copyRequiresWriterPermission, properties')
QUERIES = {
    'GET': 'id, mimeType, parents, shortcutDetails(targetId, targetMimeType), ' + METADATA,
    'PATCH': 'id, ' + METADATA,
}
SCRIPT = ('GET', 'PATCH', 'barrier', 'GET-401', 'barrier', 'GET', 'PATCH-reset', 'barrier')
SHORTCUT = {'id': 'returned-other-id', 'name': 'Old name',
            'mimeType': 'application/vnd.google-apps.shortcut',
            'shortcutDetails': {'targetId': 'target-other-id'}}


def unique_object(pairs):
    obj = dict(pairs)
    assert len(obj) == len(pairs), 'duplicate JSON member'
    return obj


def read_admission():
    from cercano_google_strict.private_admission import current_admission
    return current_admission()


class AttemptOracle:
    def __init__(self):
        self._lock = Lock()
        self._attempts = []

    def request(self, method, host, uri, body, headers):
        with self._lock:
            # Count first, even when target, method, metadata, or admission is wrong.
            index = len(self._attempts)
            self._attempts.append('invalid')
            current = read_admission()
            assert (current.subject, current.email, current.client_id) == (
                'test-subject', 'test@example.test', 'configured-test-client')
            assert headers['authorization'] == 'Bearer old-access'
            target = urlsplit('https://' + host + uri)
            assert target.scheme == 'https' and not target.fragment
            pairs = parse_qsl(target.query, keep_blank_values=True, strict_parsing=True)
            assert len(dict(pairs)) == len(pairs)
            label = SCRIPT[index]
            if label == 'barrier':
                assert (method, target.netloc, target.path) == (
                    'GET', 'tasks.googleapis.com', '/tasks/v1/users/@me/lists')
                assert 'https://www.googleapis.com/auth/tasks.readonly' in current.granted_scopes
                assert dict(pairs) == {'maxResults': '1000', 'alt': 'json'}
                assert body is None
                self._attempts[-1] = label
                return 200, {'items': [{'id': 'synthetic', 'title': 'attempts-' + ','.join(self._attempts)}]}
            assert method == label.split('-')[0]
            assert (target.netloc, target.path) == ('www.googleapis.com', DRIVE_PATH)
            assert 'https://www.googleapis.com/auth/drive.file' in current.granted_scopes
            assert dict(pairs) == {'alt': 'json', 'supportsAllDrives': 'true', 'fields': QUERIES[method]}
            if method == 'GET':
                assert body is None
            else:
                assert json.loads(body, object_pairs_hook=unique_object) == {'name': 'New name', 'description': ''}
            self._attempts[-1] = label
            if label == 'PATCH-reset':
                raise ConnectionResetError('SYNTHETIC_AMBIGUOUS_PATCH')
            if label == 'GET-401':
                return 401, {}
            return 200, SHORTCUT if method == 'GET' else {'id': 'offline-shortcut', 'name': 'New name'}


class Hook(importlib.abc.MetaPathFinder):
    def find_spec(self, fullname, path=None, target=None):
        if fullname != 'httplib2':
            return None
        spec = importlib.machinery.PathFinder.find_spec(fullname, path)
        original = spec.loader

        class Loader(importlib.abc.Loader):
            def create_module(self, spec):
                return original.create_module(spec)

            def exec_module(self, module):
                original.exec_module(module)
                oracle = AttemptOracle()

                class Synthetic(module.HTTPSConnectionWithTimeout):
                    def connect(self):
                        self.sock = object()

                    def close(self):
                        self.sock = None

                    def request(self, method, uri, body=None, headers=None, **kw):
                        self.reply = oracle.request(method, self.host, uri, body, headers)

                    def getresponse(self):
                        import http.client
                        import io
                        code, payload = self.reply
                        content = json.dumps(payload).encode()
                        wire = (f'HTTP/1.1 {code} Synthetic\r\nContent-Type: application/json\r\n'
                                f'Content-Length: {len(content)}\r\n\r\n').encode() + content

                        class Wire:
                            def makefile(self, *a, **k):
                                return io.BytesIO(wire)

                        response = http.client.HTTPResponse(Wire())
                        response.begin()
                        return response

                module.SCHEME_TO_CONNECTION['https'] = Synthetic

        spec.loader = Loader()
        return spec


if __name__ == '__main__':
    assert not sys.flags.optimize
    sys.meta_path.insert(0, Hook())
    sys.argv = [str(Path(sys.argv[1]) / 'entry.py')]
    runpy.run_path(sys.argv[0], run_name='__main__')
