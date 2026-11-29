"""Strict desired contract, NOT upstream compatibility tests; failures are intentional evidence.
All values are synthetic. userinfo is identity-only, not an attestation protocol.
"""
import asyncio
from types import SimpleNamespace as NS
from unittest.mock import AsyncMock

import pytest
from google.oauth2.credentials import Credentials
import auth.external_oauth_provider as ep
import auth.google_auth as ga
import auth.oauth21_session_store as ss
import auth.service_decorator as sd

EMAIL = "contract@example.test"
# Mock labels, not configured Google permissions or an approved tool inventory.
REQUIRED = ["openid", "contract.required"]
TOKEN = "ya29.synthetic-contract-only"
IDENTITY = {"email": EMAIL, "id": "synthetic-subject"}


@pytest.fixture
def provider(monkeypatch):
    monkeypatch.setenv("MCP_ENABLE_OAUTH21", "true")
    monkeypatch.setenv("EXTERNAL_OAUTH21_PROVIDER", "true")
    ep.get_session_time.cache_clear()
    p = ep.ExternalOAuthProvider(client_id="synthetic-client", client_secret="synthetic-not-a-real-secret",
                                required_scopes=REQUIRED,
                                base_url="https://workspace.example.test",
                                resource_server_url="https://workspace.example.test")
    monkeypatch.setattr(ep.time, "time", lambda: 1000)
    yield p
    p.close()
    ep.get_session_time.cache_clear()


def verify(p):
    return asyncio.run(p.verify_token(TOKEN))


@pytest.mark.parametrize("grants", [None, "openid"], ids=["missing", "partial"])
def test_actual_grants_required(provider, monkeypatch, grants):
    info = dict(IDENTITY)
    if grants is not None:
        info["scope"] = grants
    monkeypatch.setattr(ga, "get_user_info", lambda *a, **k: info)
    result = verify(provider)
    assert result is None, "identity-only/partial grants accepted with configured scopes: %s" % result.scopes


@pytest.mark.parametrize("expiry", [None, 999, 1005], ids=["missing", "expired", "short"])
def test_authoritative_expiry_required(provider, monkeypatch, expiry):
    monkeypatch.setattr(ep.time, "time", lambda: 1000)
    info = dict(IDENTITY, scope=" ".join(REQUIRED))
    if expiry is not None:
        info["expires_at"] = expiry
    monkeypatch.setattr(ga, "get_user_info", lambda *a, **k: info)
    result = verify(provider)
    # Arbitrary userinfo fields are not an approved expiry attestation. With no
    # authoritative validation result, strict mode must reject all three cases.
    assert result is None, \
        "missing/expired/short expiry replaced by synthetic expiry %s" % result.expires_at


def test_cache_must_not_slide_absolute_expiry(provider, monkeypatch):
    now = [1000]
    calls = []
    monkeypatch.setattr(ep.time, "time", lambda: now[0])
    monkeypatch.setattr(ep.time, "monotonic", lambda: now[0])
    def identity(*a, **k):
        calls.append(1)
        return dict(IDENTITY)
    monkeypatch.setattr(ga, "get_user_info", identity)
    provider._token_validation_cache_ttl = 60
    async def scenario():
        first = await provider.verify_token(TOKEN)
        now[0] += 10
        second = await provider.verify_token(TOKEN)
        return first, second
    first, second = asyncio.run(scenario())
    assert len(calls) == 1, "fixture did not exercise identity cache"
    assert second is None or second.expires_at <= first.expires_at, \
        "cache extended expiry from %s to %s without revalidation" % (first.expires_at, second.expires_at)


def test_non_access_token_must_not_delegate_to_jwt(provider, monkeypatch):
    parent = AsyncMock(return_value=None)
    monkeypatch.setattr(ep.GoogleProvider, "verify_token", parent)
    assert asyncio.run(provider.verify_token("synthetic.id.token")) is None
    assert parent.await_count == 0, "non-access-token reached inherited JWT verifier"


def test_identity_failure_rejected(provider, monkeypatch):
    monkeypatch.setattr(ga, "get_user_info", lambda *a, **k: {})
    assert verify(provider) is None


def test_closed_provider_rejects(provider, monkeypatch):
    monkeypatch.setattr(ga, "get_user_info", lambda *a, **k: dict(IDENTITY))
    provider.close()
    assert verify(provider) is None


@pytest.fixture
def external(monkeypatch):
    monkeypatch.setattr(ss, "is_external_oauth21_provider", lambda: True)
    monkeypatch.setattr(ss, "_resolve_client_credentials", lambda: ("synthetic-client", None))
    def forbidden(*a, **k):
        pytest.fail("external raw-token conversion touched session storage")
    monkeypatch.setattr(ss, "get_oauth21_session_store", forbidden)
    return NS(token=TOKEN, expires_at=1005, scopes=REQUIRED, claims={"email": EMAIL})


def test_raw_external_credentials_nonrefreshable_no_store(external, monkeypatch):
    monkeypatch.setattr(ss, "_auth_provider", NS())
    credentials = asyncio.run(ss.ensure_session_from_access_token(external, EMAIL))
    assert credentials.token == TOKEN
    assert credentials.refresh_token is None
    assert int(credentials.expiry.replace(tzinfo=ss.timezone.utc).timestamp()) == 1005


def test_external_must_not_recover_proxy_refresh_credentials(external, monkeypatch):
    # Real upstream recovery chain, only I/O edges replaced with in-memory mocks.
    mapping = AsyncMock()
    mapping.get.return_value = NS(upstream_token_id="synthetic-key")
    tokens = AsyncMock()
    tokens.get.return_value = NS(access_token="synthetic-proxy-access",
                                refresh_token="synthetic-refresh", expires_at=1005,
                                scope="openid")
    monkeypatch.setattr(ss, "_auth_provider", NS(_jti_mapping_store=mapping,
        _upstream_token_store=tokens,
        jwt_issuer=NS(verify_token=lambda value: {"jti": "synthetic-jti"})))
    monkeypatch.setattr(ss, "_inbound_bearer_token", lambda: "synthetic.reference.jwt")
    credentials = asyncio.run(ss.ensure_session_from_access_token(external, EMAIL))
    assert credentials.token == TOKEN and credentials.refresh_token is None, \
        "external mode recovered alternate refreshable proxy credentials"


def test_raw_fallback_requires_validated_expiry(monkeypatch):
    monkeypatch.setattr(ss, "get_oauth21_session_store", lambda: NS())
    monkeypatch.setattr(ss, "_resolve_client_credentials", lambda: (None, None))
    assert ss.get_credentials_from_token(TOKEN) is None, \
        "unvalidated raw token acquired assumed one-hour expiry"


def test_session_only_unknown_scopes_must_not_build_service(monkeypatch):
    monkeypatch.setattr(sd, "get_auth_provider", lambda: None)
    monkeypatch.setattr(sd, "get_access_token", lambda: None)
    credentials = Credentials(token="synthetic-stored", scopes=None)
    monkeypatch.setattr(sd, "get_oauth21_session_store", lambda: NS(
        get_credentials_with_validation=lambda **kw: credentials))
    built = []
    monkeypatch.setattr(sd, "build_google_service", lambda *a: built.append(1) or NS())
    try:
        asyncio.run(sd.get_authenticated_google_service_oauth21("mock", "v1", "mock_tool", EMAIL, REQUIRED))
    except (sd.GoogleAuthenticationError, sd.GoogleScopeError):
        pass
    assert not built, "session-only credential with missing scopes reached service construction"


def test_fabricated_provider_scopes_must_not_authorize_tool(provider, external, monkeypatch):
    monkeypatch.setattr(ga, "get_user_info", lambda *a, **k: dict(IDENTITY))
    access = verify(provider)
    if access is None:
        return
    monkeypatch.setattr(sd, "get_auth_provider", lambda: provider)
    monkeypatch.setattr(sd, "get_access_token", lambda: access)
    monkeypatch.setattr(ss, "_auth_provider", NS())
    built = []
    monkeypatch.setattr(sd, "build_google_service", lambda *a: built.append(1) or NS())
    try:
        asyncio.run(sd.get_authenticated_google_service_oauth21("mock", "v1", "mock_tool", EMAIL, REQUIRED))
    except (sd.GoogleAuthenticationError, sd.GoogleScopeError):
        pass
    assert not built, "identity-only token reached tool service using fabricated configured grants"
