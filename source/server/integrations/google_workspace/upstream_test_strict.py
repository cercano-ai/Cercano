"""Offline contract: actual pinned Tasks decorator, discovery, and transport."""
# Installed before any upstream imports, not after singleton initialization.
import sys
import os

guard_violations = []


def guard_denied(reason):
    # Remember attempts even when a dependency catches the audit exception.
    guard_violations.append(reason)
    raise AssertionError(reason)


def import_guard(event, args):
    if event == 'open' and ((isinstance(args[1], str) and any(c in args[1] for c in 'wax+'))
                            or isinstance(args[2], int) and args[2] & (os.O_WRONLY | os.O_RDWR | os.O_CREAT | os.O_TRUNC)):
        guard_denied('strict runtime filesystem write')
    if event in {'os.mkdir', 'os.remove', 'os.rename', 'os.rmdir'}:
        guard_denied('strict runtime filesystem mutation')
    if event.startswith(('socket.connect', 'socket.bind', 'socket.getaddrinfo', 'socket.sendto')):
        guard_denied('strict runtime network')

sys.addaudithook(import_guard)

import asyncio
from contextlib import contextmanager
import time

import pytest
import httplib2
from cercano_google_strict import private_admission as a
from cercano_google_strict import upstream_strict as s

SCOPE = 'https://www.googleapis.com/auth/tasks.readonly'


def trap(*args, **kwargs):
    raise AssertionError('forbidden upstream fallback')


@pytest.fixture(autouse=True)
def sentinels(monkeypatch):
    attempted = []
    def forbidden(*args, **kwargs):
        attempted.append(True)
        trap()
    import auth.google_auth as ga
    import auth.service_decorator as sd
    import auth.oauth21_session_store as store
    import google.auth
    import google.oauth2.credentials
    import google.oauth2.service_account
    import jwt
    for module, names in [(ga, ['start_auth_flow', 'get_credential_store',
                               'get_authenticated_google_service', '_find_any_credentials',
                               'check_client_secrets', '_acquire_http',
                               'save_credentials_to_session', 'get_oauth21_session_store']),
                          (sd, ['_get_auth_context', '_authenticate_service',
                                'get_authenticated_google_service_oauth21',
                                '_get_service_account_credentials', 'get_access_token']),
                          (store, ['get_oauth21_session_store', 'ensure_session_from_access_token']),
                          (google.auth, ['default']), (jwt, ['decode']),
                          (google.oauth2.credentials.Credentials, ['refresh']),
                          (google.oauth2.service_account.Credentials, ['refresh'])]:
        for name in names:
            monkeypatch.setattr(module, name, forbidden)
    yield
    assert attempted == [], 'caught forbidden auth/refresh/store fallback'
    assert guard_violations == [], 'caught forbidden filesystem/network attempt'


@contextmanager
def admitted(scopes=frozenset({SCOPE}), approve=True):
    now = int(time.time())
    owner = a._Owner(frozenset({SCOPE}))
    item = a.Admission('g', 'r', 'c', 'client', 'subject-123', 'test@example.invalid',
                       scopes, now, now + 20, now + 600)
    request = a._Request(item, 'synthetic-test-token', owner)
    context = a._context.set(request)
    approval = s._test_approval.set(s.TestApproval(
        'gtasks.tasks_tools.list_task_lists', 'tasks', 'v1', frozenset({SCOPE})) if approve else None)
    try:
        yield request
    finally:
        request.active = False
        a._context.reset(context)
        s._test_approval.reset(approval)


def tool():
    from gtasks.tasks_tools import list_task_lists
    return list_task_lists


def test_clean_bootstrap_import():
    from cercano_google_strict.workspace_app import create_private_workspace_app
    assert 'core.server' not in sys.modules
    app = create_private_workspace_app(fixture_policy())
    assert callable(app)
    assert 'core.server' not in sys.modules
    import auth.oauth21_session_store as store
    assert store._global_store is None


def test_real_service(monkeypatch):
    calls = []
    def network(self, uri, method='GET', body=None, headers=None, **kwargs):
        calls.append((uri, dict(headers)))
        assert uri.startswith('https://tasks.googleapis.com/tasks/v1/users/@me/lists')
        assert headers['authorization'] == 'Bearer synthetic-test-token'
        return httplib2.Response({'status': '200'}), b'{"items": []}'
    monkeypatch.setattr(httplib2.Http, 'request', network)
    with admitted():
        assert 'test@example.invalid' in asyncio.run(tool()())
    assert len(calls) == 1


@pytest.mark.parametrize('mode', ['missing', 'scopes', 'approval'])
def test_failclosed_no_service(monkeypatch, mode):
    import auth.google_auth as ga
    monkeypatch.setattr(ga, 'build_google_service', trap)
    fn = tool()
    with pytest.raises(a.AdmissionDenied):
        if mode == 'missing':
            asyncio.run(fn())
        else:
            with admitted(scopes=frozenset() if mode == 'scopes' else frozenset({SCOPE}),
                          approve=mode != 'approval'):
                asyncio.run(fn())


def test_401_no_refresh_retry(monkeypatch):
    calls = []
    def network(self, *args, **kwargs):
        calls.append(1)
        return httplib2.Response({'status': '401'}), b'{}'
    monkeypatch.setattr(httplib2.Http, 'request', network)
    with admitted():
        credentials = s.RequestCredentials()
        monkeypatch.setattr(credentials, 'refresh', trap)
        http = s.authorized_http(credentials)
        assert http.request(s.SAMPLE_URL)[0].status == 401
        assert credentials.subject == 'subject-123'
        assert credentials.scopes == frozenset({SCOPE})
        assert credentials.token is None
        for field in ('refresh_token', 'client_secret', 'token_uri'):
            assert not getattr(credentials, field, None)
    assert calls == [1]
    with pytest.raises(a.AdmissionDenied):
        credentials.apply({})


def test_expiry_cross_request_refresh():
    with admitted() as request:
        credentials = s.RequestCredentials()
        with pytest.raises(a.AdmissionDenied):
            credentials.refresh(None)
        request.owner.now = lambda: request.admission.token_expires_at - 30
        with pytest.raises(a.AdmissionDenied):
            credentials.apply({})
    with admitted():
        with pytest.raises(a.AdmissionDenied):
            credentials.apply({})


def test_http_startup_fenced(monkeypatch):
    import core.server as server
    monkeypatch.setattr(server, 'get_oauth_config', trap)
    monkeypatch.setattr(server, 'WorkspaceGoogleProvider', trap)
    with pytest.raises(a.AdmissionDenied):
        server.configure_server_for_http()


def test_multiple_services_rejected():
    from auth.service_decorator import require_multiple_services
    @require_multiple_services([])
    async def synthetic():
        trap()
    with admitted(), pytest.raises(a.AdmissionDenied):
        asyncio.run(synthetic())


@pytest.mark.parametrize('status', [401, 403])
def test_full_tool_401_fixed_copy(monkeypatch, status):
    from fastmcp.exceptions import ToolError
    calls = []
    def network(self, uri, method='GET', body=None, headers=None, **kwargs):
        calls.append(uri)
        return httplib2.Response({'status': str(status)}), b'{}'
    monkeypatch.setattr(httplib2.Http, 'request', network)
    monkeypatch.setattr(s.RequestCredentials, 'refresh', trap)
    with admitted(), pytest.raises(ToolError) as error:
        asyncio.run(tool()())
    assert str(error.value) == 'Strict-mode credential unavailable.'
    assert len(calls) == 1


@pytest.mark.parametrize('url', [
    'https://excluded.invalid/', 'https://tasks.googleapis.com/',
    'http://tasks.googleapis.com/tasks/v1/users/@me/lists',
    'https://evil@tasks.googleapis.com/tasks/v1/users/@me/lists',
    'https://tasks.googleapis.com:443/tasks/v1/users/@me/lists',
    'https://oauth2.googleapis.com/token', 'https://oauth2.googleapis.com/revoke',
    'https://tasks.googleapis.com/tasks/v1/users/@me/lists#fragment',
    'https://tasks.googleapis.com/tasks/v1/users/@me/lists?access_token=secret',
])
def test_destination_denied(monkeypatch, url):
    monkeypatch.setattr(httplib2.Http, 'request', trap)
    with admitted(), pytest.raises(a.AdmissionDenied):
        s.authorized_http(s.RequestCredentials()).request(url)


@pytest.mark.parametrize('status', [301, 302, 303, 307, 308])
def test_real_transport_does_not_follow_redirect(monkeypatch, status):
    calls = []
    def connection(self, conn, uri, method, body, headers):
        calls.append((uri, dict(headers)))
        return httplib2.Response({'status': str(status), 'location': 'https://excluded.invalid/'}), b''
    monkeypatch.setattr(httplib2.Http, '_conn_request', connection)
    with admitted():
        http = s.authorized_http(s.RequestCredentials())
        assert http.http.follow_redirects is False
        assert http.request(s.SAMPLE_URL)[0].status == status
    assert len(calls) == 1
    assert calls[0][1]['authorization'] == 'Bearer synthetic-test-token'


@pytest.mark.parametrize('method', ['POST', 'DELETE', 'PUT', 'HEAD'])
def test_wrong_method_rejected(monkeypatch, method):
    monkeypatch.setattr(httplib2.Http, 'request', trap)
    with admitted(), pytest.raises(a.AdmissionDenied):
        s.authorized_http(s.RequestCredentials()).request(s.SAMPLE_URL, method=method)


def test_paginated_discovery_request(monkeypatch):
    from urllib.parse import urlsplit, parse_qs
    calls = []
    def network(self, uri, method='GET', body=None, headers=None, **kwargs):
        calls.append(uri)
        assert parse_qs(urlsplit(uri).query) == {
            'maxResults': ['7'], 'pageToken': ['opaque/+='], 'alt': ['json']}
        return httplib2.Response({'status': '200'}), b'{"items": []}'
    monkeypatch.setattr(httplib2.Http, 'request', network)
    with admitted():
        asyncio.run(tool()(max_results=7, page_token='opaque/+='))
    assert len(calls) == 1


def test_unapproved_transport_denied(monkeypatch):
    monkeypatch.setattr(httplib2.Http, 'request', trap)
    with admitted(approve=False), pytest.raises(a.AdmissionDenied):
        s.authorized_http(s.RequestCredentials()).request(s.SAMPLE_URL)


def fixture_policy():
    # Explicit internal test capability, not a production tool approval.
    return s.ApprovedToolPolicy('gtasks.tasks_tools.list_task_lists', 'tasks', 'v1',
                                frozenset({SCOPE}))


@pytest.mark.parametrize('policy', [None, {}, frozenset(), 'tasks'])
def test_no_policy_no_app(policy):
    from cercano_google_strict.workspace_app import create_private_workspace_app
    with pytest.raises(a.AdmissionDenied):
        create_private_workspace_app(policy)


def test_policy_immutable_and_ceiling():
    from dataclasses import FrozenInstanceError
    with pytest.raises(FrozenInstanceError):
        fixture_policy().tool = 'other'
    with pytest.raises(a.AdmissionDenied):
        s.ApprovedToolPolicy('gtasks.tasks_tools.list_tasks', 'tasks', 'v1', frozenset({SCOPE}))
    with pytest.raises(a.AdmissionDenied):
        s.ApprovedToolPolicy('gtasks.tasks_tools.list_task_lists', 'tasks', 'v1', frozenset())


@pytest.mark.parametrize('resource_exit', ['success', '401', '403', '500', 'invalid-json', 'transport-error'])
def test_private_app_pipeline(monkeypatch, resource_exit):
    import base64
    import hashlib
    import json
    import httpx
    from cercano_google_strict.workspace_app import create_private_workspace_app
    calls, retained = [], []
    def network(self, uri, method='GET', body=None, headers=None, **kwargs):
        import contextvars
        retained.append((a._context.get(), s.RequestCredentials(), contextvars.copy_context()))
        calls.append(uri)
        assert headers['authorization'] == 'Bearer synthetic-test-token'
        if resource_exit == 'transport-error':
            raise OSError('synthetic transport failure')
        status = resource_exit if resource_exit in ('401', '403', '500') else '200'
        body = b'not-json' if resource_exit == 'invalid-json' else b'{"items": []}'
        return httplib2.Response({'status': status}), body
    monkeypatch.setattr(httplib2.Http, 'request', network)

    async def run():
        app = create_private_workspace_app(fixture_policy())
        owner = a._Owner(frozenset({SCOPE}))
        private = a.PrivateAdmissionMiddleware(app, _owner=owner)
        incoming, outgoing = asyncio.Queue(), asyncio.Queue()
        lifespan = asyncio.create_task(private({'type': 'lifespan'}, incoming.get, outgoing.put))
        await incoming.put({'type': 'lifespan.startup'})
        assert (await outgoing.get())['type'] == 'lifespan.startup.complete'
        try:
            async with httpx.AsyncClient(transport=httpx.ASGITransport(app=private),
                                        base_url='http://private.invalid') as client:
                async def rpc(method, params=None, *, verb='POST', raw=None, expected_status=200):
                    body = raw if raw is not None else json.dumps(dict(jsonrpc='2.0', id=1, method=method,
                                           params=params or {})).encode()
                    now = int(time.time())
                    record = dict(version=1, bearer_sha256=hashlib.sha256(b'synthetic-test-token').hexdigest(),
                        body_sha256=hashlib.sha256(body).hexdigest(), endpoint='http://private.invalid/mcp',
                        method=verb, target='/mcp', session=None,
                        protocol_headers={'mcp-protocol-version': None, 'content-type': 'application/json',
                                          'accept': 'application/json, text/event-stream'},
                        nonce=__import__('secrets').token_urlsafe(24), generation='g'*22,
                        credential_revision='r'*22, connection='c'*22, client_id='trusted-client',
                        subject='subject', email='test@example.invalid', granted_scopes=[SCOPE],
                        issued_at=now, accept_until=now+20, token_expires_at=now+600)
                    response = await client.request(verb, '/mcp', content=body, headers={
                        'authorization': 'Bearer synthetic-test-token', 'content-type': 'application/json',
                        'accept': 'application/json, text/event-stream',
                        'x-cercano-private-metadata': base64.b64encode(json.dumps(record).encode()).decode()})
                    assert response.status_code == expected_status, response.text
                    assert a._context.get(None) is None and s._policy.get() is None
                    if expected_status != 200:
                        return response
                    text = response.text
                    return json.loads(next(line[6:] for line in text.splitlines() if line.startswith('data: '))) if text.startswith('event:') else response.json()
                listing = await rpc('tools/list')
                assert [t['name'] for t in listing['result']['tools']] == ['list_task_lists']
                schema = listing['result']['tools'][0]['inputSchema']['properties']
                assert 'user_google_email' not in schema and 'service' not in schema
                await rpc('unused', verb='DELETE', raw=b'', expected_status=405)
                await rpc('unused', verb='GET', raw=b'', expected_status=405)
                await rpc('unused', raw=b'{', expected_status=400)
                unknown = await rpc('unsupported/method')
                assert 'error' in unknown
                invalid = await rpc('tools/call', {'name': 'list_task_lists',
                                                  'arguments': {'max_results': 'not-an-integer'}})
                assert 'error' in invalid or invalid['result'].get('isError')
                assert calls == []
                result = await rpc('tools/call', {'name': 'list_task_lists', 'arguments': {}})
                if resource_exit == 'success':
                    assert not result['result'].get('isError'), result
                    assert 'test@example.invalid' in str(result)
                else:
                    assert result['result'].get('isError'), result
                    if resource_exit in ('401', '403'):
                        assert 'Strict-mode credential unavailable.' in str(result)
                assert 'synthetic-test-token' not in str(result)
                for excluded in ('list_tasks', 'create_task', 'delete_task', 'list_drive_files', 'send_gmail_message'):
                    denied = await rpc('tools/call', {'name': excluded, 'arguments': {}})
                    assert 'error' in denied or denied['result'].get('isError')
                for injected in ({'service': 'injected'}, {'user_google_email': 'evil@example.invalid'},
                                 {'policy': {'tool': 'create_task'}}, {'approved_scopes': [SCOPE]}):
                    denied = await rpc('tools/call', {'name': 'list_task_lists', 'arguments': injected})
                    assert 'error' in denied or denied['result'].get('isError')
                for request, credentials, copied in retained:
                    assert not request.active and request.token == ""
                    with pytest.raises(a.AdmissionDenied):
                        copied.run(credentials.apply, {})
                async with httpx.AsyncClient(transport=httpx.ASGITransport(app=private), base_url='http://private.invalid') as stranger:
                    response = await stranger.post('/mcp', json={'policy': {'tool': 'create_task'}},
                        headers={'x-approved-scopes': SCOPE, 'x-trusted-policy': 'approved'})
                    assert response.status_code == 403
                for path in ('/auth', '/login', '/token', '/store', '/oauth2callback', '/.well-known/oauth-authorization-server'):
                    assert (await client.get(path)).status_code == 403
            # Check underlying resource app too: admission rejection alone isn't route absence.
            async with httpx.AsyncClient(transport=httpx.ASGITransport(app=app), base_url='http://private.invalid') as client:
                for path in ('/auth', '/login', '/token', '/store', '/oauth2callback', '/.well-known/oauth-authorization-server'):
                    assert (await client.get(path)).status_code == 404
        finally:
            await incoming.put({'type': 'lifespan.shutdown'})
            assert (await outgoing.get())['type'] == 'lifespan.shutdown.complete'
            await lifespan
            owner.close()
        assert s._policy.get() is None
    asyncio.run(run())
    assert len(calls) == 1


def test_policy_environment_cannot_bootstrap(monkeypatch):
    from cercano_google_strict.workspace_app import create_private_workspace_app
    for name in ('GOOGLE_SCOPES', 'WORKSPACE_MCP_SCOPES', 'CERCANO_APPROVED_TOOL_POLICY',
                 'CERCANO_GOOGLE_POLICY', 'GOOGLE_OAUTH_CLIENT_ID'):
        monkeypatch.setenv(name, 'gtasks.tasks_tools.list_task_lists ' + SCOPE)
    with pytest.raises(a.AdmissionDenied):
        create_private_workspace_app(None)


def test_route_mount_inventory_and_independent_apps():
    import inspect
    from cercano_google_strict.workspace_app import create_private_workspace_app
    first, second = (create_private_workspace_app(fixture_policy()) for _ in range(2))
    def underlying(app):
        return inspect.getclosurevars(app).nonlocals['app']
    assert underlying(first) is not underlying(second)
    def enumerate_routes(app, prefix=''):
        rows = []
        for route in app.routes:
            rows.append((type(route).__name__, prefix + route.path,
                         tuple(sorted(getattr(route, 'methods', None) or ()))))
            if getattr(route, 'routes', None):
                rows.extend(enumerate_routes(route, prefix + route.path))
        return rows
    inventory = enumerate_routes(underlying(first))
    assert inventory == [('Route', '/mcp', ('DELETE', 'POST'))], inventory
    assert enumerate_routes(underlying(second)) == inventory


@pytest.mark.parametrize('mode', ['failure', 'cancel'])
def test_wrapper_cleanup_failure_cancel_and_owner_context(monkeypatch, mode):
    import contextvars
    import auth.google_auth as ga
    closed, retained = [], []
    class Service:
        def close(self):
            closed.append(True)
    def build(service, version, credentials):
        retained.append((credentials, contextvars.copy_context()))
        return Service()
    monkeypatch.setattr(ga, 'build_google_service', build)
    async def body(service, user_google_email):
        if mode == 'failure':
            raise RuntimeError('synthetic tool failure')
        raise asyncio.CancelledError()
    body.__module__, body.__name__ = 'gtasks.tasks_tools', 'list_task_lists'
    wrapped = s.single_service(body, 'tasks', 'tasks_read', 'v1')
    async def execute():
        before = s._policy.get()
        with admitted() as request:
            with pytest.raises(RuntimeError if mode == 'failure' else asyncio.CancelledError):
                await wrapped()
            assert closed == [True]
            credentials, copied = retained[0]
            request.owner.close()
            with pytest.raises(a.AdmissionDenied):
                copied.run(credentials.apply, {})
        assert s._policy.get() is before
        with admitted():
            with pytest.raises(a.AdmissionDenied):
                credentials.apply({})
        with pytest.raises(a.AdmissionDenied):
            await asyncio.to_thread(copied.run, credentials.apply, {})
    asyncio.run(execute())


@pytest.mark.parametrize('mode', ['complete', 'failure', 'cancel', 'owner-close'])
def test_admission_cleanup_on_all_exits(monkeypatch, mode):
    import contextvars
    retained = []
    owner = a._Owner(frozenset({SCOPE}))
    meta = a.Admission('g'*22, 'r'*22, 'c'*22, 'client', 'subject',
                       'me@example.invalid', frozenset({SCOPE}), 1000, 1020, 1100)
    request = a._Request(meta, 'synthetic', owner)
    # Validation itself is covered by the signed-metadata HTTP pipeline above;
    # isolate middleware teardown after successful validation here.
    monkeypatch.setattr(a, '_validate', lambda *args: request)
    async def app(scope, receive, send):
        retained.append((s.RequestCredentials(), contextvars.copy_context()))
        assert a._context.get() is request
        if mode == 'failure':
            raise RuntimeError('synthetic ASGI failure')
        if mode == 'cancel':
            await asyncio.Future()
        if mode == 'owner-close':
            owner.close()
    async def receive():
        return {'type': 'http.request', 'body': b''}
    async def send(message):
        pass
    async def run():
        async def invoke():
            try:
                await a.PrivateAdmissionMiddleware(app, _owner=owner)(
                    {'type': 'http', 'headers': []}, receive, send)
            finally:
                assert a._context.get(None) is None
        task = asyncio.create_task(invoke())
        if mode == 'cancel':
            await asyncio.sleep(0)
            task.cancel()
        if mode in ('failure', 'cancel'):
            with pytest.raises(RuntimeError if mode == 'failure' else asyncio.CancelledError):
                await task
        else:
            await task
        assert retained and not request.active and request.token == ''
        credential, copied = retained[0]
        with pytest.raises(a.AdmissionDenied):
            copied.run(credential.apply, {})
        with admitted():
            with pytest.raises(a.AdmissionDenied):
                credential.apply({})
        owner.close()
    asyncio.run(run())


@pytest.mark.parametrize('mode', ['complete', 'failure', 'cancel'])
def test_factory_policy_restored_in_executing_task(mode):
    from cercano_google_strict.workspace_app import create_private_workspace_app
    policy = fixture_policy()
    app = create_private_workspace_app(policy)
    async def downstream(scope, receive, send):
        assert s._policy.get() is policy
        if mode == 'failure':
            raise RuntimeError('synthetic downstream failure')
        if mode == 'cancel':
            await asyncio.Future()
    # Unit seam: retain the real factory context wrapper, substitute downstream
    # only. Actual FastMCP lifespan is separately audited in the cold subprocess.
    index = app.__code__.co_freevars.index('app')
    app.__closure__[index].cell_contents = downstream
    async def run():
        async def invoke():
            try:
                await app({'type': 'lifespan'}, None, None)
            finally:
                assert s._policy.get() is None
        task = asyncio.create_task(invoke())
        if mode == 'cancel':
            await asyncio.sleep(0)
            task.cancel()
        if mode in ('failure', 'cancel'):
            with pytest.raises(RuntimeError if mode == 'failure' else asyncio.CancelledError):
                await task
        else:
            await task
    asyncio.run(run())
