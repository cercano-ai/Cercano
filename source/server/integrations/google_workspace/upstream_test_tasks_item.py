"""Actual pinned manage_task, with only the final HTTPS connection synthetic."""
import asyncio
import http.client
import json
import threading

from fastmcp.exceptions import ToolError
import pytest

from cercano_google_strict import policy_tasks_item as item
from cercano_google_strict import private_admission as admission
from cercano_google_strict import upstream_strict as strict
from upstream_test_get_events import approval as scoped, wire as synthetic_wire
from upstream_test_strict import fixture_policy
from upstream_test_tasks_create_mcp import rejected, session

POLICY = strict.ToolSetPolicy((item.TOOL,))
READ = item.SCOPE + '.readonly'
ARGS = dict(action='create', task_list_id='explicit-list_42', title='Offline ☃ item')


@pytest.fixture
def wire(synthetic_wire):
    synthetic_wire.payload = json.dumps(dict(id='offline-id', title=ARGS['title'],
        status='needsAction', updated='2026-01-01T00:00:00Z', notes='DO NOT REFLECT')).encode()
    return synthetic_wire


def approval(grants=frozenset({item.SCOPE}), policy=POLICY):
    return scoped(grants, policy)


def run(args=ARGS):
    from gtasks.tasks_tools import manage_task
    return asyncio.run(manage_task(**args))


def one_post(wire):
    assert wire.connects == ['tasks.googleapis.com']
    (method, uri, body, headers), = wire.calls
    assert (method, uri, json.loads(body)) == (
        'POST', '/tasks/v1/lists/explicit-list_42/tasks?alt=json', {'title': ARGS['title']})
    assert headers['authorization'] == 'Bearer synthetic-test-token'
    assert headers['accept-encoding'] == 'identity'


def test_positive_and_fresh_transport(wire, monkeypatch):
    from googleapiclient.http import HttpRequest
    import auth.google_auth as auth
    build = auth.build_google_service
    execute = HttpRequest.execute
    credentials, executions = [], []

    def track(service, version, credential):
        assert (service, version) == ('tasks', 'v1')
        assert type(credential) is strict.RequestCredentials
        credentials.append(credential)
        return build(service, version, credential)

    def check(request, *args, **kwargs):
        executions.append((args, kwargs))
        return execute(request, *args, **kwargs)

    monkeypatch.setattr(auth, 'build_google_service', track)
    monkeypatch.setattr(HttpRequest, 'execute', check)
    for _ in range(2):
        with approval():
            result = run()
        assert 'offline-id' in result and ARGS['title'] in result and 'DO NOT REFLECT' not in result
        one_post(wire)
        assert wire.reads == [item.RAW_LIMIT + 1] and len(wire.closes) == 1
        for values in (wire.calls, wire.connects, wire.reads, wire.closes):
            values.clear()
    assert credentials[0] is not credentials[1]
    assert executions == [((), {'num_retries': 0})] * 2


@pytest.mark.parametrize('extra', [dict(action=a) for a in ('update', 'delete', 'move', 'CREATE')] +
    [{k: None} for k in ('task_id', 'notes', 'status', 'due', 'parent', 'previous',
                         'destination_task_list', 'service', 'user_google_email', 'unknown')] +
    [dict(task_list_id=v) for v in ('', '@default', 'a/b', 'a%2Fb', 'a\n', 42, 'a'*257)] +
    [dict(title=v) for v in ('', '  ', 'a\nb', 'a\u2028b', 'a\u202eb', '\ud800', 42, 'a'*1025)])
def test_reject_before_construction(extra, monkeypatch):
    import auth.google_auth as auth
    monkeypatch.setattr(auth, 'build_google_service', lambda *a: pytest.fail('service built'))
    with approval(), pytest.raises(admission.AdmissionDenied):
        run({**ARGS, **extra})


@pytest.mark.parametrize('missing', ARGS)
def test_missing_is_not_defaulted(missing, wire):
    with approval(), pytest.raises(admission.AdmissionDenied):
        run({k:v for k,v in ARGS.items() if k != missing})
    assert not wire.connects


@pytest.mark.parametrize('grants,policy', [({READ}, POLICY), ({'other'}, POLICY),
    ({item.SCOPE}, None), ({item.SCOPE}, strict.TasksCreatePolicy()),
    ({item.SCOPE, READ}, fixture_policy())])
def test_grant_and_selection_before_construction(grants, policy, monkeypatch):
    import auth.google_auth as auth
    monkeypatch.setattr(auth, 'build_google_service', lambda *a: pytest.fail('service built'))
    with approval(frozenset(grants), policy), pytest.raises(admission.AdmissionDenied):
        run()


@pytest.mark.parametrize('changed', ['method', 'path', 'body', 'authorization'])
def test_final_transport_rechecks_request(wire, monkeypatch, changed):
    import httplib2
    original = httplib2.Http._request

    def mutate(self, conn, host, uri, request_uri, method, body, headers, redirections, cachekey):
        if changed == 'method':
            method = 'GET'
        elif changed == 'path':
            request_uri = '/tasks/v1/lists/other/tasks?alt=json'
        elif changed == 'body':
            body = b'{"title":"other"}'
        else:
            headers = {**headers, 'authorization': 'Bearer other'}
        return original(self, conn, host, uri, request_uri, method, body, headers, redirections, cachekey)

    monkeypatch.setattr(httplib2.Http, '_request', mutate)
    with approval(), pytest.raises(ToolError, match='could not be confirmed'):
        run()
    assert wire.connects == ['tasks.googleapis.com']
    assert not wire.calls and not wire.reads and len(wire.closes) == 1


@pytest.mark.parametrize('override', [dict(status=s) for s in (301, 302, 303, 307, 308, 401, 403, 429, 500, 503)] +
    [dict(error=http.client.BadStatusLine('lost response')), dict(error=ConnectionResetError()),
     dict(payload=b'{"id":"duplicate","id":"duplicate"}'), dict(payload=b' '*(item.RAW_LIMIT+1))])
def test_ambiguous_no_replay(wire, override):
    wire.headers = [('location', 'https://never-follow.invalid/'), ('www-authenticate', 'Bearer')]
    vars(wire).update(override)
    with approval(), pytest.raises(ToolError, match='could not be confirmed'):
        run()
    one_post(wire)
    assert len(wire.closes) == 1


@pytest.mark.parametrize('phase', ['connect', 'response'])
def test_cancel_revokes_worker(wire, phase):
    from gtasks.tasks_tools import manage_task
    parked, release = threading.Event(), threading.Event()
    workers = []

    def park():
        workers.append(threading.get_ident())
        parked.set()
        assert release.wait(5)

    setattr(wire, 'on_' + phase, park)

    async def cancel():
        task = asyncio.create_task(manage_task(**ARGS))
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
    assert not wire.reads
    if phase == 'connect':
        assert not wire.calls
    else:
        one_post(wire)


def test_mcp_inventory_and_raw_arguments(wire):
    async def exercise():
        for policy, name in [(fixture_policy(), 'list_task_lists'),
                             (strict.TasksCreatePolicy(), 'manage_task_list'),
                             (POLICY, 'manage_task')]:
            async with session(policy) as (rpc, _, __):
                (tool,) = (await rpc('tools/list'))['result']['tools']
                assert tool['name'] == name
                params = {'name': 'manage_task', 'arguments': ARGS}
                if policy is not POLICY:
                    rejected(await rpc('tools/call', params))
                    continue
                assert tool['inputSchema'] == item.schema()
                rejected(await rpc('tools/call', {**params, 'arguments': {**ARGS, 'notes': None}}))
                await rpc('tools/call', params, grants={READ}, expected_status=403)
                assert not wire.calls
                ok = await rpc('tools/call', params)
                assert not ok['result'].get('isError'), ok
                assert 'offline-id' in str(ok)
    asyncio.run(exercise())
    one_post(wire)
