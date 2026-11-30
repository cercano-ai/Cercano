"""Pinned decorated get_task + static discovery + synthetic final HTTPS only."""
import asyncio
from contextlib import contextmanager
import http.client
import json
from types import SimpleNamespace

import httplib2
from jsonschema import Draft202012Validator
import pytest

from cercano_google_strict import policy_tasks_calendar as tasks
from cercano_google_strict import private_admission as a
from cercano_google_strict import upstream_strict as s
from upstream_test_strict import admitted, sentinels, trap
from upstream_test_tasks_create_mcp import rejected, session

READONLY = 'https://www.googleapis.com/auth/tasks.readonly'
WRITE = 'https://www.googleapis.com/auth/tasks'
POLICY = s.ToolSetPolicy(('gtasks.tasks_tools.get_task',))
ARGS = {'task_list_id': 'offline-list_1', 'task_id': 'offline-task_2'}
URL = 'https://tasks.googleapis.com/tasks/v1/lists/offline-list_1/tasks/offline-task_2?alt=json'
LINK = 'https://never-follow.invalid/other?alt=json'
DATA = {'id': ARGS['task_id'], 'title': 'Offline task', 'notes': 'Keep all of this',
        'selfLink': LINK, 'webViewLink': LINK, 'nextPageToken': 'not-authority'}


@contextmanager
def approval(grants=frozenset({READONLY}), policy=POLICY):
    with admitted(scopes=grants, approve=False):
        token = s._policy.set(policy)
        try:
            yield
        finally:
            s._policy.reset(token)


def run(arguments=ARGS):
    from gtasks.tasks_tools import get_task
    return asyncio.run(get_task(**arguments))


@pytest.fixture
def wire(monkeypatch):
    state = SimpleNamespace(calls=[], connects=[], reads=[], status=200,
                            payload=json.dumps(DATA).encode(), headers=[], error=None)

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
            assert amount == tasks.GET_TASK_RAW_LIMIT + 1
            return state.payload[:amount]

    class Connection:
        def __init__(self, host, **kwargs):
            self.host, self.sock = host, None

        def set_debuglevel(self, level):
            pass

        def connect(self):
            state.connects.append(self.host)
            self.sock = object()

        def request(self, method, uri, body, headers):
            state.calls.append((method, 'https://' + self.host + uri, body, dict(headers)))

        def getresponse(self):
            if state.error:
                raise state.error
            return Response()

        def close(self):
            self.sock = None

    monkeypatch.setitem(httplib2.SCHEME_TO_CONNECTION, 'https', Connection)
    return state


def one_get(wire):
    assert wire.connects == ['tasks.googleapis.com']
    (method, url, body, headers), = wire.calls
    assert (method, url, body) == ('GET', URL, None)
    assert headers['authorization'] == 'Bearer synthetic-test-token'
    assert headers['accept-encoding'] == 'identity'


def test_decorated_discovery_exact_get(wire, monkeypatch):
    from googleapiclient.http import HttpRequest
    original = HttpRequest.execute
    executes = []

    def execute(request, *args, **kwargs):
        executes.append((args, kwargs))
        return original(request, *args, **kwargs)

    monkeypatch.setattr(HttpRequest, 'execute', execute)
    assert POLICY.scopes == frozenset({READONLY})
    with approval():
        result = run()
    assert 'Keep all of this' in result and result.count(LINK) == 2
    one_get(wire)
    assert executes == [((), {'num_retries': 0})]
    assert wire.reads == [tasks.GET_TASK_RAW_LIMIT + 1]


BAD_INPUTS = [
    {}, {'task_list_id': 'list'}, {'task_id': 'task'},
    *[{**ARGS, key: value} for key in ARGS for value in (
        None, 12, True, [], '', '-x/y', '%2F', '..', '@default', 'a=b', 'a?b',
        'x\n', 'x\u2028', 'é', 'x' * 257,
    )],
    *[{**ARGS, key: 'forged'} for key in ('service', 'user_google_email', 'alt', 'body', 'fields', 'page_token')],
]


def test_factory_selected_only_schema_parity_and_scope(wire, monkeypatch):
    import auth.google_auth as ga
    import importlib
    import_module = importlib.import_module
    builds = []
    imports = []
    build = ga.build_google_service

    def record_build(*args, **kwargs):
        builds.append(True)
        return build(*args, **kwargs)

    def record_import(module):
        imports.append(module)
        return import_module(module)

    # Track explicit factory import selections (not internal pinned imports).
    monkeypatch.setattr(ga, 'build_google_service', record_build)
    with monkeypatch.context() as imports_only:
        imports_only.setattr(importlib, 'import_module', record_import)
        from cercano_google_strict.workspace_app import create_private_workspace_app
        create_private_workspace_app(POLICY)
    assert [name for name in imports if name.split('.')[0] in {
        'gtasks', 'gcalendar', 'gdrive', 'gsheets', 'gdocs', 'gslides', 'gmail',
    }] == ['gtasks.tasks_tools']

    async def exercise():
        async with session(POLICY) as (rpc, _, _):
            tools = (await rpc('tools/list'))['result']['tools']
            assert [tool['name'] for tool in tools] == ['get_task']
            schema = tools[0]['inputSchema']
            assert schema == tasks.get_task_schema()
            validator = Draft202012Validator(schema)
            assert validator.is_valid(ARGS)
            assert validator.is_valid({'task_list_id': '_', 'task_id': 'Z' * 256})

            async def call(arguments, **options):
                return await rpc('tools/call', {'name': 'get_task', 'arguments': arguments}, **options)

            rejected(await rpc('tools/call', {'name': 'get_task_list', 'arguments': ARGS}))
            for arguments in BAD_INPUTS:
                assert not validator.is_valid(arguments), arguments
                rejected(await call(arguments))
            await call(ARGS, grants=[WRITE], expected_status=403)
            assert not builds and not wire.connects and not wire.calls
            result = await call(ARGS)
            assert not result['result'].get('isError'), result
            assert LINK in str(result)

    asyncio.run(exercise())
    assert builds == [True]
    one_get(wire)


@pytest.mark.parametrize('grants,policy', [
    (frozenset(), POLICY), (frozenset({WRITE}), POLICY),
    (frozenset({READONLY}), s.ToolSetPolicy(('gtasks.tasks_tools.list_task_lists',))),
    (frozenset({READONLY}), s.TasksCreatePolicy()),
    (frozenset({READONLY}), None),
])
def test_decorated_denial_before_build(grants, policy, wire, monkeypatch):
    import auth.google_auth as ga
    attempts = []

    def no_build(*args, **kwargs):
        attempts.append(True)
        trap()

    monkeypatch.setattr(ga, 'build_google_service', no_build)
    with approval(grants, policy), pytest.raises(a.AdmissionDenied):
        run()
    assert not attempts and not wire.connects and not wire.calls


@pytest.mark.parametrize('mutation', [
    {'method': 'POST'}, {'body': 'null'}, {'body': ''},
    {'uri': URL.replace('/tasks/offline-task_2', '/tasks/other')},
    {'uri': URL.replace('offline-list_1', 'offline-list%5F1')},
    {'uri': URL.replace('tasks.googleapis.com', 'other.invalid')},
    {'uri': URL + '&alt=json'}, {'uri': URL + '&fields=id'}, {'uri': URL + '#'},
])
def test_discovery_mutation_denied_before_wire(mutation, wire, monkeypatch):
    from googleapiclient.http import HttpRequest
    execute = HttpRequest.execute

    def mutate(request, *args, **kwargs):
        for key, value in mutation.items():
            setattr(request, key, value)
        return execute(request, *args, **kwargs)

    monkeypatch.setattr(HttpRequest, 'execute', mutate)
    with approval(), pytest.raises(a.AdmissionDenied):
        run()
    assert not wire.connects and not wire.calls


@pytest.mark.parametrize('status,headers,error', [
    (302, [('location', LINK)], None), (401, [], None), (503, [], None),
    (200, [('content-encoding', 'gzip')], None),
    (206, [('content-range', 'bytes 0-1/3')], None),
    (200, [], OSError('synthetic transport failure')),
])
def test_response_denied_without_read_or_replay(status, headers, error, wire):
    wire.status, wire.headers, wire.error = status, headers, error
    with approval(), pytest.raises(a.AdmissionDenied):
        run()
    one_get(wire)
    assert not wire.reads


@pytest.mark.parametrize('extra', [0, 1])
def test_raw_response_limit(wire, extra):
    wire.payload = wire.payload.ljust(tasks.GET_TASK_RAW_LIMIT + extra, b' ')
    with approval():
        if extra:
            with pytest.raises(a.AdmissionDenied):
                run()
        else:
            assert 'Keep all of this' in run()
    one_get(wire)
    assert wire.reads == [tasks.GET_TASK_RAW_LIMIT + 1]


def test_incomplete_raw_response_denied(wire):
    wire.headers = [('content-length', str(len(wire.payload) + 1))]
    with approval(), pytest.raises(a.AdmissionDenied):
        run()
    one_get(wire)


@pytest.mark.parametrize('extra', [0, 1])
def test_rendered_utf8_limit(wire, extra):
    # Pin the actual tool output including its prefix; non-ASCII notes test bytes,
    # not just the number of characters. The raw JSON remains below its limit.
    prefix = ('Task Details for test@example.invalid:\n- Title: Untitled\n'
              '- ID: task\n- Status: N/A\n- Updated: N/A\n- Notes: ')
    room = tasks.GET_TASK_RENDERED_LIMIT - len(prefix) + extra
    notes = 'é' * (room // 2) + 'x' * (room % 2)
    wire.payload = json.dumps({'id': 'task', 'notes': notes}, ensure_ascii=False).encode()
    assert len(wire.payload) < tasks.GET_TASK_RAW_LIMIT
    with approval():
        if extra:
            with pytest.raises(a.AdmissionDenied):
                run()
        else:
            assert run() == prefix + notes
    one_get(wire)
    assert wire.reads == [tasks.GET_TASK_RAW_LIMIT + 1]
