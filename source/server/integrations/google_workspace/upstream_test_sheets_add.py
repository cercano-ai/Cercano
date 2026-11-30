"""Pinned Sheets add-only through MCP, actual discovery and synthetic HTTPS."""
import asyncio
from contextlib import contextmanager
import http.client
import json

import pytest
from upstream_test_strict import admitted, sentinels, trap
from upstream_test_tasks_create_mcp import rejected, session
from upstream_test_drive_metadata import wire as https_wire
from cercano_google_strict import policy_sheets_add as sheets
from cercano_google_strict import private_admission as a
from cercano_google_strict import upstream_strict as s

POLICY = s.ToolSetPolicy((sheets.TOOL,))
SCOPE = 'https://www.googleapis.com/auth/spreadsheets'
ARGS = {'spreadsheet_id': 'offline-sheet_1', 'sheet_name': '  Résumé 📊  '}
URL = 'https://sheets.googleapis.com/v4/spreadsheets/offline-sheet_1:batchUpdate?alt=json'
BODY = {'requests': [{'addSheet': {'properties': {'title': ARGS['sheet_name']}}}]}


@pytest.fixture
def wire(https_wire):
    https_wire.outcomes[:] = [(200, b'{"replies":[{"addSheet":{"properties":{"sheetId":17}}}]}')]
    return https_wire


@contextmanager
def approval(grants=sheets.SCOPES, policy=POLICY):
    with admitted(scopes=grants) as request:
        token = s._policy.set(policy)
        try:
            yield request
        finally:
            s._policy.reset(token)


def run(arguments=ARGS):
    from gsheets.sheets_tools import create_sheet
    return asyncio.run(create_sheet(**arguments))


def forbid_build(monkeypatch):
    import auth.google_auth as ga
    monkeypatch.setattr(ga, 'build_google_service', trap)


def check_wire(wire):
    assert wire.connects == ['sheets.googleapis.com']
    [(method, uri, body, headers)] = wire.calls
    assert (method, uri, json.loads(body)) == ('POST', URL, BODY)
    assert headers['authorization'] == 'Bearer synthetic-test-token'


def test_mcp_exact_selection_schema_and_wire(monkeypatch, wire):
    assert POLICY.scopes == frozenset({SCOPE})
    async def scenario():
        async with session(POLICY) as (rpc, _, _):
            [tool] = (await rpc('tools/list'))['result']['tools']
            assert tool['name'] == 'create_sheet'
            schema = tool['inputSchema']
            assert schema == sheets.public_schema()
            assert set(schema['properties']) == set(schema['required']) == set(ARGS)
            assert schema['additionalProperties'] is False
            params = {'name': 'create_sheet', 'arguments': ARGS}
            with monkeypatch.context() as m:
                forbid_build(m)
                rejected(await rpc('tools/call', {**params, 'arguments': {**ARGS, 'insert_sheet_index': None}}))
                rejected(await rpc('tools/call', {**params, 'arguments': {'spreadsheet_id': ARGS['spreadsheet_id']}}))
                await rpc('tools/call', params, grants=[SCOPE + '.readonly'], expected_status=403)
            assert wire.connects == wire.calls == []
            result = await rpc('tools/call', params)
            assert not result['result'].get('isError'), result
            assert 'Successfully created sheet' in str(result)
    asyncio.run(scenario())
    check_wire(wire)


@pytest.mark.parametrize('arguments', [
    {}, {'spreadsheet_id': ARGS['spreadsheet_id']}, {'sheet_name': ARGS['sheet_name']},
    {**ARGS, 'spreadsheet_id': 'other/child'}, {**ARGS, 'spreadsheet_id': 42},
    *[{**ARGS, 'sheet_name': value} for value in (None, 42, '  ', 'x\n', '\ud800', 'x'*101)],
    *[{**ARGS, key: None} for key in ('source_sheet_name', 'destination_spreadsheet_id',
        'insert_sheet_index', 'service', 'user_google_email', 'body', 'mode', 'unknown')],
    {**ARGS, 'insert_sheet_index': 0}, {**ARGS, 'source_sheet_name': 'existing'},
])
def test_no_ignored_inputs_before_construction(monkeypatch, wire, arguments):
    forbid_build(monkeypatch)
    with approval(), pytest.raises(a.AdmissionDenied):
        run(arguments)
    assert wire.connects == wire.calls == []


@pytest.mark.parametrize('grants,policy', [
    (frozenset(), POLICY), (frozenset({SCOPE + '.readonly'}), POLICY),
    (frozenset({'https://www.googleapis.com/auth/drive'}), POLICY),
    (sheets.SCOPES, None), (sheets.SCOPES, s.ToolSetPolicy(('gsheets.sheets_tools.get_spreadsheet_info',))),
])
def test_no_authority_without_exact_grant_and_selection(monkeypatch, wire, grants, policy):
    forbid_build(monkeypatch)
    with approval(grants, policy), pytest.raises(a.AdmissionDenied):
        run()
    assert wire.connects == wire.calls == []


@pytest.mark.parametrize('mutation', ['method', 'id', 'query', 'body', 'duplicate-json', 'override'])
def test_wire_revalidates_discovery(monkeypatch, wire, mutation):
    from googleapiclient.http import HttpRequest
    execute = HttpRequest.execute

    def mutate(request, **kwargs):
        if mutation == 'method':
            request.method = 'GET'
        elif mutation == 'id':
            request.uri = request.uri.replace(ARGS['spreadsheet_id'], 'other')
        elif mutation == 'query':
            request.uri += '&fields=replies'
        elif mutation == 'body':
            request.body = '{"requests":[{"deleteSheet":{"sheetId":17}}]}'
        elif mutation == 'duplicate-json':
            request.body = '{"requests":[],' + json.dumps(BODY)[1:]
        else:
            request.headers['X-HTTP-Method-Override'] = 'DELETE'
        return execute(request, **kwargs)

    monkeypatch.setattr(HttpRequest, 'execute', mutate)
    with approval(), pytest.raises(a.AdmissionDenied):
        run()
    assert wire.connects == wire.calls == []


@pytest.mark.parametrize('event', ['expiry', 'inactive'])
def test_liveness_is_rechecked_after_connect(wire, event):
    with approval() as request:
        def invalidate():
            if event == 'expiry':
                request.owner.now = lambda: request.admission.token_expires_at
            else:
                request.active = False
        wire.on_connect = invalidate
        with pytest.raises(a.AdmissionDenied):
            run()
    assert wire.connects == ['sheets.googleapis.com']
    assert wire.calls == []


@pytest.mark.parametrize('outcome', [(401, b'{}'), (403, b'{}'), (302, b'{}'), (503, b'{}'),
    http.client.BadStatusLine('ambiguous response'), http.client.ResponseNotReady(),
    ConnectionResetError('ambiguous response')])
def test_no_replay_after_failed_or_ambiguous_write(monkeypatch, wire, outcome):
    from googleapiclient.http import HttpRequest
    execute = HttpRequest.execute
    attempts = []

    def record(request, **kwargs):
        frame = s._invocation.get()
        assert frame.step.operation == 'sheets.spreadsheets.batchUpdate'
        assert kwargs == {'num_retries': 0}
        assert s._execute_step.get() is frame.step
        attempts.append(frame.step.budget)
        try:
            execute(request, **kwargs)
        except Exception:
            # Even explicit replay inside the live execute context is denied.
            with pytest.raises(a.AdmissionDenied):
                execute(request, **kwargs)
            raise
        pytest.fail("expected discovery execution to fail")

    monkeypatch.setattr(HttpRequest, 'execute', record)
    wire.outcomes[:] = [outcome]
    with approval(), pytest.raises(Exception):
        run()
    [budget] = attempts
    assert budget.operation_used and budget.executed and budget.sent and budget.wire_sent
    check_wire(wire)


def test_malformed_success_is_not_replayed(wire):
    wire.outcomes[:] = [(200, b'not-json')]
    with approval(), pytest.raises(Exception):
        run()
    check_wire(wire)


def test_execute_handle_is_one_shot_and_revoked(monkeypatch, wire):
    from googleapiclient.http import HttpRequest
    upstream_execute = HttpRequest.execute
    to_thread = asyncio.to_thread
    retained = []
    calls = []

    def count_execute(request, **kwargs):
        calls.append(kwargs)
        return upstream_execute(request, **kwargs)

    async def probe(func, *args, **kwargs):
        if not getattr(func, '__qualname__', '').endswith('ExecuteOnly.execute'):
            return await to_thread(func, *args, **kwargs)
        retained.append(func)
        with pytest.raises(a.AdmissionDenied):
            await to_thread(func, num_retries=1)
        assert wire.connects == wire.calls == []
        result = await to_thread(func, *args, **kwargs)
        with pytest.raises(a.AdmissionDenied):
            await to_thread(func)
        return result

    monkeypatch.setattr(HttpRequest, 'execute', count_execute)
    monkeypatch.setattr(asyncio, 'to_thread', probe)
    with approval():
        assert 'Successfully created sheet' in run()
        [execute] = retained
        with pytest.raises(a.AdmissionDenied):
            execute()
    assert calls == [{'num_retries': 0}]
    check_wire(wire)
