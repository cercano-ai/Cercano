"""Fresh draft through actual pinned discovery and synthetic HTTPS only."""
import asyncio
import base64
from contextlib import contextmanager
from email import policy
from email.parser import BytesParser
import http.client
import json
import threading
import traceback

import httplib2
import pytest
from googleapiclient.http import HttpRequest
from upstream_test_strict import admitted, trap
from upstream_test_tasks_create_mcp import rejected, session
from upstream_test_drive_metadata import wire as https_wire
from cercano_google_strict import policy_gmail_draft as draft
from cercano_google_strict import private_admission as a
from cercano_google_strict import upstream_strict as s

POLICY = s.ToolSetPolicy((draft.TOOL,))
ARGS = dict(subject='Résumé 📎', body='Hello <world> & café\nAnother line', include_signature=False)
SCOPE = 'https://www.googleapis.com/auth/gmail.compose'
URL = 'https://gmail.googleapis.com/gmail/v1/users/me/drafts?alt=json'
CLOSE_DETAIL = 'synthetic-private-close-detail'
LOSS_DETAIL = 'synthetic-private-dispatched-loss'


@pytest.fixture
def wire(https_wire):
    https_wire.outcomes[:] = [(200, b'{"id":"draft-offline","message":{"id":"synthetic"}}')]
    return https_wire


@contextmanager
def approval(grants=draft.SCOPES, policy=POLICY):
    with admitted(scopes=grants) as request:
        token = s._policy.set(policy)
        try:
            yield request
        finally:
            s._policy.reset(token)


@contextmanager
def denied():
    with pytest.raises(a.AdmissionDenied):
        yield


def run(arguments=ARGS):
    from gmail.gmail_tools import draft_gmail_message
    return asyncio.run(draft_gmail_message(**arguments))


def forbid_build(monkeypatch):
    import auth.google_auth as ga
    monkeypatch.setattr(ga, 'build_google_service', trap)


def check_wire(wire, subject=ARGS['subject'], text=ARGS['body']):
    assert wire.connects == ['gmail.googleapis.com']
    [(method, url, payload, headers)] = wire.calls
    assert (method, url) == ('POST', URL)
    assert headers['authorization'] == 'Bearer synthetic-test-token'
    assert headers['content-type'] == 'application/json'
    body = json.loads(payload)
    assert set(body) == {'message'} and set(body['message']) == {'raw'}
    mime = BytesParser(policy=policy.default).parsebytes(base64.urlsafe_b64decode(body['message']['raw']))
    assert {k.lower() for k in mime.keys()} == {'subject', 'from', 'mime-version', 'content-type'}
    assert str(mime['From']) == 'test@example.invalid'
    assert str(mime['Subject']) == subject
    assert mime.get_content_type() == 'multipart/alternative'
    plain, html = mime.iter_parts()
    assert plain.get_content_type() == 'text/plain' and html.get_content_type() == 'text/html'
    assert plain.get_content().replace('\r\n', '\n').replace('\r', '\n') == text.replace('\r\n', '\n').replace('\r', '\n')
    if text == ARGS['body']:
        assert html.get_content() == '<div dir="ltr"><div>Hello &lt;world&gt; &amp; café</div><div>Another line</div></div>'


def test_mcp_schema_real_discovery_kwargs_and_wire(monkeypatch, wire):
    from googleapiclient import discovery_cache
    get_static = discovery_cache.get_static_doc
    execute = HttpRequest.execute
    validate = draft.validate_call
    events = []

    def static(service, version):
        document = get_static(service, version)
        assert json.loads(document)['resources']['users']['resources']['drafts']['methods']['create']['id'] == draft.OPERATION
        events.append((service, version))
        return document

    def validate_record(selected, operation, kwargs, *, service, version):
        assert (operation, service, version, kwargs.keys(), kwargs['userId']) == (
            'gmail.users.drafts.create', 'gmail', 'v1', {'userId', 'body'}, 'me')
        events.append(('validated', kwargs['body']))
        return validate(selected, operation, kwargs, service=service, version=version)

    def execute_record(request, **kwargs):
        assert request.methodId == 'gmail.users.drafts.create'
        assert (request.uri, request.method, kwargs) == (URL, 'POST', {'num_retries': 0})
        events.append(('executed', json.loads(request.body)))
        return execute(request, **kwargs)

    monkeypatch.setattr(discovery_cache, 'get_static_doc', static)
    monkeypatch.setattr(draft, 'validate_call', validate_record)
    monkeypatch.setattr(HttpRequest, 'execute', execute_record)

    async def scenario():
        async with session(POLICY) as (rpc, *_):
            [tool] = (await rpc('tools/list'))['result']['tools']
            assert tool['name'] == 'draft_gmail_message'
            schema = tool['inputSchema']
            assert schema == draft.public_schema()
            assert set(schema['properties']) == set(schema['required']) == set(ARGS)
            assert schema['properties']['include_signature'] == {'type': 'boolean', 'const': False}
            assert schema['additionalProperties'] is False
            params = {'name': tool['name'], 'arguments': ARGS}
            with monkeypatch.context() as m:
                forbid_build(m)
                rejected(await rpc('tools/call', {**params, 'arguments': {**ARGS, 'to': None}}))
                rejected(await rpc('tools/call', {**params, 'arguments': {**ARGS, 'include_signature': 0}}))
                await rpc('tools/call', params, grants=[SCOPE + '.readonly'], expected_status=403)
            assert wire.connects == wire.calls == []
            result = await rpc('tools/call', params)
            assert not result['result'].get('isError'), result
            assert 'draft-offline' in str(result)
    assert POLICY.scopes == {SCOPE}
    asyncio.run(scenario())
    assert [event[0] for event in events] == ['gmail', 'validated', 'executed']
    assert events[1][1] == events[2][1] == json.loads(wire.calls[0][2])
    check_wire(wire)


@pytest.mark.parametrize('body', ['', 'a\r\nb\rc\nd\n', '你好世界' * 512, '<b>plaintext</b>', '  \t a '])
def test_body_variants(wire, body):
    with approval():
        assert 'draft-offline' in run({**ARGS, 'body': body})
    check_wire(wire, text=body)


@pytest.mark.parametrize('arguments', [
    *[{k: v for k, v in ARGS.items() if k != name} for name in ARGS],
    *[{**ARGS, k: None} for k in ('to', 'cc', 'bcc', 'attachments', 'thread_id', 'in_reply_to', 'references',
        'quote_original', 'reply_all', 'forward_message_id', 'include_forwarded_attachments', 'priority',
        'direction', 'from_name', 'from_email', 'user_google_email', 'body_format', 'service', 'unknown')],
    *[{**ARGS, 'include_signature': x} for x in (True, 0, 'false', None)],
    *[{**ARGS, 'subject': x} for x in (' ', 'trim ', 'x\nBcc: x', '\ud800', None, 'x'*257)],
    *[{**ARGS, 'body': x} for x in ('\x00', '\ud800', None, 'x'*2049)],
])
def test_reject_before_build(monkeypatch, wire, arguments):
    forbid_build(monkeypatch)
    with approval(), denied():
        run(arguments)
    assert wire.connects == wire.calls == []


@pytest.mark.parametrize('grants,policy', [((), POLICY), ({'gmail.compose'}, POLICY),
    ({'https://mail.google.com/'}, POLICY), ({'https://www.googleapis.com/auth/gmail.modify'}, POLICY),
    ({SCOPE}, None), ({SCOPE}, s.ToolSetPolicy(('gmail.gmail_tools.search_gmail_messages',)))])
def test_exact_approved_and_granted(monkeypatch, wire, grants, policy):
    forbid_build(monkeypatch)
    with approval(frozenset(grants), policy), denied():
        run()
    assert wire.connects == wire.calls == []


@pytest.mark.parametrize('mutation', ['recipient', 'alias', 'subject', 'reply', 'attachment', 'plain', 'html',
                                     'nested_thread', 'outer_thread', 'base64', 'userId', 'extra_kwarg', 'send'])
def test_discovery_boundary_rejects_mime_or_operation_mutation(monkeypatch, wire, mutation):
    from gmail import gmail_tools
    original = gmail_tools._build_web_compose_raw
    original_facade = s._CreateService.__getattr__
    validate = draft.validate_call

    def altered(*args, **kwargs):
        raw = original(*args, **kwargs)
        data = base64.urlsafe_b64decode(raw)
        edits = {'recipient': (b'Subject:', b'To: x@example.invalid\r\nSubject:'),
                 'alias': (b'test@example.invalid', b'spoof@example.invalid'),
                 'subject': (b'Subject:', b'Subject: Wrong\r\nX-Original:'),
                 'reply': (b'Subject:', b'In-Reply-To: <msg@example.invalid>\r\nSubject:'),
                 'attachment': (b'Content-Type: text/plain', b'Content-Disposition: attachment; filename=x\r\nContent-Type: text/plain'),
                 'plain': (b'\r\n\r\nHello', b'\r\n\r\nOther'), 'html': (b'&lt;', b'&gt;')}
        if mutation in edits:
            old, new = edits[mutation]
            assert old in data
            return base64.urlsafe_b64encode(data.replace(old, new, 1)).decode()
        return '+' + raw if mutation == 'base64' else raw

    def validate_mutated(selected, operation, kwargs, **binding):
        kwargs = dict(kwargs)
        if mutation == 'nested_thread':
            kwargs['body']['message']['threadId'] = 'forbidden'
        if mutation == 'outer_thread':
            kwargs['body']['threadId'] = 'forbidden'
        if mutation == 'userId':
            kwargs['userId'] = 'other'
        if mutation == 'extra_kwarg':
            kwargs['fields'] = 'id'
        return validate(selected, operation, kwargs, **binding)

    def wrong_collection(service, name):
        users = original_facade(service, name)
        def send():
            return users().messages().send
        return send if mutation == 'send' and name == 'users' else users

    monkeypatch.setattr(gmail_tools, '_build_web_compose_raw', altered)
    monkeypatch.setattr(s._CreateService, '__getattr__', wrong_collection)
    monkeypatch.setattr(draft, 'validate_call', validate_mutated)
    monkeypatch.setattr(HttpRequest, 'execute', trap)
    with approval(), denied():
        run()
    assert wire.connects == wire.calls == []


@pytest.mark.parametrize('mutation', ['get', 'send', 'settings', 'upload', 'other_user', 'query', 'host',
                                      'wire_raw', 'duplicate_json', 'override', 'wrong_step', 'wrong_request', 'inactive'])
def test_wire_revalidation(monkeypatch, wire, mutation):
    execute = HttpRequest.execute

    def alter(request, **kwargs):
        token = None
        var = None
        if mutation == 'get':
            request.method = 'GET'
        elif mutation == 'send':
            request.uri = URL.replace('/drafts?', '/drafts/send?')
        elif mutation == 'settings':
            request.uri = URL.replace('/drafts?', '/settings/sendAs?')
        elif mutation == 'upload':
            request.uri = URL.replace('/gmail/v1/', '/upload/gmail/v1/')
        elif mutation == 'other_user':
            request.uri = URL.replace('/me/', '/other/')
        elif mutation == 'query':
            request.uri += '&fields=id'
        elif mutation == 'host':
            request.uri = request.uri.replace('gmail.googleapis.com', 'other.invalid')
        elif mutation == 'wire_raw':
            # Same semantics but a different MIME boundary: must bind exact raw.
            offered = json.loads(request.body)['message']['raw']
            data = base64.urlsafe_b64decode(offered)
            mime = BytesParser(policy=policy.default).parsebytes(data)
            boundary = mime.get_boundary().encode()
            changed = boundary[:-1] + (b'0' if boundary[-1:] != b'0' else b'1')
            request.body = json.dumps({'message': {'raw': base64.urlsafe_b64encode(data.replace(boundary, changed)).decode()}})
        elif mutation == 'duplicate_json':
            request.body = '{"message":{},' + request.body[1:]
        elif mutation == 'override':
            request.headers['X-HTTP-Method-Override'] = 'DELETE'
        elif mutation == 'wrong_step':
            var, token = s._execute_step, s._execute_step.set(None)
        elif mutation == 'wrong_request':
            current = a._current()
            var = a._context
            token = var.set(a._Request(current.admission, 'other-token', current.owner))
        elif mutation == 'inactive':
            a._current().active = False
        try:
            return execute(request, **kwargs)
        finally:
            if var is not None:
                var.reset(token)

    monkeypatch.setattr(HttpRequest, 'execute', alter)
    with approval(), denied():
        run()
    assert wire.connects == wire.calls == []


@pytest.mark.parametrize('event', ['expiry', 'inactive'])
def test_liveness_after_connect(wire, event):
    with approval() as request:
        def invalidate():
            if event == 'expiry':
                request.owner.now = lambda: request.admission.token_expires_at
            else:
                request.active = False
        wire.on_connect = invalidate
        with pytest.raises(a.AdmissionDenied):
            run()
    assert wire.connects == ['gmail.googleapis.com'] and wire.calls == []


@pytest.mark.parametrize('outcome', [(401, b'{}'), (403, b'{}'), (302, b'{}'), (503, b'{}'),
    (200, b'not-json'), http.client.BadStatusLine('lost response'), http.client.ResponseNotReady(),
    ConnectionResetError('lost response')])
def test_failed_or_ambiguous_write_has_one_attempt(monkeypatch, wire, outcome):
    execute = HttpRequest.execute
    budgets = []

    def record(request, **kwargs):
        frame = s._invocation.get()
        assert frame.step.operation == 'gmail.users.drafts.create'
        assert s._execute_step.get() is frame.step
        assert kwargs == {'num_retries': 0}
        budgets.append(frame.step.budget)
        try:
            return execute(request, **kwargs)
        except Exception:
            with pytest.raises(a.AdmissionDenied):
                execute(request, **kwargs)
            raise
    monkeypatch.setattr(HttpRequest, 'execute', record)
    monkeypatch.setattr(s.RequestCredentials, 'refresh', trap)
    wire.outcomes[:] = [outcome]
    with approval(), pytest.raises(Exception) as failed:
        run()
    assert not isinstance(failed.value, AssertionError)
    [budget] = budgets
    assert budget.sent and budget.wire_sent and budget.executed
    check_wire(wire)


def test_facade_still_rejects_nonzero_retry(monkeypatch, wire):
    import asyncio
    from gmail import gmail_tools
    original = asyncio.to_thread

    async def retry(func, *args, **kwargs):
        assert not args and kwargs == {'num_retries': 0}
        return await original(func, num_retries=1)
    monkeypatch.setattr(gmail_tools.asyncio, 'to_thread', retry)
    monkeypatch.setattr(HttpRequest, 'execute', trap)
    with approval(), denied():
        run()
    assert wire.connects == wire.calls == []


@pytest.fixture
def lifecycle(monkeypatch, wire):
    """Observe the actual pool and fake socket without changing their ordering."""
    events, connections, pools, frames = [], [], [], []
    wire.on_response = lambda: None
    http_request, http_close = httplib2.Http.request, httplib2.Http.close
    base = httplib2.SCHEME_TO_CONNECTION['https']

    def record(name):
        events.append((name, threading.get_ident()))

    def request(self, *args, **kwargs):
        pools.append(self)
        frames.append(s._invocation.get())
        record('pool-enter')
        try:
            return http_request(self, *args, **kwargs)
        except a.AdmissionDenied:
            record('denied')
            raise
        finally:
            record('pool-exit')

    def close(self):
        record('pool-close')
        http_close(self)
        if getattr(wire, "close_raises", False):
            raise RuntimeError(CLOSE_DETAIL)

    class Connection(base):
        def connect(self):
            connections.append(self)
            record('connect-enter')
            super().connect()
            record('connected')

        def request(self, *args):
            record('POST')
            super().request(*args)

        def getresponse(self):
            record('response-enter')
            wire.on_response()
            record('response-resumed')
            return super().getresponse()

        def close(self):
            record('conn-close-live' if self.sock is not None else 'conn-close-empty')
            super().close()

    monkeypatch.setattr(httplib2.Http, 'request', request)
    monkeypatch.setattr(httplib2.Http, 'close', close)
    monkeypatch.setitem(httplib2.SCHEME_TO_CONNECTION, 'https', Connection)
    return events, connections, pools, frames, record


@pytest.mark.parametrize('close_raises', [False, True], ids=['close-ok', 'close-raises'])
@pytest.mark.parametrize('phase', ['before-execute', 'connect', 'response'])
def test_cancel_worker_owns_cleanup(wire, lifecycle, monkeypatch, caplog, capsys, phase, close_raises):
    from gmail.gmail_tools import draft_gmail_message
    events, connections, pools, frames, record = lifecycle
    release = threading.Event()
    wire.close_raises = close_raises
    loop_thread = threading.get_ident()
    worker_failures = []
    to_thread = asyncio.to_thread

    def observe_execute(func, *args, **kwargs):
        def observe():
            try:
                return func(*args, **kwargs)
            except BaseException as exc:
                worker_failures.append(exc)
                raise
        return to_thread(observe)

    async def cancel():
        loop = asyncio.get_running_loop()
        entered = asyncio.Event()

        def parked():
            loop.call_soon_threadsafe(entered.set)
            if not release.wait(5):
                record('gate-timeout')
                raise AssertionError('event loop did not release connection gate')

        if phase == 'before-execute':
            def delayed_execute(func, *args, **kwargs):
                def delayed():
                    frames.append(s._invocation.get())
                    record('worker-parked')
                    parked()
                    try:
                        func(*args, **kwargs)
                    except a.AdmissionDenied:
                        record('denied')
                    else:
                        raise AssertionError('inactive worker executed')
                return to_thread(delayed)

            monkeypatch.setattr(asyncio, 'to_thread', delayed_execute)
        else:
            monkeypatch.setattr(asyncio, 'to_thread', observe_execute)
            if phase == 'connect':
                wire.on_connect = parked
            else:
                wire.on_response = parked
        task = asyncio.create_task(draft_gmail_message(**ARGS))
        try:
            await asyncio.wait_for(entered.wait(), 3)
            task.cancel()
            with pytest.raises(asyncio.CancelledError) as cancelled:
                await asyncio.wait_for(task, 3)
            assert CLOSE_DETAIL not in ''.join(traceback.format_exception(cancelled.value))
            assert not frames[0].active
            record('cancel-observed')
        finally:
            release.set()

    with approval():
        asyncio.run(cancel())  # join the executor only after releasing the gate
    output = capsys.readouterr()
    assert all(CLOSE_DETAIL not in text for text in (caplog.text, output.out, output.err))
    print(f'lifecycle (loop thread {loop_thread}): {events}')
    worker = events[0][1]
    assert worker != loop_thread
    if phase == 'before-execute':
        assert wire.calls == wire.connects == connections == pools == []
        assert events == [('worker-parked', worker), ('pool-close', loop_thread),
                          ('cancel-observed', loop_thread), ('denied', worker)]
        return

    [failure] = worker_failures
    assert type(failure) is a.AdmissionDenied
    assert CLOSE_DETAIL not in ''.join(traceback.format_exception(failure))
    before = ['pool-enter', 'connect-enter']
    after = ['denied', 'pool-exit', 'pool-close', 'conn-close-live']
    if phase == 'connect':
        assert wire.calls == []
        after.insert(0, 'connected')
    else:
        check_wire(wire)  # The POST had started before cancellation; never replay it.
        before += ['connected', 'POST', 'response-enter']
        after[0] = 'response-resumed'
    assert wire.connects == ['gmail.googleapis.com']
    assert events == [(name, worker) for name in before] + [
        ('cancel-observed', loop_thread)] + [(name, worker) for name in after]
    [conn], [pool] = connections, pools
    assert conn.sock is None and pool.connections == {}


@pytest.mark.parametrize('lost', [True, False], ids=['post-dispatch-loss', 'success'])
def test_worker_close_raises_fails_closed(wire, lifecycle, monkeypatch, caplog, capsys, lost):
    events, connections, pools, frames, _ = lifecycle
    wire.close_raises = True
    primary = http.client.BadStatusLine(LOSS_DETAIL)
    if lost:
        wire.outcomes[:] = [primary]
    worker_failures = []
    to_thread = asyncio.to_thread

    def inspect_worker(func, *args, **kwargs):
        def observe():
            try:
                return func(*args, **kwargs)
            except BaseException as exc:
                worker_failures.append(exc)
                raise
        return to_thread(observe)

    monkeypatch.setattr(asyncio, 'to_thread', inspect_worker)

    async def scenario():
        async with session(POLICY) as (rpc, *_):
            return await rpc('tools/call', {'name': 'draft_gmail_message', 'arguments': ARGS})

    result = asyncio.run(scenario())
    rejected(result)
    check_wire(wire)
    [conn], [pool] = connections, pools
    assert conn.sock is None and pool.connections == {}
    assert not frames[0].active
    worker = events[0][1]
    assert worker != threading.get_ident()
    assert events == [(name, worker) for name in (
        'pool-enter', 'connect-enter', 'connected', 'POST', 'response-enter', 'response-resumed',
        'pool-exit', 'pool-close', 'conn-close-live')]
    [failure] = worker_failures
    output = capsys.readouterr()
    print('observed worker error type:', type(failure).__name__,
          'primary preserved:', failure is primary,
          'close detail visible to MCP:', CLOSE_DETAIL in str(result))
    if lost:
        assert failure is primary
    else:
        assert type(failure) is a.AdmissionDenied
    trace = ''.join(traceback.format_exception(failure))
    assert CLOSE_DETAIL not in trace
    for public in (str(result), caplog.text, output.out, output.err):
        assert CLOSE_DETAIL not in public and LOSS_DETAIL not in public
        assert 'draft-offline' not in public
