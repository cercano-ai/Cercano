"""Offline contract: actual pinned Tasks decorator, discovery, and transport."""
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
            monkeypatch.setattr(module, name, trap)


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
