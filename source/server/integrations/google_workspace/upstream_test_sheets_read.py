"""Actual pinned decorated tool, static discovery and synthetic final HTTPS."""
import asyncio
from contextlib import contextmanager
import json
import ssl
import threading
from urllib.parse import parse_qs, urlsplit

import pytest
from upstream_test_strict import admitted, trap
from upstream_test_tasks_create_mcp import rejected, session
from upstream_test_drive_metadata import wire as https_wire
from cercano_google_strict import policy_sheets_read as read
from cercano_google_strict import private_admission as a
from cercano_google_strict import upstream_strict as s

POLICY = s.ToolSetPolicy((read.TOOL,))
ARGS = {'spreadsheet_id': 'offline-sheet_1', 'range_name': "'O''Brien ! 月'!B2:D5"}
BASE = 'https://sheets.googleapis.com/v4/spreadsheets/offline-sheet_1'
VALUES_URL = BASE + '/values/%27O%27%27Brien%20%21%20%E6%9C%88%27%21B2%3AD5?alt=json'
MASK = 'sheets(properties(title),data(startRow,startColumn,rowData(values(effectiveValue(errorValue(type,message))))))'


def payload(values=None, **changes):
    result = {'range': ARGS['range_name'], 'majorDimension': 'ROWS', **changes}
    if values is not None:
        result['values'] = values
    return 200, json.dumps(result).encode()


def details(*, startRow=1, startColumn=1, title="O'Brien ! 月"):
    return 200, json.dumps({'sheets': [{'properties': {'title': title}, 'data': [{
        'startRow': startRow, 'startColumn': startColumn, 'rowData': [
            {'values': [{}, {'effectiveValue': {'errorValue': {
                'type': 'DIVIDE_BY_ZERO', 'message': 'Synthetic zero divisor'}}}]}]}]}]}).encode()


@pytest.fixture
def wire(https_wire):
    https_wire.outcomes[:] = [payload([['hello', 'world']])]
    return https_wire


@contextmanager
def approval(grants=read.SCOPES, policy=POLICY):
    with admitted(scopes=grants):
        token = s._policy.set(policy)
        try:
            yield
        finally:
            s._policy.reset(token)


async def call(args=ARGS):
    from gsheets.sheets_tools import read_sheet_values
    return await read_sheet_values(**args)


def run(args=ARGS):
    with approval():
        return asyncio.run(call(args))


def check_wire(wire, detail=False):
    first, *rest = wire.calls
    assert first[:3] == ('GET', VALUES_URL, None)
    assert len(rest) == int(detail)
    if detail:
        method, url, body, _ = rest[0]
        assert (method, url.split('?')[0], body) == ('GET', BASE, None)
        assert parse_qs(urlsplit(url).query) == {
            'ranges': ["'O''Brien ! 月'!B2:C2"], 'includeGridData': ['true'],
            'fields': [MASK], 'alt': ['json']}
    assert wire.connects == ['sheets.googleapis.com']
    for _, _, _, headers in wire.calls:
        assert headers['authorization'] == 'Bearer synthetic-test-token'
        assert headers['accept-encoding'] == 'identity'


@pytest.mark.parametrize('values', [None, [], [['hello', 'world']]])
def test_empty_and_normal(wire, values):
    wire.outcomes[:] = [payload(values)]
    result = run()
    assert ('No data found' if not values else 'hello\tworld') in result
    check_wire(wire)


def test_actual_error_diagnostics(wire):
    wire.outcomes[:] = [payload([['hello', '#DIV/0!']]), details()]
    result = run()
    assert "'O''Brien ! 月'!C2: DIVIDE_BY_ZERO — Synthetic zero divisor" in result
    check_wire(wire, detail=True)


@pytest.mark.parametrize('args', [
    {}, {'spreadsheet_id': ARGS['spreadsheet_id']}, {**ARGS, 'spreadsheet_id': 'a/b'},
    *({**ARGS, option: False} for option in ('include_formulas', 'include_notes',
      'include_validation', 'include_hyperlinks', 'include_smart_chips')),
    *({**ARGS, 'range_name': value} for value in (None, 'A1:B2', 'Data', 'Data!A1',
      'Data!A1:B', 'Data!B2:A1', 'Data!A1:A1001', 'Data!A1:BM65', 'Data!A1:BM1',
      'Data!A1:BM0', 'Data!A1:B2,Other!A1:B2', "'Bad''!Title'!A1:B2")),
])
def test_invalid_input_before_build(wire, monkeypatch, args):
    from upstream_test_sheets_add import forbid_build
    forbid_build(monkeypatch)
    with pytest.raises(a.AdmissionDenied):
        run(args)
    assert wire.calls == wire.connects == []


def test_literal_grant_and_explicit_approval(wire, monkeypatch):
    from upstream_test_sheets_add import forbid_build
    from gsheets.sheets_tools import create_sheet
    forbid_build(monkeypatch)
    with approval(grants=['https://www.googleapis.com/auth/spreadsheets']), pytest.raises(a.AdmissionDenied):
        asyncio.run(call())
    with approval(policy=s.ToolSetPolicy((s.sheets.TOOL,))), pytest.raises(a.AdmissionDenied):
        asyncio.run(call())
    assert wire.calls == wire.connects == []


@pytest.mark.parametrize('response', [
    payload([['#N/A']], range='Other!B2:D5'), payload([['#N/A']], majorDimension='COLUMNS'),
    payload([['#N/A', 1, 2, 3]]), payload([['#N/A']] * 5), payload([[{'formula': '=1'}]]),
    (200, b' ' * (read.RAW_LIMIT + 1)), payload([['x' * read.DECODED_TEXT_LIMIT]]),
    (200, b'{"range":0,"range":1}'), (200, b'{"x":1e999}'), (200, b'{"x":"\\ud800"}'),
    (302, b'{}'), (206, b'{}'),
])
def test_bad_values_never_enable_detail(wire, response):
    wire.outcomes[:] = [response]
    with pytest.raises(a.AdmissionDenied):
        run()
    check_wire(wire)


@pytest.mark.parametrize('response', [details(title='Other'), details(startColumn=2),
                                     (200, b' ' * (read.RAW_LIMIT + 1)), (307, b'{}')])
def test_swallowed_detail_denial_is_failure(wire, response):
    wire.outcomes[:] = [payload([['hello', '#DIV/0!']]), response]
    with pytest.raises(a.AdmissionDenied):
        run()
    check_wire(wire, detail=True)


def test_even_denial_after_completed_plan_is_failure(wire, monkeypatch):
    from gsheets import sheets_tools
    actual = sheets_tools._fetch_grid_metadata
    async def suppressed(service, *args, **kwargs):
        with pytest.raises(a.AdmissionDenied):
            service.spreadsheets().get()
        return await actual(service, *args, **kwargs)
    monkeypatch.setattr(sheets_tools, '_fetch_grid_metadata', suppressed)
    with pytest.raises(a.AdmissionDenied):
        run()
    check_wire(wire)


def test_detail_attempt_outside_original_blocked_before_send(wire, monkeypatch):
    from gsheets import sheets_tools
    monkeypatch.setattr(sheets_tools, '_a1_range_for_values', lambda *_: "'O''Brien ! 月'!B2:E2")
    wire.outcomes[:] = [payload([['hello', '#DIV/0!']])]
    with pytest.raises(a.AdmissionDenied):
        run()
    check_wire(wire)


def test_rendered_output_bound_after_escaping(wire):
    wire.outcomes[:] = [payload([['\\' * 50_000]])]
    with pytest.raises(a.AdmissionDenied):
        run()
    check_wire(wire)


@pytest.mark.parametrize('on_detail', [False, True])
@pytest.mark.parametrize('status,match', [(503, '503|Synthetic service failure'),
                                          (403, s.CREDENTIAL_UNAVAILABLE)])
def test_upstream_http_diagnostics_without_retry(wire, status, match, on_detail):
    from fastmcp.exceptions import ToolError
    failure = (status, json.dumps({'error': {'message': 'Synthetic service failure'}}).encode())
    wire.outcomes[:] = ([payload([['hello', '#DIV/0!']])] if on_detail else []) + [failure]
    with pytest.raises(ToolError, match=match):
        run()
    check_wire(wire, detail=on_detail)


def test_ssl_failure_no_retry(wire):
    wire.outcomes[:] = [ssl.SSLError('synthetic TLS failure')]
    with pytest.raises(Exception):
        run()
    check_wire(wire)


def test_cancel_between_connection_and_wire(wire):
    release = threading.Event()
    async def scenario():
        entered = asyncio.Event()
        loop = asyncio.get_running_loop()
        def on_connect():
            loop.call_soon_threadsafe(entered.set)
            assert release.wait(5)
        wire.on_connect = on_connect
        with approval():
            task = asyncio.create_task(call())
            try:
                await asyncio.wait_for(entered.wait(), 5)
                task.cancel()
                with pytest.raises(asyncio.CancelledError):
                    await task
            finally:
                release.set()
    asyncio.run(scenario())  # drains default executor before asserting
    assert wire.connects == ['sheets.googleapis.com'] and wire.calls == []


def test_private_mcp_only_explicit_opt_in(wire):
    from upstream_test_strict import fixture_policy

    async def scenario():
        async with session(fixture_policy()) as (rpc, _, _):
            assert [t['name'] for t in (await rpc('tools/list'))['result']['tools']] == ['list_task_lists']
            rejected(await rpc('tools/call', {'name': 'read_sheet_values', 'arguments': ARGS}))
        assert wire.calls == wire.connects == []
        async with session(s.ToolSetPolicy((s.sheets.TOOL,))) as (rpc, _, _):
            assert [t['name'] for t in (await rpc('tools/list'))['result']['tools']] == ['create_sheet']
        async with session(POLICY) as (rpc, _, _):
            [tool] = (await rpc('tools/list'))['result']['tools']
            assert tool['name'] == 'read_sheet_values'
            assert tool['inputSchema'] == read.public_schema()
            params = {'name': tool['name'], 'arguments': ARGS}
            rejected(await rpc('tools/call', {**params, 'arguments': {'spreadsheet_id': ARGS['spreadsheet_id']}}))
            await rpc('tools/call', params, grants=['https://www.googleapis.com/auth/spreadsheets'], expected_status=403)
            assert wire.calls == wire.connects == []
            result = await rpc('tools/call', params)
            assert not result['result'].get('isError') and 'hello' in str(result)
    asyncio.run(scenario())
    check_wire(wire)


def test_literal_error_like_text_without_error_value(wire):
    wire.outcomes[:] = [payload([['hello', '#DIV/0!']]), (200, json.dumps({
        'sheets': [{'properties': {'title': "O'Brien ! 月"}, 'data': [{
            'startRow': 1, 'startColumn': 1, 'rowData': [{'values': [{}, {}]}],
        }]}],
    }).encode())]
    result = run()
    assert 'hello\t#DIV/0!' in result
    assert 'Detailed cell errors' not in result
    check_wire(wire, detail=True)


@pytest.mark.parametrize('body', [b'{"sheets":', b'{"sheets":[{"properties":[]}]}'])
def test_malformed_detail_swallowed_upstream_is_still_denied(wire, caplog, body):
    wire.outcomes[:] = [payload([['hello', '#DIV/0!']]), (200, body)]
    with pytest.raises(a.AdmissionDenied):
        run()
    assert 'Failed fetching detailed error messages' in caplog.text
    check_wire(wire, detail=True)


def test_cancel_during_detail_response_worker_owns_close(wire, monkeypatch):
    import httplib2
    from auth import google_auth

    wire.outcomes[:] = [payload([['hello', '#DIV/0!']]), details()]
    parked, release = threading.Event(), threading.Event()
    worker_ids, service_closes, detail_reads = [], [], []
    connection = httplib2.SCHEME_TO_CONNECTION['https']
    getresponse = connection.getresponse
    build = google_auth.build_google_service

    def tracked_build(*args, **kwargs):
        service = build(*args, **kwargs)
        original = service.close

        def close():
            service_closes.append(threading.get_ident())
            return original()

        service.close = close
        return service

    def park_detail(conn):
        response = getresponse(conn)
        if len(wire.calls) == 2:
            original = response.read

            def track_read(*args):
                detail_reads.append(args)
                return original(*args)

            response.read = track_read
            worker_ids.append(threading.get_ident())
            parked.set()
            assert release.wait(5)
        return response

    monkeypatch.setattr(google_auth, 'build_google_service', tracked_build)
    monkeypatch.setattr(connection, 'getresponse', park_detail)

    async def scenario():
        task = asyncio.create_task(call())
        try:
            assert await asyncio.to_thread(parked.wait, 5)
            assert service_closes == []
            task.cancel()
            with pytest.raises(asyncio.CancelledError):
                await task
            assert service_closes == []  # caller returned; worker is still parked
        finally:
            release.set()

    caller = threading.get_ident()
    with approval():
        asyncio.run(scenario())  # wait for the released executor worker
    assert len(worker_ids) == 1 and worker_ids[0] != caller
    assert service_closes == worker_ids
    assert detail_reads == []
    check_wire(wire, detail=True)
