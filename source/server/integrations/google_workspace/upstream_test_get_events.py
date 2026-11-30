"""Pinned decorated Calendar tool through static discovery and synthetic HTTPS."""
import asyncio
from contextlib import contextmanager
import http.client
import json
import threading
from types import SimpleNamespace
from urllib.parse import parse_qsl, urlsplit

import httplib2
from jsonschema import Draft202012Validator
import pytest

from cercano_google_strict import policy_calendar_events as events
from cercano_google_strict import policy_tasks_calendar as catalog
from cercano_google_strict import private_admission as admission
from cercano_google_strict import upstream_strict as strict
from upstream_test_strict import admitted, fixture_policy
from upstream_test_tasks_create_mcp import rejected, session

READONLY = 'https://www.googleapis.com/auth/calendar.readonly'
WRITE = 'https://www.googleapis.com/auth/calendar'
POLICY = strict.ToolSetPolicy((events.TOOL,))
ARGS = dict(calendar_id='offline@example.invalid', time_min='2026-01-01T00:00:00Z',
            time_max='2026-02-01T00:00:00Z', max_results=2)
LINK = 'https://never-follow.invalid/calendar'
DATA = {'items': [{'id': 'offline-event', 'summary': 'Offline event',
                   'start': {'dateTime': ARGS['time_min']}, 'end': {'dateTime': ARGS['time_max']},
                   'htmlLink': LINK, 'hangoutLink': LINK + '/meeting', 'description': 'not-basic',
                   'attachments': [{'fileUrl': LINK + '/attachment'}]}]}


@contextmanager
def approval(grants=frozenset({READONLY}), policy=POLICY):
    with admitted(scopes=grants, approve=False):
        token = strict._policy.set(policy)
        try:
            yield
        finally:
            strict._policy.reset(token)


def run(args=ARGS):
    from gcalendar.calendar_tools import get_events
    return asyncio.run(get_events(**args))


@pytest.fixture
def wire(monkeypatch):
    state = SimpleNamespace(calls=[], connects=[], reads=[], closes=[], status=200,
                            payload=json.dumps(DATA).encode(), headers=[], error=None,
                            on_connect=lambda: None, on_response=lambda: None)

    class Response(http.client.HTTPResponse):
        reason = 'synthetic'
        version = 11

        def __init__(self):
            self.fp = None
            self.status = state.status

        def getheaders(self):
            return [('content-type', 'application/json'), *state.headers]

        def read(self, amount=None):
            state.reads.append(amount)
            return state.payload[:amount]

    class Connection:
        def __init__(self, host, **kwargs):
            self.host, self.sock = host, None

        def set_debuglevel(self, level):
            pass

        def connect(self):
            state.connects.append(self.host)
            state.on_connect()
            self.sock = object()

        def request(self, method, uri, body, headers):
            state.calls.append((method, uri, body, dict(headers)))

        def getresponse(self):
            state.on_response()
            if state.error:
                raise state.error
            return Response()

        def close(self):
            state.closes.append(threading.get_ident())
            self.sock = None

    monkeypatch.setitem(httplib2.SCHEME_TO_CONNECTION, 'https', Connection)
    return state


def one_get(wire, token=None):
    assert wire.connects == ['www.googleapis.com']
    (method, uri, body, headers), = wire.calls
    path = urlsplit(uri)
    assert (method, path.path, path.fragment, body) == (
        'GET', '/calendar/v3/calendars/offline%40example.invalid/events', '', None)
    query = [('timeMin', ARGS['time_min']), ('timeMax', ARGS['time_max']), ('maxResults', '2'),
             ('singleEvents', 'true'), ('orderBy', 'startTime'), ('alt', 'json')]
    if token:
        query.append(('pageToken', token))
    assert sorted(parse_qsl(path.query, strict_parsing=True)) == sorted(query)
    assert headers['authorization'] == 'Bearer synthetic-test-token'
    assert headers['accept-encoding'] == 'identity'


def test_ordinary_exact_discovery_no_retries(wire, monkeypatch):
    from googleapiclient.http import HttpRequest
    original = HttpRequest.execute
    executions = []

    def execute(req, *args, **kwargs):
        executions.append((args, kwargs))
        return original(req, *args, **kwargs)

    monkeypatch.setattr(HttpRequest, 'execute', execute)
    with approval():
        result = run()
    assert 'Offline event' in result and 'offline-event' in result and LINK + '/meeting' in result
    assert 'not-basic' not in result and '/attachment' not in result
    one_get(wire)
    assert executions == [((), {'num_retries': 0})]
    assert wire.reads == [events.RAW_LIMIT + 1]
    assert len(wire.closes) == 1


@pytest.mark.parametrize('incoming,outgoing', [(None, None), (None, 'next_1='), ('next_1=', None),
                                               ('next_1=', 'next_2')])
def test_empty_and_continuation(incoming, outgoing, wire):
    wire.payload = json.dumps({'nextPageToken': outgoing} if outgoing else {'items': []}).encode()
    with approval():
        result = run({**ARGS, **({'page_token': incoming} if incoming else {})})
    one_get(wire, incoming)
    if outgoing:
        assert 'No events on this page' in result and f'Next page token: {outgoing}' in result
        assert f"Pagination time_min: {ARGS['time_min']}" in result
    else:
        assert 'No events found' in result and 'Next page token:' not in result


SCHEMA_BAD = [
    *[{k: v for k, v in ARGS.items() if k != key} for key in ARGS],
    *[{**ARGS, key: None} for key in (*ARGS, 'page_token')],
    *[{**ARGS, key: value} for key, value in (
        ('event_id', ''), ('detailed', False), ('include_attachments', False), ('single_events', True),
        ('query', ''), ('service', 'x'), ('user_google_email', 'x'), ('fields', 'x'),
        ('alt', 'json'), ('time_min', 'null'), ('time_max', '2026-02-01'),
        ('time_min', '2026-01-01T00:00:00+00:00'), ('max_results', True), ('max_results', '2'),
        ('max_results', 0), ('max_results', 51), ('calendar_id', '../x'), ('calendar_id', 'x' * 255),
        ('calendar_id', 'x\n'), ('page_token', 'x&alt=media'), ('page_token', 'x' * 513),
    )],
]
SEMANTIC_BAD = [{**ARGS, 'max_results': 2.0}, *[
    {**ARGS, 'time_max': value} for value in ('2026-02-30T00:00:00Z', ARGS['time_min'],
                                           '2025-12-31T00:00:00Z', '2026-02-01T00:00:01Z')]]


def test_mcp_scope_schema_and_denial_before_service(wire, monkeypatch):
    import auth.google_auth as auth
    builds = []
    build = auth.build_google_service

    def record(*args):
        builds.append(args[:2])
        return build(*args)

    monkeypatch.setattr(auth, 'build_google_service', record)
    assert POLICY.scopes == frozenset({READONLY})

    async def exercise():
        async with session(POLICY) as (rpc, _, _):
            tool, = (await rpc('tools/list'))['result']['tools']
            assert tool['name'] == 'get_events'
            assert 'valid UTC dates and times' in tool['description']
            assert 'strictly later than time_min, by at most 31 days' in tool['description']
            assert 'not a float, boolean or string' in tool['description']
            properties = tool['inputSchema']['properties']
            assert 'Must precede time_max' in properties['time_min']['description']
            assert 'by at most 31 days' in properties['time_max']['description']
            assert 'floats, booleans and strings are rejected' in properties['max_results']['description']
            validator = Draft202012Validator(tool['inputSchema'])
            assert validator.is_valid(ARGS)
            assert validator.is_valid({**ARGS, 'page_token': 'next_1='})

            async def call(args, **options):
                return await rpc('tools/call', {'name': 'get_events', 'arguments': args}, **options)

            for args in SCHEMA_BAD:
                assert not validator.is_valid(args), args
                rejected(await call(args))
            for args in SEMANTIC_BAD:
                rejected(await call(args))
            await call(ARGS, grants=[WRITE], expected_status=403)
            await call(ARGS, grants=[READONLY + '.other'], expected_status=403)
            assert builds == wire.calls == wire.connects == []
            assert 'Offline event' in str(await call(ARGS))

    asyncio.run(exercise())
    assert builds == [('calendar', 'v3')]
    one_get(wire)


@pytest.mark.parametrize('grants,policy', [(frozenset(), POLICY), (frozenset({WRITE}), POLICY),
                                         (frozenset({READONLY}), None),
                                         (frozenset({READONLY}), strict.ToolSetPolicy((
                                             'gcalendar.calendar_tools.list_calendars',)))])
def test_decorated_denies_before_build(grants, policy, wire, monkeypatch):
    import auth.google_auth as auth
    builds = []
    monkeypatch.setattr(auth, 'build_google_service', lambda *args: builds.append(args))
    with approval(grants, policy), pytest.raises(admission.AdmissionDenied):
        run()
    assert builds == wire.connects == wire.calls == []


@pytest.mark.parametrize('mutation', [
    {'method': 'POST'}, {'body': ''}, {'headers': {'range': 'bytes=0-3'}},
    {'uri': 'http'}, {'uri': 'host'}, {'uri': 'get'}, {'uri': 'extra'},
    {'uri': 'duplicate'}, {'uri': 'window'}, {'uri': 'fragment'},
])
def test_wire_mutation_denied(wire, monkeypatch, mutation):
    from googleapiclient.http import HttpRequest
    execute = HttpRequest.execute
    urls = {'http': lambda u: u.replace('https:', 'http:'),
            'host': lambda u: u.replace('www.googleapis.com', 'never-follow.invalid'),
            'get': lambda u: u.replace('/events?', '/events/id?'),
            'extra': lambda u: u + '&fields=items', 'duplicate': lambda u: u + '&alt=json',
            'window': lambda u: u.replace('2026-02-01', '2026-03-01'),
            'fragment': lambda u: u + '#fragment'}

    def mutate(req, *args, **kwargs):
        for key, value in mutation.items():
            setattr(req, key, urls[value](req.uri) if key == 'uri' else value)
        return execute(req, *args, **kwargs)

    monkeypatch.setattr(HttpRequest, 'execute', mutate)
    with approval(), pytest.raises(admission.AdmissionDenied):
        run()
    assert wire.calls == wire.connects == []


@pytest.mark.parametrize('status', [206, 302, 401, 403, 429, 500, 503])
def test_status_never_follows_refreshes_or_retries(wire, status):
    wire.status = status
    wire.headers = [('location', LINK)]
    with approval(), pytest.raises(admission.AdmissionDenied):
        run()
    one_get(wire)
    assert wire.reads == []


@pytest.mark.parametrize('override', [
    {'error': ConnectionResetError('synthetic')},
    {'headers': [('content-encoding', 'gzip')]},
    {'headers': [('content-range', 'bytes 0-20/50')]},
    {'headers': [('content-length', '12345')]},
    {'payload': b' ' * (events.RAW_LIMIT + 1)}, {'payload': b'{'},
    {'payload': b'{"items":[{},{},{}]}'}, {'payload': b'{"items":[0]}'},
    {'payload': b'{"nextPageToken":"a\\nb"}'},
    *[{'payload': json.dumps({'items': [{'summary': text}]}).encode()} for text in (
        'x' * events.RENDERED_LIMIT, '☃' * (events.RENDERED_LIMIT // 2))],
])
def test_fail_closed_once_for_bad_response(wire, override):
    vars(wire).update(override)
    with approval(), pytest.raises(admission.AdmissionDenied):
        run()
    one_get(wire)
    assert wire.reads in ([], [events.RAW_LIMIT + 1])


@pytest.mark.parametrize('phase', ['connect', 'response'])
def test_cancellation_revokes_worker_and_closes_once(wire, phase):
    from gcalendar.calendar_tools import get_events
    parked, release = threading.Event(), threading.Event()
    workers = []

    def park():
        workers.append(threading.get_ident())
        parked.set()
        assert release.wait(5)

    setattr(wire, 'on_' + phase, park)

    async def cancel():
        task = asyncio.create_task(get_events(**ARGS))
        try:
            assert await asyncio.to_thread(parked.wait, 5)
            task.cancel()
            with pytest.raises(asyncio.CancelledError):
                await task
            assert not wire.closes
        finally:
            release.set()

    with approval():
        asyncio.run(cancel())
    assert wire.closes == workers and len(workers) == 1
    if phase == 'connect':
        assert wire.calls == []
    else:
        one_get(wire)
    assert wire.reads == []


def test_old_catalog_and_default_inventory(wire):
    entry = catalog.TOOLS[events.TOOL]
    assert entry.operations == ('calendar.events.get', 'calendar.events.list')
    assert json.loads(entry.defaults_json) == {
        'calendar_id': 'primary', 'detailed': False, 'event_id': None,
        'include_attachments': False, 'max_results': 25, 'page_token': None,
        'query': None, 'single_events': True, 'time_max': None, 'time_min': None,
    }
    assert strict._policy.get() is None
    with pytest.raises(admission.AdmissionDenied):
        strict.reject_startup()

    async def list_old_inventory():
        async with session(fixture_policy()) as (rpc, _, _):
            assert [t['name'] for t in (await rpc('tools/list'))['result']['tools']] == ['list_task_lists']
            rejected(await rpc('tools/call', {'name': 'get_events', 'arguments': ARGS}))

    asyncio.run(list_old_inventory())
    assert wire.calls == wire.connects == []
