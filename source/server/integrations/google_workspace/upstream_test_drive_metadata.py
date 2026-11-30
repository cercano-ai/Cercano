"""Pinned Drive metadata tool through actual discovery and synthetic final HTTPS."""
import asyncio
from contextlib import contextmanager
import http.client
import json
import threading
from types import SimpleNamespace
from urllib.parse import parse_qs, urlsplit

import httplib2
import pytest
from upstream_test_strict import admitted, sentinels, trap
from upstream_test_tasks_create_mcp import rejected, session
from cercano_google_strict import policy_drive_metadata as drive
from cercano_google_strict import private_admission as a
from cercano_google_strict import upstream_strict as s

POLICY = s.ToolSetPolicy((drive.TOOL,))
ARGS = {'file_id': 'offline-shortcut', 'name': 'New name', 'description': ''}
READ = {'id': 'returned-other-id', 'name': 'Old name', 'description': 'Old',
        'mimeType': 'application/vnd.google-apps.shortcut',
        'shortcutDetails': {'targetId': 'target-other-id'}}


@contextmanager
def approval(grants=drive.SCOPES, policy=POLICY):
    with admitted(scopes=grants) as request:
        token = s._policy.set(policy)
        try:
            yield request
        finally:
            s._policy.reset(token)


def run(arguments=ARGS):
    from gdrive.drive_tools import update_drive_file
    return asyncio.run(update_drive_file(**arguments))


@pytest.fixture
def wire(monkeypatch):
    state = SimpleNamespace(calls=[], connects=[], on_connect=lambda: None,
                            outcomes=[(200, json.dumps(READ).encode()),
                                      (200, b'{"name":"New name"}')])

    class Response(http.client.HTTPResponse):
        reason = 'synthetic'
        version = 11

        def __init__(self, status, payload):
            self.fp = None
            self.status, self.payload = status, payload

        def getheaders(self):
            return [('content-type', 'application/json')]

        def read(self, amount=None):
            return self.payload[:amount]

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
            state.calls.append((method, 'https://' + self.host + uri, body, dict(headers)))

        def getresponse(self):
            outcome = state.outcomes[len(state.calls) - 1]
            if isinstance(outcome, Exception):
                raise outcome
            return Response(*outcome)

        def close(self):
            self.sock = None

    monkeypatch.setitem(httplib2.SCHEME_TO_CONNECTION, 'https', Connection)
    return state


def check_wire(wire, body):
    assert [call[0] for call in wire.calls] == ['GET', 'PATCH']
    for (_, url, payload, headers), fields in zip(wire.calls, (drive.GET_FIELDS, drive.PATCH_FIELDS)):
        parsed = urlsplit(url)
        assert (parsed.scheme, parsed.netloc, parsed.path, parsed.fragment) == (
            'https', 'www.googleapis.com', '/drive/v3/files/offline-shortcut', '')
        assert parse_qs(parsed.query) == {'supportsAllDrives': ['true'], 'fields': [fields], 'alt': ['json']}
        assert headers['authorization'] == 'Bearer synthetic-test-token'
    assert wire.calls[0][2] is None
    assert json.loads(wire.calls[1][2]) == body


@pytest.mark.parametrize('updates,body', [
    ({'name': 'New name', 'description': ''}, {'name': 'New name', 'description': ''}),
    ({'name': ''}, {'name': ''}),
    ({'name': None, 'description': 'description only'}, {'description': 'description only'}),
    ({'description': 'é' * 32768}, {'description': 'é' * 32768}),
])
def test_pinned_metadata_is_shortcut_local(wire, updates, body):
    with approval():
        assert 'Successfully updated file' in run({'file_id': ARGS['file_id'], **updates})
    check_wire(wire, body)


@pytest.mark.parametrize('step,outcome', [
    (0, (401, b'{}')), (0, (403, b'{}')), (0, (302, b'{}')),
    (0, (503, b'{}')), (0, (200, b'not-json')), (0, (200, b'[]')),
    (0, (200, b'{"name":"Old"}')), (0, http.client.BadStatusLine('ambiguous GET')),
    (1, (401, b'{}')), (1, (403, b'{}')), (1, (503, b'{}')),
    (1, http.client.BadStatusLine('ambiguous PATCH')),
    (1, http.client.ResponseNotReady()),
])
def test_failed_step_does_not_advance_or_replay(wire, step, outcome):
    wire.outcomes[step] = outcome
    with approval(), pytest.raises(Exception):
        run()
    assert [call[0] for call in wire.calls] == ['GET', 'PATCH'][:step + 1]


@pytest.mark.parametrize('step', ['GET', 'PATCH'])
@pytest.mark.parametrize('mutation', ['method', 'id', 'query', 'body', 'null-body', 'override'])
def test_final_http_revalidates_each_discovery_step(monkeypatch, wire, step, mutation):
    from googleapiclient.http import HttpRequest
    original = HttpRequest.execute

    def execute(request, *args, **kwargs):
        if request.method == step:
            if mutation == 'method':
                request.method = 'DELETE'
            elif mutation == 'id':
                request.uri = request.uri.replace(ARGS['file_id'], READ['id'])
            elif mutation == 'query':
                request.uri += '&supportsAllDrives=true'
            elif mutation == 'null-body':
                request.body = 'null'
            elif mutation == 'override':
                request.headers['X-HTTP-Method-Override'] = 'DELETE'
            else:
                request.body = '{"name":"New name","description":"","trashed":true}'
        return original(request, *args, **kwargs)

    monkeypatch.setattr(HttpRequest, 'execute', execute)
    with approval(), pytest.raises(a.AdmissionDenied):
        run()
    assert [call[0] for call in wire.calls] == ([] if step == 'GET' else ['GET'])


def forbid_build(monkeypatch):
    import auth.google_auth as ga
    monkeypatch.setattr(ga, 'build_google_service', trap)


@pytest.mark.parametrize('grants,policy', [
    (frozenset(), POLICY), (frozenset({'https://www.googleapis.com/auth/drive'}), POLICY),
    (frozenset({'https://www.googleapis.com/auth/drive.readonly'}), POLICY),
    (drive.SCOPES, None), (drive.SCOPES, s.ToolSetPolicy(('gdrive.drive_tools.search_drive_files',))),
])
def test_grant_and_selection_reject_before_construction(monkeypatch, wire, grants, policy):
    forbid_build(monkeypatch)
    with approval(grants, policy), pytest.raises(a.AdmissionDenied):
        run()
    assert wire.connects == wire.calls == []


INVALID = [
    {}, {'file_id': 'offline-shortcut'}, {'file_id': 'offline-shortcut', 'name': None, 'description': None},
    {**ARGS, 'file_id': 'other/child'}, {**ARGS, 'name': 123}, {**ARGS, 'name': 'a'*32769},
    {**ARGS, 'name': '😀'*22000}, {**ARGS, 'description': '\ud800'},
    *[{**ARGS, key: None} for key in ('service', 'user_google_email', 'action', 'mode',
        'content', 'file_path', 'file_url', 'source_format', 'return_upload_url', 'add_parents',
        'remove_parents', 'starred', 'trashed', 'mime_type', 'properties', 'writers_can_share',
        'copy_requires_writer_permission', 'unexpected')],
]


@pytest.mark.parametrize('arguments', INVALID)
def test_arguments_reject_before_construction(monkeypatch, wire, arguments):
    forbid_build(monkeypatch)
    with approval(), pytest.raises(a.AdmissionDenied):
        run(arguments)
    assert wire.connects == wire.calls == []


@pytest.mark.parametrize('event', ['expiry', 'cancel'])
def test_liveness_between_successful_read_and_patch(monkeypatch, wire, event):
    import gdrive.drive_tools as upstream
    resolve = upstream.resolve_drive_item
    reached = []

    async def between(*args, **kwargs):
        result = await resolve(*args, **kwargs)
        frame = s._invocation.get()
        reached.append(frame.index)
        if event == 'cancel':
            asyncio.current_task().cancel()
            await asyncio.sleep(0)
        frame.request.owner.now = lambda: frame.request.admission.token_expires_at
        return result

    monkeypatch.setattr(upstream, 'resolve_drive_item', between)
    expected = asyncio.CancelledError if event == 'cancel' else a.AdmissionDenied
    with approval(), pytest.raises(expected):
        run()
    assert reached == [1]
    assert [call[0] for call in wire.calls] == ['GET']
    assert s._invocation.get() is None


@pytest.mark.parametrize('event', ['expiry', 'inactive'])
def test_liveness_after_patch_connect(monkeypatch, wire, event):
    import gdrive.drive_tools as upstream
    resolve = upstream.resolve_drive_item
    budgets = []

    async def reconnect(*args, **kwargs):
        result = await resolve(*args, **kwargs)
        frame = s._invocation.get()
        budgets.append(frame.step.budget)
        # Force a new synthetic connection for step two without faking discovery.
        def invalidate():
            if event == 'expiry':
                frame.request.owner.now = lambda: frame.request.admission.token_expires_at
            else:
                frame.request.active = False
        wire.on_connect = invalidate
        return result

    monkeypatch.setattr(upstream, 'resolve_drive_item', reconnect)
    # A closed socket after the read also exercises httplib2's reconnect path.
    original = httplib2.SCHEME_TO_CONNECTION['https'].getresponse
    def close_after_read(connection):
        response = original(connection)
        connection.close()
        return response
    monkeypatch.setattr(httplib2.SCHEME_TO_CONNECTION['https'], 'getresponse', close_after_read)
    with approval(), pytest.raises(a.AdmissionDenied):
        run()
    assert len(wire.connects) == 2
    assert [call[0] for call in wire.calls] == ['GET']
    assert budgets[0].wire_sent


def test_step_order_and_stale_handles(monkeypatch, wire):
    import gdrive.drive_tools as upstream
    resolve = upstream.resolve_drive_item

    async def probe(service, *args, **kwargs):
        frame = s._invocation.get()
        read, patch = frame.plan
        assert (read.operation, patch.operation) == drive.OPERATIONS
        assert read.budget is not patch.budget
        stale = service.files()
        for internal in ('current', 'remaining'):
            with pytest.raises(a.AdmissionDenied):
                getattr(stale, internal)
        get = stale.get
        with pytest.raises(a.AdmissionDenied):
            stale.update
        with pytest.raises(a.AdmissionDenied):
            get(**{**drive.expected(frame.selected, read.operation), 'fileId': 'other'})
        result = await resolve(service, *args, **kwargs)
        assert frame.step is patch
        assert all((read.budget.operation_used, read.budget.executed, read.budget.sent, read.budget.wire_sent))
        assert not any((patch.budget.operation_used, patch.budget.executed, patch.budget.sent, patch.budget.wire_sent))
        with pytest.raises(a.AdmissionDenied):
            get(**drive.expected(frame.selected, read.operation))
        with pytest.raises(a.AdmissionDenied):
            stale.update
        with pytest.raises(a.AdmissionDenied):
            service.files().update(**{**drive.expected(frame.selected, patch.operation), 'fileId': 'target-other-id'})
        return result

    monkeypatch.setattr(upstream, 'resolve_drive_item', probe)
    with approval():
        assert 'Successfully updated file' in run()
    check_wire(wire, {'name': 'New name', 'description': ''})


def test_private_mcp_exact_inventory_and_actual_discovery(monkeypatch, wire):
    async def scenario():
        async with session(POLICY) as (rpc, _, _):
            listing = (await rpc('tools/list'))['result']['tools']
            assert [tool['name'] for tool in listing] == ['update_drive_file']
            assert listing[0]['inputSchema'] == drive.SCHEMA
            params = {'name': 'update_drive_file', 'arguments': ARGS}
            with monkeypatch.context() as m:
                forbid_build(m)
                for arguments in ({**ARGS, 'content': None}, {'file_id': ARGS['file_id']},
                                  {**ARGS, 'description': 42}):
                    rejected(await rpc('tools/call', {**params, 'arguments': arguments}))
                await rpc('tools/call', params, grants=['https://www.googleapis.com/auth/drive'],
                          expected_status=403)
            assert wire.calls == wire.connects == []
            result = await rpc('tools/call', params)
            assert not result['result'].get('isError'), result
            assert 'Successfully updated file' in str(result)

    asyncio.run(scenario())
    check_wire(wire, {'name': 'New name', 'description': ''})
