"""The pinned decorated Tasks callable, through real discovery and synthetic HTTPS."""
import asyncio
import json
import threading
from urllib.parse import parse_qsl, urlsplit

from jsonschema import Draft202012Validator
import pytest

from cercano_google_strict import policy_tasks_page as page
from cercano_google_strict import private_admission as admission
from cercano_google_strict import upstream_strict as strict
from upstream_test_get_events import approval as context, wire  # shared synthetic HTTPS fixture
from upstream_test_strict import fixture_policy
from upstream_test_tasks_create_mcp import rejected, session

READ = 'https://www.googleapis.com/auth/tasks.readonly'
WRITE = 'https://www.googleapis.com/auth/tasks'
POLICY = strict.ToolSetPolicy((page.TOOL,))
ARGS = {'task_list_id': 'offline_List-123', 'max_results': 3}
LINK = 'https://never-follow.invalid/tasks'
TOKEN = 'opaque/+_=:%25?&'


def approval(grants=frozenset({READ}), policy=POLICY):
    return context(grants, policy)


def run(args=ARGS):
    from gtasks.tasks_tools import list_tasks
    return asyncio.run(list_tasks(**args))


def response(wire, **data):
    wire.payload = json.dumps(data).encode()


def one_get(wire, args=ARGS):
    assert wire.connects == ['tasks.googleapis.com']
    (method, uri, body, headers), = wire.calls
    path = urlsplit(uri)
    assert (method, path.path, path.fragment, body) == (
        'GET', f'/tasks/v1/lists/{args["task_list_id"]}/tasks', '', None)
    assert dict(parse_qsl(path.query, strict_parsing=True)) == {
        'maxResults': str(args['max_results']), 'showCompleted': 'true',
        'showDeleted': 'false', 'showHidden': 'false', 'showAssigned': 'false', 'alt': 'json'}
    assert len(path.query.split('&')) == 6
    assert headers['authorization'] == 'Bearer synthetic-test-token'
    assert headers['accept-encoding'] == 'identity'


@pytest.mark.parametrize('items,token,phrase', [
    ([{'id': 'child', 'parent': 'parent', 'title': 'Synthetic child', 'position': '001',
       'links': [{'link': LINK}]}, {'id': 'parent', 'title': 'Synthetic parent'}], TOKEN, 'Synthetic child'),
    ([{'id': 'child', 'parent': 'outside-page'}], 'x' * 512, 'Unknown parent'),
    (None, TOKEN, 'No tasks on this page'), ([], TOKEN, 'No tasks on this page'),
    ([], None, 'No tasks found'),
])
def test_one_page_and_literal_token(wire, monkeypatch, items, token, phrase):
    from googleapiclient.http import HttpRequest
    original = HttpRequest.execute
    executions = []

    def execute(req, *args, **kwargs):
        executions.append((threading.get_ident(), args, kwargs))
        return original(req, *args, **kwargs)

    monkeypatch.setattr(HttpRequest, 'execute', execute)
    response(wire, **({'items': items} if items is not None else {}),
             **({'nextPageToken': token} if token is not None else {}))
    with approval():
        result = run()
    assert phrase in result and LINK not in result
    if phrase == 'Synthetic child':
        assert result.index('Synthetic parent') < result.index('Synthetic child')
    lines = [line for line in result.splitlines() if line.startswith('Next page token:')]
    assert lines == ([f'Next page token: {token}'] if token else [])
    one_get(wire)
    (worker, args, kwargs), = executions
    assert worker != threading.get_ident() and args == () and kwargs == {'num_retries': 0}
    assert wire.reads == [page.RAW_LIMIT + 1] and wire.closes == [worker]


def test_consecutive_invocations_do_not_reuse_transport(wire):
    from gtasks.tasks_tools import list_tasks
    response(wire, items=[])

    async def twice():
        for index in range(2):
            assert 'No tasks found' in await list_tasks(**ARGS)
            assert len(wire.closes) == index + 1

    with approval():
        asyncio.run(twice())
    assert wire.connects == ['tasks.googleapis.com'] * 2
    assert len(wire.calls) == 2 and wire.calls[0] == wire.calls[1]
    assert wire.reads == [page.RAW_LIMIT + 1] * 2
    assert all(worker != threading.get_ident() for worker in wire.closes)


SCHEMA_BAD = [
    {k: v for k, v in ARGS.items() if k != field} for field in ARGS
] + [{**ARGS, key: value} for key, value in (
    ('task_list_id', '../x'), ('task_list_id', 'x\n'), ('task_list_id', 'x' * 257),
    ('max_results', True), ('max_results', '3'), ('max_results', 0), ('max_results', 21),
    ('page_token', TOKEN), ('page_token', None), ('show_completed', True),
    ('show_deleted', False), ('show_hidden', False), ('show_assigned', False),
    ('due_min', ''), ('service', 'x'), ('user_google_email', 'x'), ('_strict_single_page', True),
)]


def test_mcp_opt_in_only_and_extra_args_denied_before_build(wire, monkeypatch):
    import auth.google_auth as auth
    build = auth.build_google_service
    builds = []

    def record(*args):
        builds.append(args[:2])
        return build(*args)

    monkeypatch.setattr(auth, 'build_google_service', record)
    assert POLICY.scopes == frozenset({READ}) and strict._policy.get() is None
    response(wire, nextPageToken=TOKEN)

    async def exercise():
        async with session(fixture_policy()) as (rpc, _, _):
            assert [t['name'] for t in (await rpc('tools/list'))['result']['tools']] == ['list_task_lists']
            rejected(await rpc('tools/call', {'name': 'list_tasks', 'arguments': ARGS}))
        async with session(POLICY) as (rpc, _, _):
            tool, = (await rpc('tools/list'))['result']['tools']
            assert tool['name'] == 'list_tasks' and 'text only' in tool['description']
            schema = tool['inputSchema']
            assert set(schema['properties']) == set(schema['required']) == set(ARGS)
            assert schema['additionalProperties'] is False
            validator = Draft202012Validator(schema)
            assert validator.is_valid(ARGS)
            assert validator.is_valid(dict(task_list_id='x' * 256, max_results=1))
            assert validator.is_valid(dict(task_list_id='x', max_results=20))

            async def call(args, **options):
                return await rpc('tools/call', {'name': 'list_tasks', 'arguments': args}, **options)

            for args in SCHEMA_BAD:
                assert not validator.is_valid(args), args
                rejected(await call(args))
            rejected(await call({**ARGS, 'max_results': 3.0}))
            await call(ARGS, grants=[WRITE], expected_status=403)
            assert builds == wire.calls == wire.connects == []
            result = await call(ARGS)
            content, = result['result']['content']
            assert content['type'] == 'text' and f'Next page token: {TOKEN}\n' in content['text']

    asyncio.run(exercise())
    assert builds == [('tasks', 'v1')]
    one_get(wire)


@pytest.mark.parametrize('grants,policy', [(frozenset({WRITE}), POLICY),
    (frozenset({READ + '.other'}), POLICY), (frozenset({READ}), None),
    (frozenset({READ}), strict.ToolSetPolicy(('gtasks.tasks_tools.get_task',)))])
def test_literal_readonly_and_explicit_approval(grants, policy, wire, monkeypatch):
    import auth.google_auth as auth
    builds = []
    monkeypatch.setattr(auth, 'build_google_service', lambda *args: builds.append(args))
    with approval(grants, policy), pytest.raises(admission.AdmissionDenied):
        run()
    assert builds == wire.calls == wire.connects == []
    with pytest.raises(page.Rejected):
        page.preflight(ARGS, {READ}, {WRITE})


@pytest.mark.parametrize('mutation', ['method', 'body', 'host', 'path', 'flag', 'token', 'duplicate', 'fragment'])
def test_final_wire_binding_denies_mutations(wire, monkeypatch, mutation):
    from googleapiclient.http import HttpRequest
    original = HttpRequest.execute

    def execute(req, *args, **kwargs):
        if mutation == 'method':
            req.method = 'POST'
        elif mutation == 'body':
            req.body = b''
        else:
            req.uri = {'host': lambda u: u.replace('tasks.googleapis.com', 'never-follow.invalid'),
                       'path': lambda u: u.replace(ARGS['task_list_id'], 'other'),
                       'flag': lambda u: u.replace('showHidden=false', 'showHidden=true'),
                       'token': lambda u: u + '&pageToken=next',
                       'duplicate': lambda u: u + '&alt=json',
                       'fragment': lambda u: u + '#link'}[mutation](req.uri)
        return original(req, *args, **kwargs)

    monkeypatch.setattr(HttpRequest, 'execute', execute)
    with approval(), pytest.raises(admission.AdmissionDenied):
        run()
    assert wire.calls == wire.connects == []


@pytest.mark.parametrize('status', [206, 302, 401, 403, 429, 500, 503])
def test_no_redirect_refresh_or_retry(wire, status):
    wire.status, wire.headers = status, [('location', LINK)]
    with approval(), pytest.raises(admission.AdmissionDenied):
        run()
    one_get(wire)
    assert wire.reads == [] and len(wire.closes) == 1


@pytest.mark.parametrize('data', [
    [], {'items': None}, {'items': [{'id': str(i)} for i in range(4)]},
    {'items': [{'id': 'a'}, {'id': 'a'}]}, {'items': [{'id': 'bad/id'}]},
    {'items': [{'id': 'a', 'parent': 'a'}]},
    {'items': [{'id': 'a', 'parent': 'b'}, {'id': 'b', 'parent': 'a'}]},
    {'items': [{'id': 'a', 'parent': []}]}, {'items': [{'id': 'a', 'position': '9' * 65}]},
    {'items': [{'id': 'a', 'title': 'x' * 1025}]}, {'items': [{'id': 'a', 'notes': 'x' * 8193}]},
    {'items': [{'id': 'a', 'title': '\ud800'}]},
    {'nextPageToken': None}, {'nextPageToken': ''}, {'nextPageToken': 'line\nbreak'},
    {'nextPageToken': 'x' * 513},
])
def test_bad_json_shape_or_hierarchy(wire, data):
    wire.payload = json.dumps(data).encode()
    with approval(), pytest.raises(admission.AdmissionDenied):
        run()
    one_get(wire)
    assert wire.reads == [page.RAW_LIMIT + 1] and len(wire.closes) == 1


@pytest.mark.parametrize('override', [
    {'error': ConnectionResetError('synthetic')}, {'headers': [('content-encoding', 'gzip')]},
    {'headers': [('content-range', 'bytes 0-1/10')]}, {'headers': [('content-length', '1234')]},
    {'payload': b' ' * (page.RAW_LIMIT + 1)}, {'payload': b'{'},
    {'payload': b'{"nextPageToken":"one","nextPageToken":"two"}'},
])
def test_bad_transport_or_raw_response(wire, override):
    vars(wire).update(override)
    with approval(), pytest.raises(admission.AdmissionDenied):
        run()
    one_get(wire)
    assert wire.reads in ([], [page.RAW_LIMIT + 1])


@pytest.mark.parametrize('items', [
    [{'id': str(i), 'parent': str(i + 1)} for i in range(9)],
    [{'id': str(i), 'title': '☃' * 1024} for i in range(20)],
])
def test_depth_and_utf8_rendered_size(wire, items):
    response(wire, items=items)
    args = {**ARGS, 'max_results': 20}
    with approval(), pytest.raises(admission.AdmissionDenied):
        run(args)
    one_get(wire, args)
    assert wire.reads == [page.RAW_LIMIT + 1] and len(wire.closes) == 1


@pytest.mark.parametrize('phase', ['connect', 'response'])
def test_cancellation_revokes_and_closes_on_worker(wire, phase):
    from gtasks.tasks_tools import list_tasks
    parked, release = threading.Event(), threading.Event()
    workers = []

    def park():
        workers.append(threading.get_ident())
        parked.set()
        assert release.wait(5)

    setattr(wire, 'on_' + phase, park)

    async def cancel():
        task = asyncio.create_task(list_tasks(**ARGS))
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
    assert wire.reads == []
    if phase == 'connect':
        assert wire.calls == []
    else:
        one_get(wire)
