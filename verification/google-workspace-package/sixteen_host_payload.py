"""Trusted external NEW16 fixture; only final HTTPS connection is synthetic.
No policy selection, runtime patch, descriptor oracle, or additional write grant.
"""
import importlib.abc
import importlib.machinery
import json
from pathlib import Path
import runpy
import sys
from threading import Lock
from urllib.parse import urlsplit, parse_qsl
from email import policy
from email.parser import BytesParser
import base64
import re

CASES = json.loads(Path(__file__).with_name('sixteen_cases.json').read_text())


def unique_object(pairs):
    obj = dict(pairs)
    assert len(obj) == len(pairs), 'duplicate JSON member'
    return obj


PAYLOAD = {'id':'offline-id', 'title':'Offline', 'summary':'Offline list',
           'documentId':'offline-id', 'spreadsheetId':'offline-id', 'presentationId':'offline-id',
           'name':'Offline', 'properties':{'title':'Offline'}, 'body':{'content':[]},
           'sheets':[], 'slides':[], 'files':[], 'messages':[], 'items':[],
           'replies':[{'replaceAllText':{'occurrencesChanged':2}}],
           'spreadsheetUrl':'https://sheets.google.com/offline-id'}

def verify_gmail_mime(envelope, expected):
    """Literal oracle for this one compose case, without importing Gmail code."""
    assert type(envelope) is dict and set(envelope) == {'raw'}, 'Gmail raw-only envelope'
    encoded = envelope['raw']
    assert type(encoded) is str and re.fullmatch(r'[A-Za-z0-9_-]+={0,2}', encoded), 'Gmail base64url alphabet'
    wire = base64.b64decode(encoded, altchars=b'-_', validate=True)
    assert base64.urlsafe_b64encode(wire).decode('ascii') == encoded, 'Gmail canonical base64url'
    msg = BytesParser(policy=policy.default).parsebytes(wire)
    boundary = msg.get_boundary()
    assert boundary is not None and re.fullmatch(r'0{12}[0-9a-f]{16}', boundary), 'Gmail boundary shape'
    parts = list(msg.iter_parts())
    assert not msg.defects and len(parts) == 2 and all(not p.defects for p in parts), 'Gmail MIME structure'
    # Only the random boundary is variable. Exact CRLF, headers, identities,
    # part order, charset, encoding, and both bodies are fixture literals.
    literal = '\r\n'.join(line.replace('{boundary}', boundary) for line in expected)
    assert wire == literal.encode('ascii'), 'Gmail exact MIME bytes'


class AttemptOracle:
    def __init__(self):
        self._lock = Lock()
        self._attempts = []
        self._mutations = 0

    def request(self, read_admission, method, host, uri, body, headers):
        with self._lock:
            # Journal first: rejected sends and replays must remain visible at
            # the next read barrier, even if production catches the exception.
            self._attempts.append('invalid')
            current = read_admission()
            assert (current.subject, current.email, current.client_id) == (
                'test-subject', 'test@example.test', 'configured-test-client')
            assert headers['authorization'] == 'Bearer old-access'
            target = urlsplit('https://' + host + uri)
            matches = [(i, c) for i, c in enumerate(CASES) if (c['method'], c['origin'], c['path']) ==
                       (method, target.scheme+'://'+target.netloc, target.path)]
            assert len(matches) == 1
            index, case = matches[0]
            assert current.granted_scopes.issuperset(case['scopes'])
            pairs = parse_qsl(target.query, keep_blank_values=True, strict_parsing=True)
            assert len(pairs) == len(case['query']) and dict(pairs) == case['query']
            assert not target.fragment
            decoded = json.loads(body, object_pairs_hook=unique_object) if body is not None else None
            if case['tool'] == 'gmail.gmail_tools.send_gmail_message':
                verify_gmail_mime(decoded, case['mime_crlf_lines'])
            else:
                assert decoded == case['body']
            self._attempts[-1] = str(index)
            failure = 0
            if case['tool'] == 'gdocs.docs_tools.find_and_replace_doc':
                self._mutations += 1
                failure = self._mutations
            return 'attempts-' + ','.join(self._attempts), failure


def read_admission():
    from cercano_google_strict import private_admission
    return private_admission.current_admission()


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
                        self.marker, self.failure = oracle.request(
                            read_admission, method, self.host, uri, body, headers)
                        if self.failure == 3:
                            raise ConnectionResetError('SYNTHETIC_AMBIGUOUS_MUTATION')
                    def getresponse(self):
                        import http.client, io
                        code = 401 if self.failure == 2 else 200
                        payload = dict(PAYLOAD)
                        payload['items'] = [{'id':'synthetic', 'title':self.marker}]
                        content = json.dumps(payload).encode()
                        wire = b'HTTP/1.1 '+str(code).encode()+b' Synthetic\r\nContent-Type: application/json\r\nContent-Length: '+str(len(content)).encode()+b'\r\n\r\n'+content
                        class Wire:
                            def makefile(self, *a, **k): return io.BytesIO(wire)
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
