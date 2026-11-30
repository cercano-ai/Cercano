"""Opted-in actual pinned manage_task_list -> discovery -> single-attempt HTTP."""
import asyncio
from contextlib import contextmanager
import http.client
import json

import httplib2
import pytest
from upstream_test_strict import admitted, sentinels, trap
from cercano_google_strict import upstream_strict as s
from cercano_google_strict import private_admission as a

SCOPE = 'https://www.googleapis.com/auth/tasks'


@contextmanager
def creating(grants=frozenset({SCOPE}), policy=True):
    with admitted(scopes=grants) as request:
        token = s._policy.set(s.TasksCreatePolicy() if policy else None)
        try:
            yield request
        finally:
            s._policy.reset(token)


def run(**kwargs):
    from gtasks.tasks_tools import manage_task_list
    return asyncio.run(manage_task_list(**dict(action='create', title='Offline list', **kwargs)))


@pytest.fixture
def wire(monkeypatch):
    calls = []
    hosts = []
    outcome = [200]
    class Response(http.client.HTTPResponse):
        def __init__(self):
            self.fp = None
            self.version = 11
        status = 200
        reason = 'synthetic'
        def getheaders(self):
            return [('content-type', 'application/json')]
        def read(self):
            return b'{"id":"offline-id","title":"Offline list"}'
    class Connection:
        def __init__(self, *args, **kwargs):
            self.sock = None
            hosts.append(args[0])
        def set_debuglevel(self, level):
            pass
        def connect(self):
            self.sock = object()
        def request(self, method, uri, body, headers):
            calls.append((method, 'https://' + hosts[-1] + uri, body, dict(headers)))
        def getresponse(self):
            if isinstance(outcome[0], Exception):
                raise outcome[0]
            response = Response()
            response.status = outcome[0]
            return response
        def close(self):
            self.sock = None
    monkeypatch.setitem(httplib2.SCHEME_TO_CONNECTION, 'https', Connection)
    return calls, outcome


def test_actual_discovery_create(wire):
    calls, _ = wire
    with creating():
        assert 'Task List Created for test@example.invalid' in run()
    assert len(calls) == 1
    method, uri, body, headers = calls[0]
    assert method == 'POST'
    # Observed serialized discovery target (not assembled by a fake service).
    assert uri == 'https://tasks.googleapis.com/tasks/v1/users/@me/lists?alt=json'
    assert body == '{"title": "Offline list"}'
    assert json.loads(body) == {'title': 'Offline list'}
    assert headers['authorization'] == 'Bearer synthetic-test-token'


@pytest.mark.parametrize('grants,policy', [(frozenset(), True),
    (frozenset({'https://www.googleapis.com/auth/tasks.readonly'}), True),
    (frozenset({SCOPE}), False)])
def test_preflight_before_service(monkeypatch, grants, policy):
    import auth.google_auth as ga
    monkeypatch.setattr(ga, 'build_google_service', trap)
    with creating(grants, policy), pytest.raises(a.AdmissionDenied):
        run()


@pytest.mark.parametrize('arguments', [
    {'action': 'update'}, {'action': 'delete'}, {'action': 'clear_completed'},
    {'action': 'CREATE'}, {'title': ''}, {'title': 'x' * 1025},
    {'title': 'bad\x00'}, {'task_list_id': 'injected'},
    {'service': object()}, {'user_google_email': 'forged@example.invalid'},
    {'http': object()}, {'num_retries': 5}, {'source_operation': 'tasks.tasklists.insert'},
])
def test_arguments_before_construction(monkeypatch, arguments):
    import auth.google_auth as ga
    from gtasks.tasks_tools import manage_task_list
    monkeypatch.setattr(ga, 'build_google_service', trap)
    params = {'action': 'create', 'title': 'Offline list'}
    params.update(arguments)
    with creating(), pytest.raises((a.AdmissionDenied, TypeError)):
        asyncio.run(manage_task_list(**params))


@pytest.mark.parametrize('outcome', [401, 403, http.client.BadStatusLine('drop'),
    http.client.ResponseNotReady(), OSError('ambiguous send')])
def test_no_replay(wire, outcome):
    calls, result = wire
    result[0] = outcome
    with creating(), pytest.raises(Exception):
        run()
    assert len(calls) == 1


def test_stale_before_construction(monkeypatch):
    import auth.google_auth as ga
    monkeypatch.setattr(ga, 'build_google_service', trap)
    with creating() as request:
        request.owner.now = lambda: request.admission.token_expires_at
        with pytest.raises(a.AdmissionDenied):
            run()


def test_saved_credentials_and_request_no_longer_usable(monkeypatch, wire):
    import auth.google_auth as ga
    build = ga.build_google_service
    saved = []
    def capture(*args):
        saved.append(args[2])
        return build(*args)
    monkeypatch.setattr(ga, 'build_google_service', capture)
    with creating():
        run()
        with pytest.raises(a.AdmissionDenied):
            saved[0].apply({})
    with creating(), pytest.raises(a.AdmissionDenied):
        saved[0].apply({})


def test_exact_operation_and_transport_checks(monkeypatch, wire):
    import auth.google_auth as ga
    build = ga.build_google_service
    def capture(*args):
        service = build(*args)
        frame = s._invocation.get()
        facade = s._CreateService(service, frame)
        for kwargs in ({'body': {'title': 'wrong'}},
                       {'body': {'title': 'Offline list'}, 'fields': 'id'},
                       {'body': {'title': 'Offline list'}, 'uploadType': 'media'}):
            with pytest.raises(a.AdmissionDenied):
                facade.insert(**kwargs)
        for name in ('tasks', 'new_batch_http_request'):
            assert not hasattr(facade, name)
        http = service._http
        for method, url, body in [
            ('GET', s.SAMPLE_URL + '?alt=json', {'title': 'Offline list'}),
            ('POST', s.SAMPLE_URL + '?alt=json&key=escape', {'title': 'Offline list'}),
            ('POST', s.SAMPLE_URL + '/wrong?alt=json', {'title': 'Offline list'}),
            ('POST', s.SAMPLE_URL + '?alt=json', {'title': 'changed'}),
            ('POST', 'https://excluded.invalid/?alt=json', {'title': 'Offline list'}),
        ]:
            with pytest.raises(a.AdmissionDenied):
                http.request(url, method, json.dumps(body))
        return service
    monkeypatch.setattr(ga, 'build_google_service', capture)
    with creating():
        run()
    assert len(wire[0]) == 1


def test_expiry_after_service_before_send(monkeypatch, wire):
    import auth.google_auth as ga
    build = ga.build_google_service
    with creating() as request:
        def expire(*args):
            service = build(*args)
            request.owner.now = lambda: request.admission.token_expires_at
            return service
        monkeypatch.setattr(ga, 'build_google_service', expire)
        with pytest.raises(Exception):
            run()
    assert wire[0] == []


@pytest.mark.parametrize('change', ['expire', 'inactive'])
def test_connect_lifecycle_change_prevents_dispatch(monkeypatch, wire, change):
    connection = httplib2.SCHEME_TO_CONNECTION['https']
    connect = connection.connect
    frames = []
    with creating() as request:
        def changed_connect(conn):
            connect(conn)
            frames.append(s._invocation.get())
            if change == 'expire':
                request.owner.now = lambda: request.admission.token_expires_at
            else:
                request.active = False
        monkeypatch.setattr(connection, 'connect', changed_connect)
        with pytest.raises(Exception):
            run()
    assert wire[0] == []
    assert len(frames) == 1  # No reconnect/retry after the consumed wire attempt.
    assert frames[0].sent and frames[0].wire_sent


@pytest.mark.parametrize('body', [
    '{"title":"UNAPPROVED","title":"Offline list"}',
    '{"title":"UNAPPROVED","ti\\u0074le":"Offline list"}',
    b'{"title":"UNAPPROVED","title":"Offline list"}',
    *['{"title":"Offline list"}'.encode(encoding) for encoding in
      ('utf-16', 'utf-16-le', 'utf-16-be', 'utf-32', 'utf-32-le', 'utf-32-be')],
    b'\xef\xbb\xbf{"title":"Offline list"}',
    '\ufeff{"title":"Offline list"}',
    b'{"title":"Offline list"}\xff',
    b'{"title":"Caf\xe9"}',
    '{"title":"Offline list"}' + ' ' * 16384,
    b'{"title":"Offline list"}' + b' ' * 16384,
], ids=['duplicate-str', 'escaped-duplicate', 'duplicate-bytes',
        'utf16-bom', 'utf16-le', 'utf16-be', 'utf32-bom', 'utf32-le', 'utf32-be',
        'utf8-bom-bytes', 'bom-str', 'invalid-utf8', 'latin1',
        'oversize-str', 'oversize-bytes'])
def test_raw_discovery_body_rejected_before_wire(monkeypatch, wire, body):
    from googleapiclient.http import HttpRequest
    execute = HttpRequest.execute
    def altered(request, *args, **kwargs):
        request.body = body
        return execute(request, *args, **kwargs)
    monkeypatch.setattr(HttpRequest, 'execute', altered)
    with creating(), pytest.raises(Exception):
        run()
    assert wire[0] == []


@pytest.mark.parametrize('title', ['Offline list', '\U0001f600' * 1024],
                         ids=['ascii', 'max-nonbmp'])
def test_canonical_discovery_utf8_bytes_remain_compatible(monkeypatch, wire, title):
    from googleapiclient.http import HttpRequest
    execute = HttpRequest.execute
    def encoded(request, *args, **kwargs):
        request.body = request.body.encode('utf-8')
        return execute(request, *args, **kwargs)
    monkeypatch.setattr(HttpRequest, 'execute', encoded)
    from gtasks.tasks_tools import manage_task_list
    with creating():
        asyncio.run(manage_task_list(action='create', title=title))
    assert len(wire[0]) == 1
    assert json.loads(wire[0][0][2]) == {'title': title}


def test_request_overrides_and_second_send_rejected(monkeypatch, wire):
    import auth.google_auth as ga
    build = ga.build_google_service
    with creating():
        def exercise(*args):
            service = build(*args)
            facade = s._CreateService(service, s._invocation.get())
            req = facade.insert(body={'title': 'Offline list'})
            for overrides in ({'num_retries': 1}, {'http': object()}):
                with pytest.raises(a.AdmissionDenied):
                    req.execute(**overrides)
            req.execute()
            with pytest.raises(a.AdmissionDenied):
                req.execute()
            with pytest.raises(a.AdmissionDenied):
                facade.insert(body={'title': 'Offline list'})
            return service
        monkeypatch.setattr(ga, 'build_google_service', exercise)
        with pytest.raises(Exception):
            run()  # Actual upstream insert cannot acquire another operation budget.
    assert len(wire[0]) == 1
