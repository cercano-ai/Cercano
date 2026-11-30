"""Deterministic final-seam probe; no runtime imports, credentials, or network.

Compile the fixture's actual seam definitions, replacing only admission/policy
context. This tests the journal oracle, not production replay prevention.
"""
import ast
import http.client
import json
import os
from pathlib import Path
import sys
import tempfile
from types import SimpleNamespace
from urllib.parse import parse_qsl, urlsplit

source = Path(__file__).with_name('seven_app_acceptance_fixture.py')
tree = ast.parse(source.read_text())
names = {'network', 'SyntheticConnection', 'append_event'}
seam = ast.Module(body=[n for n in tree.body if isinstance(n, (ast.FunctionDef, ast.ClassDef)) and n.name in names], type_ignores=[])
case = {
    'tool': 'gdocs.docs_tools.find_and_replace_doc', 'method': 'POST',
    'origin': 'https://docs.googleapis.com', 'path': '/v1/documents/offline-id:batchUpdate',
    'query': {'alt': 'json'},
    'body': {'requests': [{'replaceAllText': {'containsText': {'text': '{{OFFLINE}}', 'matchCase': True}, 'replaceText': 'Synthetic replacement'}}]},
}
with tempfile.TemporaryDirectory() as root:
    events, attempts = (str(Path(root) / name) for name in ('events', 'attempts'))
    for path in (events, attempts):
        Path(path).touch(mode=0o600)
    scope = frozenset({'https://www.googleapis.com/auth/documents'})
    context = SimpleNamespace(email='fake@example.test', subject='subject', granted_scopes=scope | {'openid', 'email'})
    ns = dict(os=os, json=json, http=http, sys=SimpleNamespace(argv=['--ambiguous']),
              urlsplit=urlsplit, parse_qsl=parse_qsl, CASES=[case], SCOPES=scope,
              EVENTS=events, ATTEMPTS=attempts, calls=set(),
              a=SimpleNamespace(current_admission=lambda: context),
              s=SimpleNamespace(check_destination=lambda *args: None))
    exec(compile(seam, str(source), 'exec'), ns)
    conn = ns['SyntheticConnection']('docs.googleapis.com')
    def send(body=case['body']):
        conn.request('POST', case['path'] + '?alt=json', json.dumps(body), {'authorization': 'Bearer ACCESS_SENTINEL'})
    send()
    try:
        conn.getresponse()
    except http.client.BadStatusLine:
        pass
    else:
        raise AssertionError('expected ambiguous response loss')
    try:
        send()
    except AssertionError as exc:
        assert str(exc) == 'resource action replayed'
    else:
        raise AssertionError('duplicate accepted')
    records = [json.loads(line) for line in Path(events).read_text().splitlines()]
    observed = [json.loads(line) for line in Path(attempts).read_text().splitlines()]
    assert records == [case], records
    if '--expect-gap' in sys.argv:
        assert observed == [], observed
        print('PRE: two synthetic request attempts, duplicate rejected, resource journal=1, attempt journal=0 (oracle gap reproduced)')
    else:
        assert observed == [{'event': 'resource_attempt'}] * 2, observed
        # Invalid bodies remain rejected and cannot become validated actions.
        try:
            send({'requests': [], 'extra': True})
        except AssertionError:
            pass
        else:
            raise AssertionError('inexact body accepted')
        assert len(Path(events).read_text().splitlines()) == 1
        assert len(Path(attempts).read_text().splitlines()) == 3
        assert 'SENTINEL' not in Path(attempts).read_text()
        print('POST: duplicate visible: attempts=2, validated actions=1; invalid body rejected (attempts=3, actions=1)')
