"""Synthetic internal mechanics: never public policy or new tool support."""
import asyncio
from dataclasses import replace

import pytest
from upstream_test_strict import admitted, sentinels  # reuse offline tripwires
from cercano_google_strict import private_admission as a
from cercano_google_strict import upstream_strict as s


async def example(first, second, user_google_email, value=3):
    assert user_google_email == 'test@example.invalid'
    first.credentials.apply({})
    second.credentials.apply({})
    return value


def spec(func=example):
    return s._InvocationSpec(func.__module__ + '.' + func.__name__, (
        s._ServiceBinding('first', 'synthetic-one', 'v1', frozenset({'one'})),
        s._ServiceBinding('second', 'synthetic-two', 'v2', frozenset({'two'}))))


@pytest.fixture
def clients(monkeypatch):
    built, closed = [], []
    class Client:
        def __init__(self, credentials):
            self.credentials = credentials
        def close(self):
            closed.append(self)
    def build(service, version, credentials):
        client = Client(credentials)
        built.append(client)
        return client
    import auth.google_auth as ga
    monkeypatch.setattr(ga, 'build_google_service', build)
    return built, closed, build


def run(func=example, declaration=None, **kwargs):
    return asyncio.run(s._invoke(func, declaration or spec(func), (), kwargs))


def test_two_bindings_and_restoration(clients):
    built, closed, _ = clients
    outer = object()
    token = s._invocation.set(outer)
    try:
        with admitted(frozenset({'one', 'two'})):
            assert run(value=9) == 9
            assert s._invocation.get() is outer
            assert closed == built[::-1]
            for client in built:
                with pytest.raises(a.AdmissionDenied):
                    client.credentials.apply({})
    finally:
        s._invocation.reset(token)


@pytest.mark.parametrize('change', ['grants', 'duplicate', 'identity', 'tool', 'scope'])
def test_preflight_before_construction(clients, change):
    declaration = spec()
    grants = frozenset({'one', 'two'})
    if change == 'grants':
        grants = frozenset({'one'})
    elif change == 'duplicate':
        declaration = replace(declaration, bindings=(declaration.bindings[0],)*2)
    elif change == 'identity':
        declaration = replace(declaration, identity='unknown_identity')
    elif change == 'tool':
        declaration = replace(declaration, tool='unknown.tool')
    else:
        declaration = replace(declaration, bindings=(declaration.bindings[0],
            replace(declaration.bindings[1], scopes=frozenset())))
    with admitted(grants), pytest.raises(a.AdmissionDenied):
        run(declaration=declaration)
    assert clients[0] == []


@pytest.mark.parametrize('name', ['first', 'second', 'service', 'user_google_email'])
def test_caller_injection(clients, name):
    with admitted(frozenset({'one', 'two'})), pytest.raises(TypeError):
        run(**{name: 'forged'})
    assert clients[0] == []


@pytest.mark.parametrize('failure', ['build', 'body', 'cancel', 'close', 'inactive'])
def test_cleanup_and_context(clients, monkeypatch, failure):
    built, closed, build = clients
    import auth.google_auth as ga
    def failing_build(*args):
        if built and failure == 'build':
            raise RuntimeError('construction')
        client = build(*args)
        if failure == 'close':
            def close():
                closed.append(client)
                raise RuntimeError('close')
            client.close = close
        if failure == 'inactive':
            a._current().active = False
        return client
    monkeypatch.setattr(ga, 'build_google_service', failing_build)
    async def body(first, second, user_google_email):
        if failure == 'cancel':
            asyncio.current_task().cancel()
            await asyncio.sleep(0)
        if failure == 'body':
            raise RuntimeError('body')
    with admitted(frozenset({'one', 'two'})):
        with pytest.raises((RuntimeError, asyncio.CancelledError, a.AdmissionDenied)):
            run(body)
        assert s._invocation.get() is None
    assert closed == built[::-1]
    assert len(built) == (1 if failure in {'build', 'inactive'} else 2)


def test_synthetic_is_not_public_policy(clients):
    with pytest.raises(a.AdmissionDenied):
        s.validate_policy(spec())
    with admitted(frozenset({'one', 'two'})), pytest.raises(a.AdmissionDenied):
        asyncio.run(s.multiple_services([])(example)())
    assert clients[0] == []
